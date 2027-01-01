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
    /// The most calls of one reply that run (docs/design/review-fixes.md §7).
    static let mostCalls = 32
    public var text = ""
    public var toolCalls: [ToolCall] = []
    public var promptTokens: Int?
    public var finishReason: String?
    /// How many tokens the model wrote, when the server reports it.
    public var completionTokens: Int?
    /// How fast it wrote, as the server itself timed it (llama.cpp's `timings.predicted_per_second`); nil when the
    /// server does not say. The same figure Windows and Linux read.
    public var tokensPerSecond: Double?
    /// What the model thought before answering: `reasoning_content`, or `<think>` text taken out of the answer.
    public var reasoning = ""
}

/// One piece of a streamed reply, as it arrives (docs/design/live-runs.md, "The model stream").
public enum ModelDelta: Equatable, Sendable {
    /// Answer text, with any `<think>…</think>` taken out.
    case text(String)
    /// Thinking, from `reasoning_content` / `reasoning` or an inline `<think>` block.
    case reasoning(String)
    /// The moment a tool call's name arrives, before its arguments.
    case toolCallStarted(index: Int, name: String)
    /// The running size of a tool call's arguments so far.
    case toolArgs(index: Int, bytes: Int, lines: Int, subject: String?, draft: String? = nil)
}

/// Anything that can produce the next assistant message. The engine and its tests depend only on this.
public protocol ChatModel {
    var name: String { get }
    func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply
    /// The same request, reporting every delta: text, thinking and tool calls as they start. A model that only knows
    /// text reports text.
    func stream(messages: [ChatMessage], tools: [ToolSpec], onDelta: @escaping (ModelDelta) -> Void) async throws -> ModelReply
    /// How many tokens the model can take in one request, when the server says. Automatic compaction needs it.
    func contextWindow() async -> Int?
    /// The markers the model's chat template writes around a tool call, for reading calls written as text
    /// (harness-parity §3). Empty when the server does not say.
    func toolCallMarkers() async -> [CallMarkers]
    /// Whether the model's chat template keeps what it thought in earlier replies (docs/design/agent-loop.md §16). Then the
    /// thinking goes back with each reply; without it such a template writes that the model did not think.
    func keepsThinking() async -> Bool
}

extension ChatModel {
    public func contextWindow() async -> Int? { nil }
    public func toolCallMarkers() async -> [CallMarkers] { [] }
    public func keepsThinking() async -> Bool { false }
    public func stream(messages: [ChatMessage], tools: [ToolSpec], onDelta: @escaping (ModelDelta) -> Void) async throws -> ModelReply {
        try await complete(messages: messages, tools: tools, onText: { onDelta(.text($0)) })
    }
}

public struct ModelEndpoint: Codable, Equatable {
    public var url: String
    public var model: String
    public var key: String = ""
    /// The host and port the key was entered for (harness-parity §15): the key is sent there and nowhere else.
    public var keyHost: String?
    public init(url: String, model: String, key: String = "") {
        self.url = url; self.model = model; self.key = key
        if !key.isEmpty { keyHost = ModelEndpoint.hostPort(url) }
    }

    /// "192.168.1.4:8080", the part of an address a key is tied to.
    public static func hostPort(_ text: String) -> String? {
        guard let parts = URLComponents(string: text.trimmingCharacters(in: .whitespaces)), let host = parts.host?.lowercased() else { return nil }
        let port = parts.port ?? (parts.scheme == "https" ? 443 : 80)
        return (host == "localhost" ? "127.0.0.1" : host) + ":\(port)"
    }

    /// The Authorization header value for a request to `url`: only when it goes to the host the key was entered for.
    public func bearer(for url: URL?) -> String? {
        guard !key.isEmpty, let url, let target = ModelEndpoint.hostPort(url.absoluteString),
              target == (keyHost ?? ModelEndpoint.hostPort(self.url)) else { return nil }
        return "Bearer " + key
    }

    /// A server on another computer of the local network, which the user added (harness-parity §15).
    public var isRemote: Bool { URLComponents(string: url).flatMap(\.host).map { !ModelEndpoint.isLoopback($0) } ?? false }

    static func isLoopback(_ host: String) -> Bool {
        let bare = host.trimmingCharacters(in: CharacterSet(charactersIn: "[]")).lowercased()
        // A literal loopback address only: a name such as 127.0.0.1.example.com resolves wherever its owner likes.
        return bare == "localhost" || bare == "::1" || bare.range(of: #"^127(\.\d{1,3}){3}$"#, options: .regularExpression) != nil
    }

    /// An address on the local network: a private or link-local IPv4 or IPv6 address, a .local name, or a one-word name.
    public static func isLocalNetwork(_ host: String) -> Bool {
        let bare = host.trimmingCharacters(in: CharacterSet(charactersIn: "[]")).lowercased()
        if let match = Rx.matches(#"^(\d{1,3})\.(\d{1,3})\.\d{1,3}\.\d{1,3}$"#, in: bare).first, match.count == 3, let a = Int(match[1]), let b = Int(match[2]) {
            return a == 10 || (a == 172 && (16...31).contains(b)) || (a == 192 && b == 168) || (a == 169 && b == 254)
        }
        if bare.contains(":") { return bare.hasPrefix("fd") || bare.hasPrefix("fc") || bare.hasPrefix("fe80:") }
        return bare.hasSuffix(".local") || (!bare.isEmpty && !bare.contains(".") && bare.range(of: #"^[a-z0-9-]+$"#, options: .regularExpression) != nil)
    }

    /// Mason talks to models on this computer, and to a server on the local network the user added (Engine ›
    /// Add a server…, or mason --endpoint): http(s) on localhost, a literal loopback address, or an added address.
    public static func validated(_ text: String, added: [String]? = nil) throws -> URL {
        guard var parts = URLComponents(string: text.trimmingCharacters(in: .whitespaces)), let scheme = parts.scheme, scheme == "http" || scheme == "https",
              let host = parts.host, parts.user == nil, parts.query == nil, parts.fragment == nil else {
            throw MasonError("Use an http URL on this computer, such as http://127.0.0.1:8080.")
        }
        let bare = host.trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        if !isLoopback(bare) {
            guard isLocalNetwork(bare) else { throw MasonError("Model servers must be on this computer or the local network.") }
            let known = (added ?? Connections.load()).compactMap { hostPort($0) }
            guard let here = hostPort(text), known.contains(here) else {
                throw MasonError("\(host) is on another computer. Add it first (Models › Engine › Add a server…, or mason --endpoint) to use it.")
            }
        }
        guard ["", "/", "/v1", "/v1/"].contains(parts.path) else { throw MasonError("Use the server's root URL or its /v1 base URL.") }
        if bare.lowercased() == "localhost" { parts.host = "127.0.0.1" }
        parts.path = "/"
        guard let url = parts.url else { throw MasonError("That URL is not valid.") }
        return url
    }
}

/// Assembles a streamed chat completion from server-sent events. Kept separate from the network so it can be tested with recorded lines.
public struct StreamAssembler {
    public private(set) var reply = ModelReply()
    /// A tool call as it arrives.
    struct Streamed {
        /// The number the server gave it, if it gave one.
        var number: Int?
        var call = ToolCall(id: "", name: "", arguments: "")
        /// The running size of the arguments, counted as they arrive rather than read again each time.
        var meter = ArgumentsMeter()
        /// For a frame being written: the size of the arguments when its text was last sent.
        var drafted: Int?
    }
    var calls: [Streamed] = []
    /// Splits `<think>` blocks out of the answer text.
    var thinkTags = ThinkSplitter()
    /// The stream said it was done: `[DONE]` or a finish reason. A stream that stops without either was cut off.
    public private(set) var ended = false
    /// Something arrived at all.
    public private(set) var received = false
    /// Whether the answer, the thinking and the arguments of the call at `watched` go round in circles.
    private var answerRepeats: ReplyRepeats, thoughtRepeats = ReplyRepeats(written: false), callRepeats = ReplyRepeats(written: true)
    private var watched = 0
    /// `onlyWords`: the answer's text is the words between tool calls, not something written for the user that may hold the
    /// same line many times on purpose (docs/design/repeating-replies.md §1).
    public init(onlyWords: Bool = false) { answerRepeats = ReplyRepeats(written: !onlyWords) }

    /// Feeds one line of the event stream. Returns newly received assistant text, if any.
    public mutating func feed(line: String) throws -> String? {
        let text = try deltas(line: line).compactMap { delta -> String? in if case .text(let piece) = delta { return piece } else { return nil } }.joined()
        return text.isEmpty ? nil : text
    }

    /// Feeds one line of the event stream. Returns what it brought: text, thinking, tool calls starting and growing.
    /// Throws once the reply goes round in circles; closing the connection ends it.
    public mutating func deltas(line: String) throws -> [ModelDelta] {
        guard line.hasPrefix("data:") else {
            if let error = ServerWords.error(on: line) { throw error }
            return []
        }
        let payload = line.dropFirst(5).trimmingCharacters(in: .whitespaces)
        received = true
        if payload == "[DONE]" { ended = true }
        // Anything but an object is a sign of life, not a part of the reply.
        guard payload.hasPrefix("{") else { return [] }
        guard let object = WrittenJSON.object(payload) else {
            if ended { return [] }
            // Half a call must not pass for a whole one, so the reply counts as one that was cut off: it is asked for again.
            var unread = MasonError.unavailable("A part of the model server's reply could not be read.")
            unread.incomplete = true
            throw unread
        }
        if let error = ServerWords.error(in: object) { throw error }
        if let usage = object["usage"] as? [String: Any] {
            // Some servers fill in a zero for what they do not count.
            if let prompt = usage["prompt_tokens"] as? Int, prompt > 0 { reply.promptTokens = prompt }
            if let written = usage["completion_tokens"] as? Int { reply.completionTokens = written }
        }
        if let timings = object["timings"] as? [String: Any], let rate = timings["predicted_per_second"] as? Double, rate.isFinite, rate > 0 {
            reply.tokensPerSecond = rate
        }
        guard let choice = (object["choices"] as? [[String: Any]])?.first else { return [] }
        // An empty word says nothing, and more may follow.
        if let finish = choice["finish_reason"] as? String, !finish.isEmpty { reply.finishReason = finish; ended = true }
        guard let delta = choice["delta"] as? [String: Any] else { return [] }
        var out: [ModelDelta] = []
        for key in ["reasoning_content", "reasoning"] {
            if let thought = delta[key] as? String, !thought.isEmpty { reply.reasoning += thought; out.append(.reasoning(thought)); try thoughtRepeats.watch(thought); break }
        }
        if let text = delta["content"] as? String, !text.isEmpty {
            for piece in thinkTags.feed(text) {
                switch piece {
                case .text(let answer): reply.text += answer; try answerRepeats.watch(answer)
                case .reasoning(let thought): reply.reasoning += thought; try thoughtRepeats.watch(thought)
                default: break
                }
                out.append(piece)
            }
        }
        for piece in delta["tool_calls"] as? [Any] ?? [] {
            if let piece = piece as? [String: Any] { out += try add(piece) }
        }
        return out
    }

    /// Takes one piece of a tool call. Returns what it brought: the call starting, its arguments growing.
    private mutating func add(_ piece: [String: Any]) throws -> [ModelDelta] {
        let function = piece["function"] as? [String: Any], number = piece["index"] as? Int
        let id = piece["id"] as? String ?? "", name = function?["name"] as? String ?? ""
        var arguments = function?["arguments"] as? String ?? ""
        // Some servers send the arguments as an object instead of its text.
        if let object = function?["arguments"] as? [String: Any] { arguments = ToolCallRecovery.encoded(object) }
        // Most servers number the calls. Some give every call the same number or none, some a new id with every piece, some no
        // id, and all of that can still be read (docs/design/review-fixes.md §7).
        var index = calls.count
        if let last = calls.lastIndex(where: { number == nil || $0.number == number }), goesOn(last, number: number, id: id, name: name, arguments: arguments) { index = last }
        else { try callFinished(); calls.append(Streamed(number: number)) }
        if index != watched { watched = index; callRepeats = ReplyRepeats(written: true) }
        // What no longer runs is not shown either.
        let shown = index < ModelReply.mostCalls
        var out: [ModelDelta] = []
        // Changed in place: a large file's arguments are not copied with every piece.
        if calls[index].call.id.isEmpty { calls[index].call.id = id }
        if !name.isEmpty, name != calls[index].call.name {
            if shown, calls[index].call.name.isEmpty { out.append(.toolCallStarted(index: index, name: name)) }
            calls[index].call.name += name
        }
        guard !arguments.isEmpty else { return out }
        calls[index].call.arguments += arguments
        calls[index].meter.add(arguments)
        try callRepeats.watch(arguments)
        guard shown, !calls[index].call.name.isEmpty else { return out }
        // A frame under design/ being written comes with its text so far, every kilobyte or so, so the Design tab draws it as
        // it streams (design-tools.md §4.1).
        let meter = calls[index].meter, last = calls[index].drafted
        var draft: String?
        if DesignDraft.wanted(tool: calls[index].call.name, path: meter.subject), last == nil || meter.bytes - (last ?? 0) >= 512 {
            draft = DesignDraft.partialContent(calls[index].call.arguments)
            // The first piece of a frame's text goes at once, so the Design tab opens on the first streamed bytes
            // (design-live.md §0); then every half kilobyte, which the tab redraws at most every 250 ms.
            if last == nil, draft?.isEmpty != false { draft = nil } else { calls[index].drafted = meter.bytes }
        }
        out.append(.toolArgs(index: index, bytes: meter.bytes, lines: meter.lines, subject: meter.subject, draft: draft))
        return out
    }

    /// Nothing more comes for the last call: another one begins, or the reply is over. The same call many times in one reply
    /// goes round in circles too.
    func callFinished() throws {
        guard let last = calls.last?.call, !last.name.isEmpty else { return }
        if calls.filter({ $0.call.name == last.name && $0.call.arguments == last.arguments }).count >= ReplyRepeats.sameCalls { throw ReplyRepeats.stopped }
    }

    /// Whether a piece belongs to the call at a place. One without a name does, whatever id it has. A name begins a new call,
    /// unless it is said again with every piece or comes in pieces itself.
    private func goesOn(_ index: Int, number: Int?, id: String, name: String, arguments: String) -> Bool {
        let known = calls[index].call
        if name.isEmpty || known.name.isEmpty { return true }
        if !id.isEmpty, !known.id.isEmpty { return id == known.id }
        guard number != nil, name == known.name || known.arguments.isEmpty else { return false }
        // Both whole: the same tool twice.
        return !arguments.trimmingCharacters(in: .whitespacesAndNewlines).hasPrefix("{") || !WrittenJSON.parses(known.arguments)
    }

    /// At the end of the stream: text held back in case it began a `<think>` tag, as what it turned out to be.
    public mutating func flushDeltas() -> [ModelDelta] {
        let pieces = thinkTags.flush()
        for piece in pieces {
            if case .text(let answer) = piece { reply.text += answer } else if case .reasoning(let thought) = piece { reply.reasoning += thought }
        }
        return pieces
    }

    public mutating func finish() -> ModelReply {
        // Text held back in case it began a <think> tag is answer text after all.
        for piece in thinkTags.flush() {
            if case .text(let answer) = piece { reply.text += answer } else if case .reasoning(let thought) = piece { reply.reasoning += thought }
        }
        let named = calls.enumerated().filter { !$0.element.call.name.allSatisfy(\.isWhitespace) }
        reply.toolCalls = named.prefix(ModelReply.mostCalls).map { index, streamed in
            var call = streamed.call
            if call.id.isEmpty { call.id = "call_\(index)" }
            return call
        }
        return reply
    }
}

/// Counts a tool call's arguments as they stream: bytes, the lines they would write (newlines in the JSON text,
/// escaped or not), and what the call is about once its `path`, `command`, `query`, `url` or `name` is complete.
public struct ArgumentsMeter {
    public private(set) var bytes = 0
    public private(set) var lines = 1
    public private(set) var subject: String?
    private var escaped = false
    /// The start of the arguments, where the subject is looked for; it stops growing once the subject is found.
    private var head = ""
    static let subjectPattern = #""(?:path|command|query|url|name)"\s*:\s*"((?:[^"\\]|\\.)*)""#

    public init() {}

    public mutating func add(_ piece: String) {
        bytes += piece.utf8.count
        for byte in piece.utf8 {
            if escaped { if byte == UInt8(ascii: "n") { lines += 1 }; escaped = false }
            else if byte == UInt8(ascii: "\\") { escaped = true }
            else if byte == 0x0A { lines += 1 }
        }
        guard subject == nil, head.utf8.count < 2000 else { return }
        head += piece
        if let match = Rx.matches(ArgumentsMeter.subjectPattern, in: head).first, match.count > 1 {
            let raw = match[1]
            subject = (try? JSONSerialization.jsonObject(with: Data(("\"" + raw + "\"").utf8), options: [.fragmentsAllowed]) as? String) ?? raw
        }
    }
}

/// Takes `<think>…</think>` out of streamed answer text, as thinking. A tag split across pieces is held back until
/// it is whole; a reply that starts thinking without the opening tag is not guessed at.
public struct ThinkSplitter {
    var thinking = false
    var held = ""
    public init() {}

    public mutating func feed(_ piece: String) -> [ModelDelta] {
        var text = held + piece
        held = ""
        var out: [ModelDelta] = []
        while !text.isEmpty {
            let tag = thinking ? "</think>" : "<think>"
            if let range = text.range(of: tag) {
                let before = String(text[..<range.lowerBound])
                if !before.isEmpty { out.append(thinking ? .reasoning(before) : .text(before)) }
                thinking.toggle()
                text = String(text[range.upperBound...])
                // The newline a model writes after </think> belongs to neither.
                if !thinking { while text.first == "\n" { text.removeFirst() } }
                continue
            }
            // Hold back an ending that could be the start of the tag.
            var keep = 0
            for length in stride(from: min(tag.count - 1, text.count), to: 0, by: -1) where tag.hasPrefix(text.suffix(length)) { keep = length; break }
            let emit = String(text.dropLast(keep))
            held = String(text.suffix(keep))
            if !emit.isEmpty { out.append(thinking ? .reasoning(emit) : .text(emit)) }
            break
        }
        return out
    }

    public mutating func flush() -> [ModelDelta] {
        defer { held = "" }
        return held.isEmpty ? [] : [thinking ? .reasoning(held) : .text(held)]
    }
}

/// What a model request is for, sent as the `X-Mason-Purpose` header (step, digest, plan, measure, review, test), and
/// the limits a kind of request carries. Set around a call with `ModelPurpose.$current.withValue("digest") { … }`; an
/// agent step is the default.
public enum ModelPurpose {
    @TaskLocal public static var current: String = "step"
    /// An output limit for this call only (the compaction summary's 700).
    @TaskLocal public static var maxTokens: Int? = nil
    /// Thinking off for this call only, whatever the model's setting.
    @TaskLocal public static var thinkingOff: Bool = false
    /// The reply is a step of a coding session: beside its tool calls it holds only words (StreamAssembler).
    @TaskLocal public static var onlyWords: Bool = false
    public static let header = "X-Mason-Purpose"
}

/// An OpenAI-compatible chat completions client (llama.cpp, LM Studio, Ollama and others) with streaming and native tool calls.
public final class OpenAIClient: ChatModel {
    /// Extra fields for the request body, set by a caller that wants an output limit or a thinking level.
    public var extraBody: [String: Any] = [:]
    /// Auto in code: planning calls think and the steps of the working loop do not (PlanningThinking). Set for a run
    /// when the model declares that it thinks and the session's level is Auto.
    public var thinksToPlan = false
    public let endpoint: ModelEndpoint
    public var name: String { endpoint.model }
    let base: URL
    /// Set when this server refused a request because of `tools`: later requests describe the tools in the system
    /// message and the model answers with JSON calls (agent-loop.md §4). Every server gets `tools[]` until then.
    public private(set) var toolsRejected = false

    /// Whether an error is the server refusing the `tools` field, not something else wrong with the request.
    static func rejectsTools(_ error: MasonError) -> Bool {
        guard let status = error.httpStatus, [400, 422, 500, 501].contains(status) else { return false }
        let said = (error.answer ?? error.description).lowercased()
        return said.contains("tool") || said.contains("function")
    }

    /// The conversation for a server that does not take `tools`: the tools are described in the system message, the
    /// model's earlier calls are shown as the JSON it is asked to write, and tool results as user messages.
    /// How a model calls tools when its server does not take tool definitions (harness-like-codex-claude.md §4): one JSON
    /// object a reply, version 2, with every call of the step in tools. Version 1's one tool is still read.
    public static let jsonProtocol = "This server does not take tool definitions. Reply with only one JSON object: {\"version\":2,\"message\":\"A short update, or your final answer.\",\"tools\":[{\"name\":\"TOOL\",\"arguments\":{}}]}. Put every tool call this step needs in tools, 1 to 8 of them; they run in order. When you are done, send tools as [] and your answer in message."

    static func jsonToolMessages(_ messages: [ChatMessage], tools: [ToolSpec]) -> [ChatMessage] {
        func json(_ value: Any) -> String { (try? JSONSerialization.data(withJSONObject: value, options: [.sortedKeys])).map { String(decoding: $0, as: UTF8.self) } ?? "{}" }
        let listed = tools.map { "- \($0.name): \($0.description) Parameters: " + json($0.parameters) }.joined(separator: "\n")
        let guide = "\n\n" + jsonProtocol + " The tools:\n" + listed
        var converted: [ChatMessage] = []
        for message in messages {
            switch message.role {
            case "system" where converted.isEmpty:
                var system = message; system.content += guide; converted.append(system)
            case "assistant" where !(message.toolCalls ?? []).isEmpty:
                let calls = (message.toolCalls ?? []).map { call -> [String: Any] in
                    ["name": call.name, "arguments": (try? JSONSerialization.jsonObject(with: Data(call.arguments.utf8))) ?? [String: Any]()]
                }
                var reply = ChatMessage(role: "assistant", content: json(["version": 2, "message": message.content, "tools": calls] as [String: Any]))
                reply.reasoning = message.reasoning
                converted.append(reply)
            case "tool":
                converted.append(ChatMessage(role: "user", content: "Result of your call:\n" + message.content))
            default:
                converted.append(message)
            }
        }
        if converted.first?.role != "system" { converted.insert(ChatMessage(role: "system", content: String(guide.dropFirst(2))), at: 0) }
        return converted
    }

    public init(_ endpoint: ModelEndpoint) throws {
        self.endpoint = endpoint
        base = try ModelEndpoint.validated(endpoint.url)
        // The generation settings the user keeps for this connection go with every request, unless a caller sets its own.
        extraBody = Generation.body(for: endpoint)
    }

    /// llama.cpp reports the loaded context size at /props. Other servers do not, and then compaction stays manual.
    /// The context size each server reported, and when: asked once a minute, not before every step and message
    /// (docs/design/live-runs.md, "Fewer round trips before generation").
    private static let windows = NSLock()
    private static var knownWindows: [String: (size: Int?, keepsThinking: Bool, at: Date)] = [:]
    static var windowLife: TimeInterval = 60

    public func contextWindow() async -> Int? { await properties().size }
    /// What llama.cpp says of the template (chat_template_caps.supports_preserve_reasoning), asked with the context's size.
    public func keepsThinking() async -> Bool { await properties().keepsThinking }

    private func properties() async -> (size: Int?, keepsThinking: Bool) {
        let key = base.absoluteString + " " + endpoint.model
        let known = OpenAIClient.windows.withLock { OpenAIClient.knownWindows[key] }
        if let known, Date().timeIntervalSince(known.at) < OpenAIClient.windowLife { return (known.size, known.keepsThinking) }
        let asked = await askProperties()
        OpenAIClient.windows.withLock { OpenAIClient.knownWindows[key] = (asked.size, asked.keepsThinking, Date()) }
        return asked
    }

    private static var knownMarkers: [String: [CallMarkers]] = [:]

    /// The chat template's call markers: llama.cpp's /props (chat_template), else Ollama's /api/show (template).
    /// Asked once per server and model.
    public func toolCallMarkers() async -> [CallMarkers] {
        let key = base.absoluteString + " " + endpoint.model
        if let known = OpenAIClient.windows.withLock({ OpenAIClient.knownMarkers[key] }) { return known }
        var template = await ask("props")?["chat_template"] as? String
        if template == nil {
            template = await ask("api/show", body: ["model": endpoint.model, "name": endpoint.model])?["template"] as? String
        }
        let markers = template.map(ToolCallRecovery.markers(fromTemplate:)) ?? []
        OpenAIClient.windows.withLock { OpenAIClient.knownMarkers[key] = markers }
        return markers
    }

    private func ask(_ path: String, body: [String: Any]? = nil) async -> [String: Any]? {
        await ModelWeb.answer(endpoint, path, body: body).flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }
    }

    private func askProperties() async -> (size: Int?, keepsThinking: Bool) {
        guard let object = await ask("props") else { return (nil, false) }
        let settings = object["default_generation_settings"] as? [String: Any]
        let size = (settings?["n_ctx"] as? Int) ?? (object["n_ctx"] as? Int)
        let keeps = (object["chat_template_caps"] as? [String: Any])?["supports_preserve_reasoning"] as? Bool
        return (size.flatMap { $0 > 0 ? $0 : nil }, keeps ?? false)
    }

    /// A message as the server takes it. Its thinking goes along only when the caller left it in (`sendable`).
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
        if let thought = message.reasoning, !thought.isEmpty { object["reasoning_content"] = thought }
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
        // Asked again after a reply that repeated itself: the server holds the model back from saying the same again.
        if messages.reversed().prefix(while: { $0.role == "user" }).contains(where: { $0.content.hasPrefix(ReplyRepeats.askAgain) }) { body["repeat_penalty"] = ReplyRepeats.penalty }
        if thinksToPlan { PlanningThinking.apply(messages: messages, tools: !tools.isEmpty, to: &body) }
        if let limit = ModelPurpose.maxTokens { body["max_tokens"] = limit }
        if ModelPurpose.thinkingOff {
            var kwargs = body["chat_template_kwargs"] as? [String: Any] ?? [:]
            kwargs["enable_thinking"] = false
            body["chat_template_kwargs"] = kwargs
        }
        if !tools.isEmpty {
            body["tools"] = tools.map { ["type": "function", "function": ["name": $0.name, "description": $0.description, "parameters": $0.parameters] as [String: Any]] as [String: Any] }
        }
        return body
    }

    /// The HTTP request for a chat completion, labelled with what it is for (X-Mason-Purpose).
    func chatRequest(messages: [ChatMessage], tools: [ToolSpec]) throws -> URLRequest {
        var request = URLRequest(url: base.appendingPathComponent("v1/chat/completions"))
        request.httpMethod = "POST"
        request.timeoutInterval = OpenAIClient.silence
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue(ModelPurpose.current, forHTTPHeaderField: ModelPurpose.header)
        if let bearer = endpoint.bearer(for: request.url) { request.setValue(bearer, forHTTPHeaderField: "Authorization") }
        request.httpBody = try JSONSerialization.data(withJSONObject: requestBody(messages: messages, tools: tools))
        return request
    }

    public func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
        try await stream(messages: messages, tools: tools, onDelta: { if case .text(let text) = $0 { onText(text) } })
    }

    /// The messages with their thinking only when the model's template keeps it. Only conversations that hold some ask.
    private func sendable(_ messages: [ChatMessage]) async -> [ChatMessage] {
        guard messages.contains(where: { $0.reasoning != nil }), await !keepsThinking() else { return messages }
        return messages.map { var message = $0; message.reasoning = nil; return message }
    }

    public func stream(messages: [ChatMessage], tools: [ToolSpec], onDelta: @escaping (ModelDelta) -> Void) async throws -> ModelReply {
        let messages = await sendable(messages)
        var request = toolsRejected && !tools.isEmpty ? try chatRequest(messages: OpenAIClient.jsonToolMessages(messages, tools: tools), tools: [])
                                                      : try chatRequest(messages: messages, tools: tools)
        // A server still loading its model answers 503; that is retried for up to two minutes instead of failing.
        // A dropped connection, a cut-off stream, another 5xx or a 429 retries the same step with backoff
        // (harness-parity §2): the partial reply is thrown away and the step asked again.
        let started = Date()
        var retry = 0
        while true {
            do {
                // Without tools[] the calls are written in the text, and what they write may hold copies on purpose.
                let onlyWords = ModelPurpose.onlyWords && !toolsRejected
                // One GPU: the request waits for its turn and holds it only while it runs.
                return try await GpuLock.withTurn {
                    let stream = EventStream(onlyWords: onlyWords, onDelta: onDelta)
                    return try await stream.run(request)
                }
            } catch let error as MasonError where !toolsRejected && !tools.isEmpty && OpenAIClient.rejectsTools(error) {
                // The server refused `tools`: from now on the tools go in the system message and calls come back as JSON.
                toolsRejected = true
                request = try chatRequest(messages: OpenAIClient.jsonToolMessages(messages, tools: tools), tools: [])
            } catch let error as MasonError where OpenAIClient.isLoading(error) && Date().timeIntervalSince(started) < ModelReadiness.loadingRetry {
                try await Task.sleep(nanoseconds: OpenAIClient.loadingPause)
            } catch let error as MasonError where OpenAIClient.isDrop(error) {
                guard retry < OpenAIClient.backoff.count else {
                    var exhausted = error
                    exhausted.dropped = true
                    throw exhausted
                }
                let wait = error.retryAfter.map { min($0, 120) } ?? OpenAIClient.backoff[retry]
                retry += 1
                try await Task.sleep(nanoseconds: UInt64(max(0, wait) * 1_000_000_000))
            }
        }
    }

    /// The waits between tries after a drop: 1, 2, 4, 8 and 16 seconds. Tests shorten them.
    static var backoff: [TimeInterval] = [1, 2, 4, 8, 16]

    /// How long the server may send nothing before Mason stops waiting. Its silence counts, not how long a reply takes
    /// (docs/design/review-fixes.md §25). Tests shorten it.
    static var silence: TimeInterval = 600

    /// A failure worth asking again: the connection dropped or the stream was cut off, a 5xx or a 429.
    static func isDrop(_ error: MasonError) -> Bool {
        if error.incomplete { return true }
        if let status = error.httpStatus { return status == 429 || (500...599).contains(status) }
        return error.connectionLost
    }

    /// The pause between tries while the server loads its model.
    static var loadingPause: UInt64 = 2_000_000_000

    /// True for llama.cpp's answer while it loads a model: HTTP 503 (`Loading model`).
    static func isLoading(_ error: MasonError) -> Bool { error.httpStatus == 503 }

    /// Model IDs the server lists, or nil when nothing answers there.
    public static func models(at url: String, key: String = "", timeout: TimeInterval = 2) async -> [String]? {
        guard let data = await ModelWeb.answer(ModelEndpoint(url: url, model: "", key: key), "v1/models", timeout: timeout),
              let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        return (object["data"] as? [[String: Any]] ?? []).compactMap { $0["id"] as? String }
    }
}

/// The one URLSession model requests share; it hands each task's events to the EventStream that started it.
final class StreamRouter: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    static let shared = StreamRouter()
    private let lock = NSLock()
    private var streams: [Int: EventStream] = [:]
    lazy var session: URLSession = {
        let queue = OperationQueue()
        queue.maxConcurrentOperationCount = 1
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = OpenAIClient.silence
        return URLSession(configuration: configuration, delegate: self, delegateQueue: queue)
    }()

    func register(_ task: URLSessionTask, _ stream: EventStream) { lock.lock(); streams[task.taskIdentifier] = stream; lock.unlock() }
    private func stream(_ task: URLSessionTask, remove: Bool = false) -> EventStream? {
        lock.lock(); defer { lock.unlock() }
        return remove ? streams.removeValue(forKey: task.taskIdentifier) : streams[task.taskIdentifier]
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(ModelWeb.redirected(request, from: task.originalRequest))
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse, completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        guard let stream = stream(dataTask) else { completionHandler(.cancel); return }
        stream.urlSession(session, dataTask: dataTask, didReceive: response, completionHandler: completionHandler)
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        stream(dataTask)?.urlSession(session, dataTask: dataTask, didReceive: data)
    }
    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        stream(task, remove: true)?.urlSession(session, task: task, didCompleteWithError: error)
    }
}

/// One streaming request. A URLSession delegate is used because it behaves the same on macOS and Linux.
/// URLSession calls the delegate on one serial queue, so the mutable state below is only touched from there;
/// the continuation and task, shared with the caller, are guarded by the lock.
final class EventStream: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    let onDelta: (ModelDelta) -> Void
    var assembler: StreamAssembler
    var buffer = Data()
    /// The beginning of what came in place of a reply.
    var errorBody = Data()
    var status = 0
    var retryAfter: TimeInterval?
    /// When the server last sent something, or was asked.
    var heard = Date()
    var failure: Error?
    var continuation: CheckedContinuation<ModelReply, Error>?
    var task: URLSessionDataTask?
    let lock = NSLock()

    init(onlyWords: Bool = false, onDelta: @escaping (ModelDelta) -> Void) { assembler = StreamAssembler(onlyWords: onlyWords); self.onDelta = onDelta }

    func run(_ request: URLRequest) async throws -> ModelReply {
        // One URLSession for every model request (its connection to the server is kept), with each task's events
        // routed to its own stream (harness-speed.md §9).
        let session = StreamRouter.shared.session
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<ModelReply, Error>) in
                lock.lock()
                self.continuation = continuation
                let task = session.dataTask(with: request)
                self.task = task
                heard = Date()
                lock.unlock()
                StreamRouter.shared.register(task, self)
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
        heard = Date()
        retryAfter = ((response as? HTTPURLResponse)?.value(forHTTPHeaderField: "Retry-After")).flatMap { TimeInterval($0.trimmingCharacters(in: .whitespaces)) }
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        heard = Date()
        if !assembler.received, errorBody.count < 4000 { errorBody.append(data) }
        guard status == 200 else { return }
        buffer.append(data)
        // Lines are read with an index and the consumed part removed once, not shifted after every line.
        var start = buffer.startIndex
        defer { if start > buffer.startIndex { buffer.removeSubrange(buffer.startIndex..<start) } }
        while start < buffer.endIndex, let newline = buffer[start...].firstIndex(of: 0x0A) {
            let line = buffer[start..<newline]
            start = buffer.index(after: newline)
            do { try take(line) } catch { failure = error; dataTask.cancel(); return }
        }
    }

    /// Takes in one line of the stream, without its line break.
    private func take(_ line: Data) throws {
        let text = String(decoding: line, as: UTF8.self).trimmingCharacters(in: CharacterSet(charactersIn: "\r"))
        for delta in try assembler.deltas(line: text) { onDelta(delta) }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        lock.lock(); let pending = continuation; continuation = nil; lock.unlock()
        guard let pending else { return }
        if let failure { pending.resume(throwing: failure); return }
        let code = error.map { ($0 as NSError).code }
        if code == NSURLErrorCancelled { pending.resume(throwing: CancellationError()); return }
        do {
            // The last line may lack only its line break: the reason why the server stopped, or the end of its reply.
            if !buffer.isEmpty { try take(buffer) }
            // A reason in place of the whole reply may stand on several lines.
            if status == 200, !assembler.received, let reason = ServerWords.error(on: String(decoding: errorBody, as: UTF8.self)) { throw reason }
        } catch let cut as MasonError where cut.incomplete {
            // It stopped in the middle, which is said below.
        } catch { pending.resume(throwing: error); return }
        // A reply that has said it is over is whole, however the connection ended.
        if let error, !assembler.ended {
            // Silence is not a dropped connection: asking again would only wait as long once more.
            if code == NSURLErrorTimedOut, Date().timeIntervalSince(heard) >= OpenAIClient.silence * 0.9 {
                let minutes = max(1, Int((OpenAIClient.silence / 60).rounded()))
                pending.resume(throwing: MasonError.unavailable("The model server sent nothing for \(minutes) minute\(minutes == 1 ? "" : "s"), so Mason stopped waiting. Partial output is incomplete."))
                return
            }
            var failed = MasonError.unavailable("The model server did not answer: \(error.localizedDescription)")
            // A connection that was there and went away, as opposed to no server at all.
            failed.connectionLost = [NSURLErrorNetworkConnectionLost, NSURLErrorTimedOut].contains(code) || (status == 200 && assembler.received)
            pending.resume(throwing: failed)
            return
        }
        // An answer that points to another computer isn't followed; it is the answer.
        if status == 0 { status = (task.response as? HTTPURLResponse)?.statusCode ?? 0 }
        guard status == 200 else {
            let answer = String(decoding: errorBody, as: UTF8.self), said = ServerWords.of(answer)
            var failed = MasonError.http(status, "The model server returned HTTP \(status)." + (said.isEmpty ? "" : " " + said))
            failed.answer = answer
            failed.retryAfter = retryAfter
            pending.resume(throwing: failed)
            return
        }
        if assembler.received, !assembler.ended {
            var cut = MasonError.unavailable("The model server's reply stopped before it ended.")
            cut.incomplete = true
            pending.resume(throwing: cut)
            return
        }
        do { try assembler.callFinished() } catch { pending.resume(throwing: error); return }
        assembler.flushDeltas().forEach(onDelta)
        pending.resume(returning: assembler.finish())
    }
}
