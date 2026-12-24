import SwiftUI
import MasonCore

/// The saved rules of the current project (docs/design/review-fixes.md §1): a row to add one, then the list.
struct ApprovalsPane: View {
    @EnvironmentObject var model: AppModel
    @State private var rules: [ApprovalRules.Rule] = []
    /// What the list says when its file can't be read.
    @State private var unread: String?
    @State private var refuses = false
    @State private var edits = false
    @State private var text = ""
    /// What is wrong with the rule in the row.
    @State private var problem: String?

    var body: some View {
        Form {
            Section {
                if model.session == nil {
                    Text("Open a project to see the rules saved for it.").foregroundStyle(.secondary)
                } else {
                    addRow
                    if let unread {
                        UnreadRules(problem: unread, folder: ApprovalRules.folder(DataHome.url))
                    } else if rules.isEmpty {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("No saved rules")
                            Text("Add one here, or choose Always allow… on a question to stop being asked for that command, folder or MCP tool in this project.")
                                .font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }
                ForEach(Array(rules.enumerated()), id: \.offset) { _, rule in
                    LabeledContent {
                        Button("Revoke") { revoke(rule) }
                    } label: {
                        Text((rule.deny == true ? "Deny " : "Allow ") + rule.tool.replacingOccurrences(of: "_", with: " "))
                        Text(rule.covers).font(.system(.caption, design: .monospaced))
                    }
                }
            } header: {
                Text("Saved rules")
            } footer: {
                Text("What Mason may do in this project without asking, and what it never does. Rules never widen the sandbox.")
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
        .onChange(of: model.selection) { _, _ in problem = nil; load() }
        .onComingBack(perform: load)
    }

    /// One row: what the rule does, what it is for, its text and Add rule. What is wrong with it shows under them.
    var addRow: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Picker("What the rule does", selection: $refuses) {
                    Text("Always allow").tag(false)
                    Text("Always deny").tag(true)
                }
                .pickerStyle(.segmented).labelsHidden().fixedSize()
                Picker("What the rule is for", selection: $edits) {
                    Text("Commands").tag(false)
                    Text("Edits").tag(true)
                }
                .pickerStyle(.segmented).labelsHidden().fixedSize()
                TextField(edits ? "A file or a folder in the project" : "The start of a command", text: $text, prompt: Text(edits ? "secrets/" : "git push"))
                    .textFieldStyle(.roundedBorder).labelsHidden().autocorrectionDisabled()
                    .font(.system(size: Size.ui, design: .monospaced))
                    .onSubmit(add)
                Button("Add rule", action: add)
            }
            if let problem {
                Text(problem).font(.callout).foregroundStyle(Brand.critical).fixedSize(horizontal: false, vertical: true)
            }
        }
        .onChange(of: text) { _, now in if !now.isEmpty { problem = nil } }
        .onChange(of: edits) { _, _ in problem = nil }
    }

    func load() {
        let saved = model.session.map { ApprovalRules(workspace: $0.listedProject) }
        rules = saved?.rules ?? []
        unread = saved?.problem
    }

    func add() {
        guard let session = model.session else { return }
        do {
            let rule = try ApprovalRules.make(tool: edits ? EditRules.tool : "run_command", allow: !refuses, typed: text, project: session.workspace)
            var saved = ApprovalRules(workspace: session.listedProject)
            try saved.add(rule)
            text = ""; problem = nil
        } catch { problem = model.describe(error) }
        load()
    }

    func revoke(_ rule: ApprovalRules.Rule) {
        guard let session = model.session else { return }
        // `mason` changes the same list, so the rule is looked up again.
        var saved = ApprovalRules(workspace: session.listedProject)
        do {
            try saved.mayChange()
            if let index = saved.rules.firstIndex(of: rule) { try saved.remove(at: index) }
        } catch { model.notice = model.describe(error) }
        load()
    }
}

/// Where something is listed while its file can't be read: what is wrong, and the folder it is in.
struct UnreadRules: View {
    let problem: String
    let folder: URL

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            UnreadFile(problem)
            Text(SandboxPaths.shown(folder.path)).font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
        }
    }
}

/// Custom agents and slash commands the current project defines.
struct AgentsPane: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        let workspace = model.session?.workspace
        let agents = workspace.map { Customization.agents(home: DataHome.url, workspace: $0) } ?? []
        let commands = workspace.map { Customization.commands(home: DataHome.url, workspace: $0) } ?? []
        Form {
            Section {
                if agents.isEmpty { Text(workspace == nil ? "Open a project first." : "No custom agents. Add a Markdown file to .mason/agents in the project.").foregroundStyle(.secondary) }
                ForEach(agents, id: \.name) { agent in
                    let current = model.session?.agent?.lowercased() == agent.name.lowercased()
                    LabeledContent {
                        Button(current ? "In Use" : "Use") { model.chooseAgent(agent.name) }.disabled(current || model.running)
                    } label: {
                        Text(agent.name)
                        Text("\(agent.description)  ·  \(agent.source)")
                    }
                }
                if model.session?.agent != nil {
                    LabeledContent {
                        Button("Use Default") { model.chooseAgent("none") }.disabled(model.running)
                    } label: {
                        Text("Default agent")
                        Text("Go back to Mason without extra instructions.")
                    }
                }
            } header: {
                Text("Agents")
            } footer: {
                Text("Standing instructions for a session, as Markdown files in .mason/agents (also .agents/agents and .claude/agents).")
            }
            Section {
                if commands.isEmpty { Text(workspace == nil ? "Open a project first." : "No custom commands. Add a Markdown file to .mason/commands in the project.").foregroundStyle(.secondary) }
                ForEach(commands, id: \.name) { command in
                    LabeledContent("/" + command.name) { Text("\(command.description)  ·  \(command.source)").foregroundStyle(.secondary) }
                }
            } header: {
                Text("Slash commands")
            } footer: {
                Text("Requests you run by name, as Markdown files in .mason/commands (also .claude/commands and .opencode/command). Type the name in the request box.")
            }
            SkillsSection()
        }
        .formStyle(.grouped)
    }
}

/// Every built-in tool by group, each with a switch for the current project; then the MCP servers and the internet.
struct ToolsPane: View {
    @EnvironmentObject var model: AppModel
    @State private var off: Set<String> = []
    @State private var internet = "ask"
    @State private var projectHosts: [String] = []
    /// What the list of sites says when the project's saved rules can't be read.
    @State private var unread: String?
    @State private var chatHosts: [String] = []
    /// Why the project's policy, the internet settings, the sites Chat may read or the sandbox's choices can't be read.
    @State private var unreadPolicy: String?
    @State private var unreadInternet: String?
    @State private var unreadProjects: String?
    @State private var unreadSites: String?
    @State private var unreadSandbox: String?
    @State private var sandbox = ProjectSandbox()
    @State private var blockHomeReads = false

    var home: URL { model.store?.folder.deletingLastPathComponent() ?? DataHome.url }
    var workspace: Workspace? { model.session.flatMap { try? Workspace($0) } }
    /// The project the sandbox choices belong to: a worktree session's project, not the worktree.
    var project: String? { model.session?.listedProject }

    var body: some View {
        Form {
            if workspace == nil {
                Text("Open a project to switch its tools on or off.").foregroundStyle(.secondary)
            }
            if let unreadPolicy { UnreadFile(unreadPolicy) }
            ForEach(ToolCatalogue.groups, id: \.self) { group in
                Section {
                    ForEach(ToolCatalogue.entries.filter { $0.group == group }, id: \.name) { tool in
                        Toggle(isOn: Binding(get: { tool.alwaysOn || !off.contains(tool.name) }, set: { on in change(tool, on) })) {
                            Text(tool.name)
                            Text(detail(tool))
                        }
                        .disabled(tool.alwaysOn || workspace == nil)
                    }
                } header: {
                    Text(title(group))
                }
            }
            McpSection()
            Section {
                if let unreadInternet {
                    UnreadRules(problem: unreadInternet + " It counts as off.", folder: home)
                } else {
                    Picker("Internet", selection: Binding(get: { internet }, set: { setInternet($0) })) {
                        ForEach(Array(NetworkSettings.modes.enumerated()), id: \.offset) { index, mode in
                            Text(NetworkSettings.modeLabels[index]).tag(mode)
                        }
                    }
                    Text(NetworkSettings.describe(internet)).font(.caption).foregroundStyle(.secondary)
                }
                if let unreadProjects { UnreadRules(problem: unreadProjects, folder: home) }
                if let unread {
                    UnreadRules(problem: unread, folder: ApprovalRules.folder(home))
                } else if projectHosts.isEmpty && chatHosts.isEmpty && unreadSites == nil {
                    Text("No host is always allowed.").foregroundStyle(.secondary)
                }
                ForEach(projectHosts, id: \.self) { host in
                    LabeledContent {
                        Button("Remove") { forget(host, chat: false) }
                    } label: {
                        Text(host)
                        Text("Always allowed in this project")
                    }
                }
                if let unreadSites { UnreadFile(unreadSites) }
                ForEach(chatHosts, id: \.self) { host in
                    LabeledContent {
                        Button("Remove") { forget(host, chat: true) }
                    } label: {
                        Text(host)
                        Text("Always allowed in Chat")
                    }
                }
            } header: {
                Text("Internet")
            } footer: {
                Text(NetworkSettings.note + " The setting for this computer; a session can choose its own with /network.")
            }
            Section {
                if let unreadSandbox { UnreadFile(unreadSandbox) }
                Toggle(isOn: Binding(get: { sandbox.localServers }, set: { on in changeSandbox { $0.localServers = on } })) {
                    Text("Local servers")
                    Text("Commands may listen on this computer, and other commands and the browser may reach them")
                }
                .disabled(project == nil)
                Toggle(isOn: Binding(get: { blockHomeReads }, set: { setBlockHomeReads($0) })) {
                    Text("Block reading outside the project")
                    Text("Commands see only the project, the folders they may write and the system")
                }
                if project != nil && unreadSandbox == nil && sandbox.writable.isEmpty && sandbox.unreadable.isEmpty && sandbox.environment.isEmpty {
                    Text("No other folders are writable.").foregroundStyle(.secondary)
                }
                ForEach(sandbox.writable, id: \.self) { folder in
                    LabeledContent {
                        Button("Remove") { forgetSandbox(folder) }
                    } label: {
                        Text(SandboxPaths.shown(folder))
                        Text("Writable in this project")
                    }
                }
                ForEach(sandbox.unreadable, id: \.self) { path in
                    LabeledContent {
                        Button("Remove") { forgetSandbox(path) }
                    } label: {
                        Text(SandboxPaths.shown(path))
                        Text("Hidden from this project's commands")
                    }
                }
                ForEach(sandbox.environment, id: \.self) { name in
                    LabeledContent {
                        Button("Remove") { forgetSandbox(name) }
                    } label: {
                        Text(name)
                        Text("Passed to this project's commands")
                    }
                }
            } header: {
                Text("Sandbox")
            } footer: {
                Text("Commands in Auto write the project, the temporary folder and ~/Library/Caches. A folder you allow when a command is blocked is listed here; /sandbox adds and removes them.")
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
        .onChange(of: model.selection) { _, _ in load() }
        .onComingBack(perform: load)
    }

    func title(_ group: String) -> String {
        switch group {
        case "core": return "Core"
        case "code": return "Code"
        case "docs": return "Documentation"
        case "workflows": return "Workflows and skills"
        case "jobs": return "Background programs"
        case "browser": return "Browser"
        case "computer": return "Computer use"
        case "mcp": return "MCP"
        case "web": return "Web"
        default: return group
        }
    }

    func detail(_ tool: ToolCatalogue.Entry) -> String {
        var parts = [tool.summary]
        if tool.alwaysOn { parts.append("always on") }
        if tool.changes { parts.append("changes files or runs commands") }
        if tool.internet { parts.append("uses the internet") }
        return parts.joined(separator: "  ·  ")
    }

    func load() {
        off = workspace.map { ToolCatalogue.disabled($0, home: home) } ?? []
        internet = NetworkSettings.mode(home: home)
        projectHosts = model.session.map { NetworkSettings.alwaysAllowed(home: home, workspace: $0.listedProject).sorted() } ?? []
        unread = model.session.flatMap { ApprovalRules(home: home, workspace: $0.listedProject).problem }
        chatHosts = NetworkSettings.chatHosts(home: home)
        sandbox = project.map { SandboxSettings.project(home: home, workspace: $0) } ?? ProjectSandbox()
        blockHomeReads = SandboxSettings.blockHomeReads(home: home)
        unreadPolicy = workspace.flatMap { Policies.problem(home: home, workspace: $0.project) }
        unreadInternet = NetworkSettings.computerProblem(home: home)
        unreadProjects = NetworkSettings.projectsProblem(home: home)
        unreadSites = NetworkSettings.chatHostsProblem(home: home)
        unreadSandbox = SandboxSettings.problem(home: home)
    }

    func changeSandbox(_ change: (inout ProjectSandbox) -> Void) {
        guard let project else { return }
        var choices = SandboxSettings.project(home: home, workspace: project)
        change(&choices)
        do { try SandboxSettings.save(choices, home: home, workspace: project) } catch { model.notice = model.describe(error) }
        load()
    }

    func forgetSandbox(_ entry: String) {
        guard let project else { return }
        do { try SandboxSettings.forget(entry, home: home, workspace: project) } catch { model.notice = model.describe(error) }
        load()
    }

    func setBlockHomeReads(_ on: Bool) {
        do { try SandboxSettings.setBlockHomeReads(on, home: home) } catch { model.notice = model.describe(error) }
        load()
    }

    func change(_ tool: ToolCatalogue.Entry, _ on: Bool) {
        guard let workspace else { return }
        do { _ = try ToolCatalogue.set(tool.name, on: on, workspace: workspace, home: home) } catch { model.notice = model.describe(error) }
        load()
    }

    func setInternet(_ mode: String) {
        do { _ = try NetworkSettings.command(mode, home: home) } catch { model.notice = model.describe(error) }
        load()
    }

    func forget(_ host: String, chat: Bool) {
        do {
            if chat { try NetworkSettings.removeChatHost(host, home: home) }
            else if let session = model.session { try NetworkSettings.forget(host, home: home, workspace: session.listedProject) }
        } catch { model.notice = model.describe(error) }
        load()
    }
}

/// The project's skills and those of installed bundles: switch each on or off, open it, or make a new one.
struct SkillsSection: View {
    @EnvironmentObject var model: AppModel
    @State private var skills: [SkillEntry] = []
    /// Why the project's policy can't be read, which says what is switched off.
    @State private var unread: String?
    @State private var viewing = false
    @State private var viewTitle = ""
    @State private var viewText = ""
    @State private var creating = false

    var home: URL { model.store?.folder.deletingLastPathComponent() ?? DataHome.url }
    var workspace: Workspace? { model.session.flatMap { try? Workspace($0) } }

    var body: some View {
        Section {
            if workspace == nil {
                Text("Open a project first.").foregroundStyle(.secondary)
            } else if skills.isEmpty {
                Text("No skills yet. A skill is .mason/skills/NAME/SKILL.md in the project.").foregroundStyle(.secondary)
            }
            if let unread { UnreadFile(unread) }
            ForEach(Array(skills.enumerated()), id: \.offset) { _, skill in
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(skill.name)
                        Text("\(skill.origin)  ·  \(skill.description)").font(.caption).foregroundStyle(.secondary).lineLimit(2)
                    }
                    Spacer()
                    Button("Open") { NSWorkspace.shared.open(skill.file) }
                    Button("Show in Folder") { NSWorkspace.shared.activateFileViewerSelecting([skill.file]) }
                    Button("View") { show(skill) }
                    if let note = skill.hiddenBy {
                        Text(note).font(.caption).foregroundStyle(.secondary).lineLimit(2).frame(maxWidth: 150, alignment: .trailing)
                    } else {
                        Toggle("Use \(skill.name)", isOn: Binding(get: { skill.enabled }, set: { on in change(skill, on) })).labelsHidden()
                    }
                }
            }
            if workspace != nil {
                Button("New Skill…") { creating = true }
                    .sheet(isPresented: $creating) {
                        if let workspace {
                            NewSkillSheet(workspace: workspace, home: home) { creating = false; load() }.environmentObject(model)
                        }
                    }
            }
        } header: {
            Text("Skills")
        } footer: {
            Text("Instructions for particular kinds of work, as .mason/skills/NAME/SKILL.md (also .claude/skills and .agents/skills) and from bundles. Mason reads the one that fits before doing that work. A switch applies to this project.")
        }
        .onAppear(perform: load)
        .onComingBack(perform: load)
        .onChange(of: model.selection) { _, _ in load() }
        .sheet(isPresented: $viewing) {
            VStack(alignment: .leading, spacing: 10) {
                Text(viewTitle).font(.headline).lineLimit(1).truncationMode(.middle)
                ScrollView {
                    Text(viewText).font(.system(.body, design: .monospaced)).textSelection(.enabled).frame(maxWidth: .infinity, alignment: .leading)
                }
                HStack {
                    Spacer()
                    Button("Done") { viewing = false }.keyboardShortcut(.defaultAction)
                }
            }
            .padding(16)
            .frame(width: 560, height: 460)
        }
    }

    func load() {
        skills = workspace.map { Skills.all($0, home: home) } ?? []
        unread = workspace.flatMap { Policies.problem(home: home, workspace: $0.project) }
    }

    func show(_ skill: SkillEntry) {
        viewTitle = skill.file.path
        viewText = (try? String(contentsOf: skill.file, encoding: .utf8)) ?? skill.body
        viewing = true
    }

    func change(_ skill: SkillEntry, _ on: Bool) {
        guard let workspace else { return }
        do { _ = try Skills.set(skill.name, on: on, workspace: workspace, home: home) } catch { model.notice = model.describe(error) }
        load()
    }
}

/// MCP servers registered for every project, and which of their tools Mason may call.
struct McpSection: View {
    @EnvironmentObject var model: AppModel
    @State private var servers: [McpServer] = []
    /// Why the list can't be read.
    @State private var unread: String?
    @State private var offered: [String: [McpTool]] = [:]
    @State private var asking: String?
    @State private var newName = ""
    @State private var newAddress = ""
    @State private var importable: [McpServer] = []
    @State private var signingIn: String?

    /// The open project's folder, whose .mcp.json is offered for import.
    var project: URL? { model.session.map { URL(fileURLWithPath: $0.workspace) } }

    var body: some View {
            Section {
                if !importable.isEmpty {
                    HStack {
                        Text("This project's .mcp.json lists " + importable.map(\.name).joined(separator: ", ") + ".").foregroundStyle(.secondary)
                        Spacer()
                        Button("Import") { importProject() }
                    }
                }
                if let unread { UnreadFile(unread) } else if servers.isEmpty { Text("No MCP servers.").foregroundStyle(.secondary) }
                ForEach(servers, id: \.name) { server in
                    VStack(alignment: .leading, spacing: 6) {
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(server.name).fontWeight(.medium)
                                Text(server.transport).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                                Text(server.tools.isEmpty ? "No tools allowed yet" : "May call: " + server.tools.joined(separator: ", ")).font(.caption).foregroundStyle(.secondary)
                                if let names = McpEnvironment.names(server) { Text("Environment: " + names).font(.caption).foregroundStyle(.secondary) }
                            }
                            Spacer()
                            if server.executable == nil {
                                if McpOAuth.signedIn(server, home: DataHome.url) {
                                    Button("Sign Out") { McpOAuth.signOut(server, home: DataHome.url); load() }
                                } else {
                                    Button(signingIn == server.name ? "Signing In…" : "Sign In") { signIn(server) }.disabled(signingIn != nil)
                                }
                            }
                            Button(asking == server.name ? "Asking…" : "Discover Tools") { discover(server) }.disabled(asking != nil)
                            Button("Remove", role: .destructive) { change { $0.removeAll { $0.name == server.name } } }
                            Toggle("Use \(server.name)", isOn: Binding(get: { server.enabled }, set: { on in change { all in for index in all.indices where all[index].name == server.name { all[index].enabled = on } } }))
                                .labelsHidden()
                        }
                        ForEach(offered[server.name] ?? [], id: \.name) { tool in
                            Toggle(isOn: Binding(get: { server.tools.contains(tool.name) }, set: { on in
                                change { all in
                                    for index in all.indices where all[index].name == server.name {
                                        all[index].tools.removeAll { $0 == tool.name }
                                        if on { all[index].tools.append(tool.name) }
                                    }
                                }
                            })) {
                                Text(tool.name)
                                Text(tool.description)
                            }
                            .padding(.leading, 18)
                        }
                    }
                }
                HStack {
                    TextField("Name", text: $newName).frame(width: 110)
                    TextField("https://HOST/mcp, http://127.0.0.1:PORT/mcp, or [--env NAME=VALUE] PROGRAM and its arguments", text: $newAddress)
                    Button("Add") { add() }.disabled(newName.trimmingCharacters(in: .whitespaces).isEmpty || newAddress.trimmingCharacters(in: .whitespaces).isEmpty)
                }
            } header: {
                Text("MCP servers")
            } footer: {
                Text("Servers whose tools Mason may call. Every call shows its arguments and asks first, and a server on another computer asks before Mason first talks to it. Registered for all projects, in Mason's data folder.")
            }
            .onAppear(perform: load)
            .onComingBack(perform: load)
            .onChange(of: model.selection) { _, _ in load() }
    }

    func load() {
        servers = (try? Mcp.all(home: DataHome.url)) ?? []
        unread = Mcp.problem(home: DataHome.url)
        importable = project.map { Mcp.importable($0, home: DataHome.url) } ?? []
    }

    /// Registers the project's .mcp.json servers, with no tools allowed yet.
    func importProject() {
        do {
            if let project { model.notice = try Mcp.importProject(project, home: DataHome.url) }
        } catch { model.notice = model.describe(error) }
        load()
    }

    /// Signs in to an HTTPS server in the browser (OAuth with PKCE).
    func signIn(_ server: McpServer) {
        signingIn = server.name
        Task {
            do { try await McpOAuth.login(server, home: DataHome.url) { url in DispatchQueue.main.async { NSWorkspace.shared.open(url) } } }
            catch { model.notice = "\(server.name): " + model.describe(error) }
            signingIn = nil
            load()
        }
    }

    /// Applies a change to the saved registrations and shows the result.
    func change(_ edit: (inout [McpServer]) -> Void) {
        do {
            var all = try Mcp.toChange(home: DataHome.url)
            edit(&all)
            try Mcp.save(all, home: DataHome.url)
        } catch { model.notice = model.describe(error) }
        load()
    }

    func add() {
        do {
            let server = try McpEnvironment.typed([newName.trimmingCharacters(in: .whitespaces)] + McpEnvironment.words(newAddress))
            try Mcp.validate(server)
            var all = try Mcp.toChange(home: DataHome.url)
            all.append(server)
            try Mcp.save(all, home: DataHome.url)
            newName = ""; newAddress = ""
            load()
            discover(server)
        } catch { model.notice = model.describe(error) }
    }

    func discover(_ server: McpServer) {
        asking = server.name
        Task {
            do { offered[server.name] = try await Mcp.discover(server) }
            catch { model.notice = "\(server.name) did not answer: " + model.describe(error) }
            asking = nil
        }
    }
}

/// Requests Mason runs by itself.
struct SchedulesPane: View {
    @EnvironmentObject var model: AppModel
    @State private var schedules: [Schedule] = []
    /// Those whose project folder is gone.
    @State private var gone: Set<UUID> = []
    /// What to show when the list can't be read.
    @State private var unreadable: String?
    @State private var newSchedule = ""

    var body: some View {
        Form {
            Section {
                if let unreadable { Text(unreadable).foregroundStyle(.secondary).help(DataHome.url.path) }
                else if schedules.isEmpty { Text("No schedules. Add one below; it will work in the current project with the model that is running now.").foregroundStyle(.secondary) }
                ForEach(schedules) { schedule in
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(schedule.name).fontWeight(.medium)
                            Text("\(schedule.summary)  ·  \(schedule.auto ? "Auto" : "Plan")  ·  \(URL(fileURLWithPath: schedule.workspace).lastPathComponent)").font(.caption).foregroundStyle(.secondary)
                            Text(schedule.prompt).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                            if gone.contains(schedule.id) { Text(Schedules.folderGone + ": " + schedule.workspace).font(.caption).foregroundStyle(.secondary).lineLimit(2) }
                            else if !schedule.lastOutcome.isEmpty { Text("Last run: \(schedule.lastOutcome)").font(.caption).foregroundStyle(.secondary).lineLimit(2) }
                        }
                        Spacer()
                        Button("Run Now") { model.scheduleCommand("run " + schedule.name) }
                        Button("Remove", role: .destructive) { run("remove " + schedule.name) }
                        Toggle("Run \(schedule.name) on schedule", isOn: Binding(get: { schedule.enabled }, set: { run(($0 ? "on " : "off ") + schedule.name) })).labelsHidden()
                    }
                }
                HStack {
                    TextField("NAME daily 09:00 [auto] -- what to do   (also hourly :MM, weekdays HH:MM, weekly DAY HH:MM)", text: $newSchedule)
                        .onSubmit(add)
                    Button("Add", action: add).disabled(newSchedule.trimmingCharacters(in: .whitespaces).isEmpty)
                }
            } header: {
                Text("Schedules")
            } footer: {
                Text("Mason runs these while the app is open, or when mason --run-due is run. A scheduled run is unattended: nothing is approved for it, so it runs at Plan unless it is marked Auto.")
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
    }

    func load() {
        do { schedules = try Schedules.read(home: DataHome.url); unreadable = nil }
        catch { schedules = []; unreadable = model.describe(error) }
        gone = Set(schedules.filter { !Schedules.folderThere($0) }.map(\.id))
    }

    /// Runs a /schedule command quietly; problems are shown, successes show in the list.
    func run(_ arguments: String) {
        do { _ = try Schedules.command(arguments, home: DataHome.url, workspace: model.session?.workspace ?? NSHomeDirectory(), endpoint: model.endpoint) }
        catch { model.notice = model.describe(error) }
        load()
    }

    func add() {
        let text = newSchedule.trimmingCharacters(in: .whitespaces)
        guard !text.isEmpty else { return }
        let before = schedules.count
        run("add " + text)
        if schedules.count > before { newSchedule = "" }
    }
}

/// Why a file Mason saved can't be read, where its content would be (docs/design/review-fixes.md §26).
struct UnreadFile: View {
    let words: String
    init(_ words: String) { self.words = words }

    var body: some View {
        Text(words).foregroundStyle(Brand.critical).fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
    }
}

extension View {
    /// Reads again when the user comes back to Mason: the file may have been put right in another program.
    func onComingBack(perform read: @escaping () -> Void) -> some View {
        onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in read() }
    }
}
