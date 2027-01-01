import Foundation

// What Discover's page and its command line remember and say (docs/design/discover.md, sections 6 to 11), without a
// window: where the person is, the search, what is kept between starts and the words of each part.

/// A place on Discover.
public enum DiscoverSpot: Hashable {
    case home, search
    case model(String)
    /// What was made from a model: Hugging Face's word for the kind.
    case made(String, kind: String)
}

/// Where the person is, and the way back.
public struct DiscoverTrail: Equatable {
    public private(set) var at = DiscoverSpot.home
    public private(set) var behind: [DiscoverSpot] = []
    public init() {}
    public mutating func go(_ spot: DiscoverSpot) { guard spot != at else { return }; behind.append(at); at = spot }
    public mutating func back() { at = behind.popLast() ?? .home }
    /// The page or the search, from anywhere.
    public mutating func home(searching: Bool) { behind = searching ? [.home] : []; at = searching ? .search : .home }
    public var onPage: Bool { at == .home || at == .search }
}

/// A search's results in their groups (docs/design/model-pages.md, section 3).
public struct DiscoverFound: Equatable {
    /// What matches on the day's list. It is there at the first letter and stays where it is.
    public var today: [DiscoverHit]
    /// What Hugging Face has besides.
    public var more: [DiscoverHit]
    public var close: [DiscoverHit]
    public init(today: [DiscoverHit] = [], more: [DiscoverHit] = [], close: [DiscoverHit] = []) { self.today = today; self.more = more; self.close = close }
    public var all: [DiscoverHit] { today + more + close }
    public var isEmpty: Bool { today.isEmpty && more.isEmpty && close.isEmpty }
}

/// What is asked of Discover and what came back.
public struct DiscoverSearch: Equatable {
    /// What is in the box.
    public var text = ""
    /// The filters that were pressed, or kept when a chip was removed.
    public var keep = DiscoverAsk()
    public private(set) var ask = DiscoverAsk()
    public var order = DiscoverOrder.bestMatch
    /// What Hugging Face found; nil until it answers.
    public var found: [DiscoverModel]?
    /// The row that is chosen; empty is the first.
    public var chosen = ""
    public var problem = ""
    public init() {}

    /// Reads the box and the kept filters into an ask. What was found before is no answer to it.
    public mutating func read() { ask = Discover.join(Discover.parse(text), keep); found = nil; chosen = ""; problem = "" }
    /// What the box holds now. True when a link or owner/name was pasted, which opens that model at once.
    public mutating func type(_ words: String) -> Bool {
        let grew = words.count - text.count > 1
        text = words; read()
        return grew && !ask.repository.isEmpty
    }
    /// A quick filter or a maker: it starts a new search.
    public mutating func start(_ filters: DiscoverAsk) { keep = filters; text = ""; read() }
    /// Words from elsewhere: they start a new search.
    public mutating func start(_ words: String) { keep = DiscoverAsk(); text = words; read() }
    /// Only the name stays in the box; the other filters stay as chips.
    public mutating func remove(_ chip: Discover.Chip) { keep = chip.without.with { $0.name = "" }; text = chip.without.name; read() }
    /// "See all": every model of the day, the most trending first. There is nothing to ask Hugging Face.
    public mutating func showAll() { start(DiscoverAsk()); order = .trending; found = [] }

    /// The results: what matches on the day's list, what Hugging Face found besides, and what comes close.
    public func hits(_ day: DiscoverDay?, judge: (DiscoverModel, DiscoverAsk) -> DiscoverHit, now: Date) -> DiscoverFound {
        let listed = Discover.onTheList(day?.models ?? [], ask), ids = Set(listed.map { $0.id.lowercased() }), key = day?.codingKey ?? ""
        var besides = (found ?? []).filter { !ids.contains($0.id.lowercased()) }
        if !ask.maker.isEmpty { besides = besides.filter { $0.maker.caseInsensitiveCompare(ask.maker) == .orderedSame } }
        let today = Discover.find(listed.map { judge($0, ask) }, ask, order: order, codingKey: key, now: now)
        let more = Discover.find(besides.map { judge($0, ask) }, ask, order: order, codingKey: key, now: now)
        let close = (today.close + more.close).prefix(ask.name.isEmpty ? 4 : 12)
        return DiscoverFound(today: today.matches, more: more.matches, close: Array(close))
    }
}

/// What is kept between starts: the title bar's rows that were put away. A file written while Mason still had its
/// coding test may hold a "toTest" list too; it is not read, and it is gone the next time this is saved.
public struct DiscoverKept: Codable, Equatable {
    public static let file = "discover-state.json"
    public private(set) var putAway: [String] = []
    public init() {}
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        putAway = try c.decodeIfPresent([String].self, forKey: .putAway) ?? []
    }

    static func saved(_ home: URL) -> SavedFile<DiscoverKept> { SavedFile(home.appendingPathComponent(file)) }
    public static func load(home: URL = DataHome.url) -> DiscoverKept { (try? saved(home).read()) ?? DiscoverKept() }
    public func save(home: URL = DataHome.url) {
        if let data = try? JSONEncoder().encode(self) { try? DiscoverKept.saved(home).write(data) }
    }

    public mutating func putAway(_ id: String) { putAway = Array((putAway.filter { $0 != id } + [id]).suffix(200)) }
}

/// The part that says how a model fits: the card's own words once the file's header was read, else what its size says.
public struct DiscoverFitBlock: Equatable {
    public var label: String
    public var headline: String
    public var tooBig = false
    /// Under the headline, as the card says them.
    public var lines: [CardLine] = []
    /// The model was squeezed too far, which is said where there is less room too.
    public var squeezed: Bool { lines.first?.text == ModelCard.squeezedTooFar }
    /// The same in one sentence, where there is less room; or why there is no more to say.
    public var note = ""
    /// Something to do first.
    public var warning = ""
    /// For the memory bar; nil until the header was read.
    public var card: ModelCard?
    /// It is still being worked out: quiet lines stand in its place.
    public var checking = false
    /// The build in view; nil when there is none.
    public var chosen: HubBuild?
    /// The build in view is the best fit.
    public var isBest = false
    /// What it is in the other of the two rooms, right now or with nothing else open, when that is another answer:
    /// "NVFP4, 256K context", or without the build when it is the same.
    public var other = ""

    /// `fit` is the build that is shown and `best` the one Mason chose; `card` is there once the header was read. `other` is
    /// the answer in the other room (DiscoverHere.other), and `alone` says that this one is with nothing else open.
    public init(_ m: DiscoverModel, fit: DiscoverFit, best: DiscoverFit, card: ModelCard?, other: DiscoverFit? = nil, alone: Bool = false) {
        guard let build = fit.build else {
            label = m.unread ? DiscoverWords.fitLabel : ""; headline = m.unread ? DiscoverWords.notKnown : DiscoverWords.noBuild; note = m.unread ? DiscoverWords.notKnownNote : DiscoverWords.noBuildNote
            return
        }
        chosen = build
        let own = build.file == best.build?.file
        isBest = own
        if fit.checking { label = DiscoverWords.working; headline = ""; checking = true; return }
        if fit.place == .needsEngine { warning = DiscoverWords.needsEngine }
        if let other { self.other = DiscoverFitBlock.answer(other, beside: build) }
        func called(_ label: String) -> String { other == nil ? label : ModelCard.when(label, alone: alone) }
        if let card {
            let sizes = card.sizeView
            label = own || sizes.tooBig ? called(sizes.label) : DiscoverWords.yourChoice
            headline = sizes.headline; tooBig = sizes.tooBig; lines = sizes.lines
            // Coding, placement, memory: the last two in one sentence.
            note = sizes.lines.suffix(tooBig ? 1 : 2).map(\.text).joined(separator: ". ")
            self.card = card
        } else {
            let says = DiscoverFitBlock.label(fit, own: own)
            label = own && !says.isEmpty ? called(says) : says
            headline = fit.text; tooBig = fit.place == .tooBig
            note = fit.place == .needsAccess ? DiscoverWords.needsAccess : DiscoverWords.fromSize
        }
    }
    /// What stands over a fit that is only worked out from the size, as the card would say it; empty where nothing can be said yet.
    public static func label(_ fit: DiscoverFit, own: Bool) -> String {
        if !own { return DiscoverWords.yourChoice }
        switch fit.place {
        case .graphics: return DiscoverWords.bestFit
        case .tooBig: return ModelCard.tooBigChip
        case .noBuild, .needsAccess, .needsEngine, .unread: return ""
        }
    }
    /// "NVFP4, 256K context", or "256K context" for the build that is in view.
    public static func answer(_ fit: DiscoverFit, beside build: HubBuild?) -> String {
        let named = fit.build.flatMap { $0.file == build?.file ? nil : Discover.buildName($0) + ", " } ?? ""
        return named + fit.word.text
    }
}

/// The builds to choose from: the same list on a model's page, beside the search, on the card and in the terminal
/// (docs/design/model-pages.md, section 1).
public struct DiscoverBuilds: Equatable {
    public struct Row: Equatable, Identifiable {
        public var step: Discover.Step
        /// Right now.
        public var fit: DiscoverFit
        /// With nothing else open, where the list has a column for it.
        public var open: DiscoverFit?
        public var chosen: Bool
        public var id: String { step.build.file }
        public var name: String { Discover.buildName(step.build) }
        /// What it downloads, with its picture reader; for a build that is here, what is on the disk.
        public var size: String { ModelsWords.gb(fit.bytes) }
        /// "Best fit"; with two columns, where nothing stands behind them, what is here takes the place of no tag.
        public var tag: String { step.label.isEmpty && open != nil ? fit.here : step.label }
        /// What is here, where it has its own place.
        public var here: String { open == nil ? fit.here : "" }
        /// For someone who listens: "Q4_K_M. Best fit. 17.2 GB. 256K context. In use".
        public var spoken: String {
            let alone = open.map { "With nothing else open: " + $0.word.text } ?? ""
            return [name, step.label, size, fit.word.text, alone, fit.here].filter { !$0.isEmpty }.joined(separator: ". ")
        }
    }
    public var rows: [Row]
    /// How many there are in all.
    public var count: Int
    /// A column for right now and one for nothing else open, because some row in view has another answer.
    public var two: Bool

    /// `fit` judges a build, or the best one for nil, right now or (true) with nothing else open; `open` says that there is
    /// something to give back. With `all` every build is listed, else those around the best fit, the one that is chosen and the ones here.
    public init(_ m: DiscoverModel, chosen: HubBuild?, all: Bool, open: Bool, fit: (HubBuild?, Bool) -> DiscoverFit) {
        let builds = Discover.runnable(m.build), best = fit(nil, false), other = open ? fit(nil, true).build : nil
        let kept = Set(builds.filter { $0.file == chosen?.file || !fit($0, false).here.isEmpty }.map(\.file))
        var steps = Discover.rows(builds, best: best.build, fits: best.wholly, alone: other, all: all) { kept.contains($0.file) }
        let differs = open && steps.contains { fit($0.build, false).differs(fit($0.build, true)) }
        if !differs { steps = Discover.rows(builds, best: best.build, fits: best.wholly, all: all) { kept.contains($0.file) } }
        rows = steps.map { step in
            Row(step: step, fit: fit(step.build, false), open: differs ? fit(step.build, true) : nil, chosen: step.build.file == chosen?.file)
        }
        count = builds.count; two = differs
    }
    /// The link under the rows; empty when they are all in view because there are no more.
    public func more(all: Bool) -> String {
        if rows.count < count { return "Show all \(count) builds" }
        return all && count > 5 ? "Show fewer" : ""
    }
}

extension Discover {
    /// How much of a score's bar is filled: of 100, or full above it.
    public static func meter(_ value: Double) -> Double { max(0, value) / max(100, value) }
    /// The model's name in a sentence about a repository: "Qwen4 35B A3B UD".
    public static func plainName(_ id: String) -> String { repo(id).replacingOccurrences(of: "-", with: " ").replacingOccurrences(of: "_", with: " ") }
    /// Its page on Hugging Face; nil for what isn't a repository's name.
    public static func page(_ id: String) -> URL? { DiscoverRx.has(id, #"^[A-Za-z0-9][\w.-]*/[\w.-]+$"#) ? URL(string: "https://huggingface.co/" + id) : nil }
}

/// One way a model was made into others.
public struct DiscoverKind: Equatable, Identifiable {
    /// Hugging Face's word for it.
    public var id: String
    public var title: String
    public var one: String
    public var many: String
    public var note: String
    /// Mason can't run these by themselves, so they open on Hugging Face.
    public var outside: Bool
    public static let all = [
        DiscoverKind(id: "quantized", title: "Builds", one: "other build", many: "other builds", note: "The same model packed smaller. Open one to pick its files.", outside: false),
        DiscoverKind(id: "finetune", title: "Fine-tunes", one: "fine-tune", many: "fine-tunes", note: "The same model trained further by others.", outside: false),
        DiscoverKind(id: "adapter", title: "Add-ons", one: "add-on", many: "add-ons", note: "Small files that change how the model answers. They open on Hugging Face.", outside: true),
        DiscoverKind(id: "drafter", title: "Speed helpers", one: "speed helper", many: "speed helpers", note: "Small models that help this one answer faster. They open on Hugging Face.", outside: true)]
    public static func of(_ id: String) -> DiscoverKind { all.first { $0.id == id } ?? all[0] }
    public func count(_ m: DiscoverModel) -> Int { id == "quantized" ? m.builds : id == "finetune" ? m.fineTunes : id == "adapter" ? m.addOns : m.speedHelpers }
    public func words(_ count: Int) -> String { count == 1 ? one : many }
}

extension DiscoverOrder {
    public var hint: String {
        switch self {
        case .bestMatch: return "Fits here first, then the coding score"
        case .trending: return "What people look at this week"
        case .newest: return "Latest release first"
        case .mostDownloaded: return "Over the last month"
        case .smallest: return "Smallest download first"
        }
    }
}

/// The words of the page and the command line that aren't about one rule.
public enum DiscoverWords {
    public static let inUseTab = "In use", tab = "Discover"
    public static let placeholder = "Search, or say what you need: “small, reads images, under 10 GB”"
    public static let spotlight = "Trending now, and it fits"
    public static let trending = "Trending this week", trendingNote = "One card per model. Copies and builds are grouped inside."
    public static let coding = "Best at coding that fits here"
    public static let codingNote = "Scores come from each maker, for the full-size model. Smaller builds can score lower."
    public static let small = "Small and quick", makers = "By maker"
    public static let readAs = "Mason read that as", close = "Close to what you asked", whyClose = "Why it’s only close"

    // The search (docs/design/model-pages.md, section 3)
    public static let today = "On today’s list", more = "More on Hugging Face", searching = "Searching…"
    public static let onlyClose = "Nothing matches all of that. These come close."
    public static let mayBeMore = "There may be more models with this name. The ones above are from today’s list."
    public static let noFurther = "Mason couldn’t look any further than today’s list."
    public static let moreThanToday = "There may be more than today’s list has."
    public static let noneWithAll = "No model has all of that", lookedAtTrending = "Mason looked at today’s list and what is trending on Hugging Face."
    public static let searchedAll = "Mason searched today’s list and all of Hugging Face.", fewerWords = "Check the spelling, or search with fewer words."
    public static let clear = "Clear the search", withoutFilters = "Search without the filters", whileHere = "While you’re here"
    /// "No model is called “quasar 900b”".
    public static func noneCalled(_ name: String) -> String { "No model is called “\(name)”" }
    /// "Search without “Fits this computer”".
    public static func without(_ filter: String) -> String { "Search without “\(filter)”" }
    /// What was found: nothing on Hugging Face has that name, or all of those filters.
    public static func nothing(_ ask: DiscoverAsk) -> (title: String, text: String) {
        let name = named(ask)
        return name.isEmpty ? (noneWithAll, lookedAtTrending) : (noneCalled(name), searchedAll + " " + fewerWords)
    }
    /// The name that was looked for, or an owner/name; empty with filters only.
    public static func named(_ ask: DiscoverAsk) -> String { ask.repository.isEmpty ? ask.name : ask.repository }

    // The builds and how they fit (sections 1, 2 and 5)
    public static let choose = "Choose a build", sharper = "Bigger files give sharper answers", backToBest = "Back to the best fit"
    public static let checking = "Checking the fit…", checkingHere = "Checking how it fits this computer…"
    public static let readingBuilds = "Reading the builds on Hugging Face.", slower = "This is slower than usual, Mason keeps going."
    public static let unreadTitle = "Mason couldn’t read the builds", unreadText = "Hugging Face didn’t answer. There are probably builds, Mason just hasn’t seen them yet."
    public static let unreadFoot = "Mason also tries again by itself the next time you open this page.", othersUnread = "Mason couldn’t read the other builds."
    public static let working = "Working out the fit", fitLabel = "Fit for this Mac", notKnown = "Not known yet"
    public static let notKnownNote = "Mason works this out as soon as it has read the builds."
    public static let staysRunning = "Picking one doesn’t stop the model that is running.", staysUnloaded = "Picking one doesn’t load it yet."
    public static let see = "See it in Discover", find = "Find it in Discover"
    public static let rightNow = "Right now", alone = "Nothing else open", withAlone = "With nothing else open"
    public static let showFits = "Show what fits", showNow = "Show right now", showingAlone = "Showing what fits with nothing else open."
    /// The least other apps have held is learned (LeastUsed), never guessed.
    public static let aloneNote = "“Nothing else open” is the least your other apps have used since Mason was installed, so macOS itself is still counted."
    public static let readingList = "Reading today’s list on Hugging Face"
    /// "All 16 builds".
    public static func allBuilds(_ count: Int) -> String { "All \(count) builds" }
    /// "Reading today’s list, 9 of 24 models".
    public static func arriving(_ here: Int, _ total: Int) -> String { "Reading today’s list, \(here) of \(total) models" }
    /// "Working out what fits, 9 of 24 models"; without the numbers for one model, or when none is left.
    public static func workingOut(_ left: Int, of total: Int) -> String { "Working out what fits" + (total > 1 && left > 0 ? ", \(total - left) of \(total) models" : "") }
    /// "Other apps are using 8.2 GB of this computer’s memory right now."
    public static func appsNow(_ memory: CardMemory) -> String { String(memory.appsLine.dropLast()) + " right now." }

    public static let onYourComputer = "On your computer"
    public static let silent = "Hugging Face didn’t answer.", slow = "Hugging Face took too long to answer.", busy = "Hugging Face asked Mason to wait a few minutes."
    public static let newAndFits = "New and fits: ", newWhy = "Scores higher on code than the one in use"
    public static let noDay = "Discover reads what is new from Hugging Face. Your own models still work."
    public static let noBuild = "No build to run yet", noBuildNote = "Nobody has made a GGUF build of this model that Mason can run. Check again in a few days."
    public static let needsEngine = "Your llama.cpp doesn’t know this model yet. Update it on the Engine page."
    public static let needsAccess = "The maker asks you to accept its terms first.", fromSize = "Worked out from the file’s size. Mason checks when it loads."
    public static let bestFit = "Best fit for this Mac", yourChoice = "Your choice"
    public static let noWords = "Its page has no description.", fullCard = "Read the full card on Hugging Face"
    public static let missing = "Mason couldn’t find that model", noList = "Hugging Face didn’t give a list."
    public static let noRunnable = "That repository has no file Mason can run.", unread = "Its files couldn’t be read."

    /// "From 21 Dec. Hugging Face didn’t answer.", over the last list that was read.
    public static func from(_ at: Date, why: String) -> String { "From \(Discover.day(at)). " + why }
    /// "Get, 14.6 GB".
    public static func get(_ fit: DiscoverFit) -> String { "Get, " + ModelsWords.gb(fit.bytes) }
    /// "Get NVFP4, 18.5 GB": beside the builds it says which one it gets.
    public static func getNamed(_ fit: DiscoverFit) -> String { fit.build.map { "Get \(Discover.buildName($0)), " + ModelsWords.gb(fit.bytes) } ?? "" }
    /// "OWNER/NAME isn’t on Hugging Face any more."
    public static func gone(_ id: String) -> String { id + " isn’t on Hugging Face any more." }
    /// "Meta, 30B, released this month, Apache 2.0".
    public static func about(_ m: DiscoverModel, maker: String, now: Date?, released: Bool = false, licence: Bool = false) -> String {
        let age = now.map { Discover.age(m.created, now: $0) } ?? ""
        return [maker, Discover.weightBeside(m), released && !age.isEmpty ? "released " + age : age, licence ? Discover.licence(m.license) : ""].filter { !$0.isEmpty }.joined(separator: ", ")
    }
    private static func made(_ count: Int, _ one: String) -> String? { count > 0 ? "\(ModelMemory.grouped(count)) \(one)\(count == 1 ? "" : "s")" : nil }
    /// "41.2M downloads, 1,941 builds".
    public static func counts(_ m: DiscoverModel) -> String { ["\(Discover.count(m.downloads)) downloads", made(m.builds, "build")].compactMap { $0 }.joined(separator: ", ") }
    /// "338 builds, 83 fine-tunes".
    public static func copies(_ m: DiscoverModel) -> String { [made(m.builds, "build"), made(m.fineTunes, "fine-tune")].compactMap { $0 }.joined(separator: ", ") }
    public static func models(_ count: Int) -> String { "\(count) model\(count == 1 ? "" : "s")" }
    /// "Apple M4 Max, 64 GB shared memory"; empty when the graphics have no name.
    public static func graphics(_ name: String, _ memory: CardMemory) -> String {
        name.isEmpty ? "" : name + (memory.physical > 0 ? ", \(Int((Double(memory.physical) / ModelMemory.gib).rounded())) GB " + (memory.processor ? "system" : "shared") + " memory" : "")
    }
}
