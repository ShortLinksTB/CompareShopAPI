namespace CompareShopAPI.Application.Admin;

[Flags]
public enum AffiliateNetworkCapabilities { None = 0, ListCampaigns = 1, CreateLink = 2, Reports = 4 }
public sealed record NetworkCampaign(string Id, string Name, string Approval, string? Status, string? Merchant, string? Url);
public sealed record CampaignPage(IReadOnlyList<NetworkCampaign> Items, int Page, int PageSize, int? TotalItems, int? TotalPages, bool? HasNextPage);
public sealed record CampaignQuery(int Page, int PageSize, string? Approval);
public sealed record CreateNetworkLinkRequest(string CampaignId, IReadOnlyList<string> Urls, string? UtmSource = null, string? UtmMedium = null,
    string? UtmCampaign = null, string? UtmContent = null, string? Sub1 = null, string? Sub2 = null, string? Sub3 = null, string? Sub4 = null, string? PostCode = null, string? ShortDomain = null);
public sealed record NetworkLinkResult(string OriginalUrl, string? AffiliateUrl, string? ShortUrl, string Status, string? ErrorCode);
public sealed record NetworkLinkPage(IReadOnlyList<AffiliateLinkRecord> Items, int Page, int PageSize, int TotalItems, int TotalPages);
public sealed record AffiliateNetworkListItem(string Code, string Name, bool IsEnabled, bool Integrated, IReadOnlyList<string> Capabilities, DateTime? LastSyncedAtUtc);
public sealed record AffiliateLinkRecord(long Id, string NetworkCode, string NetworkName, string CampaignExternalId, string? CampaignName,
    string OriginalUrl, string? AffiliateUrl, string? ShortUrl, string? UtmSource, string? UtmMedium, string? UtmCampaign,
    string? UtmContent, string? Sub1, string? Sub2, string? Sub3, string? Sub4, string? PostCode, string Status,
    string? ErrorCode, string CreatedBy, DateTime CreatedAtUtc);
public sealed record AffiliateLinkFilter(DateTime? From, DateTime? To, string? CampaignId, string? Status, string? Query, int Page, int PageSize);
public sealed record ReportQuery(DateOnly From, DateOnly To);
public sealed record NetworkReportDay(DateOnly Date, int Orders, decimal RevenuePending, decimal RevenueApproved, decimal RevenueRejected, string Currency = "VND");
public sealed record AffiliateReportOverview(string NetworkCode, string Granularity, DateOnly From, DateOnly To, string Currency,
    IReadOnlyList<string> Capabilities, IReadOnlyList<AffiliateReportPeriod> Series, AffiliateReportTotals Totals, AffiliateReportPreviousPeriod PreviousPeriod);
public sealed record AffiliateReportPeriod(string Period, int LinksCreated, int Orders, decimal Revenue);
public sealed record AffiliateReportTotals(int LinksCreated, int Orders, decimal Revenue);
public sealed record AffiliateReportPreviousPeriod(int LinksCreated, int Orders, decimal Revenue, bool HasData);
public sealed record AffiliateReportData(IReadOnlyDictionary<DateOnly, (int Links, int Orders, decimal Revenue)> Daily, bool HasReportData);
public sealed record AffiliateSyncJobResult(Guid SyncId, string NetworkCode, string Status);
public sealed record AffiliateReportSyncWorkItem(Guid Id, int NetworkId, string NetworkCode, string? CredentialKey, string Status);

public interface IAffiliateReportAdapter : IAffiliateNetworkAdapter
{
    Task<IReadOnlyList<NetworkReportDay>> GetReportAsync(ReportQuery query, string? credentialKey, CancellationToken ct);
}

public interface IAffiliateReportRepository
{
    Task<AffiliateReportNetwork?> FindReportNetwork(string code, CancellationToken ct);
    Task<int> CountSuccessfulLinks(int networkId, DateTime fromUtc, DateTime toUtc, CancellationToken ct);
    Task<AffiliateReportData> ReadOverview(int networkId, DateOnly from, DateOnly to, DateTime fromUtc, DateTime toUtc, CancellationToken ct);
    Task<AffiliateSyncJobResult> EnqueueSync(string code, DateTime nowUtc, TimeSpan cooldown, CancellationToken ct);
    Task<IReadOnlyList<AffiliateReportSyncWorkItem>> EnqueueScheduled(IReadOnlySet<string> adapterCodes, DateTime nowUtc, CancellationToken ct);
    Task<AffiliateReportSyncWorkItem?> ClaimNext(DateTime nowUtc, CancellationToken ct);
    Task CompleteJob(Guid id, IReadOnlyList<NetworkReportDay> days, DateTime nowUtc, CancellationToken ct);
    Task FailJob(Guid id, string errorCode, DateTime nowUtc, CancellationToken ct);
}
public sealed record AffiliateReportNetwork(int Id, string Code, bool IsEnabled, string? CredentialKey, DateTime? LastSyncedAtUtc);

public interface IAffiliateNetworkAdapter
{
    string Code { get; }
    AffiliateNetworkCapabilities Capabilities { get; }
    Task<CampaignPage> ListCampaignsAsync(CampaignQuery query, string? credentialKey, CancellationToken ct);
    Task<IReadOnlyList<NetworkLinkResult>> CreateLinkAsync(CreateNetworkLinkRequest request, string? credentialKey, CancellationToken ct);
}
public interface IAffiliateNetworkAdapterRegistry { IAffiliateNetworkAdapter? Get(string code); IReadOnlyList<IAffiliateNetworkAdapter> All { get; } }
public interface IAffiliateCredentialProvider { string? GetCredential(string key); }
public interface IAffiliateNetworkRepository
{
    Task<IReadOnlyList<AffiliateNetworkListItem>> ListNetworks(CancellationToken ct);
    Task<(int Id, string Name, string? CredentialKey)?> FindEnabledNetwork(string code, CancellationToken ct);
    Task SaveLinkHistory(int networkId, string networkCode, string campaignId, string? campaignName, CreateNetworkLinkRequest request,
        IReadOnlyList<NetworkLinkResult> results, string actor, DateTime nowUtc, CancellationToken ct);
    Task<NetworkLinkPage> ListLinks(string code, AffiliateLinkFilter filter, CancellationToken ct);
}
