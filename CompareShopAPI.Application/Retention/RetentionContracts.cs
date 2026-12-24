namespace CompareShopAPI.Application.Retention;

public interface IAffiliateDataRetentionStore
{
    Task<int> DeleteExpiredClicks(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken);
    Task<int> DeleteClosedExpiredComplaints(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken);
    Task<int> CountOpenExpiredComplaints(DateTime cutoffUtc, CancellationToken cancellationToken);
}
