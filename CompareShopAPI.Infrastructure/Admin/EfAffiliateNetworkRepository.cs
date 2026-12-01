using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CompareShopAPI.Infrastructure.Admin;

public sealed class EfAffiliateNetworkRepository(CompareShopDbContext db) : IAffiliateNetworkRepository
{
    public async Task<IReadOnlyList<AffiliateNetworkListItem>> ListNetworks(CancellationToken ct) => await db.AffiliatePlatforms.AsNoTracking()
        .Where(x => x.Code != null).OrderBy(x => x.Name).Select(x => new AffiliateNetworkListItem(x.Code, x.Name, x.IsEnabled, false, Array.Empty<string>(), x.LastSyncedAtUtc)).ToListAsync(ct);

    public async Task<(int Id, string Name, string? CredentialKey)?> FindEnabledNetwork(string code, CancellationToken ct)
    {
        var item = await db.AffiliatePlatforms.AsNoTracking().Where(x => x.IsEnabled && x.Code == code)
            .Select(x => new { x.Id, x.Name, x.CredentialKey }).FirstOrDefaultAsync(ct);
        return item is null ? null : (item.Id, item.Name, item.CredentialKey);
    }

    public async Task SaveLinkHistory(int networkId, string networkCode, string campaignId, string? campaignName, CreateNetworkLinkRequest request,
        IReadOnlyList<NetworkLinkResult> results, string actor, DateTime nowUtc, CancellationToken ct)
    {
        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            db.AffiliateNetworkLinks.Add(new AffiliateNetworkLink(networkId, campaignId, campaignName, result.OriginalUrl, result.AffiliateUrl, result.ShortUrl,
                request.UtmSource, request.UtmMedium, request.UtmCampaign, request.UtmContent, request.Sub1, request.Sub2, request.Sub3,
                request.Sub4, request.PostCode, result.Status, result.ErrorCode, actor, nowUtc));
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        db.AdminAuditLogs.Add(new AdminAuditLog { ActorSubject = actor, Action = "create_links", ResourceType = "affiliate_network", ResourceId = networkCode,
            CreatedAtUtc = nowUtc, AfterJson = System.Text.Json.JsonSerializer.Serialize(new { campaignId, count = results.Count }) });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<NetworkLinkPage> ListLinks(string code, AffiliateLinkFilter filter, CancellationToken ct)
    {
        var query = db.AffiliateNetworkLinks.AsNoTracking().Where(x => x.Network.Code == code);
        if (filter.From is { } from) query = query.Where(x => x.CreatedAtUtc >= from);
        if (filter.To is { } to) query = query.Where(x => x.CreatedAtUtc <= to);
        if (!string.IsNullOrWhiteSpace(filter.CampaignId)) query = query.Where(x => x.CampaignExternalId == filter.CampaignId);
        if (!string.IsNullOrWhiteSpace(filter.Status)) query = query.Where(x => x.Status == filter.Status);
        if (!string.IsNullOrWhiteSpace(filter.Query)) query = query.Where(x => x.OriginalUrl.Contains(filter.Query) || (x.AffiliateUrl != null && x.AffiliateUrl.Contains(filter.Query)) || (x.CampaignName != null && x.CampaignName.Contains(filter.Query)));
        var count = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id).Skip((filter.Page - 1) * filter.PageSize).Take(filter.PageSize)
            .Select(x => new AffiliateLinkRecord(x.Id, x.Network.Code, x.Network.Name, x.CampaignExternalId, x.CampaignName, x.OriginalUrl, x.AffiliateUrl, x.ShortUrl,
                x.UtmSource, x.UtmMedium, x.UtmCampaign, x.UtmContent, x.Sub1, x.Sub2, x.Sub3, x.Sub4, x.PostCode, x.Status, x.ErrorCode, x.CreatedBy, x.CreatedAtUtc)).ToListAsync(ct);
        return new(items, filter.Page, filter.PageSize, count, (int)Math.Ceiling(count / (double)filter.PageSize));
    }
}
