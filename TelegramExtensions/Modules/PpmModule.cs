using Microsoft.Extensions.DependencyInjection;
using sblngavnav6.TelegramExtensions.Core;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace sblngavnav6.TelegramExtensions.Modules;

public sealed class PpmModule : TelegramModuleBase
{
    [Command("печкин")]
    [Alias("ппм", "емейл", "ppm")]
    public async Task PpmAsync()
    {
        if (Context.Chat.Type != ChatType.Private)
        {
            await ReplyAsync("почту PPM открывай в личке с ботом 📮");
            return;
        }

        if (Context.User is null)
            return;

        var source = Context.Services.GetService<ITelegramPpmSource>();
        if (source is null)
        {
            await ReplyAsync("модуль PPM сейчас недоступен");
            return;
        }

        var access = await source.ResolveAccessAsync(Context.User.Id, Context.CancellationToken).ConfigureAwait(false);
        if (!access.Allowed || string.IsNullOrWhiteSpace(access.WebAppUrl))
        {
            await ReplyAsync(access.DenyReason ?? "доступ запрещён");
            return;
        }

        var keyboard = new InlineKeyboardMarkup(
            InlineKeyboardButton.WithWebApp("📬 Открыть почту", new WebAppInfo(access.WebAppUrl)));

        await ReplyAsync("📮 PechkinPostManager", replyMarkup: keyboard);
    }
}
