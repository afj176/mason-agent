import Foundation

// Discover without a window or the network (docs/design/discover.md). The app and the command line on every platform
// follow the same rules; shared/discover/rules.json holds the examples each one's tests run.

/// One result a model's page on Hugging Face holds for a benchmark.
public struct DiscoverScore: Codable, Equatable {
    public var dataset: String
    public var task: String
    public var value: Double
    public var verified: Bool
    public var notes: String
    public init(_ dataset: String, _ task: String, _ value: Double, verified: Bool = false, notes: String = "") {
        self.dataset = dataset; self.task = task; self.value = value; self.verified = verified; self.notes = notes
    }
    public var key: String { dataset + "|" + task }
}

/// A model on Discover: everything Hugging Face says about it, with its copies grouped (section 2). How it fits is never
/// kept here: it is worked out each time it is shown.
public struct DiscoverModel: Codable, Equatable, Identifiable {
    public var id: String
    public var created: Date?
    public var task = ""
    public var license = ""
    public var parameters: Int64 = 0
    public var downloads: Int64 = 0
    public var trending = 0.0
    public var builds = 0
    public var fineTunes = 0
    public var addOns = 0
    public var speedHelpers = 0
    /// The maker's own words, whole sentences from its page.
    public var words = ""
    public var scores: [DiscoverScore] = []
    public var tools: Bool?
    public var thinks: Bool?
    public var images: Bool?
    public var audio: Bool?
    public var context: Int?
    public var architecture = ""
    /// The repository its builds come from (section 3); nil when there is no GGUF of it.
    public var build: HubRepository?
    public init(_ id: String) { self.id = id }

    public var maker: String { Discover.owner(id) }
    public var buildMaker: String { build.map { Discover.owner($0.id) } ?? "" }
    /// What a build downloads: its weights and, when the model reads images, the file that lets it. A file from elsewhere is
    /// its own size.
    public func bytes(_ build: HubBuild) -> Int64 {
        guard let own = self.build, own.builds.contains(where: { $0.file == build.file && $0.bytes == build.bytes }) else { return build.bytes }
        return build.bytes + (own.projectorForDownload?.bytes ?? 0)
    }
}

public struct DiscoverMaker: Codable, Equatable {
    public var name: String
    public var picture: String
    public init(_ name: String, picture: String) { self.name = name; self.picture = picture }
}

/// The day's list as read from Hugging Face.
public struct DiscoverDay: Codable, Equatable {
    public var at: Date
    public var models: [DiscoverModel]
    /// By the owner's name in lower case.
    public var makers: [String: DiscoverMaker]
    public var codingKey: String
    public var codingName: String
    public init(at: Date, models: [DiscoverModel], makers: [String: DiscoverMaker] = [:], codingKey: String = "", codingName: String = "") {
        self.at = at; self.models = models; self.makers = makers; self.codingKey = codingKey; self.codingName = codingName
    }
}

/// What someone asked for in the search box, read into filters (section 7).
public struct DiscoverAsk: Equatable {
    public var name = ""
    /// An exact repository from a pasted link or owner/name.
    public var repository = ""
    public var maker = ""
    public var quant = ""
    public var underGb: Double?
    public var context: Int?
    public var fits = false
    public var images = false
    public var audio = false
    public var tools = false
    public var thinks = false
    public var coding = false
    public var new = false
    public init() {}
    public var anyNeed: Bool { underGb != nil || context != nil || fits || images || audio || tools || thinks || coding || new }
    public var isEmpty: Bool { !anyNeed && name.isEmpty && repository.isEmpty && maker.isEmpty && quant.isEmpty }
    /// The same ask with something changed.
    public func with(_ change: (inout DiscoverAsk) -> Void) -> DiscoverAsk { var other = self; change(&other); return other }
}

public enum DiscoverOrder: String, CaseIterable, Identifiable {
    case bestMatch = "Best match", trending = "Trending", newest = "Newest", mostDownloaded = "Most downloaded", smallest = "Smallest"
    public var id: String { rawValue }
}

/// Where a model sits. A Mac's memory is shared (model-fit.md, section 5): a model is wholly in it or it is too big, so
/// there is no "part in system memory" here.
public enum DiscoverPlace: Equatable { case graphics, tooBig, noBuild, needsAccess, needsEngine }

/// How a model sits on this Mac now. `room` is the context it is shown at.
public struct DiscoverFit: Equatable {
    public static let inUse = "In use", onThisComputer = "On this computer"
    public var place: DiscoverPlace
    public var build: HubBuild?
    /// What the build downloads.
    public var bytes: Int64 = 0
    public var room: Int?
    public var needGiB = 0.0
    /// "In use" or "On this computer" when a file of the model is here, else empty.
    public var here = ""
    /// It fits with no room to spare (the card's "Just fits").
    public var tight = false
    /// An Intel Mac: the model runs on the processor.
    public var processor = false
    public init(_ place: DiscoverPlace, build: HubBuild? = nil, bytes: Int64 = 0, room: Int? = nil, needGiB: Double = 0) {
        self.place = place; self.build = build; self.bytes = bytes; self.room = room; self.needGiB = needGiB
    }
    public var wholly: Bool { place == .graphics }
    public var enough: Bool { wholly && (room ?? 0) >= ContextSizes.codingFloor() }
    public var text: String {
        if !here.isEmpty { return here + (here == DiscoverFit.inUse ? room.map { ", " + ContextSizes.label($0) + " context" } ?? "" : "") }
        switch place {
        case .graphics: return ContextSizes.label(room ?? 0) + " context"
        case .tooBig: return "Too big, needs \(Int(needGiB.rounded())) GB"
        case .needsAccess: return "Needs access"
        case .needsEngine: return "Needs a newer llama.cpp"
        case .noBuild: return "No build to run yet"
        }
    }
    public var tone: CardTone {
        if !here.isEmpty { return .good }
        switch place {
        case .graphics: return .good
        case .tooBig: return .bad
        case .needsAccess, .needsEngine: return .caution
        case .noBuild: return .plain
        }
    }
}

/// A model with how it sits here, and what it misses of what was asked.
public struct DiscoverHit: Equatable, Identifiable {
    public var model: DiscoverModel
    public var fit: DiscoverFit
    public var miss: String
    public init(_ model: DiscoverModel, _ fit: DiscoverFit, miss: String = "") { self.model = model; self.fit = fit; self.miss = miss }
    public var id: String { model.id }
}

/// A regular expression, compiled once.
enum DiscoverRx {
    private static let lock = NSLock()
    private static var known: [String: NSRegularExpression] = [:]
    static func of(_ pattern: String, _ any: Bool = true) -> NSRegularExpression {
        lock.lock(); defer { lock.unlock() }
        let key = (any ? "i" : "c") + pattern
        if let found = known[key] { return found }
        let made = try! NSRegularExpression(pattern: pattern, options: any ? [.caseInsensitive] : [])
        known[key] = made
        return made
    }
    static func first(_ text: String, _ pattern: String, any: Bool = true) -> [String?]? {
        guard let match = of(pattern, any).firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) else { return nil }
        return (0..<match.numberOfRanges).map { Range(match.range(at: $0), in: text).map { String(text[$0]) } }
    }
    static func has(_ text: String, _ pattern: String, any: Bool = true) -> Bool { first(text, pattern, any: any) != nil }
    static func replace(_ text: String, _ pattern: String, _ with: String, any: Bool = true) -> String {
        of(pattern, any).stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: with)
    }
    static func split(_ text: String, _ pattern: String, any: Bool = false) -> [String] {
        var parts: [String] = [], at = text.startIndex
        for match in of(pattern, any).matches(in: text, range: NSRange(text.startIndex..., in: text)) {
            guard let range = Range(match.range, in: text) else { continue }
            parts.append(String(text[at..<range.lowerBound])); at = range.upperBound
        }
        return parts + [String(text[at...])]
    }
}

public enum Discover {
    public static let smallGb = 10.0, longContext = 262_144, newDays = 30.0
    /// What a build needs, from a file's header; nil leaves the estimate from its size.
    public typealias Known = (DiscoverModel, HubBuild) -> ModelMemoryProfile?

    /// The items by what `keys` gives, the largest first; equal ones keep the order they came in.
    static func ranked<T>(_ items: [T], _ keys: (T) -> [Double]) -> [T] {
        items.enumerated().map { (index: $0.offset, item: $0.element, keys: keys($0.element)) }.sorted { a, b in
            for (one, other) in zip(a.keys, b.keys) where one != other { return one > other }
            return a.index < b.index
        }.map(\.item)
    }
    private static func one(_ yes: Bool) -> Double { yes ? 1 : 0 }
    static func gigabytes(_ bytes: Int64) -> Double { Double(bytes) / ModelMemory.gib }
    /// "20", "12.5".
    static func short(_ value: Double) -> String { value == value.rounded() ? String(Int(value)) : String(format: "%.1f", value) }

    // MARK: names (section 2)

    static func repo(_ id: String) -> String { id.firstIndex(of: "/").map { String(id[id.index(after: $0)...]) } ?? id }
    static func owner(_ id: String) -> String { id.firstIndex(of: "/").map { String(id[..<$0]) } ?? "" }
    private static func same(_ a: String, _ b: String) -> Bool { a.caseInsensitiveCompare(b) == .orderedSame }

    /// "Qwen/Qwen4-35B-A3B" is "Qwen4 35B".
    public static func title(_ id: String) -> String {
        repo(id).split { "-_ ".contains($0) }.enumerated()
            .filter { $0.offset == 0 || !DiscoverRx.has(String($0.element), #"^(gguf|it|instruct|hf|bf16|fp?16|fp?32|fp8|a\d+(\.\d+)?b)$"#) }.map { String($0.element) }.joined(separator: " ")
    }
    /// The names of one list: models that would read the same keep their full names.
    public static func titles(_ ids: [String]) -> [String: String] {
        let counts = Dictionary(grouping: Set(ids.map { $0.lowercased() }), by: title).mapValues(\.count)
        return Dictionary(uniqueKeysWithValues: Set(ids).map { id in
            (id, (counts[title(id.lowercased())] ?? 0) > 1 ? repo(id).replacingOccurrences(of: "-", with: " ").replacingOccurrences(of: "_", with: " ") : title(id))
        })
    }
    /// "30B", "1.7B", "350M"; empty when Hugging Face doesn't say.
    public static func weight(_ parameters: Int64) -> String {
        guard parameters > 0 else { return "" }
        let billions = Double(parameters) / 1e9
        if parameters >= 10_000_000_000 { return "\(Int(billions.rounded()))B" }
        if parameters >= 1_000_000_000 { return short((billions * 10).rounded() / 10) + "B" }
        return "\(Int((Double(parameters) / 1e6).rounded()))M"
    }
    /// "41.2M", "267K", "812".
    public static func count(_ n: Int64) -> String {
        n >= 1_000_000 ? String(format: "%.1fM", Double(n) / 1e6) : n >= 1000 ? "\(Int((Double(n) / 1e3).rounded()))K" : String(n)
    }
    private static let calendar: Calendar = { var utc = Calendar(identifier: .gregorian); utc.timeZone = TimeZone(identifier: "UTC") ?? utc.timeZone; return utc }()
    private static let months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"]
    /// "this week", "this month", "last month", then "March 2026".
    public static func age(_ created: Date?, now: Date) -> String {
        guard let created else { return "" }
        if now.timeIntervalSince(created) < 7 * 86400 { return "this week" }
        let at = calendar.dateComponents([.year, .month], from: created), today = calendar.dateComponents([.year, .month], from: now)
        let passed = (today.year! - at.year!) * 12 + today.month! - at.month!
        return passed <= 0 ? "this month" : passed == 1 ? "last month" : "\(months[at.month! - 1]) \(at.year!)"
    }
    /// "21 Dec", in this Mac's own time zone.
    static func day(_ date: Date) -> String {
        let parts = Calendar.current.dateComponents([.day, .month], from: date)
        return "\(parts.day!) \(months[parts.month! - 1].prefix(3))"
    }
    public static func isNew(_ m: DiscoverModel, now: Date) -> Bool { m.created.map { now.timeIntervalSince($0) <= newDays * 86400 } ?? false }
    /// "apache-2.0" is "Apache 2.0", "mit" is "MIT".
    public static func licence(_ license: String) -> String {
        if license.isEmpty { return "Not stated" }
        if same(license, "other") { return "Its own terms" }
        return license.split { "-_".contains($0) }.map { word in
            word.count <= 3 && !word.contains(where: \.isNumber) ? word.uppercased() : word.prefix(1).uppercased() + word.dropFirst()
        }.joined(separator: " ")
    }

    // MARK: grouping (section 2)

    /// What a repository was made from, as Hugging Face says.
    public struct Parent: Equatable {
        public var relation: String
        public var models: [String]
        public init(_ relation: String, _ models: [String]) { self.relation = relation; self.models = models }
    }
    static func named(_ id: String, _ words: [String]) -> Bool {
        let name = repo(id).lowercased()
        return !words.isEmpty && words.allSatisfy { name.contains($0.lowercased()) }
    }
    /// The words name it or whoever made it.
    static func found(_ id: String, _ words: [String]) -> Bool { !words.isEmpty && words.allSatisfy { id.lowercased().contains($0.lowercased()) } }
    /// The model a repository belongs to. `parent` reads another repository's parent (nil when it can't be read).
    public static func root(_ id: String, made: Parent?, words: [String], parent: (String) async throws -> Parent?) async rethrows -> String {
        var id = id, made = made, seen: Set<String> = [id.lowercased()]
        for _ in 0..<6 {
            guard let from = made, from.models.count == 1 else { return id }
            let up = from.models[0]
            let ownTune = from.relation == "finetune" && same(owner(up), owner(id))
            // The same model saved again in another precision by its maker is no model of its own.
            if ownTune && !plainCopy(id, of: up) || named(id, words) && !named(up, words) || found(id, words) && !found(up, words) && !plainCopy(id, of: up) { return id }
            guard seen.insert(up.lowercased()).inserted else { return id }
            made = try await parent(up); id = up
        }
        return id
    }
    public static func chats(_ task: String) -> Bool { ["", "text-generation", "image-text-to-text", "any-to-any", "audio-text-to-text", "video-text-to-text"].contains(task) }

    /// A small model that only makes another one faster: a speed helper, never a model of its own.
    public static func helper(_ id: String, tags: [String]) -> Bool {
        tags.contains { same($0, "draft-model") } || repo(id).split { "-_.".contains($0) }.contains { DiscoverRx.has(String($0), #"^(draft|drafter|speculator|eagle\d?|dflash\d?)$"#) }
    }

    // MARK: builds (section 3)

    /// The build's name is the model's name plus only words about size and format.
    public static func plainCopy(_ build: String, of model: String) -> Bool {
        let name = repo(build).lowercased(), root = repo(model).lowercased(), maker = owner(build).lowercased()
        guard let at = name.range(of: root) else { return false }
        return (name[..<at.lowerBound] + " " + name[at.upperBound...]).split { "-_. ".contains($0) }.allSatisfy {
            $0 == maker || DiscoverRx.has(String($0), #"^([a-z0-9]|xs|xl|xxl|nl|ud|gguf|i1|imatrix|imat|(iq|q|tq)\d+|bf16|f16|f32|fp8|qat|unquantized|\d+bit)$"#)
        }
    }
    /// The repository to take builds from, of those made from the model, most downloaded first.
    public static func buildOf(_ model: String, _ made: [(id: String, gated: Bool)]) -> String? {
        (made.first { !$0.gated && plainCopy($0.id, of: model) } ?? made.first { !$0.gated } ?? made.first)?.id
    }
    public static func runnable(_ build: HubRepository?) -> [HubBuild] {
        guard let build else { return [] }
        return HubRow.builds(build).filter { $0.bytes > 0 && !$0.helpsAnother }.sorted { ($0.bytes, $0.file) < ($1.bytes, $1.file) }
    }
    private static func file(_ build: HubBuild) -> String { (build.file as NSString).lastPathComponent }
    private static func fullPrecision(_ build: HubBuild) -> Bool { DiscoverRx.has(file(build), "(?<![A-Z0-9])(BF16|F16|F32)(?![A-Z0-9])") }

    public struct Step: Equatable, Identifiable {
        public var label: String
        public var build: HubBuild
        public var id: String { build.file }
    }
    /// Up to five builds from smallest to sharpest around the one that is chosen as best.
    public static func ladder(_ builds: [HubBuild], best: HubBuild, fits: Bool) -> [Step] {
        let sorted = builds.sorted { ($0.bytes, $0.file) < ($1.bytes, $1.file) }, chosen = Step(label: fits ? "Best fit" : "Closest fit", build: best)
        guard let at = sorted.firstIndex(where: { $0.file == best.file }) else { return [chosen] }
        let below = Array(sorted[..<at]), above = sorted[(at + 1)...].filter { $0.bytes > best.bytes && !fullPrecision($0) }
        var steps: [Step] = []
        if let smallest = below.first { steps.append(Step(label: "Smallest", build: smallest)) }
        if below.count > 1 { steps.append(Step(label: "Smaller", build: below[below.count - 1])) }
        steps.append(chosen)
        if above.count > 1 { steps.append(Step(label: "Sharper", build: above[0])) }
        if let sharpest = above.last { steps.append(Step(label: "Sharpest", build: sharpest)) }
        return steps
    }
    /// Only files that hold the whole model: less than 0.7 bits for each parameter is a helper or an add-on lying beside it.
    public static func whole(_ build: HubRepository?, _ parameters: Int64) -> HubRepository? {
        guard let build, parameters > 0 else { return build }
        let kept = build.builds.filter { $0.isProjector || Double($0.bytes) * 8 >= Double(parameters) * 0.7 }
        if !kept.contains(where: { !$0.isProjector }) { return build }
        return HubRepository(id: build.id, revision: build.revision, license: build.license, gated: build.gated, builds: kept, task: build.task, tags: build.tags, declared: build.declared)
    }
    /// A build in a few letters: its quant, or the last part of its file's name ("NVFP4").
    public static func buildName(_ build: HubBuild) -> String {
        if !build.quant.isEmpty { return build.quant }
        let upper = file(build).uppercased()
        if let full = upper.range(of: "(?<![A-Z0-9])(BF16|F16|F32)(?![A-Z0-9])", options: .regularExpression) { return String(upper[full]) }
        let name = DiscoverRx.replace(file(build), #"(-\d+-of-\d+)?\.gguf.*$"#, "")
        return name.split(separator: "-").last.map(String.init) ?? name
    }
    /// "30B", unless the model's name already says it.
    public static func weightBeside(_ m: DiscoverModel) -> String {
        let weight = Discover.weight(m.parameters)
        return title(m.id).split(separator: " ").contains { same(String($0), weight) } ? "" : weight
    }

    // MARK: what fits (section 4)

    /// Room for a long coding session: eight times the coding floor. More context than this never costs sharpness.
    public static func longSession() -> Int { 8 * ContextSizes.codingFloor() }
    private static func coarse(_ build: HubBuild) -> Bool {
        DiscoverRx.first(file(build), "(?<![A-Z0-9])[IT]?Q([1-8])(?![0-9])").flatMap { $0[1] }.map { $0 < "4" } ?? false
    }
    /// The build shown first. Four bits or more beat fewer as long as they leave enough for coding wholly on the graphics;
    /// then room to spare beats just fitting; then the most context up to a long session; then the sharpest. nil when none
    /// fits. Full precision is only taken when there is nothing else.
    private static func best(_ builds: [HubBuild], judge: (HubBuild) -> DiscoverFit) -> HubBuild? {
        let long = longSession()
        return ranked(builds.filter { !ModelPicks.tooLow($0.file) }.map { (build: $0, fit: judge($0)) }.filter(\.fit.wholly)) { found in
            [one(!coarse(found.build) && found.fit.enough), one(!found.fit.tight), Double(min(long, found.fit.room ?? 0)), one(!fullPrecision(found.build)), Double(found.build.bytes)]
        }.first?.build
    }

    /// How the model's best build sits on this Mac. `known` gives what a build needs from the header of a file with the
    /// same shape; without it the estimate from the size is used. `memory` is what there will be once the model in use has
    /// made room, as the card reads it.
    public static func fit(_ m: DiscoverModel, memory: MemoryReading, quant: String = "", loads: ((String) -> Bool?)? = nil, here: String = "",
                           known: Known? = nil, underGb: Double? = nil) -> DiscoverFit {
        var builds = runnable(m.build)
        guard m.build != nil, !builds.isEmpty else { var none = DiscoverFit(.noBuild); none.here = here; return none }
        // A size that was asked for picks among the builds under it; with none, the model comes close and says so.
        if let underGb {
            let under = builds.filter { gigabytes(m.bytes($0)) <= underGb && !ModelPicks.tooLow($0.file) }
            if !under.isEmpty { builds = under }
        }
        let asked = quant.isEmpty ? nil : builds.first { same($0.variant, quant) } ?? builds.first { same($0.quant, quant) }
        let build = asked ?? best(builds) { judge(m, $0, memory: memory, known: known) } ?? builds.first { !ModelPicks.tooLow($0.file) } ?? builds[0]
        return fit(m, build: build, memory: memory, loads: loads, here: here, known: known)
    }
    public static func fit(_ m: DiscoverModel, build: HubBuild, memory: MemoryReading, loads: ((String) -> Bool?)? = nil, here: String = "", known: Known? = nil) -> DiscoverFit {
        var fit = judge(m, build, memory: memory, known: known)
        if here.isEmpty, m.build?.gated == true { fit.place = .needsAccess }
        else if here.isEmpty, loads?(m.architecture) == false { fit.place = .needsEngine }
        fit.here = here
        return fit
    }
    private static func judge(_ m: DiscoverModel, _ build: HubBuild, memory: MemoryReading, known: Known?) -> DiscoverFit {
        let bytes = m.bytes(build)
        var fit: DiscoverFit
        if let profile = known?(m, build) {
            // The very rules of the card, so opening the model never says something else.
            let best = ContextSizes.bestFit(profile, memory: memory, record: nil), setup = CardSetup.placed(profile, memory: memory)
            let judged = ModelMemory.assess(setup.cache.configured(profile), memory: memory, context: setup.context)
            let sits = best.fits || judged.state == .likelyFits || judged.state == .tight
            let need = judged.lowGiB ?? gigabytes(PickSizing.needed(weights: bytes, context: setup.context))
            fit = DiscoverFit(sits ? .graphics : .tooBig, build: build, bytes: bytes, room: sits ? setup.context : nil, needGiB: need)
            fit.tight = sits && !best.fits
        } else {
            switch PickSizing.fit(weights: bytes, graphics: Int64(bounded: memory.freeBytes), memory: Int64(bounded: memory.totalBytes), maxContext: m.context) {
            case .fits(let room), .justFits(let room):
                fit = DiscoverFit(.graphics, build: build, bytes: bytes, room: room, needGiB: gigabytes(PickSizing.needed(weights: bytes, context: room)))
            case .spills, .tooLarge:
                let least = min(ContextSizes.codingFloor(), m.context ?? ContextSizes.undeclaredTop)
                fit = DiscoverFit(.tooBig, build: build, bytes: bytes, needGiB: gigabytes(PickSizing.needed(weights: bytes, context: least)))
            }
        }
        fit.processor = memory.processor
        return fit
    }
    private static let flatLock = NSLock()
    private static var flatNames: [String: String] = [:]
    /// A name without its build and its part. Every file is asked about for every model, so the answers are kept.
    private static func flat(_ text: String) -> String {
        if let known = flatLock.withLock({ flatNames[text] }) { return known }
        var name = DiscoverRx.replace(text, #"-\d{5}-of-\d{5}$"#, "")
        let quant = HubBuild(file: name + ".gguf", bytes: 0, sha256: "").variant
        if !quant.isEmpty { name = DiscoverRx.replace(name, "[-_. ]*" + NSRegularExpression.escapedPattern(for: quant) + "$", "") }
        name = DiscoverRx.replace(name, "[-_]gguf$", "").replacingOccurrences(of: "_", with: "-").lowercased()
        flatLock.withLock { if flatNames.count > 4000 { flatNames = [:] }; flatNames[text] = name }
        return name
    }
    /// A file on this Mac is this model: the same name, or the very file of its build.
    public static func isFile(_ m: DiscoverModel, name: String, path: String, bytes: Int64) -> Bool {
        if flat(name) == flat(repo(m.id)) { return true }
        let own = (path as NSString).lastPathComponent
        return m.build?.builds.contains { !$0.isProjector && same(file($0), own) && $0.bytes == bytes } == true
    }
    public static func isFile(_ m: DiscoverModel, _ model: LocalModel) -> Bool { isFile(m, name: model.name, path: model.path, bytes: model.bytes) }

    /// The build a file on this Mac is, so the size and the fit shown are its own and not those of a build that isn't here.
    /// Nil when it is not what was asked for.
    public static func mine(_ m: DiscoverModel, _ model: LocalModel, quant: String = "", underGb: Double? = nil) -> HubBuild? {
        let own = (model.path as NSString).lastPathComponent
        let build = m.build?.builds.first { !$0.isProjector && same(file($0), own) && $0.bytes == model.bytes } ?? HubBuild(file: own, bytes: model.bytes, sha256: "")
        if !quant.isEmpty, !same(build.variant, quant), !same(build.quant, quant) { return nil }
        if let underGb, gigabytes(m.bytes(build)) > underGb { return nil }
        return build
    }

    public static func canDo(_ m: DiscoverModel) -> [String] {
        [m.tools == true ? "Calls tools" : nil, m.thinks == true ? "Thinks" : nil, m.images == true ? "Reads images" : nil, m.audio == true ? "Hears audio" : nil].compactMap { $0 }
    }
    /// "Reads images, thinks and calls tools"; empty when nothing is declared.
    public static func sentence(_ parts: [String]) -> String {
        let low = parts.enumerated().map { $0.offset == 0 ? $0.element : $0.element.prefix(1).lowercased() + $0.element.dropFirst() }
        guard low.count > 1 else { return low.first ?? "" }
        return low.dropLast().joined(separator: ", ") + " and " + low[low.count - 1]
    }

    // MARK: scores (section 5)

    /// The result that counts for one benchmark: checked ones first, then those without extra tools, then the lowest.
    public static func score(_ m: DiscoverModel, _ key: String) -> DiscoverScore? {
        key.isEmpty ? nil : ranked(m.scores.filter { $0.key == key }) { [one($0.verified), one(!DiscoverRx.has($0.notes, #"\b(with|using)\b[^.;,]*\btools?\b"#)), -$0.value] }.first
    }
    /// Each value once, in the order they come.
    static func distinct<T, K: Hashable>(_ items: [T], _ key: (T) -> K) -> [T] { var seen = Set<K>(); return items.filter { seen.insert(key($0)).inserted } }
    private static func keys(_ m: DiscoverModel) -> [String] { distinct(m.scores.map(\.key)) { $0 } }

    /// The benchmark most of the models report, of those about code (`tags`: a benchmark's own tags).
    public static func codingKey(_ models: [DiscoverModel], tags: (String) -> [String]) -> String {
        var counts: [String: Int] = [:]
        for key in models.flatMap({ keys($0) }) { counts[key, default: 0] += 1 }
        let code: Set<String> = ["code", "coding", "coding-agents", "software-engineering"]
        return counts.filter { found in tags(String(found.key.prefix { $0 != "|" })).contains { code.contains($0.lowercased()) } }
            .min { $0.value != $1.value ? $0.value > $1.value : $0.key < $1.key }?.key ?? ""
    }
    /// The coding score first, then one result for each other benchmark, up to `most`.
    public static func shown(_ m: DiscoverModel, coding: String, most: Int = 4) -> [DiscoverScore] {
        Array(distinct(ranked(keys(m)) { [one($0 == coding)] }.compactMap { score(m, $0) }) { $0.dataset }.prefix(most))
    }
    public static func scoreName(_ score: DiscoverScore, _ day: DiscoverDay?) -> String {
        if let day, score.key == day.codingKey, !day.codingName.isEmpty { return day.codingName }
        return repo(score.dataset).replacingOccurrences(of: "_", with: " ")
    }
    public static func scoreText(_ value: Double) -> String { String(format: "%.1f", value) }
    public static func reportedBy(_ scores: [DiscoverScore], maker: String) -> String {
        scores.isEmpty ? "No scores reported yet." : scores.allSatisfy(\.verified) ? "Checked by Hugging Face." : "Reported by \(maker) for the full-size model."
    }

    // MARK: the maker's words (section 2)

    /// The first real paragraph of a model's page as whole sentences, up to `most` characters.
    public static func words(_ page: String, id: String, most: Int = 240) -> String {
        var page = String(page.prefix(200_000)).replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\r", with: "\n")
        page = DiscoverRx.replace(page, #"\A\s*---\n[\s\S]*?\n---[ \t]*(\n|\z)"#, "")
        page = DiscoverRx.replace(page, #"<!--[\s\S]*?-->"#, "")
        page = DiscoverRx.replace(page, #"```[\s\S]*?```"#, "")
        let family = DiscoverRx.first(repo(id), "^[A-Za-z]+").flatMap { $0[0] }?.lowercased() ?? ""
        var found: [String] = []
        for block in DiscoverRx.split(page, #"\n[ \t]*\n"#) {
            var text = block.trimmingCharacters(in: .whitespacesAndNewlines)
            guard let first = text.first else { continue }
            if "#>|<![-*+$=".contains(first), !DiscoverRx.has(text, #"^(\*\*|\[)[A-Za-z]"#) { continue }
            if DiscoverRx.has(text, #"^\d+[.)] "#) { continue }
            text = DiscoverRx.replace(text, #"!\[[^\]]*\]\([^)]*\)"#, "")
            text = DiscoverRx.replace(text, #"\[([^\]]*)\]\([^)]*\)"#, "$1")
            text = DiscoverRx.replace(text, "<[^>]{1,400}>", "")
            text = DiscoverRx.replace(text, "[*`]+", "")
            text = DiscoverRx.replace(text, #"\s*\[\d+\]"#, "")
            text = DiscoverRx.replace(text, #"\s+"#, " ").trimmingCharacters(in: .whitespaces)
            guard text.count >= 60, DiscoverRx.has(text, "[.!?]( |$)") else { continue }
            found.append(text)
            if found.count == 12 { break }
        }
        guard let opening = found.first else { return "" }
        var chosen = sentences(opening), named = false
        // A sentence that says what the model is beats one that only names it, and that beats an opening about something else.
        for (index, text) in found.enumerated() where !family.isEmpty {
            let parts = sentences(text)
            guard let at = parts.firstIndex(where: { $0.lowercased().hasPrefix(family) }) else { continue }
            let says = DiscoverRx.has(parts[at], " (is|are) (a|an|the|our) ", any: false)
            if says || !named && index < 3 { chosen = Array(parts[at...]) }
            named = true
            if says { break }
        }
        var said = ""
        for sentence in chosen {
            if !said.isEmpty, said.count + 1 + sentence.count > most { break }
            said += (said.isEmpty ? "" : " ") + sentence
        }
        guard said.count > most else { return said }
        let start = said.prefix(most - 1), cut = start.lastIndex(of: " ") ?? start.endIndex
        return start[..<cut].trimmingCharacters(in: CharacterSet(charactersIn: ",;: ")) + "…"
    }
    private static func sentences(_ text: String) -> [String] { DiscoverRx.split(text, #"(?<=[.!?]) (?=[A-Z0-9“""(])"#) }

    // MARK: search (section 7)

    private static let filler = Set("""
        a an the and or for with which that to in on of by from at is it its i me my this can could please want need needs find show
        get give some something one ones model models llm llms ai best good great top nice really very read reads see sees call calls has have does do what runs run
        work works well local gguf build builds month computer pc mac laptop machine least over context
        """.split(whereSeparator: \.isWhitespace).map(String.init))
    /// "Q5_K_M" from a typed word or a file's name; empty when there is none.
    static func quant(_ name: String) -> String {
        DiscoverRx.first(name, #"(?<![A-Z0-9])(IQ\d_[A-Z]+|Q\d_K_(?:XXL|XL|[SML])|Q\d_K|Q\d_\d|Q\d_[A-Z]+)(?![A-Z0-9])"#).flatMap { $0[0] }?.uppercased() ?? ""
    }

    public static func parse(_ text: String) -> DiscoverAsk {
        let text = String(text.trimmingCharacters(in: .whitespacesAndNewlines).prefix(200))
        var ask = DiscoverAsk()
        if let link = DiscoverRx.first(text, #"^(?:https?://)?(?:www\.)?(?:huggingface\.co|hf\.co)/([A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*)"#), let id = link[1] { ask.repository = id; return ask }
        if DiscoverRx.has(text, #"^[A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*$"#) { ask.repository = text; return ask }
        var left = " " + text + " "
        func take(_ pattern: String) -> [String?]? {
            let rule = DiscoverRx.of(#"(?<![\w.-])(?:"# + pattern + #")(?![\w-])"#)
            guard let match = rule.firstMatch(in: left, range: NSRange(left.startIndex..., in: left)), let range = Range(match.range, in: left) else { return nil }
            let groups = (0..<match.numberOfRanges).map { Range(match.range(at: $0), in: left).map { String(left[$0]) } }
            left.replaceSubrange(range, with: " ")
            return groups
        }
        func has(_ pattern: String) -> Bool { var any = false; while take(pattern) != nil { any = true }; return any }
        if let size = take(#"(?:(?:under|below|less than|smaller than|up to|at most|max|maximum|fits? in|within)\s+|<=?\s*)?(\d{1,4}(?:\.\d+)?)\s*(?:gb|gib|gigs?|gigabytes?)(?:\s+(?:or less|max))?"#) {
            ask.underGb = size[1].flatMap(Double.init)
        }
        if let room = take(#"(?:at least\s+|over\s+)?(\d{1,4}(?:\.\d+)?)\s*([km])\s+(?:tokens?\s+)?(?:of\s+)?(?:context|window|tokens)(?:\s+(?:window|or more))?"#) {
            ask.context = Int(min(Double(1 << 30), (room[1].flatMap(Double.init) ?? 0) * (room[2]?.lowercased() == "m" ? 1_048_576 : 1024)))
        } else if has(#"(?:long|longer|large|big|huge)\s+(?:context|window)"#) { ask.context = longContext }
        if has("small|smaller|smallest|tiny|light|lightweight|little"), ask.underGb == nil { ask.underGb = smallGb }
        if has(#"(?:fits?|runs?|works?)\s+(?:on\s+|in\s+)?(?:here|(?:this|my)\s+(?:computer|pc|mac|machine|laptop|card|gpu))|fits?"#) { ask.fits = true }
        if has("images?|pictures?|photos?|screenshots?|vision") { ask.images = true }
        if has("audio|speech|voice|hears?") { ask.audio = true }
        if has("(?:tool|function)[ -]calls?|(?:tool|function)[ -]calling|tools?") { ask.tools = true }
        if has("thinks?|thinking|reasoning|reasons") { ask.thinks = true }
        if has(#"(?:code|coding|programming)(?:\s+scores?)?"#) { ask.coding = true }
        if has("new|newest|latest|recent|this month") { ask.new = true }
        var name: [String] = []
        for raw in left.split(whereSeparator: { " ,;\t“”\"?!".contains($0) }) {
            let word = raw.trimmingCharacters(in: CharacterSet(charactersIn: ".:()'"))
            if word.isEmpty || filler.contains(word.lowercased()) { continue }
            let asked = quant(word)
            if asked.isEmpty { name.append(word); continue }
            // "gemma-4-26B-Q4_K_M" is a build of gemma-4-26B: what comes before the build's name is the model's.
            ask.quant = asked
            let model = DiscoverRx.replace(word, "[-_.]*(?:(?<![A-Z0-9])UD[-_])?" + NSRegularExpression.escapedPattern(for: asked) + "(?![A-Z0-9]).*$", "")
            if !model.isEmpty, model.count < word.count { name.append(model) }
        }
        ask.name = name.joined(separator: " ")
        if ask.anyNeed, ask.name.isEmpty, ask.quant.isEmpty { ask.fits = true }
        return ask
    }

    /// What was typed, with the filters that were pressed or kept beside it. A link or owner/name means that one model, so
    /// no filter hides it.
    public static func join(_ typed: DiscoverAsk, _ kept: DiscoverAsk) -> DiscoverAsk {
        if !typed.repository.isEmpty { return typed }
        return typed.with {
            if $0.maker.isEmpty { $0.maker = kept.maker }
            if $0.quant.isEmpty { $0.quant = kept.quant }
            $0.underGb = $0.underGb ?? kept.underGb; $0.context = $0.context ?? kept.context
            $0.fits = $0.fits || kept.fits; $0.images = $0.images || kept.images; $0.audio = $0.audio || kept.audio; $0.tools = $0.tools || kept.tools
            $0.thinks = $0.thinks || kept.thinks; $0.coding = $0.coding || kept.coding; $0.new = $0.new || kept.new
        }
    }

    public struct Chip: Equatable, Identifiable {
        public var label: String
        /// The ask that is left when the chip is removed.
        public var without: DiscoverAsk
        public var id: String { label }
    }
    /// The filters as chips.
    public static func chips(_ ask: DiscoverAsk, makerName: String = "") -> [Chip] {
        var chips: [Chip] = []
        func add(_ label: String, _ without: (inout DiscoverAsk) -> Void) { chips.append(Chip(label: label, without: ask.with(without))) }
        if !ask.maker.isEmpty { add("By " + (makerName.isEmpty ? ask.maker : makerName)) { $0.maker = "" } }
        if ask.images { add("Reads images") { $0.images = false } }
        if ask.audio { add("Hears audio") { $0.audio = false } }
        if ask.tools { add("Calls tools") { $0.tools = false } }
        if ask.thinks { add("Thinks") { $0.thinks = false } }
        if ask.coding { add("Coding score") { $0.coding = false } }
        if let room = ask.context { add(ContextSizes.label(room) + " context") { $0.context = nil } }
        if let gb = ask.underGb { add("Under " + short(gb) + " GB") { $0.underGb = nil } }
        if ask.new { add("New this month") { $0.new = false } }
        if !ask.quant.isEmpty { add(ask.quant) { $0.quant = "" } }
        if ask.fits { add("Fits this computer") { $0.fits = false } }
        return chips
    }
    /// The quick filters above the page, with the ask each one starts.
    public static let quick: [(label: String, ask: DiscoverAsk)] = {
        let fits = DiscoverAsk().with { $0.fits = true }
        return [("Fits this computer", fits), ("Reads images", fits.with { $0.images = true }), ("1M context", fits.with { $0.context = 1_048_576 }),
                ("Under 10 GB", fits.with { $0.underGb = smallGb }), ("New this month", fits.with { $0.new = true }), ("Coding score", fits.with { $0.coding = true })]
    }()

    /// What the model misses of what was asked, in words.
    public static func misses(_ m: DiscoverModel, _ fit: DiscoverFit, _ ask: DiscoverAsk, codingKey: String, now: Date) -> [String] {
        var misses: [String] = []
        if let gb = ask.underGb, fit.build != nil, gigabytes(fit.bytes) > gb { misses.append(ModelsWords.gb(fit.bytes) + ", over your " + short(gb) + " GB") }
        if let room = ask.context, (m.context ?? 0) < room { misses.append(m.context.map { "Holds up to " + ContextSizes.label($0) } ?? "Doesn’t say its context") }
        if ask.images, m.images != true { misses.append("Can’t read images") }
        if ask.audio, m.audio != true { misses.append("Can’t hear audio") }
        if ask.tools, m.tools != true { misses.append("Doesn’t say it calls tools") }
        if ask.thinks, m.thinks != true { misses.append("Doesn’t say it thinks") }
        if ask.coding, score(m, codingKey) == nil { misses.append("No coding score") }
        if ask.new, !isNew(m, now: now) { misses.append("Released " + (m.created == nil ? "earlier" : age(m.created, now: now))) }
        if ask.fits, !fit.wholly, fit.here.isEmpty { misses.append(fit.text) }
        return misses
    }
    /// The matches in order, then the ones that come close.
    public static func find(_ all: [DiscoverHit], _ ask: DiscoverAsk, order: DiscoverOrder = .bestMatch, codingKey: String, now: Date) -> (matches: [DiscoverHit], close: [DiscoverHit]) {
        let words = ask.name.split(separator: " ").map(String.init)
        let judged = Discover.order(all, by: order, codingKey: codingKey, words: words).map { (hit: $0, misses: misses($0.model, $0.fit, ask, codingKey: codingKey, now: now)) }
        let close = judged.filter { $0.misses.count == 1 || $0.misses.count > 1 && !words.isEmpty }.prefix(words.isEmpty ? 4 : 12)
        return (judged.filter(\.misses.isEmpty).map { DiscoverHit($0.hit.model, $0.hit.fit) },
                close.map { DiscoverHit($0.hit.model, $0.hit.fit, miss: $0.misses.joined(separator: ". ")) })
    }
    /// A repository of builds that names no original stands after the originals when a name was typed.
    static func isBuildName(_ id: String) -> Bool { DiscoverRx.has(id, "[-_.]gguf$") }
    static func order(_ all: [DiscoverHit], by order: DiscoverOrder, codingKey: String, words: [String]) -> [DiscoverHit] {
        switch order {
        case .trending: return ranked(all) { [$0.model.trending, Double($0.model.downloads)] }
        case .newest: return ranked(all) { [$0.model.created?.timeIntervalSince1970 ?? 0] }
        case .mostDownloaded: return ranked(all) { [Double($0.model.downloads)] }
        case .smallest: return ranked(all) { [$0.fit.build == nil ? -Double.greatestFiniteMagnitude : -Double($0.fit.bytes)] }
        case .bestMatch:
            return ranked(all) { [one(found($0.model.id, words)), one($0.fit.wholly), one(words.isEmpty || !isBuildName($0.model.id)), one($0.fit.enough || !words.isEmpty && ($0.model.context ?? .max) < ContextSizes.codingFloor()), score($0.model, codingKey)?.value ?? -1, $0.model.trending, Double($0.model.downloads)] }
        }
    }
    /// "Reads images, is under 20 GB, has room for coding sessions here and has the top DeepSWE score of these results (74.1)."
    public static func whyFirst(_ first: DiscoverHit, of matches: [DiscoverHit], _ ask: DiscoverAsk, order: DiscoverOrder, day: DiscoverDay?, now: Date) -> String {
        var why: [String] = []
        switch order {
        case .bestMatch:
            if found(first.model.id, ask.name.split(separator: " ").map(String.init)) { why.append("matches the name") }
            if ask.images { why.append("reads images") }
            if ask.audio { why.append("hears audio") }
            if ask.tools { why.append("calls tools") }
            if ask.thinks { why.append("thinks") }
            if let gb = ask.underGb { why.append("is under " + short(gb) + " GB") }
            if first.fit.enough { why.append("has room for coding sessions here") } else if first.fit.wholly { why.append("fits here") }
            let key = day?.codingKey ?? ""
            if let own = score(first.model, key), matches.count > 1, matches.allSatisfy({ (score($0.model, key)?.value ?? -1) <= own.value }) {
                why.append("has the top \(scoreName(own, day)) score of these results (\(scoreText(own.value)))")
            } else if matches.count > 1, matches.allSatisfy({ $0.model.trending <= first.model.trending }) { why.append("is the most trending of these") }
        case .trending: why.append("is the most trending of these")
        case .newest: if first.model.created != nil { why.append("came out " + age(first.model.created, now: now)) }
        case .mostDownloaded: why.append("has the most downloads, " + count(first.model.downloads))
        case .smallest: why.append("is the smallest download")
        }
        let text = sentence(why)
        return text.isEmpty ? "" : text.prefix(1).uppercased() + text.dropFirst() + "."
    }

    // MARK: the page's sections (section 6)

    public static func spotlight(_ day: [DiscoverHit]) -> [DiscoverHit] { trending(day.filter { $0.fit.enough && $0.fit.here.isEmpty }, most: 5) }
    public static func trending(_ day: [DiscoverHit], most: Int) -> [DiscoverHit] { Array(ranked(day) { [$0.model.trending] }.prefix(most)) }
    public static func bestAtCoding(_ day: [DiscoverHit], _ key: String) -> [DiscoverHit] {
        Array(ranked(day.filter { $0.fit.wholly && score($0.model, key) != nil }) { [score($0.model, key)?.value ?? 0] }.prefix(5))
    }
    public static func small(_ day: [DiscoverHit]) -> [DiscoverHit] { trending(day.filter { $0.fit.wholly && $0.fit.build != nil && gigabytes($0.fit.bytes) < smallGb }, most: 4) }
    public static func makers(_ day: DiscoverDay) -> [String] {
        var sums: [String: Double] = [:]
        for m in day.models { sums[m.maker.lowercased(), default: 0] += m.trending }
        return Array(ranked(distinct(day.models.map(\.maker)) { $0.lowercased() }) { [sums[$0.lowercased()] ?? 0] }.prefix(8))
    }
    public static func makerName(_ day: DiscoverDay?, _ maker: String) -> String {
        day?.makers[maker.lowercased()].flatMap { $0.name.isEmpty ? nil : $0.name } ?? maker
    }
    /// The ticks under the spotlight's words: where it runs, its coding score and what it can do.
    public static func facts(_ h: DiscoverHit, _ day: DiscoverDay, all: [DiscoverHit]) -> [String] {
        var facts: [String] = []
        if h.fit.wholly { facts.append(ContextSizes.label(h.fit.room ?? 0) + " context. " + (h.fit.processor ? "Runs on the processor" : "All on your graphics, full speed")) }
        if let own = score(h.model, day.codingKey) {
            facts.append(scoreText(own.value) + " on " + scoreName(own, day) + (bestAtCoding(all, day.codingKey).first?.id == h.id ? ", the top coding score of today’s models that fit here" : ""))
        }
        let can = sentence(canDo(h.model))
        return can.isEmpty ? facts : facts + [can]
    }

    // MARK: a model, compare and the title bar (sections 8 to 10)

    public struct Similar: Equatable, Identifiable {
        public var hit: DiscoverHit
        public var differs: String
        public var id: String { hit.id }
    }
    /// Up to three others that fit, each with the one thing that differs.
    public static func alike(_ one: DiscoverHit, _ day: [DiscoverHit], _ list: DiscoverDay) -> [Similar] {
        var found: [Similar] = [], kinds = Set<String>()
        let size = Double(one.fit.bytes), own = score(one.model, list.codingKey)?.value ?? .greatestFiniteMagnitude
        for h in trending(day.filter { $0.fit.wholly && $0.id != one.id }, most: day.count) {
            let part = size > 0 ? Double(h.fit.bytes) / size : 1
            // Over four times the size is another class of model.
            if part > 4 { continue }
            var all: [String] = []
            if let better = score(h.model, list.codingKey), better.value > own { all.append("Scores higher on " + scoreName(better, list)) }
            if let room = one.fit.room, let other = h.fit.room, other > room { all.append("Longer context, " + ContextSizes.label(other)) }
            if one.model.images != true, h.model.images == true { all.append("Reads images") }
            if part <= 0.22 { all.append("A fifth of the size or less") } else if part <= 0.55 { all.append("Half the size or less") }
            // Each suggestion says something the ones before it don't.
            guard let differs = all.first(where: { !kinds.contains(String($0.prefix { $0 != "," })) }) else { continue }
            kinds.insert(String(differs.prefix { $0 != "," }))
            found.append(Similar(hit: h, differs: differs))
            if found.count == 3 { break }
        }
        return found
    }

    public struct CompareRow: Equatable, Identifiable {
        public var name: String
        public var cells: [String]
        /// The best number of the row; nil when fewer than two have one, or two share it.
        public var best: Int?
        public var id: String { name }
    }
    public static func compare(_ models: [DiscoverHit], _ day: DiscoverDay?, tested: (DiscoverModel) -> String) -> [CompareRow] {
        func numbers(_ name: String, _ values: [Double?], none: String, _ say: (Double) -> String) -> CompareRow {
            let known = values.compactMap { $0 }, top = known.max()
            let best = known.count > 1 && known.filter({ $0 == top }).count == 1 ? values.firstIndex(of: top) : nil
            return CompareRow(name: name, cells: values.map { $0.map(say) ?? none }, best: best)
        }
        func yes(_ value: Bool?) -> String { value.map { $0 ? "Yes" : "No" } ?? "Not stated" }
        var rows = [numbers("Context here", models.map { $0.fit.wholly ? $0.fit.room.map(Double.init) : nil }, none: "Doesn’t fit wholly") { ContextSizes.label(Int($0)) },
                    CompareRow(name: "Where it runs", cells: models.map { $0.fit.wholly ? ($0.fit.processor ? "On the processor" : "All on graphics") : $0.fit.elsewhere.text })]
        let coding = day?.codingKey ?? ""
        let all = models.flatMap { shown($0.model, coding: coding, most: 20).map(\.key) }
        let keys = distinct(all) { $0 }.sorted { a, b in
            if (a == coding) != (b == coding) { return a == coding }
            let one = all.filter { $0 == a }.count, other = all.filter { $0 == b }.count
            return one != other ? one > other : a < b
        }.prefix(3)
        for key in keys {
            let values = models.map { score($0.model, key) }
            guard let first = values.compactMap({ $0 }).first else { continue }
            rows.append(numbers(scoreName(first, day), values.map { $0?.value }, none: "Not reported", scoreText))
        }
        rows.append(CompareRow(name: "Reads images", cells: models.map { yes($0.model.images) }))
        rows.append(CompareRow(name: "Longest context", cells: models.map { $0.model.context.map(ContextSizes.label) ?? "Not stated" }))
        rows.append(CompareRow(name: "Licence", cells: models.map { licence($0.model.license) }))
        rows.append(numbers("Downloads", models.map { Double($0.model.downloads) }, none: "Not stated") { count(Int64($0)) })
        rows.append(CompareRow(name: "Your coding test", cells: models.map { let said = tested($0.model); return said.isEmpty ? "Not tried" : said }))
        return rows
    }

    /// The title bar's "New and fits" model: newer, not here, fits wholly at a coding size and scores higher on code than
    /// the one in use. nil when nothing does, or when the one in use has no score to compare.
    public static func newAndFits(_ day: [DiscoverHit], codingKey: String, inUse: DiscoverModel?, putAway: Set<String>, now: Date) -> DiscoverHit? {
        guard let inUse, let own = score(inUse, codingKey) else { return nil }
        return ranked(day.filter { h in
            h.fit.enough && h.fit.here.isEmpty && isNew(h.model, now: now) && !putAway.contains(h.id) && (score(h.model, codingKey)?.value ?? -1) > own.value
        }) { [score($0.model, codingKey)?.value ?? 0] }.first
    }
}

extension DiscoverFit {
    /// Where it sits, whatever is on this Mac already.
    var elsewhere: DiscoverFit { var fit = self; fit.here = ""; return fit }
}

/// This Mac as Discover judges models: the files here, the model in use and the memory there will be once that one has
/// made room. One value for the page, the search, the title bar and the command line, so they never disagree.
public struct DiscoverHere {
    public var memory: MemoryReading
    public var files: [LocalModel]
    /// The file of the model in use and the context it runs with.
    public var inUse: String?
    public var context: Int?
    public var loads: ((String) -> Bool?)?
    public var known: Discover.Known?
    public init(memory: MemoryReading, files: [LocalModel] = [], inUse: String? = nil, context: Int? = nil, loads: ((String) -> Bool?)? = nil, known: Discover.Known? = nil) {
        self.memory = memory; self.files = files; self.inUse = inUse; self.context = context; self.loads = loads; self.known = known
    }

    /// Whether the llama.cpp at `runtime` knows an architecture; nil when that can't be told.
    public static func loads(runtime: String?) -> ((String) -> Bool?) {
        let names = runtime.flatMap { LlamaRuntime.architectures(for: $0) }
        return { architecture in architecture.isEmpty ? nil : names.map { $0.contains(architecture) } }
    }

    /// The file of the model on this Mac, the one in use first.
    public func file(_ m: DiscoverModel) -> LocalModel? {
        let own = files.filter { $0.startable && Discover.isFile(m, $0) }
        return own.first { $0.path == inUse } ?? own.first
    }
    /// The file of a build, when it is here. Another publisher's file can have the same name, so the size has to match too;
    /// one that was cut off is downloaded again.
    public func file(_ build: HubBuild) -> LocalModel? {
        let name = (build.file as NSString).lastPathComponent
        return files.first { $0.incomplete == nil && $0.bytes == build.bytes && ($0.path as NSString).lastPathComponent == name }
    }
    /// How a model does here: the build on this Mac, else (or with `best`) the best fit.
    public func hit(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk(), best: Bool = false) -> DiscoverHit {
        let own = best ? [] : files.filter { $0.startable && Discover.isFile(m, $0) }
        let mine = (own.filter { $0.path == inUse } + own).lazy.compactMap { Discover.mine(m, $0, quant: ask.quant, underGb: ask.underGb) }.first
        if let build = mine ?? Discover.fit(m, memory: memory, quant: ask.quant, known: known, underGb: ask.underGb).build { return hit(m, build: build) }
        return DiscoverHit(m, Discover.fit(m, memory: memory))
    }
    public func hit(_ m: DiscoverModel, build: HubBuild) -> DiscoverHit {
        let file = self.file(build), used = file != nil && file?.path == inUse
        var fit = Discover.fit(m, build: build, memory: memory, loads: loads, here: file == nil ? "" : used ? DiscoverFit.inUse : DiscoverFit.onThisComputer, known: known)
        if used, let context { fit.room = context }
        return DiscoverHit(m, fit)
    }
    /// The model of the day's list that is in use.
    public func inUse(_ models: [DiscoverModel]) -> DiscoverModel? {
        guard let path = inUse, let file = files.first(where: { $0.path == path }) else { return nil }
        return models.first { Discover.isFile($0, file) }
    }
    /// How the model did on Mason's coding test on this Mac: "4 of 4 pass"; empty when it wasn't run.
    public func tested(_ m: DiscoverModel, records: [String: ModelRecord]) -> String {
        for file in files where file.startable && Discover.isFile(m, file) {
            if let test = records[ModelRecords.key(file: file.path)]?.jobs.test, !test.needsRetest { return ModelTest.tests(test) }
        }
        return ""
    }
}
