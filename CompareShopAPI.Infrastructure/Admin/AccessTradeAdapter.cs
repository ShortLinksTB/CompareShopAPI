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

public sealed class AccessTradeAdapter(HttpClient client, IAffiliateCredentialProvider credentials) : IAffiliateNetworkAdapter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public string Code => "accesstrade";
    public AffiliateNetworkCapabilities Capabilities => AffiliateNetworkCapabilities.ListCampaigns | AffiliateNetworkCapabilities.CreateLink;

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
        if (payload.ValueKind == JsonValueKind.Array)
        {
            var rows = payload.EnumerateArray().ToArray();
            return request.Urls.Select((url, index) => index < rows.Length ? ReadLinkResult(url, rows[index])
                : new NetworkLinkResult(url, null, null, "error", "affiliate_network.upstream_invalid_response")).ToArray();
        }
        if (request.Urls.Count == 1) return [ReadLinkResult(request.Urls[0], payload)];
        return request.Urls.Select(url => new NetworkLinkResult(url, null, null, "error", "affiliate_network.upstream_invalid_response")).ToArray();
    }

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

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct)
    {
        var content = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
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
