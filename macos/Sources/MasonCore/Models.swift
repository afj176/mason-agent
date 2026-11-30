import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// Models on this computer: the files, the llama.cpp runtime that runs them, and a server process for one of them.

public struct LocalModel: Equatable, Identifiable {
    public enum Role: String { case coding, vision, projector, embeddings, reranker }
    public let name: String
    public let path: String
    public let bytes: Int64
    public let source: String
    /// True for a folder of Transformers weights rather than a GGUF file.
    public let transformers: Bool
    public var id: String { path }
    public init(name: String, path: String, bytes: Int64, source: String, transformers: Bool = false) {
        self.name = name; self.path = path; self.bytes = bytes; self.source = source; self.transformers = transformers
    }

    public var role: Role {
        if transformers { return .coding }
        let lower = name.lowercased()
        if lower.hasPrefix("mmproj") || lower.contains("-mmproj") { return .projector }
        if lower.contains("rerank") { return .reranker }
        if lower.contains("embed") || lower.hasPrefix("bge-") || lower.contains("nomic-embed") { return .embeddings }
        let folder = URL(fileURLWithPath: path).deletingLastPathComponent()
        let siblings = (try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []
        return siblings.contains { $0.lowercased().hasPrefix("mmproj") && $0.hasSuffix(".gguf") } ? .vision : .coding
    }
    /// What the agent can do with this file, in plain words. Every file is listed with one of these; none are hidden.
    public var verdict: String {
        if transformers { return "Coding agent · Transformers weights · runs through Python with PyTorch" }
        switch role {
        case .coding: return "Coding agent · runs in llama.cpp as a chat model"
        case .vision: return "Coding agent · vision · runs in llama.cpp with its projector"
        case .projector: return "Vision companion file · loaded with the chat model beside it"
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

/// The steps of starting a model, as the app and command line show them.
public enum ModelStartStage: String, CaseIterable {
    case inspect, load, check, ready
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
        return folders
    }

    public static func scan(_ folders: [(name: String, url: URL)] = commonFolders(), limit: Int = 400) -> [LocalModel] {
        var found: [String: LocalModel] = [:]
        for (name, root) in folders where FileManager.default.fileExists(atPath: root.path) {
            guard let walker = FileManager.default.enumerator(at: root, includingPropertiesForKeys: [.fileSizeKey, .isRegularFileKey], options: [.skipsPackageDescendants]) else { continue }
            for case let file as URL in walker where file.pathExtension.lowercased() == "gguf" {
                // The Hugging Face cache stores files as links to blobs; follow them to the real size and identity.
                let real = file.resolvingSymlinksInPath()
                guard let size = (try? FileManager.default.attributesOfItem(atPath: real.path))?[.size] as? NSNumber, size.int64Value > 1_000_000 else { continue }
                // Parts 2…n of a split model belong to part 1, which is listed with the size of all its parts.
                if file.lastPathComponent.range(of: #"-(?!00001)\d{5}-of-\d{5}\.gguf$"#, options: .regularExpression) != nil { continue }
                let parts = ModelMemory.parts(of: file)
                let bytes = parts.count > 1 ? parts.reduce(Int64(0)) { $0 + ModelMemory.size($1) } : size.int64Value
                found[real.path] = LocalModel(name: file.deletingPathExtension().lastPathComponent, path: file.path, bytes: bytes, source: name)
                if found.count >= limit { break }
            }
            // Folders of Transformers weights: a config, a tokenizer and safetensors files.
            guard let folders = FileManager.default.enumerator(at: root, includingPropertiesForKeys: nil, options: [.skipsPackageDescendants]) else { continue }
            for case let file as URL in folders where file.lastPathComponent == "config.json" && found.count < limit {
                let folder = file.deletingLastPathComponent()
                if TransformersRuntime.isModelFolder(folder) { found[folder.resolvingSymlinksInPath().path] = TransformersRuntime.describe(folder, source: name) }
            }
        }
        return found.values.sorted { ($0.startable ? 0 : 1, $0.name.lowercased()) < ($1.startable ? 0 : 1, $1.name.lowercased()) }
    }
}

public enum MemoryFit {
    /// Memory a model may use. Apple silicon shares memory between CPU and GPU, so this is a share of physical memory.
    public static var budgetBytes: Int64 { Int64(Double(ProcessInfo.processInfo.physicalMemory) * 0.6) }
    /// Weights plus working memory for an 8K context: about 15% of the weights plus 1.5 GiB.
    public static func neededBytes(weights: Int64) -> Int64 { Int64(Double(weights) * 1.15) + 1_610_612_736 }
    public static func fits(weights: Int64) -> Bool { neededBytes(weights: weights) <= budgetBytes }
    /// The largest context, up to 32K, that leaves room: each 8K of context is counted as roughly 0.5 GiB.
    public static func context(weights: Int64) -> Int {
        let spare = budgetBytes - neededBytes(weights: weights)
        for context in [32768, 16384, 8192] where spare >= Int64(context / 8192 - 1) * 536_870_912 { return context }
        return 4096
    }
}

/// Finds or installs llama.cpp's server, which runs GGUF models.
public enum LlamaRuntime {
    public static var managedFolder: URL { DataHome.url.appendingPathComponent("runtimes/llama.cpp") }

    /// The llama.cpp build of a runtime, such as "b12716": the release folder Mason installed it in, else what it reports.
    public static func build(at path: String) -> String? {
        let managed = managedFolder.standardizedFileURL.pathComponents, parts = URL(fileURLWithPath: path).standardizedFileURL.pathComponents
        if parts.count > managed.count, Array(parts.prefix(managed.count)) == managed { return parts[managed.count] }
        let process = Process(), pipe = Pipe()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = ["--version"]
        process.standardOutput = pipe; process.standardError = pipe; process.standardInput = FileHandle.nullDevice
        guard (try? process.run()) != nil else { return nil }
        let deadline = Date().addingTimeInterval(5)
        while process.isRunning, Date() < deadline { usleep(50_000) }
        if process.isRunning { process.terminate(); return nil }
        let text = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        guard let range = text.range(of: #"version: \d+"#, options: .regularExpression) else { return nil }
        return "b" + text[range].dropFirst(9)
    }

    public static func find() -> String? {
        var candidates = ["/opt/homebrew/bin/llama-server", "/usr/local/bin/llama-server", "/usr/bin/llama-server"]
        candidates += (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map { $0 + "/llama-server" }
        // Builds Mason installed come first, newest first. Release archives have changed their inner layout over time, so look for the program by name.
        var managed: [String] = []
        for build in ((try? FileManager.default.contentsOfDirectory(at: managedFolder, includingPropertiesForKeys: nil)) ?? []).sorted(by: { $0.lastPathComponent > $1.lastPathComponent }) {
            guard let walker = FileManager.default.enumerator(at: build, includingPropertiesForKeys: nil) else { continue }
            for case let file as URL in walker where file.lastPathComponent == "llama-server" { managed.append(file.path) }
        }
        return (managed + candidates).first { FileManager.default.isExecutableFile(atPath: $0) }
    }

    /// The release asset name suffix for this computer, as published by ggml-org.
    public static var assetSuffix: String {
        #if os(macOS)
        #if arch(arm64)
        return "bin-macos-arm64.tar.gz"
        #else
        return "bin-macos-x64.tar.gz"
        #endif
        #elseif arch(arm64)
        return "bin-ubuntu-arm64.tar.gz"
        #else
        return "bin-ubuntu-x64.tar.gz"
        #endif
    }

    public struct Release { public let tag: String; public let asset: String; public let url: URL; public let size: Int64; public let sha256: String? }

    public static func latest() async throws -> Release {
        var request = URLRequest(url: URL(string: "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=5")!)
        request.setValue("MasonAgent", forHTTPHeaderField: "User-Agent")
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        let data = try await Net.data(request)
        guard let releases = try JSONSerialization.jsonObject(with: data) as? [[String: Any]] else { throw MasonError("GitHub did not return the llama.cpp releases.") }
        for release in releases {
            guard let tag = release["tag_name"] as? String else { continue }
            for asset in release["assets"] as? [[String: Any]] ?? [] {
                guard let name = asset["name"] as? String, name == "llama-\(tag)-\(assetSuffix)", let link = asset["browser_download_url"] as? String, let url = URL(string: link),
                      url.host == "github.com" else { continue }
                let digest = (asset["digest"] as? String).flatMap { $0.hasPrefix("sha256:") ? String($0.dropFirst(7)) : nil }
                return Release(tag: tag, asset: name, url: url, size: (asset["size"] as? NSNumber)?.int64Value ?? 0, sha256: digest)
            }
        }
        throw MasonError("No llama.cpp release has a build for this computer (\(assetSuffix)).")
    }

    /// Downloads the release, checks its SHA-256 when GitHub publishes one, unpacks it and returns the llama-server path.
    public static func install(_ release: Release, progress: @escaping (String) -> Void) async throws -> String {
        try FileManager.default.createDirectory(at: managedFolder, withIntermediateDirectories: true)
        let archive = managedFolder.appendingPathComponent(release.asset + ".partial")
        try? FileManager.default.removeItem(at: archive)
        defer { try? FileManager.default.removeItem(at: archive) }
        let digest = try await Downloader(allowedHosts: ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"]).download(release.url, to: archive, expectedBytes: release.size) { done, total in
            progress("Downloading \(release.asset) · \(ByteText.size(done)) of \(ByteText.size(total))")
        }
        if let expected = release.sha256, expected.lowercased() != digest { throw MasonError("SHA-256 check failed for \(release.asset). The file was discarded.") }
        let target = managedFolder.appendingPathComponent(release.tag)
        try? FileManager.default.removeItem(at: target)
        try FileManager.default.createDirectory(at: target, withIntermediateDirectories: true)
        progress("Unpacking \(release.asset)")
        let unzip = Process()
        unzip.executableURL = URL(fileURLWithPath: "/usr/bin/tar")
        unzip.arguments = ["-xzf", archive.path, "-C", target.path]
        try unzip.run(); unzip.waitUntilExit()
        guard unzip.terminationStatus == 0, let server = find(), server.hasPrefix(target.path) else {
            try? FileManager.default.removeItem(at: target)
            throw MasonError("The llama.cpp release did not unpack to a usable llama-server.")
        }
        return server
    }
}

/// One llama-server process owned by this app or command line session. It stops when `stop` is called or the owner exits.
public final class ModelServer {
    public let model: LocalModel
    public let endpoint: ModelEndpoint
    public let context: Int
    public let log: URL
    let runFile: URL
    let process: Process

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

    static func freePort() async -> Int? {
        for port in 18310..<18330 where await OpenAIClient.models(at: "http://127.0.0.1:\(port)", timeout: 0.4) == nil { return port }
        return nil
    }

    /// Starts the model and waits until the server lists it, up to five minutes. Progress carries the last log line while it loads.
    /// `stage` reports inspect (choosing a port and files), load (the runtime is reading the weights), check (loaded,
    /// waiting for the server to list the model) and ready.
    public static func start(_ model: LocalModel, runtime: String, context: Int? = nil, cpuOnly: Bool = false, stage: @escaping (ModelStartStage) -> Void = { _ in },
                             progress: @escaping (String) -> Void) async throws -> ModelServer {
        let key = ModelRecords.key(file: model.path), size = context ?? (model.transformers ? 8192 : MemoryFit.context(weights: model.bytes))
        do {
            let server = try await startServer(model, runtime: runtime, context: context, cpuOnly: cpuOnly, stage: stage, progress: progress)
            // Every start goes on the model's record, and what the server declares about the model is read once now.
            ModelKeys.register(server.endpoint, file: model.path)
            // On a Mac the CPU and GPU share memory, so the server's own footprint after loading is what it took.
            ModelRecords.recordStart(key: key, name: model.name, context: server.context, memoryGiB: measuredGiB(pidFile: server.pidFile, measure: measureBytes))
            if let declared = await ModelAbilities.fromServer(server.endpoint) { ModelAbilities.remember(declared, key: key) }
            return server
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            ModelRecords.recordStart(key: key, name: model.name, context: size, error: (error as? MasonError)?.description ?? error.localizedDescription)
            throw error
        }
    }

    static func startServer(_ model: LocalModel, runtime: String, context: Int?, cpuOnly: Bool, stage: @escaping (ModelStartStage) -> Void,
                            progress: @escaping (String) -> Void) async throws -> ModelServer {
        guard model.startable else { throw MasonError("\(model.name) is not a chat model: \(model.verdict).") }
        stage(.inspect)
        if model.transformers {
            let server = try await startTransformers(model, context: context, cpuOnly: cpuOnly, stage: stage, progress: progress)
            stage(.ready)
            return server
        }
        guard let port = await freePort() else { throw MasonError("Ports 18310–18329 on this computer are all in use.") }
        let tokens = context ?? MemoryFit.context(weights: model.bytes)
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
        var arguments = ["-c", watcher, "mason-model", runFile.path, log.path, runtime, "-m", model.path, "--host", "127.0.0.1", "--port", String(port), "--alias", alias, "-c", String(tokens), "--jinja", "-ngl", cpuOnly ? "0" : "999"]
        if model.role == .vision, let projector = (try? FileManager.default.contentsOfDirectory(atPath: URL(fileURLWithPath: model.path).deletingLastPathComponent().path))?.first(where: { $0.lowercased().hasPrefix("mmproj") && $0.hasSuffix(".gguf") }) {
            arguments += ["--mmproj", URL(fileURLWithPath: model.path).deletingLastPathComponent().appendingPathComponent(projector).path]
        }
        process.arguments = arguments
        // The watcher appends the server's output to the log itself.
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice; process.standardInput = FileHandle.nullDevice
        do { try process.run() } catch { throw MasonError("llama-server could not start: \(error.localizedDescription)") }
        stage(.load)
        let server = ModelServer(model: model, endpoint: ModelEndpoint(url: "http://127.0.0.1:\(port)/", model: alias), context: tokens, log: log, runFile: runFile, process: process)
        let deadline = Date().addingTimeInterval(300)
        var loaded = false
        while Date() < deadline {
            if Task.isCancelled { server.stop(); throw CancellationError() }
            guard process.isRunning else { throw MasonError("llama-server stopped while loading \(model.name). " + lastLines(of: log)) }
            if let listed = await OpenAIClient.models(at: server.endpoint.url, timeout: 1), listed.contains(alias) { stage(.ready); return server }
            // llama-server says "model loaded" once the weights are in memory; after that it only has to answer.
            if !loaded, lastLines(of: log, count: 40).contains("model loaded") { loaded = true; stage(.check) }
            progress(lastLines(of: log, count: 1))
            try? await Task.sleep(nanoseconds: 700_000_000)
        }
        server.stop()
        throw MasonError("\(model.name) did not finish loading in five minutes. Log: \(log.path)")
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
    /// The Python that serves Transformers models, when the user chose one.
    public var python: String?

    static var file: URL { DataHome.url.appendingPathComponent("preferences.json") }
    public static func load() -> Preferences {
        (try? JSONDecoder().decode(Preferences.self, from: Data(contentsOf: file))) ?? Preferences()
    }
    public func save() {
        try? FileManager.default.createDirectory(at: DataHome.url, withIntermediateDirectories: true)
        try? JSONEncoder().encode(self).write(to: Preferences.file, options: .atomic)
    }
}
