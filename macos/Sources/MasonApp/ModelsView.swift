import SwiftUI
import MasonCore

/// The Models page (docs/design/models-page.md): a header, five tabs and their bodies. The sidebar is the shell's.
struct ModelsView: View {
    @EnvironmentObject var model: AppModel

    var body: some View { ModelsFrame(page: model.modelsPage) }
}

struct ModelsFrame: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            Rectangle().fill(Brand.seam).frame(height: 1)
            notices
            Group {
                switch page.tab {
                case .inUse: ModelsInUse(page: page)
                case .picks: ModelsPicks(page: page)
                case .library: ModelsLibrary(page: page)
                case .discover: ModelsDiscover(page: page)
                case .engines: ModelsEngines(page: page)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        }
        .background(Brand.background)
        .navigationTitle(ModelsWords.title)
        .task { await model.refreshModels(); model.refreshPausedDownloads() }
        // After a llama.cpp install with a model running: Reload <model> on b<new>?
        .alert(model.reloadAsk?.question ?? "", isPresented: Binding(get: { model.reloadAsk != nil }, set: { if !$0 { model.reloadAsk = nil } })) {
            Button(RuntimeCheck.reload) { model.reloadOnNewRuntime() }
            Button(RuntimeCheck.later, role: .cancel) { model.reloadAsk = nil }
        } message: {
            Text("The old build stays installed until the new one has served a reply.")
        }
    }

    var header: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center) {
                Text(ModelsWords.title).font(.system(size: 20, weight: .semibold)).foregroundStyle(Brand.ink)
                Spacer()
                if let download = model.download {
                    downloadChip(ModelsWords.downloadingChip(download.title, fraction: download.fraction), fraction: download.fraction, paused: false)
                } else if let paused = page.paused.first {
                    downloadChip(ModelsWords.pausedChip(paused.download.name, fraction: paused.fraction), fraction: paused.fraction, paused: true)
                }
            }
            HStack(spacing: 22) {
                ForEach(ModelsTab.allCases) { tab in tabButton(tab) }
                Spacer()
            }
        }
        .padding(.horizontal, 32).padding(.top, 18)
    }

    func tabButton(_ tab: ModelsTab) -> some View {
        let selected = page.tab == tab
        return Button { page.tab = tab } label: {
            VStack(spacing: 0) {
                Spacer(minLength: 0)
                HStack(spacing: 6) {
                    Text(tab.rawValue).font(.system(size: 13, weight: selected ? .semibold : .regular))
                        .foregroundStyle(selected ? Brand.ink : Brand.muted)
                    if tab == .library {
                        Text("\(model.libraryRows.count)").font(.system(size: 11, weight: .medium)).foregroundStyle(Brand.muted)
                            .padding(.horizontal, 6).padding(.vertical, 1).background(Brand.track, in: Capsule())
                    }
                    if tab == .engines, model.runtimeUpdate != nil {
                        Circle().fill(Brand.accent).frame(width: 6, height: 6).accessibilityLabel("llama.cpp update available")
                    }
                }
                Spacer(minLength: 0)
                Rectangle().fill(selected ? Brand.accent : .clear).frame(height: 2)
            }
            .frame(height: 36)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }

    /// While a download runs (or waits paused): a 28 px chip with a 44×4 bar; it opens Discover's downloads strip.
    /// The small button beside the words pauses the running download or resumes the paused one.
    func downloadChip(_ words: String, fraction: Double, paused: Bool) -> some View {
        HStack(spacing: 6) {
            Button { page.tab = .discover } label: {
                HStack(spacing: 8) {
                    ZStack(alignment: .leading) {
                        Capsule().fill(Brand.track)
                        Capsule().fill(paused ? Brand.muted : Brand.accent).frame(width: 44 * min(1, max(0, fraction)))
                    }
                    .frame(width: 44, height: 4)
                    Text(words).font(.system(size: 12)).foregroundStyle(Brand.ink).lineLimit(1)
                }
            }
            .buttonStyle(.plain)
            .help("Show the downloads")
            Button {
                if paused, let first = page.paused.first { model.resumeDownload(first) } else { model.pauseDownload() }
            } label: {
                Image(systemName: paused ? "play.fill" : "pause.fill").font(.system(size: 9)).foregroundStyle(Brand.muted).frame(width: 16, height: 16)
            }
            .buttonStyle(.plain)
            .help(paused ? ModelsWords.resume : ModelsWords.pause)
            .accessibilityLabel(paused ? ModelsWords.resume : ModelsWords.pause)
        }
        .padding(.horizontal, 10).frame(height: 28)
        .background(Brand.surface, in: Capsule())
        .overlay(Capsule().strokeBorder(Brand.seam))
    }

    /// Work in progress and the last load that failed, above every tab.
    @ViewBuilder var notices: some View {
        if model.modelBusy != nil || (model.modelFailure != nil && model.startingPath == nil) {
            VStack(alignment: .leading, spacing: 8) {
                if let failure = model.modelFailure, model.startingPath == nil { FailureRow(failure: failure) }
                if let busy = model.modelBusy {
                    HStack(spacing: 10) {
                        if model.startingPath != nil { PoseImage(pose: .loadingModel, height: 40) }
                        ProgressView().controlSize(.small)
                        Text(busy).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(1)
                        Spacer()
                        Button("Cancel") { model.cancelModelWork() }.controlSize(.small)
                    }
                    .padding(.horizontal, 12).padding(.vertical, 8)
                    .modelsCard(radius: 10)
                }
            }
            .padding(.horizontal, 32).padding(.top, 14)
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
                    Button(RuntimeGate.updateAndLoad) { model.updateRuntimeAndLoad(item) }.controlSize(.small).disabled(model.modelBusy != nil)
                } else {
                    Button(RuntimeGate.releasePage) { NSWorkspace.shared.open(LlamaRuntime.releasesPage) }.buttonStyle(.link)
                }
            }
            Button { model.dismissModelFailure() } label: { Image(systemName: "xmark") }.buttonStyle(.borderless).accessibilityLabel("Close")
        }
        .padding(12)
        .modelsCard(radius: 12)
    }
}

/// "A newer llama.cpp is out" (updates-models.md, B): only for the build Mason manages.
struct RuntimeUpdateCard: View {
    @EnvironmentObject var model: AppModel
    let release: LlamaRuntime.Release
    @State private var current = ""

    var body: some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(RuntimeCheck.title(release)).font(.system(size: 13, weight: .semibold))
                Text(RuntimeCheck.detail(current: current.isEmpty ? "an older build" : current)).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            Spacer()
            Button(RuntimeCheck.releaseNotes) { NSWorkspace.shared.open(release.page) }.buttonStyle(.link).font(.system(size: 12))
            AccentButton(title: RuntimeCheck.updateButton) { model.installRuntime() }.disabled(model.modelBusy != nil)
        }
        .padding(.horizontal, 14).padding(.vertical, 12)
        .modelsCard(radius: 12)
        .task(id: model.runtimePath) {
            guard let path = model.runtimePath else { return }
            current = await Task.detached { LlamaRuntime.build(at: path) ?? "" }.value
        }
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

/// 11 px capitals, the page's section labels ("WHAT IT CAN DO").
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

/// A title and a one-line note above a part of a tab.
struct ModelsSectionTitle: View {
    let title: String
    var note: String = ""
    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            Text(title).font(.system(size: 15, weight: .semibold)).foregroundStyle(Brand.ink)
            if !note.isEmpty { Text(note).font(.system(size: 12)).foregroundStyle(Brand.muted).lineLimit(2) }
        }
    }
}

/// A thin bar of coloured parts, as the memory and fit bars draw it.
struct SegmentBar: View {
    let parts: [(fraction: Double, color: Color)]
    var height: CGFloat = 8

    var body: some View {
        GeometryReader { geometry in
            HStack(spacing: 1) {
                ForEach(Array(parts.enumerated()), id: \.offset) { _, part in
                    Rectangle().fill(part.color).frame(width: max(0, geometry.size.width * min(1, max(0, part.fraction))))
                }
                Spacer(minLength: 0)
            }
            .background(Brand.track)
            .clipShape(RoundedRectangle(cornerRadius: height / 2))
        }
        .frame(height: height)
        .accessibilityHidden(true)
    }
}

/// Small outlined chips that wrap onto more lines when they do not fit.
struct FlowChips: View {
    let chips: [String]

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            ForEach(Array(stride(from: 0, to: chips.count, by: 3)), id: \.self) { start in
                HStack(spacing: 6) {
                    ForEach(chips[start..<min(chips.count, start + 3)], id: \.self) { chip in
                        Text(chip).font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(chip == ModelAbilities.notDeclared ? Brand.muted : Brand.ink)
                            .padding(.horizontal, 8).padding(.vertical, 3)
                            .overlay(Capsule().strokeBorder(Brand.seam))
                    }
                }
            }
        }
    }
}

/// The colour a fit state is drawn in.
func fitColor(_ state: FitState?) -> Color {
    switch state {
    case .likelyFits?: return Brand.fitGood
    case .tight?: return Brand.fitTight
    case .tooLarge?: return Brand.fitOver
    default: return Brand.muted
    }
}
