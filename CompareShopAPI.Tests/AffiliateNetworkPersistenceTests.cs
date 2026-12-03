using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Domain.UserCommerce;
using CompareShopAPI.Infrastructure.Admin;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CompareShopAPI.Tests;

[Collection(SqlServerTestCollection.Name)]
public sealed class AffiliateNetworkPersistenceTests(SqlServerTestFixture fixture)
{
    [Fact]
    public async Task Admin_endpoints_enforce_permission_and_filter_page_csv_and_persist_history()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"AffiliateNetwork_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var actor = $"network-admin-{Guid.NewGuid():N}";
        var viewer = $"network-viewer-{Guid.NewGuid():N}";
        try
        {
            await using (var setup = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(setup);
                var platform = new AffiliatePlatform("Test Network", "TEST NETWORK", null, null, DateTime.UtcNow);
                platform.ConfigureNetwork("test-network", "fake-adapter", true, "AffiliateNetworks:Test:Key");
                setup.AffiliatePlatforms.Add(platform);
                setup.AddRange(new User(actor, DateTime.UtcNow), new User(viewer, DateTime.UtcNow));
                var role = new AdminRole { Name = $"Network Admin {Guid.NewGuid():N}" };
                setup.AdminRoles.Add(role);
                var permission = await setup.AdminPermissions.SingleAsync(x => x.Key == AdminPermissions.AffiliateNetworksManage);
                await setup.SaveChangesAsync();
                setup.AdminRolePermissions.Add(new AdminRolePermission { RoleId = role.Id, PermissionId = permission.Id });
                setup.AdminUserRoles.Add(new AdminUserRole { UserId = (await setup.Users.SingleAsync(x => x.KeycloakSubject == actor)).Id, RoleId = role.Id });
                await setup.SaveChangesAsync();
                var repository = new EfAffiliateNetworkRepository(setup);
                var request = new CreateNetworkLinkRequest("campaign-1", ["https://shop.test/a", "https://shop.test/b"]);
                await repository.SaveLinkHistory(platform.Id, "test-network", "campaign-1", "Campaign", request,
                    [new(request.Urls[0], "https://track.test/a", "https://short.test/a", "success", null), new(request.Urls[1], null, null, "error", "affiliate_network.upstream_unauthorized")],
                    actor, DateTime.UtcNow, default);
                var todayInVietnam = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
                var accessTrade = await setup.AffiliatePlatforms.SingleAsync(x => x.Code == "accesstrade");
                setup.AffiliateReportDaily.Add(new(accessTrade.Id, todayInVietnam, 3, 10m, 20m, 30m, DateTime.UtcNow));
                setup.AffiliateNetworkLinks.Add(new AffiliateNetworkLink(accessTrade.Id, "campaign-1", "Campaign", "https://shop.test/report",
                    "https://track.test/report", "https://short.test/report", null, null, null, null, null, null, null, null, null,
                    "success", null, actor, DateTime.UtcNow));
                await setup.SaveChangesAsync();
            }
            var settings = new Dictionary<string, string?> { ["ConnectionStrings:CompareShopDb"] = connection };
            await using var app = new ApiFactory(settings: settings, signing: true);
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: viewer));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/admin/affiliate-networks")).StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: actor));
            var networks = await client.GetFromJsonAsync<NetworkListResponse>("/admin/affiliate-networks");
            Assert.Contains(networks!.Items, x => x.Code == "test-network" && x.Integrated == false);
            var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)).ToString("yyyy-MM-dd");
            using var overviewResponse = await client.GetAsync($"/admin/affiliate-networks/accesstrade/overview?granularity=day&from={today}&to={today}");
            Assert.Equal(HttpStatusCode.OK, overviewResponse.StatusCode);
            var overview = await overviewResponse.Content.ReadFromJsonAsync<AffiliateReportOverview>();
            Assert.Equal(3, overview!.Totals.Orders);
            Assert.Equal(30m, overview.Totals.Revenue);
            Assert.Equal(1, overview.Totals.LinksCreated);
            Assert.Contains("reports", overview.Capabilities);
            Assert.False(overview.PreviousPeriod.HasData);
            Assert.Equal(0m, overview.PreviousPeriod.Revenue);
            using var syncResponse = await client.PostAsync("/admin/affiliate-networks/accesstrade/sync", null);
            Assert.Equal(HttpStatusCode.Accepted, syncResponse.StatusCode);
            var sync = await syncResponse.Content.ReadFromJsonAsync<AffiliateSyncJobResult>();
            Assert.NotNull(sync);
            using var duplicateSync = await client.PostAsync("/admin/affiliate-networks/accesstrade/sync", null);
            Assert.Equal(HttpStatusCode.Conflict, duplicateSync.StatusCode);
            var page = await client.GetFromJsonAsync<NetworkLinkPage>("/admin/affiliate-networks/test-network/links?page=1&pageSize=1");
            Assert.Equal(2, page!.TotalItems);
            Assert.Single(page.Items);
            var errors = await client.GetFromJsonAsync<NetworkLinkPage>("/admin/affiliate-networks/test-network/links?status=error");
            Assert.Equal("error", Assert.Single(errors!.Items).Status);
            using var csv = await client.GetAsync("/admin/affiliate-networks/test-network/links?format=csv&page=2&pageSize=1");
            Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
            var csvText = await csv.Content.ReadAsStringAsync();
            Assert.Contains("Campaign", csvText);
            Assert.Contains("affiliate_network.upstream_unauthorized", csvText);
            Assert.Contains("https://shop.test/a", csvText);
            Assert.Contains("https://shop.test/b", csvText);
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            if (await cleanup.Database.CanConnectAsync()) await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Migration_backfills_collision_safe_codes_and_creates_only_network_history_table()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"AffiliateNetworkMigration_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        try
        {
            await using var db = new CompareShopDbContext(options);
            await db.Database.MigrateAsync("20261118170350_AddCountryAndNullableCatalogCountryIds");
            await CountrySeed.SeedInitialAsync(db, typeof(CompareShopAPI.Api.Catalog.CatalogSeedCommand).Assembly);
            await db.Database.MigrateAsync("20261118170355_AssignLegacyCatalogSeedRowsToVN");
            await db.Database.MigrateAsync("20261118171102_AddAffiliatePlatforms");
            await db.Database.ExecuteSqlRawAsync("INSERT dbo.AffiliatePlatforms(Name,NormalizedName,CreatedAtUtc,UpdatedAtUtc) VALUES (N'A B',N'A B',SYSUTCDATETIME(),SYSUTCDATETIME()),(N'A-B',N'A-B',SYSUTCDATETIME(),SYSUTCDATETIME())");
            await MigrationTestHelpers.MigrateToLatestAsync(db);
            var codes = await db.AffiliatePlatforms.AsNoTracking().Select(x => x.Code).ToArrayAsync();
            Assert.Equal(3, codes.Length);
            Assert.Equal(2, codes.Count(code => code.StartsWith("a-b-", StringComparison.Ordinal)));
            Assert.Contains("accesstrade", codes);
            Assert.Equal(3, codes.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            var historyTable = await db.Database.SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.AffiliateNetworkLinks', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync();
            Assert.Equal(1, historyTable);
            var adminRole = await db.AdminRoles.SingleAsync(role => role.Name == "Super Admin");
            var operatorRole = await db.AdminRoles.SingleAsync(role => role.Name == "Operator");
            var permission = await db.AdminPermissions.SingleAsync(item => item.Key == AdminPermissions.AffiliateNetworksManage);
            Assert.True(await db.AdminRolePermissions.AnyAsync(item => item.RoleId == adminRole.Id && item.PermissionId == permission.Id));
            Assert.False(await db.AdminRolePermissions.AnyAsync(item => item.RoleId == operatorRole.Id && item.PermissionId == permission.Id));

            var accessTradeId = await db.AffiliatePlatforms.Where(x => x.Code == "accesstrade").Select(x => x.Id).SingleAsync();
            var reports = new EfAffiliateNetworkRepository(db);
            var queued = await reports.EnqueueSync("accesstrade", DateTime.UtcNow, TimeSpan.FromSeconds(60), default);
            Assert.Equal("queued", queued.Status);
            var duplicate = await Assert.ThrowsAsync<AffiliateNetworkException>(() => reports.EnqueueSync("accesstrade", DateTime.UtcNow, TimeSpan.FromSeconds(60), default));
            Assert.Equal("affiliate_network.sync_in_progress", duplicate.Code);
            var claimed = await reports.ClaimNext(DateTime.UtcNow, default);
            Assert.NotNull(claimed);
            Assert.Equal(queued.SyncId, claimed!.Id);
            var reportDate = new DateOnly(2026, 12, 2);
            await reports.CompleteJob(queued.SyncId, [new(reportDate, 4, 10m, 20m, 30m)], DateTime.UtcNow, default);
            await reports.CompleteJob(queued.SyncId, [new(reportDate, 5, 11m, 21m, 31m)], DateTime.UtcNow.AddMinutes(1), default);
            Assert.Equal(1, await db.AffiliateReportDaily.CountAsync(x => x.NetworkId == accessTradeId && x.Date == reportDate));
            var snapshot = await db.AffiliateReportDaily.SingleAsync(x => x.NetworkId == accessTradeId && x.Date == reportDate);
            Assert.Equal(5, snapshot.Orders);
            Assert.Equal(11m, snapshot.RevenuePending);
            Assert.Equal(21m, snapshot.RevenueApproved);
            Assert.Equal(31m, snapshot.RevenueRejected);
            Assert.Equal("succeeded", await db.AffiliateReportSyncJobs.Where(x => x.Id == queued.SyncId).Select(x => x.Status).SingleAsync());
            db.AffiliateNetworkLinks.Add(new AffiliateNetworkLink(accessTradeId, "campaign", null, "https://shop.test/item", null, null,
                null, null, null, null, null, null, null, null, null, "success", null, "migration-test",
                new DateTime(2026, 12, 1, 17, 30, 0, DateTimeKind.Utc)));
            await db.SaveChangesAsync();
            var overview = await reports.ReadOverview(accessTradeId, reportDate, reportDate, new DateTime(2026, 12, 1, 17, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 12, 2, 17, 0, 0, DateTimeKind.Utc), default);
            Assert.True(overview.HasReportData);
            Assert.Equal((1, 5, 32m), overview.Daily[reportDate]);
            Assert.Equal(1, await reports.CountSuccessfulLinks(accessTradeId, new DateTime(2026, 12, 1, 17, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 12, 2, 17, 0, 0, DateTimeKind.Utc), default));
            var cooldown = await Assert.ThrowsAsync<AffiliateNetworkException>(() => reports.EnqueueSync("accesstrade", DateTime.UtcNow,
                TimeSpan.FromSeconds(60), default));
            Assert.Equal("affiliate_network.rate_limited", cooldown.Code);
            Assert.Empty(await reports.EnqueueScheduled(new HashSet<string>(StringComparer.OrdinalIgnoreCase), DateTime.UtcNow, default));
            var scheduled = await reports.EnqueueScheduled(new HashSet<string>(["accesstrade"], StringComparer.OrdinalIgnoreCase), DateTime.UtcNow, default);
            Assert.Single(scheduled);
            Assert.Empty(await reports.EnqueueScheduled(new HashSet<string>(["accesstrade"], StringComparer.OrdinalIgnoreCase), DateTime.UtcNow, default));
            var scheduledJob = await reports.ClaimNext(DateTime.UtcNow, default);
            Assert.NotNull(scheduledJob);
            await reports.FailJob(scheduledJob!.Id, "affiliate_network.sync_failed", DateTime.UtcNow, default);
            Assert.Equal("failed", await db.AffiliateReportSyncJobs.Where(x => x.Id == scheduledJob.Id).Select(x => x.Status).SingleAsync());
            Assert.Null(await reports.ClaimNext(DateTime.UtcNow, default));
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            if (await cleanup.Database.CanConnectAsync()) await cleanup.Database.EnsureDeletedAsync();
        }
    }

    private sealed record NetworkListResponse(IReadOnlyList<AffiliateNetworkListItem> Items);
}
