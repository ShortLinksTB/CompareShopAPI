using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using CompareShopAPI.Infrastructure.Persistence;

namespace CompareShopAPI.Infrastructure.Persistence.Migrations;

[DbContext(typeof(CompareShopDbContext))]
[Migration("20261203090000_AddAffiliateReports")]
public sealed class AddAffiliateReports : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            IF OBJECT_ID(N'dbo.AffiliatePlatforms', N'U') IS NULL
               OR COL_LENGTH(N'dbo.AffiliatePlatforms', N'Id') IS NULL
               OR COL_LENGTH(N'dbo.AffiliatePlatforms', N'LastSyncedAtUtc') IS NULL
               OR OBJECT_ID(N'dbo.AffiliateNetworkLinks', N'U') IS NULL
               OR COL_LENGTH(N'dbo.AffiliateNetworkLinks', N'NetworkId') IS NULL
               OR COL_LENGTH(N'dbo.AffiliateNetworkLinks', N'CreatedAtUtc') IS NULL
               OR COL_LENGTH(N'dbo.AffiliateNetworkLinks', N'Status') IS NULL
               OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.AffiliatePlatforms') AND name = N'PK_AffiliatePlatforms')
               OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.AffiliateNetworkLinks') AND name = N'IX_AffiliateNetworkLinks_NetworkId_CreatedAtUtc')
                THROW 51020, 'Affiliate report migration requires the completed affiliate network schema.', 1;
            IF OBJECT_ID(N'dbo.AffiliateReportDaily', N'U') IS NOT NULL OR OBJECT_ID(N'dbo.AffiliateReportSyncJobs', N'U') IS NOT NULL
                THROW 51021, 'Affiliate report objects already exist; inspect schema before migration.', 1;
            """);

        migrationBuilder.CreateTable(
            name: "AffiliateReportDaily", schema: "dbo",
            columns: table => new
            {
                NetworkId = table.Column<int>(type: "int", nullable: false),
                Date = table.Column<DateOnly>(type: "date", nullable: false),
                Orders = table.Column<int>(type: "int", nullable: false),
                RevenuePending = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                RevenueApproved = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                RevenueRejected = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                Clicks = table.Column<int>(type: "int", nullable: true),
                SyncedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AffiliateReportDaily", x => new { x.NetworkId, x.Date });
                table.ForeignKey(name: "FK_AffiliateReportDaily_AffiliatePlatforms_NetworkId", column: x => x.NetworkId,
                    principalTable: "AffiliatePlatforms", principalColumn: "Id", principalSchema: "dbo", onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "AffiliateReportSyncJobs", schema: "dbo",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                NetworkId = table.Column<int>(type: "int", nullable: false),
                Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                StartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                ErrorCode = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AffiliateReportSyncJobs", x => x.Id);
                table.ForeignKey(name: "FK_AffiliateReportSyncJobs_AffiliatePlatforms_NetworkId", column: x => x.NetworkId,
                    principalTable: "AffiliatePlatforms", principalColumn: "Id", principalSchema: "dbo", onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex("IX_AffiliateReportSyncJobs_Status_RequestedAtUtc", "AffiliateReportSyncJobs", new[] { "Status", "RequestedAtUtc" }, schema: "dbo");
        migrationBuilder.CreateIndex("IX_AffiliateReportSyncJobs_NetworkId_Active", "AffiliateReportSyncJobs", "NetworkId", schema: "dbo", unique: true,
            filter: "[Status] IN ('queued', 'running')");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("AffiliateReportDaily", "dbo");
        migrationBuilder.DropTable("AffiliateReportSyncJobs", "dbo");
    }
}
