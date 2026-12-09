namespace sblngavnav6.TelegramExtensions.Core;

public sealed record TelegramSheffEmote(string Name, string? EmojiId, bool Animated, string Raw);

public interface ITelegramSheffSource
{
    Task<IReadOnlyList<TelegramSheffEmote>> GetEmotesAsync(CancellationToken cancellationToken = default);
    Task<byte[]?> DownloadEmojiAsync(string emojiId, CancellationToken cancellationToken = default);
}
