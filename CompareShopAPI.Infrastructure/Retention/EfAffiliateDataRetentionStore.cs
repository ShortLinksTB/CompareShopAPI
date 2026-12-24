using CompareShopAPI.Application.Retention;
using CompareShopAPI.Domain.Complaints;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CompareShopAPI.Infrastructure.Retention;

public sealed class EfAffiliateDataRetentionStore(CompareShopDbContext db) : IAffiliateDataRetentionStore
{
    public Task<int> DeleteExpiredClicks(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken) =>
        db.AffiliateClicks.Where(x => x.ClickedAtUtc < cutoffUtc)
            .OrderBy(x => x.ClickedAtUtc).ThenBy(x => x.Id)
            .Take(batchSize).ExecuteDeleteAsync(cancellationToken);

    public Task<int> DeleteClosedExpiredComplaints(DateTime cutoffUtc, int batchSize, CancellationToken cancellationToken) =>
        db.ComplaintSubmissions.Where(x => x.CreatedAtUtc < cutoffUtc && x.Status == ComplaintStatus.Closed)
            .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Take(batchSize).ExecuteDeleteAsync(cancellationToken);

    public Task<int> CountOpenExpiredComplaints(DateTime cutoffUtc, CancellationToken cancellationToken) =>
        db.ComplaintSubmissions.CountAsync(x => x.CreatedAtUtc < cutoffUtc && x.Status != ComplaintStatus.Closed, cancellationToken);
}
