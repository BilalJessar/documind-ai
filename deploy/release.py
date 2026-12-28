"""Pull only a successful main release. Run from /opt/documind via systemd."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
from urllib.request import Request, urlopen

REPO = "BilalJessar/documind-ai"
PREFIX = "ghcr.io/" + REPO.lower()
COMPOSE = Path("compose.yaml")
PREVIOUS = Path("release.previous")
PENDING = Path("release.pending")
BLOCKED = Path("release.blocked")
SERVICES = ("api", "ollama")
JOBS = {"verify", "publish / Build and check Linux amd64",
        "publish / Build and check Linux arm64", "publish / Publish verified multi-platform images"}


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def run(*args, timeout=90):
    return subprocess.check_output(args, stdin=subprocess.DEVNULL, timeout=timeout)


def compose(*args, **kwargs):
    return run("docker", "compose", *args, **kwargs).decode().strip()


def github(path):
    request = Request("https://api.github.com/repos/" + REPO + "/" + path,
                      headers={"User-Agent": "DocuMind-release", "Cache-Control": "no-cache"})
    with urlopen(request, timeout=20) as response:
        return json.load(response)


def head():
    sha = github("git/ref/heads/main")["object"]["sha"]
    require(re.fullmatch("[a-f0-9]{40}", sha), "Invalid main revision")
    return sha


def approved(sha):
    runs = github("actions/workflows/ci-build-test.yml/runs?branch=main&event=push&per_page=1")["workflow_runs"]
    if not runs or runs[0]["head_sha"] != sha or runs[0]["status"] != "completed":
        return False
    item = runs[0]
    require(item["event"] == "push" and item["head_branch"] == "main"
            and item["conclusion"] == "success" and item["head_repository"]["full_name"].lower() == REPO.lower(),
            "Latest main build did not pass")
    jobs = github(f"actions/runs/{int(item['id'])}/jobs")["jobs"]
    require(JOBS <= {j["name"] for j in jobs if j["conclusion"] == "success" and j["head_sha"] == sha},
            "Missing successful verification or publish job")
    return True


def migrations(sha):
    items = github(f"contents/src/DocuMind.Infrastructure/Persistence/Migrations?ref={sha}")
    require(0 < len(items) < 1000, "Cannot verify migrations")
    return sorted((entry["name"], entry["sha"]) for entry in items)


def verify_image(image, expected=None):
    fmt = '{{.Os}} {{.Architecture}} {{index .Config.Labels "org.opencontainers.image.revision"}}'
    details = run("docker", "image", "inspect", "--format", fmt, image).decode().split()
    require(details[:2] == ["linux", "arm64"] and len(details) == 3 and re.fullmatch("[0-9a-f]{40}", details[2]),
            "Image platform or revision missing")
    require(expected is None or details[2] == expected, "Wrong image revision")
    return details[2]


def current(text):
    images = {}
    for service in SERVICES:
        part = re.escape(PREFIX + "-" + service)
        refs = re.findall(part + r"@sha256:[a-f0-9]{64}\b", text)
        require(len(refs) == 1, "Expected a single pinned image for " + service)
        images[service] = refs[0]
    return images


def revision(text):
    versions = {verify_image(image) for image in current(text).values()}
    require(len(versions) == 1, "Mixed revisions")
    return versions.pop()


def candidate(old, sha):
    result = old
    for service, original in current(old).items():
        image = PREFIX + "-" + service
        def index(tag):
            return run("docker", "buildx", "imagetools", "inspect", "--raw", image + ":" + tag)
        raw = index("sha-" + sha)
        require(raw == index("main"), "Branch and commit tags differ")
        platforms = sorted((x["platform"]["os"], x["platform"]["architecture"])
                           for x in json.loads(raw)["manifests"])
        require(platforms == [("linux", "amd64"), ("linux", "arm64")], "Incomplete platform pair")
        ref = image + "@sha256:" + hashlib.sha256(raw).hexdigest()
        run("docker", "pull", "--platform", "linux/arm64", ref, timeout=360)
        verify_image(ref, sha)
        result = result.replace(original, ref)
    return result


def write(path, data):
    with tempfile.NamedTemporaryFile("w", dir=path.parent, delete=False) as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())
    os.replace(f.name, path)


def check():
    def get(path):
        return run("curl", "-fsS", "--max-time", "15", "http://127.0.0.1:5080" + path)
    require(json.loads(get("/health"))["status"] == "Healthy", "Health check failed")
    require(b"Manage API access" in get("/developer/index.html"), "Dashboard unavailable")
    status = run("curl", "-sS", "--max-time", "10", "-o", "/dev/null", "-w", "%{http_code}",
                 "http://127.0.0.1:5080/api/v1/documents")
    require(status == b"401", "Anonymous access check failed")
    for service, ref in current(COMPOSE.read_text()).items():
        container = compose("ps", "-q", service)
        actual = run("docker", "inspect", "--format", "{{.Config.Image}}", container).decode().strip()
        require(ref == actual, "Unexpected running image for " + service)


def activate(text):
    write(COMPOSE, text)
    compose("config", "--quiet")
    for service in ("ollama", "api"):
        compose("up", "-d", "--no-deps", "--pull", "never", "--wait", "--wait-timeout", "150",
                service, timeout=220)
    check()
    run("bash", "export-swagger.sh", timeout=120)
    check()


def recover():
    state = json.loads(PENDING.read_text())
    write(BLOCKED, state["target"])
    print("Restoring previous release. Blocking", state["target"], flush=True)
    activate(state["before"])
    PENDING.unlink()


def switch(before, after, target):
    write(PENDING, json.dumps({"target": target, "before": before}))
    try:
        activate(after)
        write(PREVIOUS, before)
    except Exception:
        recover()
        raise
    PENDING.unlink()


def deploy(mode, reviewed_migrations=None):
    if PENDING.exists():
        recover()
        raise RuntimeError("Recovered interrupted deployment. Review before retrying.")
    before = COMPOSE.read_text()
    active = revision(before)
    if mode == "rollback":
        after = PREVIOUS.read_text()
        target = revision(after)
        require(active != target, "Already on previous release")
        write(BLOCKED, active)
    else:
        target = head()
        if active == target:
            print("Already running", active)
            return
        require(not BLOCKED.exists() or BLOCKED.read_text() != target, "Release blocked after rollback")
        if not approved(target):
            print("Waiting for CI and CD", target)
            return
        if migrations(active) != migrations(target):
            # Only a manual, revision-specific review can authorize a schema change.
            # The unattended service passes no review and keeps the default hold.
            require(reviewed_migrations == f"{active}..{target}",
                    "Database migrations changed. Review schema compatibility.")
        after = candidate(before, target)
        require(head() == target, "Superseded during preflight")
        if mode == "check":
            print("Verified candidate", target)
            return
        check()
    run("bash", "backup.sh", timeout=600)
    if mode != "rollback":
        require(head() == target, "Superseded during backup")
    pending = compose("exec", "-T", "postgres", "psql", "-XAtq", "-U", "postgres", "-d", "documind",
                      "-c", "SELECT count(*) FROM documents WHERE status IN ('Pending','Processing')")
    require(pending == "0", "Ingestion active. Retry on the next poll.")
    switch(before, after, target)
    print("Verified deployment", target)


if __name__ == "__main__":
    import fcntl
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["check", "deploy", "rollback"])
    parser.add_argument("--reviewed-migrations", metavar="OLD_SHA..NEW_SHA",
                        help="Exact revision pair reviewed for forward and rollback compatibility")
    args = parser.parse_args()
    os.chdir("/opt/documind")
    os.umask(0o077)
    with open("release.lock", "w") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        deploy(args.mode, args.reviewed_migrations)
