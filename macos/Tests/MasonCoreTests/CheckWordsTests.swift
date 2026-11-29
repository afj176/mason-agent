import XCTest
@testable import MasonCore

/// The checks card in plain words (docs/design/run-screen.md §1): headlines follow the run's state, rows say what was
/// checked and how, failures show Expected / Saw, and no internal identifiers reach the text. Mirrors Windows'
/// CheckWordsChecks.
final class CheckWordsTests: XCTestCase {
    let heading = DerivedCheck(unit: 1, feature: "Create about.html with a heading \"About\"", kind: "browser_heading", path: "about.html", expected: "About")
    let text = DerivedCheck(unit: 1, feature: "Create about.html with a heading \"About\"", kind: "browser_text", path: "about.html", expected: "Made with Mason")
    let duplicate = DerivedCheck(unit: 1, feature: "About page creation again", kind: "browser_heading", path: "./about.html", expected: "About")

    func passed(_ check: DerivedCheck, browser: String? = "Edge") -> DerivedResult {
        var result = DerivedResult(check: check, state: "passed", detail: "")
        result.browser = browser
        return result
    }

    func testANeedsALookRunSaysSoAndRowsSayWhatAndHow() {
        var receipt = DerivedReceipt(results: [passed(heading), passed(text), passed(duplicate)], unverified: [], repairs: 0)
        receipt.units = ["Create about.html with a heading \"About\"", "Style the heading dark blue"]
        receipt.lookedAt = ["Style the heading dark blue"]
        receipt.lookedBy = "mason-chat-2ab9a710f231"
        let card = CheckWords.build(receipt, state: "Needs verification",
            detail: "6 feature checks passed. The model could not design valid independent browser tests, so that extra review did not run. Look at the page yourself, or run again with a larger model.", running: false)
        let rows = card.rows
        XCTAssertEqual(card.headline, "Works, but take a look", "a run that needs verification says so instead of celebrating")
        XCTAssertEqual(card.subline, "3 checks passed · the extra review couldn't run on this page")
        XCTAssertEqual(card.tone, .look)
        XCTAssertEqual(rows.count, 3, "a repeated check shows once")
        XCTAssertEqual(rows[0].what, "Heading reads “About”")
        XCTAssertEqual(rows[0].how, "Opened about.html in Edge · desktop width")
        XCTAssertEqual(rows[1].what, "Page says “Made with Mason”")
        XCTAssertEqual(rows[2].mark, .looked)
        XCTAssertEqual(rows[2].how, "The model looked at the page", "a model's look is named plainly, never by its served alias")
        XCTAssertEqual(card.groups.map(\.label), ["Create about.html with a heading \"About\"", ""], "a group whose row says the same drops its label")
        let everything = CheckWords.text(card, details: true)
        for hidden in ["browser_", "SHA-256", "2ab9a710", "unverified"] { XCTAssertFalse(everything.contains(hidden), "\(hidden) reached the words: \(everything)") }
    }

    func testAFailureShowsExpectedAndSawInPlainWords() {
        let cart = DerivedCheck(unit: 1, feature: "Add to cart", kind: "browser_click", path: "index.html", target: "Add", expected: "1 item")
        let raw = DerivedResult(check: cart, state: "failed", detail: "index.html · click 'Add' and observe new visible text '1 item' · Timeout 2200ms exceeded.")
        var receipt = DerivedReceipt(results: [raw], unverified: [], repairs: 0)
        receipt.units = ["A shop"]
        let failed = CheckWords.build(receipt, state: "Failed", detail: "", running: false)
        let row = failed.groups[0].rows[0]
        XCTAssertEqual(failed.headline, "1 of 1 check failed")
        XCTAssertEqual(failed.tone, .bad)
        XCTAssertEqual(row.what, "Clicking “Add” shows “1 item”")
        XCTAssertEqual(row.expected, "1 item")
        XCTAssertEqual(row.saw, "Not on the page after 2.2 seconds", "never the raw timeout")
        XCTAssertEqual(failed.subline, row.what)
        // The kinds of failure this Mac's checks report.
        XCTAssertEqual(CheckWords.saw(cart, "expect_text: the page does not show it"), "Not on the page after the click")
        XCTAssertEqual(CheckWords.saw(heading, "expect_heading: no visible heading reads exactly that"), "No heading on the page reads that")
        XCTAssertEqual(CheckWords.saw(heading, "about.html does not exist."), "about.html doesn't exist")
        XCTAssertEqual(CheckWords.saw(cart, "Clicked 'Add' 3 times and the page does not show “3”."), "Not on the page after 3 clicks")
        XCTAssertEqual(CheckWords.saw(cart, "The page raised: TypeError: x is undefined at app.js:3"), "The page raised a script error")
    }

    func testAScenarioStepFailureBecomesASentence() {
        let flow = DerivedCheck(unit: 1, feature: "Independent review · cart", kind: "browser_flow", path: "index.html", target: "independent-1", expected: "")
        XCTAssertEqual(CheckWords.saw(flow, "index.html · Step 2 after click #add, text #cart: expected '1 item', observed '' (0 visible)."), "Nothing matching was on the page, at step 2")
        XCTAssertEqual(CheckWords.saw(flow, "at 390px, step 2, text #cart: expected '1 item', observed '' (0 visible)"), "Nothing matching was on the page, at step 2")
        let result = DerivedResult(check: flow, state: "failed", detail: "at 390px, step 2, text #cart: expected '1 item', observed '' (0 visible)")
        XCTAssertEqual(CheckWords.rowFor(result, running: false).expected, "Every step of the test passes")
    }

    func testReplacedChecksDropTheirKind() {
        var receipt = DerivedReceipt(results: [passed(heading)], unverified: [], repairs: 0)
        receipt.units = ["A page"]
        XCTAssertEqual(CheckWords.build(receipt, state: "Completed", detail: "", running: false, superseded: ["Page [browser_heading] · expected: Tap counter"]).replaced, ["Page · “Tap counter”"])
    }

    func testTheStatusLineKeepsOneShortLine() {
        XCTAssertEqual(CheckWords.statusLine("6 feature checks passed. The model could not design valid independent browser tests, so that extra review did not run. Look at the page yourself."),
                       "6 checks passed · the extra review couldn't run on this page")
        XCTAssertEqual(CheckWords.statusLine("Running step 3"), "Running step 3")
        XCTAssertTrue(CheckWords.repeatsCard("6 feature checks passed. Look at the page yourself."))
        XCTAssertFalse(CheckWords.repeatsCard("I added the heading."))
    }

    func testACleanPassReadsAsOne() {
        var receipt = DerivedReceipt(results: [passed(heading)], unverified: [], repairs: 0)
        receipt.units = ["A page"]
        let good = CheckWords.build(receipt, state: "Completed", detail: "", running: false)
        XCTAssertEqual(good.headline, "The check passed")
        XCTAssertEqual(good.tone, .good)
        XCTAssertEqual(good.subline, "In Edge at desktop width")
    }

    func testWaitingChecksAreRunningOrDidNotRun() {
        var plan = DerivedPlan(); plan.units = ["A page"]; plan.checks = [heading]
        let receipt = DerivedReceipt.waiting(plan)
        let running = CheckWords.build(receipt, state: "Running", detail: "", running: true)
        XCTAssertEqual(running.headline, "Checking…")
        XCTAssertEqual(running.subline, "0 of 1 done")
        XCTAssertEqual(running.rows.first?.mark, .pending)
        let stopped = CheckWords.build(receipt, state: "Stopped", detail: "", running: false)
        XCTAssertEqual(stopped.headline, "Checks didn't run")
        XCTAssertEqual(stopped.tone, .idle)
        XCTAssertEqual(stopped.subline, "The run stopped before checking.")
        let noBrowser = DerivedReceipt(results: [DerivedResult(check: heading, state: "notRun", detail: "No Chrome, Chromium, Edge or Brave on this computer.")], unverified: [], repairs: 0)
        let none = CheckWords.build(noBrowser, state: "Completed", detail: "", running: false)
        XCTAssertEqual(none.subline, "No browser on this computer to open the page")
    }

    func testTheCliTextGroupsRowsWithMarks() {
        let cart = DerivedCheck(unit: 2, feature: "Add to cart", kind: "browser_click", path: "index.html", target: "Add", expected: "1 item")
        var failing = DerivedResult(check: cart, state: "failed", detail: "expect_text: the page does not show it")
        failing.browser = "Edge"
        var receipt = DerivedReceipt(results: [passed(heading), failing], unverified: [], repairs: 0)
        receipt.units = ["Show a heading \"About\"", "Clicking \"Add\" shows \"1 item\""]
        let text = CheckWords.text(CheckWords.build(receipt, state: "Completed", detail: "", running: false))
        XCTAssertEqual(text, """
        1 of 2 checks failed
          Clicking “Add” shows “1 item”

        Show a heading "About"
          ✓ Heading reads “About”
              Opened about.html in Edge · desktop width

        Clicking "Add" shows "1 item"
          ✗ Clicking “Add” shows “1 item”
              Opened index.html in Edge · desktop width
              Expected  1 item
              Saw       Not on the page after the click
        """)
    }
}

/// The request box's footer counts its context compactly (docs/design/run-screen.md §3).
final class ContextCountTests: XCTestCase {
    func testTheContextCountIsCompact() {
        XCTAssertEqual(LiveStrip.compact(5445), "5.4k")
        XCTAssertEqual(LiveStrip.compact(32768), "32k")
        XCTAssertEqual(LiveStrip.compact(812), "812")
        XCTAssertEqual(LiveStrip.compact(4000), "4k")
        var session = Session(workspace: "/tmp")
        XCTAssertEqual(LiveStrip.contextCount(session), "none yet")
        session.promptTokens = 5445; session.contextWindow = 32768; session.tokensPerSecond = 21
        XCTAssertEqual(LiveStrip.contextCount(session), "5.4k / 32k")
        XCTAssertEqual(LiveStrip.parts(session, context: false), ["21 tok/s"], "the status strip leaves the context count to the footer")
    }
}
