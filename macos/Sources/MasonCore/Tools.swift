import Foundation

/// Named commands a project defines in `mason.workflows.json`, such as its tests or its linter:
/// `{"version": 1, "workflows": {"test": {"executable": "python3", "arguments": ["-m", "unittest"], "directory": "."}}}`
public struct ProjectWorkflows {
    public struct Workflow: Equatable {
        public let executable: String
        public let arguments: [String]
        public let directory: String
        /// When the workflow runs by itself as a hook: afterPlan, afterEdit, beforeVerify.
        public var events: [String] = []
    }
    public let workflows: [String: Workflow]

    /// What a run says when their file can't be read and it goes on without them (docs/design/review-fixes.md §7).
    static func unread(_ workspace: Workspace) -> String? {
        do { _ = try load(workspace); return nil } catch { return "This project's workflows were left out. \(error)" }
    }

    /// Why a text isn't JSON, with the line where it stops being that. A Mac's Foundation names the line; the one the tests
    /// have on Linux names the character.
    private static func broken(_ text: Data, _ error: Error) -> MasonError {
        let told = (error as NSError).userInfo["NSDebugDescription"] as? String ?? ""
        func number(after word: String) -> Int? {
            told.range(of: " \(word) [0-9]+", options: .regularExpression).flatMap { Int(told[$0].dropFirst(word.count + 2)) }
        }
        let read = number(after: "character").map { text.prefix($0) } ?? (text.isEmpty || told.contains("end of file") ? text : nil)
        let line = number(after: "line") ?? read.map { 1 + $0.filter { $0 == UInt8(ascii: "\n") }.count }
        return MasonError((line.map { "Line \($0) of " } ?? "") + "mason.workflows.json is not valid JSON.")
    }

    public static func load(_ workspace: Workspace) throws -> ProjectWorkflows {
        guard workspace.exists("mason.workflows.json") else { return ProjectWorkflows(workflows: [:]) }
        let text = Data(try workspace.read("mason.workflows.json").utf8), written: Any
        do { written = try JSONSerialization.jsonObject(with: text, options: .fragmentsAllowed) } catch { throw broken(text, error) }
        guard let object = written as? [String: Any], object["version"] as? Int == 1, let listed = object["workflows"] as? [String: Any], listed.count <= 24 else {
            throw MasonError("mason.workflows.json must be version 1 with at most 24 workflows.")
        }
        var found: [String: Workflow] = [:]
        for (name, value) in listed {
            let which = "The workflow \(name.count > 60 ? name.prefix(60) + "…" : name) in mason.workflows.json "
            // A field that is null is one that was left out. One that isn't what it should be is said, or a check the project
            // asks for would be skipped without a word.
            guard name.range(of: #"^[A-Za-z][A-Za-z0-9_-]{0,49}$"#, options: .regularExpression) != nil, let item = (value as? [String: Any])?.filter({ !($0.value is NSNull) }),
                  let executable = item["executable"] as? String, !executable.trimmingCharacters(in: .whitespaces).isEmpty,
                  let arguments = (item["arguments"] ?? [String]()) as? [String], arguments.count <= 40, !arguments.contains(where: { $0.count > 4000 }),
                  let directory = (item["directory"] ?? ".") as? String, var events = (item["events"] ?? [String]()) as? [String], let before = (item["beforeVerify"] ?? false) as? Bool else {
                throw MasonError(which + "is not valid.")
            }
            if directory != "." { do { _ = try workspace.resolve(directory) } catch { throw MasonError(which + "runs in a folder that is not in this project.") } }
            if before, !events.contains("beforeVerify") { events.append("beforeVerify") }
            guard events.allSatisfy({ ["afterPlan", "afterEdit", "beforeVerify"].contains($0) }) else { throw MasonError(which + "names an event other than afterPlan, afterEdit or beforeVerify.") }
            found[name] = Workflow(executable: executable, arguments: arguments, directory: directory, events: events)
        }
        return ProjectWorkflows(workflows: found)
    }

    /// A word quoted so the shell passes it on exactly.
    static func quoted(_ word: String) -> String { "'" + word.replacingOccurrences(of: "'", with: "'\\''") + "'" }

    /// The shell command that runs a workflow from the project folder.
    public static func commandLine(_ workflow: Workflow) -> String {
        let command = ([workflow.executable] + workflow.arguments).map(quoted).joined(separator: " ")
        return workflow.directory == "." ? command : "cd \(quoted(workflow.directory)) && \(command)"
    }
    /// The same command as the saved rules read it: the shell only hands on the words, each in quotes.
    static func asked(_ workflow: Workflow, in project: String) -> RuleCommand {
        .program([workflow.executable] + workflow.arguments, folder: workflow.directory == "." ? project : project + "/" + workflow.directory, project: project)
    }
}

/// One skill as the lists show it: where it came from, whether it is switched on, and whether another skill of the
/// same name hides it.
public struct SkillEntry: Equatable {
    public let name: String
    /// The front matter's description, or "No description".
    public let description: String
    public let body: String
    /// The short source: project, .claude, .agents or "bundle NAME".
    public let origin: String
    /// Where its SKILL.md is, relative to the project for a project skill (.mason/skills/NAME/SKILL.md).
    public let source: String
    /// The SKILL.md file itself.
    public let file: URL
    /// The skill that hides this one, as "Hidden by .mason/skills/NAME", or nil when this one is used.
    public let hiddenBy: String?
    /// False when the project's policy switches it off.
    public let enabled: Bool
    public var shadowed: Bool { hiddenBy != nil }
    /// The word the CLI shows: on, off or hidden.
    public var state: String { shadowed ? "hidden" : enabled ? "on" : "off" }
    var definition: Definition { Definition(name: name, description: description, body: body, source: source, fields: [:]) }
}

/// Instructions for particular kinds of work, each in `NAME/SKILL.md`: the project's `.mason/skills`, then
/// `.claude/skills` and `.agents/skills`, then the skills of installed bundles. The first of a name wins; the others are
/// kept in the list as hidden. The agent sees the enabled ones' names and descriptions and reads one when it needs it.
public enum Skills {
    static let folders = [".mason/skills", ".claude/skills", ".agents/skills"]
    static let origins = ["project", ".claude", ".agents"]
    public static let maxPerFolder = 64, maxFileBytes = 256 * 1024
    public static let noDescription = "No description"

    /// A skill's name: a letter or digit, then up to 47 letters, digits, '.', '_' or '-'.
    public static func validName(_ name: String) -> Bool { name.range(of: #"^[A-Za-z0-9][A-Za-z0-9_.-]{0,47}$"#, options: .regularExpression) != nil }

    /// A parsed SKILL.md. The name is the folder's; the description comes from the front matter only.
    static func parse(name: String, text: String) -> (description: String, body: String) {
        let parsed = Customization.parse(name: name, text: text, source: "")
        let described = (parsed.fields["description"] ?? "").trimmingCharacters(in: .whitespaces)
        return (described.isEmpty ? noDescription : String(described.prefix(300)), parsed.body)
    }

    /// Every skill, hidden ones included, in precedence order.
    public static func all(_ workspace: Workspace, home: URL = DataHome.url) -> [SkillEntry] {
        let disabled = Set((Policies.load(home: home, workspace: workspace.project)?.disabledSkills ?? []).map { $0.lowercased() })
        var found: [SkillEntry] = []
        var winners: [String: String] = [:]
        func add(name: String, text: String, origin: String, source: String, file: URL) {
            let key = name.lowercased()
            let parsed = parse(name: name, text: text)
            found.append(SkillEntry(name: name, description: parsed.description, body: parsed.body, origin: origin, source: source, file: file,
                                    hiddenBy: winners[key].map { "Hidden by " + $0 }, enabled: !disabled.contains(key)))
            if winners[key] == nil { winners[key] = origin.hasPrefix("bundle ") ? origin + "/" + name : (source as NSString).deletingLastPathComponent }
        }
        for (index, folder) in folders.enumerated() {
            let root = workspace.root.appendingPathComponent(folder)
            let names = ((try? FileManager.default.contentsOfDirectory(atPath: root.path)) ?? []).filter(validName).sorted { $0.lowercased() < $1.lowercased() }.prefix(maxPerFolder)
            for name in names {
                let relative = "\(folder)/\(name)/SKILL.md"
                // Read through the workspace, so a link out of the project is refused.
                guard let data = try? workspace.data(relative), data.count <= maxFileBytes, let text = try? workspace.read(relative) else { continue }
                add(name: name, text: text, origin: origins[index], source: relative, file: root.appendingPathComponent(name).appendingPathComponent("SKILL.md"))
            }
        }
        for bundle in Bundles.list(home: home) {
            let root = bundle.folder.appendingPathComponent("skills")
            let names = ((try? FileManager.default.contentsOfDirectory(atPath: root.path)) ?? []).filter(validName).sorted { $0.lowercased() < $1.lowercased() }.prefix(maxPerFolder)
            for name in names {
                let file = root.appendingPathComponent(name).appendingPathComponent("SKILL.md")
                guard let data = try? Data(contentsOf: file), data.count <= maxFileBytes else { continue }
                add(name: name, text: String(decoding: data, as: UTF8.self), origin: "bundle " + bundle.name, source: "bundle \(bundle.name) \(bundle.version)", file: file)
            }
        }
        return found
    }

    /// The skills the agent may use: each name once, the winner of its name, and not switched off.
    public static func list(_ workspace: Workspace, home: URL = DataHome.url) -> [Definition] {
        all(workspace, home: home).filter { !$0.shadowed && $0.enabled }.sorted { $0.name.lowercased() < $1.name.lowercased() }.map(\.definition)
    }

    /// The skill a name means: the one that wins that name.
    public static func named(_ name: String, in workspace: Workspace, home: URL = DataHome.url) -> SkillEntry? {
        all(workspace, home: home).first { !$0.shadowed && $0.name.lowercased() == name.lowercased() }
    }

    /// The lines the system prompt lists the enabled skills with.
    public static func promptLines(_ skills: [Definition]) -> String {
        skills.map { "- \($0.name): \($0.description)" }.joined(separator: "\n") + "\nCall read_skill with the name before doing work a skill covers."
    }

    /// What read_skill returns, or the reason it refuses.
    public static func read(_ name: String, workspace: Workspace, home: URL = DataHome.url) throws -> String {
        let everything = all(workspace, home: home)
        guard let skill = everything.first(where: { !$0.shadowed && $0.name.lowercased() == name.lowercased() }) else {
            let names = everything.filter { !$0.shadowed && $0.enabled }.map(\.name)
            throw MasonError("No skill named \(name). Skills: " + (names.isEmpty ? "none" : names.joined(separator: ", ")))
        }
        guard skill.enabled else { throw MasonError("The skill \(skill.name) is switched off for this project.") }
        return "Skill \(skill.name) (\(skill.source)):\n" + skill.body
    }

    /// The text a new skill starts with.
    public static func template(name: String, description: String) -> String {
        "---\nname: \(name)\ndescription: \(description)\n---\n\n# \(name)\n\n## When to use\n\n## Steps\n\n"
    }

    /// Makes `.mason/skills/NAME/SKILL.md` from the template and returns the file.
    @discardableResult
    public static func create(_ name: String, description: String = "", workspace: Workspace) throws -> URL {
        guard validName(name) else { throw MasonError("A skill name starts with a letter or digit and has up to 48 letters, digits, '.', '_' or '-'.") }
        let existing = ((try? FileManager.default.contentsOfDirectory(atPath: workspace.root.appendingPathComponent(".mason/skills").path)) ?? [])
        guard !existing.contains(where: { $0.lowercased() == name.lowercased() }) else { throw MasonError("A skill named \(name) already exists in .mason/skills.") }
        let described = description.replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespaces)
        let relative = ".mason/skills/\(name)/SKILL.md"
        try workspace.write(relative, template(name: name, description: described))
        return try workspace.resolve(relative)
    }

    /// Switches a skill on or off for this project through its policy's disabledSkills.
    public static func set(_ name: String, on: Bool, workspace: Workspace, home: URL = DataHome.url) throws -> String {
        let everything = all(workspace, home: home)
        guard let skill = everything.first(where: { $0.name.lowercased() == name.lowercased() }) else { throw MasonError("No skill named \(name). /skills lists them.") }
        try Policies.update(home: home, workspace: workspace) { policy in
            var names = (policy.disabledSkills ?? []).filter { $0.lowercased() != skill.name.lowercased() }
            if !on { names.append(skill.name) }
            policy.disabledSkills = names.isEmpty ? nil : names.sorted()
        }
        return "\(skill.name) is \(on ? "on" : "off") for this project."
    }

    /// The rows /skills prints.
    public static func listing(_ workspace: Workspace, home: URL = DataHome.url) -> String {
        let everything = all(workspace, home: home)
        guard !everything.isEmpty else { return "No skills yet. /skills new NAME makes one in .mason/skills." }
        let width = min(28, max(12, everything.map(\.name.count).max() ?? 12))
        let problem = Policies.problem(home: home, workspace: workspace.project).map { $0 + "\n" } ?? ""
        return problem + everything.map { skill in
            skill.name.padding(toLength: width, withPad: " ", startingAt: 0) + "  " + skill.state.padding(toLength: 6, withPad: " ", startingAt: 0) + "  "
                + skill.origin.padding(toLength: 14, withPad: " ", startingAt: 0) + "  " + (skill.hiddenBy ?? skill.description)
        }.joined(separator: "\n")
    }

    public static let usage = """
        /skills                     Every skill: on, off or hidden, where it comes from and what it is for
        /skills show NAME           The path and the whole SKILL.md
        /skills new NAME [about]    Make .mason/skills/NAME/SKILL.md and open it
        /skills on NAME · off NAME  Switch a skill on or off for this project
        /skill NAME [request]       Run a request with the skill
        """

    /// The /skills command, shared by the command line and the app. `new` returns the new file's path as its last line.
    public static func command(_ rest: String, workspace: Workspace, home: URL = DataHome.url) throws -> String {
        let words = rest.split(separator: " ", maxSplits: 2, omittingEmptySubsequences: true).map(String.init)
        guard let verb = words.first?.lowercased() else { return listing(workspace, home: home) }
        let name = words.count > 1 ? words[1] : ""
        switch verb {
        case "show":
            guard !name.isEmpty else { throw MasonError("Use /skills show NAME.") }
            guard let skill = all(workspace, home: home).first(where: { $0.name.lowercased() == name.lowercased() }) else { throw MasonError("No skill named \(name). /skills lists them.") }
            let text = (try? String(contentsOf: skill.file, encoding: .utf8)) ?? skill.body
            return skill.file.path + "\n\n" + text
        case "new":
            guard !name.isEmpty else { throw MasonError("Use /skills new NAME [description].") }
            let file = try create(name, description: words.count > 2 ? words[2] : "", workspace: workspace)
            return "Made " + file.path
        case "on", "off":
            guard !name.isEmpty else { throw MasonError("Use /skills \(verb) NAME.") }
            return try set(name, on: verb == "on", workspace: workspace, home: home)
        default:
            return usage
        }
    }

    /// The request /skill NAME REQUEST sends: the skill's body in front of the request.
    public static func request(_ name: String, request: String, workspace: Workspace, home: URL = DataHome.url) throws -> String {
        guard let skill = named(name, in: workspace, home: home) else { throw MasonError("No skill named \(name). /skills lists them.") }
        guard skill.enabled else { throw MasonError("The skill \(skill.name) is switched off for this project.") }
        return "Follow the skill \(skill.name):\n\n\(skill.body)\n\nRequest: \(request)"
    }
}

/// An outline of a project for the model: each source file with its size and the top-level things it defines.
public enum RepositoryMap {
    static let maxFiles = 400, maxBytes = 48 * 1024

    /// One pattern per family of languages; each captures the name being defined.
    static let patterns: [(extensions: Set<String>, pattern: String)] = [
        (["py"], #"^(?:async\s+)?(?:def|class)\s+([A-Za-z_][A-Za-z0-9_]*)"#),
        (["js", "jsx", "ts", "tsx", "mjs", "cjs"], #"^(?:export\s+)?(?:default\s+)?(?:async\s+)?(?:function\*?|class|interface|type|enum|const)\s+([A-Za-z_$][A-Za-z0-9_$]*)"#),
        (["swift"], #"^(?:public\s+|private\s+|internal\s+|fileprivate\s+|open\s+|final\s+|static\s+)*(?:func|class|struct|enum|protocol|extension|actor)\s+([A-Za-z_][A-Za-z0-9_.]*)"#),
        (["go"], #"^(?:func\s+(?:\([^)]*\)\s*)?|type\s+)([A-Za-z_][A-Za-z0-9_]*)"#),
        (["rs"], #"^(?:pub(?:\([a-z]+\))?\s+)?(?:async\s+)?(?:fn|struct|enum|trait|impl|mod)\s+([A-Za-z_][A-Za-z0-9_]*)"#),
        (["c", "h", "cc", "cpp", "cxx", "hpp", "hh"], #"^(?:class|struct|enum(?:\s+class)?|namespace)\s+([A-Za-z_][A-Za-z0-9_]*)"#),
        (["cs", "java", "kt"], #"^\s{0,8}(?:public|internal|private|protected)\s+(?:static\s+|final\s+|sealed\s+|abstract\s+|partial\s+|data\s+)*(?:class|interface|enum|record|struct|object|fun)\s+([A-Za-z_][A-Za-z0-9_]*)"#),
        (["rb"], #"^\s{0,4}(?:def|class|module)\s+([A-Za-z_][A-Za-z0-9_.?!]*)"#),
        (["php"], #"^\s{0,4}(?:abstract\s+|final\s+)?(?:function|class|interface|trait)\s+([A-Za-z_][A-Za-z0-9_]*)"#),
    ]

    public static func outline(_ workspace: Workspace, under folder: String = ".") throws -> String {
        let listing = try workspace.files(under: folder, limit: maxFiles)
        var lines: [String] = []
        var size = 0
        var shown = 0
        for path in listing.paths {
            let kind = (path as NSString).pathExtension.lowercased()
            var entry = path
            if let text = try? workspace.read(path) {
                let rows = text.split(separator: "\n", omittingEmptySubsequences: false)
                entry += "  (\(rows.count) lines)"
                if let pattern = patterns.first(where: { $0.extensions.contains(kind) })?.pattern, let expression = try? NSRegularExpression(pattern: pattern) {
                    var names: [String] = []
                    for row in rows where names.count < 40 {
                        let line = String(row.prefix(300))
                        guard let match = expression.firstMatch(in: line, range: NSRange(line.startIndex..., in: line)), match.numberOfRanges > 1, let range = Range(match.range(at: 1), in: line) else { continue }
                        names.append(String(line[range]))
                    }
                    if !names.isEmpty { entry += ": " + names.joined(separator: ", ") }
                }
            }
            if size + entry.utf8.count > maxBytes { break }
            lines.append(entry); size += entry.utf8.count + 1; shown += 1
        }
        if lines.isEmpty { return "No files." }
        var footer = ""
        if shown < listing.paths.count || listing.truncated { footer = "\n[\(shown) files shown. Map a subfolder to see more.]" }
        return lines.joined(separator: "\n") + footer
    }
}

/// Programs the agent starts and leaves running during one request: a dev server, a watcher, a long test run.
/// Every job is stopped when the request ends.
final class Jobs: @unchecked Sendable {
    final class Job {
        let command: String
        let output = OutputBuffer(limit: 256 * 1024)
        var task: Task<CommandResult?, Never>?
        var result: CommandResult?
        var failure: String?
        /// The writing end of the program's standard input, for a terminal whose input is still open.
        var input: FileHandle?
        let interactive: Bool
        init(command: String, interactive: Bool) { self.command = command; self.interactive = interactive }
    }
    private let lock = NSLock()
    private var jobs: [String: Job] = [:]
    static let maxRunning = 3, maxTotal = 24
    static let timeout: TimeInterval = 30 * 60

    private func locked<T>(_ body: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return body() }

    /// `interactive` gives the program a standard input that `send` writes lines to. `home` and `journal` are as in `Shell.run`.
    func start(_ command: String, workspace: Workspace, sandboxed: Bool, interactive: Bool = false, home: URL? = nil, journal: URL? = nil) throws -> String {
        let id = String(UUID().uuidString.prefix(8)).lowercased()
        let job = Job(command: command, interactive: interactive)
        var reading: FileHandle?
        if interactive {
            let pipe = Pipe()
            reading = pipe.fileHandleForReading
            job.input = pipe.fileHandleForWriting
            let descriptor = pipe.fileHandleForWriting.fileDescriptor
            // A line sent to a program that stopped reading must fail as an error, not block or end Mason.
            _ = fcntl(descriptor, F_SETFL, fcntl(descriptor, F_GETFL) | O_NONBLOCK)
            BrokenPipe.handle()
        }
        let standardInput = reading
        let problem: String? = locked {
            if jobs.count >= Jobs.maxTotal { return "This request has started \(Jobs.maxTotal) jobs already." }
            if jobs.values.filter({ $0.result == nil && $0.failure == nil }).count >= Jobs.maxRunning { return "Three jobs are running. Stop one before starting another." }
            if jobs.values.contains(where: { $0.command == command && $0.result == nil && $0.failure == nil }) { return "That command is already running as a job. Poll or stop it." }
            jobs[id] = job
            return nil
        }
        if let problem { try? reading?.close(); try? job.input?.close(); throw MasonError(problem) }
        job.task = Task { [self] in
            do {
                let result = try await Shell.run(command, in: workspace, sandboxed: sandboxed, timeout: Jobs.timeout, input: standardInput, home: home, journal: journal) { job.output.append($0) }
                locked { job.result = result; try? job.input?.close(); job.input = nil }
                return result
            } catch {
                locked {
                    job.failure = error is CancellationError ? "stopped" : ((error as? MasonError)?.description ?? error.localizedDescription)
                    try? job.input?.close(); job.input = nil
                }
                return nil
            }
        }
        return id
    }

    /// Writes one line to a terminal's standard input, and closes the input when `eof` is set.
    func send(_ id: String, text: String, eof: Bool) throws -> String {
        guard let job = locked({ jobs[id] }) else { throw MasonError("No terminal \(id) in this request. Jobs: " + locked { jobs.keys.sorted().joined(separator: ", ") }) }
        guard job.interactive else { throw MasonError("Job \(id) was started with start_job and reads no input. Use start_terminal for a program you need to answer.") }
        guard text.utf8.count <= 4000, !text.contains("\n"), !text.contains("\0") else { throw MasonError("terminal_input sends one line of up to 4,000 bytes.") }
        let (ended, handle): (Bool, FileHandle?) = locked { (job.result != nil || job.failure != nil, job.input) }
        if ended { throw MasonError("Terminal \(id) has ended. Read what it printed with terminal_status.") }
        guard let handle else { throw MasonError("The input of terminal \(id) is already closed.") }
        if !text.isEmpty || !eof {
            let bytes = Array((text + "\n").utf8)
            var sent = 0
            while sent < bytes.count {
                let count = bytes[sent...].withUnsafeBytes { write(handle.fileDescriptor, $0.baseAddress, $0.count) }
                if count <= 0 { throw MasonError(errno == EAGAIN ? "The program in terminal \(id) is not reading its input." : "The program in terminal \(id) has closed its input.") }
                sent += count
            }
        }
        if eof { locked { try? job.input?.close(); job.input = nil } }
        return eof ? "Sent, and closed the input of terminal \(id). Read what it prints with terminal_status." : "Sent to terminal \(id). Read what it prints with terminal_status."
    }

    /// The job's state and the end of its output so far. `stop` ends it first; otherwise waits up to `waitMs` for it to finish.
    func observe(_ id: String, stop: Bool, waitMs: Int) async throws -> String {
        guard let job = locked({ jobs[id] }) else { throw MasonError("No job \(id) in this request. Jobs: " + locked { jobs.keys.sorted().joined(separator: ", ") }) }
        guard (0...10_000).contains(waitMs) else { throw MasonError("wait_ms must be between 0 and 10000.") }
        if stop { job.task?.cancel(); _ = await job.task?.value }
        else if waitMs > 0 {
            let deadline = Date().addingTimeInterval(Double(waitMs) / 1000)
            while Date() < deadline, locked({ job.result == nil && job.failure == nil }) { try await Task.sleep(nanoseconds: 50_000_000) }
        }
        let (result, failure) = locked { (job.result, job.failure) }
        let text = job.output.snapshot().0
        let tail = text.count > 8000 ? "[… earlier output omitted]\n" + String(text.suffix(8000)) : text
        let state = result.map { "exited \($0.exitCode)" + ($0.timedOut ? " (stopped at the 30 minute limit)" : "") } ?? failure ?? "running"
        return "job \(id): \(state)\n" + tail
    }

    func stopAll() async {
        let all = locked { Array(jobs.values) }
        for job in all { job.task?.cancel() }
        for job in all { _ = await job.task?.value }
        locked { jobs = [:] }
    }

    var isEmpty: Bool { locked { jobs.isEmpty } }
}

extension Agent {
    /// Tools beyond the basic file and shell ones. Which of them a request is offered depends on the session and the project.
    static func extraTools(session: Session, workspace: Workspace, presents: Bool = false, home: URL = DataHome.url, aboutPage: Bool = true) -> [ToolSpec] {
        func schema(_ properties: [String: Any], required: [String]) -> [String: Any] {
            ["type": "object", "properties": properties, "required": required, "additionalProperties": false]
        }
        let text: [String: Any] = ["type": "string"]
        var tools = [
            // read_lines is still accepted, but read_file with offset and limit is what is offered (harness-speed.md §3).
            ToolSpec(name: "git_status", description: "Show the Git branch and which files are changed, staged or untracked.", parameters: schema([:], required: [])),
            ToolSpec(name: "delegate_readonly", description: "Ask one question about 1 to 8 named files in a separate context that can only read them. Returns findings, each citing a line and quoting it; Mason checks every quote against the file. Up to 4 times per request. Use it to keep long files out of this conversation.",
                     parameters: schema(["question": text, "paths": ["type": "array", "items": text, "minItems": 1, "maxItems": 8]], required: ["question", "paths"])),
        ]
        tools.append(ToolSpec(name: "ask_user", description: Asks.askDescription,
                              parameters: schema(["question": text,
                                                  "options": ["type": "array", "minItems": 2, "maxItems": 4, "items": ["type": "string", "minLength": 1, "maxLength": Asks.optionLimit] as [String: Any],
                                                              "description": "Optional: 2–4 short answers the user can pick."] as [String: Any],
                                                  "recommended": ["type": "integer", "minimum": 1, "maximum": 4, "description": "Optional, only with options: the 1-based number of the answer you suggest."] as [String: Any]],
                                                 required: ["question"])))
        // At Plan the model asks for more access instead of telling the user to change it (docs/design/asks.md §2).
        if session.askOnly || session.permission == .readOnly {
            tools.append(ToolSpec(name: "request_access", description: Asks.accessDescription,
                                  parameters: schema(["reason": ["type": "string", "minLength": 1, "description": "What the request needs to change and why."] as [String: Any]], required: ["reason"])))
        }
        tools.append(ToolSpec(name: "suggest_note", description: "Suggest one short, lasting fact about this project for the user to remember (a convention they corrected, the command that runs the tests, where something lives). The user decides whether to keep it; nothing is saved by this call. At most once per request; never secrets or one-off details.",
                              parameters: schema(["text": ["type": "string", "minLength": 1, "maxLength": ProjectNotes.textLimit] as [String: Any]], required: ["text"])))
        tools.append(ToolSpec(name: "find_symbol", description: Agent.findSymbolDescription,
                              parameters: schema(["name": ["type": "string", "description": "Optional: the identifier, or a qualified name such as Cart.total."],
                                                  "path": ["type": "string", "description": "Optional: a folder to look in, or the file line is in. Relative to the project."],
                                                  "line": ["type": "integer", "minimum": 1, "description": "Optional, with path: a 1-based line of that file, to ask the language server about."],
                                                  "kind": ["type": "string", "enum": Agent.symbolKinds, "description": "Optional: definition (the default), references, tests or diagnostics."]], required: [])))
        if presents {
            tools.append(ToolSpec(name: "open_file", description: "Show the user one of the project's files in the app's file viewer, at a line. Use it to point at the code you are talking about. It does not read the file for you.",
                                  parameters: schema(["path": text, "line": ["type": "integer", "minimum": 1]], required: ["path", "line"])))
            tools.append(ToolSpec(name: "open_preview", description: "Show the user one of the project's HTML pages in the app's Website tab, so they can look at it and pick elements to tell you about.",
                                  parameters: schema(["path": text], required: ["path"])))
        }
        let readOnly = session.askOnly || session.permission == .readOnly
        if !readOnly {
            tools.append(ToolSpec(name: "delegate_task", description: "Hand one well-described task to a helper: the same model in a fresh context that sees only the task, the files it may change (with their current content) and the project's notes. It may read any file but change only the files you list, with the same permissions as this run. \(HelperWords.stepLimit.map { "It runs up to \($0) steps and " } ?? "It ")returns a JSON report: done, summary, files_changed, checks, caught, steps. Use it for a self-contained change so this conversation stays short.",
                                  parameters: schema(["task": ["type": "string", "minLength": 1, "maxLength": 2000, "description": "What to do and what done looks like."] as [String: Any],
                                                      "files": ["type": "array", "items": text, "minItems": 1, "maxItems": HelperWords.fileLimit, "description": "Project paths the helper may change."] as [String: Any],
                                                      "check": ["type": "string", "maxLength": 500, "description": "Optional: how to verify, such as a page or a command."] as [String: Any]], required: ["task", "files"])))
            tools.append(ToolSpec(name: "start_job", description: "Start a long-running shell command (a server, a watcher, a long test run) and return at once with a job id. Read it with poll_job. Jobs stop when the request ends.",
                                  parameters: schema(["command": text], required: ["command"])))
            tools.append(ToolSpec(name: "poll_job", description: "Read a job's state and recent output, waiting up to wait_ms for it to finish.",
                                  parameters: schema(["id": text, "wait_ms": ["type": "integer", "minimum": 0, "maximum": 10000]], required: ["id", "wait_ms"])))
            tools.append(ToolSpec(name: "stop_job", description: "Stop a job and return its output.", parameters: schema(["id": text], required: ["id"])))
            tools.append(ToolSpec(name: "start_terminal", description: "Start a program you need to answer line by line (a prompt, a REPL, an installer's questions) and return at once with an id. Send lines with terminal_input and read output with terminal_status. It is line-oriented, not a screen: full-screen programs do not work, and some programs hold their output back until they exit. It stops when the request ends.",
                                  parameters: schema(["command": text], required: ["command"])))
            tools.append(ToolSpec(name: "terminal_input", description: "Send one line to a terminal started with start_terminal. Set eof to true to close its input after the line (use an empty text to only close it).",
                                  parameters: schema(["id": text, "text": text, "eof": ["type": "boolean"]], required: ["id", "text", "eof"])))
            tools.append(ToolSpec(name: "terminal_status", description: "Read a terminal's state and recent output, waiting up to wait_ms for it to finish.",
                                  parameters: schema(["id": text, "wait_ms": ["type": "integer", "minimum": 0, "maximum": 10000]], required: ["id", "wait_ms"])))
            tools.append(ToolSpec(name: "terminal_stop", description: "Stop a terminal and return its output.", parameters: schema(["id": text], required: ["id"])))
            if let workflows = try? ProjectWorkflows.load(workspace), !workflows.workflows.isEmpty {
                tools.append(ToolSpec(name: "run_workflow", description: "Run one of the project's named workflows: " + workflows.workflows.keys.sorted().joined(separator: ", ") + ".",
                                      parameters: schema(["name": text], required: ["name"])))
            }
        }
        // The browser is offered wherever one is installed, as on Windows and Linux (design-tools.md §9.2). `aboutPage`
        // is kept for callers that still pass it.
        if BrowserCheck.findBrowser() != nil {
            tools.append(ToolSpec(name: "browse_page", description: Agent.browseDescription,
                                  parameters: schema(["url": ["type": "string", "description": "The page's path in the project, such as index.html."],
                                                      "steps": ["type": "array", "maxItems": 40, "items": ["type": "object"] as [String: Any], "description": "The steps, in order. Use [] to only load the page."] as [String: Any]],
                                                     required: ["url", "steps"])))
        }
        // Looking at design frames: in the Design group, loaded from the start when the project has design/ or the
        // request is about design (design-tools.md §3).
        tools.append(DesignRender.spec())
        if Bundles.hasDocuments(home: home, workspace: workspace) {
            tools.append(ToolSpec(name: "read_documentation", description: "Look something up in the documentation that comes with this project (.mason/docs) and with the bundles the user installed. Give a few words; it returns the sections that mention them, each with where it came from, so you can cite it.", parameters: schema(["query": text], required: ["query"])))
        }
        if !Skills.all(workspace, home: home).isEmpty {
            tools.append(ToolSpec(name: "read_skill", description: "Read the project's instructions for one kind of work, by skill name.", parameters: schema(["name": text], required: ["name"])))
        }
        return tools
    }

    /// Carries out one of the extra tools. Returns nil when the tool is not one of them.
    func performExtra(_ call: ToolCall, arguments: [String: Any], in workspace: Workspace, session: inout Session) async throws -> (Activity.State, String)? {
        func text(_ key: String) -> String? { arguments[key] as? String }
        func number(_ key: String) -> Int? { Agent.integer(arguments[key]) }
        let readOnly = session.askOnly || session.permission == .readOnly
        let sandboxed = session.permission == .auto
        switch call.name {
        case "read_lines":
            // Kept for saved sessions and models that learned it: read_file with offset and limit does the same.
            guard let path = text("path"), let start = number("start"), let count = number("count"), start >= 1, (1...200).contains(count) else { throw MasonError("read_lines needs a path, a start line of 1 or more, and a count of 1 to 200.") }
            let shown = try Agent.readPart(path, offset: start, limit: count, workspace: workspace)
            if let whole = shown.text { seen[Agent.scopePath(path, workspace: workspace)] = whole }
            return (.completed, shown.result)

        case "repository_map":
            if let query = text("query")?.trimmingCharacters(in: .whitespaces), !query.isEmpty {
                return (.completed, RepositoryMap.report(try RepositoryMap.query(workspace, query, under: text("path") ?? "."), query: query))
            }
            return (.completed, try RepositoryMap.outline(workspace, under: text("path") ?? "."))

        case "open_file", "open_preview":
            guard let present else { throw MasonError("Nothing here can show that to the user.") }
            guard let path = text("path"), workspace.exists(path) else { throw MasonError("\(text("path") ?? "That") is not a file in the project.") }
            if call.name == "open_preview" {
                guard ["html", "htm"].contains((path as NSString).pathExtension.lowercased()) else { throw MasonError("open_preview shows an HTML page of the project.") }
                present("page", path, 1)
                return (.completed, "Showing \(path) to the user in the Website tab.")
            }
            let line = max(1, number("line") ?? 1)
            present("file", path, line)
            return (.completed, "Showing \(path) at line \(line) to the user.")

        case "ask_user":
            // Never refused for its length (agent-loop.md §6); the app shortens a long one for display.
            guard let question = text("question")?.trimmingCharacters(in: .whitespacesAndNewlines), !question.isEmpty else { throw MasonError("ask_user needs a question.") }
            let answers = try Asks.options(arguments["options"], recommended: arguments["recommended"])
            // Nobody watches this run: the model decides and says what it assumed (agent-loop.md §12).
            if unattended { return (.completed, Asks.nobodyToAsk) }
            pendingAsk = OpenAsk(kind: .question, question: question, options: answers.options, recommended: answers.recommended)
            return (.completed, Asks.askedResult)

        case "request_access":
            guard readOnly else { throw MasonError("request_access is only for Plan; this session can already change files.") }
            if unattended { _ = try Asks.reason(arguments["reason"]); return (.completed, Asks.nobodyToAsk) }
            pendingAsk = OpenAsk(kind: .access, question: try Asks.reason(arguments["reason"]))
            return (.completed, Asks.accessResult)

        case "suggest_note":
            guard !noteSuggested else { throw MasonError("Only one note can be suggested per request.") }
            let suggested = (text("text") ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
            if let problem = ProjectNotes.suggestionProblem(suggested, workspace: workspace.project, home: settingsHome) { throw MasonError(problem) }
            noteSuggested = true
            session.suggestedNote = NoteSuggestion(text: suggested, turn: session.turns.last?.id)
            return (.completed, "Shown to the user, who decides whether to keep it. Continue with the request.")

        case "navigate_code":
            guard let symbol = text("symbol"), let mode = text("mode") else { throw MasonError("navigate_code needs a symbol and a mode.") }
            return (.completed, CodeNavigation.report(try CodeNavigation.query(workspace, directory: text("path") ?? ".", symbol: symbol, mode: mode), symbol: symbol, mode: mode))

        case "inspect_symbol":
            guard let path = text("path"), let line = number("line"), let column = number("column"), let mode = text("mode") else { throw MasonError("inspect_symbol needs a path, a line, a column and a mode.") }
            let kind = LanguageServers.kind(of: path)
            if !SymbolService.python.contains(kind), !SymbolService.script.contains(kind) {
                guard let server = LanguageServers.server(for: kind, home: settingsHome, in: workspace) else {
                    sayServersUnread(&session)
                    throw MasonError("No language server for .\(kind) files was found on this computer. Use find_symbol with a name for text matches.")
                }
                // A language server reads the project and may run its build, so it is started the way a command is.
                if readOnly { throw MasonError(AccessLevel.planLanguageServer) }
                if !sandboxed, languageAnswers[server.name] != true {
                    let detail = "Starts \(server.command.joined(separator: " ")) on this project with your account and environment, until this request ends. It is not sandboxed, and some language servers run the project's build."
                    languageAnswers[server.name] = await allowed(ApprovalRequest(tool: Agent.offeredName(call.name), title: "Start \(server.name) to look up \(path):\(line)", detail: detail, subject: "language server " + server.name), session: &session)
                    if languageAnswers[server.name] != true { return (.denied, "The user declined. Do not retry it; use find_symbol with a name instead.") }
                }
                emit(.status("Asking \(server.name)"))
                return (.completed, try await LanguageServers.query(workspace, server: server, path: path, line: line, column: column, mode: mode, sandboxed: sandboxed, sessions: languages))
            }
            emit(.status("Asking the language service"))
            return (.completed, try await SymbolService.query(workspace, path: path, line: line, column: column, mode: mode))

        case "check_page":
            guard let path = text("path") else { throw MasonError("browse_page needs url: the path of an HTML file in the project.") }
            guard let steps = try? JSONSerialization.jsonObject(with: Data((text("steps_json") ?? "[]").utf8)) as? [[String: Any]] else { throw MasonError("steps_json must be a JSON array of steps.") }
            // The page's scripts run in a browser outside the command sandbox, so outside Auto this asks like a command.
            if session.permission != .auto {
                let detail = "Opens \(path) in a headless browser with a fresh profile and no network beyond this computer, and carries out \(steps.count) step\(steps.count == 1 ? "" : "s")."
                if !(await allowed(ApprovalRequest(tool: Agent.offeredName(call.name), title: "Check \(path) in a browser", detail: detail, subject: path), session: &session)) {
                    return (.denied, "The user declined. Do not retry it; ask what they want instead.")
                }
            }
            emit(.status("Checking \(path) in a browser"))
            // A screenshot step takes a picture after the steps; a model that reads images gets it after the results.
            let wantsPicture = steps.contains { ($0["action"] as? String) == "screenshot" }
            let picture = wantsPicture ? FileManager.default.temporaryDirectory.appendingPathComponent("mason-page-\(UUID().uuidString).png") : nil
            defer { if let picture { try? FileManager.default.removeItem(at: picture) } }
            let result = try await BrowserCheck.run(workspace, page: path, steps: steps, screenshot: picture)
            var report = BrowserCheck.report(result, page: path)
            // A capture step's pictures are saved under design/assets/ and its HTML points at them (design-tools.md §9.2).
            if !result.captures.isEmpty {
                let before = await projectBefore(workspace)
                let writes = !readOnly && EditRules.judge(savedRules(session).rules, tool: EditRules.tool, project: session.workspace, files: ["design/assets"]).answer != .deny
                for capture in result.captures {
                    let saved = DesignRender.saveCapture(workspace, html: capture.html, pictures: capture.pictures, write: writes)
                    report += "\n" + DesignRender.capturedLine(capture.selector, elements: capture.elements, pictures: saved.saved) + "\n"
                        + (saved.html.count > 16_000 ? String(saved.html.prefix(16_000)) + "\n[… the rest of the HTML was left out]" : saved.html)
                }
                if writes { _ = recordCommandChanges(since: before.entries, in: workspace, session: &session) }
            }
            if let picture {
                if let data = try? Data(contentsOf: picture), !data.isEmpty {
                    if await seesImages(.page, session: &session) { stepImages.append((path: path + " (screenshot)", url: "data:image/png;base64," + data.base64EncodedString())); report += "\nThe screenshot follows as an image." }
                    else { report += "\nA screenshot was taken, but this model does not read images." }
                } else { report += "\nThe browser did not make a screenshot." }
            }
            return (result.passed ? .completed : .failed, report)

        case "view_design":
            guard let path = text("path"), !path.isEmpty else { throw MasonError("view_design needs path: a frame under design/, such as design/home.html.") }
            emit(.status("Looking at \(path)"))
            let reads = await seesImages(.page, session: &session)
            let view = try await DesignRender.view(workspace, path: path, size: text("size"), region: text("region"), picture: reads)
            var report = view.report
            if let picture = view.picture {
                stepImages.append((path: view.path + " (drawn)", url: "data:image/png;base64," + picture.base64EncodedString()))
                report += "\nThe picture follows as an image."
            } else if !view.noBrowser, reads {
                report += "\nThe browser did not make a picture."
            }
            if !reads, !view.text.isEmpty {
                report += "\nThis model does not read images. The frame's text:\n" + String(view.text.prefix(2000))
            }
            // What Mason saw, and the model's own verdict, are recorded on the frame (design-live.md §1).
            let verdict = text("verdict")
            DesignChecks.viewed(&session, view: view, verdict: verdict)
            if let design = session.design { emit(.designChecks(design.checks, tick: design.tick)) }
            if let verdict, !verdict.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                let issues = DesignChecks.verdict(verdict)
                report += "\nVerdict recorded: " + (issues.isEmpty ? "ok" : DesignWords.issues(issues.count))
            }
            return (.completed, report)

        case "browse_page":
            guard let path = text("path") else { throw MasonError("browse_page needs the path of an HTML file in the project.") }
            guard let task = text("task")?.trimmingCharacters(in: .whitespacesAndNewlines), (1...4000).contains(task.count) else { throw MasonError("browse_page needs a task of up to 4,000 characters.") }
            if session.askOnly || session.permission == .readOnly { throw MasonError(AccessLevel.needsChanges("Operating a page")) }
            if session.permission != .auto {
                let detail = "Opens \(path) in a headless browser with a fresh profile and no network beyond this computer, and lets the model click and fill it for up to 16 steps."
                if !(await allowed(ApprovalRequest(tool: Agent.offeredName(call.name), title: "Use \(path) in a browser", detail: detail, subject: path), session: &session)) {
                    return (.denied, "The user declined. Do not retry it; ask what they want instead.")
                }
            }
            emit(.status("Working on \(path) in a browser"))
            // The answer is checked by the same model in a call of its own, from a picture of the page when it reads images.
            let sees = await seesImages(.page, session: &session)
            let outcome = try await Browse.run(workspace, page: path, task: task, model: model, limit: 16, reviewer: model, picture: sees)
            var lines = ["\(outcome.completed ? "DONE" : "NOT DONE"): \(path) after \(outcome.steps.count) step\(outcome.steps.count == 1 ? "" : "s")"]
            for (index, step) in outcome.steps.enumerated() { lines.append("\(index + 1). " + step.sorted { $0.key < $1.key }.map { "\($0.key): \($0.value)" }.joined(separator: ", ")) }
            if !outcome.errors.isEmpty { lines.append("Script errors:"); lines += outcome.errors.map { "  " + $0 } }
            if !outcome.review.isEmpty { lines.append("Check: " + outcome.review) }
            lines.append("Answer: " + outcome.answer)
            return (outcome.completed ? .completed : .failed, lines.joined(separator: "\n"))

        case "git_status":
            guard FileManager.default.fileExists(atPath: workspace.root.appendingPathComponent(".git").path) else { return (.completed, "This project is not a Git repository.") }
            return (.completed, try await OwnGit(workspace.root).listing())

        case "delegate_readonly":
            guard let question = text("question")?.trimmingCharacters(in: .whitespacesAndNewlines), (1...2000).contains(question.count),
                  let paths = arguments["paths"] as? [String], (1...8).contains(paths.count) else {
                throw MasonError("delegate_readonly needs a question of up to 2,000 characters and 1 to 8 paths.")
            }
            readonlyAsked += 1
            guard readonlyAsked <= Agent.readonlyBudget else { throw MasonError("The read-only helper was already asked \(Agent.readonlyBudget) times in this request. Read the files yourself.") }
            var assigned: [(path: String, text: String)] = []
            for path in paths {
                let relative = Agent.scopePath(path, workspace: workspace)
                if assigned.contains(where: { $0.path == relative }) { continue }
                assigned.append((relative, try workspace.read(relative)))
            }
            emit(.status("Asking about \(assigned.count) file\(assigned.count == 1 ? "" : "s")"))
            let findings = try await ReadonlyHelper.ask(question, files: assigned, model: model)
            // The files must still say what the helper read.
            for file in assigned where (try? workspace.read(file.path)) != file.text { throw MasonError("\(file.path) changed while the helper read it. Ask again.") }
            return (.completed, ReadonlyHelper.report(findings))

        case "apply_edits":
            if readOnly { throw MasonError(AccessLevel.planWrite) }
            guard let path = text("path"), let edits = arguments["edits"] as? [[String: Any]], (1...32).contains(edits.count) else { throw MasonError("apply_edits needs a path and 1 to 32 edits.") }
            if let said = refused(files: [Agent.scopePath(path, workspace: workspace)], session) { return (.denied, said) }
            guard workspace.exists(path) else { throw MasonError("\(path) does not exist. Use write_file to create it.") }
            let before = try workspace.read(path)
            let key = Agent.scopePath(path, workspace: workspace)
            if let saw = seen[key], saw != before {
                seen[key] = before
                throw MasonError(FileTools.staleMessage(path: path, current: before, near: (edits.first?["old_text"] as? String)))
            }
            var after = before
            var loose = false
            // Every edit is checked against the text as the edits before it left it; nothing is written unless all apply.
            for (index, edit) in edits.enumerated() {
                guard let old = edit["old_text"] as? String, let new = edit["new_text"] as? String, !old.isEmpty else { throw MasonError("Edit \(index + 1) needs old_text and new_text.") }
                if Agent.escapedTwice(path, new) { throw MasonError(Agent.escapedTwiceMessage) }
                let all = (edit["replace_all"] as? Bool) ?? false
                guard let located = FileTools.locate(old, in: after) else {
                    seen[key] = before
                    throw MasonError("Edit \(index + 1): " + FileTools.missMessage(old, path: path, text: after) + "\nNothing was changed.")
                }
                guard located.ranges.count == 1 || all else {
                    throw MasonError("Edit \(index + 1): " + FileTools.manyMessage(located, path: path, text: after) + " Nothing was changed.")
                }
                after = FileTools.replacing(located, in: after, with: new, old: old)
                loose = loose || located.loose
            }
            if session.permission == .reviewEdits {
                let rows = EditRows.of(before: before, after: after, most: 60).joined(separator: "\n")
                if !(await allowed(ApprovalRequest(tool: Agent.offeredName(call.name), title: "Edit \(path) (\(edits.count) changes)", detail: rows, subject: path, exact: SameQuestion.edit(path, arguments, workspace: workspace), files: [key]), session: &session)) {
                    return (.denied, "The user declined these edits. Do not retry them; ask what they want instead.")
                }
                try stillAsShown([(path, before)], workspace: workspace, session: &session)
            }
            try workspace.write(path, after)
            seen[key] = after
            record(path: key, before: before, after: after, session: &session)
            let said = await languageNote(path: path, text: after, workspace: workspace, session: &session)
            return (.completed, Agent.changeResult("Edited", path: path, before: before, after: after, loose: loose, changes: edits.count) + said)

        case "start_job", "run_workflow", "run_command", "start_terminal":
            if readOnly { throw MasonError(AccessLevel.planCommand) }
            let command: String, title: String, subject: String, asked: RuleCommand
            let root = workspace.root.path
            var place = ApprovalRequest.place(shell: ApprovalRequest.shellName, directory: nil)
            let background = call.name == "start_job" || call.name == "start_terminal"
            // run_command's outside_sandbox and reason come together or not at all (StepOut).
            let outside = call.name == "run_command" && StepOut.asked(arguments) ? try StepOut.wanted(arguments, permission: session.permission) : false
            let confined = sandboxed && !outside
            let limit = call.name == "run_workflow" ? Shell.defaultTimeout : Shell.timeout(arguments)
            if call.name == "run_workflow" {
                guard let name = text("name"), let workflow = try ProjectWorkflows.load(workspace).workflows[name] else { throw MasonError("No workflow named \(text("name") ?? "") in mason.workflows.json.") }
                command = ProjectWorkflows.commandLine(workflow); title = "Run the workflow \(name): \(command)"; subject = "workflow " + name
                asked = ProjectWorkflows.asked(workflow, in: root)
                // A rule for it goes by its name; one that refuses its command holds as well.
                if let said = refused(ApprovalRequest(tool: call.name, title: title, detail: "", subject: subject), session) { return (.denied, said) }
            } else if call.name == "run_command" {
                guard let program = text("program"), !program.isEmpty, !program.contains("\0") else { throw MasonError("run_command needs a program.") }
                guard let given = (arguments["arguments"] ?? [String]()) as? [String], given.count <= 64, !given.contains(where: { $0.contains("\0") }) else { throw MasonError("run_command takes up to 64 text arguments.") }
                let directory = text("directory") ?? "."
                guard !directory.hasPrefix("/"), !directory.split(separator: "/").contains("..") else { throw MasonError("directory must be a folder inside the project, written relative to it.") }
                let exact = ([program] + given).map(Shell.quote).joined(separator: " ")
                command = (directory.isEmpty || directory == "." ? "" : "cd -- " + Shell.quote(directory) + " && ") + "exec " + exact
                // The title is the program and its arguments as the model gave them; no shell runs them.
                title = exact; subject = exact
                asked = .program([program] + given, folder: directory == "." || directory.isEmpty ? root : root + "/" + directory, project: root)
                place = ApprovalRequest.place(shell: ApprovalRequest.noShell, directory: directory)
            } else {
                guard let given = text("command"), !given.isEmpty else { throw MasonError("\(call.name) needs a command.") }
                command = given; title = given; subject = given
                asked = RuleCommand(given, shell: .of(Shell.path), folder: root, project: root)
                place = (call.name == "start_terminal" ? "Terminal" : "Background job") + " · " + place
            }
            let same = SameQuestion.command(subject, in: call.name == "run_command" ? text("directory") : nil, workspace: workspace)
            if let said = refused(asked, session) { return (.denied, said) }
            let named = call.name == "run_workflow" ? nil : asked
            if outside {
                // In Auto the user is asked first; allowed, this one command runs outside the sandbox like a reviewed one.
                let detail = StepOut.detail(text("reason") ?? "", directory: workspace.root.path, limit: background ? 1800 : limit)
                if !(await allowed(ApprovalRequest(tool: Agent.offeredName(call.name), title: StepOut.title + " " + subject, detail: detail, subject: subject, place: place, exact: same, command: named), session: &session)) {
                    return (.denied, "The user declined. Do not retry it; ask what they want instead.")
                }
            } else if !confined {
                let detail = "Runs with your account and environment. It is not sandboxed." + (background ? " It keeps running until this request ends, for at most 30 minutes." : " Limit: \(Int(limit)) seconds.")
                if !(await allowed(ApprovalRequest(tool: Agent.offeredName(call.name), title: title, detail: detail, subject: subject, place: place, exact: same, command: named), session: &session)) {
                    return (.denied, "The user declined. Do not retry it; ask what they want instead.")
                }
            }
            if background {
                let id = try jobs.start(command, workspace: workspace, sandboxed: confined, interactive: call.name == "start_terminal", home: settingsHome, journal: home)
                return (.completed, call.name == "start_terminal" ? "Started terminal \(id). Send lines with terminal_input and read it with terminal_status; it stops when this request ends."
                                                                  : "Started job \(id). Read it with poll_job; it stops when this request ends.")
            }
            emit(.status(call.name == "run_command" ? "Running the command" : "Running the workflow"))
            let before = await projectBefore(workspace)
            var result: CommandResult
            let through = confined ? relay(session) : nil, heard = through?.receipts.count ?? 0
            var sandboxNote: String?, ranOutside = false
            do { result = try await Shell.run(command, in: workspace, sandboxed: confined, timeout: limit, network: through, project: session.listedProject, home: settingsHome, journal: home) }
            catch {
                // A program the sandbox refuses to start: Mason asks the user what to do (§6).
                guard confined, Shell.sandboxAvailable, let refused = error as? MasonError, !Task.isCancelled else {
                    _ = recordCommandChanges(since: before.entries, in: workspace, session: &session)
                    // Without a sandbox on this computer Auto refuses the command; the model hears the way out.
                    if confined, !Shell.sandboxAvailable, call.name == "run_command", let refused = error as? MasonError { throw MasonError(refused.description + " " + StepOut.hint) }
                    throw error
                }
                let answer = try await resolveSandboxBlock(command, output: refused.description, workspace: workspace, timeout: limit, session: &session)
                // Only a refusal the sandbox caused asks the user; any other start error goes back to the model as it
                // is, with no note about the sandbox (agent-loop.md §13).
                if answer == nil {
                    _ = recordCommandChanges(since: before.entries, in: workspace, session: &session)
                    throw refused
                }
                guard let answer, let rerun = answer.result else {
                    _ = recordCommandChanges(since: before.entries, in: workspace, session: &session)
                    throw MasonError(refused.description + (answer.map { " " + $0.note } ?? ""))
                }
                result = rerun; ranOutside = answer.outside; sandboxNote = answer.note
            }
            // A failure the sandbox caused is put to the user at once, instead of to the model.
            if confined, sandboxNote == nil, result.exitCode != 0 || result.timedOut,
               let answer = try await resolveSandboxBlock(command, output: result.output, result: result, workspace: workspace, timeout: limit, session: &session) {
                if let rerun = answer.result { result = rerun; ranOutside = answer.outside }
                sandboxNote = answer.note
            }
            let changed = recordCommandChanges(since: before.entries, in: workspace, session: &session)
            var output = "exit \(result.exitCode)\n" + result.output + networkNote(since: heard) + (changed.isEmpty ? "" : "\n[Files changed by this \(call.name == "run_command" ? "command" : "workflow"): " + changed.prefix(12).joined(separator: ", ") + "]")
            if let sandboxNote { output += ranOutside ? "\n[" + sandboxNote + "]" : "\n" + sandboxNote }
            if outside { output += "\n[" + StepOut.receipt() + "]" }
            // A nonzero exit is a normal result the model reads (exit N first); only a timeout is a broken step.
            return (result.timedOut ? .failed : .completed, output)

        case "poll_job", "stop_job", "terminal_status", "terminal_stop":
            guard let id = text("id") else { throw MasonError("\(call.name) needs the id.") }
            let stop = call.name.hasSuffix("stop") || call.name == "stop_job"
            return (.completed, try await jobs.observe(id, stop: stop, waitMs: stop ? 0 : (number("wait_ms") ?? 0)))

        case "terminal_input":
            guard let id = text("id") else { throw MasonError("terminal_input needs the terminal's id.") }
            let eof = (arguments["eof"] as? Bool) ?? ((arguments["eof"] as? String) == "true")
            let line = text("text") ?? ""
            // A typed line is a command like any other. What reads it is not known: the terminal's program may have started
            // another.
            if !line.isEmpty, let said = refused(RuleCommand(line, shell: .unknown, folder: workspace.root.path, project: workspace.root.path), session) { return (.denied, said) }
            return (.completed, try jobs.send(id, text: line, eof: eof))

        case "read_documentation":
            return (.completed, Bundles.read(text("query") ?? "", home: settingsHome, workspace: workspace))

        case "read_skill":
            return (.completed, try Skills.read(text("name") ?? "", workspace: workspace, home: settingsHome))

        default:
            return nil
        }
    }
}

// MARK: tools loaded by group

extension Agent {
    /// Tools the model asks for a group at a time with enable_tools. Everything else is offered from the start.
    static let toolGroups: [(name: String, summary: String, tools: [String])] = [
        // delegate_task is not in a group: it is sent with every step a run can edit in, so a model never has to load it first.
        ("code", "full Git status and a read-only helper", ["git_status", "delegate_readonly"]),
        ("docs", "installed documentation", ["read_documentation"]),
        ("workflows", "the project's named workflows and skills", ["read_skill", "run_workflow"]),
        ("jobs", "background programs and terminals", ["start_job", "poll_job", "stop_job", "start_terminal", "terminal_input", "terminal_status", "terminal_stop"]),
        ("mcp", "the user's MCP servers", ["mcp_tools", "mcp_call", "mcp_resources", "mcp_read"]),
        ("web", "reading a web page and searching the web over HTTPS; each new host asks the user first", ["web_fetch", "web_search"]),
        ("design", "drawing a design frame from design/ in a browser and looking at it", ["view_design"]),
    ]

    static func group(of tool: String) -> String? { toolGroups.first { $0.tools.contains(tool) }?.name }

    /// The groups that have a tool this session may use and are not loaded yet.
    static func waiting(_ allowed: [ToolSpec], enabled: Set<String>) -> [(name: String, summary: String, tools: [String])] {
        let names = Set(allowed.map(\.name))
        return toolGroups.filter { group in !enabled.contains(group.name) && group.tools.contains { names.contains($0) } }
    }

    /// The enable_tools definition, naming the groups still to load, or nil when there are none.
    static func loaderTool(for allowed: [ToolSpec], enabled: Set<String>) -> ToolSpec? {
        let groups = waiting(allowed, enabled: enabled)
        guard !groups.isEmpty else { return nil }
        let described = groups.map { "\($0.name) (\($0.summary))" }.joined(separator: "; ")
        let group: [String: Any] = ["type": "string", "enum": groups.map(\.name)]
        let parameters: [String: Any] = ["type": "object", "properties": ["group": group], "required": ["group"]]
        return ToolSpec(name: "enable_tools", description: "Load a group of specialised tools, which can then be called from the next step: \(described).", parameters: parameters)
    }

    /// What the model is sent for one step: the tools always offered, the groups loaded so far, and enable_tools while a group is still waiting.
    static func offered(_ allowed: [ToolSpec], enabled: Set<String>) -> [ToolSpec] {
        var list = allowed.filter { spec in group(of: spec.name).map { enabled.contains($0) } ?? true }
        if let loader = loaderTool(for: allowed, enabled: enabled) { list.append(loader) }
        return list
    }

    static func groupsNote(for allowed: [ToolSpec], enabled: Set<String>) -> String {
        let groups = waiting(allowed, enabled: enabled)
        return "More tools load on request. Call enable_tools with one of: " + groups.map { "\($0.name) for \($0.summary)" }.joined(separator: "; ") + "."
    }
}
