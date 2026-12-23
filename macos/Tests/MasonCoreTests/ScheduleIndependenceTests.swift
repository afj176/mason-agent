import XCTest
import Foundation
@testable import MasonCore

/// Every schedule stands on its own (docs/design/review-fixes.md §17): its time is saved before it runs, one whose project
/// folder is gone waits for its next time, and any of them can be switched off.
final class ScheduleIndependenceTests: XCTestCase {
    var base: URL!, home: URL!
    let endpoint = ModelEndpoint(url: "http://127.0.0.1:1", model: "stand-in")
    /// Twenty past twelve: five minutes after the hourly runs of these tests.
    let noon = Calendar.current.date(bySettingHour: 12, minute: 20, second: 0, of: Date(timeIntervalSince1970: 1_764_332_400))!

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-schedules-" + UUID().uuidString)
        home = base.appendingPathComponent("home")
        for name in ["shop", "away", "blog"] { try FileManager.default.createDirectory(at: base.appendingPathComponent(name), withIntermediateDirectories: true) }
        try Schedules.save([hourly("tidy", "shop"), hourly("report", "away"), hourly("tests", "blog")], home: home)
        try FileManager.default.moveItem(at: base.appendingPathComponent("away"), to: base.appendingPathComponent("away for now"))
    }
    override func tearDown() { try? FileManager.default.removeItem(at: base) }

    private func hourly(_ name: String, _ folder: String) -> Schedule {
        var made = Schedule(name: name, workspace: base.appendingPathComponent(folder).path, prompt: "Look around", endpoint: endpoint, auto: false, cadence: .hourly, hour: 0, minute: 15)
        made.created = noon.addingTimeInterval(-3 * 3600)
        return made
    }
    private func named(_ name: String) throws -> Schedule { try XCTUnwrap(Schedules.load(home: home).first { $0.name == name }) }
    private func command(_ text: String) throws -> String { try Schedules.command(text, home: home, workspace: base.appendingPathComponent("shop").path, endpoint: endpoint, now: noon) }

    /// What mason --run-due and the app do: everything that is due, one after another. `started` gets each run's schedule
    /// and the time that was saved for it when it started.
    private final class Started: @unchecked Sendable {
        private let lock = NSLock()
        private var runs: [(String, Date?)] = []
        func add(_ name: String, _ time: Date?) { lock.lock(); runs.append((name, time)); lock.unlock() }
        var names: [String] { lock.lock(); defer { lock.unlock() }; return runs.map(\.0).sorted() }
        var times: [Date?] { lock.lock(); defer { lock.unlock() }; return runs.map(\.1) }
        func clear() { lock.lock(); runs = []; lock.unlock() }
    }
    private func runDue(_ now: Date, _ started: Started) async -> [String: String] {
        var said: [String: String] = [:]
        let home = self.home!
        for schedule in Schedules.due(Schedules.load(home: home), now: now) {
            let run = await Schedules.run(schedule, home: home, program: "/bin/sh", whenDue: true, now: now, launch: { _ in
                started.add(schedule.name, Schedules.load(home: home).first { $0.id == schedule.id }?.lastRun)
            })
            if let outcome = run.outcome { said[schedule.name] = outcome }
        }
        return said
    }

    func testAMissingFolderHoldsUpNoOtherSchedule() async throws {
        let started = Started()
        var said = await runDue(noon, started)
        XCTAssertEqual(said["report"], "Project folder not found")
        XCTAssertEqual(said.values.filter { $0.hasPrefix("Started") }.count, 2, "\(said)")
        XCTAssertEqual(started.names, ["tests", "tidy"])
        XCTAssertEqual(started.times, [noon, noon], "the time is saved before the run starts")
        XCTAssertEqual(try named("report").lastRun, noon)
        for minutes in [1.0, 30] {
            said = await runDue(noon.addingTimeInterval(minutes * 60), started)
            XCTAssertEqual(said, [:], "none starts again before its next time")
        }

        // The drive is back: it runs at its next time, not at once.
        try FileManager.default.moveItem(at: base.appendingPathComponent("away for now"), to: base.appendingPathComponent("away"))
        started.clear()
        said = await runDue(noon.addingTimeInterval(31 * 60), started)
        XCTAssertEqual(said, [:])
        said = await runDue(noon.addingTimeInterval(3600), started)
        XCTAssertEqual(started.names, ["report", "tests", "tidy"])
    }

    func testEveryScheduleCanStillBeChanged() throws {
        let lines = try command("").components(separatedBy: "\n")
        XCTAssertTrue(lines[3].hasPrefix("report") && lines[3].contains("next "), lines[3])
        XCTAssertEqual(lines[5], "    Project folder not found")
        XCTAssertEqual(try command("off tidy"), "tidy is off.")
        XCTAssertEqual(try command("off report"), "report is off.")
        XCTAssertFalse(try named("tidy").enabled || named("report").enabled)
        XCTAssertEqual(try command("on report"), "report is on.")
        XCTAssertTrue(try command("add extra daily 09:00 -- Read the news").hasPrefix("Scheduled extra"))
        XCTAssertEqual(try command("remove extra"), "Removed extra.")
        XCTAssertEqual(try command("remove report"), "Removed report.")
        XCTAssertEqual(Schedules.load(home: home).map(\.name), ["tidy", "tests"])
        XCTAssertThrowsError(try Schedules.command("add nowhere daily 09:00 -- Look", home: home, workspace: base.appendingPathComponent("away").path, endpoint: endpoint, now: noon), "a new one needs a folder that is there")
    }

    func testTheAppAndTheCommandLineNeverStartTheSameRun() async throws {
        let started = Started(), now = noon
        let said = await withTaskGroup(of: Int.self) { group in
            for _ in 0..<6 { group.addTask { await self.runDue(now, started).count } }
            return await group.reduce(0, +)
        }
        XCTAssertEqual(started.names, ["tests", "tidy"], "six check at the same time, and each run starts once")
        XCTAssertEqual(said, 3, "only the one that started a run says so")

        // Seen as due, and switched off or removed before it could start.
        let later = noon.addingTimeInterval(3600), due = Schedules.due(Schedules.load(home: home), now: later)
        XCTAssertEqual(due.map(\.name), ["tidy", "report", "tests"])
        _ = try command("off tidy")
        _ = try command("remove tests")
        for schedule in [due[0], due[2]] {
            let run = await Schedules.run(schedule, home: home, program: "/bin/sh", whenDue: true, now: later, launch: { _ in XCTFail("\(schedule.name) starts") })
            XCTAssertNil(run.outcome)
        }
        XCTAssertFalse(try named("tidy").enabled)
        XCTAssertEqual(Schedules.load(home: home).count, 2)
        started.clear()
        let asked = await Schedules.run(try named("tidy"), home: home, program: "/bin/sh", now: later, launch: { _ in started.add("tidy", nil) })
        XCTAssertNotNil(asked.task, "the user asks for one that is off")
        XCTAssertFalse(try named("tidy").enabled)
    }

    func testAListThatCannotBeReadIsNeverWrittenOver() throws {
        let file = home.appendingPathComponent("schedules.json"), good = try Data(contentsOf: file)
        func said(_ text: String) -> String { do { return try command(text) } catch { return (error as? MasonError)?.description ?? "\(error)" } }
        for bad in [good.prefix(good.count / 2), Data("{}".utf8), Data("[{\"name\": \"tidy\"}]".utf8)] {
            try bad.write(to: file)
            XCTAssertEqual(said(""), "The list of schedules could not be read: schedules.json.")
            for change in ["add more hourly :15 -- Look around", "on tidy", "off tidy", "remove tidy"] {
                XCTAssertEqual(said(change), "The list of schedules could not be read: schedules.json. Nothing was changed.")
            }
            XCTAssertEqual(try Data(contentsOf: file), Data(bad))
            XCTAssertEqual(Schedules.load(home: home), [])
        }
        try good.write(to: file)
        XCTAssertEqual(said("off tidy"), "tidy is off.")
        try Data("\n".utf8).write(to: file)
        XCTAssertTrue(said("").hasPrefix("No schedules."))
        XCTAssertTrue(said("add more hourly :15 -- Look around").hasPrefix("Scheduled more"))
    }

    func testARunWhoseTimeCannotBeSavedDoesNotStart() async throws {
        // A folder stands where Mason keeps the file it locks while it changes the list.
        try FileManager.default.createDirectory(at: home.appendingPathComponent("schedules.json.lock"), withIntermediateDirectories: false)
        let started = Started()
        let said = await runDue(noon, started)
        XCTAssertEqual(started.names, [])
        XCTAssertEqual(said.count, 3)
        XCTAssertTrue(said.values.allSatisfy { $0.hasPrefix("Not started: its time could not be saved.") }, "\(said)")
    }
}
