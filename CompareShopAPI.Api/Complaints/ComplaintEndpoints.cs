using CompareShopAPI.Api.RateLimiting;
using CompareShopAPI.Application.Catalog;
using CompareShopAPI.Application.Complaints;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Mvc;

namespace CompareShopAPI.Api.Complaints;

public static class ComplaintEndpoints
{
    private const int MaxBodyBytes = 16 * 1024;
    public static RouteGroupBuilder MapPublicComplaintEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/complaints", async (HttpContext context, ComplaintSubmissionInput input, ComplaintService service,
            IClientIpResolver resolver, IClientIpHasher hasher, IComplaintRateLimiter limiter, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (context.Request.ContentLength is > MaxBodyBytes) return Results.Problem(statusCode: 413, title: "Request body is too large.");
            var ip = resolver.Resolve(context);
            var digest = hasher.Hash(ip);
            if (digest is null) return Results.Problem(statusCode: 503, title: "Request protection is unavailable.");
            var retry = await limiter.Acquire(digest, ct);
            if (retry.HasValue)
            {
                context.Response.Headers.RetryAfter = retry.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Problem(statusCode: 429, title: "Request limit exceeded.");
            }
            try
            {
                var result = await service.Submit(input, digest, ct);
                return Results.Json(new { referenceId = result?.ReferenceId ?? Guid.NewGuid() }, statusCode: 202);
            }
            catch (ArgumentException ex) { return Results.ValidationProblem(new Dictionary<string, string[]> { [ex.ParamName ?? "request"] = ["The submitted complaint is invalid."] }); }
        }).AllowAnonymous().WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        return api;
    }

    public static RouteGroupBuilder MapAdminComplaintEndpoints(this RouteGroupBuilder admin)
    {
        admin.MapGet("/complaints", async (HttpContext context, int? page, int? pageSize, string? status, bool? overdue, ComplaintService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await Run(() => service.List(Subject(context), page ?? 1, pageSize ?? 50, status, overdue == true, ct));
        });
        admin.MapGet("/complaints/{id:guid}", async (HttpContext context, Guid id, ComplaintService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await Run(async () => (object?)await service.Get(Subject(context), id, ct) ?? throw new KeyNotFoundException());
        });
        admin.MapPost("/complaints/{id:guid}/acknowledge", async (HttpContext context, Guid id, ComplaintService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await Run(async () => (object?)await service.Acknowledge(Subject(context), id, ct) ?? throw new KeyNotFoundException());
        });
        admin.MapPut("/complaints/{id:guid}/status", async (HttpContext context, Guid id, ComplaintStatusInput input, ComplaintService service, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await Run(async () => (object?)await service.ChangeStatus(Subject(context), id, input.Status, ct) ?? throw new KeyNotFoundException());
        });
        return admin;
    }

    private static string? Subject(HttpContext context) => context.User.FindFirst("sub")?.Value;
    private static async Task<IResult> Run<T>(Func<Task<T>> operation)
    {
        try { return Results.Ok(await operation()); }
        catch (ComplaintUnauthorizedException) { return Results.Problem(statusCode: 401, title: "Authentication is required."); }
        catch (ComplaintForbiddenException) { return Results.Problem(statusCode: 403, title: "Permission is required."); }
        catch (ArgumentException ex) { return Results.ValidationProblem(new Dictionary<string, string[]> { [ex.ParamName ?? "query"] = ["The query is invalid."] }); }
        catch (KeyNotFoundException) { return Results.Problem(statusCode: 404, title: "Complaint was not found."); }
        catch (ComplaintStatusConflictException) { return Results.Problem(statusCode: 409, title: "Complaint status transition is not allowed."); }
    }
}

public sealed record ComplaintStatusInput(string? Status);
