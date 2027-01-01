using Discord;
using Discord.Net;
using Discord.WebSocket;
using Lavalink4NET;
using Lavalink4NET.Filters;
using Lavalink4NET.Players;
using Lavalink4NET.Players.Queued;
using Lavalink4NET.Protocol.Models;
using Lavalink4NET.Rest.Entities.Tracks;
using Lavalink4NET.Tracks;
using Microsoft.Extensions.Options;
using sblngavnav6.Core;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal enum Audio8RestoreResult
    {
        Restored,
        Skipped,
        Retry
    }

    public sealed class Audio8Service : IDisposable, IAsyncDisposable
    {
        public static string TrackKey(LavalinkTrack track)
        {
            if (track is null)
                return "n:";
            if (track.Uri is not null)
                return "u:" + track.Uri;
            if (!string.IsNullOrWhiteSpace(track.Identifier))
                return "i:" + track.Identifier;

            return "t:" + track.Title + "|" + track.Author;
        }

        private readonly IAudioService _audio;
        private readonly DiscordSocketClient _client;
        private readonly PaginatorService _pager;
        private readonly Audio8MessageStates _states;
        private readonly Audio8StatsTracker _stats;
        private readonly Audio8Persistence _persistence;
        private readonly ConcurrentDictionary<ulong, string> _searchPrefixes = new();
        private readonly ConcurrentDictionary<ulong, bool> _buttonLabels = new();
        private readonly ConcurrentDictionary<ulong, bool> _voiceStatusEnabled = new();
        private readonly ConcurrentDictionary<ulong, (ulong ChannelId, string Status)> _appliedVoiceStatuses = new();
        private readonly ConcurrentDictionary<ulong, (ulong ChannelId, string Status, long Ticket)> _desiredVoiceStatuses = new();
        private readonly ConcurrentDictionary<ulong, List<Audio8RecentPlaylist>> _recentPlaylists = new();
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _voluntaryLeaves = new();
        private readonly ConcurrentDictionary<ulong, int> _ghostTicks = new();
        private readonly ConcurrentDictionary<ulong, byte> _radioInFlight = new();
        private readonly SemaphoreSlim[] _guildGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly SemaphoreSlim[] _voiceStatusGates = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly List<Action> _cleanupHooks = [];

        private CancellationTokenSource _cleanupCts;
        private Task _cleanupTask = Task.CompletedTask;
        private readonly Lock _captureCacheLock = new();
        private (long SettingsVersion, int LiveKey, Audio8State State)? _cachedIdleState;
        private int _disposed;
        private long _settingsVersion;
        private long _capturedStateSeq;
        private long _voiceStatusTicket;
        private long _sessionPlays;
        private long _sessionErrors;
        private long _sessionReserveSaves;
        private long _loadCount;
        private long _loadTotalMs;

        internal void MarkStateDirty() => Interlocked.Increment(ref _settingsVersion);

        internal void RecordTrackStarted() => Interlocked.Increment(ref _sessionPlays);

        internal void RecordTrackError() => Interlocked.Increment(ref _sessionErrors);

        internal void RecordReserveSave() => Interlocked.Increment(ref _sessionReserveSaves);

        private void RecordLoadLatency(long elapsedMs)
        {
            Interlocked.Increment(ref _loadCount);
            Interlocked.Add(ref _loadTotalMs, Math.Max(0, elapsedMs));
        }

        internal Audio8Service(
            IAudioService audio,
            DiscordSocketClient client,
            PaginatorService pager,
            Audio8MessageStates states,
            Audio8StatsTracker stats,
            Audio8Persistence persistence)
        {
            _persistence = persistence;
            _audio = audio;
            _client = client;
            _pager = pager;
            _states = states;
            _stats = stats;
        }

        internal Audio8StatsTracker Stats => _stats;

        internal Audio8MessageStates States => _states;

        private SemaphoreSlim GuildGate(ulong guildId) => _guildGates[(int)(guildId % (ulong)_guildGates.Length)];

        private SemaphoreSlim VoiceStatusGate(ulong guildId) => _voiceStatusGates[(int)(guildId % (ulong)_voiceStatusGates.Length)];

        public void RegisterCleanup(Action hook)
        {
            if (hook is null) return;
            lock (_cleanupHooks)
                _cleanupHooks.Add(hook);
        }

        public string GetSearchPrefix(ulong guildId) =>
            _searchPrefixes.TryGetValue(guildId, out var prefix) ? prefix : Prefixes.YouTube;

        public void SetSearchPrefix(ulong guildId, string prefix)
        {
            _searchPrefixes[guildId] = prefix;
            MarkStateDirty();
        }

        public bool GetButtonLabels(ulong guildId) =>
            !_buttonLabels.TryGetValue(guildId, out var enabled) || enabled;

        public bool ToggleButtonLabels(ulong guildId)
        {
            var next = _buttonLabels.AddOrUpdate(guildId, false, static (_, current) => !current);
            MarkStateDirty();
            return next;
        }

        public bool GetVoiceStatus(ulong guildId) =>
            !_voiceStatusEnabled.TryGetValue(guildId, out var enabled) || enabled;

        public bool ToggleVoiceStatus(ulong guildId)
        {
            var next = _voiceStatusEnabled.AddOrUpdate(guildId, false, static (_, current) => !current);
            MarkStateDirty();
            return next;
        }

        public Task SyncVoiceStatusAsync(Audio8Player player, LavalinkTrack overrideTrack = null)
        {
            if (player is null || player.SilentMode || player.State is PlayerState.Destroyed)
                return Task.CompletedTask;

            if (!GetVoiceStatus(player.GuildId))
                return ClearVoiceStatusAsync(player.GuildId);

            var track = overrideTrack ?? player.CurrentTrack;
            if (track is null)
                return ClearVoiceStatusAsync(player.GuildId);

            var guild = _client.GetGuild(player.GuildId);
            var channel = guild?.CurrentUser?.VoiceChannel ?? guild?.GetVoiceChannel(player.VoiceChannelId);
            if (channel is null)
                return Task.CompletedTask;

            var paused = player.IsPaused || player.State is PlayerState.Paused;
            var status = FormatVoiceStatus(track, paused);

            return ApplyVoiceStatusAsync(player.GuildId, channel.Id, status);
        }

        public Task ClearVoiceStatusAsync(ulong guildId)
        {
            var channelId = 0UL;
            if (_desiredVoiceStatuses.TryGetValue(guildId, out var desired) && !string.IsNullOrEmpty(desired.Status))
                channelId = desired.ChannelId;
            else if (_appliedVoiceStatuses.TryGetValue(guildId, out var applied) && !string.IsNullOrEmpty(applied.Status))
                channelId = applied.ChannelId;

            if (channelId == 0)
                return Task.CompletedTask;

            return ApplyVoiceStatusAsync(guildId, channelId, string.Empty);
        }

        private async Task ApplyVoiceStatusAsync(ulong guildId, ulong channelId, string status)
        {
            var ticket = Interlocked.Increment(ref _voiceStatusTicket);
            _desiredVoiceStatuses[guildId] = (channelId, status, ticket);

            var gate = VoiceStatusGate(guildId);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_desiredVoiceStatuses.TryGetValue(guildId, out var desired) && desired.Ticket != ticket)
                    return;

                var hasApplied = _appliedVoiceStatuses.TryGetValue(guildId, out var applied) && !string.IsNullOrEmpty(applied.Status);
                var targetChannelId = channelId;

                if (string.IsNullOrEmpty(status))
                {
                    if (!hasApplied)
                    {
                        _appliedVoiceStatuses.TryRemove(guildId, out _);
                        return;
                    }
                    targetChannelId = applied.ChannelId;
                }
                else if (hasApplied && applied.ChannelId == channelId && applied.Status == status)
                {
                    return;
                }
                else if (hasApplied && applied.ChannelId != channelId)
                {
                    if (_client.GetGuild(guildId)?.GetVoiceChannel(applied.ChannelId) is { } oldChannel)
                    {
                        try { await oldChannel.SetStatusAsync(string.Empty).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is HttpException or TimeoutException or OperationCanceledException) { }
                    }
                    _appliedVoiceStatuses.TryRemove(guildId, out _);
                }

                var channel = _client.GetGuild(guildId)?.GetVoiceChannel(targetChannelId);
                if (channel is null)
                {
                    _appliedVoiceStatuses.TryRemove(guildId, out _);
                    return;
                }

                try
                {
                    await channel.SetStatusAsync(status).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(status))
                        _appliedVoiceStatuses.TryRemove(guildId, out _);
                    else
                        _appliedVoiceStatuses[guildId] = (targetChannelId, status);
                }
                catch (HttpException ex) when (ex.HttpCode == System.Net.HttpStatusCode.Forbidden) { }
                catch (Exception ex) when (ex is HttpException or TimeoutException or OperationCanceledException)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Статус войса g={guildId}: {ex.Message}").ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        private static string FormatVoiceStatus(LavalinkTrack track, bool paused)
        {
            var icon = paused ? "⏸️" : "🎸🎧";
            var title = CleanTrackTitle(track.Title);
            if (string.IsNullOrEmpty(title))
                title = "трек";
            var author = CleanTrackAuthor(track.Author);

            var hideAuthor = string.IsNullOrEmpty(author)
                || title.Contains(author, StringComparison.OrdinalIgnoreCase);

            var text = hideAuthor ? title : $"{author} - {title}";
            return $"{icon} {Truncate(text, 90)}";
        }

        public bool IsVoteRunning(ulong guildId) => _states.IsVoteRunning(guildId);

        public void RememberPlaylist(ulong guildId, string name, string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;

            var recent = _recentPlaylists.GetOrAdd(guildId, _ => []);

            lock (recent)
            {
                recent.RemoveAll(item => string.Equals(item.Url, url, StringComparison.OrdinalIgnoreCase));
                recent.Insert(0, new Audio8RecentPlaylist(name, url, DateTimeOffset.UtcNow));

                if (recent.Count > Limits.RecentPlaylistBuffer)
                    recent.RemoveRange(Limits.RecentPlaylistBuffer, recent.Count - Limits.RecentPlaylistBuffer);
            }

            MarkStateDirty();
        }

        public IReadOnlyList<Audio8RecentPlaylist> GetRecentPlaylists(ulong guildId)
        {
            if (!_recentPlaylists.TryGetValue(guildId, out var recent))
                return [];

            lock (recent)
                return recent.ToArray();
        }

        public void StartCleanup(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var fresh = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (Interlocked.CompareExchange(ref _cleanupCts, fresh, null) is not null)
            {
                fresh.Dispose();
                return;
            }

            _cleanupTask = CleanupLoopAsync(fresh.Token);
        }

        public async Task StopCleanupAsync()
        {
            var cts = Interlocked.Exchange(ref _cleanupCts, null);
            if (cts is null)
                return;

            try { await cts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }

            try { await _cleanupTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            finally { cts.Dispose(); }
        }

        private async Task CleanupLoopAsync(CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(Timeouts.StateCleanupInterval);

            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    _states.RemoveStale();

                    Action[] hooks;
                    lock (_cleanupHooks)
                        hooks = _cleanupHooks.ToArray();

                    foreach (var hook in hooks)
                        hook();

                    if (_client.ConnectionState == ConnectionState.Connected)
                    {
                        PruneLeftGuilds(_searchPrefixes);
                        PruneLeftGuilds(_buttonLabels);
                        PruneLeftGuilds(_voiceStatusEnabled);
                        PruneLeftGuilds(_appliedVoiceStatuses);
                        PruneLeftGuilds(_desiredVoiceStatuses);
                        PruneLeftGuilds(_recentPlaylists);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }

            void PruneLeftGuilds<T>(ConcurrentDictionary<ulong, T> map)
            {
                foreach (var guildId in map.Keys.ToArray())
                    if (_client.GetGuild(guildId) is null)
                        map.TryRemove(guildId, out _);
            }
        }

        public IEnumerable<ulong> GetActiveGuildIds() =>
            _audio.Players.Players.Select(player => player.GuildId).ToArray();

        public Audio8Player GetPlayer(ulong guildId) =>
            _audio.Players.TryGetPlayer<Audio8Player>(guildId, out var player) ? player : null;

        public bool IsConnected(ulong guildId)
        {
            var player = GetPlayer(guildId);
            return player is not null && player.State is not PlayerState.Destroyed;
        }

        public bool IsBotInVoice(ulong guildId)
        {
            if (_client.ConnectionState != ConnectionState.Connected)
                return true;

            var guild = _client.GetGuild(guildId);
            if (guild is null)
                return false;

            if (!guild.IsConnected)
                return true;

            return guild.CurrentUser?.VoiceChannel is not null;
        }

        public async ValueTask<Audio8Player> JoinAsync(
            IVoiceChannel voiceChannel,
            ulong textChannelId,
            CancellationToken cancellationToken = default)
        {
            var gate = GuildGate(voiceChannel.GuildId);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _voluntaryLeaves.TryRemove(voiceChannel.GuildId, out _);

                var existing = GetPlayer(voiceChannel.GuildId);
                if (existing is not null)
                {
                    if (existing.State is not PlayerState.Destroyed && IsBotInVoice(voiceChannel.GuildId))
                    {
                        existing.TextChannelId = textChannelId;
                        return existing;
                    }

                    await DestroyPlayerCoreAsync(existing).ConfigureAwait(false);
                }

                var options = new Audio8PlayerOptions
                {
                    TextChannelId = textChannelId,
                    ClearQueueOnStop = false,
                    ResetTrackRepeatOnStop = true,
                    RespectTrackRepeatOnSkip = false,
                    HistoryCapacity = Limits.HistoryCapacity
                };

                var player = await _audio.Players
                    .JoinAsync<Audio8Player, Audio8PlayerOptions>(
                        voiceChannel.GuildId,
                        voiceChannel.Id,
                        CreatePlayerAsync,
                        Options.Create(options),
                        cancellationToken)
                    .ConfigureAwait(false);
                MarkStateDirty();
                return player;
            }
            finally
            {
                gate.Release();
            }
        }

        private ValueTask<Audio8Player> CreatePlayerAsync(
            IPlayerProperties<Audio8Player, Audio8PlayerOptions> properties,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new Audio8Player(properties, HandlePlayerDisposing));
        }

        private Task HandlePlayerDisposing(Audio8Player player)
        {
            _voluntaryLeaves.TryAdd(player.GuildId, DateTimeOffset.UtcNow);
            _states.DropGuild(player.GuildId);
            _ghostTicks.TryRemove(player.GuildId, out _);
            MarkStateDirty();
            var panels = player.DetachPanels();
            _ = ClearVoiceStatusAsync(player.GuildId);
            return panels.Length == 0 ? Task.CompletedTask : ClearMessageControlsAsync(CancellationToken.None, panels);
        }

        internal bool ConsumeVoluntaryLeave(ulong guildId) =>
            _voluntaryLeaves.TryRemove(guildId, out var at)
            && DateTimeOffset.UtcNow - at <= TimeSpan.FromSeconds(10);

        internal async Task HandleKickedAsync(ulong guildId, Audio8Player expectedPlayer = null)
        {
            var gate = GuildGate(guildId);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var player = GetPlayer(guildId);
                if (expectedPlayer is not null && !ReferenceEquals(player, expectedPlayer))
                    return;

                _states.DropGuild(guildId);
                _ghostTicks.TryRemove(guildId, out _);

                if (player is null)
                    return;

                var (finalNowPlaying, panels) = await PrepareFinalNowPlayingAndDetachAsync(player, reportSession: true, CancellationToken.None).ConfigureAwait(false);
                await TeardownPlayerCoreAsync(player, CancellationToken.None, finalNowPlaying, panels).ConfigureAwait(false);
                MarkStateDirty();
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task DestroyPlayerCoreAsync(Audio8Player player)
        {
            var guildId = player.GuildId;
            _states.DropGuild(guildId);
            _ghostTicks.TryRemove(guildId, out _);
            await TeardownPlayerCoreAsync(player, CancellationToken.None).ConfigureAwait(false);
            MarkStateDirty();
        }

        public async Task LeaveAsync(
            ulong guildId,
            CancellationToken cancellationToken = default,
            Audio8Player fallbackPlayer = null,
            bool reportSession = false)
        {
            var gate = GuildGate(guildId);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var player = GetPlayer(guildId) ?? fallbackPlayer;
                if (player is null) return;

                var (finalNowPlaying, panels) = await PrepareFinalNowPlayingAndDetachAsync(player, reportSession, cancellationToken).ConfigureAwait(false);

                _voluntaryLeaves[guildId] = DateTimeOffset.UtcNow;
                _states.DropGuild(guildId);
                _ghostTicks.TryRemove(guildId, out _);

                if (!await TeardownPlayerCoreAsync(player, cancellationToken, finalNowPlaying, panels).ConfigureAwait(false))
                    _voluntaryLeaves.TryRemove(guildId, out _);
                MarkStateDirty();
            }
            finally
            {
                gate.Release();
            }
        }

        private static async Task<((IUserMessage Message, Embed Embed)? FinalNowPlaying, IUserMessage[] Panels)> PrepareFinalNowPlayingAndDetachAsync(
            Audio8Player player,
            bool reportSession,
            CancellationToken cancellationToken)
        {
            (IUserMessage Message, Embed Embed)? finalNowPlaying = null;
            IUserMessage[] panels = null;

            using var npTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            npTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await player.RunNowPlayingAsync(async () =>
                {
                    finalNowPlaying = await BuildFinalNowPlayingAsync(player, reportSession).ConfigureAwait(false);
                    panels = player.DetachPanels();
                }, npTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                finalNowPlaying ??= await BuildFinalNowPlayingAsync(player, reportSession).ConfigureAwait(false);
                panels ??= player.DetachPanels();
            }

            return (finalNowPlaying, panels ?? []);
        }

        private static async Task<(IUserMessage Message, Embed Embed)?> BuildFinalNowPlayingAsync(Audio8Player player, bool reportSession)
        {
            if (!reportSession)
                return null;

            player.PauseSessionListening();
            var session = player.SnapshotSession();
            var track = player.CurrentTrack ?? player.NowPlayingTrack;
            if (player.NowPlayingMessage is not { } npMsg || track is null)
                return null;

            if (session.Tracks == 0)
                session = (1, session.Listened);

            var embed = await Audio8Embeds.NowPlaying(track, player, session).ConfigureAwait(false);
            return (npMsg, embed);
        }

        private async Task<bool> TeardownPlayerCoreAsync(
            Audio8Player player,
            CancellationToken cancellationToken,
            (IUserMessage Message, Embed Embed)? finalNowPlaying = null,
            IUserMessage[] preDetachedPanels = null)
        {
            var panels = preDetachedPanels ?? player.DetachPanels();
            var ok = true;

            try
            {
                if (player.State is not PlayerState.Destroyed)
                    await player.DisconnectAsync(cancellationToken).ConfigureAwait(false);
                await player.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ok = false;
                await LoggingService.LogWarningAsync(LogSource, $"Отключение плеера g={player.GuildId}: {ex.Message}").ConfigureAwait(false);
            }

            if (finalNowPlaying is { } final)
            {
                try
                {
                    await ModifyAsync(final.Message, embed: final.Embed, clearControls: true).ConfigureAwait(false);
                    panels = panels.Where(msg => msg.Id != final.Message.Id).ToArray();
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException or OperationCanceledException)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Не смог обновить итог сессии {final.Message.Id}: {ex.Message}").ConfigureAwait(false);
                }
            }

            await ClearMessageControlsAsync(cancellationToken, panels).ConfigureAwait(false);
            await ClearVoiceStatusAsync(player.GuildId).ConfigureAwait(false);
            return ok;
        }

        public async Task<TrackLoadResult> LoadAsync(string identifier, CancellationToken cancellationToken = default)
        {
            var startedAt = Stopwatch.GetTimestamp();
            try
            {
                return await _audio.Tracks
                    .LoadTracksAsync(identifier, Audio8Query.LoadOptions, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(LogSource, $"Поиск не удался: {identifier}", ex);
                return TrackLoadResult.CreateError(new TrackException(ExceptionSeverity.Common, ex.Message, null));
            }
            finally
            {
                RecordLoadLatency((long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
            }
        }

        public async Task<LavalinkTrack> LoadFirstAsync(string identifier, CancellationToken cancellationToken = default)
        {
            var result = await LoadAsync(identifier, cancellationToken).ConfigureAwait(false);
            return result.HasMatches ? result.Tracks.FirstOrDefault() : null;
        }

        public async Task<Audio8PlayResult> EnqueueAsync(
            Audio8Player player,
            TrackLoadResult result,
            Audio8QueryPlan plan,
            CancellationToken cancellationToken = default)
        {
            return await player.LockedAsync(async () =>
            {
                var tracks = result.Tracks;
                player.ClearRadioBuffer();
                var idle = player.CurrentTrack is null;
                var room = Math.Max(0, Limits.MaxQueueTracks - player.Queue.Count + (idle ? 1 : 0));

                if (result.IsPlaylist)
                {
                    var start = ResolvePlaylistStart(result, plan, tracks);
                    var slice = tracks.Skip(start).ToArray();
                    var name = string.IsNullOrWhiteSpace(result.Playlist?.Name) ? "плейлист" : result.Playlist.Name;
                    var url = Uri.TryCreate(plan.Identifier, UriKind.Absolute, out _) ? plan.Identifier : null;
                    return await EnqueueTrackSliceAsync(player, slice, name, url, idle, room, skippedOffset: 0, cancellationToken).ConfigureAwait(false);
                }

                if (room <= 0)
                    return Audio8PlayResult.Nothing;

                var index = Math.Clamp(plan.PlaylistIndex, 0, tracks.Length - 1);
                var track = tracks[index];

                if (idle && player.Queue.IsEmpty)
                {
                    await player.PlayAsync(track, enqueue: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                    return Audio8PlayResult.Started(track);
                }

                await player.PlayAsync(track, enqueue: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (idle)
                {
                    await StartHeadIfIdleAsync(player, cancellationToken).ConfigureAwait(false);
                    return Audio8PlayResult.Enqueued(track);
                }

                return Audio8PlayResult.Enqueued(track);
            }, cancellationToken).ConfigureAwait(false);
        }

        public async Task<Audio8PlayResult> EnqueueTracksAsync(
            Audio8Player player,
            IReadOnlyList<LavalinkTrack> tracks,
            string playlistName,
            int skipped = 0,
            CancellationToken cancellationToken = default)
        {
            if (tracks is null || tracks.Count == 0)
                return Audio8PlayResult.Nothing;

            return await player.LockedAsync(async () =>
            {
                player.ClearRadioBuffer();
                var idle = player.CurrentTrack is null;
                var room = Math.Max(0, Limits.MaxQueueTracks - player.Queue.Count + (idle ? 1 : 0));
                return await EnqueueTrackSliceAsync(player, tracks, playlistName, null, idle, room, skipped, cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<Audio8PlayResult> EnqueueTrackSliceAsync(
            Audio8Player player,
            IReadOnlyList<LavalinkTrack> tracks,
            string playlistName,
            string playlistUrl,
            bool idle,
            int room,
            int skippedOffset,
            CancellationToken cancellationToken)
        {
            var available = tracks.Count;
            var take = Math.Min(Math.Min(available, Limits.MaxPlaylistTracks), room);

            if (take <= 0)
                return Audio8PlayResult.Nothing;

            var items = tracks
                .Take(take)
                .Select(track => new TrackQueueItem(new TrackReference(track)))
                .ToArray();

            string[] hoistKeys = null;

            if (idle && player.Queue.IsEmpty)
            {
                await player.PlayAsync(items[0], enqueue: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (items.Length > 1)
                    await player.Queue.AddRangeAsync(items[1..], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var hadQueueBefore = !player.Queue.IsEmpty;
                await player.Queue.AddRangeAsync(items, cancellationToken).ConfigureAwait(false);
                await StartHeadIfIdleAsync(player, cancellationToken).ConfigureAwait(false);

                if (hadQueueBefore && player.Queue.Count > items.Length)
                    hoistKeys = items.Select(item => TrackKey(((ITrackQueueItem)item).Track)).ToArray();
            }

            var name = string.IsNullOrWhiteSpace(playlistName) ? "плейлист" : playlistName;
            return Audio8PlayResult.Playlist(name, playlistUrl, items.Length, available - take + Math.Max(0, skippedOffset), hoistKeys);
        }

        private static async Task StartHeadIfIdleAsync(Audio8Player player, CancellationToken cancellationToken)
        {
            if (player.CurrentTrack is not null || player.Queue.IsEmpty)
                return;

            var head = player.Queue[0];
            await player.Queue.RemoveAtAsync(0, CancellationToken.None).ConfigureAwait(false);
            await player.PlayAsync(head, enqueue: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        private static int ResolvePlaylistStart(TrackLoadResult result, Audio8QueryPlan plan, ImmutableArray<LavalinkTrack> tracks)
        {
            var wanted = string.IsNullOrWhiteSpace(plan.SelectedTrackId)
                ? result.Playlist?.SelectedTrack?.Identifier
                : plan.SelectedTrackId;

            var hinted = plan.PlaylistIndex > 0 && plan.PlaylistIndex < tracks.Length ? plan.PlaylistIndex : 0;

            if (string.IsNullOrWhiteSpace(wanted))
                return hinted;

            if (Matches(tracks[hinted], wanted))
                return hinted;

            for (var i = 0; i < tracks.Length; i++)
            {
                if (Matches(tracks[i], wanted))
                    return i;
            }

            return hinted;
        }

        private static bool Matches(LavalinkTrack track, string identifier) =>
            string.Equals(track.Identifier, identifier, StringComparison.OrdinalIgnoreCase);

        public Task<(bool Enabled, bool Replayed)> ToggleRepeatAsync(Audio8Player player, CancellationToken cancellationToken = default)
        {
            return player.LockedAsync(async () =>
            {
                var enabled = player.ToggleRepeat();
                if (enabled && player.CurrentTrack is null && player.NowPlayingTrack is { } lastTrack)
                {
                    await player.PlayAsync(lastTrack, enqueue: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                    return (true, true);
                }

                return (enabled, false);
            }, cancellationToken);
        }

        internal async Task<(bool Enabled, bool Started)> ToggleAutoplayAsync(
            Audio8Player player,
            Audio8Db db,
            CancellationToken cancellationToken = default)
        {
            var (enabled, shouldStart, seed) = await player.LockedAsync(() =>
            {
                var next = player.ToggleAutoplay();
                if (!next)
                    player.ClearRadioBuffer();

                var startNow = next && !player.RepeatEnabled && player.CurrentTrack is null && player.Queue.IsEmpty;
                return Task.FromResult((next, startNow, player.NowPlayingTrack));
            }, cancellationToken).ConfigureAwait(false);

            if (!shouldStart)
                return (enabled, false);

            var started = await TryPlayRadioNextAsync(player, seed, db, cancellationToken).ConfigureAwait(false);
            return (enabled, started);
        }

        private bool CanPlayRadioLocked(Audio8Player player, long expectedEpoch, bool requireIdle) =>
            player is not null
            && player.AutoplayEnabled
            && player.RadioEpoch == expectedEpoch
            && !player.SilentMode
            && player.State is not PlayerState.Destroyed
            && !_states.IsVoteRunning(player.GuildId)
            && IsBotInVoice(player.GuildId)
            && GetVoiceListenerIds(player.GuildId).Count > 0
            && player.Queue.IsEmpty
            && (!requireIdle || (!player.RepeatEnabled && player.CurrentTrack is null));

        internal async Task<bool> TryPlayRadioNextAsync(
            Audio8Player player,
            LavalinkTrack seed,
            Audio8Db db,
            CancellationToken cancellationToken = default)
        {
            if (player is null)
                return false;

            var epoch = player.RadioEpoch;
            if (!CanPlayRadioLocked(player, epoch, requireIdle: true))
                return false;

            if (!_radioInFlight.TryAdd(player.GuildId, 0))
                return false;

            try
            {
                var next = await PickRadioTrackAsync(player, seed, db, cancellationToken).ConfigureAwait(false);
                if (next is null)
                    return false;

                return await player.LockedAsync(async () =>
                {
                    if (!CanPlayRadioLocked(player, epoch, requireIdle: true))
                        return false;

                    await player.PlayAsync(next, enqueue: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Радио не смогло подобрать трек g={player.GuildId}: {ex.Message}").ConfigureAwait(false);
                return false;
            }
            finally
            {
                _radioInFlight.TryRemove(player.GuildId, out _);
            }
        }

        private async Task<LavalinkTrack> PickRadioTrackAsync(
            Audio8Player player,
            LavalinkTrack seed,
            Audio8Db db,
            CancellationToken cancellationToken)
        {
            if (player.TryDequeueRadio(out var buffered))
                return buffered;

            if (seed is not null)
            {
                var videoId = await ResolveYouTubeVideoIdAsync(seed, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(videoId))
                {
                    var mix = await LoadAsync($"https://www.youtube.com/watch?v={videoId}&list=RD{videoId}", cancellationToken).ConfigureAwait(false);
                    if (mix.HasMatches)
                    {
                        var seedKey = TrackKey(seed);
                        var seen = new HashSet<string>(StringComparer.Ordinal) { seedKey };
                        var fresh = new List<LavalinkTrack>();

                        foreach (var track in mix.Tracks)
                        {
                            if (track is null
                                || track.Duration <= TimeSpan.FromSeconds(15)
                                || track.Duration >= TimeSpan.FromMinutes(20)
                                || string.Equals(track.Identifier, videoId, StringComparison.OrdinalIgnoreCase))
                                continue;

                            var key = TrackKey(track);
                            if (seen.Add(key) && !player.WasPlayedInSession(key))
                                fresh.Add(track);
                        }

                        if (fresh.Count > 0)
                        {
                            player.RefillRadioBuffer(fresh.Skip(1));
                            return fresh[0];
                        }
                    }
                }
            }

            if (db is not null)
            {
                var listeners = GetVoiceListenerIds(player.GuildId);
                var candidates = await db.GetRadioCandidatesAsync(player.GuildId, listeners, 25, cancellationToken).ConfigureAwait(false);
                var attempts = 0;

                foreach (var candidate in candidates)
                {
                    if (player.WasPlayedInSession(candidate.TrackKey))
                        continue;

                    if (++attempts > 5)
                        break;

                    var loaded = await LoadFirstAsync(candidate.Query, cancellationToken).ConfigureAwait(false);
                    if (loaded is not null
                        && loaded.Duration > TimeSpan.FromSeconds(15)
                        && loaded.Duration < TimeSpan.FromMinutes(20)
                        && !player.WasPlayedInSession(loaded))
                        return loaded;
                }
            }

            return null;
        }

        private async Task<string> ResolveYouTubeVideoIdAsync(LavalinkTrack track, CancellationToken cancellationToken)
        {
            if (string.Equals(track.SourceName, "youtube", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(track.Identifier))
                return track.Identifier;

            var query = Audio8SearchService.BuildQuery(track);
            if (string.IsNullOrWhiteSpace(query))
                return null;

            var found = await LoadFirstAsync(Prefixes.YouTube + query, cancellationToken).ConfigureAwait(false);
            return found is not null && string.Equals(found.SourceName, "youtube", StringComparison.OrdinalIgnoreCase)
                ? found.Identifier
                : null;
        }

        internal async Task<Audio8Skip> SkipAsync(Audio8Player player, int? position, Audio8Db db = null, CancellationToken cancellationToken = default)
        {
            var (result, tryRadio, seed, epoch) = await player.LockedAsync(async () =>
            {
                var skipCount = position.GetValueOrDefault(1);
                if (skipCount < 1)
                    return (Audio8Skip.Nothing, false, (LavalinkTrack)null, 0L);

                if (player.Queue.Count < skipCount)
                {
                    var radioEpoch = player.RadioEpoch;
                    var canRadio = !position.HasValue && CanPlayRadioLocked(player, radioEpoch, requireIdle: false);
                    return (Audio8Skip.Nothing, canRadio, canRadio ? (player.CurrentTrack ?? player.NowPlayingTrack) : null, radioEpoch);
                }

                var upcoming = player.Queue.ElementAtOrDefault(skipCount - 1)?.Track;
                if (upcoming is null)
                    return (Audio8Skip.Nothing, false, (LavalinkTrack)null, 0L);

                var replaced = player.CurrentTrack;
                await player.SkipAsync(skipCount, cancellationToken).ConfigureAwait(false);

                return (new Audio8Skip(true, replaced, upcoming), false, (LavalinkTrack)null, 0L);
            }, cancellationToken).ConfigureAwait(false);

            if (result.Ok || !tryRadio)
                return result;

            if (!_radioInFlight.TryAdd(player.GuildId, 0))
                return Audio8Skip.Nothing;

            try
            {
                var next = await PickRadioTrackAsync(player, seed, db, cancellationToken).ConfigureAwait(false);
                if (next is null)
                    return Audio8Skip.Nothing;

                return await player.LockedAsync(async () =>
                {
                    if (player.State is PlayerState.Destroyed
                        || player.SilentMode
                        || _states.IsVoteRunning(player.GuildId)
                        || !IsBotInVoice(player.GuildId))
                        return Audio8Skip.Nothing;

                    if (!player.Queue.IsEmpty && player.Queue[0].Track is { } queued)
                    {
                        var replacedQueued = player.CurrentTrack;
                        await player.SkipAsync(1, cancellationToken).ConfigureAwait(false);
                        return new Audio8Skip(true, replacedQueued, queued);
                    }

                    if (!CanPlayRadioLocked(player, epoch, requireIdle: false))
                        return Audio8Skip.Nothing;

                    var replaced = player.CurrentTrack;
                    await player.PlayAsync(next, enqueue: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                    return new Audio8Skip(true, replaced, next);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return Audio8Skip.Nothing;
            }
            finally
            {
                _radioInFlight.TryRemove(player.GuildId, out _);
            }
        }

        public Task<LavalinkTrack> PlayPreviousAsync(Audio8Player player, CancellationToken cancellationToken = default)
        {
            return player.LockedAsync(async () =>
            {
                if (!player.Queue.HasHistory || player.Queue.History.Count == 0)
                    return null;

                var historyIndex = player.Queue.History.Count - 1;
                var previous = player.Queue.History[historyIndex];
                var current = player.CurrentTrack;

                await player.Queue.History.RemoveAtAsync(historyIndex, cancellationToken).ConfigureAwait(false);

                if (current is not null)
                    await player.Queue.InsertAsync(0, new TrackQueueItem(new TrackReference(current)), CancellationToken.None).ConfigureAwait(false);

                try
                {
                    await player.PlayAsync(previous, enqueue: false, cancellationToken: cancellationToken).ConfigureAwait(false);
                    player.TouchState();
                    return previous.Track;
                }
                catch
                {
                    if (current is not null && player.Queue.Count > 0)
                        await player.Queue.RemoveAtAsync(0, CancellationToken.None).ConfigureAwait(false);
                    await player.Queue.History.AddAsync(previous, CancellationToken.None).ConfigureAwait(false);
                    player.TouchState();
                    throw;
                }
            }, cancellationToken);
        }

        public Task<string> ApplyFilterAsync(Audio8Player player, string preset, CancellationToken cancellationToken = default)
        {
            return player.LockedAsync(async () =>
            {
                var resolved = Audio8Filters.Resolve(preset);
                if (resolved is null)
                    return null;

                Audio8Filters.Apply(player.Filters, resolved);
                await player.Filters.CommitAsync(cancellationToken).ConfigureAwait(false);

                player.FilterPreset = resolved;
                player.TouchState();
                return resolved;
            }, cancellationToken);
        }

        public Task<IReadOnlyList<LavalinkTrack>> HoistAsync(
            Audio8Player player,
            IReadOnlyList<string> trackKeys,
            CancellationToken cancellationToken = default)
        {
            return player.LockedAsync<IReadOnlyList<LavalinkTrack>>(async () =>
            {
                if (trackKeys is null || trackKeys.Count == 0 || player.Queue.IsEmpty)
                    return [];

                var byKey = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
                for (var i = 0; i < player.Queue.Count; i++)
                {
                    var key = TrackKey(player.Queue[i].Track);
                    if (!byKey.TryGetValue(key, out var queue))
                        byKey[key] = queue = new Queue<int>();
                    queue.Enqueue(i);
                }

                var matched = new List<(int Index, ITrackQueueItem Item)>(trackKeys.Count);
                foreach (var key in trackKeys)
                {
                    if (byKey.TryGetValue(key, out var queue) && queue.TryDequeue(out var index))
                        matched.Add((index, player.Queue[index]));
                }

                if (matched.Count == 0)
                    return [];

                var alreadyAtFront = matched.Select((m, expected) => m.Index == expected).All(ok => ok);
                if (!alreadyAtFront)
                {
                    foreach (var index in matched.Select(m => m.Index).OrderByDescending(i => i))
                        await player.Queue.RemoveAtAsync(index, cancellationToken).ConfigureAwait(false);

                    for (var i = 0; i < matched.Count; i++)
                        await player.Queue.InsertAsync(i, matched[i].Item, CancellationToken.None).ConfigureAwait(false);

                    player.TouchState();
                }

                return matched.Select(m => m.Item.Track).ToArray();
            }, cancellationToken);
        }

        public Task<int> ShuffleAsync(Audio8Player player, CancellationToken cancellationToken = default)
        {
            return player.LockedAsync(async () =>
            {
                if (player.Queue.Count < 2)
                    return 0;

                await player.Queue.ShuffleAsync(cancellationToken).ConfigureAwait(false);
                await SpreadSameAuthorsAsync(player).ConfigureAwait(false);
                player.TouchState();

                return player.Queue.Count;
            }, cancellationToken);
        }

        private static async Task SpreadSameAuthorsAsync(Audio8Player player)
        {
            var items = player.Queue.ToList();
            if (items.Count < 2)
                return;

            var spread = SpreadAuthors(items);
            await player.Queue.ClearAsync(CancellationToken.None).ConfigureAwait(false);
            await player.Queue.AddRangeAsync(spread, CancellationToken.None).ConfigureAwait(false);
        }

        internal static List<ITrackQueueItem> SpreadAuthors(IReadOnlyList<ITrackQueueItem> items)
        {
            var buckets = new Dictionary<string, Queue<ITrackQueueItem>>(StringComparer.OrdinalIgnoreCase);
            var unknown = new Queue<ITrackQueueItem>();

            foreach (var item in items)
            {
                var author = item.Track?.Author?.Trim();
                if (string.IsNullOrWhiteSpace(author))
                {
                    unknown.Enqueue(item);
                    continue;
                }

                if (!buckets.TryGetValue(author, out var q))
                    buckets[author] = q = new Queue<ITrackQueueItem>();
                q.Enqueue(item);
            }

            var heap = new PriorityQueue<(string Author, Queue<ITrackQueueItem> Queue), int>();
            foreach (var (author, q) in buckets)
                heap.Enqueue((author, q), -q.Count);

            var spread = new List<ITrackQueueItem>(items.Count);
            string prevAuthor = null;

            while (heap.Count > 0 || unknown.Count > 0)
            {
                if (heap.Count == 0)
                {
                    spread.Add(unknown.Dequeue());
                    prevAuthor = null;
                    continue;
                }

                var top = heap.Dequeue();
                if (prevAuthor is not null && string.Equals(top.Author, prevAuthor, StringComparison.OrdinalIgnoreCase))
                {
                    if (heap.Count > 0)
                    {
                        var next = heap.Dequeue();
                        heap.Enqueue(top, -top.Queue.Count);
                        top = next;
                    }
                    else if (unknown.Count > 0)
                    {
                        heap.Enqueue(top, -top.Queue.Count);
                        spread.Add(unknown.Dequeue());
                        prevAuthor = null;
                        continue;
                    }
                }

                spread.Add(top.Queue.Dequeue());
                prevAuthor = top.Author;
                if (top.Queue.Count > 0)
                    heap.Enqueue(top, -top.Queue.Count);
            }

            return spread;
        }

        private static readonly float[][] BassBoostGains =
        [
            [],
            [0.18f, 0.20f, 0.22f, 0.18f, 0.12f, 0.06f],
            [0.32f, 0.38f, 0.42f, 0.34f, 0.22f, 0.12f, 0.04f, -0.02f],
            [0.45f, 0.55f, 0.62f, 0.52f, 0.35f, 0.20f, 0.08f, -0.04f, -0.06f]
        ];

        public static string BassBoostName(int level) => level switch
        {
            2 => "лёгкий",
            3 => "средний",
            4 => "жёсткий",
            _ => "выключен"
        };

        public Task SetBassBoostAsync(Audio8Player player, int level, CancellationToken cancellationToken = default)
        {
            level = Math.Clamp(level, Limits.MinBassBoost, Limits.MaxBassBoost);

            return player.LockedAsync(async () =>
            {
                if (level == Limits.MinBassBoost)
                {
                    player.Filters.Equalizer = null;
                }
                else
                {
                    var gains = BassBoostGains[level - 1];
                    var builder = Equalizer.CreateBuilder();

                    for (var band = 0; band < gains.Length; band++)
                        builder[band] = gains[band];

                    player.Filters.Equalizer = new EqualizerFilterOptions(builder.Build());
                }

                await player.Filters.CommitAsync(cancellationToken).ConfigureAwait(false);
                player.BassBoostLevel = level;
                player.TouchState();
            }, cancellationToken);
        }

        public async Task StopPlaybackAsync(Audio8Player player, CancellationToken cancellationToken = default)
        {
            var (finalNowPlaying, panels) = await PrepareFinalNowPlayingAndDetachAsync(player, reportSession: true, cancellationToken).ConfigureAwait(false);

            await player.LockedAsync(async () =>
            {
                player.RepeatMode = TrackRepeatMode.None;
                player.AutoplayEnabled = false;
                player.BumpRadioEpoch();
                player.ClearRadioBuffer();
                player.ResetSessionStats();
                await player.Queue.ClearAsync(cancellationToken).ConfigureAwait(false);
                await player.StopAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);

            if (finalNowPlaying is { } final)
            {
                try
                {
                    await ModifyAsync(final.Message, embed: final.Embed, clearControls: true).ConfigureAwait(false);
                    panels = panels.Where(msg => msg.Id != final.Message.Id).ToArray();
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException or OperationCanceledException)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Не смог обновить итог сессии {final.Message.Id}: {ex.Message}").ConfigureAwait(false);
                }
            }

            _ = ClearMessageControlsAsync(panels);
            _ = ClearVoiceStatusAsync(player.GuildId);
        }

        public async Task SendQueueAsync(Audio8Player player, ITextChannel channel, CancellationToken cancellationToken = default)
        {
            var snap = await player.LockedAsync(() =>
            {
                if (player.CurrentTrack is null)
                    return Task.FromResult<(LavalinkTrack Current, TimeSpan Pos, List<LavalinkTrack> Upcoming)?>(null);

                var upcoming = player.Queue
                    .Select(item => item.Track)
                    .Where(track => track is not null)
                    .ToList();

                return Task.FromResult<(LavalinkTrack Current, TimeSpan Pos, List<LavalinkTrack> Upcoming)?>(
                    (player.CurrentTrack, player.Position?.Position ?? TimeSpan.Zero, upcoming));
            }, cancellationToken).ConfigureAwait(false);

            if (snap is null)
            {
                await SendAsync(channel, await Audio8Embeds.Error("лист", "очередь пуста")).ConfigureAwait(false);
                return;
            }

            var pages = Audio8Embeds.Queue(snap.Value.Current, snap.Value.Pos, snap.Value.Upcoming, player.AutoplayEnabled);
            var canPick = snap.Value.Upcoming.Count >= Limits.MinQueueForPick;
            var controls = canPick ? Audio8Controls.QueuePick() : null;

            if (player.QueueMessage is { } existing &&
                existing.Channel.Id == channel.Id &&
                await IsStillVisibleAsync(channel, existing.Id).ConfigureAwait(false))
            {
                try
                {
                    await _pager.ReplaceAsync(existing, pages, decorate: controls).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException)
                {
                    player.QueueMessage = null;
                }
            }

            player.QueueMessage = await _pager.SendAsync(
                channel,
                pages,
                decorate: controls,
                scope: Audio8Scopes.Queue(player.GuildId)).ConfigureAwait(false);
        }

        private static async Task<bool> IsStillVisibleAsync(IMessageChannel channel, ulong messageId)
        {
            try
            {
                var recent = await channel
                    .GetMessagesAsync(Limits.QueueRefreshWindow)
                    .FlattenAsync()
                    .ConfigureAwait(false);

                return recent.Any(message => message.Id == messageId);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                return false;
            }
        }

        public Task<Audio8SkipQueuedResult> SkipToQueuedAsync(
            Audio8Player player,
            IReadOnlyList<string> trackKeys,
            CancellationToken cancellationToken = default)
        {
            return player.LockedAsync(async () =>
            {
                if (trackKeys is null || trackKeys.Count == 0)
                    return Audio8SkipQueuedResult.NotFound;

                var wanted = new HashSet<string>(trackKeys, StringComparer.Ordinal);
                if (player.CurrentTrack is { } current && wanted.Contains(TrackKey(current)))
                    return Audio8SkipQueuedResult.AlreadyPlaying;

                var index = -1;
                for (var i = 0; i < player.Queue.Count; i++)
                {
                    if (wanted.Contains(TrackKey(player.Queue[i].Track)))
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                    return Audio8SkipQueuedResult.NotFound;

                if (index > 0)
                {
                    var item = player.Queue[index];
                    await player.Queue.RemoveAtAsync(index, cancellationToken).ConfigureAwait(false);
                    await player.Queue.InsertAsync(0, item, CancellationToken.None).ConfigureAwait(false);
                }

                await player.SkipAsync(1, cancellationToken).ConfigureAwait(false);
                return Audio8SkipQueuedResult.Skipped;
            }, cancellationToken);
        }

        public Task<Audio8QueuePick> PickFromQueueAsync(
            Audio8Player player,
            IReadOnlyList<int> positions,
            bool playNow,
            bool dropBefore,
            CancellationToken cancellationToken = default)
        {
            return player.LockedAsync(async () =>
            {
                if (positions is null || positions.Count == 0)
                    return Audio8QueuePick.OutOfRange(player.Queue.Count, 0);

                var unique = positions.Distinct().ToArray();
                foreach (var pos in unique)
                {
                    if (pos < 1 || pos > player.Queue.Count)
                        return Audio8QueuePick.OutOfRange(player.Queue.Count, pos);
                }

                var selected = unique.Select(pos => (Index: pos - 1, Item: player.Queue[pos - 1])).ToArray();
                var removeIndices = new HashSet<int>(selected.Select(s => s.Index));
                var dropped = 0;

                if (dropBefore)
                {
                    var minIndex = selected.Min(s => s.Index);
                    for (var i = 0; i < minIndex; i++)
                    {
                        if (removeIndices.Add(i))
                            dropped++;
                    }
                }

                var alreadyAtFront = !dropBefore
                    && selected.Select((s, expected) => s.Index == expected).All(ok => ok);

                if (!alreadyAtFront)
                {
                    foreach (var index in removeIndices.OrderByDescending(i => i))
                        await player.Queue.RemoveAtAsync(index, cancellationToken).ConfigureAwait(false);

                    for (var i = 0; i < selected.Length; i++)
                        await player.Queue.InsertAsync(i, selected[i].Item, CancellationToken.None).ConfigureAwait(false);

                    player.TouchState();
                }

                if (playNow)
                    await player.SkipAsync(1, cancellationToken).ConfigureAwait(false);

                return Audio8QueuePick.Moved(selected.Select(s => s.Item.Track).ToArray(), playNow, dropped);
            }, cancellationToken);
        }

        public async Task SendEnqueuedAsync(
            IMessageChannel channel,
            ulong guildId,
            ulong requestedByUserId,
            LavalinkTrack track)
        {
            var message = await SendWithControlsAsync(
                channel,
                await Audio8Embeds.Enqueued(track).ConfigureAwait(false),
                Audio8Controls.Hoist(),
                requestedByUserId).ConfigureAwait(false);

            _states.AddHoist(new Audio8HoistState(
                guildId,
                message.Id,
                requestedByUserId,
                [TrackKey(track)],
                null,
                null,
                DateTimeOffset.UtcNow));
        }

        public async Task SendPlaylistEnqueuedAsync(
            IMessageChannel channel,
            ulong guildId,
            ulong requestedByUserId,
            Audio8PlayResult outcome)
        {
            var embed = await Audio8Embeds.PlaylistEnqueued(outcome).ConfigureAwait(false);
            if (outcome.HoistKeys is not { Length: > 0 })
            {
                await SendAsync(channel, embed).ConfigureAwait(false);
                return;
            }

            var message = await SendWithControlsAsync(
                channel,
                embed,
                Audio8Controls.Hoist(),
                requestedByUserId).ConfigureAwait(false);

            _states.AddHoist(new Audio8HoistState(
                guildId,
                message.Id,
                requestedByUserId,
                outcome.HoistKeys,
                outcome.PlaylistName,
                outcome.PlaylistUrl,
                DateTimeOffset.UtcNow));
        }

        public Task<IUserMessage> SendWithControlsAsync(
            IMessageChannel channel,
            Embed embed,
            Action<ComponentBuilder, int> controls,
            ulong? ownerId = null,
            string scope = null) =>
            _pager.SendAsync(channel, [embed], ownerId, decorate: controls, scope: scope);

        public Task<IUserMessage> SendAsync(IMessageChannel channel, Embed embed) =>
            _pager.SendAsync(channel, [embed]);

        public Task ModifyAsync(
            IUserMessage message,
            Embed embed = null,
            Action<ComponentBuilder, int> controls = null,
            bool clearControls = false) =>
            _pager.ModifyAsync(message, embed, controls, clearControls);

        public MessageComponent BuildControls(Action<ComponentBuilder, int> controls) =>
            _pager.BuildControls(controls);

        internal async Task EnforceTrackLimitsAsync(Audio8Db db = null, CancellationToken cancellationToken = default)
        {
            foreach (var player in _audio.Players.Players.OfType<Audio8Player>())
            {
                if (player.State is not PlayerState.Playing || player.SilentMode || _states.IsVoteRunning(player.GuildId))
                    continue;

                var candidate = player.CurrentTrack;
                if (candidate is null || candidate.Duration <= TimeSpan.Zero || candidate.Duration >= Timeouts.SuspiciousDuration)
                    continue;

                var position = player.Position?.Position;
                var speed = Math.Min((player.Filters.Timescale?.Speed ?? 1f) * (player.Filters.Timescale?.Rate ?? 1f), 1f);

                if (position is null || speed <= 0f || position.Value <= candidate.Duration / speed + Timeouts.OverrunTolerance)
                    continue;

                try
                {
                    var (acted, wasSkipped, tryRadio, overrunPos) = await player.LockedAsync(async () =>
                    {
                        if (player.State is not PlayerState.Playing || player.SilentMode || _states.IsVoteRunning(player.GuildId))
                            return (false, false, false, TimeSpan.Zero);

                        if (!ReferenceEquals(player.CurrentTrack, candidate))
                            return (false, false, false, TimeSpan.Zero);

                        var currentPos = player.Position?.Position ?? TimeSpan.Zero;
                        var currentSpeed = Math.Min((player.Filters.Timescale?.Speed ?? 1f) * (player.Filters.Timescale?.Rate ?? 1f), 1f);
                        if (currentSpeed <= 0f || currentPos <= candidate.Duration / currentSpeed + Timeouts.OverrunTolerance)
                            return (false, false, false, TimeSpan.Zero);

                        if (player.Queue.Count >= 1)
                        {
                            await player.SkipAsync(1, cancellationToken).ConfigureAwait(false);
                            return (true, true, false, currentPos);
                        }

                        var shouldRadio = player.AutoplayEnabled;
                        player.RepeatMode = TrackRepeatMode.None;
                        await player.Queue.ClearAsync(cancellationToken).ConfigureAwait(false);
                        await player.StopAsync(cancellationToken).ConfigureAwait(false);
                        return (true, false, shouldRadio, currentPos);
                    }, cancellationToken).ConfigureAwait(false);

                    if (!acted)
                        continue;

                    await LoggingService.LogWarningAsync(
                        LogSource,
                        $"Трек переиграл длительность g={player.GuildId}: {overrunPos:hh\\:mm\\:ss} из {candidate.Duration:hh\\:mm\\:ss}, скипаю \"{candidate.Title}\"");

                    var radioStarted = false;
                    if (tryRadio)
                        radioStarted = await TryPlayRadioNextAsync(player, candidate, db, cancellationToken).ConfigureAwait(false);

                    if (!wasSkipped && !radioStarted)
                        await ClearVoiceStatusAsync(player.GuildId).ConfigureAwait(false);

                    var channel = ResolveTextChannel(player);
                    if (channel is null)
                        continue;

                    var next = wasSkipped ? "перехожу дальше"
                        : radioStarted ? "радио переходит дальше"
                        : tryRadio ? "радио не нашло следующий трек, останавливаю"
                        : "очередь пуста, останавливаю";
                    await SendAsync(channel, await Audio8Embeds.Error(
                        "плеер",
                        $"{TrackLabel(candidate.Author, candidate.Title, candidate.Uri?.ToString())} переиграл свою длительность, {next}")).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    await LoggingService.LogWarningAsync(
                        LogSource,
                        $"Контроль длительности g={player.GuildId}: {ex.Message}").ConfigureAwait(false);
                }
            }
        }

        internal async Task CleanupGhostPlayersAsync(CancellationToken cancellationToken = default)
        {
            var players = _audio.Players.Players.OfType<Audio8Player>().ToArray();
            var activeGuilds = new HashSet<ulong>(players.Length);

            foreach (var player in players)
            {
                cancellationToken.ThrowIfCancellationRequested();
                activeGuilds.Add(player.GuildId);

                if (player.State is PlayerState.Destroyed || IsBotInVoice(player.GuildId))
                {
                    _ghostTicks.TryRemove(player.GuildId, out _);
                    continue;
                }

                var missed = _ghostTicks.AddOrUpdate(player.GuildId, 1, (_, count) => count + 1);
                if (missed < 2)
                    continue;

                await LoggingService.LogWarningAsync(
                    LogSource,
                    $"Плеер-призрак: бот не в войсе, сбрасываю g={player.GuildId}").ConfigureAwait(false);

                await HandleKickedAsync(player.GuildId, player).ConfigureAwait(false);
            }

            foreach (var guildId in _ghostTicks.Keys.ToArray())
            {
                if (!activeGuilds.Contains(guildId))
                    _ghostTicks.TryRemove(guildId, out _);
            }
        }

        internal (int Players, int Playing, int Queued, long SessionPlays, DateTimeOffset? LastSavedAtUtc) GetQuickStats()
        {
            var players = _audio.Players.Players.OfType<Audio8Player>().ToArray();
            return (
                players.Length,
                players.Count(player => player.State is PlayerState.Playing),
                players.Sum(player => player.Queue.Count),
                Interlocked.Read(ref _sessionPlays),
                _persistence.LastSavedAtUtc);
        }

        internal async Task<Audio8StatsContext> BuildStatsContextAsync(Audio8Db db)
        {
            var players = _audio.Players.Players.OfType<Audio8Player>().ToArray();
            var loadCount = Interlocked.Read(ref _loadCount);
            var loadTotalMs = Interlocked.Read(ref _loadTotalMs);
            var avgLoadMs = loadCount > 0 ? (int)(loadTotalMs / loadCount) : 0;
            var dbTotals = await db.GetTotalsAsync().ConfigureAwait(false);

            return new Audio8StatsContext(
                players.Length,
                players.Count(player => player.State is PlayerState.Playing),
                players.Sum(player => player.Queue.Count),
                Interlocked.Read(ref _sessionPlays),
                Interlocked.Read(ref _sessionErrors),
                Interlocked.Read(ref _sessionReserveSaves),
                loadCount,
                avgLoadMs,
                db.BufferedPlaysCount,
                db.FlushBackoffSeconds,
                dbTotals.Plays,
                dbTotals.Likes,
                dbTotals.Available,
                _persistence.LastSavedAtUtc,
                _persistence.LastSavedGuilds);
        }

        internal Task<Audio8State> CaptureStateAsync(CancellationToken cancellationToken = default) =>
            CaptureStateAsync(cancellationToken, force: false);

        internal Task<Audio8State> CaptureStateAsync(CancellationToken cancellationToken, bool force) =>
            CaptureStateCoreAsync(CaptureSnapshotsAsync, cancellationToken, force);

        internal async Task<Audio8State> CaptureStateCoreAsync(
            Func<CancellationToken, Task<List<Audio8GuildSnapshot>>> captureSnapshots,
            CancellationToken cancellationToken,
            bool force)
        {
            if (!force && TryGetCachedIdleState(out var cached))
                return cached;

            var idleBefore = TryComputeIdleKey(out var beforeSettingsVersion, out var beforeKey, out var allIdleBefore) && allIdleBefore;
            var state = new Audio8State
            {
                Guilds = CaptureGuildSettings(),
                Players = await captureSnapshots(cancellationToken).ConfigureAwait(false),
                StateVersion = Interlocked.Increment(ref _capturedStateSeq)
            };

            var idleAfter = TryComputeIdleKey(out var afterSettingsVersion, out var afterKey, out var allIdleAfter) && allIdleAfter;

            lock (_captureCacheLock)
            {
                if (idleBefore
                    && idleAfter
                    && beforeSettingsVersion == afterSettingsVersion
                    && beforeKey == afterKey)
                {
                    _cachedIdleState = (afterSettingsVersion, afterKey, state);
                }
                else
                {
                    _cachedIdleState = null;
                }
            }

            return state;
        }

        private bool TryGetCachedIdleState(out Audio8State cachedState)
        {
            if (!TryComputeIdleKey(out var settingsVersion, out var liveKey, out var allIdle) || !allIdle)
            {
                cachedState = null;
                return false;
            }

            lock (_captureCacheLock)
            {
                if (_cachedIdleState is { } cached
                    && cached.SettingsVersion == settingsVersion
                    && cached.LiveKey == liveKey)
                {
                    cachedState = cached.State;
                    return true;
                }
            }

            cachedState = null;
            return false;
        }

        private bool TryComputeIdleKey(out long settingsVersion, out int liveKey, out bool allIdle)
        {
            settingsVersion = Volatile.Read(ref _settingsVersion);
            var playersXor = 0;
            var playersSum = 0;
            var playerCount = 0;

            if (_audio is not null)
            {
                foreach (var player in _audio.Players.Players.OfType<Audio8Player>())
                {
                    if (player.VoiceChannelId == 0 || player.State is PlayerState.Destroyed)
                        continue;

                    var isPaused = player.IsPaused || player.State is PlayerState.Paused;
                    if (!isPaused && player.CurrentTrack is not null)
                    {
                        liveKey = 0;
                        allIdle = false;
                        return false;
                    }

                    playerCount++;
                    var h = new HashCode();
                    h.Add(player.GuildId);
                    h.Add(player.VoiceChannelId);
                    h.Add(player.TextChannelId);
                    h.Add(player.CurrentTrack?.Identifier);
                    h.Add(isPaused);
                    h.Add(player.State);
                    h.Add(player.SilentMode);
                    h.Add(player.Queue.Count);
                    h.Add(player.RepeatMode);
                    h.Add(player.AutoplayEnabled);
                    h.Add(player.Volume);
                    h.Add(player.BassBoostLevel);
                    h.Add(player.FilterPreset);
                    h.Add(player.NowPlayingMessage?.Id ?? 0);
                    h.Add(player.StateVersion);
                    h.Add(_states.IsVoteRunning(player.GuildId));
                    var code = h.ToHashCode();
                    playersXor ^= code;
                    playersSum += code;
                }
            }

            allIdle = true;
            liveKey = HashCode.Combine(settingsVersion, playerCount, playersXor, playersSum);
            return true;
        }

        internal void RestoreGuildSettings(IReadOnlyList<Audio8GuildSettings> settings)
        {
            foreach (var entry in settings)
            {
                if (!string.IsNullOrWhiteSpace(entry.SearchPrefix))
                    _searchPrefixes[entry.GuildId] = entry.SearchPrefix;

                _buttonLabels[entry.GuildId] = entry.ButtonLabels;
                _voiceStatusEnabled[entry.GuildId] = entry.VoiceStatus;

                if (entry.RecentPlaylists is not { Count: > 0 })
                    continue;

                var recent = _recentPlaylists.GetOrAdd(entry.GuildId, _ => []);

                lock (recent)
                {
                    recent.Clear();
                    recent.AddRange(entry.RecentPlaylists.Take(Limits.RecentPlaylistBuffer));
                }
            }

            MarkStateDirty();
        }

        private List<Audio8GuildSettings> CaptureGuildSettings()
        {
            var guildIds = _searchPrefixes.Keys
                .Concat(_buttonLabels.Keys)
                .Concat(_voiceStatusEnabled.Keys)
                .Concat(_recentPlaylists.Keys)
                .Distinct();
            var settings = new List<Audio8GuildSettings>();

            foreach (var guildId in guildIds)
            {
                var prefix = GetSearchPrefix(guildId);
                var buttonLabels = GetButtonLabels(guildId);
                var voiceStatus = GetVoiceStatus(guildId);
                var recent = GetRecentPlaylists(guildId);

                if (prefix == Prefixes.YouTube && buttonLabels && voiceStatus && recent.Count == 0)
                    continue;

                settings.Add(new Audio8GuildSettings
                {
                    GuildId = guildId,
                    SearchPrefix = prefix,
                    ButtonLabels = buttonLabels,
                    VoiceStatus = voiceStatus,
                    RecentPlaylists = recent.ToList()
                });
            }

            return settings;
        }

        internal async Task<List<Audio8GuildSnapshot>> CaptureSnapshotsAsync(CancellationToken cancellationToken = default)
        {
            var snapshots = new List<Audio8GuildSnapshot>();

            foreach (var player in _audio.Players.Players.OfType<Audio8Player>())
            {
                if (player.VoiceChannelId == 0 || player.State is PlayerState.Destroyed)
                    continue;

                if (_states.IsVoteRunning(player.GuildId))
                {
                    if (_states.TryGetVoteSnapshot(player.GuildId, out var voteSnapshot) && voteSnapshot is not null)
                        snapshots.Add(voteSnapshot);
                    continue;
                }

                if (player.SilentMode)
                    continue;

                try
                {
                    var snapshot = await player.LockedAsync(
                        () => Task.FromResult(player.CurrentTrack is null && player.Queue.IsEmpty ? null : Audio8Persistence.Capture(player)),
                        cancellationToken).ConfigureAwait(false);

                    if (snapshot is not null)
                        snapshots.Add(snapshot);
                }
                catch (ObjectDisposedException) { }
            }

            return snapshots;
        }

        internal async Task SaveSnapshotNowAsync(CancellationToken cancellationToken = default, bool force = false)
        {
            try
            {
                await _persistence.SaveAsync(ct => CaptureStateAsync(ct, force), cancellationToken, force).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Сохранение снимка не удалось: {ex.Message}").ConfigureAwait(false);
            }
        }

        public async Task<bool> SendNowPlayingAsync(Audio8Player player, ITextChannel channel, CancellationToken cancellationToken = default)
        {
            if (player?.CurrentTrack is not { } track || channel is null || player.State is PlayerState.Destroyed)
                return false;

            var sent = false;
            await player.RunNowPlayingAsync(async () =>
            {
                if (player.CurrentTrack is not { } activeTrack || player.State is PlayerState.Destroyed)
                    return;

                player.TextChannelId = channel.Id;
                var generation = player.NextNowPlayingGeneration();

                var previous = player.NowPlayingMessage;
                player.NowPlayingMessage = null;
                player.NowPlayingExpanded = false;

                var embed = await Audio8Embeds.NowPlaying(activeTrack, player).ConfigureAwait(false);
                var paused = player.IsPaused || player.State is PlayerState.Paused;
                var controls = Audio8Controls.NowPlaying(
                    player.RepeatEnabled,
                    expanded: false,
                    paused: paused,
                    showLabels: GetButtonLabels(player.GuildId),
                    autoplayEnabled: player.AutoplayEnabled);

                var created = await SendWithControlsAsync(channel, embed, controls).ConfigureAwait(false);
                if (player.State is PlayerState.Destroyed || player.NowPlayingGeneration != generation)
                {
                    _ = ClearMessageControlsAsync(created);
                    _ = ClearMessageControlsAsync(previous);
                    return;
                }

                player.NowPlayingMessage = created;
                player.NowPlayingTrack = activeTrack;
                player.MarkAnnounced(activeTrack);
                player.TouchState();
                _ = ClearMessageControlsAsync(previous);
                sent = true;
            }, cancellationToken).ConfigureAwait(false);

            return sent;
        }

        private Task ClearMessageControlsAsync(params IUserMessage[] messages) =>
            ClearMessageControlsAsync(CancellationToken.None, messages);

        private async Task ClearMessageControlsAsync(CancellationToken cancellationToken, params IUserMessage[] messages)
        {
            var tasks = new List<Task>(messages.Length);
            foreach (var message in messages)
            {
                if (message is not null)
                    tasks.Add(ClearOneAsync(message));
            }

            if (tasks.Count == 0)
                return;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            try { await Task.WhenAll(tasks).WaitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }

            async Task ClearOneAsync(IUserMessage msg)
            {
                try { await ModifyAsync(msg, clearControls: true).ConfigureAwait(false); }
                catch (HttpException ex) when (ex.HttpCode == System.Net.HttpStatusCode.NotFound || ex.DiscordCode == DiscordErrorCode.UnknownMessage) { }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { }
                catch (Exception ex)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Не смог убрать кнопки с сообщения {msg.Id}: {ex.Message}").ConfigureAwait(false);
                }
            }
        }

        private async Task RestoreNowPlayingPanelAsync(
            Audio8Player player,
            ITextChannel channel,
            ulong previousMessageId,
            CancellationToken cancellationToken)
        {
            if (previousMessageId != 0)
            {
                IUserMessage existing = null;
                var nearBottom = false;

                try
                {
                    existing = await channel.GetMessageAsync(previousMessageId).ConfigureAwait(false) as IUserMessage;
                    if (existing is not null)
                    {
                        var recent = await channel.GetMessagesAsync(limit: 3).FlattenAsync().ConfigureAwait(false);
                        nearBottom = recent.Any(message => message.Id == existing.Id);
                    }
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException or OperationCanceledException) { }

                if (existing is not null)
                {
                    if (nearBottom)
                    {
                        var revived = false;
                        await player.RunNowPlayingAsync(async () =>
                        {
                            if (player.CurrentTrack is not { } activeTrack || player.State is PlayerState.Destroyed)
                                return;

                            player.TextChannelId = channel.Id;
                            player.NowPlayingExpanded = false;
                            player.NextNowPlayingGeneration();

                            var embed = await Audio8Embeds.NowPlaying(activeTrack, player).ConfigureAwait(false);
                            var paused = player.IsPaused || player.State is PlayerState.Paused;
                            var controls = Audio8Controls.NowPlaying(
                                player.RepeatEnabled,
                                expanded: false,
                                paused: paused,
                                showLabels: GetButtonLabels(player.GuildId),
                                autoplayEnabled: player.AutoplayEnabled);

                            try
                            {
                                await ModifyAsync(existing, embed, controls).ConfigureAwait(false);
                                player.NowPlayingMessage = existing;
                                player.NowPlayingTrack = activeTrack;
                                player.MarkAnnounced(activeTrack);
                                player.TouchState();
                                revived = true;
                            }
                            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
                        }, cancellationToken).ConfigureAwait(false);

                        if (revived)
                            return;
                    }
                    else
                    {
                        await ClearMessageControlsAsync(cancellationToken, existing).ConfigureAwait(false);
                    }
                }
            }

            await SendNowPlayingAsync(player, channel, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<Audio8RestoreResult> RestoreAsync(Audio8GuildSnapshot snapshot, CancellationToken cancellationToken = default)
        {
            var (voiceChannel, guildConnected) = await WaitForVoiceChannelAsync(snapshot, cancellationToken).ConfigureAwait(false);
            if (voiceChannel is null)
                return guildConnected ? Audio8RestoreResult.Skipped : Audio8RestoreResult.Retry;

            if (GetPlayer(snapshot.GuildId) is { State: not PlayerState.Destroyed } existing
                && (existing.CurrentTrack is not null || !existing.Queue.IsEmpty))
                return Audio8RestoreResult.Skipped;

            var player = await JoinAsync(voiceChannel, snapshot.TextChannelId, cancellationToken).ConfigureAwait(false);
            player.RestoreSessionStats(snapshot.SessionTracks, snapshot.SessionListenedMs);
            player.SilentMode = true;
            LavalinkTrack restoredTrack = null;

            try
            {
                await player.LockedAsync(async () =>
                {
                    var queued = snapshot.Queue
                        .Select(Audio8Persistence.TryParseTrack)
                        .Where(track => track is not null)
                        .Select(track => new TrackQueueItem(new TrackReference(track)))
                        .ToArray();

                    var current = Audio8Persistence.TryParseTrack(snapshot.CurrentTrack);
                    var start = TimeSpan.FromMilliseconds(Math.Max(0, snapshot.PositionMs));

                    if (current is null && queued.Length > 0)
                    {
                        current = ((ITrackQueueItem)queued[0]).Track;
                        queued = queued[1..];
                        start = TimeSpan.Zero;
                    }

                    if (queued.Length > 0)
                        await player.Queue.AddRangeAsync(queued, cancellationToken).ConfigureAwait(false);

                    player.RepeatMode = snapshot.RepeatMode;
                    player.AutoplayEnabled = snapshot.Autoplay;

                    if (snapshot.Volume > 0)
                        await player.SetVolumeAsync(snapshot.Volume, cancellationToken).ConfigureAwait(false);

                    if (current is null)
                        return;

                    restoredTrack = current;
                    player.MarkPlayedInSession(current);
                    player.RestoredTrackId = current.Identifier;
                    player.RestoredAt = DateTimeOffset.UtcNow;

                    var properties = current.IsSeekable && start > TimeSpan.Zero
                        ? new TrackPlayProperties(StartPosition: start)
                        : default;

                    var started = snapshot.Paused
                        ? player.WaitForTrackStartAsync(Timeouts.TrackStartTimeout, cancellationToken)
                        : Task.CompletedTask;

                    await player.PlayAsync(current, enqueue: false, properties, cancellationToken).ConfigureAwait(false);

                    if (snapshot.Paused)
                    {
                        await started.ConfigureAwait(false);

                        if (!player.IsPaused && player.State is not PlayerState.Paused)
                            await player.PauseAsync(cancellationToken).ConfigureAwait(false);

                        if (current.IsSeekable && start > TimeSpan.Zero)
                        {
                            var drifted = (player.Position?.Position ?? TimeSpan.Zero) - start;
                            if (drifted.Duration() > TimeSpan.FromMilliseconds(500))
                                await player.SeekAsync(start, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }, cancellationToken).ConfigureAwait(false);

                if (snapshot.BassBoostLevel > Limits.MinBassBoost)
                    await SetBassBoostAsync(player, snapshot.BassBoostLevel, cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(snapshot.FilterPreset) && snapshot.FilterPreset != Filters.None)
                    await ApplyFilterAsync(player, snapshot.FilterPreset, cancellationToken).ConfigureAwait(false);

                if (snapshot.Paused && restoredTrack is not null && !player.IsPaused && player.State is not PlayerState.Paused)
                    await player.PauseAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (restoredTrack is not null)
                    player.MarkAnnounced(restoredTrack);
                player.SilentMode = false;
                if (restoredTrack is not null)
                    player.MarkRestoredSessionTrack(restoredTrack, listening: !snapshot.Paused);
                player.TouchState();
            }

            if (restoredTrack is not null && ResolveTextChannel(player) is { } textChannel)
                await RestoreNowPlayingPanelAsync(player, textChannel, snapshot.NowPlayingMessageId, cancellationToken).ConfigureAwait(false);

            if (restoredTrack is not null)
                _ = SyncVoiceStatusAsync(player, restoredTrack);

            return Audio8RestoreResult.Restored;
        }

        private async Task<(IVoiceChannel Channel, bool GuildConnected)> WaitForVoiceChannelAsync(
            Audio8GuildSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            var deadline = DateTimeOffset.UtcNow + Timeouts.GuildWaitTimeout;

            while (true)
            {
                var guild = _client.GetGuild(snapshot.GuildId);

                if (guild is { IsConnected: true })
                {
                    if (guild.GetVoiceChannel(snapshot.VoiceChannelId) is { } channel
                        && channel.ConnectedUsers.Any(user => !user.IsBot))
                        return (channel, true);

                    return (null, true);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                    return (null, false);

                await Task.Delay(Timeouts.GuildWaitStep, cancellationToken).ConfigureAwait(false);
            }
        }

        public static bool IsInSameVoice(IUser user, Audio8Player player) =>
            user is IVoiceState { VoiceChannel: { } channel } && channel.Id == player.VoiceChannelId;

        public ITextChannel ResolveTextChannel(Audio8Player player) =>
            player.TextChannelId != 0 && _client.GetChannel(player.TextChannelId) is ITextChannel channel ? channel : null;

        public IReadOnlyList<ulong> GetVoiceListenerIds(ulong guildId)
        {
            var channel = _client.GetGuild(guildId)?.CurrentUser?.VoiceChannel;
            if (channel is null)
                return [];

            return channel.ConnectedUsers
                .Where(user => !user.IsBot)
                .Select(user => user.Id)
                .ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopCleanupAsync(); }
            finally { Dispose(); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            var cts = Interlocked.Exchange(ref _cleanupCts, null);
            if (cts is not null)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
                cts.Dispose();
            }
        }
    }

    public readonly record struct Audio8RecentPlaylist(string Name, string Url, DateTimeOffset AddedAt);

    public readonly record struct Audio8Skip(bool Ok, LavalinkTrack Replaced, LavalinkTrack Upcoming)
    {
        public static Audio8Skip Nothing => new(false, null, null);
    }

    public enum Audio8SkipQueuedResult
    {
        Skipped,
        AlreadyPlaying,
        NotFound
    }

    public readonly record struct Audio8QueuePick(
        bool Found,
        IReadOnlyList<LavalinkTrack> Tracks,
        bool PlayingNow,
        int Dropped,
        int QueueCount,
        int BadPosition)
    {
        public LavalinkTrack Track => Tracks is { Count: > 0 } ? Tracks[0] : null;

        public static Audio8QueuePick OutOfRange(int queueCount, int badPosition) =>
            new(false, [], false, 0, queueCount, badPosition);

        public static Audio8QueuePick Moved(IReadOnlyList<LavalinkTrack> tracks, bool playingNow, int dropped) =>
            new(true, tracks, playingNow, dropped, 0, 0);
    }

    public readonly record struct Audio8PlayResult(Audio8PlayKind Kind, LavalinkTrack Track, string PlaylistName)
    {
        public string PlaylistUrl { get; init; }

        public int Added { get; init; }

        public int Skipped { get; init; }

        public string[] HoistKeys { get; init; }

        public static Audio8PlayResult Nothing => new(Audio8PlayKind.Nothing, null, null);

        public static Audio8PlayResult Started(LavalinkTrack track) => new(Audio8PlayKind.Started, track, null);

        public static Audio8PlayResult Enqueued(LavalinkTrack track) => new(Audio8PlayKind.Enqueued, track, null);

        public static Audio8PlayResult Playlist(string name, string url, int added, int skipped, string[] hoistKeys = null) =>
            new(Audio8PlayKind.Playlist, null, name) { PlaylistUrl = url, Added = added, Skipped = skipped, HoistKeys = hoistKeys };
    }

    public enum Audio8PlayKind
    {
        Nothing,
        Started,
        Enqueued,
        Playlist
    }
}
