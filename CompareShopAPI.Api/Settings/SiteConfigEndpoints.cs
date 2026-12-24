using CompareShopAPI.Application.Admin;

namespace CompareShopAPI.Api.Settings;

public static class SiteConfigEndpoints
{
    public static RouteGroupBuilder MapPublicSiteConfigEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/public/site-config", async (HttpContext context, AdminService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "public, max-age=60";
            var email = await service.PublicFooterContactEmail(ct);
            return Results.Ok(new { footerContactEmail = email });
        }).AllowAnonymous();
        return api;
    }
}
