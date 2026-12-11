import SwiftUI
import AppKit
import MasonCore

// The thread-first window (docs/design/thread-first.md §1): a title bar with the model chip, a 252 point sidebar that
// folds to a 52 point rail, and the centre: a session, a chat, Models or the new-session screen.

/// Sizes from the spec's board 4, in points.
enum Size {
    static let sidebar: CGFloat = 252
    static let rail: CGFloat = 52
    static let row: CGFloat = 30
    static let control: CGFloat = 28
    static let toolbarControl: CGFloat = 30
    static let header: CGFloat = 48
    static let thread: CGFloat = 720
    static let threadBeside: CGFloat = 520
    static let radius: CGFloat = 6
    static let ui: CGFloat = 13
    static let chat: CGFloat = 14
}

extension Brand {
    /// The fill of a selected row or segment.
    static let selected = Color.primary.opacity(0.075)
    /// The request bubble.
    static let bubble = Color.primary.opacity(0.06)
}

// MARK: buttons

/// A bordered control, 28 points high (30 in toolbars), 6 point radius, 12–13 point text. `primary` fills it with
/// the accent: one per screen.
struct ShellButtonStyle: ButtonStyle {
    var primary = false
    var height: CGFloat = Size.control
    var size: CGFloat = 12
    var padding: CGFloat = 10
    @Environment(\.isEnabled) private var enabled

    func makeBody(configuration: Configuration) -> some View {
        let shape = RoundedRectangle(cornerRadius: Size.radius)
        return configuration.label
            .font(.system(size: size, weight: primary ? .medium : .regular))
            .lineLimit(1)
            .foregroundStyle(primary ? Brand.onAccent : Brand.ink)
            .padding(.horizontal, padding)
            .frame(height: height)
            .background(primary ? Brand.accent : Brand.surface, in: shape)
            .overlay(shape.stroke(primary ? Color.clear : Brand.seam, lineWidth: 1))
            .contentShape(shape)
            .opacity(enabled ? (configuration.isPressed ? 0.75 : 1) : 0.45)
            .fixedSize()
    }
}

/// A text link in the accent colour.
struct LinkButtonStyle: ButtonStyle {
    var size: CGFloat = 12
    @Environment(\.isEnabled) private var enabled
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: size))
            .foregroundStyle(Brand.accent)
            .opacity(enabled ? (configuration.isPressed ? 0.6 : 1) : 0.45)
            .contentShape(Rectangle())
    }
}

// MARK: title bar

/// The model chip in the title bar: a dot and `<model> · local`, or the connection name, or the load in progress. It
/// opens the model picker; when a load failed, `Why?` opens the reason.
struct TitleModelChip: View {
    @EnvironmentObject var model: AppModel
    @State private var showWhy = false
    @State private var picking = false

    var body: some View {
        let chip = model.modelChip
        let failed = chip.reason != nil
        HStack(spacing: 6) {
            Button { picking = true } label: {
                HStack(spacing: 6) {
                    dot(chip.dot)
                    Text(chip.text).lineLimit(1).truncationMode(.middle)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(chip.reason ?? (model.modelReady ? "Running at \(model.endpoint?.url ?? ""). Choose another model." : chip.isLoading ? chip.text : "No model is running. Choose one to load."))
            .accessibilityLabel("Model: " + chip.text)
            .popover(isPresented: $picking, arrowEdge: .bottom) {
                ModelPicker { picking = false }.environmentObject(model)
            }
            if let reason = chip.reason {
                Button(ModelChipState.why) { showWhy = true }
                    .buttonStyle(LinkButtonStyle())
                    .popover(isPresented: $showWhy) { why(chip.text, reason) }
            }
        }
        .font(.system(size: 12))
        .foregroundStyle(failed ? Brand.critical : Brand.muted)
        .padding(.horizontal, 10)
        .frame(height: 26)
        .frame(maxWidth: 360)
        .background(failed ? Brand.critical.opacity(0.10) : Brand.selected, in: RoundedRectangle(cornerRadius: Size.radius))
    }

    /// Why?: the reason in plain words and the next step. A model this llama.cpp can't run offers Update and load (the
    /// llama.cpp Mason manages) or the release page (your own llama-server).
    func why(_ title: String, _ reason: String) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(title).font(.system(size: Size.ui, weight: .semibold))
            Text(reason).font(.system(size: 12)).foregroundStyle(Brand.ink)
                .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
            HStack(spacing: 6) {
                if let failure = model.modelFailure, let tooOld = failure.tooOld {
                    if tooOld.managed, let file = failure.model {
                        Button(RuntimeGate.updateAndLoad) { showWhy = false; model.updateRuntimeAndLoad(file) }
                            .buttonStyle(ShellButtonStyle(primary: true)).disabled(model.modelBusy != nil)
                    } else {
                        Button(RuntimeGate.releasePage) { showWhy = false; NSWorkspace.shared.open(LlamaRuntime.releasesPage) }
                            .buttonStyle(ShellButtonStyle())
                    }
                }
                Button("Open Models") { showWhy = false; model.pane = .models }.buttonStyle(ShellButtonStyle(primary: model.modelFailure?.tooOld == nil))
                Button("Dismiss") { showWhy = false; model.dismissModelFailure() }.buttonStyle(ShellButtonStyle())
            }
        }
        .padding(14)
        .frame(width: 340, alignment: .leading)
    }

    /// The 6 point dot: an accent ring while loading, amber while warming up, green when ready, red when it failed.
    @ViewBuilder
    func dot(_ dot: ModelChipState.Dot) -> some View {
        switch dot {
        case .none: Circle().fill(Brand.muted.opacity(0.5)).frame(width: 6, height: 6)
        case .accentRing: Circle().stroke(Brand.accent, lineWidth: 1.5).frame(width: 6, height: 6)
        case .amber: Circle().fill(Brand.caution).frame(width: 6, height: 6)
        case .green: Circle().fill(Brand.success).frame(width: 6, height: 6)
        case .red: Circle().fill(Brand.critical).frame(width: 6, height: 6)
        }
    }
}

/// The picker behind the model chip (updates-models.md, C): the models here that write code. The loaded one is marked;
/// one this llama.cpp can't run is not selectable: its name is muted, the second line says why, and `Update and load`
/// (or the release page, for your own llama-server) is the way forward.
struct ModelPicker: View {
    @EnvironmentObject var model: AppModel
    /// Only the files that fit this Mac, for the Models page's Change.
    var fitting = false
    let done: () -> Void

    var rows: [LocalModel] {
        model.libraryRows.filter { $0.job.writesCode && $0.model.startable && (!fitting || model.libraryFit($0.model) != .tooLarge) }.map(\.model)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            if rows.isEmpty {
                Text("No model that writes code is on this Mac yet.")
                    .font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                    .padding(.horizontal, 10).frame(height: 34, alignment: .leading)
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 2) {
                    ForEach(rows, id: \.path) { item in row(item) }
                }
            }
            .frame(maxHeight: 360)
            Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1).padding(.vertical, 4)
            Button("Open Models") { done(); model.pane = .models }
                .buttonStyle(LinkButtonStyle(size: Size.ui))
                .padding(.horizontal, 10).frame(height: 28)
        }
        .padding(6)
        .frame(width: 420)
    }

    @ViewBuilder
    func row(_ item: LocalModel) -> some View {
        let pick = model.pickState(item)
        let loaded = model.server?.model.path == item.path
        let loading = model.startingPath == item.path
        if let text = pick.text {
            HStack(spacing: 10) {
                Circle().fill(Brand.caution).frame(width: 6, height: 6)
                VStack(alignment: .leading, spacing: 2) {
                    Text(item.name).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1)
                    Text(text).font(.system(size: 12)).foregroundStyle(Brand.caution).lineLimit(2)
                }
                Spacer(minLength: 6)
                if case .needsRuntime = pick {
                    Button(RuntimeGate.updateAndLoad) { done(); model.updateRuntimeAndLoad(item) }
                        .buttonStyle(ShellButtonStyle()).disabled(model.modelBusy != nil)
                } else {
                    Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(LinkButtonStyle())
                }
            }
            .padding(.horizontal, 10).padding(.vertical, 8)
            .background(Brand.caution.opacity(0.06), in: RoundedRectangle(cornerRadius: Size.radius))
            .overlay(RoundedRectangle(cornerRadius: Size.radius).stroke(Brand.caution.opacity(0.25), lineWidth: 1))
            .accessibilityElement(children: .contain)
            .accessibilityLabel(item.name + ", " + text)
        } else {
            Button { done(); if !loaded { model.start(item) } } label: {
                HStack(spacing: 10) {
                    Circle().fill(loaded ? Brand.success : Brand.muted.opacity(0.45)).frame(width: 6, height: 6)
                    Text(item.name).font(.system(size: Size.ui, weight: loaded ? .medium : .regular)).foregroundStyle(Brand.ink).lineLimit(1)
                    Spacer(minLength: 6)
                    Text(loaded ? "loaded" : loading ? "loading" : "ready to load").font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
                .padding(.horizontal, 10)
                .frame(height: 34)
                .background(loaded ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(model.modelBusy != nil && !loaded)
            .accessibilityAddTraits(loaded ? .isSelected : [])
        }
    }
}

/// The app icon (20 points) and "Mason Agent" at the leading end of the title bar, with the sidebar fold.
struct TitleBrand: View {
    @EnvironmentObject var model: AppModel
    var body: some View {
        HStack(spacing: 8) {
            Button { model.railFolded.toggle() } label: { Image(systemName: "sidebar.left") }
                .buttonStyle(.borderless)
                .help(model.railFolded ? "Show the sidebar (⌃⌘S)" : "Fold the sidebar to a rail (⌃⌘S)")
                .accessibilityLabel(model.railFolded ? "Show the sidebar" : "Fold the sidebar")
            AppIconMark(size: 20)
            Text("Mason Agent").font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
        }
    }
}

// MARK: sidebar

/// One 30 point row of the sidebar: an icon, a title, and what sits at its right.
struct SidebarRow<Trailing: View>: View {
    let title: String
    var icon: String?
    var selected = false
    var muted = false
    let action: () -> Void
    @ViewBuilder var trailing: () -> Trailing

    var body: some View {
        Button(action: action) {
            HStack(spacing: 8) {
                if let icon { Image(systemName: icon).font(.system(size: 13)).frame(width: 16) }
                Text(title).lineLimit(1).truncationMode(.tail)
                Spacer(minLength: 4)
                trailing()
            }
            .font(.system(size: Size.ui, weight: selected ? .medium : .regular))
            .foregroundStyle(selected ? Brand.ink : muted ? Brand.muted : Brand.ink.opacity(0.85))
            .padding(.horizontal, 10)
            .frame(height: Size.row)
            .background(selected ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
            .contentShape(RoundedRectangle(cornerRadius: Size.radius))
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

extension SidebarRow where Trailing == EmptyView {
    init(title: String, icon: String? = nil, selected: Bool = false, muted: Bool = false, action: @escaping () -> Void) {
        self.init(title: title, icon: icon, selected: selected, muted: muted, action: action, trailing: { EmptyView() })
    }
}

/// An 11 point caps label over a group of rows, with an optional + at its right.
struct SidebarGroupLabel: View {
    let title: String
    var help: String?
    var add: (() -> Void)?

    var body: some View {
        HStack(spacing: 4) {
            Text(title.uppercased())
                .font(.system(size: 11, weight: .semibold))
                .tracking(0.4)
                .foregroundStyle(Brand.muted)
                .lineLimit(1)
                .help(help ?? title)
            Spacer(minLength: 0)
            if let add {
                Button(action: add) { Image(systemName: "plus").font(.system(size: 10, weight: .semibold)) }
                    .buttonStyle(.plain).foregroundStyle(Brand.muted)
                    .help("New in " + title)
                    .accessibilityLabel("New in " + title)
            }
        }
        .padding(.horizontal, 10).padding(.top, 14).padding(.bottom, 4)
    }
}

/// The sidebar: New session, Search, Models; a group per project with its sessions, newest first; Chats; then the
/// update card, Add project and Settings. Folded, it is a 52 point rail of icons.
struct ShellSidebar: View {
    @EnvironmentObject var model: AppModel
    @Environment(\.openSettings) private var openSettings
    let rail: Bool
    /// 252 points, or 200–400 as its edge was dragged (RootView).
    var width: CGFloat = Size.sidebar

    var body: some View {
        Group {
            if rail { railBody } else { fullBody }
        }
        .frame(width: rail ? Size.rail : width)
        .frame(maxHeight: .infinity, alignment: .top)
        .background(Brand.sidebar)
    }

    var fullBody: some View {
        VStack(alignment: .leading, spacing: 2) {
            Button { model.newSession() } label: {
                HStack(spacing: 8) {
                    Image(systemName: "plus").font(.system(size: 13))
                    Text("New session").fontWeight(.medium)
                    Spacer(minLength: 4)
                    Text("⌘N").font(.system(size: 11)).foregroundStyle(Brand.muted)
                }
                .font(.system(size: Size.ui))
                .foregroundStyle(Brand.ink)
                .padding(.horizontal, 10)
                .frame(height: 32)
                .background(Brand.surface, in: RoundedRectangle(cornerRadius: 8))
                .overlay(RoundedRectangle(cornerRadius: 8).stroke(Brand.seam, lineWidth: 1))
                .contentShape(RoundedRectangle(cornerRadius: 8))
            }
            .buttonStyle(.plain)
            .help("New session (⌘N)")
            .padding(.bottom, 4)
            SidebarRow(title: "Search", icon: "magnifyingglass") { model.showPalette() }
                .help("Search sessions, projects, files, commands and chats (⌘K)")
            SidebarRow(title: "Models", icon: "rectangle.stack", selected: model.pane == .models, action: { model.pane = .models }) {
                // A newer llama.cpp for the one Mason manages.
                if model.runtimeUpdate != nil { Circle().fill(Brand.accent).frame(width: 6, height: 6).accessibilityLabel("Update available") }
            }
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 2) {
                    ForEach(model.projects, id: \.self) { project in
                        let name = URL(fileURLWithPath: project).lastPathComponent
                        SidebarGroupLabel(title: name, help: project) { model.newSession(in: project) }
                        ForEach(model.sessions(in: project)) { session in SessionRow(session: session, project: project) }
                    }
                    if !model.chats.isEmpty {
                        SidebarGroupLabel(title: "Chats", help: "Ask sessions with no project") { model.newChat() }
                        ForEach(model.chats) { chat in
                            SidebarRow(title: chat.title, selected: model.pane == .chat && model.chatSelection == chat.id) {
                                model.chatSelection = chat.id
                                model.pane = .chat
                            }
                            .contextMenu { Button("Delete Chat", role: .destructive) { model.deleteChat(chat) } }
                        }
                    }
                    if model.sessions.isEmpty {
                        Text("Add a project folder to start a session.")
                            .font(.system(size: 12)).foregroundStyle(Brand.muted)
                            .padding(.horizontal, 10).padding(.top, 14)
                    }
                }
            }
            .scrollIndicators(.never)
            UpdateCard()
            SidebarRow(title: "Add project", icon: "folder.badge.plus") { model.openFolder() }
            SidebarRow(title: "Settings", icon: "gearshape") { openSettings() }
        }
        .padding(.horizontal, 8).padding(.vertical, 10)
    }

    var railBody: some View {
        VStack(spacing: 4) {
            railButton("plus", "New session (⌘N)") { model.newSession() }
            railButton("magnifyingglass", "Search (⌘K)") { model.showPalette() }
            railButton("rectangle.stack", "Models", selected: model.pane == .models) { model.pane = .models }
                .overlay(alignment: .topTrailing) { if model.runtimeUpdate != nil { Circle().fill(Brand.accent).frame(width: 6, height: 6).offset(x: -6, y: 6) } }
            Spacer()
            railButton("folder.badge.plus", "Add project") { model.openFolder() }
            railButton("gearshape", "Settings") { openSettings() }
        }
        .padding(.vertical, 10)
    }

    func railButton(_ icon: String, _ help: String, selected: Bool = false, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: icon).font(.system(size: 14))
                .foregroundStyle(selected ? Brand.ink : Brand.ink.opacity(0.8))
                .frame(width: 36, height: 32)
                .background(selected ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                .contentShape(RoundedRectangle(cornerRadius: Size.radius))
        }
        .buttonStyle(.plain)
        .help(help)
        .accessibilityLabel(help)
    }
}

/// A session in the sidebar: its title, a spinner while it runs, a `Needs you` pill while it waits on an ask, and a dot
/// when it has something to review.
struct SessionRow: View {
    @EnvironmentObject var model: AppModel
    let session: Session
    let project: String

    var body: some View {
        let selected = model.pane == .code && model.selection == session.id
        SidebarRow(title: session.title, selected: selected, muted: !selected, action: {
            model.selection = session.id
            model.pane = .code
        }) {
            if model.running && model.runningSession == session.id || session.state == "Running" && model.backgroundRun(of: session)?.status.active == true {
                // One dot for a running session; the run's one spinner is under its live turn (docs/design/live-runs.md).
                Circle().fill(Brand.success).frame(width: 6, height: 6).accessibilityLabel("Running")
            } else if session.ask != nil {
                // Waiting on a question or an access ask: a `Needs you` pill instead of the review dot (docs/design/asks.md §4).
                AsksPill()
            } else if Keeping.needsReview(session) {
                Circle().fill(Brand.accent).frame(width: 6, height: 6).accessibilityLabel("Something to review")
            } else if let style = session.ending?.style, style.tone == .danger {
                Circle().fill(Brand.critical).frame(width: 6, height: 6).accessibilityLabel(style.headline)
            }
        }
        .help(session.title + (session.background != nil ? " · background run" : ""))
        .contextMenu {
            Button("New Session in \(URL(fileURLWithPath: project).lastPathComponent)") { model.newSession(in: project) }
            Divider()
            Button("Export Session…") { model.exportSession(session, sanitize: false) }
            Button("Export a Sanitized Copy…") { model.exportSession(session, sanitize: true) }
            Button("Import a Session Into This Project…") { model.importSession(into: project) }
            Divider()
            Button("Delete Session", role: .destructive) { model.delete(session) }
        }
    }
}

// MARK: session header

/// The 48 point bar over a session: its title, `<project> · <branch>`, then Changes +N, Files, Preview and ⋯.
struct SessionHeader: View {
    @EnvironmentObject var model: AppModel
    @Environment(\.openSettings) private var openSettings
    let session: Session
    /// Beside the side panel the bar shows only the title and the project.
    var compact = false
    @State private var renaming = false
    @State private var newTitle = ""
    @State private var confirmDelete = false
    @State private var forking = false
    @State private var worktreeName = ""

    var place: String {
        let project = URL(fileURLWithPath: session.listedProject).lastPathComponent
        if compact { return project }
        return [project, AppModel.branch(of: session.workspace)].compactMap { $0 }.joined(separator: " · ")
    }

    var added: Int {
        ActivityScenes.sessionChanges(session).reduce(0) { $0 + ActivityScenes.lineCounts($1).added }
    }

    var body: some View {
        HStack(spacing: 10) {
            Text(session.title).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.tail)
            Text(place).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
            Spacer(minLength: 8)
            if !compact {
                if !ActivityScenes.sessionChanges(session).isEmpty {
                    Button { model.openChanges() } label: {
                        HStack(spacing: 6) {
                            Text("Changes")
                            Text("+\(added)").font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.success)
                        }
                    }
                    .buttonStyle(ShellButtonStyle(size: 13))
                    .help("Keep or undo each changed file")
                }
                Button { model.toggleFiles() } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "folder").font(.system(size: 12))
                        Text("Files")
                    }
                }
                .buttonStyle(ShellButtonStyle(size: 13))
                .help(FileMentions.buttonTip)
                .accessibilityLabel("Files")
                Button("Preview") { model.openPreview() }
                    .buttonStyle(ShellButtonStyle(size: 13))
                    .help("Open the project's pages beside the thread")
                more
            }
        }
        .padding(.horizontal, 20)
        .frame(height: Size.header)
        .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam).frame(height: 1) }
        .alert("Rename session", isPresented: $renaming) {
            TextField("Title", text: $newTitle)
            Button("Rename") { model.rename(session, to: newTitle) }
            Button("Cancel", role: .cancel) {}
        }
        .alert("Create a Git worktree", isPresented: $forking) {
            TextField("Task name", text: $worktreeName)
            Button("Create") { model.forkIntoWorktree(worktreeName) }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Fork the current checkout, including pending file edits, and continue in a sibling worktree.")
        }
        .confirmationDialog("Delete \(session.title)?", isPresented: $confirmDelete) {
            Button("Delete Session", role: .destructive) { model.delete(session) }
        } message: { Text("The session's conversation is removed. Files in the project stay as they are.") }
    }

    /// Everything else a session can do, so nothing from the earlier window is out of reach.
    var more: some View {
        Menu {
            // Rename · Notes · — · Show full step details · — · Session settings · Delete session
            // (docs/design/steps-and-rewind.md §2), then a folded More, as on Windows and Linux.
            Button("Rename…") { newTitle = session.title; renaming = true }
            Button(model.notesOpen ? "Hide Notes" : "Notes") { model.toggleNotes() }
            Divider()
            Toggle("Show Full Step Details", isOn: $model.fullStepDetails)
                .help("Opens every step with its full output, as it happens. Off: one line each.")
            Divider()
            Button("Session Settings…") { openSettings() }
            Button("Delete Session…", role: .destructive) { confirmDelete = true }
            // Under More, only what Codex and Claude Code also offer for a session (follow-codex-claude): background
            // tasks, commit and pull request, the model and its reasoning, undo, fork and export. Mason's other tools
            // stay reachable from their panels and slash commands.
            Menu("More") {
                Button("Background Tasks…") { model.settingsTab = "project"; openSettings() }
                Button("Commit & Pull Request…") { model.openCommit() }
                Divider()
                Button("Model…") { model.pane = .models }
                Picker("Reasoning", selection: Binding(get: { session.reasoning ?? "default" }, set: { model.setSessionReasoning($0) })) {
                    Text("Server's Default").tag("default")
                    ForEach(Chat.reasoningLevels, id: \.self) { level in
                        Text(level.capitalized).tag(level)
                    }
                }
                Divider()
                Button("Undo Last Request") { model.undo() }.disabled(model.running)
                Menu("Fork from a Request…") {
                    ForEach(session.turns) { turn in
                        Button(String(turn.request.prefix(60))) { model.forkSession(before: turn, restoreFiles: false) }
                    }
                }
                .disabled(model.running || session.turns.isEmpty)
                Button("Fork into a Worktree…") { worktreeName = ""; forking = true }.disabled(model.running)
                Button("Export Session…") { model.exportSession(session, sanitize: false) }
            }
        } label: {
            Image(systemName: "ellipsis").font(.system(size: 13))
        }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .frame(width: Size.control, height: Size.control)
        .help("More")
        .accessibilityLabel("More")
    }
}

extension AppModel {
    /// Renames a session; an empty title is ignored.
    func rename(_ session: Session, to title: String) {
        let trimmed = title.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, var current = sessions.first(where: { $0.id == session.id }) else { return }
        current.title = String(trimmed.prefix(120))
        save(current)
    }

    /// ⋯ › More › Reasoning: the level sent with this session's requests ("default" leaves it to the server).
    func setSessionReasoning(_ level: String) {
        guard var current = session, level == "default" || Chat.reasoningLevels.contains(level) else { return }
        current.reasoning = level == "default" ? nil : level
        save(current)
    }

    /// ⋯ › More › Fork into a worktree: the project as it stands, pending edits included, in a sibling Git worktree
    /// (an experiment), with a new session there.
    func forkIntoWorktree(_ name: String) {
        guard let current = session, let workspace = try? Workspace(path: current.listedProject) else { return }
        let home = dataHome
        Task {
            do {
                let experiment = try await Experiments.fork(workspace, name: name.trimmingCharacters(in: .whitespacesAndNewlines), home: home)
                newSession(in: experiment.path)
                notice = "Forked into \(experiment.path) on the branch \(experiment.branch)."
            } catch {
                notice = describe(error)
            }
        }
    }
}
