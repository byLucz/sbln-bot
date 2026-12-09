using Microsoft.Extensions.DependencyInjection;
using sblngavnav6.TelegramExtensions.Core;
using SkiaSharp;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace sblngavnav6.TelegramExtensions.Modules;

public sealed class SheffModule : TelegramModuleBase
{
    private const int MaxCandidateEmotes = 12;

    private static readonly Lazy<string> RawTemplate = new(() =>
        TelegramWidget.LoadRawTemplate("sblngavnav6.TelegramExtensions.Mag7Widget.html"));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly int[] RarityWeights = [22, 22, 20, 16, 11, 6, 3];
    private static readonly string[] Greetings = ["поздравляю!", "соболезную!"];
    private static readonly (int Size, int Quality, int Limit)[] PackLadder =
    [
        (48, 55, 12),
        (44, 50, 10),
        (40, 45, 9),
        (36, 40, 8),
        (32, 36, 7),
        (32, 30, 6),
        (28, 26, 5),
        (24, 24, 4),
        (24, 20, 2),
        (24, 18, 1)
    ];

    [Command("маг7")]
    public async Task<bool> SheffMag7Async()
    {
        var source = Context.Services.GetService<ITelegramSheffSource>();
        if (source is null)
            return false;

        var allEmotes = await source.GetEmotesAsync(Context.CancellationToken).ConfigureAwait(false);
        if (allEmotes.Count == 0)
        {
            await ReplyAsync("эмодзи шефчика не найдены 😕");
            return true;
        }

        var selected = PickCandidates(allEmotes);
        var downloaded = await DownloadBitmapsAsync(source, selected, Context.CancellationToken).ConfigureAwait(false);

        string html;
        int packedCount;
        try
        {
            (html, packedCount, var orderedEmotes) = BuildWidgetHtml(selected, downloaded);
            var winnerIndex = Math.Max(0, Array.FindIndex(orderedEmotes.ToArray(), e => ReferenceEquals(e, selected[0])));
            var rarity = RollRarity();
            var greeting = Greetings[Random.Shared.Next(Greetings.Length)];
            var seed = Random.Shared.Next(1, 999999);
            var chatData = BuildChatData(orderedEmotes, packedCount, winnerIndex, rarity, greeting, seed);
            return await TryReplyWidgetOrFallbackAsync(html, chatData).ConfigureAwait(false);
        }
        finally
        {
            foreach (var bitmap in downloaded)
                bitmap?.Dispose();
        }
    }

    public static (string Html, int PackedCount, IReadOnlyList<TelegramSheffEmote> Ordered) BuildWidgetHtml(
        IReadOnlyList<TelegramSheffEmote> candidates,
        IReadOnlyList<SKBitmap?> bitmaps)
    {
        var withBitmap = new List<(TelegramSheffEmote Emote, SKBitmap Bitmap)>();
        var withoutBitmap = new List<TelegramSheffEmote>();

        for (var i = 0; i < candidates.Count; i++)
        {
            var bmp = i < bitmaps.Count ? bitmaps[i] : null;
            if (bmp is not null)
                withBitmap.Add((candidates[i], bmp));
            else
                withoutBitmap.Add(candidates[i]);
        }

        var ordered = withBitmap.Select(x => x.Emote).Concat(withoutBitmap).ToArray();
        var rawHtml = RawTemplate.Value;

        if (withBitmap.Count > 0)
        {
            foreach (var (size, quality, limit) in PackLadder)
            {
                var count = Math.Min(withBitmap.Count, limit);
                if (count <= 0) break;

                var spriteDataUrl = EncodeSprite(withBitmap, count, size, quality);
                if (spriteDataUrl is null) continue;

                var candidateHtml = rawHtml.Replace("__SPRITE__", spriteDataUrl, StringComparison.Ordinal);
                if (Encoding.UTF8.GetByteCount(candidateHtml) <= TelegramWidget.MaxHtmlBytes &&
                    TelegramWidget.MeasureZlibBytes(candidateHtml) <= TelegramWidget.MaxCompressedHtmlBytes)
                {
                    return (candidateHtml, count, ordered);
                }
            }
        }

        var fallbackHtml = rawHtml.Replace("__SPRITE__", string.Empty, StringComparison.Ordinal);
        TelegramWidget.ValidateHtml(fallbackHtml);
        return (fallbackHtml, 0, ordered);
    }

    public static string BuildChatData(
        IReadOnlyList<TelegramSheffEmote> emotes,
        int packedCount,
        int winnerIndex,
        int rarity,
        string greeting,
        int seed)
    {
        var names = emotes.Select(e => Truncate(e.Name, 16)).ToList();
        var safeIndex = winnerIndex >= 0 && winnerIndex < names.Count ? winnerIndex : 0;
        var winner = names.Count > 0 ? names[safeIndex] : "sheff";

        for (var count = names.Count; count >= safeIndex + 1; count--)
        {
            var json = JsonSerializer.Serialize(new Mag7Payload(
                safeIndex,
                winner,
                packedCount,
                rarity,
                greeting,
                seed,
                names.Take(count).ToArray()), JsonOptions);

            if (Encoding.UTF8.GetByteCount(json) <= TelegramWidget.MaxDataBytes)
                return json;
        }

        return JsonSerializer.Serialize(new Mag7Payload(
            0,
            Truncate(winner, 12),
            packedCount > 0 && safeIndex == 0 ? packedCount : 0,
            rarity,
            greeting,
            seed,
            [Truncate(winner, 12)]), JsonOptions);
    }

    private static List<TelegramSheffEmote> PickCandidates(IReadOnlyList<TelegramSheffEmote> allEmotes)
    {
        var pool = new List<TelegramSheffEmote>(allEmotes);
        var winnerIndex = Random.Shared.Next(pool.Count);
        var selected = new List<TelegramSheffEmote>(Math.Min(MaxCandidateEmotes, pool.Count))
        {
            pool[winnerIndex]
        };
        pool.RemoveAt(winnerIndex);

        while (pool.Count > 0 && selected.Count < MaxCandidateEmotes)
        {
            var nextIndex = Random.Shared.Next(pool.Count);
            selected.Add(pool[nextIndex]);
            pool.RemoveAt(nextIndex);
        }

        return selected;
    }

    private static async Task<SKBitmap?[]> DownloadBitmapsAsync(
        ITelegramSheffSource source,
        IReadOnlyList<TelegramSheffEmote> selected,
        CancellationToken cancellationToken)
    {
        var tasks = selected.Select(async emote =>
        {
            if (string.IsNullOrWhiteSpace(emote.EmojiId))
                return null;

            var bytes = await source.DownloadEmojiAsync(emote.EmojiId, cancellationToken).ConfigureAwait(false);
            if (bytes is not { Length: > 0 })
                return null;

            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.Info.Width > 1024 || codec.Info.Height > 1024)
                return null;

            return SKBitmap.Decode(codec);
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static string? EncodeSprite(List<(TelegramSheffEmote Emote, SKBitmap Bitmap)> items, int count, int size, int quality)
    {
        var info = new SKImageInfo(count * size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null) return null;

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        for (var i = 0; i < count; i++)
        {
            var bmp = items[i].Bitmap;
            var scale = Math.Min((float)size / bmp.Width, (float)size / bmp.Height);
            var w = bmp.Width * scale;
            var h = bmp.Height * scale;
            var x = i * size + (size - w) / 2f;
            var y = (size - h) / 2f;
            using var img = SKImage.FromBitmap(bmp);
            canvas.DrawImage(img, SKRect.Create(x, y, w, h), sampling);
        }

        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Webp, quality);
        if (encoded is null) return null;

        return "data:image/webp;base64," + Convert.ToBase64String(encoded.ToArray());
    }

    private static int RollRarity()
    {
        var roll = Random.Shared.Next(100);
        var acc = 0;
        for (var i = 0; i < RarityWeights.Length; i++)
        {
            acc += RarityWeights[i];
            if (roll < acc) return i;
        }
        return RarityWeights.Length - 1;
    }

    private static string Truncate(string value, int maxLength)
        => string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    private sealed record Mag7Payload(
        [property: JsonPropertyName("w")] int WinnerIndex,
        [property: JsonPropertyName("n")] string WinnerName,
        [property: JsonPropertyName("p")] int PackedCount,
        [property: JsonPropertyName("r")] int Rarity,
        [property: JsonPropertyName("g")] string Greeting,
        [property: JsonPropertyName("s")] int Seed,
        [property: JsonPropertyName("e")] string[] Emotes);
}
