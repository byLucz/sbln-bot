using Discord;
using Discord.Interactions;
using Discord.Net;
using Discord.WebSocket;
using Lavalink4NET;
using Lavalink4NET.Events;
using Lavalink4NET.Events.Players;
using Lavalink4NET.Players;
using Lavalink4NET.Players.Queued;
using Lavalink4NET.Rest.Entities.Usage;
using Lavalink4NET.Tracks;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal sealed record Audio8HoistState(
        ulong GuildId,
        ulong MessageId,
        ulong RequestedByUserId,
        string[] TrackKeys,
        string PlaylistName,
        string PlaylistUrl,
        DateTimeOffset CreatedAtUtc);

    internal sealed record Audio8PickState(
        ulong GuildId,
        ulong MessageId,
        ulong RequestedByUserId,
        IReadOnlyList<LavalinkTrack> Picks,
        DateTimeOffset CreatedAtUtc);

    internal sealed record Audio8VoteSkipState(
        ulong GuildId,
        TimeSpan AnnounceDuration,
        TaskCompletionSource<bool> Skip);

    internal sealed record Audio8SkipState(
        ulong GuildId,
        ulong MessageId,
        ulong RequestedByUserId,
        string[] TrackKeys,
        DateTimeOffset CreatedAtUtc);

    internal sealed class Audio8MessageStates
    {
        private const int MaxEntries = 200;

        private sealed class VoteSession(ulong messageId, CancellationTokenSource cts)
        {
            public ulong MessageId { get; } = messageId;
            public CancellationTokenSource Cts { get; } = cts;
            public Audio8GuildSnapshot Snapshot { get; set; }
        }

        private sealed class TimedStateMap<T>(Func<T, ulong> guildId, Func<T, DateTimeOffset> createdAt)
        {
            private readonly ConcurrentDictionary<ulong, T> _map = new();

            public int Count => _map.Count;

            public void Add(ulong id, T state)
            {
                if (_map.Count >= MaxEntries)
                {
                    foreach (var pair in _map.ToArray().OrderBy(p => createdAt(p.Value)).Take(Math.Max(1, _map.Count - MaxEntries + 20)))
                        _map.TryRemove(pair);
                }

                _map[id] = state;
            }

            public bool TryGet(ulong id, out T state) => _map.TryGetValue(id, out state);

            public bool TryRemove(ulong id, T state) => _map.TryRemove(new KeyValuePair<ulong, T>(id, state));

            public void Remove(ulong id) => _map.TryRemove(id, out _);

            public void DropGuild(ulong guild)
            {
                foreach (var pair in _map.ToArray())
                    if (guildId(pair.Value) == guild)
                        _map.TryRemove(pair);
            }

            public void RemoveStale(DateTimeOffset now)
            {
                foreach (var pair in _map.ToArray())
                    if (now - createdAt(pair.Value) > Timeouts.MessageStateLifetime)
                        _map.TryRemove(pair);
            }
        }

        private readonly TimedStateMap<Audio8HoistState> _hoists = new(static x => x.GuildId, static x => x.CreatedAtUtc);
        private readonly TimedStateMap<Audio8PickState> _picks = new(static x => x.GuildId, static x => x.CreatedAtUtc);
        private readonly TimedStateMap<Audio8VoteSkipState> _voteSkips = new(static x => x.GuildId, static _ => DateTimeOffset.MaxValue);
        private readonly TimedStateMap<Audio8SkipState> _skips = new(static x => x.GuildId, static x => x.CreatedAtUtc);
        private readonly TimedStateMap<(ulong GuildId, Audio8RecentPlaylist[] Items, DateTimeOffset CreatedAtUtc)> _recentMessages =
            new(static x => x.GuildId, static x => x.CreatedAtUtc);
        private readonly ConcurrentDictionary<ulong, VoteSession> _voteSessions = new();

        public int ActiveVotesCount => _voteSessions.Count;
        public int ActiveControlsCount => _hoists.Count + _picks.Count + _skips.Count + _recentMessages.Count;

        public void AddHoist(Audio8HoistState s) => _hoists.Add(s.MessageId, s);
        public bool TryGetHoist(ulong id, out Audio8HoistState s) => _hoists.TryGet(id, out s);
        public bool TryRemoveHoist(Audio8HoistState s) => _hoists.TryRemove(s.MessageId, s);
        public void RemoveHoist(ulong id) => _hoists.Remove(id);

        public void AddPick(Audio8PickState s) => _picks.Add(s.MessageId, s);
        public bool TryGetPick(ulong id, out Audio8PickState s) => _picks.TryGet(id, out s);
        public bool TryRemovePick(Audio8PickState s) => _picks.TryRemove(s.MessageId, s);
        public void RemovePick(ulong id) => _picks.Remove(id);

        public void AddVoteSkip(ulong id, Audio8VoteSkipState s) => _voteSkips.Add(id, s);
        public bool TryGetVoteSkip(ulong id, out Audio8VoteSkipState s) => _voteSkips.TryGet(id, out s);
        public bool TryRemoveVoteSkip(ulong id, Audio8VoteSkipState s) => _voteSkips.TryRemove(id, s);
        public void RemoveVoteSkip(ulong id) => _voteSkips.Remove(id);

        public void AddSkip(Audio8SkipState s) => _skips.Add(s.MessageId, s);
        public bool TryGetSkip(ulong id, out Audio8SkipState s) => _skips.TryGet(id, out s);
        public bool TryRemoveSkip(Audio8SkipState s) => _skips.TryRemove(s.MessageId, s);
        public void RemoveSkip(ulong id) => _skips.Remove(id);

        public void AddRecent(ulong messageId, ulong guildId, IReadOnlyList<Audio8RecentPlaylist> items) =>
            _recentMessages.Add(messageId, (guildId, items.ToArray(), DateTimeOffset.UtcNow));

        public bool TryGetRecent(ulong messageId, out Audio8RecentPlaylist[] items)
        {
            if (_recentMessages.TryGet(messageId, out var entry))
            {
                items = entry.Items;
                return true;
            }
            items = null;
            return false;
        }

        public bool TryStartVoteSession(ulong guildId, ulong messageId, out CancellationToken token)
        {
            var fresh = new CancellationTokenSource();
            token = fresh.Token;

            if (_voteSessions.TryAdd(guildId, new VoteSession(messageId, fresh)))
                return true;

            fresh.Dispose();
            token = CancellationToken.None;
            return false;
        }

        public void SetVoteSnapshot(ulong guildId, ulong messageId, Audio8GuildSnapshot snapshot)
        {
            if (snapshot is not null && _voteSessions.TryGetValue(guildId, out var current) && current.MessageId == messageId)
                current.Snapshot = snapshot;
        }

        public bool TryGetVoteSnapshot(ulong guildId, out Audio8GuildSnapshot snapshot)
        {
            snapshot = _voteSessions.TryGetValue(guildId, out var current) ? current.Snapshot : null;
            return snapshot is not null;
        }

        public void EndVoteSession(ulong guildId, ulong messageId)
        {
            if (_voteSessions.TryGetValue(guildId, out var current)
                && current.MessageId == messageId
                && _voteSessions.TryRemove(new KeyValuePair<ulong, VoteSession>(guildId, current)))
            {
                try { current.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
                current.Cts.Dispose();
            }
        }

        public bool IsVoteRunning(ulong guildId) => _voteSessions.ContainsKey(guildId);

        public void DropGuild(ulong guildId)
        {
            _hoists.DropGuild(guildId);
            _picks.DropGuild(guildId);
            _voteSkips.DropGuild(guildId);
            _skips.DropGuild(guildId);
            _recentMessages.DropGuild(guildId);

            if (_voteSessions.TryGetValue(guildId, out var vote))
            {
                try { vote.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        public void RemoveStale()
        {
            var now = DateTimeOffset.UtcNow;
            _hoists.RemoveStale(now);
            _picks.RemoveStale(now);
            _skips.RemoveStale(now);
            _recentMessages.RemoveStale(now);
        }
    }

    internal static class Audio8Controls
    {
        public static Action<ComponentBuilder, int> NowPlaying(
            bool repeatEnabled,
            bool expanded = false,
            bool paused = false,
            bool showLike = false,
            int likeCount = 0,
            bool showLabels = true,
            bool autoplayEnabled = false) => (builder, _) =>
        {
            builder.WithButton(
                showLabels ? Labels.Skip : null,
                $"{Controls.NowPlaying}:skip",
                ButtonStyle.Secondary,
                new Emoji(Emojis.Skip));
            builder.WithButton(
                showLabels ? Labels.Loop : null,
                $"{Controls.NowPlaying}:loop",
                repeatEnabled ? ButtonStyle.Success : ButtonStyle.Secondary,
                new Emoji(Emojis.Loop));
            builder.WithButton(
                showLabels ? Labels.Queue : null,
                $"{Controls.NowPlaying}:queue",
                ButtonStyle.Secondary,
                new Emoji(Emojis.Queue));
            builder.WithButton(
                null,
                $"{Controls.NowPlaying}:menu",
                expanded ? ButtonStyle.Primary : ButtonStyle.Secondary,
                new Emoji(Emojis.Menu));

            if (!expanded)
                return;

            builder.WithButton(
                showLabels ? Labels.Previous : null,
                $"{Controls.NowPlaying}:previous",
                ButtonStyle.Secondary,
                new Emoji(Emojis.Previous),
                row: 1);
            builder.WithButton(
                showLabels ? (paused ? Labels.Resume : Labels.Pause) : null,
                $"{Controls.NowPlaying}:pause",
                paused ? ButtonStyle.Success : ButtonStyle.Secondary,
                new Emoji(paused ? Emojis.Resume : Emojis.Pause),
                row: 1);
            builder.WithButton(
                showLabels ? Labels.Radio : null,
                $"{Controls.NowPlaying}:radio",
                autoplayEnabled ? ButtonStyle.Success : ButtonStyle.Secondary,
                new Emoji(Emojis.Radio),
                row: 1);

            if (showLike)
            {
                var label = showLabels
                    ? (likeCount > 0 ? $"{Labels.Like} ({likeCount})" : Labels.Like)
                    : (likeCount > 0 ? likeCount.ToString() : null);

                builder.WithButton(
                    label,
                    $"{Controls.NowPlaying}:like",
                    ButtonStyle.Secondary,
                    new Emoji(Emojis.Like),
                    row: 1);
            }
        };

        public static Action<ComponentBuilder, int> LikesCard(ulong ownerId) => (builder, _) =>
        {
            builder.WithButton(Labels.PlayNow, $"{Controls.LikesPlay}:{ownerId}", ButtonStyle.Secondary, new Emoji(Emojis.Resume));
            builder.WithButton(Labels.Export, $"{Controls.LikesExport}:{ownerId}", ButtonStyle.Secondary, new Emoji(Emojis.Export));
        };

        public static Action<ComponentBuilder, int> Hoist() => (builder, _) =>
            builder.WithButton(Labels.Hoist, Controls.Hoist, ButtonStyle.Secondary, new Emoji(Emojis.Hoist));

        public static Action<ComponentBuilder, int> Picks(int count) => Numbered(Controls.Pick, count);

        public static Action<ComponentBuilder, int> VoteSkip() => (builder, _) =>
            builder.WithButton(Labels.VoteSkip, Controls.VoteSkip, ButtonStyle.Secondary, new Emoji(Emojis.Skip));

        public static Action<ComponentBuilder, int> SkipToTrack() => (builder, _) =>
            builder.WithButton(Labels.PlayNow, Controls.SkipToTrack, ButtonStyle.Secondary, new Emoji(Emojis.Skip));

        public static Action<ComponentBuilder, int> RecentPlaylists(int count) => Numbered(Controls.RecentPlaylist, count);

        public static Action<ComponentBuilder, int> QueuePick() => (builder, _) =>
            builder.WithButton(Labels.QueuePick, Controls.QueuePick, ButtonStyle.Secondary, new Emoji("🎯"), row: 1);

        public static Action<ComponentBuilder, int> Config(string searchPrefix, bool buttonLabels, bool voiceStatus) => (builder, _) =>
        {
            var sourceMenu = new SelectMenuBuilder()
                .WithCustomId($"{Controls.Config}:source")
                .WithPlaceholder("Источник поиска по умолчанию")
                .WithOptions(Audio8Query.Fallbacks
                    .Select(s => new SelectMenuOptionBuilder(s.Name, s.Prefix, isDefault: s.Prefix == searchPrefix))
                    .ToList());

            builder.WithSelectMenu(sourceMenu, row: 0);
            builder.WithButton(
                "Подписи кнопок",
                $"{Controls.Config}:labels",
                buttonLabels ? ButtonStyle.Success : ButtonStyle.Secondary,
                new Emoji("🏷️"),
                row: 1);
            builder.WithButton(
                "Статус войса",
                $"{Controls.Config}:vstatus",
                voiceStatus ? ButtonStyle.Success : ButtonStyle.Secondary,
                new Emoji("🔊"),
                row: 1);
        };

        private static Action<ComponentBuilder, int> Numbered(string prefix, int count) => (builder, _) =>
        {
            for (var index = 0; index < count; index++)
                builder.WithButton(null, $"{prefix}:{index}", ButtonStyle.Secondary, new Emoji(Emojis.Numbers[index]));
        };
    }

    internal sealed class Audio8Interactions : IDisposable
    {
        private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ReserveCooldown = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan FailureDedupeWindow = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ProblemReportCooldown = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan StaleEntryLifetime = TimeSpan.FromMinutes(10);

        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastRecovery = new();
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastReserve = new();
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastProblemReport = new();
        private readonly ConcurrentDictionary<ulong, byte> _reserveInFlight = new();
        private readonly ConcurrentDictionary<ulong, (string Key, DateTimeOffset At)> _recentFailures = new();
        private readonly ConcurrentDictionary<ulong, (int Count, DateTimeOffset At)> _radioFailureStreak = new();

        private readonly IAudioService _audio;
        private readonly Audio8Service _service;
        private readonly Audio8SearchService _search;
        private readonly Audio8Reserve _reserve;
        private readonly Audio8LikesService _likes;
        private readonly Audio8Db _db;
        private bool _disposed;

        public Audio8Interactions(
            IAudioService audio,
            Audio8Service service,
            Audio8SearchService search,
            Audio8Reserve reserve,
            Audio8LikesService likes,
            Audio8Db db)
        {
            _audio = audio;
            _service = service;
            _search = search;
            _reserve = reserve;
            _likes = likes;
            _db = db;
            _audio.TrackStarted += OnTrackStartedAsync;
            _audio.TrackEnded += OnTrackEndedAsync;
            _audio.TrackException += OnTrackExceptionAsync;
            _audio.TrackStuck += OnTrackStuckAsync;
            _service.RegisterCleanup(PruneStale);
        }

        private void PruneStale()
        {
            var cutoff = DateTimeOffset.UtcNow - StaleEntryLifetime;
            PruneOlder(_lastRecovery, static v => v, cutoff);
            PruneOlder(_lastReserve, static v => v, cutoff);
            PruneOlder(_lastProblemReport, static v => v, cutoff);
            PruneOlder(_recentFailures, static v => v.At, cutoff);
            PruneOlder(_radioFailureStreak, static v => v.At, cutoff);

            static void PruneOlder<T>(ConcurrentDictionary<ulong, T> map, Func<T, DateTimeOffset> getAt, DateTimeOffset cutoff)
            {
                foreach (var pair in map.ToArray())
                    if (getAt(pair.Value) < cutoff)
                        map.TryRemove(pair);
            }
        }

        private async Task OnTrackStartedAsync(object sender, TrackStartedEventArgs args)
        {
            if (args.Player is not Audio8Player player || player.State is PlayerState.Destroyed || !_service.IsBotInVoice(player.GuildId))
                return;

            var trackKey = Audio8Service.TrackKey(args.Track);
            if (_recentFailures.TryGetValue(player.GuildId, out var failed)
                && failed.Key == trackKey
                && DateTimeOffset.UtcNow - failed.At < FailureDedupeWindow)
                return;

            if (player.CurrentTrack is { } current && Audio8Service.TrackKey(current) != trackKey)
                return;

            _radioFailureStreak.TryRemove(player.GuildId, out _);

            if (!player.SilentMode)
            {
                player.RecordSessionTrackStart(args.Track);
                player.MarkPlayedInSession(args.Track);
                _ = _service.SyncVoiceStatusAsync(player, args.Track);
            }

            var kind = player.ClassifyAnnouncement(args.Track);
            if (kind is Audio8Announcement.None)
                return;

            _service.RecordTrackStarted();
            _db.EnqueuePlay(player.GuildId, args.Track, _service.GetVoiceListenerIds(player.GuildId));

            var channel = _service.ResolveTextChannel(player);
            if (channel is null)
                return;

            try
            {
                await player.RunNowPlayingAsync(async () =>
                {
                    if (player.State is PlayerState.Destroyed || !_service.IsBotInVoice(player.GuildId))
                        return;

                    var generation = player.NextNowPlayingGeneration();
                    var embed = await Audio8Embeds.NowPlaying(args.Track, player).ConfigureAwait(false);

                    var showLabels = _service.GetButtonLabels(player.GuildId);

                    if (kind is Audio8Announcement.Repeat && player.NowPlayingMessage is { } existing)
                    {
                        player.NowPlayingTrack = args.Track;
                        var showLike = player.NowPlayingExpanded && Audio8LikesService.Configured && Audio8LikesService.SupportsTrack(args.Track);
                        var likeCount = showLike ? await _likes.CountLikesAsync(args.Track).ConfigureAwait(false) : 0;
                        var repeatControls = Audio8Controls.NowPlaying(player.RepeatEnabled, player.NowPlayingExpanded, player.State is PlayerState.Paused, showLike, likeCount, showLabels, player.AutoplayEnabled);
                        await _service.ModifyAsync(existing, embed, repeatControls).ConfigureAwait(false);
                        return;
                    }

                    var previous = player.NowPlayingMessage;
                    player.NowPlayingMessage = null;
                    player.NowPlayingTrack = null;
                    player.NowPlayingExpanded = false;
                    var controls = Audio8Controls.NowPlaying(player.RepeatEnabled, false, showLabels: showLabels, autoplayEnabled: player.AutoplayEnabled);
                    var created = await _service.SendWithControlsAsync(channel, embed, controls).ConfigureAwait(false);

                    if (player.State is PlayerState.Destroyed || player.NowPlayingGeneration != generation)
                    {
                        _ = ClearControlsAsync(created);
                        _ = ClearControlsAsync(previous);
                        return;
                    }

                    player.NowPlayingMessage = created;
                    player.NowPlayingTrack = args.Track;
                    player.TouchState();
                    _ = ClearControlsAsync(previous);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(
                    LogSource,
                    $"Не удалось показать NowPlaying g={player.GuildId}: {ex.Message}");
            }
        }

        private Task OnTrackEndedAsync(object sender, TrackEndedEventArgs args)
        {
            if (args.Reason is not Lavalink4NET.Protocol.Payloads.Events.TrackEndReason.Finished
                || args.Player is not Audio8Player player
                || player.RepeatEnabled
                || player.SilentMode
                || player.State is PlayerState.Destroyed
                || !player.Queue.IsEmpty
                || _service.IsVoteRunning(player.GuildId)
                || !_service.IsBotInVoice(player.GuildId))
                return Task.CompletedTask;

            if (!player.AutoplayEnabled)
            {
                _ = MarkQueueEndedAsync(player);
                return Task.CompletedTask;
            }

            _ = HandleAutoplayOrClearStatusAsync(player, args.Track);
            return Task.CompletedTask;
        }

        private async Task HandleAutoplayOrClearStatusAsync(Audio8Player player, LavalinkTrack seed)
        {
            if (!await _service.TryPlayRadioNextAsync(player, seed, _db).ConfigureAwait(false)
                && player.CurrentTrack is null
                && player.Queue.IsEmpty)
                await MarkQueueEndedAsync(player).ConfigureAwait(false);
        }

        private async Task MarkQueueEndedAsync(Audio8Player player)
        {
            await _service.ClearVoiceStatusAsync(player.GuildId).ConfigureAwait(false);

            try
            {
                await player.RunNowPlayingAsync(async () =>
                {
                    if (player.State is PlayerState.Destroyed
                        || player.CurrentTrack is not null
                        || !player.Queue.IsEmpty
                        || player.NowPlayingMessage is not { } message
                        || player.NowPlayingTrack is not { } track)
                        return;

                    var embed = await Audio8Embeds.NowPlaying(track, player, queueEnded: true).ConfigureAwait(false);
                    await _service.ModifyAsync(message, embed).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }

        private Task OnTrackExceptionAsync(object sender, TrackExceptionEventArgs args)
        {
            if (args.Player is Audio8Player player)
                player.CancelTrackStartWait();

            var detail = string.IsNullOrWhiteSpace(args.Exception.Cause)
                ? args.Exception.Message
                : args.Exception.Cause;

            return HandleTrackFailureAsync(
                args.Player,
                args.Track,
                string.IsNullOrWhiteSpace(detail) ? "источник отказал" : detail,
                $"TrackException: {args.Exception.Severity} {args.Exception.Message} | {args.Exception.Cause}");
        }

        private async Task HandleTrackFailureAsync(
            ILavalinkPlayer source,
            LavalinkTrack track,
            string userReason,
            string logReason)
        {
            if (source is Audio8Player failing && track is not null)
            {
                var trackKey = Audio8Service.TrackKey(track);
                var now = DateTimeOffset.UtcNow;

                if (_recentFailures.TryGetValue(failing.GuildId, out var previous)
                    && previous.Key == trackKey
                    && now - previous.At < FailureDedupeWindow)
                    return;

                _recentFailures[failing.GuildId] = (trackKey, now);
            }

            if (source is Audio8Player { RepeatEnabled: true } looped)
                looped.RepeatMode = TrackRepeatMode.None;

            if (await TryReserveAsync(source, track).ConfigureAwait(false))
            {
                _service.RecordReserveSave();
                return;
            }

            _service.RecordTrackError();
            await ReportTrackProblemAsync(source, track, userReason, logReason).ConfigureAwait(false);

            if (source is not Audio8Player player || player.SilentMode || track is null || !_service.IsBotInVoice(player.GuildId))
                return;

            var nowRecovery = DateTimeOffset.UtcNow;

            if (!(_lastRecovery.TryGetValue(player.GuildId, out var last) && nowRecovery - last < RecoveryCooldown))
            {
                _lastRecovery[player.GuildId] = nowRecovery;

                if (_service.ResolveTextChannel(player) is { } channel)
                {
                    try
                    {
                        await _search.OfferAlternativesAsync(player.GuildId, channel, track).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await LoggingService.LogWarningAsync(
                            LogSource,
                            $"Не смог предложить замену g={player.GuildId}: {ex.Message}");
                    }
                }
            }

            if (player.AutoplayEnabled
                && player.Queue.IsEmpty
                && !player.RepeatEnabled
                && !player.SilentMode
                && _service.IsBotInVoice(player.GuildId))
            {
                var streakNow = DateTimeOffset.UtcNow;
                var nextStreak = _radioFailureStreak.TryGetValue(player.GuildId, out var prev) && streakNow - prev.At < TimeSpan.FromSeconds(60)
                    ? prev.Count + 1
                    : 1;

                if (nextStreak <= 3)
                {
                    _radioFailureStreak[player.GuildId] = (nextStreak, streakNow);
                    if (track is not null)
                    {
                        await player.LockedAsync(async () =>
                        {
                            if (ReferenceEquals(player.CurrentTrack, track))
                                await player.StopAsync().ConfigureAwait(false);
                        }).ConfigureAwait(false);
                    }
                    await HandleAutoplayOrClearStatusAsync(player, track).ConfigureAwait(false);
                }
            }
        }

        private async Task<bool> TryReserveAsync(ILavalinkPlayer source, LavalinkTrack track)
        {
            if (!Audio8Reserve.Configured
                || source is not Audio8Player player
                || player.SilentMode
                || !Audio8Reserve.Covers(track)
                || !_service.IsBotInVoice(player.GuildId))
                return false;

            if (_service.IsVoteRunning(player.GuildId))
                return false;

            var now = DateTimeOffset.UtcNow;
            if (_lastReserve.TryGetValue(player.GuildId, out var last) && now - last < ReserveCooldown)
                return false;

            if (!_reserveInFlight.TryAdd(player.GuildId, 0))
                return false;

            _lastReserve[player.GuildId] = now;

            IUserMessage notice = null;
            var succeeded = false;

            try
            {
                var isDirectUrl = track.SourceName is "youtube" or "soundcloud" && track.Uri is not null;
                var rawQuery = isDirectUrl
                    ? track.Uri.ToString()
                    : Audio8SearchService.BuildQuery(track);

                var query = Audio8Query.SanitizeReserveQuery(rawQuery, isDirectUrl);
                if (string.IsNullOrWhiteSpace(query))
                    return false;

                var channel = player.SilentMode ? null : _service.ResolveTextChannel(player);
                if (channel is not null)
                {
                    try { notice = await _service.SendAsync(channel, await Audio8Embeds.Accent("резерв", $"🔁 {track.Title}: {Audio8Embeds.SourceLabel(track)} не отдал трек, ищу через резервный источник, это может занять до минуты")).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is HttpException or TimeoutException) { }
                }

                var (reserved, _) = await _reserve.ResolveAsync(query).ConfigureAwait(false);
                if (reserved is null || player.State is PlayerState.Destroyed || _service.IsVoteRunning(player.GuildId) || !_service.IsBotInVoice(player.GuildId))
                    return false;

                var played = await player.LockedAsync(async () =>
                {
                    if (player.State is PlayerState.Destroyed || _service.IsVoteRunning(player.GuildId) || !_service.IsBotInVoice(player.GuildId))
                        return false;

                    if (player.CurrentTrack is null)
                        await player.PlayAsync(reserved, enqueue: false).ConfigureAwait(false);
                    else
                        await player.Queue.InsertAsync(0, new TrackQueueItem(new TrackReference(reserved))).ConfigureAwait(false);

                    player.TouchState();
                    return true;
                }).ConfigureAwait(false);

                if (!played)
                    return false;

                succeeded = true;

                await LoggingService.LogInformationAsync(LogSource,
                    $"Резерв подхватил трек g={player.GuildId} track={track.Title}").ConfigureAwait(false);

                if (notice is not null)
                {
                    try { await _service.ModifyAsync(notice, await Audio8Embeds.Accent("резерв", $"🔁 {track.Title}: нашёл через резервный источник, {(player.CurrentTrack?.Identifier == reserved.Identifier ? "играю" : "играет следующим")}")).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is HttpException or TimeoutException) { }
                }

                return true;
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource,
                    $"Резерв не сработал g={player.GuildId}: {ex.Message}").ConfigureAwait(false);
                return false;
            }
            finally
            {
                if (!succeeded && notice is not null)
                {
                    try { await notice.DeleteAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is HttpException or TimeoutException) { }
                }

                _reserveInFlight.TryRemove(player.GuildId, out _);
            }
        }

        private async Task OnTrackStuckAsync(object sender, TrackStuckEventArgs args)
        {
            if (args.Player is not Audio8Player player || player.State is PlayerState.Destroyed)
                return;

            if (player.SilentMode || _service.IsVoteRunning(player.GuildId))
                return;

            var unstuck = false;
            var tryRadio = false;
            var queueEmpty = false;
            try
            {
                (unstuck, tryRadio, queueEmpty) = await player.LockedAsync(async () =>
                {
                    if (player.State is PlayerState.Destroyed || player.SilentMode || _service.IsVoteRunning(player.GuildId))
                        return (false, false, false);

                    if (args.Track is not null && !ReferenceEquals(player.CurrentTrack, args.Track))
                        return (false, false, false);

                    if (player.Queue.Count >= 1)
                    {
                        await player.SkipAsync(1).ConfigureAwait(false);
                        return (true, false, false);
                    }

                    var shouldRadio = player.AutoplayEnabled;
                    player.RepeatMode = TrackRepeatMode.None;
                    await player.Queue.ClearAsync().ConfigureAwait(false);
                    await player.StopAsync().ConfigureAwait(false);
                    return (true, shouldRadio, true);
                }).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(
                    LogSource,
                    $"Не удалось снять зависший трек g={player.GuildId}: {ex.Message}");
            }

            if (unstuck)
            {
                await ReportTrackProblemAsync(
                    player,
                    args.Track,
                    $"трек завис больше чем на {args.Threshold.TotalSeconds:0}с, пропускаю",
                    $"TrackStuck: {args.Threshold}").ConfigureAwait(false);

                if (tryRadio)
                    await HandleAutoplayOrClearStatusAsync(player, args.Track).ConfigureAwait(false);
                else if (queueEmpty)
                    await MarkQueueEndedAsync(player).ConfigureAwait(false);
            }
        }

        private async Task ReportTrackProblemAsync(
            ILavalinkPlayer source,
            LavalinkTrack track,
            string userReason,
            string logReason)
        {
            await LoggingService.LogWarningAsync(
                LogSource,
                $"{logReason} g={source?.GuildId} track={track?.Title}");

            if (source is not Audio8Player player || player.SilentMode)
                return;

            var now = DateTimeOffset.UtcNow;
            if (_lastProblemReport.TryGetValue(player.GuildId, out var last) && now - last < ProblemReportCooldown)
                return;

            _lastProblemReport[player.GuildId] = now;

            var channel = _service.ResolveTextChannel(player);
            if (channel is null)
                return;

            try { await _service.SendAsync(channel, await Audio8Embeds.TrackFailed(track, userReason)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
        }

        private async Task ClearControlsAsync(IUserMessage message)
        {
            if (message is null)
                return;

            try { await _service.ModifyAsync(message, clearControls: true).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _audio.TrackStarted -= OnTrackStartedAsync;
            _audio.TrackEnded -= OnTrackEndedAsync;
            _audio.TrackException -= OnTrackExceptionAsync;
            _audio.TrackStuck -= OnTrackStuckAsync;
        }
    }

    [RequireContext(ContextType.Guild)]
    public sealed class Audio8Components : InteractionModuleBase<SocketInteractionContext>
    {
        private static readonly ConcurrentDictionary<ulong, byte> InFlightLoads = new();

        private readonly Audio8Service _service;
        private readonly Audio8MessageStates _states;
        private readonly Audio8LikesService _likes;
        private readonly Audio8Db _db;

        internal Audio8Components(Audio8Service service, Audio8MessageStates states, Audio8LikesService likes, Audio8Db db)
        {
            _service = service;
            _states = states;
            _likes = likes;
            _db = db;
        }

        private async Task<bool> VoteBlocksAsync()
        {
            if (Context.Guild is null)
            {
                await RespondAsync("эта кнопка работает только на сервере", ephemeral: true);
                return true;
            }

            if (!_service.IsVoteRunning(Context.Guild.Id))
                return false;

            await RespondAsync("идёт голосование, дождись конца", ephemeral: true);
            return true;
        }

        [ComponentInteraction($"{Controls.NowPlaying}:*")]
        public async Task NowPlayingAsync(string action)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (await VoteBlocksAsync())
                return;

            var player = _service.GetPlayer(Context.Guild.Id);
            if (player is null)
            {
                await RespondAsync("плеер уже не в войсе", ephemeral: true);
                return;
            }

            if (player.NowPlayingMessage?.Id != component.Message.Id)
            {
                await RespondAsync("это старое сообщение, кнопки в нём уже не работают", ephemeral: true);
                return;
            }

            if (!Audio8Service.IsInSameVoice(Context.User, player))
            {
                await RespondAsync("надо быть в том же войсе где я", ephemeral: true);
                return;
            }

            switch (action)
            {
                case "skip":
                    await component.DeferAsync();
                    var skip = await _service.SkipAsync(player, position: null, _db);
                    if (!skip.Ok)
                        await TryFollowupAsync(component, player.AutoplayEnabled ? "радио не нашло следующий трек" : "в очереди больше ничего нет", ephemeral: true);
                    return;

                case "queue":
                    await component.DeferAsync();
                    if (Context.Channel is ITextChannel channel)
                        await _service.SendQueueAsync(player, channel);
                    return;

                case "previous":
                    await component.DeferAsync();
                    var previous = await _service.PlayPreviousAsync(player);
                    if (Context.Channel is ITextChannel text)
                        await _service.SendAsync(text, previous is null
                            ? await Audio8Embeds.Error("назад", "предыдущего трека нет")
                            : await Audio8Embeds.Previous(previous));
                    return;

                case "pause":
                    if (player.CurrentTrack is null) { await RespondAsync("сейчас ничего не играет", ephemeral: true); return; }
                    await component.DeferAsync();
                    var toggled = await player.LockedAsync(async () =>
                    {
                        if (player.CurrentTrack is null) return false;
                        await (player.IsPaused || player.State is PlayerState.Paused ? player.ResumeAsync() : player.PauseAsync()).ConfigureAwait(false);
                        return true;
                    });
                    if (toggled)
                    {
                        _ = _service.SaveSnapshotNowAsync();
                        _ = _service.SyncVoiceStatusAsync(player);
                        await RepaintNowPlayingAsync(component, player);
                    }
                    return;

                case "menu":
                    await component.DeferAsync();
                    player.NowPlayingExpanded = !player.NowPlayingExpanded;
                    await RepaintNowPlayingAsync(component, player);
                    return;

                case "like":
                    await HandleLikeButtonAsync(component, player);
                    return;

                case "loop":
                    await component.DeferAsync();
                    await _service.ToggleRepeatAsync(player);
                    await RepaintNowPlayingAsync(component, player);
                    return;

                case "radio":
                    await component.DeferAsync();
                    await _service.ToggleAutoplayAsync(player, _db);
                    await RepaintNowPlayingAsync(component, player);
                    return;

                default:
                    await component.DeferAsync();
                    return;
            }
        }

        private async Task HandleLikeButtonAsync(SocketMessageComponent component, Audio8Player player)
        {
            if (!Audio8LikesService.Configured) { await RespondAsync("база лайков не настроена", ephemeral: true); return; }

            var targetTrack = player.CurrentTrack ?? player.NowPlayingTrack;
            if (targetTrack is null) { await RespondAsync("сейчас ничего не играет", ephemeral: true); return; }
            if (!Audio8LikesService.SupportsTrack(targetTrack)) { await RespondAsync("такой трек нельзя добавить в лайки", ephemeral: true); return; }

            var targetKey = Audio8Service.TrackKey(targetTrack);
            await component.DeferAsync();

            var outcome = await _likes.ToggleLikeAsync(Context.User.Id, targetTrack);
            if (!outcome.Ok)
            {
                await TryFollowupAsync(component, embed: await Audio8Embeds.Error("лайк", outcome.Error), ephemeral: true);
                return;
            }

            await RepaintNowPlayingAsync(component, player, outcome.LikeCount, targetKey);

            var trackLabel = TrackLabel(outcome.Author, outcome.Title, outcome.Url);
            var description = outcome.Added
                ? $"❤️ Добавил {trackLabel} в твои лайки"
                : $"💔 Убрал {trackLabel} из твоих лайков";
            await TryFollowupAsync(component, embed: await Audio8Embeds.Accent("лайки", description), ephemeral: true);
        }

        private Task RepaintNowPlayingAsync(
            SocketMessageComponent component,
            Audio8Player player,
            int? knownLikeCount = null,
            string expectedTrackKey = null) =>
            UpdateNowPlayingCardAsync(
                player,
                knownLikeCount,
                expectedTrackKey,
                requiredMessageId: component.Message.Id,
                apply: (embed, controls) => TryModifyOriginalAsync(component, embed, _service.BuildControls(controls)));

        private Task RefreshNowPlayingAsync(
            Audio8Player player,
            int? knownLikeCount = null,
            string expectedTrackKey = null) =>
            UpdateNowPlayingCardAsync(
                player,
                knownLikeCount,
                expectedTrackKey,
                requiredMessageId: null,
                apply: (embed, controls) => player.NowPlayingMessage is { } message
                    ? _service.ModifyAsync(message, embed, controls)
                    : Task.CompletedTask);

        private async Task UpdateNowPlayingCardAsync(
            Audio8Player player,
            int? knownLikeCount,
            string expectedTrackKey,
            ulong? requiredMessageId,
            Func<Embed, Action<ComponentBuilder, int>, Task> apply)
        {
            await player.RunNowPlayingAsync(async () =>
            {
                if (player.State is PlayerState.Destroyed
                    || player.NowPlayingMessage is null
                    || (requiredMessageId is { } id && player.NowPlayingMessage.Id != id)
                    || (player.CurrentTrack ?? player.NowPlayingTrack) is not { } track)
                    return;

                if (expectedTrackKey is not null && Audio8Service.TrackKey(track) != expectedTrackKey)
                    return;

                var embed = await Audio8Embeds.NowPlaying(track, player).ConfigureAwait(false);
                var showLike = player.NowPlayingExpanded && Audio8LikesService.Configured && Audio8LikesService.SupportsTrack(track);
                var likeCount = showLike ? (knownLikeCount ?? await _likes.CountLikesAsync(track).ConfigureAwait(false)) : 0;
                var showLabels = _service.GetButtonLabels(player.GuildId);
                var controls = Audio8Controls.NowPlaying(
                    player.RepeatEnabled,
                    player.NowPlayingExpanded,
                    player.IsPaused || player.State is PlayerState.Paused,
                    showLike,
                    likeCount,
                    showLabels,
                    player.AutoplayEnabled);

                await apply(embed, controls).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        [ComponentInteraction($"{Controls.LikesPlay}:*")]
        public async Task PlayLikesAsync(string ownerIdRaw)
        {
            if (Context.Interaction is not SocketMessageComponent component || await VoteBlocksAsync())
                return;

            if (!ulong.TryParse(ownerIdRaw, out var ownerId))
            {
                await component.DeferAsync();
                return;
            }

            if (Context.User is not IVoiceState { VoiceChannel: { } voiceChannel })
            {
                await RespondAsync("надо быть в войсе", ephemeral: true);
                return;
            }

            var player = _service.GetPlayer(Context.Guild.Id);
            if (player is not null && !Audio8Service.IsInSameVoice(Context.User, player))
            {
                await RespondAsync("ты не в том войсе где я", ephemeral: true);
                return;
            }

            if (!InFlightLoads.TryAdd(component.Message.Id, 0))
            {
                await RespondAsync("уже загружаю плейлист, подожди пару секунд", ephemeral: true);
                return;
            }

            try
            {
                await component.DeferAsync();

                var liked = await _likes.GetUserLikesAsync(ownerId, Limits.MaxPlaylistTracks);
                if (liked.Count == 0)
                {
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Error("лайки", "плейлист пустой"), ephemeral: true);
                    return;
                }

                player ??= await _service.JoinAsync(voiceChannel, component.Channel.Id);
                var defaultPrefix = _service.GetSearchPrefix(Context.Guild.Id);
                var resolved = new LavalinkTrack[liked.Count];
                using var gate = new SemaphoreSlim(6, 6);

                var tasks = liked.Select(async (item, index) =>
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var primary = Audio8LikesService.ResolvePlayableQuery(item.TrackId, item.SourceKey, item.Title, item.Author, defaultPrefix);
                        var track = !string.IsNullOrWhiteSpace(primary)
                            ? await _service.LoadFirstAsync(primary).ConfigureAwait(false)
                            : null;

                        if (track is null)
                        {
                            var searchText = Audio8LikesService.BuildSearchText(item.Author, item.Title);
                            if (!string.IsNullOrWhiteSpace(searchText))
                            {
                                var fallbackQuery = defaultPrefix + searchText;
                                if (!string.Equals(fallbackQuery, primary, StringComparison.OrdinalIgnoreCase))
                                    track = await _service.LoadFirstAsync(fallbackQuery).ConfigureAwait(false);
                            }
                        }

                        resolved[index] = track;
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

                await Task.WhenAll(tasks);

                var tracks = resolved.Where(t => t is not null).ToList();
                if (tracks.Count == 0)
                {
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Error("лайки", "не смог загрузить треки из плейлиста"), ephemeral: true);
                    return;
                }

                var missing = liked.Count - tracks.Count;
                var ownerUser = Context.Guild.GetUser(ownerId);
                var ownerName = ownerUser is not null ? ownerUser.DisplayName : "лайки";
                var outcome = await _service.EnqueueTracksAsync(player, tracks, $"Лайки {ownerName}", skipped: missing);
                if (outcome.Kind is not Audio8PlayKind.Playlist)
                {
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Error("лайки", "очередь переполнена"), ephemeral: true);
                    return;
                }

                var hoistControls = outcome.HoistKeys is { Length: > 0 }
                    ? _service.BuildControls(Audio8Controls.Hoist())
                    : null;
                var sent = await TryFollowupAsync(
                    component,
                    embed: await Audio8Embeds.PlaylistEnqueued(outcome),
                    components: hoistControls);

                if (sent is not null && outcome.HoistKeys is { Length: > 0 })
                {
                    _states.AddHoist(new Audio8HoistState(
                        Context.Guild.Id,
                        sent.Id,
                        Context.User.Id,
                        outcome.HoistKeys,
                        outcome.PlaylistName,
                        outcome.PlaylistUrl,
                        DateTimeOffset.UtcNow));
                }
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(LogSource, $"плейлист лайков не запустился g={Context.Guild.Id}", ex);
                await TryFollowupAsync(component, embed: await Audio8Embeds.Error("лайки", "не смог поставить плейлист, детали в логах"), ephemeral: true);
            }
            finally
            {
                InFlightLoads.TryRemove(component.Message.Id, out _);
            }
        }

        [ComponentInteraction($"{Controls.LikesExport}:*")]
        public async Task ExportLikesAsync(string ownerIdRaw)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (!ulong.TryParse(ownerIdRaw, out var ownerId))
            {
                await component.DeferAsync();
                return;
            }

            if (!Audio8LikesService.Configured)
            {
                await RespondAsync("база лайков не настроена", ephemeral: true);
                return;
            }

            await component.DeferAsync(ephemeral: true);

            try
            {
                var ownerUser = Context.Guild.GetUser(ownerId);
                var ownerName = ownerUser is not null ? ownerUser.DisplayName : "sbln";
                var result = await _likes.ExportToSoundiizAsync(ownerId, ownerName);

                if (!result.Ok && string.IsNullOrWhiteSpace(result.TextContent))
                {
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Error("перенос", result.Error), ephemeral: true);
                    return;
                }

                if (result.Ok && !string.IsNullOrWhiteSpace(result.ShareUrl))
                {
                    var text = result.TotalCount > result.ExportedCount
                        ? $"📤 Подготовил **{result.ExportedCount}** из **{result.TotalCount}** треков (лимит Soundiiz 200 за раз).\nОткрой ссылку и выбери сервис: Apple Music, SoundCloud, Spotify, YouTube Music и др.\nПолный список приложил файлом."
                        : $"📤 Подготовил **{result.ExportedCount}** {Audio8Embeds.TrackWord(result.ExportedCount)}.\nОткрой ссылку и перенеси плейлист в Apple Music, SoundCloud, Spotify или любой другой сервис.\nСсылка действует 24 часа.";

                    var link = new ComponentBuilder()
                        .WithButton("Открыть в Soundiiz", style: ButtonStyle.Link, url: result.ShareUrl)
                        .Build();

                    if (result.TotalCount > result.ExportedCount && !string.IsNullOrWhiteSpace(result.TextContent))
                    {
                        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(result.TextContent));
                        await component.FollowupWithFileAsync(
                            stream,
                            $"likes-{ownerId}.txt",
                            embed: await Audio8Embeds.Accent("перенос", text),
                            components: link,
                            ephemeral: true);
                    }
                    else
                    {
                        await TryFollowupAsync(component, embed: await Audio8Embeds.Accent("перенос", text), components: link, ephemeral: true);
                    }
                    return;
                }

                using var fallbackStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(result.TextContent));
                await component.FollowupWithFileAsync(
                    fallbackStream,
                    $"likes-{ownerId}.txt",
                    embed: await Audio8Embeds.Accent("перенос",
                        $"📤 Soundiiz сейчас не ответил ({result.Error}), держи файл со всеми **{result.TotalCount}** треками - его можно залить в Soundiiz или TuneMyMusic вручную."),
                    ephemeral: true);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Ошибка переноса лайков u={ownerId}: {ex.Message}");
                await TryFollowupAsync(component, embed: await Audio8Embeds.Error("перенос", "не удалось выгрузить плейлист"), ephemeral: true);
            }
        }

        [ComponentInteraction(Controls.Hoist)]
        public async Task HoistAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component || await VoteBlocksAsync())
                return;

            if (!_states.TryGetHoist(component.Message.Id, out var state))
            {
                await RespondAsync("кнопка устарела", ephemeral: true);
                return;
            }

            if (Context.User.Id != state.RequestedByUserId)
            {
                await RespondAsync("это не твой трек", ephemeral: true);
                return;
            }

            if (!_states.TryRemoveHoist(state))
            {
                await component.DeferAsync();
                return;
            }

            var player = _service.GetPlayer(state.GuildId);
            if (player is null)
            {
                await RespondAsync("плеер уже не в войсе", ephemeral: true);
                return;
            }

            await component.DeferAsync();

            var tracks = await _service.HoistAsync(player, state.TrackKeys);
            if (tracks.Count == 0)
            {
                await TryFollowupAsync(component, state.PlaylistName is null ? "трека уже нет в очереди" : "этих треков уже нет в очереди", ephemeral: true);
                return;
            }

            var embed = state.PlaylistName is null && tracks.Count == 1
                ? await Audio8Embeds.Hoisted(tracks[0])
                : await Audio8Embeds.HoistedPlaylist(state.PlaylistName, state.PlaylistUrl, tracks.Count);

            await TryModifyOriginalAsync(component, embed, _service.BuildControls(Audio8Controls.SkipToTrack()));

            _states.AddSkip(new Audio8SkipState(
                state.GuildId,
                component.Message.Id,
                state.RequestedByUserId,
                tracks.Select(Audio8Service.TrackKey).ToArray(),
                DateTimeOffset.UtcNow));
        }

        [ComponentInteraction($"{Controls.Pick}:*")]
        public async Task PickAsync(string indexRaw)
        {
            if (Context.Interaction is not SocketMessageComponent component || await VoteBlocksAsync())
                return;

            if (!_states.TryGetPick(component.Message.Id, out var state))
            {
                await RespondAsync("кнопка устарела", ephemeral: true);
                return;
            }

            if (state.RequestedByUserId != 0 && Context.User.Id != state.RequestedByUserId)
            {
                await RespondAsync("это не твой поиск", ephemeral: true);
                return;
            }

            if (!int.TryParse(indexRaw, out var index) || index < 0 || index >= state.Picks.Count)
            {
                await component.DeferAsync();
                return;
            }

            if (!_states.TryRemovePick(state))
            {
                await component.DeferAsync();
                return;
            }

            var player = _service.GetPlayer(state.GuildId);
            if (player is null)
            {
                await RespondAsync("плеер уже не в войсе", ephemeral: true);
                return;
            }

            await component.DeferAsync();

            var picked = state.Picks[index];
            var queued = await player.LockedAsync(async () =>
            {
                if (player.CurrentTrack is null && player.Queue.IsEmpty)
                {
                    await player.PlayAsync(picked, enqueue: false).ConfigureAwait(false);
                    return false;
                }

                await player.Queue.InsertAsync(0, new TrackQueueItem(new TrackReference(picked))).ConfigureAwait(false);
                player.TouchState();
                return true;
            });

            await TryModifyOriginalAsync(
                component,
                await Audio8Embeds.PickChosen(picked),
                _service.BuildControls(queued ? Audio8Controls.SkipToTrack() : null));

            if (queued)
            {
                _states.AddSkip(new Audio8SkipState(
                    state.GuildId,
                    component.Message.Id,
                    state.RequestedByUserId == 0 ? Context.User.Id : state.RequestedByUserId,
                    [Audio8Service.TrackKey(picked)],
                    DateTimeOffset.UtcNow));
            }
        }

        [ComponentInteraction(Controls.VoteSkip)]
        public async Task VoteSkipAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (!_states.TryGetVoteSkip(component.Message.Id, out var state))
            {
                await RespondAsync("голосование уже идёт дальше", ephemeral: true);
                return;
            }

            if (!_states.TryRemoveVoteSkip(component.Message.Id, state))
            {
                await component.DeferAsync();
                return;
            }

            await component.DeferAsync();

            var player = _service.GetPlayer(state.GuildId);
            if (player?.CurrentTrack is not null)
            {
                try { await player.SeekAsync(state.AnnounceDuration); }
                catch (Exception ex) when (ex is HttpException or TimeoutException or InvalidOperationException)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Пропуск озвучки не удался: {ex.Message}");
                }
            }

            state.Skip.TrySetResult(true);
        }

        [ComponentInteraction(Controls.SkipToTrack)]
        public async Task SkipToTrackAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component || await VoteBlocksAsync())
                return;

            if (!_states.TryGetSkip(component.Message.Id, out var state))
            {
                await RespondAsync("кнопка устарела", ephemeral: true);
                return;
            }

            if (state.RequestedByUserId != 0 && Context.User.Id != state.RequestedByUserId)
            {
                await RespondAsync("это не твой трек", ephemeral: true);
                return;
            }

            if (!_states.TryRemoveSkip(state))
            {
                await component.DeferAsync();
                return;
            }

            var player = _service.GetPlayer(state.GuildId);
            if (player is null)
            {
                await RespondAsync("плеер уже не в войсе", ephemeral: true);
                return;
            }

            await component.DeferAsync();

            var result = await _service.SkipToQueuedAsync(player, state.TrackKeys);
            await TryModifyOriginalAsync(component, controls: _service.BuildControls(null));

            switch (result)
            {
                case Audio8SkipQueuedResult.AlreadyPlaying:
                    await TryFollowupAsync(component, "этот трек уже играет", ephemeral: true);
                    break;

                case Audio8SkipQueuedResult.NotFound:
                    await TryFollowupAsync(component, "трек уже проиграл или убран из очереди", ephemeral: true);
                    break;
            }
        }

        [ComponentInteraction($"{Controls.RecentPlaylist}:*")]
        public async Task RecentPlaylistAsync(string indexRaw)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            IReadOnlyList<Audio8RecentPlaylist> recent = _states.TryGetRecent(component.Message.Id, out var pinned)
                ? pinned
                : _service.GetRecentPlaylists(Context.Guild.Id);

            if (!int.TryParse(indexRaw, out var index) || index < 0 || index >= recent.Count)
            {
                await RespondAsync("этого плейлиста больше нет в списке", ephemeral: true);
                return;
            }

            var chosen = recent[index];
            await EnqueuePlaylistComponentAsync(
                "недавние плейлисты",
                chosen.Name,
                () => Task.FromResult<(string Url, string Name, string MissingError)>((chosen.Url, chosen.Name, null)),
                $"не смог загрузить {chosen.Name}",
                rememberRecent: true);
        }

        private async Task EnqueuePlaylistComponentAsync(
            string scopeTitle,
            string logLabel,
            Func<Task<(string Url, string Name, string MissingError)>> resolveSource,
            string noMatchesText,
            bool rememberRecent)
        {
            if (Context.Interaction is not SocketMessageComponent component || await VoteBlocksAsync())
                return;

            if (Context.User is not IVoiceState { VoiceChannel: { } voiceChannel })
            {
                await RespondAsync("надо быть в войсе", ephemeral: true);
                return;
            }

            var player = _service.GetPlayer(Context.Guild.Id);
            if (player is not null && !Audio8Service.IsInSameVoice(Context.User, player))
            {
                await RespondAsync("ты не в том войсе где я", ephemeral: true);
                return;
            }

            if (!InFlightLoads.TryAdd(component.Message.Id, 0))
            {
                await RespondAsync("уже загружаю плейлист, подожди пару секунд", ephemeral: true);
                return;
            }

            try
            {
                await component.DeferAsync();

                var source = await resolveSource();
                if (source.Url is null)
                {
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Error(scopeTitle, source.MissingError), ephemeral: true);
                    return;
                }

                player ??= await _service.JoinAsync(voiceChannel, component.Channel.Id);

                var result = await _service.LoadAsync(source.Url);
                if (!result.HasMatches)
                {
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Error(scopeTitle, noMatchesText), ephemeral: true);
                    return;
                }

                var outcome = await _service.EnqueueAsync(player, result, new Audio8QueryPlan(source.Url, 0, null, null));

                if (outcome.Kind is Audio8PlayKind.Playlist)
                {
                    if (rememberRecent)
                        _service.RememberPlaylist(Context.Guild.Id, outcome.PlaylistName, outcome.PlaylistUrl);

                    var hoistControls = outcome.HoistKeys is { Length: > 0 }
                        ? _service.BuildControls(Audio8Controls.Hoist())
                        : null;
                    var sent = await TryFollowupAsync(
                        component,
                        embed: await Audio8Embeds.PlaylistEnqueued(outcome),
                        components: hoistControls);

                    if (sent is not null && outcome.HoistKeys is { Length: > 0 })
                    {
                        _states.AddHoist(new Audio8HoistState(
                            Context.Guild.Id,
                            sent.Id,
                            Context.User.Id,
                            outcome.HoistKeys,
                            outcome.PlaylistName,
                            outcome.PlaylistUrl,
                            DateTimeOffset.UtcNow));
                    }
                    return;
                }

                if (outcome.Track is not null)
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Enqueued(outcome.Track));
                else
                    await TryFollowupAsync(component, embed: await Audio8Embeds.Error(scopeTitle, "очередь переполнена"), ephemeral: true);
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(LogSource, $"{logLabel} не запустился g={Context.Guild.Id}", ex);
                await TryFollowupAsync(component, embed: await Audio8Embeds.Error(scopeTitle, "не смог поставить плейлист, детали в логах"), ephemeral: true);
            }
            finally
            {
                InFlightLoads.TryRemove(component.Message.Id, out _);
            }
        }

        private static async Task TryModifyOriginalAsync(SocketMessageComponent component, Embed embed = null, MessageComponent controls = null)
        {
            try
            {
                await component.ModifyOriginalResponseAsync(message =>
                {
                    if (embed is not null) message.Embed = embed;
                    if (controls is not null) message.Components = controls;
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
        }

        [ComponentInteraction($"{Controls.Config}:source")]
        public async Task ConfigSourceAsync(string[] selected)
        {
            if (Context.Interaction is not SocketMessageComponent component || selected is not { Length: > 0 })
                return;

            var prefix = selected[0];
            if (!Audio8Query.Fallbacks.Any(s => s.Prefix == prefix))
            {
                await component.DeferAsync();
                return;
            }

            await component.DeferAsync();
            _service.SetSearchPrefix(Context.Guild.Id, prefix);
            _ = _service.SaveSnapshotNowAsync();
            await RepaintConfigAsync(component, Context.Guild.Id);
        }

        [ComponentInteraction($"{Controls.Config}:labels")]
        public async Task ConfigLabelsAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            await component.DeferAsync();
            _service.ToggleButtonLabels(Context.Guild.Id);
            _ = _service.SaveSnapshotNowAsync();
            await RepaintConfigAsync(component, Context.Guild.Id);

            if (_service.GetPlayer(Context.Guild.Id) is { } player)
                await RefreshNowPlayingAsync(player);
        }

        [ComponentInteraction($"{Controls.Config}:vstatus")]
        public async Task ConfigVoiceStatusAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            await component.DeferAsync();
            var enabled = _service.ToggleVoiceStatus(Context.Guild.Id);
            _ = _service.SaveSnapshotNowAsync();

            if (enabled && _service.GetPlayer(Context.Guild.Id) is { } player)
                _ = _service.SyncVoiceStatusAsync(player);
            else
                _ = _service.ClearVoiceStatusAsync(Context.Guild.Id);

            await RepaintConfigAsync(component, Context.Guild.Id);
        }

        private Task RepaintConfigAsync(SocketMessageComponent component, ulong guildId)
        {
            var prefix = _service.GetSearchPrefix(guildId);
            var labels = _service.GetButtonLabels(guildId);
            var voiceStatus = _service.GetVoiceStatus(guildId);
            var embed = Audio8Embeds.Config(prefix, labels, voiceStatus);
            var controls = _service.BuildControls(Audio8Controls.Config(prefix, labels, voiceStatus));
            return TryModifyOriginalAsync(component, embed, controls);
        }

        [ComponentInteraction(Controls.QueuePick)]
        public async Task QueuePickAsync()
        {
            if (await VoteBlocksAsync())
                return;

            var player = _service.GetPlayer(Context.Guild.Id);
            if (player is null)
            {
                await RespondAsync("плеер уже не в войсе", ephemeral: true);
                return;
            }

            if (!Audio8Service.IsInSameVoice(Context.User, player))
            {
                await RespondAsync("надо быть в том же войсе где я", ephemeral: true);
                return;
            }

            if (player.Queue.IsEmpty)
            {
                await RespondAsync("в очереди нечего выбирать", ephemeral: true);
                return;
            }

            await Context.Interaction.RespondWithModalAsync<Audio8QueuePickModal>(Controls.QueuePickModal);
        }

        [ModalInteraction(Controls.QueuePickModal)]
        public async Task QueuePickSubmitAsync(Audio8QueuePickModal modal)
        {
            if (await VoteBlocksAsync())
                return;

            var player = _service.GetPlayer(Context.Guild.Id);
            if (player is null)
            {
                await RespondAsync("плеер уже не в войсе", ephemeral: true);
                return;
            }

            var positions = ParseQueuePositions(modal.Position);
            if (positions is null)
            {
                await RespondAsync("введи номер трека или список через запятую, например 11,12,22,44", ephemeral: true);
                return;
            }

            await DeferAsync(ephemeral: true);

            var playNow = ParseFlag(modal.PlayNow, fallback: true);
            var dropBefore = ParseFlag(modal.DropBefore, fallback: false);

            var result = await _service.PickFromQueueAsync(player, positions, playNow, dropBefore);

            if (!result.Found)
            {
                await FollowupAsync($"в очереди нет трека с номером {result.BadPosition} (всего {result.QueueCount})", ephemeral: true);
                return;
            }

            try { await FollowupAsync(embed: await Audio8Embeds.QueuePicked(result), ephemeral: true); }
            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
        }

        private static async Task<IUserMessage> TryFollowupAsync(
            SocketMessageComponent component,
            string text = null,
            Embed embed = null,
            MessageComponent components = null,
            bool ephemeral = false)
        {
            try
            {
                return await component.FollowupAsync(
                    text: text,
                    embed: embed,
                    components: components,
                    ephemeral: ephemeral).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                return null;
            }
        }

        private static int[] ParseQueuePositions(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            var parts = raw.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0 || parts.Length > 25)
                return null;

            var positions = new int[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], out var value) || value < 1)
                    return null;
                positions[i] = value;
            }

            return positions;
        }

        private static bool ParseFlag(string value, bool fallback)
        {
            var normalized = value?.Trim().ToLowerInvariant();

            return normalized switch
            {
                null or "" => fallback,
                "да" or "+" or "yes" or "y" or "true" or "1" => true,
                "нет" or "-" or "no" or "n" or "false" or "0" => false,
                _ => fallback
            };
        }
    }

    public class Audio8QueuePickModal : IModal
    {
        public string Title => "Выбрать трек из очереди";

        [InputLabel("Номер(а) треков в очереди")]
        [ModalTextInput("position", placeholder: "например 32 или 11,12,22,44", maxLength: 100)]
        public string Position { get; set; }

        [InputLabel("Включить сразу? да/нет")]
        [ModalTextInput("now", placeholder: "да", maxLength: 4)]
        [RequiredInput(false)]
        public string PlayNow { get; set; }

        [InputLabel("Убрать треки до него? да/нет")]
        [ModalTextInput("drop", placeholder: "нет", maxLength: 4)]
        [RequiredInput(false)]
        public string DropBefore { get; set; }
    }

    internal readonly record struct Audio8StatsContext(
        int Players,
        int Playing,
        int QueuedTracks,
        long SessionPlays,
        long SessionErrors,
        long SessionReserveSaves,
        long LoadCount,
        int AvgLoadMs,
        int BufferedPlays,
        int FlushBackoffSeconds,
        long DbTotalPlays,
        long DbTotalLikes,
        bool DbTotalsAvailable,
        DateTimeOffset? SnapshotAt,
        int SnapshotGuilds);

    internal sealed class Audio8StatsTracker : IDisposable
    {
        private readonly IAudioService _audioService;
        private readonly Lock _gate = new();

        private LavalinkServerStatistics _latest;
        private DateTimeOffset _latestAtUtc;
        private bool _disposed;

        public Audio8StatsTracker(IAudioService audioService)
        {
            _audioService = audioService;
            _audioService.StatisticsUpdated += OnStatisticsUpdatedAsync;
            _audioService.WebSocketClosed += OnWebSocketClosedAsync;
        }

        public bool TryGetSnapshot(out LavalinkServerStatistics statistics, out TimeSpan age)
        {
            lock (_gate)
            {
                statistics = _latest;
                age = statistics is null ? TimeSpan.Zero : DateTimeOffset.UtcNow - _latestAtUtc;
                return statistics is not null;
            }
        }

        private Task OnStatisticsUpdatedAsync(object sender, StatisticsUpdatedEventArgs args)
        {
            lock (_gate)
            {
                _latest = args.Statistics;
                _latestAtUtc = DateTimeOffset.UtcNow;
            }

            return Task.CompletedTask;
        }

        private Task OnWebSocketClosedAsync(object sender, WebSocketClosedEventArgs args) =>
            LoggingService.LogWarningAsync(
                LogSource,
                $"WS закрыт: code={(int)args.CloseCode} reason={args.Reason} byRemote={args.ByRemote} guild={args.Player?.GuildId}");

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _audioService.StatisticsUpdated -= OnStatisticsUpdatedAsync;
            _audioService.WebSocketClosed -= OnWebSocketClosedAsync;
        }
    }
}
