import AppKit
import Foundation
import MasonCore

// The Models page's state and actions (docs/design/models-page.md). The engine decisions are in MasonCore's
// ModelsPage.swift and ModelTest.swift; this file holds what the page remembers while it is open and starts the work.

enum ModelsTab: String, CaseIterable, Identifiable {
    case inUse = "In use", picks = "Picks for this PC", library = "Library", discover = "Discover", engines = "Engines"
    var id: String { rawValue }
}

/// A coding test that is running: which model and what it is doing.
struct RunningTest: Equatable {
    let path: String
    var step: String
}

/// A download that finished: `Ready · Use` for a minute, then it is only in the Library.
struct FinishedDownload: Equatable {
    let name: String
    let path: String
    let at: Date
}

final class ModelsPage: ObservableObject {
    @Published var tab: ModelsTab = .inUse
    // In use
    @Published var speed: SpeedReading?
    @Published var measuring = false
    @Published var context: Int?
    @Published var allLayers = true
    @Published var thinking = "On"
    // Picks
    @Published var candidates: [PickCandidate] = []
    @Published var picksBusy: String?
    @Published var picksRead = false
    @Published var testing: RunningTest?
    // Library
    @Published var filter: LibraryFilter = .all
    @Published var filterText = ""
    @Published var selected: String?
    @Published var lastScan: Date?
    @Published var added = 0
    @Published var removed = 0
    var knownPaths: Set<String>?
    // Discover
    @Published var discoverJob = "Any"
    @Published var includeProjector = true
    @Published var finished: FinishedDownload?
    var downloadTask: Task<Void, Never>?
    // Engines
    @Published var connections: [ConnectionRow] = []
    @Published var connectionsRead = false
    @Published var runtimeBuild: String?

    var testTask: Task<Void, Never>?
}

extension AppModel {
    // MARK: what the page shows

    /// The library rows: every file but companion files, with its job.
    var libraryRows: [(model: LocalModel, job: LibraryJob)] {
        localModels.compactMap { item in LibraryJobs.job(item, declared: fileDeclarations[item.path]).map { (model: item, job: $0) } }
    }

    /// The model file in use, when Mason started it.
    var loadedFile: LocalModel? { server?.model }

    /// Graphics memory models can use here. A Mac shares its memory: this is the share Mason keeps for a model.
    var graphicsBytes: Int64 { MemoryFit.budgetBytes }
    var memoryBytes: Int64 { Int64(ProcessInfo.processInfo.physicalMemory) }

    /// Measured speeds of files here, for "about <n> tok/s".
    var measuredSpeeds: [(bytes: Int64, tokensPerSecond: Double)] {
        let records = ModelRecords.load(home: dataHome).models
        var speeds: [(bytes: Int64, tokensPerSecond: Double)] = []
        for item in localModels {
            if let test = records[ModelRecords.key(file: item.path)]?.jobs.test, test.tokensPerSecond > 0 { speeds.append((bytes: item.bytes, tokensPerSecond: test.tokensPerSecond)) }
        }
        return speeds
    }

    /// The fit of a library file at 16k context, as the Fits column says it.
    func libraryFit(_ item: LocalModel) -> FitState? {
        guard item.startable else { return item.role == .embeddings || item.role == .reranker ? .likelyFits : nil }
        let profile = memoryProfiles[item.path] ?? ModelMemory.read(item)
        return ModelMemory.assess(profile, memory: MemoryReading.unified(), context: 16384).state
    }

    // MARK: In use

    /// Test speed: one short reply on the model in use, timed.
    func testSpeed() {
        guard let endpoint, let client = try? OpenAIClient(endpoint), !modelsPage.measuring else { return }
        modelsPage.measuring = true
        Task {
            do { self.modelsPage.speed = try await ModelSpeed.measure(client) } catch { self.notice = self.describe(error) }
            self.modelsPage.measuring = false
        }
    }

    /// Reload with changes: the model in use again with the context, layers and thinking chosen on the card.
    func reloadWithChanges() {
        guard let running = server else { return }
        let page = modelsPage
        start(running.model, context: page.context ?? running.context, cpuOnly: !page.allLayers, thinking: page.thinking != "Off")
    }

    // MARK: the coding test

    /// Runs Mason's coding test on a library model. A model that is not loaded is loaded first; the one in use stays
    /// in use afterwards.
    func runCodingTest(_ item: LocalModel) {
        guard modelsPage.testing == nil else { return }
        modelsPage.testing = RunningTest(path: item.path, step: "Loading \(item.name)")
        let home = dataHome
        modelsPage.testTask = Task {
            if self.server?.model.path != item.path {
                self.start(item)
                while self.startingPath != nil || self.modelBusy != nil {
                    if Task.isCancelled { self.modelsPage.testing = nil; return }
                    try? await Task.sleep(nanoseconds: 300_000_000)
                }
            }
            guard self.server?.model.path == item.path, let endpoint = self.endpoint, let client = try? OpenAIClient(endpoint) else {
                self.modelsPage.testing = nil
                return
            }
            do {
                _ = try await ModelTest.run(model: client, key: ModelRecords.key(file: item.path), name: item.name, home: home) { step in
                    Task { @MainActor in self.modelsPage.testing?.step = step.text }
                }
            } catch is CancellationError {
            } catch { self.notice = "The coding test did not finish. \(self.describe(error))" }
            self.modelsPage.testing = nil
            self.objectWillChange.send()
        }
    }

    func cancelCodingTest() { modelsPage.testTask?.cancel() }

    // MARK: Picks

    /// The three picks for this computer, from the candidates read; the user's own family record moves Balanced.
    var picks: [ModelPick] {
        let families = ModelPicks.familyRecords(localModels, records: ModelRecords.load(home: dataHome).models)
        return ModelPicks.choose(modelsPage.candidates, graphics: graphicsBytes, memory: memoryBytes, families: families)
    }

    /// Reads Mason's picks from Hugging Face (or the copy read within a day); Look again reads them live again.
    func loadPicks(force: Bool = false) {
        guard force || !modelsPage.picksRead, modelsPage.picksBusy == nil else { return }
        modelsPage.picksBusy = "Reading Mason's picks on Hugging Face"
        let home = dataHome
        Task {
            let read = await ModelPicks.read(home: home, force: force) { text in Task { @MainActor in self.modelsPage.picksBusy = text } }
            self.modelsPage.candidates = read
            self.modelsPage.picksRead = true
            self.modelsPage.picksBusy = nil
        }
    }

    /// The local file of a pick, when it is already here.
    func localFile(for build: HubBuild) -> LocalModel? {
        let name = URL(fileURLWithPath: build.file).lastPathComponent
        return localModels.first { URL(fileURLWithPath: $0.path).lastPathComponent == name }
    }

    /// A pick's button: use the file already here, or download it (and its picture reader) and, for the recommended
    /// pick, start it.
    func takePick(_ pick: ModelPick) {
        if let local = localFile(for: pick.build) { start(local); return }
        guard let candidate = modelsPage.candidates.first(where: { $0.id == pick.repository }) else { return }
        downloadModel(pick.build, from: candidate.repository, projector: nil, startAfter: pick.kind == .balanced)
    }

    // MARK: Library

    /// Look again: scans the folders and says what changed since the last look.
    func lookAgain() {
        Task { await refreshModels() }
    }

    /// Called after every scan: when it was and what changed.
    func noteScan() {
        let paths = Set(localModels.map(\.path))
        if let known = modelsPage.knownPaths {
            modelsPage.added = paths.subtracting(known).count
            modelsPage.removed = known.subtracting(paths).count
        }
        modelsPage.knownPaths = paths
        modelsPage.lastScan = Date()
    }

    /// Add a folder or drive…: its model files are listed where they are, never copied.
    func addLibraryFolder() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false; panel.canChooseDirectories = true; panel.allowsMultipleSelection = false
        panel.prompt = "Add"
        panel.message = "Choose a folder or drive with model files. Mason lists them where they are and never copies them."
        guard panel.runModal() == .OK, let url = panel.url else { return }
        LibraryPlaces.add(url.path, home: dataHome)
        lookAgain()
    }

    /// Remove from library: the file stays where it is; Mason stops listing it.
    func removeFromLibrary(_ item: LocalModel) {
        LibraryPlaces.hide(item.path, home: dataHome)
        if modelsPage.selected == item.path { modelsPage.selected = nil }
        lookAgain()
    }

    /// Use for pages: a model that reads pictures looks at pages while the model in use writes code. A model that
    /// is running answers at its own address; one that is only a file is loaded first.
    func useForPages(_ item: LocalModel) {
        if let running = server, running.model.path == item.path {
            var roles = Roles.load(home: dataHome)
            roles.visual = running.endpoint
            do { try Roles.save(roles, home: dataHome); notice = "\(item.name) looks at pages now." } catch { notice = describe(error) }
            objectWillChange.send()
        } else {
            start(item)
        }
    }

    // MARK: Discover and downloads

    /// Downloads a file, with its picture reader first when asked, and verifies each against its published hash.
    /// The header chip and the downloads strip follow it; when it is done it reads `Ready · Use` for a minute.
    func downloadModel(_ build: HubBuild, from repository: HubRepository, projector: HubBuild?, startAfter: Bool = false) {
        guard download == nil else { return }
        let name = ModelPicks.name(repository.id) + (build.quant.isEmpty ? "" : " " + build.quant)
        let total = build.bytes + (projector?.bytes ?? 0)
        let started = Date()
        download = DownloadState(title: name, fraction: 0, detail: ModelsWords.downloadLine(done: 0, total: total, bytesPerSecond: nil))
        modelsPage.downloadTask = Task {
            do {
                var before: Int64 = 0
                for file in [projector, build].compactMap({ $0 }) {
                    let offset = before
                    _ = try await Hub.download(file, from: repository) { [weak self] done, _ in
                        Task { @MainActor in
                            let all = offset + done, seconds = Date().timeIntervalSince(started)
                            self?.download = DownloadState(title: name, fraction: total > 0 ? Double(all) / Double(total) : 0,
                                                           detail: ModelsWords.downloadLine(done: all, total: total, bytesPerSecond: seconds > 1 ? Double(all) / seconds : nil))
                        }
                    }
                    before += file.bytes
                }
                self.download = nil
                await self.refreshModels()
                if let item = self.localFile(for: build) {
                    self.modelsPage.finished = FinishedDownload(name: name, path: item.path, at: Date())
                    if startAfter, item.startable { self.start(item) }
                }
            } catch is CancellationError { self.download = nil }
            catch { self.download = nil; self.notice = "The download did not finish. \(self.describe(error))" }
            self.modelsPage.downloadTask = nil
        }
    }

    func cancelDownload() {
        if let task = modelsPage.downloadTask { task.cancel() } else { cancelModelWork() }
    }

    // MARK: Engines

    func readConnections() {
        let home = dataHome
        Task {
            self.modelsPage.connections = await ConnectionRow.read(added: Connections.load(home: home))
            self.modelsPage.connectionsRead = true
        }
    }

    /// Add a server…: an address on this computer.
    func addServer(_ text: String) {
        do { try Connections.add(text, home: dataHome); readConnections() } catch { notice = describe(error) }
    }

    /// Use for code: the first model a connection serves becomes the one in use.
    func useConnection(_ row: ConnectionRow) {
        guard let first = row.models.first else { return }
        use(ModelEndpoint(url: "http://" + row.address + "/", model: first), name: first)
    }

    /// Open log: the running model's log, else the newest one Mason kept.
    func openModelLog() {
        let folder = DataHome.url.appendingPathComponent("model-servers")
        let newest = ((try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.contentModificationDateKey])) ?? [])
            .filter { $0.pathExtension == "log" }
            .max { ((try? $0.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate ?? .distantPast) < ((try? $1.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate ?? .distantPast) }
        if let log = server?.log ?? newest { NSWorkspace.shared.open(log) } else { notice = "No model has written a log yet." }
    }
}
