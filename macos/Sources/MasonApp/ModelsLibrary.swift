import SwiftUI
import AppKit
import MasonCore

/// M3 · Library: every model file on this Mac by job, where it was found, and a detail panel for the selected one.
struct ModelsLibrary: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var why: String?
    @State private var confirmingTrash: LocalModel?
    @State private var now = Date()

    var rows: [(model: LocalModel, job: LibraryJob)] { model.libraryRows }
    var shown: [(model: LocalModel, job: LibraryJob)] {
        let text = page.filterText.trimmingCharacters(in: .whitespaces)
        return rows.filter { $0.job.counts(under: page.filter) && (text.isEmpty || $0.model.name.localizedCaseInsensitiveContains(text)) }
    }
    var selected: (model: LocalModel, job: LibraryJob)? { rows.first { $0.model.path == page.selected } }

    var body: some View {
        HStack(alignment: .top, spacing: 0) {
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    summary
                    places
                    filters
                    table
                }
                .padding(.horizontal, 32).padding(.vertical, 24)
            }
            if let selected {
                Rectangle().fill(Brand.seam).frame(width: 1)
                LibraryDetail(page: page, item: selected.model, job: selected.job, confirmTrash: { confirmingTrash = $0 }, why: { why = $0 })
                    .frame(width: 360)
            }
        }
        .alert("Not for Mason", isPresented: Binding(get: { why != nil }, set: { if !$0 { why = nil } })) {
            Button("OK", role: .cancel) { why = nil }
        } message: { Text(why ?? "") }
        .confirmationDialog("Move \(confirmingTrash?.name ?? "") to the Trash?", isPresented: Binding(get: { confirmingTrash != nil }, set: { if !$0 { confirmingTrash = nil } }), titleVisibility: .visible) {
            Button("Move to Trash", role: .destructive) { if let item = confirmingTrash { model.trash(item); page.selected = nil }; confirmingTrash = nil }
            Button("Cancel", role: .cancel) { confirmingTrash = nil }
        } message: {
            Text("\(confirmingTrash?.size ?? "") will be freed. You can put it back from the Trash.")
        }
        .task {
            while !Task.isCancelled { now = Date(); try? await Task.sleep(nanoseconds: 30_000_000_000) }
        }
    }

    // MARK: the top line and places

    var summary: some View {
        let total = rows.reduce(Int64(0)) { $0 + $1.model.bytes }
        let placeCount = LibraryPlace.group(rows.map(\.model)).count
        let checked = page.lastScan.map { ModelsWords.checked(secondsAgo: Int(now.timeIntervalSince($0)), added: page.added, removed: page.removed) }
        return HStack(alignment: .firstTextBaseline, spacing: 10) {
            Text(ModelsWords.libraryCount(rows.count)).font(.system(size: 17, weight: .semibold))
            Text(([ModelsWords.gb(total), "found in \(placeCount) place\(placeCount == 1 ? "" : "s")"] + (checked.map { [$0] } ?? [])).joined(separator: " · "))
                .font(.system(size: 12)).foregroundStyle(Brand.muted)
            Spacer()
            QuietButton(title: ModelsWords.lookAgain) { model.lookAgain() }
            QuietButton(title: ModelsWords.addFolder) { model.addLibraryFolder() }
        }
    }

    var places: some View {
        HStack(spacing: 8) {
            ForEach(LibraryPlace.group(rows.map(\.model)), id: \.path) { place in
                HStack(spacing: 6) {
                    Image(systemName: place.masonDownloads ? "arrow.down.circle" : "folder").font(.system(size: 11)).foregroundStyle(Brand.muted)
                    Text(place.name).font(.system(size: 12, weight: .medium))
                    Text(place.line).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
                }
                .padding(.horizontal, 10).frame(height: 30)
                .background(Brand.surface, in: Capsule())
                .overlay(Capsule().strokeBorder(Brand.seam))
            }
            Spacer(minLength: 0)
        }
    }

    // MARK: the job filter

    var filters: some View {
        let counts = LibraryJobs.counts(rows.map(\.job))
        return HStack(spacing: 12) {
            HStack(spacing: 2) {
                ForEach(LibraryFilter.allCases, id: \.self) { filter in
                    let on = page.filter == filter
                    Button { page.filter = filter } label: {
                        HStack(spacing: 5) {
                            Text(filter.rawValue).font(.system(size: 12, weight: on ? .semibold : .regular))
                            Text("\(counts[filter] ?? 0)").font(.system(size: 11)).foregroundStyle(Brand.muted)
                        }
                        .padding(.horizontal, 10).frame(height: 26)
                        .background(on ? Brand.surface : .clear, in: RoundedRectangle(cornerRadius: 6))
                        .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(on ? Brand.seam : .clear))
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityAddTraits(on ? .isSelected : [])
                }
            }
            .padding(2)
            .background(Brand.track, in: RoundedRectangle(cornerRadius: 8))
            Spacer()
            TextField("Filter models", text: $page.filterText).textFieldStyle(.roundedBorder).frame(width: 200)
        }
    }

    // MARK: the table

    var table: some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                CapsLabel(text: "MODEL").frame(maxWidth: .infinity, alignment: .leading)
                CapsLabel(text: "JOB").frame(width: 120, alignment: .leading)
                CapsLabel(text: "FITS").frame(width: 150, alignment: .leading)
                CapsLabel(text: "YOUR RUNS").frame(width: 130, alignment: .leading)
                CapsLabel(text: "SIZE").frame(width: 70, alignment: .trailing)
                Color.clear.frame(width: 120, height: 1)
            }
            .padding(.horizontal, 16).frame(height: 34)
            if shown.isEmpty {
                Rectangle().fill(Brand.seam).frame(height: 1)
                HStack(spacing: 14) {
                    PoseImage(pose: .chooseModel, height: 56)
                    Text(rows.isEmpty ? "No model files were found. Picks for this PC suggests one that fits." : "No models here have that job.")
                        .font(.system(size: 13)).foregroundStyle(Brand.muted)
                }
                .padding(16)
            }
            ForEach(shown, id: \.model.path) { row in
                Rectangle().fill(Brand.seam).frame(height: 1)
                tableRow(row.model, job: row.job)
            }
        }
        .modelsCard(radius: 12)
    }

    func tableRow(_ item: LocalModel, job: LibraryJob) -> some View {
        let pick = model.pickState(item)
        let declared = model.fileDeclarations[item.path]
        let record = ModelRecords.record(ModelRecords.key(file: item.path), home: model.dataHome)
        let runs = LibraryJobs.runs(record)
        let fit = job == .notForMason ? nil : model.libraryFit(item)
        let loaded = model.loadedFile?.path == item.path
        let inUse = !loaded && job == .search && EmbeddingSettings.load(home: model.dataHome)?.model.localizedCaseInsensitiveContains(item.name) == true
        let action = LibraryJobs.action(job: job, pick: pick, loaded: loaded, inUse: inUse)
        let precision = ModelPrecision.label(item)
        let isSelected = page.selected == item.path
        return HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text(displayName(item)).font(.system(size: 13, weight: .medium)).foregroundStyle(pick.isSelectable ? Brand.ink : Brand.muted).lineLimit(1)
                    if !precision.isEmpty { Text(precision).font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted) }
                }
                if let warning = ModelPrecision.of(item)?.warning {
                    Text(warning).font(.system(size: 11)).foregroundStyle(Brand.caution).lineLimit(1)
                }
                if let why = pick.text {
                    Text(why).font(.system(size: 11)).foregroundStyle(Brand.caution).lineLimit(1)
                } else {
                    Text(secondLine(item, declared: declared)).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            Text(job.rawValue).font(.system(size: 12)).frame(width: 120, alignment: .leading)
            Text(LibraryJobs.fits(fit) ?? "—").font(.system(size: 12)).foregroundStyle(fitColor(fit)).frame(width: 150, alignment: .leading)
            Text(job == .notForMason ? "—" : runs.text).font(.system(size: 12)).foregroundStyle(runs.poor ? Brand.critical : Brand.muted).frame(width: 130, alignment: .leading)
            Text(ModelsWords.gb(item.bytes)).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 70, alignment: .trailing)
            actionButton(action, item: item, job: job).frame(width: 120, alignment: .trailing)
        }
        .padding(.horizontal, 16).frame(height: 54)
        .background(isSelected ? Brand.track : .clear)
        .contentShape(Rectangle())
        .onTapGesture { page.selected = isSelected ? nil : item.path }
        .accessibilityElement(children: .contain)
        .accessibilityAddTraits(isSelected ? .isSelected : [])
    }

    func displayName(_ item: LocalModel) -> String {
        let quant = item.quantization
        guard !quant.isEmpty, let range = item.name.range(of: quant, options: [.caseInsensitive, .backwards]) else { return item.name }
        let trimmed = item.name[..<range.lowerBound].trimmingCharacters(in: CharacterSet(charactersIn: "-_. "))
        return trimmed.isEmpty ? item.name : trimmed
    }

    /// "unsloth · qwen3moe · 30.5B" or "Mason download · embedding".
    func secondLine(_ item: LocalModel, declared: DeclaredAbilities?) -> String {
        var parts: [String] = []
        if let publisher = item.repository?.split(separator: "/").first { parts.append(String(publisher)) } else if item.source == "Mason downloads" { parts.append("Mason download") }
        if let architecture = declared?.architecture ?? model.memoryProfiles[item.path]?.architecture, !architecture.isEmpty { parts.append(architecture) }
        if let count = declared?.parameters, count > 0 { parts.append(ModelAbilities.parameterWords(count).replacingOccurrences(of: " parameters", with: "")) }
        if item.role == .vision { parts.append("+ picture reader") }
        if item.role == .embeddings { parts.append("embedding") }
        if item.role == .reranker { parts.append("reranker") }
        if let specialty = ModelAbilities.specialty(declared) { parts.append(specialty) }
        return parts.joined(separator: " · ")
    }

    @ViewBuilder func actionButton(_ action: String, item: LocalModel, job: LibraryJob) -> some View {
        switch action {
        case "Loaded", "In use":
            Text(action).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.fitGood)
        case RuntimeGate.updateAndLoad:
            QuietButton(title: action) { model.updateRuntimeAndLoad(item) }.disabled(model.modelBusy != nil)
        case "Why?":
            Button(action) { why = LibraryJobs.why(model.fileDeclarations[item.path]) }.buttonStyle(.link).font(.system(size: 12))
        case "Use for pages":
            QuietButton(title: action) { model.useForPages(item) }.disabled(model.modelBusy != nil)
        case "Use for search":
            Button(action) { page.selected = item.path }.buttonStyle(.link).font(.system(size: 12))
        default:
            if case .ownRuntimeTooOld = model.pickState(item) {
                Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(.link).font(.system(size: 12))
            } else {
                QuietButton(title: action) { model.start(item) }.disabled(model.modelBusy != nil || (!item.transformers && model.runtimePath == nil))
            }
        }
    }
}

/// The Library's detail panel for one model: a plain sentence, the fit at three sizes, what it can do, its files and
/// what can be done with it.
struct LibraryDetail: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel
    let job: LibraryJob
    let confirmTrash: (LocalModel) -> Void
    let why: (String) -> Void
    @State private var copied = false

    var record: ModelRecord? { ModelRecords.record(ModelRecords.key(file: item.path), home: model.dataHome) }
    var declared: DeclaredAbilities? { model.fileDeclarations[item.path] }
    var profile: ModelMemoryProfile { model.memoryProfiles[item.path] ?? ModelMemory.read(item) }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                HStack(alignment: .firstTextBaseline) {
                    Text(item.name).font(.system(size: 16, weight: .semibold)).lineLimit(3).textSelection(.enabled)
                    Spacer()
                    Button { page.selected = nil } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).accessibilityLabel("Close")
                }
                Text(job == .notForMason ? LibraryJobs.why(declared) : AbilityTable.sentence(record)).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                if item.startable, !profile.isUnknown { fitRows }
                VStack(alignment: .leading, spacing: 6) {
                    CapsLabel(text: ModelsWords.whatItCanDo)
                    ForEach(AbilityTable.lines(declared: declared, readsImages: ModelAbilities.readsImages(server: nil, file: declared), record: record), id: \.self) { line in
                        Text(line).font(.system(size: 12)).foregroundStyle(line.hasPrefix("✓") ? Brand.ink : Brand.muted)
                    }
                }
                files
                actions
            }
            .padding(20)
        }
        .background(Brand.sidebar)
    }

    var fitRows: some View {
        VStack(alignment: .leading, spacing: 6) {
            CapsLabel(text: "FIT ON THIS PC")
            ForEach(FitRows.rows(profile, memory: MemoryReading.unified()), id: \.size) { row in
                HStack {
                    Text(row.size).font(.system(size: 12, weight: .medium)).frame(width: 50, alignment: .leading)
                    Circle().fill(fitColor(row.state)).frame(width: 6, height: 6)
                    Text(row.text).font(.system(size: 12)).foregroundStyle(fitColor(row.state))
                    Spacer()
                }
            }
        }
    }

    /// The model file, its other parts and its companion files, with sizes.
    var companions: [(name: String, bytes: Int64)] {
        let url = URL(fileURLWithPath: item.path)
        var list: [(name: String, bytes: Int64)] = ModelMemory.parts(of: url).map { (name: $0.lastPathComponent, bytes: ModelMemory.size($0)) }
        if list.isEmpty { list = [(url.lastPathComponent, item.bytes)] }
        if !item.transformers {
            let folder = url.deletingLastPathComponent()
            let siblings = (try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []
            for name in siblings.sorted() where name.lowercased().hasPrefix("mmproj") && name.lowercased().hasSuffix(".gguf") {
                list.append((name, ModelMemory.size(folder.appendingPathComponent(name))))
            }
        }
        return list
    }

    var files: some View {
        VStack(alignment: .leading, spacing: 6) {
            CapsLabel(text: "FILES")
            ForEach(companions, id: \.name) { file in
                Text("\(file.name) · \(ModelsWords.gb(file.bytes))").font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
            }
        }
    }

    var actions: some View {
        let loaded = model.loadedFile?.path == item.path
        let masonDownload = item.source == "Mason downloads"
        return HStack(spacing: 8) {
            if job == .notForMason {
                QuietButton(title: "Why?") { why(LibraryJobs.why(declared)) }
            } else if loaded {
                QuietButton(title: ModelsWords.unload) { model.stopServer() }.disabled(model.modelBusy != nil)
            } else if case .needsRuntime = model.pickState(item) {
                AccentButton(title: RuntimeGate.updateAndLoad) { model.updateRuntimeAndLoad(item) }.disabled(model.modelBusy != nil)
            } else if job == .pages {
                AccentButton(title: "Use for pages") { model.useForPages(item) }.disabled(model.modelBusy != nil)
            } else if job == .codeAndPages {
                AccentButton(title: "Load for code") { model.start(item) }.disabled(model.modelBusy != nil)
                QuietButton(title: "Use for pages") { model.useForPages(item) }.disabled(model.modelBusy != nil)
            } else if item.startable {
                AccentButton(title: "Load for code") { model.start(item) }.disabled(model.modelBusy != nil || !model.pickState(item).isSelectable)
            }
            Spacer()
            Menu {
                Button("Show in folder") { NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: item.path)]) }
                Button(copied ? "Copied" : "Copy path") {
                    NSPasteboard.general.clearContents(); NSPasteboard.general.setString(item.path, forType: .string); copied = true
                }
                if let repository = item.repository, let url = URL(string: "https://huggingface.co/" + repository) {
                    Button("View on Hugging Face") { NSWorkspace.shared.open(url) }
                }
                if masonDownload {
                    Button("Delete", role: .destructive) { confirmTrash(item) }.disabled(loaded || model.modelBusy != nil)
                }
                Button("Remove from library") { model.removeFromLibrary(item) }.disabled(loaded)
            } label: {
                Text("⋯").font(.system(size: 14, weight: .semibold))
            }
            .menuStyle(.borderlessButton).fixedSize()
            .accessibilityLabel("More actions for \(item.name)")
        }
    }
}
