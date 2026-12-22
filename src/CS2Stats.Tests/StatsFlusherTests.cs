using System.Data.Common;
using CS2Stats.Contracts;
using CS2Stats.Plugin;
using Microsoft.Extensions.Logging.Abstractions;

namespace CS2Stats.Tests;

public class StatsFlusherTests
{
    private readonly StatsCaptureService _capture = new("de_mirage");
    private readonly FakeWriter _writer = new();
    private DateTime _now = new(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);
    private int _connections;

    private StatsFlusher Flusher(bool disabled = false) => new(
        _capture,
        () =>
        {
            _connections++;
            return Task.FromResult<IStatsWriter?>(disabled ? null : _writer);
        },
        NullLogger.Instance,
        () => _now);

    [Fact]
    public async Task Outage_KeepsTheEvents_AndSavesThemInOrderWhenItEnds()
    {
        var flusher = Flusher();
        _writer.Error = new InvalidOperationException("database down");
        _capture.OnMapStart("de_mirage");
        Assert.Null(await flusher.FlushAsync());
        _capture.OnMapStart("de_nuke");
        _writer.Error = null;
        Assert.Null(await flusher.FlushAsync());
        Assert.Equal(1, _connections);
        _now = _now.AddSeconds(5);
        Assert.NotNull(await flusher.FlushAsync());
        Assert.Equal(2, _connections);
        Assert.Equal(new[] { "de_mirage", "de_nuke" }, Assert.Single(_writer.Written).MapStarted.Select(m => m.MapName));
    }

    [Fact]
    public async Task RefusedBatch_IsDropped_WithoutBlockingTheNextOnes()
    {
        var flusher = Flusher();
        _writer.Error = new RefusedException();
        _capture.OnMapStart("de_mirage");
        await flusher.FlushAsync();
        _writer.Error = null;
        _capture.OnMapStart("de_nuke");
        await flusher.FlushAsync();
        Assert.Equal("de_nuke", Assert.Single(Assert.Single(_writer.Written).MapStarted).MapName);
    }

    [Fact]
    public async Task LastFlush_DoesNotWaitForTheRetryDelay()
    {
        var flusher = Flusher();
        _writer.Error = new InvalidOperationException("database down");
        _capture.OnMapStart("de_mirage");
        await flusher.FlushAsync();
        _writer.Error = null;
        await flusher.FlushLastAsync();
        Assert.Single(_writer.Written);
    }

    [Fact]
    public async Task WithoutWriter_NothingIsDrained()
    {
        _capture.OnMapStart("de_mirage");
        Assert.Null(await Flusher(disabled: true).FlushAsync());
        Assert.False(_capture.DrainBatch().IsEmpty);
    }

    private sealed class FakeWriter : IStatsWriter
    {
        public Exception? Error { get; set; }

        public List<StatsBatch> Written { get; } = [];

        public Task WriteBatchAsync(StatsBatch batch, CancellationToken cancellationToken)
        {
            if (Error is not null) return Task.FromException(Error);
            Written.Add(batch);
            return Task.CompletedTask;
        }
    }

    private sealed class RefusedException : DbException
    {
        public override string? SqlState => "22001";
    }
}
