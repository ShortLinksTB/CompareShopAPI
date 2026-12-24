using System.Net;
using System.Text.Json;
using CompareShopAPI.Api.Settings;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Infrastructure.Admin;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class SiteConfigEndpointTests
{
    [Fact]
    public async Task Public_site_config_is_anonymous_whitelisted_and_cached()
    {
        await using var app = await CreateApp();
        using var response = await app.GetTestClient().GetAsync("/api/v1/public/site-config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("public, max-age=60", response.Headers.CacheControl!.ToString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("footerContactEmail").ValueKind);
        Assert.Single(body.RootElement.EnumerateObject());
    }

    private static async Task<WebApplication> CreateApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<CompareShopDbContext>(options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        builder.Services.AddScoped<AdminService>(services => new AdminService(
            new EfAdminData(services.GetRequiredService<CompareShopDbContext>(), TimeProvider.System)));
        var app = builder.Build();
        app.MapGroup("/api/v1").MapPublicSiteConfigEndpoints();
        await app.StartAsync();
        return app;
    }
}
