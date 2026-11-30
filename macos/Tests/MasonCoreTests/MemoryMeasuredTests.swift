import XCTest
@testable import MasonCore

/// The memory a model server Mason started took after loading, measured from its own process and recorded per
/// context size, so the ladder shows "18.0 GiB measured" as on Windows and Linux.
final class MemoryMeasuredTests: XCTestCase {
    var folder: URL!
    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-measured-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    func testAMeasuredStartIsRecordedAndShownOnTheLadder() throws {
        let pidFile = folder.appendingPathComponent("mason-abc.run.pid")
        try "4242\n".write(to: pidFile, atomically: true, encoding: .utf8)
        var asked: Int32?
        let gib = ModelServer.measuredGiB(pidFile: pidFile) { pid in asked = pid; return UInt64(18.0 * ModelMemory.gib) }
        XCTAssertEqual(asked, 4242)
        XCTAssertEqual(gib ?? 0, 18.0, accuracy: 0.001)
        XCTAssertNil(ModelServer.measuredGiB(pidFile: folder.appendingPathComponent("missing.pid")) { _ in 1 })
        XCTAssertNil(ModelServer.measuredGiB(pidFile: pidFile) { _ in nil }, "no reading stays unknown")

        ModelRecords.recordStart(key: "m.gguf", name: "M", context: 32768, memoryGiB: gib, home: folder)
        var record = try XCTUnwrap(ModelRecords.record("m.gguf", home: folder))
        XCTAssertEqual(record.contexts["32768"]?.memoryGiB ?? 0, 18.0, accuracy: 0.001)
        let text = try String(contentsOf: folder.appendingPathComponent("model-records.json"), encoding: .utf8)
        XCTAssertTrue(text.contains("\"memoryGiB\" : 18"))
        let profile = ModelMemoryProfile(weightBytes: 10 * ModelMemory.gib, kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 65536, unknownReason: "no estimate")
        XCTAssertEqual(ContextAdvice.note(32768, profile: profile, memory: nil, record: record), "started · no runs yet · 18.0 GiB measured")
        // After runs at that size the measurement stays with the record.
        record.contexts["32768"]?.runs = 3; record.contexts["32768"]?.peakPromptTokens = 21_400
        XCTAssertEqual(ContextAdvice.note(32768, profile: profile, memory: nil, record: record), "worked in 3 runs · peak 21.4K · 18.0 GiB measured")
    }

    func testTheWatcherWritesTheServersProcessIdAndRemovesItAtTheStop() throws {
        let run = folder.appendingPathComponent("mason-test.run")
        _ = FileManager.default.createFile(atPath: run.path, contents: nil)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = ["-c", ModelServer.watcher, "mason-model", run.path, run.path + ".log", "/bin/sleep", "30"]
        try process.run()
        let pidFile = URL(fileURLWithPath: run.path + ".pid")
        let deadline = Date().addingTimeInterval(5)
        while !FileManager.default.fileExists(atPath: pidFile.path), Date() < deadline { usleep(50_000) }
        let written = try String(contentsOf: pidFile, encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)
        XCTAssertNotNil(Int32(written))
        XCTAssertNotEqual(Int32(written), process.processIdentifier, "the server's own id, not the watcher's")
        try FileManager.default.removeItem(at: run)
        process.waitUntilExit()
        XCTAssertFalse(FileManager.default.fileExists(atPath: pidFile.path))
    }
}
