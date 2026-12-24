import XCTest
@testable import MasonCore

/// Which running server Mason starts using by itself, and that one it was told to stop is not found again
/// (docs/design/review-fixes.md §25: cancelling a load ends "Warming up" at once).
final class ServerTakeoverTests: XCTestCase {
    private func server(_ port: Int, _ model: String) -> (name: String, endpoint: ModelEndpoint) {
        ("LM Studio", ModelEndpoint(url: "http://127.0.0.1:\(port)/", model: model))
    }

    func testTheServerUsedLastIsTakenOverFirst() {
        let takeover = ServerTakeover(), found = [server(1234, "a"), server(8080, "b")]
        XCTAssertEqual(takeover.candidate(in: found, last: nil)?.endpoint.model, "a")
        XCTAssertEqual(takeover.candidate(in: found, last: found[1].endpoint)?.endpoint.model, "b")
        XCTAssertEqual(takeover.candidate(in: found, last: server(99, "gone").endpoint)?.endpoint.model, "a")
        XCTAssertNil(takeover.candidate(in: [], last: found[0].endpoint))
    }

    func testAServerWhoseCheckWasCancelledIsLeftAlone() {
        var takeover = ServerTakeover()
        let found = [server(1234, "a"), server(1234, "another model of it"), server(8080, "b")]
        takeover.decline(found[0].endpoint)
        XCTAssertEqual(takeover.candidate(in: found, last: found[0].endpoint)?.endpoint.model, "b", "with every model it serves")
        XCTAssertNil(takeover.candidate(in: Array(found.prefix(2)), last: nil))
        // Picked by hand it is as good as any other.
        takeover.accept(found[1].endpoint)
        XCTAssertEqual(takeover.candidate(in: found, last: nil)?.endpoint.model, "a")
    }

    func testAServerIsReadyWhenItsHealthIsOk() async throws {
        let loading = try FakeModelServer { path, count, _ in path == "/health" ? (count < 3 ? 503 : 200, "{}") : (404, "{}") }
        defer { loading.stop() }
        let ready = await ServerTakeover.ready(ModelEndpoint(url: "http://127.0.0.1:\(loading.port)/", model: "m"), interval: 0.02)
        XCTAssertTrue(ready)
        XCTAssertEqual(loading.count("/health"), 3)
        // An older build, or another program, has no /health.
        let other = try FakeModelServer { _, _, _ in (404, "{}") }
        defer { other.stop() }
        let answers = await ServerTakeover.ready(ModelEndpoint(url: "http://127.0.0.1:\(other.port)/", model: "m"), interval: 0.02)
        XCTAssertTrue(answers)
    }

    func testTheCheckEndsWhenTheServerHasGoneAndWhenItIsCancelled() async throws {
        let gone = try FakeModelServer { _, _, _ in (503, "{}") }
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:\(gone.port)/", model: "m")
        // It loads for ever: only cancelling ends it.
        let check = Task { await ServerTakeover.ready(endpoint, interval: 0.02) }
        try await Task.sleep(nanoseconds: 200_000_000)
        let cancelled = Date()
        check.cancel()
        let answer = await check.value
        XCTAssertFalse(answer)
        XCTAssertLessThan(Date().timeIntervalSince(cancelled), 1)
        // It goes away while it is checked: a moment later the check is over, not after two minutes.
        gone.stop()
        let began = Date()
        let left = await ServerTakeover.ready(endpoint, silence: 0.5, interval: 0.02)
        XCTAssertFalse(left)
        XCTAssertLessThan(Date().timeIntervalSince(began), 5)
    }

    /// A model that is cancelled while it loads goes on answering for a moment; the scan that follows must not find it.
    func testALoadThatWasCancelledIsNotFoundRunning() async throws {
        try XCTSkipIf(LoginPath.shared.folders.allSatisfy { !FileManager.default.isExecutableFile(atPath: $0 + "/python3") }, "needs python3")
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-cancel-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        // A llama-server that lists its model at once and never finishes loading.
        let engine = folder.appendingPathComponent("llama-server")
        try Data("""
        #!/usr/bin/env python3
        import json, socket, sys
        from http.server import BaseHTTPRequestHandler, HTTPServer
        arguments = sys.argv[1:]
        port, alias = int(arguments[arguments.index("--port") + 1]), arguments[arguments.index("--alias") + 1]
        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *a): pass
            def do_GET(self):
                body = json.dumps({"data": [{"id": alias}]}).encode()
                self.send_response(200 if self.path == "/v1/models" else 503)
                self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
        # HTTPServer looks up the name of its address, which takes half a minute on some Macs.
        socket.getfqdn = lambda *name: "localhost"
        HTTPServer(("127.0.0.1", port), Handler).serve_forever()
        """.utf8).write(to: engine)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: engine.path)
        let weights = folder.appendingPathComponent("slow/Slow-7B-Q4_K_M.gguf")
        try FileManager.default.createDirectory(at: weights.deletingLastPathComponent(), withIntermediateDirectories: true)
        try (GgufHeader(entries: [("general.architecture", .text("llama")), ("tokenizer.chat_template", .text("{{ messages }}"))]).file() + Data(count: 1_100_000)).write(to: weights)
        let model = try XCTUnwrap(ModelLibrary.scan([(name: "Test", url: weights.deletingLastPathComponent())]).first)
        let load = Task { try await ModelServer.start(model, runtime: engine.path, context: 4096, progress: { _ in }) }
        func mine() async -> [ModelEndpoint] { await LocalServers.detect().map(\.endpoint).filter { ModelServer.isOwn($0) && $0.model.hasPrefix("mason-") } }
        var listed: [ModelEndpoint] = []
        for _ in 0..<100 where listed.isEmpty { listed = await mine(); try await Task.sleep(nanoseconds: 50_000_000) }
        let loading = try XCTUnwrap(listed.first, "it answers while it loads")
        load.cancel()
        do { _ = try await load.value; XCTFail("cancelled") } catch { XCTAssertTrue(error is CancellationError, "\(error)") }
        // It may still answer now: the watcher looks twice a second.
        XCTAssertTrue(ModelServer.isStopping(loading))
        let after = await mine()
        XCTAssertFalse(after.contains(loading), "it is found, and Mason would wait for it to warm up")
    }
}
