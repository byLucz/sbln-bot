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

    public sealed class V2CardBuilder
    {
        private readonly ContainerBuilder _container = new();
        private int _remainingText = ComponentsV2Handler.MaxTotalText;
        private int _componentCount = 1; // Container counts as 1 component

        internal V2CardBuilder(Color accentColor)
        {
            _container.WithAccentColor(accentColor);
        }

        public V2CardBuilder Accent(Color? color)
        {
            _container.WithAccentColor(color);
            return this;
        }

        public V2CardBuilder Text(string content)
        {
            if (string.IsNullOrWhiteSpace(content) || !CanAddComponents(1) || _remainingText <= 0)
                return this;

            var fitted = ComponentsV2Handler.Fit(content.TrimEnd(), _remainingText);
            if (string.IsNullOrEmpty(fitted))
                return this;

            _remainingText -= fitted.Length;
            _componentCount++;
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

            if (usable.Count == 0 || !CanAddComponents(2 + usable.Count) || _remainingText <= 0)
                return this;

            var section = new SectionBuilder().WithAccessory(accessory);
            var added = 0;

            foreach (var raw in usable)
            {
                if (_remainingText <= 0)
                    break;

                var fitted = ComponentsV2Handler.Fit(raw.TrimEnd(), _remainingText);
                if (string.IsNullOrEmpty(fitted))
                    break;

                _remainingText -= fitted.Length;
                section.AddComponent(new TextDisplayBuilder(fitted));
                added++;
            }

            if (added == 0)
                return this;

            _componentCount += 2 + added;
            _container.AddComponent(section);
            return this;
        }

        public V2CardBuilder Divider(SeparatorSpacingSize spacing = SeparatorSpacingSize.Small)
        {
            if (!CanAddComponents(1))
                return this;

            _componentCount++;
            _container.AddComponent(new SeparatorBuilder(isDivider: true, spacing: spacing));
            return this;
        }

        public V2CardBuilder Spacer(SeparatorSpacingSize spacing = SeparatorSpacingSize.Small)
        {
            if (!CanAddComponents(1))
                return this;

            _componentCount++;
            _container.AddComponent(new SeparatorBuilder(isDivider: false, spacing: spacing));
            return this;
        }

        public V2CardBuilder Media(params string[] urls)
        {
            if (urls is null || urls.Length == 0 || !CanAddComponents(1))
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

            _componentCount++;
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
            if (children == 0 || !CanAddComponents(1 + children))
                return this;

            _componentCount += 1 + children;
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

        private bool CanAddComponents(int count) =>
            _componentCount + count <= ComponentsV2Handler.MaxComponents;
    }
}
