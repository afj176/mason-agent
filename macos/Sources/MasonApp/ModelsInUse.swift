import SwiftUI
import Darwin
import MasonCore

/// M1 · In use: the loaded model card, the jobs, and this Mac.
struct ModelsInUse: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var graphics: [GpuAdapter] = []
    @State private var changed = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 24) {
                if let release = model.runtimeUpdate { RuntimeUpdateCard(release: release) }
                loadedCard
                jobs
                thisMac
            }
            .padding(.horizontal, 32).padding(.vertical, 24)
        }
        .task {
            // A reading every two seconds while the tab is open.
            while !Task.isCancelled {
                graphics = await Task.detached { Gpu.read().adapters }.value
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }
        }
        .task(id: model.runtimePath) {
            guard let path = model.runtimePath else { page.runtimeBuild = nil; return }
            page.runtimeBuild = await Task.detached { LlamaRuntime.build(at: path) }.value
        }
        .onChange(of: model.server?.model.path) { _, _ in changed = false; page.context = nil; page.speed = nil; page.thinking = nil }
    }

    // MARK: the loaded model

    var running: ModelServer? { model.server }
    var file: LocalModel? { model.loadedFile }
    var profile: ModelMemoryProfile? { file.map { model.memoryProfiles[$0.path] ?? ModelMemory.read($0) } }
    var recordKey: String? {
        if let file { return ModelRecords.key(file: file.path) }
        return model.endpoint.map { ModelRecords.key(endpoint: $0) }
    }
    var record: ModelRecord? { recordKey.flatMap { ModelRecords.record($0, home: model.dataHome) } }
    var declared: DeclaredAbilities? {
        let server = recordKey.flatMap { ModelAbilities.cached($0, home: model.dataHome) }.flatMap { $0.source == "file" ? nil : $0 }
        return server ?? file.flatMap { model.fileDeclarations[$0.path] }
    }
    var readsImages: Bool { ModelAbilities.readsImages(server: nil, file: declared) }

    @ViewBuilder var loadedCard: some View {
        if model.endpoint == nil && model.startingPath == nil && model.modelFailure == nil {
            emptyCard
        } else {
            HStack(alignment: .top, spacing: 0) {
                left.frame(maxWidth: .infinity, alignment: .leading).padding(20)
                Rectangle().fill(Brand.seam).frame(width: 1)
                abilities.frame(width: 340, alignment: .leading).padding(20)
            }
            .modelsCard(radius: 12)
        }
    }

    var emptyCard: some View {
        HStack(alignment: .center, spacing: 18) {
            PoseImage(pose: .chooseModel, height: 88)
            VStack(alignment: .leading, spacing: 8) {
                Text(ModelsWords.noModel).font(.system(size: 20, weight: .semibold))
                if let best = bestPick {
                    Text("\(best.name) · \(best.detail)").font(.system(size: 13)).foregroundStyle(Brand.muted)
                    Text(PickSizing.sentence(best.fit)).font(.system(size: 12)).foregroundStyle(best.fit.green ? Brand.fitGood : Brand.fitTight)
                    AccentButton(title: best.button(onThisPC: model.localFile(for: best.build) != nil)) { model.takePick(best) }
                        .disabled(model.download != nil || model.modelBusy != nil)
                } else if let busy = page.picksBusy {
                    HStack(spacing: 8) { ProgressView().controlSize(.small); Text(busy).font(.system(size: 12)).foregroundStyle(Brand.muted) }
                } else {
                    QuietButton(title: ModelsTab.picks.rawValue) { page.tab = .picks }
                }
            }
            Spacer()
        }
        .padding(20)
        .modelsCard(radius: 12)
        .onAppear { model.loadPicks() }
    }

    var bestPick: ModelPick? {
        model.picks.first { $0.kind == .balanced }
    }

    var stateLine: (text: String, color: Color) {
        switch model.modelChip {
        case .ready: return (ModelsWords.stateLine(answered: page.speed?.answered), Brand.fitGood)
        case .failed: return (model.modelChip.text.uppercased(), Brand.critical)
        case .loading, .warmingUp: return (model.modelChip.text.uppercased(), Brand.accent)
        default: return (ModelsWords.noModel.uppercased(), Brand.muted)
        }
    }

    var displayName: String {
        if let file { return file.name }
        if let path = model.startingPath { return model.localModels.first { $0.path == path }?.name ?? URL(fileURLWithPath: path).lastPathComponent }
        return model.endpointName.isEmpty ? (model.modelFailure?.name ?? "") : model.endpointName
    }

    var left: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 6) {
                Circle().fill(stateLine.color).frame(width: 6, height: 6)
                CapsLabel(text: stateLine.text, color: stateLine.color)
            }
            VStack(alignment: .leading, spacing: 4) {
                Text(displayName).font(.system(size: 24, weight: .semibold)).lineLimit(2).textSelection(.enabled)
                if let file {
                    Text([ModelPrecision.label(file), file.repository.map { String($0.split(separator: "/").first ?? "") } ?? ""].filter { !$0.isEmpty }.joined(separator: " · "))
                        .font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
                    if let warning = ModelPrecision.of(file)?.warning {
                        Text(warning).font(.system(size: 12)).foregroundStyle(Brand.caution)
                    }
                } else if let endpoint = model.endpoint {
                    Text(endpoint.url).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
                }
            }
            if !tags.isEmpty { FlowChips(chips: tags) }
            if let running, file != nil { memory(running) }
            if let running, file != nil { selects(running) }
            buttons
        }
    }

    var tags: [String] {
        guard let file, let profile else { return [] }
        var chips: [String] = []
        if !profile.architecture.isEmpty { chips.append(profile.architecture) }
        if let count = profile.parameterCount, count > 0 { chips.append(ModelAbilities.parameterWords(Int64(count)).replacingOccurrences(of: " parameters", with: "")) }
        chips.append(ModelsWords.gb(file.bytes))
        if profile.contextDeclared { chips.append(ModelsWords.k(profile.maxContext) + " max context") }
        return chips
    }

    /// The graphics-memory bar in segments (weights, context, other apps, free) and its line.
    func memory(_ running: ModelServer) -> some View {
        let total = model.graphicsBytes
        let weights = running.model.bytes
        let measured = record?.contexts[String(running.context)]?.memoryGiB.map { Int64($0 * 1_073_741_824) }
        let estimated = profile.flatMap { ModelMemory.assess($0, memory: MemoryReading.unified(), context: running.context).highGiB }.map { Int64($0 * 1_073_741_824) }
        let mason = max(weights, measured ?? estimated ?? weights)
        let context = mason - weights
        let gpuUsed = graphics.first.map(\.usedBytes) ?? 0
        let others = max(0, gpuUsed - mason)
        let used = mason + others
        let spare = ModelsWords.spare(usedBytes: used, totalBytes: total)
        let scale = Double(max(total, used))
        return VStack(alignment: .leading, spacing: 6) {
            SegmentBar(parts: [(Double(weights) / scale, Brand.accent), (Double(context) / scale, Brand.accent.opacity(0.55)), (Double(others) / scale, Brand.muted.opacity(0.5))])
            HStack(spacing: 6) {
                Text(ModelsWords.memoryLine(usedBytes: used, totalBytes: total)).font(.system(size: 12)).foregroundStyle(Brand.muted)
                Text(spare.text).font(.system(size: 12, weight: .medium)).foregroundStyle(spare.spills ? Brand.caution : Brand.fitGood)
            }
        }
    }

    func selects(_ running: ModelServer) -> some View {
        let steps = profile.map { ModelMemory.ladder($0) } ?? [running.context]
        let best = profile.flatMap { ContextAdvice.suggest(steps, profile: $0, memory: MemoryReading.unified(), record: record) }
        let chosenContext = page.context ?? running.context
        let runsOnCpu = Preferences.load().lastCpuOnly ?? false
        return HStack(alignment: .top, spacing: 16) {
            VStack(alignment: .leading, spacing: 4) {
                Text("Context window").font(.system(size: 12)).foregroundStyle(Brand.muted)
                Picker("Context window", selection: Binding(get: { chosenContext }, set: { page.context = $0; changed = true })) {
                    ForEach(Array(Set(steps + [running.context])).sorted(), id: \.self) { Text(ModelsWords.tokens($0)).tag($0) }
                }
                .labelsHidden().frame(width: 170)
                hint(chosenContext == best ? ModelsWords.bestForThisPC : "", good: true)
            }
            VStack(alignment: .leading, spacing: 4) {
                Text("On the graphics card").font(.system(size: 12)).foregroundStyle(Brand.muted)
                Picker("On the graphics card", selection: Binding(get: { changed ? page.allLayers : !runsOnCpu }, set: { page.allLayers = $0; changed = true })) {
                    Text("All layers").tag(true)
                    Text("None").tag(false)
                }
                .labelsHidden().frame(width: 150)
                hint((changed ? page.allLayers : !runsOnCpu) ? ModelsWords.bestForThisPC : "", good: true)
            }
            // Thinking is offered only when the model declares it (its chat template or the server).
            if declared?.reasoning == true, let file {
                let chosenThinking = page.thinking ?? ModelThinking.saved(file: file.path, home: model.dataHome)
                VStack(alignment: .leading, spacing: 4) {
                    Text("Thinking").font(.system(size: 12)).foregroundStyle(Brand.muted)
                    Picker("Thinking", selection: Binding(get: { chosenThinking }, set: { page.thinking = $0; changed = true })) {
                        ForEach(ModelThinking.allCases, id: \.self) { Text($0.words).tag($0) }
                    }
                    .labelsHidden().frame(width: 190)
                    hint(chosenThinking.hint, good: false)
                }
            }
        }
    }

    func hint(_ text: String, good: Bool) -> some View {
        Text(text.isEmpty ? " " : text).font(.system(size: 11)).foregroundStyle(good ? Brand.fitGood : Brand.muted)
    }

    var buttons: some View {
        HStack(spacing: 8) {
            if running != nil {
                AccentButton(title: ModelsWords.reloadWithChanges) { changed = false; model.reloadWithChanges() }
                    .disabled(!changed || model.modelBusy != nil)
            }
            QuietButton(title: page.measuring ? "Testing…" : ModelsWords.testSpeed) { model.testSpeed() }
                .disabled(model.endpoint == nil || page.measuring || !model.modelReady)
            if running != nil {
                QuietButton(title: ModelsWords.unload) { model.stopServer() }.disabled(model.modelBusy != nil)
            }
            Spacer()
            if let line = ModelsWords.lastRun(tokensPerSecond: page.speed?.tokensPerSecond ?? model.session?.tokensPerSecond, firstToken: page.speed?.firstToken) {
                Text(line).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
        }
    }

    var abilities: some View {
        let rows = AbilityTable.rows(declared: declared, readsImages: readsImages, record: record)
        return VStack(alignment: .leading, spacing: 10) {
            CapsLabel(text: ModelsWords.whatItCanDo)
            ForEach(rows, id: \.ability) { row in
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    Text(row.ability).font(.system(size: 12)).frame(width: 140, alignment: .leading)
                    Text(row.declared).font(.system(size: 12)).foregroundStyle(row.declared == "declared" ? Brand.ink : Brand.muted).frame(width: 90, alignment: .leading)
                    if row.offersHelper {
                        Button(row.proven) { page.tab = .library; page.filter = .pages }.buttonStyle(.link).font(.system(size: 12))
                    } else {
                        Text(row.proven).font(.system(size: 12)).foregroundStyle(row.proven == "not yet used" ? Brand.muted : Brand.fitGood)
                    }
                }
            }
            Text(ModelsWords.abilitiesFootnote).font(.system(size: 11)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
        }
    }

    // MARK: jobs

    var jobs: some View {
        let roles = Roles.load(home: model.dataHome)
        let embeddings = EmbeddingSettings.load(home: model.dataHome)
        let codeState: String = {
            switch model.modelChip {
            case .ready: return "● Ready"
            case .loading(_, let percent): return "◐ Loading" + (percent.map { " · \($0)%" } ?? "")
            case .warmingUp: return "◐ Warming up"
            case .failed: return "● Couldn't load"
            default: return "○ Optional"
            }
        }()
        let pagesName: String = roles.visual.map { "\($0.model) · \($0.url)" } ?? (readsImages && model.endpoint != nil ? displayName + " · loaded" : "None")
        return VStack(alignment: .leading, spacing: 10) {
            ModelsSectionTitle(title: "Jobs", note: "Which model does what while Mason works")
            VStack(spacing: 0) {
                jobRow("Writes code", model.endpoint == nil && model.startingPath == nil ? "None" : displayName + (running != nil ? " · loaded" : ""), codeState, menu: AnyView(codeMenu))
                Rectangle().fill(Brand.seam).frame(height: 1)
                jobRow("Looks at pages", pagesName, pagesName == "None" ? "○ Optional" : "● Ready", menu: AnyView(pagesMenu))
                Rectangle().fill(Brand.seam).frame(height: 1)
                jobRow("Searches code", embeddings.map { "\($0.model) · \($0.url)" } ?? "None", embeddings == nil ? "○ Optional" : "● Ready",
                       menu: AnyView(Button("Change") { page.discoverJob = "Searches code"; page.tab = .discover }.buttonStyle(LinkButtonStyle())))
                Rectangle().fill(Brand.seam).frame(height: 1)
                jobRow("Drafts ahead", "None", "○ Optional", menu: nil)
            }
            .modelsCard(radius: 12)
        }
    }

    func jobRow(_ job: String, _ who: String, _ state: String, menu: AnyView?) -> some View {
        HStack(spacing: 12) {
            Text(job).font(.system(size: 13, weight: .medium)).frame(width: 130, alignment: .leading)
            Text(who).font(.system(size: 13)).foregroundStyle(who == "None" ? Brand.muted : Brand.ink).lineLimit(1).truncationMode(.middle)
            Spacer()
            Text(state).font(.system(size: 12)).foregroundStyle(state.hasPrefix("●") ? (state.contains("Couldn't") ? Brand.critical : Brand.fitGood) : Brand.muted)
            if let menu { menu } else { Color.clear.frame(width: 70, height: 1) }
        }
        .padding(.horizontal, 16).frame(height: 46)
    }

    /// Change: the library models that write code and fit, to load one. A model this llama.cpp can't run says so,
    /// with Update and load.
    var codeMenu: some View { CodeModelChange() }

    /// Change: the library models that read pictures, or the model doing the work.
    var pagesMenu: some View {
        Menu("Change") {
            ForEach(model.libraryRows.filter { $0.job == .pages || $0.job == .codeAndPages }, id: \.model.path) { row in
                Button(row.model.name) { model.useForPages(row.model) }
            }
            Divider()
            Button("The model doing the work") {
                var roles = Roles.load(home: model.dataHome); roles.visual = nil
                try? Roles.save(roles, home: model.dataHome)
                model.objectWillChange.send()
            }
        }
        .menuStyle(.borderlessButton).menuIndicator(.hidden).foregroundStyle(Brand.accent).font(.system(size: 12)).fixedSize()
    }

    // MARK: this Mac

    var thisMac: some View {
        HStack(alignment: .top, spacing: 12) {
            pcCard(title: "GRAPHICS CARD", badge: model.endpoint != nil ? "RUNS MODELS" : nil, name: graphics.first?.name ?? "Graphics processor",
                   detail: graphics.first.map(Gpu.describe) ?? "Reading…")
            pcCard(title: "MEMORY", badge: nil, name: ModelsWords.gb(model.memoryBytes), detail: "about \(ModelsWords.gb(model.graphicsBytes)) for models")
            pcCard(title: "PROCESSOR", badge: nil, name: Self.processor, detail: "\(ProcessInfo.processInfo.activeProcessorCount) cores")
            VStack(alignment: .leading, spacing: 4) {
                CapsLabel(text: "LLAMA.CPP")
                Text(model.runtimePath == nil ? "Not installed" : [page.runtimeBuild ?? "installed", LlamaRuntime.backend].joined(separator: " · ")).font(.system(size: 13, weight: .medium)).lineLimit(1)
                if let release = model.runtimeUpdate {
                    HStack(spacing: 6) {
                        Text("\(release.tag) is out").font(.system(size: 12)).foregroundStyle(Brand.muted)
                        Button("Update") { model.installRuntime() }.buttonStyle(.link).font(.system(size: 12)).disabled(model.modelBusy != nil)
                    }
                }
            }
            .padding(14).frame(maxWidth: .infinity, minHeight: 84, alignment: .topLeading)
            .modelsCard(radius: 10)
        }
    }

    func pcCard(title: String, badge: String?, name: String, detail: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 6) {
                CapsLabel(text: title)
                if let badge { CapsLabel(text: badge, color: Brand.fitGood) }
            }
            Text(name).font(.system(size: 13, weight: .medium)).lineLimit(1)
            Text(detail).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(2)
        }
        .padding(14).frame(maxWidth: .infinity, minHeight: 84, alignment: .topLeading)
        .modelsCard(radius: 10)
    }

    /// The processor's name, such as "Apple M3 Max".
    static let processor: String = {
        var size = 0
        guard sysctlbyname("machdep.cpu.brand_string", nil, &size, nil, 0) == 0, size > 0 else { return "Processor" }
        var bytes = [CChar](repeating: 0, count: size)
        guard sysctlbyname("machdep.cpu.brand_string", &bytes, &size, nil, 0) == 0 else { return "Processor" }
        return String(cString: bytes)
    }()
}

/// Change on the Writes code job: the same picker as the title-bar chip, limited to the files that fit.
struct CodeModelChange: View {
    @EnvironmentObject var model: AppModel
    @State private var open = false

    var body: some View {
        Button("Change") { open = true }.buttonStyle(LinkButtonStyle())
            .disabled(model.modelBusy != nil)
            .popover(isPresented: $open, arrowEdge: .bottom) {
                ModelPicker(fitting: true) { open = false }.environmentObject(model)
            }
    }
}
