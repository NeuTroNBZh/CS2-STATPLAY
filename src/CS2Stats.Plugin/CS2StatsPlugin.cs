using System;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;

namespace CS2Stats.Plugin;

[MinimumApiVersion(80)]
public sealed class CS2StatsPlugin : BasePlugin, IPluginConfig<PluginConfig>
{
    private readonly SemaphoreSlim _flushGate = new(1, 1);

    private StatsCaptureService _capture = null!;
    private volatile IStatsWriter _writer = null!;
    private AggregationService? _aggregationService;
    private StatsCommandService? _statsCommands;
    private MilestoneWebhookService? _milestoneWebhook;
    private int _flushIntervalSeconds = 15;
    private int _presenceIntervalSeconds = 10;
    private volatile bool _writerDisabledDueToDbAuth;

    private DateTime _reconnectAfter = DateTime.MinValue;
    private int _reconnectDelaySeconds = 5;
    private bool _pendingReconnect;

    public override string ModuleName => "CS2 Stats";
    public override string ModuleVersion => "1.1.2";
    public override string ModuleAuthor => "NeuTroNBZh";
    public override string ModuleDescription => "Capture and persist CS2 server/player stats.";

    public PluginConfig Config { get; set; } = new();

    public void OnConfigParsed(PluginConfig config)
    {
        Config = config;
        _flushIntervalSeconds = Math.Max(1, config.Sync.FlushIntervalSeconds);
        _presenceIntervalSeconds = Math.Max(1, config.Sync.PresenceSnapshotIntervalSeconds);
    }

    public override void Load(bool hotReload)
    {
        Logger.LogInformation(
            "[CS2Stats] Plugin startup with MySQL target {Host}:{Port}/{Database} (SSL required: {SslRequired})",
            Config.MySql.Host,
            Config.MySql.Port,
            Config.MySql.Database,
            Config.MySql.SslRequired);

        if (MySqlConfigGuard.IsPackagedPlaceholder(Config.MySql))
        {
            _writerDisabledDueToDbAuth = true;
            _writer = new NoOpStatsWriter(Logger);

            Logger.LogError(
                "[CS2Stats] Packaged placeholder MySQL config is still active. Edit addons/counterstrikesharp/configs/plugins/CS2Stats/CS2Stats.json with real credentials, then restart the plugin/server. " +
                "Current target={Host}:{Port}/{Database} user={User}",
                Config.MySql.Host,
                Config.MySql.Port,
                Config.MySql.Database,
                Config.MySql.Username);
        }
        else
        {
            // Start as NoOp — upgraded to MySqlStatsWriter after DB init completes
            _writer = new NoOpStatsWriter(Logger);
            _ = InitializeAndEnableWriterAsync();
        }

        _capture = new StatsCaptureService(null, Config.Modules, Config.Sync);

        RegisterListener<Listeners.OnMapStart>(OnMapStart);

        // Loaded while a map is running: rounds are counted from 1 again, so they need their own map session.
        if (StatsCaptureService.TryGetMapNameSafely() is { Length: > 0 } runningMap)
            _capture.OnMapStart(runningMap);

        RegisterEventHandler<EventRoundStart>((@event, _) =>
        {
            _capture.OnRoundStart(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventRoundEnd>((@event, _) =>
        {
            _capture.OnRoundEnd(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventPlayerConnectFull>((@event, _) =>
        {
            _capture.OnPlayerConnectFull(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventPlayerDisconnect>((@event, _) =>
        {
            _capture.OnPlayerDisconnect(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventPlayerDeath>((@event, _) =>
        {
            _capture.OnPlayerDeath(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventWeaponFire>((@event, _) =>
        {
            _capture.OnWeaponFire(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventBombPlanted>((@event, _) =>
        {
            _capture.OnBombPlanted(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventBombDefused>((@event, _) =>
        {
            _capture.OnBombDefused(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventRoundMvp>((@event, _) =>
        {
            _capture.OnRoundMvp(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventHegrenadeDetonate>((@event, _) =>
        {
            _capture.OnHegrenadeDetonate(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventFlashbangDetonate>((@event, _) =>
        {
            _capture.OnFlashbangDetonate(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventSmokegrenadeDetonate>((@event, _) =>
        {
            _capture.OnSmokeGrenadeDetonate(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventMolotovDetonate>((@event, _) =>
        {
            _capture.OnMolotovDetonate(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventHostageRescued>((@event, _) =>
        {
            _capture.OnHostageRescued(@event);
            return HookResult.Continue;
        });

        RegisterEventHandler<EventHostageKilled>((@event, _) =>
        {
            _capture.OnHostageKilled(@event);
            return HookResult.Continue;
        });

        AddCommand("css_stats", "Affiche les stats d'un joueur", OnStatsCommand);
        AddCommand("css_rank", "Affiche ton classement", OnRankCommand);
        AddCommand("css_top", "Affiche le top 5", OnTopCommand);

        AddTimer(_flushIntervalSeconds, () => _ = FlushAsync(), TimerFlags.REPEAT);
        AddTimer(_presenceIntervalSeconds, () => _capture.CapturePresenceSnapshot(), TimerFlags.REPEAT);

        Logger.LogInformation("CS2Stats plugin loaded with flush interval={Flush}s presence interval={Presence}s",
            _flushIntervalSeconds,
            _presenceIntervalSeconds);
    }

    public override void Unload(bool hotReload)
    {
        _ = FlushAsync();
    }

    private void OnMapStart(string mapName)
    {
        _capture.OnMapStart(mapName);
    }

    private void OnStatsCommand(CCSPlayerController? player, CounterStrikeSharp.API.Modules.Commands.CommandInfo info)
    {
        if (player == null) return;
        if (_statsCommands == null)
        {
            player.PrintToChat($" {CounterStrikeSharp.API.Modules.Utils.ChatColors.Red}[CS2Stats] Base de données non disponible.");
            return;
        }

        CCSPlayerController target = player;
        if (info.ArgCount > 1)
        {
            var search = info.GetArg(1);
            var match = CounterStrikeSharp.API.Utilities.GetPlayers()
                .Find(p => p.PlayerName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);
            if (match == null)
            {
                player.PrintToChat($" {CounterStrikeSharp.API.Modules.Utils.ChatColors.Grey}[CS2Stats] Joueur '{search}' introuvable.");
                return;
            }
            target = match;
        }

        _ = _statsCommands.ShowStatsAsync(player, target);
    }

    private void OnRankCommand(CCSPlayerController? player, CounterStrikeSharp.API.Modules.Commands.CommandInfo info)
    {
        if (player == null) return;
        if (_statsCommands == null)
        {
            player.PrintToChat($" {CounterStrikeSharp.API.Modules.Utils.ChatColors.Red}[CS2Stats] Base de données non disponible.");
            return;
        }
        _ = _statsCommands.ShowRankAsync(player);
    }

    private void OnTopCommand(CCSPlayerController? player, CounterStrikeSharp.API.Modules.Commands.CommandInfo info)
    {
        if (player == null) return;
        if (_statsCommands == null)
        {
            player.PrintToChat($" {CounterStrikeSharp.API.Modules.Utils.ChatColors.Red}[CS2Stats] Base de données non disponible.");
            return;
        }
        _ = _statsCommands.ShowTopAsync(player);
    }

    private async Task FlushAsync()
    {
        if (_writerDisabledDueToDbAuth) return;

        if (!await _flushGate.WaitAsync(0).ConfigureAwait(false)) return;

        try
        {
            if (_pendingReconnect && DateTime.UtcNow >= _reconnectAfter)
            {
                Logger.LogInformation("[CS2Stats] Attempting MySQL reconnect after backoff...");
                await InitializeAndEnableWriterAsync().ConfigureAwait(false);
                if (!_pendingReconnect)
                    Logger.LogInformation("[CS2Stats] MySQL reconnect successful.");
            }

            var batch = _capture.DrainBatch();
            if (batch.IsEmpty) return;

            await _writer.WriteBatchAsync(batch, CancellationToken.None).ConfigureAwait(false);

            if (_pendingReconnect)
            {
                _pendingReconnect = false;
                _reconnectDelaySeconds = 5;
            }

            if (_milestoneWebhook != null)
                _ = _milestoneWebhook.ProcessBatchAsync(batch, CancellationToken.None);

            if (_aggregationService != null)
                _ = _aggregationService.RefreshAllStatsAsync(CancellationToken.None);
        }
        catch (MySqlException ex) when (ex.Number == 1045)
        {
            _writerDisabledDueToDbAuth = true;
            _writer = new NoOpStatsWriter(Logger);

            Logger.LogError(ex,
                "[CS2Stats] MySQL authentication failed during flush. Disabling MySQL writer for this runtime to avoid repeated errors. " +
                "Update config credentials and restart plugin/server. Target={Host}:{Port}/{Database} user={User}",
                Config.MySql.Host,
                Config.MySql.Port,
                Config.MySql.Database,
                Config.MySql.Username);
        }
        catch (Exception ex)
        {
            _pendingReconnect = true;
            _reconnectAfter = DateTime.UtcNow.AddSeconds(_reconnectDelaySeconds);
            _writer = new NoOpStatsWriter(Logger);

            Logger.LogError(ex,
                "[CS2Stats] Error during flush. Will retry reconnect in {Delay}s.",
                _reconnectDelaySeconds);

            _reconnectDelaySeconds = Math.Min(_reconnectDelaySeconds * 2, 120);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private async Task InitializeAndEnableWriterAsync()
    {
        await InitializeDatabaseAsync().ConfigureAwait(false);
        if (!_writerDisabledDueToDbAuth)
        {
            _writer = BuildWriter();
            var cs = BuildConnectionString(includeDatabase: true);
            _aggregationService = new AggregationService(cs, Logger);
            _statsCommands = new StatsCommandService(cs, Logger);
            _milestoneWebhook = new MilestoneWebhookService(Config.Webhook, Config.Server.Name, Logger);
            _pendingReconnect = false;
            _reconnectDelaySeconds = 5;
        }
    }

    private async Task InitializeDatabaseAsync()
    {
        try
        {
            if (MySqlConfigGuard.IsPackagedPlaceholder(Config.MySql))
            {
                Logger.LogWarning("[CS2Stats] Database auto-init skipped because the packaged placeholder MySQL config is still active.");
                return;
            }

            if (string.IsNullOrWhiteSpace(Config.MySql.Host) || string.IsNullOrWhiteSpace(Config.MySql.Database))
            {
                Logger.LogWarning("[CS2Stats] MySQL config incomplete, database auto-init skipped.");
                return;
            }

            var connectionString = BuildConnectionString(includeDatabase: false);
            var initService = new DatabaseInitializationService(connectionString, Config.MySql.Database, Logger);
            await initService.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (MySqlException ex) when (ex.Number == 1045)
        {
            _writerDisabledDueToDbAuth = true;
            _writer = new NoOpStatsWriter(Logger);

            Logger.LogError(ex,
                "[CS2Stats] MySQL authentication failed during database initialization. " +
                "Set valid credentials in plugin config then restart. Target={Host}:{Port}/{Database} user={User}",
                Config.MySql.Host,
                Config.MySql.Port,
                Config.MySql.Database,
                Config.MySql.Username);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[CS2Stats] Database initialization failed, plugin will try to persist anyway.");
        }
    }

    private IStatsWriter BuildWriter()
    {
        try
        {
            if (MySqlConfigGuard.IsPackagedPlaceholder(Config.MySql))
            {
                Logger.LogWarning("[CS2Stats] Using no-op writer because the packaged placeholder MySQL config is still active.");
                return new NoOpStatsWriter(Logger);
            }

            if (string.IsNullOrWhiteSpace(Config.MySql.Host) || string.IsNullOrWhiteSpace(Config.MySql.Database))
            {
                Logger.LogWarning("MySQL config is incomplete, fallback to no-op writer.");
                return new NoOpStatsWriter(Logger);
            }

            return new MySqlStatsWriter(Config.MySql, Logger, Config.Server.Name);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to initialize MySQL writer, fallback to no-op writer.");
            return new NoOpStatsWriter(Logger);
        }
    }

    private string BuildConnectionString(bool includeDatabase)
    {
        var builder = new MySqlConnector.MySqlConnectionStringBuilder
        {
            Server = Config.MySql.Host,
            Port = (uint)Config.MySql.Port,
            UserID = Config.MySql.Username,
            Password = Config.MySql.Password,
            SslMode = Config.MySql.SslRequired
                ? MySqlConnector.MySqlSslMode.Required
                : MySqlConnector.MySqlSslMode.None,
            AllowUserVariables = true,
            ConnectionTimeout = 15,
            DefaultCommandTimeout = 30
        };
        if (includeDatabase)
            builder.Database = Config.MySql.Database;
        return builder.ConnectionString;
    }
}
