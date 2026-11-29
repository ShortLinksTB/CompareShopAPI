using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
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
