import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// Reads Discover from Hugging Face (docs/design/discover.md, section 12): the day's list, a search, one model, what was
// made from it and the makers' pictures. The rules it follows are in Discover.swift.

/// Hugging Face asked Mason to slow down.
public struct HubBusy: Error, LocalizedError {
    public init() {}
    public var errorDescription: String? { DiscoverWords.busy }
}

/// One small answer from Hugging Face.
struct HubAnswer {
    var status: Int
    var type: String
    var data: Data
}

/// Small requests to Hugging Face's own hosts, each with a most it may read. The hosts and redirects follow the downloads'
/// rules (Downloader).
final class HubWeb: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    private struct Waiting { var most: Int; var data = Data(); var answer: HTTPURLResponse?; var done: CheckedContinuation<HubAnswer, Error> }
    private let rules = Downloader(allowedHosts: Hub.hosts)
    private let lock = NSLock()
    private var waiting: [Int: Waiting] = [:]
    private lazy var session = URLSession(configuration: .ephemeral, delegate: self, delegateQueue: nil)
    static let shared = HubWeb()

    /// Reads at most `most` bytes; what comes after is left. `range` asks for a part of a file.
    func read(_ url: URL, most: Int, range: Range<Int64>? = nil) async throws -> HubAnswer {
        guard rules.allowed(url) else { throw MasonError("Refusing to read from \(url.host ?? "an unknown host").") }
        var request = URLRequest(url: url)
        request.timeoutInterval = 30
        request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
        if let range { request.setValue("bytes=\(range.lowerBound)-\(range.upperBound - 1)", forHTTPHeaderField: "Range") }
        let task = lock.withLock { session.dataTask(with: request) }
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { done in
                lock.lock(); waiting[task.taskIdentifier] = Waiting(most: most, done: done); lock.unlock()
                task.resume()
            }
        } onCancel: { task.cancel() }
    }
    private func finish(_ task: Int, _ error: Error?) {
        lock.lock(); let found = waiting.removeValue(forKey: task); lock.unlock()
        guard let found else { return }
        if let answer = found.answer, error == nil {
            found.done.resume(returning: HubAnswer(status: answer.statusCode, type: answer.value(forHTTPHeaderField: "Content-Type") ?? "", data: found.data))
        } else { found.done.resume(throwing: (error as NSError?)?.code == NSURLErrorCancelled ? CancellationError() : MasonError(DiscoverWords.silent)) }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        guard let url = request.url, rules.allowed(url) else { completionHandler(nil); return }
        // The range goes with the redirect.
        var next = request
        if let range = task.originalRequest?.value(forHTTPHeaderField: "Range") { next.setValue(range, forHTTPHeaderField: "Range") }
        completionHandler(next)
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse, completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        lock.lock(); waiting[dataTask.taskIdentifier]?.answer = response as? HTTPURLResponse; lock.unlock()
        completionHandler(.allow)
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        lock.lock()
        waiting[dataTask.taskIdentifier]?.data.append(data)
        let full = waiting[dataTask.taskIdentifier].map { $0.data.count >= $0.most } ?? false
        lock.unlock()
        if full { finish(dataTask.taskIdentifier, nil); dataTask.cancel() }
    }
    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) { finish(task.taskIdentifier, error) }
}

/// Lets a few through at a time.
actor DiscoverTurns {
    private var free: Int
    private var queue: [CheckedContinuation<Void, Never>] = []
    init(_ most: Int) { free = most }
    private func take() async {
        if free > 0 { free -= 1; return }
        await withCheckedContinuation { queue.append($0) }
    }
    private func give() { if queue.isEmpty { free += 1 } else { queue.removeFirst().resume() } }
    nonisolated func run<T>(_ work: () async throws -> T) async throws -> T {
        await take()
        do {
            try Task.checkCancellation()
            let made = try await work()
            await give()
            return made
        } catch { await give(); throw error }
    }
}

/// Work that several may wait for at once: it is done once, and stopped when the last of them no longer waits.
final class SharedWork<Value: Sendable>: @unchecked Sendable {
    private struct Running { var id: UUID; var task: Task<Value, Error>; var waiting: Set<UUID> }
    private let lock = NSLock()
    private var running: [String: Running] = [:]

    func get(_ key: String, _ work: @escaping @Sendable () async throws -> Value) async throws -> Value {
        try Task.checkCancellation()
        let ticket = UUID()
        let mine = join(key, ticket, work)
        defer { leave(key, mine.id, ticket) }
        let value = try await withTaskCancellationHandler { try await mine.task.value } onCancel: { self.leave(key, mine.id, ticket) }
        try Task.checkCancellation()
        return value
    }
    private func join(_ key: String, _ ticket: UUID, _ work: @escaping @Sendable () async throws -> Value) -> Running {
        lock.lock(); defer { lock.unlock() }
        var mine = running[key] ?? Running(id: UUID(), task: Task { try await work() }, waiting: [])
        mine.waiting.insert(ticket)
        running[key] = mine
        return mine
    }
    /// Once for each that waits; the last one to go stops what isn't done yet.
    private func leave(_ key: String, _ id: UUID, _ ticket: UUID) {
        lock.lock()
        var last: Task<Value, Error>?
        if var mine = running[key], mine.id == id, mine.waiting.remove(ticket) != nil {
            if mine.waiting.isEmpty { last = mine.task }
            running[key] = mine.waiting.isEmpty ? nil : mine
        }
        lock.unlock()
        last?.cancel()
    }
}

/// One reader for the whole app; it may be called from any thread.
public final class DiscoverReader: @unchecked Sendable {
    public static let cacheFile = "discover-cache.json", searchFile = "discover-searches.json", pictureFolder = "discover-makers", shapesFile = "discover-shapes.json"
    public static let dayModels = 24, dayRequests = 240
    /// The day's list is read again after this long.
    public static let fresh: TimeInterval = 24 * 3600
    /// A search is answered from this Mac for this long.
    public static let searchFresh: TimeInterval = 3600
    static let searchesKept = 12
    static let pictureMost = 1 << 20, pageMost = 400_000, jsonMost = 32 << 20, keptShapes = 400, keptBuilds = 60
    /// What a header said is asked again after this long.
    static let shapeFresh: TimeInterval = 30 * 86400
    /// A request that got no answer for this long isn't sent again.
    static let patience: TimeInterval = 20

    typealias Read = (URL, Int) async throws -> HubAnswer
    typealias Header = (HubBuild, HubRepository, FitCheck?) async throws -> HubFile.Reading
    typealias Tensors = (HubBuild, HubRepository, GgufPlace) async throws -> GgufTensors?
    private let home: URL
    private let web: Read
    private let header: Header
    private let tensors: Tensors
    /// The llama-server that is asked what models need; nil when there is none.
    private let engine: () -> String?
    /// How long Mason waits before it asks once more for something that got no answer.
    var again: TimeInterval = 1
    /// Gets the files of a repository when they come from Hugging Face, and not when they were kept from before. Set before the
    /// first reading.
    public var filesArrived: (@Sendable (HubRepository) -> Void)?
    private let few = DiscoverTurns(6)
    private let lock = NSLock()
    private var entries: [String: Entry] = [:]
    private let asking = SharedWork<Asked>()
    private var models: [String: DiscoverModel] = [:]
    private var makers: [String: DiscoverMaker] = [:]
    private var shapes: [String: Shape]?
    /// Something in `shapes` isn't in its file yet.
    private var unsaved = false
    /// The shapes that are being worked out, each with how many readings of it there are.
    private var learning: [String: Int] = [:]
    private let headers = SharedWork<Bool>()
    /// Shapes the engine had no answer for, and builds whose list couldn't be found. They aren't asked for again while Mason is open.
    private var refused: Set<String> = []

    public convenience init(home: URL = DataHome.url) { self.init(home: home, web: { try await HubWeb.shared.read($0, most: $1) }) }
    /// The stand-ins are for tests: `web`, `header` and `tensors` for Hugging Face, `engine` for the one installed.
    init(home: URL, web: @escaping Read,
         header: @escaping Header = { try await HubFile.reading($0, in: $1, copies: $2) },
         tensors: @escaping Tensors = { build, repository, place in
             try await HubFile.tensors(build, in: repository, like: place) { url, range in try await HubWeb.shared.read(url, most: range.count, range: range) }
         },
         engine: @escaping () -> String? = { LlamaRuntime.find() }) {
        self.home = home; self.web = web; self.header = header; self.tensors = tensors; self.engine = engine
    }

    private func locked<T>(_ work: () throws -> T) rethrows -> T { lock.lock(); defer { lock.unlock() }; return try work() }

    // MARK: asking

    /// Counts the requests of one reading; past its limit, or once Hugging Face says to slow down, nothing more is asked.
    private final class Budget: @unchecked Sendable {
        private let lock = NSLock(), most: Int, all: Budget?
        private var used = 0, halted = false, lacking = false
        init(_ most: Int, of all: Budget? = nil) { self.most = most; self.all = all }
        /// For one part of the reading: it counts with the others, and knows what it missed itself.
        func part() -> Budget { Budget(0, of: self) }
        private func locked<T>(_ work: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return work() }
        var stopped: Bool { all?.stopped ?? locked { halted } }
        func stop() { all?.stop(); locked { halted = true; lacking = true } }
        /// Something wasn't answered, so what was read isn't whole.
        var missed: Bool { locked { lacking } }
        func miss() { locked { lacking = true }; all?.miss() }
        func take(_ count: Int = 1) -> Bool {
            let given: Bool
            if let all { given = all.take(count) } else {
                lock.lock(); defer { lock.unlock() }
                used += count
                given = !halted && used <= most
            }
            if !given { miss() }
            return given
        }
    }
    private static func encoded(_ text: String) -> String { text.addingPercentEncoding(withAllowedCharacters: CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-._~"))) ?? "" }
    private static func expand(_ fields: [String]) -> String { fields.map { "expand%5B%5D=" + $0 }.joined(separator: "&") }
    private static let fields = expand(["pipeline_tag", "tags", "trendingScore", "baseModels", "downloads", "gated"])
    private static let whole = fields + "&" + expand(["createdAt", "childrenModelCount", "evalResults", "safetensors", "cardData"])

    /// Why nothing was read: Hugging Face asked to slow down, or it didn't answer.
    private static func noAnswer(_ budget: Budget) -> Error { budget.stopped ? HubBusy() as Error : MasonError(DiscoverWords.silent) }

    /// One request, and a second one when the first got no answer. That something isn't there, or isn't open, is an answer. Without
    /// one the budget has a miss, so nobody takes it for "there is none".
    private func get(_ url: URL, _ most: Int, _ budget: Budget, costs: Int = 1) async throws -> HubAnswer {
        for second in [false, true] {
            if budget.stopped || costs > 0 && !budget.take(costs) { budget.miss(); throw DiscoverReader.noAnswer(budget) }
            let asked: (answer: HubAnswer?, took: TimeInterval) = try await few.run {
                let began = Date()
                do { let answer = try await self.web(url, most); return (answer, Date().timeIntervalSince(began)) }
                catch is CancellationError { throw CancellationError() }
                catch { return (nil, Date().timeIntervalSince(began)) }
            }
            if let answer = asked.answer {
                if answer.status == 429 { budget.stop(); throw HubBusy() }
                if [200, 401, 403, 404].contains(answer.status) { return answer }
            }
            if second || asked.took > DiscoverReader.patience { break }
            try await Task.sleep(nanoseconds: UInt64(again * 1_000_000_000))
        }
        budget.miss()
        throw MasonError(DiscoverWords.silent)
    }
    private func api(_ path: String, _ budget: Budget) async throws -> Any {
        guard let url = URL(string: "https://huggingface.co/api/" + path) else { throw MasonError(DiscoverWords.silent) }
        let answer = try await get(url, DiscoverReader.jsonMost, budget)
        guard answer.status == 200 else { throw MasonError("Hugging Face answered HTTP \(answer.status).") }
        guard let found = try? JSONSerialization.jsonObject(with: answer.data) else { budget.miss(); throw MasonError(DiscoverWords.silent) }
        return found
    }
    /// nil when it isn't there or there was no answer, which the budget tells apart; only a stop by the user is thrown.
    private func ask(_ path: String, _ budget: Budget) async throws -> Any? {
        do { return try await api(path, budget) }
        catch is CancellationError { throw CancellationError() }
        catch { return nil }
    }

    /// An entry of the Hub as Discover needs it.
    private struct Entry: @unchecked Sendable {
        var id: String, task: String, tags: [String], trending: Double, downloads: Int64, gated: Bool, made: Discover.Parent?
        var json: [String: Any]
        init?(_ json: [String: Any]) {
            guard let id = json["id"] as? String, DiscoverRx.has(id, #"^[A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*$"#) else { return nil }
            self.id = id; self.json = json
            task = json["pipeline_tag"] as? String ?? ""
            tags = json["tags"] as? [String] ?? []
            trending = (json["trendingScore"] as? NSNumber)?.doubleValue ?? 0
            downloads = DiscoverReader.whole(json["downloads"])
            gated = json["gated"] as? Bool ?? (json["gated"] is String)
            if let base = json["baseModels"] as? [String: Any], let up = base["models"] as? [[String: Any]] {
                made = Discover.Parent(base["relation"] as? String ?? "", up.compactMap { $0["id"] as? String }.filter { $0.contains("/") })
            }
        }
    }
    private static func whole(_ value: Any?) -> Int64 { (value as? NSNumber).map { Int64(bounded: $0.doubleValue) } ?? 0 }
    private func list(_ query: String, _ budget: Budget) async throws -> [Entry] {
        (try await ask("models?direction=-1&" + query, budget) as? [[String: Any]] ?? []).compactMap { Entry($0) }
    }
    /// What came of asking for one repository, for everyone who waited for it.
    private struct Asked: Sendable { var entry: Entry?; var missed: Bool; var stopped: Bool }
    /// One repository, asked for once while Mason is open; one that couldn't be read is asked for again. The day's list and a
    /// search that want it at the same time share the request, and stopping one of them leaves the other its answer.
    private func one(_ id: String, _ budget: Budget) async throws -> Entry? {
        let key = id.lowercased()
        if let known = locked({ entries[key] }) { return known }
        guard let safe = try? Hub.checked(id) else { return nil }
        let asked = try await asking.get(key) { [self] in
            // Its second try doesn't count with the reading that happened to ask first.
            let own = Budget(2)
            guard budget.take() else { return Asked(entry: nil, missed: true, stopped: budget.stopped) }
            let found = (try await ask("models/\(safe)?" + DiscoverReader.whole, own) as? [String: Any]).flatMap { Entry($0) }
            if let found { locked { entries[key] = found } }
            return Asked(entry: found, missed: own.missed, stopped: own.stopped)
        }
        if asked.stopped { budget.stop() }
        if asked.missed { budget.miss() }
        return asked.entry
    }
    /// The same work on each item, all at once (the requests wait their turn), in the order given.
    private static func each<T, R>(_ items: [T], _ work: @escaping (T) async throws -> R) async throws -> [R] {
        try await withThrowingTaskGroup(of: (Int, R).self) { group in
            for (index, item) in items.enumerated() { group.addTask { (index, try await work(item)) } }
            var made: [(Int, R)] = []
            for try await one in group { made.append(one) }
            return made.sorted { $0.0 < $1.0 }.map(\.1)
        }
    }

    // MARK: models

    private struct Group { var id: String; var trending: Double }
    /// Groups repositories under their models: the model's id and the trending score of everything under it.
    private func group(_ found: [Entry], words: [String], _ budget: Budget) async throws -> [Group] {
        let kept = found.filter { Discover.chats($0.task) && !Discover.helper($0.id, tags: $0.tags) }
        let roots = try await DiscoverReader.each(kept) { entry in
            Group(id: try await Discover.root(entry.id, made: entry.made, words: words) { try await self.one($0, budget)?.made }, trending: entry.trending)
        }
        var sums: [String: Double] = [:]
        for root in roots { sums[root.id.lowercased(), default: 0] += root.trending }
        // The model's own score counts too; it is added when the model is read.
        for entry in found where sums[entry.id.lowercased()] != nil { sums[entry.id.lowercased()]! -= entry.trending }
        return Discover.distinct(roots) { $0.id.lowercased() }.map { Group(id: $0.id, trending: sums[$0.id.lowercased()] ?? 0) }
    }

    /// Everything Discover shows about a model. nil when Hugging Face doesn't have it. One that got no answer is there with what is
    /// known of it (`unread`).
    private func fill(_ id: String, trending: Double, _ whole: Budget) async throws -> DiscoverModel? {
        if var known = locked({ models[id.lowercased()] }) { known.trending = max(known.trending, trending); return known }
        let about = whole.part(), files = whole.part(), others = whole.part()
        async let asked = one(id, about)
        async let made = list("limit=20&sort=downloads&filter=gguf&filter=" + DiscoverReader.encoded("base_model:quantized:" + id) + "&"
                              + DiscoverReader.expand(["downloads", "gated", "tags", "pipeline_tag", "gguf"]), files)
        async let page = page(id, others)
        guard let entry = try await asked else {
            guard about.missed else { return nil }
            var silent = DiscoverModel(id)
            silent.trending = trending; silent.unread = true; silent.missed = true
            return silent
        }
        let copies = try await made
        let own = entry.tags.contains { $0.lowercased() == "gguf" }
        let from = Discover.buildOf(id, copies.map { ($0.id, $0.gated) }) ?? (own ? id : nil)
        // One model whose files can't be read, or not in time, leaves the others as they are.
        var build: HubRepository?
        if let from {
            do { build = try await Hub.inspect(from, arrived: filesArrived) { try await self.api($0, files) } }
            catch is CancellationError { throw CancellationError() }
            catch {}
        }
        let told = ModelAbilities.parseHub(entry.json), file = copies.first { $0.id == from }.map { ModelAbilities.parseHub($0.json) } ?? build?.declared
        // A model whose files have an image reader gets it with the download, whatever the builds' own page is tagged.
        if let found = build, ModelPicks.projector(found.builds) != nil { build?.task = "image-text-to-text" }
        var model = DiscoverModel(entry.id)
        model.task = entry.task; model.trending = trending + entry.trending
        model.downloads = entry.downloads + copies.filter { $0.id.lowercased() != entry.id.lowercased() }.reduce(0) { $0 + $1.downloads }
        model.license = (entry.json["cardData"] as? [String: Any])?["license"] as? String ?? ""
        model.created = DiscoverReader.date(entry.json["createdAt"] as? String)
        let tensors = DiscoverReader.whole((entry.json["safetensors"] as? [String: Any])?["total"])
        model.parameters = told.parameters ?? (tensors > 0 ? tensors : file?.parameters ?? 0)
        let counts = entry.json["childrenModelCount"] as? [String: Any] ?? [:]
        func children(_ kind: String) -> Int { Int(DiscoverReader.whole(counts[kind])) }
        model.builds = children("quantized"); model.fineTunes = children("finetune"); model.addOns = children("adapter"); model.speedHelpers = children("drafter")
        model.words = Discover.words(try await page, id: entry.id)
        model.scores = DiscoverReader.scores(entry.json)
        model.tools = file?.toolCalls ?? told.toolCalls; model.thinks = file?.thinks ?? told.thinks
        // Files with no image reader can't read images here, whatever the maker's page says.
        model.images = build == nil ? told.vision : build?.projectorForDownload != nil
        model.audio = told.audio ?? (entry.task == "audio-text-to-text" ? true : nil)
        model.context = file?.contextTrain ?? told.contextTrain
        model.architecture = file?.architecture ?? ""
        model.build = Discover.whole(build, model.parameters)
        // Couldn't be read is not the same as having none.
        model.unread = build == nil && files.missed
        model.missed = files.missed || others.missed
        // Only what is whole is kept: the rest is asked for again.
        if !model.missed { let whole = model; locked { models[entry.id.lowercased()] = whole } }
        return model
    }
    private static func scores(_ json: [String: Any]) -> [DiscoverScore] {
        (json["evalResults"] as? [[String: Any]] ?? []).prefix(300).compactMap { result in
            guard let data = result["data"] as? [String: Any], let set = data["dataset"] as? [String: Any], let value = data["value"] as? NSNumber,
                  let id = set["id"] as? String, !id.isEmpty else { return nil }
            return DiscoverScore(id, set["task_id"] as? String ?? "", value.doubleValue, verified: result["verified"] as? Bool ?? false, notes: String((data["notes"] as? String ?? "").prefix(300)))
        }
    }
    /// "2026-12-10T00:00:00.000Z".
    static func date(_ text: String?) -> Date? {
        guard let text else { return nil }
        return ISO8601DateFormatter().date(from: DiscoverRx.replace(text, #"\.\d+"#, ""))
    }
    /// The words of a model's own page.
    private func page(_ id: String, _ budget: Budget) async throws -> String {
        guard let id = try? Hub.checked(id), let url = URL(string: "https://huggingface.co/\(id)/raw/main/README.md") else { return "" }
        do {
            let answer = try await get(url, DiscoverReader.pageMost, budget, costs: 0)
            return answer.status == 200 ? String(decoding: answer.data, as: UTF8.self) : ""
        } catch is CancellationError { throw CancellationError() } catch { return "" }
    }
    /// `arrived` is called after each, in the order they come.
    private func fillAll(_ groups: [Group], _ budget: Budget, arrived: ((DiscoverModel) async throws -> Void)? = nil) async throws -> [DiscoverModel] {
        let filled = try await DiscoverReader.each(groups) { group -> DiscoverModel? in
            let model = try await self.fill(group.id, trending: group.trending, budget)
            if let model { try await arrived?(model) }
            return model
        }
        return Discover.distinct(filled.compactMap { $0 }) { $0.id.lowercased() }
    }

    // MARK: the day's list

    private func save<T: Encodable>(_ value: T, _ name: String) {
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? encoder.encode(value) { try? data.write(to: home.appendingPathComponent(name), options: .atomic) }
    }
    private func load<T: Decodable>(_ kind: T.Type, _ name: String) -> T? {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        return (try? Data(contentsOf: home.appendingPathComponent(name))).flatMap { try? decoder.decode(kind, from: $0) }
    }
    /// The list as it was last read, whatever its age. Never asks Hugging Face.
    public func saved() -> DiscoverDay? {
        guard let day = load(DiscoverDay.self, DiscoverReader.cacheFile) else { return nil }
        locked { makers.merge(day.makers) { known, _ in known } }
        return day
    }
    /// The models that have been read while the list is still being read.
    private final class Arrived: @unchecked Sendable {
        private let lock = NSLock()
        private var all: [DiscoverModel] = []
        func add(_ model: DiscoverModel) -> [DiscoverModel] {
            lock.lock(); defer { lock.unlock() }
            if !all.contains(where: { $0.id.lowercased() == model.id.lowercased() }) { all.append(model) }
            return Discover.ranked(all) { [$0.trending] }
        }
    }
    /// Reads the day's list and keeps it. Throws when Hugging Face doesn't answer at all. `arrived` is called with the models read
    /// so far, most trending first, and how many there will be.
    public func day(arrived: (([DiscoverModel], Int) -> Void)? = nil) async throws -> DiscoverDay {
        let budget = Budget(DiscoverReader.dayRequests)
        let found = try await list("limit=100&sort=trendingScore&filter=gguf&" + DiscoverReader.fields, budget)
        guard !found.isEmpty else { throw DiscoverReader.noAnswer(budget) }
        let grouping = budget.part(), here = Arrived()
        let groups = Array(Discover.ranked(try await group(found, words: [], grouping)) { [$0.trending] }.prefix(DiscoverReader.dayModels))
        arrived?([], groups.count)
        let models = try await fillAll(groups, budget) { model in
            guard let arrived else { return }
            try await self.readMakers([model.maker], budget)
            arrived(here.add(model), groups.count)
        }
        guard models.contains(where: { !$0.unread }) else { throw DiscoverReader.noAnswer(budget) }
        // Only benchmarks two models share can be the day's coding score, so only their pages are read.
        var counts: [String: Int] = [:]
        for set in models.flatMap({ Discover.distinct($0.scores.map(\.dataset)) { $0 } }) { counts[set, default: 0] += 1 }
        let sets = counts.filter { $0.value > 1 && DiscoverRx.has($0.key, #"^[\w.-]+/[\w.-]+$"#) }
            .sorted { $0.value != $1.value ? $0.value > $1.value : $0.key < $1.key }.prefix(12).map(\.key)
        let pages = try await DiscoverReader.each(sets) { try await self.ask("datasets/" + $0, budget) as? [String: Any] }
        let about = Dictionary(uniqueKeysWithValues: zip(sets, pages.map { $0 ?? [:] }))
        let key = Discover.codingKey(models) { about[$0]?["tags"] as? [String] ?? [] }
        let pretty = (about[String(key.prefix { $0 != "|" })]?["cardData"] as? [String: Any])?["pretty_name"] as? String ?? ""
        try await readMakers(models.flatMap { [$0.maker, $0.buildMaker] }, budget)
        let day = DiscoverDay(at: Date(), models: models, makers: locked { makers }, codingKey: key, codingName: pretty.count < 40 ? pretty : "", loose: grouping.missed)
        save(day, DiscoverReader.cacheFile)
        return day
    }
    /// Asks again for the models something of was missing, and only for those. The same list when none of them answered.
    public func mend(_ day: DiscoverDay) async throws -> DiscoverDay {
        let missed = day.models.filter(\.missed)
        guard !missed.isEmpty else { return day }
        let budget = Budget(80)
        let read = try await fillAll(missed.map { Group(id: $0.id, trending: $0.trending) }, budget)
        try await readMakers(read.flatMap { [$0.maker, $0.buildMaker] }, budget)
        return with(day, read)
    }
    /// The list with models that were read again. What is worse than what it had is left out.
    public func with(_ day: DiscoverDay, _ newer: [DiscoverModel]) -> DiscoverDay {
        var better: [String: DiscoverModel] = [:]
        for model in newer {
            let key = model.id.lowercased()
            guard let had = day.models.first(where: { $0.id.lowercased() == key }), had.missed, !model.missed || had.unread && !model.unread else { continue }
            better[key] = model
            better[key]?.trending = had.trending
        }
        guard !better.isEmpty else { return day }
        var day = day
        day.models = day.models.map { better[$0.id.lowercased()] ?? $0 }
        day.makers = locked { makers }
        save(day, DiscoverReader.cacheFile)
        return day
    }

    // MARK: search and one model

    /// What one search found: the answer without the day's list, which is added when it is shown.
    private struct KeptSearch: Codable {
        var asked: String, at: Date, models: [DiscoverModel], makers: [String: DiscoverMaker]
    }
    /// What Hugging Face is asked for. The other filters are judged here, so searches that differ only in those share an answer.
    private static func asked(_ ask: DiscoverAsk) -> String {
        if !ask.repository.isEmpty { return ("repository " + ask.repository).lowercased() }
        if !ask.name.isEmpty || !ask.maker.isEmpty { return ("name " + ask.name + "|" + ask.maker).lowercased() }
        return "kind " + (ask.audio ? "audio" : ask.images ? "images" : "") + "|" + (ask.underGb.map { "\($0)" } ?? "")
    }
    private func keep(_ found: KeptSearch) {
        locked {
            let others = (load([KeptSearch].self, DiscoverReader.searchFile) ?? []).filter { $0.asked != found.asked }
            save(Array(([found] + others).prefix(DiscoverReader.searchesKept)), DiscoverReader.searchFile)
        }
    }

    /// The models to judge for an ask. A search from the last hour is answered from this Mac, and an older one when
    /// Hugging Face doesn't answer.
    public func search(_ ask: DiscoverAsk, day: DiscoverDay?) async throws -> [DiscoverModel] {
        let asked = DiscoverReader.asked(ask), kept = load([KeptSearch].self, DiscoverReader.searchFile)?.first { $0.asked == asked }
        // Without a name the answer leaves out what the day's list had, so it goes with that list.
        let ofTheDay = asked.hasPrefix("kind ")
        func answer(_ from: KeptSearch) -> [DiscoverModel] {
            locked {
                for m in from.models where models[m.id.lowercased()] == nil { models[m.id.lowercased()] = m }
                makers.merge(from.makers) { known, _ in known }
            }
            return Discover.distinct((ofTheDay ? day?.models ?? [] : []) + from.models) { $0.id.lowercased() }
        }
        if let kept {
            let age = Date().timeIntervalSince(kept.at)
            if age > -1, age < DiscoverReader.searchFresh, !(ofTheDay && (day?.at ?? .distantPast) > kept.at) { return answer(kept) }
        }
        do { return try await askHub(ask, day: day, asked: asked) }
        catch is CancellationError { throw CancellationError() }
        catch { if let kept { return answer(kept) }; throw error }
    }
    /// With a name, what Hugging Face finds; without, the day's list and what is trending of that kind.
    private func askHub(_ ask: DiscoverAsk, day: DiscoverDay?, asked: String) async throws -> [DiscoverModel] {
        let budget = Budget(120)
        // "There is none" is only said of an answer.
        func answered() throws { if budget.missed { throw DiscoverReader.noAnswer(budget) } }
        // Only a whole answer is kept: one with something missing is asked for again.
        func keepWhole(_ all: [DiscoverModel], _ wanted: Int) {
            guard all.count >= wanted, !budget.missed, locked({ all.allSatisfy { models[$0.id.lowercased()] != nil } }) else { return }
            let names = Set(all.flatMap { [$0.maker.lowercased(), $0.buildMaker.lowercased()] })
            keep(KeptSearch(asked: asked, at: Date(), models: all, makers: locked { makers.filter { names.contains($0.key) } }))
        }
        if !ask.repository.isEmpty {
            if let exact = try await model(ask.repository, budget) { keepWhole([exact], 1); return [exact] }
            try answered()
        }
        // An OWNER/NAME that isn't there may be the start of one that is: Hugging Face finds those by the same words.
        let typed = ask.repository.isEmpty ? ask.name : ask.repository, name = ask.repository.isEmpty ? ask.name : Discover.repo(ask.repository)
        let words = name.split(separator: " ").map(String.init), named = !words.isEmpty || !ask.maker.isEmpty
        let query = "&" + DiscoverReader.fields + (words.isEmpty ? "" : "&search=" + DiscoverReader.encoded(typed))
        var found: [Entry]
        if !ask.maker.isEmpty { found = try await list("limit=40&sort=trendingScore&author=" + DiscoverReader.encoded(ask.maker) + query, budget) }
        else if !words.isEmpty {
            // What people get most, and what is new: a model from this week has few downloads yet.
            async let most = list("limit=50&sort=downloads&filter=gguf" + query, budget)
            async let new = list("limit=20&sort=trendingScore&filter=gguf" + query, budget)
            let (a, b) = try await (most, new)
            found = Discover.distinct(Array(a.prefix(8)) + b.prefix(8) + a.dropFirst(8) + b.dropFirst(8)) { $0.id }
        } else {
            let kind = ask.audio ? "&pipeline_tag=any-to-any" : ask.images ? "&pipeline_tag=image-text-to-text" : ""
            // About two billion parameters to a gigabyte at the smaller sizes; the real files are judged afterwards.
            let size = ask.underGb.map { "&num_parameters=" + DiscoverReader.encoded("max:\(max(1, Int(bounded: ($0 * 2).rounded(.up))))B") } ?? ""
            found = try await list("limit=60&sort=trendingScore&filter=gguf" + kind + size + query, budget)
        }
        if found.isEmpty { try answered() }
        // A list from an earlier Mason, and what it couldn't read, are asked for again.
        if let day, day.facts == DiscoverDay.currentFacts { locked { for m in day.models where !m.missed && models[m.id.lowercased()] == nil { models[m.id.lowercased()] = m } } }
        let listed = named ? [] : day?.models ?? [], known = Set(listed.map { $0.id.lowercased() })
        // The search's own order holds: a group stands where its first repository does.
        let groups = try await group(found, words: words, budget).filter { !known.contains($0.id.lowercased()) }.prefix(named ? 14 : 8)
        let filled = try await fillAll(Array(groups), budget)
        try await readMakers(filled.map(\.maker), budget)
        if !found.isEmpty { keepWhole(filled, groups.count) }
        return listed + filled
    }
    /// One model by its repository. A build's name gives the model it was made from. nil when Hugging Face doesn't have it; throws
    /// when it doesn't answer.
    public func model(_ id: String) async throws -> DiscoverModel? {
        let budget = Budget(30), model = try await self.model(id, budget)
        if model == nil, budget.missed { throw DiscoverReader.noAnswer(budget) }
        return model
    }
    private func model(_ id: String, _ budget: Budget) async throws -> DiscoverModel? {
        guard let asked = try await one(try Hub.checked(id), budget) else { return nil }
        var entry = asked
        // Only from a build to what it is a build of: a fine-tune that was asked for stays itself.
        for _ in 0..<6 {
            guard let made = entry.made, made.relation == "quantized", made.models.count == 1, made.models[0].lowercased() != entry.id.lowercased(),
                  let above = try await one(made.models[0], budget) else { break }
            entry = above
        }
        guard var model = try await fill(entry.id, trending: 0, budget) else { return nil }
        // A repository of builds that was asked for shows its own, not those most people get.
        let named = asked.id.lowercased(), shown = model.build?.id.lowercased() ?? ""
        if !model.unread, named != entry.id.lowercased(), named != shown, asked.tags.contains(where: { $0.lowercased() == "gguf" }) {
            let part = budget.part()
            do {
                let own = try await files(asked.id, part)
                if !Discover.runnable(own).isEmpty { model.build = Discover.whole(own, model.parameters) }
            } catch is CancellationError { throw CancellationError() } catch {
                // What it has can't be used, or isn't there: the model's own builds stay. Without an answer they aren't what was asked for.
                if part.missed { model.build = nil; model.unread = true; model.missed = true }
            }
        }
        try await readMakers([model.maker, model.buildMaker], budget)
        return model
    }

    /// The files of one repository of builds.
    public func build(_ id: String) async throws -> HubRepository { try await files(id, Budget(4)) }
    private func files(_ id: String, _ budget: Budget) async throws -> HubRepository {
        var build = try await Hub.inspect(id, arrived: filesArrived) { try await self.api($0, budget) }
        if ModelPicks.projector(build.builds) != nil { build.task = "image-text-to-text" }
        return build
    }

    public struct Made: Equatable, Identifiable {
        public var id: String
        public var downloads: Int64
        public var gguf: Bool
    }
    /// What was made from a model: "quantized", "finetune", "adapter" or "drafter", most downloaded first.
    public func madeFrom(_ id: String, kind: String) async throws -> [Made] {
        let budget = Budget(2)
        let query = "models?direction=-1&limit=60&sort=downloads&" + DiscoverReader.expand(["downloads", "tags"]) + "&filter=" + DiscoverReader.encoded("base_model:\(kind):" + (try Hub.checked(id)))
        guard let found = try await ask(query, budget) as? [[String: Any]] else { throw DiscoverReader.noAnswer(budget) }
        return found.compactMap { Entry($0) }.map { Made(id: $0.id, downloads: $0.downloads, gguf: $0.tags.contains("gguf")) }
    }

    // MARK: what models need

    /// Models of one architecture, parameter count and declared context have the same layers, so what one file's header says
    /// about memory holds for all of them: most fine-tunes cost no reading at all. Those kept before a header said something new
    /// can't be decoded, so they are read again.
    private struct Shape: Codable {
        var bytes: Int64
        var profile: ModelMemoryProfile
        var at: Date
        /// Where that build's file has its list of tensors, and what it weighs.
        var place: GgufPlace?
        var own: BuildWeights?
        /// The weights of the builds whose own lists were read, by the hash of their first file.
        var builds: [String: BuildWeights]
    }
    private static func shape(_ m: DiscoverModel) -> String { m.architecture.isEmpty || m.parameters <= 0 ? "" : "\(m.architecture)|\(m.parameters)|\(m.context.map(String.init) ?? "")" }
    private static func hash(_ build: HubBuild) -> String { build.files.first?.sha256 ?? "" }
    private func knownShape(_ key: String) -> Shape? {
        locked {
            if shapes == nil { shapes = (load([String: Shape].self, DiscoverReader.shapesFile) ?? [:]).filter { $0.value.bytes > 0 } }
            return shapes?[key]
        }
    }
    private func saveShapes() {
        let kept: [String: Shape]? = locked {
            guard unsaved else { return nil }
            unsaved = false
            let newest = (shapes ?? [:]).sorted { $0.value.at > $1.value.at }.prefix(DiscoverReader.keptShapes)
            return Dictionary(uniqueKeysWithValues: newest.map { ($0.key, $0.value) })
        }
        if let kept { save(kept, DiscoverReader.shapesFile) }
    }
    /// An Intel Mac runs models on the processor, for which the engine has its own figures.
    private static func needsKey(_ shape: String, _ bytes: Int64) -> String { ModelNeeds.hubKey(shape, bytes: bytes, processor: MacMemory.read().processor) }

    /// What a build needs, when its own header or one of its shape was read; nil leaves the estimate from its size. With `needs` the
    /// engine itself worked it out.
    public func known(_ m: DiscoverModel, _ build: HubBuild) -> ModelMemoryProfile? {
        guard let repository = m.build else { return nil }
        let key = DiscoverReader.shape(m), shape = key.isEmpty ? nil : knownShape(key)
        var profile: ModelMemoryProfile
        // The file the card itself reads comes first, so the two never differ.
        if let file = HubFile.kept(build, in: repository) { profile = file.profile.withoutProjector }
        else if let shape {
            profile = HubFile.scale(shape.profile, bytes: shape.bytes, to: build)
            if let weights = shape.builds[DiscoverReader.hash(build)] { profile = weights.on(profile) }
        } else { return nil }
        if let shape, let figures = ModelNeeds.of(DiscoverReader.needsKey(key, shape.bytes), home: home) {
            profile.needs = ModelNeeds.moved(figures, by: profile.weightBytes - shape.profile.weightBytes)
        }
        if let reader = repository.projectorForDownload { profile.add(projector: Double(reader.bytes)) }
        return profile
    }
    /// What fits is still being worked out for this model, so nothing is said about it yet.
    public func checking(_ m: DiscoverModel) -> Bool {
        let key = DiscoverReader.shape(m)
        guard m.build != nil, !key.isEmpty, knownShape(key) == nil else { return false }
        return locked { learning[key] != nil }
    }
    /// Its header wasn't read, or the engine can still say more about it: it wasn't asked, or long ago.
    private func wanting(_ key: String, _ engine: String?) -> Bool {
        guard let shape = knownShape(key) else { return true }
        if locked({ refused.contains(key) }) { return false }
        return Date().timeIntervalSince(shape.at) > DiscoverReader.shapeFresh || engine != nil && ModelNeeds.of(DiscoverReader.needsKey(key, shape.bytes), home: home) == nil
    }

    /// Works out what models need: one header for each shape that isn't known, which the engine is asked about too, three at a
    /// time in the order given and at most `most`; then the lists of tensors of the builds that `builds` names. After `longest`
    /// no further header is begun: on a slow line the rest waits for the next time. `changed` is called whenever more is known.
    public func learn(_ wanted: [DiscoverModel], most: Int, builds: ((DiscoverModel) -> [HubBuild])? = nil, longest: TimeInterval? = nil, changed: @escaping () -> Void = {}) async {
        let all = wanted.filter { m in m.build.map { !$0.gated && !Discover.runnable($0).isEmpty } == true && !DiscoverReader.shape(m).isEmpty }
        guard !all.isEmpty else { return }
        let server = self.engine().flatMap { ModelNeeds.tool(beside: $0) == nil ? nil : $0 }
        let unknown = Array(Discover.distinct(all.filter { wanting(DiscoverReader.shape($0), server) }, DiscoverReader.shape).prefix(most))
        let three = DiscoverTurns(3), began = Date()
        if !unknown.isEmpty {
            locked { for m in unknown { learning[DiscoverReader.shape(m), default: 0] += 1 } }
            changed()
        }
        await withTaskGroup(of: Void.self) { group in
            for m in unknown {
                group.addTask {
                    let key = DiscoverReader.shape(m)
                    try? await three.run {
                        if let longest, Date().timeIntervalSince(began) >= longest { return }
                        _ = try await self.headers.get(key) { try await self.readHeader(m, key, server) }
                    }
                    self.learned(key)
                    changed()
                }
            }
        }
        if let builds, !Task.isCancelled {
            await withTaskGroup(of: Void.self) { group in
                for m in all { group.addTask { await self.readBuilds(m, builds, three, changed) } }
            }
        }
        // What was read stays known also when the rest is no longer waited for.
        saveShapes()
    }
    private func learned(_ key: String) {
        locked {
            let left = (learning[key] ?? 1) - 1
            learning[key] = left > 0 ? left : nil
        }
    }
    /// Reads the header of the smallest build and has the engine work out its sizes from it, with nothing downloaded.
    private func readHeader(_ m: DiscoverModel, _ key: String, _ engine: String?) async throws -> Bool {
        guard let repository = m.build, let smallest = Discover.runnable(repository).first else { return false }
        let copies = engine == nil ? nil : FitCheck.open(home)
        defer { copies?.close() }
        let read = try await header(smallest, repository, copies), before = knownShape(key)
        var shape = Shape(bytes: read.file.bytes, profile: read.file.profile.withoutProjector, at: Date(), place: read.place, own: read.own, builds: before?.builds ?? [:])
        shape.profile.chatTemplate = nil
        let hash = DiscoverReader.hash(smallest)
        if let own = read.own, !hash.isEmpty { shape.builds[hash] = own }
        if let engine {
            let needs = DiscoverReader.needsKey(key, shape.bytes)
            if let copies, read.copied {
                if before != nil { ModelNeeds.forget(needs, home: home) }
                let name = MacMemory.read().processor ? ModelNeeds.processorName : CachePlan().kv
                for size in ModelNeeds.fewSizes(shape.profile) {
                    guard await ModelNeeds.measure(needs, path: copies.model, model: "hub|" + key, runtime: engine, name: name, tokens: size, home: home) != nil else { break }
                }
            }
            if !Task.isCancelled, ModelNeeds.of(needs, home: home) == nil { locked { _ = refused.insert(key) } }
        }
        locked { shapes?[key] = shape; unsaved = true }
        return true
    }
    private func readBuilds(_ m: DiscoverModel, _ builds: @escaping (DiscoverModel) -> [HubBuild], _ three: DiscoverTurns, _ changed: @escaping () -> Void) async {
        let key = DiscoverReader.shape(m)
        guard let repository = m.build else { return }
        // A build's own weights can make another one the best, which is then read too.
        for _ in 0..<3 {
            guard !Task.isCancelled, let shape = knownShape(key), let place = shape.place, shape.own != nil else { return }
            let refused = locked { self.refused }
            let unread = Discover.distinct(builds(m).filter { build in
                let hash = DiscoverReader.hash(build)
                return !hash.isEmpty && shape.builds[hash] == nil && !refused.contains(hash)
            }) { DiscoverReader.hash($0) }
            if unread.isEmpty { return }
            await withTaskGroup(of: Void.self) { group in
                for build in unread {
                    group.addTask {
                        // No answer is not a refusal: it is asked for again the next time.
                        guard let list = try? await three.run({ Listed(tensors: try await self.tensors(build, repository, place)) }) else { return }
                        self.keep(BuildWeights(list.tensors, of: shape.profile), DiscoverReader.hash(build), key)
                    }
                }
            }
            changed()
        }
    }
    /// An answer about a build's list, also when it wasn't where the others have theirs.
    private struct Listed { var tensors: GgufTensors? }
    private func keep(_ weights: BuildWeights?, _ hash: String, _ key: String) {
        locked {
            guard let weights else { refused.insert(hash); return }
            if (shapes?[key]?.builds.count ?? 0) >= DiscoverReader.keptBuilds { shapes?[key]?.builds = [:] }
            shapes?[key]?.builds[hash] = weights
            unsaved = true
        }
    }

    // MARK: makers

    public func makerOf(_ id: String) -> DiscoverMaker? { locked { makers[id.lowercased()] } }
    public func makerName(_ id: String) -> String { makerOf(id).flatMap { $0.name.isEmpty ? nil : $0.name } ?? id }
    private func readMakers(_ ids: [String], _ budget: Budget) async throws {
        let unknown = Discover.distinct(ids.filter { makerOf($0) == nil && DiscoverRx.has($0, #"^[\w.-]+$"#) }) { $0.lowercased() }
        _ = try await DiscoverReader.each(unknown) { id in
            var about = try await self.ask("organizations/\(id)/overview", budget) as? [String: Any]
            if about == nil { about = try await self.ask("users/\(id)/overview", budget) as? [String: Any] }
            guard let about else { return }
            let name = about["fullname"] as? String ?? ""
            let maker = DiscoverMaker(name.isEmpty || name.count >= 60 ? id : DiscoverRx.replace(name, #",? (Inc|Ltd|LLC|GmbH)\.?$"#, "", any: false), picture: about["avatarUrl"] as? String ?? "")
            self.locked { self.makers[id.lowercased()] = maker }
        }
    }
    /// A maker's picture as a file on this Mac; nil when there is none or it can't be read.
    public func picture(_ maker: String) async -> URL? {
        guard let from = makerOf(maker)?.picture, !from.isEmpty, DiscoverRx.has(maker, #"^[\w-][\w.-]{0,95}$"#), let url = URL(string: from) else { return nil }
        let folder = home.appendingPathComponent(DiscoverReader.pictureFolder), file = folder.appendingPathComponent(maker.lowercased() + ".img")
        let kept = (try? FileManager.default.attributesOfItem(atPath: file.path))?[.modificationDate] as? Date
        if let kept, Date().timeIntervalSince(kept) < 30 * 86400 { return file }
        // One byte more than may be kept tells a picture that is too large from one that just fits.
        guard let answer = try? await few.run({ try await self.web(url, DiscoverReader.pictureMost + 1) }), answer.status == 200, answer.type.lowercased().hasPrefix("image/"),
              !answer.data.isEmpty, answer.data.count <= DiscoverReader.pictureMost, (try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)) != nil,
              (try? answer.data.write(to: file, options: .atomic)) != nil else { return kept == nil ? nil : file }
        return file
    }
}
