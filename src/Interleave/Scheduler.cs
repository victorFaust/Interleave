using System.Diagnostics;

namespace Interleave;

/// <summary>
/// Requests call <see cref="Participant.BeginStepAsync"/> before touching the database and wait there.
/// <see cref="DriveAsync"/> lets them through one step at a time.
/// </summary>
internal sealed class Scheduler
{
    private static readonly AsyncLocal<Participant?> CurrentParticipant = new();

    private readonly object _lock = new();
    private readonly IReadOnlyList<string> _order;
    private readonly InterleavingOptions _options;
    private readonly Participant[] _participants;
    private readonly List<Step> _started = [];
    private TaskCompletionSource _changed = NewSignal();
    private bool _closed;
    private InterleavingException? _failure;

    public Scheduler(IReadOnlyList<string> order, IReadOnlyList<string> names, InterleavingOptions options)
    {
        if (names.Count == 0) throw new ArgumentException("At least one request is needed.");
        if (names.Distinct().Count() != names.Count) throw new ArgumentException("Request names must be unique.");
        if (order.FirstOrDefault(name => !names.Contains(name)) is { } unknown)
            throw new ArgumentException($"The order mentions '{unknown}', which is not one of the requests.");

        _order = order;
        _options = options;
        _participants = names.Select(name => new Participant(this, name)).ToArray();
    }

    /// <summary>The request the calling code belongs to, or null outside a run.</summary>
    public static Participant? Current => CurrentParticipant.Value;

    public Timeline Timeline
    {
        get
        {
            lock (_lock)
                return new Timeline(_started
                    .Select(s => new TimelineStep(s.Owner.Name, s.Kind, s.Sql, s.Blocked, s.Failed)).ToArray());
        }
    }

    /// <summary>The steps in the order they started. Read this only after the run.</summary>
    public IReadOnlyList<Step> Steps => _started;

    /// <summary>Marks the calling async flow as this request until disposed.</summary>
    public IDisposable Enter(string name)
    {
        var participant = _participants.Single(p => p.Name == name);
        CurrentParticipant.Value = participant;
        return participant;
    }

    public async Task DriveAsync()
    {
        try
        {
            for (var turn = 0; turn < _order.Count; turn++)
            {
                var participant = _participants.Single(p => p.Name == _order[turn]);
                await WaitForStepAsync(participant, turn).ConfigureAwait(false);
                await SettleAsync().ConfigureAwait(false);
                await RunStepAsync(participant).ConfigureAwait(false);
            }

            await FinishOneAtATimeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            var failure = e as InterleavingException ?? new InterleavingException("Could not control the run: " + e.Message, e);
            lock (_lock)
            {
                _failure = failure;
                foreach (var p in _participants) p.Waiting?.Turn.TrySetException(failure);
            }
            throw failure;
        }
        finally
        {
            lock (_lock) _closed = true;
        }
    }

    private async Task WaitForStepAsync(Participant participant, int turn)
    {
        if (!await WaitUntilAsync(() => participant.Waiting is not null || participant.Finished, _options.StepTimeout).ConfigureAwait(false))
            throw Error(participant.Running is not null
                ? $"Turn {turn + 1} belongs to '{participant.Name}', but its previous step is still waiting in the database, probably for a lock."
                : $"Turn {turn + 1} belongs to '{participant.Name}', but it did not reach its next step in time.");

        if (participant.Waiting is null)
            throw Error($"Turn {turn + 1} belongs to '{participant.Name}', but it had already finished after {participant.Steps} step(s)."
                + (participant.Steps == 0
                    ? " Check that InterleaveInterceptor is added to the DbContext and, with TestServer, that PreserveExecutionContext is true."
                    : ""));
    }

    private async Task FinishOneAtATimeAsync()
    {
        while (true)
        {
            // Skip a request that is stuck behind a lock: whoever holds the lock has to go first.
            Participant? next = null;
            var ready = await WaitUntilAsync(() =>
            {
                next = _participants.FirstOrDefault(p => !p.Finished && p.Running is null);
                return next is null ? _participants.All(p => p.Finished) : next.Waiting is not null;
            }, _options.StepTimeout).ConfigureAwait(false);

            if (!ready)
                throw Error($"{string.Join(" and ", _participants.Where(p => !p.Finished).Select(p => $"'{p.Name}'"))} did not finish in time.");
            if (next is null) return;

            await SettleAsync().ConfigureAwait(false);
            await RunStepAsync(next).ConfigureAwait(false);
        }
    }

    private async Task RunStepAsync(Participant participant)
    {
        Step step;
        lock (_lock)
        {
            step = participant.Waiting!;
            step.BlockedRequests = _participants.Where(p => p.Running is not null).Select(p => p.Name).ToArray();
            participant.Waiting = null;
            participant.Running = step;
            participant.Steps++;
            _started.Add(step);
        }
        step.Turn.TrySetResult();

        if (!await FinishesAsync(step).ConfigureAwait(false))
            lock (_lock) step.Blocked = true;
    }

    /// <summary>
    /// Lets steps that are no longer blocked land before the next turn, so the outcome does not
    /// depend on whether they or the next step are faster.
    /// </summary>
    private async Task SettleAsync()
    {
        Step[] running;
        lock (_lock) running = _participants.Select(p => p.Running).OfType<Step>().ToArray();
        foreach (var step in running) await FinishesAsync(step).ConfigureAwait(false);
    }

    /// <summary>Waits for the step to finish. Returns false if it is waiting for a lock.</summary>
    private async Task<bool> FinishesAsync(Step step)
    {
        var clock = Stopwatch.StartNew();
        while (!await WaitUntilAsync(() => step.Owner.Running != step, _options.LockCheckInterval).ConfigureAwait(false))
        {
            try
            {
                if (await step.IsBlockedAsync().ConfigureAwait(false)) return false;
            }
            catch (Exception) when (HasFinished(step))
            {
                // The step ended while it was being checked, so the failed check does not matter.
            }
            if (clock.Elapsed > _options.StepTimeout)
                throw Error($"A step of '{step.Owner.Name}' did not finish in time, and it is not waiting for a lock.");
        }
        return true;
    }

    private bool HasFinished(Step step)
    {
        lock (_lock) return step.Owner.Running != step;
    }

    private async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (condition()) return true;
                changed = _changed.Task;
            }

            var left = timeout - clock.Elapsed;
            if (left <= TimeSpan.Zero) return false;
            await Task.WhenAny(changed, Task.Delay(left)).ConfigureAwait(false);
        }
    }

    // Call while holding the lock.
    private void SignalChange()
    {
        var changed = _changed;
        _changed = NewSignal();
        changed.SetResult();
    }

    private InterleavingException Error(string message) =>
        new($"{message}{Environment.NewLine}Steps so far:{Environment.NewLine}{Timeline}");

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal sealed class Participant(Scheduler scheduler, string name) : IDisposable
    {
        public string Name => name;
        public int Steps { get; set; }
        public bool Finished { get; private set; }
        public Step? Waiting { get; set; }
        public Step? Running { get; set; }

        /// <summary>Completes when it is this request's turn.</summary>
        public async Task BeginStepAsync(StepKind kind, string? sql, Func<Task<bool>> isBlocked, CancellationToken ct = default)
        {
            Step step;
            lock (scheduler._lock)
            {
                if (scheduler._failure is { } failure) throw failure;
                if (scheduler._closed || Finished) return; // Work that outlived its request.
                if (Waiting is not null || Running is not null)
                    throw new InterleavingException($"'{name}' started a step while its previous one was still running. Parallel queries inside one request are not supported.");

                Waiting = step = new Step(this, kind, sql, isBlocked);
                scheduler.SignalChange();
            }

            try
            {
                await step.Turn.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                lock (scheduler._lock)
                {
                    if (Waiting == step) Waiting = null;
                    if (Running == step) { step.Failed = true; Running = null; }
                    scheduler.SignalChange();
                }
                throw;
            }
        }

        public void EndStep(bool failed = false)
        {
            lock (scheduler._lock)
            {
                if (Running is null) return;
                Running.Failed = failed;
                Running = null;
                scheduler.SignalChange();
            }
        }

        public void Dispose()
        {
            lock (scheduler._lock)
            {
                Finished = true;
                Running = null;
                scheduler.SignalChange();
            }
        }
    }

    internal sealed class Step(Participant owner, StepKind kind, string? sql, Func<Task<bool>> isBlocked)
    {
        public Participant Owner => owner;
        public StepKind Kind => kind;
        public string? Sql => sql;
        public Task<bool> IsBlockedAsync() => isBlocked();
        public TaskCompletionSource Turn { get; } = NewSignal();
        public bool Blocked { get; set; }

        /// <summary>Requests that were stuck behind a lock when this step started.</summary>
        public IReadOnlyList<string> BlockedRequests { get; set; } = [];
        public bool Failed { get; set; }
    }
}
