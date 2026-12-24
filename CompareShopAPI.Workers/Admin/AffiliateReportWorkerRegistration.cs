using CompareShopAPI.Application.Admin;
using CompareShopAPI.Infrastructure.Admin;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using CompareShopAPI.Workers.Retention;

namespace CompareShopAPI.Workers.Admin;

public static class AffiliateReportWorkerRegistration
{
    public static IServiceCollection AddAffiliateReportSyncWorker(this IServiceCollection services)
    {
        services.AddScoped<EfAffiliateNetworkRepository>();
        services.AddScoped<IAffiliateNetworkRepository>(provider => provider.GetRequiredService<EfAffiliateNetworkRepository>());
        services.AddScoped<IAffiliateReportRepository>(provider => provider.GetRequiredService<EfAffiliateNetworkRepository>());
        services.AddSingleton<IAffiliateCredentialProvider, ConfigurationAffiliateCredentialProvider>();
        services.AddHttpClient<AccessTradeAdapter>(client =>
        {
            client.BaseAddress = new Uri("https://api.accesstrade.vn");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddScoped<IAffiliateNetworkAdapter>(provider => provider.GetRequiredService<AccessTradeAdapter>());
        services.AddScoped<IAffiliateNetworkAdapterRegistry, AffiliateNetworkAdapterRegistry>();
        services.AddScoped<AffiliateReportSyncProcessor>();
        services.AddHostedService<AffiliateReportSyncWorker>();
        services.AddAffiliateDataRetentionWorker();
        return services;
    }
}
