#!/usr/bin/env python3
"""A stand-in model server that repeats one call, for the loop-guard check (docs/design/harness-like-codex-claude.md §5).

It speaks the OpenAI-compatible chat completions protocol (streamed or not). For any request it asks for
read_file {"path": "notes.txt"} again, until the conversation has made that call STUB_REPEATS times (default 8),
then answers "Stopped repeating.". With STUB_LOG set, each tool result it is sent is appended to that file, one JSON
line per request, so a check can see which result carried the note. Usage: loop-stub-model.py PORT
"""
import json
import os
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer


def text_of(content):
    if isinstance(content, list):
        return " ".join(part.get("text", "") for part in content if isinstance(part, dict))
    return content or ""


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
        self.reply_json({"object": "list", "data": [{"id": "loop-stub", "object": "model"}]})

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))) or b"{}")
        messages = request.get("messages", [])
        last_user = max((i for i, m in enumerate(messages) if m.get("role") == "user"), default=-1)
        made = sum(len(m.get("tool_calls") or []) for m in messages[last_user + 1:] if m.get("role") == "assistant")
        if os.environ.get("STUB_LOG") and made:
            with open(os.environ["STUB_LOG"], "a") as log:
                log.write(json.dumps({"call": made, "result": text_of(messages[-1].get("content"))}) + "\n")
        if made < int(os.environ.get("STUB_REPEATS", "8")) and request.get("tools"):
            call = {"id": "call_%d" % (made + 1), "type": "function",
                    "function": {"name": "read_file", "arguments": json.dumps({"path": "notes.txt"})}}
            message, delta, finish = {"role": "assistant", "content": None, "tool_calls": [call]}, {"tool_calls": [dict(call, index=0)]}, "tool_calls"
        else:
            text = "Stopped repeating."
            message, delta, finish = {"role": "assistant", "content": text}, {"content": text}, "stop"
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
