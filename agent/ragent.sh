#!/usr/bin/env bash
set -euo pipefail
DIR=/opt/ragent
ENV="$DIR/ragent.env"
TLS_DIR="$DIR/tls"
TLS_CERT="$TLS_DIR/cert.pem"
TLS_KEY="$TLS_DIR/key.pem"
UNIT=/etc/systemd/system/ragent.service
YT_UNIT=/etc/systemd/system/rasub-yt.service
LEGACY_YT_UNIT=/etc/systemd/system/ragent-yt.service
BIN=/usr/local/bin/ragent

setting() { [[ -f "$ENV" ]] && sed -n "s/^$1=//p" "$ENV" || true; }
set_env() {
  local key=$1 val=$2
  if [[ -f "$ENV" ]] && grep -q "^$key=" "$ENV"; then
    sed -i "s|^$key=.*|$key=$val|" "$ENV"
  else
    printf '%s=%s\n' "$key" "$val" >> "$ENV"
  fi
}
root() { [[ ${EUID:-$(id -u)} = 0 ]] || { echo 'Запусти через sudo/root' >&2; exit 1; }; }
branch=${RAGENT_BRANCH:-$(setting RAGENT_BRANCH)}
branch=${branch:-proto}
RAW=${RAGENT_RAW:-https://raw.githubusercontent.com/byLucz/sblngavna/$branch/agent}

pin_raw() {
  [[ -z "${RAGENT_RAW:-}" ]] || return 0
  [[ ! "$RAW" =~ /[0-9a-f]{40}/agent$ ]] || return 0
  local sha
  sha=$(curl -fsSL -m 10 -H 'Accept: application/vnd.github.sha' "https://api.github.com/repos/byLucz/sblngavna/commits/$branch" 2>/dev/null || true)
  if [[ "$sha" =~ ^[0-9a-f]{40}$ ]]; then
    RAW="https://raw.githubusercontent.com/byLucz/sblngavna/$sha/agent"
    echo ">> версия из $branch, коммит ${sha:0:7}"
  else
    echo ">> GitHub API не ответил, качаю по ветке $branch, свежий пуш может прийти через пару минут" >&2
  fi
}

ensure_tls() {
  local force=${1:-0}
  command -v openssl >/dev/null || { apt-get update -qq && apt-get install -y -qq openssl; }
  mkdir -p "$TLS_DIR"
  chmod 755 "$TLS_DIR"
  if [[ "$force" = 1 || ! -s "$TLS_CERT" || ! -s "$TLS_KEY" ]]; then
    openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 \
      -nodes -keyout "$TLS_KEY.tmp" -out "$TLS_CERT.tmp" -days 3650 -subj "/CN=ragent" >/dev/null 2>&1
    install -m 0600 -o root -g root "$TLS_KEY.tmp" "$TLS_KEY"
    install -m 0644 -o root -g root "$TLS_CERT.tmp" "$TLS_CERT"
    rm -f "$TLS_KEY.tmp" "$TLS_CERT.tmp"
  fi
}

tls_fp() {
  [[ -s "$TLS_CERT" ]] || return 0
  openssl x509 -in "$TLS_CERT" -outform DER 2>/dev/null | sha256sum | awk '{print substr($1,1,16)}' || true
}

health() {
  local token port path
  token=$(setting RAGENT_TOKEN); port=${2:-$(setting RAGENT_PORT)}
  path="/${1:-health}"
  RAGENT_TOKEN="$token" python3 "$DIR/ragent_sec.py" call "${port:-8687}" "$path" "$TLS_CERT"
}

units() { echo ragent; [[ ! -f "$YT_UNIT" ]] || echo rasub-yt; }

yt_port() { local port; port=$(setting RAGENT_YT_PORT); echo "${port:-8688}"; }

yt_cache_mode() { local m; m=$(setting RAGENT_YT_CACHE_MODE); echo "${m:-fixed}"; }

yt_health() {
  health health "$(yt_port)" 2>/dev/null | python3 -c 'import json, sys; print(json.load(sys.stdin).get(sys.argv[1]) or "")' "$1" 2>/dev/null || true
}

remna_enabled() {
  local flag
  flag=$(setting RAGENT_SUB_REMNA)
  [[ "$flag" != 0 && -f "$DIR/rasub_remna.py" ]]
}

fetch_remna_files() {
  local fresh="?t=$(date +%s)"
  curl -fsSL "$RAW/rasub_remna.py$fresh" -o "$DIR/rasub_remna.py.tmp"
  curl -fsSL "$RAW/domains.txt$fresh" -o "$DIR/domains.txt.tmp"
  python3 -m py_compile "$DIR/rasub_remna.py.tmp"
  mv "$DIR/rasub_remna.py.tmp" "$DIR/rasub_remna.py"
  mv "$DIR/domains.txt.tmp" "$DIR/domains.txt"
  chmod 644 "$DIR/rasub_remna.py" "$DIR/domains.txt"
  rm -rf "$DIR/__pycache__"
}

fetch_yt_script() {
  curl -fsSL "$RAW/rasub_yt.py?t=$(date +%s)" -o "$DIR/rasub_yt.py.tmp"
  python3 -m py_compile "$DIR/rasub_yt.py.tmp"
  mv "$DIR/rasub_yt.py.tmp" "$DIR/rasub_yt.py"
  chmod 644 "$DIR/rasub_yt.py"
  rm -rf "$DIR/__pycache__"
}

fetch_yt_binaries() {
  local ytdlp deno
  case "$(uname -m)" in
    x86_64|amd64) ytdlp=yt-dlp_linux; deno=deno-x86_64-unknown-linux-gnu.zip ;;
    aarch64|arm64) ytdlp=yt-dlp_linux_aarch64; deno=deno-aarch64-unknown-linux-gnu.zip ;;
    *) echo ">> архитектура $(uname -m) не поддерживается" >&2; exit 1 ;;
  esac
  mkdir -p "$DIR/bin"
  echo '>> качаю yt-dlp и Deno'
  curl -fsSL "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/latest/download/$ytdlp" -o "$DIR/bin/yt-dlp.tmp"
  curl -fsSL "https://github.com/denoland/deno/releases/latest/download/$deno" -o "$DIR/bin/deno.zip"
  python3 -c 'import sys, zipfile; zipfile.ZipFile(sys.argv[1]).extract("deno", sys.argv[2])' "$DIR/bin/deno.zip" "$DIR/bin"
  rm -f "$DIR/bin/deno.zip"
  install -m 0755 "$DIR/bin/yt-dlp.tmp" "$DIR/bin/yt-dlp" && rm -f "$DIR/bin/yt-dlp.tmp"
  chmod 0755 "$DIR/bin/deno"
  "$DIR/bin/yt-dlp" --version >/dev/null
}

migrate_legacy_yt() {
  if [[ -f "$LEGACY_YT_UNIT" ]]; then
    systemctl disable --now ragent-yt 2>/dev/null || true
    rm -f "$LEGACY_YT_UNIT" "$DIR/ragent_yt.py"
    systemctl daemon-reload
  fi
}

write_yt_unit() {
  local credential=''
  [[ -f "$DIR/cookies.txt" ]] && credential=$'\n'"LoadCredential=cookies:$DIR/cookies.txt"
  cat > "$YT_UNIT" <<UNIT_END
[Unit]
Description=R-AGENT rasub_yt (audio cache & resolver)
After=network-online.target
Wants=network-online.target

[Service]
EnvironmentFile=$ENV
Environment=PATH=$DIR/bin:/usr/local/bin:/usr/bin:/bin
Environment=DENO_DIR=/var/cache/rasub-yt/deno
Environment=XDG_CACHE_HOME=/var/cache/rasub-yt/xdg
ExecStart=/usr/bin/env python3 $DIR/rasub_yt.py
Restart=always
RestartSec=5
DynamicUser=yes
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
CacheDirectory=rasub-yt
MemoryMax=400M
CPUQuota=50%
TasksMax=64
LoadCredential=tls_cert:$TLS_CERT
LoadCredential=tls_key:$TLS_KEY$credential

[Install]
WantedBy=multi-user.target
UNIT_END
  systemctl daemon-reload
}

start_yt() {
  local port=$1
  set_env RAGENT_YT_PORT "$port"
  if [[ -z "$(setting RAGENT_YT_CACHE_MODE)" ]]; then
    set_env RAGENT_YT_CACHE_MODE "fixed"
  fi
  if [[ -z "$(setting RAGENT_YT_CACHE_MB)" ]]; then
    set_env RAGENT_YT_CACHE_MB "1024"
  fi
  if [[ -z "$(setting RAGENT_YT_FREE_MB)" ]]; then
    set_env RAGENT_YT_FREE_MB "2048"
  fi
  ensure_tls 0
  migrate_legacy_yt
  write_yt_unit
  systemctl enable rasub-yt >/dev/null
  systemctl restart rasub-yt
  sleep 1
  health health "$port" >/dev/null || { echo '>> rasub_yt не ответил, смотри: ragent logs' >&2; exit 1; }
}

install_yt() {
  root
  local port=${1:-$(yt_port)}
  [[ "$port" =~ ^[0-9]+$ ]] || { echo 'ragent yt on [порт]' >&2; exit 1; }
  [[ -f "$ENV" ]] || { echo '>> сначала установи агента: ragent [токен] [порт]' >&2; exit 1; }
  pin_raw
  fetch_yt_script
  fetch_yt_binaries
  start_yt "$port"
  systemctl restart ragent || true
  echo ">> rasub_yt включён (TLS+HMAC v2) на порту $port, настройка бота: ragent info"
}

yt_off() {
  root
  systemctl disable --now rasub-yt ragent-yt 2>/dev/null || true
  rm -f "$YT_UNIT" "$LEGACY_YT_UNIT" "$DIR/rasub_yt.py" "$DIR/ragent_yt.py" "$DIR/cookies.txt"
  rm -rf "$DIR/bin"
  sed -i '/^RAGENT_YT_PORT=/d' "$ENV"
  systemctl daemon-reload
  systemctl restart ragent || true
  echo '>> rasub_yt выключен'
}

yt_update() {
  root
  [[ -f "$YT_UNIT" || -f "$LEGACY_YT_UNIT" ]] || { echo '>> rasub_yt не включён: ragent yt on' >&2; exit 1; }
  pin_raw
  fetch_yt_script
  fetch_yt_binaries
  start_yt "$(yt_port)"
  sleep 2
  echo ">> yt-dlp обновлён до $("$DIR/bin/yt-dlp" --version)"
}

yt_cookies() {
  root
  [[ -f "$YT_UNIT" ]] || { echo '>> сначала включи rasub_yt: ragent yt on' >&2; exit 1; }
  local source=${1:-}
  if [[ "$source" = off ]]; then
    rm -f "$DIR/cookies.txt"
    echo '>> cookies удалены'
  else
    [[ -f "$source" ]] || { echo 'ragent yt cookies <файл cookies.txt в формате Netscape> | off' >&2; exit 1; }
    grep -q $'\t' "$source" || { echo '>> файл не похож на cookies.txt в формате Netscape' >&2; exit 1; }
    install -m 0600 -o root -g root "$source" "$DIR/cookies.txt"
    echo '>> cookies установлены, исходный файл можно удалить'
  fi
  write_yt_unit
  systemctl restart rasub-yt
  sleep 1
  health health "$(yt_port)" | python3 -c 'import json, sys; print(">> cookies подхвачены" if json.load(sys.stdin).get("cookies") else ">> rasub_yt работает без cookies")' \
    || echo '>> rasub_yt не ответил, смотри: ragent logs' >&2
}

yt_source() {
  root
  local current
  current=$(setting RAGENT_YT_SOURCE)
  current=${current:-def}
  if (( $# == 0 )); then
    echo "$current"
    return
  fi
  if [[ $# != 1 || ( $1 != def && $1 != sc ) ]]; then
    echo 'ragent yt source [def|sc]' >&2
    return 1
  fi
  if [[ "$current" != "$1" ]]; then
    set_env RAGENT_YT_SOURCE "$1"
    if [[ -f "$YT_UNIT" ]]; then systemctl restart rasub-yt; fi
  fi
  echo "$1"
}

yt_cache() {
  root
  [[ -f "$YT_UNIT" ]] || { echo '>> сначала включи rasub_yt: ragent yt on' >&2; exit 1; }
  local mode=${1:-}
  local val=${2:-}
  if [[ -z "$mode" ]]; then
    health health "$(yt_port)" | python3 -c '
import json, sys
d = json.load(sys.stdin)
mb = 1048576
print(f"режим: {d.get(\"cache_mode\")}, занято: {d.get(\"cache\",0)//mb} MB, лимит: {d.get(\"limit\",0)//mb} MB, резерв: {d.get(\"reserve\",0)//mb} MB, свободно: {d.get(\"disk_free\",0)//mb} MB")
'
    return 0
  fi
  case "$mode" in
    fixed)
      local mb=${val:-$(setting RAGENT_YT_CACHE_MB)}
      mb=${mb:-1024}
      [[ "$mb" =~ ^[0-9]+$ && "$mb" -ge 64 ]] || { echo 'Укажи лимит в MB (>= 64), например: ragent yt cache fixed 1024' >&2; exit 1; }
      set_env RAGENT_YT_CACHE_MODE "fixed"
      set_env RAGENT_YT_CACHE_MB "$mb"
      echo ">> кэш rasub_yt: fixed (${mb} MB)"
      ;;
    dynamic)
      local reserve=${val:-$(setting RAGENT_YT_FREE_MB)}
      reserve=${reserve:-2048}
      [[ "$reserve" =~ ^[0-9]+$ && "$reserve" -ge 512 ]] || { echo 'Укажи мин. резерв свободного места в MB (>= 512), например: ragent yt cache dynamic 2048' >&2; exit 1; }
      set_env RAGENT_YT_CACHE_MODE "dynamic"
      set_env RAGENT_YT_FREE_MB "$reserve"
      echo ">> кэш rasub_yt: dynamic (неснижаемый резерв ${reserve} MB + ${RAGENT_YT_FREE_PCT:-10}%)"
      ;;
    *)
      echo 'ragent yt cache [fixed [MB] | dynamic [резерв_MB]]' >&2
      exit 1
      ;;
  esac
  systemctl restart rasub-yt
  sleep 1
  health health "$(yt_port)" >/dev/null || { echo '>> rasub_yt не ответил после смены кэша' >&2; exit 1; }
}

remna_sub() {
  root
  local action=${1:-status}
  [[ -f "$ENV" ]] || { echo '>> сначала установи агента: ragent [токен] [порт]' >&2; exit 1; }
  case "$action" in
    on)
      pin_raw
      fetch_remna_files
      set_env RAGENT_SUB_REMNA "1"
      systemctl restart ragent
      sleep 1
      health >/dev/null
      echo '>> rasub_remna включён'
      ;;
    off)
      set_env RAGENT_SUB_REMNA "0"
      systemctl restart ragent
      sleep 1
      health >/dev/null
      echo '>> rasub_remna выключен'
      ;;
    status)
      if remna_enabled; then
        local probes=выкл
        [[ -z "$(setting RAGENT_CHEBURCHECK_TOKEN)" ]] || probes=вкл
        echo "rasub_remna: вкл (доменов: $(grep -vcE '^\s*(#|$)' "$DIR/domains.txt" 2>/dev/null || echo 0), зонды ТСПУ: $probes)"
      else
        echo 'rasub_remna: выкл'
      fi
      ;;
    chebur-token)
      local tok=${2:-}
      [[ -n "$tok" ]] || { echo 'ragent remna chebur-token <токен> | off' >&2; exit 1; }
      if [[ "$tok" = off ]]; then
        sed -i '/^RAGENT_CHEBURCHECK_TOKEN=/d' "$ENV"
        echo '>> токен Cheburcheck удалён (работает базовая проверка без зондов)'
      else
        set_env RAGENT_CHEBURCHECK_TOKEN "$tok"
        echo '>> токен Cheburcheck сохранён'
      fi
      systemctl restart ragent
      sleep 1
      health >/dev/null
      ;;
    *) echo 'ragent remna on|off|status|chebur-token <токен>|off' >&2; exit 1 ;;
  esac
}

rotate_tls() {
  root
  [[ -f "$ENV" ]] || { echo '>> сначала установи агента: ragent [токен] [порт]' >&2; exit 1; }
  ensure_tls 1
  systemctl restart $(units)
  sleep 1
  health >/dev/null
  echo ">> TLS-сертификат обновлён (fp: $(tls_fp)…)"
}

info() {
  root
  local version port ytport token cachemode remnastate
  version=$(sed -n 's/^VERSION = "\(.*\)"/\1/p' "$DIR/ragent_sec.py" 2>/dev/null)
  port=$(setting RAGENT_PORT); port=${port:-8687}
  ytport=$(yt_port)
  token=$(setting RAGENT_TOKEN)
  cachemode=$(yt_cache_mode)
  remnastate=$(remna_enabled && echo вкл || echo выкл)
  echo "R-AGENT v${version:-?}, ветка $branch (TLS+HMAC v2, cert $(tls_fp)…)"
  echo "ядро:        порт $port, служба $(systemctl is-active ragent 2>/dev/null || true)"
  echo "rasub_remna: $remnastate"
  if [[ -f "$YT_UNIT" ]]; then
    echo "rasub_yt:    порт $ytport, служба $(systemctl is-active rasub-yt 2>/dev/null || true), yt-dlp $(yt_health ytdlp), кэш $cachemode, cookies $([[ -f "$DIR/cookies.txt" ]] && echo есть || echo нет)"
  else
    echo 'rasub_yt:    выкл (ragent yt on)'
  fi
  echo
  echo "токен:   $token"
  echo
  echo 'конфиг бота:'
  echo "  Ragent:Token  = $token"
  echo "  Ragent:Port   = $port"
  if [[ -f "$YT_UNIT" ]]; then
    echo '  Ragent:YtHost = адрес этой ноды'
    echo "  Ragent:YtPort = $ytport"
    echo
    echo 'Lavalink: lavalink.server.sources.local: true (без HTTP-источника)'
  fi
  echo
  echo 'ufw, только для IP бота:'
  echo "  ufw allow from <IP бота> to any port $port proto tcp"
  [[ -f "$YT_UNIT" ]] && echo "  ufw allow from <IP бота> to any port $ytport proto tcp"
  return 0
}

install_agent() {
  root
  pin_raw
  local token=${1:-} port=${2:-}
  [[ -z "$port" || "$port" =~ ^[0-9]+$ ]] || { echo 'ragent [токен] [порт]' >&2; exit 1; }
  command -v python3 >/dev/null || { apt-get update -qq && apt-get install -y -qq python3; }
  command -v curl >/dev/null || { apt-get update -qq && apt-get install -y -qq curl; }
  ensure_tls 0
  token=${token:-$(setting RAGENT_TOKEN)}
  port=${port:-$(setting RAGENT_PORT)}
  port=${port:-8687}
  [[ -n "$token" ]] || token=$(python3 -c 'import secrets; print(secrets.token_urlsafe(24))')

  local prev_remna prev_yt_port prev_cache_mode prev_cache_mb prev_free_mb prev_free_pct prev_chebur_url prev_chebur_tok
  prev_remna=$(setting RAGENT_SUB_REMNA)
  prev_yt_port=$(setting RAGENT_YT_PORT)
  local prev_yt_source
  prev_yt_source=$(setting RAGENT_YT_SOURCE)
  prev_cache_mode=$(setting RAGENT_YT_CACHE_MODE)
  prev_cache_mb=$(setting RAGENT_YT_CACHE_MB)
  prev_free_mb=$(setting RAGENT_YT_FREE_MB)
  prev_free_pct=$(setting RAGENT_YT_FREE_PCT)
  prev_chebur_url=$(setting RAGENT_CHEBURCHECK_URL)
  prev_chebur_tok=$(setting RAGENT_CHEBURCHECK_TOKEN)

  mkdir -p "$DIR"
  local fresh="?t=$(date +%s)"
  curl -fsSL "$RAW/ragent_sec.py$fresh" -o "$DIR/ragent_sec.py.tmp"
  curl -fsSL "$RAW/ragent.py$fresh" -o "$DIR/ragent.py.tmp"
  curl -fsSL "$RAW/ragent-clean.sh$fresh" -o "$DIR/ragent-clean.sh.tmp"
  curl -fsSL "$RAW/ragent.sh$fresh" -o "$BIN.tmp"
  grep -q 'install_agent' "$BIN.tmp" || { echo '>> скачалась старая версия ragent.sh, повтори через пару минут' >&2; exit 1; }
  python3 -m py_compile "$DIR/ragent_sec.py.tmp"
  python3 -m py_compile "$DIR/ragent.py.tmp"
  bash -n "$BIN.tmp"
  bash -n "$DIR/ragent-clean.sh.tmp"
  mv "$DIR/ragent_sec.py.tmp" "$DIR/ragent_sec.py"
  mv "$DIR/ragent.py.tmp" "$DIR/ragent.py"
  install -m 0755 "$DIR/ragent-clean.sh.tmp" "$DIR/ragent-clean.sh" && rm -f "$DIR/ragent-clean.sh.tmp"
  install -m 0755 "$BIN.tmp" "$BIN" && rm -f "$BIN.tmp"
  rm -rf "$DIR/__pycache__"
  chmod 755 "$DIR"
  chmod 644 "$DIR/ragent_sec.py" "$DIR/ragent.py"

  if [[ "$prev_remna" != 0 ]]; then
    fetch_remna_files
  fi

  (umask 077 && {
    printf 'RAGENT_TOKEN=%s\nRAGENT_PORT=%s\nRAGENT_BRANCH=%s\n' "$token" "$port" "$branch"
    printf 'RAGENT_SUB_REMNA=%s\n' "${prev_remna:-1}"
    [[ -z "$prev_yt_port" ]] || printf 'RAGENT_YT_PORT=%s\n' "$prev_yt_port"
    printf 'RAGENT_YT_SOURCE=%s\n' "${prev_yt_source:-def}"
    [[ -z "$prev_cache_mode" ]] || printf 'RAGENT_YT_CACHE_MODE=%s\n' "$prev_cache_mode"
    [[ -z "$prev_cache_mb" ]] || printf 'RAGENT_YT_CACHE_MB=%s\n' "$prev_cache_mb"
    [[ -z "$prev_free_mb" ]] || printf 'RAGENT_YT_FREE_MB=%s\n' "$prev_free_mb"
    [[ -z "$prev_free_pct" ]] || printf 'RAGENT_YT_FREE_PCT=%s\n' "$prev_free_pct"
    [[ -z "$prev_chebur_url" ]] || printf 'RAGENT_CHEBURCHECK_URL=%s\n' "$prev_chebur_url"
    [[ -z "$prev_chebur_tok" ]] || printf 'RAGENT_CHEBURCHECK_TOKEN=%s\n' "$prev_chebur_tok"
  } > "$ENV")

  cat > "$UNIT" <<EOF
[Unit]
Description=R-AGENT node agent
After=network-online.target
Wants=network-online.target

[Service]
EnvironmentFile=$ENV
ExecStart=/usr/bin/env python3 $DIR/ragent.py
Restart=always
RestartSec=5
DynamicUser=yes
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
StateDirectory=ragent
LoadCredential=tls_cert:$TLS_CERT
LoadCredential=tls_key:$TLS_KEY

[Install]
WantedBy=multi-user.target
EOF
  cat > /etc/systemd/system/ragent-clean.service <<EOF
[Unit]
Description=R-AGENT disk cleanup

[Service]
Type=oneshot
ExecStart=$DIR/ragent-clean.sh
EOF
  cat > /etc/systemd/system/ragent-clean.path <<EOF
[Unit]
Description=R-AGENT cleanup request

[Path]
PathExists=/var/lib/private/ragent/clean.request
Unit=ragent-clean.service

[Install]
WantedBy=multi-user.target
EOF
  systemctl daemon-reload
  systemctl enable ragent >/dev/null
  systemctl restart ragent
  systemctl enable --now ragent-clean.path >/dev/null 2>&1

  if [[ -f "$LEGACY_YT_UNIT" || -f "$YT_UNIT" ]]; then
    local ytport
    ytport=$(yt_port)
    fetch_yt_script
    start_yt "$ytport"
  fi

  sleep 1
  health >/dev/null || { echo '>> агент не ответил, смотри: ragent logs' >&2; exit 1; }
  echo ">> R-AGENT v$(sed -n 's/^VERSION = "\(.*\)"/\1/p' "$DIR/ragent_sec.py") запущен на порту $port (TLS+HMAC v2)"
  echo '>> токен и настройка бота: ragent info'
}

usage() {
  cat <<'EOF'
ragent [токен] [порт]                установить или переустановить агента
ragent status                        статус служб и /health ядра и сабмодулей
ragent logs [N]                      логи ядра и сабмодулей
ragent start|stop|restart            управление службами
ragent update                        обновить ядро и активные сабмодули
ragent info                          версия, токен, TLS-отпечаток, конфиг бота и ufw
ragent tls rotate                    перевыпустить TLS-сертификат ноды
ragent clean                         очистить диск (образы Docker, логи, кэш apt)
ragent scan [домен]                  пробный скан SNI с этой ноды (rasub_remna)
ragent remna on|off|status           вкл/выкл сабмодуль rasub_remna
ragent remna chebur-token <ток>|off  опциональный токен живых зондов Cheburcheck
ragent yt on [порт]                  включить сабмодуль rasub_yt (порт по умолчанию 8688)
ragent yt update                     обновить yt-dlp и Deno
ragent yt source [def|sc]            источник поиска: обычный или SoundCloud
ragent yt cache [fixed [MB]|dynamic [MB]]  настройка и статус кэша rasub_yt
ragent yt cookies <файл>|off         cookies YouTube-аккаунта для 18+ роликов
ragent yt off                        выключить сабмодуль rasub_yt
ragent uninstall                     удалить агента и сабмодули
EOF
}

handle_yt() {
  case "${1:-}" in
    on) install_yt "${2:-}" ;;
    update) yt_update ;;
    source) yt_source "${@:2}" ;;
    cookies) yt_cookies "${2:-}" ;;
    cache) yt_cache "${2:-}" "${3:-}" ;;
    off) yt_off ;;
    *) echo 'ragent yt on [порт] | update | source [def|sc] | cache [fixed|dynamic [MB]] | cookies <файл>|off | off' >&2; exit 1 ;;
  esac
}

case "${1:-}" in
  help|-h|--help) usage ;;
  status)
    systemctl --no-pager status $(units) || true
    echo
    health && echo || echo '>> /health не ответил'
    if [[ -f "$YT_UNIT" ]]; then
      health health "$(yt_port)" && echo || echo '>> /health rasub_yt не ответил'
    fi
    ;;
  logs) journalctl $(units | sed 's/^/-u /') -n "${2:-100}" -f ;;
  start|stop|restart) root; systemctl "$1" $(units) ;;
  update) install_agent ;;
  info|token) info ;;
  tls)
    case "${2:-}" in
      rotate) rotate_tls ;;
      *) echo 'ragent tls rotate' >&2; exit 1 ;;
    esac
    ;;
  clean)
    root
    systemctl start ragent-clean.service
    python3 -c 'import json; d=json.load(open("/var/lib/private/ragent/clean.result",encoding="utf-8")); det=d.get("details") or {}; print("docker: %d MB, journald: %d MB, логи: %d MB, кеш/tmp: %d MB" % (det.get("docker",0)//1048576, det.get("journald",0)//1048576, det.get("logs",0)//1048576, det.get("cache",0)//1048576)); print("освобождено %d MB, свободно %d GB" % (d.get("freed",0)//1048576, d.get("free",0)//1073741824))' 2>/dev/null || df -h / | tail -1
    ;;
  scan)
    root
    query="top=5"
    [[ -n "${2:-}" ]] && query="$query&current=$2"
    health "scan?$query" | python3 -m json.tool --no-ensure-ascii
    ;;
  remna) remna_sub "${2:-status}" "${3:-}" ;;
  yt|music) handle_yt "${@:2}" ;;
  sub)
    case "${2:-}" in
      remna) remna_sub "${3:-status}" "${4:-}" ;;
      yt|music) handle_yt "${@:3}" ;;
      *) echo 'ragent sub remna|yt ...' >&2; exit 1 ;;
    esac
    ;;
  uninstall)
    root
    systemctl disable --now ragent rasub-yt ragent-yt ragent-clean.path 2>/dev/null || true
    rm -f "$UNIT" "$YT_UNIT" "$LEGACY_YT_UNIT" /etc/systemd/system/ragent-clean.service /etc/systemd/system/ragent-clean.path
    systemctl daemon-reload
    rm -rf "$DIR"
    rm -f "$BIN"
    echo '>> R-AGENT удалён'
    ;;
  *) install_agent "${1:-}" "${2:-}" ;;
esac
