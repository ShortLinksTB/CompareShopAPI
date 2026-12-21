using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using CompareShopAPI.Infrastructure.Persistence;

namespace CompareShopAPI.Infrastructure.Persistence.Migrations;

[DbContext(typeof(CompareShopDbContext))]
[Migration("20261220170000_AddComplaintAcknowledgement")]
public sealed class AddComplaintAcknowledgement : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>("AcknowledgedAtUtc", "ComplaintSubmissions", type: "datetime2", nullable: true);
        migrationBuilder.AddColumn<string>("AcknowledgedBySubject", "ComplaintSubmissions", type: "nvarchar(200)", maxLength: 200, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("AcknowledgedAtUtc", "ComplaintSubmissions");
        migrationBuilder.DropColumn("AcknowledgedBySubject", "ComplaintSubmissions");
    }
}
