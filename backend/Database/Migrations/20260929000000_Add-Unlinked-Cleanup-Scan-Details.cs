using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260929000000_Add-Unlinked-Cleanup-Scan-Details")]
public sealed class AddUnlinkedCleanupScanDetails : Migration
{
    // Earlier runs keep NULL: links per folder and unrecognized links were not recorded.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "UnlinkedCleanupRuns" ADD COLUMN "ScanDetailsJson" TEXT NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "ScanDetailsJson", table: "UnlinkedCleanupRuns");
}
