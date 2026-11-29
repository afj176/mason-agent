import SwiftUI
import MasonCore

/// The checks card, built to docs/design/run-screen.md §1: a state tile, headline and pills, then one plain sentence
/// per check grouped under the part of the request it belongs to. The words come from CheckWords, as in the CLI.
struct ChecksCard: View {
    let card: CheckWords.Card
    let caught: Int
    @State private var showMore: Bool = false
    @State private var showReplaced: Bool = false

    static let rowsBeforeMore: Int = 6

    var body: some View {
        let parts: (shown: [CheckWords.Group], more: [CheckWords.Group]) = ChecksCard.split(card.groups, first: ChecksCard.rowsBeforeMore)
        let hidden: Int = parts.more.reduce(0) { $0 + $1.rows.count }
        VStack(alignment: .leading, spacing: 0) {
            ChecksHeader(card: card, caught: caught)
            ChecksGroups(groups: parts.shown)
                .padding(.top, 12)
            if hidden > 0 {
                DisclosureGroup(isExpanded: $showMore) {
                    ChecksGroups(groups: parts.more)
                } label: {
                    Text(moreTitle(hidden)).font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
                .padding(.top, 6)
            }
            if !card.replaced.isEmpty {
                ReplacedChecks(lines: card.replaced, open: $showReplaced)
                    .padding(.top, 8)
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 14)
        .frame(maxWidth: .infinity, alignment: .leading)
        .card(radius: 12)
        .accessibilityElement(children: .contain)
        .accessibilityLabel(card.headline)
    }

    func moreTitle(_ hidden: Int) -> String { showMore ? "Show fewer" : "Show \(hidden) more" }

    /// The first `first` rows, with their group labels, and the rest. A group cut in two keeps its label above the
    /// first half only.
    static func split(_ groups: [CheckWords.Group], first: Int) -> (shown: [CheckWords.Group], more: [CheckWords.Group]) {
        var shown: [CheckWords.Group] = []
        var more: [CheckWords.Group] = []
        var count: Int = 0
        for group in groups {
            let room: Int = max(0, first - count)
            if room >= group.rows.count {
                shown.append(group)
            } else if room == 0 {
                more.append(group)
            } else {
                shown.append(CheckWords.Group(label: group.label, rows: Array(group.rows.prefix(room))))
                more.append(CheckWords.Group(label: "", rows: Array(group.rows.dropFirst(room))))
            }
            count += group.rows.count
        }
        return (shown, more)
    }
}

/// The card's header: the 56 point state tile, the headline and its second line, and the pills at the right.
struct ChecksHeader: View {
    let card: CheckWords.Card
    let caught: Int

    var body: some View {
        HStack(alignment: .center, spacing: 14) {
            StateTile(tone: card.tone)
            VStack(alignment: .leading, spacing: 2) {
                Text(card.headline)
                    .font(.system(size: 20, weight: .semibold))
                    .foregroundStyle(Brand.ink)
                if !card.subline.isEmpty {
                    Text(card.subline)
                        .font(.system(size: 13))
                        .foregroundStyle(Brand.muted)
                        .fixedSize(horizontal: false, vertical: true)
                        .textSelection(.enabled)
                }
            }
            Spacer(minLength: 8)
            CheckPills(passed: card.passed, failed: card.failed, caught: caught)
        }
    }
}

/// "N passed", "N failed" and "Mason caught N", each only when it is more than none.
struct CheckPills: View {
    let passed: Int
    let failed: Int
    let caught: Int

    var body: some View {
        HStack(spacing: 6) {
            if passed > 0 { TintPill(text: "\(passed) passed", color: Brand.success) }
            if failed > 0 { TintPill(text: "\(failed) failed", color: Brand.critical) }
            if caught > 0 { TintPill(text: "Mason caught \(caught)", color: Brand.accent) }
        }
        .fixedSize()
    }
}

struct TintPill: View {
    let text: String
    let color: Color

    var body: some View {
        Text(text)
            .font(.system(size: 12, weight: .semibold))
            .foregroundStyle(color)
            .padding(.horizontal, 8)
            .padding(.vertical, 3)
            .background(color.opacity(0.14), in: Capsule())
    }
}

/// One icon in a rounded tile whose colour follows the state; a spinner while the checks run.
struct StateTile: View {
    let tone: CheckWords.Tone

    var symbol: String {
        switch tone {
        case .good: return "checkmark.circle.fill"
        case .look: return "eye.fill"
        case .bad: return "xmark.circle.fill"
        case .running: return "clock"
        case .idle: return "circle.dashed"
        }
    }

    var color: Color {
        switch tone {
        case .good: return Brand.success
        case .look: return Brand.caution
        case .bad: return Brand.critical
        case .running, .idle: return Brand.muted
        }
    }

    var body: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 12).fill(color.opacity(0.14))
            if tone == .running {
                ProgressView().controlSize(.small)
            } else {
                Image(systemName: symbol)
                    .font(.system(size: 24, weight: .semibold))
                    .foregroundStyle(color)
            }
        }
        .frame(width: 56, height: 56)
        .accessibilityHidden(true)
    }
}

/// The rows under their group labels (12 point, secondary), hairlines between rows.
struct ChecksGroups: View {
    let groups: [CheckWords.Group]

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(groups.enumerated()), id: \.offset) { index, group in
                if !group.label.isEmpty {
                    Text(group.label)
                        .font(.system(size: 12))
                        .foregroundStyle(Brand.muted)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.top, index == 0 ? 2 : 12)
                        .padding(.bottom, 4)
                }
                ForEach(Array(group.rows.enumerated()), id: \.offset) { rowIndex, row in
                    CheckRowView(row: row)
                        .overlay(alignment: .top) {
                            if rowIndex > 0 { Rectangle().fill(Brand.seam).frame(height: 1) }
                        }
                }
            }
        }
    }
}

/// One check: icon · what (14 point) and how (12 point secondary), Expected / Saw for a failure · a Details link that
/// shows the details line.
struct CheckRowView: View {
    let row: CheckWords.Row
    @State private var open: Bool = false

    var symbol: String {
        switch row.mark {
        case .passed: return "checkmark.circle.fill"
        case .looked: return "photo.badge.checkmark"
        case .failed: return "xmark.circle.fill"
        case .pending: return "clock"
        case .notChecked: return "circle.dashed"
        }
    }

    var color: Color {
        switch row.mark {
        case .passed, .looked: return Brand.success
        case .failed: return Brand.critical
        case .pending, .notChecked: return Brand.muted
        }
    }

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: symbol)
                .font(.system(size: 15))
                .foregroundStyle(color)
                .frame(width: 22)
                .padding(.top, 1)
                .accessibilityHidden(true)
            CheckRowWords(row: row, open: open)
            Spacer(minLength: 8)
            if !row.details.isEmpty {
                Button(open ? "Hide" : "Details") { open.toggle() }
                    .buttonStyle(.plain)
                    .font(.system(size: 12))
                    .foregroundStyle(Brand.muted)
                    .help("Which file, browser and widths")
            }
        }
        .padding(.vertical, 8)
    }
}

struct CheckRowWords: View {
    let row: CheckWords.Row
    let open: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(row.what)
                .font(.system(size: 14))
                .foregroundStyle(Brand.ink)
                .fixedSize(horizontal: false, vertical: true)
            Text(row.how)
                .font(.system(size: 12))
                .foregroundStyle(Brand.muted)
                .fixedSize(horizontal: false, vertical: true)
            if let expected = row.expected {
                LabelledLine(label: "Expected", value: expected).padding(.top, 4)
            }
            if let saw = row.saw {
                LabelledLine(label: "Saw", value: saw)
            }
            if open {
                Text(row.details)
                    .font(.system(size: 12))
                    .foregroundStyle(Brand.muted)
                    .textSelection(.enabled)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.top, 2)
            }
        }
        .textSelection(.enabled)
    }
}

/// "Expected  1 item": a 70 point label column, then the value.
struct LabelledLine: View {
    let label: String
    let value: String

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Text(label)
                .font(.system(size: 12))
                .foregroundStyle(Brand.muted)
                .frame(width: 70, alignment: .leading)
            Text(value)
                .font(.system(size: 12))
                .foregroundStyle(Brand.ink)
                .fixedSize(horizontal: false, vertical: true)
        }
    }
}

/// "Show replaced checks (N)", and the replaced checks, muted, when open.
struct ReplacedChecks: View {
    let lines: [String]
    @Binding var open: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            Button(open ? "Hide replaced checks" : "Show replaced checks (\(lines.count))") { open.toggle() }
                .buttonStyle(.plain)
                .font(.system(size: 12))
                .foregroundStyle(Brand.accent)
            if open {
                ForEach(Array(lines.enumerated()), id: \.offset) { _, line in
                    Text(line + " · replaced by a later request")
                        .font(.system(size: 12))
                        .foregroundStyle(Brand.muted)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.leading, 32)
                }
            }
        }
    }
}

/// A request's checks card. The latest request's card follows the run's state; an earlier one stands on its results.
struct TurnChecks: View {
    @EnvironmentObject var model: AppModel
    let turn: Turn
    let receipt: DerivedReceipt?
    let live: Bool

    var card: CheckWords.Card {
        let latest: Bool = model.session?.turns.last?.id == turn.id
        var state: String = "Completed"
        var detail: String = ""
        if latest, let session = model.session {
            state = CheckWords.state(of: session)
            detail = session.detail
        }
        return CheckWords.build(receipt, proof: turn.testProof, state: state, detail: detail, running: live)
    }

    var caught: Int { live ? model.liveCaught.count : (turn.caught?.count ?? 0) }

    var body: some View {
        ChecksCard(card: card, caught: caught)
    }
}
