using Lavalink4NET.Rest.Entities.Tracks;
using System.Text;
using System.Text.RegularExpressions;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    public readonly record struct Audio8QueryPlan(
        string Identifier,
        int PlaylistIndex,
        string FallbackIdentifier,
        string SelectedTrackId);

    internal static partial class Audio8Query
    {
        public static readonly (string Prefix, string Name)[] Fallbacks =
        [
            (Prefixes.YouTube, "YouTube"),
            (Prefixes.SoundCloud, "SoundCloud"),
            (Prefixes.Spotify, "Spotify"),
            (Prefixes.AppleMusic, "Apple Music")
        ];

        public static string DisplayName(string prefix) => prefix switch
        {
            Prefixes.Spotify => "Spotify",
            Prefixes.SoundCloud => "SoundCloud",
            Prefixes.AppleMusic => "Apple Music",
            _ => "YouTube"
        };

        public static bool HasKnownPrefix(string query) =>
            query.StartsWith(Prefixes.YouTube, StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith(Prefixes.SoundCloud, StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith(Prefixes.Spotify, StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith(Prefixes.AppleMusic, StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith(Prefixes.Tts, StringComparison.OrdinalIgnoreCase);

        private static bool IsHttpUri(string value, out Uri uri) =>
            Uri.TryCreate(value, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

        private static bool HostMatches(string host, string domain) =>
            host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

        public static string StripPrefix(string query)
        {
            foreach (var (prefix, _) in Fallbacks)
                if (query.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return query[prefix.Length..].Trim();

            return IsHttpUri(query, out _) ? string.Empty : query.Trim();
        }

        public static string SanitizeReserveQuery(string query, bool isUrl)
        {
            if (string.IsNullOrWhiteSpace(query))
                return string.Empty;

            var trimmed = query.Trim();
            if (isUrl)
                return IsAllowedUrl(trimmed) ? trimmed : string.Empty;

            if (trimmed.StartsWith(Prefixes.Tts, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            if (trimmed.StartsWith(Prefixes.SoundCloud, StringComparison.OrdinalIgnoreCase))
            {
                var scRest = SanitizeReserveQuery(trimmed[Prefixes.SoundCloud.Length..], isUrl: false);
                return string.IsNullOrEmpty(scRest) ? string.Empty : Prefixes.SoundCloud + scRest;
            }

            if (HasKnownPrefix(trimmed))
                trimmed = StripPrefix(trimmed);

            var clean = trimmed.TrimStart('-').Trim();
            if (string.IsNullOrWhiteSpace(clean))
                return string.Empty;

            if (Uri.TryCreate(clean, UriKind.Absolute, out var uri))
            {
                if ((uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && IsAllowedUrl(clean))
                    return clean;

                return string.Empty;
            }

            return clean;
        }

        public static (string Name, bool IsUrl) Detect(string query)
        {
            if (query.StartsWith(Prefixes.YouTube, StringComparison.OrdinalIgnoreCase)) return ("YouTube", false);
            if (query.StartsWith(Prefixes.SoundCloud, StringComparison.OrdinalIgnoreCase)) return ("SoundCloud", false);
            if (query.StartsWith(Prefixes.Spotify, StringComparison.OrdinalIgnoreCase)) return ("Spotify", false);
            if (query.StartsWith(Prefixes.AppleMusic, StringComparison.OrdinalIgnoreCase)) return ("Apple Music", false);
            if (query.StartsWith(Prefixes.Tts, StringComparison.OrdinalIgnoreCase)) return ("TTS", true);

            if (IsHttpUri(query, out var uri))
            {
                var host = uri.Host;
                if (IsYouTubeHost(host)) return ("YouTube", true);
                if (HostMatches(host, "soundcloud.com")) return ("SoundCloud", true);
                if (HostMatches(host, "spotify.com") || HostMatches(host, "spotify.link")) return ("Spotify", true);
                if (HostMatches(host, "music.apple.com")) return ("Apple Music", true);
                if (host.Equals("cdn.discordapp.com", StringComparison.OrdinalIgnoreCase) || host.Equals("media.discordapp.net", StringComparison.OrdinalIgnoreCase)) return ("Discord", true);
                return ("ссылка", true);
            }

            return ("поиск", false);
        }

        public static TrackLoadOptions LoadOptions { get; } =
            new(SearchMode: TrackSearchMode.None, SearchBehavior: StrictSearchBehavior.Passthrough);

        private const int MaxVariants = 15;
        private const int MinPrefixLength = 4;
        private const int MaxPrefixLength = 10;

        public static List<string> Variants(string input)
        {
            var source = CollapseSpaces(input?.Trim() ?? string.Empty);
            var variants = new List<string>();

            Add(variants, ToEnLayout(source));
            Add(variants, ToRuLayout(source));
            Add(variants, Transliterate(source));

            foreach (var prefix in PrefixCuts(source))
                Add(variants, prefix);

            return variants
                .Select(CollapseSpaces)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxVariants)
                .ToList();
        }

        private static IEnumerable<string> PrefixCuts(string source)
        {
            var start = Math.Min(MaxPrefixLength, source.Length);
            for (var length = start; length >= MinPrefixLength; length--)
            {
                var cut = char.IsHighSurrogate(source[length - 1]) ? length - 1 : length;
                if (cut >= MinPrefixLength)
                    yield return source[..cut];
            }
        }

        private static void Add(List<string> target, string value)
        {
            value = CollapseSpaces(value);
            if (string.IsNullOrWhiteSpace(value))
                return;

            if (!target.Contains(value, StringComparer.OrdinalIgnoreCase))
                target.Add(value);
        }

        private static string Transliterate(string source)
        {
            var builder = new StringBuilder(source.Length * 2);

            foreach (var symbol in source)
            {
                builder.Append(char.ToLowerInvariant(symbol) switch
                {
                    'а' => "a",
                    'б' => "b",
                    'в' => "v",
                    'г' => "g",
                    'д' => "d",
                    'е' => "e",
                    'ж' => "zh",
                    'з' => "z",
                    'и' => "i",
                    'й' => "y",
                    'к' => "k",
                    'л' => "l",
                    'м' => "m",
                    'н' => "n",
                    'о' => "o",
                    'п' => "p",
                    'р' => "r",
                    'с' => "s",
                    'т' => "t",
                    'у' => "u",
                    'ф' => "f",
                    'х' => "h",
                    'ц' => "ts",
                    'ч' => "ch",
                    'ш' => "sh",
                    'щ' => "sch",
                    'ы' => "y",
                    'э' => "e",
                    'ю' => "yu",
                    'я' => "ya",
                    'ь' => "",
                    'ъ' => "",
                    _ => symbol.ToString()
                });
            }

            return builder.ToString();
        }

        [GeneratedRegex(@"(https?://\S+)", RegexOptions.IgnoreCase)]
        private static partial Regex UrlRegex();

        [GeneratedRegex(@"^\s*(?:споти|спотик)\s+", RegexOptions.IgnoreCase)]
        private static partial Regex SpotifyPrefixRegex();

        [GeneratedRegex(@"^\s*(?:склауд|саундклауд)\s+", RegexOptions.IgnoreCase)]
        private static partial Regex SoundCloudPrefixRegex();

        [GeneratedRegex(@"^\s*(?:эпл|ам|apple)\s+", RegexOptions.IgnoreCase)]
        private static partial Regex AppleMusicPrefixRegex();

        public static Audio8QueryPlan Normalize(string raw, string defaultPrefix)
        {
            var playlistIndex = 0;
            string fallback = null;
            string selectedTrackId = null;
            var query = raw ?? string.Empty;
            var trimmed = query.Trim();

            if (trimmed.StartsWith(Prefixes.TtsScheme, StringComparison.OrdinalIgnoreCase))
            {
                query = NormalizeTts(trimmed).Replace("%", "%25", StringComparison.Ordinal);
                return new Audio8QueryPlan(query, 0, null, null);
            }

            var urlMatch = UrlRegex().Match(query);
            query = urlMatch.Success
                ? urlMatch.Groups[1].Value.Trim().TrimEnd(')', ']', '}', '>', '.', ',', ';')
                : trimmed;

            if (query.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                query = query.Replace("youtu.be/", "youtube.com/watch?v=", StringComparison.OrdinalIgnoreCase);

            if (query.Contains("youtu", StringComparison.OrdinalIgnoreCase))
            {
                var firstQuestion = query.IndexOf('?');
                if (firstQuestion >= 0)
                    query = query[..(firstQuestion + 1)] + query[(firstQuestion + 1)..].Replace('?', '&');
            }

            if (IsHttpUri(query, out var uri) && IsYouTubeHost(uri.Host))
            {
                var parameters = ParseQuery(uri.Query);

                if (parameters.TryGetValue("list", out var listId) && !string.IsNullOrWhiteSpace(listId))
                {
                    if (parameters.TryGetValue("index", out var indexRaw) &&
                        int.TryParse(indexRaw, out var parsedIndex) && parsedIndex > 0)
                    {
                        playlistIndex = parsedIndex - 1;
                    }

                    parameters.TryGetValue("v", out var videoId);

                    if (!string.IsNullOrWhiteSpace(videoId))
                    {
                        selectedTrackId = videoId;
                        fallback = $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}";
                    }

                    if (IsPrivateList(listId))
                    {
                        if (!string.IsNullOrWhiteSpace(videoId))
                        {
                            playlistIndex = 0;
                            fallback = null;
                            query = $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}";
                        }
                    }
                    else if (IsPersonalMix(listId))
                    {
                        if (!string.IsNullOrWhiteSpace(videoId))
                        {
                            playlistIndex = 0;
                            var safeVideoId = Uri.EscapeDataString(videoId);
                            query = $"https://www.youtube.com/watch?v={safeVideoId}&list=RD{safeVideoId}";
                        }
                    }
                    else if (!IsMix(listId))
                    {
                        query = $"https://www.youtube.com/playlist?list={Uri.EscapeDataString(listId)}";
                    }
                }
            }

            var isUrl = IsHttpUri(query, out _);

            if (!isUrl && SpotifyPrefixRegex().IsMatch(query))
                query = Prefixes.Spotify + SpotifyPrefixRegex().Replace(query, string.Empty).Trim();
            else if (!isUrl && SoundCloudPrefixRegex().IsMatch(query))
                query = Prefixes.SoundCloud + SoundCloudPrefixRegex().Replace(query, string.Empty).Trim();
            else if (!isUrl && AppleMusicPrefixRegex().IsMatch(query))
                query = Prefixes.AppleMusic + AppleMusicPrefixRegex().Replace(query, string.Empty).Trim();
            else if (!isUrl && !Audio8Query.HasKnownPrefix(query))
                query = defaultPrefix + query;

            return new Audio8QueryPlan(query, playlistIndex, fallback, selectedTrackId);
        }

        private static bool IsMix(string listId) =>
            listId.StartsWith("RD", StringComparison.OrdinalIgnoreCase);

        private static bool IsPersonalMix(string listId) =>
            listId.StartsWith("RDMM", StringComparison.OrdinalIgnoreCase);

        private static bool IsPrivateList(string listId) =>
            listId.StartsWith("UL", StringComparison.OrdinalIgnoreCase) ||
            listId.Equals("LL", StringComparison.OrdinalIgnoreCase) ||
            listId.Equals("WL", StringComparison.OrdinalIgnoreCase);

        private static readonly string[] AllowedHosts =
            ["youtube.com", "youtu.be", "soundcloud.com", "spotify.com", "spotify.link", "music.apple.com", "cdn.discordapp.com", "media.discordapp.net"];

        public static bool IsAllowedUrl(string identifier)
        {
            if (HasKnownPrefix(identifier) || !Uri.TryCreate(identifier, UriKind.Absolute, out var uri))
                return true;

            return (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                && AllowedHosts.Any(host => HostMatches(uri.Host, host));
        }

        private static bool IsYouTubeHost(string host) =>
            HostMatches(host, "youtube.com") || HostMatches(host, "youtu.be");

        private static string NormalizeTts(string query)
        {
            var rest = query[Prefixes.TtsScheme.Length..].Trim();
            if (string.IsNullOrWhiteSpace(rest))
                return query;

            try { rest = Uri.UnescapeDataString(rest); }
            catch (UriFormatException) { }

            rest = CollapseSpaces(rest);

            return Prefixes.TtsScheme + Uri.EscapeDataString(rest);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(query))
                return result;

            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split('=', 2);
                result[Uri.UnescapeDataString(pair[0])] = pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty;
            }

            return result;
        }
    }
}
