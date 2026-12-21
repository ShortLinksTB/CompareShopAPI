using System.Net.Mail;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.Complaints;

namespace CompareShopAPI.Application.Complaints;

public sealed record ComplaintSubmissionInput(string? FullName, string? Email, string? RelatedUrl, string? Content, bool Consent, string? ConsentPolicyVersion, string? Website);
public sealed record ComplaintCreated(Guid ReferenceId);
public sealed record ComplaintListItem(Guid Id, DateTime CreatedAtUtc, string Status, string FullName, string Email, string? RelatedUrl, DateTime? AcknowledgedAtUtc = null, DateTime? DueAtUtc = null, bool IsOverdue = false, bool AcknowledgedLate = false);
public sealed record ComplaintDetail(Guid Id, DateTime CreatedAtUtc, string Status, string FullName, string Email, string? RelatedUrl, string Content, string ConsentPolicyVersion, DateTime? AcknowledgedAtUtc = null, DateTime? DueAtUtc = null, bool IsOverdue = false, bool AcknowledgedLate = false);
public sealed record ComplaintPage(IReadOnlyList<ComplaintListItem> Items, int Page, int PageSize, int TotalCount);

public interface IComplaintRepository
{
    Task Add(ComplaintSubmission complaint, CancellationToken ct);
    Task<ComplaintPage> List(int page, int pageSize, ComplaintStatus? status, bool overdue, DateTime nowUtc, IReadOnlySet<DateOnly>? holidays, CancellationToken ct);
    Task<ComplaintDetail?> Get(Guid id, CancellationToken ct);
    Task<ComplaintDetail?> Acknowledge(Guid id, DateTime nowUtc, string subject, CancellationToken ct);
    Task<ComplaintDetail?> ChangeStatus(Guid id, ComplaintStatus status, CancellationToken ct);
}

public interface IComplaintRateLimiter { Task<int?> Acquire(string digest, CancellationToken ct); }

public sealed class ComplaintUnauthorizedException : Exception;
public sealed class ComplaintForbiddenException : Exception;
public sealed class ComplaintStatusConflictException : Exception;

public sealed class ComplaintService(IComplaintRepository repository, IAdminPermissionReader permissions, TimeProvider clock, IReadOnlySet<DateOnly>? holidays = null)
{
    public const string ManagePermission = "complaints.manage";
    public async Task<ComplaintCreated?> Submit(ComplaintSubmissionInput input, string digest, CancellationToken ct)
    {
        var fullName = input.FullName?.Trim();
        var email = input.Email?.Trim();
        var relatedUrl = string.IsNullOrWhiteSpace(input.RelatedUrl) ? null : input.RelatedUrl.Trim();
        var content = input.Content?.Trim();
        var policy = input.ConsentPolicyVersion?.Trim();
        if (fullName is { Length: > 200 } || string.IsNullOrWhiteSpace(fullName) ||
            email is null || email.Length is < 1 or > 254 || email.Any(char.IsWhiteSpace) || !email.Contains('@') || !MailAddress.TryCreate(email, out _) ||
            relatedUrl is { Length: > 2048 } || !ValidUrl(relatedUrl) ||
            content is { Length: > 10000 } || string.IsNullOrWhiteSpace(content) || !input.Consent ||
            string.IsNullOrWhiteSpace(policy) || policy.Length > 100)
            throw new ArgumentException("Complaint request is invalid.", "request");
        if (!string.IsNullOrEmpty(input.Website)) return null;
        var entity = new ComplaintSubmission(fullName, email, relatedUrl, content, policy, digest, clock.GetUtcNow().UtcDateTime);
        await repository.Add(entity, ct);
        return new(entity.Id);
    }
    public async Task<ComplaintPage> List(string? subject, int page, int pageSize, string? status, bool overdue, CancellationToken ct)
    {
        await Authorize(subject, ct);
        if (page < 1 || pageSize is < 1 or > 100) throw new ArgumentException("Pagination is invalid.", "query");
        ComplaintStatus? parsed = null;
        if (status is not null)
        {
            if (!Enum.TryParse<ComplaintStatus>(status, false, out var parsedStatus) || !Enum.IsDefined(parsedStatus)) throw new ArgumentException("Status is invalid.", "status");
            parsed = parsedStatus;
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var result = await repository.List(page, pageSize, parsed, overdue, now, holidays, ct);
        return result with { Items = result.Items.Select(x => Enrich(x, now)).ToArray() };
    }
    public async Task<ComplaintDetail?> Get(string? subject, Guid id, CancellationToken ct)
    {
        await Authorize(subject, ct);
        var detail = await repository.Get(id, ct);
        return detail is null ? null : Enrich(detail, clock.GetUtcNow().UtcDateTime);
    }
    public async Task<ComplaintDetail?> Acknowledge(string? subject, Guid id, CancellationToken ct)
    {
        await Authorize(subject, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var result = await repository.Acknowledge(id, now, subject!, ct);
        return result is null ? null : Enrich(result, now);
    }
    public async Task<ComplaintDetail?> ChangeStatus(string? subject, Guid id, string? status, CancellationToken ct)
    {
        await Authorize(subject, ct);
        if (string.IsNullOrWhiteSpace(status)) throw new ArgumentException("Status is required.", "status");
        if (!Enum.TryParse<ComplaintStatus>(status, false, out var target) || target == ComplaintStatus.New || !Enum.IsDefined(target))
            throw new ComplaintStatusConflictException();
        var now = clock.GetUtcNow().UtcDateTime;
        var result = await repository.ChangeStatus(id, target, ct);
        return result is null ? null : Enrich(result, now);
    }
    private ComplaintListItem Enrich(ComplaintListItem x, DateTime now)
    {
        var due = ComplaintDeadlineCalculator.Calculate(x.CreatedAtUtc, holidays);
        return x with { DueAtUtc = due, IsOverdue = x.AcknowledgedAtUtc is null && now > due, AcknowledgedLate = x.AcknowledgedAtUtc > due };
    }
    private ComplaintDetail Enrich(ComplaintDetail x, DateTime now)
    {
        var due = ComplaintDeadlineCalculator.Calculate(x.CreatedAtUtc, holidays);
        return x with { DueAtUtc = due, IsOverdue = x.AcknowledgedAtUtc is null && now > due, AcknowledgedLate = x.AcknowledgedAtUtc > due };
    }
    private async Task Authorize(string? subject, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject)) throw new ComplaintUnauthorizedException();
        if (!await permissions.HasPermission(subject, ManagePermission, ct)) throw new ComplaintForbiddenException();
    }
    private static bool ValidUrl(string? value) => value is null || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
