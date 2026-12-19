import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// The title-bar model chip (updates-models.md, D): what the model is doing, in the words every platform uses.
public enum ModelChipState: Equatable {
    /// No model is in use.
    case none
    /// Loading; percent from the server log when it says, else nil.
    case loading(model: String, percent: Int?)
    case warmingUp(model: String)
    /// Ready: `source` is "local" for a model on this computer, else the connection's name.
    case ready(model: String, source: String)
    case failed(model: String, reason: String)

    public enum Dot: Equatable { case none, accentRing, amber, green, red }

    public var dot: Dot {
        switch self {
        case .none: return .none
        case .loading: return .accentRing
        case .warmingUp: return .amber
        case .ready: return .green
        case .failed: return .red
        }
    }

    public var text: String {
        switch self {
        case .none: return "No model running"
        case .loading(let model, let percent): return "Loading \(model)" + (percent.map { " · \($0)%" } ?? "")
        case .warmingUp(let model): return "Warming up \(model)"
        case .ready(let model, let source): return "\(model) · \(source)"
        case .failed(let model, _): return "Couldn't load \(model)"
        }
    }

    /// The reason `Why?` opens, when the load failed.
    public var reason: String? { if case .failed(_, let reason) = self { return reason }; return nil }
    public static let why = "Why?"
    /// The composer's line while a model loads, and what a held message waits for.
    public static let holdLine = "Your message will send when the model is ready."

    /// True while a model is on its way: a message sent now is held.
    public var isLoading: Bool {
        switch self {
        case .loading, .warmingUp: return true
        default: return false
        }
    }
}

/// Whether the composer may send, in Coding and in Chat (small-model-harness.md §7, "No model, no send").
public enum ComposerGate: Equatable {
    /// A model is in use, or the choice is a server the user runs (Mason cannot tell whether it is up).
    case ready
    /// A model is loading or warming up: a message sent now is held.
    case loading
    /// The chosen model is one Mason runs and it is stopped; `model` is its name and `path` its file.
    case stopped(model: String, path: String)
    /// Mason ran the chosen model but cannot find its file any more.
    case stoppedUnknown
    /// No model is chosen.
    case none

    public static let stoppedLine = "No model is running."
    public static let noneLine = "Choose a model to start."
    public static let openModels = "Open Models"
    public static func load(_ name: String) -> String { "Load \(name)" }

    /// Send is disabled; typing still works and the draft is kept.
    public var blocksSend: Bool {
        switch self {
        case .ready, .loading: return false
        case .stopped, .stoppedUnknown, .none: return true
        }
    }

    /// The line above the message box, when one shows.
    public var line: String? {
        switch self {
        case .ready, .loading: return nil
        case .stopped, .stoppedUnknown: return ComposerGate.stoppedLine
        case .none: return ComposerGate.noneLine
        }
    }

    /// Works out the gate.
    /// - chip: the title-bar chip; loading or warming up wins.
    /// - endpointInUse: a model endpoint is in use now.
    /// - scanned: the first look for servers and model files has finished; before it nothing is gated.
    /// - lastEndpoint: the endpoint used last (Preferences); a server the user runs is never gated.
    /// - lastModelPath: the model file Mason started last (Preferences).
    /// - failedPath: the model file whose load just failed, which is what the user chose.
    /// - names: the startable model files on this computer, path to name.
    public static func decide(chip: ModelChipState, endpointInUse: Bool, scanned: Bool, lastEndpoint: ModelEndpoint?,
                              lastModelPath: String?, failedPath: String?, names: [String: String]) -> ComposerGate {
        if chip.isLoading { return .loading }
        if endpointInUse || !scanned { return .ready }
        func known(_ path: String) -> ComposerGate { names[path].map { .stopped(model: $0, path: path) } ?? .stoppedUnknown }
        if let failedPath { return known(failedPath) }
        if let lastEndpoint, !ModelServer.isOwn(lastEndpoint) { return .ready }
        if let lastModelPath { return known(lastModelPath) }
        return lastEndpoint == nil ? .none : .stoppedUnknown
    }
}

/// "Loaded" means ready: the server lists the model, its /health says ok, and it has answered a real reply.
public enum ModelReadiness {
    public static let warmUpPrompt = "Reply with OK."
    public static let timedOut = "The model did not get ready in time."
    /// How long chat and agent requests keep retrying a server that answers 503 while it loads.
    public static let loadingRetry: TimeInterval = 120

    /// One HTTP exchange that can be cancelled: the status and body, or nil when nothing answered in time.
    static func exchange(_ request: URLRequest) async -> (status: Int, body: Data)? {
        let box = TaskBox()
        return await withTaskCancellationHandler {
            await withCheckedContinuation { (continuation: CheckedContinuation<(status: Int, body: Data)?, Never>) in
                let task = URLSession.shared.dataTask(with: request) { data, response, _ in
                    guard let http = response as? HTTPURLResponse else { continuation.resume(returning: nil); return }
                    continuation.resume(returning: (http.statusCode, data ?? Data()))
                }
                box.set(task)
                if Task.isCancelled { task.cancel() }
                task.resume()
            }
        } onCancel: { box.cancel() }
    }

    final class TaskBox: @unchecked Sendable {
        private let lock = NSLock()
        private var task: URLSessionTask?
        private var cancelled = false
        func set(_ task: URLSessionTask) { lock.lock(); self.task = task; let now = cancelled; lock.unlock(); if now { task.cancel() } }
        func cancel() { lock.lock(); cancelled = true; let running = task; lock.unlock(); running?.cancel() }
    }

    static func request(_ endpoint: ModelEndpoint, _ path: String, timeout: TimeInterval) -> URLRequest? {
        guard let base = try? ModelEndpoint.validated(endpoint.url) else { return nil }
        var request = URLRequest(url: base.appendingPathComponent(path))
        request.timeoutInterval = timeout
        if let bearer = endpoint.bearer(for: request.url) { request.setValue(bearer, forHTTPHeaderField: "Authorization") }
        return request
    }

    public enum Health: Equatable { case ok, loading, absent, noAnswer }

    /// How often a starting server is asked whether it is ready (harness-speed.md §9).
    public static let pollInterval: TimeInterval = 0.075

    /// GET /health: 200 is ok, 503 is still loading, 404 is an older build or another server (go on).
    public static func health(_ endpoint: ModelEndpoint, timeout: TimeInterval = 2) async -> Health {
        guard let request = request(endpoint, "health", timeout: timeout), let answer = await exchange(request) else { return .noAnswer }
        switch answer.status {
        case 200: return .ok
        case 503: return .loading
        default: return .absent
        }
    }

    public enum WarmUp: Equatable { case answered, loading, noAnswer, failed(String) }

    /// One short chat completion: `Reply with OK.` with max_tokens 8.
    public static func warmUp(_ endpoint: ModelEndpoint, timeout: TimeInterval = 60) async -> WarmUp {
        guard var request = request(endpoint, "v1/chat/completions", timeout: timeout) else { return .failed("The model's address is not on this computer.") }
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        let body: [String: Any] = ["model": endpoint.model, "stream": false, "max_tokens": 8, "messages": [["role": "user", "content": warmUpPrompt]]]
        request.httpBody = try? JSONSerialization.data(withJSONObject: body)
        request.setValue("test", forHTTPHeaderField: ModelPurpose.header)
        guard let answer = await exchange(request) else { return .noAnswer }
        switch answer.status {
        case 200: return .answered
        case 503: return .loading
        default:
            let detail = String(decoding: answer.body.prefix(400), as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            return .failed("The model did not answer a test reply (HTTP \(answer.status))." + (detail.isEmpty ? "" : " " + detail))
        }
    }

    /// The steps after the server is up, as `ModelServer.start` reports them.
    /// 1. Wait until /v1/models lists the alias (skipped when `listed` is already true).
    /// 2. Poll /health until 200 (503 = loading; 404 = older build, go on).
    /// 3. Warm up with one short reply, retrying on 503 or no answer.
    /// It stops at the deadline, on cancellation, or when `stopped` says why the server went away.
    public static func wait(_ endpoint: ModelEndpoint, deadline: Date, listed: Bool = false, warm: Bool = true, interval: TimeInterval = 0.5,
                            stopped: () -> String? = { nil }, stage: (ModelStartStage) -> Void = { _ in }, tick: () -> Void = {}) async throws {
        func pause() async throws {
            try await Task.sleep(nanoseconds: UInt64(interval * 1_000_000_000))
            if Task.isCancelled { throw CancellationError() }
        }
        func guardAlive() throws {
            if Task.isCancelled { throw CancellationError() }
            if let why = stopped() { throw MasonError(why) }
            if Date() >= deadline { throw MasonError(timedOut) }
        }
        if !listed {
            while true {
                try guardAlive()
                if let names = await OpenAIClient.models(at: endpoint.url, key: endpoint.key, timeout: 1), names.contains(endpoint.model) { break }
                tick()
                try await pause()
            }
        }
        stage(.check)
        while true {
            try guardAlive()
            let answer = await health(endpoint)
            if answer == .ok || answer == .absent { break }
            tick()
            try await pause()
        }
        // A server Mason adopted (already running, already answering) needs no warm-up reply.
        guard warm else { return }
        stage(.warmUp)
        var failures = 0
        while true {
            try guardAlive()
            let left = deadline.timeIntervalSinceNow
            switch await warmUp(endpoint, timeout: max(1, min(120, left))) {
            case .answered: return
            case .loading, .noAnswer: break
            case .failed(let why):
                failures += 1
                if failures >= 3 { throw MasonError(why) }
            }
            tick()
            try await pause()
        }
    }

    /// The load percent in a server log line, when it shows one ("… 62%" or "progress = 0.62").
    public static func percent(_ line: String) -> Int? {
        if let range = line.range(of: #"(\d{1,3})(\.\d+)?\s?%"#, options: .regularExpression) {
            let digits = line[range].prefix { $0.isNumber }
            if let value = Int(digits), value <= 100 { return value }
        }
        if let range = line.range(of: #"progress\s*[=:]\s*0?\.\d+"#, options: .regularExpression) {
            let number = line[range].drop { !$0.isNumber && $0 != "." }
            if let value = Double(number), value >= 0, value <= 1 { return Int((value * 100).rounded()) }
        }
        return nil
    }

    /// Why a llama-server that stopped while loading did so, in plain words: an architecture or a weight type this build
    /// does not know, not enough memory (with what it needs and what is free when known), or llama.cpp's last line.
    public static func failure(log: String, managed: Bool, neededBytes: Int64?, freeBytes: Int64?) -> Error {
        if let architecture = RuntimeGate.unknownArchitecture(in: log) { return RuntimeTooOld(architecture: architecture, managed: managed) }
        if let weightType = RuntimeGate.unknownWeightType(in: log) { return RuntimeTooOld(weightType: weightType, managed: managed) }
        let lower = log.lowercased()
        if ["out of memory", "failed to allocate", "insufficient memory", "outofmemory", "unable to allocate", "cudamalloc failed", "not enough memory"].contains(where: lower.contains) {
            if let neededBytes, let freeBytes, neededBytes > 0, freeBytes > 0 {
                return MasonError("Not enough GPU memory: needs \(gigabytes(neededBytes)) GB, \(gigabytes(freeBytes)) GB free")
            }
            return MasonError("Not enough GPU memory to load this model.")
        }
        let last = log.split(whereSeparator: \.isNewline).map { $0.trimmingCharacters(in: .whitespaces) }.last { !$0.isEmpty } ?? "no output"
        return MasonError("llama.cpp stopped while loading: \(last.count > 200 ? String(last.prefix(199)) + "…" : last)")
    }

    static func gigabytes(_ bytes: Int64) -> Int { max(1, Int((Double(bytes) / 1_073_741_824).rounded())) }
}

/// Ports on this computer.
public enum Ports {
    /// True when nothing holds 127.0.0.1:`port`: it can be bound now. Unlike asking it for /v1/models, this also
    /// counts a listener that is not an OpenAI server.
    public static func canBind(_ port: Int) -> Bool {
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        guard descriptor >= 0 else { return false }
        defer { close(descriptor) }
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = in_port_t(UInt16(port).bigEndian)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        return withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } } == 0
    }
}
