namespace Interleave;

public static partial class Interleaving
{
    /// <inheritdoc cref="SearchAsync{TState, T}(Func{Task{TState}}, Func{TState, InterleavingResult{T}, Task{bool}}, SearchOptions, ValueTuple{string, Func{TState, Task{T}}}[])"/>
    public static Task<SearchResult<T>> SearchAsync<TState, T>(
        Func<Task<TState>> setup,
        Func<TState, InterleavingResult<T>, Task<bool>> rule,
        params (string Name, Func<TState, Task<T>> Run)[] requests) =>
        SearchAsync(setup, rule, new SearchOptions(), requests);

    /// <summary>
    /// Runs the requests in one order after another until the rule breaks or every order has been
    /// tried. Orders that interrupt a request the fewest times go first, so the first one that
    /// breaks the rule is usually easy to follow.
    /// </summary>
    /// <param name="setup">Creates fresh data for each order, such as a new gift card.</param>
    /// <param name="rule">Returns true if the outcome is acceptable.</param>
    /// <param name="options">Limits for the search and timing settings for each run.</param>
    /// <param name="requests">The requests to run together, each with a unique name.</param>
    /// <exception cref="InterleavingException">An order could not be followed, or a request threw.</exception>
    public static async Task<SearchResult<T>> SearchAsync<TState, T>(
        Func<Task<TState>> setup,
        Func<TState, InterleavingResult<T>, Task<bool>> rule,
        SearchOptions options,
        params (string Name, Func<TState, Task<T>> Run)[] requests)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxOrders, 1);

        var names = requests.Select(r => r.Name).ToArray();
        var toTry = new PriorityQueue<string[], (int Interruptions, int Added)>();
        var added = 0;
        toTry.Enqueue([], (0, added++));

        for (var tried = 1; ; tried++)
        {
            var start = toTry.Dequeue();
            var state = await setup().ConfigureAwait(false);

            InterleavingResult<T> run;
            IReadOnlyList<Scheduler.Step> steps;
            try
            {
                (run, steps) = await RunCoreAsync(start, options.Interleaving,
                    requests.Select(r => (r.Name, (Func<Task<T>>)(() => r.Run(state)))).ToArray()).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                throw new InterleavingException($"The search stopped at order [{string.Join(", ", start)}]: {e.Message}", e);
            }

            var schedule = new Schedule(names, steps);
            if (!await rule(state, run).ConfigureAwait(false))
                return new SearchResult<T>(tried, IsComplete: false, new Violation<T>(schedule.ShortestOrder(), run));

            // Everything before start.Length was branched when that beginning was first added.
            for (var turn = start.Length; turn < steps.Count; turn++)
                foreach (var other in schedule.Alternatives(turn))
                    toTry.Enqueue([.. schedule.Requests.Take(turn), other], (schedule.Interruptions(turn, other), added++));

            if (toTry.Count == 0) return new SearchResult<T>(tried, IsComplete: true, Violation: null);
            if (tried == options.MaxOrders) return new SearchResult<T>(tried, IsComplete: false, Violation: null);
        }
    }

    /// <summary>What one run did, and what it could have done instead.</summary>
    private sealed class Schedule(string[] names, IReadOnlyList<Scheduler.Step> steps)
    {
        public IEnumerable<string> Requests => steps.Select(s => s.Owner.Name);

        /// <summary>The other requests that could have taken this turn.</summary>
        public IEnumerable<string> Alternatives(int turn) =>
            names.Where(name => name != steps[turn].Owner.Name && CouldRun(name, turn));

        /// <summary>How often the order switches away from a request that could have continued.</summary>
        public int Interruptions(int turn, string last)
        {
            var count = 0;
            for (var i = 1; i <= turn; i++)
            {
                var previous = steps[i - 1].Owner.Name;
                if (previous != (i == turn ? last : steps[i].Owner.Name) && CouldRun(previous, i)) count++;
            }
            return count;
        }

        /// <summary>Drops the end of the order where <see cref="RunAsync{T}(IReadOnlyList{string}, ValueTuple{string, Func{Task{T}}}[])"/> would do the same by itself.</summary>
        public string[] ShortestOrder()
        {
            var length = steps.Count;
            while (length > 0 && names.First(name => CouldRun(name, length - 1)) == steps[length - 1].Owner.Name) length--;
            return Requests.Take(length).ToArray();
        }

        // A request with steps left is ready for its next one, unless it is stuck behind a lock.
        private bool CouldRun(string name, int turn) =>
            !steps[turn].BlockedRequests.Contains(name) && steps.Skip(turn).Any(s => s.Owner.Name == name);
    }
}

/// <summary>Limits for a search.</summary>
public sealed record SearchOptions
{
    /// <summary>Stops after this many orders. The number of orders grows quickly with each request and step.</summary>
    public int MaxOrders { get; init; } = 500;

    /// <summary>Timing settings for each run.</summary>
    public InterleavingOptions Interleaving { get; init; } = new();
}

/// <param name="OrdersTried">How many orders were run.</param>
/// <param name="IsComplete">Every order was tried and the rule always held.</param>
/// <param name="Violation">The order that broke the rule, or null if none was found.</param>
public sealed record SearchResult<T>(int OrdersTried, bool IsComplete, Violation<T>? Violation)
{
    public override string ToString() =>
        Violation is not null ? $"Order {OrdersTried} broke the rule.{Environment.NewLine}{Violation}"
        : IsComplete ? $"The rule held in all {OrdersTried} orders."
        : $"The rule held in {OrdersTried} orders, but there are more to try. Raise MaxOrders to continue.";
}

/// <param name="Order">Pass this to RunAsync to replay the problem.</param>
/// <param name="Run">The results and timeline of the run that broke the rule.</param>
public sealed record Violation<T>(IReadOnlyList<string> Order, InterleavingResult<T> Run)
{
    public override string ToString() =>
        $"Replay with order [{string.Join(", ", Order.Select(name => $"\"{name}\""))}]:{Environment.NewLine}{Run.Timeline}";
}
