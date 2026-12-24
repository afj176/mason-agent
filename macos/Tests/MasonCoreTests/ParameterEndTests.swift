import XCTest
@testable import MasonCore

/// Where a value ends in a call written as `<function=…><parameter=…>` (docs/design/review-fixes.md §11): the file being
/// written may hold the same tags.
final class ParameterEndTests: XCTestCase {
    private let texts = [
        "<parameters>\n  <parameter name=\"host\">localhost</parameter>\n  <parameter name=\"port\">80</parameter>\n</parameters>\n",
        "Close a value with </parameter> before the next one, and the call with </function>.",
        "</parameter>",
        "An example:\n\n<tool_call>\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>\n</tool_call>\n\nThat reads a.txt.",
        "<function=edit_file>\n<parameter=path>\na.txt\n</parameter>\n<parameter=old_text>\nx\n</parameter>\n</function>",
        "Each value stands in a <parameter=NAME> tag.",
        "one\r\n</parameter>\r\ntwo\r\n",
    ]
    private func block(_ tool: String, _ parameters: [(String, String)]) -> String {
        "<function=\(tool)>\n" + parameters.map { "<parameter=\($0)>\n\($1)\n</parameter>\n" }.joined() + "</function>"
    }
    private func read(_ reply: String, lengthLimit: Bool = false) -> [ToolCall] {
        ToolCallRecovery.recoverAll(from: reply, tools: Agent.tools, markers: TextCallTests.qwen, lengthLimit: lengthLimit).calls
    }
    private func given(_ call: ToolCall?) -> [String: String]? {
        call.flatMap { (try? JSONSerialization.jsonObject(with: Data($0.arguments.utf8))) as? [String: String] }
    }

    func testAFileThatHoldsTheTagsIsWrittenWhole() {
        for text in texts {
            for parameters in [[("path", "notes.md"), ("content", text)], [("content", text), ("path", "notes.md")]] {
                let one = block("write_file", parameters), other = block("read_file", [("path", "b.txt")])
                for reply in [one, "I'll write it.\n<tool_call>\n" + one + "\n</tool_call>", "<tool_call>\n" + one + "\n" + other + "\n</tool_call>",
                              "<tool_call>\n" + one + "\n</tool_call>\n<tool_call>\n" + other + "\n</tool_call>"] {
                    let calls = read(reply)
                    XCTAssertEqual(calls.map(\.name), reply.contains("b.txt") ? ["write_file", "read_file"] : ["write_file"], reply)
                    XCTAssertEqual(given(calls.first), ["path": "notes.md", "content": text], reply)
                    if calls.count > 1 { XCTAssertEqual(given(calls.last), ["path": "b.txt"], reply) }
                }
            }
        }
    }

    /// Models also leave out the end of a call, or write a sentence between two values.
    func testACallWithoutItsEndIsReadAsBefore() {
        let open = "<tool_call>\n<function=write_file>\n<parameter=path>\nnotes.md\n</parameter>\n", content = "<parameter=content>\nHello.\n</parameter>\n"
        for reply in [open + content, open + content + "</tool_call>", open + content + "<tool_call>\n" + block("read_file", [("path", "b.txt")]) + "\n</tool_call>",
                      open + "Now the text:\n" + content + "</function>\n</tool_call>"] {
            XCTAssertEqual(given(read(reply).first), ["path": "notes.md", "content": "Hello."], reply)
        }
    }

    /// Half a file isn't written, and what stands in it isn't run.
    func testAReplyThatStopsInTheFileRunsNothing() {
        let example = "Clean up:\n" + block("run_command", [("command", "make clean")]) + "\n"
        for text in texts + [example, example + example, example + "</tool_call>\n<tool_call>\n" + example] {
            for start in ["", "<tool_call>\n"] {
                let calls = read(start + "<function=write_file>\n<parameter=path>\nnotes.md\n</parameter>\n<parameter=content>\n" + text + "\nand", lengthLimit: true)
                XCTAssertEqual(calls.map(\.name), ["write_file"], text)
                XCTAssertEqual(calls.first?.notRun, WrittenJSON.cutWords, text)
            }
        }
    }

    func testARunWritesTheWholeFile() async throws {
        let project = try RunProject(git: false)
        defer { project.remove() }
        for text in texts {
            let written = "<tool_call>\n" + block("write_file", [("path", "notes.md"), ("content", text)]) + "\n</tool_call>"
            try? FileManager.default.removeItem(at: project.at("notes.md"))
            await project.run("Write it.", [ModelReply(text: written, finishReason: "stop")])
            XCTAssertEqual(project.read("notes.md"), text)
        }
    }
}
