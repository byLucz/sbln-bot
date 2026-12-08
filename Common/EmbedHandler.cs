using Discord;

namespace sblngavnav6.Common
{
    public readonly record struct EmbedFieldSpec(string Name, string Value, bool Inline = false);

    public sealed record EmbedSpec
    {
        public string Title { get; init; }
        public string Url { get; init; }
        public string Description { get; init; }
        public Color? Color { get; init; }

        public string AuthorName { get; init; }
        public string AuthorIconUrl { get; init; }
        public string AuthorUrl { get; init; }

        public string Footer { get; init; }
        public string FooterIconUrl { get; init; }

        public string ThumbnailUrl { get; init; }
        public string ImageUrl { get; init; }

        public DateTimeOffset? Timestamp { get; init; }
        public IReadOnlyList<EmbedFieldSpec> Fields { get; init; }
    }

    public static class EmbedHandler
    {
        public const string Name = "sbln";
        public const string MusicTag = "muzik🎸🎧";
        public const string VoteTag = "ultra-выбератор🤔⚡";
        public const string PpmTag = "PPM🏃📦";
        public const string LoisTag = "x lois.media";
        public const string AudioEngine = "Audio8";

        public const int MaxTitle = 256;
        public const int MaxDescription = 4096;
        public const int MaxFooter = 2048;
        public const int MaxAuthor = 256;
        public const int MaxFieldName = 256;
        public const int MaxFieldValue = 1024;
        public const int MaxFields = 25;
        public const int MaxTotal = 6000;

        public static readonly Color DefaultColor = Color.DarkPurple;

        public static string MusicFooter => $"{Name} {MusicTag}";
        public static string VoteFooter => $"{Name} {VoteTag}";
        public static string PpmFooter => $"{Name} {PpmTag}";
        public static string LoisFooter => $"{Name} {LoisTag}";
        public const string DevFooter = "part of Lois Media Group😋 \ndev by lucz@lois.media🏃";
        public const string DevIcon = "https://cdn.betterttv.net/emote/5eef8ed979645a0dec34cc0a/3x";

        public static EmbedBuilder Builder(EmbedSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);

            var builder = new EmbedBuilder().WithColor(spec.Color ?? DefaultColor);

            if (!string.IsNullOrWhiteSpace(spec.Title))
                builder.WithTitle(Fit(spec.Title, MaxTitle));

            if (Link(spec.Url) is { } url)
                builder.WithUrl(url);

            if (!string.IsNullOrWhiteSpace(spec.AuthorName))
            {
                var author = new EmbedAuthorBuilder().WithName(Fit(spec.AuthorName, MaxAuthor));

                if (Link(spec.AuthorIconUrl) is { } authorIcon)
                    author.WithIconUrl(authorIcon);

                if (Link(spec.AuthorUrl) is { } authorUrl)
                    author.WithUrl(authorUrl);

                builder.WithAuthor(author);
            }

            if (!string.IsNullOrWhiteSpace(spec.Footer))
            {
                var footer = new EmbedFooterBuilder().WithText(Fit(spec.Footer, MaxFooter));

                if (Link(spec.FooterIconUrl) is { } footerIcon)
                    footer.WithIconUrl(footerIcon);

                builder.WithFooter(footer);
            }

            if (Link(spec.ThumbnailUrl) is { } thumbnail)
                builder.WithThumbnailUrl(thumbnail);

            if (Link(spec.ImageUrl) is { } image)
                builder.WithImageUrl(image);

            if (spec.Timestamp is { } timestamp)
                builder.WithTimestamp(timestamp);

            var remaining = MaxTotal
                          - (builder.Title?.Length ?? 0)
                          - (builder.Footer?.Text?.Length ?? 0)
                          - (builder.Author?.Name?.Length ?? 0);

            if (spec.Fields is { Count: > 0 })
            {
                foreach (var field in spec.Fields.Take(MaxFields))
                {
                    if (remaining < 2)
                        break;

                    var name = Fit(Fallback(field.Name, "-"), Math.Min(MaxFieldName, remaining - 1));
                    if (string.IsNullOrEmpty(name))
                        name = "-";

                    var valueLimit = Math.Min(MaxFieldValue, remaining - name.Length);
                    var value = Fit(Fallback(field.Value, "-"), valueLimit);
                    if (string.IsNullOrEmpty(value))
                        break;

                    remaining -= name.Length + value.Length;
                    builder.AddField(name, value, field.Inline);
                }
            }

            if (!string.IsNullOrWhiteSpace(spec.Description) && remaining > 0)
            {
                var description = Fit(spec.Description, Math.Min(MaxDescription, remaining));
                if (!string.IsNullOrEmpty(description))
                    builder.WithDescription(description);
            }

            return builder;
        }

        public static Embed Build(EmbedSpec spec) => Builder(spec).Build();

        public static Task<Embed> BuildAsync(EmbedSpec spec) => Task.FromResult(Build(spec));

        private static string Fit(string value, int limit)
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

        public static string Link(string url)
        {
            url = url?.Trim();

            if (string.IsNullOrEmpty(url))
                return null;

            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("attachment://", StringComparison.OrdinalIgnoreCase)
                ? url
                : null;
        }

        private static string Fallback(string value, string fallback) =>
            string.IsNullOrWhiteSpace(value) ? fallback : value;

        private static string Title(string tag, string sub)
            => string.IsNullOrEmpty(sub) ? $"{Name} {tag}" : $"{Name} {tag}, {sub}";

        public static Task<Embed> Music(string sub, string description, Color color)
            => CreateMusicEmbed(Title(MusicTag, sub), description, color);

        public static Task<Embed> MusicError(string sub, string error)
            => CreateErrorEmbed(Title(MusicTag, sub), error);

        public static Task<Embed> MusicCustom(string sub, string description, string footer, Color color)
            => CreateCustomMusicEmbed(Title(MusicTag, sub), description, footer, color);

        public static Task<Embed> CreateMusicEmbed(string title, string description, Color color)
            => BuildAsync(new EmbedSpec
            {
                Title = title,
                Description = description,
                Color = color,
                Footer = $"powered by {AudioEngine}"
            });

        public static Task<Embed> CreateCustomMusicEmbed(string title, string description, string footer, Color color)
            => BuildAsync(new EmbedSpec
            {
                Title = title,
                Description = description,
                Color = color,
                Footer = $"{footer} / powered by {AudioEngine}"
            });

        public static Task<Embed> CreateErrorEmbed(string source, string error)
            => BuildAsync(new EmbedSpec
            {
                Title = $"ОШИБКА ПОСТУПИЛА ИЗ - {source}",
                Description = $"**детали**: \n{error}",
                Color = Discord.Color.DarkRed,
                Footer = "UNIERR-HANDLER"
            });

        public static Task<Embed> CreateFImgEmbed(string description, string url)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(url);

            return BuildAsync(new EmbedSpec
            {
                AuthorName = "sbln картинки🧑‍🎨",
                Description = description,
                Color = new Color(255, 166, 207),
                ImageUrl = url
            });
        }

        public static Embed Simple(string title, string description, Color color, string footer = Name)
            => Build(new EmbedSpec
            {
                Title = title,
                Description = description,
                Color = color,
                Footer = footer
            });

        public static Embed Authored(string authorName, string description, Color color, string footer, string authorIconUrl = null)
            => Build(new EmbedSpec
            {
                AuthorName = authorName,
                Description = description,
                Color = color,
                Footer = footer,
                FooterIconUrl = authorIconUrl
            });

        public static Embed Moderation(string title, string description, string thumbnailUrl, string byUser, string byIconUrl)
            => Build(new EmbedSpec
            {
                Title = title,
                Description = description,
                Color = Discord.Color.DarkRed,
                ThumbnailUrl = thumbnailUrl,
                Footer = $"приговор вынес {byUser}",
                FooterIconUrl = byIconUrl
            });

        public static EmbedBuilder FieldsEmbed(string authorName, Color color, string footer, string thumbnailUrl = null, string authorIconUrl = null)
            => Builder(new EmbedSpec
            {
                AuthorName = authorName,
                AuthorIconUrl = authorIconUrl,
                Color = color,
                Footer = footer,
                ThumbnailUrl = thumbnailUrl
            });
    }
}
