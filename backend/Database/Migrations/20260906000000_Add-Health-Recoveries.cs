using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260906000000_Add-Health-Recoveries")]
public sealed class AddHealthRecoveries : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "HealthRecoveries" (
            "DavItemId" TEXT NOT NULL CONSTRAINT "PK_HealthRecoveries" PRIMARY KEY,
            "ResultId" TEXT NOT NULL, "RunId" TEXT NOT NULL, "Revision" INTEGER NOT NULL,
            "RequestedAt" INTEGER NOT NULL, "SubmittedAt" INTEGER NOT NULL,
            "State" TEXT NOT NULL, "Message" TEXT NOT NULL,
            "ArrHost" TEXT NULL, "ArrKind" TEXT NULL, "TargetJson" TEXT NULL,
            "ReleaseTitle" TEXT NULL, "ReleaseGuid" TEXT NULL, "IndexerId" INTEGER NOT NULL,
            "HistoryBaseline" INTEGER NOT NULL, "DownloadId" TEXT NULL, "VerifiedDownloadId" TEXT NULL,
            "ExcludedTitlesJson" TEXT NOT NULL
        );
        CREATE INDEX "IX_HealthRecoveries_State_RequestedAt" ON "HealthRecoveries" ("State", "RequestedAt");
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("HealthRecoveries");
}
