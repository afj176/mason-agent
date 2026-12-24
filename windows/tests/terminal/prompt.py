"""mason at its prompt, as a program that reads its requests from a pipe: a stand-in answers for the model."""
import argparse
import json
import os
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


class Model(BaseHTTPRequestHandler):
    """Answers every request with the next of `replies`: a text, or a list of (tool, arguments)."""
    replies = []

    def log_message(self, *_):
        pass

    def answer(self, body, code=200):
        data = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        known = {"/health": {"status": "ok"},
                 "/v1/models": {"data": [{"id": "stand-in", "meta": {"n_ctx_train": 32768, "n_ctx": 32768}}]},
                 "/props": {"build_info": "b1", "chat_template": "{{ messages }}", "total_slots": 1,
                            "default_generation_settings": {"n_ctx": 32768}}}
        self.answer(known.get(self.path, {}), 200 if self.path in known else 404)

    def do_POST(self):
        text = self.rfile.read(int(self.headers.get("Content-Length", 0))).decode()
        body = json.loads(text or "{}")
        if self.path == "/apply-template":
            return self.answer({"prompt": text})
        if self.path == "/tokenize":
            return self.answer({"tokens": [0] * (len(body.get("content", "")) // 4 + 1)})
        if self.path != "/v1/chat/completions":
            return self.answer({}, 404)
        reply = Model.replies.pop(0) if body.get("tools") and Model.replies else "Done."
        calls = [] if isinstance(reply, str) else [
            {"index": i, "id": f"call-{i}", "type": "function", "function": {"name": name, "arguments": json.dumps(given)}}
            for i, (name, given) in enumerate(reply)]
        words = reply if isinstance(reply, str) else ""
        if not body.get("stream"):
            return self.answer({"choices": [{"index": 0, "finish_reason": "stop", "message": {"role": "assistant", "content": words}}]})
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        for delta, end in (({"content": words} if words else {"tool_calls": calls}, None), ({}, "tool_calls" if calls else "stop")):
            event = {"model": "stand-in", "choices": [{"index": 0, "delta": delta, "finish_reason": end}]}
            self.wfile.write(b"data: " + json.dumps(event).encode() + b"\n\n")
        self.wfile.write(b"data: [DONE]\n\n")


def main(cli, area):
    area.mkdir(parents=True, exist_ok=False)
    server = ThreadingHTTPServer(("127.0.0.1", 0), Model)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    failed = []

    def place(name):
        home, project = area / name / "home", area / name / "project"
        home.mkdir(parents=True)
        project.mkdir()
        # A check doesn't look for updates.
        (home / "update-check.json").write_text(json.dumps({"Enabled": False}))
        return home, project

    def start(home, project, *arguments):
        env = {**os.environ, "MASON_DATA_HOME": str(home), "NO_COLOR": "1"}
        command = [str(cli), *arguments, "--endpoint", f"http://127.0.0.1:{server.server_port}", "--model", "stand-in"]
        return subprocess.Popen(command, cwd=project, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)

    def mason(home, project, lines, replies=(), access="--auto"):
        """What mason prints for these lines at its prompt."""
        Model.replies = list(replies)
        said, _ = start(home, project, "--workspace", str(project), "--trust", access).communicate("\n".join([*lines, "/exit", ""]).encode(), timeout=120)
        return said.decode("utf-8", "replace")

    def check(passed, name, said):
        print(("PASS " if passed else "FAIL ") + name)
        if not passed:
            failed.append(name)
            print(said)

    try:
        home, project = place("answers")
        said = mason(home, project, ["one", "two", "three"], [f"This is answer number {n}." for n in (1, 2, 3)])
        check([said.count(f"This is answer number {n}.") for n in (1, 2, 3)] == [1, 1, 1], "every answer is printed once", said)

        # What can't be sent or done says why, and an open question stays open until its answer is sent.
        home, project = place("words")
        said = mason(home, project, ["/compact", "/compact", "/skill nope", "Paint it", "a" * 17000, "2", "/compact"],
                     [[("ask_user", {"question": "Red or blue?", "options": ["Red", "Blue"]})], "Blue it is."])
        said = " ".join(said.split())
        for words, name in (("There is no skill named nope. The skills are: none.", "/skill without skills says that there are none"),
                            ("✓ Asking you", "a question is no failed step"), ("✗ Not sent A message has at most 16,000 characters, and this one has 17,000. Put the long part in a file and name the file instead.", "a message that is too long says how long it is"),
                            ("› Blue Blue it is.", "the question can still be answered with its number"), ("── Context compacted", "/compact says what it did")):
            check(words in said, name, said)
        check(said.count("There is no coding history to compact yet.") == 2 and "0 files changed" not in said, "/compact without a conversation says so each time", said)

        # Two chats at once: both are open before either is written in.
        home, project = place("chats")
        chats = []
        for _ in range(2):
            chats.append(start(home, project, "chat"))
            for line in chats[-1].stdout:
                if b"Mason Chat" in line:
                    break
        said = [chat.communicate(f"To the {name}\n/exit\n".encode(), timeout=120)[0].decode("utf-8", "replace") for name, chat in zip(("first", "second"), chats)]
        saved = json.loads((home / "chat-library.json").read_text(encoding="utf-8"))["Conversations"]
        asked = sorted([turn["Text"] for turn in chat["Turns"] if turn["Role"] == "user"] for chat in saved)
        check(asked == [["To the first"], ["To the second"]], "two mason chats at once each keep their own messages", f"{asked}\n" + "\n".join(said))

        # What one mason saved is listed by another, and opened there once the first has ended.
        home, project = place("sessions")
        first = start(home, project, "--workspace", str(project), "--trust", "--auto")
        Model.replies = ["This is the first answer."]
        first.stdin.write(b"To the first\n")
        first.stdin.flush()
        for line in first.stdout:
            if b"This is the first answer." in line:
                break
        said = " ".join(mason(home, project, ["/resume", "/resume 2", "/sessions delete 2"]).split())
        check("← current 2 To the first" in said and "open in another mason Continue one with" in said and said.count("That session is open in another mason. Close it there, or start a new one with mason.") == 2,
              "/resume lists a session of another mason and leaves it alone", said)
        first.communicate(b"/exit\n", timeout=120)
        said = " ".join(mason(home, project, ["Something else", "/resume 2", "/status"]).split())
        check("Resumed To the first" in said and "This is the first answer." in said and "Session To the first" in said, "/resume goes on with it once that mason has ended", said)

        # A server that is added is saved with its model, so /model has it.
        home, project = place("connection")
        server_url = f"http://127.0.0.1:{server.server_port}/"
        said = mason(home, project, [f"/models connections add {server_url}", "/model", f"/models connections add {server_url}", f"/models connections add {server_url} other-model", "/models connections add http://127.0.0.1:9/"])
        saved = [(c["Name"], c["Endpoint"], c["Model"]) for c in json.loads((home / "ai-connections.json").read_text(encoding="utf-8"))]
        check(saved == [(name, server_url, name) for name in ("stand-in", "other-model")] and f" 1  ● stand-in  {server_url}" in said and "Already saved: stand-in" in said and "Nothing answered at http://127.0.0.1:9/. Nothing was saved." in said,
              "a server is added with its model, and /model lists it", f"{saved}\n{said}")

        # A schedule finds its model among the saved connections, so it takes no other.
        home, project = place("schedule")
        add = "/schedule add Morning daily 09:00 -- Look at the project"
        said = mason(home, project, [add, "/schedule", f"/models connections add {server_url}", add, "/schedule"])
        refused, _, taken = said.partition("Saved stand-in")
        check("A schedule can't use stand-in at " + server_url in refused and "No schedules." in refused and "Scheduled Morning: " in taken and "not run yet" in taken, "a schedule is added only with a saved connection", said)

        # A program the model started runs on when mason is left. It ends by itself after two minutes when a check fails.
        home, project = place("terminal")
        (project / "stay.py").write_text("import time\nfor _ in range(240):\n    print('here', flush=True)\n    time.sleep(0.5)\n")
        opened = [[("enable_tools", {"group": "jobs"})], [("start_terminal", {"executable": sys.executable, "arguments": ["stay.py"], "directory": "."})]]
        said = mason(home, project, ["Start it"], [*opened, "It runs."], "--full-access")
        left = said.split("It runs.")[-1]
        check("Still running: " in left and "stay.py" in left and "Start mason here again and type /bg to stop it." in left, "leaving mason names a program that runs on", said)
        said = mason(home, project, ["/bg", "/bg open 1", "/bg stop 1"])
        check("Open terminal · Running · /bg stop 1 stops it" in said and "1 is an open terminal. /bg stop 1 stops it." in said and "stay.py: asked it to stop." in said, "/bg lists it and stops it", said)
        state = next(home.rglob("background-tasks/*/status.json"), None)
        for _ in range(60):
            if state is None or json.loads(state.read_text(encoding="utf-8"))["State"] not in ("Starting", "Running"):
                break
            time.sleep(0.5)
        said = mason(home, project, ["/bg"])
        check(state is not None and "No background runs in this project." in said and "Still running" not in said, "then it has ended, and nothing is named", said)
    finally:
        server.shutdown()
    if failed:
        raise SystemExit(1)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("cli", type=Path)
    parser.add_argument("area", type=Path)
    options = parser.parse_args()
    main(options.cli.resolve(), options.area.resolve())
