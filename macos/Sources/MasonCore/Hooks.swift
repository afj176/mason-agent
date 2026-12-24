import Foundation

/// Hooks (docs/design/harness-parity.md §12), in Claude Code's shape: PreToolUse, PostToolUse, UserPromptSubmit, Stop,
/// SessionStart and Notification can each run a command. The command gets the event as JSON on stdin and may answer
/// with JSON that allows, denies or adds context (or exit 2 with a reason on stderr to deny). Configured in
/// .mason/hooks.json (the project's and ~/.mason/hooks.json); the same events are read from .claude/settings.json and
/// .claude/settings.local.json. They work at every access level. The same rules as Linux's hooks.cpp.
public struct HookCommand: Equatable {
    public var event: String
    public var matcher: String
    public var command: String
    public var timeout: TimeInterval = 60
    /// From the project's files (asked about once), not the user's own.
    public var project = false
    public var source = ""
}

public struct HookOutcome: Equatable {
    /// PreToolUse: do not run the tool. UserPromptSubmit: do not send the prompt. Stop: keep going.
    public var deny = false
    /// PreToolUse: run without asking.
    public var allow = false
    public var reason = ""
    /// Text added for the model.
    public var context = ""
    public var ran: [String] = []
}

public enum Hooks {
    public static let events = ["PreToolUse", "PostToolUse", "UserPromptSubmit", "Stop", "SessionStart", "Notification"]

    /// Commands from one file: {"hooks": {...}} or the events at the top level.
    public static func parse(_ text: String, source: String, project: Bool) -> [HookCommand] {
        guard let data = text.data(using: .utf8), let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return [] }
        let hooks = root["hooks"] as? [String: Any] ?? root
        var commands: [HookCommand] = []
        for event in events {
            for group in hooks[event] as? [[String: Any]] ?? [] {
                let matcher = group["matcher"] as? String ?? ""
                // {"matcher", "hooks": [{"type": "command", "command", "timeout"}]}, or a command written directly in the group.
                for hook in group["hooks"] as? [[String: Any]] ?? [group] {
                    guard let command = hook["command"] as? String else { continue }
                    if let type = hook["type"] as? String, type != "command" { continue }
                    var made = HookCommand(event: event, matcher: matcher, command: command, project: project, source: source)
                    if let timeout = (hook["timeout"] as? NSNumber)?.doubleValue { made.timeout = min(600, max(1, timeout)) }
                    commands.append(made)
                }
            }
        }
        return commands
    }

    /// Every hook command for `project`: the user's files first, then the project's.
    public static func load(project: URL, home: URL = URL(fileURLWithPath: NSHomeDirectory())) -> [HookCommand] {
        var all: [HookCommand] = []
        func add(_ file: URL, _ fromProject: Bool) {
            guard let data = try? Data(contentsOf: file), data.count <= 1024 * 1024 else { return }
            all += parse(String(decoding: data, as: UTF8.self), source: file.path, project: fromProject)
        }
        add(home.appendingPathComponent(".mason/hooks.json"), false)
        add(home.appendingPathComponent(".claude/settings.json"), false)
        if project.standardizedFileURL.path != home.standardizedFileURL.path {
            add(project.appendingPathComponent(".mason/hooks.json"), true)
            add(project.appendingPathComponent(".claude/settings.json"), true)
            add(project.appendingPathComponent(".claude/settings.local.json"), true)
        }
        return all
    }

    /// Claude Code's names for Mason's tools, so hooks written for it carry over.
    static let aliases: [String: [String]] = [
        "run_shell": ["Bash"], "run_command": ["Bash"], "read_file": ["Read"], "edit_file": ["Edit"], "apply_edits": ["Edit", "MultiEdit"], "write_file": ["Write"],
        "apply_patch": ["Edit"], "search_files": ["Grep"], "list_files": ["Glob", "LS"], "web_fetch": ["WebFetch"], "web_search": ["WebSearch"],
        "update_plan": ["TodoWrite"],
    ]

    /// Whether a matcher covers a tool: empty and "*" match all; otherwise a regular expression or names split by |.
    public static func matches(_ matcher: String, tool: String) -> Bool {
        let pattern = matcher.trimmingCharacters(in: .whitespaces)
        if pattern.isEmpty || pattern == "*" { return true }
        let names = [tool] + (aliases[tool] ?? [])
        if let expression = try? NSRegularExpression(pattern: "^(?:" + pattern + ")$") {
            return names.contains { expression.firstMatch(in: $0, range: NSRange($0.startIndex..., in: $0)) != nil }
        }
        let parts = pattern.split(separator: "|").map { $0.trimmingCharacters(in: .whitespaces) }
        return names.contains { parts.contains($0) }
    }

    /// The commands for `event` whose matcher covers `subject` (the tool, for tool events).
    static func chosen(_ commands: [HookCommand], event: String, subject: String) -> [HookCommand] {
        commands.filter { $0.event == event && (!["PreToolUse", "PostToolUse"].contains(event) || matches($0.matcher, tool: subject)) }
    }

    /// Runs the commands for `event` whose matcher covers `subject` (the tool, for tool events) in `project`, with
    /// `input` on stdin (hook_event_name, cwd and session_id are added). When the request is stopped, the one that runs is
    /// ended and no other is started.
    public static func run(_ commands: [HookCommand], event: String, subject: String = "", input: [String: Any], project: URL, sessionId: String) async -> HookOutcome {
        let chosen = Hooks.chosen(commands, event: event, subject: subject)
        guard !chosen.isEmpty else { return HookOutcome() }
        var body = input
        body["hook_event_name"] = event; body["cwd"] = project.path; body["session_id"] = sessionId
        let data = (try? JSONSerialization.data(withJSONObject: body, options: [.sortedKeys])) ?? Data("{}".utf8)
        let stop = AsyncSignal()
        return await withTaskCancellationHandler { await withCheckedContinuation { continuation in
            DispatchQueue.global().async {
                var outcome = HookOutcome()
                func add(_ text: String, to field: inout String) { field += (field.isEmpty ? "" : "\n") + text }
                for command in chosen where !stop.hasFired {
                    let ran = execute(command.command, input: data, folder: project, seconds: command.timeout,
                                      environment: ["MASON_PROJECT_DIR": project.path, "CLAUDE_PROJECT_DIR": project.path], until: stop)
                    outcome.ran.append(command.command)
                    if ran.timedOut {
                        add("[The \(event) hook \"\(command.command.prefix(80))\" ran past its time limit and was stopped.]", to: &outcome.context)
                        continue
                    }
                    // Exit 2: deny, with stderr as the reason (Claude Code's rule).
                    if ran.code == 2 {
                        outcome.deny = true
                        add((ran.err.isEmpty ? ran.out : ran.err).trimmingCharacters(in: .whitespacesAndNewlines), to: &outcome.reason)
                        continue
                    }
                    let trimmed = ran.out.trimmingCharacters(in: .whitespacesAndNewlines)
                    if let reply = (try? JSONSerialization.jsonObject(with: Data(trimmed.utf8))) as? [String: Any] {
                        var decision = reply["decision"] as? String ?? "", reason = reply["reason"] as? String ?? ""
                        if let specific = reply["hookSpecificOutput"] as? [String: Any] {
                            if let said = specific["permissionDecision"] as? String { decision = said }
                            if let said = specific["permissionDecisionReason"] as? String { reason = said }
                            if let context = specific["additionalContext"] as? String { add(context, to: &outcome.context) }
                        }
                        if let context = reply["additionalContext"] as? String { add(context, to: &outcome.context) }
                        if reply["continue"] as? Bool == false {
                            decision = "deny"
                            if reason.isEmpty { reason = reply["stopReason"] as? String ?? "" }
                        }
                        if decision == "deny" || decision == "block" {
                            outcome.deny = true
                            add(reason.isEmpty ? "A hook refused it." : reason, to: &outcome.reason)
                        } else if decision == "allow" || decision == "approve" {
                            outcome.allow = true
                        }
                    } else if ran.code == 0, !trimmed.isEmpty, ["UserPromptSubmit", "SessionStart"].contains(event) {
                        // Plain output from these events is context, as in Claude Code.
                        add(String(trimmed.prefix(8000)), to: &outcome.context)
                    }
                }
                if outcome.deny { outcome.allow = false }
                continuation.resume(returning: outcome)
            }
        } } onCancel: { stop.fire() }
    }

    final class Collected: @unchecked Sendable { var out = Data(), err = Data() }

    /// One command with /bin/sh in `folder`, `input` on stdin, for at most `seconds`; it and what it started are ended
    /// at the deadline, or when `stop` fires.
    static func execute(_ command: String, input: Data, folder: URL, seconds: TimeInterval, environment: [String: String],
                        until stop: AsyncSignal = AsyncSignal()) -> (code: Int32, out: String, err: String, timedOut: Bool) {
        BrokenPipe.handle()
        let process = Process(), ended = DispatchSemaphore(value: 0)
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = ["-c", command]
        process.currentDirectoryURL = folder
        process.environment = LoginPath.shared.environment.merging(environment) { $1 }
        let stdin = Pipe(), stdout = Pipe(), stderr = Pipe()
        process.standardInput = stdin; process.standardOutput = stdout; process.standardError = stderr
        process.terminationHandler = { _ in ended.signal() }
        do { try process.run() } catch { return (127, "", error.localizedDescription, false) }
        let deadline = DispatchTime.now() + seconds, root = process.processIdentifier, tree = ProcessTree(root: root)
        let collected = Collected(), group = DispatchGroup()
        group.enter()
        DispatchQueue.global().async { collected.out = stdout.fileHandleForReading.readDataToEndOfFile(); group.leave() }
        group.enter()
        DispatchQueue.global().async { collected.err = stderr.fileHandleForReading.readDataToEndOfFile(); group.leave() }
        DispatchQueue.global().async {
            // A hook that does not read stdin closes it early; the write error is ignored.
            try? stdin.fileHandleForWriting.write(contentsOf: input)
            try? stdin.fileHandleForWriting.close()
        }
        func inTime(_ wait: (DispatchTime) -> DispatchTimeoutResult) -> Bool {
            while !stop.hasFired, .now() < deadline { if wait(min(deadline, .now() + 0.1)) == .success { return true } }
            return false
        }
        // One that sends its output elsewhere is at work until it has ended.
        guard inTime(group.wait(timeout:)), inTime(ended.wait(timeout:)) else {
            // Held first, so that it starts nothing more while what it started is ended.
            if process.isRunning { kill(root, SIGSTOP) }
            tree.killAll()
            if process.isRunning { kill(root, SIGKILL) }
            _ = ended.wait(timeout: .now() + 2)
            return (-1, "", "", !stop.hasFired)
        }
        let out = String(decoding: collected.out.prefix(256 * 1024), as: UTF8.self), err = String(decoding: collected.err.prefix(64 * 1024), as: UTF8.self)
        return (process.terminationStatus, out, err, false)
    }

    /// A stable key for the project's hook commands, so approving them once covers them until they change.
    public static func fingerprint(_ commands: [HookCommand]) -> String {
        var hash: UInt64 = 1469598103934665603
        for command in commands where command.project {
            for byte in (command.event + "\u{1f}" + command.matcher + "\u{1f}" + command.command + "\u{1e}").utf8 { hash ^= UInt64(byte); hash = hash &* 1099511628211 }
        }
        return String(format: "%016llx", hash)
    }

    /// The project hook sets the user allowed, by project folder: asked once, and again whenever they change.
    static func approvals(_ home: URL) -> SavedFile<[String: String]> { SavedFile(home.appendingPathComponent("hooks-approved.json")) }
    public static func approved(_ project: String, fingerprint: String, home: URL) -> Bool {
        let saved = (try? approvals(home).read()) ?? [:]
        return saved[project] == fingerprint
    }
    public static func approve(_ project: String, fingerprint: String, home: URL) {
        guard var saved = try? approvals(home).toChange() ?? [:] else { return }
        saved[project] = fingerprint
        if let data = try? JSONEncoder().encode(saved) { try? approvals(home).write(data) }
    }
}
