import Foundation
#if os(macOS)
import AppKit
import ApplicationServices
import ScreenCaptureKit
import UniformTypeIdentifiers
import ImageIO

// Computer use on macOS (docs/design/computer-use.md §5): ScreenCaptureKit takes the display at its backing scale with
// only the allowed apps' windows (Mason's own are never included), CGEvent posts real pointer and keyboard input, and
// the Accessibility interface (AX) lists controls with their frames. Kinds of app come from what LaunchServices
// records: the http/https handlers are browsers, the apps that open Unix executables are terminals, and
// LSApplicationCategoryType developer-tools is click only.

final class MacDesktop: ComputerDesktop {
    /// Marks the events Mason posts, so its own Escape key presses do not stop the run.
    static let mark: Int64 = 0x4D41534F4E
    private var elements: [String: AXUIElement] = [:]

    func unavailable() -> String? {
        if !AXIsProcessTrusted() {
            return "Mason needs the Accessibility permission to use apps. Allow it in System Settings → Privacy & Security → Accessibility (Settings › Computer use has a button), then try again."
        }
        if !CGPreflightScreenCaptureAccess() {
            return "Mason needs the Screen Recording permission to see the screen. Allow it in System Settings → Privacy & Security → Screen Recording (Settings › Computer use has a button), then try again."
        }
        return nil
    }

    // MARK: displays and pictures

    func displays() -> [ComputerDisplay] {
        var count: UInt32 = 0
        guard CGGetActiveDisplayList(0, nil, &count) == .success, count > 0 else { return [] }
        var ids = [CGDirectDisplayID](repeating: 0, count: Int(count))
        guard CGGetActiveDisplayList(count, &ids, &count) == .success else { return [] }
        return ids.prefix(Int(count)).enumerated().map { index, id in
            let bounds = CGDisplayBounds(id)
            let mode = CGDisplayCopyDisplayMode(id)
            let pixelWidth = mode?.pixelWidth ?? Int(bounds.width), pixelHeight = mode?.pixelHeight ?? Int(bounds.height)
            return ComputerDisplay(id: id, number: index + 1, x: bounds.minX, y: bounds.minY, width: bounds.width, height: bounds.height, pixelWidth: pixelWidth, pixelHeight: pixelHeight)
        }
    }

    func capture(_ fit: ScreenFit, apps: Set<String>, region: (x: Int, y: Int, width: Int, height: Int)?) async throws -> ComputerShot {
        let content: SCShareableContent
        do { content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true) }
        catch { throw MasonError("Mason needs the Screen Recording permission to see the screen. Allow it in System Settings → Privacy & Security → Screen Recording, then try again.") }
        guard let display = content.displays.first(where: { $0.displayID == fit.display.id }) else { throw MasonError("Display \(fit.display.number) is no longer connected. Take a new screenshot.") }
        let wanted = Set(apps.map { $0.lowercased() })
        let me = ProcessInfo.processInfo.processIdentifier
        // Only the allowed apps show; Mason's windows (and the strip) never do.
        let included = content.applications.filter { $0.processID != me && wanted.contains($0.bundleIdentifier.lowercased()) }
        let filter = SCContentFilter(display: display, including: included, exceptingWindows: [])
        let configuration = SCStreamConfiguration()
        configuration.width = fit.display.pixelWidth
        configuration.height = fit.display.pixelHeight
        configuration.showsCursor = false
        let image = try await SCScreenshotManager.captureImage(contentFilter: filter, configuration: configuration)
        var source = image
        var size = (width: fit.width, height: fit.height)
        if let region {
            let scaleX = Double(image.width) / Double(fit.display.pixelWidth), scaleY = Double(image.height) / Double(fit.display.pixelHeight)
            let rect = CGRect(x: Double(region.x) * scaleX, y: Double(region.y) * scaleY, width: Double(region.width) * scaleX, height: Double(region.height) * scaleY)
            guard let cropped = image.cropping(to: rect) else { throw MasonError("That part of the screen could not be cut out.") }
            source = cropped
            size = ScreenFit.fit(cropped.width, cropped.height, up: true)
        }
        guard let shot = MacDesktop.render(source, width: size.width, height: size.height) else { throw MasonError("The screenshot could not be made.") }
        return shot
    }

    /// Draws a picture at a size into RGBA pixels and a PNG.
    static func render(_ image: CGImage, width: Int, height: Int) -> ComputerShot? {
        var pixels = [UInt8](repeating: 0, count: width * height * 4)
        let space = CGColorSpaceCreateDeviceRGB()
        let made: CGImage? = pixels.withUnsafeMutableBytes { buffer in
            guard let context = CGContext(data: buffer.baseAddress, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4, space: space,
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
            context.interpolationQuality = .high
            context.draw(image, in: CGRect(x: 0, y: 0, width: width, height: height))
            return context.makeImage()
        }
        guard let made else { return nil }
        let data = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(data as CFMutableData, UTType.png.identifier as CFString, 1, nil) else { return nil }
        CGImageDestinationAddImage(destination, made, nil)
        guard CGImageDestinationFinalize(destination) else { return nil }
        return ComputerShot(width: width, height: height, png: data as Data, pixels: pixels)
    }

    // MARK: apps and their kinds

    private lazy var browsers: Set<URL> = {
        var found = Set<URL>()
        for scheme in ["https://example.com", "http://example.com"] {
            guard let url = URL(string: scheme) else { continue }
            for app in NSWorkspace.shared.urlsForApplications(toOpen: url) { found.insert(app.standardizedFileURL) }
        }
        return found
    }()
    private lazy var terminals: Set<URL> = Set(NSWorkspace.shared.urlsForApplications(toOpen: UTType.unixExecutable).map(\.standardizedFileURL))
    private lazy var folderHandler: URL? = NSWorkspace.shared.urlForApplication(toOpen: URL(fileURLWithPath: NSHomeDirectory(), isDirectory: true))?.standardizedFileURL
    private lazy var settingsHandler: URL? = URL(string: "x-apple.systempreferences:").flatMap { NSWorkspace.shared.urlForApplication(toOpen: $0) }?.standardizedFileURL

    /// The user that runs a process: the authorisation dialog and other root processes are not Mason's to use.
    static func owner(of pid: pid_t) -> uid_t? {
        var info = kinfo_proc()
        var size = MemoryLayout<kinfo_proc>.stride
        var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, pid]
        guard sysctl(&mib, 4, &info, &size, nil, 0) == 0, size > 0 else { return nil }
        return info.kp_eproc.e_ucred.cr_uid
    }

    func describe(bundle url: URL?, id: String, name: String, pid: pid_t) -> ComputerApp {
        let standard = url?.standardizedFileURL
        let category = url.flatMap { Bundle(url: $0)?.object(forInfoDictionaryKey: "LSApplicationCategoryType") as? String }
        let me = ProcessInfo.processInfo.processIdentifier
        let mason = pid == me || (Bundle.main.bundleIdentifier.map { $0.lowercased() == id.lowercased() } ?? false)
        let elevated = pid > 0 && (MacDesktop.owner(of: pid).map { $0 != getuid() } ?? false)
        return ComputerApp(id: id, name: name, pid: pid, category: category, browser: standard.map { browsers.contains($0) } ?? false,
                           fileManager: standard != nil && standard == folderHandler, systemSettings: standard != nil && standard == settingsHandler,
                           terminal: standard.map { terminals.contains($0) } ?? false, mason: mason, elevated: elevated)
    }

    func describe(_ app: NSRunningApplication) -> ComputerApp {
        describe(bundle: app.bundleURL, id: app.bundleIdentifier ?? app.executableURL?.path ?? "pid-\(app.processIdentifier)",
                 name: app.localizedName ?? app.bundleURL?.deletingPathExtension().lastPathComponent ?? "App", pid: app.processIdentifier)
    }

    func runningApps() -> [ComputerApp] {
        let me = ProcessInfo.processInfo.processIdentifier
        return NSWorkspace.shared.runningApplications.filter { $0.activationPolicy == .regular && $0.processIdentifier != me }.map { describe($0) }
    }

    func app(named name: String) -> ComputerApp? {
        let key = name.trimmingCharacters(in: .whitespaces).lowercased()
        let running = NSWorkspace.shared.runningApplications.filter { $0.activationPolicy != .prohibited }
        if let found = running.first(where: { $0.bundleIdentifier?.lowercased() == key || $0.localizedName?.lowercased() == key }) { return describe(found) }
        // Installed but not running: by bundle identifier, else by name in the usual application folders.
        var url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: name)
        if url == nil {
            let folders = ["/Applications", "/System/Applications", "/System/Applications/Utilities", "/Applications/Utilities", NSHomeDirectory() + "/Applications"]
            url = folders.map { URL(fileURLWithPath: $0).appendingPathComponent(name.hasSuffix(".app") ? name : name + ".app") }.first { FileManager.default.fileExists(atPath: $0.path) }
        }
        guard let url, let bundle = Bundle(url: url) else { return nil }
        let shown = (bundle.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String) ?? (bundle.object(forInfoDictionaryKey: "CFBundleName") as? String) ?? url.deletingPathExtension().lastPathComponent
        return describe(bundle: url, id: bundle.bundleIdentifier ?? url.path, name: shown, pid: 0)
    }

    func app(atX x: Double, y: Double) -> (app: ComputerApp, menu: Bool)? {
        let point = CGPoint(x: x, y: y)
        let windows = CGWindowListCopyWindowInfo([.optionOnScreenOnly], kCGNullWindowID) as? [[String: Any]] ?? []
        let menuLevels: Set<Int> = [Int(CGWindowLevelForKey(.mainMenuWindow)), Int(CGWindowLevelForKey(.statusWindow)), Int(CGWindowLevelForKey(.popUpMenuWindow))]
        let me = ProcessInfo.processInfo.processIdentifier
        // Front to back: the first visible window under the point.
        for window in windows {
            guard let boundsInfo = window[kCGWindowBounds as String] as? NSDictionary, let bounds = CGRect(dictionaryRepresentation: boundsInfo as CFDictionary), bounds.contains(point) else { continue }
            let alpha = (window[kCGWindowAlpha as String] as? NSNumber)?.doubleValue ?? 1
            let layer = (window[kCGWindowLayer as String] as? NSNumber)?.intValue ?? 0
            guard alpha > 0.01, layer < 1000 else { continue }
            let pid = (window[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value ?? 0
            let menu = menuLevels.contains(layer)
            let running = NSRunningApplication(processIdentifier: pid)
            if let running, running.activationPolicy == .regular || pid == me { return (describe(running), menu) }
            // The menu bar and other system-drawn windows act for the app in front.
            if menu, let front = NSWorkspace.shared.frontmostApplication { return (describe(front), true) }
            if let running { return (describe(running), menu) }
        }
        return nil
    }

    /// The app that gets the keys. Accessibility answers for this very moment; the workspace hears of a change only while
    /// the main run loop is running, which it may not be in a terminal.
    func frontApp() -> ComputerApp? {
        var pid: pid_t = 0
        if let focused = element(AXUIElementCreateSystemWide(), kAXFocusedApplicationAttribute), AXUIElementGetPid(focused, &pid) == .success,
           let app = NSRunningApplication(processIdentifier: pid) { return describe(app) }
        return NSWorkspace.shared.frontmostApplication.map { describe($0) }
    }

    private func attribute(_ element: AXUIElement, _ name: String) -> AnyObject? {
        var value: AnyObject?
        return AXUIElementCopyAttributeValue(element, name as CFString, &value) == .success ? value : nil
    }

    private func element(_ element: AXUIElement, _ name: String) -> AXUIElement? {
        guard let value = attribute(element, name), CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return (value as! AXUIElement)
    }

    private func text(_ element: AXUIElement, _ name: String) -> String {
        switch attribute(element, name) {
        case let string as String: return string
        case let number as NSNumber: return number.stringValue
        default: return ""
        }
    }

    private func secure(_ element: AXUIElement) -> Bool {
        text(element, kAXSubroleAttribute) == "AXSecureTextField" || text(element, kAXRoleAttribute) == "AXSecureTextField"
    }

    func focusIsPassword() -> Bool {
        guard let focused = element(AXUIElementCreateSystemWide(), kAXFocusedUIElementAttribute) else { return false }
        return secure(focused)
    }

    // MARK: input

    func perform(_ input: ComputerInput) async throws {
        switch input {
        case let .move(x, y): try post(mouse: .mouseMoved, at: CGPoint(x: x, y: y), button: .left)
        case let .click(x, y, button, count, modifiers):
            let point = CGPoint(x: x, y: y)
            let flags = MacDesktop.flags(modifiers)
            try post(mouse: .mouseMoved, at: point, button: .left)
            let down: CGEventType, up: CGEventType, which: CGMouseButton
            switch button {
            case "right": down = .rightMouseDown; up = .rightMouseUp; which = .right
            case "middle": down = .otherMouseDown; up = .otherMouseUp; which = .center
            default: down = .leftMouseDown; up = .leftMouseUp; which = .left
            }
            for click in 1...max(1, min(3, count)) {
                try post(mouse: down, at: point, button: which, flags: flags, clicks: click)
                try post(mouse: up, at: point, button: which, flags: flags, clicks: click)
                try? await Task.sleep(nanoseconds: 30_000_000)
            }
        case let .down(x, y): try post(mouse: .leftMouseDown, at: CGPoint(x: x, y: y), button: .left)
        case let .up(x, y): try post(mouse: .leftMouseUp, at: CGPoint(x: x, y: y), button: .left)
        case let .drag(fromX, fromY, toX, toY):
            try post(mouse: .mouseMoved, at: CGPoint(x: fromX, y: fromY), button: .left)
            try post(mouse: .leftMouseDown, at: CGPoint(x: fromX, y: fromY), button: .left)
            for step in 1...12 {
                let t = Double(step) / 12
                try post(mouse: .leftMouseDragged, at: CGPoint(x: fromX + (toX - fromX) * t, y: fromY + (toY - fromY) * t), button: .left)
                try? await Task.sleep(nanoseconds: 16_000_000)
            }
            try post(mouse: .leftMouseUp, at: CGPoint(x: toX, y: toY), button: .left)
        case let .scroll(x, y, dx, dy):
            try post(mouse: .mouseMoved, at: CGPoint(x: x, y: y), button: .left)
            // One event a notch, as a mouse wheel sends them.
            for _ in 0..<max(abs(dx), abs(dy)) {
                guard let event = CGEvent(scrollWheelEvent2Source: nil, units: .line, wheelCount: 2, wheel1: Int32(dy.signum()), wheel2: Int32(dx.signum()), wheel3: 0) else {
                    throw MasonError("The scroll could not be made.")
                }
                event.setIntegerValueField(.eventSourceUserData, value: MacDesktop.mark)
                event.post(tap: .cghidEventTap)
                try? await Task.sleep(nanoseconds: 20_000_000)
            }
        case let .key(chord, repeatCount):
            for _ in 0..<max(1, repeatCount) {
                try press(chord, down: true)
                try press(chord, down: false)
                try? await Task.sleep(nanoseconds: 20_000_000)
            }
        case let .press(chord): try press(chord, down: true)
        case let .release(chord): try press(chord, down: false)
        case let .type(text):
            try await type(text)
        }
    }

    static func flags(_ modifiers: [KeyChord.Modifier]) -> CGEventFlags {
        var flags: CGEventFlags = []
        for modifier in modifiers {
            switch modifier {
            case .ctrl: flags.insert(.maskControl)
            case .shift: flags.insert(.maskShift)
            case .alt: flags.insert(.maskAlternate)
            case .cmd: flags.insert(.maskCommand)
            }
        }
        return flags
    }

    private func post(mouse type: CGEventType, at point: CGPoint, button: CGMouseButton, flags: CGEventFlags = [], clicks: Int = 1) throws {
        guard let event = CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: point, mouseButton: button) else { throw MasonError("The pointer could not be moved.") }
        event.flags = flags
        if type != .mouseMoved { event.setIntegerValueField(.mouseEventClickState, value: Int64(clicks)) }
        event.setIntegerValueField(.eventSourceUserData, value: MacDesktop.mark)
        event.post(tap: .cghidEventTap)
    }

    private func press(_ chord: KeyChord, down: Bool) throws {
        let flags = MacDesktop.flags(chord.modifiers)
        if let code = MacKeys.code(chord.key) {
            guard let event = CGEvent(keyboardEventSource: nil, virtualKey: CGKeyCode(code), keyDown: down) else { throw MasonError("The key could not be pressed.") }
            event.flags = flags
            event.setIntegerValueField(.eventSourceUserData, value: MacDesktop.mark)
            event.post(tap: .cghidEventTap)
            return
        }
        // A character without a key of its own on this layout goes as text, with the chord's modifiers.
        guard let event = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: down) else { throw MasonError("The key could not be pressed.") }
        let units = Array(chord.key.utf16)
        event.keyboardSetUnicodeString(stringLength: units.count, unicodeString: units)
        event.flags = flags
        event.setIntegerValueField(.eventSourceUserData, value: MacDesktop.mark)
        event.post(tap: .cghidEventTap)
    }

    private func type(_ text: String) async throws {
        // Lines are typed as text and joined with Return, in pieces of up to 20 UTF-16 units as CGEvent takes them.
        let lines = text.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n")
        for (index, line) in lines.enumerated() {
            var units = Array(line.utf16)[...]
            while !units.isEmpty {
                let piece = Array(units.prefix(20))
                units = units.dropFirst(piece.count)
                for down in [true, false] {
                    guard let event = CGEvent(keyboardEventSource: nil, virtualKey: 0, keyDown: down) else { throw MasonError("The text could not be typed.") }
                    event.keyboardSetUnicodeString(stringLength: piece.count, unicodeString: piece)
                    event.setIntegerValueField(.eventSourceUserData, value: MacDesktop.mark)
                    event.post(tap: .cghidEventTap)
                }
                try? await Task.sleep(nanoseconds: 12_000_000)
            }
            if index < lines.count - 1 {
                try press(KeyChord(modifiers: [], key: "Return"), down: true)
                try press(KeyChord(modifiers: [], key: "Return"), down: false)
            }
        }
    }

    func cursor() -> (x: Double, y: Double) {
        let location = CGEvent(source: nil)?.location ?? .zero
        return (Double(location.x), Double(location.y))
    }

    func readClipboard() -> String? { NSPasteboard.general.string(forType: .string) }

    func writeClipboard(_ text: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
    }

    // MARK: hiding other apps

    func hideApps(except ids: Set<String>) -> [Int32] {
        let keep = Set(ids.map { $0.lowercased() })
        let me = ProcessInfo.processInfo.processIdentifier
        var hidden: [Int32] = []
        for app in NSWorkspace.shared.runningApplications where app.activationPolicy == .regular && app.processIdentifier != me && !app.isHidden {
            if let id = app.bundleIdentifier?.lowercased(), keep.contains(id) { continue }
            if app.hide() { hidden.append(app.processIdentifier) }
        }
        return hidden
    }

    func showApps(_ pids: [Int32]) {
        for pid in pids { NSRunningApplication(processIdentifier: pid)?.unhide() }
    }

    func launch(_ app: ComputerApp) async throws {
        guard let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: app.id) else { throw MasonError("\(app.name) could not be found to open.") }
        _ = try await NSWorkspace.shared.openApplication(at: url, configuration: NSWorkspace.OpenConfiguration())
        try? await Task.sleep(nanoseconds: 800_000_000)
    }

    // MARK: controls

    private func frame(_ element: AXUIElement) -> CGRect {
        var origin = CGPoint.zero, size = CGSize.zero
        if let value = attribute(element, kAXPositionAttribute), CFGetTypeID(value) == AXValueGetTypeID() { AXValueGetValue(value as! AXValue, .cgPoint, &origin) }
        if let value = attribute(element, kAXSizeAttribute), CFGetTypeID(value) == AXValueGetTypeID() { AXValueGetValue(value as! AXValue, .cgSize, &size) }
        return CGRect(origin: origin, size: size)
    }

    func controls(_ app: ComputerApp) throws -> [ComputerControl] {
        guard app.pid > 0, NSRunningApplication(processIdentifier: app.pid) != nil else { throw MasonError("\(app.name) is not running.") }
        let application = AXUIElementCreateApplication(app.pid)
        let windows = attribute(application, kAXWindowsAttribute) as? [AXUIElement] ?? []
        guard let root = element(application, kAXFocusedWindowAttribute) ?? element(application, kAXMainWindowAttribute) ?? windows.first else {
            throw MasonError("\(app.name) has no open window.")
        }
        elements = [:]
        var controls: [ComputerControl] = []
        // Breadth first, so a deep tree still shows the controls nearest the top of the window.
        var queue: [(AXUIElement, Int)] = [(root, 0)], visited = 0
        while !queue.isEmpty, controls.count < ComputerControls.limit, visited < 4000 {
            let (item, depth) = queue.removeFirst()
            visited += 1
            let role = text(item, kAXRoleAttribute)
            var names: CFArray?
            let actions = AXUIElementCopyActionNames(item, &names) == .success ? (names as? [String] ?? []) : []
            var settable = DarwinBoolean(false)
            AXUIElementIsAttributeSettable(item, kAXValueAttribute as CFString, &settable)
            let password = secure(item)
            let canPress = actions.contains(kAXPressAction as String)
            let canSet = settable.boolValue && ["AXTextField", "AXTextArea", "AXComboBox", "AXSearchField", "AXSlider", "AXCheckBox"].contains(role)
            let name = [text(item, kAXTitleAttribute), text(item, kAXDescriptionAttribute)].first { !$0.isEmpty } ?? ""
            let value = password ? "" : text(item, kAXValueAttribute)
            if canPress || canSet || password || (role == "AXStaticText" && !value.isEmpty) {
                let id = "c\(controls.count + 1)"
                elements[id] = item
                let box = frame(item)
                controls.append(ComputerControl(id: id, role: String(role.dropFirst(2)).lowercased(), name: name, value: value, canPress: canPress, canSet: canSet,
                                                password: password, x: Double(box.minX), y: Double(box.minY), width: Double(box.width), height: Double(box.height)))
            }
            if depth < 24 { for child in attribute(item, kAXChildrenAttribute) as? [AXUIElement] ?? [] { queue.append((child, depth + 1)) } }
        }
        return controls
    }

    func act(_ id: String, operation: String, value: String) throws {
        guard let target = elements[id] else { throw MasonError("Call app_find first, then use the id of a control from it.") }
        if operation == "set", secure(target) { throw MasonError(ComputerWords.password) }
        let result = operation == "press" ? AXUIElementPerformAction(target, kAXPressAction as CFString) : AXUIElementSetAttributeValue(target, kAXValueAttribute as CFString, value as CFString)
        guard result == .success else { throw MasonError("The app did not accept that. Call app_find again; the window may have changed.") }
    }

    // MARK: Esc

    func watchEscape(_ pressed: @escaping () -> Void) -> () -> Void {
        let tap = EscapeTap(pressed)
        if tap.start() { return { tap.stop() } }
        // Without an event tap, a global key monitor in the app does the same (it needs the app's main run loop).
        let holder = MonitorHolder()
        DispatchQueue.main.async {
            holder.monitor = NSEvent.addGlobalMonitorForEvents(matching: .keyDown) { event in
                if event.keyCode == 53 { pressed() }
            }
        }
        return { DispatchQueue.main.async { if let monitor = holder.monitor { NSEvent.removeMonitor(monitor) }; holder.monitor = nil } }
    }
}

final class MonitorHolder { var monitor: Any? }

/// A listen-only event tap on its own thread that reports Esc pressed anywhere, except the presses Mason posts.
final class EscapeTap {
    let pressed: () -> Void
    private var port: CFMachPort?
    private var loop: CFRunLoop?
    private let ready = DispatchSemaphore(value: 0)

    init(_ pressed: @escaping () -> Void) { self.pressed = pressed }

    func start() -> Bool {
        let thread = Thread { [self] in
            let callback: CGEventTapCallBack = { _, type, event, info in
                // The system switches a tap off when it was slow once; Esc must go on working while the strip shows it.
                if type == .tapDisabledByTimeout, let info {
                    Unmanaged<EscapeTap>.fromOpaque(info).takeUnretainedValue().listen()
                    return Unmanaged.passUnretained(event)
                }
                if type == .keyDown, event.getIntegerValueField(.keyboardEventKeycode) == 53,
                   event.getIntegerValueField(.eventSourceUserData) != MacDesktop.mark, let info {
                    Unmanaged<EscapeTap>.fromOpaque(info).takeUnretainedValue().pressed()
                }
                return Unmanaged.passUnretained(event)
            }
            let me = Unmanaged.passUnretained(self).toOpaque()
            guard let port = CGEvent.tapCreate(tap: .cgSessionEventTap, place: .headInsertEventTap, options: .listenOnly,
                                               eventsOfInterest: CGEventMask(1 << CGEventType.keyDown.rawValue), callback: callback, userInfo: me) else {
                self.ready.signal(); return
            }
            self.port = port
            self.loop = CFRunLoopGetCurrent()
            let source = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, port, 0)
            CFRunLoopAddSource(CFRunLoopGetCurrent(), source, .commonModes)
            self.listen()
            self.ready.signal()
            CFRunLoopRun()
        }
        thread.name = "Mason Esc watch"
        thread.start()
        _ = ready.wait(timeout: .now() + 2)
        return port != nil
    }

    private func listen() { if let port { CGEvent.tapEnable(tap: port, enable: true) } }

    func stop() {
        if let port { CGEvent.tapEnable(tap: port, enable: false); CFMachPortInvalidate(port) }
        if let loop { CFRunLoopStop(loop) }
        port = nil; loop = nil
    }
}
#endif
