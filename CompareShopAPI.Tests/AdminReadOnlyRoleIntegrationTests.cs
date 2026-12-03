using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Domain.UserCommerce;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CompareShopAPI.Tests;

[Collection(SqlServerTestCollection.Name)]
public sealed class AdminReadOnlyRoleIntegrationTests(SqlServerTestFixture fixture)
{
    [Fact]
    public async Task Configured_role_gets_dynamic_permissions_and_cannot_write_while_other_roles_keep_existing_behavior()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"AdminReadOnlyRole_{Guid.NewGuid():N}"
        }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var readOnlySubject = $"readonly-{Guid.NewGuid():N}";
        var ordinarySubject = $"ordinary-{Guid.NewGuid():N}";
        var unconfiguredSubject = $"unconfigured-{Guid.NewGuid():N}";
        const string clientAdminRole = "{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}";
        try
        {
            await using (var setup = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(setup);
                var readOnlyRole = new AdminRole { Name = "ReadOnlyTestQC" };
                var ordinaryRole = new AdminRole { Name = "ReadOnlyTestOrdinary" };
                setup.AdminRoles.AddRange(readOnlyRole, ordinaryRole);
                var futurePermission = new AdminPermission { Key = "future.screen.read" };
                setup.AdminPermissions.Add(futurePermission);
                await setup.SaveChangesAsync();

                var unconfiguredRole = await setup.AdminRoles.SingleAsync(role => role.Name == "Viewer");
                var countriesRead = await setup.AdminPermissions.SingleAsync(permission => permission.Key == AdminPermissions.CountriesRead);
                setup.AdminRolePermissions.Add(new AdminRolePermission { RoleId = ordinaryRole.Id, PermissionId = countriesRead.Id });
                var readOnlyUser = new User(readOnlySubject, DateTime.UtcNow);
                var ordinaryUser = new User(ordinarySubject, DateTime.UtcNow);
                var unconfiguredUser = new User(unconfiguredSubject, DateTime.UtcNow);
                setup.Users.AddRange(readOnlyUser, ordinaryUser, unconfiguredUser);
                await setup.SaveChangesAsync();
                setup.AdminUserRoles.AddRange(
                    new AdminUserRole { UserId = readOnlyUser.Id, RoleId = readOnlyRole.Id },
                    new AdminUserRole { UserId = ordinaryUser.Id, RoleId = ordinaryRole.Id },
                    new AdminUserRole { UserId = unconfiguredUser.Id, RoleId = unconfiguredRole.Id });
                await setup.SaveChangesAsync();
            }

            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:CompareShopDb"] = connection,
                ["Admin:ReadOnlyRoles:0"] = "readonlytestqc"
            };
            await using var app = new ApiFactory(settings: settings, signing: true);
            using var client = app.CreateClient();

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(clientAdminRole, subject: readOnlySubject));
            var permissionsResponse = await client.GetAsync("/admin/me/permissions");
            Assert.Equal(HttpStatusCode.OK, permissionsResponse.StatusCode);
            var permissions = await permissionsResponse.Content.ReadFromJsonAsync<PermissionsResponse>();
            Assert.Contains("future.screen.read", permissions!.Permissions);
            Assert.Contains(AdminPermissions.CountriesRead, permissions.Permissions);

            using var stateBeforeGet = new CompareShopDbContext(options);
            var userCountBeforeGet = await stateBeforeGet.Users.CountAsync();
            var auditCountBeforeGet = await stateBeforeGet.AdminAuditLogs.CountAsync();
            var categoryCountBeforeGet = await stateBeforeGet.Categories.CountAsync();
            var countriesReadResponse = await client.GetAsync("/admin/countries");
            Assert.Equal(HttpStatusCode.OK, countriesReadResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/countries")).StatusCode);
            using (var headResponse = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/admin/countries")))
            {
                Assert.Equal(HttpStatusCode.OK, headResponse.StatusCode);
                Assert.Empty(await headResponse.Content.ReadAsByteArrayAsync());
            }
            using (var optionsResponse = await client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/admin/me/permissions")))
            {
                Assert.NotEqual(HttpStatusCode.Forbidden, optionsResponse.StatusCode);
            }
            using var stateAfterGet = new CompareShopDbContext(options);
            Assert.Equal(userCountBeforeGet, await stateAfterGet.Users.CountAsync());
            Assert.Equal(auditCountBeforeGet, await stateAfterGet.AdminAuditLogs.CountAsync());
            Assert.Equal(categoryCountBeforeGet, await stateAfterGet.Categories.CountAsync());

            var attemptedCategorySlug = $"readonly-write-{Guid.NewGuid():N}";
            using (var attemptedCreate = await client.PostAsJsonAsync("/admin/categories",
                new CategoryInput(attemptedCategorySlug, "Must not be created", CountryId: CountryTestCompatibility.VnCountryId)))
            {
                Assert.Equal(HttpStatusCode.Forbidden, attemptedCreate.StatusCode);
            }
            await using (var verifyBlockedWrite = new CompareShopDbContext(options))
            {
                Assert.Equal(categoryCountBeforeGet, await verifyBlockedWrite.Categories.CountAsync());
                Assert.Equal(auditCountBeforeGet, await verifyBlockedWrite.AdminAuditLogs.CountAsync());
                Assert.False(await verifyBlockedWrite.Categories.AnyAsync(category => category.Slug == attemptedCategorySlug));
            }

            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete, new HttpMethod("TRACE") })
            {
                using var request = new HttpRequestMessage(method, "/admin/me/permissions")
                {
                    Content = JsonContent.Create(new { })
                };
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(clientAdminRole, subject: ordinarySubject));
            using var ordinaryPermissionsResponse = await client.GetAsync("/admin/me/permissions");
            Assert.Equal(HttpStatusCode.OK, ordinaryPermissionsResponse.StatusCode);
            var ordinaryPermissions = await ordinaryPermissionsResponse.Content.ReadFromJsonAsync<PermissionsResponse>();
            Assert.Equal(new[] { AdminPermissions.CountriesRead }, ordinaryPermissions!.Permissions);
            using var ordinaryReadResponse = await client.GetAsync("/admin/countries");
            Assert.Equal(HttpStatusCode.OK, ordinaryReadResponse.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(clientAdminRole, subject: unconfiguredSubject));
            using var unconfiguredPermissionsResponse = await client.GetAsync("/admin/me/permissions");
            Assert.Equal(HttpStatusCode.OK, unconfiguredPermissionsResponse.StatusCode);
            var unconfiguredPermissions = await unconfiguredPermissionsResponse.Content.ReadFromJsonAsync<PermissionsResponse>();
            Assert.DoesNotContain("future.screen.read", unconfiguredPermissions!.Permissions);
            Assert.Contains(AdminPermissions.DashboardRead, unconfiguredPermissions.Permissions);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-token");
            using var invalidAuthenticationResponse = await client.GetAsync("/admin/me/permissions");
            Assert.Equal(HttpStatusCode.Unauthorized, invalidAuthenticationResponse.StatusCode);
            using var invalidAuthenticationForUnknownMethod = await client.SendAsync(new HttpRequestMessage(new HttpMethod("TRACE"), "/admin/me/permissions"));
            Assert.Equal(HttpStatusCode.Unauthorized, invalidAuthenticationForUnknownMethod.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(subject: readOnlySubject));
            using var missingClientRoleForUnknownMethod = await client.SendAsync(new HttpRequestMessage(new HttpMethod("TRACE"), "/admin/me/permissions"));
            Assert.Equal(HttpStatusCode.Forbidden, missingClientRoleForUnknownMethod.StatusCode);

            await using var appWithoutReadOnlyConfiguration = new ApiFactory(
                settings: new() { ["ConnectionStrings:CompareShopDb"] = connection }, signing: true);
            using var clientWithoutReadOnlyConfiguration = appWithoutReadOnlyConfiguration.CreateClient();
            clientWithoutReadOnlyConfiguration.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", ApiFactory.Token(clientAdminRole, subject: readOnlySubject));
            using var unconfiguredRead = await clientWithoutReadOnlyConfiguration.GetAsync("/admin/countries");
            Assert.Equal(HttpStatusCode.Forbidden, unconfiguredRead.StatusCode);
            using var unconfiguredPermissionResponse = await clientWithoutReadOnlyConfiguration.GetAsync("/admin/me/permissions");
            var permissionsWithoutConfiguration = await unconfiguredPermissionResponse.Content.ReadFromJsonAsync<PermissionsResponse>();
            Assert.Empty(permissionsWithoutConfiguration!.Permissions);
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }
}
