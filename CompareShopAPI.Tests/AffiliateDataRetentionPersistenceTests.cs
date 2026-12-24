using CompareShopAPI.Domain.Complaints;
using CompareShopAPI.Infrastructure.Persistence;
using CompareShopAPI.Infrastructure.Retention;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CompareShopAPI.Tests;

[Collection(SqlServerTestCollection.Name)]
public sealed class AffiliateDataRetentionPersistenceTests(SqlServerTestFixture sqlServer)
{
    [Fact]
    public async Task DeletesOnlyRowsStrictlyBeforeCutoffAndLimitsEachSqlBatch()
    {
        var connection = new SqlConnectionStringBuilder(sqlServer.ConnectionString) { InitialCatalog = $"CompareShopRetention_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var cutoff = new DateTime(2025, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        var masterConnection = new SqlConnectionStringBuilder(connection) { InitialCatalog = "master" }.ConnectionString;
        try
        {
            await using (var sql = new SqlConnection(masterConnection))
            {
                await sql.OpenAsync();
                await using var create = sql.CreateCommand();
                create.CommandText = $"CREATE DATABASE [{new SqlConnectionStringBuilder(connection).InitialCatalog}]";
                await create.ExecuteNonQueryAsync();
            }
            await using (var db = new CompareShopDbContext(options))
            {
                await db.Database.ExecuteSqlRawAsync("CREATE TABLE dbo.AffiliateClicks (Id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY, ClickedAtUtc datetime2 NOT NULL)");
                await db.Database.ExecuteSqlRawAsync("CREATE TABLE dbo.ComplaintSubmissions (Id uniqueidentifier NOT NULL PRIMARY KEY, CreatedAtUtc datetime2 NOT NULL, Status nvarchar(20) NOT NULL)");
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.AffiliateClicks (ClickedAtUtc) SELECT TOP (1001) {cutoff.AddTicks(-1)} FROM sys.all_objects a CROSS JOIN sys.all_objects b");
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.AffiliateClicks (ClickedAtUtc) VALUES ({cutoff}), ({cutoff.AddTicks(1)})");
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.ComplaintSubmissions (Id, CreatedAtUtc, Status) VALUES ({Guid.NewGuid()}, {cutoff.AddTicks(-1)}, {"Closed"}), ({Guid.NewGuid()}, {cutoff.AddTicks(-1)}, {"InProgress"}), ({Guid.NewGuid()}, {cutoff}, {"Closed"})");
            }

            await using (var db = new CompareShopDbContext(options))
            {
                var store = new EfAffiliateDataRetentionStore(db);
                Assert.Equal(1_000, await store.DeleteExpiredClicks(cutoff, 1_000, default));
                Assert.Equal(1, await store.DeleteExpiredClicks(cutoff, 1_000, default));
                Assert.Equal(1, await store.DeleteClosedExpiredComplaints(cutoff, 1_000, default));
                Assert.Equal(1, await store.CountOpenExpiredComplaints(cutoff, default));
                Assert.Equal(2, await db.AffiliateClicks.CountAsync());
                Assert.Equal(2, await db.ComplaintSubmissions.CountAsync());
                Assert.Equal(1, await db.ComplaintSubmissions.CountAsync(x => x.Status == ComplaintStatus.InProgress));
            }
        }
        finally
        {
            await using var sql = new SqlConnection(masterConnection);
            await sql.OpenAsync();
            await using var drop = sql.CreateCommand();
            var databaseName = new SqlConnectionStringBuilder(connection).InitialCatalog;
            drop.CommandText = $"IF DB_ID(N'{databaseName}') IS NOT NULL BEGIN ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}]; END";
            await drop.ExecuteNonQueryAsync();
        }
    }
}
