using sblngavnav6.Data;
using sblngavnav6.PPM;
using sblngavnav6.TelegramExtensions.Core;

namespace sblngavnav6.Services.Telegram
{
    internal sealed class TelegramPpmSource : ITelegramPpmSource
    {
        private readonly PpmMiniAppAuth _auth;

        public TelegramPpmSource(PpmMiniAppAuth auth)
        {
            _auth = auth;
        }

        public async Task<TelegramPpmAccess> ResolveAccessAsync(long telegramUserId, CancellationToken cancellationToken = default)
        {
            if (!Global.Vars.Cfg.ppmEnabled)
                return new TelegramPpmAccess(false, null, "PPM отключён в конфигурации");

            var url = Global.Vars.Cfg.ppmWebUrl?.Trim();
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return new TelegramPpmAccess(false, null, "Mini App ещё не настроен (Mail:MailWebUrl)");

            var auth = await _auth.AuthorizeTelegramUserAsync(telegramUserId, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!auth.Ok)
                return new TelegramPpmAccess(false, null, auth.Error);

            return new TelegramPpmAccess(true, url, null);
        }
    }
}
