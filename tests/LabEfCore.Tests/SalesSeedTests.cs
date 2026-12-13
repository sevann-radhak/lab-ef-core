using LabEfCore.Api.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace LabEfCore.Tests;

// SalesSeed can delete a database file, so these tests pin down when it does and when it must not.
// Each test uses its own temporary file.
public sealed class SalesSeedTests : IDisposable
{
    // The schema EnsureCreated produced before Order.Version existed.
    private const string SchemaBeforeVersion =
        """
        CREATE TABLE "Customers" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_Customers" PRIMARY KEY AUTOINCREMENT,
            "Name" TEXT NOT NULL);
        CREATE TABLE "Orders" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_Orders" PRIMARY KEY AUTOINCREMENT,
            "CustomerId" INTEGER NOT NULL,
            "Number" TEXT NOT NULL,
            "Note" TEXT NULL,
            CONSTRAINT "FK_Orders_Customers_CustomerId" FOREIGN KEY ("CustomerId") REFERENCES "Customers" ("Id") ON DELETE CASCADE);
        CREATE TABLE "OrderLines" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_OrderLines" PRIMARY KEY AUTOINCREMENT,
            "OrderId" INTEGER NOT NULL,
            "Sku" TEXT NOT NULL,
            "Quantity" INTEGER NOT NULL,
            CONSTRAINT "FK_OrderLines_Orders_OrderId" FOREIGN KEY ("OrderId") REFERENCES "Orders" ("Id") ON DELETE CASCADE);
        INSERT INTO "Customers" ("Name") VALUES ('Old Customer');
        INSERT INTO "Orders" ("CustomerId", "Number", "Note") VALUES (1, 'OLD-1', 'old note');
        """;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lab-ef-core-seed-{Guid.NewGuid():N}.db");

    // No pooling: closing a connection releases the file, so Dispose can delete it.
    private string ConnectionString => $"Data Source={_path};Pooling=False";

    [Fact]
    public async Task Lab_database_without_version_is_recreated_with_the_seed()
    {
        await ExecuteAsync(SchemaBeforeVersion);

        await SeedAsync();

        await using SalesDbContext db = CreateContext();
        List<Order> orders = await db.Orders.AsNoTracking().OrderBy(order => order.Number).ToListAsync();
        Assert.Equal(["ORD-1001", "ORD-1002", "ORD-1003", "ORD-1004"], orders.Select(order => order.Number));
        Assert.All(orders, order => Assert.Equal(0, order.Version));
    }

    [Fact]
    public async Task Current_database_keeps_its_data_when_the_seed_runs_again()
    {
        await SeedAsync();
        await ExecuteAsync("UPDATE Orders SET Note = 'kept' WHERE Number = 'ORD-1001'");

        await SeedAsync();

        Assert.Equal(1, await CountAsync("Orders WHERE Note = 'kept'"));
        Assert.Equal(4, await CountAsync("Orders"));
    }

    [Theory]
    [InlineData("CREATE TABLE Orders (Id INTEGER PRIMARY KEY, Total REAL); INSERT INTO Orders (Total) VALUES (10);")]
    [InlineData(SchemaBeforeVersion + "\nCREATE TABLE Invoices (Id INTEGER PRIMARY KEY);")]
    [InlineData(SchemaBeforeVersion + "\nALTER TABLE Orders ADD COLUMN Total REAL;")]
    public async Task Database_from_another_application_is_refused_and_not_deleted(string schema)
    {
        await ExecuteAsync(schema);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(SeedAsync);

        Assert.Equal(1, await CountAsync("Orders"));
    }

    public void Dispose()
    {
        File.Delete(_path);
        File.Delete(_path + "-wal");
        File.Delete(_path + "-shm");
    }

    private SalesDbContext CreateContext()
    {
        return new SalesDbContext(new DbContextOptionsBuilder<SalesDbContext>().UseSqlite(ConnectionString).Options);
    }

    private async Task SeedAsync()
    {
        await using SalesDbContext db = CreateContext();
        await SalesSeed.ApplyAsync(db);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using SqliteConnection connection = new(ConnectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string from)
    {
        await using SqliteConnection connection = new(ConnectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {from}";
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
