namespace CompareShopAPI.Domain.Complaints;

public enum ComplaintStatus { New, InProgress, Responded, Closed }

public sealed class ComplaintSubmission
{
    private ComplaintSubmission() { }
    public ComplaintSubmission(string fullName, string email, string? relatedUrl, string content, string consentPolicyVersion, string? clientIpDigest, DateTime createdAtUtc)
    {
        Id = Guid.NewGuid();
        FullName = fullName;
        Email = email;
        RelatedUrl = relatedUrl;
        Content = content;
        ConsentPolicyVersion = consentPolicyVersion;
        ClientIpDigest = clientIpDigest;
        CreatedAtUtc = DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc);
        Status = ComplaintStatus.New;
    }
    public Guid Id { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public ComplaintStatus Status { get; private set; }
    public DateTime? AcknowledgedAtUtc { get; private set; }
    public string? AcknowledgedBySubject { get; private set; }
    public string FullName { get; private set; } = "";
    public string Email { get; private set; } = "";
    public string? RelatedUrl { get; private set; }
    public string Content { get; private set; } = "";
    public string ConsentPolicyVersion { get; private set; } = "";
    public string? ClientIpDigest { get; private set; }

    public bool Acknowledge(DateTime acknowledgedAtUtc, string subject)
    {
        if (AcknowledgedAtUtc is not null) return false;
        if (Status != ComplaintStatus.New) return false;
        if (string.IsNullOrWhiteSpace(subject)) throw new ArgumentException("Subject is required.", nameof(subject));
        AcknowledgedAtUtc = DateTime.SpecifyKind(acknowledgedAtUtc, DateTimeKind.Utc);
        AcknowledgedBySubject = subject;
        Status = ComplaintStatus.InProgress;
        return true;
    }

    public bool TransitionTo(ComplaintStatus target)
    {
        var valid = (Status, target) is (ComplaintStatus.New, ComplaintStatus.InProgress)
            or (ComplaintStatus.InProgress, ComplaintStatus.Responded)
            or (ComplaintStatus.Responded, ComplaintStatus.Closed)
            or (ComplaintStatus.New, ComplaintStatus.Closed)
            or (ComplaintStatus.InProgress, ComplaintStatus.Closed);
        if (valid) Status = target;
        return valid;
    }
}
