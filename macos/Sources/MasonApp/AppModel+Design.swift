import AppKit
import SwiftUI
import MasonCore

// Design in the app (docs/design/design-tools.md): one DesignModel holds the design/ state of the shown session's
// project; the Design tab, the thread's cards, the message-box chip and the hand-off are all views of it.

/// The design/ state of one project, kept by the app. The watcher and the model's own writes raise one event
/// (DesignHub); each raises a reload, and the frames that changed draw again.
@MainActor
final class DesignModel: ObservableObject {
    @Published var state = DesignState()
    @Published private(set) var workspace = ""
    /// Bumped per frame each time it changes on disk, so only that frame draws again.
    @Published var revisions: [String: Int] = [:]
    /// The text of frames the model is writing now, by path (§9.2 streaming).
    @Published var drafts: [String: String] = [:]
    /// The frame shown alone, or nil for the canvas.
    @Published var focus: String?
    /// All frames · Desktop · Phone.
    @Published var segment = DesignWords.allFrames
    /// The focused frame's tool: none, comment or text.
    @Published var tool = "none"
    @Published var knobsShown = false
    /// 0 fits the frames to the panel; otherwise the scale.
    @Published var zoom: Double = 0
    /// Knob values changed and not kept, by knob id.
    @Published var knobValues: [String: String] = [:]
    /// The element a comment is being written about.
    @Published var picking: Pick?
    /// The Variants ask, while it shows, and the frame whose variants are shown side by side.
    @Published var variantsAsking = false
    @Published var variantsOf: String?
    @Published var exportShown = false
    /// The focused frame drawn at another size from the preset menu, or nil for its own size.
    @Published var preset: (width: Int, height: Int)?
    /// What was saved by Export, for `Saved … to Downloads` and Show in Finder.
    @Published var saved: URL?
    @Published var note = ""
    /// The focused frame's web view, for knobs and tools.
    weak var focusedView: FrameWebView?
    /// The scale last drawn, which ⌘+scroll zooms from when the panel fits.
    var shownScale: Double = 0.25

    struct Pick: Equatable {
        var frame: String
        var selector: String
        var text: String
        var description: String
        var x: Double
        var y: Double
    }

    private var watcher: DesignWatcher?
    private var hubKey: UUID?
    private(set) var pages: PagePreview?

    init() {
        hubKey = DesignHub.shared.listen { [weak self] workspace, paths in
            Task { @MainActor in self?.heard(workspace, paths) }
        }
    }

    var home: URL { DataHome.url }

    /// Watches the session's project; a project with no design/ yet is still watched, so the first frame shows.
    func use(_ folder: String) {
        guard folder != workspace else { return }
        watcher?.stop(); watcher = nil
        pages?.stop(); pages = nil
        workspace = folder
        focus = nil; drafts = [:]; revisions = [:]; knobValues = [:]; picking = nil; variantsOf = nil; saved = nil; note = ""
        guard let project = try? Workspace(path: folder) else { state = DesignState(); return }
        watcher = DesignWatcher(workspace: project)
        pages = try? PagePreview(workspace: project)
        reload()
    }

    func reload() {
        guard let project = try? Workspace(path: workspace) else { return }
        let loaded = DesignState.load(project, home: home)
        state = loaded
        if let focus, loaded.frame(focus) == nil { self.focus = nil }
        if let shown = variantsOf, loaded.frame(shown) == nil || loaded.frames.allSatisfy({ $0.variantOf != shown }) { variantsOf = nil }
    }

    private func heard(_ folder: String, _ paths: [String]) {
        guard URL(fileURLWithPath: folder).standardizedFileURL.path == URL(fileURLWithPath: workspace).standardizedFileURL.path else { return }
        for path in paths { revisions[path, default: 0] += 1; drafts[path] = nil }
        reload()
    }

    /// The model's frame text so far; the frame draws from it until the file is written.
    func drafted(_ path: String, _ text: String) {
        let path = DesignState.normalize(path)
        drafts[path] = text
    }

    /// The address a frame is served at, on this computer.
    func address(of path: String) -> URL? {
        guard let pages else { return nil }
        return URL(string: pages.address(of: path) + "?v=\(revisions[path] ?? 0)")
    }

    var frames: [DesignFrame] {
        let visible = state.frames.filter { $0.variantOf == nil }
        switch segment {
        case DesignWords.desktop: return visible.filter { !$0.isPhone }
        case DesignWords.phone: return visible.filter(\.isPhone)
        default: return visible
        }
    }

    var focused: DesignFrame? { focus.flatMap(state.frame) }

    func knobs() -> [DesignKnob] {
        guard let frame = focused, let project = try? Workspace(path: workspace) else { return [] }
        return state.knobs(frame, workspace: project)
    }

    func open(_ frame: String?) {
        focus = frame.flatMap { state.frame($0)?.path ?? state.find($0)?.path }
        tool = "none"; knobValues = [:]; picking = nil; variantsOf = nil; preset = nil
    }

    /// The design system the project uses, when several live side by side; remembered per project.
    func choose(_ folder: String) {
        guard let project = try? Workspace(path: workspace) else { return }
        try? DesignState.chooseSystem(folder, workspace: project, home: home)
        knobValues = [:]
        reload()
    }

    func use(tool name: String) {
        tool = tool == name ? "none" : name
        picking = nil
        focusedView?.run(DesignFrameScript.use(tool))
    }

    func setKnob(_ knob: DesignKnob, _ value: String) {
        knobValues[knob.id] = value
        focusedView?.run(DesignFrameScript.set(knob.variable, value))
    }

    func resetKnobs() {
        for knob in knobs() where knobValues[knob.id] != nil { focusedView?.run(DesignFrameScript.reset(knob.variable)) }
        knobValues = [:]
    }

    /// The knobs changed and not kept, with their values.
    var changedKnobs: [(DesignKnob, String)] { knobs().compactMap { knob in knobValues[knob.id].map { (knob, $0) } } }

    func export(_ frames: [DesignFrame], format: DesignExport.Format) async -> String? {
        guard let project = try? Workspace(path: workspace), !frames.isEmpty else { return nil }
        let downloads = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Downloads")
        do {
            let done = try await DesignExport.export(project, frames: frames, format: format, to: downloads)
            saved = done.files.first
            note = done.files.first.map { DesignWords.savedToDownloads($0.lastPathComponent) } ?? ""
            return nil
        } catch { return (error as? MasonError)?.description ?? error.localizedDescription }
    }
}

extension AppModel {
    /// Opens the side panel on Design, on a frame when one is named.
    func openDesign(_ frame: String? = nil) {
        if let session { design.use(session.workspace) }
        if let frame { design.open(frame) }
        panel = "design"
        showChanges = true
    }

    /// A run wrote a frame: the panel opens on Design and shows it (§4.1); other writes keep Changes as it was.
    func frameWritten(_ activity: Activity) {
        guard ["write_file", "edit_file", "create_file", "replace_file"].contains(activity.tool), activity.state == .completed,
              let session, design.workspace == session.workspace || design.workspace.isEmpty else { return }
        let path = DesignState.normalize(activity.subject)
        guard DesignState.isFramePath(path, root: design.state.root) else { return }
        design.use(session.workspace)
        DesignHub.shared.post(workspace: session.workspace, paths: [path])
        if !(panel == "design" && showChanges) { panel = "design"; showChanges = true }
        if design.variantsOf == nil { design.open(path) }
    }

    /// Adds a comment on an element of a frame: a numbered pin there and a chip on the message box (§4.2).
    func addDesignComment(_ pick: DesignModel.Pick, note: String) {
        guard var current = session, !note.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        do {
            let comment = try DesignComments.make(frame: pick.frame, selector: pick.selector, text: pick.text, description: pick.description, x: pick.x, y: pick.y, note: note)
            current.comments = (current.comments ?? []) + [comment]
            save(current)
            design.picking = nil
        } catch { self.notice = describe(error) }
    }

    /// × on the chip: the design comments and their pins go.
    func clearDesignComments() {
        guard var current = session else { return }
        DesignComments.clear(&current)
        save(current)
    }

    /// While a run works on this session, the Design tab changes no file and says so.
    func designBusy() -> Bool {
        guard runningHere else { return false }
        notice = DesignRecord.busy
        return true
    }

    /// Edit text: written back when the text is found once, else sent as a comment; the thread gets a note.
    func designTextChanged(frame: String, selector: String, description: String, old: String, new: String, x: Double, y: Double) {
        guard !designBusy(), var current = session,let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            // Recorded as a change of the session, so Changes, Undo and Rewind cover it.
            _ = try DesignRecord.textEdit(&current, workspace: workspace, frame: frame, old: old, new: new, selector: selector, description: description, x: x, y: y)
            save(current)
            reviewRevision += 1
        } catch { notice = describe(error) }
    }

    /// Keep on knobs: each changed value is written into the frame or tokens.css, recorded as a change of the session.
    func keepDesignKnobs() {
        guard !designBusy(), var current = session,let frame = design.focused, let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            _ = try DesignRecord.keepKnobs(&current, workspace: workspace, values: design.changedKnobs, frame: frame, state: design.state)
            design.knobValues = [:]
            save(current)
            reviewRevision += 1
        } catch { notice = describe(error) }
    }

    /// Open in Design on a reply's ```html block: written as a new frame, recorded, and focused.
    func openInlineHTML(_ block: DesignInline.Block) {
        guard !designBusy(), var current = session,let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            let path = try DesignInline.saveFrame(&current, workspace: workspace, block: block)
            save(current)
            design.use(current.workspace)
            design.reload()
            openDesign(path)
        } catch { notice = describe(error) }
    }

    /// Variants (§4.4): helpers the host starts on the same model, one per variant, then side by side.
    func runVariants(of frame: String, count: Int, direction: String) {
        design.variantsAsking = false
        designRun = (frame, count, direction)
        draft = DesignWords.variantsHeader(DesignState.name(of: frame)) + (direction.isEmpty ? "" : " · " + direction)
        design.variantsOf = frame
        send()
    }

    /// Keep this one: the chosen variant takes the frame's name; the original and the others move to design/old/.
    func keepVariant(_ chosen: String) {
        guard !designBusy(), var current = session,let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            // A file change of the session: Changes and Undo cover it (design-tools.md §4.7).
            _ = try DesignRecord.keepVariant(&current, workspace: workspace, chosen: chosen, state: design.state)
            save(current)
            reviewRevision += 1
            let original = design.state.frame(chosen)?.variantOf ?? chosen
            design.variantsOf = nil
            design.reload()
            design.open(original)
        } catch { notice = describe(error) }
    }

    /// Build it: asks Mason to build the frame into the app; when that run ends with changes, Preview opens on the
    /// built page.
    func buildDesign(_ frame: DesignFrame) {
        designBuilding = true
        draft = DesignWords.buildRequest(frame.name)
        send()
    }

    func makeDesignSystem() {
        draft = DesignWords.makeSystemRequest
        send()
    }

    /// Start a design (the new session's suggestion, the empty Design tab, `/design new`): the message box reads
    /// `Design ` with the cursor after it and the placeholder `a page, a screen, an app or a logo`, and the request is
    /// marked as design work, so the design skill and view_design are offered from its first step (run-fixes.md §6).
    func startDesign() {
        draft = DesignWords.startDraft
        designStarting = true
        focusComposer += 1
    }

    /// After a run: Build it's page opens in Preview.
    func designRunFinished(_ result: Session) {
        guard designBuilding else { return }
        designBuilding = false
        guard let turn = result.turns.last, !turn.undone else { return }
        let page = turn.changes.map(\.path).first { path in
            ["html", "htm"].contains((path as NSString).pathExtension.lowercased()) && !DesignState.isFramePath(path, root: design.state.root)
        }
        if let page { openPreview(page) }
    }

    /// `mason` handed this session over (§9.4): it is opened, or imported when it is new here, then shown on the
    /// Design tab with the frame focused.
    func adoptHandOff(file: String, frame: String?) {
        guard let store else { return }
        do {
            let session = try DesignHandOff.adopt(URL(fileURLWithPath: file), store: store)
            replace(session)
            pane = .code
            selection = session.id
            design.use(session.workspace)
            openDesign(frame)
            NSApp.activate(ignoringOtherApps: true)
        } catch { notice = describe(error) }
    }

    /// /design in the message box: the command line's subcommands, shown in the Design tab.
    func designCommand(_ rest: String, in current: Session) {
        design.use(current.workspace)
        let state = design.state
        switch DesignCommand.parse(rest) {
        case .list: openDesign()
        case .new: startDesign()
        case .help(let text): notice = text
        case .open(let name):
            guard let frame = state.find(name) else { notice = "\(name) is not a frame in design/."; return }
            openDesign(frame.path)
        case .system: makeDesignSystem()
        case .variants(let name, let count):
            guard let frame = state.find(name) else { notice = "\(name) is not a frame in design/."; return }
            openDesign(frame.path)
            runVariants(of: frame.path, count: count, direction: "")
        case .export(let name, let format):
            let frames = DesignCommand.frames(name, state: state)
            guard !frames.isEmpty else { notice = "\(name) is not a frame or a deck in design/."; return }
            openDesign(frames.count == 1 ? frames[0].path : nil)
            Task { if let problem = await design.export(frames, format: format) { notice = problem } }
        }
    }

    /// The launch arguments, and the notification `mason` posts when the app is already running.
    func listenForHandOff() {
        if let given = DesignHandOff.parse(CommandLine.arguments) { adoptHandOff(file: given.file, frame: given.frame) }
        handOffObserver = DistributedNotificationCenter.default().addObserver(forName: Notification.Name(DesignHandOff.notification), object: nil, queue: .main) { [weak self] note in
            guard let file = note.object as? String else { return }
            let frame = note.userInfo?["design"] as? String
            Task { @MainActor in self?.adoptHandOff(file: file, frame: frame) }
        }
    }
}
