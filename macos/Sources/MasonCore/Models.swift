import Foundation
#if os(macOS)
import Darwin
#endif
#if canImport(Metal)
import Metal
// A command line tool gets a default Metal device only when CoreGraphics is linked.
import CoreGraphics
#endif
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// Models on this computer: the files, the llama.cpp runtime that runs them, and a server process for one of them.

public struct LocalModel: Equatable, Identifiable, Codable {
    public enum Role: String { case coding, vision, projector, draft, embeddings, reranker, other }
    public static let draftExplanation = "This draft model needs a matching main model for speculative decoding. Mason can't run it on its own."
    private let requiresTargetModel: Bool
    private let notChat: Bool
    /// Why a file that was cut off, or has parts missing, can't be loaded; nil for a whole one.
    public let incomplete: String?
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
    /// The picture reader (mmproj) that was here with it at the last scan, and its size; nil when none was.
    public var reader: String?
    public var readerBytes: Int64?
    /// What the model takes on the disk: its own file and the picture reader that goes with it. Every page shows this as its size.
    public var onDisk: Int64 { bytes + (readerBytes ?? 0) }
    /// What several take together. Builds of one model share a picture reader, which counts once.
    public static func together(_ models: [LocalModel]) -> Int64 {
        var all: Int64 = 0, readers = Set<String>()
        for model in models {
            all += model.bytes
            if let reader = model.reader, readers.insert(reader).inserted { all += model.readerBytes ?? 0 }
        }
        return all
    }
    public init(name: String, path: String, bytes: Int64, source: String, transformers: Bool = false) {
        self.name = name; self.path = path; self.bytes = bytes; self.source = source; self.transformers = transformers
        let header = transformers ? nil : ModelMemory.ggufProfile(at: path)
        requiresTargetModel = header?.requiresTargetModel == true
        incomplete = transformers ? nil : GgufFile.incomplete(path)
        // A header that names another kind of network, or a file too small to hold any weights.
        notChat = header?.notChat == true || (!transformers && bytes > 0 && bytes <= 1_000_000)
    }

    public var role: Role {
        if transformers { return .coding }
        if requiresTargetModel { return .draft }
        if let role = Self.nonChatRole(name) { return role }
        if notChat { return .other }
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
        if transformers { return "Transformers weights · runs through Python with PyTorch" }
        if let incomplete { return incomplete }
        switch role {
        case .coding: return "Runs in llama.cpp as a chat model"
        case .vision: return "Runs in llama.cpp and reads \(projector.map { ModelMemory.companion($0).vision } == false ? "audio" : "images") with its companion file"
        case .projector: return "Vision companion file · loaded with the chat model beside it"
        case .draft: return Self.draftExplanation
        case .embeddings: return "Turns text into numbers for search. It can't chat or write code, so Mason doesn't run it."
        case .reranker: return "Sorts search results. It can't chat or write code, so Mason doesn't run it."
        case .other: return "This file isn't a chat model, so Mason can't run it."
        }
    }
    /// Why Mason can't run this file by itself; nil for a model it can.
    public var cannotRun: String? {
        if startable { return nil }
        return incomplete ?? (role == .projector ? "Lets the model beside it read images. Mason loads it with that model." : verdict)
    }
    /// The name without its quantisation, which is shown beside it.
    public var displayName: String {
        guard !quantization.isEmpty, let range = name.range(of: quantization, options: [.caseInsensitive, .backwards]) else { return name }
        let trimmed = (name[..<range.lowerBound] + name[range.upperBound...].drop { "-_. ".contains($0) }).trimmingCharacters(in: CharacterSet(charactersIn: "-_. "))
        return trimmed.isEmpty ? name : trimmed
    }
    public var startable: Bool { incomplete == nil && (role == .coding || role == .vision) }
    public var size: String { ByteText.size(onDisk) }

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
    /// The room left on the disk a folder is on, or nil when it can't be read.
    public static func freeSpace(_ folder: URL) -> Int64? {
        var place = folder
        while !FileManager.default.fileExists(atPath: place.path), place.path != "/" { place.deleteLastPathComponent() }
        return ((try? FileManager.default.attributesOfFileSystem(forPath: place.path))?[.systemFreeSize] as? NSNumber)?.int64Value
    }

    public static var downloadFolder: URL {
        LibraryPlaces.load().downloadFolder
    }

    /// Where models usually are, for the switch on Files.
    public static let usualPlaces = "Hugging Face, LM Studio, Ollama, llama.cpp, Unsloth, ComfyUI"

    /// Mason's own downloads, the usual places when they are switched on, then the folders the user added.
    public static func commonFolders() -> [(name: String, url: URL)] {
        let home = URL(fileURLWithPath: NSHomeDirectory())
        var folders: [(String, URL)] = [
            ("Mason downloads", downloadFolder),
            ("Hugging Face cache", home.appendingPathComponent(".cache/huggingface/hub")),
            ("LM Studio", home.appendingPathComponent(".lmstudio/models")),
            ("LM Studio", home.appendingPathComponent(".cache/lm-studio/models")),
            ("llama.cpp cache", home.appendingPathComponent("Library/Caches/llama.cpp")),
            ("llama.cpp cache", home.appendingPathComponent(".cache/llama.cpp")),
            ("Ollama", ProcessInfo.processInfo.environment["OLLAMA_MODELS"].map { URL(fileURLWithPath: $0) } ?? home.appendingPathComponent(".ollama/models")),
            ("Unsloth", home.appendingPathComponent(".unsloth/models")),
            ("Unsloth", home.appendingPathComponent(".unsloth/studio/models")),
            ("ComfyUI", home.appendingPathComponent("ComfyUI/models")),
            ("ComfyUI", home.appendingPathComponent("Documents/ComfyUI/models")),
            ("Models folder", home.appendingPathComponent("models")),
        ]
        if let cache = ProcessInfo.processInfo.environment["HF_HOME"] { folders.append(("Hugging Face cache", URL(fileURLWithPath: cache).appendingPathComponent("hub"))) }
        // Folders and drives the user added, named by their folder.
        let places = LibraryPlaces.load()
        if !places.includeCommon { folders.removeSubrange(1...) }
        for old in places.previousDownloads { folders.append(("Previous downloads", URL(fileURLWithPath: old))) }
        for added in places.folders { folders.append((URL(fileURLWithPath: added).lastPathComponent, URL(fileURLWithPath: added))) }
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
        if made.transformers || GgufFile.settled(made.path) { scanLock.lock(); scanned[key] = made; scanLock.unlock() }
        return made
    }
    static func fileKey(_ path: String, _ attributes: [FileAttributeKey: Any]?) -> String {
        "\(path)|\((attributes?[.size] as? NSNumber)?.int64Value ?? -1)|\((attributes?[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0)"
    }

    /// The same for a model in several parts, so one that arrives later is seen.
    static func partsKey(_ file: URL) -> String {
        ModelMemory.parts(of: file).map { part in
            fileKey(part.path, try? FileManager.default.attributesOfItem(atPath: part.resolvingSymlinksInPath().path))
        }.joined(separator: "|")
    }

    /// The models in the folders: one walk of each folder finds GGUF files and Transformers folders, and a file seen
    /// before with the same size and modified time is not looked at again (harness-speed.md §9).
    public static func scan(_ folders: [(name: String, url: URL)] = commonFolders(), limit: Int = 20_000) -> [LocalModel] {
        var found: [String: LocalModel] = [:]
        for (name, root) in folders where FileManager.default.fileExists(atPath: root.path) {
            // A newer version that was taking its model's place when Mason was closed does so before the files are read.
            ModelSwap.finish(in: root)
            for model in ollama(root, source: name) { found[URL(fileURLWithPath: model.path).resolvingSymlinksInPath().path] = model }
            guard let walker = FileManager.default.enumerator(at: root, includingPropertiesForKeys: [.fileSizeKey, .isRegularFileKey], options: [.skipsPackageDescendants]) else { continue }
            for case let file as URL in walker where found.count < limit {
                // A newer version on its way is no model yet.
                if file.lastPathComponent == ModelSwap.folder { walker.skipDescendants(); continue }
                if file.pathExtension.lowercased() == "gguf" {
                    // Parts 2…n of a split model belong to part 1, which is listed with the size of all its parts.
                    if file.lastPathComponent.range(of: #"-(?!00001)\d{5}-of-\d{5}\.gguf$"#, options: .regularExpression) != nil { continue }
                    // The Hugging Face cache stores files as links to blobs; follow them to the real size and identity.
                    let real = file.resolvingSymlinksInPath()
                    let attributes = try? FileManager.default.attributesOfItem(atPath: real.path)
                    guard let size = attributes?[.size] as? NSNumber, size.int64Value > 0 else { continue }
                    let model = remembered(partsKey(file) + "|" + name) {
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
        return sorted(found.values.map(withReader))
    }
}

extension ModelLibrary {
    /// The models that were on this Mac last time (docs/design/models-page.md, "The list is kept"): shown at once when
    /// Mason starts, while the folders are checked again.
    static let listFile = "model-list.json"
    /// Raise it when Mason reads something else from a file, so every file is read again.
    private static let listFormat = 2
    private struct Kept: Codable {
        var format: Int, at: Date
        /// By the name, size and time of a model's files, as `scanned`.
        var models: [String: LocalModel]
        /// The headers' figures, as ModelMemory keeps them.
        var profiles: [String: ModelMemoryProfile]
    }
    /// The homes whose list was read, so a file that didn't change since isn't opened again.
    private static var recalled: Set<String> = []

    /// The list as it was kept, for the folders that are still chosen; nil when there is none or it can't be read.
    public static func last(home: URL = DataHome.url, folders: [(name: String, url: URL)] = commonFolders()) -> (at: Date, models: [LocalModel])? {
        scanLock.lock(); recalled.insert(home.path); scanLock.unlock()
        guard let data = try? Data(contentsOf: home.appendingPathComponent(listFile)), let kept = try? JSONDecoder().decode(Kept.self, from: data), kept.format == listFormat else { return nil }
        scanLock.lock(); scanned.merge(kept.models) { known, _ in known }; scanLock.unlock()
        ModelMemory.recall(kept.profiles)
        // A folder reached through a link lists its files where the link leads, so both sides are compared there. A file in
        // the Hugging Face cache is a link itself: the folder it stands in counts, not where it leads.
        func place(_ url: URL) -> String { url.resolvingSymlinksInPath().path + "/" }
        let roots = folders.map { place($0.url) }
        let here = kept.models.values.filter { model in
            let file = URL(fileURLWithPath: model.path), own = place(file), above = place(file.deletingLastPathComponent())
            return roots.contains { above.hasPrefix($0) || model.transformers && own.hasPrefix($0) }
        }
        return (kept.at, sorted(Discover.distinct(here) { $0.path }))
    }
    /// Checks the folders and keeps the list. A file that didn't change since the last check isn't opened again.
    public static func look(home: URL = DataHome.url, folders: [(name: String, url: URL)] = commonFolders()) -> [LocalModel] {
        scanLock.lock(); let read = recalled.contains(home.path); scanLock.unlock()
        if !read { _ = last(home: home, folders: folders) }
        let found = scan(folders), here = Dictionary(found.map { ($0.path, $0) }, uniquingKeysWith: { first, _ in first })
        scanLock.lock(); let models = scanned.filter { here[$0.value.path] == $0.value }; scanLock.unlock()
        let kept = Kept(format: listFormat, at: Date(), models: models, profiles: ModelMemory.remembered(found))
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? JSONEncoder().encode(kept) { try? data.write(to: home.appendingPathComponent(listFile), options: .atomic) }
        return found
    }
    /// The model with the picture reader that is here now. Looked for every time: it can arrive after the model, or go.
    static func withReader(_ model: LocalModel) -> LocalModel {
        var model = model
        let found = model.role == .vision ? model.projector : nil
        model.reader = found?.path; model.readerBytes = found.map { ModelMemory.size($0) }
        return model
    }

    static func sorted(_ models: [LocalModel]) -> [LocalModel] {
        models.sorted { ($0.startable ? 0 : 1, $0.name.lowercased()) < ($1.startable ? 0 : 1, $1.name.lowercased()) }
    }

    /// Ollama keeps weights as blobs without an extension and names them in manifests/HOST/OWNER/NAME/TAG.
    static func ollama(_ root: URL, source: String) -> [LocalModel] {
        let manifests = root.appendingPathComponent("manifests")
        guard FileManager.default.fileExists(atPath: manifests.path), let walker = FileManager.default.enumerator(at: manifests, includingPropertiesForKeys: [.fileSizeKey]) else { return [] }
        var models: [LocalModel] = []
        for case let file as URL in walker {
            guard let size = (try? file.resourceValues(forKeys: [.fileSizeKey]))?.fileSize, size > 0, size <= 1_048_576, let data = try? Data(contentsOf: file),
                  let layers = ((try? JSONSerialization.jsonObject(with: data)) as? [String: Any])?["layers"] as? [[String: Any]] else { continue }
            for layer in layers where layer["mediaType"] as? String == "application/vnd.ollama.image.model" {
                guard let digest = layer["digest"] as? String, digest.range(of: #"^sha256:[0-9a-f]{64}$"#, options: .regularExpression) != nil else { continue }
                let blob = root.appendingPathComponent("blobs").appendingPathComponent(digest.replacingOccurrences(of: ":", with: "-"))
                let attributes = try? FileManager.default.attributesOfItem(atPath: blob.resolvingSymlinksInPath().path)
                guard let bytes = (attributes?[.size] as? NSNumber)?.int64Value, bytes > 0 else { continue }
                let name = file.deletingLastPathComponent().lastPathComponent + ":" + file.lastPathComponent
                if let model = remembered(fileKey(blob.path, attributes) + "|" + name, {
                    var made = LocalModel(name: name, path: blob.path, bytes: bytes, source: source)
                    made.precision = ModelPrecision.of(made)
                    return made
                }) { models.append(model) }
            }
        }
        return models
    }
}

/// This Mac's memory as a model sees it, read in one place so every screen and command uses the same numbers.
public struct MacMemory: Equatable {
    public var physical: Int64
    /// The most Metal lets a model keep in this Mac's shared memory; nil without Metal.
    public var metalLimit: Int64?
    /// What macOS can hand out now; nil when that can't be read.
    public var available: Int64?
    /// The engine runs on the processor (an Intel Mac), so a model uses system memory and no graphics.
    public var processor: Bool
    public init(physical: Int64, metalLimit: Int64? = nil, available: Int64? = nil, processor: Bool = false) {
        self.physical = physical; self.metalLimit = metalLimit; self.available = available; self.processor = processor
    }

    /// What models may use with nothing else open.
    public var ceiling: Int64 { processor ? physical : MemoryFit.budget(physical: UInt64(physical), limit: metalLimit.map { UInt64($0) }, available: nil) }
    /// What models may use now.
    public var free: Int64 { min(ceiling, available ?? ceiling) }
    /// What the processor may use now, which Metal's limit doesn't hold back.
    public var systemFree: Int64 { min(physical, available ?? physical) }

    /// Reads this Mac. Tests set their own.
    public static var read: () -> MacMemory = {
        MacMemory(physical: Int64(ProcessInfo.processInfo.physicalMemory), metalLimit: MacMemory.metal,
                  available: MemoryFit.availableMemory().map { Int64(clamping: $0) }, processor: LlamaRuntime.runsOnProcessor)
    }

    /// Metal's recommendedMaxWorkingSetSize, read once. It is about three quarters of a larger Mac's memory, and follows
    /// iogpu.wired_limit_mb when the user raised that. A graphics card with its own memory doesn't count: the engine
    /// for those Macs runs on the processor.
    private static let metal: Int64? = {
        #if canImport(Metal)
        guard let device = MTLCreateSystemDefaultDevice() ?? MTLCopyAllDevices().first, device.hasUnifiedMemory, device.recommendedMaxWorkingSetSize > 0 else { return nil }
        return Int64(clamping: device.recommendedMaxWorkingSetSize)
        #else
        return nil
        #endif
    }()
}

public enum MemoryFit {
    /// Memory a model may use. Apple silicon shares memory between CPU and GPU: Metal says how much of it a model may
    /// keep, and without Metal it is 60% of physical memory.
    static func budget(physical: UInt64, limit: UInt64? = nil, available: UInt64?) -> Int64 {
        let ceiling = min(physical, limit ?? UInt64(Double(physical) * 0.6))
        return Int64(min(ceiling, available ?? ceiling))
    }

    /// The pages macOS hands out on request: free, inactive and purgeable. free_count already holds the speculative
    /// ones (vm_stat takes them off again to print them), so adding them would count them twice. Never add a separate
    /// GPU pool on Apple silicon.
    static func availableBytes(free: UInt64, inactive: UInt64, purgeable: UInt64, page: UInt64) -> UInt64 { (free + inactive + purgeable) * page }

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
        return availableBytes(free: UInt64(stats.free_count), inactive: UInt64(stats.inactive_count), purgeable: UInt64(stats.purgeable_count), page: UInt64(vm_page_size))
        #else
        return nil
        #endif
    }
    public static var budgetBytes: Int64 { MacMemory.read().free }
    /// What models may use on this Mac with nothing else open.
    public static var ceilingBytes: Int64 { MacMemory.read().ceiling }
    /// Weights plus working memory for an 8K context: about 15% of the weights plus 1.5 GiB.
    public static func neededBytes(weights: Int64) -> Int64 { Int64(bounded: Double(weights) * 1.15) + 1_610_612_736 }
    public static func fits(weights: Int64) -> Bool { neededBytes(weights: weights) <= budgetBytes }
    /// The context a Transformers folder starts with: the coding floor, or the most it holds when that is less. Its
    /// memory under Python is not estimated well enough to offer more by itself.
    public static func transformersContext(_ profile: ModelMemoryProfile) -> Int { min(ContextSizes.codingFloor(), profile.capacity) }

    /// The context a model starts with when the user chose none (docs/design/models-page.md): its best fit, as the
    /// Models page and the command line suggest. A start that runs out of memory steps down by itself (ModelServer.start).
    public static func defaultContext(_ model: LocalModel, cpuOnly: Bool = false, home: URL = DataHome.url) -> Int {
        let profile = ModelMemory.read(model)
        if model.transformers { return transformersContext(profile) }
        let record = ModelRecords.record(ModelRecords.key(file: model.path), home: home)
        let memory = MemoryReading.now()
        return ContextAdvice.recommend(profile, memory: memory, record: record).context
    }
}

/// A start that runs out of memory goes again at half the size, down to the coding floor, and says so (run-fixes.md §3).
public enum ContextStart {
    /// The smallest size a start steps down to: the measured coding floor.
    public static var floor: Int { ContextSizes.codingFloor() }

    /// The size to try after a start at `size` ran out of memory; nil at the floor.
    public static func smaller(than size: Int) -> Int? {
        let half = size / 2
        return half >= floor ? half : nil
    }

    /// True when a start failed because the runtime ran out of memory (out of memory / failed to allocate in its log).
    public static func outOfMemory(_ error: Error) -> Bool {
        ((error as? MasonError)?.description ?? "").hasPrefix("Not enough memory")
    }

    /// `Started at 64K: 128K did not fit in this Mac's memory.`
    public static func steppedDown(started: Int, failed: Int) -> String {
        "Started at \(ModelMemory.label(started)): \(ModelMemory.label(failed)) did not fit in this Mac's memory."
    }

    /// The progress line while the smaller start loads.
    public static func retrying(_ size: Int, failed: Int) -> String {
        "\(ModelMemory.label(failed)) did not fit in this Mac's memory. Starting at \(ModelMemory.label(size))…"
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
    public private(set) var cpuOnly = false
    /// Its own prediction layers guess ahead (docs/design/faster-replies.md §2).
    public private(set) var predicts = false
    /// The memory it took once it had loaded, when that could be read.
    public private(set) var measuredBytes: Int64?
    public let model: LocalModel
    public let endpoint: ModelEndpoint
    public let context: Int
    public let log: URL
    let runFile: URL
    let process: Process
    /// What the start has to say, such as `Started at 64K: 128K did not fit in this Mac's memory.`; nil when
    /// it started at the size asked for.
    public internal(set) var startNote: String?
    /// "Images are off: …" when it runs without the reader beside it, else nil.
    public internal(set) var readerNote: String?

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
    public static let watcher = "run=\"$1\"; log=\"$2\"; shift 2; cap=${MASON_LOG_CAP:-10485760}; keep=${MASON_LOG_TAIL:-1048576}; every=${MASON_LOG_EVERY:-60}; \"$@\" >> \"$log\" 2>&1 & child=$!; PATH=/usr/bin:/bin; echo $child > \"$run.pid\"; n=0; while kill -0 $PPID 2>/dev/null && kill -0 $child 2>/dev/null && [ -e \"$run\" ]; do sleep 0.5; n=$((n+1)); if [ $((n % every)) -eq 0 ] && [ $(( $(wc -c < \"$log\") )) -gt $cap ]; then tail -c $keep \"$log\" | tail -n +2 > \"$log.cut\"; { echo \"[Mason kept the newest 1 MB of this log; older lines were removed.]\"; cat \"$log.cut\"; } > \"$log\"; rm -f \"$log.cut\"; fi; done; kill -9 $child 2>/dev/null; rm -f \"$run\" \"$run.pid\"; wait $child 2>/dev/null"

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
    public func stop() {
        ModelServer.leavingLock.lock()
        if process.isRunning, !ModelServer.leaving.contains(where: { $0.process === process }) { ModelServer.leaving.append((process, use.bytes)) }
        ModelServer.leavingLock.unlock()
        ModelServer.stop(endpoint, runFile)
    }
    /// The servers told to stop that haven't ended yet, and what each of them holds.
    private static let leavingLock = NSLock()
    private static var leaving: [(process: Process, bytes: Int64)] = []
    /// What they hold together. It is free in a moment, so a model that takes their place can count on it.
    static var leavingBytes: Int64 {
        leavingLock.lock(); defer { leavingLock.unlock() }
        leaving.removeAll { !$0.process.isRunning }
        return leaving.reduce(0) { $0 + $1.bytes }
    }
    static func stop(_ endpoint: ModelEndpoint, _ runFile: URL) {
        StoppedServers.shared.add(endpoint)
        try? FileManager.default.removeItem(at: runFile)
    }
    /// True for a server this program told to stop, which may answer for a moment longer.
    public static func isStopping(_ endpoint: ModelEndpoint) -> Bool { StoppedServers.shared.contains(endpoint) }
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

    /// How long a load may take: five minutes, and one more for every 5 GiB, so a large model on a slow disk gets there.
    static func loadLimit(_ bytes: Int64) -> TimeInterval { 60 * (5 + (Double(max(0, bytes)) / (5 * ModelMemory.gib)).rounded(.up)) }

    /// Starts the model and waits until it has answered a real reply, up to `loadLimit` (fifteen minutes for Transformers).
    /// Progress carries the last log line while it loads. `stage` reports inspect (the file, its architecture against
    /// the runtime, a port), load (the runtime is reading the weights), check (listed and /health ok), warm up (the
    /// first reply) and ready. Any failure stops the server it started; cancelling stops it at once.
    /// Thinking is always available: each session says with its requests how much it wants (ThinkingLevel).
    public static func start(_ model: LocalModel, runtime: String, context: Int? = nil, cpuOnly: Bool = false, cache requested: CachePlan = CachePlan(), stage: @escaping (ModelStartStage) -> Void = { _ in },
                             progress: @escaping (String) -> Void) async throws -> ModelServer {
        // The engine is asked what it knows beside the other questions, so it takes no time of its own.
        async let asked = EngineOptions.ask(model.transformers ? "" : runtime)
        let key = ModelRecords.key(file: model.path)
        var size = context ?? MemoryFit.defaultContext(model, cpuOnly: cpuOnly)
        // On an Intel Mac every model runs on the processor, which keeps the conversation at full accuracy. Nobody placed
        // it there by hand, so the server doesn't say so.
        let processor = MacMemory.read().processor, cpuOnly = cpuOnly && !processor
        let cache = cpuOnly || processor || model.transformers ? CachePlan() : requested
        if cache != CachePlan() && !cache.valid(ModelMemory.read(model).blocks) { throw MasonError("Invalid KV cache or GPU layer count.") }
        let history = FitObservation.file(model, runtime: runtime, cpu: cpuOnly, cache: cache)
        // The size that last ran out of memory, for the words when a smaller one started (run-fixes.md §3).
        var didNotFit: Int?
        // A model whose reader this llama.cpp can't use still runs, without images. One found out before isn't tried again.
        let reader = !model.transformers && model.role == .vision ? model.projector : nil
        func off(_ tooNew: Bool) -> String { ReaderWords.off(tooNew: tooNew, sees: reader.map(ModelMemory.companion)?.vision ?? true) }
        var readerNote = reader != nil && RuntimeCheck.lacks(runtime: runtime).contains(model.path) ? off(true) : nil
        // Guessing ahead only makes replies sooner, so a start that fails goes again without it before anything else changes.
        let engine = await asked
        var conversation = engine.guessAhead, unusable = false, ahead = engine.predicts && !RuntimeCheck.unpredicted(runtime: runtime).contains(model.path)
        while true {
            var predicts = false, more: [String] = []
            if !model.transformers {
                let profile = planned(model, runtime: runtime, tokens: size, processor: cpuOnly || processor, cache: cache, reader: reader != nil && readerNote == nil, ahead: ahead)
                predicts = profile.predicts
                more = EngineOptions.guessing(conversation: conversation, layers: predicts)
                if SavedPrompts.limited(engine) { more += SavedPrompts.arguments(beside: needed(profile, tokens: size)) }
            }
            do {
                let server = try await startServer(model, runtime: runtime, context: model.transformers ? context : size, cpuOnly: cpuOnly, cache: cache, reader: readerNote == nil ? reader : nil, more: more, stage: stage, progress: progress)
                server.cache = cache; server.cpuOnly = cpuOnly; server.readerNote = readerNote; server.predicts = predicts
                // Only now is it known that the prediction layers were the reason.
                if unusable { RuntimeCheck.saveUnpredicted(model.path, runtime: runtime) }
                // It has answered, so the builds this one replaces can go (docs/design/review-fixes.md §21).
                if !model.transformers { Task.detached(priority: .background) { LlamaBuilds.pruneOlder(than: runtime) } }
                // Every start goes on the model's record, and what the server declares about the model is read once now.
                ModelKeys.register(server.endpoint, file: model.path)
                // On a Mac the CPU and GPU share memory, so the server's own footprint after loading is what it took.
                let measured = measuredGiB(pidFile: server.pidFile, measure: measureBytes)
                server.measuredBytes = measured.map { Int64(bounded: $0 * ModelMemory.gib) }
                // A size is judged by what the model takes without its prediction layers.
                FitObservation.save(history, tokens: server.context, gib: predicts ? nil : measured)
                ModelRecords.recordStart(key: key, name: model.name, context: server.context, memoryGiB: readerNote == nil ? measured : nil)  // what it took without its reader isn't what it takes
                if var declared = await ModelAbilities.fromServer(server.endpoint) {
                    // Where the server doesn't say whether the model thinks, its file does.
                    if declared.thinks == nil { declared.reasoning = ModelAbilities.fromFile(model).thinks }
                    ModelAbilities.remember(declared, key: key)
                }
                if let didNotFit { server.startNote = ContextStart.steppedDown(started: server.context, failed: didNotFit) }
                return server
            } catch is CancellationError {
                throw CancellationError()
            } catch let failed as ReaderFailed {
                if failed.tooNew { RuntimeCheck.saveLack(model.path, runtime: runtime) }
                readerNote = off(failed.tooNew)
                progress(readerNote!)
            } catch {
                let reason = (error as? LoadFailed)?.reason ?? error, memory = ContextStart.outOfMemory(reason)
                // Nothing is known to be wrong but the guessing: that goes first, and the try is not held against the model.
                if error is LoadFailed, predicts || (conversation && !memory) {
                    if predicts { ahead = false; unusable = !memory } else { conversation = false; unusable = false }
                    continue
                }
                ModelRecords.recordStart(key: key, name: model.name, context: size, error: (reason as? MasonError)?.description ?? reason.localizedDescription)
                // Out of memory at this size: the failure is recorded, and the start goes again at half the size, down to the coding floor.
                guard !model.transformers, memory, let smaller = ContextStart.smaller(than: size) else { throw reason }
                didNotFit = size
                size = smaller
                progress(ContextStart.retrying(smaller, failed: didNotFit!))
            }
        }
    }

    static func startServer(_ model: LocalModel, runtime: String, context: Int?, cpuOnly: Bool, cache: CachePlan = CachePlan(), reader: URL? = nil, more: [String] = [], stage: @escaping (ModelStartStage) -> Void,
                            progress: @escaping (String) -> Void) async throws -> ModelServer {
        if let incomplete = model.incomplete { throw MasonError(incomplete) }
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
        let processor = cpuOnly || MacMemory.read().processor
        // A started model with a companion file reads pictures or sound (run-fixes.md §4).
        var arguments = ["-c", watcher, "mason-model", runFile.path, log.path, runtime]
        arguments += engineArguments(model.path, port: port, alias: alias, tokens: tokens, processor: processor, cache: cache, projector: reader) + more
        process.arguments = arguments
        OwnPrograms.ready(process, from: await LoginPath.shared.readyEnvironment())
        // The watcher appends the server's output to the log itself.
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice; process.standardInput = FileHandle.nullDevice
        do { try process.run() } catch { throw MasonError("llama-server could not start: \(error.localizedDescription)") }
        stage(.load)
        let server = ModelServer(model: model, endpoint: ModelEndpoint(url: "http://127.0.0.1:\(port)/", model: alias), context: tokens, log: log, runFile: runFile, process: process)
        let managed = LlamaRuntime.isManaged(runtime), stoppedWord = "llama-server stopped", unknownReader = "llama.cpp doesn't know this reader"
        do {
            // Readiness is asked every 75 ms, so a loaded model is in use at once; the log's last line (the load
            // percent) is read only about every 0.75 s, and the whole tail only when the server stopped.
            var ticks = 0, looks = 0
            try await ModelReadiness.wait(server.endpoint, deadline: Date().addingTimeInterval(loadLimit(model.bytes)), interval: ModelReadiness.pollInterval,
                                          stopped: {
                                              guard process.isRunning else { return stoppedWord }
                                              // It would read all the weights before it stopped.
                                              looks += 1
                                              return reader != nil && looks % 4 == 0 && ReaderWords.unknown(in: lastLines(of: log, count: 60)) ? unknownReader : nil
                                          },
                                          stage: stage, tick: { ticks += 1; if ticks % 10 == 1 { progress(lastLines(of: log, count: 1)) } })
        } catch is CancellationError {
            server.stop()
            throw CancellationError()
        } catch {
            server.stop()
            if (error as? MasonError)?.description == unknownReader { throw ReaderFailed(tooNew: true) }
            if !process.isRunning || (error as? MasonError)?.description == stoppedWord {
                // Give the watcher a moment to write the server's last words, then say why it stopped.
                try? await Task.sleep(nanoseconds: 300_000_000)
                let said = lastLines(of: log, count: 60)
                if reader != nil, ReaderWords.failed(in: said) { throw ReaderFailed(tooNew: ReaderWords.unknown(in: said)) }
                // The same need and the same free memory as the Models page shows.
                let need = ModelMemory.assess(cache.configured(ModelMemory.read(model, runtime: runtime)), memory: nil, context: tokens).lowGiB.map { Int64(bounded: $0 * ModelMemory.gib) }
                let reason = ModelReadiness.failure(log: said, managed: managed,
                                                    neededBytes: cpuOnly ? nil : need ?? MemoryFit.neededBytes(weights: model.bytes), freeBytes: cpuOnly ? nil : MemoryFit.budgetBytes)
                if reason is RuntimeTooOld { throw reason }
                throw LoadFailed(reason: reason)
            }
            if (error as? MasonError)?.description == ModelReadiness.timedOut { throw MasonError("\(model.name) did not get ready in \(Int(loadLimit(model.bytes) / 60)) minutes. Log: \(log.path)") }
            throw LoadFailed(reason: error)
        }
        stage(.ready)
        return server
    }

    /// What is free for a model now. A server that was told to stop holds its part only for a moment.
    static func room(processor: Bool) -> MemoryReading {
        let mac = MacMemory.read(), leaving = leavingBytes
        let free = processor ? min(mac.physical, mac.systemFree + leaving) : min(mac.ceiling, mac.free + leaving)
        return MemoryReading(freeBytes: Double(free), totalBytes: Double(mac.physical), label: processor ? MemoryReading.system : MemoryReading.shared, processor: processor)
    }
    /// The model as a start loads it: with its own prediction layers when there is room for them now, and the engine has no
    /// trouble with them (`ahead`).
    static func planned(_ model: LocalModel, runtime: String, tokens: Int, processor: Bool, cache: CachePlan, reader: Bool, ahead: Bool = false) -> ModelMemoryProfile {
        var profile = ModelMemory.read(model, runtime: runtime)
        if !reader { profile = profile.withoutProjector }
        profile = processor ? profile.onProcessor : cache.configured(profile)
        return ahead ? profile.predicting(in: room(processor: processor), context: tokens) : profile
    }
    /// All a start takes of this Mac's memory, as the Models page counts it. Of a file Mason can't estimate it is the rough
    /// estimate from its size; nil when the file says nothing.
    static func needed(_ profile: ModelMemoryProfile, tokens: Int) -> Int64? {
        if let low = ModelMemory.assess(profile, memory: nil, context: tokens).lowGiB { return Int64(bounded: low * ModelMemory.gib) }
        guard profile.weightBytes > 0 else { return nil }
        return PickSizing.needed(weights: Int64(bounded: profile.weightBytes), context: tokens)
    }

    /// llama-server's arguments for a model.
    static func engineArguments(_ path: String, port: Int, alias: String, tokens: Int, processor: Bool, cache: CachePlan = CachePlan(), projector: URL? = nil) -> [String] {
        ["-m", path, "--host", "127.0.0.1", "--port", String(port), "--alias", alias, "-c", String(tokens), "--parallel", "1", "--jinja"]
            + placement(processor: processor, layers: cache.layers) + cache.arguments + batchArguments(cpuOnly: processor)
            + (projector.map { ["--mmproj", $0.path] } ?? [])
    }
    /// Where the model goes: every layer on the graphics, the number placed by hand, or all of it on the processor, where
    /// the engine is told to leave the graphics alone.
    static func placement(processor: Bool, layers: Int) -> [String] {
        processor ? ["-ngl", "0", "--device", "none"] : ["-ngl", layers > 0 ? String(layers) : "999"]
    }

    /// Prompt batches (docs/design/harness-speed.md §4): 2,048 tokens a batch, 1,024 a micro-batch on the GPU and 512 on
    /// the CPU, so a long prompt is read in large steps; and --cache-reuse 256, so a prompt that differs only in a moved
    /// chunk reuses the server's cache. The memory estimate counts the larger compute buffer (ModelMemory.batchBytes).
    public static func batchArguments(cpuOnly: Bool) -> [String] {
        ["-b", "2048", "-ub", String(microBatch(cpuOnly: cpuOnly)), "--cache-reuse", "256"]
    }
    public static func microBatch(cpuOnly: Bool) -> Int { cpuOnly ? 512 : 1024 }

    /// Serves a folder of Transformers weights with the Python program that ships with Mason. Loading large weights can
    /// take minutes, so this waits up to fifteen.
    static func startTransformers(_ model: LocalModel, context: Int?, cpuOnly: Bool, stage: @escaping (ModelStartStage) -> Void, progress: @escaping (String) -> Void) async throws -> ModelServer {
        guard let script = TransformersRuntime.scriptFolder() else { throw MasonError("The Transformers server that ships with Mason was not found.") }
        guard let python = TransformersRuntime.python() else { throw MasonError("No python3 was found. Install Python with PyTorch and Transformers, or choose one with /models python PATH.") }
        guard let port = await freePort() else { throw MasonError("Ports 18310–18329 on this computer are all in use.") }
        let tokens = context ?? MemoryFit.defaultContext(model, cpuOnly: cpuOnly)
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
        process.arguments = ["-c", watcher, "mason-model", runFile.path, log.path] + TransformersRuntime.command(model, python: python, script: script, alias: alias, device: TransformersRuntime.device(cpuOnly: cpuOnly), port: port, context: tokens, manifest: manifest)
        OwnPrograms.ready(process, from: await LoginPath.shared.readyEnvironment())
        // The watcher appends the server's output to the log itself.
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice; process.standardInput = FileHandle.nullDevice
        do { try process.run() } catch { throw MasonError("Python could not start: \(error.localizedDescription)") }
        stage(.load)
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:\(port)/", model: alias)
        let deadline = Date().addingTimeInterval(900)
        while Date() < deadline {
            if Task.isCancelled { stop(endpoint, runFile); throw CancellationError() }
            let status = TransformersRuntime.status(manifest)
            guard process.isRunning, !status.failed else {
                stop(endpoint, runFile)
                throw MasonError(status.text.isEmpty ? "Python stopped while loading \(model.name). " + lastLines(of: log) : status.text)
            }
            if let listed = await OpenAIClient.models(at: endpoint.url, timeout: 1), listed.contains(alias) {
                // Listed: now /health and a first real reply, in the time that is left.
                do {
                    try await ModelReadiness.wait(endpoint, deadline: deadline, listed: true, interval: 0.7,
                                                  stopped: { process.isRunning ? nil : "Python stopped while loading \(model.name). " + lastLines(of: log) },
                                                  stage: stage, tick: { progress(TransformersRuntime.status(manifest).text) })
                } catch {
                    stop(endpoint, runFile)
                    throw error
                }
                return ModelServer(model: model, endpoint: endpoint, context: status.context ?? tokens, log: log, runFile: runFile, process: process)
            }
            progress(status.text)
            try? await Task.sleep(nanoseconds: 700_000_000)
        }
        stop(endpoint, runFile)
        throw MasonError("\(model.name) did not finish loading in fifteen minutes. Log: \(log.path)")
    }

    static func lastLines(of log: URL, count: Int = 4) -> String {
        guard let data = try? Data(contentsOf: log) else { return "" }
        return String(decoding: data.suffix(4000), as: UTF8.self).split(separator: "\n").suffix(count).joined(separator: " · ")
    }
}

/// Local OpenAI-compatible servers that are already running: llama.cpp, LM Studio, Ollama and Mason's own.
public enum LocalServers {
    public static let ports: [(name: String, port: Int)] = [("llama.cpp", 8080), ("LM Studio", 1234), ("Ollama", 11434)] + ModelServer.ports.map { ("Mason", $0) }

    public static func detect() async -> [(name: String, endpoint: ModelEndpoint)] {
        await withTaskGroup(of: [(Int, String, ModelEndpoint)].self) { group in
            for (index, server) in ports.enumerated() {
                group.addTask {
                    let url = "http://127.0.0.1:\(server.port)/"
                    // A closed port is skipped before any HTTP request.
                    guard PortCheck.listening(server.port) else { return [] }
                    return (await OpenAIClient.models(at: url, timeout: 1) ?? []).map { (index, server.name, ModelEndpoint(url: url, model: $0)) }
                }
            }
            var all: [(Int, String, ModelEndpoint)] = []
            for await found in group { all += found }
            return all.filter { !ModelServer.isStopping($0.2) }.sorted { $0.0 < $1.0 }.map { ($0.1, $0.2) }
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
        /// The person chose the processor. Without it a model that Mason put there is placed again the next time.
        public let byHand: Bool?
        public init(context: Int, cpu: Bool, cache: CachePlan? = nil, byHand: Bool? = nil) { self.context = context; self.cpu = cpu; self.cache = cache; self.byHand = byHand }
    }
    public var modelSetups: [String: Setup]?
    public mutating func remember(_ path: String, context: Int, cpu: Bool, cache: CachePlan? = nil, byHand: Bool = false) {
        if modelSetups == nil { modelSetups = [:] }
        modelSetups?[path] = Setup(context: context, cpu: cpu, cache: cache, byHand: byHand ? true : nil)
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
    static var saved: SavedFile<Preferences> { SavedFile(file, "The saved settings") }
    public static func load() -> Preferences { (try? saved.read()) ?? Preferences() }
    /// Why they can't be read, for where they are shown; nil when they can be.
    public static var problem: String? { saved.problem }
    /// What the user chose is refused when it can't be saved. What Mason notes for itself may go unsaved.
    public func save() throws { try Preferences.saved.write(JSONEncoder().encode(self)) }
}
