import Foundation

// The card on the Models page (docs/design/models-page.md): what it says about the model chosen in its dropdown, which
// buttons it has, and how the memory is shared. Every number comes from ModelMemory and the memory read on this Mac.

// MARK: where and how it runs

/// "Run on". The graphics share this Mac's memory, so where a model runs changes its speed, not what it needs.
public enum RunOn: String, CaseIterable, Equatable {
    case graphics, split, processor
    public var name: String {
        switch self {
        case .graphics: return "Graphics"
        case .split: return "Split"
        case .processor: return "Processor only"
        }
    }
    public var hint: String {
        switch self {
        case .graphics: return "Fastest"
        case .split: return "Half on each. Slower."
        case .processor: return "Slowest. Leaves the graphics free."
        }
    }
}

/// "Context memory": how finely the context is kept.
public enum ContextMemory: String, CaseIterable, Equatable {
    case full = "f16", smaller = "q8_0", smallest = "q4_0"
    public var name: String {
        switch self {
        case .full: return "Full quality"
        case .smaller: return "Smaller"
        case .smallest: return "Smallest"
        }
    }
    public var hint: String {
        switch self {
        case .full: return "Most accurate"
        case .smaller: return "About half the size. Fits more context."
        case .smallest: return "About a third. Can hurt long sessions."
        }
    }
}

/// The settings a model loads with. A number of layers chosen in the command line shows as Split and is kept.
public struct CardSetup: Equatable {
    public var context: Int
    public private(set) var cpu: Bool
    public private(set) var cache: CachePlan
    public init(context: Int, cpu: Bool = false, cache: CachePlan = CachePlan()) {
        self.context = context; self.cpu = cpu; self.cache = cpu ? CachePlan() : cache
    }

    public var runOn: RunOn { cpu ? .processor : cache.layers > 0 ? .split : .graphics }
    public var contextMemory: ContextMemory { ContextMemory(rawValue: cache.kv) ?? .full }

    public mutating func run(on place: RunOn, blocks: Int) {
        guard place != runOn else { return }
        cpu = place == .processor
        // A load on the processor alone always keeps the context at full quality.
        if cpu { cache = CachePlan(); return }
        cache.layers = place == .split ? max(1, blocks / 2) : -1
    }
    public mutating func keep(_ memory: ContextMemory) { if !cpu { cache.kv = memory.rawValue } }

    /// What the model was last loaded with, else the context Mason suggests for it now.
    public static func chosen(for model: LocalModel, profile: ModelMemoryProfile, memory: MemoryReading, preferences: Preferences, home: URL = DataHome.url) -> CardSetup {
        if let saved = preferences.modelSetups?[model.path], saved.context >= 64, saved.context <= profile.capacity {
            let cache = saved.cache ?? CachePlan()
            return CardSetup(context: saved.context, cpu: saved.cpu, cache: cache == CachePlan() || cache.valid(profile.blocks) ? cache : CachePlan())
        }
        if model.transformers { return CardSetup(context: min(8192, profile.capacity)) }
        let record = ModelRecords.record(ModelRecords.key(file: model.path), home: home)
        return CardSetup(context: ContextAdvice.recommend(profile, memory: memory, record: record).context)
    }
}

// MARK: memory

/// A loaded model and the memory it takes.
public struct LoadedUse: Equatable {
    public var path: String
    public var name: String
    public var bytes: Int64
    public init(path: String, name: String, bytes: Int64) { self.path = path; self.name = name; self.bytes = bytes }
}

/// How the memory the graphics can use is shared now.
public struct CardMemory: Equatable {
    /// What models may use on this Mac, with nothing else open.
    public var ceiling: Int64
    public var physical: Int64
    /// What other apps hold of it.
    public var others: Int64
    public var loaded: [LoadedUse]
    public init(ceiling: Int64, physical: Int64, others: Int64, loaded: [LoadedUse]) {
        self.ceiling = ceiling; self.physical = physical; self.others = others; self.loaded = loaded
    }

    /// Other apps hold what is neither available now nor taken by the models Mason loaded.
    public static func now(loaded: [LoadedUse], ceiling: Int64 = MemoryFit.ceilingBytes, available: Int64 = MemoryFit.budgetBytes,
                           physical: Int64 = Int64(ProcessInfo.processInfo.physicalMemory)) -> CardMemory {
        let held = loaded.reduce(Int64(0)) { $0 + $1.bytes }
        return CardMemory(ceiling: ceiling, physical: physical, others: max(0, ceiling - available - held), loaded: loaded)
    }

    /// What is left for a model when the loaded ones at `paths` stop first.
    public func free(stopping paths: [String]) -> Int64 {
        max(0, ceiling - others - loaded.filter { !paths.contains($0.path) }.reduce(Int64(0)) { $0 + $1.bytes })
    }
    public func reading(stopping paths: [String]) -> MemoryReading {
        MemoryReading(freeBytes: Double(free(stopping: paths)), totalBytes: Double(physical), label: "Unified memory")
    }
}

/// The context that fits, as lists say it: "Up to 64K" or "Spills at 16K".
public struct ContextFit: Equatable {
    public enum Tone: Equatable { case fits, spills, unknown }
    /// For a file Mason can't run.
    public static let none = ContextFit(text: "—", tone: .unknown)
    public var text: String
    public var tone: Tone

    public static func of(_ profile: ModelMemoryProfile, memory: MemoryReading) -> ContextFit {
        let sizes = ModelCard.sizes(profile)
        if profile.isUnknown { return ContextFit(text: "Not known yet", tone: .unknown) }
        let fitting = sizes.last { ModelMemory.assess(profile, memory: memory, context: $0).state != .tooLarge }
        if let fitting { return ContextFit(text: "Up to \(ModelMemory.label(fitting))", tone: .fits) }
        return ContextFit(text: "Spills at \(ModelMemory.label(sizes[0]))", tone: .spills)
    }
}

// MARK: the card

public enum CardState: Equatable {
    /// Nothing loaded, or (with a name) another model Mason loaded is in use.
    case notLoaded(running: String?)
    case loading
    case inUse(changed: Bool)
    /// Loaded, while another model is in use.
    case loaded(inUse: String?, changed: Bool)
}

public enum CardAction: Equatable { case load, loadAlongside, switchTo, use, reload, testSpeed, unload }

public struct CardButton: Equatable {
    public var action: CardAction
    public var title: String
    public var primary: Bool
}

/// One size under "Context window".
public struct ContextTile: Equatable, Identifiable {
    public enum Verdict: Equatable { case fits, tight, spills, unknown }
    public var tokens: Int
    public var need: String
    public var verdict: Verdict
    public var words: String
    /// How much of the free memory it takes, 0 to 1.
    public var fill: Double
    public var selected: Bool
    public var id: Int { tokens }
    public var label: String { ModelMemory.label(tokens) }
}

/// One part of the memory bar.
public struct BarPart: Equatable, Identifiable {
    public enum Kind: Equatable { case others, model, context, loaded }
    public var kind: Kind
    public var label: String
    public var bytes: Int64
    /// True for a model that is loaded now, which is drawn bright.
    public var live: Bool
    public var id: String { "\(kind) \(label)" }
}

public struct ModelCard: Equatable {
    public var name: String
    public var path: String
    public var setup: CardSetup
    /// The settings it is running with; nil when it is not loaded.
    public var running: CardSetup?
    /// The model in use: its name, and its file when Mason loaded it.
    public var inUse: (name: String, path: String?)?
    public var loading = false
    public var memory: CardMemory
    /// Read for the setup: the cache format applied and earlier starts with it attached.
    public var profile: ModelMemoryProfile

    public init(name: String, path: String, setup: CardSetup, running: CardSetup?, inUse: (name: String, path: String?)?, loading: Bool = false,
                memory: CardMemory, profile: ModelMemoryProfile) {
        self.name = name; self.path = path; self.setup = setup; self.running = running; self.inUse = inUse
        self.loading = loading; self.memory = memory; self.profile = profile
    }

    public static func == (a: ModelCard, b: ModelCard) -> Bool {
        a.name == b.name && a.path == b.path && a.setup == b.setup && a.running == b.running && a.inUse?.name == b.inUse?.name
            && a.inUse?.path == b.inUse?.path && a.loading == b.loading && a.memory == b.memory && a.profile == b.profile
    }

    static let standard = [16384, 32768, 65536, 131072]
    /// The sizes offered for a model: the usual four up to what it was made for, or its own limit when that is smaller.
    public static func sizes(_ profile: ModelMemoryProfile) -> [Int] {
        let usual = standard.filter { $0 <= profile.capacity }
        return usual.isEmpty ? [profile.capacity] : usual
    }

    public var state: CardState {
        if loading { return .loading }
        if let running {
            let changed = running != setup
            return inUse?.path == path ? .inUse(changed: changed) : .loaded(inUse: inUse?.name, changed: changed)
        }
        return .notLoaded(running: inUse?.path == nil ? nil : inUse?.name)
    }

    public var stateLine: String {
        switch state {
        case .notLoaded(nil): return "Not loaded"
        case .notLoaded(let other?): return "Not loaded · \(other) is running"
        case .loading: return "Loading"
        case .inUse: return "Ready"
        case .loaded(nil, _): return "Loaded"
        case .loaded(let other?, _): return "Loaded · \(other) is in use"
        }
    }

    public var buttons: [CardButton] {
        let size = ModelMemory.label(setup.context)
        let reload = CardButton(action: .reload, title: "Reload at \(size)", primary: true)
        let unload = CardButton(action: .unload, title: "Unload", primary: false)
        switch state {
        case .notLoaded(nil): return [CardButton(action: .load, title: "Load at \(size)", primary: true)]
        case .notLoaded: return [CardButton(action: .loadAlongside, title: "Load alongside", primary: false), CardButton(action: .switchTo, title: "Switch to this model", primary: true)]
        case .loading: return []
        case .inUse(let changed): return (changed ? [reload] : []) + [CardButton(action: .testSpeed, title: "Test speed", primary: false), unload]
        case .loaded(_, let changed): return [unload, changed ? reload : CardButton(action: .use, title: "Use this model", primary: true)]
        }
    }

    public var remembers: String { "Mason remembers these for \(name)." }

    // MARK: the numbers

    /// The loaded models that stop before this one is loaded with the settings on the card.
    var stopping: [String] {
        if case .notLoaded = state, let other = inUse?.path { return [path, other] }
        return [path]
    }
    var free: Int64 { memory.free(stopping: stopping) }
    var kept: [LoadedUse] { memory.loaded.filter { !stopping.contains($0.path) } }

    func need(_ context: Int) -> Int64? {
        ModelMemory.assess(profile, memory: nil, context: context).lowGiB.map { Int64($0 * ModelMemory.gib) }
    }
    /// What the model takes: measured while it runs as the card says, estimated otherwise.
    var taken: Int64? {
        if let running, running == setup, let use = memory.loaded.first(where: { $0.path == path }) { return use.bytes }
        return need(setup.context)
    }

    public var tiles: [ContextTile] {
        let reading = memory.reading(stopping: stopping)
        return Set(ModelCard.sizes(profile) + [setup.context]).sorted().map { tokens in
            let fit = ModelMemory.assess(profile, memory: reading, context: tokens)
            let selected = tokens == setup.context
            guard let low = fit.lowGiB, let free = fit.freeGiB else {
                return ContextTile(tokens: tokens, need: "", verdict: .unknown, words: "Not known yet", fill: 0, selected: selected)
            }
            let need = ModelsWords.gb(Int64(low * ModelMemory.gib)), fill = free > 0 ? min(1, low / free) : 1
            let ran = FitObservation.evidence(profile, tokens) != nil
            switch fit.state {
            case .tooLarge:
                return ContextTile(tokens: tokens, need: need, verdict: .spills, words: "Spills \(ModelsWords.gb(Int64((low - free) * ModelMemory.gib)))", fill: 1, selected: selected)
            case .tight where !ran: return ContextTile(tokens: tokens, need: need, verdict: .tight, words: "Tight", fill: fill, selected: selected)
            default: return ContextTile(tokens: tokens, need: need, verdict: .fits, words: ran ? "Ran here before" : "Fits", fill: fill, selected: selected)
            }
        }
    }

    /// The bar, left to right: other apps, the model, its context, then the other loaded models.
    public var bar: [BarPart] {
        var parts: [BarPart] = []
        if memory.others > 0 { parts.append(BarPart(kind: .others, label: "Other apps", bytes: memory.others, live: false)) }
        let live = running == setup
        if let taken {
            let context = min(taken, Int64(profile.kvBytesPerToken * Double(setup.context)))
            parts.append(BarPart(kind: .model, label: name, bytes: taken - context, live: live))
            parts.append(BarPart(kind: .context, label: "\(ModelMemory.label(setup.context)) context", bytes: context, live: live))
        } else {
            parts.append(BarPart(kind: .model, label: name, bytes: Int64(profile.weightBytes), live: live))
        }
        parts += kept.map { BarPart(kind: .loaded, label: $0.name, bytes: $0.bytes, live: true) }
        return parts
    }
    /// What the whole bar stands for: what the graphics can use, or everything on it when that is more.
    public var barTotal: Int64 { max(memory.ceiling, bar.reduce(0) { $0 + $1.bytes }) }

    /// What is used and what is free, in one line under the bar.
    public var sentence: String {
        let changed: Bool
        switch state {
        case .inUse(true), .loaded(_, true): changed = true
        default: changed = false
        }
        let lead: String
        switch state {
        case _ where changed: lead = "If you reload: "
        case .notLoaded(nil): lead = "If you load it: "
        case .notLoaded(let other?): lead = "If you switch, \(other) stops first: "
        case .loading: lead = "Loading: "
        case .inUse: lead = "In use: "
        case .loaded: lead = "Loaded: "
        }
        guard let taken else {
            return lead + "\(ModelsWords.gb(Int64(profile.weightBytes))) for the model. Mason can't tell what its context needs until it loads."
        }
        var said = ["\(ModelsWords.gb(taken)) for the model and its context"]
        said += kept.map { "\(ModelsWords.gb($0.bytes)) for \($0.name)" }
        if memory.others > 0 { said.append("\(ModelsWords.gb(memory.others)) for other apps") }
        let left = free - taken
        said.append(left >= 0 ? "\(ModelsWords.gb(left)) free" : "\(ModelsWords.gb(-left)) more than the graphics can use")
        return lead + said.joined(separator: ", ") + "." + both(taken)
    }

    /// "Both together: 12.4 GB, which fits.", while another model is in use.
    private func both(_ taken: Int64) -> String {
        guard case .notLoaded(_?) = state, let path = inUse?.path, let other = memory.loaded.first(where: { $0.path == path }) else { return "" }
        let all = taken + memory.loaded.reduce(Int64(0)) { $0 + $1.bytes }
        return " Both together: \(ModelsWords.gb(taken + other.bytes)), which \(all + memory.others <= memory.ceiling ? "fits" : "spills")."
    }
}

// MARK: what it can do

/// One mark under the model's name.
public struct AbilityMark: Equatable {
    public var has: Bool
    public var text: String
    /// Offers "Show ones that can".
    public var findsOthers = false
}

public enum AbilityMarks {
    public static let showOthers = "Show ones that can"

    /// What the model's file declares. One that declares nothing says so; nothing is guessed from its name.
    public static func of(_ declared: DeclaredAbilities?) -> [AbilityMark] {
        var marks: [AbilityMark] = []
        if declared?.toolCalls == true { marks.append(AbilityMark(has: true, text: "Calls tools")) }
        else if declared?.toolCalls == false { marks.append(AbilityMark(has: false, text: "Doesn't say it calls tools")) }
        else { marks.append(AbilityMark(has: false, text: "Doesn't say it writes code")) }
        if declared?.thinks == true { marks.append(AbilityMark(has: true, text: "Thinks")) }
        if declared.map({ ModelAbilities.readsImages(server: nil, file: $0) }) == true { marks.append(AbilityMark(has: true, text: "Reads images")) }
        else { marks.append(AbilityMark(has: false, text: "Can't read images", findsOthers: true)) }
        return marks
    }

    /// The Reads images column: Yes, No or Doesn't say.
    public static func images(_ model: LocalModel, declared: DeclaredAbilities?) -> String {
        if model.role == .projector { return "Yes" }
        guard let declared else { return "Doesn't say" }
        if ModelAbilities.readsImages(server: nil, file: declared) { return "Yes" }
        return declared.vision == false || declared.architecture != nil ? "No" : "Doesn't say"
    }
}

/// The Coding test column.
public enum CodingTestWords {
    public static func cell(_ model: LocalModel, record: ModelRecord?) -> String {
        guard model.startable else { return "Not for code" }
        guard let test = record?.jobs.test else { return "Not tested" }
        return test.needsRetest ? "Test again" : ModelTest.tests(test)
    }
}
