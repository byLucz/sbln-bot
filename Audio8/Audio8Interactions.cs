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
using static sblngavnav6.Common.CommonUtils.Text;

namespace sblngavnav6.Audio8
{
    internal sealed record Audio8HoistState(
        ulong GuildId,
        ulong MessageId,
        ulong RequestedByUserId,
        string TrackKey,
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
        string TrackKey,
        DateTimeOffset CreatedAtUtc);

    internal sealed class Audio8MessageStates
    {
        private readonly ConcurrentDictionary<ulong, Audio8HoistState> _hoists = new();
        private readonly ConcurrentDictionary<ulong, Audio8PickState> _picks = new();
        private readonly ConcurrentDictionary<ulong, Audio8VoteSkipState> _voteSkips = new();
        private readonly ConcurrentDictionary<ulong, Audio8SkipState> _skips = new();
        private readonly ConcurrentDictionary<ulong, (ulong MessageId, CancellationTokenSource Cts)> _voteSessions = new();

        public void AddHoist(Audio8HoistState state) => _hoists[state.MessageId] = state;

        public bool TryGetHoist(ulong messageId, out Audio8HoistState state) => _hoists.TryGetValue(messageId, out state);

        public bool TryRemoveHoist(Audio8HoistState state) => _hoists.TryRemove(new KeyValuePair<ulong, Audio8HoistState>(state.MessageId, state));

        public void RemoveHoist(ulong messageId) => _hoists.TryRemove(messageId, out _);

        public void AddPick(Audio8PickState state) => _picks[state.MessageId] = state;

        public bool TryGetPick(ulong messageId, out Audio8PickState state) => _picks.TryGetValue(messageId, out state);

        public bool TryRemovePick(Audio8PickState state) => _picks.TryRemove(new KeyValuePair<ulong, Audio8PickState>(state.MessageId, state));

        public void RemovePick(ulong messageId) => _picks.TryRemove(messageId, out _);

        public void AddVoteSkip(ulong messageId, Audio8VoteSkipState state) => _voteSkips[messageId] = state;

        public bool TryGetVoteSkip(ulong messageId, out Audio8VoteSkipState state) => _voteSkips.TryGetValue(messageId, out state);

        public bool TryRemoveVoteSkip(ulong messageId, Audio8VoteSkipState state) => _voteSkips.TryRemove(new KeyValuePair<ulong, Audio8VoteSkipState>(messageId, state));

        public void RemoveVoteSkip(ulong messageId) => _voteSkips.TryRemove(messageId, out _);

        public bool TryStartVoteSession(ulong guildId, ulong messageId, out CancellationTokenSource cts)
        {
            var fresh = new CancellationTokenSource();
            if (_voteSessions.TryAdd(guildId, (messageId, fresh)))
            {
                cts = fresh;
                return true;
            }

            fresh.Dispose();
            cts = null;
            return false;
        }

        public void EndVoteSession(ulong guildId, ulong messageId)
        {
            if (_voteSessions.TryGetValue(guildId, out var current)
                && current.MessageId == messageId
                && _voteSessions.TryRemove(new KeyValuePair<ulong, (ulong MessageId, CancellationTokenSource Cts)>(guildId, current)))
            {
                try { current.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
                current.Cts.Dispose();
            }
        }

        public bool IsVoteRunning(ulong guildId) => _voteSessions.ContainsKey(guildId);

        public void AddSkip(Audio8SkipState state) => _skips[state.MessageId] = state;

        public bool TryGetSkip(ulong messageId, out Audio8SkipState state) => _skips.TryGetValue(messageId, out state);

        public bool TryRemoveSkip(Audio8SkipState state) => _skips.TryRemove(new KeyValuePair<ulong, Audio8SkipState>(state.MessageId, state));

        public void RemoveSkip(ulong messageId) => _skips.TryRemove(messageId, out _);

        public void DropGuild(ulong guildId)
        {
            foreach (var pair in _hoists.ToArray())
                if (pair.Value.GuildId == guildId)
                    _hoists.TryRemove(pair);

            foreach (var pair in _picks.ToArray())
                if (pair.Value.GuildId == guildId)
                    _picks.TryRemove(pair);

            foreach (var pair in _voteSkips.ToArray())
                if (pair.Value.GuildId == guildId)
                    _voteSkips.TryRemove(pair);

            foreach (var pair in _skips.ToArray())
                if (pair.Value.GuildId == guildId)
                    _skips.TryRemove(pair);

            if (_voteSessions.TryRemove(guildId, out var vote))
            {
                try { vote.Cts.Cancel(); }
                catch (ObjectDisposedException) { }
                vote.Cts.Dispose();
            }
        }

        public void RemoveStale()
        {
            var now = DateTimeOffset.UtcNow;

            foreach (var pair in _hoists.ToArray())
                if (now - pair.Value.CreatedAtUtc > Audio8Constants.MessageStateLifetime)
                    _hoists.TryRemove(pair);

            foreach (var pair in _picks.ToArray())
                if (now - pair.Value.CreatedAtUtc > Audio8Constants.MessageStateLifetime)
                    _picks.TryRemove(pair);

            foreach (var pair in _skips.ToArray())
                if (now - pair.Value.CreatedAtUtc > Audio8Constants.MessageStateLifetime)
                    _skips.TryRemove(pair);
        }
    }

    internal static class Audio8Controls
    {
        public const string NowPlayingId = "a8np";
        public const string HoistId = "a8hoist";
        public const string PickId = "a8pick";
        public const string VoteSkipId = "a8vskip";
        public const string SkipToTrackId = "a8skipnow";
        public const string QueuePickId = "a8qpick";
        public const string QueuePickModalId = "a8qpickmodal";
        public const string RecentPlaylistId = "a8recent";
        public const string LikesPlayId = "a8likesplay";

        public static Action<ComponentBuilder, int> NowPlaying(
            bool repeatEnabled,
            bool expanded = false,
            bool paused = false,
            bool showLike = false,
            int likeCount = 0) => (builder, _) =>
        {
            builder.WithButton("Скип", $"{NowPlayingId}:skip", ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiSkip));
            builder.WithButton(
                "Луп",
                $"{NowPlayingId}:loop",
                repeatEnabled ? ButtonStyle.Success : ButtonStyle.Secondary,
                new Emoji(Audio8Constants.EmojiLoop));
            builder.WithButton(
                null,
                $"{NowPlayingId}:menu",
                expanded ? ButtonStyle.Primary : ButtonStyle.Secondary,
                new Emoji(Audio8Constants.EmojiMenu));

            if (!expanded)
                return;

            builder.WithButton("Назад", $"{NowPlayingId}:previous", ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiPrevious), row: 1);
            builder.WithButton(
                paused ? "Играй" : "Пауза",
                $"{NowPlayingId}:pause",
                paused ? ButtonStyle.Success : ButtonStyle.Secondary,
                new Emoji(paused ? Audio8Constants.EmojiResume : Audio8Constants.EmojiPause),
                row: 1);
            builder.WithButton("Лист", $"{NowPlayingId}:queue", ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiQueue), row: 1);

            if (showLike)
            {
                var label = likeCount > 1 ? $"Лайк ({likeCount})" : likeCount == 1 ? "В лайках" : "Лайк";
                builder.WithButton(
                    label,
                    $"{NowPlayingId}:like",
                    likeCount > 0 ? ButtonStyle.Success : ButtonStyle.Secondary,
                    new Emoji(Audio8Constants.EmojiLike),
                    row: 1);
            }
        };

        public static Action<ComponentBuilder, int> LikesCard(string playlistUrl, ulong ownerId) => (builder, _) =>
        {
            builder.WithButton("Включить в войс", $"{LikesPlayId}:{ownerId}", ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiResume));
            builder.WithButton("Открыть в Spotify", style: ButtonStyle.Link, url: playlistUrl);
        };

        public static Action<ComponentBuilder, int> Hoist() => (builder, _) =>
            builder.WithButton("В начало листа", HoistId, ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiHoist));

        public static Action<ComponentBuilder, int> Picks(int count) => (builder, _) =>
        {
            for (var index = 0; index < count; index++)
                builder.WithButton(null, $"{PickId}:{index}", ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiNumbers[index]));
        };

        public static Action<ComponentBuilder, int> VoteSkip() => (builder, _) =>
            builder.WithButton("Пропустить озвучку", VoteSkipId, ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiSkip));

        public static Action<ComponentBuilder, int> SkipToTrack() => (builder, _) =>
            builder.WithButton("Скипнуть текущий", SkipToTrackId, ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiSkip));

        public static Action<ComponentBuilder, int> RecentPlaylists(int count) => (builder, _) =>
        {
            for (var index = 0; index < count; index++)
                builder.WithButton(null, $"{RecentPlaylistId}:{index}", ButtonStyle.Secondary, new Emoji(Audio8Constants.EmojiNumbers[index]));
        };

        public static Action<ComponentBuilder, int> QueuePick() => (builder, _) =>
            builder.WithButton("Выбрать трек", QueuePickId, ButtonStyle.Secondary, new Emoji("🎯"), row: 1);
    }

    internal sealed class Audio8Interactions : IDisposable
    {
        private static readonly TimeSpan RecoveryCooldown = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ReserveCooldown = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan FailureDedupeWindow = TimeSpan.FromSeconds(10);

        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastRecovery = new();
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastReserve = new();
        private readonly ConcurrentDictionary<ulong, byte> _reserveInFlight = new();
        private readonly ConcurrentDictionary<ulong, (string Key, DateTimeOffset At)> _recentFailures = new();

        private readonly IAudioService _audio;
        private readonly Audio8Service _service;
        private readonly Audio8SearchService _search;
        private readonly Audio8Reserve _reserve;
        private readonly Audio8SpotifyService _spotify;
        private readonly Audio8Db _db;
        private bool _disposed;

        public Audio8Interactions(
            IAudioService audio,
            Audio8Service service,
            Audio8SearchService search,
            Audio8Reserve reserve,
            Audio8SpotifyService spotify,
            Audio8Db db)
        {
            _audio = audio;
            _service = service;
            _search = search;
            _reserve = reserve;
            _spotify = spotify;
            _db = db;
            _audio.TrackStarted += OnTrackStartedAsync;
            _audio.TrackException += OnTrackExceptionAsync;
            _audio.TrackStuck += OnTrackStuckAsync;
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

            var kind = player.ClassifyAnnouncement(args.Track);
            if (kind is Audio8Announcement.None)
                return;

            _db.EnqueuePlay(player.GuildId, args.Track, _service.GetVoiceListenerIds(player.GuildId));

            var channel = _service.ResolveTextChannel(player);
            if (channel is null)
                return;

            try
            {
                var embed = await Audio8Embeds.NowPlaying(args.Track, player).ConfigureAwait(false);

                if (kind is Audio8Announcement.Repeat && player.NowPlayingMessage is { } existing)
                {
                    var showLike = player.NowPlayingExpanded && Audio8SpotifyService.Configured && Audio8SpotifyService.SupportsTrack(args.Track);
                    var likeCount = showLike ? await _spotify.CountLikesAsync(args.Track).ConfigureAwait(false) : 0;
                    var repeatControls = Audio8Controls.NowPlaying(player.RepeatEnabled, player.NowPlayingExpanded, player.State is PlayerState.Paused, showLike, likeCount);
                    await _service.ModifyAsync(existing, embed, repeatControls).ConfigureAwait(false);
                    return;
                }

                var previous = player.NowPlayingMessage;
                player.NowPlayingMessage = null;
                player.NowPlayingExpanded = false;
                var controls = Audio8Controls.NowPlaying(player.RepeatEnabled, false);
                player.NowPlayingMessage = await _service.SendWithControlsAsync(channel, embed, controls).ConfigureAwait(false);
                _ = ClearControlsAsync(previous);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(
                    Audio8Constants.LogSource,
                    $"Не удалось показать NowPlaying g={player.GuildId}: {ex.Message}");
            }
        }

        private Task OnTrackExceptionAsync(object sender, TrackExceptionEventArgs args)
        {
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
                return;

            await ReportTrackProblemAsync(source, track, userReason, logReason).ConfigureAwait(false);

            if (source is not Audio8Player player || player.SilentMode || track is null || !_service.IsBotInVoice(player.GuildId))
                return;

            var nowRecovery = DateTimeOffset.UtcNow;

            if (_lastRecovery.TryGetValue(player.GuildId, out var last) && nowRecovery - last < RecoveryCooldown)
                return;

            _lastRecovery[player.GuildId] = nowRecovery;

            if (_service.ResolveTextChannel(player) is not { } channel)
                return;

            try
            {
                await _search.OfferAlternativesAsync(player.GuildId, channel, track).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(
                    Audio8Constants.LogSource,
                    $"Не смог предложить замену g={player.GuildId}: {ex.Message}");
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

            try
            {
                var query = track.SourceName is "youtube" or "soundcloud" && track.Uri is not null
                    ? track.Uri.ToString()
                    : Audio8SearchService.BuildQuery(track);

                var channel = player.SilentMode ? null : _service.ResolveTextChannel(player);
                IUserMessage notice = null;
                if (channel is not null)
                {
                    try { notice = await _service.SendAsync(channel, await Audio8Embeds.Accent("резерв", $"🔁 {track.Title}: {Audio8Embeds.SourceLabel(track)} не отдал трек, ищу через резервный источник, это может занять до минуты")).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is HttpException or TimeoutException) { }
                }

                var (reserved, _) = await _reserve.ResolveAsync(query).ConfigureAwait(false);
                if (reserved is null || player.State is PlayerState.Destroyed || _service.IsVoteRunning(player.GuildId) || !_service.IsBotInVoice(player.GuildId))
                {
                    if (notice is not null)
                    {
                        try { await notice.DeleteAsync().ConfigureAwait(false); }
                        catch (Exception ex) when (ex is HttpException or TimeoutException) { }
                    }
                    return false;
                }

                var played = await player.LockedAsync(async () =>
                {
                    if (player.State is PlayerState.Destroyed || _service.IsVoteRunning(player.GuildId) || !_service.IsBotInVoice(player.GuildId))
                        return false;

                    if (player.CurrentTrack is null)
                        await player.PlayAsync(reserved, enqueue: false).ConfigureAwait(false);
                    else
                        await player.Queue.InsertAsync(0, new TrackQueueItem(new TrackReference(reserved))).ConfigureAwait(false);

                    return true;
                }).ConfigureAwait(false);

                if (!played)
                    return false;

                await LoggingService.LogInformationAsync(Audio8Constants.LogSource,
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
                await LoggingService.LogWarningAsync(Audio8Constants.LogSource,
                    $"Резерв не сработал g={player.GuildId}: {ex.Message}").ConfigureAwait(false);
                return false;
            }
            finally
            {
                _reserveInFlight.TryRemove(player.GuildId, out _);
            }
        }

        private async Task OnTrackStuckAsync(object sender, TrackStuckEventArgs args)
        {
            await ReportTrackProblemAsync(
                args.Player,
                args.Track,
                $"трек завис больше чем на {args.Threshold.TotalSeconds:0}с, пропускаю",
                $"TrackStuck: {args.Threshold}").ConfigureAwait(false);

            if (args.Player is not Audio8Player player)
                return;

            try
            {
                if (player.Queue.IsEmpty)
                    await player.StopAsync().ConfigureAwait(false);
                else
                    await _service.SkipAsync(player, position: null).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(
                    Audio8Constants.LogSource,
                    $"Не удалось снять зависший трек g={player.GuildId}: {ex.Message}");
            }
        }

        private async Task ReportTrackProblemAsync(
            ILavalinkPlayer source,
            LavalinkTrack track,
            string userReason,
            string logReason)
        {
            await LoggingService.LogWarningAsync(
                Audio8Constants.LogSource,
                $"{logReason} g={source?.GuildId} track={track?.Title}");

            if (source is not Audio8Player player || player.SilentMode)
                return;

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
            _audio.TrackException -= OnTrackExceptionAsync;
            _audio.TrackStuck -= OnTrackStuckAsync;
        }
    }

    public sealed class Audio8Components : InteractionModuleBase<SocketInteractionContext>
    {
        private readonly Audio8Service _service;
        private readonly Audio8MessageStates _states;
        private readonly Audio8SpotifyService _spotify;

        internal Audio8Components(Audio8Service service, Audio8MessageStates states, Audio8SpotifyService spotify)
        {
            _service = service;
            _states = states;
            _spotify = spotify;
        }

        private async Task<bool> VoteBlocksAsync()
        {
            if (!_service.IsVoteRunning(Context.Guild.Id))
                return false;

            await RespondAsync("идёт голосование, дождись конца", ephemeral: true);
            return true;
        }

        [ComponentInteraction($"{Audio8Controls.NowPlayingId}:*")]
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

            if (action == "skip")
            {
                await component.DeferAsync();
                await _service.SkipAsync(player, position: null);
                return;
            }

            if (action == "queue")
            {
                await component.DeferAsync();

                if (Context.Channel is ITextChannel channel)
                    await _service.SendQueueAsync(player, channel);

                return;
            }

            if (action == "previous")
            {
                await component.DeferAsync();

                var previous = await _service.PlayPreviousAsync(player);

                if (Context.Channel is ITextChannel text)
                {
                    await _service.SendAsync(text, previous is null
                        ? await Audio8Embeds.Error("назад", "предыдущего трека нет")
                        : await Audio8Embeds.Previous(previous));
                }

                return;
            }

            if (action == "pause")
            {
                if (player.CurrentTrack is null)
                {
                    await RespondAsync("сейчас ничего не играет", ephemeral: true);
                    return;
                }

                await component.DeferAsync();

                if (player.State is PlayerState.Paused)
                    await player.ResumeAsync();
                else
                    await player.PauseAsync();

                await RepaintNowPlayingAsync(component, player);
                return;
            }

            if (action == "menu")
            {
                await component.DeferAsync();
                player.NowPlayingExpanded = !player.NowPlayingExpanded;
                await RepaintNowPlayingAsync(component, player);
                return;
            }

            if (action == "like")
            {
                if (!Audio8SpotifyService.Configured)
                {
                    await RespondAsync("лайки Spotify не настроены", ephemeral: true);
                    return;
                }

                if (player.CurrentTrack is null)
                {
                    await RespondAsync("сейчас ничего не играет", ephemeral: true);
                    return;
                }

                if (!Audio8SpotifyService.SupportsTrack(player.CurrentTrack))
                {
                    await RespondAsync("такой трек нельзя добавить в Spotify", ephemeral: true);
                    return;
                }

                await component.DeferAsync();

                var displayName = Context.User is IGuildUser gu ? gu.DisplayName : Context.User.Username;
                var outcome = await _spotify.ToggleLikeAsync(Context.User.Id, displayName, player.CurrentTrack);

                if (!outcome.Ok)
                {
                    await component.FollowupAsync(embed: await Audio8Embeds.Error("лайк", outcome.Error), ephemeral: true);
                    return;
                }

                await RepaintNowPlayingAsync(component, player, outcome.LikeCount);

                var trackLink = TrackLink(outcome.Track.Title, outcome.Track.Url);
                var trackLabel = string.IsNullOrWhiteSpace(outcome.Track.Author)
                    ? trackLink
                    : $"{trackLink} - {outcome.Track.Author}";

                var description = outcome.AddedToPlaylist
                    ? $"❤️ Добавил {trackLabel} в [твой плейлист]({outcome.PlaylistUrl})" +
                      (outcome.IsNewPlaylist ? "\nОткрой ссылку и добавь плейлист к себе, все новые лайки будут появляться там автоматически" : "")
                    : $"💔 Убрал {trackLabel} из [твоего плейлиста]({outcome.PlaylistUrl})";

                var linkButton = new ComponentBuilder()
                    .WithButton("Открыть в Spotify", style: ButtonStyle.Link, url: outcome.PlaylistUrl)
                    .Build();

                await component.FollowupAsync(
                    embed: await Audio8Embeds.Accent("лайки", description),
                    components: linkButton,
                    ephemeral: true);
                return;
            }

            if (action != "loop")
            {
                await component.DeferAsync();
                return;
            }

            await component.DeferAsync();
            player.ToggleRepeat();
            await RepaintNowPlayingAsync(component, player);
        }

        private async Task RepaintNowPlayingAsync(SocketMessageComponent component, Audio8Player player, int? knownLikeCount = null)
        {
            if (player.CurrentTrack is not { } track)
                return;

            var embed = await Audio8Embeds.NowPlaying(track, player);
            var showLike = player.NowPlayingExpanded && Audio8SpotifyService.Configured && Audio8SpotifyService.SupportsTrack(track);
            var likeCount = showLike ? (knownLikeCount ?? await _spotify.CountLikesAsync(track)) : 0;
            var controls = _service.BuildControls(
                Audio8Controls.NowPlaying(player.RepeatEnabled, player.NowPlayingExpanded, player.State is PlayerState.Paused, showLike, likeCount));

            await component.ModifyOriginalResponseAsync(message =>
            {
                message.Embed = embed;
                message.Components = controls;
            });
        }

        [ComponentInteraction($"{Audio8Controls.LikesPlayId}:*")]
        public async Task PlayLikesAsync(string ownerIdRaw)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (await VoteBlocksAsync())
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

            await component.DeferAsync();

            var playlist = await _spotify.GetUserPlaylistAsync(ownerId);
            if (playlist is null)
            {
                await component.FollowupAsync(embed: await Audio8Embeds.Error("лайки", "плейлист не найден"), ephemeral: true);
                return;
            }

            try
            {
                player ??= await _service.JoinAsync(voiceChannel, component.Channel.Id);

                var result = await _service.LoadAsync(playlist.Value.PlaylistUrl);
                if (!result.HasMatches)
                {
                    await component.FollowupAsync(
                        embed: await Audio8Embeds.Error("лайки", "плейлист пустой или Spotify не отдал треки"),
                        ephemeral: true);
                    return;
                }

                var plan = new Audio8QueryPlan(playlist.Value.PlaylistUrl, 0, null, null);
                var outcome = await _service.EnqueueAsync(player, result, plan);

                if (outcome.Kind is Audio8PlayKind.Playlist)
                {
                    await component.FollowupAsync(embed: await Audio8Embeds.PlaylistEnqueued(outcome));
                    return;
                }

                if (outcome.Track is not null)
                    await component.FollowupAsync(embed: await Audio8Embeds.Enqueued(outcome.Track));
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(Audio8Constants.LogSource, $"Плейлист лайков не запустился g={Context.Guild.Id}", ex);
                await component.FollowupAsync(
                    embed: await Audio8Embeds.Error("лайки", "не смог поставить плейлист, детали в логах"),
                    ephemeral: true);
            }
        }

        [ComponentInteraction(Audio8Controls.HoistId)]
        public async Task HoistAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (await VoteBlocksAsync())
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

            if (!await _service.HoistAsync(player, state.TrackKey))
            {
                await component.FollowupAsync("трека уже нет в очереди", ephemeral: true);
                return;
            }

            var track = player.Queue.FirstOrDefault()?.Track;
            if (track is null)
                return;

            var embed = await Audio8Embeds.Hoisted(track);
            var controls = _service.BuildControls(Audio8Controls.SkipToTrack());

            await component.ModifyOriginalResponseAsync(message =>
            {
                message.Embed = embed;
                message.Components = controls;
            });

            _states.AddSkip(new Audio8SkipState(
                state.GuildId,
                component.Message.Id,
                state.RequestedByUserId,
                Audio8Service.TrackKey(track),
                DateTimeOffset.UtcNow));
        }

        [ComponentInteraction($"{Audio8Controls.PickId}:*")]
        public async Task PickAsync(string indexRaw)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (await VoteBlocksAsync())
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
                return true;
            });

            var embed = await Audio8Embeds.PickChosen(picked);
            var controls = _service.BuildControls(queued ? Audio8Controls.SkipToTrack() : null);

            await component.ModifyOriginalResponseAsync(message =>
            {
                message.Embed = embed;
                message.Components = controls;
            });

            if (queued)
            {
                _states.AddSkip(new Audio8SkipState(
                    state.GuildId,
                    component.Message.Id,
                    state.RequestedByUserId == 0 ? Context.User.Id : state.RequestedByUserId,
                    Audio8Service.TrackKey(picked),
                    DateTimeOffset.UtcNow));
            }
        }

        [ComponentInteraction(Audio8Controls.VoteSkipId)]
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
                    await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Пропуск озвучки не удался: {ex.Message}");
                }
            }

            state.Skip.TrySetResult(true);
        }

        [ComponentInteraction(Audio8Controls.SkipToTrackId)]
        public async Task SkipToTrackAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (await VoteBlocksAsync())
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

            if (!await _service.SkipToQueuedAsync(player, state.TrackKey))
            {
                await component.FollowupAsync("трек уже не первый в очереди", ephemeral: true);
                return;
            }

            var cleared = _service.BuildControls(null);
            await component.ModifyOriginalResponseAsync(message => message.Components = cleared);
        }

        [ComponentInteraction($"{Audio8Controls.RecentPlaylistId}:*")]
        public async Task RecentPlaylistAsync(string indexRaw)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (await VoteBlocksAsync())
                return;

            var recent = _service.GetRecentPlaylists(Context.Guild.Id);

            if (!int.TryParse(indexRaw, out var index) || index < 0 || index >= recent.Count)
            {
                await RespondAsync("этого плейлиста больше нет в списке", ephemeral: true);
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

            await component.DeferAsync();

            var chosen = recent[index];

            try
            {
                player ??= await _service.JoinAsync(voiceChannel, component.Channel.Id);

                var result = await _service.LoadAsync(chosen.Url);
                if (!result.HasMatches)
                {
                    await component.FollowupAsync(
                        embed: await Audio8Embeds.Error("недавние плейлисты", $"не смог загрузить {chosen.Name}"),
                        ephemeral: true);
                    return;
                }

                var plan = new Audio8QueryPlan(chosen.Url, 0, null, null);
                var outcome = await _service.EnqueueAsync(player, result, plan);

                if (outcome.Kind is Audio8PlayKind.Playlist)
                {
                    _service.RememberPlaylist(Context.Guild.Id, outcome.PlaylistName, outcome.PlaylistUrl);
                    await component.FollowupAsync(embed: await Audio8Embeds.PlaylistEnqueued(outcome));
                    return;
                }

                if (outcome.Track is not null)
                    await component.FollowupAsync(embed: await Audio8Embeds.Enqueued(outcome.Track));
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(Audio8Constants.LogSource, $"Недавний плейлист не запустился g={Context.Guild.Id}", ex);
                await component.FollowupAsync(
                    embed: await Audio8Embeds.Error("недавние плейлисты", "не смог поставить плейлист, детали в логах"),
                    ephemeral: true);
            }
        }

        [ComponentInteraction(Audio8Controls.QueuePickId)]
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

            await Context.Interaction.RespondWithModalAsync<Audio8QueuePickModal>(Audio8Controls.QueuePickModalId);
        }

        [ModalInteraction(Audio8Controls.QueuePickModalId)]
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

            if (!int.TryParse(modal.Position?.Trim(), out var position))
            {
                await RespondAsync("номер трека - это число", ephemeral: true);
                return;
            }

            await DeferAsync(ephemeral: true);

            var playNow = ParseFlag(modal.PlayNow, fallback: true);
            var dropBefore = ParseFlag(modal.DropBefore, fallback: false);

            var result = await _service.PickFromQueueAsync(player, position, playNow, dropBefore);

            if (!result.Found)
            {
                await FollowupAsync($"в очереди нет трека с номером {position} (всего {result.QueueCount})", ephemeral: true);
                return;
            }

            await FollowupAsync(embed: await Audio8Embeds.QueuePicked(result), ephemeral: true);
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

        [InputLabel("Номер трека в очереди")]
        [ModalTextInput("position", placeholder: "например 32", maxLength: 5)]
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

        public Embed Build(Audio8StatsContext context)
        {
            LavalinkServerStatistics snapshot;
            DateTimeOffset at;

            lock (_gate)
            {
                snapshot = _latest;
                at = _latestAtUtc;
            }

            return snapshot is null ? null : Audio8Embeds.Stats(snapshot, DateTimeOffset.UtcNow - at, context);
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
                Audio8Constants.LogSource,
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
