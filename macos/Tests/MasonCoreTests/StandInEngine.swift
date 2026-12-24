import Foundation
@testable import MasonCore

/// A llama-server that loads nothing: it says it has the option for saved prompts, writes down how it was started, lists
/// its model, is ready at once and answers "ok".
enum StandInEngine {
    static func write(to server: URL, seen: URL) throws {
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
        if "--help" in args: print("-cram, --cache-ram N   set the maximum cache size in MiB"); sys.exit(0)
        open("\(seen.path)", "w").write("\\n".join(args))
        port, alias = int(args[args.index("--port") + 1]), args[args.index("--alias") + 1]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *a): pass
            def send(self, value):
                body = json.dumps(value).encode()
                self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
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
