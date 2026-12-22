import AppKit
import Foundation
import MasonCore

// What Discover knows (docs/design/discover.md): the day's list, the search, the models that were opened and where the
// person is. The page, the title bar's list and the empty card all read this one state; the rules are in MasonCore's
// Discover.swift and DiscoverPage.swift, the reading in DiscoverReader.swift.

final class DiscoverState: ObservableObject {
    let reader = DiscoverReader()

    @Published var day: DiscoverDay?
    /// Why the last reading failed; the list read before stays.
    @Published var problem = ""
    @Published var reading = false
    var savedRead = false

    @Published var trail = DiscoverTrail()
    @Published var search = DiscoverSearch()
    /// Hugging Face is being asked, or will be after a pause in the typing.
    @Published var searching = false
    var searchTask: Task<Void, Never>?
    /// The chosen row was moved with the arrow keys, so Return opens it.
    @Published var moved = false
    /// ⌘F: the search box takes the keyboard as soon as it is there.
    @Published var wantsBox = false

    /// Models that were opened, by their id in lower case.
    @Published var opened: [String: DiscoverModel] = [:]
    @Published var opening: Set<String> = []
    @Published var missing: Set<String> = []
    /// The build picked for a model on its page, by the file's name.
    @Published var picked: [String: String] = [:]
    @Published var made: [DiscoverReader.Made]?
    @Published var madeProblem = ""
    var madeFor: DiscoverSpot?

    /// Makers' pictures by the owner's name.
    @Published var pictures: [String: NSImage] = [:]
    @Published var spotlight = 0
    @Published var records: [String: ModelRecord] = [:]
    @Published var kept = DiscoverKept.load()
    var testWait: Task<Void, Never>?

    // How models sit here
    /// Counts the headers that were read, so what they say is worked out again.
    @Published var shapes = 0
    /// Whether the llama.cpp in use knows an architecture; nil until its files were read.
    @Published var loads: ((String) -> Bool?)?
    struct Key: Equatable { var memory: MemoryReading; var files: [String]; var inUse: String?; var context: Int?; var shapes: Int; var loads: Bool }
    var key: Key?
    var here = DiscoverHere(memory: MemoryReading(freeBytes: 0, totalBytes: 0, label: MemoryReading.shared))
    var fits: [String: DiscoverFit] = [:]
}

extension AppModel {
    // MARK: the day's list

    /// The list read before, from this Mac only.
    func readSavedDay() {
        guard !discover.savedRead else { return }
        discover.savedRead = true
        if discover.day == nil { discover.day = discover.reader.saved() }
    }

    /// Reads the day's list when it is a day old, then the headers Mason doesn't know yet.
    func readDay(again: Bool = false) {
        let state = discover
        guard !state.reading else { return }
        readSavedDay()
        let stale = again || state.day.map { Date().timeIntervalSince($0.at) > DiscoverReader.fresh } ?? true
        if again { state.problem = "" }
        state.reading = true
        Task {
            if stale {
                do { state.day = try await state.reader.day(); state.problem = "" }
                catch { state.problem = error is HubBusy ? DiscoverWords.busy : DiscoverWords.silent }
            }
            state.reading = false
            if let day = state.day { await learnShapes(day.models.sorted { $0.trending > $1.trending }, most: DiscoverReader.dayModels) }
        }
    }

    private func learnShapes(_ models: [DiscoverModel], most: Int) async {
        await discover.reader.learn(models, most: most) { Task { @MainActor in self.discover.shapes += 1 } }
    }

    /// Which models the llama.cpp in use can load, read once for each build of it.
    func readDiscoverLoads() async {
        let runtime = runtimePath
        discover.loads = await Task.detached { DiscoverHere.loads(runtime: runtime) }.value
        discover.key = nil
    }

    func readDiscoverRecords() async {
        let home = dataHome
        discover.records = await Task.detached { ModelRecords.load(home: home).models }.value
    }

    // MARK: how models sit here

    /// This Mac as a newcomer would find it: the model in use has made room, others that are loaded stay.
    func discoverHere() -> DiscoverHere {
        let state = discover, used = server
        let key = DiscoverState.Key(memory: modelsPage.memory.reading(stopping: [used?.modelPath].compactMap { $0 }), files: localModels.map(\.path), inUse: used?.modelPath,
                                    context: used?.setup.context, shapes: state.shapes, loads: state.loads != nil)
        if state.key == key { return state.here }
        state.key = key; state.fits = [:]
        state.here = DiscoverHere(memory: key.memory, files: localModels, inUse: key.inUse, context: key.context, loads: state.loads, known: state.reader.known)
        return state.here
    }

    func discoverHit(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverHit {
        let here = discoverHere(), under = ask.underGb.map { String($0) } ?? ""
        let key = [m.id, m.build?.id ?? "", ask.quant, under].joined(separator: "|")
        if let known = discover.fits[key] { return DiscoverHit(m, known) }
        let hit = here.hit(m, ask: ask)
        discover.fits[key] = hit.fit
        return hit
    }

    /// The fit of one build of a model.
    func discoverFit(_ m: DiscoverModel, build: HubBuild) -> DiscoverFit {
        let here = discoverHere(), key = [m.id, m.build?.id ?? "", "file", build.file].joined(separator: "|")
        if let known = discover.fits[key] { return known }
        var fit = here.hit(m, build: build).fit
        if let file = localFile(for: build) {
            fit = Discover.fit(m, build: build, memory: here.memory, loads: here.loads, here: file.path == here.inUse ? DiscoverFit.inUse : DiscoverFit.onThisComputer, known: here.known)
            if file.path == here.inUse, let context = here.context { fit.room = context }
        }
        discover.fits[key] = fit
        return fit
    }

    /// The fit of the build that was picked for a model, or of the one Mason chose.
    func pickedFit(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverFit {
        if let name = discover.picked[m.id], let build = m.build?.builds.first(where: { $0.file == name }) { return discoverFit(m, build: build) }
        return discoverHit(m, ask: ask).fit
    }

    func dayHits() -> [DiscoverHit] { discover.day?.models.map { discoverHit($0) } ?? [] }

    func searchHits() -> (matches: [DiscoverHit], close: [DiscoverHit]) {
        discover.search.hits(discover.day, judge: { self.discoverHit($0, ask: $1) }, now: Date())
    }

    /// What the model's part about fit says and draws, with the rules and the words of the card.
    func fitBlock(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverFitBlock {
        let fit = pickedFit(m, ask: ask)
        return DiscoverFitBlock(m, fit: fit, best: discoverHit(m).fit, card: discoverCard(m, fit))
    }

    private func discoverCard(_ m: DiscoverModel, _ fit: DiscoverFit) -> ModelCard? {
        guard let build = fit.build, fit.place != .needsAccess, let profile = discover.reader.known(m, build) else { return nil }
        let used = server?.modelPath, file = localFile(for: build)
        let running = file.flatMap { loaded.file($0.path)?.setup }
        let setup = running ?? CardSetup.placed(profile, memory: modelsPage.memory.reading(stopping: [used].compactMap { $0 }))
        let inUse: (name: String, path: String?)? = endpoint == nil ? nil : (name: modelName, path: used)
        return ModelCard(name: Discover.title(m.id), path: file?.path ?? build.file, setup: setup, running: running, inUse: inUse, memory: modelsPage.memory, profile: profile,
                         graphics: modelsPage.graphics, repository: file == nil ? m.build?.id : nil)
    }

    func discoverModel(_ id: String) -> DiscoverModel? {
        let key = id.lowercased()
        return discover.opened[key] ?? discover.day?.models.first { $0.id.lowercased() == key } ?? discover.search.found?.first { $0.id.lowercased() == key }
    }

    /// The model in use, when Discover has read about it.
    var discoverInUse: DiscoverModel? {
        discoverHere().inUse((discover.day?.models ?? []) + (discover.search.found ?? []) + Array(discover.opened.values))
    }

    /// The title bar's "New and fits" model, from the list read before; nil when none has earned it.
    var newAndFits: DiscoverHit? {
        guard let day = discover.day else { return nil }
        return Discover.newAndFits(dayHits(), codingKey: day.codingKey, inUse: discoverInUse, putAway: Set(discover.kept.putAway), now: Date())
    }
    func putAway(_ id: String) { discover.kept.putAway(id); discover.kept.save(home: dataHome) }

    /// A maker's picture, once it is on this Mac.
    func readPicture(_ maker: String) async {
        guard discover.pictures[maker] == nil, !maker.isEmpty, let file = await discover.reader.picture(maker) else { return }
        let picture = await Task.detached { NSImage(contentsOf: file) }.value
        if let picture, picture.size.width > 0 { discover.pictures[maker] = picture }
    }

    // MARK: moving about

    /// Opens Discover where it was left, or at a model.
    func openDiscover(_ spot: DiscoverSpot? = nil) {
        modelsPage.show(.discover)
        pane = .models
        if let spot { go(spot) }
    }

    /// Opens Discover with a search.
    func openDiscover(search words: String) {
        openDiscover()
        discover.search.start(words)
        runSearch(now: true)
    }

    /// ⌘F on the Models page.
    func findModel() {
        openDiscover()
        if !discover.trail.onPage { discover.trail.home(searching: !discover.search.ask.isEmpty) }
        discover.wantsBox = true
    }

    func go(_ spot: DiscoverSpot) { discover.trail.go(spot); readSpot() }
    func goBack() { discover.trail.back(); readSpot() }
    /// Changes who is compared without adding a step to go back through.
    func compare(_ ids: [String]) { discover.trail.change(to: .compare(ids)); readSpot() }

    /// Compares a model with the one in use, or the next that fits.
    func compareWith(_ m: DiscoverModel) { go(.compare(Discover.against(m, inUse: discoverInUse, dayHits()))) }

    private func readSpot() {
        switch discover.trail.at {
        case .home, .search: break
        case .model(let id): openModel(id)
        case .compare(let ids): for id in ids { openModel(id) }
        case .made: readMade()
        }
    }

    private func openModel(_ id: String) {
        guard let known = discoverModel(id) else { readModel(id); return }
        if discover.search.ask.repository.lowercased() == id.lowercased() { discover.search.found = [known] }
        if discover.opened[known.id.lowercased()] == nil { discover.opened[known.id.lowercased()] = known }
        Task { await learnShapes([known], most: 1) }
    }

    func readModel(_ id: String) {
        let state = discover, key = id.lowercased()
        guard !state.opening.contains(key) else { return }
        state.opening.insert(key); state.missing.remove(key)
        Task {
            // One that couldn't be read says the same as one that isn't there: the page offers to try again.
            if let model = try? await state.reader.model(id) {
                state.opened[model.id.lowercased()] = model; state.opened[key] = model
                state.opening.remove(key)
                // The way back leads to the box that named it.
                if state.search.ask.repository.lowercased() == key { state.search.found = [model] }
                await learnShapes([model], most: 1)
            } else { state.missing.insert(key); state.opening.remove(key) }
        }
    }

    // MARK: what was made from a model

    func readMade(again: Bool = false) {
        let state = discover, spot = state.trail.at
        guard case .made(let id, let kind) = spot, again || state.madeFor != spot || state.made == nil else { return }
        state.madeFor = spot; state.made = nil; state.madeProblem = ""
        Task {
            let found = try? await state.reader.madeFrom(id, kind: kind)
            guard state.madeFor == spot else { return }
            state.made = found ?? []
            if state.made?.isEmpty == true { state.madeProblem = DiscoverWords.noList }
        }
    }

    /// A build from another maker: the model's page with that repository's files.
    func openBuild(_ repository: String, of id: String) {
        guard var m = discoverModel(id) else { return }
        let state = discover, spot = state.trail.at
        Task {
            guard let build = try? await state.reader.build(repository) else { notice = DiscoverWords.unread; return }
            guard !Discover.runnable(build).isEmpty else { notice = DiscoverWords.noRunnable; return }
            m.build = Discover.whole(build, m.parameters)
            state.opened[m.id.lowercased()] = m; state.picked[m.id] = nil; state.fits = [:]
            if state.trail.at == spot { goBack() }
            await learnShapes([m], most: 1)
        }
    }

    // MARK: search

    /// Something was typed: the day's list answers at once, Hugging Face after a pause.
    func searchTyped(_ text: String) {
        guard text != discover.search.text else { return }
        if discover.search.type(text) { discover.trail.home(searching: true); runSearch(now: true) } else { runSearch(now: false) }
    }
    func searchFor(_ filters: DiscoverAsk) { discover.search.start(filters); runSearch(now: true) }
    func removeChip(_ chip: Discover.Chip) { discover.search.remove(chip); runSearch(now: true) }

    /// Return in the box: opens the row the arrow keys are on, else asks Hugging Face without waiting.
    func searchEntered() {
        if discover.moved, let chosen = chosenHit { go(.model(chosen.id)) } else { runSearch(now: true) }
    }

    /// "See all": every model of the day, the most trending first.
    func showAllTrending() {
        discover.searchTask?.cancel(); discover.searching = false; discover.moved = false
        discover.search.showAll(discover.day)
        discover.trail.home(searching: true)
    }

    private func runSearch(now: Bool) {
        let state = discover, ask = state.search.ask
        state.searchTask?.cancel(); state.searching = false; state.moved = false
        if ask.isEmpty { if state.trail.at == .search { state.trail.home(searching: false) }; return }
        // A link or owner/name opens that model; while it is typed by hand it is looked for like any other words.
        if !ask.repository.isEmpty, now { go(.model(ask.repository)); return }
        if state.trail.at != .search { state.trail.home(searching: true) }
        if now || state.search.text.trimmingCharacters(in: .whitespaces).count != 1 { askHub(after: now ? 0 : 0.9) }
    }

    func askHub(after pause: Double = 0) {
        let state = discover, asked = state.search.ask, day = state.day, reader = state.reader
        state.searchTask?.cancel()
        state.searching = true; state.search.problem = ""
        state.searchTask = Task {
            if pause > 0 { try? await Task.sleep(nanoseconds: UInt64(pause * 1e9)) }
            guard !Task.isCancelled else { return }
            let work = Task { try await reader.search(asked, day: day) }
            let limit = Task { try await Task.sleep(nanoseconds: 60_000_000_000); work.cancel() }
            let answer = await withTaskCancellationHandler { await work.result } onCancel: { work.cancel() }
            limit.cancel()
            guard !Task.isCancelled else { return }
            switch answer {
            case .success(let found): state.search.found = found
            case .failure(let error): state.search.problem = error is CancellationError ? DiscoverWords.slow : error is HubBusy ? DiscoverWords.busy : DiscoverWords.silent
            }
            state.searching = false
            let hits = searchHits()
            await learnShapes((hits.matches + hits.close).map(\.model), most: 6)
        }
    }

    /// The row that is chosen: the first until another is.
    var chosenHit: DiscoverHit? {
        let hits = searchHits(), all = hits.matches + hits.close
        return all.first { $0.id == discover.search.chosen } ?? all.first
    }

    func moveChosen(_ by: Int) {
        guard discover.trail.at == .search else { return }
        let hits = searchHits(), all = hits.matches + hits.close
        guard !all.isEmpty else { return }
        let now = all.firstIndex { $0.id == discover.search.chosen } ?? 0
        discover.search.chosen = all[min(all.count - 1, max(0, discover.moved ? now + by : now))].id
        discover.moved = true
    }

    // MARK: the coding test once a download is here

    func testLater(_ build: HubBuild, _ on: Bool) { discover.kept.test(build, on); discover.kept.save(home: dataHome) }

    /// Starts a test that was asked for, once its file is here and nothing is running.
    func runWaitingTests() {
        let state = discover
        guard state.testWait == nil, !state.kept.toTest.isEmpty else { return }
        state.testWait = Task {
            while !Task.isCancelled {
                // A model that starts with Mason, or a request that is about to be sent, comes first.
                try? await Task.sleep(nanoseconds: 5_000_000_000)
                guard modelsPage.testing == nil, !runWorking, modelBusy == nil, startingPath == nil else { continue }
                guard let item = state.kept.next(localModels.filter { memoryProfiles[$0.path] != nil }) else { break }
                state.kept.save(home: dataHome)
                if pickState(item).isSelectable { runCodingTest(item) }
            }
            state.testWait = nil
        }
    }
}
