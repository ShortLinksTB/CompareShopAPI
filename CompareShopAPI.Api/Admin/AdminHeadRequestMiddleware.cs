using Microsoft.AspNetCore.Http.Features;

namespace CompareShopAPI.Api.Admin;

/// <summary>
/// ASP.NET Core does not match HEAD requests to Minimal API GET endpoints.
/// Route admin HEAD requests as GET while discarding the response body.
/// </summary>
public sealed class AdminHeadRequestMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsHead(context.Request.Method) || !IsAdminPath(context.Request.Path))
        {
            await next(context);
            return;
        }

        var requestFeature = context.Features.Get<IHttpRequestFeature>()!;
        var originalMethod = requestFeature.Method;
        var originalBody = context.Response.Body;
        requestFeature.Method = HttpMethods.Get;
        context.Response.Body = Stream.Null;

        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = originalBody;
            requestFeature.Method = originalMethod;
        }
    }

    private static bool IsAdminPath(PathString path) =>
        path.Equals("/admin", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/admin", StringComparison.OrdinalIgnoreCase);
}
