namespace Interleave.Tests;

/// <summary>Exercises the ordering rules with fake steps, so no database is needed.</summary>
public class SchedulerTests
{
    private static readonly InterleavingOptions Fast = new()
    {
        LockCheckInterval = TimeSpan.FromMilliseconds(20),
        StepTimeout = TimeSpan.FromSeconds(2)
    };

    [Theory]
    [InlineData("A A B B", "A1 A2 B1 B2")]
    [InlineData("A B A B", "A1 B1 A2 B2")]
    [InlineData("B A A B", "B1 A1 A2 B2")]
    [InlineData("B B A A", "B1 B2 A1 A2")]
    public async Task Steps_run_in_the_order_given(string order, string expected)
    {
        var result = await Interleaving.RunAsync(order.Split(' '), Fast,
            ("A", () => Steps("A1", "A2")),
            ("B", () => Steps("B1", "B2")));

        Assert.Equal(expected, Sql(result.Timeline));
    }

    [Fact]
    public async Task When_the_order_runs_out_requests_finish_one_at_a_time()
    {
        var result = await Interleaving.RunAsync(["B"], Fast,
            ("A", () => Steps("A1", "A2")),
            ("B", () => Steps("B1", "B2")));

        Assert.Equal("B1 A1 A2 B2", Sql(result.Timeline));
    }

    [Fact]
    public async Task Results_come_back_in_the_order_requests_were_passed()
    {
        var result = await Interleaving.RunAsync(["B", "A"], Fast,
            ("A", () => Steps("A1")),
            ("B", () => Steps("B1")));

        Assert.Equal(["A1", "B1"], result.Results);
    }

    [Fact]
    public async Task A_step_waiting_for_a_lock_lets_the_other_request_continue()
    {
        var lockReleased = new TaskCompletionSource();

        var result = await Interleaving.RunAsync(["A", "B", "A"], Fast,
            ("A", async () =>
            {
                await Step("A1");
                return await Step("A2", work: () => { lockReleased.SetResult(); return Task.CompletedTask; });
            }),
            ("B", () => Step("B1", work: () => lockReleased.Task, isBlocked: () => !lockReleased.Task.IsCompleted)));

        Assert.Equal("A1 B1 A2", Sql(result.Timeline));
        Assert.Equal([false, true, false], result.Timeline.Select(s => s.Blocked));
    }

    [Fact]
    public async Task A_slow_step_keeps_its_turn()
    {
        var result = await Interleaving.RunAsync(["A"], Fast,
            ("A", async () => { await Step("A1", work: () => Task.Delay(300)); return await Step("A2"); }),
            ("B", () => Steps("B1")));

        Assert.Equal("A1 A2 B1", Sql(result.Timeline));
        Assert.DoesNotContain(result.Timeline, step => step.Blocked);
    }

    [Fact]
    public async Task A_failing_lock_check_ends_the_run_instead_of_hanging()
    {
        var error = await Assert.ThrowsAsync<InterleavingException>(() =>
            Interleaving.RunAsync(["A"], Fast,
                ("A", () => Step("A1", work: () => Task.Delay(300), isBlocked: () => throw new IOException("no connection"))),
                ("B", () => Steps("B1"))));

        Assert.Contains("no connection", error.Message);
    }

    [Fact]
    public async Task A_lock_check_that_fails_after_its_step_finished_is_ignored()
    {
        var checkStarted = new TaskCompletionSource();

        var result = await Interleaving.RunAsync(["A"], Fast,
            ("A", () => Step("A1", work: () => checkStarted.Task, isBlocked: () =>
            {
                checkStarted.TrySetResult();
                Thread.Sleep(200); // The step finishes while the check is still running.
                throw new ObjectDisposedException("connection");
            })),
            ("B", () => Steps("B1")));

        Assert.Equal("A1 B1", Sql(result.Timeline));
    }

    [Fact]
    public async Task Giving_a_turn_to_a_finished_request_explains_what_happened()
    {
        var error = await Assert.ThrowsAsync<InterleavingException>(() =>
            Interleaving.RunAsync(["A", "A"], Fast, ("A", () => Steps("A1")), ("B", () => Steps("B1"))));

        Assert.Contains("already finished after 1 step(s)", error.Message);
        Assert.Contains("1. A: A1", error.Message);
    }

    [Fact]
    public async Task A_run_that_sees_no_steps_hints_at_the_missing_setup()
    {
        var error = await Assert.ThrowsAsync<InterleavingException>(() =>
            Interleaving.RunAsync(["A"], Fast, ("A", () => Task.FromResult("no database work"))));

        Assert.Contains("PreserveExecutionContext", error.Message);
    }

    [Fact]
    public async Task Requests_that_wait_for_each_other_time_out()
    {
        var never = new TaskCompletionSource();

        var error = await Assert.ThrowsAsync<InterleavingException>(() =>
            Interleaving.RunAsync(["A", "A"], Fast, ("A", () => Step("A1", work: () => never.Task, isBlocked: () => true))));

        Assert.Contains("still waiting in the database", error.Message);
    }

    [Fact]
    public async Task An_error_inside_a_request_reaches_the_caller()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Interleaving.RunAsync<string>(["B"], Fast,
                ("A", async () => { await Step("A1"); throw new InvalidOperationException("boom"); }),
                ("B", () => Steps("B1"))));

        Assert.Equal("boom", error.Message);
    }

    [Fact]
    public async Task Parallel_steps_inside_one_request_are_rejected()
    {
        var error = await Assert.ThrowsAsync<InterleavingException>(() =>
            Interleaving.RunAsync(["B"], Fast,
                ("A", async () => string.Join(' ', await Task.WhenAll(Step("A1"), Step("A2")))),
                ("B", () => Steps("B1"))));

        Assert.Contains("Parallel queries", error.Message);
    }

    [Fact]
    public async Task An_unknown_name_in_the_order_is_rejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Interleaving.RunAsync(["C"], Fast, ("A", () => Steps("A1"))));
    }

    private static async Task<string> Steps(params string[] names)
    {
        foreach (var name in names) await Step(name);
        return names[^1];
    }

    private static async Task<string> Step(string name, Func<Task>? work = null, Func<bool>? isBlocked = null)
    {
        var request = Scheduler.Current!;
        await request.BeginStepAsync(StepKind.Query, name, () => Task.FromResult(isBlocked?.Invoke() ?? false));
        if (work is not null) await work();
        request.EndStep();
        return name;
    }

    private static string Sql(Timeline timeline) => string.Join(' ', timeline.Select(s => s.Sql));
}
