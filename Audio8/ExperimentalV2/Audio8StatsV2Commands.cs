using Discord;
using Discord.Commands;
using Discord.Interactions;
using Discord.WebSocket;
using sblngavnav6.Common;
using sblngavnav6.Core;
using sblngavnav6.Services;
using static sblngavnav6.Audio8.Audio8Constants;

namespace sblngavnav6.Audio8
{
    [RequireGuild]
    public sealed class Audio8StatsV2Commands : ModuleBase<SocketCommandContext>
    {
        private readonly Audio8Service _service;
        private readonly Audio8Reserve _reserve;
        private readonly Audio8SpotifyService _spotify;
        private readonly Audio8Db _db;

        internal Audio8StatsV2Commands(
            Audio8Service service,
            Audio8Reserve reserve,
            Audio8SpotifyService spotify,
            Audio8Db db)
        {
            _service = service;
            _reserve = reserve;
            _spotify = spotify;
            _db = db;
        }

        [Command("лавастат")]
        public async Task LavaStatsAsync()
        {
            if (!_service.Stats.TryGetSnapshot(out var stats, out var age))
            {
                await ReplyAsync("Статы пока нет...");
                return;
            }

            var card = Audio8StatsV2.LavaStats(
                stats,
                age,
                await _service.BuildStatsContextAsync(_db, _spotify),
                await _reserve.StatusAsync());

            await ComponentsV2Handler.SendAsync(Context.Channel, card);
        }

        [Command("музстат")]
        [Alias("мстат", "музтоп")]
        [Cooldown(5)]
        public async Task MusicStatsAsync([Remainder] string arg = null)
        {
            if (!Audio8Db.Configured)
            {
                await ReplyAsync(embed: await Audio8Embeds.Error("статистика", "база статистики Audio8 не настроена"));
                return;
            }

            var (periodKey, targetUser) = ParseStatsQuery(arg);
            var (sinceUtc, periodLabel) = Audio8StatsV2.ResolvePeriod(periodKey);

            try
            {
                if (targetUser is not null)
                {
                    var userStats = await _db.GetUserStatsAsync(Context.Guild.Id, targetUser.Id, sinceUtc);
                    var userLabel = targetUser is IGuildUser gu ? gu.DisplayName : targetUser.Username;
                    var card = Audio8StatsV2.UserStats(
                        userLabel,
                        Utils.Chat.Avatar(targetUser),
                        targetUser.Id,
                        periodKey,
                        periodLabel,
                        "ov",
                        userStats);

                    await ComponentsV2Handler.SendAsync(Context.Channel, card);
                    return;
                }

                var guildStats = await _db.GetGuildStatsAsync(Context.Guild.Id, sinceUtc);
                var guildCard = Audio8StatsV2.GuildStats(
                    Context.Guild.Name,
                    periodKey,
                    periodLabel,
                    "ov",
                    guildStats,
                    id => Context.Guild.GetUser(id)?.DisplayName ?? $"<@{id}>");

                await ComponentsV2Handler.SendAsync(Context.Channel, guildCard);
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Не удалось получить музстат g={Context.Guild.Id}: {ex.Message}");
                await ReplyAsync(embed: await Audio8Embeds.Error("статистика", "не удалось прочитать статистику из БД"));
            }
        }

        private (string PeriodKey, IUser TargetUser) ParseStatsQuery(string arg)
        {
            var periodKey = "all";
            IUser targetUser = Context.Message.MentionedUsers.FirstOrDefault();

            if (string.IsNullOrWhiteSpace(arg))
                return (periodKey, targetUser);

            foreach (var raw in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var token = raw.ToLowerInvariant();
                if (token is "1д" or "день" or "24ч" or "1d")
                    periodKey = "1d";
                else if (token is "7д" or "неделя" or "7d")
                    periodKey = "7d";
                else if (token is "30д" or "месяц" or "30d")
                    periodKey = "30d";
                else if (token is "я" or "me")
                    targetUser ??= Context.User;
                else if (targetUser is null && ulong.TryParse(token, out var userId))
                    targetUser = Context.Guild.GetUser(userId) ?? (IUser)Context.Client.GetUser(userId);
            }

            return (periodKey, targetUser);
        }
    }

    [Discord.Interactions.RequireContext(Discord.Interactions.ContextType.Guild)]
    public sealed class Audio8StatsV2Components : InteractionModuleBase<SocketInteractionContext>
    {
        private readonly Audio8Service _service;
        private readonly Audio8Reserve _reserve;
        private readonly Audio8SpotifyService _spotify;
        private readonly Audio8Db _db;

        internal Audio8StatsV2Components(
            Audio8Service service,
            Audio8Reserve reserve,
            Audio8SpotifyService spotify,
            Audio8Db db)
        {
            _service = service;
            _reserve = reserve;
            _spotify = spotify;
            _db = db;
        }

        [ComponentInteraction($"{Controls.LavaStatsV2}:refresh")]
        public async Task RefreshLavaStatsAsync()
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            await component.DeferAsync();

            if (!_service.Stats.TryGetSnapshot(out var stats, out var age))
            {
                await component.FollowupAsync("Статы пока нет...", ephemeral: true);
                return;
            }

            var card = Audio8StatsV2.LavaStats(
                stats,
                age,
                await _service.BuildStatsContextAsync(_db, _spotify),
                await _reserve.StatusAsync());

            await ComponentsV2Handler.TryUpdateAsync(component, card);
        }

        [ComponentInteraction($"{Controls.MusicStatsV2}:*:*:*:*")]
        public async Task MusicStatsNavAsync(string kind, string scope, string tab, string periodKey)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (!Audio8Db.Configured)
            {
                await RespondAsync("база статистики Audio8 не настроена", ephemeral: true);
                return;
            }

            if (periodKey is not ("1d" or "7d" or "30d" or "all"))
                periodKey = "all";

            if (scope == "me")
                scope = Context.User.Id.ToString();

            await component.DeferAsync();
            var (sinceUtc, periodLabel) = Audio8StatsV2.ResolvePeriod(periodKey);
            var limit = tab is "tr" or "au" ? 10 : 5;

            try
            {
                if (scope == "g")
                {
                    var guildStats = await _db.GetGuildStatsAsync(Context.Guild.Id, sinceUtc, limit);
                    var card = Audio8StatsV2.GuildStats(
                        Context.Guild.Name,
                        periodKey,
                        periodLabel,
                        tab,
                        guildStats,
                        id => Context.Guild.GetUser(id)?.DisplayName ?? $"<@{id}>");

                    await ComponentsV2Handler.TryUpdateAsync(component, card);
                    return;
                }

                if (ulong.TryParse(scope, out var userId))
                {
                    var user = Context.Guild.GetUser(userId) ?? (IUser)await Context.Client.GetUserAsync(userId);
                    var userLabel = user is IGuildUser gu ? gu.DisplayName : user?.Username ?? $"<@{userId}>";
                    var avatarUrl = user is not null ? Utils.Chat.Avatar(user) : Utils.Chat.DefaultAvatar;
                    var userStats = await _db.GetUserStatsAsync(Context.Guild.Id, userId, sinceUtc, limit);

                    var card = Audio8StatsV2.UserStats(
                        userLabel,
                        avatarUrl,
                        userId,
                        periodKey,
                        periodLabel,
                        tab,
                        userStats);

                    await ComponentsV2Handler.TryUpdateAsync(component, card);
                }
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"Не удалось обновить музстат g={Context.Guild.Id}: {ex.Message}");
            }
        }
    }
}
