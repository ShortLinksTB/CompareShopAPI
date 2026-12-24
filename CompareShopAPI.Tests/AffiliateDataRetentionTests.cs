extern alias Workers;

using CompareShopAPI.Application.Retention;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class AffiliateDataRetentionTests
{
    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task UsesCalendarMonthCutoffsAndDeletesAllBatches()
    {
        var store = new RecordingRetentionStore { ClickBatchResults = new(new[] { 1_000, 7 }), ComplaintBatchResults = new(new[] { 1_000, 0 }), OpenComplaints = 3 };
        var result = await CreateWorker(store, new FrozenClock(Now)).CleanupExpiredOnce(default);

        Assert.Equal(new DateTime(2025, 12, 24, 12, 0, 0, DateTimeKind.Utc), store.ClickCutoffUtc);
        Assert.Equal(store.ClickCutoffUtc, store.ComplaintCutoffUtc);
        Assert.Equal(new Workers::CompareShopAPI.Workers.Retention.RetentionCleanupResult(1_007, 1_000, 3), result);
        Assert.Equal(4, store.BatchSizes.Count);
        Assert.All(store.BatchSizes, size => Assert.Equal(1_000, size));
        Assert.Equal(2, store.ClickCalls);
        Assert.Equal(2, store.ClosedComplaintCalls);
    }

    [Fact]
    public async Task SupportsDifferentRetentionPeriodsAndSkipsDatabaseWhenDisabled()
    {
        var store = new RecordingRetentionStore();
        var worker = CreateWorker(store, new FrozenClock(Now), clickMonths: 6, complaintMonths: 18);
        await worker.CleanupExpiredOnce(default);
        Assert.Equal(new DateTime(2026, 6, 24, 12, 0, 0, DateTimeKind.Utc), store.ClickCutoffUtc);
        Assert.Equal(new DateTime(2025, 6, 24, 12, 0, 0, DateTimeKind.Utc), store.ComplaintCutoffUtc);

        var disabled = CreateWorker(store, new FrozenClock(Now), enabled: false);
        Assert.Equal(new Workers::CompareShopAPI.Workers.Retention.RetentionCleanupResult(0, 0, 0), await disabled.CleanupExpiredOnce(default));
        Assert.Equal(1, store.ClickCalls);
    }

    [Fact]
    public async Task RejectsNonPositiveRetentionPeriods()
    {
        var store = new RecordingRetentionStore();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => CreateWorker(store, new FrozenClock(Now), clickMonths: 0).CleanupExpiredOnce(default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => CreateWorker(store, new FrozenClock(Now), complaintMonths: -1).CleanupExpiredOnce(default));
        Assert.Equal(0, store.ClickCalls);
    }

    [Fact]
    public async Task HostedWorkerRunsImmediatelyAndSurvivesStoreFailureUntilStopped()
    {
        var successfulStore = new RecordingRetentionStore();
        var successfulWorker = CreateWorker(successfulStore, new FrozenClock(Now));
        await successfulWorker.StartAsync(default);
        await successfulStore.ClickCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await successfulWorker.StopAsync(default);
        Assert.Equal(1, successfulStore.ClickCalls);

        var failingStore = new RecordingRetentionStore { ClickFailure = new InvalidOperationException("database unavailable") };
        var failingWorker = CreateWorker(failingStore, new FrozenClock(Now));
        await failingWorker.StartAsync(default);
        await failingStore.ClickCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await failingWorker.StopAsync(default);
        Assert.Equal(1, failingStore.ClickCalls);
    }

    [Fact]
    public async Task RegistrationBindsRetentionConfigurationAndAddsHostedWorker()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Retention:Enabled"] = "false",
            ["Retention:ClickMonths"] = "8",
            ["Retention:ComplaintMonths"] = "15"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<TimeProvider>(new FrozenClock(Now)).AddSingleton<IConfiguration>(configuration);
        Workers::CompareShopAPI.Workers.Admin.AffiliateReportWorkerRegistration.AddAffiliateReportSyncWorker(services);

        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>(), service => service.GetType() == typeof(Workers::CompareShopAPI.Workers.Retention.AffiliateDataRetentionWorker));
        await worker.StartAsync(default);
        await worker.StopAsync(default);
        Assert.Contains(provider.GetServices<IHostedService>(), service => service == worker);
    }

    private static Workers::CompareShopAPI.Workers.Retention.AffiliateDataRetentionWorker CreateWorker(
        RecordingRetentionStore store, TimeProvider clock, bool enabled = true, int clickMonths = 12, int complaintMonths = 12)
    {
        var provider = new ServiceCollection().AddSingleton<IAffiliateDataRetentionStore>(store).BuildServiceProvider();
        return new(provider.GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<Workers::CompareShopAPI.Workers.Retention.AffiliateDataRetentionWorker>.Instance,
            enabled, clickMonths, complaintMonths);
    }

    private sealed class FrozenClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class RecordingRetentionStore : IAffiliateDataRetentionStore
    {
        public List<int> BatchSizes { get; } = [];
        public Queue<int> ClickBatchResults { get; init; } = new(new[] { 0 });
        public Queue<int> ComplaintBatchResults { get; init; } = new(new[] { 0 });
        public DateTime ClickCutoffUtc { get; private set; }
        public DateTime ComplaintCutoffUtc { get; private set; }
        public int OpenComplaints { get; init; }
        public int ClickCalls { get; private set; }
        public int ClosedComplaintCalls { get; private set; }
        public Exception? ClickFailure { get; init; }
        public TaskCompletionSource ClickCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> DeleteExpiredClicks(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken)
        {
            ClickCutoffUtc = cutoffUtc;
            ClickCalls++;
            BatchSizes.Add(batchSize);
            ClickCalled.TrySetResult();
            if (ClickFailure is not null) return Task.FromException<int>(ClickFailure);
            return Task.FromResult(ClickBatchResults.Dequeue());
        }

        public Task<int> DeleteClosedExpiredComplaints(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken)
        {
            ComplaintCutoffUtc = cutoffUtc;
            ClosedComplaintCalls++;
            BatchSizes.Add(batchSize);
            return Task.FromResult(ComplaintBatchResults.Dequeue());
        }

        public Task<int> CountOpenExpiredComplaints(DateTime cutoffUtc, CancellationToken cancellationToken) => Task.FromResult(OpenComplaints);
    }
}
