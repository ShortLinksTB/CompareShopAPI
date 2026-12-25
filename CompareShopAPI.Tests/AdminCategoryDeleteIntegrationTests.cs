using System.Net;
using System.Net.Http.Headers;
using CompareShopAPI.Domain.Admin;
using CompareShopAPI.Domain.Catalog;
using CompareShopAPI.Domain.UserCommerce;
using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CompareShopAPI.Tests;

[Collection(SqlServerTestCollection.Name)]
public sealed class AdminCategoryDeleteIntegrationTests(SqlServerTestFixture fixture)
{
    [Fact]
    public async Task Delete_reports_reference_counts_and_audits_only_successful_deletions()
    {
        var subject = $"category-delete-{Guid.NewGuid():N}";
        var connection = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = $"CompareShopCategoryDelete_{Guid.NewGuid():N}"
        }.ConnectionString;
        var options = new DbContextOptionsBuilder<CompareShopDbContext>().UseSqlServer(connection).Options;
        var parentId = 0;
        var productCategoryId = 0;
        var freeCategoryId = 0;

        try
        {
            await using (var setup = new CompareShopDbContext(options))
            {
                await MigrationTestHelpers.MigrateToLatestAsync(setup);
                var parent = await CategoryTestData.AddLeafAsync(setup, "category-delete-product", "Product category");
                parentId = parent.ParentCategoryId!.Value;
                productCategoryId = parent.Id;
                var free = await CategoryTestData.AddLeafAsync(setup, "category-delete-free", "Free category");
                freeCategoryId = free.Id;
                setup.Products.AddRange(
                    new Product { Slug = "category-delete-parent-product", Name = "Parent product", CategoryId = parentId },
                    new Product { Slug = "category-delete-leaf-product", Name = "Leaf product", CategoryId = productCategoryId });
                var user = new User(subject, DateTime.UtcNow);
                setup.Users.Add(user);
                await setup.SaveChangesAsync();
                setup.AdminUserRoles.Add(new AdminUserRole { UserId = user.Id, RoleId = 1 });
                await setup.SaveChangesAsync();
            }

            await using var app = new ApiFactory(settings: new() { ["ConnectionStrings:CompareShopDb"] = connection }, signing: true);
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", ApiFactory.Token("{\"compareshop-admin-ui\":{\"roles\":[\"admin\"]}}", subject: subject));

            using (var parentConflict = await client.DeleteAsync($"/admin/categories/{parentId}"))
            {
                Assert.Equal(HttpStatusCode.Conflict, parentConflict.StatusCode);
                var body = await parentConflict.Content.ReadAsStringAsync();
                Assert.Contains("category_in_use", body);
                Assert.Contains("\"childCategoryCount\":1", body);
                Assert.Contains("\"productCount\":1", body);
                Assert.DoesNotContain("FOREIGN KEY", body, StringComparison.OrdinalIgnoreCase);
            }
            using (var productConflict = await client.DeleteAsync($"/admin/categories/{productCategoryId}"))
            {
                Assert.Equal(HttpStatusCode.Conflict, productConflict.StatusCode);
                var body = await productConflict.Content.ReadAsStringAsync();
                Assert.Contains("\"childCategoryCount\":0", body);
                Assert.Contains("\"productCount\":1", body);
            }
            using (var deleted = await client.DeleteAsync($"/admin/categories/{freeCategoryId}"))
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            using (var missing = await client.DeleteAsync($"/admin/categories/{int.MaxValue}"))
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            await using var verify = new CompareShopDbContext(options);
            Assert.True(await verify.Categories.AnyAsync(category => category.Id == parentId));
            Assert.True(await verify.Categories.AnyAsync(category => category.Id == productCategoryId));
            Assert.False(await verify.Categories.AnyAsync(category => category.Id == freeCategoryId));
            Assert.Equal(1, await verify.AdminAuditLogs.CountAsync(entry => entry.ResourceType == "category" && entry.Action == "delete"));
        }
        finally
        {
            await using var cleanup = new CompareShopDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }
}
