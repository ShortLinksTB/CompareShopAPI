namespace CompareShopAPI.Domain.Admin;

public sealed class AffiliateReportDaily
{
    private AffiliateReportDaily() { }
    public AffiliateReportDaily(int networkId, DateOnly date, int orders, decimal pending, decimal approved, decimal rejected, DateTime syncedAtUtc)
    { NetworkId = networkId; Date = date; Orders = orders; RevenuePending = pending; RevenueApproved = approved; RevenueRejected = rejected; SyncedAtUtc = syncedAtUtc; }
    public int NetworkId { get; private set; }
    public DateOnly Date { get; private set; }
    public int Orders { get; private set; }
    public decimal RevenuePending { get; private set; }
    public decimal RevenueApproved { get; private set; }
    public decimal RevenueRejected { get; private set; }
    public int? Clicks { get; private set; }
    public DateTime SyncedAtUtc { get; private set; }
    public void Replace(int orders, decimal pending, decimal approved, decimal rejected, DateTime syncedAtUtc)
    { Orders = orders; RevenuePending = pending; RevenueApproved = approved; RevenueRejected = rejected; SyncedAtUtc = syncedAtUtc; }
}
