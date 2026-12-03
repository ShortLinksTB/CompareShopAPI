using CompareShopAPI.Api.Auth;
using CompareShopAPI.Application.Admin;
using Microsoft.AspNetCore.Authentication;

namespace CompareShopAPI.Api.Admin;

public sealed class AdminReadOnlyRoleMiddleware(RequestDelegate next, ILogger<AdminReadOnlyRoleMiddleware> logger)
{
    private static readonly HashSet<string> ReadMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS" };

    public async Task InvokeAsync(HttpContext context, IAdminData adminData)
    {
        if (IsAdminPath(context.Request.Path) && !ReadMethods.Contains(context.Request.Method))
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                await context.ChallengeAsync();
                return;
            }

            if (!AdminClientRoleHandler.HasAdminClientRole(context.User))
            {
                await context.ForbidAsync();
                return;
            }

            var subject = context.User.FindFirst("sub")?.Value;
            if (!string.IsNullOrWhiteSpace(subject))
            {
                try
                {
                    if (await adminData.IsReadOnlyRole(subject, context.RequestAborted))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError(exception, "Could not resolve configured admin read-only role for subject {Subject}.", subject);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
        }

        await next(context);
    }

    private static bool IsAdminPath(PathString path) =>
        path.Equals("/admin", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/admin", StringComparison.OrdinalIgnoreCase);
}
