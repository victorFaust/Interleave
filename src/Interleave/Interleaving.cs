namespace Interleave;

/// <summary>Runs requests together while controlling the order of their database steps.</summary>
public static partial class Interleaving
{
    /// <inheritdoc cref="RunAsync{T}(IReadOnlyList{string}, InterleavingOptions, ValueTuple{string, Func{Task{T}}}[])"/>
    public static Task<InterleavingResult<T>> RunAsync<T>(
        IReadOnlyList<string> order, params (string Name, Func<Task<T>> Run)[] requests) =>
        RunAsync(order, new InterleavingOptions(), requests);

    /// <summary>
    /// Runs every request at once. Each name in <paramref name="order"/> lets that request take
    /// one step: a query, a commit or a rollback. When the order runs out, the requests finish
    /// one at a time, in the order they were passed in.
    /// </summary>
    /// <exception cref="InterleavingException">The order could not be followed.</exception>
    public static async Task<InterleavingResult<T>> RunAsync<T>(
        IReadOnlyList<string> order, InterleavingOptions options, params (string Name, Func<Task<T>> Run)[] requests) =>
        (await RunCoreAsync(order, options, requests).ConfigureAwait(false)).Result;

    private static async Task<(InterleavingResult<T> Result, IReadOnlyList<Scheduler.Step> Steps)> RunCoreAsync<T>(
        IReadOnlyList<string> order, InterleavingOptions options, (string Name, Func<Task<T>> Run)[] requests)
    {
        var scheduler = new Scheduler(order, requests.Select(r => r.Name).ToArray(), options);

        var tasks = requests.Select(r => Task.Run(async () =>
        {
            using (scheduler.Enter(r.Name))
                return await r.Run().ConfigureAwait(false);
        })).ToArray();
        var all = Task.WhenAll(tasks);

        try
        {
            await scheduler.DriveAsync().ConfigureAwait(false);
        }
        catch (InterleavingException)
        {
            // Waiting steps have been released with this error. Give the requests a chance to
            // unwind so they do not hold locks, then report why the order failed.
            await Task.WhenAny(all, Task.Delay(options.StepTimeout)).ConfigureAwait(false);
            _ = all.ContinueWith(t => t.Exception, TaskScheduler.Default);
            throw;
        }

        return (new InterleavingResult<T>(await all.ConfigureAwait(false), scheduler.Timeline), scheduler.Steps);
    }
}

/// <summary>Timing settings for a run.</summary>
public sealed record InterleavingOptions
{
    /// <summary>
    /// How often to ask PostgreSQL whether a running step is waiting for a lock. Only a step
    /// that is really blocked gives up its turn; a slow one is waited for.
    /// </summary>
    public TimeSpan LockCheckInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>How long a step may take, or a request may take to reach its next step.</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <param name="Results">What each request returned, in the order the requests were passed in.</param>
/// <param name="Timeline">Every step, in the order it was started.</param>
public sealed record InterleavingResult<T>(IReadOnlyList<T> Results, Timeline Timeline);

/// <summary>The order could not be followed, or a search could not continue.</summary>
public sealed class InterleavingException(string message, Exception? inner = null) : Exception(message, inner);
