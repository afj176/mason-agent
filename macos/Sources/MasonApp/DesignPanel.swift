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
    @State private var scrollMonitor: Any?
    @State private var keyMonitor: Any?

    var body: some View {
        VStack(spacing: 0) {
            if design.comparing {
                DesignCompareView(design: design, workspace: session.workspace)
            } else if design.reviewing {
                DesignReviewView(design: design, session: session)
            } else if design.trail != nil {
                DesignPlayView(design: design) { frame in fit([frame]) }
                    .background(GeometryReader { proxy in Color.clear.onAppear { panelSize = proxy.size }.onChange(of: proxy.size) { _, size in panelSize = size } })
            } else {
                if !design.state.frames.isEmpty { toolRow }
                ZStack {
                    if design.state.frames.isEmpty && design.drafts.isEmpty {
                        empty
                    } else if let shown = design.variantsOf {
                        DesignVariantsView(design: design, frame: shown, session: session)
                    } else if let own = design.focused {
                        let frame = DesignFrame(path: own.path, width: design.preset?.width ?? own.width, height: design.preset?.height ?? own.height,
                                                kind: own.kind, deck: own.deck, variantOf: own.variantOf)
                        HStack(spacing: 0) {
                            DesignFocusedFrame(design: design, frame: frame, session: session, scale: scale(for: [frame]))
                            if design.tool == "select" { DesignPropertiesColumn(design: design) }
                            else if design.knobsShown { DesignKnobsColumn(design: design) }
                        }
                    } else {
                        DesignCanvas(design: design, session: session, activity: model.runningHere ? model.liveActivities.last : nil, scale: scale(for: design.frames))
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(GeometryReader { proxy in Color.clear.onAppear { panelSize = proxy.size }.onChange(of: proxy.size) { _, size in panelSize = size } })
                if design.variantsAsking, let frame = design.focused { DesignVariantsAsk(design: design, frame: frame) }
                if design.historyShown, design.focused != nil, design.variantsOf == nil { DesignHistoryStrip(design: design) }
                hint
            }
        }
        .onAppear { design.use(session.workspace); startMonitors() }
        .onChange(of: session.workspace) { _, folder in design.use(folder) }
        .onDisappear { stopMonitors() }
    }

    /// All frames · Desktop · Phone, the tools, and the zoom; focused: ‹ All frames and the frame's name.
    var toolRow: some View {
        HStack(spacing: 8) {
            if design.focus != nil || design.variantsOf != nil {
                Button(design.flow ? "‹ Flow" : "‹ Pages") { design.open(nil) }.buttonStyle(LinkButtonStyle(size: 12))
                if let frame = design.focused { Text(DesignWords.under(frame)).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1) }
            } else {
                FilterSegments(options: ["Pages", "Flow"], chosen: design.flow ? "Flow" : "Pages", title: { $0 }) {
                    design.flow = $0 == "Flow"; design.flowSource = nil; design.zoom = 0
                }
                FilterSegments(options: [DesignWords.allFrames, DesignWords.desktop, DesignWords.phone], chosen: design.segment, title: { $0 == DesignWords.allFrames ? "All" : $0 }) {
                    design.segment = $0; design.flowSource = nil; design.zoom = 0
                }
            }
            Spacer(minLength: 8)
            if design.focus != nil, design.variantsOf == nil {
                // Select · Comment · Edit text · Draw · Knobs · Variants (design-live.md §3, §7).
                toolButton(DesignWords.select, "cursorarrow.rays", on: design.tool == "select") { design.use(tool: "select") }
                    .help("Select (S)")
                toolButton(DesignWords.comment, "text.bubble", on: design.tool == "comment") { design.use(tool: "comment") }
                toolButton(DesignWords.editText, "character.cursor.ibeam", on: design.tool == "text") { design.use(tool: "text") }
                toolButton(DesignWords.draw, "pencil.tip", on: design.tool == "draw") { design.use(tool: "draw") }
                    .help("Draw (D)")
                toolButton(DesignWords.knobs, "slider.horizontal.3", on: design.knobsShown) { design.knobsShown.toggle() }
                toolButton(DesignWords.variants, "square.on.square", on: design.variantsAsking) { design.variantsAsking.toggle() }
                    .disabled(model.running)
            }
            if let frame = design.focused, design.variantsOf == nil {
                // The frame size preset: the frame drawn at another size, to see it there; the file is not changed.
                Menu {
                    Button("\(frame.size)") { design.preset = nil }
                    Divider()
                    ForEach(Array(DesignFrame.presets.enumerated()), id: \.offset) { _, preset in
                        Button("\(preset.name) · \(preset.width)×\(preset.height)") { design.preset = (preset.width, preset.height) }
                    }
                } label: {
                    Text(design.preset.map { "\($0.width)×\($0.height)" } ?? frame.size).font(.system(size: 12)).monospacedDigit()
                }
                .menuStyle(.borderlessButton).fixedSize().foregroundStyle(Brand.muted)
                .help("Frame size")
            }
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
            if design.focus != nil, design.variantsOf == nil {
                toolButton(DesignWords.history, "clock.arrow.circlepath", on: design.historyShown) {
                    design.historyShown.toggle()
                    if !design.historyShown { design.historyFile = nil; design.historyNow = false }
                }
            }
        }
        .padding(.horizontal, 12)
        .frame(height: 40)
        .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
    }

    /// A proposal from Read it from this project waits for review (design-live.md §4).
    var hasProposal: Bool { (try? Workspace(path: session.workspace)).map(DesignProposal.exists) ?? false }

    func toolButton(_ title: String, _ icon: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Label(title, systemImage: icon).font(.system(size: 12)).labelStyle(.titleAndIcon)
                .foregroundStyle(on ? Brand.ink : Brand.muted)
                .padding(.horizontal, 8).frame(height: 26)
                .background(on ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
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
            let paths = Set(design.frames.map(\.path))
            let linked = (try? Workspace(path: session.workspace)).map {
                DesignLinks.graph(design.state, workspace: $0, generating: DesignChecks.generating(session), drawing: Set(design.drafts.keys)).contains { paths.contains($0.from) && ($0.missing || paths.contains($0.to)) }
            } ?? false
            if !linked && (DesignChecks.generating(session) || !design.drafts.isEmpty) { return "Flow · Links appear as pages finish" }
            return linked ? "Flow · Click a link count to trace that page · F to fit" : "No links between these pages"
        }
        if session.design?.checks.isEmpty == false { return DesignWords.checkedHint }
        if !design.frames.isEmpty, (try? Workspace(path: session.workspace)).map({ !DesignLinks.graph(design.state, workspace: $0, generating: DesignChecks.generating(session), drawing: Set(design.drafts.keys)).isEmpty }) == true { return DesignWords.playHint }
        return DesignWords.canvasHint
    }

    // MARK: zoom

    /// Keep overview columns readable and reserve a fixed gutter between pages.
    func fit(_ frames: [DesignFrame]) -> Double {
        let width = max(200, panelSize.width - (design.knobsShown && design.focus != nil ? 220 : 0) - 48)
        let height = max(200, panelSize.height - 48)
        if design.focus != nil, let frame = frames.first { return min(1, width / Double(frame.width), height / Double(frame.height)) }
        let widest = Double(frames.map(\.width).max() ?? 1440)
        let tallest = Double(frames.map { design.previewHeight($0) }.max() ?? 900)
        let columns = max(1, min(4, frames.count, Int((width + 28) / 224)))
        let cell = (width - Double(columns - 1) * 28) / Double(columns)
        return min(1, cell / widest, max(158 / widest, (height - 48) / tallest))
    }

    func scale(for frames: [DesignFrame]) -> Double {
        let shown = design.zoom == 0 ? fit(frames) : design.zoom
        design.shownScale = shown
        return shown
    }
    var currentScale: Double { scale(for: design.focused.map { [$0] } ?? design.frames) }

    /// ⌘+scroll zooms and F fits, while the Design tab shows.
    func startMonitors() {
        guard scrollMonitor == nil else { return }
        let app = model
        // Local monitors run on the main thread.
        scrollMonitor = NSEvent.addLocalMonitorForEvents(matching: .scrollWheel) { [design] event in
            // Scrolling while a frame is drawn stops the canvas following it (design-live.md §0).
            guard event.modifierFlags.contains(.command) else {
                MainActor.assumeIsolated { if app.panel == "design", app.showChanges, design.drawing { design.userScrolled = true } }
                return event
            }
            let delta = event.scrollingDeltaY
            let used: Bool = MainActor.assumeIsolated {
                guard app.panel == "design", app.showChanges else { return false }
                let base = design.zoom == 0 ? design.shownScale : design.zoom
                design.zoom = min(4, max(0.05, base * (delta > 0 ? 1.1 : 1 / 1.1)))
                return true
            }
            return used ? nil : event
        }
        // F fits; S is Select and D is Draw on a focused frame; Esc leaves Compare, Play, the review or a tool.
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [design] event in
            let key = event.charactersIgnoringModifiers?.lowercased() ?? ""
            let escape = event.keyCode == 53
            guard escape || ["f", "s", "d"].contains(key), event.modifierFlags.intersection([.command, .control, .option]).isEmpty else { return event }
            let used: Bool = MainActor.assumeIsolated {
                guard app.panel == "design", app.showChanges, !(NSApp.keyWindow?.firstResponder is NSText) else { return false }
                if escape {
                    if design.trail != nil { design.trail = nil; return true }
                    if design.comparing { design.comparing = false; return true }
                    if design.reviewing { design.reviewing = false; return true }
                    if design.tool == "select" || design.tool == "draw" { design.use(tool: design.tool); design.selection = []; return true }
                    return false
                }
                // Keys typed into a frame (Edit text) stay there.
                guard !(NSApp.keyWindow?.firstResponder is WKWebView) || design.tool == "select" || design.tool == "draw" else { return false }
                switch key {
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

    func stopMonitors() {
        if let scrollMonitor { NSEvent.removeMonitor(scrollMonitor) }
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        scrollMonitor = nil; keyMonitor = nil
    }
}

// MARK: canvas

/// Full-page gallery and a one-hop view of the selected page’s outgoing links.
struct DesignCanvas: View {
    @ObservedObject var design: DesignModel
    let session: Session
    let activity: Activity?
    let scale: Double

    private var links: [DesignLinks.Link] {
        guard let workspace = try? Workspace(path: session.workspace) else { return [] }
        return DesignLinks.graph(design.state, workspace: workspace, generating: DesignChecks.generating(session), drawing: Set(design.drafts.keys))
    }

    var body: some View {
        let start = DesignPlay.start(design.state)?.path
        let pages = design.frames.sorted { $0.path == start && $1.path != start }
        let paths = Set(pages.map(\.path))
        let routes = Dictionary(grouping: links.filter {
            $0.from != $0.to && ($0.missing || paths.contains($0.to))
        }, by: \.from).mapValues { items in
            var seen = Set<String>()
            return items.filter { seen.insert($0.to).inserted }
        }
        let source = pages.first { $0.path == design.flowSource && routes[$0.path] != nil } ?? pages.first { routes[$0.path] != nil }
        GeometryReader { proxy in
            ScrollViewReader { reader in
                ScrollView([.horizontal, .vertical]) {
                    Group {
                        if design.flow, let source, let edges = routes[source.path] {
                            flowMap(source, edges: edges, routes: routes, size: proxy.size)
                        } else {
                            FlowLayout(spacing: 28, width: proxy.size.width - 48) {
                                ForEach(pages) { frame in
                                    tile(frame, scale: scale, count: routes[frame.path]?.count ?? 0).id(frame.path)
                                }
                                ForEach(drafting, id: \.self) { path in
                                    tile(DesignState.frame(path, text: design.drafts[path] ?? "", root: design.state.root), scale: scale).id(path)
                                }
                            }
                        }
                    }
                    .padding(24)
                }
                // The canvas follows the frame being drawn unless the user scrolled (§0).
                .onChange(of: design.lastDrafted) { _, path in
                    guard let path, !design.userScrolled else { return }
                    withAnimation(.easeOut(duration: 0.25)) { reader.scrollTo(path, anchor: .center) }
                }
            }
        }
        .background(Brand.background)
    }

    /// Frames still being written for the first time.
    var drafting: [String] { design.drafts.keys.filter { design.state.frame($0) == nil }.sorted() }

    private func flowMap(_ source: DesignFrame, edges: [DesignLinks.Link], routes: [String: [DesignLinks.Link]], size: CGSize) -> some View {
        let lane = min(260.0, max(112.0, Double(size.width) * 0.28))
        let width = max(200.0, Double(size.width) - lane - 48)
        let height = max(180.0, Double(size.height) - 88)
        let rootScale = design.zoom > 0 ? design.zoom : min(1, width * 0.58 / Double(source.width), max(148 / Double(source.width), height / Double(design.previewHeight(source))))
        let aspect = edges.compactMap { design.state.frame($0.to) }.reduce(0.0) {
            $0 + Double(design.previewHeight($1)) / Double($1.width)
        }
        let targetWidth = min(width * 0.42, max(112, (height - Double(edges.count - 1) * 52) / max(0.1, aspect)))
        return HStack(spacing: lane) {
            tile(source, scale: rootScale, source: true)
            VStack(alignment: .leading, spacing: 24) {
                ForEach(edges, id: \.to) { edge in
                    if let destination = design.state.frame(edge.to), !edge.missing {
                        tile(destination, scale: min(rootScale, targetWidth / Double(destination.width)), count: routes[destination.path]?.count ?? 0)
                    } else {
                        Text("Missing · " + DesignState.name(of: edge.to)).font(.caption).foregroundStyle(Brand.critical)
                            .frame(width: targetWidth, height: 72)
                            .anchorPreference(key: DesignTileBounds.self, value: .bounds) { [edge.to: $0] }
                    }
                }
            }
        }
        .overlayPreferenceValue(DesignTileBounds.self) { bounds in
            GeometryReader { space in DesignConnections(links: edges, bounds: bounds, proxy: space) }
        }
    }

    func tile(_ frame: DesignFrame, scale: Double, count: Int = 0, source: Bool = false) -> some View {
        let width = Double(frame.width) * scale, height = Double(design.previewHeight(frame)) * scale
        let live = design.drafts[frame.path] != nil
        let check = DesignChecks.caption(session, frame: frame.path, workspace: try? Workspace(path: session.workspace), activity: activity)
        return VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 5) {
                Text(live ? DesignWords.drawingLive(frame.name, lines: design.draftLines[frame.path] ?? 0) : frame.name)
                    .font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                Spacer(minLength: 0)
                if count > 0 {
                    Button("\(count) " + (count == 1 ? "link" : "links")) {
                        design.flowSource = frame.path; design.flow = true; design.zoom = 0
                    }.buttonStyle(LinkButtonStyle(size: 11)).help("Show links from \(frame.name)")
                }
            }
            .frame(width: max(width, 108), height: 20)
            .help(DesignWords.under(frame))
            DesignFrameView(design: design, frame: frame, scale: scale, interactive: false, fullPage: true)
                .frame(width: width, height: height)
                .clipShape(RoundedRectangle(cornerRadius: 4))
                .overlay(RoundedRectangle(cornerRadius: 4).stroke(live || source ? Brand.accent : Brand.seam, lineWidth: live || source ? 2 : 1))
                .overlay { if live, let note = design.stylesNote(frame.path) { DesignStylesNote(text: note) } }
                .overlay(alignment: .top) { if live { DesignDrawingBar().padding(.horizontal, 2).padding(.top, 2) } }
                .overlay { Color.clear.contentShape(Rectangle()).onTapGesture { design.open(frame.path) } }
                .anchorPreference(key: DesignTileBounds.self, value: .bounds) { [frame.path: $0] }
                .accessibilityAddTraits(.isButton)
                .accessibilityLabel("\(frame.name), \(frame.size)")
            if !live, let check { DesignFrameCheckLine(check: check, frame: frame.path) }
        }
    }
}

/// One frame alone, at the focused scale, with its numbered comment pins and the comment popover.
struct DesignFocusedFrame: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    let session: Session
    let scale: Double
    @State private var note = ""

    /// Waiting comments, and the ones the running request answers until it ends.
    var pins: [ReviewComment] { DesignState.pins(session, frame: frame.path, running: model.runningHere) }
    /// The marks drawn on this frame, waiting for the next message.
    var marks: [DesignMark] { session.designState.marks.filter { $0.frame == frame.path } }

    var body: some View {
        ScrollView([.horizontal, .vertical]) {
            DesignFrameView(design: design, frame: frame, scale: scale, interactive: true)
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
                .padding(24)
        }
        .background(Brand.background)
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
        return host
    }

    func updateNSView(_ host: FrameHost, context: Context) {
        // The page is laid out at the frame's real size and the view is scaled, so computed values and media
        // queries see the real width at any zoom (no page zoom, no minimum font size).
        let height = fullPage ? design.previewHeight(frame) : frame.height
        host.frameSize = NSSize(width: max(1, frame.width), height: max(1, height))
        if fullPage, frame.kind == .page {
            let path = frame.path, project = design.workspace
            host.web.onHeight = { [weak design] measured in
                guard let design, design.workspace == project, design.pageHeights[path] != measured else { return }
                design.pageHeights[path] = measured
            }
        } else { host.web.onHeight = nil }
        let view = host.web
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

    static func dismantleNSView(_ host: FrameHost, coordinator: ()) { host.web.stopLoading() }
}

/// Holds a frame's web view at the frame's real size and scales it to the size SwiftUI gives: the host's bounds are
/// the frame's size, so AppKit scales both the drawing and the clicks.
final class FrameHost: NSView {
    let web: FrameWebView
    private let interactive: Bool
    var frameSize = NSSize(width: 1440, height: 900) { didSet { if frameSize != oldValue { needsLayout = true } } }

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

    override func layout() {
        super.layout()
        if bounds.size != frameSize { setBoundsSize(frameSize) }
        web.frame = NSRect(origin: .zero, size: frameSize)
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        setBoundsSize(frameSize)
    }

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
    var onHeight: ((Int) -> Void)?
    private var shown = ""
    private var lastDraft = Date.distantPast

    init(interactive: Bool, playing: Bool = false) {
        self.interactive = interactive
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.userContentController.addUserScript(WKUserScript(source: playing ? DesignPlay.script : DesignFrameScript.source, injectionTime: .atDocumentStart, forMainFrameOnly: true))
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

    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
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
        number.rounded() == number || abs(number) >= 10 ? String(Int(number.rounded())) : String(format: "%.2f", number)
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

/// Lays its children left to right, wrapping to a new row when the next one does not fit.
struct FlowLayout: Layout {
    var spacing: CGFloat = 16
    /// The width to wrap at when the proposal has none (inside a scroll view).
    var width: CGFloat = .infinity

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let width = min(proposal.width ?? .infinity, max(1, self.width))
        var x: CGFloat = 0, y: CGFloat = 0, row: CGFloat = 0, widest: CGFloat = 0
        for view in subviews {
            let size = view.sizeThatFits(.unspecified)
            if x > 0, x + size.width > width { y += row + spacing; x = 0; row = 0 }
            x += size.width + spacing
            row = max(row, size.height)
            widest = max(widest, x - spacing)
        }
        return CGSize(width: widest, height: y + row)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var x = bounds.minX, y = bounds.minY, row: CGFloat = 0
        let edge = bounds.minX + (width.isFinite ? max(bounds.width, width) : bounds.width) + 0.5
        for view in subviews {
            let size = view.sizeThatFits(.unspecified)
            if x > bounds.minX, x + size.width > edge { y += row + spacing; x = bounds.minX; row = 0 }
            view.place(at: CGPoint(x: x, y: y), proposal: ProposedViewSize(size))
            x += size.width + spacing
            row = max(row, size.height)
        }
    }
}
