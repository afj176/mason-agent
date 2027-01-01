import SwiftUI
import MasonCore

// One model on Discover and what was made from it (docs/design/discover.md, sections 8 to 10).

// MARK: a model

struct DiscoverModelPage: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let id: String
    let room: DiscoverRoom
    /// The builds have no room for two columns: those need all of a wide page's left half, or a page that is one below the other.
    let narrow: Bool

    var body: some View {
        if let read = model.discoverModel(id) { content(model.discoverHere().withFiles(read)) }
        else if state.missing.contains(id.lowercased()) { missing }
        else { content(quiet) }
    }

    /// The page has its shape from the start: a model that isn't read yet has its name and its maker, and quiet parts for the rest.
    var quiet: DiscoverModel {
        var m = DiscoverModel(id)
        m.unread = true; m.missed = true
        return m
    }

    var missing: some View {
        VStack(alignment: .leading, spacing: 10) {
            DiscoverTitle(text: DiscoverWords.missing)
            DiscoverProse(text: id + " isn’t on Hugging Face.", color: Brand.muted)
            TryAgainButton(spoken: "Look for the model again", primary: true, height: 34) { model.readModel(id) }
        }
        .discoverPanel()
    }

    func reading(_ m: DiscoverModel) -> Bool { model.readingModel(id) || model.readingModel(m.id) }
    /// More than its name was read.
    func known(_ m: DiscoverModel) -> Bool { !m.architecture.isEmpty || m.downloads > 0 || !m.missed }

    @ViewBuilder func content(_ m: DiscoverModel) -> some View {
        let fit = model.pickedFit(m), shown = m.unread || fit.build != nil
        VStack(alignment: .leading, spacing: 24) {
            title(m)
            if room == .full {
                SplitRow(shares: [6, 5]) {
                    VStack(spacing: 16) { builds(m, fit); words(m) }
                    VStack(spacing: 16) { if shown { result(m, fit) }; scores(m, fit); under(m) }
                }
            } else {
                VStack(spacing: 16) {
                    builds(m, fit)
                    if shown { result(m, fit) }
                    words(m)
                    scores(m, fit)
                    under(m)
                }
            }
        }
    }

    func title(_ m: DiscoverModel) -> some View {
        let maker = state.reader.makerName(m.maker)
        let about = known(m) ? DiscoverWords.about(m, maker: maker, now: Date(), released: true, licence: true) : maker
        return HStack(spacing: room == .full ? 20 : 16) {
            MakerLogo(state: state, maker: m.maker, size: room == .full ? 72 : 52)
            VStack(alignment: .leading, spacing: 4) {
                DiscoverTitle(text: Discover.title(m.id), size: room == .full ? 32 : 24)
                Text(about).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                DiscoverAbilities(m: m)
            }
        }
    }

    // MARK: the builds

    @ViewBuilder func builds(_ m: DiscoverModel, _ fit: DiscoverFit) -> some View {
        if m.unread {
            if reading(m) {
                buildsPanel(14) { heading; BuildsReading(slow: model.readingSlowly(id) || model.readingSlowly(m.id)) }
            } else {
                buildsPanel(24) {
                    heading
                    BuildsUnread { model.readModel(id) }
                    DiscoverProse(text: DiscoverWords.unreadFoot, size: 12, color: Brand.muted)
                }
            }
        } else if let chosen = fit.build {
            let all = state.allBuilds.contains(m.id), list = model.builds(m, chosen: chosen, all: all, narrow: narrow)
            buildsPanel(14) {
                heading
                BuildList(list: list, narrow: narrow) { state.picked[m.id] = $0.file }
                foot(m, list.more(all: all), how(m, fit, chosen))
            }
        } else {
            buildsPanel(24) {
                DiscoverTitle(text: DiscoverWords.noBuild)
                DiscoverProse(text: DiscoverWords.noBuildNote, color: Brand.muted)
            }
        }
    }
    func buildsPanel<Content: View>(_ sides: CGFloat, @ViewBuilder _ content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 12, content: content)
            .padding(.horizontal, sides).padding(.top, 20).padding(.bottom, sides > 14 ? 20 : 16)
            .frame(maxWidth: .infinity, alignment: .topLeading)
            .modelsCard()
    }
    var heading: some View {
        HStack(alignment: .firstTextBaseline, spacing: 12) {
            DiscoverTitle(text: DiscoverWords.choose)
            Spacer(minLength: 0)
            if room > .one { Text(DiscoverWords.sharper).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1) }
        }
    }
    /// Who made the builds, and how Mason knows what fits.
    func how(_ m: DiscoverModel, _ fit: DiscoverFit, _ chosen: HubBuild) -> String {
        guard !m.buildMaker.isEmpty else { return "" }
        return Discover.howKnown(state.reader.makerName(m.buildMaker), state.reader.known(m, chosen), reading: fit.checking)
    }
    func foot(_ m: DiscoverModel, _ more: String, _ how: String) -> some View {
        let layout = room == .one ? AnyLayout(VStackLayout(alignment: .leading, spacing: 8)) : AnyLayout(HStackLayout(alignment: .firstTextBaseline, spacing: 16))
        return layout {
            if !more.isEmpty {
                Button(more) { if state.allBuilds.remove(m.id) == nil { state.allBuilds.insert(m.id) } }
                    .buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold).fixedSize()
            }
            if room > .one { Spacer(minLength: 0) }
            DiscoverProse(text: how, size: 12, color: Brand.muted)
        }
        .padding(.leading, 12).padding(.top, 2)
    }

    // MARK: how it does here

    func result(_ m: DiscoverModel, _ fit: DiscoverFit) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            if m.unread, reading(m) {
                FitReading(whole: true)
                Button("Get") {}.buttonStyle(ShellButtonStyle(height: 38, size: 13, padding: 16, wide: true)).disabled(true)
            } else if m.unread {
                VStack(alignment: .leading, spacing: 5) {
                    Text(DiscoverWords.fitLabel).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.muted)
                    DiscoverTitle(text: DiscoverWords.notKnown, size: 30)
                    DiscoverProse(text: DiscoverWords.notKnownNote, color: Brand.muted)
                }
            } else {
                DiscoverFitView(block: model.fitBlock(m), memory: page.memory, alone: model.discoverAlone, whole: true)
                DiscoverGetPart(page: page, m: m, fit: fit)
                if !fit.here.isEmpty, let file = fit.build.flatMap({ model.localFile(for: $0) }) { NewerLine(page: page, item: file) }
                if let best = model.discoverHit(m, best: true).fit.build, best.file != fit.build?.file {
                    Button(DiscoverWords.backToBest) { state.picked[m.id] = best.file }
                        .buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold)
                }
            }
        }
        .discoverPanel()
    }

    // MARK: its maker's words, its scores and what is like it

    @ViewBuilder func words(_ m: DiscoverModel) -> some View {
        if !m.words.isEmpty || !m.missed {
            VStack(alignment: .leading, spacing: 10) {
                DiscoverTitle(text: "From " + state.reader.makerName(m.maker))
                DiscoverProse(text: m.words.isEmpty ? DiscoverWords.noWords : m.words)
                Button(DiscoverWords.fullCard) { openHubPage(m.id) }.buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold)
            }
            .discoverPanel()
        } else if reading(m) {
            VStack(alignment: .leading, spacing: 12) {
                DiscoverTitle(text: "From " + state.reader.makerName(m.maker))
                QuietBar()
                QuietBar()
                QuietBar(width: 240)
            }
            .discoverPanel()
        }
    }
    @ViewBuilder func scores(_ m: DiscoverModel, _ fit: DiscoverFit) -> some View {
        if known(m) { DiscoverScores(state: state, m: m, fit: fit) }
    }
    func alike(_ m: DiscoverModel) -> [Discover.Similar] {
        guard known(m), let day = state.day else { return [] }
        return Discover.alike(model.discoverHit(m), model.dayHits(), day)
    }
    @ViewBuilder func under(_ m: DiscoverModel) -> some View {
        let alike = self.alike(m), made = DiscoverKind.all.filter { $0.count(m) > 0 }
        // Its place while the builds are read: what is like a model depends on how it fits.
        let waits = alike.isEmpty && known(m) && m.unread && reading(m) && state.day != nil
        let similar = !alike.isEmpty || waits
        if !made.isEmpty, similar, room > .one {
            SplitRow(shares: [1, 1], stretches: true) { MadeFromIt(m: m, kinds: made); IfYouLikeThis(state: state, alike: alike) }
        } else {
            if !made.isEmpty { MadeFromIt(m: m, kinds: made) }
            if similar { IfYouLikeThis(state: state, alike: alike) }
        }
    }
}

func openHubPage(_ id: String) { if let url = Discover.page(id) { NSWorkspace.shared.open(url) } }

extension View {
    /// A panel of a model's page.
    func discoverPanel() -> some View {
        padding(.horizontal, 24).padding(.vertical, 20)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .modelsCard()
    }
}

/// The makers' scores, then how the build on this Mac has done in Mason: its runs and its speed.
struct DiscoverScores: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let m: DiscoverModel
    let fit: DiscoverFit

    /// The file of the build that is shown; another build's file has its own record.
    var file: LocalModel? { fit.build.flatMap { model.localFile(for: $0) } }

    var body: some View {
        let scores = Discover.shown(m, coding: state.day?.codingKey ?? "")
        VStack(alignment: .leading, spacing: 13) {
            DiscoverTitle(text: "How it scores")
            ForEach(scores, id: \.key) { score in row(score) }
            Text(Discover.reportedBy(scores, maker: state.reader.makerName(m.maker))).font(.system(size: 12)).foregroundStyle(Brand.muted)
            // A build that isn't on this Mac has nothing to say here.
            if let file {
                DiscoverRule()
                VStack(alignment: .leading, spacing: 2) {
                    Text(DiscoverWords.onYourComputer).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    DiscoverProse(text: ModelRecords.here(state.records[ModelRecords.key(file: file.path)]), color: Brand.muted)
                }
                .accessibilityElement(children: .combine)
            }
        }
        .discoverPanel()
    }

    func row(_ score: DiscoverScore) -> some View {
        let name = Discover.scoreName(score, state.day)
        return HStack(spacing: 12) {
            Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle).frame(width: 150, alignment: .leading)
            SegmentBar(fraction: Discover.meter(score.value), color: Brand.accent, height: 11)
            Text(Discover.scoreText(score.value)).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).monospacedDigit().frame(width: 48, alignment: .trailing)
        }
        .help(name + (score.notes.isEmpty ? "" : ". " + score.notes))
        .accessibilityElement(children: .combine)
    }
}

struct MadeFromIt: View {
    @EnvironmentObject var model: AppModel
    let m: DiscoverModel
    let kinds: [DiscoverKind]

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            DiscoverTitle(text: "Made from it")
            VStack(spacing: 2) { ForEach(kinds) { kind in row(kind) } }
        }
        .discoverPanel()
    }

    func row(_ kind: DiscoverKind) -> some View {
        let count = ModelMemory.grouped(kind.count(m)), words = kind.words(kind.count(m))
        return Button { model.go(.made(m.id, kind: kind.id)) } label: {
            HStack(spacing: 12) {
                Text(count).font(Brand.display(16, weight: .bold)).foregroundStyle(Brand.ink)
                DiscoverProse(text: words)
                Spacer(minLength: 0)
                Image(systemName: "chevron.right").font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.muted)
            }
            .frame(minHeight: 42).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(count + " " + words)
    }
}

/// Three others that are like it; quiet rows until that can be told.
struct IfYouLikeThis: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let alike: [Discover.Similar]

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            DiscoverTitle(text: "If you like this")
            VStack(spacing: 2) {
                if alike.isEmpty { ForEach(0..<3, id: \.self) { _ in quiet } } else { ForEach(alike) { one in row(one) } }
            }
        }
        .discoverPanel()
    }
    var quiet: some View {
        HStack(spacing: 11) {
            QuietBar(width: 32, height: 32, radius: 7)
            VStack(alignment: .leading, spacing: 7) { QuietBar(width: 92); QuietBar(width: 120, height: 10, radius: 5) }
            Spacer(minLength: 0)
        }
        .frame(minHeight: 54)
    }

    func row(_ one: Discover.Similar) -> some View {
        let name = Discover.title(one.hit.id)
        return Button { model.go(.model(one.hit.id)) } label: {
            HStack(spacing: 11) {
                MakerLogo(state: state, maker: one.hit.model.maker, size: 32)
                VStack(alignment: .leading, spacing: 0) {
                    Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
                    DiscoverProse(text: one.differs, size: 12, lines: 2, color: Brand.muted)
                }
                Spacer(minLength: 0)
            }
            .frame(minHeight: 54).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(name + ". " + one.differs)
    }
}

// MARK: what was made from it

struct DiscoverMadePage: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let id: String
    let kind: DiscoverKind

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            DiscoverTitle(text: "\(kind.title) of \(Discover.title(id))", size: 24)
            DiscoverProse(text: kind.note, color: Brand.muted)
            if let made = state.made, !made.isEmpty {
                LazyVStack(spacing: 0) { ForEach(made) { one in row(one) } }.padding(8).modelsCard()
            } else if state.made == nil {
                HStack(spacing: 10) {
                    ProgressView().controlSize(.small)
                    Text("Reading the list on Hugging Face…").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                }
            } else {
                HStack(spacing: 12) {
                    Text(state.madeProblem).font(.system(size: Size.ui)).foregroundStyle(Brand.caution)
                    Button("Try again") { model.readMade(again: true) }.buttonStyle(LinkButtonStyle(size: Size.ui))
                }
            }
        }
    }

    func open(_ made: DiscoverReader.Made, outside: Bool) {
        if outside { openHubPage(made.id) } else if kind.id == "quantized" { model.openBuild(made.id, of: id) } else { model.go(.model(made.id)) }
    }

    func row(_ made: DiscoverReader.Made) -> some View {
        // A copy with no file Mason can run opens on Hugging Face, as add-ons and speed helpers do.
        let outside = kind.outside || (kind.id == "quantized" && !made.gguf)
        let maker = state.reader.makerName(String(made.id.prefix { $0 != "/" })), name = Discover.plainName(made.id), downloads = Discover.count(made.downloads) + " downloads"
        return Button { open(made, outside: outside) } label: {
            HStack(spacing: 14) {
                Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).frame(maxWidth: .infinity, alignment: .leading)
                Text(maker).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).frame(width: 150, alignment: .leading)
                Text(downloads).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 110, alignment: .trailing)
                Image(systemName: outside ? "arrow.up.right.square" : "chevron.right").font(.system(size: 11)).foregroundStyle(Brand.muted).frame(width: 14)
            }
            .lineLimit(1)
            .padding(.horizontal, 10).frame(height: 44).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(made.id)
        .accessibilityLabel("\(name) by \(maker). \(downloads)" + (outside ? ". Opens Hugging Face" : ""))
    }
}

// MARK: the title bar's row

/// "New and fits", over the line of the title bar's list. Opening it, or its cross, puts that model's row away for good.
struct NewAndFitsRow: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let done: () -> Void

    var body: some View {
        if let hit = model.newAndFits { row(hit, Discover.title(hit.id)) }
    }

    func row(_ hit: DiscoverHit, _ name: String) -> some View {
        let shape = RoundedRectangle(cornerRadius: 10)
        return HStack(spacing: 0) {
            Button { model.putAway(hit.id); done(); model.openDiscover(.model(hit.id)) } label: {
                HStack(spacing: 12) {
                    MakerLogo(state: state, maker: hit.model.maker, size: 38)
                    VStack(alignment: .leading, spacing: 1) {
                        Text(DiscoverWords.newAndFits + name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                        Text(DiscoverWords.newWhy).font(.system(size: 12)).foregroundStyle(Brand.muted)
                    }
                    .lineLimit(1)
                    Spacer(minLength: 0)
                    Image(systemName: "chevron.right").font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.muted)
                }
                .padding(.leading, 12).frame(height: 60).contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityLabel("\(DiscoverWords.newAndFits)\(name). \(DiscoverWords.newWhy)")
            Button { model.putAway(hit.id) } label: { ChipCross().padding(10).contentShape(Rectangle()) }
                .buttonStyle(.plain).help("Don’t show it again").accessibilityLabel("Don’t show \(name) again")
        }
        .background(Brand.accent.opacity(0.12), in: shape)
        .overlay(shape.strokeBorder(Brand.seam))
        .padding(.top, 6)
    }
}
