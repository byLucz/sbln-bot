#!/usr/bin/env bash
set -euo pipefail
BASE=${SBLN_BASE:-/opt/sbln}
REPO=${SBLN_REPO:-https://github.com/byLucz/sblngavna.git}
SELF_PATH=${BASH_SOURCE[0]}
SELF_NAME=${SELF_PATH##*/}
if [[ -n "${SBLN_CHANNEL:-}" ]]; then
  CHANNEL=$SBLN_CHANNEL
elif [[ "$SELF_NAME" = sblnproto || "$SELF_NAME" = sblnproto.sh ]]; then
  CHANNEL=proto
else
  CHANNEL=stable
fi
if [[ "${1:-}" = proto || "${1:-}" = stable ]]; then
  CHANNEL=$1
  shift
fi
[[ "$BASE" =~ ^/[a-zA-Z0-9_./-]+$ && "$BASE" != / && "$BASE" != *..* ]] || exit 1
[[ "$CHANNEL" = stable || "$CHANNEL" = proto ]] || { echo 'Канал должен быть stable или proto' >&2; exit 1; }

cmd=${1:-menu}
if [[ $# -gt 0 ]]; then shift; fi

has_docker_access() {
  if [[ -z "${DOCKER_HOST:-}" && -S /var/run/docker.sock && -r /var/run/docker.sock && -w /var/run/docker.sock ]]; then
    return 0
  fi
  docker info >/dev/null 2>&1
}

if [[ "$cmd" != help ]] && ! has_docker_access && [[ ${EUID:-$(id -u)} -ne 0 ]] && command -v sudo >/dev/null 2>&1; then
  exec sudo --preserve-env=SBLN_BASE,SBLN_NET,SBLN_REPO,SBLN_CHANNEL,EDITOR,VISUAL bash "$SELF_PATH" "$CHANNEL" "$cmd" "$@"
fi

APP="$BASE/app"
PROTO="$BASE/proto"
SVC=sbln-service
if [[ "$CHANNEL" = proto ]]; then
  BOT=sbln-bot-proto
  CONFIG="$BASE/config-proto.json"
  SRC="$PROTO"
  BIN_TARGET=/usr/local/bin/sblnproto
else
  BOT=sbln-bot
  CONFIG="$BASE/config.json"
  SRC="$APP"
  BIN_TARGET=/usr/local/bin/sbln
fi

if [[ -t 1 && -z "${NO_COLOR:-}" ]]; then
  C_RST=$'\033[0m'
  C_BOLD=$'\033[1m'
  C_DIM=$'\033[2m'
  C_CYAN=$'\033[36m'
  C_YLW=$'\033[33m'
  C_GRN=$'\033[32m'
  C_RED=$'\033[31m'
else
  C_RST=''
  C_BOLD=''
  C_DIM=''
  C_CYAN=''
  C_YLW=''
  C_GRN=''
  C_RED=''
fi

DOCKER_ROOT_CACHE=''

SYNC_DEF='def sync($e; $u): if ($e | type) == "object" and ($u | type) == "object" and ($e | length) > 0 then reduce ($e | keys_unsorted[]) as $k ({}; .[$k] = (if ($u | has($k)) then sync($e[$k]; $u[$k]) else $e[$k] end)) else $u end;
def migrate_config:
  .System = (({TwitchEnabled: .System.StreamsEnabled} | with_entries(select(.value != null))) + (.System // {}))
  | .GVR = (({
    Database: .System.GvrBase,
    Prefixes: .System.GvrPrefixes,
    SourceChannelId: .System.MessageSourceChannelId
  } | with_entries(select(.value != null))) + (.GVR // {}));'

install_bin() {
  local src=$1 dst=$2 dir
  [[ -f "$src" ]] || return 1
  if [[ -f "$dst" ]] && cmp -s "$src" "$dst"; then
    return 1
  fi
  dir=${dst%/*}
  if [[ -w "$dir" || ( ! -e "$dir" && -w "${dir%/*}" ) ]]; then
    install -d -m 0755 "$dir"
    install -m 0755 "$src" "$dst"
  elif command -v sudo >/dev/null 2>&1; then
    sudo install -d -m 0755 "$dir"
    sudo install -m 0755 "$src" "$dst"
  else
    return 1
  fi
}

script_sig() {
  if [[ -f "$SELF_PATH" ]]; then
    cksum "$SELF_PATH" 2>/dev/null || true
  fi
  if [[ -n "$BIN_TARGET" && "$BIN_TARGET" != "$SELF_PATH" && -f "$BIN_TARGET" ]]; then
    cksum "$BIN_TARGET" 2>/dev/null || true
  fi
}

state_color() {
  case "${1:-}" in
    healthy|running|active) printf '%s' "$C_GRN" ;;
    starting|restarting) printf '%s' "$C_YLW" ;;
    *) printf '%s' "$C_RED" ;;
  esac
}

config_sync() {
  local example=$1 config=$2 tmp removed
  command -v jq >/dev/null 2>&1 || { echo '>> jq не найден, синхронизация конфига пропущена (apt install jq)' >&2; return 0; }
  [[ -f "$example" && -f "$config" ]] || return 0
  tmp=$(mktemp)
  if ! jq -s "$SYNC_DEF sync(.[0]; (.[1] | migrate_config))" "$example" "$config" > "$tmp" 2>/dev/null || [[ ! -s "$tmp" ]]; then
    rm -f "$tmp"
    echo ">> не смог разобрать $config или $example, синхронизация пропущена" >&2
    return 0
  fi
  if cmp -s "$tmp" "$config"; then
    rm -f "$tmp"
    return 0
  fi
  removed=$(jq -rs "$SYNC_DEF"' sync(.[0]; (.[1] | migrate_config)) as $r | .[1] as $u | [($u | [paths]) - ($r | [paths]) | .[]] as $gone | [$gone[] | select(. as $p | any($gone[]; . == $p[:-1]) | not) | map(tostring) | join(".")] | join(", ")' "$example" "$config" 2>/dev/null) || removed=''
  cp -p "$config" "$config.bak"
  chmod 0600 "$config.bak" 2>/dev/null || true
  cat "$tmp" > "$config"
  rm -f "$tmp"
  echo ">> конфиг $config синхронизирован с примером, прошлая версия: $config.bak"
  [[ -z "$removed" ]] || echo ">> убраны устаревшие ключи: $removed"
  return 0
}

edit_config() {
  local config=${1:-$CONFIG} editor backup answer err candidate
  [[ -f "$config" ]] || { echo "Нет файла $config" >&2; return 1; }
  editor=${VISUAL:-${EDITOR:-}}
  if [[ -z "$editor" ]]; then
    for candidate in nano vim vi; do
      if command -v "$candidate" >/dev/null 2>&1; then
        editor=$candidate
        break
      fi
    done
  fi
  [[ -n "$editor" ]] || { echo 'Редактор не найден (установи nano или задай EDITOR)' >&2; return 1; }
  backup=$(mktemp)
  cp -p "$config" "$backup"
  chmod 0600 "$backup" 2>/dev/null || true
  while true; do
    "$editor" "$config"
    if cmp -s "$backup" "$config"; then
      rm -f "$backup"
      echo '>> конфиг не изменён'
      return 0
    fi
    if ! command -v jq >/dev/null 2>&1 || err=$(jq empty "$config" 2>&1); then
      rm -f "$backup"
      echo ">> конфиг сохранён ($config). Перезапусти бота для применения."
      return 0
    fi
    printf '>> ошибка JSON в %s:\n%s\n' "$config" "$err" >&2
    read -r -p 'Открыть снова? [Y/n]: ' answer || answer=n
    if [[ "$answer" =~ ^[nNнН] ]]; then
      cat "$backup" > "$config"
      rm -f "$backup"
      echo '>> изменения отменены, восстановлен исходный конфиг'
      return 1
    fi
  done
}

wait_ready() {
  local name=${1:-$BOT} state attempt
  for ((attempt=0; attempt<60; attempt++)); do
    state=$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$name" 2>/dev/null || true)
    if [[ "$state" = healthy ]]; then return; fi
    if [[ "$state" = unhealthy || "$state" = exited || "$state" = dead ]]; then break; fi
    sleep 2
  done
  echo "Контейнер $name не готов. Последние логи:" >&2
  docker logs --tail 60 "$name" >&2 || true
  return 1
}

network_mode() {
  local config=$1 network=${SBLN_NET:-}
  if [[ -z "$network" ]]; then
    command -v jq >/dev/null 2>&1 || { echo 'Для чтения Docker.NetworkMode нужен jq: apt install jq' >&2; return 1; }
    network=$(jq -er 'if .Docker.NetworkMode == null then "bridge" else .Docker.NetworkMode end | if . == "host" or . == "bridge" then . else error("Docker.NetworkMode: expected host or bridge") end' "$config") || return 1
  fi
  [[ "$network" = host || "$network" = bridge ]] || { echo 'Сетевой режим должен быть host или bridge' >&2; return 1; }
  printf '%s\n' "$network"
}

docker_root() {
  local dir
  if [[ -n "$DOCKER_ROOT_CACHE" && -d "$DOCKER_ROOT_CACHE" ]]; then
    printf '%s\n' "$DOCKER_ROOT_CACHE"
    return 0
  fi
  dir=$(docker info --format '{{.DockerRootDir}}' 2>/dev/null | awk 'NR==1 {print}') || dir=''
  [[ -n "$dir" && -d "$dir" ]] || dir=/var/lib/docker
  DOCKER_ROOT_CACHE=$dir
  printf '%s\n' "$dir"
}

avail_kb() {
  df -Pk "${1:-/}" 2>/dev/null | awk 'NR==2 {print $4}'
}

free_kb() {
  local dir
  dir=$(docker_root)
  [[ -d "$dir" ]] || return 0
  avail_kb "$dir"
}

delta_kb() {
  local b=${1:-0} a=${2:-0}
  if [[ "$b" =~ ^[0-9]+$ && "$a" =~ ^[0-9]+$ ]] && (( a > b )); then
    printf '%s' $(( a - b ))
  else
    printf '0'
  fi
}

prune() {
  local keep=${1:-720h} before after freed
  before=$(free_kb)
  docker image prune -f >/dev/null 2>&1 || true
  if [[ "$keep" = all ]]; then
    docker builder prune -af >/dev/null 2>&1 || true
  else
    docker builder prune -f --filter "until=$keep" >/dev/null 2>&1 || true
  fi
  after=$(free_kb)
  if [[ -z "$after" ]]; then
    echo '>> очистка docker выполнена'
    return 0
  fi
  if [[ -n "$before" ]] && (( after > before )); then
    freed=$(( (after - before) / 1024 ))
    echo ">> очистка docker: освобождено ${freed} МБ, свободно $(( after / 1024 / 1024 )) ГБ"
  else
    echo ">> очистка docker: удалять нечего, свободно $(( after / 1024 / 1024 )) ГБ"
  fi
}

clean() {
  local ddir d_dev r_dev b a d_freed j_freed l_freed c_freed total_mb d_free r_free
  if [[ ${EUID:-$(id -u)} -ne 0 ]] && command -v sudo >/dev/null 2>&1; then
    exec sudo --preserve-env=SBLN_BASE,SBLN_NET,SBLN_REPO,SBLN_CHANNEL bash "$SELF_PATH" "$CHANNEL" clean
  fi
  ddir=$(docker_root)
  [[ -d "$ddir" ]] || ddir=/

  echo '>> глубокая очистка системы...'

  b=$(avail_kb "$ddir")
  docker image prune -af --filter 'until=72h' >/dev/null 2>&1 || true
  docker builder prune -af >/dev/null 2>&1 || true
  docker network prune -f >/dev/null 2>&1 || true
  if [[ -d "$ddir/containers" ]]; then
    find "$ddir/containers" -name '*-json.log' -size +50M -exec truncate -s 0 {} + 2>/dev/null || true
  fi
  a=$(avail_kb "$ddir")
  d_freed=$(delta_kb "$b" "$a")

  b=$(avail_kb /)
  if command -v journalctl >/dev/null 2>&1; then
    journalctl --rotate >/dev/null 2>&1 || true
    journalctl --vacuum-size=100M --vacuum-time=14d >/dev/null 2>&1 || true
  fi
  a=$(avail_kb /)
  j_freed=$(delta_kb "$b" "$a")

  b=$(avail_kb /)
  find /var/log -type f \( -name '*.gz' -o -name '*.xz' -o -name '*.[0-9]' -o -name '*.old' \) -mtime +3 -delete 2>/dev/null || true
  find /var/log -maxdepth 1 -type f -name 'btmp' -size +50M -exec truncate -s 0 {} + 2>/dev/null || true
  rm -rf /var/lib/systemd/coredump/* /var/crash/* 2>/dev/null || true
  a=$(avail_kb /)
  l_freed=$(delta_kb "$b" "$a")

  b=$(avail_kb /)
  if command -v apt-get >/dev/null 2>&1; then
    apt-get clean >/dev/null 2>&1 || true
    rm -rf /var/cache/apt/archives/partial/* 2>/dev/null || true
  fi
  find /var/tmp -type f -mtime +7 -delete 2>/dev/null || true
  find /tmp -maxdepth 2 -type f -mtime +7 ! -name '*.sock' ! -name '*.pid' ! -name 'sbln-ready' -delete 2>/dev/null || true
  a=$(avail_kb /)
  c_freed=$(delta_kb "$b" "$a")

  total_mb=$(( (d_freed + j_freed + l_freed + c_freed) / 1024 ))
  d_free=$(avail_kb "$ddir")
  r_free=$(avail_kb /)
  printf '   docker:   %s МБ\n' "$(( d_freed / 1024 ))"
  printf '   journald: %s МБ\n' "$(( j_freed / 1024 ))"
  printf '   логи:     %s МБ\n' "$(( l_freed / 1024 ))"
  printf '   кеш/tmp:  %s МБ\n' "$(( c_freed / 1024 ))"
  d_dev=$(df -Pk "$ddir" 2>/dev/null | awk 'NR==2 {print $1}')
  r_dev=$(df -Pk / 2>/dev/null | awk 'NR==2 {print $1}')
  if [[ -n "$d_free" && -n "$r_free" && -n "$d_dev" && "$d_dev" != "$r_dev" ]]; then
    echo ">> итого освобождено: ${total_mb} МБ | свободно: $ddir $(( d_free / 1024 / 1024 )) ГБ, / $(( r_free / 1024 / 1024 )) ГБ"
  elif [[ -n "$d_free" ]]; then
    echo ">> итого освобождено: ${total_mb} МБ | свободно: $(( d_free / 1024 / 1024 )) ГБ"
  else
    echo ">> итого освобождено: ${total_mb} МБ"
  fi
}

check_space() {
  local need_mb=${1:-3072} free
  free=$(free_kb)
  [[ -n "$free" ]] || return 0
  if (( free / 1024 < need_mb )); then
    echo ">> мало места под docker: $(( free / 1024 )) МБ, чищу перед сборкой" >&2
    prune 24h
    free=$(free_kb)
    if [[ -n "$free" ]] && (( free / 1024 < need_mb )); then
      echo '>> всё ещё мало места, сбрасываю весь кеш сборки' >&2
      prune all
    fi
  fi
}

human_span() {
  local total=${1:-0} days hours mins
  (( total < 0 )) && total=0
  days=$(( total / 86400 ))
  hours=$(( (total % 86400) / 3600 ))
  mins=$(( (total % 3600) / 60 ))
  if (( days > 0 )); then
    printf '%dд %02d:%02d' "$days" "$hours" "$mins"
  else
    printf '%02d:%02d' "$hours" "$mins"
  fi
}

span_from_iso() {
  local started=${1:-} now epoch
  [[ -n "$started" && "$started" != 0001-01-01T* && "$started" != '<no value>' ]] || return 0
  epoch=$(date -d "$started" +%s 2>/dev/null) || return 0
  printf -v now '%(%s)T' -1
  printf '%s' $(( now - epoch ))
}

read_lava_cfg() {
  local config=$1 raw='' host=127.0.0.1 port=2333 pass=''
  if [[ -f "$config" ]] && command -v jq >/dev/null 2>&1; then
    raw=$(jq -r '[(.Lava.LavaHost // "127.0.0.1"), (.Lava.LavaPort // 2333 | tostring), (.Lava.LavaPass // "")] | join("|")' "$config" 2>/dev/null || true)
    if [[ -n "$raw" ]]; then
      IFS='|' read -r host port pass <<< "$raw" || true
    fi
  fi
  [[ "$host" = host.docker.internal || -z "$host" ]] && host=127.0.0.1
  [[ "$port" =~ ^[0-9]+$ ]] || port=2333
  printf '%s|%s|%s\n' "$host" "$port" "$pass"
}

lava_name() {
  docker ps --format '{{.Names}}|{{.Image}}' 2>/dev/null \
    | awk -F'|' 'tolower($0) ~ /lavalink|lava/ && !seen {print $1; seen=1}'
}

lava_pid_port() {
  local port=$1
  command -v ss >/dev/null 2>&1 || return 1
  ss -Hltnp "sport = :$port" 2>/dev/null | awk 'NR==1 {print}' | sed -nE 's/.*pid=([0-9]+).*/\1/p'
}

lava_unit() {
  local pid=$1 unit
  [[ -n "$pid" && -r "/proc/$pid/cgroup" ]] || return 1
  unit=$(sed -nE 's#.*/([^/]+\.service)$#\1#p' "/proc/$pid/cgroup" | awk 'NR==1 {print}')
  [[ -n "$unit" ]] || return 1
  printf '%s\n' "$unit"
}

lava_logfile() {
  local pid=$1 cwd
  [[ -n "$pid" && -r "/proc/$pid/cwd" ]] || return 1
  cwd=$(readlink -f "/proc/$pid/cwd" 2>/dev/null) || return 1
  [[ -d "$cwd/logs" ]] || return 1
  ls -1t "$cwd"/logs/*.log 2>/dev/null | awk 'NR==1 {print}'
}

panel() {
  local channel=${1:-$CHANNEL} name="$BOT" config="$CONFIG" hcolor="$C_CYAN"
  local raw='' state='' started='' restarts=0 version='' vchannel='' commit='' span='' svc_state='' svc_col='' scol=''
  local lcfg lhost lport lpass lava='' lraw='' lstate='' lstarted='' lspan='' listener='' ldesc=''
  local stats='' s_up='' s_players='' s_playing='' s_load='' s_used='' s_alloc='' links=0 api_line=''
  local ddir total_kb used_kb avail_kb use_pct=''

  if [[ "$channel" = proto ]]; then
    name=sbln-bot-proto
    config="$BASE/config-proto.json"
    hcolor="$C_YLW"
  else
    name=sbln-bot
    config="$BASE/config.json"
    hcolor="$C_CYAN"
  fi

  raw=$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}|{{.State.StartedAt}}|{{.RestartCount}}|{{index .Config.Labels "sbln.version"}}|{{index .Config.Labels "sbln.channel"}}|{{index .Config.Labels "sbln.commit"}}' "$name" 2>/dev/null || true)
  if [[ -n "$raw" ]]; then
    IFS='|' read -r state started restarts version vchannel commit <<< "$raw" || true
  fi
  [[ "$version" = '<no value>' ]] && version=''
  [[ "$vchannel" = '<no value>' ]] && vchannel=''
  [[ "$commit" = '<no value>' ]] && commit=''
  [[ "$restarts" =~ ^[0-9]+$ ]] || restarts=0

  if [[ -n "$version" ]]; then
    printf '\n%s%ssbln-bot [%s] v%s%s%s\n' "$C_BOLD" "$hcolor" "$channel" "$version" "${commit:+ (${commit:0:7})}" "$C_RST"
  else
    printf '\n%s%ssbln-bot [%s]%s\n' "$C_BOLD" "$hcolor" "$channel" "$C_RST"
  fi

  if [[ -z "$state" ]]; then
    printf '%sбот       %s%sконтейнера нет%s\n' "$C_DIM" "$C_RST" "$C_RED" "$C_RST"
  else
    scol=$(state_color "$state")
    span=$(span_from_iso "$started")
    printf '%sбот       %s%s%s%s%s' "$C_DIM" "$C_RST" "$scol" "$state" "$C_RST" "${span:+, аптайм $(human_span "$span")}"
    if (( restarts > 0 )); then
      printf ', %sрестартов %s%s' "$C_YLW" "$restarts" "$C_RST"
    fi
    if [[ "$channel" = stable ]]; then
      svc_state=$(systemctl is-active "$SVC" 2>/dev/null || echo 'нет данных')
      svc_col=$(state_color "$svc_state")
      printf ', служба %s%s%s' "$svc_col" "$svc_state" "$C_RST"
    fi
    printf '\n'
  fi

  lcfg=$(read_lava_cfg "$config")
  IFS='|' read -r lhost lport lpass <<< "$lcfg" || true

  if command -v jq >/dev/null 2>&1 && command -v curl >/dev/null 2>&1; then
    if [[ -f "$config" ]]; then
      stats=$(curl -fsS --connect-timeout 1 -m 2 -H "Authorization: $lpass" "http://$lhost:$lport/v4/stats" 2>/dev/null \
        | jq -r '[((.uptime // 0) / 1000 | floor), (.players // 0), (.playingPlayers // 0), ((.cpu.lavalinkLoad // 0) * 100 | floor), ((.memory.used // 0) / 1048576 | floor), ((.memory.allocated // 0) / 1048576 | floor)] | join("|")' 2>/dev/null || true)
    fi
  else
    api_line="${C_YLW}нет jq или curl${C_RST}"
  fi

  if [[ -n "$stats" ]]; then
    IFS='|' read -r s_up s_players s_playing s_load s_used s_alloc <<< "$stats" || true
    lspan=$(human_span "${s_up:-0}")
  fi

  lava=$(lava_name || true)
  if [[ -n "$lava" ]]; then
    lraw=$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}|{{.State.StartedAt}}' "$lava" 2>/dev/null || true)
    IFS='|' read -r lstate lstarted <<< "$lraw" || true
    if [[ -z "$lspan" ]]; then
      lspan=$(span_from_iso "$lstarted")
      if [[ -n "$lspan" ]]; then lspan=$(human_span "$lspan"); fi
    fi
    scol=$(state_color "$lstate")
    ldesc="$lava: ${scol}${lstate:-unknown}${C_RST}${lspan:+, аптайм $lspan}"
  elif command -v systemctl >/dev/null 2>&1 && systemctl is-active lavalink >/dev/null 2>&1; then
    ldesc="systemd ${C_GRN}active${C_RST}${lspan:+, аптайм $lspan}"
  elif command -v ss >/dev/null 2>&1 && listener=$(ss -Hltnp "sport = :$lport" 2>/dev/null | awk 'NR==1 {print}' | sed -nE 's/.*users:\(\("([^"]+)",pid=([0-9]+).*/\1 (pid \2)/p') && [[ -n "$listener" ]]; then
    ldesc="процесс $listener${lspan:+, аптайм $lspan}"
  else
    ldesc="${C_RED}не найден${C_RST}"
  fi
  printf '%slavalink  %s%s\n' "$C_DIM" "$C_RST" "$ldesc"

  if [[ -n "$stats" ]]; then
    if command -v ss >/dev/null 2>&1; then
      links=$(ss -Htn state established "( sport = :$lport )" 2>/dev/null | awk 'END {print NR+0}')
    fi
    api_line="плееров ${s_playing:-0}/${s_players:-0}, cpu ${s_load:-0}%, ram ${s_used:-0}/${s_alloc:-0} МБ, сессий ${links:-0}"
  elif [[ -z "$api_line" ]]; then
    api_line="${C_RED}не отвечает${C_RST}"
  fi
  printf '%slava api  %s%s\n' "$C_DIM" "$C_RST" "$api_line"

  ddir=$(docker_root)
  if [[ -d "$ddir" ]]; then
    read -r total_kb used_kb avail_kb use_pct <<< "$(df -Pk "$ddir" 2>/dev/null | awk 'NR==2 {print $2, $3, $4, $5}')" || true
    if [[ "${total_kb:-}" =~ ^[0-9]+$ && "${avail_kb:-}" =~ ^[0-9]+$ ]]; then
      printf '%sдиск      %sсвободно %s ГБ из %s ГБ (%s занято)\n' "$C_DIM" "$C_RST" "$(( avail_kb / 1024 / 1024 ))" "$(( total_kb / 1024 / 1024 ))" "$use_pct"
    fi
  fi
  return 0
}

build() {
  local source=${1:-$SRC} channel=${2:-$CHANNEL} version sha network config name channel_arg='' restart=unless-stopped
  local pver mju last maj min pat
  [[ "$channel" = stable || "$channel" = proto ]] || exit 1
  source=$(cd -- "$source" && pwd)
  if [[ "$channel" = proto ]]; then
    config="$BASE/config-proto.json"
    name=sbln-bot-proto
    channel_arg=proto
    restart=no
  else
    config="$BASE/config.json"
    name=sbln-bot
  fi
  [[ -f "$config" ]] || { echo "Нет $config" >&2; exit 1; }
  network=$(network_mode "$config")
  sha=$(git -C "$source" rev-parse HEAD)
  if [[ "$channel" = stable ]]; then
    version=$(git -C "$source" tag --points-at HEAD -l 'v*' | sed -nE 's/^v([0-9]+\.[0-9]+\.[0-9]+)$/\1/p' | sort -V | tail -1)
    [[ -n "$version" ]] || { echo 'На HEAD master ещё нет релизного тега. Дождись CI и повтори.' >&2; exit 1; }
  else
    pver=$(sed -nE 's/.*<SblnVersion>([0-9]+\.[0-9]+\.[0-9]+)<\/SblnVersion>.*/\1/p' "$source/Directory.Build.props")
    mju=$(sed -nE 's/.*<MJU>(true|false)<\/MJU>.*/\1/p' "$source/Directory.Build.props")
    last=$(git -C "$source" tag -l 'v*' | sed -nE 's/^v([0-9]+\.[0-9]+\.[0-9]+)$/\1/p' | sort -V | tail -1)
    if [[ -z "$last" ]] || { [[ "$pver" != "$last" ]] && [[ "$(printf '%s\n%s\n' "$pver" "$last" | sort -V | tail -1)" = "$pver" ]]; }; then
      version="$pver"
    else
      IFS=. read -r maj min pat <<< "$last"
      if [[ "$mju" = true ]]; then version="$maj.$((min + 1)).0"; else version="$maj.$min.$((pat + 1))"; fi
    fi
  fi
  [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || exit 1
  mkdir -p "$BASE/data/$channel" "$BASE/logs/$channel" "$BASE/audio/$channel"
  cat > "$source/.env" <<EOF
SBLN_IMAGE=sbln-bot:$channel
SBLN_SOURCE=$source
SBLN_VERSION=$version
SBLN_CHANNEL=$channel_arg
SBLN_COMMIT=$sha
SBLN_CONTAINER=$name
SBLN_RESTART=$restart
SBLN_INSTANCE=$channel
SBLN_NETWORK_MODE=$network
SBLN_CONFIG_FILE=$config
SBLN_DATA_DIR=$BASE/data/$channel
SBLN_LOG_DIR=$BASE/logs/$channel
SBLN_AUDIO_ROOT=$BASE/audio
EOF
  check_space
  if docker image inspect "sbln-bot:$channel" >/dev/null 2>&1; then
    docker tag "sbln-bot:$channel" "sbln-bot:$channel-prev"
  fi
  (cd "$source" && docker compose --project-name "sbln-$channel" build)
}

do_update_stable() {
  local mode=${1:-} prev_sha
  if [[ "$mode" != --applied ]]; then
    prev_sha=$(git -C "$APP" rev-parse HEAD 2>/dev/null || true)
    git -C "$APP" fetch -q origin --tags
    git -C "$APP" checkout -q master
    git -C "$APP" reset -q --hard origin/master
    git -C "$APP" submodule update --init --recursive
    if ! git -C "$APP" tag --points-at HEAD -l 'v*' | grep -Eq '^v[0-9]+\.[0-9]+\.[0-9]+$'; then
      [[ -z "$prev_sha" ]] || git -C "$APP" reset -q --hard "$prev_sha"
      echo 'На HEAD master ещё нет релизного тега. Дождись CI и повтори.' >&2
      exit 1
    fi
    if install_bin "$APP/sbln.sh" /usr/local/bin/sbln; then
      echo '>> скрипт sbln обновлён, применяю новую версию...'
    fi
    exec bash "$APP/sbln.sh" stable update --applied
  fi
  config_sync "$APP/config/config.example.json" "$BASE/config.json"
  build "$APP" stable
  install_bin "$APP/sbln.sh" /usr/local/bin/sbln || true
  systemctl restart "$SVC"
  if ! wait_ready "$BOT"; then
    if docker image inspect sbln-bot:stable-prev >/dev/null 2>&1; then
      echo '>> новый контейнер не поднялся, откатываю на предыдущий образ sbln-bot:stable-prev' >&2
      docker tag sbln-bot:stable-prev sbln-bot:stable
      systemctl restart "$SVC"
      wait_ready "$BOT" || true
    fi
    exit 1
  fi
  prune
  echo 'Обновлено из master, служба перезапущена.'
}

do_update_proto() {
  local checkout=${1:-} network
  [[ -f "$CONFIG" ]] || { echo "Нет $CONFIG. Запусти install.sh proto." >&2; exit 1; }
  if [[ -z "$checkout" ]]; then
    if [[ -d "$PROTO/.git" ]]; then
      git -C "$PROTO" fetch -q origin --tags
      git -C "$PROTO" checkout -q proto
      git -C "$PROTO" reset -q --hard origin/proto
    else
      mkdir -p "$BASE"
      git clone --branch proto --recurse-submodules "$REPO" "$PROTO"
    fi
    if install_bin "$PROTO/sbln.sh" /usr/local/bin/sblnproto; then
      echo '>> скрипт sblnproto обновлён, применяю новую версию...'
    fi
    SBLN_CHANNEL=proto exec bash "$PROTO/sbln.sh" proto hotswap "$PROTO"
  fi
  PROTO=$(cd -- "$checkout" && pwd)
  if [[ -d "$PROTO/.git" ]]; then
    git -C "$PROTO" submodule update --init --recursive
  fi
  install_bin "$PROTO/sbln.sh" /usr/local/bin/sblnproto || true
  config_sync "$PROTO/config/config-proto.example.json" "$CONFIG"
  network=$(network_mode "$CONFIG")
  echo "Сеть proto: $network (конфиг: $CONFIG)"
  build "$PROTO" proto
  if docker inspect "$BOT" >/dev/null 2>&1; then
    docker stop -t 30 "$BOT" >/dev/null 2>&1 || true
    docker rm "$BOT" >/dev/null 2>&1 || true
  fi
  (cd "$PROTO" && docker compose --project-name sbln-proto up -d --no-build --force-recreate)
  wait_ready "$BOT"
  prune
  echo 'Proto запущен. Production-контейнер не перезапускался. Меню: sblnproto'
}

do_lava() {
  local sub=${1:-status} tail_n=${2:-100} name lconfig lcfg lhost lport lpass lpid lunit logfile
  name=$(lava_name || true)
  lconfig="$CONFIG"
  [[ -f "$lconfig" ]] || lconfig="$BASE/config.json"
  [[ -f "$lconfig" ]] || lconfig="$BASE/config-proto.json"
  lcfg=$(read_lava_cfg "$lconfig")
  IFS='|' read -r lhost lport lpass <<< "$lcfg" || true
  lpid=$(lava_pid_port "$lport" || true)
  lunit=$(lava_unit "$lpid" || true)
  case "$sub" in
    status)
      if [[ -n "$name" ]]; then docker inspect --format '{{.State.Status}}' "$name"
      elif [[ -n "$lunit" ]]; then systemctl status "$lunit" --no-pager
      elif [[ -n "$lpid" ]]; then echo "вне docker и systemd: pid $lpid"
      else echo 'Lavalink не найден' >&2; exit 1; fi
      ;;
    restart)
      if [[ -n "$name" ]]; then
        docker restart "$name" >/dev/null
        echo ">> $name перезапущен"
      elif [[ -n "$lunit" ]]; then
        systemctl restart "$lunit"
        echo ">> $lunit перезапущен"
      elif [[ -n "$lpid" ]]; then
        echo "Lavalink запущен вручную (pid $lpid), не под systemd и не в docker." >&2
        echo 'Перезапуск вслепую опасен: процесс не поднимется сам. Останови и запусти его тем же способом, которым запускал.' >&2
        exit 1
      else
        echo 'Lavalink не найден' >&2
        exit 1
      fi
      ;;
    logs)
      if [[ -n "$name" ]]; then docker logs -f --tail "$tail_n" "$name"
      elif [[ -n "$lunit" ]]; then journalctl -u "$lunit" -n "$tail_n" -f
      elif logfile=$(lava_logfile "$lpid") && [[ -n "$logfile" ]]; then echo ">> $logfile"; tail -n "$tail_n" -f "$logfile"
      else echo 'Логи Lavalink не найдены: ни контейнер, ни systemd-юнит, ни каталог logs рядом с процессом' >&2; exit 1; fi
      ;;
    *) echo 'lava status|restart|logs [N]' >&2; exit 1 ;;
  esac
}

dispatch() {
  local action=$1
  shift || true
  case "$action" in
    menu) menu ;;
    panel) panel "${1:-$CHANNEL}" ;;
    status|pstatus)
      if [[ "$CHANNEL" = proto ]]; then
        docker ps -a --filter "name=^/$BOT$" --format 'proto: {{.Status}}'
      else
        systemctl --no-pager -n0 status "$SVC" || true
        docker ps --filter "name=^/$BOT$" --format 'бот: {{.Status}}'
      fi
      ;;
    logs) docker logs -f --tail "${1:-100}" "$BOT" ;;
    start)
      if [[ "$CHANNEL" = proto ]]; then docker start "$BOT"; else systemctl start "$SVC"; fi
      wait_ready "$BOT"
      ;;
    stop)
      if [[ "$CHANNEL" = proto ]]; then docker stop "$BOT"; else systemctl stop "$SVC"; fi
      ;;
    restart)
      if [[ "$CHANNEL" = proto ]]; then docker restart "$BOT"; else systemctl restart "$SVC"; fi
      wait_ready "$BOT"
      ;;
    wait) wait_ready "${1:-$BOT}" ;;
    build) build "${1:-$SRC}" "${2:-$CHANNEL}" ;;
    clean) clean ;;
    prune)
      if [[ "${1:-}" = deep ]]; then clean; else prune "${1:-720h}"; fi
      ;;
    network) network_mode "${1:-$CONFIG}" ;;
    config-sync) config_sync "${1:?пример}" "${2:?конфиг}" ;;
    config) edit_config "${1:-$CONFIG}" ;;
    update)
      if [[ "$CHANNEL" = proto ]]; then
        do_update_proto "${1:-}"
      else
        do_update_stable "${1:-}"
      fi
      ;;
    hotswap)
      [[ "$CHANNEL" = proto ]] || { echo 'hotswap доступен только для proto (sblnproto hotswap)' >&2; exit 1; }
      do_update_proto "${1:-}"
      ;;
    down)
      [[ "$CHANNEL" = proto ]] || { echo 'down доступен только для proto (sblnproto down)' >&2; exit 1; }
      docker stop -t 30 "$BOT" >/dev/null 2>&1 || true
      docker rm "$BOT" >/dev/null 2>&1 || true
      docker image rm sbln-bot:proto sbln-bot:proto-prev >/dev/null 2>&1 || true
      echo 'Proto остановлен, контейнер и образ удалены.'
      ;;
    lava) do_lava "${1:-status}" "${2:-100}" ;;
    help)
      if [[ "$CHANNEL" = proto ]]; then
        echo 'sblnproto: menu | panel | status | logs [N] | start | stop | restart | config | update [checkout] | hotswap [checkout] | down | lava status|restart|logs [N] | clean | prune [until|all|deep]'
      else
        echo 'sbln: menu | panel [stable|proto] | status | logs [N] | start | stop | restart | update | config [path] | clean | prune [until|all|deep] | lava status|restart|logs [N]'
      fi
      ;;
    *) echo "Неизвестная команда ($CHANNEL): $action. Используй help." >&2; exit 1 ;;
  esac
}

menu() {
  local choice rc start_sig bin_before bin_after reload_target
  local -a action
  start_sig=$(script_sig)
  bin_before=$([[ -f "$BIN_TARGET" ]] && cksum "$BIN_TARGET" 2>/dev/null || true)
  trap 'printf "\n"' INT
  while true; do
    panel "$CHANNEL" || true
    printf '\n'
    if [[ "$CHANNEL" = proto ]]; then
      printf '  1 Логи (Ctrl+C - назад)   6 Конфиг proto\n'
      printf '  2 Перезапустить           7 Логи Lavalink\n'
      printf '  3 Запустить               8 Рестарт Lavalink\n'
      printf '  4 Остановить              9 Очистка системы\n'
      printf '  5 Обновить из proto      10 Удалить proto\n'
      printf '  s Подробный статус        0 Выход\n'
    else
      printf '  1 Логи (Ctrl+C - назад)   6 Конфиг\n'
      printf '  2 Перезапустить           7 Логи Lavalink\n'
      printf '  3 Запустить               8 Рестарт Lavalink\n'
      printf '  4 Остановить              9 Очистка системы\n'
      printf '  5 Обновить из master      s Подробный статус\n'
      printf '  0 Выход\n'
    fi
    printf '\n'
    read -r -p 'Выбери пункт (Enter - обновить): ' choice || break
    case "$choice" in
      '') continue ;;
      1) action=(logs) ;;
      2) action=(restart) ;;
      3) action=(start) ;;
      4) action=(stop) ;;
      5) action=(update) ;;
      6) action=(config) ;;
      7) action=(lava logs) ;;
      8) action=(lava restart) ;;
      9) action=(clean) ;;
      10)
        if [[ "$CHANNEL" = proto ]]; then action=(down); else continue; fi
        ;;
      s|S) action=(status) ;;
      0|q|Q) break ;;
      *) continue ;;
    esac
    rc=0
    ( trap - INT; dispatch "${action[@]}" ) || rc=$?
    if (( rc != 0 && rc != 130 )); then
      echo 'Команда не завершилась успешно.' >&2
    fi
    if [[ "${action[0]}" = update && "$(script_sig)" != "$start_sig" ]]; then
      echo '>> панель обновилась, перезапускаю меню...'
      reload_target=$SELF_PATH
      bin_after=$([[ -f "$BIN_TARGET" ]] && cksum "$BIN_TARGET" 2>/dev/null || true)
      if [[ "$BIN_TARGET" != "$SELF_PATH" && -f "$BIN_TARGET" && "$bin_after" != "$bin_before" ]]; then
        reload_target=$BIN_TARGET
      fi
      SBLN_CHANNEL=$CHANNEL exec bash "$reload_target" menu
    fi
  done
  trap - INT
}

dispatch "$cmd" "$@"
