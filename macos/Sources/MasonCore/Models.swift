import Foundation
#if os(macOS)
import Darwin
#endif
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// Models on this computer: the files, the llama.cpp runtime that runs them, and a server process for one of them.

public struct LocalModel: Equatable, Identifiable {
    public enum Role: String { case coding, vision, projector, draft, embeddings, reranker }
    public static let draftExplanation = "This draft model needs a matching main model for speculative decoding. Mason can't run it on its own."
    private let requiresTargetModel: Bool
    public let name: String
    public let path: String
    public let bytes: Int64
    public let source: String
    /// True for a folder of Transformers weights rather than a GGUF file.
    public let transformers: Bool
    public var id: String { path }
    /// How finely the weights are stored, read from the file's header during the library scan (off the main thread),
    /// so the Library, picker and model page do not read the file while drawing.
    public var precision: ModelPrecision?
    /// "Q4_K_M · 4.8 bits/weight", or the name's quantisation when the header said nothing.
    public var precisionLabel: String { precision?.label ?? quantization }
    public init(name: String, path: String, bytes: Int64, source: String, transformers: Bool = false) {
        self.name = name; self.path = path; self.bytes = bytes; self.source = source; self.transformers = transformers
        requiresTargetModel = !transformers && ModelMemory.ggufProfile(at: path).requiresTargetModel
    }

    public var role: Role {
        if transformers { return .coding }
        if requiresTargetModel { return .draft }
        if let role = Self.nonChatRole(name) { return role }
        return projector != nil ? .vision : .coding
    }
    /// Exclude known non-chat IDs during server discovery without looking for files beside them.
    public static func nonChatRole(_ name: String) -> Role? {
        let lower = name.lowercased()
        if lower.hasPrefix("mmproj") || lower.contains("-mmproj") { return .projector }
        if ModelPicks.isPredictionHead(name) { return .draft }
        if lower.contains("rerank") { return .reranker }
        if lower.contains("embed") || lower.hasPrefix("bge-") || lower.contains("nomic-embed") { return .embeddings }
        return nil
    }
    /// The vision projector (mmproj) that goes with these weights: beside them, else one folder up (run-fixes.md §4).
    public var projector: URL? { transformers ? nil : Projector.find(for: path) }
    /// What the agent can do with this file, in plain words. Every file is listed with one of these; none are hidden.
    public var verdict: String {
        if transformers { return "Coding agent · Transformers weights · runs through Python with PyTorch" }
        switch role {
        case .coding: return "Coding agent · runs in llama.cpp as a chat model"
        case .vision: return "Coding agent · vision · runs in llama.cpp with its projector"
        case .projector: return "Vision companion file · loaded with the chat model beside it"
        case .draft: return Self.draftExplanation
        case .embeddings: return "Code search · embeddings · not started from mason yet"
        case .reranker: return "Code search · reranker · not started from mason yet"
        }
    }
    public var startable: Bool { role == .coding || role == .vision }
    public var size: String { ByteText.size(bytes) }

    /// What the model is for, in a few words: the start of `verdict`.
    public var roleLabel: String {
        switch role {
        case .coding: return "Coding agent"
        case .vision: return "Coding agent · vision"
        case .projector: return "Vision companion"
        case .draft: return "Draft model"
        case .embeddings: return "Code search · embeddings"
        case .reranker: return "Code search · reranker"
        }
    }
    /// The Hugging Face repository the files came from, when that is known: a Mason download (Models/org--name) or
    /// the Hugging Face cache (models--org--name).
    public var repository: String? {
        let parts = URL(fileURLWithPath: path).standardizedFileURL.pathComponents
        if let cache = parts.last(where: { $0.hasPrefix("models--") }) {
            let id = cache.dropFirst(8).replacingOccurrences(of: "--", with: "/")
            return id.split(separator: "/").count == 2 ? id : nil
        }
        let downloads = ModelLibrary.downloadFolder.standardizedFileURL.pathComponents
        if parts.count > downloads.count + 1, Array(parts.prefix(downloads.count)) == downloads {
            let folder = parts[downloads.count], id = folder.replacingOccurrences(of: "--", with: "/")
            return folder.contains("--") && id.split(separator: "/").count == 2 ? id : nil
        }
        return nil
    }
    /// The quantisation in the file name, such as Q4_K_M; empty when the name says none.
    public var quantization: String { transformers ? "" : ModelMemory.quantization(name) }
    public var format: String { transformers ? "Transformers" : "GGUF" }

    /// What goes to the Trash when the model is deleted: every part of a split GGUF, and the downloaded data behind
    /// each link in the Hugging Face cache, so the space is really freed.
    public var trashItems: [URL] {
        var items: [URL] = []
        func add(_ url: URL) { if !items.contains(where: { $0.path == url.path }) { items.append(url) } }
        let root = URL(fileURLWithPath: path)
        if transformers {
            add(root)
            for file in (try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil)) ?? [] {
                let real = file.resolvingSymlinksInPath()
                if real.path != file.path, !real.path.hasPrefix(root.path + "/") { add(real) }
            }
            return items
        }
        for part in ModelMemory.parts(of: root) {
            add(part)
            let real = part.resolvingSymlinksInPath()
            if real.path != part.path { add(real) }
        }
        return items
    }
}

/// The steps of starting a model, as the app and command line show them: inspect (the file and a port), load (the
/// runtime reads the weights), check (the server lists the model and its /health says ok), warm up (a first real
/// reply) and ready. A model is ready only after the warm-up reply.
public enum ModelStartStage: String, CaseIterable {
    case inspect, load, check, warmUp = "warm up", ready
}

public enum ByteText {
    public static func size(_ bytes: Int64) -> String {
        let value = Double(bytes)
        if value >= 1_073_741_824 { return String(format: "%.1f GiB", value / 1_073_741_824) }
        if value >= 1_048_576 { return String(format: "%.1f MiB", value / 1_048_576) }
        return "\(bytes) B"
    }
}

public enum ModelLibrary {
    public static var downloadFolder: URL { DataHome.url.appendingPathComponent("Models") }

    /// Folders where GGUF files usually are: Mason's own downloads, the Hugging Face cache, LM Studio and llama.cpp's cache.
    public static func commonFolders() -> [(name: String, url: URL)] {
        let home = URL(fileURLWithPath: NSHomeDirectory())
        var folders: [(String, URL)] = [
            ("Mason downloads", downloadFolder),
            ("Hugging Face cache", home.appendingPathComponent(".cache/huggingface/hub")),
            ("LM Studio", home.appendingPathComponent(".lmstudio/models")),
            ("LM Studio", home.appendingPathComponent(".cache/lm-studio/models")),
            ("llama.cpp cache", home.appendingPathComponent("Library/Caches/llama.cpp")),
            ("llama.cpp cache", home.appendingPathComponent(".cache/llama.cpp")),
            ("Models folder", home.appendingPathComponent("models")),
        ]
        if let cache = ProcessInfo.processInfo.environment["HF_HOME"] { folders.append(("Hugging Face cache", URL(fileURLWithPath: cache).appendingPathComponent("hub"))) }
        // Folders and drives the user added on the Library tab, named by their folder.
        for added in LibraryPlaces.load().folders { folders.append((URL(fileURLWithPath: added).lastPathComponent, URL(fileURLWithPath: added))) }
        return folders
    }

    /// What a file was found to be, by its path, size and modified time, so a scan does not work it out again.
    private static let scanLock = NSLock()
    private static var scanned: [String: LocalModel] = [:]
    private static func remembered(_ key: String, _ make: () -> LocalModel?) -> LocalModel? {
        scanLock.lock()
        if let known = scanned[key] { scanLock.unlock(); return known }
        scanLock.unlock()
        guard let made = make() else { return nil }
        scanLock.lock(); scanned[key] = made; scanLock.unlock()
        return made
    }
    static func fileKey(_ path: String, _ attributes: [FileAttributeKey: Any]?) -> String {
        "\(path)|\((attributes?[.size] as? NSNumber)?.int64Value ?? -1)|\((attributes?[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0)"
    }

    /// The models in the folders: one walk of each folder finds GGUF files and Transformers folders, and a file seen
    /// before with the same size and modified time is not looked at again (harness-speed.md §9).
    public static func scan(_ folders: [(name: String, url: URL)] = commonFolders(), limit: Int = 400) -> [LocalModel] {
        var found: [String: LocalModel] = [:]
        for (name, root) in folders where FileManager.default.fileExists(atPath: root.path) {
            guard let walker = FileManager.default.enumerator(at: root, includingPropertiesForKeys: [.fileSizeKey, .isRegularFileKey], options: [.skipsPackageDescendants]) else { continue }
            for case let file as URL in walker where found.count < limit {
                if file.pathExtension.lowercased() == "gguf" {
                    // Parts 2…n of a split model belong to part 1, which is listed with the size of all its parts.
                    if file.lastPathComponent.range(of: #"-(?!00001)\d{5}-of-\d{5}\.gguf$"#, options: .regularExpression) != nil { continue }
                    // The Hugging Face cache stores files as links to blobs; follow them to the real size and identity.
                    let real = file.resolvingSymlinksInPath()
                    let attributes = try? FileManager.default.attributesOfItem(atPath: real.path)
                    guard let size = attributes?[.size] as? NSNumber, size.int64Value > 1_000_000 else { continue }
                    let model = remembered(fileKey(file.path, attributes) + "|" + name) {
                        let parts = ModelMemory.parts(of: file)
                        let bytes = parts.count > 1 ? parts.reduce(Int64(0)) { $0 + ModelMemory.size($1) } : size.int64Value
                        var made = LocalModel(name: file.deletingPathExtension().lastPathComponent, path: file.path, bytes: bytes, source: name)
                        made.precision = ModelPrecision.of(made)
                        return made
                    }
                    if let model { found[real.path] = model }
                } else if file.lastPathComponent == "config.json" {
                    // Folders of Transformers weights: a config, a tokenizer and safetensors files.
                    let folder = file.deletingLastPathComponent()
                    let attributes = try? FileManager.default.attributesOfItem(atPath: file.resolvingSymlinksInPath().path)
                    // The folder's own time changes as weight files arrive, so a download in progress is looked at again.
                    let folderAttributes = try? FileManager.default.attributesOfItem(atPath: folder.resolvingSymlinksInPath().path)
                    let model = remembered(fileKey(folder.path, attributes) + "|" + fileKey("", folderAttributes) + "|" + name) {
                        TransformersRuntime.isModelFolder(folder) ? TransformersRuntime.describe(folder, source: name) : nil
                    }
                    if let model { found[folder.resolvingSymlinksInPath().path] = model }
                }
            }
        }
        // Files the user removed from the library stay on disk and are not listed.
        let hidden = Set(LibraryPlaces.load().hidden)
        return found.values.filter { !hidden.contains($0.path) }.sorted { ($0.startable ? 0 : 1, $0.name.lowercased()) < ($1.startable ? 0 : 1, $1.name.lowercased()) }
    }
}

public enum MemoryFit {
    /// Memory a model may use. Apple silicon shares memory between CPU and GPU, so this is a share of physical memory.
    static func budget(physical: UInt64, available: UInt64?) -> Int64 {
        let ceiling = UInt64(Double(physical) * 0.6)
        return Int64(min(ceiling, available ?? ceiling))
    }

    // Count free and reclaimable inactive pages once. Never add a separate GPU pool on Apple silicon.
    static func availableMemory() -> UInt64? {
        #if os(macOS)
        var stats = vm_statistics64_data_t()
        let capacity = MemoryLayout<vm_statistics64_data_t>.size / MemoryLayout<integer_t>.stride
        var count = mach_msg_type_number_t(capacity)
        let host = mach_host_self()
        defer { mach_port_deallocate(mach_task_self_, host) }
        let status = withUnsafeMutablePointer(to: &stats) { pointer in
            pointer.withMemoryRebound(to: integer_t.self, capacity: capacity) {
                host_statistics64(host, HOST_VM_INFO64, $0, &count)
            }
        }
        guard status == KERN_SUCCESS else { return nil }
        return (UInt64(stats.free_count) + UInt64(stats.inactive_count)) * UInt64(vm_page_size)
        #else
        return nil
        #endif
    }
    public static var budgetBytes: Int64 {
        budget(physical: ProcessInfo.processInfo.physicalMemory, available: availableMemory())
    }
    /// Weights plus working memory for an 8K context: about 15% of the weights plus 1.5 GiB.
    public static func neededBytes(weights: Int64) -> Int64 { Int64(Double(weights) * 1.15) + 1_610_612_736 }
    public static func fits(weights: Int64) -> Bool { neededBytes(weights: weights) <= budgetBytes }
    /// The largest context, up to 32K, that leaves room when the file's metadata says nothing better: each 8K of
    /// context is counted as roughly 0.5 GiB. This rough estimate can be 2–4 times under the real KV cache, so it
    /// never goes past 32K; larger defaults need the model's KV profile (`defaultContext`).
    public static func context(weights: Int64, budget: Int64 = budgetBytes) -> Int {
        let spare = budget - neededBytes(weights: weights)
        for context in [32768, 16384, 8192] where spare >= Int64(context / 8192 - 1) * 536_870_912 { return context }
        return 4096
    }

    /// The context a model starts with when the user chose none (harness-speed.md §4, run-fixes.md §3): the largest
    /// ladder step up to the model's declared maximum and at most 131,072 that is known to fit from Mason's record,
    /// else estimated to fit, else (no estimate for the architecture) not yet recorded as failing to start, as the
    /// Library, picker and CLI suggest. A start that runs out of memory steps down by itself (ModelServer.start).
    public static func defaultContext(_ model: LocalModel, cpuOnly: Bool = false, home: URL = DataHome.url) -> Int {
        if model.transformers { return 8192 }
        let profile = ModelMemory.read(model)
        let record = ModelRecords.record(ModelRecords.key(file: model.path), home: home)
        let memory = MemoryReading.unified()
        return ContextAdvice.recommend(profile, memory: memory, record: record).context
    }
}

/// A start that runs out of memory goes again at half the size, down to 32K, and says so (run-fixes.md §3).
public enum ContextStart {
    /// The smallest size a start steps down to.
    public static let floor = 32768

    /// The size to try after a start at `size` ran out of memory; nil at the floor.
    public static func smaller(than size: Int) -> Int? {
        let half = size / 2
        return half >= floor ? half : nil
    }

    /// True when a start failed because the runtime ran out of memory (out of memory / failed to allocate in its log).
    public static func outOfMemory(_ error: Error) -> Bool {
        ((error as? MasonError)?.description ?? "").hasPrefix("Not enough GPU memory")
    }

    /// `Started at 64K: 128K did not fit in the graphics card's memory.`
    public static func steppedDown(started: Int, failed: Int) -> String {
        "Started at \(ModelMemory.label(started)): \(ModelMemory.label(failed)) did not fit in the graphics card's memory."
    }

    /// The progress line while the smaller start loads.
    public static func retrying(_ size: Int, failed: Int) -> String {
        "\(ModelMemory.label(failed)) did not fit in the graphics card's memory. Starting at \(ModelMemory.label(size))…"
    }
}

/// Finds the vision projector (mmproj) for a GGUF (run-fixes.md §4). Beside the weights first, any mmproj*.gguf, as
/// before. When there is none and the weights sit in a subfolder of a Hugging Face snapshot, or of a folder that holds
/// one model's quants (the subfolder is named for a quantisation, such as UD-IQ1_S), the parent folder is looked in
/// too: generic names only (mmproj.gguf, mmproj-F16.gguf, mmproj-BF16.gguf, mmproj-F32.gguf, mmproj-model-…), or
/// names that share the model's stem.
public enum Projector {
    static func isProjector(_ name: String) -> Bool {
        let lower = name.lowercased()
        return (lower.hasPrefix("mmproj") || lower.contains("-mmproj")) && lower.hasSuffix(".gguf")
    }

    /// mmproj.gguf, mmproj-F16.gguf, mmproj-BF16.gguf, mmproj-F32.gguf or mmproj-model-….gguf.
    public static func isGeneric(_ name: String) -> Bool {
        let lower = name.lowercased()
        return ["mmproj.gguf", "mmproj-f16.gguf", "mmproj-bf16.gguf", "mmproj-f32.gguf"].contains(lower) || (lower.hasPrefix("mmproj-model-") && lower.hasSuffix(".gguf"))
    }

    /// The model's name without its split part, quantisation and extension: Qwen4-35B-A3B-UD-IQ1_S-00001-of-00002.gguf
    /// → qwen4-35b-a3b.
    public static func stem(_ file: String) -> String {
        var name = (file as NSString).lastPathComponent.lowercased()
        if name.hasSuffix(".gguf") { name = String(name.dropLast(5)) }
        name = name.replacingOccurrences(of: #"-\d{5}-of-\d{5}$"#, with: "", options: .regularExpression)
        let quant = ModelMemory.quantization(name).lowercased()
        if !quant.isEmpty, let range = name.range(of: quant, options: .backwards) { name = String(name[..<range.lowerBound]) }
        name = name.replacingOccurrences(of: #"([-_.]+ud)?[-_.]*$"#, with: "", options: .regularExpression)
        return name
    }

    /// The projector a projector file names the model of: mmproj-Qwen4-35B-A3B-F16.gguf → qwen4-35b-a3b.
    static func projectorStem(_ file: String) -> String {
        var name = (file as NSString).lastPathComponent.lowercased()
        for prefix in ["mmproj-", "mmproj_", "mmproj"] where name.hasPrefix(prefix) { name = String(name.dropFirst(prefix.count)); break }
        name = name.replacingOccurrences(of: "-mmproj", with: "")
        return stem(name)
    }

    /// True when the parent folder belongs to this model only: a Hugging Face snapshot, or a folder of one model's quants.
    static func parentIsTheModels(_ folder: URL) -> Bool {
        let parts = folder.standardizedFileURL.pathComponents
        if parts.count >= 3, parts[parts.count - 3] == "snapshots" || parts.dropLast().contains(where: { $0.hasPrefix("models--") }) { return true }
        return !ModelMemory.quantization(folder.lastPathComponent).isEmpty
    }

    /// The projector for the weights at `path`, or nil.
    public static func find(for path: String) -> URL? {
        let weights = URL(fileURLWithPath: path)
        if isProjector(weights.lastPathComponent) { return nil }
        let folder = weights.deletingLastPathComponent()
        let files = FileManager.default
        let beside = ((try? files.contentsOfDirectory(atPath: folder.path)) ?? []).filter(isProjector).sorted()
        if let found = preferred(beside) { return folder.appendingPathComponent(found) }
        guard parentIsTheModels(folder) else { return nil }
        let parent = folder.deletingLastPathComponent()
        let stem = stem(weights.lastPathComponent)
        let above = ((try? files.contentsOfDirectory(atPath: parent.path)) ?? []).filter(isProjector).filter { name in
            isGeneric(name) || (!stem.isEmpty && projectorStem(name) == stem)
        }.sorted()
        return preferred(above).map { parent.appendingPathComponent($0) }
    }

    /// F16 first, then BF16, then F32, then any other.
    static func preferred(_ names: [String]) -> String? {
        for mark in ["f16", "bf16", "f32"] {
            if let name = names.first(where: { $0.lowercased().replacingOccurrences(of: ".gguf", with: "").hasSuffix(mark) && !(mark == "f16" && $0.lowercased().contains("bf16")) }) { return name }
        }
        return names.first
    }
}

// LlamaRuntime (finding, checking and installing llama.cpp) is in LlamaRuntime.swift.

/// One llama-server process owned by this app or command line session. It stops when `stop` is called or the owner exits.
public final class ModelServer {
    public private(set) var cache = CachePlan()
    public let model: LocalModel
    public let endpoint: ModelEndpoint
    public let context: Int
    public let log: URL
    let runFile: URL
    let process: Process
    /// What the start has to say, such as `Started at 64K: 128K did not fit in the graphics card's memory.`; nil when
    /// it started at the size asked for.
    public internal(set) var startNote: String?

    init(model: LocalModel, endpoint: ModelEndpoint, context: Int, log: URL, runFile: URL, process: Process) {
        self.model = model; self.endpoint = endpoint; self.context = context; self.log = log; self.runFile = runFile; self.process = process
    }
    public var isRunning: Bool { process.isRunning }
    /// Where the watcher writes the server's own process id.
    var pidFile: URL { URL(fileURLWithPath: runFile.path + ".pid") }

    /// The watcher shell the server runs under. It stops the server within half a second when the run file is removed
    /// (a normal stop) or when the app or command line that owns it goes away, and writes the server's process id
    /// beside the run file so its memory can be measured. Arguments: the run file, the log, then the server's command.
    /// The server appends to the log, and every 30 seconds a log past 10 MB is cut back to its newest megabyte, starting
    /// at a whole line, as on Windows and Linux (MASON_LOG_CAP, MASON_LOG_TAIL and MASON_LOG_EVERY change that for tests).
    public static let watcher = "run=\"$1\"; log=\"$2\"; shift 2; cap=${MASON_LOG_CAP:-10485760}; keep=${MASON_LOG_TAIL:-1048576}; every=${MASON_LOG_EVERY:-60}; \"$@\" >> \"$log\" 2>&1 & child=$!; echo $child > \"$run.pid\"; n=0; while kill -0 $PPID 2>/dev/null && kill -0 $child 2>/dev/null && [ -e \"$run\" ]; do sleep 0.5; n=$((n+1)); if [ $((n % every)) -eq 0 ] && [ $(( $(wc -c < \"$log\") )) -gt $cap ]; then tail -c $keep \"$log\" | tail -n +2 > \"$log.cut\"; { echo \"[Mason kept the newest 1 MB of this log; older lines were removed.]\"; cat \"$log.cut\"; } > \"$log\"; rm -f \"$log.cut\"; fi; done; kill -9 $child 2>/dev/null; rm -f \"$run\" \"$run.pid\"; wait $child 2>/dev/null"

    /// Removes all but the newest `keep` server logs in `folder` (alias.log, with the alias's .json manifest). A server
    /// still running (its alias.run file exists) is left alone.
    public static func pruneLogs(in folder: URL, keep: Int = 10) {
        let files = FileManager.default
        let logs = ((try? files.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.contentModificationDateKey])) ?? [])
            .filter { $0.pathExtension == "log" }
            .map { ($0, (try? $0.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? .distantPast) }
            .sorted { $0.1 > $1.1 }
        for (log, _) in logs.dropFirst(keep) {
            let base = log.deletingPathExtension()
            if files.fileExists(atPath: base.path + ".run") { continue }
            try? files.removeItem(at: log)
            try? files.removeItem(at: URL(fileURLWithPath: base.path + ".json"))
        }
    }

    /// Measures a process's memory in bytes. Tests set their own.
    public static var measureBytes: (Int32) -> UInt64? = ModelServer.footprint

    /// The memory the process in `pidFile` uses, in GiB, or nil when it cannot be read.
    static func measuredGiB(pidFile: URL, measure: (Int32) -> UInt64?) -> Double? {
        guard let text = try? String(contentsOf: pidFile, encoding: .utf8), let pid = Int32(text.trimmingCharacters(in: .whitespacesAndNewlines)), pid > 0,
              let bytes = measure(pid), bytes > 0 else { return nil }
        return Double(bytes) / ModelMemory.gib
    }

    /// A process's physical footprint, which on Apple silicon includes its Metal (GPU) allocations; its resident size
    /// when the footprint is not reported. nil where the system has no such reading.
    public static func footprint(_ pid: Int32) -> UInt64? {
        #if os(macOS)
        var info = rusage_info_v4()
        let read = withUnsafeMutablePointer(to: &info) { pointer in
            pointer.withMemoryRebound(to: rusage_info_t?.self, capacity: 1) { proc_pid_rusage(pid, RUSAGE_INFO_V4, $0) }
        }
        guard read == 0 else { return nil }
        return info.ri_phys_footprint > 0 ? info.ri_phys_footprint : (info.ri_resident_size > 0 ? info.ri_resident_size : nil)
        #else
        return nil
        #endif
    }
    /// Removing the run file tells the watcher to stop the server; see `start`.
    public func stop() { try? FileManager.default.removeItem(at: runFile) }
    deinit { stop() }

    /// The first of Mason's ports that can really be bound: a port held by anything, an OpenAI server or not, is skipped.
    static func freePort() async -> Int? {
        ports.first { Ports.canBind($0) }
    }

    /// The ports Mason's own model servers listen on.
    public static let ports = 18310..<18330

    /// True when `endpoint` is one of Mason's own servers on this computer (not a server the user runs).
    public static func isOwn(_ endpoint: ModelEndpoint) -> Bool {
        guard let url = URL(string: endpoint.url), let port = url.port, let host = url.host?.lowercased() else { return false }
        return ["127.0.0.1", "localhost", "::1", "[::1]"].contains(host) && ports.contains(port)
    }

    /// Starts the model and waits until it has answered a real reply, up to five minutes (fifteen for Transformers).
    /// Progress carries the last log line while it loads. `stage` reports inspect (the file, its architecture against
    /// the runtime, a port), load (the runtime is reading the weights), check (listed and /health ok), warm up (the
    /// first reply) and ready. Any failure stops the server it started; cancelling stops it at once.
    /// `thinking` nil starts the model the way it was last set (model-thinking.json); a mode given is saved for it.
    public static func start(_ model: LocalModel, runtime: String, context: Int? = nil, cpuOnly: Bool = false, thinking chosen: ModelThinking? = nil, cache requested: CachePlan = CachePlan(), stage: @escaping (ModelStartStage) -> Void = { _ in },
                             progress: @escaping (String) -> Void) async throws -> ModelServer {
        let key = ModelRecords.key(file: model.path)
        var size = context ?? MemoryFit.defaultContext(model, cpuOnly: cpuOnly)
        let thinking = chosen ?? ModelThinking.saved(file: model.path)
        let cache = cpuOnly || model.transformers ? CachePlan() : requested
        if cache != CachePlan() && !cache.valid(ModelMemory.read(model).blocks) { throw MasonError("Invalid KV cache or GPU layer count.") }
        let history = FitObservation.file(model, runtime: runtime, cpu: cpuOnly, cache: cache)
        // The size that last ran out of memory, for the words when a smaller one started (run-fixes.md §3).
        var didNotFit: Int?
        while true {
            do {
                let server = try await startServer(model, runtime: runtime, context: model.transformers ? context : size, cpuOnly: cpuOnly, thinking: thinking, cache: cache, stage: stage, progress: progress)
                server.cache = cache
                // Every start goes on the model's record, and what the server declares about the model is read once now.
                if let chosen { try? ModelThinking.save(chosen, file: model.path) }
                ModelKeys.register(server.endpoint, file: model.path)
                // On a Mac the CPU and GPU share memory, so the server's own footprint after loading is what it took.
                let measured = measuredGiB(pidFile: server.pidFile, measure: measureBytes)
                FitObservation.save(history, tokens: server.context, gib: measured)
                ModelRecords.recordStart(key: key, name: model.name, context: server.context, memoryGiB: measured)
                if let declared = await ModelAbilities.fromServer(server.endpoint) { ModelAbilities.remember(declared, key: key) }
                if let didNotFit { server.startNote = ContextStart.steppedDown(started: server.context, failed: didNotFit) }
                return server
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                ModelRecords.recordStart(key: key, name: model.name, context: size, error: (error as? MasonError)?.description ?? error.localizedDescription)
                // Out of memory at this size: the failure is recorded, and the start goes again at half the size, down to 32K.
                guard !model.transformers, ContextStart.outOfMemory(error), let smaller = ContextStart.smaller(than: size) else { throw error }
                didNotFit = size
                size = smaller
                progress(ContextStart.retrying(smaller, failed: didNotFit!))
            }
        }
    }

    static func startServer(_ model: LocalModel, runtime: String, context: Int?, cpuOnly: Bool, thinking: ModelThinking = .on, cache: CachePlan = CachePlan(), stage: @escaping (ModelStartStage) -> Void,
                            progress: @escaping (String) -> Void) async throws -> ModelServer {
        guard model.startable else { throw MasonError("\(model.name) is not a chat model: \(model.verdict).") }
        stage(.inspect)
        if model.transformers {
            let server = try await startTransformers(model, context: context, cpuOnly: cpuOnly, stage: stage, progress: progress)
            stage(.ready)
            return server
        }
        // A build that does not know the model's architecture is not started at all.
        try RuntimeGate.require(model, runtime: runtime)
        guard let port = await freePort() else { throw MasonError("Ports 18310–18329 on this computer are all in use.") }
        let tokens = context ?? MemoryFit.defaultContext(model, cpuOnly: cpuOnly)
        let alias = "mason-" + UUID().uuidString.prefix(8).lowercased()
        let folder = DataHome.url.appendingPathComponent("model-servers")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        pruneLogs(in: folder, keep: 9)  // the newest ten, this one included; running servers' logs stay
        let log = folder.appendingPathComponent(alias + ".log")
        _ = FileManager.default.createFile(atPath: log.path, contents: nil)
        let process = Process()
        // The server runs under a small watcher shell. The watcher stops it within half a second when the run file is
        // removed (a normal stop) or when the app or command line that owns it goes away for any reason, including a
        // crash. It uses SIGKILL because a child can inherit a signal mask that blocks the polite signals.
        let runFile = folder.appendingPathComponent(alias + ".run")
        _ = FileManager.default.createFile(atPath: runFile.path, contents: nil)
        let watcher = ModelServer.watcher
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        var arguments = ["-c", watcher, "mason-model", runFile.path, log.path, runtime, "-m", model.path, "--host", "127.0.0.1", "--port", String(port), "--alias", alias, "-c", String(tokens), "--jinja", "-ngl", cpuOnly ? "0" : cache.layers > 0 ? String(cache.layers) : "999"]
        arguments += cache.arguments
        arguments += serverThinkingArguments(thinking)
        arguments += batchArguments(cpuOnly: cpuOnly)
        // A started model with a projector reads pictures (run-fixes.md §4).
        if model.role == .vision, let projector = model.projector { arguments += ["--mmproj", projector.path] }
        process.arguments = arguments
        // The watcher appends the server's output to the log itself.
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice; process.standardInput = FileHandle.nullDevice
        do { try process.run() } catch { throw MasonError("llama-server could not start: \(error.localizedDescription)") }
        stage(.load)
        let server = ModelServer(model: model, endpoint: ModelEndpoint(url: "http://127.0.0.1:\(port)/", model: alias), context: tokens, log: log, runFile: runFile, process: process)
        let managed = LlamaRuntime.isManaged(runtime), stoppedWord = "llama-server stopped"
        do {
            // Readiness is asked every 75 ms, so a loaded model is in use at once; the log's last line (the load
            // percent) is read only about every 0.75 s, and the whole tail only when the server stopped.
            var ticks = 0
            try await ModelReadiness.wait(server.endpoint, deadline: Date().addingTimeInterval(300), interval: ModelReadiness.pollInterval,
                                          stopped: { process.isRunning ? nil : stoppedWord },
                                          stage: stage, tick: { ticks += 1; if ticks % 10 == 1 { progress(lastLines(of: log, count: 1)) } })
        } catch is CancellationError {
            server.stop()
            throw CancellationError()
        } catch {
            server.stop()
            if !process.isRunning || (error as? MasonError)?.description == stoppedWord {
                // Give the watcher a moment to write the server's last words, then say why it stopped.
                try? await Task.sleep(nanoseconds: 300_000_000)
                throw ModelReadiness.failure(log: lastLines(of: log, count: 60), managed: managed,
                                             neededBytes: cpuOnly ? nil : MemoryFit.neededBytes(weights: model.bytes), freeBytes: cpuOnly ? nil : MemoryFit.budgetBytes)
            }
            if (error as? MasonError)?.description == ModelReadiness.timedOut { throw MasonError("\(model.name) did not get ready in five minutes. Log: \(log.path)") }
            throw error
        }
        stage(.ready)
        return server
    }

    /// Prompt batches (docs/design/harness-speed.md §4): 2,048 tokens a batch, 1,024 a micro-batch on the GPU and 512 on
    /// the CPU, so a long prompt is read in large steps; and --cache-reuse 256, so a prompt that differs only in a moved
    /// chunk reuses the server's cache. The memory estimate counts the larger compute buffer (ModelMemory.batchBytes).
    public static func batchArguments(cpuOnly: Bool) -> [String] {
        ["-b", "2048", "-ub", String(microBatch(cpuOnly: cpuOnly)), "--cache-reuse", "256"]
    }
    public static func microBatch(cpuOnly: Bool) -> Int { cpuOnly ? 512 : 1024 }

    /// The llama-server arguments for a thinking mode. Off gives the model no thinking budget. On and On for planning
    /// only leave thinking available; planning only turns it off per request on tool-call steps (ModelThinking.apply).
    static func serverThinkingArguments(_ thinking: ModelThinking) -> [String] {
        thinking == .off ? ["--reasoning-budget", "0"] : []
    }

    /// Serves a folder of Transformers weights with the Python program that ships with Mason. Loading large weights can
    /// take minutes, so this waits up to fifteen.
    static func startTransformers(_ model: LocalModel, context: Int?, cpuOnly: Bool, stage: @escaping (ModelStartStage) -> Void, progress: @escaping (String) -> Void) async throws -> ModelServer {
        guard let script = TransformersRuntime.scriptFolder() else { throw MasonError("The Transformers server that ships with Mason was not found.") }
        guard let python = TransformersRuntime.python() else { throw MasonError("No python3 was found. Install Python with PyTorch and Transformers, or choose one with /models python PATH.") }
        guard let port = await freePort() else { throw MasonError("Ports 18310–18329 on this computer are all in use.") }
        let alias = "mason-" + UUID().uuidString.prefix(8).lowercased()
        let folder = DataHome.url.appendingPathComponent("model-servers")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        pruneLogs(in: folder, keep: 9)  // the newest ten, this one included; running servers' logs stay
        let log = folder.appendingPathComponent(alias + ".log"), manifest = folder.appendingPathComponent(alias + ".json"), runFile = folder.appendingPathComponent(alias + ".run")
        _ = FileManager.default.createFile(atPath: log.path, contents: nil)
        _ = FileManager.default.createFile(atPath: runFile.path, contents: nil)
        let watcher = ModelServer.watcher
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = ["-c", watcher, "mason-model", runFile.path, log.path] + TransformersRuntime.command(model, python: python, script: script, alias: alias, device: TransformersRuntime.device(cpuOnly: cpuOnly), port: port, context: context ?? 8192, manifest: manifest)
        // The watcher appends the server's output to the log itself.
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice; process.standardInput = FileHandle.nullDevice
        do { try process.run() } catch { throw MasonError("Python could not start: \(error.localizedDescription)") }
        stage(.load)
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:\(port)/", model: alias)
        let deadline = Date().addingTimeInterval(900)
        while Date() < deadline {
            if Task.isCancelled { try? FileManager.default.removeItem(at: runFile); throw CancellationError() }
            let status = TransformersRuntime.status(manifest)
            guard process.isRunning, !status.failed else {
                try? FileManager.default.removeItem(at: runFile)
                throw MasonError(status.text.isEmpty ? "Python stopped while loading \(model.name). " + lastLines(of: log) : status.text)
            }
            if let listed = await OpenAIClient.models(at: endpoint.url, timeout: 1), listed.contains(alias) {
                // Listed: now /health and a first real reply, in the time that is left.
                do {
                    try await ModelReadiness.wait(endpoint, deadline: deadline, listed: true, interval: 0.7,
                                                  stopped: { process.isRunning ? nil : "Python stopped while loading \(model.name). " + lastLines(of: log) },
                                                  stage: stage, tick: { progress(TransformersRuntime.status(manifest).text) })
                } catch {
                    try? FileManager.default.removeItem(at: runFile)
                    throw error
                }
                return ModelServer(model: model, endpoint: endpoint, context: status.context ?? context ?? 8192, log: log, runFile: runFile, process: process)
            }
            progress(status.text)
            try? await Task.sleep(nanoseconds: 700_000_000)
        }
        try? FileManager.default.removeItem(at: runFile)
        throw MasonError("\(model.name) did not finish loading in fifteen minutes. Log: \(log.path)")
    }

    static func lastLines(of log: URL, count: Int = 4) -> String {
        guard let data = try? Data(contentsOf: log) else { return "" }
        return String(decoding: data.suffix(4000), as: UTF8.self).split(separator: "\n").suffix(count).joined(separator: " · ")
    }
}

/// Local OpenAI-compatible servers that are already running: llama.cpp, LM Studio, Ollama and Mason's own.
public enum LocalServers {
    public static let ports: [(name: String, port: Int)] = [("llama.cpp", 8080), ("LM Studio", 1234), ("Ollama", 11434)] + (18310..<18320).map { ("Mason", $0) }

    public static func detect() async -> [(name: String, endpoint: ModelEndpoint)] {
        await withTaskGroup(of: [(Int, String, ModelEndpoint)].self) { group in
            for (index, server) in ports.enumerated() {
                group.addTask {
                    let url = "http://127.0.0.1:\(server.port)/"
                    // A closed port is skipped before any HTTP request.
                    guard PortCheck.listening(server.port) else { return [] }
                    return (await OpenAIClient.models(at: url, timeout: 0.8) ?? []).prefix(8).map { (index, server.name, ModelEndpoint(url: url, model: $0)) }
                }
            }
            var all: [(Int, String, ModelEndpoint)] = []
            for await found in group { all += found }
            return all.sorted { $0.0 < $1.0 }.map { ($0.1, $0.2) }
        }
    }
}

/// What the app and command line remember between launches.
public struct Preferences: Codable {
    public var lastEndpoint: ModelEndpoint?
    public var lastModelPath: String?
    public var lastContext: Int?
    /// True when the model used last ran on the CPU only.
    public var lastCpuOnly: Bool?
    public var lastCache: CachePlan?
    public struct Setup: Codable {
        public let context: Int
        public let cpu: Bool
        public let cache: CachePlan?
        public init(context: Int, cpu: Bool, cache: CachePlan? = nil) { self.context = context; self.cpu = cpu; self.cache = cache }
    }
    public var modelSetups: [String: Setup]?
    public mutating func remember(_ path: String, context: Int, cpu: Bool, cache: CachePlan? = nil) {
        if modelSetups == nil { modelSetups = [:] }
        modelSetups?[path] = Setup(context: context, cpu: cpu, cache: cache)
    }
    /// The Python that serves Transformers models, when the user chose one.
    public var python: String?
    /// The llama-server the user chose over Mason's own (`/models runtime PATH`, or Choose on the Models page).
    public var llamaServer: String?
    /// The steps a request may take before it pauses, 1–500; nil is no limit (harness-like-codex-claude.md §1). A 200
    /// saved before stepLimitChosen existed was the old default, not the user's choice, and reads as no limit.
    public var stepLimit: Int?
    /// True once the user chose the step limit in this version, so a chosen 200 is kept.
    public var stepLimitChosen: Bool?
    /// The minutes a request may run before it pauses, saved as timeLimitMinutes; absent or 0 is no limit (docs/design/agent-loop.md §8).
    public var timeLimitMinutes: Int?

    static var file: URL { DataHome.url.appendingPathComponent("preferences.json") }
    public static func load() -> Preferences {
        (try? JSONDecoder().decode(Preferences.self, from: Data(contentsOf: file))) ?? Preferences()
    }
    public func save() {
        try? FileManager.default.createDirectory(at: DataHome.url, withIntermediateDirectories: true)
        try? JSONEncoder().encode(self).write(to: Preferences.file, options: .atomic)
    }
}
