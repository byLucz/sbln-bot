#!/usr/bin/env bash
set -uo pipefail
STATE=${RAGENT_STATE:-/var/lib/private/ragent}

avail() {
  df -B1 --output=avail "${1:-/}" 2>/dev/null | tail -1 | tr -dc 0-9
}

delta() {
  local b=${1:-0} a=${2:-0}
  if [[ "$b" =~ ^[0-9]+$ && "$a" =~ ^[0-9]+$ ]] && (( a > b )); then
    printf '%s' $(( a - b ))
  else
    printf '0'
  fi
}

docker_root() {
  local dir=''
  if command -v docker >/dev/null 2>&1; then
    dir=$(docker info --format '{{.DockerRootDir}}' 2>/dev/null | awk 'NR==1 {print}') || dir=''
  fi
  [[ -n "$dir" && -d "$dir" ]] || dir=/var/lib/docker
  printf '%s\n' "$dir"
}

rm -f "$STATE/clean.request"

d_freed=0
j_freed=0
l_freed=0
c_freed=0

if command -v docker >/dev/null 2>&1; then
  ddir=$(docker_root)
  [[ -d "$ddir" ]] || ddir=/
  b=$(avail "$ddir")
  docker image prune -af --filter 'until=72h' >/dev/null 2>&1 || true
  docker builder prune -af >/dev/null 2>&1 || true
  docker network prune -f >/dev/null 2>&1 || true
  if [[ -d "$ddir/containers" ]]; then
    find "$ddir/containers" -name '*-json.log' -size +50M -exec truncate -s 0 {} + 2>/dev/null || true
  fi
  a=$(avail "$ddir")
  d_freed=$(delta "$b" "$a")
fi

b=$(avail /)
if command -v journalctl >/dev/null 2>&1; then
  journalctl --rotate >/dev/null 2>&1 || true
  journalctl --vacuum-size=100M --vacuum-time=14d >/dev/null 2>&1 || true
fi
a=$(avail /)
j_freed=$(delta "$b" "$a")

b=$(avail /)
find /var/log -type f \( -name '*.gz' -o -name '*.xz' -o -name '*.[0-9]' -o -name '*.old' \) -mtime +3 -delete 2>/dev/null || true
find /var/log -maxdepth 1 -type f -name 'btmp' -size +50M -exec truncate -s 0 {} + 2>/dev/null || true
rm -rf /var/lib/systemd/coredump/* /var/crash/* 2>/dev/null || true
a=$(avail /)
l_freed=$(delta "$b" "$a")

b=$(avail /)
if command -v apt-get >/dev/null 2>&1; then
  apt-get clean >/dev/null 2>&1 || true
  rm -rf /var/cache/apt/archives/partial/* 2>/dev/null || true
fi
find /var/tmp -type f -mtime +7 -delete 2>/dev/null || true
find /tmp -maxdepth 2 -type f -mtime +7 ! -name '*.sock' ! -name '*.pid' ! -name 'sbln-ready' -delete 2>/dev/null || true
a=$(avail /)
c_freed=$(delta "$b" "$a")

after=$(avail /)
[[ "$after" =~ ^[0-9]+$ ]] || after=0
freed=$(( d_freed + j_freed + l_freed + c_freed ))

mkdir -p "$STATE"
printf '{"ok": true, "freed": %s, "free": %s, "at": %s, "details": {"docker": %s, "journald": %s, "logs": %s, "cache": %s}}\n' \
  "$freed" "$after" "$(date +%s)" "$d_freed" "$j_freed" "$l_freed" "$c_freed" > "$STATE/clean.result.tmp"
chmod 644 "$STATE/clean.result.tmp"
mv "$STATE/clean.result.tmp" "$STATE/clean.result"

echo "docker: $((d_freed / 1048576)) MB, journald: $((j_freed / 1048576)) MB, логи: $((l_freed / 1048576)) MB, кеш/tmp: $((c_freed / 1048576)) MB"
echo "освобождено $((freed / 1048576)) MB, свободно $((after / 1073741824)) GB"
