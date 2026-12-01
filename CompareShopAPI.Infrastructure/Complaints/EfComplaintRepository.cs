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
    public async Task<ComplaintPage> List(int page, int pageSize, ComplaintStatus? status, CancellationToken ct)
    {
        var query = db.ComplaintSubmissions.AsNoTracking().Where(x => status == null || x.Status == status);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.CreatedAtUtc).ThenBy(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new ComplaintListItem(x.Id, x.CreatedAtUtc, x.Status.ToString(), x.FullName, x.Email, x.RelatedUrl)).ToListAsync(ct);
        return new(rows, page, pageSize, total);
    }
    public Task<ComplaintDetail?> Get(Guid id, CancellationToken ct) => db.ComplaintSubmissions.AsNoTracking()
        .Where(x => x.Id == id)
        .Select(x => new ComplaintDetail(x.Id, x.CreatedAtUtc, x.Status.ToString(), x.FullName, x.Email, x.RelatedUrl, x.Content, x.ConsentPolicyVersion))
        .SingleOrDefaultAsync(ct);
}
