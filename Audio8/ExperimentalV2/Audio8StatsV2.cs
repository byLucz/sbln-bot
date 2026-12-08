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
            var card = ComponentsV2Handler.MusicCard()
                .HeaderWithButton(
                    $"## 🎛️ LavaStats\n-# данные Lavalink обновлены {FormatAge(age)} назад",
                    "Обновить",
                    $"{Controls.LavaStatsV2}:refresh",
                    ButtonStyle.Secondary,
                    new Emoji("🔄"))
                .Divider();

            var coreLines = new List<string>
            {
                $"🎧 **Плееры:** наших `{context.Players}` / играет `{context.Playing}` / в очередях `{context.QueuedTracks}` {Audio8Embeds.TrackWord(context.QueuedTracks)}",
                $"🖥️ **Lavalink:** аптайм `{FormatAge(statistics.Uptime)}`, CPU `{Percent(statistics.ProcessorUsage.LavalinkLoad, 1)}` из `{Percent(statistics.ProcessorUsage.SystemLoad, 1)}`, RAM `{statistics.MemoryUsage.UsedMemory / 1024 / 1024}` / `{statistics.MemoryUsage.AllocatedMemory / 1024 / 1024}`MB"
            };

            if (statistics.FrameStatistics is { } frames)
            {
                var lost = frames.NulledFrames + Math.Max(0, frames.DeficitFrames);
                var total = frames.SentFrames + lost;
                var lossRate = total > 0 ? (double)lost / total : 0;
                var health = lossRate > 0.02 ? "⚠️ заикания вероятны" : "✅ в норме";
                coreLines.Add($"📶 **Звук:** потери `{Percent(lossRate, 2)}` ({lost} из {total}), {health}");
            }

            card.Text(string.Join("\n", coreLines)).Divider();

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

            card.Text(string.Join("\n", audioLines)).Divider();

            var snapshotText = context.SnapshotAt is null
                ? "`ещё не сохранялся`"
                : $"сохранён `{FormatAge(DateTimeOffset.UtcNow - context.SnapshotAt.Value)}` назад, гильдий: `{context.SnapshotGuilds}`";

            card.Text(
                    $"💾 **Снимок:** {snapshotText}\n" +
                    $"🔁 **Резерв (yt-dlp):** {reserveStatus}")
                .Footer($"{EmbedHandler.MusicFooter} & sbln статистикс🔭");

            return card.Build();
        }

        public static MessageComponent GuildStats(
            string guildName,
            string guildIconUrl,
            string periodKey,
            string periodLabel,
            Audio8GuildStats stats,
            Func<ulong, string> userName)
        {
            var header =
                $"## 🎧 Статистика, {Truncate(guildName, 60)}\n" +
                $"Период: **{periodLabel}**\n" +
                $"📊 Треков: **{stats.TotalPlays}** (уникальных: **{stats.UniqueTracks}**) / Время: **{FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, stats.TotalDurationMs)))}**";

            var card = ComponentsV2Handler.MusicCard()
                .HeaderWithThumbnail(header, guildIconUrl, guildName);

            if (stats.TotalPlays == 0)
            {
                card.Divider().Text("*за этот период прослушиваний нет*");
            }
            else
            {
                if (stats.TopTracks.Count > 0)
                {
                    card.Divider().Text("**🎵 Топ треков**\n" + FormatTopTracks(stats.TopTracks));
                }

                var subBlocks = new List<string>();
                if (stats.TopAuthors.Count > 0)
                {
                    subBlocks.Add("**👤 Популярные авторы**\n" + string.Join("\n",
                        stats.TopAuthors.Select((a, i) => $"{i + 1}. **{Truncate(a.Author, 45)}** ({a.Plays})")));
                }

                if (stats.TopListeners.Count > 0)
                {
                    subBlocks.Add("**🎧 Главные слушатели**\n" + string.Join("\n",
                        stats.TopListeners.Select((l, i) =>
                            $"{i + 1}. **{Truncate(userName(l.UserId), 28)}** - {l.Plays} ({FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, l.DurationMs)))})")));
                }

                if (subBlocks.Count > 0)
                    card.Divider().Text(string.Join("\n\n", subBlocks));
            }

            return card
                .Divider()
                .ActionRow(row => AddPeriodButtons(row, "g", periodKey))
                .Footer($"powered by {EmbedHandler.AudioEngine}")
                .Build();
        }

        public static MessageComponent UserStats(
            string displayName,
            string avatarUrl,
            ulong userId,
            string periodKey,
            string periodLabel,
            Audio8UserStats stats)
        {
            var header =
                $"## 🎧 Статистика, {Truncate(displayName, 60)}\n" +
                $"Период: **{periodLabel}**\n" +
                $"📊 Треков: **{stats.TotalPlays}** (уникальных: **{stats.UniqueTracks}**) / Время: **{FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, stats.TotalDurationMs)))}**";

            var card = ComponentsV2Handler.MusicCard()
                .HeaderWithThumbnail(header, avatarUrl, displayName);

            if (stats.TotalPlays == 0)
            {
                card.Divider().Text("*за этот период прослушиваний нет*");
            }
            else
            {
                if (stats.TopTracks.Count > 0)
                    card.Divider().Text("**🎵 Любимые треки**\n" + FormatTopTracks(stats.TopTracks));

                if (stats.TopAuthors.Count > 0)
                {
                    card.Divider().Text("**👤 Кого слушает чаще**\n" + string.Join("\n",
                        stats.TopAuthors.Select((a, i) => $"{i + 1}. **{Truncate(a.Author, 45)}** ({a.Plays})")));
                }
            }

            return card
                .Divider()
                .ActionRow(row => AddPeriodButtons(row, userId.ToString(), periodKey))
                .Footer($"powered by {EmbedHandler.AudioEngine}")
                .Build();
        }

        private static string FormatTopTracks(IEnumerable<Audio8RankedTrack> tracks) =>
            string.Join("\n", tracks.Select((t, i) =>
            {
                var label = string.IsNullOrWhiteSpace(t.Author)
                    ? Truncate(t.Title, 55)
                    : $"{Truncate(t.Title, 40)} - {Truncate(t.Author, 25)}";
                return $"{i + 1}. **{label}** ({t.Plays})";
            }));

        private static void AddPeriodButtons(ActionRowBuilder row, string scope, string activePeriodKey)
        {
            foreach (var (key, label) in Periods)
            {
                var active = key == activePeriodKey;
                row.WithButton(
                    label,
                    $"{Controls.MusicStatsV2}:{scope}:{key}",
                    active ? ButtonStyle.Primary : ButtonStyle.Secondary,
                    disabled: active);
            }
        }
    }
}
