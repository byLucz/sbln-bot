namespace sblngavnav6.TelegramExtensions.Core;

public sealed record TelegramPpmAccess(bool Allowed, string? WebAppUrl, string? DenyReason);

public interface ITelegramPpmSource
{
    Task<TelegramPpmAccess> ResolveAccessAsync(long telegramUserId, CancellationToken cancellationToken = default);
}
