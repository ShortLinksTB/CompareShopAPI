using CompareShopAPI.Application.Retention;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CompareShopAPI.Workers.Retention;

public sealed class AffiliateDataRetentionWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<AffiliateDataRetentionWorker> logger,
    bool enabled = true,
    int clickMonths = 12,
    int complaintMonths = 12) : BackgroundService
{
    public const int BatchSize = 1_000;

    public async Task<RetentionCleanupResult> CleanupExpiredOnce(CancellationToken cancellationToken)
    {
        if (!enabled) return new RetentionCleanupResult(0, 0, 0);
        if (clickMonths <= 0) throw new ArgumentOutOfRangeException(nameof(clickMonths));
        if (complaintMonths <= 0) throw new ArgumentOutOfRangeException(nameof(complaintMonths));

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var clickCutoffUtc = nowUtc.AddMonths(-clickMonths);
        var complaintCutoffUtc = nowUtc.AddMonths(-complaintMonths);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAffiliateDataRetentionStore>();
        var deletedClicks = await DeleteAllBatches((size, ct) => store.DeleteExpiredClicks(clickCutoffUtc, size, ct), cancellationToken);
        var deletedComplaints = await DeleteAllBatches((size, ct) => store.DeleteClosedExpiredComplaints(complaintCutoffUtc, size, ct), cancellationToken);
        var openComplaints = await store.CountOpenExpiredComplaints(complaintCutoffUtc, cancellationToken);

        logger.LogInformation("Affiliate data retention completed: deleted clicks {DeletedClicks}, deleted closed complaints {DeletedComplaints}, expired open complaints retained {OpenComplaints}", deletedClicks, deletedComplaints, openComplaints);
        return new RetentionCleanupResult(deletedClicks, deletedComplaints, openComplaints);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CleanupExpiredOnce(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogError(exception, "Affiliate data retention failed; retrying on the next daily run");
            }

            try { await Task.Delay(TimeSpan.FromHours(24), clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private static async Task<int> DeleteAllBatches(Func<int, CancellationToken, Task<int>> deleteBatch, CancellationToken cancellationToken)
    {
        var deleted = 0;
        while (true)
        {
            var batchCount = await deleteBatch(BatchSize, cancellationToken);
            deleted += batchCount;
            if (batchCount < BatchSize) return deleted;
        }
    }
}

public sealed record RetentionCleanupResult(int DeletedClicks, int DeletedComplaints, int RetainedOpenComplaints);
