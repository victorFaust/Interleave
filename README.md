# Interleave

Finds the bug that lets customers spend the same money twice.

Interleave will run two requests against a real PostgreSQL database, try different
orderings of their queries, and report any ordering that breaks a rule you define.

**Status: early.** The sample shop and a test that forces one known bad ordering
work today. The library that searches for orderings automatically is not built yet.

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

## Layout

- `samples/GiftCardShop`: the demo API, with a `Naive` (broken) and a `Safe` checkout
- `tests/GiftCardShop.Tests`: forces the bad ordering against both versions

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
- [ ] Interleave library: control the order of queries across requests
- [ ] Search orderings until a rule breaks
- [ ] Timeline report and replayable test
