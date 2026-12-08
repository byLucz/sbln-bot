using Discord;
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

        private static readonly (string Key, string Label, string Emote)[] GuildTabs =
        [
            ("ov", "Обзор", "📊"),
            ("tr", "Треки", "🎵"),
            ("au", "Авторы", "👤"),
            ("ls", "Слушатели", "🎧")
        ];

        private static readonly (string Key, string Label, string Emote)[] UserTabs =
        [
            ("ov", "Обзор", "📊"),
            ("tr", "Треки", "🎵"),
            ("au", "Авторы", "👤")
        ];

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

            var healthColor = hasLoss ? Color.Red : hasWarn ? Color.Orange : Color.Green;
            var statusBadge = hasLoss ? "🔴 потери фреймов" : hasWarn ? "🟡 есть предупреждения" : "🟢 в норме";

            var usedMb = statistics.MemoryUsage.UsedMemory / 1024 / 1024;
            var allocMb = Math.Max(1, statistics.MemoryUsage.AllocatedMemory / 1024 / 1024);
            var ramRatio = (double)usedMb / allocMb;

            return ComponentsV2Handler.Message()
                .Container(healthColor, card =>
                {
                    card.HeaderWithButton(
                            $"## 🎛️ LavaStats\n-# {statusBadge}, обновлено {FormatAge(age)} назад",
                            "Обновить",
                            $"{Controls.LavaStatsV2}:refresh",
                            ButtonStyle.Secondary,
                            new Emoji("🔄"))
                        .Divider();

                    var coreLines = new List<string>
                    {
                        $"🎧 **Плееры:** наших `{context.Players}` / играет `{context.Playing}` / в очередях `{context.QueuedTracks}` {Audio8Embeds.TrackWord(context.QueuedTracks)}",
                        $"🖥️ **Lavalink** (аптайм `{FormatAge(statistics.Uptime)}`)",
                        $"`CPU` `{ComponentsV2Handler.Bar(statistics.ProcessorUsage.LavalinkLoad, 8)}` `{Percent(statistics.ProcessorUsage.LavalinkLoad, 1)}` (система `{Percent(statistics.ProcessorUsage.SystemLoad, 1)}`)",
                        $"`RAM` `{ComponentsV2Handler.Bar(ramRatio, 8)}` `{usedMb}` / `{allocMb}MB`"
                    };

                    if (hasFrames)
                        coreLines.Add($"📶 **Звук:** `{ComponentsV2Handler.Bar(1 - lossRate, 8)}` потери `{Percent(lossRate, 2)}` ({lost} из {totalFrames})");

                    card.Text(string.Join("\n", coreLines));
                })
                .Container(Color.Purple, card =>
                {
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

                    var snapshotText = context.SnapshotAt is null
                        ? "`ещё не сохранялся`"
                        : $"сохранён `{FormatAge(DateTimeOffset.UtcNow - context.SnapshotAt.Value)}` назад, гильдий: `{context.SnapshotGuilds}`";

                    card.Text(string.Join("\n", audioLines))
                        .Divider()
                        .Text(
                            $"💾 **Снимок:** {snapshotText}\n" +
                            $"🔁 **Резерв (yt-dlp):** {reserveStatus}")
                        .Footer($"{EmbedHandler.MusicFooter} & sbln статистикс🔭");
                })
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
                    $"## {EmbedHandler.MusicFooter}, статистика\n-# {Truncate(guildName, 50)}, {periodLabel}",
                    "Моя стата",
                    $"{Controls.MusicStatsV2}:h:me:ov:{periodKey}",
                    ButtonStyle.Secondary,
                    new Emoji("👤"));

            if (stats.TotalPlays == 0)
            {
                card.Divider().Text("*за этот период прослушиваний нет*");
            }
            else
            {
                switch (tab)
                {
                    case "tr":
                        card.Divider().Text(FormatTracksTab("🎵 Топ треков", stats.TopTracks));
                        break;

                    case "au":
                        card.Divider().Text(FormatAuthorsTab("👤 Популярные авторы", stats.TopAuthors));
                        break;

                    case "ls":
                        AppendListenersTab(card, stats.TopListeners, periodKey, userName);
                        break;

                    default:
                        AppendOverviewKpi(card, stats.TotalPlays, stats.UniqueTracks, stats.TotalDurationMs);

                        var blocks = new List<string>();
                        if (stats.TopTracks.Count > 0)
                            blocks.Add("**🎵 Топ треков**\n" + FormatCompactTracks(stats.TopTracks.Take(3)));

                        if (stats.TopListeners.Count > 0)
                        {
                            blocks.Add("**🎧 Главные слушатели**\n" + string.Join("\n",
                                stats.TopListeners.Take(3).Select((l, i) =>
                                    $"{RankBadge(i)} **{Truncate(userName(l.UserId), 28)}** - {l.Plays} ({FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, l.DurationMs)))})")));
                        }

                        if (blocks.Count > 0)
                            card.Divider().Text(string.Join("\n\n", blocks));
                        break;
                }
            }

            return card
                .Divider()
                .ActionRow(row => AddTabButtons(row, GuildTabs, "g", tab, periodKey))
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
                .HeaderWithThumbnail(
                    $"## {EmbedHandler.MusicFooter}, статистика\n**{Truncate(displayName, 50)}**, {periodLabel}",
                    avatarUrl,
                    displayName);

            if (stats.TotalPlays == 0)
            {
                card.Divider().Text("*за этот период прослушиваний нет*");
            }
            else
            {
                switch (tab)
                {
                    case "tr":
                        card.Divider().Text(FormatTracksTab("🎵 Любимые треки", stats.TopTracks));
                        break;

                    case "au":
                        card.Divider().Text(FormatAuthorsTab("👤 Кого слушает чаще", stats.TopAuthors));
                        break;

                    default:
                        AppendOverviewKpi(card, stats.TotalPlays, stats.UniqueTracks, stats.TotalDurationMs);

                        var blocks = new List<string>();
                        if (stats.TopTracks.Count > 0)
                            blocks.Add("**🎵 Любимые треки**\n" + FormatCompactTracks(stats.TopTracks.Take(3)));

                        if (stats.TopAuthors.Count > 0)
                        {
                            blocks.Add("**👤 Кого слушает чаще**\n" + string.Join("\n",
                                stats.TopAuthors.Take(3).Select((a, i) =>
                                    $"{RankBadge(i)} **{Truncate(a.Author, 45)}** ({a.Plays})")));
                        }

                        if (blocks.Count > 0)
                            card.Divider().Text(string.Join("\n\n", blocks));
                        break;
                }
            }

            return card
                .Divider()
                .ActionRow(row =>
                {
                    AddTabButtons(row, UserTabs, scope, tab, periodKey);
                    row.WithButton("Сервер", $"{Controls.MusicStatsV2}:t:g:ov:{periodKey}", ButtonStyle.Secondary, new Emoji("🏠"));
                })
                .ActionRow(row => AddPeriodButtons(row, scope, tab, periodKey))
                .Footer($"powered by {EmbedHandler.AudioEngine}")
                .Build();
        }

        private static void AppendOverviewKpi(V2CardBuilder card, int totalPlays, int uniqueTracks, long totalDurationMs)
        {
            var safeTotalMs = Math.Max(0, totalDurationMs);
            var totalTime = TimeSpan.FromMilliseconds(safeTotalMs);
            var avgTrack = TimeSpan.FromMilliseconds(safeTotalMs / Math.Max(1, totalPlays));
            var diversity = Math.Clamp((double)uniqueTracks / Math.Max(1, totalPlays), 0, 1);

            card.Divider().Text(
                $"📊 **Итого:** `{totalPlays}` {Audio8Embeds.TrackWord(totalPlays)} (уникальных `{uniqueTracks}`), время `{FormatAge(totalTime)}`, ср. трек `{FormatAge(avgTrack)}`\n" +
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

            var maxPlays = Math.Max(1, listeners[0].Plays);
            for (var i = 0; i < listeners.Count && i < 5; i++)
            {
                var l = listeners[i];
                var bar = ComponentsV2Handler.Bar((double)l.Plays / maxPlays, 8);
                var dur = FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, l.DurationMs)));
                var line = $"{RankBadge(i)} **{Truncate(userName(l.UserId), 32)}**\n`{bar}` **{l.Plays}** {Audio8Embeds.TrackWord(l.Plays)}, {dur}";

                card.HeaderWithButton(
                    line,
                    "Профиль",
                    $"{Controls.MusicStatsV2}:u:{l.UserId}:ov:{periodKey}",
                    ButtonStyle.Secondary,
                    new Emoji("👤"));
            }
        }

        private static string FormatTracksTab(string title, IReadOnlyList<Audio8RankedTrack> tracks)
        {
            if (tracks.Count == 0)
                return $"**{title}**\n*данных нет*";

            var maxPlays = Math.Max(1, tracks[0].Plays);
            var lines = tracks.Select((t, i) =>
            {
                var bar = ComponentsV2Handler.Bar((double)t.Plays / maxPlays, 6);
                return $"{RankBadge(i)} `{bar}` **{FormatTrackName(t)}** ({t.Plays})";
            });

            return $"**{title}**\n" + string.Join("\n", lines);
        }

        private static string FormatAuthorsTab(string title, IReadOnlyList<Audio8RankedAuthor> authors)
        {
            if (authors.Count == 0)
                return $"**{title}**\n*данных нет*";

            var maxPlays = Math.Max(1, authors[0].Plays);
            var lines = authors.Select((a, i) =>
            {
                var bar = ComponentsV2Handler.Bar((double)a.Plays / maxPlays, 6);
                return $"{RankBadge(i)} `{bar}` **{Truncate(a.Author, 40)}** ({a.Plays})";
            });

            return $"**{title}**\n" + string.Join("\n", lines);
        }

        private static string FormatCompactTracks(IEnumerable<Audio8RankedTrack> tracks) =>
            string.Join("\n", tracks.Select((t, i) => $"{RankBadge(i)} **{FormatTrackName(t)}** ({t.Plays})"));

        private static string FormatTrackName(Audio8RankedTrack t) =>
            string.IsNullOrWhiteSpace(t.Author)
                ? Truncate(t.Title, 50)
                : $"{Truncate(t.Title, 36)} - {Truncate(t.Author, 22)}";

        private static string RankBadge(int index) => index switch
        {
            0 => "🥇",
            1 => "🥈",
            2 => "🥉",
            _ => $"`{index + 1}.`"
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
