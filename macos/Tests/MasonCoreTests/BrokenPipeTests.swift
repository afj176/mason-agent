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

    func testAServerThatEndedIsAnOrdinaryFailure() async throws {
        let link = try McpStdio(McpServer(name: "notes", executable: "/bin/sh", arguments: ["-c", "exec 0<&-; exit 0"], timeoutSeconds: 10))
        while link.process.isRunning { try await Task.sleep(nanoseconds: 10_000_000) }
        do { _ = try await link.send("tools/list", [:], id: 1, limit: 10); XCTFail("nothing answers") }
        catch { XCTAssertEqual((error as? McpEnded)?.words, "notes stopped before answering tools/list.", "\(error)") }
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
