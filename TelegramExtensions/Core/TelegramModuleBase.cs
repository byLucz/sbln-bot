using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace sblngavnav6.TelegramExtensions.Core;

public abstract class TelegramModuleBase
{
    private TelegramCommandContext? _context;

    public TelegramCommandContext Context => _context
        ?? throw new InvalidOperationException("The command module has not been initialized.");

    internal void Initialize(TelegramCommandContext context) => _context = context;

    protected Task<Message> ReplyAsync(string text, ParseMode parseMode = ParseMode.None, ReplyMarkup? replyMarkup = null)
        => Context.ReplyAsync(text, parseMode, replyMarkup);

    protected Task<Message> ReplyWidgetAsync(string html, string? chatData = null, int? width = null, int? height = null,
        ReplyMarkup? replyMarkup = null)
        => Context.ReplyWidgetAsync(html, chatData, width, height, replyMarkup);

    protected async Task<bool> TryReplyWidgetOrFallbackAsync(string html, string? chatData = null, int? width = null, int? height = null,
        ReplyMarkup? replyMarkup = null)
    {
        try
        {
            await ReplyWidgetAsync(html, chatData, width, height, replyMarkup).ConfigureAwait(false);
            return true;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 && Context.Chat.Type != ChatType.Private)
        {
            return false;
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 400 &&
            ex.Message.Contains("INPUT_MEDIA_WIDGET_NOT_ALLOWED", StringComparison.OrdinalIgnoreCase))
        {
            await ReplyAsync("Telegram пока не включил HTML-виджеты для ботов 😕").ConfigureAwait(false);
            return true;
        }
    }
}
