import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

// Computer use (docs/design/computer-use.md): the model sees the screen and uses apps the user allowed, one app at a
// time, with real pointer and keyboard input. Everything here is plain Swift, the same on every computer, so it is
// tested on Linux too; the macOS screen, input and accessibility live in Desktop.swift.

// MARK: stored settings (§11.1)

/// An app as the settings name it: its bundle identifier on macOS and the name the system shows.
public struct ComputerAppRef: Codable, Equatable, Hashable {
    public var id: String
    public var name: String
    public init(id: String, name: String) { self.id = id; self.name = name }
}

/// `computer-use.json` in the settings folder, beside `full-access-confirmed`. A missing file means all defaults.
public struct ComputerUseSettings: Codable, Equatable {
    public var enabled = false
    public var alwaysAllowed: [ComputerAppRef] = []
    public var denied: [ComputerAppRef] = []
    public var showHiddenAppsAfter = true

    public init() {}
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        enabled = (try? c.decodeIfPresent(Bool.self, forKey: .enabled)) ?? false
        alwaysAllowed = (try? c.decodeIfPresent([ComputerAppRef].self, forKey: .alwaysAllowed)) ?? []
        denied = (try? c.decodeIfPresent([ComputerAppRef].self, forKey: .denied)) ?? []
        showHiddenAppsAfter = (try? c.decodeIfPresent(Bool.self, forKey: .showHiddenAppsAfter)) ?? true
    }

    public static func file(_ home: URL) -> URL { home.appendingPathComponent("computer-use.json") }

    public static func load(home: URL = DataHome.url) -> ComputerUseSettings {
        guard let data = try? Data(contentsOf: file(home)) else { return ComputerUseSettings() }
        return (try? JSONDecoder().decode(ComputerUseSettings.self, from: data)) ?? ComputerUseSettings()
    }

    public func save(home: URL = DataHome.url) throws {
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try encoder.encode(self).write(to: ComputerUseSettings.file(home), options: .atomic)
    }

    /// Changes the stored settings and saves them.
    @discardableResult
    public static func update(home: URL = DataHome.url, _ change: (inout ComputerUseSettings) -> Void) throws -> ComputerUseSettings {
        var settings = load(home: home)
        change(&settings)
        try settings.save(home: home)
        return settings
    }

    static func matches(_ ref: ComputerAppRef, _ id: String) -> Bool { ref.id.lowercased() == id.lowercased() }
    public func isAlwaysAllowed(_ id: String) -> Bool { alwaysAllowed.contains { Self.matches($0, id) } }
    public func isDenied(_ id: String) -> Bool { denied.contains { Self.matches($0, id) } }

    /// Adds an app to Always-allowed apps (and takes it off Denied apps).
    public mutating func alwaysAllow(_ app: ComputerAppRef) {
        denied.removeAll { Self.matches($0, app.id) }
        if !isAlwaysAllowed(app.id) { alwaysAllowed.append(app) }
    }

    /// Adds an app to Denied apps (and takes it off Always-allowed apps).
    public mutating func deny(_ app: ComputerAppRef) {
        alwaysAllowed.removeAll { Self.matches($0, app.id) }
        if !isDenied(app.id) { denied.append(app) }
    }

    /// Takes an app off both lists, by id or by name. Returns whether anything was removed.
    @discardableResult
    public mutating func forget(_ nameOrId: String) -> Bool {
        let key = nameOrId.trimmingCharacters(in: .whitespaces).lowercased()
        let before = alwaysAllowed.count + denied.count
        alwaysAllowed.removeAll { $0.id.lowercased() == key || $0.name.lowercased() == key }
        denied.removeAll { $0.id.lowercased() == key || $0.name.lowercased() == key }
        return alwaysAllowed.count + denied.count != before
    }
}

// MARK: levels by kind of app (§4.2)

/// What the model may do in an app: everything, click and scroll, or only look.
public enum ComputerTier: String, Codable, Equatable, Sendable {
    case full, click, view

    /// "Full", "Click only", "View only".
    public var name: String {
        switch self {
        case .full: return "Full"
        case .click: return "Click only"
        case .view: return "View only"
        }
    }

    /// The level line of the ask card (§11.4), or nil for Full.
    public func cardLine(_ app: String) -> String? {
        switch self {
        case .full: return nil
        case .click: return "Click only: Mason can click and scroll here, not type."
        case .view: return "View only: Mason can see \(app) but not click or type."
        }
    }
}

/// An app on this computer, with what the operating system records about it.
public struct ComputerApp: Equatable {
    /// The bundle identifier on macOS.
    public var id: String
    /// The name the system shows.
    public var name: String
    /// The process, or 0 when the app is installed but not running.
    public var pid: Int32
    /// `LSApplicationCategoryType` on macOS (`public.app-category.developer-tools`); nil when it declares none.
    public var category: String?
    /// Registered to open http/https links.
    public var browser: Bool
    /// The folder handler: Finder on macOS.
    public var fileManager: Bool
    /// The app that opens the system settings.
    public var systemSettings: Bool
    /// A terminal: an app that hosts a command line (on macOS this is part of the developer-tools category).
    public var terminal: Bool
    /// Mason itself.
    public var mason: Bool
    /// Runs as another user (root) than Mason: the authorisation dialog and the like.
    public var elevated: Bool

    public init(id: String, name: String, pid: Int32 = 0, category: String? = nil, browser: Bool = false, fileManager: Bool = false, systemSettings: Bool = false,
                terminal: Bool = false, mason: Bool = false, elevated: Bool = false) {
        self.id = id; self.name = name; self.pid = pid; self.category = category; self.browser = browser; self.fileManager = fileManager
        self.systemSettings = systemSettings; self.terminal = terminal; self.mason = mason; self.elevated = elevated
    }

    public var ref: ComputerAppRef { ComputerAppRef(id: id, name: name) }
}

public enum ComputerTiers {
    /// The macOS category that makes an app click only: terminals and code editors.
    public static let developerTools = "public.app-category.developer-tools"
    /// The Linux desktop-file categories that make an app click only, and the one that makes it a browser.
    public static let clickCategories: Set<String> = ["terminalemulator", "development", "ide"]

    /// The level of an app, from what the operating system records about it: browsers are view only; terminals and
    /// code editors (by category) click only; every other app full.
    public static func tier(_ app: ComputerApp) -> ComputerTier {
        if app.browser { return .view }
        if app.terminal { return .click }
        if let category = app.category?.lowercased() {
            if category == developerTools { return .click }
            let parts = Set(category.split(whereSeparator: { $0 == ";" || $0 == "," || $0 == " " }).map(String.init))
            if parts.contains("webbrowser") { return .view }
            if !parts.isDisjoint(with: clickCategories) { return .click }
        }
        return .full
    }

    /// The warning the ask card shows in amber, in Claude's words, or nil.
    public static func warning(_ app: ComputerApp) -> String? {
        if app.systemSettings { return ComputerWords.warnSettings }
        if app.fileManager { return ComputerWords.warnFiles }
        if tier(app) == .click { return ComputerWords.warnCommands }
        return nil
    }

    /// Whether an action is within a level. Click only allows plain clicks, scrolls and moving the pointer.
    public static func allows(_ tier: ComputerTier, _ action: ComputerAction) -> Bool {
        switch tier {
        case .full: return true
        case .view: return ComputerAction.looking.contains(action.action)
        case .click:
            if ComputerAction.looking.contains(action.action) { return true }
            guard ["left_click", "double_click", "triple_click", "scroll", "mouse_move"].contains(action.action) else { return false }
            return (action.modifiers ?? "").trimmingCharacters(in: .whitespaces).isEmpty
        }
    }
}

// MARK: words (§11.3, §11.4)

public enum ComputerWords {
    public static let off = "Computer use is off. The user can turn it on in Settings › Computer use (or /computer on)."
    public static func notAllowed(_ app: String) -> String { "\(app) is not allowed this session. Call request_app_access first." }
    public static func denied(_ app: String) -> String { "\(app) is in the user's Denied apps. Don't use it." }
    public static func viewOnly(_ app: String) -> String { "\(app) is view only: Mason can look but not click or type there." }
    public static func clickOnly(_ app: String) -> String { "\(app) is click only: Mason can click and scroll there, not type." }
    public static let password = "Didn't type into a password box. Ask the user to type it, then continue."
    public static func elevated(_ app: String) -> String { "\(app) can't be used: it runs with administrator rights." }
    public static let masonItself = "Mason can't use its own window."
    public static func changed(_ x: Int, _ y: Int) -> String { "The screen changed under (\(x), \(y)). Take a new screenshot." }
    public static func outside(_ x: Int, _ y: Int) -> String { "(\(x), \(y)) is outside the screenshot." }
    public static let stopped = "Stopped: the user pressed Esc."
    public static let busy = "Another session is using the computer."

    // The ask card (board A) and the CLI's numbered ask (board D).
    public static func askTitle(_ app: String) -> String { "Let Mason use \(app)?" }
    public static let allowSession = "Allow for this session"
    public static let alwaysAllow = "Always allow"
    public static let deny = "Deny"
    public static var askChoices: [String] { [allowSession, alwaysAllow, deny] }
    public static let warnCommands = "Can run commands on your computer."
    public static let warnFiles = "Can open, change, or delete any file, and run apps and scripts."
    public static let warnSettings = "Can change system settings."
    public static let warnings: [String] = [warnCommands, warnFiles, warnSettings]
    public static let clipboardTitle = "Let Mason read the clipboard?"
    /// Wait is last, so Esc (which picks the last answer) keeps the other session's turn.
    public static let busyChoices = ["Stop it and continue", "Wait"]

    // Settings › Computer use (board B).
    public static let page = "Computer use"
    public static let switchTitle = "Let Mason use apps on this computer"
    public static let switchDetail = "Mason sees the screen and clicks and types in apps you allow. It asks before using each app."
    public static let alwaysAllowedTitle = "Always-allowed apps"
    public static let deniedTitle = "Denied apps"
    public static let deniedDetail = "Mason never asks for these."
    public static let remove = "Remove"
    public static let showHiddenTitle = "Show hidden apps again when Mason finishes"
    public static let showHiddenDetail = "Other apps are hidden while Mason works, so it only sees the ones you allowed."
    public static let accessibility = "Accessibility"
    public static let screenRecording = "Screen Recording"
    public static let granted = "Granted"
    public static let notGranted = "Not granted"
    public static let openSystemSettings = "Open System Settings"
    public static let accessibilityLink = "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"
    public static let screenRecordingLink = "x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture"

    // The strip (board C) and the CLI's status line (board D).
    public static func using(_ app: String) -> String { "Mason is using \(app)" }
    public static let escToStop = "Esc to stop"
    public static func statusLine(_ app: String) -> String { "● Mason is using \(app) · Esc to stop" }

    // Tools popover group.
    public static let groupName = "Computer use"
    public static let groupDetail = "See and use apps you allow"

    /// "Used Paint · 4 steps".
    public static func used(_ app: String, steps: Int) -> String { "Used \(app) · \(steps) step\(steps == 1 ? "" : "s")" }

    /// The system prompt line (§2): the order of tools Claude uses.
    public static let promptLine = "Computer use: use your own tools first, then commands, then the browser tools for the project's pages; use the computer tools only for apps nothing else can reach. Call request_app_access before the first action in an app."
}

// MARK: the tools (§11.2)

public enum ComputerTools {
    public static let names: Set<String> = ["computer", "app_find", "app_act", "request_app_access"]
    public static let actions = ["screenshot", "zoom", "left_click", "right_click", "middle_click", "double_click", "triple_click", "left_click_drag", "mouse_move",
                                 "left_mouse_down", "left_mouse_up", "scroll", "type", "key", "hold_key", "wait", "cursor_position", "switch_display",
                                 "read_clipboard", "write_clipboard"]
    /// What Plan offers: looking only.
    public static let planActions = ["screenshot", "zoom", "cursor_position", "switch_display"]

    static func schema(_ properties: [String: Any], required: [String]) -> [String: Any] {
        ["type": "object", "properties": properties, "required": required, "additionalProperties": false]
    }

    public static func computer(plan: Bool) -> ToolSpec {
        let point: [String: Any] = ["type": "array", "items": ["type": "integer"], "minItems": 2, "maxItems": 2]
        let action: [String: Any] = [
            "type": "object",
            "properties": [
                "action": ["type": "string", "enum": plan ? planActions : actions],
                "coordinate": point,
                "start_coordinate": point,
                "region": ["type": "array", "items": ["type": "integer"], "minItems": 4, "maxItems": 4],
                "modifiers": ["type": "string"],
                "scroll_direction": ["type": "string", "enum": ["up", "down", "left", "right"]],
                "scroll_amount": ["type": "integer", "minimum": 1, "maximum": 20],
                "text": ["type": "string"],
                "repeat": ["type": "integer", "minimum": 1, "maximum": 100],
                "duration": ["type": "number", "minimum": 0, "maximum": 10],
                "display": ["type": "integer"],
                "target": ["type": "string"],
            ] as [String: Any],
            "required": ["action"],
            "additionalProperties": false,
        ]
        return ToolSpec(name: "computer", description: "See the screen and use apps the user allowed: click, type, press keys, scroll. Coordinates are pixels of the latest screenshot.",
                        parameters: schema(["actions": ["type": "array", "items": action, "minItems": 1, "maxItems": 16]], required: ["actions"]))
    }

    public static let appFind = ToolSpec(name: "app_find", description: "List or find controls of an allowed app, with their centre in screenshot pixels.",
                                         parameters: schema(["app": ["type": "string"], "query": ["type": "string"]], required: ["app"]))
    public static let appAct = ToolSpec(name: "app_act", description: "Press or set a control from the latest app_find.",
                                        parameters: schema(["id": ["type": "string"], "operation": ["type": "string", "enum": ["press", "set"]], "value": ["type": "string"]], required: ["id", "operation"]))
    public static let requestAccess = ToolSpec(name: "request_app_access", description: "Ask the user to let you use one app. Call it before the first action in an app.",
                                               parameters: schema(["app": ["type": "string"], "reason": ["type": "string"]], required: ["app", "reason"]))

    /// The tools a session is offered: none while computer use is off or this computer has no way to do it; at Plan,
    /// looking, app_find and request_app_access.
    public static func offered(enabled: Bool, available: Bool, plan: Bool) -> [ToolSpec] {
        guard enabled, available else { return [] }
        return plan ? [computer(plan: true), appFind, requestAccess] : [computer(plan: false), appFind, appAct, requestAccess]
    }
}

// MARK: one action, checked against the schema before anything is done (§5)

public struct ComputerAction: Equatable {
    public var action: String
    public var coordinate: [Int]?
    public var startCoordinate: [Int]?
    public var region: [Int]?
    public var modifiers: String?
    public var scrollDirection: String?
    public var scrollAmount: Int?
    public var text: String?
    public var repeatCount: Int?
    public var duration: Double?
    public var display: Int?
    public var target: String?

    public init(action: String, coordinate: [Int]? = nil, startCoordinate: [Int]? = nil, region: [Int]? = nil, modifiers: String? = nil, scrollDirection: String? = nil,
                scrollAmount: Int? = nil, text: String? = nil, repeatCount: Int? = nil, duration: Double? = nil, display: Int? = nil, target: String? = nil) {
        self.action = action; self.coordinate = coordinate; self.startCoordinate = startCoordinate; self.region = region; self.modifiers = modifiers
        self.scrollDirection = scrollDirection; self.scrollAmount = scrollAmount; self.text = text; self.repeatCount = repeatCount; self.duration = duration
        self.display = display; self.target = target
    }

    /// Actions that only look.
    public static let looking: Set<String> = ["screenshot", "zoom", "cursor_position", "wait", "switch_display"]
    /// Actions aimed at a point, checked against the app under it.
    public static let pointed: Set<String> = ["left_click", "right_click", "middle_click", "double_click", "triple_click", "left_click_drag", "mouse_move", "scroll", "left_mouse_down", "left_mouse_up"]
    /// Actions that go to the app with focus.
    public static let keyed: Set<String> = ["type", "key", "hold_key"]
    /// Actions whose point must still look the same as in the screenshot (§4.4).
    public static let patchChecked: Set<String> = ["left_click", "right_click", "middle_click", "double_click", "triple_click", "left_click_drag", "scroll", "left_mouse_down"]

    /// The point it acts at: the drag's start for a drag.
    public var point: [Int]? { action == "left_click_drag" ? startCoordinate : coordinate }

    /// How the model's result names it: "left_click (412, 300)", "key ctrl+s", "type".
    public var described: String {
        switch action {
        case "key", "hold_key": return action + (text.map { " " + $0 } ?? "")
        case "scroll": return "scroll " + (scrollDirection ?? "") + (coordinate.map { " (\($0[0]), \($0[1]))" } ?? "")
        case "left_click_drag":
            if let start = startCoordinate, let end = coordinate { return "left_click_drag (\(start[0]), \(start[1])) to (\(end[0]), \(end[1]))" }
            return action
        case "zoom": return region.map { "zoom (\($0[0]), \($0[1]), \($0[2]), \($0[3]))" } ?? action
        case "switch_display": return "switch_display " + (display.map(String.init) ?? "")
        default:
            if let point = coordinate { return action + " (\(point[0]), \(point[1]))" }
            if let target { return action + " “\(target.prefix(60))”" }
            return action
        }
    }
}

public enum ComputerActions {
    public static let limit = 16
    public static let typeLimit = 4000

    /// Reads the `actions` of a computer call, strictly: unknown actions or fields, missing fields and values out of
    /// range are refused before anything is done. `target` is accepted in place of a coordinate only for a model that
    /// does not read images; at Plan only looking is allowed.
    public static func parse(_ arguments: [String: Any], targets: Bool, plan: Bool) throws -> [ComputerAction] {
        guard let list = arguments["actions"] as? [Any] else { throw MasonError("computer needs actions: a list of 1 to \(limit) actions.") }
        guard (1...limit).contains(list.count) else { throw MasonError("computer takes 1 to \(limit) actions; \(list.count) were sent.") }
        let extra = Set(arguments.keys).subtracting(["actions"])
        if let key = extra.sorted().first { throw MasonError("computer has no field \(key); send {\"actions\": [...]}.") }
        return try list.enumerated().map { index, item in
            guard let object = item as? [String: Any] else { throw MasonError("Action \(index + 1) is not an object.") }
            return try one(object, number: index + 1, targets: targets, plan: plan)
        }
    }

    static let fields: Set<String> = ["action", "coordinate", "start_coordinate", "region", "modifiers", "scroll_direction", "scroll_amount", "text", "repeat", "duration", "display", "target"]

    static func integer(_ value: Any?) -> Int? {
        if let number = value as? Int { return number }
        if let number = value as? Double, number.rounded() == number, abs(number) < 1e9 { return Int(number) }
        if let number = value as? NSNumber { return number.intValue }
        return nil
    }

    static func decimal(_ value: Any?) -> Double? {
        if let number = value as? Double { return number }
        if let number = value as? Int { return Double(number) }
        if let number = value as? NSNumber { return number.doubleValue }
        return nil
    }

    static func one(_ object: [String: Any], number: Int, targets: Bool, plan: Bool) throws -> ComputerAction {
        func fail(_ text: String) -> MasonError { MasonError("Action \(number): \(text)") }
        if let key = Set(object.keys).subtracting(fields).sorted().first { throw fail("there is no field \(key).") }
        guard let name = object["action"] as? String else { throw fail("action is missing.") }
        guard ComputerTools.actions.contains(name) else { throw fail("\(name) is not an action. Use one of: " + ComputerTools.actions.joined(separator: ", ") + ".") }
        if plan, !ComputerTools.planActions.contains(name) { throw fail(AccessLevel.needsChanges("Using apps") + " At Plan, computer can only take screenshots, zoom and read the pointer position.") }
        func point(_ key: String) throws -> [Int]? {
            guard let raw = object[key] else { return nil }
            guard let list = raw as? [Any], list.count == 2, let x = integer(list[0]), let y = integer(list[1]) else { throw fail("\(key) is [x, y] in whole pixels.") }
            return [x, y]
        }
        var action = ComputerAction(action: name)
        action.coordinate = try point("coordinate")
        action.startCoordinate = try point("start_coordinate")
        if let raw = object["region"] {
            guard let list = raw as? [Any], list.count == 4 else { throw fail("region is [x0, y0, x1, y1].") }
            let values = list.compactMap(integer)
            guard values.count == 4 else { throw fail("region is [x0, y0, x1, y1] in whole pixels.") }
            guard values[2] > values[0], values[3] > values[1] else { throw fail("region's second corner must be below and right of its first.") }
            action.region = values
        }
        if let raw = object["modifiers"] {
            guard let text = raw as? String else { throw fail("modifiers is text such as \"shift+alt\".") }
            let words = text.lowercased().split(separator: "+").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
            if let bad = words.first(where: { KeyChord.modifier($0) == nil }) { throw fail("\(bad) is not a modifier; use ctrl, shift, alt or cmd.") }
            action.modifiers = text
        }
        if let raw = object["scroll_direction"] {
            guard let text = raw as? String, ["up", "down", "left", "right"].contains(text) else { throw fail("scroll_direction is up, down, left or right.") }
            action.scrollDirection = text
        }
        if let raw = object["scroll_amount"] {
            guard let amount = integer(raw), (1...20).contains(amount) else { throw fail("scroll_amount is 1 to 20.") }
            action.scrollAmount = amount
        }
        if let raw = object["text"] {
            guard let text = raw as? String else { throw fail("text must be a string.") }
            action.text = text
        }
        if let raw = object["repeat"] {
            guard let count = integer(raw), (1...100).contains(count) else { throw fail("repeat is 1 to 100.") }
            action.repeatCount = count
        }
        if let raw = object["duration"] {
            guard let seconds = decimal(raw), seconds >= 0, seconds <= 10 else { throw fail("duration is 0 to 10 seconds.") }
            action.duration = seconds
        }
        if let raw = object["display"] {
            guard let display = integer(raw), display >= 1 else { throw fail("display is a number from 1.") }
            action.display = display
        }
        if let raw = object["target"] {
            guard let text = raw as? String, !text.trimmingCharacters(in: .whitespaces).isEmpty, text.count <= 300 else { throw fail("target is a short description such as \"the Save button\".") }
            guard targets else { throw fail("target is only for models that do not read images; give a coordinate from the screenshot.") }
            action.target = text
        }
        // What each action needs.
        let needsPoint: Set<String> = ["left_click", "right_click", "middle_click", "double_click", "triple_click", "mouse_move", "scroll"]
        if needsPoint.contains(name), action.coordinate == nil, action.target == nil { throw fail("\(name) needs a coordinate [x, y].") }
        if name == "left_click_drag", action.coordinate == nil || action.startCoordinate == nil { throw fail("left_click_drag needs start_coordinate and coordinate.") }
        if name == "zoom", action.region == nil { throw fail("zoom needs a region [x0, y0, x1, y1].") }
        if name == "scroll", action.scrollDirection == nil { throw fail("scroll needs a scroll_direction.") }
        if name == "type" {
            guard let text = action.text, !text.isEmpty else { throw fail("type needs text.") }
            guard text.count <= typeLimit else { throw fail("type takes up to 4,000 characters.") }
        }
        if name == "key" || name == "hold_key" {
            guard let text = action.text, !text.isEmpty else { throw fail("\(name) needs text such as \"ctrl+s\" or \"Return\".") }
            do { _ = try KeyChord.parse(text) } catch { throw fail("\(error)") }
        }
        if name == "hold_key", action.duration == nil { throw fail("hold_key needs a duration of up to 10 seconds.") }
        if name == "wait", action.duration == nil { action.duration = 1 }
        if name == "switch_display", action.display == nil { throw fail("switch_display needs a display number.") }
        if name == "write_clipboard", action.text == nil { throw fail("write_clipboard needs text.") }
        if name == "write_clipboard", (action.text ?? "").count > typeLimit { throw fail("write_clipboard takes up to 4,000 characters.") }
        return action
    }
}

// MARK: keys

/// A key or chord: "ctrl+s", "Return", "cmd+shift+t". Key names are the same on every platform.
public struct KeyChord: Equatable {
    public enum Modifier: String, CaseIterable, Equatable, Sendable { case ctrl, shift, alt, cmd }
    public var modifiers: [Modifier]
    /// The key's canonical name: "s", "Return", "F5", "Up".
    public var key: String

    public static func modifier(_ word: String) -> Modifier? {
        switch word.lowercased() {
        case "ctrl", "control": return .ctrl
        case "shift": return .shift
        case "alt", "option", "opt": return .alt
        // On macOS cmd is Command and super means it too.
        case "cmd", "command", "super", "meta", "win", "windows": return .cmd
        default: return nil
        }
    }

    /// Named keys, by lower-case alias, to their canonical names.
    static let named: [String: String] = {
        var names: [String: String] = [
            "return": "Return", "enter": "Return", "tab": "Tab", "escape": "Escape", "esc": "Escape", "space": "space", "backspace": "BackSpace",
            "delete": "Delete", "del": "Delete", "home": "Home", "end": "End", "page_up": "Page_Up", "pageup": "Page_Up", "prior": "Page_Up",
            "page_down": "Page_Down", "pagedown": "Page_Down", "next": "Page_Down", "up": "Up", "down": "Down", "left": "Left", "right": "Right",
            "arrowup": "Up", "arrowdown": "Down", "arrowleft": "Left", "arrowright": "Right", "kp_enter": "KP_Enter", "insert": "Insert",
            "minus": "-", "plus": "=", "equal": "=", "comma": ",", "period": ".", "slash": "/", "backslash": "\\", "semicolon": ";",
            "apostrophe": "'", "grave": "`", "bracketleft": "[", "bracketright": "]",
        ]
        for number in 1...20 { names["f\(number)"] = "F\(number)" }
        return names
    }()

    public static func parse(_ text: String) throws -> KeyChord {
        let trimmed = text.trimmingCharacters(in: .whitespaces)
        // "ctrl++" is ctrl and plus; split keeps a trailing "+" as the key.
        var parts = trimmed.split(separator: "+", omittingEmptySubsequences: true).map { String($0).trimmingCharacters(in: .whitespaces) }
        if trimmed.hasSuffix("+"), trimmed.count > 1 { parts.append("+") }
        guard let last = parts.last, !last.isEmpty else { throw MasonError("No key was named.") }
        var modifiers: [Modifier] = []
        for word in parts.dropLast() {
            guard let found = modifier(word) else { throw MasonError("\(word) is not a modifier; use ctrl, shift, alt or cmd.") }
            if !modifiers.contains(found) { modifiers.append(found) }
        }
        // A chord of modifiers alone ("shift") presses that modifier.
        if parts.count == 1, let alone = modifier(last) { return KeyChord(modifiers: [], key: alone.rawValue) }
        if let name = named[last.lowercased()] { return KeyChord(modifiers: modifiers, key: name) }
        if last.count == 1 { return KeyChord(modifiers: modifiers, key: last.lowercased()) }
        throw MasonError("\(last) is not a key name. Use names such as Return, Tab, Escape, BackSpace, Delete, Up, F5, or one character.")
    }

    /// "Ctrl+S", "Cmd+Shift+T", "Return".
    public var shown: String {
        let names: [Modifier: String] = [.ctrl: "Ctrl", .shift: "Shift", .alt: "Alt", .cmd: "Cmd"]
        let key = self.key.count == 1 ? self.key.uppercased() : self.key
        return (modifiers.map { names[$0]! } + [key]).joined(separator: "+")
    }
}

/// macOS virtual key codes (ANSI layout), kept here so the table is tested on every computer.
public enum MacKeys {
    public static let codes: [String: UInt16] = [
        "a": 0, "s": 1, "d": 2, "f": 3, "h": 4, "g": 5, "z": 6, "x": 7, "c": 8, "v": 9, "b": 11, "q": 12, "w": 13, "e": 14, "r": 15, "y": 16, "t": 17,
        "1": 18, "2": 19, "3": 20, "4": 21, "6": 22, "5": 23, "=": 24, "9": 25, "7": 26, "-": 27, "8": 28, "0": 29, "]": 30, "o": 31, "u": 32, "[": 33,
        "i": 34, "p": 35, "Return": 36, "l": 37, "j": 38, "'": 39, "k": 40, ";": 41, "\\": 42, ",": 43, "/": 44, "n": 45, "m": 46, ".": 47,
        "Tab": 48, "space": 49, " ": 49, "`": 50, "BackSpace": 51, "Escape": 53, "KP_Enter": 76, "Delete": 117, "Home": 115, "End": 119,
        "Page_Up": 116, "Page_Down": 121, "Insert": 114, "Left": 123, "Right": 124, "Down": 125, "Up": 126,
        "F1": 122, "F2": 120, "F3": 99, "F4": 118, "F5": 96, "F6": 97, "F7": 98, "F8": 100, "F9": 101, "F10": 109, "F11": 103, "F12": 111,
        "F13": 105, "F14": 107, "F15": 113, "F16": 106, "F17": 64, "F18": 79, "F19": 80, "F20": 90,
        // Modifiers pressed alone.
        "cmd": 55, "shift": 56, "alt": 58, "ctrl": 59,
    ]
    /// The code of a canonical key name, or nil for a character with no key of its own (typed as text instead).
    public static func code(_ key: String) -> UInt16? { codes[key] ?? codes[key.lowercased()] }
}

// MARK: the picture and its mapping to the screen (§3, §11.5)

/// A display as the operating system numbers it: its place in points (global, top-left origin) and its pixels.
public struct ComputerDisplay: Equatable {
    public var id: UInt32
    /// 1-based, in the order the system lists displays.
    public var number: Int
    public var x: Double, y: Double, width: Double, height: Double
    public var pixelWidth: Int, pixelHeight: Int
    public init(id: UInt32, number: Int, x: Double, y: Double, width: Double, height: Double, pixelWidth: Int, pixelHeight: Int) {
        self.id = id; self.number = number; self.x = x; self.y = y; self.width = width; self.height = height; self.pixelWidth = pixelWidth; self.pixelHeight = pixelHeight
    }
}

/// How a screenshot relates to its display: the picture's size and the way back to screen points and pixels.
public struct ScreenFit: Equatable {
    public static let maxWidth = 1280, maxHeight = 800
    public var display: ComputerDisplay
    public var width: Int, height: Int

    /// Fits the display's physical pixels inside 1280×800, keeping its shape, never scaling up.
    public init(_ display: ComputerDisplay) {
        self.display = display
        let size = ScreenFit.fit(display.pixelWidth, display.pixelHeight)
        width = size.width; height = size.height
    }

    /// A size fitted inside 1280×800 keeping its shape; `up` lets a small size grow (zoom).
    public static func fit(_ width: Int, _ height: Int, up: Bool = false) -> (width: Int, height: Int) {
        guard width > 0, height > 0 else { return (1, 1) }
        var scale = min(Double(maxWidth) / Double(width), Double(maxHeight) / Double(height))
        if !up { scale = min(1, scale) }
        return (max(1, Int((Double(width) * scale).rounded())), max(1, Int((Double(height) * scale).rounded())))
    }

    public func inside(_ x: Int, _ y: Int) -> Bool { x >= 0 && y >= 0 && x < width && y < height }

    /// A screenshot pixel as a global screen point.
    public func toScreen(_ x: Int, _ y: Int) -> (x: Double, y: Double) {
        (display.x + (Double(x) + 0.5) * display.width / Double(width), display.y + (Double(y) + 0.5) * display.height / Double(height))
    }

    /// A global screen point as a screenshot pixel, or nil when it is off this display.
    public func fromScreen(_ x: Double, _ y: Double) -> (x: Int, y: Int)? {
        let px = Int(((x - display.x) * Double(width) / display.width).rounded(.down)), py = Int(((y - display.y) * Double(height) / display.height).rounded(.down))
        return inside(px, py) ? (px, py) : nil
    }

    /// A region of the screenshot in the display's physical pixels, for zoom.
    public func physical(_ region: [Int]) -> (x: Int, y: Int, width: Int, height: Int) {
        let sx = Double(display.pixelWidth) / Double(width), sy = Double(display.pixelHeight) / Double(height)
        let x0 = max(0, Int((Double(region[0]) * sx).rounded(.down))), y0 = max(0, Int((Double(region[1]) * sy).rounded(.down)))
        let x1 = min(display.pixelWidth, Int((Double(region[2]) * sx).rounded(.up))), y1 = min(display.pixelHeight, Int((Double(region[3]) * sy).rounded(.up)))
        return (x0, y0, max(1, x1 - x0), max(1, y1 - y0))
    }
}

/// A picture of the screen: a PNG for the model and its RGBA pixels for the patch check.
public struct ComputerShot: Equatable {
    public var width: Int, height: Int
    public var png: Data
    /// RGBA, row by row, `width * height * 4` bytes; empty where the platform could not read them.
    public var pixels: [UInt8]
    public init(width: Int, height: Int, png: Data, pixels: [UInt8]) { self.width = width; self.height = height; self.png = png; self.pixels = pixels }
}

public enum ComputerPatch {
    public static let size = 64
    /// The mean absolute difference, out of 255, over which a patch counts as changed.
    public static let threshold = 12.0

    /// The mean absolute difference of the RGB channels in the 64×64 patch centred on (x, y), out of 255.
    public static func difference(_ old: ComputerShot, _ new: ComputerShot, x: Int, y: Int) -> Double? {
        guard old.width == new.width, old.height == new.height, old.pixels.count == old.width * old.height * 4, new.pixels.count == old.pixels.count else { return nil }
        let half = size / 2
        let x0 = max(0, x - half), y0 = max(0, y - half), x1 = min(old.width, x + half), y1 = min(old.height, y + half)
        guard x1 > x0, y1 > y0 else { return nil }
        var total = 0, count = 0
        for row in y0..<y1 {
            var index = (row * old.width + x0) * 4
            for _ in x0..<x1 {
                total += abs(Int(old.pixels[index]) - Int(new.pixels[index])) + abs(Int(old.pixels[index + 1]) - Int(new.pixels[index + 1])) + abs(Int(old.pixels[index + 2]) - Int(new.pixels[index + 2]))
                count += 3
                index += 4
            }
        }
        return Double(total) / Double(count)
    }

    /// Whether the screen changed under (x, y) since the model's screenshot. Pixels that cannot be compared count as unchanged.
    public static func changed(_ old: ComputerShot, _ new: ComputerShot, x: Int, y: Int) -> Bool {
        (difference(old, new, x: x, y: y) ?? 0) > threshold
    }
}

// MARK: controls (app_find)

public struct ComputerControl: Equatable {
    public var id: String
    public var role: String
    public var name: String
    /// Never filled for a password field.
    public var value: String
    public var canPress: Bool
    public var canSet: Bool
    public var password: Bool
    /// The frame in global screen points.
    public var x: Double, y: Double, width: Double, height: Double
    public init(id: String, role: String, name: String, value: String = "", canPress: Bool = false, canSet: Bool = false, password: Bool = false,
                x: Double = 0, y: Double = 0, width: Double = 0, height: Double = 0) {
        self.id = id; self.role = role; self.name = name; self.value = password ? "" : value; self.canPress = canPress; self.canSet = canSet; self.password = password
        self.x = x; self.y = y; self.width = width; self.height = height
    }
}

public enum ComputerControls {
    public static let limit = 200

    /// Controls whose name, role or value holds the query (all of them without one).
    public static func matching(_ controls: [ComputerControl], query: String?) -> [ComputerControl] {
        guard let query = query?.trimmingCharacters(in: .whitespaces).lowercased(), !query.isEmpty else { return Array(controls.prefix(limit)) }
        return Array(controls.filter { $0.name.lowercased().contains(query) || $0.role.lowercased().contains(query) || $0.value.lowercased().contains(query) }.prefix(limit))
    }

    /// The result as the model reads it: id · role · name = value [press, set] at (x, y).
    public static func report(_ app: String, _ controls: [ComputerControl], fit: ScreenFit?) -> String {
        var lines = ["Controls of \(app) (id · kind · name · what it accepts · centre in screenshot pixels):"]
        for control in controls {
            var line = "  \(control.id) · \(control.role)" + (control.name.isEmpty ? "" : " · \(control.name)")
            if control.password { line += " (password)" } else if !control.value.isEmpty { line += " = \(control.value.prefix(120))" }
            let accepts = [control.canPress ? "press" : nil, control.canSet && !control.password ? "set" : nil].compactMap { $0 }
            if !accepts.isEmpty { line += "  [" + accepts.joined(separator: ", ") + "]" }
            if let fit, control.width > 0, control.height > 0, let centre = fit.fromScreen(control.x + control.width / 2, control.y + control.height / 2) {
                line += "  at (\(centre.x), \(centre.y))"
            }
            lines.append(line)
        }
        if controls.isEmpty { lines.append("  (no controls match)") }
        if controls.count >= limit { lines.append("  (only the first \(limit) are listed)") }
        return lines.joined(separator: "\n")
    }

    /// The control whose frame holds a screen point, smallest first, for the step line's name.
    public static func at(_ controls: [ComputerControl], x: Double, y: Double) -> ComputerControl? {
        controls.filter { $0.width > 0 && $0.height > 0 && x >= $0.x && y >= $0.y && x < $0.x + $0.width && y < $0.y + $0.height }
            .min { $0.width * $0.height < $1.width * $1.height }
    }
}

// MARK: session allowances (§4.1): in memory only

public enum ComputerAllow {
    private static let lock = NSLock()
    nonisolated(unsafe) private static var apps: [UUID: [String: ComputerAppRef]] = [:]
    nonisolated(unsafe) private static var clipboard = Set<UUID>()

    private static func locked<T>(_ work: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return work() }
    public static func allow(_ app: ComputerAppRef, session: UUID) { locked { apps[session, default: [:]][app.id.lowercased()] = app } }
    public static func allowed(_ id: String, session: UUID) -> Bool { locked { apps[session]?[id.lowercased()] != nil } }
    public static func apps(_ session: UUID) -> [ComputerAppRef] { locked { Array((apps[session] ?? [:]).values).sorted { $0.name < $1.name } } }
    public static func allowClipboard(_ session: UUID) { _ = locked { clipboard.insert(session) } }
    public static func clipboardAllowed(_ session: UUID) -> Bool { locked { clipboard.contains(session) } }
    public static func forget(_ nameOrId: String) {
        let key = nameOrId.lowercased()
        locked { for (session, list) in apps { apps[session] = list.filter { $0.key != key && $0.value.name.lowercased() != key } } }
    }
    public static func clear(_ session: UUID) { locked { apps[session] = nil; clipboard.remove(session) } }

    /// Whether the app may be used now: allowed for this session or always allowed, and not denied.
    public static func permits(_ id: String, session: UUID, settings: ComputerUseSettings) -> Bool {
        !settings.isDenied(id) && (allowed(id, session: session) || settings.isAlwaysAllowed(id))
    }
}

// MARK: one controller at a time (§4.5)

/// `computer-use.lock` in the settings folder: {pid, session}. A lock whose process is gone is free.
public enum ComputerLock {
    public struct Owner: Codable, Equatable { public var pid: Int32; public var session: String }

    public static func file(_ home: URL) -> URL { home.appendingPathComponent("computer-use.lock") }

    public static func owner(home: URL) -> Owner? {
        guard let data = try? Data(contentsOf: file(home)), let owner = try? JSONDecoder().decode(Owner.self, from: data) else { return nil }
        return alive(owner.pid) ? owner : nil
    }

    static func alive(_ pid: Int32) -> Bool {
        guard pid > 0 else { return false }
        return kill(pid, 0) == 0 || errno == EPERM
    }

    /// Takes the lock for a session when it is free or already the session's. Returns false when another holds it.
    public static func acquire(home: URL, session: UUID, force: Bool = false) -> Bool {
        let me = Owner(pid: getpid(), session: session.uuidString)
        if !force, let held = owner(home: home), held != me { return false }
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try? JSONEncoder().encode(me).write(to: file(home), options: .atomic)
        return true
    }

    /// Whether the session still holds the lock (another may have taken it with "Stop it and continue").
    public static func holds(home: URL, session: UUID) -> Bool { owner(home: home) == Owner(pid: getpid(), session: session.uuidString) }

    public static func release(home: URL, session: UUID) {
        guard holds(home: home, session: session) else { return }
        try? FileManager.default.removeItem(at: file(home))
    }
}

// MARK: results and step lines (§11.3, §11.4)

/// One action as the thread shows it: "Clicked Save", or a refusal with ✕. `shot` is a saved screenshot, when one was.
public struct ComputerStep: Codable, Equatable {
    public var line: String
    public var ok: Bool
    public var shot: String?
    public init(line: String, ok: Bool, shot: String? = nil) { self.line = line; self.ok = ok; self.shot = shot }
}

public enum ComputerReport {
    public enum Outcome: Equatable { case done, failed(String), notRun }

    /// "1. left_click (412, 300) in Paint: done".
    public static func line(_ number: Int, _ action: ComputerAction, app: String?, outcome: Outcome) -> String {
        let place = app.map { " in " + $0 } ?? ""
        switch outcome {
        case .done: return "\(number). \(action.described)\(place): done"
        case .failed(let why): return "\(number). \(action.described)\(place): failed — \(why)"
        case .notRun: return "\(number). \(action.described)\(place): not run (an earlier action failed)"
        }
    }

    /// "Screen 1280×800 (display 1 of 2). Front app: Paint."
    public static func footer(_ fit: ScreenFit, displays: Int, front: String?) -> String {
        "Screen \(fit.width)×\(fit.height) (display \(fit.display.number) of \(displays))." + (front.map { " Front app: \($0)." } ?? "")
    }

    static func clip(_ text: String, _ limit: Int) -> String {
        let flat = text.replacingOccurrences(of: "\n", with: "⏎")
        return flat.count > limit ? String(flat.prefix(limit)) + "…" : flat
    }

    /// The thread's words for an action that was done (§11.4). `control` names what a click landed on.
    public static func step(_ action: ComputerAction, app: String?, control: String?) -> String {
        let point = action.coordinate.map { "at (\($0[0]), \($0[1]))" } ?? action.target.map { "“\(clip($0, 40))”" } ?? ""
        let what = control.map { $0 } ?? point
        switch action.action {
        case "screenshot": return "Took a screenshot"
        case "zoom": return "Zoomed in"
        case "left_click": return "Clicked " + what
        case "right_click": return "Right-clicked " + what
        case "middle_click": return "Middle-clicked " + what
        case "double_click": return "Double-clicked " + what
        case "triple_click": return "Triple-clicked " + what
        case "left_click_drag": return "Dragged on " + (app ?? "the screen")
        case "mouse_move": return "Moved the pointer " + point
        case "left_mouse_down": return "Pressed the mouse button"
        case "left_mouse_up": return "Released the mouse button"
        case "scroll": return "Scrolled " + (action.scrollDirection ?? "")
        case "type": return "Typed " + clip(action.text ?? "", 40)
        case "key":
            let shown = (try? KeyChord.parse(action.text ?? ""))?.shown ?? (action.text ?? "")
            return "Pressed " + shown + ((action.repeatCount ?? 1) > 1 ? " ×\(action.repeatCount!)" : "")
        case "hold_key": return "Held " + ((try? KeyChord.parse(action.text ?? ""))?.shown ?? "") + " for \(seconds(action.duration ?? 0)) s"
        case "wait": return "Waited \(seconds(action.duration ?? 0)) s"
        case "cursor_position": return "Read the pointer position"
        case "switch_display": return "Switched to display \(action.display ?? 1)"
        case "read_clipboard": return "Read the clipboard"
        case "write_clipboard": return "Wrote to the clipboard"
        default: return action.action
        }
    }

    static func seconds(_ value: Double) -> String { value == value.rounded() ? String(Int(value)) : String(format: "%.1f", value) }

    /// A refusal as a step line.
    public static func refused(_ why: String) -> String { "✕ " + why }
}

// MARK: who looks at the screenshot for a model that does not read images (§1, C13)

/// The Visual verifier role, asked about a screenshot with a JSON-schema answer.
public protocol ComputerSeer {
    /// What the screen shows, for a coding model that does not read images.
    func describe(_ shot: ComputerShot) async throws -> String
    /// The point of a described thing ("the blue Apply button") in screenshot pixels, or nil when it is not there.
    func locate(_ target: String, in shot: ComputerShot) async throws -> (x: Int, y: Int)?
}

/// The visual model from /roles, over the OpenAI-compatible API, answering in a JSON schema (`response_format`).
public struct VisualRoleSeer: ComputerSeer {
    public let endpoint: ModelEndpoint
    public init(_ endpoint: ModelEndpoint) { self.endpoint = endpoint }

    static let describeSchema: [String: Any] = ["type": "object", "properties": ["description": ["type": "string"]], "required": ["description"], "additionalProperties": false]
    static let locateSchema: [String: Any] = ["type": "object", "properties": ["found": ["type": "boolean"], "x": ["type": "integer"], "y": ["type": "integer"]],
                                              "required": ["found", "x", "y"], "additionalProperties": false]

    func ask(_ prompt: String, shot: ComputerShot, schema: [String: Any], name: String) async throws -> [String: Any] {
        var request = URLRequest(url: try ModelEndpoint.validated(endpoint.url).appendingPathComponent("v1/chat/completions"))
        request.httpMethod = "POST"
        request.timeoutInterval = 300
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if let bearer = endpoint.bearer(for: request.url) { request.setValue(bearer, forHTTPHeaderField: "Authorization") }
        let content: [[String: Any]] = [["type": "text", "text": prompt], ["type": "image_url", "image_url": ["url": "data:image/png;base64," + shot.png.base64EncodedString()]]]
        let body: [String: Any] = ["model": endpoint.model, "stream": false, "max_tokens": 700, "messages": [["role": "user", "content": content]],
                                   "response_format": ["type": "json_schema", "json_schema": ["name": name, "strict": true, "schema": schema]]]
        request.httpBody = try JSONSerialization.data(withJSONObject: body)
        let data: Data
        do { data = try await Net.data(request) } catch { throw MasonError("The visual model could not look at the screen: \(error)") }
        let answer = ((try? JSONSerialization.jsonObject(with: data)) as? [String: Any])?["choices"] as? [[String: Any]]
        guard let text = (answer?.first?["message"] as? [String: Any])?["content"] as? String,
              let object = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [String: Any] else {
            throw MasonError("The visual model did not answer in the form asked for.")
        }
        return object
    }

    public func describe(_ shot: ComputerShot) async throws -> String {
        let prompt = "This is a screenshot, \(shot.width) by \(shot.height) pixels, (0, 0) at the top left. Describe what is on screen for someone who cannot see it: the apps and windows, their titles, the controls and text that matter, and where they are in pixels."
        let object = try await ask(prompt, shot: shot, schema: Self.describeSchema, name: "screen")
        return String((object["description"] as? String ?? "").prefix(4000))
    }

    public func locate(_ target: String, in shot: ComputerShot) async throws -> (x: Int, y: Int)? {
        let prompt = "This is a screenshot, \(shot.width) by \(shot.height) pixels, (0, 0) at the top left. Where is this: \(target)? Answer with its centre in pixels, or found false when it is not on screen."
        let object = try await ask(prompt, shot: shot, schema: Self.locateSchema, name: "point")
        guard object["found"] as? Bool == true, let x = ComputerActions.integer(object["x"]), let y = ComputerActions.integer(object["y"]) else { return nil }
        return (x, y)
    }
}

// MARK: what the platform does (macOS: Desktop.swift)

/// One pointer or keyboard input, in global screen points.
public enum ComputerInput: Equatable {
    case move(x: Double, y: Double)
    /// button: "left", "right" or "middle"; count 1 to 3.
    case click(x: Double, y: Double, button: String, count: Int, modifiers: [KeyChord.Modifier])
    case down(x: Double, y: Double)
    case up(x: Double, y: Double)
    case drag(fromX: Double, fromY: Double, toX: Double, toY: Double)
    /// dx and dy in wheel notches; up and left are positive.
    case scroll(x: Double, y: Double, dx: Int, dy: Int)
    case key(KeyChord, repeatCount: Int)
    case hold(KeyChord, seconds: Double)
    case type(String)
}

public protocol ComputerDesktop: AnyObject {
    /// Why apps cannot be used right now (a missing permission), or nil.
    func unavailable() -> String?
    /// The displays, numbered as the system numbers them.
    func displays() -> [ComputerDisplay]
    /// The display's physical pixels with only the allowed apps' windows (and never Mason's), fitted to `fit`'s size;
    /// with a region, that part of the display at physical pixels, fitted inside 1280×800.
    func capture(_ fit: ScreenFit, apps: Set<String>, region: (x: Int, y: Int, width: Int, height: Int)?) async throws -> ComputerShot
    /// An app by the name the user or the model gave, running or installed.
    func app(named: String) -> ComputerApp?
    /// The running apps that have windows, Mason left out.
    func runningApps() -> [ComputerApp]
    /// The app whose window is under a screen point, and whether the point is on a menu.
    func app(atX x: Double, y: Double) -> (app: ComputerApp, menu: Bool)?
    /// The app with keyboard focus.
    func frontApp() -> ComputerApp?
    /// Whether the focused control is a password field.
    func focusIsPassword() -> Bool
    func perform(_ input: ComputerInput) async throws
    /// The pointer, in global screen points.
    func cursor() -> (x: Double, y: Double)
    func readClipboard() -> String?
    func writeClipboard(_ text: String)
    /// Hides the apps that are not allowed; returns what was hidden, to show again later.
    func hideApps(except ids: Set<String>) -> [Int32]
    func showApps(_ pids: [Int32])
    /// Starts an allowed app that is not running.
    func launch(_ app: ComputerApp) async throws
    /// The controls of the app's front window, with frames. Ids are valid until the next call.
    func controls(_ app: ComputerApp) throws -> [ComputerControl]
    /// Presses ("press") or sets ("set") a control from the latest controls.
    func act(_ id: String, operation: String, value: String) throws
    /// Calls `pressed` when Esc is pressed anywhere, until the returned stop is called.
    func watchEscape(_ pressed: @escaping () -> Void) -> () -> Void
}

/// The computer's own implementation, or nil where this build has none.
public enum ComputerSystem {
    public static let shared: ComputerDesktop? = {
        #if os(macOS)
        return MacDesktop()
        #else
        return nil
        #endif
    }()
}

// MARK: /computer (board D)

public enum ComputerCommand {
    public static let usage = """
        /computer              Computer use on or off, and the always-allowed and denied apps
        /computer on|off       Let Mason use apps on this computer, or stop it
        /computer forget NAME  Take an app off Always-allowed and Denied apps
        /computer deny NAME    Never ask about an app again
        """

    /// What followed "/computer".
    public static func run(_ rest: String, home: URL = DataHome.url, session: UUID? = nil, desktop: ComputerDesktop? = ComputerSystem.shared) throws -> String {
        let words = rest.trimmingCharacters(in: .whitespaces).split(separator: " ", maxSplits: 1).map(String.init)
        let verb = words.first?.lowercased() ?? ""
        let name = words.count > 1 ? words[1].trimmingCharacters(in: .whitespaces) : ""
        switch verb {
        case "":
            let settings = ComputerUseSettings.load(home: home)
            var lines = ["Computer use: " + (settings.enabled ? "on" : "off"),
                         "Always allowed: " + (settings.alwaysAllowed.isEmpty ? "none" : settings.alwaysAllowed.map(\.name).joined(separator: ", ")),
                         "Denied: " + (settings.denied.isEmpty ? "none" : settings.denied.map(\.name).joined(separator: ", "))]
            if let session, !ComputerAllow.apps(session).isEmpty { lines.append("Allowed this session: " + ComputerAllow.apps(session).map(\.name).joined(separator: ", ")) }
            if settings.enabled, let problem = desktop?.unavailable() { lines.append(problem) }
            return lines.joined(separator: "\n")
        case "on", "off":
            try ComputerUseSettings.update(home: home) { $0.enabled = verb == "on" }
            return "Computer use: \(verb)" + (verb == "on" ? (desktop?.unavailable().map { "\n" + $0 } ?? "") : "")
        case "forget":
            guard !name.isEmpty else { throw MasonError("Use /computer forget NAME.") }
            var removed = false
            try ComputerUseSettings.update(home: home) { removed = $0.forget(name) }
            ComputerAllow.forget(name)
            return removed ? "Forgot \(name)." : "\(name) is not in Always-allowed or Denied apps."
        case "deny":
            guard !name.isEmpty else { throw MasonError("Use /computer deny NAME.") }
            let ref = desktop?.app(named: name)?.ref ?? ComputerAppRef(id: name, name: name)
            try ComputerUseSettings.update(home: home) { $0.deny(ref) }
            ComputerAllow.forget(ref.id)
            return "\(ref.name) is in Denied apps. Mason never asks for it."
        default:
            return usage
        }
    }
}
