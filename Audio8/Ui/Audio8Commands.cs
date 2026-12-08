using Discord;
using Discord.Commands;
using Discord.Net;
using Lavalink4NET.Players;
using Lavalink4NET.Rest.Entities.Tracks;
using sblngavnav6.Common;
using sblngavnav6.Core;
using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Common.Utils.Time;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    [RequireGuild]
    public sealed class Audio8Commands : ModuleBase<SocketCommandContext>
    {
        private static readonly ConcurrentDictionary<ulong, string> LastMissed = new();

        private readonly Audio8Service _service;
        private readonly Audio8SearchService _search;
        private readonly Audio8Reserve _reserve;
        private readonly Audio8VoteService _vote;
        private readonly Audio8SpotifyService _spotify;
        private readonly Audio8Db _db;
        private readonly IHttpClientFactory _httpClientFactory;

        internal Audio8Commands(
            Audio8Service service,
            Audio8SearchService search,
            Audio8Reserve reserve,
            Audio8VoteService vote,
            Audio8SpotifyService spotify,
            Audio8Db db,
            IHttpClientFactory httpClientFactory)
        {
            _service = service;
            _search = search;
            _reserve = reserve;
            _vote = vote;
            _spotify = spotify;
            _db = db;
            _httpClientFactory = httpClientFactory;
        }

        private static readonly string[] AudioExtensions =
            [".mp3", ".ogg", ".opus", ".wav", ".flac", ".m4a", ".aac", ".webm", ".mp4", ".mov"];

        [Command("играй")]
        [Alias("и")]
        public async Task PlayAsync([Remainder] string searchQuery = null)
        {
            (string Url, string Title, string Author)? attachment = null;
            Audio8QueryPlan query;

            if (string.IsNullOrWhiteSpace(searchQuery))
            {
                attachment = await ResolveAudioAttachmentAsync();
                if (attachment is null)
                {
                    await CommandHandler.ReportMissingArgsAsync(Context, "играй");
                    return;
                }

                query = new Audio8QueryPlan(attachment.Value.Url, 0, null, null);
            }
            else
            {
                query = Audio8Query.Normalize(searchQuery, _service.GetSearchPrefix(Context.Guild.Id));

                if (!Audio8Query.IsAllowedUrl(query.Identifier))
                {
                    await ReplyAsync(embed: await Audio8Embeds.Error("играй", "такие ссылки не поддерживаются, только YouTube, SoundCloud, Spotify и вложения Discord"));
                    return;
                }
            }

            var player = await EnsurePlayerAsync();
            if (player is null)
                return;

            var result = await _service.LoadAsync(query.Identifier);

            if (!result.HasMatches && !string.IsNullOrEmpty(query.FallbackIdentifier))
            {
                var fallback = await _service.LoadAsync(query.FallbackIdentifier);
                if (fallback.HasMatches)
                {
                    result = fallback;
                    query = query with { PlaylistIndex = 0, SelectedTrackId = null };
                }
            }

            var (sourceName, isUrl) = Audio8Query.Detect(query.Identifier);
            var reserveTried = false;

            if (!result.HasMatches && Audio8Reserve.Configured && sourceName is "YouTube" or "SoundCloud" && (result.IsFailed || isUrl))
            {
                var rawReserveQuery = !string.IsNullOrEmpty(query.FallbackIdentifier)
                    ? query.FallbackIdentifier
                    : isUrl || sourceName == "SoundCloud" ? query.Identifier : Audio8Query.StripPrefix(query.Identifier);

                var reserveQuery = Audio8Query.SanitizeReserveQuery(rawReserveQuery, isUrl || !string.IsNullOrEmpty(query.FallbackIdentifier));
                if (!string.IsNullOrEmpty(reserveQuery))
                {
                    reserveTried = true;
                    var (reserved, _) = await RunReserveWithNoticeAsync(
                        reserveQuery,
                        $"🔁 {sourceName} не отдал трек, ищу через резервный источник, это может занять до минуты",
                        "🔁 нашёл через резервный источник, ставлю");

                    if (reserved is not null)
                    {
                        result = TrackLoadResult.CreateTrack(reserved);
                        query = query with { PlaylistIndex = 0, SelectedTrackId = null };
                    }
                }
            }

            if (!result.HasMatches)
            {
                if (!string.IsNullOrWhiteSpace(searchQuery))
                    LastMissed[Context.Guild.Id] = searchQuery.Trim();

                if (Context.Channel is ITextChannel textChannel &&
                    await _search.TryRecoverAsync(Context.Guild.Id, textChannel, Context.User.Id, query.Identifier, result))
                {
                    return;
                }

                await ReplyAsync(embed: await Audio8Embeds.Error("играй", Audio8Reserve.Configured && !reserveTried
                    ? $"ничего не нашлось по запросу..., попробуй `{Global.Vars.Cfg.pref1.Trim()} резерв`"
                    : "ничего не нашлось по запросу..."));
                return;
            }

            player = await EnsureAliveAfterWaitAsync(player, "играй");
            if (player is null)
                return;

            if (attachment is not null && !result.IsPlaylist && result.Track is { } loaded)
            {
                var title = string.IsNullOrWhiteSpace(loaded.Title) || loaded.Title.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase)
                    ? attachment.Value.Title
                    : loaded.Title;
                var author = string.IsNullOrWhiteSpace(loaded.Author) || loaded.Author.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase)
                    ? attachment.Value.Author
                    : loaded.Author;

                result = TrackLoadResult.CreateTrack(loaded with { Title = title, Author = author });
            }

            var outcome = await _service.EnqueueAsync(player, result, query);

            switch (outcome.Kind)
            {
                case Audio8PlayKind.Playlist:
                    _service.RememberPlaylist(Context.Guild.Id, outcome.PlaylistName, outcome.PlaylistUrl);
                    await _service.SendPlaylistEnqueuedAsync(Context.Channel, Context.Guild.Id, Context.User.Id, outcome);
                    break;

                case Audio8PlayKind.Enqueued:
                    await _service.SendEnqueuedAsync(Context.Channel, Context.Guild.Id, Context.User.Id, outcome.Track);
                    break;

                case Audio8PlayKind.Nothing:
                    await ReplyAsync(embed: await Audio8Embeds.Error("играй", "нечего ставить в очередь"));
                    break;
            }
        }

        [Command("резерв")]
        [Cooldown(10)]
        public async Task ReserveAsync([Remainder] string searchQuery = null)
        {
            if (!Audio8Reserve.Configured)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("резерв", "резервный источник не настроен"));
                return;
            }

            searchQuery = string.IsNullOrWhiteSpace(searchQuery)
                ? LastMissed.GetValueOrDefault(Context.Guild.Id)
                : searchQuery.Trim();

            if (string.IsNullOrWhiteSpace(searchQuery))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("резерв", "нечего повторять, напиши запрос или ссылку"));
                return;
            }

            var plan = Audio8Query.Normalize(searchQuery, Prefixes.YouTube);
            var (sourceName, isUrl) = Audio8Query.Detect(plan.Identifier);

            if (plan.Identifier.StartsWith(Prefixes.TtsScheme, StringComparison.OrdinalIgnoreCase)
                || !Audio8Query.IsAllowedUrl(plan.Identifier)
                || (isUrl && sourceName is not ("YouTube" or "SoundCloud")))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("резерв", "такие ссылки не поддерживаются, только YouTube и SoundCloud"));
                return;
            }

            var rawReserveQuery = !string.IsNullOrEmpty(plan.FallbackIdentifier)
                ? plan.FallbackIdentifier
                : isUrl || sourceName == "SoundCloud" ? plan.Identifier : Audio8Query.StripPrefix(plan.Identifier);

            var reserveQuery = Audio8Query.SanitizeReserveQuery(rawReserveQuery, isUrl || !string.IsNullOrEmpty(plan.FallbackIdentifier));
            if (string.IsNullOrWhiteSpace(reserveQuery))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("резерв", "такие ссылки не поддерживаются, только YouTube и SoundCloud"));
                return;
            }

            var player = await EnsurePlayerAsync();
            if (player is null)
                return;

            var (track, _) = await RunReserveWithNoticeAsync(
                reserveQuery,
                "🔁 ищу через резервный источник, это может занять до минуты",
                "🔁 нашёл через резервный источник, ставлю");
            if (track is null)
                return;

            LastMissed.TryRemove(Context.Guild.Id, out _);

            player = await EnsureAliveAfterWaitAsync(player, "резерв");
            if (player is null)
                return;

            var outcome = await _service.EnqueueAsync(player, TrackLoadResult.CreateTrack(track), new Audio8QueryPlan(searchQuery, 0, null, null));

            if (outcome.Kind is Audio8PlayKind.Enqueued)
                await _service.SendEnqueuedAsync(Context.Channel, Context.Guild.Id, Context.User.Id, outcome.Track);
        }

        private async Task<(Lavalink4NET.Tracks.LavalinkTrack Track, string Error)> RunReserveWithNoticeAsync(
            string reserveQuery,
            string pendingText,
            string successText)
        {
            var notice = await ReplyAsync(embed: await Audio8Embeds.Accent("резерв", pendingText));
            using var typing = Context.Channel.EnterTypingState();

            var (track, error) = await _reserve.ResolveAsync(reserveQuery);
            var embed = track is not null
                ? await Audio8Embeds.Accent("резерв", successText)
                : await Audio8Embeds.Error("резерв", $"резерв тоже не нашёл трек: {error}");

            if (notice is not null)
            {
                try { await _service.ModifyAsync(notice, embed); }
                catch (Exception ex) when (ex is HttpException or TimeoutException) { }
            }

            return (track, error);
        }

        private async Task<Audio8Player> EnsureAliveAfterWaitAsync(Audio8Player player, string scope)
        {
            if (player.State is PlayerState.Destroyed || !_service.IsBotInVoice(Context.Guild.Id))
                return await EnsurePlayerAsync();

            if (!_service.IsVoteRunning(Context.Guild.Id))
                return player;

            await ReplyAsync(embed: await Audio8Embeds.Error(scope, "идёт голосование, дождись конца"));
            return null;
        }

        [Command("озвучь")]
        [Alias("ттс")]
        [Cooldown(5)]
        public async Task SpeakAsync([Remainder] string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                await ReplyAsync("напиши текст для озвучки");
                return;
            }

            var clean = text.Trim();
            if (clean.Length > Limits.MaxTtsLength)
            {
                await ReplyAsync($"слишком длинный текст для озвучки (максимум {Limits.MaxTtsLength} символов)");
                return;
            }

            await PlayAsync($"{Prefixes.TtsScheme}{clean}");
        }

        [Command("выйди")]
        [Alias("л")]
        public async Task LeaveAsync()
        {
            if (!await RequireConnectedAsync())
                return;

            await _service.LeaveAsync(Context.Guild.Id, reportSession: true);
        }

        [Command("источник")]
        [Alias("сорс", "деф")]
        public async Task DefaultSourceAsync([Remainder] string source = null)
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                var current = Audio8Query.DisplayName(_service.GetSearchPrefix(Context.Guild.Id));
                await ReplyAsync(embed: await Audio8Embeds.Accent("источник",
                    $"дефолтный источник для `x и`: **{current}**\nсменить: `x источник ютуб / спотик / склауд`"));
                return;
            }

            var prefix = Audio8Query.TryParsePrefix(source);
            if (prefix is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("источник", "не знаю такой. доступно: **ютуб** / **спотик** / **склауд**"));
                return;
            }

            _service.SetSearchPrefix(Context.Guild.Id, prefix);
            await ReplyAsync(embed: await Audio8Embeds.Accent("источник",
                $"🎚️ Дефолтный источник для `x и` теперь: **{Audio8Query.DisplayName(prefix)}**"));
        }

        [Command("скип")]
        [Alias("ск")]
        public async Task SkipAsync([Optional] int? index)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var skip = await _service.SkipAsync(player, index, _db);
            if (!skip.Ok)
            {
                var error = index.HasValue
                    ? $"в очереди нет трека с номером {index}"
                    : "в очереди больше ничего нет =(";

                await ReplyAsync(embed: await Audio8Embeds.Error("скип", error));
                return;
            }

            await ReplyAsync(embed: await Audio8Embeds.Skipped(skip));
        }

        [Command("недавние")]
        [Alias("нед", "последние")]
        public async Task RecentPlaylistsAsync()
        {
            var recent = _service.GetRecentPlaylists(Context.Guild.Id);

            if (recent.Count == 0)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("недавние плейлисты", "плейлистов ещё не было"));
                return;
            }

            var message = await _service.SendWithControlsAsync(
                Context.Channel,
                await Audio8Embeds.RecentPlaylists(recent),
                Audio8Controls.RecentPlaylists(recent.Count),
                scope: Audio8Scopes.Recent(Context.Guild.Id));

            _service.States.AddRecent(message.Id, Context.Guild.Id, recent);
        }

        [Command("плейлист")]
        [Alias("лист")]
        public async Task QueueAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (Context.Channel is not ITextChannel channel)
                return;

            await _service.SendQueueAsync(player, channel);
        }

        [Command("перемешай")]
        [Alias("шафл", "перемешка")]
        [Cooldown(5)]
        public async Task ShuffleAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var count = await _service.ShuffleAsync(player);
            if (count == 0)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("шафл", "в очереди нечего мешать (нужно ≥2 трека)"));
                return;
            }

            await ReplyAsync(embed: await Audio8Embeds.Accent("шафл", $"🔀 **Очередь перемешана** ({count} треков)"));
        }

        [Command("пауза")]
        [Alias("пз")]
        public Task PauseAsync() => SetPausedAsync(pause: true);

        [Command("продолжи")]
        [Alias("прод")]
        public Task ResumeAsync() => SetPausedAsync(pause: false);

        private async Task SetPausedAsync(bool pause)
        {
            var tag = pause ? "пауза" : "продолжи";
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var (ok, error, track) = await player.LockedAsync(async () =>
            {
                var current = player.CurrentTrack;
                if (current is null)
                    return (false, "так ничего не играет", (Lavalink4NET.Tracks.LavalinkTrack)null);

                var isPaused = player.IsPaused || player.State is PlayerState.Paused;
                if (pause == isPaused)
                    return (false, pause ? "але, я уже на паузе" : "я не на паузе!!", current);

                await (pause ? player.PauseAsync() : player.ResumeAsync()).ConfigureAwait(false);
                return (true, (string)null, current);
            });

            if (!ok)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error(tag, error));
                return;
            }

            _ = _service.SaveSnapshotNowAsync();
            var label = TrackLabel(track.Author, track.Title, track.Uri?.ToString());
            await ReplyAsync(embed: await Audio8Embeds.Info(tag,
                pause ? $"Поставил на паузу: {label} ⏸️" : $"Продолжаю: {label} ▶️"));
        }

        [Command("плеер")]
        [Alias("сейчас")]
        public async Task PlayerPanelAsync([Remainder] string option = null)
        {
            if (!string.IsNullOrWhiteSpace(option))
            {
                var normalized = option.Trim().ToLowerInvariant();
                if (normalized is not ("подсказки" or "кнопки"))
                {
                    await ReplyAsync(embed: await Audio8Embeds.Error("плеер", "неизвестный параметр, попробуй `плеер подсказки`"));
                    return;
                }

                var enabled = _service.ToggleButtonLabels(Context.Guild.Id);
                _ = _service.SaveSnapshotNowAsync();

                await ReplyAsync(embed: await Audio8Embeds.Accent("плеер",
                    $"🎚️ Подписи кнопок плеера теперь: **{(enabled ? "включены" : "выключены")}**"));

                var current = _service.GetPlayer(Context.Guild.Id);
                if (current?.CurrentTrack is not null
                    && Context.Channel is ITextChannel panelChannel
                    && Audio8Service.IsInSameVoice(Context.User, current))
                {
                    await _service.SendNowPlayingAsync(current, panelChannel);
                }
                return;
            }

            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (player.CurrentTrack is null || Context.Channel is not ITextChannel channel)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("плеер", "сейчас ничего не играет"));
                return;
            }

            await _service.SendNowPlayingAsync(player, channel);
        }

        [Command("останови")]
        [Alias("стоп")]
        public async Task StopAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            await _service.StopPlaybackAsync(player);
            await ReplyAsync(embed: await Audio8Embeds.Info("стоп", "стопнулся и очистил плейлист ⛔"));
        }

        [Command("громкость")]
        [Alias("гр")]
        public async Task VolumeAsync([Optional] int? level)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (!level.HasValue)
            {
                await ReplyAsync(embed: await Audio8Embeds.Accent("громкость",
                    $"**Сейчас - {(int)Math.Round(player.Volume * 100)} 📶**\n" +
                    $"сменить: `x гр {Limits.MinVolume}-{Limits.MaxVolume}`"));
                return;
            }

            var volume = level.Value;

            if (volume < Limits.MinVolume || volume > Limits.MaxVolume)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("громкость",
                    $"только значения {Limits.MinVolume}-{Limits.MaxVolume}"));
                return;
            }

            await player.SetVolumeAsync(volume / 100f);
            await ReplyAsync(embed: await Audio8Embeds.Accent("громкость", $"**Громкость - {volume} 📶**"));
        }

        [Command("басс")]
        [Alias("бс")]
        public async Task BassBoostAsync([Optional] int? level)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (!level.HasValue)
            {
                await ReplyAsync(embed: await Audio8Embeds.Accent("басс",
                    $"🔊 Ступень **{player.BassBoostLevel}** из {Limits.MaxBassBoost} - **{Audio8Service.BassBoostName(player.BassBoostLevel)}**\n" +
                    $"сменить: `x бс 1..{Limits.MaxBassBoost}`, где **1** - выключено"));
                return;
            }

            if (level.Value < Limits.MinBassBoost || level.Value > Limits.MaxBassBoost)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("басс",
                    $"только ступени {Limits.MinBassBoost}-{Limits.MaxBassBoost}, где **1** - выключено"));
                return;
            }

            await _service.SetBassBoostAsync(player, level.Value);

            var description = level.Value == Limits.MinBassBoost
                ? "⛔ **Басс-буст выключен**"
                : $"🔊 **Басс-буст: ур. {level.Value}** ({Audio8Service.BassBoostName(level.Value)})";

            await ReplyAsync(embed: await Audio8Embeds.Accent("басс", description));
        }

        [Command("назад")]
        [Alias("пред", "предыдущий")]
        public async Task PreviousAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var previous = await _service.PlayPreviousAsync(player);
            if (previous is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("назад", "истории ещё нет"));
                return;
            }

            await ReplyAsync(embed: await Audio8Embeds.Previous(previous));
        }

        [Command("фильтр")]
        [Alias("фильтры", "эффект")]
        public async Task FilterAsync([Remainder] string preset = null)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (string.IsNullOrWhiteSpace(preset))
            {
                await ReplyAsync(embed: await Audio8Embeds.FilterList(player.FilterPreset));
                return;
            }

            var applied = await _service.ApplyFilterAsync(player, preset);
            if (applied is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("фильтр",
                    $"не знаю такой. доступно: {string.Join(", ", Audio8Filters.Presets)}"));
                return;
            }

            await ReplyAsync(embed: await Audio8Embeds.Filter(applied));
        }

        [Command("залупа")]
        [Alias("луп")]
        public async Task LoopAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var (enabled, _) = await _service.ToggleRepeatAsync(player);

            await ReplyAsync(embed: await Audio8Embeds.Accent("луп", enabled ? "🔁 **Луп вкл**" : "⛔ **Луп выкл**"));
        }

        [Command("радио")]
        [Alias("авто", "волна")]
        public async Task RadioAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var (enabled, _) = await _service.ToggleAutoplayAsync(player, _db);

            await ReplyAsync(embed: await Audio8Embeds.Accent("радио", enabled
                ? "📻 **Радио вкл** - после очереди подбираю похожие треки"
                : "⛔ **Радио выкл**"));
        }

        [Command("перейти")]
        [Alias("пр")]
        public async Task SeekAsync([Remainder] string timecode)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var track = player.CurrentTrack;
            if (track is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("перейти", "так ничего не играет"));
                return;
            }

            if (!track.IsSeekable || track.Duration <= TimeSpan.Zero)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("перейти", "этот трек нельзя перемотать"));
                return;
            }

            var current = player.Position?.Position ?? TimeSpan.Zero;
            if (!TryParseSeek(timecode, current, out var position))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("перейти", "формат `мм:сс`, `чч:мм:сс` или сдвиг `+30` / `-15` / `+1:30`"));
                return;
            }

            position = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, track.Duration.Ticks));
            var icon = position < current ? "⏪" : "⏩";

            await player.SeekAsync(position);
            await ReplyAsync(embed: await Audio8Embeds.Info("перейти", $"{icon} Перемотал на **{FormatTime(position)}**"));
        }

        private async Task<(string Url, string Title, string Author)?> ResolveAudioAttachmentAsync()
        {
            if (FindAudioAttachment(Context.Message) is { } own)
                return own;

            if (Context.Message.ReferencedMessage is { } referenced && FindAudioAttachment(referenced) is { } reply)
                return reply;

            if (Context.Message.Reference?.MessageId.IsSpecified == true)
            {
                try
                {
                    var fetched = await Context.Channel.GetMessageAsync(Context.Message.Reference.MessageId.Value);
                    if (fetched is not null && FindAudioAttachment(fetched) is { } loaded)
                        return loaded;
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException) { }
            }

            return null;
        }

        private static (string Url, string Title, string Author)? FindAudioAttachment(IMessage message)
        {
            var file = message?.Attachments.FirstOrDefault(item =>
                Uri.TryCreate(item.Url, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && (item.ContentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true
                    || AudioExtensions.Contains(Path.GetExtension(item.Filename), StringComparer.OrdinalIgnoreCase)));

            if (file is null)
                return null;

            var title = file.Filename.Equals("voice-message.ogg", StringComparison.OrdinalIgnoreCase)
                ? "Голосовое сообщение"
                : Path.GetFileNameWithoutExtension(file.Filename);

            if (string.IsNullOrWhiteSpace(title))
                title = "Аудио из Discord";

            var author = message.Author is IGuildUser member
                ? member.DisplayName
                : message.Author?.Username ?? "Discord";

            return (file.Url, title, author);
        }

        [Command("голосование")]
        [Alias("голос")]
        [Cooldown(15)]
        public async Task VoteAsync([Remainder] string options)
        {
            var items = (options ?? string.Empty)
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (items.Count < 2)
            {
                await ReplyAsync("для голосования нужно минимум 2 варианта через `|`");
                return;
            }

            if (items.Count > Limits.MaxVoteItems)
            {
                await ReplyAsync($"слишком много вариантов ({items.Count}), беру первые {Limits.MaxVoteItems}");
                items = items.Take(Limits.MaxVoteItems).ToList();
            }

            for (var i = 0; i < items.Count; i++)
                items[i] = Truncate(items[i], Limits.MaxVoteItemLength);

            var totalChars = items.Sum(item => item.Length);
            if (totalChars > Limits.MaxVoteTotalLength)
            {
                await ReplyAsync($"слишком длинный список вариантов (максимум {Limits.MaxVoteTotalLength} символов)");
                return;
            }

            var player = await EnsurePlayerAsync(allowDuringVote: true);
            if (player is null)
                return;

            var winner = items.RandomList();
            var statusMessage = await _service.SendAsync(
                Context.Channel,
                Audio8Embeds.Vote("⏳ Кукапим секвенции...", Color.DarkBlue));

            using var http = _httpClientFactory.CreateClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("sblnokv6");

            await _vote.RunAsync(player, statusMessage, items, winner, http);
        }

        [Command("лавастат")]
        public async Task StatsAsync()
        {
            var embed = _service.Stats.Build(await _service.BuildStatsContextAsync(_db, _spotify));
            if (embed is null)
            {
                await ReplyAsync("Статы пока нет...");
                return;
            }

            await ReplyAsync(embed: embed.ToEmbedBuilder()
                .AddField("🔁 Резерв (yt-dlp)", await _reserve.StatusAsync(), true)
                .Build());
        }

        [Command("лайки")]
        [Alias("мои", "любимые")]
        public async Task LikesAsync()
        {
            if (!Audio8SpotifyService.Configured)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("лайки", "лайки Spotify не настроены"));
                return;
            }

            (string PlaylistId, string PlaylistUrl, int Count)? playlist;
            try
            {
                playlist = await _spotify.GetUserPlaylistAsync(Context.User.Id);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Не прочитал лайки Spotify u={Context.User.Id}: {ex.Message}");
                await ReplyAsync(embed: await Audio8Embeds.Error("лайки", "не удалось прочитать плейлист из БД"));
                return;
            }

            if (playlist is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Accent("лайки",
                    "у тебя пока нет плейлиста лайков - раскрой меню ℹ️ под играющим треком и нажми ❤️"));
                return;
            }

            var name = Context.User is IGuildUser member ? member.DisplayName : Context.User.Username;
            await _service.SendWithControlsAsync(
                Context.Channel,
                await Audio8Embeds.Accent("лайки",
                    $"❤️ **[Плейлист {name}]({playlist.Value.PlaylistUrl})**\nТреков в плейлисте: **{playlist.Value.Count}**"),
                Audio8Controls.LikesCard(Context.User.Id));
        }

        [Command("музстат")]
        [Alias("мстат", "музтоп")]
        [Cooldown(5)]
        public async Task MusicStatsAsync([Remainder] string arg = null)
        {
            if (!Audio8Db.Configured)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("статистика", "база статистики Audio8 не настроена"));
                return;
            }

            var (sinceUtc, periodLabel, targetUser) = ParseStatsQuery(arg);

            try
            {
                if (targetUser is not null)
                {
                    var userStats = await _db.GetUserStatsAsync(Context.Guild.Id, targetUser.Id, sinceUtc);
                    if (userStats.TotalPlays == 0)
                    {
                        await ReplyAsync(embed: await Audio8Embeds.Accent("статистика", $"за период «{periodLabel}» прослушиваний нет"));
                        return;
                    }

                    var userLabel = targetUser is IGuildUser gu ? gu.DisplayName : targetUser.Username;
                    await ReplyAsync(embed: await Audio8Embeds.UserStats(userLabel, periodLabel, userStats));
                    return;
                }

                var guildStats = await _db.GetGuildStatsAsync(Context.Guild.Id, sinceUtc);
                if (guildStats.TotalPlays == 0)
                {
                    await ReplyAsync(embed: await Audio8Embeds.Accent("статистика", $"за период «{periodLabel}» прослушиваний нет"));
                    return;
                }

                await ReplyAsync(embed: await Audio8Embeds.GuildStats(
                    Context.Guild.Name,
                    periodLabel,
                    guildStats,
                    id => Context.Guild.GetUser(id)?.DisplayName ?? $"<@{id}>"));
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Не удалось получить музстат g={Context.Guild.Id}: {ex.Message}");
                await ReplyAsync(embed: await Audio8Embeds.Error("статистика", "не удалось прочитать статистику из БД"));
            }
        }

        private (DateTime? SinceUtc, string PeriodLabel, IUser TargetUser) ParseStatsQuery(string arg)
        {
            DateTime? sinceUtc = null;
            var periodLabel = "за всё время";
            IUser targetUser = Context.Message.MentionedUsers.FirstOrDefault();

            if (string.IsNullOrWhiteSpace(arg))
                return (sinceUtc, periodLabel, targetUser);

            foreach (var raw in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var token = raw.ToLowerInvariant();
                if (token is "1д" or "день" or "24ч" or "1d")
                {
                    sinceUtc = DateTime.UtcNow.AddDays(-1);
                    periodLabel = "за 24 часа";
                }
                else if (token is "7д" or "неделя" or "7d")
                {
                    sinceUtc = DateTime.UtcNow.AddDays(-7);
                    periodLabel = "за 7 дней";
                }
                else if (token is "30д" or "месяц" or "30d")
                {
                    sinceUtc = DateTime.UtcNow.AddDays(-30);
                    periodLabel = "за 30 дней";
                }
                else if (token is "я" or "me")
                {
                    targetUser ??= Context.User;
                }
                else if (targetUser is null && ulong.TryParse(token, out var userId))
                {
                    targetUser = Context.Guild.GetUser(userId) ?? Context.Client.GetUser(userId);
                }
            }

            return (sinceUtc, periodLabel, targetUser);
        }

        private async Task<Audio8Player> EnsurePlayerAsync(bool allowDuringVote = false)
        {
            if (!allowDuringVote && _service.IsVoteRunning(Context.Guild.Id))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("плеер", "идёт голосование, дождись конца или выгони меня командой `x л`"));
                return null;
            }

            if (Context.User is not IVoiceState { VoiceChannel: { } voiceChannel })
            {
                await ReplyAsync("надо быть в войсе 😡");
                return null;
            }

            var textChannelId = Context.Channel is ITextChannel textChannel ? textChannel.Id : 0UL;

            try
            {
                return await _service.JoinAsync(voiceChannel, textChannelId);
            }
            catch (TimeoutException ex)
            {
                await LoggingService.LogWarningAsync(
                    LogSource,
                    $"Плеер не создался за отведённое время g={Context.Guild.Id}: {ex.Message}");

                await ReplyAsync(embed: await Audio8Embeds.Error("играй", "не смог зайти в войс, попробуй ещё раз"));
                return null;
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(LogSource, $"Вход в войс сорвался g={Context.Guild.Id}", ex);
                await ReplyAsync(embed: await Audio8Embeds.Error("играй", "не смог зайти в войс, детали в логах"));
                return null;
            }
        }

        private async Task<Audio8Player> RequirePlayerAsync()
        {
            if (_service.IsVoteRunning(Context.Guild.Id))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("голос", "идёт голосование, дождись конца!"));
                return null;
            }

            if (Context.User is not IVoiceState { VoiceChannel: not null })
            {
                await ReplyAsync("надо быть в войсе 😡");
                return null;
            }

            var player = _service.GetPlayer(Context.Guild.Id);
            if (player is null)
            {
                await ReplyAsync("так я не в войсе");
                return null;
            }

            if (!Audio8Service.IsInSameVoice(Context.User, player))
            {
                await ReplyAsync("ты не в том войсе где я 😡");
                return null;
            }

            return player;
        }

        private async Task<bool> RequireConnectedAsync()
        {
            if (_service.IsConnected(Context.Guild.Id))
                return true;

            await ReplyAsync("так я не в войсе");
            return false;
        }

    }
}
