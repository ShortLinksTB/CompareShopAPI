using CompareShopAPI.Application.Retention;
using CompareShopAPI.Infrastructure.Retention;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CompareShopAPI.Workers.Retention;

public static class AffiliateDataRetentionRegistration
{
    public static IServiceCollection AddAffiliateDataRetentionWorker(this IServiceCollection services)
    {
        services.AddScoped<IAffiliateDataRetentionStore, EfAffiliateDataRetentionStore>();
        services.AddHostedService(serviceProvider => new AffiliateDataRetentionWorker(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            serviceProvider.GetRequiredService<TimeProvider>(),
            serviceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AffiliateDataRetentionWorker>>(),
            serviceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>().GetValue("Retention:Enabled", true),
            serviceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>().GetValue("Retention:ClickMonths", 12),
            serviceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>().GetValue("Retention:ComplaintMonths", 12)));
        return services;
    }
}
