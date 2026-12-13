using LabEfCore.Api.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LabEfCore.Tests;

// A seeded in-memory SQLite database per test, with no HTTP host and no endpoint code.
// The connection stays open for the life of the object: closing it drops the in-memory database.
// Each DbContext gets its own QueryCounter, so a count covers only what that test ran.
public sealed class SalesDatabase : IAsyncDisposable
{
    private readonly SqliteConnection _connection;

    private SalesDatabase(SqliteConnection connection)
    {
        _connection = connection;
    }

    public static async Task<SalesDatabase> CreateAsync()
    {
        SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        SalesDatabase database = new(connection);

        await using SalesDbContext db = database.CreateContext(new QueryCounter());
        await SalesSeed.ApplyAsync(db);
        return database;
    }

    public SalesDbContext CreateContext(QueryCounter counter)
    {
        DbContextOptions<SalesDbContext> options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(counter)
            .Options;
        return new SalesDbContext(options);
    }

    public ValueTask DisposeAsync()
    {
        return _connection.DisposeAsync();
    }
}
