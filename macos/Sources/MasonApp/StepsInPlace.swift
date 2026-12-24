import SwiftUI
import AppKit
import MasonCore

// Steps open in place (docs/design/steps-and-rewind.md §2, board S1). The "Worked …" line opens into one row per step:
// chevron · kind glyph · label · detail on the right. Each row opens under itself: an edit's first diff lines with
// "N more lines · Open in Changes", a command's output in a dark box, the files read, a browser check's pages. With
// "Show full step details" (⋯ menu) every row starts open with its full output. There is no Moments feed.

extension AppModel {
    /// Shows a file in the Files panel.
    func openFile(_ path: String, line: Int = 1) {
        fileLine = line
        fileShown = path
        panel = "files"
        showChanges = true
    }
}

/// `Worked 1m 12s · created 6 files · ran 1 command · checked in a browser`; opened, one row per step, in a white card.
struct WorkFold: View {
    @EnvironmentObject var model: AppModel
    let turn: Turn
    let activities: [Activity]
    let live: Bool
    @State private var open = false

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            TimelineView(.periodic(from: .now, by: live ? 1 : 3600)) { context in
                Button { open.toggle() } label: {
                    HStack(spacing: 8) {
                        Image(systemName: "chevron.right").font(.system(size: 9, weight: .semibold))
                            .rotationEffect(.degrees(open ? 90 : 0))
                        Text(WorkLine.text(turn: turn, activities: activities, running: live, now: context.date)).lineLimit(1)
                        Spacer(minLength: 0)
                    }
                    .font(.system(size: 12))
                    .foregroundStyle(Brand.muted)
                    .padding(.horizontal, 12)
                    .frame(height: 34)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(open ? "Fold the steps" : "Show each step")
            }
            if open {
                Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1)
                VStack(alignment: .leading, spacing: 0) {
                    ForEach(Array(Steps.entries(turn, activities: activities).enumerated()), id: \.offset) { _, entry in
                        switch entry {
                        case .thought(let seconds):
                            Text("Thought for \(max(1, Int(bounded: seconds.rounded())))s").font(.system(size: 12)).foregroundStyle(Brand.muted)
                                .padding(.horizontal, 12).frame(height: 26)
                        case .note(let text):
                            Text(MarkdownBlockView.inline(text)).font(.system(size: 12.5)).foregroundStyle(Brand.ink.opacity(0.85))
                                .fixedSize(horizontal: false, vertical: true)
                                .padding(.horizontal, 12).padding(.vertical, 5)
                        case .step(let row):
                            StepRowView(row: row, activities: activities, changes: turn.changes)
                        case .marker(let text):
                            Text(text).font(.system(size: 12)).foregroundStyle(Brand.muted)
                                .padding(.horizontal, 12).frame(height: 26)
                        }
                    }
                }
                .padding(.vertical, 4)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Brand.surface)
        .clipShape(RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
    }
}

/// One step: a 30 point row that opens in place.
struct StepRowView: View {
    @EnvironmentObject var model: AppModel
    let row: StepRow
    let activities: [Activity]
    let changes: [FileChange]
    /// nil follows "Show full step details"; a click sets it.
    @State private var opened: Bool?
    @Environment(\.openSettings) private var openSettings

    /// A web search in this step failed: its words name the provider and the problem, and Settings › Web search fixes it.
    var searchFailed: Bool {
        row.failed && row.indices.contains { $0 < activities.count && activities[$0].tool == "web_search" && activities[$0].state == .failed }
    }

    var isOpen: Bool { opened ?? model.fullStepDetails }

    var glyphColour: Color {
        if row.failed { return Brand.critical }
        switch row.kind {
        case .edit, .page: return Brand.success
        case .command: return Brand.ink.opacity(0.7)
        default: return Brand.muted
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Button { opened = !isOpen } label: {
                HStack(spacing: 10) {
                    Image(systemName: isOpen ? "chevron.down" : "chevron.right").font(.system(size: 8, weight: .bold))
                        .foregroundStyle(isOpen ? Brand.ink : Brand.muted).frame(width: 10)
                    Text(row.glyph)
                        .font(row.kind == .command ? .system(size: 11, design: .monospaced) : .system(size: 13))
                        .foregroundStyle(glyphColour).frame(width: 14)
                    label
                    Spacer(minLength: 8)
                    if !row.detail.isEmpty {
                        Text(row.detail).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.tail)
                    }
                    if !row.figure.isEmpty {
                        Text(row.figure)
                            .font(row.figureIsAdded ? .system(size: 11, design: .monospaced) : .system(size: 12))
                            .foregroundStyle(row.failed ? Brand.critical : row.figureIsAdded || row.kind == .command ? Brand.success : Brand.muted)
                            .lineLimit(1).fixedSize()
                    }
                }
                .font(.system(size: 13))
                .padding(.horizontal, 12)
                .frame(height: 30)
                .background(isOpen ? Brand.background.opacity(0.6) : Color.clear)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityLabel(row.label + (row.detail.isEmpty ? "" : ", " + row.detail) + (row.figure.isEmpty ? "" : ", " + row.figure))
            .accessibilityHint(isOpen ? "Folds this step" : "Opens this step")
            if searchFailed {
                Button("Search settings") { model.settingsTab = "general"; openSettings() }
                    .buttonStyle(LinkButtonStyle())
                    .font(.system(size: 12))
                    .padding(.leading, 46).padding(.bottom, 4)
            }
            if isOpen {
                StepOpenedView(opened: Steps.opened(row, activities, changes: changes, full: model.fullStepDetails))
                    .padding(.leading, 46).padding(.trailing, 12).padding(.top, 2).padding(.bottom, 8)
            }
        }
    }

    /// "Ran" in the label font, then the command in monospace, as on the board.
    @ViewBuilder
    var label: some View {
        if row.kind == .command, row.label.hasPrefix("Ran ") {
            (Text("Ran ") + Text(String(row.label.dropFirst(4))).font(.system(size: 12, design: .monospaced)).fontWeight(.regular))
                .fontWeight(isOpen ? .medium : .regular).foregroundStyle(Brand.ink).lineLimit(1)
        } else {
            Text(row.label).fontWeight(isOpen ? .medium : .regular).foregroundStyle(row.failed ? Brand.critical : Brand.ink).lineLimit(1)
        }
    }
}

/// What a step shows opened.
struct StepOpenedView: View {
    @EnvironmentObject var model: AppModel
    let opened: StepOpened

    var body: some View {
        switch opened {
        case let .diff(path, lines, more):
            VStack(alignment: .leading, spacing: 0) {
                VStack(alignment: .leading, spacing: 0) {
                    ForEach(Array(lines.enumerated()), id: \.offset) { _, line in
                        HStack(spacing: 0) {
                            Text(line.number > 0 ? String(line.number) : "").foregroundStyle(Brand.muted.opacity(0.8))
                                .frame(width: 34, alignment: .trailing).padding(.trailing, 10)
                            Text(line.text.isEmpty ? " " : line.text).lineLimit(1).truncationMode(.tail)
                            Spacer(minLength: 0)
                        }
                        .frame(height: 20)
                        .background(line.kind == .added ? Brand.success.opacity(0.07) : line.kind == .removed ? Brand.critical.opacity(0.07) : Color.clear)
                    }
                }
                .font(.system(size: 11.5, design: .monospaced))
                .padding(.vertical, 4)
                .textSelection(.enabled)
                HStack(spacing: 8) {
                    Text(more > 0 ? "\(more) more \(more == 1 ? "line" : "lines")" : (path as NSString).lastPathComponent)
                    Spacer()
                    Button("Open in Changes") { model.openChanges(path) }.buttonStyle(LinkButtonStyle())
                }
                .font(.system(size: 12)).foregroundStyle(Brand.muted)
                .padding(.horizontal, 10).frame(height: 28)
                .background(Brand.background.opacity(0.6))
                .overlay(alignment: .top) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            }
            .clipShape(RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).stroke(Brand.seam.opacity(0.6), lineWidth: 1))
        case .files(let files):
            VStack(alignment: .leading, spacing: 0) {
                ForEach(files, id: \.path) { file in
                    HStack(spacing: 8) {
                        Text(file.path).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text("+\(file.added)").foregroundStyle(Brand.success)
                        if file.removed > 0 { Text("−\(file.removed)").foregroundStyle(Brand.critical) }
                        Button("Open in Changes") { model.openChanges(file.path) }.buttonStyle(LinkButtonStyle())
                    }
                    .font(.system(size: 11, design: .monospaced))
                    .frame(height: 24)
                }
            }
        case let .command(line, output, status, failed):
            VStack(alignment: .leading, spacing: 0) {
                Text(line).foregroundStyle(Color(red: 0.61, green: 0.58, blue: 0.55))
                ForEach(Array(output.enumerated()), id: \.offset) { _, text in Text(text.isEmpty ? " " : text) }
                Text(status).foregroundStyle(failed ? Color(red: 1, green: 0.6, blue: 0.58) : Color(red: 0.61, green: 0.58, blue: 0.55))
            }
            .font(.system(size: 11.5, design: .monospaced))
            .foregroundStyle(Color(red: 0.91, green: 0.89, blue: 0.87))
            .lineSpacing(2)
            .textSelection(.enabled)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 12).padding(.vertical, 10)
            .background(Color(red: 0.12, green: 0.11, blue: 0.10), in: RoundedRectangle(cornerRadius: 8))
        case .computer(let steps):
            ComputerStepsView(steps: steps)
        case .reads(let lines), .page(let lines), .text(let lines):
            VStack(alignment: .leading, spacing: 3) {
                ForEach(Array(lines.enumerated()), id: \.offset) { _, text in
                    if case .reads = opened, !text.hasPrefix("Searched") {
                        Button(text) { model.openFile(text) }.buttonStyle(.plain)
                            .font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.ink)
                            .help("Open in Files")
                    } else {
                        Text(text).font(.system(size: 12)).foregroundStyle(Brand.ink.opacity(0.85)).fixedSize(horizontal: false, vertical: true)
                    }
                }
            }
            .textSelection(.enabled)
        }
    }
}

/// A small segmented control in the panel's style (boards S2, V2): a 28 point track with the chosen segment raised.
struct FilterSegments<Option: Hashable>: View {
    let options: [Option]
    let chosen: Option
    let title: (Option) -> String
    let pick: (Option) -> Void

    var body: some View {
        HStack(spacing: 0) {
            ForEach(options, id: \.self) { option in
                let on = option == chosen
                Button { pick(option) } label: {
                    Text(title(option))
                        .font(.system(size: 12, weight: on ? .medium : .regular))
                        .foregroundStyle(on ? Brand.ink : Brand.muted)
                        .padding(.horizontal, 10)
                        .frame(height: 24)
                        .background(on ? Brand.surface : Color.clear, in: RoundedRectangle(cornerRadius: 5))
                        .shadow(color: on ? .black.opacity(0.06) : .clear, radius: 0.5, y: 1)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(on ? .isSelected : [])
            }
        }
        .padding(2)
        .background(Brand.track, in: RoundedRectangle(cornerRadius: 6))
    }
}
