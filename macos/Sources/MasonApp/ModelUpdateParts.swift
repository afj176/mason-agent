import SwiftUI
import MasonCore

// Newer versions of the models that are here (docs/design/model-pages.md §7): the card, Files and a model's page in Discover say
// so from one list, and one button gets it. What is newer and what it says comes from MasonCore's ModelUpdates, how the files
// change places from its ModelSwap.

extension AppModel {
    /// Shows what is known, then asks Hugging Face while Models is open, for each repository once a day. A question that is out is
    /// left alone: the next look skips it, and what comes is shown for the models that are here then.
    func lookForNewer() {
        showNewer()
        guard pane == .models else { return }
        let updates = modelsPage.updates, models = localModels
        Task {
            await updates.check(models)
            self.showNewer()
        }
    }

    func showNewer() {
        let page = modelsPage, updates = modelsPage.updates, models = localModels
        page.newerTask?.cancel()
        page.newerTask = Task {
            let found = await Task.detached { updates.all(models) }.value
            if !Task.isCancelled, page.newer != found { page.newer = found }
        }
    }

    /// What Discover reads of a model that is here counts as asked today.
    func learnFromDiscover() {
        let updates = modelsPage.updates
        discover.reader.filesArrived = { [weak self] repository in
            guard updates.learnAgain(repository) else { return }
            Task { @MainActor in self?.showNewer() }
        }
    }

    /// Update, or Get it: reads the repository once more, so an answer from this morning can't start the wrong download, and gets
    /// what changed.
    func getNewer(_ item: LocalModel) {
        let page = modelsPage
        guard download == nil, page.asking == nil, let known = page.newer[item.path] else { return }
        page.asking = item.path
        Task {
            defer { page.asking = nil }
            do {
                let repository = try await Hub.files(known.repository)
                page.updates.learn(repository)
                showNewer()
                let records = DownloadRecords.load()
                guard download == nil else { return }
                guard let newer = ModelUpdates.newer(item, repository: known.repository, builds: repository.builds, records: records, models: localModels) else { return }
                downloadModel(newer.build, from: repository, projector: newer.files.first(where: \.isProjector), update: newer.place == nil ? nil : newer)
            } catch is HubGone {
                page.updates.learnGone(known.repository)
                showNewer()
                notice = "\(known.repository) isn’t on Hugging Face any more."
            } catch { notice = "Hugging Face didn’t answer. Try again in a few minutes." }
        }
    }

    /// The newer version is in its place. A model that is loaded goes on with the file it was started from.
    func tookItsPlace(_ coming: ComingUpdate, _ file: URL) {
        let page = modelsPage
        page.newer = page.newer.filter { !ModelUpdates.same($0.key, coming.model) }
        for server in loaded.servers where ModelUpdates.same(server.modelPath, coming.model) { page.behind[server.modelPath] = ObjectIdentifier(server) }
        if let selected = page.selected, selected != file.path, ModelUpdates.same(selected, coming.model) { page.selected = file.path }
    }

    /// Before a model goes to the Trash: its newer version ends with it, so that it doesn't come back.
    func endUpdate(of item: LocalModel) {
        let page = modelsPage
        if let running = page.running?.coming, ModelUpdates.same(running.model, item.path) { cancelDownload() }
        page.failed.removeAll { failed in failed.download.coming.map { ModelUpdates.same($0.model, item.path) } ?? false }
        ModelSwap.forget(item)
        refreshPausedDownloads()
    }
}

/// "Newer version available" with its button, or how far it is. Nothing when there is none.
struct NewerLine: View {
    @EnvironmentObject var model: AppModel
    @ObservedObject var page: ModelsPage
    let item: LocalModel
    /// The room above it, when it is there.
    var above: CGFloat = 0

    func isMine(_ coming: ComingUpdate?) -> Bool { coming.map { ModelUpdates.same($0.model, item.path) } ?? false }

    @ViewBuilder var body: some View {
        if let download = model.download, isMine(page.running?.coming) {
            said(ModelUpdate.coming(download.note ?? download.brief), Brand.muted)
        } else if page.failed.contains(where: { isMine($0.download.coming) }) {
            HStack(spacing: 10) {
                said(ModelUpdate.stopped, Brand.caution)
                Button("See why") { page.show(.files) }.buttonStyle(LinkButtonStyle())
            }
        } else if let paused = page.paused.first(where: { isMine($0.coming) })?.coming {
            said(ModelUpdate.coming(paused.pausedLine), Brand.muted)
        } else if let newer = page.newer[item.path] {
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 12) { title; button(newer) }
                VStack(alignment: .leading, spacing: 6) { title; button(newer) }
            }
            .padding(.top, above)
        } else if let server = model.loaded.file(item.path), page.behind[item.path] == ObjectIdentifier(server) {
            said(ModelUpdate.nextTime, Brand.muted)
        }
    }

    func said(_ text: String, _ color: Color) -> some View {
        Text(text).font(.system(size: 12).monospacedDigit()).foregroundStyle(color).fixedSize(horizontal: false, vertical: true).padding(.top, above)
    }

    var title: some View {
        HStack(spacing: 8) {
            Circle().fill(Brand.accent).frame(width: 7, height: 7).accessibilityHidden(true)
            Text(ModelUpdate.title).font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(1).fixedSize()
        }
    }

    func button(_ newer: ModelUpdate) -> some View {
        let name = item.displayName + (item.quantization.isEmpty ? "" : " " + item.quantization)
        return QuietButton(title: page.asking == item.path ? "Asking Hugging Face…" : newer.button) { model.getNewer(item) }
            .fixedSize()
            .disabled(page.asking != nil || model.download != nil)
            .help(model.download == nil ? newer.hint : "One download runs at a time")
            .accessibilityLabel(newer.button + ". " + name)
            .accessibilityHint(newer.hint)
    }
}
