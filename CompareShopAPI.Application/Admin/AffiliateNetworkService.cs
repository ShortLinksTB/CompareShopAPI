using Microsoft.Extensions.Logging;

namespace CompareShopAPI.Application.Admin;

public sealed class AffiliateNetworkException(string code, int statusCode) : Exception(code)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed class AffiliateNetworkRateLimiter(TimeProvider clock, int permitLimit = 10, int windowSeconds = 60, int maxSubjects = 10_000)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Queue<DateTime>> requests = new(StringComparer.Ordinal);
    private DateTime nextCleanupUtc;

    public bool TryAcquire(string subject)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        lock (gate)
        {
            var cutoff = now.AddSeconds(-Math.Max(1, windowSeconds));
            if (now >= nextCleanupUtc || requests.Count >= maxSubjects)
            {
                foreach (var key in requests.Where(pair => !pair.Value.TryPeek(out var first) || first <= cutoff).Select(pair => pair.Key).ToArray())
                    requests.Remove(key);
                nextCleanupUtc = now.AddSeconds(Math.Clamp(windowSeconds, 1, 30));
            }

            if (!requests.TryGetValue(subject, out var queue))
            {
                if (requests.Count >= maxSubjects) return false;
                queue = new Queue<DateTime>();
                requests.Add(subject, queue);
            }
            while (queue.TryPeek(out var first) && first <= cutoff) queue.Dequeue();
            if (queue.Count >= Math.Max(1, permitLimit)) return false;
            queue.Enqueue(now);
            return true;
        }
    }
}

public sealed class AffiliateNetworkAdapterRegistry(IEnumerable<IAffiliateNetworkAdapter> adapters) : IAffiliateNetworkAdapterRegistry
{
    private readonly IReadOnlyDictionary<string, IAffiliateNetworkAdapter> adaptersByCode = adapters
        .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(x => x.Key, x => x.Single(), StringComparer.OrdinalIgnoreCase);
    public IAffiliateNetworkAdapter? Get(string code) => adaptersByCode.GetValueOrDefault(code);
    public IReadOnlyList<IAffiliateNetworkAdapter> All => adaptersByCode.Values.ToArray();
}

public sealed class AffiliateNetworkService(IAffiliateNetworkRepository repository, IAffiliateNetworkAdapterRegistry registry,
    IAdminPermissionReader permissions, TimeProvider clock, ILogger<AffiliateNetworkService> logger,
    AffiliateNetworkRateLimiter rateLimiter)
{
    private static readonly HashSet<string> Approvals = new(StringComparer.OrdinalIgnoreCase) { "unregistered", "pending", "successful" };

    public async Task<IReadOnlyList<AffiliateNetworkListItem>> List(string? subject, CancellationToken ct)
    {
        await Authorize(subject, ct);
        var rows = await repository.ListNetworks(ct);
        return rows.Select(x =>
        {
            var adapter = registry.Get(x.Code);
            return x with { Integrated = adapter is not null, Capabilities = CapabilityNames(adapter?.Capabilities ?? AffiliateNetworkCapabilities.None) };
        }).ToArray();
    }

    public async Task<CampaignPage> Campaigns(string? subject, string code, int page, int pageSize, string? approval, CancellationToken ct)
    {
        await Authorize(subject, ct); ValidatePage(page, pageSize);
        if (approval is not null && !Approvals.Contains(approval)) throw new AffiliateNetworkException("affiliate_network.invalid_approval", 400);
        var network = await RequireNetwork(code, ct);
        var adapter = RequireAdapter(code);
        return await adapter.ListCampaignsAsync(new(page, pageSize, approval?.ToLowerInvariant()), network.CredentialKey, ct);
    }

    public async Task<IReadOnlyList<NetworkLinkResult>> CreateLinks(string? subject, string code, CreateNetworkLinkRequest request, CancellationToken ct)
    {
        var actor = await Authorize(subject, ct);
        ValidateRequest(request);
        if (!rateLimiter.TryAcquire(actor)) throw new AffiliateNetworkException("affiliate_network.rate_limited", 429);
        var network = await RequireNetwork(code, ct);
        var adapter = RequireAdapter(code);
        if (!adapter.Capabilities.HasFlag(AffiliateNetworkCapabilities.CreateLink)) throw new AffiliateNetworkException("affiliate_network.capability_unavailable", 400);
        var results = await adapter.CreateLinkAsync(request, network.CredentialKey, ct);
        if (results.Count != request.Urls.Count) throw new AffiliateNetworkException("affiliate_network.invalid_adapter_response", 502);
        try
        {
            await repository.SaveLinkHistory(network.Id, code, request.CampaignId, null, request, results, actor, clock.GetUtcNow().UtcDateTime, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Affiliate link history persistence failed for network {NetworkCode}", code);
            throw new AffiliateNetworkException("affiliate_network.history_unavailable", 503);
        }
        return results;
    }

    public async Task<NetworkLinkPage> Links(string? subject, string code, AffiliateLinkFilter filter, CancellationToken ct)
    {
        await Authorize(subject, ct); ValidatePage(filter.Page, filter.PageSize);
        if (filter.From.HasValue && filter.From.Value.Kind != DateTimeKind.Utc || filter.To.HasValue && filter.To.Value.Kind != DateTimeKind.Utc ||
            filter.From > filter.To || filter.CampaignId is { Length: > 200 } || filter.Query is { Length: > 200 } || filter.Status is not null && filter.Status is not ("success" or "error"))
            throw new ArgumentException("Invalid affiliate link filters.");
        await RequireNetwork(code, ct);
        return await repository.ListLinks(code, filter, ct);
    }

    private async Task<(int Id, string Name, string? CredentialKey)> RequireNetwork(string code, CancellationToken ct)
    {
        var row = await repository.FindEnabledNetwork(code, ct);
        return row ?? throw new AffiliateNetworkException("affiliate_network.not_found", 404);
    }
    private IAffiliateNetworkAdapter RequireAdapter(string code) => registry.Get(code) ?? throw new AffiliateNetworkException("affiliate_network.not_integrated", 503);
    private async Task<string> Authorize(string? subject, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject)) throw new AffiliateNetworkException("admin.unauthorized", 401);
        if (!await permissions.HasPermission(subject, AdminPermissions.AffiliateNetworksManage, ct)) throw new AffiliateNetworkException("admin.forbidden", 403);
        return subject;
    }
    private static IReadOnlyList<string> CapabilityNames(AffiliateNetworkCapabilities capabilities)
    {
        var names = new List<string>(3);
        if (capabilities.HasFlag(AffiliateNetworkCapabilities.ListCampaigns)) names.Add("listCampaigns");
        if (capabilities.HasFlag(AffiliateNetworkCapabilities.CreateLink)) names.Add("createLink");
        if (capabilities.HasFlag(AffiliateNetworkCapabilities.Reports)) names.Add("reports");
        return names;
    }

    private static void ValidatePage(int page, int pageSize)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100) throw new ArgumentException("Page must be positive and pageSize must be between 1 and 100.");
    }
    private static void ValidateRequest(CreateNetworkLinkRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.CampaignId) || request.CampaignId.Length > 100 || request.Urls is null || request.Urls.Count == 0 || request.Urls.Count > 50)
            throw new ArgumentException("A campaign and between 1 and 50 URLs are required.");
        if (request.Urls.Any(x => x.Length > 2048 || !Uri.TryCreate(x, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
            throw new ArgumentException("Every URL must be an absolute HTTP or HTTPS URL.");
        if (request.PostCode?.Length > 100) throw new ArgumentException("PostCode is too long.");
        if (request.ShortDomain is not null) throw new AffiliateNetworkException("affiliate_network.short_domain_disabled", 400);
        if (new[] { request.UtmSource, request.UtmMedium, request.UtmCampaign, request.UtmContent, request.Sub1, request.Sub2, request.Sub3, request.Sub4 }.Any(x => x?.Length > 500))
            throw new ArgumentException("UTM and sub values must be at most 500 characters.");
    }
}
