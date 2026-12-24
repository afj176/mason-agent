import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

// The Auto sandbox's rules shared by every platform (docs/design/sandbox.md): what a project's commands may write,
// read and inherit, what they may not touch even inside the project, and how a refusal turns into a question.

/// A project's own sandbox choices, kept beside its allowed sites (project-sandbox.json in Mason's data folder).
public struct ProjectSandbox: Codable, Equatable {
    /// Folders outside the project its commands may write (§1).
    public var writable: [String] = []
    /// Paths its commands may not read, besides the credential locations every project hides (§4).
    public var unreadable: [String] = []
    /// Environment variables passed through although their names look secret (§5).
    public var environment: [String] = []
    /// Commands may listen on this computer and reach what listens there (§7).
    public var localServers = false

    public init() {}

    public init(from decoder: Decoder) throws {
        let values = try decoder.container(keyedBy: CodingKeys.self)
        writable = try values.decodeIfPresent([String].self, forKey: .writable) ?? []
        unreadable = try values.decodeIfPresent([String].self, forKey: .unreadable) ?? []
        environment = try values.decodeIfPresent([String].self, forKey: .environment) ?? []
        localServers = try values.decodeIfPresent(Bool.self, forKey: .localServers) ?? false
    }
}

public enum SandboxSettings {
    static func file(_ home: URL) -> URL { home.appendingPathComponent("project-sandbox.json") }
    static func computerFile(_ home: URL) -> URL { home.appendingPathComponent("sandbox.json") }
    struct Computer: Decodable { var blockHomeReads: Bool? }

    static func saved(_ home: URL) -> SavedFile<[String: ProjectSandbox]> { SavedFile(file(home), "The sandbox settings", showsPath: true) }
    static func savedComputer(_ home: URL) -> SavedFile<Computer> { SavedFile(computerFile(home), "The sandbox settings", showsPath: true) }
    /// Why they can't be read, for where they are shown and for a command that would run without them; nil when they can be.
    public static func problem(home: URL = DataHome.url) -> String? { saved(home).problem ?? savedComputer(home).problem }

    /// A project's choices; empty when it has made none.
    public static func project(home: URL = DataHome.url, workspace: String) -> ProjectSandbox {
        let all = (try? saved(home).read()) ?? [:]
        return all[NetworkSettings.projectKey(workspace)] ?? ProjectSandbox()
    }

    public static func save(_ choices: ProjectSandbox, home: URL = DataHome.url, workspace: String) throws {
        var all = try saved(home).toChange() ?? [:]
        all[NetworkSettings.projectKey(workspace)] = choices == ProjectSandbox() ? nil : choices
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try saved(home).write(encoder.encode(all))
    }

    /// Settings › Block reading outside the project: commands see only the project, the writable roots and the system.
    public static func blockHomeReads(home: URL = DataHome.url) -> Bool { (try? savedComputer(home).read())?.blockHomeReads ?? false }

    public static func setBlockHomeReads(_ on: Bool, home: URL = DataHome.url) throws {
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try JSONSerialization.data(withJSONObject: ["blockHomeReads": on]).write(to: computerFile(home), options: .atomic)
    }

    /// Lets the project's commands write a folder. The home folder, a drive root, a folder that holds credentials or
    /// Mason's data, and folders whose contents run later (bin folders, launch agents) are refused.
    public static func allowWriting(_ folder: String, home: URL = DataHome.url, workspace: String) throws {
        let path = SandboxPaths.absolute(folder, in: workspace)
        guard SandboxPaths.writableRootAllowed(path, data: home.path) else {
            throw MasonError("\(SandboxPaths.shown(path)) can't be a writable folder: it is the home folder, a drive root, a system folder, or holds credentials or programs that run later.")
        }
        var choices = project(home: home, workspace: workspace)
        if !choices.writable.contains(path) { choices.writable.append(path) }
        try save(choices, home: home, workspace: workspace)
    }

    /// Removes a folder, path or variable from whichever of the project's lists holds it. True when one was removed.
    @discardableResult
    public static func forget(_ entry: String, home: URL = DataHome.url, workspace: String) throws -> Bool {
        _ = try saved(home).toChange()
        var choices = project(home: home, workspace: workspace)
        let path = SandboxPaths.absolute(entry, in: workspace)
        let before = choices
        choices.writable.removeAll { $0 == path || $0 == entry }
        choices.unreadable.removeAll { $0 == path || $0 == entry }
        choices.environment.removeAll { $0 == entry }
        guard choices != before else { return false }
        try save(choices, home: home, workspace: workspace)
        return true
    }

    public static let help = "The sandbox for this project's commands: writable folders, hidden paths, passed variables, local servers"

    /// /sandbox in the app and in mason. `workspace` is the project the choices belong to.
    public static func command(_ rest: String, workspace: String, home: URL = DataHome.url) throws -> String {
        let trimmed = rest.trimmingCharacters(in: .whitespaces)
        let word = trimmed.split(separator: " ", maxSplits: 1).first.map { String($0).lowercased() } ?? ""
        let argument = trimmed.split(separator: " ", maxSplits: 1).dropFirst().first.map { String($0).trimmingCharacters(in: .whitespaces) } ?? ""
        var choices = project(home: home, workspace: workspace)
        switch word {
        case "":
            break
        case "write":
            guard !argument.isEmpty else { throw MasonError("Name the folder: /sandbox write <folder>") }
            try allowWriting(argument, home: home, workspace: workspace)
        case "hide":
            guard !argument.isEmpty else { throw MasonError("Name the path: /sandbox hide <path>") }
            let path = SandboxPaths.absolute(argument, in: workspace)
            if !choices.unreadable.contains(path) { choices.unreadable.append(path) }
            try save(choices, home: home, workspace: workspace)
        case "pass":
            guard SandboxEnvironment.validName(argument) else { throw MasonError("Name one variable: /sandbox pass NAME") }
            if !choices.environment.contains(argument) { choices.environment.append(argument) }
            try save(choices, home: home, workspace: workspace)
        case "remove", "forget":
            guard try forget(argument, home: home, workspace: workspace) else { throw MasonError("\(argument) is not in this project's sandbox lists.") }
        case "local":
            guard ["on", "off"].contains(argument.lowercased()) else { throw MasonError("/sandbox local on|off") }
            choices.localServers = argument.lowercased() == "on"
            try save(choices, home: home, workspace: workspace)
        case "home":
            guard ["on", "off"].contains(argument.lowercased()) else { throw MasonError("/sandbox home on|off") }
            try setBlockHomeReads(argument.lowercased() == "on", home: home)
        default:
            return "/sandbox                  " + help + "\n" +
                "/sandbox write <folder>   Let this project's commands write a folder outside the project\n" +
                "/sandbox hide <path>      Hide a path from this project's commands: ~/x, /x or one in the project\n" +
                "/sandbox pass NAME        Pass a variable whose name looks secret to this project's commands\n" +
                "/sandbox remove <entry>   Remove a folder, path or variable from the lists\n" +
                "/sandbox local on|off     Local servers: commands may listen on this computer and reach each other\n" +
                "/sandbox home on|off      Block reading outside the project (this computer)\n" +
                "Allowed sites are listed with /network."
        }
        return describe(home: home, workspace: workspace)
    }

    /// What the project's sandbox allows beyond the defaults, one line each.
    public static func describe(home: URL = DataHome.url, workspace: String) -> String {
        if let problem = problem(home: home) { return problem }
        let choices = project(home: home, workspace: workspace)
        var lines = ["Commands write the project, the temporary folder and ~/Library/Caches."]
        lines.append(choices.writable.isEmpty ? "No other writable folders." : "Also writable: " + choices.writable.map(SandboxPaths.shown).joined(separator: ", "))
        if !choices.unreadable.isEmpty { lines.append("Hidden: " + choices.unreadable.map(SandboxPaths.shown).joined(separator: ", ")) }
        if !choices.environment.isEmpty { lines.append("Variables passed: " + choices.environment.joined(separator: ", ")) }
        lines.append("Local servers: " + (choices.localServers ? "on" : "off"))
        lines.append("Block reading outside the project: " + (blockHomeReads(home: home) ? "on" : "off"))
        return lines.joined(separator: "\n")
    }
}

/// The paths the sandbox reasons about: credentials, protected project paths, and the folder a refusal may open.
public enum SandboxPaths {
    /// Credential folders and files in the home folder (§4), by OS category: SSH, cloud, GPG, keychains, Docker,
    /// Kubernetes, gh, netrc, git credentials, package-registry tokens, password stores, browser profiles.
    public static let credentials = [
        ".ssh", ".aws", ".gnupg", "Library/Keychains", ".docker", ".kube", ".config/gh", ".netrc", ".git-credentials", ".config/git/credentials",
        ".npmrc", ".yarnrc", ".yarnrc.yml", ".pypirc", ".gem/credentials", ".cargo/credentials", ".cargo/credentials.toml", ".nuget/NuGet/NuGet.Config",
        ".m2/settings.xml", ".m2/settings-security.xml", ".gradle/gradle.properties", ".composer/auth.json", ".config/composer/auth.json",
        ".config/gcloud", ".azure", ".oci", ".terraform.d/credentials.tfrc.json", ".vault-token", ".password-store", ".config/op",
        "Library/Application Support/Google/Chrome", "Library/Application Support/Chromium", "Library/Application Support/Firefox",
        "Library/Application Support/Microsoft Edge", "Library/Application Support/BraveSoftware", "Library/Application Support/Arc",
        "Library/Safari", "Library/Cookies", ".mozilla",
    ]

    /// Paths inside the project that run code or give instructions outside the sandbox later (§3).
    public static let protected = [".git/hooks", ".git/config", ".mason", ".claude", ".agents", ".vscode", ".idea", ".envrc"]

    /// Folders whose contents run later, never offered or accepted as writable.
    static let runsLater = ["bin", ".local/bin", "Library/LaunchAgents", "Library/LaunchDaemons", "Library/Preferences", ".config/autostart", ".oh-my-zsh", ".zshrc.d"]
    /// System folders never offered or accepted as writable.
    static let system = ["/System", "/usr", "/bin", "/sbin", "/etc", "/private/etc", "/private/var/db", "/Library", "/Applications", "/dev", "/var/db"]
    static let systemExceptions = ["/usr/local", "/Library/Caches"]
    /// Folders under home that only hold other folders: a refusal under them names one level deeper.
    static let containers = ["Library", "Library/Application Support", "Library/Caches", ".config", ".local", ".local/share", ".local/state",
                             "Documents", "Desktop", "Downloads", "Developer", "Projects", "src", "code", "work"]

    /// The home folder as the sandbox sees it, with links resolved.
    public static var home: String { realPath(NSHomeDirectory()) }

    /// A path as the user typed it, made absolute: ~ is the home folder, and any other one counts from the project it is for.
    public static func absolute(_ path: String, in project: String? = nil) -> String {
        var expanded = path.trimmingCharacters(in: .whitespaces)
        if expanded == "~" { expanded = NSHomeDirectory() } else if expanded.hasPrefix("~/") { expanded = NSHomeDirectory() + String(expanded.dropFirst()) }
        else if let project, !expanded.hasPrefix("/") { expanded = project + "/" + expanded }
        let standard = URL(fileURLWithPath: expanded).standardizedFileURL.path
        if FileManager.default.fileExists(atPath: standard) { return realPath(standard) }
        // Not there yet: the nearest folder that is, resolved, so /var/x is still named as /private/var/x.
        var parent = standard, rest: [String] = []
        while parent != "/", !FileManager.default.fileExists(atPath: parent) {
            rest.insert((parent as NSString).lastPathComponent, at: 0)
            parent = (parent as NSString).deletingLastPathComponent
        }
        guard parent != "/" else { return standard }
        return ([realPath(parent)] + rest).joined(separator: "/")
    }

    /// Where a path of a project lies in a copy of it; nil for one outside the project.
    static func copied(_ path: String, of project: String, to copy: String) -> String? {
        let project = absolute(project), path = absolute(path, in: project)
        return Trust.within(project, path) ? absolute(copy) + path.dropFirst(project.count) : nil
    }

    /// A path for people: the home folder as ~.
    public static func shown(_ path: String) -> String {
        for base in Set([home, NSHomeDirectory()]) where path == base || path.hasPrefix(base + "/") { return "~" + path.dropFirst(base.count) }
        return path
    }

    static func within(_ path: String, _ folder: String) -> Bool { path == folder || path.hasPrefix(folder.hasSuffix("/") ? folder : folder + "/") }

    /// Whether a folder may become a writable root: not the home folder or above it, not a drive root or system
    /// folder, nothing holding credentials or Mason's data, nothing whose contents run later.
    public static func writableRootAllowed(_ path: String, data: String = DataHome.url.path, home: String = SandboxPaths.home) -> Bool {
        let components = path.split(separator: "/")
        guard components.count >= 2, !within(home, path), !within(NSHomeDirectory(), path) else { return false }
        if path.hasPrefix("/Volumes/"), components.count <= 2 { return false }
        if system.contains(where: { within(path, $0) }), !systemExceptions.contains(where: { within(path, $0) }) { return false }
        let guarded = credentials.map { home + "/" + $0 } + [data, realPath(data)] + runsLater.map { home + "/" + $0 }
        if guarded.contains(where: { within(path, $0) || within($0, path) }) { return false }
        if components.last == "bin" { return false }
        return true
    }

    /// The nearest sensible folder to offer for a refused write (§2): never the home folder or a drive root, nor a
    /// single file directly in the home folder (shell start files live there). Nil when none is sensible.
    /// A path the sandbox reported, as the rest of Mason spells it. The kernel may name a file through the data
    /// volume's firmlink (/System/Volumes/Data/Users/me/x for /Users/me/x).
    public static func normalized(_ path: String) -> String {
        let firmlink = "/System/Volumes/Data"
        guard path.hasPrefix(firmlink + "/") else { return path }
        return String(path.dropFirst(firmlink.count))
    }

    /// `..` and `.` resolved, keeping /private: Foundation's standardizing drops it from /private/var and /private/tmp,
    /// while the sandbox, the workspace and the roots all use the real path.
    static func standardized(_ path: String) -> String {
        let plain = URL(fileURLWithPath: path).standardizedFileURL.path
        return path.hasPrefix("/private/") && !plain.hasPrefix("/private/") ? "/private" + plain : plain
    }

    public static func folder(for refused: String, workspace: String, data: String = DataHome.url.path, home: String = SandboxPaths.home) -> String? {
        let path = standardized(normalized(refused))
        if within(path, workspace) { return nil }
        var isFolder: ObjCBool = false
        let exists = FileManager.default.fileExists(atPath: path, isDirectory: &isFolder)
        var candidate: String
        if within(path, home), path != home {
            let parts = path.dropFirst(home.count + 1).split(separator: "/").map(String.init)
            var count = 1
            while count < parts.count, containers.contains(parts.prefix(count).joined(separator: "/")) { count += 1 }
            if count == parts.count, !(exists && isFolder.boolValue) {
                // The refused path itself is a file (or not there yet): its folder, unless that is home or a container.
                count -= 1
                if count == 0 || containers.contains(parts.prefix(count).joined(separator: "/")) { return nil }
            }
            candidate = home + "/" + parts.prefix(count).joined(separator: "/")
        } else {
            candidate = exists && isFolder.boolValue ? path : (path as NSString).deletingLastPathComponent
        }
        candidate = standardized(candidate)
        return writableRootAllowed(candidate, data: data, home: home) ? candidate : nil
    }
}

/// The environment a sandboxed command gets (§5): the user's, minus secrets and agent sockets.
public enum SandboxEnvironment {
    /// A name part (split on `_`, any case) that marks a secret: GITHUB_TOKEN goes, GIT_AUTHOR_NAME and KEYBOARD stay.
    static let secretWords: Set<String> = ["KEY", "APIKEY", "SECRET", "TOKEN", "PASSWORD", "PASSWD", "PASS", "CREDENTIAL", "CREDENTIALS", "AUTH", "SESSION"]
    static let sockets: Set<String> = ["SSH_AUTH_SOCK", "GPG_AGENT_INFO", "DBUS_SESSION_BUS_ADDRESS"]
    /// Proxy settings the user had: replaced by Mason's relay, and they can carry a password.
    static let proxies: Set<String> = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "FTP_PROXY"]

    public static func secret(_ name: String) -> Bool {
        let upper = name.uppercased()
        // Git reads COUNT pairs of KEY_n and VALUE_n. Filtering just the keys breaks every
        // Git command and leaves potentially sensitive values in the child environment.
        if upper == "GIT_CONFIG_COUNT" || upper.hasPrefix("GIT_CONFIG_VALUE_") { return true }
        return sockets.contains(upper) || proxies.contains(upper) || upper.split(separator: "_").contains { secretWords.contains(String($0)) }
    }

    public static func validName(_ name: String) -> Bool {
        !name.isEmpty && name.count <= 128 && name.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "_") } && !(name.first?.isNumber ?? true)
    }

    /// `passing` names the variables the project lets through.
    public static func filtered(_ environment: [String: String], passing: [String] = []) -> [String: String] {
        environment.filter { name, _ in passing.contains(name) || !secret(name) }
    }
}

/// One refusal the sandbox reported: the operation and the exact path, address or service.
public struct SandboxDenial: Equatable {
    public var process: String
    public var operation: String
    public var target: String

    public init(process: String, operation: String, target: String) { self.process = process; self.operation = operation; self.target = target }

    /// Refusals that say nothing about the command (system diagnostics every program tries).
    static let noise = ["com.apple.diagnosticd", "com.apple.analyticsd", "com.apple.CoreAnalytics"]

    /// A violation message: "Sandbox: touch(812) deny(1) file-write-create /Users/me/x" followed by the run's tag,
    /// on the same line or the next.
    public static func parse(_ message: String, tag: String) -> SandboxDenial? {
        guard message.contains(tag) else { return nil }
        let cleaned = message.replacingOccurrences(of: tag, with: "")
        guard let line = cleaned.split(whereSeparator: \.isNewline).first(where: { $0.contains("deny(") }),
              let match = Rx.matches(#"(?:Sandbox:\s*)?([^\s(]+)\(\d+\)\s+deny\(\d+\)\s+(\S+)\s*(.*)$"#, in: String(line)).first, match.count == 4 else { return nil }
        let target = SandboxPaths.normalized(match[3].trimmingCharacters(in: .whitespaces))
        if noise.contains(where: { target.contains($0) }) { return nil }
        return SandboxDenial(process: match[1], operation: match[2], target: target)
    }

    /// The refusals in `log` output in ndjson style (one JSON object a line, its text in eventMessage).
    public static func parse(ndjson text: String, tag: String) -> [SandboxDenial] {
        var found: [SandboxDenial] = []
        for line in text.split(whereSeparator: \.isNewline) where line.hasPrefix("{") {
            guard let object = try? JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any], let message = object["eventMessage"] as? String,
                  let denial = parse(message, tag: tag), !found.contains(denial) else { continue }
            found.append(denial)
            if found.count >= 32 { break }
        }
        return found
    }
}

/// Reads the sandbox violation log for one run's tag (§2): `log stream` from the moment the command starts, and
/// `log show` from its start time when the stream may not have been listening yet.
final class SandboxLog: @unchecked Sendable {
    static let tool = "/usr/bin/log"
    let tag: String
    let started = Date()
    private let process = Process()
    private let collected = OutputBuffer(limit: 256 * 1024)
    private var running = false
    /// Whether the log could be read for this run: the stream was listening, or `log show` answered. When it could
    /// not, the run's refusals are judged from the command's own output instead (SandboxBlock.find).
    private(set) var read = false

    static var available: Bool {
        #if os(macOS)
        return FileManager.default.isExecutableFile(atPath: tool)
        #else
        return false
        #endif
    }

    static func predicate(_ tag: String) -> String { "eventMessage CONTAINS \"\(tag)\"" }

    init(tag: String) {
        self.tag = tag
        guard SandboxLog.available else { return }
        process.executableURL = URL(fileURLWithPath: SandboxLog.tool)
        process.arguments = ["stream", "--style", "ndjson", "--predicate", SandboxLog.predicate(tag)]
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = FileHandle.nullDevice
        process.standardInput = FileHandle.nullDevice
        let buffer = collected
        pipe.fileHandleForReading.readabilityHandler = { handle in
            let data = handle.availableBytes
            if data.isEmpty { handle.readabilityHandler = nil } else { buffer.append(data) }
        }
        running = (try? process.run()) != nil
        read = running
    }

    /// Stops listening. With `failed`, waits a moment for late reports and returns what the run was refused.
    func finish(failed: Bool) async -> [SandboxDenial] {
        guard running else { return failed ? await shown() : [] }
        if failed { try? await Task.sleep(nanoseconds: 300_000_000) }
        if process.isRunning { process.terminate() }
        running = false
        guard failed else { return [] }
        let found = SandboxDenial.parse(ndjson: collected.snapshot().0, tag: tag)
        // A short command can finish before the stream listens; the stored log still has its refusals.
        if found.isEmpty, Date().timeIntervalSince(started) < 2 { return await shown() }
        return found
    }

    /// The stored log since the run started, read once with a short deadline.
    private func shown() async -> [SandboxDenial] {
        guard SandboxLog.available else { return [] }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd HH:mm:ss"
        let show = Process()
        show.executableURL = URL(fileURLWithPath: SandboxLog.tool)
        show.arguments = ["show", "--style", "ndjson", "--start", formatter.string(from: started.addingTimeInterval(-1)), "--predicate", SandboxLog.predicate(tag)]
        let pipe = Pipe()
        show.standardOutput = pipe
        show.standardError = FileHandle.nullDevice
        let buffer = OutputBuffer(limit: 256 * 1024)
        pipe.fileHandleForReading.readabilityHandler = { handle in
            let data = handle.availableBytes
            if data.isEmpty { handle.readabilityHandler = nil } else { buffer.append(data) }
        }
        let done = AsyncSignal()
        show.terminationHandler = { _ in done.fire() }
        guard (try? show.run()) != nil else { return [] }
        let deadline = Task { try? await Task.sleep(nanoseconds: 4_000_000_000); if show.isRunning { show.terminate() } }
        await done.wait()
        deadline.cancel()
        if show.terminationReason == .exit, show.terminationStatus == 0 { read = true }
        if let rest = try? pipe.fileHandleForReading.readToEnd() { buffer.append(rest) }
        return SandboxDenial.parse(ndjson: buffer.snapshot().0, tag: tag)
    }
}

/// The process-count limit for a command (§8): the user's current processes plus this many, below the hard limit.
/// RLIMIT_NPROC counts every process of the user, so the limit is set above what is already running.
public enum ProcessLimit {
    public static let headroom = 1024

    /// The limit to set, or nil where it cannot be worked out.
    public static func value() -> Int? {
        #if os(macOS)
        let bytes = proc_listpids(UInt32(PROC_UID_ONLY), UInt32(getuid()), nil, 0)
        guard bytes > 0 else { return nil }
        let current = Int(bytes) / MemoryLayout<pid_t>.size
        var limit = rlimit()
        guard getrlimit(RLIMIT_NPROC, &limit) == 0 else { return nil }
        let wanted = current + headroom
        // An unlimited hard limit is a huge number; anything below Int32.max is a real ceiling.
        return limit.rlim_max > rlim_t(Int32.max) ? wanted : min(wanted, Int(limit.rlim_max))
        #else
        return nil
        #endif
    }
}
