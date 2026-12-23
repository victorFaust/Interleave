using Interleave;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GiftCardShop.Tests;

/// <summary>Database behaviour the shop itself does not exercise.</summary>
public class InterceptorTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly string _database = postgres.NewDatabase();

    public async Task InitializeAsync()
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await using var db = Open();
        await db.Database.EnsureDeletedAsync();
    }

    [Fact]
    public async Task Synchronous_queries_are_ordered_too()
    {
        var card = await AddCardAsync(100);

        var run = await Interleaving.RunAsync(["A", "B"],
            ("A", () => Task.FromResult(SpendSynchronously(card, 60))),
            ("B", () => Task.FromResult(SpendSynchronously(card, 30))));

        // Both read 100, so B's write erases A's.
        Assert.Equal([40m, 70m], run.Results);
        Assert.Equal(70, await BalanceAsync(card));
    }

    [Fact]
    public async Task A_rollback_takes_a_turn_and_frees_the_blocked_request()
    {
        var card = await AddCardAsync(100);

        var run = await Interleaving.RunAsync(["A", "B", "A"],
            ("A", async () =>
            {
                await using var db = Open();
                await using var transaction = await db.Database.BeginTransactionAsync();
                await SubtractAsync(db, card, 60);
                await transaction.RollbackAsync();
                return 0;
            }),
            ("B", async () =>
            {
                await using var db = Open();
                return await SubtractAsync(db, card, 30);
            }));

        Assert.Equal(["A:Query:False", "B:Query:True", "A:Rollback:False"], Describe(run.Timeline));
        Assert.Equal(70, await BalanceAsync(card));
    }

    [Fact]
    public async Task Three_requests_can_be_ordered()
    {
        var card = await AddCardAsync(100);
        Func<Task<decimal>> read = async () =>
        {
            await using var db = Open();
            return (await db.GiftCards.SingleAsync(c => c.Id == card)).Balance;
        };

        var run = await Interleaving.RunAsync(["C", "A", "B"], ("A", read), ("B", read), ("C", read));

        Assert.Equal(["C", "A", "B"], run.Timeline.Select(s => s.Request));
    }

    [Fact]
    public async Task A_deadlock_is_reported_as_a_failed_step_and_does_not_hang()
    {
        var first = await AddCardAsync(100);
        var second = await AddCardAsync(100);

        // Each request holds one card and wants the other. PostgreSQL cancels one of them.
        var run = await Interleaving.RunAsync(["A", "B", "A", "B"],
            ("A", () => TransferAsync(first, second)),
            ("B", () => TransferAsync(second, first)));

        Assert.Single(run.Results, succeeded => succeeded);
        Assert.Single(run.Timeline, step => step.Failed);
        Assert.Equal(200, await BalanceAsync(first) + await BalanceAsync(second));
    }

    private ShopDb Open() => new(new DbContextOptionsBuilder<ShopDb>()
        .UseNpgsql(_database).AddInterceptors(new InterleaveInterceptor()).Options);

    private decimal SpendSynchronously(Guid id, decimal amount)
    {
        using var db = Open();
        var card = db.GiftCards.Single(c => c.Id == id);
        card.Balance -= amount;
        db.SaveChanges();
        return card.Balance;
    }

    private async Task<bool> TransferAsync(Guid from, Guid to)
    {
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await SubtractAsync(db, from, 10);
            await SubtractAsync(db, to, -10);
            await transaction.CommitAsync();
            return true;
        }
        catch (Exception e) when ((e as PostgresException ?? e.InnerException as PostgresException)?.SqlState == PostgresErrorCodes.DeadlockDetected)
        {
            return false;
        }
    }

    private static Task<int> SubtractAsync(ShopDb db, Guid id, decimal amount) =>
        db.GiftCards.Where(c => c.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Balance, c => c.Balance - amount));

    private async Task<Guid> AddCardAsync(decimal balance)
    {
        await using var db = Open();
        var card = new GiftCard { Id = Guid.NewGuid(), Balance = balance };
        db.GiftCards.Add(card);
        await db.SaveChangesAsync();
        return card.Id;
    }

    private async Task<decimal> BalanceAsync(Guid id)
    {
        await using var db = Open();
        return (await db.GiftCards.SingleAsync(c => c.Id == id)).Balance;
    }

    private static IEnumerable<string> Describe(Timeline timeline) =>
        timeline.Select(s => $"{s.Request}:{s.Kind}:{s.Blocked}");
}
