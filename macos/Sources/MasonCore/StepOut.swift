import Foundation

/// Stepping out of the Auto sandbox for one command, the way Codex asks to run a command with escalated permissions.
/// run_command and run_shell take two optional fields together: outside_sandbox (true) and reason. In Auto the user is
/// asked first; if they allow it, that one command runs with their account, network and environment, like a reviewed
/// command at the other access levels. A saved project rule for the command answers the same way it does there. Outside
/// Auto every command is already reviewed and runs outside the sandbox, so the fields change nothing.
public enum StepOut {
    public static let reasonLimit = 300
    public static let title = "Run outside the sandbox?"

    /// Added to a sandboxed command's failure, so the model knows the way out exists and when to use it.
    public static let hint = "This ran inside the Auto sandbox: commands have no internet unless the session's internet setting asks, " +
        "and only the project folder is writable. If the sandbox caused this failure (a package restore or download, a compiler or tool the sandbox refused, " +
        "an \"Operation not permitted\" error outside the project), run the same command again with outside_sandbox true and a short reason; the user is asked first. " +
        "Do not use it for failures in the project's own code."

    /// What the tool guide says about the two fields.
    public static let fields = " In Auto, add outside_sandbox: true with a short reason to ask the user to run this one command outside the sandbox, " +
        "only when the sandbox reported that it blocked a step the request needs (a package restore, a write outside the project). Leave both out otherwise."

    /// The two fields as the tool schemas list them: optional, never required.
    public static let properties: [String: [String: Any]] = [
        "outside_sandbox": ["type": "boolean"],
        "reason": ["type": "string"],
    ]

    /// Whether the call names either field: then both must come together.
    public static func asked(_ arguments: [String: Any]) -> Bool { arguments["outside_sandbox"] != nil || arguments["reason"] != nil }

    /// Whether the two fields ask to step out. They must come together, with a nonblank reason of at most 300 characters.
    public static func wanted(_ arguments: [String: Any], permission: Permission) throws -> Bool {
        guard let value = arguments["outside_sandbox"], !(value is String), let flag = value as? Bool else {
            throw MasonError("outside_sandbox must be true or false, together with reason.")
        }
        guard let reason = arguments["reason"] as? String else { throw MasonError("reason must be a short sentence, together with outside_sandbox.") }
        let trimmed = reason.trimmingCharacters(in: .whitespacesAndNewlines)
        // A long reason is shortened for the approval only; it is never refused for its length (agent-loop.md §6).
        if flag, trimmed.isEmpty {
            throw MasonError("outside_sandbox needs a nonblank reason saying what the sandbox blocks.")
        }
        return flag && permission == .auto
    }

    /// The approval's detail: the model's reason, then what allowing it means.
    public static func detail(_ reason: String, directory: String, limit: TimeInterval = 120) -> String {
        let said = reason.trimmingCharacters(in: .whitespacesAndNewlines)
        return "Why: " + (said.count > reasonLimit ? String(said.prefix(reasonLimit - 1)) + "…" : said) + "\n\nWorking directory: " + directory +
            "\n\nThis one command runs outside the Auto sandbox, with your macOS account, internet and environment, like a reviewed command. " +
            "Later commands go back into the sandbox. Deadline: \(Int(limit)) seconds. Interactive input is unavailable."
    }

    /// The step's receipt after the user's answer, so the step says it ran outside the sandbox.
    public static func receipt(_ authorization: String = "Review required") -> String { "Outside the sandbox · " + authorization }

    /// A sandboxed command's result with the hint added as its own field, kept apart from the command's output.
    public static func withHint(_ result: String) -> String { result + "\n[sandbox: " + hint + "]" }
}

/// The harness, not the model, notices when the Auto sandbox made a command fail, and asks the user right away, the
/// way Codex does (docs/design/sandbox.md §2): the sandbox's own refusal log names the exact path, host or service;
/// the command's output is read only when the log said nothing. The question offers only the choices that apply.
public enum SandboxBlock: Equatable {
    case internet(host: String?)
    case sandbox(line: String)
    /// A write outside the writable folders; `folder` is the nearest sensible one to allow, nil when none is.
    case write(path: String, folder: String?)
    /// A read of a hidden path: credentials, Mason's data, or a path the project hid.
    case read(path: String)
    /// Opening an app, sending Apple Events or asking launchd: never allowed inside the sandbox.
    case launch(what: String)

    static let internetSigns = ["Unable to load the service index", "ENOTFOUND", "EAI_AGAIN", "Failed to establish a new connection",
                                "Could not resolve host", "Temporary failure in name resolution", "No such host is known", "Network is unreachable",
                                "nodename nor servname provided", "Name or service not known", "Could not resolve hostname", "getaddrinfo"]
    static let sandboxSigns = ["Operation not permitted", "Read-only file system", "sandbox-exec", "deny(1)"]
    /// A request that could not get through Mason's relay (the proxy every sandboxed program is given): refused or
    /// timed out there, it needs the internet the session does not have yet.
    static let relaySigns = ["ProxyError", "Cannot connect to proxy", "Unable to connect to proxy", "Tunnel connection failed", "proxy refused", "407 Proxy",
                             "ECONNREFUSED 127.0.0.1", "connect ECONNREFUSED", "ETIMEDOUT", "ESOCKETTIMEDOUT", "ConnectTimeoutError", "ReadTimeoutError",
                             "Connection refused", "Connection timed out", "Operation timed out", "socket hang up"]

    public static let runOutside = "Run outside the sandbox"
    public static let allowInternet = "Allow internet for this project"
    public static let keepBlocked = "Keep blocked"
    public static let keptNote = "The user kept this blocked."
    public static func allowWriting(_ folder: String) -> String { "Allow writing to \(SandboxPaths.shown(folder)) for this project" }
    public static func allowHost(_ host: String) -> String { "Allow \(host) for this project" }

    /// What the sandbox's own refusals say, most useful first: a write (a folder may be offered), the network, a
    /// launch, a hidden read, any other refusal. Nil when there were none.
    /// `output` is the command's own output: of several refused writes, the one it names is the one it stopped on
    /// (a shell's history file or a tool's own lock may be refused along the way).
    public static func from(_ all: [SandboxDenial], workspace: String, host: String? = nil, data: String = DataHome.url.path, output: String = "") -> SandboxBlock? {
        let denials = tied(all, output: output, data: data, workspace: workspace)
        let writes = denials.filter { $0.operation.hasPrefix("file-write") || $0.operation == "file-link" }
        if let write = writes.first(where: { !$0.target.isEmpty && output.contains($0.target) }) ?? writes.first {
            let path = write.target
            if SandboxPaths.within(path, workspace) || SandboxPaths.within(path, "/private" + workspace) || SandboxGit.covers(path) {
                return .sandbox(line: "\(write.process) may not change \(path): commands may not change this part of the project")
            }
            return .write(path: path, folder: write.operation == "file-link" ? nil : SandboxPaths.folder(for: path, workspace: workspace, data: data))
        }
        if denials.contains(where: { $0.operation.hasPrefix("network") || $0.operation == "system-socket" }) { return .internet(host: host) }
        if let launch = denials.first(where: { ["process-exec", "process-exec*", "lsopen", "appleevent-send"].contains($0.operation) }) {
            return .launch(what: launch.operation == "appleevent-send" ? "sending Apple Events" : launch.operation == "lsopen" ? "opening an app" : launch.target)
        }
        if let read = denials.first(where: { $0.operation.hasPrefix("file-read") }) { return .read(path: read.target) }
        if let other = denials.first { return .sandbox(line: "\(other.process): \(other.operation) \(other.target)") }
        return nil
    }

    /// System services that probe on their own while any command runs; what they are refused says nothing about it.
    static let background: Set<String> = ["sandboxd", "launchd", "mds", "mds_stores", "mdworker", "mdworker_shared", "trustd", "cfprefsd", "syspolicyd",
                                          "logd", "diagnosticd", "distnoted", "securityd", "opendirectoryd", "notifyd", "containermanagerd", "lsd", "tccd"]
    /// Refusals of looking things up rather than doing them: a program tries these and carries on.
    static let probes = ["mach-lookup", "sysctl", "iokit", "ipc-", "user-preference", "file-read-metadata", "file-ioctl", "signal", "process-info", "system-fsctl", "nvram"]

    /// The refusals the command's failure can be tied to (agent-loop.md §13): not a system service's own probe, not
    /// Mason's own data, and for a file, one the output names or a failure that says it was not permitted. Network
    /// and launch refusals are the command's own.
    static func tied(_ denials: [SandboxDenial], output: String, data: String, workspace: String = "") -> [SandboxDenial] {
        let refusedWords = sandboxSigns + ["Permission denied", "EPERM", "EACCES"]
        let saysRefused = refusedWords.contains { output.contains($0) }
        return denials.filter { denial in
            if background.contains(denial.process) { return false }
            if probes.contains(where: { denial.operation.hasPrefix($0) }) { return false }
            if !data.isEmpty, SandboxPaths.within(denial.target, data) || SandboxPaths.within(denial.target, realPath(data)) { return false }
            if denial.operation.hasPrefix("file-") {
                // Nothing but the command touches the project, so a refusal there is always its own.
                if !workspace.isEmpty, SandboxPaths.within(denial.target, workspace) || SandboxPaths.within(denial.target, "/private" + workspace) { return true }
                let name = (denial.target as NSString).lastPathComponent
                return saysRefused || (!denial.target.isEmpty && output.contains(denial.target)) || (name.count > 2 && output.contains(name))
            }
            return true
        }
    }

    /// What a failed sandboxed command's output says about the sandbox, or nil when nothing points at it. A write
    /// refused inside the project is the project's own business, not the sandbox's. Used only when the sandbox's log
    /// named nothing.
    public static func detect(_ output: String, workspace: String) -> SandboxBlock? {
        let lines = output.split(whereSeparator: \.isNewline).map(String.init)
        if let line = lines.first(where: { line in internetSigns.contains { line.localizedCaseInsensitiveContains($0) } }) {
            return .internet(host: host(in: output) ?? host(in: line))
        }
        for line in lines where sandboxSigns.contains(where: { line.contains($0) }) || line.contains("Permission denied") {
            // A path in the line inside the project is not the sandbox's doing.
            let paths = line.split(whereSeparator: { $0 == " " || $0 == ":" || $0 == "'" || $0 == "\"" }).map(String.init).filter { $0.hasPrefix("/") }
            if paths.contains(where: { $0 == workspace || $0.hasPrefix(workspace + "/") || $0.hasPrefix("/private" + workspace + "/") }) { continue }
            if line.contains("Permission denied"), paths.isEmpty { continue }
            return .sandbox(line: String(line.trimmingCharacters(in: .whitespaces).prefix(200)))
        }
        return nil
    }

    /// The block a failed run shows: the refusal log first, the output's words as the fallback.
    /// A command that ran while the sandbox's log was read is judged by that log alone (agent-loop.md §13): its output
    /// (a failing test's "Permission denied", a missing host) never counts as a refusal the sandbox did not report.
    public static func find(_ result: CommandResult?, output: String, workspace: String, data: String = DataHome.url.path) -> SandboxBlock? {
        if let result, result.logged {
            var host: String?
            if case .internet(let named)? = detect(output, workspace: workspace) { host = named }
            if let found = from(result.denials, workspace: workspace, host: host ?? self.host(in: output), data: data, output: output + "\n" + result.output) { return found }
            return throughRelay(result, output: output) ? .internet(host: host ?? self.host(in: output)) : nil
        }
        if let result, throughRelay(result, output: output) { return .internet(host: self.host(in: output)) }
        let fromText = detect(output, workspace: workspace)
        var host: String?
        if case .internet(let named)? = fromText { host = named }
        if let result, let found = from(result.denials, workspace: workspace, host: host ?? self.host(in: output), data: data, output: output + "\n" + result.output) { return found }
        // Without the log, a write the output says was not permitted, to a folder that could be allowed, is offered.
        if case .sandbox? = fromText, let refused = refusedWrite(output, workspace: workspace),
           let folder = SandboxPaths.folder(for: refused, workspace: workspace, data: data) {
            return .write(path: refused, folder: folder)
        }
        return fromText
    }

    /// Whether a command that was given the relay as its proxy failed to get through it: the relay refused or the
    /// request timed out there. A refused connection counts only when it names the relay's own port.
    static func throughRelay(_ result: CommandResult, output: String) -> Bool {
        guard let port = result.relay else { return false }
        let address = "127.0.0.1:\(port)", local = "localhost:\(port)"
        return output.split(whereSeparator: \.isNewline).contains { line in
            let named = line.contains(address) || line.contains(local) || line.localizedCaseInsensitiveContains("proxy")
            return relaySigns.contains { sign in line.contains(sign) && (named || !["Connection refused", "connect ECONNREFUSED", "ECONNREFUSED 127.0.0.1"].contains(sign)) }
                && (named || line.contains("ETIMEDOUT") || line.contains("Timeout") || line.contains("timed out") || line.contains("socket hang up"))
        }
    }

    /// The path in an "Operation not permitted" or "Read-only file system" line, outside the project.
    static func refusedWrite(_ output: String, workspace: String) -> String? {
        for line in output.split(whereSeparator: \.isNewline) where line.contains("Operation not permitted") || line.contains("Read-only file system") {
            let paths = line.split(whereSeparator: { $0 == " " || $0 == ":" || $0 == "'" || $0 == "\"" || $0 == "‘" || $0 == "’" }).map(String.init).filter { $0.hasPrefix("/") }
            if let path = paths.first(where: { !SandboxPaths.within($0, workspace) && !SandboxPaths.within($0, "/private" + workspace) }) { return path }
        }
        return nil
    }

    /// The first host a failure names: a URL's host, or the word after "resolve host".
    static func host(in text: String) -> String? {
        if let match = Rx.matches(#"https?://([A-Za-z0-9.-]+\.[A-Za-z]{2,})"#, in: text).first, match.count > 1 { return match[1] }
        if let match = Rx.matches(#"(?i)(?:resolve host|getaddrinfo ENOTFOUND|getaddrinfo EAI_AGAIN|ENOTFOUND|EAI_AGAIN)[:\s'"]+([A-Za-z0-9.-]+\.[A-Za-z]{2,})"#, in: text).first, match.count > 1 { return match[1] }
        return nil
    }

    /// The question: its title, what happened in one line, and only the choices that would change something.
    /// Allowing a host or the internet is offered for a network failure while the session's commands have no
    /// internet; allowing a folder for a write outside the writable folders that has a sensible folder.
    /// `keepsHosts` is false while the project's saved rules can't be read: a host can't be added to them then.
    public func question(command: String, internetOff: Bool, keepsHosts: Bool = true) -> ApprovalRequest {
        let shown = command.count > 80 ? String(command.prefix(80)) + "…" : command
        // A yes runs all of it, so a long one follows whole (docs/design/review-fixes.md §22).
        let whole = shown == command ? "" : "\n\n" + command
        let request: (String, String) -> ApprovalRequest = { ApprovalRequest(tool: "sandbox", title: $0, detail: $1 + whole, subject: command) }
        switch self {
        case .internet(let host):
            var asked = request("This needs the internet", "`\(shown)` couldn't reach \(host ?? "the internet") from the sandbox.")
            let named = keepsHosts ? host.map(SandboxBlock.allowHost) : nil
            let allow = internetOff ? [named ?? SandboxBlock.allowInternet] : []
            asked.choices = allow + [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
            return asked
        case .write(let path, let folder):
            var asked = request("This was blocked by the sandbox", "`\(shown)` tried to write \(SandboxPaths.shown(path)), outside the folders commands may write.")
            asked.choices = (folder.map { [SandboxBlock.allowWriting($0)] } ?? []) + [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
            return asked
        case .read(let path):
            var asked = request("This was blocked by the sandbox", "`\(shown)` tried to read \(SandboxPaths.shown(path)), which commands may not read.")
            asked.choices = [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
            return asked
        case .launch(let what):
            var asked = request("This was blocked by the sandbox", "`\(shown)` tried \(what.hasPrefix("/") ? "to run " + what : what), which commands may not do in the sandbox.")
            asked.choices = [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
            return asked
        case .sandbox(let line):
            var asked = request("This was blocked by the sandbox", "`\(shown)` was blocked by the sandbox: \(line)")
            asked.choices = [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
            return asked
        }
    }
}

extension Agent {
    /// The user's answer to the sandbox question, by the words of the choice; Keep blocked when nobody answers.
    /// A command kept blocked once in a run is not asked about again in that run (agent-loop.md §12).
    func askSandbox(_ question: ApprovalRequest, session: inout Session) async -> String {
        let key = "sandbox\n" + question.subject
        if runAnswers[key] == false { return SandboxBlock.keepBlocked }
        session.state = "Awaiting review"
        persist(session)
        defer { session.state = "Running" }
        let picked: String
        if let choose {
            if let index = await waitingForUser({ await choose(question) }), question.choices.indices.contains(index) { picked = question.choices[index] }
            else { picked = SandboxBlock.keepBlocked }
        } else {
            // Without a chooser the question is a plain approval: allowing runs it outside the sandbox once.
            picked = await waitingForUser { await approve(question) } ? SandboxBlock.runOutside : SandboxBlock.keepBlocked
        }
        if picked == SandboxBlock.keepBlocked { runAnswers[key] = false }
        return picked
    }

    /// A sandboxed command that failed: when the sandbox's refusals (or, without them, its output or the error it
    /// could not start with) show the sandbox caused it, the user is asked and the command runs again as they chose.
    /// Returns the result to use, whether it ran outside the sandbox, and the note for the model; nil when the
    /// sandbox was not the cause.
    func resolveSandboxBlock(_ command: String, output: String, result failed: CommandResult? = nil, workspace: Workspace, timeout: TimeInterval = Shell.defaultTimeout,
                             session: inout Session, onOutput: (@Sendable (Data) -> Void)? = nil) async throws -> (result: CommandResult?, outside: Bool, note: String)? {
        guard let block = SandboxBlock.find(failed, output: output, workspace: workspace.root.path, data: settingsHome.path) else { return nil }
        let internetOff = !NetworkSettings.asks(session, home: settingsHome)
        let picked = await askSandbox(block.question(command: command, internetOff: internetOff, keepsHosts: !savedRules(session).isUnreadable), session: &session)
        try Task.checkCancellation()
        func again() async throws -> CommandResult {
            emit(.status("Running sandboxed command"))
            return try await Shell.run(command, in: workspace, sandboxed: true, timeout: timeout, network: relay(session), project: session.listedProject, home: settingsHome, journal: home, onOutput: onOutput)
        }
        /// The project's commands may now reach the internet (this session's and later ones'); each new host is asked about
        /// through the relay unless the project allows it. Returns the note about that, which says when it could only be
        /// kept for this session (docs/design/review-fixes.md §26).
        func internetOn(_ what: String, _ more: String) -> String {
            session.network = "ask"
            network?.stop(); network = nil
            do { try NetworkSettings.setProject("ask", home: settingsHome, workspace: session.listedProject) } catch {
                return what + " allowed for this session's commands. Not saved for this project: " + ToolFailure.words(error)
            }
            return what + " allowed for this project's commands; " + more
        }
        if picked == SandboxBlock.runOutside {
            emit(.status("Running command outside the sandbox"))
            let result = try await Shell.run(command, in: workspace, sandboxed: false, timeout: timeout, onOutput: onOutput)
            return (result, true, StepOut.receipt("Allowed once"))
        }
        if picked == SandboxBlock.allowInternet {
            let note = internetOn("Internet", "each new host asks.")
            return (try await again(), false, note)
        }
        if case .internet(let host?) = block, picked == SandboxBlock.allowHost(host) {
            let note = internetOn(host, "it is listed in Settings › Tools under Internet.")
            var rules = savedRules(session)
            try rules.add(tool: "network", prefix: host)
            return (try await again(), false, note)
        }
        if case .write(_, let folder?) = block, picked == SandboxBlock.allowWriting(folder) {
            try SandboxSettings.allowWriting(folder, home: settingsHome, workspace: session.listedProject)
            return (try await again(), false, "Writing to \(SandboxPaths.shown(folder)) allowed for this project's commands; it is listed in Settings and /sandbox.")
        }
        return (nil, false, SandboxBlock.keptNote)
    }
}
