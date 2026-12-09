using Discord;
using Discord.Commands;
using Discord.Net;
using sblngavnav6.Common;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace sblngavnav6.Services
{
    public sealed class BugReportService
    {
        public const string FileName = "bugreports.jsonl";
        private static readonly TimeSpan UserCooldown = TimeSpan.FromSeconds(10);
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _cooldowns = new();

        public string FilePath { get; }

        public BugReportService() : this(Path.Combine(LoggingService.LogsDirectory, FileName))
        {
        }

        internal BugReportService(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Bug report file path is required.", nameof(filePath));

            FilePath = filePath;
        }

        public bool TryAcquireCooldown(ulong userId, bool bypass, out int retryAfterSeconds)
        {
            if (bypass)
            {
                retryAfterSeconds = 0;
                return true;
            }

            var now = DateTimeOffset.UtcNow;

            if (_cooldowns.TryGetValue(userId, out var last))
            {
                var elapsed = now - last;
                if (elapsed < UserCooldown)
                {
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((UserCooldown - elapsed).TotalSeconds));
                    return false;
                }
            }

            _cooldowns[userId] = now;

            if (_cooldowns.Count > 256)
            {
                foreach (var pair in _cooldowns)
                {
                    if (now - pair.Value >= UserCooldown)
                        _cooldowns.TryRemove(pair.Key, out _);
                }
            }

            retryAfterSeconds = 0;
            return true;
        }

        public async Task<BugReportEntry> CaptureAndSaveAsync(
            SocketCommandContext context,
            string comment,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(context);

            // Capture logs first so our own [BUGS] confirmation entry does not pollute the context tail.
            var recentLogs = LoggingService.GetRecentLines(25);
            var nowUtc = DateTimeOffset.UtcNow;

            IMessage target = context.Message.ReferencedMessage;
            string targetFetchError = null;

            if (target is null && context.Message.Reference?.MessageId.IsSpecified == true)
            {
                try
                {
                    target = await context.Channel.GetMessageAsync(context.Message.Reference.MessageId.Value)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpException or TimeoutException)
                {
                    targetFetchError = $"{ex.GetType().Name}: {ex.Message}";
                }
            }

            BugMessageSnapshot targetSnapshot = null;
            BugParentSnapshot parentSnapshot = null;

            if (target is not null)
            {
                targetSnapshot = BuildMessageSnapshot(target);

                if (target.Reference?.MessageId.IsSpecified == true)
                {
                    try
                    {
                        var parent = await context.Channel.GetMessageAsync(target.Reference.MessageId.Value)
                            .ConfigureAwait(false);
                        if (parent is not null)
                        {
                            parentSnapshot = new BugParentSnapshot(
                                parent.Id,
                                parent.Timestamp.UtcDateTime,
                                parent.Author?.Id ?? 0,
                                FormatUser(parent.Author),
                                parent.Author?.IsBot ?? false,
                                TrimFit(parent.Content, 1000));
                        }
                    }
                    catch (Exception ex) when (ex is HttpException or TimeoutException)
                    {
                    }
                }
            }

            var id = $"BUG-{nowUtc:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";
            var cleanComment = TrimFit(comment, 1500);

            var entry = new BugReportEntry(
                id,
                nowUtc.UtcDateTime,
                Versioning.Full,
                context.Guild?.Id,
                context.Guild?.Name,
                context.Channel?.Id ?? 0,
                context.Channel?.Name,
                context.User?.Id ?? 0,
                FormatUser(context.User),
                context.Message.Id,
                context.Message.GetJumpUrl(),
                cleanComment,
                targetSnapshot,
                targetFetchError,
                parentSnapshot,
                recentLogs);

            await AppendReportAsync(entry, ct).ConfigureAwait(false);
            return entry;
        }

        public async Task AppendReportAsync(BugReportEntry entry, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(entry);

            var line = JsonSerializer.Serialize(entry, JsonOptions) + "\n";

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                await using var stream = new FileStream(
                    FilePath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite);
                await using var writer = new StreamWriter(stream, Utf8NoBom);
                await writer.WriteAsync(line.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private static BugMessageSnapshot BuildMessageSnapshot(IMessage msg)
        {
            BugEmbedSnapshot[] embeds = null;
            if (msg.Embeds is { Count: > 0 })
            {
                embeds = msg.Embeds.Select(e => new BugEmbedSnapshot(
                    TrimFit(e.Title, 300),
                    TrimFit(e.Author?.Name, 200),
                    TrimFit(e.Description, 1500),
                    TrimFit(e.Footer?.Text, 300),
                    e.Fields is { Length: > 0 }
                        ? e.Fields.Select(f => new BugEmbedFieldSnapshot(
                            TrimFit(f.Name, 256),
                            TrimFit(f.Value, 1500))).ToArray()
                        : null)).ToArray();
            }

            BugAttachmentSnapshot[] attachments = null;
            if (msg.Attachments is { Count: > 0 })
            {
                attachments = msg.Attachments.Select(a => new BugAttachmentSnapshot(
                    a.Filename,
                    a.Size,
                    a.ContentType,
                    a.Url)).ToArray();
            }

            string[] components = null;
            if (msg.Components is { Count: > 0 })
            {
                var list = new List<string>();
                ExtractComponents(msg.Components, list);
                if (list.Count > 0)
                    components = [.. list];
            }

            return new BugMessageSnapshot(
                msg.Id,
                msg.Timestamp.UtcDateTime,
                msg.GetJumpUrl(),
                msg.Author?.Id ?? 0,
                FormatUser(msg.Author),
                msg.Author?.IsBot ?? false,
                TrimFit(msg.Content, 2000),
                embeds,
                attachments,
                components);
        }

        private static void ExtractComponents(IEnumerable<IMessageComponent> components, List<string> output)
        {
            const int maxComponents = 40;
            if (components is null || output.Count >= maxComponents)
                return;

            foreach (var component in components)
            {
                if (output.Count >= maxComponents)
                    break;

                switch (component)
                {
                    case ActionRowComponent row:
                        ExtractComponents(row.Components, output);
                        break;
                    case ContainerComponent container:
                        ExtractComponents(container.Components, output);
                        break;
                    case SectionComponent section:
                        ExtractComponents(section.Components, output);
                        if (section.Accessory is not null)
                            ExtractComponents([section.Accessory], output);
                        break;
                    case TextDisplayComponent text:
                        output.Add($"text: {TrimFit(text.Content, 300)}");
                        break;
                    case ButtonComponent btn:
                        output.Add(
                            $"button: label='{btn.Label}' id='{btn.CustomId}' style={btn.Style}" +
                            (btn.IsDisabled ? " disabled" : ""));
                        break;
                    case SelectMenuComponent sel:
                        output.Add(
                            $"select: id='{sel.CustomId}' placeholder='{sel.Placeholder}' options={sel.Options?.Count ?? 0}");
                        break;
                    case SeparatorComponent:
                        break;
                    default:
                        if (component is not null)
                            output.Add(component.Type.ToString());
                        break;
                }
            }
        }

        private static string FormatUser(IUser user) =>
            user is null ? "unknown" : user.Username;

        private static string TrimFit(string value, int limit) =>
            string.IsNullOrWhiteSpace(value) ? null : Utils.Text.FitUnicode(value.Trim(), limit);
    }

    public sealed record BugReportEntry(
        string Id,
        DateTime CreatedAtUtc,
        string BotVersion,
        ulong? GuildId,
        string GuildName,
        ulong ChannelId,
        string ChannelName,
        ulong ReporterId,
        string ReporterName,
        ulong CommandMessageId,
        string CommandJumpUrl,
        string Comment,
        BugMessageSnapshot TargetMessage,
        string TargetFetchError,
        BugParentSnapshot ParentMessage,
        string[] RecentLogs);

    public sealed record BugMessageSnapshot(
        ulong Id,
        DateTime CreatedAtUtc,
        string JumpUrl,
        ulong AuthorId,
        string AuthorName,
        bool IsBot,
        string Content,
        BugEmbedSnapshot[] Embeds,
        BugAttachmentSnapshot[] Attachments,
        string[] Components);

    public sealed record BugEmbedSnapshot(
        string Title,
        string Author,
        string Description,
        string Footer,
        BugEmbedFieldSnapshot[] Fields);

    public sealed record BugEmbedFieldSnapshot(
        string Name,
        string Value);

    public sealed record BugAttachmentSnapshot(
        string Filename,
        int Size,
        string ContentType,
        string Url);

    public sealed record BugParentSnapshot(
        ulong Id,
        DateTime CreatedAtUtc,
        ulong AuthorId,
        string AuthorName,
        bool IsBot,
        string Content);
}
