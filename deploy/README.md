# Linux deployment

The API image serves the document workspace at `/app/` when developer access is enabled. The Nginx template proxies this prefix to the API. After deployment, open `/app/documents` directly, confirm that signing in with an application key survives reload, and check the browser console for CSP errors. Swagger and the workspace share the application session. The owner dashboard uses its own session.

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

Copy [documind.conf](documind.conf) and [export-swagger.sh](export-swagger.sh) to `/opt/documind/`. The Swagger export reads the login assets from the tested API image. Keep existing host `swagger-login.*` files for rollback to older images. The export requires Python 3 and Nginx with the [auth_request module](https://nginx.org/en/docs/http/ngx_http_auth_request_module.html). For a **first installation**, set `DOMAIN` to the actual lowercase hostname in a root Bash shell. The site name sorts after existing ERP sites to preserve their default routing. Validate every change with `nginx -t` before reloading.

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

Visit `/swagger/index.html` over HTTPS. Enter the application's `dm_key_` value without a Bearer prefix. Select **Open Swagger UI**, expand **GET /api/v1/documents**, then select **Try it out** and **Execute**. Requests run against the live workspace. Uploads and deletes change real data. For external clients supply your own Bearer key. Sign out of each tool when finished.

The login form and generic UI assets are public. Nginx verifies the application session on each schema fetch. Direct Bearer schema requests still use a metered documents check. Browser session restoration does not consume workspace quota. The API checks the original credential hash and revocation status on each request. Keep the internal authentication path private and do not enable cross-origin access to session endpoints. Browser requests require the matching role in `X-DocuMind-Session`. The API never accepts a cookie alone. Production cookies are Secure, HttpOnly, host-only and SameSite=Strict.

For the browser session upgrade, install the new proxy, exporter and release script. Review the migration between both full Git revisions. It adds only the browser_sessions table, indexes and a foreign key. Older images ignore the table. After validating a backup, run `python3 release.py deploy --reviewed-migrations "$OLD_SHA..$NEW_SHA"` for this exact pair. The timer still holds every schema change for manual review. Verify both logins, reload, sign-out and key revocation. If restoring an older database backup, clear restored browser sessions before reopening traffic to avoid restoring signed-out sessions.

After every API upgrade or rollback, run `bash /opt/documind/export-swagger.sh` as root. This generates the schema and bundled Swagger assets from a disposable copy of the running API image with networking disabled, no production secrets and no mounted data. It switches the static directory symlink after validating the export. Recheck sign-in and a read-only operation. If an export fails, the previous files remain in place.

## Automatic deployment and monitoring

For the OCR release, install the updated `documind.conf` and `export-swagger.sh` on existing hosts alongside the API rollout. Render the Nginx hostname as above, run `nginx -t`, reload and verify the protected schema lists `POST /api/v1/documents/{id}/reprocess`. The exporter also accepts the previous release's schema during rollback. The API image bundles Poppler and Tesseract and processes scans inside the API resource limits.

The production host polls the public repository every five minutes. This keeps SSH credentials out of Actions. A push to `main` runs CI and publishes the tested images. Other branches and pull requests cannot trigger the production poller. The host checks the current head, successful push run and jobs, matching main and commit indexes, both architectures, ARM64 image revision labels and EF migrations. Renaming the repository, CI workflow or jobs requires updating the checks in `release.py`.

Install the files from this directory as root after the private stack, HTTPS, Swagger and backup timer are working. The scripts assume the public GitHub repository, public GHCR images, Docker Buildx, the ARM64 host and the Nginx site name above.

```bash
set -eu
install -m 0600 release.py status.py test_release.py /opt/documind/
install -m 0644 documind-{release,monitor}.{service,timer} /etc/systemd/system/
cd /opt/documind
python3 test_release.py
python3 release.py check
systemctl daemon-reload
systemctl enable --now documind-release.timer documind-monitor.timer
python3 status.py
```

Enabling this timer grants trusted main branch writers control of scripts that run as root. Protect main and review changes to workflows, Dockerfiles, migrations and deployment files. For the first upgrade install this version of `release.py` and the matching Nginx template with its `/release.json` location. Keep the previous configuration and a verified backup. The poller retrieves six files from the digest-pinned API image and checks each against the exact Git commit. These are `release.py`, `test_release.py`, `status.py`, `backup.sh`, `export-swagger.sh` and `documind.conf`. Only the DocuMind virtual host is rendered. Nginx must pass `nginx -t` before reload. Secrets, systemd units, model tags and unrelated sites are outside this bundle. The poller preserves production Compose settings, replaces the two image pins, refreshes Swagger and verifies local and public health.

The poller checks the applied database history and runs the candidate migration classifier without network access. Automatic review accepts new plain tables, indexes on those tables and nullable columns without defaults. Changed history, drops, raw SQL and unknown operations require the exact revision pair after manual review. A successful image rollback keeps additive changes in the database. Recovery restores the previous host files and images. The release monitor workflow reads the target and status from `/release.json`, checks public health and reports the result in GitHub Actions. A superseding push cancels the need to verify an older revision. Investigate `review_required`, `rolled_back` or a timeout using the release journal.

Public registration uses `POST /api/v1/signup` and creates an independent empty workspace. The operator endpoint stays private. Nginx must overwrite X-Real-IP and Kestrel must stay bound to loopback. Default registration limits are 2 per IPv4 address or IPv6 /64 and 10 total per UTC day. Configure `DeveloperAccess__DailySignupsPerAddress` and `DeveloperAccess__DailySignups` on the API service. Set either to zero to disable self-service registration. Quota rows store daily keyed hashes and counts. The next successful signup clears older rows.

An activation, health or Swagger failure restores the prior Compose file and images. The next invocation recovers an interrupted switch using `release.pending`. A rejected revision stays in `release.blocked` to prevent a retry loop. Preflight failures leave the running stack intact. Resolve the fault and publish a corrected commit. Schema changes require a reviewed migration and recovery plan. Rollback preserves the live database and uploads. It cannot undo data changes. Retain the previous image pair locally.

To pause automatic updates and switch back to the previous compatible release, wait for the service to finish before running rollback.

```bash
cd /opt/documind
systemctl stop documind-release.timer
systemctl show documind-release.service -p ActiveState -p Result
# Once inactive, use the saved release.previous file.
python3 release.py rollback
systemctl start documind-release.timer
python3 status.py
```

### Operator checks

The two-minute monitor checks the API, Docker health and resource limits, local HTTPS routing, certificate expiry, anonymous access, file permissions, free disk, backup freshness, timers and ingestion. Existing failed documents produce warnings. A failed critical check exits nonzero and logs an alert. Logs stay on the host. A host outage or broken external network needs an independent check from outside Oracle.

```bash
sudo python3 /opt/documind/status.py
sudo journalctl -u documind-monitor.service -p warning --since today --no-pager
sudo journalctl -u documind-release.service -n 30 --no-pager
systemctl list-timers 'documind-*'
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
