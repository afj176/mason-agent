import Foundation

/// One tool per job (docs/design/harness-like-codex-claude.md §3). The model is offered read_file, edit_file,
/// write_file, run_command, list_files, search_files, search_next, find_symbol and browse_page; the older names stay
/// accepted for saved sessions and models trained on them. An accepted name runs exactly as its offered tool would, and
/// its step line shows the offered name.
extension Agent {
    /// Each accepted-but-not-offered name, and the offered tool it runs as.
    public static let acceptedNames: [String: String] = [
        "read_lines": "read_file",
        "apply_edits": "edit_file", "apply_patch": "edit_file",
        "create_file": "write_file", "replace_file": "write_file", "create_directory": "write_file",
        "run_shell": "run_command",
        "search_text": "search_files",
        "navigate_code": "find_symbol", "repository_map": "find_symbol", "inspect_symbol": "find_symbol",
        "check_page": "browse_page",
    ]

    /// The name a call's step line shows: the offered tool it runs as.
    public static func offeredName(_ name: String) -> String { acceptedNames[name] ?? name }
    static func offeredName(_ call: ToolCall) -> String { offeredName(call.name) }

    /// Every name a tool is known by: its own and the accepted names that run as it.
    public static func names(of tool: String) -> Set<String> {
        let offered = offeredName(tool)
        return Set([offered] + acceptedNames.filter { $0.value == offered }.map(\.key))
    }

    /// The accepted names as tool definitions with no parameters, so a call written as text under an old name is read.
    static var acceptedSpecs: [ToolSpec] {
        acceptedNames.keys.sorted().map { ToolSpec(name: $0, description: "", parameters: ["type": "object"]) }
    }

    /// The code path a call is carried out by, with its arguments in that path's shape. The offered tools whose old
    /// forms are still accepted pick by their arguments: edit_file with edits, run_command with a command line,
    /// browse_page with steps.
    static func route(_ name: String, _ arguments: inout [String: Any]) -> String {
        switch name {
        case "edit_file" where arguments["edits"] != nil && arguments["old_text"] == nil:
            return "apply_edits"
        case "create_file", "replace_file":
            if arguments["content"] == nil, let text = arguments["text"] ?? arguments["contents"] { arguments["content"] = text }
            return "write_file"
        case "run_command" where arguments["program"] == nil && arguments["command"] != nil:
            return "run_shell"
        case "search_text":
            return "search_files"
        case "browse_page" where arguments["task"] == nil:
            if arguments["path"] == nil, let url = arguments["url"] as? String { arguments["path"] = pagePath(url) }
            let given = arguments["steps"] ?? arguments["steps_json"]
            let list = (given as? [[String: Any]]) ?? (given as? String).flatMap { (try? JSONSerialization.jsonObject(with: Data($0.utf8))) as? [[String: Any]] }
            if let list, let data = try? JSONSerialization.data(withJSONObject: browseSteps(list), options: [.sortedKeys]) {
                arguments["steps_json"] = String(decoding: data, as: UTF8.self)
            } else if given == nil {
                arguments["steps_json"] = "[]"
            } else {
                arguments["steps_json"] = "not a list"
            }
            return "check_page"
        default:
            return name
        }
    }

    /// A page named as file://…/index.html or ./index.html is the project's index.html.
    static func pagePath(_ url: String) -> String {
        var path = url.trimmingCharacters(in: .whitespaces)
        if path.lowercased().hasPrefix("file://") { path = String(path.dropFirst(7)) }
        if path.hasPrefix("./") { path = String(path.dropFirst(2)) }
        return path
    }

    // MARK: browse_page

    /// browse_page's steps in the browser check's own words. load, look and console need no step of their own (the page
    /// loads first, and the report always says what it shows and what its console said); look with text expects it;
    /// type is fill. Every check_page step is taken as it is.
    static func browseSteps(_ steps: [[String: Any]]) -> [[String: Any]] {
        var converted: [[String: Any]] = []
        for step in steps {
            var step = step
            switch (step["action"] as? String)?.lowercased() ?? "" {
            case "load", "console":
                continue
            case "look":
                guard step["text"] != nil else { continue }
                step["action"] = "expect_text"
            case "type":
                step["action"] = "fill"
                if step["value"] == nil, step["selector"] != nil, let text = step["text"] { step["value"] = text; step["text"] = nil }
            default:
                break
            }
            converted.append(step)
        }
        return converted
    }

    public static let browseDescription = "Open one of the project's HTML pages in a real browser, carry out steps in order, and report what the page shows: its text, its controls with a selector for each, its console messages and any script errors. url is the page's path in the project. Each step is one of: {\"action\":\"load\"}, {\"action\":\"look\"} (or with text: the page must show it), {\"action\":\"click\",\"text\":\"Add\"}, {\"action\":\"type\",\"selector\":\"#name\",\"value\":\"Ada\"}, {\"action\":\"scroll\",\"y\":600} (or with text or selector to scroll it into view), {\"action\":\"press\",\"key\":\"Enter\"} (to the focused element, or one named by text or selector), {\"action\":\"hover\",\"text\":\"Menu\"}, {\"action\":\"screenshot\"} (a picture of the page after the steps), {\"action\":\"console\"}, {\"action\":\"capture\",\"selector\":\"header\"} (that element's HTML with its computed styles inlined; its pictures are saved under design/assets/, so a design frame can match the page); also {\"action\":\"expect_no_text\",\"text\":\"Error\"}, {\"action\":\"expect_heading\",\"text\":\"Orders\"}, {\"action\":\"expect_canvas\"} and {\"action\":\"wait\",\"ms\":500}. Use text or selector to name an element. To operate a page step by step, load it, read the controls, then call again with the steps so far plus the next one. The page has no network beyond this computer."

    // MARK: find_symbol

    public static let symbolKinds = ["definition", "references", "tests", "diagnostics"]

    public static let findSymbolDescription = "Find code: where a name is defined, used or tested, or a file's diagnostics. Give name to look through the project as text (path narrows it to a folder). Give path and line to ask the language server about that line (name picks the word on it). Leave out name and line for an outline of the project: its source files with their sizes and what each defines. kind is definition (the default), references, tests or diagnostics (which needs path). Text matches are labelled candidates, not a compiler's answer."

    /// find_symbol: an outline, text candidates, or a language server's answer, whichever its arguments ask for.
    func findSymbol(_ arguments: [String: Any], in workspace: Workspace, session: inout Session) async throws -> (Activity.State, String) {
        func text(_ key: String) -> String? { (arguments[key] as? String)?.trimmingCharacters(in: .whitespaces).nilIfEmpty }
        func number(_ key: String) -> Int? { Agent.integer(arguments[key]) }
        let rawKind = (text("kind") ?? text("mode") ?? "definition").lowercased()
        let kind = ["definitions": "definition", "reference": "references", "test": "tests", "diagnostic": "diagnostics"][rawKind] ?? rawKind
        guard Agent.symbolKinds.contains(kind) else { throw MasonError("kind is one of: " + Agent.symbolKinds.joined(separator: ", ") + ".") }
        let name = text("name") ?? text("symbol")
        let path = text("path")
        let line = number("line")
        if kind == "diagnostics" || line != nil {
            guard let path, workspace.exists(path), !workspace.isFolder(path) else { throw MasonError("find_symbol needs the path of a file for " + (kind == "diagnostics" ? "diagnostics." : "a line.")) }
            let at = max(1, line ?? 1)
            var column = number("column") ?? 1
            if number("column") == nil, let name, let content = try? workspace.read(path) {
                let rows = content.components(separatedBy: "\n")
                if at <= rows.count, let found = rows[at - 1].range(of: name) { column = rows[at - 1].distance(from: rows[at - 1].startIndex, to: found.lowerBound) + 1 }
            }
            let mode = kind == "definition" ? "definitions" : kind
            if kind != "tests" {
                do {
                    let asked = ["path": path, "line": at, "column": column, "mode": mode] as [String: Any]
                    if let answered = try await performExtra(ToolCall(id: "find_symbol", name: "inspect_symbol", arguments: "{}"), arguments: asked, in: workspace, session: &session) { return answered }
                } catch let error as MasonError where name != nil && kind != "diagnostics" {
                    // No language service for this file: the text candidates for the name instead.
                    let found = try CodeNavigation.query(workspace, directory: ".", symbol: name ?? "", mode: mode)
                    return (.completed, error.description + "\nText candidates instead:\n" + CodeNavigation.report(found, symbol: name ?? "", mode: mode))
                }
            }
        }
        if let name {
            let mode = kind == "definition" ? "definitions" : kind
            return (.completed, CodeNavigation.report(try CodeNavigation.query(workspace, directory: path ?? ".", symbol: name, mode: mode), symbol: name, mode: mode))
        }
        return (.completed, try RepositoryMap.outline(workspace, under: path ?? "."))
    }

    /// create_directory, accepted for older models: the folder is made, as write_file makes a file's folders.
    func createDirectory(_ arguments: [String: Any], in workspace: Workspace, session: Session) throws -> (Activity.State, String) {
        if session.askOnly || session.permission == .readOnly { throw MasonError(AccessLevel.planWrite) }
        guard let path = (arguments["path"] as? String)?.trimmingCharacters(in: .whitespaces), !path.isEmpty else { throw MasonError("create_directory needs a path.") }
        if let said = refused(files: [Agent.scopePath(path, workspace: workspace)], session) { return (.denied, said) }
        let url = try workspace.resolve(path)
        if workspace.exists(path) {
            guard workspace.isFolder(path) else { throw MasonError("\(path) is a file.") }
            return (.completed, "\(path) already exists.")
        }
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return (.completed, "Created the folder \(path).")
    }
}

extension String {
    var nilIfEmpty: String? { isEmpty ? nil : self }
}
