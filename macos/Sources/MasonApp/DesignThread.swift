import SwiftUI
import WebKit
import MasonCore

// Design in the thread (docs/design/design-tools.md §4.6): "Drew N frames" and "Made the … design system" in the same
// card as Ready to review, and the message-box chip for comments on frames.

/// The card for frames a run drew or the design system it made: the pose, the headline and its line, the frames
/// (name and size) or the system's swatches, type and components, and Open in Design or Open.
struct DesignResultCard: View {
    @EnvironmentObject var model: AppModel
    let card: DesignCard

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                PoseImage(pose: .readyToReview, height: 28)
                VStack(alignment: .leading, spacing: 2) {
                    Text(card.headline).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
                    Text(card.line).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted).lineLimit(1)
                }
                Spacer(minLength: 8)
            }
            .padding(.horizontal, 14).padding(.vertical, 12)
            seam
            if card.kind == .frames { rows } else if card.kind == .review { review } else { system }
            seam
            HStack(spacing: 8) {
                Spacer(minLength: 8)
                Button(card.action) {
                    if card.kind == .review { model.openDesignReview() } else { model.openDesign(card.focus) }
                }
                    .buttonStyle(ShellButtonStyle(primary: true, height: 30, size: 13, padding: 12))
            }
            .padding(.horizontal, 14).padding(.vertical, 10)
            .background(Brand.background)
        }
        .background(Brand.surface)
        .clipShape(RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.seam, lineWidth: 1))
        .accessibilityElement(children: .contain)
        .accessibilityLabel(card.headline)
    }

    var seam: some View { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }

    var rows: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(card.rows, id: \.path) { row in
                Button { model.openDesign(row.path) } label: {
                    HStack(spacing: 8) {
                        Image(systemName: "rectangle.on.rectangle").font(.system(size: 11)).foregroundStyle(Brand.muted)
                        Text(row.name).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.ink).lineLimit(1)
                        Spacer(minLength: 8)
                        // What Mason checked (design-live.md §1): ✓ Checked, N issues or Not checked.
                        if let check = row.check { DesignCheckCaption(caption: row.caption, text: check) }
                        Text(row.size).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted)
                    }
                    .padding(.horizontal, 14).frame(height: Size.row).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(row.path)
            }
        }
        .padding(.vertical, 4)
    }

    /// The proposal to review (design-live.md §4): only kept items are written.
    var review: some View {
        Text(DesignWords.onlyKept).font(.system(size: 12)).foregroundStyle(Brand.muted)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 14).padding(.vertical, 10)
    }

    /// Swatches with their names, the type line, and up to three components in the system's own sample tokens.
    var system: some View {
        VStack(alignment: .leading, spacing: 10) {
            if !card.swatches.isEmpty {
                HStack(spacing: 10) {
                    ForEach(card.swatches, id: \.name) { swatch in
                        VStack(spacing: 4) {
                            RoundedRectangle(cornerRadius: 6).fill(Color(hexString: swatch.value) ?? Brand.selected)
                                .frame(width: 36, height: 28)
                                .overlay(RoundedRectangle(cornerRadius: 6).stroke(Brand.seam, lineWidth: 1))
                            Text(swatch.name.replacingOccurrences(of: "--color-", with: "").replacingOccurrences(of: "--", with: ""))
                                .font(.system(size: 10)).foregroundStyle(Brand.muted).lineLimit(1).frame(width: 52)
                        }
                    }
                }
            }
            if !card.typeLine.isEmpty { Text(card.typeLine).font(.system(size: 12)).foregroundStyle(Brand.ink) }
            if !card.components.isEmpty {
                HStack(spacing: 8) {
                    ForEach(card.components, id: \.self) { name in
                        // Drawn in the system's own tokens: this is a sample of the design, not Mason's chrome.
                        Text(name).font(.system(size: 12))
                            .foregroundStyle(Color(hexString: card.sample["ink"] ?? "") ?? Brand.ink)
                            .padding(.horizontal, 10).frame(height: 26)
                            .background(Color(hexString: card.sample["surface"] ?? "") ?? Brand.background,
                                        in: RoundedRectangle(cornerRadius: CGFloat(DesignState.number(card.sample["radius"] ?? "") ?? 6)))
                            .overlay(RoundedRectangle(cornerRadius: CGFloat(DesignState.number(card.sample["radius"] ?? "") ?? 6))
                                .stroke(Color(hexString: card.sample["accent"] ?? "") ?? Brand.seam, lineWidth: 1))
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 14).padding(.vertical, 12)
    }
}

/// The design cards of a finished turn, read from the project's design/ state.
enum DesignThread {
    @MainActor
    static func cards(_ turn: Turn, model: AppModel) -> [DesignCard] {
        guard let session = model.session, !turn.changes.isEmpty, !turn.undone, let workspace = try? Workspace(path: session.workspace) else { return [] }
        let state = model.design.workspace == session.workspace ? model.design.state : DesignState.load(workspace, home: model.dataHome)
        return DesignCard.cards(turn, state: state, workspace: workspace, session: session)
    }
}

/// `✓ Checked` in green, `N issues` in the caution colour, `Not checked` muted (design-live.md §1).
struct DesignCheckCaption: View {
    let caption: DesignFrameCheck.Caption?
    let text: String

    var body: some View {
        Text(text).font(.system(size: 11)).foregroundStyle(color).lineLimit(1)
    }

    var color: Color {
        switch caption {
        case .checked?: return Brand.success
        case .issues?: return Brand.caution
        case .notChecked?, nil: return Brand.muted
        }
    }
}

/// A reply's design blocks: each ```svg block as a still picture (drawn as it streams), each finished ```html block
/// with Open in Design, which makes it a frame.
struct DesignInlineBlocks: View {
    let answer: String
    let live: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            ForEach(Array(DesignInline.blocks(answer).enumerated()), id: \.offset) { _, block in
                switch block.kind {
                case .svg:
                    // Fitted inside 560×420, on white with the frame's border and shadow, so it reads in dark mode too.
                    let size = DesignInline.fitted(block.text)
                    InlineSVG(svg: DesignInline.still(block.text, complete: block.complete))
                        .frame(width: CGFloat(size.width), height: CGFloat(size.height))
                        .background(Color.white)
                        .clipShape(RoundedRectangle(cornerRadius: 4))
                        .overlay(RoundedRectangle(cornerRadius: 4).stroke(Brand.seam, lineWidth: 1))
                        .shadow(color: .black.opacity(0.12), radius: 6, y: 2)
                        .accessibilityLabel("Picture from the reply")
                case .html:
                    if !live && block.complete { InlineHTMLRow(block: block) }
                }
            }
        }
    }
}

/// Open in Design under a reply's ```html block.
struct InlineHTMLRow: View {
    @EnvironmentObject var model: AppModel
    let block: DesignInline.Block

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "rectangle.on.rectangle").font(.system(size: 11)).foregroundStyle(Brand.muted)
            Text("HTML page \(block.number)").font(.system(size: 12)).foregroundStyle(Brand.muted)
            Spacer(minLength: 8)
            Button(DesignWords.openInDesign) { model.openInlineHTML(block) }
                .buttonStyle(ShellButtonStyle(height: 26, size: 12))
                .disabled(model.running)
        }
    }
}

/// A still SVG: no scripts run, and nothing loads from anywhere.
struct InlineSVG: NSViewRepresentable {
    let svg: String

    func makeNSView(context: Context) -> WKWebView {
        let configuration = WKWebViewConfiguration()
        // Its own policy keeps the picture from loading anything, so it needn't wait for the gate. That holds what comes of
        // a click on a link in it.
        _ = LoopbackGate(configuration)
        configuration.defaultWebpagePreferences.allowsContentJavaScript = false
        let view = WKWebView(frame: .zero, configuration: configuration)
        view.navigationDelegate = context.coordinator
        return view
    }

    /// Remembers the page last drawn, so a redraw happens only when the picture grew, and lets the picture lead nowhere.
    final class Coordinator: NSObject, WKNavigationDelegate {
        var shown = ""
        func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
            decisionHandler(navigationAction.request.url?.absoluteString == "about:blank" ? .allow : .cancel)
        }
    }
    func makeCoordinator() -> Coordinator { Coordinator() }

    func updateNSView(_ view: WKWebView, context: Context) {
        let page = DesignInline.page(svg)
        guard context.coordinator.shown != page else { return }
        context.coordinator.shown = page
        view.loadHTMLString(page, baseURL: nil)
    }
}

/// The message-box chip for comments on frames: `{N} comment · {frame}` with ×, which removes them and their pins.
struct DesignCommentsChip: View {
    @EnvironmentObject var model: AppModel
    let comments: [ReviewComment]

    var body: some View {
        HStack(spacing: 4) {
            Button { model.openDesign(comments.first?.path) } label: {
                Text(DesignWords.chip(comments)).font(.system(size: 11)).foregroundStyle(Brand.ink).lineLimit(1)
            }
            .buttonStyle(.plain)
            .help("Show them in Design")
            Button { model.clearDesignComments() } label: { Image(systemName: "xmark").font(.system(size: 9, weight: .semibold)) }
                .buttonStyle(.plain).foregroundStyle(Brand.muted)
                .accessibilityLabel("Remove the comments")
        }
        .padding(.horizontal, 7).padding(.vertical, 3)
        .background(Brand.selected, in: RoundedRectangle(cornerRadius: 5))
    }
}
