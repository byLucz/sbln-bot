using Discord;
using Discord.Commands;
using Discord.Net;
using Discord.WebSocket;
using DiscordTelegramFrontier;
using Microsoft.Extensions.DependencyInjection;
using sblngavnav6.Common;
using sblngavnav6.Data;
using sblngavnav6.GVR;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using static sblngavnav6.Common.Utils.Text;

namespace sblngavnav6.Core
{
    public sealed class CommandHandler : IDisposable, IAsyncDisposable
    {
        private static readonly TimeSpan CollectionTickInterval = TimeSpan.FromMinutes(1);

        private readonly DiscordSocketClient _client;
        private static readonly Regex ArgLabelRegex = new(@"[<\[][^>\]]+[>\]]", RegexOptions.Compiled);
        private static string[] _commandNames = [];

        private readonly CommandService _commands;
        private readonly IServiceProvider _services;
        private readonly GVRSettingsStore _gvrSettings;
        private readonly GVRMessagesHandler _gvrMessages;
        private readonly CancellationTokenSource _stopping = new();
        private readonly ConcurrentDictionary<ulong, MailReplyRoute> _mailReplyRoutes = new();
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _nextCollections = new();
        private readonly Lock _timerLock = new();

        private Task _timerTask = Task.CompletedTask;

        private bool _eventsHooked;
        private bool _timerStarted;
        private bool _stopped;
        private bool _disposed;
        private long _commandsOk;
        private long _commandsFailed;
        private sealed record MailReplyRoute(ulong SenderId, ulong RecipientId, bool IsAnonymous, DateTimeOffset CreatedAt);

        public long CommandsExecuted => Interlocked.Read(ref _commandsOk);

        public long CommandsFailed => Interlocked.Read(ref _commandsFailed);

        public CommandHandler(IServiceProvider services, GVRSettingsStore gvrSettings)
        {
            _services = services;
            _gvrSettings = gvrSettings;

            _commands = services.GetRequiredService<CommandService>();
            _client = services.GetRequiredService<DiscordSocketClient>();
            _gvrMessages = services.GetRequiredService<GVRMessagesHandler>();

            HookEvents();
        }

        public void SyncAllSchedules()
        {
            var now = DateTimeOffset.UtcNow;
            var active = new HashSet<ulong>();

            foreach (var cfg in _gvrSettings.GetAll())
            {
                if (!IsCollectable(cfg))
                    continue;

                active.Add(cfg.GuildId);
                var intervalMs = GVRConfig.ClampIntervalMs(cfg.IntervalMs);
                _nextCollections.TryAdd(cfg.GuildId, now.AddMilliseconds(intervalMs));
            }

            foreach (var guildId in _nextCollections.Keys.ToArray())
            {
                if (!active.Contains(guildId))
                    _nextCollections.TryRemove(guildId, out _);
            }
        }

        public void RescheduleGuild(ulong guildId, GVRConfig cfg)
        {
            if (cfg is null || !IsCollectable(cfg))
            {
                _nextCollections.TryRemove(guildId, out _);
                return;
            }

            var intervalMs = GVRConfig.ClampIntervalMs(cfg.IntervalMs);
            _nextCollections[guildId] = DateTimeOffset.UtcNow.AddMilliseconds(intervalMs);
        }

        public DateTimeOffset? GetNextCollection(ulong? guildId = null)
        {
            lock (_timerLock)
            {
                if (_stopped || !Global.Vars.Cfg.gvrEnabled)
                    return null;
            }

            if (guildId is { } gid)
                return _nextCollections.TryGetValue(gid, out var exact) ? exact : null;

            DateTimeOffset? earliest = null;
            foreach (var at in _nextCollections.Values)
            {
                if (earliest is null || at < earliest.Value)
                    earliest = at;
            }

            return earliest;
        }

        public DateTimeOffset? NextCollection => GetNextCollection(null);

        private static bool IsCollectable(GVRConfig cfg) =>
            cfg.GuildId != 0 && cfg.Enabled && cfg.SourceChannelId != 0 && cfg.Collection > 0 && cfg.IntervalMs > 0;

        public void RegisterMailReplyRoute(ulong sentMessageId, ulong senderId, ulong recipientId, bool isAnonymous)
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-10);
            foreach (var pair in _mailReplyRoutes.ToArray())
            {
                if (pair.Value.CreatedAt < cutoff)
                    _mailReplyRoutes.TryRemove(pair);
            }

            _mailReplyRoutes[sentMessageId] = new MailReplyRoute(senderId, recipientId, isAnonymous, DateTimeOffset.UtcNow);
        }

        public async Task InitializeAsync()
        {
            _commands.AddFrontierUserReaders();

            await _commands.AddModulesAsync(
                assembly: Assembly.GetEntryAssembly(),
                services: _services);

            if (!Global.Vars.Cfg.gvrEnabled)
            {
                await _commands.RemoveModuleAsync<GVRCommands>();
                await _commands.RemoveModuleAsync<GVRConfigCommands>();
            }

            _commandNames = _commands.Commands
                .SelectMany(command => command.Aliases)
                .Select(alias => alias.ToLowerInvariant())
                .Distinct()
                .ToArray();
        }

        private void HookEvents()
        {
            if (_eventsHooked)
                return;

            _commands.CommandExecuted += CommandExecutedAsync;
            _commands.Log += LogAsync;
            _client.MessageReceived += HandleMessageAsync;
            _client.Ready += OnClientReadyAsync;

            _eventsHooked = true;
        }

        private void UnhookEvents()
        {
            if (!_eventsHooked)
                return;

            _commands.CommandExecuted -= CommandExecutedAsync;
            _commands.Log -= LogAsync;
            _client.MessageReceived -= HandleMessageAsync;
            _client.Ready -= OnClientReadyAsync;

            _eventsHooked = false;
        }

        private Task HandleMessageAsync(SocketMessage socketMessage)
        {
            if (socketMessage is not SocketUserMessage message || message.Author.IsBot)
                return Task.CompletedTask;

            if (message.Channel is IDMChannel
                && message.Reference?.MessageId.IsSpecified == true
                && _mailReplyRoutes.ContainsKey(message.Reference.MessageId.Value))
            {
                _ = Task.Run(() => DispatchMailReplyAsync(message));
                return Task.CompletedTask;
            }

            var context = new SocketCommandContext(_client, message);

            int characterPos = 0;
            var hasPrefix =
                message.HasStringPrefix(Global.Vars.Cfg.pref1, ref characterPos) ||
                message.HasStringPrefix(Global.Vars.Cfg.pref2, ref characterPos);

            if (hasPrefix)
            {
                _ = Task.Run(() => DispatchCommandAsync(context, message.Author.Id, characterPos));
                return Task.CompletedTask;
            }

            if (Global.Vars.Cfg.gvrEnabled && context.Guild is not null && _gvrSettings.IsEnabled(context.Guild.Id))
                _ = Task.Run(() => TrySendGeneratedAsync(context));

            return Task.CompletedTask;
        }

        private async Task DispatchMailReplyAsync(SocketUserMessage message)
        {
            try
            {
                await TryHandleMailReplyAsync(message);
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync("XMAIL", "Ошибка обработки ответа на почту", ex);
            }
        }

        private async Task DispatchCommandAsync(SocketCommandContext context, ulong userId, int characterPos)
        {
            try
            {
                var result = await _commands.ExecuteAsync(context, characterPos, _services);

                if (result.IsSuccess)
                {
                    Interlocked.Increment(ref _commandsOk);
                }
                else
                {
                    if (result.Error != CommandError.UnknownCommand)
                        Interlocked.Increment(ref _commandsFailed);

                    var reason = result.Error == CommandError.UnknownCommand
                        ? Truncate(CollapseSpaces(context.Message.Content), 120)
                        : result.ErrorReason;
                    if (string.IsNullOrWhiteSpace(reason))
                        reason = result.ErrorReason;

                    await LoggingService.LogInformationAsync(
                        "COMND",
                        $"Команда завершилась с ошибкой. User={userId}, Error={result.Error}, Reason={reason}");
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _commandsFailed);
                await LoggingService.LogErrorAsync("COMND", $"Ошибка выполнения команды. User={userId}", ex);
            }
        }

        private async Task TrySendGeneratedAsync(SocketCommandContext context)
        {
            try
            {
                await _gvrMessages.TrySendGeneratedMessageAsync(context);
            }
            catch (Exception ex)
            {
                await LoggingService.LogErrorAsync("GOVOR", "Не удалось сгенерировать сообщение", ex);
            }
        }

        private async Task<bool> TryHandleMailReplyAsync(SocketUserMessage message)
        {
            if (message.Channel is not IDMChannel)
                return false;

            if (message.Reference?.MessageId.IsSpecified != true)
                return false;

            var referencedMessageId = message.Reference.MessageId.Value;
            if (!_mailReplyRoutes.TryGetValue(referencedMessageId, out var route))
                return false;

            if (message.Author.Id != route.RecipientId)
                return false;

            var sender = _client.GetUser(route.SenderId);
            if (sender == null)
                return false;

            var text = string.IsNullOrWhiteSpace(message.Content) ? "*пустое сообщение*" : message.Content;
            var attachmentLinks = message.Attachments.Any()
                ? string.Join('\n', message.Attachments.Select(a => a.Url))
                : null;

            const string footer = "sbln внутренняя почта📧";

            var fields = new List<EmbedFieldSpec>();

            if (route.IsAnonymous)
            {
                fields.Add(new EmbedFieldSpec("Отправитель:", "Анон", true));
            }
            else
            {
                fields.Add(new EmbedFieldSpec("Отправитель:", message.Author.Username, true));
                fields.Add(new EmbedFieldSpec("Получатель:", sender.Username, true));
            }

            if (!string.IsNullOrWhiteSpace(attachmentLinks))
                fields.Add(new EmbedFieldSpec("Вложения", attachmentLinks));

            var delivered = true;
            try
            {
                await sender.SendMessageAsync(embed: EmbedHandler.Build(new EmbedSpec
                {
                    Title = "📬 Ответ на почту",
                    Description = text,
                    Color = route.IsAnonymous ? Color.DarkGrey : Color.Blue,
                    Fields = fields,
                    Footer = footer
                }));
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.CannotSendMessageToUser)
            {
                delivered = false;
            }

            await message.Channel.SendMessageAsync(embed: EmbedHandler.Build(new EmbedSpec
            {
                Description = delivered ? "✅ Ответ отправлен" : "❌ Не доставлено, у отправителя закрыты ЛС",
                Color = delivered ? Color.Green : Color.Red,
                Footer = footer
            }));

            await LoggingService.LogInformationAsync(
                "XMAIL",
                $"REPLY delivered={delivered} anonymous={route.IsAnonymous} sender={route.SenderId} recipient={route.RecipientId} replier={message.Author.Id} contentLength={message.Content.Length} attachments={message.Attachments.Count}");

            return true;
        }

        private Task CommandExecutedAsync(Optional<CommandInfo> command, ICommandContext context, IResult result)
            => context.Channel is FrontierProxyChannel ? Task.CompletedTask : ReportFailureAsync(command, context, result);

        public static async Task ReportFailureAsync(Optional<CommandInfo> command, ICommandContext context, IResult result)
        {
            if (result.IsSuccess)
                return;

            var prefix = UsedPrefix(context);

            if (!command.IsSpecified)
            {
                if (result.Error == CommandError.UnknownCommand && Suggest(context.Message?.Content, prefix) is { } guess)
                    await context.Channel.SendMessageAsync($"🤔 такой команды нет, может `{prefix}{guess}`?", allowedMentions: AllowedMentions.None);
                return;
            }

            var cmd = command.Value;
            var help = HelpEmbedService.Find(cmd);

            var reason = result.Error switch
            {
                CommandError.BadArgCount or CommandError.ParseFailed or CommandError.ObjectNotFound =>
                    ArgumentProblem(cmd, help, context, result) + UsageHint(cmd, help, prefix),

                CommandError.UnmetPrecondition when !string.IsNullOrWhiteSpace(result.ErrorReason) =>
                    result.ErrorReason,

                CommandError.Exception =>
                    await ExceptionReasonAsync(cmd, result),

                CommandError.Unsuccessful =>
                    "команда не выполнилась",

                _ => string.IsNullOrWhiteSpace(result.ErrorReason)
                    ? result.Error.ToString()
                    : FirstLine(result.ErrorReason)
            };

            await context.Channel.SendMessageAsync(embed: await EmbedHandler.CreateErrorEmbed(cmd.Name, reason));
        }

        public static async Task ReportMissingArgsAsync(ICommandContext context, string commandName, string problem = "не хватает аргументов")
        {
            var prefix = UsedPrefix(context);
            var help = HelpEmbedService.Find(commandName);
            var hint = help is not null
                ? $"\nкак надо: `{prefix}{help.Usage}`" + (help.Example is null ? "" : $"\nпример: `{help.Example}`")
                : string.Empty;

            await context.Channel.SendMessageAsync(embed: await EmbedHandler.CreateErrorEmbed(commandName, problem + hint));
        }

        private static string UsedPrefix(ICommandContext context)
        {
            if (context.Channel is FrontierProxyChannel)
                return "/";

            var content = context.Message?.Content ?? "";
            return new[] { Global.Vars.Cfg.pref1, Global.Vars.Cfg.pref2 }
                .FirstOrDefault(prefix => !string.IsNullOrEmpty(prefix) && content.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                ?? Global.Vars.Cfg.pref2;
        }

        private static string Suggest(string content, string prefix)
        {
            if (string.IsNullOrWhiteSpace(content) || !content.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            var words = content[prefix.Length..].ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                return null;

            string best = null;
            var bestDistance = int.MaxValue;

            foreach (var name in _commandNames)
            {
                var size = name.Count(symbol => symbol == ' ') + 1;
                if (size > words.Length)
                    continue;

                var head = string.Join(' ', words.Take(size));
                var distance = ToRuLayout(head) == name ? 0 : Distance(head, name);
                var allowed = name.Length <= 3 ? 0 : name.Length <= 5 ? 1 : 2;

                if (distance <= allowed && distance < bestDistance)
                {
                    best = name;
                    bestDistance = distance;
                }
            }

            return best;
        }

        private static string ArgumentProblem(CommandInfo cmd, HelpCommand help, ICommandContext context, IResult result)
        {
            var parameters = cmd.Parameters;
            var labels = ArgLabels(help, parameters);
            var tokens = Arguments(cmd, context.Message?.Content);

            for (var i = 0; i < parameters.Count; i++)
            {
                var parameter = parameters[i];
                if (parameter.IsRemainder || parameter.IsMultiple)
                    break;

                if (i >= tokens.Length)
                {
                    if (parameter.IsOptional)
                        continue;
                    return $"не хватает: {labels[i]}";
                }

                var type = Nullable.GetUnderlyingType(parameter.Type) ?? parameter.Type;
                if (IsNumber(type) && !double.TryParse(tokens[i].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    return $"ожидал число вместо `{tokens[i]}`";

                if (result.Error == CommandError.ObjectNotFound && typeof(IUser).IsAssignableFrom(type))
                    return $"не нашёл участника `{tokens[i]}`";
            }

            return result.Error switch
            {
                CommandError.BadArgCount when tokens.Length > parameters.Count && !parameters.Any(p => p.IsRemainder || p.IsMultiple) => "лишние аргументы",
                CommandError.BadArgCount => "не хватает аргументов",
                CommandError.ObjectNotFound => "не нашёл, кого ты имел в виду",
                _ => "не смог разобрать аргументы"
            };
        }

        private static string[] Arguments(CommandInfo cmd, string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return [];

            var text = content.TrimStart();
            var prefix = new[] { Global.Vars.Cfg.pref1, Global.Vars.Cfg.pref2 }
                .FirstOrDefault(value => !string.IsNullOrEmpty(value) && text.StartsWith(value, StringComparison.OrdinalIgnoreCase));
            if (prefix is not null)
                text = text[prefix.Length..];

            var alias = cmd.Aliases.Prepend(cmd.Name)
                .OrderByDescending(value => value.Length)
                .FirstOrDefault(value => text.StartsWith(value, StringComparison.OrdinalIgnoreCase));
            if (alias is not null)
                text = text[alias.Length..];

            return text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }

        private static string[] ArgLabels(HelpCommand help, IReadOnlyList<Discord.Commands.ParameterInfo> parameters)
        {
            var fromHelp = help?.Args is { } args
                ? ArgLabelRegex.Matches(args).Select(match => match.Value).ToArray()
                : [];

            return parameters
                .Select((parameter, i) => fromHelp.Length == parameters.Count ? fromHelp[i] : $"<{FriendlyTypeName(parameter.Type)}>")
                .ToArray();
        }

        private static string UsageHint(CommandInfo cmd, HelpCommand help, string prefix)
        {
            if (help is not null)
                return $"\nкак надо: `{prefix}{help.Usage}`" + (help.Example is null ? "" : $"\nпример: `{help.Example}`");

            if (!cmd.Parameters.Any())
                return string.Empty;

            var args = string.Join(" ", cmd.Parameters.Select(p => p.IsOptional ? $"[{FriendlyTypeName(p.Type)}]" : $"<{FriendlyTypeName(p.Type)}>"));
            return $"\nкак надо: `{prefix}{cmd.Name} {args}`";
        }

        private static async Task<string> ExceptionReasonAsync(CommandInfo cmd, IResult result)
        {
            var code = Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
            var exception = result is ExecuteResult execute ? execute.Exception : null;
            await LoggingService.LogErrorAsync("COMND", $"[{code}] команда {cmd.Name} упала", exception);
            return $"внутренняя ошибка, код `{code}`";
        }

        private static bool IsNumber(Type type) =>
            type == typeof(int) || type == typeof(long) || type == typeof(uint) || type == typeof(ulong) ||
            type == typeof(float) || type == typeof(double) || type == typeof(decimal);

        private static string FriendlyTypeName(Type t)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            if (IsNumber(u)) return "число";
            if (u == typeof(string)) return "текст";
            if (u == typeof(bool)) return "да/нет";
            if (typeof(IUser).IsAssignableFrom(u)) return "@юзер";
            if (u.Name.Contains("Role")) return "@роль";
            if (u.Name.Contains("Channel")) return "#канал";
            return u.Name.ToLower();
        }

        private Task LogAsync(LogMessage log)
        {
            if (log.Exception is CommandException)
                return Task.CompletedTask;

            return LoggingService.LogAsync("COMND", log.Severity, log.Message, log.Exception);
        }

        private Task OnClientReadyAsync() => StartTimerAsync();

        private async Task StartTimerAsync()
        {
            if (!Global.Vars.Cfg.gvrEnabled) return;

            lock (_timerLock)
            {
                if (_timerStarted || _stopped) return;
                _timerStarted = true;
                SyncAllSchedules();
                _timerTask = CollectionLoopAsync(_stopping.Token);
            }

            await LoggingService.LogInformationAsync("GOVOR", "Единый планировщик сбора GVR запущен");
        }

        private async Task CollectionLoopAsync(CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(CollectionTickInterval);

            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                    await ProcessCollectionTickAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        private async Task ProcessCollectionTickAsync(CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;

            foreach (var cfg in _gvrSettings.GetAll())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!IsCollectable(cfg))
                {
                    _nextCollections.TryRemove(cfg.GuildId, out _);
                    continue;
                }

                var intervalMs = GVRConfig.ClampIntervalMs(cfg.IntervalMs);
                var nextAt = _nextCollections.GetOrAdd(cfg.GuildId, _ => now.AddMilliseconds(intervalMs));
                if (now < nextAt)
                    continue;

                _nextCollections[cfg.GuildId] = now.AddMilliseconds(intervalMs);

                try
                {
                    if (_client.GetChannel(cfg.SourceChannelId) is not IMessageChannel channel
                        || (channel as IGuildChannel)?.GuildId != cfg.GuildId)
                    {
                        await LoggingService.LogWarningAsync("GOVOR", $"Канал автосбора {cfg.SourceChannelId} недоступен на g={cfg.GuildId}");
                        continue;
                    }

                    var (added, images, scanned, removed, total) = await _gvrMessages
                        .CollectAsync(channel, (int)cfg.Collection, cancellationToken)
                        .ConfigureAwait(false);

                    await LoggingService.LogInformationAsync(
                        "GOVOR",
                        $"Сбор g={cfg.GuildId}: просмотрено {scanned}, новых {added}, картинок {images}, вычищено {removed}, всего в базе {total}");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await LoggingService.LogCriticalAsync("GOVOR", $"Ошибка автосбора g={cfg.GuildId}", ex);
                }
            }
        }

        public async Task StopAsync()
        {
            if (_disposed) return;
            Task timerTask;
            lock (_timerLock)
            {
                _stopped = true;
                UnhookEvents();
                timerTask = _timerTask;
            }
            await _stopping.CancelAsync();
            await timerTask;
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopAsync(); }
            finally { Dispose(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_timerLock)
            {
                _stopped = true;
                UnhookEvents();
            }
            _stopping.Cancel();
            _stopping.Dispose();
        }
    }
}
