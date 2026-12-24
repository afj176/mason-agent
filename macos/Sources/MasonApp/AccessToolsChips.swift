import SwiftUI
import MasonCore

// The request box's Access and Tools chips, their popovers and the Add tools dialog. The words come from MasonCore
// (Access, ToolRows, AddTools), so the app says what /access and /tools say.

extension AppModel {
    var dataHome: URL { store?.folder.deletingLastPathComponent() ?? DataHome.url }

    /// Sets the session's Internet choice, stored where /network stores it.
    func setInternet(_ mode: String) {
        guard var current = editable(), !running else { return }
        Access.setInternet(mode, session: &current, home: dataHome)
        save(current)
    }

    /// Opens the Add tools dialog on a section: skills, connectors, extensions or languages.
    func showAddTools(_ section: String = "skills") {
        addToolsSection = section
        addToolsShown = true
    }

    // The update check, its settings and the update card's actions are in AppModel+Models.swift.
}

/// A switch-like count pill, as the Tools chips show.
struct CountPill: View {
    let count: Int
    var body: some View {
        Text("\(count)")
            .font(.system(size: 11, weight: .semibold)).monospacedDigit()
            .padding(.horizontal, 6).padding(.vertical, 1)
            .background(Brand.accent.opacity(0.18), in: Capsule())
    }
}

/// Opens Settings on the Project tab.
struct ProjectSettingsLink: View {
    @EnvironmentObject var model: AppModel
    @Environment(\.openSettings) private var openSettings
    var before: () -> Void = {}

    var body: some View {
        Button("Project settings") {
            before()
            model.settingsTab = "project"
            openSettings()
        }
        .buttonStyle(.link)
    }
}

// MARK: Access

/// The access chip in the request box (docs/design/access.md): pencil, the level's name, chevron, tinted with the
/// theme accent. It opens What Mason may do.
struct AccessChip: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    @State private var open = false

    /// Accent-dark text: the accent toward the text colour on light windows, the accent itself on dark ones.
    static let ink = Brand.themed { t, dark in dark ? t.accent : ThemeFamilies.mix(t.accent, t.text, 0.3) }

    // Split into small typed pieces: as one expression this body was too much for the type checker.
    var body: some View {
        let level: AccessLevel = AccessLevel.of(session)
        let tip: String = "\(AccessLevel.menuTitle): \(level.detail) \(AccessLevel.switchHint)."
        let name: String = "Access: \(level.name)"
        return Button(action: { open.toggle() }, label: { chipLabel(level) })
            .buttonStyle(.plain)
            .fixedSize()
            .disabled(model.running)
            .help(tip)
            .accessibilityLabel(name)
            .popover(isPresented: $open, arrowEdge: .bottom) { menu }
            .sheet(isPresented: $model.fullAccessAsk) { FullAccessWarning().environmentObject(model) }
    }

    /// Amber while Full access is on (board A): amber border, light amber fill, the shield icon.
    static let amber = Brand.caution

    private var menu: some View {
        AccessMenu(fallback: session, close: { open = false }).environmentObject(model)
    }

    private func chipLabel(_ level: AccessLevel) -> some View {
        let shape = RoundedRectangle(cornerRadius: Size.radius)
        let full = level == .full
        let tint: Color = full ? AccessChip.amber : Brand.accent
        return HStack(spacing: 5) {
            Image(systemName: full ? "shield.lefthalf.filled" : "pencil").font(.system(size: 11, weight: .semibold))
            Text(level.name).font(.system(size: 12, weight: .medium))
            Image(systemName: "chevron.down").font(.system(size: 8, weight: .semibold))
        }
        .lineLimit(1)
        .foregroundStyle(full ? AccessChip.amber : AccessChip.ink)
        .padding(.horizontal, 9)
        .frame(height: Size.control)
        .background(tint.opacity(0.12), in: shape)
        .overlay(shape.stroke(tint.opacity(0.6), lineWidth: 1))
        .contentShape(shape)
    }
}

/// What Mason may do: the five levels, then Internet, the review and commit switches, and More access settings….
struct AccessMenu: View {
    @EnvironmentObject var model: AppModel
    let fallback: Session
    let close: () -> Void
    @State private var more = false

    var body: some View {
        let current = model.session ?? fallback
        Group {
            if more { AccessMoreSettings(session: current, back: { more = false }, close: close) } else { levels(current) }
        }
        .padding(8)
        .frame(width: 400)
        .disabled(model.running)
    }

    func levels(_ current: Session) -> some View {
        let level = AccessLevel.of(current)
        let internet = Access.internet(current, home: model.dataHome)
        return VStack(alignment: .leading, spacing: 2) {
            Text(AccessLevel.menuTitle.uppercased())
                .font(.system(size: 11, weight: .semibold)).tracking(0.4).foregroundStyle(Brand.muted)
                .padding(.horizontal, 10).padding(.top, 4).padding(.bottom, 6)
            ForEach(AccessLevel.allCases, id: \.self) { item in
                Button { model.setLevel(item); close() } label: {
                    HStack(alignment: .top, spacing: 8) {
                        Image(systemName: "checkmark").font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(Brand.accent).opacity(item == level ? 1 : 0).frame(width: 14).padding(.top, 2)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(item.name).font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink)
                            Text(item.detail).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                        }
                        Spacer(minLength: 0)
                    }
                    .padding(.horizontal, 8).padding(.vertical, 6)
                    .background(item == level ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityLabel(item.name + ". " + item.detail)
                .accessibilityAddTraits(item == level ? .isSelected : [])
            }
            Divider().padding(.vertical, 4)
            HStack(spacing: 8) {
                Text("Internet").font(.system(size: Size.ui)).foregroundStyle(Brand.ink)
                Spacer(minLength: 8)
                // Full access opens any site without asking: the choice waits until another level is picked.
                if level == .full {
                    Text(Access.fullInternet).font(.system(size: 12)).foregroundStyle(Brand.muted)
                } else {
                    Picker("Internet", selection: Binding(get: { internet.mode }, set: { model.setInternet($0) })) {
                        ForEach(Access.internets, id: \.word) { choice in Text(choice.name).tag(choice.mode) }
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                    .fixedSize()
                    .accessibilityLabel("Internet")
                }
            }
            .padding(.horizontal, 10).padding(.vertical, 4)
            .help(internet.detail)
            let reviews: Bool = current.reviewsWhenDone(model.changesDefaults)
            switchRow(ChangesMode.switchTitle, on: reviews, help: reviews ? ChangesMode.switchOnDetail : ChangesMode.switchOffDetail) {
                model.setReviewsWhenDone($0)
            }
            switchRow(ChangesMode.commitTitle, on: current.commitAfterRun == true, help: "Commits the files each run changed, with the request as the message") {
                model.setCommitAfterRun($0)
            }
            Button(AccessLevel.moreSettings) { more = true }
                .buttonStyle(.link)
                .font(.system(size: 12))
                .foregroundStyle(Brand.muted)
                .padding(.horizontal, 10).padding(.top, 6).padding(.bottom, 4)
                .help("The command shell and the project's access settings")
        }
    }

    /// A line with its words at the left and a switch at the right.
    func switchRow(_ title: String, on: Bool, help: String, set: @escaping (Bool) -> Void) -> some View {
        HStack(spacing: 8) {
            Text(title).font(.system(size: Size.ui)).foregroundStyle(Brand.ink)
            Spacer(minLength: 8)
            Toggle(title, isOn: Binding(get: { on }, set: set))
                .toggleStyle(.switch).controlSize(.mini).labelsHidden()
        }
        .padding(.horizontal, 10).padding(.vertical, 4)
        .help(help)
    }
}

/// The first time Full access is picked on this Mac (board A): what it means, Cancel or Turn on full access.
struct FullAccessWarning: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 8) {
                Image(systemName: "shield.lefthalf.filled").font(.system(size: 18, weight: .semibold)).foregroundStyle(AccessChip.amber)
                Text(AccessLevel.fullWarningTitle).font(.system(size: 15, weight: .semibold))
            }
            Text(AccessLevel.fullWarningText).font(.system(size: Size.ui)).fixedSize(horizontal: false, vertical: true)
            VStack(alignment: .leading, spacing: 4) {
                ForEach(AccessLevel.fullWarningBullets, id: \.self) { bullet in
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text("•").foregroundStyle(Brand.muted)
                        Text(bullet).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                    }
                }
            }
            .font(.system(size: 12))
            HStack {
                Spacer()
                Button(AccessLevel.fullWarningCancel, role: .cancel) { model.fullAccessAsk = false }
                    .keyboardShortcut(.cancelAction)
                    .buttonStyle(ShellButtonStyle(size: 13))
                // Amber, as the chip is while Full access is on.
                Button { model.confirmFullAccess() } label: {
                    Text(AccessLevel.fullWarningConfirm).font(.system(size: 13, weight: .medium)).foregroundStyle(Brand.surface)
                        .padding(.horizontal, 12).frame(height: Size.control)
                        .background(AccessChip.amber, in: RoundedRectangle(cornerRadius: Size.radius))
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}

/// After the access chip while "Allow all commands this session" is on (board B): `Commands allowed ✕`.
struct CommandsAllowedPill: View {
    @EnvironmentObject var model: AppModel
    let session: Session

    var body: some View {
        HStack(spacing: 4) {
            Text(SessionAllow.pill).font(.system(size: 11, weight: .medium))
            Button { model.askBeforeCommands(session) } label: {
                Image(systemName: "xmark").font(.system(size: 8, weight: .bold))
            }
            .buttonStyle(.plain)
            .help(SessionAllow.pillClear)
            .accessibilityLabel(SessionAllow.pillClear)
        }
        .foregroundStyle(AccessChip.amber)
        .padding(.horizontal, 8)
        .frame(height: Size.control - 6)
        .background(AccessChip.amber.opacity(0.12), in: Capsule())
        .overlay(Capsule().stroke(AccessChip.amber.opacity(0.5), lineWidth: 1))
        .fixedSize()
    }
}

/// More access settings…: the command shell and the project's settings, where the Access popover kept them.
struct AccessMoreSettings: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let back: () -> Void
    let close: () -> Void
    @State private var shell = true

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Button { back() } label: {
                HStack(spacing: 4) {
                    Image(systemName: "chevron.left").font(.system(size: 10, weight: .semibold))
                    Text(AccessLevel.menuTitle)
                }
                .font(.system(size: 12)).foregroundStyle(Brand.muted)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            VStack(alignment: .leading, spacing: 2) {
                Text(String(AccessLevel.moreSettings.dropLast())).font(.system(size: 14, weight: .semibold))
                Text("This session · " + URL(fileURLWithPath: session.workspace).lastPathComponent).font(.system(size: 11)).foregroundStyle(.secondary)
            }
            DisclosureGroup(isExpanded: $shell) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(Shell.path).font(.system(size: Size.ui, design: .monospaced)).textSelection(.enabled)
                    Text(Access.shellNote).font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                }
                .padding(.top, 4)
                .frame(maxWidth: .infinity, alignment: .leading)
            } label: {
                Text("Command shell: " + Access.shellName)
            }
            ProjectSettingsLink(before: close)
        }
        .padding(8)
    }
}

// MARK: Tools

/// The toolbox chip: `Tools` and how many rows are on. It opens What Mason can use.
struct ToolsChip: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    @State private var open = false
    @State private var rows: [ToolRows.Row] = []

    /// What the rows depend on: the session's access choices, and the Add tools dialog closing.
    var key: String { "\(session.id)|\(session.permission.rawValue)|\(session.askOnly)|\(session.network ?? "")|\(model.toolsRevision)" }

    var body: some View {
        let count = ToolRows.count(rows)
        Button { open.toggle() } label: {
            HStack(spacing: 5) {
                Image(systemName: "wrench.and.screwdriver")
                Text("Tools")
                CountPill(count: count)
            }
            .lineLimit(1)
        }
        .buttonStyle(.plain).controlChip()
        .help("What Mason can use in this project: built-in tools, skills and connectors")
        .accessibilityLabel("Tools, \(count) on")
        .popover(isPresented: $open, arrowEdge: .bottom) {
            ToolsPopover(fallback: session, close: { open = false }, changed: load).environmentObject(model)
        }
        .task(id: key) { load() }
        .onChange(of: open) { _, shown in if !shown { load() } }
    }

    func load() {
        guard let workspace = try? Workspace(session) else { rows = []; return }
        rows = ToolRows.rows(model.session ?? session, workspace: workspace, home: model.dataHome)
    }
}

struct ToolsPopover: View {
    @EnvironmentObject var model: AppModel
    let fallback: Session
    let close: () -> Void
    let changed: () -> Void
    @State private var rows: [ToolRows.Row] = []
    /// Why a section can't show what is saved.
    @State private var problems: [ToolRows.Kind: String] = [:]
    @State private var filter = ""
    /// Set when browser or desktop tools were just switched on, to say whether the model can look at what they show.
    @State private var adviseImages = false

    var current: Session { model.session ?? fallback }
    var workspace: Workspace? { try? Workspace(current) }
    var shown: [ToolRows.Row] {
        let wanted = filter.trimmingCharacters(in: .whitespaces).lowercased()
        return wanted.isEmpty ? rows : rows.filter { $0.name.lowercased().contains(wanted) || $0.id.lowercased().contains(wanted) }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(ToolRows.title).font(.system(size: 14, weight: .semibold))
                    Text("In this project · \(ToolRows.count(rows)) on").font(.system(size: 11)).foregroundStyle(.secondary)
                }
                Spacer()
                TextField("Find a tool", text: $filter)
                    .textFieldStyle(.roundedBorder)
                    .frame(width: 150)
                    .accessibilityLabel("Find a tool")
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    ForEach(Array(ToolRows.sections.enumerated()), id: \.offset) { _, section in
                        VStack(alignment: .leading, spacing: 8) {
                            Text(section.title).font(.system(size: 11, weight: .semibold)).foregroundStyle(.secondary)
                            let members = shown.filter { $0.kind == section.kind }
                            if let problem = problems[section.kind] { UnreadFile(problem).font(.system(size: 11)) } else if members.isEmpty {
                                Text(ToolRows.empty).font(.system(size: Size.ui)).foregroundStyle(.secondary)
                            }
                            ForEach(members) { row in rowView(row) }
                        }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.trailing, 4)
            }
            .frame(height: 340)
            if adviseImages { ImageAdviceView() }
            HStack {
                Button("Add tools…") {
                    close()
                    model.showAddTools()
                }
                .buttonStyle(.borderedProminent)
                Spacer()
                ProjectSettingsLink(before: close)
            }
        }
        .padding(16)
        .frame(width: 420)
        .onAppear(perform: load)
        .onChange(of: model.toolsRevision) { _, _ in load() }
    }

    @ViewBuilder
    func rowView(_ row: ToolRows.Row) -> some View {
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 1) {
                Text(row.name)
                Text(row.detail).font(.system(size: 11)).foregroundStyle(.secondary).lineLimit(2)
            }
            Spacer()
            if row.alwaysOn {
                Text("Always on").font(.system(size: 11, weight: .semibold))
                    .padding(.horizontal, 7).padding(.vertical, 2)
                    .background(Color.primary.opacity(0.08), in: Capsule())
            } else {
                Toggle(row.switchLabel, isOn: Binding(get: { row.on && !row.locked }, set: { set(row, $0) }))
                    .toggleStyle(.switch)
                    .controlSize(.small)
                    .labelsHidden()
                    .disabled(row.locked || workspace == nil || model.running)
                    .help(row.switchLabel)
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(row.accessibleName)
    }

    func load() {
        guard let workspace else { rows = []; problems = [:]; return }
        rows = ToolRows.rows(current, workspace: workspace, home: model.dataHome)
        problems = ToolRows.problems(workspace, home: model.dataHome)
    }

    func set(_ row: ToolRows.Row, _ on: Bool) {
        guard let workspace else { return }
        do { try ToolRows.set(row, on: on, workspace: workspace, home: model.dataHome) } catch { model.notice = model.describe(error) }
        if on, row.kind == .builtIn, ["browser", "computer"].contains(row.id) { adviseImages = true }
        load()
        changed()
    }
}

/// When the model in use can't read images: why pages and windows need one that does, and the way to it. Shows nothing
/// when it reads images.
struct ImageAdviceView: View {
    @EnvironmentObject var model: AppModel
    @State private var problem: String?
    @State private var best: ImageCandidate?

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if let problem {
                Text(problem).font(.system(size: Size.ui)).foregroundStyle(Brand.caution).fixedSize(horizontal: false, vertical: true)
                HStack(spacing: 10) {
                    if let best, let item = model.localModels.first(where: { $0.path == best.path }) {
                        Button("Use " + best.name) { model.pick(item) }.disabled(model.modelBusy != nil)
                    }
                    Button("Show models that can") { model.modelsPage.showImageModels(); model.pane = .models }.buttonStyle(LinkButtonStyle())
                }
            }
        }
        .task(id: model.endpoint?.model) { await check() }
    }

    @MainActor func check() async {
        guard let endpoint = model.endpoint else { problem = nil; return }
        let home = model.dataHome, files = model.localModels, inUse = model.server?.modelPath
        let reads: Bool
        if let file = model.server?.model {
            reads = await Task.detached { ModelAbilities.readsImages(file, home: home) }.value
        } else if let client = try? OpenAIClient(endpoint) {
            reads = await ModelAbilities.declared(for: client, home: home)?.vision == true
        } else { return }
        problem = ImageWords.problem(model: model.modelName, readsImages: reads)
        guard problem != nil else { return }
        // Reading every model's header is file work: it is done off the main thread.
        let memory = CardMemory.now(loaded: model.loaded.servers.map(\.use))
        best = await Task.detached { ImageCandidate.best(ImageCandidate.find(files, inUse: inUse, memory: memory, home: home)) }.value
    }
}

// MARK: Add tools

/// The Add tools dialog: Skills, Connectors, Extensions and Language support, each reusing what Settings does.
struct AddToolsSheet: View {
    @EnvironmentObject var model: AppModel
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(AddTools.title).font(.system(size: 16, weight: .semibold))
                Spacer()
            }
            .padding(.horizontal, 16).padding(.vertical, 12)
            Divider()
            HStack(spacing: 0) {
                List(selection: Binding(get: { Optional(model.addToolsSection) }, set: { if let picked = $0 { model.addToolsSection = picked } })) {
                    ForEach(AddTools.sections) { section in
                        VStack(alignment: .leading, spacing: 2) {
                            Text(section.name).fontWeight(.medium)
                            Text(section.blurb).font(.system(size: 11)).foregroundStyle(.secondary)
                        }
                        .padding(.vertical, 3)
                        .tag(section.id)
                    }
                }
                .listStyle(.sidebar)
                .frame(width: 220)
                Divider()
                Group {
                    switch model.addToolsSection {
                    case "connectors": AddConnectorSection()
                    case "extensions": AddExtensionSection()
                    case "languages": AddLanguageSection()
                    default: AddSkillSection()
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            }
            Divider()
            HStack {
                Spacer()
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
            .padding(12)
        }
        .frame(width: 780, height: 540)
    }
}

/// A section's heading and body text in the Add tools dialog.
struct AddToolsIntro: View {
    let id: String
    var body: some View {
        if let section = AddTools.sections.first(where: { $0.id == id }) {
            VStack(alignment: .leading, spacing: 6) {
                Text(section.name).font(.system(size: 14, weight: .semibold))
                if !section.body.isEmpty { Text(section.body).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true) }
            }
        }
    }
}

struct AddSkillSection: View {
    @EnvironmentObject var model: AppModel
    @State private var creating = false

    var workspace: Workspace? { model.session.flatMap { try? Workspace($0) } }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            AddToolsIntro(id: "skills")
            HStack {
                Button("New skill…") { creating = true }.disabled(workspace == nil)
                Button("Show skills folder") { showFolder() }.disabled(workspace == nil)
            }
            if workspace == nil { Text("Open a project first.").foregroundStyle(.secondary) }
            Spacer()
        }
        .padding(20)
        .sheet(isPresented: $creating) {
            if let workspace { NewSkillSheet(workspace: workspace, home: model.dataHome) { creating = false }.environmentObject(model) }
        }
    }

    /// Opens the project's .mason/skills folder, making it first when it is not there yet.
    func showFolder() {
        guard let workspace else { return }
        let folder = workspace.root.appendingPathComponent(".mason/skills")
        do {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            NSWorkspace.shared.open(folder)
        } catch { model.notice = model.describe(error) }
    }
}

/// The new-skill flow Settings uses: a name and what it is for, then .mason/skills/NAME/SKILL.md opens.
struct NewSkillSheet: View {
    @EnvironmentObject var model: AppModel
    let workspace: Workspace
    let home: URL
    let done: () -> Void
    @State private var newName = ""
    @State private var newDescription = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("New skill").font(.system(size: Size.ui, weight: .semibold))
            TextField("Name, such as release", text: $newName).textFieldStyle(.roundedBorder)
            TextField("What it is for", text: $newDescription).textFieldStyle(.roundedBorder)
            Text("Mason makes .mason/skills/NAME/SKILL.md in this project and opens it.").font(.system(size: 11)).foregroundStyle(.secondary)
            HStack {
                Spacer()
                Button("Cancel", role: .cancel) { done() }.keyboardShortcut(.cancelAction)
                Button("Create") { create() }.keyboardShortcut(.defaultAction).disabled(newName.trimmingCharacters(in: .whitespaces).isEmpty)
            }
        }
        .padding(16)
        .frame(width: 380)
    }

    func create() {
        do {
            let file = try Skills.create(newName.trimmingCharacters(in: .whitespaces), description: newDescription, workspace: workspace)
            done()
            model.toolsRevision += 1
            NSWorkspace.shared.open(file)
        } catch { model.notice = model.describe(error) }
    }
}

/// The add-server form, reworded: a name, how it runs, then its tools to choose from before adding it.
struct AddConnectorSection: View {
    @EnvironmentObject var model: AppModel
    @State private var name = ""
    @State private var local = true
    @State private var address = ""
    @State private var environment = ""
    @State private var offered: [McpTool] = []
    @State private var chosen: Set<String> = []
    @State private var asking = false
    @State private var added: String?

    /// The server as the form describes it now.
    func described() throws -> McpServer {
        let words = McpEnvironment.words(address), trimmed = name.trimmingCharacters(in: .whitespaces), tools = offered.map(\.name).filter { chosen.contains($0) }
        guard local else { return McpServer(name: trimmed, endpoint: address.trimmingCharacters(in: .whitespaces), tools: tools) }
        guard let program = words.first else { throw MasonError("Give the program, then its arguments.") }
        return McpServer(name: trimmed, tools: tools, executable: try McpEnvironment.require(program), arguments: Array(words.dropFirst()), env: try McpEnvironment.parse(environment))
    }
    var addressLabel: String { local ? "Program and arguments" : "Address" }
    var addressPrompt: String { local ? "npx -y docs-mcp, or /full/path/to/program --flag" : "https://HOST/mcp or http://127.0.0.1:PORT/mcp" }
    var ready: Bool { !name.trimmingCharacters(in: .whitespaces).isEmpty && !address.trimmingCharacters(in: .whitespaces).isEmpty }

    var body: some View {
        Form {
            Section {
                AddToolsIntro(id: "connectors")
            }
            Section {
                TextField("Name", text: $name)
                Picker("How it runs", selection: $local) {
                    Text("Local program").tag(true)
                    Text("HTTP or HTTPS").tag(false)
                }
                .pickerStyle(.segmented)
                TextField(addressLabel, text: $address, prompt: Text(addressPrompt))
                if local {
                    // docs/design/review-fixes.md §20: what the program finds in its environment.
                    LabeledContent("Environment (one per line, NAME=value)") {
                        TextEditor(text: $environment).font(.system(.callout, design: .monospaced)).frame(minHeight: 44, maxHeight: 88)
                            .accessibilityLabel("Environment (one per line, NAME=value)")
                    }
                    Text("Values are kept in Mason's data folder on this computer. ${NAME} is read from your environment when the server starts.").font(.caption).foregroundStyle(.secondary)
                }
                HStack {
                    Button(asking ? "Asking…" : "Find its tools") { find() }.disabled(!ready || asking)
                    if asking { ProgressView().controlSize(.small) }
                }
            }
            if !offered.isEmpty {
                Section {
                    ForEach(offered, id: \.name) { tool in
                        Toggle(isOn: Binding(get: { chosen.contains(tool.name) }, set: { on in if on { chosen.insert(tool.name) } else { chosen.remove(tool.name) } })) {
                            HStack(spacing: 6) {
                                Text(tool.name)
                                if let tag = tool.tag {
                                    Text(tag).font(.system(size: 11, weight: .semibold))
                                        .padding(.horizontal, 6).padding(.vertical, 1)
                                        .background((tool.readOnly == true ? Brand.success : Brand.caution).opacity(0.18), in: Capsule())
                                }
                            }
                            if !tool.description.isEmpty { Text(tool.description) }
                        }
                        .toggleStyle(.checkbox)
                    }
                } header: {
                    Text("Tools Mason may call")
                }
            }
            Section {
                Button("Add connector") { add() }.disabled(!ready || asking)
                if let added { Text("Added \(added). Switch it in Tools.").foregroundStyle(.secondary) }
            }
        }
        .formStyle(.grouped)
        .onChange(of: address) { _, _ in offered = []; chosen = [] }
        .onChange(of: local) { _, _ in offered = []; chosen = [] }
        .onChange(of: environment) { _, _ in offered = []; chosen = [] }
    }

    func find() {
        let candidate: McpServer
        do { candidate = try described(); try Mcp.validate(candidate) } catch { model.notice = model.describe(error); return }
        asking = true
        Task {
            do {
                offered = try await Mcp.discover(candidate)
                // Nothing is allowed until it is ticked, as with /mcp add.
                chosen = []
            } catch { model.notice = "\(candidate.name) did not answer: " + model.describe(error) }
            asking = false
        }
    }

    func add() {
        do {
            let made = try described()
            try Mcp.validate(made)
            var all = try Mcp.toChange(home: model.dataHome)
            guard !all.contains(where: { $0.name.lowercased() == made.name.lowercased() }) else { throw MasonError("A connector named \(made.name) is already added.") }
            all.append(made)
            try Mcp.save(all, home: model.dataHome)
            added = made.name
            name = ""; address = ""; environment = ""; offered = []; chosen = []
            model.toolsRevision += 1
        } catch { model.notice = model.describe(error) }
    }
}

/// Installing an extension (a bundle) and the installed ones, with their existing actions.
struct AddExtensionSection: View {
    @EnvironmentObject var model: AppModel
    @State private var bundles: [InstalledBundle] = []

    var body: some View {
        Form {
            Section {
                AddToolsIntro(id: "extensions")
                Button("Choose extension…") {
                    let panel = NSOpenPanel()
                    panel.canChooseDirectories = true
                    panel.canChooseFiles = false
                    panel.allowsMultipleSelection = false
                    panel.prompt = "Install"
                    if panel.runModal() == .OK, let folder = panel.url { run("install " + folder.path, show: true) }
                }
            }
            Section {
                if bundles.isEmpty { Text("No extensions are installed").foregroundStyle(.secondary) }
                ForEach(bundles, id: \.name) { bundle in
                    HStack {
                        VStack(alignment: .leading) {
                            Text("\(bundle.name) \(bundle.version)")
                            if !bundle.description.isEmpty { Text(bundle.description).font(.system(size: 11)).foregroundStyle(.secondary) }
                        }
                        Spacer()
                        Button("Add Its Servers") { run("servers \(bundle.name) add", show: true) }
                        Button("Remove") { run("remove " + bundle.name) }
                    }
                }
            } header: {
                Text("Installed")
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
    }

    func load() { bundles = Bundles.list(home: model.dataHome) }
    func run(_ rest: String, show: Bool = false) {
        model.runControl("/bundle", rest, show: show) {
            load()
            model.toolsRevision += 1
        }
    }
}

/// Language support: the project's languages, then every other language in the catalogue, with a filter.
struct AddLanguageSection: View {
    @EnvironmentObject var model: AppModel
    @State private var project: [AddTools.LanguageRow] = []
    @State private var all: [AddTools.LanguageRow] = []
    /// Why the user's own list of servers can't be read.
    @State private var unread: String?
    @State private var filter = ""
    @State private var installing: String?

    var workspace: Workspace? { model.session.flatMap { try? Workspace($0) } }

    var body: some View {
        Form {
            Section {
                AddToolsIntro(id: "languages")
                if let unread { UnreadFile(unread) }
            }
            Section {
                if project.isEmpty { Text("None yet").foregroundStyle(.secondary) }
                ForEach(project) { row in rowView(row) }
            } header: {
                Text(AddTools.projectLanguagesTitle)
            }
            Section {
                TextField(AddTools.findLanguage, text: $filter)
                    .accessibilityLabel(AddTools.findLanguage)
                let shown = AddTools.filter(all, filter)
                if shown.isEmpty { Text("None yet").foregroundStyle(.secondary) }
                ForEach(shown) { row in rowView(row) }
            } header: {
                Text(AddTools.allLanguagesTitle)
            }
        }
        .formStyle(.grouped)
        .onAppear(perform: load)
        .onComingBack { if LanguageServers.problem(home: model.dataHome) != unread { load() } }
    }

    @ViewBuilder
    func rowView(_ row: AddTools.LanguageRow) -> some View {
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                Text(row.name)
                if !row.state.isEmpty { Text(row.state).font(.system(size: 11)).foregroundStyle(.secondary) }
                if !row.hint.isEmpty { Text(row.hint).font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true) }
            }
            Spacer()
            if installing == row.id { ProgressView().controlSize(.small) }
            if row.canInstall {
                Button("Install") { install(row) }
                    .disabled(installing != nil)
                    .accessibilityLabel("Install " + row.name)
            }
        }
    }

    func load() {
        let lists = AddTools.languages(workspace: workspace, home: model.dataHome)
        project = lists.project
        all = lists.all
        unread = LanguageServers.problem(home: model.dataHome)
    }

    func install(_ row: AddTools.LanguageRow) {
        installing = row.id
        model.runControl("/languages", "install " + row.id, show: true) {
            installing = nil
            load()
        }
    }
}
