namespace CompareShopAPI.Domain.Admin;

public sealed class AffiliateReportSyncJob
{
    private AffiliateReportSyncJob() { }
    public AffiliateReportSyncJob(Guid id, int networkId, DateTime requestedAtUtc)
    { Id = id; NetworkId = networkId; Status = "queued"; RequestedAtUtc = NormalizeUtc(requestedAtUtc); }
    public Guid Id { get; private set; }
    public int NetworkId { get; private set; }
    public string Status { get; private set; } = "queued";
    public DateTime RequestedAtUtc { get; private set; }
    public DateTime? StartedAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
    public string? ErrorCode { get; private set; }
    public void Start(DateTime nowUtc) { Status = "running"; StartedAtUtc = nowUtc; }
    public void Succeed(DateTime nowUtc) { Status = "succeeded"; CompletedAtUtc = nowUtc; ErrorCode = null; }
    public void Fail(string errorCode, DateTime nowUtc) { Status = "failed"; CompletedAtUtc = nowUtc; ErrorCode = errorCode; }
    private static DateTime NormalizeUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
