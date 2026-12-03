using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
namespace CompareShopAPI.Api.Auth;
public sealed record AdminClientRoleRequirement : IAuthorizationRequirement;
public sealed class AdminClientRoleHandler : AuthorizationHandler<AdminClientRoleRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminClientRoleRequirement requirement)
    {
        if (HasAdminClientRole(context.User)) context.Succeed(requirement);
        return Task.CompletedTask;
    }

    public static bool HasAdminClientRole(ClaimsPrincipal user)
    {
        var json = user.FindFirst("resource_access")?.Value;
        if (json is null) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("compareshop-admin-ui", out var client)
                && client.ValueKind == JsonValueKind.Object
                && client.TryGetProperty("roles", out var roles)
                && roles.ValueKind == JsonValueKind.Array
                && roles.EnumerateArray().Any(role => role.ValueKind == JsonValueKind.String && role.GetString() == "admin");
        }
        catch (JsonException) { return false; }
    }
}
