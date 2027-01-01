import SwiftUI
import MasonCore

// The Models page (docs/design/models-page.md): the tab In use, one card for one model with the Files and Engine panels
// under it. What it says comes from MasonCore's ModelCard; its state is ModelsPage. The tabs and the panels are in
// ModelsPanels.swift, the other tabs in DiscoverPage.swift, ModelsFiles.swift and ModelsEngines.swift.

struct ModelsView: View {
    @EnvironmentObject var model: AppModel

    var body: some View { ModelsRoot(page: model.modelsPage) }
}

struct ModelsRoot: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        place
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
            .background(Brand.background)
            .task { await model.refreshModels(); model.refreshPausedDownloads() }
            // Newer versions: asked for when the files were looked at, and again while Models stays open for long.
            .task {
                while !Task.isCancelled {
                    try? await Task.sleep(nanoseconds: 3_600_000_000_000)
                    if !Task.isCancelled { model.lookForNewer() }
                }
            }
            .task { await model.followMemory() }
            .task { await readGraphics() }
            .task { await model.readPython() }
            .task(id: model.runtimePath) { await readBuild() }
            // On the card its own model comes first (ModelCardView).
            .task(id: page.place == .card ? "" : [model.runtimePath ?? "", String(model.memoryProfiles.count), String(model.startingPath == nil)].joined(separator: "|")) {
                if page.place != .card { await model.measureFiles() }
            }
            // After a llama.cpp install with a model running: Reload <model> on b<new>?
            .alert(model.reloadAsk?.question ?? "", isPresented: Binding(get: { model.reloadAsk != nil }, set: { if !$0 { model.reloadAsk = nil } })) {
                Button(RuntimeCheck.reload) { model.reloadOnNewRuntime() }
                Button(RuntimeCheck.later, role: .cancel) { model.reloadAsk = nil }
            } message: {
                Text("The old build stays installed until the new one has served a reply.")
            }
    }

    @ViewBuilder var place: some View {
        switch page.place {
        case .card: ModelsHome(page: page)
        case .discover: DiscoverRoot(page: page, state: model.discover)
        case .files: ModelsFiles(page: page)
        case .engine: ModelsEngines(page: page)
        }
    }

    func readGraphics() async {
        guard page.graphics.isEmpty else { return }
        page.graphics = await Task.detached { Gpu.read().adapters.first?.name ?? "" }.value
    }

    func readBuild() async {
        guard let path = model.runtimePath else { page.runtimeBuild = nil; return }
        page.runtimeBuild = await Task.detached { LlamaRuntime.build(at: path) }.value
    }
}

/// The tab In use: the card and the two panels, in one centred column.
struct ModelsHome: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        let item = model.cardModel, shown = page.hubPick == nil ? item?.path : nil
        VStack(spacing: 0) {
            ModelsTabs(page: page, place: .card).modelsHead()
            ScrollViewReader { scroll in
                ScrollView {
                    VStack(alignment: .leading, spacing: 14) {
                        ModelsNotices(shown: shown)
                        if let pick = page.hubPick { HubCardView(page: page, state: model.discover, pick: pick) }
                        else if let item { ModelCardView(page: page, state: model.discover, item: item) } else { NoModelsCard(page: page) }
                        SplitRow(shares: [1, 1], spacing: 14, stretches: true, stacks: 700) {
                            ModelFilesPanel(page: page, card: shown) { path in
                                page.select(path)
                                withAnimation { scroll.scrollTo("models-top", anchor: .top) }
                            }
                            ModelEnginePanel(page: page)
                        }
                    }
                    .frame(maxWidth: 880, alignment: .leading)
                    .padding(.horizontal, 24).padding(.vertical, 18)
                    .frame(maxWidth: .infinity)
                    .id("models-top")
                }
            }
        }
    }
}

/// With no model on this Mac: the same card, and the way to Discover.
struct NoModelsCard: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        HStack(spacing: 14) {
            VStack(alignment: .leading, spacing: 10) {
                Text(page.lastScan == nil ? "Looking for models on this Mac" : "No models on this Mac yet")
                    .font(Brand.display(20, weight: .bold)).foregroundStyle(Brand.ink)
                Text("Get one from Hugging Face, or add the folder with your models in Files.")
                    .font(.system(size: Size.ui)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                Button("Find a model") { model.openDiscover() }
                    .buttonStyle(ShellButtonStyle(primary: true, height: 30, size: 13, padding: 14))
                    // /model NAME still opens the list with what was typed.
                    .popover(isPresented: $page.picking, arrowEdge: .bottom) { ModelsPicker(page: page).environmentObject(model) }
            }
            Spacer(minLength: 0)
            PoseImage(pose: .chooseModel, height: 93)
        }
        .padding(.horizontal, 24).padding(.vertical, 20)
        .modelsCard(radius: 12)
    }
}

/// Above the card: the last load that failed, and work that is not the card's own model loading.
struct ModelsNotices: View {
    @EnvironmentObject var model: AppModel
    /// The file on the card, which shows its own loading.
    var shown: String?

    /// "Loading NAME… 40%"; what llama.cpp prints meanwhile is in its log.
    var starting: String? {
        guard let path = model.startingPath, let item = model.localModels.first(where: { $0.path == path }) else { return nil }
        return "Loading \(item.displayName)…" + (model.loadPercent.map { " \($0)%" } ?? "")
    }

    var body: some View {
        if let failure = model.modelFailure, model.startingPath == nil { FailureRow(failure: failure) }
        // An engine install has its own place: the Engine panel and tab.
        if let busy = model.modelBusy, model.modelsPage.engineWork == nil, model.startingPath == nil || model.startingPath != shown {
            HStack(spacing: 10) {
                ProgressView().controlSize(.small)
                Text(starting ?? busy).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1).truncationMode(.middle)
                Spacer()
                QuietButton(title: "Cancel") { model.cancelModelWork() }
            }
            .padding(.horizontal, 12).padding(.vertical, 8)
            .modelsCard(radius: 10)
        }
    }
}

/// The last load that failed, with Update and load when llama.cpp was too old for the model.
struct FailureRow: View {
    @EnvironmentObject var model: AppModel
    let failure: ModelFailure

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            Circle().fill(Brand.critical).frame(width: 6, height: 6).padding(.top, 6)
            VStack(alignment: .leading, spacing: 2) {
                Text(ModelChipState.failed(model: failure.name, reason: failure.reason).text).font(.system(size: 13, weight: .semibold))
                Text(failure.reason).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
            }
            Spacer()
            if let tooOld = failure.tooOld, let item = failure.model {
                if tooOld.managed {
                    AccentButton(title: RuntimeGate.updateAndLoad) { model.updateRuntimeAndLoad(item) }.disabled(model.modelBusy != nil)
                } else {
                    Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(LinkButtonStyle())
                }
            }
            Button { model.dismissModelFailure() } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).accessibilityLabel("Close")
        }
        .padding(12)
        .modelsCard(radius: 12)
    }
}

// MARK: shared pieces

extension View {
    /// The page's card: surface colour, a 1 px hairline, rounded corners.
    func modelsCard(radius: CGFloat = 12) -> some View {
        background(Brand.surface, in: RoundedRectangle(cornerRadius: radius))
            .overlay(RoundedRectangle(cornerRadius: radius).strokeBorder(Brand.seam))
    }
}

/// 11 px capitals, the section labels in a model's details ("WHAT IT CAN DO").
struct CapsLabel: View {
    let text: String
    var color: Color = Brand.muted
    var body: some View { Text(text).font(.system(size: 11, weight: .semibold)).tracking(0.6).foregroundStyle(color) }
}

/// The one accent button of a group, 28 px.
struct AccentButton: View {
    let title: String
    var action: () -> Void
    @Environment(\.isEnabled) private var enabled
    var body: some View {
        Button(action: action) {
            Text(title).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.onAccent)
                .padding(.horizontal, 12).frame(height: 28)
                .background(Brand.accent.opacity(enabled ? 1 : 0.45), in: RoundedRectangle(cornerRadius: 6))
        }
        .buttonStyle(.plain)
    }
}

/// A quiet 28 px button with a hairline.
struct QuietButton: View {
    let title: String
    var action: () -> Void
    @Environment(\.isEnabled) private var enabled
    var body: some View {
        Button(action: action) {
            Text(title).font(.system(size: 12, weight: .medium)).foregroundStyle(enabled ? Brand.ink : Brand.muted)
                .padding(.horizontal, 12).frame(height: 28)
                .background(Brand.surface, in: RoundedRectangle(cornerRadius: 6))
                .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(Brand.seam))
        }
        .buttonStyle(.plain)
    }
}

/// A thin bar, filled to a fraction.
struct SegmentBar: View {
    let fraction: Double
    let color: Color
    var height: CGFloat = 5

    var body: some View {
        GeometryReader { space in
            ZStack(alignment: .leading) {
                RoundedRectangle(cornerRadius: height / 2).fill(Brand.track)
                RoundedRectangle(cornerRadius: height / 2).fill(color).frame(width: space.size.width * CGFloat(min(1, max(0, fraction))))
            }
        }
        .frame(height: height)
        .accessibilityHidden(true)
    }
}

/// "● Up to 64K" or "● Too big for this Mac" in a list, 130 points wide.
struct FitLabel: View {
    let fit: ContextFit

    var body: some View {
        HStack(spacing: 7) {
            if fit.tone != .unknown { Circle().fill(fit.color).frame(width: 7, height: 7) }
            Text(fit.text).font(.system(size: 12)).foregroundStyle(fit.color).lineLimit(1)
        }
        .frame(width: 130, alignment: .leading)
    }
}

extension ContextFit {
    var color: Color {
        switch tone {
        case .fits: return tight ? Brand.fitTight : Brand.fitGood
        case .spills: return Brand.fitTight
        case .unknown: return Brand.muted
        }
    }
}

/// The colour a fit state is drawn in.
func fitColor(_ state: FitState) -> Color {
    switch state {
    case .likelyFits: return Brand.fitGood
    case .tight: return Brand.fitTight
    case .tooLarge: return Brand.fitOver
    default: return Brand.muted
    }
}
