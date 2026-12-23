using System.Net;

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
        var (statuses, card) = await RaceTwoCheckouts(shop);

        // Documents the bug: a 100 card has paid for 200 of goods.
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK], statuses);
        Assert.Equal(200, card.Spent);
        Assert.Equal(0, card.Balance);
    });

    [Fact]
    public Task Safe_checkout_survives_the_same_ordering() => WithShop("Safe", async shop =>
    {
        var (statuses, card) = await RaceTwoCheckouts(shop);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], statuses);
        Assert.Equal(100, card.Spent);
        Assert.Equal(0, card.Balance);
    });

    private static async Task<(HttpStatusCode[] Statuses, GiftCardView Card)> RaceTwoCheckouts(ShopApp shop)
    {
        var id = await shop.CreateCardAsync(100);
        shop.Barrier.Arm();

        var responses = await Task.WhenAll(shop.CheckoutAsync(id, 100), shop.CheckoutAsync(id, 100));

        Assert.Equal(2, shop.Barrier.Reads); // Proves the ordering was really forced.
        return (responses.Select(r => r.StatusCode).Order().ToArray(), await shop.GetCardAsync(id));
    }

    private async Task WithShop(string checkout, Func<ShopApp, Task> test)
    {
        await using var shop = new ShopApp(postgres.NewDatabase(), checkout);
        try { await test(shop); }
        finally { await shop.DropDatabaseAsync(); }
    }
}
