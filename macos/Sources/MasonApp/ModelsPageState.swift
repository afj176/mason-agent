import AppKit
import Foundation
import MasonCore

// The Models page's state and actions (docs/design/models-page.md). The engine decisions are in MasonCore's
// ModelsPage.swift and ModelTest.swift; this file holds what the page remembers while it is open and starts the work.

enum ModelsTab: String, CaseIterable, Identifiable {
    case inUse = "In use", picks = "Picks for this Mac", library = "Library", discover = "Discover", engines = "Engines"
    var id: String { rawValue }
}

/// A coding test that is running: which model and what it is doing.
struct RunningTest: Equatable {
    let path: String
    var step: String
}

/// A download that is paused or was stopped by quitting: its bytes wait beside the target for Resume or Cancel.
struct PausedDownload: Equatable, Identifiable {
    let download: PartialDownload
    let target: URL
    /// Bytes here for the whole build (all parts of a split one).
    let received: Int64
    var id: String { target.path }
    var total: Int64 { download.build.bytes }
    var fraction: Double { total > 0 ? Double(received) / Double(total) : 0 }
}

/// What the running download is, so Pause can resume the same files (picture reader first) and Cancel can delete them.
struct RunningDownload {
    let build: HubBuild
    let repository: HubRepository
    let projector: HubBuild?
    var name: String { ModelPicks.name(repository.id) + (build.variant.isEmpty ? "" : " " + build.variant) }
    var total: Int64 { build.bytes + (projector?.bytes ?? 0) }
    var targets: [URL] { [projector, build].compactMap { $0 }.flatMap(\.files).map { PartialDownloads.target($0.file, repository: repository.id) } }
    /// True for this file of this repository.
    func holds(_ file: HubBuild, of repository: String) -> Bool { self.repository.id == repository && build.file == file.file }
}

/// A download that stopped on an error: "Needs attention" with Retry and Cancel. Its bytes stay for Retry.
struct FailedDownload: Identifiable {
    let download: RunningDownload
    let problem: String
    let received: Int64
    var id: String { download.repository.id + "/" + download.build.file }
}

/// A download that finished: `Ready · Use` for a minute, then it is only in the Library.
struct FinishedDownload: Equatable {
    let name: String
    let path: String
    let at: Date
}

final class ModelsPage: ObservableObject {
    @Published var setupPath: String?
    @Published var rememberSetup = true
    @Published var draftCache: CachePlan?
    @Published var draftContext: Int?
    @Published var draftGPU: Bool?
    @Published var draftThinking: ModelThinking?
    @Published var review: RunningDownload?
    @Published var tab: ModelsTab = .inUse
    // In use
    @Published var speed: SpeedReading?
    @Published var measuring = false
    @Published var context: Int?
    @Published var allLayers = true
    /// The Thinking select; nil until the user changes it, then the card reads the mode saved for the model.
    @Published var thinking: ModelThinking?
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
    @Published var paused: [PausedDownload] = []
    @Published var failed: [FailedDownload] = []
    /// The Downloads list under the header's Downloads button.
    @Published var downloadsShown = false
    var downloadTask: Task<Void, Never>?
    var running: RunningDownload?
    /// The download paused last in this session, so Resume brings back its picture reader and start-after too.
    var lastPaused: RunningDownload?
    /// Set before the running download is stopped: Pause keeps its bytes, Cancel deletes them.
    var stopKeeps = true
    // Engines
    @Published var connections: [ConnectionRow] = []
    @Published var connectionsRead = false
    @Published var runtimeBuild: String?

    var testTask: Task<Void, Never>?
}

extension AppModel {
    // MARK: what the page shows

    func prepareModel(_ item: LocalModel) {
        modelsPage.selected = nil
        let page = modelsPage
        if page.setupPath != item.path {
            page.draftCache = nil
            page.draftContext = nil
            page.draftGPU = nil
            page.draftThinking = nil
        }
        page.setupPath = item.path == server?.model.path ? nil : item.path
        page.tab = .inUse
    }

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
        // Thinking is saved for the model when it starts. Off is a server setting; the others switch per request.
        start(running.model, context: page.context ?? running.context, cpuOnly: !page.allLayers, thinking: page.thinking, cache: running.cache)
    }

    // MARK: the coding test

    /// Runs Mason's coding test on a library model. A model that is not loaded is loaded first; the one in use stays
    /// in use afterwards.
    func runCodingTest(_ item: LocalModel) {
        guard modelsPage.testing == nil, !runWorking, modelBusy == nil, item.startable,
              LibraryJobs.job(item, declared: fileDeclarations[item.path])?.writesCode == true else { return }
        modelsPage.testing = RunningTest(path: item.path, step: "Loading \(item.name)")
        let home = dataHome
        modelsPage.testTask = Task {
            if self.server?.model.path != item.path || self.server?.isRunning != true || self.server?.endpoint.url != self.endpoint?.url {
                self.start(item)
                while self.startingPath != nil || self.modelBusy != nil {
                    if Task.isCancelled { self.modelsPage.testing = nil; return }
                    try? await Task.sleep(nanoseconds: 300_000_000)
                }
            }
            guard !Task.isCancelled, let server = self.server, server.isRunning, server.model.path == item.path,
                  server.endpoint.url == self.endpoint?.url, !server.endpoint.isRemote,
                  let client = try? OpenAIClient(server.endpoint) else {
                if !Task.isCancelled { self.notice = "Could not start the selected local model. No test result was saved." }
                self.modelsPage.testing = nil
                return
            }
            do {
                let report = try await ModelTest.run(model: client, key: ModelRecords.key(file: item.path), name: item.name, home: home) { step in
                    Task { @MainActor in self.modelsPage.testing?.step = step.text }
                }
                self.notice = "Coding test · " + ModelTest.tests(report) + " · " + ModelTest.tools(report)
                    + (report.failedScenarios.isEmpty ? "" : " · Failed: " + report.failedScenarios.joined(separator: ", "))
            } catch is CancellationError {
            } catch { self.notice = "The coding test did not finish. \(self.describe(error))" }
            self.modelsPage.testing = nil
            self.objectWillChange.send()
        }
    }

    func cancelCodingTest() { modelsPage.testTask?.cancel() }

    // MARK: Picks

    /// Rank all models against a single memory reading.
    func picks(budget: Int64) -> [ModelPick] {
        let families = ModelPicks.familyRecords(localModels, records: ModelRecords.load(home: dataHome).models)
        return ModelPicks.choose(modelsPage.candidates, graphics: budget, memory: memoryBytes, families: families)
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
        return localModels.first { URL(fileURLWithPath: $0.path).lastPathComponent == name && $0.role != .draft }
    }

    /// Review either a local setup or a download, including the picture reader.
    func takePick(_ pick: ModelPick) {
        if let local = localFile(for: pick.build) { prepareModel(local); return }
        guard let candidate = modelsPage.candidates.first(where: { $0.id == pick.repository }) else { return }
        // A repository tagged image-text-to-text brings its projector along (run-fixes.md §4).
        modelsPage.review = RunningDownload(build: pick.build, repository: candidate.repository, projector: pick.projector)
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
    /// A paused download of the same file continues where it stopped.
    func downloadModel(_ build: HubBuild, from repository: HubRepository, projector: HubBuild?) {
        guard download == nil else { return }
        let files = [projector, build].compactMap { $0 }
        let started = Date()
        let running = RunningDownload(build: build, repository: repository, projector: projector)
        let name = running.name, total = running.total
        modelsPage.running = running
        modelsPage.stopKeeps = true
        modelsPage.failed.removeAll { $0.download.holds(build, of: repository.id) }
        // What was already here before this start does not count toward the speed.
        let already = files.reduce(Int64(0)) { $0 + PartialDownloads.received($1, repository: repository.id) }
        download = DownloadState(title: name, fraction: total > 0 ? Double(already) / Double(total) : 0, detail: ModelsWords.downloadLine(done: already, total: total, bytesPerSecond: nil))
        refreshPausedDownloads()
        modelsPage.downloadTask = Task {
            do {
                var before: Int64 = 0
                for file in files {
                    let offset = before
                    _ = try await Hub.download(file, from: repository) { [weak self] done, _ in
                        Task { @MainActor in
                            let all = offset + done, seconds = Date().timeIntervalSince(started)
                            self?.download = DownloadState(title: name, fraction: total > 0 ? Double(all) / Double(total) : 0,
                                                           detail: ModelsWords.downloadLine(done: all, total: total, bytesPerSecond: seconds > 1 && all > already ? Double(all - already) / seconds : nil))
                        }
                    }
                    before += file.bytes
                }
                self.download = nil
                await self.refreshModels()
                if let item = self.localFile(for: build) {
                    self.modelsPage.finished = FinishedDownload(name: name, path: item.path, at: Date())
                }
            } catch is CancellationError {
                self.download = nil
                // Cancel deletes the bytes; Pause keeps them for Resume, also after Mason restarts.
                if self.modelsPage.stopKeeps { self.modelsPage.lastPaused = running } else { files.forEach { PartialDownloads.discard($0, repository: repository.id) } }
            } catch {
                // It needs attention: Retry continues from the bytes kept, Cancel deletes them.
                self.download = nil
                let received = files.reduce(Int64(0)) { $0 + PartialDownloads.received($1, repository: repository.id) }
                self.modelsPage.failed.append(FailedDownload(download: running, problem: self.describe(error), received: received))
            }
            self.modelsPage.downloadTask = nil
            self.modelsPage.running = nil
            self.refreshPausedDownloads()
        }
    }

    /// Pause: the download stops and keeps what it has; Resume continues it, also after Mason restarts.
    func pauseDownload() {
        guard let task = modelsPage.downloadTask else { return }
        modelsPage.stopKeeps = true
        task.cancel()
    }

    /// Cancel: the download stops and its bytes are deleted.
    func cancelDownload() {
        if let task = modelsPage.downloadTask { modelsPage.stopKeeps = false; task.cancel() } else { cancelModelWork() }
    }

    /// Resume a paused download. One paused in this session resumes with its picture reader; one left from before
    /// Mason restarted resumes at the revision it began at.
    func resumeDownload(_ paused: PausedDownload) {
        guard download == nil else { return }
        if let last = modelsPage.lastPaused, last.targets.contains(paused.target) {
            modelsPage.lastPaused = nil
            downloadModel(last.build, from: last.repository, projector: last.projector)
        } else {
            downloadModel(paused.download.build, from: paused.download.hubRepository, projector: nil)
        }
    }

    /// Cancel on a paused download: its bytes are deleted.
    func cancelPausedDownload(_ paused: PausedDownload) {
        PartialDownloads.discard(paused.download.build, repository: paused.download.repository)
        if modelsPage.lastPaused?.targets.contains(paused.target) == true { modelsPage.lastPaused = nil }
        refreshPausedDownloads()
    }

    /// Retry on a download that needs attention: it starts again from the bytes kept.
    func retryDownload(_ failed: FailedDownload) {
        guard download == nil else { return }
        let job = failed.download
        downloadModel(job.build, from: job.repository, projector: job.projector)
    }

    /// Cancel on a download that needs attention: its bytes are deleted and it leaves the list.
    func cancelFailedDownload(_ failed: FailedDownload) {
        let job = failed.download
        [job.projector, job.build].compactMap { $0 }.forEach { PartialDownloads.discard($0, repository: job.repository.id) }
        modelsPage.failed.removeAll { $0.id == failed.id }
        refreshPausedDownloads()
    }

    /// Where a file of a repository stands in the downloads, for Discover's file table; nil when it is in none.
    func downloadState(of build: HubBuild, in repository: String) -> DownloadJobState? {
        if let running = modelsPage.running, running.holds(build, of: repository), let download { return .running(fraction: download.fraction) }
        if modelsPage.failed.contains(where: { $0.download.holds(build, of: repository) }) { return .attention }
        if modelsPage.paused.contains(where: { $0.download.repository == repository && $0.download.build.file == build.file }) { return .paused }
        return nil
    }

    /// Reads the paused downloads in Mason's model folder; the one running and those that need attention are not
    /// among them. A finished download whose file is gone from the Library is forgotten.
    func refreshPausedDownloads() {
        var skipped = Set(modelsPage.running?.targets.map(\.path) ?? [])
        for failed in modelsPage.failed { skipped.formUnion(failed.download.targets.map(\.path)) }
        modelsPage.paused = PartialDownloads.list().filter { !skipped.contains($0.target.path) }
            .map { PausedDownload(download: $0.download, target: $0.target, received: $0.received) }
    }

    /// Drops a finished download whose file is no longer in the Library (moved to the Trash, removed, deleted).
    func forgetGoneDownloads() {
        if let finished = modelsPage.finished, !localModels.contains(where: { $0.path == finished.path }) { modelsPage.finished = nil }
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
