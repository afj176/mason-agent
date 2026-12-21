import Foundation

/// The one GGUF fact a load needs before it starts: `general.architecture`.
public enum GgufArchitecture {
    /// The model's architecture name, such as "qwen3" or "gemma3"; nil when the file is not a readable GGUF or does
    /// not say. Only the first part of a split model carries the metadata, and that is the path models are listed by.
    public static func architecture(at path: String) -> String? {
        guard let name = GgufFile.at(path)?.architecture, !name.isEmpty else { return nil }
        return name
    }
}
