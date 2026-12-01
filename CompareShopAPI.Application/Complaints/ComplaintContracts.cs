using System.Net.Mail;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.Complaints;

namespace CompareShopAPI.Application.Complaints;

public sealed record ComplaintSubmissionInput(string? FullName, string? Email, string? RelatedUrl, string? Content, bool Consent, string? ConsentPolicyVersion, string? Website);
public sealed record ComplaintCreated(Guid ReferenceId);
public sealed record ComplaintListItem(Guid Id, DateTime CreatedAtUtc, string Status, string FullName, string Email, string? RelatedUrl);
public sealed record ComplaintDetail(Guid Id, DateTime CreatedAtUtc, string Status, string FullName, string Email, string? RelatedUrl, string Content, string ConsentPolicyVersion);
public sealed record ComplaintPage(IReadOnlyList<ComplaintListItem> Items, int Page, int PageSize, int TotalCount);

public interface IComplaintRepository
{
    Task Add(ComplaintSubmission complaint, CancellationToken ct);
    Task<ComplaintPage> List(int page, int pageSize, ComplaintStatus? status, CancellationToken ct);
    Task<ComplaintDetail?> Get(Guid id, CancellationToken ct);
}

public interface IComplaintRateLimiter { Task<int?> Acquire(string digest, CancellationToken ct); }

public sealed class ComplaintUnauthorizedException : Exception;
public sealed class ComplaintForbiddenException : Exception;

public sealed class ComplaintService(IComplaintRepository repository, IAdminPermissionReader permissions, TimeProvider clock)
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
    public async Task<ComplaintPage> List(string? subject, int page, int pageSize, string? status, CancellationToken ct)
    {
        await Authorize(subject, ct);
        if (page < 1 || pageSize is < 1 or > 100) throw new ArgumentException("Pagination is invalid.", "query");
        ComplaintStatus? parsed = null;
        if (status is not null)
        {
            if (!Enum.TryParse<ComplaintStatus>(status, false, out var parsedStatus) || !Enum.IsDefined(parsedStatus)) throw new ArgumentException("Status is invalid.", "status");
            parsed = parsedStatus;
        }
        return await repository.List(page, pageSize, parsed, ct);
    }
    public async Task<ComplaintDetail?> Get(string? subject, Guid id, CancellationToken ct)
    {
        await Authorize(subject, ct);
        return await repository.Get(id, ct);
    }
    private async Task Authorize(string? subject, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject)) throw new ComplaintUnauthorizedException();
        if (!await permissions.HasPermission(subject, ManagePermission, ct)) throw new ComplaintForbiddenException();
    }
    private static bool ValidUrl(string? value) => value is null || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
