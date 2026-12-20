using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using CompareShopAPI.Api.Complaints;
using CompareShopAPI.Api.RateLimiting;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Application.Catalog;
using CompareShopAPI.Application.Complaints;
using CompareShopAPI.Domain.Complaints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class ComplaintEndpointTests
{
    [Fact]
    public async Task Public_endpoint_returns_202_and_never_echoes_personal_data()
    {
        await using var app = await CreateApp();
        using var response = await app.GetTestClient().PostAsJsonAsync("/api/v1/public/complaints", ValidInput());
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("person@example.com", body, StringComparison.Ordinal);
        Assert.Contains("referenceId", body, StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task Public_endpoint_maps_validation_rate_limit_and_missing_digest()
    {
        await using (var app = await CreateApp())
        using (var response = await app.GetTestClient().PostAsJsonAsync("/api/v1/public/complaints", ValidInput() with { Consent = false }))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using (var app = await CreateApp(retryAfter: 12))
        using (var response = await app.GetTestClient().PostAsJsonAsync("/api/v1/public/complaints", ValidInput()))
        {
            Assert.Equal((HttpStatusCode)429, response.StatusCode);
            Assert.Equal("12", response.Headers.GetValues("Retry-After").Single());
        }
        await using (var app = await CreateApp(hasDigest: false))
        using (var response = await app.GetTestClient().PostAsJsonAsync("/api/v1/public/complaints", ValidInput()))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_map_permission_query_and_not_found_errors()
    {
        await using (var app = await CreateApp(permission: false))
        using (var response = await app.GetTestClient().GetAsync("/admin/complaints"))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using (var app = await CreateApp(subject: null))
        using (var response = await app.GetTestClient().GetAsync("/admin/complaints"))
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using (var app = await CreateApp())
        using (var response = await app.GetTestClient().GetAsync("/admin/complaints?page=0"))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using (var app = await CreateApp())
        using (var response = await app.GetTestClient().GetAsync("/admin/complaints"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        }
        await using (var app = await CreateApp())
        using (var response = await app.GetTestClient().GetAsync($"/admin/complaints/{Guid.NewGuid()}"))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Admin_mutation_endpoints_enforce_auth_not_found_and_conflict_contracts()
    {
        var id = Guid.NewGuid();
        await using (var app = await CreateApp(permission: false))
        using (var response = await app.GetTestClient().PostAsync($"/admin/complaints/{id}/acknowledge", null))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using (var app = await CreateApp(subject: null))
        using (var response = await app.GetTestClient().PutAsJsonAsync($"/admin/complaints/{id}/status", new { status = "Closed" }))
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using (var app = await CreateApp())
        using (var response = await app.GetTestClient().PostAsync($"/admin/complaints/{id}/acknowledge", null))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await using (var app = await CreateApp(conflict: true))
        using (var response = await app.GetTestClient().PutAsJsonAsync($"/admin/complaints/{id}/status", new { status = "Responded" }))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    private static ComplaintSubmissionInput ValidInput() => new("Person", "person@example.com", null, "Details", true, "v1", "");

    private static async Task<WebApplication> CreateApp(bool permission = true, string? subject = "admin", bool hasDigest = true, int? retryAfter = null, bool conflict = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IComplaintRepository>(new FakeRepository(conflict));
        builder.Services.AddSingleton<IAdminPermissionReader>(new FakePermissionReader(permission));
        builder.Services.AddSingleton<IComplaintRateLimiter>(new FakeRateLimiter(retryAfter));
        builder.Services.AddSingleton<IClientIpResolver>(new FakeIpResolver());
        builder.Services.AddSingleton<IClientIpHasher>(new FakeHasher(hasDigest));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<ComplaintService>();
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (subject is not null) context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject)], "test"));
            await next();
        });
        app.MapGroup("/api/v1/public").MapPublicComplaintEndpoints();
        app.MapGroup("/admin").MapAdminComplaintEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class FakeRepository(bool conflict = false) : IComplaintRepository
    {
        public Task Add(ComplaintSubmission complaint, CancellationToken ct) => Task.CompletedTask;
        public Task<ComplaintPage> List(int page, int pageSize, ComplaintStatus? status, bool overdue, DateTime nowUtc, IReadOnlySet<DateOnly>? holidays, CancellationToken ct) => Task.FromResult(new ComplaintPage([], page, pageSize, 0));
        public Task<ComplaintDetail?> Get(Guid id, CancellationToken ct) => Task.FromResult<ComplaintDetail?>(null);
        public Task<ComplaintDetail?> Acknowledge(Guid id, DateTime nowUtc, string subject, CancellationToken ct) => Task.FromResult<ComplaintDetail?>(null);
        public Task<ComplaintDetail?> ChangeStatus(Guid id, ComplaintStatus status, CancellationToken ct) => conflict ? throw new ComplaintStatusConflictException() : Task.FromResult<ComplaintDetail?>(null);
    }
    private sealed class FakePermissionReader(bool allowed) : IAdminPermissionReader
    {
        public Task<bool> HasPermission(string subject, string permission, CancellationToken ct) => Task.FromResult(allowed);
    }
    private sealed class FakeRateLimiter(int? retryAfter) : IComplaintRateLimiter
    {
        public Task<int?> Acquire(string digest, CancellationToken ct) => Task.FromResult(retryAfter);
    }
    private sealed class FakeIpResolver : IClientIpResolver { public string? Resolve(HttpContext context) => "127.0.0.1"; }
    private sealed class FakeHasher(bool available) : IClientIpHasher { public string? Hash(string? clientIp) => available ? "digest" : null; }
}
