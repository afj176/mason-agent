import SwiftUI
import MasonCore

// Choosing a build, and how it does here (docs/design/model-pages.md, sections 1, 2 and 5): the same parts on a model's page,
// beside the search and on the card. What they say is decided in MasonCore's DiscoverPage.swift.

// MARK: small marks

/// The hollow ring that marks everything about "nothing else open".
struct AloneRing: View {
    var size: CGFloat = 9
    var body: some View { Circle().strokeBorder(Brand.accent, lineWidth: 2).frame(width: size, height: size).accessibilityHidden(true) }
}

/// The round mark of one choice among several.
struct ChoiceMark: View {
    let on: Bool
    var body: some View {
        ZStack {
            Circle().fill(on ? Brand.surface : Brand.track)
            Circle().strokeBorder(on ? Brand.accent : Brand.muted, lineWidth: 1)
            if on { Circle().fill(Brand.accent).frame(width: 9, height: 9) }
        }
        .frame(width: 17, height: 17)
        .accessibilityHidden(true)
    }
}

/// A quiet bar in the place of words that are still being read; without a width as wide as there is room.
struct QuietBar: View {
    var width: CGFloat?
    var height: CGFloat = 12
    var radius: CGFloat = 6
    var body: some View {
        RoundedRectangle(cornerRadius: radius).fill(Brand.track)
            .frame(maxWidth: width ?? .infinity).frame(height: height)
            .accessibilityHidden(true)
    }
}

/// What went wrong, in the page's own colours: an amber mark, two lines and the button that helps.
struct DiscoverNotice<Act: View>: View {
    let title: String
    let text: String
    var fill: Color = Brand.background
    @ViewBuilder let act: () -> Act

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 12)
        HStack(spacing: 14) {
            Image(systemName: "exclamationmark.triangle").font(.system(size: 15)).foregroundStyle(Brand.caution).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).fixedSize(horizontal: false, vertical: true)
                DiscoverProse(text: text, color: Brand.muted)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .accessibilityElement(children: .combine).accessibilityAddTraits(.updatesFrequently)
            act()
        }
        .padding(.horizontal, 18).padding(.vertical, 15)
        .background(fill, in: shape)
        .overlay(shape.strokeBorder(Brand.seam))
    }
}

/// "Try again", with the arrow that goes round.
struct TryAgainButton: View {
    let spoken: String
    var primary = false
    var height: CGFloat = 32
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            HStack(spacing: 8) { Image(systemName: "arrow.clockwise").font(.system(size: 11, weight: .semibold)); Text("Try again") }
        }
        .buttonStyle(ShellButtonStyle(primary: primary, height: height, size: 13, padding: 14))
        .accessibilityLabel(spoken)
    }
}

// MARK: the builds

/// How wide the parts of a build's row are, so that rows and their headings stand under each other.
struct BuildWidths: Equatable {
    var name: CGFloat, tag: CGFloat, size: CGFloat, gap: CGFloat, narrow: Bool
    /// `two`: a column for right now and one for nothing else open. `narrow`: one, and what is here stands where the tag would,
    /// for lack of a place at the end. So it does with two columns.
    init(two: Bool, narrow: Bool) {
        self.narrow = narrow
        name = narrow ? 78 : two ? 80 : 90
        tag = narrow ? 88 : two ? 94 : 78
        size = narrow ? 56 : 62
        gap = narrow ? 10 : two ? 12 : 14
    }
}

/// The builds of a model to choose from.
struct BuildList: View {
    let list: DiscoverBuilds
    var height: CGFloat = 44
    var narrow = false
    let pick: (HubBuild) -> Void

    var body: some View {
        let widths = BuildWidths(two: list.two, narrow: narrow)
        VStack(spacing: height > 40 ? 0 : 2) {
            if list.two { heads(widths) }
            ForEach(list.rows) { row in
                BuildListRow(row: row, height: height, widths: widths) { pick(row.step.build) }
            }
        }
        .accessibilityElement(children: .contain)
        .accessibilityLabel(DiscoverWords.choose)
    }

    func heads(_ widths: BuildWidths) -> some View {
        HStack(spacing: widths.gap) {
            Color.clear.frame(width: 17, height: 1)
            Color.clear.frame(width: widths.name, height: 1)
            Color.clear.frame(width: widths.tag, height: 1)
            Color.clear.frame(width: widths.size, height: 1)
            Text(DiscoverWords.rightNow).frame(maxWidth: .infinity, alignment: .leading)
            HStack(spacing: 7) { AloneRing(); Text(DiscoverWords.alone) }.frame(maxWidth: .infinity, alignment: .leading)
        }
        .font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).minimumScaleFactor(0.8)
        .padding(.horizontal, 13).frame(height: 22)
        // Each row says it.
        .accessibilityHidden(true)
    }
}

/// One build: its mark, its name, its place among the others, its size and what fits.
struct BuildListRow: View {
    let row: DiscoverBuilds.Row
    let height: CGFloat
    let widths: BuildWidths
    let pick: () -> Void

    var body: some View {
        Button(action: pick) {
            HStack(spacing: widths.gap) {
                ChoiceMark(on: row.chosen)
                Text(row.name).font(.system(size: Size.ui, weight: .semibold, design: .monospaced)).foregroundStyle(Brand.ink)
                    .truncationMode(.middle).minimumScaleFactor(0.8).frame(width: widths.name, alignment: .leading)
                Text(tag).font(.system(size: 12, weight: .semibold)).foregroundStyle(tagColor)
                    .minimumScaleFactor(0.75).frame(width: widths.tag, alignment: .leading)
                Text(row.size).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).monospacedDigit()
                    .minimumScaleFactor(0.8).frame(width: widths.size, alignment: .trailing)
                word(row.fit)
                if let open = row.open { word(open) } else if !row.here.isEmpty, !widths.narrow {
                    Text(row.here).font(.system(size: Size.ui)).foregroundStyle(Brand.success).fixedSize()
                }
            }
            .lineLimit(1)
            .padding(.horizontal, 13).frame(height: height)
            .discoverTile(chosen: row.chosen, line: .clear, fill: .clear, radius: 8)
        }
        .buttonStyle(.plain)
        .help(row.step.build.file)
        .accessibilityLabel(row.spoken)
        .accessibilityAddTraits(row.chosen ? .isSelected : [])
    }

    var tag: String { row.tag.isEmpty && widths.narrow ? row.fit.here : row.tag }
    var tagColor: Color {
        switch tag {
        case "": return Brand.muted
        case Discover.bestFit, Discover.bestNow, row.fit.here: return Brand.success
        case Discover.bestAlone: return Brand.accent
        default: return Brand.muted
        }
    }
    func word(_ fit: DiscoverFit) -> some View {
        let word = fit.word, plain = word.tone == .plain || word.tone == .good
        let color = plain ? (fit.checking ? Brand.muted : Brand.ink) : sizeTone(word.tone)
        return Text(word.text).font(.system(size: Size.ui)).foregroundStyle(color).minimumScaleFactor(0.8).frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// Five quiet rows while the builds are read.
struct BuildsReading: View {
    let slow: Bool
    var height: CGFloat = 44

    var body: some View {
        let widths = BuildWidths(two: false, narrow: height < 36)
        VStack(alignment: .leading, spacing: 0) {
            ForEach([66, 72, 50, 60, 44] as [CGFloat], id: \.self) { name in
                HStack(spacing: widths.gap) {
                    QuietBar(width: 17, height: 17, radius: 5)
                    cell(name, in: widths.name)
                    cell(52, in: widths.tag)
                    cell(54, in: widths.size)
                    QuietBar(width: 96)
                    Spacer(minLength: 0)
                }
                .padding(.horizontal, 13).frame(height: height)
            }
            HStack(spacing: 11) {
                ProgressView().controlSize(.small)
                DiscoverProse(text: DiscoverWords.readingBuilds + (slow ? " " + DiscoverWords.slower : ""), color: Brand.muted)
            }
            .padding(.horizontal, 13).padding(.top, 10).padding(.bottom, 4)
            .accessibilityElement(children: .combine).accessibilityAddTraits(.updatesFrequently)
        }
    }
    func cell(_ width: CGFloat, in room: CGFloat) -> some View { QuietBar(width: width).frame(width: room, alignment: .leading) }
}

/// What is said when the builds couldn't be read: never that there are none.
struct BuildsUnread: View {
    let again: () -> Void

    var body: some View {
        DiscoverNotice(title: DiscoverWords.unreadTitle, text: DiscoverWords.unreadText) {
            TryAgainButton(spoken: "Try to read the builds again", primary: true, action: again)
        }
    }
}

// MARK: how the build in view does here

/// What fits: the card's own words, bar and rules, then what it would be in the other of the two rooms.
struct DiscoverFitView: View {
    let block: DiscoverFitBlock
    /// This Mac's memory now, for what other apps hold.
    let memory: CardMemory
    /// Discover shows what fits with nothing else open.
    let alone: Bool
    /// The model's own page, with every line; beside the results there is less room.
    let whole: Bool

    var body: some View {
        if block.checking { FitReading(whole: whole) } else { words }
    }

    var words: some View {
        VStack(alignment: .leading, spacing: whole ? 14 : 10) {
            if !block.warning.isEmpty { DiscoverProse(text: block.warning, color: Brand.caution) }
            VStack(alignment: .leading, spacing: whole ? 4 : 2) {
                if !block.label.isEmpty { Text(block.label).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(block.tooBig ? Brand.fitOver : Brand.accent) }
                Text(block.headline).font(Brand.display(whole ? 36 : 28, weight: .bold)).foregroundStyle(Brand.ink).lineLimit(1).minimumScaleFactor(0.6)
                    .accessibilityAddTraits(.isHeader)
                if whole, !block.lines.isEmpty {
                    VStack(alignment: .leading, spacing: 6) { ForEach(block.lines, id: \.text) { line in CardLineView(line: line) } }.padding(.top, 6)
                } else {
                    if block.squeezed { CardLineView(line: block.lines[0]) }
                    if !block.note.isEmpty { DiscoverProse(text: block.note, color: block.card == nil ? Brand.muted : Brand.ink) }
                }
            }
            // What other apps hold is said by the lines under it, or left out while Discover shows nothing else open.
            if let card = block.card { CardMemoryBar(card: card, says: block.other.isEmpty && !alone) }
            if !block.other.isEmpty {
                if alone { Text(DiscoverWords.rightNow + ": " + block.other).font(.system(size: Size.ui)).foregroundStyle(Brand.muted) }
                else { AloneLines(apps: memory.appsLine, answer: block.other) }
            }
        }
    }
}

/// "Other apps are using 8.2 GB of this computer’s memory." and "With nothing else open: NVFP4, 256K context".
struct AloneLines: View {
    let apps: String
    let answer: String

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            Text(apps).font(.system(size: 12)).foregroundStyle(Brand.muted)
            HStack(spacing: 9) {
                AloneRing()
                Text(DiscoverWords.withAlone + ":").foregroundStyle(Brand.muted)
                Text(answer).fontWeight(.semibold).foregroundStyle(Brand.ink)
            }
            .font(.system(size: Size.ui))
        }
        .fixedSize(horizontal: false, vertical: true)
        .accessibilityElement(children: .combine)
    }
}

/// The fit's shape while it is worked out.
struct FitReading: View {
    let whole: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: whole ? 13 : 10) {
            Text(DiscoverWords.working).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.muted)
            QuietBar(width: 220, height: whole ? 34 : 26, radius: 7)
            VStack(alignment: .leading, spacing: 10) {
                QuietBar(width: 278)
                QuietBar(width: 314)
                QuietBar(width: 296)
            }
            QuietBar(height: 10, radius: 5)
        }
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(.updatesFrequently)
    }
}

/// The one button for the build in view; while it downloads, how far it is and what can be done about it.
struct DiscoverGetPart: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let m: DiscoverModel
    let fit: DiscoverFit
    var height: CGFloat = 38
    var wide = true

    var body: some View {
        if let build = fit.build, let repository = m.build?.id, model.isComing(m, fit) { progress(build, repository) }
        else { DiscoverGetButton(page: page, m: m, fit: fit, primary: true, height: height, named: true, wide: wide) }
    }

    @ViewBuilder func progress(_ build: HubBuild, _ repository: String) -> some View {
        let name = Discover.buildName(build)
        if let failed = page.failed.first(where: { $0.download.holds(build, of: repository) }) {
            let total = failed.download.total
            row(DownloadsWords.stopped + ": " + name, "", total > 0 ? Double(failed.received) / Double(total) : 0, Brand.caution, says: failed.problem, stopped: true) {
                act(DownloadsWords.retry, name) { model.retryDownload(failed) }.disabled(model.download != nil)
                act(ModelsWords.cancel, name) { model.cancelFailedDownload(failed) }
            }
        } else if let download = model.download, let running = page.running, running.holds(build, of: repository) {
            row(name, download.brief, download.fraction, Brand.accent, says: download.note) {
                act(ModelsWords.pause, name) { model.pauseDownload() }.disabled(page.downloadTask == nil)
                act(ModelsWords.cancel, name) { model.cancelDownload() }.disabled(page.downloadTask == nil)
            }
        } else if let paused = page.paused.first(where: { $0.download.repository == repository && $0.download.build.file == build.file }) {
            row(name, PartialDownloads.pausedLine(received: paused.received, total: paused.total), paused.fraction, Brand.muted, says: nil) {
                act(ModelsWords.resume, name) { model.resumeDownload(paused) }.disabled(model.download != nil)
                act(ModelsWords.cancel, name) { model.cancelPausedDownload(paused) }
            }
        }
    }
    func act(_ title: String, _ name: String, _ action: @escaping () -> Void) -> some View {
        Button(title, action: action).buttonStyle(ShellButtonStyle(height: 32, size: 13, padding: 14)).accessibilityLabel(title + " " + name)
    }
    func row<Acts: View>(_ title: String, _ line: String, _ fraction: Double, _ color: Color, says: String?, stopped: Bool = false, @ViewBuilder _ acts: () -> Acts) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            PanelProgress(title: title, line: line, fraction: fraction, color: color)
            if let says {
                Text(says).font(.system(size: 12).monospacedDigit()).foregroundStyle(stopped ? Brand.caution : Brand.muted)
                    .lineLimit(3).fixedSize(horizontal: false, vertical: true).help(says)
            }
            HStack(spacing: 8) { acts() }
        }
    }
}
