using Discord;
using Discord.Net;
using Discord.WebSocket;

namespace sblngavnav6.Common
{
    public static class ComponentsV2Handler
    {
        public const MessageFlags Flag = MessageFlags.ComponentsV2;
        public const int MaxTotalText = 4000;
        public const int MaxComponents = 40;
        public const int MaxSectionTexts = 3;
        public const int MaxGalleryItems = 10;

        public static V2CardBuilder Card(Color? accentColor = null) =>
            new(accentColor ?? EmbedHandler.DefaultColor);

        public static V2CardBuilder MusicCard(Color? accentColor = null) =>
            new(accentColor ?? Color.Purple);

        public static V2MessageBuilder Message() => new();

        public static string Bar(double ratio, int width = 10)
        {
            if (width <= 0)
                return string.Empty;

            var clamped = double.IsNaN(ratio) || double.IsInfinity(ratio) ? 0 : Math.Clamp(ratio, 0, 1);
            var filled = (int)Math.Round(clamped * width);
            return new string('█', filled) + new string('░', width - filled);
        }

        public static Task<IUserMessage> SendAsync(
            IMessageChannel channel,
            MessageComponent components,
            MessageReference replyTo = null,
            AllowedMentions allowedMentions = null)
        {
            ArgumentNullException.ThrowIfNull(channel);
            ArgumentNullException.ThrowIfNull(components);

            return channel.SendMessageAsync(
                components: components,
                messageReference: replyTo,
                allowedMentions: allowedMentions ?? AllowedMentions.None,
                flags: Flag);
        }

        public static async Task<bool> TryUpdateAsync(
            SocketMessageComponent interaction,
            MessageComponent components,
            AllowedMentions allowedMentions = null)
        {
            if (interaction is null || components is null)
                return false;

            try
            {
                await interaction.ModifyOriginalResponseAsync(message =>
                {
                    message.Components = components;
                    message.AllowedMentions = allowedMentions ?? AllowedMentions.None;
                    message.Flags = Flag;
                }).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                return false;
            }
        }

        public static async Task<bool> TryModifyAsync(
            IUserMessage message,
            MessageComponent components,
            AllowedMentions allowedMentions = null)
        {
            if (message is null || components is null)
                return false;

            try
            {
                await message.ModifyAsync(props =>
                {
                    props.Components = components;
                    props.AllowedMentions = allowedMentions ?? AllowedMentions.None;
                    props.Flags = Flag;
                }).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is HttpException or TimeoutException)
            {
                return false;
            }
        }

        public static string Fit(string value, int limit)
        {
            if (limit <= 0 || string.IsNullOrEmpty(value))
                return string.Empty;

            if (value.Length <= limit)
                return value;

            if (limit == 1)
                return char.IsHighSurrogate(value[0]) ? string.Empty : value[..1];

            var cut = limit - 1;
            if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
                cut--;

            return cut > 0 ? value[..cut] + "…" : "…";
        }
    }

    internal sealed class V2Budget
    {
        public int RemainingText { get; set; } = ComponentsV2Handler.MaxTotalText;
        public int ComponentCount { get; set; }

        public bool CanAdd(int count) =>
            ComponentCount + count <= ComponentsV2Handler.MaxComponents;
    }

    public sealed class V2MessageBuilder
    {
        private readonly ComponentBuilderV2 _root = new();
        private readonly V2Budget _budget = new();

        public V2MessageBuilder Container(Color accentColor, Action<V2CardBuilder> configure)
        {
            if (configure is null || !_budget.CanAdd(1))
                return this;

            var card = new V2CardBuilder(accentColor, _budget);
            configure(card);
            if (card.HasContent)
                _root.AddComponent(card.Container);
            return this;
        }

        public MessageComponent Build() => _root.Build();
    }

    public sealed class V2CardBuilder
    {
        private readonly ContainerBuilder _container = new();
        private readonly V2Budget _budget;
        private bool _hasContent;

        internal V2CardBuilder(Color accentColor, V2Budget budget = null)
        {
            _budget = budget ?? new V2Budget();
            _budget.ComponentCount++;
            _container.WithAccentColor(accentColor);
        }

        internal ContainerBuilder Container => _container;

        internal bool HasContent => _hasContent;

        public V2CardBuilder Accent(Color? color)
        {
            _container.WithAccentColor(color);
            return this;
        }

        public V2CardBuilder Text(string content)
        {
            if (string.IsNullOrWhiteSpace(content) || !_budget.CanAdd(1) || _budget.RemainingText <= 0)
                return this;

            var fitted = ComponentsV2Handler.Fit(content.TrimEnd(), _budget.RemainingText);
            if (string.IsNullOrEmpty(fitted))
                return this;

            _budget.RemainingText -= fitted.Length;
            _budget.ComponentCount++;
            _hasContent = true;
            _container.AddComponent(new TextDisplayBuilder(fitted));
            return this;
        }

        public V2CardBuilder HeaderWithThumbnail(string content, string thumbnailUrl, string description = null)
        {
            var validUrl = EmbedHandler.Link(thumbnailUrl);
            if (validUrl is null)
                return Text(content);

            return SectionWithAccessory(
                [content],
                new ThumbnailBuilder(new UnfurledMediaItemProperties(validUrl), description: description));
        }

        public V2CardBuilder HeaderWithButton(
            string content,
            string label,
            string customId,
            ButtonStyle style = ButtonStyle.Secondary,
            IEmote emote = null,
            bool disabled = false)
        {
            var button = new ButtonBuilder(label, customId, style, emote: emote, isDisabled: disabled);
            return SectionWithAccessory([content], button);
        }

        public V2CardBuilder HeaderWithLinkButton(
            string content,
            string label,
            string url,
            IEmote emote = null)
        {
            var validUrl = EmbedHandler.Link(url);
            if (validUrl is null)
                return Text(content);

            var button = new ButtonBuilder(label, style: ButtonStyle.Link, url: validUrl, emote: emote);
            return SectionWithAccessory([content], button);
        }

        public V2CardBuilder SectionWithAccessory(IReadOnlyList<string> texts, IMessageComponentBuilder accessory)
        {
            if (texts is not { Count: > 0 } || accessory is null)
                return this;

            var usable = texts
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Take(ComponentsV2Handler.MaxSectionTexts)
                .ToList();

            if (usable.Count == 0 || !_budget.CanAdd(2 + usable.Count) || _budget.RemainingText <= 0)
                return this;

            var section = new SectionBuilder().WithAccessory(accessory);
            var added = 0;

            foreach (var raw in usable)
            {
                if (_budget.RemainingText <= 0)
                    break;

                var fitted = ComponentsV2Handler.Fit(raw.TrimEnd(), _budget.RemainingText);
                if (string.IsNullOrEmpty(fitted))
                    break;

                _budget.RemainingText -= fitted.Length;
                section.AddComponent(new TextDisplayBuilder(fitted));
                added++;
            }

            if (added == 0)
                return this;

            _budget.ComponentCount += 2 + added;
            _hasContent = true;
            _container.AddComponent(section);
            return this;
        }

        public V2CardBuilder Divider(SeparatorSpacingSize spacing = SeparatorSpacingSize.Small)
        {
            if (!_budget.CanAdd(1))
                return this;

            _budget.ComponentCount++;
            _hasContent = true;
            _container.AddComponent(new SeparatorBuilder(isDivider: true, spacing: spacing));
            return this;
        }

        public V2CardBuilder Spacer(SeparatorSpacingSize spacing = SeparatorSpacingSize.Small)
        {
            if (!_budget.CanAdd(1))
                return this;

            _budget.ComponentCount++;
            _hasContent = true;
            _container.AddComponent(new SeparatorBuilder(isDivider: false, spacing: spacing));
            return this;
        }

        public V2CardBuilder Media(params string[] urls)
        {
            if (urls is null || urls.Length == 0 || !_budget.CanAdd(1))
                return this;

            var valid = urls
                .Select(EmbedHandler.Link)
                .Where(u => u is not null)
                .Take(ComponentsV2Handler.MaxGalleryItems)
                .ToList();

            if (valid.Count == 0)
                return this;

            var gallery = new MediaGalleryBuilder();
            foreach (var url in valid)
                gallery.AddItem(url);

            _budget.ComponentCount++;
            _hasContent = true;
            _container.AddComponent(gallery);
            return this;
        }

        public V2CardBuilder ActionRow(Action<ActionRowBuilder> configure)
        {
            if (configure is null)
                return this;

            var row = new ActionRowBuilder();
            configure(row);

            var children = row.Components?.Count ?? 0;
            if (children == 0 || !_budget.CanAdd(1 + children))
                return this;

            _budget.ComponentCount += 1 + children;
            _hasContent = true;
            _container.AddComponent(row);
            return this;
        }

        public V2CardBuilder Footer(string footer)
        {
            if (string.IsNullOrWhiteSpace(footer))
                return this;

            return Text($"-# {footer.Trim()}");
        }

        public MessageComponent Build() =>
            new ComponentBuilderV2()
                .AddComponent(_container)
                .Build();
    }
}
