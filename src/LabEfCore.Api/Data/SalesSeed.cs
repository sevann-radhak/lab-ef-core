using Microsoft.EntityFrameworkCore;

namespace LabEfCore.Api.Data;

public static class SalesSeed
{
    // The schema this lab created before Order.Version existed.
    private static readonly string[] LabTables = ["Customers", "OrderLines", "Orders"];
    private static readonly string[] OrdersColumnsBeforeVersion = ["CustomerId", "Id", "Note", "Number"];

    public static async Task ApplyAsync(SalesDbContext db)
    {
        if (await HasOrdersWithoutVersionAsync(db))
        {
            // EnsureCreated never alters an existing schema, so the lab drops its own seeded file and
            // creates it again. Notes saved there are lost. The connection string can point anywhere,
            // so any other database with an Orders table is refused instead of deleted.
            if (!await IsLabSchemaBeforeVersionAsync(db))
            {
                throw new InvalidOperationException(
                    "The database has an Orders table that this lab did not create. Nothing was deleted. " +
                    "Point ConnectionStrings:Sales to another file.");
            }

            _ = await db.Database.EnsureDeletedAsync();
        }

        _ = await db.Database.EnsureCreatedAsync();
        if (await db.Customers.AnyAsync())
        {
            return;
        }

        Customer[] customers =
        [
            new() { Name = "Ada Bakery" },
            new() { Name = "Lin Roasters" },
            new() { Name = "Mei Market" },
        ];

        db.Customers.AddRange(customers);
        db.Orders.AddRange(
            Order(customers[0], "ORD-1001", "flour", "butter"),
            Order(customers[0], "ORD-1002", "yeast"),
            Order(customers[1], "ORD-1003", "beans"),
            Order(customers[2], "ORD-1004", "rice", "tea"));
        _ = await db.SaveChangesAsync();
    }

    private static async Task<bool> HasOrdersWithoutVersionAsync(SalesDbContext db)
    {
        int ordersTable = await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = 'Orders'")
            .SingleAsync();
        if (ordersTable == 0)
        {
            return false;
        }

        int versionColumn = await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM pragma_table_info('Orders') WHERE name = 'Version'")
            .SingleAsync();
        return versionColumn == 0;
    }

    private static async Task<bool> IsLabSchemaBeforeVersionAsync(SalesDbContext db)
    {
        // Exact match on purpose: one extra table or column means somebody else's data.
        List<string> tables = await db.Database
            .SqlQuery<string>($"SELECT name AS Value FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'")
            .ToListAsync();
        List<string> columns = await db.Database
            .SqlQuery<string>($"SELECT name AS Value FROM pragma_table_info('Orders')")
            .ToListAsync();

        return LabTables.SequenceEqual(tables.Order(StringComparer.Ordinal))
            && OrdersColumnsBeforeVersion.SequenceEqual(columns.Order(StringComparer.Ordinal));
    }

    private static Order Order(Customer customer, string number, params string[] skus)
    {
        return new Order
        {
            Customer = customer,
            Number = number,
            Lines = skus.Select(sku => new OrderLine { Sku = sku, Quantity = 1 }).ToList(),
        };
    }
}
