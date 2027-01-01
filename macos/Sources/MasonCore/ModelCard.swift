import Foundation

// The card on the Models page (docs/design/models-page.md): what it says about the model chosen in its dropdown, the
// size in view and the context sizes, which buttons it has, and how the memory is shared. Every size comes from
// ContextSizes, every number from ModelMemory and the memory read on this Mac.

// MARK: where and how it runs

/// The settings a model loads with. Mason places the model: all of it on the graphics, at full accuracy. Packing the
/// conversation is the answer to the card's fit question; the processor and a number of layers are chosen by hand in
/// the command line (--kv, --gpu-layers, cpu) and are kept and shown.
public struct CardSetup: Equatable {
    public var context: Int
    public private(set) var cpu: Bool
    public private(set) var cache: CachePlan
    public init(context: Int, cpu: Bool = false, cache: CachePlan = CachePlan()) {
        self.context = context; self.cpu = cpu; self.cache = cpu ? CachePlan() : cache
    }

    /// Placed by hand in the command line: on the processor, or with a number of layers on the graphics.
    public var byHand: Bool { cpu || cache.layers > 0 }
    /// The conversation is packed tighter than full accuracy.
    public var packed: Bool { cache.kv != CachePlan().kv }
    /// "GPU", "CPU" or "12 GPU layers", for the command line's short lines.
    public var device: String { cpu ? "CPU" : cache.layers > 0 ? "\(cache.layers) GPU layers" : "GPU" }

    /// What the model was last loaded with, else its best fit now.
    /// Only what the person chose is kept: a model that was once put on the processor for them is placed again.
    public static func chosen(for model: LocalModel, profile: ModelMemoryProfile, memory: MemoryReading, preferences: Preferences, home: URL = DataHome.url) -> CardSetup {
        if let saved = preferences.modelSetups?[model.path], saved.context >= 64, !profile.contextDeclared || saved.context <= profile.maxContext {
            // On an Intel Mac there is only one way to run it, so nothing was chosen.
            if memory.processor { return CardSetup(context: saved.context) }
            let cache = saved.cache ?? CachePlan()
            return CardSetup(context: saved.context, cpu: saved.cpu && saved.byHand == true, cache: cache == CachePlan() || cache.valid(profile.blocks) ? cache : CachePlan())
        }
        if model.transformers { return CardSetup(context: MemoryFit.transformersContext(profile)) }
        return placed(profile, memory: memory, record: ModelRecords.record(ModelRecords.key(file: model.path), home: home))
    }

    /// Where Mason puts a model nothing was chosen for: its best fit, packed when only that makes it fit.
    public static func placed(_ profile: ModelMemoryProfile, memory: MemoryReading, record: ModelRecord? = nil) -> CardSetup {
        let best = ContextSizes.bestFit(profile, memory: memory, record: record)
        // Too big as it is: packed, when that makes the size fit.
        func over(_ kv: String) -> Bool { ModelMemory.assess(CachePlan(kv: kv).configured(profile), memory: memory, context: best.tokens).state == .tooLarge }
        let packed = best.fits || memory.processor || !over(CachePlan().kv) ? nil : CachePlan.formats.first { !over($0) }
        return CardSetup(context: best.tokens, cache: CachePlan(kv: packed ?? CachePlan().kv))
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

/// How the memory models can use is shared now.
public struct CardMemory: Equatable {
    /// What models may use on this Mac, with nothing else open.
    public var ceiling: Int64
    public var physical: Int64
    /// What other apps hold of it.
    public var others: Int64
    public var loaded: [LoadedUse]
    /// An Intel Mac: models run on the processor, in the system's memory.
    public var processor: Bool
    /// What other apps hold of all the memory, for a model the user puts on the processor.
    public var systemOthers: Int64
    /// What the prompts a model's server keeps may take of all the memory (SavedPrompts). It is free for a model; the size
    /// Mason suggests leaves it when it can.
    public var prompts: Int64
    /// The engine can use a model's own prediction layers.
    public var predicts: Bool
    public init(ceiling: Int64, physical: Int64, others: Int64, loaded: [LoadedUse], processor: Bool = false, systemOthers: Int64? = nil, prompts: Int64 = 0, predicts: Bool = true) {
        self.ceiling = ceiling; self.physical = physical; self.others = others; self.loaded = loaded
        self.processor = processor; self.systemOthers = systemOthers ?? others; self.prompts = prompts
        self.predicts = predicts
    }

    /// Other apps hold what is neither available now nor taken by the models Mason loaded.
    public static func now(loaded: [LoadedUse], mac: MacMemory = MacMemory.read(), prompts: Int64? = nil) -> CardMemory {
        let held = loaded.reduce(Int64(0)) { $0 + $1.bytes }, runtime = LlamaRuntime.find()
        return CardMemory(ceiling: mac.ceiling, physical: mac.physical, others: max(0, mac.ceiling - mac.free - held), loaded: loaded,
                          processor: mac.processor, systemOthers: max(0, mac.physical - mac.systemFree - held), prompts: prompts ?? SavedPrompts.room(mac.physical, runtime: runtime), predicts: EngineOptions.of(runtime).predicts)
    }

    /// The same memory as the processor sees it, which Metal's limit doesn't hold back.
    public var system: CardMemory { CardMemory(ceiling: physical, physical: physical, others: systemOthers, loaded: loaded, processor: true, prompts: prompts, predicts: predicts) }

    /// What is left for a model when the loaded ones at `paths` stop first.
    public func free(stopping paths: [String]) -> Int64 {
        max(0, ceiling - others - loaded.filter { !paths.contains($0.path) }.reduce(Int64(0)) { $0 + $1.bytes })
    }
    public func reading(stopping paths: [String]) -> MemoryReading {
        // Metal's limit leaves a part of the memory alone, so on a Mac with little else open the prompts have room there.
        let left = free(stopping: paths), all = system.free(stopping: paths)
        let roomy = max(0, min(left, all - prompts))
        return MemoryReading(freeBytes: Double(left), totalBytes: Double(physical), label: processor ? MemoryReading.system : MemoryReading.shared,
                             ceilingBytes: Double(ceiling), processor: processor, promptBytes: Double(left - roomy), predicts: predicts)
    }
}

/// The context that fits, as lists say it: "Up to 64K", "Just fits at 8K", "Spills at 16K" or "Too big for this Mac".
public struct ContextFit: Equatable {
    public enum Tone: Equatable { case fits, spills, unknown }
    /// For a file Mason can't run.
    public static let none = ContextFit(text: "—", tone: .unknown)
    public var text: String
    public var tone: Tone
    /// The context that fits; 0 when none does or it isn't known.
    public var tokens = 0
    /// It fits with little room to spare.
    public var tight = false

    /// The one rule every list of models uses: the largest size that fits with reserve. When that is too small for coding
    /// and a size that isn't just fits, that one, as the card has it. When none fits with reserve, the largest that just fits.
    public static func largest(_ profile: ModelMemoryProfile, memory: MemoryReading?) -> (tokens: Int, justFits: Bool)? {
        let states = ContextSizes.ladder(profile).map { (tokens: $0, state: ModelMemory.assess(profile, memory: memory, context: $0).state) }
        if let fits = states.last(where: { $0.state == .likelyFits }) {
            if !ContextSizes.enoughForCoding(fits.tokens, record: nil), let coding = states.first(where: { ContextSizes.enoughForCoding($0.tokens, record: nil) }), coding.state == .tight { return (coding.tokens, true) }
            return (fits.tokens, false)
        }
        return states.last { $0.state == .tight }.map { ($0.tokens, true) }
    }

    /// "Up to 64K" or "Just fits at 8K" (ContextFit.largest); else the size it spills at, when a packed conversation would
    /// fit: the coding floor, or the most it holds when that is less. Else it is too big.
    public static func of(_ profile: ModelMemoryProfile, memory: MemoryReading) -> ContextFit {
        if profile.isUnknown { return ContextFit(text: "Not known yet", tone: .unknown) }
        let sizes = ContextSizes.ladder(profile)
        if let most = largest(profile, memory: memory) {
            return ContextFit(text: (most.justFits ? "Just fits at " : "Up to ") + ModelMemory.label(most.tokens), tone: .fits, tokens: most.tokens, tight: most.justFits)
        }
        let floor = min(ContextSizes.codingFloor(), sizes.last ?? ContextSizes.smallest)
        let packed = CachePlan(kv: CachePlan.formats.last ?? CachePlan().kv).configured(profile)
        if !memory.processor, ModelMemory.assess(packed, memory: memory, context: floor).state != .tooLarge {
            return ContextFit(text: "Spills at \(ModelMemory.label(floor))", tone: .spills)
        }
        return ContextFit(text: ModelCard.tooBigChip, tone: .spills)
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

/// `keep`: the card goes back to the build that is in use.
public enum CardAction: Equatable { case load, loadAlongside, switchTo, use, reload, testSpeed, unload, keep }

public struct CardButton: Equatable {
    public var action: CardAction
    public var title: String
    public var primary: Bool
}

/// How a line on the card reads: a tick, a caution, neither, or too big for this Mac.
public enum CardTone: Equatable { case good, caution, plain, bad }

/// One of the lines under the size in view.
public struct CardLine: Equatable {
    public var tone: CardTone
    public var text: String
    public init(_ tone: CardTone, _ text: String) { self.tone = tone; self.text = text }
}

/// One size, as a chip under "Context size" and as a row of all of them.
public struct SizeChoice: Equatable, Identifiable {
    public var tokens: Int
    /// What it needs, such as "12.5 GB"; empty when that is not known.
    public var memory: String
    /// "Best fit", "Ran here before", "Short chats only", "Fits", "Just fits", "3.5 GB too big", "Most this model holds" or "Fits with
    /// nothing else open".
    public var line: String
    public var tone: CardTone
    public var selected: Bool
    public var id: Int { tokens }
    public var label: String { ModelMemory.label(tokens) }
}

/// "How should it fit?", asked only when the chosen size is too big and packing the conversation makes it fit. On a Mac
/// memory is shared, so nothing can go elsewhere: the answers are to pack it, or to load it at full accuracy anyway.
public struct FitQuestion: Equatable {
    public struct Option: Equatable, Identifiable {
        /// The cache format the answer loads with.
        public var kv: String
        public var title: String
        public var detail: String
        public var selected: Bool
        public var id: String { kv }
    }
    public var title: String
    public var options: [Option]
}

/// The size block of the card, worked out once for the view to draw.
public struct CardSizes: Equatable {
    /// "Best fit for this Mac", "Largest that fits in memory", "Suggested for this Mac", "Your choice" or "Too big for this Mac".
    public var label: String
    /// Nothing makes this size fit: the label is a warning, and the headline says what it needs.
    public var tooBig: Bool
    public var isBest: Bool
    /// "64K context", or "Needs 247.1 GB".
    public var headline: String
    /// Coding, placement, memory.
    public var lines: [CardLine]
    /// "Coding sessions need 16K or more".
    public var floorNote: String
    public var chips: [SizeChoice]
    /// Every size, for "All N context sizes".
    public var all: [SizeChoice]
    /// "All 10 context sizes".
    public var allTitle: String
    /// The model has more sizes than the chips show, so the two links are there.
    public var hasMore: Bool
    public var question: FitQuestion?
    /// "256K context", when that is the best with nothing else open and it isn't right now; empty when the answer is the same.
    public var alone = ""
    /// With nothing else open the card would say something else, if only about one of the sizes.
    public var aloneDiffers = false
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
    public static let customSize = "Custom size"
    public static let contextSizes = "Context size"
    public static let packTitle = "Pack the conversation tighter"
    public static let packDetail = "Stays on the graphics chip at full speed. Very long sessions can lose a little accuracy."
    public static let anywayTitle = "Load it at full accuracy anyway"
    public static let anywayDetail = "Uses more memory than macOS advises. It may be slow or fail."
    public static let tooBig = "Too big for this Mac's memory"
    public static let overAdvice = "Uses more memory than macOS advises"
    public static let likelyToFail = "It is likely to fail or stop responding if you load it"
    public static let loadAnyway = "Load anyway"
    /// The label, the chip and the All sizes row of a size that no packing makes fit.
    public static let tooBigChip = "Too big for this Mac"
    static let suggested = "Suggested for this Mac"
    static let yourChoice = "Your choice"
    public static let fitsAlone = "Fits with nothing else open"

    public var name: String
    public var path: String
    public var setup: CardSetup
    /// The settings it is running with; nil when it is not loaded.
    public var running: CardSetup?
    /// The model in use: its name, and its file when Mason loaded it.
    public var inUse: (name: String, path: String?)?
    public var loading = false
    public var memory: CardMemory
    /// The model's own profile, before any packing, with earlier starts at the card's settings attached.
    public var profile: ModelMemoryProfile
    /// Mason's record of the model's starts and runs here.
    public var record: ModelRecord?
    /// The name of this Mac's graphics, for the placement line; empty when it is not known.
    public var graphics: String
    /// The repository of a model that isn't downloaded; nil for one on this Mac.
    public var repository: String?
    /// False when the model's engine can't pack the conversation (a Transformers folder).
    public var packs: Bool
    /// The memory with nothing else open; nil when that gives back too little to speak of (LeastUsed).
    public var open: CardMemory?
    /// The name of the build on the card, and of another build of this very model that is in use: the two are told apart by the build,
    /// and one takes the other's place. Empty when there is none.
    public var build = "", sibling = ""

    public init(name: String, path: String, setup: CardSetup, running: CardSetup?, inUse: (name: String, path: String?)?, loading: Bool = false,
                memory: CardMemory, profile: ModelMemoryProfile, record: ModelRecord? = nil, graphics: String = "", packs: Bool = true, repository: String? = nil) {
        self.name = name; self.path = path; self.setup = setup; self.running = running; self.inUse = inUse
        self.loading = loading; self.memory = memory; self.profile = profile; self.record = record; self.graphics = graphics; self.packs = packs
        self.repository = repository
    }

    public static func == (a: ModelCard, b: ModelCard) -> Bool {
        a.name == b.name && a.path == b.path && a.setup == b.setup && a.running == b.running && a.inUse?.name == b.inUse?.name
            && a.inUse?.path == b.inUse?.path && a.loading == b.loading && a.memory == b.memory && a.profile == b.profile
            && a.record == b.record && a.graphics == b.graphics && a.packs == b.packs && a.repository == b.repository
            && a.open == b.open && a.build == b.build && a.sibling == b.sibling
    }

    public var state: CardState {
        if loading { return .loading }
        if let running {
            let changed = running != setup
            // Another build of this very model is called by its build.
            return inUse?.path == path ? .inUse(changed: changed) : .loaded(inUse: sibling.isEmpty ? inUse?.name : sibling, changed: changed)
        }
        return .notLoaded(running: inUse?.path == nil ? nil : inUse?.name)
    }

    /// Another build of this model is in use, and this one isn't loaded.
    var besideSibling: Bool {
        guard !sibling.isEmpty, case .notLoaded = state else { return false }
        return true
    }

    public var stateLine: String {
        if besideSibling { return ModelCard.buildInUse(sibling) }
        if let repository { return HubCardWords.place(repository) }
        switch state {
        case .notLoaded(nil): return "Not loaded"
        case .notLoaded(let other?): return "Not loaded · \(other) is running"
        case .loading: return "Loading"
        case .inUse: return "Ready"
        case .loaded(nil, _): return "Loaded"
        case .loaded(let other?, _): return "Loaded · \(other) is in use"
        }
    }

    /// The state with, for the model in use, the speed measured here: "Ready · 131 tok/s", or "Ready · testing speed"
    /// while Test speed runs.
    public func stateLine(testingSpeed: Bool) -> String {
        guard repository == nil, case .inUse = state else { return stateLine }
        return stateLine + ModelSpeed.mark(testing: testingSpeed, record: record)
    }

    /// A size that nothing makes fit can still be loaded, but not with the button that invites it. A model that isn't
    /// downloaded has nothing to load.
    public var buttons: [CardButton] {
        if besideSibling {
            // One that isn't here yet has its Get in the place of the switch.
            let change = CardButton(action: .switchTo, title: "Switch to " + build, primary: !tooBig), keep = CardButton(action: .keep, title: "Keep " + sibling, primary: false)
            return repository == nil ? [change, keep] : [keep]
        }
        if repository != nil { return [] }
        guard tooBig else { return usualButtons }
        return usualButtons.map { button in
            [.load, .switchTo, .reload].contains(button.action) ? CardButton(action: button.action, title: ModelCard.loadAnyway, primary: false) : button
        }
    }
    private var usualButtons: [CardButton] {
        let reload = CardButton(action: .reload, title: "Reload at \(ModelMemory.label(setup.context))", primary: true)
        let unload = CardButton(action: .unload, title: "Unload", primary: false)
        switch state {
        case .notLoaded(nil): return [CardButton(action: .load, title: "Load model", primary: true)]
        case .notLoaded: return [CardButton(action: .loadAlongside, title: "Load alongside", primary: false), CardButton(action: .switchTo, title: "Switch to this model", primary: true)]
        case .loading: return []
        case .inUse(let changed): return (changed ? [reload] : []) + [CardButton(action: .testSpeed, title: "Test speed", primary: false), unload]
        case .loaded(_, let changed): return [unload, changed ? reload : CardButton(action: .use, title: "Use this model", primary: true)]
        }
    }

    public var remembers: String { repository != nil ? HubCardWords.foot : "Mason places the model for you and remembers your choice for \(name)." }

    // MARK: the numbers

    /// The loaded models that stop before this one is loaded with the settings on the card.
    var stopping: [String] {
        if case .notLoaded = state, let other = inUse?.path { return [path, other] }
        return [path]
    }
    var free: Int64 { memory.free(stopping: stopping) }
    var reading: MemoryReading { memory.reading(stopping: stopping) }
    /// The other models Mason has loaded.
    var others: [LoadedUse] { memory.loaded.filter { $0.path != path } }

    /// The profile as a cache format loads it. Earlier starts were read for the card's own settings only.
    func plan(_ kv: String) -> ModelMemoryProfile {
        if kv == CachePlan().kv, !setup.packed { return profile }
        var planned = CachePlan(kv: kv).configured(profile)
        if kv != setup.cache.kv { planned.observations = [] }
        return planned
    }

    /// The profile and the memory for the settings on the card, where the model runs.
    var viewProfile: ModelMemoryProfile { setup.cpu ? profile.onProcessor : plan(setup.cache.kv) }
    var viewMemory: CardMemory { setup.cpu ? memory.system : memory }
    var viewFree: Int64 { viewMemory.free(stopping: stopping) }

    func need(_ context: Int, kv: String = CachePlan().kv) -> Int64? {
        ModelMemory.assess(plan(kv), memory: nil, context: context).lowGiB.map { Int64(bounded: $0 * ModelMemory.gib) }
    }
    /// What the model takes: measured while it runs as the card says, estimated otherwise, with its own prediction layers
    /// when they will be used.
    var taken: Int64? {
        if let running, running == setup, let use = memory.loaded.first(where: { $0.path == path }) { return use.bytes }
        let profile = viewProfile.predicting(in: viewMemory.reading(stopping: stopping), context: setup.context)
        return ModelMemory.assess(profile, memory: nil, context: setup.context).lowGiB.map { Int64(bounded: $0 * ModelMemory.gib) }
    }

    // MARK: sizes

    /// Every size of the model, and the one on the card when it is a custom one.
    public var sizes: [Int] { Array(Set(ContextSizes.ladder(profile) + [setup.context])).sorted() }

    /// Best fit as Mason places the model: all on the graphics, at full accuracy.
    public var best: ContextSizes.Best { ContextSizes.bestFit(profile, memory: reading, record: record) }

    /// The number in "Coding sessions need 16K or more".
    public var codingFloor: Int { ContextSizes.codingFloor(ContextSizes.ladder(profile), record: record) }

    /// By how many bytes an assessed size is too big for the memory free now; nil when it is not.
    static func over(_ fit: FitAssessment) -> Int64? {
        guard fit.state == .tooLarge else { return nil }
        return max(1, Int64(bounded: ((fit.lowGiB ?? fit.weightsGiB) - (fit.freeGiB ?? 0)) * ModelMemory.gib))
    }

    /// The fit choice as the command line prints it for a size that is too big: the packing that makes it fit, or that
    /// nothing does. nil when the size is not too big.
    public static func fitChoice(_ tokens: Int, profile: ModelMemoryProfile, memory: MemoryReading, cache: CachePlan, packs: Bool) -> String? {
        func bytes(_ plan: CachePlan) -> Int64? { over(ModelMemory.assess(plan.configured(profile), memory: memory, context: tokens)) }
        guard let over = bytes(cache) else { return nil }
        let size = ModelMemory.label(tokens), amount = ModelsWords.gb(over)
        if packs, !memory.processor, cache.kv == CachePlan().kv, let kv = CachePlan.formats.first(where: { $0 != cache.kv && bytes(CachePlan(kv: $0, layers: cache.layers)) == nil }) {
            return "\(size) is \(amount) too big for this Mac's memory. Add --kv \(kv) to pack the conversation tighter, which fits."
        }
        return "\(tooBig): \(size) needs \(amount) more."
    }

    enum Verdict: Equatable {
        case fits, ran, tight, unknown
        /// By how many bytes.
        case tooBig(Int64)
        var sits: Bool { self == .fits || self == .ran || self == .tight }
    }

    /// One size against the memory free now, with the conversation kept in `kv`.
    func verdict(_ tokens: Int, kv: String = CachePlan().kv) -> Verdict { verdict(tokens, planned: plan(kv), reading: reading) }
    func verdict(_ tokens: Int, planned: ModelMemoryProfile, reading: MemoryReading) -> Verdict {
        let fit = ModelMemory.assess(planned, memory: reading, context: tokens)
        // Fit never goes backwards: a size reads as fitting when it, or any larger size, is known or estimated to fit.
        let sits = ContextAdvice.fits(tokens, profile: planned, memory: reading, record: record)
        if !sits, let bytes = ModelCard.over(fit) { return .tooBig(bytes) }
        if FitObservation.evidence(planned, tokens) != nil || ContextAdvice.started(record?.contexts[String(tokens)]) { return .ran }
        if sits { return .fits }
        return fit.lowGiB == nil ? .unknown : .tight
    }

    /// The size on the card, with its settings. One that is running as the card says is not too big, whatever is free.
    var viewVerdict: Verdict {
        let verdict = self.verdict(setup.context, planned: viewProfile, reading: viewMemory.reading(stopping: stopping))
        if case .tooBig = verdict, let running, running == setup { return .tight }
        return verdict
    }
    /// The size on the card is too big for this Mac, and packing the conversation doesn't help.
    public var tooBig: Bool {
        guard case .tooBig = viewVerdict else { return false }
        return setup.byHand || pack(for: setup.context) == nil
    }

    /// The first way of packing the conversation (q8_0, then q4_0) that makes a size fit; nil when none does or the
    /// engine can't pack.
    func pack(for tokens: Int) -> String? {
        guard packs, !memory.processor else { return nil }
        return CachePlan.formats.filter { $0 != CachePlan().kv }.first { verdict(tokens, kv: $0).sits }
    }

    /// The settings after a size is picked on the card: Mason places the model again. The conversation is packed only
    /// when the size is too big without it, which is the first answer to the fit question.
    public func choosing(_ tokens: Int) -> CardSetup {
        var kv = CachePlan().kv
        if case .tooBig = verdict(tokens), let packed = pack(for: tokens) { kv = packed }
        return CardSetup(context: tokens, cache: CachePlan(kv: kv))
    }

    /// The settings after the fit question is answered: the conversation packed as the option says, or at full accuracy.
    public func answering(_ kv: String) -> CardSetup { CardSetup(context: setup.context, cache: CachePlan(kv: kv)) }

    /// A typed custom size: the settings it gives, or why not ("Qwen holds up to 128K.").
    public func custom(_ text: String) -> (setup: CardSetup?, problem: String?) {
        switch ContextSizes.custom(text, name: name, profile: profile) {
        case .size(let tokens): return (choosing(tokens), nil)
        case .unreadable(let why), .tooBig(let why): return (nil, why)
        }
    }

    /// The same card with nothing else open; nil when there is nothing to say about that.
    private var aloneCard: ModelCard? {
        guard let open else { return nil }
        var other = self
        other.open = nil; other.memory = open
        return other
    }
    /// Too big right now, and it would fit with nothing else open.
    private func freed(_ tokens: Int, _ alone: ModelCard?) -> Bool {
        guard let alone, case .tooBig = verdict(tokens) else { return false }
        let then = alone.verdict(tokens)
        return then == .fits || then == .ran
    }
    /// What a size's chip and row say, right now or freed with nothing else open.
    private func choice(_ tokens: Int, best: ContextSizes.Best, alone: ModelCard?) -> SizeChoice {
        var choice = self.choice(tokens, best: best)
        if tokens != best.tokens, freed(tokens, alone) { choice.line = ModelCard.fitsAlone; choice.tone = .plain }
        return choice
    }

    func choice(_ tokens: Int, best: ContextSizes.Best) -> SizeChoice {
        let need = self.need(tokens).map(ModelsWords.gb) ?? "", selected = tokens == setup.context
        let verdict = self.verdict(tokens)
        var over = false
        if case .tooBig = verdict { over = true }
        // Nothing makes it fit, whichever size it is.
        if over, pack(for: tokens) == nil { return SizeChoice(tokens: tokens, memory: need, line: ModelCard.tooBigChip, tone: .bad, selected: selected) }
        if tokens == best.tokens {
            if over { return SizeChoice(tokens: tokens, memory: need, line: "Suggested", tone: .caution, selected: selected) }
            let onProcessor = best.largest ? "Largest that fits" : "Suggested"
            return SizeChoice(tokens: tokens, memory: need, line: memory.processor ? onProcessor : "Best fit", tone: .good, selected: selected)
        }
        if profile.contextDeclared, tokens == profile.maxContext {
            return SizeChoice(tokens: tokens, memory: need, line: "Most this model holds", tone: over ? .caution : .plain, selected: selected)
        }
        let enough = ContextSizes.enoughForCoding(tokens, record: record)
        switch verdict {
        case .tooBig(let bytes):
            // Packing makes it fit: the amount, as the question says it.
            return SizeChoice(tokens: tokens, memory: need, line: "\(ModelsWords.gb(bytes)) too big", tone: .caution, selected: selected)
        case .tight: return SizeChoice(tokens: tokens, memory: need, line: "Just fits", tone: .caution, selected: selected)
        case .unknown: return SizeChoice(tokens: tokens, memory: need, line: "Not known yet", tone: .plain, selected: selected)
        case .ran: return SizeChoice(tokens: tokens, memory: need, line: "Ran here before", tone: .plain, selected: selected)
        case .fits: return SizeChoice(tokens: tokens, memory: need, line: enough ? "Fits" : "Short chats only", tone: .plain, selected: selected)
        }
    }

    /// Where the model runs, in the second line. A model placed by hand in the command line says what was chosen.
    var placement: CardLine {
        // An Intel Mac has nothing faster to compare it with.
        if memory.processor { return viewVerdict == .unknown ? CardLine(.plain, "Runs on the processor. Its memory is measured when it loads.") : CardLine(.good, "Runs on the processor") }
        if setup.cpu { return CardLine(.caution, "Runs on the processor, slowest") }
        if setup.cache.layers > 0 {
            let layers = profile.blocks > 0 ? "\(setup.cache.layers) of \(profile.blocks) layers" : "\(setup.cache.layers) layers"
            return CardLine(.caution, layers + " on the graphics, placed by hand")
        }
        let place = graphics.isEmpty ? "the graphics" : "your \(graphics)"
        switch viewVerdict {
        case .tooBig: return CardLine(.caution, ModelCard.overAdvice)
        case .tight: return CardLine(.caution, "All on \(place), " + (setup.packed ? "conversation packed tighter" : "with little room to spare"))
        case .unknown: return CardLine(.plain, "All on \(place). Its memory is measured when it loads.")
        case .fits, .ran: return CardLine(.good, "All on \(place), " + (setup.packed ? "conversation packed tighter" : "full speed"))
        }
    }

    /// "12.5 of 24.0 GB shared memory": what the model takes of what models may use on this Mac. On the processor it is
    /// "system memory". A size too big for the graphics says only what it takes: "164.7 GB of shared memory in all".
    var memoryLine: CardLine {
        guard let taken else {
            return CardLine(.plain, "\(ModelsWords.gb(Int64(bounded: profile.weightBytes))) for the model. Its context is measured when it loads.")
        }
        let amount = ModelsWords.gb(taken), all = ModelsWords.gb(viewMemory.ceiling), kind = viewMemory.processor ? "system memory" : "shared memory"
        if case .tooBig = viewVerdict { return CardLine(.caution, "\(amount) of \(kind) in all") }
        let text = (amount.hasSuffix(" GB") && all.hasSuffix(" GB") ? String(amount.dropLast(3)) : amount) + " of " + all + " " + kind
        return CardLine(taken <= viewFree ? .good : .caution, text)
    }

    /// What a size that is too big needs: its estimate, or at least its weights when it has none.
    var needsLine: String {
        taken.map { "Needs \(ModelsWords.gb($0))" } ?? "Needs more than \(ModelsWords.gb(Int64(bounded: profile.weightBytes)))"
    }

    func label(_ best: ContextSizes.Best) -> String {
        if tooBig { return ModelCard.tooBigChip }
        guard setup.context == best.tokens, !setup.byHand || memory.processor, !besideSibling else { return ModelCard.yourChoice }
        if !best.sits { return ModelCard.suggested }
        guard memory.processor else { return "Best fit for this Mac" }
        return best.largest ? "Largest that fits in memory" : ModelCard.suggested
    }

    /// What a model that was squeezed too far says, whatever its context (docs/design/repeating-replies.md §2).
    public static let squeezedTooFar = "Squeezed too far to follow instructions. Try a 4-bit size."
    static func codingLine(_ tokens: Int, record: ModelRecord?, profile: ModelMemoryProfile) -> CardLine {
        if profile.squeezedTooFar { return CardLine(.caution, squeezedTooFar) }
        return ContextSizes.enoughForCoding(tokens, record: record) ? CardLine(.good, "Enough for coding sessions") : CardLine(.caution, "Small for coding. Short chats only.")
    }

    /// The size in view, the chips, every size and the fit question.
    public var sizeView: CardSizes {
        let best = self.best, tokens = setup.context, all = sizes
        let coding = ModelCard.codingLine(tokens, record: record, profile: profile)
        let shown = ContextSizes.chips(ContextSizes.ladder(profile), best: best.tokens, chosen: tokens)
        var question: FitQuestion?
        if !setup.byHand, !self.tooBig, case .tooBig(let bytes) = verdict(tokens), let packed = pack(for: tokens) {
            question = FitQuestion(title: "\(ModelMemory.label(tokens)) is \(ModelsWords.gb(bytes)) too big for this Mac's memory. How should it fit?",
                                   options: [FitQuestion.Option(kv: packed, title: ModelCard.packTitle, detail: ModelCard.packDetail, selected: setup.packed),
                                             FitQuestion.Option(kv: CachePlan().kv, title: ModelCard.anywayTitle, detail: ModelCard.anywayDetail, selected: !setup.packed)])
        }
        let tooBig = self.tooBig, card = aloneCard, open = card?.best
        // The answer is another one when a size fits that doesn't now, or a larger one is the best.
        let differs = open.map { $0.sits && ($0.tokens != best.tokens || !best.sits) } == true
        let label = differs ? ModelCard.when(self.label(best), alone: false) : self.label(best)
        let lines = tooBig ? [CardLine(.caution, "This Mac has \(ModelsWords.gb(viewFree)) free for a model"), CardLine(.caution, ModelCard.likelyToFail)]
            : [coding, placement, memoryLine]
        return CardSizes(label: label, tooBig: tooBig, isBest: tokens == best.tokens && best.sits && !setup.byHand,
                         headline: tooBig ? needsLine : "\(ModelMemory.label(tokens)) context", lines: lines,
                         floorNote: "Coding sessions need \(ModelMemory.label(codingFloor)) or more",
                         chips: shown.map { choice($0, best: best, alone: card) }, all: all.map { choice($0, best: best, alone: card) },
                         allTitle: "All \(all.count) context sizes", hasMore: all.count > shown.count, question: question,
                         alone: differs ? open.map { ModelMemory.label($0.tokens) + " context" } ?? "" : "",
                         aloneDiffers: differs || all.contains { freed($0, card) })
    }

    // MARK: another build, and nothing else open (docs/design/model-pages.md, sections 1 and 5)

    /// "Q4_K_M is in use".
    public static func buildInUse(_ used: String) -> String { used + " is in use" }
    /// "Q4_K_M keeps running until you switch. Mason unloads it first, then loads IQ3_XXS."
    public static func keepsRunning(_ used: String, _ next: String, here: Bool) -> String {
        used + " keeps running until you switch." + (here ? " Mason unloads it first, then loads \(next)." : "")
    }
    /// The sentence under the bar while another build of the model is in use; nil otherwise.
    public var siblingNote: String? { besideSibling ? ModelCard.keepsRunning(sibling, build, here: repository == nil) : nil }
    /// "2 of 10 builds are on this computer"; empty when there is only the one that is here. `all` is nil until the list was read.
    public static func buildsHere(_ here: Int, _ all: Int?) -> String {
        if let all, all > 1 { return "\(here) of \(all) builds \(here == 1 ? "is" : "are") on this computer" }
        return here > 1 ? "\(here) builds are on this computer" : ""
    }
    /// The words over the headline when the answer is another one with nothing else open: they say which one it is.
    public static func when(_ label: String, alone: Bool) -> String {
        [" for this computer", " for this Mac"].reduce(label) { $0.replacingOccurrences(of: $1, with: alone ? " with nothing else open" : " right now") }
    }

    // MARK: exact needs

    /// The next size to have the engine work out (ModelNeeds), of those not known yet: the one in view, the other chips,
    /// both ways the fit question may be answered, then every other size. nil when all are known. `failed` holds the
    /// formats the engine couldn't answer for.
    public func nextNeed(failed: Set<String> = []) -> (name: String, tokens: Int)? {
        let usual = memory.processor ? ModelNeeds.processorName : CachePlan().kv, view = setup.cpu ? ModelNeeds.processorName : usual
        let chips = ContextSizes.chips(ContextSizes.ladder(profile), best: best.tokens, chosen: setup.context)
        var wanted = [(view, setup.context), (usual, setup.context)]
        if packs, !memory.processor {
            if setup.packed { wanted.insert((setup.cache.kv, setup.context), at: 0) }
            if case .tooBig = verdict(setup.context) { wanted += CachePlan.formats.map { ($0, setup.context) } }
        }
        wanted += (chips + sizes).map { (usual, $0) }
        return wanted.first { !failed.contains($0.0) && profile.needs[$0.0]?[$0.1] == nil }.map { (name: $0.0, tokens: $0.1) }
    }

    // MARK: the memory bar

    /// The bar, left to right: other apps, the model, its context, then any other loaded model.
    public var bar: [BarPart] {
        var parts: [BarPart] = []
        let memory = viewMemory
        if memory.others > 0 { parts.append(BarPart(kind: .others, label: "Other apps", bytes: memory.others, live: false)) }
        let live = running == setup
        if let taken {
            let context = min(taken, Int64(bounded: viewProfile.kvBytesPerToken * Double(setup.context)))
            parts.append(BarPart(kind: .model, label: name, bytes: taken - context, live: live))
            if context > 0 { parts.append(BarPart(kind: .context, label: "\(ModelMemory.label(setup.context)) context", bytes: context, live: live)) }
        } else {
            parts.append(BarPart(kind: .model, label: name, bytes: Int64(bounded: profile.weightBytes), live: live))
        }
        parts += others.map { BarPart(kind: .loaded, label: $0.name, bytes: $0.bytes, live: true) }
        return parts
    }
    /// What the whole bar stands for: what models may use on this Mac, or everything on it when that is more.
    public var barTotal: Int64 { max(viewMemory.ceiling, bar.reduce(0) { $0 + $1.bytes }) }

    /// The sentence under the bar: that the graphics share this Mac's memory, what other apps are using of it, and what
    /// another loaded model adds. A size too big for the graphics says how much they can use. It never reports zero of
    /// anything, and on the processor it says nothing about graphics.
    public var barNote: String? {
        if besideSibling { return nil }
        var said: [String] = []
        let memory = viewMemory
        if memory.processor {
            if memory.others > 0 { said.append("Other apps are using \(ModelsWords.gb(memory.others)) of system memory.") }
        } else if !tooBig, case .tooBig = viewVerdict {
            return (graphics.isEmpty ? "The graphics" : "Your \(graphics)") + " can use up to \(ModelsWords.gb(memory.ceiling)) of this Mac's memory."
        } else {
            said.append(graphics.isEmpty ? "The graphics share this Mac's memory." : "Your \(graphics) shares this Mac's memory.")
            if memory.others > 0 { said.append("Other apps are using \(ModelsWords.gb(memory.others)) of it.") }
        }
        if let taken, !others.isEmpty {
            let together = taken + others.reduce(Int64(0)) { $0 + $1.bytes }
            let lead = others.count == 1 ? "Both together" : "All together"
            said.append("\(lead): \(ModelsWords.gb(together)), which \(together + memory.others <= memory.ceiling ? "fits" : "doesn't fit").")
        }
        return said.isEmpty ? nil : said.joined(separator: " ")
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
    public static let unreadable = "Couldn't read what it can do"

    /// What the model's file declares. One that declares nothing says so; nothing is guessed from its name.
    public static func of(_ declared: DeclaredAbilities?) -> [AbilityMark] {
        var marks: [AbilityMark] = []
        // Not the same as a file that was read and says nothing. The engine's own answer takes its place once it has run.
        if let declared, declared.unreadable == true {
            marks.append(AbilityMark(has: false, text: unreadable))
            if ModelAbilities.readsImages(server: nil, file: declared) { marks.append(AbilityMark(has: true, text: "Reads images")) }
            return marks
        }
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
        if model.role == .projector { return ModelMemory.companion(URL(fileURLWithPath: model.path)).vision ? "Yes" : "No" }
        guard let declared else { return "Doesn't say" }
        if ModelAbilities.readsImages(server: nil, file: declared) { return "Yes" }
        if declared.unreadable == true { return "Couldn't read" }
        return declared.vision == false || declared.architecture != nil ? "No" : "Doesn't say"
    }
}
