using LabEfCore.Api;
using LabEfCore.Api.Data;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LabEfCore.Tests;

// Optimistic concurrency with Order.Version as the token.
public sealed class ConcurrencyTests(SalesApiFactory factory) : IClassFixture<SalesApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Second_context_that_read_the_same_version_gets_a_concurrency_exception()
    {
        await using SalesDatabase database = await SalesDatabase.CreateAsync();
        await using SalesDbContext first = database.CreateContext(new QueryCounter());
        await using SalesDbContext second = database.CreateContext(new QueryCounter());

        Order firstCopy = await first.Orders.SingleAsync(order => order.Number == "ORD-1001");
        Order secondCopy = await second.Orders.SingleAsync(order => order.Number == "ORD-1001");
        Assert.Equal(firstCopy.Version, secondCopy.Version);

        firstCopy.Note = "first";
        _ = await first.SaveChangesAsync();
        Assert.Equal(1, firstCopy.Version);

        secondCopy.Note = "second";
        _ = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());

        await using SalesDbContext check = database.CreateContext(new QueryCounter());
        Order stored = await check.Orders.AsNoTracking().SingleAsync(order => order.Number == "ORD-1001");
        Assert.Equal("first", stored.Note);
        Assert.Equal(1, stored.Version);
    }

    [Fact]
    public async Task Put_with_a_stale_version_returns_409_with_the_current_version()
    {
        HttpResponseMessage accepted = await _client.PutAsJsonAsync("/orders/4/note", new { note = "first", version = 0 });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        VersionedNoteResult? result = await accepted.Content.ReadFromJsonAsync<VersionedNoteResult>();
        Assert.Equal("first", result!.DatabaseNote);
        Assert.Equal(1, result.Version);

        HttpResponseMessage rejected = await _client.PutAsJsonAsync("/orders/4/note", new { note = "second", version = 0 });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal(1, problem.RootElement.GetProperty("currentVersion").GetInt32());
        Assert.Equal(0, problem.RootElement.GetProperty("sentVersion").GetInt32());

        HttpResponseMessage retried = await _client.PutAsJsonAsync("/orders/4/note", new { note = "second", version = 1 });
        VersionedNoteResult? retriedResult = await retried.Content.ReadFromJsonAsync<VersionedNoteResult>();
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal("second", retriedResult!.DatabaseNote);
        Assert.Equal(2, retriedResult.Version);
    }

    [Fact]
    public async Task Put_sent_twice_with_the_same_body_returns_409_the_second_time()
    {
        var body = new { note = "same", version = 0 };
        HttpResponseMessage first = await _client.PutAsJsonAsync("/orders/3/note", body);
        HttpResponseMessage second = await _client.PutAsJsonAsync("/orders/3/note", body);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Put_for_a_missing_order_returns_404()
    {
        HttpResponseMessage response = await _client.PutAsJsonAsync("/orders/999/note", new { note = "x", version = 0 });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
