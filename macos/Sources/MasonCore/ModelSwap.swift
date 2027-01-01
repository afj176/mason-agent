import Foundation

// How a newer version takes the place of the model that is here (docs/design/model-pages.md §7). Only the files that changed are
// downloaded, into a folder beside the models:
//
//   Models/.newer/<build>/<owner--name>/<file>        as any download, with its .partial while it comes
//   Models/.newer/<build>/<owner--name>/update.json   what the update is, so it can go on after a break
//
// The model stays whole until all of them are here and the parts that stay have been checked. Then update.json says that the
// files are changing places, and each takes its place at once. Closed in between, the next look at the folder finishes it, so a
// model never has parts of both versions.

/// An update on its way.
public struct ComingUpdate: Codable, Equatable {
    public var repository: String
    public var revision: String
    public var task: String
    public var tags: [String]
    /// The build as it will be, in order.
    public var build: [PartialDownload.Part]
    /// What is downloaded for it.
    public var files: [PartialDownload.Part]
    /// The model it takes the place of.
    public var model: String
    /// The old version's files that the new one doesn't have.
    public var replaced: [String]
    /// The files are changing places: what is left of that is done before anything else.
    public var switching = false
    /// Files of the user's own that have the name of a new one.
    public var aside: [String] = []
    public var updated = Date()

    public var total: Int64 { files.reduce(0) { $0 + $1.bytes } }
    public var received: Int64 { files.reduce(0) { $0 + PartialDownloads.received(made($1), repository: repository, folder: staging) } }
    public var bytes: Int64 { build.reduce(0) { $0 + $1.bytes } }
    /// The build as a download knows it.
    public var hubBuild: HubBuild {
        build.count == 1 ? made(build[0]) : HubBuild(file: build[0].file, bytes: bytes, sha256: build[0].sha256, parts: build.map(made))
    }
    public var hubRepository: HubRepository { HubRepository(id: repository, revision: revision, license: "", gated: false, builds: [hubBuild], task: task, tags: tags) }
    /// As the lists of paused downloads have it.
    public var download: PartialDownload {
        var download = PartialDownload(repository: repository, revision: revision, file: build[0].file, bytes: build[0].bytes, sha256: build[0].sha256, task: task, tags: tags, updated: updated)
        if build.count > 1 { download.parts = build }
        return download
    }
    /// "Qwen3-Coder-30B Q4_K_M".
    public var name: String { download.name }
    /// As it is written down now: it may have more to fetch than when it began. Nil when it is over.
    public var now: ComingUpdate? { ModelSwap.read(note) }
    /// "Paused · 3.2 of 10.4 GB".
    public var pausedLine: String { PartialDownloads.pausedLine(received: received, total: total) }

    private func made(_ part: PartialDownload.Part) -> HubBuild { HubBuild(file: part.file, bytes: part.bytes, sha256: part.sha256) }
    /// The folder the model is in, and the one its files wait in.
    private var home: URL { URL(fileURLWithPath: model).deletingLastPathComponent() }
    var staging: URL {
        let build = (ModelUpdates.whole(self.build[0].file) as NSString).lastPathComponent
        return home.deletingLastPathComponent().appendingPathComponent(ModelSwap.folder).appendingPathComponent(build)
    }
    /// Where it is written down.
    public var note: URL { ModelSwap.note(staging, repository) }
    func waiting(_ part: PartialDownload.Part) -> URL { PartialDownloads.target(part.file, repository: repository, folder: staging) }
    func place(_ part: PartialDownload.Part) -> URL { home.appendingPathComponent((part.file as NSString).lastPathComponent) }
    /// The model's file when the update is done.
    public var result: URL { place(build[0]) }
}

public enum ModelSwap {
    static let folder = ".newer"
    static let checking = "Checking the files that stay…"
    static func note(_ staging: URL, _ repository: String) -> URL {
        PartialDownloads.target("update.json", repository: repository, folder: staging)
    }

    // MARK: what changes

    /// What has to be downloaded so that the files of `own` become `build`; nil when nothing changed. A picture reader that came
    /// with it counts when the repository has another one under the same name. `readers` are the repository's.
    static func update(_ own: DownloadRecord, to build: HubBuild, readers: [HubBuild], records: [DownloadRecord]) -> ModelUpdate? {
        let here = records.filter { $0.repository.lowercased() == own.repository.lowercased() && folder(of: $0.path) == folder(of: own.path) }
        func had(_ file: HubBuild) -> Bool {
            guard let record = here.last(where: { $0.file == file.file }) else { return false }
            if let hash = record.sha256 { return hash.lowercased() == file.sha256.lowercased() }
            // Mason kept no hash at the time. A file of the same size is taken for the same.
            return ModelMemory.size(URL(fileURLWithPath: record.path)) == file.bytes
        }
        let mine = readers.filter { reader in here.contains { $0.file == reader.file && FileManager.default.fileExists(atPath: $0.path) } }
        let files = mine.filter { !had($0) } + build.files.filter { !had($0) }
        guard !files.isEmpty else { return nil }
        return ModelUpdate(repository: own.repository, build: build, files: files, place: own.path, whole: (mine + [build]).reduce(0) { $0 + $1.bytes })
    }
    private static func folder(of path: String) -> String { (path as NSString).deletingLastPathComponent }

    /// Getting a build whose earlier version Mason downloaded is an update of that one: otherwise its parts would be replaced
    /// one by one, and a download stopped halfway would leave some of each. `reader` comes along when it isn't here.
    public static func replacing(_ build: HubBuild, reader: HubBuild?, of repository: HubRepository, folder: URL = ModelLibrary.downloadFolder, home: URL = DataHome.url) -> ModelUpdate? {
        let place = PartialDownloads.target(build.file, repository: repository.id, folder: folder).deletingLastPathComponent().path
        let records = DownloadRecords.load(home: home), name = ModelUpdates.whole(build.file)
        let old = records.filter { $0.repository.lowercased() == repository.id.lowercased() && self.folder(of: $0.path) == place && ModelUpdates.whole($0.file) == name }
            .min { $0.file < $1.file }
        guard let old, GgufFile.incomplete(old.path) == nil, FileManager.default.fileExists(atPath: old.path), let found = update(old, to: build, readers: repository.builds.filter(\.isProjector), records: records),
              found.files.contains(where: { !$0.isProjector }) else { return nil }
        guard let reader, !found.files.contains(reader), !FileManager.default.fileExists(atPath: place + "/" + (reader.file as NSString).lastPathComponent) else { return found }
        return ModelUpdate(repository: found.repository, build: build, files: [reader] + found.files, place: found.place, whole: found.whole + reader.bytes)
    }

    // MARK: the files

    /// The update as it is written down before its first byte. One that was stopped goes on when it is for the same files;
    /// otherwise what it had is of no use any more.
    public static func begin(_ update: ModelUpdate, of repository: HubRepository, home: URL = DataHome.url) throws -> ComingUpdate {
        guard let model = update.place else { throw MasonError("This file belongs to another program, so Mason leaves it as it is.") }
        func part(_ file: HubBuild) -> PartialDownload.Part { PartialDownload.Part(file: file.file, bytes: file.bytes, sha256: file.sha256.lowercased()) }
        let build = update.build.files.map(part), own = URL(fileURLWithPath: model).deletingLastPathComponent(), name = ModelUpdates.whole(update.build.file)
        let stays = Set(build.map { own.appendingPathComponent(($0.file as NSString).lastPathComponent).path })
        let old = DownloadRecords.load(home: home).filter {
            $0.repository.lowercased() == repository.id.lowercased() && folder(of: $0.path) == own.path && ModelUpdates.whole($0.file) == name && !stays.contains($0.path)
        }
        let coming = ComingUpdate(repository: repository.id, revision: repository.revision, task: repository.task, tags: repository.tags, build: build, files: update.files.map(part),
                                  model: model, replaced: old.map(\.path))
        if let before = read(coming.note) {
            if before.switching || (before.build == build && coming.files.allSatisfy(before.files.contains)) { return before }
            discard(before)
        }
        try write(coming)
        // What an ordinary download of one of them had already goes on here.
        for part in coming.files where PartialDownloads.read(coming.place(part)) != nil {
            let here = coming.place(part), waiting = coming.waiting(part)
            for (from, to) in [(PartialDownloads.partial(here), PartialDownloads.partial(waiting)), (PartialDownloads.state(here), PartialDownloads.state(waiting))] {
                try? FileManager.default.moveItem(at: from, to: to)
            }
        }
        return coming
    }

    static func read(_ note: URL) -> ComingUpdate? {
        let decoder = JSONDecoder(); decoder.dateDecodingStrategy = .iso8601
        guard let data = try? Data(contentsOf: note), let coming = try? decoder.decode(ComingUpdate.self, from: data), !coming.build.isEmpty else { return nil }
        return coming
    }

    private static func write(_ coming: ComingUpdate) throws {
        var copy = coming; copy.updated = Date()
        let encoder = JSONEncoder(); encoder.dateEncodingStrategy = .iso8601; encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try DownloadRetry.onDisk {
            try FileManager.default.createDirectory(at: coming.note.deletingLastPathComponent(), withIntermediateDirectories: true)
            try encoder.encode(copy).write(to: coming.note, options: .atomic)
        }
    }

    /// Downloads what changed, checks what stays, and lets the newer version take the old one's place. Stopped early, all of it
    /// is kept for later and the model is as it was. `progress` counts only what is downloaded; its total grows when a file that
    /// was to stay turns out to be damaged. Returns the model's file.
    public static func run(_ coming: ComingUpdate, home: URL = DataHome.url, note: @escaping (String?) -> Void = { _ in }, progress: @escaping (Int64, Int64) -> Void) async throws -> URL {
        try await run(coming, site: Hub.site, allowLoopbackHTTP: false, home: home, note: note, progress: progress)
    }

    /// `site`, `allowLoopbackHTTP` and `sleep` are for tests, as in Hub.download.
    static func run(_ start: ComingUpdate, site: URL, allowLoopbackHTTP: Bool, home: URL = DataHome.url,
                    sleep: @escaping (UInt64) async throws -> Void = { try await Task.sleep(nanoseconds: $0) }, note: @escaping (String?) -> Void = { _ in },
                    progress: @escaping (Int64, Int64) -> Void) async throws -> URL {
        var coming = start, here = 0, before: Int64 = 0
        while !coming.switching {
            while here < coming.files.count {
                let file = coming.files[here], offset = before, total = coming.total
                _ = try await Hub.downloadFile(HubBuild(file: file.file, bytes: file.bytes, sha256: file.sha256), of: nil, from: coming.hubRepository, site: site, allowLoopbackHTTP: allowLoopbackHTTP,
                                               folder: coming.staging, recorded: false, sleep: sleep, note: note) { done, _ in progress(offset + done, total) }
                here += 1; before += file.bytes
            }
            // The old version's files are trusted only after a look: one that is damaged comes again too.
            let kept = coming.build.filter { !coming.files.contains($0) }
            if !kept.isEmpty { note(checking) }
            let damaged = try kept.filter { try !isWhole($0, at: coming.place($0)) }
            if !kept.isEmpty { note(nil) }
            if damaged.isEmpty { break }
            coming.files += damaged
            try write(coming)
        }
        try Task.checkCancellation()
        guard coming.switching || FileManager.default.fileExists(atPath: coming.model) else {
            // The model was deleted meanwhile, so it doesn't come back.
            discard(coming)
            throw CancellationError()
        }
        return try change(coming, home: home)
    }

    private static func isWhole(_ part: PartialDownload.Part, at file: URL) throws -> Bool {
        guard ModelMemory.size(file) == part.bytes, let handle = try? FileHandle(forReadingFrom: file) else { return false }
        defer { try? handle.close() }
        var digest = Sha256(), more = true
        while more {
            try Task.checkCancellation()
            more = piecewise {
                guard let piece = try? handle.read(upToCount: 4 << 20), !piece.isEmpty else { return false }
                digest.update(piece)
                return true
            }
        }
        return digest.hex() == part.sha256.lowercased()
    }

    /// A model's parts are many gigabytes: each piece is given back before the next is read.
    private static func piecewise(_ work: () -> Bool) -> Bool {
        #if canImport(ObjectiveC)
        return autoreleasepool(invoking: work)
        #else
        return work()
        #endif
    }

    /// The files change places. Everything here can be done twice, so a start after a crash goes through it again.
    private static func change(_ start: ComingUpdate, home: URL) throws -> URL {
        let files = FileManager.default
        var coming = start
        if !coming.switching {
            let known = DownloadRecords.load(home: home)
            coming.aside = try coming.files.filter { part in
                let place = coming.place(part)
                guard files.fileExists(atPath: place.path), ModelUpdates.record(of: place.path, in: known) == nil else { return false }
                return try !isWhole(part, at: place)
            }.map { coming.place($0).path }
            coming.switching = true
            try write(coming)
        }
        try DownloadRetry.onDisk {
            for part in coming.files {
                let staged = coming.waiting(part), place = coming.place(part)
                guard files.fileExists(atPath: staged.path) else { continue }
                if coming.aside.contains(place.path), files.fileExists(atPath: place.path) { try files.moveItem(at: place, to: beside(place)) }
                // One step, whatever is there: a model that is loaded goes on with the file it has open.
                if rename(staged.path, place.path) != 0, errno != ENOENT { throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno)) }
            }
        }
        for old in coming.replaced { try? files.removeItem(atPath: old) }
        // A download of one of these files that was stopped before has nothing left to bring.
        for part in coming.build { PartialDownloads.discard(coming.place(part)) }
        let now = coming.build + coming.files.filter { !coming.build.contains($0) }
        DownloadRecords.change(adding: now.map { DownloadRecord(repository: coming.repository, file: $0.file, path: coming.place($0).path, task: coming.task, tags: coming.tags, sha256: $0.sha256) },
                               removing: coming.replaced, home: home)
        clear(coming)
        return coming.result
    }

    /// "mmproj-F16.gguf.before-update": a file of the user's own stays beside the new one.
    private static func beside(_ file: URL) -> URL {
        var place = file.appendingPathExtension("before-update"), number = 2
        while FileManager.default.fileExists(atPath: place.path) { place = file.appendingPathExtension("before-update-\(number)"); number += 1 }
        return place
    }

    private static func clear(_ coming: ComingUpdate) {
        try? FileManager.default.removeItem(at: coming.note.deletingLastPathComponent())
        // What is above goes with the last update in it.
        for folder in [coming.staging, coming.staging.deletingLastPathComponent()] where (try? FileManager.default.contentsOfDirectory(atPath: folder.path))?.isEmpty == true {
            try? FileManager.default.removeItem(at: folder)
        }
    }

    // MARK: what is there

    /// Cancel: what came goes, and the model stays as it was. Files that are changing places do so to the end.
    public static func discard(_ coming: ComingUpdate) {
        guard let now = read(coming.note), !now.switching else { return }
        clear(coming)
    }

    private static func notes(_ root: URL) -> [ComingUpdate] {
        let files = FileManager.default, all = root.appendingPathComponent(folder)
        guard files.fileExists(atPath: all.path) else { return [] }
        func inside(_ url: URL) -> [URL] { (try? files.contentsOfDirectory(at: url, includingPropertiesForKeys: nil)) ?? [] }
        return inside(all).flatMap(inside).compactMap { read($0.appendingPathComponent("update.json")) }
    }

    /// Finishes what was changing places when Mason was closed.
    public static func finish(in root: URL, home: URL = DataHome.url) {
        for coming in notes(root) where coming.switching { _ = try? change(coming, home: home) }
    }

    /// The updates that wait to go on, newest first. One whose model is gone goes with it.
    public static func list(_ folders: [URL] = roots) -> [ComingUpdate] {
        folders.flatMap(notes).filter { coming in
            if coming.switching { return false }
            if FileManager.default.fileExists(atPath: coming.model) { return true }
            discard(coming)
            return false
        }.sorted { $0.updated > $1.updated }
    }

    /// Deleting a model ends its update. Before the model goes, so that nothing takes its place again.
    public static func forget(_ model: LocalModel, _ folders: [URL] = roots) {
        if let coming = coming(model, in: list(folders)) { discard(coming) }
    }

    /// The update of a model that waits to go on.
    public static func coming(_ model: LocalModel, in list: [ComingUpdate]) -> ComingUpdate? { list.first { ModelUpdates.same($0.model, model.path) } }

    /// Where Mason's own downloads are, and were before the folder was changed.
    public static var roots: [URL] {
        let places = LibraryPlaces.load()
        return [places.downloadFolder] + places.previousDownloads.map { URL(fileURLWithPath: $0) }
    }
}
