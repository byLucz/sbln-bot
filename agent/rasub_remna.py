#!/usr/bin/env python3
import json
import os
import socket
import ssl
import statistics
import struct
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from pathlib import Path

from ragent_sec import VERSION

NAME = "R-AGENT"
TIMEOUT = float(os.environ.get("RAGENT_TIMEOUT", "4"))
WORKERS = int(os.environ.get("RAGENT_WORKERS", "32"))
DOMAINS_FILE = Path(os.environ.get("RAGENT_DOMAINS", Path(__file__).with_name("domains.txt")))
SAMPLES = 3
FINALISTS = 40
SCAN_LOCK = threading.Lock()

CHEBUR_URL = (os.environ.get("RAGENT_CHEBURCHECK_URL") or "https://cheburcheck.ru").strip().rstrip("/")
if not (CHEBUR_URL.startswith("http://") or CHEBUR_URL.startswith("https://")):
    CHEBUR_URL = "https://cheburcheck.ru"
CHEBUR_TOKEN = (os.environ.get("RAGENT_CHEBURCHECK_TOKEN") or "").strip()
CHEBUR_TIMEOUT = 12
CHEBUR_PROBE_TIMEOUT = 20
CHEBUR_CACHE_TTL = 120
CHEBUR_CACHE_MAX = 256
CHEBUR_CACHE = {}
CHEBUR_LOCK = threading.Lock()

CONTEXT = ssl.create_default_context()
CONTEXT.minimum_version = ssl.TLSVersion.TLSv1_2
CONTEXT.set_alpn_protocols(["h2", "http/1.1"])

HTTP = ssl.create_default_context()
HTTP.minimum_version = ssl.TLSVersion.TLSv1_2
HTTP.set_alpn_protocols(["http/1.1"])

REALITY = ssl.create_default_context()
REALITY.minimum_version = ssl.TLSVersion.TLSv1_3
REALITY.set_alpn_protocols(["h2", "http/1.1"])

MAX_IPS = 3
X25519 = 0x001D
H2_PREFACE = bytes.fromhex("505249202a20485454502f322e300d0a0d0a534d0d0a0d0a") + bytes.fromhex("000000040000000000")


def load_domains():
    if not DOMAINS_FILE.is_file():
        return []
    lines = DOMAINS_FILE.read_text(encoding="utf-8").splitlines()
    return list(dict.fromkeys(x.strip().lower() for x in lines if x.strip() and not x.lstrip().startswith("#")))


def field(entries, name):
    for item in entries or ():
        for key, value in item:
            if key == name:
                return value
    return None


def block(payload, size):
    return len(payload).to_bytes(size, "big") + payload


def extension(kind, payload):
    return struct.pack(">HH", kind, len(payload)) + payload


def client_hello(domain, group):
    host = domain.encode("idna")
    extensions = b"".join([
        extension(0x0000, block(b"\x00" + block(host, 2), 2)),
        extension(0x000A, block(struct.pack(">H", group), 2)),
        extension(0x000D, block(b"\x04\x03\x08\x04\x04\x01\x08\x07\x05\x03\x08\x05\x05\x01\x06\x03\x08\x06\x06\x01", 2)),
        extension(0x0010, block(block(b"h2", 1), 2)),
        extension(0x002B, block(b"\x03\x04", 1)),
        extension(0x0033, block(struct.pack(">H", group) + block(os.urandom(32), 2), 2)),
    ])

    body = b"".join([
        b"\x03\x03",
        os.urandom(32),
        block(os.urandom(32), 1),
        block(struct.pack(">HHH", 0x1301, 0x1302, 0x1303), 2),
        block(b"\x00", 1),
        block(extensions, 2),
    ])

    handshake = b"\x01" + block(body, 3)
    return b"\x16\x03\x01" + block(handshake, 2)


def x25519_ok(domain, ip, group=X25519):
    try:
        sock = socket.create_connection((ip, 443), timeout=TIMEOUT)
    except OSError:
        return False
    try:
        sock.sendall(client_hello(domain, group))
        head = sock.recv(5)
        if len(head) != 5 or head[0] != 0x16:
            return False
        length = int.from_bytes(head[3:5], "big")
        body = b""
        while len(body) < min(length, 6):
            chunk = sock.recv(min(length, 6) - len(body))
            if not chunk:
                return False
            body += chunk
        return body[0] == 0x02
    except OSError:
        return False
    finally:
        sock.close()


def names(cert):
    return [value for kind, value in cert.get("subjectAltName", ()) if kind == "DNS"]


def http_head(domain, ip):
    info = {}
    request = (
        "HEAD / HTTP/1.1\r\n"
        f"Host: {domain}\r\n"
        "User-Agent: Mozilla/5.0\r\n"
        "Accept: */*\r\n"
        "Connection: close\r\n\r\n"
    ).encode("ascii", "ignore")

    try:
        sock = socket.create_connection((ip, 443), timeout=TIMEOUT)
    except OSError:
        return info

    try:
        with HTTP.wrap_socket(sock, server_hostname=domain) as tls_sock:
            tls_sock.sendall(request)
            raw = b""
            while len(raw) < 4096:
                chunk = tls_sock.recv(4096 - len(raw))
                if not chunk:
                    break
                raw += chunk
                if b"\r\n\r\n" in raw:
                    break
    except (ssl.SSLError, OSError):
        return info

    head = raw.split(b"\r\n\r\n", 1)[0].decode("utf-8", "replace").splitlines()
    if not head:
        return info

    parts = head[0].split(" ")
    if len(parts) > 1 and parts[1].isdigit():
        info["http_status"] = int(parts[1])

    for line in head[1:]:
        name, _, value = line.partition(":")
        key = name.strip().lower()
        value = value.strip()
        if key == "server":
            info["http_server"] = value[:64]
        elif key == "alt-svc":
            info["h3"] = "h3" in value
        elif key == "location":
            info["redirect"] = value[:128]

    return info


def h2_alive(tls_sock):
    try:
        tls_sock.sendall(H2_PREFACE)
        head = tls_sock.recv(9)
    except OSError:
        return False
    return len(head) == 9 and head[3] == 4


def measure(domain, samples, deep=False):
    result = {"domain": domain, "ok": False}
    context = REALITY if deep else CONTEXT
    try:
        infos = socket.getaddrinfo(domain, 443, 0, socket.SOCK_STREAM)
    except OSError as e:
        result["error"] = f"DNS: {e.strerror or e}"
        return result

    ips = list(dict.fromkeys(info[4][0] for info in infos if info[0] == socket.AF_INET))[:MAX_IPS]
    if not ips:
        result["error"] = "DNS: нет A-записей"
        return result

    result["ip"] = ips[0]
    result["ips"] = len(ips)
    if deep:
        result["ipv6"] = any(info[0] == socket.AF_INET6 for info in infos)

    tcp, tls = [], []
    for attempt in range(samples):
        started = time.perf_counter()
        try:
            sock = socket.create_connection((ips[0], 443), timeout=TIMEOUT)
        except OSError as e:
            result["error"] = f"TCP: {e.strerror or e}"
            return result
        connected = time.perf_counter()
        try:
            with context.wrap_socket(sock, server_hostname=domain) as tls_sock:
                tls.append((time.perf_counter() - connected) * 1000)
                tcp.append((connected - started) * 1000)
                result["tls"] = tls_sock.version()
                result["alpn"] = tls_sock.selected_alpn_protocol()
                cert = tls_sock.getpeercert()
                expires = datetime.fromtimestamp(ssl.cert_time_to_seconds(cert["notAfter"]), timezone.utc)
                result["cert_days"] = (expires - datetime.now(timezone.utc)).days
                if deep and attempt == samples - 1:
                    result["cert_cn"] = field(cert.get("subject"), "commonName")
                    result["cert_issuer"] = field(cert.get("issuer"), "organizationName")
                    result["cipher"] = (tls_sock.cipher() or ("", "", 0))[0]
                    sans = names(cert)
                    result["cert_sans"] = len(sans)
                    result["cert_wildcard"] = any(name.startswith("*.") for name in sans)
                    result["cert_to"] = cert.get("notAfter")
                    talk = time.perf_counter()
                    result["h2_ok"] = result["alpn"] == "h2" and h2_alive(tls_sock)
                    result["data_ms"] = round((time.perf_counter() - talk) * 1000, 1)
        except ssl.SSLCertVerificationError as e:
            result["error"] = f"сертификат: {e.verify_message}"
            return result
        except (ssl.SSLError, OSError) as e:
            reason = getattr(e, "reason", None) or e
            result["error"] = f"нет TLS 1.3: {reason}" if deep else f"TLS: {reason}"
            return result

    if deep:
        result["x25519"] = x25519_ok(domain, ips[0])
        result.update(http_head(domain, ips[0]))

    if deep and len(ips) > 1:
        result["ips_ok"] = 1 + sum(reachable(ip, domain, context) for ip in ips[1:])

    result["tcp_ms"] = round(statistics.median(tcp), 1)
    result["tls_ms"] = round(statistics.median(tls), 1)
    result["jitter_ms"] = round(max(tcp) - min(tcp), 1)

    problems = []
    if result.get("tls") != "TLSv1.3":
        problems.append("нет TLS 1.3")
    if result.get("alpn") != "h2":
        problems.append("нет h2")
    if result.get("cert_days", 0) < 14:
        problems.append("сертификат истекает")
    if deep:
        if not result.get("h2_ok"):
            problems.append("h2 не отвечает")
        if not result.get("cert_cn") or not result.get("cert_issuer"):
            problems.append("сертификат без CN или издателя")
        if result.get("x25519") is False:
            problems.append("нет x25519")
        if result.get("http_status", 200) >= 500:
            problems.append(f"сайт отдаёт {result['http_status']}")
        if result.get("ips_ok", len(ips)) < len(ips):
            problems.append(f"живых адресов {result['ips_ok']} из {len(ips)}")
    result["ok"] = not problems
    if problems:
        result["error"] = ", ".join(problems)
    result["score"] = score(result)
    return result


def reachable(ip, domain, context):
    try:
        sock = socket.create_connection((ip, 443), timeout=TIMEOUT)
    except OSError:
        return False
    try:
        with context.wrap_socket(sock, server_hostname=domain) as tls_sock:
            return tls_sock.version() == "TLSv1.3" and tls_sock.selected_alpn_protocol() == "h2"
    except (ssl.SSLError, OSError):
        return False


def score(r):
    if not r.get("ok"):
        return 0
    tcp = r["tcp_ms"]
    points = 100 - min(tcp, 250) * 0.3
    points -= min(r["tls_ms"] - tcp, 200) * 0.1 if r["tls_ms"] > tcp else 0
    points -= min(r["jitter_ms"], 50) * 0.2
    points -= min(r.get("data_ms", 0), 300) * 0.05
    if r.get("http_status", 200) >= 400:
        points -= 10
    return max(1, round(points))


def scan(current, top):
    if not SCAN_LOCK.acquire(blocking=False):
        return None
    try:
        return run_scan(current, top)
    finally:
        SCAN_LOCK.release()


def run_scan(current, top):
    domains = load_domains()
    if current:
        domains = [current] + [d for d in domains if d != current]
    started = time.perf_counter()
    with ThreadPoolExecutor(max_workers=WORKERS) as pool:
        first = list(pool.map(lambda d: measure(d, 1), domains))
        finalists = [r["domain"] for r in sorted((r for r in first if r["ok"]), key=lambda r: r["tcp_ms"])][:FINALISTS]
        if current and current not in finalists:
            finalists.append(current)
        final = {r["domain"]: r for r in pool.map(lambda d: measure(d, SAMPLES, deep=True), finalists)}
    results = [final.get(r["domain"], r) for r in first]
    ranked = sorted((r for r in results if r["ok"] and r["domain"] in final), key=lambda r: (-r["score"], r["tcp_ms"]))
    return {
        "name": NAME,
        "version": VERSION,
        "host": socket.gethostname(),
        "elapsed_ms": round((time.perf_counter() - started) * 1000),
        "total": len(results),
        "passed": sum(1 for r in results if r["ok"]),
        "current": next((r for r in results if r["domain"] == current), None) if current else None,
        "results": ranked[:top],
    }


def normalize_target(raw):
    value = (raw or "").strip()
    if not value:
        return ""
    low = value.lower()
    if low.startswith("http://") or low.startswith("https://"):
        parsed = urllib.parse.urlparse(value)
        return parsed.hostname or value
    if "/" not in value and "::" not in value:
        parsed = urllib.parse.urlparse(f"https://{value}")
        if parsed.hostname:
            return parsed.hostname
    return value


def extract_str(obj, *keys):
    for key in keys:
        val = obj.get(key)
        if isinstance(val, str) and val.strip():
            return val.strip()
    return None


def parse_probe_sse(lines):
    total = 0
    ok = 0
    tspu = 0
    blocked = 0
    uncertain = 0
    highlights = []

    for raw in lines:
        line = raw.strip() if isinstance(raw, str) else ""
        if not line or not line.lower().startswith("data:"):
            continue
        payload = line[5:].strip()
        if not payload or payload in ("[DONE]", "done"):
            continue
        try:
            obj = json.loads(payload)
        except ValueError:
            continue
        if not isinstance(obj, dict):
            continue

        status = extract_str(obj, "status", "verdict", "result", "state")
        is_tspu = obj.get("tspu_block") is True or obj.get("tspu") is True
        is_blocked = obj.get("blocked") is True
        err = extract_str(obj, "error", "reason")
        if status is None and not is_tspu and not is_blocked and err is None:
            continue

        total += 1
        lower = (status or "").lower()
        label = extract_str(obj, "probe", "probe_name", "name", "isp", "location", "city", "asn")

        if is_tspu or "tspu" in lower:
            tspu += 1
            if len(highlights) < 5:
                highlights.append(f"🔴 ТСПУ ({label or status or 'блок'})")
        elif is_blocked or "block" in lower or lower in ("fail", "blocked"):
            blocked += 1
            if len(highlights) < 5:
                highlights.append(f"🔴 {status or 'блок'}" + (f" ({label})" if label else ""))
        elif lower in ("ok", "clean", "pass", "passed", "available", "success"):
            ok += 1
        else:
            uncertain += 1
            if len(highlights) < 5 and (label or status or err):
                highlights.append(f"⚠️ {label or status or err}")

    return {
        "total": total,
        "ok": ok,
        "tspu_blocked": tspu,
        "blocked": blocked,
        "uncertain": uncertain,
        "highlights": highlights,
    }


def chebur_probe_live(check_id):
    url = f"{CHEBUR_URL}/api/v1/probe/{urllib.parse.quote(check_id, safe='')}"
    req = urllib.request.Request(
        url,
        headers={
            "Authorization": f"Bearer {CHEBUR_TOKEN}",
            "Accept": "text/event-stream",
            "User-Agent": f"ragent/{VERSION}",
        },
    )
    try:
        with urllib.request.urlopen(req, timeout=CHEBUR_PROBE_TIMEOUT, context=CONTEXT) as resp:
            lines = []
            for raw_line in resp:
                lines.append(raw_line.decode("utf-8", "replace"))
                if len(lines) >= 256:
                    break
            return parse_probe_sse(lines)
    except urllib.error.HTTPError as e:
        return {"total": 0, "ok": 0, "tspu_blocked": 0, "blocked": 0, "uncertain": 0, "highlights": [], "error": f"зонды HTTP {e.code}"}
    except Exception as e:
        return {"total": 0, "ok": 0, "tspu_blocked": 0, "blocked": 0, "uncertain": 0, "highlights": [], "error": str(e)}


def chebur_complaints(data):
    items = data.get("complaints") or []
    total = sum(max(0, int(c.get("count") or 0)) for c in items if isinstance(c, dict))
    recent = sum(
        max(0, int(c.get("count") or 0))
        for c in sorted((x for x in items if isinstance(x, dict)), key=lambda x: x.get("date") or "", reverse=True)[:3]
    )
    return total, recent


def classify_chebur(data, probe):
    if (
        data.get("blocked")
        or (data.get("blocked_subnets") or [])
        or (data.get("rkn_domain") or "").strip()
        or (probe and (probe.get("tspu_blocked", 0) > 0 or probe.get("blocked", 0) > 0))
    ):
        return "blocked"
    total14, recent3 = chebur_complaints(data)
    if (data.get("cdn_providers") or {}) or recent3 >= 3 or total14 >= 5:
        return "warning"
    return "clean"


def short_summary(data, probe):
    notes = []
    rkn = (data.get("rkn_domain") or "").strip()
    subnets = data.get("blocked_subnets") or []
    cdns = data.get("cdn_providers") or {}

    if rkn:
        notes.append(f"РКН домен ({rkn})")
    elif data.get("blocked") and not subnets and not cdns:
        notes.append("в реестре блокировок")

    if subnets:
        notes.append(f"подсеть {', '.join(subnets[:2])}")

    if cdns:
        notes.append(f"CDN: {', '.join(cdns.keys())}")

    total14, recent3 = chebur_complaints(data)
    if recent3 > 0 or total14 > 0:
        notes.append(f"жалобы {total14}/14д")

    if probe and probe.get("total", 0) > 0:
        bad = probe.get("tspu_blocked", 0) + probe.get("blocked", 0)
        if bad > 0:
            notes.append(f"зонды ТСПУ {bad}/{probe['total']}")
        else:
            notes.append(f"зонды OK {probe.get('ok', 0)}/{probe['total']}")

    return ", ".join(notes) if notes else "чисто"


def chebur_check_one(raw_target, run_probe=True):
    clean_target = normalize_target(raw_target)
    if not clean_target:
        return {
            "target": raw_target or "",
            "ok": False,
            "verdict": "error",
            "summary": "пустая цель проверки",
            "url": CHEBUR_URL,
            "probe_configured": bool(CHEBUR_TOKEN),
            "error": "пустая цель проверки",
            "data": None,
            "probe": None,
        }

    use_probe = bool(run_probe and CHEBUR_TOKEN)
    cache_key = (clean_target.lower(), use_probe)
    now = time.monotonic()

    with CHEBUR_LOCK:
        cached = CHEBUR_CACHE.get(cache_key)
        if cached and now - cached[0] < CHEBUR_CACHE_TTL:
            return cached[1]

    page_url = f"{CHEBUR_URL}/?target={urllib.parse.quote(clean_target, safe='')}"
    api_url = f"{CHEBUR_URL}/api/v1/check?target={urllib.parse.quote(clean_target, safe='')}"
    req = urllib.request.Request(
        api_url,
        headers={
            "Accept": "application/json",
            "User-Agent": f"ragent/{VERSION}",
        },
    )

    try:
        with urllib.request.urlopen(req, timeout=CHEBUR_TIMEOUT, context=CONTEXT) as resp:
            data = json.loads(resp.read().decode("utf-8", "replace"))
    except urllib.error.HTTPError as e:
        return {
            "target": clean_target,
            "ok": False,
            "verdict": "error",
            "summary": f"Cheburcheck HTTP {e.code}",
            "url": page_url,
            "probe_configured": bool(CHEBUR_TOKEN),
            "error": f"Cheburcheck HTTP {e.code}",
            "data": None,
            "probe": None,
        }
    except Exception as e:
        return {
            "target": clean_target,
            "ok": False,
            "verdict": "error",
            "summary": str(e),
            "url": page_url,
            "probe_configured": bool(CHEBUR_TOKEN),
            "error": str(e),
            "data": None,
            "probe": None,
        }

    if not isinstance(data, dict):
        return {
            "target": clean_target,
            "ok": False,
            "verdict": "error",
            "summary": "пустой ответ Cheburcheck",
            "url": page_url,
            "probe_configured": bool(CHEBUR_TOKEN),
            "error": "пустой ответ Cheburcheck",
            "data": None,
            "probe": None,
        }

    probe = chebur_probe_live(data["id"]) if use_probe and data.get("id") else None
    result = {
        "target": data.get("target") or clean_target,
        "ok": True,
        "verdict": classify_chebur(data, probe),
        "summary": short_summary(data, probe),
        "url": page_url,
        "probe_configured": bool(CHEBUR_TOKEN),
        "error": None,
        "data": data,
        "probe": probe,
    }

    with CHEBUR_LOCK:
        if len(CHEBUR_CACHE) >= CHEBUR_CACHE_MAX:
            expired = [k for k, (at, _) in CHEBUR_CACHE.items() if now - at >= CHEBUR_CACHE_TTL]
            for k in expired:
                del CHEBUR_CACHE[k]
            if len(CHEBUR_CACHE) >= CHEBUR_CACHE_MAX:
                CHEBUR_CACHE.clear()
        CHEBUR_CACHE[cache_key] = (now, result)

    return result


def tspu_check(target, snis):
    clean = normalize_target(target)
    sni_list = []
    seen = {clean.lower()}
    for item in snis or ():
        s = normalize_target(item)
        if s and s.lower() not in seen:
            seen.add(s.lower())
            sni_list.append(s)
        if len(sni_list) >= 3:
            break

    with ThreadPoolExecutor(max_workers=4) as pool:
        main_fut = pool.submit(chebur_check_one, clean, True)
        sni_futs = [pool.submit(chebur_check_one, sni, False) for sni in sni_list]
        main_res = main_fut.result()
        sni_results = [f.result() for f in sni_futs]

    return {
        "version": VERSION,
        "host": socket.gethostname(),
        "probe_configured": bool(CHEBUR_TOKEN),
        "main": main_res,
        "snis": sni_results,
    }


def health_info():
    return {"domains": len(load_domains()), "chebur_probe": bool(CHEBUR_TOKEN)}


def handle_get(path, query):
    if path == "/scan":
        current = (query.get("current") or [""])[0].strip().lower() or None
        raw = (query.get("top") or ["10"])[0]
        top = max(1, min(int(raw) if raw.isdigit() else 10, 50))
        result = scan(current, top)
        return (200, result) if result else (409, {"error": "скан уже идёт"})

    if path == "/tspu":
        target = (query.get("target") or [""])[0].strip()
        if not target:
            return (400, {"error": "не задан target"})
        raw_snis = (query.get("snis") or [""])[0]
        snis = [x.strip() for x in raw_snis.split(",") if x.strip()]
        return (200, tspu_check(target, snis))

    return None
