using Discord;
using Discord.Interactions;
using sblngavnav6.Common;
using sblngavnav6.Services;
using static sblngavnav6.Common.Utils.Time;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    public sealed class Audio8PlayAutocompleteHandler : AutocompleteHandler
    {
        public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
            IInteractionContext context,
            IAutocompleteInteraction autocompleteInteraction,
            IParameterInfo parameter,
            IServiceProvider services)
        {
            var lavaSearch = services.GetService(typeof(Audio8LavaSearchService)) as Audio8LavaSearchService;
            var service = services.GetService(typeof(Audio8Service)) as Audio8Service;
            if (lavaSearch is null || service is null)
                return AutocompletionResult.FromSuccess([]);

            var raw = autocompleteInteraction.Data.Current.Value?.ToString();
            var prefix = context.Guild is not null
                ? service.GetSearchPrefix(context.Guild.Id)
                : Prefixes.YouTube;

            var choices = await lavaSearch.AutocompleteAsync(raw, prefix, context.User?.Id ?? 0UL).ConfigureAwait(false);
            return AutocompletionResult.FromSuccess(
                choices.Select(c => new AutocompleteResult(c.Name, c.Value)));
        }
    }

    [RequireContext(ContextType.Guild)]
    [Group("a8", "музыкальный плеер Audio8")]
    public sealed class Audio8SlashModule : InteractionModuleBase<SocketInteractionContext>
    {
        private readonly Audio8Service _service;
        private readonly Audio8MessageStates _states;
        private readonly Audio8LikesService _likes;
        private readonly Audio8Db _db;

        internal Audio8SlashModule(
            Audio8Service service,
            Audio8MessageStates states,
            Audio8LikesService likes,
            Audio8Db db)
        {
            _service = service;
            _states = states;
            _likes = likes;
            _db = db;
        }

        [SlashCommand("играй", "включить трек, альбом или плейлист")]
        public async Task PlayAsync(
            [Summary("запрос", "название трека, альбома, плейлиста или ссылка")]
            [Autocomplete(typeof(Audio8PlayAutocompleteHandler))]
            string query)
        {
            if (_service.IsVoteRunning(Context.Guild.Id))
            {
                await RespondAsync("идёт голосование, дождись конца", ephemeral: true);
                return;
            }

            if (Context.User is not IVoiceState { VoiceChannel: { } voiceChannel })
            {
                await RespondAsync("надо быть в войсе 😡", ephemeral: true);
                return;
            }

            var existingPlayer = _service.GetPlayer(Context.Guild.Id);
            if (existingPlayer is not null && !Audio8Service.IsInSameVoice(Context.User, existingPlayer))
            {
                await RespondAsync("ты не в том войсе где я", ephemeral: true);
                return;
            }

            var plan = Audio8Query.Normalize(query, _service.GetSearchPrefix(Context.Guild.Id));
            if (Uri.TryCreate(plan.Identifier, UriKind.Absolute, out _) && !Audio8Query.IsAllowedUrl(plan.Identifier))
            {
                await RespondAsync(embed: await Audio8Embeds.Error("играй", "такие ссылки не поддерживаются, только YouTube, SoundCloud, Spotify, Apple Music и вложения Discord"), ephemeral: true);
                return;
            }

            await DeferAsync();

            try
            {
                var player = existingPlayer ?? await _service.JoinAsync(voiceChannel, Context.Channel.Id);
                var result = await _service.LoadAsync(plan.Identifier);
                if (!result.HasMatches)
                {
                    await FollowupAsync(embed: await Audio8Embeds.Error("играй", "ничего не нашлось"), ephemeral: true);
                    return;
                }

                var outcome = await _service.EnqueueAsync(player, result, plan);
                if (outcome.Kind is Audio8PlayKind.Playlist)
                {
                    _service.RememberPlaylist(Context.Guild.Id, outcome.PlaylistName, outcome.PlaylistUrl);
                    var hoistControls = outcome.HoistKeys is { Length: > 0 }
                        ? _service.BuildControls(Audio8Controls.Hoist())
                        : null;
                    var sent = await FollowupAsync(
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
                    await FollowupAsync(embed: await Audio8Embeds.Enqueued(outcome.Track));
                else
                    await FollowupAsync(embed: await Audio8Embeds.Error("играй", "очередь переполнена"), ephemeral: true);
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(LogSource, $"/a8 играй не запустился g={Context.Guild.Id}", ex);
                await FollowupAsync(embed: await Audio8Embeds.Error("играй", "не смог поставить трек, детали в логах"), ephemeral: true);
            }
        }

        [SlashCommand("выйди", "выйти из голосового канала")]
        public async Task LeaveAsync()
        {
            if (!await RequireConnectedAsync())
                return;

            await _service.LeaveAsync(Context.Guild.Id, reportSession: true);
            await RespondAsync("вышел из войса 👋", ephemeral: true);
        }

        [SlashCommand("стоп", "остановить и очистить плейлист")]
        public async Task StopAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            await _service.StopPlaybackAsync(player);
            await RespondAsync(embed: await Audio8Embeds.Info("стоп", "стопнулся и очистил плейлист ⛔"));
        }

        [SlashCommand("фильтр", "звуковой фильтр")]
        public async Task FilterAsync(
            [Summary("пресет", "фильтр для плеера")]
            [Choice("выкл", "выкл")]
            [Choice("найткор", "найткор")]
            [Choice("слоу", "слоу")]
            [Choice("8д", "8д")]
            [Choice("караоке", "караоке")]
            [Choice("вибрато", "вибрато")]
            string preset = null)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (string.IsNullOrWhiteSpace(preset))
            {
                await RespondAsync(embed: await Audio8Embeds.FilterList(player.FilterPreset));
                return;
            }

            var applied = await _service.ApplyFilterAsync(player, preset);
            if (applied is null)
            {
                await RespondAsync(embed: await Audio8Embeds.Error("фильтр",
                    $"не знаю такой. доступно: {string.Join(", ", Audio8Filters.Presets)}"), ephemeral: true);
                return;
            }

            await RespondAsync(embed: await Audio8Embeds.Filter(applied));
        }

        [SlashCommand("басс", "басс буст, 1 выключает")]
        public async Task BassBoostAsync(
            [Summary("уровень", "ступень от 1 до 4")]
            [MinValue(Limits.MinBassBoost)]
            [MaxValue(Limits.MaxBassBoost)]
            int? level = null)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (!level.HasValue)
            {
                await RespondAsync(embed: await Audio8Embeds.Accent("басс",
                    $"🔊 Ступень **{player.BassBoostLevel}** из {Limits.MaxBassBoost} - **{Audio8Service.BassBoostName(player.BassBoostLevel)}**\n" +
                    $"сменить: `/a8 басс 1..{Limits.MaxBassBoost}`, где **1** - выключено"));
                return;
            }

            await _service.SetBassBoostAsync(player, level.Value);
            var description = level.Value == Limits.MinBassBoost
                ? "⛔ **Басс-буст выключен**"
                : $"🔊 **Басс-буст: ур. {level.Value}** ({Audio8Service.BassBoostName(level.Value)})";

            await RespondAsync(embed: await Audio8Embeds.Accent("басс", description));
        }

        [SlashCommand("мои", "твой плейлист понравившихся треков")]
        public async Task LikesAsync()
        {
            if (!Audio8LikesService.Configured)
            {
                await RespondAsync(embed: await Audio8Embeds.Error("лайки", "база лайков не настроена"), ephemeral: true);
                return;
            }

            int count;
            try
            {
                count = await _likes.GetUserLikesCountAsync(Context.User.Id);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Не прочитал лайки u={Context.User.Id}: {ex.Message}");
                await RespondAsync(embed: await Audio8Embeds.Error("лайки", "не удалось прочитать плейлист из БД"), ephemeral: true);
                return;
            }

            if (count <= 0)
            {
                await RespondAsync(embed: await Audio8Embeds.Accent("лайки",
                    "у тебя пока нет лайков - раскрой меню ℹ️ под играющим треком и нажми ❤️"), ephemeral: true);
                return;
            }

            var name = Context.User is IGuildUser member ? member.DisplayName : Context.User.Username;
            await RespondAsync(
                embed: await Audio8Embeds.Accent("лайки",
                    $"❤️ **Плейлист {name}**\nТреков в плейлисте: **{count}**"),
                components: _service.BuildControls(Audio8Controls.LikesCard(Context.User.Id)));
        }

        [SlashCommand("перейти", "перейти по таймингу или сдвигу")]
        public async Task SeekAsync(
            [Summary("тайминг", "мм:сс, чч:мм:сс, +30 или -15")]
            string timecode)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var track = player.CurrentTrack;
            if (track is null)
            {
                await RespondAsync(embed: await Audio8Embeds.Error("перейти", "так ничего не играет"), ephemeral: true);
                return;
            }

            if (!track.IsSeekable || track.Duration <= TimeSpan.Zero)
            {
                await RespondAsync(embed: await Audio8Embeds.Error("перейти", "этот трек нельзя перемотать"), ephemeral: true);
                return;
            }

            var current = player.GetEffectivePosition();
            if (!TryParseSeek(timecode, current, out var position))
            {
                await RespondAsync(embed: await Audio8Embeds.Error("перейти", "формат `мм:сс`, `чч:мм:сс` или сдвиг `+30` / `-15` / `+1:30`"), ephemeral: true);
                return;
            }

            position = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, track.Duration.Ticks));
            var icon = position < current ? "⏪" : "⏩";

            await player.SeekAsync(position);
            _ = _service.SaveSnapshotNowAsync(force: true);
            await RespondAsync(embed: await Audio8Embeds.Info("перейти", $"{icon} Перемотал на **{FormatTime(position)}**"));
        }

        [SlashCommand("перемешай", "перемешать очередь")]
        public async Task ShuffleAsync()
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            var count = await _service.ShuffleAsync(player);
            if (count == 0)
            {
                await RespondAsync(embed: await Audio8Embeds.Error("шафл", "в очереди нечего мешать (нужно ≥2 трека)"), ephemeral: true);
                return;
            }

            await RespondAsync(embed: await Audio8Embeds.Accent("шафл", $"🔀 **Очередь перемешана** ({count} треков)"));
        }

        [SlashCommand("громкость", "громкость плеера от 1 до 500")]
        public async Task VolumeAsync(
            [Summary("уровень", "значение от 1 до 500")]
            [MinValue(Limits.MinVolume)]
            [MaxValue(Limits.MaxVolume)]
            int? level = null)
        {
            var player = await RequirePlayerAsync();
            if (player is null)
                return;

            if (!level.HasValue)
            {
                await RespondAsync(embed: await Audio8Embeds.Accent("громкость",
                    $"**Сейчас - {(int)Math.Round(player.Volume * 100)} 📶**\n" +
                    $"сменить: `/a8 громкость {Limits.MinVolume}-{Limits.MaxVolume}`"));
                return;
            }

            await player.SetVolumeAsync(level.Value / 100f);
            player.TouchState();
            await RespondAsync(embed: await Audio8Embeds.Accent("громкость", $"**Громкость - {level.Value} 📶**"));
        }

        [SlashCommand("недавние", "последние плейлисты сервера")]
        public async Task RecentPlaylistsAsync()
        {
            var recent = _service.GetRecentPlaylists(Context.Guild.Id);
            if (recent.Count == 0)
            {
                await RespondAsync(embed: await Audio8Embeds.Error("недавние плейлисты", "плейлистов ещё не было"), ephemeral: true);
                return;
            }

            await RespondAsync(
                embed: await Audio8Embeds.RecentPlaylists(recent),
                components: _service.BuildControls(Audio8Controls.RecentPlaylists(recent.Count)));

            var message = await GetOriginalResponseAsync();
            if (message is not null)
                _states.AddRecent(message.Id, Context.Guild.Id, recent);
        }

        [SlashCommand("кфг", "панель настроек плеера")]
        public async Task ConfigAsync()
        {
            var guildId = Context.Guild.Id;
            var prefix = _service.GetSearchPrefix(guildId);
            var labels = _service.GetButtonLabels(guildId);
            var voiceStatus = _service.GetVoiceStatus(guildId);

            await RespondAsync(
                embed: Audio8Embeds.Config(prefix, labels, voiceStatus),
                components: _service.BuildControls(Audio8Controls.Config(prefix, labels, voiceStatus)),
                ephemeral: true);
        }

        [SlashCommand("стата", "статистика прослушиваний сервера или юзера")]
        public async Task StatsAsync(
            [Summary("период", "период статистики")]
            [Choice("Всё время", "all")]
            [Choice("24 часа", "1d")]
            [Choice("7 дней", "7d")]
            [Choice("30 дней", "30d")]
            string period = "all",
            [Summary("юзер", "конкретный пользователь")]
            IUser user = null)
        {
            if (!Audio8Db.Configured)
            {
                await RespondAsync(embed: await Audio8Embeds.Error("статистика", "база статистики Audio8 не настроена"), ephemeral: true);
                return;
            }

            await DeferAsync();

            try
            {
                var card = user is not null
                    ? await Audio8StatsV2.LoadUserStatsAsync(_db, Context.Guild, Context.Client, user.Id, user, "ov", period)
                    : await Audio8StatsV2.LoadGuildStatsAsync(_db, Context.Guild, "ov", period);

                await FollowupAsync(components: card, allowedMentions: AllowedMentions.None, flags: ComponentsV2Handler.Flag);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Не удалось получить /a8 стата g={Context.Guild.Id}: {ex.Message}");
                await FollowupAsync(embed: await Audio8Embeds.Error("статистика", "не удалось прочитать статистику из БД"), ephemeral: true);
            }
        }

        private async Task<Audio8Player> RequirePlayerAsync()
        {
            if (_service.IsVoteRunning(Context.Guild.Id))
            {
                await RespondAsync(embed: await Audio8Embeds.Error("голос", "идёт голосование, дождись конца!"), ephemeral: true);
                return null;
            }

            if (Context.User is not IVoiceState { VoiceChannel: not null })
            {
                await RespondAsync("надо быть в войсе 😡", ephemeral: true);
                return null;
            }

            var player = _service.GetPlayer(Context.Guild.Id);
            if (player is null)
            {
                await RespondAsync("так я не в войсе", ephemeral: true);
                return null;
            }

            if (!Audio8Service.IsInSameVoice(Context.User, player))
            {
                await RespondAsync("ты не в том войсе где я 😡", ephemeral: true);
                return null;
            }

            return player;
        }

        private async Task<bool> RequireConnectedAsync()
        {
            if (_service.IsConnected(Context.Guild.Id))
                return true;

            await RespondAsync("так я не в войсе", ephemeral: true);
            return false;
        }
    }
}
