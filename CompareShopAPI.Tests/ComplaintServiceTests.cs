using CompareShopAPI.Application.Admin;
using CompareShopAPI.Application.Complaints;
using CompareShopAPI.Domain.Complaints;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class ComplaintServiceTests
{
    [Fact]
    public async Task Submit_trims_and_persists_valid_complaint_without_echoing_personal_data()
    {
        var repo = new FakeRepository();
        var service = new ComplaintService(repo, new PermissionReader(true), TimeProvider.System);
        var result = await service.Submit(new("  An Nguyen ", " a@example.com ", "https://sogia.shop/p", "  Report details ", true, "2026-01", ""), "digest", default);
        Assert.NotNull(result);
        Assert.Equal("An Nguyen", repo.Added!.FullName);
        Assert.Equal("a@example.com", repo.Added.Email);
        Assert.Equal("digest", repo.Added.ClientIpDigest);
        Assert.NotEqual(Guid.Empty, result.ReferenceId);
    }

    [Theory]
    [InlineData("", "a@example.com", true, "v1")]
    [InlineData("Name", "bad", true, "v1")]
    [InlineData("Name", "a@example.com", false, "v1")]
    [InlineData("Name", "a@example.com", true, "")]
    public async Task Submit_rejects_invalid_required_fields(string name, string email, bool consent, string policy)
    {
        var service = new ComplaintService(new FakeRepository(), new PermissionReader(true), TimeProvider.System);
        await Assert.ThrowsAsync<ArgumentException>(() => service.Submit(new(name, email, null, "details", consent, policy, null), "digest", default));
    }

    [Theory]
    [InlineData("ftp://example.com")]
    [InlineData("not a url")]
    public async Task Submit_rejects_unsupported_related_url(string url)
    {
        var service = new ComplaintService(new FakeRepository(), new PermissionReader(true), TimeProvider.System);
        await Assert.ThrowsAsync<ArgumentException>(() => service.Submit(new("Name", "a@example.com", url, "details", true, "v1", null), "digest", default));
    }

    [Fact]
    public async Task Submit_honeypot_returns_no_persisted_record()
    {
        var repo = new FakeRepository();
        var service = new ComplaintService(repo, new PermissionReader(true), TimeProvider.System);
        Assert.Null(await service.Submit(new("Name", "a@example.com", null, "details", true, "v1", "filled"), "digest", default));
        Assert.Null(repo.Added);
    }

    [Fact]
    public async Task Admin_reads_require_permission_and_validate_pagination_and_status()
    {
        var denied = new ComplaintService(new FakeRepository(), new PermissionReader(false), TimeProvider.System);
        await Assert.ThrowsAsync<ComplaintForbiddenException>(() => denied.List("admin", 1, 50, null, default));
        var allowed = new ComplaintService(new FakeRepository(), new PermissionReader(true), TimeProvider.System);
        await Assert.ThrowsAsync<ArgumentException>(() => allowed.List("admin", 0, 50, null, default));
        await Assert.ThrowsAsync<ArgumentException>(() => allowed.List("admin", 1, 50, "unknown", default));
        await Assert.ThrowsAsync<ArgumentException>(() => allowed.List("admin", 1, 50, "99", default));
        var page = await allowed.List("admin", 1, 50, "New", default);
        Assert.Equal(1, page.Page);
        Assert.Null(await allowed.Get("admin", Guid.NewGuid(), default));
        await Assert.ThrowsAsync<ComplaintUnauthorizedException>(() => allowed.List(null, 1, 50, null, default));
    }

    private sealed class PermissionReader(bool allowed) : IAdminPermissionReader
    {
        public Task<bool> HasPermission(string subject, string permission, CancellationToken ct) => Task.FromResult(allowed);
    }
    private sealed class FakeRepository : IComplaintRepository
    {
        public ComplaintSubmission? Added { get; private set; }
        public Task Add(ComplaintSubmission complaint, CancellationToken ct) { Added = complaint; return Task.CompletedTask; }
        public Task<ComplaintPage> List(int page, int pageSize, ComplaintStatus? status, CancellationToken ct) => Task.FromResult(new ComplaintPage([], page, pageSize, 0));
        public Task<ComplaintDetail?> Get(Guid id, CancellationToken ct) => Task.FromResult<ComplaintDetail?>(null);
    }
}
