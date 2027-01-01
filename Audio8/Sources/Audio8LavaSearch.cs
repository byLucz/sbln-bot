using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    internal sealed record Audio8LavaSearchItem(
        string Kind,
        string Title,
        string Subtitle,
        string Url,
        long DurationMs);

    internal sealed record Audio8LavaSearchResult(
        bool PluginAvailable,
        string SourceLabel,
        List<Audio8LavaSearchItem> Tracks,
        List<Audio8LavaSearchItem> Albums,
        List<Audio8LavaSearchItem> Playlists,
        List<Audio8LavaSearchItem> Artists,
        List<string> Texts)
    {
        public bool HasAny => Tracks.Count > 0 || Albums.Count > 0 || Playlists.Count > 0 || Artists.Count > 0;

        public static Audio8LavaSearchResult Unavailable() =>
            new(false, "", [], [], [], [], []);

        public static Audio8LavaSearchResult Empty(string sourceLabel) =>
            new(true, sourceLabel, [], [], [], [], []);
    }

    internal sealed partial class Audio8LavaSearchService
    {
        private const int MaxItemsPerTab = 5;
        private const int MaxSoundCloudTracks = 10;
        private const int MaxAutocompleteChoices = 15;
        private const int MaxCacheEntries = 256;
        private const int MaxThrottleEntries = 512;
        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan AutocompleteTimeout = TimeSpan.FromMilliseconds(2200);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan UserThrottle = TimeSpan.FromMilliseconds(700);

        [GeneratedRegex(@"^\s*(?:эпл|ам|apple)\s+", RegexOptions.IgnoreCase)]
        private static partial Regex ApplePrefixRegex();

        [GeneratedRegex(@"^\s*(?:споти|спотик)\s+", RegexOptions.IgnoreCase)]
        private static partial Regex SpotifyPrefixRegex();

        [GeneratedRegex(@"^\s*(?:склауд|саундклауд)\s+", RegexOptions.IgnoreCase)]
        private static partial Regex SoundCloudPrefixRegex();

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ConcurrentDictionary<string, (IReadOnlyList<(string Name, string Value)> Choices, DateTimeOffset At)> _autocompleteCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastUserQuery = new();

        public Audio8LavaSearchService(IHttpClientFactory httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
        }

        public async Task<Audio8LavaSearchResult> SearchAsync(
            string rawQuery,
            string guildDefaultPrefix,
            string types = "track,album,playlist,artist",
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            var (term, prefixes) = ResolvePlan(rawQuery, guildDefaultPrefix);
            if (string.IsNullOrWhiteSpace(term))
                return Audio8LavaSearchResult.Empty("");

            var baseUrl = $"http://{Global.Vars.Cfg.lavaHost}:{Global.Vars.Cfg.lavaPort}";
            return await SearchCoreAsync(baseUrl, Global.Vars.Cfg.lavaPass, term, prefixes, types, timeout ?? DefaultTimeout, cancellationToken)
                .ConfigureAwait(false);
        }

        internal async Task<Audio8LavaSearchResult> SearchCoreAsync(
            string baseUrl,
            string password,
            string term,
            IReadOnlyList<string> prefixes,
            string types,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            try
            {
                using var client = _httpClientFactory.CreateClient();
                Audio8LavaSearchResult lastEmpty = null;

                foreach (var prefix in prefixes)
                {
                    var label = Audio8Query.DisplayName(prefix);
                    var fullQuery = prefix + term;
                    var url = $"{baseUrl.TrimEnd('/')}/v4/loadsearch?query={Uri.EscapeDataString(fullQuery)}&types={Uri.EscapeDataString(types)}";

                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (!string.IsNullOrWhiteSpace(password))
                        request.Headers.TryAddWithoutValidation("Authorization", password);

                    using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NotFound)
                        return Audio8LavaSearchResult.Unavailable();

                    if (response.StatusCode == HttpStatusCode.NoContent)
                    {
                        lastEmpty = Audio8LavaSearchResult.Empty(label);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        await LoggingService.LogWarningAsync(LogSource, $"LavaSearch {label} ответ {(int)response.StatusCode}").ConfigureAwait(false);
                        lastEmpty = Audio8LavaSearchResult.Empty(label);
                        continue;
                    }

                    var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        lastEmpty = Audio8LavaSearchResult.Empty(label);
                        continue;
                    }

                    var parsed = ParseResponse(body, label);
                    if (parsed.HasAny || parsed.Texts.Count > 0)
                        return parsed;

                    lastEmpty = parsed;
                }

                return lastEmpty ?? Audio8LavaSearchResult.Empty("");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Audio8LavaSearchResult.Empty("");
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                await LoggingService.LogWarningAsync(LogSource, $"LavaSearch сбой: {ex.Message}").ConfigureAwait(false);
                return Audio8LavaSearchResult.Empty("");
            }
        }

        public async Task<IReadOnlyList<(string Name, string Value)>> AutocompleteAsync(
            string rawQuery,
            string guildDefaultPrefix,
            ulong userId = 0,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(rawQuery))
                return [];

            var trimmed = rawQuery.Trim();
            if (trimmed.Length < 2 || Uri.TryCreate(trimmed, UriKind.Absolute, out _))
                return [];

            var route = ResolveAutocompleteRoute(trimmed, guildDefaultPrefix);
            if (string.IsNullOrWhiteSpace(route.Term) || route.Term.Length < 2)
                return [];

            var cacheKey = $"{route.Mode}|{route.Term}";
            var now = DateTimeOffset.UtcNow;
            if (_autocompleteCache.TryGetValue(cacheKey, out var cached) && now - cached.At < CacheTtl)
                return cached.Choices;

            if (!TryAcquireUserThrottle(userId, now))
                return [];

            var baseUrl = $"http://{Global.Vars.Cfg.lavaHost}:{Global.Vars.Cfg.lavaPort}";
            var password = Global.Vars.Cfg.lavaPass;
            IReadOnlyList<(string Name, string Value)> choices = [];

            if (route.Mode == "sc")
            {
                if (route.Term.Length < 3)
                    return [];

                var scResult = await SearchSoundCloudCoreAsync(baseUrl, password, route.Term, AutocompleteTimeout, cancellationToken)
                    .ConfigureAwait(false);
                choices = BuildAutocompleteChoices(scResult);
            }
            else
            {
                var result = await SearchCoreAsync(
                    baseUrl,
                    password,
                    route.Term,
                    route.LavaSearchPrefixes,
                    "track,album,playlist,text",
                    AutocompleteTimeout,
                    cancellationToken).ConfigureAwait(false);

                if (result.PluginAvailable && (result.HasAny || result.Texts.Count > 0))
                    choices = BuildAutocompleteChoices(result);
                else if (route.AllowSoundCloudFallback && route.Term.Length >= 3)
                {
                    var scResult = await SearchSoundCloudCoreAsync(baseUrl, password, route.Term, AutocompleteTimeout, cancellationToken)
                        .ConfigureAwait(false);
                    choices = BuildAutocompleteChoices(scResult);
                }
            }

            if (choices.Count > 0)
                SetCachedChoices(cacheKey, choices, now);

            return choices;
        }

        internal bool TryAcquireUserThrottle(ulong userId, DateTimeOffset now)
        {
            if (userId == 0)
                return true;

            if (_lastUserQuery.TryGetValue(userId, out var prev) && now - prev < UserThrottle)
                return false;

            if (_lastUserQuery.Count >= MaxThrottleEntries)
            {
                foreach (var key in _lastUserQuery.Keys.Take(Math.Max(1, _lastUserQuery.Count / 2)))
                    _lastUserQuery.TryRemove(key, out _);
            }

            _lastUserQuery[userId] = now;
            return true;
        }

        private void SetCachedChoices(string key, IReadOnlyList<(string Name, string Value)> choices, DateTimeOffset now)
        {
            if (_autocompleteCache.Count >= MaxCacheEntries)
            {
                foreach (var oldKey in _autocompleteCache.Keys.Take(Math.Max(1, _autocompleteCache.Count / 2)))
                    _autocompleteCache.TryRemove(oldKey, out _);
            }

            _autocompleteCache[key] = (choices, now);
        }

        internal static (string Mode, string Term, string[] LavaSearchPrefixes, bool AllowSoundCloudFallback) ResolveAutocompleteRoute(
            string rawQuery,
            string guildDefaultPrefix)
        {
            var query = rawQuery?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(query))
                return ("", "", [], false);

            if (query.StartsWith(Prefixes.SoundCloud, StringComparison.OrdinalIgnoreCase))
                return ("sc", query[Prefixes.SoundCloud.Length..].Trim(), [], false);

            if (SoundCloudPrefixRegex().IsMatch(query))
                return ("sc", SoundCloudPrefixRegex().Replace(query, string.Empty).Trim(), [], false);

            if (query.StartsWith(Prefixes.AppleMusic, StringComparison.OrdinalIgnoreCase))
                return ("ls", query[Prefixes.AppleMusic.Length..].Trim(), [Prefixes.AppleMusic], false);

            if (query.StartsWith(Prefixes.Spotify, StringComparison.OrdinalIgnoreCase))
                return ("ls", query[Prefixes.Spotify.Length..].Trim(), [Prefixes.Spotify], false);

            if (ApplePrefixRegex().IsMatch(query))
                return ("ls", ApplePrefixRegex().Replace(query, string.Empty).Trim(), [Prefixes.AppleMusic], false);

            if (SpotifyPrefixRegex().IsMatch(query))
                return ("ls", SpotifyPrefixRegex().Replace(query, string.Empty).Trim(), [Prefixes.Spotify], false);

            if (guildDefaultPrefix == Prefixes.SoundCloud)
                return ("sc", Audio8Query.HasKnownPrefix(query) ? Audio8Query.StripPrefix(query) : query, [], false);

            var (term, prefixes) = ResolvePlan(query, guildDefaultPrefix);
            return ("ls", term, prefixes, true);
        }

        internal async Task<Audio8LavaSearchResult> SearchSoundCloudCoreAsync(
            string baseUrl,
            string password,
            string term,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            try
            {
                using var client = _httpClientFactory.CreateClient();
                var identifier = Prefixes.SoundCloud + term;
                var url = $"{baseUrl.TrimEnd('/')}/v4/loadtracks?identifier={Uri.EscapeDataString(identifier)}";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(password))
                    request.Headers.TryAddWithoutValidation("Authorization", password);

                using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NoContent)
                    return Audio8LavaSearchResult.Empty("SoundCloud");

                var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return ParseSoundCloudTracks(body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Audio8LavaSearchResult.Empty("SoundCloud");
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                await LoggingService.LogWarningAsync(LogSource, $"SoundCloud автокомплит сбой: {ex.Message}").ConfigureAwait(false);
                return Audio8LavaSearchResult.Empty("SoundCloud");
            }
        }

        internal static Audio8LavaSearchResult ParseSoundCloudTracks(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return Audio8LavaSearchResult.Empty("SoundCloud");

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Audio8LavaSearchResult.Empty("SoundCloud");

            var loadType = GetString(root, "loadType");
            if (!string.Equals(loadType, "search", StringComparison.OrdinalIgnoreCase)
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
                return Audio8LavaSearchResult.Empty("SoundCloud");

            var tracks = new List<Audio8LavaSearchItem>(MaxSoundCloudTracks);
            foreach (var item in data.EnumerateArray())
            {
                if (tracks.Count >= MaxSoundCloudTracks)
                    break;

                if (!item.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
                    continue;

                var title = GetString(info, "title");
                var author = GetString(info, "author");
                var uri = GetString(info, "uri");
                var length = info.TryGetProperty("length", out var lenEl) && lenEl.TryGetInt64(out var ms) ? ms : 0L;

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(uri))
                    continue;

                tracks.Add(new Audio8LavaSearchItem(
                    "track",
                    CleanTrackTitle(title) is { Length: > 0 } ct ? ct : title,
                    CleanTrackAuthor(author),
                    uri,
                    length));
            }

            return new Audio8LavaSearchResult(true, "SoundCloud", tracks, [], [], [], []);
        }

        internal static IReadOnlyList<(string Name, string Value)> BuildAutocompleteChoices(Audio8LavaSearchResult result)
        {
            var choices = new List<(string Name, string Value)>(MaxAutocompleteChoices);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddItem(Audio8LavaSearchItem item, string icon)
            {
                if (choices.Count >= MaxAutocompleteChoices)
                    return;

                var labelBase = string.IsNullOrWhiteSpace(item.Subtitle)
                    ? item.Title
                    : $"{item.Subtitle} - {item.Title}";
                var name = Truncate($"{icon} {labelBase}", 100);

                string value = null;
                if (!string.IsNullOrWhiteSpace(item.Url) && item.Url.Length <= 100)
                    value = item.Url;
                else
                {
                    var fallback = string.IsNullOrWhiteSpace(item.Subtitle) ? item.Title : $"{item.Subtitle} {item.Title}";
                    value = Truncate(fallback.Trim(), 100);
                }

                if (string.IsNullOrWhiteSpace(value) || !seen.Add(value))
                    return;

                choices.Add((name, value));
            }

            foreach (var track in result.Tracks.Take(6))
                AddItem(track, "🎵");
            foreach (var album in result.Albums.Take(4))
                AddItem(album, "💿");
            foreach (var playlist in result.Playlists.Take(3))
                AddItem(playlist, "📜");
            foreach (var text in result.Texts.Take(4))
            {
                if (choices.Count >= MaxAutocompleteChoices)
                    break;

                var clean = Truncate(text.Trim(), 100);
                if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
                    choices.Add((Truncate($"🔎 {clean}", 100), clean));
            }

            return choices;
        }

        internal static (string Term, string[] Prefixes) ResolvePlan(string rawQuery, string guildDefaultPrefix)
        {
            var query = rawQuery?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(query))
                return ("", []);

            if (query.StartsWith(Prefixes.AppleMusic, StringComparison.OrdinalIgnoreCase))
                return (query[Prefixes.AppleMusic.Length..].Trim(), [Prefixes.AppleMusic]);

            if (query.StartsWith(Prefixes.Spotify, StringComparison.OrdinalIgnoreCase))
                return (query[Prefixes.Spotify.Length..].Trim(), [Prefixes.Spotify]);

            if (ApplePrefixRegex().IsMatch(query))
                return (ApplePrefixRegex().Replace(query, string.Empty).Trim(), [Prefixes.AppleMusic]);

            if (SpotifyPrefixRegex().IsMatch(query))
                return (SpotifyPrefixRegex().Replace(query, string.Empty).Trim(), [Prefixes.Spotify]);

            if (Audio8Query.HasKnownPrefix(query))
                query = Audio8Query.StripPrefix(query);

            var prefixes = guildDefaultPrefix == Prefixes.Spotify
                ? new[] { Prefixes.Spotify, Prefixes.AppleMusic }
                : new[] { Prefixes.AppleMusic, Prefixes.Spotify };

            return (query, prefixes);
        }

        internal static Audio8LavaSearchResult ParseResponse(string json, string sourceLabel)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Audio8LavaSearchResult.Empty(sourceLabel);

            var tracks = ParseTracks(root);
            var albums = ParseContainers(root, "albums", "album");
            var playlists = ParseContainers(root, "playlists", "playlist");
            var artists = ParseContainers(root, "artists", "artist");
            var texts = ParseTexts(root);

            return new Audio8LavaSearchResult(true, sourceLabel, tracks, albums, playlists, artists, texts);
        }

        private static List<Audio8LavaSearchItem> ParseTracks(JsonElement root)
        {
            var list = new List<Audio8LavaSearchItem>(MaxItemsPerTab);
            if (!root.TryGetProperty("tracks", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                if (list.Count >= MaxItemsPerTab)
                    break;

                if (!item.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object)
                    continue;

                var title = GetString(info, "title");
                var author = GetString(info, "author");
                var url = GetString(info, "uri");
                var length = info.TryGetProperty("length", out var lenEl) && lenEl.TryGetInt64(out var ms) ? ms : 0L;

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url))
                    continue;

                list.Add(new Audio8LavaSearchItem("track", CleanTrackTitle(title) is { Length: > 0 } ct ? ct : title, CleanTrackAuthor(author), url, length));
            }

            return list;
        }

        private static List<Audio8LavaSearchItem> ParseContainers(JsonElement root, string property, string kind)
        {
            var list = new List<Audio8LavaSearchItem>(MaxItemsPerTab);
            if (!root.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                if (list.Count >= MaxItemsPerTab)
                    break;

                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var name = GetString(item, "name");
                if (string.IsNullOrWhiteSpace(name) && item.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
                    name = GetString(info, "name");

                string url = null;
                string author = null;
                if (item.TryGetProperty("pluginInfo", out var plugin) && plugin.ValueKind == JsonValueKind.Object)
                {
                    url = GetString(plugin, "url");
                    author = GetString(plugin, "author");
                }

                if (string.IsNullOrWhiteSpace(url) && item.TryGetProperty("uri", out _))
                    url = GetString(item, "uri");

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                    continue;

                list.Add(new Audio8LavaSearchItem(kind, name, author ?? "", url, 0));
            }

            return list;
        }

        private static List<string> ParseTexts(JsonElement root)
        {
            var list = new List<string>(MaxItemsPerTab);
            if (!root.TryGetProperty("texts", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in arr.EnumerateArray())
            {
                if (list.Count >= MaxItemsPerTab)
                    break;

                var text = GetString(item, "text");
                if (!string.IsNullOrWhiteSpace(text))
                    list.Add(text);
            }

            return list;
        }

        private static string GetString(JsonElement obj, string property)
        {
            if (obj.ValueKind == JsonValueKind.Object
                && obj.TryGetProperty(property, out var el)
                && el.ValueKind == JsonValueKind.String)
                return el.GetString();

            return null;
        }
    }
}
