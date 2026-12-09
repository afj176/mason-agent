import XCTest
@testable import MasonCore

/// Follow-ups from a live run: click checks that count, cards of Hugging Face cache models, planned checks.
final class LiveFollowUpTests: XCTestCase {
    var folder: URL!
    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-followup-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder) }

    func testAClickCheckWhoseExpectedTextIsACountClicksThatManyTimes() {
        XCTAssertEqual(Derived.clicks(for: "2"), 2)
        XCTAssertEqual(Derived.clicks(for: " 20 "), 20)
        XCTAssertEqual(Derived.clicks(for: "1"), 1)
        XCTAssertEqual(Derived.clicks(for: "21"), 1)
        XCTAssertEqual(Derived.clicks(for: "2 items"), 1)
        let count = DerivedCheck(unit: 1, feature: "click Add twice", kind: "browser_click", path: "index.html", target: "Add", expected: "2")
        XCTAssertEqual(Derived.clickSteps(count).map { $0["action"] as? String }, ["click", "click", "expect_text"])
        XCTAssertEqual(count.description, "in index.html, clicking “Add” 2 times makes “2” appear")
        let once = DerivedCheck(unit: 1, feature: "click Save", kind: "browser_click", path: "index.html", target: "Save", expected: "Saved")
        XCTAssertEqual(Derived.clickSteps(once).map { $0["action"] as? String }, ["expect_no_text", "click", "expect_text"])
    }

    func testACounterPagePassesItsCountAndAStuckOneSaysHowManyClicks() async throws {
        guard BrowserCheck.findBrowser() != nil else { throw XCTSkip("No Chromium-family browser on this computer.") }
        let workspace = try Workspace(path: folder.path)
        try workspace.write("index.html", "<!doctype html><button onclick=\"n.textContent=+n.textContent+1\">Add</button><p>Count: <span id=n>0</span></p>")
        try workspace.write("stuck.html", "<!doctype html><button onclick=\"n.textContent='1'\">Add</button><p>Count: <span id=n>0</span></p>")
        let plan = DerivedPlan(units: ["a", "b"], checks: [
            DerivedCheck(unit: 1, feature: "a", kind: "browser_click", path: "index.html", target: "Add", expected: "2"),
            DerivedCheck(unit: 2, feature: "b", kind: "browser_click", path: "stuck.html", target: "Add", expected: "2"),
        ])
        let results = try await Derived.verify(plan, workspace: workspace)
        XCTAssertEqual(results.count, 2)
        guard results.count == 2 else { return }
        XCTAssertEqual(results[0].state, "passed", results[0].detail)
        XCTAssertEqual(results[1].state, "failed")
        XCTAssertEqual(results[1].detail, "Clicked 'Add' 2 times and the page does not show “2”.")
    }

    func testAHuggingFaceCacheModelShowsItsCardAndIsNotReadyForCoding() throws {
        let file = folder.appendingPathComponent("hub/models--acme--OCRia-1/snapshots/abc/ocria-1-q4_k_m.gguf")
        let model = LocalModel(name: "ocria-1-q4_k_m", path: file.path, bytes: 2_000_000_000, source: "Hugging Face cache")
        XCTAssertEqual(model.repository, "acme/OCRia-1")
        XCTAssertNil(ModelAbilities.fromFile(model, home: folder).cardTags, "nothing until the card is fetched")
        let card = HubCards.parse(["pipeline_tag": "image-text-to-text", "tags": ["gguf", "ocr", "documents", "en", "license:mit"]])
        HubCards.store("acme/OCRia-1", task: card.task, tags: card.tags, home: folder)
        let declared = ModelAbilities.fromFile(model, home: folder)
        XCTAssertEqual(ModelAbilities.cardChips(declared), ["Reads images", "Card: OCR, documents"])
        XCTAssertEqual(ModelAbilities.specialty(declared), "OCR")
        let rows = AgentReadiness.rows([model], home: folder)
        XCTAssertEqual(rows.first { $0.job == "Coding agent" }?.missing, AgentReadiness.noCoding, "an OCR model is not ready for coding")
        XCTAssertEqual(rows.first { $0.job == "OCR" }?.best, "ocria-1-q4_k_m")
        XCTAssertEqual(rows.first { $0.job == "Visual checks" }?.best, "ocria-1-q4_k_m", "it is listed among the models that read images")
        // A repository whose card could not be read is saved empty and says nothing.
        HubCards.store("acme/Empty", task: "", tags: [], home: folder)
        XCTAssertNil(HubCards.cached("acme/Empty", home: folder))
    }

    func testAWordInsideQuotedTextIsNotAnInteraction() async throws {
        let workspace = try Workspace(path: folder.path)
        let request = #"Create counter.html with a heading "Tap counter""#
        let planner = ScriptedModel([ModelReply(text: #"{"checks": [{"Unit": 1, "Feature": "heading", "Kind": "browser_heading", "Path": "counter.html", "Target": "", "Expected": "Tap counter"}]}"#)])
        let plan = await Derived.prepare(request, workspace: workspace, model: planner)
        XCTAssertEqual(plan.checks.map(\.kind), ["browser_heading"], "the quoted Tap is what the page shows, not a click")
        let clicking = DerivedCheck(unit: 1, feature: "f", kind: "browser_heading", path: "counter.html", expected: "Done")
        XCTAssertFalse(Derived.valid(clicking, unit: #"Tap "Go" and show "Done""#, request: #"Tap "Go" and show "Done""#, workspace: workspace), "a real tap still needs a click check")
    }

    func testPlannedChecksAreNotCalledNotRunWhileTheRequestRuns() {
        let plan = DerivedPlan(units: ["a"], checks: [DerivedCheck(unit: 1, feature: "a", kind: "browser_text", path: "index.html", expected: "A")])
        let receipt = DerivedReceipt.waiting(plan)
        XCTAssertEqual(receipt.summary(running: true), "1 check planned · run when the work is done")
        XCTAssertEqual(receipt.summary(running: false), "1 check not run · the request stopped before checking")
        var session = Session(workspace: "/tmp")
        var turn = Turn(request: "x"); turn.checks = receipt
        session.turns = [turn]; session.state = "Running"
        XCTAssertEqual(Steps.endChecks(session), "1 check planned · run when the work is done")
    }
}
