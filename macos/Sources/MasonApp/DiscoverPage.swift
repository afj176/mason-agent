import SwiftUI
import MasonCore

// Discover on the Models page (docs/design/discover.md, sections 6 and 7): the page of the day and the search. A model,
// what was made from it and compare are in DiscoverModelPage.swift; the state is DiscoverState.

/// "Models", its two tabs and this Mac's graphics.
struct ModelsTabs: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let discover: Bool
    var showsGraphics = true

    var body: some View {
        let graphics = DiscoverWords.graphics(page.graphics, page.memory)
        HStack(spacing: 20) {
            Text(ModelsWords.title).font(Brand.display(22, weight: .bold)).foregroundStyle(Brand.ink).accessibilityAddTraits(.isHeader)
            HStack(spacing: 2) {
                tab(DiscoverWords.inUseTab, !discover) { page.show(.card) }
                tab(DiscoverWords.tab, discover) { model.openDiscover() }
            }
            .padding(3)
            .background(Brand.surface, in: RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(Brand.seam))
            Spacer(minLength: 0)
            if showsGraphics, !graphics.isEmpty {
                HStack(spacing: 8) {
                    Image(systemName: "cpu").font(.system(size: 14)).accessibilityHidden(true)
                    Text(graphics).font(.system(size: Size.ui)).lineLimit(1)
                }
                .foregroundStyle(Brand.muted)
            }
        }
    }

    func tab(_ name: String, _ on: Bool, _ open: @escaping () -> Void) -> some View {
        Button(action: open) {
            Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(on ? Brand.ink : Brand.muted)
                .padding(.horizontal, 17).frame(height: 30)
                .background(on ? Brand.background : Color.clear, in: RoundedRectangle(cornerRadius: 6))
                .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(on ? Brand.seam : Color.clear))
                .contentShape(RoundedRectangle(cornerRadius: 6))
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
    }
}

struct DiscoverRoot: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState

    var body: some View {
        GeometryReader { space in
            let width = min(1116, max(0, space.size.width - 48))
            VStack(spacing: 0) {
                head(DiscoverRoom(width))
                    .frame(width: width, alignment: .leading)
                    .padding(.top, 22).padding(.bottom, 14)
                ZStack(alignment: .top) {
                    // The page and the results stay where they were scrolled to while a model is open.
                    layer(.home, width) { DayPage(page: page, state: state, room: DiscoverRoom(width)) }
                    if state.trail.at == .search || state.trail.behind.contains(.search) {
                        layer(.search, width) { DiscoverSearchPage(page: page, state: state, room: DiscoverRoom(width), width: width) }
                    }
                    if !state.trail.onPage { column(width) { opened(width) }.id(state.trail.at) }
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        }
        .onAppear { model.readDay() }
        .task(id: model.runtimePath) { await model.readDiscoverLoads() }
        .task { await model.readDiscoverRecords() }
    }

    @ViewBuilder func head(_ room: DiscoverRoom) -> some View {
        if state.trail.onPage {
            VStack(alignment: .leading, spacing: 18) {
                ModelsTabs(page: page, discover: true, showsGraphics: room > .one)
                DiscoverSearchBox(state: state)
            }
        } else {
            Button { model.goBack() } label: {
                HStack(spacing: 8) {
                    Image(systemName: "chevron.left").font(.system(size: 11, weight: .semibold))
                    Text(behind).font(.system(size: Size.ui, weight: .semibold)).lineLimit(1)
                }
                .foregroundStyle(Brand.accent).padding(.vertical, 3).contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .keyboardShortcut("[", modifiers: .command)
            .help("Back to \(behind) (⌘[)")
            .accessibilityLabel("Back to " + behind)
        }
    }

    /// The place the way back leads to.
    var behind: String {
        switch state.trail.behind.last ?? .home {
        case .home, .search: return DiscoverWords.tab
        case .model(let id): return Discover.title(model.discoverModel(id)?.id ?? id)
        case .compare: return "Compare"
        case .made(_, let kind): return DiscoverKind.of(kind).title
        }
    }

    func column<Content: View>(_ width: CGFloat, @ViewBuilder _ content: () -> Content) -> some View {
        ScrollView {
            content().frame(width: width, alignment: .leading).padding(.bottom, 28).frame(maxWidth: .infinity)
        }
    }

    func layer<Content: View>(_ spot: DiscoverSpot, _ width: CGFloat, @ViewBuilder _ content: () -> Content) -> some View {
        let front = state.trail.at == spot
        return column(width, content).opacity(front ? 1 : 0).disabled(!front).allowsHitTesting(front).accessibilityHidden(!front)
    }

    @ViewBuilder func opened(_ width: CGFloat) -> some View {
        switch state.trail.at {
        case .home, .search: EmptyView()
        case .model(let id): DiscoverModelPage(page: page, state: state, id: id, room: DiscoverRoom(width))
        case .compare(let ids): DiscoverComparePage(page: page, state: state, ids: ids, room: DiscoverRoom(width), width: width)
        case .made(let id, let kind): DiscoverMadePage(state: state, id: id, kind: DiscoverKind.of(kind))
        }
    }
}

struct DiscoverSearchBox: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    @FocusState private var typing: Bool

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 10)
        HStack(spacing: 14) {
            Image(systemName: "magnifyingglass").font(.system(size: 14)).foregroundStyle(Brand.muted).accessibilityHidden(true)
            TextField(DiscoverWords.placeholder, text: Binding(get: { state.search.text }, set: { model.searchTyped($0) }))
                .textFieldStyle(.plain).font(.system(size: 14)).foregroundStyle(Brand.ink)
                .focused($typing)
                .accessibilityLabel("Search models, or say what you need")
                .onSubmit { model.searchEntered() }
                .onKeyPress(.downArrow) { model.moveChosen(1); return .handled }
                .onKeyPress(.upArrow) { model.moveChosen(-1); return .handled }
                .onKeyPress(.escape) {
                    guard !state.search.text.isEmpty else { return .ignored }
                    model.searchTyped("")
                    return .handled
                }
            if state.search.text.isEmpty, !typing {
                Text("⌘F").font(.system(size: 11)).foregroundStyle(Brand.muted).padding(.horizontal, 7).padding(.vertical, 3)
                    .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(Brand.seam)).accessibilityHidden(true)
            }
        }
        .padding(.horizontal, 17).frame(height: 48)
        .background(Brand.surface, in: shape)
        .overlay(shape.strokeBorder(typing ? Brand.accent : Brand.seam))
        .contentShape(shape)
        .onTapGesture { typing = true }
        .onChange(of: state.wantsBox, initial: true) { _, wants in if wants { typing = true; state.wantsBox = false } }
    }
}

// MARK: the page of the day

struct DayPage: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let room: DiscoverRoom

    var body: some View {
        VStack(alignment: .leading, spacing: 22) {
            WrapRow {
                ForEach(Discover.quick, id: \.label) { quick in
                    RoundChip(name: quick.label, action: { model.searchFor(quick.ask) }) { Text(quick.label) }
                }
            }
            if let day = state.day {
                if !state.problem.isEmpty {
                    HStack(spacing: 12) {
                        Text(DiscoverWords.from(day.at, why: state.problem)).font(.system(size: 12)).foregroundStyle(Brand.caution)
                        Button("Try again") { model.readDay(again: true) }.buttonStyle(LinkButtonStyle())
                    }
                }
                sections(day)
            } else if !state.problem.isEmpty, !state.reading { nothing } else { DiscoverWaiting(room: room) }
        }
    }

    var nothing: some View {
        VStack(alignment: .leading, spacing: 10) {
            DiscoverTitle(text: state.problem)
            DiscoverProse(text: DiscoverWords.noDay, color: Brand.muted)
            HStack(spacing: 8) {
                Button("Try again") { model.readDay(again: true) }.buttonStyle(ShellButtonStyle(primary: true, height: 34, size: 13, padding: 16))
                Button("Files and folders") { page.show(.files) }.buttonStyle(ShellButtonStyle(height: 34, size: 13, padding: 16))
            }
        }
        .padding(.horizontal, 24).padding(.vertical, 20)
        .frame(maxWidth: .infinity, alignment: .leading)
        .modelsCard()
    }

    @ViewBuilder func sections(_ day: DiscoverDay) -> some View {
        let all = model.dayHits(), titles = Discover.titles(all.map(\.id))
        let spotlight = Discover.spotlight(all), trending = Discover.trending(all, most: 4)
        if !spotlight.isEmpty { SpotlightCard(page: page, state: state, shown: spotlight, all: all, day: day, titles: titles, room: room) }
        if !trending.isEmpty {
            VStack(alignment: .leading, spacing: 10) {
                HStack(alignment: .firstTextBaseline, spacing: 12) {
                    DiscoverTitle(text: DiscoverWords.trending)
                    if room > .one { Text(DiscoverWords.trendingNote).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1) }
                    Spacer(minLength: 0)
                    Button("See all") { model.showAllTrending() }.buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold).accessibilityLabel("See all trending models")
                }
                EvenRows(items: trending, across: room == .full ? 4 : room == .some ? 2 : 1) { hit in
                    TrendCard(state: state, hit: hit, name: titles[hit.id] ?? hit.id)
                }
            }
        }
        lists(day, Discover.bestAtCoding(all, day.codingKey), Discover.small(all), titles)
        makers(day)
    }

    @ViewBuilder func lists(_ day: DiscoverDay, _ coding: [DiscoverHit], _ small: [DiscoverHit], _ titles: [String: String]) -> some View {
        if room == .full, !coding.isEmpty, !small.isEmpty {
            SplitRow(shares: [3, 2], spacing: 14, stretches: true) {
                CodingCard(state: state, hits: coding, day: day, titles: titles, room: room)
                SmallCard(state: state, hits: small, titles: titles)
            }
        } else {
            if !coding.isEmpty { CodingCard(state: state, hits: coding, day: day, titles: titles, room: room) }
            if !small.isEmpty { SmallCard(state: state, hits: small, titles: titles) }
        }
    }

    @ViewBuilder func makers(_ day: DiscoverDay) -> some View {
        let makers = Discover.makers(day)
        if !makers.isEmpty {
            let layout = room == .full ? AnyLayout(HStackLayout(alignment: .top, spacing: 26)) : AnyLayout(VStackLayout(alignment: .leading, spacing: 10))
            layout {
                DiscoverTitle(text: DiscoverWords.makers, size: 14).padding(.top, room == .full ? 7 : 0).fixedSize()
                WrapRow(spacing: 10) {
                    ForEach(makers, id: \.self) { maker in
                        let name = state.reader.makerName(maker)
                        RoundChip(name: "Models by " + name, action: { model.searchFor(DiscoverAsk().with { $0.maker = maker }) }) {
                            HStack(spacing: 9) { MakerLogo(state: state, maker: maker, size: 20); Text(name) }
                        }
                    }
                }
            }
        }
    }
}

/// The page's shape while the first list is read.
struct DiscoverWaiting: View {
    let room: DiscoverRoom
    struct Block: Identifiable { let id: Int }

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 10) {
                ProgressView().controlSize(.small)
                Text(DiscoverWords.readingDay).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
            }
            quiet(320)
            EvenRows(items: (0..<4).map { Block(id: $0) }, across: room == .full ? 4 : room == .some ? 2 : 1) { _ in quiet(180) }
            quiet(280)
        }
        .accessibilityElement(children: .combine)
    }
    func quiet(_ height: CGFloat) -> some View { RoundedRectangle(cornerRadius: 12).fill(Brand.surface).opacity(0.55).frame(height: height) }
}

/// One model at a time that is trending and fits, with dots. It never moves by itself.
struct SpotlightCard: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let shown: [DiscoverHit]
    let all: [DiscoverHit]
    let day: DiscoverDay
    let titles: [String: String]
    let room: DiscoverRoom

    var at: Int { min(max(0, state.spotlight), shown.count - 1) }
    var wide: Bool { room == .full }

    var body: some View {
        if wide {
            HStack(alignment: .top, spacing: 24) {
                words(shown[at]).frame(maxWidth: .infinity, alignment: .leading)
                VStack(spacing: 0) {
                    Spacer(minLength: 0)
                    PoseImage(pose: .chooseModel, height: 210).frame(maxWidth: 280)
                    Spacer(minLength: 0)
                    dots
                }
                .frame(width: 300)
            }
            // Room for the longest of them, so the dots never move the page.
            .frame(minHeight: 292)
            .padding(.horizontal, 28).padding(.top, 26).padding(.bottom, 20)
            .modelsCard()
        } else {
            VStack(alignment: .leading, spacing: 15) { words(shown[at]); dots }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 24).padding(.vertical, 20)
                .modelsCard()
        }
    }

    func words(_ hit: DiscoverHit) -> some View {
        VStack(alignment: .leading, spacing: 15) {
            Text(DiscoverWords.spotlight).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.accent)
            HStack(spacing: 15) {
                MakerLogo(state: state, maker: hit.model.maker, size: wide ? 52 : 44)
                VStack(alignment: .leading, spacing: 2) {
                    DiscoverTitle(text: titles[hit.id] ?? hit.id, size: wide ? 30 : 24)
                    Text(DiscoverWords.about(hit.model, maker: state.reader.makerName(hit.model.maker), now: Date(), released: true)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                }
            }
            if !hit.model.words.isEmpty { DiscoverProse(text: hit.model.words, size: 14, lines: 3).frame(maxWidth: 580, alignment: .leading) }
            VStack(alignment: .leading, spacing: 7) {
                ForEach(Discover.facts(hit, day, all: all), id: \.self) { fact in
                    HStack(alignment: .firstTextBaseline, spacing: 11) {
                        Image(systemName: "checkmark").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.success)
                        DiscoverProse(text: fact)
                    }
                }
            }
            WrapRow(spacing: 10) {
                DiscoverGetButton(page: page, m: hit.model, fit: hit.fit, primary: true, height: 36)
                Button("See details") { model.go(.model(hit.id)) }.buttonStyle(ShellButtonStyle(height: 36, size: 13, padding: 16))
                Button("Compare") { model.compareWith(hit.model) }.buttonStyle(ShellButtonStyle(height: 36, size: 13, padding: 16))
            }
        }
    }

    @ViewBuilder var dots: some View {
        if shown.count > 1 {
            HStack(spacing: 3) {
                ForEach(Array(shown.enumerated()), id: \.element.id) { index, hit in
                    Button { state.spotlight = index } label: {
                        Capsule().fill(index == at ? Brand.accent : Brand.muted.opacity(0.4)).frame(width: index == at ? 18 : 7, height: 7)
                            .padding(.horizontal, 5).padding(.vertical, 8).contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel("\(titles[hit.id] ?? hit.id), \(index + 1) of \(shown.count)")
                    .accessibilityAddTraits(index == at ? .isSelected : [])
                }
            }
        }
    }
}

struct TrendCard: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let hit: DiscoverHit
    let name: String

    var body: some View {
        let m = hit.model, maker = state.reader.makerName(m.maker), age = Discover.age(m.created, now: Date())
        Button { model.go(.model(m.id)) } label: {
            VStack(alignment: .leading, spacing: 0) {
                HStack(spacing: 11) {
                    MakerLogo(state: state, maker: m.maker, size: 38)
                    VStack(alignment: .leading, spacing: 1) {
                        Text(name).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1)
                        Text(maker + (age.isEmpty ? "" : ", " + age)).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                    }
                    Spacer(minLength: 0)
                }
                DiscoverProse(text: m.words, lines: 3).padding(.top, 12).padding(.bottom, 14)
                Spacer(minLength: 0)
                DiscoverFitLine(text: hit.fit.text, tone: hit.fit.tone)
                Text(DiscoverWords.counts(m)).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).padding(.top, 9)
            }
            .padding(.horizontal, 16).padding(.vertical, 15)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .discoverTile()
        }
        .buttonStyle(.plain)
        .help(name)
        .accessibilityLabel("\(name) by \(maker). \(hit.fit.text)")
    }
}

struct CodingCard: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let hits: [DiscoverHit]
    let day: DiscoverDay
    let titles: [String: String]
    let room: DiscoverRoom

    func score(_ hit: DiscoverHit) -> DiscoverScore? { Discover.score(hit.model, day.codingKey) }

    var body: some View {
        let benchmark = hits.first.flatMap(score).map { Discover.scoreName($0, day) } ?? ""
        VStack(alignment: .leading, spacing: 12) {
            HStack(alignment: .firstTextBaseline) {
                DiscoverTitle(text: DiscoverWords.coding)
                Spacer(minLength: 12)
                Text(benchmark + " score").font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
            }
            VStack(spacing: 0) { ForEach(hits) { hit in row(hit, benchmark) } }
            DiscoverProse(text: DiscoverWords.codingNote, size: 12, color: Brand.muted)
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 22).padding(.top, 19).padding(.bottom, 18)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .modelsCard()
    }

    func row(_ hit: DiscoverHit, _ benchmark: String) -> some View {
        let value = score(hit)?.value ?? 0, name = titles[hit.id] ?? hit.id
        return Button { model.go(.model(hit.id)) } label: {
            HStack(spacing: 12) {
                MakerLogo(state: state, maker: hit.model.maker, size: 28)
                Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).frame(maxWidth: room > .one ? 170 : .infinity, alignment: .leading)
                if room > .one { SegmentBar(fraction: Discover.meter(value), color: Brand.accent, height: 11) }
                Text(Discover.scoreText(value)).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).monospacedDigit().frame(width: 40, alignment: .trailing)
                if room > .one { Text(hit.fit.room.map { ContextSizes.label($0) + " context" } ?? "").font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 90, alignment: .trailing) }
            }
            .frame(height: 40).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("\(name). \(benchmark) \(Discover.scoreText(value)). \(hit.fit.text)")
    }
}

struct SmallCard: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var state: DiscoverState
    let hits: [DiscoverHit]
    let titles: [String: String]

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            DiscoverTitle(text: DiscoverWords.small)
            VStack(spacing: 4) { ForEach(hits) { hit in row(hit) } }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 22).padding(.top, 19).padding(.bottom, 16)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .modelsCard()
    }

    func row(_ hit: DiscoverHit) -> some View {
        let name = titles[hit.id] ?? hit.id, size = ModelsWords.gb(hit.fit.bytes), can = Discover.sentence(Discover.canDo(hit.model))
        return Button { model.go(.model(hit.id)) } label: {
            HStack(spacing: 12) {
                MakerLogo(state: state, maker: hit.model.maker, size: 36)
                VStack(alignment: .leading, spacing: 1) {
                    Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    Text(can.isEmpty ? DiscoverWords.about(hit.model, maker: state.reader.makerName(hit.model.maker), now: Date()) : can).font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
                .lineLimit(1)
                Spacer(minLength: 8)
                Text(size).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
            }
            .frame(height: 54).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("\(name). \(size). \(can)")
    }
}

// MARK: search

struct DiscoverSearchPage: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let room: DiscoverRoom
    let width: CGFloat

    var body: some View {
        let hits = model.searchHits(), all = hits.matches + hits.close
        let titles = Discover.titles(all.map(\.id)), chosen = all.first { $0.id == state.search.chosen } ?? all.first
        VStack(alignment: .leading, spacing: 20) {
            HStack(alignment: .top, spacing: 12) {
                chips
                Spacer(minLength: 0)
                DiscoverSortMenu(state: state, label: room > .one)
            }
            if !state.search.problem.isEmpty {
                HStack(spacing: 12) {
                    Text(state.search.problem + (all.isEmpty ? "" : " " + DiscoverWords.fromDay)).font(.system(size: Size.ui)).foregroundStyle(Brand.caution)
                    Button("Try again") { model.askHub() }.buttonStyle(LinkButtonStyle(size: Size.ui))
                }
            }
            if room == .full, let chosen {
                HStack(alignment: .top, spacing: 22) {
                    list(hits, titles, chosen: chosen.id, preview: true).frame(maxWidth: .infinity)
                    DiscoverPreview(page: page, state: state, hit: chosen, name: titles[chosen.id] ?? chosen.id, matches: hits.matches).frame(width: 500)
                }
            } else { list(hits, titles, chosen: state.moved ? chosen?.id : nil, preview: false) }
        }
    }

    @ViewBuilder var chips: some View {
        let chips = Discover.chips(state.search.ask, makerName: state.reader.makerName(state.search.ask.maker))
        WrapRow {
            if !chips.isEmpty { Text(DiscoverWords.readAs).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).frame(height: 32) }
            ForEach(chips) { chip in
                RoundChip(on: true, name: "Remove " + chip.label, action: { model.removeChip(chip) }) {
                    HStack(spacing: 8) { Text(chip.label); ChipCross() }
                }
            }
        }
    }

    func list(_ hits: (matches: [DiscoverHit], close: [DiscoverHit]), _ titles: [String: String], chosen: String?, preview: Bool) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 10) {
                Text(DiscoverWords.models(hits.matches.count)).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                Text(state.searching ? DiscoverWords.looking : DiscoverWords.grouped).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                if state.searching { ProgressView().controlSize(.small) }
            }
            .padding(.leading, 14).padding(.bottom, 4)
            .accessibilityElement(children: .combine).accessibilityAddTraits(.updatesFrequently)
            if hits.matches.isEmpty, !state.searching {
                DiscoverProse(text: hits.close.isEmpty ? DiscoverWords.noMatch : DiscoverWords.onlyClose, color: Brand.muted).padding(.horizontal, 14).padding(.vertical, 6)
            }
            ForEach(hits.matches) { hit in row(hit, titles, chosen, preview) }
            if !hits.close.isEmpty {
                DiscoverRule().padding(.top, 8).padding(.bottom, 6)
                Text(DiscoverWords.close).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.muted).padding(.horizontal, 14).padding(.vertical, 4).accessibilityAddTraits(.isHeader)
                ForEach(hits.close) { hit in row(hit, titles, chosen, preview) }
            }
        }
    }

    /// With the preview beside the list a click chooses, and a click on the chosen one opens it.
    func row(_ hit: DiscoverHit, _ titles: [String: String], _ chosen: String?, _ preview: Bool) -> some View {
        DiscoverResultRow(state: state, hit: hit, name: titles[hit.id] ?? hit.id, chosen: hit.id == chosen) {
            if preview, hit.id != chosen { state.search.chosen = hit.id } else { model.go(.model(hit.id)) }
        }
    }
}

struct DiscoverSortMenu: View {
    @ObservedObject var state: DiscoverState
    let label: Bool
    @State private var open = false

    var body: some View {
        HStack(spacing: 8) {
            if label { Text("Sorted by").font(.system(size: Size.ui)).foregroundStyle(Brand.muted) }
            RoundChip(name: "Sorted by " + state.search.order.rawValue, action: { open = true }) {
                HStack(spacing: 8) { Text(state.search.order.rawValue); Image(systemName: "chevron.down").font(.system(size: 9, weight: .semibold)).foregroundStyle(Brand.muted) }
            }
            .popover(isPresented: $open, arrowEdge: .bottom) {
                VStack(spacing: 2) {
                    ForEach(DiscoverOrder.allCases) { order in
                        ChoiceRow(name: order.rawValue, hint: order.hint, selected: order == state.search.order) {
                            state.search.order = order; state.search.chosen = ""; open = false
                        }
                    }
                }
                .padding(5).frame(width: 280)
            }
        }
        .fixedSize()
    }
}

struct DiscoverResultRow: View {
    @ObservedObject var state: DiscoverState
    let hit: DiscoverHit
    let name: String
    let chosen: Bool
    let action: () -> Void

    var words: String { hit.model.words.isEmpty ? Discover.sentence(Discover.canDo(hit.model)) : hit.model.words }
    var fit: String { hit.miss.isEmpty ? hit.fit.text : hit.miss }

    var body: some View {
        let maker = state.reader.makerName(hit.model.maker)
        Button(action: action) {
            HStack(alignment: .top, spacing: 13) {
                MakerLogo(state: state, maker: hit.model.maker, size: 40)
                VStack(alignment: .leading, spacing: 2) {
                    HStack(alignment: .firstTextBaseline, spacing: 9) {
                        Text(name).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink).layoutPriority(1)
                        Text(maker).font(.system(size: 12)).foregroundStyle(Brand.muted)
                    }
                    Text(words).font(.system(size: Size.ui)).foregroundStyle(Brand.ink)
                    Text(DiscoverWords.copies(hit.model)).font(.system(size: 12)).foregroundStyle(Brand.muted)
                }
                .lineLimit(1)
                .frame(maxWidth: .infinity, alignment: .leading)
                VStack(alignment: .trailing, spacing: 3) {
                    Text(hit.fit.build == nil ? "" : ModelsWords.gb(hit.fit.bytes)).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    if hit.miss.isEmpty { DiscoverFitLine(text: fit, tone: hit.fit.tone).fixedSize() }
                    else { DiscoverFitLine(text: fit, tone: .caution).frame(width: 210, alignment: .trailing) }
                }
            }
            .padding(.horizontal, 14).padding(.vertical, 11)
            .discoverTile(chosen: chosen, line: .clear, fill: .clear)
        }
        .buttonStyle(.plain)
        .help(hit.miss)
        .accessibilityLabel("\(name) by \(maker). \(fit). \(words)")
        .accessibilityAddTraits(chosen ? .isSelected : [])
    }
}

/// The chosen result beside the list.
struct DiscoverPreview: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let hit: DiscoverHit
    let name: String
    let matches: [DiscoverHit]

    /// The heading and the words of why it is here.
    var why: (title: String, text: String)? {
        if matches.first?.id == hit.id {
            let text = Discover.whyFirst(hit, of: matches, state.search.ask, order: state.search.order, day: state.day, now: Date())
            return text.isEmpty ? nil : (DiscoverWords.why, text)
        }
        return hit.miss.isEmpty ? nil : (DiscoverWords.whyClose, hit.miss + ".")
    }

    var body: some View {
        let m = hit.model, fit = model.pickedFit(m, ask: state.search.ask), used = model.discoverInUse
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 13) {
                MakerLogo(state: state, maker: m.maker, size: 46)
                VStack(alignment: .leading, spacing: 2) {
                    DiscoverTitle(text: name, size: 20)
                    Text(DiscoverWords.about(m, maker: state.reader.makerName(m.maker), now: nil, licence: true)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1)
                }
                Spacer(minLength: 0)
                DiscoverGetButton(page: page, m: m, fit: fit, primary: true, height: 36)
            }
            if !m.words.isEmpty { DiscoverProse(text: m.words, lines: 4) }
            DiscoverAbilities(m: m)
            DiscoverRule()
            DiscoverFitView(state: state, m: m, block: model.fitBlock(m, ask: state.search.ask), whole: false, across: 5)
            if let why {
                VStack(alignment: .leading, spacing: 4) {
                    Text(why.title).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    DiscoverProse(text: why.text)
                }
            }
            WrapRow(spacing: 10) {
                Button("See details") { model.go(.model(m.id)) }.buttonStyle(ShellButtonStyle(height: 36, size: 13, padding: 16))
                Button(used == nil || used?.id == m.id ? "Compare" : "Compare with " + Discover.title(used?.id ?? "")) { model.compareWith(m) }.buttonStyle(ShellButtonStyle(height: 36, size: 13, padding: 16))
            }
        }
        .padding(.horizontal, 22).padding(.vertical, 21)
        .modelsCard()
    }
}
