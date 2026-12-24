import Foundation

/// One JSON object or list a model wrote (docs/design/review-fixes.md §6 and §11). What reads as it stands is taken as it
/// stands. Otherwise only the space between values is repaired: a comma before a closing bracket is dropped and missing
/// closing brackets are added. What stands between quotes is never changed, and an unfinished piece of text is never closed:
/// that is half a file.
struct WrittenJSON: Equatable {
    enum State {
        /// It is complete.
        case whole
        /// Only closing brackets were missing; they were added.
        case closed
        /// The reply stopped inside it. What was complete before that is kept.
        case cut
        /// It is not JSON.
        case unreadable
    }
    var state = State.unreadable
    /// The value as JSON; for a cut one, its complete part.
    var json = ""
    /// Where it ended in the text.
    var end = 0
    /// How many brackets were still open where it ended.
    var open = 0

    /// What a call the reply stopped inside of is answered with instead of being run.
    static let cutWords = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts: for a long file, write the first part with write_file, then add the rest with edit_file."
    /// The same in Chat, which writes no files.
    static let cutInChat = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts."

    /// Whether the call it holds may run. A reply that stopped at its length limit closed nothing itself, so a call that
    /// needed any completion was cut there.
    func runs(lengthLimit: Bool) -> Bool { state == .whole || (state == .closed && !lengthLimit) }

    /// What may stand next: a value; after an opening bracket or a comma an item (a value, or a name in an object) or the
    /// closing bracket; the colon after a name; or, after a value, a comma or the closing bracket.
    private enum Next { case value, item, colon, end }

    static func read(_ text: WrittenText, at start: Int = 0) -> WrittenJSON {
        let bytes = text.bytes
        guard text.starts("{", at: start) || text.starts("[", at: start) else { return WrittenJSON(end: start) }
        // What was read, without a comma before a closing bracket, and the brackets that would close it.
        var written: [UInt8] = [], closers: [UInt8] = []
        // The comma nothing has followed yet, and the end of the last complete value.
        var at = start, next = Next.value, comma: Int?, complete = 0
        func made(_ part: ArraySlice<UInt8>, _ more: [UInt8] = []) -> String { String(decoding: part + more, as: UTF8.self) }
        // Whether the text ended in the middle of a value.
        var stopped = false
        loop: while true {
            let here = text.past(at)
            written += bytes[at..<here]; at = here
            guard at < bytes.count else { stopped = next == .value || next == .colon; break }
            let byte = bytes[at], inList = closers.last == UInt8(ascii: "]"), takesValue = next == .value || (next == .item && inList)
            switch byte {
            case UInt8(ascii: "{"), UInt8(ascii: "["):
                guard takesValue else { break loop }
                closers.append(byte == UInt8(ascii: "{") ? UInt8(ascii: "}") : UInt8(ascii: "]"))
                written.append(byte); at += 1
                comma = nil; complete = written.count; next = .item
            case UInt8(ascii: "}"), UInt8(ascii: "]"):
                guard next == .item || next == .end, closers.last == byte else { break loop }
                if let comma { written.removeSubrange(comma...) }
                closers.removeLast()
                written.append(byte); at += 1
                comma = nil; complete = written.count; next = .end
                guard closers.isEmpty else { continue }
                guard let whole = readable(made(written[...])) else { return WrittenJSON(end: at) }
                return WrittenJSON(state: .whole, json: whole, end: at)
            case UInt8(ascii: ","):
                guard next == .end else { break loop }
                comma = written.count; complete = written.count; next = .item
                written.append(byte); at += 1
            case UInt8(ascii: ":"):
                guard next == .colon else { break loop }
                written.append(byte); at += 1
                next = .value
            case UInt8(ascii: "\""):
                guard takesValue || next == .item else { break loop }
                var close = at + 1
                while close < bytes.count, bytes[close] != byte { close += bytes[close] == UInt8(ascii: "\\") ? 2 : 1 }
                guard close < bytes.count else { at = bytes.count; stopped = true; break loop }
                written += bytes[at...close]; at = close + 1
                comma = nil; next = takesValue ? .end : .colon
            default:
                // A number, true, false or null. A closing marker or a code fence ends the JSON; anything else is none.
                let end = bytes[at...].firstIndex { !isWord($0) } ?? bytes.count
                guard takesValue, end > at else { break loop }
                if end == bytes.count, !parses("[" + text[at..<end] + "]") {
                    let word = text[at..<end]
                    guard ["true", "false", "null"].contains(where: { $0.hasPrefix(word) }) || parses("[" + word + "0]") else { break loop }
                    at = end; stopped = true
                    break loop
                }
                written += bytes[at..<end]; at = end
                comma = nil; next = .end
            }
        }
        let missing = Array(closers.reversed()), ends = at == bytes.count || bytes[at] == UInt8(ascii: "<") || bytes[at] == UInt8(ascii: "`")
        if !stopped, ends, next == .item || next == .end {
            let closed = readable(made(written[..<(comma ?? written.count)], missing))
            if let closed { return WrittenJSON(state: .closed, json: closed, end: at, open: closers.count) }
        }
        guard stopped, let part = readable(made(written[..<complete], missing)) else { return WrittenJSON(end: at, open: closers.count) }
        return WrittenJSON(state: .cut, json: part, end: at, open: closers.count)
    }

    private static func isWord(_ byte: UInt8) -> Bool {
        switch byte {
        case UInt8(ascii: "a")...UInt8(ascii: "z"), UInt8(ascii: "A")...UInt8(ascii: "Z"), UInt8(ascii: "0")...UInt8(ascii: "9"),
             UInt8(ascii: "-"), UInt8(ascii: "+"), UInt8(ascii: "."): return true
        default: return false
        }
    }
    static func parses(_ json: String) -> Bool { (try? JSONSerialization.jsonObject(with: Data(json.utf8))) != nil }

    /// The object a text holds, with its broken characters mended; nil when it holds none.
    static func object(_ json: String) -> [String: Any]? {
        func read(_ text: String) -> Any? { try? JSONSerialization.jsonObject(with: Data(text.utf8)) }
        return (read(json) ?? read(mended(json))) as? [String: Any]
    }
    /// The text as JSON, with its broken characters mended when it has some; nil when it is none.
    private static func readable(_ json: String) -> String? {
        if parses(json) { return json }
        guard json.contains("\\u") else { return nil }
        let better = mended(json)
        return parses(better) ? better : nil
    }
    /// The same JSON with "�" for half of a character pair (\ud83d without its \ude00), which is no text. A broken character
    /// ends no reply (docs/design/review-fixes.md §7).
    static func mended(_ json: String) -> String {
        let bytes = Array(json.utf8), backslash = UInt8(ascii: "\\")
        var made: [UInt8] = [], at = 0
        // What the \uXXXX at a place stands for.
        func unit(_ at: Int) -> Int {
            guard at + 6 <= bytes.count, bytes[at] == backslash, bytes[at + 1] == UInt8(ascii: "u") else { return 0 }
            return Int(String(decoding: bytes[(at + 2)..<(at + 6)], as: UTF8.self), radix: 16) ?? 0
        }
        while at < bytes.count {
            let first = unit(at)
            // What follows a backslash belongs to it.
            var length = bytes[at] == backslash ? 2 : 1
            if (0xD800...0xDBFF).contains(first), (0xDC00...0xDFFF).contains(unit(at + 6)) { length = 12 }
            else if (0xD800...0xDFFF).contains(first) { made += Array("\\ufffd".utf8); at += 6; continue }
            made += bytes[at..<min(at + length, bytes.count)]
            at += length
        }
        return String(decoding: made, as: UTF8.self)
    }

    /// What a tool call's arguments say, and whether the reply stopped inside them. nil when they are not a JSON object.
    static func arguments(_ written: String, lengthLimit: Bool = false) -> (json: String, cut: Bool)? {
        let text = WrittenText(written)
        guard text.past(0) < text.end else { return ("{}", false) }
        guard let open = text.find("{", from: 0), case let read = read(text, at: open), read.state != .unreadable else { return nil }
        return (read.json, !read.runs(lengthLimit: lengthLimit))
    }
}

extension ModelReply {
    /// Reads the calls as they were written (docs/design/review-fixes.md §6). One the reply stopped inside of, or whose
    /// arguments are not a JSON object, keeps only what was complete and is marked as not to be run: half a file is
    /// neither saved nor kept in the conversation.
    mutating func readCalls() {
        let limited = finishReason == "length"
        for index in toolCalls.indices where toolCalls[index].notRun == nil {
            let written = toolCalls[index].arguments, read = WrittenJSON.arguments(written, lengthLimit: limited)
            toolCalls[index].arguments = read?.json ?? "{}"
            // Without arguments, only the last call of a reply can be the one it stopped inside of.
            let nothing = limited && index == toolCalls.count - 1 && written.allSatisfy(\.isWhitespace)
            if read == nil { toolCalls[index].notRun = "The arguments of this \(toolCalls[index].name) call are not a valid JSON object, so it was not run. Send the call again with valid JSON arguments." }
            else if read?.cut == true || nothing { toolCalls[index].notRun = WrittenJSON.cutWords }
        }
    }
}

/// A reply's text as bytes: a place in it is a number. Looking for a mark again goes on from where the last look for it
/// ended, so a reply full of marks is read in one pass.
final class WrittenText {
    let bytes: [UInt8]
    /// Where each mark was last looked for from, and where it stands from there on; the end of the text for nowhere.
    private var looked: [String: (from: Int, at: Int)] = [:]
    /// Where the values of calls written with tags end, once it was asked.
    var valueEnds: [ToolCallRecovery.ValueEnds] = []
    init(_ text: String) { bytes = Array(text.utf8) }

    var end: Int { bytes.count }
    subscript(range: Range<Int>) -> String { String(decoding: bytes[range], as: UTF8.self) }

    func starts(_ what: String, at: Int) -> Bool { at <= end && bytes[at...].starts(with: what.utf8) }
    /// The first place of `what` from `from` on.
    func find(_ what: String, from: Int) -> Int? {
        if let last = looked[what], last.from <= from, from <= last.at { return last.at < end ? last.at : nil }
        let mark = Array(what.utf8)
        guard let first = mark.first, from < end else { return nil }
        let found = bytes.withUnsafeBufferPointer { all -> Int in
            guard let base = all.baseAddress else { return 0 }
            var at = from
            while at + mark.count <= all.count, let next = memchr(base + at, Int32(first), all.count - at) {
                at = UnsafeRawPointer(next) - UnsafeRawPointer(base)
                if at + mark.count <= all.count, memcmp(base + at, mark, mark.count) == 0 { return at }
                at += 1
            }
            return all.count
        }
        looked[what] = (from, found)
        return found < end ? found : nil
    }
    /// Past the spaces and line breaks at a place.
    func past(_ from: Int) -> Int {
        var at = from
        while at < end {
            switch bytes[at] {
            case UInt8(ascii: " "), UInt8(ascii: "\n"), UInt8(ascii: "\r"), UInt8(ascii: "\t"): at += 1
            default: return at
            }
        }
        return at
    }
}
