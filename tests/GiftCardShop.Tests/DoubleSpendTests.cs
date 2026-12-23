using System.Net;
using Interleave;

namespace GiftCardShop.Tests;

public class DoubleSpendTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Theory]
    [InlineData("Naive")]
    [InlineData("Safe")]
    public Task One_after_another_both_versions_look_correct(string checkout) => WithShop(checkout, async shop =>
    {
        var card = await shop.CreateCardAsync(100);

        var first = await shop.CheckoutAsync(card, 100);
        var second = await shop.CheckoutAsync(card, 100);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(100, (await shop.GetCardAsync(card)).Spent);
    });

    [Fact]
    public Task Naive_checkout_spends_the_same_money_twice() => WithShop("Naive", async shop =>
    {
        var (statuses, card, timeline) = await RaceTwoCheckouts(shop, "A", "B");

        // Documents the bug: a 100 card has paid for 200 of goods.
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], statuses);
        Assert.Equal(200, card.Spent);
        Assert.Equal(0, card.Balance);
        Assert.Equal("A:Query B:Query A:Query A:Commit B:Query B:Commit", Summary(timeline));
    });

    [Fact]
    public Task Naive_checkout_is_correct_when_the_first_commits_before_the_second_reads() => WithShop("Naive", async shop =>
    {
        var (statuses, card, _) = await RaceTwoCheckouts(shop, "A", "A", "A", "B");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);
        Assert.Equal(100, card.Spent);
    });

    [Fact]
    public Task Safe_checkout_survives_the_ordering_that_breaks_the_naive_one() => WithShop("Safe", async shop =>
    {
        var (statuses, card, _) = await RaceTwoCheckouts(shop, "A", "B");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);
        Assert.Equal(100, card.Spent);
        Assert.Equal(0, card.Balance);
    });

    [Fact]
    public Task Safe_checkout_waits_for_the_row_lock_and_then_rejects() => WithShop("Safe", async shop =>
    {
        // B updates the card while A's own update is still uncommitted.
        var (statuses, card, timeline) = await RaceTwoCheckouts(shop, "A", "B", "A", "B");

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);
        Assert.Equal(100, card.Spent);
        var blocked = Assert.Single(timeline, step => step.Blocked);
        Assert.Equal("B", blocked.Request);
        Assert.StartsWith("UPDATE", blocked.Sql);
    });

    [Fact]
    public Task Search_finds_the_double_spend_and_its_order_replays_it() => WithShop("Naive", async shop =>
    {
        var search = await SearchForDoubleSpend(shop);

        var violation = Assert.IsType<Violation<HttpResponseMessage>>(search.Violation);
        var (_, card, _) = await RaceTwoCheckouts(shop, [.. violation.Order]);
        Assert.Equal(200, card.Spent);
    });

    [Fact]
    public Task Search_finds_no_order_that_breaks_the_safe_checkout() => WithShop("Safe", async shop =>
    {
        var search = await SearchForDoubleSpend(shop);

        Assert.True(search.IsComplete, search.ToString());
        Assert.True(search.OrdersTried > 10, search.ToString());
    });

    private static Task<SearchResult<HttpResponseMessage>> SearchForDoubleSpend(ShopApp shop) =>
        Interleaving.SearchAsync(
            setup: () => shop.CreateCardAsync(100),
            rule: async (card, _) => (await shop.GetCardAsync(card)) is { Spent: 100, Balance: 0 },
            ("A", card => shop.CheckoutAsync(card, 100)),
            ("B", card => shop.CheckoutAsync(card, 100)));

    private static async Task<(HttpStatusCode[] Statuses, GiftCardView Card, Timeline Timeline)> RaceTwoCheckouts(
        ShopApp shop, params string[] order)
    {
        var id = await shop.CreateCardAsync(100);

        var run = await Interleaving.RunAsync(order,
            ("A", () => shop.CheckoutAsync(id, 100)),
            ("B", () => shop.CheckoutAsync(id, 100)));

        return (run.Results.Select(r => r.StatusCode).ToArray(), await shop.GetCardAsync(id), run.Timeline);
    }

    private static string Summary(Timeline timeline) =>
        string.Join(' ', timeline.Select(step => $"{step.Request}:{step.Kind}"));

    private async Task WithShop(string checkout, Func<ShopApp, Task> test)
    {
        await using var shop = new ShopApp(postgres.NewDatabase(), checkout);
        try { await test(shop); }
        finally { await shop.DropDatabaseAsync(); }
    }
}
