import Foundation

/// `mason exec --output-schema FILE` (docs/design/harness-parity.md §14): the final answer is JSON that follows the
/// schema. The request says so; an answer that does not is asked for once more as JSON only, with the schema as the
/// server's response format.
public enum ExecOutput {
    public static func instruction(_ schema: [String: Any]) -> String {
        let text = (try? JSONSerialization.data(withJSONObject: schema, options: [.sortedKeys])).map { String(decoding: $0, as: UTF8.self) } ?? "{}"
        return "When you are done, your final answer must be only a JSON value that follows this JSON Schema, with no other text:\n" + text
    }

    /// The JSON in an answer: the whole answer, or a fenced block.
    public static func extract(_ answer: String) -> String? {
        let trimmed = answer.trimmingCharacters(in: .whitespacesAndNewlines)
        if (try? JSONSerialization.jsonObject(with: Data(trimmed.utf8), options: [.fragmentsAllowed])) != nil { return trimmed }
        for match in Rx.matches(#"```(?:json)?\s*\n([\s\S]*?)```"#, in: answer) where match.count > 1 {
            let body = match[1].trimmingCharacters(in: .whitespacesAndNewlines)
            if (try? JSONSerialization.jsonObject(with: Data(body.utf8), options: [.fragmentsAllowed])) != nil { return body }
        }
        return nil
    }

    /// What is wrong with the answer against the schema; nil when it follows it. Checks type, required, properties,
    /// additionalProperties false, items and enum: what output schemas use.
    public static func check(_ answer: String, schema: [String: Any]) -> String? {
        guard let value = try? JSONSerialization.jsonObject(with: Data(answer.trimmingCharacters(in: .whitespacesAndNewlines).utf8), options: [.fragmentsAllowed]) else {
            return "The final answer is not JSON."
        }
        return validate(value, schema, at: "$")
    }

    static func validate(_ value: Any, _ schema: [String: Any], at path: String) -> String? {
        if let options = schema["enum"] as? [Any], !options.contains(where: { same($0, value) }) { return "\(path) is not one of the allowed values." }
        let types = (schema["type"] as? [String]) ?? (schema["type"] as? String).map { [$0] } ?? []
        if !types.isEmpty, !types.contains(where: { matches(value, type: $0) }) { return "\(path) should be \(types.joined(separator: " or "))." }
        if let object = value as? [String: Any] {
            for key in schema["required"] as? [String] ?? [] where object[key] == nil { return "\(path).\(key) is required." }
            let properties = schema["properties"] as? [String: Any] ?? [:]
            for (key, item) in object {
                if let inner = properties[key] as? [String: Any] { if let problem = validate(item, inner, at: path + "." + key) { return problem } }
                else if schema["additionalProperties"] as? Bool == false { return "\(path).\(key) is not allowed." }
            }
        }
        if let array = value as? [Any], let items = schema["items"] as? [String: Any] {
            for (index, item) in array.enumerated() { if let problem = validate(item, items, at: "\(path)[\(index)]") { return problem } }
        }
        return nil
    }

    static func matches(_ value: Any, type: String) -> Bool {
        let number = value as? NSNumber
        let isBool = number.map { String(cString: $0.objCType) == "c" } ?? (value is Bool)
        switch type {
        case "object": return value is [String: Any]
        case "array": return value is [Any]
        case "string": return value is String
        case "boolean": return isBool
        case "integer": return !isBool && number.map { $0.doubleValue.rounded() == $0.doubleValue } == true
        case "number": return !isBool && number != nil
        case "null": return value is NSNull
        default: return true
        }
    }

    static func same(_ a: Any, _ b: Any) -> Bool {
        guard let left = try? JSONSerialization.data(withJSONObject: [a], options: [.sortedKeys]),
              let right = try? JSONSerialization.data(withJSONObject: [b], options: [.sortedKeys]) else { return false }
        return left == right
    }

    /// One more model call for the final answer as JSON only, with the schema as the response format when the
    /// server takes one.
    public static func ask(_ model: ChatModel, messages: [ChatMessage], schema: [String: Any]) async throws -> String? {
        var asking = messages
        asking.append(ChatMessage(role: "user", content: "Give your final answer again as only JSON that follows the schema, with no other text."))
        if let client = model as? OpenAIClient {
            let saved = client.extraBody
            client.extraBody["response_format"] = ["type": "json_schema", "json_schema": ["name": "output", "schema": schema]] as [String: Any]
            defer { client.extraBody = saved }
            return extract(try await client.complete(messages: asking, tools: []) { _ in }.text)
        }
        return extract(try await model.complete(messages: asking, tools: []) { _ in }.text)
    }
}
