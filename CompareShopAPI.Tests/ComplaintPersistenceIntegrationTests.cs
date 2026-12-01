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
            await using (var db = new CompareShopDbContext(options)) await MigrationTestHelpers.MigrateToLatestAsync(db);
            await using (var db = new CompareShopDbContext(options))
            {
                var permission = await db.AdminPermissions.SingleAsync(x => x.Key == ComplaintService.ManagePermission);
                var superAdmin = await db.AdminRoles.SingleAsync(x => x.Name == "Super Admin");
                Assert.True(await db.AdminRolePermissions.AnyAsync(x => x.RoleId == superAdmin.Id && x.PermissionId == permission.Id));
                Assert.Contains("20261201092718_AddComplaintSubmissions", await db.Database.GetAppliedMigrationsAsync());
            }
            var complaint = new ComplaintSubmission("A Person", "person@example.com", "https://example.test/item", "Report body", "policy-1", "digest", DateTime.UtcNow);
            await using (var db = new CompareShopDbContext(options))
            {
                var repository = new EfComplaintRepository(db);
                await repository.Add(complaint, default);
                var page = await repository.List(1, 10, ComplaintStatus.New, default);
                Assert.Equal(1, page.TotalCount);
                Assert.Equal(complaint.Id, Assert.Single(page.Items).Id);
                var detail = await repository.Get(complaint.Id, default);
                Assert.Equal("Report body", detail!.Content);
                Assert.Equal("policy-1", detail.ConsentPolicyVersion);
                Assert.Equal("digest", await db.ComplaintSubmissions.Where(x => x.Id == complaint.Id).Select(x => x.ClientIpDigest).SingleAsync());
            }
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }
}
