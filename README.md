# Interleave

[![Tests](https://github.com/victorFaust/Interleave/actions/workflows/tests.yml/badge.svg)](https://github.com/victorFaust/Interleave/actions/workflows/tests.yml)
[![NuGet](https://img.shields.io/nuget/vpre/Interleave)](https://www.nuget.org/packages/Interleave)

Finds the bug that lets customers spend the same money twice.

Interleave runs two or more requests against a real PostgreSQL database, tries
different orders of their queries, and shows you an order that breaks your rule. You
can then replay that order every time, instead of hoping to hit the bug again.

**Status: early.** The API may still change.

## Install

```shell
dotnet add package Interleave --prerelease
```

The `--prerelease` flag is needed while Interleave is a preview.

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

## Find it

Add the interceptor to your `DbContext`:

```csharp
options.AddInterceptors(new InterleaveInterceptor());
```

Then describe fresh data, a rule and the requests:

```csharp
var search = await Interleaving.SearchAsync(
    setup: () => shop.CreateCardAsync(100),
    rule: async (card, _) => (await shop.GetCardAsync(card)).Spent <= 100,
    ("A", card => shop.CheckoutAsync(card, 100)),
    ("B", card => shop.CheckoutAsync(card, 100)));

Assert.True(search.IsComplete, search.ToString());
```

For the broken checkout in this repo, the search finds the bug on its second try
(SQL shortened here):

```text
Order 2 broke the rule.
Replay with order ["B"]:
1. B: SELECT ... FROM "GiftCards" ...
2. A: SELECT ... FROM "GiftCards" ...
3. A: UPDATE "GiftCards" ...; INSERT INTO "Orders" ...
4. A: COMMIT
5. B: UPDATE "GiftCards" ...; INSERT INTO "Orders" ...
6. B: COMMIT
```

For the fixed checkout it reports `The rule held in all 24 orders.`

- Orders with the fewest interruptions go first, so the first failure is usually simple.
- `IsComplete` is true only if every order was tried and the rule held.
- The number of orders grows quickly: two requests with 4 steps each have up to 70, and
  three have up to 34,650. The search stops after `MaxOrders`, 500 by default.
- A request that throws stops the search. Catch errors you expect, such as deadlocks,
  inside the request.

## Replay it

List whose turn it is:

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
- `tests/Interleave.Tests`: the ordering rules and the search, no database needed
- `tests/GiftCardShop.Tests`: the double spend, found and replayed on PostgreSQL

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
- [x] Search orders until a rule breaks, with a timeline and a replayable order
- [ ] Skip orders that cannot change the outcome
- [x] NuGet preview package

## License

[MIT](https://github.com/victorFaust/Interleave/blob/main/LICENSE)
