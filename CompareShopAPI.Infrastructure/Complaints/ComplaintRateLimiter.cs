using CompareShopAPI.Application.Catalog;
using CompareShopAPI.Application.Complaints;
using CompareShopAPI.Infrastructure.Catalog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace CompareShopAPI.Infrastructure.Complaints;

public sealed class ComplaintRateLimitOptions
{
    public int PermitLimit { get; set; } = 30;
    public int WindowSeconds { get; set; } = 60;
    public bool IsValid => PermitLimit > 0 && WindowSeconds > 0;
}

public sealed class ComplaintRateLimiter : IComplaintRateLimiter, IDisposable
{
    private readonly RedisAffiliateRedirectRateLimiter limiter;
    public ComplaintRateLimiter(IConfiguration configuration, IOptions<ComplaintRateLimitOptions> configuredOptions, ILogger<RedisAffiliateRedirectRateLimiter> logger)
    {
        var options = new AffiliateRedirectRateLimitOptions
        {
            PermitLimit = configuredOptions.Value.PermitLimit,
            WindowSeconds = configuredOptions.Value.WindowSeconds,
            GraceSeconds = 5
        };
        limiter = new RedisAffiliateRedirectRateLimiter(configuration["Redis:ConnectionString"], configuration["Redis:KeyPrefix"] is { } prefix ? prefix + "complaints:" : "compareshop:complaints:", Options.Create(options), logger);
    }
    public async Task<int?> Acquire(string digest, CancellationToken ct)
    {
        var result = await limiter.TryAcquireAsync(digest, ct);
        return result.IsRejected ? result.RetryAfterSeconds : null;
    }
    public void Dispose() => limiter.Dispose();
}
