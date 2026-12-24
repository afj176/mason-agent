import SwiftUI
import AppKit
import MasonCore

/// The tab Engine: what runs the model files (llama.cpp, Transformers), the servers already running, and the log.
struct ModelsEngines: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var adding = false
    @State private var address = "http://127.0.0.1:"

    var body: some View {
        VStack(spacing: 0) {
            ModelsTabs(page: page, place: .engine).modelsHead()
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    ModelsNotices(shown: nil)
                    news
                    engines
                    connections
                    runtimeOutput
                }
                .frame(maxWidth: 880, alignment: .leading)
                .padding(.horizontal, 24).padding(.vertical, 18)
                .frame(maxWidth: .infinity)
            }
        }
        .backToInUse(page)
        .onAppear { if !page.connectionsAll { model.readConnections() } }
        .sheet(isPresented: $adding) { addSheet }
    }

    // MARK: the notice

    /// First on the page: the install under way, or the update there is.
    @ViewBuilder var news: some View {
        let engine = model.engineFacts
        if let work = engine.work {
            HStack(spacing: 16) {
                EngineProgress(work: work, installed: engine.installed)
                QuietButton(title: ModelsWords.cancel) { model.cancelModelWork() }
            }
            .padding(.horizontal, 24).padding(.vertical, 18)
            .modelsCard()
        } else if engine.update != nil, let release = model.runtimeUpdate {
            PanelNotice(title: RuntimeCheck.title(release), warn: false, large: true) {
                HStack(spacing: 12) {
                    Text((engine.build.map { "You have \($0). " } ?? "") + "A loaded model keeps using it until you reload.").fixedSize(horizontal: false, vertical: true)
                    Button(RuntimeCheck.releaseNotes) { NSWorkspace.shared.open(release.page) }.buttonStyle(LinkButtonStyle()).fixedSize()
                }
            } action: {
                Button(RuntimeCheck.updateButton) { model.installRuntime() }.buttonStyle(ShellButtonStyle(primary: true, height: 32, size: 13, padding: 14))
                    .disabled(model.modelBusy != nil)
            }
        }
    }

    // MARK: engines

    /// Models here that this llama.cpp can't load.
    var cannotLoad: [String] {
        model.localModels.filter { !(model.pickStates[$0.path] ?? .selectable).isSelectable }.map { $0.displayName }
    }

    var engines: some View {
        EngineCard(title: "Engines", note: "What runs the model files on this Mac") { EmptyView() } content: {
            VStack(alignment: .leading, spacing: 14) {
                llamaRow
                buildRow
                Rectangle().fill(Brand.seam).frame(height: 1)
                transformersRow
            }
        }
    }

    var llamaRow: some View {
        let engine = model.engineFacts, own = page.ownRuntime
        let where_: String = own ? "your own at \(URL(fileURLWithPath: model.runtimePath ?? "").deletingLastPathComponent().path)" : ModelsWords.managedByMason
        let loads = cannotLoad.isEmpty ? "" : " Cannot load \(cannotLoad.prefix(3).joined(separator: ", "))."
        return HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                Text("llama.cpp").font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink)
                if engine.installed {
                    Text([engine.version, where_, engine.current ? "up to date" : nil].compactMap { $0 }.joined(separator: " · "))
                        .font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
                }
                Text(EngineWords.runs + (engine.installed ? loads : " Install it to load your models."))
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if engine.installed { PanelState(text: "Working", color: Brand.success) } else { PanelState(text: "Not set up", color: Brand.muted) }
            VStack(alignment: .trailing, spacing: 6) {
                HStack(spacing: 8) {
                    QuietButton(title: ModelsWords.chooseMyOwn) { model.chooseOwnRuntime() }
                    // An update has its button in the notice above.
                    if !own, engine.update == nil {
                        if let path = model.runtimePath, LlamaRuntime.isManaged(path) {
                            QuietButton(title: "Check for updates") { model.checkRuntime() }
                        } else {
                            AccentButton(title: "Install llama.cpp") { model.installRuntime() }
                        }
                    }
                }
                if own { Button("Use Mason's llama.cpp") { model.useMasonRuntime() }.buttonStyle(LinkButtonStyle()) }
            }
            .disabled(model.modelBusy != nil)
        }
    }

    var buildRow: some View {
        HStack(spacing: 14) {
            Text("Build for this Mac: \(LlamaRuntime.backend)" + (page.graphics.isEmpty || LlamaRuntime.runsOnProcessor ? "" : " (\(page.graphics))")).font(.system(size: 12))
            Text("Other choices: none on a Mac").font(.system(size: 12)).foregroundStyle(Brand.muted)
            Spacer(minLength: 0)
        }
    }

    var transformersRow: some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 4) {
                Text("Transformers").font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink)
                Text("Runs safetensors models from Hugging Face in Python. Slower to start; for models with no GGUF yet.")
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                if page.pythonRead {
                    Text(page.python ?? "No python3 found. Install Python, then check again.")
                        .font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            PanelState(text: !page.pythonRead ? "Checking…" : page.python == nil ? "Not set up" : "Ready", color: page.python == nil ? Brand.muted : Brand.success)
            QuietButton(title: "Check again") { page.pythonRead = false; Task { await model.readPython() } }
        }
    }

    // MARK: connections

    var connections: some View {
        let shown = page.connections.filter(\.shown)
        return EngineCard(title: "Connections", note: "Model servers Mason can use but doesn’t start or stop") {
            HStack(spacing: 8) {
                QuietButton(title: "Look again") { model.readConnections() }.disabled(page.connectionsBusy)
                QuietButton(title: ModelsWords.addServer) { adding = true }
            }
        } content: {
            VStack(spacing: 0) {
                if let unread = page.unreadConnections {
                    UnreadFile(unread).font(.system(size: Size.ui)).frame(maxWidth: .infinity, alignment: .leading).padding(.bottom, 8)
                }
                if shown.isEmpty {
                    Text(page.connectionsBusy || !page.connectionsRead ? "Asking the servers on this computer" : "No other model servers found on this Mac.")
                        .font(.system(size: Size.ui)).foregroundStyle(Brand.muted).frame(maxWidth: .infinity, alignment: .leading)
                }
                ForEach(Array(shown.enumerated()), id: \.offset) { index, row in
                    if index > 0 { Rectangle().fill(Brand.seam).frame(height: 1) }
                    connectionRow(row)
                }
            }
        }
    }

    func connectionRow(_ row: ConnectionRow) -> some View {
        let inUse = model.endpoint.map { $0.url.contains(row.address) } ?? false
        return HStack(spacing: 12) {
            Text(row.name).font(.system(size: 13, weight: .medium)).frame(width: 110, alignment: .leading)
            Text(row.line).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
            Spacer()
            Text(row.state).font(.system(size: 12)).foregroundStyle(row.answered == nil ? Brand.muted : Brand.fitGood)
            Group {
                if inUse {
                    Text("In use").font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.fitGood)
                } else if row.action == ModelsWords.use {
                    QuietButton(title: ModelsWords.use) { model.useConnection(row) }
                } else if row.action == ModelsWords.showModels {
                    Menu(ModelsWords.showModels) {
                        ForEach(row.models, id: \.self) { name in
                            Button(name) { model.use(ModelEndpoint(url: "http://" + row.address + "/", model: name), name: name) }
                        }
                    }
                    .menuStyle(.borderlessButton).fixedSize()
                } else {
                    Text("—").foregroundStyle(Brand.muted)
                }
            }
            .frame(width: 120, alignment: .trailing)
        }
        .frame(height: 46)
    }

    var addSheet: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(ModelsWords.addServer.replacingOccurrences(of: "…", with: "")).font(.system(size: 15, weight: .semibold))
            Text("An OpenAI-compatible server on this computer, or on another computer of your local network (shown as remote).").font(.system(size: 12)).foregroundStyle(Brand.muted)
            TextField("http://127.0.0.1:8080", text: $address).textFieldStyle(.roundedBorder).frame(width: 320)
            HStack {
                Spacer()
                Button("Cancel") { adding = false }.keyboardShortcut(.cancelAction)
                Button("Add") { model.addServer(address); adding = false }.keyboardShortcut(.defaultAction)
                    .disabled(ConnectionRow.addable(address) == nil)
            }
        }
        .padding(20)
    }

    // MARK: the log

    var runtimeOutput: some View {
        EngineCard(title: "Engine output", note: "What the engine printed while loading and running \(model.server?.model.displayName ?? "the last model").") {
            QuietButton(title: ModelsWords.openLog) { model.openModelLog() }
        } content: { EmptyView() }
    }
}

/// A part of the page: its name, what it is, what stands beside that, and what is in it.
struct EngineCard<Right: View, Content: View>: View {
    let title: String
    let note: String
    @ViewBuilder let right: () -> Right
    @ViewBuilder let content: () -> Content

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 3) {
                    Text(title).font(Brand.display(15, weight: .bold)).foregroundStyle(Brand.ink).accessibilityAddTraits(.isHeader)
                    Text(note).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                right()
            }
            content()
        }
        .padding(.horizontal, 24).padding(.vertical, 20)
        .modelsCard()
    }
}
