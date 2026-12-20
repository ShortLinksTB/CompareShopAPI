using CompareShopAPI.Application.Complaints;
using CompareShopAPI.Domain.Complaints;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CompareShopAPI.Infrastructure.Complaints;

public sealed class EfComplaintRepository(CompareShopDbContext db) : IComplaintRepository
{
    public async Task Add(ComplaintSubmission complaint, CancellationToken ct)
    {
        db.ComplaintSubmissions.Add(complaint);
        await db.SaveChangesAsync(ct);
    }
    public async Task<ComplaintPage> List(int page, int pageSize, ComplaintStatus? status, bool overdue, DateTime nowUtc, IReadOnlySet<DateOnly>? holidays, CancellationToken ct)
    {
        var query = db.ComplaintSubmissions.AsNoTracking().Where(x => status == null || x.Status == status);
        if (overdue)
        {
            var candidatesQuery = query.Where(x => x.AcknowledgedAtUtc == null);
            var offset = ((long)page - 1) * pageSize;
            var pageCandidates = new List<(Guid Id, DateTime CreatedAtUtc, string Status)>();
            var overdueTotal = 0;
            DateTime? cursorCreatedAt = null;
            Guid cursorId = default;
            while (true)
            {
                var batchQuery = candidatesQuery;
                if (cursorCreatedAt is { } createdAt)
                    batchQuery = batchQuery.Where(x => x.CreatedAtUtc < createdAt || x.CreatedAtUtc == createdAt && x.Id.CompareTo(cursorId) > 0);
                var batch = await batchQuery.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                    .Take(500).Select(x => new { x.Id, x.CreatedAtUtc, x.Status }).ToListAsync(ct);
                foreach (var candidate in batch)
                {
                    if (nowUtc <= ComplaintDeadlineCalculator.Calculate(candidate.CreatedAtUtc, holidays)) continue;
                    if (overdueTotal >= offset && overdueTotal < offset + pageSize)
                        pageCandidates.Add((candidate.Id, candidate.CreatedAtUtc, candidate.Status.ToString()));
                    overdueTotal++;
                }
                if (batch.Count < 500) break;
                var last = batch[^1];
                cursorCreatedAt = last.CreatedAtUtc;
                cursorId = last.Id;
            }

            var ids = pageCandidates.Select(x => x.Id).ToArray();
            var pageRows = await db.ComplaintSubmissions.AsNoTracking().Where(x => ids.Contains(x.Id))
                .Select(x => new ComplaintListItem(x.Id, x.CreatedAtUtc, x.Status.ToString(), x.FullName, x.Email, x.RelatedUrl, x.AcknowledgedAtUtc))
                .ToDictionaryAsync(x => x.Id, ct);
            return new(pageCandidates.Where(x => pageRows.ContainsKey(x.Id)).Select(x => pageRows[x.Id]).ToArray(), page, pageSize, overdueTotal);
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new ComplaintListItem(x.Id, x.CreatedAtUtc, x.Status.ToString(), x.FullName, x.Email, x.RelatedUrl, x.AcknowledgedAtUtc)).ToListAsync(ct);
        return new(rows, page, pageSize, total);
    }
    public Task<ComplaintDetail?> Get(Guid id, CancellationToken ct) => db.ComplaintSubmissions.AsNoTracking()
        .Where(x => x.Id == id)
        .Select(x => new ComplaintDetail(x.Id, x.CreatedAtUtc, x.Status.ToString(), x.FullName, x.Email, x.RelatedUrl, x.Content, x.ConsentPolicyVersion, x.AcknowledgedAtUtc))
        .SingleOrDefaultAsync(ct);

    public async Task<ComplaintDetail?> Acknowledge(Guid id, DateTime nowUtc, string subject, CancellationToken ct)
    {
        await db.ComplaintSubmissions.Where(x => x.Id == id && x.Status == ComplaintStatus.New && x.AcknowledgedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AcknowledgedAtUtc, nowUtc)
                .SetProperty(x => x.AcknowledgedBySubject, subject).SetProperty(x => x.Status, ComplaintStatus.InProgress), ct);
        var tracked = db.ComplaintSubmissions.Local.SingleOrDefault(x => x.Id == id);
        if (tracked is not null) db.Entry(tracked).State = EntityState.Detached;
        return await Get(id, ct);
    }

    public async Task<ComplaintDetail?> ChangeStatus(Guid id, ComplaintStatus status, CancellationToken ct)
    {
        var entity = await db.ComplaintSubmissions.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (entity is null) return null;
        if (!entity.TransitionTo(status)) throw new ComplaintStatusConflictException();
        await db.SaveChangesAsync(ct);
        return await Get(id, ct);
    }
}
