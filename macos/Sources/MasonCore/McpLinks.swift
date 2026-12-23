import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// The server answered 401 or 403: it needs the user to sign in (OAuth).
struct McpUnauthorized: Error { let status: Int }

/// The stdio servers kept running for the session (harness-parity §11): started once, then each request goes to its server
/// in turn. One that has ended, or that says nothing any more, is started again for the next request.
actor McpPool {
    static let shared = McpPool()
    private var links: [String: McpStdio] = [:]

    /// The running program of a registration, or a new one. `ready` is the registration with its references filled in.
    func link(_ server: McpServer, ready: McpServer? = nil) throws -> McpStdio {
        let key = Mcp.key(server)
        if let running = links[key], running.alive { return running }
        links.removeValue(forKey: key)?.close()
        let started = try McpStdio(try ready ?? McpEnvironment.resolved(server))
        links[key] = started
        return started
    }

    func stopAll() async {
        let ending = links.values.map { $0.close() }
        links = [:]
        for end in ending { await end.value }
    }
}

/// A server started as a program: one JSON message per line on its standard input and output. It stays running for the
/// session; each request has the server's time limit. What it writes is always read, so its own requests are answered and
/// it never waits for Mason. Only its end, or a broken stream, is the end of it: not an error it answers with, and not a
/// request it takes too long over (docs/design/review-fixes.md §20).
final class McpStdio: @unchecked Sendable {
    private struct Waiting { let method: String, done: CheckedContinuation<[String: Any], Error>, late: DispatchWorkItem }

    let process = Process()
    private let name: String
    private let input = Pipe(), output = Pipe()
    private let writing = DispatchQueue(label: "mason.mcp.write"), reading = DispatchQueue(label: "mason.mcp.read")
    private var reader: DispatchSourceRead?
    private var lines = McpLines()
    private let lock = NSLock()
    private var waiting: [Int: Waiting] = [:]
    private var greeted: Result<Void, Error>?
    private var ended = false, silent = false, busy = false
    private var closing: Task<Void, Never>?

    /// Starts the program; it says hello in the background. `server` has its references filled in.
    init(_ server: McpServer) throws {
        name = server.name
        let executable = URL(fileURLWithPath: server.executable ?? "")
        process.executableURL = executable
        process.arguments = server.arguments ?? []
        process.currentDirectoryURL = executable.deletingLastPathComponent()
        process.environment = McpEnvironment.variables(for: server)
        process.standardInput = input; process.standardOutput = output; process.standardError = FileHandle.nullDevice
        BrokenPipe.handle()
        do { try process.run() } catch { throw MasonError("\(name) could not be started.") }
        // Close this side's copies of the server's ends, so its exit is seen as the end of its output.
        try? output.fileHandleForWriting.close()
        try? input.fileHandleForReading.close()
        let source = DispatchSource.makeReadSource(fileDescriptor: output.fileHandleForReading.fileDescriptor, queue: reading), held = output.fileHandleForReading
        source.setEventHandler { [weak self] in self?.take(held.fileDescriptor) }
        source.setCancelHandler { try? held.close() }
        reader = source
        source.resume()
        // npx and uvx may have to download a server before it gives its first answer.
        let limit = max(120, server.timeout)
        Task.detached { [self] in
            do {
                try await McpMessages.greet { try await self.send($0, $1, id: $2, limit: limit) }
                lock.withLock { greeted = .success(()) }
            } catch {
                lock.withLock { ended = true; greeted = .failure(error) }
                close()
            }
        }
    }

    /// Whether the next request may go to this program. One that has said nothing since a request was given up, not even to
    /// the question whether it is still there, hangs and is started again.
    var alive: Bool { lock.withLock { !ended && !silent && closing == nil } && process.isRunning }

    /// Waits until the program has answered for the first time. It goes on starting when the wait is over, so trying again a
    /// little later finds it running.
    func ready(within limit: TimeInterval) async throws {
        let deadline = Date().addingTimeInterval(limit)
        while true {
            if let greeted = lock.withLock({ greeted }) { return try greeted.get() }
            if Date() >= deadline { throw MasonError("\(name) is still starting. Try again in a moment.") }
            try await Task.sleep(nanoseconds: 20_000_000)
        }
    }

    /// One caller's requests at a time: they are answered in turn.
    func turn<T>(_ work: () async throws -> T) async throws -> T {
        while !lock.withLock({ if busy { return false }; busy = true; return true }) { try await Task.sleep(nanoseconds: 20_000_000) }
        defer { lock.withLock { busy = false } }
        return try await work()
    }

    /// Sends one message. With an id it waits for that answer and returns its result; without one it is a notification.
    func send(_ method: String, _ parameters: [String: Any], id: Int?, limit: TimeInterval) async throws -> Any {
        let line = try McpMessages.text(method, parameters, id: id), stopped = McpEnded(words: "\(name) stopped before answering \(method).")
        guard line.count <= 32768 else { throw MasonError("The request to \(name) is larger than 32 KiB.") }
        guard let id else { put(line); return NSNull() }
        let late = DispatchWorkItem { [weak self] in self?.settle(id, .failure(MasonError("\(self?.name ?? "") did not answer \(method) within \(Int(limit)) seconds.")), gaveUp: "Took too long.") }
        let answer = try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (done: CheckedContinuation<[String: Any], Error>) in
                let over = lock.withLock { () -> Bool in
                    if !ended { waiting[id] = Waiting(method: method, done: done, late: late) }
                    return ended
                }
                if over { done.resume(throwing: stopped); return }
                DispatchQueue.global().asyncAfter(deadline: .now() + limit, execute: late)
                put(line) { [weak self] in self?.settle(id, .failure(stopped)) }
                if Task.isCancelled { settle(id, .failure(CancellationError()), gaveUp: "Stopped by the user.") }
            }
        } onCancel: { settle(id, .failure(CancellationError()), gaveUp: "Stopped by the user.") }
        return try McpMessages.result(of: answer, server: name)
    }

    /// Ends the wait for one answer, once. A program whose answer nobody waits for any more is told so, and asked whether it
    /// is still there.
    private func settle(_ id: Int, _ result: Result<[String: Any], Error>, gaveUp reason: String? = nil) {
        guard let found = lock.withLock({ () -> Waiting? in
            let found = waiting.removeValue(forKey: id)
            if found != nil, reason != nil, found?.method != "initialize" { silent = true }
            return found
        }) else { return }
        found.late.cancel()
        if let reason, found.method != "initialize" {
            for line in [try? McpMessages.text("notifications/cancelled", ["requestId": id, "reason": reason], id: nil), try? McpMessages.text("ping", [:], id: id + 1_000_000)] { line.map { put($0) } }
        }
        found.done.resume(with: result)
    }

    /// Writes a line behind the ones before it. `failed` is told when the program takes nothing in any more.
    private func put(_ message: Data, failed: @escaping () -> Void = {}) {
        let handle = input.fileHandleForWriting
        writing.async { [weak self] in
            do { try handle.write(contentsOf: message + Data([0x0A])) } catch {
                self?.lock.withLock { self?.ended = true }
                failed()
            }
        }
    }

    /// Takes in what the program has written since the last time.
    private func take(_ descriptor: Int32) {
        var buffer = [UInt8](repeating: 0, count: 65536)
        let count = read(descriptor, &buffer, buffer.count)
        if count < 0, errno == EINTR || errno == EAGAIN { return }
        guard count > 0 else { return over() }
        lock.withLock { silent = false }
        for (text, cut) in lines.add(Data(buffer[0..<count])) {
            if cut {
                if McpMessages.startsAnswer(text) { for id in lock.withLock({ Array(waiting.keys) }) { settle(id, .failure(McpMessages.tooLarge(name))) } }
                continue
            }
            for message in McpMessages.read(text) {
                if let reply = McpMessages.reply(to: message) { put(reply) }
                else if let id = lock.withLock({ waiting.keys.first { McpMessages.answers(message, $0) } }) { settle(id, .success(message)) }
            }
        }
    }

    /// Nothing more comes from the program.
    private func over() {
        reader?.cancel()
        let left = lock.withLock { () -> [Int: Waiting] in ended = true; return waiting }
        for (id, one) in left { settle(id, .failure(MasonError("\(name) stopped before answering \(one.method)."))) }
    }

    /// Ends the program and everything it started.
    @discardableResult
    func close() -> Task<Void, Never> {
        lock.lock(); defer { lock.unlock() }
        if let closing { return closing }
        let task = Task.detached { [self] in
            let root = process.processIdentifier, tree = ProcessTree(root: root)
            tree.scan()
            // A well-behaved server exits when its input ends.
            writing.async { [input] in try? input.fileHandleForWriting.close() }
            for _ in 0..<25 where process.isRunning { try? await Task.sleep(nanoseconds: 10_000_000) }
            if process.isRunning {
                if getpgid(root) == root { kill(-root, SIGKILL) }
                kill(root, SIGKILL)
            }
            tree.killAll()
            reading.async { self.over() }
        }
        closing = task
        return task
    }
}

/// A server reached by its address (MCP's Streamable HTTP): each message is a POST, answered with JSON or with a stream of
/// events. The server may close that stream before it has answered and go on when it is asked for again (MCP 2025-11-25),
/// and it may send its own requests in between (docs/design/review-fixes.md §20).
final class McpHttp: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    /// How a request ended: the server said all it had, the answer had come, or it broke off.
    private enum End { case whole, enough, unreached, broken, late, stopped }

    /// What has come back for one request so far.
    private final class Heard {
        let id: Int?
        var status = 0, type = "", session: String?
        var body = Data()       // a reply that is no stream
        var lines = McpLines()  // a stream, line by line
        var data = Data(), cut = false  // the event being read
        var last = ""  // the last event that had a number
        var pause: TimeInterval = 1  // how long the server asks to wait before it is asked again
        var answer: [String: Any]?
        var failure: Error?
        var done: CheckedContinuation<End, Never>?
        init(_ id: Int?) { self.id = id }
        var good: Bool { (200..<300).contains(status) }
        var streams: Bool { good && type.lowercased().hasPrefix("text/event-stream") }
    }

    private let server: McpServer, token: String?
    private var sessionId: String?, version: String?, farewell: Data?
    private let lock = NSLock()
    private var heard: [Int: Heard] = [:]
    private lazy var session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        // Each request has its own deadline below.
        configuration.timeoutIntervalForRequest = server.timeout + 60; configuration.timeoutIntervalForResource = server.timeout + 60
        return URLSession(configuration: configuration, delegate: self, delegateQueue: nil)
    }()

    /// `server` has its references filled in.
    init(_ server: McpServer, token: String? = nil) { self.server = server; self.token = token }

    /// Says hello; to be called first.
    func open() async throws {
        try await McpMessages.greet({ try await self.send($0, $1, id: $2) }, agreed: { self.version = $0 })
    }

    private func message(_ verb: String, _ body: Data?) throws -> URLRequest {
        guard let url = URL(string: server.endpoint) else { throw MasonError("\(server.endpoint) is not an address.") }
        var request = URLRequest(url: url)
        request.httpMethod = verb
        request.httpBody = body
        request.timeoutInterval = server.timeout + 60
        if verb == "POST" { request.setValue("application/json", forHTTPHeaderField: "Content-Type") }
        request.setValue(verb == "POST" ? "application/json, text/event-stream" : "text/event-stream", forHTTPHeaderField: "Accept")
        for (header, value) in server.headers ?? [:] { request.setValue(value, forHTTPHeaderField: header) }
        if let token { request.setValue("Bearer " + token, forHTTPHeaderField: "Authorization") }
        if let sessionId { request.setValue(sessionId, forHTTPHeaderField: "Mcp-Session-Id") }
        if let version { request.setValue(version, forHTTPHeaderField: "MCP-Protocol-Version") }
        return request
    }

    func send(_ method: String, _ parameters: [String: Any], id: Int?) async throws -> Any {
        let name = server.name, stopped = MasonError("\(name) stopped before answering \(method)."), deadline = Date().addingTimeInterval(server.timeout)
        func giveUp(_ reason: String) {
            if let id, method != "initialize" { farewell = try? McpMessages.text("notifications/cancelled", ["requestId": id, "reason": reason], id: nil) }
        }
        let heard = Heard(id)
        var end = await ask(try message("POST", try McpMessages.text(method, parameters, id: id)), heard, until: deadline)
        if end == .unreached { throw MasonError("\(name) could not be reached.") }
        if heard.status == 401 || heard.status == 403 { throw McpUnauthorized(status: heard.status) }
        if heard.status != 0, !heard.good {
            // Why it was refused: the error the server wrote, or else the answer's number.
            for answer in McpMessages.read(heard.body) where answer["jsonrpc"] != nil { if let error = answer["error"] as? [String: Any] { throw McpAnswerError(server: name, error: error) } }
            throw MasonError("\(name) answered \(method) with HTTP \(heard.status).")
        }
        if method == "initialize", let given = heard.session { sessionId = given }
        while true {
            if let failure = heard.failure { throw failure }
            if let answer = heard.answer { return try McpMessages.result(of: answer, server: name) }
            if end == .stopped { giveUp("Stopped by the user."); throw CancellationError() }
            if end == .late { giveUp("Took too long."); throw MasonError("\(name) did not answer \(method) within \(Int(server.timeout)) seconds.") }
            guard let id else { return NSNull() }
            guard heard.streams else {
                if end == .broken { throw stopped }
                // An error that names no request can only be about this one.
                let messages = McpMessages.read(heard.body)
                guard let answer = messages.first(where: { McpMessages.answers($0, id) }) ?? messages.first(where: { $0["error"] != nil }) else { throw MasonError("\(name) did not answer \(method).") }
                return try McpMessages.result(of: answer, server: name)
            }
            // The stream has ended without the answer: it is asked for again from the last event that had a number, after
            // the pause the server asks for, for as long as the request may take.
            guard !heard.last.isEmpty else { throw end == .broken ? stopped : MasonError("\(name) did not answer \(method).") }
            do { try await Task.sleep(nanoseconds: UInt64(max(0, min(heard.pause, deadline.timeIntervalSinceNow)) * 1_000_000_000)) } catch { end = .stopped; continue }
            if deadline.timeIntervalSinceNow <= 0 { end = .late; continue }
            var again = try message("GET", nil)
            again.setValue(heard.last, forHTTPHeaderField: "Last-Event-ID")
            end = await ask(again, heard, until: deadline)
            if end != .late, end != .stopped, !heard.streams { throw stopped }
        }
    }

    /// Sends one request and hears what comes back, until there is an answer, the deadline or Stop.
    private func ask(_ request: URLRequest, _ heard: Heard, until deadline: Date) async -> End {
        heard.lines = McpLines(); heard.data = Data(); heard.cut = false; heard.status = 0; heard.type = ""
        let task = session.dataTask(with: request)
        let late = DispatchWorkItem { [weak self] in self?.finish(task, .late) }
        DispatchQueue.global().asyncAfter(deadline: .now() + max(0, deadline.timeIntervalSinceNow), execute: late)
        defer { late.cancel() }
        return await withTaskCancellationHandler {
            await withCheckedContinuation { done in
                lock.withLock { heard.done = done; self.heard[task.taskIdentifier] = heard }
                task.resume()
                if Task.isCancelled { finish(task, .stopped) }
            }
        } onCancel: { self.finish(task, .stopped) }
    }

    private func finish(_ task: URLSessionTask, _ end: End) {
        let found = lock.withLock { self.heard.removeValue(forKey: task.taskIdentifier) }
        guard let found, let done = found.done else { return }
        found.done = nil
        if end != .whole { task.cancel() }
        done.resume(returning: end)
    }

    /// The event read so far is complete.
    private func event(_ heard: Heard) {
        let text = heard.data, cut = heard.cut
        heard.data = Data(); heard.cut = false
        if cut {
            if McpMessages.startsAnswer(text) { heard.failure = McpMessages.tooLarge(server.name) }
            return
        }
        for message in McpMessages.read(text) {
            if let id = heard.id, McpMessages.answers(message, id) { heard.answer = message }
            // Beside the stream, which the server may keep open until it has heard this.
            else if let reply = McpMessages.reply(to: message), let request = try? self.message("POST", reply) { session.dataTask(with: request).resume() }
        }
    }

    private func line(_ text: Data, _ cut: Bool, _ heard: Heard) {
        func after(_ field: String) -> Data? { text.starts(with: Data(field.utf8)) ? text.dropFirst(field.utf8.count) : nil }
        func words(_ part: Data) -> String { String(decoding: part, as: UTF8.self).trimmingCharacters(in: .whitespaces) }
        if text.isEmpty { event(heard) }
        else if let part = after("data: ") ?? after("data:") {
            if !heard.data.isEmpty { heard.data.append(0x0A) }
            let room = max(0, McpMessages.limit - heard.data.count)
            heard.cut = heard.cut || cut || part.count > room
            heard.data.append(part.prefix(room))
        } else if let number = after("id:") { heard.last = words(number) }
        else if let pause = after("retry:").flatMap({ Double(words($0)) }) { heard.pause = min(60, max(0.1, pause / 1000)) }
    }

    /// A registered server must answer itself; a redirect could lead somewhere else.
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse, completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        lock.withLock {
            guard let heard = heard[dataTask.taskIdentifier], let response = response as? HTTPURLResponse else { return }
            heard.status = response.statusCode
            heard.type = response.value(forHTTPHeaderField: "Content-Type") ?? ""
            heard.session = response.value(forHTTPHeaderField: "Mcp-Session-Id")
        }
        completionHandler(.allow)
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        let enough = lock.withLock { () -> Bool in
            guard let heard = heard[dataTask.taskIdentifier] else { return false }
            if heard.streams {
                for (text, cut) in heard.lines.add(data) where heard.answer == nil && heard.failure == nil { line(text, cut, heard) }
            } else if heard.body.count + data.count > McpMessages.limit { heard.failure = McpMessages.tooLarge(server.name) } else { heard.body.append(data) }
            return heard.answer != nil || heard.failure != nil
        }
        if enough { finish(dataTask, .enough) }
    }
    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        let end = lock.withLock { () -> End in
            guard let heard = heard[task.taskIdentifier] else { return .whole }
            if error != nil { return heard.status == 0 ? .unreached : .broken }
            if heard.streams {
                let (text, cut) = heard.lines.rest()
                if !text.isEmpty { line(text, cut, heard) }
                event(heard)
            }
            return .whole
        }
        finish(task, end)
    }

    /// Ends the session with the server.
    func close() {
        if let farewell, let request = try? message("POST", farewell) { session.dataTask(with: request).resume() }
        if sessionId != nil, let request = try? message("DELETE", nil) { session.dataTask(with: request).resume() }
        session.finishTasksAndInvalidate()
    }
}
