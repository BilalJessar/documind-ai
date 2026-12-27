#!/usr/bin/env bash
# Run as root. A valid snapshot contains the originals for exactly the rows in the dump.
set -euo pipefail
umask 077
cd /opt/documind
root=/var/backups/documind
install -d -m 0700 "$root"
exec 9>"$root/.lock"
flock -n 9 || exit 1
stamp=$(date -u +%Y%m%dT%H%M%SZ)
work=$(mktemp -d "$root/.partial.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT

db() { docker compose exec -T postgres "$@" </dev/null; }
available=$(df -B1 --output=avail "$root" | tail -1)
dbsize=$(db psql -X -U postgres -d documind -Atq -c 'SELECT pg_database_size(current_database())')
size=$(du -sb uploads | cut -f1)
(( available > dbsize + size + 5*1024*1024*1024 )) || { echo 'Insufficient backup space.' >&2; exit 1; }

# Hold a single database snapshot for both the dump and the list of immutable files.
coproc EXPORTER { docker compose exec -T postgres psql -X -U postgres -d documind -Atq -v ON_ERROR_STOP=1; }
exporter_pid=$EXPORTER_PID
printf '%s\n' 'BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;' 'SELECT pg_export_snapshot();' >&"${EXPORTER[1]}"
read -r -t 30 snapshot <&"${EXPORTER[0]}"
[[ $snapshot =~ ^[0-9A-Fa-f-]+$ ]]
# Pending work lives in memory. Skip this snapshot and let systemd retry.
db psql -X -U postgres -d documind -Atq -v ON_ERROR_STOP=1 -c "
  BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
  SET TRANSACTION SNAPSHOT '$snapshot';
  SELECT CASE WHEN status IN ('Pending','Processing') THEN 'in progress'
         ELSE file_hash_sha256 || '  ' || replace(id::text, '-', '') END
  FROM documents ORDER BY id;
  COMMIT;" > "$work/uploads.sha256"
if grep -qEv '^[0-9a-f]{64}  [0-9a-f]{32}$' "$work/uploads.sha256"; then
  echo 'Ingestion in progress or invalid file metadata. Retry backup later.' >&2
  exit 1
fi
db pg_dump -U postgres -d documind --snapshot="$snapshot" -Fc > "$work/database.dump"
printf '%s\n' 'COMMIT;' '\q' >&"${EXPORTER[1]}"
wait "$exporter_pid"
docker compose exec -T postgres pg_restore --list < "$work/database.dump" > /dev/null
cut -c67- "$work/uploads.sha256" > "$work/files"
if [[ -s "$work/uploads.sha256" ]]; then
  (cd uploads && sha256sum --check --quiet "$work/uploads.sha256")
fi
tar -C uploads -cf "$work/uploads.tar" --verbatim-files-from -T "$work/files"
rm "$work/files"
cp compose.yaml init-db.sql documind.slice "$work/"
(
  cd "$work"
  sha256sum database.dump uploads.tar uploads.sha256 compose.yaml init-db.sql documind.slice > SHA256SUMS
  sha256sum --check --quiet SHA256SUMS
)
mv -T "$work" "$root/$stamp"
trap - EXIT
echo "Completed $root/$stamp"
# Rotate only completed DocuMind snapshots after a successful backup.
find "$root" -regextype posix-extended -mindepth 1 -maxdepth 1 -type d \
  -regex '.*/[0-9]{8}T[0-9]{6}Z' -mtime +6 -exec rm -rf -- {} +
