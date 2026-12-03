using Microsoft.Extensions.Logging;

namespace CompareShopAPI.Application.Admin;

public sealed class AffiliateReportSyncProcessor(IAffiliateReportRepository repository, IAffiliateNetworkAdapterRegistry adapters,
    TimeProvider clock, ILogger<AffiliateReportSyncProcessor> logger)
{
    public async Task<bool> ProcessNext(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var job = await repository.ClaimNext(now, ct);
        if (job is null) return false;
        try
        {
            if (adapters.Get(job.NetworkCode) is not IAffiliateReportAdapter adapter || !adapter.Capabilities.HasFlag(AffiliateNetworkCapabilities.Reports))
                throw new AffiliateNetworkException("affiliate_network.report_unavailable", 503);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, VietnamTimeZone));
            var until = today.AddDays(-1);
            var from = until.AddDays(-29);
            var days = await adapter.GetReportAsync(new(from, until), job.CredentialKey, ct);
            var rows = days.ToDictionary(x => x.Date);
            var completeDays = Enumerable.Range(0, until.DayNumber - from.DayNumber + 1).Select(offset =>
                rows.GetValueOrDefault(from.AddDays(offset)) ?? new NetworkReportDay(from.AddDays(offset), 0, 0m, 0m, 0m)).ToArray();
            await repository.CompleteJob(job.Id, completeDays, clock.GetUtcNow().UtcDateTime, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (AffiliateNetworkException ex)
        {
            await repository.FailJob(job.Id, ex.Code, clock.GetUtcNow().UtcDateTime, ct);
            logger.LogWarning("Affiliate report sync failed for network {NetworkCode} with {ErrorCode}", job.NetworkCode, ex.Code);
        }
        catch (Exception ex)
        {
            await repository.FailJob(job.Id, "affiliate_network.sync_failed", clock.GetUtcNow().UtcDateTime, ct);
            logger.LogError(ex, "Affiliate report sync failed for network {NetworkCode}", job.NetworkCode);
        }
        return true;
    }

    private static readonly TimeZoneInfo VietnamTimeZone = ResolveTimeZone();
    private static TimeZoneInfo ResolveTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
    }
}
