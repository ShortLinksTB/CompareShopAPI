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
        var links = body.RootElement.GetProperty("footerSocialLinks");
        Assert.Equal(JsonValueKind.Null, links.GetProperty("facebook").ValueKind);
        Assert.Equal(JsonValueKind.Null, links.GetProperty("instagram").ValueKind);
        Assert.Equal(JsonValueKind.Null, links.GetProperty("linkedin").ValueKind);
        Assert.Equal(new[] { "footerContactEmail", "footerSocialLinks" }, body.RootElement.EnumerateObject().Select(x => x.Name).Order().ToArray());
    }

    [Fact]
    public async Task Public_site_config_exposes_only_configured_social_links_and_preserves_contact_email()
    {
        await using var app = await CreateApp(
            new CompareShopAPI.Domain.Admin.AdminSetting("footer_contact_email", "hello@example.test"),
            new CompareShopAPI.Domain.Admin.AdminSetting("footer_social_facebook", "https://www.facebook.com/brand"),
            new CompareShopAPI.Domain.Admin.AdminSetting("footer_social_instagram", string.Empty),
            new CompareShopAPI.Domain.Admin.AdminSetting("footer_social_linkedin", "https://lnkd.in/brand"),
            new CompareShopAPI.Domain.Admin.AdminSetting("offers_display_count", "10"));

        using var response = await app.GetTestClient().GetAsync("/api/v1/public/site-config");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("hello@example.test", body.RootElement.GetProperty("footerContactEmail").GetString());
        var links = body.RootElement.GetProperty("footerSocialLinks");
        Assert.Equal("https://www.facebook.com/brand", links.GetProperty("facebook").GetString());
        Assert.Equal(JsonValueKind.Null, links.GetProperty("instagram").ValueKind);
        Assert.Equal("https://lnkd.in/brand", links.GetProperty("linkedin").GetString());
        Assert.Equal(new[] { "facebook", "instagram", "linkedin" }, links.EnumerateObject().Select(x => x.Name).Order().ToArray());
    }

    private static async Task<WebApplication> CreateApp(params CompareShopAPI.Domain.Admin.AdminSetting[] settings)
    {
        var databaseName = Guid.NewGuid().ToString();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<CompareShopDbContext>(options => options.UseInMemoryDatabase(databaseName));
        builder.Services.AddScoped<AdminService>(services => new AdminService(
            new EfAdminData(services.GetRequiredService<CompareShopDbContext>(), TimeProvider.System)));
        var app = builder.Build();
        app.MapGroup("/api/v1").MapPublicSiteConfigEndpoints();
        if (settings.Length > 0)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CompareShopDbContext>();
            db.AdminSettings.AddRange(settings);
            await db.SaveChangesAsync();
        }
        await app.StartAsync();
        return app;
    }
}
