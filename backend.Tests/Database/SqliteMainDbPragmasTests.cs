using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Interceptors;

namespace NzbWebDAV.Tests.Database;

public class SqliteMainDbPragmasTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncAndAsyncConnectionsReceiveTheSameDatabaseSettings(bool openAsync)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var options = new DbContextOptionsBuilder().UseSqlite(connection)
            .AddInterceptors(new SqliteMainDbPragmas()).Options;
        await using var db = new DbContext(options);
        if (openAsync) await db.Database.OpenConnectionAsync();
        else db.Database.OpenConnection();

        foreach (var (setting, expected) in new[] { ("foreign_keys", 1L), ("synchronous", 1L), ("busy_timeout", 5000L), ("temp_store", 2L) })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA " + setting;
            Assert.Equal(expected, await command.ExecuteScalarAsync());
        }
    }
}
