import SwiftUI
import AppKit
import MasonCore

// The Look bar and the Match list of the Design tab (docs/design/design-canvas.md §6, §7). The rules are in MasonCore.

/// The bar over the bottom of the canvas: the design system's colours, spacing, corners and titles, on every page at once.
struct DesignLookBar: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel
    @ObservedObject var tuning: DesignTuning
    let look: DesignLook
    /// One row while it fits; the sliders take a second one, and the buttons a third, as the tab narrows.
    let rows: Int
    /// The control the keyboard is on, so Space keeps its meaning there.
    @FocusState private var part: String?

    var body: some View {
        content
            .padding(.horizontal, 16).padding(.top, 10).padding(.bottom, 12)
            .frame(maxWidth: .infinity)
            .background(Brand.surface, in: RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).stroke(Brand.seam, lineWidth: 1))
            .contentShape(Rectangle())
            .onChange(of: part) { _, now in
                if now != "before" { design.holdBefore(false) }
                design.lookPart = now
            }
            .onDisappear { DesignColourPanel.shared.close() }
            .accessibilityElement(children: .contain)
            .accessibilityLabel(DesignLook.title)
    }

    @ViewBuilder
    private var content: some View {
        if rows == 1 {
            HStack(alignment: .bottom, spacing: 22) { colours; sliders; buttons }
        } else if rows == 2 {
            VStack(spacing: 10) {
                HStack(alignment: .bottom, spacing: 22) { colours; Spacer(minLength: 0); buttons }
                sliders
            }
        } else {
            VStack(spacing: 10) {
                HStack(spacing: 0) { colours; Spacer(minLength: 0) }
                sliders
                HStack(spacing: 0) { Spacer(minLength: 0); buttons }
            }
        }
    }

    private func caption(_ text: String) -> some View {
        Text(text).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
    }

    // MARK: colours

    @ViewBuilder
    private var colours: some View {
        if !look.colours.isEmpty {
            HStack(alignment: .bottom, spacing: 14) {
                VStack(alignment: .leading, spacing: 4) {
                    caption(DesignLook.coloursWord)
                    HStack(spacing: 8) {
                        ForEach(look.colours) { family in well(family) }
                    }
                    .frame(height: 32)
                }
                Button(DesignLook.shuffle) { design.shuffleLook() }
                    .buttonStyle(ShellButtonStyle(height: 32))
                    .focused($part, equals: "shuffle")
                    .help(DesignLook.shuffle + " · Space")
            }
            .fixedSize()
        }
    }

    private func well(_ family: DesignLook.Family) -> some View {
        let hex: String = look.shown(family, tuning.state)
        let shape = RoundedRectangle(cornerRadius: 6)
        return Button { choose(family, hex) } label: {
            shape.fill(Color(hexString: hex) ?? Color.clear)
                .overlay(shape.stroke(Color.gray.opacity(0.25), lineWidth: 1))
                .frame(width: 28, height: 28)
                .contentShape(shape)
        }
        .buttonStyle(.plain)
        .focused($part, equals: family.base)
        .help(family.label)
        .accessibilityLabel(family.label + " colour, " + hex)
    }

    private func choose(_ family: DesignLook.Family, _ hex: String) {
        let design: DesignModel = self.design
        let look: DesignLook = self.look
        DesignColourPanel.shared.open(hex) { chosen in
            var next: DesignLookState = design.tuning.state
            guard design.lookOpen, look.shown(family, next) != chosen else { return }
            next.colours[family.base] = chosen
            design.setLook(next, wave: false)
        }
    }

    // MARK: sliders

    private var sliders: some View {
        HStack(alignment: .top, spacing: 18) {
            if !look.spaces.isEmpty {
                slider(DesignLook.spacing, value: tuning.state.spacing, in: 0.6...1.6, by: 0.02) { state, value in state.spacing = value }
            }
            if !look.corners.isEmpty {
                let own: Double = look.corner
                slider(DesignLook.cornersWord, value: tuning.state.corners ?? own, in: 0...max(28, own), by: 1) { state, value in state.corners = value == own ? nil : value }
            } else if look.ownCorners {
                VStack(alignment: .leading, spacing: 4) {
                    caption(DesignLook.cornersWord)
                    caption(DesignLook.ownCornersWord).opacity(0.8).frame(height: 32)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            if !look.sizes.isEmpty {
                slider(DesignLook.titles, value: tuning.state.titles, in: 0.75...1.25, by: 0.01) { state, value in state.titles = value }
            }
        }
        .frame(maxWidth: .infinity)
    }

    private func slider(_ name: String, value: Double, in range: ClosedRange<Double>, by step: Double, _ change: @escaping (inout DesignLookState, Double) -> Void) -> some View {
        let binding = Binding<Double>(get: { value }, set: { wanted in
            var next: DesignLookState = tuning.state
            change(&next, DesignLook.step(wanted, by: step))
            if next != tuning.state { design.setLook(next, wave: false) }
        })
        return VStack(alignment: .leading, spacing: 4) {
            caption(name)
            Slider(value: binding, in: range)
                .controlSize(.small)
                .focused($part, equals: name)
                .accessibilityLabel(name)
                .frame(height: 32)
        }
        .frame(minWidth: 90, maxWidth: .infinity, alignment: .leading)
    }

    // MARK: buttons

    private var buttons: some View {
        let changed: Bool = tuning.state.changed
        return HStack(spacing: 10) {
            Button(DesignLook.before) {}
                .buttonStyle(ShellButtonStyle(height: 32, pressed: { down in design.holdBefore(down) }))
                .focused($part, equals: "before")
                .disabled(!changed)
            Button(DesignWords.reset) { design.setLook(DesignLookState(), wave: true) }
                .buttonStyle(ShellButtonStyle(height: 32))
                .focused($part, equals: "reset")
                .disabled(!changed)
            Button(DesignWords.keep) { model.keepDesignLook() }
                .buttonStyle(ShellButtonStyle(primary: true, height: 32))
                .focused($part, equals: "keep")
                .disabled(!changed || model.running)
        }
        .fixedSize()
    }
}

/// The system's colour panel for the Look bar's wells: it says each colour as it is chosen.
@MainActor
final class DesignColourPanel: NSObject {
    static let shared = DesignColourPanel()
    private var chosen: ((String) -> Void)?

    func open(_ hex: String, _ chosen: @escaping (String) -> Void) {
        let panel = NSColorPanel.shared
        // The colour is set before the panel reports to this well, or the last one would take it.
        self.chosen = nil
        panel.showsAlpha = false
        panel.isContinuous = true
        panel.setTarget(self)
        panel.setAction(#selector(changed(_:)))
        panel.color = NSColor(Color(hexString: hex) ?? Color.black)
        self.chosen = chosen
        panel.orderFront(nil)
    }

    func close() {
        guard chosen != nil else { return }
        chosen = nil
        let panel = NSColorPanel.shared
        panel.setTarget(nil)
        panel.setAction(nil)
        panel.orderOut(nil)
    }

    @objc private func changed(_ sender: NSColorPanel) { chosen?(Color(nsColor: sender.color).hexString) }
}

/// The Match list: each finding with what settles it.
struct DesignMatchList: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var design: DesignModel

    @ViewBuilder
    var body: some View {
        // A short list is as high as it needs; a long one scrolls.
        if design.findings.count > 4 { ScrollView { list }.frame(width: 352, height: 440) } else { list.frame(width: 352) }
    }

    private var list: some View {
        VStack(alignment: .leading, spacing: 14) {
            ForEach(design.findings) { finding in
                if finding.id != design.findings.first?.id { Rectangle().fill(Brand.seam).frame(height: 1) }
                section(finding)
            }
        }
        .padding(16)
    }

    private func section(_ finding: DesignMatch.Finding) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(finding.title).font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink)
            Text(finding.detail).font(.system(size: 13)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 8) {
                ForEach(finding.uses, id: \.token) { use in
                    Button(use.label) { model.useDesignMatch(use) }
                        .buttonStyle(ShellButtonStyle(primary: use == finding.uses.first))
                        .disabled(model.running)
                        .accessibilityLabel(use.label + ", " + finding.title)
                }
                if finding.uses.isEmpty {
                    Button(DesignMatch.ask) { model.askToMatch(finding) }
                        .buttonStyle(ShellButtonStyle())
                        .accessibilityLabel(DesignMatch.ask + ", " + finding.title)
                }
                Button(DesignMatch.leave) { model.leaveDesignMatch(finding) }
                    .buttonStyle(.plain).font(.system(size: 12)).foregroundStyle(Brand.muted)
                    .padding(.horizontal, 6)
                    .accessibilityLabel(DesignMatch.leave + ", " + finding.title)
            }
            .padding(.top, 6)
        }
    }
}
