using CompareShopAPI.Application.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CompareShopAPI.Workers.Admin;

public sealed class AffiliateReportSyncWorker(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<AffiliateReportSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = Math.Clamp(configuration.GetValue<int?>("AffiliateNetworks:ReportSync:IntervalMinutes") ?? 60, 1, 1440);
        var nextScheduledUtc = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IAffiliateReportRepository>();
                var adapters = scope.ServiceProvider.GetRequiredService<IAffiliateNetworkAdapterRegistry>();
                var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
                var reportAdapters = adapters.All.Where(x => x is IAffiliateReportAdapter && x.Capabilities.HasFlag(AffiliateNetworkCapabilities.Reports))
                    .Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var nowUtc = clock.GetUtcNow().UtcDateTime;
                if (nowUtc >= nextScheduledUtc)
                {
                    await repository.EnqueueScheduled(reportAdapters, nowUtc, stoppingToken);
                    nextScheduledUtc = nowUtc.AddMinutes(minutes);
                }
                var processor = scope.ServiceProvider.GetRequiredService<AffiliateReportSyncProcessor>();
                while (await processor.ProcessNext(stoppingToken)) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Affiliate report sync worker iteration failed"); }
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }
}
