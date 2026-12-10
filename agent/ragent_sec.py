#!/usr/bin/env python3
import hashlib
import hmac
import json
import os
import socket
import ssl
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

VERSION = "2.0.1"
SKEW = 60
NONCE_TTL = 120
MAX_NONCES = 8192
HANDSHAKE_TIMEOUT = 10
CHUNK = 64 * 1024


def cert_fingerprint(cert_pem):
    der = ssl.PEM_cert_to_DER_cert(cert_pem)
    return hashlib.sha256(der).hexdigest()


def load_tls(cert_env="RAGENT_TLS_CERT", key_env="RAGENT_TLS_KEY"):
    creds = os.environ.get("CREDENTIALS_DIRECTORY")
    cert_path = Path(creds) / "tls_cert" if creds else None
    key_path = Path(creds) / "tls_key" if creds else None

    if cert_path is None or not cert_path.is_file():
        raw_cert = os.environ.get(cert_env, "").strip()
        cert_path = Path(raw_cert) if raw_cert else None
    if key_path is None or not key_path.is_file():
        raw_key = os.environ.get(key_env, "").strip()
        key_path = Path(raw_key) if raw_key else None

    if cert_path is None or not cert_path.is_file():
        raise SystemExit("TLS-сертификат агента не найден (tls_cert / RAGENT_TLS_CERT)")
    if key_path is None or not key_path.is_file():
        raise SystemExit("TLS-ключ агента не найден (tls_key / RAGENT_TLS_KEY)")

    cert_pem = cert_path.read_text(encoding="utf-8")
    cert_fp = cert_fingerprint(cert_pem)

    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    ctx.load_cert_chain(certfile=str(cert_path), keyfile=str(key_path))
    return ctx, cert_fp


class ReplayGuard:
    def __init__(self, ttl=NONCE_TTL, max_entries=MAX_NONCES):
        self._ttl = ttl
        self._max = max_entries
        self._lock = threading.Lock()
        self._seen = {}

    def accept(self, nonce, now=None):
        if not nonce or not (16 <= len(nonce) <= 64):
            return False
        for ch in nonce:
            if ch not in "0123456789abcdef":
                return False

        now = time.time() if now is None else now
        with self._lock:
            if len(self._seen) >= self._max or nonce in self._seen:
                expired = [k for k, exp in self._seen.items() if exp <= now]
                for k in expired:
                    del self._seen[k]

            if nonce in self._seen:
                return False

            if len(self._seen) >= self._max:
                oldest = next(iter(self._seen))
                del self._seen[oldest]

            self._seen[nonce] = now + self._ttl
            return True


def request_digest(method, path, ts, nonce, cert_fp, token):
    payload = f"v2\n{method}\n{path}\n{ts}\n{nonce}\n{cert_fp}".encode("utf-8")
    return hmac.new(token.encode("utf-8"), payload, hashlib.sha256).hexdigest()


def response_digest(status, res_ts, req_nonce, cert_fp, body_sha256, token):
    payload = f"v2-res\n{status}\n{res_ts}\n{req_nonce}\n{cert_fp}\n{body_sha256}".encode("utf-8")
    return hmac.new(token.encode("utf-8"), payload, hashlib.sha256).hexdigest()


def verify_request(method, path, ver, ts, nonce, sig, token, cert_fp, guard):
    if ver != "2" or not token or not cert_fp or not ts or not nonce or not sig:
        return False
    if not ts.isdigit():
        return False
    now = time.time()
    if abs(now - int(ts)) > SKEW:
        return False
    expected = request_digest(method, path, ts, nonce, cert_fp, token)
    if not hmac.compare_digest(expected, sig.lower()):
        return False
    return guard.accept(nonce, now)


def sha256_file(path):
    h = hashlib.sha256()
    with Path(path).open("rb") as f:
        while chunk := f.read(CHUNK):
            h.update(chunk)
    return h.hexdigest()


class SecureThreadingHTTPServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def __init__(self, server_address, handler_class, ssl_context, token, cert_fp):
        self.ssl_context = ssl_context
        self.token = token
        self.cert_fp = cert_fp
        self.replay_guard = ReplayGuard()
        super().__init__(server_address, handler_class)

    def process_request_thread(self, request, client_address):
        try:
            request.settimeout(HANDSHAKE_TIMEOUT)
            tls_sock = self.ssl_context.wrap_socket(request, server_side=True)
            tls_sock.settimeout(None)
        except (ssl.SSLError, OSError, TimeoutError):
            try:
                request.close()
            except OSError:
                pass
            return

        try:
            self.finish_request(tls_sock, client_address)
        except Exception:
            self.handle_error(tls_sock, client_address)
        finally:
            self.shutdown_request(tls_sock)


class SecureHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def authenticate(self, method):
        ver = self.headers.get("X-Ragent-Ver")
        ts = self.headers.get("X-Ragent-Ts")
        nonce = (self.headers.get("X-Ragent-Nonce") or "").lower()
        sig = self.headers.get("X-Ragent-Sig")
        if not verify_request(
            method,
            self.path,
            ver,
            ts,
            nonce,
            sig,
            self.server.token,
            self.server.cert_fp,
            self.server.replay_guard,
        ):
            self.close_connection = True
            return None
        return ts, nonce

    def _send_signed_headers(self, status, content_type, length, body_sha256, req_nonce):
        res_ts = str(int(time.time()))
        res_sig = response_digest(
            status, res_ts, req_nonce, self.server.cert_fp, body_sha256, self.server.token
        )
        self.send_response_only(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(length))
        self.send_header("Connection", "close")
        self.send_header("X-Ragent-Ver", "2")
        self.send_header("X-Ragent-Ts", res_ts)
        self.send_header("X-Ragent-Body-Sha256", body_sha256)
        self.send_header("X-Ragent-Res-Sig", res_sig)
        self.end_headers()
        self.close_connection = True

    def reply_json(self, status, payload, req_nonce):
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        body_sha = hashlib.sha256(body).hexdigest()
        self._send_signed_headers(status, "application/json; charset=utf-8", len(body), body_sha, req_nonce)
        self.wfile.write(body)

    def reply_file(self, path, content_type, req_nonce):
        file_path = Path(path)
        size = file_path.stat().st_size
        body_sha = sha256_file(file_path)
        self._send_signed_headers(200, content_type, size, body_sha, req_nonce)
        with file_path.open("rb") as stream:
            while chunk := stream.read(CHUNK):
                try:
                    self.wfile.write(chunk)
                except (BrokenPipeError, ConnectionResetError, ssl.SSLError, OSError):
                    return

    def send_error(self, code, message=None, explain=None):
        self.close_connection = True

    def log_message(self, fmt, *args):
        pass


def _read_exact(sock, size):
    buf = bytearray()
    while len(buf) < size:
        chunk = sock.recv(size - len(buf))
        if not chunk:
            raise EOFError("Неожиданный конец ответа агента")
        buf.extend(chunk)
    return bytes(buf)


def _read_chunked(sock, initial):
    buf = bytearray(initial)
    out = bytearray()

    def fill():
        chunk = sock.recv(CHUNK)
        if not chunk:
            raise EOFError("Обрыв chunked-ответа агента")
        buf.extend(chunk)

    while True:
        while b"\r\n" not in buf:
            fill()
        line_end = buf.index(b"\r\n")
        size_hex = buf[:line_end].split(b";", 1)[0].strip()
        del buf[: line_end + 2]
        size = int(size_hex, 16)
        if size == 0:
            return bytes(out)
        while len(buf) < size + 2:
            fill()
        out.extend(buf[:size])
        del buf[: size + 2]


def call_local(port, route, cert_path=None):
    token = os.environ.get("RAGENT_TOKEN", "")
    if not token:
        raise RuntimeError("RAGENT_TOKEN не задан")
    if not route.startswith("/"):
        route = "/" + route

    expected_fp = None
    if cert_path:
        p = Path(cert_path)
        if p.is_file():
            expected_fp = cert_fingerprint(p.read_text(encoding="utf-8"))

    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2

    raw = socket.create_connection(("127.0.0.1", int(port)), timeout=30)
    with ctx.wrap_socket(raw, server_hostname="localhost") as tls_sock:
        peer_der = tls_sock.getpeercert(binary_form=True)
        if not peer_der:
            raise RuntimeError("Агент не отдал TLS-сертификат")
        peer_fp = hashlib.sha256(peer_der).hexdigest()
        if expected_fp and not hmac.compare_digest(expected_fp, peer_fp):
            raise RuntimeError("Отпечаток TLS-сертификата не совпал")

        ts = str(int(time.time()))
        nonce = os.urandom(16).hex()
        sig = request_digest("GET", route, ts, nonce, peer_fp, token)
        req = (
            f"GET {route} HTTP/1.1\r\n"
            f"Host: 127.0.0.1:{port}\r\n"
            f"Connection: close\r\n"
            f"X-Ragent-Ver: 2\r\n"
            f"X-Ragent-Ts: {ts}\r\n"
            f"X-Ragent-Nonce: {nonce}\r\n"
            f"X-Ragent-Sig: {sig}\r\n\r\n"
        ).encode("utf-8")
        tls_sock.sendall(req)

        head_buf = bytearray()
        while b"\r\n\r\n" not in head_buf:
            chunk = tls_sock.recv(4096)
            if not chunk:
                break
            head_buf.extend(chunk)
        if b"\r\n\r\n" not in head_buf:
            raise RuntimeError("Пустой HTTP-ответ агента")

        sep = head_buf.index(b"\r\n\r\n")
        head_bytes = bytes(head_buf[:sep])
        tail = bytes(head_buf[sep + 4 :])

        lines = head_bytes.decode("utf-8", "replace").splitlines()
        status_parts = lines[0].split(" ")
        status = int(status_parts[1]) if len(status_parts) > 1 and status_parts[1].isdigit() else 0
        headers = {}
        for line in lines[1:]:
            k, _, v = line.partition(":")
            headers[k.strip().lower()] = v.strip()

        if headers.get("transfer-encoding", "").lower() == "chunked":
            body = _read_chunked(tls_sock, tail)
        elif "content-length" in headers:
            length = int(headers["content-length"])
            body = tail + (_read_exact(tls_sock, length - len(tail)) if len(tail) < length else b"")
            body = body[:length]
        else:
            chunks = [tail]
            while chunk := tls_sock.recv(CHUNK):
                chunks.append(chunk)
            body = b"".join(chunks)

    res_ver = headers.get("x-ragent-ver")
    res_ts = headers.get("x-ragent-ts")
    res_sha = (headers.get("x-ragent-body-sha256") or "").lower()
    res_sig = (headers.get("x-ragent-res-sig") or "").lower()
    actual_sha = hashlib.sha256(body).hexdigest()

    if res_ver != "2" or not res_ts or not res_ts.isdigit() or abs(time.time() - int(res_ts)) > SKEW:
        raise RuntimeError("Некорректные заголовки безопасности ответа агента")
    if not hmac.compare_digest(actual_sha, res_sha):
        raise RuntimeError("Контрольная сумма тела ответа не совпала")
    expected_res_sig = response_digest(status, res_ts, nonce, peer_fp, actual_sha, token)
    if not hmac.compare_digest(expected_res_sig, res_sig):
        raise RuntimeError("Подпись ответа агента не совпала")

    return status, body


if __name__ == "__main__":
    if len(sys.argv) < 4 or sys.argv[1] != "call":
        raise SystemExit("Использование: ragent_sec.py call <port> <route> [cert_path]")
    port_arg = int(sys.argv[2])
    route_arg = sys.argv[3]
    cert_arg = sys.argv[4] if len(sys.argv) > 4 else None
    try:
        st, raw_body = call_local(port_arg, route_arg, cert_arg)
    except Exception as exc:
        print(str(exc), file=sys.stderr)
        raise SystemExit(1)
    sys.stdout.buffer.write(raw_body)
    if st >= 400:
        raise SystemExit(1)
