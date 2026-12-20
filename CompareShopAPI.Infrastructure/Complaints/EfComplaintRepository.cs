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
            var candidates = await query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
                .Select(x => new ComplaintListItem(x.Id, x.CreatedAtUtc, x.Status.ToString(), x.FullName, x.Email, x.RelatedUrl, x.AcknowledgedAtUtc)).ToListAsync(ct);
            var filtered = candidates.Where(x => x.AcknowledgedAtUtc is null && nowUtc > ComplaintDeadlineCalculator.Calculate(x.CreatedAtUtc, holidays)).ToArray();
            var filteredPage = filtered.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
            return new(filteredPage, page, pageSize, filtered.Length);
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
