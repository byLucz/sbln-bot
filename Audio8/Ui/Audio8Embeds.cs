using Discord;
using Lavalink4NET.Players;
using Lavalink4NET.Rest.Entities.Usage;
using Lavalink4NET.Tracks;
using sblngavnav6.Common;
using System.Text;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Common.Utils.Time;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal static class Audio8Embeds
    {
        public static List<Embed> Queue(LavalinkTrack currentTrack, TimeSpan current, IReadOnlyList<LavalinkTrack> upcoming, bool autoplayEnabled = false)
        {
            var total = currentTrack?.Duration ?? TimeSpan.Zero;
            var remaining = total > current ? total - current : TimeSpan.Zero;
            var totalMs = 0d;
            foreach (var track in upcoming)
            {
                if (track.Duration > TimeSpan.Zero && track.Duration < Timeouts.SuspiciousDuration)
                    totalMs += track.Duration.TotalMilliseconds;
            }
            var queueDuration = TimeSpan.FromMilliseconds(Math.Min(totalMs, TimeSpan.MaxValue.TotalMilliseconds - 1000));

            var header = new StringBuilder();
            header.AppendLine($"👺 **Трек:** {TrackLink(Truncate(currentTrack?.Title, 120), currentTrack?.Uri?.ToString())}");
            header.AppendLine($"👤 **Автор:** {Truncate(currentTrack?.Author ?? "", 60)}");
            header.AppendLine($"📦 **В очереди:** {upcoming.Count}");
            header.AppendLine($"🕓 **Длина очереди:** {FormatTime(queueDuration)}");
            header.AppendLine($"⏳ **До конца трека осталось:** {FormatTime(remaining)}");
            header.AppendLine($"🕰️ **{ProgressBar(current, total)}**");
            header.AppendLine();

            if (upcoming.Count == 0)
                return [Audio8Embeds.QueuePage(header + (autoplayEnabled
                    ? "*больше в очереди ничего нет*\n*но дальше играет радио* 📻🔊"
                    : "*больше в очереди ничего нет*"))];

            var lines = new List<string> { "📜 **Дальше будет:**" };
            for (var i = 0; i < upcoming.Count; i++)
            {
                var track = upcoming[i];
                lines.Add($"{i + 1}. {TrackLabel(track.Author, track.Title ?? "track", track.Uri?.ToString(), maxAuthor: 30, maxTitle: 60)} / {FormatTime(track.Duration)}");
            }

            var pages = new List<Embed>();
            const int maxPageChars = 3850;
            var budget = Math.Max(400, maxPageChars - header.Length);
            var chunk = new List<string>(Limits.QueuePageSize);
            var chunkChars = 0;

            foreach (var line in lines)
            {
                var addedChars = line.Length + (chunk.Count > 0 ? 1 : 0);
                if (chunk.Count > 0 && (chunk.Count >= Limits.QueuePageSize || chunkChars + addedChars > budget))
                {
                    pages.Add(Audio8Embeds.QueuePage(header + string.Join("\n", chunk)));
                    chunk.Clear();
                    chunkChars = 0;
                    addedChars = line.Length;
                }

                chunk.Add(line);
                chunkChars += addedChars;
            }

            if (chunk.Count > 0)
                pages.Add(Audio8Embeds.QueuePage(header + string.Join("\n", chunk)));

            return pages;
        }

        private static string Length(LavalinkTrack track) =>
            track.Duration <= TimeSpan.Zero ? "неизвестна"
            : track.Duration >= Timeouts.SuspiciousDuration ? $"{FormatTime(track.Duration)} (источник врёт)"
            : FormatTime(track.Duration);

        private static string ProgressBar(TimeSpan current, TimeSpan total)
        {
            if (total.TotalSeconds <= 0)
                return "йоу?";

            var progress = Math.Clamp(current.TotalSeconds / total.TotalSeconds, 0, 1);
            var position = Math.Min((int)(progress * Limits.ProgressBarSize), Limits.ProgressBarSize - 1);

            var bar = new StringBuilder("[");
            for (var i = 0; i < Limits.ProgressBarSize; i++)
                bar.Append(i == position ? "🔴" : "▬");
            bar.Append(']');

            return bar.ToString();
        }

        public static string SourceLabel(LavalinkTrack track)
        {
            if (Audio8Reserve.IsReserveTrack(track))
                return "yt-dlp";

            if (IsDiscordMedia(track))
                return "Discord";

            var source = track?.SourceName?.Trim().ToLowerInvariant();

            return source switch
            {
                "youtube" => "YouTube",
                "soundcloud" => "SoundCloud",
                "spotify" => "Spotify",
                "flowery" or "flowery-tts" => "TTS",
                null or "" => "источник неизвестен",
                _ => track.SourceName
            };
        }

        private static bool IsDiscordMedia(LavalinkTrack track)
        {
            if (track is null)
                return false;

            var host = track.Uri?.Host;
            if (string.IsNullOrWhiteSpace(host) && Uri.TryCreate(track.Identifier, UriKind.Absolute, out var uri))
                host = uri.Host;

            return string.Equals(host, "cdn.discordapp.com", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "media.discordapp.net", StringComparison.OrdinalIgnoreCase);
        }

        public static Task<Embed> Info(string sub, string description) =>
            EmbedHandler.Music(sub, description, Color.Blue);

        public static Task<Embed> Accent(string sub, string description) =>
            EmbedHandler.Music(sub, description, Color.DarkMagenta);

        public static Task<Embed> Error(string sub, string error) =>
            EmbedHandler.MusicError(sub, error);

        public static Task<Embed> NowPlaying(
            LavalinkTrack track,
            Audio8Player player,
            (int Tracks, TimeSpan Listened)? sessionEnded = null)
        {
            var extra = new List<string>();

            if (player.PlayCount > 1)
                extra.Add(player.RepeatEnabled
                    ? $"🔁 **Повторов:** {player.PlayCount}"
                    : $"🔁 **Повторов:** {player.PlayCount} (луп выкл)");

            if (player.BassBoostLevel > Limits.MinBassBoost)
                extra.Add($"🔊 **Басс:** ур. {player.BassBoostLevel}");

            if (player.FilterPreset != Filters.None)
                extra.Add($"🎛️ **Фильтр:** {player.FilterPreset}");

            if (player.AutoplayEnabled)
                extra.Add("📻 **Радио:** вкл");

            if (sessionEnded is null && (player.IsPaused || player.State is PlayerState.Paused))
                extra.Add("⏸️ **На паузе**");

            if (player.IsRestored(track))
                extra.Add("♻️ **Восстановлен после перезапуска**");

            if (sessionEnded is { Tracks: > 0 } ended)
                extra.Add($"🏁 **Сессия завершена:** наслушали на **{FormatAge(ended.Listened)}** / **{ended.Tracks}** {TrackWord(ended.Tracks)}");

            var description =
                $"**👺 Трек:** {TrackLink(track.Title, track.Uri?.ToString())}\n" +
                $"**👤 Автор:** {track.Author}\n" +
                $"**⏳ Длительность:** {Length(track)}";

            if (extra.Count > 0)
                description += "\n" + string.Join("\n", extra);

            return EmbedHandler.MusicCustom(null, description, $"💿 {SourceLabel(track)}", Color.Purple);
        }

        public static Task<Embed> Skipped(Audio8Skip skip) =>
            EmbedHandler.Music(
                "скип",
                $"👀 Пропустили: {TrackLabel(skip.Replaced?.Author, skip.Replaced?.Title, skip.Replaced?.Uri?.ToString())}\n" +
                $"🦻 Поставили: {TrackLabel(skip.Upcoming?.Author, skip.Upcoming?.Title, skip.Upcoming?.Uri?.ToString())}",
                Color.Green);

        public static Task<Embed> Previous(LavalinkTrack track) =>
            EmbedHandler.Music("назад", $"⏮️ Вернул: {TrackLabel(track?.Author, track?.Title, track?.Uri?.ToString())}", Color.Blue);

        public static Task<Embed> FilterList(string current)
        {
            var lines = Audio8Filters.Presets.Select(preset =>
            {
                var mark = preset == current ? "▸" : "  ";
                return $"{mark} **{preset}** - {Audio8Filters.Describe(preset)}";
            });

            return EmbedHandler.Music("фильтр", string.Join("\n", lines), Color.DarkMagenta);
        }

        public static Task<Embed> Filter(string preset) =>
            EmbedHandler.Music(
                "фильтр",
                preset == Filters.None
                    ? "⛔ **Фильтры выключены**"
                    : $"🎛️ **Применён:** {preset}",
                Color.DarkMagenta);

        public static Task<Embed> TrackFailed(LavalinkTrack track, string reason) =>
            EmbedHandler.MusicError(
                "трек",
                $"не смог доиграть {TrackLabel(track?.Author, track?.Title, track?.Uri?.ToString())}\n{DescribeFailure(reason)}");

        public static string DescribeFailure(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "причина неизвестна";

            if (Mentions(raw, "confirm your age", "age-restricted", "inappropriate for some users"))
                return "🔞 видео с возрастным ограничением, YouTube отдаёт его только по авторизации";

            if (Mentions(raw, "requires login", "sign in to"))
                return "🔒 видео доступно только по авторизации";

            if (Mentions(raw, "private video"))
                return "🔒 видео приватное";

            if (Mentions(raw, "not available in your country", "geo", "blocked in"))
                return "🌍 видео заблокировано в регионе сервера";

            if (Mentions(raw, "copyright", "removed by the uploader", "terms of service"))
                return "🚫 видео удалено или закрыто правообладателем";

            if (Mentions(raw, "video is unavailable", "unavailable"))
                return "🚫 видео недоступно";

            if (Mentions(raw, "no playable", "could not find playable", "format"))
                return "🎚️ нет подходящей аудиодорожки";

            if (Mentions(raw, "timeout", "timed out"))
                return "⏳ источник не ответил вовремя";

            if (Mentions(raw, "soundcloud stream: 404", "soundcloud stream: 403"))
                return "🚫 SoundCloud не отдал поток: трек Go+ или закрыт в регионе";

            if (Mentions(raw, "something broke", "internal error", "unexpected error"))
                return "🧨 Lavalink сломался на этом треке, причина в его логах";

            if (Mentions(raw, "403", "forbidden"))
                return "⛔ источник закрыл доступ к потоку, похоже протухла расшифровка";

            return Truncate(FirstMeaningfulLine(raw, "причина неизвестна"), 200);
        }

        private static bool Mentions(string text, params string[] markers) =>
            markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

        public static Task<Embed> Enqueued(LavalinkTrack track) =>
            EmbedHandler.Music(
                null,
                $"{TrackLabel(track.Author, track.Title, track.Uri?.ToString())} **добавлен в очередь** 🤙",
                Color.Orange);

        public static Task<Embed> RecentPlaylists(IReadOnlyList<Audio8RecentPlaylist> recent)
        {
            var lines = recent.Select((item, index) =>
                $"{Emojis.Numbers[index]} {TrackLink(item.Name, item.Url)}");

            return EmbedHandler.Music("недавние плейлисты", string.Join("\n", lines), Color.DarkOrange);
        }

        public static Task<Embed> PlaylistEnqueued(Audio8PlayResult result)
        {
            var lines = new List<string>
            {
                $"{TrackLink(result.PlaylistName, result.PlaylistUrl)} **добавлено в очередь - {result.Added}** 🤙"
            };

            if (result.Skipped > 0)
                lines.Add($"✂️ Не влезло: **{result.Skipped}** (лимит {Limits.MaxPlaylistTracks})");

            return EmbedHandler.Music("плейлист", string.Join("\n", lines), Color.DarkOrange);
        }

        public static Task<Embed> Hoisted(LavalinkTrack track) =>
            EmbedHandler.Music(
                "играй+",
                $"💎 Трек {TrackLabel(track.Author, track.Title, track.Uri?.ToString())} добавлен в начало листа",
                Color.Green);

        public static Task<Embed> HoistedPlaylist(string playlistName, string playlistUrl, int count) =>
            EmbedHandler.Music(
                "играй+",
                $"💎 {TrackLink(string.IsNullOrWhiteSpace(playlistName) ? "плейлист" : playlistName, playlistUrl)} **перемещено в начало листа - {count}**",
                Color.Green);

        public static Task<Embed> QueuePicked(Audio8QueuePick pick)
        {
            var lines = new List<string>();
            if (pick.Tracks.Count <= 1)
            {
                var track = pick.Track;
                lines.Add(pick.PlayingNow
                    ? $"▶️ Играет сейчас: {TrackLabel(track?.Author, track?.Title, track?.Uri?.ToString())}"
                    : $"💎 В начале листа: {TrackLabel(track?.Author, track?.Title, track?.Uri?.ToString())}");
            }
            else
            {
                lines.Add(pick.PlayingNow
                    ? $"▶️ Играет сейчас, следом ещё **{pick.Tracks.Count - 1}** {TrackWord(pick.Tracks.Count - 1)}:"
                    : $"💎 В начало листа - **{pick.Tracks.Count}** {TrackWord(pick.Tracks.Count)}:");

                const int previewLimit = 10;
                foreach (var (track, i) in pick.Tracks.Take(previewLimit).Select((t, idx) => (t, idx)))
                    lines.Add($"`{i + 1}.` {TrackLabel(track?.Author, track?.Title, track?.Uri?.ToString())}");

                if (pick.Tracks.Count > previewLimit)
                    lines.Add($"… и ещё **{pick.Tracks.Count - previewLimit}**");
            }

            if (pick.Dropped > 0)
                lines.Add($"🗑️ Убрано треков до выбора: **{pick.Dropped}**");

            return EmbedHandler.Music("лист", string.Join("\n", lines), Color.Green);
        }

        public static Task<Embed> SpotifyLikePicks(LavalinkTrack sourceTrack, IReadOnlyList<SpotifyTrackInfo> candidates)
        {
            var lines = candidates.Select((candidate, index) =>
            {
                var duration = candidate.DurationMs > 0
                    ? $" - {FormatTime(TimeSpan.FromMilliseconds(candidate.DurationMs))}"
                    : "";
                var author = string.IsNullOrWhiteSpace(candidate.Author) ? "unknown" : candidate.Author;
                return $"{Emojis.Numbers[index]} {TrackLabel(author, candidate.Title, candidate.Url)}{duration}";
            });

            var title = Truncate(sourceTrack?.Title ?? "трек", 80);
            var header = $"Точного совпадения в Spotify для **{title}** нет, выбери нужный вариант:";
            return EmbedHandler.Music("лайки", header + "\n\n" + string.Join("\n", lines), Color.Purple);
        }

        public static Task<Embed> PickChosen(LavalinkTrack track) =>
            EmbedHandler.Music(
                "лист+",
                $"💎 Выбран трек: {TrackLabel(track.Author, track.Title, track.Uri?.ToString())}",
                Color.Green);

        public static Task<Embed> Picks(IReadOnlyList<LavalinkTrack> picks, string header)
        {
            var lines = picks.Select((track, index) =>
                $"{Emojis.Numbers[index]} " +
                $"{TrackLink(Truncate(track.Title ?? "track", 80), track.Uri?.ToString())} - " +
                $"{Truncate(track.Author ?? "unknown", 40)} - {FormatTime(track.Duration)} - " +
                $"**{SourceLabel(track)}**");

            return EmbedHandler.Music("играй+", header + "\n\n" + string.Join("\n", lines), Color.Purple);
        }

        public static Embed Vote(string description, Color color) =>
            EmbedHandler.Build(new EmbedSpec
            {
                Title = "ГОЛОСОВАНИЕ",
                Description = description,
                Color = color,
                Footer = EmbedHandler.VoteFooter
            });

        public static Embed VoteFinished(string winner) =>
            EmbedHandler.Build(new EmbedSpec
            {
                Title = "ГОЛОСОВАНИЕ ЗАВЕРШЕНО",
                Description = $"**Я выбираю:** `{winner}`",
                Color = Color.Gold,
                Footer = EmbedHandler.VoteFooter
            });

        public static Embed Stats(LavalinkServerStatistics statistics, TimeSpan age, Audio8StatsContext context)
        {
            var fields = new List<EmbedFieldSpec>
            {
                new("🎧 Плееры",
                    $"наших: `{context.Players}` / играет: `{context.Playing}`\n" +
                    $"в очередях: `{context.QueuedTracks}` {TrackWord(context.QueuedTracks)}",
                    true),
                new("🖥️ Lavalink",
                    $"аптайм: `{FormatAge(statistics.Uptime)}`\n" +
                    $"нагрузка: `{Percent(statistics.ProcessorUsage.LavalinkLoad, 1)}` из `{Percent(statistics.ProcessorUsage.SystemLoad, 1)}`\n" +
                    $"память: `{statistics.MemoryUsage.UsedMemory / 1024 / 1024}` / `{statistics.MemoryUsage.AllocatedMemory / 1024 / 1024}`MB",
                    true)
            };

            if (statistics.FrameStatistics is { } frames)
            {
                var lost = frames.NulledFrames + Math.Max(0, frames.DeficitFrames);
                var total = frames.SentFrames + lost;
                var lossRate = total > 0 ? (double)lost / total : 0;

                fields.Add(new EmbedFieldSpec("📶 Качество звука",
                    $"потери: `{Percent(lossRate, 2)}` ({lost} из {total})\n" +
                    $"{(lossRate > 0.02 ? "⚠️ заикания вероятны" : "✅ в норме")}",
                    true));
            }

            var sessionParts = new List<string> { $"за сессию: `{context.SessionPlays}` {TrackWord(context.SessionPlays)}" };
            if (context.SessionErrors > 0)
                sessionParts.Add($"ошибок: `{context.SessionErrors}`");
            if (context.SessionReserveSaves > 0)
                sessionParts.Add($"резерв спас: `{context.SessionReserveSaves}`");

            var loadLine = context.LoadCount > 0
                ? $"поиск: `~{context.AvgLoadMs}мс` ({context.LoadCount} запр.)"
                : "поиск: `пока нет запросов`";

            var lines = new List<string>
            {
                string.Join(" / ", sessionParts),
                loadLine,
                $"Spotify: кэш `{context.SpotifyCache}`, авто `{context.SpotifyAutoMatches}` / выбор `{context.SpotifyChoicePrompts}`"
            };

            if (context.DbTotalsAvailable)
                lines.Add($"всего в БД: `{context.DbTotalPlays}` {TrackWord(context.DbTotalPlays)} / `{context.DbTotalLikes}` ❤️");

            var warnings = new List<string>();
            if (context.BufferedPlays > 0 || context.FlushBackoffSeconds > 0)
            {
                var backoff = context.FlushBackoffSeconds > 0 ? $" (пауза {context.FlushBackoffSeconds}с)" : "";
                warnings.Add($"⚠️ буфер БД: `{context.BufferedPlays}`{backoff}");
            }
            if (context.SpotifyRateLimitSeconds > 0)
                warnings.Add($"429 Spotify: `{context.SpotifyRateLimitSeconds}с`");
            if (warnings.Count > 0)
                lines.Add(string.Join(", ", warnings));

            fields.Add(new EmbedFieldSpec("⚡ Audio8", string.Join("\n", lines), true));

            fields.Add(new EmbedFieldSpec("💾 Снимок состояния",
                context.SnapshotAt is null
                    ? "`ещё не сохранялся`"
                    : $"сохранён `{FormatAge(DateTimeOffset.UtcNow - context.SnapshotAt.Value)}` назад\n" +
                      $"гильдий в снимке: `{context.SnapshotGuilds}`",
                true));

            return EmbedHandler.Build(new EmbedSpec
            {
                Title = "🎛️ LavaStats",
                Description = $"данные Lavalink обновлены {FormatAge(age)} назад",
                Color = Color.Purple,
                Fields = fields,
                Footer = $"{EmbedHandler.MusicFooter} & sbln статистикс🔭"
            });
        }

        public static Embed QueuePage(string body) =>
            EmbedHandler.Build(new EmbedSpec
            {
                Title = $"{EmbedHandler.MusicFooter}, лист",
                Description = body,
                Color = Color.Purple,
                Footer = $"powered by {EmbedHandler.AudioEngine}"
            });

        public static Embed Config(string searchPrefix, bool buttonLabels, bool voiceStatus) =>
            EmbedHandler.Build(new EmbedSpec
            {
                Title = $"{EmbedHandler.MusicFooter}, настройки",
                Color = Color.Purple,
                Fields =
                [
                    new("🔎 Источник", Audio8Query.DisplayName(searchPrefix), true),
                    new("🏷️ Подписи кнопок", buttonLabels ? "текст + иконки" : "только иконки", true),
                    new("🔊 Статус войса", voiceStatus ? "вкл" : "выкл", true)
                ],
                Footer = $"powered by {EmbedHandler.AudioEngine}"
            });

        public static Task<Embed> GuildStats(
            string guildName,
            string periodLabel,
            Audio8GuildStats stats,
            Func<ulong, string> userName)
        {
            var fields = new List<EmbedFieldSpec>
            {
                new("📊 Итого",
                    $"треков: **{stats.TotalPlays}** (уникальных: **{stats.UniqueTracks}**)\n" +
                    $"время: **{FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, stats.TotalDurationMs)))}**")
            };

            if (stats.TopTracks.Count > 0)
            {
                var lines = stats.TopTracks.Select((t, i) =>
                {
                    var label = string.IsNullOrWhiteSpace(t.Author)
                        ? Truncate(t.Title, 55)
                        : $"{Truncate(t.Title, 40)} - {Truncate(t.Author, 25)}";
                    return $"{i + 1}. **{label}** ({t.Plays})";
                });
                fields.Add(new EmbedFieldSpec("🎵 Топ треков", string.Join("\n", lines)));
            }

            if (stats.TopAuthors.Count > 0)
            {
                var lines = stats.TopAuthors.Select((a, i) =>
                    $"{i + 1}. **{Truncate(a.Author, 45)}** ({a.Plays})");
                fields.Add(new EmbedFieldSpec("👤 Популярные авторы", string.Join("\n", lines), true));
            }

            if (stats.TopListeners.Count > 0)
            {
                var lines = stats.TopListeners.Select((l, i) =>
                    $"{i + 1}. **{Truncate(userName(l.UserId), 28)}** - {l.Plays} ({FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, l.DurationMs)))})");
                fields.Add(new EmbedFieldSpec("🎧 Главные слушатели", string.Join("\n", lines), true));
            }

            return EmbedHandler.BuildAsync(new EmbedSpec
            {
                Title = $"{EmbedHandler.MusicFooter}, статистика",
                Description = $"**{guildName}** ({periodLabel})",
                Color = Color.Purple,
                Fields = fields,
                Footer = $"powered by {EmbedHandler.AudioEngine}"
            });
        }

        public static Task<Embed> UserStats(string displayName, string periodLabel, Audio8UserStats stats)
        {
            var fields = new List<EmbedFieldSpec>
            {
                new("📊 Итого",
                    $"треков: **{stats.TotalPlays}** (уникальных: **{stats.UniqueTracks}**)\n" +
                    $"время: **{FormatAge(TimeSpan.FromMilliseconds(Math.Max(0, stats.TotalDurationMs)))}**")
            };

            if (stats.TopTracks.Count > 0)
            {
                var lines = stats.TopTracks.Select((t, i) =>
                {
                    var label = string.IsNullOrWhiteSpace(t.Author)
                        ? Truncate(t.Title, 55)
                        : $"{Truncate(t.Title, 40)} - {Truncate(t.Author, 25)}";
                    return $"{i + 1}. **{label}** ({t.Plays})";
                });
                fields.Add(new EmbedFieldSpec("🎵 Любимые треки", string.Join("\n", lines)));
            }

            if (stats.TopAuthors.Count > 0)
            {
                var lines = stats.TopAuthors.Select((a, i) =>
                    $"{i + 1}. **{Truncate(a.Author, 45)}** ({a.Plays})");
                fields.Add(new EmbedFieldSpec("👤 Кого слушает чаще", string.Join("\n", lines)));
            }

            return EmbedHandler.BuildAsync(new EmbedSpec
            {
                Title = $"{EmbedHandler.MusicFooter}, статистика",
                Description = $"**{displayName}** ({periodLabel})",
                Color = Color.Purple,
                Fields = fields,
                Footer = $"powered by {EmbedHandler.AudioEngine}"
            });
        }

        private static string TrackWord(long count)
        {
            var mod100 = Math.Abs(count) % 100;
            var mod10 = mod100 % 10;
            return mod100 is >= 11 and <= 19
                ? "треков"
                : mod10 == 1
                    ? "трек"
                    : mod10 is >= 2 and <= 4
                        ? "трека"
                        : "треков";
        }
    }
}
