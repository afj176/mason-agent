import XCTest
@testable import MasonCore

/// Where a value ends in a call written as `<function=…><parameter=…>` (docs/design/review-fixes.md §11): the file being
/// written may hold the same tags. shared/tests/parameter-ends.json holds the cases every platform runs.
final class ParameterEndTests: XCTestCase {
    private struct Shared: Decodable { var texts, calls, whole, loose, cut: [String] }
    private func shared() throws -> Shared {
        var root = URL(fileURLWithPath: #filePath)
        while root.path != "/", !FileManager.default.fileExists(atPath: root.appendingPathComponent("shared/tests/parameter-ends.json").path) { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(Shared.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/parameter-ends.json")))
    }
    private func filled(_ reply: String, call: String = "", text: String) -> String {
        reply.replacingOccurrences(of: "{call}", with: call).replacingOccurrences(of: "{text}", with: text)
    }
    private func read(_ reply: String, lengthLimit: Bool = false) -> [ToolCall] {
        ToolCallRecovery.recoverAll(from: reply, tools: Agent.tools, markers: TextCallTests.qwen, lengthLimit: lengthLimit).calls
    }
    private func given(_ call: ToolCall?) -> [String: String]? {
        call.flatMap { (try? JSONSerialization.jsonObject(with: Data($0.arguments.utf8))) as? [String: String] }
    }
    private func writes(_ reply: String, _ content: String) {
        let calls = read(reply), two = reply.contains("b.txt")
        XCTAssertEqual(calls.map(\.name), two ? ["write_file", "read_file"] : ["write_file"], reply)
        XCTAssertEqual(given(calls.first), ["path": "notes.md", "content": content], reply)
        if two { XCTAssertEqual(given(calls.last), ["path": "b.txt"], reply) }
    }

    func testAFileThatHoldsTheTagsIsWrittenWhole() throws {
        let cases = try shared()
        for text in cases.texts {
            for call in cases.calls {
                for reply in cases.whole { writes(filled(reply, call: call, text: text), text) }
            }
        }
    }

    /// Models also leave out the end of a call, or write a sentence between two values.
    func testACallWithoutItsEndIsReadAsBefore() throws {
        for reply in try shared().loose { writes(reply, "Hello.") }
    }

    /// Half a file isn't written, and what stands in it isn't run.
    func testAReplyThatStopsInTheFileRunsNothing() throws {
        let cases = try shared()
        for text in cases.texts {
            for reply in cases.cut {
                let calls = read(filled(reply, text: text), lengthLimit: true)
                XCTAssertEqual(calls.map(\.name), ["write_file"], text)
                XCTAssertEqual(calls.first?.notRun, WrittenJSON.cutWords, text)
            }
        }
    }

    func testARunWritesTheWholeFile() async throws {
        let cases = try shared(), project = try RunProject(git: false)
        defer { project.remove() }
        for text in cases.texts {
            try? FileManager.default.removeItem(at: project.at("notes.md"))
            await project.run("Write it.", [ModelReply(text: filled(cases.whole[1], call: cases.calls[0], text: text), finishReason: "stop")])
            XCTAssertEqual(project.read("notes.md"), text)
        }
    }
}
