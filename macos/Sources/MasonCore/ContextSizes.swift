import Foundation

// Sizes, best fit and the coding floor (docs/design/models-page.md, "Sizes, best fit and the coding floor"). Nothing
// here is a fixed list: each rule is one function, and the Models page, the title bar, Files, the picks
// and the command line all call these.

public enum ContextSizes {
    /// Sizes double from 2K.
    public static let smallest = 2048
    /// A model that declares no context gets sizes up to 32K. Custom size still takes more.
    public static let undeclaredTop = 32768
    /// The chips the card has room for.
    public static let chipCount = 4

    // MARK: sizes

    /// Every size up to `top`: doubling from 2K, with `top` itself always last, whatever it is. There is no upper limit.
    public static func ladder(upTo top: Int) -> [Int] {
        var sizes: [Int] = [], size = smallest
        while size < top {
            sizes.append(size)
            let (next, overflow) = size.multipliedReportingOverflow(by: 2)
            if overflow { break }
            size = next
        }
        sizes.append(max(1, top))
        return sizes
    }

    /// The sizes of a model: up to the context it declares, or up to 32K when it declares none.
    public static func ladder(_ profile: ModelMemoryProfile) -> [Int] { ladder(upTo: profile.capacity) }

    // MARK: labels

    /// A size as every screen names it. Below a million: "16K", "128K", "200K". From a million: "1M", "2M", "1.5M". A
    /// size in whole decimal thousands or millions is shown as one (128,000 is "128K", 1,000,000 is "1M"); any other
    /// size counts in 1,024s (131,072 is "128K", 262,144 is "256K", 1,048,576 is "1M"), to one decimal from a million.
    public static func label(_ tokens: Int) -> String {
        if tokens < 1000 { return String(tokens) }
        if tokens < 1_000_000 { return tokens % 1000 == 0 ? "\(tokens / 1000)K" : "\(Int((Double(tokens) / 1024).rounded()))K" }
        let tenths = Int((Double(tokens) / (tokens % 1000 == 0 ? 1_000_000 : 1_048_576) * 10).rounded())
        return tenths % 10 == 0 ? "\(tenths / 10)M" : "\(tenths / 10).\(tenths % 10)M"
    }

    // MARK: a typed size

    /// A size as typed: 200000, 48k or 1m (k is 1024, m is 1024 × 1024). nil for anything else.
    public static func parse(_ text: String) -> Int? {
        let word = text.trimmingCharacters(in: .whitespaces).lowercased().replacingOccurrences(of: ",", with: "")
        if let tokens = Int(word) { return tokens > 0 ? tokens : nil }
        guard let unit = word.last, unit == "k" || unit == "m", let amount = Double(word.dropLast()), amount.isFinite, amount > 0 else { return nil }
        let tokens = (amount * (unit == "k" ? 1024 : 1_048_576)).rounded()
        return tokens >= 1 && tokens < 9e15 ? Int(tokens) : nil
    }

    /// What a typed size comes to for a model.
    public enum Asked: Equatable {
        case size(Int)
        /// Not a size, with what to type instead.
        case unreadable(String)
        /// More than the model declares: "NAME holds up to 1M."
        case tooBig(String)

        public var problem: String? {
            switch self {
            case .size: return nil
            case .unreadable(let text), .tooBig(let text): return text
            }
        }
    }

    public static let howToType = "Type a size such as 48k, 200000 or 1m."

    /// "NAME holds up to 1M."
    public static func holds(_ name: String, _ profile: ModelMemoryProfile) -> String { "\(name) holds up to \(label(profile.maxContext))." }

    /// A custom size for a model: any size from 2K up to what the model declares. A typed size whose label matches the
    /// model's declared size means the declared size (1m for a model that declares 1,000,000). A model that declares
    /// nothing takes any size.
    public static func custom(_ text: String, name: String, profile: ModelMemoryProfile) -> Asked {
        guard let tokens = parse(text) else { return .unreadable(howToType) }
        if profile.contextDeclared, label(tokens) == label(profile.maxContext) { return .size(profile.maxContext) }
        if profile.contextDeclared, tokens > profile.maxContext { return .tooBig(holds(name, profile)) }
        if tokens < min(smallest, profile.capacity) { return .unreadable("The smallest size is \(label(min(smallest, profile.capacity))).") }
        return .size(tokens)
    }

    // MARK: the coding floor

    /// Mason's own instructions and tool descriptions for a code session, in tokens, by the estimate the harness
    /// already uses for a helper's context: four characters to a token.
    public static let instructionTokens: Int = Agent.codeSessionInstructions().count / 4

    /// The coding floor, measured: the size of Mason's instructions and tool descriptions, times four, rounded up to the
    /// next size.
    public static func codingFloor(instructionTokens: Int = ContextSizes.instructionTokens) -> Int {
        let (need, overflow) = max(1, instructionTokens).multipliedReportingOverflow(by: 4)
        var size = smallest
        while size < need, !overflow {
            let (next, over) = size.multipliedReportingOverflow(by: 2)
            if over { break }
            size = next
        }
        return size
    }

    /// True when a size is enough for coding sessions: Mason's record shows coding runs finishing there without running
    /// out of room; false when they mostly ran out; else whether it reaches the measured floor.
    public static func enoughForCoding(_ tokens: Int, record: ModelRecord?, floor: Int = codingFloor()) -> Bool {
        if let seen = record?.contexts[String(tokens)], seen.runs > 0 {
            if seen.ranOutOfRoom * 2 > seen.runs { return false }
            if seen.runs > seen.ranOutOfRoom { return true }
        }
        return tokens >= floor
    }

    /// The number in "Coding sessions need 16K or more" for a model: its smallest size that is enough for coding, or
    /// the measured floor when none of its sizes is.
    public static func codingFloor(_ sizes: [Int], record: ModelRecord?, floor: Int = codingFloor()) -> Int {
        sizes.sorted().first { enoughForCoding($0, record: record, floor: floor) } ?? floor
    }

    // MARK: best fit

    public struct Best: Equatable {
        public var tokens: Int
        /// It sits wholly in the memory the graphics can use.
        public var fits: Bool
        /// It is enough for coding sessions.
        public var enough: Bool
        /// No larger size fits.
        public var largest = true
        /// It is enough for coding and only just fits, with no reserve left. `fits` is false then.
        public var tight = false
        /// It fits, if only just.
        public var sits: Bool { fits || tight }
    }

    /// Best fit: the largest size that is enough for coding and fits; with none, the smallest that is enough for coding,
    /// when that just fits (`tight`): less room to spare is better than too little context to work with; with none, the
    /// largest size that fits; with none of those either, the coding floor (or the most the model holds, when that is
    /// less). It has no ceiling of its own.
    public static func bestFit(_ sizes: [Int], floor: Int, fits: (Int) -> Bool, enough: (Int) -> Bool, tight: (Int) -> Bool = { _ in false }) -> Best {
        let sizes = sizes.sorted(), fitting = sizes.filter(fits)
        if let size = fitting.last(where: enough) { return Best(tokens: size, fits: true, enough: true, largest: size == fitting.last) }
        if let size = sizes.first(where: enough), tight(size) {
            return Best(tokens: size, fits: false, enough: true, largest: !sizes.contains { $0 > size && tight($0) }, tight: true)
        }
        if let size = fitting.last { return Best(tokens: size, fits: true, enough: false) }
        let top = sizes.max() ?? floor
        let size = min(floor, top)
        return Best(tokens: size, fits: false, enough: enough(size))
    }

    /// Best fit among `sizes` against the memory free now. The prompts llama-server keeps make no size too big, but one that
    /// is enough for coding and leaves them room comes before a larger one that doesn't (docs/design/review-fixes.md §21).
    static func bestFit(_ sizes: [Int], profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> Best {
        func best(_ memory: MemoryReading?) -> Best {
            bestFit(sizes, floor: codingFloor(sizes, record: record),
                    fits: { ContextAdvice.fits($0, profile: profile, memory: memory, record: record) },
                    enough: { enoughForCoding($0, record: record) },
                    tight: { ContextAdvice.justFits($0, profile: profile, memory: memory, record: record) })
        }
        let all = best(memory)
        guard let less = memory?.leavingPrompts(profile) else { return all }
        let roomy = best(less)
        guard roomy.fits, roomy.enough, roomy.tokens < all.tokens else { return all }
        return Best(tokens: roomy.tokens, fits: true, enough: true, largest: false)
    }

    /// Best fit for a model against the memory free now and Mason's record of it.
    public static func bestFit(_ profile: ModelMemoryProfile, memory: MemoryReading?, record: ModelRecord?) -> Best {
        let sizes = ladder(profile), best = bestFit(sizes, profile: profile, memory: memory, record: record)
        // The coding floor is too big for this Mac, even packed, but a smaller size isn't: that one, for short chats.
        func tooBig(_ tokens: Int, _ kv: String = CachePlan().kv) -> Bool {
            ModelMemory.assess(CachePlan(kv: kv).configured(profile), memory: memory, context: tokens).state == .tooLarge
        }
        guard !best.fits, let memory, tooBig(best.tokens), memory.processor || CachePlan.formats.allSatisfy({ tooBig(best.tokens, $0) }),
              let smaller = sizes.sorted().last(where: { $0 < best.tokens && !tooBig($0) }) else { return best }
        return Best(tokens: smaller, fits: false, enough: false)
    }

    // MARK: the chips

    /// The sizes on the chips: the best fit, the size below it, the size above it and the most the model holds.
    /// Duplicates drop out and the nearest remaining sizes fill in. A size chosen from All sizes or Custom size takes
    /// the place of the neighbour nearest to it.
    public static func chips(_ sizes: [Int], best: Int, chosen: Int? = nil, count: Int = chipCount) -> [Int] {
        let all = Array(Set(sizes + [best])).sorted()
        guard let at = all.firstIndex(of: best), let last = all.last else { return [] }
        var picked = [best]
        func add(_ size: Int) { if !picked.contains(size) { picked.append(size) } }
        if at > 0 { add(all[at - 1]) }
        if at + 1 < all.count { add(all[at + 1]) }
        add(last)
        var reach = 2
        let wanted = min(count, all.count)
        while picked.count < wanted, at - reach >= 0 || at + reach < all.count {
            if at - reach >= 0 { add(all[at - reach]) }
            if picked.count < wanted, at + reach < all.count { add(all[at + reach]) }
            reach += 1
        }
        if let chosen, !picked.contains(chosen) {
            let neighbours = picked.filter { $0 != best && $0 != last }
            if picked.count >= count, let out = neighbours.min(by: { abs($0 - chosen) < abs($1 - chosen) }), let index = picked.firstIndex(of: out) {
                picked[index] = chosen
            } else { picked.append(chosen) }
        }
        return picked.sorted()
    }
}

extension Agent {
    /// What a code session holds before the user has typed anything: the system message, the lines for the access
    /// level, and the definitions of the tools offered on its first step, as they are sent to the model.
    static func codeSessionInstructions() -> String {
        let session = Session(workspace: "")
        let folder = FileManager.default.temporaryDirectory
        // A home with nothing in it: Mason's own instructions, without the skills and bundles one user installed.
        let extra = (try? Workspace(path: folder.path)).map {
            Agent.extraTools(session: session, workspace: $0, home: folder.appendingPathComponent("mason-agent-no-home"))
        } ?? []
        let allowed = Agent.tools + extra
        let offered = Agent.offered(allowed, enabled: [])
        let definitions = offered.map { ["type": "function", "function": ["name": $0.name, "description": $0.description, "parameters": $0.parameters] as [String: Any]] as [String: Any] }
        let tools = (try? JSONSerialization.data(withJSONObject: definitions, options: [.sortedKeys])).map { String(decoding: $0, as: UTF8.self) }
            ?? offered.map { $0.name + " " + $0.description }.joined(separator: "\n")
        var parts = [Agent.systemPrompt(session)]
        if Agent.loaderTool(for: allowed, enabled: []) != nil { parts.append(Agent.groupsNote(for: allowed, enabled: [])) }
        parts += [Agent.levelContext(session), tools]
        return parts.joined(separator: "\n")
    }
}
