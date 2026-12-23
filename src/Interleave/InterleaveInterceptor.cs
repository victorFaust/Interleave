using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Interleave;

/// <summary>
/// Add this to a DbContext so <see cref="Interleaving"/> can control its steps.
/// Outside a run it does nothing.
/// </summary>
public sealed class InterleaveInterceptor : DbCommandInterceptor, IDbTransactionInterceptor
{
    private static Task BeginAsync(StepKind kind, string? sql, DbConnection? connection, CancellationToken ct)
    {
        if (Scheduler.Current is not { } request) return Task.CompletedTask;
        if (connection is not NpgsqlConnection postgres)
            throw new InterleavingException("Interleave only supports PostgreSQL through Npgsql.");

        // The lock check gets its own connection, made now: by the time the check runs, the
        // request may have finished and disposed this one.
        var probe = (NpgsqlConnection)((ICloneable)postgres).Clone();
        var processId = postgres.ProcessID;
        return request.BeginStepAsync(kind, sql, () => IsBlockedAsync(probe, processId), ct);
    }

    private static void Begin(StepKind kind, string? sql, DbConnection? connection) =>
        BeginAsync(kind, sql, connection, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task<bool> IsBlockedAsync(NpgsqlConnection probe, int processId)
    {
        await probe.OpenAsync().ConfigureAwait(false);
        try
        {
            await using var command = new NpgsqlCommand("SELECT cardinality(pg_blocking_pids($1)) > 0", probe)
            {
                Parameters = { new() { Value = processId } }
            };
            return (bool)(await command.ExecuteScalarAsync().ConfigureAwait(false))!;
        }
        finally
        {
            await probe.CloseAsync().ConfigureAwait(false);
        }
    }

    private static void End(bool failed = false) => Scheduler.Current?.EndStep(failed);

    // Queries, before

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Begin(StepKind.Query, command.CommandText, command.Connection);
        return result;
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Begin(StepKind.Query, command.CommandText, command.Connection);
        return result;
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Begin(StepKind.Query, command.CommandText, command.Connection);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await BeginAsync(StepKind.Query, command.CommandText, command.Connection, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await BeginAsync(StepKind.Query, command.CommandText, command.Connection, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await BeginAsync(StepKind.Query, command.CommandText, command.Connection, cancellationToken).ConfigureAwait(false);
        return result;
    }

    // Queries, after

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        End();
        return result;
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        End();
        return result;
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        End();
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        End();
        return ValueTask.FromResult(result);
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        End();
        return ValueTask.FromResult(result);
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        End();
        return ValueTask.FromResult(result);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) => End(failed: true);

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData) => End(failed: true);

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        End(failed: true);
        return Task.CompletedTask;
    }

    public override Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        End(failed: true);
        return Task.CompletedTask;
    }

    // Transactions

    public InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        Begin(StepKind.Commit, null, transaction.Connection);
        return result;
    }

    public async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await BeginAsync(StepKind.Commit, null, transaction.Connection, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public InterceptionResult TransactionRollingBack(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        Begin(StepKind.Rollback, null, transaction.Connection);
        return result;
    }

    public async ValueTask<InterceptionResult> TransactionRollingBackAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await BeginAsync(StepKind.Rollback, null, transaction.Connection, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => End();

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => End();

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => End(failed: true);

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        End();
        return Task.CompletedTask;
    }

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        End();
        return Task.CompletedTask;
    }

    public Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        End(failed: true);
        return Task.CompletedTask;
    }
}
