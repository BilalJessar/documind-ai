"""DocuMind operator check. Never log headers, workspace identifiers or response bodies."""
import json
import os
from pathlib import Path
import re
import shutil
import time
from urllib.parse import urlsplit

from release import check, compose, COMPOSE, PENDING, revision, run, require


def host():
    site = Path("/etc/nginx/sites-enabled/zz-documind").read_text()
    name = re.search(r"^\s*server_name ([\w.-]+);", site, re.M)[1]
    require(urlsplit("https://" + name).hostname == name, "Invalid site")
    return name


def https():
    name = host()
    run("openssl", "x509", "-checkend", "604800", "-noout", "-in",
        f"/etc/letsencrypt/live/{name}/fullchain.pem")
    for path, expected in [("/health", "200"), ("/developer/index.html", "200"),
                           ("/swagger/index.html", "200"), ("/swagger/v1/swagger.json", "401"),
                           ("/api/v1/keys", "401"), ("/api/v1/developers", "404")]:
        status = run("curl", "-sS", "--max-time", "10", "--resolve", name + ":443:127.0.0.1",
                     "-o", "/dev/null", "-w", "%{http_code}", "https://" + name + path)
        require(status.decode() == expected, f"Unexpected HTTP status on {path}")
    return name


def storage():
    root = Path("/var/backups/documind")
    recent = max(p for p in root.iterdir() if re.fullmatch(r"\d{8}T\d{6}Z", p.name))
    require(time.time() - recent.stat().st_mtime < 93600, "Backup older than 26 hours")
    for file in ("database.dump", "uploads.tar", "SHA256SUMS"):
        require((recent / file).stat().st_size, "Incomplete backup")
    for path in (root, recent, Path.cwd(), Path(".env"), Path("uploads")):
        require(path.stat().st_mode & 0o077 == 0, "Unsafe file permissions")
    free = shutil.disk_usage(root).free / 2**30
    require(free > 5, "Under 5 GiB available")
    return f"{recent.name}, {free:.1f} GiB free"


def runtime():
    check()
    for service in ("api", "postgres", "redis", "ollama"):
        container = compose("ps", "-q", service)
        state = run("docker", "inspect", "--format",
                    "{{.HostConfig.CgroupParent}} {{.State.Health.Status}}", container)
        require(state.strip() == b"documind.slice healthy", service + " unhealthy or outside slice")
    require(compose("port", "api", "8080") == "127.0.0.1:5080", "Unexpected API binding")
    base = Path("/sys/fs/cgroup/documind.slice")
    quota, period = (base / "cpu.max").read_text().split()
    require(int(quota) * 5 == int(period) * 4 and int((base / "memory.max").read_text()) == 4 * 2**30,
            "Unexpected resource limits")
    events = dict(line.split() for line in (base / "memory.events").read_text().splitlines())
    require(events["oom_kill"] == "0", "OOM kill recorded")
    return revision(COMPOSE.read_text())[:12]


def timers():
    for unit in ("documind-backup", "documind-release", "certbot", "documind-monitor"):
        run("systemctl", "is-active", unit + ".timer")
        result = run("systemctl", "show", "-p", "Result", "--value", unit + ".service")
        if unit != "documind-monitor":
            require(result.strip() == b"success", unit + " failed")
    require(not PENDING.exists(), "Incomplete release")
    return "active"


def ingestion():
    row = compose("exec", "-T", "postgres", "psql", "-XAtq", "-U", "postgres", "-d", "documind",
                  "-c", """SELECT count(*) FILTER (WHERE status='Failed'),
                  count(*) FILTER (WHERE status IN ('Processing','Pending')
                  AND created_at_utc < now() - interval '30 minutes') FROM documents""")
    failed, stalled = map(int, row.split("|"))
    require(not stalled, "Ingestion waiting over 30 minutes")
    return f"{failed} failed documents in storage" if failed else "no failures"


def main():
    failures = 0
    for probe in (runtime, https, storage, timers, ingestion):
        try:
            result = probe()
            prefix = "<4>WARN" if probe == ingestion and result != "no failures" else "OK"
            print(prefix, probe.__name__, result)
        except Exception as exc:
            failures += 1
            print("<3>ALERT", probe.__name__, str(exc) if isinstance(exc, RuntimeError) else type(exc).__name__)
    return int(failures > 0)


if __name__ == "__main__":
    os.chdir("/opt/documind")
    raise SystemExit(main())
