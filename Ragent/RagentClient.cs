using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace sblngavnav6.Ragent;

public sealed record RagentResponse(bool Ok, HttpStatusCode? Status, string Body, string Error, HttpRequestError? Failure = null);

public sealed record RagentDownloadResponse(bool Ok, HttpStatusCode? Status, string ContentType, long BytesWritten, string Error, HttpRequestError? Failure = null);

public sealed class RagentClient : IDisposable
{
    public const string ProtocolVersion = "2";
    public const int SkewSeconds = 60;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    private sealed record PinnedNode(string Fingerprint, HttpClient Client);

    private readonly ConcurrentDictionary<(string Host, int Port), PinnedNode> _pinned = new();
    private readonly SemaphoreSlim _probeLock = new(1, 1);

    public async Task<RagentResponse> GetAsync(
        string rawHost,
        int defaultPort,
        string route,
        string token,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
            return new RagentResponse(false, null, null, "адрес R-AGENT не задан");

        if (string.IsNullOrWhiteSpace(token))
            return new RagentResponse(false, null, null, "не задан Ragent:Token");

        var (host, port) = NormalizeEndpoint(rawHost, defaultPort);
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return new RagentResponse(false, null, null, $"невалидный адрес R-AGENT: {rawHost}");

        var normalizedRoute = NormalizeRoute(route);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (node, hadCached, probeError) = await AcquireNodeAsync((host, port), attempt == 0, cancellationToken).ConfigureAwait(false);
            if (node is null)
                return new RagentResponse(false, null, null, probeError);

            var nonce = CreateNonce();
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

            using var request = CreateSignedRequest(host, port, normalizedRoute, ts, nonce, node.Fingerprint, token);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            try
            {
                using var response = await node.Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                var bodyBytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(bodyBytes));

                if (!VerifyResponseHeaders(response, nonce, node.Fingerprint, actualSha, token, out var authError))
                {
                    EvictNode((host, port), node);
                    return new RagentResponse(false, null, null, authError);
                }

                var bodyText = Encoding.UTF8.GetString(bodyBytes);
                return new RagentResponse(
                    response.IsSuccessStatusCode,
                    response.StatusCode,
                    bodyText,
                    response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}");
            }
            catch (HttpRequestException ex) when (attempt == 0 && hadCached && IsTlsOrPinError(ex))
            {
                EvictNode((host, port), node);
                continue;
            }
            catch (HttpRequestException ex)
            {
                if (IsTlsOrPinError(ex))
                    EvictNode((host, port), node);

                return new RagentResponse(false, ex.StatusCode, null, ex.GetBaseException().Message, ex.HttpRequestError);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new RagentResponse(false, null, null, $"таймаут {timeout.TotalSeconds:0}с");
            }
        }

        return new RagentResponse(false, null, null, "не удалось установить доверенное TLS-соединение с агентом");
    }

    public async Task<RagentDownloadResponse> DownloadFileAsync(
        string rawHost,
        int defaultPort,
        string route,
        string token,
        string targetPath,
        TimeSpan timeout,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawHost))
            return new RagentDownloadResponse(false, null, null, 0, "адрес R-AGENT не задан");

        if (string.IsNullOrWhiteSpace(token))
            return new RagentDownloadResponse(false, null, null, 0, "не задан Ragent:Token");

        var (host, port) = NormalizeEndpoint(rawHost, defaultPort);
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return new RagentDownloadResponse(false, null, null, 0, $"невалидный адрес R-AGENT: {rawHost}");

        var normalizedRoute = NormalizeRoute(route);
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (node, hadCached, probeError) = await AcquireNodeAsync((host, port), attempt == 0, cancellationToken).ConfigureAwait(false);
            if (node is null)
                return new RagentDownloadResponse(false, null, null, 0, probeError);

            var nonce = CreateNonce();
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var tmpPath = $"{targetPath}.tmp.{Guid.NewGuid():N}";

            using var request = CreateSignedRequest(host, port, normalizedRoute, ts, nonce, node.Fingerprint, token);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);

            try
            {
                using var response = await node.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var errBytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                    var errSha = Convert.ToHexStringLower(SHA256.HashData(errBytes));
                    if (!VerifyResponseHeaders(response, nonce, node.Fingerprint, errSha, token, out var errAuth))
                    {
                        EvictNode((host, port), node);
                        return new RagentDownloadResponse(false, null, null, 0, errAuth);
                    }

                    return new RagentDownloadResponse(
                        false,
                        response.StatusCode,
                        response.Content.Headers.ContentType?.MediaType,
                        0,
                        Encoding.UTF8.GetString(errBytes));
                }

                if (!TryReadSecurityHeaders(response, out var resTs, out var expectedBodySha, out var resSig, out var headerErr))
                {
                    EvictNode((host, port), node);
                    return new RagentDownloadResponse(false, null, null, 0, headerErr);
                }

                long total = 0;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                await using (var remote = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                await using (var local = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await remote.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (maxBytes > 0 && total > maxBytes)
                            throw new InvalidOperationException($"файл превысил лимит {maxBytes} байт");

                        hasher.AppendData(buffer.AsSpan(0, read));
                        await local.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                    }

                    await local.FlushAsync(cts.Token).ConfigureAwait(false);
                }

                var actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
                if (!FixedTimeEqualsHex(actualSha, expectedBodySha) || !VerifySignature((int)response.StatusCode, resTs, nonce, node.Fingerprint, actualSha, resSig, token))
                {
                    SafeDelete(tmpPath);
                    EvictNode((host, port), node);
                    return new RagentDownloadResponse(false, null, null, 0, "подпись файла от агента не совпала (неверный токен или перехват)");
                }

                File.Move(tmpPath, targetPath, overwrite: true);
                return new RagentDownloadResponse(
                    true,
                    response.StatusCode,
                    response.Content.Headers.ContentType?.MediaType,
                    total,
                    null);
            }
            catch (HttpRequestException ex) when (attempt == 0 && hadCached && IsTlsOrPinError(ex))
            {
                SafeDelete(tmpPath);
                EvictNode((host, port), node);
                continue;
            }
            catch (HttpRequestException ex)
            {
                SafeDelete(tmpPath);
                if (IsTlsOrPinError(ex))
                    EvictNode((host, port), node);

                return new RagentDownloadResponse(false, ex.StatusCode, null, 0, ex.GetBaseException().Message, ex.HttpRequestError);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                SafeDelete(tmpPath);
                return new RagentDownloadResponse(false, null, null, 0, $"таймаут {timeout.TotalSeconds:0}с");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                SafeDelete(tmpPath);
                return new RagentDownloadResponse(false, null, null, 0, ex.Message);
            }
        }

        return new RagentDownloadResponse(false, null, null, 0, "не удалось скачать файл по защищённому каналу");
    }

    private async Task<(PinnedNode Node, bool HadCached, string Error)> AcquireNodeAsync(
        (string Host, int Port) key,
        bool allowCached,
        CancellationToken cancellationToken)
    {
        if (allowCached && _pinned.TryGetValue(key, out var cached))
            return (cached, true, null);

        await _probeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (allowCached && _pinned.TryGetValue(key, out cached))
                return (cached, true, null);

            string fp;
            try
            {
                fp = await ProbeFingerprintAsync(key.Host, key.Port, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, false, $"таймаут TLS {ConnectTimeout.TotalSeconds:0}с");
            }
            catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException)
            {
                return (null, false, ex.GetBaseException().Message);
            }

            var created = new PinnedNode(fp, CreatePinnedClient(fp));
            _pinned[key] = created;
            return (created, false, null);
        }
        finally
        {
            _probeLock.Release();
        }
    }

    private void EvictNode((string Host, int Port) key, PinnedNode expected)
    {
        _pinned.TryRemove(new KeyValuePair<(string Host, int Port), PinnedNode>(key, expected));
    }

    private static async Task<string> ProbeFingerprintAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ConnectTimeout);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);

        byte[] hash = null;
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
        {
            if (cert is not null)
                hash = cert.GetCertHash(HashAlgorithmName.SHA256);
            return cert is not null;
        });

        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "ragent",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, cts.Token).ConfigureAwait(false);

        if (hash is null || hash.Length != 32)
            throw new AuthenticationException("агент не отдал TLS-сертификат");

        return Convert.ToHexStringLower(hash);
    }

    private static HttpClient CreatePinnedClient(string fingerprintHex)
    {
        var expectedBytes = Convert.FromHexString(fingerprintHex);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = ConnectTimeout,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                TargetHost = "ragent",
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null
                    && CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256), expectedBytes)
            }
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        return client;
    }

    private static HttpRequestMessage CreateSignedRequest(
        string host,
        int port,
        string route,
        string ts,
        string nonce,
        string certFp,
        string token)
    {
        var uri = new UriBuilder(Uri.UriSchemeHttps, host, port).Uri;
        var fullUri = new Uri(uri, route);
        var pathAndQuery = fullUri.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped);
        var sig = ComputeRequestSignature("GET", pathAndQuery, ts, nonce, certFp, token);

        var request = new HttpRequestMessage(HttpMethod.Get, fullUri);
        request.Headers.Add("X-Ragent-Ver", ProtocolVersion);
        request.Headers.Add("X-Ragent-Ts", ts);
        request.Headers.Add("X-Ragent-Nonce", nonce);
        request.Headers.Add("X-Ragent-Sig", sig);
        return request;
    }

    private static bool VerifyResponseHeaders(
        HttpResponseMessage response,
        string reqNonce,
        string certFp,
        string actualBodySha256,
        string token,
        out string error)
    {
        if (!TryReadSecurityHeaders(response, out var resTs, out var expectedBodySha, out var resSig, out error))
            return false;

        if (!FixedTimeEqualsHex(actualBodySha256, expectedBodySha))
        {
            error = "контрольная сумма ответа агента не совпала";
            return false;
        }

        if (!VerifySignature((int)response.StatusCode, resTs, reqNonce, certFp, actualBodySha256, resSig, token))
        {
            error = "подпись ответа агента не совпала (неверный токен или перехват)";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryReadSecurityHeaders(
        HttpResponseMessage response,
        out string resTs,
        out string bodySha256,
        out string resSig,
        out string error)
    {
        resTs = null;
        bodySha256 = null;
        resSig = null;

        if (!TryHeader(response.Headers, "X-Ragent-Ver", out var ver) || ver != ProtocolVersion)
        {
            error = "агент ответил без подписи v2 (обнови ragent)";
            return false;
        }

        if (!TryHeader(response.Headers, "X-Ragent-Ts", out resTs)
            || !long.TryParse(resTs, out var tsSec)
            || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - tsSec) > SkewSeconds)
        {
            error = "просроченная или некорректная метка времени в ответе агента";
            return false;
        }

        if (!TryHeader(response.Headers, "X-Ragent-Body-Sha256", out bodySha256)
            || !TryHeader(response.Headers, "X-Ragent-Res-Sig", out resSig))
        {
            error = "агент не прислал подпись ответа";
            return false;
        }

        error = null;
        return true;
    }

    private static bool VerifySignature(
        int status,
        string resTs,
        string reqNonce,
        string certFp,
        string bodySha256,
        string resSig,
        string token)
    {
        var expected = ComputeResponseSignature(status, resTs, reqNonce, certFp, bodySha256, token);
        return FixedTimeEqualsHex(expected, resSig);
    }

    private static bool TryHeader(HttpResponseHeaders headers, string name, out string value)
    {
        if (headers.TryGetValues(name, out var values))
        {
            value = values.FirstOrDefault()?.Trim();
            return !string.IsNullOrEmpty(value);
        }

        value = null;
        return false;
    }

    private static bool FixedTimeEqualsHex(string expectedLower, string actual)
    {
        if (string.IsNullOrEmpty(expectedLower) || string.IsNullOrEmpty(actual) || expectedLower.Length != actual.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expectedLower),
            Encoding.ASCII.GetBytes(actual.ToLowerInvariant()));
    }

    private static bool IsTlsOrPinError(HttpRequestException ex) =>
        ex.HttpRequestError is HttpRequestError.SecureConnectionError
        or HttpRequestError.ConnectionError
        or HttpRequestError.ResponseEnded
        || ex.GetBaseException() is AuthenticationException;

    private static string CreateNonce()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    private static string NormalizeRoute(string route)
    {
        if (string.IsNullOrWhiteSpace(route))
            return "/";
        return route.StartsWith('/') ? route : "/" + route;
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
    }

    public static (string Host, int Port) NormalizeEndpoint(string rawHost, int defaultPort)
    {
        var raw = (rawHost ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            return (string.Empty, defaultPort);

        var candidate = raw.Contains("://", StringComparison.Ordinal) ? raw : $"https://{raw}";
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return (uri.Host, uri.IsDefaultPort ? defaultPort : uri.Port);

        return (raw, defaultPort);
    }

    public static string ComputeRequestSignature(
        string method,
        string pathAndQuery,
        string ts,
        string nonce,
        string certFp,
        string token) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(token ?? ""),
            Encoding.UTF8.GetBytes($"v2\n{method}\n{pathAndQuery}\n{ts}\n{nonce}\n{certFp}")));

    public static string ComputeResponseSignature(
        int status,
        string resTs,
        string reqNonce,
        string certFp,
        string bodySha256Hex,
        string token) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(token ?? ""),
            Encoding.UTF8.GetBytes($"v2-res\n{status}\n{resTs}\n{reqNonce}\n{certFp}\n{bodySha256Hex}")));

    public void Dispose()
    {
        foreach (var pair in _pinned)
            pair.Value.Client.Dispose();
        _pinned.Clear();
        _probeLock.Dispose();
    }
}
