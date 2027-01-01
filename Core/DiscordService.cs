using Discord;
using Discord.WebSocket;
using DiscordTelegramFrontier;
using Microsoft.Extensions.DependencyInjection;
using sblngavnav6.Audio8;
using sblngavnav6.Commands;
using sblngavnav6.Data;
using sblngavnav6.GVR;
using sblngavnav6.PPM;
using sblngavnav6.Remna;
using sblngavnav6.Services;
using sblngavnav6.TwitchService;
using System.Runtime.InteropServices;
using static sblngavnav6.Common.Utils.Time;

namespace sblngavnav6.Core
{
    public sealed class DiscordService
    {
        private readonly object _readyLock = new();
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string _readyFile = Environment.GetEnvironmentVariable("SBLN_READY_FILE");
        private ServiceProvider _services;
        private DiscordSocketClient _client;
        private CommandHandler _commandHandler;
        private InteractionHandler _interHandler;
        private Audio8Runtime _audio;
        private StreamMonoService _streams;
        private PpmService _ppm;
        private PpmWebServer _ppmWeb;
        private FrontierService _frontier;
        private WelcomeService _welcome;
        private PaginatorService _pager;
        private RemnaWatchService _remnaWatch;
        private PortalService _portal;
        private Task _frontierTask = Task.CompletedTask;
        private CancellationTokenSource _readyGraceCts;
        private bool _started;
        private volatile bool _stopping;
        private int _running;

        private static readonly TimeSpan ReadyGrace = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan FrontierRetryDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan FrontierReportInterval = TimeSpan.FromMinutes(10);

        public async Task RunAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _running, 1) != 0)
                throw new InvalidOperationException("DiscordService уже запущен");

            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var shutdownDone = new ManualResetEventSlim(false);
            void Cancel()
            {
                _stopping = true;
                try { stopping.Cancel(); }
                catch (ObjectDisposedException) { }
                catch (AggregateException ex) { Console.Error.WriteLine($"Ошибка отмены фоновых задач: {ex}"); }
            }
            void OnCancelKeyPress(object sender, ConsoleCancelEventArgs args)
            {
                args.Cancel = true;
                Cancel();
            }
            void OnProcessExit(object sender, EventArgs args)
            {
                Cancel();
                shutdownDone.Wait(TimeSpan.FromSeconds(25));
            }

            using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                Cancel();
            });
            Console.CancelKeyPress += OnCancelKeyPress;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

            try
            {
                SetReady(false);

                if (!await DataBase.CanConnect())
                    throw new InvalidOperationException("Старт без БД невозможен");

                stopping.Token.ThrowIfCancellationRequested();
                _services = new ServiceCollection().AddBotServices().BuildServiceProvider();
                _client = _services.GetRequiredService<DiscordSocketClient>();
                _client.Log += LogAsync;
                _client.Ready += OnReadyAsync;
                _client.Disconnected += OnDisconnectedAsync;
                _client.Connected += OnConnectedAsync;

                _commandHandler = _services.GetRequiredService<CommandHandler>();
                _interHandler = _services.GetRequiredService<InteractionHandler>();
                _audio = _services.GetRequiredService<Audio8Runtime>();
                _welcome = _services.GetRequiredService<WelcomeService>();
                _ppm = _services.GetRequiredService<PpmService>();
                _ppmWeb = _services.GetRequiredService<PpmWebServer>();
                _pager = _services.GetRequiredService<PaginatorService>();
                _remnaWatch = _services.GetRequiredService<RemnaWatchService>();
                _portal = _services.GetRequiredService<PortalService>();
                _frontier = _services.GetRequiredService<FrontierService>();

                await _commandHandler.InitializeAsync();
                await _interHandler.InitializeAsync();
                if (Global.Vars.Cfg.twitchEnabled)
                {
                    await DataBase.DownloadStreamers();
                    _streams = _services.GetRequiredService<StreamMonoService>();
                }

                stopping.Token.ThrowIfCancellationRequested();
                await _client.LoginAsync(TokenType.Bot, Global.Vars.Cfg.token);
                await _client.StartAsync();
                await _ready.Task.WaitAsync(TimeSpan.FromSeconds(90), stopping.Token);

                _frontierTask = KeepFrontierAsync(stopping.Token);

                try { await StatusPanel.ApplyAsync(_client, await DataBase.GetLastStatus()); }
                catch (Exception ex) { await LoggingService.LogErrorAsync("EXSRV", "Не удалось восстановить статус", ex); }

                try
                {
                    var gvrDb = _services.GetRequiredService<GVRDb>();
                    var gvrSettings = _services.GetRequiredService<GVRSettingsStore>();

                    gvrSettings.LoadAll(await gvrDb.LoadAllSettingsAsync(stopping.Token));
                    _commandHandler.SyncAllSchedules();
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
                catch (Exception ex) { await LoggingService.LogErrorAsync("EXSRV", "Не удалось загрузить настройки говорилки", ex); }

                stopping.Token.ThrowIfCancellationRequested();
                if (_streams != null)
                {
                    try { await _streams.CreateStreamMonoAsync(stopping.Token); }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
                    catch (Exception ex) { await LoggingService.LogErrorAsync("EXSRV", "Не удалось запустить Twitch-монитор", ex); }
                }

                await _audio.StartAsync(stopping.Token);
                _pager.StartCleanup(stopping.Token);
                _remnaWatch.Start(stopping.Token);
                _portal.Start(stopping.Token);
                await _ppm.StartSweeperAsync(stopping.Token);
                _ppmWeb.Start(stopping.Token);

                lock (_readyLock)
                {
                    _started = true;
                    SetReady(_client.ConnectionState == ConnectionState.Connected);
                }
                await Task.Delay(Timeout.Infinite, stopping.Token);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                await LoggingService.LogErrorAsync("EXSRV", "Ошибка запуска или работы бота", ex);
            }
            finally
            {
                try
                {
                    Cancel();
                    CancelNotReady();
                    lock (_readyLock)
                    {
                        _started = false;
                        SetReady(false);
                    }
                    await ShutdownAsync();
                }
                finally
                {
                    Console.CancelKeyPress -= OnCancelKeyPress;
                    AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                    shutdownDone.Set();
                }
            }
        }

        private async Task ShutdownAsync()
        {
            try
            {
                await ShutdownStepAsync("Лог завершения", () => LoggingService.LogInformationAsync("EXSRV", "Завершение работы..."));

                if (_client != null)
                {
                    _client.Ready -= OnReadyAsync;
                    _client.Disconnected -= OnDisconnectedAsync;
                    _client.Connected -= OnConnectedAsync;
                }

                foreach (var (name, stop) in BuildShutdownSequence())
                    await ShutdownStepAsync(name, stop);

                if (_client != null)
                    _client.Log -= LogAsync;
            }
            finally
            {
                if (_services != null)
                    await ShutdownStepAsync("Контейнер сервисов", () => _services.DisposeAsync().AsTask());

                await LoggingService.FlushAsync(TimeSpan.FromSeconds(3));
            }
        }

        private async Task KeepFrontierAsync(CancellationToken cancellationToken)
        {
            using var _ = cancellationToken.Register(_frontier.Stop);
            var since = DateTimeOffset.UtcNow;
            var reported = DateTimeOffset.MinValue;
            var attempt = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _frontier.StartAsync();

                    if (attempt > 0)
                        await LoggingService.LogInformationAsync("DTFTG",
                            $"Telegram-мост поднялся, попыток {attempt + 1}, простой {FormatAge(DateTimeOffset.UtcNow - since)}");

                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    attempt++;
                    var now = DateTimeOffset.UtcNow;

                    if (now - reported >= FrontierReportInterval)
                    {
                        reported = now;
                        await LoggingService.LogWarningAsync("DTFTG",
                            $"Telegram-мост недоступен, попыток {attempt}, простой {FormatAge(now - since)}, повторяю",
                            attempt == 1 ? ex : null);
                    }
                }

                var delay = TimeSpan.FromSeconds(Math.Min(FrontierRetryDelay.TotalSeconds, 5 * Math.Pow(2, attempt - 1)));
                try { await Task.Delay(delay, cancellationToken); }
                catch (OperationCanceledException) { return; }
            }
        }

        private IEnumerable<(string Name, Func<Task> Stop)> BuildShutdownSequence()
        {
            yield return ("Telegram retry", () => _frontierTask);

            if (_frontier != null)
                yield return ("Telegram", _frontier.StopAsync);

            if (_interHandler != null)
                yield return ("Interactions", _interHandler.StopAsync);

            if (_commandHandler != null)
                yield return ("CommandHandler", _commandHandler.StopAsync);

            if (_streams != null)
                yield return ("Twitch", _streams.StopAsync);

            if (_welcome != null)
                yield return ("Welcome", _welcome.StopAsync);

            if (_ppmWeb != null)
                yield return ("PPM Mini App", _ppmWeb.StopAsync);

            if (_ppm != null)
                yield return ("PPM", _ppm.StopAsync);

            if (_remnaWatch != null)
                yield return ("Remnawave watch", _remnaWatch.StopAsync);

            if (_portal != null)
                yield return ("Portal", _portal.StopAsync);

            if (_pager != null)
                yield return ("Paginator cleanup", _pager.StopCleanupAsync);

            if (_audio != null)
                yield return ("Audio8", _audio.StopAsync);

            if (_client != null)
            {
                yield return ("Discord Stop", _client.StopAsync);
                yield return ("Discord Logout", _client.LogoutAsync);
            }
        }

        private static async Task ShutdownStepAsync(string name, Func<Task> stop)
        {
            try { await stop(); }
            catch (Exception ex) { await LoggingService.LogErrorAsync("EXSRV", $"Ошибка завершения: {name}", ex); }
        }

        private Task OnReadyAsync()
        {
            lock (_readyLock)
            {
                _ready.TrySetResult();
                if (_started) SetReady(true);
            }
            return Task.CompletedTask;
        }

        private Task OnDisconnectedAsync(Exception exception)
        {
            ScheduleNotReady();
            return Task.CompletedTask;
        }

        private Task OnConnectedAsync()
        {
            CancelNotReady();

            lock (_readyLock)
            {
                if (_started)
                    SetReady(_client.ConnectionState == ConnectionState.Connected);
            }

            return Task.CompletedTask;
        }

        private void ScheduleNotReady()
        {
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            DisposeGraceCts(Interlocked.Exchange(ref _readyGraceCts, cts));

            _ = Task.Run(async () =>
            {
                try { await Task.Delay(ReadyGrace, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                lock (_readyLock) SetReady(false);
            });
        }

        private void CancelNotReady() => DisposeGraceCts(Interlocked.Exchange(ref _readyGraceCts, null));

        private static void DisposeGraceCts(CancellationTokenSource cts)
        {
            if (cts is null) return;

            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        private void SetReady(bool value)
        {
            if (string.IsNullOrWhiteSpace(_readyFile)) return;
            try
            {
                if (value) File.WriteAllText(_readyFile, "ready");
                else File.Delete(_readyFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Не удалось обновить readiness-файл: {ex.Message}");
            }
        }

        private Task LogAsync(LogMessage log)
            => _stopping && log.Exception is OperationCanceledException
                ? Task.CompletedTask
                : LoggingService.LogDiscordAsync(log);
    }
}
