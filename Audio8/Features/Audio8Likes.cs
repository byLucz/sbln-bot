using Lavalink4NET.Tracks;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal sealed record Audio8LikeOutcome(
        bool Ok,
        bool Added,
        string Title,
        string Author,
        string Url,
        int LikeCount,
        string Error)
    {
        public static Audio8LikeOutcome AddedOutcome(string title, string author, string url, int likeCount) =>
            new(true, true, title, author, url, likeCount, null);

        public static Audio8LikeOutcome RemovedOutcome(string title, string author, string url, int likeCount) =>
            new(true, false, title, author, url, likeCount, null);

        public static Audio8LikeOutcome Failed(string error) =>
            new(false, false, null, null, null, 0, error);
    }

    internal sealed record Audio8ExportOutcome(
        bool Ok,
        string ShareUrl,
        int ExportedCount,
        int TotalCount,
        string TextContent,
        string Error);

    internal sealed partial class Audio8LikesService : IDisposable
    {
        public const int SoundiizMaxTracks = 200;
        private const string SoundiizImportUrl = "https://soundiiz.com/go/import-playlist";
        private const string PortalLogoUrl = "https://sbln.lois.media/images/portal.png";
        private const int MaxCacheEntries = 500;

        private static readonly TimeSpan LikeCountCacheTtl = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan ExportTimeout = TimeSpan.FromSeconds(12);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        [GeneratedRegex(@"/track/([A-Za-z0-9]{22})")]
        private static partial Regex SpotifyTrackUrlRegex();

        [GeneratedRegex(@"^[A-Za-z0-9]{22}$")]
        private static partial Regex SpotifyIdRegex();

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly Audio8Db _db;
        private readonly SemaphoreSlim[] _userGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset At)> _likeCountCache = new(StringComparer.Ordinal);
        private volatile bool _disposed;

        public Audio8LikesService(IHttpClientFactory httpClientFactory, Audio8Db db)
        {
            _httpClientFactory = httpClientFactory;
            _db = db;
        }

        public static bool Configured => Audio8Db.Configured;

        public static bool SupportsTrack(LavalinkTrack track) =>
            track is not null
            && track.SourceName is not ("flowery" or "flowery-tts" or "local" or "http" or "https")
            && track.Identifier?.StartsWith(Prefixes.TtsScheme, StringComparison.OrdinalIgnoreCase) != true
            && !string.Equals(track.Author, "Discord", StringComparison.OrdinalIgnoreCase)
            && track.Uri?.Host.Equals("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase) != true
            && track.Uri?.Host.Equals("media.discordapp.net", StringComparison.OrdinalIgnoreCase) != true;

        public static string TryExtractSpotifyId(LavalinkTrack track)
        {
            if (track is null)
                return null;

            if (string.Equals(track.SourceName, "spotify", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(track.Identifier)
                && SpotifyIdRegex().IsMatch(track.Identifier))
                return track.Identifier;

            var uriText = track.Uri?.ToString();
            if (!string.IsNullOrWhiteSpace(uriText)
                && uriText.Contains("spotify.com", StringComparison.OrdinalIgnoreCase))
            {
                var match = SpotifyTrackUrlRegex().Match(uriText);
                if (match.Success)
                    return match.Groups[1].Value;
            }

            return null;
        }

        public static string CanonicalTrackId(LavalinkTrack track)
        {
            var spotifyId = TryExtractSpotifyId(track);
            if (!string.IsNullOrWhiteSpace(spotifyId))
                return spotifyId;

            var sourceKey = Audio8Service.TrackKey(track);
            if (sourceKey.Length <= 64)
                return sourceKey;

            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceKey)));
            return "h:" + hash[..32];
        }

        public static string ResolvePlayableQuery(
            string trackId,
            string sourceKey,
            string title,
            string author,
            string defaultPrefix)
        {
            if (!string.IsNullOrWhiteSpace(sourceKey)
                && sourceKey.StartsWith("u:", StringComparison.Ordinal))
            {
                var directUrl = sourceKey[2..].Trim();
                if (Uri.TryCreate(directUrl, UriKind.Absolute, out _) && Audio8Query.IsAllowedUrl(directUrl))
                    return directUrl;
            }

            if (!string.IsNullOrWhiteSpace(trackId) && SpotifyIdRegex().IsMatch(trackId))
                return $"https://open.spotify.com/track/{trackId}";

            var query = BuildSearchText(author, title);
            return string.IsNullOrWhiteSpace(query) ? null : defaultPrefix + query;
        }

        public static string BuildSearchText(string author, string title)
        {
            var cleanTitle = CleanTrackTitle(title);
            var cleanAuthor = CleanTrackAuthor(author);

            if (string.IsNullOrWhiteSpace(cleanTitle))
                return cleanAuthor;

            if (string.IsNullOrWhiteSpace(cleanAuthor)
                || cleanTitle.Contains(cleanAuthor, StringComparison.OrdinalIgnoreCase))
                return cleanTitle;

            return $"{cleanAuthor} - {cleanTitle}";
        }

        public async Task<int> CountLikesAsync(LavalinkTrack track)
        {
            if (!Configured || !SupportsTrack(track))
                return 0;

            var trackId = CanonicalTrackId(track);
            var sourceKey = Audio8Service.TrackKey(track);
            var cacheKey = CacheKey(trackId, sourceKey);

            if (_likeCountCache.TryGetValue(cacheKey, out var entry)
                && DateTimeOffset.UtcNow - entry.At < LikeCountCacheTtl)
                return entry.Count;

            try
            {
                var count = await _db.CountLikesForTrackAsync(trackId, sourceKey).ConfigureAwait(false);
                SetCachedCount(cacheKey, count);
                return count;
            }
            catch (DbException ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Подсчёт лайков недоступен: {ex.Message}").ConfigureAwait(false);
                return 0;
            }
        }

        public Task<int> GetUserLikesCountAsync(ulong userId) =>
            _db.CountLikesForUserAsync(userId);

        public Task<List<Audio8LikedTrack>> GetUserLikesAsync(ulong userId, int limit = Limits.MaxPlaylistTracks) =>
            _db.GetUserLikesAsync(userId, limit);

        public async Task<Audio8LikeOutcome> ToggleLikeAsync(ulong userId, LavalinkTrack track)
        {
            if (_disposed)
                return Audio8LikeOutcome.Failed("сервис остановлен");

            if (!Configured)
                return Audio8LikeOutcome.Failed("база лайков не настроена");

            if (!SupportsTrack(track))
                return Audio8LikeOutcome.Failed("такой трек нельзя добавить в лайки");

            var userGate = _userGates[(int)(userId % (ulong)_userGates.Length)];
            await userGate.WaitAsync().ConfigureAwait(false);

            try
            {
                var trackId = CanonicalTrackId(track);
                var sourceKey = Audio8Service.TrackKey(track);
                var cleanTitle = CleanTrackTitle(track.Title);
                var cleanAuthor = CleanTrackAuthor(track.Author);
                var title = string.IsNullOrWhiteSpace(cleanTitle) ? (track.Title?.Trim() ?? "Track") : cleanTitle;
                var author = string.IsNullOrWhiteSpace(cleanAuthor) ? (track.Author?.Trim() ?? "") : cleanAuthor;
                var url = track.Uri?.ToString();

                var exists = await _db.HasLikeAsync(userId, trackId, sourceKey).ConfigureAwait(false);
                if (exists)
                {
                    await _db.RemoveLikeAsync(userId, trackId, sourceKey).ConfigureAwait(false);
                    var remaining = await _db.CountLikesForTrackAsync(trackId, sourceKey).ConfigureAwait(false);
                    InvalidateCache(trackId, sourceKey, remaining);
                    return Audio8LikeOutcome.RemovedOutcome(title, author, url, remaining);
                }

                await _db.AddLikeAsync(userId, trackId, sourceKey, title, author).ConfigureAwait(false);
                var count = await _db.CountLikesForTrackAsync(trackId, sourceKey).ConfigureAwait(false);
                InvalidateCache(trackId, sourceKey, count);
                return Audio8LikeOutcome.AddedOutcome(title, author, url, count);
            }
            catch (Exception ex) when (ex is DbException or TimeoutException or InvalidOperationException)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Лайк не сработал u={userId}: {ex.Message}").ConfigureAwait(false);
                return Audio8LikeOutcome.Failed("не удалось сохранить лайк в БД");
            }
            finally
            {
                userGate.Release();
            }
        }

        public static string BuildTextExport(IReadOnlyList<Audio8LikedTrack> tracks)
        {
            var sb = new StringBuilder();
            foreach (var track in tracks)
            {
                var line = BuildSearchText(track.Author, track.Title);
                if (!string.IsNullOrWhiteSpace(line))
                    sb.AppendLine(line);
            }
            return sb.ToString();
        }

        public async Task<Audio8ExportOutcome> ExportToSoundiizAsync(
            ulong ownerId,
            string ownerName,
            CancellationToken cancellationToken = default)
        {
            var tracks = await _db.GetUserLikesAsync(ownerId, 1000).ConfigureAwait(false);
            var resolvedName = string.IsNullOrWhiteSpace(ownerName) ? ownerId.ToString() : ownerName;
            return await ExportToSoundiizAsync(tracks, resolvedName, cancellationToken).ConfigureAwait(false);
        }

        public async Task<Audio8ExportOutcome> ExportToSoundiizAsync(
            IReadOnlyList<Audio8LikedTrack> tracks,
            string ownerName,
            CancellationToken cancellationToken = default)
        {
            if (tracks is null || tracks.Count == 0)
                return new Audio8ExportOutcome(false, null, 0, 0, "", "в плейлисте пока нет треков");

            var textContent = BuildTextExport(tracks);
            var batch = tracks
                .Where(t => !string.IsNullOrWhiteSpace(t.Title))
                .Take(SoundiizMaxTracks)
                .Select(t => new SoundiizTrack(
                    Truncate(CleanTrackTitle(t.Title) is { Length: > 0 } ct ? ct : t.Title.Trim(), 200),
                    string.IsNullOrWhiteSpace(t.Author) ? null : Truncate(CleanTrackAuthor(t.Author) is { Length: > 0 } ca ? ca : t.Author.Trim(), 200)))
                .ToArray();

            if (batch.Length == 0)
                return new Audio8ExportOutcome(false, null, 0, tracks.Count, textContent, "нет валидных треков для переноса");

            var safeOwner = Truncate(CollapseSpaces(ownerName), 40);
            var playlistTitle = string.IsNullOrWhiteSpace(safeOwner) ? "sbln ❤️" : $"sbln ❤️ {safeOwner}";
            var payload = new SoundiizImportRequest(
                playlistTitle,
                "sblngavna",
                PortalLogoUrl,
                "Auto-generated by Audio8",
                batch);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ExportTimeout);

            try
            {
                using var client = _httpClientFactory.CreateClient();
                var json = JsonSerializer.Serialize(payload, JsonOptions);
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await client.PostAsync(SoundiizImportUrl, content, cts.Token).ConfigureAwait(false);

                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    await LoggingService.LogWarningAsync(LogSource, $"Soundiiz экспорт ответ {(int)response.StatusCode}: {Truncate(body, 160)}").ConfigureAwait(false);
                    return new Audio8ExportOutcome(false, null, 0, tracks.Count, textContent, $"Soundiiz ответил {(int)response.StatusCode}");
                }

                var parsed = JsonSerializer.Deserialize<SoundiizImportResponse>(body, JsonOptions);
                if (string.IsNullOrWhiteSpace(parsed?.ShareUrl)
                    || !Uri.TryCreate(parsed.ShareUrl, UriKind.Absolute, out var uri)
                    || uri.Scheme is not ("https" or "http"))
                {
                    return new Audio8ExportOutcome(false, null, 0, tracks.Count, textContent, "Soundiiz не вернул ссылку");
                }

                var exported = parsed.NbTracks > 0 ? parsed.NbTracks : batch.Length;
                return new Audio8ExportOutcome(true, parsed.ShareUrl, exported, tracks.Count, textContent, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Soundiiz экспорт не удался: {ex.Message}").ConfigureAwait(false);
                return new Audio8ExportOutcome(false, null, 0, tracks.Count, textContent, "Soundiiz временно недоступен");
            }
        }

        private static string CacheKey(string trackId, string sourceKey) =>
            $"id:{trackId}|s:{sourceKey}";

        private void SetCachedCount(string cacheKey, int count)
        {
            if (_likeCountCache.Count >= MaxCacheEntries)
            {
                var removeCount = Math.Max(1, _likeCountCache.Count / 2);
                foreach (var key in _likeCountCache.Keys.Take(removeCount))
                    _likeCountCache.TryRemove(key, out _);
            }

            _likeCountCache[cacheKey] = (count, DateTimeOffset.UtcNow);
        }

        private void InvalidateCache(string trackId, string sourceKey, int updatedCount)
        {
            _likeCountCache[CacheKey(trackId, sourceKey)] = (updatedCount, DateTimeOffset.UtcNow);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var gate in _userGates)
                gate.Dispose();
        }

        private sealed record SoundiizTrack(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("artists")] string Artists);

        private sealed record SoundiizImportRequest(
            [property: JsonPropertyName("title")] string Title,
            [property: JsonPropertyName("sourceName")] string SourceName,
            [property: JsonPropertyName("sourceLogo")] string SourceLogo,
            [property: JsonPropertyName("description")] string Description,
            [property: JsonPropertyName("tracklist")] SoundiizTrack[] Tracklist);

        private sealed record SoundiizImportResponse(
            [property: JsonPropertyName("shareUrl")] string ShareUrl,
            [property: JsonPropertyName("nbTracks")] int NbTracks);
    }
}
