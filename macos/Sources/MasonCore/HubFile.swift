import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// A model that isn't downloaded, on the same card as one that is (docs/design/model-fit.md, section 9). Mason reads the
// header of its file on Hugging Face and nothing more; the same reader and the same estimate do the rest.

/// The start of a file on Hugging Face, handed to the reader as it arrives. One ranged request, which stops when the
/// reader has what it needs. The hosts, the redirects and the token follow the downloads' rules (Downloader).
final class HubBytes: NSObject, HeaderBytes, URLSessionDataDelegate, @unchecked Sendable {
    /// How long reading a model's headers may take in all.
    static let patience: TimeInterval = 90
    /// The most that is read of one file.
    static let limit: Int64 = 64 * 1024 * 1024

    private let rules: Downloader
    private let request: URLRequest
    private let cap: Int64
    private let state = NSCondition()
    private var data = Data()
    private var total: Int64 = 0
    private var ended = false
    private var problem: Error?
    private var task: URLSessionDataTask?

    init(_ url: URL, token: String = "", allowLoopbackHTTP: Bool = false, cap: Int64 = HubBytes.limit) throws {
        rules = Downloader(allowedHosts: Hub.hosts, allowLoopbackHTTP: allowLoopbackHTTP)
        guard rules.allowed(url) else { throw MasonError("Refusing to read from \(url.host ?? "an unknown host").") }
        self.cap = cap
        request = HubBytes.request(url, token: token, cap: cap)
    }

    /// A token goes to huggingface.co only.
    static func request(_ url: URL, token: String, cap: Int64) -> URLRequest {
        var request = URLRequest(url: url)
        request.timeoutInterval = 45
        request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
        request.setValue("bytes=0-\(cap - 1)", forHTTPHeaderField: "Range")
        if !token.isEmpty, url.scheme == "https", url.host?.lowercased() == "huggingface.co" { request.setValue("Bearer " + token, forHTTPHeaderField: "Authorization") }
        return request
    }

    /// Asks for the file and waits until the server has said how large it is. Blocks, as `bytes` does, so it is called
    /// on a thread of its own.
    func open() throws {
        let session = URLSession(configuration: .ephemeral, delegate: self, delegateQueue: nil)
        let task = session.dataTask(with: request)
        state.lock()
        if problem == nil { self.task = task; task.resume() }
        while total == 0, problem == nil, !ended { state.wait() }
        let problem = self.problem, total = self.total
        state.unlock()
        session.finishTasksAndInvalidate()
        if let problem { throw problem }
        guard total > 0 else { throw MasonError("Hugging Face didn't say how large the file is.") }
    }

    /// Stops the request. What the reader still waits for doesn't come.
    func stop(_ why: Error = CancellationError()) {
        state.lock()
        if !ended, problem == nil { problem = why }
        let task = self.task
        state.broadcast(); state.unlock()
        task?.cancel()
    }

    /// The first `end` bytes, once they are here: a header, for the engine's own tool (FitCheck).
    func copy(upTo end: Int64) -> Data? {
        state.lock(); defer { state.unlock() }
        return end > 0 && Int64(data.count) >= end ? Data(data.prefix(Int(end))) : nil
    }

    /// How much has arrived, for tests.
    var received: Int { state.lock(); defer { state.unlock() }; return data.count }
    /// Why the file stopped arriving; nil when nothing went wrong.
    var failure: Error? { state.lock(); defer { state.unlock() }; return problem }

    var length: Int64 { state.lock(); defer { state.unlock() }; return total }

    func bytes(at offset: Int64, count: Int) throws -> [UInt8] {
        let end = offset + Int64(count)
        guard end <= cap else { throw ModelMemory.Invalid() }
        state.lock(); defer { state.unlock() }
        while Int64(data.count) < end, problem == nil, !ended { state.wait() }
        guard Int64(data.count) >= end else {
            let why = problem ?? MasonError("Hugging Face stopped sending the file.")
            problem = why
            throw why
        }
        // A server may send more than it was asked for: nothing past the limit is handed on.
        return [UInt8](data[Int(offset)..<min(data.count, Int(cap), Int(offset) + max(count, 1 << 20))])
    }

    // MARK: the request

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        rules.urlSession(session, task: task, willPerformHTTPRedirection: response, newRequest: request, completionHandler: completionHandler)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse, completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        let http = response as? HTTPURLResponse
        var size: Int64 = 0
        if http?.statusCode == 206, let range = Downloader.contentRange(http?.value(forHTTPHeaderField: "Content-Range")), range.start == 0 { size = range.total }
        // A server that ignores the range sends the whole file, which is stopped all the same.
        if http?.statusCode == 200 { size = response.expectedContentLength }
        state.lock()
        if size > 0 { total = size } else if problem == nil { problem = rules.failure ?? MasonError("Hugging Face answered HTTP \(http?.statusCode ?? 0).") }
        let accepted = problem == nil
        state.broadcast(); state.unlock()
        completionHandler(accepted ? .allow : .cancel)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        state.lock()
        self.data.append(data)
        let full = Int64(self.data.count) >= cap
        if full { ended = true }
        state.broadcast(); state.unlock()
        if full { dataTask.cancel() }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        state.lock()
        if let error, !ended, problem == nil { problem = error }
        ended = true
        state.broadcast(); state.unlock()
    }
}

/// The start of a file that is longer.
final class PartBytes: HeaderBytes {
    private let part: [UInt8]
    let length: Int64
    init(_ part: [UInt8], length: Int64) { self.part = part; self.length = length }
    func bytes(at offset: Int64, count: Int) throws -> [UInt8] {
        guard offset >= 0, offset + Int64(count) <= Int64(part.count) else { throw ModelMemory.Invalid() }
        return Array(part[Int(offset)...])
    }
}

/// What the header of a build on Hugging Face says, for the card and the command line.
public struct HubFile: Equatable {
    /// Its estimate, the file that reads images for it included.
    public var profile: ModelMemoryProfile
    /// What it can do.
    public var declared: DeclaredAbilities
    /// The size of the build that was read, without the file that reads images.
    public var bytes: Int64

    init(profile: ModelMemoryProfile, declared: DeclaredAbilities, bytes: Int64) { self.profile = profile; self.declared = declared; self.bytes = bytes }
    init(header: GgufFile, tensors: GgufTensors?, build: HubBuild, projector: HubBuild?) {
        var profile = ModelMemory.profile(header, tensors: tensors, bytes: Double(build.bytes))
        if MacMemory.read().processor { profile = profile.withoutCopy }
        var declared = ModelAbilities.declared(profile)
        if let projector {
            profile.add(projector: Double(projector.bytes))
            declared.vision = true; declared.companion = true
        }
        self.profile = profile; self.declared = declared; bytes = build.bytes
    }

    /// Another build of the same repository: the context costs the same, and the weights follow the build's size. The
    /// tables that stay on the processor can be the same in every build, so they never grow with it and the rest makes
    /// up the difference.
    public func profile(for build: HubBuild) -> ModelMemoryProfile { HubFile.scale(profile, bytes: bytes, to: build) }
    static func scale(_ profile: ModelMemoryProfile, bytes: Int64, to build: HubBuild) -> ModelMemoryProfile {
        guard build.bytes != bytes, bytes > 0 else { return profile }
        let size = Double(build.bytes), sample = Double(bytes), scale: Double = size / sample
        let host: Double = profile.hostBytes * min(1, scale)
        let share: Double = sample > profile.hostBytes ? (size - host) / (sample - profile.hostBytes) : scale
        var other = profile
        other.weightBytes = host + (profile.weightBytes - profile.hostBytes) * share
        other.hostBytes = host
        other.tiedBytes = profile.tiedBytes * share
        other.layerBytes = profile.layerBytes.map { $0 * share }
        other.prediction?.weightBytes *= share
        // The same numbers in fewer or more bits.
        other.layerBits = profile.layerBits * share
        return other
    }

    // MARK: reading, once while Mason is open

    private static let lock = NSLock()
    private static var known: [String: HubFile] = [:]
    public static func key(_ build: HubBuild, in repository: HubRepository) -> String { "\(repository.id)@\(repository.revision)/\(build.file)" }

    /// What was read before; nil when it wasn't.
    public static func kept(_ build: HubBuild, in repository: HubRepository) -> HubFile? {
        lock.lock(); defer { lock.unlock() }
        return known[key(build, in: repository)]
    }

    /// Reads the header of a build, and the lists of its other parts. Nothing is written to the disk.
    public static func read(_ build: HubBuild, in repository: HubRepository) async throws -> HubFile {
        try await read(build, in: repository, site: Hub.site, allowLoopbackHTTP: false)
    }

    /// `site` and `allowLoopbackHTTP` are for tests, which serve the file from 127.0.0.1.
    static func read(_ build: HubBuild, in repository: HubRepository, site: URL, allowLoopbackHTTP: Bool) async throws -> HubFile {
        if let known = kept(build, in: repository) { return known }
        return try await reading(build, in: repository, copies: nil, site: site, allowLoopbackHTTP: allowLoopbackHTTP).file
    }

    /// Everything one reading gives: the file as the card shows it, and for the other builds of the model where the list of
    /// tensors is and what this one weighs (docs/design/model-pages.md, section 4).
    struct Reading {
        var file: HubFile
        var place: GgufPlace?
        var own: BuildWeights?
        /// Every part has its stand-in, so the engine can be asked.
        var copied = false
    }
    /// Always asks Hugging Face. `copies` keeps the headers as stand-ins for the files.
    static func reading(_ build: HubBuild, in repository: HubRepository, copies: FitCheck?, site: URL = Hub.site, allowLoopbackHTTP: Bool = false) async throws -> Reading {
        var files: [GgufFile] = [], copied = 0
        let until = Date().addingTimeInterval(HubBytes.patience)
        for part in build.files {
            try Task.checkCancellation()
            let source = try HubBytes(try Hub.address(part.file, in: repository, site: site), allowLoopbackHTTP: allowLoopbackHTTP)
            let file = try await header(source, within: until.timeIntervalSinceNow)
            files.append(file)
            if let copies, let end = file.place?.end, let start = source.copy(upTo: end), copies.add(part.file, header: start, length: source.length) { copied += 1 }
        }
        guard let first = files.first, !first.architecture.isEmpty else { throw MasonError(HubCardWords.failed) }
        let tensors = GgufTensors.sum(files.map(\.tensors))
        let file = HubFile(header: first, tensors: tensors, build: build, projector: repository.projectorForDownload)
        keep(file, key(build, in: repository))
        return Reading(file: file, place: first.place, own: BuildWeights(tensors, of: file.profile), copied: copied == build.files.count)
    }

    /// How much is read around the place where another build has its list: their metadata differ by a few words.
    static let listBefore: Int64 = 8192, listAfter: Int64 = 16384, partHeader: Int64 = 1 << 20, mostParts = 12
    /// A part of a file on Hugging Face, from one byte up to another.
    typealias Part = (URL, Range<Int64>) async throws -> HubAnswer

    /// The tensors of another build of a model whose header is known: about 80 KB instead of a header of 11 MB. nil when they
    /// aren't where that one has them.
    static func tensors(_ build: HubBuild, in repository: HubRepository, like place: GgufPlace, site: URL = Hub.site, part read: Part) async throws -> GgufTensors? {
        let files = build.files
        guard files.count <= mostParts, files.allSatisfy({ $0.bytes > 0 }), place.end - place.start <= HubBytes.limit else { return nil }
        var parts: [GgufTensors?] = []
        for (index, file) in files.enumerated() {
            // Only the first part has the model's metadata, and in some split builds it has nothing else.
            if index == 0, files.count > 1, file.bytes <= place.start + listAfter {
                var empty = GgufTensors()
                empty.length = file.bytes
                parts.append(empty)
                continue
            }
            let from = index == 0 ? max(0, place.start - listBefore) : 0
            let to = min(file.bytes, index == 0 ? place.end + listAfter : partHeader)
            guard from < to else { return nil }
            let answer = try await read(try Hub.address(file.file, in: repository, site: site), from..<to)
            guard answer.status == 206 || answer.status == 200 && from == 0 else {
                // That it isn't there is an answer; anything else is none.
                if [200, 401, 403, 404, 416].contains(answer.status) { return nil }
                throw answer.status == 429 ? HubBusy() as Error : MasonError(DiscoverWords.silent)
            }
            let bytes = [UInt8](answer.data.prefix(Int(to - from)))
            let found = index == 0 ? GgufFile.tensors(in: bytes, at: from, like: place, length: file.bytes)
                : (try? GgufFile.read(HeaderReader(PartBytes(bytes, length: file.bytes))))?.tensors
            guard let found else { return nil }
            parts.append(found)
        }
        return GgufTensors.sum(parts)
    }
    private static func keep(_ file: HubFile, _ key: String) { lock.lock(); known[key] = file; lock.unlock() }

    /// Reads one header as it arrives, on a thread that may wait for it, and stops the request when the list ends.
    static func header(_ source: HubBytes, within seconds: TimeInterval = HubBytes.patience) async throws -> GgufFile {
        // A server that sends a little now and then would keep it waiting for ever.
        let limit = DispatchWorkItem { source.stop(MasonError("Hugging Face took too long to send the file's header.")) }
        DispatchQueue.global().asyncAfter(deadline: .now() + max(0, seconds), execute: limit)
        defer { limit.cancel() }
        return try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<GgufFile, Error>) in
                Thread.detachNewThread {
                    let read = Result { () throws -> GgufFile in
                        try source.open()
                        let file = try GgufFile.read(HeaderReader(source))
                        // The connection broke, which says nothing about the file.
                        if let failure = source.failure { throw failure }
                        return file
                    }
                    source.stop()
                    continuation.resume(with: read)
                }
            }
        } onCancel: { source.stop() }
    }
}

/// The words of the card of a model that isn't downloaded.
public enum HubCardWords {
    public static func place(_ repository: String) -> String { "On Hugging Face · " + String(repository.split(separator: "/").first ?? "") }
    public static let foot = "Worked out from the file on Hugging Face."
    public static let reading = "Reading the file on Hugging Face…"
    public static let failed = "Mason couldn't read the file on Hugging Face. It checks the model after the download."
}
