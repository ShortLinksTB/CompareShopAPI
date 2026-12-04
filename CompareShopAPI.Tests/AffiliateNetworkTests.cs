extern alias Workers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Infrastructure.Admin;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using AffiliateReportSyncWorker = Workers::CompareShopAPI.Workers.Admin.AffiliateReportSyncWorker;
using WorkerAffiliateReportRegistration = Workers::CompareShopAPI.Workers.Admin.AffiliateReportWorkerRegistration;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class AffiliateNetworkTests
{
    [Fact]
    public void Registry_exposes_registered_adapters_by_code_without_controller_changes()
    {
        var adapter = new StubAdapter("second-network");
        var registry = new AffiliateNetworkAdapterRegistry([adapter]);
        Assert.Same(adapter, registry.Get("SECOND-NETWORK"));
        Assert.Contains(adapter, registry.All);
    }

    [Fact]
    public async Task AccessTrade_campaigns_use_credential_provider_and_keep_missing_metadata_nullable()
    {
        var handler = new FakeHandler((request, _) =>
        {
            Assert.Equal("Token unit-test-key", request.Headers.Authorization?.ToString());
            Assert.Contains("limit=12", request.RequestUri!.Query);
            return Task.FromResult(Json(HttpStatusCode.OK, """{"data":[{"campaign_id":"c1","campaign_name":"Campaign","approval":"successful"}]}"""));
        });
        var adapter = new AccessTradeAdapter(new HttpClient(handler) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("unit-test-key"));
        var result = await adapter.ListCampaignsAsync(new(1, 12, "successful"), "secret-key", default);
        Assert.Single(result.Items);
        Assert.Null(result.TotalItems);
        Assert.Null(result.TotalPages);
        Assert.Null(result.HasNextPage);
    }

    [Fact]
    public async Task AccessTrade_partial_url_failure_is_returned_per_url_without_logging_credentials()
    {
        var calls = 0;
        var handler = new FakeHandler((request, _) =>
        {
            Assert.Equal("Token never-log-this", request.Headers.Authorization?.ToString());
            calls++;
            return Task.FromResult(Json(HttpStatusCode.OK, """{"data":[{"aff_link":"https://track.test/a","short_link":"https://short.test/a"},{"error_code":"affiliate_network.upstream_unauthorized"}]}"""));
        });
        var adapter = new AccessTradeAdapter(new HttpClient(handler) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("never-log-this"));
        var result = await adapter.CreateLinkAsync(new("campaign", ["https://shop.test/a", "https://shop.test/b"]), "credential", default);
        Assert.Equal(1, calls);
        Assert.Equal(2, result.Count);
        Assert.Equal("success", result[0].Status);
        Assert.Equal("affiliate_network.upstream_unauthorized", result[1].ErrorCode);
    }

    [Fact]
    public async Task AccessTrade_create_link_maps_documented_success_link_envelope()
    {
        var handler = new FakeHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/product_link/create", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(HttpStatusCode.OK, """
                {
                  "data": {
                    "error_link": [],
                    "success_link": [{
                      "aff_link": "https://tracking.dev.accesstrade.me/deep_link/campaign/link?url=https%3A%2F%2Fshop.test%2Fitem",
                      "first_link": null,
                      "short_link": "https://shorten.dev.accesstrade.me/abc123",
                      "url_origin": "https://shop.test/item"
                    }],
                    "suspend_url": []
                  },
                  "success": true
                }
                """));
        });
        var adapter = new AccessTradeAdapter(new HttpClient(handler) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("test-key"));

        var result = await adapter.CreateLinkAsync(new("campaign", ["https://shop.test/item"]), "credential", default);

        var link = Assert.Single(result);
        Assert.Equal("https://shop.test/item", link.OriginalUrl);
        Assert.Equal("https://tracking.dev.accesstrade.me/deep_link/campaign/link?url=https%3A%2F%2Fshop.test%2Fitem", link.AffiliateUrl);
        Assert.Equal("https://shorten.dev.accesstrade.me/abc123", link.ShortUrl);
        Assert.Equal("success", link.Status);
        Assert.Null(link.ErrorCode);
    }

    [Fact]
    public async Task AccessTrade_create_link_does_not_assign_a_partial_success_to_the_wrong_url()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, """
            {
              "data": {
                "error_link": [{"url_origin":"https://failed.test"}],
                "success_link": [{
                  "aff_link": "https://tracking.test/success",
                  "short_link": "https://short.test/success",
                  "url_origin": "https://succeeded.test"
                }],
                "suspend_url": []
              },
              "success": true
            }
            """)));
        var adapter = new AccessTradeAdapter(new HttpClient(handler) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("test-key"));

        var result = await adapter.CreateLinkAsync(new("campaign", ["https://failed.test/item", "https://succeeded.test/item"]), "credential", default);

        Assert.Equal(2, result.Count);
        Assert.Equal("https://failed.test/item", result[0].OriginalUrl);
        Assert.Equal("error", result[0].Status);
        Assert.Equal("affiliate_network.upstream_invalid_response", result[0].ErrorCode);
        Assert.Equal("https://succeeded.test/item", result[1].OriginalUrl);
        Assert.Equal("https://tracking.test/success", result[1].AffiliateUrl);
        Assert.Equal("https://short.test/success", result[1].ShortUrl);
        Assert.Equal("success", result[1].Status);
        Assert.Null(result[1].ErrorCode);
    }

    [Fact]
    public async Task AccessTrade_retries_transient_server_errors_with_bounded_attempts()
    {
        var calls = 0;
        var adapter = new AccessTradeAdapter(new HttpClient(new FakeHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1 ? Json(HttpStatusCode.ServiceUnavailable, "private upstream body")
                : Json(HttpStatusCode.OK, """{"data":[],"pagination":{"total":0,"total_pages":0,"has_next_page":false}}"""));
        })) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("test-key"));
        var result = await adapter.ListCampaignsAsync(new(1, 20, null), "credential", default);
        Assert.Equal(2, calls);
        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalItems);
        Assert.False(result.HasNextPage);
    }

    [Fact]
    public async Task AccessTrade_rate_limit_does_not_leak_vendor_body_or_retry()
    {
        var calls = 0;
        var adapter = new AccessTradeAdapter(new HttpClient(new FakeHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(Json((HttpStatusCode)429, "vendor details must stay private"));
        })) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("secret"));
        var exception = await Assert.ThrowsAsync<AffiliateNetworkException>(() => adapter.ListCampaignsAsync(new(1, 20, null), "credential", default));
        Assert.Equal(429, exception.StatusCode);
        Assert.Equal("affiliate_network.rate_limited", exception.Code);
        Assert.Equal(1, calls);
        Assert.DoesNotContain("vendor details", exception.Message);
    }

    [Fact]
    public async Task Missing_credential_fails_with_stable_configuration_error_before_http_call()
    {
        var adapter = new AccessTradeAdapter(new HttpClient(new FakeHandler((_, _) => throw new InvalidOperationException("must not call")))
        { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider(null));
        var exception = await Assert.ThrowsAsync<AffiliateNetworkException>(() => adapter.ListCampaignsAsync(new(1, 20, null), "missing", default));
        Assert.Equal("affiliate_network.credential_not_configured", exception.Code);
        Assert.Equal(503, exception.StatusCode);
    }

    [Fact]
    public async Task AccessTrade_report_maps_status_commission_and_vietnam_day_and_caches_one_minute()
    {
        var calls = 0;
        var handler = new FakeHandler((request, _) =>
        {
            calls++;
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            Assert.Contains("since=2026-12-01T17:00:00.0000000+00:00", query);
            Assert.Contains("until=2026-12-02T17:00:00.0000000+00:00", query);
            Assert.Contains("limit=300", query);
            var commission = query.Contains("status=0") ? "12.5" : query.Contains("status=1") ? "5" : "99";
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"data\":[{\"sales_time\":\"2026-12-02T01:00:00\",\"pub_commission\":" + commission + ",\"buyer_email\":\"discard@example.test\"}]}"));
        });
        var adapter = new AccessTradeAdapter(new HttpClient(handler) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("report-key"));

        var credentialKey = "report-cache-test-" + Guid.NewGuid();
        var query = new ReportQuery(new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 2));
        var result = await adapter.GetReportAsync(query, credentialKey, default);
        var day = Assert.Single(result);
        Assert.Equal(new DateOnly(2026, 12, 2), day.Date);
        Assert.Equal(3, day.Orders);
        Assert.Equal(12.5m, day.RevenuePending);
        Assert.Equal(5m, day.RevenueApproved);
        Assert.Equal(99m, day.RevenueRejected);
        Assert.DoesNotContain("buyer_email", System.Text.Json.JsonSerializer.Serialize(day));
        Assert.Equal(3, calls);
        await adapter.GetReportAsync(query, credentialKey, default);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task AccessTrade_report_follows_full_pages_without_losing_last_page()
    {
        var calls = 0;
        var fullPage = "{\"data\":[" + string.Join(',', Enumerable.Repeat("{\"sales_time\":\"2026-12-02T01:00:00\",\"pub_commission\":1}", 300)) + "]}";
        var handler = new FakeHandler((request, _) =>
        {
            calls++;
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            var pageOnePending = query.Contains("status=0") && query.Contains("page=1");
            var pageTwoPending = query.Contains("status=0") && query.Contains("page=2");
            return Task.FromResult(Json(HttpStatusCode.OK, pageOnePending ? fullPage : pageTwoPending
                ? "{\"data\":[{\"sales_time\":\"2026-12-02T01:00:00\",\"pub_commission\":2}]}" : "{\"data\":[]}"));
        });
        var adapter = new AccessTradeAdapter(new HttpClient(handler) { BaseAddress = new Uri("https://api.accesstrade.vn") }, new StubCredentialProvider("pagination-key"));

        var result = await adapter.GetReportAsync(new(new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 2)), "pagination-" + Guid.NewGuid(), default);
        var day = Assert.Single(result);
        Assert.Equal(301, day.Orders);
        Assert.Equal(302m, day.RevenuePending);
        Assert.Equal(4, calls);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
    private sealed class StubCredentialProvider(string? value) : IAffiliateCredentialProvider { public string? GetCredential(string key) => value; }
    private sealed class StubAdapter(string code) : IAffiliateNetworkAdapter
    {
        public string Code { get; } = code;
        public AffiliateNetworkCapabilities Capabilities => AffiliateNetworkCapabilities.CreateLink;
        public Task<CampaignPage> ListCampaignsAsync(CampaignQuery query, string? credentialKey, CancellationToken ct) => Task.FromResult(new CampaignPage([], query.Page, query.PageSize, 0, 0, false));
        public Task<IReadOnlyList<NetworkLinkResult>> CreateLinkAsync(CreateNetworkLinkRequest request, string? credentialKey, CancellationToken ct) => Task.FromResult<IReadOnlyList<NetworkLinkResult>>([]);
    }
}

public sealed class AffiliateNetworkServiceTests
{
    [Fact]
    public async Task Missing_permission_is_forbidden_before_network_listing()
    {
        var repository = new MemoryRepository();
        var service = Create(repository, new StubAdapterForService(), false);
        var error = await Assert.ThrowsAsync<AffiliateNetworkException>(() => service.List("no-access", default));
        Assert.Equal(403, error.StatusCode);
        Assert.Equal(0, repository.ListCalls);
    }

    [Fact]
    public async Task Create_link_rate_limit_is_per_subject_and_rejected_request_never_calls_adapter()
    {
        var repository = new MemoryRepository();
        var adapter = new StubAdapterForService();
        var service = Create(repository, adapter, true, 1);
        var request = new CreateNetworkLinkRequest("campaign", ["https://shop.test/product"]);
        var actor = "limited-user-" + Guid.NewGuid();
        var first = await service.CreateLinks(actor, "test-network", request, default);
        Assert.Equal("success", Assert.Single(first).Status);
        var limited = await Assert.ThrowsAsync<AffiliateNetworkException>(() => service.CreateLinks(actor, "test-network", request, default));
        Assert.Equal(429, limited.StatusCode);
        Assert.Equal(1, adapter.LinkCalls);
        Assert.Equal(1, repository.HistoryWrites);
    }

    [Fact]
    public void Rate_limiter_expires_idle_subject_partitions_and_bounds_partition_count()
    {
        var clock = new AdjustableTimeProvider(DateTimeOffset.Parse("2026-12-01T00:00:00Z"));
        var limiter = new AffiliateNetworkRateLimiter(clock, permitLimit: 1, windowSeconds: 60, maxSubjects: 1);

        Assert.True(limiter.TryAcquire("one-time-subject"));
        Assert.False(limiter.TryAcquire("another-subject"));
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(limiter.TryAcquire("another-subject"));
        Assert.False(limiter.TryAcquire("another-subject"));
    }

    [Fact]
    public async Task Registered_second_adapter_is_listed_integrated_and_can_create_links_without_controller_changes()
    {
        var repository = new MemoryRepository();
        var adapter = new StubAdapterForService();
        var service = Create(repository, adapter, true);
        var network = Assert.Single(await service.List("new-network-user", default));
        Assert.True(network.Integrated);
        Assert.Contains("createLink", network.Capabilities);
        var links = await service.CreateLinks("new-network-user", network.Code,
            new CreateNetworkLinkRequest("campaign", ["https://shop.test/a"]), default);
        Assert.Equal("success", Assert.Single(links).Status);
    }

    [Fact]
    public async Task Invalid_campaign_approval_and_page_are_rejected_before_adapter()
    {
        var service = Create(new MemoryRepository(), new StubAdapterForService(), true);
        await Assert.ThrowsAsync<AffiliateNetworkException>(() => service.Campaigns("reader", "test-network", 1, 20, "rejected", default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.Campaigns("reader", "test-network", 0, 20, null, default));
    }

    private static AffiliateNetworkService Create(MemoryRepository repository, StubAdapterForService adapter, bool allow, int limit = 10) =>
        new(repository, new AffiliateNetworkAdapterRegistry([adapter]), new PermissionReader(allow), TimeProvider.System,
            NullLogger<AffiliateNetworkService>.Instance, new AffiliateNetworkRateLimiter(TimeProvider.System, limit, 60));

    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan amount) => current += amount;
    }

    private sealed class PermissionReader(bool allow) : IAdminPermissionReader
    { public Task<bool> HasPermission(string subject, string permission, CancellationToken ct) => Task.FromResult(allow); }
    private sealed class StubAdapterForService : IAffiliateNetworkAdapter
    {
        public int LinkCalls { get; private set; }
        public string Code => "test-network";
        public AffiliateNetworkCapabilities Capabilities => AffiliateNetworkCapabilities.CreateLink | AffiliateNetworkCapabilities.ListCampaigns;
        public Task<CampaignPage> ListCampaignsAsync(CampaignQuery query, string? credentialKey, CancellationToken ct) => Task.FromResult(new CampaignPage([], query.Page, query.PageSize, null, null, null));
        public Task<IReadOnlyList<NetworkLinkResult>> CreateLinkAsync(CreateNetworkLinkRequest request, string? credentialKey, CancellationToken ct)
        {
            LinkCalls++;
            return Task.FromResult<IReadOnlyList<NetworkLinkResult>>(request.Urls.Select(x => new NetworkLinkResult(x, "https://track.test/x", "https://short.test/x", "success", null)).ToArray());
        }
    }
    private sealed class MemoryRepository : IAffiliateNetworkRepository
    {
        public int ListCalls { get; private set; }
        public int HistoryWrites { get; private set; }
        public Task<IReadOnlyList<AffiliateNetworkListItem>> ListNetworks(CancellationToken ct)
        { ListCalls++; return Task.FromResult<IReadOnlyList<AffiliateNetworkListItem>>([new("test-network", "Test", true, false, [], null)]); }
        public Task<(int Id, string Name, string? CredentialKey)?> FindEnabledNetwork(string code, CancellationToken ct) => Task.FromResult<(int, string, string?)?>((1, "Test", "secret-name"));
        public Task SaveLinkHistory(int networkId, string networkCode, string campaignId, string? campaignName, CreateNetworkLinkRequest request,
            IReadOnlyList<NetworkLinkResult> results, string actor, DateTime nowUtc, CancellationToken ct)
        { HistoryWrites++; return Task.CompletedTask; }
        public Task<NetworkLinkPage> ListLinks(string code, AffiliateLinkFilter filter, CancellationToken ct) => Task.FromResult(new NetworkLinkPage([], filter.Page, filter.PageSize, 0, 0));
    }
}

public sealed class AffiliateReportServiceTests
{
    [Fact]
    public async Task Overview_groups_day_month_year_in_vietnam_and_excludes_rejected_revenue()
    {
        var repository = new ReportRepository();
        var adapter = new ReportAdapter();
        var service = new AffiliateReportService(repository, new AffiliateNetworkAdapterRegistry([adapter]), new AllowReportPermission(),
            new FixedTimeProvider(DateTimeOffset.Parse("2027-01-02T00:00:00Z")));
        var from = new DateOnly(2026, 12, 31);
        var to = new DateOnly(2027, 1, 1);

        var daily = await service.Overview("admin", "accesstrade", "day", from, to, default);
        Assert.Equal(2, daily.Series.Count);
        Assert.Equal("2026-12-31", daily.Series[0].Period);
        Assert.Equal("2027-01-01", daily.Series[1].Period);
        Assert.Equal(5, daily.Totals.LinksCreated);
        Assert.Equal(7, daily.Totals.Orders);
        Assert.Equal(35m, daily.Totals.Revenue);
        Assert.Equal(DateTimeKind.Utc, repository.FromUtcCalls[0].Kind);
        Assert.Equal(new DateTime(2026, 12, 30, 17, 0, 0, DateTimeKind.Utc), repository.FromUtcCalls[0]);

        var monthly = await service.Overview("admin", "accesstrade", "month", from, to, default);
        Assert.Equal(new[] { "2026-12", "2027-01" }, monthly.Series.Select(x => x.Period));
        var yearly = await service.Overview("admin", "accesstrade", "year", from, to, default);
        Assert.Equal("2026", yearly.Series[0].Period);
        Assert.Single(yearly.Series, x => x.Period == "2027");
        Assert.False(daily.PreviousPeriod.HasData);

        repository.ReportRows[new DateOnly(2026, 12, 30)] = (0, 0, 0m);
        var zeroPrevious = await service.Overview("admin", "accesstrade", "day", from, to, default);
        Assert.True(zeroPrevious.PreviousPeriod.HasData);
        Assert.Equal(0m, zeroPrevious.PreviousPeriod.Revenue);
    }

    [Fact]
    public async Task Overview_rejects_unauthorized_or_invalid_ranges_before_reading_data()
    {
        var repository = new ReportRepository();
        var service = new AffiliateReportService(repository, new AffiliateNetworkAdapterRegistry([new ReportAdapter()]),
            new AllowReportPermission(false), TimeProvider.System);
        var denied = await Assert.ThrowsAsync<AffiliateNetworkException>(() => service.Overview("reader", "accesstrade", "day",
            new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 2), default));
        Assert.Equal(403, denied.StatusCode);
        Assert.Equal(0, repository.ReadCalls);

        service = new AffiliateReportService(repository, new AffiliateNetworkAdapterRegistry([new ReportAdapter()]), new AllowReportPermission(), TimeProvider.System);
        var invalid = await Assert.ThrowsAsync<AffiliateNetworkException>(() => service.Overview("admin", "accesstrade", "week",
            new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 1), default));
        Assert.Equal("affiliate_network.invalid_report_query", invalid.Code);
        Assert.Equal(0, repository.ReadCalls);
    }

    [Fact]
    public async Task Sync_processor_replaces_a_complete_daily_window_and_records_safe_failures()
    {
        var now = DateTimeOffset.Parse("2027-01-02T00:00:00Z");
        var day = new NetworkReportDay(new DateOnly(2026, 12, 31), 2, 3m, 5m, 7m);
        var repository = new ReportRepository
        {
            NextJob = new(Guid.NewGuid(), 1, "accesstrade", "credential-key", "queued")
        };
        var processor = new AffiliateReportSyncProcessor(repository,
            new AffiliateNetworkAdapterRegistry([new ReportAdapter([day])]), new FixedTimeProvider(now), NullLogger<AffiliateReportSyncProcessor>.Instance);

        Assert.True(await processor.ProcessNext(default));
        Assert.Equal(30, repository.CompletedDays!.Count);
        Assert.Equal(day, repository.CompletedDays.Single(x => x.Date == day.Date));
        Assert.Equal(0, repository.CompletedDays.Single(x => x.Date == new DateOnly(2026, 12, 3)).Orders);
        Assert.Null(repository.FailedCode);
        Assert.False(await processor.ProcessNext(default));

        repository.NextJob = new(Guid.NewGuid(), 1, "accesstrade", "credential-key", "queued");
        var failing = new AffiliateReportSyncProcessor(repository,
            new AffiliateNetworkAdapterRegistry([new ReportAdapter(failure: new AffiliateNetworkException("affiliate_network.rate_limited", 429))]),
            new FixedTimeProvider(now), NullLogger<AffiliateReportSyncProcessor>.Instance);
        Assert.True(await failing.ProcessNext(default));
        Assert.Equal("affiliate_network.rate_limited", repository.FailedCode);
    }

    [Fact]
    public async Task Background_worker_schedules_supported_adapters_and_stops_on_cancellation()
    {
        var repository = new ReportRepository();
        var registry = new AffiliateNetworkAdapterRegistry([new ReportAdapter()]);
        var services = new ServiceCollection();
        services.AddSingleton<IAffiliateReportRepository>(repository);
        services.AddSingleton<IAffiliateNetworkAdapterRegistry>(registry);
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(DateTimeOffset.Parse("2027-01-02T00:00:00Z")));
        services.AddScoped<AffiliateReportSyncProcessor>(provider => new(provider.GetRequiredService<IAffiliateReportRepository>(),
            provider.GetRequiredService<IAffiliateNetworkAdapterRegistry>(), provider.GetRequiredService<TimeProvider>(),
            NullLogger<AffiliateReportSyncProcessor>.Instance));
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["AffiliateNetworks:ReportSync:IntervalMinutes"] = "60" }).Build();
        var worker = new AffiliateReportSyncWorker(provider.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<AffiliateReportSyncWorker>.Instance);

        await worker.StartAsync(default);
        await repository.Scheduled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await worker.StopAsync(CancellationToken.None);
        Assert.Contains("accesstrade", repository.ScheduledCodes);
    }

    [Fact]
    public void Worker_registration_wires_report_adapter_store_and_hosted_worker()
    {
        var services = new ServiceCollection();
        WorkerAffiliateReportRegistration.AddAffiliateReportSyncWorker(services);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAffiliateReportRepository));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAffiliateNetworkAdapterRegistry));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.Lifetime == ServiceLifetime.Singleton);
    }

    private sealed class FixedTimeProvider(DateTimeOffset value) : TimeProvider { public override DateTimeOffset GetUtcNow() => value; }
    private sealed class AllowReportPermission(bool allow = true) : IAdminPermissionReader
    { public Task<bool> HasPermission(string subject, string permission, CancellationToken ct) => Task.FromResult(allow); }
    private sealed class ReportAdapter(IReadOnlyList<NetworkReportDay>? days = null, AffiliateNetworkException? failure = null) : IAffiliateReportAdapter
    {
        public string Code => "accesstrade";
        public AffiliateNetworkCapabilities Capabilities => AffiliateNetworkCapabilities.Reports | AffiliateNetworkCapabilities.CreateLink;
        public Task<CampaignPage> ListCampaignsAsync(CampaignQuery query, string? credentialKey, CancellationToken ct) => Task.FromResult(new CampaignPage([], query.Page, query.PageSize, 0, 0, false));
        public Task<IReadOnlyList<NetworkLinkResult>> CreateLinkAsync(CreateNetworkLinkRequest request, string? credentialKey, CancellationToken ct) => Task.FromResult<IReadOnlyList<NetworkLinkResult>>([]);
        public Task<IReadOnlyList<NetworkReportDay>> GetReportAsync(ReportQuery query, string? credentialKey, CancellationToken ct)
        {
            if (failure is not null) throw failure;
            return Task.FromResult(days ?? []);
        }
    }
    private sealed class ReportRepository : IAffiliateReportRepository
    {
        public int ReadCalls { get; private set; }
        public List<DateTime> FromUtcCalls { get; } = [];
        public AffiliateReportSyncWorkItem? NextJob { get; set; }
        public IReadOnlyList<NetworkReportDay>? CompletedDays { get; private set; }
        public string? FailedCode { get; private set; }
        public TaskCompletionSource Scheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlySet<string> ScheduledCodes { get; private set; } = new HashSet<string>();
        public Task<AffiliateReportNetwork?> FindReportNetwork(string code, CancellationToken ct) => Task.FromResult<AffiliateReportNetwork?>(new(1, code, true, "credential-key", null));
        public Task<int> CountSuccessfulLinks(int networkId, DateTime fromUtc, DateTime toUtc, CancellationToken ct) => Task.FromResult(0);
        public Dictionary<DateOnly, (int Links, int Orders, decimal Revenue)> ReportRows { get; } = new()
        {
            [new(2026, 12, 31)] = (2, 3, 15m),
            [new(2027, 1, 1)] = (3, 4, 20m)
        };
        public Task<AffiliateReportData> ReadOverview(int networkId, DateOnly from, DateOnly to,
            DateTime fromUtc, DateTime toUtc, CancellationToken ct)
        {
            ReadCalls++;
            FromUtcCalls.Add(fromUtc);
            var daily = ReportRows.Where(x => x.Key >= from && x.Key <= to).ToDictionary(x => x.Key, x => x.Value);
            return Task.FromResult(new AffiliateReportData(daily, daily.Count > 0));
        }
        public Task<AffiliateSyncJobResult> EnqueueSync(string code, DateTime nowUtc, TimeSpan cooldown, CancellationToken ct) => Task.FromResult(new AffiliateSyncJobResult(Guid.NewGuid(), code, "queued"));
        public Task<IReadOnlyList<AffiliateReportSyncWorkItem>> EnqueueScheduled(IReadOnlySet<string> adapterCodes, DateTime nowUtc, CancellationToken ct)
        { ScheduledCodes = adapterCodes; Scheduled.TrySetResult(); return Task.FromResult<IReadOnlyList<AffiliateReportSyncWorkItem>>([]); }
        public Task<AffiliateReportSyncWorkItem?> ClaimNext(DateTime nowUtc, CancellationToken ct)
        { var current = NextJob; NextJob = null; return Task.FromResult(current); }
        public Task CompleteJob(Guid id, IReadOnlyList<NetworkReportDay> days, DateTime nowUtc, CancellationToken ct)
        { CompletedDays = days; return Task.CompletedTask; }
        public Task FailJob(Guid id, string errorCode, DateTime nowUtc, CancellationToken ct)
        { FailedCode = errorCode; return Task.CompletedTask; }
    }
}
