using sblngavnav6.Data;
using sblngavnav6.Services;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace sblngavnav6.PPM
{
    public sealed class PpmWebServer : IAsyncDisposable
    {
        private const string LogSource = "PPMAN";
        private const string AppResourceName = "sblngavnav6.PPM.Web.PpmMiniApp.html";
        private const int MaxConcurrentRequests = 16;
        private const int MaxBodyBytes = 16 * 1024;
        private const string InitDataHeader = "X-Tg-Init-Data";
        private const string HtmlCsp =
            "default-src 'self'; script-src 'self' 'unsafe-inline' https://telegram.org; " +
            "style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' data: https:; " +
            "frame-ancestors https://web.telegram.org https://webk.telegram.org https://webz.telegram.org https://telegram.org;";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly Lazy<byte[]> AppHtmlBytes = new(LoadAppHtml);

        private readonly PpmService _ppm;
        private readonly PpmPanels _panels;
        private readonly PpmMiniAppAuth _auth;
        private readonly SemaphoreSlim _concurrency = new(MaxConcurrentRequests, MaxConcurrentRequests);
        private readonly ConcurrentDictionary<string, byte> _creating = new(StringComparer.Ordinal);
        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptTask = Task.CompletedTask;
        private bool _disposed;

        public PpmWebServer(PpmService ppm, PpmPanels panels, PpmMiniAppAuth auth)
        {
            _ppm = ppm;
            _panels = panels;
            _auth = auth;
        }

        public void Start(CancellationToken stoppingToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null)
                return;

            if (!Global.Vars.Cfg.ppmEnabled
                || Global.Vars.Cfg.ppmWebPort <= 0
                || string.IsNullOrWhiteSpace(Global.Vars.Cfg.telegramToken))
                return;

            var host = string.IsNullOrWhiteSpace(Global.Vars.Cfg.ppmWebHost) ? "127.0.0.1" : Global.Vars.Cfg.ppmWebHost.Trim();
            var port = Global.Vars.Cfg.ppmWebPort;
            var prefix = $"http://{host}:{port}/";

            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);

            try
            {
                listener.Start();
            }
            catch (Exception ex)
            {
                listener.Close();
                _ = LoggingService.LogWarningAsync(LogSource, $"Не удалось запустить PPM Mini App на {prefix}: {ex.Message}");
                return;
            }

            _listener = listener;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _cts.Token), _cts.Token);
            _ = LoggingService.LogInformationAsync(LogSource, $"PPM Mini App слушает {prefix}");
        }

        public async Task StopAsync()
        {
            var listener = Interlocked.Exchange(ref _listener, null);
            if (listener is null)
                return;

            try { if (_cts is not null) await _cts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }

            try { listener.Stop(); }
            catch (Exception) { }

            try { listener.Close(); }
            catch (Exception) { }

            try { await _acceptTask.ConfigureAwait(false); }
            catch (Exception) { }

            _cts?.Dispose();
            _cts = null;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            await StopAsync().ConfigureAwait(false);
            _concurrency.Dispose();
        }

        private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = HandleGuardedAsync(context, cancellationToken);
            }
        }

        private async Task HandleGuardedAsync(HttpListenerContext context, CancellationToken cancellationToken)
        {
            var acquired = false;
            try
            {
                acquired = await _concurrency.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                if (!acquired)
                {
                    await WriteJsonAsync(context.Response, 503, new { error = "сервер перегружен, попробуй позже" }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await HandleRequestAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                await LoggingService.LogWarningAsync(LogSource, $"PPM Mini App ошибка запроса: {ex.Message}").ConfigureAwait(false);
                try { await WriteJsonAsync(context.Response, 500, new { error = "внутренняя ошибка сервера" }, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
            }
            finally
            {
                if (acquired)
                    _concurrency.Release();
                try { context.Response.Close(); }
                catch (Exception) { }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
        {
            var request = context.Request;
            var response = context.Response;
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["Referrer-Policy"] = "no-referrer";

            var path = request.Url?.AbsolutePath ?? "/";
            var method = request.HttpMethod?.ToUpperInvariant() ?? "GET";

            if (path == "/" && method == "GET")
            {
                response.StatusCode = 200;
                response.ContentType = "text/html; charset=utf-8";
                response.Headers["Content-Security-Policy"] = HtmlCsp;
                response.Headers["Cache-Control"] = "no-cache";
                var html = AppHtmlBytes.Value;
                response.ContentLength64 = html.Length;
                await response.OutputStream.WriteAsync(html, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path == "/health" && method == "GET")
            {
                await WriteJsonAsync(response, 200, new { ok = true }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!path.StartsWith("/api/", StringComparison.Ordinal))
            {
                await WriteJsonAsync(response, 404, new { error = "не найдено" }, cancellationToken).ConfigureAwait(false);
                return;
            }

            response.Headers["Cache-Control"] = "no-store";

            var initData = request.Headers[InitDataHeader];
            var auth = await _auth.AuthenticateAsync(initData, cancellationToken).ConfigureAwait(false);
            if (!auth.Ok)
            {
                await WriteJsonAsync(response, auth.StatusCode, new { error = auth.Error }, cancellationToken).ConfigureAwait(false);
                return;
            }

            var ownerId = auth.DiscordUserId.ToString();

            if (path == "/api/me" && method == "GET")
            {
                var limits = await _ppm.GetLimitsSnapshotAsync(ownerId).ConfigureAwait(false);
                await WriteJsonAsync(response, 200, new
                {
                    displayName = auth.DisplayName,
                    limits,
                    imapHost = Global.Vars.Cfg.ppmImapHost,
                    imapPort = Global.Vars.Cfg.ppmImapPort
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path == "/api/boxes" && method == "GET")
            {
                var boxes = await DataBase.GetUserPpmMailboxes(ownerId).ConfigureAwait(false);
                var limits = await _ppm.GetLimitsSnapshotAsync(ownerId).ConfigureAwait(false);
                await WriteJsonAsync(response, 200, new
                {
                    boxes = boxes.Select(box => ToBoxDto(box, includePassword: box.IsPermanent)),
                    limits
                }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path == "/api/boxes" && method == "POST")
            {
                await HandleCreateBoxAsync(request, response, ownerId, cancellationToken).ConfigureAwait(false);
                return;
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 3 && segments[0] == "api" && segments[1] == "boxes" && int.TryParse(segments[2], out var boxId))
            {
                var (box, denyStatus, denyError) = await ResolveOwnedBoxAsync(boxId, ownerId).ConfigureAwait(false);
                if (box is null)
                {
                    await WriteJsonAsync(response, denyStatus, new { error = denyError }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (segments.Length == 3 && method == "DELETE")
                {
                    var (ok, error) = await _ppm.DeleteAsync(box).ConfigureAwait(false);
                    if (!ok)
                    {
                        await WriteJsonAsync(response, 400, new { error = error ?? "не удалось удалить ящик" }, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (ulong.TryParse(ownerId, out var ownerUlong))
                        _ = _panels.RefreshAsync(ownerUlong);

                    await WriteJsonAsync(response, 200, new { ok = true }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (segments.Length == 4 && segments[3] == "messages" && method == "GET")
                {
                    try
                    {
                        var messages = await _ppm.ReadSummariesAsync(box, 25, cancellationToken).ConfigureAwait(false);
                        await WriteJsonAsync(response, 200, new { messages }, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await WriteJsonAsync(response, 502, new { error = $"ошибка IMAP: {ex.Message}" }, cancellationToken).ConfigureAwait(false);
                    }
                    return;
                }

                if (segments.Length == 5 && segments[3] == "messages" && uint.TryParse(segments[4], out var uid) && method == "GET")
                {
                    var folder = request.QueryString["folder"] ?? "inbox";
                    try
                    {
                        var message = await _ppm.ReadMessageDetailAsync(box, folder, uid, cancellationToken).ConfigureAwait(false);
                        if (message is null)
                        {
                            await WriteJsonAsync(response, 404, new { error = "письмо не найдено" }, cancellationToken).ConfigureAwait(false);
                            return;
                        }
                        await WriteJsonAsync(response, 200, new { message }, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await WriteJsonAsync(response, 502, new { error = $"ошибка IMAP: {ex.Message}" }, cancellationToken).ConfigureAwait(false);
                    }
                    return;
                }
            }

            await WriteJsonAsync(response, 404, new { error = "не найдено" }, cancellationToken).ConfigureAwait(false);
        }

        private async Task HandleCreateBoxAsync(
            HttpListenerRequest request,
            HttpListenerResponse response,
            string ownerId,
            CancellationToken cancellationToken)
        {
            var body = await ReadBodyAsync(request, MaxBodyBytes, cancellationToken).ConfigureAwait(false);
            if (body is null)
            {
                await WriteJsonAsync(response, 413, new { error = "слишком большой запрос" }, cancellationToken).ConfigureAwait(false);
                return;
            }

            CreateBoxRequest payload;
            try
            {
                payload = string.IsNullOrWhiteSpace(body)
                    ? new CreateBoxRequest(false, null, null)
                    : JsonSerializer.Deserialize<CreateBoxRequest>(body, JsonOptions) ?? new CreateBoxRequest(false, null, null);
            }
            catch (JsonException)
            {
                await WriteJsonAsync(response, 400, new { error = "некорректный JSON" }, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!_creating.TryAdd(ownerId, 0))
            {
                await WriteJsonAsync(response, 429, new { error = "ящик уже создаётся, подожди пару секунд" }, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                var (ok, box, error, ready) = await _ppm.CreateAsync(ownerId, payload.Permanent, payload.Local, payload.Password).ConfigureAwait(false);
                if (!ok)
                {
                    await WriteJsonAsync(response, 400, new { error = error ?? "не удалось создать ящик" }, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (ulong.TryParse(ownerId, out var ownerUlong))
                    _ = _panels.RefreshAsync(ownerUlong);

                await WriteJsonAsync(response, 200, new
                {
                    ok = true,
                    ready,
                    box = ToBoxDto(box, includePassword: box.IsPermanent)
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _creating.TryRemove(ownerId, out _);
            }
        }

        private static async Task<(DataRoots.PpmMailbox Box, int Status, string Error)> ResolveOwnedBoxAsync(int id, string ownerId)
        {
            var box = await DataBase.GetPpmMailboxById(id).ConfigureAwait(false);
            if (box is null)
                return (null, 404, "ящик не найден или уже удалён");

            if (!string.Equals(box.OwnerId, ownerId, StringComparison.Ordinal))
                return (null, 403, "это не твой ящик");

            return (box, 200, null);
        }

        private static object ToBoxDto(DataRoots.PpmMailbox box, bool includePassword) => new
        {
            id = box.Id,
            email = box.Email,
            isPermanent = box.IsPermanent,
            createdAt = ToUtcIso(box.CreatedAt),
            expiresAt = box.ExpiresAt.HasValue ? ToUtcIso(box.ExpiresAt.Value) : null,
            password = includePassword ? box.Password : null
        };

        private static string ToUtcIso(DateTime value)
        {
            var utc = value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
            return utc.ToString("O");
        }

        private static async Task<string> ReadBodyAsync(HttpListenerRequest request, int maxBytes, CancellationToken cancellationToken)
        {
            if (request.ContentLength64 > maxBytes)
                return null;

            using var ms = new MemoryStream();
            var buffer = new byte[4096];
            int total = 0;

            while (true)
            {
                var read = await request.InputStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                    break;

                total += read;
                if (total > maxBytes)
                    return null;

                ms.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload, CancellationToken cancellationToken)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        private static byte[] LoadAppHtml()
        {
            using var stream = typeof(PpmWebServer).Assembly.GetManifestResourceStream(AppResourceName);
            if (stream is null)
                return Encoding.UTF8.GetBytes("<!doctype html><html><body>PPM Mini App resource missing</body></html>");

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        private sealed record CreateBoxRequest(bool Permanent, string Local, string Password);
    }
}
