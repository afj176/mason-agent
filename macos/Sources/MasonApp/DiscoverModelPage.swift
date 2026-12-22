import SwiftUI
import MasonCore

// One model on Discover, what was made from it, and models side by side (docs/design/discover.md, sections 8 to 10).

/// What fits: the card's own words, bar and rules, then the builds to pick from.
struct DiscoverFitView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let m: DiscoverModel
    let block: DiscoverFitBlock
    /// The model's own page, with every line; beside the results there is less room.
    let whole: Bool
    /// The builds side by side.
    let across: Int
    @State private var showsAll = false

    var body: some View {
        VStack(alignment: .leading, spacing: whole ? 14 : 12) {
            if !block.warning.isEmpty { DiscoverProse(text: block.warning, color: Brand.caution) }
            VStack(alignment: .leading, spacing: 4) {
                if !block.label.isEmpty { Text(block.label).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(block.tooBig ? Brand.fitOver : Brand.accent) }
                Text(block.headline).font(Brand.display(whole ? 36 : 26, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).minimumScaleFactor(0.6)
                if whole, !block.lines.isEmpty {
                    VStack(alignment: .leading, spacing: 6) { ForEach(block.lines, id: \.text) { line in CardLineView(line: line) } }.padding(.top, 6)
                } else { DiscoverProse(text: block.note, color: block.card == nil ? Brand.muted : Brand.ink) }
            }
            .accessibilityElement(children: .combine)
            if let card = block.card { CardMemoryBar(card: card) }
            if block.builds.count > 1 { builds }
        }
    }

    var builds: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack(alignment: .firstTextBaseline, spacing: 12) {
                Text(DiscoverWords.pick).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer(minLength: 0)
                if whole, across > 2 { Text(DiscoverWords.ladderNote).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1) }
                Button("All \(block.builds.count) builds") { showsAll = true }.buttonStyle(LinkButtonStyle())
                    .popover(isPresented: $showsAll, arrowEdge: .bottom) { all }
            }
            EvenRows(items: block.steps, across: min(across, max(1, block.steps.count)), spacing: 8) { step in
                BuildTile(step: step, fit: model.discoverFit(m, build: step.build), chosen: step.build.file == block.chosen?.file, whole: whole) { pick(step.build) }
            }
        }
    }

    var all: some View {
        ScrollView {
            VStack(spacing: 2) {
                ForEach(block.builds, id: \.file) { build in allRow(build) }
            }
            .padding(6)
        }
        .frame(width: 430, height: min(420, CGFloat(block.builds.count) * 36 + 12))
    }

    func allRow(_ build: HubBuild) -> some View {
        let fit = model.discoverFit(m, build: build), name = Discover.buildName(build), size = ModelsWords.gb(m.bytes(build)), chosen = build.file == block.chosen?.file
        return Button { showsAll = false; pick(build) } label: {
            HStack(spacing: 10) {
                Text(name).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.ink).lineLimit(1).frame(width: 110, alignment: .leading)
                Text(size).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).frame(width: 74, alignment: .leading)
                Text(fit.text).font(.system(size: 12)).foregroundStyle(sizeTone(fit.tone)).lineLimit(1)
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 10).frame(height: 34)
            .background(chosen ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 7))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(build.file)
        .accessibilityLabel("\(name). \(size). \(fit.text)")
        .accessibilityAddTraits(chosen ? .isSelected : [])
    }

    func pick(_ build: HubBuild) { state.picked[m.id] = build.file }
}

struct BuildTile: View {
    let step: Discover.Step
    let fit: DiscoverFit
    let chosen: Bool
    let whole: Bool
    let action: () -> Void

    var body: some View {
        let name = Discover.buildName(step.build), size = ModelsWords.gb(fit.bytes)
        Button(action: action) {
            VStack(alignment: .leading, spacing: 3) {
                Text(step.label).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(step.label == "Best fit" ? Brand.success : Brand.ink).lineLimit(1)
                Text(size).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                Text(fit.short).font(.system(size: 12)).foregroundStyle(fit.tone == .good || fit.tone == .plain ? Brand.muted : sizeTone(fit.tone))
                    .lineLimit(2).multilineTextAlignment(.leading).fixedSize(horizontal: false, vertical: true)
                if whole { Text(name).font(.system(size: 11, design: .monospaced)).foregroundStyle(Brand.muted).lineLimit(1) }
            }
            .padding(.leading, 11).padding(.trailing, 8).padding(.vertical, 9)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .discoverTile(chosen: chosen, fill: .clear, radius: 8)
        }
        .buttonStyle(.plain)
        .help(step.build.file)
        .accessibilityLabel("\(step.label). \(size). \(fit.short). \(name)")
        .accessibilityAddTraits(chosen ? .isSelected : [])
    }
}

// MARK: a model

struct DiscoverModelPage: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let id: String
    let room: DiscoverRoom

    var body: some View {
        if let m = model.discoverModel(id) { content(m) }
        else if state.missing.contains(id.lowercased()) { missing }
        else {
            HStack(spacing: 10) {
                ProgressView().controlSize(.small)
                Text("Reading \(id) on Hugging Face…").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
            }
        }
    }

    var missing: some View {
        VStack(alignment: .leading, spacing: 10) {
            DiscoverTitle(text: DiscoverWords.missing)
            DiscoverProse(text: id + " isn’t on Hugging Face, or it didn’t answer.", color: Brand.muted)
            Button("Try again") { model.readModel(id) }.buttonStyle(ShellButtonStyle(primary: true, height: 34, size: 13, padding: 16))
        }
        .discoverPanel()
    }

    func content(_ m: DiscoverModel) -> some View {
        let fit = model.pickedFit(m)
        return VStack(alignment: .leading, spacing: 22) {
            if room == .full {
                HStack(spacing: 20) { title(m); Spacer(minLength: 0); buttons(m, fit) }
                SplitRow(shares: [6, 5]) { left(m, fit); right(m, fit) }
            } else {
                title(m)
                buttons(m, fit)
                left(m, fit)
                right(m, fit)
            }
        }
    }

    func title(_ m: DiscoverModel) -> some View {
        HStack(spacing: room == .full ? 20 : 16) {
            MakerLogo(state: state, maker: m.maker, size: room == .full ? 72 : 52)
            VStack(alignment: .leading, spacing: 4) {
                DiscoverTitle(text: Discover.title(m.id), size: room == .full ? 32 : 24)
                Text(DiscoverWords.about(m, maker: state.reader.makerName(m.maker), now: Date(), released: true, licence: true)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                DiscoverAbilities(m: m)
            }
        }
    }

    func buttons(_ m: DiscoverModel, _ fit: DiscoverFit) -> some View {
        HStack(spacing: 12) {
            Button("Compare") { model.compareWith(m) }.buttonStyle(ShellButtonStyle(height: 38, size: 13, padding: 16))
            DiscoverGetButton(page: page, m: m, fit: fit, primary: true, height: 38)
        }
        .fixedSize()
    }

    func left(_ m: DiscoverModel, _ fit: DiscoverFit) -> some View {
        VStack(spacing: 16) {
            VStack(alignment: .leading, spacing: 14) {
                DiscoverFitView(state: state, m: m, block: model.fitBlock(m), whole: true, across: room == .one ? 2 : 6)
                if let build = fit.build {
                    Text(DiscoverWords.source(state.reader.makerName(m.buildMaker), read: state.reader.known(m, build) != nil)).font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
            }
            .discoverPanel()
            VStack(alignment: .leading, spacing: 10) {
                DiscoverTitle(text: "From " + state.reader.makerName(m.maker))
                DiscoverProse(text: m.words.isEmpty ? DiscoverWords.noWords : m.words)
                Button(DiscoverWords.fullCard) { openHubPage(m.id) }.buttonStyle(LinkButtonStyle(size: Size.ui))
            }
            .discoverPanel()
        }
    }

    func right(_ m: DiscoverModel, _ fit: DiscoverFit) -> some View {
        let alike = state.day.map { Discover.alike(model.discoverHit(m), model.dayHits(), $0) } ?? []
        let made = DiscoverKind.all.filter { $0.count(m) > 0 }
        return VStack(spacing: 16) {
            DiscoverScores(page: page, state: state, m: m, fit: fit)
            if !made.isEmpty, !alike.isEmpty, room > .one {
                SplitRow(shares: [1, 1], stretches: true) { MadeFromIt(m: m, kinds: made); IfYouLikeThis(state: state, alike: alike) }
            } else {
                if !made.isEmpty { MadeFromIt(m: m, kinds: made) }
                if !alike.isEmpty { IfYouLikeThis(state: state, alike: alike) }
            }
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

/// The makers' scores, then what Mason's coding test said on this Mac.
struct DiscoverScores: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let m: DiscoverModel
    let fit: DiscoverFit

    /// The file of the build that is shown; another build's file has its own result.
    var file: LocalModel? { fit.build.flatMap { model.localFile(for: $0) } }

    var body: some View {
        let scores = Discover.shown(m, coding: state.day?.codingKey ?? "")
        VStack(alignment: .leading, spacing: 13) {
            DiscoverTitle(text: "How it scores")
            ForEach(scores, id: \.key) { score in row(score) }
            Text(Discover.reportedBy(scores, maker: state.reader.makerName(m.maker))).font(.system(size: 12)).foregroundStyle(Brand.muted)
            DiscoverRule()
            HStack(alignment: .center, spacing: 14) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("On your computer").font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    DiscoverProse(text: said, color: Brand.muted)
                }
                Spacer(minLength: 0)
                test.fixedSize()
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

    var said: String {
        if let file { return page.testing?.path == file.path ? page.testing?.step ?? "" : DiscoverWords.tested(record(file)) }
        guard let build = fit.build else { return DiscoverWords.tested(nil) }
        return DiscoverWords.untested(waits: state.kept.waits(build), inUse: model.server?.model.displayName)
    }
    func record(_ file: LocalModel) -> ModelTestRecord? { state.records[ModelRecords.key(file: file.path)]?.jobs.test }

    @ViewBuilder var test: some View {
        if let file {
            let running = page.testing?.path == file.path
            RoundChip(on: true, name: "Run the coding test", action: { model.runCodingTest(file) }) {
                Text(running ? "Testing…" : record(file) == nil ? "Run the test" : "Run it again")
            }
            .disabled(page.testing != nil || model.modelBusy != nil || model.runWorking || !model.pickState(file).isSelectable)
        } else if let build = fit.build, fit.place != .needsAccess {
            let waits = state.kept.waits(build)
            RoundChip(on: true, name: waits ? DiscoverWords.dontTest : DiscoverWords.testWhenReady, action: { model.testLater(build, !waits) }) {
                HStack(spacing: 8) {
                    Text(waits ? DiscoverWords.willTest : DiscoverWords.testWhenReady)
                    if waits { ChipCross() }
                }
            }
        }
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

struct IfYouLikeThis: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let alike: [Discover.Similar]

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            DiscoverTitle(text: "If you like this")
            VStack(spacing: 2) { ForEach(alike) { one in row(one) } }
        }
        .discoverPanel()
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

// MARK: compare

struct DiscoverComparePage: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let ids: [String]
    let room: DiscoverRoom
    let width: CGFloat
    @State private var adding = false

    /// The models that were read, each once.
    var known: [DiscoverModel] {
        var seen = Set<String>()
        return ids.compactMap { model.discoverModel($0) }.filter { seen.insert($0.id).inserted }
    }
    var waiting: String {
        ids.contains { model.discoverModel($0) == nil && !state.missing.contains($0.lowercased()) } ? "Reading on Hugging Face…" : "Mason couldn’t read one of these."
    }

    var body: some View {
        let hits = known.map { DiscoverHit($0, model.pickedFit($0)) }
        VStack(alignment: .leading, spacing: 20) {
            HStack {
                DiscoverTitle(text: "Compare", size: 24)
                Spacer(minLength: 0)
                if hits.count < 4 { addButton }
            }
            if hits.count < ids.count { Text(waiting).font(.system(size: Size.ui)).foregroundStyle(Brand.muted) }
            if !hits.isEmpty {
                table(hits).modelsCard()
                Text(DiscoverWords.compareFoot).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
        }
    }

    var addButton: some View {
        Button { adding = true } label: { HStack(spacing: 8) { Image(systemName: "plus").font(.system(size: 12)); Text("Add a model") } }
            .buttonStyle(ShellButtonStyle(height: 36, size: 13, padding: 16))
            .popover(isPresented: $adding, arrowEdge: .bottom) {
                DiscoverAddList(state: state, ids: ids) { id in adding = false; model.compare(ids + [id]) }.environmentObject(model)
            }
    }

    var nameWidth: CGFloat { room == .full ? 190 : 110 }

    @ViewBuilder func table(_ hits: [DiscoverHit]) -> some View {
        let count = CGFloat(hits.count), each: CGFloat = max(150, (width - nameWidth - 40) / count - 14)
        let needed: CGFloat = nameWidth + count * (each + 14) + 36
        if needed > width + 1 { ScrollView(.horizontal) { rows(hits, each) } } else { rows(hits, each) }
    }

    func rows(_ hits: [DiscoverHit], _ each: CGFloat) -> some View {
        let titles = Discover.titles(hits.map(\.id)), here = model.discoverHere()
        let rows = Discover.compare(hits, state.day) { here.tested($0, records: state.records) }
        return VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .top, spacing: 14) {
                Color.clear.frame(width: nameWidth, height: 1)
                ForEach(hits) { hit in head(hit, titles[hit.id] ?? hit.id, removable: hits.count > 2, first: hit.id == hits.first?.id).frame(width: each, alignment: .leading) }
            }
            .padding(18)
            ForEach(rows) { row in line(row, each) }
        }
    }

    func line(_ row: Discover.CompareRow, _ each: CGFloat) -> some View {
        VStack(spacing: 0) {
            DiscoverRule()
            HStack(alignment: .center, spacing: 14) {
                Text(row.name).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).frame(width: nameWidth, alignment: .leading)
                ForEach(Array(row.cells.enumerated()), id: \.offset) { index, cell in
                    let best = index == row.best
                    Text(cell).font(.system(size: Size.ui, weight: best ? .bold : .regular)).foregroundStyle(best ? Brand.success : Brand.ink)
                        .fixedSize(horizontal: false, vertical: true)
                        .frame(width: each, alignment: .leading)
                        .accessibilityLabel(cell + (best ? ", the best of these" : ""))
                }
            }
            .padding(.horizontal, 18).padding(.vertical, 12)
            .accessibilityElement(children: .combine)
        }
    }

    func head(_ hit: DiscoverHit, _ name: String, removable: Bool, first: Bool) -> some View {
        VStack(alignment: .leading, spacing: 13) {
            HStack(spacing: 12) {
                // In a narrow window three names and their buttons need the room.
                if !removable || room == .full { MakerLogo(state: state, maker: hit.model.maker, size: 40) }
                DiscoverTitle(text: name, size: room == .full ? 16 : 14).lineLimit(3).help(name)
                Spacer(minLength: 0)
                if removable {
                    Button { model.compare(ids.filter { model.discoverModel($0)?.id != hit.id }) } label: { ChipCross().padding(7).contentShape(Rectangle()) }
                        .buttonStyle(.plain).help("Remove").accessibilityLabel("Remove " + name)
                }
            }
            DiscoverGetButton(page: page, m: hit.model, fit: hit.fit, primary: first)
        }
    }
}

/// The day's models and what the search found, to add one beside the others.
struct DiscoverAddList: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let ids: [String]
    let add: (String) -> Void

    var hits: [DiscoverHit] {
        var seen = Set(ids.map { $0.lowercased() })
        return ((state.day?.models ?? []) + (state.search.found ?? [])).filter { seen.insert($0.id.lowercased()).inserted }.map { model.discoverHit($0) }
    }

    var body: some View {
        let hits = self.hits, titles = Discover.titles(hits.map(\.id))
        if hits.isEmpty {
            Text(DiscoverWords.nothingToAdd).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).padding(16)
        } else {
            ScrollView {
                VStack(spacing: 2) { ForEach(hits) { hit in row(hit, titles[hit.id] ?? hit.id) } }.padding(6)
            }
            .frame(width: 400, height: min(440, CGFloat(hits.count) * 44 + 12))
        }
    }

    func row(_ hit: DiscoverHit, _ name: String) -> some View {
        Button { add(hit.id) } label: {
            HStack(spacing: 11) {
                MakerLogo(state: state, maker: hit.model.maker, size: 26)
                Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
                Spacer(minLength: 8)
                DiscoverFitLine(text: hit.fit.text, tone: hit.fit.tone).fixedSize()
            }
            .padding(.horizontal, 10).frame(height: 42).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(name + ". " + hit.fit.text)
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
