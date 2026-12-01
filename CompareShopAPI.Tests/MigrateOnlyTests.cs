using System.Diagnostics;
using CompareShopAPI.Api.Catalog;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Domain.UserCommerce;
using CompareShopAPI.Infrastructure.Persistence;
using Xunit;

namespace CompareShopAPI.Tests;

[Collection(SqlServerTestCollection.Name)]
public sealed class MigrateOnlyTests(SqlServerTestFixture sqlServer)
{
    [Fact]
    public async Task MigrateOnly_AppliesStagedMigrationsAndIsIdempotent()
    {
        var connection = new SqlConnectionStringBuilder(sqlServer.ConnectionString)
        {
            InitialCatalog = $"MigrateOnly_{Guid.NewGuid():N}"
        }.ConnectionString;

        var first = await RunMigrationProcess(connection);
        Assert.Equal(0, first.ExitCode);
        Assert.Contains("Database migration applied", first.Output);

        var second = await RunMigrationProcess(connection);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains("No pending database migrations", second.Output);

        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        await using var db = new CompareShopDbContext(options);
        var applied = await db.Database.GetAppliedMigrationsAsync();
        Assert.NotEmpty(applied);
        Assert.Contains("20261118170350_AddCountryAndNullableCatalogCountryIds", applied);
        Assert.Contains("20261118170355_AssignLegacyCatalogSeedRowsToVN", applied);
    }

    [Fact]
    public async Task MigrateOnly_WhenConnectionIsInvalid_ReturnsFailure()
    {
        var result = await RunMigrationProcess("Server=127.0.0.1,1;Database=Missing;User Id=sa;Password=invalid;Connect Timeout=1;ConnectRetryCount=0;Encrypt=False");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("One-off database migration failed", result.Output);
    }

    [Fact]
    public async Task MigrateOnly_WhenDatabaseIsPastLegacyStage_DoesNotDowngradeBeforeApplyingPendingMigrations()
    {
        var connection = new SqlConnectionStringBuilder(sqlServer.ConnectionString)
        {
            InitialCatalog = $"MigrateOnlyPastStage_{Guid.NewGuid():N}"
        }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        try
        {
            await using (var db = new CompareShopDbContext(options))
            {
                await db.Database.MigrateAsync("20261118170350_AddCountryAndNullableCatalogCountryIds");
                await CountrySeed.SeedInitialAsync(db, typeof(CatalogSeedCommand).Assembly);
                await db.Database.MigrateAsync("20261118171102_AddAffiliatePlatforms");
                await db.Database.ExecuteSqlRawAsync("INSERT dbo.AffiliatePlatforms(Name, NormalizedName, CreatedAtUtc, UpdatedAtUtc) VALUES (N'Preserved platform', N'PRESERVED PLATFORM', SYSUTCDATETIME(), SYSUTCDATETIME())");
                db.AdminPermissions.Add(new AdminPermission { Key = "affiliate_platforms.migration_sentinel" });
                await db.SaveChangesAsync();
                var roleId = await db.AdminRoles.Where(role => role.Name == "Super Admin").Select(role => role.Id).SingleAsync();
                var permissionId = await db.AdminPermissions.Where(permission => permission.Key == "affiliate_platforms.migration_sentinel").Select(permission => permission.Id).SingleAsync();
                db.AdminRolePermissions.Add(new AdminRolePermission { RoleId = roleId, PermissionId = permissionId });
                await db.SaveChangesAsync();
                Assert.Contains("20261118171102_AddAffiliatePlatforms", await db.Database.GetAppliedMigrationsAsync());
                Assert.NotEmpty(await db.Database.GetPendingMigrationsAsync());
            }

            var result = await RunMigrationProcess(connection);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("Database migration completed successfully", result.Output);

            await using var verify = new CompareShopDbContext(options);
            var appliedAfter = (await verify.Database.GetAppliedMigrationsAsync()).ToArray();
            Assert.Contains("20261118171102_AddAffiliatePlatforms", appliedAfter);
            Assert.Equal(verify.Database.GetMigrations().Last(), appliedAfter.Last());
            Assert.Equal("PRESERVED PLATFORM", await verify.AffiliatePlatforms.Where(platform => platform.Name == "Preserved platform").Select(platform => platform.NormalizedName).SingleAsync());
            var sentinelPermission = await verify.AdminPermissions.SingleAsync(permission => permission.Key == "affiliate_platforms.migration_sentinel");
            var roleIdAfter = await verify.AdminRoles.Where(role => role.Name == "Super Admin").Select(role => role.Id).SingleAsync();
            Assert.True(await verify.AdminRolePermissions.AnyAsync(link => link.RoleId == roleIdAfter && link.PermissionId == sentinelPermission.Id));
            Assert.Empty(await verify.Database.GetPendingMigrationsAsync());
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            if (await cleanup.Database.CanConnectAsync()) await cleanup.Database.EnsureDeletedAsync();
        }
    }

    private static async Task<(int ExitCode, string Output)> RunMigrationProcess(string connectionString)
    {
        var apiAssembly = Path.Combine(AppContext.BaseDirectory, "CompareShopAPI.Api.dll");
        Assert.True(File.Exists(apiAssembly), $"API assembly not found: {apiAssembly}");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(apiAssembly);
        start.ArgumentList.Add("--migrate-only");
        start.Environment["ConnectionStrings__CompareShopDb"] = connectionString;
        start.Environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = "";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start migration process.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return (process.ExitCode, await stdout + await stderr);
    }
}
