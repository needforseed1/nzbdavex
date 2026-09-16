using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260909000000_Add-Unlinked-Cleanup-Snapshots")]
public sealed class AddUnlinkedCleanupSnapshots : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "UnlinkedCleanupRuns" (
            "Id" TEXT NOT NULL CONSTRAINT "PK_UnlinkedCleanupRuns" PRIMARY KEY,
            "CreatedAt" INTEGER NOT NULL,
            "ConsumedAt" INTEGER NULL,
            "CompletedAt" INTEGER NULL,
            "Status" TEXT NOT NULL,
            "RawLinkCount" INTEGER NOT NULL,
            "UniqueLinkedFileCount" INTEGER NOT NULL,
            "CandidateCount" INTEGER NOT NULL,
            "DeletedCount" INTEGER NOT NULL,
            "SkippedCount" INTEGER NOT NULL,
            "Message" TEXT NULL
        );
        CREATE INDEX "IX_UnlinkedCleanupRuns_CreatedAt" ON "UnlinkedCleanupRuns" ("CreatedAt");

        CREATE TABLE "UnlinkedCleanupCandidates" (
            "RunId" TEXT NOT NULL,
            "DavItemId" TEXT NOT NULL,
            "Path" TEXT NOT NULL,
            "CapturedType" INTEGER NOT NULL,
            "CapturedSubType" INTEGER NOT NULL,
            "CapturedCreatedAt" TEXT NOT NULL,
            "Outcome" TEXT NOT NULL,
            "Reason" TEXT NULL,
            "ProcessedAt" INTEGER NULL,
            CONSTRAINT "PK_UnlinkedCleanupCandidates" PRIMARY KEY ("RunId", "DavItemId"),
            CONSTRAINT "FK_UnlinkedCleanupCandidates_UnlinkedCleanupRuns_RunId"
                FOREIGN KEY ("RunId") REFERENCES "UnlinkedCleanupRuns" ("Id") ON DELETE CASCADE
        );
        CREATE INDEX "IX_UnlinkedCleanupCandidates_RunId_Outcome"
            ON "UnlinkedCleanupCandidates" ("RunId", "Outcome");
        """);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("UnlinkedCleanupCandidates");
        migrationBuilder.DropTable("UnlinkedCleanupRuns");
    }
}
