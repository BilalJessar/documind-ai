"""Run the synthetic RAG benchmark on an isolated local Compose stack."""
import argparse
from datetime import datetime, timezone
import json
from math import ceil, isfinite
import os
from pathlib import Path
import secrets
import subprocess

ROOT = Path(__file__).resolve().parents[1]
EVAL = ROOT / "evaluation"
LOCAL = ROOT / ".local" / "eval"


def fixtures():
    corpus = json.loads((EVAL / "corpus.json").read_text(encoding="utf-8"))
    cases = json.loads((EVAL / "questions.json").read_text(encoding="utf-8"))
    if len({q["question"].strip().casefold() for q in cases}) != len(cases):
        raise ValueError("Duplicate evaluation question")
    if not 0 < sum(q["answer"] is None for q in cases) < len(cases):
        raise ValueError("Include both answerable and unsupported questions")
    for q in cases:
        if q["answer"] is None:
            if "file" in q or "page" in q or q.get("scoped"):
                raise ValueError("Unexpected evidence on unsupported question")
            continue
        pages = corpus[q["file"]]
        if not 1 <= q["page"] <= len(pages) or not q["answer"] or (
                q["answer"].casefold() not in pages[q["page"] - 1].casefold()):
            raise ValueError(f"Missing evidence for {q['question']}")
    return cases


def score(cases, rows):
    if [r["question"] for r in rows] != [q["question"] for q in cases]:
        raise ValueError("Incomplete run or different question set")
    supported = hits = accurate = fallback = relevant = emitted = 0
    times = []
    for q, row in zip(cases, rows):
        if not isfinite(row["milliseconds"]) or row["milliseconds"] <= 0:
            raise ValueError("Invalid timing")
        times.append(row["milliseconds"])
        emitted += len(row["citations"])
        if q["answer"] is None:
            fallback += row["answerSource"] == "general_ai" and not row["citations"]
            continue
        supported += 1
        source = {"file": q["file"], "page": q["page"]}
        hits += source in row["hits"][:5]
        relevant += row["citations"].count(source)
        # A missing citation or any extra incorrect reference fails the question.
        accurate += (row["answerSource"] == "document" and bool(row["citations"])
                     and all(c == source for c in row["citations"]))
    times.sort()
    return {
        "Retrieval hit@5": (hits, supported),
        "Citation accuracy": (accurate, supported),
        "Citation precision": (relevant, emitted),
        "Unsupported fallback": (fallback, len(rows) - supported),
        "p50 ms": times[ceil(len(times) * .50) - 1],
        "p95 ms": times[ceil(len(times) * .95) - 1],
    }


def credential(name):
    path = LOCAL / name
    if not path.exists():
        with path.open("x", encoding="ascii") as out:
            path.chmod(0o600)
            out.write(secrets.token_hex(32))
    return path.read_text(encoding="ascii").strip()


def run(running, stop):
    (LOCAL / "uploads").mkdir(parents=True, exist_ok=True)
    # Avoid inheriting overrides from the normal development stack's .env.
    env = dict(os.environ, COMPOSE_DISABLE_ENV_FILE="1", DOCUMIND_DB_PASSWORD=credential("db.txt"),
               DOCUMIND_ADMIN_TOKEN=credential("admin.txt"), DOCUMIND_DEVELOPER_ACCESS="true",
               DOCUMIND_DAILY_LIMIT="1000", DOCUMIND_API_PORT="15081", DOCUMIND_DB_PORT="15433",
               DOCUMIND_REDIS_PORT="16380", DOCUMIND_UPLOADS_DIR="./.local/eval/uploads",
               DOCUMIND_CHAT_MODEL="llama3.2:1b-instruct-q4_K_M", DOCUMIND_LOADED_MODELS="2")
    compose = ["docker", "compose", "-p", "documind-eval", "-f", "docker-compose.yml",
               "-f", "evaluation/compose.yaml"]
    if stop:
        subprocess.run([*compose, "stop"], cwd=ROOT, env=env, check=True)
        return None
    if not running:
        subprocess.run([*compose, "up", "-d", "--build", "--wait", "--wait-timeout", "900"],
                       cwd=ROOT, env=env, check=True)
    path = LOCAL / datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ.jsonl")
    print(f"Writing {path}", flush=True)
    subprocess.run(["dotnet", "run", "-c", "Release", "--", str(path)], cwd=EVAL, env=env, check=True)
    return path


def read_report(questions, path):
    rows = [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]
    return score(questions, rows)


def display(value):
    if isinstance(value, tuple):
        n, total = value
        return f"{n}/{total} ({n/total:.1%})" if total else "N/A (0 citations)"
    return f"{value:.0f}"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group()
    source.add_argument("--report", type=Path, help="Score an existing JSONL file without starting Docker")
    source.add_argument("--running", action="store_true", help="Reuse the already built evaluation stack")
    source.add_argument("--stop", action="store_true", help="Stop only the evaluation stack and retain data")
    parser.add_argument("--compare", type=Path, help="Show a previous run alongside the new results")
    args = parser.parse_args()
    questions = fixtures()
    previous = read_report(questions, args.compare) if args.compare else None
    report = args.report or run(args.running, args.stop)
    if not report:
        raise SystemExit(0)
    results = read_report(questions, report)
    if previous:
        print(f"{'Metric':24} {'Previous':>20} {'Current':>20}")
    for label, value in results.items():
        before = f"{display(previous[label]):>20} " if previous else ""
        print(f"{label:24} {before}{display(value):>20}")
