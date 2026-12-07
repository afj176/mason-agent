import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// A file server on 127.0.0.1 that speaks just enough HTTP for resumed downloads: Range, If-Range and ETag.
final class RangeFileServer: @unchecked Sendable {
    enum Mode { case honour, ignore, badTotal, slow }
    struct Seen { let range: String?; let ifRange: String?; let status: Int; let sent: Int }

    let port: Int
    var content: Data
    var etag: String
    var mode: Mode
    private let listener: Int32
    private let lock = NSLock()
    private var log: [Seen] = []

    init(content: Data, etag: String = "\"v1\"", mode: Mode = .honour) throws {
        self.content = content; self.etag = etag; self.mode = mode
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = 0
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard descriptor >= 0, bound == 0, named == 0, listen(descriptor, 16) == 0 else { throw MasonError("The range server could not start.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
        Thread { [self] in serve() }.start()
    }

    var site: URL { URL(string: "http://127.0.0.1:\(port)")! }
    var seen: [Seen] { lock.lock(); defer { lock.unlock() }; return log }

    func stop() {
        #if canImport(Darwin)
        shutdown(listener, SHUT_RDWR)
        #else
        shutdown(listener, Int32(SHUT_RDWR))
        #endif
        close(listener)
    }

    private func serve() {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 { return }
            #if canImport(Darwin)
            // A client that hangs up mid-file must not stop the test run with SIGPIPE.
            var on: Int32 = 1
            setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
            #endif
            Thread { [self] in handle(client); close(client) }.start()
        }
    }

    private func send(_ client: Int32, _ data: Data) -> Bool {
        let bytes = [UInt8](data)
        var sent = 0
        while sent < bytes.count {
            let wrote = bytes[sent...].withUnsafeBufferPointer { pointer -> Int in
                #if canImport(Darwin)
                return Darwin.send(client, pointer.baseAddress, pointer.count, 0)
                #else
                return Glibc.send(client, pointer.baseAddress, pointer.count, Int32(MSG_NOSIGNAL))
                #endif
            }
            if wrote <= 0 { return false }
            sent += wrote
        }
        return true
    }

    private func handle(_ client: Int32) {
        var received = Data()
        var buffer = [UInt8](repeating: 0, count: 8192)
        while received.range(of: Data("\r\n\r\n".utf8)) == nil {
            let read = recv(client, &buffer, buffer.count, 0)
            if read <= 0 { return }
            received.append(contentsOf: buffer[0..<read])
        }
        let head = String(decoding: received, as: UTF8.self)
        var headers: [String: String] = [:]
        for line in head.components(separatedBy: "\r\n").dropFirst() {
            guard let colon = line.firstIndex(of: ":") else { continue }
            headers[line[..<colon].lowercased()] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        lock.lock(); let body = content, tag = etag, mode = self.mode; lock.unlock()
        let range = headers["range"], ifRange = headers["if-range"]
        var start = 0
        if let range, range.hasPrefix("bytes="), let first = Int(range.dropFirst(6).split(separator: "-").first ?? "") { start = first }
        let rangeApplies = range != nil && mode != .ignore && (ifRange == nil || ifRange == tag)
        var status = 200, slice = body, extra = ""
        if rangeApplies {
            status = 206
            slice = body.subdata(in: min(start, body.count)..<body.count)
            let total = mode == .badTotal ? body.count + 1 : body.count
            extra = "Content-Range: bytes \(start)-\(body.count - 1)/\(total)\r\n"
        }
        let reason = status == 206 ? "Partial Content" : "OK"
        let header = "HTTP/1.1 \(status) \(reason)\r\nContent-Type: application/octet-stream\r\nContent-Length: \(slice.count)\r\nETag: \(tag)\r\nAccept-Ranges: bytes\r\n\(extra)Connection: close\r\n\r\n"
        var sent = 0
        if send(client, Data(header.utf8)) {
            if mode == .slow {
                // Pieces with pauses, so a test can stop the download partway.
                var offset = 0
                while offset < slice.count {
                    let piece = slice.subdata(in: offset..<min(offset + 16384, slice.count))
                    if !send(client, piece) { break }
                    offset += piece.count; sent = offset
                    Thread.sleep(forTimeInterval: 0.05)
                }
            } else if send(client, slice) { sent = slice.count }
        }
        lock.lock(); log.append(Seen(range: range, ifRange: ifRange, status: status, sent: sent)); lock.unlock()
    }
}

final class DownloadResumeTests: XCTestCase {
    var folder: URL!
    let revision = String(repeating: "a", count: 40)

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-resume-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        setenv("MASON_DATA_HOME", folder.appendingPathComponent("home").path, 1)
    }
    override func tearDownWithError() throws {
        unsetenv("MASON_DATA_HOME")
        try? FileManager.default.removeItem(at: folder)
    }

    static func bytes(_ count: Int, seed: UInt8 = 7) -> Data { Data((0..<count).map { UInt8(truncatingIfNeeded: $0 &* 31 &+ Int(seed)) }) }
    static func sha(_ data: Data) -> String { var digest = Sha256(); digest.update(data); return digest.hex() }

    var models: URL { folder.appendingPathComponent("Models") }
    func repository(revision: String? = nil, _ build: HubBuild) -> HubRepository {
        HubRepository(id: "tester/Tiny-GGUF", revision: revision ?? self.revision, license: "", gated: false, builds: [build])
    }
    func target(_ build: HubBuild) -> URL { PartialDownloads.target(build.file, repository: "tester/Tiny-GGUF", folder: models) }

    /// Leaves a paused download: the first `count` bytes of `prefix` and its state.
    func pause(_ build: HubBuild, prefix: Data, count: Int, etag: String? = "\"v1\"", revision: String? = nil) throws {
        let target = target(build)
        try FileManager.default.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
        try prefix.prefix(count).write(to: PartialDownloads.partial(target))
        var state = PartialDownload(build, of: repository(revision: revision, build))
        state.etag = etag
        PartialDownloads.write(state, target)
    }

    func fetch(_ server: RangeFileServer, _ build: HubBuild, revision: String? = nil, progress: @escaping (Int64, Int64) -> Void = { _, _ in }) async throws -> URL {
        try await Hub.download(build, from: repository(revision: revision, build), site: server.site, allowLoopbackHTTP: true, folder: models, progress: progress)
    }

    func testResumeAsksForTheRestAndHashesTheWholeFile() async throws {
        let content = Self.bytes(300_000)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        try pause(build, prefix: content, count: 100_000)
        XCTAssertEqual(PartialDownloads.list(folder: models).map(\.received), [100_000])
        let server = try RangeFileServer(content: content)
        defer { server.stop() }
        let file = try await fetch(server, build)
        XCTAssertEqual(try Data(contentsOf: file), content)
        XCTAssertEqual(server.seen.count, 1)
        XCTAssertEqual(server.seen[0].range, "bytes=100000-")
        XCTAssertEqual(server.seen[0].ifRange, "\"v1\"")
        XCTAssertEqual(server.seen[0].status, 206)
        XCTAssertEqual(server.seen[0].sent, 200_000, "only the rest travels")
        XCTAssertFalse(FileManager.default.fileExists(atPath: PartialDownloads.partial(file).path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: PartialDownloads.state(file).path))
        XCTAssertTrue(PartialDownloads.list(folder: models).isEmpty)
    }

    func testBytesAlreadyHereThatAreWrongFailTheHash() async throws {
        // The hash covers the bytes from before the pause too: a damaged start is caught and the download is deleted.
        let content = Self.bytes(200_000)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        var damaged = content; damaged[10] ^= 0xFF
        try pause(build, prefix: damaged, count: 50_000)
        let server = try RangeFileServer(content: content)
        defer { server.stop() }
        do { _ = try await fetch(server, build); XCTFail("a damaged start must not pass") } catch {
            XCTAssertTrue("\(error)".contains("didn't match the published file"), "\(error)")
        }
        XCTAssertEqual(server.seen.first?.status, 206)
        XCTAssertFalse(FileManager.default.fileExists(atPath: PartialDownloads.partial(target(build)).path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: PartialDownloads.state(target(build)).path))
    }

    func testRangeIgnoredStartsAgainFromTheFirstByte() async throws {
        let content = Self.bytes(150_000)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        // Bytes that are not the file's: they must not survive a server that sends the whole file.
        try pause(build, prefix: Self.bytes(150_000, seed: 99), count: 60_000)
        let server = try RangeFileServer(content: content, mode: .ignore)
        defer { server.stop() }
        let file = try await fetch(server, build)
        XCTAssertEqual(try Data(contentsOf: file), content)
        XCTAssertEqual(server.seen.map(\.status), [200])
        XCTAssertEqual(server.seen.first?.range, "bytes=60000-")
    }

    func testRemoteChangedSinceThePauseStartsAgain() async throws {
        // The ETag differs, so If-Range makes the server send the whole new file; it is hashed from the start.
        let old = Self.bytes(120_000, seed: 1), new = Self.bytes(120_000, seed: 2)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(new.count), sha256: Self.sha(new))
        try pause(build, prefix: old, count: 40_000, etag: "\"v1\"")
        let server = try RangeFileServer(content: new, etag: "\"v2\"")
        defer { server.stop() }
        let file = try await fetch(server, build)
        XCTAssertEqual(try Data(contentsOf: file), new)
        XCTAssertEqual(server.seen.map(\.status), [200])
        XCTAssertEqual(server.seen.first?.ifRange, "\"v1\"")
    }

    func testARangeThatDoesNotAddUpStartsAgainCleanly() async throws {
        // A 206 whose total is not the declared size: the bytes here are dropped and the file is asked for whole.
        let content = Self.bytes(100_000)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        try pause(build, prefix: content, count: 30_000)
        let server = try RangeFileServer(content: content, mode: .badTotal)
        defer { server.stop() }
        let file = try await fetch(server, build)
        XCTAssertEqual(try Data(contentsOf: file), content)
        XCTAssertEqual(server.seen.count, 2)
        XCTAssertEqual(server.seen[0].status, 206)
        XCTAssertNil(server.seen[1].range, "the second request asks for the whole file")
        XCTAssertEqual(server.seen[1].status, 200)
    }

    func testAnotherRevisionDropsThePausedBytes() async throws {
        let content = Self.bytes(80_000)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        try pause(build, prefix: content, count: 20_000, revision: String(repeating: "b", count: 40))
        let server = try RangeFileServer(content: content)
        defer { server.stop() }
        let file = try await fetch(server, build)
        XCTAssertEqual(try Data(contentsOf: file), content)
        XCTAssertNil(server.seen.first?.range, "bytes of another revision are never continued")
        XCTAssertEqual(server.seen.first?.status, 200)
    }

    func testPauseKeepsTheBytesAndTheStateThenResumeFinishes() async throws {
        let content = Self.bytes(400_000)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        let server = try RangeFileServer(content: content, mode: .slow)
        defer { server.stop() }
        let progressed = expectation(description: "bytes arrived")
        let told = Box2(false)
        let running = Task { try await self.fetch(server, build) { done, _ in if done > 0, !told.value { told.value = true; progressed.fulfill() } } }
        await fulfillment(of: [progressed], timeout: 20)
        running.cancel()
        do { _ = try await running.value; XCTFail("a paused download does not finish") } catch { XCTAssertTrue(error is CancellationError, "\(error)") }
        // Paused: the bytes and what they are stay, as they would after quitting.
        let paused = PartialDownloads.list(folder: models)
        XCTAssertEqual(paused.count, 1)
        XCTAssertGreaterThan(paused[0].received, 0)
        XCTAssertLessThan(paused[0].received, Int64(content.count))
        XCTAssertEqual(paused[0].download.etag, "\"v1\"")
        XCTAssertEqual(paused[0].download.revision, revision)
        // Resume from the saved state alone, at the revision it began at.
        server.mode = .honour
        let have = paused[0].received
        let file = try await Hub.download(paused[0].download.build, from: paused[0].download.hubRepository, site: server.site, allowLoopbackHTTP: true, folder: models) { _, _ in }
        XCTAssertEqual(try Data(contentsOf: file), content)
        XCTAssertEqual(server.seen.last?.range, "bytes=\(have)-")
        XCTAssertEqual(server.seen.last?.status, 206)
    }

    func testCancelDeletesThePausedBytes() throws {
        let content = Self.bytes(10_000)
        let build = HubBuild(file: "tiny-Q4_K_M.gguf", bytes: Int64(content.count), sha256: Self.sha(content))
        try pause(build, prefix: content, count: 4_000)
        let list = PartialDownloads.list(folder: models)
        XCTAssertEqual(list.count, 1)
        XCTAssertEqual(PartialDownloads.find("", in: list)?.download.file, build.file)
        XCTAssertEqual(PartialDownloads.find("1", in: list)?.download.file, build.file)
        XCTAssertEqual(PartialDownloads.find("tiny", in: list)?.download.file, build.file)
        XCTAssertNil(PartialDownloads.find("other", in: list))
        XCTAssertEqual(list[0].download.name, "Tiny Q4_K_M")
        PartialDownloads.discard(list[0].target)
        XCTAssertTrue(PartialDownloads.list(folder: models).isEmpty)
        XCTAssertFalse(FileManager.default.fileExists(atPath: PartialDownloads.partial(target(build)).path))
    }

    func testPausedWords() {
        XCTAssertEqual(PartialDownloads.pausedLine(received: 3_435_973_837, total: 18_575_754_035), "Paused · 3.2 of 17.3 GB")
        XCTAssertEqual(ModelsWords.pausedChip("Qwen3 Coder Q4_K_M", fraction: 0.42), "Paused Qwen3 Coder Q4_K_M · 42%")
        XCTAssertEqual([ModelsWords.pause, ModelsWords.resume, ModelsWords.cancel], ["Pause", "Resume", "Cancel"])
        XCTAssertEqual(Downloader.contentRange("bytes 100-299/300")?.start, 100)
        XCTAssertEqual(Downloader.contentRange("bytes 100-299/300")?.total, 300)
        XCTAssertNil(Downloader.strong("W/\"weak\""))
        XCTAssertEqual(Downloader.strong("\"x\""), "\"x\"")
    }
}

/// Thinking "On for planning only": thinking on Mason's planning calls, not on tool-call steps, switched per request.
final class ModelThinkingTests: XCTestCase {
    func client(_ thinking: ModelThinking?) throws -> OpenAIClient {
        let client = try OpenAIClient(ModelEndpoint(url: "http://127.0.0.1:18399/", model: "mason-test"))
        client.extraBody = [:]
        client.thinking = thinking
        return client
    }
    let planning = [ChatMessage(role: "system", content: "s"), ChatMessage(role: "user", content: "Add a button")]
    var toolStep: [ChatMessage] {
        planning + [ChatMessage(role: "assistant", content: "", toolCalls: [ToolCall(id: "c1", name: "read_file", arguments: "{}")]),
                    ChatMessage(role: "tool", content: "file text", toolCallId: "c1")]
    }

    func kwargs(_ body: [String: Any]) -> [String: Any]? { body["chat_template_kwargs"] as? [String: Any] }

    func testPlanningOnlyThinksOnPlanningCallsAndNotOnToolSteps() throws {
        let model = try client(.planning)
        XCTAssertEqual(kwargs(model.requestBody(messages: planning, tools: []))?["enable_thinking"] as? Bool, true)
        XCTAssertEqual(kwargs(model.requestBody(messages: toolStep, tools: []))?["enable_thinking"] as? Bool, false)
        // A hand-back after a failed check is a planning call again.
        let handback = toolStep + [ChatMessage(role: "assistant", content: "Done."), ChatMessage(role: "user", content: "The tests fail. Fix it.")]
        XCTAssertEqual(kwargs(model.requestBody(messages: handback, tools: []))?["enable_thinking"] as? Bool, true)
        // The body is valid JSON as sent.
        let data = try JSONSerialization.data(withJSONObject: model.requestBody(messages: toolStep, tools: []))
        XCTAssertTrue(String(decoding: data, as: UTF8.self).contains(#""chat_template_kwargs":{"enable_thinking":false}"#))
    }

    func testOnAndOffSendNoSwitch() throws {
        for mode in [ModelThinking.on, .off, nil] {
            let model = try client(mode)
            XCTAssertNil(kwargs(model.requestBody(messages: toolStep, tools: [])), "\(String(describing: mode))")
        }
    }

    func testASessionReasoningLevelWins() throws {
        let model = try client(.planning)
        for (name, value) in Chat.reasoningBody("high") { model.extraBody[name] = value }
        XCTAssertEqual(kwargs(model.requestBody(messages: toolStep, tools: []))?["enable_thinking"] as? Bool, true)
        // Other template switches the caller set stay beside the thinking switch.
        let other = try client(.planning)
        other.extraBody["chat_template_kwargs"] = ["reasoning_effort": "low"]
        let sent = kwargs(other.requestBody(messages: toolStep, tools: []))
        XCTAssertEqual(sent?["enable_thinking"] as? Bool, false)
        XCTAssertEqual(sent?["reasoning_effort"] as? String, "low")
    }

    func testServerArgumentsPerMode() {
        XCTAssertEqual(ModelServer.serverThinkingArguments(.off), ["--reasoning-budget", "0"])
        XCTAssertEqual(ModelServer.serverThinkingArguments(.planning), [], "planning only starts with thinking available")
        XCTAssertEqual(ModelServer.serverThinkingArguments(.on), [])
        XCTAssertTrue(ModelThinking.needsRestart(from: .off, to: .planning))
        XCTAssertTrue(ModelThinking.needsRestart(from: .on, to: .off))
        XCTAssertFalse(ModelThinking.needsRestart(from: .on, to: .planning))
    }

    func testSavedPerModel() throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-thinking-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: home) }
        XCTAssertEqual(ModelThinking.saved(file: "/models/a.gguf", home: home), .on)
        try ModelThinking.save(.planning, file: "/models/a.gguf", home: home)
        try ModelThinking.save(.off, file: "/models/B.gguf", home: home)
        XCTAssertEqual(ModelThinking.saved(file: "/models/a.gguf", home: home), .planning)
        XCTAssertEqual(ModelThinking.saved(file: "/models/B.gguf", home: home), .off)
        XCTAssertEqual(ModelThinking.saved(file: "/other/a.gguf", home: home), .on, "kept per file")
        let file = try JSONSerialization.jsonObject(with: Data(contentsOf: home.appendingPathComponent("model-thinking.json"))) as? [String: String]
        XCTAssertEqual(file, ["/models/a.gguf": "planning", "/models/B.gguf": "off"])
        try ModelThinking.save(.on, file: "/models/a.gguf", home: home)
        XCTAssertEqual(ModelThinking.saved(file: "/models/a.gguf", home: home), .on)
        // A server Mason started is found by its address.
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:18311/", model: "mason-abc")
        XCTAssertNil(ModelThinking.saved(endpoint: endpoint, home: home))
        ModelKeys.register(endpoint, file: "/models/B.gguf", home: home)
        XCTAssertEqual(ModelThinking.saved(endpoint: endpoint, home: home), .off)
    }

    func testWords() {
        XCTAssertEqual(ModelsWords.thinkingChoices, ["Off", "On for planning only", "On"])
        XCTAssertEqual(ModelThinking(words: "planning"), .planning)
        XCTAssertEqual(ModelThinking(words: "On for planning only"), .planning)
        XCTAssertEqual(ModelThinking(words: "OFF"), .off)
        XCTAssertNil(ModelThinking(words: "maybe"))
        XCTAssertEqual(ModelThinking.planning.hint, "Faster edits, careful plans")
    }
}
