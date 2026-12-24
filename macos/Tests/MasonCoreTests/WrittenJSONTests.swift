import XCTest
@testable import MasonCore

/// The JSON of a tool call as a model writes it (docs/design/review-fixes.md §6 and §11): brackets may be added at the end,
/// text between quotes is neither changed nor closed.
final class WrittenJSONTests: XCTestCase {
    func read(_ text: String) -> WrittenJSON { WrittenJSON.read(WrittenText(text), at: 0) }

    func testACompleteCallStaysAsItWasWritten() {
        for whole in ["{\"a\":1}", "{ \"re\" : \"x{2,} [^,] ,} ,]\" }", "[{\"a\":[1,2]}]", "{\"a\":\"\\\"}\\\\\"}", "{\"name\":\"Zoë · 東京 🐻\"}", "{\"a\":-1.5e+3,\"b\":null}"] {
            XCTAssertEqual(read(whole).state, .whole, whole)
            XCTAssertEqual(read(whole).json, whole)
            XCTAssertTrue(read(whole).runs(lengthLimit: true), whole)
        }
        let comma = read("{\"re\":\"a{2,}\",\"n\":[1,2,],}")
        XCTAssertEqual(comma.state, .whole)
        XCTAssertEqual(comma.json, "{\"re\":\"a{2,}\",\"n\":[1,2]}", "a comma before a closing bracket is dropped between values, never inside text")
    }

    func testMissingBracketsAreAdded() {
        for (text, json) in [("{\"path\":\"a\",\"edits\":[{\"old\":\"x\"}", "{\"path\":\"a\",\"edits\":[{\"old\":\"x\"}]}"), ("{\"path\":\"a\"", "{\"path\":\"a\"}"), ("{\"path\":\"a\",", "{\"path\":\"a\"}")] {
            XCTAssertEqual(read(text).state, .closed, text)
            XCTAssertEqual(read(text).json, json, text)
            XCTAssertTrue(read(text).runs(lengthLimit: false), text)
            XCTAssertFalse(read(text).runs(lengthLimit: true), "a reply that reached its length limit may lack more than brackets: " + text)
        }
    }

    func testUnfinishedTextIsNeverClosed() {
        for (text, kept) in [("{\"path\":\"a\",\"content\":\"half", "{\"path\":\"a\"}"), ("{\"path\":\"a\",\"content\":\"half\\", "{\"path\":\"a\"}"), ("{\"path\":\"a\",\"limit\":", "{\"path\":\"a\"}"),
                             ("{\"path\":\"a\",\"lim", "{\"path\":\"a\"}"), ("{\"path\":\"a", "{}"), ("{\"path\":\"a\",\"edits\":[{\"old\":\"x\",\"new\":\"y", "{\"path\":\"a\",\"edits\":[{\"old\":\"x\"}]}"), ("{\"on\":tru", "{}")] {
            XCTAssertEqual(read(text).state, .cut, text)
            XCTAssertEqual(read(text).json, kept, "only what was complete is kept: " + text)
            XCTAssertFalse(read(text).runs(lengthLimit: false), text)
        }
    }

    func testWhatIsNotJSONIsNotReadAsACall() {
        for text in ["{read it}", "{\"a\" 1}", "", "words", "{\"a\":\"b\"(", "{'a':1}"] { XCTAssertEqual(read(text).state, .unreadable, text) }
    }

    /// The arguments kept in the conversation are always JSON: newer llama.cpp servers refuse a history in which they are not.
    func testTheArgumentsOfEveryCallAreJSONAfterReading() throws {
        for written in ["", "  ", "{\"path\":\"a.txt\"", "{\"path\":\"a", "not json", "{'path':'a'}", "[1]", "\"text\"", "{\"a\":1} and more"] {
            for finish in ["length", "stop", nil] {
                var reply = ModelReply(toolCalls: [ToolCall(id: "1", name: "read_file", arguments: written)], finishReason: finish)
                reply.readCalls()
                XCTAssertNotNil(try? JSONSerialization.jsonObject(with: Data(reply.toolCalls[0].arguments.utf8)) as? [String: Any], written + " → " + reply.toolCalls[0].arguments)
                let once = reply.toolCalls
                reply.readCalls()
                XCTAssertEqual(reply.toolCalls, once, "reading twice changes nothing")
            }
        }
    }

    func testTheWordsBeforeACallAreKeptWithoutTheCall() {
        let call = "{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}"
        for text in ["Both files.\n\n<tool_call>\n" + call + "\n</tool_call>\n<tool_call>\n" + call + "\n</tool_call>", "Both files.\n```json\n" + call + "\n```", "Both files.\n```json\n<tool_call>" + call + "</tool_call>\n```"] {
            XCTAssertEqual(ToolCallRecovery.recoverAll(from: text, tools: Agent.tools).before, "Both files.", text)
        }
        XCTAssertEqual(ToolCallRecovery.recoverAll(from: "Just an answer.", tools: Agent.tools).before, "Just an answer.")
    }

    /// A small model can repeat itself until its context is full. Such a reply is read in one pass, whatever it repeats.
    func testLongRepliesAreReadQuickly() {
        let call = "{\"name\":\"write_file\",\"arguments\":{\"path\":\"a.js\",\"content\":\""
        let content = String(repeating: "if (a[1] == '{') { return \\\"</tool_call>\\\"; }\\n", count: 10_000)
        for (what, text) in [("open marks", String(repeating: "<tool_call>", count: 20_000)),
                             ("blocks that never end", String(repeating: "<tool_call> ```\n<function=x> {\"a\": ", count: 10_000)),
                             ("calls that never end", String(repeating: "<tool_call>" + call, count: 5_000)),
                             ("blocks of a tool Mason has", String(repeating: "<function=read_file>\n<parameter=path>\na\n", count: 10_000)),
                             ("values that don't end", "<function=read_file>" + String(repeating: "<parameter=path></parameter> then ", count: 10_000)),
                             ("calls to a tool Mason does not have", String(repeating: "<tool_call>{\"name\":\"nope\",\"arguments\":{}}</tool_call>\n", count: 5_000)),
                             ("a long file", "<tool_call>\n" + call + content + "\"}}\n</tool_call>"),
                             ("half of a long file", "<tool_call>\n" + call + content)] {
            for cut in [false, true] {
                let began = Date()
                _ = ToolCallRecovery.recoverAll(from: text, tools: Agent.tools, lengthLimit: cut)
                let took = Date().timeIntervalSince(began)
                XCTAssertLessThan(took, 5, what)
                print("read \(text.utf8.count) bytes of \(what) in \(took) s")
            }
        }
    }
}
