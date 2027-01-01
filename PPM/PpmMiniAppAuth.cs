using Discord;
using Discord.WebSocket;
using sblngavnav6.Core;
using sblngavnav6.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace sblngavnav6.PPM
{
    public sealed record PpmAuthResult(
        bool Ok,
        ulong DiscordUserId,
        long TelegramUserId,
        string DisplayName,
        string Error,
        int StatusCode);

    public sealed class PpmMiniAppAuth
    {
        private static readonly TimeSpan MaxAuthAge = TimeSpan.FromHours(24);
        private static readonly TimeSpan FutureSkew = TimeSpan.FromMinutes(5);

        private readonly DiscordSocketClient _client;

        public PpmMiniAppAuth(DiscordSocketClient client)
        {
            _client = client;
        }

        public async Task<PpmAuthResult> AuthenticateAsync(string initData, CancellationToken cancellationToken = default)
        {
            var token = Global.Vars.Cfg.telegramToken;
            if (string.IsNullOrWhiteSpace(token))
                return new PpmAuthResult(false, 0, 0, null, "Telegram:Token не задан", 503);

            var validated = ValidateInitData(initData, token, DateTimeOffset.UtcNow);
            if (!validated.Valid)
                return new PpmAuthResult(false, 0, 0, null, validated.Error, 401);

            return await AuthorizeTelegramUserAsync(validated.TelegramUserId, validated.DisplayName, cancellationToken).ConfigureAwait(false);
        }

        public async Task<PpmAuthResult> AuthorizeTelegramUserAsync(
            long telegramUserId,
            string displayName = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ulong discordUserId = 0;
            foreach (var (tgId, dsId) in Global.Vars.Cfg.IdMap("Telegram:UserLink"))
            {
                if (tgId == telegramUserId)
                {
                    discordUserId = dsId;
                    break;
                }
            }

            if (discordUserId == 0)
                return new PpmAuthResult(false, 0, telegramUserId, displayName, "Telegram-аккаунт не привязан в Telegram:UserLink", 403);

            IUser user = _client.GetUser(discordUserId);
            if (user is null)
            {
                try { user = await _client.Rest.GetUserAsync(discordUserId).ConfigureAwait(false); }
                catch (Exception) { }
            }

            if (user is not null && await SuperuserGate.IsBotOwnerAsync(_client, user).ConfigureAwait(false))
                return new PpmAuthResult(true, discordUserId, telegramUserId, displayName ?? user.Username, null, 200);

            var devGuildId = Global.Vars.Cfg.devGuild;
            if (devGuildId == 0)
                return new PpmAuthResult(false, discordUserId, telegramUserId, displayName, "не задан System:DevGuild", 403);

            var socketGuild = _client.GetGuild(devGuildId);
            IGuild devGuild = socketGuild;
            IGuildUser member = socketGuild?.GetUser(discordUserId);

            if (devGuild is null)
            {
                try { devGuild = await _client.Rest.GetGuildAsync(devGuildId).ConfigureAwait(false); }
                catch (Exception) { }
            }

            if (member is null && devGuild is not null)
            {
                try { member = await _client.Rest.GetGuildUserAsync(devGuildId, discordUserId).ConfigureAwait(false); }
                catch (Exception) { }
            }

            if (devGuild is null || member is null)
                return new PpmAuthResult(false, discordUserId, telegramUserId, displayName, "доступ только для суперюзеров", 403);

            if (!await SuperuserGate.IsAllowedAsync(_client, devGuild, member).ConfigureAwait(false))
                return new PpmAuthResult(false, discordUserId, telegramUserId, displayName, "доступ только для суперюзеров", 403);

            return new PpmAuthResult(true, discordUserId, telegramUserId, displayName ?? member.DisplayName ?? member.Username, null, 200);
        }

        internal static (bool Valid, long TelegramUserId, string DisplayName, string Error) ValidateInitData(
            string initData,
            string botToken,
            DateTimeOffset utcNow)
        {
            if (string.IsNullOrWhiteSpace(initData))
                return (false, 0, null, "открой приложение через Telegram");

            if (string.IsNullOrWhiteSpace(botToken))
                return (false, 0, null, "бот не настроен");

            var pairs = new SortedDictionary<string, string>(StringComparer.Ordinal);
            string hashHex = null;

            foreach (var part in initData.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;

                var key = DecodeComponent(part[..eq]);
                var value = DecodeComponent(part[(eq + 1)..]);

                if (string.Equals(key, "hash", StringComparison.Ordinal))
                    hashHex = value;
                else
                    pairs[key] = value;
            }

            if (string.IsNullOrWhiteSpace(hashHex))
                return (false, 0, null, "отсутствует подпись Telegram");

            if (!pairs.TryGetValue("auth_date", out var authDateRaw) || !long.TryParse(authDateRaw, out var authUnix))
                return (false, 0, null, "некорректный auth_date");

            var authAt = DateTimeOffset.FromUnixTimeSeconds(authUnix);
            if (authAt < utcNow - MaxAuthAge || authAt > utcNow + FutureSkew)
                return (false, 0, null, "сессия устарела, переоткрой приложение");

            if (!pairs.TryGetValue("user", out var userJson) || string.IsNullOrWhiteSpace(userJson))
                return (false, 0, null, "отсутствуют данные пользователя Telegram");

            byte[] providedHash;
            try { providedHash = Convert.FromHexString(hashHex); }
            catch (FormatException) { return (false, 0, null, "повреждённая подпись Telegram"); }

            var checkString = string.Join('\n', pairs.Select(kv => $"{kv.Key}={kv.Value}"));
            var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
            var expectedHash = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(checkString));

            if (providedHash.Length != expectedHash.Length
                || !CryptographicOperations.FixedTimeEquals(providedHash, expectedHash))
                return (false, 0, null, "неверная подпись Telegram");

            try
            {
                using var doc = JsonDocument.Parse(userJson);
                var root = doc.RootElement;
                if (!root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var tgUserId) || tgUserId <= 0)
                    return (false, 0, null, "некорректный id пользователя");

                var firstName = root.TryGetProperty("first_name", out var fn) ? fn.GetString() : null;
                var username = root.TryGetProperty("username", out var un) ? un.GetString() : null;
                var displayName = !string.IsNullOrWhiteSpace(firstName) ? firstName
                    : !string.IsNullOrWhiteSpace(username) ? username
                    : tgUserId.ToString();

                return (true, tgUserId, displayName, null);
            }
            catch (JsonException)
            {
                return (false, 0, null, "некорректный JSON пользователя");
            }
        }

        private static string DecodeComponent(string raw) =>
            Uri.UnescapeDataString(raw.Replace('+', ' '));
    }
}
