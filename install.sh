#!/usr/bin/env bash
set -euo pipefail
channel=${1:-stable}
mode=${2:-}
[[ "$channel" = stable || "$channel" = proto ]] || { echo 'install.sh [stable|proto] [--local]' >&2; exit 1; }
[[ -z "$mode" || "$mode" = --local ]] || exit 1
[[ ${EUID:-$(id -u)} = 0 ]] || { echo 'Запусти через sudo/root' >&2; exit 1; }
BASE=${SBLN_BASE:-/opt/sbln}
REPO=${SBLN_REPO:-https://github.com/byLucz/sblngavna.git}
[[ "$BASE" =~ ^/[a-zA-Z0-9_./-]+$ && "$BASE" != / && "$BASE" != *..* ]] || exit 1
for tool in docker git jq; do
  command -v "$tool" >/dev/null || { echo "Нужен $tool" >&2; exit 1; }
done
docker info >/dev/null
docker compose version >/dev/null
mkdir -p "$BASE"
if [[ "$mode" = --local ]]; then
  [[ "$channel" = proto ]] || { echo '--local предназначен для стенда proto' >&2; exit 1; }
  [[ -n "${BASH_SOURCE[0]:-}" && -f "${BASH_SOURCE[0]}" ]] || { echo '--local запускается из checkout' >&2; exit 1; }
  ROOT=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
else
  branch=master
  ROOT="$BASE/app"
  if [[ "$channel" = proto ]]; then branch=proto; ROOT="$BASE/proto"; fi
  if [[ -d "$ROOT/.git" ]]; then
    git -C "$ROOT" fetch -q origin --tags
    git -C "$ROOT" checkout -q "$branch"
    git -C "$ROOT" reset -q --hard "origin/$branch"
  else
    git clone --branch "$branch" --recurse-submodules "$REPO" "$ROOT"
  fi
fi
if [[ -d "$ROOT/.git" ]]; then git -C "$ROOT" submodule update --init --recursive; fi
install -d -m 0755 /usr/local/bin
if [[ "$channel" = proto ]]; then
  install -m 0755 "$ROOT/sbln.sh" /usr/local/bin/sblnproto
else
  install -m 0755 "$ROOT/sbln.sh" /usr/local/bin/sbln
fi
CONFIG="$BASE/config.json"
example=config.example.json
if [[ "$channel" = proto ]]; then CONFIG="$BASE/config-proto.json"; example=config-proto.example.json; fi
SBLN_GROUP=${SBLN_GROUP:-sbln}
getent group "$SBLN_GROUP" >/dev/null || groupadd --system "$SBLN_GROUP"
config_user=${SBLN_CONFIG_USER:-${SUDO_USER:-}}
if [[ -n "$config_user" ]]; then
  config_uid=$(id -u -- "$config_user")
  usermod -aG "$SBLN_GROUP" "$config_user"
elif [[ -f "$CONFIG" ]]; then
  config_uid=$(stat -c %u -- "$CONFIG")
else
  config_uid=$(id -u)
fi
if [[ ! -f "$CONFIG" ]]; then
  install -m 0660 -o "$config_uid" -g "$SBLN_GROUP" "$ROOT/config/$example" "$CONFIG"
  if [[ "$channel" = proto ]]; then
    echo "Создан $CONFIG. Заполни конфиг (sblnproto config) и повтори установку."
  else
    echo "Создан $CONFIG. Заполни конфиг (sbln config) и повтори установку."
  fi
  [[ -n "$config_user" ]] || echo "Для доступа админа к конфигу: usermod -aG $SBLN_GROUP <user>"
  exit 1
fi
chown "$config_uid:$SBLN_GROUP" "$CONFIG"
chmod 0660 "$CONFIG"
[[ -n "$config_user" ]] || echo "Для доступа админа к конфигу: usermod -aG $SBLN_GROUP <user>"
bash "$ROOT/sbln.sh" config-sync "$ROOT/config/$example" "$CONFIG"
if [[ "$channel" = proto ]]; then
  exec bash /usr/local/bin/sblnproto hotswap "$ROOT"
fi
command -v systemctl >/dev/null || { echo 'Нужен systemd для sbln-service' >&2; exit 1; }
bash /usr/local/bin/sbln build "$ROOT"
docker_bin=$(command -v docker)
cat > /etc/systemd/system/sbln-service.service <<EOF
[Unit]
Description=sbln bot
After=docker.service network-online.target
Requires=docker.service

[Service]
Type=simple
WorkingDirectory=$ROOT
ExecStart=$docker_bin compose --project-name sbln-stable up --no-build
ExecStop=$docker_bin compose --project-name sbln-stable down
Restart=always
RestartSec=10

[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload
systemctl enable sbln-service
systemctl restart sbln-service
bash /usr/local/bin/sbln wait
echo 'Готово. Меню: sbln'
