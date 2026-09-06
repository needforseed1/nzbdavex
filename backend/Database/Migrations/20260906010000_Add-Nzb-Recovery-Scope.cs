using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260906010000_Add-Nzb-Recovery-Scope")]
public sealed class AddNzbRecoveryScope : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "HealthRecoveries" ADD "SourceNzbId" TEXT NULL;
        ALTER TABLE "HealthRecoveries" ADD "Scope" TEXT NOT NULL DEFAULT 'Legacy';
        CREATE UNIQUE INDEX "IX_HealthRecoveries_SourceNzbId" ON "HealthRecoveries" ("SourceNzbId") WHERE "SourceNzbId" IS NOT NULL;
        UPDATE "HealthRecoveries" SET "State" = 'Partial',
            "Message" = 'An earlier file replacement was imported. Replacement of the original NZB has not been confirmed; start a scope-matched recovery.',
            "Revision" = "Revision" + 1
        WHERE "State" = 'Imported';
        """);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("IX_HealthRecoveries_SourceNzbId", "HealthRecoveries");
        migrationBuilder.DropColumn("SourceNzbId", "HealthRecoveries");
        migrationBuilder.DropColumn("Scope", "HealthRecoveries");
    }
}
