using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using CompareShopAPI.Application.Admin;

namespace CompareShopAPI.Infrastructure.Admin;

public sealed class ConfigurationAffiliateCredentialProvider(IConfiguration configuration) : IAffiliateCredentialProvider
{
    public string? GetCredential(string key) => string.IsNullOrWhiteSpace(key) ? null : configuration[key];
}

public sealed class AccessTradeAdapter(HttpClient client, IAffiliateCredentialProvider credentials) : IAffiliateReportAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly object ReportGate = new();
    private static readonly Queue<DateTimeOffset> ReportRequests = new();
    private static readonly Dictionary<string, (DateTimeOffset ExpiresAt, IReadOnlyList<NetworkReportDay> Rows)> ReportCache = new(StringComparer.Ordinal);
    public string Code => "accesstrade";
    public AffiliateNetworkCapabilities Capabilities => AffiliateNetworkCapabilities.ListCampaigns | AffiliateNetworkCapabilities.CreateLink | AffiliateNetworkCapabilities.Reports;

    public async Task<IReadOnlyList<NetworkReportDay>> GetReportAsync(ReportQuery query, string? credentialKey, CancellationToken ct)
    {
        if (query.From > query.To || query.To.DayNumber - query.From.DayNumber > 732)
            throw new AffiliateNetworkException("affiliate_network.invalid_report_query", 400);
        var cacheKey = $"{credentialKey}|{query.From:yyyy-MM-dd}|{query.To:yyyy-MM-dd}";
        lock (ReportGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (ReportCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > now) return cached.Rows;
            if (ReportCache.Count > 500)
                foreach (var expired in ReportCache.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToArray()) ReportCache.Remove(expired);
        }

        var values = new Dictionary<DateOnly, MutableReportDay>();
        foreach (var status in new[] { (Code: 0, Name: "pending"), (Code: 1, Name: "approved"), (Code: 2, Name: "rejected") })
        {
            var page = 1;
            var seenOrderIds = new HashSet<string>(StringComparer.Ordinal);
            const int pageLimit = 300;
            while (page <= 100)
            {
                var from = new DateTimeOffset(query.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.FromHours(7)).ToUniversalTime();
                var until = new DateTimeOffset(query.To.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.FromHours(7)).ToUniversalTime();
                var path = $"/v1/order-list?since={Uri.EscapeDataString(from.ToString("O"))}&until={Uri.EscapeDataString(until.ToString("O"))}&page={page}&limit={pageLimit}&status={status.Code}";
                using var request = NewRequest(HttpMethod.Get, path, credentialKey);
                using var response = await SendReportRequest(request, ct);
                using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                var rows = ReadOrders(document.RootElement);
                foreach (var order in rows)
                {
                    if (!string.IsNullOrWhiteSpace(order.Id) && !seenOrderIds.Add(order.Id))
                        throw new AffiliateNetworkException("affiliate_network.upstream_invalid_response", 502);
                    var localDate = DateOnly.FromDateTime(order.Timestamp.ToUniversalTime().AddHours(7).DateTime);
                    if (localDate < query.From || localDate > query.To) continue;
                    if (!values.TryGetValue(localDate, out var day)) values.Add(localDate, day = new MutableReportDay());
                    day.Orders++;
                    switch (status.Name)
                    {
                        case "pending": day.Pending += order.Commission; break;
                        case "approved": day.Approved += order.Commission; break;
                        case "rejected": day.Rejected += order.Commission; break;
                    }
                }
                if (rows.Count < pageLimit) break;
                page++;
            }
            if (page > 100) throw new AffiliateNetworkException("affiliate_network.upstream_invalid_response", 502);
        }

        var result = values.OrderBy(x => x.Key).Select(x => new NetworkReportDay(x.Key, x.Value.Orders, x.Value.Pending, x.Value.Approved, x.Value.Rejected)).ToArray();
        lock (ReportGate) ReportCache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(1), result);
        return result;
    }

    private static IReadOnlyList<ParsedOrder> ReadOrders(JsonElement root)
    {
        var data = root.TryGetProperty("data", out var wrapped) ? wrapped : root;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var items)) data = items;
        if (data.ValueKind != JsonValueKind.Array) throw new AffiliateNetworkException("affiliate_network.upstream_invalid_response", 502);
        return data.EnumerateArray().Select(item =>
        {
            var timestamp = ReadDate(item, "sales_time", "created_at", "order_time", "created_time", "date", "updated_at");
            var commission = ReadDecimal(item, "pub_commission");
            if (timestamp is null || commission is null)
                throw new AffiliateNetworkException("affiliate_network.upstream_invalid_response", 502);
            return new ParsedOrder(ReadString(item, "order_id", "orderId", "id"), timestamp.Value, commission.Value);
        }).ToArray();
    }

    private static DateTimeOffset? ReadDate(JsonElement item, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!item.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String || value.GetString() is not { } raw) continue;
            if (HasExplicitOffset(raw) && DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var offsetValue)) return offsetValue;
            if (DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var localValue))
            {
                var local = DateTime.SpecifyKind(localValue, DateTimeKind.Unspecified);
                return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, VietnamTimeZone));
            }
        }
        return null;
    }

    private static bool HasExplicitOffset(string value)
    {
        var timeSeparator = value.IndexOf('T');
        return value.EndsWith('Z') || timeSeparator >= 0 && (value.LastIndexOf('+') > timeSeparator || value.LastIndexOf('-') > timeSeparator);
    }

    private static decimal? ReadDecimal(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out number)) return number;
        return null;
    }

    private Task<HttpResponseMessage> SendReportRequest(HttpRequestMessage request, CancellationToken ct) =>
        Send(request, ct, () => AcquireReportPermit(ct));

    private static async Task AcquireReportPermit(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan delay;
            lock (ReportGate)
            {
                var now = DateTimeOffset.UtcNow;
                while (ReportRequests.TryPeek(out var oldest) && oldest <= now.AddMinutes(-1)) ReportRequests.Dequeue();
                if (ReportRequests.Count < 10) { ReportRequests.Enqueue(now); delay = TimeSpan.Zero; }
                else delay = ReportRequests.Peek().AddMinutes(1) - now;
            }
            if (delay <= TimeSpan.Zero) return;
            await Task.Delay(delay, ct);
        }
    }

    private sealed class MutableReportDay { public int Orders; public decimal Pending; public decimal Approved; public decimal Rejected; }
    private sealed record ParsedOrder(string? Id, DateTimeOffset Timestamp, decimal Commission);
    private static readonly TimeZoneInfo VietnamTimeZone = ResolveVietnamTimeZone();
    private static TimeZoneInfo ResolveVietnamTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
    }

    public async Task<CampaignPage> ListCampaignsAsync(CampaignQuery query, string? credentialKey, CancellationToken ct)
    {
        var approvalQuery = query.Approval is null ? "" : $"&approval={Uri.EscapeDataString(query.Approval)}";
        using var request = NewRequest(HttpMethod.Get, $"/v1/campaigns?limit={query.PageSize}&page={query.Page}{approvalQuery}", credentialKey);
        using var response = await Send(request, ct);
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = document.RootElement;
        var data = root.TryGetProperty("data", out var wrapped) ? wrapped : root;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var nestedItems)) data = nestedItems;
        var items = data.ValueKind == JsonValueKind.Array ? data.EnumerateArray().Select(ReadCampaign).ToArray() : [];
        var metadata = root.TryGetProperty("pagination", out var pagination) ? pagination :
            root.TryGetProperty("metadata", out var metadataElement) ? metadataElement : root;
        int? totalItems = ReadInt(metadata, "total", "total_items", "totalItems");
        int? totalPages = ReadInt(metadata, "total_pages", "totalPages");
        bool? hasNextPage = ReadBool(metadata, "has_next_page", "hasNextPage");
        return new(items, query.Page, query.PageSize, totalItems, totalPages, hasNextPage);
    }

    public async Task<IReadOnlyList<NetworkLinkResult>> CreateLinkAsync(CreateNetworkLinkRequest request, string? credentialKey, CancellationToken ct)
    {
        var body = new Dictionary<string, object?> { ["campaign_id"] = request.CampaignId, ["urls"] = request.Urls,
            ["utm_source"] = request.UtmSource, ["utm_medium"] = request.UtmMedium, ["utm_campaign"] = request.UtmCampaign,
            ["utm_content"] = request.UtmContent, ["sub1"] = request.Sub1, ["sub2"] = request.Sub2, ["sub3"] = request.Sub3, ["sub4"] = request.Sub4 };
        using var message = NewRequest(HttpMethod.Post, "/v1/product_link/create", credentialKey);
        message.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await Send(message, ct); }
        catch (AffiliateNetworkException ex) when (ex.StatusCode is 429 or 502 || ex.Code is "affiliate_network.timeout" or "affiliate_network.unavailable")
        {
            return request.Urls.Select(url => new NetworkLinkResult(url, null, null, "error", ex.Code)).ToArray();
        }
        using var responseLifetime = response;
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;
        var payload = root.TryGetProperty("data", out var data) ? data : root;
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("success_link", out var successLinks))
        {
            if (successLinks.ValueKind != JsonValueKind.Array)
                return request.Urls.Select(url => new NetworkLinkResult(url, null, null, "error", "affiliate_network.upstream_invalid_response")).ToArray();

            return MapDocumentedLinkResults(request.Urls, successLinks.EnumerateArray().ToArray());
        }
        if (payload.ValueKind == JsonValueKind.Array)
        {
            var rows = payload.EnumerateArray().ToArray();
            return request.Urls.Select((url, index) => index < rows.Length ? ReadLinkResult(url, rows[index])
                : new NetworkLinkResult(url, null, null, "error", "affiliate_network.upstream_invalid_response")).ToArray();
        }
        if (request.Urls.Count == 1) return [ReadLinkResult(request.Urls[0], payload)];
        return request.Urls.Select(url => new NetworkLinkResult(url, null, null, "error", "affiliate_network.upstream_invalid_response")).ToArray();
    }

    private static IReadOnlyList<NetworkLinkResult> MapDocumentedLinkResults(IReadOnlyList<string> urls, IReadOnlyList<JsonElement> successLinks)
    {
        var results = new NetworkLinkResult?[urls.Count];
        var requestsByOrigin = urls.Select((url, index) => (Index: index, Origin: GetUrlOrigin(url)))
            .Where(x => x.Origin is not null)
            .GroupBy(x => x.Origin!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.Select(y => y.Index).ToArray(), StringComparer.OrdinalIgnoreCase);
        var successesByOrigin = successLinks.Select(link => (Link: link, Origin: ReadString(link, "url_origin", "urlOrigin") is { } origin ? GetUrlOrigin(origin) : null))
            .Where(x => x.Origin is not null)
            .GroupBy(x => x.Origin!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in successesByOrigin)
        {
            if (!requestsByOrigin.TryGetValue(group.Key, out var requestIndexes)) continue;
            var rows = group.Select(x => x.Link).ToArray();
            // If some URLs from the same origin failed, url_origin cannot tell which
            // specific URL succeeded. Leave that group unresolved rather than misattribute a link.
            if (rows.Length != requestIndexes.Length) continue;
            for (var i = 0; i < rows.Length; i++)
                results[requestIndexes[i]] = ReadLinkResult(urls[requestIndexes[i]], rows[i]);
        }

        return urls.Select((url, index) => results[index] ??
            new NetworkLinkResult(url, null, null, "error", "affiliate_network.upstream_invalid_response")).ToArray();
    }

    private static string? GetUrlOrigin(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    private static NetworkLinkResult ReadLinkResult(string originalUrl, JsonElement payload)
    {
        var affiliateUrl = ReadString(payload, "aff_link", "affiliate_url", "url");
        var shortUrl = ReadString(payload, "short_link", "short_url");
        var errorCode = ReadString(payload, "error_code", "errorCode");
        return string.IsNullOrWhiteSpace(affiliateUrl)
            ? new(originalUrl, null, null, "error", errorCode ?? "affiliate_network.upstream_invalid_response")
            : new(originalUrl, affiliateUrl, shortUrl, "success", null);
    }

    private HttpRequestMessage NewRequest(HttpMethod method, string path, string? credentialKey)
    {
        var key = credentialKey;
        var token = key is null ? null : credentials.GetCredential(key);
        if (string.IsNullOrWhiteSpace(token)) throw new AffiliateNetworkException("affiliate_network.credential_not_configured", 503);
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Token", token);
        return request;
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct, Func<Task>? beforeAttempt = null)
    {
        var content = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            if (beforeAttempt is not null) await beforeAttempt();
            HttpRequestMessage outgoing = CloneRequest(request, content);
            HttpResponseMessage response;
            try { response = await client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                outgoing.Dispose();
                throw new AffiliateNetworkException("affiliate_network.timeout", 503);
            }
            catch (HttpRequestException) when (attempt < 2)
            {
                outgoing.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), ct);
                continue;
            }
            catch (HttpRequestException)
            {
                outgoing.Dispose();
                throw new AffiliateNetworkException("affiliate_network.unavailable", 503);
            }
            outgoing.Dispose();
            if ((int)response.StatusCode is >= 200 and < 300) return response;
            if ((int)response.StatusCode >= 500 && attempt < 2)
            {
                response.Dispose();
                await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)), ct);
                continue;
            }
            var code = MapStatus(response.StatusCode);
            var upstreamStatus = (int)response.StatusCode;
            response.Dispose();
            if (code == "affiliate_network.rate_limited") throw new AffiliateNetworkException(code, 429);
            if (upstreamStatus >= 500) throw new AffiliateNetworkException("affiliate_network.upstream_unavailable", 502);
            throw new AffiliateNetworkException(code, 502);
        }
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source, byte[]? content)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri);
        foreach (var header in source.Headers) clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (content is not null)
        {
            clone.Content = new ByteArrayContent(content);
            if (source.Content?.Headers.ContentType is { } contentType) clone.Content.Headers.ContentType = contentType;
        }
        return clone;
    }

    private static string MapStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.BadRequest => "affiliate_network.upstream_bad_request", HttpStatusCode.Unauthorized => "affiliate_network.upstream_unauthorized",
        HttpStatusCode.Forbidden => "affiliate_network.upstream_forbidden", HttpStatusCode.NotFound => "affiliate_network.upstream_not_found",
        HttpStatusCode.MethodNotAllowed => "affiliate_network.upstream_method_not_allowed", (HttpStatusCode)429 => "affiliate_network.rate_limited",
        _ => "affiliate_network.upstream_error"
    };
    private static NetworkCampaign ReadCampaign(JsonElement x) => new(ReadString(x, "id", "campaign_id") ?? "", ReadString(x, "name", "campaign_name") ?? "",
        ReadString(x, "approval") ?? "", ReadString(x, "status"), ReadString(x, "merchant", "merchant_name"), ReadString(x, "url", "campaign_url"));
    private static string? ReadString(JsonElement element, params string[] names) { foreach (var name in names) if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String) return value.GetString(); return null; }
    private static int? ReadInt(JsonElement element, params string[] names) { foreach (var name in names) if (element.TryGetProperty(name, out var value) && value.TryGetInt32(out var n)) return n; return null; }
    private static bool? ReadBool(JsonElement element, params string[] names) { foreach (var name in names) if (element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean(); return null; }
}
