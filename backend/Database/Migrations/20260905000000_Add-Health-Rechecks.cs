using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260905000000_Add-Health-Rechecks")]
public sealed class AddHealthRechecks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "HealthCheckJobs" (
            "DavItemId" TEXT NOT NULL CONSTRAINT "PK_HealthCheckJobs" PRIMARY KEY,
            "RunId" TEXT NOT NULL, "Revision" INTEGER NOT NULL,
            "Path" TEXT NOT NULL, "RequestedAt" INTEGER NOT NULL,
            "Manual" INTEGER NOT NULL, "OverrideWindow" INTEGER NOT NULL,
            "State" TEXT NOT NULL, "CheckedSegments" INTEGER NOT NULL,
            "TotalSegments" INTEGER NOT NULL, "Fingerprint" TEXT NOT NULL,
            "Result" INTEGER NULL, "Message" TEXT NULL
        );
        CREATE INDEX "IX_HealthCheckJobs_State_RequestedAt" ON "HealthCheckJobs" ("State", "RequestedAt");
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable("HealthCheckJobs");
}
