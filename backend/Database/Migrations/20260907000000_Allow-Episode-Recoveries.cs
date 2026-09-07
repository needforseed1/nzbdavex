using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260907000000_Allow-Episode-Recoveries")]
public sealed class AllowEpisodeRecoveries : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX "IX_HealthRecoveries_SourceNzbId";
        CREATE INDEX "IX_HealthRecoveries_SourceNzbId" ON "HealthRecoveries" ("SourceNzbId") WHERE "SourceNzbId" IS NOT NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX "IX_HealthRecoveries_SourceNzbId";
        CREATE UNIQUE INDEX "IX_HealthRecoveries_SourceNzbId" ON "HealthRecoveries" ("SourceNzbId") WHERE "SourceNzbId" IS NOT NULL;
        """);
}
