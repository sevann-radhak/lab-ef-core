using LabEfCore.Api;
using LabEfCore.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;

namespace LabEfCore.Tests;

// B-02: ExecuteUpdate against the tracked load-modify-save path.
public sealed class BulkUpdateTests(SalesApiFactory factory) : IClassFixture<SalesApiFactory>
{
    private const string Customer = "Ada Bakery";

    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task ExecuteUpdate_sends_one_statement_and_tracks_nothing()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        QueryCounter counter = new();
        await using SalesDbContext db = database.CreateContext(counter);

        int rows = await OrderQueries.ForCustomer(db.Orders, Customer)
            .ExecuteUpdateAsync(setters => setters.SetProperty(order => order.Note, "bulk"));

        Assert.Equal(2, rows);
        Assert.Equal(1, counter.Count);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Tracked_update_loads_every_order_before_writing()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        QueryCounter counter = new();
        await using SalesDbContext db = database.CreateContext(counter);

        List<Order> orders = await OrderQueries.ForCustomer(db.Orders, Customer).ToListAsync();
        foreach (Order order in orders)
        {
            order.Note = "tracked";
        }

        int saved = await db.SaveChangesAsync();

        // One SELECT that materializes both orders, then one UPDATE per modified order.
        // The SQLite provider sends each UPDATE as its own command. SQL Server can batch several
        // UPDATEs into one command, but the rows still travel to the process first.
        Assert.Equal(2, saved);
        Assert.Equal(3, counter.Count);
        Assert.Equal(2, db.ChangeTracker.Entries<Order>().Count());
        Assert.All(orders, order => Assert.Equal(1, order.Version));
    }

    [Fact]
    public async Task ExecuteUpdate_leaves_an_already_tracked_entity_stale_until_reload()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        await using SalesDbContext db = database.CreateContext(new QueryCounter());

        Order tracked = await db.Orders.SingleAsync(order => order.Number == "ORD-1001");
        int rows = await db.Orders
            .Where(order => order.Id == tracked.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(order => order.Note, "bulk")
                .SetProperty(order => order.Version, order => order.Version + 1));

        Assert.Equal(1, rows);
        Assert.Null(tracked.Note);
        Assert.Equal(0, tracked.Version);
        Assert.Equal(EntityState.Unchanged, db.Entry(tracked).State);

        // A new tracking query returns the same instance and keeps its old values.
        Order queriedAgain = await db.Orders.SingleAsync(order => order.Id == tracked.Id);
        Assert.Same(tracked, queriedAgain);
        Assert.Null(queriedAgain.Note);

        await db.Entry(tracked).ReloadAsync();

        Assert.Equal("bulk", tracked.Note);
        Assert.Equal(1, tracked.Version);
    }

    [Fact]
    public async Task Saving_a_tracked_entity_after_a_bulk_update_that_bumps_version_throws()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        await using SalesDbContext db = database.CreateContext(new QueryCounter());

        Order stale = await db.Orders.SingleAsync(order => order.Number == "ORD-1001");
        _ = await OrderQueries.ForCustomer(db.Orders, Customer)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(order => order.Note, "bulk")
                .SetProperty(order => order.Version, order => order.Version + 1));

        // Being stale is not a change: nothing to write, no error.
        Assert.Equal(0, await db.SaveChangesAsync());

        stale.Note = "stale";
        _ = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());

        Assert.Equal(("bulk", 1), await StoredNoteAsync(database));
    }

    [Fact]
    public async Task Bulk_update_that_skips_version_is_hidden_from_the_token()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        await using SalesDbContext db = database.CreateContext(new QueryCounter());

        Order stale = await db.Orders.SingleAsync(order => order.Number == "ORD-1001");
        _ = await OrderQueries.ForCustomer(db.Orders, Customer)
            .ExecuteUpdateAsync(setters => setters.SetProperty(order => order.Note, "bulk"));

        // Only the modified property is written, so the stale null in Note does not go back.
        stale.Number = "ORD-1001-B";
        Assert.Equal(1, await db.SaveChangesAsync());
        Assert.Equal(("bulk", 1), await StoredNoteAsync(database));

        // Update marks every property as modified. Now the stale Note does overwrite the bulk value.
        _ = db.Orders.Update(stale);
        Assert.Equal(1, await db.SaveChangesAsync());
        Assert.Equal((null, 2), await StoredNoteAsync(database));
    }

    [Fact]
    public async Task Bulk_note_endpoint_reports_rows_and_one_statement()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync(
            "/orders/notes/bulk",
            new { customer = "Lin Roasters", note = "bulk" });
        _ = response.EnsureSuccessStatusCode();
        BulkNoteResult? result = await response.Content.ReadFromJsonAsync<BulkNoteResult>();

        Assert.Equal(new BulkNoteResult(RowsAffected: 1, TrackedEntities: 0, QueryCount: 1), result);
    }

    [Fact]
    public async Task Bulk_note_endpoint_changes_note_and_version_only_for_that_customer()
    {
        // Its own host and file: the other tests in this class write through the shared one.
        await using SalesApiFactory isolated = new();
        using HttpClient client = isolated.CreateClient();

        HttpResponseMessage response = await client.PostAsJsonAsync(
            "/orders/notes/bulk",
            new { customer = Customer, note = "bulk" });
        _ = response.EnsureSuccessStatusCode();

        await using AsyncServiceScope scope = isolated.Services.CreateAsyncScope();
        SalesDbContext db = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        var stored = await db.Orders.AsNoTracking()
            .OrderBy(order => order.Number)
            .Select(order => new { order.Number, order.Note, order.Version })
            .ToListAsync();

        Assert.Equal(
            [
                new { Number = "ORD-1001", Note = (string?)"bulk", Version = 1 },
                new { Number = "ORD-1002", Note = (string?)"bulk", Version = 1 },
                new { Number = "ORD-1003", Note = (string?)null, Version = 0 },
                new { Number = "ORD-1004", Note = (string?)null, Version = 0 },
            ],
            stored);
    }

    [Fact]
    public async Task Bulk_note_endpoint_requires_a_customer()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync("/orders/notes/bulk", new { customer = "", note = "bulk" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static async Task<(string? Note, int Version)> StoredNoteAsync(SalesDatabase database)
    {
        await using SalesDbContext db = database.CreateContext(new QueryCounter());
        Order order = await db.Orders.AsNoTracking().SingleAsync(item => item.Id == 1);
        return (order.Note, order.Version);
    }
}
