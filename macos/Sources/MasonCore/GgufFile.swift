import Foundation

// The one GGUF reader (docs/design/model-fit.md, section 6). It reads a file's whole header, the metadata and the list
// of tensors after it, and never the tensors themselves. Every screen takes its facts from that one reading.

/// Where a header's bytes come from: a file on this Mac, or one on Hugging Face as it arrives.
protocol HeaderBytes: AnyObject {
    /// The size of the whole file.
    var length: Int64 { get }
    /// `count` bytes from `offset`, and more when they are at hand. Asked only for bytes inside `length`.
    func bytes(at offset: Int64, count: Int) throws -> [UInt8]
}

final class FileBytes: HeaderBytes {
    private let handle: FileHandle
    let length: Int64
    init(_ url: URL) throws {
        handle = try FileHandle(forReadingFrom: url)
        length = Int64(try handle.seekToEnd())
    }
    deinit { try? handle.close() }
    func bytes(at offset: Int64, count: Int) throws -> [UInt8] {
        try handle.seek(toOffset: UInt64(offset))
        return [UInt8](try handle.read(upToCount: max(count, 1 << 20)) ?? Data())
    }
}

/// Reads a header through a buffer, bounded to `ModelMemory.headerLimit`.
final class HeaderReader {
    /// Something that no header holds.
    typealias Invalid = ModelMemory.Invalid
    /// The file ends before its header does.
    struct Cut: Error {}

    private let source: HeaderBytes
    let length: Int64
    private var buffer: [UInt8] = []
    private var bufferStart: Int64 = 0
    private(set) var position: Int64 = 0

    init(_ source: HeaderBytes) { self.source = source; length = source.length }
    convenience init(_ url: URL) throws { self.init(try FileBytes(url)) }

    func bound() throws {
        if position > length { throw Cut() }
        if position > ModelMemory.headerLimit { throw Invalid() }
    }
    func skip(_ count: Int64) throws { position += count; try bound() }

    /// Skips an array of texts (a length, then that many bytes, over and over). A tokenizer has hundreds of thousands,
    /// so they are walked inside the buffer rather than read one by one.
    func skipTexts(_ count: UInt64) throws {
        var left = count
        while left > 0 {
            if position < bufferStart || position + 8 > bufferStart + Int64(buffer.count) { _ = try u64(); position -= 8 }
            var at = Int(position - bufferStart), sane = true
            buffer.withUnsafeBufferPointer { bytes in
                while left > 0, at + 8 <= bytes.count {
                    var size: UInt64 = 0
                    for shift in 0..<8 { size |= UInt64(bytes[at + shift]) << (8 * UInt64(shift)) }
                    guard size <= UInt64(ModelMemory.headerLimit) else { sane = false; return }
                    at += 8 + Int(size); left -= 1
                }
            }
            guard sane else { throw Invalid() }
            position = bufferStart + Int64(at)
            try bound()
        }
    }

    private func take(_ count: Int) throws -> ArraySlice<UInt8> {
        if position < bufferStart || position + Int64(count) > bufferStart + Int64(buffer.count) {
            guard position + Int64(count) <= length else { throw Cut() }
            buffer = try source.bytes(at: position, count: count)
            bufferStart = position
            guard buffer.count >= count else { throw Cut() }
        }
        let offset = Int(position - bufferStart)
        position += Int64(count)
        return buffer[offset..<(offset + count)]
    }
    func unsigned(_ count: Int) throws -> UInt64 {
        var value: UInt64 = 0
        for (shift, byte) in try take(count).enumerated() { value |= UInt64(byte) << (8 * UInt64(shift)) }
        return value
    }
    func u32() throws -> UInt32 { UInt32(try unsigned(4)) }
    func u64() throws -> UInt64 { try unsigned(8) }
    func data(_ count: Int) throws -> Data { Data(try take(count)) }

    /// A length and that many bytes of text. One longer than `keep` is skipped and reads as empty.
    func text(keep: Int) throws -> String {
        let size = try u64()
        guard size <= UInt64(ModelMemory.headerLimit) else { throw Invalid() }
        if size <= UInt64(keep) { return String(decoding: try take(Int(size)), as: UTF8.self) }
        try skip(Int64(size))
        return ""
    }
}

/// The weights by where llama.cpp puts them.
struct GgufTensors: Equatable {
    /// The tables it always keeps on the processor, however many layers go to the graphics.
    var host = 0.0
    /// `token_embd`, which is one of them.
    var embedding = 0.0
    /// The file has an output table of its own.
    var hasOutput = false
    /// Everything else that is in no layer; it goes with the output.
    var rest = 0.0
    /// What each layer weighs.
    var layers: [Double] = []
    /// Where the last tensor ends. A shorter file was cut off.
    var expected: Int64 = 0
    /// The size of the file.
    var length: Int64 = 0
    /// How many numbers all tensors hold together.
    var numbers = 0.0
    /// The numbers in the layers that were squeezed after training, and the bytes they take.
    var squeezedNumbers = 0.0, squeezedBytes = 0.0
    /// It holds layers that guess the next tokens.
    var predicts = false

    /// The bits for each number in the layers; 0 when nothing tells (docs/design/repeating-replies.md §2).
    var layerBits: Double { squeezedNumbers > 0 ? squeezedBytes * 8 / squeezedNumbers : 0 }

    /// A file without an output table uses `token_embd` for it, and llama.cpp puts a copy of that on the graphics.
    var tied: Double { hasOutput ? 0 : embedding }

    /// The most a file is believed to hold, a petabyte. Larger offsets are made up.
    static let most: Int64 = 1 << 50

    static let hostTables: Set<String> = ["token_embd.weight", "per_layer_token_embd.weight", "position_embd.weight", "token_types.weight"]

    /// ggml's types: how many values a block holds, and its bytes. Only the last tensor of a file needs them.
    static let blocks: [UInt32: (values: Double, bytes: Double)] = [
        0: (1, 4), 1: (1, 2), 2: (32, 18), 3: (32, 20), 6: (32, 22), 7: (32, 24), 8: (32, 34), 9: (32, 36),
        10: (256, 84), 11: (256, 110), 12: (256, 144), 13: (256, 176), 14: (256, 210), 15: (256, 292), 16: (256, 66), 17: (256, 74),
        18: (256, 98), 19: (256, 50), 20: (32, 18), 21: (256, 110), 22: (256, 82), 23: (256, 136), 24: (1, 1), 25: (1, 2),
        26: (1, 4), 27: (1, 8), 28: (1, 8), 29: (256, 56), 30: (1, 2), 34: (256, 54), 35: (256, 66), 39: (32, 17),
        40: (64, 36), 41: (128, 18), 42: (64, 18), 43: (1, 1),
    ]

    /// The types a ternary or one-bit model is stored in the way it was trained. That is not squeezing.
    static let trained: Set<UInt32> = [34, 35, 41, 42]

    struct Entry { var name: String; var elements: Double; var type: UInt32; var offset: UInt64 }

    /// Where a tensor ends in the file, when its data starts at `data`; nil for a type that isn't known.
    static func end(_ tensor: Entry, data: Int64) -> Int64? {
        guard tensor.offset <= UInt64(most), let block = blocks[tensor.type] else { return nil }
        let bytes = (tensor.elements / block.values * block.bytes).rounded(.up)
        guard bytes <= Double(most) else { return nil }
        return data + Int64(tensor.offset) + Int64(bytes)
    }

    /// From the list as the file has it. A tensor's size is the distance to the next one; the last one's comes from its
    /// shape and type. nil when the offsets don't follow each other, which llama.cpp refuses too.
    static func from(_ list: [Entry], data: Int64, length: Int64) -> GgufTensors? {
        var found = GgufTensors()
        found.length = length
        // The first part of a split model may hold only the metadata.
        guard let last = list.last else { return found }
        guard length <= most, last.offset <= UInt64(most) else { return nil }
        for (index, tensor) in list.enumerated() {
            var bytes = 0.0
            if index + 1 < list.count {
                let next = list[index + 1].offset
                guard next >= tensor.offset else { return nil }
                bytes = Double(next - tensor.offset)
            } else if let block = blocks[last.type] {
                bytes = (last.elements / block.values * block.bytes).rounded(.up)
                guard bytes <= Double(most) else { return nil }
                found.expected = data + Int64(last.offset) + Int64(bytes)
            } else {
                // A type Mason doesn't know yet: the file only has to reach past where the tensor starts.
                found.expected = data + Int64(last.offset) + 1
                bytes = Double(max(0, length - data - Int64(last.offset)))
            }
            found.add(tensor, bytes)
        }
        return found
    }

    private mutating func add(_ tensor: Entry, _ bytes: Double) {
        let name = tensor.name
        numbers += tensor.elements
        if GgufTensors.hostTables.contains(name) {
            host += bytes
            if name == "token_embd.weight" { embedding += bytes }
            return
        }
        // blk.12.attn_q.weight belongs to layer 12.
        let words = name.split(separator: ".", maxSplits: 2)
        if words.count == 3, words[0] == "blk", let layer = Int(words[1]), layer >= 0, layer < 1000 {
            while layers.count <= layer { layers.append(0) }
            layers[layer] += bytes
            if name.contains(".nextn.") { predicts = true }
            // A type that isn't known says nothing.
            if GgufTensors.blocks[tensor.type] != nil, !GgufTensors.trained.contains(tensor.type) { squeezedNumbers += tensor.elements; squeezedBytes += bytes }
            return
        }
        if name == "output.weight" { hasOutput = true }
        rest += bytes
    }

    /// The parts of a split model together; nil when one of them isn't known.
    static func sum(_ parts: [GgufTensors?]) -> GgufTensors? {
        var all = GgufTensors()
        for part in parts {
            guard let part else { return nil }
            all.host += part.host; all.embedding += part.embedding; all.rest += part.rest
            all.hasOutput = all.hasOutput || part.hasOutput; all.predicts = all.predicts || part.predicts
            while all.layers.count < part.layers.count { all.layers.append(0) }
            for (index, bytes) in part.layers.enumerated() { all.layers[index] += bytes }
            all.expected += part.expected; all.length += part.length
            all.numbers += part.numbers; all.squeezedNumbers += part.squeezedNumbers; all.squeezedBytes += part.squeezedBytes
        }
        return all
    }
}

/// Where a file has its list of tensors, and what the first one is called.
struct GgufPlace: Codable, Equatable {
    var start: Int64
    var end: Int64
    var first: String
    var alignment: Int64
}

/// What a GGUF file's header says.
struct GgufFile {
    enum Value { case numbers([Double]), number(Double), text(String), flag(Bool) }

    /// Every number, flag, short text and short list of numbers but the tokenizer's.
    var values: [String: Value] = [:]
    /// tokenizer.chat_template and the named ones, such as tokenizer.chat_template.tool_use, in the file's order.
    var templates: [String] = []
    /// Something in the metadata couldn't be read. What came before it still counts.
    var stopped = false
    /// The file ends inside its header.
    var cut = false
    /// The list of tensors; nil when it can't be read.
    var tensors: GgufTensors?
    /// Where that list stands in the file; nil when there is none.
    var place: GgufPlace?

    /// general.architecture, such as "qwen3"; empty when the file doesn't say.
    var architecture: String { text("general.architecture") }
    func text(_ key: String) -> String {
        guard case .text(let text)? = values[key] else { return "" }
        return text.trimmingCharacters(in: .whitespacesAndNewlines)
    }
    func number(_ key: String) -> Double? {
        guard case .number(let number)? = values[key], number.isFinite else { return nil }
        return number
    }

    /// The settings the author recommends, by the name a request has for them (Generation.fields).
    var sampling: [String: Double] {
        let names = ["temp": "temperature", "top_k": "top_k", "top_p": "top_p", "min_p": "min_p", "penalty_repeat": "repeat_penalty"]
        var found: [String: Double] = [:]
        for (key, name) in names { found[name] = number("general.sampling." + key) }
        return found
    }

    // MARK: reading

    private static let widths: [UInt32: Int64] = [0: 1, 1: 1, 2: 2, 3: 2, 4: 4, 5: 4, 6: 4, 7: 1, 10: 8, 11: 8, 12: 8]
    private static let tensorLimit: UInt64 = 200_000
    /// The most numbers and template text kept from one header. A real one stays far below; past it a value is skipped.
    static let numbersLimit = 1_000_000, templatesLimit = 8 * 1024 * 1024

    /// Throws when it isn't a GGUF file Mason can read, and when the bytes can't be had, which says nothing about the
    /// file. When something later in the header doesn't make sense, what was found before it is returned.
    static func read(_ reader: HeaderReader) throws -> GgufFile {
        var file = GgufFile()
        guard try reader.u32() == 0x4655_4747 else { throw ModelMemory.Invalid() }
        do {
            let version = try reader.u32()
            guard version == 2 || version == 3 else { throw ModelMemory.Invalid() }
            let tensors = try reader.u64(), count = try reader.u64()
            guard tensors <= tensorLimit, count <= 100_000 else { throw ModelMemory.Invalid() }
            do { try file.readValues(reader, count) } catch is ModelMemory.Invalid { file.stopped = true; return file }
            // A list that can't be read leaves the estimate to the file's size.
            do { try file.readTensors(reader, Int(tensors)) } catch is ModelMemory.Invalid {}
        } catch is HeaderReader.Cut {
            file.stopped = true
            file.cut = true
        }
        return file
    }

    private mutating func readValues(_ reader: HeaderReader, _ count: UInt64) throws {
        var numbers = 0, text = 0
        for _ in 0..<count {
            let key = try reader.text(keep: 1024), type = try reader.u32()
            if type == 8, key == "tokenizer.chat_template" || key.hasPrefix("tokenizer.chat_template.") {
                let room = min(ModelMemory.templateLimit, GgufFile.templatesLimit - text)
                let template = try reader.text(keep: max(0, room))
                text += template.utf8.count
                if !template.isEmpty { templates.append(template) }
                continue
            }
            let keep = !key.hasPrefix("tokenizer."), found = try GgufFile.value(reader, type, keep: keep, room: GgufFile.numbersLimit - numbers)
            if case .numbers(let list)? = found { numbers += list.count }
            if keep { values[key] = found ?? .text("unsupported array") }
        }
    }

    private static func value(_ reader: HeaderReader, _ type: UInt32, keep: Bool, room: Int) throws -> Value? {
        if type == 8 { return .text(try reader.text(keep: keep ? 1024 : 0)) }
        guard type == 9 else { return try scalar(reader, type) }
        let element = try reader.u32(), length = try reader.u64()
        guard element != 9, length <= ModelMemory.arrayLimit else { throw ModelMemory.Invalid() }
        if element == 8 { try reader.skipTexts(length); return nil }
        guard let width = widths[element] else { throw ModelMemory.Invalid() }
        guard keep, length <= 4096, Int(length) <= room else { try reader.skip(width * Int64(length)); return nil }
        var numbers: [Double] = []
        for _ in 0..<length {
            switch try scalar(reader, element) {
            case .number(let number): numbers.append(number)
            case .flag(let flag): numbers.append(flag ? 1 : 0)
            default: throw ModelMemory.Invalid()
            }
        }
        return .numbers(numbers)
    }

    private static func scalar(_ reader: HeaderReader, _ type: UInt32) throws -> Value {
        guard let width = widths[type] else { throw ModelMemory.Invalid() }
        let bits = try reader.unsigned(Int(width))
        switch type {
        case 0: return .number(Double(UInt8(truncatingIfNeeded: bits)))
        case 1: return .number(Double(Int8(truncatingIfNeeded: bits)))
        case 2: return .number(Double(UInt16(truncatingIfNeeded: bits)))
        case 3: return .number(Double(Int16(truncatingIfNeeded: bits)))
        case 4: return .number(Double(UInt32(truncatingIfNeeded: bits)))
        case 5: return .number(Double(Int32(truncatingIfNeeded: bits)))
        case 6: return .number(Double(Float(bitPattern: UInt32(truncatingIfNeeded: bits))))
        case 7: return .flag(bits != 0)
        case 10: return .number(Double(bits))
        case 11: return .number(Double(Int64(bitPattern: bits)))
        default: return .number(Double(bitPattern: bits))
        }
    }

    private mutating func readTensors(_ reader: HeaderReader, _ count: Int) throws {
        let start = reader.position
        var list: [GgufTensors.Entry] = []
        for _ in 0..<count {
            let name = try reader.text(keep: 1024), dimensions = try reader.u32()
            guard dimensions <= 8 else { throw ModelMemory.Invalid() }
            var elements = 1.0
            for _ in 0..<dimensions { elements *= Double(try reader.u64()) }
            let type = try reader.u32(), offset = try reader.u64()
            list.append(GgufTensors.Entry(name: name, elements: elements, type: type, offset: offset))
        }
        var alignment: Int64 = 32
        if let said = number("general.alignment"), said >= 1, said <= 1_048_576 { alignment = Int64(said) }
        let data = (reader.position + alignment - 1) / alignment * alignment
        tensors = GgufTensors.from(list, data: data, length: reader.length)
        if tensors != nil { place = GgufPlace(start: start, end: reader.position, first: list.first?.name ?? "", alignment: alignment) }
    }

    /// The list of tensors of another build of a model, from the part of its file around where `like` has its own
    /// (docs/design/model-pages.md, section 4). The builds of one model name the same tensors, so the first name finds it, and it
    /// is whole when its last tensor ends where the file does. nil when it isn't there. `part` starts at `start` in the
    /// file, which is `length` long.
    static func tensors(in part: [UInt8], at start: Int64, like: GgufPlace, length: Int64) -> GgufTensors? {
        let name = Array(like.first.utf8)
        guard !name.isEmpty, name.count <= 256 else { return nil }
        let size = UInt64(name.count)
        let mark: [UInt8] = (0..<8).map { UInt8(truncatingIfNeeded: size >> (8 * UInt64($0))) } + name
        guard part.count >= mark.count else { return nil }
        for from in 0...(part.count - mark.count) where part[from] == mark[0] && part[from..<(from + mark.count)].elementsEqual(mark) {
            if let found = tensors(in: part, from: from, at: start, like: like, length: length) { return found }
        }
        return nil
    }
    private static func tensors(in part: [UInt8], from: Int, at start: Int64, like: GgufPlace, length: Int64) -> GgufTensors? {
        func number(_ at: Int, _ width: Int) -> UInt64 {
            var value: UInt64 = 0
            for shift in 0..<width { value |= UInt64(part[at + shift]) << (8 * UInt64(shift)) }
            return value
        }
        var list: [GgufTensors.Entry] = [], here = from
        while UInt64(list.count) < tensorLimit, here + 8 <= part.count {
            let size = number(here, 8)
            guard size > 0, size <= 1024, here + 12 + Int(size) <= part.count else { return nil }
            let text = String(decoding: part[(here + 8)..<(here + 8 + Int(size))], as: UTF8.self)
            here += 8 + Int(size)
            let dimensions = Int(number(here, 4))
            here += 4
            guard dimensions <= 8, here + dimensions * 8 + 12 <= part.count else { return nil }
            var elements = 1.0
            for _ in 0..<dimensions { elements *= Double(number(here, 8)); here += 8 }
            let tensor = GgufTensors.Entry(name: text, elements: elements, type: UInt32(number(here, 4)), offset: number(here + 4, 8))
            list.append(tensor)
            here += 12
            // Only the last tensor ends with the file, so the count, which stands at the file's start, isn't needed.
            let data = (start + Int64(here) + like.alignment - 1) / like.alignment * like.alignment
            if let end = GgufTensors.end(tensor, data: data), end <= length, length - end < like.alignment {
                return list[0].offset == 0 ? GgufTensors.from(list, data: data, length: length) : nil
            }
        }
        return nil
    }

    // MARK: files on this Mac

    private static let lock = NSLock()
    private static var known: [String: GgufFile?] = [:]

    /// Where a file's bytes come from. Tests put a disk that fails here.
    static var opening: (URL) throws -> HeaderBytes = { try FileBytes($0) }

    private static func key(_ path: String) -> String {
        let target = URL(fileURLWithPath: path).resolvingSymlinksInPath()
        return ModelLibrary.fileKey(path, try? FileManager.default.attributesOfItem(atPath: target.path))
    }

    /// False while a part of the model couldn't be read for now, a disk that didn't answer for one. Nothing that was
    /// worked out from it is kept then.
    static func settled(_ path: String) -> Bool {
        let keys = ModelMemory.parts(of: URL(fileURLWithPath: path)).map { key($0.path) }
        lock.lock(); defer { lock.unlock() }
        return keys.allSatisfy { known[$0] != nil }
    }

    /// A file's header, read once for each version of it (path, size and time). nil when it isn't one Mason can read.
    /// A read that failed is tried again the next time.
    static func at(_ path: String) -> GgufFile? {
        let key = key(path)
        lock.lock()
        if let read = known[key] { lock.unlock(); return read }
        lock.unlock()
        let file: GgufFile?
        do { file = try read(HeaderReader(try opening(URL(fileURLWithPath: path).resolvingSymlinksInPath()))) }
        catch is ModelMemory.Invalid { file = nil }
        catch is HeaderReader.Cut { file = nil }
        catch { return nil }
        lock.lock()
        if known.count > 4096 { known = [:] }
        known.updateValue(file, forKey: key)
        lock.unlock()
        return file
    }

    /// The tensors of a model, from every part of it; nil when a list can't be read.
    static func tensors(_ path: String) -> GgufTensors? {
        GgufTensors.sum(ModelMemory.parts(of: URL(fileURLWithPath: path)).map { at($0.path)?.tensors })
    }

    static let incomplete = "This file is incomplete. Download it again."

    /// Why a file that was cut off, or has parts missing, can't be loaded; nil for a whole one, or when nothing tells.
    static func incomplete(_ path: String) -> String? {
        let first = URL(fileURLWithPath: path)
        guard FileManager.default.fileExists(atPath: path) else { return nil }
        let parts = ModelMemory.parts(of: first)
        let total = ModelMemory.partCount(first), files = parts.map { at($0.path) }
        if files.contains(where: { $0?.cut == true }) { return incomplete }
        var here: Int64 = 0, whole: Int64 = 0, short = false
        for (part, file) in zip(parts, files) {
            let length = file?.tensors?.length ?? ModelMemory.size(part), expected = file?.tensors?.expected ?? 0
            here += length; whole += max(length, expected)
            if expected > length { short = true }
        }
        // A part that was cut off has to be downloaded again; one that is missing only has to be added.
        if !short, parts.count < total { return "Needs local files: \(parts.count) of \(total) shards are present." }
        guard short else { return nil }
        // The missing parts' sizes aren't known, so there is no total to give.
        if parts.count < total { return incomplete }
        let had = ModelsWords.gb(here), needed = ModelsWords.gb(whole)
        // A few missing megabytes would read "17.6 of 17.6 GB".
        if had == needed { return incomplete }
        let unit = String(needed.suffix(3)), lead = had.hasSuffix(unit) ? String(had.dropLast(3)) : had
        return "This file is incomplete: \(lead) of \(needed) is here. Download it again."
    }
}
