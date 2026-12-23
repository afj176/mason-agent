import XCTest
@testable import MasonCore

private func within(_ seconds: TimeInterval, for body: () -> Bool) async throws -> Bool {
    let limit = Date().addingTimeInterval(seconds)
    while Date() < limit { if body() { return true }; try await Task.sleep(nanoseconds: 20_000_000) }
    return body()
}

/// A command that leaves a program running ends when the command itself does, and Stop always ends it
/// (docs/design/review-fixes.md §25, docs/design/sandbox.md §8).
final class LeftRunningTests: XCTestCase {
    var folder: URL!, workspace: Workspace!
    final class Seen: @unchecked Sendable {
        private let lock = NSLock()
        private var data = Data()
        func add(_ more: Data) { lock.lock(); data.append(more); lock.unlock() }
        var all: Data { lock.lock(); defer { lock.unlock() }; return data }
    }

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-left-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        workspace = try Workspace(path: folder.path)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: folder) }

    /// A process id a command wrote into a file of the folder.
    func pid(_ name: String) throws -> pid_t {
        try XCTUnwrap(pid_t(String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)))
    }

    func testAServerLeftInTheBackgroundDoesNotKeepTheCommandRunning() async throws {
        let started = Date()
        let result = try await Shell.run("sleep 60 & echo $! > server; echo started", in: workspace, sandboxed: false, timeout: 40)
        XCTAssertEqual(result.output, "started\n")
        XCTAssertEqual(result.exitCode, 0)
        XCTAssertFalse(result.timedOut)
        XCTAssertLessThan(Date().timeIntervalSince(started), 5)
        let server = try pid("server")
        let gone = try await within(3) { !ProcessTree.running(server) }
        XCTAssertTrue(gone, "what a command leaves running ends with it, as on Linux and Windows")
    }

    func testTheLastOutputOfWhatIsLeftIsStillRead() async throws {
        let result = try await Shell.run("(sleep 0.2; echo late) & echo first; exit 7", in: workspace, sandboxed: false, timeout: 40)
        XCTAssertEqual(result.output, "first\nlate\n")
        XCTAssertEqual(result.exitCode, 7)
    }

    func testAProgramThatNeverStopsWritingDoesNotHoldTheCommand() async throws {
        let started = Date()
        let noisy = try await Shell.run("(while :; do echo y; done) & sleep 0.2; exit 0", in: workspace, sandboxed: false, timeout: 40)
        XCTAssertEqual(noisy.exitCode, 0)
        XCTAssertLessThan(Date().timeIntervalSince(started), 6)
    }

    func testOutputHeldOpenBySomethingUnknownIsNotWaitedFor() async throws {
        let pipe = Pipe(), seen = Seen()
        // This test keeps the writing end open, as a program nobody knows of would.
        let reader = OutputReader(pipe) { seen.add($0) }
        try pipe.fileHandleForWriting.write(contentsOf: Data("said".utf8))
        let started = Date()
        await reader.finish(within: 0.3)
        XCTAssertLessThan(Date().timeIntervalSince(started), 3)
        XCTAssertEqual(String(decoding: seen.all, as: UTF8.self), "said")
    }

    #if os(macOS)
    // Foundation on Linux says a program has ended only when everything it started has ended too, so these two are for the Mac.
    func testAProgramThatLeftTheGroupDoesNotHoldTheCommand() async throws {
        let started = Date()
        // It starts its own session at once, so nothing may know it any more when its parent has gone.
        let away = try await Shell.run("perl -e 'use POSIX qw(setsid); setsid(); sleep 20' & sleep 0.05; echo away", in: workspace, sandboxed: false, timeout: 40)
        XCTAssertEqual(away.output, "away\n")
        XCTAssertLessThan(Date().timeIntervalSince(started), 10)
    }

    func testAnInstallerThatLeavesAProgramRunningEnds() async {
        let started = Date()
        let result = await LanguageServers.runProgram(["/bin/sh", "-c", "sleep 20 & echo installed"], environment: [:], timeout: 40)
        XCTAssertEqual(result.status, 0); XCTAssertEqual(result.output, "installed\n")
        XCTAssertLessThan(Date().timeIntervalSince(started), 10)
    }
    #endif

    func testStopEndsACommandAndWhatItStarted() async throws {
        let folder = folder!, workspace = workspace!
        let run = Task { try await Shell.run("sleep 60 & echo $! > server; echo $$ > shell; sleep 60", in: workspace, sandboxed: false, timeout: 40) }
        let ready = try await within(10) { FileManager.default.fileExists(atPath: folder.appendingPathComponent("shell").path) }
        XCTAssertTrue(ready)
        let started = Date()
        run.cancel()
        do { _ = try await run.value; XCTFail("a stopped command gives no result") } catch { XCTAssertTrue(error is CancellationError) }
        XCTAssertLessThan(Date().timeIntervalSince(started), 3)
        let server = try pid("server"), shell = try pid("shell")
        let gone = try await within(3) { !ProcessTree.running(server) && !ProcessTree.running(shell) }
        XCTAssertTrue(gone)
    }

    func testStopWorksWhenNothingWatchesTheCommandAnyMore() async throws {
        let folder = folder!, workspace = workspace!
        let run = Task { try await Shell.run("echo $PPID > parent; echo $$ > shell; sleep 60", in: workspace, sandboxed: false, timeout: 40) }
        let ready = try await within(10) { (try? String(contentsOf: folder.appendingPathComponent("shell"), encoding: .utf8))?.hasSuffix("\n") == true }
        XCTAssertTrue(ready)
        // The command ended the program that ends it on a stop.
        let shell = try pid("shell")
        for other in ProcessTree.children(of: try pid("parent")) where other != shell { kill(other, SIGKILL) }
        let started = Date()
        run.cancel()
        do { _ = try await run.value; XCTFail("a stopped command gives no result") } catch { XCTAssertTrue(error is CancellationError) }
        XCTAssertLessThan(Date().timeIntervalSince(started), 6)
        let gone = try await within(3) { !ProcessTree.running(shell) }
        XCTAssertTrue(gone)
    }

    func testAllOutputArrivesInOrder() async throws {
        let seen = Seen()
        _ = try await Shell.run("i=0; while [ $i -lt 40000 ]; do echo \"line $i\"; i=$((i+1)); done", in: workspace, sandboxed: false, timeout: 60) { seen.add($0) }
        XCTAssertTrue(seen.all == Data((0..<40_000).map { "line \($0)\n" }.joined().utf8))
    }
}
