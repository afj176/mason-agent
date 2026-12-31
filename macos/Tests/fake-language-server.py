#!/usr/bin/env python3
"""A stand-in for a language server, for checks that must run without clangd, csharp-ls or the like.

It speaks the Language Server Protocol over standard input and output. A definition request is answered with the
first line of the same file; a references request with two places in the project and one outside it; a
document-symbols request is preceded by the diagnostics for that file, as real servers publish them: one error
while the file's text mentions `count`, and none once it does not.

Like real servers it asks the client a question of its own after the greeting and reads on only once it is answered.
With `--pull` it publishes nothing and answers a request for a file's diagnostics instead.
With `--early` it does what sourcekit-lsp does while a package loads, which takes it 4 seconds. A client that lets it sign
up to be asked is told "no errors" until then, and is asked to ask again after. Any other client gets an empty list
published right away. It says when its work begins and ends to a client that understands progress.
With `--busy` it says it is working and never finishes, and publishes as usual, as clangd does while it reads a large
project.
"""
import json
import sys
import threading


def read():
    length = 0
    while True:
        line = sys.stdin.buffer.readline()
        if not line:
            return None
        if line in (b"\r\n", b"\n"):
            break
        if line.lower().startswith(b"content-length:"):
            length = int(line.split(b":")[1])
    return json.loads(sys.stdin.buffer.read(length))


writing = threading.Lock()


def write(message):
    body = json.dumps(dict(message, jsonrpc="2.0")).encode()
    with writing:
        sys.stdout.buffer.write(b"Content-Length: %d\r\n\r\n" % len(body) + body)
        sys.stdout.buffer.flush()


def later(seconds, act):
    timer = threading.Timer(seconds, act)
    timer.daemon = True
    timer.start()


def progress(kind):
    if told:
        write({"method": "$/progress", "params": {"token": "reading", "value": {"kind": kind, "title": "Reading the project"}}})


def done():
    global loaded
    loaded = True
    progress("end")
    if allows:
        later(0.5, lambda: write({"id": 903, "method": "workspace/diagnostic/refresh"}))


early, busy = "--early" in sys.argv, "--busy" in sys.argv
pull = "--pull" in sys.argv
loaded = not early
# True when the client understands progress, and when it lets a server sign up later to be asked.
told = allows = False
texts = {}
waiting = []


def found(uri):
    if not loaded or "count" not in texts.get(uri, ""):
        return []
    return [{"range": {"start": {"line": 2, "character": 11}, "end": {"line": 2, "character": 16}}, "severity": 1, "message": "use of undeclared identifier 'count'"},
            {"range": {"start": {"line": 0, "character": 0}, "end": {"line": 0, "character": 3}}, "severity": 2, "message": "unused function"}]


while True:
    message = waiting.pop(0) if waiting else read()
    if message is None or message.get("method") == "exit":
        break
    method, params = message.get("method"), message.get("params") or {}
    if method == "initialize":
        told = bool((params.get("capabilities", {}).get("window") or {}).get("workDoneProgress"))
        allows = bool((params.get("capabilities", {}).get("textDocument", {}).get("diagnostic") or {}).get("dynamicRegistration"))
        capabilities = {"definitionProvider": True, "referencesProvider": True}
        if pull:
            capabilities["diagnosticProvider"] = {"interFileDependencies": False, "workspaceDiagnostics": False}
        write({"id": message["id"], "result": {"capabilities": capabilities}})
    elif method == "initialized":
        write({"id": 900, "method": "workspace/configuration", "params": {"items": [{"section": "fake"}]}})
        while True:
            answer = read()
            if answer is None:
                sys.exit(1)
            if answer.get("id") == 900 and "method" not in answer:
                if answer.get("result") != [None]:
                    sys.exit(2)
                break
            waiting.append(answer)
    elif method == "textDocument/didOpen":
        uri = params["textDocument"]["uri"]
        texts[uri] = params["textDocument"]["text"]
        if early or busy:
            if told:
                write({"id": 901, "method": "window/workDoneProgress/create", "params": {"token": "reading"}})
            progress("begin")
        if early:
            if allows:
                write({"id": 902, "method": "client/registerCapability", "params": {"registrations": [{"id": "ask", "method": "textDocument/diagnostic", "registerOptions": {"interFileDependencies": True, "workspaceDiagnostics": False}}]}})
            else:
                later(0.1, lambda: write({"method": "textDocument/publishDiagnostics", "params": {"uri": uri, "diagnostics": []}}))
            later(4, done)
    elif method == "textDocument/didChange":
        texts[params["textDocument"]["uri"]] = params["contentChanges"][0]["text"]
    elif method == "textDocument/diagnostic":
        write({"id": message["id"], "result": {"kind": "full", "items": found(params["textDocument"]["uri"])}})
    elif method == "textDocument/definition":
        write({"id": message["id"], "result": [{"uri": params["textDocument"]["uri"], "range": {"start": {"line": 0, "character": 4}, "end": {"line": 0, "character": 9}}}]})
    elif method == "textDocument/references":
        uri = params["textDocument"]["uri"]
        write({"id": message["id"], "result": [
            {"uri": uri, "range": {"start": {"line": 0, "character": 4}, "end": {"line": 0, "character": 9}}},
            {"uri": uri, "range": {"start": {"line": params["position"]["line"], "character": params["position"]["character"]}, "end": {"line": 0, "character": 0}}},
            {"uri": "file:///usr/include/stdio.h", "range": {"start": {"line": 10, "character": 0}, "end": {"line": 10, "character": 5}}}]})
    elif method == "textDocument/documentSymbol":
        uri = params["textDocument"]["uri"]
        if not pull and not early:
            write({"method": "textDocument/publishDiagnostics", "params": {"uri": uri, "diagnostics": found(uri)}})
        write({"id": message["id"], "result": []})
    elif method and "id" in message:
        write({"id": message["id"], "result": None})
