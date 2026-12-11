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
/// almost-JSON is repaired. Text that is not a call is left alone; a call that cannot be read is reported, so it goes
/// back to the model with the reason.
public enum ToolCallRecovery {
    /// Markers every reply is read with, whatever the template says.
    public static let common = [CallMarkers(open: "<tool_call>", close: "</tool_call>")]

    /// The first readable call, for callers that take one.
    public static func recover(from text: String, tools: [ToolSpec], markers: [CallMarkers] = []) -> ToolCall? {
        recoverAll(from: text, tools: tools, markers: markers).calls.first
    }

    /// Every call the text holds, and what was wrong when it looked like a call that could not be read.
    public static func recoverAll(from text: String, tools: [ToolSpec], markers: [CallMarkers] = []) -> (calls: [ToolCall], problem: String?) {
        let names = Set(tools.map(\.name))
        // The fallback protocol takes 1 to 8 calls a reply (harness-like-codex-claude.md §4).
        if let reply = protocolReply(text), reply.calls.count > maxCalls {
            return ([], "Your reply put \(reply.calls.count) calls in tools. Put 1 to \(maxCalls) calls in one reply; they run in order.")
        }
        var calls: [ToolCall] = []
        var problems: [String] = []
        let marked = segments(in: text, markers: markers + common)
        for body in marked {
            let found = parse(body)
            if found.isEmpty { problems.append("the call inside the markers is neither JSON with name and arguments nor <function=…> with <parameter=…> blocks"); continue }
            for (name, arguments) in found {
                guard names.contains(name) else { problems.append("\(name) is not one of the offered tools"); continue }
                calls.append(ToolCall(id: "recovered_" + UUID().uuidString.prefix(8), name: name, arguments: arguments))
            }
        }
        if calls.isEmpty, marked.isEmpty {
            // Unmarked: XML-style function blocks, fenced blocks, then the whole reply as one JSON object.
            for (name, arguments) in functionBlocks(text) where names.contains(name) {
                calls.append(ToolCall(id: "recovered_" + UUID().uuidString.prefix(8), name: name, arguments: arguments))
            }
            if calls.isEmpty {
                for candidate in unmarkedCandidates(text) {
                    for (name, arguments) in parse(candidate) where names.contains(name) {
                        calls.append(ToolCall(id: "recovered_" + UUID().uuidString.prefix(8), name: name, arguments: arguments))
                    }
                    if !calls.isEmpty { break }
                }
            }
        }
        if !calls.isEmpty { return (calls, nil) }
        return ([], problems.first.map { "Your tool call was written as text and could not be read: " + $0 + ". Call the tool again through the tool-call channel, or write it as JSON with name and arguments." })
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

    /// The text between each open marker and its close (or the next open marker, or the end).
    static func segments(in text: String, markers: [CallMarkers]) -> [String] {
        var found: [String] = []
        for marker in markers {
            var rest = text[...]
            while let start = rest.range(of: marker.open) {
                rest = rest[start.upperBound...]
                var end = rest.endIndex
                if let close = marker.close, let closing = rest.range(of: close) { end = closing.lowerBound }
                if let next = rest.range(of: marker.open), next.lowerBound < end { end = next.lowerBound }
                let body = String(rest[..<end]).trimmingCharacters(in: .whitespacesAndNewlines)
                if !body.isEmpty { found.append(body) }
                rest = rest[end...]
                if let close = marker.close, rest.hasPrefix(close) { rest = rest.dropFirst(close.count) }
            }
            if !found.isEmpty { break }
        }
        return found
    }

    // MARK: bodies

    /// The calls in one body: a JSON object or array, `<function=…>` blocks, or a name followed by JSON arguments.
    static func parse(_ body: String) -> [(String, String)] {
        let blocks = functionBlocks(body)
        if !blocks.isEmpty { return blocks }
        var text = body
        // DeepSeek-style: "function<sep>name\n```json {…} ```": the name sits after the separator marker.
        if let match = Rx.matches(#"(?s)^(?:function)?\s*<[^<>]*sep[^<>]*>\s*([A-Za-z0-9_.:-]+)\s*(.*)$"#, in: text).first, match.count == 3 {
            if let arguments = repair(match[2]) { return [(match[1], arguments)] }
        }
        if text.hasPrefix("```") { text = repairedFence(text) }
        if let data = text.data(using: .utf8), let array = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] {
            return array.compactMap(call)
        }
        if let repaired = repair(text), let object = try? JSONSerialization.jsonObject(with: Data(repaired.utf8)) as? [String: Any] {
            if let listed = protocolCalls(object) { return listed }
            if let one = call(object) { return [one] }
        }
        // "name {json}" or "name\n{json}".
        if let match = Rx.matches(#"(?s)^([A-Za-z_][A-Za-z0-9_.-]*)\s*(\{.*)$"#, in: text).first, match.count == 3, let arguments = repair(match[2]) { return [(match[1], arguments)] }
        return []
    }

    // MARK: the fallback protocol

    /// The most calls one fallback reply may carry.
    public static let maxCalls = 8

    /// The calls of a fallback protocol reply: version 2's tools list, or version 1's one tool (null for none); nil when
    /// the object is not one.
    static func protocolCalls(_ object: [String: Any]) -> [(String, String)]? {
        if let list = object["tools"] as? [[String: Any]] { return list.compactMap(call) }
        guard object["version"] != nil, object.keys.contains("tool") || object.keys.contains("tools") else { return nil }
        if let one = object["tool"] as? [String: Any] { return call(one).map { [$0] } ?? [] }
        return []
    }

    /// A reply written in the fallback protocol: what it says to the user, and its calls. nil for any other text.
    public static func protocolReply(_ text: String) -> (message: String, calls: [(String, String)])? {
        var body = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if body.hasPrefix("```") { body = repairedFence(body) }
        guard body.hasPrefix("{"), let repaired = repair(body), let object = try? JSONSerialization.jsonObject(with: Data(repaired.utf8)) as? [String: Any],
              object["version"] != nil || object["tools"] != nil, let calls = protocolCalls(object) else { return nil }
        return ((object["message"] as? String) ?? "", calls)
    }

    /// {"name": …, "arguments": {…}}, the OpenAI shape {"function": {…}}, or "parameters" for the arguments.
    static func call(_ object: [String: Any]) -> (String, String)? {
        let inner = object["function"] as? [String: Any] ?? object
        guard let name = inner["name"] as? String ?? inner["tool"] as? String else { return nil }
        let raw = inner["arguments"] ?? inner["parameters"] ?? [String: Any]()
        if let text = raw as? String { return repair(text).map { (name, $0) } }
        guard JSONSerialization.isValidJSONObject(raw), let encoded = try? JSONSerialization.data(withJSONObject: raw, options: [.sortedKeys]),
              (try? JSONSerialization.jsonObject(with: encoded)) is [String: Any] else { return nil }
        return (name, String(decoding: encoded, as: UTF8.self))
    }

    /// `<function=name><parameter=key>value</parameter>…</function>` blocks (Qwen3 Coder and others). A value that
    /// reads as JSON (a number, true, a list) is kept as that; anything else is text.
    static func functionBlocks(_ text: String) -> [(String, String)] {
        var found: [(String, String)] = []
        for block in Rx.matches(#"(?s)<function=([A-Za-z0-9_.:-]+)>(.*?)(?:</function>|$)"#, in: text) where block.count == 3 {
            var arguments: [String: Any] = [:]
            for parameter in Rx.matches(#"(?s)<parameter=([A-Za-z0-9_.-]+)>\n?(.*?)\n?</parameter>"#, in: block[2]) where parameter.count == 3 {
                let value = parameter[2]
                if let data = value.data(using: .utf8), let parsed = try? JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed]), !(parsed is String) {
                    arguments[parameter[1]] = parsed
                } else {
                    arguments[parameter[1]] = value
                }
            }
            guard let encoded = try? JSONSerialization.data(withJSONObject: arguments, options: [.sortedKeys]) else { continue }
            found.append((block[1], String(decoding: encoded, as: UTF8.self)))
        }
        return found
    }

    /// JSON object texts worth trying when nothing was marked: fenced blocks, then the whole reply.
    static func unmarkedCandidates(_ text: String) -> [String] {
        var found: [String] = []
        for match in Rx.matches(#"```[A-Za-z_]*\s*\n([\s\S]*?)```"#, in: text) where match.count > 1 {
            found.append(match[1].trimmingCharacters(in: .whitespacesAndNewlines))
        }
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmed.hasPrefix("{"), trimmed.hasSuffix("}") { found.append(trimmed) }
        return found.filter { $0.hasPrefix("{") || $0.hasPrefix("[") }
    }

    static func repairedFence(_ text: String) -> String {
        guard let line = text.firstIndex(of: "\n"), let fence = text.range(of: "```", options: .backwards), fence.lowerBound > line else { return text }
        return String(text[text.index(after: line)..<fence.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Tool arguments written as almost-JSON: inside a code fence, with trailing commas, or with closing brackets or
    /// a closing quote missing (as Linux's repair_arguments). The repaired object as JSON text, or nil.
    public static func repair(_ written: String) -> String? {
        var text = written.trimmingCharacters(in: .whitespacesAndNewlines)
        if text.hasPrefix("```") { text = repairedFence(text) }
        guard let open = text.firstIndex(of: "{") else { return nil }
        text = String(text[open...])
        text = text.replacingOccurrences(of: #",\s*([}\]])"#, with: "$1", options: .regularExpression)
        var closers: [Character] = []
        var quoted = false, escaped = false
        var end = text.endIndex
        var index = text.startIndex
        while index < text.endIndex {
            let c = text[index]
            if quoted {
                if escaped { escaped = false } else if c == "\\" { escaped = true } else if c == "\"" { quoted = false }
            } else if c == "\"" { quoted = true }
            else if c == "{" { closers.append("}") }
            else if c == "[" { closers.append("]") }
            else if (c == "}" || c == "]"), !closers.isEmpty {
                closers.removeLast()
                if closers.isEmpty { end = text.index(after: index); break }
            }
            index = text.index(after: index)
        }
        text = String(text[..<end])
        if quoted { text += "\"" }
        text += String(closers.reversed())
        guard let data = text.data(using: .utf8), let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let encoded = try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys]) else { return nil }
        return String(decoding: encoded, as: UTF8.self)
    }
}
