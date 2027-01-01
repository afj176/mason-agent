import SwiftUI
import MasonCore

@main
struct MasonAgentApp: App {
    @StateObject private var model = AppModel()
    @StateObject private var theme = ThemeStore.shared
    @AppStorage("appearance") private var appearance = AppearanceChoice.system.rawValue

    init() {
        BrokenPipe.handle()
        LoginPath.shared.read(anyway: true)
    }

    var body: some Scene {
        WindowGroup("Mason Agent") {
            RootView()
                .environmentObject(model)
                // A new theme family rebuilds the views so every Brand colour is drawn again from it.
                .id(theme.family)
                .frame(minWidth: 860, minHeight: 540)
                .tint(Brand.accent)
                .onAppear { NSApp.appearance = (AppearanceChoice(rawValue: appearance) ?? .system).appearance }
                .onChange(of: appearance) { _, choice in NSApp.appearance = (AppearanceChoice(rawValue: choice) ?? .system).appearance }
        }
        .defaultSize(width: 1180, height: 760)
        .windowToolbarStyle(.unifiedCompact(showsTitle: false))
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("New Session") { model.newSession() }.keyboardShortcut("n")
                Button("New Chat") { model.newChat() }.keyboardShortcut("n", modifiers: [.command, .shift])
                Button("Open Project…") { model.openFolder() }.keyboardShortcut("o")
            }
            // ⌘P finds a file in the Files panel (FilesShortcuts), so the File menu has no Print.
            CommandGroup(replacing: .printItem) {}
            CommandGroup(after: .undoRedo) {
                Divider()
                Button("Undo Last Request's Edits") { model.undo() }.keyboardShortcut("z", modifiers: [.command, .option]).disabled(model.running)
                Button("Redo Last Request's Edits") { model.undo(redo: true) }.keyboardShortcut("z", modifiers: [.command, .option, .shift]).disabled(model.running)
                Button("Compact Conversation") { model.compact() }.disabled(model.running)
                Toggle("Compact Automatically", isOn: Binding(get: { model.session?.compactsAutomatically ?? true }, set: { model.setAutomaticCompaction($0) }))
                    .disabled(model.session == nil || model.running)
            }
            CommandGroup(after: .sidebar) {
                Button("Code") { model.pane = .code }.keyboardShortcut("1")
                Button("Chat") { model.pane = .chat }.keyboardShortcut("2")
                Button("Models") { model.pane = .models }.keyboardShortcut("3")
                Button(model.railFolded ? "Show Sidebar" : "Fold Sidebar") { model.railFolded.toggle() }
                    .keyboardShortcut("s", modifiers: [.command, .control])
                Divider()
                // The side panel: Changes, Preview and Files (there is no Moments panel any more).
                Button(model.showChanges && model.pane == .code && model.panel == "changes" ? "Hide Changes" : "Show Changes") {
                    model.pane = .code
                    if model.showChanges && model.panel == "changes" { model.showChanges = false } else { model.openChanges() }
                }
                .keyboardShortcut("d", modifiers: [.command, .option])
                .disabled(model.session == nil)
                Button("Show Preview") { model.pane = .code; model.openPreview() }.disabled(model.session == nil)
                Button("Show Design") { model.pane = .code; model.openDesign() }.disabled(model.session == nil)
                Divider()
                // New Chat keeps ⌘⇧N, so Notes is ⌥⌘N.
                Button(model.notesOpen ? "Hide Notes" : "Notes") { model.toggleNotes() }
                    .keyboardShortcut("n", modifiers: [.command, .option])
                    .disabled(model.pane != .code || model.session == nil)
                // On the Models page ⌘F looks for a model on Discover.
                Button("Find a Model") { model.findModel() }.keyboardShortcut("f").disabled(model.pane != .models)
                Button("Search Mason…") { model.showPalette() }.keyboardShortcut("k")
            }
            CommandMenu("Agent") {
                Button("Send") { model.sendCurrent() }.keyboardShortcut(.return, modifiers: .command).disabled(model.pane == .chat && model.chatRunningHere)
                // ⇧⌘Return steers a running request, and otherwise runs the request in the background.
                Button(model.runningHere ? "Steer" : "Run in the Background") { if model.runningHere { model.followUp(steer: true) } else { model.sendBackground() } }
                    .keyboardShortcut(.return, modifiers: [.command, .shift]).disabled(model.pane != .code)
                // Stopping a request in another session or chat names it, so nobody stops what they cannot see.
                Button(model.stopTitle) { model.stopCurrent() }.keyboardShortcut(".", modifiers: .command).disabled(model.pane == .chat ? !model.chatRunning : !model.running)
                Divider()
                Picker("Access", selection: Binding(get: { model.session.map(AccessLevel.of) ?? .ask }, set: { model.setLevel($0) })) {
                    ForEach(AccessLevel.allCases, id: \.self) { Text($0.name).tag($0) }
                }
                Divider()
                Button("Install Command Line Tool…") { model.installCommandLineTool() }
            }
        }

        Settings {
            SettingsView().environmentObject(model).id(theme.family).tint(Brand.accent)
        }
    }
}

enum Pane: String, CaseIterable, Identifiable {
    case code = "Code", chat = "Chat", models = "Models"
    var id: String { rawValue }
}

/// The window (docs/design/thread-first.md §1): the sidebar (or its 52 point rail), a seam, and the centre. The title
/// bar carries the brand and the model chip; there is no view switcher, ⌘1/2/3 and the sidebar move between panes.
struct RootView: View {
    @EnvironmentObject var model: AppModel

    /// The sidebar folds to a rail by hand, and on its own while the side panel is open beside a session.
    var rail: Bool { model.railFolded || (model.showChanges && model.pane == .code && model.session != nil) }
    /// The open sidebar's width, saved; 0 is 252 points. Its edge drags from 200 to 400; the rail does not.
    @AppStorage("sidebarWidth") private var savedSidebar: Double = 0
    /// The width while its edge is being moved; nil follows the saved one.
    @State private var sidebarDrag: CGFloat?

    var sidebarWidth: CGFloat {
        let width = sidebarDrag ?? CGFloat(savedSidebar)
        return width > 0 ? min(max(width, 200), 400) : Size.sidebar
    }

    var body: some View {
        HStack(spacing: 0) {
            ShellSidebar(rail: rail, width: sidebarWidth)
            if rail {
                Rectangle().fill(Brand.seam).frame(width: 1)
            } else {
                PanelSeam(label: "Resize sidebar",
                          moved: { change in sidebarDrag = min(max(sidebarWidth + change, 200), 400) },
                          finished: { if let width = sidebarDrag { savedSidebar = Double(width) }; sidebarDrag = nil },
                          reset: { sidebarDrag = nil; savedSidebar = 0 })
            }
            Group {
                switch model.pane {
                case .code: SessionView(showChanges: $model.showChanges)
                case .chat: ChatView()
                case .models: ModelsView()
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(Brand.background)
        }
        // ⌘⇧E toggles Files and ⌘P finds a file while a session is open.
        .background { if model.session != nil { FilesShortcuts() } }
        .toolbar {
            ToolbarItem(placement: .navigation) { TitleBrand() }
            ToolbarItem(placement: .primaryAction) { TitleModelChip() }
        }
        .navigationTitle("")
        .sheet(isPresented: Binding(get: { model.notice != nil }, set: { if !$0 { model.notice = nil } })) {
            NoticeSheet(text: model.notice ?? "").environmentObject(model)
        }
        .sheet(isPresented: $model.paletteShown) { PaletteView().environmentObject(model) }
        // A background run's Done card, opened from its notification.
        .sheet(isPresented: Binding(get: { model.backgroundCard != nil }, set: { if !$0 { model.backgroundCard = nil } })) {
            if let id = model.backgroundCard { BackgroundDoneCard(id: id).environmentObject(model) }
        }
        // A background run in a folder that is not a Git repository: asked once.
        .confirmationDialog(BackgroundTasks.notGitQuestion, isPresented: $model.backgroundAsking) {
            Button("Make it a Git repository and run") { model.sendBackground(initialise: true) }
            Button("Run in this folder") { model.sendBackground(isolation: .sameFolder) }
            Button("Cancel", role: .cancel) { model.backgroundAsk = nil }
        } message: {
            Text("Making it one runs git init and commits everything in it once, so the run can work in its own copy. Run in this folder: " + BackgroundTasks.noRepository)
        }
        .modifier(DeleteDialog())
        .modifier(TrustDialog())
        // Closing Add tools refreshes the Tools popovers and chips.
        .sheet(isPresented: $model.addToolsShown, onDismiss: { model.toolsRevision += 1 }) { AddToolsSheet().environmentObject(model) }
        // With no model to run, say so in a dialog that leads to Models, not in a line that is easy to miss.
        .alert(ModelWords.noModelTitle, isPresented: $model.noModelShown) {
            Button("Open Models") { model.pane = .models }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text(ModelWords.noModel)
        }
    }
}

/// Settings: how Mason looks and where it keeps things, then what it may do and use.
struct SettingsView: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        // The tab is the model's, so "Project settings" in the Access and Tools popovers opens Settings on Project.
        TabView(selection: $model.settingsTab) {
            GeneralPane().tabItem { Label("General", systemImage: "gearshape") }.tag("general")
            ApprovalsPane().tabItem { Label("Approvals", systemImage: "hand.raised") }.tag("approvals")
            AgentsPane().tabItem { Label("Agents", systemImage: "person.crop.rectangle") }.tag("agents")
            ToolsPane().tabItem { Label("Tools", systemImage: "wrench.and.screwdriver") }.tag("tools")
            ComputerUsePane().tabItem { Label(ComputerWords.page, systemImage: "cursorarrow.rays") }.tag("computer")
            SchedulesPane().tabItem { Label("Schedules", systemImage: "clock") }.tag("schedules")
            ProjectPane().tabItem { Label("Project", systemImage: "folder.badge.gearshape") }.tag("project")
            BundlesPane().tabItem { Label("Bundles", systemImage: "shippingbox") }.tag("bundles")
            LanguagesPane().tabItem { Label("Languages", systemImage: "chevron.left.forwardslash.chevron.right") }.tag("languages")
        }
        .frame(width: 760, height: 520)
    }
}

struct GeneralPane: View {
    @EnvironmentObject var model: AppModel
    @AppStorage("appearance") private var appearance = AppearanceChoice.system.rawValue
    @ObservedObject private var theme = ThemeStore.shared

    var body: some View {
        Form {
            Section("Appearance") {
                Picker("Mode", selection: $appearance) {
                    ForEach(AppearanceChoice.allCases) { Text($0.rawValue).tag($0.rawValue) }
                }
                .pickerStyle(.segmented)
                VStack(alignment: .leading, spacing: 8) {
                    Text("Theme")
                    ThemeFamilyPicker()
                    Text(theme.problem.map { "The theme applies now but could not be saved: " + $0 } ?? "Each theme has a light and a dark side; Mode chooses which one shows. The mason command uses the same theme.")
                        .font(.callout).foregroundStyle(theme.problem == nil ? Brand.muted : Brand.critical)
                }
            }
            Section("New sessions") {
                if let unread = ChangesDefaults.problem(home: model.dataHome) ?? Preferences.problem { UnreadFile(unread) }
                Toggle(ChangesMode.switchTitle, isOn: Binding(get: { model.changesDefaults.reviewsWhenDone }, set: { on in
                    var defaults = model.changesDefaults; defaults.reviewsWhenDone = on; model.setChangesDefaults(defaults)
                }))
                Toggle(ChangesMode.commitTitle, isOn: Binding(get: { model.changesDefaults.commit }, set: { on in
                    var defaults = model.changesDefaults; defaults.commit = on; model.setChangesDefaults(defaults)
                }))
                // No step limit by default (harness-like-codex-claude.md §1): No limit, or a number from 1 to 500.
                Picker("Step limit", selection: Binding(get: { Agent.savedStepLimit() == nil ? 0 : 1 }, set: { choice in
                    keep { try Agent.saveStepLimit(choice == 0 ? nil : 100) }
                })) {
                    Text("No limit").tag(0)
                    Text("A number of steps").tag(1)
                }
                if let steps = Agent.savedStepLimit() {
                    Stepper(value: Binding(get: { steps }, set: { steps in keep { try Agent.saveStepLimit(steps) } }),
                            in: Agent.stepRange, step: 10) {
                        Text("A request pauses after \(steps) steps")
                    }
                }
                Text(Agent.stepLimitNote)
                    .font(.callout).foregroundStyle(.secondary)
                // No time limit by default; time waiting for you never counts (agent-loop.md §8).
                Toggle("Time limit", isOn: Binding(get: { Agent.savedTimeLimit() != nil }, set: { on in
                    keep { try Agent.saveTimeLimit(minutes: on ? 30 : nil) }
                }))
                if let limit = Agent.savedTimeLimit() {
                    Stepper(value: Binding(get: { Int(limit / 60) }, set: { minutes in keep { try Agent.saveTimeLimit(minutes: minutes) } }),
                            in: Agent.timeRange, step: 5) {
                        Text(Agent.timeLimitWords(limit))
                    }
                }
                Text("Time spent waiting for your answer never counts.")
                    .font(.callout).foregroundStyle(.secondary)
                Text("New sessions start at " + AccessLevel.ask.name + ". "
                     + (model.changesDefaults.reviewsWhenDone ? ChangesMode.switchOnDetail : ChangesMode.switchOffDetail)
                     + " Each session can change these from the access chip in the request box.")
                    .font(.callout).foregroundStyle(.secondary)
            }
            WebSearchSection()
            GenerationSection()
            Section("Command line") {
                LabeledContent("mason") {
                    Button("Install Command Line Tool…") { model.installCommandLineTool() }
                }
                Text("Adds the mason command to /usr/local/bin so it works in any Terminal window. macOS asks for an administrator password.")
                    .font(.callout).foregroundStyle(.secondary)
            }
            Section("Updates") {
                if let unread = UpdateCheck.problem(home: model.dataHome) { UnreadFile(unread) }
                Toggle(UpdateCheck.settingTitle, isOn: Binding(get: { model.updateChecks }, set: { model.setUpdateChecks($0) }))
                Text(UpdateCheck.settingNote).font(.callout).foregroundStyle(.secondary)
                Toggle(UpdateCheck.autoInstallTitle, isOn: Binding(get: { model.autoInstallUpdates }, set: { model.setAutoInstallUpdates($0) }))
                    .disabled(!model.updateChecks)
                Text(UpdateCheck.autoInstallNote).font(.callout).foregroundStyle(.secondary)
            }
            Section("Storage") {
                LabeledContent("Sessions and settings", value: DataHome.url.path)
                LabeledContent("Downloaded models", value: ModelLibrary.downloadFolder.path)
                Button("Show in Finder") { NSWorkspace.shared.open(DataHome.url) }
            }
            Section("Privacy") {
                Text("Everything stays on this Mac. Mason talks to models on localhost only, and reaches the internet only when you open Discover, search for or download a model, or install llama.cpp; once a day, while Check for updates is on, for the latest Mason and llama.cpp releases and, while Models is open, for newer versions of your downloaded models; and to download an update when you choose Update or turn on Install updates automatically. Web search sends your search words to the provider you choose in Settings (DuckDuckGo unless you change it).")
                    .font(.callout).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .onComingBack { model.objectWillChange.send() }
    }

    /// Saves a limit, or says why it can't be saved, and shows what is saved now.
    func keep(_ change: () throws -> Void) {
        do { try change() } catch { model.notice = model.describe(error) }
        model.objectWillChange.send()
    }
}
