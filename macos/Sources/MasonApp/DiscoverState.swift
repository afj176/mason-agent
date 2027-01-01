import AppKit
import Foundation
import MasonCore

// What Discover knows (docs/design/discover.md, docs/design/model-pages.md): the day's list, the search, the models that
// were opened and where the person is. The page, the title bar's list, the card's builds and the empty card all read this
// one state; the rules are in MasonCore's Discover.swift and DiscoverPage.swift, the reading in DiscoverReader.swift.

final class DiscoverState: ObservableObject {
    let reader = DiscoverReader()

    @Published var day: DiscoverDay?
    /// Why the last reading failed; the list read before stays.
    @Published var problem = ""
    @Published var reading = false
    var savedRead = false
    /// The first list of the day while it is read: the models that are there and how many there will be.
    struct Arriving: Equatable { var models: [DiscoverModel] = []; var total = 0 }
    @Published var arriving: Arriving?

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
    /// When the reading of a model began, by the id it was asked for in lower case, and those that take long.
    @Published var opening: [String: Date] = [:]
    @Published var slow: Set<String> = []
    /// Hugging Face said that it isn't there, and those of which it didn't give the builds.
    @Published var missing: Set<String> = []
    @Published var failed: Set<String> = []
    /// The build picked for a model on its page, by the file's name.
    @Published var picked: [String: String] = [:]
    /// The models whose builds are all in view.
    @Published var allBuilds: Set<String> = []
    @Published var made: [DiscoverReader.Made]?
    @Published var madeProblem = ""
    var madeFor: DiscoverSpot?

    /// Makers' pictures by the owner's name.
    @Published var pictures: [String: NSImage] = [:]
    /// The model in the spotlight; the first while it is none of them.
    @Published var spotlight = ""
    @Published var records: [String: ModelRecord] = [:]
    @Published var kept = DiscoverKept.load()

    // How models sit here
    /// Discover shows what fits with nothing else open, until Mason is closed or there is nothing to give back.
    @Published var alone = false
    /// Counts what was learned of models, so what they say is worked out again.
    @Published var shapes = 0
    /// Whether the llama.cpp in use knows an architecture; nil until its files were read.
    @Published var loads: ((String) -> Bool?)?
    struct Key: Equatable {
        var memory: MemoryReading
        var open: MemoryReading?
        var files: [String]
        var inUse: String?
        var context: Int?
        var shapes: Int
        var loads: Bool
        var arriving: Bool
    }
    var key: Key?
    var here = DiscoverHere(memory: MemoryReading(freeBytes: 0, totalBytes: 0, label: MemoryReading.shared))
    /// The memory `here` is about with nothing else open; nil when that gives back too little to speak of.
    var open: CardMemory?
    let own = DiscoverOwnFiles()
    var fits: [String: DiscoverFit] = [:]
}

/// What the cards of the files here go by. Its own lock: what models need is worked out beside the window.
final class DiscoverOwnFiles: @unchecked Sendable {
    struct Now {
        var profiles: [String: ModelMemoryProfile]
        /// By the file's path, and by its key as Mason's records have it.
        var byPath: [String: ModelRecord]
        var byKey: [String: ModelRecord]
        var memory: CardMemory
        var open: CardMemory?
        var inUse: String?
    }
    private let lock = NSLock()
    private var now: Now?
    func set(_ now: Now) { lock.lock(); self.now = now; lock.unlock() }
    func of(_ file: LocalModel) -> DiscoverOwn? {
        lock.lock()
        let known = now
        lock.unlock()
        guard let known, let profile = known.profiles[file.path] else { return nil }
        let stopping = [file.path, known.inUse].compactMap { $0 }
        let record = known.byPath[file.path] ?? known.byKey[ModelRecords.key(file: file.path)]
        return DiscoverOwn(profile: profile, record: record, memory: known.memory.reading(stopping: stopping), open: known.open?.reading(stopping: stopping))
    }
}

extension AppModel {
    // MARK: the day's list

    /// The list read before, from this Mac only.
    func readSavedDay() {
        guard !discover.savedRead else { return }
        discover.savedRead = true
        if discover.day == nil { discover.day = discover.reader.saved() }
    }

    /// Reads the day's list when it is a day old, or only what was missing in it, then what its models need.
    func readDay(again: Bool = false) {
        let state = discover
        guard !state.reading else { return }
        readSavedDay()
        let known = state.day
        if again { state.problem = "" }
        state.reading = true
        Task {
            do {
                if let known, !again, !known.old(Date()) {
                    if known.models.contains(where: { $0.missed }) { state.day = try await state.reader.mend(known); state.fits = [:] }
                } else if known != nil {
                    // An earlier list stays until the new one is whole.
                    state.day = try await state.reader.day()
                    state.problem = ""
                } else {
                    state.arriving = DiscoverState.Arriving()
                    state.day = try await state.reader.day { models, total in
                        Task { @MainActor in self.arrived(models, of: total) }
                    }
                    state.problem = ""
                }
            } catch { state.problem = error is HubBusy ? DiscoverWords.busy : DiscoverWords.silent }
            state.reading = false; state.arriving = nil
            if let day = state.day {
                let trending = day.models.sorted { $0.trending > $1.trending }
                await learnShapes(trending, most: DiscoverReader.dayModels, longest: 60)
            }
        }
    }
    /// The answers come from several threads: an older one never takes the place of a newer one.
    private func arrived(_ models: [DiscoverModel], of total: Int) {
        guard let now = discover.arriving, models.count >= now.models.count else { return }
        discover.arriving = DiscoverState.Arriving(models: models, total: total)
    }

    /// Works out what models need (docs/design/model-pages.md, section 4): for a list the builds that would be shown first, for a
    /// model that was opened `every` one.
    func learnShapes(_ models: [DiscoverModel], most: Int, every: Bool = false, longest: TimeInterval? = nil) async {
        let here = discoverHere()
        await discover.reader.learn(models, most: most, builds: { here.toRead($0, every: every) }, longest: longest) {
            Task { @MainActor in self.discover.shapes += 1 }
        }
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

    /// This Mac as a newcomer would find it: the model in use has made room, others that are loaded stay. Right now, and where
    /// that gives back enough to speak of, with nothing else open.
    func discoverHere() -> DiscoverHere {
        let state = discover, page = modelsPage, used = server, stopping = [used?.modelPath].compactMap { $0 }
        let open = LeastUsed.open(page.memory, stopping: stopping, least: page.least)
        state.open = open
        state.own.set(DiscoverOwnFiles.Now(profiles: memoryProfiles, byPath: page.records, byKey: state.records, memory: page.memory, open: open, inUse: used?.modelPath))
        let key = DiscoverState.Key(memory: page.memory.reading(stopping: stopping), open: open?.reading(stopping: stopping), files: localModels.map(\.path), inUse: used?.modelPath,
                                    context: used?.setup.context, shapes: state.shapes, loads: state.loads != nil, arriving: state.arriving != nil)
        if state.key == key { return state.here }
        state.key = key; state.fits = [:]
        let reader = state.reader, own = state.own
        var here = DiscoverHere(memory: key.memory, files: localModels, inUse: key.inUse, context: key.context, loads: state.loads, known: reader.known)
        here.open = key.open
        here.checking = reader.checking
        here.own = { own.of($0) }
        here.arriving = key.arriving
        state.here = here
        return here
    }
    /// The memory with nothing else open; nil when that gives back too little to speak of.
    var discoverOpen: CardMemory? {
        _ = discoverHere()
        return discover.open
    }
    /// Discover shows what fits with nothing else open.
    var discoverAlone: Bool { discover.alone && discoverOpen != nil }

    private func fitKey(_ m: DiscoverModel, _ parts: [String], alone: Bool) -> String {
        let builds = String(m.build?.builds.count ?? 0) + (m.unread ? "?" : "")
        return ([m.id, m.build?.id ?? "", builds] + parts + [alone ? "alone" : ""]).joined(separator: "|")
    }
    /// How a model does here: the build on this Mac, else (or with `best`) the best fit. Right now or with nothing else open,
    /// whichever Discover shows unless `alone` says.
    func discoverHit(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk(), best: Bool = false, alone: Bool? = nil) -> DiscoverHit {
        let here = discoverHere(), open = (alone ?? discover.alone) && here.open != nil, under = ask.underGb.map { String($0) } ?? ""
        let key = fitKey(m, [ask.quant, under, best ? "best" : ""], alone: open)
        if let known = discover.fits[key] { return DiscoverHit(m, known) }
        let hit = here.hit(m, ask: ask, best: best, alone: open)
        // What is here is judged by its own file, of which more may be known the next time.
        if hit.fit.here.isEmpty { discover.fits[key] = hit.fit }
        return hit
    }

    /// The fit of one build of a model.
    func discoverFit(_ m: DiscoverModel, build: HubBuild, alone: Bool? = nil) -> DiscoverFit {
        let here = discoverHere(), open = (alone ?? discover.alone) && here.open != nil
        let key = fitKey(m, ["file", build.file], alone: open)
        if let known = discover.fits[key] { return known }
        let fit = here.hit(m, build: build, alone: open).fit
        if fit.here.isEmpty { discover.fits[key] = fit }
        return fit
    }

    /// The answer in the other of the two rooms, when it is another one: with nothing else open, and right now while Discover
    /// shows that.
    func otherFit(_ m: DiscoverModel, build: HubBuild? = nil, best: Bool = false) -> DiscoverFit? {
        guard discoverHere().open != nil else { return nil }
        let alone = discover.alone
        func fit(_ alone: Bool) -> DiscoverFit {
            if let build { return discoverFit(m, build: build, alone: alone) }
            return discoverHit(m, best: best, alone: alone).fit
        }
        return DiscoverHere.other(fit(alone), fit(!alone))
    }
    /// With nothing else open something in view has another answer.
    var discoverDiffers: Bool {
        guard discoverOpen != nil else { return false }
        if discover.alone { return true }
        let found = discover.trail.at == .search ? discover.search.found ?? [] : []
        return (discover.day?.models ?? []).contains { otherFit($0) != nil } || found.contains { otherFit($0) != nil }
    }

    /// The fit of the build that was picked for a model, else of the one here or the one Mason chose.
    func pickedFit(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverFit {
        if let name = discover.picked[m.id], let build = m.build?.builds.first(where: { $0.file == name }) { return discoverFit(m, build: build) }
        return discoverHit(m, ask: ask).fit
    }

    func dayHits() -> [DiscoverHit] { discover.day?.models.map { discoverHit($0) } ?? [] }

    func searchHits() -> DiscoverFound {
        discover.search.hits(discover.day, judge: { self.discoverHit($0, ask: $1) }, now: Date())
    }

    /// The builds of a model to choose from. `onlyNow`: the card is about loading now. `narrow`: there is no room for two
    /// columns, so one, for what Discover shows.
    func builds(_ m: DiscoverModel, chosen: HubBuild?, all: Bool, onlyNow: Bool = false, narrow: Bool = false) -> DiscoverBuilds {
        let open = !onlyNow && !narrow && discoverHere().open != nil, shown = narrow && discoverAlone
        return DiscoverBuilds(m, chosen: chosen, all: all, open: open) { build, alone in
            let alone = alone || shown
            if let build { return self.discoverFit(m, build: build, alone: alone) }
            return self.discoverHit(m, best: true, alone: alone).fit
        }
    }

    /// The build in view is among the downloads and not here yet.
    func isComing(_ m: DiscoverModel, _ fit: DiscoverFit) -> Bool {
        guard fit.here.isEmpty, let build = fit.build, let repository = m.build?.id else { return false }
        return downloadState(of: build, in: repository) != nil
    }

    /// What the model's part about fit says and draws, with the rules and the words of the card.
    func fitBlock(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverFitBlock {
        let fit = pickedFit(m, ask: ask), best = discoverHit(m, best: true).fit, alone = discoverAlone
        let own = fit.build != nil && fit.build?.file == best.build?.file
        let other = own ? otherFit(m, best: true) : fit.build.flatMap { otherFit(m, build: $0) }
        return DiscoverFitBlock(m, fit: fit, best: best, card: discoverCard(m, fit, alone: alone), other: other, alone: alone)
    }

    private func discoverCard(_ m: DiscoverModel, _ fit: DiscoverFit, alone: Bool) -> ModelCard? {
        guard let build = fit.build, fit.place != .needsAccess else { return nil }
        let used = server?.modelPath, file = localFile(for: build)
        // A file that is here is judged from itself, as its own card does.
        let own = file.flatMap { discover.own.of($0) }
        guard let profile = own?.profile ?? discover.reader.known(m, build) else { return nil }
        let memory = alone ? discover.open ?? modelsPage.memory : modelsPage.memory
        let running = file.flatMap { loaded.file($0.path)?.setup }
        let setup = running ?? CardSetup.placed(profile, memory: memory.reading(stopping: [file?.path, used].compactMap { $0 }), record: own?.record)
        let inUse: (name: String, path: String?)? = endpoint == nil ? nil : (name: modelName, path: used)
        return ModelCard(name: Discover.title(m.id), path: file?.path ?? build.file, setup: setup, running: running, inUse: inUse, memory: memory, profile: profile,
                         record: own?.record, graphics: modelsPage.graphics, repository: file == nil ? m.build?.id : nil)
    }

    /// What is known of a model: a reading that is whole before one with something missing.
    func discoverModel(_ id: String) -> DiscoverModel? {
        let key = id.lowercased(), opened = discover.opened[key]
        if let opened, !opened.missed { return opened }
        let today = discover.day?.models ?? discover.arriving?.models ?? []
        let listed = today.first { $0.id.lowercased() == key } ?? discover.search.found?.first { $0.id.lowercased() == key }
        if let listed, !listed.missed { return listed }
        return opened ?? listed
    }
    /// Every model Discover knows, the opened ones first.
    var discoverKnown: [DiscoverModel] {
        Array(discover.opened.values) + (discover.day?.models ?? []) + (discover.search.found ?? [])
    }

    /// The model in use, when Discover has read about it.
    var discoverInUse: DiscoverModel? {
        discoverHere().inUse((discover.day?.models ?? []) + (discover.search.found ?? []) + Array(discover.opened.values))
    }

    /// The title bar's "New and fits" model, from the list read before; nil when none has earned it. It is about this Mac right
    /// now, whatever Discover shows.
    var newAndFits: DiscoverHit? {
        guard let day = discover.day else { return nil }
        let hits = day.models.map { discoverHit($0, alone: false) }
        return Discover.newAndFits(hits, codingKey: day.codingKey, inUse: discoverInUse, putAway: Set(discover.kept.putAway), now: Date())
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

    private func readSpot() {
        switch discover.trail.at {
        case .home, .search: break
        case .model(let id): openModel(id)
        case .made: readMade()
        }
    }

    private func openModel(_ id: String) {
        // One of which something couldn't be read is asked for again; what is known stays in view meanwhile.
        guard let known = discoverModel(id), !known.missed else { readModel(id); return }
        if discover.search.ask.repository.lowercased() == id.lowercased() { discover.search.found = [known] }
        if discover.opened[known.id.lowercased()] == nil { discover.opened[known.id.lowercased()] = known }
        Task { await learnShapes([known], most: 1, every: true) }
    }

    /// Reads a model that isn't known, or what was missing of one that is.
    func readModel(_ id: String) {
        let state = discover, key = id.lowercased(), began = Date()
        guard state.opening[key] == nil else { return }
        state.opening[key] = began; state.missing.remove(key); state.failed.remove(key)
        Task {
            try? await Task.sleep(nanoseconds: 10_000_000_000)
            if state.opening[key] == began { state.slow.insert(key) }
        }
        Task {
            var read: DiscoverModel?
            do {
                read = try await state.reader.model(id)
                if let read { keepModel(read, askedAs: key) } else { state.missing.insert(key) }
            } catch { state.failed.insert(key) }
            state.opening[key] = nil; state.slow.remove(key)
            if let read, !read.unread { await learnShapes([read], most: 1, every: true) }
        }
    }
    /// What was read of a model, unless more of it was known already.
    private func keepModel(_ read: DiscoverModel, askedAs key: String) {
        let state = discover
        if read.unread { state.failed.insert(key) }
        if read.unread, let known = discoverModel(key), !known.unread { return }
        // A repository of builds that was asked for may be what couldn't be read, not the model's own.
        let own = read.id.lowercased()
        if !read.unread || discoverModel(own)?.unread != false { state.opened[own] = read }
        state.opened[key] = read
        // A build that was chosen while only its repository was known.
        if let chosen = state.picked.first(where: { $0.key.lowercased() == key })?.value, read.build?.builds.contains(where: { $0.file == chosen }) == true {
            state.picked[read.id] = chosen
        }
        // Only what was missing in the lists, which have the builds most people get.
        if own == key {
            if let day = state.day { state.day = state.reader.with(day, [read]) }
            state.search.found = state.search.found?.map { $0.missed && $0.id.lowercased() == key ? read : $0 }
        }
        state.fits = [:]
        // The way back leads to the box that named it.
        if state.search.ask.repository.lowercased() == key { state.search.found = [read] }
    }
    func readingModel(_ id: String) -> Bool { discover.opening[id.lowercased()] != nil }
    func readingSlowly(_ id: String) -> Bool { discover.slow.contains(id.lowercased()) }

    // MARK: what was made from a model

    func readMade(again: Bool = false) {
        let state = discover, spot = state.trail.at
        guard case .made(let id, let kind) = spot, again || state.madeFor != spot || state.made == nil else { return }
        state.madeFor = spot; state.made = nil; state.madeProblem = ""
        Task {
            var found: [DiscoverReader.Made] = [], problem = DiscoverWords.noList
            do { found = try await state.reader.madeFrom(id, kind: kind) } catch { problem = error is HubBusy ? DiscoverWords.busy : DiscoverWords.silent }
            guard state.madeFor == spot else { return }
            state.made = found
            if found.isEmpty { state.madeProblem = problem }
        }
    }

    /// A build from another maker: the model's page with that repository's files.
    func openBuild(_ repository: String, of id: String) {
        guard let known = discoverModel(id) else { return }
        let state = discover, spot = state.trail.at
        Task {
            guard let build = try? await state.reader.build(repository) else { notice = DiscoverWords.unread; return }
            guard !Discover.runnable(build).isEmpty else { notice = DiscoverWords.noRunnable; return }
            var m = known
            m.build = Discover.whole(build, m.parameters); m.unread = false
            state.opened[m.id.lowercased()] = m; state.picked[m.id] = nil; state.fits = [:]
            if state.trail.at == spot { goBack() }
            await learnShapes([m], most: 1, every: true)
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
    /// The × in the box and "Clear the search".
    func clearSearch() { searchFor(DiscoverAsk()) }
    /// "Search without the filters": only the name is looked for.
    func searchNameOnly() {
        let name = discover.search.ask.name
        discover.search.start(name)
        runSearch(now: true)
    }

    /// Return in the box: opens the row the arrow keys are on, else asks Hugging Face without waiting.
    func searchEntered() {
        if discover.moved, let chosen = chosenHit { go(.model(chosen.id)) } else { runSearch(now: true) }
    }

    /// "See all": every model of the day, the most trending first.
    func showAllTrending() {
        discover.searchTask?.cancel(); discover.searching = false; discover.moved = false
        discover.search.showAll()
        discover.trail.home(searching: true)
    }

    private func runSearch(now: Bool) {
        let state = discover, ask = state.search.ask
        // New words end the search before them at once: an answer to other words is never shown.
        state.searchTask?.cancel(); state.searching = false; state.moved = false
        if ask.isEmpty { if state.trail.at == .search { state.trail.home(searching: false) }; return }
        // A link or owner/name opens that model; while it is typed by hand it is looked for like any other words.
        if !ask.repository.isEmpty, now { go(.model(ask.repository)); return }
        if state.trail.at != .search { state.trail.home(searching: true) }
        // One letter is a search only when nothing on today's list has it.
        if now || state.search.text.trimmingCharacters(in: .whitespaces).count != 1 || searchHits().today.isEmpty { askHub(after: now ? 0 : 0.7) }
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
            await learnShapes((hits.more + hits.today + hits.close).map(\.model), most: 6)
        }
    }

    /// The builds of the model beside the results, once it has stood there for a moment: typing goes past many.
    func learnPreview(_ m: DiscoverModel) async {
        try? await Task.sleep(nanoseconds: 800_000_000)
        guard !Task.isCancelled, discover.trail.at == .search, !m.unread else { return }
        await learnShapes([m], most: 1, every: true)
    }

    /// The row that is chosen: the first until another is.
    var chosenHit: DiscoverHit? {
        let all = searchHits().all
        return all.first { $0.id == discover.search.chosen } ?? all.first
    }

    func moveChosen(_ by: Int) {
        guard discover.trail.at == .search else { return }
        let all = searchHits().all
        guard !all.isEmpty else { return }
        let now = all.firstIndex { $0.id == discover.search.chosen } ?? 0
        discover.search.chosen = all[min(all.count - 1, max(0, discover.moved ? now + by : now))].id
        discover.moved = true
    }
}
