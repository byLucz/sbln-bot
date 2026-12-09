using sblngavnav6.Data;
using sblngavnav6.TelegramExtensions.Core;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace sblngavnav6.Services.Telegram
{
    internal sealed class TelegramSheffSource : ITelegramSheffSource
    {
        private const int MaxCacheEntries = 256;
        private const int MaxEmojiBytes = 512 * 1024;
        private static readonly TimeSpan EmotesTtl = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(4);
        private static readonly Regex EmoteRegex = new(@"<(a?):([^:>]+):(\d+)>", RegexOptions.Compiled);

        private readonly IHttpClientFactory _httpFactory;
        private readonly ConcurrentDictionary<string, byte[]> _imageCache = new(StringComparer.Ordinal);
        private readonly object _listLock = new();
        private IReadOnlyList<TelegramSheffEmote> _cachedEmotes = [];
        private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

        public TelegramSheffSource(IHttpClientFactory httpFactory)
        {
            _httpFactory = httpFactory;
        }

        public async Task<IReadOnlyList<TelegramSheffEmote>> GetEmotesAsync(CancellationToken cancellationToken = default)
        {
            lock (_listLock)
            {
                if (_cachedEmotes.Count > 0 && DateTimeOffset.UtcNow - _cachedAt < EmotesTtl)
                    return _cachedEmotes;
            }

            var rawLines = await DataBase.GetAllEmotesAsync().ConfigureAwait(false);
            var parsed = new List<TelegramSheffEmote>(rawLines.Count);

            foreach (var raw in rawLines)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var match = EmoteRegex.Match(raw);
                if (match.Success)
                {
                    parsed.Add(new TelegramSheffEmote(
                        match.Groups[2].Value,
                        match.Groups[3].Value,
                        match.Groups[1].Value == "a",
                        raw));
                }
                else
                {
                    parsed.Add(new TelegramSheffEmote(raw.Trim(), null, false, raw.Trim()));
                }
            }

            lock (_listLock)
            {
                if (parsed.Count > 0)
                {
                    _cachedEmotes = parsed;
                    _cachedAt = DateTimeOffset.UtcNow;
                }
                return parsed.Count > 0 ? parsed : _cachedEmotes;
            }
        }

        public async Task<byte[]?> DownloadEmojiAsync(string emojiId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(emojiId))
                return null;

            if (_imageCache.TryGetValue(emojiId, out var cached))
                return cached;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(DownloadTimeout);

            try
            {
                using var client = _httpFactory.CreateClient();
                using var response = await client.GetAsync($"https://cdn.discordapp.com/emojis/{emojiId}.png?size=96", cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;

                var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > MaxEmojiBytes)
                    return null;

                if (_imageCache.Count >= MaxCacheEntries)
                    _imageCache.Clear();

                _imageCache[emojiId] = bytes;
                return bytes;
            }
            catch
            {
                return null;
            }
        }
    }
}
