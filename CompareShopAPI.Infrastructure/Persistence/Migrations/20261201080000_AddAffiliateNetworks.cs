using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using CompareShopAPI.Infrastructure.Persistence;

#nullable disable
namespace CompareShopAPI.Infrastructure.Persistence.Migrations;

[DbContext(typeof(CompareShopDbContext))]
[Migration("20261201080000_AddAffiliateNetworks")]
public sealed class AddAffiliateNetworks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.AffiliatePlatforms', N'U') IS NULL
    THROW 51001, 'Affiliate Networks migration requires dbo.AffiliatePlatforms; no tables were created.', 1;
IF COL_LENGTH(N'dbo.AffiliatePlatforms', N'Name') IS NULL OR COL_LENGTH(N'dbo.AffiliatePlatforms', N'Id') IS NULL
    THROW 51002, 'Affiliate Networks migration requires AffiliatePlatforms.Id and Name.', 1;
IF COL_LENGTH(N'dbo.AffiliatePlatforms', N'Code') IS NOT NULL
    THROW 51003, 'AffiliatePlatforms.Code already exists; inspect schema and use a forward migration.', 1;
ALTER TABLE dbo.AffiliatePlatforms ADD Code nvarchar(100) NULL;
ALTER TABLE dbo.AffiliatePlatforms ADD AdapterKey nvarchar(100) NULL;
ALTER TABLE dbo.AffiliatePlatforms ADD IsEnabled bit NOT NULL CONSTRAINT DF_AffiliatePlatforms_IsEnabled DEFAULT (1);
ALTER TABLE dbo.AffiliatePlatforms ADD CredentialKey nvarchar(200) NULL;
ALTER TABLE dbo.AffiliatePlatforms ADD LastSyncedAtUtc datetime2 NULL;
");
        migrationBuilder.Sql(@"
DECLARE @id int, @name nvarchar(200), @slug nvarchar(300), @base nvarchar(300), @count int;
DECLARE platform_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT Id, Name FROM dbo.AffiliatePlatforms ORDER BY Id;
OPEN platform_cursor;
FETCH NEXT FROM platform_cursor INTO @id, @name;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @base = LOWER(LTRIM(RTRIM(ISNULL(@name, N''))));
    SET @base = REPLACE(@base, N' ', N'-');
    SET @base = REPLACE(@base, N'_', N'-');
    SET @base = REPLACE(@base, N'.', N'-');
    SET @base = REPLACE(@base, N'/', N'-');
    SET @base = REPLACE(@base, N'\\', N'-');
    SET @base = REPLACE(@base, N':', N'-');
    SET @base = REPLACE(@base, N'&', N'-');
    SET @base = REPLACE(@base, N'+', N'-');
    SET @base = REPLACE(@base, N'(', N'-');
    SET @base = REPLACE(@base, N')', N'-');
    SET @base = REPLACE(@base, N'''', N'-');
    SET @base = REPLACE(@base, NCHAR(34), N'-');
    WHILE CHARINDEX(N'--', @base) > 0 SET @base = REPLACE(@base, N'--', N'-');
    WHILE LEN(@base) > 0 AND LEFT(@base, 1) = N'-' SET @base = SUBSTRING(@base, 2, 300);
    WHILE LEN(@base) > 0 AND RIGHT(@base, 1) = N'-' SET @base = LEFT(@base, LEN(@base) - 1);
    WHILE PATINDEX(N'%[^a-z0-9-]%', @base COLLATE Latin1_General_100_BIN2) > 0
        SET @base = STUFF(@base, PATINDEX(N'%[^a-z0-9-]%', @base COLLATE Latin1_General_100_BIN2), 1, N'-');
    WHILE CHARINDEX(N'--', @base) > 0 SET @base = REPLACE(@base, N'--', N'-');
    IF LEN(@base) = 0 SET @base = CONCAT(N'network-', @id);
    UPDATE dbo.AffiliatePlatforms SET Code = LEFT(@base, 100) WHERE Id = @id;
    FETCH NEXT FROM platform_cursor INTO @id, @name;
END;
CLOSE platform_cursor;
DEALLOCATE platform_cursor;
;WITH Collisions AS
(
    SELECT Code COLLATE Latin1_General_100_CI_AS AS Code FROM dbo.AffiliatePlatforms GROUP BY Code COLLATE Latin1_General_100_CI_AS HAVING COUNT(*) > 1
)
UPDATE p SET Code = CONCAT(LEFT(p.Code, 89), N'-', p.Id)
FROM dbo.AffiliatePlatforms p JOIN Collisions c ON p.Code COLLATE Latin1_General_100_CI_AS = c.Code COLLATE Latin1_General_100_CI_AS;
;WITH RemainingCollisions AS
(
    SELECT Code COLLATE Latin1_General_100_CI_AS AS Code FROM dbo.AffiliatePlatforms
    GROUP BY Code COLLATE Latin1_General_100_CI_AS HAVING COUNT(*) > 1
)
UPDATE p SET Code = CONCAT(N'network-', p.Id)
FROM dbo.AffiliatePlatforms p JOIN RemainingCollisions c ON p.Code COLLATE Latin1_General_100_CI_AS = c.Code COLLATE Latin1_General_100_CI_AS;
IF EXISTS (SELECT 1 FROM dbo.AffiliatePlatforms WHERE Code IS NULL OR Code = N'')
    THROW 51004, 'Affiliate platform Code backfill validation failed; no unique index was created.', 1;
IF EXISTS (SELECT Code COLLATE Latin1_General_100_CI_AS AS Code FROM dbo.AffiliatePlatforms GROUP BY Code COLLATE Latin1_General_100_CI_AS HAVING COUNT(*) > 1)
    THROW 51005, 'Affiliate platform Code collision remains; no unique index was created.', 1;
ALTER TABLE dbo.AffiliatePlatforms ALTER COLUMN Code nvarchar(100) NOT NULL;
CREATE UNIQUE INDEX IX_AffiliatePlatforms_Code ON dbo.AffiliatePlatforms(Code);

IF OBJECT_ID(N'dbo.AffiliateNetworkLinks', N'U') IS NOT NULL
    THROW 51006, 'AffiliateNetworkLinks already exists; inspect schema before migration.', 1;
CREATE TABLE dbo.AffiliateNetworkLinks (
    Id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AffiliateNetworkLinks PRIMARY KEY,
    NetworkId int NOT NULL, CampaignExternalId nvarchar(200) NOT NULL, CampaignName nvarchar(500) NULL,
    OriginalUrl nvarchar(2048) NOT NULL, AffiliateUrl nvarchar(2048) NULL, ShortUrl nvarchar(2048) NULL,
    UtmSource nvarchar(max) NULL, UtmMedium nvarchar(max) NULL, UtmCampaign nvarchar(max) NULL, UtmContent nvarchar(max) NULL,
    Sub1 nvarchar(max) NULL, Sub2 nvarchar(max) NULL, Sub3 nvarchar(max) NULL, Sub4 nvarchar(max) NULL, PostCode nvarchar(max) NULL,
    Status nvarchar(20) NOT NULL, ErrorCode nvarchar(100) NULL, CreatedBy nvarchar(200) NOT NULL, CreatedAtUtc datetime2 NOT NULL,
    CONSTRAINT FK_AffiliateNetworkLinks_AffiliatePlatforms_NetworkId FOREIGN KEY (NetworkId) REFERENCES dbo.AffiliatePlatforms(Id));
CREATE INDEX IX_AffiliateNetworkLinks_NetworkId_CreatedAtUtc ON dbo.AffiliateNetworkLinks(NetworkId, CreatedAtUtc);
CREATE INDEX IX_AffiliateNetworkLinks_NetworkId_CampaignExternalId_CreatedAtUtc ON dbo.AffiliateNetworkLinks(NetworkId, CampaignExternalId, CreatedAtUtc);
UPDATE dbo.AffiliatePlatforms SET AdapterKey = N'accesstrade', CredentialKey = N'AffiliateNetworks:AccessTrade:AccessKey' WHERE Code = N'accesstrade';
IF NOT EXISTS (SELECT 1 FROM dbo.AffiliatePlatforms WHERE Code = N'accesstrade')
   AND NOT EXISTS (SELECT 1 FROM dbo.AffiliatePlatforms WHERE NormalizedName = N'ACCESSTRADE')
    INSERT dbo.AffiliatePlatforms(Name, NormalizedName, HomeUrl, Notes, CreatedAtUtc, UpdatedAtUtc, Code, AdapterKey, IsEnabled, CredentialKey)
    VALUES (N'AccessTrade', N'ACCESSTRADE', N'https://accesstrade.vn', NULL, SYSUTCDATETIME(), SYSUTCDATETIME(),
        N'accesstrade', N'accesstrade', 1, N'AffiliateNetworks:AccessTrade:AccessKey');
IF OBJECT_ID(N'dbo.AdminPermissions', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.AdminPermissions WHERE [Key] = N'affiliate_networks.manage')
        INSERT dbo.AdminPermissions([Key]) VALUES (N'affiliate_networks.manage');
    IF OBJECT_ID(N'dbo.AdminRolePermissions', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.AdminRoles', N'U') IS NOT NULL
        INSERT dbo.AdminRolePermissions(RoleId, PermissionId)
        SELECT r.Id, p.Id FROM dbo.AdminRoles r CROSS JOIN dbo.AdminPermissions p
        WHERE r.Name = N'Super Admin' AND p.[Key] = N'affiliate_networks.manage'
          AND NOT EXISTS (SELECT 1 FROM dbo.AdminRolePermissions rp WHERE rp.RoleId = r.Id AND rp.PermissionId = p.Id);
END;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(@"
IF OBJECT_ID(N'dbo.AdminRolePermissions', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.AdminPermissions', N'U') IS NOT NULL
    DELETE rp FROM dbo.AdminRolePermissions rp JOIN dbo.AdminPermissions p ON p.Id = rp.PermissionId WHERE p.[Key] = N'affiliate_networks.manage';
IF OBJECT_ID(N'dbo.AdminPermissions', N'U') IS NOT NULL DELETE dbo.AdminPermissions WHERE [Key] = N'affiliate_networks.manage';
IF OBJECT_ID(N'dbo.AffiliateNetworkLinks', N'U') IS NOT NULL DROP TABLE dbo.AffiliateNetworkLinks;
IF OBJECT_ID(N'dbo.AffiliatePlatforms', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.AffiliatePlatforms', N'Code') IS NOT NULL
BEGIN
    DROP INDEX IX_AffiliatePlatforms_Code ON dbo.AffiliatePlatforms;
    ALTER TABLE dbo.AffiliatePlatforms DROP CONSTRAINT DF_AffiliatePlatforms_IsEnabled;
    ALTER TABLE dbo.AffiliatePlatforms DROP COLUMN Code, AdapterKey, IsEnabled, CredentialKey, LastSyncedAtUtc;
END;");
    }
}
