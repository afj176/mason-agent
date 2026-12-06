import SwiftUI
import MasonCore

/// Models on this Mac: what is running, the files found, the llama.cpp runtime, and Hugging Face search and download.
struct ModelsView: View {
    @EnvironmentObject var model: AppModel
    @State private var graphics: [GpuAdapter] = []
    @State private var graphicsNote: String?
    /// The model whose Ladder panel is open, in place of the page.
    @State private var opened: LocalModel?
    /// Vision companion files are listed under their model; this shows them as rows of their own too.
    @State private var showCompanions = false

    var body: some View {
        if let opened {
            ModelPanel(item: opened, back: { self.opened = nil })
        } else {
            page
        }
    }

    var page: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 22) {
                if let release = model.runtimeUpdate { RuntimeUpdateCard(release: release) }
                if let failure = model.modelFailure, model.startingPath == nil { failureRow(failure) }
                if let busy = model.modelBusy {
                    HStack(spacing: 10) {
                        if model.startingPath != nil { PoseImage(pose: .loadingModel, height: 56) }
                        ProgressView().controlSize(.small)
                        Text(busy).lineLimit(2)
                        Spacer()
                        Button("Cancel") { model.cancelModelWork() }
                    }
                    .padding(12)
                    .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 10))
                }
                if let download = model.download {
                    HStack(alignment: .center, spacing: 12) {
                        PoseImage(pose: .downloading, height: 64)
                        VStack(alignment: .leading, spacing: 6) {
                            HStack {
                                Text("Downloading \(download.title)").fontWeight(.medium)
                                Spacer()
                                Button("Cancel") { model.cancelModelWork() }
                            }
                            ProgressView(value: download.fraction)
                            Text(download.detail).font(.caption).foregroundStyle(.secondary)
                        }
                    }
                    .padding(12)
                    .background(.quaternary.opacity(0.5), in: RoundedRectangle(cornerRadius: 10))
                }
                running
                readiness
                graphicsSection
                runtime
                local
                discover
            }
            .padding(24)
            .frame(maxWidth: 900, alignment: .leading)
            .frame(maxWidth: .infinity)
        }
        .navigationTitle("Models")
        .navigationSubtitle("\(ByteText.size(MemoryFit.budgetBytes)) of memory available for a model")
        .task { await model.refreshModels() }
        // After a llama.cpp install with a model running: Reload <model> on b<new>?
        .alert(model.reloadAsk?.question ?? "", isPresented: Binding(get: { model.reloadAsk != nil }, set: { if !$0 { model.reloadAsk = nil } })) {
            Button(RuntimeCheck.reload) { model.reloadOnNewRuntime() }
            Button(RuntimeCheck.later, role: .cancel) { model.reloadAsk = nil }
        } message: {
            Text("The old build stays installed until the new one has served a reply.")
        }
        .task {
            // A reading every two seconds while the page is open.
            while !Task.isCancelled {
                let read = await Task.detached { Gpu.read() }.value
                graphics = read.adapters
                graphicsNote = read.note
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
        }
    }

    var graphicsSection: some View {
        Section2(title: "Graphics", note: "How busy the graphics processor is and how much memory it has in use, read every two seconds while this page is open.") {
            if graphics.isEmpty { Text(graphicsNote ?? "Reading…").foregroundStyle(.secondary) }
            ForEach(Array(graphics.enumerated()), id: \.offset) { _, adapter in
                VStack(alignment: .leading, spacing: 4) {
                    Text(adapter.name)
                    if let busy = adapter.busyPercent { ProgressView(value: Double(busy), total: 100) }
                    Text(Gpu.describe(adapter)).font(.caption).foregroundStyle(.secondary)
                }
            }
        }
    }

    // MARK: sections

    var running: some View {
        Section2(title: "Running now", note: "Mason uses any OpenAI-compatible server on this Mac: its own, llama.cpp, LM Studio or Ollama.") {
            if model.servers.isEmpty {
                HStack(spacing: 14) {
                    PoseImage(pose: .chooseModel, height: 72)
                    Text("Nothing is answering. Start a model below, or start your own server and refresh.").foregroundStyle(.secondary)
                }
            } else if model.endpoint != nil, model.startingPath == nil {
                PoseImage(pose: .connected, height: 64)
            }
            ForEach(Array(model.servers.enumerated()), id: \.offset) { _, item in
                HStack {
                    Image(systemName: "circle.fill").foregroundStyle(Brand.success).font(.caption2)
                    VStack(alignment: .leading) {
                        Text(model.server?.endpoint == item.endpoint ? (model.server?.model.name ?? item.endpoint.model) : item.endpoint.model)
                        Text("\(item.name) · \(item.endpoint.url)").font(.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                    if model.endpoint == item.endpoint { Text("In use").foregroundStyle(.secondary) }
                    else { Button("Use") { model.use(item.endpoint, name: item.endpoint.model) } }
                    if model.server?.endpoint == item.endpoint { Button("Stop") { model.stopServer() } }
                }
            }
            Button { Task { await model.refreshModels() } } label: { Label("Refresh", systemImage: "arrow.clockwise") }
        }
    }

    /// Per job, the best model here by its record, then by what it declares, and what is missing.
    var readiness: some View {
        Section2(title: "Agent readiness", note: "The best model on this Mac for each job, by how it has done here, then by what it declares.") {
            ForEach(model.readiness, id: \.job) { row in
                HStack {
                    Text(row.job).frame(width: 130, alignment: .leading)
                    if let best = row.best {
                        Text(best).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text(row.detail).font(.caption).foregroundStyle(.secondary)
                    } else {
                        Text(row.missing ?? "").foregroundStyle(Brand.caution)
                        Spacer()
                        if row.missing == AgentReadiness.noImages {
                            Button("Find one") { model.searchText = "vision"; model.search() }.disabled(model.modelBusy != nil)
                                .help("Search Hugging Face for models that read images")
                        }
                    }
                }
                .font(.callout)
            }
        }
    }

    var runtime: some View {
        Section2(title: "Runtime", note: "llama.cpp runs GGUF models. Mason can install the official build for this Mac, verified against its published SHA-256, or use a llama-server of your own.") {
            HStack {
                if let path = model.runtimePath {
                    Label(model.ownRuntimeChosen ? "Your llama-server" : "llama.cpp is installed", systemImage: "checkmark.seal.fill").foregroundStyle(Brand.success)
                    Text(path).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                } else {
                    Label("llama.cpp is not installed", systemImage: "exclamationmark.triangle").foregroundStyle(Brand.caution)
                }
                Spacer()
                Button(model.runtimePath == nil ? "Install llama.cpp" : "Update") { model.installRuntime() }.disabled(model.modelBusy != nil || model.ownRuntimeChosen)
            }
            HStack {
                Button("Use my own llama-server…") { model.chooseOwnRuntime() }.disabled(model.modelBusy != nil)
                if model.ownRuntimeChosen { Button("Use Mason's llama.cpp") { model.useMasonRuntime() }.disabled(model.modelBusy != nil) }
            }
            .controlSize(.small)
        }
    }

    /// The last load that failed, with Update and load when llama.cpp was too old for the model.
    func failureRow(_ failure: ModelFailure) -> some View {
        HStack(alignment: .top, spacing: 10) {
            Circle().fill(Brand.critical).frame(width: 6, height: 6).padding(.top, 6)
            VStack(alignment: .leading, spacing: 2) {
                Text(ModelChipState.failed(model: failure.name, reason: failure.reason).text).fontWeight(.semibold)
                Text(failure.reason).font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            if let tooOld = failure.tooOld, let item = failure.model {
                if tooOld.managed {
                    Button(RuntimeGate.updateAndLoad) { model.updateRuntimeAndLoad(item) }.controlSize(.small).disabled(model.modelBusy != nil)
                } else {
                    Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(.link)
                }
            }
            Button { model.dismissModelFailure() } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).accessibilityLabel("Close")
        }
        .padding(12)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Brand.seam))
    }

    var local: some View {
        Section2(title: "On this Mac", note: "Every model file found is listed with what the agent can do with it.") {
            if model.localModels.isEmpty {
                HStack(spacing: 14) {
                    PoseImage(pose: .chooseModel, height: 72)
                    Text("No model files were found. Search below, or let Mason suggest one that fits.").foregroundStyle(.secondary)
                }
            }
            if model.localModels.contains(where: { $0.role == .projector }) {
                Toggle("Show companion files", isOn: $showCompanions).toggleStyle(.checkbox).font(.callout)
            }
            ForEach(model.localModels.filter { showCompanions || $0.role != .projector }) { item in
                let pick = model.pickState(item)
                HStack(alignment: .firstTextBaseline) {
                    Button { opened = item } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(item.name).fontWeight(item.startable && pick.isSelectable ? .medium : .regular)
                            .foregroundStyle(pick.isSelectable ? Brand.ink : Brand.muted)
                        // A model this llama.cpp cannot load says so instead of failing to start.
                        if let why = pick.text { Text(why).font(.caption).foregroundStyle(Brand.caution) }
                        // The card's specialty, when it declares one, says what the model is for ("OCR · reads images").
                        Text(ModelAbilities.roleLabel(item, declared: model.fileDeclarations[item.path]) + (item.role == .vision ? " · + companion file" : "")).font(.caption).foregroundStyle(.secondary)
                        Text("\(item.size) · \(item.source)" + (item.startable && !MemoryFit.fits(weights: item.bytes) ? " · larger than the memory available" : ""))
                            .font(.caption).foregroundStyle(item.startable && !MemoryFit.fits(weights: item.bytes) ? Brand.caution : Color.secondary)
                    }
                    .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help("Context sizes, memory fit and actions for this model")
                    Spacer()
                    Button { opened = item } label: { Image(systemName: "chevron.right") }
                        .buttonStyle(.plain).foregroundStyle(.secondary)
                        .accessibilityLabel("Show details for \(item.name)")
                    if model.server?.model.path == item.path { Button("Stop") { model.stopServer() } }
                    else if case .needsRuntime = pick { Button(RuntimeGate.updateAndLoad) { model.updateRuntimeAndLoad(item) }.disabled(model.modelBusy != nil) }
                    else if case .ownRuntimeTooOld = pick { Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(.link) }
                    else if item.startable { Button("Start") { model.start(item) }.disabled(model.modelBusy != nil) }
                }
                Divider()
            }
        }
    }

    var discover: some View {
        Section2(title: "Find a model", note: "Search Hugging Face. Nothing is hidden: each result says what it is for and whether Mason can run it.") {
            HStack {
                TextField("Search Hugging Face, for example qwen coder", text: $model.searchText)
                    .textFieldStyle(.roundedBorder)
                    .onSubmit { model.search() }
                Button("Search") { model.search() }.disabled(model.modelBusy != nil || model.searchText.trimmingCharacters(in: .whitespaces).isEmpty)
                Button("Suggest for this Mac") { model.suggest() }.disabled(model.modelBusy != nil)
                    .help("Find coding models whose best build fits this Mac's memory")
            }
            ForEach(Array(model.suggestions.enumerated()), id: \.offset) { _, pick in
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("\(pick.repository.id) · \(pick.build.file)").fontWeight(.medium)
                        Text("\(pick.build.quant) is the highest-quality build that fits · \(ByteText.size(pick.build.bytes)) · license \(pick.repository.license.isEmpty ? "not stated" : pick.repository.license)")
                            .font(.caption).foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Download and Start") { model.fetch(pick.build, from: pick.repository) }.disabled(model.download != nil)
                }
                Divider()
            }
            if let repository = model.repository {
                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Text(repository.id).font(.headline)
                        Text("license \(repository.license.isEmpty ? "not stated" : repository.license)" + (repository.gated ? " · access terms apply" : "")).font(.caption).foregroundStyle(.secondary)
                        Spacer()
                        Button("Back to Results") { model.repository = nil }
                    }
                    if let declared = repository.declared {
                        let group = ModelAbilities.hubGroup(declared)
                        Text(group.source).font(.caption).foregroundStyle(.secondary)
                        FlowChips(chips: group.chips)
                    }
                    if repository.builds.isEmpty { Text("This repository has no single-file GGUF builds to download.").foregroundStyle(.secondary) }
                    ForEach(repository.builds, id: \.file) { build in
                        HStack {
                            Text(build.file).lineLimit(1).truncationMode(.middle)
                            Spacer()
                            Text(ByteText.size(build.bytes)).foregroundStyle(.secondary)
                            if build.isProjector { Text("vision companion").foregroundStyle(.secondary) }
                            else if MemoryFit.fits(weights: build.bytes) { Text("fits").foregroundStyle(Brand.success) }
                            else { Text("needs \(ByteText.size(MemoryFit.neededBytes(weights: build.bytes)))").foregroundStyle(Brand.caution) }
                            if build == repository.suggested() { Text("suggested").font(.caption).padding(.horizontal, 6).background(Brand.accent.opacity(0.2), in: Capsule()) }
                            Button("Download") { model.fetch(build, from: repository) }.disabled(model.download != nil)
                        }
                        .font(.callout)
                    }
                }
            } else {
                ForEach(model.searchResults.prefix(40), id: \.id) { result in
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text(result.id).fontWeight(result.isGGUF ? .medium : .regular)
                            Text(result.verdict).font(.caption).foregroundStyle(.secondary)
                            if let declared = result.declared {
                                let group = ModelAbilities.hubGroup(declared)
                                Text(group.source + ": " + group.chips.joined(separator: " · ")).font(.caption).foregroundStyle(.secondary).lineLimit(2)
                            }
                        }
                        Spacer()
                        Text("\(result.downloads) downloads").font(.caption).foregroundStyle(.secondary)
                        Button("Builds") { model.inspect(result) }.disabled(model.modelBusy != nil || !result.isGGUF)
                            .help(result.isGGUF ? "See this repository's builds and which fit" : "Mason runs GGUF builds; look for one of this model")
                    }
                    Divider()
                }
            }
        }
    }
}

/// "A newer llama.cpp is out" (updates-models.md, B), at the top of the Models page: only for the build Mason manages.
struct RuntimeUpdateCard: View {
    @EnvironmentObject var model: AppModel
    let release: LlamaRuntime.Release
    @State private var current = ""

    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(RuntimeCheck.title(release)).font(.system(size: 13, weight: .semibold))
                Text(RuntimeCheck.detail(current: current.isEmpty ? "an older build" : current)).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            Spacer()
            Button(RuntimeCheck.releaseNotes) { NSWorkspace.shared.open(release.page) }.buttonStyle(.link).font(.system(size: 12))
            Button { model.installRuntime() } label: {
                Text(RuntimeCheck.updateButton).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.onAccent)
                    .padding(.horizontal, 10).frame(height: 28)
                    .background(Brand.accent, in: RoundedRectangle(cornerRadius: 6))
            }
            .buttonStyle(.plain)
            .disabled(model.modelBusy != nil)
        }
        .padding(.horizontal, 14).padding(.vertical, 12)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Brand.seam))
        .task(id: model.runtimePath) {
            guard let path = model.runtimePath else { return }
            current = await Task.detached { LlamaRuntime.build(at: path) ?? "" }.value
        }
    }
}

/// A titled group with a one-line explanation, used for each part of the Models page.
struct Section2<Content: View>: View {
    let title: String
    let note: String
    @ViewBuilder var content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.title3).fontWeight(.semibold)
                Text(note).font(.callout).foregroundStyle(.secondary)
            }
            content
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}
