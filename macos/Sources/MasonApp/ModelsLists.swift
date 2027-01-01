import SwiftUI
import MasonCore

// The two lists of models: the one behind the model's name on the Models page, which also searches Hugging Face and
// only selects, and the one in the title bar, which puts the model to work at once.

/// What a row says about a model that is loaded: In use or Loaded.
struct LoadedMark: View {
    @EnvironmentObject var model: AppModel
    let path: String

    var body: some View {
        if model.startingPath == path {
            Text("Loading").font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.accent)
        } else if model.server?.modelPath == path {
            Text("In use").font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.success)
        } else if model.loaded.file(path) != nil {
            Text("Loaded").font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.muted)
        }
    }
}

/// The name, the quantisation and In use or Loaded: the left of every row.
struct ModelRowName: View {
    let row: ModelRow

    var body: some View {
        HStack(spacing: 10) {
            Text(row.name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(row.runnable ? Brand.ink : Brand.muted)
                .lineLimit(1).truncationMode(.middle)
            if !row.quant.isEmpty { Text(row.quant).font(.system(size: 12, design: .monospaced)).foregroundStyle(Brand.muted).lineLimit(1).fixedSize() }
            LoadedMark(path: row.path).fixedSize()
        }
    }
}

// MARK: the list on the Models page

struct ModelsPicker: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    @FocusState private var typing: Bool
    /// The row the arrow keys are on.
    @State private var at: String?

    var rows: [ModelRow] { ModelRow.matching(page.rows, page.query, imagesOnly: page.imagesOnly) }
    var hub: [HubRow] { page.imagesOnly ? page.hub.filter { $0.repository.readsImages || $0.repository.declared?.vision == true } : page.hub }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            search
            if page.imagesOnly {
                HStack(spacing: 8) {
                    Text("Showing models that read images").font(.system(size: 12)).foregroundStyle(Brand.muted)
                    Button("Show all") { page.imagesOnly = false }.buttonStyle(LinkButtonStyle())
                }
                .padding(.horizontal, 12)
            }
            ScrollViewReader { proxy in
                ScrollView {
                    VStack(alignment: .leading, spacing: 0) {
                        here
                        onHub
                    }
                }
                .onChange(of: at) { _, path in if let path { proxy.scrollTo(path) } }
            }
            .frame(height: 440)
            Text(HubRow.footnote).font(.system(size: 12)).foregroundStyle(Brand.muted).padding(.horizontal, 12)
        }
        .padding(.horizontal, 8).padding(.vertical, 12)
        .frame(width: 600)
        .onAppear { typing = true }
        .task { await model.followMemory() }
        .task(id: page.query) { await model.findOnHub() }
    }

    var search: some View {
        HStack(spacing: 8) {
            Image(systemName: "magnifyingglass").font(.system(size: 12)).foregroundStyle(Brand.muted)
            TextField("Filter, or search Hugging Face", text: $page.query)
                .textFieldStyle(.plain).font(.system(size: Size.ui))
                .focused($typing)
                .accessibilityLabel("Filter, or search Hugging Face")
                .onSubmit { if let row = rows.first(where: { $0.path == at }) ?? rows.first, row.runnable { page.select(row.path) } }
                .onKeyPress(.downArrow) { move(1); return .handled }
                .onKeyPress(.upArrow) { move(-1); return .handled }
            if page.hubBusy { ProgressView().controlSize(.small) }
        }
        .padding(.horizontal, 10).frame(height: 32)
        .background(Brand.background, in: RoundedRectangle(cornerRadius: 7))
        .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(Brand.seam))
        .padding(.horizontal, 4)
    }

    func move(_ by: Int) {
        let paths = rows.filter(\.runnable).map(\.path)
        guard !paths.isEmpty else { return }
        let now = at.flatMap { paths.firstIndex(of: $0) } ?? (by > 0 ? -1 : 0)
        at = paths[min(paths.count - 1, max(0, now + by))]
    }

    // MARK: on this Mac

    @ViewBuilder var here: some View {
        let shown = page.hubPick == nil ? model.cardModel?.path : nil
        if rows.isEmpty {
            Text("Nothing on this Mac matches that.").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                .padding(.horizontal, 12).frame(height: 46)
        }
        ForEach(rows) { row in
            Button { page.select(row.path) } label: { PickerRow(row: row, selected: row.path == (at ?? shown), state: state(row)) }
                .buttonStyle(.plain)
                .disabled(!row.runnable)
                .help(row.why ?? row.path)
                .accessibilityLabel("\(row.name) \(row.quant), \(row.why ?? row.fit.text), \(row.size)")
                .accessibilityAddTraits(row.path == shown ? .isSelected : [])
                .id(row.path)
        }
    }

    /// Why llama.cpp can't load the file yet, when that is so.
    func state(_ row: ModelRow) -> ModelPickState { model.pickStates[row.path] ?? .selectable }

    // MARK: on Hugging Face

    @ViewBuilder var onHub: some View {
        Text(HubRow.heading).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.muted)
            .padding(.horizontal, 12).padding(.top, 14).padding(.bottom, 4)
        if page.hubBusy && hub.isEmpty {
            Text("Looking on Hugging Face").font(.system(size: 12)).foregroundStyle(Brand.muted).padding(.horizontal, 12).padding(.vertical, 8)
        } else if let problem = page.hubProblem {
            Text(problem).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                .padding(.horizontal, 12).padding(.vertical, 8)
        }
        if hub.isEmpty, !page.hub.isEmpty {
            Text("None of these read images. Type a name to look for more.").font(.system(size: 12)).foregroundStyle(Brand.muted)
                .padding(.horizontal, 12).padding(.vertical, 8)
        }
        ForEach(hub) { row in
            HubRowView(page: page, row: row)
            Rectangle().fill(Brand.seam).frame(height: 1).padding(.horizontal, 12)
        }
        let typed = page.query.trimmingCharacters(in: .whitespaces)
        if !typed.isEmpty {
            Button("See all in Discover") { page.picking = false; page.query = ""; model.openDiscover(search: typed) }
                .buttonStyle(LinkButtonStyle()).padding(.horizontal, 12).padding(.vertical, 8)
        }
    }
}

/// A file in the dropdown: name, quantisation, In use, the context that fits and its size. A file Mason can't run says why.
struct PickerRow: View {
    let row: ModelRow
    let selected: Bool
    let state: ModelPickState

    var body: some View {
        HStack(spacing: 10) {
            VStack(alignment: .leading, spacing: 1) {
                ModelRowName(row: row)
                if let why = row.why ?? state.text {
                    Text(why).font(.system(size: 12)).foregroundStyle(row.runnable ? Brand.caution : Brand.muted).lineLimit(1)
                }
            }
            Spacer(minLength: 8)
            if row.runnable { FitLabel(fit: row.fit) }
            else { Text("Can't run").font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 130, alignment: .leading) }
            Text(row.size).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 60, alignment: .trailing)
        }
        .padding(.horizontal, 12).frame(height: 46)
        .background(selected ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 8))
        .contentShape(Rectangle())
    }
}

/// A model on Hugging Face: what fits and why, Get with its size, and a menu with its other builds.
struct HubRowView: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let row: HubRow

    var body: some View {
        HStack(spacing: 8) {
            // The name opens the model on the card; only Get downloads it.
            Button { model.openHub(row) } label: { title }
                .buttonStyle(.plain)
                .disabled(row.build == nil)
                .accessibilityLabel("\(row.name), \(row.line)")
                .accessibilityHint("Shows it on the card")
            HubGetButton(page: page, row: row)
            sizes
        }
        .padding(.horizontal, 12).padding(.vertical, 10)
    }

    var title: some View {
        HStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 1) {
                Text(row.name).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                Text(row.line).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
            }
            .help(row.id)
            Spacer(minLength: 8)
        }
        .contentShape(Rectangle())
    }

    var sizes: some View {
        Menu {
            ForEach(row.builds, id: \.file) { build in
                Button(row.choice(build, graphics: model.graphicsBytes, memory: model.memoryBytes)) {
                    model.downloadModel(build, from: row.repository, projector: row.repository.projectorForDownload)
                }
                .disabled(model.download != nil || row.repository.gated)
            }
            Divider()
            Button("View on Hugging Face") { HubGetButton.openPage(row.id) }
        } label: {
            Image(systemName: "ellipsis").font(.system(size: 12))
        }
        .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize()
        .help("Other builds")
        .accessibilityLabel("Other builds of \(row.name)")
    }
}

/// Get with its size, then how its download stands; Open page when there is nothing to get.
struct HubGetButton: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let row: HubRow
    /// The main button of the card, rather than one in the list.
    var large = false

    var style: ShellButtonStyle { large ? ShellButtonStyle(primary: true, height: 34, size: 13, padding: 14, wide: true) : ShellButtonStyle() }

    @ViewBuilder var body: some View {
        if let build = row.build, let state = model.downloadState(of: build, in: row.id) {
            Button(words(state)) { page.show(.files) }
                .buttonStyle(style)
                .help("Show the downloads")
        } else if let build = row.build, let here = model.localFile(for: build) {
            Button("On this Mac") { page.select(here.path) }.buttonStyle(style).help("Choose this model")
        } else if let get = large ? row.getNamed : row.get, let build = row.build {
            Button(get) { model.downloadModel(build, from: row.repository, projector: row.repository.projectorForDownload) }
                .buttonStyle(style)
                .disabled(model.download != nil)
                .help(model.download == nil ? "Download \(build.file)" : "One download runs at a time")
                .accessibilityLabel("\(get), \(row.name)")
        } else {
            Button("Open page") { HubGetButton.openPage(row.id) }.buttonStyle(style)
        }
    }

    func words(_ state: DownloadJobState) -> String {
        if case .running = state { return "Downloading" }
        return DownloadsWords.cell(state)
    }

    static func openPage(_ repository: String) {
        if let url = URL(string: "https://huggingface.co/" + repository) { NSWorkspace.shared.open(url) }
    }
}

// MARK: the list in the title bar

/// Every model Mason can run, then the ones connected servers offer. Picking one uses it, for chat and code alike.
struct TitleModelList: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let done: () -> Void
    @FocusState private var focused: Bool
    @State private var at: String?

    var rows: [ModelRow] { page.rows.filter(\.runnable) }
    var footnote: String { model.loaded.servers.count > 1 ? "Loaded models switch instantly." : "Picking one loads it and stops the other." }

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .firstTextBaseline) {
                Text("Model").font(.system(size: 15, weight: .bold)).foregroundStyle(Brand.ink)
                Spacer()
                Text("Chat and code both use this one").font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            .padding(.horizontal, 12).padding(.bottom, 4)
            ScrollView {
                VStack(alignment: .leading, spacing: 2) {
                    if rows.isEmpty {
                        Text("No models on this Mac yet").font(.system(size: Size.ui)).foregroundStyle(Brand.muted)
                            .padding(.horizontal, 12).frame(height: 42)
                    }
                    ForEach(rows) { row in fileRow(row) }
                    connected
                }
            }
            .frame(maxHeight: 420)
            .fixedSize(horizontal: false, vertical: rows.count + model.connectedModels.count < 9)
            NewAndFitsRow(state: model.discover, done: done)
            foot
        }
        .padding(.horizontal, 8).padding(.vertical, 12)
        .frame(width: 440)
        .focusable()
        .focusEffectDisabled()
        .focused($focused)
        .onAppear { focused = true }
        .onKeyPress(.downArrow) { move(1); return .handled }
        .onKeyPress(.upArrow) { move(-1); return .handled }
        .onKeyPress(.return) { pickChosen() }
        .task { await model.followMemory() }
        // The list read before; nothing is asked of Hugging Face from here.
        .task { model.readSavedDay(); await model.readDiscoverLoads() }
    }

    var foot: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(footnote).font(.system(size: 12)).foregroundStyle(Brand.muted)
            HStack {
                Button("Discover models") { done(); model.openDiscover() }.buttonStyle(LinkButtonStyle())
                Spacer()
                Button("Open Models") { done(); page.show(.card); model.pane = .models }.buttonStyle(LinkButtonStyle())
            }
        }
        .padding(.horizontal, 8).padding(.top, 10)
        .overlay(alignment: .top) { Rectangle().fill(Brand.seam).frame(height: 1) }
        .padding(.top, 4)
    }

    func fileRow(_ row: ModelRow) -> some View {
        let inUse = model.server?.modelPath == row.path, ready = (model.pickStates[row.path] ?? .selectable).isSelectable
        return Button { pick(row) } label: {
            HStack(spacing: 10) {
                ModelRowName(row: row)
                Spacer(minLength: 8)
                if ready { FitLabel(fit: row.fit) }
                else { Text("Needs an update").font(.system(size: 12)).foregroundStyle(Brand.caution).frame(width: 130, alignment: .leading) }
            }
            .titleRow(selected: inUse, pointed: at == row.path)
        }
        .buttonStyle(.plain)
        .disabled(model.modelBusy != nil && model.loaded.file(row.path) == nil)
        .accessibilityLabel("\(row.name) \(row.quant), \(row.fit.text)")
        .accessibilityAddTraits(inUse ? .isSelected : [])
    }

    @ViewBuilder var connected: some View {
        let others = model.connectedModels
        if !others.isEmpty {
            Text("Connected").font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.muted)
                .padding(.horizontal, 12).padding(.top, 10).padding(.bottom, 2)
            ForEach(Array(others.enumerated()), id: \.offset) { _, other in
                let inUse = model.endpoint == other.endpoint
                Button { done(); page.hubPick = nil; model.use(other.endpoint, name: other.endpoint.model) } label: {
                    HStack(spacing: 10) {
                        Text(other.endpoint.model).font(.system(size: Size.ui, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                        if inUse { Text("In use").font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.success) }
                        Spacer(minLength: 8)
                        Text(other.name).font(.system(size: 12)).foregroundStyle(Brand.muted).frame(width: 130, alignment: .leading)
                    }
                    .titleRow(selected: inUse, pointed: at == other.endpoint.url + other.endpoint.model)
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(inUse ? .isSelected : [])
            }
        }
    }

    /// A model the engine can't load yet opens on the page, which says what to do.
    func pick(_ row: ModelRow) {
        guard let item = model.file(row) else { return }
        done()
        guard model.pickState(item).isSelectable else { page.show(.card); page.select(row.path); model.pane = .models; return }
        if model.server?.modelPath == row.path { page.selected = nil; page.hubPick = nil } else { model.pick(item) }
    }

    func move(_ by: Int) {
        let all = rows.map(\.path) + model.connectedModels.map { $0.endpoint.url + $0.endpoint.model }
        guard !all.isEmpty else { return }
        let now = at.flatMap { all.firstIndex(of: $0) } ?? (by > 0 ? -1 : 0)
        at = all[min(all.count - 1, max(0, now + by))]
    }

    func pickChosen() -> KeyPress.Result {
        if let row = rows.first(where: { $0.path == at }) {
            if model.modelBusy == nil || model.loaded.file(row.path) != nil { pick(row) }
            return .handled
        }
        guard let other = model.connectedModels.first(where: { $0.endpoint.url + $0.endpoint.model == at }) else { return .ignored }
        done()
        model.use(other.endpoint, name: other.endpoint.model)
        return .handled
    }
}

extension View {
    /// A 42 point row of the title bar's list; `pointed` is the one the arrow keys are on.
    func titleRow(selected: Bool, pointed: Bool) -> some View {
        padding(.horizontal, 12).frame(height: 42)
            .background(selected || pointed ? Brand.selected : Color.clear, in: RoundedRectangle(cornerRadius: 7))
            .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(pointed ? Brand.accent : Color.clear))
            .contentShape(Rectangle())
    }
}
