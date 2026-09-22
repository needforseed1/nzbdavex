using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260920000000_Add-Health-Recovery-Dismissals")]
public sealed class AddHealthRecoveryDismissals : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "HealthRecoveryDismissals" (
            "DavItemId" TEXT NOT NULL CONSTRAINT "PK_HealthRecoveryDismissals" PRIMARY KEY,
            "SourceNzbId" TEXT NULL,
            "Scope" TEXT NOT NULL,
            "DismissedAt" INTEGER NOT NULL
        );
        CREATE INDEX "IX_HealthRecoveryDismissals_SourceNzbId" ON "HealthRecoveryDismissals" ("SourceNzbId")
        WHERE "SourceNzbId" IS NOT NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("HealthRecoveryDismissals");
}
