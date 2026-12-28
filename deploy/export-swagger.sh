#!/usr/bin/env bash
# Run after deploying the API, before enabling the DocuMind Nginx site.
set -euo pipefail
cd /opt/documind
umask 022
api=$(docker compose ps -q api)
image=$(docker inspect --format '{{.Image}}' "$api")
# Use the running release's embedded assets. No shared environment, volumes or network.
docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$api" |
  grep -ix 'DeveloperAccess__Enabled=true' >/dev/null
root=/var/www/documind-public
install -d -m 0755 "$root"
work=$(mktemp -d "$root/release.XXXXXXXX")
sandbox=
cleanup() {
  if [[ -n "$sandbox" ]]; then docker rm -f "$sandbox" >/dev/null; fi
  if [[ -n "$work" && ! -L "$work" && "$(readlink "$root/swagger" || true)" != "$work" ]]; then
    rm -rf -- "$work"
  fi
}
trap cleanup EXIT
sandbox=$(docker run -d --network none --cgroup-parent documind.slice \
  --memory 384m --security-opt no-new-privileges --no-healthcheck \
  -e ASPNETCORE_ENVIRONMENT=Development -e ASPNETCORE_HTTP_PORTS=8080 \
  -e ConnectionStrings__DefaultConnection=Host=127.0.0.1 \
  -e DeveloperAccess__Enabled=true -e DeveloperAccess__AdminToken="$(openssl rand -hex 32)" \
  -e Database__ApplyMigrations=false "$image")
fetch() {
  docker exec "$sandbox" curl -fsS --retry 5 --retry-connrefused --retry-delay 1 \
    --max-time 15 "http://127.0.0.1:8080/swagger/$1" > "$work/$1"
  test -s "$work/$1"
}
mkdir "$work/v1"
fetch v1/swagger.json
fetch swagger-ui-bundle.js
fetch swagger-ui.css
python3 - "$work/v1/swagger.json" <<'PY'
import json, sys
from pathlib import Path
path = Path(sys.argv[1])
spec = json.loads(path.read_text())
allowed = {"/api/v1/" + route for route in (
    "documents", "documents/{id}", "chat/ask", "chat/stream", "chat/diagram")}
# The previous verified release still needs to export its own schema on rollback.
retry = "/api/v1/documents/{id}/reprocess"
if retry in spec["paths"]:
    allowed.add(retry)
spec["paths"] = {k:v for k,v in spec["paths"].items() if k in allowed}
if spec["paths"].keys() != allowed or "Bearer" not in spec["components"]["securitySchemes"]:
    raise SystemExit("Unexpected API routes or authentication scheme")
spec["servers"] = [{"url": "/"}]
spec["info"]["title"] = "DocuMind AI"
spec["info"]["description"] = "Live workspace. Requests use your production key and count toward your daily limit."
# Keep only schemas referenced by the application routes.
schemas = spec["components"].pop("schemas", {})
keep = spec["components"]["schemas"] = {}
while True:
    used = json.dumps(spec)
    missing = [k for k in schemas if k not in keep and '"#/components/schemas/' + k + '"' in used]
    if not missing:
        break
    for key in missing:
        keep[key] = schemas[key]
path.write_text(json.dumps(spec))
PY
if docker exec "$sandbox" test -f /app/wwwroot/swagger/swagger-login.js; then
  fetch index.html
  fetch swagger-login.css
  fetch swagger-login.js
else
  # Older releases used the host's standalone bearer login.
  install -m 0644 swagger-login.html "$work/index.html"
  install -m 0644 swagger-login.css swagger-login.js "$work/"
fi
chmod 0755 "$work"
ln -s "$work" "$work.next"
mv -Tf "$work.next" "$root/swagger"
echo "Exported Swagger from $image to $work"
