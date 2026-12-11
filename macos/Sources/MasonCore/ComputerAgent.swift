import Foundation

// The four computer-use tools in the agent loop (docs/design/computer-use.md §1, §4, §11.5): request_app_access asks
// for one app at a time; computer runs up to 16 actions in order, each checked (computer use on → the app under the
// point or with focus allowed → its level allows the action → not a password box, an elevated window or Mason → the
// screen still looks the same there) before it is done, and stops at the first failure; app_find and app_act use the
// app's accessibility controls.

/// Pressed Esc, set from the watch's thread and read between actions.
final class EscapeFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var value = false
    var pressed: Bool { lock.lock(); defer { lock.unlock() }; return value }
    func press() { lock.lock(); value = true; lock.unlock() }
}

/// What one request's computer use keeps between calls.
struct ComputerRun {
    /// The display screenshots come from, and the model's latest screenshot of it, which coordinates refer to.
    var fit: ScreenFit?
    var lastShot: ComputerShot?
    /// The latest app_find: its app and controls, for app_act and for naming what a click landed on.
    var controls: [ComputerControl] = []
    var controlsApp: ComputerApp?
    /// Set once the first computer call of the request started: apps hidden, Esc watched, the lock held.
    var started = false
    var hidden: [Int32] = []
    var stopWatch: (() -> Void)?
    let escape = EscapeFlag()
    var session: UUID?
    var shown: String?
}

/// An action that was not done, with the words the model and the thread get.
struct ComputerRefusal: Error {
    let text: String
    let app: String?
    init(_ text: String, app: String? = nil) { self.text = text; self.app = app }
}

extension Agent {
    /// The name read_file's pictures are not: a screenshot from computer, in stepImages.
    static let screenshotImage = "\u{1}screenshot"

    /// The tools offered: none while Settings › Computer use is off; looking only at Plan.
    static func computerTools(for session: Session, home: URL, available: Bool) -> [ToolSpec] {
        ComputerTools.offered(enabled: ComputerUseSettings.load(home: home).enabled, available: available, plan: AccessLevel.of(session) == .plan)
    }

    var computerDesktop: ComputerDesktop? { computer ?? ComputerSystem.shared }

    func performComputer(_ call: ToolCall, arguments: [String: Any], session: inout Session) async throws -> (Activity.State, String)? {
        guard ComputerTools.names.contains(call.name) else { return nil }
        computerSteps = nil; computerApp = nil
        let settings = ComputerUseSettings.load(home: home)
        guard settings.enabled else { throw MasonError(ComputerWords.off) }
        guard let desktop = computerDesktop else { throw MasonError("This build cannot use apps on this computer.") }
        if let problem = desktop.unavailable() { throw MasonError(problem) }
        switch call.name {
        case "request_app_access": return try await requestAppAccess(arguments, desktop: desktop, settings: settings, session: &session)
        case "app_find": return try appFind(arguments, desktop: desktop, settings: settings, session: session)
        case "app_act": return try await appAct(arguments, desktop: desktop, settings: settings, session: &session)
        default: return try await runComputer(arguments, desktop: desktop, settings: settings, session: &session)
        }
    }

    // MARK: asking

    /// A question with named answers, as the sandbox question asks it; without `choose`, allowing is the first answer.
    func askChoice(_ request: ApprovalRequest, session: inout Session) async -> Int? {
        session.state = "Awaiting review"
        persist(session)
        let picked: Int?
        if let choose { picked = await waitingForUser { await choose(request) } }
        else { picked = await waitingForUser { await approve(request) } ? 0 : request.choices.count - 1 }
        session.state = "Running"
        return picked
    }

    // MARK: request_app_access

    func requestAppAccess(_ arguments: [String: Any], desktop: ComputerDesktop, settings: ComputerUseSettings, session: inout Session) async throws -> (Activity.State, String) {
        guard let name = (arguments["app"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), (1...200).contains(name.count) else {
            throw MasonError("request_app_access needs the app's name.")
        }
        guard let reason = (arguments["reason"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), (1...1000).contains(reason.count) else {
            throw MasonError("request_app_access needs a reason of up to 1,000 characters.")
        }
        guard let app = desktop.app(named: name) else { throw MasonError("No app named \(name) is on this computer. Ask the user which app they mean.") }
        computerApp = app.name
        func refuse(_ text: String, _ state: Activity.State = .failed) -> (Activity.State, String) {
            computerSteps = [ComputerStep(line: ComputerReport.refused(text), ok: false)]
            return (state, text)
        }
        if app.mason { return refuse(ComputerWords.masonItself) }
        if app.elevated { return refuse(ComputerWords.elevated(app.name)) }
        if settings.isDenied(app.id) { return refuse(ComputerWords.denied(app.name), .denied) }
        let tier = ComputerTiers.tier(app)
        func granted(_ how: String) -> String {
            "\(app.name) is allowed \(how). Level: \(tier.name)." + (tier.cardLine(app.name).map { " " + $0 } ?? "")
        }
        if settings.isAlwaysAllowed(app.id) { return (.completed, granted("always")) }
        if ComputerAllow.allowed(app.id, session: session.id) { return (.completed, granted("for this session")) }
        if unattended { return refuse("Nobody is watching this run to allow \(app.name), so it was not allowed. Don't use it.", .denied) }
        // Full access does not skip this ask: it covers the project, and computer use reaches the user's other apps.
        var lines = [reason]
        if let line = tier.cardLine(app.name) { lines.append(line) }
        if let warning = ComputerTiers.warning(app) { lines.append(warning) }
        let request = ApprovalRequest(tool: "request_app_access", title: ComputerWords.askTitle(app.name), detail: lines.joined(separator: "\n"), subject: app.id, choices: ComputerWords.askChoices)
        let picked = await askChoice(request, session: &session)
        switch picked {
        case 0: ComputerAllow.allow(app.ref, session: session.id)
        case 1:
            ComputerAllow.allow(app.ref, session: session.id)
            try ComputerUseSettings.update(home: home) { $0.alwaysAllow(app.ref) }
        default:
            return refuse("The user said no to \(app.name). Don't use it unless they ask.", .denied)
        }
        // An app hidden at the start of the request shows again once allowed; one that is not running starts.
        if app.pid > 0, let index = computerRun.hidden.firstIndex(of: app.pid) {
            desktop.showApps([app.pid])
            computerRun.hidden.remove(at: index)
        }
        if app.pid == 0 { try? await desktop.launch(app) }
        return (.completed, granted(picked == 1 ? "always" : "for this session"))
    }

    // MARK: app_find and app_act

    /// An app by name that may be used now, or the refusal.
    func usableApp(_ name: String, desktop: ComputerDesktop, settings: ComputerUseSettings, session: Session) throws -> ComputerApp {
        guard let app = desktop.app(named: name) else { throw MasonError("No app named \(name) is open. Ask the user to open it.") }
        if app.mason { throw ComputerRefusal(ComputerWords.masonItself, app: app.name) }
        if app.elevated { throw ComputerRefusal(ComputerWords.elevated(app.name), app: app.name) }
        if settings.isDenied(app.id) { throw ComputerRefusal(ComputerWords.denied(app.name), app: app.name) }
        guard ComputerAllow.permits(app.id, session: session.id, settings: settings) else { throw ComputerRefusal(ComputerWords.notAllowed(app.name), app: app.name) }
        return app
    }

    /// The display screenshots are taken of: the one picked, else the first.
    func currentFit(_ desktop: ComputerDesktop) throws -> ScreenFit {
        let displays = desktop.displays()
        guard let first = displays.first else { throw MasonError("No display was found.") }
        if let fit = computerRun.fit, let same = displays.first(where: { $0.number == fit.display.number }) { return ScreenFit(same) }
        return ScreenFit(first)
    }

    func appFind(_ arguments: [String: Any], desktop: ComputerDesktop, settings: ComputerUseSettings, session: Session) throws -> (Activity.State, String) {
        guard let name = (arguments["app"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines), !name.isEmpty else { throw MasonError("app_find needs the app's name.") }
        let query = (arguments["query"] as? String).flatMap { $0.count <= 200 ? $0 : nil }
        let app: ComputerApp
        do { app = try usableApp(name, desktop: desktop, settings: settings, session: session) }
        catch let refusal as ComputerRefusal {
            computerApp = refusal.app
            computerSteps = [ComputerStep(line: ComputerReport.refused(refusal.text), ok: false)]
            return (.failed, refusal.text)
        }
        computerApp = app.name
        emit(.status("Reading \(app.name)"))
        let controls = try desktop.controls(app)
        computerRun.controls = controls; computerRun.controlsApp = app
        let fit = computerRun.fit ?? (try? currentFit(desktop))
        return (.completed, ComputerControls.report(app.name, ComputerControls.matching(controls, query: query), fit: fit))
    }

    func appAct(_ arguments: [String: Any], desktop: ComputerDesktop, settings: ComputerUseSettings, session: inout Session) async throws -> (Activity.State, String) {
        if AccessLevel.of(session) == .plan { throw MasonError(AccessLevel.needsChanges("Using apps") + " At Plan, Mason can look but not act.") }
        guard let id = arguments["id"] as? String, let operation = arguments["operation"] as? String, operation == "press" || operation == "set" else {
            throw MasonError("app_act needs the id of a control from the latest app_find and an operation, press or set.")
        }
        let value = arguments["value"] as? String ?? ""
        guard value.count <= ComputerActions.typeLimit else { throw MasonError("A value can be up to 4,000 characters.") }
        guard let control = computerRun.controls.first(where: { $0.id == id }), let owner = computerRun.controlsApp else {
            throw MasonError("Call app_find first, then use the id of a control from it.")
        }
        computerApp = owner.name
        func refuse(_ text: String) -> (Activity.State, String) {
            computerSteps = [ComputerStep(line: ComputerReport.refused(text), ok: false)]
            return (.failed, text)
        }
        let app: ComputerApp
        do { app = try usableApp(owner.id, desktop: desktop, settings: settings, session: session) } catch let refusal as ComputerRefusal { return refuse(refusal.text) }
        let tier = ComputerTiers.tier(app)
        if tier == .view { return refuse(ComputerWords.viewOnly(app.name)) }
        if operation == "set" {
            if tier == .click { return refuse(ComputerWords.clickOnly(app.name)) }
            if control.password { return refuse(ComputerWords.password) }
            guard control.canSet else { throw MasonError("\(id) does not accept set.") }
        } else {
            guard control.canPress else { throw MasonError("\(id) does not accept press.") }
        }
        try beginComputerUse(desktop, settings: settings, session: &session)
        show(app.name)
        try desktop.act(id, operation: operation, value: value)
        let named = control.name.isEmpty ? control.role : control.name
        computerSteps = [ComputerStep(line: operation == "press" ? "Clicked " + named : "Set " + named + " to " + ComputerReport.clip(value, 40), ok: true)]
        try? await Task.sleep(nanoseconds: 300_000_000)
        let controls = (try? desktop.controls(app)) ?? []
        computerRun.controls = controls; computerRun.controlsApp = app
        let fit = computerRun.fit ?? (try? currentFit(desktop))
        return (.completed, (operation == "press" ? "Pressed" : "Set") + " \(named) in \(app.name).\n" + ComputerControls.report(app.name, controls, fit: fit))
    }

    // MARK: the run's lock, Esc, hidden apps and strip

    /// The first time a request acts: one session at a time, Esc stops it, and the other apps are hidden.
    func beginComputerUse(_ desktop: ComputerDesktop, settings: ComputerUseSettings, session: inout Session) throws {
        guard !computerRun.started else { return }
        computerRun.started = true
        computerRun.session = session.id
        let flag = computerRun.escape
        computerRun.stopWatch = desktop.watchEscape { flag.press() }
        var keep = Set(settings.alwaysAllowed.map(\.id) + ComputerAllow.apps(session.id).map(\.id))
        keep.subtract(settings.denied.map(\.id))
        computerRun.hidden = desktop.hideApps(except: keep)
    }

    /// Waits for, or takes over, the computer from another session. False when it stays with the other session.
    func takeComputer(session: inout Session) async -> Bool {
        if ComputerLock.acquire(home: home, session: session.id) { return true }
        if unattended { return false }
        let request = ApprovalRequest(tool: "computer", title: ComputerWords.busy, detail: "", subject: "computer", choices: ComputerWords.busyChoices)
        switch await askChoice(request, session: &session) {
        case 0: return ComputerLock.acquire(home: home, session: session.id, force: true)
        case 1:
            emit(.status("Waiting for the computer"))
            while !Task.isCancelled {
                if ComputerLock.acquire(home: home, session: session.id) { return true }
                try? await Task.sleep(nanoseconds: 500_000_000)
            }
            return false
        default: return false
        }
    }

    func show(_ app: String) {
        guard computerRun.shown != app else { return }
        computerRun.shown = app
        computerPresence?(app)
    }

    /// At the end of the request: Esc is no longer watched, the hidden apps show again (unless Settings says to leave
    /// them hidden), the lock is freed and the strip goes.
    func endComputerUse() {
        let run = computerRun
        computerRun = ComputerRun()
        guard run.started || run.session != nil else { return }
        run.stopWatch?()
        if let desktop = computerDesktop, !run.hidden.isEmpty, ComputerUseSettings.load(home: home).showHiddenAppsAfter { desktop.showApps(run.hidden) }
        if let session = run.session { ComputerLock.release(home: home, session: session) }
        if run.shown != nil { computerPresence?(nil) }
    }

    // MARK: screenshots

    /// The apps a screenshot shows: those allowed now.
    func shownApps(_ settings: ComputerUseSettings, session: Session) -> Set<String> {
        var ids = Set(settings.alwaysAllowed.map(\.id) + ComputerAllow.apps(session.id).map(\.id))
        ids.subtract(settings.denied.map(\.id))
        return ids
    }

    /// Saves a picture as shot-NNNN.png: in the CLI's .mason/out, else in the data folder (the last 100 kept).
    func saveShot(_ shot: ComputerShot, session: Session) -> String? {
        let folder = shotFolder ?? home.appendingPathComponent("computer-shots").appendingPathComponent(session.id.uuidString)
        guard (try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)) != nil else { return nil }
        let names = ((try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []).filter { $0.hasPrefix("shot-") && $0.hasSuffix(".png") }.sorted()
        let next = (names.compactMap { Int($0.dropFirst(5).dropLast(4)) }.max() ?? 0) + 1
        let file = folder.appendingPathComponent(String(format: "shot-%04d.png", next))
        guard (try? shot.png.write(to: file)) != nil else { return nil }
        if shotFolder == nil, names.count >= 100 { for old in names.prefix(names.count - 99) { try? FileManager.default.removeItem(at: folder.appendingPathComponent(old)) } }
        return file.path
    }

    /// The picture as the model gets it: the PNG itself for a model that reads images; otherwise what the visual model
    /// says it shows and the controls of the app with focus.
    func deliver(_ shot: ComputerShot, desktop: ComputerDesktop, settings: ComputerUseSettings, session: Session) async -> String {
        if await readsImages() {
            stepImages.append((path: Agent.screenshotImage, url: "data:image/png;base64," + shot.png.base64EncodedString()))
            return "The screenshot follows as an image."
        }
        var parts: [String] = []
        if let seer = seer ?? Roles.load(home: home).visual.map({ VisualRoleSeer($0) }) {
            emit(.status("Looking at the screen"))
            do { parts.append("What the screen shows (from the visual model):\n" + (try await seer.describe(shot))) }
            catch { parts.append("The visual model could not describe the screen: \((error as? MasonError)?.description ?? error.localizedDescription)") }
        } else {
            parts.append("No visual model is set (/roles visual), so the screen cannot be described. Use app_find and app_act, and keys; a coordinate can come from app_find's centres.")
        }
        if let front = desktop.frontApp(), ComputerAllow.permits(front.id, session: session.id, settings: settings), let controls = try? desktop.controls(front) {
            computerRun.controls = controls; computerRun.controlsApp = front
            parts.append(ComputerControls.report(front.name, Array(controls.prefix(60)), fit: computerRun.fit))
        }
        return parts.joined(separator: "\n")
    }

    // MARK: computer

    func runComputer(_ arguments: [String: Any], desktop: ComputerDesktop, settings: ComputerUseSettings, session: inout Session) async throws -> (Activity.State, String) {
        let plan = AccessLevel.of(session) == .plan
        // Every action is checked against the schema before any is done (§5).
        let actions = try ComputerActions.parse(arguments, targets: !(await readsImages()), plan: plan)
        if !computerRun.started || !ComputerLock.holds(home: home, session: session.id) {
            guard await takeComputer(session: &session) else {
                computerSteps = [ComputerStep(line: ComputerReport.refused(ComputerWords.busy), ok: false)]
                return (.failed, ComputerWords.busy)
            }
        }
        try beginComputerUse(desktop, settings: settings, session: &session)
        if computerRun.fit == nil { computerRun.fit = try currentFit(desktop) }
        var lines: [String] = [], steps: [ComputerStep] = []
        var failed = false, stopped = false
        var picture: ComputerShot?
        var lastApp: String?, refusedIn: String?
        for (index, action) in actions.enumerated() {
            let number = index + 1
            if failed || stopped { lines.append(ComputerReport.line(number, action, app: nil, outcome: .notRun)); continue }
            if computerRun.escape.pressed || Task.isCancelled {
                stopped = true
                lines.append(ComputerReport.line(number, action, app: nil, outcome: .failed(ComputerWords.stopped)))
                steps.append(ComputerStep(line: ComputerReport.refused(ComputerWords.stopped), ok: false))
                continue
            }
            guard ComputerLock.holds(home: home, session: session.id) else {
                failed = true
                lines.append(ComputerReport.line(number, action, app: nil, outcome: .failed(ComputerWords.busy)))
                steps.append(ComputerStep(line: ComputerReport.refused(ComputerWords.busy), ok: false))
                continue
            }
            do {
                let done = try await act(action, desktop: desktop, settings: settings, session: &session)
                if let app = done.app { lastApp = app }
                if let shot = done.picture { picture = shot }
                lines.append(ComputerReport.line(number, action, app: done.app, outcome: .done) + (done.note.map { " (\($0))" } ?? ""))
                steps.append(ComputerStep(line: done.step, ok: true, shot: done.saved))
            } catch let refusal as ComputerRefusal {
                failed = true
                if let app = refusal.app { refusedIn = app }
                stopped = refusal.text == ComputerWords.stopped
                lines.append(ComputerReport.line(number, action, app: refusal.app, outcome: .failed(refusal.text)))
                steps.append(ComputerStep(line: ComputerReport.refused(refusal.text), ok: false))
            } catch is CancellationError {
                stopped = true
                lines.append(ComputerReport.line(number, action, app: nil, outcome: .failed(ComputerWords.stopped)))
                steps.append(ComputerStep(line: ComputerReport.refused(ComputerWords.stopped), ok: false))
            } catch {
                failed = true
                let why = (error as? MasonError)?.description ?? error.localizedDescription
                lines.append(ComputerReport.line(number, action, app: nil, outcome: .failed(why)))
                steps.append(ComputerStep(line: ComputerReport.refused(why), ok: false))
            }
        }
        computerApp = lastApp ?? refusedIn ?? computerRun.shown
        if stopped {
            computerSteps = steps
            // Esc stops the whole run, as the user's stop would.
            withUnsafeCurrentTask { $0?.cancel() }
            return (.failed, lines.joined(separator: "\n"))
        }
        // The result ends with a picture, unless the last action was one (§1).
        let looked = !failed && ["screenshot", "zoom", "cursor_position"].contains(actions.last?.action ?? "")
        let fit = try computerRun.fit ?? currentFit(desktop)
        var tail: [String] = []
        if !looked || picture == nil, actions.last?.action != "cursor_position" {
            if let shot = try? await desktop.capture(fit, apps: shownApps(settings, session: session), region: nil) {
                computerRun.lastShot = shot
                picture = shot
                if let saved = saveShot(shot, session: session), !steps.isEmpty { steps[steps.count - 1].shot = steps[steps.count - 1].shot ?? saved }
            }
        }
        let displays = desktop.displays().count
        let front = desktop.frontApp()
        tail.append(ComputerReport.footer(fit, displays: max(1, displays), front: front?.name))
        let allowed = shownApps(settings, session: session)
        if allowed.isEmpty {
            let open = desktop.runningApps().map(\.name).sorted()
            tail.append("No app is allowed yet, so the screenshot shows none. Call request_app_access first." + (open.isEmpty ? "" : " Open apps: " + open.prefix(30).joined(separator: ", ") + "."))
        }
        if let picture { tail.append(await deliver(picture, desktop: desktop, settings: settings, session: session)) }
        computerSteps = steps
        return (failed ? .failed : .completed, (lines + tail).joined(separator: "\n"))
    }

    /// What one action did: its app, the step line, a note for the model, and a picture it took.
    struct ActionDone { var app: String?; var step: String; var note: String?; var picture: ComputerShot?; var saved: String? }

    /// Checks one action and does it. Throws a ComputerRefusal when a check refuses it.
    func act(_ action: ComputerAction, desktop: ComputerDesktop, settings: ComputerUseSettings, session: inout Session) async throws -> ActionDone {
        var fit = try computerRun.fit ?? currentFit(desktop)
        let line = { (app: String?, control: String?) in ComputerReport.step(action, app: app, control: control) }
        func checkApp(_ app: ComputerApp) throws {
            if app.mason { throw ComputerRefusal(ComputerWords.masonItself, app: app.name) }
            if app.elevated { throw ComputerRefusal(ComputerWords.elevated(app.name), app: app.name) }
            if settings.isDenied(app.id) { throw ComputerRefusal(ComputerWords.denied(app.name), app: app.name) }
            guard ComputerAllow.permits(app.id, session: session.id, settings: settings) else { throw ComputerRefusal(ComputerWords.notAllowed(app.name), app: app.name) }
        }
        func checkLevel(_ app: ComputerApp, menu: Bool = false) throws {
            let tier = ComputerTiers.tier(app)
            if tier == .view, !ComputerTiers.allows(.view, action) { throw ComputerRefusal(ComputerWords.viewOnly(app.name), app: app.name) }
            if tier == .click, !ComputerTiers.allows(.click, action) || menu { throw ComputerRefusal(ComputerWords.clickOnly(app.name), app: app.name) }
        }
        switch action.action {
        case "screenshot":
            let shot = try await desktop.capture(fit, apps: shownApps(settings, session: session), region: nil)
            computerRun.lastShot = shot
            return ActionDone(app: nil, step: line(nil, nil), picture: shot, saved: saveShot(shot, session: session))
        case "zoom":
            let region = action.region ?? [0, 0, 1, 1]
            guard fit.inside(region[0], region[1]), region[2] <= fit.width, region[3] <= fit.height else { throw ComputerRefusal(ComputerWords.outside(region[2], region[3])) }
            let shot = try await desktop.capture(fit, apps: shownApps(settings, session: session), region: fit.physical(region))
            return ActionDone(app: nil, step: line(nil, nil), picture: shot, saved: saveShot(shot, session: session))
        case "cursor_position":
            let at = desktop.cursor()
            guard let point = fit.fromScreen(at.x, at.y) else { return ActionDone(app: nil, step: line(nil, nil), note: "the pointer is on another display") }
            return ActionDone(app: nil, step: line(nil, nil), note: "pointer at (\(point.x), \(point.y))")
        case "switch_display":
            let displays = desktop.displays()
            let number = action.display ?? 1
            guard let display = displays.first(where: { $0.number == number }) else { throw ComputerRefusal("There is no display \(number); this computer has \(displays.count).") }
            fit = ScreenFit(display)
            computerRun.fit = fit; computerRun.lastShot = nil
            return ActionDone(app: nil, step: line(nil, nil), note: "take a screenshot of it next")
        case "wait":
            let until = Date().addingTimeInterval(action.duration ?? 1)
            while Date() < until {
                if computerRun.escape.pressed { throw ComputerRefusal(ComputerWords.stopped) }
                try await Task.sleep(nanoseconds: 100_000_000)
            }
            return ActionDone(app: nil, step: line(nil, nil))
        case "read_clipboard":
            if !ComputerAllow.clipboardAllowed(session.id) {
                guard !unattended else { throw ComputerRefusal("Nobody is watching this run to allow reading the clipboard.") }
                let request = ApprovalRequest(tool: "read_clipboard", title: ComputerWords.clipboardTitle, detail: "Mason reads the text on the clipboard once now and, for the rest of this session, whenever it asks to.", subject: "clipboard")
                guard await waitingForUser({ await approve(request) }) else { throw ComputerRefusal("The user said no to reading the clipboard.") }
                ComputerAllow.allowClipboard(session.id)
            }
            let text = desktop.readClipboard() ?? ""
            return ActionDone(app: nil, step: line(nil, nil), note: text.isEmpty ? "the clipboard holds no text" : "clipboard: “" + String(text.prefix(4000)) + "”")
        case "write_clipboard":
            let full = (settings.alwaysAllowed + ComputerAllow.apps(session.id)).contains { ref in
                !settings.isDenied(ref.id) && desktop.app(named: ref.id).map { ComputerTiers.tier($0) == .full } == true
            }
            guard full else { throw ComputerRefusal("Writing the clipboard needs at least one app allowed at Full.") }
            desktop.writeClipboard(action.text ?? "")
            return ActionDone(app: nil, step: line(nil, nil))
        default: break
        }

        if ComputerAction.keyed.contains(action.action) {
            guard let app = desktop.frontApp() else { throw ComputerRefusal("No app has the keyboard focus.") }
            try checkApp(app)
            try checkLevel(app)
            if action.action == "type", desktop.focusIsPassword() { throw ComputerRefusal(ComputerWords.password, app: app.name) }
            show(app.name)
            let chord = action.action == "type" ? nil : try KeyChord.parse(action.text ?? "")
            switch action.action {
            case "type": try await desktop.perform(.type(action.text ?? ""))
            case "key": try await desktop.perform(.key(chord!, repeatCount: action.repeatCount ?? 1))
            default: try await desktop.perform(.hold(chord!, seconds: action.duration ?? 0))
            }
            return ActionDone(app: app.name, step: line(app.name, nil))
        }

        // Pointer actions: the point is in the latest screenshot; a description is found by the visual model.
        guard let shot = computerRun.lastShot else { throw ComputerRefusal("Take a screenshot first, then use its coordinates.") }
        var point = action.point
        if point == nil, let target = action.target {
            guard let seer = seer ?? Roles.load(home: home).visual.map({ VisualRoleSeer($0) }) else {
                throw ComputerRefusal("No visual model is set to find “\(target)”. Use app_find for the control's centre.")
            }
            guard let found = try await seer.locate(target, in: shot) else { throw ComputerRefusal("The visual model did not find “\(target)” on the screen.") }
            point = [found.x, found.y]
        }
        if point == nil, action.action == "left_mouse_down" || action.action == "left_mouse_up" {
            let at = desktop.cursor()
            guard let here = fit.fromScreen(at.x, at.y) else { throw ComputerRefusal("The pointer is on another display.") }
            point = [here.x, here.y]
        }
        guard let point else { throw ComputerRefusal("\(action.action) needs a coordinate.") }
        guard fit.inside(point[0], point[1]) else { throw ComputerRefusal(ComputerWords.outside(point[0], point[1])) }
        if action.action == "left_click_drag", let end = action.coordinate, !fit.inside(end[0], end[1]) { throw ComputerRefusal(ComputerWords.outside(end[0], end[1])) }
        let screen = fit.toScreen(point[0], point[1])
        guard let hit = desktop.app(atX: screen.x, y: screen.y) else { throw ComputerRefusal(ComputerWords.notAllowed("The desktop")) }
        try checkApp(hit.app)
        try checkLevel(hit.app, menu: hit.menu)
        var end = screen
        if action.action == "left_click_drag", let to = action.coordinate {
            end = fit.toScreen(to[0], to[1])
            if let other = desktop.app(atX: end.x, y: end.y)?.app, other.id != hit.app.id { try checkApp(other); try checkLevel(other) }
        }
        // The screen must still look the same around the point as in the model's screenshot (§4.4).
        if ComputerAction.patchChecked.contains(action.action) {
            let now = try await desktop.capture(fit, apps: shownApps(settings, session: session), region: nil)
            if ComputerPatch.changed(shot, now, x: point[0], y: point[1]) { throw ComputerRefusal(ComputerWords.changed(point[0], point[1]), app: hit.app.name) }
        }
        show(hit.app.name)
        let modifiers = (action.modifiers ?? "").lowercased().split(separator: "+").compactMap { KeyChord.modifier($0.trimmingCharacters(in: .whitespaces)) }
        switch action.action {
        case "left_click": try await desktop.perform(.click(x: screen.x, y: screen.y, button: "left", count: 1, modifiers: modifiers))
        case "right_click": try await desktop.perform(.click(x: screen.x, y: screen.y, button: "right", count: 1, modifiers: modifiers))
        case "middle_click": try await desktop.perform(.click(x: screen.x, y: screen.y, button: "middle", count: 1, modifiers: modifiers))
        case "double_click": try await desktop.perform(.click(x: screen.x, y: screen.y, button: "left", count: 2, modifiers: modifiers))
        case "triple_click": try await desktop.perform(.click(x: screen.x, y: screen.y, button: "left", count: 3, modifiers: modifiers))
        case "left_click_drag": try await desktop.perform(.drag(fromX: screen.x, fromY: screen.y, toX: end.x, toY: end.y))
        case "mouse_move": try await desktop.perform(.move(x: screen.x, y: screen.y))
        case "left_mouse_down": try await desktop.perform(.down(x: screen.x, y: screen.y))
        case "left_mouse_up": try await desktop.perform(.up(x: screen.x, y: screen.y))
        case "scroll":
            let amount = action.scrollAmount ?? 3
            let (dx, dy): (Int, Int) = switch action.scrollDirection {
            case "up": (0, amount)
            case "down": (0, -amount)
            case "left": (amount, 0)
            default: (-amount, 0)
            }
            try await desktop.perform(.scroll(x: screen.x, y: screen.y, dx: dx, dy: dy))
        default: throw ComputerRefusal("\(action.action) is not an action.")
        }
        let control = computerRun.controlsApp?.id == hit.app.id ? ComputerControls.at(computerRun.controls, x: screen.x, y: screen.y) : nil
        let named = control.map { $0.name.isEmpty ? $0.role : $0.name }
        return ActionDone(app: hit.app.name, step: line(hit.app.name, named))
    }
}
