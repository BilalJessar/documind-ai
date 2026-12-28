"""Launch DocuMind in Docker or on the host, or test a running API."""
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
OLLAMA = "http://127.0.0.1:11434"
ENV = os.environ.copy()


def run(*args):
    binary = shutil.which(args[0], path=ENV["PATH"])
    if not binary:
        raise RuntimeError(f"Install {args[0]} or add it to PATH.")
    subprocess.run([binary, *args[1:]], env=ENV, check=True)


def request(url, body=None, method=None, timeout=10):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(url, data, {"Content-Type": "application/json"}, method=method)
    with urllib.request.urlopen(req, timeout=timeout) as response:
        return json.loads(response.read() or b"null")


def models():
    try:
        return {m["name"] for m in request(OLLAMA + "/api/tags", timeout=3)["models"]}
    except (OSError, ValueError):
        return None


def configure(test_only=False):
    settings = Path(".env")
    if not test_only and not settings.exists() and not ENV.get("DOCUMIND_DB_PASSWORD"):
        settings.write_text("DOCUMIND_DB_PASSWORD=" + secrets.token_hex(24) + "\n", encoding="ascii")
    if not settings.exists():
        return
    for line in settings.read_text(encoding="utf-8-sig").splitlines():
        key, _, value = line.partition("=")
        if key.startswith("DOCUMIND_"):
            ENV.setdefault(key, value.strip().strip("\"'"))
    if not test_only and not ENV.get("DOCUMIND_DB_PASSWORD"):
        raise RuntimeError("Set DOCUMIND_DB_PASSWORD in .env first.")


def start():
    sdk = Path.home() / ".dotnet"
    if (sdk / "dotnet.exe").exists():
        ENV["DOTNET_ROOT"] = str(sdk)
        ENV["PATH"] = str(sdk) + os.pathsep + ENV["PATH"]

    password = ENV["DOCUMIND_DB_PASSWORD"]
    pg = ENV.get("DOCUMIND_DB_PORT", "55432")
    redis = ENV.get("DOCUMIND_REDIS_PORT", "56379")
    chat = ENV.get("DOCUMIND_CHAT_MODEL", "llama3.2:1b-instruct-q4_K_M")
    if ENV.get("DOCUMIND_UPLOADS_DIR"):
        ENV["StorageRoot"] = str(Path(ENV["DOCUMIND_UPLOADS_DIR"]).resolve())
    ENV.update(
        ASPNETCORE_ENVIRONMENT="Development", DOTNET_ENVIRONMENT="Development",
        ConnectionStrings__DefaultConnection=(
            f"Host=127.0.0.1;Port={pg};Database=documind;Username=documind_user;Password={password}"),
        ConnectionStrings__Redis=f"127.0.0.1:{redis}",
        AIProvider__Mode="Ollama", AIProvider__OllamaEndpoint=OLLAMA,
        AIProvider__ChatModel=chat, AIProvider__EmbeddingModel="nomic-embed-text",
        AIProvider__EnableDiagrams="false", OLLAMA_HOST="127.0.0.1:11434",
        OLLAMA_NUM_PARALLEL="1", OLLAMA_CONTEXT_LENGTH="4096",
        OLLAMA_MAX_LOADED_MODELS=ENV.get("DOCUMIND_LOADED_MODELS", "2"),
        OLLAMA_KEEP_ALIVE=ENV.get("DOCUMIND_KEEP_ALIVE", "30m"),
    )
    run("docker", "compose", "up", "-d", "--wait", "postgres", "redis")
    run("dotnet", "tool", "restore")
    run("dotnet", "build", "src/DocuMind.API", "-c", "Release", "-m:1", "-nr:false")
    run("dotnet", "ef", "database", "update", "--project", "src/DocuMind.Infrastructure",
        "--startup-project", "src/DocuMind.API", "--configuration", "Release", "--no-build")

    portable = ROOT / ".local/ollama/ollama.exe"
    cli = shutil.which("ollama")
    if portable.is_file():
        cli = str(portable)
        ENV["OLLAMA_MODELS"] = str(portable.parent / "models")
    server = None
    try:
        available = models()
        if available is None:
            if not cli:
                raise RuntimeError("Install Ollama first.")
            server = subprocess.Popen([cli, "serve"], env=ENV)
            for _ in range(30):
                time.sleep(1)
                available = models()
                if available is not None:
                    break
            if available is None:
                raise RuntimeError("Ollama did not start.")
        for name in ("nomic-embed-text", chat):
            if (name if ":" in name else name + ":latest") not in available:
                if not cli:
                    raise RuntimeError(f"Missing Ollama model {name}.")
                run(cli, "pull", name)
        if server is not None:
            print("Warming up retrieval and chat", flush=True)
            request(OLLAMA + "/api/embed", {"model": "nomic-embed-text", "input": "warmup"}, timeout=180)
            request(OLLAMA + "/api/generate", {"model": chat, "stream": False}, timeout=180)
        print(f"Once listening, open {API}/swagger or {API}/health", flush=True)
        run("dotnet", "run", "--project", "src/DocuMind.API", "-c", "Release", "--no-build",
            "--no-launch-profile", "--urls", API)
    finally:
        if server is not None and server.poll() is None:
            server.terminate()
            server.wait(timeout=15)


def test(sample="payment-policy.pdf"):
    print(request(API + "/health"))
    endpoint = API + "/api/documents"
    upload = subprocess.check_output(["curl", "--silent", "--show-error", "--write-out", "\\n%{http_code}",
                                      "-F", f"file=@samples/{sample};type=application/pdf", endpoint])
    body, status = upload.rsplit(b"\n", 1)
    if status == b"202":
        doc = json.loads(body)
        print("Uploaded", doc["fileName"], doc["id"], flush=True)
    elif status == b"409":
        doc = request(endpoint + "/" + json.loads(body)["documentId"])
        print("Using the existing sample", doc["id"], flush=True)
    else:
        raise RuntimeError(f"Sample upload returned HTTP {status.decode()}.")
    uri = endpoint + "/" + doc["id"]
    try:
        deadline = time.monotonic() + 240
        while doc["status"] in ("Processing", "Pending"):
            if time.monotonic() > deadline:
                raise TimeoutError("Sample processing timed out.")
            time.sleep(1)
            doc = request(uri)
        if doc["status"] != "Completed":
            raise RuntimeError(doc["errorMessage"])
        question = "Within how many days is payment due after receiving the invoice?"
        print(question, flush=True)
        reply = request(API + "/api/chat/ask", {"documentId": doc["id"], "question": question}, timeout=240)
        print(reply["answer"])
        cited = any(c["documentId"] == doc["id"] and c["pageNumber"] == 2
                    and c["fileName"] == doc["fileName"] for c in reply["citations"])
        if not cited or not re.search(r"\b45\b", reply["answer"]):
            raise RuntimeError("Expected 45 days with a citation to page 2.")
        print("PASS - answer and source page match the sample.")
    finally:
        if status == b"202":
            request(uri, method="DELETE")
            print("Removed this test's sample.")


if __name__ == "__main__":
    os.chdir(ROOT)
    try:
        if sys.argv[1:] not in ([], ["test"], ["test-ocr"], ["docker"]):
            sys.exit("Usage: py scripts/local.py [docker|test|test-ocr]")
        configure(test_only=sys.argv[1:] in (["test"], ["test-ocr"]))
        API = "http://127.0.0.1:" + ENV.get("DOCUMIND_API_PORT", "5080")
        if sys.argv[1:] == ["test"]:
            test()
        elif sys.argv[1:] == ["test-ocr"]:
            test("scanned-policy.pdf")
        elif sys.argv[1:] == ["docker"]:
            run("docker", "compose", "up", "--build", "-d", "--wait")
            print(f"Ready at {API}/swagger and {API}/health")
        else:
            start()
    except KeyboardInterrupt:
        pass
    except subprocess.CalledProcessError as exc:
        sys.exit(exc.output.decode() if exc.output else str(exc))
    except (OSError, RuntimeError) as exc:
        sys.exit(str(exc))
