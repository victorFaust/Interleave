using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GiftCardShop.Tests;

/// <summary>
/// Once armed, holds each request after it reads a gift card until two requests
/// have done so. This forces the read-read-write-write ordering every time.
/// This is the seed of the Interleave library, which will search for such orderings.
/// </summary>
public class ReadBarrier : DbCommandInterceptor
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly TaskCompletionSource _bothHaveRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _armed;
    private int _reads;

    public int Reads => _reads;

    public void Arm() => _armed = true;

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
    {
        if (_armed && IsGiftCardRead(command.CommandText))
        {
            if (Interlocked.Increment(ref _reads) == 2)
            {
                _armed = false;
                _bothHaveRead.SetResult();
            }

            // Fails the test if the second request never arrives.
            await _bothHaveRead.Task.WaitAsync(Timeout, ct);
        }

        return result;
    }

    private static bool IsGiftCardRead(string sql) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && sql.Contains("FROM \"GiftCards\"");
}
