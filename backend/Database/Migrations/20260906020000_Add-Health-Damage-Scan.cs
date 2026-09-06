using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NzbWebDAV.Database.Migrations;

[DbContext(typeof(DavDatabaseContext))]
[Migration("20260906020000_Add-Health-Damage-Scan")]
public sealed class AddHealthDamageScan : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE "HealthCheckJobs" ADD "MissingArticleIdsJson" TEXT NOT NULL DEFAULT '[]';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("MissingArticleIdsJson", "HealthCheckJobs");
}
