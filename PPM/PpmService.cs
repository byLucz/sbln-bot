using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using sblngavnav6.Common;
using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static sblngavnav6.Common.Utils.Text;
using static sblngavnav6.Data.DataRoots;

namespace sblngavnav6.PPM
{
    public sealed record PpmLimitsSnapshot(
        int PermanentUsed,
        int PermanentMax,
        int TempUsedToday,
        int TempPerDay,
        int TtlMinutes,
        string Domain);

    public sealed record PpmAttachmentInfo(
        string FileName,
        string ContentType,
        long Size);

    public sealed record PpmMessageSummary(
        uint Uid,
        string FolderKey,
        string FolderLabel,
        string From,
        string Subject,
        DateTimeOffset DateUtc,
        bool Unread,
        bool HasAttachments,
        string Preview);

    public sealed record PpmMessageDetail(
        uint Uid,
        string FolderKey,
        string FolderLabel,
        string From,
        string To,
        string Subject,
        DateTimeOffset DateUtc,
        string TextBody,
        string HtmlBody,
        string OtpCode,
        IReadOnlyList<PpmAttachmentInfo> Attachments);

    public sealed partial class PpmService : IAsyncDisposable
    {
        private const string LogSource = "PPMAN";
        private const int MaxInlineLinkLength = 250;

        [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
        private static partial Regex HtmlCommentRegex();

        [GeneratedRegex(@"<(head|style|script|noscript|title)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex HtmlIgnoredBlockRegex();

        [GeneratedRegex(@"<a\b[^>]*\bhref\s*=\s*(?:""(?<url>https?://[^""]+)""|'(?<url>https?://[^']+)')[^>]*>(?<text>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex HtmlAnchorRegex();

        [GeneratedRegex(@"<\s*(?:br\s*/?|hr\s*/?|/\s*(?:p|div|tr|li|h[1-6]|blockquote))\s*>", RegexOptions.IgnoreCase)]
        private static partial Regex HtmlLineBreakRegex();

        [GeneratedRegex(@"<\s*/\s*(?:td|th)\s*>", RegexOptions.IgnoreCase)]
        private static partial Regex HtmlCellBreakRegex();

        [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline)]
        private static partial Regex HtmlTagRegex();

        [GeneratedRegex(@"[ \t]+")]
        private static partial Regex HorizontalSpacesRegex();

        [GeneratedRegex(@"\n{3,}")]
        private static partial Regex ExtraBlankLinesRegex();

        [GeneratedRegex(@"[\u200B\u200C\u200D\uFEFF\u034F\u00AD]")]
        private static partial Regex InvisibleCharsRegex();

        [GeneratedRegex(@"<(script|noscript|iframe|frame|frameset|object|embed|applet|base)\b[^>]*>.*?</\1>|<(iframe|frame|object|embed|applet|base)\b[^>]*/?>|<meta\b[^>]*http-equiv\s*=\s*[""']?refresh[""']?[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex UnsafeHtmlBlockRegex();

        [GeneratedRegex(@"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase)]
        private static partial Regex InlineEventAttrRegex();

        [GeneratedRegex(@"\b(?:javascript|vbscript)\s*:", RegexOptions.IgnoreCase)]
        private static partial Regex UnsafeSchemeRegex();

        [GeneratedRegex(@"(?:код|otp|pin|пин|пароль|подтвержд\w*|code|verify|verification|security|login|вход|авториз\w*)", RegexOptions.IgnoreCase)]
        private static partial Regex OtpKeywordRegex();

        [GeneratedRegex(@"(?<![$€£₽\d.,:])(?<!\d-)\b(?<code>\d{4,8})\b(?![$€£₽\d.,%])")]
        private static partial Regex OtpDigitsRegex();

        [GeneratedRegex(@"\b(?<code>(?=[A-Z0-9]{5,8}\b)(?=(?:[A-Z]*\d){2,})[A-Z0-9]+)\b")]
        private static partial Regex OtpAlphaNumRegex();

        [GeneratedRegex(@"^\s*(?<code>\d{4,8})\s*$")]
        private static partial Regex StandaloneDigitsLineRegex();

        private readonly PpmServerService _mail;
        private readonly PpmPanels _panels;
        private CancellationTokenSource _sweeperCts;
        private CancellationTokenSource _wake = new();
        private Task _sweeperTask = Task.CompletedTask;
        private bool _disposed;

        public PpmService(PpmServerService mail, PpmPanels panels)
        {
            _mail = mail;
            _panels = panels;
        }

        public async Task<(bool ok, PpmMailbox box, string error, bool ready)> CreateAsync(string ownerId, bool permanent, string wanted = null, string wantedPassword = null)
        {
            if (!Global.Vars.Cfg.ppmEnabled) return (false, null, "PPM отключён в конфигурации", false);

            if (await CheckLimits(ownerId, permanent).ConfigureAwait(false) is { } refusal)
                return (false, null, refusal, false);

            string local;

            if (string.IsNullOrWhiteSpace(wanted))
            {
                local = RandomLocalPart();
            }
            else
            {
                local = wanted.Trim().ToLowerInvariant();

                if (ValidateLocalPart(local) is { } complaint)
                    return (false, null, complaint, false);

                if (await DataBase.GetActivePpmMailbox($"{local}@{Global.Vars.Cfg.ppmDomain}") is not null)
                    return (false, null, $"подпись **{local}** уже занята", false);
            }

            string email = $"{local}@{Global.Vars.Cfg.ppmDomain}";
            string password;

            if (string.IsNullOrWhiteSpace(wantedPassword))
            {
                password = RandomPassword();
            }
            else
            {
                password = wantedPassword.Trim();

                if (ValidatePassword(password) is { } weak)
                    return (false, null, weak, false);
            }

            var (ok, output) = await _mail.AddAsync(email, password);
            if (!ok)
                return (false, null, output, false);

            DateTime? expiresAt = permanent ? null : DateTime.UtcNow.AddMinutes(Global.Vars.Cfg.ppmTtlMinutes);

            int id;
            try
            {
                id = await DataBase.InsertPpmMailbox(email, password, ownerId, expiresAt, permanent);
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync(LogSource, $"Не удалось записать ящик {email} в БД, откатываю создание", ex);
                await CompensateAsync(email);
                return (false, null, "Не удалось сохранить ящик, создание отменено", false);
            }

            var box = new PpmMailbox
            {
                Id = id,
                Email = email,
                Password = password,
                OwnerId = ownerId,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = expiresAt,
                IsPermanent = permanent
            };

            if (!permanent)
                PokeSweeper();

            var ready = await WaitUntilLiveAsync(box).ConfigureAwait(false);

            if (!ready)
                await LoggingService.LogWarningAsync(LogSource, $"Ящик {email} создан, но почтовик не принял его за {ReadyTimeout.TotalSeconds:0}с");

            return (true, box, null, ready);
        }

        private static readonly string[] Reserved =
            ["postmaster", "admin", "administrator", "root", "abuse", "noreply", "no-reply", "mailer-daemon", "hostmaster", "webmaster"];

        private static async Task<string> CheckLimits(string ownerId, bool permanent)
        {
            if (permanent)
            {
                var limit = Global.Vars.Cfg.ppmPermanentMax;
                var used = await DataBase.CountPpmPermanent(ownerId);

                return used < limit
                    ? null
                    : $"лимит постоянных ящиков исчерпан: {used} из {limit}, удали лишний";
            }

            var perDay = Global.Vars.Cfg.ppmTempPerDay;
            var (count, oldest) = await DataBase.CountPpmTempCreated(ownerId, DateTime.UtcNow.AddDays(-1));

            if (count < perDay)
                return null;

            var wait = oldest.HasValue
                ? oldest.Value.AddDays(1) - DateTime.UtcNow
                : TimeSpan.Zero;

            return wait > TimeSpan.Zero
                ? $"лимит временных ящиков исчерпан: {count} за сутки из {perDay}, следующий через {Utils.Time.FormatAge(wait)}"
                : $"лимит временных ящиков исчерпан: {count} за сутки из {perDay}";
        }

        private static string ValidatePassword(string password)
        {
            if (password.Length is < 8 or > 64)
                return "пароль должен быть от 8 до 64 символов";

            if (password.Any(symbol => char.IsWhiteSpace(symbol) || symbol < ' ' || symbol > '~'))
                return "в пароле можно только видимые ASCII-символы без пробелов";

            return null;
        }

        private static string ValidateLocalPart(string local)
        {
            if (local.Length is < 3 or > 32)
                return "подпись должна быть от 3 до 32 символов";

            if (!local.All(symbol => char.IsAsciiLetterLower(symbol) || char.IsAsciiDigit(symbol) || symbol is '.' or '-' or '_'))
                return "в подписи можно только латиницу, цифры, точку, дефис и подчёркивание";

            if (!char.IsAsciiLetterLower(local[0]) && !char.IsAsciiDigit(local[0]))
                return "подпись должна начинаться с буквы или цифры";

            if (local.Contains(".."))
                return "две точки подряд нельзя";

            if (Reserved.Contains(local))
                return $"подпись **{local}** зарезервирована";

            return null;
        }

        private static readonly TimeSpan MinSweepDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan RetrySweepDelay = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan IdleSweepDelay = TimeSpan.FromMinutes(5);

        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ReadyProbeDelay = TimeSpan.FromSeconds(3);

        private async Task<bool> WaitUntilLiveAsync(PpmMailbox box, CancellationToken cancellationToken = default)
        {
            var deadline = DateTimeOffset.UtcNow + ReadyTimeout;

            while (true)
            {
                try
                {
                    using var client = await ConnectAsync(box, cancellationToken).ConfigureAwait(false);
                    await client.Inbox.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
                    await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    if (DateTimeOffset.UtcNow + ReadyProbeDelay >= deadline)
                        return false;

                    await Task.Delay(ReadyProbeDelay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task<ImapClient> ConnectAsync(PpmMailbox box, CancellationToken cancellationToken = default)
        {
            var client = new ImapClient();

            if (Global.Vars.Cfg.ppmImapAllowInvalidCert)
                client.ServerCertificateValidationCallback = (_, _, _, _) => true;

            try
            {
                await client.ConnectAsync(
                    Global.Vars.Cfg.ppmImapHost,
                    Global.Vars.Cfg.ppmImapPort,
                    SecureSocketOptions.SslOnConnect,
                    cancellationToken).ConfigureAwait(false);

                await client.AuthenticateAsync(box.Email, box.Password, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }

            return client;
        }

        public async Task<(bool ok, string error)> DeleteAsync(PpmMailbox box)
        {
            if (!Global.Vars.Cfg.ppmEnabled) return (false, "PPM отключён в конфигурации");

            var (ok, output) = await _mail.DelAsync(box.Email);
            if (!ok)
                return (false, output);

            try
            {
                await DataBase.MarkPpmMailboxDeleted(box.Id);
            }
            catch (Exception ex)
            {
                await LoggingService.LogCriticalAsync(
                    LogSource,
                    $"Ящик {box.Email} удалён на сервере, но запись id={box.Id} осталась активной в БД, нужна ручная сверка",
                    ex);
                return (false, "Ящик удалён, но запись в БД не обновилась, сообщи администратору");
            }

            return (true, null);
        }

        private async Task CompensateAsync(string email)
        {
            try
            {
                var (ok, output) = await _mail.DelAsync(email);
                if (ok)
                    return;

                throw new InvalidOperationException(output);
            }
            catch (Exception ex)
            {
                await LoggingService.LogCriticalAsync(LogSource, $"Компенсация не удалась, ящик {email} остался без записи в БД", ex);
            }
        }

        public async Task<List<PpmMessageView>> ReadInboxAsync(PpmMailbox box, int max = 5)
        {
            if (!Global.Vars.Cfg.ppmEnabled) throw new InvalidOperationException("PPM отключён в конфигурации");
            var result = new List<PpmMessageView>();
            using var client = await ConnectAsync(box).ConfigureAwait(false);

            await CollectAsync(client.Inbox, null, result, max).ConfigureAwait(false);

            foreach (var special in new[] { SpecialFolder.Junk, SpecialFolder.All })
            {
                var folder = TryGetSpecial(client, special);

                if (folder is null || folder.FullName == client.Inbox.FullName)
                    continue;

                await CollectAsync(folder, special is SpecialFolder.Junk ? "спам" : folder.Name, result, max)
                    .ConfigureAwait(false);

                if (special is SpecialFolder.Junk)
                    continue;

                break;
            }

            await client.DisconnectAsync(true);

            return result
                .OrderByDescending(message => message.Date)
                .Take(max)
                .ToList();
        }

        public async Task<PpmLimitsSnapshot> GetLimitsSnapshotAsync(string ownerId)
        {
            var permanentUsed = await DataBase.CountPpmPermanent(ownerId).ConfigureAwait(false);
            var (tempUsed, _) = await DataBase.CountPpmTempCreated(ownerId, DateTime.UtcNow.AddDays(-1)).ConfigureAwait(false);

            return new PpmLimitsSnapshot(
                permanentUsed,
                Global.Vars.Cfg.ppmPermanentMax,
                tempUsed,
                Global.Vars.Cfg.ppmTempPerDay,
                Global.Vars.Cfg.ppmTtlMinutes,
                Global.Vars.Cfg.ppmDomain);
        }

        public async Task<List<PpmMessageSummary>> ReadSummariesAsync(PpmMailbox box, int max = 25, CancellationToken cancellationToken = default)
        {
            if (!Global.Vars.Cfg.ppmEnabled) throw new InvalidOperationException("PPM отключён в конфигурации");
            max = Math.Clamp(max, 1, 50);

            var result = new List<PpmMessageSummary>();
            using var client = await ConnectAsync(box, cancellationToken).ConfigureAwait(false);

            await CollectSummariesAsync(client.Inbox, "inbox", null, result, max, cancellationToken).ConfigureAwait(false);

            var junk = TryGetSpecial(client, SpecialFolder.Junk);
            if (junk is not null && junk.FullName != client.Inbox.FullName)
                await CollectSummariesAsync(junk, "junk", "спам", result, max, cancellationToken).ConfigureAwait(false);

            try { await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false); }
            catch (Exception) { }

            return result
                .OrderByDescending(item => item.DateUtc)
                .Take(max)
                .ToList();
        }

        private static async Task CollectSummariesAsync(
            IMailFolder folder,
            string folderKey,
            string folderLabel,
            List<PpmMessageSummary> result,
            int max,
            CancellationToken cancellationToken)
        {
            try { await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false); }
            catch (Exception) { return; }

            if (folder.Count <= 0)
                return;

            var start = Math.Max(0, folder.Count - max);
            var end = folder.Count - 1;
            const MessageSummaryItems items = MessageSummaryItems.UniqueId
                | MessageSummaryItems.Envelope
                | MessageSummaryItems.Flags
                | MessageSummaryItems.PreviewText
                | MessageSummaryItems.BodyStructure;

            IList<IMessageSummary> summaries;
            try { summaries = await folder.FetchAsync(start, end, items, cancellationToken).ConfigureAwait(false); }
            catch (Exception) { return; }

            foreach (var summary in summaries)
            {
                var subject = CollapseSpaces(summary.Envelope?.Subject);
                var preview = NormalizeEmailText(summary.PreviewText);
                if (preview.Length > 180)
                    preview = preview[..180].TrimEnd() + "...";

                result.Add(new PpmMessageSummary(
                    summary.UniqueId.Id,
                    folderKey,
                    folderLabel,
                    FormatSender(summary.Envelope?.From),
                    string.IsNullOrWhiteSpace(subject) ? "(без темы)" : subject,
                    (summary.Envelope?.Date ?? DateTimeOffset.UtcNow).ToUniversalTime(),
                    !(summary.Flags?.HasFlag(MessageFlags.Seen) ?? false),
                    summary.Attachments.Any(),
                    preview));
            }
        }

        public async Task<PpmMessageDetail> ReadMessageDetailAsync(
            PpmMailbox box,
            string folderKey,
            uint uid,
            CancellationToken cancellationToken = default)
        {
            if (!Global.Vars.Cfg.ppmEnabled) throw new InvalidOperationException("PPM отключён в конфигурации");

            using var client = await ConnectAsync(box, cancellationToken).ConfigureAwait(false);
            var isJunk = string.Equals(folderKey, "junk", StringComparison.OrdinalIgnoreCase);
            var folder = isJunk ? TryGetSpecial(client, SpecialFolder.Junk) : client.Inbox;
            if (folder is null)
                return null;

            var openedRw = false;
            try
            {
                await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
                openedRw = true;
            }
            catch (Exception)
            {
                try { await folder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false); }
                catch (Exception) { return null; }
            }

            var uniqueId = new UniqueId(uid);
            MimeMessage message;
            try
            {
                message = await folder.GetMessageAsync(uniqueId, cancellationToken).ConfigureAwait(false);
            }
            catch (MessageNotFoundException)
            {
                return null;
            }

            if (openedRw)
            {
                try { await folder.AddFlagsAsync(uniqueId, MessageFlags.Seen, true, cancellationToken).ConfigureAwait(false); }
                catch (Exception) { }
            }

            try { await client.DisconnectAsync(true, cancellationToken).ConfigureAwait(false); }
            catch (Exception) { }

            var textBody = ExtractReadableBody(message);
            var htmlBody = SanitizeEmailHtml(message.HtmlBody);
            var subject = CollapseSpaces(message.Subject);
            var attachments = new List<PpmAttachmentInfo>();

            foreach (var part in message.Attachments)
            {
                if (part is MimePart mimePart)
                {
                    long size = 0;
                    if (mimePart.Content is not null)
                    {
                        try
                        {
                            using var ms = new MemoryStream();
                            mimePart.Content.DecodeTo(ms);
                            size = ms.Length;
                        }
                        catch (Exception) { size = 0; }
                    }
                    attachments.Add(new PpmAttachmentInfo(
                        string.IsNullOrWhiteSpace(mimePart.FileName) ? "attachment" : mimePart.FileName,
                        mimePart.ContentType?.MimeType ?? "application/octet-stream",
                        size));
                }
                else if (part is MessagePart msgPart)
                {
                    attachments.Add(new PpmAttachmentInfo(
                        string.IsNullOrWhiteSpace(msgPart.ContentDisposition?.FileName) ? "message.eml" : msgPart.ContentDisposition.FileName,
                        "message/rfc822",
                        0));
                }
            }

            return new PpmMessageDetail(
                uid,
                isJunk ? "junk" : "inbox",
                isJunk ? "спам" : null,
                FormatSender(message.From),
                FormatSender(message.To),
                string.IsNullOrWhiteSpace(subject) ? "(без темы)" : subject,
                message.Date.ToUniversalTime(),
                textBody,
                string.IsNullOrWhiteSpace(htmlBody) ? null : htmlBody,
                ExtractOtpCode(subject, textBody),
                attachments);
        }

        internal static string SanitizeEmailHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return "";

            var cleaned = UnsafeHtmlBlockRegex().Replace(html, "");
            cleaned = InlineEventAttrRegex().Replace(cleaned, "");
            cleaned = UnsafeSchemeRegex().Replace(cleaned, "");
            return cleaned.Trim();
        }

        internal static string ExtractOtpCode(string subject, string textBody)
        {
            var combined = string.Join('\n', new[] { subject, textBody }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(combined))
                return null;

            var lines = combined.Split('\n');
            var keywordCountdown = 0;

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                var hasKeyword = OtpKeywordRegex().IsMatch(line);
                if (hasKeyword)
                    keywordCountdown = 2;

                if (keywordCountdown > 0)
                {
                    var skipYear = line.Contains("copyright", StringComparison.OrdinalIgnoreCase) || line.Contains('©');
                    if (!skipYear)
                    {
                        foreach (Match match in OtpDigitsRegex().Matches(line))
                        {
                            var code = match.Groups["code"].Value;
                            if (IsLikelyYear(code) && !hasKeyword)
                                continue;
                            return code;
                        }

                        if (!hasKeyword || line.Length <= 80)
                        {
                            foreach (Match match in OtpAlphaNumRegex().Matches(line))
                            {
                                var code = match.Groups["code"].Value;
                                if (code.All(char.IsLetterOrDigit))
                                    return code;
                            }
                        }
                    }

                    keywordCountdown--;
                }
            }

            if ((textBody?.Length ?? 0) <= 1200)
            {
                foreach (var rawLine in (textBody ?? "").Split('\n'))
                {
                    var m = StandaloneDigitsLineRegex().Match(rawLine);
                    if (m.Success && !IsLikelyYear(m.Groups["code"].Value))
                        return m.Groups["code"].Value;
                }
            }

            return null;
        }

        private static bool IsLikelyYear(string code) =>
            code.Length == 4 && int.TryParse(code, out var year) && year is >= 2020 and <= 2035;

        private static IMailFolder TryGetSpecial(ImapClient client, SpecialFolder special)
        {
            try { return client.GetFolder(special); }
            catch (Exception) { return null; }
        }

        private static async Task CollectAsync(IMailFolder folder, string label, List<PpmMessageView> result, int max)
        {
            try
            {
                await folder.OpenAsync(FolderAccess.ReadOnly).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            for (int index = folder.Count - 1, taken = 0; index >= 0 && taken < max; index--, taken++)
            {
                var message = await folder.GetMessageAsync(index).ConfigureAwait(false);

                result.Add(new PpmMessageView
                {
                    From = FormatSender(message.From),
                    Subject = CollapseSpaces(message.Subject) is { Length: > 0 } subject ? subject : "(без темы)",
                    Date = message.Date.LocalDateTime,
                    Body = ExtractReadableBody(message),
                    Folder = label
                });
            }
        }

        internal static string FormatSender(InternetAddressList from)
        {
            var mailbox = from?.Mailboxes.FirstOrDefault();
            if (mailbox is not null)
            {
                var name = CollapseSpaces(mailbox.Name);
                var address = mailbox.Address?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, address, StringComparison.OrdinalIgnoreCase))
                    return string.IsNullOrWhiteSpace(address) ? name : $"{name} ({address})";
                if (!string.IsNullOrWhiteSpace(address))
                    return address;
            }

            var raw = CollapseSpaces(from?.ToString());
            return string.IsNullOrWhiteSpace(raw) ? "(неизвестно)" : raw;
        }

        internal static string ExtractReadableBody(MimeMessage message)
        {
            if (message is null)
                return "(пусто)";

            var text = NormalizeEmailText(message.TextBody);
            if (!string.IsNullOrWhiteSpace(text) && (string.IsNullOrWhiteSpace(message.HtmlBody) || !IsHtmlPlaceholder(text)))
                return text;

            if (!string.IsNullOrWhiteSpace(message.HtmlBody))
            {
                var fromHtml = HtmlToPlainText(message.HtmlBody);
                if (!string.IsNullOrWhiteSpace(fromHtml))
                    return fromHtml;
            }

            return string.IsNullOrWhiteSpace(text) ? "(пусто)" : text;
        }

        internal static string HtmlToPlainText(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return "";

            var cleaned = HtmlCommentRegex().Replace(html, "");
            cleaned = HtmlIgnoredBlockRegex().Replace(cleaned, "");
            cleaned = HtmlAnchorRegex().Replace(cleaned, match =>
            {
                var url = WebUtility.HtmlDecode(match.Groups["url"].Value).Trim();
                var labelRaw = HtmlTagRegex().Replace(match.Groups["text"].Value, " ");
                var label = CollapseSpaces(WebUtility.HtmlDecode(labelRaw))
                    .Replace("[", "")
                    .Replace("]", "")
                    .Replace("(", "")
                    .Replace(")", "")
                    .Trim();

                if (url.Length <= MaxInlineLinkLength && !string.IsNullOrWhiteSpace(label) && !string.Equals(label, url, StringComparison.OrdinalIgnoreCase))
                    return $"[{label}]({url})";
                if (string.IsNullOrWhiteSpace(label) && url.Length <= MaxInlineLinkLength)
                    return url;
                return label;
            });
            cleaned = HtmlLineBreakRegex().Replace(cleaned, "\n");
            cleaned = HtmlCellBreakRegex().Replace(cleaned, " ");
            cleaned = HtmlTagRegex().Replace(cleaned, "");
            cleaned = WebUtility.HtmlDecode(cleaned);
            return NormalizeEmailText(cleaned);
        }

        internal static string NormalizeEmailText(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "";

            var text = InvisibleCharsRegex().Replace(raw, "")
                .Replace('\u00A0', ' ')
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Replace("```", "'''");

            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                lines[i] = HorizontalSpacesRegex().Replace(lines[i], " ").Trim();

            var joined = string.Join('\n', lines);
            return ExtraBlankLinesRegex().Replace(joined, "\n\n").Trim();
        }

        private static bool IsHtmlPlaceholder(string text) =>
            text.Length < 200
            && (text.Contains("view this email", StringComparison.OrdinalIgnoreCase)
                || text.Contains("html version", StringComparison.OrdinalIgnoreCase)
                || text.Contains("supports html", StringComparison.OrdinalIgnoreCase)
                || text.Contains("html-верси", StringComparison.OrdinalIgnoreCase)
                || text.Contains("поддерживает html", StringComparison.OrdinalIgnoreCase));

        public Task StartSweeperAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!Global.Vars.Cfg.ppmEnabled || _sweeperCts != null) return Task.CompletedTask;
            _sweeperCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _sweeperTask = Task.Run(() => SweepLoopAsync(_sweeperCts.Token), _sweeperCts.Token);
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            if (_disposed || _sweeperCts == null) return;
            await _sweeperCts.CancelAsync();
            try { await _sweeperTask; }
            catch (OperationCanceledException) when (_sweeperCts.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            try { await StopAsync(); }
            finally
            {
                _disposed = true;
                _sweeperCts?.Dispose();
                _wake.Dispose();
            }
        }

        private async Task SweepLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var hadFailure = false;
                try
                {
                    var expired = await DataBase.GetExpiredPpmMailboxes();
                    var touched = new HashSet<string>();

                    foreach (var (id, email, ownerId) in expired)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (ok, output) = await _mail.DelAsync(email, cancellationToken);
                        if (ok)
                        {
                            await DataBase.MarkPpmMailboxDeleted(id);
                            touched.Add(ownerId);
                        }
                        else
                        {
                            hadFailure = true;
                            await LoggingService.LogWarningAsync(LogSource, $"Не удалось удалить {email}: {output}");
                        }
                    }

                    foreach (var ownerId in touched)
                        await _panels.RefreshAsync(ownerId).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    hadFailure = true;
                    await LoggingService.LogErrorAsync(LogSource, "Ошибка sweeper-цикла", ex);
                }

                await WaitForNextSweepAsync(hadFailure, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task WaitForNextSweepAsync(bool hadFailure, CancellationToken cancellationToken)
        {
            TimeSpan delay;

            try
            {
                var next = await DataBase.GetNextPpmExpiry().ConfigureAwait(false);

                delay = next is null
                    ? IdleSweepDelay
                    : next.Value - DateTime.UtcNow;
            }
            catch (Exception)
            {
                delay = RetrySweepDelay;
            }

            var minDelay = hadFailure ? RetrySweepDelay : MinSweepDelay;
            if (delay < minDelay)
                delay = minDelay;
            else if (delay > IdleSweepDelay)
                delay = IdleSweepDelay;

            using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _wake.Token);

            try { await Task.Delay(delay, wake.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { ResetWake(); }
        }

        private void PokeSweeper()
        {
            try { _wake.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void ResetWake()
        {
            var fresh = new CancellationTokenSource();
            var old = Interlocked.Exchange(ref _wake, fresh);
            old.Dispose();
        }

        private static string RandomLocalPart()
        {
            const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
            var sb = new StringBuilder(10);
            for (int i = 0; i < 10; i++)
                sb.Append(alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]);
            return sb.ToString();
        }

        private static string RandomPassword()
        {
            const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789!@#$%*";
            var sb = new StringBuilder(24);
            for (int i = 0; i < 24; i++)
                sb.Append(alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]);
            return sb.ToString();
        }
    }
}
