import SwiftUI
import WebKit
import UniformTypeIdentifiers
import MasonCore

// Mason Design, round 2 (docs/design/design-live.md): frames drawn live, what Mason checked, Compare, Select and
// adjust, the design system review, History, Start a design, Draw and Play. Every view here reads the one design state:
// the files under design/ (DesignModel.state) and the session's DesignSessionState.

// MARK: the marking colour

extension Brand {
    /// Draw's pen, Select's outline and the marked picture: the theme family's light-mode accent, in both app themes,
    /// so marks read the same on the frame's own (light) page whatever the window's appearance (design-live.md §3, §7).
    static var markRGB: UInt32 { ThemeStore.current.tokens(dark: false).accent }
    static var markAccent: Color { Color(nsColor: nsColor(markRGB)) }
    static var markHex: String { String(format: "#%06X", markRGB) }
}

// MARK: pictures of a frame

/// Pictures of the focused frame as it shows: before and after adjustments, and with the marks drawn over it.
@MainActor
enum DesignSnapshot {
    static func take(_ view: WKWebView, name: String, marks: [DesignMark] = [], frameWidth: Double = 0, done: @escaping @MainActor (String?) -> Void) {
        view.takeSnapshot(with: nil) { image, _ in
            MainActor.assumeIsolated {
                guard let image else { done(nil); return }
                done(DesignSnapshot.save(marks.isEmpty ? image : DesignSnapshot.withMarks(image, marks: marks, frameWidth: frameWidth), name: name))
            }
        }
    }

    /// The marks drawn over the picture in the accent colour, as the overlay draws them.
    static func withMarks(_ image: NSImage, marks: [DesignMark], frameWidth: Double) -> NSImage {
        let scale = frameWidth > 0 ? Double(image.size.width) / frameWidth : 1
        let content = ZStack(alignment: .topLeading) {
            Image(nsImage: image).resizable().frame(width: image.size.width, height: image.size.height)
            DesignMarksDrawing(marks: marks, scale: scale)
        }
        .frame(width: image.size.width, height: image.size.height)
        let renderer = ImageRenderer(content: content)
        renderer.scale = 1
        return renderer.nsImage ?? image
    }

    static func save(_ image: NSImage, name: String) -> String? {
        guard let tiff = image.tiffRepresentation, let bitmap = NSBitmapImageRep(data: tiff),
              let png = bitmap.representation(using: .png, properties: [:]) else { return nil }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-design", isDirectory: true)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let file = folder.appendingPathComponent("\(name)-\(UUID().uuidString.prefix(8)).png")
        do { try png.write(to: file); return file.path } catch { return nil }
    }
}

// MARK: live drawing (§0)

/// The centred muted note over a frame whose part written so far draws nothing yet.
struct DesignStylesNote: View {
    let text: String
    var size: CGFloat = 12
    var body: some View {
        Text(text).font(.system(size: size)).foregroundStyle(Brand.muted)
            .multilineTextAlignment(.center).lineLimit(2).minimumScaleFactor(0.7)
            .padding(4)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(Brand.background.opacity(0.85))
            .allowsHitTesting(false)
    }
}

/// The thin bar that moves along under a frame while Mason draws it.
struct DesignDrawingBar: View {
    var body: some View {
        TimelineView(.animation) { context in
            GeometryReader { space in
                let phase = CGFloat(context.date.timeIntervalSinceReferenceDate.truncatingRemainder(dividingBy: 1.4) / 1.4)
                let width: CGFloat = max(24, space.size.width * 0.3)
                Rectangle().fill(Brand.accent)
                    .frame(width: width, height: 2)
                    .offset(x: (space.size.width + width) * phase - width)
            }
        }
        .frame(height: 2)
        .clipped()
        .accessibilityHidden(true)
    }
}

/// The accent dot after `Design` in the tab row while a frame is being drawn; it pulses.
struct DesignTabDot: View {
    @State private var bright = false
    var body: some View {
        Circle().fill(Brand.accent).frame(width: 6, height: 6)
            .opacity(bright ? 1 : 0.35)
            .onAppear { withAnimation(.easeInOut(duration: 0.8).repeatForever(autoreverses: true)) { bright = true } }
            .accessibilityLabel("Drawing")
    }
}

/// The live thread row's picture of the frame being drawn, 96×60; a click focuses it in Design.
struct DesignLiveThumbnail: View {
    @EnvironmentObject var model: AppModel
    let path: String

    var body: some View {
        let design = model.design
        let frame = design.state.frame(path) ?? DesignState.frame(path, text: design.drafts[path] ?? "", root: design.state.root)
        let width = Double(DesignLive.thumbnail.width), height = Double(DesignLive.thumbnail.height)
        let scale = min(width / Double(max(frame.width, 1)), height / Double(max(frame.height, 1)))
        Button { model.openDesign(frame.path) } label: {
            DesignFrameView(design: design, frame: frame, scale: scale, interactive: false, looks: false)
                .frame(width: Double(frame.width) * scale, height: Double(frame.height) * scale)
                .frame(width: width, height: height)
                .background(Brand.background)
                .overlay { if let note = design.stylesNote(frame.path) { DesignStylesNote(text: note, size: 9) } }
                .clipShape(RoundedRectangle(cornerRadius: 4))
                .overlay(RoundedRectangle(cornerRadius: 4).stroke(design.drafts[frame.path] != nil ? Brand.accent : Brand.seam, lineWidth: 1))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(DesignWords.clickToFocus)
        .accessibilityLabel(DesignWords.clickToFocus)
    }
}

// MARK: what Mason checked (§1)

/// Under a frame on the canvas: `✓ Checked`, `N issues` (a click lists them) or `Not checked`.
struct DesignFrameCheckLine: View {
    let check: DesignFrameCheck
    let frame: String
    @State private var open = false

    var body: some View {
        if case .issues(let count) = check.caption {
            Button { open = true } label: { DesignCheckCaption(caption: check.caption, text: check.captionText) }
                .buttonStyle(.plain)
                .popover(isPresented: $open, arrowEdge: .bottom) {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(DesignWords.issuesHeader(count, frame: DesignState.name(of: frame))).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink)
                        ForEach(Array(check.issues.enumerated()), id: \.offset) { _, issue in
                            Text("• " + issue).font(.system(size: 12)).foregroundStyle(Brand.ink).fixedSize(horizontal: false, vertical: true)
                        }
                        if let at = check.viewedAt {
                            Text(DesignWords.lastLook(DesignVersions.time(at))).font(.system(size: 11)).foregroundStyle(Brand.muted)
                        }
                    }
                    .padding(12).frame(width: 300, alignment: .leading)
                }
        } else {
            DesignCheckCaption(caption: check.caption, text: check.captionText)
        }
    }
}

// MARK: Compare (§2)

/// The approved frame beside the built page: Side by side, Overlay with an opacity slider, or Difference with the
/// regions boxed; the differences listed; Fix the differences or Looks right.
struct DesignCompareView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let workspace: String

    var body: some View {
        let comparison = design.comparison
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Text(DesignWords.compareHeader(DesignState.name(of: comparison?.frame ?? ""), page: comparison?.page ?? ""))
                    .font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                Spacer(minLength: 8)
                FilterSegments(options: [DesignWords.sideBySide, DesignWords.overlay, DesignWords.difference], chosen: design.compareMode, title: { $0 }) { design.compareMode = $0 }
                Button { design.comparing = false } label: { Image(systemName: "xmark").font(.system(size: 11)) }
                    .buttonStyle(.plain).foregroundStyle(Brand.muted).help("Close Compare (Esc)").accessibilityLabel("Close Compare")
            }
            .padding(.horizontal, 12).frame(height: 40)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            if design.compareRunning {
                VStack { Spacer(); ProgressView().controlSize(.small); Spacer() }.frame(maxWidth: .infinity)
            } else if let comparison, !comparison.failed, let built = picture(comparison.builtPicture), let frame = picture(comparison.framePicture) {
                ScrollView {
                    VStack(alignment: .leading, spacing: 12) {
                        pictures(frame: frame, built: built, comparison: comparison)
                        if design.compareMode == DesignWords.overlay {
                            HStack(spacing: 8) {
                                Text(DesignWords.opacity).font(.system(size: 12)).foregroundStyle(Brand.muted)
                                Slider(value: $design.compareOpacity, in: 0...1).frame(maxWidth: 220)
                                Text("\(Int(design.compareOpacity * 100))%").font(.system(size: 12)).monospacedDigit().foregroundStyle(Brand.muted)
                            }
                        }
                        differences(comparison)
                    }
                    .padding(16)
                }
            } else {
                empty
            }
            HStack(spacing: 8) {
                Text(DesignWords.compareLine).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                Spacer(minLength: 8)
                Button(DesignWords.looksRight) { design.comparing = false }.buttonStyle(ShellButtonStyle())
                Button(DesignWords.fixDifferences) { model.fixDesignDifferences() }.buttonStyle(ShellButtonStyle(primary: true))
                    .disabled(model.running || (comparison?.differences.isEmpty ?? true))
            }
            .padding(.horizontal, 12).frame(height: 44)
            .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
        }
        .background(Brand.background)
    }

    func picture(_ path: String?) -> NSImage? {
        guard let path else { return nil }
        return NSImage(contentsOfFile: URL(fileURLWithPath: workspace).appendingPathComponent(path).path)
    }

    @ViewBuilder
    func pictures(frame: NSImage, built: NSImage, comparison: DesignComparison) -> some View {
        switch design.compareMode {
        case DesignWords.overlay:
            ZStack {
                Image(nsImage: built).resizable().scaledToFit()
                Image(nsImage: frame).resizable().scaledToFit().opacity(design.compareOpacity)
            }
            .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
        case DesignWords.difference:
            Image(nsImage: built).resizable().scaledToFit()
                .overlay {
                    GeometryReader { space in
                        let scale = space.size.width / max(1, built.size.width)
                        ForEach(Array(comparison.differences.enumerated()), id: \.offset) { index, difference in
                            ZStack(alignment: .topLeading) {
                                Rectangle().stroke(Brand.critical, lineWidth: 2)
                                Text("\(index + 1)").font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.onAccent)
                                    .padding(.horizontal, 4).background(Brand.critical)
                            }
                            .frame(width: max(8, CGFloat(difference.w) * scale), height: max(8, CGFloat(difference.h) * scale))
                            .offset(x: CGFloat(difference.x) * scale, y: CGFloat(difference.y) * scale)
                        }
                    }
                }
                .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
        default:
            HStack(alignment: .top, spacing: 12) {
                labelled(frame, DesignState.name(of: comparison.frame))
                labelled(built, comparison.page)
            }
        }
    }

    func labelled(_ image: NSImage, _ name: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Image(nsImage: image).resizable().scaledToFit()
                .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
            Text(name).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1)
        }
        .frame(maxWidth: .infinity)
    }

    func differences(_ comparison: DesignComparison) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(DesignWords.differences(comparison.differences.count)).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink)
            ForEach(Array(comparison.differences.enumerated()), id: \.offset) { index, difference in
                HStack(alignment: .firstTextBaseline, spacing: 8) {
                    Text("\(index + 1)").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.critical).frame(width: 16, alignment: .trailing)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(difference.title).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.ink).lineLimit(1)
                        Text(difference.detail).font(.system(size: 12)).foregroundStyle(Brand.muted)
                    }
                }
            }
        }
    }

    var empty: some View {
        VStack(spacing: 10) {
            Spacer()
            PoseImage(pose: .listening, height: 56)
            Text(DesignWords.compareEmpty).font(.system(size: 13)).foregroundStyle(Brand.muted).multilineTextAlignment(.center).frame(maxWidth: 320)
            HStack(spacing: 8) {
                Button("Open Preview") { model.openPreview() }.buttonStyle(ShellButtonStyle())
                if let comparison = design.comparison {
                    Button("Compare again") { model.compareDesign(frame: comparison.frame, page: comparison.page) }.buttonStyle(ShellButtonStyle(primary: true))
                }
            }
            Spacer()
        }
        .frame(maxWidth: .infinity)
        .padding(24)
    }
}

// MARK: Select (§3)

/// Properties: the selected element's text, box and layout values, each editable; a value from a token offers the
/// tokens first. Changes show live and stay pending.
struct DesignPropertiesColumn: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if let selected = design.selection.first {
                HStack(spacing: 6) {
                    Text(design.selection.count == 1 ? selected.title : "\(design.selection.count) elements")
                        .font(.system(size: 12, weight: .semibold, design: .monospaced)).foregroundStyle(Brand.ink).lineLimit(1)
                    Spacer(minLength: 4)
                    linkMenu(selected)
                }
                .padding(.horizontal, 12).frame(height: 36)
                Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1)
                ScrollView {
                    VStack(alignment: .leading, spacing: 10) {
                        ForEach(DesignAdjust.groups, id: \.title) { group in
                            Text(group.title).font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.muted).padding(.top, 4)
                            ForEach(group.rows, id: \.property) { row in
                                DesignPropertyRow(design: design, label: row.label, property: row.property)
                            }
                        }
                        Text(DesignWords.tokensFirst).font(.system(size: 11)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                    }
                    .padding(12)
                }
            } else {
                Text(DesignWords.properties).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).padding(12)
                Text(DesignWords.selectHint).font(.system(size: 12)).foregroundStyle(Brand.muted).padding(.horizontal, 12).fixedSize(horizontal: false, vertical: true)
                Spacer()
            }
        }
        .frame(width: 240)
        .frame(maxHeight: .infinity, alignment: .top)
        .background(Brand.surface)
        .overlay(alignment: .leading) { Rectangle().fill(Brand.seam).frame(width: 1) }
    }

    /// Link to…: the other frames, one of which the element then opens.
    func linkMenu(_ selected: DesignSelection) -> some View {
        Menu {
            ForEach(design.state.frames.filter { $0.path != design.focus && $0.variantOf == nil }) { frame in
                Button(frame.name) { model.linkDesign(selected, to: frame.path) }
            }
        } label: {
            Text(DesignWords.linkTo).font(.system(size: 12))
        }
        .menuStyle(.borderlessButton).fixedSize()
        .disabled(design.selection.count != 1 || model.runningHere)
    }
}

/// One property: its label, the value (as adjusted, else as computed), and the tokens when the value is a colour or size.
struct DesignPropertyRow: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let label: String
    let property: String
    @State private var typed = ""
    @State private var editing = false

    var current: String {
        guard let selected = design.selection.first else { return "" }
        if let change = model.designAdjustments.first(where: { $0.selector == selected.selector && $0.property == property && $0.frame == design.focus }) { return change.shown }
        return selected.tokens[property] ?? selected.styles[property] ?? ""
    }

    var tokens: [DesignToken] {
        let colour = ["color", "background-color"].contains(property)
        return design.state.tokens.filter { colour ? $0.kind == .color : $0.kind == .length && !property.hasPrefix("font-family") && !["display", "flex-direction", "align-items", "justify-content"].contains(property) }
    }

    var body: some View {
        HStack(spacing: 6) {
            Text(label).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 74, alignment: .leading)
            TextField("", text: Binding(get: { editing ? typed : current }, set: { typed = $0; editing = true }))
                .textFieldStyle(.roundedBorder).font(.system(size: 12, design: .monospaced))
                .onSubmit { commit() }
            if !tokens.isEmpty {
                Menu {
                    ForEach(tokens, id: \.name) { token in
                        Button("\(token.name) · \(token.value)") { apply(token.value, token: token.name) }
                    }
                } label: { Image(systemName: "circle.hexagongrid").font(.system(size: 11)) }
                .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize().foregroundStyle(Brand.muted)
                .help("Tokens")
            }
        }
        .onChange(of: design.selection) { editing = false }
    }

    func commit() {
        let value = typed.trimmingCharacters(in: .whitespaces)
        editing = false
        guard !value.isEmpty, value != current else { return }
        if value.hasPrefix("--"), design.state.tokens.contains(where: { $0.name == value }) { apply(value, token: value) } else { apply(value, token: nil) }
    }

    /// A token's value is shown as the token's name and written as var(--name); several selected all change.
    func apply(_ value: String, token: String?) {
        let shown = token.flatMap { name in design.state.tokens.first { $0.name == name }?.value } ?? value
        for element in design.selection { model.adjustDesign(element, property: property, value: shown, token: token) }
    }
}

/// Above the message box while adjustments wait: `3 adjustments · home.html`, Before/After, Undo, Clear, Apply myself and
/// Send to Mason.
struct DesignAdjustmentsBar: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let adjustments: [DesignAdjustment]

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "slider.horizontal.3").font(.system(size: 12)).foregroundStyle(Brand.accent)
            VStack(alignment: .leading, spacing: 1) {
                Text(DesignAdjust.bar(adjustments)).font(.system(size: Size.ui, weight: .medium)).foregroundStyle(Brand.ink).lineLimit(1)
                Text(DesignWords.adjustmentsLine).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1)
            }
            Spacer(minLength: 6)
            Button(DesignWords.beforeAfter) { model.toggleDesignBefore() }
                .buttonStyle(ShellButtonStyle(primary: design.showingBefore))
            Button(DesignWords.undo) { model.undoDesignAdjustment() }.buttonStyle(ShellButtonStyle())
            Button(DesignWords.clear) { model.clearDesignAdjustments() }.buttonStyle(ShellButtonStyle())
            Button(DesignWords.applyMyself) { model.applyDesignAdjustments() }.buttonStyle(ShellButtonStyle()).disabled(model.runningHere)
            Button(DesignWords.sendToMason) { model.sendDesignAdjustments() }.buttonStyle(ShellButtonStyle(primary: true)).disabled(model.running)
        }
        .padding(.horizontal, 12).padding(.vertical, 8)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
    }
}

/// Above the message box: the Start a design panel while it is open, and the adjustments bar while adjustments wait.
struct DesignComposerExtras: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let session: Session

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            // A proposal waiting in .mason/design-proposal/ shows its review card again after the app starts, unless a
            // card in this thread already shows it (design-live.md §4).
            if design.proposalWaiting, !design.reviewing, !shownInThread, let workspace = try? Workspace(path: session.workspace),
               let card = DesignProposal.reviewCard(workspace, session: session) {
                DesignResultCard(card: card)
            }
            if design.startShown { DesignStartPanel(design: design, session: session) }
            let adjustments = session.designState.adjustments
            if !adjustments.isEmpty { DesignAdjustmentsBar(design: design, adjustments: adjustments) }
        }
        .task(id: session.workspace) { design.use(session.workspace) }
    }

    var shownInThread: Bool {
        session.turns.contains { turn in !turn.undone && turn.changes.contains { $0.path.hasPrefix(DesignProposal.folder + "/") && !$0.deleted } }
    }
}

// MARK: the design system review (§4)

/// The proposal read from the project, grouped; Keep or Drop each item, Keep all, and Done writes only kept items.
struct DesignReviewView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let session: Session

    var items: [DesignProposal.Item] {
        guard let workspace = try? Workspace(path: session.workspace) else { return [] }
        return DesignProposal.items(workspace)
    }

    var body: some View {
        let all = items
        let kept = all.filter { DesignProposal.kept($0, in: session) }.count
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Button(DesignWords.back) { design.reviewing = false }.buttonStyle(LinkButtonStyle(size: 12))
                Text(DesignWords.reviewTitle).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer(minLength: 8)
                Button(DesignWords.keepAll) { model.keepAllProposal() }.buttonStyle(ShellButtonStyle())
            }
            .padding(.horizontal, 12).frame(height: 40)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            ScrollView {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(DesignProposal.Group.allCases, id: \.self) { group in
                        let rows = all.filter { $0.group == group }
                        if !rows.isEmpty {
                            Text(group.rawValue).font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.muted).padding(.top, 10)
                            ForEach(rows) { item in row(item) }
                        }
                    }
                }
                .padding(.horizontal, 16).padding(.bottom, 16)
            }
            HStack(spacing: 8) {
                Text(DesignWords.keptOf(kept, all.count)).font(.system(size: 12)).foregroundStyle(Brand.ink).monospacedDigit()
                Text(DesignWords.onlyKept).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                Spacer(minLength: 8)
                Button(DesignWords.done) { model.finishProposal() }.buttonStyle(ShellButtonStyle(primary: true)).disabled(all.isEmpty || model.runningHere)
            }
            .padding(.horizontal, 12).frame(height: 44)
            .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
        }
        .background(Brand.background)
    }

    func row(_ item: DesignProposal.Item) -> some View {
        let keep = DesignProposal.kept(item, in: session)
        return HStack(spacing: 8) {
            if item.group == .colours {
                RoundedRectangle(cornerRadius: 4).fill(Color(hexString: item.value) ?? Brand.selected).frame(width: 18, height: 18)
                    .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
            }
            Text(item.name).font(.system(size: 12)).foregroundStyle(keep ? Brand.ink : Brand.muted).strikethrough(!keep)
            Text(item.value).font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.tail)
            Spacer(minLength: 8)
            FilterSegments(options: [DesignWords.keepItem, DesignWords.drop], chosen: keep ? DesignWords.keepItem : DesignWords.drop, title: { $0 }) { choice in
                model.keepProposalItem(item.id, choice == DesignWords.keepItem)
            }
        }
        .frame(minHeight: Size.row)
    }
}

// MARK: History (§5)

/// The focused frame's versions, newest first: Now, then each version; click to show it, Before/After against now,
/// Restore and Name this version.
struct DesignHistoryStrip: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    @State private var name = ""

    var body: some View {
        let versions = design.versions()
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 8) {
                Text(DesignWords.historyHeader(versions.count)).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer(minLength: 8)
                if let file = design.historyFile {
                    Button(DesignWords.beforeAfter) { design.historyNow.toggle() }.buttonStyle(ShellButtonStyle(primary: design.historyNow))
                    Button(DesignWords.nameVersion) { name = versions.first { $0.file == file }?.name ?? ""; design.naming = true }
                        .buttonStyle(ShellButtonStyle())
                        .popover(isPresented: $design.naming, arrowEdge: .top) {
                            HStack(spacing: 8) {
                                TextField(DesignWords.nameVersion, text: $name).textFieldStyle(.roundedBorder).frame(width: 220)
                                    .onSubmit { save(file) }
                                Button("Save") { save(file) }.buttonStyle(ShellButtonStyle(primary: true))
                                    .disabled(name.trimmingCharacters(in: .whitespaces).isEmpty)
                            }
                            .padding(12)
                        }
                    Button(DesignWords.restore) { model.restoreDesignVersion(file) }.buttonStyle(ShellButtonStyle(primary: true)).disabled(model.runningHere)
                }
            }
            ScrollView(.horizontal) {
                HStack(spacing: 8) {
                    chip(DesignWords.now, caption: "", on: design.historyFile == nil) { design.historyFile = nil; design.historyNow = false }
                    ForEach(versions) { entry in
                        chip(entry.name ?? (entry.request.isEmpty ? DesignVersions.caption(entry) : entry.request), caption: DesignVersions.caption(entry), on: design.historyFile == entry.file) {
                            design.historyFile = entry.file; design.historyNow = false
                        }
                    }
                }
            }
        }
        .padding(.horizontal, 12).padding(.vertical, 8)
        .background(Brand.surface)
        .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
    }

    func save(_ file: String) {
        let trimmed = name.trimmingCharacters(in: .whitespaces)
        guard !trimmed.isEmpty else { return }
        model.nameDesignVersion(file, trimmed)
        design.naming = false
    }

    func chip(_ title: String, caption: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: 12, weight: on ? .medium : .regular)).foregroundStyle(Brand.ink).lineLimit(1)
                if !caption.isEmpty { Text(caption).font(.system(size: 10)).foregroundStyle(Brand.muted).lineLimit(1) }
            }
            .frame(maxWidth: 160, alignment: .leading)
            .padding(.horizontal, 8).padding(.vertical, 5)
            .background(on ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: Size.radius))
            .overlay(RoundedRectangle(cornerRadius: Size.radius).stroke(Brand.seam, lineWidth: 1))
        }
        .buttonStyle(.plain)
    }
}

// MARK: Start a design (§6)

/// Above the message box: What, Look, Design system and References; the box itself is Describe it.
struct DesignStartPanel: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let session: Session
    @State private var capturing = false
    @State private var address = ""
    @State private var problem = ""

    var systems: [String] {
        let names = design.state.systems.map(\.name)
        return names + (names.isEmpty ? [DesignWords.noneYet, DesignWords.makeOneFirst] : [DesignWords.noneYet])
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(DesignWords.startDesign).font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer()
                Button { design.startShown = false } label: { Image(systemName: "xmark").font(.system(size: 10)) }
                    .buttonStyle(.plain).foregroundStyle(Brand.muted).accessibilityLabel("Close")
            }
            line(DesignWords.what) {
                FilterSegments(options: DesignWords.whatChoices, chosen: design.startChoices.what, title: { $0 }) { design.startChoices.what = $0 }
            }
            line(DesignWords.look) {
                FilterSegments(options: DesignWords.lookChoices, chosen: design.startChoices.look, title: { $0 }) { design.startChoices.look = $0 }
                if design.startChoices.look == DesignWords.sketch { Text(DesignWords.sketchHint).font(.system(size: 11)).foregroundStyle(Brand.muted) }
            }
            line(DesignWords.designSystem) {
                FilterSegments(options: systems, chosen: design.startChoices.system ?? DesignWords.noneYet, title: { $0 }) { choice in
                    if choice == DesignWords.makeOneFirst { design.startShown = false; model.makeDesignSystem(); return }
                    design.startChoices.system = choice == DesignWords.noneYet ? nil : choice
                }
            }
            line(DesignWords.references) {
                Button(DesignWords.attachPictures) { attach() }.buttonStyle(ShellButtonStyle())
                Button(DesignWords.capturePage) { capturing = true }.buttonStyle(ShellButtonStyle())
                    .popover(isPresented: $capturing, arrowEdge: .bottom) { capture }
                ForEach(design.startChoices.references, id: \.self) { path in
                    HStack(spacing: 4) {
                        Text((path as NSString).lastPathComponent).font(.system(size: 11)).lineLimit(1)
                        Button { design.startChoices.references.removeAll { $0 == path } } label: { Image(systemName: "xmark").font(.system(size: 9)) }
                            .buttonStyle(.plain).accessibilityLabel("Remove")
                    }
                    .foregroundStyle(Brand.muted)
                    .padding(.horizontal, 6).padding(.vertical, 3)
                    .background(Brand.selected, in: RoundedRectangle(cornerRadius: 5))
                }
            }
            HStack(spacing: 8) {
                Text(DesignWords.describeIt).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 96, alignment: .leading)
                Text(DesignWords.startFooter).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(2)
                Spacer(minLength: 6)
                Button(DesignWords.draw) { model.send() }.buttonStyle(ShellButtonStyle(primary: true))
                    .disabled(model.running || model.draft.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(12)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
    }

    func line<Content: View>(_ title: String, @ViewBuilder content: () -> Content) -> some View {
        HStack(spacing: 8) {
            Text(title).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 96, alignment: .leading)
            content()
            Spacer(minLength: 0)
        }
    }

    /// Pictures are copied into design/assets/ so the model can read them.
    func attach() {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = true
        panel.allowedContentTypes = [.png, .jpeg, .gif, .webP, .image]
        guard panel.runModal() == .OK, let workspace = try? Workspace(path: session.workspace) else { return }
        for url in panel.urls {
            let target = "design/assets/" + url.lastPathComponent
            guard let data = try? Data(contentsOf: url), let destination = try? workspace.resolve(target) else { continue }
            try? FileManager.default.createDirectory(at: destination.deletingLastPathComponent(), withIntermediateDirectories: true)
            if (try? data.write(to: destination)) != nil, !design.startChoices.references.contains(target) { design.startChoices.references.append(target) }
        }
    }

    var capture: some View {
        VStack(alignment: .leading, spacing: 8) {
            TextField("http://localhost:5173/pricing", text: $address).textFieldStyle(.roundedBorder).frame(width: 300)
                .onSubmit { take() }
            if !problem.isEmpty { Text(problem).font(.system(size: 11)).foregroundStyle(Brand.critical).frame(width: 300, alignment: .leading) }
            HStack { Spacer(); Button(DesignWords.capturePage.replacingOccurrences(of: "…", with: "")) { take() }.buttonStyle(ShellButtonStyle(primary: true)) }
        }
        .padding(12)
    }

    func take() {
        guard let workspace = try? Workspace(path: session.workspace) else { return }
        let url = address
        problem = ""
        Task {
            do {
                let path = try await DesignStart.capture(workspace, url: url)
                design.startChoices.references.append(path)
                capturing = false
            } catch { problem = (error as? MasonError)?.description ?? error.localizedDescription }
        }
    }
}

// MARK: Draw (§7)

/// The marks of one frame, drawn in the accent colour at a scale (frame pixels × scale).
struct DesignMarksDrawing: View {
    let marks: [DesignMark]
    let scale: Double
    var live: [CGPoint] = []
    var liveKind: DesignMark.Kind = .pen

    var body: some View {
        Canvas { context, _ in
            let style = StrokeStyle(lineWidth: 3, lineCap: .round, lineJoin: .round)
            let ink = Brand.markAccent
            for mark in marks {
                let points = mark.points.compactMap { $0.count >= 2 ? CGPoint(x: $0[0] * scale, y: $0[1] * scale) : nil }
                context.stroke(DesignMarksDrawing.path(mark.kind, points), with: .color(ink), style: style)
            }
            if !live.isEmpty { context.stroke(DesignMarksDrawing.path(liveKind, live), with: .color(ink), style: style) }
        }
        .allowsHitTesting(false)
    }

    static func path(_ kind: DesignMark.Kind, _ points: [CGPoint]) -> Path {
        var path = Path()
        guard let first = points.first, let last = points.last else { return path }
        switch kind {
        case .pen:
            path.move(to: first)
            for point in points.dropFirst() { path.addLine(to: point) }
        case .box:
            path.addRect(CGRect(x: min(first.x, last.x), y: min(first.y, last.y), width: abs(last.x - first.x), height: abs(last.y - first.y)))
        case .arrow:
            path.move(to: first); path.addLine(to: last)
            let angle: CGFloat = atan2(last.y - first.y, last.x - first.x), head: CGFloat = 12
            for side: CGFloat in [-0.5, 0.5] {
                path.move(to: last)
                path.addLine(to: CGPoint(x: last.x - head * cos(angle + side), y: last.y - head * sin(angle + side)))
            }
        }
        return path
    }
}

/// Over the focused frame while Draw is on: drag to draw; the eraser takes the mark it touches.
struct DesignDrawOverlay: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let frame: DesignFrame
    let scale: Double
    let marks: [DesignMark]
    @State private var points: [CGPoint] = []

    var body: some View {
        DesignMarksDrawing(marks: marks, scale: scale, live: points, liveKind: design.drawKind)
            .overlay {
                if design.tool == "draw" {
                    Color.clear.contentShape(Rectangle())
                        .gesture(DragGesture(minimumDistance: 0)
                            .onChanged { drag in if !design.erasing { points.append(drag.location) } }
                            .onEnded { drag in finish(drag.location) })
                }
            }
    }

    func finish(_ end: CGPoint) {
        defer { points = [] }
        let k = CGFloat(max(scale, 0.01))
        if design.erasing { model.eraseDesignMark(frame: frame.path, at: CGPoint(x: end.x / k, y: end.y / k)); return }
        guard points.count > 1 else { return }
        let kept: [CGPoint] = design.drawKind == .pen ? points : [points[0], points[points.count - 1]]
        model.addDesignMark(DesignMark(frame: frame.path, kind: design.drawKind, points: kept.map { [Double($0.x / k).rounded(), Double($0.y / k).rounded()] }))
    }
}

/// Pen, Arrow, Box and Eraser, and Clear, over the frame while Draw is on.
struct DesignDrawTools: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel

    var body: some View {
        HStack(spacing: 4) {
            tool("Pen", "pencil.tip", on: !design.erasing && design.drawKind == .pen) { design.erasing = false; design.drawKind = .pen }
            tool("Arrow", "arrow.up.right", on: !design.erasing && design.drawKind == .arrow) { design.erasing = false; design.drawKind = .arrow }
            tool("Box", "rectangle", on: !design.erasing && design.drawKind == .box) { design.erasing = false; design.drawKind = .box }
            tool("Eraser", "eraser", on: design.erasing) { design.erasing = true }
            Divider().frame(height: 16)
            Button(DesignWords.clear) { model.clearDesignMarks() }.buttonStyle(ShellButtonStyle(height: 24, size: 12))
        }
        .padding(4)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 8))
        .overlay(RoundedRectangle(cornerRadius: 8).stroke(Brand.seam, lineWidth: 1))
        .shadow(color: .black.opacity(0.08), radius: 4, y: 2)
    }

    func tool(_ name: String, _ icon: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: icon).font(.system(size: 12))
                .foregroundStyle(on ? Brand.accent : Brand.muted)
                .frame(width: 26, height: 24)
                .background(on ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 5))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(name)
        .accessibilityLabel(name)
        .accessibilityAddTraits(on ? .isSelected : [])
    }
}

/// `Drawing · home.html ×` on the message box while marks wait.
struct DesignMarksChip: View {
    @EnvironmentObject var model: AppModel
    let marks: [DesignMark]

    var body: some View {
        if let text = DesignMarks.chip(marks) {
            HStack(spacing: 4) {
                Image(systemName: "pencil.tip").font(.system(size: 10)).foregroundStyle(Brand.accent)
                Text(text).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1)
                Button { model.clearDesignMarks() } label: { Image(systemName: "xmark").font(.system(size: 9)) }
                    .buttonStyle(.plain).foregroundStyle(Brand.muted).accessibilityLabel("Clear the marks")
            }
            .padding(.horizontal, 7).padding(.vertical, 3)
            .background(Brand.selected, in: RoundedRectangle(cornerRadius: 5))
            .help(DesignWords.marks(marks.count))
        }
    }
}

// MARK: Play (§8)

/// Play: one frame at full size, its links move between frames; Back, Esc to leave, a dot per frame visited and the trail.
struct DesignPlayView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    let scale: (DesignFrame) -> Double

    var body: some View {
        let trail = design.trail ?? DesignPlay.Trail(start: "")
        VStack(spacing: 0) {
            HStack(spacing: 8) {
                Button("‹ Back") { model.backPlay() }.buttonStyle(LinkButtonStyle(size: 12))
                Text(DesignWords.playHeader(DesignState.name(of: trail.current))).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer(minLength: 8)
                Text(DesignWords.escToLeave).font(.system(size: 11)).foregroundStyle(Brand.muted)
                Button { design.trail = nil } label: { Image(systemName: "xmark").font(.system(size: 11)) }
                    .buttonStyle(.plain).foregroundStyle(Brand.muted).accessibilityLabel("Leave Play")
            }
            .padding(.horizontal, 12).frame(height: 40)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            if let frame = design.state.frame(trail.current) {
                let shown = scale(frame)
                ScrollView([.horizontal, .vertical]) {
                    DesignFrameView(design: design, frame: frame, scale: shown, interactive: true, playing: true)
                        .frame(width: Double(frame.width) * shown, height: Double(frame.height) * shown)
                        .clipShape(RoundedRectangle(cornerRadius: 4))
                        .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
                        .padding(24)
                }
                .background(Brand.background)
            }
            HStack(spacing: 8) {
                HStack(spacing: 5) {
                    ForEach(Array(trail.frames.enumerated()), id: \.offset) { index, _ in
                        Circle().fill(index == trail.frames.count - 1 ? Brand.accent : Brand.muted.opacity(0.4)).frame(width: 6, height: 6)
                    }
                }
                Text(trail.line).font(.system(size: 12)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.head)
                Spacer(minLength: 8)
                Text(design.playNote.isEmpty ? DesignWords.linksMove : design.playNote)
                    .font(.system(size: 12)).foregroundStyle(design.playNote.isEmpty ? Brand.muted : Brand.caution).lineLimit(1)
            }
            .padding(.horizontal, 12).frame(height: 36)
            .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
        }
    }
}

/// Where each tile sits on the canvas, for the link arrows.
struct DesignTileBounds: PreferenceKey {
    static let defaultValue: [String: Anchor<CGRect>] = [:]
    static func reduce(value: inout [String: Anchor<CGRect>], nextValue: () -> [String: Anchor<CGRect>]) {
        value.merge(nextValue()) { $1 }
    }
}

/// A single source fans out into the dedicated space between columns.
struct DesignConnections: View {
    let links: [DesignLinks.Link]
    let bounds: [String: Anchor<CGRect>]
    let proxy: GeometryProxy

    var body: some View {
        Canvas { context, _ in
            for (index, link) in links.enumerated() {
                guard let fromAnchor = bounds[link.from] else { continue }
                let from = proxy[fromAnchor]
                guard let target = bounds[link.to] else { continue }
                let to = proxy[target]
                let fraction = (CGFloat(index) + 0.5) / CGFloat(links.count)
                let start = CGPoint(x: from.maxX, y: from.minY + from.height * (0.2 + 0.6 * fraction))
                let end = CGPoint(x: to.minX, y: to.midY)
                let mid = (start.x + end.x) / 2
                let color = link.missing ? Brand.critical : Brand.accent
                var path = Path()
                path.move(to: start)
                path.addCurve(to: end, control1: CGPoint(x: mid, y: start.y), control2: CGPoint(x: mid, y: end.y))
                context.stroke(path, with: .color(color), style: StrokeStyle(lineWidth: 1.75, dash: link.missing ? [4, 3] : []))
                for point in [start, end] {
                    context.fill(Path(ellipseIn: CGRect(x: point.x - 4, y: point.y - 4, width: 8, height: 8)), with: .color(color))
                }
                let label = context.resolve(Text(link.label).font(.system(size: 12)).foregroundColor(Brand.ink))
                let width = label.measure(in: CGSize(width: 1000, height: 24)).width
                if width > 0, width + 32 < end.x - start.x {
                    let cy = (start.y + end.y) / 2
                    let rect = CGRect(x: mid - width / 2 - 8, y: cy - 11, width: width + 16, height: 22)
                    context.fill(Path(roundedRect: rect, cornerRadius: 5), with: .color(Brand.surface))
                    context.draw(label, at: CGPoint(x: mid, y: cy))
                }
            }
        }
        .allowsHitTesting(false)
    }
}
