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
using static sblngavnav6.Common.CommonUtils.Text;
using static sblngavnav6.Common.CommonUtils.Time;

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
                reserveTried = true;
                var notice = await ReplyAsync(embed: await Audio8Embeds.Accent("резерв", $"🔁 {sourceName} не отдал трек, ищу через резервный источник, это может занять до минуты"));
                using var typing = Context.Channel.EnterTypingState();

                var reserveQuery = !string.IsNullOrEmpty(query.FallbackIdentifier)
                    ? query.FallbackIdentifier
                    : isUrl || sourceName == "SoundCloud" ? query.Identifier : Audio8Query.StripPrefix(query.Identifier);

                var (reserved, reserveError) = await _reserve.ResolveAsync(reserveQuery);
                if (reserved is not null)
                {
                    await _service.ModifyAsync(notice, await Audio8Embeds.Accent("резерв", "🔁 нашёл через резервный источник, ставлю"));
                    result = TrackLoadResult.CreateTrack(reserved);
                    query = query with { PlaylistIndex = 0, SelectedTrackId = null };
                }
                else
                {
                    await _service.ModifyAsync(notice, await Audio8Embeds.Error("резерв", $"резерв тоже не нашёл трек: {reserveError}"));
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
                    await ReplyAsync(embed: await Audio8Embeds.PlaylistEnqueued(outcome));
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

            var plan = Audio8Query.Normalize(searchQuery, Audio8Query.YouTubePrefix);
            var (sourceName, isUrl) = Audio8Query.Detect(plan.Identifier);

            if (plan.Identifier.StartsWith("ftts://", StringComparison.OrdinalIgnoreCase)
                || !Audio8Query.IsAllowedUrl(plan.Identifier)
                || (isUrl && sourceName is not ("YouTube" or "SoundCloud")))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("резерв", "такие ссылки не поддерживаются, только YouTube и SoundCloud"));
                return;
            }

            var player = await EnsurePlayerAsync();
            if (player is null)
                return;

            var notice = await ReplyAsync(embed: await Audio8Embeds.Accent("резерв", "🔁 ищу через резервный источник, это может занять до минуты"));
            using var typing = Context.Channel.EnterTypingState();

            var reserveQuery = !string.IsNullOrEmpty(plan.FallbackIdentifier)
                ? plan.FallbackIdentifier
                : isUrl || sourceName == "SoundCloud" ? plan.Identifier : Audio8Query.StripPrefix(plan.Identifier);

            var (track, error) = await _reserve.ResolveAsync(reserveQuery);
            if (track is null)
            {
                await _service.ModifyAsync(notice, await Audio8Embeds.Error("резерв", $"резерв тоже не нашёл трек: {error}"));
                return;
            }

            await _service.ModifyAsync(notice, await Audio8Embeds.Accent("резерв", "🔁 нашёл через резервный источник, ставлю"));
            LastMissed.TryRemove(Context.Guild.Id, out _);

            var outcome = await _service.EnqueueAsync(player, TrackLoadResult.CreateTrack(track), new Audio8QueryPlan(searchQuery, 0, null, null));

            if (outcome.Kind is Audio8PlayKind.Enqueued)
                await _service.SendEnqueuedAsync(Context.Channel, Context.Guild.Id, Context.User.Id, outcome.Track);
        }

        [Command("озвучь")]
        [Alias("ттс")]
        public async Task SpeakAsync([Remainder] string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                await ReplyAsync("напиши текст для озвучки");
                return;
            }

            await PlayAsync($"ftts://{text.Trim()}");
        }

        [Command("выйди")]
        [Alias("л")]
        public async Task LeaveAsync()
        {
            if (!await RequireConnectedAsync())
                return;

            await _service.LeaveAsync(Context.Guild.Id);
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

            var skip = await _service.SkipAsync(player, index);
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

            await _service.SendWithControlsAsync(
                Context.Channel,
                await Audio8Embeds.RecentPlaylists(recent),
                Audio8Controls.RecentPlaylists(recent.Count),
                scope: Audio8Scopes.Recent(Context.Guild.Id));
        }

        [Command("плейлист")]
        [Alias("лист")]
        public async Task QueueAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            await _service.SendQueueAsync(player, (ITextChannel)Context.Channel);
        }

        [Command("перемешай")]
        [Alias("шафл", "перемешка")]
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
        public async Task PauseAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (player.CurrentTrack is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("пауза", "так ничего не играет"));
                return;
            }

            if (player.IsPaused || player.State is PlayerState.Paused)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("пауза", "але, я уже на паузе"));
                return;
            }

            await player.PauseAsync();
            _ = _service.SaveSnapshotNowAsync();
            await ReplyAsync(embed: await Audio8Embeds.Info("пауза",
                $"Поставил на паузу: {TrackLabel(player.CurrentTrack.Author, player.CurrentTrack.Title, player.CurrentTrack.Uri?.ToString())} ⏸️"));
        }

        [Command("продолжи")]
        [Alias("прод")]
        public async Task ResumeAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (player.CurrentTrack is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("продолжи", "так ничего не играет"));
                return;
            }

            if (!player.IsPaused && player.State is not PlayerState.Paused)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("продолжи", "я не на паузе!!"));
                return;
            }

            await player.ResumeAsync();
            _ = _service.SaveSnapshotNowAsync();
            await ReplyAsync(embed: await Audio8Embeds.Info("продолжи",
                $"Продолжаю: {TrackLabel(player.CurrentTrack.Author, player.CurrentTrack.Title, player.CurrentTrack.Uri?.ToString())} ▶️"));
        }

        [Command("плеер")]
        [Alias("сейчас")]
        public async Task PlayerPanelAsync()
        {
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
                    $"сменить: `x гр {Audio8Constants.MinVolume}-{Audio8Constants.MaxVolume}`"));
                return;
            }

            var volume = level.Value;

            if (volume < Audio8Constants.MinVolume || volume > Audio8Constants.MaxVolume)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("громкость",
                    $"только значения {Audio8Constants.MinVolume}-{Audio8Constants.MaxVolume}"));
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
                    $"🔊 Ступень **{player.BassBoostLevel}** из {Audio8Constants.MaxBassBoost} - **{Audio8Service.BassBoostName(player.BassBoostLevel)}**\n" +
                    $"сменить: `x бс 1..{Audio8Constants.MaxBassBoost}`, где **1** - выключено"));
                return;
            }

            if (level.Value < Audio8Constants.MinBassBoost || level.Value > Audio8Constants.MaxBassBoost)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("басс",
                    $"только ступени {Audio8Constants.MinBassBoost}-{Audio8Constants.MaxBassBoost}, где **1** - выключено"));
                return;
            }

            await _service.SetBassBoostAsync(player, level.Value);

            var description = level.Value == Audio8Constants.MinBassBoost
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

            var enabled = player.ToggleRepeat();

            await ReplyAsync(embed: await Audio8Embeds.Accent("луп", enabled ? "🔁 **Луп вкл**" : "⛔ **Луп выкл**"));
        }

        [Command("перейти")]
        [Alias("пр")]
        public async Task SeekAsync([Remainder] string timecode)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (player.CurrentTrack is null)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("перейти", "так ничего не играет"));
                return;
            }

            var current = player.Position?.Position ?? TimeSpan.Zero;
            if (!TryParseSeek(timecode, current, out var position))
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("перейти", "формат `мм:сс`, `чч:мм:сс` или сдвиг `+30` / `-15` / `+1:30`"));
                return;
            }

            position = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, player.CurrentTrack.Duration.Ticks));
            var icon = position < current ? "⏪" : "⏩";

            await player.SeekAsync(position);
            await ReplyAsync(embed: await Audio8Embeds.Info("перейти", $"{icon} Перемотал на **{position:hh\\:mm\\:ss}**"));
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

            if (items.Count > Audio8Constants.MaxVoteItems)
            {
                await ReplyAsync($"слишком много вариантов ({items.Count}), беру первые {Audio8Constants.MaxVoteItems}");
                items = items.Take(Audio8Constants.MaxVoteItems).ToList();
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
            var embed = _service.Stats.Build(_service.BuildStatsContext());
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

            var playlist = await _spotify.GetUserPlaylistAsync(Context.User.Id);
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
                Audio8Controls.LikesCard(playlist.Value.PlaylistUrl, Context.User.Id));
        }

        [Command("музстат")]
        [Alias("мстат", "музтоп")]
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
                await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Не удалось получить музстат g={Context.Guild.Id}: {ex.Message}");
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
                await ReplyAsync(embed: await Audio8Embeds.Error("музыка", "идёт голосование, дождись конца или выгони меня командой `x л`"));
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
                    Audio8Constants.LogSource,
                    $"Плеер не создался за отведённое время g={Context.Guild.Id}: {ex.Message}");

                await ReplyAsync(embed: await Audio8Embeds.Error("играй", "не смог зайти в войс, попробуй ещё раз"));
                return null;
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(Audio8Constants.LogSource, $"Вход в войс сорвался g={Context.Guild.Id}", ex);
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
