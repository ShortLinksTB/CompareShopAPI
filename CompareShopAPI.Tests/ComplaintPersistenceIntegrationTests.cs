using CompareShopAPI.Application.Complaints;
using CompareShopAPI.Domain.Complaints;
using CompareShopAPI.Infrastructure.Complaints;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CompareShopAPI.Tests;

[Collection(SqlServerTestCollection.Name)]
public sealed class ComplaintPersistenceIntegrationTests(SqlServerTestFixture sqlServer)
{
    [Fact]
    public async Task Complaint_migration_and_repository_persist_list_and_detail_without_cross_table_changes()
    {
        var connection = new SqlConnectionStringBuilder(sqlServer.ConnectionString) { InitialCatalog = $"CompareShopComplaint_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        try
        {
            var legacyId = Guid.NewGuid();
            await using (var db = new CompareShopDbContext(options))
            {
                await db.Database.MigrateAsync("20261118170350_AddCountryAndNullableCatalogCountryIds");
                await CountrySeed.SeedInitialAsync(db, typeof(CompareShopAPI.Api.Catalog.CatalogSeedCommand).Assembly);
                await db.Database.MigrateAsync("20261118170355_AssignLegacyCatalogSeedRowsToVN");
                await db.Database.MigrateAsync("20261201092718_AddComplaintSubmissions");
                var createdAt = DateTime.UtcNow;
                const string status = "New", name = "Legacy", email = "legacy@example.com", content = "Old complaint", policy = "v1";
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.ComplaintSubmissions (Id, CreatedAtUtc, Status, FullName, Email, Content, ConsentPolicyVersion) VALUES ({legacyId}, {createdAt}, {status}, {name}, {email}, {content}, {policy})");
                await MigrationTestHelpers.MigrateToLatestAsync(db);
                var legacy = await db.ComplaintSubmissions.SingleAsync(x => x.Id == legacyId);
                Assert.Null(legacy.AcknowledgedAtUtc);
                Assert.Null(legacy.AcknowledgedBySubject);
            }
            await using (var db = new CompareShopDbContext(options))
            {
                var permission = await db.AdminPermissions.SingleAsync(x => x.Key == ComplaintService.ManagePermission);
                var superAdmin = await db.AdminRoles.SingleAsync(x => x.Name == "Super Admin");
                Assert.True(await db.AdminRolePermissions.AnyAsync(x => x.RoleId == superAdmin.Id && x.PermissionId == permission.Id));
                Assert.Contains("20261201092718_AddComplaintSubmissions", await db.Database.GetAppliedMigrationsAsync());
                Assert.Contains("20261220170000_AddComplaintAcknowledgement", await db.Database.GetAppliedMigrationsAsync());
            }
            var complaint = new ComplaintSubmission("A Person", "person@example.com", "https://example.test/item", "Report body", "policy-1", "digest", DateTime.UtcNow);
            await using (var db = new CompareShopDbContext(options))
            {
                var repository = new EfComplaintRepository(db);
                await repository.Add(complaint, default);
                var page = await repository.List(1, 10, ComplaintStatus.New, false, DateTime.UtcNow, null, default);
                Assert.Equal(2, page.TotalCount);
                Assert.Contains(page.Items, item => item.Id == complaint.Id);
                var detail = await repository.Get(complaint.Id, default);
                Assert.Equal("Report body", detail!.Content);
                Assert.Equal("policy-1", detail.ConsentPolicyVersion);
                Assert.Equal("digest", await db.ComplaintSubmissions.Where(x => x.Id == complaint.Id).Select(x => x.ClientIpDigest).SingleAsync());
                var acknowledgedAt = DateTime.UtcNow;
                var acknowledged = await repository.Acknowledge(complaint.Id, acknowledgedAt, "admin-sub", default);
                Assert.Equal("InProgress", acknowledged!.Status);
                Assert.Equal("admin-sub", await db.ComplaintSubmissions.Where(x => x.Id == complaint.Id).Select(x => x.AcknowledgedBySubject).SingleAsync());
                var repeated = await repository.Acknowledge(complaint.Id, acknowledgedAt.AddMinutes(1), "other-sub", default);
                Assert.Equal(acknowledgedAt, repeated!.AcknowledgedAtUtc);
                Assert.Equal("admin-sub", await db.ComplaintSubmissions.Where(x => x.Id == complaint.Id).Select(x => x.AcknowledgedBySubject).SingleAsync());
                Assert.Equal("Responded", (await repository.ChangeStatus(complaint.Id, ComplaintStatus.Responded, default))!.Status);
                await Assert.ThrowsAsync<ComplaintStatusConflictException>(() => repository.ChangeStatus(complaint.Id, ComplaintStatus.InProgress, default));
            }
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }
}
