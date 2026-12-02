using Lavalink4NET.Tracks;
using sblngavnav6.Common;
using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static sblngavnav6.Common.CommonUtils.Text;

namespace sblngavnav6.Audio8
{
    internal sealed record SpotifyTrackInfo(string Id, string Title, string Author, string Url, int DurationMs = 0);

    internal sealed record SpotifyLikeOutcome(
        bool Ok,
        bool AddedToPlaylist,
        bool IsNewPlaylist,
        SpotifyTrackInfo Track,
        string PlaylistUrl,
        int LikeCount,
        string Error,
        IReadOnlyList<SpotifyTrackInfo> Candidates = null)
    {
        public static SpotifyLikeOutcome Added(SpotifyTrackInfo track, string playlistUrl, bool isNew, int likeCount) =>
            new(true, true, isNew, track, playlistUrl, likeCount, null);

        public static SpotifyLikeOutcome Removed(SpotifyTrackInfo track, string playlistUrl, int likeCount) =>
            new(true, false, false, track, playlistUrl, likeCount, null);

        public static SpotifyLikeOutcome NeedsChoice(IReadOnlyList<SpotifyTrackInfo> candidates) =>
            new(false, false, false, null, null, 0, null, candidates);

        public static SpotifyLikeOutcome Failed(string error) =>
            new(false, false, false, null, null, 0, error);
    }

    internal sealed partial class Audio8SpotifyService : IDisposable
    {
        private const string AuthBaseUrl = "https://accounts.spotify.com";
        private const string ApiBaseUrl = "https://api.spotify.com";
        private const string RefreshTokenStateKey = "refresh_token";
        private const int MaxCacheEntries = 500;
        private const int MaxSearchQueryLength = 200;

        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan LikeCountCacheTtl = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan MaxInlineRetryAfter = TimeSpan.FromSeconds(5);

        [GeneratedRegex(@"\s*[\(\[](?:official\s+(?:music\s+)?(?:video|audio)|lyrics?|lyric\s+video|audio|hd|4k|visualizer|live|mv|explicit|clean)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
        private static partial Regex NoiseTagRegex();

        [GeneratedRegex(@"\s*[\(\[]?(?:feat\.?|ft\.?|prod\.?\s+by)[^\)\]]*[\)\]]?", RegexOptions.IgnoreCase)]
        private static partial Regex FeatTagRegex();

        [GeneratedRegex(@"/track/([A-Za-z0-9]{22})")]
        private static partial Regex SpotifyTrackUrlRegex();

        [GeneratedRegex(@"^[A-Za-z0-9]{22}$")]
        private static partial Regex SpotifyIdRegex();

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly Audio8Db _db;
        private readonly SemaphoreSlim _tokenGate = new(1, 1);
        private readonly SemaphoreSlim[] _userGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly ConcurrentDictionary<string, SpotifyTrackInfo> _resolvedCache = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Lazy<Task<SpotifyMatchResult>>> _inFlightResolves = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset At)> _likeCountCache = new(StringComparer.Ordinal);

        private sealed record SpotifyMatchResult(SpotifyTrackInfo Exact, IReadOnlyList<SpotifyTrackInfo> Candidates);

        private string _accessToken;
        private DateTimeOffset _expiresAtUtc;
        private string _refreshToken = Global.Vars.Cfg.spotifyRefreshToken;
        private bool _refreshTokenLoaded;
        private long _rateLimitedUntilTicks;
        private long _autoMatches;
        private long _choicePrompts;
        private volatile bool _disposed;

        public Audio8SpotifyService(IHttpClientFactory httpClientFactory, Audio8Db db)
        {
            _httpClientFactory = httpClientFactory;
            _db = db;
        }

        public int ResolvedCacheCount => _resolvedCache.Count;

        public long AutoMatchesCount => Interlocked.Read(ref _autoMatches);

        public long ChoicePromptsCount => Interlocked.Read(ref _choicePrompts);

        public int RateLimitRemainingSeconds
        {
            get
            {
                var remaining = new DateTimeOffset(Interlocked.Read(ref _rateLimitedUntilTicks), TimeSpan.Zero) - DateTimeOffset.UtcNow;
                return remaining > TimeSpan.Zero ? (int)Math.Ceiling(remaining.TotalSeconds) : 0;
            }
        }

        public static bool Configured =>
            Audio8Db.Configured
            && !string.IsNullOrWhiteSpace(Global.Vars.Cfg.spotifyClientId)
            && !string.IsNullOrWhiteSpace(Global.Vars.Cfg.spotifyClientSecret)
            && !string.IsNullOrWhiteSpace(Global.Vars.Cfg.spotifyRefreshToken);

        public static bool SupportsTrack(LavalinkTrack track) =>
            track is not null
            && track.SourceName is not ("flowery" or "flowery-tts" or "local" or "http" or "https")
            && track.Identifier?.StartsWith("ftts://", StringComparison.OrdinalIgnoreCase) != true
            && !string.Equals(track.Author, "Discord", StringComparison.OrdinalIgnoreCase)
            && track.Uri?.Host.Equals("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase) != true
            && track.Uri?.Host.Equals("media.discordapp.net", StringComparison.OrdinalIgnoreCase) != true;

        public async Task<int> CountLikesAsync(LavalinkTrack track)
        {
            if (!Configured || !SupportsTrack(track))
                return 0;

            var sourceKey = Audio8Service.TrackKey(track);
            var spotifyId = TryExtractSpotifyId(track)
                ?? (_resolvedCache.TryGetValue(sourceKey, out var cached) ? cached.Id : null);
            var cacheKey = LikeCacheKey(spotifyId, sourceKey);

            if (_likeCountCache.TryGetValue(cacheKey, out var entry) && DateTimeOffset.UtcNow - entry.At < LikeCountCacheTtl)
                return entry.Count;

            try
            {
                var count = await _db.CountSpotifyLikesForTrackAsync(spotifyId, sourceKey).ConfigureAwait(false);
                CacheLikeCount(cacheKey, count);
                return count;
            }
            catch (DbException ex)
            {
                await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Spotify подсчёт лайков недоступен: {ex.Message}").ConfigureAwait(false);
                return 0;
            }
        }

        private static string LikeCacheKey(string spotifyId, string sourceKey) =>
            string.IsNullOrWhiteSpace(spotifyId) ? $"s:{sourceKey}" : $"id:{spotifyId}|s:{sourceKey}";

        private void CacheLikeCount(string cacheKey, int count)
        {
            if (_likeCountCache.Count >= MaxCacheEntries)
                TrimDictionary(_likeCountCache);

            _likeCountCache[cacheKey] = (count, DateTimeOffset.UtcNow);
        }

        private void InvalidateLikeCount(string spotifyId, string sourceKey, int updatedCount)
        {
            var now = DateTimeOffset.UtcNow;
            if (!string.IsNullOrWhiteSpace(spotifyId))
                _likeCountCache[LikeCacheKey(spotifyId, sourceKey)] = (updatedCount, now);
            _likeCountCache[LikeCacheKey(null, sourceKey)] = (updatedCount, now);
        }

        private static void TrimDictionary<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dict)
        {
            var removeCount = Math.Max(1, dict.Count / 2);
            foreach (var key in dict.Keys.Take(removeCount))
                dict.TryRemove(key, out _);
        }

        public async Task<(string PlaylistId, string PlaylistUrl, int Count)?> GetUserPlaylistAsync(ulong userId)
        {
            var playlist = await _db.GetSpotifyPlaylistAsync(userId).ConfigureAwait(false);
            if (playlist is null)
                return null;

            var count = await _db.CountSpotifyLikesForUserAsync(userId).ConfigureAwait(false);
            return (playlist.Value.PlaylistId, playlist.Value.PlaylistUrl, count);
        }

        public async Task<SpotifyLikeOutcome> ToggleLikeAsync(ulong userId, string displayName, LavalinkTrack track)
        {
            if (_disposed)
                return SpotifyLikeOutcome.Failed("сервис остановлен");

            if (!Configured)
                return SpotifyLikeOutcome.Failed("лайки Spotify не настроены");

            if (!SupportsTrack(track))
                return SpotifyLikeOutcome.Failed("такой трек нельзя добавить в Spotify");

            var userGate = _userGates[(int)(userId % (ulong)_userGates.Length)];
            await userGate.WaitAsync().ConfigureAwait(false);

            try
            {
                var match = await ResolveMatchAsync(track).ConfigureAwait(false);
                if (match.Exact is null)
                {
                    return match.Candidates is { Count: > 0 }
                        ? SpotifyLikeOutcome.NeedsChoice(match.Candidates)
                        : SpotifyLikeOutcome.Failed("не нашёл этот трек в Spotify");
                }

                var sourceKey = Audio8Service.TrackKey(track);
                return await ToggleResolvedCoreAsync(userId, displayName, sourceKey, match.Exact).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or DbException)
            {
                await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Spotify лайк не сработал u={userId}: {ex.Message}").ConfigureAwait(false);
                return SpotifyLikeOutcome.Failed($"Spotify отказал: {CommonUtils.Web.BriefError(ex.Message, 140)}");
            }
            finally
            {
                userGate.Release();
            }
        }

        public async Task<SpotifyLikeOutcome> ToggleLikeResolvedAsync(
            ulong userId,
            string displayName,
            LavalinkTrack sourceTrack,
            SpotifyTrackInfo resolved)
        {
            if (_disposed)
                return SpotifyLikeOutcome.Failed("сервис остановлен");

            if (!Configured || sourceTrack is null || resolved is null)
                return SpotifyLikeOutcome.Failed("не смог определить трек в Spotify");

            var sourceKey = Audio8Service.TrackKey(sourceTrack);
            CacheResolvedTrack(sourceKey, resolved);

            var userGate = _userGates[(int)(userId % (ulong)_userGates.Length)];
            await userGate.WaitAsync().ConfigureAwait(false);

            try
            {
                return await ToggleResolvedCoreAsync(userId, displayName, sourceKey, resolved).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or DbException)
            {
                await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Spotify лайк не сработал u={userId}: {ex.Message}").ConfigureAwait(false);
                return SpotifyLikeOutcome.Failed($"Spotify отказал: {CommonUtils.Web.BriefError(ex.Message, 140)}");
            }
            finally
            {
                userGate.Release();
            }
        }

        private async Task<SpotifyLikeOutcome> ToggleResolvedCoreAsync(
            ulong userId,
            string displayName,
            string sourceKey,
            SpotifyTrackInfo resolved)
        {
            var existing = await _db.GetSpotifyPlaylistAsync(userId).ConfigureAwait(false);
            var isNew = false;

            if (existing is null)
            {
                existing = await CreatePlaylistAsync(userId, displayName).ConfigureAwait(false);
                isNew = true;
            }

            var (playlistId, playlistUrl) = existing.Value;
            var alreadyLiked = await _db.HasSpotifyLikeAsync(userId, resolved.Id).ConfigureAwait(false);

            if (alreadyLiked)
            {
                await RemoveTrackFromPlaylistAsync(playlistId, resolved.Id).ConfigureAwait(false);
                await _db.RemoveSpotifyLikeAsync(userId, resolved.Id).ConfigureAwait(false);

                var countAfterRemove = await _db.CountSpotifyLikesForTrackAsync(resolved.Id, sourceKey).ConfigureAwait(false);
                InvalidateLikeCount(resolved.Id, sourceKey, countAfterRemove);
                return SpotifyLikeOutcome.Removed(resolved, playlistUrl, countAfterRemove);
            }

            var added = await AddTrackToPlaylistWithRecreateAsync(userId, displayName, playlistId, playlistUrl, resolved.Id).ConfigureAwait(false);
            playlistId = added.PlaylistId;
            playlistUrl = added.PlaylistUrl;
            if (added.Recreated)
                isNew = true;

            await _db.AddSpotifyLikeAsync(userId, resolved.Id, sourceKey, resolved.Title, resolved.Author).ConfigureAwait(false);
            var countAfterAdd = await _db.CountSpotifyLikesForTrackAsync(resolved.Id, sourceKey).ConfigureAwait(false);
            InvalidateLikeCount(resolved.Id, sourceKey, countAfterAdd);

            return SpotifyLikeOutcome.Added(resolved, playlistUrl, isNew, countAfterAdd);
        }

        private async Task<SpotifyMatchResult> ResolveMatchAsync(LavalinkTrack track)
        {
            if (TryExtractSpotifyId(track) is { } directId)
            {
                return new SpotifyMatchResult(
                    new SpotifyTrackInfo(
                        directId,
                        string.IsNullOrWhiteSpace(track.Title) ? "Track" : track.Title.Trim(),
                        string.IsNullOrWhiteSpace(track.Author) ? "Unknown" : track.Author.Trim(),
                        $"https://open.spotify.com/track/{directId}",
                        (int)track.Duration.TotalMilliseconds),
                    []);
            }

            var key = Audio8Service.TrackKey(track);
            if (_resolvedCache.TryGetValue(key, out var cached))
                return new SpotifyMatchResult(cached, []);

            var lazy = _inFlightResolves.GetOrAdd(key, _ => new Lazy<Task<SpotifyMatchResult>>(
                () => ResolveRemoteAsync(key, track),
                LazyThreadSafetyMode.ExecutionAndPublication));

            try
            {
                return await lazy.Value.ConfigureAwait(false);
            }
            finally
            {
                _inFlightResolves.TryRemove(new KeyValuePair<string, Lazy<Task<SpotifyMatchResult>>>(key, lazy));
            }
        }

        private void CacheResolvedTrack(string key, SpotifyTrackInfo resolved)
        {
            if (_resolvedCache.Count >= MaxCacheEntries)
                TrimDictionary(_resolvedCache);

            _resolvedCache[key] = resolved;
        }

        private async Task<SpotifyMatchResult> ResolveRemoteAsync(string key, LavalinkTrack track)
        {
            var (artistHint, songTitle, cleanAuthor) = ParseTrackParts(track.Title, track.Author);

            if (string.IsNullOrWhiteSpace(songTitle))
                return new SpotifyMatchResult(null, []);

            var primaryQuery = !string.IsNullOrWhiteSpace(artistHint)
                && !songTitle.Contains(artistHint, StringComparison.OrdinalIgnoreCase)
                ? $"{artistHint} {songTitle}"
                : songTitle;

            var collected = await SearchCandidatesAsync(primaryQuery, 5).ConfigureAwait(false);

            if (collected.Count == 0 && primaryQuery != songTitle)
                collected = await SearchCandidatesAsync(songTitle, 5).ConfigureAwait(false);

            if (collected.Count == 0)
                return new SpotifyMatchResult(null, []);

            var ranked = collected
                .GroupBy(c => c.Id, StringComparer.Ordinal)
                .Select(g => g.First())
                .Select(candidate => (Candidate: candidate, Eval: ScoreCandidate(track, artistHint, cleanAuthor, songTitle, candidate)))
                .OrderByDescending(x => x.Eval.TotalScore)
                .Take(5)
                .ToArray();

            var top = ranked[0];
            var sameSongSecond = ranked.Length > 1
                && NormalizeJoined(ranked[0].Candidate.Title) == NormalizeJoined(ranked[1].Candidate.Title)
                && NormalizeJoined(ranked[0].Candidate.Author) == NormalizeJoined(ranked[1].Candidate.Author);

            var confident = top.Eval.TotalScore >= 65
                && top.Eval.TitleScore >= 35
                && (top.Eval.ArtistScore >= 20 || string.IsNullOrWhiteSpace(artistHint))
                && top.Eval.VersionDelta >= 0
                && (ranked.Length == 1 || sameSongSecond || top.Eval.TotalScore >= 82 || top.Eval.TotalScore - ranked[1].Eval.TotalScore >= 12);

            if (confident)
            {
                Interlocked.Increment(ref _autoMatches);
                CacheResolvedTrack(key, top.Candidate);
                return new SpotifyMatchResult(top.Candidate, []);
            }

            Interlocked.Increment(ref _choicePrompts);
            return new SpotifyMatchResult(null, ranked.Select(x => x.Candidate).ToArray());
        }

        private async Task<List<SpotifyTrackInfo>> SearchCandidatesAsync(string query, int limit)
        {
            var safeQuery = Truncate(query, MaxSearchQueryLength);
            if (string.IsNullOrWhiteSpace(safeQuery))
                return [];

            var route = $"/v1/search?q={Uri.EscapeDataString(safeQuery)}&type=track&limit={limit}";
            var response = await SendApiAsync(HttpMethod.Get, route).ConfigureAwait(false);

            if (!response.Ok)
                throw new InvalidOperationException($"search {response.Error}: {ExtractError(response.Body)}");

            if (JsonNode.Parse(response.Body)?["tracks"]?["items"] is not JsonArray { Count: > 0 } items)
                return [];

            var list = new List<SpotifyTrackInfo>(items.Count);
            foreach (var item in items)
            {
                var id = item?["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                var title = item["name"]?.GetValue<string>() ?? safeQuery;
                var author = item["artists"] is JsonArray { Count: > 0 } artists
                    ? string.Join(", ", artists.Select(a => a?["name"]?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)))
                    : "";
                var trackUrl = item["external_urls"]?["spotify"]?.GetValue<string>() ?? $"https://open.spotify.com/track/{id}";
                var durationMs = item["duration_ms"]?.GetValue<int>() ?? 0;

                list.Add(new SpotifyTrackInfo(id, title, author, trackUrl, durationMs));
            }

            return list;
        }

        private readonly record struct CandidateScore(int TotalScore, int TitleScore, int ArtistScore, int VersionDelta);

        private static readonly string[] VersionTags =
        [
            "remix", "slowed", "sped up", "nightcore", "instrumental", "karaoke", "8d", "acoustic", "live", "reverb", "cover", "mashup", "acapella"
        ];

        private static CandidateScore ScoreCandidate(
            LavalinkTrack source,
            string artistHint,
            string cleanAuthor,
            string songTitle,
            SpotifyTrackInfo candidate)
        {
            var srcTitle = NormalizeJoined(songTitle);
            var candTitle = NormalizeJoined(candidate.Title);
            var titleScore = ScoreTextSimilarity(srcTitle, candTitle, maxExact: 50, maxContain: 35, maxOverlap: 40);

            var candAuthor = NormalizeJoined(candidate.Author);
            var hintScore = ScoreTextSimilarity(NormalizeJoined(artistHint), candAuthor, maxExact: 35, maxContain: 30, maxOverlap: 22);
            var channelScore = ScoreTextSimilarity(NormalizeJoined(cleanAuthor), candAuthor, maxExact: 35, maxContain: 28, maxOverlap: 20);
            var artistScore = Math.Max(hintScore, channelScore);

            var durationScore = 0;
            if (source.Duration > TimeSpan.Zero && candidate.DurationMs > 0)
            {
                var diffSeconds = Math.Abs(source.Duration.TotalSeconds - candidate.DurationMs / 1000.0);
                durationScore = diffSeconds switch
                {
                    <= 3 => 20,
                    <= 8 => 12,
                    <= 15 => 4,
                    <= 30 => -5,
                    <= 60 => -18,
                    _ => -30
                };
            }

            var rawLower = (source.Title ?? string.Empty).ToLowerInvariant();
            var candLower = (candidate.Title ?? string.Empty).ToLowerInvariant();
            var versionDelta = 0;
            foreach (var tag in VersionTags)
            {
                if (rawLower.Contains(tag, StringComparison.Ordinal) != candLower.Contains(tag, StringComparison.Ordinal))
                {
                    versionDelta = -30;
                    break;
                }
            }

            return new CandidateScore(titleScore + artistScore + durationScore + versionDelta, titleScore, artistScore, versionDelta);
        }

        private static int ScoreTextSimilarity(string a, string b, int maxExact, int maxContain, int maxOverlap)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return 0;

            if (a == b)
                return maxExact;

            if (a.Length >= 4 && b.Length >= 4 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)))
                return maxContain;

            var ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            if (ta.Count == 0 || tb.Count == 0)
                return 0;

            var intersect = ta.Count(tb.Contains);
            if (intersect == 0)
                return 0;

            var union = ta.Count + tb.Count - intersect;
            return (int)Math.Round(maxOverlap * ((double)intersect / union));
        }

        private static (string ArtistHint, string SongTitle, string CleanAuthor) ParseTrackParts(string rawTitle, string rawAuthor)
        {
            var title = CleanTitle(rawTitle);
            var author = CleanAuthor(rawAuthor);
            var hint = author;

            foreach (var sep in (ReadOnlySpan<string>)[" - ", " – ", " — "])
            {
                var idx = title.IndexOf(sep, StringComparison.Ordinal);
                if (idx <= 0)
                    continue;

                var left = title[..idx].Trim();
                var right = title[(idx + sep.Length)..].Trim();
                if (!string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right))
                {
                    hint = left;
                    title = right;
                    break;
                }
            }

            return (hint, title, author);
        }

        private static string NormalizeJoined(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var stripped = FeatTagRegex().Replace(value, " ");
            var sb = new StringBuilder(stripped.Length);
            var prevSpace = true;

            foreach (var ch in stripped)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    prevSpace = false;
                }
                else if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }

            return sb.ToString().Trim();
        }

        private async Task<(string PlaylistId, string PlaylistUrl)> CreatePlaylistAsync(ulong userId, string displayName)
        {
            var safeName = Truncate(CollapseSpaces(displayName), 40);
            if (string.IsNullOrWhiteSpace(safeName))
                safeName = userId.ToString();

            var payload = new JsonObject
            {
                ["name"] = $"sbln ❤️ {safeName}",
                ["description"] = "Auto-generated by Audio8",
                ["public"] = true
            };

            var response = await SendApiAsync(HttpMethod.Post, "/v1/me/playlists", payload).ConfigureAwait(false);
            if (!response.Ok)
                throw new InvalidOperationException($"create playlist {response.Error}: {ExtractError(response.Body)}");

            var node = JsonNode.Parse(response.Body);
            var id = node?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id))
                throw new InvalidOperationException("Spotify не вернул ID плейлиста");

            var url = node?["external_urls"]?["spotify"]?.GetValue<string>() ?? $"https://open.spotify.com/playlist/{id}";
            await _db.UpsertSpotifyPlaylistAsync(userId, id, url).ConfigureAwait(false);

            return (id, url);
        }

        private async Task<(string PlaylistId, string PlaylistUrl, bool Recreated)> AddTrackToPlaylistWithRecreateAsync(
            ulong userId,
            string displayName,
            string playlistId,
            string playlistUrl,
            string trackId)
        {
            var payload = new JsonObject
            {
                ["uris"] = new JsonArray($"spotify:track:{trackId}")
            };

            var response = await SendApiAsync(HttpMethod.Post, $"/v1/playlists/{playlistId}/items", payload).ConfigureAwait(false);

            if (response.Status == HttpStatusCode.NotFound)
            {
                var check = await SendApiAsync(HttpMethod.Get, $"/v1/playlists/{playlistId}?fields=id").ConfigureAwait(false);
                if (check.Status != HttpStatusCode.NotFound)
                    throw new InvalidOperationException($"add item {response.Error}: {ExtractError(response.Body)}");

                var recreated = await CreatePlaylistAsync(userId, displayName).ConfigureAwait(false);
                var retry = await SendApiAsync(HttpMethod.Post, $"/v1/playlists/{recreated.PlaylistId}/items", payload).ConfigureAwait(false);

                if (!retry.Ok)
                    throw new InvalidOperationException($"add item {retry.Error}: {ExtractError(retry.Body)}");

                await _db.DeleteAllSpotifyLikesForUserAsync(userId).ConfigureAwait(false);
                return (recreated.PlaylistId, recreated.PlaylistUrl, true);
            }

            if (!response.Ok)
                throw new InvalidOperationException($"add item {response.Error}: {ExtractError(response.Body)}");

            return (playlistId, playlistUrl, false);
        }

        private async Task RemoveTrackFromPlaylistAsync(string playlistId, string trackId)
        {
            var payload = new JsonObject
            {
                ["items"] = new JsonArray
                {
                    new JsonObject { ["uri"] = $"spotify:track:{trackId}" }
                }
            };

            var response = await SendApiAsync(HttpMethod.Delete, $"/v1/playlists/{playlistId}/items", payload).ConfigureAwait(false);

            if (response.Ok || response.Status == HttpStatusCode.NotFound)
                return;

            throw new InvalidOperationException($"remove item {response.Error}: {ExtractError(response.Body)}");
        }

        private async Task<CommonUtils.Web.ApiResponse> SendApiAsync(HttpMethod method, string route, JsonNode jsonBody = null)
        {
            string failedToken = null;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var limitedUntil = new DateTimeOffset(Interlocked.Read(ref _rateLimitedUntilTicks), TimeSpan.Zero);
                var wait = limitedUntil - DateTimeOffset.UtcNow;
                if (wait > MaxInlineRetryAfter)
                    throw new InvalidOperationException("Spotify временно ограничил запросы, попробуй через пару секунд");
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait).ConfigureAwait(false);

                var token = await GetAccessTokenAsync(failedToken).ConfigureAwait(false);

                var response = await CommonUtils.Web.SendAsync(
                    _httpClientFactory,
                    "Spotify",
                    ApiBaseUrl,
                    method,
                    route,
                    RequestTimeout,
                    request =>
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        if (jsonBody is not null)
                            request.Content = new StringContent(jsonBody.ToJsonString(), Encoding.UTF8, "application/json");
                    }).ConfigureAwait(false);

                if (response.Status == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    failedToken = token;
                    continue;
                }

                if (response.Status == HttpStatusCode.TooManyRequests)
                {
                    var retryAfter = response.RetryAfter ?? MaxInlineRetryAfter;
                    var nextUntil = DateTimeOffset.UtcNow.Add(retryAfter).UtcTicks;
                    Interlocked.Exchange(ref _rateLimitedUntilTicks, nextUntil);

                    if (attempt == 0 && retryAfter <= MaxInlineRetryAfter)
                    {
                        if (retryAfter > TimeSpan.Zero)
                            await Task.Delay(retryAfter).ConfigureAwait(false);
                        continue;
                    }
                }

                return response;
            }

            throw new InvalidOperationException("Spotify отклонил авторизацию");
        }

        private async Task<string> GetAccessTokenAsync(string failedToken = null)
        {
            await _tokenGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_refreshTokenLoaded)
                {
                    try
                    {
                        var stored = await _db.GetSpotifyStateAsync(RefreshTokenStateKey).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(stored))
                            _refreshToken = stored.Trim();
                    }
                    catch (DbException ex)
                    {
                        await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Не прочитал refresh_token из БД: {ex.Message}").ConfigureAwait(false);
                    }

                    _refreshTokenLoaded = true;
                }

                if (!string.IsNullOrEmpty(_accessToken)
                    && DateTimeOffset.UtcNow < _expiresAtUtc
                    && (failedToken is null || !string.Equals(_accessToken, failedToken, StringComparison.Ordinal)))
                {
                    return _accessToken;
                }

                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    $"{Global.Vars.Cfg.spotifyClientId.Trim()}:{Global.Vars.Cfg.spotifyClientSecret.Trim()}"));

                var response = await CommonUtils.Web.SendAsync(
                    _httpClientFactory,
                    "SpotifyAuth",
                    AuthBaseUrl,
                    HttpMethod.Post,
                    "/api/token",
                    RequestTimeout,
                    request =>
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                        request.Content = new FormUrlEncodedContent(
                        [
                            new KeyValuePair<string, string>("grant_type", "refresh_token"),
                            new KeyValuePair<string, string>("refresh_token", _refreshToken.Trim())
                        ]);
                    }).ConfigureAwait(false);

                if (!response.Ok)
                    throw new InvalidOperationException($"token {response.Error}: {ExtractError(response.Body)}");

                var node = JsonNode.Parse(response.Body);
                var accessToken = node?["access_token"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(accessToken))
                    throw new InvalidOperationException("Spotify не вернул access_token");

                var expiresIn = node?["expires_in"]?.GetValue<int>() ?? 3600;
                _accessToken = accessToken;
                _expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 60));

                var rotatedRefresh = node?["refresh_token"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(rotatedRefresh) && rotatedRefresh != _refreshToken)
                {
                    _refreshToken = rotatedRefresh;
                    try
                    {
                        await _db.SetSpotifyStateAsync(RefreshTokenStateKey, rotatedRefresh).ConfigureAwait(false);
                        await LoggingService.LogInformationAsync(Audio8Constants.LogSource, "Spotify обновил refresh_token, сохранил в БД").ConfigureAwait(false);
                    }
                    catch (DbException ex)
                    {
                        await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Spotify обновил refresh_token, но сохранить в БД не удалось: {ex.Message}").ConfigureAwait(false);
                    }
                }

                return _accessToken;
            }
            finally
            {
                _tokenGate.Release();
            }
        }

        private static string TryExtractSpotifyId(LavalinkTrack track)
        {
            if (track is null || !string.Equals(track.SourceName, "spotify", StringComparison.OrdinalIgnoreCase))
                return null;

            if (!string.IsNullOrWhiteSpace(track.Identifier) && SpotifyIdRegex().IsMatch(track.Identifier.Trim()))
                return track.Identifier.Trim();

            if (track.Uri is not null && SpotifyTrackUrlRegex().Match(track.Uri.ToString()) is { Success: true } match)
                return match.Groups[1].Value;

            return null;
        }

        private static string CleanTitle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            return CollapseSpaces(NoiseTagRegex().Replace(raw, string.Empty));
        }

        private static string CleanAuthor(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var clean = raw.Trim();
            if (clean.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
                clean = clean[..^" - Topic".Length];

            return CollapseSpaces(clean);
        }

        private static string ExtractError(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return "пустой ответ";

            try
            {
                var node = JsonNode.Parse(body);
                if (node?["error"] is JsonObject errObj)
                    return errObj["message"]?.GetValue<string>() ?? Truncate(body, 120);

                return node?["error_description"]?.GetValue<string>()
                    ?? node?["error"]?.ToString()
                    ?? Truncate(body, 120);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return Truncate(body, 120);
            }
        }

        public void Dispose()
        {
            _disposed = true;
        }
    }
}
