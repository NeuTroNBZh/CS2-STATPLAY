using System.Data.Common;
using CS2Stats.Contracts;
using Microsoft.Extensions.Logging;

namespace CS2Stats.Plugin;

// Moves the captured events to the database, one flush at a time. While the database is unavailable the events stay in the
// capture buffer (bounded by Sync.MaxBufferedEvents) and the connection is retried with a growing delay.
public sealed class StatsFlusher(
    StatsCaptureService capture,
    Func<Task<IStatsWriter?>> connect,
    ILogger logger,
    Func<DateTime>? clock = null)
{
    private const int FirstRetrySeconds = 5;
    private const int MaxRetrySeconds = 120;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private IStatsWriter? _writer;
    private DateTime _retryAt = DateTime.MinValue;
    private int _retrySeconds = FirstRetrySeconds;

    // The saved batch, or null when nothing was saved. Skipped when another flush is running.
    public async Task<StatsBatch?> FlushAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return null;
        try
        {
            return _writer is null && _clock() < _retryAt ? null : await ConnectAndWriteAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Waits for the running flush, then saves what is left without waiting for the next retry.
    public async Task FlushLastAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ConnectAndWriteAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StatsBatch?> ConnectAndWriteAsync()
    {
        var batch = new StatsBatch();
        try
        {
            _writer ??= await connect().ConfigureAwait(false);
            if (_writer is null) return null;

            batch = capture.DrainBatch();
            if (batch.IsEmpty) return null;

            await _writer.WriteBatchAsync(batch, CancellationToken.None).ConfigureAwait(false);
            _retrySeconds = FirstRetrySeconds;
            return batch;
        }
        catch (DbException ex) when (IsRefusal(ex))
        {
            logger.LogError(ex, "[CS2Stats] Batch refused by the database and dropped.");
            return null;
        }
        catch (Exception ex)
        {
            capture.Requeue(batch);
            _writer = null;
            _retryAt = _clock().AddSeconds(_retrySeconds);
            logger.LogError(ex, "[CS2Stats] Error during flush, events kept. Next attempt in {Delay}s.", _retrySeconds);
            _retrySeconds = Math.Min(_retrySeconds * 2, MaxRetrySeconds);
            return null;
        }
    }

    // SQLSTATE classes 22 (invalid data) and 23 (constraint): the database works, the same batch would fail forever.
    private static bool IsRefusal(DbException ex) =>
        ex.SqlState is { } state && (state.StartsWith("22", StringComparison.Ordinal) || state.StartsWith("23", StringComparison.Ordinal));
}
