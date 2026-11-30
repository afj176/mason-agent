import XCTest
@testable import MasonCore

/// Model server logs stay bounded, as on Windows and Linux: old logs are pruned (a running server's is kept) and the
/// watcher cuts a running server's log back while the server keeps appending.
final class ModelLogTests: XCTestCase {
    var folder: URL!
    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-logs-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    func testOnlyTheNewestLogsAreKeptAndARunningServersLogStays() throws {
        let files = FileManager.default
        for i in 0..<12 {
            let log = folder.appendingPathComponent("mason-old\(100 + i).log")
            try "line\n".write(to: log, atomically: true, encoding: .utf8)
            try "{}".write(to: folder.appendingPathComponent("mason-old\(100 + i).json"), atomically: true, encoding: .utf8)
            try files.setAttributes([.modificationDate: Date().addingTimeInterval(Double(-6000 + i * 60))], ofItemAtPath: log.path)
        }
        _ = files.createFile(atPath: folder.appendingPathComponent("mason-old100.run").path, contents: nil)  // still running
        ModelServer.pruneLogs(in: folder, keep: 10)
        XCTAssertTrue(files.fileExists(atPath: folder.appendingPathComponent("mason-old100.log").path), "a running server's log stays")
        XCTAssertFalse(files.fileExists(atPath: folder.appendingPathComponent("mason-old101.log").path))
        XCTAssertFalse(files.fileExists(atPath: folder.appendingPathComponent("mason-old101.json").path))
        XCTAssertTrue(files.fileExists(atPath: folder.appendingPathComponent("mason-old102.log").path))
        XCTAssertTrue(files.fileExists(atPath: folder.appendingPathComponent("mason-old111.log").path))
    }

    func testTheWatcherCutsARunningServersLogAndTheServerCarriesOn() throws {
        let run = folder.appendingPathComponent("mason-cut.run"), log = folder.appendingPathComponent("mason-cut.log")
        _ = FileManager.default.createFile(atPath: run.path, contents: nil)
        _ = FileManager.default.createFile(atPath: log.path, contents: nil)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        // 6,000 lines of about 210 bytes in batches, then a pause so the watcher looks once more.
        let writer = "i=0; while [ $i -lt 6000 ]; do printf 'line %d %0200d\\n' $i 0; i=$((i+1)); done; sleep 2"
        process.arguments = ["-c", ModelServer.watcher, "mason-model", run.path, log.path, "/bin/sh", "-c", writer]
        var environment = ProcessInfo.processInfo.environment
        environment["MASON_LOG_CAP"] = "200000"; environment["MASON_LOG_TAIL"] = "50000"; environment["MASON_LOG_EVERY"] = "1"
        process.environment = environment
        try process.run()
        process.waitUntilExit()
        let text = try String(contentsOf: log, encoding: .utf8)
        XCTAssertFalse(text.contains("\0"), "the server kept writing at the new end")
        XCTAssertTrue(text.hasPrefix("[Mason kept the newest"), "the cut log says older lines were removed")
        XCTAssertTrue(text.contains("line 5999 "), "the newest lines are all there")
        XCTAssertLessThan(text.utf8.count, 260_000)
    }
}
