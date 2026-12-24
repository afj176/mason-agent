import XCTest
@testable import MasonCore

/// Writing to a program that has gone is an ordinary error (docs/design/review-fixes.md §25). Without the handler the
/// signal ends the whole test program at the first of these writes.
final class BrokenPipeTests: XCTestCase {
    var folder: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-pipes-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: folder) }

    func testAWriteToAClosedPipeIsAnError() throws {
        BrokenPipe.handle()
        let pipe = Pipe()
        try pipe.fileHandleForReading.close()
        XCTAssertThrowsError(try pipe.fileHandleForWriting.write(contentsOf: Data("x".utf8)))
    }

    func testAHelperThatDoesNotReadItsInputIsAnOrdinaryFailure() async throws {
        // More than a pipe holds, so the write is still going on when the program ends.
        let input = Data(count: 4_000_000)
        do { _ = try await SymbolService.run(["/bin/sh", "-c", "exit 3"], input: input); XCTFail("it answered nothing") }
        catch { XCTAssertEqual((error as? MasonError)?.description, "The language service could not answer for this file.") }
        let hook = Hooks.execute("echo said", input: input, folder: folder, seconds: 20, environment: [:])
        XCTAssertEqual(hook.out, "said\n"); XCTAssertEqual(hook.code, 0)
    }

    /// A long session asks about many symbols: what the helper answered through is closed each time.
    func testAHelperThatAnsweredLeavesNoFileOpen() async throws {
        let helper = folder.appendingPathComponent("helper.sh")
        try "cat >/dev/null; echo x\n".write(to: helper, atomically: true, encoding: .utf8)
        func open() throws -> Int { try FileManager.default.contentsOfDirectory(atPath: "/dev/fd").count }
        _ = try await SymbolService.run(["/bin/sh", helper.path], input: Data("{}".utf8))  // what is opened once and kept
        let before = try open()
        for _ in 0..<20 {
            let said = try await SymbolService.run(["/bin/sh", helper.path], input: Data("{}".utf8))
            XCTAssertEqual(said, "x")
        }
        XCTAssertLessThan(try open(), before + 10)
    }

    func testAServerThatEndedIsAnOrdinaryFailure() async throws {
        let link = try McpStdio(McpServer(name: "notes", executable: "/bin/sh", arguments: ["-c", "exec 0<&-; exit 0"], timeoutSeconds: 10))
        while link.process.isRunning { try await Task.sleep(nanoseconds: 10_000_000) }
        do { _ = try await link.send("tools/list", [:], id: 1, limit: 10); XCTFail("nothing answers") }
        catch { XCTAssertEqual((error as? McpEnded)?.words, "notes stopped before answering tools/list.", "\(error)") }
    }

    /// `mason exec … 2>&1 | head`: what a run left out has nobody to read it, and the run goes on.
    func testARunGoesOnWhenNobodyReadsStderr() async throws {
        BrokenPipe.handle()
        let project = folder.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        try "Read this.\n@style.md\n".write(to: project.appendingPathComponent("AGENTS.md"), atomically: true, encoding: .utf8)
        try "Two spaces.".write(to: project.appendingPathComponent("style.md"), atomically: true, encoding: .utf8)
        let pipe = Pipe(), own = dup(2)
        try pipe.fileHandleForReading.close()
        dup2(pipe.fileHandleForWriting.fileDescriptor, 2)
        defer { dup2(own, 2); close(own) }
        var lines: [String] = []
        let code = await ScriptOperations.run(["exec", "--workspace", project.path, "--profile", folder.path + "/journal", "--prompt", "Hello"], home: folder.appendingPathComponent("home"),
                                              model: ScriptedModel([ModelReply(text: "Hi.")])) { lines.append($0) }
        XCTAssertEqual(code, 0)
        XCTAssertTrue(lines.contains { $0.contains("run.checks") && $0.contains("isn't trusted yet") }, lines.joined(separator: "\n"))
    }

    func testCommandsStillEndWhenWhatReadsThemHasGone() async throws {
        BrokenPipe.handle()
        let workspace = try Workspace(path: folder.path)
        // A program that inherits an ignored signal keeps this loop going for ever.
        let result = try await Shell.run("(while :; do echo y; done) | head -1; echo done", in: workspace, sandboxed: false, timeout: 20)
        XCTAssertFalse(result.timedOut)
        XCTAssertEqual(result.output, "y\ndone\n")
        XCTAssertEqual(Hooks.execute("(while :; do echo y; done) | head -1", input: Data(), folder: folder, seconds: 10, environment: [:]).out, "y\n")
    }
}
