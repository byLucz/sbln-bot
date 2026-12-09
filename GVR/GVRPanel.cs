using Discord;
using Discord.Interactions;
using Discord.Net;
using Discord.WebSocket;
using sblngavnav6.Common;
using sblngavnav6.Core;
using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Globalization;
using static sblngavnav6.Common.Utils.Text;

namespace sblngavnav6.GVR
{
    public sealed class GVRParamsModal : IModal
    {
        public string Title => "Параметры GVR";

        [InputLabel("Шаг цепи (1-15)")]
        [ModalTextInput("step", TextInputStyle.Short, "1", maxLength: 4)]
        [RequiredInput(false)]
        public string Step { get; set; }

        [InputLabel("Число слов (3-50 или рандом)")]
        [ModalTextInput("words", TextInputStyle.Short, "рандом", maxLength: 16)]
        [RequiredInput(false)]
        public string Words { get; set; }

        [InputLabel("Шансы %: ответ / демотиватор")]
        [ModalTextInput("chances", TextInputStyle.Short, "5 / 50", maxLength: 16)]
        [RequiredInput(false)]
        public string Chances { get; set; }

        [InputLabel("Автосбор: кол-во / часы (1-48)")]
        [ModalTextInput("auto", TextInputStyle.Short, "100 / 24", maxLength: 24)]
        [RequiredInput(false)]
        public string Auto { get; set; }

        [InputLabel("Вербальная нищета (вкл / выкл)")]
        [ModalTextInput("abuse", TextInputStyle.Short, "выкл", maxLength: 12)]
        [RequiredInput(false)]
        public string Abuse { get; set; }
    }

    internal static class GVRPanelBuilder
    {
        private const int MaxSelectOptions = 25;

        public static (Embed Embed, MessageComponent Components) Build(
            DiscordSocketClient client,
            GVRSettingsStore settings,
            GVRConfig cfg,
            int corpusCount,
            int imageCount,
            DateTimeOffset? nextCollection,
            bool isOwner,
            string notice = null)
        {
            var guild = client?.GetGuild(cfg.GuildId);
            var guildName = guild?.Name ?? $"Сервер {cfg.GuildId}";
            var status = cfg.Enabled ? "**вкл**" : "**выкл**";
            var channelText = cfg.SourceChannelId == 0 ? "**не задан**" : $"<#{cfg.SourceChannelId}>";
            var nextText = nextCollection is { } at ? $"<t:{at.ToUnixTimeSeconds()}:R>" : "**выкл**";
            var words = cfg.Rand ? "рандом" : cfg.Count.ToString(CultureInfo.InvariantCulture);

            var desc =
                $"Статус: {status}\n" +
                $"Канал сбора: {channelText}\n" +
                $"Следующий сбор: {nextText}\n" +
                $"База сервера: **{corpusCount}** фраз, **{imageCount}** картинок";

            if (!string.IsNullOrWhiteSpace(notice))
                desc += $"\n\n{notice}";

            var embed = EmbedHandler.Build(new EmbedSpec
            {
                AuthorName = "sbln говорилка/настройки🎤📓",
                AuthorIconUrl = GVRCommands.Icon,
                Title = Truncate(guildName, 120),
                Description = desc,
                Color = cfg.Enabled ? Color.DarkPurple : Color.LighterGrey,
                Fields =
                [
                    new EmbedFieldSpec("шаг рандома", $"**{cfg.Step}**", true),
                    new EmbedFieldSpec("число слов", $"**{words}**", true),
                    new EmbedFieldSpec("шанс ролла", $"**{cfg.Chance}%**", true),
                    new EmbedFieldSpec("шанс демота", $"**{cfg.DemotivatorChance}%**", true),
                    new EmbedFieldSpec("автосбор", $"**{cfg.Collection}** / **{FormatInterval(cfg.IntervalMs)}**", true),
                    new EmbedFieldSpec("вербальная нищета", cfg.VerbalAbuseBySheff ? "**вкл**" : "**выкл**", true)
                ],
                Footer = $"powered by GovorNGN {GVRConfig.NGNVersion}"
            });

            var builder = new ComponentBuilder();
            var row = 0;

            if (isOwner)
            {
                var guildSelect = BuildGuildSelect(client, settings, cfg);
                if (guildSelect is not null)
                    builder.WithSelectMenu(guildSelect, row: row++);
            }

            builder.WithSelectMenu(BuildChannelSelect(guild, cfg), row: row++);

            builder
                .WithButton("Активна", $"gvr:toggle:{cfg.GuildId}",
                    cfg.Enabled ? ButtonStyle.Success : ButtonStyle.Secondary,
                    new Emoji(cfg.Enabled ? "🟢" : "⚪"), row: row)
                .WithButton("Параметры", $"gvr:edit:{cfg.GuildId}",
                    ButtonStyle.Primary, new Emoji("⚙️"), row: row)
                .WithButton("Обновить", $"gvr:refresh:{cfg.GuildId}",
                    ButtonStyle.Secondary, new Emoji("🔄"), row: row);

            row++;
            builder
                .WithButton("Собрать", $"gvr:collect:{cfg.GuildId}", ButtonStyle.Secondary, new Emoji("📥"), row: row)
                .WithButton("Чистка", $"gvr:prune:{cfg.GuildId}", ButtonStyle.Secondary, new Emoji("🧹"), row: row)
                .WithButton("Сброс", $"gvr:reset:{cfg.GuildId}", ButtonStyle.Danger, new Emoji("♻️"), row: row);

            return (embed, builder.Build());
        }

        private static SelectMenuBuilder BuildGuildSelect(DiscordSocketClient client, GVRSettingsStore settings, GVRConfig active)
        {
            var stored = settings.GetAll().ToDictionary(c => c.GuildId);
            var ids = new HashSet<ulong>();
            var entries = new List<(ulong Id, string Name, bool Enabled, int Members)>();

            if (client is not null)
            {
                foreach (var g in client.Guilds)
                {
                    ids.Add(g.Id);
                    var enabled = stored.TryGetValue(g.Id, out var sc) && sc.Enabled;
                    entries.Add((g.Id, g.Name, enabled, g.MemberCount));
                }
            }

            foreach (var sc in stored.Values)
            {
                if (ids.Add(sc.GuildId))
                    entries.Add((sc.GuildId, $"Сервер {sc.GuildId}", sc.Enabled, 0));
            }

            if (ids.Add(active.GuildId))
                entries.Add((active.GuildId, $"Сервер {active.GuildId}", active.Enabled, 0));

            if (entries.Count == 0)
                return null;

            var ordered = entries
                .OrderByDescending(e => e.Id == active.GuildId)
                .ThenByDescending(e => e.Enabled)
                .ThenByDescending(e => e.Members)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSelectOptions);

            var select = new SelectMenuBuilder()
                .WithCustomId("gvr:guild")
                .WithPlaceholder("Сервер для настройки");

            foreach (var item in ordered)
            {
                select.AddOption(
                    label: Truncate(item.Name, 80),
                    value: item.Id.ToString(CultureInfo.InvariantCulture),
                    description: item.Enabled ? "вкл" : "выкл",
                    isDefault: item.Id == active.GuildId);
            }

            return select;
        }

        private static SelectMenuBuilder BuildChannelSelect(SocketGuild guild, GVRConfig cfg)
        {
            var select = new SelectMenuBuilder()
                .WithCustomId($"gvr:ch:{cfg.GuildId}")
                .WithPlaceholder("Канал автосбора");

            var hasSelectedInList = cfg.SourceChannelId == 0;
            select.AddOption("Без автосбора", "0", "автосбор отключён", isDefault: cfg.SourceChannelId == 0);

            if (guild is not null)
            {
                var channels = guild.TextChannels
                    .OrderBy(ch => ch.Position)
                    .Take(MaxSelectOptions - 2)
                    .ToList();

                foreach (var ch in channels)
                {
                    var isCurrent = ch.Id == cfg.SourceChannelId;
                    if (isCurrent)
                        hasSelectedInList = true;

                    select.AddOption(
                        label: Truncate($"#{ch.Name}", 80),
                        value: ch.Id.ToString(CultureInfo.InvariantCulture),
                        isDefault: isCurrent);
                }

                if (!hasSelectedInList)
                {
                    var current = guild.GetTextChannel(cfg.SourceChannelId);
                    var label = current is null ? $"#{cfg.SourceChannelId}" : Truncate($"#{current.Name}", 80);
                    select.AddOption(label, cfg.SourceChannelId.ToString(CultureInfo.InvariantCulture), "текущий канал", isDefault: true);
                }
            }
            else if (!hasSelectedInList)
            {
                select.AddOption($"#{cfg.SourceChannelId}", cfg.SourceChannelId.ToString(CultureInfo.InvariantCulture), "текущий канал", isDefault: true);
            }

            return select;
        }

        public static string FormatInterval(int intervalMs)
        {
            var span = TimeSpan.FromMilliseconds(GVRConfig.ClampIntervalMs(intervalMs));
            if (span.TotalDays >= 1 && span.TotalHours % 24 == 0)
                return $"{(int)span.TotalDays}д";
            if (span.TotalHours >= 1 && span.TotalMinutes % 60 == 0)
                return $"{(int)span.TotalHours}ч";
            return $"{Math.Max(1, (int)Math.Round(span.TotalMinutes))}м";
        }

        internal static string FormatAutoPrefill(GVRConfig cfg)
        {
            var ms = GVRConfig.ClampIntervalMs(cfg.IntervalMs);
            if (ms % 3_600_000 == 0)
                return $"{cfg.Collection} / {ms / 3_600_000}";

            var minutes = Math.Clamp((int)Math.Round(ms / 60_000.0), GVRConfig.MinIntervalHours * 60, GVRConfig.MaxIntervalHours * 60);
            return $"{cfg.Collection} / {minutes}м";
        }

        private static bool TryParseInterval(string token, int clampedCurrentMs, out int intervalMs)
        {
            intervalMs = clampedCurrentMs;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            token = token.Trim();
            if (token.EndsWith('м') || token.EndsWith('m') || token.EndsWith('М') || token.EndsWith('M'))
            {
                var num = token[..^1].Trim();
                if (!int.TryParse(num, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
                    return false;

                if (minutes < GVRConfig.MinIntervalHours * 60 || minutes > GVRConfig.MaxIntervalHours * 60)
                    return false;

                var candidateMs = checked(minutes * 60_000);
                var currentRoundedMin = (int)Math.Round(clampedCurrentMs / 60_000.0);
                intervalMs = clampedCurrentMs % 60_000 != 0 && minutes == currentRoundedMin
                    ? clampedCurrentMs
                    : candidateMs;
                return true;
            }

            if (token.EndsWith('ч') || token.EndsWith('h') || token.EndsWith('Ч') || token.EndsWith('H'))
                token = token[..^1].Trim();

            if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
                || hours < GVRConfig.MinIntervalHours
                || hours > GVRConfig.MaxIntervalHours)
                return false;

            intervalMs = checked(hours * 3_600_000);
            return true;
        }

        internal static bool TryParseParams(
            GVRParamsModal modal,
            GVRConfig current,
            out uint step,
            out bool rand,
            out int count,
            out uint chance,
            out uint demot,
            out uint collection,
            out int intervalMs,
            out bool verbalAbuse,
            out string error)
        {
            current ??= new GVRConfig();
            step = current.Step;
            rand = current.Rand;
            count = current.Count;
            chance = current.Chance;
            demot = current.DemotivatorChance;
            collection = current.Collection;
            intervalMs = GVRConfig.ClampIntervalMs(current.IntervalMs);
            verbalAbuse = current.VerbalAbuseBySheff;
            error = null;

            var stepRaw = modal?.Step?.Trim();
            if (!string.IsNullOrEmpty(stepRaw)
                && (!uint.TryParse(stepRaw, NumberStyles.None, CultureInfo.InvariantCulture, out step) || step is < 1 or > 15))
            {
                error = "шаг цепи должен быть от 1 до 15";
                return false;
            }

            var wordsRaw = modal?.Words?.Trim();
            if (!string.IsNullOrEmpty(wordsRaw))
            {
                if (wordsRaw.Equals("рандом", StringComparison.OrdinalIgnoreCase) || wordsRaw == "-")
                {
                    rand = true;
                }
                else if (int.TryParse(wordsRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedWords) && parsedWords is >= 3 and <= 50)
                {
                    rand = false;
                    count = parsedWords;
                }
                else
                {
                    error = "число слов: от 3 до 50 или `рандом`";
                    return false;
                }
            }

            var chancesRaw = modal?.Chances?.Trim();
            if (!string.IsNullOrEmpty(chancesRaw))
            {
                var chanceParts = chancesRaw.Split(['/', ' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (chanceParts.Length is not (1 or 2)
                    || !uint.TryParse(chanceParts[0], NumberStyles.None, CultureInfo.InvariantCulture, out chance)
                    || chance > 100
                    || (chanceParts.Length == 2
                        && (!uint.TryParse(chanceParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out demot) || demot > 100)))
                {
                    error = "шансы: `<ответ 0-100>` или `<ответ 0-100> / <демот 0-100>`, например `5 / 50`";
                    return false;
                }
            }

            var autoRaw = modal?.Auto?.Trim();
            if (!string.IsNullOrEmpty(autoRaw) && !string.Equals(autoRaw, FormatAutoPrefill(current), StringComparison.OrdinalIgnoreCase))
            {
                var autoParts = autoRaw.Split(['/', ' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (autoParts.Length != 2
                    || !uint.TryParse(autoParts[0], NumberStyles.None, CultureInfo.InvariantCulture, out collection)
                    || collection > 300
                    || !TryParseInterval(autoParts[1], intervalMs, out intervalMs))
                {
                    error = $"автосбор: `<кол-во 0-300> / <часы {GVRConfig.MinIntervalHours}-{GVRConfig.MaxIntervalHours}>`, например `100 / 24`";
                    return false;
                }
            }

            var abuseRaw = modal?.Abuse?.Trim()?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(abuseRaw))
            {
                bool? parsedAbuse = abuseRaw switch
                {
                    "вкл" or "on" or "да" or "1" or "+" => true,
                    "выкл" or "off" or "нет" or "0" or "-" => false,
                    _ => null
                };

                if (parsedAbuse is null)
                {
                    error = "вербальная нищета: укажи `вкл` или `выкл`";
                    return false;
                }

                verbalAbuse = parsedAbuse.Value;
            }

            return true;
        }
    }

    public sealed class GVRInteractions : InteractionModuleBase<SocketInteractionContext>
    {
        private readonly DiscordSocketClient _client;
        private readonly GVRSettingsStore _settings;
        private readonly GVRDb _db;
        private readonly GVRMessagesHandler _messages;
        private readonly CommandHandler _commandHandler;

        public GVRInteractions(
            DiscordSocketClient client,
            GVRSettingsStore settings,
            GVRDb db,
            GVRMessagesHandler messages,
            CommandHandler commandHandler)
        {
            _client = client;
            _settings = settings;
            _db = db;
            _messages = messages;
            _commandHandler = commandHandler;
        }

        [ComponentInteraction("gvr:guild")]
        public async Task SelectGuildAsync(string[] selected)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            if (selected is not { Length: > 0 } || !ulong.TryParse(selected[0], NumberStyles.None, CultureInfo.InvariantCulture, out var targetGuildId))
            {
                await component.DeferAsync();
                return;
            }

            var (ok, isOwner) = await AuthorizeAsync(targetGuildId, ownerOnly: true).ConfigureAwait(false);
            if (!ok)
                return;

            await component.DeferAsync();
            await RepaintAsync(component, targetGuildId, isOwner).ConfigureAwait(false);
        }

        [ComponentInteraction("gvr:ch:*")]
        public async Task SelectChannelAsync(ulong guildId, string[] selected)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            var (ok, isOwner) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            if (selected is not { Length: > 0 } || !ulong.TryParse(selected[0], NumberStyles.None, CultureInfo.InvariantCulture, out var channelId))
            {
                await component.DeferAsync();
                return;
            }

            if (channelId != 0 && _client.GetGuild(guildId)?.GetTextChannel(channelId) is null)
            {
                await RespondAsync("канал не найден на выбранном сервере", ephemeral: true);
                return;
            }

            await component.DeferAsync();
            var updated = _settings.Update(guildId, cfg => cfg.SourceChannelId = channelId);
            await _db.SaveSettingsAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);

            var notice = channelId == 0 ? "✅ Канал автосбора сброшен" : $"✅ Канал автосбора: <#{channelId}>";
            await RepaintAsync(component, guildId, isOwner, notice).ConfigureAwait(false);
        }

        [ComponentInteraction("gvr:toggle:*")]
        public async Task ToggleAsync(ulong guildId)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            var (ok, isOwner) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            await component.DeferAsync();
            var updated = _settings.Update(guildId, cfg => cfg.Enabled = !cfg.Enabled);
            await _db.SaveSettingsAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);

            var notice = updated.Enabled ? "🟢 Говорилка включена" : "⚪ Говорилка выключена";
            await RepaintAsync(component, guildId, isOwner, notice).ConfigureAwait(false);
        }

        [ComponentInteraction("gvr:edit:*")]
        public async Task OpenEditModalAsync(ulong guildId)
        {
            var (ok, _) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            var cfg = _settings.Get(guildId);

            await Context.Interaction.RespondWithModalAsync($"gvr:modal:{guildId}", new GVRParamsModal
            {
                Step = cfg.Step.ToString(CultureInfo.InvariantCulture),
                Words = cfg.Rand ? "рандом" : cfg.Count.ToString(CultureInfo.InvariantCulture),
                Chances = $"{cfg.Chance} / {cfg.DemotivatorChance}",
                Auto = GVRPanelBuilder.FormatAutoPrefill(cfg),
                Abuse = cfg.VerbalAbuseBySheff ? "вкл" : "выкл"
            });
        }

        [ModalInteraction("gvr:modal:*")]
        public async Task SubmitEditModalAsync(ulong guildId, GVRParamsModal modal)
        {
            var (ok, isOwner) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            var current = _settings.Get(guildId);
            if (!GVRPanelBuilder.TryParseParams(
                    modal,
                    current,
                    out var step,
                    out var rand,
                    out var count,
                    out var chance,
                    out var demot,
                    out var collection,
                    out var intervalMs,
                    out var verbalAbuse,
                    out var error))
            {
                await RespondAsync($"❌ {error}", ephemeral: true);
                return;
            }

            var socketModal = (SocketModal)Context.Interaction;
            await socketModal.DeferAsync();

            var updated = _settings.Update(guildId, cfg =>
            {
                cfg.Step = step;
                cfg.Rand = rand;
                if (!rand)
                    cfg.Count = count;
                cfg.Chance = chance;
                cfg.DemotivatorChance = demot;
                cfg.Collection = collection;
                cfg.IntervalMs = intervalMs;
                cfg.VerbalAbuseBySheff = verbalAbuse;
            });

            await _db.SaveSettingsAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);

            var (corpus, _) = await _db.StampAsync(guildId).ConfigureAwait(false);
            var images = await _db.ImageCountAsync(guildId).ConfigureAwait(false);
            var (embed, components) = GVRPanelBuilder.Build(
                _client,
                _settings,
                updated,
                corpus,
                images,
                _commandHandler.GetNextCollection(guildId),
                isOwner,
                "✅ Параметры сохранены");

            try
            {
                await socketModal.ModifyOriginalResponseAsync(message =>
                {
                    message.Embed = embed;
                    message.Components = components;
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
        }

        [ComponentInteraction("gvr:collect:*")]
        public async Task CollectNowAsync(ulong guildId)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            var (ok, isOwner) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            var cfg = _settings.Get(guildId);
            var channel = cfg.SourceChannelId != 0
                ? _client.GetChannel(cfg.SourceChannelId) as IMessageChannel
                : (Context.Guild?.Id == guildId ? Context.Channel : null);

            if (channel is null || (channel as IGuildChannel)?.GuildId != guildId)
            {
                await RespondAsync("❌ Сначала выбери канал автосбора", ephemeral: true);
                return;
            }

            var count = cfg.Collection > 0 ? (int)cfg.Collection : 100;
            await component.DeferAsync();

            var (added, images, scanned, removed, _) = await _messages.CollectAsync(channel, count).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, cfg);

            var notice = $"📥 Сбор в <#{channel.Id}>: +{added} фраз, +{images} картинок (просмотрено {scanned}, удалено {removed})";
            await RepaintAsync(component, guildId, isOwner, notice).ConfigureAwait(false);
        }

        [ComponentInteraction("gvr:prune:*")]
        public async Task PruneNowAsync(ulong guildId)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            var (ok, isOwner) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            await component.DeferAsync();
            var removed = await _db.PruneAsync(guildId).ConfigureAwait(false);
            await RepaintAsync(component, guildId, isOwner, $"🧹 Удалено мусора: **{removed}**").ConfigureAwait(false);
        }

        [ComponentInteraction("gvr:reset:*")]
        public async Task ResetAsync(ulong guildId)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            var (ok, isOwner) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            await component.DeferAsync();
            var updated = _settings.Update(guildId, cfg => cfg.Reset());
            await _db.SaveSettingsAsync(updated).ConfigureAwait(false);
            _commandHandler.RescheduleGuild(guildId, updated);

            await RepaintAsync(component, guildId, isOwner, "♻️ Параметры сброшены на дефолт").ConfigureAwait(false);
        }

        [ComponentInteraction("gvr:refresh:*")]
        public async Task RefreshAsync(ulong guildId)
        {
            if (Context.Interaction is not SocketMessageComponent component)
                return;

            var (ok, isOwner) = await AuthorizeAsync(guildId).ConfigureAwait(false);
            if (!ok)
                return;

            await component.DeferAsync();
            await RepaintAsync(component, guildId, isOwner).ConfigureAwait(false);
        }

        private async Task RepaintAsync(SocketMessageComponent component, ulong guildId, bool isOwner, string notice = null)
        {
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
                isOwner,
                notice);

            try
            {
                await component.ModifyOriginalResponseAsync(message =>
                {
                    message.Embed = embed;
                    message.Components = components;
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException) { }
        }

        private async Task<(bool Ok, bool IsOwner)> AuthorizeAsync(ulong targetGuildId, bool ownerOnly = false)
        {
            if (!Global.Vars.Cfg.gvrEnabled)
            {
                await RespondAsync("модуль говорилки отключён в конфиге", ephemeral: true);
                return (false, false);
            }

            var isOwner = await SuperuserGate.IsBotOwnerAsync(Context.Client, Context.User).ConfigureAwait(false);
            if (isOwner)
                return (true, true);

            if (ownerOnly)
            {
                await RespondAsync("переключение серверов доступно только владельцу бота", ephemeral: true);
                return (false, false);
            }

            if (Context.Guild is null || targetGuildId != Context.Guild.Id)
            {
                await RespondAsync("управлять чужим сервером может только владелец бота", ephemeral: true);
                return (false, false);
            }

            if (await SuperuserGate.ErrorAsync(Context.Client, Context.Guild, Context.User).ConfigureAwait(false) is { } error)
            {
                await RespondAsync(error, ephemeral: true);
                return (false, false);
            }

            return (true, false);
        }
    }
}
