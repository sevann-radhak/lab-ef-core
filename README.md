# lab-ef-core

ASP.NET Core API that reads and updates orders with EF Core on SQLite. The list endpoints return the same rows and report how many SQL statements each approach used.

HTTP on port **5021**. Swagger UI in Development: [http://localhost:5021/swagger](http://localhost:5021/swagger).

## Run

```powershell
dotnet run --project src/LabEfCore.Api
dotnet test
```

Open `LabEfCore.slnx` and start the `http` profile. The first run creates `sales.db` next to the project and seeds three customers and four orders. That file is local and is not part of the repository.

The schema comes from `EnsureCreated`, not migrations. `EnsureCreated` never alters an existing file, so `SalesSeed` checks for the `Orders.Version` column. A `sales.db` from before that column existed is deleted and seeded again on startup. Notes saved in it are lost. The delete happens only when the tables and the `Orders` columns are exactly the ones this lab created. Any other database whose `Orders` table has no `Version` stops the startup with an error and is left as it was. To start clean at any time, stop the API and delete `sales.db`.

## Request map

```mermaid
flowchart TD
    request[HTTP request]
    endpoint[Endpoint]
    tracker[Change tracker]
    sql[SQLite]
    request --> endpoint --> tracker --> sql
```

`MapGet`, `MapPost`, and `MapPut` register the routes. EF translates LINQ to SQL, materializes entities, and tracks them unless the query uses `AsNoTracking` or a projection that does not return entities.

## Query shape

`queryCount` is the number of SQL commands EF sent for that request. `QueryCounter` is a `DbCommandInterceptor` registered per request. It counts reader, non-query, and scalar commands, so `ExecuteUpdate` is counted too.

```mermaid
flowchart TD
    list[Load orders]
    list --> perRow[One customer query and one line count per order]
    perRow --> many[queryCount grows with the list]
    list --> include[Include customer and lines]
    include --> few[queryCount stays small]
    list --> project[Select id, number, customer name, line count]
    project --> one[One statement]
```

| Path | What it does | `queryCount` with the seed |
| --- | --- | --- |
| `GET /orders/n-plus-one` | Loads orders, then asks for the customer name and the line count of each order. | 9 (1 + 2 per order) |
| `GET /orders/include` | Loads orders together with `Customer` and `Lines`. | 1 (single query with joins) |
| `GET /orders/projected` | Selects only the four fields the response needs. | 1 |

The row shape is the same. The statement count is not. A projection also avoids materializing columns and related rows the caller does not use.

### Counting statements in a test

`CommandCountTests` attaches `QueryCounter` to a `DbContext` built in the test and runs the query there. The number describes the query shape, not what a handler chose to report.

- **Production failure (hypothetical):** a change adds a read inside a loop. The response is the same and every functional test passes. A test that asserts the command count fails before the list gets slow.
- **Do not say:** "one LINQ query is always one statement", or "fewer statements is always faster". One `Include` over several collections is one statement that repeats parent columns in every row.

## IQueryable, IEnumerable, and List

`DbSet<Order>` is an `IQueryable<Order>`. `Where` and `Select` on it build a command. Nothing hits SQLite until `ToListAsync`. That call returns a `List`.

`OrderQueries` keeps filters on `IQueryable` so they still compose. `ForCustomerInMemory` takes `IEnumerable` and runs after the list exists.

```mermaid
flowchart LR
    query[IQueryable]
    execute[ToListAsync]
    list[List]
    memory[IEnumerable.Where]
    query -->|SQL still open| execute --> list --> memory
```

| Path | Query `customer=Ada Bakery` | What happens |
| --- | --- | --- |
| `GET /orders/composed` | Required | `Where` stays on `IQueryable`. SQL returns 2 rows. `loadedCount` is 2. `execution` is `database`. |
| `GET /orders/in-memory` | Required | The full list is loaded, then `Where` runs in the process. `loadedCount` is 4. `execution` is `memory`. |

Both return the two Ada Bakery orders. Both use one SQL statement. Only `loadedCount` shows that the second one moved the whole table into the process.

## Change tracking

| Path | Behavior |
| --- | --- |
| `POST /orders/{id}/note` | The order is tracked. Assigning `Note` and calling `SaveChanges` writes an UPDATE. `savedChanges` is 1. |
| `POST /orders/{id}/note/detached` | `AsNoTracking` leaves the instance detached. Changing `Note` in memory does not schedule an UPDATE. `savedChanges` is 0 and `databaseNote` stays as stored. |

Body for both:

```json
{ "note": "packed" }
```

`id` is the order id from a list response. Both report `queryCount` 2: the tracked path is one SELECT and one UPDATE, the detached path is one SELECT and the read of `databaseNote`.

## Bulk update with ExecuteUpdate

`POST /orders/notes/bulk` sets the note of every order of one customer:

```json
{ "customer": "Lin Roasters", "note": "packed" }
```

`ExecuteUpdateAsync` sends one `UPDATE ... WHERE` with the customer filter. No entity is loaded, nothing enters the change tracker, and `SaveChanges` is not called.

| Approach | Commands for the two Ada Bakery orders | Entities tracked |
| --- | --- | --- |
| Load tracked, assign `Note`, `SaveChanges` | 3 (one SELECT, one UPDATE per order on SQLite) | 2 |
| `ExecuteUpdateAsync` | 1 | 0 |

The response reports `rowsAffected` from the database, `trackedEntities` (0), and `queryCount` (1).

Because it skips the change tracker:

- An entity already tracked by the same `DbContext` keeps the old value until `ReloadAsync`. A new tracking query does not refresh it: EF returns the tracked instance with its old values. An `AsNoTracking` query does read the stored value.
- Being stale is not a change. `SaveChanges` writes only modified properties, so a stale entity nobody edited writes nothing.
- Editing that stale entity and saving throws `DbUpdateConcurrencyException` here, because the bulk statement moved `Version`.
- If the bulk statement does not bump `Version`, the token cannot see it. Saving another property still leaves the bulk value alone, but `DbContext.Update` marks every property as modified and writes the old value back.
- Logic in a `SaveChanges` override does not run. This lab bumps `Version` in that override, so the bulk statement sets `Version = Version + 1` itself.

Use it for set-based writes where the code does not need the entities. Keep the tracked path when the update depends on entity rules or events.

- **Production failure (hypothetical):** a bulk job updates rows and forgets the concurrency token. A user who opened the record before the job saves an old copy, gets no conflict, and the job's value is lost.
- **Do not say:** "`ExecuteUpdate` is a faster `SaveChanges`". It runs immediately and skips the change tracker, the `SaveChanges` override, and the automatic concurrency check.

## Optimistic concurrency

> **Lab practice.** A small example built in this repository to study the pattern.

SQLite has no `rowversion`. `Order.Version` is an `int` configured with `IsConcurrencyToken()`. Every UPDATE that `SaveChanges` sends for an order carries `WHERE "Version" = @original`. `SalesDbContext` overrides `SaveChanges` and sets the new value to the original plus one. The rule lives in one place, so no handler that uses `SaveChanges` can forget it.

`PUT /orders/{id}/note` takes the version the client read:

```json
{ "note": "packed", "version": 0 }
```

The handler loads the order and sets the token's original value to the version in the body. The UPDATE then matches only if nobody wrote in between.

| Case | Response |
| --- | --- |
| Version matches | 200 with `databaseNote`, the new `version`, and `queryCount`. |
| Version is stale | EF gets 0 rows, throws `DbUpdateConcurrencyException`, and the API returns 409 ProblemDetails with `currentVersion` and `sentVersion`. |
| Id is missing | 404. |

Seeded orders start at version 0. The tracked `POST /orders/{id}/note` and the bulk update also bump the version.

A 409 is not something to retry blindly. The client reads the current state, decides whether its change still applies, and sends again with `currentVersion`. Sending the same body twice with the same version is safe: the second call gets 409 instead of applying the change twice. A blind retry loop that always takes `currentVersion` turns this back into last write wins.

- **Production failure (hypothetical):** two people open the same order. Both save. Without a token the second save replaces the first, both get 200, and nobody finds out.
- **Do not say:** "the concurrency token locks the row". Nothing is locked while the client edits. The conflict is detected at write time, and only if the original value comes from the client. Loading the order and saving it in the same request, without the client's version, protects only the time between that read and that write.

## Endpoints

| Method | Path | Result |
| --- | --- | --- |
| GET | `/health` | 200 liveness. No database check. |
| GET | `/orders/n-plus-one` | Rows plus a query count that grows per order. |
| GET | `/orders/include` | Same rows, related data loaded with the orders. |
| GET | `/orders/projected` | Same rows, one selective statement. |
| GET | `/orders/composed?customer=` | Filter in SQL. `loadedCount` equals the result size. |
| GET | `/orders/in-memory?customer=` | Filter on the `List`. `loadedCount` is every order. |
| POST | `/orders/{id}/note` | Persists `note` on a tracked entity. 404 when the id is missing. |
| POST | `/orders/{id}/note/detached` | Does not persist `note`. 404 when the id is missing. |
| POST | `/orders/notes/bulk` | One `ExecuteUpdate` statement for every order of `customer`. Returns `rowsAffected`, `trackedEntities`, `queryCount`. 400 without `customer`. |
| PUT | `/orders/{id}/note` | Updates `note` only if `version` matches. 200 with the new version, 409 ProblemDetails with `currentVersion`, 404 when the id is missing. |

## Configuration

`ConnectionStrings:Sales` selects the SQLite file. The default is `Data Source=sales.db`. In Development, EF logs each command at Information.

SQLite keeps this service runnable with the SDK alone. The query and tracking behavior above is the part to rely on. Locking, isolation, and execution plans belong to the engine you run in production.

Limits of the write examples on SQLite:

- SQLite locks the whole database file for a write. SQL Server locks rows, pages, or tables and can escalate. Two writers that block each other here may not block each other there, and the reverse.
- The concurrency token is an `int` the application increments. SQL Server `rowversion` is set by the engine on every write, including writes that skip EF.
- The SQLite provider sends one command per modified entity. SQL Server can batch several UPDATEs into one command, so the tracked command count differs. The entity load before the write does not.

## Tests

`dotnet test` runs three kinds of checks:

- HTTP tests through `WebApplicationFactory`, against a temporary SQLite file. They include the bulk endpoint, which must change the note and version of one customer's orders and of no other.
- `CommandCountTests`, `BulkUpdateTests`, and `ConcurrencyTests` also build `SalesDbContext` directly on an in-memory SQLite connection with its own `QueryCounter`. They count commands for the N+1 loop, `Include`, the projection, `ExecuteUpdate`, and the tracked update without going through an endpoint. Two contexts that read the same version show the `DbUpdateConcurrencyException`.
- `SalesSeedTests` run the seed on temporary files: an old lab schema is recreated, a current one keeps its data, and a database from another application is refused and not deleted.

---

I hope the query shapes and tracking rules in this repository help you keep list endpoints cheap and updates predictable.

Sevann Radhak
