import AppKit
import Foundation
import MasonCore

// The Models page's state and actions (docs/design/models-page.md). What the card, the lists and the buttons say is
// decided in MasonCore (ModelCard.swift, ModelRows.swift, ModelsPage.swift); this file holds what the page remembers
// while the app is open and starts the work.

/// The page's four tabs: In use, Discover, Files and Engine.
enum ModelsPlace { case card, discover, files, engine }

/// A download that is paused or was stopped by quitting: its bytes wait beside the target for Resume or Cancel.
struct PausedDownload: Equatable, Identifiable {
    let download: PartialDownload
    let target: URL
    /// Bytes here for the whole build (all parts of a split one).
    let received: Int64
    /// The newer version of a model that is here, which takes its place.
    var coming: ComingUpdate?
    var id: String { target.path }
    var total: Int64 { coming?.total ?? download.build.bytes }
    var fraction: Double { total > 0 ? Double(received) / Double(total) : 0 }
}

/// What the running download is, so Pause can resume the same files (picture reader first) and Cancel can delete them.
struct RunningDownload {
    let build: HubBuild
    let repository: HubRepository
    let projector: HubBuild?
    /// It takes the place of the version that is here, and only what changed is downloaded.
    var coming: ComingUpdate?
    var name: String { ModelPicks.name(repository.id) + (build.variant.isEmpty ? "" : " " + build.variant) }
    var files: [HubBuild] { [projector, build].compactMap { $0 } }
    var total: Int64 { coming?.total ?? files.reduce(0) { $0 + $1.bytes } }
    /// What is here of it already.
    var received: Int64 { coming?.received ?? files.reduce(0) { $0 + PartialDownloads.received($1, repository: repository.id) } }
    /// The files it writes in Mason's folder; an update has its own place beside them.
    var targets: [URL] { coming != nil ? [] : files.flatMap(\.files).map { PartialDownloads.target($0.file, repository: repository.id) } }
    /// Cancel: what came is deleted.
    func discard() {
        if let coming { ModelSwap.discard(coming) } else { files.forEach { PartialDownloads.discard($0, repository: repository.id) } }
    }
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

/// The disk new downloads go to: its free bytes, and the bytes that were still to come at that moment. The two are read
/// together, so what is left stays the same while a download moves.
struct DiskReading: Equatable {
    var free: Int64?
    var coming: Int64 = 0
}

/// A model on Hugging Face shown on the card before it is downloaded.
struct HubPick: Equatable {
    let row: HubRow
    let build: HubBuild
    var repository: HubRepository { row.repository }
    var key: String { HubFile.key(build, in: repository) }
}

final class ModelsPage: ObservableObject {
    @Published var place = ModelsPlace.card

    // The card
    /// The file chosen in the dropdown; nil shows the model in use.
    @Published var selected: String?
    /// The model on Hugging Face picked in the dropdown; nil when the card shows one on this Mac.
    @Published var hubPick: HubPick?
    /// What was read of files on Hugging Face, and the ones that couldn't be read, by HubPick.key.
    @Published var hubFiles: [String: HubFile] = [:]
    @Published var hubFailed: Set<String> = []
    /// Counts the picks, so that picking one that couldn't be read reads it again.
    @Published private(set) var hubAttempt = 0
    /// Settings changed on the card and not loaded yet, per file.
    @Published private(set) var drafts: [String: CardSetup] = [:]
    /// What each file last ran with, or what Mason suggests for it.
    @Published private(set) var remembered: [String: CardSetup] = [:]
    /// How the memory is shared now.
    @Published var memory = CardMemory.now(loaded: [])
    /// The least other programs have held since Mason was installed (LeastUsed); nil while that isn't known.
    @Published var least: Int64? = nil
    /// Earlier starts with the settings on the card, for "Ran here before".
    @Published var history: [String: [FitObservation]] = [:]
    /// Mason's record of each file's starts and runs here, for the coding floor and "Ran here before".
    @Published var records: [String: ModelRecord] = [:]
    /// The name of the graphics.
    @Published var graphics = ""
    @Published var measuring = false
    /// The model Mason started last, read when the files are scanned.
    var last: String?

    // The lists
    @Published var rows: [ModelRow] = []
    var rowsTask: Task<Void, Never>?
    @Published var picking = false
    @Published var query = ""
    @Published var imagesOnly = false
    @Published var hub: [HubRow] = []
    @Published var hubBusy = false
    @Published var hubProblem: String?
    var candidates: [PickCandidate] = []

    // Files
    @Published var folders: [LibraryFolder] = []
    @Published var places = LibraryPlaces()
    @Published var disk = DiskReading()
    /// The chosen row on the left: a folder's path, or "" for All models.
    @Published var folder = ""
    @Published var filterText = ""
    /// The file whose details are open.
    @Published var details: String?
    @Published var lastScan: Date?
    @Published var added = 0
    @Published var removed = 0
    var knownPaths: Set<String>?

    // Downloads
    @Published var paused: [PausedDownload] = []
    @Published var failed: [FailedDownload] = []
    var downloadTask: Task<Void, Never>?
    @Published var running: RunningDownload?
    /// The download paused last in this session, so Resume brings back the file that reads images too.
    var lastPaused: RunningDownload?
    /// Set before the running download is stopped: Pause keeps its bytes, Cancel deletes them.
    var stopKeeps = true

    // Newer versions (ModelUpdateParts.swift)
    let updates = ModelUpdates()
    /// The models that have one, by their path.
    @Published var newer: [String: ModelUpdate] = [:]
    var newerTask: Task<Void, Never>?
    /// The model whose repository is read before its update.
    @Published var asking: String?
    /// Loaded models that were updated since, each with the server that still has the version from before.
    @Published var behind: [String: ObjectIdentifier] = [:]

    // The engine
    @Published var connections: [ConnectionRow] = []
    /// Why the servers and the folders the user added can't be read.
    @Published var unreadConnections: String?
    @Published var unreadPlaces: String?
    @Published var connectionsRead = false
    @Published var connectionsBusy = false
    /// The servers the user added on other computers were asked too, which only the Engine tab does.
    var connectionsAll = false
    @Published var runtimeBuild: String?
    /// The llama-server is one the user chose.
    @Published var ownRuntime = false
    /// When Mason last looked for a newer llama.cpp.
    @Published var engineChecked: Date?
    /// The llama.cpp install that is under way.
    @Published var engineWork: EngineWork?
    /// The Python that runs Transformers models.
    @Published var python: String?
    @Published var pythonRead = false

    func show(_ place: ModelsPlace) { self.place = place; picking = false }

    /// "Show ones that can": the dropdown with only the models that read images.
    func showImageModels() { show(.card); query = ""; imagesOnly = true; picking = true }

    /// Picking in the dropdown only selects.
    func select(_ path: String) { selected = path; hubPick = nil; picking = false; query = ""; imagesOnly = false }

    /// Picking a model on Hugging Face opens it on the card. Nothing is downloaded.
    func open(_ pick: HubPick) { hubPick = pick; hubAttempt += 1; hubFailed.remove(pick.key); picking = false; query = ""; imagesOnly = false }

    /// The card shows the model in use again.
    func showInUse() { selected = nil; hubPick = nil }

    func change(_ path: String, to setup: CardSetup) { drafts[path] = setup }
    func remember(_ path: String, _ setup: CardSetup) { if remembered[path] != setup { remembered[path] = setup } }
    /// A model loaded: the settings on the card are the ones it runs with.
    func loaded(_ path: String, setup: CardSetup) { drafts[path] = nil; remembered[path] = setup }
}

extension AppModel {
    // MARK: the card

    /// The file the card is about: the one picked, else the one loading or in use, else the last one used.
    var cardModel: LocalModel? {
        func file(_ path: String?) -> LocalModel? {
            guard let path, memoryProfiles[path] != nil else { return nil }
            return localModels.first { $0.path == path }
        }
        return file(modelsPage.selected) ?? file(startingAlongside ? nil : startingPath) ?? server?.model ?? file(modelsPage.last)
            ?? localModels.first { memoryProfiles[$0.path] != nil }
    }

    func profile(of item: LocalModel) -> ModelMemoryProfile { memoryProfiles[item.path] ?? ModelMemory.read(item) }

    /// What a model loads with when nothing was changed: what it last ran with, else what fits.
    func rememberedSetup(_ item: LocalModel, alongside: Bool = false) -> CardSetup {
        let stops = alongside ? [item.path] : [item.path, server?.modelPath].compactMap { $0 }
        let memory = CardMemory.now(loaded: loaded.servers.map(\.use)).reading(stopping: stops)
        return CardSetup.chosen(for: item, profile: profile(of: item), memory: memory, preferences: Preferences.load(), home: dataHome)
    }

    /// The settings on the card.
    func cardSetup(_ item: LocalModel) -> CardSetup {
        modelsPage.drafts[item.path] ?? loaded.file(item.path)?.setup ?? modelsPage.remembered[item.path]
            ?? CardSetup(context: min(ContextSizes.codingFloor(), profile(of: item).capacity))
    }

    /// Custom size: the typed size goes on the card, or the reason it can't ("NAME holds up to 1M.").
    func useCustomSize(_ item: LocalModel, card: ModelCard, _ text: String) -> String? {
        let asked = card.custom(text)
        guard let setup = asked.setup else { return asked.problem ?? ContextSizes.howToType }
        modelsPage.change(item.path, to: setup)
        return nil
    }

    func changeSetup(_ item: LocalModel, _ change: (inout CardSetup) -> Void) {
        var setup = cardSetup(item)
        change(&setup)
        modelsPage.change(item.path, to: setup)
    }

    private func historyKey(_ item: LocalModel, _ setup: CardSetup) -> String { "\(item.path)|\(setup.cpu)|\(setup.cache.kv)|\(setup.cache.layers)" }

    func card(_ item: LocalModel) -> ModelCard {
        let setup = cardSetup(item)
        // The model's own profile: the card works out what packing the conversation changes.
        var own = self.profile(of: item)
        own.observations = modelsPage.history[historyKey(item, setup)] ?? []
        let inUse: (name: String, path: String?)? = endpoint == nil ? nil : (name: modelName, path: server?.modelPath)
        var card = ModelCard(name: item.displayName, path: item.path, setup: setup, running: loaded.file(item.path)?.setup, inUse: inUse,
                             loading: startingPath == item.path, memory: modelsPage.memory, profile: own,
                             record: modelsPage.records[item.path], graphics: modelsPage.graphics, packs: !item.transformers)
        card.open = openMemory(stopping: [item.path])
        if !item.transformers {
            card.build = Discover.buildName(item)
            card.sibling = buildInUse(beside: item, family: Discover.family(item, among: discoverKnown))
        }
        return card
    }

    /// The memory with nothing else open, once the model in use and those at `paths` have made room; nil when that gives back
    /// too little to speak of.
    private func openMemory(stopping paths: [String]) -> CardMemory? {
        let stopping = paths + [server?.modelPath].compactMap { $0 }
        return LeastUsed.open(modelsPage.memory, stopping: stopping, least: modelsPage.least)
    }
    /// The build in use, when it is another one of this very model; else empty.
    private func buildInUse(beside item: LocalModel, family: DiscoverModel?) -> String {
        guard let used = server?.model, used.path != item.path else { return "" }
        return Discover.siblings(item, family: family, files: [used]).isEmpty ? "" : Discover.buildName(used)
    }

    /// What the card needs from files: the settings remembered for the model, and earlier starts with these settings.
    func readCard(_ item: LocalModel) async {
        if loaded.file(item.path) == nil { modelsPage.remember(item.path, rememberedSetup(item)) }
        let setup = cardSetup(item), key = historyKey(item, setup), runtime = runtimePath, home = dataHome
        let rows = await Task.detached {
            FitObservation.read(FitObservation.file(item, runtime: runtime, cpu: setup.cpu, cache: setup.cache, home: home))
        }.value
        if modelsPage.history[key] != rows { modelsPage.history[key] = rows }
        let record = await Task.detached { ModelRecords.record(ModelRecords.key(file: item.path), home: home) }.value
        if modelsPage.records[item.path] != record { modelsPage.records[item.path] = record }
    }

    /// Has the engine work out what the model needs at the sizes on the card, one at a time in the background
    /// (ModelNeeds). The card shows the estimate from the file's header until a figure arrives.
    func measureNeeds(_ item: LocalModel) async {
        guard !item.transformers, let runtime = runtimePath, ModelNeeds.tool(beside: runtime) != nil else { return }
        let home = dataHome
        var failed: Set<String> = []
        // A model that is loading comes first; the card asks again when it has loaded.
        while !Task.isCancelled, startingPath == nil, let next = card(item).nextNeed(failed: failed) {
            if ModelNeeds.failed(item, runtime: runtime, name: next.name) { failed.insert(next.name); continue }
            _ = await ModelNeeds.measure(item, runtime: runtime, name: next.name, tokens: next.tokens, home: home)
            let needs = await Task.detached { ModelNeeds.known(item, runtime: runtime, home: home) }.value
            guard !Task.isCancelled else { return }
            guard needs[next.name]?[next.tokens] != nil else { failed.insert(next.name); continue }
            var profile = self.profile(of: item)
            profile.needs = needs
            memoryProfiles[item.path] = profile
            // With nothing changed on the card, the size Mason picks follows the better figure.
            if loaded.file(item.path) == nil { modelsPage.remember(item.path, rememberedSetup(item)) }
            refreshRows()
        }
    }

    /// Then the other models here, at a few sizes each, so a list says what the card would say. One at a time, after the model
    /// on the card and never beside a load.
    func measureFiles() async {
        guard let runtime = runtimePath, ModelNeeds.tool(beside: runtime) != nil else { return }
        let home = dataHome
        for item in localModels where item.startable && !item.transformers {
            guard !Task.isCancelled, startingPath == nil else { return }
            // One whose header isn't read yet waits for the next time.
            guard let read = memoryProfiles[item.path], let needs = await ModelNeeds.measureFew(item, profile: read, runtime: runtime, home: home) else { continue }
            guard runtime == runtimePath, var profile = memoryProfiles[item.path] else { return }
            profile.needs = needs
            memoryProfiles[item.path] = profile
            refreshRows()
        }
    }

    // MARK: a model on Hugging Face

    /// Opens a result of the search on the card; the file on this Mac when it is already here.
    func openHub(_ row: HubRow) {
        guard let build = row.build else { return }
        if let here = localFile(for: build), memoryProfiles[here.path] != nil { modelsPage.select(here.path) }
        else { modelsPage.open(HubPick(row: row, build: build)) }
    }

    /// The model a repository on the card belongs to: as Discover read it, else by itself.
    func hubFamily(_ pick: HubPick) -> DiscoverModel {
        if let known = Discover.family(pick.repository.id, among: discoverKnown) { return known }
        let declared = pick.repository.declared
        var alone = DiscoverModel(pick.repository.id)
        alone.architecture = declared?.architecture ?? ""
        alone.parameters = declared?.parameters ?? 0
        alone.context = declared?.contextTrain
        alone.build = Discover.whole(pick.repository, alone.parameters)
        return alone
    }

    /// Reads the header of the file picked, once while Mason is open, then what its engine makes of it.
    func readHub(_ pick: HubPick) async {
        let page = modelsPage
        if page.hubFiles[pick.key] == nil {
            if let file = readBeside(pick) { page.hubFiles[pick.key] = file } else {
                do {
                    let file = try await HubFile.read(pick.build, in: pick.repository)
                    page.hubFiles[pick.key] = file
                } catch {
                    if !Task.isCancelled { page.hubFailed.insert(pick.key) }
                }
            }
        }
        guard !Task.isCancelled else { return }
        await learnShapes([hubFamily(pick)], most: 1, every: true)
    }
    /// The header Mason read to work out what fits says the same of every build beside it, so it isn't read again for each.
    private func readBeside(_ pick: HubPick) -> HubFile? {
        guard let profile = discover.reader.known(hubFamily(pick), pick.build) else { return nil }
        let builds = [pick.build] + Discover.runnable(pick.repository)
        guard var file = builds.lazy.compactMap({ HubFile.kept($0, in: pick.repository) }).first else { return nil }
        file.profile = profile
        file.bytes = pick.build.bytes
        return file
    }

    /// The card of a model on Hugging Face, once its file has been read.
    func hubCard(_ pick: HubPick) -> ModelCard? {
        let page = modelsPage, family = hubFamily(pick)
        // What Discover says of this build, so the two never differ; before that what its own header says.
        guard let profile = discover.reader.known(family, pick.build) ?? page.hubFiles[pick.key]?.profile else { return nil }
        let stops: [String] = [server?.modelPath].compactMap { $0 }
        let setup: CardSetup = page.drafts[pick.key] ?? CardSetup.placed(profile, memory: page.memory.reading(stopping: stops))
        let inUse: (name: String, path: String?)? = endpoint == nil ? nil : (name: modelName, path: server?.modelPath)
        var card = ModelCard(name: ModelPicks.name(pick.repository.id), path: pick.key, setup: setup, running: nil, inUse: inUse,
                             memory: page.memory, profile: profile, graphics: page.graphics, repository: pick.repository.id)
        card.open = openMemory(stopping: [])
        card.build = Discover.buildName(pick.build)
        card.sibling = buildInUse(of: family, named: card.name)
        return card
    }
    /// The build in use, when it is one of this model on Hugging Face; else empty.
    private func buildInUse(of family: DiscoverModel, named name: String) -> String {
        guard let used = server?.model, !used.transformers else { return "" }
        let same = used.displayName.caseInsensitiveCompare(name) == .orderedSame || Discover.isFile(family, used)
        return same ? Discover.buildName(used) : ""
    }

    /// The download is in the library: the card shows the file on this Mac, at the size chosen before.
    func showDownloaded() {
        let page = modelsPage
        guard let pick = page.hubPick, let here = localFile(for: pick.build), memoryProfiles[here.path] != nil else { return }
        if let setup = page.drafts[pick.key] { page.change(here.path, to: setup) }
        page.selected = here.path
        page.hubPick = nil
    }

    /// A button under the card.
    func press(_ action: CardAction, _ item: LocalModel) {
        switch action {
        case .load, .switchTo: start(item, setup: cardSetup(item))
        case .loadAlongside: start(item, setup: cardSetup(item), alongside: true)
        // A loaded model that is not in use is loaded again beside the one that is.
        case .reload: start(item, setup: cardSetup(item), alongside: server?.modelPath != item.path)
        case .use: pick(item)
        case .testSpeed: testSpeed()
        case .unload: unload(item.path)
        case .keep: modelsPage.showInUse()
        }
    }

    /// Test speed: one short reply on the model in use, timed. The speed goes on the model's record, so the card, the
    /// Files table and Discover still say it after a restart.
    func testSpeed() {
        guard let endpoint, let client = try? OpenAIClient(endpoint), !modelsPage.measuring else { return }
        let path = server?.modelPath, home = dataHome
        modelsPage.measuring = true
        Task {
            do {
                let rate = try await ModelSpeed.measure(client).tokensPerSecond
                if rate == nil { self.notice = ModelSpeed.unsaid }
                let record = await Task.detached { () -> ModelRecord? in
                    let key = ModelRecords.key(for: client, home: home)
                    ModelRecords.recordSpeed(key: key, name: client.name, tokensPerSecond: rate, home: home)
                    return ModelRecords.record(key, home: home)
                }.value
                if let path, let record { self.modelsPage.records[path] = record }
                self.refreshRows()
                await self.readDiscoverRecords()
            } catch { self.notice = ModelSpeed.failed }
            self.modelsPage.measuring = false
        }
    }

    // MARK: the lists

    /// Reads the memory and builds every row again, off the main thread. A reading that moved by little changes nothing in view.
    func refreshRows() {
        let page = modelsPage, uses = loaded.servers.map(\.use), home = dataHome
        LeastUsed.learn(home: home)
        let least = LeastUsed.read(home: home)
        if page.least != least { page.least = least }
        var memory = CardMemory.now(loaded: uses)
        // While a model loads its memory is neither measured nor another app's.
        if startingPath != nil { memory.others = page.memory.others; memory.systemOthers = page.memory.systemOthers }
        memory = CardMemory.steady(page.memory, memory)
        if page.memory != memory { page.memory = memory }
        let models = localModels.filter { $0.role != .projector }, declared = fileDeclarations, profiles = memoryProfiles, inUse = server?.modelPath, shared = memory
        page.rowsTask?.cancel()
        page.rowsTask = Task {
            let rows = await Task.detached { ModelRow.list(models, declared: declared, profiles: profiles, memory: shared, inUse: inUse, home: home) }.value
            if !Task.isCancelled, page.rows != rows { page.rows = rows }
        }
    }

    /// Keeps the numbers current while a list or the page is open.
    func followMemory() async {
        while !Task.isCancelled {
            refreshRows()
            refreshDisk()
            try? await Task.sleep(nanoseconds: 5_000_000_000)
        }
    }

    func file(_ row: ModelRow) -> LocalModel? { localModels.first { $0.path == row.path } }

    /// What a model may use once the one in use stops.
    var graphicsBytes: Int64 { modelsPage.memory.free(stopping: [server?.modelPath].compactMap { $0 }) }
    var memoryBytes: Int64 { modelsPage.memory.physical }

    /// "On Hugging Face" in the dropdown: Mason's picks for this Mac, or what a search finds.
    func findOnHub() async {
        let page = modelsPage, text = page.query.trimmingCharacters(in: .whitespacesAndNewlines), home = dataHome
        page.hubProblem = nil
        if text.count >= 2 {
            try? await Task.sleep(nanoseconds: 400_000_000)
            guard !Task.isCancelled else { return }
        }
        page.hubBusy = true
        var rows: [HubRow] = []
        var problem: String?
        if text.count >= 2 {
            do {
                let found = try await HubRow.search(text)
                rows = found.map { HubRow($0, asked: text, graphics: graphicsBytes, memory: memoryBytes) }
                if rows.isEmpty { problem = "Nothing on Hugging Face matches that." }
            } catch { problem = "Hugging Face didn't answer. Check your connection." }
        } else {
            if page.candidates.isEmpty { page.candidates = await ModelPicks.read(home: home) }
            let families = ModelPicks.familyRecords(localModels, records: ModelRecords.load(home: home).models)
            let picks = ModelPicks.choose(page.candidates, graphics: graphicsBytes, memory: memoryBytes, families: families)
            for pick in picks.prefix(8) {
                guard let candidate = page.candidates.first(where: { $0.id == pick.repository }) else { continue }
                rows.append(HubRow(candidate.repository, best: rows.isEmpty, graphics: graphicsBytes, memory: memoryBytes))
            }
            if rows.isEmpty { problem = ModelPicks.emptyMessage(page.candidates) }
        }
        guard !Task.isCancelled else { return }
        page.hub = rows
        page.hubProblem = problem
        page.hubBusy = false
    }

    /// The local file of a build, when it is already here.
    func localFile(for build: HubBuild) -> LocalModel? {
        let name = URL(fileURLWithPath: build.file).lastPathComponent
        // Another publisher's file can have the same name, so the size has to match too. One that was cut off is
        // downloaded again.
        return localModels.first { file in
            guard file.incomplete == nil, file.bytes == build.bytes else { return false }
            return URL(fileURLWithPath: file.path).lastPathComponent == name
        }
    }

    // MARK: files

    /// Check again: scans the folders and says what changed since the last look.
    func lookAgain() {
        Task { await refreshModels() }
    }

    /// Called after every scan: when it was, what changed, and the folders with what they hold.
    func noteScan() {
        let page = modelsPage, paths = Set(localModels.map(\.path))
        if let known = page.knownPaths {
            page.added = paths.subtracting(known).count
            page.removed = known.subtracting(paths).count
        }
        page.knownPaths = paths
        page.lastScan = Date()
        page.last = Preferences.load().lastModelPath
        showDownloaded()
        readFolders()
        refreshDisk()
        lookForNewer()
        if !page.folders.contains(where: { $0.id == page.folder }) { page.folder = "" }
        refreshRows()
    }

    /// The folders with what they hold.
    func readFolders() {
        modelsPage.places = LibraryPlaces.load(home: dataHome)
        modelsPage.unreadPlaces = LibraryPlaces.problem(home: dataHome)
        modelsPage.folders = LibraryFolder.list(localModels, places: modelsPage.places)
    }

    /// Reads the room on the disk downloads go to, off the main thread. Asked every few seconds while the page is open
    /// and when a download starts or stops, never for each step of one.
    func refreshDisk() {
        let page = modelsPage
        Task {
            let free = await Task.detached { ModelLibrary.freeSpace(ModelLibrary.downloadFolder) }.value
            let now = DiskReading(free: free, coming: DownloadJob.coming(downloadJobs))
            if page.disk != now { page.disk = now }
        }
    }

    /// Add folder, Stop looking here, the usual places and where downloads go. Files are never moved or copied.
    func changePlaces(_ action: String, _ value: String) {
        do { try LibraryPlaces.change(action, value, home: dataHome) } catch { notice = describe(error); return }
        modelsPage.places = LibraryPlaces.load(home: dataHome)
        lookAgain()
    }

    func chooseFolder(_ action: String) {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false; panel.canChooseDirectories = true; panel.allowsMultipleSelection = false
        panel.canCreateDirectories = action == "downloads"
        panel.prompt = action == "downloads" ? "Choose" : "Add"
        panel.message = action == "downloads" ? "Choose where new downloads go. Models already downloaded stay where they are."
            : "Choose a folder or drive with model files. Mason lists them where they are and never copies them."
        guard panel.runModal() == .OK, let url = panel.url else { return }
        changePlaces(action, url.path)
    }

    // MARK: downloads

    /// Get: downloads a build, with the file that reads its images first when it has one, and verifies each against its
    /// published hash. The dropdown and Files follow it. A paused download of the same file continues
    /// where it stopped. An earlier version of the build that Mason downloaded is updated: it stays whole until all of the
    /// newer one is here.
    func downloadModel(_ build: HubBuild, from repository: HubRepository, projector: HubBuild?, update: ModelUpdate? = nil) {
        guard download == nil else { return }
        do {
            let newer = update ?? ModelSwap.replacing(build, reader: projector, of: repository)
            let coming = try newer.map { try ModelSwap.begin($0, of: repository) }
            runDownload(RunningDownload(build: build, repository: repository, projector: projector, coming: coming))
        } catch { notice = describe(error) }
    }

    private func runDownload(_ running: RunningDownload) {
        guard download == nil else { return }
        let build = running.build, repository = running.repository, files = running.files
        modelsPage.running = running
        modelsPage.stopKeeps = true
        modelsPage.failed.removeAll { $0.download.holds(build, of: repository.id) }
        // What was already here before this start does not count toward the speed.
        let already = running.received
        download = DownloadState(received: already, total: running.total)
        refreshPausedDownloads()
        let meter = DownloadMeter(received: already, total: running.total)
        // Comes from the download's own thread. One that arrives after the end changes nothing.
        let show: @Sendable () -> Void = { [weak self] in
            Task { @MainActor in
                guard let self, self.download != nil else { return }
                self.download = DownloadState(received: meter.received, total: meter.total, bytesPerSecond: meter.bytesPerSecond, note: meter.note)
            }
        }
        modelsPage.downloadTask = Task {
            do {
                if let coming = running.coming {
                    let file = try await ModelSwap.run(coming, note: { meter.say($0); show() }) { done, total in meter.moved(to: done, of: total); show() }
                    self.tookItsPlace(coming, file)
                } else {
                    var before: Int64 = 0
                    for file in files {
                        let offset = before
                        _ = try await Hub.download(file, from: repository, note: { meter.say($0); show() }) { done, _ in meter.moved(to: offset + done); show() }
                        before += file.bytes
                    }
                }
                self.download = nil
                await self.refreshModels()
            } catch is CancellationError {
                self.download = nil
                // Cancel deletes the bytes; Pause keeps them for Resume, also after Mason restarts.
                if !self.modelsPage.stopKeeps { running.discard() } else if running.coming == nil { self.modelsPage.lastPaused = running }
            } catch {
                // It needs attention: Retry continues from the bytes kept, Cancel deletes them.
                self.download = nil
                // An update may have found more to fetch than when it began.
                var stopped = running
                stopped.coming = running.coming.map { $0.now ?? $0 }
                self.modelsPage.failed.append(FailedDownload(download: stopped, problem: self.describe(error), received: stopped.received))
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
        if let coming = paused.coming {
            runDownload(RunningDownload(build: coming.hubBuild, repository: coming.hubRepository, projector: nil, coming: coming))
        } else if let last = modelsPage.lastPaused, last.targets.contains(paused.target) {
            modelsPage.lastPaused = nil
            downloadModel(last.build, from: last.repository, projector: last.projector)
        } else {
            downloadModel(paused.download.build, from: paused.download.hubRepository, projector: nil)
        }
    }

    /// Cancel on a paused download: its bytes are deleted.
    func cancelPausedDownload(_ paused: PausedDownload) {
        if let coming = paused.coming { ModelSwap.discard(coming) } else { PartialDownloads.discard(paused.download.build, repository: paused.download.repository) }
        if modelsPage.lastPaused?.targets.contains(paused.target) == true { modelsPage.lastPaused = nil }
        refreshPausedDownloads()
    }

    /// Retry on a download that needs attention: it starts again from the bytes kept.
    func retryDownload(_ failed: FailedDownload) {
        guard download == nil else { return }
        let job = failed.download
        if job.coming != nil { runDownload(job) } else { downloadModel(job.build, from: job.repository, projector: job.projector) }
    }

    /// Cancel on a download that needs attention: its bytes are deleted and it leaves the list.
    func cancelFailedDownload(_ failed: FailedDownload) {
        failed.download.discard()
        modelsPage.failed.removeAll { $0.id == failed.id }
        refreshPausedDownloads()
    }

    /// Where a file of a repository stands in the downloads, for the dropdown; nil when it is in none.
    func downloadState(of build: HubBuild, in repository: String) -> DownloadJobState? {
        if let running = modelsPage.running, running.holds(build, of: repository), let download { return .running(fraction: download.fraction) }
        if modelsPage.failed.contains(where: { $0.download.holds(build, of: repository) }) { return .attention }
        if modelsPage.paused.contains(where: { $0.download.repository == repository && $0.download.build.file == build.file }) { return .paused }
        return nil
    }

    /// Reads the paused downloads in Mason's model folder; the one running and those that need attention are not
    /// among them.
    func refreshPausedDownloads() {
        var skipped = Set(modelsPage.running?.targets.map(\.path) ?? [])
        for failed in modelsPage.failed { skipped.formUnion(failed.download.targets.map(\.path)) }
        if let update = modelsPage.running?.coming { skipped.insert(update.note.path) }
        for failed in modelsPage.failed { if let update = failed.download.coming { skipped.insert(update.note.path) } }
        var paused = PartialDownloads.list().map { PausedDownload(download: $0.download, target: $0.target, received: $0.received) }
        for update in ModelSwap.list() { paused.append(PausedDownload(download: update.download, target: update.note, received: update.received, coming: update)) }
        modelsPage.paused = paused.filter { !skipped.contains($0.target.path) }
        refreshDisk()
    }

    // MARK: the engine

    /// Asks the servers for their models. The panel asks only the ones on this Mac and keeps what was known of the others.
    func readConnections(onlyHere: Bool = false) {
        let page = modelsPage, all = Connections.load(home: dataHome)
        page.unreadConnections = Connections.problem(home: dataHome)
        page.connectionsBusy = true
        if !onlyHere { page.connectionsAll = true }
        Task {
            let rows = await ConnectionRow.read(added: onlyHere ? all.filter { ConnectionRow.loopback($0) != nil } : all)
            page.connections = onlyHere ? rows + page.connections.filter(\.remote) : rows
            page.connectionsRead = true
            page.connectionsBusy = false
        }
    }

    func readPython() async {
        modelsPage.python = await Task.detached { TransformersRuntime.python() }.value
        modelsPage.pythonRead = true
    }

    /// Add a server…: an address on this computer.
    func addServer(_ text: String) {
        do { try Connections.add(text, home: dataHome); readConnections() } catch { notice = describe(error) }
    }

    /// Use: the first model a connection serves becomes the one in use.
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
