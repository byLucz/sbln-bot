using Discord;
using Discord.Commands;
using Discord.WebSocket;
using sblngavnav6.Common;
using sblngavnav6.Core;

namespace sblngavnav6.GVR
{
    [Group("говор")]
    [Alias("говорилка", "гвр")]
    [RequireGuild]
    [RequireSuperuser]
    public class GVRCommands : ModuleBase<SocketCommandContext>
    {
        public const string Icon = "https://assets.piliapp.com/s3pxy/emoji/meaning/preview/brain.png?polish=2";

        private const string Author = "sbln говорилка🎤📓";
        private static readonly string Footer = $"powered by GovorNGN {GVRConfig.NGNVersion}";
        private const string Source = "говорилка";

        private static readonly Color Tint = Color.LighterGrey;

        private readonly DiscordSocketClient _client;
        private readonly GVRSettingsStore _settings;
        private readonly CommandHandler _commandHandler;
        private readonly GVRDb _db;
        private readonly GVRMessagesHandler _messages;

        public GVRCommands(
            DiscordSocketClient client,
            GVRSettingsStore settings,
            CommandHandler commandHandler,
            GVRDb db,
            GVRMessagesHandler messages)
        {
            _client = client;
            _settings = settings;
            _commandHandler = commandHandler;
            _db = db;
            _messages = messages;
        }

        [Command]
        public async Task SendHelp()
        {
            (string Name, string About)[] commands =
            [
                ("говор настройки", "панель управления говорилкой (кнопки, выбор канала, модалка)"),
                ("говор вкл | выкл", "включает или выключает говорилку на сервере"),
                ("говор канал [#канал|выкл]", "задаёт или сбрасывает канал автосбора"),
                ("говор доб <кол-во>", "берёт последние N сообщений канала, добавляет подходящие и чистит базу"),
                ("говор чист", "прогоняет базу сервера через фильтры и чистит дубли"),
                ("говор шаг <1-15>", "изменение шагов цепей рандома"),
                ("говор слов <3-50|рандом>", "число слов в сообщении на выдаче"),
                ("говор шанс <0-100>", "шанс ответа говорилки на каждое сообщение"),
                ("говор демот <0-100>", "шанс что вместо текста прилетит демотиватор"),
                ("говор кол <0-300>", "сколько последних сообщений берёт автосбор"),
                ("говор вр <мс>", $"интервал автосбора (от {GVRConfig.MinIntervalHours} до {GVRConfig.MaxIntervalHours} часов в мс)"),
                ("говор нищета <вкл|выкл>", "особый режим вербальной нищеты **(идея шефа)**"),
                ("говор сброс", "сброс параметров генерации на дефолт")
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

        [Command("настройки")]
        [Alias("настр", "панель", "кфг")]
        public async Task GetSettings()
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

        [Command("вкл")]
        public Task EnableAsync() => SetEnabledAsync(true);

        [Command("выкл")]
        public Task DisableAsync() => SetEnabledAsync(false);

        private async Task SetEnabledAsync(bool enabled)
        {
            var guildId = Context.Guild.Id;
            var updated = _settings.Update(guildId, cfg => cfg.Enabled = enabled);
            await SaveAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);
            await DoneAsync("статус", enabled ? "**вкл**" : "**выкл**").ConfigureAwait(false);
        }

        [Command("канал")]
        public async Task SetChannelAsync(string value = null)
        {
            var guildId = Context.Guild.Id;
            ulong channelId;

            if (string.IsNullOrWhiteSpace(value))
            {
                channelId = Context.Channel.Id;
            }
            else if (value.Equals("выкл", StringComparison.OrdinalIgnoreCase)
                || value.Equals("off", StringComparison.OrdinalIgnoreCase)
                || value == "-"
                || value == "0")
            {
                channelId = 0;
            }
            else if (MentionUtils.TryParseChannel(value, out var parsed) || ulong.TryParse(value, out parsed))
            {
                if (Context.Guild.GetTextChannel(parsed) is null)
                {
                    await FailAsync("укажи текстовый канал этого сервера или `выкл`");
                    return;
                }

                channelId = parsed;
            }
            else
            {
                await FailAsync("укажи `#канал`, ID канала или `выкл`");
                return;
            }

            var updated = _settings.Update(guildId, cfg => cfg.SourceChannelId = channelId);
            await SaveAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);
            await DoneAsync("канал автосбора", channelId == 0 ? "**не задан**" : $"<#{channelId}>").ConfigureAwait(false);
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

        [Command("время"), Alias("вр")]
        public async Task TimeMS(int amount)
        {
            if (amount is < GVRConfig.MinIntervalMs or > GVRConfig.MaxIntervalMs)
            {
                await FailAsync($"от {GVRConfig.MinIntervalHours} до {GVRConfig.MaxIntervalHours} часов ({GVRConfig.MinIntervalMs}-{GVRConfig.MaxIntervalMs} мс)");
                return;
            }

            var guildId = Context.Guild.Id;
            var updated = _settings.Update(guildId, cfg => cfg.IntervalMs = amount);
            await SaveAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);
            await DoneAsync("время подзагрузки", $"**{amount / 1000.0:0.##} сек**").ConfigureAwait(false);
        }

        [Command("чистись"), Alias("чист")]
        public async Task ClearFile()
        {
            var guildId = Context.Guild.Id;
            var (before, _) = await _db.StampAsync(guildId).ConfigureAwait(false);

            if (before == 0)
            {
                await FailAsync("база пуста, собери сообщения через `говор доб`");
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

        [Command("шаг")]
        public async Task SetStep(uint step)
        {
            if (step is < 1 or > 15)
            {
                await FailAsync("шаг в диапазоне от 1 до 15");
                return;
            }

            var updated = _settings.Update(Context.Guild.Id, cfg => cfg.Step = step);
            await SaveAsync(updated).ConfigureAwait(false);
            await DoneAsync("шаг", $"**{step}**").ConfigureAwait(false);
        }

        [Command("слова"), Alias("слов")]
        public async Task SetCount(string value)
        {
            if (value.Equals("рандом", StringComparison.OrdinalIgnoreCase) || value == "-")
            {
                var updatedRand = _settings.Update(Context.Guild.Id, cfg => cfg.Rand = true);
                await SaveAsync(updatedRand).ConfigureAwait(false);
                await DoneAsync("число слов", "**рандом**").ConfigureAwait(false);
                return;
            }

            if (!int.TryParse(value, out var count) || count is < 3 or > 50)
            {
                await FailAsync("число слов в диапазоне от 3 до 50, либо `рандом`");
                return;
            }

            var updated = _settings.Update(Context.Guild.Id, cfg =>
            {
                cfg.Rand = false;
                cfg.Count = count;
            });
            await SaveAsync(updated).ConfigureAwait(false);
            await DoneAsync("число слов", $"**{count}**").ConfigureAwait(false);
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

        [Command("нищета"), Alias("верни", "вербальная нищета")]
        public async Task VerbalAbuse(string mode)
        {
            var enabled = mode?.Trim().ToLowerInvariant() switch
            {
                "вкл" or "on" or "1" => true,
                "выкл" or "off" or "0" => false,
                _ => (bool?)null
            };

            if (enabled is null)
            {
                await FailAsync("только `вкл` или `выкл`");
                return;
            }

            var updated = _settings.Update(Context.Guild.Id, cfg => cfg.VerbalAbuseBySheff = enabled.Value);
            await SaveAsync(updated).ConfigureAwait(false);
            await DoneAsync("вербальная нищета", enabled.Value ? "**вкл**" : "**выкл**").ConfigureAwait(false);
        }

        [Command("кол"), Alias("сообщкол")]
        public async Task SetCollection(uint amount)
        {
            if (amount > 300)
            {
                await FailAsync("не больше 300");
                return;
            }

            var guildId = Context.Guild.Id;
            var updated = _settings.Update(guildId, cfg => cfg.Collection = amount);
            await SaveAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);
            await DoneAsync("сообщений подзагрузки", $"**{amount}**").ConfigureAwait(false);
        }

        [Command("сброс")]
        public async Task Reset()
        {
            var guildId = Context.Guild.Id;
            var updated = _settings.Update(guildId, cfg => cfg.Reset());
            await SaveAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);

            await DoneAsync("настройки", "**сброшены на дефолтыч**").ConfigureAwait(false);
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
