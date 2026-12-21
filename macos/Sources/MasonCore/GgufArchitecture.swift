import Foundation

/// The one GGUF fact a load needs before it starts: `general.architecture`, read from the file's metadata without
/// touching tensor data, as Windows' GgufHeader does. Bounded to the metadata limit the memory estimate uses (ModelMemory.headerLimit).
public enum GgufArchitecture {
    /// The model's architecture name, such as "qwen3" or "gemma3"; nil when the file is not a readable GGUF or does
    /// not say. Only the first part of a split model carries the metadata, and that is the path models are listed by.
    public static func architecture(at path: String) -> String? {
        guard let reader = try? ModelMemory.HeaderReader(URL(fileURLWithPath: path).resolvingSymlinksInPath()) else { return nil }
        return try? read(reader)
    }

    static func read(_ reader: ModelMemory.HeaderReader) throws -> String? {
        guard try reader.u32() == 0x4655_4747 else { return nil }
        let version = try reader.u32()
        guard version == 2 || version == 3 else { return nil }
        _ = try reader.u64()
        let count = try reader.u64()
        guard count <= 100_000 else { return nil }
        func text(keep: Bool) throws -> String {
            try reader.bound()
            let size = try reader.u64()
            guard size <= UInt64(max(0, min(ModelMemory.headerLimit, reader.length - reader.position))) else { throw ModelMemory.Invalid() }
            if keep, size <= 1024 { return try reader.text(Int(size)) }
            reader.skip(Int64(size)); try reader.bound()
            return ""
        }
        let widths: [UInt32: Int64] = [0: 1, 1: 1, 2: 2, 3: 2, 4: 4, 5: 4, 6: 4, 7: 1, 10: 8, 11: 8, 12: 8]
        func skipValue(_ type: UInt32) throws {
            try reader.bound()
            switch type {
            case 8: _ = try text(keep: false)
            case 9:
                let element = try reader.u32(), length = try reader.u64()
                guard element != 9, length <= ModelMemory.arrayLimit else { throw ModelMemory.Invalid() }
                if let width = widths[element] { reader.skip(width * Int64(length)); try reader.bound() }
                else if element == 8 { try reader.skipTexts(length) }
                else { throw ModelMemory.Invalid() }
            default:
                guard let width = widths[type] else { throw ModelMemory.Invalid() }
                reader.skip(width); try reader.bound()
            }
        }
        for _ in 0..<count {
            let key = try text(keep: true)
            let type = try reader.u32()
            if key == "general.architecture", type == 8 {
                let name = try text(keep: true).trimmingCharacters(in: .whitespacesAndNewlines)
                return name.isEmpty ? nil : name
            }
            try skipValue(type)
        }
        return nil
    }
}
