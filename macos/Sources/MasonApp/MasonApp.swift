import SwiftUI
import MasonCore

@main
struct MasonAgentApp: App {
    @StateObject private var model = AppModel()
    @StateObject private var theme = ThemeStore.shared
    @AppStorage("appearance") private var appearance = AppearanceChoice.system.rawValue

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
        .commands {
            CommandGroup(replacing: .newItem) {
                Button("New Session") { model.pane = .code; model.newSession() }.keyboardShortcut("n")
                Button("New Chat") { model.newChat() }.keyboardShortcut("n", modifiers: [.command, .shift])
                Button("Open Project…") { model.openFolder() }.keyboardShortcut("o")
            }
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
                // The side panel opens on Moments; ⌥⌘V matches the viewer's Ctrl+Alt+V on Windows.
                Button(model.showChanges && model.pane == .code ? "Hide Moments" : "Show Moments") { model.pane = .code; model.showChanges.toggle() }
                    .keyboardShortcut("v", modifiers: [.command, .option])
                Divider()
                // New Chat keeps ⌘⇧N, so Notes is ⌥⌘N.
                Button(model.notesOpen ? "Hide Notes" : "Notes") { model.toggleNotes() }
                    .keyboardShortcut("n", modifiers: [.command, .option])
                    .disabled(model.pane != .code || model.session == nil)
                Button("Search Mason…") { model.showPalette() }.keyboardShortcut("k")
            }
            CommandMenu("Agent") {
                Button("Send") { model.sendCurrent() }.keyboardShortcut(.return, modifiers: .command).disabled(model.pane == .chat && model.chatRunning)
                // ⇧⌘Return steers a running request, and otherwise runs the request in the background.
                Button(model.runningHere ? "Steer" : "Run in the Background") { if model.runningHere { model.followUp(steer: true) } else { model.sendBackground() } }
                    .keyboardShortcut(.return, modifiers: [.command, .shift]).disabled(model.pane != .code)
                // Stopping a request in another session names it, so nobody stops a run they cannot see.
                Button(model.pane != .chat && model.running && !model.runningHere ? "Stop " + (model.runningTitle ?? "the running request") : "Stop") { model.stopCurrent() }.keyboardShortcut(".", modifiers: .command).disabled(model.pane == .chat ? !model.chatRunning : !model.running)
                Divider()
                Picker("Permission", selection: Binding(get: { model.session?.permission ?? .reviewEdits }, set: { model.setPermission($0) })) {
                    Text("Read-Only").tag(Permission.readOnly)
                    Text("Review Edits").tag(Permission.reviewEdits)
                    Text("Workspace Edits").tag(Permission.workspaceEdits)
                    Text("Auto (Sandboxed)").tag(Permission.auto)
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

struct RootView: View {
    @EnvironmentObject var model: AppModel
    var body: some View {
        NavigationSplitView {
            Group {
                if model.pane == .chat { ChatSidebar() } else { Sidebar() }
            }
            .navigationSplitViewColumnWidth(min: 200, ideal: 250, max: 340)
        } detail: {
            VStack(spacing: 0) {
                Group {
                    switch model.pane {
                    case .code: SessionView(showChanges: $model.showChanges)
                    case .chat: ChatView()
                    case .models: ModelsView()
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                StatusBar()
            }
            .background(Brand.background)
            .toolbar {
                ToolbarItem(placement: .principal) {
                    Picker("View", selection: $model.pane) {
                        ForEach(Pane.allCases) { Text($0.rawValue).tag($0) }
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                    .help("Switch between coding sessions, chat and the models on this Mac")
                }
                ToolbarItemGroup(placement: .primaryAction) {
                    if model.pane == .code {
                        Toggle(isOn: $model.showChanges) { Label("Moments", systemImage: "sidebar.right") }
                            .help("Show what Mason did, as moments you can open (⌥⌘V)")
                    }
                    Button { model.pane = .models } label: {
                        Label(model.modelChip.text, systemImage: model.modelChip.isLoading ? "hourglass" : model.modelReady ? "cpu" : "exclamationmark.triangle")
                            .labelStyle(.titleAndIcon)
                    }
                    .help(model.modelChip.reason ?? (model.modelReady ? "Running at \(model.endpoint?.url ?? "")" : "No model is running. Open Models to start one."))
                }
            }
        }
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
        // Closing Add tools refreshes the Tools popovers and chips.
        .sheet(isPresented: $model.addToolsShown, onDismiss: { model.toolsRevision += 1 }) { AddToolsSheet().environmentObject(model) }
    }
}

struct Sidebar: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        List(selection: $model.selection) {
            Section {
                BrandHeader(iconSize: 26, textSize: 15)
                .padding(.vertical, 4)
                .listRowSeparator(.hidden)
                .selectionDisabled()
            }
            ForEach(model.projects, id: \.self) { project in
                Section {
                    ForEach(model.sessions(in: project)) { session in
                        Label {
                            VStack(alignment: .leading, spacing: 2) {
                                Text(session.title).lineLimit(1)
                                // How the latest request ended: a danger ending in the failure colour, a warning one in the
                                // attention colour, the rest quiet. A session from before endings shows its state.
                                let style = session.state == "Running" ? nil : session.ending?.style
                                Text(style?.headline ?? session.state).font(.caption)
                                    .foregroundStyle(style?.tone == .danger ? Brand.critical : style?.tone == .warning ? Brand.caution : Color.secondary)
                            }
                        } icon: {
                            // A background run's session shows the fork of its worktree.
                            Image(systemName: session.background != nil ? "arrow.triangle.branch" : session.state == "Running" || session.state == "Awaiting review" ? "ellipsis.bubble" : "bubble.left")
                        }
                        .tag(session.id)
                        .contextMenu {
                            Button("Export Session…") { model.exportSession(session, sanitize: false) }
                            Button("Export a Sanitized Copy…") { model.exportSession(session, sanitize: true) }
                            Button("Import a Session Into This Project…") { model.importSession(into: project) }
                            Divider()
                            Button("Delete Session", role: .destructive) { model.delete(session) }
                        }
                    }
                } header: {
                    HStack {
                        Label(URL(fileURLWithPath: project).lastPathComponent, systemImage: "folder")
                            .help(project)
                        Spacer()
                        Button { model.newSession(in: project) } label: { Image(systemName: "plus") }
                            .buttonStyle(.borderless)
                            .help("New session in \(URL(fileURLWithPath: project).lastPathComponent)")
                            .accessibilityLabel("New session in \(URL(fileURLWithPath: project).lastPathComponent)")
                    }
                }
            }
        }
        .listStyle(.sidebar)
        .scrollContentBackground(.hidden)
        .background(Brand.sidebar)
        .overlay {
            if model.sessions.isEmpty {
                ContentUnavailableView {
                    Label("No projects yet", systemImage: "folder.badge.plus")
                } description: {
                    Text("Open a project folder to start a session.")
                } actions: {
                    Button("Open Project…") { model.openFolder() }
                }
            }
        }
        .safeAreaInset(edge: .bottom) {
            VStack(alignment: .leading, spacing: 0) {
                // A new Mason release: the card hides itself when there is nothing to say.
                UpdateCard().padding(.horizontal, 8).padding(.top, 8)
                Button { model.openFolder() } label: { Label("Open Project…", systemImage: "folder.badge.plus").frame(maxWidth: .infinity, alignment: .leading) }
                    .buttonStyle(.borderless)
                    .padding(10)
            }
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
            SchedulesPane().tabItem { Label("Schedules", systemImage: "clock") }.tag("schedules")
            ProjectPane().tabItem { Label("Project", systemImage: "folder.badge.gearshape") }.tag("project")
            RolesPane().tabItem { Label("Roles", systemImage: "person.2") }.tag("roles")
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
            CodeSearchSection()
            Section("Command line") {
                LabeledContent("mason") {
                    Button("Install Command Line Tool…") { model.installCommandLineTool() }
                }
                Text("Adds the mason command to /usr/local/bin so it works in any Terminal window. macOS asks for an administrator password.")
                    .font(.callout).foregroundStyle(.secondary)
            }
            Section("Updates") {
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
                Text("Everything stays on this Mac. Mason talks to models on localhost only, and reaches the internet only when you search or download a model or install llama.cpp, once a day for the latest Mason and llama.cpp releases while Check for updates is on, and to download an update when you choose Update or turn on Install updates automatically.")
                    .font(.callout).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
    }
}
