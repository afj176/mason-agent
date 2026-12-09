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
        "only when the sandbox blocks a step the request needs (a package restore, a compiler the sandbox does not admit). Leave both out otherwise."

    /// The two fields as the tool schemas list them: optional, never required.
    public static let properties: [String: [String: Any]] = [
        "outside_sandbox": ["type": "boolean"],
        "reason": ["type": "string", "maxLength": reasonLimit],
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
        if flag, trimmed.isEmpty || trimmed.count > reasonLimit {
            throw MasonError("outside_sandbox needs a nonblank reason of at most \(reasonLimit) characters saying what the sandbox blocks.")
        }
        return flag && permission == .auto
    }

    /// The approval's detail: the model's reason, then what allowing it means.
    public static func detail(_ reason: String, directory: String) -> String {
        "Why: " + reason.trimmingCharacters(in: .whitespacesAndNewlines) + "\n\nWorking directory: " + directory +
            "\n\nThis one command runs outside the Auto sandbox, with your macOS account, internet and environment, like a reviewed command. " +
            "Later commands go back into the sandbox. Deadline: 120 seconds. Interactive input is unavailable."
    }

    /// The step's receipt after the user's answer, so the step says it ran outside the sandbox.
    public static func receipt(_ authorization: String = "Review required") -> String { "Outside the sandbox · " + authorization }

    /// A sandboxed command's result with the hint added as its own field, kept apart from the command's output.
    public static func withHint(_ result: String) -> String { result + "\n[sandbox: " + hint + "]" }
}

/// The harness, not the model, notices when the Auto sandbox made a command fail, and asks the user right away, the
/// way Codex does (docs/design/harness-speed.md §6): run it once outside the sandbox, allow internet, or keep it blocked.
public enum SandboxBlock: Equatable {
    case internet(host: String?)
    case sandbox(line: String)

    static let internetSigns = ["Unable to load the service index", "ENOTFOUND", "EAI_AGAIN", "Failed to establish a new connection",
                                "Could not resolve host", "Temporary failure in name resolution", "No such host is known", "Network is unreachable",
                                "nodename nor servname provided", "Name or service not known", "Could not resolve hostname", "getaddrinfo"]
    static let sandboxSigns = ["Operation not permitted", "Read-only file system", "sandbox-exec", "deny(1)"]

    public static let runOutside = "Run outside the sandbox"
    public static let allowInternet = "Allow internet for this project"
    public static let keepBlocked = "Keep blocked"
    public static let keptNote = "The user kept this blocked."

    /// What a failed sandboxed command's output says about the sandbox, or nil when nothing points at it. A write
    /// refused inside the project is the project's own business, not the sandbox's.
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

    /// The first host a failure names: a URL's host, or the word after "resolve host".
    static func host(in text: String) -> String? {
        if let match = Rx.matches(#"https?://([A-Za-z0-9.-]+\.[A-Za-z]{2,})"#, in: text).first, match.count > 1 { return match[1] }
        if let match = Rx.matches(#"(?i)(?:resolve host|getaddrinfo ENOTFOUND|getaddrinfo EAI_AGAIN|ENOTFOUND|EAI_AGAIN)[:\s'"]+([A-Za-z0-9.-]+\.[A-Za-z]{2,})"#, in: text).first, match.count > 1 { return match[1] }
        return nil
    }

    /// The question: its title, what happened in one line, and the choices. Allow internet is offered only when it
    /// would change something: for a network failure while the session's commands have no internet.
    public func question(command: String, internetOff: Bool) -> ApprovalRequest {
        let shown = command.count > 80 ? String(command.prefix(80)) + "…" : command
        switch self {
        case .internet(let host):
            var request = ApprovalRequest(tool: "sandbox", title: "This needs the internet",
                                          detail: "`\(shown)` couldn't reach \(host ?? "the internet") from the sandbox.", subject: command)
            request.choices = internetOff ? [SandboxBlock.runOutside, SandboxBlock.allowInternet, SandboxBlock.keepBlocked] : [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
            return request
        case .sandbox(let line):
            var request = ApprovalRequest(tool: "sandbox", title: "This was blocked by the sandbox",
                                          detail: "`\(shown)` was blocked by the sandbox: \(line)", subject: command)
            request.choices = [SandboxBlock.runOutside, SandboxBlock.keepBlocked]
            return request
        }
    }
}

extension Agent {
    /// The user's answer to the sandbox question, by the words of the choice; Keep blocked when nobody answers.
    func askSandbox(_ question: ApprovalRequest, session: inout Session) async -> String {
        session.state = "Awaiting review"
        persist(session)
        defer { session.state = "Running" }
        if let choose {
            guard let picked = await choose(question), question.choices.indices.contains(picked) else { return SandboxBlock.keepBlocked }
            return question.choices[picked]
        }
        // Without a chooser the question is a plain approval: allowing runs it outside the sandbox once.
        return await approve(question) ? SandboxBlock.runOutside : SandboxBlock.keepBlocked
    }

    /// A sandboxed command that failed: when its output (or the error it could not start with) shows the sandbox
    /// caused it, the user is asked and the command runs again as they chose. Returns the result to use, whether it
    /// ran outside the sandbox, and the note for the model; nil when the sandbox was not the cause.
    func resolveSandboxBlock(_ command: String, output: String, workspace: Workspace, session: inout Session,
                             onOutput: (@Sendable (Data) -> Void)? = nil) async throws -> (result: CommandResult?, outside: Bool, note: String)? {
        guard let block = SandboxBlock.detect(output, workspace: workspace.root.path) else { return nil }
        let internetOff = !NetworkSettings.asks(session, home: home)
        let picked = await askSandbox(block.question(command: command, internetOff: internetOff), session: &session)
        try Task.checkCancellation()
        switch picked {
        case SandboxBlock.runOutside:
            emit(.status("Running command outside the sandbox"))
            let result = try await Shell.run(command, in: workspace, sandboxed: false, onOutput: onOutput)
            return (result, true, StepOut.receipt("Allowed once"))
        case SandboxBlock.allowInternet:
            // The project's commands may now reach the internet (this session's and later ones'); each new host is
            // asked about through the relay.
            session.network = "ask"
            try? NetworkSettings.setProject("ask", home: home, workspace: session.listedProject)
            network?.stop(); network = nil
            let through = relay(session)
            emit(.status("Running sandboxed command"))
            let result = try await Shell.run(command, in: workspace, sandboxed: true, network: through, onOutput: onOutput)
            return (result, false, "Internet allowed for this project's commands; each new host asks.")
        default:
            return (nil, false, SandboxBlock.keptNote)
        }
    }
}
