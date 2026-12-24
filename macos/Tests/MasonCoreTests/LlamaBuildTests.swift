import XCTest
@testable import MasonCore

/// After a llama.cpp build has served a reply, the ones it replaces are removed, and nothing else is
/// (docs/design/review-fixes.md §21). Everything here happens in data folders of its own.
final class LlamaBuildTests: XCTestCase {
    var folder: URL!, home: String?
    let files = FileManager.default

    override func setUpWithError() throws {
        home = ProcessInfo.processInfo.environment["MASON_DATA_HOME"]
        folder = files.temporaryDirectory.appendingPathComponent("mason-builds-" + UUID().uuidString)
        try files.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws {
        if let home { setenv("MASON_DATA_HOME", home, 1) } else { unsetenv("MASON_DATA_HOME") }
        try? files.removeItem(at: folder)
    }

    /// Another data folder, with an empty folder for builds.
    func data(_ name: String) throws {
        setenv("MASON_DATA_HOME", folder.appendingPathComponent(name).path, 1)
        try files.createDirectory(at: LlamaRuntime.managedFolder, withIntermediateDirectories: true)
    }
    func program(_ server: URL) throws -> String {
        try files.createDirectory(at: server.deletingLastPathComponent(), withIntermediateDirectories: true)
        try Data("#!/bin/sh\nexit 1\n".utf8).write(to: server)
        try files.setAttributes([.posixPermissions: 0o755], ofItemAtPath: server.path)
        return server.path
    }
    @discardableResult func build(_ name: String) throws -> String { try program(LlamaRuntime.managedFolder.appendingPathComponent(name + "/bin/llama-server")) }
    var left: String { ((try? files.contentsOfDirectory(atPath: LlamaRuntime.managedFolder.path)) ?? []).sorted().joined(separator: " ") }

    func testTheOnesItReplacesGo() throws {
        try data("older")
        let now = try build("b9100"), own = try program(folder.appendingPathComponent("own/b8000/llama-server"))
        for name in ["b8000", "b9000", "b9000-2", "b9100-2", "b12000", ".b9300.partial-0a1b2c3d", "mine", ".b7000.removing-0a1b2c3d"] { try build(name) }
        try Data("kept".utf8).write(to: LlamaRuntime.managedFolder.appendingPathComponent("b1-notes.txt"))
        let before = left
        LlamaBuilds.pruneOlder(than: own, programs: { [] })
        XCTAssertEqual(left, before, "a build of the user's own that answered replaces none of Mason's")
        LlamaBuilds.pruneOlder(than: now, programs: { [] })
        XCTAssertEqual(left, ".b9300.partial-0a1b2c3d b1-notes.txt b12000 b9100 mine", "not a newer one, one that is being installed, or anything else")
        XCTAssertTrue(files.isExecutableFile(atPath: now)); XCTAssertTrue(files.isExecutableFile(atPath: own))
        // The one Mason starts next stays: the terminal may just have installed it.
        try data("next")
        let first = try build("b9100")
        try build("b9100-2"); try build("b9000")
        LlamaBuilds.pruneOlder(than: first, programs: { [] })
        XCTAssertEqual(left, "b9100 b9100-2")
    }

    func testTheChosenOneStays() throws {
        try data("chosen")
        let newest = try build("b9100"), chosen = try build("b8000")
        try build("b9000")
        try LlamaRuntime.choose(chosen)
        LlamaBuilds.pruneOlder(than: newest, programs: { [] })
        XCTAssertEqual(left, "b8000 b9100")
        // Settings that can't be read may name a build, so nothing goes.
        try Data("{\"llamaServer\": \"".utf8).write(to: Preferences.file)
        LlamaBuilds.pruneOlder(than: newest, programs: { [] })
        XCTAssertEqual(left, "b8000 b9100")
        try files.removeItem(at: Preferences.file)
        try LlamaRuntime.choose(nil)
        LlamaBuilds.pruneOlder(than: newest, programs: { [] })
        XCTAssertEqual(left, "b9100")
    }

    func testARunningOneStaysUntilTheNextTime() throws {
        try data("running")
        let newest = try build("b9100"), running = try build("b9000")
        LlamaBuilds.pruneOlder(than: newest, programs: { nil })
        XCTAssertEqual(left, "b9000 b9100", "nobody knows what runs")
        LlamaBuilds.pruneOlder(than: newest, programs: { ["/bin/sh", running] })
        XCTAssertEqual(left, "b9000 b9100")
        let sleeper = Process()
        #if os(Linux)
        // A build that really runs, started by nobody Mason knows.
        try files.removeItem(atPath: running); try files.copyItem(at: URL(fileURLWithPath: "/bin/sleep").resolvingSymlinksInPath(), to: URL(fileURLWithPath: running))
        sleeper.executableURL = URL(fileURLWithPath: running)
        #else
        sleeper.executableURL = URL(fileURLWithPath: "/bin/sleep")
        #endif
        sleeper.arguments = ["60"]
        try sleeper.run()
        let name = "/" + sleeper.executableURL!.lastPathComponent, limit = Date().addingTimeInterval(5)
        while Date() < limit, LlamaBuilds.running()?.contains(where: { $0.hasSuffix(name) }) != true { usleep(20_000) }
        XCTAssertEqual(LlamaBuilds.running()?.contains { $0.hasSuffix(name) }, true)
        #if os(Linux)
        LlamaBuilds.pruneOlder(than: newest)
        XCTAssertEqual(left, "b9000 b9100"); XCTAssertTrue(sleeper.isRunning)
        #endif
        sleeper.terminate(); sleeper.waitUntilExit()
        LlamaBuilds.pruneOlder(than: newest)
        XCTAssertEqual(left, "b9100")
    }

    func testLinksStayAndWhatTheyLeadToIsLeftAlone() throws {
        try data("links")
        let answered = try build("b9100"), elsewhere = URL(fileURLWithPath: try program(folder.appendingPathComponent("elsewhere/llama-server"))).deletingLastPathComponent()
        try build("b9000")
        let whole = LlamaRuntime.managedFolder
        try files.createSymbolicLink(at: whole.appendingPathComponent("b8000"), withDestinationURL: elsewhere)
        try files.createSymbolicLink(at: whole.appendingPathComponent("b9000/models"), withDestinationURL: elsewhere)
        LlamaBuilds.pruneOlder(than: answered, programs: { [] })
        XCTAssertEqual(left, "b8000 b9100"); XCTAssertTrue(files.fileExists(atPath: elsewhere.appendingPathComponent("llama-server").path))
        // The folder for builds is itself a link.
        try build("b7000")
        setenv("MASON_DATA_HOME", folder.appendingPathComponent("linked").path, 1)
        try files.createDirectory(at: LlamaRuntime.managedFolder.deletingLastPathComponent(), withIntermediateDirectories: true)
        try files.createSymbolicLink(at: LlamaRuntime.managedFolder, withDestinationURL: whole)
        LlamaBuilds.pruneOlder(than: LlamaRuntime.managedFolder.appendingPathComponent("b9100/bin/llama-server").path, programs: { [] })
        XCTAssertEqual(left, "b7000 b8000 b9100")
    }

    func testTheOldBuildGoesWhenTheNewOneHasAnswered() async throws {
        try data("served")
        try build("b9000")
        let fresh = LlamaRuntime.managedFolder.appendingPathComponent("b9100/llama-server"), model = try XCTUnwrap(StandInEngine.model(in: folder.appendingPathComponent("nova")))
        // It doesn't start, so the one before is still needed.
        let broken = try program(fresh)
        do { _ = try await ModelServer.start(model, runtime: broken, context: 4096, progress: { _ in }); XCTFail("it can't start") } catch {}
        try await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertEqual(left, "b9000 b9100")
        try StandInEngine.write(to: fresh, seen: folder.appendingPathComponent("args"))
        let started = try await ModelServer.start(model, runtime: fresh.path, context: 4096, progress: { _ in }); defer { started.stop() }
        let limit = Date().addingTimeInterval(20)
        while Date() < limit, left != "b9100" { try await Task.sleep(nanoseconds: 50_000_000) }
        XCTAssertEqual(left, "b9100"); XCTAssertTrue(started.isRunning)
    }
}
