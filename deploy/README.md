# Private Linux deployment

The `documind-prod` Compose project runs a pinned API and Ollama release, PostgreSQL with pgvector, and Redis. It binds the API to `127.0.0.1:5080` on the server. The developer dashboard is at `/developer`. Swagger is disabled. Public HTTPS routing is a separate deployment step.

## First installation

Use a systemd Linux host with Docker Engine, the systemd cgroup v2 driver, Compose, Bash, OpenSSL and GNU command-line tools. Check that port 5080, the project name, paths and systemd units are unused. Confirm the existing applications are healthy. Keep the deployment separate from local development data.

Run as root from this repository's `deploy` directory on the host, in a clean shell without Compose or application environment overrides.

```bash
install -d -m 0700 /opt/documind
install -m 0600 compose.yaml init-db.sql setup.sh backup.sh documind.slice \
  documind-backup.service documind-backup.timer /opt/documind/
cd /opt/documind
bash setup.sh
docker compose pull
docker compose up -d --wait --wait-timeout 900
docker compose ps -a
curl -fsS http://127.0.0.1:5080/health
```

Setup generates database passwords and an operator token once in root-only `/opt/documind/.env`. Keep an encrypted recovery copy separately. Never print the expanded Compose configuration in logs. Use the operator token only for provisioning workspaces. Follow the [developer access instructions](../README.md#developer-access) to create scoped client keys. Production has its own accounts, documents and quotas.

The shared `documind.slice` ceiling is 80% of one CPU and 4 GiB RAM. The one-time model loader should exit with code 0. All four long-running containers should report healthy. Check each container's parent slice and the actual kernel limits after upgrades and reboots.

```bash
docker inspect --format '{{.Name}} {{.HostConfig.CgroupParent}} {{.State.Health.Status}}' $(docker compose ps -q)
cat /sys/fs/cgroup/documind.slice/{cpu.max,memory.max,memory.events}
ss -ltn 'sport = :5080'
```

To test from a workstation, use an SSH identity authorized on the host. Replace `USER@HOST` and keep the tunnel open while visiting `http://127.0.0.1:15080/health` or `/developer`.

```sh
ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:15080:127.0.0.1:5080 USER@HOST
```

## Daily backups

From `/opt/documind` as root, enable the timer and run the first snapshot manually.

```bash
install -m 0644 documind-backup.service documind-backup.timer /etc/systemd/system/
systemctl daemon-reload
systemctl enable --now documind-backup.timer
systemctl start documind-backup.service
systemctl list-timers documind-backup.timer
journalctl -u documind-backup.service -n 12 --no-pager
```

The timer runs at 02:30 UTC. The service retries failures after 15 minutes, up to three starts in two hours. Active ingestion or missing originals can prevent a snapshot. Check the journal and last successful snapshot after failures. Completed snapshots under `/var/backups/documind` rotate after seven days on a successful run. Each contains a PostgreSQL custom dump, matching original uploads, checksums and deployment configuration. Treat them as sensitive. Credentials in `.env`, downloaded models and Redis cache contents are excluded. These snapshots share the host disk. Arrange encrypted off-host storage for disaster recovery.

## Restore drill and rollback

Run from `/opt/documind` in a root Bash shell. Set `SNAPSHOT` to the absolute path of a trusted completed snapshot. This drill checks the dump against a fresh database in the same Postgres service with the existing roles. It extracts files into a private working directory. Check free space first.

```bash
set -euo pipefail
umask 077
(cd "${SNAPSHOT:?Select a snapshot}" && sha256sum --check SHA256SUMS)
stage=$(mktemp -d /var/backups/documind/.restore.XXXXXXXX)
tar -xf "$SNAPSHOT/uploads.tar" -C "$stage"
if [[ -s "$SNAPSHOT/uploads.sha256" ]]; then
  (cd "$stage" && sha256sum --check "$SNAPSHOT/uploads.sha256")
fi
db="dm_verify_$(date -u +%Y%m%d%H%M%S)"
docker compose exec -T postgres createdb -U postgres "$db"
docker compose exec -T postgres pg_restore --exit-on-error -U postgres -d "$db" < "$SNAPSHOT/database.dump"
docker compose exec -T postgres psql -X -U postgres -d "$db" -Atq -c \
  "SELECT file_hash_sha256 || '  ' || replace(id::text, '-', '') FROM documents ORDER BY id" \
  | cmp - "$SNAPSHOT/uploads.sha256"
docker compose exec -T postgres dropdb -U postgres "$db"
find "$stage" -maxdepth 1 -type f -delete
rmdir "$stage"
```

If a check fails, inspect the temporary database and directory before cleaning up those specific test resources. Keep the active database and uploads intact.

Before an upgrade, pause new writes, let ingestion finish, run a backup and record the verified image digests. To take DocuMind offline, disable the backup timer, wait for any running backup to finish and run `docker compose stop` from `/opt/documind`. Preserve the volumes, uploads and credentials. For a compatible schema, restore the previous verified Compose definition and matching images, restart and repeat the health and document tests. Startup migrations only move forward. For incompatible schema changes, restore the matching snapshot and credentials to a separate stack with fresh volumes, validate it and plan a controlled cutover. A first installation has no previous release to switch back to.
