import XCTest
@testable import MasonCore

/// What is in front while Mason types and clicks, password boxes, and two sessions that want the computer
/// (docs/design/review-fixes.md §23). The stand-in computer moves things while Mason works.
final class ComputerFocusTests: XCTestCase {
    var base: URL!
    var home: URL { base.appendingPathComponent("home") }
    let terminalInFront = "Terminal is in front now, not Paint. Take a new screenshot."

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-focus-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base.appendingPathComponent("project"), withIntermediateDirectories: true)
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref) }
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    /// One request: a screenshot, then one action and a last one. What `during` sets up happens from the second call on.
    func use(_ action: [String: Any], _ fake: FakeComputer = FakeComputer(), during: @escaping (FakeComputer) -> Void = { _ in }) async throws -> (result: String, fake: FakeComputer) {
        final class Arranging: ChatModel {
            let inner: ScriptedModel, arrange: () -> Void
            init(_ inner: ScriptedModel, _ arrange: @escaping () -> Void) { self.inner = inner; self.arrange = arrange }
            var name: String { inner.name }
            func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
                if inner.seen.count == 1 { arrange() }
                return try await inner.complete(messages: messages, tools: tools, onText: onText)
            }
        }
        let store = try SessionStore(home: home)
        var session = try store.create(workspace: try Workspace(path: base.appendingPathComponent("project").path).root.path, permission: .auto)
        let script = ScriptedModel([actions([["action": "screenshot"]]), actions([action, ["action": "key", "text": "F5"]]), ModelReply(text: "Done.")])
        let agent = Agent(store: store, model: Arranging(script) { during(fake) }, approve: { _ in true }, emit: { _ in })
        agent.computer = fake
        agent.visionPinned = true
        await agent.run(&session, request: "Use Paint")
        return (session.activities[1].result, fake)
    }

    func typed(_ fake: FakeComputer) -> String { fake.done.filter { $0.hasPrefix("type ") }.map { String($0.dropFirst(5)) }.joined() }

    func testTypingStopsWhenAnotherAppComesToTheFront() async throws {
        let text = String(repeating: "0123456789", count: 30)
        var pieces = 0
        let moved = try await use(["action": "type", "text": text]) { fake in
            fake.afterInput = { if $0.hasPrefix("type") { pieces += 1 }; if pieces == 2 { fake.front = FakeComputer.terminal } }
        }
        XCTAssertEqual(typed(moved.fake), String(text.prefix(32)))
        XCTAssertTrue(moved.result.contains("1. type in Paint: failed — \(terminalInFront) Mason stopped after 32 of 300 characters.\n2. key F5: not run (an earlier action failed)"), moved.result)

        // The whole text arrives when nothing comes in between, whatever is in it.
        let letter = "Dear Zoë,\r\n\tyour order №7 is on its way — 日本語 😀\nBye"
        let whole = try await use(["action": "type", "text": letter])
        XCTAssertEqual(typed(whole.fake), letter.replacingOccurrences(of: "\r\n", with: "\n"))
        XCTAssertTrue(whole.result.contains("1. type in Paint: done"), whole.result)

        // The focus moves while Mason still looks for a password box: nothing is typed.
        let early = try await use(["action": "type", "text": "secret plan"]) { fake in fake.onFocus = { fake.front = FakeComputer.terminal } }
        XCTAssertEqual(typed(early.fake), "")
        XCTAssertTrue(early.result.contains("1. type in Paint: failed — \(terminalInFront)"), early.result)
    }

    func testEscInTheMiddleOfALongTextStopsItThere() async throws {
        var pieces = 0
        let text = String(repeating: "0123456789", count: 30)
        let stopped = try await use(["action": "type", "text": text]) { fake in
            fake.afterInput = { if $0.hasPrefix("type") { pieces += 1 }; if pieces == 3 { fake.escape?() } }
        }
        XCTAssertEqual(typed(stopped.fake), String(text.prefix(48)))
        XCTAssertTrue(stopped.result.contains("1. type in Paint: failed — Stopped: the user pressed Esc."), stopped.result)
    }

    func testKeysStopWhenAnotherAppComesToTheFront() async throws {
        let repeated = try await use(["action": "key", "text": "cmd+w", "repeat": 5]) { fake in
            fake.afterInput = { _ in if fake.done.count == 2 { fake.front = FakeComputer.terminal } }
        }
        XCTAssertEqual(repeated.fake.done, ["key Cmd+W×1", "key Cmd+W×1"])
        XCTAssertTrue(repeated.result.contains("1. key cmd+w in Paint: failed — \(terminalInFront) Mason stopped after 2 of 5 presses."), repeated.result)

        // A held key is let go as soon as another app is in front, not at the end of its time.
        let started = Date()
        let held = try await use(["action": "hold_key", "text": "shift+Down", "duration": 8]) { fake in fake.afterInput = { _ in fake.front = FakeComputer.terminal } }
        XCTAssertLessThan(Date().timeIntervalSince(started), 6)
        XCTAssertEqual(held.fake.done, ["press Shift+Down", "release Shift+Down"])
        XCTAssertTrue(held.result.contains(terminalInFront), held.result)
        let whole = try await use(["action": "hold_key", "text": "x", "duration": 0.2])
        XCTAssertEqual(Array(whole.fake.done.prefix(2)), ["press X", "release X"])
        XCTAssertTrue(whole.result.contains("1. hold_key x in Paint: done"), whole.result)
    }

    func testClicksAndDragsStopWhenAnotherAppComesToTheFront() async throws {
        for action in ["left_click", "right_click", "double_click"] {
            // A window comes up while Mason compares the screen with the model's screenshot.
            let covered = try await use(["action": action, "coordinate": [100, 300]]) { fake in fake.onCapture = { fake.cover = FakeComputer.terminal } }
            XCTAssertTrue(covered.fake.done.isEmpty, action)
            XCTAssertTrue(covered.result.contains("1. \(action) (100, 300) in Paint: failed — \(terminalInFront)"), covered.result)
        }
        let drag: [String: Any] = ["action": "left_click_drag", "start_coordinate": [100, 300], "coordinate": [200, 300]]
        let started = try await use(drag) { fake in fake.onCapture = { fake.cover = FakeComputer.terminal } }
        XCTAssertTrue(started.fake.done.isEmpty && started.result.contains(terminalInFront), started.result)
        let whole = try await use(drag)
        XCTAssertTrue(whole.fake.done.first?.hasPrefix("drag ") == true && whole.result.contains("in Paint: done"), whole.result)
    }

    func testPasswordBoxesTakeNoKeys() async throws {
        for keys in ["a", "shift+B", "cmd+v", "space", "BackSpace"] {
            let box = try await use(["action": "key", "text": keys]) { $0.password = true }
            XCTAssertTrue(box.fake.done.isEmpty && box.result.contains(ComputerWords.password), keys + ": " + box.result)
        }
        let held = try await use(["action": "hold_key", "text": "x", "duration": 0.1]) { $0.password = true }
        XCTAssertTrue(held.fake.done.isEmpty && held.result.contains(ComputerWords.password), held.result)
        // The way out of the box once the user has typed: Enter, Tab and Esc.
        for keys in ["Return", "Tab", "shift+Tab", "Escape"] {
            let out = try await use(["action": "key", "text": keys]) { $0.password = true }
            XCTAssertTrue(out.result.contains("1. key \(keys) in Paint: done"), out.result)
        }
        // A Tab in the text goes to the next field; the rest stays out of it when that is a password box.
        let form = try await use(["action": "type", "text": "kim@example.com\tsecret\n"]) { fake in fake.afterInput = { _ in fake.password = true } }
        XCTAssertEqual(typed(form.fake), "kim@example.com\t")
        XCTAssertTrue(form.result.contains(ComputerWords.password + " Mason stopped after 16 of 23 characters."), form.result)
    }

    func testAClosedQuestionLeavesTheOtherSessionAlone() async throws {
        // nil: the question was closed. 1 is what Esc picks in the terminal. No `choose` at all: a plain yes.
        for (answer, plain) in [(nil, false), (1, false), (nil, true), (0, false)] as [(Int?, Bool)] {
            let other = UUID()
            XCTAssertTrue(ComputerLock.acquire(home: home, session: other, force: true))
            let store = try SessionStore(home: home)
            var session = try store.create(workspace: try Workspace(path: base.appendingPathComponent("project").path).root.path, permission: .auto)
            let agent = Agent(store: store, model: ScriptedModel([actions([["action": "screenshot"]]), ModelReply(text: "Done.")]), approve: { _ in true }, emit: { _ in })
            let asked = Box2<[[String]]>([])
            if !plain { agent.choose = { asked.value.append($0.choices); return answer } }
            agent.computer = FakeComputer()
            agent.visionPinned = true
            let home = home
            let kept = Task { () -> Bool in
                for _ in 0..<12 {
                    try? await Task.sleep(nanoseconds: 50_000_000)
                    if !ComputerLock.holds(home: home, session: other) { return false }
                }
                ComputerLock.release(home: home, session: other)
                return true
            }
            await agent.run(&session, request: "Look")
            let stayed = await kept.value
            XCTAssertEqual(stayed, answer != 0, "only Stop it and continue takes the computer over")
            if !plain { XCTAssertEqual(asked.value, [["Stop it and continue", "Wait"]]) }
            // Once the other session is done, one that waits goes on; a closed question is told to the model.
            XCTAssertTrue(session.activities[0].result.hasPrefix(answer == nil && !plain ? ComputerWords.busy : "1. screenshot: done"), session.activities[0].result)
        }
    }

    func testASessionThatWasStoppedUsesTheComputerAgain() async throws {
        let home = home, other = UUID()
        // Taken over while Mason types: the rest is not typed, and the other session keeps the computer.
        var pieces = 0
        let text = String(repeating: "0123456789", count: 30)
        let stopped = try await use(["action": "type", "text": text]) { fake in
            fake.afterInput = { if $0.hasPrefix("type") { pieces += 1 }; if pieces == 2 { _ = ComputerLock.acquire(home: home, session: other, force: true) } }
        }
        XCTAssertEqual(typed(stopped.fake), String(text.prefix(32)))
        XCTAssertTrue(stopped.result.contains("1. type in Paint: failed — Another session is using the computer."), stopped.result)
        XCTAssertTrue(ComputerLock.holds(home: home, session: other))
        ComputerLock.release(home: home, session: other)

        // Once the other one is done, nothing is left that stops this one: not in the same request, not in a later one.
        let again = try await use(["action": "left_click", "coordinate": [100, 100]]) { _ in
            _ = ComputerLock.acquire(home: home, session: other, force: true)
            ComputerLock.release(home: home, session: other)
        }
        XCTAssertTrue(again.result.hasPrefix("1. left_click (100, 100) in Paint: done"), again.result)
        XCTAssertNil(ComputerLock.owner(home: home))
    }
}
