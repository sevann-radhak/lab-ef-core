using LabEfCore.Api;
using LabEfCore.Api.Data;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;

namespace LabEfCore.Tests;

// B-01: the interceptor counts commands on a DbContext built here, not through an endpoint.
// If someone rewrites a handler, these numbers still describe the query shape itself.
public sealed class CommandCountTests(SalesApiFactory factory) : IClassFixture<SalesApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 5)]
    [InlineData(4, 9)]
    public async Task Per_row_reads_add_two_commands_for_each_order(int orders, int expectedCommands)
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        QueryCounter counter = new();
        await using SalesDbContext db = database.CreateContext(counter);

        List<Order> loaded = await db.Orders.AsNoTracking().OrderBy(order => order.Id).Take(orders).ToListAsync();
        foreach (Order order in loaded)
        {
            _ = await db.Customers.AsNoTracking()
                .Where(customer => customer.Id == order.CustomerId)
                .Select(customer => customer.Name)
                .FirstAsync();
            _ = await db.OrderLines.AsNoTracking().CountAsync(line => line.OrderId == order.Id);
        }

        Assert.Equal(orders, loaded.Count);
        Assert.Equal(expectedCommands, counter.Count);
    }

    [Fact]
    public async Task Include_loads_orders_customers_and_lines_in_one_command()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        QueryCounter counter = new();
        await using SalesDbContext db = database.CreateContext(counter);

        List<Order> orders = await db.Orders.AsNoTracking()
            .Include(order => order.Customer)
            .Include(order => order.Lines)
            .ToListAsync();

        Assert.Equal(4, orders.Count);
        Assert.Equal(6, orders.Sum(order => order.Lines.Count));
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task Projection_returns_every_row_in_one_command()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        QueryCounter counter = new();
        await using SalesDbContext db = database.CreateContext(counter);

        List<OrderRow> rows = await OrderQueries.Project(db.Orders.AsNoTracking()).ToListAsync();

        Assert.Equal(4, rows.Count);
        Assert.Equal(1, counter.Count);
    }

    // B-03: the numbers the README documents for each endpoint.
    [Fact]
    public async Task Readme_query_counts_match_the_endpoints()
    {
        Assert.Equal(9, await QueryCountOf("/orders/n-plus-one"));
        Assert.Equal(1, await QueryCountOf("/orders/include"));
        Assert.Equal(1, await QueryCountOf("/orders/projected"));

        HttpResponseMessage tracked = await _client.PostAsJsonAsync("/orders/2/note", new { note = "counted" });
        HttpResponseMessage detached = await _client.PostAsJsonAsync("/orders/2/note/detached", new { note = "ignored" });
        Assert.Equal(2, (await tracked.Content.ReadFromJsonAsync<CountPayload>())!.QueryCount);
        Assert.Equal(2, (await detached.Content.ReadFromJsonAsync<CountPayload>())!.QueryCount);
    }

    private async Task<int> QueryCountOf(string path)
    {
        CountPayload? payload = await _client.GetFromJsonAsync<CountPayload>(path);
        return payload!.QueryCount;
    }

    private sealed record CountPayload(int QueryCount);
}
