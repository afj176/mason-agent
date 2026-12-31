import Foundation

/// llama.cpp stores a two-byte scale per 32 quantized KV values. Metal and the CPU share physical memory.
public struct CachePlan: Equatable, Codable, Sendable {
    public var kv: String
    public var layers: Int
    public init(kv: String = "f16", layers: Int = -1) { self.kv = kv; self.layers = layers }
    public static let formats = ["f16", "q8_0", "q4_0"]
    public func valid(_ blocks: Int) -> Bool {
        Self.formats.contains(kv) && (layers == -1 || (layers > 0 && layers <= blocks))
    }
    public func configured(_ original: ModelMemoryProfile) -> ModelMemoryProfile {
        var p = original
        p.scoped = true
        let scale = kv == "q8_0" ? 34.0 / 64 : kv == "q4_0" ? 18.0 / 64 : 1
        p.kvBytesPerToken *= scale
        p.prediction?.kvBytesPerToken *= scale
        p.workspaceBytes += p.windowBytes * (scale - 1)
        // The engine's figures are for a model wholly on the graphics; a number of layers placed by hand has none.
        p.needName = layers > 0 ? "" : kv
        return p
    }
    public func detail(_ p: ModelMemoryProfile) -> String {
        var place = "all layers"
        if layers >= 0 {
            place = "\(layers)/\(p.blocks) GPU layers"
            // Layers aren't all the same size, so the part is what these layers weigh.
            if let chip = p.chipBytes(layers: layers) { place += " with \(ModelMemory.one(chip / ModelMemory.gib)) of \(ModelMemory.one(p.weightBytes / ModelMemory.gib)) GiB of the weights" }
            place += ", shared memory"
        }
        var text = "KV \(kv) / " + place
        if p.projectorBytes > 0 { text += " / projector \(ModelMemory.one(p.projectorBytes/ModelMemory.gib)) GiB" }
        if p.experts { text += " / all expert weights counted" }
        return text
    }
    public var arguments: [String] { kv == "f16" ? [] : ["-ctk", kv, "-ctv", kv, "-fa", "on"] }
}

public struct FitObservation: Equatable, Codable {
    let tokens: Int
    let gib: Double
    let time: TimeInterval

    static func range(_ rows: [Self], _ size: Int, _ low: Double, _ high: Double) -> (Double, Double)? {
        let values = rows.filter { $0.tokens == size && $0.gib > 0 && $0.gib >= low * 0.65 && $0.gib <= high * 1.5 }.suffix(3).map(\.gib)
        guard values.count >= 2, let min = values.min(), let max = values.max(), max <= min * 1.15 else { return nil }
        return (min * 0.97, max * 1.10)
    }

    public static func evidence(_ profile: ModelMemoryProfile, _ tokens: Int) -> String? {
        guard let row = profile.observations.last(where: { $0.tokens == tokens }) else { return nil }
        return "Verified start" + (row.gib > 0 ? " / \(ModelMemory.one(row.gib)) GiB process footprint" : "")
    }

    public static func file(_ model: LocalModel, runtime: String?, cpu: Bool, cache: CachePlan, home: URL = DataHome.url) -> URL? {
        guard !model.transformers, let runtime, !runtime.isEmpty else { return nil }
        let machine = ProcessInfo.processInfo
        var key = ["v1", machine.hostName, String(machine.physicalMemory), machine.operatingSystemVersionString,
                   cpu || MacMemory.read().processor ? "cpu" : "metal", cache.kv, String(cache.layers), "1024"]
        var files = ModelMemory.parts(of: URL(fileURLWithPath: model.path)) + [URL(fileURLWithPath: runtime)]
        if model.role == .vision, let projector = model.projector { files.append(projector) }
        for file in files {
            let target = file.resolvingSymlinksInPath()
            guard let attrs = try? FileManager.default.attributesOfItem(atPath: target.path),
                  let date = attrs[.modificationDate] as? Date, let size = attrs[.size] as? NSNumber else { return nil }
            key += [file.path, target.path, size.stringValue, String(date.timeIntervalSince1970)]
        }
        var hash = Sha256()
        hash.update(Data(key.joined(separator: "\0").utf8))
        return home.appendingPathComponent("fit-history").appendingPathComponent(hash.hex() + ".json")
    }

    public static func read(_ file: URL?) -> [Self] {
        guard let file, ModelMemory.size(file) <= 65536, let data = try? Data(contentsOf: file),
              let rows = try? JSONDecoder().decode([Self].self, from: data) else { return [] }
        let now = Date().timeIntervalSince1970
        return Array(rows.filter { $0.time >= now - 30*86400 && $0.time <= now && $0.gib >= 0 && $0.gib < 65536 }.suffix(24))
    }
    static func save(_ file: URL?, tokens: Int, gib: Double?) {
        guard let file else { return }
        var rows = read(file)
        rows.append(Self(tokens: tokens, gib: gib ?? 0, time: Date().timeIntervalSince1970))
        try? FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        try? JSONEncoder().encode(Array(rows.suffix(24))).write(to: file, options: .atomic)
    }
}
