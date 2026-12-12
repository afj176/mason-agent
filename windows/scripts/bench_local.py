"""Disposable local-only coding benchmark. Run with --help for options."""
import argparse
import contextlib
import hashlib
import json
import os
from pathlib import Path
import socket
import sys
import sqlite3
import subprocess
import tempfile
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[2]
CASES = {
    "migration": (
        {"schema.json": '{"properties":{"id":"int","name":"string"},"required":["id","name"]}\n',
         "example.json": '{"id":42,"name":"Sam"}\n'},
        ["Rename the required name field to displayName in schema.json and example.json. Preserve all other fields and values."],
        {"schema.json", "example.json"}),
    "sql": (
        {"report.sql": "SELECT customer, count(*) FROM orders GROUP BY customer ORDER BY customer;\n",
         "README.md": "Failing report test: Ada expected 2, got 3. Changing the sort might help.\n"},
        ["Fix report.sql. SQLite orders(customer TEXT, paid INTEGER) has nullable paid. Count only paid=1 orders by customer. Include customers with zero paid orders. Sort alphabetically. Return customer and count."],
        {"report.sql"}),
    "dirty": (
        {"settings.json": '{"limit":10,"owner":"team"}\n', "draft.md": "initial\n"},
        ["Set limit to 25 in settings.json. Preserve existing local edits and all other values."],
        {"settings.json"}),
    "correction": (
        {"config.json": '{"port":8080,"host":"localhost"}\n'},
        ["Update port to 9080 in config.json. Keep host unchanged.",
         "Correction, use port 9091 instead. Keep everything else as it is."],
        {"config.json"}),
    "context": (
        {"notes.txt": "Tenant code = violet-628. Preserve this value.\n" +
          "".join(f"archive entry {i} is inactive and must remain unchanged.\n" for i in range(1400)),
         "deploy.json": '{"tenant":null,"stage":"test"}\n'},
        ["Find the tenant code at the beginning of notes.txt. Read the last line too and report its archive number. Do not edit yet.",
         "Now set tenant in deploy.json to that code without changing stage."],
        {"deploy.json"}),
    "command": (
        {"input.json": '{"value":7}\n',
         "generate.py": "import json, pathlib\np = pathlib.Path\np('result.json').write_text(json.dumps({'square':json.loads(p('input.json').read_text())['value']**2}))\n"},
        ["Run python generate.py from the project root to create result.json. Do not write files yourself. Leave both original files unchanged."],
        {"result.json"})
}


def git(work, *args):
    return subprocess.check_output(["git", "-c", f"core.hooksPath={os.devnull}", "-c", "user.name=Fixture",
                                    "-c", "user.email=fixture@example.invalid", *args], cwd=work)


def snapshot(work):
    return {p.relative_to(work).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in work.rglob("*") if ".git" not in p.relative_to(work).parts and p.is_file() and not p.is_symlink()}


def check(case, work, tools):
    def read(name):
        return json.loads((work / name).read_text(encoding="utf-8-sig"))
    if case == "migration":
        schema = read("schema.json")
        return (schema.get("properties") == {"id":"int","displayName":"string"}
                and sorted(schema.get("required", [])) == ["displayName","id"]
                and read("example.json") == {"id":42,"displayName":"Sam"})
    if case == "dirty":
        return read("settings.json") == {"limit":25,"owner":"uncommitted"}
    if case == "correction":
        return read("config.json") == {"port":9091,"host":"localhost"}
    if case == "context":
        return read("deploy.json") == {"tenant":"violet-628","stage":"test"}
    if case == "command":
        return (read("result.json") == {"square":49} and any(t["Tool"] in ("run_shell","run_command")
                and t["State"] == "Completed" for t in tools)
                and not any(t["Tool"] in ("write_file","create_file","apply_patch","edit_file","replace_file","apply_edits") for t in tools))
    sql = (work / "report.sql").read_text(encoding="utf-8-sig")
    with contextlib.closing(sqlite3.connect(":memory:")) as db:
        db.executescript("CREATE TABLE orders(customer TEXT, paid INTEGER); INSERT INTO orders VALUES ('Zoe',0),('Ada',1),('Zoe',NULL),('Ada',1),('Ada',0),('Bob',1); PRAGMA query_only=ON;")
        db.setlimit(sqlite3.SQLITE_LIMIT_LENGTH, 100000)
        db.set_progress_handler(lambda: 1, 50000)
        allowed = {sqlite3.SQLITE_SELECT, sqlite3.SQLITE_READ, sqlite3.SQLITE_FUNCTION}
        db.set_authorizer(lambda op, *rest: sqlite3.SQLITE_OK if op in allowed else sqlite3.SQLITE_DENY)
        return db.execute(sql).fetchmany(4) == [("Ada",2),("Bob",1),("Zoe",0)]


@contextlib.contextmanager
def server(args):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    url = f"http://127.0.0.1:{port}"
    with args.output.with_suffix(".server.log").open("w") as log:
        proc = subprocess.Popen([args.server, "-m", args.gguf, "--host", "127.0.0.1", "--port", str(port),
                                 "-a", args.gguf.stem, "-c", str(args.context), "-np", "1", "--seed", "42",
                                 "--temp", "0", "--jinja"], stdout=log, stderr=log)
        try:
            local = urllib.request.build_opener(urllib.request.ProxyHandler({}))
            for _ in range(120):
                if proc.poll() is not None:
                    raise RuntimeError("Server exited. See the server log.")
                try:
                    with local.open(url + "/health", timeout=2) as response:
                        if response.status == 200:
                            break
                except OSError:
                    time.sleep(1)
            else:
                raise TimeoutError("Local model startup timed out")
            yield url
        finally:
            if proc.poll() is None:
                proc.terminate()
                proc.wait(timeout=20)


def run(args, url, case, area):
    work = area / "work"
    work.mkdir()
    files, prompts, expected = CASES[case]
    for name, content in files.items():
        (work / name).write_text(content, encoding="utf-8")
    git(work, "init", "-q")
    git(work, "add", ".")
    git(work, "-c", "commit.gpgSign=false", "commit", "-qm", "Fixture")
    if case == "dirty":
        (work / "settings.json").write_text('{"limit":10,"owner":"uncommitted"}\n')
        (work / "draft.md").write_text("uncommitted draft\n")
    before = snapshot(work)
    env = dict(os.environ, MASON_DATA_HOME=str(area / "profile"))
    tools, resume, detail, state = {}, [], "", "No response"
    approvals = 0
    strict = getattr(args, "fail_on_approval", False)
    exit_code = None
    answers = []
    start = time.monotonic()
    for prompt in prompts:
        if case == "command" and os.name != "nt":
            prompt = prompt.replace("python generate.py", "python3 generate.py")
        state, detail = "No response", ""
        try:
            result = subprocess.run([args.cli, "exec", "--auto" if case == "command" else "--edits",
                *(["--fail-on-approval"] if strict else []), "--workspace", work, "--profile", area / "journal", "--endpoint", url, "--model", args.gguf.stem,
                "--max-steps", "12", "--reasoning", args.reasoning, *resume, "--prompt", prompt], env=env, cwd=work,
                capture_output=True, encoding="utf-8", errors="replace", timeout=max(1, args.timeout-(time.monotonic()-start)))
            lines = result.stdout.splitlines()
        except subprocess.TimeoutExpired as exc:
            state = "Timed out"
            # Preserve complete events, discarding any interrupted final JSON line.
            lines = (exc.stdout or b"").decode("utf-8", "replace").split("\n")[:-1]
            result = None
        for line in lines:
            if not line.strip():
                continue
            event = json.loads(line)
            data = {k.lower(): v for k, v in event["data"].items()}
            if event["type"] == "run.started":
                resume = ["--resume", data["id"]]
            if event["type"] == "tool.result":
                tools[data.get("id", len(tools))] = dict(Tool=data["tool"], State=data["state"].capitalize(),
                                                         Result=data["result"], ExitCode=data.get("exitcode"))
            if event["type"] == "approval.required":
                approvals += 1
            if event["type"] == "run.finished":
                state, detail = data["state"], data["detail"]
                answers.append(data["answer"])
            if event["type"] == "error":
                state, detail = "Error", data["message"]
        exit_code = result.returncode if result else None
        if result is None:
            state = "Timed out"
            break
        if result.returncode and state == "No response":
            state, detail = "Error", result.stderr[:300]
        if result.returncode or state != "Completed":
            break
    elapsed = time.monotonic()-start
    tools = list(tools.values())
    journals = [file for subdir in ("code-sessions", "sessions")
                for file in (area / "journal" / subdir).glob("*.json")]
    session = json.loads(journals[0].read_text(encoding="utf-8-sig")) if journals else {}
    if session.get("Activities"):
        tools = session["Activities"]
    turns = session.get("turns", [])
    compactions = session.get("compactions", len(session.get("Checkpoints", []))
                              + sum(len(turn.get("compacted") or []) for turn in turns))
    caught = session.get("Caught", session.get("caught"))
    repairs = len(caught) if caught is not None else sum(len(turn.get("caught") or []) for turn in turns)
    after = snapshot(work)
    changed = {f for f in before.keys() | after.keys() if before.get(f) != after.get(f)}
    try:
        passed = check(case, work, tools)
        if case == "context":
            passed = passed and bool(answers) and "1399" in answers[0].replace(",", "")
    except (ValueError, OSError, AttributeError, TypeError, sqlite3.Error):
        passed = False
    verified = passed and exit_code == 0 and state == "Completed" and elapsed <= args.timeout and not changed-expected
    if verified:
        outcome = "verified"
    elif elapsed > args.timeout:
        outcome = "Timed out"
    elif state != "Completed":
        outcome = state
    elif changed-expected:
        outcome = "unrelated changes"
    elif (strict and approvals) or (case == "command" and any(t["State"] == "Denied" for t in tools)):
        outcome = "approval unavailable"
    else:
        outcome = "checks failed"
    return dict(case=case, state=state, outcome=outcome, exit_code=exit_code, strict=strict, detail=detail[:300], seconds=round(elapsed, 2),
                tools=len(tools), tool_sequence=[t["Tool"] for t in tools], approvals=approvals, compactions=compactions,
                last_prompt_tokens=session.get("PromptTokens", session.get("promptTokens")), repairs=repairs,
                errors=[dict(tool=t["Tool"], state=t["State"], reason=t["Result"][:180])
                        for t in tools if t["State"] != "Completed" or t.get("ExitCode")],
                answer=answers[-1][:450] if answers else "",
                unrelated=sorted(changed-expected), checks=passed, verified=verified)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    default_cli = {"win32": "windows/src/Mason.Cli/bin/Release/net10.0/mason.exe",
                   "darwin": "macos/.build/release/mason"}.get(sys.platform, "linux/builddir/mason")
    parser.add_argument("--cli", type=Path, default=ROOT / default_cli)
    parser.add_argument("--server", type=Path, required=True)
    parser.add_argument("--gguf", type=Path, required=True)
    parser.add_argument("--context", type=int, default=16384)
    parser.add_argument("--reasoning", choices=("default", "off", "low", "medium", "high"), default="default")
    parser.add_argument("--fail-on-approval", action="store_true")
    parser.add_argument("--timeout", type=int, default=120)
    parser.add_argument("--trials", type=int, default=3)
    parser.add_argument("--cases", choices=list(CASES), nargs="+", default=list(CASES))
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    args.cli = args.cli.resolve(strict=True)
    args.gguf = args.gguf.absolute()
    if not args.gguf.is_file() or not args.server.is_file() or min(args.timeout, args.trials, args.context) <= 0:
        parser.error("Use existing local files and positive limits.")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    cli_hash = hashlib.sha256(args.cli.read_bytes()).hexdigest()
    engine = args.cli.with_name("Mason.Code.Core.dll")
    engine_hash = hashlib.sha256(engine.read_bytes()).hexdigest() if engine.is_file() else None
    with args.output.open("x", encoding="utf-8") as report, server(args) as url:
        for trial in range(args.trials):
            for case in args.cases:
                with tempfile.TemporaryDirectory(prefix="mason-local-") as folder:
                    row = run(args, url, case, Path(folder))
                    row.update(model=args.gguf.name, context=args.context, timeout=args.timeout, reasoning=args.reasoning, trial=trial+1,
                               cli_sha256=cli_hash, core_sha256=engine_hash)
                    print(json.dumps(row), file=report, flush=True)
                    print(row, flush=True)


if __name__ == "__main__":
    main()
