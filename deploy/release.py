"""Pull only a successful main release. Run from /opt/documind via systemd."""
import argparse
import ast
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
PREVIOUS_HOST = Path("release.previous-host")
SITE = Path("/etc/nginx/sites-available/zz-documind")
PUBLIC_STATUS = Path("/var/www/documind-public/release.json")
HOST_FILES = ("documind.conf", "export-swagger.sh", "backup.sh", "status.py", "test_release.py", "release.py")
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


def additive(previous, proposed, image):
    # Never auto-approve a rewrite, deletion or insertion into applied history.
    old, new = dict(previous), dict(proposed)
    snapshot = "ApplicationDbContextModelSnapshot.cs"
    if any(new.get(k) != v for k, v in old.items() if k != snapshot):
        return False
    def ids(files):
        return sorted(k[:-3] for k in files if re.fullmatch(r"\d{14}_\w+\.cs", k))
    applied = ids(old)
    upcoming = ids(new)
    extra = upcoming[len(applied):]
    if not applied or not extra or upcoming[:len(applied)] != applied or snapshot not in new:
        return False
    if set(new) - set(old) != {i + suffix for i in extra for suffix in (".cs", ".Designer.cs")}:
        return False
    history = compose("exec", "-T", "postgres", "psql", "-XAtq", "-U", "postgres", "-d", "documind",
                      "-c", 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY 1')
    if history.splitlines() != applied:
        return False
    result = run("docker", "run", "--rm", "--network", "none", "--read-only", "--cap-drop=ALL",
                 "--security-opt=no-new-privileges", "--memory=384m", "--cgroup-parent=documind.slice",
                 "--tmpfs", "/tmp:rw,noexec,nosuid,size=32m", image, "--check-migrations", *applied)
    return result.strip() == b"additive"


def bundle(image, target):
    # Read only these files from the same tested, digest-pinned image. Never copy
    # Compose, environment files, SSH keys or systemd units from a release.
    container = run("docker", "create", "--network", "none", image).decode().strip()
    try:
        files = {}
        expected = {item["name"]: item["sha"] for item in github(f"contents/deploy?ref={target}")
                    if item["type"] == "file"}
        with tempfile.TemporaryDirectory() as root:
            for name in HOST_FILES:
                path = Path(root, name)
                run("docker", "cp", f"{container}:/release/{name}", str(path))
                require(not path.is_symlink() and path.is_file() and 0 < path.stat().st_size <= 262144,
                        "Invalid deployment file " + name)
                data = path.read_bytes()
                # Match the Git blob ID of each file to the checked main commit.
                blob = b"blob " + str(len(data)).encode() + b"\0" + data
                require(hashlib.sha1(blob, usedforsecurity=False).hexdigest() == expected.get(name),
                        "Host file does not match the release commit: " + name)
                files[name] = data.decode("utf-8")
                if name.endswith(".py"):
                    ast.parse(files[name], filename=name)
                if name.endswith(".sh"):
                    run("bash", "-n", str(path))
        return files
    finally:
        run("docker", "rm", container)


def host_files():
    return {name: Path(name).read_text() for name in HOST_FILES}


def install_host(files):
    require(set(files) == set(HOST_FILES), "Incomplete deployment files")
    require(Path("/etc/nginx/sites-enabled/zz-documind").resolve() == SITE, "Unexpected site link")
    host = re.search(r"^\s*server_name ([a-z0-9.-]+);", SITE.read_text(), re.M)[1]
    rendered = files["documind.conf"].replace("documind.example.org", host)
    names = re.findall(r"^\s*server_name\s+([^;]+);", rendered, re.M)
    require(names == [host, host] and "default_server" not in rendered and
            "location = /_documind_swagger_auth" in rendered and "location = /release.json" in rendered,
            "Unexpected proxy configuration")
    changed = SITE.read_text() != rendered
    if changed:
        write(SITE, rendered)
        SITE.chmod(0o644)
    run("nginx", "-t")
    for name in HOST_FILES:
        if Path(name).read_text() != files[name]:
            write(Path(name), files[name])
    if changed:
        run("systemctl", "reload", "nginx")


def report(target, status):
    require(re.fullmatch("[a-f0-9]{40}", target), "Invalid release revision")
    write(PUBLIC_STATUS, json.dumps({"target": target, "status": status}) + "\n")
    PUBLIC_STATUS.chmod(0o644)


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
    if "host" in state:
        install_host(state["host"])
    activate(state["before"])
    if "host" in state:
        report(state["target"], "rolled_back")
    PENDING.unlink()


def switch(before, after, target, files=None):
    state = {"target": target, "before": before}
    if files is not None:
        state["host"] = host_files()
    write(PENDING, json.dumps(state))
    try:
        if files is not None:
            install_host(files)
        activate(after)
        if files is not None:
            run("python3", "-B", "-c", "import status; status.https()")
            write(PREVIOUS_HOST, json.dumps({"compose": before, "host": state["host"]}))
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
        saved = json.loads(PREVIOUS_HOST.read_text())
        require(saved["compose"] == after, "Previous host files do not match the image set")
        files = saved["host"]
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
        after = candidate(before, target)
        api = current(after)["api"]
        old, new = migrations(active), migrations(target)
        if old != new and reviewed_migrations != f"{active}..{target}" and not additive(old, new, api):
            if mode == "deploy":
                report(target, "review_required")
            raise RuntimeError("Database migrations changed. Review schema compatibility.")
        files = bundle(api, target)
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
    report(target, "deploying")
    switch(before, after, target, files)
    report(target, "deployed")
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
