import Foundation

/// llama-server keeps the prompts it has read in the computer's memory, so going back to one doesn't read it again.
/// Unasked it takes up to 8 GB for them, which nobody sees. Mason gives it a share of the memory there is, and no more
/// than the model leaves: they are optional, the model comes first (docs/design/review-fixes.md §21).
public enum SavedPrompts {
    static let option = "--cache-ram"
    /// What llama-server reads when the option isn't given: an amount of the user's own, so Mason names none.
    static let variable = "LLAMA_ARG_CACHE_RAM"
    private static let step: Int64 = 256, most: Int64 = 8192, mib: Int64 = 1_048_576
    private static let lock = NSLock()
    private static var known: [String: Bool] = [:]

    /// An eighth of this Mac's memory in MiB, in steps of 256, at most 8 GB.
    static func limit(_ physical: Int64) -> Int64 {
        let steps = (Double(physical) / 8 / Double(step * mib)).rounded()
        return min(most, max(step, Int64(bounded: steps) * step))
    }
    /// What a start gets in MiB: what is left beside the model, at most that limit and at least one step. The limit when
    /// `left` isn't known.
    static func amount(_ physical: Int64, left: Int64?) -> Int64 {
        let top = limit(physical)
        guard let left else { return top }
        let steps = left / (step * mib)
        return min(top, max(step, steps * step))
    }

    /// What the user set for llama-server themselves, as they wrote it; nil when they set nothing.
    private static var own: String? { getenv(variable).map { String(cString: $0) }.flatMap { $0.isEmpty ? nil : $0 } }

    /// One build, by path, size and time, so an answer never outlives it.
    private static func key(_ server: String) -> String? {
        (try? FileManager.default.attributesOfItem(atPath: URL(fileURLWithPath: server).resolvingSymlinksInPath().path)).map { ModelLibrary.fileKey(server, $0) }
    }
    private static func answer(_ key: String) -> Bool? { lock.lock(); defer { lock.unlock() }; return known[key] }
    private static func remember(_ key: String, _ knows: Bool) { lock.lock(); known[key] = knows; lock.unlock() }

    /// Whether this build has the option, from its own help. It is asked once; a build that doesn't answer starts without it.
    private static func knows(_ server: String) async -> Bool {
        guard let key = key(server) else { return false }
        if let known = answer(key) { return known }
        guard let help = await ModelNeeds.run(server, ["--help"], timeout: 15) else { return false }
        let has = help.contains(option)
        remember(key, has)
        return has
    }

    /// Whether a start says how much: not to a build that doesn't know the option, nor when the user set an amount.
    static func limited(_ server: String) async -> Bool {
        guard own == nil else { return false }
        return await knows(server)
    }
    /// What such a start gets, with what is free now beside all the model takes (nil: not known). It is one memory for the
    /// processor and the graphics, so Metal's limit doesn't matter here.
    static func arguments(beside need: Int64?) -> [String] {
        let mac = MacMemory.read(), free = min(mac.physical, mac.systemFree + ModelServer.leavingBytes)
        var left: Int64?
        if let need { left = free - need }
        return [option, String(amount(mac.physical, left: left))]
    }

    /// The bytes they may take on a Mac with this much memory. An engine that wasn't asked yet counts as one that has the
    /// option, as every current one does.
    public static func room(_ physical: Int64, runtime: String? = LlamaRuntime.find()) -> Int64 {
        if let runtime, let key = key(runtime), answer(key) == false { return 0 }
        if let set = own.flatMap({ Int64($0) }), set >= 0 { return min(set, physical / mib) * mib }
        return limit(physical) * mib
    }
}
