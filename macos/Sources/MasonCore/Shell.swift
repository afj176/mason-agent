import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

public struct CommandResult: Equatable {
    public let exitCode: Int32
    public let output: String
    public let truncated: Bool
    public let timedOut: Bool
    /// What the sandbox refused during the run, read from its violation log (docs/design/sandbox.md §2). Filled only
    /// for a sandboxed command that failed.
    public var denials: [SandboxDenial] = []
    /// Whether the sandbox's violation log was read for this run, so `denials` is the whole story (agent-loop.md §13).
    public var logged = false
    /// The port of Mason's relay when the command was given it as its proxy (sandbox.md §7).
    public var relay: Int? = nil
}

/// What one sandboxed run may do (docs/design/sandbox.md): the folders it writes, what it may not read, its network.
public struct SandboxPolicy {
    public var workspace: String
    public var scratch: String
    /// The per-user temporary folder and the user cache root (§1).
    public var temporary: String?
    public var caches: String?
    /// The project's own writable roots (§1).
    public var writable: [String] = []
    /// The project's own hidden paths, besides the credential locations (§4).
    public var unreadable: [String] = []
    /// Settings › Block reading outside the project (§4).
    public var blockHomeReads = false
    public var home: String = SandboxPaths.home
    /// Mason's own data folder, hidden from commands except the language servers it installed (§4).
    public var data: String? = DataHome.url.path
    /// The port of Mason's network relay: the one remote a command may connect to (§7).
    public var relay: Int?
    /// Local servers (§7): commands may listen on this computer and reach each other there.
    public var localServers = false
    /// The per-run message the deny rules carry, so the run can read its own refusals from the log (§2).
    public var tag = "mason-run"

    public init(workspace: String, scratch: String, temporary: String? = nil, caches: String? = nil, relay: Int? = nil, tag: String = "mason-run") {
        self.workspace = workspace; self.scratch = scratch; self.temporary = temporary; self.caches = caches; self.relay = relay; self.tag = tag
    }

    /// Takes over what the user chose for the project and for this computer. The folder with those choices is hidden from
    /// the run, and so is the one its session is kept in: `mason exec` has one of its own. A background run works in a copy
    /// of `project`, which holds the same files, so what is hidden in the project is hidden in the copy too.
    mutating func take(_ choices: ProjectSandbox, of project: String? = nil, home: URL, journal: URL? = nil) {
        let project = project ?? workspace
        writable = choices.writable.map { SandboxPaths.absolute($0, in: project) }
        unreadable = choices.unreadable.map { SandboxPaths.absolute($0, in: project) }
        if realPath(project) != workspace { unreadable += unreadable.compactMap { SandboxPaths.copied($0, of: project, to: workspace) } }
        localServers = choices.localServers
        blockHomeReads = SandboxSettings.blockHomeReads(home: home)
        data = realPath(home.path)
        if let journal, realPath(journal.path) != data { unreadable.append(realPath(journal.path)) }
    }

    /// Every folder the run may write.
    public var roots: [String] {
        var all = [workspace, scratch]
        for extra in [temporary, caches] { if let extra { all.append(extra) } }
        for root in writable where !all.contains(root) { all.append(root) }
        return all
    }
}

/// The macOS sandbox profile for Auto. Rules are read in order and the last one that matches wins, so each denial
/// follows the allowance it narrows. Every deny carries the run's tag, so its refusals can be found in the log.
public enum SandboxProfile {
    /// The program that applies it. Tests put another one here, which only shows what it was given.
    public internal(set) static var tool = "/usr/bin/sandbox-exec"

    static func quoted(_ path: String) -> String {
        "\"" + path.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"") + "\""
    }

    /// A path, and what is in it, as an expression that takes its last name in any mix of capitals. The sandbox's
    /// expressions can't spell every letter, as the "ë" in "/Users/zoë": any other piece of a name counts in its place.
    static func inAnyCase(_ path: String) -> String {
        let bytes = Array(path.utf8), slash = bytes.lastIndex(of: UInt8(ascii: "/")) ?? 0
        var expression = "^", spelled = true
        for (index, byte) in bytes.enumerated() {
            let letter = Character(UnicodeScalar(byte)), before = spelled
            spelled = byte >= 32 && byte <= 125 && letter != "\""
            if !spelled {
                if before { expression += "[^/]+" }
            } else if index > slash, letter.isLetter {
                expression += "[" + letter.lowercased() + letter.uppercased() + "]"
            } else {
                expression += "\\^.[]$()|*+?{}".contains(letter) ? "\\" + String(letter) : String(letter)
            }
        }
        return expression + "(/|$)"
    }

    /// The per-user temporary folder that macOS programs use even when TMPDIR points elsewhere (mktemp, compilers).
    public static var userTemporaryFolder: String? {
        #if os(macOS)
        var buffer = [CChar](repeating: 0, count: Int(PATH_MAX))
        guard confstr(_CS_DARWIN_USER_TEMP_DIR, &buffer, buffer.count) > 0 else { return nil }
        return realPath(String(cString: buffer))
        #else
        return nil
        #endif
    }

    /// The user cache root, ~/Library/Caches (§1).
    public static var userCaches: String? {
        #if os(macOS)
        return realPath(NSHomeDirectory() + "/Library/Caches")
        #else
        return nil
        #endif
    }

    /// The system services a build, a TLS handshake and a user lookup need (§6), after Codex's seatbelt policy and
    /// Anthropic's sandbox-runtime. Launch Services, Apple Events and launchd are not among them.
    public static let services = [
        "com.apple.system.opendirectoryd.libinfo", "com.apple.system.opendirectoryd.membership", "com.apple.PowerManagement.control",
        "com.apple.bsd.dirhelper", "com.apple.SecurityServer", "com.apple.securityd.xpc", "com.apple.cfprefsd.daemon", "com.apple.cfprefsd.agent",
        "com.apple.system.logger", "com.apple.logd", "com.apple.system.notification_center", "com.apple.fonts", "com.apple.FontObjectsServer",
    ]
    /// The services certificate checks and network configuration need, only when the run may reach the network.
    public static let networkServices = [
        "com.apple.trustd.agent", "com.apple.TrustEvaluationAgent", "com.apple.ocspd", "com.apple.networkd",
        "com.apple.SystemConfiguration.DNSConfiguration", "com.apple.SystemConfiguration.configd",
    ]
    /// Programs that hand work to something outside the sandbox: opening apps, Apple Events, launchd.
    public static let launchers = ["/usr/bin/open", "/usr/bin/osascript", "/usr/bin/osacompile", "/bin/launchctl", "/usr/bin/automator", "/usr/bin/shortcuts"]

    /// The profile from before writable roots and denial tags, for callers that know only the project and scratch.
    public static func profile(workspace: String, scratch: String, temporary: String? = nil, relay: Int? = nil) -> String {
        profile(SandboxPolicy(workspace: workspace, scratch: scratch, temporary: temporary, relay: relay))
    }

    public static func profile(_ policy: SandboxPolicy) -> String {
        let tag = " (with message \(quoted(policy.tag)))"
        let home = policy.home
        func subpaths(_ paths: [String]) -> String { paths.map { "(subpath \(quoted($0)))" }.joined(separator: " ") }
        let roots = policy.roots
        /// Folders can lie in one another several times: a hidden one in a background run's copy, which lies in Mason's
        /// hidden data. The innermost decides, so what lies in the folders just opened is hidden again, and so on.
        func narrowed(_ operation: String, in opened: [String], hidden: [String]) -> [String] {
            var last = opened, hides = true, rules: [String] = []
            while true {
                last = (hides ? hidden : roots).filter { path in last.contains { path != $0 && SandboxPaths.within(path, $0) } }
                if last.isEmpty { return rules }
                rules.append(hides ? "(deny \(operation) \(subpaths(last))\(tag))" : "(allow \(operation) \(subpaths(last)))")
                hides.toggle()
            }
        }
        var lines = [
            "(version 1)",
            "(deny default\(tag))",
            "(allow process-fork)",
            "(allow process-exec)",
            // The user's own programs load their native modules (Python user-site extensions, Node addons, build
            // scripts' libraries) from wherever they are installed (sandbox.md §1a).
            "(allow file-map-executable)",
            "(deny process-exec " + launchers.map { "(literal \(quoted($0)))" }.joined(separator: " ") + tag + ")",
            "(allow signal (target same-sandbox))",
            "(allow process-info* (target same-sandbox))",
            "(allow sysctl-read)",
            "(allow sysctl-write (sysctl-name \"kern.grade_cputype\"))",
            "(allow user-preference-read)",
            "(allow iokit-open (iokit-registry-entry-class \"RootDomainUserClient\"))",
            "(allow ipc-posix-sem)",
            "(allow ipc-posix-shm)",
            "(allow mach-lookup " + services.map { "(global-name \(quoted($0)))" }.joined(separator: " ") + ")",
            "(allow pseudo-tty)",
            "(allow file-read* file-write* file-ioctl (literal \"/dev/ptmx\"))",
            "(allow file-ioctl (literal \"/dev/null\") (literal \"/dev/tty\") (regex #\"^/dev/ttys[0-9]+$\"))",
            // Reads: everything, then the credential locations, Mason's data and the project's hidden paths (§4).
            "(allow file-read*)",
        ]
        if policy.blockHomeReads {
            lines.append("(deny file-read* (subpath \(quoted(home)))\(tag))")
            // The folders on the way to the project stay visible as names, so paths resolve.
            var above: [String] = []
            for root in roots where SandboxPaths.within(root, home) {
                var folder = (root as NSString).deletingLastPathComponent
                while SandboxPaths.within(folder, home), !above.contains(folder) { above.append(folder); folder = (folder as NSString).deletingLastPathComponent }
            }
            if !above.isEmpty { lines.append("(allow file-read-metadata " + above.map { "(literal \(quoted($0)))" }.joined(separator: " ") + ")") }
        }
        // The sandbox matches resolved paths, so each hidden path is named as given and as its real path
        // (/var is /private/var on macOS; a linked home or data folder resolves elsewhere).
        var hidden: [String] = []
        for path in SandboxPaths.credentials.map({ home + "/" + $0 }) + policy.unreadable + [policy.data].compactMap({ $0 }) {
            for spelling in [path, realPath(path)] where !hidden.contains(spelling) { hidden.append(spelling) }
        }
        lines.append("(deny file-read* " + subpaths(hidden) + tag + ")")
        // The project, its worktrees and writable roots are readable even inside a hidden folder (§4).
        lines.append("(allow file-read* " + subpaths(roots) + ")")
        // A root may hold a hidden folder (Mason's data inside the temp folder or the caches): hidden again, last match
        // wins. Only roots that lie inside a hidden folder, and the language servers Mason installed, are let back.
        lines.append("(deny file-read* " + subpaths(hidden) + tag + ")")
        var inside = roots.filter { root in hidden.contains { SandboxPaths.within(root, $0) } }
        if let data = policy.data { inside += [data, realPath(data)].map { $0 + "/language-servers" } }
        if !inside.isEmpty { lines.append("(allow file-read* " + subpaths(inside) + ")") }
        lines += narrowed("file-read*", in: inside, hidden: hidden)
        // Writes: the roots and the standard devices (§1), never a hidden folder inside a root except a root itself,
        // then the protected paths inside the project (§3).
        lines.append("(allow file-write* " + subpaths(roots) + ")")
        lines.append("(deny file-write* " + subpaths(hidden) + tag + ")")
        let writableInside = roots.filter { root in hidden.contains { SandboxPaths.within(root, $0) } }
        if !writableInside.isEmpty { lines.append("(allow file-write* " + subpaths(writableInside) + ")") }
        lines += narrowed("file-write*", in: writableInside, hidden: hidden)
        lines.append("(allow file-write* (literal \"/dev/null\") (literal \"/dev/zero\") (literal \"/dev/stdout\") (literal \"/dev/stderr\") (literal \"/dev/tty\") (regex #\"^/dev/ttys[0-9]+$\") (regex #\"^/dev/fd/[0-9]+$\"))")
        let git = SandboxGit(project: policy.workspace, data: policy.data)
        var protected = SandboxPaths.protected.map { policy.workspace + "/" + $0 }
        protected += git.files.filter { !protected.contains($0) }
        // Most Mac disks open a file under any mix of capitals, so one that isn't there can't be made under another either.
        let missing = protected.filter { !FileManager.default.fileExists(atPath: $0) }.map(inAnyCase)
        lines.append("(deny file-write* " + subpaths(protected) + missing.map { " (regex #\"\($0)\")" }.joined() + tag + ")")
        // Renaming the folder above a protected path would carry it away from its rule.
        let above = [policy.workspace + "/.git"] + git.folders.filter { $0 != policy.workspace + "/.git" }
        lines.append("(deny file-write-unlink " + above.map { "(literal \(quoted($0)))" }.joined(separator: " ") + tag + ")")
        // A hard link to a file outside the roots would let a write inside the project change it (§6); so would one
        // to a protected or hidden file.
        lines.append("(deny file-link (require-not (require-any " + subpaths(roots) + "))\(tag))")
        lines.append("(deny file-link " + subpaths(protected + hidden) + tag + ")")
        // No opening apps, no Apple Events (§6).
        lines.append("(deny appleevent-send\(tag))")
        lines.append("(deny lsopen\(tag))")
        // Network (§7): nothing, except Unix sockets in the run's own folders, the relay, and local servers if allowed.
        lines.append("(deny network*\(tag))")
        lines.append("(allow system-socket (socket-domain AF_UNIX))")
        let sockets = [policy.scratch] + [policy.temporary].compactMap { $0 }
        lines.append("(allow network-bind (local unix-socket " + subpaths(sockets) + "))")
        lines.append("(allow network-outbound (remote unix-socket " + subpaths(sockets) + "))")
        if policy.relay != nil || policy.localServers {
            lines.append("(allow system-socket (require-all (socket-domain AF_SYSTEM) (socket-protocol 2)))")
            lines.append("(allow mach-lookup " + networkServices.map { "(global-name \(quoted($0)))" }.joined(separator: " ") + ")")
        }
        if policy.localServers {
            lines.append("(allow network-bind (local ip \"*:*\"))")
            lines.append("(allow network-inbound (local ip \"*:*\"))")
            lines.append("(allow network-outbound (remote ip \"localhost:*\"))")
        }
        if let relay = policy.relay { lines.append("(allow network-outbound (remote tcp \"localhost:\(relay)\"))") }
        return lines.joined(separator: "\n")
    }
}

public enum Shell {
    public static let outputLimit = 64 * 1024

    /// The user's shell for commands: zsh on macOS, bash elsewhere.
    public static var path: String {
        for candidate in ["/bin/zsh", "/bin/bash", "/usr/bin/bash", "/bin/sh"] where FileManager.default.isExecutableFile(atPath: candidate) {
            #if !os(macOS)
            if candidate == "/bin/zsh" { continue }
            #endif
            return candidate
        }
        return "/bin/sh"
    }

    public static var sandboxAvailable: Bool { FileManager.default.isExecutableFile(atPath: SandboxProfile.tool) }

    /// The command runs in its own process group under a small wrapper. Removing the run file makes the wrapper stop
    /// the whole group with SIGKILL, so a stop also ends programs the command started, and it cannot be blocked by an
    /// inherited signal mask. The wrapper also stops the group if Mason itself goes away.
    /// Inside the sandbox the wrapper may not signal Mason, so only "no such process" counts as Mason being gone.
    /// The wrapper silences its own messages (job-control notices) so only the command's output is returned.
    /// When the command has ended, what it left running in its group has half a second for its last output and is then
    /// ended too, so nothing keeps the output open (docs/design/review-fixes.md §25).
    /// Its fourth argument, when set, is the process-count limit for the whole tree (docs/design/sandbox.md §8).
    static let wrapper = """
        set -m
        exec 3>&1 4>&2 2>/dev/null 5<&0
        if [ -n "$4" ]; then ulimit -u "$4"; fi
        "$1" -c "$2" <&5 >&3 2>&4 3>&- 4>&- 5<&- &
        child=$!
        exec 5<&-
        ( while kill -0 $child 2>/dev/null; do gone=; case "$(LC_ALL=C kill -0 $PPID 2>&1)" in *"No such process"*) gone=1;; esac; if [ ! -e "$3" ] || [ -n "$gone" ]; then kill -9 -$child 2>/dev/null; break; fi; /bin/sleep 0.2; done ) >/dev/null 2>&1 3>&- 4>&- &
        wait $child
        code=$?
        for moment in 1 2 3 4 5; do kill -0 -$child || exit $code; /bin/sleep 0.1; done
        kill -9 -$child
        exit $code
        """

    /// One argument as the shell reads it literally: nothing inside is expanded or interpreted.
    static func quote(_ argument: String) -> String { "'" + argument.replacingOccurrences(of: "'", with: "'\\''") + "'" }

    /// `onOutput` receives the command's output as it arrives, for a caller that wants to show it before the command ends.
    /// `input` becomes the command's standard input; without it the command reads nothing. It is closed here once the command has it.
    /// `network`, for a sandboxed command, is the relay it may reach hosts through; without it the sandbox has no network.
    /// `folder`, when given, is where the command starts (a folder inside the project); otherwise the project root.
    /// `project` is the project whose sandbox choices apply (a worktree's project, say); the workspace's own folder
    /// otherwise. `home` is Mason's data folder those choices are kept in, and `journal` the folder the session is kept in.
    public static func run(_ command: String, in workspace: Workspace, sandboxed: Bool, timeout: TimeInterval = 120, folder: URL? = nil, input: FileHandle? = nil, network: NetworkRelay? = nil,
                           project: String? = nil, home: URL? = nil, journal: URL? = nil, onOutput: (@Sendable (Data) -> Void)? = nil) async throws -> CommandResult {
        defer { try? input?.close() }
        guard !command.isEmpty, command.utf8.count <= 8000, !command.contains("\0") else { throw MasonError("Use a shell command of 1–8,000 characters.") }
        if sandboxed, !sandboxAvailable { throw MasonError("The macOS sandbox is unavailable, so Auto cannot run commands here. No unrestricted fallback was run.") }
        let scratch = FileManager.default.temporaryDirectory.appendingPathComponent("mason-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: scratch) }
        let runFile = scratch.appendingPathComponent("running")
        _ = FileManager.default.createFile(atPath: runFile.path, contents: nil)
        let bash = FileManager.default.isExecutableFile(atPath: "/bin/bash") ? "/bin/bash" : "/bin/sh"
        let wrapped = [bash, "-c", wrapper, "mason-command", path, command, runFile.path, ProcessLimit.value().map(String.init) ?? ""]
        let process = Process()
        // The PATH of the person's own terminal, so a command finds here what it finds there.
        let own = await LoginPath.shared.readyEnvironment()
        var log: SandboxLog?
        if sandboxed {
            let dataHome = home ?? DataHome.url
            // Without them Mason doesn't know what is hidden from this project's commands, so none of them runs.
            if let problem = SandboxSettings.problem(home: dataHome) { throw MasonError(problem) }
            let project = project ?? workspace.project, choices = SandboxSettings.project(home: dataHome, workspace: project)
            let tag = "mason-" + UUID().uuidString.prefix(12).lowercased()
            var policy = SandboxPolicy(workspace: realPath(workspace.root.path), scratch: realPath(scratch.path), temporary: SandboxProfile.userTemporaryFolder,
                                       caches: SandboxProfile.userCaches, relay: network?.port, tag: tag)
            policy.take(choices, of: project, home: dataHome, journal: journal)
            process.executableURL = URL(fileURLWithPath: SandboxProfile.tool)
            process.arguments = ["-p", SandboxProfile.profile(policy)] + wrapped
            process.environment = environment(own, passing: choices.environment, scratch: scratch.path, network: network, localServers: choices.localServers)
            if SandboxLog.available { log = SandboxLog(tag: tag) }
        } else {
            process.executableURL = URL(fileURLWithPath: bash)
            process.arguments = Array(wrapped.dropFirst())
            process.environment = own
        }
        process.currentDirectoryURL = folder ?? workspace.root
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = pipe
        process.standardInput = input ?? FileHandle.nullDevice

        let collected = OutputBuffer(limit: outputLimit)
        let finished = AsyncSignal()
        process.terminationHandler = { _ in finished.fire() }
        // Its questions about sites go with it.
        let reaching = network?.commandBegan(), gone: @Sendable () -> Void = { if let reaching { network?.commandEnded(reaching) } }
        defer { gone() }
        do { try process.run() } catch {
            _ = await log?.finish(failed: false)
            throw MasonError("The command could not start: \(error.localizedDescription)")
        }
        try? input?.close()
        let reader = OutputReader(pipe) { data in collected.append(data); onOutput?(data) }
        // Every process the command starts is followed, so one that left the group is still ended (§8).
        let root = process.processIdentifier, tree = ProcessTree(root: root)

        let stop: @Sendable () -> Void = {
            try? FileManager.default.removeItem(at: runFile)
            // The wrapper ends the command. Should it not be able to, all of it is ended from here: a stop always works.
            DispatchQueue.global().asyncAfter(deadline: .now() + 2) { if !finished.hasFired { tree.killAll(); kill(root, SIGKILL) } }
        }
        let began = Date(), waitedBefore = network?.waited ?? 0
        let deadline = Task {
            // The time a question about a host waits for the user is not the command's (docs/design/review-fixes.md §7).
            while !Task.isCancelled, case let left = timeout - Date().timeIntervalSince(began) + (network?.waited ?? 0) - waitedBefore, left > 0 {
                try? await Task.sleep(nanoseconds: UInt64(max(left, 0.05) * 1_000_000_000))
            }
            if !Task.isCancelled, process.isRunning { collected.markTimedOut(); stop() }
        }
        await withTaskCancellationHandler { await finished.wait() } onCancel: { stop(); gone() }
        gone()
        deadline.cancel()
        // Before the rest of the output is read: a leftover process holding the pipe would keep it open.
        tree.killAll()
        await reader.finish(within: 0.5)
        let (text, truncated, timedOut) = collected.snapshot()
        // Only a failed run's refusals are read: they are what the sandbox question is made from.
        let denials = await log?.finish(failed: !Task.isCancelled && (process.terminationStatus != 0 || timedOut)) ?? []
        try Task.checkCancellation()
        // Clipped output is not a failure: only the exit code (and the time limit) says that.
        return CommandResult(exitCode: process.terminationStatus, output: text + (timedOut ? "\n[Stopped: the command exceeded \(Int(timeout)) seconds.]" : ""),
                             truncated: truncated, timedOut: timedOut, denials: denials, logged: log?.read ?? false, relay: sandboxed ? network?.port : nil)
    }

    /// The longest a model may ask a command to run, and what it gets when it does not ask (§8).
    public static let defaultTimeout: TimeInterval = 120
    public static let longestTimeout: TimeInterval = 600
    /// The optional field run_shell and run_command take for a longer limit.
    public static let timeoutProperty: [String: Any] = ["type": "integer", "minimum": 1, "maximum": Int(longestTimeout),
                                                        "description": "Optional: seconds before the command is stopped; default 120, at most 600."]

    /// The same limit in milliseconds, accepted beside timeout_seconds (harness-parity §8).
    public static let timeoutMsProperty: [String: Any] = ["type": "integer", "minimum": 1000, "maximum": Int(longestTimeout) * 1000,
                                                          "description": "Optional: the same limit in milliseconds."]

    /// A command to run in `directory`, a folder inside the project written relative to it; the command itself when
    /// there is none or it is the project folder.
    public static func inDirectory(_ command: String, _ directory: String?, workspace: Workspace) throws -> String {
        guard let directory = directory?.trimmingCharacters(in: .whitespaces), !directory.isEmpty, directory != "." else { return command }
        guard !directory.hasPrefix("/"), !directory.split(separator: "/").contains(".."), let folder = try? workspace.resolve(directory),
              (try? folder.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true else {
            throw MasonError("directory must be a folder inside the project, written relative to it.")
        }
        return "cd -- " + quote(directory) + " || exit 1\n" + command
    }

    /// The time limit a tool call asked for, kept within 1 s and 10 minutes; 120 s when it did not ask.
    public static func timeout(_ arguments: [String: Any]) -> TimeInterval {
        func number(_ value: Any?) -> Double? { (value as? Int).map(Double.init) ?? (value as? Double) ?? (value as? String).flatMap(Double.init) }
        // run_command's timeout is in seconds; timeout_seconds and timeout_ms (the way Codex names it) are accepted too.
        guard let asked = number(arguments["timeout"]) ?? number(arguments["timeout_seconds"]) ?? number(arguments["timeout_ms"]).map({ $0 / 1000 }), asked.isFinite else { return defaultTimeout }
        return min(longestTimeout, max(1, asked.rounded()))
    }

    /// A sandboxed command's environment (§5, §7): the user's without secrets, its own temporary folder, and the relay
    /// as every program's proxy.
    static func environment(_ own: [String: String] = ProcessInfo.processInfo.environment, passing: [String], scratch: String, network: NetworkRelay?, localServers: Bool) -> [String: String] {
        var environment = SandboxEnvironment.filtered(own, passing: passing)
        environment["TMPDIR"] = scratch
        for (name, value) in network?.environment ?? [:] { environment[name] = value }
        if localServers {
            let local = "localhost,127.0.0.1,::1"
            environment["NO_PROXY"] = local
            environment["no_proxy"] = local
        }
        return environment
    }
}

/// A command's output, kept as its first half-limit and its last half-limit: the start says what ran, the end says
/// how it finished. What falls between is counted and named by one line.
final class OutputBuffer: @unchecked Sendable {
    private let lock = NSLock()
    private var head = Data()
    private var tail = Data()
    private var omitted = 0
    private var timedOut = false
    private let headLimit: Int
    private let tailLimit: Int
    init(limit: Int) { headLimit = limit / 2; tailLimit = limit - limit / 2 }
    func append(_ more: Data) {
        lock.lock(); defer { lock.unlock() }
        var rest = more
        let room = headLimit - head.count
        if room > 0 { head.append(rest.prefix(room)); rest = rest.dropFirst(min(room, rest.count)) }
        guard !rest.isEmpty else { return }
        tail.append(rest)
        if tail.count > tailLimit {
            let extra = tail.count - tailLimit
            omitted += extra
            tail = Data(tail.dropFirst(extra))
        }
    }
    func markTimedOut() { lock.lock(); timedOut = true; lock.unlock() }
    /// The line put where output was left out: "[… 12 KiB omitted …]".
    static func omittedLine(_ bytes: Int) -> String { "[… \(max(1, (bytes + 1023) / 1024)) KiB omitted …]" }
    /// The text, whether anything was left out, and whether the command ran out of time.
    func snapshot() -> (String, Bool, Bool) {
        lock.lock(); defer { lock.unlock() }
        if omitted == 0 { return (String(decoding: head + tail, as: UTF8.self), false, timedOut) }
        let text = String(decoding: head, as: UTF8.self) + "\n" + OutputBuffer.omittedLine(omitted) + "\n" + String(decoding: tail, as: UTF8.self)
        return (text, true, timedOut)
    }
}

/// A one-shot signal that an async caller can wait for, safe to fire before or after the wait begins.
final class AsyncSignal: @unchecked Sendable {
    private let lock = NSLock()
    private var fired = false
    private var waiter: CheckedContinuation<Void, Never>?
    var hasFired: Bool { lock.lock(); defer { lock.unlock() }; return fired }
    func fire() {
        lock.lock(); fired = true; let pending = waiter; waiter = nil; lock.unlock()
        pending?.resume()
    }
    func wait() async {
        await withCheckedContinuation { (continuation: CheckedContinuation<Void, Never>) in
            lock.lock()
            if fired { lock.unlock(); continuation.resume() } else { waiter = continuation; lock.unlock() }
        }
    }
}

extension FileHandle {
    /// What can be read now, without blocking. `availableData` raises an Objective-C exception, which ends the app,
    /// when a readability handler that was already queued runs after its pipe closed; this returns nothing instead.
    var availableBytes: Data {
        let descriptor = fileDescriptor
        guard descriptor >= 0 else { return Data() }
        var bytes = [UInt8](repeating: 0, count: 65536)
        let count = bytes.withUnsafeMutableBytes { readNow(descriptor, $0.baseAddress, $0.count) }
        return count > 0 ? Data(bytes[0..<count]) : Data()
    }
}

/// The system's read, named apart from FileHandle's own read methods.
private func readNow(_ descriptor: Int32, _ buffer: UnsafeMutableRawPointer?, _ count: Int) -> Int { read(descriptor, buffer, count) }
