using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260907020000_Add-Recovery-Verification-Receipts")]
public sealed class AddRecoveryVerificationReceipts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "HealthRecoveryDownloadVerifications" (
            "DownloadId" TEXT NOT NULL CONSTRAINT "PK_HealthRecoveryDownloadVerifications" PRIMARY KEY,
            "VerifiedAt" INTEGER NOT NULL
        );
        INSERT OR IGNORE INTO "HealthRecoveryDownloadVerifications" ("DownloadId", "VerifiedAt")
        SELECT lower("VerifiedDownloadId"), "SubmittedAt" FROM "HealthRecoveries"
        WHERE "VerifiedDownloadId" IS NOT NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("HealthRecoveryDownloadVerifications");
}
