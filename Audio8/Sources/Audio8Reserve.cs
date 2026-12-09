using Lavalink4NET.Tracks;
using sblngavnav6.Common;
using sblngavnav6.Data;
using sblngavnav6.Ragent;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal sealed class Audio8Reserve
    {
        private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan LocalMaxAge = TimeSpan.FromHours(24);
        private const long LocalMaxBytes = 256L * 1024 * 1024;
        private const long MaxDownloadBytes = 128L * 1024 * 1024;

        private static readonly Regex SafeTrackId = new(@"^[A-Za-z0-9_-]{1,32}$", RegexOptions.Compiled);
        private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".webm", ".m4a", ".opus", ".mp3"
        };

        private readonly RagentClient _ragent;
        private readonly Audio8Service _service;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _downloadLocks = new(StringComparer.Ordinal);

        public Audio8Reserve(RagentClient ragent, Audio8Service service)
        {
            _ragent = ragent;
            _service = service;
        }

        public static bool Configured =>
            !string.IsNullOrWhiteSpace(Global.Vars.Cfg.ragentYtHost) && !string.IsNullOrWhiteSpace(Global.Vars.Cfg.ragentToken);

        public static bool Covers(LavalinkTrack track) =>
            track is not null
            && track.SourceName is not ("http" or "local" or "flowery" or "flowery-tts")
            && track.Identifier?.StartsWith(Prefixes.TtsScheme, StringComparison.OrdinalIgnoreCase) != true;

        public static bool IsReserveTrack(LavalinkTrack track)
        {
            if (track is null || string.IsNullOrWhiteSpace(track.Identifier))
                return false;

            if (track.Identifier.Contains("/reserve/", StringComparison.OrdinalIgnoreCase)
                || track.Identifier.Contains("\\reserve\\", StringComparison.OrdinalIgnoreCase))
                return true;

            return Configured
                && Uri.TryCreate(track.Identifier, UriKind.Absolute, out var uri)
                && uri.Host.Equals(RagentClient.NormalizeEndpoint(Global.Vars.Cfg.ragentYtHost, Global.Vars.Cfg.ragentYtPort).Host, StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.StartsWith("/audio/", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<string> StatusAsync(CancellationToken cancellationToken = default)
        {
            if (!Configured)
                return "`выкл`, не задан Ragent:YtHost";

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var response = await _ragent.GetAsync(
                Global.Vars.Cfg.ragentYtHost,
                Global.Vars.Cfg.ragentYtPort,
                "/health",
                Global.Vars.Cfg.ragentToken,
                HealthTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!response.Ok)
                return response.Failure == HttpRequestError.ResponseEnded
                    ? "⚠️ неверный токен, сбиты часы или агент не обновлён"
                    : $"❌ {Utils.Web.BriefError(response.Error, 60)}";

            try
            {
                var info = JsonNode.Parse(response.Body);
                var cache = info?["cache"]?.GetValue<long>() ?? 0;
                var limit = info?["limit"]?.GetValue<long>() ?? 0;
                var mode = info?["cache_mode"]?.GetValue<string>() ?? "fixed";
                var reserve = info?["reserve"]?.GetValue<long>() ?? 0;
                var diskFree = info?["disk_free"]?.GetValue<long>() ?? 0;

                var cacheLine = string.Equals(mode, "dynamic", StringComparison.OrdinalIgnoreCase)
                    ? $"кеш `{Utils.Text.Bytes(cache)}` / динам. (свободно `{Utils.Text.Bytes(diskFree)}`, резерв `{Utils.Text.Bytes(reserve)}`)"
                    : $"кеш `{Utils.Text.Bytes(cache)}` / `{Utils.Text.Bytes(limit)}` (фикс)";

                return $"✅ на связи (TLS+HMAC v2), `{watch.ElapsedMilliseconds}ms`\n" +
                       $"yt-dlp `{info?["ytdlp"]?.GetValue<string>() ?? "?"}`\n" +
                       $"{cacheLine}\n" +
                       $"cookies: `{(info?["cookies"]?.GetValue<bool>() == true ? "есть, 18+ доступны" : "нет")}`";
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                return "⚠️ кривой ответ /health";
            }
        }

        public async Task<(LavalinkTrack Track, string Error)> ResolveAsync(string query, CancellationToken cancellationToken = default)
        {
            if (!Configured || string.IsNullOrWhiteSpace(query))
                return (null, "резерв не настроен");

            var token = Global.Vars.Cfg.ragentToken;
            var host = Global.Vars.Cfg.ragentYtHost;
            var port = Global.Vars.Cfg.ragentYtPort;
            var route = $"/resolve?q={Uri.EscapeDataString(query.Trim())}";

            var response = await _ragent.GetAsync(host, port, route, token, ResolveTimeout, cancellationToken).ConfigureAwait(false);
            if (!response.Ok)
            {
                var error = Explain(response);
                await LoggingService.LogWarningAsync(LogSource,
                    $"Резерв не нашёл \"{query}\": {error}").ConfigureAwait(false);
                return (null, error);
            }

            JsonNode info;
            try { info = JsonNode.Parse(response.Body); }
            catch (JsonException ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Резерв ответил кривым JSON: {ex.Message}").ConfigureAwait(false);
                return (null, "агент ответил кривым JSON");
            }

            var id = info?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || !SafeTrackId.IsMatch(id))
                return (null, "агент не вернул корректный трек");

            var rawExt = info?["ext"]?.GetValue<string>() ?? ".webm";
            var ext = AllowedExtensions.Contains(rawExt) ? rawExt.ToLowerInvariant() : ".webm";

            var reserveDir = Path.Combine(ResolveAudioDirectory(), "reserve");
            Directory.CreateDirectory(reserveDir);
            var localPath = Path.GetFullPath(Path.Combine(reserveDir, $"{id}{ext}"));

            var trackLock = _downloadLocks.GetOrAdd(localPath, _ => new SemaphoreSlim(1, 1));
            await trackLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var existing = new FileInfo(localPath);
                if (!existing.Exists || existing.Length == 0)
                {
                    var dl = await _ragent.DownloadFileAsync(
                        host,
                        port,
                        $"/audio/{Uri.EscapeDataString(id)}",
                        token,
                        localPath,
                        ResolveTimeout,
                        MaxDownloadBytes,
                        cancellationToken).ConfigureAwait(false);

                    if (!dl.Ok)
                    {
                        await LoggingService.LogWarningAsync(LogSource, $"Не удалось скачать резервный трек {id}: {dl.Error}").ConfigureAwait(false);
                        return (null, $"ошибка загрузки резерва: {dl.Error}");
                    }
                }
                else
                {
                    try { File.SetLastWriteTimeUtc(localPath, DateTime.UtcNow); }
                    catch (IOException) { }
                }

                TrimLocalReserve(reserveDir, keepPath: localPath);
            }
            finally
            {
                trackLock.Release();
            }

            var track = await LoadLocalAsync(localPath, cancellationToken).ConfigureAwait(false);
            if (track is null)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Lavalink не открыл резервный файл {localPath}").ConfigureAwait(false);
                return (null, "Lavalink не открыл скачанный трек");
            }

            return (track with
            {
                Title = info["title"]?.GetValue<string>() is { Length: > 0 } title ? title : track.Title,
                Author = info["uploader"]?.GetValue<string>() is { Length: > 0 } author ? author : track.Author,
                Duration = info["duration"] is JsonValue duration && duration.TryGetValue<double>(out var seconds)
                    && double.IsFinite(seconds) && seconds is >= 0 and < 86400
                    ? TimeSpan.FromSeconds(seconds)
                    : track.Duration,
                Uri = Uri.TryCreate(info["url"]?.GetValue<string>(), UriKind.Absolute, out var page) ? page : track.Uri,
                ArtworkUri = Uri.TryCreate(info["thumbnail"]?.GetValue<string>(), UriKind.Absolute, out var artwork) ? artwork : track.ArtworkUri
            }, null);
        }

        private async Task<LavalinkTrack> LoadLocalAsync(string filePath, CancellationToken cancellationToken)
        {
            foreach (var candidate in BuildCandidates(filePath))
            {
                var track = await _service.LoadFirstAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (track is not null)
                    return track;
            }

            return null;
        }

        private static IEnumerable<string> BuildCandidates(string localPath)
        {
            var remotePath = MapToLavalinkPath(localPath);
            if (remotePath is not null)
            {
                yield return remotePath;
                yield return ToFileUri(remotePath);
            }

            yield return localPath;
            yield return ToFileUri(localPath);
        }

        private static string MapToLavalinkPath(string localPath)
        {
            var lavalinkRoot = Global.Vars.Cfg.lavaAudioPath;
            if (string.IsNullOrWhiteSpace(lavalinkRoot))
                return null;

            var localRoot = Environment.GetEnvironmentVariable("SBLN_AUDIO_DIR");
            if (string.IsNullOrWhiteSpace(localRoot))
                return null;

            localRoot = Path.GetFullPath(localRoot);
            if (!localPath.StartsWith(localRoot, StringComparison.OrdinalIgnoreCase))
                return null;

            var relative = localPath[localRoot.Length..].TrimStart('/', '\\').Replace('\\', '/');
            return $"{lavalinkRoot.TrimEnd('/', '\\')}/{relative}";
        }

        private static string ToFileUri(string path) =>
            Uri.TryCreate(path, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : "file://" + path.Replace('\\', '/');

        private static string ResolveAudioDirectory() =>
            Environment.GetEnvironmentVariable("SBLN_AUDIO_DIR") ?? Path.Combine(AppContext.BaseDirectory, "audio");

        private static void TrimLocalReserve(string reserveDir, string keepPath)
        {
            try
            {
                var cutoff = DateTime.UtcNow - LocalMaxAge;
                var files = Directory.EnumerateFiles(reserveDir)
                    .Where(p => !p.Contains(".tmp.", StringComparison.Ordinal))
                    .Select(p => new FileInfo(p))
                    .OrderBy(f => f.LastWriteTimeUtc)
                    .ToList();

                long total = files.Sum(f => f.Length);
                foreach (var file in files)
                {
                    if (string.Equals(file.FullName, keepPath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (file.LastWriteTimeUtc < cutoff || total > LocalMaxBytes)
                    {
                        try
                        {
                            var size = file.Length;
                            file.Delete();
                            total -= size;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static readonly (string Marker, string Hint)[] Hints =
        [
            ("confirm you", "YouTube просит подтвердить, что это не бот: обнови cookies на агенте"),
            ("not a bot", "YouTube просит подтвердить, что это не бот: обнови cookies на агенте"),
            ("cookies are no longer valid", "cookies протухли, перезалей их на агент"),
            ("too many requests", "YouTube ограничил запросы, подожди или обнови cookies"),
            ("http error 429", "YouTube ограничил запросы, подожди или обнови cookies"),
            ("nsig", "yt-dlp устарел, обнови сабмодуль: ragent yt update"),
            ("signature extraction", "yt-dlp устарел, обнови сабмодуль: ragent yt update"),
            ("requested format is not available", "yt-dlp устарел, обнови сабмодуль: ragent yt update"),
            ("unable to extract", "yt-dlp устарел, обнови сабмодуль: ragent yt update"),
            ("private video", "видео приватное"),
            ("video unavailable", "видео недоступно"),
            ("sign in to confirm your age", "видео 18+, нужны cookies аккаунта")
        ];

        private static string Explain(RagentResponse response)
        {
            if (response.Status is null)
                return response.Failure == HttpRequestError.ResponseEnded
                    ? "агент сбросил запрос: неверный токен, сбиты часы или агент не обновлён"
                    : response.Error;

            string raw;
            try { raw = JsonNode.Parse(response.Body)?["error"]?.GetValue<string>(); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { raw = null; }

            if (string.IsNullOrWhiteSpace(raw))
                return response.Error;

            var hint = Hints.FirstOrDefault(item => raw.Contains(item.Marker, StringComparison.OrdinalIgnoreCase)).Hint;
            var text = Utils.Text.Truncate(raw.Replace("ERROR: ", "").Replace("WARNING: ", ""), 180);
            return hint is null ? text : $"{hint}\n`{text}`";
        }
    }
}
