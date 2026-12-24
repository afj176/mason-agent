import XCTest
@testable import MasonCore

/// docs/design/review-fixes.md §26: the language servers that the user names in language-servers.json. A list with a mistake in
/// it is named where the languages are listed, and once in a run that looks for one. What is right in it still counts.
final class NamedServersTests: XCTestCase {
    private var project: RunProject!, workspace: Workspace!
    private let unread = "The list of language servers could not be read: language-servers.json."
    private let good = #""odd": ["/bin/sh", "-c", "exit 0"]"#

    override func setUpWithError() throws {
        project = try RunProject()
        workspace = try Workspace(path: project.root.path)
        unsetenv("MASON_LANGUAGE_SERVERS")
    }
    override func tearDown() { unsetenv("MASON_LANGUAGE_SERVERS"); unsetenv("MASON_DATA_HOME"); project.remove() }

    private func save(_ list: String) throws { try Data(list.utf8).write(to: project.home.appendingPathComponent("language-servers.json")) }

    func testWhatIsRightInTheListCounts() async throws {
        for (list, isNamed, counts) in [
            ("{\(good)}", false, true), ("{}", false, false), ("", false, false), ("\0\0\0\0", false, false), (" \n", false, false),
            ("{\(good), \"zig\": 5}", true, true), ("{\"zig\": \"zls\", \(good)}", true, true), ("{\(good), \"zig\": []}", true, true),
            ("{\(good), \"zig\": [\"zls\", 5]}", true, true), ("{\(good), \"zig\": null}", true, true),
            ("{\(good)", true, false), ("[]", true, false), ("zig: zls", true, false)
        ] {
            try save(list)
            XCTAssertEqual(LanguageServers.problem(home: project.home), isNamed ? unread : nil, list)
            XCTAssertEqual(LanguageServers.server(for: "odd", home: project.home)?.command, counts ? ["/bin/sh", "-c", "exit 0"] : nil, list)
            for word in ["", "all"] {
                let said = try await LanguageServers.command(word, workspace: workspace, home: project.home)
                XCTAssertEqual(said.hasSuffix("\n" + unread), isNamed, said)
                XCTAssertEqual(said.contains(".odd files  ·  /bin/sh -c exit 0, named by you"), counts, said)
            }
        }
        try FileManager.default.removeItem(at: project.home.appendingPathComponent("language-servers.json"))
        XCTAssertNil(LanguageServers.problem(home: project.home))
        // A mistake in the variable leaves out no more than itself either.
        setenv("MASON_LANGUAGE_SERVERS", "{\(good), \"zig\": 5}", 1)
        XCTAssertNotNil(LanguageServers.server(for: "odd", home: project.home)); XCTAssertNil(LanguageServers.problem(home: project.home))
    }

    /// What a run says, and its turn afterwards.
    private func run(_ steps: ModelReply..., helper: Bool = false) async throws -> (said: [String], session: Session) {
        var session = project.session, said: [String] = []
        let agent = Agent(store: project.store, model: ScriptedModel(steps + [ModelReply(text: "Done.")]), approve: { _ in true }, emit: { if case .rulesUnread(let words) = $0 { said.append(words) } })
        agent.userHome = project.home; agent.hooksNeedSandbox = false
        if helper { agent.helperScope = [] }
        await agent.run(&session, request: "Do it.")
        return (said, session)
    }

    func testARunThatLooksForAServerNamesTheListOnce() async throws {
        try save("{\"zig\": \"zls\"}")
        let first = call("write_file", ["path": "One.zzz", "content": "one\n"]), second = call("write_file", ["path": "Two.zzz", "content": "two\n"])
        let asked = tool("inspect_symbol", #"{"path": "One.zzz", "line": 1, "column": 1, "mode": "definitions"}"#)
        var run = try await run(first, second, asked)
        XCTAssertEqual(run.said, [unread]); XCTAssertEqual(run.session.turns.last?.rulesUnread, unread, "the thread still says so later")
        XCTAssertFalse(run.session.activities.contains { $0.result.contains(unread) }, "it is for the user")
        run = try await self.run(asked)
        XCTAssertEqual(run.said, [unread])
        XCTAssertTrue(run.session.activities.last?.result.contains("No language server for .zzz files was found on this computer.") == true, "\(run.session.activities)")
        run = try await self.run(first, helper: true)
        XCTAssertEqual(run.said, [], "the request that started a helper says it")
        // Nobody looks for one here, or the list is right.
        run = try await self.run(call("run_command", ["command": "true"]))
        XCTAssertEqual(run.said, [])
        try save("{\(good)}")
        run = try await self.run(first, asked)
        XCTAssertEqual(run.said, []); XCTAssertNil(run.session.turns.last?.rulesUnread)
    }

    func testItStandsBesideWhatElseCouldNotBeRead() async throws {
        try save("{"); try project.write("mason.workflows.json", "[]")
        let run = try await run(call("write_file", ["path": "One.zzz", "content": "one\n"]))
        XCTAssertEqual(run.said.count, 2); XCTAssertEqual(run.said.last, unread)
        XCTAssertEqual(run.session.turns.last?.rulesUnread, run.said.joined(separator: "\n"))
    }

    func testAScriptIsToldWithItsAnswer() async throws {
        setenv("MASON_DATA_HOME", project.home.path, 1)
        try project.write("One.zzz", "one\n")
        for (list, ending) in [("{\"zig\": \"zls\"}", " " + unread), ("{\(good)}", "")] {
            try save(list)
            var lines: [String] = []
            let code = await ScriptOperations.run(["symbol", "--workspace", project.root.path, "--path", "One.zzz", "--line", "1", "--column", "1", "--mode", "definitions"]) { lines.append($0) }
            XCTAssertNotEqual(code, 0)
            let event = try XCTUnwrap(lines.last.flatMap { try? JSONSerialization.jsonObject(with: Data($0.utf8)) as? [String: Any] })
            XCTAssertEqual((event["data"] as? [String: Any])?["message"] as? String ?? "\(event)", "No language server for .zzz files was found on this computer." + ending)
        }
    }
}
