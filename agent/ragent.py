#!/usr/bin/env python3
import importlib
import json
import os
import shutil
import socket
import threading
import time
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from ragent_sec import SecureHandler, SecureThreadingHTTPServer, VERSION, load_tls

NAME = "R-AGENT"
YT_UNIT = Path("/etc/systemd/system/rasub-yt.service")
LEGACY_YT_UNIT = Path("/etc/systemd/system/ragent-yt.service")
TOKEN = os.environ.get("RAGENT_TOKEN", "")
PORT = int(os.environ.get("RAGENT_PORT", "8687"))
STATE = Path(os.environ.get("STATE_DIRECTORY", "/var/lib/ragent"))
CLEAN_START = 15
CLEAN_WAIT = 300
CLEAN_LOCK = threading.Lock()


def load_remna():
    flag = os.environ.get("RAGENT_SUB_REMNA", "").strip().lower()
    if flag in ("0", "false", "no", "off"):
        return None
    if not Path(__file__).with_name("rasub_remna.py").is_file():
        return None
    try:
        return importlib.import_module("rasub_remna")
    except Exception:
        return None


SUB_REMNA = load_remna()


def disk():
    usage = shutil.disk_usage("/")
    return {"total": usage.total, "used": usage.used, "free": usage.free}


def last_clean():
    try:
        return json.loads((STATE / "clean.result").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


def clean():
    with CLEAN_LOCK:
        request, result = STATE / "clean.request", STATE / "clean.result"
        before = result.stat().st_mtime if result.exists() else 0
        request.write_text(str(time.time()), encoding="utf-8")
        started = time.monotonic()
        while time.monotonic() - started < CLEAN_WAIT:
            time.sleep(1)
            if result.exists() and result.stat().st_mtime > before:
                return last_clean()
            if request.exists() and time.monotonic() - started > CLEAN_START:
                request.unlink(missing_ok=True)
                return {"ok": False, "error": "служба очистки не запустилась, обнови агента: sudo ragent update"}
        return {"ok": False, "error": "очистка не уложилась в 5 минут, смотри: journalctl -u ragent-clean"}


class Handler(SecureHandler):
    def do_GET(self):
        auth = self.authenticate("GET")
        if auth is None:
            return
        _, req_nonce = auth

        url = urlparse(self.path)
        query = parse_qs(url.query)

        if url.path == "/health":
            yt_active = YT_UNIT.exists() or LEGACY_YT_UNIT.exists()
            remna_active = SUB_REMNA is not None
            subs = []
            if remna_active:
                subs.append("remna")
            if yt_active:
                subs.append("yt")
            payload = {
                "ok": True,
                "name": NAME,
                "version": VERSION,
                "host": socket.gethostname(),
                "disk": disk(),
                "clean": last_clean(),
                "subs": subs,
                "remna": remna_active,
                "music": yt_active,
            }
            if SUB_REMNA is not None:
                payload.update(SUB_REMNA.health_info())
            return self.reply_json(200, payload, req_nonce)

        if url.path == "/clean":
            return self.reply_json(200, clean(), req_nonce)

        if url.path in ("/scan", "/tspu"):
            if SUB_REMNA is None:
                return self.reply_json(404, {"error": "сабмодуль rasub_remna выключен"}, req_nonce)
            status, payload = SUB_REMNA.handle_get(url.path, query)
            return self.reply_json(status, payload, req_nonce)

        return self.reply_json(404, {"error": "not found"}, req_nonce)


if __name__ == "__main__":
    if not TOKEN:
        raise SystemExit("RAGENT_TOKEN не задан")
    ssl_ctx, cert_fp = load_tls()
    SecureThreadingHTTPServer(("0.0.0.0", PORT), Handler, ssl_ctx, TOKEN, cert_fp).serve_forever()
