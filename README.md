# Interleave

Finds the bug that lets customers spend the same money twice.

Interleave runs two or more requests against a real PostgreSQL database and controls
the order of their queries, so a race condition happens every time instead of
once in a while.

**Status: early.** You choose the order by hand today. Searching for a bad order
automatically is not built yet.

## The bug

A gift card holds 100. Two checkouts for 100 arrive together:

| Request A | Request B | Balance |
| --- | --- | --- |
| reads 100 | | 100 |
| | reads 100 | 100 |
| writes 0, creates order | | 0 |
| | writes 0, creates order | 0 |

Both succeed, so 200 of goods were paid for with 100. Run one after the other,
the same code behaves correctly, which is why ordinary tests miss it.

## Reproduce it

Add the interceptor to your `DbContext`:

```csharp
options.AddInterceptors(new InterleaveInterceptor());
```

Then list whose turn it is:

```csharp
var run = await Interleaving.RunAsync(["A", "B"],
    ("A", () => shop.CheckoutAsync(card, 100)),
    ("B", () => shop.CheckoutAsync(card, 100)));

run.Results;   // what A and B returned
run.Timeline;  // every step, in order
```

- Each turn is one step: a query, a commit or a rollback.
- When the order runs out, the requests finish one at a time, A first. So
  `["A", "B"]` means "both read, then A finishes, then B finishes".
- If a step has to wait for a lock, Interleave confirms it with PostgreSQL, marks the
  step as blocked and moves on to the next turn. A step that is only slow keeps its turn.
- If the order cannot be followed, you get an `InterleavingException` that lists the
  steps so far.

With `WebApplicationFactory`, set `PreserveExecutionContext = true` on the test server
so Interleave can tell the requests apart. See `ShopApp.cs`.

### Limits

- EF Core on PostgreSQL (Npgsql) only.
- The requests must run in the test process.
- Queries inside one request must run one at a time.
- A transaction that is disposed without a commit or rollback call is rolled back
  without taking a turn.

## Layout

- `src/Interleave`: the library
- `samples/GiftCardShop`: the demo API, with a `Naive` (broken) and a `Safe` checkout
- `tests/Interleave.Tests`: the ordering rules, no database needed
- `tests/GiftCardShop.Tests`: the double spend, forced against both checkouts

## Run it

Requires the .NET 10 SDK and Docker.

    dotnet test

To use an existing PostgreSQL server instead of Docker, set `INTERLEAVE_POSTGRES`
to its connection string. The user must be allowed to create databases.

To run the shop itself:

    docker compose up -d
    dotnet run --project samples/GiftCardShop

Set `Shop:Checkout` in `appsettings.json` to `Naive` or `Safe`.

## Roadmap

- [x] Sample shop with a reproducible double spend
- [x] Control the order of queries across requests
- [ ] Search orderings until a rule breaks
- [ ] Timeline report and replayable test
