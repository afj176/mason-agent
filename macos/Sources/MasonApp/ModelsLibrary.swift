import SwiftUI
import AppKit
import MasonCore

/// M3 · Library: every model file on this Mac by job, where it was found, and a detail panel for the selected one.
struct ModelsLibrary: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @State private var why: String?
    @State private var confirmingTrash: LocalModel?
    @State private var index = 0
    @State private var perPage = 6
    @State private var folders = false
    @State private var testing: LocalModel?
    var current: Int { min(index, max(0, shown.count - 1) / perPage) }
    var rows: [(model: LocalModel, job: LibraryJob)] { model.libraryRows }
    var shown: [(model: LocalModel, job: LibraryJob)] {
        let text = page.filterText.trimmingCharacters(in: .whitespaces)
        return rows.filter { $0.job.counts(under: page.filter) && (text.isEmpty || $0.model.name.localizedCaseInsensitiveContains(text)) }
    }
    var selected: (model: LocalModel, job: LibraryJob)? { shown.first { $0.model.path == page.selected } }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack(spacing: 10) {
                Text("Your library").font(.system(size: 17, weight: .semibold))
                Text(String(rows.count)).foregroundStyle(Brand.accent)
                Button("\(LibraryPlace.group(rows.map(\.model)).count) folders") { folders.toggle() }
                    .buttonStyle(.link).popover(isPresented: $folders) {
                        ScrollView(.horizontal) { places.padding() }.frame(maxWidth: 560)
                    }
                Spacer()
                TextField("Filter your library", text: $page.filterText).textFieldStyle(.roundedBorder).frame(maxWidth: 310)
                Picker("Job", selection: $page.filter) {
                    ForEach(LibraryFilter.allCases, id: \.self) { Text($0.rawValue).tag($0) }
                }.labelsHidden().frame(width: 126)
                QuietButton(title: "Rescan") { model.lookAgain() }
                QuietButton(title: "Add folder") { model.addLibraryFolder() }
            }
            if let run = page.testing {
                HStack {
                    PoseImage(pose: .runningChecks, height: 38)
                    Text(run.step).lineLimit(1)
                    Spacer()
                    QuietButton(title: "Cancel test") { model.cancelCodingTest() }
                }
            }
            table.disabled(page.testing != nil)
            HStack {
                Picker("Page size", selection: $perPage) {
                    ForEach([6,12,24], id: \.self) { Text("\($0) per page").tag($0) }
                }.labelsHidden().frame(width: 122)
                ModelsPager(page: $index, count: shown.count, size: perPage)
            }
        }
        .onChange(of: page.filterText) { _, _ in index = 0 }
        .onChange(of: page.filter) { _, _ in index = 0 }
        .onChange(of: perPage) { _, _ in index = 0 }
        .sheet(isPresented: Binding(get: { selected != nil }, set: { if !$0 { page.selected = nil } })) {
            if let selected {
                VStack {
                    HStack { Text("Model details").font(.headline); Spacer(); QuietButton(title: "Close") { page.selected = nil }.keyboardShortcut(.cancelAction) }.padding(14)
                    LibraryDetail(page: page, item: selected.model, job: selected.job, confirmTrash: { page.selected = nil; confirmingTrash = $0 }, why: { page.selected = nil; why = $0 })
                }.frame(width: 510, height: 610)
            }
        }
        .alert("Coding test", isPresented: Binding(get: { testing != nil }, set: { if !$0 { testing = nil } }), presenting: testing) { file in
            Button("Run test") { model.runCodingTest(file) }
            Button("Cancel", role: .cancel) {}
        } message: { file in
            Text(testDescription(file))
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
    }

    // MARK: the top line and places

    func testDescription(_ item: LocalModel) -> String {
        var text = "\(item.name) · \(item.precisionLabel)\nThis loads the model and checks count, clear, add and empty in a temporary project at two widths."
        if let test = ModelRecords.record(ModelRecords.key(file: item.path), home: model.dataHome)?.jobs.test {
            if test.needsRetest { return text + "\nRetest needed. The checks have changed." }
            text += "\nFinished: \(ModelTest.finished(test)) · \(ModelTest.tests(test))\n\(ModelTest.tools(test)) · \(ModelTest.speed(test))"
            if !test.failedScenarios.isEmpty { text += "\nFailed: " + test.failedScenarios.joined(separator: ", ") }
        }
        return text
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


    // MARK: the table

    var table: some View {
        VStack(spacing: 0) {
            HStack(spacing: 12) {
                CapsLabel(text: "MODEL").frame(maxWidth: .infinity, alignment: .leading)
                CapsLabel(text: "QUANT").frame(width: 80, alignment: .leading)
                CapsLabel(text: "JOB").frame(width: 102, alignment: .leading)
                CapsLabel(text: "ON DISK").frame(width: 72, alignment: .trailing)
                CapsLabel(text: "CODING TEST").frame(width: 112, alignment: .leading)
                Color.clear.frame(width: 120, height: 1)
            }
            .padding(.horizontal, 16).frame(height: 34)
            if shown.isEmpty {
                Rectangle().fill(Brand.seam).frame(height: 1)
                HStack(spacing: 14) {
                    PoseImage(pose: .chooseModel, height: 56)
                    Text(rows.isEmpty ? "No model files were found. Open Find models to see recommendations." : "No models here have that job.")
                        .font(.system(size: 13)).foregroundStyle(Brand.muted)
                }
                .padding(16)
            }
            ForEach(Array(shown.dropFirst(current * perPage).prefix(perPage)), id: \.model.path) { row in
                Rectangle().fill(Brand.seam).frame(height: 1)
                tableRow(row.model, job: row.job)
            }
        }
        .modelsCard(radius: 12)
    }

    func tableRow(_ item: LocalModel, job: LibraryJob) -> some View {
        let pick = model.pickState(item)
        let test = ModelRecords.record(ModelRecords.key(file: item.path), home: model.dataHome)?.jobs.test
        let loaded = model.loadedFile?.path == item.path
        let inUse = !loaded && job == .search && EmbeddingSettings.load(home: model.dataHome)?.model.localizedCaseInsensitiveContains(item.name) == true
        let action = LibraryJobs.action(job: job, pick: pick, loaded: loaded, inUse: inUse)
        let label = test.map { $0.needsRetest ? "Retest needed" : ModelTest.tests($0) } ?? "Run test"
        let symbol = job.writesCode ? "chevron.left.forwardslash.chevron.right" : job == .pages ? "photo" : job == .search ? "magnifyingglass" : "doc"
        return HStack(spacing: 12) {
            Button { page.selected = item.path } label: {
                HStack {
                    if loaded || inUse { Circle().fill(Brand.fitGood).frame(width: 6,height: 6) }
                    Text(displayName(item)).lineLimit(1).truncationMode(.middle)
                }
            }.buttonStyle(.plain).frame(maxWidth: .infinity,alignment: .leading)
            Text(item.precisionLabel).font(.system(size: 12, design: .monospaced)).lineLimit(1).frame(width: 80,alignment: .leading)
            Label(job.workspaceLabel,systemImage: symbol).frame(width: 102,alignment: .leading)
            Text(ModelsWords.gb(item.bytes)).frame(width: 72,alignment: .trailing)
            Group {
                if job.writesCode {
                    Button(label) { testing = item }.buttonStyle(.link)
                        .disabled(page.testing != nil || model.modelBusy != nil || model.runWorking || !item.startable || !pick.isSelectable)
                } else { Text("—") }
            }.frame(width: 112,alignment: .leading)
            actionButton(action,item: item,job: job).frame(width: 120,alignment: .trailing)
        }.font(.system(size: 12)).padding(.horizontal,16).frame(height: 44)
            .contentShape(Rectangle()).contextMenu { Button("Model details") { page.selected = item.path } }
    }

    func displayName(_ item: LocalModel) -> String {
        let quant = item.quantization
        guard !quant.isEmpty, let range = item.name.range(of: quant, options: [.caseInsensitive, .backwards]) else { return item.name }
        let trimmed = item.name[..<range.lowerBound].trimmingCharacters(in: CharacterSet(charactersIn: "-_. "))
        return trimmed.isEmpty ? item.name : trimmed
    }

    /// "unsloth · qwen3moe · 30.5B" or "Mason download · embedding".
    func secondLine(_ item: LocalModel, declared: DeclaredAbilities?) -> String {
        if item.role == .draft { return "Draft model · needs a matching main model" }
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
            QuietButton(title: "Details") { page.selected = item.path }
        case RuntimeGate.updateAndLoad:
            QuietButton(title: action) { model.updateRuntimeAndLoad(item) }.disabled(model.modelBusy != nil)
        case "Why?":
            Button(action) { why = LibraryJobs.why(model.fileDeclarations[item.path], role: item.role) }.buttonStyle(.link).font(.system(size: 12))
        case "Use for pages":
            QuietButton(title: action) { model.useForPages(item) }.disabled(model.modelBusy != nil)
        case "Use for search":
            Button(action) { page.selected = item.path }.buttonStyle(.link).font(.system(size: 12))
        default:
            if case .ownRuntimeTooOld = model.pickState(item) {
                Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(.link).font(.system(size: 12))
            } else {
                QuietButton(title: "Load") { model.prepareModel(item) }.disabled(model.modelBusy != nil)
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
                Text(job == .notForMason ? LibraryJobs.why(declared, role: item.role) : AbilityTable.sentence(record)).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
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
        // The projector it starts with, beside it or one folder up (run-fixes.md §4).
        if let projector = item.projector {
            list.append((projector.lastPathComponent, ModelMemory.size(projector)))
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
                QuietButton(title: "Why?") { why(LibraryJobs.why(declared, role: item.role)) }
            } else if loaded {
                QuietButton(title: ModelsWords.unload) { model.stopServer() }.disabled(model.modelBusy != nil)
            } else if case .needsRuntime = model.pickState(item) {
                AccentButton(title: RuntimeGate.updateAndLoad) { model.updateRuntimeAndLoad(item) }.disabled(model.modelBusy != nil)
            } else if job == .pages {
                AccentButton(title: "Use for pages") { model.useForPages(item) }.disabled(model.modelBusy != nil)
            } else if job == .codeAndPages {
                AccentButton(title: "Set up for code") { model.prepareModel(item) }.disabled(model.modelBusy != nil)
                QuietButton(title: "Use for pages") { model.useForPages(item) }.disabled(model.modelBusy != nil)
            } else if item.startable {
                AccentButton(title: "Set up for code") { model.prepareModel(item) }.disabled(model.modelBusy != nil || !model.pickState(item).isSelectable)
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
