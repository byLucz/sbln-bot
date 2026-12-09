using Discord;
using Discord.Commands;
using Discord.Net;
using DiscordTelegramFrontier;
using sblngavnav6.Common;
using sblngavnav6.Data;
using sblngavnav6.Images;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using static sblngavnav6.Common.Utils.Text;

namespace sblngavnav6.GVR
{
    public sealed class GVRMessagesHandler : IDisposable
    {
        private const int MaxCachedGuildModels = 16;

        private readonly GVRSettingsStore _settings;
        private readonly GVRDb _db;
        private readonly IHttpClientFactory _httpClientFactory;

        private static readonly Regex SplitRegex = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex PunctRegex = new(@"^[!?.,;]+$", RegexOptions.Compiled);
        private static readonly Regex WordRegex = new(@"\p{L}[\p{L}-]*", RegexOptions.Compiled);

        private static readonly string[] FunnyInterjections =
        {
            "лол", "лейм", "YZL", ")", "(((", "соси", "шефчик", "йоу", "чел"
        };

        private readonly ConcurrentDictionary<ulong, GuildModelState> _models = new();

        public GVRMessagesHandler(GVRSettingsStore settings, GVRDb db, IHttpClientFactory httpClientFactory)
        {
            _settings = settings;
            _db = db;
            _httpClientFactory = httpClientFactory;
        }

        public event Func<Task> Collected;

        public void Dispose()
        {
            foreach (var state in _models.Values)
                state.Gate.Dispose();
        }

        public async Task<(int Added, int Images, int Scanned, int Removed, int Total)> CollectAsync(
            IMessageChannel channel, int count, CancellationToken cancellationToken = default)
        {
            var guildId = (channel as IGuildChannel)?.GuildId ?? 0;
            if (!Global.Vars.Cfg.gvrEnabled || guildId == 0)
                return default;

            var lines = new List<string>();
            var images = new List<GVRImage>();
            var scanned = 0;

            if (count > 0)
            {
                var options = new RequestOptions { CancelToken = cancellationToken };

                await foreach (var message in channel.GetMessagesAsync(count, options: options).Flatten().ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (message is null)
                        continue;

                    scanned++;
                    images.AddRange(GVRText.Images(message));

                    if (!message.Author.IsBot && !message.Attachments.Any() && !message.Embeds.Any()
                        && GVRText.Sanitize(message.Content) is { } content)
                        lines.Add(content);
                }
            }

            var added = await _db.AddAsync(guildId, lines, cancellationToken).ConfigureAwait(false);
            var addedImages = await _db.AddImagesAsync(images, cancellationToken).ConfigureAwait(false);
            var removed = await _db.PruneAsync(guildId, cancellationToken).ConfigureAwait(false);
            var (total, _) = await _db.StampAsync(guildId, cancellationToken).ConfigureAwait(false);

            _ = Collected?.Invoke();
            return (added, addedImages, scanned, removed, total);
        }

        public async Task<(List<(string Word, int Count)> Words, List<(int A, int B, int Weight)> Links)> CoreAsync(int top, int linksPerWord)
        {
            if (!Global.Vars.Cfg.gvrEnabled)
                return ([], []);

            var counts = new Dictionary<string, int>();
            var messages = new List<string[]>();

            foreach (var raw in await _db.LoadAllAsync().ConfigureAwait(false))
            {
                var words = WordRegex.Matches(GVRText.Plain(raw).ToLowerInvariant().Replace('ё', 'е'))
                    .Select(match => match.Value)
                    .Where(word => word.Length >= 3)
                    .Distinct()
                    .ToArray();

                if (words.Length == 0)
                    continue;

                messages.Add(words);
                foreach (var word in words)
                    counts[word] = counts.GetValueOrDefault(word) + 1;
            }

            var ranked = counts.OrderByDescending(pair => pair.Value).Take(top).Select(pair => (pair.Key, pair.Value)).ToList();
            var index = ranked.Select((word, i) => (word.Key, i)).ToDictionary(item => item.Key, item => item.i);
            var pairs = new Dictionary<(int, int), int>();

            foreach (var words in messages)
            {
                var ids = words.Where(index.ContainsKey).Select(word => index[word]).Order().ToArray();
                for (var i = 0; i < ids.Length; i++)
                    for (var j = i + 1; j < ids.Length; j++)
                        pairs[(ids[i], ids[j])] = pairs.GetValueOrDefault((ids[i], ids[j])) + 1;
            }

            var links = Enumerable.Range(0, ranked.Count)
                .SelectMany(i => pairs.Where(pair => pair.Key.Item1 == i || pair.Key.Item2 == i).OrderByDescending(pair => pair.Value).Take(linksPerWord))
                .DistinctBy(pair => pair.Key)
                .Select(pair => (pair.Key.Item1, pair.Key.Item2, pair.Value))
                .ToList();

            return (ranked, links);
        }

        public async Task TrySendGeneratedMessageAsync(SocketCommandContext context)
        {
            if (!Global.Vars.Cfg.gvrEnabled || context.Guild is null)
                return;

            var cfg = _settings.Get(context.Guild.Id);
            if (!cfg.Enabled || cfg.Chance == 0 || Utils.RandomNumber(1, 100) > cfg.Chance)
                return;

            var words = cfg.Rand
                ? Utils.RandomNumber(3, 20)
                : cfg.Count;

            using (context.Channel.EnterTypingState())
            {
                if (cfg.DemotivatorChance > 0
                    && Utils.RandomNumber(1, 100) <= cfg.DemotivatorChance
                    && context.Channel is not FrontierProxyChannel
                    && await SendDemotivatorAsync(context, cfg))
                    return;

                await SendGeneratedMessageAsync(context, cfg, words);
            }
        }

        public Task<bool> SendDemotivatorAsync(SocketCommandContext context)
        {
            if (!Global.Vars.Cfg.gvrEnabled || context.Guild is null)
                return Task.FromResult(false);

            return SendDemotivatorAsync(context, _settings.Get(context.Guild.Id));
        }

        private async Task<bool> SendDemotivatorAsync(SocketCommandContext context, GVRConfig cfg)
        {
            var step = (int)cfg.Step;
            if (!Global.Vars.Cfg.gvrEnabled || cfg.GuildId == 0 || step <= 0)
                return false;

            var model = await GetModelAsync(cfg.GuildId, step).ConfigureAwait(false);
            if (model is null)
                return false;

            using var http = _httpClientFactory.CreateClient(Utils.Web.PublicClient);
            http.Timeout = TimeSpan.FromSeconds(15);

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var image = await _db.RandomImageAsync(cfg.GuildId).ConfigureAwait(false);
                if (image is null)
                    return false;

                if (context.Client.GetChannel(image.ChannelId) is not IMessageChannel channel)
                    continue;

                string url;

                try
                {
                    var message = await channel.GetMessageAsync(image.MessageId).ConfigureAwait(false);

                    url = message is null ? null
                        : image.IsEmbed ? message.Embeds.ElementAtOrDefault((int)image.ItemId) is { } embed ? ImageTools.EmbedImage(embed) : null
                        : message.Attachments.FirstOrDefault(item => item.Id == image.ItemId)?.Url;
                }
                catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage || ex.HttpCode == System.Net.HttpStatusCode.NotFound)
                {
                    await _db.RemoveImageAsync(image.Id).ConfigureAwait(false);
                    continue;
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException)
                {
                    continue;
                }

                var bytes = url is null ? null : await Utils.Web.DownloadAsync(http, url, ImageTools.MaxSourceBytes).ConfigureAwait(false);

                if (url is not null && bytes is null)
                    continue;

                using var source = ImageTools.Decode(bytes);

                if (source is null)
                {
                    await _db.RemoveImageAsync(image.Id).ConfigureAwait(false);
                    continue;
                }

                var title = GVRText.Plain(GenerateSentence(model, step, Utils.RandomNumber(3, 6), cfg.VerbalAbuseBySheff));
                if (title.Length == 0)
                    return false;

                var caption = Utils.RandomNumber(0, 1) == 0
                    ? null
                    : GVRText.Plain(GenerateSentence(model, step, Utils.RandomNumber(4, 10), cfg.VerbalAbuseBySheff));

                byte[] rendered;
                await ImageTools.RenderGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    rendered = ImageEffects.Demotivator(source, Truncate(title, 120), Truncate(caption, 240));
                }
                finally
                {
                    ImageTools.RenderGate.Release();
                }

                using var stream = new MemoryStream(rendered);
                await context.Channel.SendFileAsync(stream, "demotivator.jpg", allowedMentions: AllowedMentions.None).ConfigureAwait(false);
                return true;
            }

            return false;
        }

        private async Task SendGeneratedMessageAsync(SocketCommandContext context, GVRConfig cfg, int wordCount)
        {
            var step = (int)cfg.Step;
            if (!Global.Vars.Cfg.gvrEnabled || cfg.GuildId == 0 || step <= 0 || wordCount <= 0)
                return;

            var model = await GetModelAsync(cfg.GuildId, step).ConfigureAwait(false);
            if (model is null)
                return;

            var generated = GenerateMessage(model, step, wordCount, cfg.VerbalAbuseBySheff);
            if (string.IsNullOrWhiteSpace(generated))
                return;

            if (generated.Length > 2000)
                generated = generated[..2000];

            await context.Channel.SendMessageAsync(generated, allowedMentions: AllowedMentions.None);
        }

        private async Task<Model> GetModelAsync(ulong guildId, int step)
        {
            var (count, maxId) = await _db.StampAsync(guildId).ConfigureAwait(false);

            if (count == 0)
                return null;

            var revision = _db.GetRevision(guildId);
            var state = _models.GetOrAdd(guildId, static _ => new GuildModelState());
            state.Touch();

            if (state.IsFresh(step, count, maxId, revision))
                return state.Model;

            await state.Gate.WaitAsync().ConfigureAwait(false);

            try
            {
                if (state.IsFresh(step, count, maxId, revision))
                    return state.Model;

                var rawLines = await _db.LoadAsync(guildId).ConfigureAwait(false);

                if (rawLines.Count == 0)
                    return null;

                var sentences = ParseSentences(rawLines);

                if (sentences.Count == 0)
                    return null;

                var built = MakeChain(sentences, step);

                if (built is null)
                    return null;

                state.Model = built;
                state.Step = step;
                state.Count = count;
                state.MaxId = maxId;
                state.Revision = revision;
                state.Touch();

                EvictOldModelsIfNeeded(guildId);

                await LoggingService.LogDebugAsync(
                    "GOVOR",
                    $"Цепь пересобрана g={guildId}: строк {rawLines.Count}, ключей {built.Keys.Length}, шаг {step}");

                return state.Model;
            }
            finally
            {
                state.Gate.Release();
            }
        }

        private void EvictOldModelsIfNeeded(ulong keepGuildId)
        {
            if (_models.Count <= MaxCachedGuildModels)
                return;

            var candidates = _models
                .Where(pair => pair.Key != keepGuildId)
                .OrderBy(pair => Volatile.Read(ref pair.Value.LastUsedTicks))
                .ToArray();

            var toRemove = _models.Count - MaxCachedGuildModels;
            foreach (var pair in candidates)
            {
                if (toRemove <= 0)
                    break;

                if (!pair.Value.Gate.Wait(0))
                    continue;

                try
                {
                    if (_models.TryRemove(pair))
                        toRemove--;
                }
                finally
                {
                    pair.Value.Gate.Release();
                }
            }
        }

        private static List<List<string>> ParseSentences(IEnumerable<string> rawLines)
        {
            var result = new List<List<string>>();

            foreach (var raw in rawLines)
            {
                var line = GVRText.Sanitize(raw);

                if (line is null)
                    continue;

                var sb = new StringBuilder();
                foreach (var ch in line)
                {
                    var s = ch.ToString();
                    sb.Append(PunctRegex.IsMatch(s) ? $" {s} " : s);
                }

                var words = SplitRegex
                    .Split(sb.ToString().ToLowerInvariant())
                    .Where(w => !string.IsNullOrWhiteSpace(w) && w != "x")
                    .ToList();

                if (words.Count >= 2)
                    result.Add(words);
            }

            return result;
        }

        private static Model MakeChain(List<List<string>> sentences, int step)
        {
            var chain = new Dictionary<string, List<string>>();
            var starts = new List<string>();

            foreach (var words in sentences)
            {
                if (words.Count <= step) continue;

                if (!PunctRegex.IsMatch(words[0]))
                    starts.Add(string.Join(" ", words.Take(step)));

                for (int i = 0; i < words.Count - step; i++)
                {
                    var key = string.Join(" ", words.Skip(i).Take(step));
                    var value = words[i + step];

                    if (!chain.TryGetValue(key, out var list))
                    {
                        list = new List<string>();
                        chain[key] = list;
                    }
                    list.Add(value);
                }
            }

            return chain.Count == 0 ? null : new Model(chain, starts, chain.Keys.ToArray());
        }

        private static string GenerateMessage(Model model, int step, int wordCount, bool verbalAbuse)
        {
            int sentenceCount = wordCount <= 5 ? 1 : wordCount <= 12 ? Utils.RandomNumber(1, 2) : Utils.RandomNumber(1, 3);
            int baseWords = wordCount / sentenceCount;

            var parts = new List<string>();
            for (int s = 0; s < sentenceCount; s++)
            {
                int w = s == sentenceCount - 1 ? wordCount - baseWords * s : baseWords;
                var sentence = GenerateSentence(model, step, Math.Max(w, 3), verbalAbuse);
                if (!string.IsNullOrWhiteSpace(sentence))
                    parts.Add(sentence);
            }

            if (parts.Count == 0)
                return string.Empty;

            if (parts.Count > 1 && Random.Shared.NextDouble() < 0.25)
            {
                var funny = FunnyInterjections.RandomList();
                parts.Insert(Utils.RandomNumber(1, parts.Count - 1), funny);
            }

            return Polish(string.Join(" ", parts));
        }

        private static string GenerateSentence(Model model, int step, int wordCount, bool verbalAbuse)
        {
            var chain = model.Chain;

            var startKey = model.Starts.Count > 0
                ? model.Starts.RandomList()
                : model.RandomKey();

            if (!chain.ContainsKey(startKey))
                startKey = model.RandomKey();

            var temp = new List<string>(startKey.Split(' '));
            var result = new StringBuilder();

            foreach (var w in temp)
                result.Append(result.Length == 0 ? w : $" {w}");

            for (int i = 0; i < wordCount; i++)
            {
                var key = string.Join(" ", temp.Skip(Math.Max(0, temp.Count - step)).Take(step));

                if (!chain.ContainsKey(key))
                    key = model.RandomKey();

                var value = Choose(chain[key], temp);

                if (value is null)
                    break;

                temp.Add(value);

                if (PunctRegex.IsMatch(value))
                    result.Append(value);
                else if (verbalAbuse)
                    result.Append($" {value} бля");
                else
                    result.Append($" {value}");

                if (value is "." or "!" or "?")
                    break;
            }

            return Polish(result.ToString());
        }

        private static string Choose(List<string> values, List<string> history)
        {
            var previous = history.Count > 0 ? history[^1] : null;
            var beforeThat = history.Count > 1 ? history[^2] : null;

            List<string> distinct = null;

            for (var attempt = 0; attempt < 4; attempt++)
            {
                string value;

                if (Surprise())
                {
                    distinct ??= values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    value = distinct.RandomList();
                }
                else
                {
                    value = values.RandomList();
                }

                if (string.Equals(value, previous, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (beforeThat is not null && string.Equals(value, beforeThat, StringComparison.OrdinalIgnoreCase))
                    continue;

                return value;
            }

            return values.FirstOrDefault(value => !string.Equals(value, previous, StringComparison.OrdinalIgnoreCase));
        }

        private static bool Surprise() => Random.Shared.NextDouble() < 0.2;

        private static string Polish(string sentence)
        {
            sentence = sentence.Trim().TrimStart('.', ',', ';', '!', '?', ' ');
            sentence = sentence.TrimEnd(' ', ',', ';', '-', '–', '—');

            return sentence;
        }

        private sealed class GuildModelState
        {
            public readonly SemaphoreSlim Gate = new(1, 1);
            public Model Model;
            public int Step;
            public int Count;
            public long MaxId;
            public long Revision;
            public long LastUsedTicks;

            public void Touch() => Volatile.Write(ref LastUsedTicks, DateTimeOffset.UtcNow.UtcTicks);

            public bool IsFresh(int step, int count, long maxId, long revision) =>
                Model is not null && Step == step && Count == count && MaxId == maxId && Revision == revision;
        }

        private sealed record Model(Dictionary<string, List<string>> Chain, List<string> Starts, string[] Keys)
        {
            public string RandomKey() => Keys.RandomList();
        }
    }
}
