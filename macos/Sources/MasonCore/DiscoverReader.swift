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

    /// Reads at most `most` bytes; what comes after is left.
    func read(_ url: URL, most: Int) async throws -> HubAnswer {
        guard rules.allowed(url) else { throw MasonError("Refusing to read from \(url.host ?? "an unknown host").") }
        var request = URLRequest(url: url)
        request.timeoutInterval = 30
        request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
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
        completionHandler(request.url.map(rules.allowed) == true ? request : nil)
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

/// One reader for the whole app; it may be called from any thread.
public final class DiscoverReader: @unchecked Sendable {
    public static let cacheFile = "discover-cache.json", searchFile = "discover-searches.json", pictureFolder = "discover-makers", shapesFile = "discover-shapes.json"
    public static let dayModels = 24, dayRequests = 200
    /// The day's list is read again after this long.
    public static let fresh: TimeInterval = 24 * 3600
    /// A search is answered from this Mac for this long.
    public static let searchFresh: TimeInterval = 3600
    static let searchesKept = 12
    static let pictureMost = 1 << 20, pageMost = 400_000, jsonMost = 32 << 20, keptShapes = 400

    typealias Read = (URL, Int) async throws -> HubAnswer
    typealias Header = (HubBuild, HubRepository) async throws -> HubFile
    private let home: URL
    private let web: Read
    private let header: Header
    private let few = DiscoverTurns(6)
    private let lock = NSLock()
    private var entries: [String: Task<Entry?, Error>] = [:]
    private var models: [String: DiscoverModel] = [:]
    private var makers: [String: DiscoverMaker] = [:]
    private var shapes: [String: Shape]?

    public convenience init(home: URL = DataHome.url) {
        self.init(home: home, web: { try await HubWeb.shared.read($0, most: $1) }, header: { try await HubFile.read($0, in: $1) })
    }
    /// `web` and `header` are stand-ins for Hugging Face in tests.
    init(home: URL, web: @escaping Read, header: @escaping Header = { try await HubFile.read($0, in: $1) }) { self.home = home; self.web = web; self.header = header }

    private func locked<T>(_ work: () throws -> T) rethrows -> T { lock.lock(); defer { lock.unlock() }; return try work() }

    // MARK: asking

    /// Counts the requests of one reading; past its limit, or once Hugging Face says to slow down, nothing more is asked.
    private final class Budget: @unchecked Sendable {
        private let lock = NSLock(), most: Int
        private var used = 0, halted = false, lacking = false
        init(_ most: Int) { self.most = most }
        var stopped: Bool { lock.lock(); defer { lock.unlock() }; return halted }
        func stop() { lock.lock(); halted = true; lock.unlock() }
        /// Something wasn't answered, so what was read isn't whole.
        var missed: Bool { lock.lock(); defer { lock.unlock() }; return lacking || halted || used > most }
        func miss() { lock.lock(); lacking = true; lock.unlock() }
        func take(_ count: Int = 1) -> Bool { lock.lock(); defer { lock.unlock() }; used += count; return !halted && used <= most }
    }
    private static func encoded(_ text: String) -> String { text.addingPercentEncoding(withAllowedCharacters: CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-._~"))) ?? "" }
    private static func expand(_ fields: [String]) -> String { fields.map { "expand%5B%5D=" + $0 }.joined(separator: "&") }
    private static let fields = expand(["pipeline_tag", "tags", "trendingScore", "baseModels", "downloads", "gated"])
    private static let whole = fields + "&" + expand(["createdAt", "childrenModelCount", "evalResults", "safetensors", "cardData"])

    /// Asks, and notes in the budget when there was no answer. That something isn't there, or isn't open, is an answer.
    private func get(_ url: URL, _ most: Int, _ budget: Budget?) async throws -> HubAnswer {
        do {
            let answer = try await web(url, most)
            if ![200, 401, 403, 404].contains(answer.status) { budget?.miss() }
            return answer
        } catch { budget?.miss(); throw error }
    }
    private func api(_ path: String, _ budget: Budget? = nil) async throws -> Any {
        guard let url = URL(string: "https://huggingface.co/api/" + path) else { throw MasonError(DiscoverWords.silent) }
        let answer = try await get(url, DiscoverReader.jsonMost, budget)
        if answer.status == 429 { throw HubBusy() }
        guard answer.status == 200 else { throw MasonError("Hugging Face answered HTTP \(answer.status).") }
        return try JSONSerialization.jsonObject(with: answer.data)
    }
    /// nil when it can't be read; only a stop by the user is thrown.
    private func ask(_ path: String, _ budget: Budget) async throws -> Any? {
        guard budget.take() else { return nil }
        do { let found: Any = try await few.run { try await self.api(path, budget) }; return found }
        catch is CancellationError { throw CancellationError() }
        catch is HubBusy { budget.stop(); return nil }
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
    /// One repository, asked for once while Mason is open; one that couldn't be read is asked for again.
    private func one(_ id: String, _ budget: Budget) async throws -> Entry? {
        try Task.checkCancellation()
        let key = id.lowercased()
        let asked: Task<Entry?, Error> = locked {
            if let known = entries[key] { return known }
            let task = Task<Entry?, Error> { [self] in
                guard let id = try? Hub.checked(id) else { return nil }
                return (try await ask("models/\(id)?" + DiscoverReader.whole, budget) as? [String: Any]).flatMap { Entry($0) }
            }
            entries[key] = task
            return task
        }
        let entry = try? await asked.value
        if entry == nil { locked { entries[key] = nil } }
        return entry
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

    /// Everything Discover shows about a model. nil when Hugging Face doesn't have it.
    private func fill(_ id: String, trending: Double, _ budget: Budget) async throws -> DiscoverModel? {
        if var known = locked({ models[id.lowercased()] }) { known.trending = max(known.trending, trending); return known }
        async let asked = one(id, budget)
        async let made = list("limit=20&sort=downloads&filter=gguf&filter=" + DiscoverReader.encoded("base_model:quantized:" + id) + "&"
                              + DiscoverReader.expand(["downloads", "gated", "tags", "pipeline_tag", "gguf"]), budget)
        async let page = page(id, budget)
        guard let entry = try await asked else { return nil }
        let copies = try await made
        let own = entry.tags.contains { $0.lowercased() == "gguf" }
        let from = Discover.buildOf(id, copies.map { ($0.id, $0.gated) }) ?? (own ? id : nil)
        var build: HubRepository?
        if let from, budget.take(2) {
            do { build = try await few.run { try await Hub.inspect(from) { try await self.api($0, budget) } } }
            catch is CancellationError { throw CancellationError() }
            catch is HubBusy { budget.stop() }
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
        if !budget.missed, build != nil || from == nil { let model = model; locked { models[entry.id.lowercased()] = model } }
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
            let answer = try await few.run { try await self.get(url, DiscoverReader.pageMost, budget) }
            return answer.status == 200 ? String(decoding: answer.data, as: UTF8.self) : ""
        } catch is CancellationError { throw CancellationError() } catch { return "" }
    }
    private func fillAll(_ groups: [Group], _ budget: Budget) async throws -> [DiscoverModel] {
        Discover.distinct(try await DiscoverReader.each(groups) { try await self.fill($0.id, trending: $0.trending, budget) }.compactMap { $0 }) { $0.id.lowercased() }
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
    /// Reads the day's list and keeps it. Throws when Hugging Face doesn't answer at all.
    public func day() async throws -> DiscoverDay {
        let budget = Budget(DiscoverReader.dayRequests)
        let found = try await list("limit=100&sort=trendingScore&filter=gguf&" + DiscoverReader.fields, budget)
        guard !found.isEmpty else { throw budget.stopped ? HubBusy() as Error : MasonError(DiscoverWords.silent) }
        let groups = Discover.ranked(try await group(found, words: [], budget)) { [$0.trending] }.prefix(DiscoverReader.dayModels)
        let models = try await fillAll(Array(groups), budget)
        guard !models.isEmpty else { throw budget.stopped ? HubBusy() as Error : MasonError(DiscoverWords.silent) }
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
        let day = DiscoverDay(at: Date(), models: models, makers: locked { makers }, codingKey: key, codingName: pretty.count < 40 ? pretty : "")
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
        // Only a whole answer is kept: one with something missing is asked for again.
        func keepWhole(_ all: [DiscoverModel], _ wanted: Int) {
            guard all.count >= wanted, !budget.missed, locked({ all.allSatisfy { models[$0.id.lowercased()] != nil } }) else { return }
            let names = Set(all.flatMap { [$0.maker.lowercased(), $0.buildMaker.lowercased()] })
            keep(KeptSearch(asked: asked, at: Date(), models: all, makers: locked { makers.filter { names.contains($0.key) } }))
        }
        if !ask.repository.isEmpty {
            guard let exact = try await model(ask.repository, budget) else { return [] }
            keepWhole([exact], 1)
            return [exact]
        }
        let words = ask.name.split(separator: " ").map(String.init), named = !words.isEmpty || !ask.maker.isEmpty
        let query = "&" + DiscoverReader.fields + (words.isEmpty ? "" : "&search=" + DiscoverReader.encoded(ask.name))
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
        if found.isEmpty, named || day == nil {
            if budget.stopped { throw HubBusy() }
            guard try await self.ask("models?limit=1", budget) != nil else { throw budget.stopped ? HubBusy() as Error : MasonError(DiscoverWords.silent) }
        }
        locked { for m in day?.models ?? [] where models[m.id.lowercased()] == nil { models[m.id.lowercased()] = m } }
        let listed = named ? [] : day?.models ?? [], known = Set(listed.map { $0.id.lowercased() })
        // The search's own order holds: a group stands where its first repository does.
        let groups = try await group(found, words: words, budget).filter { !known.contains($0.id.lowercased()) }.prefix(named ? 14 : 8)
        let filled = try await fillAll(Array(groups), budget)
        try await readMakers(filled.map(\.maker), budget)
        if !found.isEmpty { keepWhole(filled, groups.count) }
        return listed + filled
    }
    /// One model by its repository. A build's name gives the model it was made from.
    public func model(_ id: String) async throws -> DiscoverModel? { try await model(id, Budget(30)) }
    private func model(_ id: String, _ budget: Budget) async throws -> DiscoverModel? {
        guard var entry = try await one(try Hub.checked(id), budget) else {
            if budget.stopped { throw HubBusy() }
            return nil
        }
        // Only from a build to what it is a build of: a fine-tune that was asked for stays itself.
        for _ in 0..<6 {
            guard let made = entry.made, made.relation == "quantized", made.models.count == 1, made.models[0].lowercased() != entry.id.lowercased(),
                  let above = try await one(made.models[0], budget) else { break }
            entry = above
        }
        let model = try await fill(entry.id, trending: 0, budget)
        if let model { try await readMakers([model.maker, model.buildMaker], budget) }
        return model
    }

    /// The files of one repository of builds.
    public func build(_ id: String) async throws -> HubRepository {
        var build = try await few.run { try await Hub.inspect(id) { try await self.api($0) } }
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
        guard let found = try await ask(query, budget) as? [[String: Any]] else { throw budget.stopped ? HubBusy() as Error : MasonError(DiscoverWords.silent) }
        return found.compactMap { Entry($0) }.map { Made(id: $0.id, downloads: $0.downloads, gguf: $0.tags.contains("gguf")) }
    }

    // MARK: what models need

    /// Models of one architecture, parameter count and declared context have the same layers, so what one file's header says
    /// about memory holds for all of them: most fine-tunes cost no reading at all. Those kept before a header said something new
    /// can't be decoded, so they are read again.
    private struct Shape: Codable { var bytes: Int64; var profile: ModelMemoryProfile; var at: Date }
    private static func shape(_ m: DiscoverModel) -> String { m.architecture.isEmpty || m.parameters <= 0 ? "" : "\(m.architecture)|\(m.parameters)|\(m.context.map(String.init) ?? "")" }
    private func knownShape(_ key: String) -> Shape? {
        locked {
            if shapes == nil { shapes = (load([String: Shape].self, DiscoverReader.shapesFile) ?? [:]).filter { $0.value.bytes > 0 } }
            return shapes?[key]
        }
    }
    /// What a build needs, when its own header or one of its shape was read; nil leaves the estimate from its size.
    public func known(_ m: DiscoverModel, _ build: HubBuild) -> ModelMemoryProfile? {
        guard let repository = m.build else { return nil }
        // The file the card itself reads comes first, so the two never differ.
        if let file = HubFile.kept(build, in: repository) { return file.profile }
        let key = DiscoverReader.shape(m)
        guard !key.isEmpty, let shape = knownShape(key) else { return nil }
        var profile = HubFile.scale(shape.profile, bytes: shape.bytes, to: build)
        if let reader = repository.projectorForDownload { profile.add(projector: Double(reader.bytes)) }
        return profile
    }
    /// Reads the headers of the shapes not known yet, in the order given and at most `most`, three at a time. `changed` is
    /// called after each.
    public func learn(_ wanted: [DiscoverModel], most: Int, changed: @escaping () -> Void = {}) async {
        let unknown = Discover.distinct(wanted.filter { $0.build?.gated == false && !DiscoverReader.shape($0).isEmpty && knownShape(DiscoverReader.shape($0)) == nil }, DiscoverReader.shape).prefix(most)
        guard !unknown.isEmpty else { return }
        let three = DiscoverTurns(3)
        _ = try? await DiscoverReader.each(Array(unknown)) { m in
            guard let repository = m.build, let smallest = Discover.runnable(repository).first else { return }
            guard let file = try? await three.run({ try await self.header(smallest, repository) }) else { return }
            var profile = file.profile.withoutProjector
            profile.chatTemplate = nil
            let shape = Shape(bytes: file.bytes, profile: profile, at: Date())
            self.locked { self.shapes?[DiscoverReader.shape(m)] = shape }
            changed()
        }
        let kept = locked { () -> [String: Shape] in
            let newest = (shapes ?? [:]).sorted { $0.value.at > $1.value.at }.prefix(DiscoverReader.keptShapes)
            return Dictionary(uniqueKeysWithValues: newest.map { ($0.key, $0.value) })
        }
        save(kept, DiscoverReader.shapesFile)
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
