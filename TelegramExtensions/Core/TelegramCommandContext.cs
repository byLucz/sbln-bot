using DiscordTelegramFrontier;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace sblngavnav6.TelegramExtensions.Core;

public sealed class TelegramCommandContext
{
    private readonly FrontierUpdateContext _frontier;

    internal TelegramCommandContext(FrontierUpdateContext frontier, Message message, string command, string arguments)
    {
        _frontier = frontier;
        Message = message;
        Command = command;
        Arguments = arguments;
    }

    public ITelegramBotClient Bot => _frontier.Bot;
    public Update Update => _frontier.Update;
    public Message Message { get; }
    public Chat Chat => Message.Chat;
    public User? User => Message.From;
    public string Command { get; }
    public string Arguments { get; }
    public IServiceProvider Services => _frontier.Services;
    public CancellationToken CancellationToken => _frontier.CancellationToken;

    public User? FindUser(string username) => _frontier.FindUser(username);

    public Task<Message> ReplyAsync(string text, ParseMode parseMode = ParseMode.None, ReplyMarkup? replyMarkup = null)
        => _frontier.ReplyAsync(text, parseMode, replyMarkup);

    public Task<Message> ReplyWidgetAsync(string html, string? chatData = null, int? width = null, int? height = null,
        ReplyMarkup? replyMarkup = null)
    {
        TelegramWidget.ValidateHtml(html);
        TelegramWidget.EnsureDataLimit(chatData);
        return Bot.SendWidget(
            Message.Chat.Id,
            html,
            messageThreadId: Message.MessageThreadId,
            width: width,
            height: height,
            chatData: chatData,
            replyParameters: new ReplyParameters { MessageId = Message.Id },
            replyMarkup: replyMarkup,
            cancellationToken: CancellationToken);
    }
}
