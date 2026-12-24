import AppKit
import SwiftUI
import MasonCore

// Design in the app (docs/design/design-tools.md): one DesignModel holds the design/ state of the shown session's
// project; the Design tab, the thread's cards, the message-box chip and the hand-off are all views of it.

/// What the Look bar has changed and not kept (design-canvas.md §6). Its own object, so dragging a slider draws only the
/// bar again; the pages hear the values from their scripts.
@MainActor
final class DesignTuning: ObservableObject {
    @Published var state = DesignLookState()
    /// Hold for before: the pages show the files' own values.
    var before = false
}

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
    /// By size or By page, unless Flow shows (design-canvas.md §2).
    @Published var view: DesignBoard.View = .size
    /// The card size as a percentage; nil fits every group in the panel until the user moves the slider.
    @Published var cardSize: Double?
    @Published var flow = false
    @Published var flowSource: String?
    @Published var pageHeights: [String: Int] = [:]

    func previewHeight(_ frame: DesignFrame) -> Int {
        frame.kind == .page ? max(frame.height, pageHeights[frame.path] ?? 0) : frame.height
    }

    /// The focused frame's tool: none, comment or text.
    @Published var tool = "none"
    @Published var knobsShown = false
    /// The zoom of a focused frame and Flow: 0 fits the panel; otherwise the scale.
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
    // Round 2 (docs/design/design-live.md). What the run and the user did to frames (checks, adjustments, marks, the
    // comparison, the review) lives in the session's DesignSessionState; these are only what the panel shows now.
    /// Lines written so far of each frame being drawn, for `Drawing home.html · 212 lines`.
    @Published var draftLines: [String: Int] = [:]
    /// The frame drawn last, which the canvas scrolls to unless the user scrolled.
    @Published var lastDrafted: String?
    var userScrolled = false
    /// Select: the elements picked in the focused frame.
    @Published var selection: [DesignSelection] = []
    /// Before/After: the adjustments taken off the frame while held.
    @Published var showingBefore = false
    /// Draw: the shape drawn next, or the eraser.
    @Published var drawKind: DesignMark.Kind = .pen
    @Published var erasing = false
    /// Compare (§2): open over the panel, with its mode and the overlay's opacity.
    @Published var comparing = false
    @Published var compareMode = DesignWords.sideBySide
    @Published var compareOpacity = 0.5
    @Published var comparison: DesignComparison?
    @Published var compareRunning = false
    /// The design system review (§4).
    @Published var reviewing = false
    @Published var proposalWaiting = false
    /// History (§5): the strip, the version shown, and Before/After between it and now.
    @Published var historyShown = false
    @Published var historyFile: String?
    @Published var historyNow = false
    @Published var naming = false
    /// Start a design (§6): the panel above the message box and its choices.
    @Published var startShown = false
    @Published var startChoices = DesignStartChoices()
    /// Play (§8).
    @Published var trail: DesignPlay.Trail?
    @Published var playNote = ""
    /// The once-per-request rule for opening the tab on the first streamed bytes (§0).
    var opener = DesignLive.Opener()
    /// The picture of each frame with its marks, made when a mark is drawn, sent with the next message (§7).
    var markPictures: [String: String] = [:]
    /// The marks that went with the running request.
    var marksSent: [DesignMark] = []

    // Look, Match and Stretch (docs/design/design-canvas.md §6–§8): the one design system every view here reads.
    /// What the design system offers the Look bar, or nil without a tokens file.
    @Published private(set) var look: DesignLook?
    @Published private(set) var lookOpen = false
    let tuning = DesignTuning()
    /// The bar's control the keyboard is on, which has its own use for Space.
    var lookPart: String?
    /// The project's cards from its files, in canvas order.
    private(set) var cards: [DesignBoard.Card] = []
    /// What each page's shared parts measure, by path.
    private var parts: [String: DesignParts] = [:]
    @Published private(set) var findings: [DesignMatch.Finding] = []
    /// Every page that can be compared has been measured.
    @Published private(set) var matchReady = false
    @Published var matchShown = false
    /// The open page shown at another width by its handle, or nil; the file is not changed.
    @Published private(set) var stretch: Int?
    /// The scale the page had when its handle was taken: it does not grow under the hand.
    @Published var heldScale: Double?
    /// How far the open page runs past its right edge.
    @Published var pageOver = 0
    /// The arrow keys move the handle rather than open the next page.
    @Published var gripFocused = false
    /// The frames' views now on screen, which a change of look reaches directly.
    private let hosts = NSHashTable<FrameHost>.weakObjects()
    private var waves = 0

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
        flow = false; flowSource = nil; pageHeights = [:]; view = .size; cardSize = nil
        workspace = folder
        focus = nil; drafts = [:]; revisions = [:]; knobValues = [:]; picking = nil; variantsOf = nil; saved = nil; note = ""
        draftLines = [:]; lastDrafted = nil; selection = []; comparing = false; comparison = nil; reviewing = false
        historyShown = false; historyFile = nil; trail = nil
        look = nil; lookOpen = false; tuning.state = DesignLookState(); tuning.before = false; waves += 1
        cards = []; parts = [:]; findings = []; matchReady = false; matchShown = false; unstretch()
        guard let project = try? Workspace(path: folder) else { state = DesignState(); return }
        watcher = DesignWatcher(workspace: project)
        pages = try? PagePreview(workspace: project)
        reload()
    }

    func reload() {
        guard let project = try? Workspace(path: workspace) else { return }
        let loaded = DesignState.load(project, home: home)
        state = loaded
        // A proposal in .mason/design-proposal/ is read back whenever the project is loaded, so its review card shows
        // again after the app starts (design-live.md §4).
        proposalWaiting = DesignProposal.exists(project)
        if let focus, loaded.frame(focus) == nil { self.focus = nil }
        if let shown = variantsOf, loaded.frame(shown) == nil || loaded.frames.allSatisfy({ $0.variantOf != shown }) { variantsOf = nil }
        readLook(project)
    }

    private func heard(_ folder: String, _ paths: [String]) {
        guard URL(fileURLWithPath: folder).standardizedFileURL.path == URL(fileURLWithPath: workspace).standardizedFileURL.path else { return }
        if paths.contains(where: { $0.hasSuffix(".css") }) {
            // The pages link the stylesheet, so they are all drawn again.
            pageHeights = [:]
            for frame in state.frames where !paths.contains(frame.path) { revisions[frame.path, default: 0] += 1 }
        }
        for path in paths { pageHeights[path] = nil; revisions[path, default: 0] += 1; drafts[path] = nil; draftLines[path] = nil }
        reload()
    }

    /// The model's frame text so far; the frame draws from it, cut at its last whole tag, until the file is written.
    /// True when this is a frame's first streamed bytes.
    @discardableResult
    func drafted(_ path: String, _ text: String, lines: Int = 0) -> Bool {
        let path = DesignState.normalize(path)
        guard DesignState.isFramePath(path, root: state.root) else { return false }
        let first = drafts[path] == nil
        drafts[path] = DesignLive.partial(text)
        draftLines[path] = max(lines, text.reduce(0) { $1 == "\n" ? $0 + 1 : $0 } + 1)
        lastDrafted = path
        return first
    }

    /// `Writing the styles · 34 lines` while a frame's part written so far draws nothing yet (§0); nil otherwise.
    func stylesNote(_ path: String) -> String? {
        guard let draft = drafts[path], DesignLive.nothingVisible(draft) else { return nil }
        return DesignWords.writingStyles(draftLines[path] ?? 0)
    }

    /// A new request: the canvas follows the growing frame again.
    func beginRequest() { request = UUID(); userScrolled = false; selection = []; showingBefore = false; matchShown = false }

    /// The request now running, for the once-per-request rule.
    private(set) var request = UUID()
    /// Opened by a frame's first bytes in a window under 1200 points: the panel takes half (§0).
    var halfWidth = false

    /// The user closed the side panel: during a request that drew, it stays closed for that request.
    func panelClosed(running: Bool) {
        halfWidth = false
        if running { opener.userClosed(request: request) }
    }

    /// The address a frame is served at, on this computer.
    func address(of path: String) -> URL? {
        guard let pages else { return nil }
        return URL(string: pages.address(of: path) + "?v=\(revisions[path] ?? 0)")
    }

    var frames: [DesignFrame] { state.frames.filter { $0.variantOf == nil } }

    /// By size and By page show, rather than Flow, a focused frame or variants.
    var onBoard: Bool { !flow && focus == nil && variantsOf == nil }

    // The canvas reads every frame's links, so its content and layout are kept until what they are made from changes.
    private struct ContentKey: Equatable {
        var workspace: String, root: String, frames: [DesignFrame], revisions: [String: Int]
        var drafting: [DesignBoard.Drafting], drawing: Set<String>, generating: Bool
    }
    private struct LayoutKey: Equatable { var cards: [DesignBoard.Card], view: DesignBoard.View, size: CGSize, zoom: Double? }
    private var keptContent: (key: ContentKey, value: DesignBoard.Content)?
    private var keptLayout: (key: LayoutKey, value: DesignBoard.Layout)?

    /// The canvas's frames, cards, reserved places and links.
    func content(generating: Bool) -> DesignBoard.Content {
        let key = ContentKey(workspace: workspace, root: state.root, frames: state.frames, revisions: revisions,
                             drafting: DesignBoard.drafting(drafts, state: state), drawing: Set(drafts.keys), generating: generating)
        if let kept = keptContent, kept.key == key { return kept.value }
        guard let project = try? Workspace(path: workspace) else { return DesignBoard.Content() }
        let made = DesignBoard.content(state, workspace: project, drafting: key.drafting, drawing: key.drawing, generating: generating)
        keptContent = (key, made)
        return made
    }

    func layout(_ cards: [DesignBoard.Card], in size: CGSize) -> DesignBoard.Layout {
        let key = LayoutKey(cards: cards, view: view, size: size, zoom: cardSize)
        if let kept = keptLayout, kept.key == key { return kept.value }
        let made = DesignBoard.layout(cards, view: view, width: Double(size.width), height: Double(size.height), zoom: cardSize)
        keptLayout = (key, made)
        return made
    }

    static let cardSizes = 60.0...190.0
    /// Makes the cards larger or smaller, from the size they show at now.
    func resizeCards(by factor: Double) {
        cardSize = min(Self.cardSizes.upperBound, max(Self.cardSizes.lowerBound, (cardSize ?? keptLayout?.value.zoom ?? 100) * factor))
    }

    var focused: DesignFrame? { focus.flatMap(state.frame) }

    func knobs() -> [DesignKnob] {
        guard let frame = focused, let project = try? Workspace(path: workspace) else { return [] }
        return state.knobs(frame, workspace: project)
    }

    func open(_ frame: String?) {
        focus = frame.flatMap { state.frame($0)?.path ?? state.find($0)?.path }
        tool = "none"; knobValues = [:]; picking = nil; variantsOf = nil; preset = nil
        selection = []; showingBefore = false; historyFile = nil; historyNow = false; erasing = false
        unstretch()
    }

    /// The frames the drafts are drawing, newest last, and whether any is being drawn (the tab's dot).
    var drawing: Bool { !drafts.isEmpty }

    /// The focused frame's adjustments shown live on it, or taken off for Before.
    func showAdjustments(_ list: [DesignAdjustment]) {
        guard let view = focusedView, let frame = focus else { return }
        for change in list where change.frame == frame {
            view.run(showingBefore ? DesignFrameScript.unstyle(change.selector, change.property) : DesignFrameScript.style(change.selector, change.property, change.written))
        }
    }

    /// A version's text, for History.
    func versionText(_ file: String) -> String? {
        guard let frame = focus, let project = try? Workspace(path: workspace) else { return nil }
        return DesignVersions.content(project, frame: frame, file: file)
    }

    func versions() -> [DesignVersions.Entry] {
        guard let frame = focus, let project = try? Workspace(path: workspace) else { return [] }
        return DesignVersions.list(project, frame: frame)
    }

    /// The design system the project uses, when several live side by side; remembered per project.
    func choose(_ folder: String) throws {
        guard let project = try? Workspace(path: workspace) else { return }
        try DesignState.chooseSystem(folder, workspace: project, home: home)
        knobValues = [:]
        reload()
    }

    func use(tool name: String) {
        tool = tool == name ? "none" : name
        picking = nil
        unstretch()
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

    // MARK: Look (design-canvas.md §6)

    private func readLook(_ project: Workspace) {
        cards = DesignBoard.cards(state.frames, root: state.root, start: DesignPlay.start(state)?.path)
        parts = parts.filter { state.frame($0.key) != nil }
        look = DesignLook.of(state, workspace: project, drafting: Set(drafts.keys))
        if lookOpen {
            if look?.any != true { closeLook() } else if tuning.state.changed { showLook(wave: false) }
        }
        readMatch()
    }

    /// The token values the look gives the pages now.
    private var lookValues: [DesignLook.Value] { tuning.before ? [] : look?.changes(tuning.state) ?? [] }

    func openLook() {
        guard look?.any == true else { return }
        if knobsShown { resetKnobs(); knobsShown = false }
        lookOpen = true
    }

    /// Without Keep, the pages go back to what the files say.
    func closeLook() {
        lookOpen = false; lookPart = nil; tuning.before = false
        if tuning.state.changed { setLook(DesignLookState(), wave: true) }
    }

    func setLook(_ next: DesignLookState, wave: Bool) {
        tuning.state = next
        showLook(wave: wave)
    }

    func shuffleLook() {
        guard let look, !look.colours.isEmpty else { return }
        setLook(look.shuffled(tuning.state), wave: true)
    }

    func holdBefore(_ on: Bool) {
        guard tuning.before != on else { return }
        tuning.before = on
        showLook(wave: false)
    }

    /// Kept: the pages hold the values they show until they load again with the file's own.
    func lookKept() {
        waves += 1
        for host in hosts.allObjects { host.web.look = [] }
        tuning.state = DesignLookState(); tuning.before = false
        lookOpen = false; lookPart = nil
    }

    /// A frame's view that follows the look, from when it is made.
    func follow(_ host: FrameHost) {
        host.web.look = lookValues
        hosts.add(host)
    }

    /// Gives every page the look's values: at once, or from the middle of the canvas outwards.
    private func showLook(wave: Bool) {
        waves += 1
        let mine = waves, values = lookValues
        let spread = wave && !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        for host in hosts.allObjects {
            host.web.look = values
            guard spread else { host.web.showLook(ease: false); continue }
            let delay = DesignLook.waveDelay(host.fromMiddle.x, host.fromMiddle.y)
            Task { [weak self, weak host] in
                try? await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000))
                guard let self, let host, self.waves == mine else { return }
                host.web.showLook(ease: true)
            }
        }
    }

    // MARK: Match (§7)

    /// A page on the canvas says what its parts measure.
    func measured(_ path: String, _ found: DesignParts) {
        guard parts[path] != found, state.frame(path) != nil else { return }
        parts[path] = found
        readMatch()
    }

    private func readMatch() {
        let ready = DesignMatch.ready(cards, parts: parts)
        var found: [DesignMatch.Finding] = []
        if ready, let project = try? Workspace(path: workspace) { found = DesignMatch.of(state, workspace: project, cards: cards, parts: parts, look: look) }
        if matchReady != ready { matchReady = ready }
        if findings != found { findings = found }
        if found.isEmpty, matchShown { matchShown = false }
    }

    /// The pages in the Match list, outlined on the canvas while it is open.
    var odd: Set<String> { matchShown ? Set(findings.flatMap(\.odd)) : [] }

    func leave(_ finding: DesignMatch.Finding) throws {
        try DesignMatch.leaveIt(Workspace(path: workspace), key: finding.key)
        readMatch()
    }

    // MARK: Stretch (§8)

    /// The handle: a page of a size, open with no tool, no version and no preview of a run's text over it.
    func stretches(_ frame: DesignFrame) -> Bool {
        tool == "none" && !historyShown && variantsOf == nil && trail == nil && drafts[frame.path] == nil
            && DesignStretch.stretches(cards.first { $0.path == frame.path }, frame)
    }

    func setStretch(_ wanted: Double) {
        guard let own = focused?.width else { return }
        let width = DesignStretch.width(wanted, own: own)
        if preset != nil { preset = nil }
        let next: Int? = width == own ? nil : width
        guard stretch != next else { return }
        stretch = next
        pageOver = 0
    }

    /// The page at its own width again.
    func unstretch() {
        if stretch != nil { stretch = nil }
        if heldScale != nil { heldScale = nil }
        if gripFocused { gripFocused = false }
        pageOver = 0
    }

    /// An open frame as it is shown: at the handle's width, a size from the menu, or its own.
    func shown(_ own: DesignFrame) -> DesignFrame {
        var frame = own
        frame.width = stretch ?? preset?.width ?? own.width
        frame.height = preset?.height ?? own.height
        return frame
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
        // The once-per-request rule (design-live.md §0): closed during this request, the panel stays closed.
        if !(panel == "design" && showChanges) {
            guard design.opener.drawing(request: design.request) else { return }
            panel = "design"; showChanges = true
        }
        // The canvas keeps showing the frames as they are drawn; a frame written alone is focused.
        if design.variantsOf == nil, design.drafts.isEmpty, design.focus == nil, design.state.frames.count <= 1 { design.open(path) }
    }

    /// Adds a comment on an element of a frame: a numbered pin there and a chip on the message box (§4.2).
    func addDesignComment(_ pick: DesignModel.Pick, note: String) {
        guard var current = editable(), !note.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        do {
            let comment = try DesignComments.make(frame: pick.frame, selector: pick.selector, text: pick.text, description: pick.description, x: pick.x, y: pick.y, note: note)
            current.comments = (current.comments ?? []) + [comment]
            save(current)
            design.picking = nil
        } catch { self.notice = describe(error) }
    }

    /// × on the chip: the design comments and their pins go.
    func clearDesignComments() {
        guard var current = editable() else { return }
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
        guard !designBusy(), var current = editable(),let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            // Recorded as a change of the session, so Changes, Undo and Rewind cover it.
            _ = try DesignRecord.textEdit(&current, workspace: workspace, frame: frame, old: old, new: new, selector: selector, description: description, x: x, y: y)
            save(current)
            reviewRevision += 1
        } catch { notice = describe(error) }
    }

    /// Keep on knobs: each changed value is written into the frame or tokens.css, recorded as a change of the session.
    func keepDesignKnobs() {
        guard !designBusy(), var current = editable(),let frame = design.focused, let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            _ = try DesignRecord.keepKnobs(&current, workspace: workspace, values: design.changedKnobs, frame: frame, state: design.state)
            design.knobValues = [:]
            save(current)
            reviewRevision += 1
        } catch { notice = describe(error) }
    }

    /// Keep on Look: every value goes into tokens.css as one change of the user's, and the model is told (design-canvas.md §6).
    func keepDesignLook() {
        guard !designBusy(), var current = editable(), let look = design.look, let file = design.state.system?.tokensFile,
              let workspace = try? Workspace(path: current.workspace) else { return }
        let values = look.changes(design.tuning.state)
        guard !values.isEmpty else { return }
        do {
            let kept = try DesignRecord.keepLook(&current, workspace: workspace, file: file, values: values)
            guard kept > 0 else { design.closeLook(); return }
            design.lookKept()
            save(current)
            reviewRevision += 1
            design.saved = nil
            design.note = DesignLook.kept(kept, file: (file as NSString).lastPathComponent)
        } catch { notice = describe(error) }
    }

    /// Use 72 px on a finding: the other pages' titles take the token, as the user's change (design-canvas.md §7).
    func useDesignMatch(_ use: DesignMatch.Use) {
        guard !designBusy(), var current = editable(), let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            try DesignRecord.useTitle(&current, workspace: workspace, use: use)
            save(current)
            reviewRevision += 1
            design.matchShown = false
            design.saved = nil
            design.note = DesignMatch.matched(use.px, pages: use.paths.count)
        } catch { notice = describe(error) }
    }

    /// Ask Mason to match: the finding goes into the message box, for the user to send.
    func askToMatch(_ finding: DesignMatch.Finding) {
        design.matchShown = false
        let typed = draft.trimmingCharacters(in: .whitespacesAndNewlines)
        draft = typed.isEmpty ? finding.request : draft.replacingOccurrences(of: #"\s+$"#, with: "", options: .regularExpression) + "\n" + finding.request
        focusComposer += 1
    }

    func chooseDesignSystem(_ folder: String) {
        do { try design.choose(folder) } catch { notice = describe(error) }
    }

    func leaveDesignMatch(_ finding: DesignMatch.Finding) {
        do { try design.leave(finding) } catch { notice = describe(error) }
    }

    /// Open in Design on a reply's ```html block: written as a new frame, recorded, and focused.
    func openInlineHTML(_ block: DesignInline.Block) {
        guard !designBusy(), var current = editable(),let workspace = try? Workspace(path: current.workspace) else { return }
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
        submit(DesignWords.variantsHeader(DesignState.name(of: frame)) + (direction.isEmpty ? "" : " · " + direction),
               design: DesignAsk(variants: DesignAsk.Variants(frame: frame, count: count, direction: direction)))
    }

    /// Keep this one: the chosen variant takes the frame's name; the original and the others move to design/old/.
    func keepVariant(_ chosen: String) {
        guard !designBusy(), var current = editable(),let workspace = try? Workspace(path: current.workspace) else { return }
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
        submit(DesignWords.buildRequest(frame.name), design: DesignAsk(building: true))
    }

    /// Draw the other N, or one page's empty place: one request for the pages that lack a size (design-canvas.md §5).
    func drawMissing(_ size: String, page: String? = nil) {
        guard !running, let session else { return }
        let cards = design.content(generating: DesignChecks.generating(session)).cards
        let lacking = DesignBoard.missing(cards, size: size).filter { page == nil || $0.page == page }
        guard let request = DesignBoard.drawRequest(cards, size: size, pages: lacking) else { return }
        submit(request)
    }

    func makeDesignSystem() {
        submit(DesignWords.makeSystemRequest)
    }

    /// Start a design (the new session's suggestion, the empty Design tab, `/design new`): the message box reads
    /// `Design ` with the cursor after it and the placeholder `a page, a screen, an app or a logo`, and the request is
    /// marked as design work, so the design skill and view_design are offered from its first step (run-fixes.md §6).
    func startDesign() {
        // The Start a design panel sits above the message box (design-live.md §6); what is typed is Describe it.
        design.startChoices = DesignStartChoices(system: design.state.system?.name)
        design.startShown = true
        if draft == DesignWords.startDraft { draft = "" }
        focusComposer += 1
    }

    /// After a run: marks drawn for it clear; Build it's page opens in Preview and Compare opens beside it (design-live.md §2).
    func designRunFinished(_ result: Session) {
        // A frame the run never finished writing stops drawing; a proposal the run wrote is read back.
        design.drafts = [:]; design.draftLines = [:]
        design.reload()
        let sent = Set(design.marksSent.map(\.id))
        design.marksSent = []
        if result.designState.marks.contains(where: { sent.contains($0.id) }) {
            var cleared = result
            cleared.designState.marks.removeAll { sent.contains($0.id) }
            save(cleared)
            // Marks drawn since stay for the next message, in a picture without the ones that went.
            let prefix = result.id.uuidString + "|"
            for key in design.markPictures.keys where key.hasPrefix(prefix) {
                design.markPictures[key] = nil
                pictureMarks(on: String(key.dropFirst(prefix.count)), in: cleared)
            }
        }
        guard designBuilding else { return }
        designBuilding = false
        guard result.id == selection, let turn = result.turns.last, !turn.undone, !turn.changes.isEmpty else { return }
        let frame = DesignCompare.builtFrame(turn.request)
        let page = frame.flatMap { DesignCompare.page(answer: turn.answer, changes: turn.changes.map(\.path), frame: $0, root: design.state.root) }
            ?? turn.changes.map(\.path).first { path in
                ["html", "htm"].contains((path as NSString).pathExtension.lowercased()) && !DesignState.isFramePath(path, root: design.state.root)
            }
        if let page { openPreview(page) }
        // The run's own comparison when the host made one; otherwise the app makes it now.
        if let made = result.designState.compare, made.frame == frame || frame == nil {
            showComparison(made)
        } else if let frame, let page {
            compareDesign(frame: frame, page: page)
        }
    }

    // MARK: live drawing (design-live.md §0)

    /// A frame's first bytes arrived: the Design tab opens on the canvas, once per request, at half a narrow window.
    func designDrawing() {
        guard runningHere else { return }
        if !(panel == "design" && showChanges) {
            guard design.opener.drawing(request: design.request) else { return }
            if let session { design.use(session.workspace) }
            design.halfWidth = true
            panel = "design"
            showChanges = true
        }
        // The canvas shows every frame; the growing one is outlined and scrolled to.
        if design.variantsOf == nil, design.trail == nil, let focus = design.focus, design.drafts[focus] == nil { design.open(nil) }
    }

    // MARK: Compare (§2)

    func showComparison(_ comparison: DesignComparison) {
        design.comparison = comparison
        design.comparing = true
        design.compareRunning = false
        openDesign()
    }

    /// Compare again, or the first time: both pictures and the differences, made in the background.
    func compareDesign(frame path: String, page: String) {
        guard let session, let workspace = try? Workspace(path: session.workspace), let frame = design.state.frame(path) else { return }
        design.compareRunning = true
        design.comparing = true
        design.comparison = DesignComparison(frame: path, page: DesignCompare.route(page))
        openDesign()
        Task {
            let made = await DesignCompare.run(workspace, frame: frame, page: page)
            self.showComparison(made)
        }
    }

    /// Fix the differences: one request that lists them, with both pictures.
    func fixDesignDifferences() {
        guard let comparison = design.comparison, let folder = session?.workspace, trusts(folder, then: { $0.fixDesignDifferences() }), var current = editable() else { return }
        let pictures = [comparison.framePicture, comparison.builtPicture].compactMap { $0 }.map { URL(fileURLWithPath: current.workspace).appendingPathComponent($0).path }
        if !pictures.isEmpty { current.pendingImages = (current.pendingImages ?? []) + pictures; save(current) }
        design.comparing = false
        submit(DesignCompare.fixRequest(comparison))
    }

    // MARK: Select and adjust (§3)

    /// The session's pending adjustments.
    var designAdjustments: [DesignAdjustment] { session?.designState.adjustments ?? [] }

    /// A property changed in the Properties column: one adjustment per element and property, live on the frame.
    func adjustDesign(_ selection: DesignSelection, property: String, value: String, token: String? = nil) {
        guard var current = editable(), let frame = design.focus else { return }
        var state = current.designState
        DesignAdjust.set(&state.adjustments, selection.adjustment(frame: frame, property: property, new: value, token: token))
        current.designState = state
        save(current)
        design.showingBefore = false
        design.focusedView?.run(DesignFrameScript.style(selection.selector, property, token.map { "var(\($0))" } ?? value))
        if !state.adjustments.contains(where: { $0.selector == selection.selector && $0.property == property }) {
            design.focusedView?.run(DesignFrameScript.unstyle(selection.selector, property))
        }
    }

    func undoDesignAdjustment() {
        guard var current = editable() else { return }
        var state = current.designState
        guard let undone = DesignAdjust.undo(&state.adjustments) else { return }
        current.designState = state
        save(current)
        design.focusedView?.run(DesignFrameScript.unstyle(undone.selector, undone.property))
    }

    func clearDesignAdjustments() {
        guard var current = editable() else { return }
        for change in current.designState.adjustments { design.focusedView?.run(DesignFrameScript.unstyle(change.selector, change.property)) }
        var state = current.designState
        state.adjustments = []
        current.designState = state
        save(current)
        design.showingBefore = false
    }

    /// Before/After: the frame without the adjustments, then with them again.
    func toggleDesignBefore() {
        design.showingBefore.toggle()
        design.showAdjustments(designAdjustments)
    }

    /// Apply myself: written into the frames as the user's change; what cannot be placed stays pending.
    func applyDesignAdjustments() {
        guard !designBusy(), var current = editable(), let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            _ = try DesignAdjust.applyMyself(&current, workspace: workspace)
            save(current)
            reviewRevision += 1
        } catch { notice = describe(error) }
    }

    /// Send to Mason: each element and property `old → new`, with pictures of the frame before and after.
    func sendDesignAdjustments() {
        let list = designAdjustments
        if !list.isEmpty, let folder = session?.workspace, !trusts(folder, then: { $0.sendDesignAdjustments() }) { return }
        guard !list.isEmpty, let view = design.focusedView else {
            if !list.isEmpty { draft = DesignAdjust.request(list) + (draft.isEmpty ? "" : "\n\n" + draft); clearPendingAdjustments(); send() }
            return
        }
        let name = (design.focus.map(DesignState.name(of:)) ?? "frame") as NSString, id = selection
        design.showingBefore = true
        design.showAdjustments(list)
        DesignSnapshot.take(view, name: name.deletingPathExtension + "-before") { [weak self] before in
            guard let self else { return }
            self.design.showingBefore = false
            self.design.showAdjustments(list)
            DesignSnapshot.take(view, name: name.deletingPathExtension + "-after") { [weak self] after in
                // Another session may have been opened while the pictures were taken; the changes wait in their own.
                guard let self, self.selection == id, var current = self.editable() else { return }
                let pictures = [before, after].compactMap { $0 }
                if !pictures.isEmpty { current.pendingImages = (current.pendingImages ?? []) + pictures; self.save(current) }
                self.draft = DesignAdjust.request(list) + (self.draft.isEmpty ? "" : "\n\n" + self.draft)
                self.clearPendingAdjustments()
                self.send()
            }
        }
    }

    /// Sent: the adjustments leave the bar; the frame keeps showing them until Mason writes it.
    private func clearPendingAdjustments() {
        guard var current = editable() else { return }
        var state = current.designState
        state.adjustments = []
        current.designState = state
        save(current)
    }

    /// Link to…: the element points at another frame, written as the user's change.
    func linkDesign(_ selection: DesignSelection, to target: String) {
        guard !designBusy(), var current = editable(), let frame = design.focus, let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            try DesignSource.link(&current, workspace: workspace, frame: frame, tag: selection.tag, id: selection.elementId.isEmpty ? nil : selection.elementId,
                                  text: selection.text, label: selection.label, to: target)
            save(current)
            reviewRevision += 1
        } catch { notice = describe(error) }
    }

    // MARK: Draw (§7)

    /// A mark drawn on the focused frame: named by the elements under it, kept with the session, and drawn into the
    /// picture that goes with the next message.
    func addDesignMark(_ mark: DesignMark) {
        guard let id = session?.id else { return }
        guard let view = design.focusedView else { keepMark(mark, in: id); return }
        // The frame's elements, named by the shared rule (DesignMarks.describe).
        view.evaluateJavaScript(DesignMarks.elementsScript) { [weak self] value, _ in
            let words = DesignMarks.describe(mark, elements: DesignMarkElement.list(value))
            Task { @MainActor in
                var named = mark
                named.described = words
                self?.keepMark(named, in: id)
            }
        }
    }

    /// Marks belong to the session they were drawn in, and go with that session's next message.
    private func keepMark(_ mark: DesignMark, in id: UUID) {
        guard claim(id), var current = sessions.first(where: { $0.id == id }) else { return }
        var state = current.designState
        state.marks.append(mark)
        current.designState = state
        save(current)
        pictureMarks(on: mark.frame, in: current)
    }

    func eraseDesignMark(frame: String, at point: CGPoint) {
        guard var current = editable() else { return }
        var state = current.designState
        DesignMarks.erase(&state.marks, frame: frame, at: (Double(point.x), Double(point.y)))
        current.designState = state
        save(current)
        pictureMarks(on: frame, in: current)
    }

    /// Clear, or × on the chip: this session's marks go.
    func clearDesignMarks() {
        guard var current = editable() else { return }
        var state = current.designState
        state.marks = []
        current.designState = state
        save(current)
        design.markPictures = design.markPictures.filter { !$0.key.hasPrefix(current.id.uuidString + "|") }
    }

    /// The key of a session's marked picture of a frame: pictures belong to the session, like its marks.
    static func markKey(_ session: Session, _ frame: String) -> String { session.id.uuidString + "|" + frame }

    /// The frame as it shows, with the marks drawn over it in the theme's light-mode accent.
    private func pictureMarks(on frame: String, in session: Session) {
        let key = AppModel.markKey(session, frame)
        let marks = session.designState.marks.filter { $0.frame == frame }
        guard !marks.isEmpty else { design.markPictures[key] = nil; return }
        guard let view = design.focusedView, design.focus == frame, let shown = design.state.frame(frame) else { return }
        DesignSnapshot.take(view, name: (DesignState.name(of: frame) as NSString).deletingPathExtension + "-marks", marks: marks, frameWidth: Double(shown.width)) { [weak self] path in
            self?.design.markPictures[key] = path
        }
    }

    /// The message with this session's marks described by element (after what was typed), and their pictures (§7).
    func designMarksSent(_ text: String, in current: Session) -> (String, [String]) {
        let marks = current.designState.marks
        design.marksSent = marks
        guard !marks.isEmpty else { return (text, []) }
        let frames = marks.reduce(into: [String]()) { if !$0.contains($1.frame) { $0.append($1.frame) } }
        let described = DesignMarks.request(marks)
        return ((text.isEmpty ? "" : text + "\n\n") + described, frames.compactMap { design.markPictures[AppModel.markKey(current, $0)] })
    }

    // MARK: the design system review (§4)

    /// Open review: the proposal's items on the Design tab.
    func openDesignReview() {
        openDesign()
        design.reviewing = true
    }

    /// Make a design system › Read it from this project.
    func readDesignSystem() {
        submit(DesignWords.readSystemRequest)
    }

    func keepProposalItem(_ id: String, _ keep: Bool) {
        guard var current = editable() else { return }
        var state = current.designState
        state.proposal[id] = keep
        current.designState = state
        save(current)
    }

    func keepAllProposal() {
        guard var current = editable() else { return }
        var state = current.designState
        state.proposal = [:]
        current.designState = state
        save(current)
    }

    /// Done: only kept items are written to design/DESIGN.md and design/tokens.css.
    func finishProposal() {
        guard !designBusy(), var current = editable(), let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            _ = try DesignProposal.finish(&current, workspace: workspace)
            save(current)
            reviewRevision += 1
            design.reviewing = false
            design.reload()
        } catch { notice = describe(error) }
    }

    // MARK: History (§5)

    func restoreDesignVersion(_ file: String) {
        guard !designBusy(), var current = editable(), let frame = design.focus, let workspace = try? Workspace(path: current.workspace) else { return }
        do {
            try DesignVersions.restore(&current, workspace: workspace, frame: frame, file: file)
            save(current)
            reviewRevision += 1
            design.historyFile = nil
        } catch { notice = describe(error) }
    }

    func nameDesignVersion(_ file: String, _ name: String) {
        guard let session, let frame = design.focus, let workspace = try? Workspace(path: session.workspace) else { return }
        do {
            try DesignVersions.name(workspace, frame: frame, file: file, name: name)
            design.objectWillChange.send()
        } catch { notice = describe(error) }
    }

    // MARK: Play (§8)

    func startPlay() {
        guard let first = DesignPlay.start(design.state) else { return }
        design.open(nil)
        design.trail = DesignPlay.Trail(start: first.path)
        design.playNote = ""
    }

    func followPlay(_ href: String) {
        guard var trail = design.trail else { return }
        if let next = DesignPlay.follow(href, from: trail.current, state: design.state) {
            trail.go(next)
            design.trail = trail
            design.playNote = ""
        } else if !href.hasPrefix("#"), !href.lowercased().hasPrefix("http") {
            design.playNote = DesignWords.missingLink(href)
        }
    }

    /// Back, or Esc at the start: leaves Play.
    func backPlay() {
        guard var trail = design.trail else { return }
        if trail.back() == nil { design.trail = nil } else { design.trail = trail }
        design.playNote = ""
    }

    /// `mason` handed this session over (§9.4): it is opened, or imported when it is new here, then shown on the
    /// Design tab with the frame focused.
    func adoptHandOff(file: String, frame: String?) {
        guard let store else { return }
        do {
            let session = try DesignHandOff.adopt(URL(fileURLWithPath: file), store: store)
            replace(session)
            // The terminal goes on with it too.
            openSessions?.share(session.id)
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
        case .review: openDesignReview()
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
