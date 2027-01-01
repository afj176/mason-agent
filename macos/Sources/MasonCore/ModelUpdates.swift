import Foundation

// Newer versions of models that are here (docs/design/model-pages.md §7): what Hugging Face has of them now, and what has to
// be downloaded for it. How an update takes the old one's place is in ModelSwap.

/// A newer version of a model that is here. With `place`, the file it replaces, it takes that one's place; without, the file
/// belongs to another program and the newer one is a model of its own.
public struct ModelUpdate: Equatable {
    public let repository: String
    /// The build as it is on Hugging Face now.
    public let build: HubBuild
    /// What has to be downloaded for it, a changed picture reader included.
    public let files: [HubBuild]
    public let place: String?
    /// All of it, with what stays as it is.
    public let whole: Int64
    public var fetch: Int64 { files.reduce(0) { $0 + $1.bytes } }

    public static let title = "Newer version available"
    /// "Update, 10.4 GB", or "Get it, 21.9 GB" where the old file stays.
    public var button: String { (place != nil ? "Update, " : "Get it, ") + ModelsWords.gb(fetch) }
    /// What the button does, under it or as its help.
    public var hint: String {
        if place == nil { return "The file you have belongs to another program and stays where it is." }
        return fetch < whole ? "Only what changed is downloaded. It takes the place of the one you have." : "It takes the place of the one you have."
    }
    /// Said after an update of the model that is loaded: it goes on with the file it was started from.
    public static let nextTime = "The newer version is used the next time you load this model."
    public static let stopped = "The newer version stopped downloading"
    /// "Newer version: 5.1 of 10.4 GB · 2 min left".
    public static func coming(_ line: String) -> String { "Newer version: " + line }
}

/// What Hugging Face has now of the models that are here, one list for the app and the terminal. A repository is asked for at
/// most once a day, and not at all while "Check for updates" is off. The request names only the repository, and goes without the
/// user's key. The list keeps its files with size and hash, and a model has a newer version when its build has other files now.
public final class ModelUpdates: @unchecked Sendable {
    struct File: Codable, Equatable {
        var path: String, size: Int64, hash: String, lfs = true
        enum CodingKeys: String, CodingKey { case path = "Path", size = "Size", hash = "Hash", lfs = "Lfs" }
    }
    /// One repository as it was when it was last read. A repository that is gone or closed has no files.
    struct Read: Codable, Equatable {
        var checked: Date, files: [File]
        enum CodingKeys: String, CodingKey { case checked = "Checked", files = "Files" }
    }
    private struct Saved: Codable {
        var version = 1, repositories: [String: Read]
        enum CodingKeys: String, CodingKey { case version = "Version", repositories = "Repositories" }
    }

    private let home: URL, file: URL
    private let lock = NSLock()
    /// By the repository in small letters, as Hugging Face compares them.
    private var read: [String: (id: String, last: Read)] = [:]
    private var builds: [String: [HubBuild]] = [:]
    /// When an answer last failed to come, and what is being asked for now.
    private var tried: [String: Date] = [:], asking: Set<String> = []
    private var seen: Date?

    public init(home: URL = DataHome.url) {
        self.home = home; file = home.appendingPathComponent("model-updates.json")
        refresh()
    }

    /// "Check for updates" in the settings.
    private var allowed: Bool { UpdateCheck.load(home: home).enabled }

    private var written: Date? { (try? FileManager.default.attributesOfItem(atPath: file.path))?[.modificationDate] as? Date }

    /// Takes over what the app or the terminal beside this one has read since. It is only what Hugging Face said, so a list that
    /// can't be read is asked for again. The caller holds the lock, or is the only one.
    private func refresh() {
        guard let now = written, now != seen else { return }
        seen = now
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: file), data.count <= 16 << 20, let saved = try? decoder.decode(Saved.self, from: data), saved.version == 1 else { return }
        for (id, one) in saved.repositories where (read[id.lowercased()]?.last.checked ?? .distantPast) < one.checked {
            read[id.lowercased()] = (id, one); builds[id.lowercased()] = nil
        }
    }

    private func learn(_ repository: String, _ files: [File], at: Date) {
        lock.withLock {
            refresh()
            let key = repository.lowercased()
            read[key] = (repository, Read(checked: at, files: files)); builds[key] = nil; tried[key] = nil
            let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
            guard let data = try? encoder.encode(Saved(repositories: Dictionary(read.values.map { ($0.id, $0.last) }) { $1 })) else { return }
            try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
            if (try? data.write(to: file, options: .atomic)) != nil { seen = written }
        }
    }

    /// What was read anyway, for a list of builds or before a download.
    public func learn(_ repository: HubRepository, at: Date = Date()) {
        learn(repository.id, repository.builds.flatMap(\.files).map { File(path: $0.file, size: $0.bytes, hash: $0.sha256.lowercased()) }, at: at)
    }

    /// What Discover read, when it is a repository a model here came from: nobody has to ask for it again today. Returns whether
    /// it is one.
    @discardableResult
    public func learnAgain(_ repository: HubRepository, at: Date = Date()) -> Bool {
        guard lock.withLock({ refresh(); return read[repository.id.lowercased()] != nil }) else { return false }
        learn(repository, at: at)
        return true
    }

    /// A repository that turned out to be gone or closed.
    public func learnGone(_ repository: String, at: Date = Date()) { learn(repository, [], at: at) }

    /// Whether any of the models' repositories is to be asked for now.
    public func isDue(_ models: [LocalModel], now: Date = Date()) -> Bool {
        guard allowed else { return false }
        let records = DownloadRecords.load(home: home)
        return lock.withLock { refresh(); return !waiting(models, records, now).isEmpty }
    }

    /// Where a model came from, when Mason knows: by its download, in whichever folder that is now, or by its place in the
    /// Hugging Face cache. Nobody knows it of a file that was put somewhere by hand.
    public static func repository(of model: LocalModel, _ records: [DownloadRecord]) -> String? {
        if let record = record(of: model.path, in: records) { return record.repository }
        return model.path.contains("/models--") ? model.repository : nil
    }

    static func record(of path: String, in records: [DownloadRecord]) -> DownloadRecord? {
        if let exact = records.last(where: { $0.path == path }) { return exact }
        // The walk of a folder may spell its path another way than the download did: through a link, or with other letters for an ü.
        let name = (path as NSString).lastPathComponent
        return records.last { ($0.path as NSString).lastPathComponent == name && same($0.path, path) }
    }
    /// The same file, however its path is spelled.
    public static func same(_ one: String, _ other: String) -> Bool { one == other || spelled(one) == spelled(other) }
    private static func spelled(_ path: String) -> String { URL(fileURLWithPath: path).resolvingSymlinksInPath().path.precomposedStringWithCanonicalMapping }

    /// The repositories of the models Mason can run.
    private static func repositories(_ models: [LocalModel], _ records: [DownloadRecord]) -> [String] {
        var found: [String] = []
        for model in models where !model.transformers {
            guard let id = repository(of: model, records), !found.contains(where: { $0.lowercased() == id.lowercased() }), model.startable else { continue }
            found.append(id)
        }
        return found
    }

    /// The caller holds the lock.
    private func waiting(_ models: [LocalModel], _ records: [DownloadRecord], _ now: Date) -> [String] {
        ModelUpdates.repositories(models, records).filter { id in
            let key = id.lowercased()
            if asking.contains(key) { return false }
            if let failed = tried[key], now >= failed, now.timeIntervalSince(failed) < 3600 { return false }
            guard let last = read[key]?.last.checked else { return true }
            // A time to come was written by a clock that was wrong.
            return now.timeIntervalSince(last) >= UpdateCheck.interval || last.timeIntervalSince(now) > 3600
        }
    }

    /// Asks for the repositories of the models that weren't asked for today, four at once at most. Returns whether any was read.
    /// A failure is silent, and tried again after an hour.
    @discardableResult
    public func check(_ models: [LocalModel], now: Date = Date(), inspect: @escaping (String) async throws -> HubRepository = { try await Hub.files($0) }) async -> Bool {
        guard allowed else { return false }
        let records = DownloadRecords.load(home: home)
        let due = lock.withLock { () -> [String] in
            refresh()
            let due = waiting(models, records, now)
            asking.formUnion(due.map { $0.lowercased() })
            return due
        }
        guard !due.isEmpty else { return false }
        defer { lock.withLock { asking.subtract(due.map { $0.lowercased() }) } }
        return await withTaskGroup(of: Bool.self) { group in
            var left = due[...], any = false
            func next() {
                guard !Task.isCancelled, let id = left.popFirst() else { return }
                group.addTask { await self.ask(id, now, inspect) }
            }
            for _ in 0..<4 { next() }
            while let answered = await group.next() { any = any || answered; next() }
            return any
        }
    }

    private func ask(_ id: String, _ now: Date, _ inspect: (String) async throws -> HubRepository) async -> Bool {
        do {
            let found = try await inspect(id)
            // Under the name the models have: a repository may have been given another one.
            learn(id, found.builds.flatMap(\.files).map { File(path: $0.file, size: $0.bytes, hash: $0.sha256.lowercased()) }, at: now)
            return true
        } catch is HubGone {
            learn(id, [], at: now)
        } catch {
            if !Task.isCancelled { lock.withLock { tried[id.lowercased()] = now } }
        }
        return false
    }

    /// What to say when no model has a newer version: that they are up to date only when Hugging Face said so.
    public func nothing(_ models: [LocalModel], now: Date = Date()) -> String {
        guard allowed else { return "Update checks are off. /update on switches them back on." }
        let from = ModelUpdates.repositories(models, DownloadRecords.load(home: home))
        if from.isEmpty { return "None of these models came from Hugging Face, so Mason doesn’t know of newer ones." }
        let answered = lock.withLock { from.allSatisfy { id in read[id.lowercased()].map { now.timeIntervalSince($0.last.checked) < UpdateCheck.interval } ?? false } }
        return answered ? "Your models are up to date." : "Hugging Face didn’t answer, so Mason doesn’t know of newer ones. Try again later."
    }

    private func known(_ repository: String) -> [HubBuild] {
        lock.withLock {
            let key = repository.lowercased()
            if let made = builds[key] { return made }
            let made = Hub.builds(siblings: (read[key]?.last.files ?? []).map { ["rfilename": $0.path, "lfs": ["sha256": $0.hash, "size": NSNumber(value: $0.size)] as [String: Any]] })
            builds[key] = made
            return made
        }
    }

    /// The models that have a newer version, by their path. Only what a model's own repository has now of the very build it is
    /// counts, and only while it isn't here yet.
    public func all(_ models: [LocalModel]) -> [String: ModelUpdate] {
        guard allowed else { return [:] }
        lock.withLock { refresh() }
        let records = DownloadRecords.load(home: home)
        var found: [String: ModelUpdate] = [:]
        for model in models where !model.transformers {
            guard let repository = ModelUpdates.repository(of: model, records) else { continue }
            let builds = known(repository)
            guard !builds.isEmpty, model.startable else { continue }
            found[model.path] = ModelUpdates.newer(model, repository: repository, builds: builds, records: records, models: models)
        }
        return found
    }

    /// The same for one model against a repository that was just read.
    public static func newer(_ model: LocalModel, repository: String, builds: [HubBuild], records: [DownloadRecord], models: [LocalModel]) -> ModelUpdate? {
        let own = record(of: model.path, in: records)
        guard let inside = own?.file ?? snapshot(model.path) else { return nil }
        let weights = builds.filter { !$0.isProjector }
        guard let build = weights.first(where: { $0.file == inside }) ?? weights.first(where: { whole($0.file) == whole(inside) }) else { return nil }
        // The build as it is now may be here already, as another file.
        let name = (build.file as NSString).lastPathComponent.lowercased()
        if models.contains(where: { $0.path != model.path && !$0.transformers && $0.bytes == build.bytes && ($0.path as NSString).lastPathComponent.lowercased() == name
            && ModelUpdates.repository(of: $0, records)?.lowercased() == repository.lowercased() }) { return nil }
        guard let own else {
            let parts = ModelMemory.parts(of: URL(fileURLWithPath: model.path))
            let same = model.bytes == build.bytes && parts.count == build.files.count
                && zip(parts, build.files).allSatisfy { part, file in stored(part).map { $0 == file.sha256.lowercased() } ?? true }
            if same { return nil }
            // A model that reads images here does so afterwards too.
            let files = (model.reader == nil ? [] : [ModelPicks.projector(builds)].compactMap { $0 }) + [build]
            return ModelUpdate(repository: repository, build: build, files: files, place: nil, whole: files.reduce(0) { $0 + $1.bytes })
        }
        return ModelSwap.update(own, to: build, readers: builds.filter(\.isProjector), records: records)
    }

    /// A build's name without its parts: it is the same build when it is split another way.
    static func whole(_ file: String) -> String {
        file.lowercased().replacingOccurrences(of: #"-\d{5}-of-\d{5}\.gguf$"#, with: ".gguf", options: .regularExpression)
    }

    /// A file's path in its repository, by its place in the Hugging Face cache: …/snapshots/COMMIT/UD-IQ1_S/NAME.gguf.
    private static func snapshot(_ path: String) -> String? {
        let parts = path.split(separator: "/")
        guard let at = parts.lastIndex(of: "snapshots"), at + 2 < parts.count else { return nil }
        return parts[(at + 2)...].joined(separator: "/")
    }

    /// The hash the Hugging Face cache names a file's contents by; nil where it keeps no such names.
    private static func stored(_ file: URL) -> String? {
        guard let target = try? FileManager.default.destinationOfSymbolicLink(atPath: file.path) else { return nil }
        let name = (target as NSString).lastPathComponent.lowercased()
        return name.range(of: "^[a-f0-9]{64}$", options: .regularExpression) != nil ? name : nil
    }
}
