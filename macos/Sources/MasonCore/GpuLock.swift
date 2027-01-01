import Foundation

/// Who is asking for the GPU. The run the user is watching goes first: a background run waits while a foreground
/// request is queued.
public enum GpuPriority: Sendable { case foreground, background }

/// One GPU, shared by every Mason process of this profile: the app, the command line, background runs and helpers.
/// A model request holds `<profile>/inference/gpu0.lock` (an OS file lock, released by the system when a process
/// ends) only while it runs, so requests take turns instead of overloading the server. The same file as Windows.
public enum GpuLock {
    private static let settings = NSLock()
    private static var processPriority: GpuPriority = .foreground
    private static var processWait: ((Bool) -> Void)?

    /// What this process's model requests are. A background worker sets `.background` when it starts.
    public static var priority: GpuPriority {
        get { settings.lock(); defer { settings.unlock() }; return processPriority }
        set { settings.lock(); processPriority = newValue; settings.unlock() }
    }
    /// Told true when a request of this process starts waiting for the GPU, and false when it gets it.
    public static var onWait: ((Bool) -> Void)? {
        get { settings.lock(); defer { settings.unlock() }; return processWait }
        set { settings.lock(); processWait = newValue; settings.unlock() }
    }

    public static let waitingWords = "Waiting for the GPU"

    static func folder(_ home: URL) -> URL { home.appendingPathComponent("inference") }
    public static func file(_ home: URL) -> URL { folder(home).appendingPathComponent("gpu0.lock") }
    static func queue(_ home: URL) -> URL { folder(home).appendingPathComponent("gpu0.waiting") }

    /// A held turn. Releasing it lets the next request run.
    public final class Turn: @unchecked Sendable {
        private var descriptor: Int32
        private let lock = NSLock()
        init(_ descriptor: Int32) { self.descriptor = descriptor }
        public func release() {
            lock.lock(); defer { lock.unlock() }
            guard descriptor >= 0 else { return }
            _ = flock(descriptor, LOCK_UN)
            close(descriptor)
            descriptor = -1
        }
        deinit { release() }
    }

    /// True while a foreground request of a process that is still running waits for the GPU.
    static func foregroundWaiting(_ home: URL) -> Bool {
        let place = queue(home)
        for name in (try? FileManager.default.contentsOfDirectory(atPath: place.path)) ?? [] {
            guard let pid = Int32(name.split(separator: "-").first ?? "") else { continue }
            if kill(pid, 0) == 0 || errno == EPERM { return true }
            // The process that queued it has gone: its mark no longer counts.
            try? FileManager.default.removeItem(at: place.appendingPathComponent(name))
        }
        return false
    }

    /// Waits for the GPU and holds it. A background request also waits while a foreground one is queued.
    /// When the lock file cannot be opened, the request runs without it rather than not at all.
    public static func acquire(home: URL = DataHome.url, priority: GpuPriority? = nil, onWait: ((Bool) -> Void)? = nil) async throws -> Turn {
        let priority = priority ?? self.priority
        let told = onWait ?? self.onWait
        try? FileManager.default.createDirectory(at: queue(home), withIntermediateDirectories: true)
        let descriptor = open(file(home).path, O_RDWR | O_CREAT | O_CLOEXEC, 0o644)
        guard descriptor >= 0 else { return Turn(-1) }
        var mark: URL?
        if priority == .foreground {
            mark = queue(home).appendingPathComponent("\(getpid())-\(UUID().uuidString.prefix(8))")
            _ = FileManager.default.createFile(atPath: mark!.path, contents: nil)
        }
        defer { if let mark { try? FileManager.default.removeItem(at: mark) } }
        var waited = false
        while true {
            if Task.isCancelled { close(descriptor); throw CancellationError() }
            if !(priority == .background && foregroundWaiting(home)), flock(descriptor, LOCK_EX | LOCK_NB) == 0 { break }
            if !waited { waited = true; told?(true) }
            try? await Task.sleep(nanoseconds: 40_000_000)
        }
        if waited { told?(false) }
        return Turn(descriptor)
    }

    /// Runs `body` while holding the GPU.
    public static func withTurn<T>(home: URL = DataHome.url, priority: GpuPriority? = nil, onWait: ((Bool) -> Void)? = nil, _ body: () async throws -> T) async throws -> T {
        let turn = try await acquire(home: home, priority: priority, onWait: onWait)
        defer { turn.release() }
        return try await body()
    }
}

/// A model whose every request takes its turn on the GPU first. OpenAIClient does this itself; this wraps any other.
public final class GpuTurns: ChatModel {
    let base: ChatModel
    let home: URL
    let priority: GpuPriority
    let onWait: ((Bool) -> Void)?
    public var name: String { base.name }
    public init(_ base: ChatModel, home: URL, priority: GpuPriority, onWait: ((Bool) -> Void)? = nil) {
        self.base = base; self.home = home; self.priority = priority; self.onWait = onWait
    }
    public func contextWindow() async -> Int? { await base.contextWindow() }
    public func keepsThinking() async -> Bool { await base.keepsThinking() }
    public func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
        try await GpuLock.withTurn(home: home, priority: priority, onWait: onWait) { try await base.complete(messages: messages, tools: tools, onText: onText) }
    }
    public func stream(messages: [ChatMessage], tools: [ToolSpec], onDelta: @escaping (ModelDelta) -> Void) async throws -> ModelReply {
        try await GpuLock.withTurn(home: home, priority: priority, onWait: onWait) { try await base.stream(messages: messages, tools: tools, onDelta: onDelta) }
    }
}
