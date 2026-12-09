using Discord.WebSocket;
using Lavalink4NET;
using Lavalink4NET.Events;
using Lavalink4NET.Events.Players;
using Lavalink4NET.Extensions;
using Lavalink4NET.InactivityTracking;
using Lavalink4NET.InactivityTracking.Events;
using Lavalink4NET.InactivityTracking.Extensions;
using Lavalink4NET.InactivityTracking.Trackers.Users;
using Lavalink4NET.Players.Queued;
using Lavalink4NET.Tracks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using sblngavnav6.Common;
using sblngavnav6.Core;
using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Text.Json;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    public sealed class Audio8Runtime : IAsyncDisposable
    {
        private readonly DiscordSocketClient _client;
        private readonly IAudioService _audio;
        private readonly IInactivityTrackingService _inactivity;
        private readonly Audio8Service _service;
        private readonly Audio8Interactions _interactions;
        private readonly Audio8StatsTracker _stats;
        private readonly Audio8Persistence _persistence;
        private readonly Audio8Db _db;

        private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
        private readonly Lock _connLock = new();

        private DateTimeOffset? _disconnectedSinceUtc;
        private DateTimeOffset? _lastDisconnectLogUtc;
        private DateTimeOffset _lastStatsFlushUtc = DateTimeOffset.UtcNow;
        private int _reconnectAttempts;
        private List<Audio8GuildSnapshot> _pendingRestorePlayers;

        private CancellationTokenSource _snapshotCts;
        private Task _snapshotTask = Task.CompletedTask;
        private volatile bool _lavalinkReady;
        private volatile bool _playersRestored;
        private bool _started;
        private bool _disposed;

        internal Audio8Runtime(
            DiscordSocketClient client,
            IAudioService audio,
            IInactivityTrackingService inactivity,
            Audio8Service service,
            Audio8Interactions interactions,
            Audio8StatsTracker stats,
            Audio8Persistence persistence,
            Audio8Db db)
        {
            _persistence = persistence;
            _db = db;
            _client = client;
            _audio = audio;
            _inactivity = inactivity;
            _service = service;
            _interactions = interactions;
            _stats = stats;

            _inactivity.PlayerInactive += OnPlayerInactiveAsync;
            _audio.ConnectionReady += OnConnectionReadyAsync;
            _audio.ConnectionClosed += OnConnectionClosedAsync;
            _audio.WebSocketClosed += OnWebSocketClosedAsync;
            _client.UserVoiceStateUpdated += OnVoiceStateUpdatedAsync;
        }

        private Task OnVoiceStateUpdatedAsync(SocketUser user, SocketVoiceState before, SocketVoiceState after)
        {
            if (user.Id != _client.CurrentUser?.Id || before.VoiceChannel is null || after.VoiceChannel is not null)
                return Task.CompletedTask;

            var guildId = before.VoiceChannel.Guild.Id;
            if (_service.ConsumeVoluntaryLeave(guildId))
                return Task.CompletedTask;

            var targetPlayer = _service.GetPlayer(guildId);

            _ = Task.Run(async () =>
            {
                try
                {
                    await LoggingService.LogInformationAsync(LogSource, $"Выкинули из войса g={guildId}");
                    await _service.HandleKickedAsync(guildId, targetPlayer).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Обработка вылета из войса g={guildId}: {ex.Message}");
                }
            });

            return Task.CompletedTask;
        }

        private Task OnWebSocketClosedAsync(object sender, WebSocketClosedEventArgs args)
        {
            if ((int)args.CloseCode != 4014 || !args.ByRemote || args.Player is not { GuildId: var guildId })
                return Task.CompletedTask;

            if (_service.IsBotInVoice(guildId))
                return Task.CompletedTask;

            var targetPlayer = args.Player as Audio8Player ?? _service.GetPlayer(guildId);

            _ = Task.Run(async () =>
            {
                try
                {
                    await LoggingService.LogWarningAsync(LogSource, $"WS 4014 (вылет из войса), сбрасываю плеер g={guildId}");
                    await _service.HandleKickedAsync(guildId, targetPlayer).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Сброс плеера после WS 4014 g={guildId}: {ex.Message}");
                }
            });

            return Task.CompletedTask;
        }

        private static string Node => $"{Global.Vars.Cfg.lavaHost}:{Global.Vars.Cfg.lavaPort}";

        private Task OnConnectionReadyAsync(object sender, ConnectionReadyEventArgs args)
        {
            int attempts;
            DateTimeOffset? downSince;
            List<Audio8GuildSnapshot> pending = null;

            lock (_connLock)
            {
                _lavalinkReady = true;
                attempts = _reconnectAttempts;
                _reconnectAttempts = 0;
                downSince = _disconnectedSinceUtc;
                _disconnectedSinceUtc = null;
                _lastDisconnectLogUtc = null;

                if (!_playersRestored && _pendingRestorePlayers is { Count: > 0 } saved)
                {
                    pending = saved;
                    _pendingRestorePlayers = null;
                }
            }

            if (pending is not null)
                _ = RestoreDeferredPlayersAsync(pending);

            if (attempts == 0 || downSince is null)
                return LoggingService.LogInformationAsync(LogSource, $"Lavalink подключен: {Node}");

            var downtime = DateTimeOffset.UtcNow - downSince.Value;

            return LoggingService.LogInformationAsync(
                LogSource,
                $"Lavalink снова на связи: {Node}, был недоступен {downtime.TotalSeconds:0}с, попыток: {attempts}");
        }

        private async Task RestoreDeferredPlayersAsync(List<Audio8GuildSnapshot> players)
        {
            try { await RestorePlayersAsync(players, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Отложенное восстановление плееров не удалось: {ex.Message}");
            }
        }

        private Task OnConnectionClosedAsync(object sender, ConnectionClosedEventArgs args)
        {
            var reason = args.Exception?.Message
                ?? args.CloseStatusDescription
                ?? args.CloseStatus?.ToString()
                ?? "причина неизвестна";

            if (!args.AllowReconnect)
            {
                lock (_connLock)
                {
                    _lavalinkReady = false;
                    _disconnectedSinceUtc = null;
                    _lastDisconnectLogUtc = null;
                    _reconnectAttempts = 0;
                }

                return LoggingService.LogCriticalAsync(
                    LogSource,
                    $"Lavalink отключен ({Node}): {reason}. Переподключение не планируется");
            }

            var now = DateTimeOffset.UtcNow;
            int attempts;
            DateTimeOffset since;

            lock (_connLock)
            {
                _lavalinkReady = false;
                attempts = ++_reconnectAttempts;
                since = _disconnectedSinceUtc ??= now;

                if (_lastDisconnectLogUtc is { } last && now - last < Timeouts.ReconnectLogInterval)
                    return Task.CompletedTask;

                _lastDisconnectLogUtc = now;
            }

            return attempts == 1
                ? LoggingService.LogWarningAsync(
                    LogSource,
                    $"Lavalink недоступен ({Node}): {reason}. Переподключаюсь")
                : LoggingService.LogWarningAsync(
                    LogSource,
                    $"Lavalink всё ещё недоступен ({Node}): {reason}. " +
                    $"Попыток: {attempts}, не отвечает {(now - since).TotalSeconds:0}с");
        }

        private async Task OnPlayerInactiveAsync(object sender, PlayerInactiveEventArgs args)
        {
            await LoggingService.LogInformationAsync(
                LogSource,
                $"Войс опустел, отключаюсь g={args.Player.GuildId}");

            await _service.LeaveAsync(args.Player.GuildId, fallbackPlayer: args.Player as Audio8Player, reportSession: true).ConfigureAwait(false);
        }

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_started)
                    return;

                _started = true;
                try
                {
                    await _audio.StartAsync(cancellationToken).ConfigureAwait(false);

                    if (!await WaitForLavalinkAsync(cancellationToken).ConfigureAwait(false))
                    {
                        await LoggingService.LogCriticalAsync(
                            LogSource,
                            $"Lavalink не ответил за {Timeouts.LavalinkReadyTimeout.TotalSeconds:0}с " +
                            $"({Global.Vars.Cfg.lavaHost}:{Global.Vars.Cfg.lavaPort}). " +
                            "Музыка не заработает: проверь, что Lavalink запущен, пароль совпадает и порт доступен из контейнера бота.");
                    }

                    await _inactivity.StartAsync(cancellationToken).ConfigureAwait(false);
                    _service.StartCleanup(cancellationToken);

                    await RestoreAsync(cancellationToken).ConfigureAwait(false);

                    _snapshotCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    _snapshotTask = SnapshotLoopAsync(_snapshotCts.Token);

                    await LoggingService.LogInformationAsync(LogSource, "Audio8 запущен");
                }
                catch
                {
                    _started = false;
                    throw;
                }
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }

        private async Task<bool> WaitForLavalinkAsync(CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeouts.LavalinkReadyTimeout);

            try
            {
                await _audio.WaitForReadyAsync(timeout.Token).ConfigureAwait(false);
                lock (_connLock)
                    _lavalinkReady = true;
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                await LoggingService.LogCriticalAsync(LogSource, "Ошибка подключения к Lavalink", ex);
                return false;
            }
        }

        private async Task RestoreAsync(CancellationToken cancellationToken)
        {
            var state = await _persistence.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (state.IsEmpty)
            {
                _persistence.CompleteRestore();
                _playersRestored = true;
                return;
            }

            _service.RestoreGuildSettings(state.Guilds);

            if (state.Guilds.Count > 0)
                await LoggingService.LogInformationAsync(
                    LogSource,
                    $"Настройки восстановлены для гильдий: {state.Guilds.Count}");

            if (state.Players.Count == 0)
            {
                _persistence.CompleteRestore();
                _playersRestored = true;
                return;
            }

            bool ready;
            lock (_connLock)
            {
                ready = _lavalinkReady;
                if (!ready)
                    _pendingRestorePlayers = state.Players;
            }

            if (!ready)
            {
                await LoggingService.LogWarningAsync(
                    LogSource,
                    $"Отложено восстановление плееров ({state.Players.Count}) до готовности Lavalink");
                return;
            }

            await RestorePlayersAsync(state.Players, cancellationToken).ConfigureAwait(false);
        }

        private async Task RestorePlayersAsync(List<Audio8GuildSnapshot> players, CancellationToken cancellationToken)
        {
            var restored = 0;

            await Parallel.ForEachAsync(
                players,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                async (snapshot, ct) =>
                {
                    try
                    {
                        if (await _service.RestoreAsync(snapshot, ct).ConfigureAwait(false))
                            Interlocked.Increment(ref restored);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await LoggingService.LogWarningAsync(
                            LogSource,
                            $"Не удалось восстановить плеер g={snapshot.GuildId}: {ex.Message}");
                    }
                }).ConfigureAwait(false);

            _persistence.CompleteRestore();
            _playersRestored = true;

            await LoggingService.LogInformationAsync(
                LogSource,
                $"Восстановлено плееров: {restored} из {players.Count}");
        }

        private static async Task RunGuardedAsync(string label, Func<Task> action, CancellationToken ct = default)
        {
            try { await action().ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (ct == default) { }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"{label}: {ex.Message}").ConfigureAwait(false);
            }
        }

        private async Task SnapshotLoopAsync(CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(Timeouts.SnapshotInterval);

            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    if (_playersRestored && _lavalinkReady)
                        await RunGuardedAsync("Сохранение снимка не удалось", () => _persistence.SaveAsync(_service.CaptureStateAsync, cancellationToken), cancellationToken).ConfigureAwait(false);

                    await RunGuardedAsync("Проверка длительности не удалась", () => _service.EnforceTrackLimitsAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
                    await RunGuardedAsync("Очистка плееров-призраков не удалась", () => _service.CleanupGhostPlayersAsync(cancellationToken), cancellationToken).ConfigureAwait(false);

                    if (DateTimeOffset.UtcNow - _lastStatsFlushUtc >= Timeouts.StatsFlushInterval)
                    {
                        _lastStatsFlushUtc = DateTimeOffset.UtcNow;
                        await RunGuardedAsync("Сброс статистики не удался", () => _db.FlushPlaysAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        public async Task StopAsync()
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_started)
                    return;

                _started = false;

                if (_snapshotCts is not null)
                {
                    await _snapshotCts.CancelAsync().ConfigureAwait(false);
                    await _snapshotTask.ConfigureAwait(false);
                    _snapshotCts.Dispose();
                    _snapshotCts = null;
                }

                if (_playersRestored)
                    await RunGuardedAsync("Снимок состояния не сохранён", () => _persistence.SaveAsync(_service.CaptureStateAsync, force: true)).ConfigureAwait(false);

                await RunGuardedAsync("Статистика при остановке не сброшена", async () =>
                {
                    using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    await _db.FlushPlaysAsync(flushCts.Token).ConfigureAwait(false);
                }).ConfigureAwait(false);

                await RunGuardedAsync("Остановка плееров", async () =>
                {
                    using var leaveCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await Parallel.ForEachAsync(
                        _service.GetActiveGuildIds(),
                        new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = leaveCts.Token },
                        async (guildId, ct) => await _service.LeaveAsync(guildId, ct).ConfigureAwait(false))
                        .ConfigureAwait(false);
                }).ConfigureAwait(false);

                await _service.StopCleanupAsync().ConfigureAwait(false);
                await RunGuardedAsync("Остановка трекера простоя", () => _inactivity.StopAsync().AsTask()).ConfigureAwait(false);
                await RunGuardedAsync("Остановка Lavalink", () => _audio.StopAsync().AsTask()).ConfigureAwait(false);
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            _disposed = true;
            _inactivity.PlayerInactive -= OnPlayerInactiveAsync;
            _audio.ConnectionReady -= OnConnectionReadyAsync;
            _audio.ConnectionClosed -= OnConnectionClosedAsync;
            _audio.WebSocketClosed -= OnWebSocketClosedAsync;
            _client.UserVoiceStateUpdated -= OnVoiceStateUpdatedAsync;

            await StopAsync().ConfigureAwait(false);

            _interactions.Dispose();
            _stats.Dispose();

            await _service.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static class Audio8Registration
    {
        public static IServiceCollection AddAudio8(this IServiceCollection services)
        {
            services
                .AddLavalink()
                .ConfigureLavalink(options =>
                {
                    options.BaseAddress = new Uri($"http://{Global.Vars.Cfg.lavaHost}:{Global.Vars.Cfg.lavaPort}");
                    options.Passphrase = Global.Vars.Cfg.lavaPass;
                    options.ReadyTimeout = TimeSpan.FromSeconds(30);
                    options.ResumptionOptions = new(TimeSpan.FromMinutes(1));
                });

            services
                .AddInactivityTracking()
                .ConfigureInactivityTracking(options =>
                {
                    options.DefaultTimeout = Timeouts.InactivityTimeout;
                    options.TrackingMode = InactivityTrackingMode.Any;
                    options.InactivityBehavior = PlayerInactivityBehavior.None;
                    options.UseDefaultTrackers = false;
                })
                .AddInactivityTracker<UsersInactivityTracker>()
                .Configure<UsersInactivityTrackerOptions>(options =>
                {
                    options.Timeout = Timeouts.InactivityTimeout;
                    options.Threshold = 1;
                    options.ExcludeBots = true;
                });

            return services
                .AddLogging(builder => builder.AddProvider(new Audio8LoggerProvider()))
                .AddSingleton<Audio8MessageStates>()
                .AddSingleton<Audio8Persistence>()
                .AddSingleton<Audio8StatsTracker>()
                .AddSingleton<Audio8TtsComposer>()
                .AddSingleton(provider => new Audio8Service(
                    provider.GetRequiredService<IAudioService>(),
                    provider.GetRequiredService<DiscordSocketClient>(),
                    provider.GetRequiredService<PaginatorService>(),
                    provider.GetRequiredService<Audio8MessageStates>(),
                    provider.GetRequiredService<Audio8StatsTracker>(),
                    provider.GetRequiredService<Audio8Persistence>()))
                .AddSingleton<Audio8SearchService>()
                .AddSingleton<Audio8Reserve>()
                .AddSingleton<Audio8Db>()
                .AddSingleton<Audio8SpotifyService>()
                .AddSingleton<Audio8Interactions>()
                .AddSingleton<Audio8VoteService>()
                .AddSingleton(provider => new Audio8Runtime(
                    provider.GetRequiredService<DiscordSocketClient>(),
                    provider.GetRequiredService<IAudioService>(),
                    provider.GetRequiredService<IInactivityTrackingService>(),
                    provider.GetRequiredService<Audio8Service>(),
                    provider.GetRequiredService<Audio8Interactions>(),
                    provider.GetRequiredService<Audio8StatsTracker>(),
                    provider.GetRequiredService<Audio8Persistence>(),
                    provider.GetRequiredService<Audio8Db>()));
        }
    }

    internal sealed class Audio8State
    {
        public DateTimeOffset? SavedAtUtc { get; set; }

        public List<Audio8GuildSettings> Guilds { get; set; } = [];

        public List<Audio8GuildSnapshot> Players { get; set; } = [];

        public bool IsEmpty => Guilds.Count == 0 && Players.Count == 0;
    }

    internal sealed class Audio8GuildSettings
    {
        public ulong GuildId { get; set; }
        public string SearchPrefix { get; set; } = Prefixes.YouTube;
        public bool ButtonLabels { get; set; } = true;
        public bool VoiceStatus { get; set; } = true;
        public List<Audio8RecentPlaylist> RecentPlaylists { get; set; } = [];
    }

    internal sealed class Audio8GuildSnapshot
    {
        public ulong GuildId { get; set; }
        public ulong VoiceChannelId { get; set; }
        public ulong TextChannelId { get; set; }
        public string CurrentTrack { get; set; }
        public long PositionMs { get; set; }
        public List<string> Queue { get; set; } = [];
        public TrackRepeatMode RepeatMode { get; set; }
        public bool Autoplay { get; set; }
        public float Volume { get; set; } = 1f;
        public int BassBoostLevel { get; set; } = Limits.MinBassBoost;
        public string FilterPreset { get; set; } = Filters.None;
        public bool Paused { get; set; }
        public ulong NowPlayingMessageId { get; set; }
        public int SessionTracks { get; set; }
        public long SessionListenedMs { get; set; }
    }

    internal sealed class Audio8LegacyGuild
    {
        public ulong GuildId { get; set; }
        public string SearchPrefix { get; set; }
    }

    internal sealed class Audio8Persistence : IDisposable
    {
        private const string FileName = "audio8-state.json";
        private const int MaxStoredTracks = 500;

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly string _path = ResolvePath();

        private int? _lastFingerprint;
        private volatile bool _restorePending;

        public DateTimeOffset? LastSavedAtUtc { get; private set; }

        public int LastSavedGuilds { get; private set; }

        public void CompleteRestore() => _restorePending = false;

        public void Dispose() { }

        public async Task SaveAsync(Func<CancellationToken, Task<Audio8State>> capture, CancellationToken cancellationToken = default, bool force = false)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var state = await capture(cancellationToken).ConfigureAwait(false);
                await SaveCoreAsync(state, force, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (Utils.IsIoFailure(ex))
            {
                await LoggingService.LogWarningAsync(LogSource, $"Не удалось сохранить состояние Audio8: {ex.Message}");
            }
            finally
            {
                _gate.Release();
            }
        }

        public Task SaveAsync(Audio8State state, CancellationToken cancellationToken = default) =>
            SaveAsync(_ => Task.FromResult(state), cancellationToken);

        private async Task SaveCoreAsync(Audio8State state, bool force, CancellationToken cancellationToken)
        {
            if (_restorePending)
                return;

            var fingerprint = Fingerprint(state);
            if (!force && !ShouldWrite(state, fingerprint))
                return;

            if (state.IsEmpty)
            {
                if (File.Exists(_path))
                    File.Delete(_path);

                LastSavedAtUtc = DateTimeOffset.UtcNow;
                LastSavedGuilds = 0;
                _lastFingerprint = fingerprint;
                return;
            }

            state.SavedAtUtc = DateTimeOffset.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(_path));

            var temp = _path + ".tmp";
            await using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 8192, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(fs, state, Json, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temp, _path, overwrite: true);

            LastSavedAtUtc = DateTimeOffset.UtcNow;
            LastSavedGuilds = Math.Max(state.Players.Count, state.Guilds.Count);
            _lastFingerprint = fingerprint;
        }

        public async Task<Audio8State> LoadAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!File.Exists(_path))
                {
                    _restorePending = false;
                    return new Audio8State();
                }

                var raw = (await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false)).TrimStart();
                Audio8State loaded;

                if (raw.StartsWith('['))
                {
                    var legacy = JsonSerializer.Deserialize<List<Audio8GuildSnapshot>>(raw, Json) ?? [];
                    var prefixes = JsonSerializer.Deserialize<List<Audio8LegacyGuild>>(raw, Json) ?? [];

                    loaded = new Audio8State
                    {
                        Players = legacy,
                        Guilds = prefixes
                            .Where(entry => !string.IsNullOrWhiteSpace(entry.SearchPrefix))
                            .Select(entry => new Audio8GuildSettings { GuildId = entry.GuildId, SearchPrefix = entry.SearchPrefix })
                            .ToList()
                    };
                }
                else
                {
                    loaded = JsonSerializer.Deserialize<Audio8State>(raw, Json) ?? new Audio8State();
                }

                _restorePending = loaded.Players.Count > 0;
                return loaded;
            }
            catch (Exception ex) when (Utils.IsIoFailure(ex) || ex is JsonException)
            {
                _restorePending = false;
                await LoggingService.LogWarningAsync(LogSource, $"Состояние Audio8 не прочитано: {ex.Message}");
                return new Audio8State();
            }
            finally
            {
                _gate.Release();
            }
        }

        private bool ShouldWrite(Audio8State state, int fingerprint)
        {
            if (fingerprint != _lastFingerprint)
                return true;

            var playing = state.Players.Any(player => !player.Paused && player.CurrentTrack is not null);
            if (!playing)
                return false;

            return LastSavedAtUtc is null
                || DateTimeOffset.UtcNow - LastSavedAtUtc.Value >= Timeouts.PositionRefreshInterval;
        }

        private static int Fingerprint(Audio8State state)
        {
            var hash = new HashCode();

            foreach (var guild in state.Guilds.OrderBy(g => g.GuildId))
            {
                hash.Add(guild.GuildId);
                hash.Add(guild.SearchPrefix);
                hash.Add(guild.ButtonLabels);
                hash.Add(guild.VoiceStatus);

                foreach (var recent in guild.RecentPlaylists)
                    hash.Add(recent.Url);
            }

            foreach (var player in state.Players.OrderBy(p => p.GuildId))
            {
                hash.Add(player.GuildId);
                hash.Add(player.VoiceChannelId);
                hash.Add(player.TextChannelId);
                hash.Add(player.CurrentTrack);
                hash.Add(player.RepeatMode);
                hash.Add(player.Autoplay);
                hash.Add(player.Volume);
                hash.Add(player.BassBoostLevel);
                hash.Add(player.FilterPreset);
                hash.Add(player.Paused);
                hash.Add(player.NowPlayingMessageId);
                hash.Add(player.Queue.Count);

                foreach (var track in player.Queue)
                    hash.Add(track);
            }

            return hash.ToHashCode();
        }

        public static Audio8GuildSnapshot Capture(Audio8Player player)
        {
            var queue = player.Queue
                .Select(item => item.Track)
                .Where(track => track is not null)
                .Take(MaxStoredTracks)
                .Select(track => track.ToString())
                .ToList();

            var (sessionTracks, sessionListened) = player.SnapshotSession();

            return new Audio8GuildSnapshot
            {
                GuildId = player.GuildId,
                VoiceChannelId = player.VoiceChannelId,
                TextChannelId = player.TextChannelId,
                CurrentTrack = player.CurrentTrack?.ToString(),
                PositionMs = (long)player.GetEffectivePosition().TotalMilliseconds,
                Queue = queue,
                RepeatMode = player.RepeatMode,
                Autoplay = player.AutoplayEnabled,
                Volume = player.Volume,
                BassBoostLevel = player.BassBoostLevel,
                FilterPreset = player.FilterPreset,
                Paused = player.IsPaused || player.State is Lavalink4NET.Players.PlayerState.Paused,
                NowPlayingMessageId = player.NowPlayingMessage?.Id ?? 0,
                SessionTracks = sessionTracks,
                SessionListenedMs = (long)sessionListened.TotalMilliseconds
            };
        }

        public static LavalinkTrack TryParseTrack(string raw) =>
            !string.IsNullOrWhiteSpace(raw) && LavalinkTrack.TryParse(raw, null, out var track) ? track : null;

        private static string ResolvePath() => Path.Combine(Utils.DataDir, FileName);
    }

    internal sealed class Audio8LoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Audio8Logger(Shorten(categoryName));

        public void Dispose() { }

        private static string Shorten(string categoryName)
        {
            if (string.IsNullOrWhiteSpace(categoryName))
                return "lavalink";

            var lastDot = categoryName.LastIndexOf('.');
            return lastDot >= 0 && lastDot < categoryName.Length - 1
                ? categoryName[(lastDot + 1)..]
                : categoryName;
        }
    }

    internal sealed class Audio8Logger : ILogger
    {
        private readonly string _category;

        public Audio8Logger(string category) => _category = category;

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var text = formatter(state, exception);

            if (IsNoise(text))
                return;

            var message = $"[{_category}] {text}";

            var logTask = logLevel switch
            {
                LogLevel.Critical => LoggingService.LogCriticalAsync(LogSource, message, exception),
                LogLevel.Error => LoggingService.LogErrorAsync(LogSource, message, exception),
                LogLevel.Warning => LoggingService.LogWarningAsync(LogSource, message, exception),
                _ => LoggingService.LogInformationAsync(LogSource, message)
            };

            _ = logTask.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private static readonly string[] Noise =
        [
            "before the ready payload",
            "default Lavalink password",
            "error occurred during communication",
            "Exception occurred during communication",
            "Failed to connect to the Lavalink node",
            "Attempting to reconnect"
        ];

        private static bool IsNoise(string text) =>
            Noise.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose() { }
        }
    }
}
