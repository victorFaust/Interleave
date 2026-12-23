using System.Collections;

namespace Interleave;

/// <summary>What a step did: ran a query, or committed or rolled back a transaction.</summary>
public enum StepKind { Query, Commit, Rollback }

/// <param name="Request">The request that took the step.</param>
/// <param name="Kind">Whether the step was a query, a commit or a rollback.</param>
/// <param name="Sql">The command text, or null for a commit or rollback.</param>
/// <param name="Blocked">The step waited for a lock, so another request went ahead.</param>
/// <param name="Failed">The database reported an error or the step was cancelled.</param>
public sealed record TimelineStep(string Request, StepKind Kind, string? Sql, bool Blocked, bool Failed)
{
    public override string ToString()
    {
        var what = Sql is null ? Kind.ToString().ToUpperInvariant() : string.Join(' ', Sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return $"{Request}: {what}{(Blocked ? " [blocked]" : "")}{(Failed ? " [failed]" : "")}";
    }
}

/// <summary>The steps of a run. <see cref="ToString"/> prints one numbered line per step.</summary>
public sealed class Timeline(IReadOnlyList<TimelineStep> steps) : IReadOnlyList<TimelineStep>
{
    public int Count => steps.Count;
    public TimelineStep this[int index] => steps[index];
    public IEnumerator<TimelineStep> GetEnumerator() => steps.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() =>
        string.Join(Environment.NewLine, steps.Select((step, i) => $"{i + 1}. {step}"));
}
