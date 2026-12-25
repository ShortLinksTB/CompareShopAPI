using CompareShopAPI.Application.Admin;
using CompareShopAPI.Domain.UserCommerce;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Domain.Catalog;
using CompareShopAPI.Infrastructure.Admin;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Xunit;

namespace CompareShopAPI.Tests;

[Collection(SqlServerTestCollection.Name)]
public sealed class AdminAuthorizationTests(SqlServerTestFixture fixture)
{
    [Fact]
    public async Task Social_setting_at_2048_characters_persists_in_sql_server()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"SocialSetting_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var value = "https://facebook.com/" + new string('a', 2027);
        try
        {
            await using (var db = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(db);
                db.AdminSettings.Add(new CompareShopAPI.Domain.Admin.AdminSetting("footer_social_facebook", value));
                await db.SaveChangesAsync();
            }
            await using var verify = new CompareShopDbContext(options);
            Assert.Equal(value, (await verify.AdminSettings.SingleAsync()).Value);
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Social_settings_endpoint_keeps_settings_manage_authorization_and_rejects_invalid_urls()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"SocialSettingsApi_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var actor = $"social-admin-{Guid.NewGuid():N}";
        var viewer = $"social-viewer-{Guid.NewGuid():N}";
        try
        {
            await using (var db = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(db);
                var actorUser = new User(actor, DateTime.UtcNow);
                var viewerUser = new User(viewer, DateTime.UtcNow);
                db.Users.AddRange(actorUser, viewerUser);
                await db.SaveChangesAsync();
                db.AdminUserRoles.AddRange(
                    new AdminUserRole { UserId = actorUser.Id, RoleId = 1 },
                    new AdminUserRole { UserId = viewerUser.Id, RoleId = 4 });
                await db.SaveChangesAsync();
            }

            await using var app = new ApiFactory(settings: new Dictionary<string, string?> { ["ConnectionStrings:CompareShopDb"] = connection }, signing: true);
            using var client = app.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/settings")).StatusCode);
            var roles = "{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}";
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(roles, subject: viewer));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/admin/settings")).StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(roles, subject: actor));
            using var invalid = await client.PatchAsJsonAsync("/admin/settings", new Dictionary<string, string> { ["footer_social_instagram"] = "https://facebook.com/wrong-network" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var saved = await client.PatchAsJsonAsync("/admin/settings", new Dictionary<string, string>
            {
                ["footer_social_facebook"] = "https://www.facebook.com/brand",
                ["footer_social_instagram"] = "https://instagram.com/brand",
                ["footer_social_linkedin"] = "https://lnkd.in/brand"
            });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            using var read = await client.GetAsync("/admin/settings");
            using var document = System.Text.Json.JsonDocument.Parse(await read.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            Assert.Equal("https://instagram.com/brand", document.RootElement.EnumerateArray()
                .Single(item => item.GetProperty("key").GetString() == "footer_social_instagram").GetProperty("value").GetString());
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task CategoryUpdateRetainsUnchangedInactiveCountryButRejectsChangedInactiveCountry()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"InactiveCategoryCountry_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var subject = $"inactive-category-{Guid.NewGuid():N}";
        int categoryId;
        int retainedCountryId;
        int otherInactiveCountryId;
        try
        {
            await using (var db = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(db);
                var retainedCountry = new Country("US", "United States");
                var otherCountry = new Country("CA", "Canada");
                db.Countries.AddRange(retainedCountry, otherCountry);
                await db.SaveChangesAsync();
                retainedCountryId = retainedCountry.Id;
                otherInactiveCountryId = otherCountry.Id;
                await AddUser(db, subject, 1);
                var category = await new AdminService(new EfAdminData(db, TimeProvider.System))
                    .CreateCategory(subject, new($"inactive-country-{Guid.NewGuid():N}", "Original", CountryId: retainedCountryId), default);
                categoryId = category.Id;
                retainedCountry.Update("US", "United States", false);
                otherCountry.Update("CA", "Canada", false);
                await db.SaveChangesAsync();
            }

            await using var app = new ApiFactory(settings: new() { ["ConnectionStrings:CompareShopDb"] = connection }, signing: true);
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: subject));

            using var unchanged = await client.PutAsJsonAsync($"/admin/categories/{categoryId}",
                new CategoryInput("category-after-deactivation", "Updated while inactive", CountryId: retainedCountryId));
            Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);
            var updated = await unchanged.Content.ReadFromJsonAsync<AdminCategory>();
            Assert.Equal(retainedCountryId, updated!.CountryId);
            Assert.Equal("Updated while inactive", updated.Name);

            using var changed = await client.PutAsJsonAsync($"/admin/categories/{categoryId}",
                new CategoryInput("category-after-deactivation", "Must not persist", CountryId: otherInactiveCountryId));
            Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);

            using var missingCountry = await client.PutAsJsonAsync($"/admin/categories/{categoryId}",
                new CategoryInput("category-after-deactivation", "Must not persist", CountryId: 0));
            Assert.Equal(HttpStatusCode.BadRequest, missingCountry.StatusCode);

            using var unknownCountry = await client.PutAsJsonAsync($"/admin/categories/{categoryId}",
                new CategoryInput("category-after-deactivation", "Must not persist", CountryId: int.MaxValue));
            Assert.Equal(HttpStatusCode.BadRequest, unknownCountry.StatusCode);

            using var newlyAssignedInactive = await client.PostAsJsonAsync("/admin/categories",
                new CategoryInput("new-inactive-country-category", "Must not be created", CountryId: otherInactiveCountryId));
            Assert.Equal(HttpStatusCode.BadRequest, newlyAssignedInactive.StatusCode);

            using var countryCategories = await client.GetAsync($"/admin/categories?page=1&pageSize=20&countryId={retainedCountryId}");
            Assert.Equal(HttpStatusCode.OK, countryCategories.StatusCode);
            var categoriesPage = await countryCategories.Content.ReadFromJsonAsync<Page<AdminCategory>>();
            Assert.Contains(categoriesPage!.Items, item => item.Id == categoryId && item.CountryId == retainedCountryId);

            using var unknownCountryCategories = await client.GetAsync("/admin/categories?page=1&pageSize=20&countryId=2147483647");
            Assert.Equal(HttpStatusCode.BadRequest, unknownCountryCategories.StatusCode);
            using var missingCountryCategories = await client.GetAsync("/admin/categories?page=1&pageSize=20&countryId=0");
            Assert.Equal(HttpStatusCode.BadRequest, missingCountryCategories.StatusCode);

            await using var verify = new CompareShopDbContext(options);
            var persisted = await verify.Categories.SingleAsync(x => x.Id == categoryId);
            Assert.Equal(retainedCountryId, persisted.CountryId);
            Assert.Equal("Updated while inactive", persisted.Name);
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task ProductSlugAvailabilityUsesCreatePermissionsCanonicalSlugAndPostSlug()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"SlugAvailability_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var authorizedSubject = $"slug-authorized-{Guid.NewGuid():N}";
        var partialSubject = $"slug-partial-{Guid.NewGuid():N}";
        int matchingId;
        int categoryId;
        try
        {
            await using (var db = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(db);
                var laptopParent = new Category { Slug = $"laptop-parent-{Guid.NewGuid():N}", Name = "Laptop", Level = 1, CountryId = CountryTestCompatibility.VnCountryId };
                db.Categories.Add(laptopParent);
                await db.SaveChangesAsync();
                var category = new Category { Slug = "slug-availability", Name = "Slug availability", ParentCategoryId = laptopParent.Id, Level = 2, CountryId = CountryTestCompatibility.VnCountryId };
                db.Categories.Add(category);
                await db.SaveChangesAsync();
                categoryId = category.Id;
                db.Products.Add(new Product { Slug = "duplicate-slug", Name = "Inactive duplicate", CategoryId = category.Id, IsActive = false });
                var matching = new ProductMatching("Slug create candidate", "Brand", DateTime.UtcNow);
                db.ProductMatchings.Add(matching);
                var authorized = new User(authorizedSubject, DateTime.UtcNow);
                var partial = new User(partialSubject, DateTime.UtcNow);
                var fullRole = new AdminRole { Name = $"slug-full-{Guid.NewGuid():N}" };
                var partialRole = new AdminRole { Name = $"slug-partial-{Guid.NewGuid():N}" };
                db.Users.AddRange(authorized, partial);
                db.AdminRoles.AddRange(fullRole, partialRole);
                await db.SaveChangesAsync();
                var required = await db.AdminPermissions.Where(x => x.Key == AdminPermissions.MatchingApprove || x.Key == AdminPermissions.ProductsCreate ||
                    x.Key == AdminPermissions.ProductsRead || x.Key == AdminPermissions.ProductsUpdate).ToListAsync();
                db.AdminRolePermissions.AddRange(required.Select(x => new AdminRolePermission { RoleId = fullRole.Id, PermissionId = x.Id }));
                db.AdminRolePermissions.Add(new AdminRolePermission { RoleId = partialRole.Id, PermissionId = required.Single(x => x.Key == AdminPermissions.MatchingApprove).Id });
                db.AdminUserRoles.AddRange(new AdminUserRole { UserId = authorized.Id, RoleId = fullRole.Id }, new AdminUserRole { UserId = partial.Id, RoleId = partialRole.Id });
                await db.SaveChangesAsync();
                matchingId = matching.Id;
            }

            await using var app = new ApiFactory(settings: new() { ["ConnectionStrings:CompareShopDb"] = connection }, signing: true);
            using var client = app.CreateClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/products/slug-availability?slug=duplicate-slug")).StatusCode);
            const string roles = "{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}";
            client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.Token(roles, subject: partialSubject));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/admin/products/slug-availability?slug=duplicate-slug")).StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.Token(roles, subject: authorizedSubject));

            using (var duplicate = await client.GetAsync("/admin/products/slug-availability?slug=Duplicate%20Slug"))
            {
                Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
                var result = await duplicate.Content.ReadFromJsonAsync<ProductSlugAvailability>();
                Assert.Equal(new ProductSlugAvailability("duplicate-slug", true), result);
            }
            var available = await client.GetFromJsonAsync<ProductSlugAvailability>("/admin/products/slug-availability?slug=Brand%20New");
            Assert.Equal(new ProductSlugAvailability("brand-new", false), available);

            using (var conflict = await client.PostAsJsonAsync($"/admin/matching/{matchingId}/create-product", new MatchingProductCreate("Display name", "Brand", null, categoryId, null, "none", Slug: "duplicate-slug")))
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                using var body = System.Text.Json.JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
                Assert.Equal("slug_conflict", body.RootElement.GetProperty("code").GetString());
                Assert.Equal("duplicate-slug", body.RootElement.GetProperty("slug").GetString());
            }
            await using (var verifyConflict = new CompareShopDbContext(options))
            {
                Assert.Equal("pending", (await verifyConflict.ProductMatchings.SingleAsync(x => x.Id == matchingId)).Status);
                Assert.Equal(1, await verifyConflict.Products.CountAsync());
            }
            using (var created = await client.PostAsJsonAsync($"/admin/matching/{matchingId}/create-product", new MatchingProductCreate("Display name", "Brand", null, categoryId, null, "none", Slug: "Chosen Slug")))
            {
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var product = await created.Content.ReadFromJsonAsync<AdminProduct>();
                Assert.Equal("chosen-slug", product!.Slug);

                client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.Token(roles, subject: partialSubject));
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/admin/products/{product.Id}/images")).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/admin/products/{product.Id}/images", Array.Empty<ProductImageInput>())).StatusCode);

                client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.Token(roles, subject: authorizedSubject));
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/admin/products/{product.Id}/images")).StatusCode);
                using var savedImages = await client.PutAsJsonAsync($"/admin/products/{product.Id}/images", new[]
                {
                    new ProductImageInput(null, 0, "Main image", null, "https://images.example.test/main.jpg")
                });
                Assert.Equal(HttpStatusCode.OK, savedImages.StatusCode);
                using var readImages = await client.GetAsync($"/admin/products/{product.Id}/images");
                Assert.Equal(HttpStatusCode.OK, readImages.StatusCode);
            }
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    private async Task<(CompareShopDbContext Db, AdminService Service)> CreateService()
    {
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(fixture.ConnectionString).Options;
        var db = new CompareShopDbContext(options);
        await MigrationTestHelpers.MigrateToLatestAsync(db);
        var store = new EfAdminData(db, TimeProvider.System);
        return (db, new AdminService(store));
    }

    private static async Task<int> AddUser(CompareShopDbContext db, string subject, int roleId)
    {
        var user = new User(subject, DateTime.UtcNow); db.Users.Add(user); await db.SaveChangesAsync();
        db.AdminUserRoles.Add(new() { UserId = user.Id, RoleId = roleId }); await db.SaveChangesAsync(); return user.Id;
    }

    [Fact]
    public void AdminDomainTypesEnforceSettingsFlagAndMatchingInvariants()
    {
        var normalizedSettings = CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["offers_display_count"] = " 8 " });
        Assert.Equal("8", normalizedSettings["offers_display_count"]);
        Assert.Throws<ArgumentException>(() => CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["unknown"] = "1" }));
        Assert.Throws<ArgumentException>(() => CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["offers_display_count"] = "51" }));
        Assert.Equal("contact@example.com", CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["footer_contact_email"] = "contact@example.com" })["footer_contact_email"]);
        Assert.Equal(string.Empty, CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["footer_contact_email"] = string.Empty })["footer_contact_email"]);
        var socialLinks = new Dictionary<string, string>
        {
            ["footer_social_facebook"] = "https://www.facebook.com/example",
            ["footer_social_instagram"] = "https://sub.instagram.com/example",
            ["footer_social_linkedin"] = "https://lnkd.in/example"
        };
        Assert.Equal(socialLinks, CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(socialLinks));
        foreach (var key in socialLinks.Keys)
            Assert.Equal(string.Empty, CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(new Dictionary<string, string> { [key] = string.Empty })[key]);
        var socialDomains = new Dictionary<string, string>
        {
            ["footer_social_facebook"] = "facebook.com",
            ["footer_social_instagram"] = "instagram.com",
            ["footer_social_linkedin"] = "linkedin.com"
        };
        foreach (var (key, domain) in socialDomains)
        {
            var prefix = $"https://{domain}/";
            Assert.Equal(2048, CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(new Dictionary<string, string> { [key] = prefix + new string('a', 2048 - prefix.Length) })[key].Length);
            var wrongNetwork = key == "footer_social_facebook" ? "instagram.com" : "facebook.com";
            var invalidValues = new[]
            {
                $"http://{domain}/example", "javascript:alert(1)", "https://", $"https://user:password@{domain}/example",
                $"https://{domain}.evil.example/example", $"https://{wrongNetwork}/example", $"https://www.{domain}/a b",
                prefix + new string('a', 2049 - prefix.Length)
            };
            foreach (var value in invalidValues)
                Assert.Throws<ArgumentException>(() => CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(new Dictionary<string, string> { [key] = value }));
            Assert.Equal($"https://www.{domain}/example",
                CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(new Dictionary<string, string> { [key] = $"https://www.{domain}/example" })[key]);
        }
        Assert.Equal("https://fb.com/brand", CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["footer_social_facebook"] = "https://fb.com/brand" })["footer_social_facebook"]);
        Assert.Equal("https://fb.me/brand", CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["footer_social_facebook"] = "https://fb.me/brand" })["footer_social_facebook"]);
        Assert.Equal("https://lnkd.in/brand", CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
            new Dictionary<string, string> { ["footer_social_linkedin"] = "https://lnkd.in/brand" })["footer_social_linkedin"]);
        foreach (var invalidEmail in new[] { "contactexample.com", "one@example.com,two@example.com", new string('a', 247) + "@example.com", "a @example.com", "a\n@example.com" })
            Assert.Throws<ArgumentException>(() => CompareShopAPI.Domain.Admin.AdminSetting.ValidateUpdates(
                new Dictionary<string, string> { ["footer_contact_email"] = invalidEmail }));

        var flag = new CompareShopAPI.Domain.Admin.AdminFeatureFlag(" admin-ui ", true, "  enabled  ");
        Assert.Equal("admin-ui", flag.Key);
        Assert.Equal("enabled", flag.Description);
        Assert.Throws<ArgumentException>(() => new CompareShopAPI.Domain.Admin.AdminFeatureFlag("invalid key", true, null));
        Assert.Throws<ArgumentException>(() => new CompareShopAPI.Domain.Admin.AdminFeatureFlag("flag", true, new string('x', 501)));

        var matching = new CompareShopAPI.Domain.Admin.ProductMatching("Unmatched", null, DateTime.UtcNow);
        Assert.True(matching.TryApprove(42));
        Assert.Equal(42, matching.ProductId);
        Assert.True(matching.IsApproved);
        Assert.False(matching.TryApprove(43));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CompareShopAPI.Domain.Admin.ProductMatching("Pending", null, DateTime.UtcNow).TryApprove(0));

        var roleAssignment = new CompareShopAPI.Domain.Admin.AdminRoleAssignment("self", ["products.read", "users.manage"]);
        Assert.True(roleAssignment.CanBeReplacedBy("self", ["products.read"]));
        Assert.False(roleAssignment.CanBeReplacedBy("self", ["products.read", "roles.manage"]));
        Assert.True(roleAssignment.CanBeReplacedBy("another-admin", ["products.read", "roles.manage"]));
    }

    [Fact]
    public async Task ConfiguredFirstAdminCanBootstrapThroughProductionRouteOnce()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"CompareShopAdminBootstrap_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var subject = $"bootstrap-{Guid.NewGuid():N}";
        var other = $"bootstrap-other-{Guid.NewGuid():N}";
        try
        {
            await using (var db = new CompareShopDbContext(options)) await MigrationTestHelpers.MigrateToLatestAsync(db);
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:CompareShopDb"] = connection,
                ["Admin:BootstrapSuperAdminSubjects:0"] = subject,
                ["Admin:BootstrapSuperAdminSubjects:1"] = other
            };
            await using var app = new ApiFactory(settings: settings, signing: true);
            var config = app.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
            Assert.Equal(subject, config["Admin:BootstrapSuperAdminSubjects:0"]);
            using var client = app.CreateClient();
            const string clientAdminRole = "{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}";

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(clientAdminRole, subject: $"not-allowed-{subject}"));
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/admin/bootstrap/first-admin", null)).StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(clientAdminRole, subject: subject));
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/admin/bootstrap/first-admin", null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/products")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/admin/bootstrap/first-admin", null)).StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token(clientAdminRole, subject: other));
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/admin/bootstrap/first-admin", null)).StatusCode);

            await using var verify = new CompareShopDbContext(options);
            var admin = await verify.Users.SingleAsync(x => x.KeycloakSubject == subject);
            Assert.Equal(new[] { 1 }, await verify.AdminUserRoles.AsNoTracking().Where(x => x.UserId == admin.Id).Select(x => x.RoleId).ToArrayAsync());
            Assert.Equal(1, await verify.AdminUserRoles.AsNoTracking().CountAsync(x => x.RoleId == 1));
            Assert.Contains(await verify.AdminAuditLogs.AsNoTracking().Where(x => x.ActorSubject == subject).Select(x => x.Action).ToArrayAsync(), x => x == "bootstrap_first_admin");
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options); await cleanup.Database.EnsureDeletedAsync();
        }

    }

    [Fact]
    public async Task OperatorCanManageCatalogButCannotReadAllPriceAlerts()
    {
        var (db, service) = await CreateService(); await using (db)
        {
            var subject = $"operator-{Guid.NewGuid():N}"; await AddUser(db, subject, 2);
            await service.Categories(subject, 1, 20, default);
            Assert.Null(await service.ProductImages(subject, int.MaxValue, default));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => service.ReplaceProductImages(subject, int.MaxValue, Array.Empty<ProductImageInput>(), default));
            await Assert.ThrowsAsync<AdminForbiddenException>(() => service.PriceAlerts(subject, 1, 20, null, null, default));
            await Assert.ThrowsAsync<AdminForbiddenException>(() => service.Users(subject, 1, 20, default));
        }
    }

    [Fact]
    public async Task ViewerCanReadCatalogButCannotMutateIt()
    {
        var (db, service) = await CreateService(); await using (db)
        {
            var subject = $"viewer-{Guid.NewGuid():N}"; await AddUser(db, subject, 4);
            await service.Products(subject, 1, 20, null, default);
            Assert.Null(await service.ProductImages(subject, int.MaxValue, default));
            await Assert.ThrowsAsync<AdminForbiddenException>(() => service.ReplaceProductImages(subject, int.MaxValue, Array.Empty<ProductImageInput>(), default));
            await Assert.ThrowsAsync<AdminForbiddenException>(() => service.CreateProduct(subject, new("x", "X", null, null, 1), default));
            await Assert.ThrowsAsync<AdminForbiddenException>(() => service.SaveSettings(subject, new Dictionary<string, string> { ["offers_display_count"] = "5" }, default));
        }
    }

    [Fact]
    public async Task MissingSubjectIsUnauthorizedAndUnknownSubjectFailsClosed()
    {
        var (db, service) = await CreateService(); await using (db)
        {
            await Assert.ThrowsAsync<AdminUnauthorizedException>(() => service.Products(null, 1, 20, null, default));
            await Assert.ThrowsAsync<AdminForbiddenException>(() => service.Products("unknown-subject", 1, 20, null, default));
        }
    }

    [Fact]
    public async Task SuperAdminCannotEscalateTheirOwnRoleAssignments()
    {
        var (db, service) = await CreateService(); await using (db)
        {
            var subject = $"root-{Guid.NewGuid():N}"; var userId = await AddUser(db, subject, 1);
            var elevated = new CompareShopAPI.Domain.Admin.AdminPermission { Key = "future.elevated" };
            db.AdminPermissions.Add(elevated); await db.SaveChangesAsync();
            db.AdminRolePermissions.Add(new() { RoleId = 2, PermissionId = elevated.Id }); await db.SaveChangesAsync();
            await Assert.ThrowsAsync<AdminForbiddenException>(() => service.ReplaceRoles(subject, userId, [2], default));
            Assert.Equal(new[] { 1 }, await db.AdminUserRoles.AsNoTracking().Where(x => x.UserId == userId).Select(x => x.RoleId).ToArrayAsync());
        }
    }

    [Fact]
    public async Task SuperAdminCanAssignRolesToAnotherUserAndAssignmentIsAudited()
    {
        var (db, service) = await CreateService(); await using (db)
        {
            var root = $"root-{Guid.NewGuid():N}"; var target = $"target-{Guid.NewGuid():N}";
            await AddUser(db, root, 1); var userId = await AddUser(db, target, 5);
            var roles = await service.ReplaceRoles(root, userId, [2], default);
            Assert.Equal(new[] { "Operator" }, roles);
            var audit = await db.AdminAuditLogs.AsNoTracking().SingleAsync(x => x.ActorSubject == root && x.ResourceId == userId.ToString());
            Assert.Contains("Customer", audit.BeforeJson); Assert.Contains("Operator", audit.AfterJson);
        }
    }

    [Fact]
    public async Task AdminRoutesEnforceApplicationPermissionsAndArticleSeoIsUnavailable()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"CompareShopAdminTest_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        try
        {
            await using (var db = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(db);
                var operatorSub = $"operator-{Guid.NewGuid():N}"; var viewerSub = $"viewer-{Guid.NewGuid():N}";
                var otherSub = $"other-{Guid.NewGuid():N}";
                await AddUser(db, operatorSub, 2); await AddUser(db, viewerSub, 4); await AddUser(db, otherSub, 1);
                var settings = new Dictionary<string, string?> { ["ConnectionStrings:CompareShopDb"] = connection };
                await using var app = new ApiFactory(settings: settings, signing: true);
                using var client = app.CreateClient();
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/categories")).StatusCode);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", includeSubject: false));
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/admin/me/permissions")).StatusCode);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: operatorSub));
                var ownPermissionsResponse = await client.GetAsync("/admin/me/permissions");
                Assert.Equal(HttpStatusCode.OK, ownPermissionsResponse.StatusCode);
                var ownPermissions = await ReadPermissions(ownPermissionsResponse);
                Assert.NotNull(ownPermissions);
                Assert.Contains("products.read", ownPermissions);
                Assert.Contains("products.create", ownPermissions);
                Assert.Contains("compliance.manage", ownPermissions);
                Assert.DoesNotContain("users.manage", ownPermissions);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: viewerSub));
                var viewerPermissions = await ReadPermissions(await client.GetAsync("/admin/me/permissions"));
                Assert.NotNull(viewerPermissions);
                Assert.Contains("products.read", viewerPermissions);
                Assert.DoesNotContain("products.create", viewerPermissions);
                Assert.DoesNotContain("compliance.manage", viewerPermissions);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: otherSub));
                var otherPermissions = await ReadPermissions(await client.GetAsync("/admin/me/permissions"));
                Assert.NotNull(otherPermissions);
                Assert.Contains("compliance.manage", otherPermissions);
                Assert.Contains("users.manage", otherPermissions);
                Assert.DoesNotContain("users.manage", ownPermissions);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: operatorSub));
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin/categories?countryId=1")).StatusCode);
                var created = await client.PostAsJsonAsync("/admin/categories", new { slug = $"test-{Guid.NewGuid():N}", name = "Test", isActive = true, countryId = 1 });
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/admin/audit-logs")).StatusCode);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: viewerSub));
                var articleSeo = await client.GetAsync("/admin/seo/article/10");
                Assert.Equal(HttpStatusCode.NotFound, articleSeo.StatusCode);
            }
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options); await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task CategorySlugConflictIsCorsReadableAndSlugCanBeReusedAcrossCountries()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"CategorySlugConflict_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var subject = $"category-conflict-{Guid.NewGuid():N}";
        var slug = $"duplicate-category-{Guid.NewGuid():N}";
        int vnCountryId;
        int idCountryId;
        try
        {
            await using (var db = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(db);
                vnCountryId = await db.Countries.Where(x => x.Code == "VN").Select(x => x.Id).SingleAsync();
                idCountryId = await db.Countries.Where(x => x.Code == "ID").Select(x => x.Id).SingleAsync();
                await AddUser(db, subject, 1);
            }

            const string allowedOrigin = "https://admin-compareshop-dev.devivu.fun";
            await using var app = new ApiFactory(settings: new()
            {
                ["ConnectionStrings:CompareShopDb"] = connection,
                ["Cors:AllowedOrigins:0"] = allowedOrigin
            }, signing: true);
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: subject));
            client.DefaultRequestHeaders.Add("Origin", allowedOrigin);

            var input = new { slug, name = "Duplicate category", countryId = vnCountryId };
            Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/admin/categories", input)).StatusCode);
            using var duplicate = await client.PostAsJsonAsync("/admin/categories", input);
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            Assert.Equal(allowedOrigin, duplicate.Headers.GetValues("Access-Control-Allow-Origin").Single());
            using (var body = System.Text.Json.JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync()))
            {
                Assert.Equal("category_slug_conflict", body.RootElement.GetProperty("code").GetString());
                Assert.Equal(slug, body.RootElement.GetProperty("slug").GetString());
            }

            using var otherCountry = await client.PostAsJsonAsync("/admin/categories", new { slug, name = "Same slug in Indonesia", countryId = idCountryId });
            Assert.Equal(HttpStatusCode.Created, otherCountry.StatusCode);
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task SuperAdminCatalogAndManagementOperationsPersistAndAudit()
    {
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = $"CompareShopAdminOps_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        try
        {
            await using var db = new CompareShopDbContext(options); await MigrationTestHelpers.MigrateToLatestAsync(db);
            var subject = $"root-{Guid.NewGuid():N}"; var userId = await AddUser(db, subject, 1);
            var targetSubject = $"customer-{Guid.NewGuid():N}"; var targetUserId = await AddUser(db, targetSubject, 5);
            var service = new AdminService(new EfAdminData(db, TimeProvider.System));

            var rootCategory = await service.CreateCategory(subject, new("admin-root", "Admin Root", CountryId: CountryTestCompatibility.VnCountryId), default);
            Assert.Null(rootCategory.ParentCategoryId);
            await Assert.ThrowsAsync<ArgumentException>(() => service.CreateProduct(subject, new("root-category-product", "Invalid Root Product", null, null, rootCategory.Id), default));
            var category = await service.CreateCategory(subject, new("admin-category", "Admin Category", true, rootCategory.Id, CountryId: CountryTestCompatibility.VnCountryId), default);
            Assert.Equal(rootCategory.Id, category.ParentCategoryId);
            var secondRootCategory = await service.CreateCategory(subject, new("admin-root-two", "Admin Root Two", CountryId: CountryTestCompatibility.VnCountryId), default);
            await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCategory(subject, new("invalid-parent", "Invalid Parent", true, category.Id, CountryId: CountryTestCompatibility.VnCountryId), default));
            await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCategory(subject, new("missing-parent", "Missing Parent", true, int.MaxValue, CountryId: CountryTestCompatibility.VnCountryId), default));
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateCategory(subject, rootCategory.Id, new("admin-root", "Admin Root", true, secondRootCategory.Id, CountryId: CountryTestCompatibility.VnCountryId), default));
            await Assert.ThrowsAsync<ArgumentException>(() => service.CreateProduct(subject, new("bad-image", "Bad Image", null, null, category.Id, true, "http://images.example.test/a.jpg"), default));
            await Assert.ThrowsAsync<ArgumentException>(() => service.CreateProduct(subject, new("long-image", "Long Image", null, null, category.Id, true, "https://images.example.test/" + new string('x', 2048)), default));
            await service.UpdateCategory(subject, category.Id, new("admin-category-updated", "Updated Category", false, rootCategory.Id, CountryId: CountryTestCompatibility.VnCountryId), default);
            var disposableCategory = await service.CreateCategory(subject, new("delete-category", "Delete Category", CountryId: CountryTestCompatibility.VnCountryId), default);
            var shop = await service.CreateShop(subject, new("admin-shop", "Admin Shop", "https://shop.example", CountryId: CountryTestCompatibility.VnCountryId), default);
            var visibleShop = await service.UpdateShop(subject, shop.Id, new ShopInput("admin-shop", "Admin Shop", "https://shop.example", true, true, CountryTestCompatibility.VnCountryId) with { HomeDisplayOrder = 4 }, default);
            Assert.True(visibleShop.ShowOnHome);
            Assert.Equal(4, visibleShop.HomeDisplayOrder);
            var legacyShopInput = System.Text.Json.JsonSerializer.Deserialize<ShopInput>("{\"slug\":\"admin-shop\",\"name\":\"Admin Shop\",\"websiteUrl\":\"https://shop.example\",\"isActive\":true,\"countryId\":1}",
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            var legacyUpdatedShop = await service.UpdateShop(subject, shop.Id, legacyShopInput, default);
            Assert.True(legacyUpdatedShop.ShowOnHome);
            Assert.Equal(4, legacyUpdatedShop.HomeDisplayOrder);
            var clearOrderInput = System.Text.Json.JsonSerializer.Deserialize<ShopInput>("{\"slug\":\"admin-shop\",\"name\":\"Admin Shop\",\"websiteUrl\":\"https://shop.example\",\"isActive\":true,\"countryId\":1,\"homeDisplayOrder\":null}",
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            Assert.True(clearOrderInput.HomeDisplayOrder.IsSpecified);
            Assert.Null(clearOrderInput.HomeDisplayOrder.Value);
            var clearedShopOrder = await service.UpdateShop(subject, shop.Id, clearOrderInput, default);
            Assert.Null(clearedShopOrder.HomeDisplayOrder);
            var setOrderInput = System.Text.Json.JsonSerializer.Deserialize<ShopInput>("{\"slug\":\"admin-shop\",\"name\":\"Admin Shop\",\"websiteUrl\":\"https://shop.example\",\"countryId\":1,\"homeDisplayOrder\":5}",
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            Assert.True(setOrderInput.HomeDisplayOrder.IsSpecified);
            Assert.Equal(5, setOrderInput.HomeDisplayOrder.Value);
            var setShopOrder = await service.UpdateShop(subject, shop.Id, setOrderInput, default);
            Assert.Equal(5, setShopOrder.HomeDisplayOrder);
            var product = await service.CreateProduct(subject, new("admin-product", "Admin Product", "Brand", "Description", category.Id, true, "https://images.example.test/product.jpg"), default);
            Assert.Equal("https://images.example.test/product.jpg", product.ImageUrl);
            var createdProductImage = Assert.Single(await db.ProductImages.Where(x => x.ProductId == product.Id).ToListAsync());
            Assert.Equal("https://images.example.test/product.jpg", createdProductImage.ExternalUrl);
            Assert.Equal(0, createdProductImage.SortOrder);
            var legacyCategoryInput = System.Text.Json.JsonSerializer.Deserialize<CategoryInput>("{\"slug\":\"admin-category-legacy\",\"name\":\"Legacy Update\",\"isActive\":true,\"countryId\":1}",
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            var legacyUpdatedCategory = await service.UpdateCategory(subject, category.Id, legacyCategoryInput, default);
            Assert.Equal(rootCategory.Id, legacyUpdatedCategory.ParentCategoryId);
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateCategory(subject, category.Id,
                new("admin-category-promote", "Unsafe Promotion", true, ClearParentCategory: true, CountryId: CountryTestCompatibility.VnCountryId), default));
            Assert.Equal(rootCategory.Id, (await service.Category(subject, category.Id, default))?.ParentCategoryId);
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateProduct(subject, product.Id, new("admin-product", "Invalid Root Assignment", "Brand", "Description", rootCategory.Id), default));
            var offer = new CompareShopAPI.Domain.Catalog.ProductOffer { ProductId = product.Id, PartnerShopId = shop.Id, PriceVnd = 100, Url = "https://shop.example/item", UpdatedAtUtc = DateTime.UtcNow, IsActive = false };
            db.ProductOffers.Add(offer); await db.SaveChangesAsync();
            await service.UpdateProduct(subject, product.Id, new("admin-product", "Updated Product", "Brand", "Updated", category.Id, true, product.ImageUrl), default);
            Assert.Equal(product.ImageUrl, (await service.Product(subject, product.Id, default))?.ImageUrl);
            var gallery = new ProductImageInput[]
            {
                new(null, 0, "Main image", null, "https://images.example.test/main.jpg"),
                new(null, 1, "Side image", null, "https://images.example.test/side.jpg")
            };
            await Assert.ThrowsAsync<ProductImageValidationException>(() => service.ReplaceProductImages(subject, product.Id,
                [gallery[0], gallery[1] with { SortOrder = 0 }], default));
            await Assert.ThrowsAsync<ProductImageValidationException>(() => service.ReplaceProductImages(subject, product.Id,
                Enumerable.Range(0, 21).Select(index => new ProductImageInput(null, index, null, null, $"https://images.example.test/{index}.jpg")).ToArray(), default));
            await Assert.ThrowsAsync<ProductImageValidationException>(() => service.ReplaceProductImages(subject, product.Id,
                [new ProductImageInput(null, 0, null, Guid.NewGuid(), null)], default));
            var originalImageAfterRejectedUpdates = Assert.Single(await db.ProductImages.Where(x => x.ProductId == product.Id).ToListAsync());
            Assert.Equal("https://images.example.test/product.jpg", originalImageAfterRejectedUpdates.ExternalUrl);
            await service.ReplaceProductImages(subject, product.Id, gallery, default);
            Assert.Contains(await db.AdminAuditLogs.ToListAsync(), audit => audit.ResourceType == "product_images" && audit.Action == "replace" && audit.ResourceId == product.Id.ToString());
            var galleryBeforeLegacyUpdate = (await db.ProductImages.AsNoTracking().Where(x => x.ProductId == product.Id).OrderBy(x => x.SortOrder).ToListAsync());
            var currentProduct = await service.Product(subject, product.Id, default);
            await service.UpdateProduct(subject, product.Id, new("admin-product", "Updated Product", "Brand", "Unrelated description edit", category.Id, true, currentProduct!.ImageUrl), default);
            var galleryAfterLegacyUpdate = await db.ProductImages.AsNoTracking().Where(x => x.ProductId == product.Id).OrderBy(x => x.SortOrder).ToListAsync();
            Assert.Equal(galleryBeforeLegacyUpdate.Select(x => (x.Id, x.SortOrder, x.AltText)), galleryAfterLegacyUpdate.Select(x => (x.Id, x.SortOrder, x.AltText)));

            await service.UpdateProduct(subject, product.Id, new("admin-product", "Updated Product", "Brand", "Changed main image", category.Id, true, "https://images.example.test/new-main.jpg"), default);
            var changedGallery = await db.ProductImages.AsNoTracking().Where(x => x.ProductId == product.Id).OrderBy(x => x.SortOrder).ToListAsync();
            Assert.Equal("https://images.example.test/new-main.jpg", changedGallery[0].ExternalUrl);
            Assert.Equal("https://images.example.test/side.jpg", changedGallery[1].ExternalUrl);
            await service.UpdateProduct(subject, product.Id, new("admin-product", "Updated Product", "Brand", "Removed main image", category.Id, true, null), default);
            var promotedGallery = await db.ProductImages.AsNoTracking().Where(x => x.ProductId == product.Id).OrderBy(x => x.SortOrder).ToListAsync();
            Assert.Single(promotedGallery);
            Assert.Equal("https://images.example.test/side.jpg", promotedGallery[0].ExternalUrl);
            Assert.Equal("https://images.example.test/side.jpg", (await service.Product(subject, product.Id, default))?.ImageUrl);
            await service.ReplaceProductImages(subject, product.Id, gallery, default);
            Assert.Equal(gallery[0].ExternalUrl, (await service.Product(subject, product.Id, default))?.ImageUrl);
            var inactiveProduct = await service.CreateProduct(subject, new("inactive-product", "Inactive Product", null, null, category.Id, false), default);
            var inactiveProducts = await service.Products(subject, 1, 20, false, default);
            var activeProducts = await service.Products(subject, 1, 20, true, default);
            Assert.Contains(inactiveProducts.Items, x => x.Id == inactiveProduct.Id);
            Assert.Equal(1, inactiveProducts.TotalItems);
            Assert.Contains(activeProducts.Items, x => x.Id == product.Id);
            Assert.DoesNotContain(activeProducts.Items, x => x.Id == inactiveProduct.Id);
            Assert.Contains((await service.Shops(subject, 1, 20, default)).Items, item => item.Slug == shop.Slug); Assert.NotNull(await service.Shop(subject, shop.Id, default));
            Assert.Single((await service.Offers(subject, new(), default)).Items);
            await service.UpdateOffer(subject, offer.Id, new(200, "https://shop.example/item?access_token=do-not-log", false, true), default);
            await service.UpdateOfferOutlierReason(subject, offer.Id, "  price mismatch  ", default);
            Assert.Equal("price mismatch", offer.OutlierReason);
            var outlierResults = await service.Offers(subject, new(Filter: "outlier"), default);
            Assert.Single(outlierResults.Items);
            Assert.Equal(1, outlierResults.Counts.Outlier);
            await service.UpdateOfferOutlierReason(subject, offer.Id, "  manual note  ", default);
            Assert.Equal("manual note", offer.OutlierReason);
            await service.UpdateOfferOutlierReason(subject, offer.Id, "   ", default);
            Assert.Null(offer.OutlierReason);
            await service.ApproveOffer(subject, offer.Id, default);
            offer.StockStatus = "in_stock";
            var peer = new CompareShopAPI.Domain.Catalog.ProductOffer { ProductId = product.Id, PartnerShopId = shop.Id, PriceVnd = 300, StockStatus = "in_stock", UpdatedAtUtc = DateTime.UtcNow, IsActive = true };
            db.ProductOffers.Add(peer);
            db.ProductOfferSnapshots.Add(new CompareShopAPI.Domain.Catalog.ProductOfferSnapshot { ProductOfferId = offer.Id, PriceVnd = 175, CapturedAtUtc = DateTime.UtcNow.AddDays(-1), StockStatus = "in_stock" });
            await db.SaveChangesAsync();
            var offerPage = await service.Offers(subject, new(ProductId: product.Id), default);
            var currentOffer = Assert.Single(offerPage.Items, x => x.Id == offer.Id);
            Assert.Equal(200, currentOffer.LowestPriceVnd);
            Assert.Equal(300m, currentOffer.OtherOffersAveragePriceVnd);
            Assert.Equal(-33.3m, currentOffer.OutlierDeviationPercent);
            Assert.Equal(2, (await service.Offers(subject, new(Q: "Updated Product", Sort: "name"), default)).Items.Count);
            Assert.Equal(2, (await service.Offers(subject, new(Sort: "oldest"), default)).Items.Count);
            Assert.Equal(offer.Id, (await service.Offers(subject, new(Sort: "priceAsc"), default)).Items[0].Id);
            Assert.Equal(peer.Id, (await service.Offers(subject, new(Sort: "priceDesc"), default)).Items[0].Id);
            Assert.Null((await service.Offers(subject, new(ProductId: product.Id, Filter: "out_of_stock"), default)).Items.FirstOrDefault());
            var history = await service.OfferHistory(subject, offer.Id, 30, default);
            Assert.NotNull(history);
            Assert.Single(history);
            await Assert.ThrowsAsync<ArgumentException>(() => service.OfferHistory(subject, offer.Id, 91, default));
            Assert.DoesNotContain("do-not-log", string.Join(" ", await db.AdminAuditLogs.AsNoTracking().Select(x => x.BeforeJson + x.AfterJson).ToArrayAsync()));

            var affiliate = new CompareShopAPI.Domain.Catalog.AffiliateLink { ProductOfferId = offer.Id, DestinationUrl = offer.Url!, IsEnabled = true, IsStale = false, ClickCount = 7, ConversionCount = 2, Revenue = 12.5m };
            db.AffiliateLinks.Add(affiliate);
            var matching = new CompareShopAPI.Domain.Admin.ProductMatching("Unmatched", "Brand", DateTime.UtcNow);
            db.ProductMatchings.Add(matching);
            db.PriceAlerts.Add(new CompareShopAPI.Domain.UserCommerce.PriceAlert(userId, product.Id, 50, DateTime.UtcNow));
            await db.SaveChangesAsync();
            Assert.Single(await service.MatchingList(subject, default)); await service.ApproveMatching(subject, matching.Id, product.Id, default);
            Assert.Equal(1, (await service.PriceAlerts(subject, 1, 20, product.Id, userId, default)).TotalItems);
            Assert.Equal(new AdminAnalytics(7, 2, 12.5m), await service.Analytics(subject, default));
            Assert.Equal(2, (await service.Dashboard(subject, default)).Products);
            Assert.False((await service.Dashboard(subject, default)).ArticlesAvailable);
            await service.SaveSeoProduct(subject, product.Id, new("SEO title", "SEO description"), default);
            Assert.Equal("SEO title", (await service.SeoProduct(subject, product.Id, default))?.SeoTitle);

            Assert.Equal(2, (await service.Users(subject, 1, 20, default)).TotalItems);
            Assert.Equal(new[] { "Operator" }, await service.ReplaceRoles(subject, targetUserId, [2], default));
            await service.SaveFeatureFlag(subject, "admin-ui", new(true, "enabled for tests"), default);
            Assert.True((await service.FeatureFlags(subject, default)).Single().Enabled);
            var settings = await service.SaveSettings(subject, new Dictionary<string, string> { ["price_alert_default_threshold"] = "1000", ["offers_display_count"] = "8", ["footer_contact_email"] = "contact@example.com" }, default);
            Assert.Equal(3, settings.Count); Assert.Equal(3, (await service.Settings(subject, default)).Count);
            Assert.Equal("contact@example.com", await service.PublicFooterContactEmail(default));
            await service.SaveSettings(subject, new Dictionary<string, string> { ["footer_contact_email"] = string.Empty }, default);
            Assert.Null(await service.PublicFooterContactEmail(default));
            Assert.True((await service.AuditLogs(subject, 1, 100, default)).TotalItems >= 10);

            await service.DeleteProduct(subject, product.Id, default);
            await service.DeleteShop(subject, shop.Id, default);
            await service.DeleteCategory(subject, disposableCategory.Id, default);
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options); await cleanup.Database.EnsureDeletedAsync();
        }

    }

    private static async Task<string[]> ReadPermissions(HttpResponseMessage response)
    {
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.Equal(System.Text.Json.JsonValueKind.Object, root.ValueKind);
        Assert.NotEqual(System.Text.Json.JsonValueKind.Array, root.ValueKind);
        Assert.True(root.TryGetProperty("permissions", out var permissions));
        Assert.Equal(System.Text.Json.JsonValueKind.Array, permissions.ValueKind);
        return permissions.EnumerateArray().Select(permission => permission.GetString()!).ToArray();
    }
}
