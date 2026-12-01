using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CompareShopAPI.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddComplaintSubmissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF NOT EXISTS (SELECT 1 FROM [__EFMigrationsHistory] WHERE [MigrationId] = N'20261018080000_AddAdminManagement')
                    THROW 51000, 'Complaint migration requires AddAdminManagement to be applied.', 1;
                IF OBJECT_ID(N'dbo.AdminPermissions', N'U') IS NULL OR OBJECT_ID(N'dbo.AdminRolePermissions', N'U') IS NULL OR OBJECT_ID(N'dbo.AdminRoles', N'U') IS NULL
                    THROW 51001, 'Complaint migration prerequisite admin schema is incomplete.', 1;
                IF NOT EXISTS (SELECT 1 FROM dbo.AdminRoles WHERE [Name] = N'Super Admin')
                    THROW 51002, 'Complaint migration requires the Super Admin role.', 1;
                IF OBJECT_ID(N'dbo.ComplaintSubmissions', N'U') IS NOT NULL
                    THROW 51003, 'ComplaintSubmissions already exists without this migration being recorded; reconcile schema before retrying.', 1;
                """);
            migrationBuilder.CreateTable(
                name: "ComplaintSubmissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    FullName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Email = table.Column<string>(type: "nvarchar(254)", maxLength: 254, nullable: false),
                    RelatedUrl = table.Column<string>(type: "nvarchar(2048)", maxLength: 2048, nullable: true),
                    Content = table.Column<string>(type: "nvarchar(max)", maxLength: 10000, nullable: false),
                    ConsentPolicyVersion = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ClientIpDigest = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplaintSubmissions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ComplaintSubmissions_Status_CreatedAtUtc_Id",
                table: "ComplaintSubmissions",
                columns: new[] { "Status", "CreatedAtUtc", "Id" });
            migrationBuilder.Sql("IF NOT EXISTS (SELECT 1 FROM dbo.AdminPermissions WHERE [Key] = N'complaints.manage') INSERT dbo.AdminPermissions([Key]) VALUES (N'complaints.manage'); INSERT dbo.AdminRolePermissions([RoleId],[PermissionId]) SELECT r.Id,p.Id FROM dbo.AdminRoles r CROSS JOIN dbo.AdminPermissions p WHERE r.Name=N'Super Admin' AND p.[Key]=N'complaints.manage' AND NOT EXISTS (SELECT 1 FROM dbo.AdminRolePermissions rp WHERE rp.RoleId=r.Id AND rp.PermissionId=p.Id);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE rp FROM dbo.AdminRolePermissions rp JOIN dbo.AdminPermissions p ON p.Id=rp.PermissionId WHERE p.[Key]=N'complaints.manage'; DELETE dbo.AdminPermissions WHERE [Key]=N'complaints.manage';");
            migrationBuilder.DropTable(
                name: "ComplaintSubmissions");
        }
    }
}
