using CompareShopAPI.Infrastructure.Catalog;
using CompareShopAPI.Infrastructure.Complaints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class ComplaintRateLimiterTests
{
    [Fact]
    public async Task Uses_bounded_local_fallback_when_redis_is_not_configured()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:Complaints:PermitLimit"] = "1",
            ["RateLimiting:Complaints:WindowSeconds"] = "60"
        }).Build();
        using var limiter = new ComplaintRateLimiter(configuration, Options.Create(new ComplaintRateLimitOptions { PermitLimit = 1, WindowSeconds = 60 }), NullLogger<RedisAffiliateRedirectRateLimiter>.Instance);
        Assert.Null(await limiter.Acquire("ip-hmac-digest", default));
        Assert.True(await limiter.Acquire("ip-hmac-digest", default) > 0);
    }

    [Fact]
    public void Rejects_invalid_limit_configuration()
    {
        Assert.False(new ComplaintRateLimitOptions { PermitLimit = 0 }.IsValid);
        Assert.False(new ComplaintRateLimitOptions { WindowSeconds = 0 }.IsValid);
        Assert.True(new ComplaintRateLimitOptions().IsValid);
    }
}
