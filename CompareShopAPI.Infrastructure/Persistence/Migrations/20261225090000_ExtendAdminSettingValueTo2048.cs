using CompareShopAPI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CompareShopAPI.Infrastructure.Persistence.Migrations;

[DbContext(typeof(CompareShopDbContext))]
[Migration("20261225090000_ExtendAdminSettingValueTo2048")]
public sealed class ExtendAdminSettingValueTo2048 : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>("Value", "AdminSettings", type: "nvarchar(2048)", maxLength: 2048, nullable: false,
            oldClrType: typeof(string), oldType: "nvarchar(500)", oldMaxLength: 500);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>("Value", "AdminSettings", type: "nvarchar(500)", maxLength: 500, nullable: false,
            oldClrType: typeof(string), oldType: "nvarchar(2048)", oldMaxLength: 2048);
    }
}
