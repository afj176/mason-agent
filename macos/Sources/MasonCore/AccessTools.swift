import Foundation

/// What Mason can touch in a session: the Changes choice (the session permission) and the Internet choice (the session
/// network setting). The words are the same in the app's Access popover, the request box chip and /access.
public enum Access {
    public struct Change: Equatable {
        public let permission: Permission
        public let name: String
        public let detail: String
        public let short: String
        public let word: String
    }

    public struct Internet: Equatable {
        /// The value NetworkSettings uses: "off", "default" or "ask".
        public let mode: String
        public let name: String
        public let detail: String
        public let short: String
        public let word: String
        /// How /access prints it.
        public let printed: String
    }

    public static let changes: [Change] = [
        Change(permission: .readOnly, name: "Look only", detail: "Reads and answers. No edits, no commands.", short: "Look only", word: "look"),
        Change(permission: .reviewEdits, name: "Ask before each change", detail: "Shows every edit and command for your OK.", short: "Ask first", word: "ask"),
        Change(permission: .workspaceEdits, name: "Edit files, ask for commands", detail: "Changes files in this project; asks before running anything.", short: "Edits", word: "edits"),
        Change(permission: .auto, name: "Auto", detail: "Edits and runs commands in a sandbox limited to this project.", short: "Auto", word: "auto"),
    ]

    public static let internets: [Internet] = [
        Internet(mode: "off", name: "Off", detail: "No internet. Web tools are off and commands stay offline.", short: "Offline", word: "off", printed: "off"),
        Internet(mode: "default", name: "Web asks", detail: "Web search and page reading ask before each new site. Commands stay offline.", short: "Internet asks", word: "web", printed: "web asks"),
        Internet(mode: "ask", name: "All ask", detail: "Web tools and commands both ask before each new site, HTTPS only.", short: "All ask", word: "all", printed: "all ask"),
    ]

    public static let title = "What Mason can touch"
    public static let advancedNoteSandbox = "Auto runs commands in a sandbox limited to this project."
    public static let advancedNoteNoSandbox = "The sandbox is unavailable here, so Auto refuses commands."
    public static var shellNote: String { Shell.sandboxAvailable ? advancedNoteSandbox : advancedNoteNoSandbox }
    /// The shell's name for the collapsed Advanced row: `Command shell: zsh`.
    public static var shellName: String { (Shell.path as NSString).lastPathComponent }

    /// The session's Changes choice. Ask mode (askOnly) counts as Look only.
    public static func change(_ session: Session) -> Change {
        let permission: Permission = session.askOnly ? .readOnly : session.permission
        return changes.first { $0.permission == permission } ?? changes[1]
    }

    /// The session's effective Internet choice: its own, or else the computer's.
    public static func internet(_ session: Session, home: URL = DataHome.url) -> Internet {
        let mode = NetworkSettings.mode(session, home: home)
        return internets.first { $0.mode == mode } ?? internets[1]
    }

    /// The chip label: `Auto · Internet asks`.
    public static func label(_ session: Session, home: URL = DataHome.url) -> String {
        change(session).short + " · " + internet(session, home: home).short
    }

    /// Sets the Changes choice, stored as the session permission (Look only also sets ask mode, as before).
    public static func setChange(_ permission: Permission, session: inout Session) {
        session.permission = permission
        session.askOnly = permission == .readOnly
    }

    /// Sets the Internet choice, stored as the session network setting. "default" goes back to the computer's
    /// setting when that already is "default"; otherwise it is kept as the session's own choice so it takes effect.
    public static func setInternet(_ mode: String, session: inout Session, home: URL = DataHome.url) {
        switch mode {
        case "off", "ask": session.network = mode
        default: session.network = NetworkSettings.mode(home: home) == "default" ? nil : "default"
        }
    }

    /// One /access row: `○ look   ○ ask   ○ edits   ● auto`.
    static func row(_ items: [(String, Bool)]) -> String {
        items.enumerated().map { index, item in
            let text = (item.1 ? "● " : "○ ") + item.0
            // The first choice takes nine columns so the second lines up across rows; the rest are three spaces apart.
            return index == items.count - 1 ? text : text.padding(toLength: index == 0 ? max(text.count + 3, 9) : text.count + 3, withPad: " ", startingAt: 0)
        }.joined()
    }

    /// What /access prints.
    public static func render(_ session: Session, home: URL = DataHome.url) -> String {
        let current = change(session), net = internet(session, home: home)
        return [
            "What Mason can touch · this session",
            "  Changes   " + row(changes.map { ($0.word, $0 == current) }),
            "  Internet  " + row(internets.map { ($0.printed, $0 == net) }),
            "  Shell     " + Shell.path,
            "/access auto · /access internet off",
        ].joined(separator: "\n")
    }

    public enum Request: Equatable {
        case show
        case change(Permission)
        case internet(String)
        case usage
    }

    /// Reads /access arguments: nothing, a Changes word, or `internet` and an Internet word.
    public static func parse(_ rest: String) -> Request {
        let words = rest.lowercased().split(separator: " ").map(String.init)
        guard let first = words.first else { return .show }
        if first == "internet" {
            guard words.count == 2, let found = internets.first(where: { $0.word == words[1] }) else { return words.count == 1 ? .show : .usage }
            return .internet(found.mode)
        }
        guard words.count == 1, let found = changes.first(where: { $0.word == first }) else { return .usage }
        return .change(found.permission)
    }

    public static let usage = """
        /access                         What Mason can touch in this session
        /access look|ask|edits|auto     Changes: look only, ask first, edit files, or Auto in the sandbox
        /access internet off|web|all    Internet: off, web tools ask, or web tools and commands ask
        """

    /// The /access command, shared by the command line and the app. The caller saves the session.
    public static func command(_ rest: String, session: inout Session, home: URL = DataHome.url) -> String {
        switch parse(rest) {
        case .show: break
        case .change(let permission): setChange(permission, session: &session)
        case .internet(let mode): setInternet(mode, session: &session, home: home)
        case .usage: return usage
        }
        return render(session, home: home)
    }
}

/// The rows of the Tools popover and /tools: built-in tool groups, skills and MCP connectors, each with its switch.
/// The switches use the project policy, the skill switches and the MCP registrations; nothing new is stored.
public enum ToolRows {
    public enum Kind: String, Equatable { case builtIn, skill, connector }

    public struct Row: Equatable, Identifiable {
        public let kind: Kind
        /// The short id /tools on|off takes.
        public let id: String
        public let name: String
        public let detail: String
        /// The stored switch (for a built-in group: any of its switchable tools is on).
        public let on: Bool
        /// Shown off and disabled while the session's Access choice rules it out. The stored switch is not changed.
        public let locked: Bool
        /// Every tool in the group is always on: an `Always on` pill instead of a switch.
        public let alwaysOn: Bool
        /// The catalogue tools a built-in row switches.
        public let tools: [String]
        public var effectivelyOn: Bool { alwaysOn || (on && !locked) }
        /// The row's accessible name.
        public var accessibleName: String { "Use " + name }
        /// The switch's own label: "Use NAME in this project" for a skill, "Enable NAME" for a connector.
        public var switchLabel: String {
            switch kind {
            case .builtIn: return "Use " + name
            case .skill: return "Use \(name) in this project"
            case .connector: return "Enable " + name
            }
        }
    }

    /// A built-in row: its short id, the catalogue tools in it, the display name and the detail when it is fixed.
    struct Group { let id: String; let tools: [String]; let name: String; let detail: String }

    static let commandTools: Set<String> = ["run_shell", "run_command", "run_workflow", "start_job", "poll_job", "stop_job", "start_terminal", "terminal_input", "terminal_status", "terminal_stop"]

    /// The built-in rows, made from the catalogue's groups. The tools that run commands, wherever the catalogue keeps
    /// them, form one row, Run commands; the rest of core is Files and search.
    static var groups: [Group] {
        func members(_ group: String) -> [String] { ToolCatalogue.entries.filter { $0.group == group && !commandTools.contains($0.name) }.map(\.name) }
        return [
            Group(id: "files", tools: members("core"), name: "Files and search", detail: "Read, list and search this project"),
            Group(id: "commands", tools: ToolCatalogue.entries.filter { commandTools.contains($0.name) }.map(\.name), name: "Run commands", detail: ""),
            Group(id: "web", tools: members("web"), name: "Web search and pages", detail: ""),
            Group(id: "browser", tools: members("browser"), name: "Browser preview", detail: "Open and check pages of your app"),
            Group(id: "desktop", tools: members("desktop"), name: "Desktop windows", detail: "Read and, with your OK, operate another app"),
            Group(id: "code", tools: members("code"), name: "Code", detail: "Map, navigate and inspect the project's code"),
            Group(id: "docs", tools: members("docs"), name: "Documentation", detail: "Look things up in project and bundle docs"),
            Group(id: "workflows", tools: members("workflows"), name: "Workflows and skills", detail: "Read a skill's instructions"),
            Group(id: "mcp", tools: members("mcp"), name: "MCP", detail: "Call connector tools you allowed, asking first"),
        ].filter { !$0.tools.isEmpty }
    }

    /// Every row for a session's project, in the popover's order: built in, skills, connectors.
    public static func rows(_ session: Session, workspace: Workspace, home: URL = DataHome.url) -> [Row] {
        let off = ToolCatalogue.disabled(workspace, home: home)
        let change = Access.change(session).permission
        let internet = Access.internet(session, home: home).mode
        var made: [Row] = []
        for group in groups {
            let entries = group.tools.compactMap { ToolCatalogue.entry($0) }
            let switchable = entries.filter { !$0.alwaysOn }
            var detail = group.detail, locked = false
            switch group.id {
            case "commands":
                switch change {
                case .readOnly: detail = "Off in Look only"; locked = true
                case .auto: detail = "Runs in the sandbox"
                default: detail = "Asks before each run"
                }
            case "web":
                if internet == "off" { detail = "Off while Internet is off"; locked = true } else { detail = "Asks before each new site" }
            default: break
            }
            made.append(Row(kind: .builtIn, id: group.id, name: group.name, detail: detail, on: switchable.isEmpty || switchable.contains { !off.contains($0.name) },
                            locked: locked, alwaysOn: switchable.isEmpty, tools: group.tools))
        }
        for skill in Skills.all(workspace, home: home) where !skill.shadowed {
            made.append(Row(kind: .skill, id: skill.name, name: skill.name, detail: skill.origin.hasPrefix("bundle ") ? "Your skill" : "Project skill",
                            on: skill.enabled, locked: false, alwaysOn: false, tools: []))
        }
        for server in (try? Mcp.all(home: home)) ?? [] {
            let how = server.executable == nil ? "HTTP on this computer" : "Local program"
            let count = server.tools.isEmpty ? "" : " · \(server.tools.count) tool\(server.tools.count == 1 ? "" : "s")"
            made.append(Row(kind: .connector, id: server.name, name: server.name, detail: how + count, on: server.enabled, locked: false, alwaysOn: false, tools: []))
        }
        return made
    }

    /// How many rows are effectively on: the Tools chip's count.
    public static func count(_ rows: [Row]) -> Int { rows.filter(\.effectivelyOn).count }

    public static let title = "What Mason can use"
    public static let empty = "None yet"
    public static let sections: [(kind: Kind, title: String)] = [(.builtIn, "Built in"), (.skill, "Skills"), (.connector, "Connectors · MCP")]

    /// The row a name means: a short id or a display name, ignoring case.
    public static func find(_ name: String, in rows: [Row]) -> Row? {
        let wanted = name.lowercased()
        return rows.first { $0.id.lowercased() == wanted } ?? rows.first { $0.name.lowercased() == wanted }
    }

    /// Switches a row through the same functions Settings uses. Returns what to say.
    @discardableResult
    public static func set(_ row: Row, on: Bool, workspace: Workspace, home: URL = DataHome.url) throws -> String {
        switch row.kind {
        case .builtIn:
            if row.alwaysOn { throw MasonError("\(row.name) is always on: Mason cannot work without it.") }
            let switchable = row.tools.compactMap { ToolCatalogue.entry($0) }.filter { !$0.alwaysOn }.map(\.name)
            try Policies.update(home: home, workspace: workspace) { policy in
                policy.disabledTools.removeAll { switchable.contains($0) }
                if !on { policy.disabledTools.append(contentsOf: switchable); policy.disabledTools.sort() }
            }
        case .skill:
            _ = try Skills.set(row.id, on: on, workspace: workspace, home: home)
        case .connector:
            var servers = try Mcp.all(home: home)
            for index in servers.indices where servers[index].name == row.id { servers[index].enabled = on }
            try Mcp.save(servers, home: home)
        }
        let said = "\(row.name) is \(on ? "on" : "off")" + (row.kind == .connector ? "." : " for this project.")
        return row.locked && on ? said + " " + row.detail + "." : said
    }

    public enum Request: Equatable {
        case list
        case set(String, Bool)
        case addMenu
        /// The existing command an add runs, with the rest of the words: /mcp add, /skills new, /bundle install, /languages install.
        case add(command: String, rest: String)
        case usage
    }

    public static let addKinds: [(word: String, detail: String, command: String, verb: String)] = [
        ("skill", "Instructions for recurring work, in .mason/skills (runs /skills new)", "/skills", "new"),
        ("connector", "A tool server (MCP) on this computer (runs /mcp add)", "/mcp", "add"),
        ("extension", "A bundle of skills, connectors and commands (runs /bundle install)", "/bundle", "install"),
        ("language", "A language server for precise code navigation (runs /languages install)", "/languages", "install"),
    ]

    /// Reads /tools arguments.
    public static func parse(_ rest: String) -> Request {
        let words = rest.split(separator: " ", maxSplits: 2, omittingEmptySubsequences: true).map(String.init)
        guard let verb = words.first?.lowercased() else { return .list }
        switch verb {
        case "on", "off":
            guard words.count >= 2 else { return .usage }
            return .set(words.dropFirst().joined(separator: " "), verb == "on")
        case "add":
            guard words.count >= 2 else { return .addMenu }
            guard let kind = addKinds.first(where: { $0.word == words[1].lowercased() }) else { return .addMenu }
            return .add(command: kind.command, rest: kind.verb + (words.count > 2 ? " " + words[2] : ""))
        default: return .usage
        }
    }

    public static let usage = """
        /tools                 What Mason can use in this project, with each switch
        /tools on NAME         Switch a row on, by its short id or name
        /tools off NAME        Switch a row off for this project
        /tools add [KIND]      Add a skill, connector, extension or language
        """

    public static var addMenu: String {
        (addKinds.map { "  " + $0.word.padding(toLength: 11, withPad: " ", startingAt: 0) + $0.detail } + ["/tools add skill NAME · /tools add connector NAME URL|PROGRAM · /tools add extension FOLDER · /tools add language NAME"]).joined(separator: "\n")
    }

    /// What /tools prints: the popover as text.
    public static func render(_ rows: [Row]) -> String {
        var lines = ["What Mason can use · in this project · \(count(rows)) on"]
        let idWidth = min(20, max(10, (rows.map(\.id.count).max() ?? 0) + 2))
        let nameWidth = min(28, max(22, (rows.map(\.name.count).max() ?? 0) + 2))
        for section in sections {
            lines.append(section.title.uppercased())
            let members = rows.filter { $0.kind == section.kind }
            if members.isEmpty { lines.append("  " + empty) }
            for row in members {
                let mark = row.effectivelyOn ? "●" : "○"
                let detail = row.alwaysOn ? "Always on · " + row.detail : row.detail
                lines.append("  \(mark) " + row.id.padding(toLength: idWidth, withPad: " ", startingAt: 0) + row.name.padding(toLength: nameWidth, withPad: " ", startingAt: 0) + detail)
            }
        }
        lines.append("/tools on NAME · /tools off NAME · /tools add")
        return lines.joined(separator: "\n")
    }

    /// /tools for a session's project, except `add KIND`, which the caller hands to the existing command (see `parse`).
    /// A NAME that is not a row but is a tool in the catalogue switches that one tool, as /tools did before.
    public static func command(_ rest: String, session: Session, workspace: Workspace, home: URL = DataHome.url) throws -> String {
        switch parse(rest) {
        case .list: return render(rows(session, workspace: workspace, home: home))
        case .usage: return usage
        case .addMenu, .add: return addMenu
        case .set(let name, let on):
            if let row = find(name, in: rows(session, workspace: workspace, home: home)) { return try set(row, on: on, workspace: workspace, home: home) }
            if ToolCatalogue.entry(name) != nil { return try ToolCatalogue.set(name, on: on, workspace: workspace, home: home) }
            throw MasonError("No tool named \(name). /tools lists them.")
        }
    }
}

/// The Add tools dialog's sections, in order. It opens on Skills.
public enum AddTools {
    public struct Section: Equatable, Identifiable {
        public let id: String
        public let name: String
        public let blurb: String
        public let body: String
    }

    public static let title = "Add tools"
    public static let sections: [Section] = [
        Section(id: "skills", name: "Skills", blurb: "Instructions for recurring work",
                body: "A skill is a folder of instructions Mason reads when a request matches it. Project skills travel with the repo; yours follow you to every project."),
        Section(id: "connectors", name: "Connectors", blurb: "Tool servers (MCP) on this computer",
                body: "Connectors use MCP. Mason runs them on this computer and asks you which of their tools it may call."),
        Section(id: "extensions", name: "Extensions", blurb: "Bundles of skills and connectors",
                body: "An extension bundles skills, connectors and commands. Installing one adds them all, each still switchable on its own."),
        Section(id: "languages", name: "Language support", blurb: "Precise code navigation", body: ""),
    ]

    /// The section `/tools add KIND` opens in the app: skill, connector, extension or language.
    public static func section(forKind word: String) -> String {
        switch word.lowercased() {
        case "connector": return "connectors"
        case "extension": return "extensions"
        case "language": return "languages"
        default: return "skills"
        }
    }

    /// One row of Language support: the name and its state, `Installed · <server>`, an Install button, or the setup hint.
    public struct LanguageRow: Equatable, Identifiable {
        public let id: String
        public let name: String
        /// `Installed · <server>`, `Built in`, or empty when the row offers Install or a hint instead.
        public let state: String
        public let canInstall: Bool
        /// The setup hint, shown muted when Mason cannot install the language itself.
        public let hint: String
    }

    public static let projectLanguagesTitle = "In this project"
    public static let allLanguagesTitle = "All languages"
    public static let findLanguage = "Find a language"

    static func languageRow(_ language: LanguageServers.Language, home: URL) -> LanguageRow {
        if let server = LanguageServers.server(for: language.extensions[0], home: home) {
            return LanguageRow(id: language.key, name: language.name, state: "Installed · " + server.name, canInstall: false, hint: "")
        }
        let said = LanguageServers.described(language, home: home)
        return LanguageRow(id: language.key, name: language.name, state: "", canInstall: said.canInstall, hint: said.canInstall ? "" : said.text)
    }

    /// Language support's two lists: the project's languages (with TypeScript and JavaScript, built in, when the
    /// project has scripts), then every other language in the catalogue. A language in the first is not repeated.
    public static func languages(workspace: Workspace?, home: URL = DataHome.url) -> (project: [LanguageRow], all: [LanguageRow]) {
        let present = workspace.map { LanguageServers.present(in: $0) } ?? []
        var project = present.map { languageRow($0, home: home) }
        if let workspace, LanguageServers.present(scripts: workspace) {
            project.append(LanguageRow(id: "typescript", name: "TypeScript and JavaScript", state: "Built in", canInstall: false, hint: ""))
        }
        let listed = Set(present.map(\.key))
        let all = LanguageServers.known.filter { !listed.contains($0.key) }.map { languageRow($0, home: home) }
        return (project, all)
    }

    /// The rows whose name or id contains the filter, ignoring case.
    public static func filter(_ rows: [LanguageRow], _ text: String) -> [LanguageRow] {
        let wanted = text.trimmingCharacters(in: .whitespaces).lowercased()
        return wanted.isEmpty ? rows : rows.filter { $0.name.lowercased().contains(wanted) || $0.id.lowercased().contains(wanted) }
    }
}
