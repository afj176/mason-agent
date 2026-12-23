"""Run against a built interactive mason CLI on an isolated test host, without model weights."""
import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


class Server(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def reply(self, body, kind="application/json"):
        self.send_response(200)
        self.send_header("Content-Type", kind)
        self.end_headers()
        self.wfile.write(body.encode())

    def do_GET(self):
        if self.path == "/v1/models":
            self.reply(json.dumps({"data": [{"id": m} for m in self.server.models]}))
        elif self.path == "/props":
            self.reply('{"build_info":"fixture","chat_template":"test","default_generation_settings":{"n_ctx":32768}}')
        elif self.path == "/health":
            self.reply('{"status":"ok"}')
        else:
            self.send_error(404)

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path == "/apply-template":
            return self.reply('{"prompt":"test"}')
        if self.path == "/tokenize":
            return self.reply('{"tokens":[1,2,3]}')
        if self.path != "/v1/chat/completions":
            self.send_error(404)
            return
        self.server.requests.append(request["model"])
        self.server.prompts.append(json.dumps(request["messages"]))
        if self.server.after_first is not None:
            self.server.models = self.server.after_first
            self.server.after_first = None
        answer = {"role": "assistant", "content": "Done."}
        if request.get("stream"):
            chunk = json.dumps({"model": request["model"], "choices": [{"index": 0, "delta": answer, "finish_reason": "stop"}]})
            self.reply(f"data: {chunk}\n\ndata: [DONE]\n\n", "text/event-stream")
        else:
            self.reply(json.dumps({"model": request["model"], "choices": [{"message": answer, "finish_reason": "stop"}]}))


def exercise(binary, server, mode, models, expected, *, after_first=None, resume=False, pinned=False, pick=None):
    with tempfile.TemporaryDirectory() as tmp:
        home = Path(tmp) / "profile"
        project = Path(tmp) / "project"
        home.mkdir()
        project.mkdir()
        url = f"http://127.0.0.1:{server.server_port}/"
        server.models = models
        server.after_first = after_first
        server.requests = []
        connections = [dict(Id=str(uuid.uuid4()), Name=m, Model=m, Endpoint=url, ManagedCapability=role)
                       for m, role in (("inkling", 1), ("qwen", 1), ("other", 1), ("embed", 2))]
        (home / "ai-connections.json").write_text(json.dumps(connections))
        (home / "preferences.json").write_text(json.dumps({"lastEndpoint": {"url": url, "model": "inkling", "key": ""}}))
        args = ["chat"] if mode == "chat" else ["--workspace", str(project), "--plan"]
        if resume:
            chat = dict(Id=str(uuid.uuid4()), ProfileId=connections[0]["Id"], Title="Resume",
                        Turns=[dict(Role="user", Text="Earlier message")])
            (home / "chat-library.json").write_text(json.dumps(dict(Version=1, Conversations=[chat])))
            args.append("--resume")
        if pinned:
            args += ["--endpoint", url, "--model", "inkling"]
        prompts = f"/model {pick}\n" if pick else ""
        prompts += "Say done\n" + ("Say done again\n" if after_first is not None else "")
        result = subprocess.run([binary, *args], input=prompts + "/exit\n", cwd=project,
                                env=dict(os.environ, MASON_DATA_HOME=str(home)), timeout=40,
                                capture_output=True, encoding="utf-8", errors="replace")
        output = result.stdout + result.stderr
        ambiguous = not (pinned or pick) and "other" in (after_first or models) and "inkling" not in (after_first or models)
        if result.returncode or server.requests != expected or (ambiguous and "Several local models" not in output):
            raise AssertionError(f"{args}: expected {expected}, got {server.requests}\n{output[-2200:]}")
        if resume:
            saved = json.loads((home / "chat-library.json").read_text())
            assert saved["Conversations"][0]["ProfileId"] == next(c["Id"] for c in connections if c["Model"] == expected[-1])
        print("PASS", mode, "resume" if resume else "pinned" if pinned else "auto", models, after_first, server.requests)


def exercise_models(binary, server):
    """Paging and folders must work offline without loading a model or sending a prompt."""
    with tempfile.TemporaryDirectory() as tmp:
        if os.name == "nt":
            tmp = Path(tmp).resolve()  # GitHub's runner has a short name (RUNNER~1) here; mason prints the long one
        profile = Path(tmp) / "profile"
        models = profile / "Models"
        models.mkdir(parents=True)
        project = Path(tmp) / "project"
        project.mkdir()
        for i in range(8):
            with (models / f"Qwen2.5-Coder-Workspace-{i}-Q4_K_M.gguf").open("wb") as file:
                file.write(b"GGUF\x03" + bytes(19))
                file.truncate(2 * 1024 * 1024)
        server.models, server.requests, server.after_first = ["inkling"], [], None
        extra = Path(tmp) / "External models"
        destination = Path(tmp) / "New downloads"
        extra.mkdir()
        destination.mkdir()
        sentinel = extra / "keep.txt"
        sentinel.write_text("keep")
        commands = ["/models", "/models library --page 2", "/roles", "/models library --page 0",
                    f"/models folders add {extra}", "/models folders common off",
                    f"/models folders remove {extra}", f"/models folders downloads {destination}",
                    "/models folders common on", "/models folders", "/exit"]
        result = subprocess.run([binary, "--workspace", str(project), "--plan", "--endpoint",
                                 f"http://127.0.0.1:{server.server_port}/", "--model", "inkling"],
                                input="\n".join(commands) + "\n", cwd=project,
                                env=dict(os.environ, MASON_DATA_HOME=str(profile)), timeout=40,
                                capture_output=True, encoding="utf-8", errors="replace")
        output = result.stdout + result.stderr
        if (result.returncode or server.requests or "Page 2 of" not in output
                or "Page 1 of" not in output or "Use --page NUMBER" not in output):
            raise AssertionError(f"Unexpected paging result\n{output[-2800:]}")
        final = output.rsplit("Common folders on", 1)[-1]
        if ("Common folders off" not in output or "Common folders on" not in output
                or str(extra) not in output or str(extra) in final or str(destination) not in final
                or sentinel.read_text() != "keep"):
            raise AssertionError(f"Folder settings did not round trip\n{output[-2000:]}")
        if "Mason uses one model" not in output:
            raise AssertionError(f"/roles must point to /model\n{output[-2000:]}")
        print("PASS Library folder changes, common folders and download destination")
        print("PASS Models workspace, paged library and invalid page")


def exercise_trust(binary, server):
    """A pipe and mason exec have nobody to ask "Trust this folder?": they go on without what the project brings in,
    say so once on stderr, and take --trust (docs/design/review-fixes.md section 4)."""
    left_out = "This folder isn't trusted yet, so its workflows, hooks and imports were left out. Open it in mason once, or add --trust."
    with tempfile.TemporaryDirectory() as tmp:
        tmp = Path(tmp).resolve()
        home, project, mark = tmp / "profile", tmp / "project", tmp / "workflow-ran"
        home.mkdir()
        (project / "docs").mkdir(parents=True)
        (project / "AGENTS.md").write_text("PROJECT-RULE\n@docs/style.md\n")
        (project / "docs" / "style.md").write_text("IMPORTED-RULE\n")
        check = dict(executable=sys.executable, arguments=["-c", f"open({str(mark)!r}, 'w').close()"], beforeVerify=True)
        (project / "mason.workflows.json").write_text(json.dumps(dict(version=1, workflows=dict(check=check))))
        server.models, server.after_first = ["inkling"], None
        pinned = ["--endpoint", f"http://127.0.0.1:{server.server_port}/", "--model", "inkling"]

        def run(*args, typed=""):
            server.requests, server.prompts = [], []
            result = subprocess.run([binary, *args, *pinned], input=typed, cwd=project, env=dict(os.environ, MASON_DATA_HOME=str(home)),
                                    timeout=60, capture_output=True, encoding="utf-8", errors="replace")
            events = [json.loads(line) for line in result.stdout.splitlines() if line.startswith("{")]
            checks = next((e["data"] for e in events if e["type"] == "run.checks"), {})
            prompt = "\n".join(server.prompts)
            if result.returncode or "PROJECT-RULE" not in prompt or mark.exists() or left_out in result.stdout and not events:
                raise AssertionError(f"{args}: exit {result.returncode}, workflow ran: {mark.exists()}\n{result.stdout[-1500:]}\n{result.stderr[-1500:]}")
            return "IMPORTED-RULE" in prompt, result.stderr.count(left_out), checks.get("leftOut", "")

        script = ["exec", "--workspace", str(project), "--auto", "--prompt", "What is this project?", "--profile"]
        terminal = ["--workspace", str(project), "--auto"]
        typed = "What is this project?\nAnd who wrote it?\n/exit\n"
        for name, args, typed, expected in [("exec", [*script, str(tmp / "one")], "", (False, 1, left_out)), ("pipe", terminal, typed, (False, 1, "")),
                                            ("exec --trust", [*script, str(tmp / "two"), "--trust"], "", (True, 0, None)), ("pipe, trusted since", terminal, typed, (True, 0, ""))]:
            got = run(*args, typed=typed)
            if got != expected:
                raise AssertionError(f"{name}: expected {expected}, got {got}")
        listed = json.loads((home / "trusted-folders.json").read_text())["folders"]
        assert [Path(f) for f in listed] == [project], listed
        print("PASS A folder nobody trusted yet: exec, a pipe and --trust")


def main(binary):
    # Discovery on macOS and Linux uses these well-known ports. Avoid involving any real server.
    if os.name != "nt":
        for port in [8080, 1234, 11434, *range(18310, 18320)]:
            with socket.socket() as probe:
                if probe.connect_ex(("127.0.0.1", port)) == 0:
                    raise RuntimeError(f"Use an isolated host. Port {port} already has a listener.")
    with ThreadingHTTPServer(("127.0.0.1", 0 if os.name == "nt" else 18319), Server) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        server.prompts = []
        try:
            exercise_trust(binary, server)
            exercise_models(binary, server)
            for mode in ("chat", "code"):
                exercise(binary, server, mode, ["inkling"], ["inkling", "qwen"], after_first=["qwen", "embed"])
                exercise(binary, server, mode, ["inkling"], ["inkling"], after_first=["qwen", "other"])
                exercise(binary, server, mode, ["qwen", "other"], [])
                exercise(binary, server, mode, ["qwen", "embed"], ["qwen"])
                exercise(binary, server, mode, ["inkling"], ["inkling"], after_first=["qwen"], pick=1)
                exercise(binary, server, mode, ["inkling", "qwen"], ["qwen"], pick=2)
                if os.name != "nt":
                    exercise(binary, server, mode, ["inkling", "other"], ["inkling"])
            exercise(binary, server, "code", ["qwen"], [], pinned=True)
            if os.name == "nt":
                exercise(binary, server, "chat", ["qwen"], ["qwen"], resume=True)
                exercise(binary, server, "chat", ["inkling", "other"], ["inkling"], resume=True)
        finally:
            server.shutdown()


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(strict=True))
