import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §11: a tool call written as text. What stands between quotes is never changed, and an answer
/// that only mentions the words that mark a call is an answer.
final class TextCallTests: XCTestCase {
    static let qwen = ToolCallRecovery.markers(fromTemplate: "{% if tool_calls %}<tool_call>\n{{ call | tojson }}\n</tool_call>{% endif %}")
    static func json(_ value: Any) -> String { CutOffReplyTests.json(value) }
    func arguments(_ call: ToolCall?) -> [String: Any] { call.flatMap { (try? JSONSerialization.jsonObject(with: Data($0.arguments.utf8))) as? [String: Any] } ?? [:] }

    var base: URL!
    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-text-calls-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    func testWhatStandsBetweenQuotesIsNeverChanged() {
        for text in ["a{2,}b[^,]{0,}", "if (x) { y(1, 2, ); }", "[1, ]\n{\"a\": 1, }", "say \"hi\", } and \\{1,}\\ é ü 😀", "</tool_call> ``` <function=read_file>"] {
            let call = Self.json(["name": "edit_file", "arguments": ["path": "a.js", "old_text": text, "new_text": text + text]] as [String: Any])
            // The arguments come first in this text, so a comma too many goes after the name.
            for (how, written) in [("as it is", call), ("with a comma too many", call.dropLast() + ",}"), ("without its last bracket", String(call.dropLast()))] {
                for (place, reply) in [("between markers", "<tool_call>\n" + written + "\n</tool_call>"), ("in a code block", "```json\n" + written + "\n```")] {
                    let what = "an edit written \(place), \(how): \(text)"
                    let read = ToolCallRecovery.recoverAll(from: reply, tools: Agent.tools, markers: Self.qwen)
                    XCTAssertEqual(read.calls.map(\.name), ["edit_file"], what)
                    XCTAssertNil(read.problem, what)
                    XCTAssertEqual(arguments(read.calls.first)["old_text"] as? String, text, what)
                    XCTAssertEqual(arguments(read.calls.first)["new_text"] as? String, text + text, what)
                }
            }
        }
    }

    func testEveryFormatOfTheModelsIsRead() {
        let deepseek = ToolCallRecovery.markers(fromTemplate: "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>{{ name }}<｜tool▁call▁end｜><｜tool▁calls▁end｜>")
        let mistral = ToolCallRecovery.markers(fromTemplate: "{{ '[TOOL_CALLS]' + calls|tojson }}")
        let lfm = ToolCallRecovery.markers(fromTemplate: "<|tool_call_start|>{{ calls }}<|tool_call_end|>")
        let llama = ToolCallRecovery.markers(fromTemplate: "{{- '<|python_tag|>' + tool_call.name }}")
        let read = "{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}", given = "{\"path\":\"a.txt\"}"
        for (format, reply, markers) in [
            ("Qwen and Hermes", "I'll read it.\n<tool_call>\n" + read + "\n</tool_call>", Self.qwen),
            ("Qwen without the closing marker", "<tool_call>\n" + read, Self.qwen),
            ("Qwen with a code fence between the markers", "<tool_call>\n```json\n" + read + "\n```\n</tool_call>", Self.qwen),
            ("Qwen 3 Coder", "<tool_call>\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>\n</tool_call>", Self.qwen),
            ("Qwen 3 Coder without markers", "Reading.\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>", []),
            ("GLM 4", "<tool_call>read_file\n" + given + "\n</tool_call>", Self.qwen),
            ("a name before its arguments", "<tool_call>read_file " + given + "</tool_call>", Self.qwen),
            ("Mistral", "[TOOL_CALLS][" + read + "]", mistral),
            ("Mistral with spaces", "[TOOL_CALLS] [{\"name\": \"read_file\", \"arguments\": {\"path\": \"a.txt\"}}]", mistral),
            ("DeepSeek", "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>read_file\n```json\n" + given + "\n```<｜tool▁call▁end｜><｜tool▁calls▁end｜>", deepseek),
            ("LFM", "<|tool_call_start|>[" + read + "]<|tool_call_end|>", lfm),
            ("Llama", "<|python_tag|>" + read, llama),
            ("Llama with parameters", "<|python_tag|>{\"name\":\"read_file\",\"parameters\":" + given + "}", llama),
            ("the OpenAI shape", "<tool_call>{\"type\":\"function\",\"function\":" + read + "}</tool_call>", Self.qwen),
            ("arguments as text", "<tool_call>" + Self.json(["name": "read_file", "arguments": given]) + "</tool_call>", Self.qwen),
            ("a code block", "First I look at the file.\n```json\n" + read + "\n```\nThen I explain it.", []),
            ("a list in a code block", "```tool_code\n[" + read + "]\n```", []),
            ("the whole reply", read, []),
            ("the whole reply, one bracket short", "\n" + String(read.dropLast()) + "\n", []),
        ] as [(String, String, [CallMarkers])] {
            let found = ToolCallRecovery.recoverAll(from: reply, tools: Agent.tools, markers: markers)
            XCTAssertEqual(found.calls.map(\.name), ["read_file"], format)
            XCTAssertNil(found.problem, format)
            XCTAssertEqual(arguments(found.calls.first)["path"] as? String, "a.txt", format)
        }
        let two = "Both files.\n<tool_call>" + read + "</tool_call>\n<tool_call>" + read.replacingOccurrences(of: "a.txt", with: "b.txt") + "</tool_call>"
        XCTAssertEqual(ToolCallRecovery.recoverAll(from: two, tools: Agent.tools, markers: Self.qwen).calls.map { arguments($0)["path"] as? String }, ["a.txt", "b.txt"], "several calls are read in order")
    }

    /// A file that is itself JSON or a number arrives as the text it is; a parameter that takes a number gets one.
    func testTheTextOfAParameterStaysText() {
        for content in ["{\n  \"name\": \"shop\",\n  \"private\": true\n}", "[1, 2]", "42", "true", "null", "  indented\n\n"] {
            let reply = "<tool_call>\n<function=write_file>\n<parameter=path>\npackage.json\n</parameter>\n<parameter=content>\n" + content + "\n</parameter>\n</function>\n</tool_call>"
            let read = ToolCallRecovery.recoverAll(from: reply, tools: Agent.tools, markers: Self.qwen)
            XCTAssertEqual(arguments(read.calls.first)["content"] as? String, content, content)
        }
        let reply = "<tool_call>\n<function=read_file>\n<parameter=path>\n2026\n</parameter>\n<parameter=limit>\n40\n</parameter>\n</function>\n</tool_call>"
        let given = arguments(ToolCallRecovery.recoverAll(from: reply, tools: Agent.tools, markers: Self.qwen).calls.first)
        XCTAssertEqual(given["path"] as? String, "2026")
        XCTAssertEqual(given["limit"] as? Int, 40)
    }

    /// The ways a server's own tools say that they take text, some of it left out when there is none.
    func testAServersToolGetsItsTextAsItWasWritten() throws {
        let given = #"{"plain":{"type":"string"},"any":{"anyOf":[{"type":"string"},{"type":"null"}]},"one":{"oneOf":[{"type":"null"},{"type":"string"}]},"list":{"type":["string","null"]},"either":{"type":["string","number"]},"count":{"anyOf":[{"type":"integer"},{"type":"null"}]},"open":{}}"#
        let fields = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(given.utf8)) as? [String: Any]), texts = ["plain", "any", "one", "list"]
        let tool = ToolSpec(name: "mcp__files__write", description: "", parameters: ["type": "object", "properties": fields])
        for written in ["10", "true", "null", "{\n  \"name\": \"shop\",\n  \"private\": true\n}"] {
            let parameters = fields.keys.sorted().map { "<parameter=" + $0 + ">\n" + written + "\n</parameter>\n" }.joined()
            let read = ToolCallRecovery.recoverAll(from: "<function=mcp__files__write>\n" + parameters + "</function>", tools: [tool], markers: Self.qwen)
            let values = arguments(read.calls.first)
            for name in texts { XCTAssertEqual(values[name] as? String, written, name) }
            for name in ["either", "count", "open"] { XCTAssertNil(values[name] as? String, name + " is not only text: " + written) }
        }
    }

    static let answers = [
        "Qwen marks a call with <tool_call> and </tool_call>.",
        "The parser looks for `<tool_call>`, then for a name.",
        "The markers are:\n\n- `<tool_call>` before the call\n- `</tool_call>` after it\n\nread_file is one of the tools it can name.",
        "Use <tool_call> read_file when you want the text of a file.",
        "A call looks like this:\n\n```xml\n<tool_call>\n{\"name\": \"get_weather\", \"arguments\": {\"city\": \"Berlin\"}}\n</tool_call>\n```\n\nThe model writes the part between the markers.",
        "A call looks like this:\n\n```\n<tool_call>\n{\"name\": ..., \"arguments\": ...}\n</tool_call>\n```\n\nBoth fields are required.",
        "Templates with <function=…> put each value in <parameter=…> tags.",
        "I left the <tool_call>",
        "The setting is `{\"name\": \"read_file\"}` in the list of tools.",
    ]

    func testAnAnswerThatOnlyMentionsTheMarksIsAnAnswer() {
        for answer in Self.answers {
            let read = ToolCallRecovery.recoverAll(from: answer, tools: Agent.tools, markers: Self.qwen)
            XCTAssertEqual(read.calls.count, 0, answer)
            XCTAssertNil(read.problem, answer)
        }
        for bad in ["<tool_call>{\"name\":\"format_disk\",\"arguments\":{}}</tool_call>", "<tool_call>\n{read a.txt}\n</tool_call>",
                    "<tool_call>read_file a.txt</tool_call>\n<tool_call>{\"name\":\"read_file\",\"arguments\":[]}</tool_call>"] {
            let read = ToolCallRecovery.recoverAll(from: bad, tools: Agent.tools, markers: Self.qwen)
            XCTAssertEqual(read.calls.count, 0, bad)
            XCTAssertTrue(read.problem?.hasPrefix("Your tool call was written as text and could not be read: ") == true, "a call that cannot be read still goes back to the model: " + bad)
        }
    }

    func testARunShowsSuchAnAnswerWithoutAskingAgain() async throws {
        for answer in Self.answers {
            let store = try SessionStore(home: base.appendingPathComponent("home"))
            var session = try store.create(workspace: try Workspace(path: base.path).root.path, permission: .workspaceEdits)
            let model = ScriptedModel(Array(repeating: ModelReply(text: answer, finishReason: "stop"), count: 4))
            await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "How do models mark a call?")
            XCTAssertEqual(session.state, "Completed", answer)
            XCTAssertEqual(model.seen.count, 1, answer)
            XCTAssertEqual(session.turns.last?.answer, answer)
        }
    }

    func testAPatternIsSavedAsTheModelWroteIt() async throws {
        let file = base.appendingPathComponent("split.js")
        for last in ["}}", ",}}", "}"] {
            try "const parts = /x+/;\n".write(to: file, atomically: true, encoding: .utf8)
            let store = try SessionStore(home: base.appendingPathComponent("home"))
            var session = try store.create(workspace: try Workspace(path: base.path).root.path, permission: .workspaceEdits)
            let edit = "{\"name\":\"edit_file\",\"arguments\":{\"path\":\"split.js\",\"old_text\":\"/x+/\",\"new_text\":\"/[^,]{2,}/\"" + last
            let model = ScriptedModel([ModelReply(text: "<tool_call>\n" + edit + "\n</tool_call>", finishReason: "stop"), ModelReply(text: "Done.", finishReason: "stop")])
            await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "Match two or more characters.")
            XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "const parts = /[^,]{2,}/;\n", "ending in " + last)
        }
    }
}
