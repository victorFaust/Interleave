namespace Interleave.Tests;

/// <summary>Searches over fake steps, so no database is needed.</summary>
public class SearchTests
{
    private class Account
    {
        public int Balance = 100;
    }

    [Fact]
    public async Task Tries_every_order_exactly_once()
    {
        var orders = new List<string>();

        var search = await Interleaving.SearchAsync(
            setup: () => Task.FromResult(0),
            rule: (_, run) => { orders.Add(string.Concat(run.Timeline.Select(s => s.Request))); return Task.FromResult(true); },
            ("A", _ => Steps(2)),
            ("B", _ => Steps(2)));

        Assert.True(search.IsComplete);
        Assert.Equal(6, search.OrdersTried);
        Assert.Equal(["AABB", "ABAB", "ABBA", "BAAB", "BABA", "BBAA"], orders.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Handles_three_requests()
    {
        var orders = new HashSet<string>();

        var search = await Interleaving.SearchAsync(
            setup: () => Task.FromResult(0),
            rule: (_, run) => Task.FromResult(orders.Add(string.Concat(run.Timeline.Select(s => s.Request)))),
            ("A", _ => Steps(2)),
            ("B", _ => Steps(2)),
            ("C", _ => Steps(1)));

        // 5! / (2! * 2! * 1!) orders. The rule fails if any order is repeated.
        Assert.True(search.IsComplete, search.ToString());
        Assert.Equal(30, search.OrdersTried);
    }

    [Fact]
    public async Task Finds_a_lost_update_and_reports_how_to_replay_it()
    {
        var search = await SearchLostUpdate(new SearchOptions());

        Assert.NotNull(search.Violation);
        Assert.False(search.IsComplete);

        var account = new Account();
        await Interleaving.RunAsync(search.Violation.Order,
            ("A", () => Subtract(account, 60)), ("B", () => Subtract(account, 30)));
        Assert.NotEqual(10, account.Balance);

        Assert.Contains("Replay with order [\"B\"]", search.ToString());
        Assert.Contains("1. B: read", search.ToString());
    }

    [Fact]
    public async Task Stops_at_the_limit_without_claiming_to_be_complete()
    {
        var search = await SearchLostUpdate(new SearchOptions { MaxOrders = 1 });

        Assert.Equal(1, search.OrdersTried);
        Assert.Null(search.Violation);
        Assert.False(search.IsComplete);
        Assert.Contains("more to try", search.ToString());
    }

    [Fact]
    public async Task A_request_that_throws_stops_the_search_and_names_the_order()
    {
        var error = await Assert.ThrowsAsync<InterleavingException>(() => Interleaving.SearchAsync<int, int>(
            setup: () => Task.FromResult(0),
            rule: (_, _) => Task.FromResult(true),
            ("A", async _ => { await Steps(1); throw new InvalidOperationException("boom"); }),
            ("B", _ => Steps(1))));

        Assert.Contains("order []: boom", error.Message);
        Assert.IsType<InvalidOperationException>(error.InnerException);
    }

    private static Task<SearchResult<int>> SearchLostUpdate(SearchOptions options) =>
        Interleaving.SearchAsync(
            setup: () => Task.FromResult(new Account()),
            rule: (account, _) => Task.FromResult(account.Balance == 10),
            options,
            ("A", account => Subtract(account, 60)),
            ("B", account => Subtract(account, 30)));

    private static async Task<int> Subtract(Account account, int amount)
    {
        var balance = 0;
        await Step("read", () => balance = account.Balance);
        await Step("write", () => account.Balance = balance - amount);
        return amount;
    }

    private static async Task<int> Steps(int count)
    {
        for (var i = 0; i < count; i++) await Step("step", () => { });
        return count;
    }

    private static async Task Step(string name, Action work)
    {
        var request = Scheduler.Current!;
        await request.BeginStepAsync(StepKind.Query, name, () => Task.FromResult(false));
        work();
        request.EndStep();
    }
}
