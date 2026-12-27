#!/usr/bin/env bash
# Run as root from the dedicated deployment directory on a systemd Docker host.
set -euo pipefail
cd /opt/documind
umask 077
[[ $(id -u) == 0 ]]
[[ $(docker info --format '{{.CgroupDriver}}:{{.CgroupVersion}}') == systemd:2 ]]
if [[ ! -f .env ]]; then
  [[ ! -L .env ]]
  if docker volume inspect documind-prod_pgdata >/dev/null 2>&1; then
    echo 'Restore the original .env for the existing database.' >&2
    exit 1
  fi
  tmp=$(mktemp .env.XXXXXXXX)
  trap 'rm -f "$tmp"' EXIT
  for var in POSTGRES_PASSWORD DOCUMIND_DB_PASSWORD DOCUMIND_ADMIN_TOKEN; do
    printf '%s=' "$var" >> "$tmp"
    openssl rand -hex 32 >> "$tmp"
  done
  mv "$tmp" .env
fi
chmod 600 .env
install -d -o 1654 -g 1654 -m 0700 uploads
chmod 644 init-db.sql
docker compose config --quiet
install -m 0644 documind.slice /etc/systemd/system/documind.slice
systemctl daemon-reload
systemctl start documind.slice
slice=/sys/fs/cgroup/documind.slice
read -r quota period < "$slice/cpu.max"
[[ $quota != max && $((quota * 100 / period)) == 80 ]]
[[ $(cat "$slice/memory.max") == 4294967296 ]]
echo 'DocuMind resource limits and configuration verified.'
