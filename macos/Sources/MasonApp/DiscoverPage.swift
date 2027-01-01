import SwiftUI
import MasonCore

// Discover on the Models page (docs/design/discover.md, sections 6 and 7): the page of the day and the search. A model
// and what was made from it are in DiscoverModelPage.swift; the state is DiscoverState.

struct DiscoverRoot: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState

    var body: some View {
        GeometryReader { space in
            let width = min(1116, max(0, space.size.width - 48))
            VStack(spacing: 0) {
                head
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

    @ViewBuilder var head: some View {
        if state.trail.onPage {
            VStack(alignment: .leading, spacing: 18) {
                ModelsTabs(page: page, place: .discover)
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
        case .model(let id): DiscoverModelPage(page: page, state: state, id: id, room: DiscoverRoom(width), narrow: width < 600 || (900..<1094).contains(width))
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
            // While there is something in it: that Hugging Face is being asked, and a way to clear it.
            if state.searching { ProgressView().controlSize(.small).accessibilityHidden(true) }
            if !state.search.text.isEmpty {
                Button { model.searchTyped(""); typing = true } label: {
                    Image(systemName: "xmark").font(.system(size: 11, weight: .semibold)).foregroundStyle(Brand.muted).frame(width: 28, height: 28).contentShape(Rectangle())
                }
                .buttonStyle(.plain).padding(.trailing, -6).help(DiscoverWords.clear + " (Esc)").accessibilityLabel(DiscoverWords.clear)
            } else if !typing {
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
            AloneBanner(page: page, state: state, room: room)
            if let day = state.day {
                if !state.problem.isEmpty {
                    HStack(spacing: 12) {
                        Text(DiscoverWords.from(day.at, why: state.problem)).font(.system(size: 12)).foregroundStyle(Brand.caution)
                        Button("Try again") { model.readDay(again: true) }.buttonStyle(LinkButtonStyle())
                    }
                }
                sections(day)
            } else if let coming = state.arriving, !coming.models.isEmpty {
                arriving(coming)
            } else if !state.problem.isEmpty, !state.reading { nothing } else { DiscoverWaiting(state: state, room: room) }
        }
    }

    /// The first list of the day while it is read: the models that are there, and quiet cards for those that aren't yet.
    @ViewBuilder func arriving(_ coming: DiscoverState.Arriving) -> some View {
        let day = DiscoverDay(at: Date(), models: coming.models), all = coming.models.map { model.discoverHit($0) }
        let titles = Discover.titles(all.map(\.id)), spotlight = Discover.spotlight(all), trending = Discover.trending(all, most: 4)
        let read = coming.models.count, total = coming.total
        ReadingLine(text: DiscoverWords.arriving(read, total), fraction: total > 0 ? Double(read) / Double(total) : 0)
        if spotlight.isEmpty { QuietSpotlight() }
        else { SpotlightCard(page: page, state: state, shown: spotlight, all: all, day: day, titles: titles, room: room) }
        TrendRow(state: state, note: DiscoverWords.trendingNote, hits: trending, quiet: max(0, min(4, total) - trending.count), titles: titles, room: room) { EmptyView() }
    }

    var nothing: some View {
        VStack(alignment: .leading, spacing: 10) {
            DiscoverTitle(text: state.problem)
            DiscoverProse(text: DiscoverWords.noDay, color: Brand.muted)
            HStack(spacing: 8) {
                Button("Try again") { model.readDay(again: true) }.buttonStyle(ShellButtonStyle(primary: true, height: 34, size: 13, padding: 16))
                Button("Files") { page.show(.files) }.buttonStyle(ShellButtonStyle(height: 34, size: 13, padding: 16))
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
            TrendRow(state: state, note: DiscoverWords.trendingNote, hits: trending, titles: titles, room: room) {
                Button("See all") { model.showAllTrending() }.buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold).accessibilityLabel("See all trending models")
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

/// What everything here is about while Discover shows nothing else open, and the way back.
struct AloneBanner: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let room: DiscoverRoom

    var body: some View {
        if model.discoverAlone {
            HStack(spacing: 9) {
                AloneRing()
                Text(DiscoverWords.showingAlone).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).layoutPriority(1)
                if room > .one { Text(DiscoverWords.appsNow(page.memory)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted) }
                Spacer(minLength: 0)
                Button(DiscoverWords.showNow) { state.alone = false }.buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold).fixedSize()
            }
            .lineLimit(1)
        }
    }
}

/// That the day's list is being read, and how far it is.
struct ReadingLine: View {
    let text: String
    let fraction: Double

    var body: some View {
        HStack(spacing: 13) {
            ProgressView().controlSize(.small)
            Text(text).font(.system(size: Size.ui).monospacedDigit()).foregroundStyle(Brand.muted).fixedSize()
            SegmentBar(fraction: fraction, color: Brand.accent, height: 4)
        }
        .accessibilityElement(children: .combine).accessibilityAddTraits(.updatesFrequently)
    }
}

/// The page's shape until the first model is there.
struct DiscoverWaiting: View {
    @ObservedObject var state: DiscoverState
    let room: DiscoverRoom

    var body: some View {
        VStack(alignment: .leading, spacing: 22) {
            ReadingLine(text: DiscoverWords.readingList, fraction: 0)
            QuietSpotlight()
            TrendRow(state: state, note: DiscoverWords.trendingNote, hits: [], quiet: 4, titles: [:], room: room) { EmptyView() }
        }
    }
}

struct QuietSpotlight: View {
    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            QuietBar(width: 170)
            HStack(spacing: 15) {
                QuietBar(width: 52, height: 52, radius: 10)
                VStack(alignment: .leading, spacing: 10) { QuietBar(width: 280, height: 24, radius: 7); QuietBar(width: 160) }
            }
            VStack(alignment: .leading, spacing: 9) { QuietBar(width: 520); QuietBar(width: 420) }
            QuietBar(width: 240)
            HStack(spacing: 10) { QuietBar(width: 134, height: 36); QuietBar(width: 104, height: 36) }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 28).padding(.vertical, 26)
        .modelsCard()
        .accessibilityHidden(true)
    }
}

/// The place of a model that isn't there yet.
struct QuietCard: View {
    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 11) {
                QuietBar(width: 38, height: 38, radius: 8)
                VStack(alignment: .leading, spacing: 8) { QuietBar(width: 110); QuietBar(width: 74, height: 10, radius: 5) }
                Spacer(minLength: 0)
            }
            VStack(alignment: .leading, spacing: 8) { QuietBar(); QuietBar(); QuietBar(width: 140) }
            VStack(alignment: .leading, spacing: 12) { QuietBar(width: 86); QuietBar(width: 130, height: 10, radius: 5) }
        }
        .padding(.horizontal, 16).padding(.vertical, 16)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .modelsCard()
        .accessibilityHidden(true)
    }
}

/// "Trending this week" with its cards, and quiet ones in the places of models that aren't there yet.
struct TrendRow<Beside: View>: View {
    @ObservedObject var state: DiscoverState
    let note: String
    let hits: [DiscoverHit]
    var quiet = 0
    let titles: [String: String]
    let room: DiscoverRoom
    @ViewBuilder let beside: () -> Beside

    struct Place: Identifiable { let id: String; let hit: DiscoverHit? }
    var places: [Place] {
        let there = hits.map { Place(id: $0.id, hit: $0) }
        return there + (0..<quiet).map { Place(id: "quiet \($0)", hit: nil) }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .firstTextBaseline, spacing: 12) {
                DiscoverTitle(text: DiscoverWords.trending)
                if room > .one { Text(note).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1) }
                Spacer(minLength: 0)
                beside()
            }
            EvenRows(items: places, across: room == .full ? 4 : room == .some ? 2 : 1) { place in
                if let hit = place.hit { TrendCard(state: state, hit: hit, name: titles[hit.id] ?? hit.id) } else { QuietCard() }
            }
        }
    }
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

    /// The order may change while the list is read, so the spotlight stays on its model.
    var at: Int { shown.firstIndex { $0.id == state.spotlight } ?? 0 }
    var wide: Bool { room == .full }

    var body: some View {
        card.onChange(of: shown[at].id, initial: true) { _, id in if state.spotlight != id { state.spotlight = id } }
    }

    @ViewBuilder var card: some View {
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
                if hit.fit.checking {
                    HStack(spacing: 10) {
                        ProgressView().controlSize(.small)
                        Text(DiscoverWords.checkingHere).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                    }
                    .accessibilityElement(children: .combine)
                } else { DiscoverHitLine(hit: hit, size: Size.ui, build: true) }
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
            }
        }
    }

    @ViewBuilder var dots: some View {
        if shown.count > 1 {
            HStack(spacing: 3) {
                ForEach(Array(shown.enumerated()), id: \.element.id) { index, hit in
                    Button { state.spotlight = hit.id } label: {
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
                DiscoverHitLine(hit: hit)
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
                if room > .one { Text(hit.fit.checking ? hit.fit.word.text : hit.fit.room.map { ContextSizes.label($0) + " context" } ?? "").font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 90, alignment: .trailing) }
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

    /// Hugging Face was asked and didn't answer.
    var failed: Bool { !state.searching && !state.search.problem.isEmpty }
    var chips: [Discover.Chip] { Discover.chips(state.search.ask, makerName: state.reader.makerName(state.search.ask.maker)) }

    var body: some View {
        let hits = model.searchHits(), all = hits.all
        let titles = Discover.titles(all.map(\.id)), chosen = all.first { $0.id == state.search.chosen } ?? all.first
        VStack(alignment: .leading, spacing: 20) {
            HStack(alignment: .top, spacing: 12) {
                asked
                Spacer(minLength: 0)
                DiscoverSortMenu(state: state, label: room > .one)
            }
            AloneBanner(page: page, state: state, room: room)
            if hits.isEmpty, !state.searching, !failed {
                nothing
            } else if room == .full, let chosen {
                HStack(alignment: .top, spacing: 20) {
                    list(hits, titles, chosen: chosen.id, preview: true).frame(maxWidth: .infinity)
                    DiscoverPreview(page: page, state: state, hit: chosen, name: titles[chosen.id] ?? chosen.id).frame(width: 500)
                }
            } else { list(hits, titles, chosen: state.moved ? chosen?.id : nil, preview: false) }
        }
    }

    /// What Mason read in the box, each a chip that can be removed.
    var asked: some View {
        WrapRow {
            ForEach(chips) { chip in
                RoundChip(on: true, name: "Remove " + chip.label, action: { model.removeChip(chip) }) {
                    HStack(spacing: 8) { Text(chip.label); ChipCross() }
                }
            }
        }
    }

    /// What matches on the day's list, then Hugging Face's answer under it, so nothing above moves, then what comes close.
    func list(_ hits: DiscoverFound, _ titles: [String: String], chosen: String?, preview: Bool) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            if !hits.today.isEmpty {
                group(DiscoverWords.today, first: true, count: hits.today.count)
                ForEach(hits.today) { hit in row(hit, titles, chosen, preview) }
            }
            more(hits, titles, chosen, preview)
            if !hits.close.isEmpty, !state.searching {
                let alone = hits.today.isEmpty && hits.more.isEmpty && !failed
                if alone { DiscoverProse(text: DiscoverWords.onlyClose, color: Brand.muted).padding(.horizontal, 14).padding(.vertical, 6) }
                group(DiscoverWords.close, first: false)
                ForEach(hits.close) { hit in row(hit, titles, chosen, preview) }
            }
        }
    }
    @ViewBuilder func more(_ hits: DiscoverFound, _ titles: [String: String], _ chosen: String?, _ preview: Bool) -> some View {
        let first = hits.today.isEmpty
        if state.searching {
            group(DiscoverWords.more, first: first, searching: true)
            ForEach([147, 120, 164] as [CGFloat], id: \.self) { name in quiet(name) }
        } else if failed {
            group(DiscoverWords.more, first: first)
            DiscoverNotice(title: problem, text: beyond(first), fill: Brand.surface) {
                TryAgainButton(spoken: "Search Hugging Face again") { model.askHub() }
            }
        } else if !hits.more.isEmpty {
            group(DiscoverWords.more, first: first, count: hits.more.count)
            ForEach(hits.more) { hit in row(hit, titles, chosen, preview) }
        }
    }
    /// What went wrong, as a title.
    var problem: String { state.search.problem.hasSuffix(".") ? String(state.search.problem.dropLast()) : state.search.problem }
    func beyond(_ nothingToday: Bool) -> String {
        if nothingToday { return DiscoverWords.noFurther }
        return DiscoverWords.named(state.search.ask).isEmpty ? DiscoverWords.moreThanToday : DiscoverWords.mayBeMore
    }

    func group(_ name: String, first: Bool, count: Int? = nil, searching: Bool = false) -> some View {
        HStack(spacing: 10) {
            Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
            if let count { Text(DiscoverWords.models(count)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted) }
            if searching {
                HStack(spacing: 9) { ProgressView().controlSize(.mini); Text(DiscoverWords.searching).font(.system(size: Size.ui)).foregroundStyle(Brand.muted) }
            }
        }
        .padding(.leading, 14).padding(.top, first ? 0 : 20).padding(.bottom, 6)
        .accessibilityElement(children: .combine).accessibilityAddTraits([.isHeader, .updatesFrequently])
    }
    func quiet(_ name: CGFloat) -> some View {
        HStack(alignment: .top, spacing: 13) {
            QuietBar(width: 40, height: 40, radius: 8)
            VStack(alignment: .leading, spacing: 9) { QuietBar(width: name); QuietBar(width: 360, height: 11, radius: 5); QuietBar(width: 120, height: 10, radius: 5) }
                .frame(maxWidth: .infinity, alignment: .leading)
            QuietBar(width: 64)
        }
        .padding(.horizontal, 14).padding(.vertical, 12)
        .accessibilityHidden(true)
    }

    /// With the preview beside the list a click chooses, and a click on the chosen one opens it.
    func row(_ hit: DiscoverHit, _ titles: [String: String], _ chosen: String?, _ preview: Bool) -> some View {
        DiscoverResultRow(state: state, hit: hit, name: titles[hit.id] ?? hit.id, chosen: hit.id == chosen) {
            if preview, hit.id != chosen { state.search.chosen = hit.id } else { model.go(.model(hit.id)) }
        }
    }

    /// Only said after an answer, with ways on.
    @ViewBuilder var nothing: some View {
        let words = DiscoverWords.nothing(state.search.ask)
        let layout = room == .one ? AnyLayout(VStackLayout(alignment: .leading, spacing: 16)) : AnyLayout(HStackLayout(spacing: 28))
        layout {
            if room > .one { PoseImage(pose: .readingFiles, height: 148, meaning: "looking for it") }
            VStack(alignment: .leading, spacing: 8) {
                DiscoverTitle(text: words.title, size: 20)
                DiscoverProse(text: words.text, color: Brand.muted)
                WrapRow(spacing: 10) { waysOn }.padding(.top, 6)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.horizontal, 28).padding(.vertical, 26)
        .modelsCard()
        if let day = state.day {
            let trending = Discover.trending(model.dayHits(), most: 4)
            if !trending.isEmpty {
                TrendRow(state: state, note: DiscoverWords.whileHere, hits: trending, titles: Discover.titles(day.models.map(\.id)), room: room) { EmptyView() }
            }
        }
    }
    @ViewBuilder var waysOn: some View {
        let chips = self.chips, style = ShellButtonStyle(height: 32, size: 13, padding: 14)
        Button(DiscoverWords.clear) { model.clearSearch() }.buttonStyle(style)
        if !state.search.ask.name.isEmpty, let chip = chips.first {
            if chips.count == 1 { Button(DiscoverWords.without(chip.label)) { model.removeChip(chip) }.buttonStyle(style) }
            else { Button(DiscoverWords.withoutFilters) { model.searchNameOnly() }.buttonStyle(style) }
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
                    if hit.miss.isEmpty { DiscoverHitLine(hit: hit).fixedSize() }
                    else { DiscoverFitLine(text: fit, tone: .caution).frame(maxWidth: 210, alignment: .trailing) }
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

    var body: some View {
        let m = model.discoverHere().withFiles(hit.model), fit = model.pickedFit(m, ask: state.search.ask)
        let coming = model.isComing(m, fit), about = DiscoverWords.about(m, maker: state.reader.makerName(m.maker), now: nil, licence: true)
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 13) {
                MakerLogo(state: state, maker: m.maker, size: 46)
                VStack(alignment: .leading, spacing: 2) {
                    DiscoverTitle(text: name, size: 20)
                    Text(about).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1)
                }
                Spacer(minLength: 0)
            }
            DiscoverAbilities(m: m)
            DiscoverRule()
            fits(m, fit)
            if coming { DiscoverGetPart(page: page, m: m, fit: fit) }
            if !hit.miss.isEmpty {
                VStack(alignment: .leading, spacing: 4) {
                    Text(DiscoverWords.whyClose).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    DiscoverProse(text: hit.miss + ".")
                }
            }
            WrapRow(spacing: 10) {
                if !m.unread, fit.build != nil, !coming { DiscoverGetPart(page: page, m: m, fit: fit, height: 36, wide: false) }
                Button("See details") { model.go(.model(m.id)) }.buttonStyle(ShellButtonStyle(height: 36, size: 13, padding: 16))
            }
        }
        .padding(.horizontal, 24).padding(.vertical, 20)
        .modelsCard()
        // The builds of the model that stands here for a moment: typing goes past many.
        .task(id: m.id) { await model.learnPreview(m) }
    }

    /// How it does here and the builds to choose from, or that they are being read, or couldn't be.
    @ViewBuilder func fits(_ m: DiscoverModel, _ fit: DiscoverFit) -> some View {
        if m.unread {
            if model.readingModel(m.id) { BuildsReading(slow: model.readingSlowly(m.id), height: 34).padding(.horizontal, -12) }
            else { BuildsUnread { model.readModel(m.id) } }
        } else if let chosen = fit.build {
            let list = model.builds(m, chosen: chosen, all: false, narrow: true)
            DiscoverFitView(block: model.fitBlock(m, ask: state.search.ask), memory: page.memory, alone: model.discoverAlone, whole: false)
            VStack(alignment: .leading, spacing: 8) {
                HStack(alignment: .firstTextBaseline, spacing: 12) {
                    Text(DiscoverWords.choose).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).accessibilityAddTraits(.isHeader)
                    Spacer(minLength: 0)
                    if list.count > 1 {
                        Button(DiscoverWords.allBuilds(list.count)) { state.allBuilds.insert(m.id); model.go(.model(m.id)) }
                            .buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold)
                    }
                }
                BuildList(list: list, height: 34, narrow: true) { state.picked[m.id] = $0.file }.padding(.horizontal, -12)
            }
        } else {
            VStack(alignment: .leading, spacing: 4) {
                DiscoverTitle(text: DiscoverWords.noBuild)
                DiscoverProse(text: DiscoverWords.noBuildNote, color: Brand.muted)
            }
        }
    }
}
