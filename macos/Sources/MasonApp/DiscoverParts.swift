import SwiftUI
import MasonCore

// The small parts Discover's pages are made of (docs/design/discover.md): the room there is, chips, makers' pictures,
// fit lines and the button that gets a model.

/// How much fits side by side: the whole layout, a narrower window, or one column.
enum DiscoverRoom: Int, Comparable {
    case one, some, full
    init(_ width: CGFloat) { self = width >= 900 ? .full : width >= 600 ? .some : .one }
    static func < (a: DiscoverRoom, b: DiscoverRoom) -> Bool { a.rawValue < b.rawValue }
}

/// Views one after another, on as many lines as they need.
struct WrapRow: Layout {
    var spacing: CGFloat = 8
    var lineSpacing: CGFloat = 8

    private func lines(_ width: CGFloat, _ views: Subviews) -> [(items: [(index: Int, x: CGFloat, size: CGSize)], height: CGFloat)] {
        var lines: [(items: [(index: Int, x: CGFloat, size: CGSize)], height: CGFloat)] = []
        var items: [(index: Int, x: CGFloat, size: CGSize)] = [], x: CGFloat = 0, height: CGFloat = 0
        for index in views.indices {
            var size = views[index].sizeThatFits(.unspecified)
            if size.width > width { size = views[index].sizeThatFits(ProposedViewSize(width: width, height: nil)) }
            if !items.isEmpty, x + size.width > width { lines.append((items, height)); items = []; x = 0; height = 0 }
            items.append((index, x, size))
            x += size.width + spacing; height = max(height, size.height)
        }
        if !items.isEmpty { lines.append((items, height)) }
        return lines
    }
    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let lines = self.lines(proposal.width ?? .infinity, subviews)
        let widest = lines.compactMap { line in line.items.last.map { $0.x + $0.size.width } }.max() ?? 0
        let height = lines.reduce(CGFloat(0)) { $0 + $1.height } + lineSpacing * CGFloat(max(0, lines.count - 1))
        return CGSize(width: widest, height: height)
    }
    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var y = bounds.minY
        for line in lines(bounds.width, subviews) {
            for item in line.items {
                subviews[item.index].place(at: CGPoint(x: bounds.minX + item.x, y: y + (line.height - item.size.height) / 2), proposal: ProposedViewSize(item.size))
            }
            y += line.height + lineSpacing
        }
    }
}

/// Views side by side, each with its share of the width; `stretches` makes them as tall as the tallest. In a row narrower
/// than `stacks` they stand under one another.
struct SplitRow: Layout {
    let shares: [CGFloat]
    var spacing: CGFloat = 16
    var stretches = false
    var stacks: CGFloat = 0

    private func widths(_ width: CGFloat) -> [CGFloat] {
        let all = shares.reduce(0, +), room = max(0, width - spacing * CGFloat(max(0, shares.count - 1)))
        return shares.map { room * $0 / max(all, 1) }
    }
    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let width = proposal.replacingUnspecifiedDimensions(by: CGSize(width: 900, height: 0)).width, each = widths(width)
        if width < stacks {
            let heights = subviews.map { $0.sizeThatFits(ProposedViewSize(width: width, height: nil)).height }
            return CGSize(width: width, height: heights.reduce(0, +) + spacing * CGFloat(max(0, heights.count - 1)))
        }
        let heights = zip(subviews, each).map { $0.sizeThatFits(ProposedViewSize(width: $1, height: nil)).height }
        return CGSize(width: width, height: heights.max() ?? 0)
    }
    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        if bounds.width < stacks {
            var y = bounds.minY
            for view in subviews {
                let size = ProposedViewSize(width: bounds.width, height: view.sizeThatFits(ProposedViewSize(width: bounds.width, height: nil)).height)
                view.place(at: CGPoint(x: bounds.minX, y: y), proposal: size)
                y += (size.height ?? 0) + spacing
            }
            return
        }
        var x = bounds.minX
        for (view, width) in zip(subviews, widths(bounds.width)) {
            view.place(at: CGPoint(x: x, y: bounds.minY), proposal: ProposedViewSize(width: width, height: stretches ? bounds.height : nil))
            x += width + spacing
        }
    }
}

/// Equal columns of equal height, so many in a row.
struct EvenRows<Item: Identifiable, Content: View>: View {
    let items: [Item]
    let across: Int
    var spacing: CGFloat = 14
    @ViewBuilder let content: (Item) -> Content

    var body: some View {
        VStack(spacing: spacing) {
            ForEach(Array(stride(from: 0, to: items.count, by: max(1, across))), id: \.self) { start in
                HStack(alignment: .top, spacing: spacing) {
                    ForEach(items[start..<min(items.count, start + max(1, across))]) { item in
                        content(item).frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                    }
                    ForEach(0..<max(0, start + max(1, across) - items.count), id: \.self) { _ in Color.clear.frame(maxWidth: .infinity, maxHeight: 1) }
                }
                .fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}

struct DiscoverTitle: View {
    let text: String
    var size: CGFloat = 17
    var body: some View {
        Text(text).font(Brand.display(size, weight: .bold)).foregroundStyle(Brand.ink).fixedSize(horizontal: false, vertical: true).accessibilityAddTraits(.isHeader)
    }
}

/// Words that wrap, up to so many lines.
struct DiscoverProse: View {
    let text: String
    var size: CGFloat = 13
    var lines: Int?
    var color: Color = Brand.ink
    var body: some View {
        Text(text).font(.system(size: size)).foregroundStyle(color).lineLimit(lines).truncationMode(.tail)
            .multilineTextAlignment(.leading).fixedSize(horizontal: false, vertical: true)
    }
}

struct DiscoverRule: View { var body: some View { Rectangle().fill(Brand.seam).frame(height: 1).accessibilityHidden(true) } }

/// A maker's picture, or its first letter until there is one.
struct MakerLogo: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let maker: String
    let size: CGFloat

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: (size * 0.19).rounded())
        ZStack {
            if let picture = state.pictures[maker] {
                Color.white
                Image(nsImage: picture).resizable().interpolation(.high).scaledToFill()
            } else {
                Brand.track
                Text(String(state.reader.makerName(maker).prefix(1)).uppercased()).font(Brand.display(size * 0.44, weight: .bold)).foregroundStyle(Brand.ink)
            }
        }
        .frame(width: size, height: size)
        .clipShape(shape)
        .accessibilityHidden(true)
        .task(id: maker) { await model.readPicture(maker) }
    }
}

/// "● 256K context".
struct DiscoverFitLine: View {
    let text: String
    let tone: CardTone
    var size: CGFloat = 12
    var body: some View {
        HStack(spacing: 8) {
            Circle().fill(sizeTone(tone)).frame(width: 7, height: 7)
            Text(text).font(.system(size: size, weight: .semibold)).foregroundStyle(sizeTone(tone)).lineLimit(1)
        }
    }
}

/// How a model fits, in a card or a row. While Discover shows nothing else open, one that only fits then has the ring and what
/// it is right now.
struct DiscoverHitLine: View {
    @EnvironmentObject var model: AppModel
    let hit: DiscoverHit
    var size: CGFloat = 12
    /// Says which build it is about.
    var build = false

    var body: some View {
        if let now = right {
            HStack(spacing: 8) {
                AloneRing(size: 8)
                Text(named(hit.fit) + hit.fit.word.text).font(.system(size: size, weight: .semibold)).foregroundStyle(Brand.ink)
                Text(named(now) + now.word.text.replacingOccurrences(of: " context", with: "") + " right now").font(.system(size: size)).foregroundStyle(Brand.muted)
            }
            .lineLimit(1)
        } else {
            DiscoverFitLine(text: named(hit.fit) + hit.fit.text, tone: hit.fit.tone, size: size)
        }
    }

    /// What it is right now, when that is another answer than the one that is shown.
    var right: DiscoverFit? { model.discoverAlone && hit.fit.here.isEmpty && hit.fit.wholly ? model.otherFit(hit.model) : nil }
    func named(_ fit: DiscoverFit) -> String {
        guard build, fit.wholly, fit.here.isEmpty, !fit.checking, let own = fit.build else { return "" }
        return Discover.buildName(own) + ", "
    }
}

/// A round chip that is a button; `on` draws it chosen.
struct RoundChip<Content: View>: View {
    var on = false
    let name: String
    let action: () -> Void
    @ViewBuilder let content: () -> Content

    var body: some View {
        Button(action: action) {
            content()
                .font(.system(size: Size.ui, weight: on ? .semibold : .regular)).foregroundStyle(Brand.ink).lineLimit(1)
                .padding(.horizontal, 13).frame(height: 32)
                .background(on ? Brand.accent.opacity(0.12) : Color.clear, in: Capsule())
                .overlay(Capsule().strokeBorder(on ? Brand.accent : Brand.seam))
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(name)
    }
}

/// The cross in a chip that can be removed.
struct ChipCross: View { var body: some View { Image(systemName: "xmark").font(.system(size: 9, weight: .semibold)).foregroundStyle(Brand.muted) } }

/// What the model says it can do, each with a tick.
struct DiscoverAbilities: View {
    let m: DiscoverModel
    var body: some View {
        let can = Discover.canDo(m)
        if !can.isEmpty {
            WrapRow(spacing: 16, lineSpacing: 4) {
                ForEach(can, id: \.self) { text in
                    HStack(spacing: 7) {
                        Image(systemName: "checkmark").font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.success)
                        Text(text).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                    }
                }
            }
        }
    }
}

/// The one button that gets a model, or opens it when it is here. Nothing when there is nothing to get.
struct DiscoverGetButton: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let m: DiscoverModel
    let fit: DiscoverFit
    var primary = false
    var height: CGFloat = 34
    /// Beside the builds it says which one it gets.
    var named = false
    var wide = false

    var name: String { Discover.title(m.id) }
    /// The file of the build that is shown, when it is on this Mac.
    var file: LocalModel? { fit.here.isEmpty ? nil : fit.build.flatMap { model.localFile(for: $0) } }

    func style(_ primary: Bool) -> ShellButtonStyle { ShellButtonStyle(primary: primary, height: height, size: 13, padding: 16, wide: wide) }

    @ViewBuilder var body: some View {
        if let file {
            let words = fit.here == DiscoverFit.inUse ? "Open it" : "Use this model"
            Button(words) { page.select(file.path); page.show(.card) }.buttonStyle(style(primary)).accessibilityLabel(words + ". " + name)
        } else if let repository = m.build, let build = fit.build {
            if fit.place == .needsAccess {
                Button("Needs access") { HubGetButton.openPage(repository.id) }.buttonStyle(style(primary))
                    .help("Opens its page on Hugging Face, where its maker asks you to accept its terms").accessibilityLabel("Needs access. \(name)")
            } else if let job = model.downloadState(of: build, in: repository.id) {
                Button(DownloadsWords.cell(job)) { page.show(.files) }.buttonStyle(style(false)).help("Show the downloads").accessibilityLabel(DownloadsWords.cell(job) + ". " + name)
            } else {
                let words = named ? DiscoverWords.getNamed(fit) : DiscoverWords.get(fit)
                Button { model.downloadModel(build, from: repository, projector: repository.projectorForDownload) } label: {
                    HStack(spacing: 9) { Image(systemName: "arrow.down.to.line").font(.system(size: 12)); Text(words) }
                }
                .buttonStyle(style(primary))
                .disabled(model.download != nil)
                .help(model.download == nil ? "Download \(build.file)" : "One download runs at a time")
                .accessibilityLabel(words + ". " + name)
            }
        }
    }
}

extension View {
    /// A surface that is a button's content; `chosen` draws it chosen.
    func discoverTile(chosen: Bool = false, line: Color = Brand.seam, fill: Color = Brand.surface, radius: CGFloat = 12) -> some View {
        let shape = RoundedRectangle(cornerRadius: radius)
        return background(chosen ? Brand.accent.opacity(0.12) : fill, in: shape)
            .overlay(shape.strokeBorder(chosen ? Brand.accent : line))
            .contentShape(shape)
    }
}
