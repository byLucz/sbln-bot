using Discord;
using Discord.WebSocket;
using Lavalink4NET.Rest.Entities.Usage;
using sblngavnav6.Common;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Common.Utils.Time;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal static class Audio8StatsV2
    {
        private static readonly (string Key, string Label)[] Periods =
        [
            ("1d", "24ч"),
            ("7d", "7д"),
            ("30d", "30д"),
            ("all", "Всё время")
        ];

        private static readonly (string Key, string Label, string Emote)[] Tabs =
        [
            ("ov", "Обзор", "📊"),
            ("tr", "Треки", "🎵"),
            ("au", "Авторы", "👤")
        ];

        public static async Task<MessageComponent> LoadLavaStatsAsync(
            Audio8Service service,
            Audio8Reserve reserve,
            Audio8SpotifyService spotify,
            Audio8Db db)
        {
            if (!service.Stats.TryGetSnapshot(out var stats, out var age))
                return null;

            return LavaStats(
                stats,
                age,
                await service.BuildStatsContextAsync(db, spotify).ConfigureAwait(false),
                await reserve.StatusAsync().ConfigureAwait(false));
        }

        public static async Task<MessageComponent> LoadGuildStatsAsync(
            Audio8Db db,
            SocketGuild guild,
            string tab,
            string periodKey)
        {
            tab = NormalizeGuildTab(tab);
            var (sinceUtc, periodLabel) = ResolvePeriod(periodKey);
            var (parts, limit) = tab switch
            {
                "tr" => (Audio8StatsParts.Tracks, 9),
                "au" => (Audio8StatsParts.Authors, 9),
                "ls" => (Audio8StatsParts.Listeners, 5),
                _ => (Audio8StatsParts.GuildOverview, 3)
            };

            var stats = await db.GetGuildStatsAsync(guild.Id, sinceUtc, limit, parts).ConfigureAwait(false);
            return GuildStats(
                guild.Name,
                periodKey,
                periodLabel,
                tab,
                stats,
                id => guild.GetUser(id)?.DisplayName ?? $"<@{id}>");
        }

        public static async Task<MessageComponent> LoadUserStatsAsync(
            Audio8Db db,
            SocketGuild guild,
            IDiscordClient client,
            ulong userId,
            IUser knownUser,
            string tab,
            string periodKey)
        {
            tab = NormalizeUserTab(tab);
            var (sinceUtc, periodLabel) = ResolvePeriod(periodKey);
            var (parts, limit) = tab switch
            {
                "tr" => (Audio8StatsParts.Tracks, 9),
                "au" => (Audio8StatsParts.Authors, 9),
                _ => (Audio8StatsParts.UserOverview, 3)
            };

            var user = knownUser ?? guild.GetUser(userId) ?? await client.GetUserAsync(userId).ConfigureAwait(false);
            var userLabel = user is IGuildUser gu ? gu.DisplayName : user?.Username ?? $"<@{userId}>";
            var avatarUrl = user is not null ? Utils.Chat.Avatar(user) : Utils.Chat.DefaultAvatar;
            var stats = await db.GetUserStatsAsync(guild.Id, userId, sinceUtc, limit, parts).ConfigureAwait(false);

            return UserStats(userLabel, avatarUrl, userId, periodKey, periodLabel, tab, stats);
        }

        public static (DateTime? SinceUtc, string Label) ResolvePeriod(string key) => key switch
        {
            "1d" => (DateTime.UtcNow.AddDays(-1), "за 24 часа"),
            "7d" => (DateTime.UtcNow.AddDays(-7), "за 7 дней"),
            "30d" => (DateTime.UtcNow.AddDays(-30), "за 30 дней"),
            _ => (null, "за всё время")
        };

        public static MessageComponent LavaStats(
            LavalinkServerStatistics statistics,
            TimeSpan age,
            Audio8StatsContext context,
            string reserveStatus)
        {
            var lossRate = 0d;
            var lost = 0L;
            var totalFrames = 0L;
            var hasFrames = statistics.FrameStatistics is not null;

            if (statistics.FrameStatistics is { } frames)
            {
                lost = frames.NulledFrames + Math.Max(0, frames.DeficitFrames);
                totalFrames = frames.SentFrames + lost;
                lossRate = totalFrames > 0 ? (double)lost / totalFrames : 0;
            }

            var hasLoss = hasFrames && lossRate > 0.02;
            var hasWarn = context.BufferedPlays > 0
                || context.FlushBackoffSeconds > 0
                || context.SpotifyRateLimitSeconds > 0
                || statistics.ProcessorUsage.SystemLoad > 0.75;

            var statusBadge = hasLoss ? "🔴 потери фреймов" : hasWarn ? "🟡 есть предупреждения" : "🟢 в норме";

            var usedMb = statistics.MemoryUsage.UsedMemory / 1024 / 1024;
            var allocMb = Math.Max(1, statistics.MemoryUsage.AllocatedMemory / 1024 / 1024);
            var ramRatio = (double)usedMb / allocMb;

            var snapshotText = context.SnapshotAt is null
                ? "`ещё не сохранялся`"
                : $"сохранён `{FormatAge(DateTimeOffset.UtcNow - context.SnapshotAt.Value)}` назад, гильдий: `{context.SnapshotGuilds}`";

            var coreLines = new List<string>
            {
                $"🎧 **Плееры:** наших `{context.Players}` / играет `{context.Playing}` / в очередях `{context.QueuedTracks}` {Audio8Embeds.TrackWord(context.QueuedTracks)}",
                $"🖥️ **Lavalink** (аптайм `{FormatAge(statistics.Uptime)}`)",
                $"`CPU` `{ComponentsV2Handler.Bar(statistics.ProcessorUsage.LavalinkLoad, 8)}` `{Percent(statistics.ProcessorUsage.LavalinkLoad, 1)}` (система `{Percent(statistics.ProcessorUsage.SystemLoad, 1)}`)",
                $"`RAM` `{ComponentsV2Handler.Bar(ramRatio, 8)}` `{usedMb}` / `{allocMb}MB`"
            };

            if (hasFrames)
                coreLines.Add($"📶 **Звук:** `{ComponentsV2Handler.Bar(1 - lossRate, 8)}` потери `{Percent(lossRate, 2)}` ({lost} из {totalFrames})");

            coreLines.Add($"💾 **Снимок:** {snapshotText}");

            var sessionParts = new List<string> { $"за сессию: `{context.SessionPlays}` {Audio8Embeds.TrackWord(context.SessionPlays)}" };
            if (context.SessionErrors > 0)
                sessionParts.Add($"ошибок: `{context.SessionErrors}`");
            if (context.SessionReserveSaves > 0)
                sessionParts.Add($"резерв спас: `{context.SessionReserveSaves}`");

            var loadLine = context.LoadCount > 0
                ? $"поиск: `~{context.AvgLoadMs}мс` ({context.LoadCount} запр.)"
                : "поиск: `пока нет запросов`";

            var audioLines = new List<string>
            {
                "**⚡ Audio8**",
                string.Join(" / ", sessionParts),
                loadLine,
                $"Spotify: кэш `{context.SpotifyCache}`, авто `{context.SpotifyAutoMatches}` / выбор `{context.SpotifyChoicePrompts}`"
            };

            if (context.DbTotalsAvailable)
                audioLines.Add($"всего в БД: `{context.DbTotalPlays}` {Audio8Embeds.TrackWord(context.DbTotalPlays)} / `{context.DbTotalLikes}` ❤️");

            var warnings = new List<string>();
            if (context.BufferedPlays > 0 || context.FlushBackoffSeconds > 0)
            {
                var backoff = context.FlushBackoffSeconds > 0 ? $" (пауза {context.FlushBackoffSeconds}с)" : "";
                warnings.Add($"⚠️ буфер БД: `{context.BufferedPlays}`{backoff}");
            }
            if (context.SpotifyRateLimitSeconds > 0)
                warnings.Add($"429 Spotify: `{context.SpotifyRateLimitSeconds}с`");
            if (warnings.Count > 0)
                audioLines.Add(string.Join(", ", warnings));

            return ComponentsV2Handler.MusicCard()
                .HeaderWithButton(
                    $"## 🎛️ LavaStats\n-# {statusBadge}, обновлено {FormatAge(age)} назад",
                    "Обновить",
                    $"{Controls.LavaStatsV2}:refresh",
                    ButtonStyle.Secondary,
                    new Emoji("🔄"))
                .Divider()
                .Text(string.Join("\n", coreLines))
                .Divider(SeparatorSpacingSize.Large)
                .Text(string.Join("\n", audioLines))
                .Divider()
                .Text($"🔁 **Резерв (yt-dlp):** {reserveStatus}")
                .Footer($"{EmbedHandler.MusicFooter} & sbln статистикс🔭")
                .Build();
        }

        public static MessageComponent GuildStats(
            string guildName,
            string periodKey,
            string periodLabel,
            string tab,
            Audio8GuildStats stats,
            Func<ulong, string> userName)
        {
            tab = NormalizeGuildTab(tab);

            var card = ComponentsV2Handler.MusicCard()
                .HeaderWithButton(
                    $"## {EmbedHandler.MusicFooter}, статистика",
                    "Моя",
                    $"{Controls.MusicStatsV2}:h:me:ov:{periodKey}",
                    ButtonStyle.Secondary,
                    new Emoji("👤"))
                .HeaderWithButton(
                    $"**{Truncate(guildName, 50)}**\n-# {periodLabel}",
                    "Топ",
                    $"{Controls.MusicStatsV2}:h:g:ls:{periodKey}",
                    tab == "ls" ? ButtonStyle.Primary : ButtonStyle.Secondary,
                    new Emoji("🏆"),
                    disabled: tab == "ls");

            switch (tab)
            {
                case "tr":
                    card.Divider().Text(stats.TopTracks.Count == 0
                        ? "*за этот период прослушиваний нет*"
                        : FormatTracksTab("🎵 Топ треков", stats.TopTracks));
                    break;

                case "au":
                    card.Divider().Text(stats.TopAuthors.Count == 0
                        ? "*за этот период прослушиваний нет*"
                        : FormatAuthorsTab("👤 Популярные авторы", stats.TopAuthors));
                    break;

                case "ls":
                    if (stats.TopListeners.Count == 0)
                        card.Divider().Text("*за этот период прослушиваний нет*");
                    else
                        AppendListenersTab(card, stats.TopListeners, periodKey, userName);
                    break;

                default:
                    if (stats.TotalPlays == 0)
                    {
                        card.Divider().Text("*за этот период прослушиваний нет*");
                        break;
                    }

                    AppendOverviewKpi(card, stats.TotalPlays, stats.UniqueTracks, stats.TotalDurationMs);

                    var blocks = new List<string>();
                    if (stats.TopTracks.Count > 0)
                        blocks.Add("**🎵 Топ треков**\n" + FormatCompactTracks(stats.TopTracks.Take(3)));

                    if (stats.TopListeners.Count > 0)
                    {
                        blocks.Add("**🏆 Топ слушателей**\n" + string.Join("\n",
                            stats.TopListeners.Take(3).Select((l, i) =>
                                $"{RankMedal(i)} **{Truncate(userName(l.UserId), 28)}** - {l.Plays} ({FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, l.DurationMs)))})")));
                    }

                    if (blocks.Count > 0)
                        card.Divider().Text(string.Join("\n\n", blocks));
                    break;
            }

            return card
                .Divider()
                .ActionRow(row => AddTabButtons(row, Tabs, "g", tab, periodKey))
                .ActionRow(row => AddPeriodButtons(row, "g", tab, periodKey))
                .Footer($"powered by {EmbedHandler.AudioEngine}")
                .Build();
        }

        public static MessageComponent UserStats(
            string displayName,
            string avatarUrl,
            ulong userId,
            string periodKey,
            string periodLabel,
            string tab,
            Audio8UserStats stats)
        {
            tab = NormalizeUserTab(tab);
            var scope = userId.ToString();

            var card = ComponentsV2Handler.MusicCard()
                .HeaderWithButton(
                    $"## {EmbedHandler.MusicFooter}, статистика",
                    "Сервер",
                    $"{Controls.MusicStatsV2}:h:g:ov:{periodKey}",
                    ButtonStyle.Secondary,
                    new Emoji("🏠"))
                .Divider()
                .HeaderWithThumbnail(
                    $"### {Truncate(displayName, 50)}\n-# {periodLabel}",
                    avatarUrl,
                    displayName);

            switch (tab)
            {
                case "tr":
                    card.Divider().Text(stats.TopTracks.Count == 0
                        ? "*за этот период прослушиваний нет*"
                        : FormatTracksTab("🎵 Любимые треки", stats.TopTracks));
                    break;

                case "au":
                    card.Divider().Text(stats.TopAuthors.Count == 0
                        ? "*за этот период прослушиваний нет*"
                        : FormatAuthorsTab("👤 Кого слушает чаще", stats.TopAuthors));
                    break;

                default:
                    if (stats.TotalPlays == 0)
                    {
                        card.Divider().Text("*за этот период прослушиваний нет*");
                        break;
                    }

                    AppendOverviewKpi(card, stats.TotalPlays, stats.UniqueTracks, stats.TotalDurationMs);

                    var blocks = new List<string>();
                    if (stats.TopTracks.Count > 0)
                        blocks.Add("**🎵 Любимые треки**\n" + FormatCompactTracks(stats.TopTracks.Take(3)));

                    if (stats.TopAuthors.Count > 0)
                    {
                        blocks.Add("**👤 Кого слушает чаще**\n" + string.Join("\n",
                            stats.TopAuthors.Take(3).Select((a, i) =>
                                $"{RankMedal(i)} **{Truncate(a.Author, 45)}** ({a.Plays})")));
                    }

                    if (blocks.Count > 0)
                        card.Divider().Text(string.Join("\n\n", blocks));
                    break;
            }

            return card
                .Divider()
                .ActionRow(row => AddTabButtons(row, Tabs, scope, tab, periodKey))
                .ActionRow(row => AddPeriodButtons(row, scope, tab, periodKey))
                .Footer($"powered by {EmbedHandler.AudioEngine}")
                .Build();
        }

        private static void AppendOverviewKpi(V2CardBuilder card, int totalPlays, int uniqueTracks, long totalDurationMs)
        {
            var safeTotalMs = Math.Max(0, totalDurationMs);
            var totalTime = TimeSpan.FromMilliseconds(safeTotalMs);
            var avgTrack = TimeSpan.FromMilliseconds(safeTotalMs / Math.Max(1, totalPlays));
            var summary = $"📊 **Итого:** `{totalPlays}` {Audio8Embeds.TrackWord(totalPlays)} (уникальных `{uniqueTracks}`), время `{FormatAge(totalTime)}`, ср. трек `{FormatAge(avgTrack)}`";

            if (totalPlays < 2)
            {
                card.Divider().Text(summary);
                return;
            }

            var diversity = uniqueTracks <= 1
                ? 0d
                : Math.Clamp((double)(uniqueTracks - 1) / (totalPlays - 1), 0, 1);

            card.Divider().Text(
                $"{summary}\n" +
                $"🎨 **Разнообразие:** `{ComponentsV2Handler.Bar(diversity, 10)}` `{Percent(diversity, 0)}`");
        }

        private static void AppendListenersTab(
            V2CardBuilder card,
            IReadOnlyList<Audio8RankedListener> listeners,
            string periodKey,
            Func<ulong, string> userName)
        {
            card.Divider();
            if (listeners.Count == 0)
            {
                card.Text("*данных по слушателям нет*");
                return;
            }

            for (var i = 0; i < listeners.Count && i < 5; i++)
            {
                var l = listeners[i];
                var dur = FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, l.DurationMs)));
                var name = Truncate(userName(l.UserId), 32);
                var title = i < 3 ? $"**{RankMedal(i)} {name}**" : $"{i + 1}) {name}";
                var line = $"{title}\n{l.Plays} {Audio8Embeds.TrackWord(l.Plays)}, {dur}";

                card.HeaderWithButton(
                    line,
                    null,
                    $"{Controls.MusicStatsV2}:u:{l.UserId}:ov:{periodKey}",
                    ButtonStyle.Secondary,
                    new Emoji("🪪"));
            }
        }

        private static string FormatTracksTab(string title, IReadOnlyList<Audio8RankedTrack> tracks)
        {
            if (tracks.Count == 0)
                return $"**{title}**\n*данных нет*";

            var lines = tracks.Take(9).Select((t, i) =>
            {
                var name = FormatTrackName(t);
                return i < 3 ? $"**{i + 1}) {name}** ({t.Plays})" : $"{i + 1}) {name} ({t.Plays})";
            });
            return $"**{title}**\n" + string.Join("\n", lines);
        }

        private static string FormatAuthorsTab(string title, IReadOnlyList<Audio8RankedAuthor> authors)
        {
            if (authors.Count == 0)
                return $"**{title}**\n*данных нет*";

            var lines = authors.Take(9).Select((a, i) =>
            {
                var name = Truncate(a.Author, 45);
                return i < 3 ? $"**{i + 1}) {name}** ({a.Plays})" : $"{i + 1}) {name} ({a.Plays})";
            });
            return $"**{title}**\n" + string.Join("\n", lines);
        }

        private static string FormatCompactTracks(IEnumerable<Audio8RankedTrack> tracks) =>
            string.Join("\n", tracks.Select((t, i) => $"{RankMedal(i)} **{FormatTrackName(t)}** ({t.Plays})"));

        private static string FormatTrackName(Audio8RankedTrack t) =>
            TrackLabel(t.Author, t.Title, null, maxAuthor: 22, maxTitle: 36);

        private static string RankMedal(int index) => index switch
        {
            0 => "🥇",
            1 => "🥈",
            2 => "🥉",
            _ => $"{index + 1})"
        };

        private static string NormalizeGuildTab(string tab) =>
            tab is "ov" or "tr" or "au" or "ls" ? tab : "ov";

        private static string NormalizeUserTab(string tab) =>
            tab is "ov" or "tr" or "au" ? tab : "ov";

        private static void AddTabButtons(
            ActionRowBuilder row,
            IReadOnlyList<(string Key, string Label, string Emote)> tabs,
            string scope,
            string activeTab,
            string periodKey)
        {
            foreach (var (key, label, emote) in tabs)
            {
                var active = key == activeTab;
                row.WithButton(
                    label,
                    $"{Controls.MusicStatsV2}:t:{scope}:{key}:{periodKey}",
                    active ? ButtonStyle.Primary : ButtonStyle.Secondary,
                    new Emoji(emote),
                    disabled: active);
            }
        }

        private static void AddPeriodButtons(ActionRowBuilder row, string scope, string tab, string activePeriodKey)
        {
            foreach (var (key, label) in Periods)
            {
                var active = key == activePeriodKey;
                row.WithButton(
                    label,
                    $"{Controls.MusicStatsV2}:p:{scope}:{tab}:{key}",
                    active ? ButtonStyle.Primary : ButtonStyle.Secondary,
                    disabled: active);
            }
        }
    }
}
