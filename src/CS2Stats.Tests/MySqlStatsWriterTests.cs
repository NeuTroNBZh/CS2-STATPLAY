using CS2Stats.Contracts;
using CS2Stats.Plugin;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;

namespace CS2Stats.Tests;

// Need a disposable MySQL: CSSTAT_MYSQL_TEST="Server=127.0.0.1;Port=3306;User ID=root;Password=...". Skipped without it.
public sealed class MySqlFactAttribute : FactAttribute
{
    public MySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CSSTAT_MYSQL_TEST")))
            Skip = "CSSTAT_MYSQL_TEST is not set";
    }
}

public sealed class MySqlStatsWriterTests : IAsyncLifetime
{
    private const ulong Alice = 76561198000000001UL;
    private static readonly DateTime Start = new(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);

    private readonly string _database = $"csstat_test_{Guid.NewGuid():N}";
    private readonly string _server = Environment.GetEnvironmentVariable("CSSTAT_MYSQL_TEST") ?? "";

    public async Task InitializeAsync()
    {
        if (_server.Length > 0)
            await new DatabaseInitializationService(_server, _database, NullLogger.Instance).InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        if (_server.Length > 0)
            await ScalarAsync($"DROP DATABASE `{_database}`");
    }

    private MySqlStatsWriter Writer(string serverName)
    {
        var cs = new MySqlConnectionStringBuilder(_server);
        return new MySqlStatsWriter(
            new MySqlSettings { Host = cs.Server, Port = (int)cs.Port, Database = _database, Username = cs.UserID, Password = cs.Password, SslRequired = false },
            NullLogger.Instance, serverName);
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new MySqlConnection(new MySqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static void AddMap(StatsBatch batch, string map, DateTime at, int rounds)
    {
        batch.MapStarted.Add(new MapStarted(map, at));
        for (var i = 1; i <= rounds; i++)
        {
            batch.RoundStarted.Add(new RoundStarted(map, i, at.AddMinutes(i), null, null, null));
            batch.RoundEnded.Add(new RoundEnded(map, i, at.AddMinutes(i).AddSeconds(40), 1, "", 2, 40, 2));
        }
    }

    [MySqlFact]
    public async Task SameMapPlayedAgain_KeepsEveryRound_AndClosesThePreviousSession()
    {
        var writer = Writer("A");
        foreach (var at in new[] { Start, Start.AddHours(1) })
        {
            var batch = new StatsBatch();
            AddMap(batch, "de_mirage", at, 3);
            await writer.WriteBatchAsync(batch, CancellationToken.None);
        }
        Assert.Equal(6, await ScalarAsync("SELECT COUNT(*) FROM rounds WHERE ended_at_utc IS NOT NULL"));
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM map_sessions"));
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM map_sessions WHERE ended_at_utc = '2026-12-01 20:03:40'"));
    }

    [MySqlFact]
    public async Task SameMapTwiceInOneBatch_AttachesTheEventsByTime()
    {
        var batch = new StatsBatch();
        AddMap(batch, "de_mirage", Start, 2);
        AddMap(batch, "de_mirage", Start.AddMinutes(10), 2);
        batch.PresenceSnapshots.Add(new PresenceSnapshot(Start.AddMinutes(9), "de_mirage", 0, []));
        await Writer("A").WriteBatchAsync(batch, CancellationToken.None);
        Assert.Equal(4, await ScalarAsync("SELECT COUNT(*) FROM rounds"));
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM map_sessions"));
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM presence_snapshots WHERE map_session_id = (SELECT MIN(map_session_id) FROM map_sessions)"));
    }

    [MySqlFact]
    public async Task TwoServersOnTheSameMap_AreNotMixed()
    {
        foreach (var server in new[] { "A", "B" })
        {
            var batch = new StatsBatch();
            AddMap(batch, "de_mirage", Start, 3);
            batch.SessionOpened.Add(new PlayerSessionOpened(Alice, Start.AddSeconds(5), "de_mirage", null, "Alice"));
            batch.SessionClosed.Add(new PlayerSessionClosed(Alice, Start.AddMinutes(5), "left", null));
            await Writer(server).WriteBatchAsync(batch, CancellationToken.None);
        }
        Assert.Equal(6, await ScalarAsync("SELECT COUNT(*) FROM rounds"));
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(DISTINCT server_id) FROM map_sessions WHERE ended_at_utc IS NULL"));
    }
}
