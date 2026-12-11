#!/usr/bin/env python3
"""A stand-in model server for the Linux computer-use end-to-end check (docs/design/computer-use.md).

It speaks the OpenAI-compatible chat completions protocol (streamed or not) and plays one script per request:

    On the computer, use APP: BATCH [THEN BATCH ...]

where each BATCH is a JSON array of computer actions, such as [{"action": "screenshot"}], or a JSON object naming
another tool, such as {"tool": "app_find", "app": "Fixture"}. The first reply asks for the app with
request_app_access, then each batch is one call, in order, and the last reply is "Used APP.".
Any other request is answered "Done.". STUB_DELAY (seconds) makes each reply slow, so a check can look at the screen
while Mason is using the app. Usage: computer-stub-model.py PORT
"""
import json
import os
import re
import sys
import time
from http.server import BaseHTTPRequestHandler, HTTPServer


def text_of(content):
    if isinstance(content, list):
        return " ".join(part.get("text", "") for part in content if isinstance(part, dict))
    return content or ""


def decide(messages):
    """The next tool call (name, arguments) for the conversation, or the final answer as a string."""
    last_user = max((i for i, m in enumerate(messages) if m.get("role") == "user"), default=-1)
    request = text_of(messages[last_user].get("content")) if last_user >= 0 else ""
    match = re.search(r"On the computer, use ([^:]+): (.*)", request, re.S)
    if not match:
        return "Done."
    app, script = match.group(1).strip(), match.group(2).strip()
    batches = [json.loads(part) for part in script.split(" THEN ")]
    calls_so_far = sum(len(m.get("tool_calls") or []) for m in messages[last_user + 1:] if m.get("role") == "assistant")
    if calls_so_far == 0:
        return ("request_app_access", {"app": app, "reason": "To run the end-to-end check you asked for"})
    if calls_so_far - 1 < len(batches):
        batch = batches[calls_so_far - 1]
        if isinstance(batch, dict):
            arguments = dict(batch)
            return (arguments.pop("tool"), arguments)
        return ("computer", {"actions": batch})
    return "Used %s." % app


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def reply_json(self, body):
        data = json.dumps(body).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.reply_json({"object": "list", "data": [{"id": "computer-stub", "object": "model"}]})

    def do_POST(self):
        time.sleep(float(os.environ.get("STUB_DELAY", "0")))
        request = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))) or b"{}")
        offered = {tool.get("function", {}).get("name") for tool in request.get("tools") or []}
        if "computer" in offered or "request_app_access" in offered:
            decision = decide(request.get("messages", []))
        else:
            decision = "Done."
        if isinstance(decision, str):
            message, delta, finish = {"role": "assistant", "content": decision}, {"content": decision}, "stop"
        else:
            call = {"id": "call_%d" % abs(hash(json.dumps(decision[1]))), "type": "function",
                    "function": {"name": decision[0], "arguments": json.dumps(decision[1])}}
            message = {"role": "assistant", "content": None, "tool_calls": [call]}
            delta, finish = {"tool_calls": [dict(call, index=0)]}, "tool_calls"
        usage = {"prompt_tokens": 100, "completion_tokens": 5}
        if not request.get("stream"):
            self.reply_json({"choices": [{"index": 0, "message": message, "finish_reason": finish}], "usage": usage})
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Connection", "close")
        self.end_headers()
        for event in ({"choices": [{"index": 0, "delta": delta, "finish_reason": None}]},
                      {"choices": [{"index": 0, "delta": {}, "finish_reason": finish}], "usage": usage}):
            self.wfile.write(b"data: " + json.dumps(event).encode() + b"\n\n")
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()


if __name__ == "__main__":
    HTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
