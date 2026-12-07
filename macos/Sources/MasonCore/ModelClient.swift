import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public struct ToolSpec {
    public let name: String
    public let description: String
    /// JSON Schema of the arguments object.
    public let parameters: [String: Any]
}

public struct ModelReply {
    public var text = ""
    public var toolCalls: [ToolCall] = []
    public var promptTokens: Int?
    public var finishReason: String?
    /// How many tokens the model wrote, when the server reports it.
    public var completionTokens: Int?
}

/// Anything that can produce the next assistant message. The engine and its tests depend only on this.
public protocol ChatModel {
    var name: String { get }
    func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply
    /// How many tokens the model can take in one request, when the server says. Automatic compaction needs it.
    func contextWindow() async -> Int?
}

extension ChatModel {
    public func contextWindow() async -> Int? { nil }
}

public struct ModelEndpoint: Codable, Equatable {
    public var url: String
    public var model: String
    public var key: String = ""
    public init(url: String, model: String, key: String = "") { self.url = url; self.model = model; self.key = key }

    /// Mason only talks to models on this computer: http(s) on localhost or a literal loopback address.
    public static func validated(_ text: String) throws -> URL {
        guard var parts = URLComponents(string: text.trimmingCharacters(in: .whitespaces)), let scheme = parts.scheme, scheme == "http" || scheme == "https",
              let host = parts.host, parts.user == nil, parts.query == nil, parts.fragment == nil else {
            throw MasonError("Use an http URL on this computer, such as http://127.0.0.1:8080.")
        }
        let bare = host.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        // A literal loopback address only: a name such as 127.0.0.1.example.com resolves wherever its owner likes.
        guard bare == "localhost" || bare == "::1" || bare.range(of: #"^127(\.\d{1,3}){3}$"#, options: .regularExpression) != nil else {
            throw MasonError("Local model connections require localhost or a loopback address.")
        }
        guard ["", "/", "/v1", "/v1/"].contains(parts.path) else { throw MasonError("Use the server's root URL or its /v1 base URL.") }
        if bare == "localhost" { parts.host = "127.0.0.1" }
        parts.path = "/"
        guard let url = parts.url else { throw MasonError("That URL is not valid.") }
        return url
    }
}

/// Assembles a streamed chat completion from server-sent events. Kept separate from the network so it can be tested with recorded lines.
public struct StreamAssembler {
    public private(set) var reply = ModelReply()
    var partial: [Int: ToolCall] = [:]
    public init() {}

    /// Feeds one line of the event stream. Returns newly received assistant text, if any.
    public mutating func feed(line: String) throws -> String? {
        guard line.hasPrefix("data:") else { return nil }
        let payload = line.dropFirst(5).trimmingCharacters(in: .whitespaces)
        guard payload != "[DONE]", let data = payload.data(using: .utf8),
              let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        if let error = object["error"] as? [String: Any] { throw MasonError("The model server reported: \(error["message"] as? String ?? "an error")") }
        if let usage = object["usage"] as? [String: Any] {
            if let prompt = usage["prompt_tokens"] as? Int { reply.promptTokens = prompt }
            if let written = usage["completion_tokens"] as? Int { reply.completionTokens = written }
        }
        guard let choice = (object["choices"] as? [[String: Any]])?.first else { return nil }
        if let finish = choice["finish_reason"] as? String { reply.finishReason = finish }
        guard let delta = choice["delta"] as? [String: Any] else { return nil }
        for call in delta["tool_calls"] as? [[String: Any]] ?? [] {
            let index = call["index"] as? Int ?? 0
            var current = partial[index] ?? ToolCall(id: "", name: "", arguments: "")
            if let id = call["id"] as? String, !id.isEmpty { current.id = id }
            if let function = call["function"] as? [String: Any] {
                if let name = function["name"] as? String { current.name += name }
                if let arguments = function["arguments"] as? String { current.arguments += arguments }
            }
            partial[index] = current
        }
        if let text = delta["content"] as? String, !text.isEmpty { reply.text += text; return text }
        return nil
    }

    public mutating func finish() -> ModelReply {
        reply.toolCalls = partial.keys.sorted().compactMap { index in
            guard var call = partial[index], !call.name.isEmpty else { return nil }
            if call.id.isEmpty { call.id = "call_\(index)" }
            if call.arguments.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { call.arguments = "{}" }
            return call
        }
        return reply
    }
}

/// An OpenAI-compatible chat completions client (llama.cpp, LM Studio, Ollama and others) with streaming and native tool calls.
public final class OpenAIClient: ChatModel {
    /// Extra fields for the request body, set by a caller that wants an output limit or a reasoning level.
    public var extraBody: [String: Any] = [:]
    /// Thinking for a model Mason started (Off, On for planning only, On); nil for a server Mason did not start.
    public var thinking: ModelThinking?
    public let endpoint: ModelEndpoint
    public var name: String { endpoint.model }
    let base: URL

    public init(_ endpoint: ModelEndpoint) throws {
        self.endpoint = endpoint
        base = try ModelEndpoint.validated(endpoint.url)
        // The generation settings the user keeps for this connection go with every request, unless a caller sets its own.
        extraBody = Generation.body(for: endpoint)
        // On for planning only is switched per request, so it is read with the model the address runs.
        thinking = ModelThinking.saved(endpoint: endpoint)
    }

    /// llama.cpp reports the loaded context size at /props. Other servers do not, and then compaction stays manual.
    public func contextWindow() async -> Int? {
        var request = URLRequest(url: base.appendingPathComponent("props"))
        request.timeoutInterval = 3
        let fetched: Data? = await withCheckedContinuation { continuation in
            URLSession.shared.dataTask(with: request) { data, response, _ in
                continuation.resume(returning: (response as? HTTPURLResponse)?.statusCode == 200 ? data : nil)
            }.resume()
        }
        guard let fetched, let object = try? JSONSerialization.jsonObject(with: fetched) as? [String: Any] else { return nil }
        let settings = object["default_generation_settings"] as? [String: Any]
        let size = (settings?["n_ctx"] as? Int) ?? (object["n_ctx"] as? Int)
        return size.flatMap { $0 > 0 ? $0 : nil }
    }

    static func wire(_ message: ChatMessage) -> [String: Any] {
        var object: [String: Any] = ["role": message.role, "content": message.content]
        if let images = message.images, !images.isEmpty {
            // Text and pictures travel as parts of one message.
            object["content"] = [["type": "text", "text": message.content] as [String: Any]] + images.map { ["type": "image_url", "image_url": ["url": $0]] as [String: Any] }
        }
        if let calls = message.toolCalls, !calls.isEmpty {
            object["tool_calls"] = calls.map { ["id": $0.id, "type": "function", "function": ["name": $0.name, "arguments": $0.arguments]] as [String: Any] }
        }
        if let id = message.toolCallId { object["tool_call_id"] = id }
        return object
    }

    /// The chat completions request body for these messages and tools.
    func requestBody(messages: [ChatMessage], tools: [ToolSpec]) -> [String: Any] {
        var body: [String: Any] = [
            "model": endpoint.model, "stream": true, "stream_options": ["include_usage": true],
            "messages": messages.map(OpenAIClient.wire),
        ]
        // What a caller asked for beyond the usual: an output limit, a reasoning level.
        for (name, value) in extraBody { body[name] = value }
        // On for planning only: planning calls think, tool-call steps do not.
        ModelThinking.apply(thinking, messages: messages, to: &body)
        if !tools.isEmpty {
            body["tools"] = tools.map { ["type": "function", "function": ["name": $0.name, "description": $0.description, "parameters": $0.parameters] as [String: Any]] as [String: Any] }
        }
        return body
    }

    public func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
        let body = requestBody(messages: messages, tools: tools)
        var request = URLRequest(url: base.appendingPathComponent("v1/chat/completions"))
        request.httpMethod = "POST"
        request.timeoutInterval = 600
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if !endpoint.key.isEmpty { request.setValue("Bearer " + endpoint.key, forHTTPHeaderField: "Authorization") }
        request.httpBody = try JSONSerialization.data(withJSONObject: body)
        // A server still loading its model answers 503; that is retried for up to two minutes instead of failing.
        let started = Date()
        while true {
            do {
                // One GPU: the request waits for its turn and holds it only while it runs.
                return try await GpuLock.withTurn {
                    let stream = EventStream(onText: onText)
                    return try await stream.run(request)
                }
            } catch let error as MasonError where OpenAIClient.isLoading(error) && Date().timeIntervalSince(started) < ModelReadiness.loadingRetry {
                try await Task.sleep(nanoseconds: OpenAIClient.loadingPause)
            }
        }
    }

    /// The pause between tries while the server loads its model.
    static var loadingPause: UInt64 = 2_000_000_000

    /// True for llama.cpp's answer while it loads a model: HTTP 503 (`Loading model`).
    static func isLoading(_ error: MasonError) -> Bool { error.httpStatus == 503 }

    /// Model IDs the server lists, or nil when nothing answers there.
    public static func models(at url: String, key: String = "", timeout: TimeInterval = 2) async -> [String]? {
        guard let base = try? ModelEndpoint.validated(url) else { return nil }
        var request = URLRequest(url: base.appendingPathComponent("v1/models"))
        request.timeoutInterval = timeout
        if !key.isEmpty { request.setValue("Bearer " + key, forHTTPHeaderField: "Authorization") }
        let fetched: Data? = await withCheckedContinuation { continuation in
            URLSession.shared.dataTask(with: request) { data, response, _ in
                continuation.resume(returning: (response as? HTTPURLResponse)?.statusCode == 200 ? data : nil)
            }.resume()
        }
        guard let data = fetched, let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        return (object["data"] as? [[String: Any]] ?? []).compactMap { $0["id"] as? String }
    }
}

/// One streaming request. A URLSession delegate is used because it behaves the same on macOS and Linux.
/// URLSession calls the delegate on one serial queue, so the mutable state below is only touched from there;
/// the continuation and task, shared with the caller, are guarded by the lock.
final class EventStream: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    let onText: (String) -> Void
    var assembler = StreamAssembler()
    var buffer = Data()
    var errorBody = Data()
    var status = 0
    var failure: Error?
    var continuation: CheckedContinuation<ModelReply, Error>?
    var task: URLSessionDataTask?
    let lock = NSLock()

    init(onText: @escaping (String) -> Void) { self.onText = onText }

    func run(_ request: URLRequest) async throws -> ModelReply {
        let session = URLSession(configuration: .ephemeral, delegate: self, delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<ModelReply, Error>) in
                lock.lock()
                self.continuation = continuation
                let task = session.dataTask(with: request)
                self.task = task
                lock.unlock()
                if Task.isCancelled { task.cancel() }
                task.resume()
            }
        } onCancel: {
            lock.lock(); let running = task; lock.unlock()
            running?.cancel()
        }
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse, completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        status = (response as? HTTPURLResponse)?.statusCode ?? 0
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        guard status == 200 else { if errorBody.count < 4000 { errorBody.append(data) }; return }
        buffer.append(data)
        while let newline = buffer.firstIndex(of: 0x0A) {
            let line = String(decoding: buffer[buffer.startIndex..<newline], as: UTF8.self).trimmingCharacters(in: CharacterSet(charactersIn: "\r"))
            buffer.removeSubrange(buffer.startIndex...newline)
            do { if let text = try assembler.feed(line: line) { onText(text) } }
            catch { failure = error; dataTask.cancel(); return }
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        lock.lock(); let pending = continuation; continuation = nil; lock.unlock()
        guard let pending else { return }
        if let failure { pending.resume(throwing: failure); return }
        if let error {
            let cancelled = (error as NSError).code == NSURLErrorCancelled
            pending.resume(throwing: cancelled ? CancellationError() as Error : MasonError.unavailable("The model server did not answer: \(error.localizedDescription)"))
            return
        }
        guard status == 200 else {
            let detail = String(decoding: errorBody, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            pending.resume(throwing: MasonError.http(status, "The model server returned HTTP \(status)." + (detail.isEmpty ? "" : " " + String(detail.prefix(600)))))
            return
        }
        if !buffer.isEmpty, let text = try? assembler.feed(line: String(decoding: buffer, as: UTF8.self)) { onText(text) }
        pending.resume(returning: assembler.finish())
    }
}
