import Foundation

// What this Mac has with nothing else open (docs/design/model-pages.md, section 5): not a guess, but the least that other
// programs have held since Mason was installed, so macOS itself is still counted. Learned from the readings the pages use,
// kept in least-used.json, and shared by the app and the command line.

public enum LeastUsed {
    public static let fileName = "least-used.json"
    /// With less than this to give back there is nothing to say.
    static let worth: Int64 = 512 << 20, worthOnProcessor: Int64 = 2 << 30

    /// The same shape on every platform. A Mac's graphics share its memory, so only `System` says something here, in GiB.
    struct Kept: Codable, Equatable {
        var devices: [String: Double] = [:]
        var system: Double?
        enum CodingKeys: String, CodingKey { case devices = "Devices", system = "System" }
        init() {}
        init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            devices = try c.decodeIfPresent([String: Double].self, forKey: .devices) ?? [:]
            system = try c.decodeIfPresent(Double.self, forKey: .system)
        }
    }
    private static let lock = NSLock()
    private static var known: (file: String, kept: Kept)?
    /// The reading before this one, by data folder.
    private static var before: [String: Double] = [:]

    private static func stamp(_ file: URL) -> String { ModelLibrary.fileKey(file.path, try? FileManager.default.attributesOfItem(atPath: file.path)) }
    /// Read again when the file changed: the app and a terminal may learn at the same time.
    private static func load(_ home: URL) -> Kept {
        let file = home.appendingPathComponent(fileName), read = stamp(file)
        if let last = known, last.file == read { return last.kept }
        let kept = (try? Data(contentsOf: file)).flatMap { try? JSONDecoder().decode(Kept.self, from: $0) } ?? Kept()
        known = (read, kept)
        return kept
    }

    /// The least after one more value. It counts once it was seen twice in a row (the larger of the two), so one odd reading
    /// changes nothing.
    public static func next(_ least: Double?, before: Double?, now: Double) -> Double? {
        guard let before, now.isFinite, now >= 0 else { return least }
        return min(least ?? .greatestFiniteMagnitude, max(before, now))
    }
    /// Learns from a reading. What Mason's own models hold is still in it, which can only make it larger, never the least.
    public static func learn(_ mac: MacMemory = MacMemory.read(), home: URL = DataHome.url) {
        guard mac.physical > 0, let available = mac.available else { return }
        let used = Double(max(0, mac.physical - available)) / ModelMemory.gib
        lock.lock(); defer { lock.unlock() }
        var kept = load(home)
        let least = next(kept.system, before: before[home.path], now: used)
        before[home.path] = used
        guard let least, least != kept.system else { return }
        kept.system = least
        let file = home.appendingPathComponent(fileName)
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        guard let data = try? JSONEncoder().encode(kept), (try? data.write(to: file, options: .atomic)) != nil else { return }
        known = (stamp(file), kept)
    }
    /// The least other programs held, in bytes; nil while nothing was learned.
    public static func read(home: URL = DataHome.url) -> Int64? {
        lock.lock(); defer { lock.unlock() }
        return load(home).system.map { Int64(bounded: $0 * ModelMemory.gib) }
    }

    /// The memory with nothing else open; nil when that would give back too little to speak of. `stopping` are the loaded
    /// models that make room.
    public static func open(_ memory: CardMemory, stopping: [String] = [], home: URL = DataHome.url) -> CardMemory? {
        open(memory, stopping: stopping, least: read(home: home))
    }
    /// The same with what other programs held at the least already read.
    public static func open(_ memory: CardMemory, stopping: [String], least: Int64?) -> CardMemory? {
        guard let least else { return nil }
        let open = memory.open(least: least), back = open.free(stopping: stopping) - memory.free(stopping: stopping)
        return back >= (memory.processor ? worthOnProcessor : worth) ? open : nil
    }
}

extension CardMemory {
    /// The same Mac with nothing else open: other apps hold no more than `least`, and never more than they hold now.
    public func open(least: Int64) -> CardMemory {
        guard least < systemOthers else { return self }
        let held = loaded.reduce(Int64(0)) { $0 + $1.bytes }
        var open = self
        open.systemOthers = max(0, least)
        // Models may use what comes back up to Metal's limit.
        let free = min(ceiling, max(0, physical - open.systemOthers - held))
        open.others = min(others, max(0, ceiling - free - held))
        return open
    }
    /// What the pages go on showing after another reading: one that moved by less than half a gigabyte shows the same.
    public static func steady(_ shown: CardMemory?, _ now: CardMemory) -> CardMemory {
        guard var same = shown else { return now }
        let moved = abs(same.systemOthers - now.systemOthers)
        same.others = now.others; same.systemOthers = now.systemOthers
        return same == now && moved < 512 << 20 ? shown ?? now : now
    }

    // MARK: words (docs/design/model-pages.md, section 5)

    /// "Other apps are using 20.1 GB of this computer’s memory."
    public var appsLine: String { "Other apps are using \(ModelsWords.gb(systemOthers)) of this computer’s memory." }
    /// "M4 Max, 21.4 of 36 GB free": what is free for a model once the loaded ones at `stopping` have made room.
    public func freeLine(_ graphics: String, stopping: [String]) -> String {
        guard physical > 0 else { return "" }
        let left = Double(free(stopping: stopping)) / ModelMemory.gib, all = Int((Double(physical) / ModelMemory.gib).rounded())
        return (graphics.isEmpty ? "This Mac" : graphics) + ", \(ModelMemory.one(left)) of \(all) GB free"
    }
    /// "21.4 GB shared memory free".
    public func freeOnly(stopping: [String], kind: Bool = false) -> String {
        ModelsWords.gb(free(stopping: stopping)) + (kind ? processor ? " system memory" : " shared memory" : "") + " free"
    }
    /// "Shared memory", for the bar that says what other apps hold.
    public var kind: String { processor ? MemoryReading.system : MemoryReading.shared }
    /// "other apps use 20.1 of 36.0 GB".
    public var appsShare: String {
        let all = ModelsWords.gb(physical), apps = ModelsWords.gb(systemOthers)
        return "other apps use " + (apps.hasSuffix(" GB") && all.hasSuffix(" GB") ? String(apps.dropLast(3)) : apps) + " of " + all
    }
}
