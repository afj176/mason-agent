import SwiftUI
import AppKit
import MasonCore

/// M5 · Engines: what runs the model files (llama.cpp, Transformers), the servers already running, and the log.
struct ModelsEngines: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var adding = false
    @State private var address = "http://127.0.0.1:"
    @State private var python: String?
    @State private var pythonChecked = false
    @State private var adapter = ""

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 24) {
                if page.setupPath != nil { Button("Return to model setup") { page.tab = .inUse }.buttonStyle(.link) }
                engines
                connections
                runtimeOutput
            }
            .padding(.horizontal, 32).padding(.vertical, 24)
        }
        .onAppear { if !page.connectionsRead { model.readConnections() } }
        .task { await checkPython() }
        .task { adapter = await Task.detached { Gpu.read().adapters.first?.name ?? "" }.value }
        .task(id: model.runtimePath) {
            guard let path = model.runtimePath else { page.runtimeBuild = nil; return }
            page.runtimeBuild = await Task.detached { LlamaRuntime.build(at: path) }.value
        }
        .sheet(isPresented: $adding) { addSheet }
    }

    func checkPython() async {
        python = await Task.detached { TransformersRuntime.python() }.value
        pythonChecked = true
    }

    // MARK: engines

    /// Models in the library this llama.cpp can't load.
    var cannotLoad: [String] {
        model.localModels.filter { !model.pickState($0).isSelectable }.map { $0.name }
    }

    var engines: some View {
        VStack(alignment: .leading, spacing: 10) {
            ModelsSectionTitle(title: "Engines", note: "What runs the model files on this PC")
            VStack(spacing: 0) {
                llamaRow
                Rectangle().fill(Brand.seam).frame(height: 1)
                buildRow
                Rectangle().fill(Brand.seam).frame(height: 1)
                transformersRow
            }
            .modelsCard(radius: 12)
        }
    }

    var llamaRow: some View {
        let own = model.ownRuntimeChosen
        let where_: String = own ? "your own at \(URL(fileURLWithPath: model.runtimePath ?? "").deletingLastPathComponent().path)" : ModelsWords.managedByMason
        let loads = cannotLoad.isEmpty ? "" : " Cannot load \(cannotLoad.prefix(3).joined(separator: ", "))."
        return HStack(alignment: .top, spacing: 16) {
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Text("llama.cpp").font(.system(size: 14, weight: .semibold))
                    Text(model.runtimePath == nil ? "not installed" : [page.runtimeBuild ?? "installed", LlamaRuntime.backend, where_].joined(separator: " · "))
                        .font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
                }
                Text("Runs GGUF files." + (model.runtimePath == nil ? " Install it to load the models in your library." : loads))
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if let release = model.runtimeUpdate {
                VStack(alignment: .leading, spacing: 4) {
                    Text("\(release.tag) is out").font(.system(size: 12, weight: .semibold))
                    Button(RuntimeCheck.releaseNotes) { NSWorkspace.shared.open(release.page) }.buttonStyle(.link).font(.system(size: 12))
                }
                .frame(width: 160, alignment: .leading)
            } else if model.runtimeStatus == .current {
                Text("Up to date").font(.system(size: 12)).foregroundStyle(Brand.fitGood)
            }
            VStack(alignment: .trailing, spacing: 6) {
                HStack(spacing: 8) {
                    QuietButton(title: ModelsWords.chooseMyOwn) { model.chooseOwnRuntime() }.disabled(model.modelBusy != nil)
                    if !own {
                        if model.runtimeUpdate != nil {
                            AccentButton(title: RuntimeCheck.updateButton) { model.installRuntime() }
                        } else if let path = model.runtimePath, LlamaRuntime.isManaged(path) {
                            QuietButton(title: "Check for updates") { model.checkRuntime() }
                        } else {
                            AccentButton(title: "Install llama.cpp") { model.installRuntime() }
                        }
                    }
                }
                .disabled(model.modelBusy != nil)
                if own { Button("Use Mason's llama.cpp") { model.useMasonRuntime() }.buttonStyle(.link).font(.system(size: 12)).disabled(model.modelBusy != nil) }
            }
        }
        .padding(16)
    }

    var buildRow: some View {
        let old = page.runtimeBuild ?? "the current build"
        let new = model.runtimeUpdate?.tag
        return HStack(spacing: 14) {
            Text("Build for this PC: \(LlamaRuntime.backend)" + (adapter.isEmpty ? "" : " (\(adapter))")).font(.system(size: 12))
            Text("Other choices: none on a Mac").font(.system(size: 12)).foregroundStyle(Brand.muted)
            Spacer()
            if let new { Text("Keeps \(old) until \(new) has answered a test reply").font(.system(size: 12)).foregroundStyle(Brand.muted) }
        }
        .padding(.horizontal, 16).padding(.vertical, 10)
    }

    var transformersRow: some View {
        HStack(alignment: .top, spacing: 16) {
            VStack(alignment: .leading, spacing: 4) {
                Text("Transformers").font(.system(size: 14, weight: .semibold))
                Text("Runs safetensors models from Hugging Face in Python. Slower to start; for models with no GGUF yet.")
                    .font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                Text(!pythonChecked ? "Checking…" : python.map { "● Ready · \($0)" } ?? "○ No python3 found")
                    .font(.system(size: 12)).foregroundStyle(python == nil ? Brand.muted : Brand.fitGood)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            QuietButton(title: "Check again") { pythonChecked = false; Task { await checkPython() } }
        }
        .padding(16)
    }

    // MARK: connections

    var connections: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                ModelsSectionTitle(title: "Connections", note: "Model servers already running on this PC. Mason finds the common ones; only this computer can be reached.")
                Spacer()
                QuietButton(title: ModelsWords.addServer) { adding = true }
            }
            VStack(spacing: 0) {
                if !page.connectionsRead {
                    HStack(spacing: 8) { ProgressView().controlSize(.small); Text("Asking the servers on this computer").font(.system(size: 12)).foregroundStyle(Brand.muted) }
                        .padding(16).frame(maxWidth: .infinity, alignment: .leading)
                }
                ForEach(Array(page.connections.enumerated()), id: \.offset) { index, row in
                    if index > 0 { Rectangle().fill(Brand.seam).frame(height: 1) }
                    connectionRow(row)
                }
            }
            .modelsCard(radius: 12)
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
                } else if row.action == ModelsWords.useForCode {
                    QuietButton(title: ModelsWords.useForCode) { model.useConnection(row) }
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
        .padding(.horizontal, 16).frame(height: 46)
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
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text("Runtime output").font(.system(size: 13, weight: .semibold))
                Text("What llama.cpp printed while loading and running \(model.loadedFile?.name ?? "the last model"). Kept to the newest 1 MB per model.")
                    .font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            Spacer()
            QuietButton(title: ModelsWords.openLog) { model.openModelLog() }
        }
        .padding(16)
        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Brand.seam, style: StrokeStyle(lineWidth: 1, dash: [4, 3])))
    }
}
