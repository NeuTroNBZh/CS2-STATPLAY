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
    private static readonly TimeSpan UnloadTimeout = TimeSpan.FromSeconds(5);

    private StatsCaptureService _capture = null!;
    private StatsFlusher _flusher = null!;
    private AggregationService? _aggregationService;
    private StatsCommandService? _statsCommands;
    private MilestoneWebhookService? _milestoneWebhook;
    private int _flushIntervalSeconds = 15;
    private int _presenceIntervalSeconds = 10;
    private volatile bool _writerDisabledDueToDbAuth;

    public override string ModuleName => "CS2 Stats";
    public override string ModuleVersion => typeof(CS2StatsPlugin).Assembly.GetName().Version?.ToString(3) ?? "unknown";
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

            Logger.LogError(
                "[CS2Stats] Packaged placeholder MySQL config is still active. Edit addons/counterstrikesharp/configs/plugins/CS2Stats/CS2Stats.json with real credentials, then restart the plugin/server. " +
                "Current target={Host}:{Port}/{Database} user={User}",
                Config.MySql.Host,
                Config.MySql.Port,
                Config.MySql.Database,
                Config.MySql.Username);
        }

        _capture = new StatsCaptureService(null, Config.Modules, Config.Sync);
        _milestoneWebhook = new MilestoneWebhookService(Config.Webhook, Config.Server.Name, Logger);
        _flusher = new StatsFlusher(_capture, ConnectAsync, Logger);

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

        RegisterEventHandler<EventPlayerHurt>((@event, _) =>
        {
            _capture.OnPlayerHurt(@event);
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

        // Off the game thread. The first flush connects to the database.
        _ = Task.Run(FlushAsync);
        AddTimer(_flushIntervalSeconds, () => _ = Task.Run(FlushAsync), TimerFlags.REPEAT);
        AddTimer(_presenceIntervalSeconds, () => _capture.CapturePresenceSnapshot(), TimerFlags.REPEAT);

        Logger.LogInformation("CS2Stats plugin loaded with flush interval={Flush}s presence interval={Presence}s",
            _flushIntervalSeconds,
            _presenceIntervalSeconds);
    }

    public override void Unload(bool hotReload)
    {
        if (_writerDisabledDueToDbAuth) return;
        if (!Task.Run(_flusher.FlushLastAsync).Wait(UnloadTimeout))
            Logger.LogWarning("[CS2Stats] Last events not saved: the database did not answer before the plugin stopped.");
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
        try
        {
            if (_writerDisabledDueToDbAuth) return;
            var saved = await _flusher.FlushAsync().ConfigureAwait(false);
            if (saved is null) return;

            if (_milestoneWebhook != null)
                await _milestoneWebhook.ProcessBatchAsync(saved, CancellationToken.None).ConfigureAwait(false);

            if (_aggregationService != null)
                await _aggregationService.RefreshAllStatsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[CS2Stats] Error after a flush.");
        }
    }

    // Null when the credentials are refused: the writer stays disabled until the config is fixed.
    private async Task<IStatsWriter?> ConnectAsync()
    {
        await InitializeDatabaseAsync().ConfigureAwait(false);
        if (_writerDisabledDueToDbAuth) return null;

        var cs = BuildConnectionString(includeDatabase: true);
        _aggregationService ??= new AggregationService(cs, Logger);
        _statsCommands ??= new StatsCommandService(cs, Logger);
        return BuildWriter();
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
