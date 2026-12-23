import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// PATH as the person's own terminal has it (docs/design/review-fixes.md §25). An app opened from Finder, and a program
/// started by launchd or cron, is given the system's folders only, so npm, node, brew and gh would not be found in it.
/// Their login shell is asked once, on another thread; without an answer in five seconds the usual folders are added.
public final class LoginPath: @unchecked Sendable {
    public internal(set) static var shared = LoginPath()

    /// Where programs are usually installed on a Mac, for when the shell gives no answer.
    static let usual = ["/opt/homebrew/bin", "/usr/local/bin"]

    /// PATH as this program was started with it.
    private let given: String
    private let shells: [String]
    private let limit: TimeInterval
    /// Started from a terminal: PATH is the person's own already, and their shell must not be given that terminal.
    private let hasTerminal: Bool
    private let condition = NSCondition()
    private var asked = false
    private var answer: String?

    init(given: String = ProcessInfo.processInfo.environment["PATH"] ?? "", shells: [String]? = nil, limit: TimeInterval = 5, hasTerminal: Bool? = nil) {
        self.given = given; self.limit = limit
        self.shells = shells ?? LoginPath.loginShells()
        self.hasTerminal = hasTerminal ?? LoginPath.terminalIsThere()
    }

    /// The app calls this when it starts, so the answer is there before the first command. `mason` asks when it first
    /// needs PATH, and only when it was given no more than the system's own folders.
    public func read(anyway: Bool = false) {
        condition.lock(); defer { condition.unlock() }
        guard !asked else { return }
        asked = true
        guard !hasTerminal, anyway || LoginPath.systemOnly(given) else { answer = given; return }
        Thread.detachNewThread { [self] in
            let deadline = Date().addingTimeInterval(limit)
            // One answer is enough, and each shell is started once: its start-up files may take most of the time there is.
            var found: String?
            for shell in shells where found == nil { found = LoginPath.ask(shell, until: deadline) }
            condition.lock(); answer = LoginPath.merge(found, given: given); condition.broadcast(); condition.unlock()
        }
    }

    /// PATH for finding a program. While the shell is being asked this waits for it, but never on the main thread:
    /// there the usual folders do until the answer is in.
    public var path: String {
        read()
        condition.lock(); defer { condition.unlock() }
        let latest = Date().addingTimeInterval(limit + 1)
        while answer == nil, !Thread.isMainThread, condition.wait(until: latest) {}
        return answer ?? LoginPath.merge(nil, given: given)
    }
    var folders: [String] { path.split(separator: ":").map(String.init) }

    /// The environment for a program Mason starts: this program's own, with that PATH.
    var environment: [String: String] { ProcessInfo.processInfo.environment.merging(["PATH": path]) { $1 } }
    /// The same, without holding a thread of the caller's while the shell is asked.
    func readyEnvironment() async -> [String: String] {
        await withCheckedContinuation { continuation in DispatchQueue.global().async { continuation.resume(returning: self.environment) } }
    }

    // MARK: the pieces

    /// The shell's folders in its order, so a command finds the same program as in the terminal, then what this program
    /// had besides. Without an answer: what it had, then the usual folders.
    static func merge(_ found: String?, given: String) -> String {
        var seen = Set<String>()
        let all = found.map { $0 + ":" + given } ?? ([given] + usual).joined(separator: ":")
        return all.split(separator: ":").map(String.init).filter { seen.insert($0).inserted }.joined(separator: ":")
    }

    /// True for a PATH of only the system's own folders, as the system itself names them.
    static func systemOnly(_ path: String) -> Bool {
        var name = [CChar](repeating: 0, count: 1024)
        let length = confstr(Int32(_CS_PATH), &name, name.count)
        let system = Set((length > 0 && length <= name.count ? String(cString: name) : "/usr/bin:/bin").split(separator: ":"))
        return path.split(separator: ":").allSatisfy(system.contains)
    }

    /// The account's login shell, then $SHELL when that is another one.
    private static func loginShells() -> [String] {
        let account = getpwuid(getuid())?.pointee.pw_shell.map { String(cString: $0) }
        var seen = Set<String>()
        return [account, ProcessInfo.processInfo.environment["SHELL"]].compactMap { $0 }.filter { FileManager.default.isExecutableFile(atPath: $0) && seen.insert($0).inserted }
    }

    private static func terminalIsThere() -> Bool {
        let terminal = open("/dev/tty", O_RDWR | O_CLOEXEC)
        if terminal >= 0 { close(terminal) }
        return terminal >= 0
    }

    private final class Said: @unchecked Sendable {
        private let lock = NSLock()
        private var data = Data()
        /// Only the end is kept: a start-up file may print without an end.
        func add(_ more: Data) { lock.lock(); data.append(more); if data.count > 1 << 20 { data = Data(data.suffix(1 << 18)) }; lock.unlock() }
        var text: String { lock.lock(); defer { lock.unlock() }; return String(decoding: data, as: UTF8.self) }
    }

    /// PATH in a login shell. The shell's start-up files may print, ask or hang: the value stands between two marks,
    /// there is nothing to read an answer from, and past the deadline the shell and what it started are ended. A shell
    /// whose files hand an interactive one over to another program is asked once more without that.
    static func ask(_ shell: String, until deadline: Date) -> String? {
        for options in [["-l", "-i", "-c"], ["-l", "-c"]] where Date() < deadline {
            let mark = "mason-" + UUID().uuidString
            let process = Process(), output = Pipe()
            process.executableURL = URL(fileURLWithPath: shell)
            process.arguments = options + ["/bin/echo \(mark); /usr/bin/printenv PATH; /bin/echo \(mark)"]
            process.currentDirectoryURL = URL(fileURLWithPath: NSHomeDirectory())
            process.standardInput = FileHandle.nullDevice; process.standardOutput = output; process.standardError = FileHandle.nullDevice
            guard (try? process.run()) != nil else { return nil }
            let said = Said(), reader = OutputReader(output) { said.add($0) }
            defer { Task { await reader.finish(within: 0) } }
            // Whatever it still does by then, also after its answer.
            DispatchQueue.global().asyncAfter(deadline: .now() + deadline.timeIntervalSinceNow) {
                guard process.isRunning else { return }
                ProcessTree(root: process.processIdentifier).killAll()
                kill(process.processIdentifier, SIGKILL)
            }
            var ended: Date?
            while Date() < deadline {
                if let path = value(in: said.text, between: mark) { return path }
                if let ended, Date().timeIntervalSince(ended) > 0.3 { break }
                if ended == nil, !ProcessTree.running(process.processIdentifier) { ended = Date() }
                Thread.sleep(forTimeInterval: 0.02)
            }
        }
        return nil
    }

    static func value(in text: String, between mark: String) -> String? {
        let parts = text.components(separatedBy: mark)
        guard parts.count > 2 else { return nil }
        return parts.dropFirst().dropLast().map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.last { $0.hasPrefix("/") && !$0.contains("\n") }
    }
}
