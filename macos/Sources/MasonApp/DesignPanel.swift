import SwiftUI
import WebKit
import MasonCore

// The Design tab of the side panel (docs/design/design-tools.md §4, board A): the frames in design/ on a canvas that
// redraws as Mason writes, one frame focused with Comment, Edit text, Knobs and Variants, and Export and Build it.

/// `Design {N}` in the side panel's tab row.
struct DesignTabButton: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let workspace: String

    var body: some View {
        let on = model.panel == "design"
        button(on).task(id: workspace) { design.use(workspace) }
    }

    func button(_ on: Bool) -> some View {
        Button { model.openDesign() } label: {
            // `Design ● 3` while a frame is being drawn (design-live.md §0).
            HStack(spacing: 5) {
                if design.drawing {
                    Text("Design")
                    DesignTabDot()
                    if design.state.frames.count > 0 { Text("\(design.state.frames.count)") }
                } else {
                    Text(DesignWords.tab(design.state.frames.count))
                }
            }
                .font(.system(size: Size.ui, weight: on ? .medium : .regular))
                .foregroundStyle(on ? Brand.ink : Brand.muted)
                .padding(.horizontal, 10)
                .frame(height: Size.toolbarControl)
                .background(on ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                .contentShape(RoundedRectangle(cornerRadius: Size.radius))
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
    }
}

/// Export and Build it at the right of the tab row, while Design shows.
struct DesignHeaderButtons: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel

    var body: some View {
        if !design.state.frames.isEmpty {
            // Play: the frames as a clickable prototype (design-live.md §8).
            Button { if design.trail == nil { model.startPlay() } else { design.trail = nil } } label: {
                Label(DesignWords.play, systemImage: design.trail == nil ? "play.fill" : "stop.fill").labelStyle(.titleAndIcon)
            }
            .buttonStyle(ShellButtonStyle(height: Size.toolbarControl, size: 13))
            .help(DesignWords.playHint)
            Button(DesignWords.export) { design.exportShown.toggle() }
                .buttonStyle(ShellButtonStyle(height: Size.toolbarControl, size: 13))
                .popover(isPresented: $design.exportShown, arrowEdge: .bottom) { DesignExportMenu(design: design).environmentObject(model) }
            Button(DesignWords.buildIt) { if let frame = design.focused ?? design.frames.first { model.buildDesign(frame) } }
                .buttonStyle(ShellButtonStyle(primary: true, height: Size.toolbarControl, size: 13))
                .disabled(model.running)
                .help(DesignWords.exportHint)
        }
    }
}

struct DesignPanel: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let session: Session
    @State private var panelSize: CGSize = .zero
    /// How much of the canvas the Look bar covers from below.
    @State private var lookHeight: Double = 0
    @State private var scrollMonitor: Any?
    @State private var keyMonitor: Any?

    var body: some View {
        VStack(spacing: 0) {
            if design.comparing {
                DesignCompareView(design: design, workspace: session.workspace)
            } else if design.reviewing {
                DesignReviewView(design: design, session: session)
            } else if design.trail != nil {
                DesignPlayView(design: design) { frame in fit(frame) }
                    .background(GeometryReader { proxy in Color.clear.onAppear { panelSize = proxy.size }.onChange(of: proxy.size) { _, size in panelSize = size } })
            } else {
                if !design.state.frames.isEmpty { toolRow }
                ZStack {
                    if design.state.frames.isEmpty && design.drafts.isEmpty {
                        empty
                    } else if let shown = design.variantsOf {
                        DesignVariantsView(design: design, frame: shown, session: session)
                    } else if let own = design.focused {
                        HStack(spacing: 0) {
                            openPage(design.shown(own))
                            if design.tool == "select" { DesignPropertiesColumn(design: design) }
                            else if design.knobsShown { DesignKnobsColumn(design: design) }
                        }
                    } else {
                        DesignCanvas(design: design, session: session, activity: model.runningHere ? model.liveActivities.last : nil, cover: cover)
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(GeometryReader { proxy in Color.clear.onAppear { panelSize = proxy.size }.onChange(of: proxy.size) { _, size in panelSize = size } })
                .overlay(alignment: .bottom) { lookBar }
                if design.variantsAsking, let frame = design.focused { DesignVariantsAsk(design: design, frame: frame) }
                if design.historyShown, design.focused != nil, design.variantsOf == nil { DesignHistoryStrip(design: design) }
                hint
            }
        }
        .onAppear { design.use(session.workspace); startMonitors() }
        .onChange(of: session.workspace) { _, folder in design.use(folder) }
        .onDisappear { stopMonitors(); design.holdBefore(false) }
    }

    // MARK: Look over the canvas (design-canvas.md §6)

    var cover: Double { design.lookOpen ? lookHeight : 0 }

    @ViewBuilder
    var lookBar: some View {
        if design.lookOpen, let look = design.look {
            let width = min(1000, max(0, Double(panelSize.width) - 32))
            DesignLookBar(design: design, tuning: design.tuning, look: look, rows: DesignLook.rows(width: width))
                .frame(width: width)
                .padding(.bottom, 16)
                .background(GeometryReader { proxy in
                    Color.clear.onAppear { lookHeight = Double(proxy.size.height) }.onChange(of: proxy.size.height) { _, height in lookHeight = Double(height) }
                })
        }
    }

    // MARK: an open page and the row under it (§8)

    /// The part of the tab an open page has, without the column beside it.
    var pageArea: CGSize {
        let column: CGFloat = design.focus == nil || design.trail != nil ? 0 : design.tool == "select" ? 240 : design.knobsShown ? 220 : 0
        return CGSize(width: max(0, panelSize.width - column), height: panelSize.height)
    }

    /// The group's other pages, unless History or Look takes their room or the tab is too low.
    func row(under frame: DesignFrame) -> [DesignStretch.Thumb] {
        guard !design.historyShown, !design.lookOpen, Double(panelSize.height) > DesignStretch.leastTab else { return [] }
        return DesignStretch.row(design.cards, of: frame.path, width: Double(pageArea.width))
    }

    func openPage(_ frame: DesignFrame) -> some View {
        let shown: Double = scale(for: frame)
        let others: [DesignStretch.Thumb] = row(under: frame)
        let clear: Bool = !others.isEmpty && DesignStretch.clear(height: Double(frame.height) * shown, tab: Double(panelSize.height))
        let area = CGSize(width: pageArea.width, height: max(0, pageArea.height - CGFloat(clear ? DesignStretch.rowHeight : 0)))
        return VStack(spacing: 0) {
            DesignFocusedFrame(design: design, frame: frame, session: session, scale: shown, area: area, cover: cover, atTop: clear)
            if clear { DesignPageRow(design: design, pages: others) }
        }
    }

    // MARK: tools

    /// The open page's tools take a line of their own when the tab is too narrow for one. They are named without their
    /// icons there, so they fit a narrow tab.
    var toolsBelow: Bool { toolsShown && panelSize.width > 0 && panelSize.width < 1160 }
    var toolsShown: Bool { design.focus != nil && design.variantsOf == nil }

    var toolRow: some View {
        VStack(spacing: 0) {
            mainTools
            if toolsBelow {
                HStack(spacing: 2) {
                    pageTools
                    Spacer(minLength: 0)
                    historyTool
                }
                .padding(.horizontal, 6).padding(.bottom, 8)
            }
        }
        .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
    }

    /// Select · Comment · Edit text · Draw · Knobs · Variants (design-live.md §3, §7).
    @ViewBuilder
    var pageTools: some View {
        toolButton(DesignWords.select, "cursorarrow.rays", on: design.tool == "select") { design.use(tool: "select") }
            .help("Select (S)")
        toolButton(DesignWords.comment, "text.bubble", on: design.tool == "comment") { design.use(tool: "comment") }
        toolButton(DesignWords.editText, "character.cursor.ibeam", on: design.tool == "text") { design.use(tool: "text") }
        toolButton(DesignWords.draw, "pencil.tip", on: design.tool == "draw") { design.use(tool: "draw") }
            .help("Draw (D)")
        toolButton(DesignWords.knobs, "slider.horizontal.3", on: design.knobsShown) {
            // Knobs and Look both set the tokens; one shows at a time.
            if !design.knobsShown, design.lookOpen { design.closeLook() }
            design.knobsShown.toggle()
        }
        toolButton(DesignWords.variants, "square.on.square", on: design.variantsAsking) { design.variantsAsking.toggle() }
            .disabled(model.running)
    }

    var historyTool: some View {
        toolButton(DesignWords.history, "clock.arrow.circlepath", on: design.historyShown) {
            design.unstretch()
            design.historyShown.toggle()
            if !design.historyShown { design.historyFile = nil; design.historyNow = false }
        }
    }

    /// `Desktop · Phone`: the sizes of the open page (design-canvas.md §8).
    @ViewBuilder
    func sizeSwitch(_ frame: DesignFrame) -> some View {
        let same: [DesignBoard.Card] = DesignStretch.sizes(design.cards, of: frame.path)
        if let current = same.first(where: { $0.path == frame.path })?.size {
            FilterSegments(options: same.compactMap(\.size), chosen: current, title: { $0 }) { size in
                if size != current, let card = same.first(where: { $0.size == size }) { design.open(card.path) }
            }
            .fixedSize()
        }
    }

    /// The frame size preset: the frame drawn at another size, to see it there; the file is not changed.
    func presets(_ frame: DesignFrame) -> some View {
        Menu {
            Button("\(frame.size)") { design.unstretch(); design.preset = nil }
            Divider()
            ForEach(Array(DesignFrame.presets.enumerated()), id: \.offset) { _, preset in
                Button("\(preset.name) · \(preset.width)×\(preset.height)") { design.unstretch(); design.preset = (preset.width, preset.height) }
            }
        } label: {
            Text(design.shown(frame).size).font(.system(size: 12)).monospacedDigit()
        }
        .menuStyle(.borderlessButton).fixedSize().foregroundStyle(Brand.muted)
        .help("Frame size")
    }

    /// `2 to match`, which opens the list, or `✓ All match`, once every page has been measured (§7).
    @ViewBuilder
    var matchTool: some View {
        if design.onBoard, design.matchReady, !model.running {
            if design.findings.isEmpty {
                Text(DesignMatch.allMatch).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize()
            } else {
                Button { design.matchShown.toggle() } label: {
                    Text(DesignMatch.count(design.findings.count)).font(.system(size: 12)).foregroundStyle(Brand.caution)
                        .padding(.horizontal, 6).frame(height: 26).contentShape(Rectangle())
                }
                .buttonStyle(.plain).fixedSize()
                .popover(isPresented: $design.matchShown, arrowEdge: .bottom) { DesignMatchList(design: design).environmentObject(model) }
            }
        }
    }

    /// By size · By page · Flow, the tools, and the card size or zoom; focused: ‹ and the view it came from, and the frame's name.
    var mainTools: some View {
        HStack(spacing: 8) {
            if design.focus != nil || design.variantsOf != nil {
                Button("‹ " + viewName) { design.open(nil) }.buttonStyle(LinkButtonStyle(size: 12))
                if let frame = design.focused {
                    Text(frame.name).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                    if design.variantsOf == nil { sizeSwitch(frame) }
                }
            } else {
                FilterSegments(options: [DesignWords.bySize, DesignWords.byPage, DesignWords.flow], chosen: viewName, title: { $0 }) {
                    design.flow = $0 == DesignWords.flow
                    if !design.flow { design.view = $0 == DesignWords.byPage ? .page : .size }
                    design.flowSource = nil; design.zoom = 0
                }
            }
            Spacer(minLength: 8)
            if toolsShown, !toolsBelow { pageTools }
            if let frame = design.focused, design.variantsOf == nil { presets(frame) }
            matchTool
            Menu {
                Button(DesignWords.makeSystem) { model.makeDesignSystem() }.disabled(model.running)
                Button(DesignWords.readFromProject) { model.readDesignSystem() }.disabled(model.running)
                if hasProposal { Button(DesignWords.openReview) { design.reviewing = true } }
                if design.state.systems.count > 1 {
                    Divider()
                    ForEach(design.state.systems, id: \.folder) { system in
                        Button((design.state.system?.folder == system.folder ? "✓ " : "") + system.name) { design.choose(system.folder) }
                    }
                }
            } label: {
                Image(systemName: "ellipsis").font(.system(size: 12))
            }
            .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().foregroundStyle(Brand.muted)
            .help("Design system")
            if design.onBoard {
                Slider(value: Binding(get: { design.layout(content.cards, in: panelSize).zoom }, set: { design.cardSize = $0 }), in: DesignModel.cardSizes)
                    .controlSize(.small).labelsHidden().frame(width: 96)
                    .help(DesignWords.cardSize).accessibilityLabel(DesignWords.cardSize)
            } else {
                Menu {
                    Button("Fit") { design.zoom = 0 }
                    Button("50%") { design.zoom = 0.5 }
                    Button("100%") { design.zoom = 1 }
                    Button("200%") { design.zoom = 2 }
                } label: {
                    Text("\(Int((design.zoom == 0 ? currentScale : design.zoom) * 100))%").font(.system(size: 12)).monospacedDigit()
                }
                .menuStyle(.borderlessButton).fixedSize().foregroundStyle(Brand.muted)
                .help("Zoom")
            }
            if toolsShown, !toolsBelow { historyTool }
            if design.look?.any == true {
                toolButton(DesignLook.title, "paintpalette", on: design.lookOpen) { if design.lookOpen { design.closeLook() } else { design.openLook() } }
            }
        }
        .padding(.horizontal, 12)
        .frame(height: 40)
    }

    /// The canvas view chosen, which ‹ goes back to.
    var viewName: String { design.flow ? DesignWords.flow : design.view == .page ? DesignWords.byPage : DesignWords.bySize }
    var content: DesignBoard.Content { design.content(generating: DesignChecks.generating(session)) }

    /// A proposal from Read it from this project waits for review (design-live.md §4).
    var hasProposal: Bool { (try? Workspace(path: session.workspace)).map(DesignProposal.exists) ?? false }

    func toolButton(_ title: String, _ icon: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            toolLabel(title, icon)
                .foregroundStyle(on ? Brand.ink : Brand.muted)
                .padding(.horizontal, 8).frame(height: 26)
                .background(on ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
    }

    @ViewBuilder
    func toolLabel(_ title: String, _ icon: String) -> some View {
        if toolsBelow { Text(title).font(.system(size: 12)).lineLimit(1).fixedSize() }
        else { Label(title, systemImage: icon).font(.system(size: 12)).labelStyle(.titleAndIcon).lineLimit(1).fixedSize() }
    }

    var empty: some View {
        VStack(spacing: 8) {
            PoseImage(pose: .listening, height: 64)
            Text(DesignWords.emptyTitle).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink)
            Text(DesignWords.emptyBody).font(.system(size: 13)).foregroundStyle(Brand.muted).multilineTextAlignment(.center).frame(maxWidth: 300)
            // Start a design (the primary button) beside Make a design system (run-fixes.md §6).
            HStack(spacing: 8) {
                AccentButton(title: DesignWords.startDesign) { model.startDesign() }
                Button(DesignWords.makeSystem) { model.makeDesignSystem() }.buttonStyle(ShellButtonStyle())
            }
            .disabled(model.running)
            .padding(.top, 6)
            Button(hasProposal ? DesignWords.openReview : DesignWords.readFromProject) {
                if hasProposal { design.reviewing = true } else { model.readDesignSystem() }
            }
            .buttonStyle(LinkButtonStyle(size: 12))
            .disabled(model.running && !hasProposal)
        }
        .padding(24)
    }

    var hint: some View {
        HStack(spacing: 8) {
            if !design.note.isEmpty {
                Text(design.note).foregroundStyle(Brand.ink)
                if let saved = design.saved {
                    Button(DesignWords.showInFolder) { NSWorkspace.shared.activateFileViewerSelecting([saved]) }.buttonStyle(LinkButtonStyle(size: 12))
                }
                Spacer(minLength: 4)
                Button { design.note = ""; design.saved = nil } label: { Image(systemName: "xmark").font(.system(size: 10)) }
                    .buttonStyle(.plain).foregroundStyle(Brand.muted).accessibilityLabel("Dismiss")
            } else {
                Text(hintText).lineLimit(1).truncationMode(.tail)
                Spacer(minLength: 0)
            }
        }
        .font(.system(size: 12)).foregroundStyle(Brand.muted)
        .padding(.horizontal, 12)
        .frame(height: 36)
        .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
    }

    var hintText: String {
        if design.exportShown { return DesignWords.exportHint }
        if let shown = design.variantsOf { return DesignWords.variantsHint(DesignState.name(of: shown)) }
        if design.historyShown, design.focus != nil { return DesignWords.historyHint }
        if design.focus != nil, design.tool == "select" { return DesignWords.selectHint }
        if design.focus != nil, design.tool == "draw" { return DesignWords.drawHint }
        if design.focus != nil { return DesignWords.focusedHint }
        if design.flow {
            let linked = !DesignCanvas.routes(content).isEmpty
            if !linked && (DesignChecks.generating(session) || !design.drafts.isEmpty) { return "Flow · Links appear as pages finish" }
            return linked ? "Flow · Click a link count to trace that page · F to fit" : "No links between these pages"
        }
        return DesignWords.boardHint
    }

    // MARK: zoom

    /// The scale that fits one frame in the panel: a focused frame, or the one Play shows.
    func fit(_ frame: DesignFrame) -> Double {
        if design.focus != nil, design.trail == nil {
            return DesignStretch.scale(width: frame.width, height: frame.height, tab: (Double(pageArea.width), Double(pageArea.height)), row: !row(under: frame).isEmpty, cover: cover)
        }
        let width = max(200.0, Double(panelSize.width) - 48)
        let height = max(200.0, Double(panelSize.height) - 48), wide = Double(frame.width)
        let tall = Double(design.previewHeight(frame))
        return min(1, width / wide, max(158 / wide, (height - 48) / tall))
    }

    func scale(for frame: DesignFrame) -> Double {
        var shown = design.zoom == 0 ? fit(frame) : design.zoom
        // While its handle is held a page gets smaller to stay in the tab, never larger.
        if let held = design.heldScale { shown = min(held, (Double(pageArea.width) - 64) / Double(max(1, frame.width))) }
        design.shownScale = shown
        return shown
    }

    var currentScale: Double {
        if design.focus == nil, design.flow, let map = DesignFlowMap(design, content: content, size: panelSize) { return map.scale }
        return (design.focused.map { design.shown($0) } ?? design.frames.first).map { scale(for: $0) } ?? 1
    }

    /// ⌘+scroll (⌃+scroll too on the cards) changes the card size or the zoom, and F fits, while the Design tab shows.
    func startMonitors() {
        guard scrollMonitor == nil else { return }
        let app = model
        // Local monitors run on the main thread.
        scrollMonitor = NSEvent.addLocalMonitorForEvents(matching: .scrollWheel) { [design] event in
            // Scrolling while a frame is drawn stops the canvas following it (design-live.md §0).
            guard !event.modifierFlags.isDisjoint(with: [.command, .control]) else {
                MainActor.assumeIsolated { if app.panel == "design", app.showChanges, design.drawing { design.userScrolled = true } }
                return event
            }
            let delta = event.scrollingDeltaY, precise = event.hasPreciseScrollingDeltas, command = event.modifierFlags.contains(.command)
            let used: Bool = MainActor.assumeIsolated {
                guard app.panel == "design", app.showChanges else { return false }
                if design.onBoard, design.trail == nil, !design.comparing, !design.reviewing {
                    if delta != 0 { design.resizeCards(by: exp(Double(delta) * (precise ? 0.005 : 0.05))) }
                    return true
                }
                guard command else { return false }
                let base = design.zoom == 0 ? design.shownScale : design.zoom
                design.zoom = min(4, max(0.05, base * (delta > 0 ? 1.1 : 1 / 1.1)))
                return true
            }
            return used ? nil : event
        }
        // F fits; S is Select and D is Draw on a focused frame; Space shuffles while Look is open; the left and right arrows
        // open the page beside an open one, or move its handle; Esc leaves Compare, Play, the review, a tool or Look.
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .keyUp]) { [design] event in
            let code = event.keyCode, repeated = event.type == .keyDown && event.isARepeat
            if event.type == .keyUp {
                // Hold for before, held with the keyboard.
                if code == 49 || code == 36 { MainActor.assumeIsolated { if design.lookPart == "before" { design.holdBefore(false) } } }
                return event
            }
            let key = event.charactersIgnoringModifiers?.lowercased() ?? ""
            let escape = code == 53
            let bar = code == 49 || code == 36, arrow = (123...126).contains(code)
            guard escape || bar || arrow || ["f", "s", "d"].contains(key), event.modifierFlags.intersection([.command, .control, .option]).isEmpty else { return event }
            let used: Bool = MainActor.assumeIsolated {
                guard app.panel == "design", app.showChanges, !(NSApp.keyWindow?.firstResponder is NSText) else { return false }
                if escape {
                    if design.trail != nil { design.trail = nil; return true }
                    if design.comparing { design.comparing = false; return true }
                    if design.reviewing { design.reviewing = false; return true }
                    if design.tool == "select" || design.tool == "draw" { design.use(tool: design.tool); design.selection = []; return true }
                    if design.lookOpen, design.tool == "none", !(NSApp.keyWindow is NSPanel) { design.closeLook(); return true }
                    return false
                }
                if bar || arrow {
                    // A list, the colour panel, the page itself and a control with the keyboard on it use these keys themselves.
                    let first = NSApp.keyWindow?.firstResponder
                    guard !(NSApp.keyWindow is NSPanel), !(first is WKWebView), !(first is NSControl), design.trail == nil, !design.comparing, !design.reviewing, design.tool == "none" else { return false }
                    return bar ? Self.barKey(design, space: code == 49, repeated: repeated) : Self.arrowKey(design, code)
                }
                // Keys typed into a frame (Edit text) stay there.
                guard !(NSApp.keyWindow?.firstResponder is WKWebView) || design.tool == "select" || design.tool == "draw" else { return false }
                switch key {
                case "f" where design.onBoard && design.trail == nil:
                    withAnimation(NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? nil : DesignCanvas.glide) { design.cardSize = nil }
                case "f": design.zoom = 0
                case "s" where design.focus != nil && design.variantsOf == nil && design.trail == nil: design.use(tool: "select")
                case "d" where design.focus != nil && design.variantsOf == nil && design.trail == nil: design.use(tool: "draw")
                default: return false
                }
                return true
            }
            return used ? nil : event
        }
    }

    /// Space shuffles while Look is open. On Hold for before, Space and Return hold; other controls keep their own keys.
    private static func barKey(_ design: DesignModel, space: Bool, repeated: Bool) -> Bool {
        guard design.lookOpen else { return false }
        if design.lookPart == "before" {
            if design.tuning.state.changed { design.holdBefore(true) }
            return true
        }
        guard space, design.lookPart == nil else { return false }
        if !repeated { design.shuffleLook() }
        return true
    }

    private static func arrowKey(_ design: DesignModel, _ code: UInt16) -> Bool {
        guard let path = design.focus, design.variantsOf == nil, let own = design.focused else { return false }
        let forward = code == 124 || code == 126
        if design.gripFocused, design.stretches(own) {
            design.setStretch(Double(design.shown(own).width) + (forward ? DesignStretch.step : -DesignStretch.step))
            return true
        }
        guard code == 123 || code == 124, design.lookPart == nil, let next = DesignStretch.neighbour(design.cards, of: path, by: forward ? 1 : -1) else { return false }
        design.open(next)
        return true
    }

    func stopMonitors() {
        if let scrollMonitor { NSEvent.removeMonitor(scrollMonitor) }
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        scrollMonitor = nil; keyMonitor = nil
    }
}

// MARK: canvas

/// The canvas (design-canvas.md §2): cards By size or By page, or Flow's one-hop view of the selected page’s outgoing
/// links. Every frame keeps its one tile in all three, so changing the view moves cards and reloads no page.
struct DesignCanvas: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let session: Session
    let activity: Activity?
    /// What the Look bar covers from below: the canvas scrolls that much further.
    var cover: Double = 0
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    static let glide = Animation.timingCurve(0.2, 0.8, 0.2, 1, duration: 0.5)

    /// Each page's links to other pages, once per destination.
    static func routes(_ content: DesignBoard.Content) -> [String: [DesignLinks.Link]] {
        let paths = Set(content.frames.map(\.path))
        return Dictionary(grouping: content.links.filter { $0.from != $0.to && ($0.missing || paths.contains($0.to)) }, by: \.from).mapValues { items in
            var seen = Set<String>()
            return items.filter { seen.insert($0.to).inserted }
        }
    }

    /// What makes cards move: another view or another set, not a resized window or a dragged slider.
    private struct Moves: Equatable {
        var view: DesignBoard.View
        var source: String?
        var cards: [DesignBoard.Card]
    }

    var body: some View {
        let content = design.content(generating: DesignChecks.generating(session))
        let routes = Self.routes(content)
        let cards = Dictionary(content.cards.map { ($0.path, $0) }, uniquingKeysWith: { first, _ in first })
        GeometryReader { proxy in
            let board = design.layout(content.cards, in: proxy.size)
            let map = design.flow ? DesignFlowMap(design, content: content, size: proxy.size, checked: { check($0) != nil }) : nil
            ScrollViewReader { reader in
                ScrollView(map == nil ? Axis.Set.vertical : [.horizontal, .vertical]) {
                    DesignSpots(size: map?.size ?? CGSize(width: proxy.size.width, height: board.height)) {
                        if map == nil { boardParts(board, cards: content.cards, width: Double(proxy.size.width)) }
                        ForEach(content.frames) { frame in
                            let box = map?.boxes[frame.path] ?? board.boxes[frame.path] ?? DesignBoard.Box(x: 0, y: 0, w: 160, h: 100)
                            // A page Flow leaves out stays loaded, unseen.
                            let shown = map == nil || map?.boxes[frame.path] != nil
                            tile(frame, card: cards[frame.path], box: box, map: map, links: routes[frame.path]?.count ?? 0)
                                .id(frame.path)
                                .opacity(shown ? 1 : 0)
                                .allowsHitTesting(shown)
                                .accessibilityHidden(!shown)
                                .spot(box.x, box.y - DesignTile.header)
                        }
                        if let map { missingPages(map) }
                    }
                    .overlayPreferenceValue(DesignTileBounds.self) { bounds in
                        if let map { GeometryReader { space in DesignConnections(links: map.edges, bounds: bounds, proxy: space) } }
                    }
                    .animation(reduceMotion ? nil : Self.glide, value: Moves(view: design.view, source: map?.source.path, cards: content.cards))
                    .padding(.bottom, cover)
                }
                // The canvas follows the frame being drawn unless the user scrolled (design-live.md §0).
                .onChange(of: design.lastDrafted) { _, path in
                    guard let path, !design.userScrolled else { return }
                    withAnimation(reduceMotion ? nil : .easeOut(duration: 0.25)) { reader.scrollTo(path, anchor: map == nil ? nil : .center) }
                }
                // The Match list opens: the first page it outlines comes into view.
                .onChange(of: design.matchShown) { _, shown in
                    guard shown, let first = design.findings.first?.odd.first else { return }
                    withAnimation(reduceMotion ? nil : .easeOut(duration: 0.25)) { reader.scrollTo(first, anchor: nil) }
                }
            }
        }
        .background(Brand.background)
    }

    /// By size and By page's headings, empty places and promised frames.
    @ViewBuilder
    private func boardParts(_ board: DesignBoard.Layout, cards: [DesignBoard.Card], width: Double) -> some View {
        ForEach(board.heads, id: \.key) { head in
            heading(head, width: room(head, in: board, width: width)).spot(head.x, head.y)
        }
        ForEach(board.slots) { slot in
            DesignSlotButton(slot: slot) { model.drawMissing(slot.size, page: slot.page) }
                .disabled(model.running)
                .spot(slot.box.x, slot.box.y)
        }
        ForEach(cards.filter(\.waiting), id: \.path) { card in
            if let box = board.boxes[card.path] { place(card, box: box).spot(box.x, box.y - DesignTile.header) }
        }
    }

    /// Flow's links to pages that do not exist.
    private func missingPages(_ map: DesignFlowMap) -> some View {
        ForEach(map.edges.filter { map.missing[$0.to] != nil }, id: \.to) { edge in
            if let box = map.missing[edge.to] {
                Text("Missing · " + DesignState.name(of: edge.to)).font(.caption).foregroundStyle(Brand.critical)
                    .frame(width: box.w, height: box.h)
                    .anchorPreference(key: DesignTileBounds.self, value: .bounds) { [edge.to: $0] }
                    .spot(box.x, box.y)
            }
        }
    }

    private func check(_ path: String) -> DesignFrameCheck? {
        DesignChecks.caption(session, frame: path, workspace: try? Workspace(path: session.workspace), activity: activity)
    }

    private func tile(_ frame: DesignFrame, card: DesignBoard.Card?, box: DesignBoard.Box, map: DesignFlowMap?, links: Int) -> some View {
        let source = map?.source.path == frame.path
        return DesignTile(design: design, frame: frame, title: map == nil ? card?.title ?? frame.name : frame.name, width: box.w, height: box.h,
                          check: check(frame.path), links: source ? 0 : links, source: source, onBoard: map == nil,
                          titled: map != nil || design.view == .size || card?.size == nil, sized: card?.size != nil, odd: map == nil && design.odd.contains(frame.path))
    }

    /// How wide a heading may be: up to the next one on its row.
    private func room(_ head: DesignBoard.Head, in board: DesignBoard.Layout, width: Double) -> Double {
        let next = board.heads.filter { $0.y == head.y && $0.x > head.x }.map(\.x).min()
        return max(40, (next.map { $0 - 8 } ?? width - 24) - head.x)
    }

    /// `Phone  2 of 9 pages  Draw the other 7`, or a page's title in By page.
    private func heading(_ head: DesignBoard.Head, width: Double) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 9) {
            Text(head.title).font(.system(size: 14.5, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
                .accessibilityAddTraits(.isHeader)
            if head.count > 0 {
                Text(DesignWords.count(head.count, head.unit, of: head.of)).font(.system(size: 12.5)).foregroundStyle(Brand.muted).fixedSize()
            }
            if let size = head.draw, !model.running {
                Button(DesignWords.drawOther(head.of - head.count)) { model.drawMissing(size) }.buttonStyle(LinkButtonStyle(size: 12.5)).fixedSize()
            }
        }
        .frame(width: width, height: 24, alignment: .leading)
    }

    /// A frame a run has promised: its title over a dashed card (§4).
    private func place(_ card: DesignBoard.Card, box: DesignBoard.Box) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(design.view == .page && card.size != nil ? "" : card.title)
                .font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
                .frame(width: box.w, height: DesignTile.header - 6, alignment: .leading)
            RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, style: StrokeStyle(lineWidth: 1.5, dash: [5, 4]))
                .frame(width: box.w, height: box.h)
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(card.title)
    }
}

/// Flow: the source page beside the pages it links to, each at one scale that fits the panel.
@MainActor
struct DesignFlowMap {
    let source: DesignFrame
    let edges: [DesignLinks.Link]
    /// The source's scale.
    let scale: Double
    private(set) var boxes: [String: DesignBoard.Box] = [:]
    private(set) var missing: [String: DesignBoard.Box] = [:]
    let size: CGSize

    /// Nil when no page links to another. `checked` says which tiles have a line under them.
    init?(_ design: DesignModel, content: DesignBoard.Content, size: CGSize, checked: (String) -> Bool = { _ in false }) {
        let routes = DesignCanvas.routes(content)
        let start = DesignPlay.start(design.state)?.path
        let linked = content.frames.filter { routes[$0.path] != nil }
        guard let source = linked.first(where: { $0.path == design.flowSource }) ?? linked.first(where: { $0.path == start }) ?? linked.first,
              let edges = routes[source.path] else { return nil }
        let targets: [DesignFrame?] = edges.map { edge in edge.missing ? nil : content.frames.first { $0.path == edge.to } }
        let lane = min(260.0, max(112.0, Double(size.width) * 0.28))
        let width = max(200.0, Double(size.width) - lane - 48)
        let height = max(180.0, Double(size.height) - 88)
        let fitted = min(1, width * 0.58 / Double(source.width), max(148 / Double(source.width), height / Double(design.previewHeight(source))))
        let scale = design.zoom > 0 ? design.zoom : fitted
        let aspect = targets.compactMap { $0 }.reduce(0.0) { $0 + Double(design.previewHeight($1)) / Double($1.width) }
        let targetWidth = min(width * 0.42, max(112, (height - Double(edges.count - 1) * 52) / max(0.1, aspect)))
        typealias Part = (w: Double, h: Double, all: Double)
        func tile(_ frame: DesignFrame, _ scale: Double) -> Part {
            let h = Double(design.previewHeight(frame)) * scale
            return (Double(frame.width) * scale, h, DesignTile.header + h + (checked(frame.path) ? DesignTile.footer : 0))
        }
        let root = tile(source, scale)
        let column: [Part] = targets.map { target in
            guard let target else { return (targetWidth, 72, 72) }
            return tile(target, min(scale, targetWidth / Double(target.width)))
        }
        let stack = column.reduce(Double(edges.count - 1) * 24) { $0 + $1.all }, total = max(root.all, stack)
        let x = 24 + max(root.w, DesignTile.narrowest) + lane
        var boxes = [source.path: DesignBoard.Box(x: 24, y: 24 + (total - root.all) / 2 + DesignTile.header, w: root.w, h: root.h)]
        var missing: [String: DesignBoard.Box] = [:]
        var y = 24 + (total - stack) / 2
        for (index, part) in column.enumerated() {
            if let target = targets[index] {
                boxes[target.path] = DesignBoard.Box(x: x, y: y + DesignTile.header, w: part.w, h: part.h)
            } else { missing[edges[index].to] = DesignBoard.Box(x: x, y: y, w: part.w, h: part.h) }
            y += part.all + 24
        }
        self.source = source; self.edges = edges; self.scale = scale; self.boxes = boxes; self.missing = missing
        self.size = CGSize(width: x + max(DesignTile.narrowest, column.map(\.w).max() ?? 0) + 24, height: total + 48)
        design.shownScale = scale
    }
}

/// One frame on the canvas. A card shows its page's first screen, shaded when more follows, and glides through the
/// page while the pointer rests on it; Flow shows whole pages.
struct DesignTile: View {
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    let title: String
    let width: Double
    let height: Double
    let check: DesignFrameCheck?
    let links: Int
    let source: Bool
    let onBoard: Bool
    let titled: Bool
    /// A page at a size, whose parts Match compares.
    let sized: Bool
    /// One of the pages in the open Match list.
    let odd: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var pointed = false

    /// The caption above the page with its gap, the line Flow has under it with its gap, and Flow's narrowest tile.
    static let header = 28.0, footer = 22.0, narrowest = 108.0

    var body: some View {
        let live = design.drafts[frame.path] != nil
        let goesOn = onBoard && !live && Double(design.previewHeight(frame)) > height * Double(frame.width) / max(1, width) + 8
        let outlined = live || source || (onBoard && pointed)
        VStack(alignment: .leading, spacing: 6) {
            caption(live)
                .frame(width: onBoard ? width : max(width, Self.narrowest), height: Self.header - 6)
                .help("\(frame.path) · \(frame.size)" + (check.map { " · " + $0.captionText } ?? ""))
            DesignFrameView(design: design, frame: frame, scale: width / Double(max(1, frame.width)), interactive: false,
                            fullPage: !(onBoard && live), card: true, gliding: goesOn && pointed && !reduceMotion, measured: sized && !live)
                .frame(width: width, height: height)
                .clipShape(RoundedRectangle(cornerRadius: 4))
                .overlay(alignment: .bottom) {
                    LinearGradient(colors: [.clear, .black.opacity(0.38)], startPoint: .top, endPoint: .bottom)
                        .frame(height: min(22, height))
                        .clipShape(UnevenRoundedRectangle(bottomLeadingRadius: 4, bottomTrailingRadius: 4))
                        .opacity(goesOn && !pointed ? 1 : 0)
                        .animation(reduceMotion ? nil : .easeOut(duration: 0.2), value: pointed)
                }
                .overlay(RoundedRectangle(cornerRadius: 4).stroke(outlined ? Brand.accent : odd ? Brand.caution : Brand.seam, lineWidth: outlined || odd ? 2 : 1))
                .overlay { if live, let note = design.stylesNote(frame.path) { DesignStylesNote(text: note) } }
                .overlay(alignment: .top) { if live { DesignDrawingBar().padding(.horizontal, 2).padding(.top, 2) } }
                .overlay { Color.clear.contentShape(Rectangle()).onTapGesture { design.open(frame.path) }.onHover { pointed = $0 } }
                .anchorPreference(key: DesignTileBounds.self, value: .bounds) { [frame.path: $0] }
                .accessibilityAddTraits(.isButton)
                .accessibilityLabel("\(title), \(frame.size)")
            if !onBoard, !live, let check { DesignFrameCheckLine(check: check, frame: frame.path).frame(height: Self.footer - 6) }
        }
    }

    /// The title, then issues or what Mason is doing, then the link count. By page names the set, so only the state shows.
    private func caption(_ live: Bool) -> some View {
        HStack(spacing: 5) {
            if titled {
                Text(live ? DesignWords.drawingLive(frame.name, lines: design.draftLines[frame.path] ?? 0) : title)
                    .font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(onBoard ? .tail : .middle)
            }
            Spacer(minLength: 0)
            if onBoard, !live, let check, check.caption != .checked, check.activity != nil || check.viewed != nil {
                DesignFrameCheckLine(check: check, frame: frame.path).fixedSize()
            }
            if titled, links > 0 {
                Button("\(links) " + (links == 1 ? "link" : "links")) {
                    design.flowSource = frame.path; design.flow = true; design.zoom = 0
                }
                .buttonStyle(LinkButtonStyle(size: 11)).fixedSize().help("Show links from \(frame.name)")
            }
        }
    }
}

/// `Draw phone`: a page's empty place at a size the project has (§5).
struct DesignSlotButton: View {
    let slot: DesignBoard.Slot
    let draw: () -> Void
    @Environment(\.isEnabled) private var enabled
    @State private var pointed = false

    var body: some View {
        let color = pointed && enabled ? Brand.accent : Brand.muted
        Button(action: draw) {
            Text(slot.box.w >= 56 ? DesignWords.drawSize(slot.size) : "+")
                .font(.system(size: 12.5)).foregroundStyle(color).multilineTextAlignment(.center).padding(4)
                .frame(width: slot.box.w, height: slot.box.h)
                .overlay(RoundedRectangle(cornerRadius: 4).stroke(pointed && enabled ? Brand.accent : Brand.seam, style: StrokeStyle(lineWidth: 1.5, dash: [5, 4])))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { pointed = $0 }
        .accessibilityLabel(DesignWords.drawSize(slot.size) + " " + slot.page)
    }
}

/// One frame alone, at the focused scale, with its numbered comment pins and the comment popover.
struct DesignFocusedFrame: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    let session: Session
    let scale: Double
    /// The room the page has, what the Look bar covers of it, and whether the page stands at its top.
    let area: CGSize
    let cover: Double
    let atTop: Bool
    @State private var note = ""

    /// Waiting comments, and the ones the running request answers until it ends.
    var pins: [ReviewComment] { DesignState.pins(session, frame: frame.path, running: model.runningHere) }
    /// The marks drawn on this frame, waiting for the next message.
    var marks: [DesignMark] { session.designState.marks.filter { $0.frame == frame.path } }

    var body: some View {
        ScrollView([.horizontal, .vertical]) {
            VStack(spacing: 8) {
                page
                caption
            }
            .padding(.horizontal, 24).padding(.top, 24).padding(.bottom, atTop ? 10 : 24)
            .frame(minWidth: area.width, minHeight: max(0, area.height - CGFloat(cover)), alignment: atTop ? .top : .center)
            .padding(.bottom, cover)
        }
        .background(Brand.background)
    }

    /// `home.html · 390×900 · runs 116 px off the edge`, and what Mason checked.
    var caption: some View {
        let stretched: Bool = design.stretch != nil
        let note: String? = design.stretches(frame) ? DesignStretch.note(over: design.pageOver, stretched: stretched) : nil
        let check: DesignFrameCheck? = DesignChecks.caption(session, frame: frame.path, workspace: try? Workspace(path: session.workspace),
                                                            activity: model.runningHere ? model.liveActivities.last : nil)
        return HStack(spacing: 5) {
            Text(DesignWords.under(frame)).foregroundStyle(Brand.muted)
            if let note {
                Text("·").foregroundStyle(Brand.muted)
                Text(note).foregroundStyle(design.pageOver > 1 ? Brand.caution : Brand.muted)
            }
            if let check {
                Text("·").foregroundStyle(Brand.muted)
                DesignFrameCheckLine(check: check, frame: frame.path)
            }
        }
        .font(.system(size: 12)).monospacedDigit().lineLimit(1).fixedSize()
    }

    var page: some View {
        DesignFrameView(design: design, frame: frame, scale: scale, interactive: true)
                // A view of its own for each page: what is picked in it belongs to that page.
                .id(frame.path)
                .frame(width: Double(frame.width) * scale, height: Double(frame.height) * scale)
                .clipShape(RoundedRectangle(cornerRadius: 4))
                .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
                // Draw: marks over the frame, not part of it (design-live.md §7).
                .overlay {
                    if design.tool == "draw" || !marks.isEmpty { DesignDrawOverlay(design: design, frame: frame, scale: scale, marks: marks) }
                }
                .overlay(alignment: .topLeading) {
                    if design.tool == "draw" { DesignDrawTools(design: design).padding(8) }
                }
                .overlay(alignment: .topLeading) {
                    ZStack(alignment: .topLeading) {
                        ForEach(Array(pins.enumerated()), id: \.element.id) { index, pin in
                            pinView(index + 1).offset(x: (pin.x ?? 0) * scale - 10, y: (pin.y ?? 0) * scale - 10).help(pin.note)
                        }
                        if let pick = design.picking, pick.frame == frame.path {
                            pinView(pins.count + 1).offset(x: pick.x * scale - 10, y: pick.y * scale - 10)
                            popover(pick).offset(x: min(pick.x * scale + 14, max(0, Double(frame.width) * scale - 280)), y: pick.y * scale + 14)
                        }
                    }
                }
                .overlay(alignment: .trailing) {
                    if design.stretches(frame) { DesignGrip(design: design, frame: frame, scale: scale).offset(x: 28) }
                }
    }

    func pinView(_ number: Int) -> some View {
        Text("\(number)").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.onAccent)
            .frame(width: 20, height: 20).background(Brand.accent, in: Circle())
            .overlay(Circle().stroke(Brand.surface, lineWidth: 1.5))
    }

    /// `Comment on {description}`, the note, Cancel and Add.
    func popover(_ pick: DesignModel.Pick) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(DesignWords.commentOn(pick.description)).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
            TextField("", text: $note, axis: .vertical).textFieldStyle(.roundedBorder).lineLimit(1...4)
                .onSubmit { add(pick) }
            HStack(spacing: 8) {
                Spacer()
                Button(DesignWords.cancel) { note = ""; design.picking = nil }.buttonStyle(ShellButtonStyle())
                Button(DesignWords.add) { add(pick) }.buttonStyle(ShellButtonStyle(primary: true))
                    .disabled(note.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(12)
        .frame(width: 260)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
        .shadow(color: .black.opacity(0.12), radius: 8, y: 3)
    }

    func add(_ pick: DesignModel.Pick) {
        model.addDesignComment(pick, note: note)
        note = ""
    }
}

// MARK: Stretch (design-canvas.md §8)

/// The handle at an open page's right edge: dragged, or moved by the arrow keys; a double click puts the page back.
struct DesignGrip: View {
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    let scale: Double
    @FocusState private var focused: Bool
    @State private var pointed = false
    /// The page's width when the handle was taken, and the scale it had then.
    @State private var held: (width: Double, scale: Double)? = nil

    var body: some View {
        let lit: Bool = pointed || focused || held != nil
        Capsule().fill(Brand.accent).opacity(lit ? 1 : 0.55)
            .frame(width: 12, height: 72)
            .overlay { if focused { Capsule().stroke(Brand.ink, lineWidth: 1.5).padding(-3) } }
            .frame(width: 28, height: 96)
            .contentShape(Rectangle())
            .focusable()
            .focusEffectDisabled()
            .focused($focused)
            .onChange(of: focused) { _, on in design.gripFocused = on }
            .onHover { on in
                guard pointed != on else { return }
                pointed = on
                if on { NSCursor.resizeLeftRight.push() } else { NSCursor.pop() }
            }
            .onDisappear {
                if pointed { NSCursor.pop() }
                if held != nil { design.heldScale = nil }
            }
            // The page stays in the middle, so its edge moves half as far as its width grows.
            .gesture(DragGesture(minimumDistance: 1, coordinateSpace: .global)
                .onChanged { value in
                    let from: (width: Double, scale: Double) = held ?? (width: Double(frame.width), scale: scale)
                    if held == nil { held = from; design.heldScale = scale; focused = true }
                    design.setStretch(from.width + Double(value.translation.width) * 2 / max(0.01, from.scale))
                }
                .onEnded { _ in held = nil; design.heldScale = nil })
            .simultaneousGesture(TapGesture(count: 2).onEnded { design.unstretch() })
            .simultaneousGesture(TapGesture().onEnded { focused = true })
            .help(DesignStretch.handle)
            .accessibilityElement()
            .accessibilityLabel(DesignStretch.handle)
            .accessibilityValue("\(frame.width)")
            .accessibilityAdjustableAction { direction in
                let step: Double = direction == .increment ? DesignStretch.step : -DesignStretch.step
                design.setStretch(Double(frame.width) + step)
            }
    }
}

/// The group's other pages in one row under an open one; a click opens one.
struct DesignPageRow: View {
    @ObservedObject var design: DesignModel
    let pages: [DesignStretch.Thumb]

    var body: some View {
        HStack(spacing: DesignStretch.between) {
            ForEach(pages) { page in
                if let frame = design.state.frame(page.card.path) { DesignThumb(design: design, frame: frame, title: page.card.title, width: page.width) }
            }
        }
        .frame(maxWidth: .infinity)
        .frame(height: DesignStretch.rowHeight)
        .background(Brand.background)
    }
}

struct DesignThumb: View {
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    let title: String
    let width: Double
    @State private var pointed = false

    var body: some View {
        DesignFrameView(design: design, frame: frame, scale: width / Double(max(1, frame.width)), interactive: false, card: true)
            .frame(width: width, height: DesignStretch.thumb)
            .clipShape(RoundedRectangle(cornerRadius: 4))
            .overlay(RoundedRectangle(cornerRadius: 4).stroke(pointed ? Brand.accent : Brand.seam, lineWidth: pointed ? 2 : 1))
            .overlay { Color.clear.contentShape(Rectangle()).onTapGesture { design.open(frame.path) }.onHover { pointed = $0 } }
            .help("\(frame.path) · \(frame.size)")
            .accessibilityElement()
            .accessibilityAddTraits(.isButton)
            .accessibilityLabel(title)
            .accessibilityAction { design.open(frame.path) }
    }
}

// MARK: a frame in a sandboxed web view

/// A frame drawn in its own web view, as Preview draws pages: nothing persists, nothing loads from anywhere but
/// this computer. The page is laid out at the frame's size and zoomed to the scale.
struct DesignFrameView: NSViewRepresentable {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    let scale: Double
    let interactive: Bool
    /// Play: links post where they go instead of navigating (design-live.md §8).
    var playing = false
    var fullPage = false
    /// A card: the view shows the top of the page, as much as its height holds, and `gliding` moves the page to its end.
    var card = false
    var gliding = false
    /// Says what the page's shared parts measure once it has loaded (design-canvas.md §7).
    var measured = false
    /// Follows the Look bar. The thread's small picture and Play show the files as they are.
    var looks = true

    func makeNSView(context: Context) -> FrameHost {
        let host = FrameHost(web: FrameWebView(interactive: interactive, playing: playing), interactive: interactive)
        host.web.onMessage = { [weak model] text in
            guard let model, let message = DesignFrameScript.message(text) else { return }
            switch message {
            case .pick(let selector, let text, let description, let x, let y):
                model.design.picking = DesignModel.Pick(frame: frame.path, selector: selector, text: text, description: description, x: x, y: y)
            case .text(let selector, let description, let old, let new, let x, let y):
                model.designTextChanged(frame: frame.path, selector: selector, description: description, old: old, new: new, x: x, y: y)
            case .select(let items):
                model.design.selection = items
            case .follow(let href):
                model.followPlay(href)
            }
        }
        let path = frame.path
        host.web.onLook = { [weak design] message in
            guard let design else { return }
            switch message {
            case .parts(let parts): design.measured(path, parts)
            case .over(let over, let width): if design.focus == path, let own = design.focused, design.shown(own).width == width { design.pageOver = over }
            }
        }
        if looks, !playing { design.follow(host) }
        return host
    }

    func updateNSView(_ host: FrameHost, context: Context) {
        // The page is laid out at the frame's real size and the view is scaled, so computed values and media
        // queries see the real width at any zoom (no page zoom, no minimum font size).
        let height = fullPage ? design.previewHeight(frame) : frame.height
        host.card = card
        host.frameSize = NSSize(width: max(1, frame.width), height: max(1, height))
        host.glide(gliding)
        if fullPage, frame.kind == .page {
            let path = frame.path, project = design.workspace
            host.web.onHeight = { [weak design] measured in
                guard let design, design.workspace == project, design.pageHeights[path] != measured else { return }
                design.pageHeights[path] = measured
            }
        } else { host.web.onHeight = nil }
        let view = host.web
        view.firstScreen = measured ? frame.height : nil
        view.markColor = Brand.markHex
        if interactive, !playing {
            design.focusedView = view
            view.tool = design.tool == "draw" ? "none" : design.tool
            for knob in design.knobs() { if let value = design.knobValues[knob.id] { view.knobs[knob.variable] = value } }
            // Pending adjustments stay on the frame across redraws, unless Before is showing.
            view.styles = design.showingBefore ? [] : model.designAdjustments.filter { $0.frame == frame.path }
            // History: a version shown in place of the frame, until Now or Before/After shows the frame again (§5).
            if let file = design.historyFile, !design.historyNow, design.focus == frame.path, let text = design.versionText(file) {
                view.show(version: text, key: file, base: design.address(of: frame.path))
                return
            }
        }
        if let draft = design.drafts[frame.path] {
            view.show(draft: draft, base: design.address(of: frame.path))
        } else if let address = design.address(of: frame.path) {
            view.show(address)
        }
    }

    static func dismantleNSView(_ host: FrameHost, coordinator: ()) { host.stopGliding(); host.web.stopLoading() }
}

/// Holds a frame's web view at the frame's real size and scales it to the size SwiftUI gives: the host's bounds are
/// the frame's size, so AppKit scales both the drawing and the clicks. A card's bounds are as wide as the frame and as
/// high as its shape allows, so it shows the top of a page that goes on below.
final class FrameHost: NSView {
    let web: FrameWebView
    private let interactive: Bool
    var frameSize = NSSize(width: 1440, height: 900) { didSet { if frameSize != oldValue { needsLayout = true } } }

    var card = false { didSet { if card != oldValue { needsLayout = true } } }

    init(web: FrameWebView, interactive: Bool) {
        self.web = web
        self.interactive = interactive
        super.init(frame: .zero)
        wantsLayer = true
        layer?.masksToBounds = true
        addSubview(web)
    }

    required init?(coder: NSCoder) { nil }

    override var isFlipped: Bool { true }

    /// The part of the page that shows, in the page's own points.
    private var shownSize: NSSize {
        guard card, frame.width > 0, frame.height > 0 else { return frameSize }
        return NSSize(width: frameSize.width, height: frameSize.width * frame.height / frame.width)
    }

    override func layout() {
        super.layout()
        if bounds.size != shownSize { setBoundsSize(shownSize) }
        web.frame = NSRect(origin: NSPoint(x: 0, y: -shift), size: frameSize)
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        setBoundsSize(shownSize)
    }

    // MARK: gliding (design-canvas.md §2)

    /// How far the page has moved up, in its own points.
    private var shift: CGFloat = 0 { didSet { web.setFrameOrigin(NSPoint(x: 0, y: -shift)) } }
    private var gliding = false
    private var move: (from: CGFloat, to: CGFloat, start: CFTimeInterval, seconds: Double)?
    private var link: CADisplayLink?

    /// After a quarter of a second the page glides to its end at a steady 150 points a second; back at once when it stops.
    func glide(_ on: Bool) {
        guard on != gliding else { return }
        gliding = on
        let rest = max(0, frameSize.height - shownSize.height)
        if on, rest < 8 { return }
        let seconds = on ? max(1.2, Double(rest * frame.width / frameSize.width) / 150) : 0.4
        move = (shift, on ? rest : 0, CACurrentMediaTime() + (on ? 0.25 : 0), seconds)
        if link == nil {
            let made = displayLink(target: self, selector: #selector(step(_:)))
            made.add(to: .main, forMode: .common)
            link = made
        }
    }

    @objc private func step(_ sender: CADisplayLink) {
        guard let move else { stopGliding(); return }
        let part = min(1, max(0, (CACurrentMediaTime() - move.start) / move.seconds))
        let along = gliding ? part : 1 - pow(1 - part, 3)
        shift = move.from + (move.to - move.from) * CGFloat(along)
        if part == 1 { stopGliding() }
    }

    /// How far this frame's middle is from the middle of what shows of the canvas, in points: where a shuffle has reached.
    var fromMiddle: CGPoint {
        guard let around = enclosingScrollView ?? superview else { return .zero }
        let own = convert(NSPoint(x: bounds.midX, y: bounds.midY), to: nil), middle = around.convert(NSPoint(x: around.bounds.midX, y: around.bounds.midY), to: nil)
        return CGPoint(x: own.x - middle.x, y: own.y - middle.y)
    }

    /// Ends the movement where it is; the display link holds this view until then.
    func stopGliding() { link?.invalidate(); link = nil; move = nil }

    /// Tiles pass clicks to the canvas, which focuses the frame.
    override func hitTest(_ point: NSPoint) -> NSView? { interactive ? super.hitTest(point) : nil }
}

/// The web view behind a frame. A canvas tile takes no clicks; the focused frame runs the Comment and Edit text
/// script and the live knob values.
final class FrameWebView: WKWebView, WKScriptMessageHandler, WKNavigationDelegate {
    var onMessage: ((String) -> Void)?
    var tool = "none" { didSet { if tool != oldValue { run(DesignFrameScript.use(tool)) } } }
    /// Knob values set live, applied again after each load.
    var knobs: [String: String] = [:]
    /// Select's pending adjustments, applied again after each load. Ones that leave (another session, Undo, Before) come
    /// off the frame at once.
    var styles: [DesignAdjustment] = [] {
        didSet {
            guard styles != oldValue else { return }
            for gone in oldValue where !styles.contains(where: { $0.selector == gone.selector && $0.property == gone.property }) {
                run(DesignFrameScript.unstyle(gone.selector, gone.property))
            }
            for change in styles where !oldValue.contains(change) { run(DesignFrameScript.style(change.selector, change.property, change.written)) }
        }
    }
    /// The theme family's light-mode accent for Select's outline.
    var markColor = "" { didSet { if markColor != oldValue { run(DesignFrameScript.accent(markColor)) } } }
    private let interactive: Bool
    private let playing: Bool
    var onHeight: ((Int) -> Void)?
    /// Look's values on this page, applied again after each load (design-canvas.md §6).
    var look: [DesignLook.Value] = []
    var onLook: ((DesignLookScript.Message) -> Void)?
    /// The height of the page's first screen when Match measures it; nil otherwise.
    var firstScreen: Int? { didSet { if firstScreen != oldValue { measure() } } }
    private var measured = false
    private var shown = ""
    private var lastDraft = Date.distantPast

    init(interactive: Bool, playing: Bool = false) {
        self.interactive = interactive
        self.playing = playing
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.userContentController.addUserScript(WKUserScript(source: playing ? DesignPlay.script : DesignFrameScript.source, injectionTime: .atDocumentStart, forMainFrameOnly: true))
        configuration.userContentController.addUserScript(WKUserScript(source: DesignLookScript.bars + (playing ? "" : DesignLookScript.source), injectionTime: .atDocumentStart, forMainFrameOnly: true))
        super.init(frame: .zero, configuration: configuration)
        configuration.userContentController.add(WeakHandler(self), name: "mason")
        // A frame may load only from this computer (design-tools.md §6).
        WKContentRuleListStore.default().compileContentRuleList(forIdentifier: "mason-loopback-only", encodedContentRuleList: SitePreview.loopbackOnly) { [weak self] rules, _ in
            if let rules { self?.configuration.userContentController.add(rules) }
        }
        navigationDelegate = self
    }

    required init?(coder: NSCoder) { nil }

    /// Tiles pass clicks to the canvas, which focuses the frame.
    override func hitTest(_ point: NSPoint) -> NSView? { interactive ? super.hitTest(point) : nil }

    func show(_ url: URL) {
        guard url.absoluteString != shown else { return }
        shown = url.absoluteString
        redraw { [weak self] in _ = self?.load(URLRequest(url: url)) }
    }

    /// The frame's text so far, drawn at most a few times a second while the model writes it.
    /// A saved version of the frame, shown once per version.
    func show(version text: String, key: String, base: URL?) {
        guard shown != "version:" + key else { return }
        shown = "version:" + key
        redraw { [weak self] in _ = self?.loadHTMLString(text, baseURL: base) }
    }

    func show(draft: String, base: URL?) {
        guard Date().timeIntervalSince(lastDraft) > DesignLive.redraw else { return }
        lastDraft = Date()
        shown = ""
        redraw { [weak self] in _ = self?.loadHTMLString(draft, baseURL: base) }
    }

    /// Where the frame was scrolled, read before a redraw and given back when the new page has loaded (§4.1).
    private var keptScroll: [Double] = []
    private var hasPage = false

    private func redraw(_ load: @escaping () -> Void) {
        guard hasPage else { load(); return }
        evaluateJavaScript(DesignFrameScript.readScroll) { [weak self] value, _ in
            if let point = value as? [NSNumber] { self?.keptScroll = point.map(\.doubleValue) }
            load()
        }
    }

    func run(_ script: String) { evaluateJavaScript(script, completionHandler: nil) }

    func showLook(ease: Bool) {
        run(DesignLookScript.show(look, ease: ease))
        // A page that loaded with a look on it is measured once it shows its own values again.
        measure(after: ease ? 1200 : 0)
    }

    /// Match compares the pages as their files have them, so a page with a look on it waits.
    private func measure(after wait: Int = 0) {
        guard let firstScreen, hasPage, !measured, look.isEmpty else { return }
        measured = true
        run(DesignLookScript.measure(height: firstScreen, after: wait))
    }

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        if message.frameInfo.isMainFrame, let said = DesignLookScript.message(message.body) {
            // Values with a look on the page are not the file's; the page is measured again without it.
            if case .parts = said, !look.isEmpty { measured = false; return }
            onLook?(said)
            return
        }
        if !interactive, message.frameInfo.isMainFrame, let number = message.body as? NSNumber, number.doubleValue.isFinite {
            onHeight?(Int(min(60000, max(1, number.doubleValue))))
            return
        }
        guard interactive, let text = message.body as? String else { return }
        onMessage?(text)
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        hasPage = true
        if onHeight != nil {
            run("""
            (() => {
              let viewport = innerHeight, last = 0;
              const measure = () => {
                const height = Math.max(document.documentElement.scrollHeight, document.body.scrollHeight);
                if (viewport === innerHeight && height !== last) window.webkit.messageHandlers.mason.postMessage(height);
                viewport = innerHeight; last = height;
              };
              const size = new ResizeObserver(measure);
              size.observe(document.body); size.observe(document.documentElement);
              document.fonts.ready.then(measure);
            })()
            """)
        }
        if let restore = DesignFrameScript.scroll(keptScroll) { run(restore) }
        run(DesignFrameScript.use(tool))
        if !markColor.isEmpty { run(DesignFrameScript.accent(markColor)) }
        for (name, value) in knobs { run(DesignFrameScript.set(name, value)) }
        for change in styles { run(DesignFrameScript.style(change.selector, change.property, change.written)) }
        guard !playing else { return }
        if !look.isEmpty { showLook(ease: false) }
        measured = false
        measure()
        if interactive { run(DesignLookScript.fits) }
    }

    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        decisionHandler(navigationAction.request.url.map(WebsiteState.loopback) == true ? .allow : .cancel)
    }
}

/// The message handler holds the web view weakly, so a frame's web view is freed when it goes.
@MainActor
private final class WeakHandler: NSObject, WKScriptMessageHandler {
    weak var target: WKScriptMessageHandler?
    init(_ target: WKScriptMessageHandler) { self.target = target }
    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        target?.userContentController(controller, didReceive: message)
    }
}

// MARK: knobs

/// `Knobs`: the frame's knobs and the system's colour and size tokens, changed live; Reset and Keep.
struct DesignKnobsColumn: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel

    var body: some View {
        let knobs = design.knobs()
        VStack(alignment: .leading, spacing: 0) {
            Text(DesignWords.knobs).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).padding(12)
            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    ForEach(knobs) { knob in row(knob) }
                }
                .padding(.horizontal, 12).padding(.bottom, 12)
            }
            HStack(spacing: 8) {
                Spacer()
                Button(DesignWords.reset) { design.resetKnobs() }.buttonStyle(ShellButtonStyle()).disabled(design.knobValues.isEmpty)
                Button(DesignWords.keep) { model.keepDesignKnobs() }
                    .buttonStyle(ShellButtonStyle(primary: true)).disabled(design.knobValues.isEmpty)
            }
            .padding(12)
            .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
        }
        .frame(width: 220)
        .background(Brand.surface)
        .overlay(alignment: .leading) { Rectangle().fill(Brand.seam).frame(width: 1) }
    }

    func value(_ knob: DesignKnob) -> String { design.knobValues[knob.id] ?? knob.value }

    @ViewBuilder
    func row(_ knob: DesignKnob) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(knob.label).font(.system(size: 12)).foregroundStyle(Brand.ink).lineLimit(1)
                Spacer(minLength: 4)
                Text(value(knob)).font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted).lineLimit(1)
            }
            switch knob.kind {
            case .color:
                ColorPicker("", selection: Binding(get: { Color(hexString: value(knob)) ?? .clear }, set: { design.setKnob(knob, $0.hexString) }), supportsOpacity: false)
                    .labelsHidden()
            case .length, .number:
                let unit = DesignState.unit(value(knob))
                let low = knob.min ?? 0, high = knob.max ?? max(100, (DesignState.number(knob.value) ?? 0) * 4)
                Slider(value: Binding(get: { DesignState.number(value(knob)) ?? 0 }, set: { design.setKnob(knob, Self.format($0) + unit) }), in: low...max(high, low + 1))
                    .controlSize(.small)
            case .other:
                TextField("", text: Binding(get: { value(knob) }, set: { design.setKnob(knob, $0) })).textFieldStyle(.roundedBorder).font(.system(size: 12))
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(knob.label)
    }

    static func format(_ number: Double) -> String {
        number.rounded() == number || abs(number) >= 10 ? String(Int(bounded: number.rounded())) : String(format: "%.2f", number)
    }
}

extension Color {
    /// A CSS colour written #rgb or #rrggbb.
    init?(hexString: String) {
        var text = hexString.trimmingCharacters(in: .whitespaces)
        guard text.hasPrefix("#") else { return nil }
        text.removeFirst()
        if text.count == 3 { text = text.map { "\($0)\($0)" }.joined() }
        guard text.count == 6, let value = Int(text, radix: 16) else { return nil }
        self.init(red: Double((value >> 16) & 0xFF) / 255, green: Double((value >> 8) & 0xFF) / 255, blue: Double(value & 0xFF) / 255)
    }

    var hexString: String {
        let color = NSColor(self).usingColorSpace(.sRGB) ?? .black
        return String(format: "#%02x%02x%02x", Int(round(color.redComponent * 255)), Int(round(color.greenComponent * 255)), Int(round(color.blueComponent * 255)))
    }
}

// MARK: variants

/// The Variants ask on the panel (like the message box's answer cards): how many, and a direction.
struct DesignVariantsAsk: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    @State private var direction = ""

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(DesignWords.variantsAsk(frame.name)).font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer()
                Button { design.variantsAsking = false } label: { Image(systemName: "xmark").font(.system(size: 11)) }
                    .buttonStyle(.plain).foregroundStyle(Brand.muted).accessibilityLabel("Close")
            }
            TextField(DesignWords.direction, text: $direction).textFieldStyle(.roundedBorder)
            HStack(spacing: 8) {
                ForEach(DesignWords.variantCounts, id: \.self) { count in
                    Button(count) { model.runVariants(of: frame.path, count: Int(count) ?? 2, direction: direction.trimmingCharacters(in: .whitespaces)) }
                        .buttonStyle(ShellButtonStyle(primary: count == "3", height: 30, size: 13, padding: 16))
                        .disabled(model.running)
                }
            }
        }
        .padding(14)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
        .padding(12)
    }
}

/// `Variants of {frame}`: the frame and its variants side by side, each with Keep this one.
struct DesignVariantsView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let frame: String
    let session: Session

    var shown: [DesignFrame] {
        guard let original = design.state.frame(frame) else { return [] }
        return [original] + design.state.frames.filter { $0.variantOf == frame }
    }

    var body: some View {
        let variants = shown
        let count = max(1, variants.count - 1)
        VStack(alignment: .leading, spacing: 0) {
            HStack {
                Text(DesignWords.variantsHeader(DesignState.name(of: frame))).font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer()
                Text(DesignWords.helpers(count)).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            .padding(.horizontal, 16).padding(.vertical, 10)
            GeometryReader { proxy in
                let widest = Double(variants.map(\.width).max() ?? 1440)
                let scale = min(1, max(0.05, (proxy.size.width - 32 - Double(variants.count - 1) * 16) / Double(max(1, variants.count)) / widest))
                ScrollView([.horizontal, .vertical]) {
                    HStack(alignment: .top, spacing: 16) {
                        ForEach(variants) { variant in
                            VStack(alignment: .leading, spacing: 6) {
                                DesignFrameView(design: design, frame: variant, scale: scale, interactive: false)
                                    .frame(width: Double(variant.width) * scale, height: Double(variant.height) * scale)
                                    .clipShape(RoundedRectangle(cornerRadius: 4))
                                    .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
                                Text(variant.name).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1)
                                Button(DesignWords.keepThisOne) { model.keepVariant(variant.path) }
                                    .buttonStyle(ShellButtonStyle(primary: variant.variantOf != nil))
                                    .disabled(model.running)
                            }
                        }
                    }
                    .padding(16)
                }
            }
        }
        .background(Brand.background)
    }
}

// MARK: export

/// Export: This frame · All · Deck, then PNG, PDF, SVG and Standalone HTML; saved to Downloads.
struct DesignExportMenu: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    @State private var scope = DesignWords.thisFrame
    @State private var busy = false

    var frames: [DesignFrame] {
        switch scope {
        case DesignWords.all: return design.state.frames
        case DesignWords.deck:
            guard let deck = design.focused?.deck ?? design.state.decks.first else { return [] }
            return design.state.slides(deck)
        default: return design.focused.map { [$0] } ?? Array(design.frames.prefix(1))
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            FilterSegments(options: [DesignWords.thisFrame, DesignWords.all, DesignWords.deck], chosen: scope, title: { $0 }) { scope = $0 }
                .padding(.bottom, 6)
            ForEach(Array(DesignWords.exportRows.enumerated()), id: \.offset) { _, row in
                let svgOnly = row.0 == .svg && frames.contains { $0.kind != .svg }
                HStack(spacing: 8) {
                    Button { save(row.0) } label: {
                        HStack {
                            Text(row.1).font(.system(size: 13)).foregroundStyle(Brand.ink)
                            Spacer(minLength: 12)
                            Text(row.2).font(.system(size: 12)).foregroundStyle(Brand.muted)
                        }
                        .padding(.horizontal, 8).frame(height: Size.row).contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .disabled(svgOnly || busy || frames.isEmpty)
                    if row.0 == .png {
                        Button("2×") { save(.png2) }.buttonStyle(ShellButtonStyle(height: 24, size: 11, padding: 6)).disabled(busy || frames.isEmpty)
                    }
                }
                .opacity(svgOnly ? 0.45 : 1)
            }
        }
        .padding(12)
        .frame(width: 300)
    }

    func save(_ format: DesignExport.Format) {
        busy = true
        let chosen = frames
        Task {
            if let problem = await design.export(chosen, format: format) { model.notice = problem }
            busy = false
            design.exportShown = false
        }
    }
}

// MARK: layout

/// Where a view sits on the canvas, from its top left corner.
struct DesignSpot: LayoutValueKey {
    static let defaultValue = CGPoint.zero
}

/// Puts each child at its spot, so cards move by animation and can be scrolled to.
struct DesignSpots: Layout {
    let size: CGSize

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize { size }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        for view in subviews {
            let spot = view[DesignSpot.self]
            view.place(at: CGPoint(x: bounds.minX + spot.x, y: bounds.minY + spot.y), proposal: .unspecified)
        }
    }
}

extension View {
    func spot(_ x: Double, _ y: Double) -> some View { layoutValue(key: DesignSpot.self, value: CGPoint(x: x, y: y)) }
}
