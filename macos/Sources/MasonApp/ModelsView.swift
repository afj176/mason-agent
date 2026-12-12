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
        .alert("Review download", isPresented: Binding(get: { page.review != nil }, set: { if !$0 { page.review = nil } }), presenting: page.review) { request in
            Button("Download") { model.downloadModel(request.build, from: request.repository, projector: request.projector) }
            Button("Cancel", role: .cancel) {}
        } message: { request in
            Text("\(request.name) \u{00b7} \(ModelsWords.gb(request.total))\n\(request.targets.map(\.lastPathComponent).joined(separator: "\n"))\nChoose settings after download. Your current model will keep running.")
        }
        .task { await model.refreshModels(); model.refreshPausedDownloads() }
        .task(id: page.finished) {
            // A finished download reads Ready · Use for a minute, then it is only in the Library.
            guard let finished = page.finished else { return }
            try? await Task.sleep(nanoseconds: UInt64(max(0, 60 - Date().timeIntervalSince(finished.at)) * 1_000_000_000))
            if page.finished == finished { page.finished = nil }
        }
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
                downloadsButton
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

    /// The Downloads button, on every tab whenever a download is running, paused, needs attention or finished in the
    /// last minute: while one runs, its chip with a 44×4 bar; otherwise what waits. It opens the Downloads list.
    @ViewBuilder var downloadsButton: some View {
        let running = model.download.map { (name: $0.title, fraction: $0.fraction) }
        let words = DownloadsWords.button(running: running, paused: page.paused.count, attention: page.failed.count, ready: page.finished?.name) ?? "Downloads"
        Group {
            Button { page.downloadsShown.toggle() } label: {
                HStack(spacing: 8) {
                    if let running {
                        ZStack(alignment: .leading) {
                            Capsule().fill(Brand.track)
                            Capsule().fill(Brand.accent).frame(width: 44 * min(1, max(0, running.fraction)))
                        }
                        .frame(width: 44, height: 4)
                    } else if !page.failed.isEmpty {
                        Circle().fill(Brand.fitOver).frame(width: 6, height: 6)
                    }
                    Text(words).font(.system(size: 12)).foregroundStyle(page.failed.isEmpty || running != nil ? Brand.ink : Brand.fitOver).lineLimit(1)
                    Image(systemName: "chevron.down").font(.system(size: 9, weight: .semibold)).foregroundStyle(Brand.muted)
                }
                .padding(.horizontal, 10).frame(height: 28)
                .background(Brand.surface, in: Capsule())
                .overlay(Capsule().strokeBorder(Brand.seam))
                .contentShape(Capsule())
            }
            .buttonStyle(.plain)
            .help("Show the downloads")
            .popover(isPresented: $page.downloadsShown, arrowEdge: .bottom) {
                DownloadsList(page: page).environmentObject(model)
            }
        }
    }
}

/// The Downloads list under the header's Downloads button: one row per download with its bar, its line and its buttons.
struct DownloadsList: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text(DownloadsWords.title).font(.system(size: 13, weight: .semibold)).padding(.horizontal, 16).frame(height: 40)
            Rectangle().fill(Brand.seam).frame(height: 1)
            VStack(alignment: .leading, spacing: 0) {
                if model.download == nil && page.failed.isEmpty && page.paused.isEmpty && page.finished == nil {
                    Text("No downloads in progress").foregroundStyle(Brand.muted).padding()
                }
                if let download = model.download, let running = page.running {
                    row(running.name, fraction: download.fraction, color: Brand.accent, line: download.detail) {
                        QuietButton(title: ModelsWords.pause) { model.pauseDownload() }.disabled(page.downloadTask == nil)
                        QuietButton(title: ModelsWords.cancel) { model.cancelDownload() }
                    }
                }
                ForEach(page.failed) { failed in
                    let total = failed.download.total
                    row(failed.download.name, fraction: total > 0 ? Double(failed.received) / Double(total) : 0, color: Brand.fitOver,
                        line: DownloadsWords.line(.attention, received: failed.received, total: total), help: failed.problem) {
                        QuietButton(title: DownloadsWords.retry) { model.retryDownload(failed) }.disabled(model.download != nil)
                        QuietButton(title: ModelsWords.cancel) { model.cancelFailedDownload(failed) }
                    }
                }
                // Paused ones, also those left when Mason quit: Resume continues from the bytes already here.
                ForEach(page.paused) { paused in
                    row(paused.download.name, fraction: paused.fraction, color: Brand.muted, line: DownloadsWords.line(.paused, received: paused.received, total: paused.total)) {
                        QuietButton(title: ModelsWords.resume) { model.resumeDownload(paused) }.disabled(model.download != nil)
                        QuietButton(title: ModelsWords.cancel) { model.cancelPausedDownload(paused) }
                    }
                }
                if let finished = page.finished {
                    row(finished.name, fraction: 1, color: Brand.fitGood, line: DownloadsWords.ready) {
                        AccentButton(title: "Set up model") {
                            if let item = model.localModels.first(where: { $0.path == finished.path }) { model.prepareModel(item); page.downloadsShown = false }
                            page.finished = nil
                            page.downloadsShown = false
                        }
                        .disabled(model.modelBusy != nil)
                    }
                }
            }
            .padding(.vertical, 6)
        }
        .frame(width: 400)
    }

    func row<Buttons: View>(_ name: String, fraction: Double, color: Color, line: String, help: String? = nil, @ViewBuilder buttons: () -> Buttons) -> some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 5) {
                Text(name).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                SegmentBar(parts: [(fraction, color)], height: 4)
                Text(line).font(.system(size: 11)).foregroundStyle(Brand.muted).lineLimit(1)
            }
            .help(help ?? "")
            HStack(spacing: 6) { buttons() }.fixedSize()
        }
        .padding(.horizontal, 16).padding(.vertical, 8)
    }
}

extension ModelsFrame {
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
