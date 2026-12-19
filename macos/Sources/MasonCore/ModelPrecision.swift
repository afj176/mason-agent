import Foundation

/// How finely a GGUF model's weights are stored (docs/design/harness-speed.md §7): the file's own quantisation
/// (general.file_type) and the bits each weight takes, file bytes × 8 / general.parameter_count over every part.
/// Shown as "IQ1_S · 1.6 bits/weight" in the Library, the picker, the model page and the CLI.
public struct ModelPrecision: Equatable {
    public var type: String
    public var bitsPerWeight: Double?

    /// Below this many bits a weight, coding tool calls are often unreliable.
    public static let lowBits = 3.0
    public static let lowWarning = "Very low precision: coding tool calls are often unreliable."

    /// llama.cpp's file types (enum llama_ftype), by the number general.file_type stores. 143 is PTQ1_0, PrismML's
    /// ternary type; 150 is TQ1_S, the ternary type of the llama.cpp Mason installs (`LlamaRuntime.repository`).
    public static let typeNames: [Int: String] = [
        0: "F32", 1: "F16", 2: "Q4_0", 3: "Q4_1", 7: "Q8_0", 8: "Q5_0", 9: "Q5_1", 10: "Q2_K", 11: "Q3_K_S", 12: "Q3_K_M",
        13: "Q3_K_L", 14: "Q4_K_S", 15: "Q4_K_M", 16: "Q5_K_S", 17: "Q5_K_M", 18: "Q6_K", 19: "IQ2_XXS", 20: "IQ2_XS",
        21: "Q2_K_S", 22: "IQ3_XS", 23: "IQ3_XXS", 24: "IQ1_S", 25: "IQ4_NL", 26: "IQ3_S", 27: "IQ3_M", 28: "IQ2_S",
        29: "IQ2_M", 30: "IQ4_XS", 31: "IQ1_M", 32: "BF16", 36: "TQ1_0", 37: "TQ2_0", 38: "MXFP4_MOE",
        39: "NVFP4", 40: "Q1_0", 41: "Q2_0", 42: "F8_E4M3", 143: "PTQ1_0", 150: "TQ1_S",
    ]

    /// "IQ1_S · 1.6 bits/weight", or whichever half is known.
    public var label: String {
        [type, bitsPerWeight.map { String(format: "%.1f bits/weight", $0) } ?? ""].filter { !$0.isEmpty }.joined(separator: " · ")
    }
    /// The types that hold the weights of models trained as ternary (-1, 0, +1). Stored at about 1.6–2.5 bits a
    /// weight they lose nothing, so they are never very low precision. PTQ1_0 and PQ2_0 are PrismML's (Ternary Bonsai,
    /// Thor-T); PQ2_0 has no llama.cpp number and is known from file names only.
    public static let ternaryTypes: Set<String> = ["TQ1_0", "TQ2_0", "TQ1_S", "PTQ1_0", "PQ2_0"]

    /// The warning line under the label, when the weights are stored below 3 bits and are not ternary.
    public var warning: String? {
        guard let bits = bitsPerWeight, bits < Self.lowBits, !Self.ternaryTypes.contains(type) else { return nil }
        return Self.lowWarning
    }

    /// The precision from a file's metadata: `fileType` and `parameters` from the header, `bytes` over all parts.
    /// `fallbackType` (the name's quantisation) is used when the header has no file type.
    public static func from(fileType: Int?, parameters: Double?, bytes: Int64, fallbackType: String = "") -> ModelPrecision? {
        let type = fileType.flatMap { typeNames[$0] } ?? fallbackType
        var bits: Double?
        if let parameters, parameters > 0, bytes > 0 { bits = Double(bytes) * 8 / parameters }
        if type.isEmpty && bits == nil { return nil }
        return ModelPrecision(type: type, bitsPerWeight: bits)
    }

    private static let lock = NSLock()
    private static var cache: [String: ModelPrecision?] = [:]

    /// A model file's precision, read once per file (path, size and modified time) and kept.
    public static func of(_ model: LocalModel) -> ModelPrecision? {
        if model.transformers { return nil }
        let url = URL(fileURLWithPath: model.path)
        let parts = ModelMemory.parts(of: url)
        let modified = ((try? FileManager.default.attributesOfItem(atPath: url.resolvingSymlinksInPath().path))?[.modificationDate] as? Date)?.timeIntervalSince1970 ?? 0
        let bytes = parts.reduce(Int64(0)) { $0 + ModelMemory.size($1) }
        let key = "\(model.path)|\(bytes)|\(modified)"
        lock.lock()
        if let known = cache[key] { lock.unlock(); return known }
        lock.unlock()
        let profile = ModelMemory.read(model)
        let found = from(fileType: profile.fileType, parameters: profile.parameterCount, bytes: bytes, fallbackType: model.quantization)
        lock.lock(); cache[key] = found; lock.unlock()
        return found
    }

    /// The label for a model, or its name's quantisation when nothing better is known.
    public static func label(_ model: LocalModel) -> String { of(model)?.label ?? model.quantization }
}
