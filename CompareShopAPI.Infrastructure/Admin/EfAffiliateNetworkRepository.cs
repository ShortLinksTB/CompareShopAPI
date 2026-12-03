using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CompareShopAPI.Infrastructure.Admin;

public sealed class EfAffiliateNetworkRepository(CompareShopDbContext db) : IAffiliateNetworkRepository, IAffiliateReportRepository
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

    public async Task<AffiliateReportNetwork?> FindReportNetwork(string code, CancellationToken ct)
    {
        var row = await db.AffiliatePlatforms.AsNoTracking().Where(x => x.Code == code)
            .Select(x => new { x.Id, x.Code, x.IsEnabled, x.CredentialKey, x.LastSyncedAtUtc }).FirstOrDefaultAsync(ct);
        return row is null ? null : new(row.Id, row.Code, row.IsEnabled, row.CredentialKey, row.LastSyncedAtUtc);
    }

    public async Task<int> CountSuccessfulLinks(int networkId, DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
        await db.AffiliateNetworkLinks.CountAsync(x => x.NetworkId == networkId && x.Status == "success" &&
            x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc < toUtc, ct);

    public async Task<IReadOnlyDictionary<DateOnly, (int Links, int Orders, decimal Revenue)>> ReadOverview(int networkId, DateOnly from, DateOnly to,
        DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var values = new Dictionary<DateOnly, (int Links, int Orders, decimal Revenue)>();
        var reports = await db.AffiliateReportDaily.AsNoTracking().Where(x => x.NetworkId == networkId && x.Date >= from && x.Date <= to)
            .Select(x => new { x.Date, x.Orders, Revenue = x.RevenuePending + x.RevenueApproved }).ToListAsync(ct);
        foreach (var row in reports) values[row.Date] = (0, row.Orders, row.Revenue);

        var links = await db.AffiliateNetworkLinks.AsNoTracking().Where(x => x.NetworkId == networkId && x.Status == "success" &&
                x.CreatedAtUtc >= fromUtc && x.CreatedAtUtc < toUtc)
            .GroupBy(x => x.CreatedAtUtc.AddHours(7).Date)
            .Select(group => new { LocalDate = group.Key, Count = group.Count() }).ToListAsync(ct);
        foreach (var row in links)
        {
            var date = DateOnly.FromDateTime(row.LocalDate);
            values.TryGetValue(date, out var current);
            values[date] = (row.Count, current.Orders, current.Revenue);
        }
        return values;
    }

    public async Task<AffiliateSyncJobResult> EnqueueSync(string code, DateTime nowUtc, TimeSpan cooldown, CancellationToken ct)
    {
        var network = await db.AffiliatePlatforms.SingleOrDefaultAsync(x => x.Code == code && x.IsEnabled, ct)
            ?? throw new AffiliateNetworkException("affiliate_network.not_found", 404);
        var active = await db.AffiliateReportSyncJobs.Where(x => x.NetworkId == network.Id && (x.Status == "queued" || x.Status == "running"))
            .OrderByDescending(x => x.RequestedAtUtc).FirstOrDefaultAsync(ct);
        if (active is not null) throw new AffiliateNetworkException("affiliate_network.sync_in_progress", 409);
        var recent = await db.AffiliateReportSyncJobs.Where(x => x.NetworkId == network.Id && x.RequestedAtUtc > nowUtc - cooldown)
            .OrderByDescending(x => x.RequestedAtUtc).FirstOrDefaultAsync(ct);
        if (recent is not null) throw new AffiliateNetworkException("affiliate_network.rate_limited", 429);
        var job = new Domain.Admin.AffiliateReportSyncJob(Guid.NewGuid(), network.Id, nowUtc);
        db.AffiliateReportSyncJobs.Add(job);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(job).State = EntityState.Detached;
            var competing = await db.AffiliateReportSyncJobs.AsNoTracking().Where(x => x.NetworkId == network.Id &&
                (x.Status == "queued" || x.Status == "running")).OrderByDescending(x => x.RequestedAtUtc).FirstOrDefaultAsync(ct);
            if (competing is not null) throw new AffiliateNetworkException("affiliate_network.sync_in_progress", 409);
            throw;
        }
        return new(job.Id, code, job.Status);
    }

    public async Task<IReadOnlyList<AffiliateReportSyncWorkItem>> EnqueueScheduled(IReadOnlySet<string> adapterCodes, DateTime nowUtc, CancellationToken ct)
    {
        if (adapterCodes.Count == 0) return [];
        var candidates = await db.AffiliatePlatforms.Where(x => x.IsEnabled && adapterCodes.Contains(x.Code)).Select(x => x.Id).ToListAsync(ct);
        var enqueued = new List<AffiliateReportSyncWorkItem>();
        foreach (var id in candidates)
        {
            var active = await db.AffiliateReportSyncJobs.AnyAsync(x => x.NetworkId == id && (x.Status == "queued" || x.Status == "running"), ct);
            if (active) continue;
            var job = new Domain.Admin.AffiliateReportSyncJob(Guid.NewGuid(), id, nowUtc);
            db.AffiliateReportSyncJobs.Add(job);
            var code = await db.AffiliatePlatforms.AsNoTracking().Where(x => x.Id == id).Select(x => x.Code).SingleAsync(ct);
            enqueued.Add(new AffiliateReportSyncWorkItem(job.Id, id, code, null, job.Status));
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); }
        return enqueued;
    }

    public async Task<AffiliateReportSyncWorkItem?> ClaimNext(DateTime nowUtc, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        Guid id;
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE dbo.AffiliateReportSyncJobs SET Status = N'queued', StartedAtUtc = NULL
                WHERE Status = N'running' AND StartedAtUtc < DATEADD(hour, -2, @nowUtc);
                ;WITH next_job AS (
                    SELECT TOP (1) job.Id FROM dbo.AffiliateReportSyncJobs AS job WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE job.Status = N'queued' ORDER BY job.RequestedAtUtc, job.Id
                )
                UPDATE job SET Status = N'running', StartedAtUtc = @nowUtc
                OUTPUT inserted.Id
                FROM dbo.AffiliateReportSyncJobs AS job INNER JOIN next_job ON next_job.Id = job.Id;
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@nowUtc";
            parameter.Value = nowUtc;
            command.Parameters.Add(parameter);
            var result = await command.ExecuteScalarAsync(ct);
            id = result is Guid value ? value : Guid.Empty;
        }
        finally { await db.Database.CloseConnectionAsync(); }
        if (id == Guid.Empty) return null;
        var row = await db.AffiliateReportSyncJobs.AsNoTracking().Where(x => x.Id == id)
            .Join(db.AffiliatePlatforms.AsNoTracking(), job => job.NetworkId, network => network.Id,
                (job, network) => new { Job = job, network.Code, network.CredentialKey }).SingleAsync(ct);
        return new AffiliateReportSyncWorkItem(row.Job.Id, row.Job.NetworkId, row.Code, row.CredentialKey, "running");
    }

    public async Task CompleteJob(Guid id, IReadOnlyList<NetworkReportDay> days, DateTime nowUtc, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var job = await db.AffiliateReportSyncJobs.SingleAsync(x => x.Id == id, ct);
        foreach (var day in days)
        {
            var row = await db.AffiliateReportDaily.SingleOrDefaultAsync(x => x.NetworkId == job.NetworkId && x.Date == day.Date, ct);
            if (row is null) db.AffiliateReportDaily.Add(new(job.NetworkId, day.Date, day.Orders, day.RevenuePending, day.RevenueApproved, day.RevenueRejected, nowUtc));
            else row.Replace(day.Orders, day.RevenuePending, day.RevenueApproved, day.RevenueRejected, nowUtc);
        }
        var network = await db.AffiliatePlatforms.SingleAsync(x => x.Id == job.NetworkId, ct);
        network.SetLastSyncedAt(nowUtc);
        job.Succeed(nowUtc);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task FailJob(Guid id, string errorCode, DateTime nowUtc, CancellationToken ct)
    {
        var job = await db.AffiliateReportSyncJobs.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (job is null) return;
        job.Fail(errorCode, nowUtc);
        await db.SaveChangesAsync(ct);
    }
}
