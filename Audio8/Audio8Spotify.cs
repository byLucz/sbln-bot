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

namespace sblngavnav6.Audio8
{
    internal sealed record SpotifyTrackInfo(string Id, string Title, string Author, string Url);

    internal sealed record SpotifyLikeOutcome(
        bool Ok,
        bool AddedToPlaylist,
        bool IsNewPlaylist,
        SpotifyTrackInfo Track,
        string PlaylistUrl,
        int LikeCount,
        string Error)
    {
        public static SpotifyLikeOutcome Added(SpotifyTrackInfo track, string playlistUrl, bool isNew, int likeCount) =>
            new(true, true, isNew, track, playlistUrl, likeCount, null);

        public static SpotifyLikeOutcome Removed(SpotifyTrackInfo track, string playlistUrl, int likeCount) =>
            new(true, false, false, track, playlistUrl, likeCount, null);

        public static SpotifyLikeOutcome Failed(string error) =>
            new(false, false, false, null, null, 0, error);
    }

    internal sealed partial class Audio8SpotifyService : IDisposable
    {
        private const string TokenUrl = "https://accounts.spotify.com/api/token";
        private const string ApiBase = "https://api.spotify.com/v1";
        private const int MaxCacheEntries = 500;

        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        [GeneratedRegex(@"\s*[\(\[](?:official\s+(?:music\s+)?(?:video|audio)|lyrics?|lyric\s+video|audio|hd|4k|visualizer|live|mv|explicit|clean)[^\)\]]*[\)\]]", RegexOptions.IgnoreCase)]
        private static partial Regex NoiseTagRegex();

        [GeneratedRegex(@"/track/([A-Za-z0-9]{22})")]
        private static partial Regex SpotifyTrackUrlRegex();

        [GeneratedRegex(@"^[A-Za-z0-9]{22}$")]
        private static partial Regex SpotifyIdRegex();

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly Audio8Db _db;
        private readonly SemaphoreSlim _tokenGate = new(1, 1);
        private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _userGates = new();
        private readonly ConcurrentDictionary<string, SpotifyTrackInfo> _resolvedCache = new(StringComparer.Ordinal);

        private string _accessToken;
        private DateTimeOffset _expiresAtUtc;
        private string _refreshToken = Global.Vars.Cfg.spotifyRefreshToken;
        private bool _disposed;

        public Audio8SpotifyService(IHttpClientFactory httpClientFactory, Audio8Db db)
        {
            _httpClientFactory = httpClientFactory;
            _db = db;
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

            return await _db.CountSpotifyLikesForTrackAsync(spotifyId, sourceKey).ConfigureAwait(false);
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
            if (!Configured)
                return SpotifyLikeOutcome.Failed("лайки Spotify не настроены");

            if (!SupportsTrack(track))
                return SpotifyLikeOutcome.Failed("такой трек нельзя добавить в Spotify");

            var userGate = _userGates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
            await userGate.WaitAsync().ConfigureAwait(false);

            try
            {
                var resolved = await ResolveTrackAsync(track).ConfigureAwait(false);
                if (resolved is null)
                    return SpotifyLikeOutcome.Failed("не нашёл этот трек в Spotify");

                var sourceKey = Audio8Service.TrackKey(track);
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
                    return SpotifyLikeOutcome.Removed(resolved, playlistUrl, countAfterRemove);
                }

                var added = await AddTrackToPlaylistWithRecreateAsync(userId, displayName, playlistId, playlistUrl, resolved.Id).ConfigureAwait(false);
                playlistId = added.PlaylistId;
                playlistUrl = added.PlaylistUrl;
                if (added.Recreated)
                    isNew = true;

                await _db.AddSpotifyLikeAsync(userId, resolved.Id, sourceKey, resolved.Title, resolved.Author).ConfigureAwait(false);
                var countAfterAdd = await _db.CountSpotifyLikesForTrackAsync(resolved.Id, sourceKey).ConfigureAwait(false);

                return SpotifyLikeOutcome.Added(resolved, playlistUrl, isNew, countAfterAdd);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or DbException)
            {
                await LoggingService.LogWarningAsync(Audio8Constants.LogSource, $"Spotify лайк не сработал u={userId}: {ex.Message}").ConfigureAwait(false);
                return SpotifyLikeOutcome.Failed($"Spotify отказал: {CommonUtils.Text.Truncate(ex.Message, 140)}");
            }
            finally
            {
                userGate.Release();
            }
        }

        private async Task<SpotifyTrackInfo> ResolveTrackAsync(LavalinkTrack track)
        {
            if (TryExtractSpotifyId(track) is { } directId)
            {
                return new SpotifyTrackInfo(
                    directId,
                    string.IsNullOrWhiteSpace(track.Title) ? "Track" : track.Title.Trim(),
                    string.IsNullOrWhiteSpace(track.Author) ? "Unknown" : track.Author.Trim(),
                    $"https://open.spotify.com/track/{directId}");
            }

            var key = Audio8Service.TrackKey(track);
            if (_resolvedCache.TryGetValue(key, out var cached))
                return cached;

            var cleanTitle = CleanTitle(track.Title);
            var cleanAuthor = CleanAuthor(track.Author);

            if (string.IsNullOrWhiteSpace(cleanTitle))
                return null;

            SpotifyTrackInfo found = null;

            if (!string.IsNullOrWhiteSpace(cleanAuthor) && !cleanTitle.Contains(cleanAuthor, StringComparison.OrdinalIgnoreCase))
                found = await SearchTrackAsync($"{cleanTitle} {cleanAuthor}").ConfigureAwait(false);

            found ??= await SearchTrackAsync(cleanTitle).ConfigureAwait(false);

            if (found is not null)
            {
                if (_resolvedCache.Count >= MaxCacheEntries)
                    _resolvedCache.Clear();

                _resolvedCache[key] = found;
            }

            return found;
        }

        private async Task<SpotifyTrackInfo> SearchTrackAsync(string query)
        {
            var url = $"{ApiBase}/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
            var (status, body) = await SendApiAsync(HttpMethod.Get, url).ConfigureAwait(false);

            if (status != HttpStatusCode.OK)
                throw new InvalidOperationException($"search HTTP {(int)status}");

            var item = JsonNode.Parse(body)?["tracks"]?["items"]?[0];
            var id = item?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id))
                return null;

            var title = item["name"]?.GetValue<string>() ?? query;
            var author = item["artists"]?[0]?["name"]?.GetValue<string>() ?? "";
            var trackUrl = item["external_urls"]?["spotify"]?.GetValue<string>() ?? $"https://open.spotify.com/track/{id}";

            return new SpotifyTrackInfo(id, title, author, trackUrl);
        }

        private async Task<(string PlaylistId, string PlaylistUrl)> CreatePlaylistAsync(ulong userId, string displayName)
        {
            var safeName = CommonUtils.Text.Truncate(CommonUtils.Text.CollapseSpaces(displayName), 40);
            if (string.IsNullOrWhiteSpace(safeName))
                safeName = userId.ToString();

            var payload = new JsonObject
            {
                ["name"] = $"sbln ❤️ {safeName}",
                ["description"] = "Лайкнутые треки из Discord (sbln Audio8)",
                ["public"] = true
            };

            var (status, body) = await SendApiAsync(HttpMethod.Post, $"{ApiBase}/me/playlists", payload).ConfigureAwait(false);
            if (status is not (HttpStatusCode.OK or HttpStatusCode.Created))
                throw new InvalidOperationException($"create playlist HTTP {(int)status}: {ExtractError(body)}");

            var node = JsonNode.Parse(body);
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

            var (status, body) = await SendApiAsync(HttpMethod.Post, $"{ApiBase}/playlists/{playlistId}/items", payload).ConfigureAwait(false);

            if (status == HttpStatusCode.NotFound)
            {
                var recreated = await CreatePlaylistAsync(userId, displayName).ConfigureAwait(false);
                var retry = await SendApiAsync(HttpMethod.Post, $"{ApiBase}/playlists/{recreated.PlaylistId}/items", payload).ConfigureAwait(false);

                if (retry.Status is not (HttpStatusCode.OK or HttpStatusCode.Created))
                    throw new InvalidOperationException($"add item HTTP {(int)retry.Status}: {ExtractError(retry.Body)}");

                return (recreated.PlaylistId, recreated.PlaylistUrl, true);
            }

            if (status is not (HttpStatusCode.OK or HttpStatusCode.Created))
                throw new InvalidOperationException($"add item HTTP {(int)status}: {ExtractError(body)}");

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

            var (status, body) = await SendApiAsync(HttpMethod.Delete, $"{ApiBase}/playlists/{playlistId}/items", payload).ConfigureAwait(false);

            if (status is HttpStatusCode.OK or HttpStatusCode.NoContent or HttpStatusCode.NotFound)
                return;

            throw new InvalidOperationException($"remove item HTTP {(int)status}: {ExtractError(body)}");
        }

        private async Task<(HttpStatusCode Status, string Body)> SendApiAsync(HttpMethod method, string url, JsonNode jsonBody = null)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = await GetAccessTokenAsync(forceRefresh: attempt > 0).ConfigureAwait(false);

                using var client = _httpClientFactory.CreateClient();
                client.Timeout = RequestTimeout;

                using var request = new HttpRequestMessage(method, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                if (jsonBody is not null)
                    request.Content = new StringContent(jsonBody.ToJsonString(), Encoding.UTF8, "application/json");

                using var response = await client.SendAsync(request).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                    continue;

                return (response.StatusCode, body);
            }

            throw new InvalidOperationException("Spotify отклонил авторизацию");
        }

        private async Task<string> GetAccessTokenAsync(bool forceRefresh = false)
        {
            await _tokenGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!forceRefresh && !string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _expiresAtUtc)
                    return _accessToken;

                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    $"{Global.Vars.Cfg.spotifyClientId.Trim()}:{Global.Vars.Cfg.spotifyClientSecret.Trim()}"));

                using var client = _httpClientFactory.CreateClient();
                client.Timeout = RequestTimeout;

                using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                request.Content = new FormUrlEncodedContent(
                [
                    new KeyValuePair<string, string>("grant_type", "refresh_token"),
                    new KeyValuePair<string, string>("refresh_token", _refreshToken.Trim())
                ]);

                using var response = await client.SendAsync(request).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"token HTTP {(int)response.StatusCode}: {ExtractError(body)}");

                var node = JsonNode.Parse(body);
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
                    await LoggingService.LogWarningAsync(Audio8Constants.LogSource, "Spotify обновил refresh_token в памяти").ConfigureAwait(false);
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

            return CommonUtils.Text.CollapseSpaces(NoiseTagRegex().Replace(raw, string.Empty));
        }

        private static string CleanAuthor(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var clean = raw.Trim();
            if (clean.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
                clean = clean[..^" - Topic".Length];

            return CommonUtils.Text.CollapseSpaces(clean);
        }

        private static string ExtractError(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return "пустой ответ";

            try
            {
                var node = JsonNode.Parse(body);
                return node?["error"]?["message"]?.GetValue<string>()
                    ?? node?["error_description"]?.GetValue<string>()
                    ?? node?["error"]?.ToString()
                    ?? CommonUtils.Text.Truncate(body, 120);
            }
            catch (JsonException)
            {
                return CommonUtils.Text.Truncate(body, 120);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _tokenGate.Dispose();
            foreach (var gate in _userGates.Values)
                gate.Dispose();
        }
    }
}
