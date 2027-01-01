import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
#if canImport(CryptoKit)
import CryptoKit
#endif

// Network pieces: small requests, verified downloads and the Hugging Face model hub.
// Mason reaches the internet only for these, and only when the user asks.

enum Net {
    static func data(_ request: URLRequest) async throws -> Data {
        try await withCheckedThrowingContinuation { continuation in
            URLSession.shared.dataTask(with: request) { data, response, error in
                if let error { continuation.resume(throwing: MasonError("No answer from \(request.url?.host ?? "the server"): \(error.localizedDescription)")); return }
                let status = (response as? HTTPURLResponse)?.statusCode ?? 0
                guard status == 200, let data else {
                    continuation.resume(throwing: MasonError(status == 401 || status == 403 ? "\(request.url?.host ?? "The server") refused access (HTTP \(status))." : "\(request.url?.host ?? "The server") returned HTTP \(status)."))
                    return
                }
                continuation.resume(returning: data)
            }.resume()
        }
    }
}

/// Incremental SHA-256. CryptoKit does the work on macOS; the portable implementation keeps Linux builds and tests working.
public struct Sha256 {
    #if canImport(CryptoKit)
    var hasher = SHA256()
    public init() {}
    public mutating func update(_ data: Data) { hasher.update(data: data) }
    public func hex() -> String { hasher.finalize().map { String(format: "%02x", $0) }.joined() }
    #else
    var state: [UInt32] = [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19]
    var pending = [UInt8]()
    var length: UInt64 = 0
    static let k: [UInt32] = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5, 0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ]
    public init() {}
    public mutating func update(_ data: Data) {
        length &+= UInt64(data.count)
        pending.append(contentsOf: data)
        var offset = 0
        while pending.count - offset >= 64 { compress(pending, offset); offset += 64 }
        pending.removeFirst(offset)
    }
    mutating func compress(_ block: [UInt8], _ at: Int) {
        var w = [UInt32](repeating: 0, count: 64)
        for i in 0..<16 { w[i] = UInt32(block[at + i * 4]) << 24 | UInt32(block[at + i * 4 + 1]) << 16 | UInt32(block[at + i * 4 + 2]) << 8 | UInt32(block[at + i * 4 + 3]) }
        func rotr(_ x: UInt32, _ n: UInt32) -> UInt32 { x >> n | x << (32 - n) }
        for i in 16..<64 {
            let s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3), s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10)
            w[i] = w[i - 16] &+ s0 &+ w[i - 7] &+ s1
        }
        var a = state[0], b = state[1], c = state[2], d = state[3], e = state[4], f = state[5], g = state[6], h = state[7]
        for i in 0..<64 {
            let s1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25), ch = (e & f) ^ (~e & g)
            let t1 = h &+ s1 &+ ch &+ Sha256.k[i] &+ w[i]
            let s0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22), maj = (a & b) ^ (a & c) ^ (b & c)
            let t2 = s0 &+ maj
            h = g; g = f; f = e; e = d &+ t1; d = c; c = b; b = a; a = t1 &+ t2
        }
        state[0] &+= a; state[1] &+= b; state[2] &+= c; state[3] &+= d; state[4] &+= e; state[5] &+= f; state[6] &+= g; state[7] &+= h
    }
    public func hex() -> String {
        var copy = self
        var tail = copy.pending + [0x80]
        while tail.count % 64 != 56 { tail.append(0) }
        let bits = length &* 8
        for shift in stride(from: 56, through: 0, by: -8) { tail.append(UInt8(truncatingIfNeeded: bits >> UInt64(shift))) }
        var offset = 0
        while offset < tail.count { copy.compress(tail, offset); offset += 64 }
        return copy.state.map { String(format: "%08x", $0) }.joined()
    }
    #endif
}

/// A resumed download the server could not continue (a range that does not line up, or no bytes where the ones here end):
/// the bytes on disk are dropped and the file is fetched again from the start.
struct DownloadRestart: Error {
    /// The file isn't the one those bytes came from any more.
    let changed: Bool
}

/// Streams a file to disk and returns its SHA-256. Redirects are followed only to the hosts given.
/// With `resumeFrom` above zero the file already holds that many bytes and `digest` has hashed them: the rest is asked
/// for with a Range header (and If-Range with the ETag of the first answer). A 206 that starts where the file ends and
/// has the declared total continues it; a 200 means the range was ignored or the file changed, so the file is
/// emptied and written from the start; a range that doesn't fit throws DownloadRestart. An answer that isn't about the
/// file, or a connection that breaks, leaves the bytes as they are and says in `broke` what happened (DownloadRetry).
final class Downloader: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    let allowedHosts: [String]
    /// Tests only: plain http to 127.0.0.1.
    let allowLoopbackHTTP: Bool
    var handle: FileHandle?
    var digest = Sha256()
    var received: Int64 = 0
    var expected: Int64 = 0
    var resumeFrom: Int64 = 0
    var status = 0
    /// True when a resume had to start again from the first byte; `onRestart` hears it at once, with whether the file changed.
    var restarted = false
    var onRestart: ((Bool) -> Void)?
    /// Why it broke off, when asking again can help.
    var broke: DownloadBreak?
    var etag: String?
    /// The ETag the bytes here came with.
    var asked: String?
    var onResponse: ((String?) -> Void)?
    var lastReport = Date.distantPast
    var report: ((Int64, Int64) -> Void)?
    var continuation: CheckedContinuation<String, Error>?
    var task: URLSessionDataTask?
    var failure: Error?
    let lock = NSLock()

    init(allowedHosts: [String], allowLoopbackHTTP: Bool = false) { self.allowedHosts = allowedHosts; self.allowLoopbackHTTP = allowLoopbackHTTP }

    func allowed(_ url: URL) -> Bool {
        guard let host = url.host?.lowercased() else { return false }
        if allowLoopbackHTTP, url.scheme == "http", host == "127.0.0.1" { return true }
        guard url.scheme == "https" else { return false }
        return allowedHosts.contains { host == $0 || host.hasSuffix("." + $0) }
    }

    /// An ETag that can go in If-Range: a strong one.
    static func strong(_ etag: String?) -> String? {
        guard let etag, !etag.isEmpty, !etag.hasPrefix("W/") else { return nil }
        return etag
    }

    func download(_ url: URL, to file: URL, expectedBytes: Int64, resumeFrom: Int64 = 0, digest seed: Sha256 = Sha256(), ifRange: String? = nil, token: String = "",
                  onResponse: ((String?) -> Void)? = nil, progress: @escaping (Int64, Int64) -> Void) async throws -> String {
        guard allowed(url) else { throw MasonError("Refusing to download from \(url.host ?? "an unknown host").") }
        if resumeFrom == 0 || !FileManager.default.fileExists(atPath: file.path) { _ = FileManager.default.createFile(atPath: file.path, contents: nil) }
        defer { try? handle?.close() }
        try DownloadRetry.onDisk {
            handle = try FileHandle(forWritingTo: file)
            guard resumeFrom > 0 else { return }
            try handle?.truncate(atOffset: UInt64(resumeFrom))
            try handle?.seek(toOffset: UInt64(resumeFrom))
        }
        if resumeFrom > 0 { digest = seed; asked = Downloader.strong(ifRange) }
        self.resumeFrom = resumeFrom; received = resumeFrom
        expected = expectedBytes; report = progress; self.onResponse = onResponse
        progress(received, max(expected, received))
        var request = URLRequest(url: url)
        request.timeoutInterval = 60
        request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
        if !token.isEmpty { request.setValue("Bearer " + token, forHTTPHeaderField: "Authorization") }
        if resumeFrom > 0 {
            request.setValue("bytes=\(resumeFrom)-", forHTTPHeaderField: "Range")
            if let asked { request.setValue(asked, forHTTPHeaderField: "If-Range") }
        }
        let session = URLSession(configuration: .ephemeral, delegate: self, delegateQueue: nil)
        defer { session.finishTasksAndInvalidate() }
        let digest: String = try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { continuation in
                lock.lock(); self.continuation = continuation; let task = session.dataTask(with: request); self.task = task; lock.unlock()
                task.resume()
            }
        } onCancel: { lock.lock(); let running = task; lock.unlock(); running?.cancel() }
        if expectedBytes > 0, received != expectedBytes { broke = .lost; throw MasonError("The download ended early (\(received) of \(expectedBytes) bytes).") }
        return digest
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        guard let url = request.url, allowed(url) else { failure = MasonError("The download was redirected to an unexpected host."); completionHandler(nil); return }
        // A token is for the first host only; it is never forwarded to a storage host. The range goes with the redirect.
        var next = request
        if url.host != task.originalRequest?.url?.host { next.setValue(nil, forHTTPHeaderField: "Authorization") }
        for name in ["Range", "If-Range"] { if let value = task.originalRequest?.value(forHTTPHeaderField: name) { next.setValue(value, forHTTPHeaderField: name) } }
        completionHandler(next)
    }

    /// "bytes 100-299/300" → (100, 300).
    static func contentRange(_ text: String?) -> (start: Int64, total: Int64)? {
        guard let text, text.lowercased().hasPrefix("bytes ") else { return nil }
        let parts = text.dropFirst(6).split(separator: "/")
        guard parts.count == 2, let start = parts[0].split(separator: "-").first.flatMap({ Int64($0) }), let total = Int64(parts[1]) else { return nil }
        return (start, total)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse, completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        let http = response as? HTTPURLResponse
        status = http?.statusCode ?? 0
        etag = http?.value(forHTTPHeaderField: "ETag")
        let changed = asked != nil && Downloader.strong(etag) != nil && etag != asked
        if resumeFrom > 0, status == 206 {
            let range = Downloader.contentRange(http?.value(forHTTPHeaderField: "Content-Range"))
            guard let range, range.start == resumeFrom, expected <= 0 || range.total == expected, !changed else {
                failure = DownloadRestart(changed: changed || (expected > 0 && range?.total != expected)); completionHandler(.cancel); return
            }
            etag = etag ?? asked
        } else if resumeFrom > 0, status == 200 {
            // The range was ignored, or the file behind the ETag changed: the whole file comes again, from byte 0.
            do { try DownloadRetry.onDisk { try handle?.truncate(atOffset: 0); try handle?.seek(toOffset: 0) } } catch { failure = error; completionHandler(.cancel); return }
            digest = Sha256(); received = 0; restarted = true; onRestart?(changed)
        } else if resumeFrom > 0, status == 416 {
            // The server has no bytes where the ones here end.
            failure = DownloadRestart(changed: true); completionHandler(.cancel); return
        } else if status != 200 {
            // An answer that isn't the file says nothing against the bytes here.
            let first = dataTask.originalRequest?.url
            if let http { broke = DownloadBreak(http, stored: http.url?.host != first?.host || http.url?.port != first?.port) }
            completionHandler(.cancel); return
        }
        onResponse?(etag)
        completionHandler(.allow)
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        do { try DownloadRetry.onDisk { try handle?.write(contentsOf: data) } } catch { failure = error; dataTask.cancel(); return }
        digest.update(data); received += Int64(data.count)
        if expected > 0, received > expected { failure = MasonError("The download is larger than declared."); dataTask.cancel(); return }
        if Date().timeIntervalSince(lastReport) > 0.3 { lastReport = Date(); report?(received, max(expected, received)) }
    }
    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        lock.lock(); let pending = continuation; continuation = nil; lock.unlock()
        guard let pending else { return }
        if let failure { pending.resume(throwing: failure) }
        else if status != 200 && status != 206 && status != 0 {
            pending.resume(throwing: MasonError(status == 401 || status == 403 ? "Access was refused (HTTP \(status)). The repository may need you to accept its terms on its model page." : "The download failed (HTTP \(status))."))
        }
        else if let error {
            let code = (error as NSError).code
            if code == NSURLErrorCancelled { pending.resume(throwing: CancellationError()); return }
            broke = status == 0 && code == NSURLErrorTimedOut ? .silent : .lost
            pending.resume(throwing: MasonError("The download failed: \(error.localizedDescription)"))
        }
        else { pending.resume(returning: digest.hex()) }
    }
}

public struct HubModel: Equatable {
    public let id: String
    public let downloads: Int
    public let likes: Int
    public let tags: [String]
    public let task: String
    public let gated: Bool
    /// What the Hugging Face entry declares (parameters, context, template, task), when the search returned it.
    public var declared: DeclaredAbilities? = nil
    /// When the repository last changed, ISO 8601, when the search said.
    public var lastModified: String? = nil
    public var isGGUF: Bool { tags.contains("gguf") }
    /// What the agent could do with this repository. Shown for every result.
    public var verdict: String {
        let lower = id.lowercased()
        if tags.contains("mlx") && !isGGUF { return "Coding agent · MLX weights; mason runs GGUF builds, look for one of this model" }
        if ["text-to-image", "text-to-speech", "automatic-speech-recognition", "text-to-video", "image-to-image"].contains(task) { return "Not used by the agent · \(task.replacingOccurrences(of: "-", with: " ")) models don't take part in coding work" }
        if task == "feature-extraction" || task == "sentence-similarity" || lower.contains("embed") { return "Embeddings · not a model Mason can run" }
        if task == "text-ranking" || lower.contains("rerank") { return "Reranker · not a model Mason can run" }
        if !isGGUF { return "Coding agent · not a GGUF build; look for a GGUF build of this model" }
        return task == "image-text-to-text" ? "Coding agent · vision · GGUF, runs in llama.cpp" : "Coding agent · GGUF, runs in llama.cpp"
    }
}

public struct HubBuild: Equatable, Codable {
    public let file: String
    public let bytes: Int64
    public let sha256: String
    /// The files of a build split across several (`…-00001-of-00002.gguf`, …), in order; empty for one file. `file`
    /// is then the first part, `bytes` all parts together and `sha256` the first part's.
    public var parts: [HubBuild] = []

    /// Every file to download, in order.
    public var files: [HubBuild] { parts.isEmpty ? [self] : parts }

    static let quantPattern = try! NSRegularExpression(pattern: #"(?<![A-Za-z0-9])((?:UD-)?(?:I?Q\d[A-Za-z0-9_]*|MXFP\d[A-Za-z0-9_]*|TQ\d_\d|BF16|FP16|F16|F32))(?![A-Za-z0-9])"#, options: [.caseInsensitive])

    /// The quantisation as the file names it, with unsloth's `UD-` mark: "UD-Q4_K_XL", "Q8_0", "BF16"; "" when the
    /// name has none. The last such part of the name counts.
    public var variant: String {
        var stem = (file as NSString).lastPathComponent
        if stem.lowercased().hasSuffix(".gguf") { stem.removeLast(5) }
        if let range = stem.range(of: #"-\d{5}-of-\d{5}$"#, options: .regularExpression) { stem.removeSubrange(range) }
        let matches = HubBuild.quantPattern.matches(in: stem, range: NSRange(stem.startIndex..., in: stem))
        guard let last = matches.last, let range = Range(last.range(at: 1), in: stem) else { return "" }
        return stem[range].uppercased()
    }

    /// The quantisation without the `UD-` mark, for comparing with the quality order: "Q4_K_XL", "Q8_0", "BF16".
    public var quant: String { variant.hasPrefix("UD-") ? String(variant.dropFirst(3)) : variant }
    public var isProjector: Bool { file.lowercased().contains("mmproj") }
    /// A draft model or a prediction head: it only makes another model faster.
    public var helpsAnother: Bool { ModelPicks.isPredictionHead(file) }

    /// A repository's chat template and parameter count describe the main weights. Reject files
    /// far too small for that many weights at their advertised precision. Allow a factor of two
    /// for mixed precision and approximate counts. Split builds already include all parts.
    func plausibleWeights(parameters: Int64?) -> Bool {
        if isProjector { return true }
        guard !ModelPicks.isPredictionHead(file) else { return false }
        guard let parameters, parameters > 0, bytes > 0 else { return true }
        let bits: Int
        switch quant {
        case "F32": bits = 32
        case "F16", "FP16", "BF16": bits = 16
        default: bits = quant.first(where: \.isNumber)?.wholeNumberValue ?? 1
        }
        return Double(bytes) * 8 / Double(parameters) >= Double(bits) / 2
    }
}

public struct HubRepository: Equatable, Codable {
    public let id: String
    public let revision: String
    public let license: String
    public let gated: Bool
    public let builds: [HubBuild]
    /// What the Hugging Face card says the model is for: its pipeline tag and tags.
    public var task: String = ""
    public var tags: [String] = []
    /// What the Hugging Face entry declares before anything is downloaded.
    public var declared: DeclaredAbilities? = nil
    /// A repository whose pipeline tag is image-text-to-text: a download of a build also gets its projector (run-fixes.md §4).
    public var readsImages: Bool { task.lowercased() == "image-text-to-text" }
    /// The projector a download of a build of this repository brings along, when it reads images.
    public var projectorForDownload: HubBuild? { readsImages ? ModelPicks.projector(builds) : nil }
    /// The same repository with other files.
    func with(builds: [HubBuild]) -> HubRepository {
        HubRepository(id: id, revision: revision, license: license, gated: gated, builds: builds, task: task, tags: tags, declared: declared)
    }
}

/// A repository that isn't on Hugging Face any more, or that only people with access can read.
public struct HubGone: Error {}

public enum Hub {
    static let site = URL(string: "https://huggingface.co")!
    /// The hosts a file may come from, redirects included.
    static let hosts = ["huggingface.co", "hf.co"]

    /// Where a file of a repository is, at the commit that was read.
    static func address(_ file: String, in repository: HubRepository, site: URL) throws -> URL {
        let path = file.split(separator: "/").map { $0.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? String($0) }.joined(separator: "/")
        guard let url = URL(string: "\(site.absoluteString)/\(repository.id)/resolve/\(repository.revision)/\(path)") else { throw MasonError("That file name cannot be downloaded.") }
        return url
    }

    static func checked(_ id: String) throws -> String {
        guard id.range(of: #"^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$"#, options: .regularExpression) != nil, !id.contains("..") else { throw MasonError("Use a repository as OWNER/NAME.") }
        return id
    }
    static func get(_ path: String) async throws -> Any {
        var request = URLRequest(url: URL(string: "https://huggingface.co/api/" + path)!)
        request.timeoutInterval = 45
        request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
        return try JSONSerialization.jsonObject(with: try await Net.data(request))
    }

    /// Every matching repository, GGUF builds first. Nothing is filtered out; each result carries a verdict.
    public static func search(_ query: String) async throws -> [HubModel] {
        let text = query.trimmingCharacters(in: .whitespaces)
        guard !text.isEmpty, text.count <= 200, let encoded = text.addingPercentEncoding(withAllowedCharacters: .alphanumerics) else { throw MasonError("Search for 1–200 characters.") }
        guard let list = try await get("models?search=\(encoded)&sort=downloads&direction=-1&limit=40&" + listFields) as? [[String: Any]] else { return [] }
        let models = parseList(list)
        return models.filter(\.isGGUF) + models.filter { !$0.isGGUF }
    }

    // With expand the API returns only the fields named, so every field the list uses is named.
    static let listFields = ["downloads", "likes", "tags", "pipeline_tag", "gated", "gguf", "lastModified"].map { "expand%5B%5D=" + $0 }.joined(separator: "&")

    static func parseList(_ list: [[String: Any]]) -> [HubModel] {
        list.compactMap { item -> HubModel? in
            guard let id = item["id"] as? String ?? item["modelId"] as? String else { return nil }
            let gated: Bool = { if let flag = item["gated"] as? Bool { return flag }; return item["gated"] is String }()
            return HubModel(id: id, downloads: item["downloads"] as? Int ?? 0, likes: item["likes"] as? Int ?? 0, tags: item["tags"] as? [String] ?? [], task: item["pipeline_tag"] as? String ?? "", gated: gated,
                            declared: ModelAbilities.parseHub(item), lastModified: item["lastModified"] as? String)
        }
    }

    /// A publisher's 100 most-downloaded GGUF repositories.
    public static func byAuthor(_ author: String) async throws -> [HubModel] {
        guard author.range(of: #"^[A-Za-z0-9_.\-]+$"#, options: .regularExpression) != nil else { throw MasonError("Use a publisher name.") }
        guard let list = try await get("models?author=\(author)&filter=gguf&sort=downloads&direction=-1&limit=100&" + listFields) as? [[String: Any]] else { return [] }
        return parseList(list)
    }

    static let splitPattern = try! NSRegularExpression(pattern: #"^(.*)-(\d{5})-of-(\d{5})\.gguf$"#, options: [.caseInsensitive])

    /// The builds in a repository's file list (`siblings` with `lfs`), smallest first: every GGUF at the top level or
    /// in a folder, the parts of a split build as one build, picture readers (`mmproj-*`) kept for the picture-reader
    /// line. Prediction heads (`mtp-*`) and importance matrices ride beside a model and are not builds of their own.
    static func builds(siblings: [[String: Any]]) -> [HubBuild] {
        var builds: [HubBuild] = []
        var splits: [String: [(index: Int, total: Int, build: HubBuild)]] = [:]
        for file in siblings {
            guard let name = file["rfilename"] as? String, name.lowercased().hasSuffix(".gguf"), !name.contains(".."), !name.hasPrefix("/"),
                  let lfs = file["lfs"] as? [String: Any], let hash = lfs["sha256"] as? String, hash.range(of: "^[a-f0-9]{64}$", options: .regularExpression) != nil,
                  let size = (lfs["size"] as? NSNumber ?? file["size"] as? NSNumber)?.int64Value, size >= 0, size <= GgufTensors.most else { continue }
            let base = (name as NSString).lastPathComponent.lowercased()
            // A build made with an importance matrix may have the word in its name too, beside its quant.
            let matrix = base.hasPrefix("imatrix") || base.hasSuffix(".imatrix.gguf") || base.contains("imatrix") && ModelMemory.quantization(base).isEmpty
            if ModelPicks.isPredictionHead(name) || matrix { continue }
            let build = HubBuild(file: name, bytes: size, sha256: hash)
            if let match = splitPattern.firstMatch(in: name, range: NSRange(name.startIndex..., in: name)),
               let stem = Range(match.range(at: 1), in: name), let index = Range(match.range(at: 2), in: name), let total = Range(match.range(at: 3), in: name),
               let part = Int(name[index]), let count = Int(name[total]) {
                splits[String(name[stem]) + "/" + String(count), default: []].append((part, count, build))
            } else {
                builds.append(build)
            }
        }
        for (_, found) in splits {
            let parts = found.sorted { $0.index < $1.index }
            // Only a split whose parts are all there can be downloaded and loaded.
            guard let first = parts.first, first.total >= 1, parts.map(\.index) == Array(1...first.total) else { continue }
            builds.append(HubBuild(file: first.build.file, bytes: parts.reduce(0) { $0 + $1.build.bytes }, sha256: first.build.sha256, parts: parts.map(\.build)))
        }
        return builds.sorted { ($0.bytes, $0.file) < ($1.bytes, $1.file) }
    }

    /// The repository's GGUF files with sizes and hashes, pinned to its current commit.
    public static func inspect(_ id: String) async throws -> HubRepository { try await inspect(id, get: { try await get($0) }) }

    /// What a repository has now, without the user's key: the daily question about newer versions (ModelUpdates), and the same
    /// question again before an update. Only the list of its files is asked for. One that is gone or closed throws HubGone.
    public static func files(_ id: String) async throws -> HubRepository {
        try await inspect(id, every: true) { path in
            guard path.hasSuffix("?blobs=true"), let url = URL(string: site.absoluteString + "/api/" + path) else { throw MasonError("Only the files are asked for.") }
            let answer = try await HubWeb.shared.read(url, most: DiscoverReader.jsonMost)
            if [401, 403, 404, 410].contains(answer.status) { throw HubGone() }
            guard answer.status == 200 else { throw MasonError("Hugging Face returned HTTP \(answer.status).") }
            return try JSONSerialization.jsonObject(with: answer.data)
        }
    }

    /// `get` is how Hugging Face is asked: Discover counts its requests and stops when it is told to slow down. `every` keeps the
    /// files that are too small for what the repository says of itself: where it holds several models, one of them may be here.
    /// `arrived` gets all of them either way.
    static func inspect(_ id: String, every: Bool = false, arrived: ((HubRepository) -> Void)? = nil, get: (String) async throws -> Any) async throws -> HubRepository {
        guard let info = try await get("models/\(try checked(id))?blobs=true") as? [String: Any], let revision = info["sha"] as? String,
              revision.range(of: "^[a-f0-9]{40}$", options: .regularExpression) != nil else { throw MasonError("Hugging Face did not return a pinned commit for \(id).") }
        let builds = builds(siblings: info["siblings"] as? [[String: Any]] ?? [])
        let card = info["cardData"] as? [String: Any]
        let gated: Bool = { if let flag = info["gated"] as? Bool { return flag }; return info["gated"] is String }()
        // The gguf summary (parameters, context, chat template) comes from the same entry, expanded; without it the rest still stands.
        let expanded = (try? await get("models/\(try checked(id))?expand%5B%5D=gguf&expand%5B%5D=pipeline_tag&expand%5B%5D=tags")) as? [String: Any]
        var merged = expanded ?? [:]
        if merged["gguf"] == nil { merged["gguf"] = info["gguf"] }
        if merged["pipeline_tag"] == nil { merged["pipeline_tag"] = info["pipeline_tag"] }
        if merged["tags"] == nil { merged["tags"] = info["tags"] }
        let declared = ModelAbilities.parseHub(merged)
        let whole = HubRepository(id: id, revision: revision, license: card?["license"] as? String ?? "", gated: gated, builds: builds,
                                  task: info["pipeline_tag"] as? String ?? "", tags: info["tags"] as? [String] ?? [], declared: declared)
        arrived?(whole)
        return every ? whole : whole.with(builds: builds.filter { $0.plausibleWeights(parameters: declared.parameters) })
    }

    /// Downloads one build into Mason's model folder and verifies it against the hash Hugging Face publishes. Returns the file.
    /// A paused download of the same file at the same revision continues where it stopped; one of another revision,
    /// size or hash is dropped and fetched again. Stopping (pause, quit, a network error) keeps the bytes for later;
    /// a file that does not match its hash is deleted. A connection that breaks is asked for again after a wait
    /// (DownloadRetry); `note` gets the sentence to show meanwhile, and nil when bytes arrive again.
    public static func download(_ build: HubBuild, from repository: HubRepository, note: @escaping (String?) -> Void = { _ in }, progress: @escaping (Int64, Int64) -> Void) async throws -> URL {
        try await download(build, from: repository, site: Hub.site, allowLoopbackHTTP: false, note: note, progress: progress)
    }

    /// `site` and `allowLoopbackHTTP` are for tests, which serve the file from 127.0.0.1, and so is `sleep`, how a second passes.
    /// A split build downloads its parts one after another into the same folder (llama.cpp loads them from the first)
    /// and reports progress over all of them; the first part's file is returned.
    static func download(_ build: HubBuild, from repository: HubRepository, site: URL, allowLoopbackHTTP: Bool, folder: URL = ModelLibrary.downloadFolder,
                         sleep: @escaping (UInt64) async throws -> Void = { try await Task.sleep(nanoseconds: $0) }, note: @escaping (String?) -> Void = { _ in },
                         progress: @escaping (Int64, Int64) -> Void) async throws -> URL {
        guard !build.parts.isEmpty else {
            return try await downloadFile(build, of: nil, from: repository, site: site, allowLoopbackHTTP: allowLoopbackHTTP, folder: folder, sleep: sleep, note: note, progress: progress)
        }
        var before: Int64 = 0, first: URL?
        for part in build.parts {
            let offset = before
            let file = try await downloadFile(part, of: build, from: repository, site: site, allowLoopbackHTTP: allowLoopbackHTTP, folder: folder, sleep: sleep, note: note) { done, _ in
                progress(offset + done, build.bytes)
            }
            first = first ?? file
            before += part.bytes
        }
        return first!
    }

    /// `recorded` is false for a file that waits beside the one it replaces (ModelSwap): it isn't a download in the library yet.
    static func downloadFile(_ build: HubBuild, of whole: HubBuild?, from repository: HubRepository, site: URL, allowLoopbackHTTP: Bool, folder: URL, recorded: Bool = true,
                             sleep: @escaping (UInt64) async throws -> Void, note: @escaping (String?) -> Void, progress: @escaping (Int64, Int64) -> Void) async throws -> URL {
        let target = PartialDownloads.target(build.file, repository: repository.id, folder: folder)
        try DownloadRetry.onDisk { try FileManager.default.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true) }
        let known = recorded ? DownloadRecords.load().last { $0.path == target.path }?.sha256 : nil
        // A file of the same size is the same file, unless Mason knows that it came with another hash.
        if let size = (try? FileManager.default.attributesOfItem(atPath: target.path))?[.size] as? NSNumber, size.int64Value == build.bytes, known == nil || known == build.sha256.lowercased() {
            PartialDownloads.discard(target)
            if recorded { DownloadRecords.add(DownloadRecord(repository: repository.id, file: build.file, path: target.path, task: repository.task, tags: repository.tags, sha256: known)) }
            return target
        }
        let partial = PartialDownloads.partial(target)
        let url = try address(build.file, in: repository, site: site)
        // Bytes on disk count only with the state that says what they are, for this very file at this revision.
        var state: PartialDownload
        if let known = PartialDownloads.read(target), known.same(build, of: repository) {
            state = known
        } else {
            PartialDownloads.discard(target)
            state = PartialDownload(build, of: repository, whole: whole)
            PartialDownloads.write(state, target)
        }
        let notes = DownloadNote(note)
        defer { notes.end() }
        var have = PartialDownloads.received(target)
        if have > build.bytes { try? FileManager.default.removeItem(at: partial); have = 0 }
        // The hash covers the whole file: the bytes already here are hashed first, then each new one as it comes.
        var digest = have > 0 ? try DownloadRetry.onDisk { try PartialDownloads.hashPrefix(partial, count: have) } : Sha256()
        progress(have, build.bytes)
        var retry = DownloadRetry(), restarts = 0, whole = have > 0 && have == build.bytes
        // Whatever ends this loop early (pause, quit, the network) keeps the bytes and the state, so the download can resume.
        while !whole {
            // A connection that keeps breaking and a server that can't go on would otherwise fetch the same bytes for ever.
            if restarts > 3 { throw MasonError(DownloadRetry.tooOften) }
            let downloader = Downloader(allowedHosts: hosts, allowLoopbackHTTP: allowLoopbackHTTP), before = have
            downloader.onRestart = { notes.say($0 ? DownloadRetry.changed : DownloadRetry.notContinued, stays: true) }
            var broke: DownloadBreak?
            do {
                _ = try await downloader.download(url, to: partial, expectedBytes: build.bytes, resumeFrom: have, digest: digest, ifRange: state.etag,
                                                  onResponse: { [state] etag in var seen = state; seen.etag = etag; PartialDownloads.write(seen, target) },
                                                  progress: { done, total in if done != before { notes.arrived() }; progress(done, total) })
                whole = true
            } catch let restart as DownloadRestart {
                // The server did not continue the bytes here: the file comes again from the start.
                restarts += 1
                try? FileManager.default.removeItem(at: partial)
                have = 0; digest = Sha256(); state.etag = nil
                PartialDownloads.write(state, target)
                notes.say(restart.changed ? DownloadRetry.changed : DownloadRetry.notContinued, stays: true)
                continue
            } catch {
                if downloader.broke == nil, downloader.status == 401 || downloader.status == 403 { throw MasonError(DownloadRetry.refused(repository.id)) }
                if (error as? MasonError)?.description == DownloadRetry.full { DownloadRetry.makeRoom(partial) }
                guard !(error is CancellationError), let why = downloader.broke else { throw error }
                broke = why
            }
            if downloader.restarted { restarts += 1 }
            if downloader.status == 200 || downloader.status == 206 { state.etag = downloader.etag }
            have = downloader.received; digest = downloader.digest
            guard let broke else { break }
            if have > (downloader.restarted ? 0 : before) { retry.arrived() }
            guard let seconds = retry.next(broke) else { throw MasonError(DownloadRetry.kept(broke)) }
            for left in stride(from: seconds, to: 0, by: -1) { notes.say(DownloadRetry.line(broke, left)); try await sleep(1_000_000_000) }
            notes.say(DownloadRetry.line(broke, 0))
        }
        guard digest.hex() == build.sha256.lowercased() else {
            PartialDownloads.discard(target)
            throw MasonError("\(build.file) didn't match the published file, so it was discarded.")
        }
        try? FileManager.default.removeItem(at: target)
        try DownloadRetry.onDisk { try FileManager.default.moveItem(at: partial, to: target) }
        try? FileManager.default.removeItem(at: PartialDownloads.state(target))
        // What the card says the model is for, kept for the model's detail and readiness; the hash, for newer versions.
        if recorded { DownloadRecords.add(DownloadRecord(repository: repository.id, file: build.file, path: target.path, task: repository.task, tags: repository.tags, sha256: build.sha256.lowercased())) }
        return target
    }

    /// Cancel: a paused or stopped download's bytes and state are deleted.
    public static func discardDownload(_ build: HubBuild, from repository: String) {
        PartialDownloads.discard(PartialDownloads.target(build.file, repository: repository))
    }
}
