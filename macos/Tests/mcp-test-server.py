#!/usr/bin/env python3
"""A small MCP server for tests. It offers two tools (echo, fail) and one resource (note://hello).

    mcp-test-server.py stdio          newline-delimited JSON-RPC on stdin and stdout
    mcp-test-server.py http PORT      streamable HTTP on 127.0.0.1:PORT/mcp
    mcp-test-server.py odd [WORDS]    on stdin and stdout: its tools fail, talk in between, answer late, hang, end or
                                      tell about the process (docs/design/review-fixes.md §20)

Over HTTP it hands out a session id on initialize and refuses later requests without it, answers
tools/call as a server-sent event stream and everything else as plain JSON, so both reply forms are exercised.
"""
import json
import os
import socket
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

VERSION = "2025-06-18"
TOOLS = [
    {"name": "echo", "description": "Returns the text it is given.", "inputSchema": {"type": "object", "properties": {"text": {"type": "string"}}, "required": ["text"]}},
    {"name": "fail", "description": "Always reports an error.", "inputSchema": {"type": "object", "properties": {}}},
]
RESOURCES = [{"uri": "note://hello", "name": "hello", "mimeType": "text/plain"}]


def answer(message):
    """The JSON-RPC reply to one message, or None for a notification."""
    if "id" not in message:
        return None
    method, params = message.get("method"), message.get("params") or {}
    result = None
    if method == "initialize":
        result = {"protocolVersion": VERSION, "capabilities": {"tools": {}, "resources": {}}, "serverInfo": {"name": "mason-test", "version": "1"}}
    elif method == "tools/list":
        result = {"tools": TOOLS}
    elif method == "resources/list":
        result = {"resources": RESOURCES}
    elif method == "resources/read":
        if params.get("uri") == "note://hello":
            result = {"contents": [{"uri": "note://hello", "mimeType": "text/plain", "text": "hello from the test server"}]}
    elif method == "tools/call":
        if params.get("name") == "echo":
            result = {"content": [{"type": "text", "text": "echo: " + str((params.get("arguments") or {}).get("text", ""))}]}
        elif params.get("name") == "fail":
            result = {"content": [{"type": "text", "text": "it broke"}], "isError": True}
    if result is None:
        return {"jsonrpc": "2.0", "id": message["id"], "error": {"code": -32601, "message": "unknown method or name"}}
    return {"jsonrpc": "2.0", "id": message["id"], "result": result}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_DELETE(self):
        self.send_response(200 if self.headers.get("Mcp-Session-Id") == "test-session" else 400)
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_POST(self):
        message = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))) or b"{}")
        if message.get("method") != "initialize" and self.headers.get("Mcp-Session-Id") != "test-session":
            self.send_response(400)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        reply = answer(message)
        if reply is None:
            self.send_response(202)
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        if message.get("method") == "tools/call":
            body = ("event: message\r\ndata: " + json.dumps(reply) + "\r\n\r\n").encode()
            kind = "text/event-stream"
        else:
            body, kind = json.dumps(reply).encode(), "application/json"
        self.send_response(200)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        if message.get("method") == "initialize":
            self.send_header("Mcp-Session-Id", "test-session")
        self.end_headers()
        self.wfile.write(body)


def odd():
    """What it does is said in its environment: ODD_LOG (a file for the number of each process), ODD_VERSION (the version
    it answers with), ODD_ONLY (the only version it takes) and ODD_WAIT (milliseconds before the first answer)."""
    if os.environ.get("ODD_LOG"):
        with open(os.environ["ODD_LOG"], "a") as log:
            log.write(str(os.getpid()) + "\n")
    lock, heard, calls = threading.Lock(), [], 0

    def say(message):
        with lock:
            sys.stdout.write((message if isinstance(message, str) else json.dumps(message)) + "\n")
            sys.stdout.flush()

    def later(milliseconds, action):
        timer = threading.Timer(milliseconds / 1000, action)
        timer.daemon = True
        timer.start()

    for line in sys.stdin:
        message = json.loads(line)
        if "method" not in message:
            heard.append(message)
            continue
        if "id" not in message:
            continue
        number, method, params = message["id"], message["method"], message.get("params") or {}

        def reply(result, number=number):
            say({"jsonrpc": "2.0", "id": number, "result": result})

        def text(words, failed=False):
            return {"content": [{"type": "text", "text": words}], **({"isError": True} if failed else {})}

        if method == "ping":
            reply({})
        elif method == "initialize":
            only, wanted = os.environ.get("ODD_ONLY"), params["protocolVersion"]
            if only and wanted != only:
                say({"jsonrpc": "2.0", "id": number, "error": {"code": -32602, "message": "Unsupported protocol version", "data": {"supported": [only], "requested": wanted}}})
                continue
            time.sleep(int(os.environ.get("ODD_WAIT", "0")) / 1000)
            reply({"protocolVersion": only or os.environ.get("ODD_VERSION") or wanted, "capabilities": {"tools": {}}, "serverInfo": {"name": "odd", "version": "1"}})
        elif method == "tools/list":
            reply({"tools": [{"name": name, "description": "A tool of the odd server.", "inputSchema": {"type": "object"}} for name in ("about", "fail")]})
        else:
            calls += 1
            name, given = params["name"], params.get("arguments") or {}
            if name == "about":
                reply(text(json.dumps({"pid": os.getpid(), "args": sys.argv[2:], "value": os.environ.get(given.get("name", "")), "calls": calls, "heard": heard})))
            elif name == "fail":
                reply(text("There is no page named " + str(given.get("page")), True))
            elif name == "refuse":
                say({"jsonrpc": "2.0", "id": number, "error": {"code": -32602, "message": "page must be a number"}})
            elif name == "big":
                reply(text("x" * given["size"]))
            elif name == "noisy":
                say("This line is for people.")
                say({"jsonrpc": "2.0", "method": "notifications/message", "params": {"level": "info", "data": "y" * given["size"]}})
                say({"jsonrpc": "2.0", "id": number, "method": "ping"})
                say({"jsonrpc": "2.0", "id": "own-1", "method": "roots/list"})
                say({"jsonrpc": "2.0", "id": number - 1, "result": text("an answer to something else")})
                reply(text("heard"))
            elif name == "slow":
                later(given["ms"], lambda reply=reply: reply(text("late")))
            elif name == "hang":
                time.sleep(600)
            elif name == "die":
                os._exit(3)
            elif name == "last":
                reply(text("bye"))
                later(30, lambda: os._exit(0))
            elif name == "child":
                child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(600)"], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
                reply(text(str(child.pid)))


if __name__ == "__main__":
    if len(sys.argv) >= 2 and sys.argv[1] == "odd":
        odd()
        sys.exit()
    if len(sys.argv) >= 3 and sys.argv[1] == "http":
        # HTTPServer looks up the name of its address, which takes half a minute on some Macs.
        socket.getfqdn = lambda *name: "localhost"
        HTTPServer(("127.0.0.1", int(sys.argv[2])), Handler).serve_forever()
    for line in sys.stdin:
        if not line.strip():
            continue
        reply = answer(json.loads(line))
        if reply is not None:
            sys.stdout.write(json.dumps(reply) + "\n")
            sys.stdout.flush()
