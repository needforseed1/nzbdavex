using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NzbWebDAV.Database;

#nullable disable

namespace NzbWebDAV.Database.MetricsMigrations;

[DbContext(typeof(MetricsDbContext))]
[Migration("20260923000000_Add-Provider-Missing")]
public partial class AddProviderMissing : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "Missing",
            table: "ProviderMinutes",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);
        migrationBuilder.AddColumn<long>(
            name: "Missing",
            table: "ProviderHourly",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        // Raw fetches are kept for 24 hours, so only recent rollups can be
        // split. Older misses stay counted as errors until they age out.
        migrationBuilder.Sql(
            """
            UPDATE ProviderMinutes SET Missing = m.Missing
            FROM (
                SELECT Provider, At - At % 60000 AS Minute, COUNT(*) AS Missing
                FROM SegmentFetches
                WHERE Status = 1
                GROUP BY Provider, At - At % 60000
            ) AS m
            WHERE ProviderMinutes.Provider = m.Provider AND ProviderMinutes.Minute = m.Minute;
            """);
        migrationBuilder.Sql(
            """
            UPDATE ProviderHourly SET Missing = m.Missing
            FROM (
                SELECT Provider, Minute - Minute % 3600000 AS Hour, SUM(Missing) AS Missing
                FROM ProviderMinutes
                WHERE Missing > 0
                GROUP BY Provider, Minute - Minute % 3600000
            ) AS m
            WHERE ProviderHourly.Provider = m.Provider AND ProviderHourly.Hour = m.Hour;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "Missing", table: "ProviderMinutes");
        migrationBuilder.DropColumn(name: "Missing", table: "ProviderHourly");
    }
}
