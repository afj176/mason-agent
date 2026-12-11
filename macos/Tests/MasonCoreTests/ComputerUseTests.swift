import XCTest
@testable import MasonCore

/// A computer with one 2880×1800 Retina display (1440×900 points): Paint on the left third, a browser in the middle,
/// a terminal on the right. It records what was done instead of doing it.
final class FakeComputer: ComputerDesktop {
    var problem: String?
    var done: [String] = []
    var front: ComputerApp
    var password = false
    var clipboard = "copied text"
    var hidden: [Int32] = [], shown: [Int32] = []
    /// Points (in screenshot pixels) drawn on since the last screenshot: the screen changed there.
    var drawn: [(x: Int, y: Int)] = []
    var escape: (() -> Void)?
    /// Presses Esc when this input is performed.
    var escapeOn: String?
    var watching = false

    static let paint = ComputerApp(id: "com.example.paint", name: "Paint", pid: 11)
    static let browser = ComputerApp(id: "com.example.browser", name: "Browser", pid: 12, browser: true)
    static let terminal = ComputerApp(id: "com.example.terminal", name: "Terminal", pid: 13, category: ComputerTiers.developerTools)
    static let mason = ComputerApp(id: "com.example.mason", name: "Mason Agent", pid: 14, mason: true)
    static let settings = ComputerApp(id: "com.example.settings", name: "System Settings", pid: 15, systemSettings: true)
    static let display = ComputerDisplay(id: 1, number: 1, x: 0, y: 0, width: 1440, height: 900, pixelWidth: 2880, pixelHeight: 1800)

    init() { front = FakeComputer.paint }

    func unavailable() -> String? { problem }
    func displays() -> [ComputerDisplay] { [FakeComputer.display, ComputerDisplay(id: 2, number: 2, x: 1440, y: 0, width: 1920, height: 1080, pixelWidth: 1920, pixelHeight: 1080)] }

    func capture(_ fit: ScreenFit, apps: Set<String>, region: (x: Int, y: Int, width: Int, height: Int)?) async throws -> ComputerShot {
        if let region {
            let size = ScreenFit.fit(region.width, region.height, up: true)
            return ComputerShot(width: size.width, height: size.height, png: Data("zoom".utf8), pixels: [])
        }
        var pixels = [UInt8](repeating: 40, count: fit.width * fit.height * 4)
        for point in drawn {
            for y in max(0, point.y - 20)..<min(fit.height, point.y + 20) {
                for x in max(0, point.x - 20)..<min(fit.width, point.x + 20) { let i = (y * fit.width + x) * 4; pixels[i] = 255; pixels[i + 1] = 255; pixels[i + 2] = 255 }
            }
        }
        return ComputerShot(width: fit.width, height: fit.height, png: Data("png \(apps.sorted())".utf8), pixels: pixels)
    }

    var all: [ComputerApp] { [FakeComputer.paint, FakeComputer.browser, FakeComputer.terminal, FakeComputer.mason, FakeComputer.settings] }
    func app(named name: String) -> ComputerApp? { all.first { $0.name.lowercased() == name.lowercased() || $0.id == name.lowercased() } }
    func runningApps() -> [ComputerApp] { all.filter { !$0.mason } }
    func app(atX x: Double, y: Double) -> (app: ComputerApp, menu: Bool)? {
        if y < 24 { return (front, true) }
        if x < 480 { return (FakeComputer.paint, false) }
        if x < 960 { return (FakeComputer.browser, false) }
        if x < 1300 { return (FakeComputer.terminal, false) }
        return (FakeComputer.mason, false)
    }
    func frontApp() -> ComputerApp? { front }
    func focusIsPassword() -> Bool { password }
    func perform(_ input: ComputerInput) async throws {
        let said: String
        switch input {
        case let .move(x, y): said = "move \(Int(x)),\(Int(y))"
        case let .click(x, y, button, count, modifiers): said = "\(button)×\(count) \(Int(x)),\(Int(y))" + (modifiers.isEmpty ? "" : " " + modifiers.map(\.rawValue).joined(separator: "+"))
        case let .down(x, y): said = "down \(Int(x)),\(Int(y))"
        case let .up(x, y): said = "up \(Int(x)),\(Int(y))"
        case let .drag(a, b, c, d): said = "drag \(Int(a)),\(Int(b)) to \(Int(c)),\(Int(d))"
        case let .scroll(x, y, dx, dy): said = "scroll \(Int(x)),\(Int(y)) \(dx),\(dy)"
        case let .key(chord, count): said = "key \(chord.shown)×\(count)"
        case let .hold(chord, seconds): said = "hold \(chord.shown) \(seconds)"
        case let .type(text): said = "type \(text)"
        }
        done.append(said)
        if let escapeOn, said.hasPrefix(escapeOn) { escape?() }
    }
    func cursor() -> (x: Double, y: Double) { (100, 50) }
    func readClipboard() -> String? { clipboard }
    func writeClipboard(_ text: String) { clipboard = text }
    func hideApps(except ids: Set<String>) -> [Int32] { hidden = all.filter { !ids.contains($0.id) && !$0.mason }.map(\.pid); return hidden }
    func showApps(_ pids: [Int32]) { shown += pids }
    func launch(_ app: ComputerApp) async throws { done.append("launch \(app.name)") }
    func controls(_ app: ComputerApp) throws -> [ComputerControl] {
        [ComputerControl(id: "c1", role: "button", name: "Save", canPress: true, x: 100, y: 40, width: 60, height: 20),
         ComputerControl(id: "c2", role: "textfield", name: "Password", value: "hunter2", canSet: true, password: true, x: 100, y: 80, width: 120, height: 20),
         ComputerControl(id: "c3", role: "textfield", name: "Title", value: "Untitled", canSet: true, x: 100, y: 120, width: 120, height: 20)]
    }
    func act(_ id: String, operation: String, value: String) throws { done.append("\(operation) \(id) \(value)") }
    func watchEscape(_ pressed: @escaping () -> Void) -> () -> Void { escape = pressed; watching = true; return { [weak self] in self?.watching = false } }
}

/// Answers for the visual model from a script.
final class FakeSeer: ComputerSeer {
    var described = 0
    var located: [String] = []
    func describe(_ shot: ComputerShot) async throws -> String { described += 1; return "A drawing app with a blank canvas and a Save button." }
    func locate(_ target: String, in shot: ComputerShot) async throws -> (x: Int, y: Int)? { located.append(target); return target.contains("missing") ? nil : (115, 44) }
}

func callJSON(_ name: String, _ arguments: [String: Any]) -> ModelReply {
    let json = String(decoding: try! JSONSerialization.data(withJSONObject: arguments), as: UTF8.self)
    return ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: json)])
}

func actions(_ list: [[String: Any]]) -> ModelReply { callJSON("computer", ["actions": list]) }

final class ComputerUseTests: XCTestCase {
    var base: URL!
    var home: URL { base.appendingPathComponent("home") }

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-cu-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: base.appendingPathComponent("project"), withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    func makeSession(_ permission: Permission = .auto) throws -> (SessionStore, Session) {
        let store = try SessionStore(home: home)
        return (store, try store.create(workspace: try Workspace(path: base.appendingPathComponent("project").path).root.path, permission: permission))
    }

    // MARK: settings, levels and words

    func testSettingsFileDefaultsAndLists() throws {
        XCTAssertEqual(ComputerUseSettings.load(home: home), ComputerUseSettings(), "a missing file is all defaults")
        XCTAssertFalse(ComputerUseSettings.load(home: home).enabled)
        XCTAssertTrue(ComputerUseSettings.load(home: home).showHiddenAppsAfter)
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(ComputerAppRef(id: "com.example.paint", name: "Paint")); $0.deny(ComputerAppRef(id: "com.example.mail", name: "Mail")) }
        let saved = try JSONSerialization.jsonObject(with: Data(contentsOf: ComputerUseSettings.file(home))) as! [String: Any]
        XCTAssertEqual(saved["enabled"] as? Bool, true)
        XCTAssertEqual((saved["alwaysAllowed"] as? [[String: String]])?.first, ["id": "com.example.paint", "name": "Paint"])
        XCTAssertEqual((saved["denied"] as? [[String: String]])?.first?["name"], "Mail")
        XCTAssertEqual(saved["showHiddenAppsAfter"] as? Bool, true)
        var settings = ComputerUseSettings.load(home: home)
        settings.deny(ComputerAppRef(id: "com.example.paint", name: "Paint"))
        XCTAssertFalse(settings.isAlwaysAllowed("com.example.paint"), "denying takes it off the other list")
        XCTAssertTrue(settings.forget("mail"))
        XCTAssertFalse(settings.isDenied("com.example.mail"))
        // A partial file keeps the other defaults.
        try #"{"enabled": true}"#.write(to: ComputerUseSettings.file(home), atomically: true, encoding: .utf8)
        XCTAssertTrue(ComputerUseSettings.load(home: home).showHiddenAppsAfter)
    }

    func testLevelsComeFromWhatTheSystemRecords() {
        XCTAssertEqual(ComputerTiers.tier(FakeComputer.paint), .full)
        XCTAssertEqual(ComputerTiers.tier(FakeComputer.browser), .view)
        XCTAssertEqual(ComputerTiers.tier(FakeComputer.terminal), .click)
        XCTAssertEqual(ComputerTiers.tier(ComputerApp(id: "t", name: "T", terminal: true)), .click)
        XCTAssertEqual(ComputerTiers.tier(ComputerApp(id: "x", name: "X", category: "Development;IDE;")), .click, "Linux desktop-file categories")
        XCTAssertEqual(ComputerTiers.tier(ComputerApp(id: "x", name: "X", category: "Network;WebBrowser;")), .view)
        XCTAssertEqual(ComputerTiers.warning(FakeComputer.terminal), "Can run commands on your computer.")
        XCTAssertEqual(ComputerTiers.warning(ComputerApp(id: "f", name: "Finder", fileManager: true)), "Can open, change, or delete any file, and run apps and scripts.")
        XCTAssertEqual(ComputerTiers.warning(FakeComputer.settings), "Can change system settings.")
        XCTAssertNil(ComputerTiers.warning(FakeComputer.paint))
        XCTAssertEqual(ComputerTier.view.cardLine("Safari"), "View only: Mason can see Safari but not click or type.")
        XCTAssertEqual(ComputerTier.click.cardLine("Terminal"), "Click only: Mason can click and scroll here, not type.")
        XCTAssertTrue(ComputerTiers.allows(.click, ComputerAction(action: "left_click", coordinate: [1, 1])))
        XCTAssertTrue(ComputerTiers.allows(.click, ComputerAction(action: "scroll", coordinate: [1, 1], scrollDirection: "down")))
        XCTAssertFalse(ComputerTiers.allows(.click, ComputerAction(action: "left_click", coordinate: [1, 1], modifiers: "shift")), "no modifier clicks")
        for name in ["right_click", "type", "key", "left_click_drag"] { XCTAssertFalse(ComputerTiers.allows(.click, ComputerAction(action: name)), name) }
        XCTAssertFalse(ComputerTiers.allows(.view, ComputerAction(action: "left_click", coordinate: [1, 1])))
        XCTAssertTrue(ComputerTiers.allows(.view, ComputerAction(action: "zoom", region: [0, 0, 2, 2])))
    }

    func testToolsAreOfferedOnlyWhenOnAndLookingOnlyAtPlan() {
        XCTAssertTrue(ComputerTools.offered(enabled: false, available: true, plan: false).isEmpty)
        XCTAssertTrue(ComputerTools.offered(enabled: true, available: false, plan: false).isEmpty)
        XCTAssertEqual(ComputerTools.offered(enabled: true, available: true, plan: false).map(\.name), ["computer", "app_find", "app_act", "request_app_access"])
        let plan = ComputerTools.offered(enabled: true, available: true, plan: true)
        XCTAssertEqual(plan.map(\.name), ["computer", "app_find", "request_app_access"])
        let items = ((plan[0].parameters["properties"] as? [String: Any])?["actions"] as? [String: Any])?["items"] as? [String: Any]
        let names = ((items?["properties"] as? [String: Any])?["action"] as? [String: Any])?["enum"] as? [String]
        XCTAssertEqual(names, ["screenshot", "zoom", "cursor_position", "switch_display"])
        XCTAssertEqual(ComputerTools.computer(plan: false).description, "See the screen and use apps the user allowed: click, type, press keys, scroll. Coordinates are pixels of the latest screenshot.")
        XCTAssertEqual(ComputerTools.requestAccess.description, "Ask the user to let you use one app. Call it before the first action in an app.")
    }

    func testActionsAreCheckedAgainstTheSchemaBeforeAnythingIsDone() throws {
        let parsed = try ComputerActions.parse(["actions": [["action": "left_click", "coordinate": [412, 300]], ["action": "type", "text": "hi"], ["action": "key", "text": "ctrl+s"],
                                                            ["action": "scroll", "coordinate": [5, 5], "scroll_direction": "down", "scroll_amount": 3], ["action": "wait"]]],
                                               targets: false, plan: false)
        XCTAssertEqual(parsed.map(\.action), ["left_click", "type", "key", "scroll", "wait"])
        XCTAssertEqual(parsed[4].duration, 1, "wait waits a second by default")
        func refused(_ list: [[String: Any]], targets: Bool = false, plan: Bool = false, _ words: String, file: StaticString = #filePath, line: UInt = #line) {
            XCTAssertThrowsError(try ComputerActions.parse(["actions": list], targets: targets, plan: plan), file: file, line: line) { error in
                XCTAssertTrue("\(error)".contains(words), "\(error)", file: file, line: line)
            }
        }
        refused([], "1 to 16 actions")
        refused(Array(repeating: ["action": "screenshot"], count: 17), "1 to 16 actions")
        refused([["action": "fly"]], "fly is not an action")
        refused([["action": "left_click"]], "needs a coordinate")
        refused([["action": "left_click", "coordinate": [1]]], "[x, y]")
        refused([["action": "left_click", "coordinate": [1, 1], "speed": 3]], "no field speed")
        refused([["action": "scroll", "coordinate": [1, 1], "scroll_direction": "down", "scroll_amount": 21]], "1 to 20")
        refused([["action": "key", "text": "ctrl+banana"]], "not a key name")
        refused([["action": "key", "text": "hyper+s"]], "not a modifier")
        refused([["action": "type", "text": String(repeating: "a", count: 4001)]], "4,000")
        refused([["action": "hold_key", "text": "shift", "duration": 11]], "0 to 10")
        refused([["action": "zoom", "region": [10, 10, 5, 20]]], "below and right")
        refused([["action": "left_click", "target": "the Save button"]], "only for models that do not read images")
        refused([["action": "left_click", "coordinate": [1, 1]]], plan: true, "At Plan")
        XCTAssertEqual(try ComputerActions.parse(["actions": [["action": "left_click", "target": "the Save button"]]], targets: true, plan: false)[0].target, "the Save button")
        XCTAssertEqual(try ComputerActions.parse(["actions": [["action": "zoom", "region": [0, 0, 10, 10]]]], targets: false, plan: true).count, 1)
    }

    func testKeyNamesAreTheSameEverywhere() throws {
        XCTAssertEqual(try KeyChord.parse("ctrl+s"), KeyChord(modifiers: [.ctrl], key: "s"))
        XCTAssertEqual(try KeyChord.parse("super+shift+T"), KeyChord(modifiers: [.cmd, .shift], key: "t"), "super means Command on macOS")
        XCTAssertEqual(try KeyChord.parse("Enter").key, "Return")
        XCTAssertEqual(try KeyChord.parse("ctrl++"), KeyChord(modifiers: [.ctrl], key: "+"), "a trailing plus is the key")
        XCTAssertEqual(try KeyChord.parse("f5").key, "F5")
        XCTAssertEqual(try KeyChord.parse("cmd+s").shown, "Cmd+S")
        XCTAssertEqual(try KeyChord.parse("ctrl+shift+Escape").shown, "Ctrl+Shift+Escape")
        XCTAssertEqual(MacKeys.code("Return"), 36)
        XCTAssertEqual(MacKeys.code("s"), 1)
        XCTAssertEqual(MacKeys.code("Escape"), 53)
        XCTAssertEqual(MacKeys.code("F12"), 111)
        for name in ["Return", "Tab", "Escape", "BackSpace", "Delete", "Home", "End", "Page_Up", "Page_Down", "Up", "Down", "Left", "Right", "space"] + (1...20).map({ "F\($0)" }) {
            XCTAssertNotNil(MacKeys.code(try KeyChord.parse(name).key), name)
        }
    }

    func testScreenshotsFitInside1280By800AndMapBackToTheScreen() {
        // A Retina display: 1440×900 points, 2880×1800 pixels, fitted to 1280×800.
        let fit = ScreenFit(FakeComputer.display)
        XCTAssertEqual([fit.width, fit.height], [1280, 800])
        let point = fit.toScreen(640, 400)
        XCTAssertEqual(point.x, 720.5625, accuracy: 0.01)
        XCTAssertEqual(point.y, 450.5625, accuracy: 0.01)
        XCTAssertEqual(fit.fromScreen(720.6, 450.6).map { [$0.x, $0.y] }, [640, 400])
        XCTAssertTrue(fit.inside(1279, 799))
        XCTAssertFalse(fit.inside(1280, 10))
        XCTAssertFalse(fit.inside(-1, 10))
        let zoom = fit.physical([0, 0, 640, 400])
        XCTAssertEqual([zoom.x, zoom.y, zoom.width, zoom.height], [0, 0, 1440, 900], "zoom crops the physical pixels")
        // Never scaled up; the shape is kept.
        XCTAssertEqual(ScreenFit.fit(1024, 768).width, 1024)
        XCTAssertEqual([ScreenFit.fit(1920, 1080).width, ScreenFit.fit(1920, 1080).height], [1280, 720])
        XCTAssertEqual([ScreenFit.fit(100, 50, up: true).width, ScreenFit.fit(100, 50, up: true).height], [1280, 640])
        // A second display to the right keeps its own origin.
        let second = ScreenFit(ComputerDisplay(id: 2, number: 2, x: 1440, y: 0, width: 1920, height: 1080, pixelWidth: 1920, pixelHeight: 1080))
        XCTAssertEqual(second.toScreen(0, 0).x, 1440.75, accuracy: 0.01)
        XCTAssertNil(second.fromScreen(100, 100), "a point on another display")
    }

    func testThePatchCheckSeesChangeOnlyUnderThePoint() {
        let flat = ComputerShot(width: 200, height: 100, png: Data(), pixels: [UInt8](repeating: 40, count: 200 * 100 * 4))
        var drawn = flat
        for y in 0..<30 { for x in 0..<30 { let i = (y * 200 + x) * 4; drawn.pixels[i] = 255; drawn.pixels[i + 1] = 255; drawn.pixels[i + 2] = 255 } }
        XCTAssertTrue(ComputerPatch.changed(flat, drawn, x: 10, y: 10))
        XCTAssertFalse(ComputerPatch.changed(flat, drawn, x: 150, y: 60), "a change elsewhere does not count")
        XCTAssertEqual(ComputerPatch.difference(flat, flat, x: 50, y: 50), 0)
        // A little noise (a blinking caret's worth) stays under the 12/255 line.
        var noisy = flat
        for y in 40..<44 { for x in 98..<100 { let i = (y * 200 + x) * 4; noisy.pixels[i] = 255 } }
        XCTAssertFalse(ComputerPatch.changed(flat, noisy, x: 100, y: 50))
    }

    func testTheLockKeepsOneSessionAtATimeAndAGoneProcessFreesIt() throws {
        let one = UUID(), two = UUID()
        XCTAssertTrue(ComputerLock.acquire(home: home, session: one))
        XCTAssertTrue(ComputerLock.holds(home: home, session: one))
        XCTAssertFalse(ComputerLock.acquire(home: home, session: two))
        XCTAssertTrue(ComputerLock.acquire(home: home, session: two, force: true), "Stop it and continue")
        XCTAssertFalse(ComputerLock.holds(home: home, session: one))
        ComputerLock.release(home: home, session: two)
        XCTAssertNil(ComputerLock.owner(home: home))
        // A lock left by a process that is gone is free.
        try #"{"pid": 999999, "session": "x"}"#.write(to: ComputerLock.file(home), atomically: true, encoding: .utf8)
        XCTAssertTrue(ComputerLock.acquire(home: home, session: one))
        ComputerLock.release(home: home, session: one)
    }

    func testResultLinesAndStepWords() throws {
        let click = ComputerAction(action: "left_click", coordinate: [412, 300])
        XCTAssertEqual(ComputerReport.line(1, click, app: "Paint", outcome: .done), "1. left_click (412, 300) in Paint: done")
        XCTAssertEqual(ComputerReport.line(2, ComputerAction(action: "type", text: "x"), app: "Paint", outcome: .failed(ComputerWords.notAllowed("Paint"))),
                       "2. type in Paint: failed — Paint is not allowed this session. Call request_app_access first.")
        XCTAssertEqual(ComputerReport.line(3, ComputerAction(action: "key", text: "ctrl+s"), app: nil, outcome: .notRun), "3. key ctrl+s: not run (an earlier action failed)")
        let fit = ScreenFit(FakeComputer.display)
        XCTAssertEqual(ComputerReport.footer(fit, displays: 2, front: "Paint"), "Screen 1280×800 (display 1 of 2). Front app: Paint.")
        XCTAssertEqual(ComputerReport.step(click, app: "Paint", control: "Rectangle"), "Clicked Rectangle")
        XCTAssertEqual(ComputerReport.step(click, app: "Paint", control: nil), "Clicked at (412, 300)")
        XCTAssertEqual(ComputerReport.step(ComputerAction(action: "key", text: "ctrl+s"), app: "Paint", control: nil), "Pressed Ctrl+S")
        XCTAssertEqual(ComputerReport.step(ComputerAction(action: "type", text: String(repeating: "a", count: 50)), app: nil, control: nil), "Typed " + String(repeating: "a", count: 40) + "…")
        XCTAssertEqual(ComputerReport.step(ComputerAction(action: "wait", duration: 2), app: nil, control: nil), "Waited 2 s")
        XCTAssertEqual(ComputerReport.step(ComputerAction(action: "left_click_drag", coordinate: [1, 1], startCoordinate: [0, 0]), app: "Paint", control: nil), "Dragged on Paint")
        XCTAssertEqual(ComputerWords.used("Paint", steps: 4), "Used Paint · 4 steps")
        XCTAssertEqual(ComputerWords.statusLine("Paint"), "● Mason is using Paint · Esc to stop")
    }

    func testComputerCommand() throws {
        let fake = FakeComputer()
        XCTAssertEqual(try ComputerCommand.run("", home: home, desktop: fake), "Computer use: off\nAlways allowed: none\nDenied: none")
        XCTAssertEqual(try ComputerCommand.run("on", home: home, desktop: fake), "Computer use: on")
        XCTAssertTrue(ComputerUseSettings.load(home: home).enabled)
        XCTAssertEqual(try ComputerCommand.run("deny paint", home: home, desktop: fake), "Paint is in Denied apps. Mason never asks for it.")
        XCTAssertEqual(ComputerUseSettings.load(home: home).denied, [ComputerAppRef(id: "com.example.paint", name: "Paint")])
        XCTAssertEqual(try ComputerCommand.run("", home: home, desktop: fake), "Computer use: on\nAlways allowed: none\nDenied: Paint")
        XCTAssertEqual(try ComputerCommand.run("forget Paint", home: home, desktop: fake), "Forgot Paint.")
        XCTAssertEqual(try ComputerCommand.run("off", home: home, desktop: fake), "Computer use: off")
        XCTAssertTrue(try ComputerCommand.run("dance", home: home, desktop: fake).hasPrefix("/computer "))
    }

    // MARK: the tools in a run

    func agent(_ store: SessionStore, _ replies: [ModelReply], fake: FakeComputer, images: Bool = true, answers: [Int] = [0], asked: Box2<[ApprovalRequest]>) -> (Agent, ScriptedModel) {
        let model = ScriptedModel(replies)
        let agent = Agent(store: store, model: model, approve: { request in asked.value.append(request); return true }, emit: { _ in })
        var picks = answers
        agent.choose = { request in asked.value.append(request); return picks.isEmpty ? 2 : picks.removeFirst() }
        agent.computer = fake
        agent.visionPinned = images
        return (agent, model)
    }

    func testOffMeansNoToolsAndAPlainAnswer() async throws {
        var (store, session) = try makeSession()
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        let (agent, model) = agent(store, [actions([["action": "screenshot"]]), ModelReply(text: "Off.")], fake: fake, asked: asked)
        await agent.run(&session, request: "Draw a circle in Paint")
        XCTAssertFalse(model.seenTools[0].contains("computer"))
        XCTAssertTrue(model.seen[0][0].content.contains(ComputerWords.off), "the model is told it is off and where to turn it on")
        XCTAssertEqual(session.activities[0].result, ComputerWords.off)
        XCTAssertTrue(fake.done.isEmpty)
    }

    func testAnAllowedAppIsUsedWithoutAskingAgainAndEveryCheckRefusesInPlainWords() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true }
        var (store, session) = try makeSession(.auto)
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        // Paint's canvas is at x < 480 points: screenshot x < 426. The browser is in the middle, the terminal right.
        let replies = [
            actions([["action": "screenshot"], ["action": "left_click", "coordinate": [100, 300]]]),
            callJSON("request_app_access", ["app": "Paint", "reason": "To draw the circle you asked for."]),
            actions([["action": "screenshot"], ["action": "left_click", "coordinate": [100, 300]], ["action": "type", "text": "Circle"], ["action": "key", "text": "cmd+s"],
                     ["action": "left_click", "coordinate": [600, 300]], ["action": "key", "text": "Return"]]),
            actions([["action": "left_click", "coordinate": [1200, 300]]]),
            actions([["action": "left_click", "coordinate": [1000, 300]]]),
            callJSON("request_app_access", ["app": "Terminal", "reason": "To press Run."]),
            actions([["action": "left_click", "coordinate": [1000, 300]], ["action": "type", "text": "ls"]]),
            ModelReply(text: "Drew it."),
        ]
        let (agent, model) = agent(store, replies, fake: fake, answers: [0, 1], asked: asked)
        var presence: [String?] = []
        agent.computerPresence = { presence.append($0) }
        await agent.run(&session, request: "Draw a circle in Paint")
        let results = session.activities.map(\.result)

        // Before Paint is allowed, a click there is refused and nothing is done.
        XCTAssertTrue(results[0].contains("1. screenshot: done\n2. left_click (100, 300) in Paint: failed — Paint is not allowed this session. Call request_app_access first."), results[0])
        XCTAssertTrue(results[0].contains("No app is allowed yet"), "the model is told why the picture is empty")
        // The one-app ask: title, reason, level and warning lines, three answers.
        XCTAssertEqual(asked.value[0].title, "Let Mason use Paint?")
        XCTAssertEqual(asked.value[0].detail, "To draw the circle you asked for.")
        XCTAssertEqual(asked.value[0].choices, ["Allow for this session", "Always allow", "Deny"])
        XCTAssertEqual(results[1], "Paint is allowed for this session. Level: Full.")
        XCTAssertTrue(fake.shown.contains(11), "Paint, hidden at the start, shows again once allowed")
        // Once allowed, actions in Paint do not ask, even outside Auto; the browser is view only and stops the batch.
        XCTAssertTrue(results[2].contains("2. left_click (100, 300) in Paint: done\n3. type in Paint: done\n4. key cmd+s in Paint: done\n5. left_click (600, 300) in Browser: failed — Browser is not allowed this session. Call request_app_access first.\n6. key Return: not run (an earlier action failed)"), results[2])
        XCTAssertTrue(results[2].contains("Screen 1280×800 (display 1 of 2). Front app: Paint."))
        XCTAssertEqual(fake.done, ["left×1 113,338", "type Circle", "key Cmd+S×1", "left×1 1125,338", "type ls"], "the points are mapped to the Retina screen")
        XCTAssertEqual(session.activities[2].computer?.map(\.line), ["Took a screenshot", "Clicked at (100, 300)", "Typed Circle", "Pressed Cmd+S", "✕ Browser is not allowed this session. Call request_app_access first."])
        XCTAssertEqual(session.activities[2].app, "Paint")
        // Mason's own window, and a click-only app's typing, are refused.
        XCTAssertTrue(results[3].contains("Mason can't use its own window."), results[3])
        XCTAssertTrue(results[4].contains("Terminal is not allowed this session."), results[4])
        XCTAssertEqual(asked.value[1].detail, "To press Run.\nClick only: Mason can click and scroll here, not type.\nCan run commands on your computer.")
        XCTAssertEqual(results[5], "Terminal is allowed always. Level: Click only. Click only: Mason can click and scroll here, not type.")
        XCTAssertTrue(ComputerUseSettings.load(home: home).isAlwaysAllowed("com.example.terminal"), "Always allow is saved in Settings")
        XCTAssertTrue(results[6].contains("1. left_click (1000, 300) in Terminal: done"), results[6])
        XCTAssertTrue(results[6].contains("2. type in Paint: done"), "typing goes to the app with focus, which is Paint")
        XCTAssertEqual(asked.value.count, 2, "nothing else asked")
        // The model that reads images gets each final picture as an image after the step's results.
        let shots = model.seen[1].filter { $0.role == "user" && ($0.images?.isEmpty == false) }
        XCTAssertEqual(shots.last?.content, "The screenshot computer returned.")
        // The strip came and went; the hidden apps came back; the lock is free.
        XCTAssertEqual(presence.first ?? nil, "Paint")
        XCTAssertNil(presence.last ?? "still shown")
        XCTAssertFalse(fake.watching, "Esc is no longer watched")
        XCTAssertTrue(Set(fake.shown).isSuperset(of: fake.hidden))
        XCTAssertNil(ComputerLock.owner(home: home))
        // The thread groups it: "Used Paint · n steps", opened as one line per action.
        let rows = Steps.rows(session.activities, changes: [])
        XCTAssertTrue(rows.contains { $0.label.hasPrefix("Used ") && $0.label.contains(" steps") }, rows.map(\.label).joined(separator: " | "))
        if let row = rows.first(where: { $0.label.hasPrefix("Used ") }), case .computer(let steps) = Steps.opened(row, session.activities, changes: []) {
            XCTAssertTrue(steps.contains { $0.line == "Typed Circle" && $0.ok })
            XCTAssertTrue(steps.contains { $0.line.hasPrefix("✕ ") && !$0.ok })
        } else { XCTFail("the computer step opens as its action lines") }
    }

    func testPasswordsScreenChangesOutsidePointsAndDeniedAppsAreRefused() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref); $0.alwaysAllow(FakeComputer.browser.ref); $0.deny(FakeComputer.settings.ref) }
        var (store, session) = try makeSession(.auto)
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        fake.password = true
        final class Drawer: ChatModel {
            let inner: ScriptedModel; let fake: FakeComputer
            init(_ inner: ScriptedModel, _ fake: FakeComputer) { self.inner = inner; self.fake = fake }
            var name: String { inner.name }
            func complete(messages: [ChatMessage], tools: [ToolSpec], onText: @escaping (String) -> Void) async throws -> ModelReply {
                // Between the third and fourth calls, something is drawn at (100, 300).
                if inner.seen.count == 3 { fake.drawn = [(100, 300)] }
                return try await inner.complete(messages: messages, tools: tools, onText: onText)
            }
        }
        let script = ScriptedModel([
            actions([["action": "screenshot"], ["action": "type", "text": "hunter2"]]),
            actions([["action": "left_click", "coordinate": [1300, 900]]]),
            callJSON("request_app_access", ["app": "System Settings", "reason": "To change it."]),
            actions([["action": "left_click", "coordinate": [100, 300]], ["action": "left_click", "coordinate": [300, 600]]]),
            actions([["action": "screenshot"], ["action": "scroll", "coordinate": [600, 300], "scroll_direction": "down"]]),
            ModelReply(text: "Done."),
        ])
        let agent = Agent(store: store, model: Drawer(script, fake), approve: { _ in XCTFail("nothing to approve"); return false }, emit: { _ in })
        agent.choose = { request in asked.value.append(request); return 0 }
        agent.computer = fake
        agent.visionPinned = true
        await agent.run(&session, request: "Use Paint")
        let results = session.activities.map(\.result)
        XCTAssertTrue(results[0].contains("2. type in Paint: failed — Didn't type into a password box. Ask the user to type it, then continue."), results[0])
        XCTAssertTrue(results[1].contains("(1300, 900) is outside the screenshot."), "refused, not clamped")
        XCTAssertEqual(results[2], "System Settings is in the user's Denied apps. Don't use it.")
        XCTAssertEqual(session.activities[2].state, .denied)
        XCTAssertTrue(asked.value.isEmpty, "Denied apps and always-allowed apps never ask")
        XCTAssertTrue(results[3].contains("1. left_click (100, 300) in Paint: failed — The screen changed under (100, 300). Take a new screenshot."), results[3])
        XCTAssertTrue(results[3].contains("2. left_click (300, 600): not run"))
        XCTAssertTrue(results[4].contains("2. scroll down (600, 300) in Browser: failed — Browser is view only: Mason can look but not click or type there."), results[4])
        XCTAssertEqual(session.activities[4].app, "Browser")
        XCTAssertTrue(fake.done.isEmpty, "nothing was clicked, typed or scrolled")
    }

    func testEscStopsTheRun() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref) }
        var (store, session) = try makeSession(.auto)
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        fake.escapeOn = "type"
        let (agent, model) = agent(store, [actions([["action": "screenshot"], ["action": "type", "text": "a"], ["action": "key", "text": "Return"]]), ModelReply(text: "never")], fake: fake, asked: asked)
        await agent.run(&session, request: "Type in Paint")
        XCTAssertTrue(session.activities[0].result.contains("3. key Return: failed — Stopped: the user pressed Esc."), session.activities[0].result)
        XCTAssertEqual(fake.done, ["type a"])
        XCTAssertEqual(model.seen.count, 1, "the run stopped: the model was not asked again")
        XCTAssertNil(ComputerLock.owner(home: home))
    }

    func testAnotherSessionHoldingTheComputerAsks() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref) }
        var (store, session) = try makeSession(.auto)
        XCTAssertTrue(ComputerLock.acquire(home: home, session: UUID()))
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        let (agent, _) = agent(store, [actions([["action": "screenshot"]]), actions([["action": "screenshot"]]), ModelReply(text: "ok")], fake: fake, answers: [2, 0], asked: asked)
        await agent.run(&session, request: "Look")
        XCTAssertEqual(asked.value.first?.title, "Another session is using the computer.")
        XCTAssertEqual(asked.value.first?.choices, ["Stop it and continue", "Wait"])
        XCTAssertEqual(session.activities[0].result, ComputerWords.busy)
        XCTAssertTrue(session.activities[1].result.hasPrefix("1. screenshot: done"), "Stop it and continue takes the computer over")
    }

    func testAModelThatDoesNotReadImagesGetsTheVisualModelsWordsAndMayNameATarget() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref) }
        var (store, session) = try makeSession(.auto)
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([]), seer = FakeSeer()
        let (agent, model) = agent(store, [actions([["action": "screenshot"]]), actions([["action": "left_click", "target": "the Save button"]]),
                                           actions([["action": "left_click", "target": "the missing thing"]]), ModelReply(text: "Saved.")], fake: fake, images: false, asked: asked)
        agent.seer = seer
        await agent.run(&session, request: "Save the drawing")
        XCTAssertTrue(session.activities[0].result.contains("What the screen shows (from the visual model):\nA drawing app with a blank canvas and a Save button."))
        XCTAssertTrue(session.activities[0].result.contains("c1 · button · Save  [press]  at (115, 44)"), session.activities[0].result)
        XCTAssertFalse(session.activities[0].result.contains("hunter2"), "a password field's value is never shown")
        XCTAssertTrue(session.activities[1].result.hasPrefix("1. left_click “the Save button” in Paint: done"), session.activities[1].result)
        XCTAssertEqual(fake.done.first, "left×1 129,50")
        XCTAssertEqual(session.activities[1].computer?.first?.line, "Clicked Save", "the step names the control under the point")
        XCTAssertTrue(session.activities[2].result.contains("The visual model did not find “the missing thing” on the screen."))
        XCTAssertTrue(model.seen.allSatisfy { $0.allSatisfy { $0.images == nil } }, "no pictures go to a model that cannot read them")
        XCTAssertFalse(model.seenTools[0].isEmpty)
    }

    func testAppFindAndAppActUseTheControlsAndRefuseAPasswordBox() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref) }
        var (store, session) = try makeSession(.auto)
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        let (agent, _) = agent(store, [callJSON("app_find", ["app": "Paint", "query": "save"]), callJSON("app_act", ["id": "c1", "operation": "press"]),
                                       callJSON("app_act", ["id": "c2", "operation": "set", "value": "secret"]), callJSON("app_find", ["app": "Browser"]), ModelReply(text: "ok")],
                                   fake: fake, asked: asked)
        await agent.run(&session, request: "Press Save")
        XCTAssertTrue(session.activities[0].result.contains("c1 · button · Save  [press]  at (115, 44)"), session.activities[0].result)
        XCTAssertFalse(session.activities[0].result.contains("Title"), "the query narrows the list")
        XCTAssertTrue(session.activities[1].result.hasPrefix("Pressed Save in Paint."))
        XCTAssertEqual(session.activities[1].computer?.map(\.line), ["Clicked Save"])
        XCTAssertEqual(session.activities[2].result, ComputerWords.password)
        XCTAssertEqual(session.activities[3].result, "Browser is not allowed this session. Call request_app_access first.")
        XCTAssertEqual(fake.done, ["press c1 "])
    }

    func testPlanLooksButDoesNotAct() async throws {
        try ComputerUseSettings.update(home: home) { $0.enabled = true; $0.alwaysAllow(FakeComputer.paint.ref) }
        var (store, session) = try makeSession(.readOnly)
        session.askOnly = true
        let fake = FakeComputer(), asked = Box2<[ApprovalRequest]>([])
        let (agent, model) = agent(store, [actions([["action": "screenshot"], ["action": "left_click", "coordinate": [1, 1]]]), actions([["action": "zoom", "region": [0, 0, 100, 100]]]), ModelReply(text: "Looked.")],
                                   fake: fake, asked: asked)
        await agent.run(&session, request: "Look at Paint")
        XCTAssertEqual(Set(model.seenTools[0]).intersection(ComputerTools.names), ["computer", "app_find", "request_app_access"])
        XCTAssertTrue(session.activities[0].result.contains("At Plan"), "the whole call is refused before anything is done")
        XCTAssertTrue(session.activities[1].result.hasPrefix("1. zoom (0, 0, 100, 100): done"), session.activities[1].result)
        XCTAssertTrue(fake.done.isEmpty)
    }

    func testRecordsCountEachAction() throws {
        var session = Session(workspace: base.path)
        var turn = Turn(request: "Use Paint", firstActivity: 0)
        turn.started = Date()
        session.turns = [turn]
        var activity = Activity(tool: "computer", subject: "", state: .failed, result: "")
        activity.computer = [ComputerStep(line: "Took a screenshot", ok: true), ComputerStep(line: "Clicked Save", ok: true), ComputerStep(line: "✕ no", ok: false)]
        session.activities = [activity]
        session.ending = RunEnding(code: "done", kept: 0)
        ModelRecords.recordRun(session, turn: 0, key: "m", name: "m", peakPromptTokens: 0, home: home)
        let record = ModelRecords.record("m", home: home)
        XCTAssertEqual(record?.jobs.computerUse.steps, 3)
        XCTAssertEqual(record?.jobs.computerUse.worked, 2)
        XCTAssertEqual(record?.jobs.computerUse.failed, 1)
        XCTAssertEqual(record?.jobs.computerUse.runs, 1)
        XCTAssertEqual(record?.jobs.computerUse.reached, 1)
    }

    /// The shared stand-in model over HTTP: the computer tool's schema goes out, its scripted calls come back, and the
    /// visual model answers in the JSON schemas asked for.
    func testTheStubModelDrivesComputerUseOverHTTP() async throws {
        let stub = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("stub-model.py").path
        let port = Int.random(in: 20000...40000)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/env")
        process.arguments = ["python3", stub, String(port)]
        var environment = ProcessInfo.processInfo.environment
        environment["STUB_CLICK"] = "40,20"
        process.environment = environment
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
        do { try process.run() } catch { throw XCTSkip("python3 is not available here.") }
        defer { process.terminate() }
        let url = "http://127.0.0.1:\(port)"
        for _ in 0..<50 where await OpenAIClient.models(at: url, timeout: 0.3) == nil { try await Task.sleep(nanoseconds: 100_000_000) }
        guard await OpenAIClient.models(at: url) != nil else { throw XCTSkip("The stub model did not start.") }

        // The visual model, in its JSON schemas: a PNG header is enough for the stub to read the size.
        var png = Data([137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82])
        png.append(contentsOf: [0, 0, 5, 0, 0, 0, 3, 32])
        let shot = ComputerShot(width: 1280, height: 800, png: png, pixels: [])
        let seer = VisualRoleSeer(ModelEndpoint(url: url, model: "stub"))
        let described = try await seer.describe(shot)
        XCTAssertEqual(described, "A 1280 by 800 picture, a real PNG")
        let found = try await seer.locate("the red circle", in: shot)
        XCTAssertEqual(found.map { [$0.x, $0.y] }, [40, 20])

        // A run: request_app_access, then the scripted actions, then the answer.
        try ComputerUseSettings.update(home: home) { $0.enabled = true }
        var (store, session) = try makeSession(.auto)
        let fake = FakeComputer()
        let agent = Agent(store: store, model: try OpenAIClient(ModelEndpoint(url: url, model: "stub")), approve: { _ in true }, emit: { _ in })
        var asked: [String] = []
        agent.choose = { asked.append($0.title); return 0 }
        agent.computer = fake
        agent.visionPinned = true
        await agent.run(&session, request: #"On the computer, use Paint: [{"action": "screenshot"}, {"action": "left_click", "coordinate": [100, 300]}, {"action": "type", "text": "hi"}]"#)
        XCTAssertEqual(asked, ["Let Mason use Paint?"])
        XCTAssertEqual(session.activities.map(\.tool), ["request_app_access", "computer"])
        XCTAssertTrue(session.activities[1].result.contains("3. type in Paint: done"), session.activities[1].result)
        XCTAssertEqual(fake.done, ["left×1 113,338", "type hi"])
        XCTAssertEqual(session.turns.last?.answer, "Used Paint.")
    }
}
