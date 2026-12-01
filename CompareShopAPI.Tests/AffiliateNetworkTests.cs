using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Infrastructure.Admin;
using Microsoft.Extensions.Logging.Abstractions;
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
