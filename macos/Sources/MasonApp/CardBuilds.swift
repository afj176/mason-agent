import SwiftUI
import MasonCore

// Choosing another build on the card (docs/design/model-pages.md, section 1): the button under the model's name, how many of
// its builds are here, and the list that opens. The list is Discover's own (DiscoverBuildList.swift), and what is known of a
// model's repository is what Discover read, so the two always say the same.

/// The builds of the model on the card.
struct CardBuilds {
    /// The model as Discover read it; nil when only what is on this Mac is known.
    var family: DiscoverModel?
    /// The same with every build that is on this Mac.
    var model: DiscoverModel
    /// The model's name as the card has it.
    var name: String
    /// The repository the file came from, when that is known.
    var repository: String?
    /// The build on the card.
    var chosen: HubBuild?
    /// "Q4_K_M" and "17.2 GB".
    var build: String
    var size: String
    /// "2 of 10 builds are on this computer"; empty when there is nothing to say.
    var here: String
}

extension AppModel {
    func cardBuilds(_ item: LocalModel) -> CardBuilds {
        let family = Discover.family(item, among: discoverKnown), files = Discover.siblings(item, family: family, files: localModels)
        let m = Discover.withFiles(family ?? DiscoverModel(item.displayName), files), all = Discover.runnable(m.build)
        let chosen = all.first { localFile(for: $0)?.path == item.path }
        return CardBuilds(family: family, model: m, name: item.displayName, repository: item.repository, chosen: chosen, build: Discover.buildName(item),
                          size: ModelsWords.gb(item.onDisk), here: buildsHere(all, whole: family != nil))
    }
    func cardBuilds(_ pick: HubPick) -> CardBuilds {
        let family = hubFamily(pick), m = Discover.withFiles(family, localModels.filter { Discover.isFile(family, $0) }), all = Discover.runnable(m.build)
        return CardBuilds(family: family, model: m, name: pick.row.name, repository: pick.repository.id, chosen: all.first { $0.file == pick.build.file },
                          build: Discover.buildName(pick.build), size: ModelsWords.gb(family.bytes(pick.build)), here: buildsHere(all, whole: true))
    }
    private func buildsHere(_ all: [HubBuild], whole: Bool) -> String {
        ModelCard.buildsHere(all.filter { localFile(for: $0) != nil }.count, whole ? all.count : nil)
    }

    /// Asks Hugging Face for the builds, or how each of them does here when they are known.
    func readBuilds(_ builds: CardBuilds) async {
        if let family = builds.family { await learnShapes([family], most: 1, every: true) }
        else if let repository = builds.repository { readModel(repository) }
    }

    /// Puts a build on the card: its file, or what Hugging Face has of it. Nothing that runs is stopped, nothing is loaded.
    func pickBuild(_ build: HubBuild, of builds: CardBuilds) {
        if let here = localFile(for: build), memoryProfiles[here.path] != nil { modelsPage.select(here.path); return }
        guard let repository = builds.family?.build, !repository.id.isEmpty else { return }
        var row = HubRow(repository, graphics: graphicsBytes, memory: memoryBytes)
        row.build = build
        modelsPage.open(HubPick(row: row, build: build))
    }

    /// The model's page in Discover with this build chosen, or a search for its name while Discover doesn't know it.
    func seeInDiscover(_ builds: CardBuilds) {
        guard let family = builds.family else { openDiscover(search: builds.name.replacingOccurrences(of: "-", with: " ")); return }
        // The page has the builds that were in the list here.
        if let known = discoverModel(family.id), known.build?.id != family.build?.id {
            discover.opened[family.id.lowercased()] = family
            discover.fits = [:]
        }
        discover.picked[family.id] = builds.chosen?.file
        openDiscover(.model(family.id))
    }
}

/// "Build Q4_K_M 17.2 GB ⌄", which opens the builds, and how many of them are here.
struct CardBuildPart: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let builds: CardBuilds
    @State private var open = false

    var body: some View {
        HStack(spacing: 14) {
            button
            if !builds.here.isEmpty { Text(builds.here).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).lineLimit(1) }
        }
        .padding(.leading, -10)
    }

    var button: some View {
        let shape = RoundedRectangle(cornerRadius: 8)
        return Button { open = true } label: {
            HStack(spacing: 10) {
                Text("Build").foregroundStyle(Brand.muted)
                Text(builds.build).font(.system(size: Size.ui, weight: .semibold, design: .monospaced)).foregroundStyle(Brand.ink)
                Text(builds.size).foregroundStyle(Brand.ink).monospacedDigit()
                Image(systemName: "chevron.down").font(.system(size: 10, weight: .semibold)).foregroundStyle(Brand.muted)
            }
            .font(.system(size: Size.ui)).lineLimit(1).fixedSize()
            .padding(.horizontal, 12).frame(height: 32)
            .background(Brand.selected, in: shape)
            .overlay(shape.strokeBorder(open ? Brand.accent : Brand.seam))
            .contentShape(shape)
        }
        .buttonStyle(.plain)
        .help("Choose another build of this model")
        .accessibilityLabel(DiscoverWords.choose + ". \(builds.build), \(builds.size)")
        .popover(isPresented: $open, arrowEdge: .bottom) {
            CardBuildList(page: page, state: state, builds: builds) { open = false }.environmentObject(model)
        }
    }
}

/// Every build of the model with what fits now. While Hugging Face is read, the ones that are here can be picked already.
struct CardBuildList: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @ObservedObject var state: DiscoverState
    let builds: CardBuilds
    let close: () -> Void
    /// Hugging Face was asked, so that there is no list means that it didn't give one.
    @State private var asked = false

    var body: some View {
        let list = model.builds(builds.model, chosen: builds.chosen, all: true, onlyNow: true)
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .firstTextBaseline, spacing: 12) {
                Text(DiscoverWords.choose).font(Brand.display(15, weight: .bold)).foregroundStyle(Brand.ink).accessibilityAddTraits(.isHeader)
                Spacer(minLength: 0)
                Text(DiscoverWords.sharper).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
            }
            .padding(.horizontal, 13)
            rows(list)
            Divider()
            foot.padding(.horizontal, 13)
        }
        .padding(.horizontal, 10).padding(.top, 16).padding(.bottom, 14)
        .frame(width: 608)
        .task(id: builds.family?.build?.id ?? "") {
            asked = true
            await model.readBuilds(builds)
        }
    }

    func rows(_ list: DiscoverBuilds) -> some View {
        ScrollViewReader { scroll in
            ScrollView {
                VStack(alignment: .leading, spacing: 8) {
                    BuildList(list: list, height: 36) { build in close(); model.pickBuild(build, of: builds) }
                    if builds.family == nil, let repository = builds.repository { others(repository) }
                }
            }
            .frame(maxHeight: 480)
            .fixedSize(horizontal: false, vertical: list.rows.count < 12)
            .onAppear { if let chosen = builds.chosen { scroll.scrollTo(chosen.file, anchor: .center) } }
        }
    }

    /// The rest of the list, which Hugging Face has: read, not there any more, or no answer.
    @ViewBuilder func others(_ repository: String) -> some View {
        if state.missing.contains(repository.lowercased()) {
            Text(DiscoverWords.gone(repository)).font(.system(size: Size.ui)).foregroundStyle(Brand.muted).padding(.horizontal, 13).padding(.vertical, 4)
        } else if !asked || model.readingModel(repository) {
            BuildsReading(slow: model.readingSlowly(repository), height: 36)
        } else {
            BuildsUnread { model.readModel(repository) }
        }
    }

    var foot: some View {
        HStack(spacing: 12) {
            Text(model.server == nil ? DiscoverWords.staysUnloaded : DiscoverWords.staysRunning).font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
            Spacer(minLength: 0)
            Button(builds.family == nil ? DiscoverWords.find : DiscoverWords.see) { close(); model.seeInDiscover(builds) }
                .buttonStyle(LinkButtonStyle(size: Size.ui)).fontWeight(.semibold).fixedSize()
        }
    }
}
