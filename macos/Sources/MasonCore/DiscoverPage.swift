import Foundation

// What Discover's page and its command line remember and say (docs/design/discover.md, sections 6 to 11), without a
// window: where the person is, the search, what is kept between starts and the words of each part.

/// A place on Discover.
public enum DiscoverSpot: Hashable {
    case home, search
    case model(String)
    case compare([String])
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
    /// Changes what is shown here without adding a step to go back through.
    public mutating func change(to spot: DiscoverSpot) { at = spot }
    /// The page or the search, from anywhere.
    public mutating func home(searching: Bool) { behind = searching ? [.home] : []; at = searching ? .search : .home }
    public var onPage: Bool { at == .home || at == .search }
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
    /// "See all": every model of the day, the most trending first.
    public mutating func showAll(_ day: DiscoverDay?) { start(DiscoverAsk()); order = .trending; found = day?.models ?? [] }

    /// The results in order. Until Hugging Face answers they come from the day's list.
    public func hits(_ day: DiscoverDay?, judge: (DiscoverModel, DiscoverAsk) -> DiscoverHit, now: Date) -> (matches: [DiscoverHit], close: [DiscoverHit]) {
        var all = found ?? day?.models ?? []
        if found == nil {
            let words = ask.name.split(separator: " ")
            // An owner/name that is being typed: the models it can still become.
            if !ask.repository.isEmpty { all = all.filter { $0.id.lowercased().hasPrefix(ask.repository.lowercased()) } }
            all = all.filter { m in words.allSatisfy { (m.id + " " + Discover.title(m.id)).range(of: $0, options: .caseInsensitive) != nil } }
        }
        // The day's list is there for asks without a maker; a maker's search holds only that maker's.
        if !ask.maker.isEmpty { all = all.filter { $0.maker.caseInsensitiveCompare(ask.maker) == .orderedSame } }
        return Discover.find(all.map { judge($0, ask) }, ask, order: order, codingKey: day?.codingKey ?? "", now: now)
    }
}

/// What is kept between starts: the title bar's rows that were put away and the files to test once they are here.
public struct DiscoverKept: Codable, Equatable {
    public static let file = "discover-state.json"
    public private(set) var putAway: [String] = []
    public private(set) var toTest: [String] = []
    public init() {}

    public static func load(home: URL = DataHome.url) -> DiscoverKept {
        (try? Data(contentsOf: home.appendingPathComponent(file))).flatMap { try? JSONDecoder().decode(DiscoverKept.self, from: $0) } ?? DiscoverKept()
    }
    public func save(home: URL = DataHome.url) {
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? JSONEncoder().encode(self) { try? data.write(to: home.appendingPathComponent(DiscoverKept.file), options: .atomic) }
    }

    public mutating func putAway(_ id: String) { putAway = Array((putAway.filter { $0 != id } + [id]).suffix(200)) }

    /// A build is known by its file's name and size, which stay the same once it is on this Mac.
    static func key(_ path: String, _ bytes: Int64) -> String { (path as NSString).lastPathComponent + "|" + String(bytes) }
    public func waits(_ build: HubBuild) -> Bool { toTest.contains(DiscoverKept.key(build.file, build.bytes)) }
    public mutating func test(_ build: HubBuild, _ on: Bool) {
        let key = DiscoverKept.key(build.file, build.bytes)
        toTest = Array((toTest.filter { $0 != key } + (on ? [key] : [])).suffix(20))
    }
    /// The first file that waited for its test and is here now; it waits no longer.
    public mutating func next(_ files: [LocalModel]) -> LocalModel? {
        guard !toTest.isEmpty, let file = files.first(where: { $0.startable && $0.incomplete == nil && toTest.contains(DiscoverKept.key($0.path, $0.bytes)) }) else { return nil }
        toTest.removeAll { $0 == DiscoverKept.key(file.path, file.bytes) }
        return file
    }
}

/// The part that says how a model fits: the card's own words once the file's header was read, else what its size says.
public struct DiscoverFitBlock: Equatable {
    public var label: String
    public var headline: String
    public var tooBig = false
    /// Under the headline, as the card says them.
    public var lines: [CardLine] = []
    /// The same in one sentence, where there is less room; or why there is no more to say.
    public var note = ""
    /// Something to do first.
    public var warning = ""
    /// For the memory bar; nil until the header was read.
    public var card: ModelCard?
    /// The builds around the best one, and the one that was picked when it is another.
    public var steps: [Discover.Step] = []
    public var builds: [HubBuild] = []
    public var chosen: HubBuild?

    /// `fit` is the build that is shown and `best` the one Mason chose; `card` is there once the header was read.
    public init(_ m: DiscoverModel, fit: DiscoverFit, best: DiscoverFit, card: ModelCard?) {
        guard let build = fit.build else { label = ""; headline = DiscoverWords.noBuild; note = DiscoverWords.noBuildNote; return }
        chosen = build; builds = Discover.runnable(m.build)
        let own = build.file == best.build?.file
        if fit.place == .needsEngine { warning = DiscoverWords.needsEngine }
        if let card {
            let sizes = card.sizeView
            label = own || sizes.tooBig ? sizes.label : DiscoverWords.yourChoice
            headline = sizes.headline; tooBig = sizes.tooBig; lines = sizes.lines
            // Coding, placement, memory: the last two in one sentence.
            note = sizes.lines.suffix(tooBig ? 1 : 2).map(\.text).joined(separator: ". ")
            self.card = card
        } else {
            label = own && fit.wholly ? DiscoverWords.bestFit : DiscoverWords.yourChoice
            headline = fit.text; tooBig = fit.place == .tooBig
            note = fit.place == .needsAccess ? DiscoverWords.needsAccess : DiscoverWords.fromSize
        }
        guard builds.count > 1, let first = best.build else { return }
        steps = Discover.ladder(builds, best: first, fits: best.wholly)
        if !steps.contains(where: { $0.build.file == build.file }) {
            steps.append(Discover.Step(label: DiscoverWords.yourChoice, build: build))
            steps.sort { ($0.build.bytes, $0.build.file) < ($1.build.bytes, $1.build.file) }
        }
    }
}

extension DiscoverFit {
    /// In the room of a tile: "64K context", "Too big".
    public var short: String { here.isEmpty && place == .tooBig ? "Too big" : text }
}

extension Discover {
    /// How much of a score's bar is filled: of 100, or full above it.
    public static func meter(_ value: Double) -> Double { max(0, value) / max(100, value) }
    /// The models to compare one with at first: the one in use, or the next that fits.
    public static func against(_ m: DiscoverModel, inUse: DiscoverModel?, _ day: [DiscoverHit]) -> [String] {
        let other = inUse.flatMap { $0.id == m.id ? nil : $0.id } ?? trending(day.filter { $0.fit.wholly && $0.id != m.id }, most: 1).first?.id
        return [m.id] + (other.map { [$0] } ?? [])
    }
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
        DiscoverKind(id: "quantized", title: "Builds", one: "build in another size", many: "builds in other sizes", note: "The same model packed smaller. Open one to pick its files.", outside: false),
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
    public static let codingNote = "Scores come from each maker, for the full-size model. Smaller builds can score lower. Run Mason’s coding test to see your own."
    public static let small = "Small and quick", makers = "By maker"
    public static let readAs = "Mason read that as", close = "Close to what you asked", why = "Why it’s first", whyClose = "Why it’s only close"
    public static let onlyClose = "Nothing matches all of that. These come close."
    public static let noMatch = "Nothing on Hugging Face matches that. Try fewer words, or remove a filter."
    public static let grouped = "copies grouped under each one", looking = "Looking on Hugging Face…"
    public static let fromDay = "These are from today’s list."
    public static let compareFoot = "Scores come from the makers. Context is worked out for this computer."
    public static let pick = "Pick a build", ladderNote = "Smaller downloads on the left, sharper answers on the right"
    public static let testWhenReady = "Test when it’s ready", willTest = "Will test it", dontTest = "Don’t test it"
    public static let silent = "Hugging Face didn’t answer.", slow = "Hugging Face took too long to answer.", busy = "Hugging Face asked Mason to wait a few minutes."
    public static let newAndFits = "New and fits: ", newWhy = "Scores higher on code than the one in use"
    public static let readingDay = "Reading what’s new on Hugging Face…", noDay = "Discover reads what is new from Hugging Face. Your own models still work."
    public static let noBuild = "No build to run yet", noBuildNote = "Nobody has made a GGUF build of this model that Mason can run. Check again in a few days."
    public static let needsEngine = "Your llama.cpp doesn’t know this model yet. Update it on the Engine page."
    public static let needsAccess = "The maker asks you to accept its terms first.", fromSize = "Worked out from the file’s size. Mason checks when it loads."
    public static let bestFit = "Best fit for this Mac", yourChoice = "Your choice"
    public static let noWords = "Its page has no description.", fullCard = "Read the full card on Hugging Face"
    public static let missing = "Mason couldn’t find that model", noList = "Hugging Face didn’t give a list."
    public static let noRunnable = "That repository has no file Mason can run.", unread = "Its files couldn’t be read."
    public static let nothingToAdd = "No other models to add. Search for one first."

    /// "From 21 Dec. Hugging Face didn’t answer.", over the last list that was read.
    public static func from(_ at: Date, why: String) -> String { "From \(Discover.day(at)). " + why }
    /// "Get, 14.6 GB".
    public static func get(_ fit: DiscoverFit) -> String { "Get, " + ModelsWords.gb(fit.bytes) }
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
    /// "From Unsloth. Worked out from the file on Hugging Face."
    public static func source(_ maker: String, read: Bool) -> String { "From \(maker). " + (read ? HubCardWords.foot : HubCardWords.reading) }
    /// "Apple M4 Max, 64 GB shared memory"; empty when the graphics have no name.
    public static func graphics(_ name: String, _ memory: CardMemory) -> String {
        name.isEmpty ? "" : name + (memory.physical > 0 ? ", \(Int((Double(memory.physical) / ModelMemory.gib).rounded())) GB " + (memory.processor ? "system" : "shared") + " memory" : "")
    }
    /// What the coding test said here: "Finished in 3m 10s, 4 of 4 pass."
    public static func tested(_ test: ModelTestRecord?) -> String {
        guard let test else { return "Not tried yet." }
        if test.needsRetest { return "Retest needed." }
        return (test.finished ? "Finished in " : "Stopped after ") + ModelsWords.duration(test.seconds) + ", " + ModelTest.tests(test) + "."
    }
    /// For a model that isn't here: when its test runs, and what that stops.
    public static func untested(waits: Bool, inUse: String?) -> String {
        guard waits else { return "Not tried yet. The coding test runs after the download." }
        return "Mason tests it once it’s downloaded. " + (inUse.map { "It loads this model and stops \($0)." } ?? "It loads this model first.")
    }
}
