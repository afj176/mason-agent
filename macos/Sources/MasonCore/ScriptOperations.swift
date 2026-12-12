import Foundation

extension RepositoryMap {
    public struct Match: Equatable {
        public let path: String
        public let line: Int
        public let kind: String
        public let name: String
        public let text: String
    }

    static let importLine = try! NSRegularExpression(pattern: #"^\s*(?:import|from|using|use|#\s*include|export\b.*\bfrom)\b|\brequire\s*\("#)

    /// Where a name is defined, imported, used and tested, in the order a reader wants them: definitions, then
    /// imports, callers and tests. `query` is an identifier or a qualified name such as `Cart.total`; the part before
    /// the last one only ranks matches, by whether the file or the line mentions it. These are whole-word text matches.
    public static func query(_ workspace: Workspace, _ query: String, under directory: String = ".", limit: Int = 32) throws -> (matches: [Match], files: Int, partial: Bool) {
        let parts = query.components(separatedBy: CharacterSet(charactersIn: ".:#/ ()")).filter { !$0.isEmpty }
        guard let name = parts.last, query.count <= 200 else { throw MasonError("Give an identifier or a qualified name such as Cart.total.") }
        let qualifier = parts.count > 1 ? parts[parts.count - 2].lowercased() : nil
        let definitions = try CodeNavigation.query(workspace, directory: directory, symbol: name, mode: "definitions")
        let references = try CodeNavigation.query(workspace, directory: directory, symbol: name, mode: "references")
        var groups: [[Match]] = [[], [], [], []]
        for hit in definitions.hits { groups[0].append(Match(path: hit.path, line: hit.line, kind: hit.kind, name: name, text: hit.text)) }
        for hit in references.hits {
            let imported = importLine.firstMatch(in: hit.text, range: NSRange(hit.text.startIndex..., in: hit.text)) != nil
            let group = imported ? 1 : hit.kind.hasPrefix("test") ? 3 : 2
            groups[group].append(Match(path: hit.path, line: hit.line, kind: imported ? "import candidate" : hit.kind, name: name, text: hit.text))
        }
        if let qualifier {
            // A stable partition: matches that mention the qualifier come first, in their original order.
            groups = groups.map { group in
                let near = group.filter { $0.path.lowercased().contains(qualifier) || $0.text.lowercased().contains(qualifier) }
                return near + group.filter { !near.contains($0) }
            }
        }
        // Every kind gets a share before any kind takes what is left.
        let shares = [12, 6, 10, 6]
        var chosen: [Match] = [], left: [Match] = []
        for (group, share) in zip(groups, shares) { chosen += group.prefix(share); left += group.dropFirst(share) }
        let all = groups.reduce(0) { $0 + $1.count }
        if chosen.count < limit { chosen += left.prefix(limit - chosen.count) }
        chosen = Array(chosen.prefix(limit))
        let order = ["definition candidate": 0, "import candidate": 1, "reference candidate": 2, "test reference candidate": 3]
        let ranked = chosen.enumerated().sorted { (order[$0.element.kind] ?? 4, $0.offset) < (order[$1.element.kind] ?? 4, $1.offset) }.map(\.element)
        return (ranked, max(definitions.files, references.files), definitions.partial || references.partial || all > ranked.count)
    }

    /// The result as the model reads it.
    public static func report(_ result: (matches: [Match], files: Int, partial: Bool), query: String) -> String {
        var lines = ["\(result.matches.count) matches for \(query) in \(result.files) source files\(result.partial ? " (not everything; narrow the folder or the name to see the rest)" : ""): definitions, then imports, callers and tests. These are whole-word text matches, not a compiler's answer; read the lines before relying on them."]
        lines += result.matches.map { "\($0.path):\($0.line)  [\($0.kind)]  \($0.text)" }
        if result.matches.isEmpty { lines.append("Nothing matched. Check the spelling, or search with search_files.") }
        return lines.joined(separator: "\n")
    }
}

/// Single operations for scripts: `mason exec`, `mason map`, `mason symbol`, `mason git-status`. Each prints JSON Lines,
/// one `{"type": ..., "data": ...}` object per line, and returns the exit code: 0 completed, 2 ran and did not
/// complete, 1 error.
public enum ScriptOperations {
    public static let names: Set<String> = ["exec", "map", "symbol", "git-status", "worktree", "review", "serve", "browse", "compare-decision", "task-start", "task-list", "task-show", "task-allow", "task-deny", "task-cancel", "task-run"]

    /// The path of the running mason, which is what a background task's worker is started from.
    public static var ownProgram: String { (Bundle.main.executableURL ?? URL(fileURLWithPath: CommandLine.arguments.first ?? "mason")).resolvingSymlinksInPath().path }

    public static let usage = """
        mason exec [--workspace PATH] [--endpoint URL --model ID] [--prompt TEXT | --prompt-file PATH] [--plan | --edits | --auto]
                   [--output-schema FILE] [-o FILE] [-i IMAGE]… [--profile PATH] [--resume SESSION_ID]
                   [--visual-model ID [--visual-endpoint URL]] [--trace-dir FOLDER] [--max-steps N] [--reasoning default|off|low|medium|high]
        mason review --workspace PATH --endpoint URL --model ID --prompt TEXT --path FILE
        mason browse --workspace PATH --endpoint URL --model ID --prompt TEXT [--page index.html]
        mason serve --workspace PATH --workflow NAME --port PORT [--page PATH]
        mason compare-decision --trace FILE --endpoint URL --model ID
        mason map --workspace PATH --query NAME
        mason symbol --workspace PATH --path FILE --line N --column N --mode definitions|references|diagnostics
        mason git-status --workspace PATH
        mason worktree --workspace PATH --destination NEW_PATH --branch NEW_BRANCH
        mason task-start --workspace PATH --endpoint URL --model ID --prompt TEXT [--auto] [--here]
        mason task-list [--workspace PATH]
        mason task-show --id TASK_ID
        mason task-allow|task-deny --id TASK_ID --request APPROVAL_ID
        mason task-cancel --id TASK_ID
          For scripts: one operation, printed as JSON Lines, then exit. 0 means it completed, 2 that it ran and did not, 1 an error.
          exec --fail-on-approval exits 2 if any tool needed interactive approval, even after recovery.
          exec runs at Plan unless you pass --edits (Edit files) or --auto (Auto: it edits files and runs commands in the sandbox). Nothing is
          ever asked: an approval it would need is reported and declined. Without --endpoint and --model it uses the same model as mason.
          The request is --prompt, --prompt-file PATH, or stdin. --output-schema FILE makes the final answer JSON that follows the schema;
          -o FILE writes the final message to a file; -i FILE sends a picture with the request. Each exec keeps its own journal, or the one in --profile.
          exec has no step limit unless Step limit is set; --max-steps N (1 to 500) sets one for this run.
          review has the model read one file against what it was meant to do; it exits 2 when it finds something.
          browse has the model carry out a task on a project page in a real browser, one step at a time; it exits 2 when the task was not done.
          compare-decision puts one recorded model call (a file from a trace folder) to another model and prints both answers.
          serve starts the workflow with your account, waits for the port, fetches the page, and stops the server.
          A task runs in the background and keeps going after this command returns, in its own Git worktree (branch
          mason/NAME) unless --here or the project is not a Git repository. Without --auto it waits for task-allow before
          each edit and command; task-show prints the approval it is waiting on.
        """

    /// The model interactive mason would use: the one used last while it answers, else the first local server found.
    public static func defaultEndpoint() async -> ModelEndpoint? {
        if let last = Preferences.load().lastEndpoint, PortCheck.mayAnswer(last.url), let listed = await OpenAIClient.models(at: last.url, key: last.key), listed.contains(last.model) { return last }
        return await LocalServers.detect().first?.endpoint
    }

    static func readStandardInput() -> String { String(decoding: FileHandle.standardInput.readDataToEndOfFile(), as: UTF8.self) }

    /// `model` replaces the endpoint in tests. `write` receives each line.
    public static func run(_ arguments: [String], model: ChatModel? = nil, write: @escaping (String) -> Void) async -> Int32 {
        func event(_ type: String, _ data: [String: Any]) {
            guard let encoded = try? JSONSerialization.data(withJSONObject: ["type": type, "data": data], options: [.sortedKeys, .withoutEscapingSlashes]) else { return }
            write(String(decoding: encoded, as: UTF8.self))
        }
        do {
            guard let operation = arguments.first, names.contains(operation) else { throw MasonError("Unknown operation.") }
            var values: [String: String] = [:], auto = false, failOnApproval = false, index = 1
            var level: Permission?, images: [String] = []
            while index < arguments.count {
                var name = arguments[index]; index += 1
                if operation == "exec", name == "--fail-on-approval" { failOnApproval = true; continue }
                if name == "--auto" { auto = true; level = .auto; continue }
                if name == "--edits" { level = .workspaceEdits; continue }
                if name == "--plan" { level = .readOnly; continue }
                if name == "--here" { values["here"] = "1"; continue }
                if name == "-o" { name = "--output-last-message" }
                if name == "-i" || name == "--image" {
                    guard index < arguments.count else { throw MasonError("\(name) needs a file.") }
                    images.append(URL(fileURLWithPath: arguments[index]).standardizedFileURL.path); index += 1
                    continue
                }
                guard name.hasPrefix("--"), index < arguments.count, values[String(name.dropFirst(2))] == nil else { throw MasonError("Expected unique --option value pairs.") }
                values[String(name.dropFirst(2))] = arguments[index]; index += 1
            }
            func get(_ name: String) throws -> String {
                guard let value = values[name] else { throw MasonError("--\(name) is required.") }
                return value
            }
            if operation == "compare-decision" {
                let chosen: ChatModel
                if let model { chosen = model } else { chosen = try OpenAIClient(ModelEndpoint(url: try ModelEndpoint.validated(try get("endpoint")).absoluteString, model: try get("model"))) }
                event("decision.comparison", try await Roles.compare(trace: URL(fileURLWithPath: try get("trace")), model: chosen))
                return 0
            }
            if operation.hasPrefix("task-") {
                let home = values["task-home"].map { URL(fileURLWithPath: $0) } ?? DataHome.url
                switch operation {
                case "task-run":
                    BackgroundTasks.detach()
                    return await BackgroundTasks.work(try get("id"), home: home, model: model)
                case "task-start":
                    let prompt = try values["prompt-file"].map { try String(contentsOfFile: $0, encoding: .utf8) } ?? get("prompt")
                    let endpoint = ModelEndpoint(url: try ModelEndpoint.validated(try get("endpoint")).absoluteString, model: try get("model"))
                    let workspace = try Workspace(path: try get("workspace"))
                    // In its own worktree unless --here, or when the project is not a Git repository (said in "warning").
                    let isolation: BackgroundTasks.Isolation = values["here"] == nil && BackgroundTasks.isRepository(workspace) ? .worktree : .sameFolder
                    let task = try await BackgroundTasks.start(program: ownProgram, workspace: workspace, prompt: prompt, endpoint: endpoint, permission: auto ? .auto : .reviewEdits, isolation: isolation, home: home)
                    var data: [String: Any] = ["id": task.id, "folder": task.folder]
                    if let branch = task.branch { data["branch"] = branch }
                    if let warning = task.warning { data["warning"] = warning }
                    event("task.started", data)
                case "task-list":
                    let found = BackgroundTasks.all(workspace: try values["workspace"].map { try Workspace(path: $0) }, home: home)
                    event("tasks", ["tasks": found.map { ["id": $0.task.id, "workspace": $0.task.workspace, "prompt": $0.task.prompt, "state": BackgroundTasks.pill($0.status), "detail": $0.status.detail, "branch": $0.task.branch ?? ""] }])
                case "task-show":
                    let id = try get("id"), state = try BackgroundTasks.status(id, home: home)
                    var data: [String: Any] = ["id": id, "state": state.state, "detail": state.detail, "session": state.session ?? "",
                                               "events": try BackgroundTasks.tail(id, home: home).compactMap { try? JSONSerialization.jsonObject(with: Data($0.utf8)) }]
                    if let approval = state.approval { data["approval"] = ["id": approval.id, "tool": approval.tool, "title": approval.title, "detail": approval.detail, "subject": approval.subject] }
                    event("task", data)
                case "task-allow", "task-deny":
                    try BackgroundTasks.decide(try get("id"), request: try get("request"), allow: operation == "task-allow", home: home)
                    event("task.decision", ["id": try get("id"), "request": try get("request"), "allowed": operation == "task-allow"])
                default:
                    try BackgroundTasks.cancel(try get("id"), home: home)
                    event("task.cancel", ["id": try get("id")])
                }
                return 0
            }
            if operation == "exec", values["workspace"] == nil { values["workspace"] = FileManager.default.currentDirectoryPath }
            let workspace = try Workspace(path: try get("workspace"))
            switch operation {
            case "map":
                let query = try get("query")
                let result = try RepositoryMap.query(workspace, query)
                event("map.result", ["query": query, "files": result.files, "partial": result.partial,
                                     "matches": result.matches.map { ["path": $0.path, "line": $0.line, "kind": $0.kind, "name": $0.name, "text": $0.text] as [String: Any] }])
                return 0

            case "review":
                let prompt = try values["prompt-file"].map { try String(contentsOfFile: $0, encoding: .utf8) } ?? get("prompt")
                let path = try get("path")
                guard workspace.exists(path) else { throw MasonError("\(path) is not a file in the project.") }
                let chosen: ChatModel
                if let model { chosen = model } else { chosen = try OpenAIClient(ModelEndpoint(url: try ModelEndpoint.validated(try get("endpoint")).absoluteString, model: try get("model"))) }
                // The review pass reads what a session changed; here that is the one file, against the stated intent.
                var reading = Session(workspace: workspace.root.path)
                var turn = Turn(request: prompt)
                turn.changes = [FileChange(path: path, before: nil, after: try workspace.read(path))]
                reading.turns = [turn]
                let found = try await Review.findings(reading, workspace: workspace, model: Roles.reviewer(main: chosen, workspace: workspace))
                event("review.result", ["path": path, "dropped": found.dropped, "findings": found.comments.map { ["line": $0.line, "quote": $0.quote, "problem": $0.note] as [String: Any] }])
                return found.comments.isEmpty ? 0 : 2

            case "browse":
                let prompt = try values["prompt-file"].map { try String(contentsOfFile: $0, encoding: .utf8) } ?? get("prompt")
                let chosen: ChatModel
                if let model { chosen = model } else { chosen = try OpenAIClient(ModelEndpoint(url: try ModelEndpoint.validated(try get("endpoint")).absoluteString, model: try get("model"))) }
                // The answer is checked independently: by the visual model with a picture of the page when one is chosen,
                // otherwise by the reviewer (or the same model) from what the page shows.
                let roles = Roles.load()
                let visual = model == nil ? roles.visual.flatMap { try? OpenAIClient($0) } : nil
                let checker: ChatModel? = values["no-review"] != nil ? nil : (visual ?? Roles.reviewer(main: chosen, workspace: workspace))
                let outcome = try await Browse.run(workspace, page: values["page"] ?? "index.html", task: prompt, model: chosen, reviewer: checker, picture: visual != nil)
                var data: [String: Any] = ["completed": outcome.completed, "answer": outcome.answer, "steps": outcome.steps, "errors": outcome.errors, "turns": outcome.turns]
                if let supported = outcome.supported { data["supported"] = supported }
                if !outcome.review.isEmpty { data["review"] = outcome.review }
                event("browser.result", data)
                return outcome.completed ? 0 : 2

            case "serve":
                let name = try get("workflow")
                guard let port = Int(try get("port")) else { throw MasonError("--port is a number.") }
                let server = try await SitePreview.DevServer(workspace: workspace, workflow: name, port: port)
                event("server.ready", ["workflow": name, "port": port, "address": server.address])
                let address = server.address + (values["page"] ?? "")
                var page: [String: Any] = ["address": address]
                if let url = URL(string: address), let body = try? String(contentsOf: url, encoding: .utf8) {
                    page["bytes"] = body.utf8.count
                    page["title"] = Rx.first("<title[^>]*>([^<]*)</title>", in: body, options: [.caseInsensitive])?[1].trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                } else {
                    page["error"] = "The server listened, but the page could not be fetched."
                }
                event("page.result", page)
                event("server.output", ["output": await server.output()])
                await server.stop()
                return page["error"] == nil ? 0 : 2

            case "worktree":
                event("worktree.created", ["path": try await Experiments.createWorktree(workspace, destination: try get("destination"), branch: try get("branch"))])
                return 0

            case "git-status":
                guard FileManager.default.fileExists(atPath: workspace.root.appendingPathComponent(".git").path) else {
                    event("git.status", ["repository": false, "output": ""])
                    return 0
                }
                // Nothing in the repository's own settings is allowed to start a program for this.
                let result = try await Shell.run("git -c core.fsmonitor= -c core.hooksPath=/dev/null --no-optional-locks status --porcelain=v1 --branch", in: workspace, sandboxed: Shell.sandboxAvailable, timeout: 20)
                event("git.status", ["repository": true, "exit": Int(result.exitCode), "output": result.output])
                return result.exitCode == 0 ? 0 : 2

            case "symbol":
                let path = try get("path"), mode = try get("mode")
                guard let line = Int(try get("line")), let column = Int(try get("column")), line >= 1, column >= 1 else { throw MasonError("--line and --column are numbers from 1.") }
                let kind = (path as NSString).pathExtension.lowercased()
                let report: String
                if SymbolService.python.contains(kind) || SymbolService.script.contains(kind) {
                    report = try await SymbolService.query(workspace, path: path, line: line, column: column, mode: mode)
                } else {
                    guard let server = LanguageServers.server(for: kind) else { throw MasonError("No language server for .\(kind) files was found on this computer.") }
                    // A language server may run the project's build, and a script has nobody to ask, so it only runs sandboxed.
                    guard Shell.sandboxAvailable else { throw MasonError("\(server.name) is only started inside the sandbox here, and the sandbox is unavailable.") }
                    report = try await LanguageServers.query(workspace, server: server, path: path, line: line, column: column, mode: mode, sandboxed: true)
                }
                event("symbol.result", ["path": path, "line": line, "column": column, "mode": mode, "report": report])
                return 0

            default:
                // The request: --prompt, --prompt-file, or stdin when neither is given (harness-parity §14).
                let prompt = try values["prompt-file"].map { try String(contentsOfFile: $0, encoding: .utf8) } ?? values["prompt"].map { $0 == "-" ? readStandardInput() : $0 } ?? {
                    guard isatty(fileno(stdin)) == 0 else { throw MasonError("--prompt is required (or a prompt on stdin).") }
                    return readStandardInput()
                }()
                guard !prompt.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { throw MasonError("The request is empty.") }
                for image in images where !FileManager.default.fileExists(atPath: image) { throw MasonError("\(image) does not exist.") }
                let schema = try values["output-schema"].map { path -> [String: Any] in
                    guard let data = FileManager.default.contents(atPath: path), let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                        throw MasonError("--output-schema needs a file holding a JSON Schema object.")
                    }
                    return object
                }
                let profile = values["profile"].map { URL(fileURLWithPath: $0).standardizedFileURL } ?? DataHome.url.appendingPathComponent("cli-runs").appendingPathComponent(UUID().uuidString)
                // Compared as real paths, so a link (such as /var on macOS) cannot hide a journal inside the project.
                // The journal may not exist yet: resolve the part of its path that does.
                var existing = profile, rest: [String] = []
                while !FileManager.default.fileExists(atPath: existing.path), existing.path != "/" { rest.insert(existing.lastPathComponent, at: 0); existing.deleteLastPathComponent() }
                let real = ([realPath(existing.path)] + rest).joined(separator: "/")
                guard !(real + "/").hasPrefix(realPath(workspace.root.path) + "/") else { throw MasonError("Keep the journal outside the project.") }
                let chosen: ChatModel
                if let model { chosen = model } else {
                    guard (values["endpoint"] == nil) == (values["model"] == nil) else { throw MasonError("Use --endpoint and --model together.") }
                    if let url = values["endpoint"], let id = values["model"] {
                        chosen = try OpenAIClient(ModelEndpoint(url: try Connections.explicitlyAdded(url).absoluteString, model: id))
                    } else {
                        // The same model as interactive mason: the one used last while it answers, else a running local server.
                        guard let found = await defaultEndpoint() else { throw MasonError("No model is running. Start one with mason, or pass --endpoint and --model.") }
                        values["model"] = found.model
                        chosen = try OpenAIClient(found)
                    }
                }
                let store = try SessionStore(home: profile)
                var session: Session
                if let id = values["resume"] {
                    guard let found = store.sessions(in: workspace.root.path).first(where: { $0.id.uuidString.lowercased() == id.lowercased() }) else { throw MasonError("No session \(id) for this project in that journal.") }
                    session = found
                    session.permission = level ?? .readOnly
                } else {
                    session = try store.create(workspace: workspace.root.path, permission: level ?? .readOnly)
                }
                session.askOnly = (level ?? .readOnly) == .readOnly
                if !images.isEmpty { session.pendingImages = images }
                let mode = level == .auto ? "build" : level == .workspaceEdits ? "edits" : "ask"
                event("run.started", ["id": session.id.uuidString, "workspace": workspace.root.path, "profile": profile.path, "model": values["model"] ?? "", "mode": mode])
                var working = Roles.implementer(chosen, workspace: workspace)
                if let folder = values["trace-dir"] {
                    let place = URL(fileURLWithPath: folder).standardizedFileURL
                    try FileManager.default.createDirectory(at: place, withIntermediateDirectories: true)
                    guard !(realPath(place.path) + "/").hasPrefix(realPath(workspace.root.path) + "/") else { throw MasonError("Keep decision traces outside the project.") }
                    working = RoleModel(chosen, role: "implementer", trace: place)
                }
                var approvalsUnavailable = 0
                let agent = Agent(store: store, model: working, approve: { request in
                    approvalsUnavailable += 1
                    event("approval.required", ["tool": request.tool, "title": request.title, "subject": request.subject])
                    return false
                }, emit: { change in
                    if case .activityFinished(let activity) = change {
                        event("tool.result", ["tool": activity.tool, "subject": activity.subject, "state": "\(activity.state)", "result": activity.result])
                    }
                })
                // Nobody can answer during `mason exec`: a question gets Asks.nobodyToAsk (agent-loop.md §12).
                agent.unattended = true
                // No step limit unless the user set one; --max-steps N sets one for this run.
                if let level = values["reasoning"] {
                    guard level == "default" || Chat.reasoningLevels.contains(level) else { throw MasonError("Use --reasoning default, off, low, medium or high.") }
                    session.reasoning = level == "default" ? nil : level
                }
                if let given = values["max-steps"] { agent.stepLimit = try Agent.maxSteps(given) }
                if let visual = values["visual-model"] {
                    agent.seer = VisualRoleSeer(ModelEndpoint(url: try ModelEndpoint.validated(try values["visual-endpoint"] ?? get("endpoint")).absoluteString, model: visual))
                }
                await agent.run(&session, request: schema.map { prompt + "\n\n" + ExecOutput.instruction($0) } ?? prompt)
                try store.flush(session.id)
                var answer = session.turns.last?.answer ?? ""
                var valid = true
                if let schema {
                    // The final answer follows the schema: asked once more, as JSON only, when it does not.
                    if let json = ExecOutput.extract(answer), ExecOutput.check(json, schema: schema) == nil { answer = json }
                    else if session.state == "Completed" {
                        answer = (try? await ExecOutput.ask(chosen, messages: session.messages, schema: schema)) ?? answer
                    }
                    if let problem = ExecOutput.check(answer, schema: schema) { valid = false; event("output.invalid", ["message": problem]) }
                    if !session.turns.isEmpty { session.turns[session.turns.count - 1].answer = answer; try store.save(session) }
                }
                if let path = values["output-last-message"] {
                    try Data((answer.hasSuffix("\n") ? answer : answer + "\n").utf8).write(to: URL(fileURLWithPath: path), options: .atomic)
                }
                event("run.checks", ["approvalsUnavailable": approvalsUnavailable, "verification": session.verification ?? "", "reviewStatus": session.reviewStatus ?? "",
                                     "paths": session.turns.last?.changes.filter { $0.byCommand == true }.map(\.path) ?? []])
                event("run.finished", ["id": session.id.uuidString, "state": session.state, "detail": session.detail, "answer": answer])
                return session.state == "Completed" && valid && (!failOnApproval || approvalsUnavailable == 0) ? 0 : 2
            }
        } catch {
            event("error", ["message": (error as? MasonError)?.description ?? error.localizedDescription])
            return 1
        }
    }
}
