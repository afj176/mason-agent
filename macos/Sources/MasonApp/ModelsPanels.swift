import SwiftUI
import MasonCore

// Files and Engine up front (docs/design/models-page.md): the Models page's four tabs with their news, and the two live
// panels under the card. What they say comes from MasonCore's ModelPanels; the state is ModelsPage. A download that moves
// changes its words and its bar: everything else here keeps the control it is.

extension AppModel {
    /// The downloads as the tabs and the disk notice count them.
    var downloadJobs: [DownloadJob] {
        var jobs = modelsPage.failed.map { DownloadJob(.attention, received: $0.received, total: $0.download.total) }
        if let download { jobs.append(DownloadJob(.running(fraction: download.fraction), received: download.received, total: download.total)) }
        return jobs + modelsPage.paused.map { DownloadJob(.paused, received: $0.received, total: $0.total) }
    }

    /// Where llama.cpp stands. There is no graphics problem to tell of on a Mac: its build for Apple silicon always has
    /// Metal, and an Intel Mac's has no graphics support (docs/design/model-fit.md, section 2).
    var engineFacts: EngineFacts {
        EngineFacts(installed: runtimePath != nil, build: modelsPage.runtimeBuild, current: runtimeStatus == .current,
                    update: modelsPage.ownRuntime ? nil : runtimeUpdate?.tag, work: modelsPage.engineWork)
    }

    /// The disk notice and the line under the Files panel, from what was read last.
    var diskSays: ModelPanels.Disk {
        ModelPanels.disk(free: modelsPage.disk.free, coming: modelsPage.disk.coming, models: modelsPage.rows.filter(\.runnable).map(\.bytes))
    }
}

// MARK: the tabs

/// "Models", its four tabs and this Mac's graphics.
struct ModelsTabs: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let place: ModelsPlace
    var showsGraphics = true

    var body: some View {
        HStack(spacing: 20) {
            Text(ModelsWords.title).font(Brand.display(22, weight: .bold)).foregroundStyle(Brand.ink).fixedSize().accessibilityAddTraits(.isHeader)
            HStack(spacing: 2) {
                tab(DiscoverWords.inUseTab, .card) { page.show(.card) }
                tab(DiscoverWords.tab, .discover) { model.openDiscover() }
                tab("Files", .files, ModelPanels.filesTab(model.downloadJobs)) { page.show(.files) }
                tab("Engine", .engine, model.engineFacts.news) { page.show(.engine) }
            }
            .padding(3)
            .background(Brand.surface, in: RoundedRectangle(cornerRadius: 8))
            .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(Brand.seam))
            .layoutPriority(1)
            if showsGraphics {
                // Left out when the tabs need the room.
                ViewThatFits(in: .horizontal) {
                    GraphicsLine(page: page, state: model.discover, place: place)
                    Color.clear.frame(width: 0, height: 0)
                }
                .frame(maxWidth: .infinity, alignment: .trailing)
            }
        }
    }

    func tab(_ name: String, _ at: ModelsPlace, _ news: ModelPanels.News = ModelPanels.News(), _ open: @escaping () -> Void) -> some View {
        let on = place == at, tone = news.warn ? Brand.caution : Brand.accent
        return Button(action: open) {
            HStack(spacing: 7) {
                Text(name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(on ? Brand.ink : Brand.muted)
                if news.dot { Circle().fill(tone).frame(width: 7, height: 7) }
                if !news.text.isEmpty { Text(news.text).font(.system(size: 12, weight: .semibold).monospacedDigit()).foregroundStyle(tone) }
            }
            .lineLimit(1)
            .padding(.horizontal, 15).frame(height: 30)
            .background(on ? Brand.background : Color.clear, in: RoundedRectangle(cornerRadius: 6))
            .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(on ? Brand.seam : Color.clear))
            .contentShape(RoundedRectangle(cornerRadius: 6))
        }
        .buttonStyle(.plain)
        .accessibilityLabel(news.text.isEmpty ? name : name + ", " + news.text)
        .accessibilityAddTraits(on ? .isSelected : [])
    }
}

extension AppModel {
    /// "M4 Max, 21.4 of 36 GB free", when the model on the card would get another answer with nothing else open; else nil.
    var cardFree: String? {
        let page = modelsPage
        var shown: ModelCard?
        if let pick = page.hubPick { shown = hubCard(pick) } else if let item = cardModel { shown = card(item) }
        guard let shown, shown.sizeView.aloneDiffers else { return nil }
        let stopping = [shown.path, server?.modelPath].compactMap { $0 }
        return page.memory.freeLine(page.graphics, stopping: stopping)
    }
}

/// What stands on the right of the tabs: this Mac's graphics and, when other apps change the answer, how much of the memory is
/// free (docs/design/model-pages.md, section 5). On Discover it opens what fits then.
struct GraphicsLine: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let place: ModelsPlace
    @State private var open = false

    var body: some View {
        if place == .discover, model.discoverDiffers { chip } else { line }
    }

    @ViewBuilder var line: some View {
        let freed = place == .card ? model.cardFree : nil
        let words = freed ?? DiscoverWords.graphics(page.graphics, page.memory)
        HStack(spacing: 8) {
            if !words.isEmpty {
                Image(systemName: "cpu").font(.system(size: 14)).accessibilityHidden(true)
                Text(words).font(.system(size: Size.ui)).lineLimit(1)
            }
        }
        .foregroundStyle(Brand.muted)
    }

    var chipWords: String {
        let stopping = [model.server?.modelPath].compactMap { $0 }
        guard model.discoverAlone, let room = model.discoverOpen else { return page.memory.freeLine(page.graphics, stopping: stopping) }
        return DiscoverWords.alone + ", " + room.freeOnly(stopping: stopping)
    }

    var chip: some View {
        let shape = RoundedRectangle(cornerRadius: 8), words = chipWords
        return Button { open = true } label: {
            HStack(spacing: 9) {
                if model.discoverAlone { AloneRing() } else { Image(systemName: "cpu").font(.system(size: 14)) }
                Text(words).font(.system(size: Size.ui).monospacedDigit()).lineLimit(1)
                Image(systemName: "chevron.down").font(.system(size: 9, weight: .semibold)).foregroundStyle(Brand.muted)
            }
            .foregroundStyle(Brand.ink)
            .padding(.horizontal, 12).frame(height: 34)
            .background(Brand.surface, in: shape)
            .overlay(shape.strokeBorder(open ? Brand.accent : Brand.seam))
            .contentShape(shape)
        }
        .buttonStyle(.plain)
        .help(DiscoverWords.showFits)
        .accessibilityLabel(words + ". " + DiscoverWords.showFits)
        .popover(isPresented: $open, arrowEdge: .bottom) {
            WhatFits(page: page, state: state) { open = false }.environmentObject(model)
        }
    }
}

/// "Show what fits": right now or with nothing else open, how many of the day's models fit in each, and what holds the memory.
struct WhatFits: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let close: () -> Void

    var body: some View {
        let memory = page.memory
        let used: Double = memory.physical > 0 ? Double(memory.systemOthers) / Double(memory.physical) : 0
        VStack(alignment: .leading, spacing: 12) {
            Text(DiscoverWords.showFits).font(Brand.display(16, weight: .bold)).foregroundStyle(Brand.ink).accessibilityAddTraits(.isHeader)
            VStack(spacing: 8) {
                choice(DiscoverWords.rightNow, memory, alone: false)
                choice(DiscoverWords.withAlone, model.discoverOpen ?? memory, alone: true)
            }
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 12) {
                    Text(memory.kind).foregroundStyle(Brand.ink)
                    Spacer(minLength: 0)
                    Text(memory.appsShare).foregroundStyle(Brand.muted)
                }
                SegmentBar(fraction: used, color: Brand.muted.opacity(0.6), height: 8)
            }
            .accessibilityElement(children: .combine)
            Text(DiscoverWords.aloneNote).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
        }
        .font(.system(size: Size.ui))
        .padding(.horizontal, 18).padding(.vertical, 17)
        .frame(width: 428)
    }

    func choice(_ title: String, _ room: CardMemory, alone: Bool) -> some View {
        let models = state.day?.models ?? [], on = model.discoverAlone == alone
        let fits = Discover.fitting(models.map { model.discoverHit($0, alone: alone).fit })
        let free = room.freeOnly(stopping: [model.server?.modelPath].compactMap { $0 }, kind: true)
        let count = "\(fits) of \(models.count)", unit = models.count == 1 ? "model fits" : "models fit"
        return Button { state.alone = alone; close() } label: {
            HStack(spacing: 12) {
                ChoiceMark(on: on)
                VStack(alignment: .leading, spacing: 1) {
                    Text(title).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink)
                    Text(free).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                }
                Spacer(minLength: 0)
                if !models.isEmpty {
                    VStack(alignment: .trailing, spacing: 0) {
                        Text(count).font(Brand.display(18, weight: .bold)).foregroundStyle(Brand.ink)
                        Text(unit).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                    }
                }
            }
            .padding(.horizontal, 13).padding(.vertical, 11)
            .discoverTile(chosen: on, fill: .clear, radius: 8)
        }
        .buttonStyle(.plain)
        .accessibilityLabel(models.isEmpty ? "\(title). \(free)" : "\(title). \(free). \(count) \(unit)")
        .accessibilityAddTraits(on ? .isSelected : [])
    }
}

extension View {
    /// Where the tabs stand on every page: a column up to 1116 wide, centred.
    func modelsHead() -> some View {
        frame(maxWidth: 1116, alignment: .leading).padding(.horizontal, 24).padding(.top, 22).padding(.bottom, 4)
    }

    /// ⌘[ on Files and Engine goes back to In use. The tabs are the visible control.
    func backToInUse(_ page: ModelsPage) -> some View {
        background {
            Button("Back to In use") { page.show(.card) }
                .keyboardShortcut("[", modifiers: .command)
                .buttonStyle(.plain).opacity(0).frame(width: 0, height: 0).accessibilityHidden(true)
        }
    }
}

/// What leads on the left and what follows on the right, or under it when there is no room beside it.
struct HeadRow: Layout {
    var spacing: CGFloat = 20
    var lineSpacing: CGFloat = 12

    private func sizes(_ width: CGFloat?, _ views: Subviews) -> (lead: CGSize, rest: CGSize, beside: Bool) {
        guard views.count == 2 else { return (.zero, .zero, true) }
        let lead = views[0].sizeThatFits(.unspecified), rest = views[1].sizeThatFits(.unspecified)
        guard let width else { return (lead, rest, true) }
        func held(_ size: CGSize) -> CGSize { CGSize(width: min(size.width, width), height: size.height) }
        return (held(lead), held(rest), lead.width + spacing + rest.width <= width)
    }
    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let (lead, rest, beside) = sizes(proposal.width, subviews)
        return CGSize(width: proposal.width ?? lead.width + spacing + rest.width,
                      height: beside ? max(lead.height, rest.height) : lead.height + lineSpacing + rest.height)
    }
    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        guard subviews.count == 2 else { return }
        let (lead, rest, beside) = sizes(bounds.width, subviews)
        let line = beside ? bounds.height : lead.height
        subviews[0].place(at: CGPoint(x: bounds.minX, y: bounds.minY + (line - lead.height) / 2), proposal: ProposedViewSize(lead))
        let under = CGPoint(x: bounds.minX, y: bounds.minY + lead.height + lineSpacing)
        subviews[1].place(at: beside ? CGPoint(x: bounds.maxX - rest.width, y: bounds.minY + (line - rest.height) / 2) : under, proposal: ProposedViewSize(rest))
    }
}

// MARK: what a panel is made of

/// A panel: its head, what is in it, and a last line that stays at the bottom when the panel beside it is taller.
struct LivePanel<Right: View, Content: View, Foot: View>: View {
    let icon: String
    let title: String
    let line: String
    @ViewBuilder let right: () -> Right
    @ViewBuilder let content: () -> Content
    @ViewBuilder let foot: () -> Foot

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 13) {
                Image(systemName: icon).font(.system(size: 16)).frame(width: 18).foregroundStyle(Brand.ink).accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 1) {
                    Text(title).font(Brand.display(15, weight: .bold)).foregroundStyle(Brand.ink).accessibilityAddTraits(.isHeader)
                    Text(line).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                }
                Spacer(minLength: 8)
                right()
            }
            .frame(minHeight: 36)
            content()
            Spacer(minLength: 0)
            VStack(spacing: 12) {
                Rectangle().fill(Brand.seam).frame(height: 1)
                HStack(spacing: 12) { foot() }
            }
        }
        .padding(.horizontal, 18).padding(.top, 16).padding(.bottom, 14)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .modelsCard()
    }
}

/// A notice: amber for a problem, the accent for something new.
struct PanelNotice<Under: View, Action: View>: View {
    let title: String
    let warn: Bool
    var large = false
    @ViewBuilder let under: () -> Under
    @ViewBuilder let action: () -> Action

    var body: some View {
        let tone = warn ? Brand.caution : Brand.accent, shape = RoundedRectangle(cornerRadius: large ? 12 : 8)
        HStack(spacing: 12) {
            if warn { Image(systemName: "exclamationmark.triangle").font(.system(size: 14)).foregroundStyle(tone).accessibilityHidden(true) }
            VStack(alignment: .leading, spacing: large ? 4 : 2) {
                Text(title).font(large ? Brand.display(15, weight: .bold) : .system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink)
                    .fixedSize(horizontal: false, vertical: true)
                under().font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            action()
        }
        .padding(.horizontal, large ? 24 : 12).padding(.vertical, large ? 18 : 10)
        .background(tone.opacity(0.09), in: shape)
        .overlay(shape.strokeBorder(tone.opacity(0.45)))
    }
}

/// A name and what is said of it, with a link when something can be done.
struct PanelFact: View {
    let name: String
    let says: String
    var link: String?
    var open: () -> Void = {}

    var body: some View {
        HStack(spacing: 12) {
            Text(name).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).lineLimit(1).fixedSize()
            Spacer(minLength: 0)
            Text(says).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle).help(says)
            if let link { Button(link, action: open).buttonStyle(LinkButtonStyle()).fixedSize().accessibilityLabel(link + ". " + name) }
        }
        .frame(height: 30)
    }
}

/// "● Working".
struct PanelState: View {
    let text: String
    let color: Color
    var body: some View {
        HStack(spacing: 7) {
            Circle().fill(color).frame(width: 7, height: 7)
            Text(text).font(.system(size: 12)).foregroundStyle(color)
        }
        .fixedSize()
        .accessibilityElement(children: .combine)
    }
}

// MARK: Files

struct ModelFilesPanel: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    /// The file on the card.
    let card: String?
    let choose: (String) -> Void

    var body: some View {
        let disk = model.diskSays, looked = page.lastScan != nil
        LivePanel(icon: "folder", title: "Files", line: LibraryFolder.headline(page.folders, looked: looked)) {
            Button { model.chooseFolder("add") } label: { Label("Add folder", systemImage: "plus") }
                .buttonStyle(ShellButtonStyle(size: 13, padding: 12))
        } content: {
            PanelDownload(page: page)
            if disk.low {
                PanelNotice(title: disk.title, warn: true) { Text(disk.text) } action: {
                    Button("Free up space") { page.show(.files) }.buttonStyle(ShellButtonStyle())
                }
            } else if looked, (page.folders.first?.count ?? 0) == 0 {
                HStack(spacing: 14) {
                    Text("Get one that fits this computer, or add a folder you already have.").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                        .fixedSize(horizontal: false, vertical: true).frame(maxWidth: .infinity, alignment: .leading)
                    Button("Find a model") { model.openDiscover() }.buttonStyle(ShellButtonStyle(primary: true, height: 30, size: 13, padding: 14))
                }
            } else {
                let others = ModelPanels.others(page.rows, card: card)
                if !others.isEmpty {
                    VStack(spacing: 4) {
                        ForEach(others) { row in PanelModel(row: row) { choose(row.path) } }
                    }
                }
            }
        } foot: {
            Text(disk.foot).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
            Spacer(minLength: 0)
            Button("All files and folders") { page.show(.files) }.buttonStyle(LinkButtonStyle(size: 13)).fixedSize()
        }
    }
}

/// A model that runs here and isn't on the card. Choose only puts it there.
struct PanelModel: View {
    let row: ModelRow
    let choose: () -> Void

    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 1) {
                Text(row.name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                    .help([row.name, row.quant].filter { !$0.isEmpty }.joined(separator: " "))
                HStack(spacing: 6) {
                    Circle().fill(row.fit.color).frame(width: 6, height: 6)
                    Text(row.fit.text).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            Text(row.size).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize()
            Button("Choose", action: choose).buttonStyle(ShellButtonStyle(height: 26)).accessibilityLabel("Choose \(row.name) \(row.quant)")
        }
        .frame(height: 40)
    }
}

/// The first unfinished download: one that stopped, then the one that moves, then a paused one.
struct PanelDownload: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        let more = page.failed.count + (model.download == nil ? 0 : 1) + page.paused.count - 1
        if let failed = page.failed.first {
            row(failed.download.repository.id, DownloadsWords.stopped, share(failed.received, failed.download.total), Brand.caution, why: failed.problem, more) {
                Button(DownloadsWords.retry) { model.retryDownload(failed) }.buttonStyle(ShellButtonStyle(height: 26)).disabled(model.download != nil)
            }
        } else if let download = model.download, let running = page.running {
            row(running.repository.id, download.brief, download.fraction, Brand.accent, note: download.note, more) { EmptyView() }
        } else if let paused = page.paused.first {
            row(paused.download.repository, PartialDownloads.pausedLine(received: paused.received, total: paused.total), paused.fraction, Brand.muted, more) {
                Button(ModelsWords.resume) { model.resumeDownload(paused) }.buttonStyle(ShellButtonStyle(height: 26)).disabled(model.download != nil)
            }
        }
    }

    func share(_ received: Int64, _ total: Int64) -> Double { total > 0 ? Double(received) / Double(total) : 0 }

    /// `why` says why it stopped; `note` why nothing arrives while Mason tries again.
    func row<Action: View>(_ repository: String, _ line: String, _ fraction: Double, _ color: Color, why: String? = nil, note: String? = nil, _ more: Int,
                           @ViewBuilder _ action: () -> Action) -> some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 7) {
                PanelProgress(title: ModelPicks.name(repository), line: line, fraction: fraction, color: color, lineColor: why == nil ? Brand.muted : color)
                if let why { Text(why).font(.system(size: 12)).foregroundStyle(color).lineLimit(3).fixedSize(horizontal: false, vertical: true).help(why) }
                if let note { Text(note).font(.system(size: 12).monospacedDigit()).foregroundStyle(Brand.muted).lineLimit(3).fixedSize(horizontal: false, vertical: true) }
                if more > 0 { Text("and \(more) more").font(.system(size: 12)).foregroundStyle(Brand.muted) }
            }
            action()
        }
    }
}

/// What is under way, how far it is, and its bar.
struct PanelProgress: View {
    let title: String
    let line: String
    let fraction: Double
    var color: Color = Brand.accent
    var lineColor: Color = Brand.muted

    var body: some View {
        VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 12) {
                Text(title).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Text(line).font(.system(size: 12).monospacedDigit()).foregroundStyle(lineColor).lineLimit(1).fixedSize()
            }
            SegmentBar(fraction: fraction, color: color)
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(line.isEmpty ? title : title + ", " + line)
        .accessibilityValue("\(Int(min(1, max(0, fraction)) * 100))%")
    }
}

// MARK: Engine

/// An engine install that is under way, on the panel and on the Engine page.
struct EngineProgress: View {
    let work: EngineWork
    let installed: Bool
    var body: some View { PanelProgress(title: work.title, line: installed ? EngineWork.modelsKeepWorking : "", fraction: work.fraction ?? 0) }
}

struct ModelEnginePanel: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        let engine = model.engineFacts
        LivePanel(icon: "cpu", title: "Engine", line: "What runs your models") {
            switch engine.state {
            case .installing: Button(ModelsWords.cancel) { model.cancelModelWork() }.buttonStyle(ShellButtonStyle()).accessibilityLabel("Cancel the llama.cpp install")
            case .slow: PanelState(text: "Slow", color: Brand.caution)
            case .working: PanelState(text: "Working", color: Brand.success)
            case .none: EmptyView()
            }
        } content: {
            notice(engine)
            VStack(spacing: 0) {
                if let row = engine.row { PanelFact(name: "llama.cpp", says: row) }
                PanelFact(name: "Graphics", says: EngineWords.graphics(page.graphics, processor: page.memory.processor, engine: engine))
                PanelFact(name: "Transformers", says: !page.pythonRead ? "Checking…" : page.python == nil ? "Not set up" : "Ready",
                          link: page.pythonRead && page.python == nil ? "Set up" : nil) { page.show(.engine) }
                servers
            }
        } foot: {
            // Nothing is checked for an engine the person chose.
            Text(model.runtimeStatus == .unknown ? "" : EngineWords.checked(page.engineChecked)).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
            Spacer(minLength: 0)
            Button("Engines, connections and log") { page.show(.engine) }.buttonStyle(LinkButtonStyle(size: 13)).fixedSize()
        }
        // Once, when the panel is first shown; only this Mac is asked.
        .onAppear { if !page.connectionsRead, !page.connectionsBusy { model.readConnections(onlyHere: true) } }
    }

    var servers: some View {
        let names = ConnectionRow.names(page.connections), looking = page.connectionsBusy || !page.connectionsRead
        return PanelFact(name: "Other servers on this Mac", says: !names.isEmpty ? names : looking ? "Looking…" : "None found",
                         link: names.isEmpty && !looking ? "Look again" : nil) { model.readConnections(onlyHere: true) }
    }

    @ViewBuilder func notice(_ engine: EngineFacts) -> some View {
        switch engine.notice {
        case .problem(let problem)?:
            PanelNotice(title: problem.short.title, warn: true) { Text(problem.short.text) } action: {
                Button(problem.short.button) { page.show(.engine) }.buttonStyle(ShellButtonStyle(primary: true))
            }
        case .work(let work)?:
            EngineProgress(work: work, installed: engine.installed)
        case .setUp?:
            PanelNotice(title: EngineWords.notSetUp, warn: false) { Text(EngineWords.runs) } action: {
                Button("Set up") { model.installRuntime() }.buttonStyle(ShellButtonStyle(primary: true)).disabled(model.modelBusy != nil)
            }
        case .update?:
            if let release = model.runtimeUpdate {
                PanelNotice(title: RuntimeCheck.title(release), warn: false) {
                    HStack(spacing: 10) {
                        if let build = engine.build { Text(RuntimeCheck.detail(current: build)).lineLimit(1) }
                        Button(RuntimeCheck.releaseNotes) { NSWorkspace.shared.open(release.page) }.buttonStyle(LinkButtonStyle()).fixedSize()
                    }
                } action: {
                    Button(ModelPanels.update) { model.installRuntime() }.buttonStyle(ShellButtonStyle(primary: true)).disabled(model.modelBusy != nil)
                        .accessibilityLabel(RuntimeCheck.updateButton)
                }
            }
        case nil: EmptyView()
        }
    }
}
