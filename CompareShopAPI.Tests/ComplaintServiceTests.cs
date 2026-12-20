using CompareShopAPI.Application.Admin;
using CompareShopAPI.Application.Complaints;
using CompareShopAPI.Domain.Complaints;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class ComplaintServiceTests
{
    [Fact]
    public void Deadline_calculator_skips_weekend_and_configured_holidays_preserving_local_time()
    {
        var fridayUtc = new DateTime(2026, 12, 18, 23, 30, 0, DateTimeKind.Utc);
        var due = ComplaintDeadlineCalculator.Calculate(fridayUtc, new HashSet<DateOnly> { new(2026, 12, 22) });
        Assert.Equal(new DateTime(2026, 12, 23, 23, 30, 0, DateTimeKind.Utc), due);
    }

    [Theory]
    [InlineData(2026, 12, 19, 0, 0, 2026, 12, 23, 0, 0)]
    [InlineData(2026, 12, 20, 17, 30, 2026, 12, 23, 17, 30)]
    public void Deadline_calculator_handles_local_midnight_and_utc_date_boundary(int y, int m, int d, int h, int min, int ey, int em, int ed, int eh, int emin)
    {
        var created = new DateTime(y, m, d, h, min, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(ey, em, ed, eh, emin, 0, DateTimeKind.Utc), ComplaintDeadlineCalculator.Calculate(created));
    }

    [Fact]
    public void Complaint_transitions_enforce_forward_only_status_and_acknowledge_once()
    {
        var complaint = new ComplaintSubmission("name", "a@b.com", null, "body", "v1", null, DateTime.UtcNow);
        Assert.True(complaint.Acknowledge(DateTime.UtcNow, "subject-1"));
        var acknowledgedAt = complaint.AcknowledgedAtUtc;
        Assert.False(complaint.Acknowledge(DateTime.UtcNow.AddMinutes(1), "subject-2"));
        Assert.Equal(acknowledgedAt, complaint.AcknowledgedAtUtc);
        Assert.Equal("subject-1", complaint.AcknowledgedBySubject);
        Assert.False(complaint.TransitionTo(ComplaintStatus.New));
        Assert.True(complaint.TransitionTo(ComplaintStatus.Responded));
        Assert.True(complaint.TransitionTo(ComplaintStatus.Closed));
        Assert.False(complaint.TransitionTo(ComplaintStatus.InProgress));
    }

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
        await Assert.ThrowsAsync<ComplaintForbiddenException>(() => denied.List("admin", 1, 50, null, false, default));
        var allowed = new ComplaintService(new FakeRepository(), new PermissionReader(true), TimeProvider.System);
        await Assert.ThrowsAsync<ArgumentException>(() => allowed.List("admin", 0, 50, null, false, default));
        await Assert.ThrowsAsync<ArgumentException>(() => allowed.List("admin", 1, 50, "unknown", false, default));
        await Assert.ThrowsAsync<ArgumentException>(() => allowed.List("admin", 1, 50, "99", false, default));
        var page = await allowed.List("admin", 1, 50, "New", false, default);
        Assert.Equal(1, page.Page);
        Assert.Null(await allowed.Get("admin", Guid.NewGuid(), default));
        await Assert.ThrowsAsync<ComplaintUnauthorizedException>(() => allowed.List(null, 1, 50, null, false, default));
    }

    private sealed class PermissionReader(bool allowed) : IAdminPermissionReader
    {
        public Task<bool> HasPermission(string subject, string permission, CancellationToken ct) => Task.FromResult(allowed);
    }
    private sealed class FakeRepository : IComplaintRepository
    {
        public ComplaintSubmission? Added { get; private set; }
        public Task Add(ComplaintSubmission complaint, CancellationToken ct) { Added = complaint; return Task.CompletedTask; }
        public Task<ComplaintPage> List(int page, int pageSize, ComplaintStatus? status, bool overdue, DateTime nowUtc, IReadOnlySet<DateOnly>? holidays, CancellationToken ct) => Task.FromResult(new ComplaintPage([], page, pageSize, 0));
        public Task<ComplaintDetail?> Get(Guid id, CancellationToken ct) => Task.FromResult<ComplaintDetail?>(null);
        public Task<ComplaintDetail?> Acknowledge(Guid id, DateTime nowUtc, string subject, CancellationToken ct) => Task.FromResult<ComplaintDetail?>(null);
        public Task<ComplaintDetail?> ChangeStatus(Guid id, ComplaintStatus status, CancellationToken ct) => Task.FromResult<ComplaintDetail?>(null);
    }
}
