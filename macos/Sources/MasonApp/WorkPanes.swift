import SwiftUI
import MasonCore

// Settings for the things that are also commands: project policy, experiments, pull requests and background tasks;
// the network; generation settings; bundles. Each control runs the same code as its command.

extension AppModel {
    /// Runs one of the commands shared with the command line. Returns what it says, and a request to put in the
    /// request box when it hands one back.
    func commandText(_ name: String, _ rest: String) async throws -> (text: String, request: String?) {
        let home = store?.folder.deletingLastPathComponent() ?? DataHome.url
        switch name {
        case "/network":
            // In a session the choice is the session's; without one it is the computer's.
            guard session != nil else { return (try NetworkSettings.command(rest, home: home), nil) }
            guard let id = selection, opens(id), var current = session else { throw MasonError(SessionLock.readingWords) }
            let said = try NetworkSettings.sessionCommand(rest, session: &current, home: home)
            save(current)
            return (said, nil)
        case "/bundle": return (try Bundles.command(rest, home: home), nil)
        case "/generation":
            let defaults: Generation.Defaults = rest.isEmpty ? await generationDefaults() : Generation.Defaults()
            return (try Generation.command(rest, endpoint: endpoint, defaults: defaults, home: home), nil)
        case "/languages": return (try await LanguageServers.command(rest, workspace: session.flatMap { try? Workspace($0) }, home: home), nil)
        default: break
        }
        guard let session, let workspace = try? Workspace(session) else { throw MasonError("Open a project first.") }
        switch name {
        case "/policy": return (try Policies.command(rest, workspace: workspace, home: home), nil)
        case "/sandbox": return (try SandboxSettings.command(rest, workspace: session.listedProject, home: home), nil)
        case "/notes": return (try ProjectNotes.command(rest, workspace: workspace, home: home), nil)
        case "/experiment": return (try await Experiments.command(rest, workspace: workspace, home: home), nil)
        case "/deliver": return try await Delivery.command(rest, workspace: workspace, home: home)
        case "/task": return (try await BackgroundTasks.taskCommand(rest, workspace: (try? Workspace(path: session.listedProject)) ?? workspace, endpoint: endpoint, permission: session.askOnly ? .readOnly : session.permission, program: masonProgram, home: home), nil)
        case "/bg": return (try await BackgroundTasks.command(rest, workspace: (try? Workspace(path: session.listedProject)) ?? workspace, endpoint: endpoint, permission: session.askOnly ? .readOnly : session.permission, program: masonProgram, home: home), nil)
        default: throw MasonError("Unknown command \(name).")
        }
    }

    /// What the model in use works with for the settings left alone.
    func generationDefaults() async -> Generation.Defaults {
        await Generation.defaults(for: endpoint, path: server?.modelPath)
    }

    /// Runs a command from a control. A problem is always shown; what the command says is shown when `show` is set.
    func runControl(_ name: String, _ rest: String, show: Bool = false, then: @escaping () -> Void = {}) {
        let box = self.box
        Task {
            do {
                let said = try await commandText(name, rest)
                if show { notice = said.text }
                if let request = said.request, let box { drafts.putBack(request, in: box) }
            } catch {
                notice = describe(error)
            }
            then()
        }
    }
}

/// A text field with a button that submits it, for a control that needs a few words.
struct CommandField: View {
    let prompt: String
    let label: String
    let submit: (String) -> Void
    @State private var text = ""

    var body: some View {
        HStack {
            TextField(prompt, text: $text).textFieldStyle(.roundedBorder).onSubmit(send)
            Button(label, action: send).disabled(text.trimmingCharacters(in: .whitespaces).isEmpty)
        }
    }

    func send() {
        let typed = text.trimmingCharacters(in: .whitespaces)
        guard !typed.isEmpty else { return }
        submit(typed)
        text = ""
    }
}

/// This project's policy, experiments, pull request and background tasks.
struct ProjectPane: View {
    @EnvironmentObject var model: AppModel
    @State private var policy: ProjectPolicy?
    @State private var experiments: [Experiment] = []
    @State private var draft: DeliveryDraft?
    /// Why the policy, the experiments or the draft can't be read.
    @State private var unread: String?
    @State private var unreadExperiments: String?
    @State private var unreadDraft: String?

    var home: URL { model.store?.folder.deletingLastPathComponent() ?? DataHome.url }

    var body: some View {
        Form {
            if model.session == nil {
                Text("Open a project to see its policy, experiments, pull request and background runs.").foregroundStyle(.secondary)
            } else {
                Section {
                    if let unread { UnreadFile(unread) }
                    Toggle("Run the project's hooks", isOn: Binding(get: { policy?.hooks ?? false }, set: { run("/policy", $0 ? "hooks on" : "hooks off") }))
                    LabeledContent("Tools switched off", value: (policy?.disabledTools.isEmpty ?? true) ? "None" : (policy?.disabledTools ?? []).joined(separator: ", "))
                    LabeledContent("Workflows that may run", value: policy?.workflows.map { $0.isEmpty ? "None" : $0.joined(separator: ", ") } ?? "Any")
                    CommandField(prompt: "test lint  (or: any)", label: "Set") { run("/policy", "workflows " + $0) }
                    if policy != nil || unread != nil { Button("Remove Policy") { run("/policy", "clear") } }
                } header: {
                    Text("Project policy")
                } footer: {
                    Text("Limits for this project, kept outside it so nothing in the project can change them. Switch tools on or off under Tools, and skills under Agents. With hooks on, at Auto and Full access, workflows marked afterEdit run after each edit and ones marked beforeVerify must pass before a request may finish. Below those, Mason asks before it runs one marked beforeVerify.")
                }

                Section {
                    if let unreadExperiments { UnreadFile(unreadExperiments) } else if experiments.isEmpty { Text("No experiments").foregroundStyle(.secondary) }
                    ForEach(experiments, id: \.name) { experiment in
                        HStack {
                            VStack(alignment: .leading) {
                                Text(experiment.name)
                                Text(experiment.path).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.head)
                            }
                            Spacer()
                            Button("What Changed") { run("/experiment", "diff " + experiment.name, show: true) }
                            Button("Forget") { run("/experiment", "forget " + experiment.name) }
                        }
                    }
                    CommandField(prompt: "Name of a new experiment", label: "Start") { run("/experiment", "new " + $0, show: true) }
                    CommandField(prompt: "NAME  PATH  (a file's hunks)", label: "Show") { run("/experiment", "diff " + $0, show: true) }
                    CommandField(prompt: "NAME  PATH  ID  (or: all)", label: "Apply") { run("/experiment", "apply " + $0, show: true) }
                } header: {
                    Text("Experiments")
                } footer: {
                    Text("Copies of this project in their own Git worktrees, each started from the project exactly as it stood. Try something there, then bring back the hunks you want.")
                }

                Section {
                    if let draft {
                        HStack {
                            VStack(alignment: .leading) {
                                Text(draft.title)
                                Text("Onto \(draft.base) · commit \(String(draft.commit.prefix(12))) · " + (draft.url ?? "not published")).font(.caption).foregroundStyle(.secondary)
                            }
                            Spacer()
                            if draft.url == nil { Button("Publish") { run("/deliver", "publish", show: true) } } else {
                                Button("Feedback") { run("/deliver", "feedback", show: true) }
                                Button("Send to Mason") { run("/deliver", "feedback send", show: true) }
                            }
                        }
                    } else if let unreadDraft { UnreadFile(unreadDraft) } else {
                        Text("No draft").foregroundStyle(.secondary)
                    }
                    CommandField(prompt: "Branch to review against, such as main", label: "Review") { run("/deliver", "review " + $0, show: true) }
                    CommandField(prompt: "main  all  Title of the pull request", label: "Draft") { run("/deliver", "draft " + $0, show: true) }
                } header: {
                    Text("Pull request")
                } footer: {
                    Text("One commit made from the hunks you choose, without touching your files, index or branches. Publishing pushes it to a new branch and opens a draft pull request through gh.")
                }

                BackgroundSection()
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
        .onComingBack(perform: load)
    }

    func load() {
        guard let session = model.session, let workspace = try? Workspace(session) else { return }
        policy = Policies.load(home: home, workspace: workspace.project, includeExpired: true)
        unread = Policies.problem(home: home, workspace: workspace.project)
        experiments = Experiments.list(workspace, home: home)
        unreadExperiments = Experiments.problem(home: home)
        draft = Delivery.current(workspace, home: home)
        unreadDraft = Delivery.problem(home: home)
    }

    func run(_ name: String, _ rest: String, show: Bool = false) { model.runControl(name, rest, show: show, then: load) }
}

/// Folders of skills and documentation installed for every project.
struct BundlesPane: View {
    @EnvironmentObject var model: AppModel
    @State private var bundles: [InstalledBundle] = []

    var home: URL { model.store?.folder.deletingLastPathComponent() ?? DataHome.url }

    var body: some View {
        Form {
            Section {
                if bundles.isEmpty { Text("No bundles are installed").foregroundStyle(.secondary) }
                ForEach(bundles, id: \.name) { bundle in
                    HStack {
                        VStack(alignment: .leading) {
                            Text("\(bundle.name) \(bundle.version)")
                            if !bundle.description.isEmpty { Text(bundle.description).font(.caption).foregroundStyle(.secondary) }
                        }
                        Spacer()
                        Button("Add Its Servers") { run("servers \(bundle.name) add", show: true) }
                        Button("Remove") { run("remove " + bundle.name) }
                    }
                }
                Button("Install a Bundle…") {
                    let panel = NSOpenPanel()
                    panel.canChooseDirectories = true
                    panel.canChooseFiles = false
                    panel.allowsMultipleSelection = false
                    panel.prompt = "Install"
                    if panel.runModal() == .OK, let folder = panel.url { run("install " + folder.path, show: true) }
                }
            } header: {
                Text("Bundles")
            } footer: {
                Text("A bundle is a folder with bundle.json, skills/NAME/SKILL.md and docs/*.md. Its skills and documentation become available in every project. It may also name MCP servers; those are added switched off, for you to look at first.")
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
    }

    func load() { bundles = Bundles.list(home: home) }
    func run(_ rest: String, show: Bool = false) { model.runControl("/bundle", rest, show: show, then: load) }
}

/// The language servers that check edits: which are installed, and installing the ones a language's own tool can fetch.
struct LanguagesPane: View {
    @EnvironmentObject var model: AppModel
    @State private var everything = false
    @State private var rows: [LanguageRow] = []
    /// Why the user's own list of servers can't be read.
    @State private var unread: String?
    @State private var installing: String?

    struct LanguageRow: Identifiable {
        let id: String
        let name: String
        let text: String
        let canInstall: Bool
    }

    var home: URL { model.store?.folder.deletingLastPathComponent() ?? DataHome.url }
    var workspace: Workspace? { model.session.flatMap { try? Workspace($0) } }

    var body: some View {
        Form {
            Section {
                if let unread { UnreadFile(unread) }
                if workspace != nil { Toggle("Show every language, not only this project's", isOn: $everything) }
                if rows.isEmpty { Text("No file in this project is in a language Mason knows a server for").foregroundStyle(.secondary) }
                ForEach(rows) { row in
                    HStack {
                        VStack(alignment: .leading) {
                            Text(row.name)
                            Text(row.text).font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        if installing == row.id { ProgressView().controlSize(.small) }
                        if row.canInstall { Button("Install") { install(row) }.disabled(installing != nil) }
                    }
                }
            } header: {
                Text("Language servers")
            } footer: {
                Text("After each edit Mason hands the file to its language's server, and the errors the server reports go back to the model. A server runs in the sandbox in Auto, and asks first otherwise. Mason installs a server only when you choose Install, using that language's own tool. One you installed yourself is found on the PATH.")
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
        .onComingBack { if LanguageServers.problem(home: home) != unread { load() } }
        .onChange(of: everything) { _, _ in load() }
    }

    func load() {
        let home = home
        var listed = LanguageServers.known
        if !everything, let workspace { listed = LanguageServers.present(in: workspace) }
        var made: [LanguageRow] = []
        for language in listed {
            let said = LanguageServers.described(language, home: home, in: workspace)
            made.append(LanguageRow(id: language.key, name: language.name, text: said.text, canInstall: said.canInstall))
        }
        rows = made
        unread = LanguageServers.problem(home: home)
    }

    func install(_ row: LanguageRow) {
        installing = row.id
        model.runControl("/languages", "install " + row.id, show: true) {
            installing = nil
            load()
        }
    }
}

/// Temperature, top P and the like, kept for the model in use.
struct GenerationSection: View {
    @EnvironmentObject var model: AppModel
    @State private var values: [String: Double] = [:]
    /// Why the saved settings can't be read.
    @State private var unread: String?
    @State private var defaults = Generation.Defaults()

    var home: URL { model.store?.folder.deletingLastPathComponent() ?? DataHome.url }

    var body: some View {
        Section {
            if model.endpoint == nil {
                Text("Start or choose a model first").foregroundStyle(.secondary)
            } else {
                if let unread { UnreadFile(unread) }
                ForEach(Generation.fields, id: \.key) { field in
                    LabeledContent(field.label, value: used(field))
                    CommandField(prompt: range(field), label: "Set") { run(field.key + " " + $0) }
                }
                if !values.isEmpty { Button("Use the Server's Defaults") { run("clear") } }
            }
        } header: {
            Text("Generation settings")
        } footer: {
            Text("Kept for " + (model.endpoint.map { "\($0.model) at \($0.url)" } ?? "the model in use") + ", and sent whenever it works as the coding agent. A setting you leave alone is the server's. Top K, Min P and repeat penalty are llama.cpp's. Chats have their own options.")
        }
        .onAppear(perform: load)
        .onComingBack(perform: load)
        .task(id: model.endpoint) {
            defaults = Generation.Defaults()
            defaults = await model.generationDefaults()
        }
    }

    /// What was set, else what is used instead.
    func used(_ field: Generation.Field) -> String {
        guard let value = values[field.key] else { return defaults.shown(field) }
        return Generation.shown(value, field)
    }

    func range(_ field: Generation.Field) -> String {
        field.key == "seed" ? "A whole number, or off" : "\(Generation.shown(field.low, field)) to \(Generation.shown(field.high, field)), or off"
    }

    func load() {
        values = model.endpoint.map { Generation.values(for: $0, home: home) } ?? [:]
        unread = Generation.problem(home: home)
    }
    func run(_ rest: String) { model.runControl("/generation", rest, then: load) }
}

// MARK: the search box over everything

extension AppModel {
    /// Gathers what there is to search and shows the box.
    func showPalette() {
        let home = store?.folder.deletingLastPathComponent() ?? DataHome.url
        var items: [PaletteItem] = []
        for item in sessions {
            items.append(PaletteItem(kind: .session, title: item.title, detail: "Session in " + (item.workspace as NSString).lastPathComponent, value: item.id.uuidString))
        }
        for folder in projects {
            items.append(PaletteItem(kind: .project, title: (folder as NSString).lastPathComponent, detail: "Project at " + folder, value: folder))
        }
        for command in Palette.commands {
            items.append(PaletteItem(kind: .command, title: command.name, detail: command.detail, value: command.name))
        }
        if let current = session {
            for command in Customization.commands(home: home, workspace: current.workspace) {
                items.append(PaletteItem(kind: .command, title: "/" + command.name, detail: command.description.isEmpty ? "Your command" : command.description, value: "/" + command.name))
            }
            if let workspace = try? Workspace(path: current.workspace), let listing = try? workspace.files(limit: 3000) {
                for path in listing.paths {
                    items.append(PaletteItem(kind: .file, title: (path as NSString).lastPathComponent, detail: path, value: path))
                }
            }
        }
        for chat in chats {
            items.append(PaletteItem(kind: .chat, title: chat.title, detail: "Chat", value: chat.id.uuidString))
        }
        paletteItems = items
        paletteShown = true
    }

    /// Goes to what was chosen.
    func open(_ item: PaletteItem) {
        paletteShown = false
        switch item.kind {
        case .session:
            pane = .code
            selection = UUID(uuidString: item.value)
        case .project:
            pane = .code
            if let latest = sessions(in: item.value).first { selection = latest.id } else { newSession(in: item.value) }
        case .file:
            pane = .code
            panel = "files"
            fileLine = 1
            fileShown = item.value
            showChanges = true
        case .command:
            pane = .code
            draft = item.value + " "
        case .chat:
            pane = .chat
            chatSelection = UUID(uuidString: item.value)
        }
    }
}

struct PaletteView: View {
    @EnvironmentObject var model: AppModel
    @State private var query = ""
    @State private var chosen: String?
    @FocusState private var typing: Bool

    var found: [PaletteItem] { Palette.matches(model.paletteItems, query: query) }

    var body: some View {
        VStack(spacing: 0) {
            TextField("Search sessions, projects, files, commands and chats", text: $query)
                .textFieldStyle(.plain)
                .font(.title3)
                .padding(14)
                .focused($typing)
                .onSubmit { choose() }
                .onKeyPress(.downArrow) { move(1); return .handled }
                .onKeyPress(.upArrow) { move(-1); return .handled }
                .onKeyPress(.escape) { model.paletteShown = false; return .handled }
            Divider()
            if found.isEmpty {
                Text("Nothing matches").foregroundStyle(.secondary).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollViewReader { proxy in
                    List(found, selection: $chosen) { item in
                        HStack(spacing: 10) {
                            Image(systemName: symbol(item.kind)).foregroundStyle(.secondary).frame(width: 18)
                            VStack(alignment: .leading) {
                                Text(item.title).lineLimit(1)
                                Text(item.detail).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                            }
                            Spacer()
                        }
                        .contentShape(Rectangle())
                        .onTapGesture { model.open(item) }
                        .tag(item.id)
                    }
                    .onChange(of: chosen) { _, id in
                        if let id { proxy.scrollTo(id) }
                    }
                }
            }
        }
        .frame(width: 640, height: 440)
        .onAppear {
            typing = true
            chosen = found.first?.id
        }
        .onChange(of: query) { _, _ in chosen = found.first?.id }
    }

    func symbol(_ kind: PaletteItem.Kind) -> String {
        switch kind {
        case .session: return "terminal"
        case .project: return "folder"
        case .file: return "doc.text"
        case .command: return "command"
        case .chat: return "bubble.left"
        }
    }

    func move(_ by: Int) {
        let list = found
        guard !list.isEmpty else { return }
        let at = list.firstIndex { $0.id == chosen } ?? -1
        chosen = list[min(list.count - 1, max(0, at + by))].id
    }

    func choose() {
        let list = found
        if let item = list.first(where: { $0.id == chosen }) ?? list.first { model.open(item) }
    }
}
