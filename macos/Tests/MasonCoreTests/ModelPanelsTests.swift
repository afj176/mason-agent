import XCTest
@testable import MasonCore

/// Files and Engine up front (docs/design/models-page.md): the shared examples, the two models beside the card, what the
/// engine's tab, panel and line say, and the end of /models.
final class ModelPanelsTests: XCTestCase {
    func rules() throws -> [String: Any] {
        let file = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("shared/models/panels.json")
        return try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
    }
    func bytes(_ gib: Any?) -> Int64 { Int64(((gib as! NSNumber).doubleValue * 1_073_741_824).rounded()) }

    // MARK: the shared examples

    func testTheTabsFollowTheSharedExamples() throws {
        let r = try rules(), files = r["filesTab"] as! [[String: Any]], engine = r["engineTab"] as! [[String: Any]]
        XCTAssertFalse(files.isEmpty); XCTAssertFalse(engine.isEmpty)
        for c in files {
            let jobs = (c["jobs"] as! [[String: Any]]).map { job -> DownloadJob in
                let received = bytes(job["received"]), total = bytes(job["total"])
                let states: [String: DownloadJobState] = ["downloading": .running(fraction: Double(received) / Double(total)), "waiting": .queued, "paused": .paused, "stopped": .attention]
                return DownloadJob(states[job["state"] as! String]!, received: received, total: total)
            }
            XCTAssertEqual(ModelPanels.filesTab(jobs), ModelPanels.News(c["text"] as! String, warn: c["warn"] as! Bool), "\(c["why"]!)")
        }
        for c in engine {
            let news = ModelPanels.engineTab(installed: c["installed"] as! Bool, problem: c["problem"] as! Bool, working: c["working"] as! Bool, update: c["update"] as! Bool)
            XCTAssertEqual(news, ModelPanels.News(c["text"] as! String, warn: c["warn"] as! Bool), "\(c)")
            XCTAssertEqual(news.dot, c["text"] as! String == "Update")
        }
    }

    func testTheDiskFollowsTheSharedExamples() throws {
        let cases = try rules()["disk"] as! [[String: Any]]
        XCTAssertFalse(cases.isEmpty)
        func here(_ text: Any?) -> String { (text as! String).replacingOccurrences(of: "on C:", with: "on this disk") }
        for c in cases {
            let said = ModelPanels.disk(free: bytes(c["free"]), coming: bytes(c["coming"]), models: (c["models"] as! [Any]).map { bytes($0) })
            XCTAssertEqual(said, ModelPanels.Disk(foot: here(c["foot"]), title: here(c["title"]), text: here(c["text"])), "\(c["why"]!)")
        }
        XCTAssertEqual(ModelPanels.disk(free: nil, coming: 5, models: [9]), ModelPanels.Disk(), "nothing is said of a disk that can't be read")
    }

    func testOnlyRunningAndWaitingDownloadsTakeRoom() {
        let jobs = [DownloadJob(.running(fraction: 0.5), received: 5, total: 10), DownloadJob(.queued, received: 0, total: 7), DownloadJob(.paused, received: 1, total: 100), DownloadJob(.attention, received: 1, total: 100)]
        XCTAssertEqual(DownloadJob.coming(jobs), 12)
    }

    // MARK: the Files panel

    func row(_ name: String, _ tokens: Int, _ size: Int64, why: String? = nil) -> ModelRow {
        ModelRow(path: "/m/" + name, name: name, quant: "", bytes: size, fit: ContextFit(text: "", tone: .fits, tokens: tokens), readsImages: false, images: "", speed: "", why: why)
    }

    func testTheTwoModelsBesideTheCard() {
        let rows = [row("small", 131072, 4), row("card", 262144, 20), row("large", 131072, 16), row("short", 16384, 30), row("broken", 1_048_576, 9, why: "Not a chat model")]
        XCTAssertEqual(ModelPanels.others(rows, card: "/m/card").map(\.name), ["large", "small"])
        XCTAssertEqual(ModelPanels.others(rows, card: nil).map(\.name), ["card", "large"])
        XCTAssertEqual(ModelPanels.others([rows[1]], card: "/m/card"), [])
    }

    func testTheHeadlineAndTheDownloadsLine() {
        XCTAssertEqual(LibraryFolder.headline([], looked: false), "Looking for models…")
        XCTAssertEqual(LibraryFolder.headline([], looked: true), "No models yet")
        let all = LibraryFolder(kind: .all, name: "All models", count: 3, bytes: Int64(53.8 * 1_073_741_824))
        XCTAssertEqual(LibraryFolder.headline([all], looked: false), "3 models · 53.8 GB", "what was kept from last time shows while Mason looks")
        let gib = 1_073_741_824.0
        XCTAssertEqual(ModelsWords.downloadLine(done: Int64(9.6 * gib), total: Int64(18.4 * gib), bytesPerSecond: 50 * 1_048_576, speed: false), "9.6 of 18.4 GB · 3 min left")
    }

    // MARK: the engine

    let problem = EngineProblem(title: "Your engine can’t use your Chip", text: "Models would run much faster.", button: "Get it", chip: "Chip")

    func testTheEngineSaysOneThingAtATime() {
        let metal = LlamaRuntime.backend, work = EngineWork("Downloading llama.cpp b2", fraction: 0.6)
        let good = EngineFacts(installed: true, build: "b1", current: true)
        XCTAssertEqual(good.state, .working); XCTAssertNil(good.notice); XCTAssertEqual(good.news.text, "")
        XCTAssertEqual(good.row, "b1 · \(metal) · up to date")
        let old = EngineFacts(installed: true, build: "b1", update: "b2")
        XCTAssertEqual(old.state, .working); XCTAssertEqual(old.notice, .update("b2")); XCTAssertNil(old.row, "the notice names it")
        let updating = EngineFacts(installed: true, build: "b1", update: "b2", work: work)
        XCTAssertEqual(updating.state, .installing); XCTAssertEqual(updating.notice, .work(work)); XCTAssertNil(updating.row); XCTAssertEqual(updating.news.text, "Working…")
        let none = EngineFacts(installed: false, build: nil)
        XCTAssertEqual(none.state, .none); XCTAssertEqual(none.notice, .setUp); XCTAssertNil(none.row); XCTAssertEqual(none.news.text, "Set up")
        let slow = EngineFacts(installed: true, build: "b1", update: "b2", problem: problem)
        XCTAssertEqual(slow.state, .slow); XCTAssertEqual(slow.notice, .problem(problem)); XCTAssertEqual(slow.row, "b1 · \(metal) · b2 is out"); XCTAssertTrue(slow.news.warn)
        // One the user chose has no word on updates.
        XCTAssertEqual(EngineFacts(installed: true, build: "b1").row, "b1 · \(metal)")
    }

    func testThePanelSaysTheGraphicsProblemInShort() {
        XCTAssertEqual(problem.short.title, "Not using your Chip"); XCTAssertEqual(problem.short.text, "Models run on the processor."); XCTAssertEqual(problem.short.button, "Fix it")
        XCTAssertEqual(EngineProblem(title: "", text: "", button: "Check again", chip: "Chip").short.button, "Check again")
    }

    func testTheEngineRows() {
        let on = EngineFacts(installed: true, build: "b1")
        XCTAssertEqual(EngineWords.graphics("Apple M4 Max", processor: false, engine: on), "Apple M4 Max, in use")
        XCTAssertEqual(EngineWords.graphics("Apple M4 Max", processor: false, engine: EngineFacts(installed: false, build: nil)), "Apple M4 Max", "nothing uses it yet")
        XCTAssertEqual(EngineWords.graphics("Intel Iris", processor: true, engine: on), "Processor only")
        XCTAssertEqual(EngineWords.graphics("Chip", processor: false, engine: EngineFacts(installed: true, build: "b1", problem: problem)), "Processor only")
        var calendar = Calendar(identifier: .gregorian); calendar.timeZone = TimeZone(identifier: "UTC")!
        let now = ISO8601DateFormatter().date(from: "2026-12-22T01:00:00Z")!
        XCTAssertEqual(EngineWords.checked(nil, now: now, calendar: calendar), "")
        XCTAssertEqual(EngineWords.checked(now.addingTimeInterval(-1800), now: now, calendar: calendar), "Checked today")
        XCTAssertEqual(EngineWords.checked(now.addingTimeInterval(-7200), now: now, calendar: calendar), "Checked yesterday")
        XCTAssertEqual(EngineWords.checked(now.addingTimeInterval(-3 * 86400), now: now, calendar: calendar), "Checked 3 days ago")
    }

    func testTheOtherServersByName() {
        let rows = [ConnectionRow(name: "LM Studio", address: "127.0.0.1:1234", models: ["a"], answered: 0.1), ConnectionRow(name: "Ollama", address: "127.0.0.1:11434", models: [], answered: nil),
                    ConnectionRow(name: "Added", address: "127.0.0.1:9000", models: ["b"], answered: 0.1), ConnectionRow(name: "Remote", address: "192.168.1.4:8080", models: ["c"], answered: 0.1)]
        XCTAssertEqual(ConnectionRow.names(rows), "LM Studio, 127.0.0.1:9000")
        XCTAssertEqual(ConnectionRow.names([rows[1]]), "")
        XCTAssertEqual(rows.map(\.shown), [true, false, true, true])
        XCTAssertTrue(ConnectionRow(name: "Added", address: "127.0.0.1:9000", models: [], answered: nil).shown, "one the user added stays when it doesn't answer")
    }

    // MARK: in the terminal

    func testModelsEndsWithTheTwoLines() {
        let all = [LibraryFolder(kind: .all, name: "All models", count: 3, bytes: Int64(53.8 * 1_073_741_824))], metal = LlamaRuntime.backend
        var feet = ModelPanels.foot(all, disk: ModelPanels.Disk(foot: "18.7 GB free on this disk"), engine: EngineFacts(installed: true, build: "b1", update: "b2"))
        XCTAssertEqual(feet.map(\.text), ["Files · 3 models · 53.8 GB · 18.7 GB free on this disk", "Engine · llama.cpp b1 · \(metal) · b2 is out"])
        XCTAssertEqual(feet.map(\.command), ["/models library", "/models runtime"]); XCTAssertEqual(feet.map(\.warn), [false, false])
        feet = ModelPanels.foot(all, disk: ModelPanels.Disk(foot: "f", title: "3.1 GB left on this disk", text: "t"), engine: EngineFacts(installed: true, build: "b1", update: "b2", problem: problem))
        XCTAssertEqual(feet.map(\.end), ["3.1 GB left on this disk", problem.title]); XCTAssertEqual(feet.map(\.warn), [true, true])
        feet = ModelPanels.foot([], disk: ModelPanels.Disk(), engine: EngineFacts(installed: false, build: nil))
        XCTAssertEqual(feet.map(\.text), ["Files · No models yet", "Engine · llama.cpp isn’t set up"])
    }
}
