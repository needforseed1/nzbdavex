using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260924000000_Add-Unlinked-Cleanup-Mounted-Count")]
public sealed class AddUnlinkedCleanupMountedCount : Migration
{
    // Earlier runs keep 0: their share of unlinked files is unknown, so they need no extra confirmation.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "UnlinkedCleanupRuns" ADD COLUMN "MountedFileCount" INTEGER NOT NULL DEFAULT 0;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "MountedFileCount", table: "UnlinkedCleanupRuns");
}
