#!/usr/bin/env python3
import json
import os
import re
import shutil
import subprocess
import threading
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from ragent_sec import SecureHandler, SecureThreadingHTTPServer, VERSION, load_tls

TOKEN = os.environ.get("RAGENT_TOKEN", "")
SEARCH_PREFIX = "scsearch1:" if os.environ.get("RAGENT_YT_SOURCE") == "sc" else "ytsearch1:"
PORT = int(os.environ.get("RAGENT_YT_PORT", "8688"))
CACHE = Path(os.environ.get("CACHE_DIRECTORY", "/var/cache/rasub-yt")) / "audio"

RAW_MODE = (os.environ.get("RAGENT_YT_CACHE_MODE", "fixed") or "fixed").strip().lower()
CACHE_MODE = "dynamic" if RAW_MODE in ("dynamic", "dyn", "auto") else "fixed"
CACHE_LIMIT = max(64, int(os.environ.get("RAGENT_YT_CACHE_MB", "1024"))) * 1024 * 1024
DISK_RESERVE_MIN = max(512, int(os.environ.get("RAGENT_YT_FREE_MB", "2048"))) * 1024 * 1024
DISK_RESERVE_PCT = max(1, min(50, int(os.environ.get("RAGENT_YT_FREE_PCT", "10"))))
MAX_DYNAMIC_RESERVE = 10 * 1024 * 1024 * 1024
MIN_HEADROOM = 256 * 1024 * 1024

YTDLP = os.environ.get("RAGENT_YTDLP", "/opt/ragent/bin/yt-dlp")
CREDENTIALS = os.environ.get("CREDENTIALS_DIRECTORY")
COOKIES_SOURCE = Path(CREDENTIALS) / "cookies" if CREDENTIALS else None
COOKIES = CACHE.parent / "cookies.txt"

DOWNLOAD_TIMEOUT = 120
VIDEO_ID = re.compile(r"^(?:[A-Za-z0-9_-]{11}|sc\d{1,20})$")
TYPES = {".webm": "audio/webm", ".m4a": "audio/mp4", ".opus": "audio/ogg", ".mp3": "audio/mpeg"}
AUDIO_FORMAT = "bestaudio[ext=webm]/bestaudio[ext=m4a]/bestaudio"
SC_FORMAT = "bestaudio[ext=opus]/bestaudio[ext=mp3]/bestaudio[ext=m4a]/bestaudio"
SC_TARGET = re.compile(r"^(?:https?://(?:[\w-]+\.)?soundcloud\.com/|scsearch\d*:)", re.IGNORECASE)
YTDLP_VERSION = None
WORKERS = threading.BoundedSemaphore(2)
CACHE_LOCK = threading.Lock()
DOWNLOADS = {}
DOWNLOADS_LOCK = threading.Lock()


def dynamic_reserve(total_bytes):
    pct_reserve = int(total_bytes * DISK_RESERVE_PCT / 100)
    return max(DISK_RESERVE_MIN, min(pct_reserve, MAX_DYNAMIC_RESERVE))


def prepare_cookies():
    if COOKIES_SOURCE is None or not COOKIES_SOURCE.is_file():
        COOKIES.unlink(missing_ok=True)
        return
    COOKIES.parent.mkdir(parents=True, exist_ok=True)
    COOKIES.write_bytes(COOKIES_SOURCE.read_bytes())
    COOKIES.chmod(0o600)


def ytdlp(args, timeout):
    cookies = ["--cookies", str(COOKIES)] if COOKIES.is_file() else []
    with WORKERS:
        return subprocess.run(
            [YTDLP, "--no-playlist", "--no-cache-dir", *cookies, *args],
            capture_output=True,
            text=True,
            timeout=timeout,
        )


def cached(video):
    return next((p for p in CACHE.glob(f"{video}.*") if p.suffix in TYPES), None)


def cache_files():
    if not CACHE.exists():
        return []
    items = []
    for p in CACHE.glob("*"):
        if not p.is_file():
            continue
        try:
            st = p.stat()
            items.append((st.st_mtime, st.st_size, p))
        except OSError:
            pass
    items.sort(key=lambda x: x[0])
    return items


def trim_cache():
    CACHE.mkdir(parents=True, exist_ok=True)
    with CACHE_LOCK:
        files = cache_files()
        if CACHE_MODE == "dynamic":
            usage = shutil.disk_usage(CACHE)
            reserve = dynamic_reserve(usage.total)
            free = usage.free
            for _, size, path in files:
                if free >= reserve:
                    break
                path.unlink(missing_ok=True)
                free += size
        else:
            total = sum(size for _, size, _ in files)
            for _, size, path in files:
                if total <= CACHE_LIMIT:
                    break
                total -= size
                path.unlink(missing_ok=True)


def ensure_space():
    trim_cache()
    usage = shutil.disk_usage(CACHE)
    if usage.free < MIN_HEADROOM:
        raise RuntimeError("на ноде мало свободного места для скачивания трека")


def download(video):
    with DOWNLOADS_LOCK:
        lock = DOWNLOADS.setdefault(video, threading.Lock())
    with lock:
        if (found := cached(video)) is not None:
            found.touch()
            return found
        try:
            fetch(source(video), "yt-dlp не скачал трек")
        finally:
            drop_parts(video)
        if (found := cached(video)) is None:
            raise RuntimeError("yt-dlp не оставил файл")
        return found


def drop_parts(video):
    for part in CACHE.glob(f"{video}.*.part"):
        part.unlink(missing_ok=True)


def source(video):
    return (
        f"https://api.soundcloud.com/tracks/{video[2:]}"
        if video.startswith("sc")
        else f"https://www.youtube.com/watch?v={video}"
    )


def fetch(target, failure):
    ensure_space()
    soundcloud = SC_TARGET.match(target) is not None
    result = ytdlp(
        [
            "--dump-json",
            "--no-simulate",
            "-f",
            SC_FORMAT if soundcloud else AUDIO_FORMAT,
            "-o",
            str(CACHE / ("sc%(id)s.%(ext)s" if soundcloud else "%(id)s.%(ext)s")),
            target,
        ],
        DOWNLOAD_TIMEOUT,
    )
    if result.returncode != 0:
        raise RuntimeError(last_line(result.stderr) or failure)
    trim_cache()
    lines = [line for line in result.stdout.splitlines() if line.startswith("{")]
    return (json.loads(lines[-1]) if lines else {}), result.stderr


def resolve(query):
    if re.match(r"^scsearch:", query, re.IGNORECASE):
        target = f"scsearch1:{query[len('scsearch:'):].strip()}"
    else:
        target = query if re.match(r"^https?://", query) else f"{SEARCH_PREFIX}{query}"
    info, stderr = fetch(target, "yt-dlp не нашёл трек")
    if not info.get("id") and target.startswith("ytsearch1:"):
        target = f"scsearch1:{query}"
        info, stderr = fetch(target, "yt-dlp не нашёл трек")
    video = (f"sc{info.get('id')}" if SC_TARGET.match(target) and info.get("id") else info.get("id")) or ""
    if not VIDEO_ID.match(video):
        raise RuntimeError(last_line(stderr) or "yt-dlp ничего не нашёл по запросу")
    drop_parts(video)
    found = cached(video)
    if found is None:
        raise RuntimeError("yt-dlp не оставил файл")
    return {
        "id": video,
        "ext": found.suffix,
        "title": info.get("title"),
        "uploader": info.get("uploader") or info.get("channel"),
        "duration": info.get("duration"),
        "thumbnail": info.get("thumbnail"),
        "url": info.get("webpage_url") or source(video),
    }


def last_line(text):
    lines = [line.strip() for line in (text or "").splitlines() if line.strip()]
    return lines[-1][:300] if lines else ""


def detect_version():
    global YTDLP_VERSION
    try:
        YTDLP_VERSION = subprocess.run([YTDLP, "--version"], capture_output=True, text=True, timeout=30).stdout.strip() or None
    except (OSError, subprocess.TimeoutExpired):
        YTDLP_VERSION = None


class Handler(SecureHandler):
    def do_GET(self):
        auth = self.authenticate("GET")
        if auth is None:
            return
        _, req_nonce = auth

        url = urlparse(self.path)
        query = parse_qs(url.query)

        if url.path.startswith("/audio/"):
            return self.audio(url.path[len("/audio/"):], req_nonce)

        if url.path == "/health":
            size = sum(sz for _, sz, _ in cache_files())
            usage = shutil.disk_usage(CACHE if CACHE.exists() else "/")
            reserve = dynamic_reserve(usage.total) if CACHE_MODE == "dynamic" else 0
            effective_limit = max(0, usage.free - reserve + size) if CACHE_MODE == "dynamic" else CACHE_LIMIT
            return self.reply_json(
                200,
                {
                    "ok": True,
                    "sub": "rasub_yt",
                    "version": VERSION,
                    "ytdlp": YTDLP_VERSION,
                    "cache": size,
                    "cache_mode": CACHE_MODE,
                    "limit": effective_limit,
                    "reserve": reserve,
                    "disk_free": usage.free,
                    "cookies": COOKIES.is_file(),
                },
                req_nonce,
            )

        if url.path == "/resolve":
            text = first(query, "q").strip()
            if not text:
                return self.reply_json(400, {"error": "пустой запрос"}, req_nonce)
            try:
                return self.reply_json(200, resolve(text), req_nonce)
            except subprocess.TimeoutExpired:
                return self.reply_json(504, {"error": "yt-dlp не уложился по времени"}, req_nonce)
            except (RuntimeError, ValueError) as error:
                return self.reply_json(502, {"error": str(error)}, req_nonce)

        return self.reply_json(404, {"error": "not found"}, req_nonce)

    def audio(self, video, req_nonce):
        if not VIDEO_ID.match(video):
            return self.reply_json(404, {"error": "not found"}, req_nonce)
        try:
            path = download(video)
        except subprocess.TimeoutExpired:
            return self.reply_json(504, {"error": "yt-dlp не уложился по времени"}, req_nonce)
        except RuntimeError as error:
            return self.reply_json(502, {"error": str(error)}, req_nonce)

        self.reply_file(path, TYPES.get(path.suffix, "application/octet-stream"), req_nonce)


def first(query, key):
    return (query.get(key) or [""])[0]


if __name__ == "__main__":
    if not TOKEN:
        raise SystemExit("RAGENT_TOKEN не задан")
    CACHE.mkdir(parents=True, exist_ok=True)
    prepare_cookies()
    ssl_ctx, cert_fp = load_tls()
    threading.Thread(target=detect_version, daemon=True).start()
    SecureThreadingHTTPServer(("0.0.0.0", PORT), Handler, ssl_ctx, TOKEN, cert_fp).serve_forever()
