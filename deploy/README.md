# Linux deployment

The `documind-prod` Compose project runs a pinned API and Ollama release, PostgreSQL with pgvector, and Redis. It binds the API to `127.0.0.1:5080` on the server. The developer dashboard is at `/developer`. The optional Nginx virtual host provides public HTTPS and key-protected Swagger documentation. The production API stays in Production mode.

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

## Public HTTPS on an existing Nginx host

Use a DNS name that resolves to the server. If the name embeds the public IP through [sslip.io](https://sslip.io/), an IP change requires a new hostname and certificate. Keep ports 80 and 443 reachable. Leave 5080 private. These steps assume Ubuntu with an existing Certbot account, the shared `options-ssl-nginx.conf` file, and Nginx loading `sites-enabled/*` in the HTTP context. Check existing routes and default hosts before and after installation.

Copy [documind.conf](documind.conf), [export-swagger.sh](export-swagger.sh) and the three `swagger-login.*` files to `/opt/documind/`. The Swagger export requires Python 3 and Nginx with the [auth_request module](https://nginx.org/en/docs/http/ngx_http_auth_request_module.html). For a **first installation**, set `DOMAIN` to the actual lowercase hostname in a root Bash shell. The site name sorts after existing ERP sites to preserve their default routing. Validate every change with `nginx -t` before reloading.

```bash
set -eu
cd /opt/documind
nginx -V 2>&1 | grep -q -- --with-http_auth_request_module
bash export-swagger.sh
domain=${DOMAIN:?Set DOMAIN to the DNS name}
[[ "$domain" =~ ^[a-z0-9][a-z0-9.-]+$ ]]
site=/etc/nginx/sites-available/zz-documind
link=/etc/nginx/sites-enabled/zz-documind
webroot=/var/www/documind-acme
[[ ! -e "$site" && ! -L "$site" && ! -e "$link" && ! -L "$link" ]]
install -d -m 0755 "$webroot/.well-known/acme-challenge"
sed -e '/^# HTTPS/,$d' -e "s/documind\.example\.org/$domain/g" documind.conf > "$site"
ln -s "$site" "$link"
if ! nginx -t || ! systemctl reload nginx; then
    unlink "$link"
    exit 1
fi
certbot certonly --webroot -w "$webroot" --cert-name "$domain" -d "$domain" \
  --non-interactive --keep-until-expiring --deploy-hook "/usr/bin/systemctl reload nginx"
cp -p "$site" /opt/documind/nginx-http.save
sed "s/documind\.example\.org/$domain/g" documind.conf > "$site.new"
mv -T "$site.new" "$site"
if ! nginx -t || ! systemctl reload nginx; then
    cp -p /opt/documind/nginx-http.save "$site"
    nginx -t && systemctl reload nginx
    exit 1
fi
systemctl is-active certbot.timer
certbot renew --cert-name "$domain" --dry-run --run-deploy-hooks
curl -fsS "https://$domain/health"
```

From another machine, check the HTTP redirect, dashboard, static assets and health response over trusted TLS. Nginx serves a public JSON directory at both `GET /api/v1` and `GET /api/v1/`. It lists dashboard and health links plus common client routes. Use `/health` to check the running services. Check that anonymous requests to `/api/v1/documents` return 401 and that `/api/v1/developers` returns 404.

Provision workspaces over server loopback using the operator credential. Owners use their production owner token at `/developer` to manage keys. Applications use their scoped keys with `/api/v1`. The proxy allows uploads up to the application's 25 MiB file limit with multipart overhead and disables response buffering for streaming chat.

To withdraw the public site, verify that `/etc/nginx/sites-enabled/zz-documind` is the DocuMind symlink, unlink only that symlink, then run `nginx -t && systemctl reload nginx`. Check existing sites again. This leaves the private stack running and removes the HTTP challenge route required for renewals.

## Swagger with a production API key

Visit `/swagger/index.html` over HTTPS. Enter the application's `dm_key_` value without a Bearer prefix. Select **Open Swagger UI**, expand **GET /api/v1/documents**, then select **Try it out** and **Execute**. Requests run against the live workspace. Uploads and deletes change real data. Sign out when finished. Generated curl examples may contain your key.

The login form and generic UI assets are public. Nginx checks the key on each schema fetch via an internal read-only request to the documents endpoint. Each successful login counts as one request. The API authenticates each subsequent operation independently. The schema includes only versioned document and chat operations. A missing or revoked key should return 401 on `/swagger/v1/swagger.json`. Keep the internal authentication path private.

After every API upgrade or rollback, run `bash /opt/documind/export-swagger.sh` as root. This generates the schema and bundled Swagger assets from a disposable copy of the running API image with networking disabled, no production secrets and no mounted data. It switches the static directory symlink after validating the export. Recheck sign-in and a read-only operation. If an export fails, the previous files remain in place.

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
