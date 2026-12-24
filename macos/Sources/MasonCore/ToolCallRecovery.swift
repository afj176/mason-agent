import Foundation

/// The markers a model's chat template puts around a tool call, such as `<tool_call>` … `</tool_call>` or
/// `<|tool_call_start|>` … `<|tool_call_end|>`. `close` is nil for a marker that runs to the end of the reply.
public struct CallMarkers: Equatable, Sendable {
    public var open: String
    public var close: String?
    public init(open: String, close: String?) { self.open = open; self.close = close }
}

/// Some local models write a tool call as text instead of using the server's tool-call channel
/// (docs/design/harness-parity.md §3). Mason reads it in the format the model's chat template uses: the markers come
/// from the template itself, bodies may be JSON or `<parameter=name>` blocks, several calls per reply are accepted and
/// almost-JSON is repaired (WrittenJSON). Text that is not a call is left alone; a call that cannot be read is reported,
/// so it goes back to the model with the reason.
public enum ToolCallRecovery {
    /// Markers every reply is read with, whatever the template says.
    public static let common = [CallMarkers(open: "<tool_call>", close: "</tool_call>")]

    /// A call read from the text. `cut`: the reply stopped inside it (docs/design/review-fixes.md §6).
    struct Found { var name: String; var arguments: String; var cut = false }
    /// The calls at one place of the reply, from the marker before them to where they end.
    struct Place { var at: Int; var end: Int; var calls: [Found] }
    /// What the reply is read with: the offered tools, and whether it stopped at its length limit.
    struct Rules {
        var tools: [String: ToolSpec]
        var lengthLimit: Bool
        func offers(_ name: String) -> Bool { tools[name] != nil }
        /// Whether a parameter of a tool is text.
        func isText(_ parameter: String, of tool: String) -> Bool {
            saysText((tools[tool]?.parameters["properties"] as? [String: Any])?[parameter])
        }
    }

    /// Whether a schema takes text and nothing else. Null beside it only means that the value may be left out.
    static func saysText(_ schema: Any?) -> Bool {
        guard let schema = schema as? [String: Any], let given = schema["type"] ?? schema["anyOf"] ?? schema["oneOf"] else { return false }
        if let type = given as? String { return type == "string" }
        var text = false
        for kind in given as? [Any] ?? [] {
            let type = kind as? String ?? (kind as? [String: Any])?["type"] as? String
            if type == "null" { continue }
            guard type == "string" || saysText(kind) else { return false }
            text = true
        }
        return text
    }

    /// The first readable call, for callers that take one.
    public static func recover(from text: String, tools: [ToolSpec], markers: [CallMarkers] = []) -> ToolCall? {
        recoverAll(from: text, tools: tools, markers: markers).calls.first
    }

    /// Every call the text holds, what was wrong when it looked like a call that could not be read, and the words before
    /// the first call. `lengthLimit`: the reply stopped at its length limit.
    public static func recoverAll(from text: String, tools: [ToolSpec], markers: [CallMarkers] = [], lengthLimit: Bool = false) -> (calls: [ToolCall], problem: String?, before: String) {
        let rules = Rules(tools: Dictionary(tools.map { ($0.name, $0) }, uniquingKeysWith: { first, _ in first }), lengthLimit: lengthLimit)
        // The fallback protocol takes 1 to 8 calls a reply (harness-like-codex-claude.md §4).
        let reply = readProtocol(text, lengthLimit: lengthLimit)
        if let reply, reply.calls.count > maxCalls {
            return ([], "Your reply put \(reply.calls.count) calls in tools. Put 1 to \(maxCalls) calls in one reply; they run in order.", text)
        }
        let written = WrittenText(text)
        // A call may write a file that holds another one, so the one around it is the call.
        let marked = marked(written, markers: markers + common, rules)
        var places: [Place] = []
        for found in [marked, blocks(written, rules), fenced(written, rules), whole(written, rules)] where found.contains(where: { $0.calls.contains { rules.offers($0.name) } }) {
            if places.isEmpty || (found[0].at < places[0].at && found[0].end > places[0].at) { places = found }
        }
        var calls: [ToolCall] = [], problem = places.isEmpty ? reply?.problem : nil, first = 0, fences = Fences()
        for place in places.isEmpty ? marked : places {
            if !place.calls.contains(where: { rules.offers($0.name) }), fences.isExample(written, place) { continue }
            // Nothing readable, or not even the tool's name arrived.
            if place.calls.isEmpty {
                problem = problem ?? (lengthLimit && place.end == written.end ? WrittenJSON.cutWords
                    : unreadable("the call inside the markers is neither JSON with name and arguments nor <function=…> with <parameter=…> blocks"))
            }
            for call in place.calls {
                guard rules.offers(call.name) else { problem = problem ?? unreadable("\(call.name) is not one of the offered tools"); continue }
                if calls.isEmpty { first = place.at }
                var one = ToolCall(id: "recovered_" + UUID().uuidString.prefix(8), name: call.name, arguments: call.arguments)
                if call.cut { one.notRun = WrittenJSON.cutWords }
                calls.append(one)
            }
        }
        guard !calls.isEmpty else { return ([], problem, text) }
        let before = written[0..<first].replacingOccurrences(of: #"```[A-Za-z_]*\s*$"#, with: "", options: .regularExpression)
        return (Array(calls.prefix(ModelReply.mostCalls)), nil, before.trimmingCharacters(in: .whitespacesAndNewlines))
    }
    static func unreadable(_ why: String) -> String {
        "Your tool call was written as text and could not be read: " + why + ". Call the tool again through the tool-call channel, or write it as JSON with name and arguments."
    }

    // MARK: markers from the template

    /// The call markers a chat template uses, read from the template text (llama.cpp `/props`, Ollama's template, or
    /// the GGUF `tokenizer.chat_template`).
    public static func markers(fromTemplate template: String) -> [CallMarkers] {
        var opens: [String] = []
        for pattern in [#"<\|?[A-Za-z_]*tool[_ ]?calls?(?:_(?:start|begin))?\|?>"#, #"<｜[^｜<>]*tool▁calls?▁begin｜>"#, #"\[TOOL_CALLS\]"#, #"<\|python_tag\|>"#, #"<function_calls>"#] {
            for match in Rx.matches(pattern, in: template, options: [.caseInsensitive]) where !opens.contains(match[0]) { opens.append(match[0]) }
        }
        var found: [CallMarkers] = []
        for open in opens where !open.hasPrefix("</") {
            let close: String?
            if open.contains("start") { close = open.replacingOccurrences(of: "start", with: "end") }
            else if open.contains("begin") { close = open.replacingOccurrences(of: "begin", with: "end") }
            else if open.hasPrefix("<|") || open.hasPrefix("[") { close = nil }
            else { close = "</" + open.dropFirst() }
            // A closing marker the template never writes is not waited for.
            let marker = CallMarkers(open: open, close: close.flatMap { template.contains($0) ? $0 : nil })
            if !found.contains(marker) { found.append(marker) }
        }
        // The calls section markers (DeepSeek's "calls begin") hold single-call markers inside; the single ones are enough.
        if found.contains(where: { $0.open.contains("call▁begin") }) { found.removeAll { $0.open.contains("calls▁begin") } }
        return found
    }

    // MARK: where a call stands

    /// The calls behind the markers. A marker is one only when a call follows it (docs/design/review-fixes.md §11); an
    /// answer may mention it.
    static func marked(_ text: WrittenText, markers: [CallMarkers], _ rules: Rules) -> [Place] {
        for marker in markers {
            var found: [Place] = [], at = 0
            while let start = text.find(marker.open, from: at) {
                at = start + marker.open.utf8.count
                guard callFollows(text, at, rules) else { continue }
                let (calls, end) = readCalls(text, at, marker, rules)
                found.append(Place(at: start, end: end, calls: calls))
                at = end
            }
            if !found.isEmpty { return found }
        }
        return []
    }

    /// Whether a call follows a marker: a "{" (alone or in a list), a `<function=…>` block, or the name of an offered tool
    /// where a call's name stands. Nothing after it is a call only when the reply stopped there.
    static func callFollows(_ text: WrittenText, _ from: Int, _ rules: Rules) -> Bool {
        var at = past(text, from)
        if text.starts("[", at: at) { at = past(text, at + 1) }
        guard at < text.end else { return rules.lengthLimit }
        if text.starts("{", at: at) || text.starts(functionOpen, at: at) { return true }
        if let name = named(text, at)?.name, rules.offers(name) || rules.offers(String(name.prefix { $0 != ":" })) { return true }
        guard rules.lengthLimit, text.end - at <= 100 else { return false }
        let rest = text[at..<text.end].trimmingCharacters(in: .whitespacesAndNewlines)
        return (Array(rules.tools.keys) + [functionOpen]).contains { $0.hasPrefix(rest) }
    }

    /// `<function=…>` blocks without markers. Without them, only calls to offered tools count.
    static func blocks(_ text: WrittenText, _ rules: Rules) -> [Place] {
        var found: [Place] = [], at = 0
        while let start = text.find(functionOpen, from: at) {
            let (calls, end) = functionBlocks(text, start, nil, rules)
            at = calls.isEmpty ? start + functionOpen.utf8.count : end
            // The bare tag in a sentence has neither parameters nor an end.
            let ends = [parameterOpen, functionClose].contains { (text.find($0, from: start) ?? end) < end }
            let offered = calls.filter { rules.offers($0.name) }
            if !offered.isEmpty, ends || calls.last?.cut == true { found.append(Place(at: start, end: end, calls: offered)) }
        }
        return found
    }

    /// The first code block that holds a call.
    static func fenced(_ text: WrittenText, _ rules: Rules) -> [Place] {
        var at = 0
        while let start = text.find(fence, from: at) {
            if let place = json(text, start, past(text, start), rules) { return [place] }
            at = text.find(fence, from: start + fence.utf8.count).map { $0 + fence.utf8.count } ?? text.end
        }
        return []
    }

    /// The whole reply as one JSON object.
    static func whole(_ text: WrittenText, _ rules: Rules) -> [Place] {
        let at = text.past(0)
        guard text.starts("{", at: at), let reply = json(text, at, at, rules) else { return [] }
        let after = text[reply.end..<text.end].trimmingCharacters(in: .whitespacesAndNewlines)
        return after.isEmpty || after.hasSuffix("}") ? [reply] : []
    }

    /// The calls to offered tools in the JSON at a place, or nil when there are none.
    static func json(_ text: WrittenText, _ start: Int, _ at: Int, _ rules: Rules) -> Place? {
        let read = WrittenJSON.read(text, at: at)
        guard read.state != .unreadable else { return nil }
        let offered = jsonCalls(read, lengthLimit: rules.lengthLimit).filter { rules.offers($0.name) }
        return offered.isEmpty ? nil : Place(at: start, end: read.end, calls: offered)
    }

    /// The code fences up to a place; the places come in order.
    struct Fences {
        var inside = false, at = 0
        /// What stands in a code block of an answer that goes on after it is an example, unless it calls an offered tool.
        mutating func isExample(_ text: WrittenText, _ place: Place) -> Bool {
            while let next = text.find(fence, from: at), next < place.at { inside.toggle(); at = next + fence.utf8.count }
            guard inside, let close = text.find(fence, from: place.end) else { return false }
            return text.past(close + fence.utf8.count) < text.end
        }
    }

    // MARK: bodies

    static let fence = "```", functionOpen = "<function=", functionClose = "</function>", parameterOpen = "<parameter=", parameterClose = "</parameter>"

    /// The calls from a place on: JSON (one, or a list), `<function=…>` blocks, or a name followed by its JSON arguments. A
    /// file being written may hold the closing marker itself, so a call ends where it ends, not at the first marker in it.
    static func readCalls(_ text: WrittenText, _ from: Int, _ marker: CallMarkers, _ rules: Rules) -> (calls: [Found], end: Int) {
        var at = past(text, from)
        if text.starts(functionOpen, at: at) { return functionBlocks(text, at, marker, rules) }
        // "name {json}" or "name\n{json}"; DeepSeek writes "function<sep>name\n```json {…} ```".
        let named = named(text, at)
        if let named { at = past(text, named.end) }
        if text.starts("{", at: at) || (named == nil && text.starts("[", at: at)), case let read = WrittenJSON.read(text, at: at), read.state != .unreadable {
            guard let named else { return (jsonCalls(read, lengthLimit: rules.lengthLimit), read.end) }
            return ([Found(name: named.name, arguments: read.json, cut: !read.runs(lengthLimit: rules.lengthLimit))], read.end)
        }
        let end = markersEnd(text, from, marker)
        guard let named, at == text.end, rules.lengthLimit else { return ([], end) }
        return ([Found(name: named.name, arguments: "{}", cut: true)], end)
    }

    /// Where the markers end a call: the closing one, the next opening one, or the end of the reply.
    static func markersEnd(_ text: WrittenText, _ from: Int, _ marker: CallMarkers?) -> Int {
        guard let marker else { return text.end }
        return min(marker.close.flatMap { text.find($0, from: from) } ?? text.end, text.find(marker.open, from: from) ?? text.end)
    }

    /// Past the spaces at a place, and the first line of a code block.
    static func past(_ text: WrittenText, _ from: Int) -> Int {
        let at = text.past(from)
        guard text.starts(fence, at: at) else { return at }
        // The call may begin on the fence's own line.
        let begins = text.bytes[at...].firstIndex { [UInt8(ascii: "\n"), UInt8(ascii: "{"), UInt8(ascii: "["), UInt8(ascii: "<")].contains($0) } ?? text.end
        return text.past(begins)
    }

    /// A tool's name where a call has it: before its arguments, a tag, a line break or the end, not in a sentence.
    static func named(_ text: WrittenText, _ from: Int) -> (name: String, end: Int)? {
        var start = separator(text, from) ?? from
        for prefix in ["<invoke name=\"", "functions."] where text.starts(prefix, at: start) { start += prefix.utf8.count }
        func isName(_ byte: UInt8) -> Bool {
            switch byte {
            case UInt8(ascii: "a")...UInt8(ascii: "z"), UInt8(ascii: "A")...UInt8(ascii: "Z"), UInt8(ascii: "0")...UInt8(ascii: "9"),
                 UInt8(ascii: "_"), UInt8(ascii: "."), UInt8(ascii: ":"), UInt8(ascii: "-"): return true
            default: return false
            }
        }
        var end = start
        while end < text.end, isName(text.bytes[end]) { end += 1 }
        guard end > start, !"0123456789.:-".utf8.contains(text.bytes[start]) else { return nil }
        while true {
            var after = end
            while after < text.end, text.bytes[after] == UInt8(ascii: " ") || text.bytes[after] == UInt8(ascii: "\t") { after += 1 }
            if after == text.end || "\r\n{[<(:\"".utf8.contains(text.bytes[after]) { return (text[start..<end], end) }
            // "read_file: the text" names the tool before the colon.
            guard let colon = text.bytes[start..<end].lastIndex(of: UInt8(ascii: ":")) else { return nil }
            end = colon
        }
    }
    /// Past "function<sep>", which DeepSeek writes before a call's name.
    static func separator(_ text: WrittenText, _ from: Int) -> Int? {
        let at = text.past(text.starts("function", at: from) ? from + 8 : from)
        guard text.starts("<", at: at), let close = text.bytes[(at + 1)...].firstIndex(where: { $0 == UInt8(ascii: "<") || $0 == UInt8(ascii: ">") }),
              text.bytes[close] == UInt8(ascii: ">"), text[at..<close].contains("sep") else { return nil }
        return text.past(close + 1)
    }

    /// The calls in a piece of JSON: a list of them, one, or a reply in the fallback protocol. Only the last one can be the
    /// one the reply stopped inside of, and only when it was still open.
    static func jsonCalls(_ read: WrittenJSON, lengthLimit: Bool) -> [Found] {
        guard let value = try? JSONSerialization.jsonObject(with: Data(read.json.utf8)) else { return [] }
        var list = [value], around = 0
        if let several = value as? [Any] { list = several; around = 1 }
        else if let object = value as? [String: Any], let listed = protocolCalls(object) { list = listed.calls; around = listed.around }
        let inside = !read.runs(lengthLimit: lengthLimit) && read.open > around
        return list.enumerated().compactMap { index, item in
            guard let object = item as? [String: Any], var one = call(object, lengthLimit: lengthLimit) else { return nil }
            if inside, index == list.count - 1 { one.cut = true }
            return one
        }
    }

    /// {"name": …, "arguments": {…}}, the OpenAI shape {"function": {…}}, or "parameters" for the arguments.
    static func call(_ object: [String: Any], lengthLimit: Bool) -> Found? {
        let inner = object["function"] as? [String: Any] ?? object
        guard let name = inner["name"] as? String ?? inner["tool"] as? String else { return nil }
        let raw = inner["arguments"] ?? inner["parameters"] ?? NSNull()
        if raw is NSNull { return Found(name: name, arguments: "{}") }
        if let text = raw as? String {
            guard let read = WrittenJSON.arguments(text, lengthLimit: lengthLimit), let given = (try? JSONSerialization.jsonObject(with: Data(read.json.utf8))) as? [String: Any] else { return nil }
            return Found(name: name, arguments: encoded(given), cut: read.cut)
        }
        return (raw as? [String: Any]).map { Found(name: name, arguments: encoded($0)) }
    }
    static func encoded(_ arguments: [String: Any]) -> String {
        (try? JSONSerialization.data(withJSONObject: arguments, options: [.sortedKeys])).map { String(decoding: $0, as: UTF8.self) } ?? "{}"
    }

    /// `<function=name><parameter=key>value</parameter>…</function>` blocks (Qwen3 Coder and others). A value without its
    /// closing tag is unfinished, so its call is too.
    static func functionBlocks(_ text: WrittenText, _ from: Int, _ marker: CallMarkers?, _ rules: Rules) -> (calls: [Found], end: Int) {
        var found: [Found] = [], at = from
        func next(_ what: String, _ from: Int) -> Int { text.find(what, from: from) ?? text.end }
        while case let start = text.past(at), text.starts(functionOpen, at: start) {
            let name = start + functionOpen.utf8.count, tag = next(">", name)
            guard tag < text.end, tag > name, tag - name <= 200, !text[name..<tag].contains(where: { $0.isWhitespace || "<\"'…".contains($0) }) else { break }
            let tool = text[name..<tag]
            at = tag + 1
            var arguments: [String: Any] = [:], unfinished = false
            var close = next(functionClose, at), stop = markersEnd(text, at, marker)
            while case let parameter = next(parameterOpen, at), parameter < close, parameter < stop {
                let value = next(">", parameter) + 1, ends = value > text.end ? text.end : valueEnd(text, value, marker, rules)
                if ends == text.end { unfinished = true; break }
                let key = text[(parameter + parameterOpen.utf8.count)..<(value - 1)]
                arguments[key] = self.value(text, value..<ends, isText: rules.isText(key, of: tool))
                // The value may hold the closing tags as text; the ones that count come after it.
                at = ends + parameterClose.utf8.count
                if close < at { close = next(functionClose, at) }
                if stop < at { stop = markersEnd(text, at, marker) }
            }
            // What stands after an unfinished value belongs to it, also when it looks like the call's end or another call.
            let closed = !unfinished && close < stop
            at = unfinished ? text.end : closed ? close + functionClose.utf8.count : stop
            found.append(Found(name: tool, arguments: encoded(arguments), cut: unfinished || (!closed && rules.lengthLimit)))
            // Another block before the closing marker.
            if marker != nil, case let another = next(functionOpen, at), another < markersEnd(text, at, marker) { at = another }
        }
        return (found, found.isEmpty ? markersEnd(text, at, marker) : at)
    }
    /// Where a parameter's value ends: at the closing tag after which the call goes on, with its next parameter or its own end,
    /// or after which the reply ends. The value may hold other ones: a project's XML, or an example of a call, whose parameters
    /// have closing tags of their own. When none is like that, the first one ends it, or in a reply that stopped at its length
    /// limit none does.
    static func valueEnd(_ text: WrittenText, _ from: Int, _ marker: CallMarkers?, _ rules: Rules) -> Int {
        if !text.valueEnds.contains(where: { $0.marker == marker }) { text.valueEnds.append(ValueEnds(text, marker)) }
        if let end = text.valueEnds.first(where: { $0.marker == marker })?.end(from) { return end }
        return rules.lengthLimit ? text.end : text.find(parameterClose, from: from) ?? text.end
    }
    /// Where the values of a reply end, for one pair of markers. Each tag is looked at once, from the last to the first, because
    /// where a value ends depends on the tags after it. So a reply full of them is still read in one pass.
    struct ValueEnds {
        let marker: CallMarkers?
        /// The places of the `<parameter=…>` and `</parameter>` tags, and where a value that is still open at each of them ends.
        private var tags: [Int] = [], ends: [Int?] = []

        init(_ text: WrittenText, _ marker: CallMarkers?) {
            self.marker = marker
            var at = 0
            while let tag = [parameterOpen, parameterClose].compactMap({ text.find($0, from: at) }).min() { tags.append(tag); at = tag + 1 }
            ends = Array(repeating: nil, count: tags.count + 1)
            let follows = [parameterOpen, functionClose, functionOpen] + [marker?.open, marker?.close].compactMap { $0 }
            var closing: [Int] = []
            for tag in tags.indices.reversed() {
                if text.starts(parameterClose, at: tags[tag]) {
                    closing.append(tag)
                    let next = text.past(tags[tag] + parameterClose.utf8.count)
                    ends[tag] = next == text.end || follows.contains(where: { text.starts($0, at: next) }) ? tags[tag] : ends[tag + 1]
                } else if let own = closing.popLast() {
                    // A tag that opens inside a value has a closing tag of its own, which ends only that.
                    ends[tag] = ends[own + 1]
                }
            }
        }
        /// The closing tag that ends a value from a place on; nil when the call goes on after none.
        func end(_ from: Int) -> Int? {
            var low = 0, high = tags.count
            while low < high {
                let middle = (low + high) / 2
                if tags[middle] < from { low = middle + 1 } else { high = middle }
            }
            return ends[low]
        }
    }
    /// A parameter's value, without the line breaks around it. For a parameter that is not text, one that reads as JSON (a
    /// number, true, a list) is that; anything else is text.
    static func value(_ text: WrittenText, _ range: Range<Int>, isText: Bool) -> Any {
        var range = range
        if text.starts("\n", at: range.lowerBound), !range.isEmpty { range = (range.lowerBound + 1)..<range.upperBound }
        if !range.isEmpty, text.bytes[range.upperBound - 1] == UInt8(ascii: "\n") { range = range.lowerBound..<(range.upperBound - 1) }
        let written = text[range]
        guard !isText, let parsed = try? JSONSerialization.jsonObject(with: Data(written.utf8), options: [.fragmentsAllowed]), !(parsed is String) else { return written }
        return parsed
    }

    // MARK: the fallback protocol

    /// The most calls one fallback reply may carry.
    public static let maxCalls = 8

    /// The calls of a fallback protocol reply: version 2's tools list, or version 1's one tool (null for none), and how many
    /// brackets are around each; nil when the object is not one.
    static func protocolCalls(_ object: [String: Any]) -> (calls: [Any], around: Int)? {
        if let list = object["tools"] as? [[String: Any]] { return (list, 2) }
        guard object["version"] != nil, object.keys.contains("tool") || object.keys.contains("tools") else { return nil }
        return ((object["tool"] as? [String: Any]).map { [$0] } ?? [], 1)
    }

    /// A reply written in the fallback protocol: what it says to the user, and its calls. nil for any other text.
    public static func protocolReply(_ text: String) -> (message: String, calls: [(String, String)])? {
        guard let reply = readProtocol(text, lengthLimit: false), reply.problem == nil else { return nil }
        return (reply.message, reply.calls.map { ($0.name, $0.arguments) })
    }
    /// The same, with what was wrong when it stopped before anything in it could be run.
    static func readProtocol(_ text: String, lengthLimit: Bool) -> (message: String, calls: [Found], problem: String?)? {
        let written = WrittenText(text), read = WrittenJSON.read(written, at: past(written, 0))
        guard read.state != .unreadable, let object = (try? JSONSerialization.jsonObject(with: Data(read.json.utf8))) as? [String: Any],
              object["version"] != nil || object["tools"] != nil else { return nil }
        let listed = protocolCalls(object), calls = listed == nil ? [] : jsonCalls(read, lengthLimit: lengthLimit)
        guard read.state == .cut, calls.isEmpty else { return listed == nil ? nil : (object["message"] as? String ?? "", calls, nil) }
        return ("", [], listed == nil ? "Your reply stopped before its JSON object was complete. Send it again, shorter." : WrittenJSON.cutWords)
    }
}
