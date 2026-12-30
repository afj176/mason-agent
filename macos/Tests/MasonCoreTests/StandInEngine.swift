import Foundation
@testable import MasonCore

/// A llama-server that loads nothing: it says it has the option for saved prompts, writes down how it was started, lists
/// its model, is ready at once and answers "ok". Every try goes to `seen`.tries. A model whose path has "refuses-start",
/// "refuses-guess" (with any way of guessing) or "-layers" (with the prediction layers) in it doesn't start.
enum StandInEngine {
    static func write(to server: URL, seen: URL, help: String = "-cram, --cache-ram N   set the maximum cache size in MiB") throws {
        #if os(macOS)
        let python = "/usr/bin/python3"
        #else
        let python = "/usr/bin/env python3"
        #endif
        try FileManager.default.createDirectory(at: server.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data("""
        #!\(python)
        import sys, json, socket
        from http.server import BaseHTTPRequestHandler, HTTPServer
        args = sys.argv[1:]
        if "--help" in args: print("\(help)"); sys.exit(0)
        open("\(seen.path)", "w").write("\\n".join(args))
        open("\(seen.path).tries", "a").write(" ".join(args) + "\\n")
        path, kinds = args[args.index("-m") + 1], args[args.index("--spec-type") + 1] if "--spec-type" in args else ""
        if "refuses-start" in path or "refuses-guess" in path and kinds or "-layers" in path and "draft-mtp" in kinds:
            print("ggml_metal: error: failed to allocate buffer" if "memory" in path else "E srv load_model: failed to create MTP context", flush=True); sys.exit(1)
        port, alias = int(args[args.index("--port") + 1]), args[args.index("--alias") + 1]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *a): pass
            def send(self, value):
                body = json.dumps(value).encode()
                self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
                # Whoever closes first keeps the port busy for a while, and Mason has only twenty: that is left to the client.
                self.connection.settimeout(2)
                try: self.connection.recv(1)
                except OSError: pass
            def do_GET(self): self.send({"data": [{"id": alias}]} if self.path == "/v1/models" else {"status": "ok"})
            def do_POST(self):
                self.rfile.read(int(self.headers.get("Content-Length", 0)))
                self.send({"choices": [{"message": {"role": "assistant", "content": "ok"}, "finish_reason": "stop"}]})
        # HTTPServer looks up the name of its address, which takes half a minute on some Macs.
        socket.getfqdn = lambda *name: "localhost"
        HTTPServer(("127.0.0.1", port), Handler).serve_forever()
        """.utf8).write(to: server)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: server.path)
    }

    /// A model for it: a real header, with `more` in it, and nothing behind it.
    static func model(in folder: URL, _ more: [(String, GgufHeader.Value)] = []) throws -> LocalModel? {
        let weights = folder.appendingPathComponent("Nova-7B-Q4_K_M.gguf")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        var entries: [(String, GgufHeader.Value)] = [("general.architecture", .text("llama")), ("tokenizer.chat_template", .text("{{ messages }}"))]
        entries += more
        let header = GgufHeader(entries: entries).file()
        try (header + Data(count: 1_100_000)).write(to: weights)
        return ModelLibrary.scan([(name: "Test", url: folder)]).first
    }
}
