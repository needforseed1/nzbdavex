using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260905010000_Index-Latest-Health-Results")]
public sealed class IndexLatestHealthResults : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.CreateIndex("IX_HealthCheckResults_DavItemId_CreatedAt", "HealthCheckResults", ["DavItemId", "CreatedAt"]);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropIndex("IX_HealthCheckResults_DavItemId_CreatedAt", "HealthCheckResults");
}
