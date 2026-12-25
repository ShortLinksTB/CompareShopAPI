using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Data;
using CompareShopAPI.Application.Admin;
using CompareShopAPI.Application.Ingestion;
using CompareShopAPI.Domain.Catalog;
using CompareShopAPI.Domain.Ingestion;
using CompareShopAPI.Infrastructure.Persistence;
using CompareShopAPI.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using DomainFeatureFlag = CompareShopAPI.Domain.Admin.AdminFeatureFlag;
using DomainSetting = CompareShopAPI.Domain.Admin.AdminSetting;
using DomainUserRole = CompareShopAPI.Domain.Admin.AdminUserRole;
using DomainAuditLog = CompareShopAPI.Domain.Admin.AdminAuditLog;
using DomainUser = CompareShopAPI.Domain.UserCommerce.User;

namespace CompareShopAPI.Infrastructure.Admin;

public sealed class EfAdminData(CompareShopDbContext db, TimeProvider clock, IReadOnlySet<string>? readOnlyRoles = null) : IAdminData, IAdminPermissionReader, IProductImageFileCatalog
{
    private IReadOnlySet<string> ReadOnlyRoles { get; } = readOnlyRoles ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private async Task<bool> HasConfiguredReadOnlyRole(string subject, CancellationToken ct)
    {
        if (ReadOnlyRoles.Count == 0) return false;
        var configuredNames = ReadOnlyRoles.Select(role => role.ToUpperInvariant()).ToArray();
        return await db.AdminUserRoles.AsNoTracking()
            .Join(db.Users.AsNoTracking(), assignment => assignment.UserId, user => user.Id, (assignment, user) => new { assignment.RoleId, user.KeycloakSubject })
            .Where(assignment => assignment.KeycloakSubject == subject)
            .Join(db.AdminRoles.AsNoTracking(), assignment => assignment.RoleId, role => role.Id, (_, role) => role.Name.ToUpper())
            .AnyAsync(name => configuredNames.Contains(name), ct);
    }

    public Task<bool> IsReadOnlyRole(string subject, CancellationToken ct) => HasConfiguredReadOnlyRole(subject, ct);

    public Task<bool> ActiveCountry(int id, CancellationToken ct) => db.Countries.AnyAsync(x => x.Id == id && x.IsActive, ct);
    public Task<bool> CountryExists(int id, CancellationToken ct) => db.Countries.AnyAsync(x => x.Id == id, ct);
    public async Task<bool> HasPermission(string subject, string permission, CancellationToken ct)
    {
        if (await HasConfiguredReadOnlyRole(subject, ct)) return true;
        return await db.AdminUserRoles.AsNoTracking()
        .Join(db.Users.AsNoTracking(), ur => ur.UserId, user => user.Id, (ur, user) => new { ur.RoleId, user.KeycloakSubject })
        .Where(ur => ur.KeycloakSubject == subject)
        .Join(db.AdminRolePermissions, ur => ur.RoleId, rp => rp.RoleId, (_, rp) => rp.PermissionId)
        .Join(db.AdminPermissions, id => id, p => p.Id, (_, p) => p.Key).AnyAsync(key => key == permission, ct);
    }

    public async Task<IReadOnlyList<string>> PermissionsForSubject(string subject, CancellationToken ct)
    {
        if (await HasConfiguredReadOnlyRole(subject, ct))
            return await db.AdminPermissions.AsNoTracking().Select(permission => permission.Key).Distinct().OrderBy(key => key).ToListAsync(ct);

        return await db.AdminUserRoles.AsNoTracking()
        .Join(db.Users.AsNoTracking(), ur => ur.UserId, user => user.Id, (ur, user) => new { ur.RoleId, user.KeycloakSubject })
        .Where(ur => ur.KeycloakSubject == subject)
        .Join(db.AdminRolePermissions.AsNoTracking(), ur => ur.RoleId, rp => rp.RoleId, (_, rp) => rp.PermissionId)
        .Join(db.AdminPermissions.AsNoTracking(), id => id, permission => permission.Id, (_, permission) => permission.Key)
        .Distinct()
        .OrderBy(key => key)
        .ToListAsync(ct);
    }

    public async Task<bool> BootstrapFirstAdmin(string subject, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var role = await db.AdminRoles.SingleOrDefaultAsync(x => x.Name == "Super Admin", ct)
            ?? throw new InvalidOperationException("The Super Admin role is not seeded.");

        var user = await db.Users.SingleOrDefaultAsync(x => x.KeycloakSubject == subject, ct);
        if (user is not null && await db.AdminUserRoles.AnyAsync(x => x.UserId == user.Id && x.RoleId == role.Id, ct))
        {
            await tx.CommitAsync(ct);
            return true;
        }

        if (await db.AdminUserRoles.AnyAsync(x => x.RoleId == role.Id, ct))
        {
            await tx.CommitAsync(ct);
            return false;
        }

        user ??= new DomainUser(subject, clock.GetUtcNow().UtcDateTime);
        if (db.Entry(user).State == EntityState.Detached) db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        db.AdminUserRoles.Add(new DomainUserRole { UserId = user.Id, RoleId = role.Id });
        db.AdminAuditLogs.Add(new DomainAuditLog
        {
            ActorSubject = subject,
            Action = "bootstrap_first_admin",
            ResourceType = "user",
            ResourceId = user.Id.ToString(),
            CreatedAtUtc = clock.GetUtcNow().UtcDateTime,
            BeforeJson = "[]",
            AfterJson = "[\"Super Admin\"]"
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public Task<Page<AdminCategory>> Categories(int countryId, int page, int size, CancellationToken ct) => PageOf(db.Categories.AsNoTracking().Where(x => x.CountryId == countryId).OrderBy(x => x.Id).Select(x => new AdminCategory(x.Id, x.Slug, x.Name, x.IsActive, x.ParentCategoryId, x.CountryId, x.Country.Code, x.Country.Name)), page, size, ct);
    public Task<AdminCategory?> Category(int id, CancellationToken ct) =>
        (from category in db.Categories.AsNoTracking()
         where category.Id == id
         join country in db.Countries.AsNoTracking() on (int?)category.CountryId equals (int?)country.Id into countries
         from country in countries.DefaultIfEmpty()
         select new AdminCategory(category.Id, category.Slug, category.Name, category.IsActive, category.ParentCategoryId,
             (int?)country.Id, country.Code, country.Name))
        .SingleOrDefaultAsync(ct);
    public async Task<AdminCategory> SaveCategory(int? id, CategoryInput input, CancellationToken ct)
    {
        var legacyCategory = id.HasValue
            ? await (from category in db.Categories.AsNoTracking()
                     where category.Id == id.Value
                     join country in db.Countries.AsNoTracking() on (int?)category.CountryId equals (int?)country.Id into countries
                     from country in countries.DefaultIfEmpty()
                     select new { CountryId = (int?)country.Id, category.ParentCategoryId }).SingleOrDefaultAsync(ct)
            : null;
        if (id.HasValue && legacyCategory is null) throw new KeyNotFoundException();
        var retainingExistingCountry = legacyCategory?.CountryId == input.CountryId;
        if (!await db.Countries.AnyAsync(x => x.Id == input.CountryId && (x.IsActive || retainingExistingCountry), ct))
            throw new ArgumentException("Country must be active unless retaining the category's existing Country.", nameof(input.CountryId));
        if (legacyCategory is { CountryId: null })
        {
            var categoryId = id.GetValueOrDefault();
            if (await db.Categories.AnyAsync(x => x.ParentCategoryId == categoryId, ct))
                throw new ArgumentException("A category with children cannot move to another Country.");
            var legacyParentCategoryId = input.ClearParentCategory ? null : input.ParentCategoryId ?? legacyCategory.ParentCategoryId;
            if (input.ClearParentCategory && legacyCategory.ParentCategoryId is not null &&
                await db.Products.AnyAsync(x => x.CategoryId == categoryId, ct))
                throw new ArgumentException("A category with products cannot become a Level 1 category.");
            if (legacyParentCategoryId is int legacyParentId)
            {
                if (legacyParentId == id) throw new ArgumentException("A category cannot be its own parent.");
                var parent = await db.Categories.AsNoTracking().SingleOrDefaultAsync(x => x.Id == legacyParentId, ct);
                if (parent is null) throw new ArgumentException("Parent category does not exist.");
                if (parent.Level != 1) throw new ArgumentException("Parent category must be Level 1.");
                if (parent.CountryId != input.CountryId) throw new ArgumentException("Parent category must belong to the same Country.");
            }

            await db.Categories.Where(x => x.Id == categoryId).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Slug, input.Slug)
                .SetProperty(x => x.Name, input.Name)
                .SetProperty(x => x.IsActive, input.IsActive)
                .SetProperty(x => x.CountryId, input.CountryId)
                .SetProperty(x => x.ParentCategoryId, legacyParentCategoryId)
                .SetProperty(x => x.Level, legacyParentCategoryId.HasValue ? (byte)2 : (byte)1), ct);
            return (await Category(categoryId, ct))!;
        }
        var item = id.HasValue ? await db.Categories.SingleOrDefaultAsync(x => x.Id == id, ct) : null;
        if (id.HasValue && item is null) throw new KeyNotFoundException();
        if (item is not null && item.CountryId != input.CountryId && await db.Categories.AnyAsync(x => x.ParentCategoryId == item.Id, ct))
            throw new ArgumentException("A category with children cannot move to another Country.");
        var parentCategoryId = input.ClearParentCategory ? null : input.ParentCategoryId ?? item?.ParentCategoryId;
        if (input.ClearParentCategory && item?.ParentCategoryId is not null &&
            await db.Products.AnyAsync(x => x.CategoryId == item.Id, ct))
            throw new ArgumentException("A category with products cannot become a Level 1 category.");
        if (parentCategoryId is int parentId)
        {
            if (parentId == id) throw new ArgumentException("A category cannot be its own parent.");
            var parent = await db.Categories.AsNoTracking().SingleOrDefaultAsync(x => x.Id == parentId, ct);
            if (parent is null) throw new ArgumentException("Parent category does not exist.");
            if (parent.Level != 1) throw new ArgumentException("Parent category must be Level 1.");
            if (parent.CountryId != input.CountryId) throw new ArgumentException("Parent category must belong to the same Country.");
            if (item is not null && item.Level == 1 && await db.Categories.AnyAsync(x => x.ParentCategoryId == item.Id, ct))
                throw new ArgumentException("A category with children cannot become a child category.");
        }
        item ??= new Category { Slug = input.Slug, Name = input.Name, CountryId = input.CountryId };
        item.Slug = input.Slug; item.Name = input.Name; item.IsActive = input.IsActive;
        item.CountryId = input.CountryId;
        item.ParentCategoryId = parentCategoryId;
        item.Level = parentCategoryId.HasValue ? (byte)2 : (byte)1;
        if (!id.HasValue) db.Categories.Add(item);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsCategorySlugConflict(ex))
        {
            if (!id.HasValue) db.Entry(item).State = EntityState.Detached;
            throw new CategorySlugConflictException(input.Slug);
        }

        return new(item.Id, item.Slug, item.Name, item.IsActive, item.ParentCategoryId, item.CountryId, (await db.Countries.Where(x => x.Id == item.CountryId).Select(x => x.Code).SingleAsync(ct)), (await db.Countries.Where(x => x.Id == item.CountryId).Select(x => x.Name).SingleAsync(ct)));
    }

    private static bool IsCategorySlugConflict(DbUpdateException exception) =>
        exception.GetBaseException() is SqlException { Number: 2601 or 2627 } sqlException &&
        sqlException.Message.Contains("IX_Categories_CountryId_Slug", StringComparison.OrdinalIgnoreCase);
    public async Task<CategoryDeleteResult> DeleteCategory(int id, CancellationToken ct)
    {
        var childCategoryCount = await db.Categories.CountAsync(x => x.ParentCategoryId == id, ct);
        var productCount = await db.Products.CountAsync(x => x.CategoryId == id, ct);
        if (childCategoryCount != 0 || productCount != 0)
            return new CategoryDeleteResult(false, childCategoryCount, productCount);
        var rows = await db.Categories.Where(x => x.Id == id).ExecuteDeleteAsync(ct);
        return new CategoryDeleteResult(rows > 0, childCategoryCount, productCount);
    }

    public async Task<IReadOnlyList<CategoryImportStoredCategory>> CategoryImportSnapshot(CancellationToken ct)
    {
        var categories = await db.Categories.AsNoTracking().OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.Slug, x.Name, x.IsActive, x.ParentCategoryId, ParentSlug = x.ParentCategory == null ? null : x.ParentCategory.Slug, x.SortOrder })
            .ToListAsync(ct);
        var counts = await db.Products.AsNoTracking().GroupBy(x => x.CategoryId)
            .Select(group => new { CategoryId = group.Key, Count = group.Count() }).ToDictionaryAsync(x => x.CategoryId, x => x.Count, ct);
        return categories.Select(x => new CategoryImportStoredCategory(x.Id, x.Slug, x.Name, x.IsActive,
            x.ParentCategoryId, x.ParentSlug, x.SortOrder, counts.GetValueOrDefault(x.Id))).ToArray();
    }

    public async Task ApplyCategoryImport(IReadOnlyList<CategoryImportRow> rows, IReadOnlyList<int> deletedCategoryIds, CancellationToken ct)
    {
        var existing = await db.Categories.ToListAsync(ct);
        var byId = existing.ToDictionary(x => x.Id);
        var deleted = deletedCategoryIds.Select(id => byId[id]).OrderByDescending(x => x.ParentCategoryId.HasValue).ToArray();
        var deletedSet = deletedCategoryIds.ToHashSet();
        foreach (var retainedChild in existing.Where(x => x.ParentCategoryId.HasValue && deletedSet.Contains(x.ParentCategoryId.Value) && !deletedSet.Contains(x.Id)))
        {
            retainedChild.ParentCategoryId = null;
            retainedChild.Level = 1;
        }
        if (existing.Any(x => x.ParentCategoryId.HasValue && deletedSet.Contains(x.ParentCategoryId.Value) && !deletedSet.Contains(x.Id)))
            await db.SaveChangesAsync(ct);
        db.Categories.RemoveRange(deleted);
        if (deleted.Length > 0) await db.SaveChangesAsync(ct);
        var bySlug = existing.Where(x => !deletedSet.Contains(x.Id)).ToDictionary(x => x.Slug, StringComparer.Ordinal);
        var pending = rows.ToArray();
        foreach (var row in pending.Where(x => x.ParentSlug is null))
        {
            if (bySlug.TryGetValue(row.Slug, out var category))
            {
                category.Name = row.Name.Trim();
                category.ParentCategoryId = null;
                category.Level = 1;
                if (row.SortOrder.ValueKind == System.Text.Json.JsonValueKind.Number && row.SortOrder.TryGetInt32(out var suppliedSortOrder))
                    category.SortOrder = suppliedSortOrder;
            }
            else
            {
                category = new Category
                {
                    Slug = row.Slug,
                    Name = row.Name.Trim(),
                    Level = 1,
                    SortOrder = row.SortOrder.ValueKind == System.Text.Json.JsonValueKind.Number && row.SortOrder.TryGetInt32(out var suppliedSortOrder)
                        ? suppliedSortOrder
                        : 0
                };
                db.Categories.Add(category);
                bySlug.Add(category.Slug, category);
            }
        }
        await db.SaveChangesAsync(ct);
        foreach (var row in pending)
        {
            if (row.ParentSlug is null) continue;
            int? parentId = row.ParentSlug is null ? null : bySlug[row.ParentSlug].Id;
            if (bySlug.TryGetValue(row.Slug, out var category))
            {
                category.Name = row.Name.Trim();
                category.ParentCategoryId = parentId;
                category.Level = parentId.HasValue ? (byte)2 : (byte)1;
                if (row.SortOrder.ValueKind == System.Text.Json.JsonValueKind.Number && row.SortOrder.TryGetInt32(out var suppliedSortOrder))
                    category.SortOrder = suppliedSortOrder;
            }
            else
            {
                category = new Category
                {
                    Slug = row.Slug,
                    Name = row.Name.Trim(),
                    ParentCategoryId = parentId,
                    Level = 2,
                    SortOrder = row.SortOrder.ValueKind == System.Text.Json.JsonValueKind.Number && row.SortOrder.TryGetInt32(out var suppliedSortOrder)
                        ? suppliedSortOrder
                        : 0
                };
                db.Categories.Add(category);
                bySlug.Add(category.Slug, category);
            }
        }
        await db.SaveChangesAsync(ct);
    }

    public Task<Page<AdminShop>> Shops(int page, int size, CancellationToken ct) => PageOf(
        from shop in db.PartnerShops.AsNoTracking().OrderBy(x => x.Id)
        join country in db.Countries.AsNoTracking() on (int?)shop.CountryId equals (int?)country.Id into countries
        from country in countries.DefaultIfEmpty()
        select new AdminShop(shop.Id, shop.Slug, shop.Name, shop.WebsiteUrl, shop.IsActive, shop.ShowOnHome,
            shop.HomeDisplayOrder, (int?)country.Id, country.Code, country.Name), page, size, ct);
    public Task<AdminShop?> Shop(int id, CancellationToken ct) =>
        (from shop in db.PartnerShops.AsNoTracking()
         where shop.Id == id
         join country in db.Countries.AsNoTracking() on (int?)shop.CountryId equals (int?)country.Id into countries
         from country in countries.DefaultIfEmpty()
         select new AdminShop(shop.Id, shop.Slug, shop.Name, shop.WebsiteUrl, shop.IsActive, shop.ShowOnHome,
             shop.HomeDisplayOrder, (int?)country.Id, country.Code, country.Name))
        .SingleOrDefaultAsync(ct);
    public async Task<AdminShop> SaveShop(int? id, ShopInput input, CancellationToken ct)
    {
        if (!await db.Countries.AnyAsync(x => x.Id == input.CountryId && x.IsActive, ct)) throw new ArgumentException("Country must exist and be active.", nameof(input.CountryId));
        var legacyShop = id.HasValue
            ? await (from shop in db.PartnerShops.AsNoTracking()
                     where shop.Id == id.Value
                     join country in db.Countries.AsNoTracking() on (int?)shop.CountryId equals (int?)country.Id into countries
                     from country in countries.DefaultIfEmpty()
                     select new { CountryId = (int?)country.Id }).SingleOrDefaultAsync(ct)
            : null;
        if (id.HasValue && legacyShop is null) throw new KeyNotFoundException();
        if (legacyShop is { CountryId: null })
        {
            var shopId = id.GetValueOrDefault();
            var update = db.PartnerShops.Where(x => x.Id == shopId).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Slug, input.Slug)
                .SetProperty(x => x.Name, input.Name)
                .SetProperty(x => x.WebsiteUrl, input.WebsiteUrl)
                .SetProperty(x => x.IsActive, input.IsActive)
                .SetProperty(x => x.CountryId, input.CountryId), ct);
            await update;
            if (input.ShowOnHome.HasValue)
                await db.PartnerShops.Where(x => x.Id == shopId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ShowOnHome, input.ShowOnHome.Value), ct);
            if (input.HomeDisplayOrder.IsSpecified)
                await db.PartnerShops.Where(x => x.Id == shopId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HomeDisplayOrder, input.HomeDisplayOrder.Value), ct);
            return (await Shop(shopId, ct))!;
        }
        var item = id.HasValue ? await db.PartnerShops.SingleOrDefaultAsync(x => x.Id == id, ct) : null;
        if (id.HasValue && item is null) throw new KeyNotFoundException();
        item ??= new PartnerShop { Slug = input.Slug, Name = input.Name, CountryId = input.CountryId };
        item.Slug = input.Slug; item.Name = input.Name; item.WebsiteUrl = input.WebsiteUrl; item.IsActive = input.IsActive;
        item.CountryId = input.CountryId;
        if (input.ShowOnHome.HasValue) item.ShowOnHome = input.ShowOnHome.Value;
        if (input.HomeDisplayOrder.IsSpecified) item.HomeDisplayOrder = input.HomeDisplayOrder.Value;
        if (!id.HasValue) db.PartnerShops.Add(item);
        await db.SaveChangesAsync(ct); return new(item.Id, item.Slug, item.Name, item.WebsiteUrl, item.IsActive, item.ShowOnHome, item.HomeDisplayOrder, item.CountryId, (await db.Countries.Where(x => x.Id == item.CountryId).Select(x => x.Code).SingleAsync(ct)), (await db.Countries.Where(x => x.Id == item.CountryId).Select(x => x.Name).SingleAsync(ct)));
    }
    public async Task<bool> DeleteShop(int id, CancellationToken ct) { var rows = await db.PartnerShops.Where(x => x.Id == id).ExecuteDeleteAsync(ct); return rows > 0; }

    public Task<Page<AdminProduct>> Products(int page, int size, bool? isActive, CancellationToken ct)
    {
        var query = db.Products.AsNoTracking();
        if (isActive.HasValue) query = query.Where(x => x.IsActive == isActive.Value);
        return ProductsPage(query.OrderBy(x => x.Id), page, size, ct);
    }
    public async Task<AdminProduct?> Product(int id, CancellationToken ct)
    {
        var product = await db.Products.AsNoTracking().Include(x => x.Images).SingleOrDefaultAsync(x => x.Id == id, ct);
        return product is null ? null : ToDto(product);
    }
    public async Task<AdminProduct> SaveProduct(int? id, ProductInput input, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await db.Categories.AnyAsync(x => x.Id == input.CategoryId && x.Level == 2, ct)) throw new ArgumentException("Category does not exist or is not a Level 2 category.");
        var item = id.HasValue ? await db.Products.Include(x => x.Images).SingleOrDefaultAsync(x => x.Id == id, ct) : null;
        if (id.HasValue && item is null) throw new KeyNotFoundException();
        item ??= new Product { Slug = input.Slug, Name = input.Name };
        var previousImageUrl = item.ImageUrl;
        var oldImages = id.HasValue
            ? await db.ProductImages.Where(x => x.ProductId == id.Value)
                .Select(x => new { x.FileId, x.Card600FileId, x.Detail1000FileId }).ToListAsync(ct)
            : [];
        var oldFileIds = oldImages.SelectMany(x => new Guid?[] { x.FileId, x.Card600FileId, x.Detail1000FileId })
            .Where(x => x.HasValue).Select(x => x!.Value).ToArray();
        var requestedFileId = TryParseFileUrl(input.ImageUrl);
        var fileIds = oldFileIds.Append(requestedFileId ?? Guid.Empty).Where(x => x != Guid.Empty).Distinct().ToArray();
        var fileRepository = new EfFileRepository(db);
        await fileRepository.AcquireFileLocks(fileIds, ct);
        if (requestedFileId.HasValue) await fileRepository.VerifyActiveFiles([requestedFileId.Value], ct);
        item.Slug = input.Slug; item.Name = input.Name; item.Brand = input.Brand; item.Description = input.Description; item.CategoryId = input.CategoryId; item.IsActive = input.IsActive;
        if (!id.HasValue || !string.Equals(previousImageUrl, input.ImageUrl, StringComparison.Ordinal))
        {
            if (id.HasValue) await ApplyLegacyProductImageChange(item, previousImageUrl, input.ImageUrl, ct);
            else item.ImageUrl = input.ImageUrl;
        }
        if (!id.HasValue) db.Products.Add(item);
        await db.SaveChangesAsync(ct);
        if (!id.HasValue && !string.IsNullOrWhiteSpace(input.ImageUrl))
        {
            var fileId = TryParseFileUrl(input.ImageUrl);
            var image = fileId.HasValue
                ? ProductImage.CreateFile(item.Id, 0, fileId.Value, null, clock.GetUtcNow().UtcDateTime)
                : ProductImage.CreateExternal(item.Id, 0, input.ImageUrl, null, clock.GetUtcNow().UtcDateTime);
            db.ProductImages.Add(image);
            await db.SaveChangesAsync(ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return ToDto(item);
    }

    public async Task<IReadOnlyList<AdminProductImage>?> ProductImages(int productId, CancellationToken ct)
    {
        if (!await db.Products.AsNoTracking().AnyAsync(x => x.Id == productId, ct)) return null;
        var rows = await db.ProductImages.AsNoTracking().Where(x => x.ProductId == productId).OrderBy(x => x.SortOrder).ToListAsync(ct);
        var ids = rows.SelectMany(x => new Guid?[] { x.FileId, x.Card600FileId, x.Detail1000FileId }).Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        HashSet<Guid> available;
        try { available = await db.Files.AsNoTracking().Where(x => ids.Contains(x.Id) && x.ContentType.StartsWith("image/")).Select(x => x.Id).ToHashSetAsync(ct); }
        catch (SqlException) { available = []; }
        return rows.Select(x => ToAdminProductImage(x, x.FileId is null || available.Contains(x.FileId.Value), available)).ToArray();
    }

    public Task<Guid?> ProductImageFileId(int productId, Guid imageId, CancellationToken ct) => db.ProductImages.AsNoTracking()
        .Where(x => x.ProductId == productId && x.Id == imageId).Select(x => x.FileId).SingleOrDefaultAsync(ct);

    public async Task<IReadOnlyList<ProductImageFileCheck>> CheckFiles(IReadOnlyList<Guid> fileIds, CancellationToken ct)
    {
        if (fileIds.Count == 0) return [];
        try
        {
            var metadata = await db.Files.AsNoTracking().Where(x => fileIds.Contains(x.Id)).Select(x => new { x.Id, x.ContentType }).ToListAsync(ct);
            return fileIds.Select(id => { var file = metadata.FirstOrDefault(x => x.Id == id); return new ProductImageFileCheck(id, file is not null, file?.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true); }).ToArray();
        }
        catch (SqlException) { throw new ProductImageFilesUnavailableException(); }
    }

    public async Task<IReadOnlyList<AdminProductImage>?> ReplaceProductImages(int productId, IReadOnlyList<ProductImageInput> input, DateTime nowUtc, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var product = await db.Products.SingleOrDefaultAsync(x => x.Id == productId, ct);
        if (product is null) return null;
        var existing = await db.ProductImages.Where(x => x.ProductId == productId).ToListAsync(ct);
        var affectedIds = existing.SelectMany(x => new Guid?[] { x.FileId, x.Card600FileId, x.Detail1000FileId })
            .Concat(input.Select(x => x.FileId)).Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        var fileRepository = new EfFileRepository(db);
        await fileRepository.AcquireFileLocks(affectedIds, ct);
        var newlyReferencedIds = input.Where(x => x.FileId.HasValue).Select(x => x.FileId!.Value).Distinct().ToArray();
        await fileRepository.VerifyActiveFiles(newlyReferencedIds, ct);
        foreach (var image in existing) image.SortOrder += 20;
        await db.SaveChangesAsync(ct);

        var keep = new HashSet<ProductImage>();
        var result = new List<ProductImage>(input.Count);
        foreach (var item in input.OrderBy(x => x.SortOrder))
        {
            var source = item.FileId.HasValue ? $"f:{item.FileId.Value:D}" : $"u:{item.ExternalUrl!.Trim()}";
            var match = item.Id.HasValue ? existing.SingleOrDefault(x => x.Id == item.Id.Value) : null;
            if (item.Id.HasValue && match is null) throw new ArgumentException("An image ID does not belong to this product.");
            match ??= existing.FirstOrDefault(x => !keep.Contains(x) && ImageSourceKey(x) == source);
            if (match is null)
                match = item.FileId.HasValue
                    ? ProductImage.CreateFile(productId, item.SortOrder, item.FileId.Value, item.AltText, nowUtc)
                    : ProductImage.CreateExternal(productId, item.SortOrder, item.ExternalUrl!, item.AltText, nowUtc);
            else
            {
                var existingSource = ImageSourceKey(match);
                if (existingSource != source)
                {
                    match.FileId = item.FileId;
                    match.ExternalUrl = item.ExternalUrl?.Trim();
                    match.Card600FileId = null;
                    match.Detail1000FileId = null;
                    match.Card600Status = match.Detail1000Status = "pending";
                    match.Card600Error = match.Detail1000Error = null;
                }
                match.SortOrder = item.SortOrder;
                match.AltText = item.AltText?.Trim();
                match.UpdatedAtUtc = nowUtc;
            }
            keep.Add(match);
            result.Add(match);
        }
        db.ProductImages.RemoveRange(existing.Where(x => !keep.Contains(x)));
        db.ProductImages.AddRange(result.Where(x => !existing.Contains(x)));
        var main = result.FirstOrDefault();
        product.ImageUrl = main?.CardUrl;
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return await ProductImages(productId, ct);
    }

    private async Task ApplyLegacyProductImageChange(Product product, string? previousImageUrl, string? requestedImageUrl, CancellationToken ct)
    {
        var images = await db.ProductImages.Where(x => x.ProductId == product.Id).OrderBy(x => x.SortOrder).ToListAsync(ct);
        foreach (var image in images) image.SortOrder += 20;
        await db.SaveChangesAsync(ct);
        var existing = images.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(requestedImageUrl))
        {
            if (existing is not null) db.ProductImages.Remove(existing);
        }
        else
        {
            var requestedFileId = TryParseFileUrl(requestedImageUrl);
            var matching = images.FirstOrDefault(x => requestedFileId.HasValue ? x.FileId == requestedFileId : string.Equals(x.ExternalUrl, requestedImageUrl, StringComparison.Ordinal));
            if (matching is not null)
            {
                matching.SortOrder = -1;
            }
            else
            {
                if (existing is not null) db.ProductImages.Remove(existing);
                var main = requestedFileId.HasValue
                    ? ProductImage.CreateFile(product.Id, 0, requestedFileId.Value, null, clock.GetUtcNow().UtcDateTime)
                    : ProductImage.CreateExternal(product.Id, 0, requestedImageUrl, null, clock.GetUtcNow().UtcDateTime);
                main.SortOrder = -1;
                db.ProductImages.Add(main);
                images.Insert(0, main);
            }
        }
        var remaining = images.Where(x => db.Entry(x).State != EntityState.Deleted).OrderBy(x => x.SortOrder < 0 ? int.MinValue : x.SortOrder).ToArray();
        for (var index = 0; index < remaining.Length; index++) remaining[index].SortOrder = index;
        product.ImageUrl = remaining.FirstOrDefault()?.CardUrl;
        if (remaining.Length == 0) product.ImageUrl = null;
    }

    private static Guid? TryParseFileUrl(string? url) => url is { Length: 43 } && url.StartsWith("/files/", StringComparison.OrdinalIgnoreCase)
        && Guid.TryParse(url[7..], out var id) ? id : null;
    private static string ImageSourceKey(ProductImage image) => image.FileId.HasValue ? $"f:{image.FileId.Value:D}" : $"u:{image.ExternalUrl}";
    private static AdminProductImage ToAdminProductImage(ProductImage image, bool sourceAvailable, ISet<Guid> available)
    {
        var source = image.SourceUrl;
        var url600 = image.Card600FileId.HasValue ? $"/files/{image.Card600FileId.Value:D}" : source;
        var url1000 = image.Detail1000FileId.HasValue ? $"/files/{image.Detail1000FileId.Value:D}" : source;
        return new AdminProductImage(image.Id, image.SortOrder, image.AltText, image.FileId, source, url600, url1000, sourceAvailable,
            image.Card600FileId.HasValue ? available.Contains(image.Card600FileId.Value) ? "ready" : "unavailable" : image.Card600Status,
            image.Detail1000FileId.HasValue ? available.Contains(image.Detail1000FileId.Value) ? "ready" : "unavailable" : image.Detail1000Status,
            image.Card600Error, image.Detail1000Error);
    }

    public async Task SaveProductImageDerivatives(string actor, int productId, Guid sourceFileId, Guid? cardFileId, string cardStatus, string? cardError,
        Guid? detailFileId, string detailStatus, string? detailError, DateTime nowUtc, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var currentImages = await db.ProductImages.Where(x => x.ProductId == productId && x.FileId == sourceFileId)
            .Select(x => new { x.FileId, x.Card600FileId, x.Detail1000FileId }).ToListAsync(ct);
        var currentIds = currentImages.SelectMany(x => new Guid?[] { x.FileId, x.Card600FileId, x.Detail1000FileId }).ToArray();
        var newIds = new[] { sourceFileId, cardFileId, detailFileId }.Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        var affectedIds = currentIds.Where(x => x.HasValue).Select(x => x!.Value).Concat(newIds).Distinct().ToArray();
        var fileRepository = new EfFileRepository(db);
        await fileRepository.AcquireFileLocks(affectedIds, ct);
        await fileRepository.VerifyActiveFiles(newIds, ct);
        var image = await db.ProductImages.SingleOrDefaultAsync(x => x.ProductId == productId && x.FileId == sourceFileId, ct);
        if (image is null) return;
        var before = new { image.Card600FileId, image.Detail1000FileId, image.Card600Status, image.Detail1000Status, image.Card600Error, image.Detail1000Error };
        var derivativeIds = new[] { cardFileId, detailFileId }.Where(x => x.HasValue).Select(x => x!.Value).ToArray();
        HashSet<Guid> validCard = [];
        HashSet<Guid> validDetail = [];
        var metadata = await db.Files.AsNoTracking().Where(x => derivativeIds.Contains(x.Id) && x.DerivedFromFileId == sourceFileId && x.ContentType.StartsWith("image/"))
            .Select(x => new { x.Id, x.Width, x.Height, x.DerivedPreset }).ToListAsync(ct);
        validCard = metadata.Where(x => x.Width == 600 && x.Height == 600 && x.DerivedPreset == "home-600x600").Select(x => x.Id).ToHashSet();
        validDetail = metadata.Where(x => x.Width == 1000 && x.Height == 1000 && x.DerivedPreset == "product-detail-1000x1000").Select(x => x.Id).ToHashSet();
        if (cardFileId.HasValue) image.Card600FileId = validCard.Contains(cardFileId.Value) ? cardFileId : null;
        if (detailFileId.HasValue) image.Detail1000FileId = validDetail.Contains(detailFileId.Value) ? detailFileId : null;
        image.Card600Status = image.Card600FileId.HasValue ? "ready" : cardStatus;
        image.Detail1000Status = image.Detail1000FileId.HasValue ? "ready" : detailStatus;
        image.Card600Error = image.Card600FileId.HasValue ? null : cardError;
        image.Detail1000Error = image.Detail1000FileId.HasValue ? null : detailError;
        image.UpdatedAtUtc = nowUtc;
        if (image.SortOrder == 0)
        {
            var product = await db.Products.SingleAsync(x => x.Id == productId, ct);
            product.ImageUrl = image.CardUrl;
        }
        db.AdminAuditLogs.Add(new DomainAuditLog { ActorSubject = actor, Action = "generate_derivatives", ResourceType = "product_images",
            ResourceId = productId.ToString(), CreatedAtUtc = nowUtc, BeforeJson = Redact(before), AfterJson = Redact(new { image.Card600FileId, image.Detail1000FileId, image.Card600Status, image.Detail1000Status, image.Card600Error, image.Detail1000Error }) });
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }
    public async Task<bool> DeleteProduct(int id, CancellationToken ct)
    {
        try
        {
            var rows = await db.Products.Where(x => x.Id == id).ExecuteDeleteAsync(ct);
            return rows > 0;
        }
        catch (SqlException exception) when (exception.Number == 547)
        {
            throw new ProductDeleteConflictException();
        }
    }

    public async Task<AdminOfferPage> Offers(AdminOfferQuery request, DateTime nowUtc, CancellationToken ct)
    {
        var offers = db.ProductOffers.AsNoTracking();
        var staleCutoff = nowUtc.AddHours(-request.StaleHours);
        var counts = new AdminOfferCounts(await offers.CountAsync(ct), await offers.CountAsync(x => x.IsOutlier, ct),
            await offers.CountAsync(x => x.UpdatedAtUtc < staleCutoff, ct), await offers.CountAsync(x => x.StockStatus == "out_of_stock", ct), await offers.CountAsync(x => !x.IsActive, ct));
        var eligible = db.ProductOffers.AsNoTracking().Where(x => x.IsActive && !x.IsOutlier && x.StockStatus == "in_stock" && x.UpdatedAtUtc >= nowUtc.AddDays(-30) && x.Product.IsActive && x.PartnerShop.IsActive);
        var query = offers;
        if (!string.IsNullOrWhiteSpace(request.Q))
        {
            var term = request.Q.Trim();
            query = query.Where(x => x.Product.Name.Contains(term) || x.PartnerShop.Name.Contains(term) || db.SourceItemMappings.Any(m => m.ProductOfferId == x.Id && m.ExternalSku.Contains(term)));
        }
        if (request.ShopId is int shopId) query = query.Where(x => x.PartnerShopId == shopId);
        if (request.ProductId is int productId) query = query.Where(x => x.ProductId == productId);
        query = request.Filter switch
        {
            "outlier" => query.Where(x => x.IsOutlier), "stale" => query.Where(x => x.UpdatedAtUtc < staleCutoff),
            "out_of_stock" => query.Where(x => x.StockStatus == "out_of_stock"), "inactive" => query.Where(x => !x.IsActive), _ => query
        };
        var total = await query.CountAsync(ct);
        var ordered = request.Sort switch
        {
            "oldest" => query.OrderBy(x => x.UpdatedAtUtc).ThenBy(x => x.Id),
            "priceAsc" => query.OrderBy(x => x.PriceVnd).ThenBy(x => x.Id),
            "priceDesc" => query.OrderByDescending(x => x.PriceVnd).ThenBy(x => x.Id),
            "name" => query.OrderBy(x => x.Product.Name.ToLower()).ThenBy(x => x.Id),
            _ => query.OrderBy(x => x.IsOutlier ? 0 : x.UpdatedAtUtc < staleCutoff ? 1 : x.StockStatus == "out_of_stock" ? 2 : 3)
                .ThenBy(x => x.IsOutlier || x.UpdatedAtUtc < staleCutoff || x.StockStatus == "out_of_stock" ? x.UpdatedAtUtc : DateTime.MaxValue)
                .ThenByDescending(x => !(x.IsOutlier || x.UpdatedAtUtc < staleCutoff || x.StockStatus == "out_of_stock") ? x.UpdatedAtUtc : DateTime.MinValue).ThenBy(x => x.Id)
        };
        var rows = await ordered.Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).Select(x => new
        {
            x.Id, x.ProductId, x.PartnerShopId, x.PriceVnd, x.Url, x.IsActive, x.IsOutlier, x.UpdatedAtUtc,
            ProductName = x.Product.Name, ProductImageUrl = x.Product.ImageUrl, PartnerShopName = x.PartnerShop.Name,
            ExternalSku = db.SourceItemMappings.Where(m => m.ProductOfferId == x.Id).OrderBy(m => m.Id).Select(m => m.ExternalSku).FirstOrDefault(),
            x.ImageUrl, x.OriginalPriceVnd, x.StockStatus, x.OutlierReason,
            LowestPriceVnd = eligible.Where(e => e.ProductId == x.ProductId).Select(e => (int?)e.PriceVnd).Min(),
            OtherAverage = eligible.Where(e => e.ProductId == x.ProductId && e.Id != x.Id).Select(e => (decimal?)e.PriceVnd).Average()
        }).ToListAsync(ct);
        var items = rows.Select(x =>
        {
            var delta = x.LowestPriceVnd is int low ? x.PriceVnd - low : (int?)null;
            var pct = x.LowestPriceVnd is > 0 ? decimal.Round((decimal)delta!.Value * 100m / x.LowestPriceVnd.Value, 1, MidpointRounding.AwayFromZero) : (decimal?)null;
            var deviation = x.OtherAverage is > 0 ? decimal.Round((x.PriceVnd - x.OtherAverage.Value) * 100m / x.OtherAverage.Value, 1, MidpointRounding.AwayFromZero) : (decimal?)null;
            return new AdminOfferListItem(x.Id, x.ProductId, x.PartnerShopId, x.PriceVnd, x.Url, x.IsActive, x.IsOutlier, DateTime.SpecifyKind(x.UpdatedAtUtc, DateTimeKind.Utc), x.ProductName, x.ProductImageUrl, x.PartnerShopName, x.ExternalSku, x.ImageUrl, x.OriginalPriceVnd, x.StockStatus, x.LowestPriceVnd, delta, pct, x.OutlierReason, x.OtherAverage, deviation);
        }).ToArray();
        return new(items, request.Page, request.PageSize, total, counts);
    }
    public async Task<IReadOnlyList<AdminOfferHistoryPoint>?> OfferHistory(int id, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        if (!await db.ProductOffers.AsNoTracking().AnyAsync(x => x.Id == id, ct)) return null;
        var rows = await db.ProductOfferSnapshots.AsNoTracking().Where(x => x.ProductOfferId == id && x.CapturedAtUtc >= fromUtc && x.CapturedAtUtc < toUtc)
            .OrderBy(x => x.CapturedAtUtc).ThenBy(x => x.Id).Select(x => new { x.CapturedAtUtc, x.PriceVnd }).ToListAsync(ct);
        return rows.Select(x => new AdminOfferHistoryPoint(DateTime.SpecifyKind(x.CapturedAtUtc, DateTimeKind.Utc), x.PriceVnd)).ToArray();
    }
    public Task<AdminOffer?> Offer(int id, CancellationToken ct) => db.ProductOffers.AsNoTracking().Where(x => x.Id == id)
        .Select(x => new AdminOffer(x.Id, x.ProductId, x.PartnerShopId, x.PriceVnd, x.Url, x.IsActive, x.IsOutlier, x.UpdatedAtUtc, x.OutlierReason)).SingleOrDefaultAsync(ct);
    public async Task<AdminOffer?> SaveOffer(int id, OfferInput input, CancellationToken ct)
    {
        var item = await db.ProductOffers.SingleOrDefaultAsync(x => x.Id == id, ct); if (item is null) return null;
        item.PriceVnd = input.PriceVnd; item.Url = input.Url; item.IsActive = input.IsActive; item.IsOutlier = input.IsOutlier; item.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct); return new(item.Id, item.ProductId, item.PartnerShopId, item.PriceVnd, item.Url, item.IsActive, item.IsOutlier, item.UpdatedAtUtc, item.OutlierReason);
    }
    public async Task<AdminOffer?> ApproveOffer(int id, CancellationToken ct)
    {
        var item = await db.ProductOffers.SingleOrDefaultAsync(x => x.Id == id, ct); if (item is null) return null;
        item.IsActive = true; item.IsOutlier = false; item.UpdatedAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct); return new(item.Id, item.ProductId, item.PartnerShopId, item.PriceVnd, item.Url, item.IsActive, item.IsOutlier, item.UpdatedAtUtc, item.OutlierReason);
    }
    public async Task<AdminOffer?> SaveOfferOutlierReason(int id, string? reason, CancellationToken ct)
    {
        var item = await db.ProductOffers.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (item is null) return null;
        item.OutlierReason = reason;
        await db.SaveChangesAsync(ct);
        return new(item.Id, item.ProductId, item.PartnerShopId, item.PriceVnd, item.Url, item.IsActive, item.IsOutlier, item.UpdatedAtUtc, item.OutlierReason);
    }

    public async Task<OfferImportResult> ImportOffer(string actor, OfferImportInput input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var product = await db.Products.SingleOrDefaultAsync(x => x.Id == input.ProductId && x.IsActive, ct)
            ?? throw new KeyNotFoundException("Active product not found.");
        var shop = await db.PartnerShops.SingleOrDefaultAsync(x => x.Id == input.PartnerShopId && x.IsActive, ct)
            ?? throw new KeyNotFoundException("Active partner shop not found.");
        var source = await db.DataSources.SingleOrDefaultAsync(x => x.Id == input.DataSourceId && x.State == DataSourceState.Active, ct)
            ?? throw new KeyNotFoundException("Active data source not found.");
        if (DataSource.CellphoneSCategories.ContainsKey(source.Key) && source.PartnerShopId != shop.Id)
            throw new ArgumentException("CellphoneS data source is not associated with the requested partner shop.");

        var mapping = await db.SourceItemMappings
            .FromSqlInterpolated($"SELECT * FROM [SourceItemMappings] WITH (UPDLOCK, HOLDLOCK) WHERE [DataSourceId] = {input.DataSourceId} AND [ExternalSku] = {input.ExternalSku}")
            .SingleOrDefaultAsync(ct);
        if (mapping?.ProductId is int mappedProductId && mappedProductId != product.Id)
            throw new AdminOfferImportConflictException();

        var created = mapping?.ProductOfferId is null;
        ProductOffer offer;
        object? before = null;
        if (mapping is null)
        {
            mapping = new SourceItemMapping(source.Id, input.ExternalSku, product.Name, product.Brand);
            mapping.AssignProduct(product.Id);
            mapping.UpdateImportedOfferDetails(input.ImageUrl, input.OriginalPriceVnd);
            db.SourceItemMappings.Add(mapping);
            offer = new ProductOffer { ProductId = product.Id, PartnerShopId = shop.Id, PriceVnd = input.PriceVnd, OriginalPriceVnd = input.OriginalPriceVnd, Url = input.SourceUrl, ImageUrl = input.ImageUrl, UpdatedAtUtc = input.SourceScrapedAtUtc, IsActive = true };
            db.ProductOffers.Add(offer);
        }
        else
        {
            before = new { mapping.Id, mapping.DataSourceId, mapping.ExternalSku, mapping.ProductId, mapping.ProductOfferId, mapping.Name, mapping.Brand, mapping.ImageUrl, mapping.OriginalPriceVnd };
            mapping.AssignProduct(product.Id);
            mapping.UpdateImportedOfferDetails(input.ImageUrl, input.OriginalPriceVnd);
            if (mapping.ProductOfferId is int offerId)
            {
                offer = await db.ProductOffers.SingleOrDefaultAsync(x => x.Id == offerId, ct)
                    ?? throw new InvalidOperationException("Source mapping references a missing offer.");
                before = new { mapping = before, offer.Id, offer.ProductId, offer.PartnerShopId, offer.PriceVnd, offer.OriginalPriceVnd, offer.Url, offer.ImageUrl, offer.UpdatedAtUtc };
                offer.ProductId = product.Id;
                offer.PartnerShopId = shop.Id;
                offer.PriceVnd = input.PriceVnd;
                offer.OriginalPriceVnd = input.OriginalPriceVnd;
                offer.Url = input.SourceUrl;
                offer.ImageUrl = input.ImageUrl;
                offer.UpdatedAtUtc = input.SourceScrapedAtUtc;
                offer.IsActive = true;
                offer.IsOutlier = false;
            }
            else
            {
                offer = new ProductOffer { ProductId = product.Id, PartnerShopId = shop.Id, PriceVnd = input.PriceVnd, OriginalPriceVnd = input.OriginalPriceVnd, Url = input.SourceUrl, ImageUrl = input.ImageUrl, UpdatedAtUtc = input.SourceScrapedAtUtc, IsActive = true };
                db.ProductOffers.Add(offer);
            }
        }

        await db.SaveChangesAsync(ct);
        mapping.SetOffer(offer.Id);
        await db.SaveChangesAsync(ct);
        var dto = new ImportedOffer(offer.Id, offer.ProductId, offer.PartnerShopId, offer.PriceVnd, offer.OriginalPriceVnd, offer.Url!, offer.UpdatedAtUtc, offer.ImageUrl);
        var after = new { offer = dto, mapping = new { mapping.DataSourceId, mapping.ExternalSku, mapping.ProductId, mapping.ProductOfferId, mapping.Name, mapping.Brand, mapping.ImageUrl } };
        db.AdminAuditLogs.Add(new DomainAuditLog { ActorSubject = actor, Action = created ? "create" : "update", ResourceType = "offer_import", ResourceId = offer.Id.ToString(), CreatedAtUtc = clock.GetUtcNow().UtcDateTime, BeforeJson = Redact(before), AfterJson = Redact(after) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(dto, created);
    }

    public async Task<IReadOnlyList<AdminMatching>> Matching(CancellationToken ct)
    {
        return await LoadMatchingQueue(true, ct);
    }
    public async Task<IReadOnlyList<AdminMatching>> MatchingQueue(CancellationToken ct) => await LoadMatchingQueue(false, ct);
    private async Task<IReadOnlyList<AdminMatching>> LoadMatchingQueue(bool pendingOnly, CancellationToken ct)
    {
        var query = db.ProductMatchings.AsNoTracking().Where(x => x.ProductId == null && !x.IsApproved);
        if (pendingOnly) query = query.Where(x => x.Status == "pending");
        else query = query.Where(x => x.Status == "pending" || x.Status == "skipped");
        var items = await query.OrderBy(x => x.CreatedAtUtc).Select(MatchingDto).ToListAsync(ct);
        var identities = items.Where(x => x.DataSourceId.HasValue && x.ExternalSku != null).Select(x => new { Source = x.DataSourceId!.Value, Sku = x.ExternalSku! }).ToArray();
        var sourceIds = identities.Select(x => x.Source).Distinct().ToArray();
        var skus = identities.Select(x => x.Sku).Distinct().ToArray();
        var mappings = await db.SourceItemMappings.AsNoTracking().Where(m => sourceIds.Contains(m.DataSourceId) && skus.Contains(m.ExternalSku))
            .Select(m => new { m.DataSourceId, m.ExternalSku, m.SpecificationsJson, m.ImageUrl, m.OriginalPriceVnd, m.ProductOfferId }).ToListAsync(ct);
        var sources = await db.DataSources.AsNoTracking().Select(x => new { x.Id, x.DisplayName, x.PartnerShopId })
            .ToDictionaryAsync(x => x.Id, ct);
        var offerIds = mappings.Where(x => x.ProductOfferId.HasValue).Select(x => x.ProductOfferId!.Value).Distinct().ToArray();
        var offers = await db.ProductOffers.AsNoTracking().Where(x => offerIds.Contains(x.Id))
            .Select(x => new { x.Id, x.PriceVnd, x.PartnerShopId }).ToDictionaryAsync(x => x.Id, ct);
        var shopIds = sources.Values.Where(x => x.PartnerShopId.HasValue).Select(x => x.PartnerShopId!.Value).Distinct().ToArray();
        var shops = await db.PartnerShops.AsNoTracking().Where(x => shopIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Name }).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        return items.Select(item =>
        {
            var mapping = mappings.FirstOrDefault(m => m.DataSourceId == item.DataSourceId && m.ExternalSku == item.ExternalSku);
            var specs = mapping is null ? null : (string?)mapping.SpecificationsJson;
            var imageUrl = mapping is null ? null : (string?)mapping.ImageUrl;
            sources.TryGetValue(item.DataSourceId ?? 0, out var source);
            var offer = mapping?.ProductOfferId is int offerId && offers.TryGetValue(offerId, out var existingOffer) ? existingOffer : null;
            var partnerShopId = source?.PartnerShopId is int id && shops.TryGetValue(id, out var shopName) ? id : (int?)null;
            var partnerShopName = partnerShopId is int existingShopId ? shops[existingShopId] : null;
            var attrs = LaptopMatchingAttributeParser.Parse(item.Name, item.Brand, specs);
            var group = attrs.Brand is not null && attrs.Line is not null && attrs.Chip is not null && attrs.Gpu is not null && attrs.RamGb.HasValue && attrs.SsdGb.HasValue && attrs.Screen is not null && attrs.IsAccessory == false
                ? string.Join('|', attrs.Brand.ToLowerInvariant(), attrs.Line.ToLowerInvariant(), attrs.Chip.ToLowerInvariant(), attrs.Gpu.ToLowerInvariant(), attrs.RamGb.Value, attrs.SsdGb.Value, attrs.Screen.ToLowerInvariant()) : null;
            return item with { Attributes = attrs, Source = source?.DisplayName, GroupKey = group,
                SourceDetail = new AdminMatchingSourceDetail(specs, imageUrl, offer?.PriceVnd, mapping?.OriginalPriceVnd,
                    source?.Id, source?.DisplayName, partnerShopId, partnerShopName),
                NeedsStandardImage = !IsFilesImageUrl(imageUrl) };
        }).ToArray();
    }
    public async Task<IReadOnlyList<AdminAttachedMatching>> MatchingsForProduct(int productId, CancellationToken ct) => await db.ProductMatchings.AsNoTracking()
        .Where(x => x.ProductId == productId)
        .OrderBy(x => x.CreatedAtUtc)
        .Select(x => new AdminAttachedMatching(x.Id, x.Name, x.Brand, x.ProductId, x.CreatedAtUtc, x.IsApproved, x.ExternalSku, x.DataSourceId, x.DataSourceId.HasValue ? db.DataSources.Where(source => source.Id == x.DataSourceId.Value).Select(source => source.DisplayName).SingleOrDefault() : null))
        .ToListAsync(ct);
    public Task<CompareShopAPI.Domain.Admin.ProductMatching?> MatchingForUnlink(int id, CancellationToken ct) => db.ProductMatchings.SingleOrDefaultAsync(x => x.Id == id, ct);
    public async Task<IReadOnlyList<MatchingCandidateProduct>> MatchingCandidateProducts(IReadOnlyList<MatchingCandidateInput> pending, CancellationToken ct)
    {
        if (pending.Count == 0) return [];
        // All active products remain eligible: the advisory policy has no score threshold.
        var products = await db.Products.AsNoTracking().Where(x => x.IsActive).Select(x => new { x.Id, x.Name, x.Brand }).ToListAsync(ct);
        var ids = products.Select(x => x.Id).ToArray();
        var specs = await db.SpecificationItems.AsNoTracking().Where(x => ids.Contains(x.Group.ProductId))
            .Select(x => new { x.Group.ProductId, GroupName = x.Group.Name, x.Name, x.Value }).ToListAsync(ct);
        return products.Select(p =>
        {
            var fields = specs.Where(x => x.ProductId == p.Id).GroupBy(x => x.GroupName + " " + x.Name).ToDictionary(x => x.Key, x => x.First().Value);
            var attributes = LaptopMatchingAttributeParser.Parse(p.Name, p.Brand, System.Text.Json.JsonSerializer.Serialize(fields));
            return new MatchingCandidateProduct(p.Id, p.Name, p.Brand, attributes);
        }).ToArray();
    }
    public async Task<CompareShopAPI.Domain.Admin.ProductMatching?> MatchingForApproval(int id, int productId, CancellationToken ct)
    {
        if (!await db.Products.AnyAsync(x => x.Id == productId && x.IsActive, ct)) throw new ArgumentException("Active product does not exist.");
        return await db.ProductMatchings.SingleOrDefaultAsync(x => x.Id == id && x.Status == "pending" && x.ProductId == null && !x.IsApproved, ct);
    }
    public async Task<IReadOnlyList<CompareShopAPI.Domain.Admin.ProductMatching>> MatchingsForApproval(IReadOnlyList<int> ids, CancellationToken ct) =>
        await db.ProductMatchings.Where(x => ids.Contains(x.Id) && x.ProductId == null && !x.IsApproved && x.Status == "pending").ToListAsync(ct);
    public Task<bool> ProductSlugExists(string slug, CancellationToken ct) => db.Products.AsNoTracking().AnyAsync(x => x.Slug == slug, ct);
    public Task<bool> IsLaptopCategory(int categoryId, CancellationToken ct) => db.Categories.AsNoTracking().AnyAsync(x => x.Id == categoryId && x.Level == 2 &&
        (x.Slug.Contains("laptop") || x.Name.Contains("laptop") || db.Categories.Any(parent => parent.Id == x.ParentCategoryId && (parent.Slug.Contains("laptop") || parent.Name.Contains("laptop")))), ct);
    public async Task SaveMatching(CompareShopAPI.Domain.Admin.ProductMatching matching, CancellationToken ct)
    {
        if (matching.DataSourceId is int sourceId && matching.ExternalSku is string sku && matching.ProductId is int productId)
        {
            var mapping = await db.SourceItemMappings.SingleAsync(x => x.DataSourceId == sourceId && x.ExternalSku == sku, ct);
            mapping.Approve(productId);
        }
        await db.SaveChangesAsync(ct);
    }
    public async Task SaveMatchingDecision(int matchingId, string decision, string? reason, string? note, string actor, DateTime atUtc, CancellationToken ct)
    {
        db.MatchingDecisions.Add(new CompareShopAPI.Domain.Admin.MatchingDecision { MatchingId = matchingId, Decision = decision, Reason = reason, Note = note, ActorSubject = actor, CreatedAtUtc = DateTime.SpecifyKind(atUtc, DateTimeKind.Utc) });
        await db.SaveChangesAsync(ct);
    }

    public async Task<Page<AdminAuditEntry>> AuditLogs(int page, int size, CancellationToken ct)
    {
        var q = db.AdminAuditLogs.AsNoTracking().OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id);
        var total = await q.CountAsync(ct); var rows = await q.Skip(Offset(page, size)).Take(BoundSize(size)).ToListAsync(ct);
        return new(rows.Select(x => new AdminAuditEntry(x.Id, x.ActorSubject, x.Action, x.ResourceType, x.ResourceId, x.CreatedAtUtc, Parse(x.BeforeJson), Parse(x.AfterJson))).ToArray(), page, BoundSize(size), total);
    }
    public async Task<AdminDashboard> Dashboard(CancellationToken ct) => new(await db.Products.CountAsync(ct), await db.ProductOffers.CountAsync(ct), 0, false);
    public async Task<Page<AdminPriceAlert>> PriceAlerts(int page, int size, int? productId, int? userId, CancellationToken ct)
    {
        var q = db.PriceAlerts.AsNoTracking().Where(x => !productId.HasValue || x.ProductId == productId).Where(x => !userId.HasValue || x.UserId == userId).OrderByDescending(x => x.CreatedAtUtc);
        var total = await q.CountAsync(ct); var items = await q.Skip(Offset(page, size)).Take(BoundSize(size)).Select(x => new AdminPriceAlert(x.Id, x.UserId, x.ProductId, x.Product.Slug, x.Product.Name, x.TargetPrice, x.IsActive, x.CreatedAtUtc)).ToListAsync(ct);
        return new(items, page, BoundSize(size), total);
    }
    public async Task<AdminAnalytics> Analytics(CancellationToken ct) => new(
        await db.AffiliateLinks.SumAsync(x => (long?)x.ClickCount, ct) ?? 0,
        await db.AffiliateLinks.SumAsync(x => (long?)x.ConversionCount, ct) ?? 0,
        await db.AffiliateLinks.SumAsync(x => (decimal?)x.Revenue, ct) ?? 0m);

    public async Task<AdminProduct?> SeoProduct(int id, CancellationToken ct)
    {
        var product = await db.Products.AsNoTracking().Include(x => x.Images).SingleOrDefaultAsync(x => x.Id == id, ct);
        return product is null ? null : ToDto(product);
    }
    public async Task<AdminProduct?> SaveSeoProduct(int id, SeoInput input, CancellationToken ct)
    {
        var item = await db.Products.Include(x => x.Images).SingleOrDefaultAsync(x => x.Id == id, ct); if (item is null) return null;
        item.SeoTitle = input.Title?.Trim(); item.SeoDescription = input.Description?.Trim(); await db.SaveChangesAsync(ct); return ToDto(item);
    }

    public async Task<Page<AdminUser>> Users(int page, int size, CancellationToken ct)
    {
        var q = db.Users.AsNoTracking().OrderBy(x => x.Id); var total = await q.CountAsync(ct);
        var users = await q.Skip(Offset(page, size)).Take(BoundSize(size)).Select(x => new { x.Id, x.CreatedAtUtc, x.KeycloakSubject }).ToListAsync(ct);
        var ids = users.Select(x => x.Id).ToArray();
        var roles = await db.AdminUserRoles.AsNoTracking().Where(x => ids.Contains(x.UserId)).Join(db.AdminRoles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name }).ToListAsync(ct);
        return new(users.Select(x => new AdminUser(x.Id, x.CreatedAtUtc, roles.Where(r => r.UserId == x.Id).Select(r => r.Name).Order().ToArray()) { KeycloakSubject = x.KeycloakSubject ?? string.Empty }).ToArray(), page, BoundSize(size), total);
    }
    public async Task<AdminUser?> User(int id, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.Id, x.CreatedAtUtc }).SingleOrDefaultAsync(ct);
        if (user is null) return null;
        var roles = await db.AdminUserRoles.AsNoTracking().Where(x => x.UserId == id).Join(db.AdminRoles, ur => ur.RoleId, role => role.Id, (_, role) => role.Name).Order().ToArrayAsync(ct);
        return new AdminUser(user.Id, user.CreatedAtUtc, roles);
    }
    public async Task<AdminRoleAssignmentSnapshot?> RoleAssignmentSnapshot(int userId, IReadOnlyList<int> roleIds, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
        if (user is null) return null;
        var currentRoleIds = await db.AdminUserRoles.AsNoTracking().Where(x => x.UserId == userId).OrderBy(x => x.RoleId).Select(x => x.RoleId).ToListAsync(ct);
        if (roleIds.Count > 0 && await db.AdminRoles.CountAsync(x => roleIds.Contains(x.Id), ct) != roleIds.Distinct().Count()) throw new ArgumentException("A role does not exist.");
        var currentPermissions = await PermissionKeys(currentRoleIds, ct);
        var requestedPermissions = await PermissionKeys(roleIds, ct);
        return new(user.KeycloakSubject ?? string.Empty, currentRoleIds, currentPermissions, requestedPermissions);
    }

    public async Task<IReadOnlyList<string>?> ReplaceUserRoles(string actor, int userId, IReadOnlyList<int> roleIds, IReadOnlyList<int> expectedCurrentRoleIds, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Id == userId, ct); if (user is null) return null;
        var currentRoles = await db.AdminUserRoles.Where(x => x.UserId == userId).OrderBy(x => x.RoleId).Select(x => x.RoleId).ToListAsync(ct);
        if (!currentRoles.SequenceEqual(expectedCurrentRoleIds)) return null;
        var beforeNames = await db.AdminRoles.AsNoTracking().Where(x => currentRoles.Contains(x.Id)).OrderBy(x => x.Name).Select(x => x.Name).ToListAsync(ct);
        if (roleIds.Count > 0 && await db.AdminRoles.CountAsync(x => roleIds.Contains(x.Id), ct) != roleIds.Distinct().Count()) throw new ArgumentException("A role does not exist.");
        await db.AdminUserRoles.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        db.AdminUserRoles.AddRange(roleIds.Select(roleId => new DomainUserRole { UserId = userId, RoleId = roleId }));
        await db.SaveChangesAsync(ct);
        var afterNames = await db.AdminUserRoles.AsNoTracking().Where(x => x.UserId == userId).Join(db.AdminRoles, ur => ur.RoleId, r => r.Id, (_, r) => r.Name).Order().ToListAsync(ct);
        db.AdminAuditLogs.Add(new DomainAuditLog { ActorSubject = actor, Action = "replace_role_assignments", ResourceType = "user", ResourceId = userId.ToString(), CreatedAtUtc = clock.GetUtcNow().UtcDateTime, BeforeJson = System.Text.Json.JsonSerializer.Serialize(beforeNames), AfterJson = System.Text.Json.JsonSerializer.Serialize(afterNames) });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return afterNames;
    }
    private async Task<HashSet<string>> PermissionKeys(IReadOnlyCollection<int> roles, CancellationToken ct) => (await db.AdminRolePermissions.AsNoTracking().Where(x => roles.Contains(x.RoleId)).Join(db.AdminPermissions, rp => rp.PermissionId, p => p.Id, (_, p) => p.Key).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    public async Task<IReadOnlyList<AdminFeatureFlag>> FeatureFlags(CancellationToken ct) => await db.AdminFeatureFlags.AsNoTracking().OrderBy(x => x.Key).Select(x => new AdminFeatureFlag(x.Id, x.Key, x.Enabled, x.Description)).ToListAsync(ct);
    public async Task<AdminFeatureFlag> SaveFeatureFlag(string key, FeatureFlagInput input, CancellationToken ct)
    {
        var item = await db.AdminFeatureFlags.SingleOrDefaultAsync(x => x.Key == key, ct);
        if (item is null) { item = new DomainFeatureFlag(key, input.Enabled, input.Description); db.AdminFeatureFlags.Add(item); }
        else item.Update(input.Enabled, input.Description);
        await db.SaveChangesAsync(ct); return new(item.Id, item.Key, item.Enabled, item.Description);
    }
    public async Task<IReadOnlyList<AdminSetting>> Settings(CancellationToken ct) => await db.AdminSettings.AsNoTracking().OrderBy(x => x.Key).Select(x => new AdminSetting(x.Key, x.Value)).ToListAsync(ct);
    public async Task<IReadOnlyList<AdminSetting>?> SaveSettings(IReadOnlyDictionary<string, string> settings, CancellationToken ct)
    {
        foreach (var (key, value) in settings)
        {
            var row = await db.AdminSettings.SingleOrDefaultAsync(x => x.Key == key, ct);
            if (row is null) db.AdminSettings.Add(new DomainSetting(key, value)); else row.UpdateValue(value);
        }
        await db.SaveChangesAsync(ct); return await Settings(ct);
    }
    public async Task<T> ExecuteAudited<T>(string actor, string action, string resourceType, string? resourceId, Func<CancellationToken, Task<(T? Result, object? Before, object? After)>> operation, CancellationToken ct, IsolationLevel isolationLevel)
    {
        await using var tx = await db.Database.BeginTransactionAsync(isolationLevel, ct);
        var (result, before, after) = await operation(ct);
        if (result is null) throw new KeyNotFoundException("Resource not found.");
        var resolvedId = resourceId ?? result?.GetType().GetProperty("Id")?.GetValue(result)?.ToString();
        db.AdminAuditLogs.Add(new DomainAuditLog { ActorSubject = actor, Action = action, ResourceType = resourceType, ResourceId = resolvedId, CreatedAtUtc = clock.GetUtcNow().UtcDateTime, BeforeJson = Redact(before), AfterJson = Redact(after) });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return result;
    }

    private static string? Redact(object? value)
    {
        if (value is null) return null;
        var node = JsonSerializer.SerializeToNode(value); RedactNode(node);
        return node?.ToJsonString();
    }
    private static void RedactNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj.ToArray())
            {
                if (Regex.IsMatch(key, "token|secret|password|credential|authorization|api.?key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) obj[key] = "[REDACTED]";
                else RedactNode(value);
            }
        }
        else if (node is JsonArray array) foreach (var value in array) RedactNode(value);
        else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text is not null)
        {
            var safe = Regex.Replace(text, "(?i)([?&](?:access_token|refresh_token|token|secret|api[_-]?key|password|signature)=)[^&#]*", "$1[REDACTED]");
            safe = Regex.Replace(safe, "(?i)Bearer\\s+[A-Za-z0-9._~-]+", "Bearer [REDACTED]");
            if (safe != text) scalar.ReplaceWith(JsonValue.Create(safe));
        }
    }
    private static System.Text.Json.JsonElement? Parse(string? value) { if (string.IsNullOrWhiteSpace(value)) return null; using var doc = JsonDocument.Parse(value); return doc.RootElement.Clone(); }
    private static AdminProduct ToDto(Product x) => new(x.Id, x.Slug, x.Name, x.Brand, x.Description, x.SeoTitle, x.SeoDescription, x.CategoryId, x.IsActive, x.ImageUrl)
    {
        NeedsStandardImage = x.Images.OrderBy(image => image.SortOrder).FirstOrDefault() is not
            { FileId: not null, Card600FileId: not null, Detail1000FileId: not null }
    };
    private static bool IsFilesImageUrl(string? imageUrl) =>
        imageUrl is not null && imageUrl.StartsWith("/files/", StringComparison.Ordinal) &&
        Guid.TryParseExact(imageUrl["/files/".Length..], "D", out _);
    private static async Task<Page<AdminProduct>> ProductsPage(IQueryable<Product> query, int page, int size, CancellationToken ct)
    {
        var actualPage = Math.Max(1, page);
        var actualSize = BoundSize(size);
        var total = await query.CountAsync(ct);
        var products = await query.Include(x => x.Images).Skip(Offset(actualPage, actualSize)).Take(actualSize).ToListAsync(ct);
        return new(products.Select(ToDto).ToList(), actualPage, actualSize, total);
    }
    private static readonly System.Linq.Expressions.Expression<Func<CompareShopAPI.Domain.Admin.ProductMatching, AdminMatching>> MatchingDto = x => new AdminMatching(x.Id, x.Name, x.Brand, x.ProductId, x.CreatedAtUtc, x.IsApproved, x.ExternalSku, x.DataSourceId) { Status = x.Status };
    private static int BoundSize(int size) => Math.Clamp(size, 1, 100);
    private static int Offset(int page, int size) => (int)Math.Min(int.MaxValue, ((long)Math.Max(1, page) - 1) * BoundSize(size));
    private static async Task<Page<T>> PageOf<T>(IQueryable<T> query, int page, int size, CancellationToken ct)
    { var actualPage = Math.Max(1, page); var actualSize = BoundSize(size); var total = await query.CountAsync(ct); var items = await query.Skip(Offset(actualPage, actualSize)).Take(actualSize).ToListAsync(ct); return new(items, actualPage, actualSize, total); }
}
