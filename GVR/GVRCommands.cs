using Discord;
using Discord.Commands;
using Discord.WebSocket;
using sblngavnav6.Common;
using sblngavnav6.Core;

namespace sblngavnav6.GVR
{
    [RequireGuild]
    [RequireSuperuser]
    public class GVRConfigCommands : ModuleBase<SocketCommandContext>
    {
        private readonly DiscordSocketClient _client;
        private readonly GVRSettingsStore _settings;
        private readonly CommandHandler _commandHandler;
        private readonly GVRDb _db;

        public GVRConfigCommands(
            DiscordSocketClient client,
            GVRSettingsStore settings,
            CommandHandler commandHandler,
            GVRDb db)
        {
            _client = client;
            _settings = settings;
            _commandHandler = commandHandler;
            _db = db;
        }

        [Command("гвркфг")]
        [Alias("гкфг", "гврнастройки")]
        public async Task ConfigAsync()
        {
            var guildId = Context.Guild.Id;
            var isOwner = await SuperuserGate.IsBotOwnerAsync(Context.Client, Context.User).ConfigureAwait(false);
            var cfg = _settings.Get(guildId);
            var (corpus, _) = await _db.StampAsync(guildId).ConfigureAwait(false);
            var images = await _db.ImageCountAsync(guildId).ConfigureAwait(false);

            var (embed, components) = GVRPanelBuilder.Build(
                _client,
                _settings,
                cfg,
                corpus,
                images,
                _commandHandler.GetNextCollection(guildId),
                isOwner);

            await ReplyAsync(embed: embed, components: components);
        }
    }

    [Group("гвр")]
    [RequireGuild]
    [RequireSuperuser]
    public class GVRCommands : ModuleBase<SocketCommandContext>
    {
        public const string Icon = "https://assets.piliapp.com/s3pxy/emoji/meaning/preview/brain.png?polish=2";

        private const string Author = "sbln говорилка🎤📓";
        private static readonly string Footer = $"powered by GovorNGN {GVRConfig.NGNVersion}";
        private const string Source = "говорилка";

        private static readonly Color Tint = Color.LighterGrey;

        private readonly GVRSettingsStore _settings;
        private readonly GVRDb _db;
        private readonly GVRMessagesHandler _messages;

        public GVRCommands(
            GVRSettingsStore settings,
            GVRDb db,
            GVRMessagesHandler messages)
        {
            _settings = settings;
            _db = db;
            _messages = messages;
        }

        [Command]
        public async Task SendHelp()
        {
            (string Name, string About)[] commands =
            [
                ("гвркфг", "панель управления говорилкой (вкл/выкл, канал, параметры, сбор, чистка, сброс)"),
                ("гвр доб <1-1000>", "берёт последние N сообщений канала, добавляет подходящие и чистит базу"),
                ("гвр чист", "прогоняет базу сервера через фильтры и чистит дубли"),
                ("гвр шанс <0-100>", "шанс ответа говорилки на каждое сообщение"),
                ("гвр демот <0-100>", "шанс что вместо текста прилетит демотиватор")
            ];

            await ReplyAsync(embed: EmbedHandler.Build(new EmbedSpec
            {
                AuthorName = Author,
                AuthorIconUrl = Icon,
                Title = "комманды для лютой нейросетки",
                Color = Color.DarkPurple,
                Fields = commands.Select(item => new EmbedFieldSpec(item.Name, item.About)).ToArray(),
                Footer = Footer
            }));
        }

        [Command("добавить"), Alias("доб")]
        public async Task AppendData(uint amount)
        {
            if (amount is 0 or > 1000)
            {
                await FailAsync("от 1 до 1000 сообщений за раз");
                return;
            }

            using (Context.Channel.EnterTypingState())
            {
                var (added, images, scanned, removed, total) = await _messages.CollectAsync(Context.Channel, (int)amount);

                await DoneAsync(
                    "добавлено",
                    $"**{added}** новых, картинок **{images}**, просмотрено **{scanned}**, вычищено **{removed}**, в базе **{total}**");
            }
        }

        [Command("чистись"), Alias("чист")]
        public async Task ClearFile()
        {
            var guildId = Context.Guild.Id;
            var (before, _) = await _db.StampAsync(guildId).ConfigureAwait(false);

            if (before == 0)
            {
                await FailAsync("база пуста, собери сообщения через `гвр доб`");
                return;
            }

            var removed = await _db.PruneAsync(guildId).ConfigureAwait(false);
            var (after, _) = await _db.StampAsync(guildId).ConfigureAwait(false);

            await ReplyAsync(embed: EmbedHandler.Build(new EmbedSpec
            {
                AuthorName = Author,
                Color = Tint,
                Fields =
                [
                    new EmbedFieldSpec("было строк", $"**{before}**", true),
                    new EmbedFieldSpec("осталось", $"**{after}**", true),
                    new EmbedFieldSpec("удалено говна", $"**{removed}**", true)
                ],
                Footer = Footer
            }));
        }

        [Command("шанс")]
        public async Task SetChance(uint chance)
        {
            var clamped = Math.Min(chance, 100);
            var updated = _settings.Update(Context.Guild.Id, cfg => cfg.Chance = clamped);
            await SaveAsync(updated).ConfigureAwait(false);
            await DoneAsync("шанс выдачи", $"**{updated.Chance}%**").ConfigureAwait(false);
        }

        [Command("демот"), Alias("демотиватор")]
        public async Task SetDemotivatorChance(uint chance)
        {
            var clamped = Math.Min(chance, 100);
            var updated = _settings.Update(Context.Guild.Id, cfg => cfg.DemotivatorChance = clamped);
            await SaveAsync(updated).ConfigureAwait(false);
            await DoneAsync("шанс демотиватора", $"**{updated.DemotivatorChance}%**").ConfigureAwait(false);
        }

        private Task SaveAsync(GVRConfig cfg) => _db.SaveSettingsAsync(cfg);

        private Task DoneAsync(string what, string value) =>
            ReplyAsync(embed: EmbedHandler.Build(new EmbedSpec
            {
                AuthorName = Author,
                Description = $"{what}: {value}",
                Color = Tint,
                Footer = Footer
            }));

        private async Task FailAsync(string reason) =>
            await ReplyAsync(embed: await EmbedHandler.CreateErrorEmbed(Source, reason));
    }
}
