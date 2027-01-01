import Foundation
import MasonCore

// Newer versions of the models that are here, from the same list as the app's (docs/design/model-pages.md §7).
extension CLI {
    /// Asks Hugging Face for what wasn't asked for today. It gives up after a few seconds: the list matters more.
    func lookForNewer(_ models: [LocalModel]) async {
        let updates = self.updates
        if updates.isDue(models) {
            _ = try? await busy("Looking for newer versions of your models") { _ in
                try await CLI.within(seconds: 8) { await updates.check(models) }
            }
        }
        newest = updates.all(models)
    }

    /// "Newer version available  /models update 3 gets it, 10.4 GB", or how far it is. `waiting` is read once for a list.
    func newerLine(_ model: LocalModel, _ waiting: [ComingUpdate]) -> String? {
        if let going = getting, going.isRunning, let coming = going.coming, ModelUpdates.same(coming.model, model.path) { return Term.paint(Term.dim, ModelUpdate.coming(going.progress.line)) }
        if let coming = ModelSwap.coming(model, in: waiting) { return Term.paint(Term.dim, ModelUpdate.coming(coming.pausedLine) + "  /models resume " + coming.name) }
        guard let newer = newest[model.path] else { return nil }
        let number = listed.firstIndex { $0.path == model.path }.map { " \($0 + 1)" } ?? ""
        return Term.paint(Term.accent, ModelUpdate.title) + "  " + Term.paint(Term.accent, "/models update" + number) + Term.paint(Term.dim, " gets it, " + ModelsWords.gb(newer.fetch))
    }

    /// /models update [NUMBER|NAME]: the newer version of a file, of the model in use, or of the only one that has one.
    func modelsUpdate(_ wanted: String) async throws {
        func called(_ model: LocalModel) -> String { model.displayName + (model.quantization.isEmpty ? "" : " " + model.quantization) }
        let here = ModelLibrary.look()
        if listed.isEmpty { listed = here.filter { $0.role != .projector } }
        await lookForNewer(here)
        let waiting = ModelSwap.list()
        var chosen: LocalModel?
        if !wanted.isEmpty {
            if let number = Int(wanted), number >= 1, number <= listed.count { chosen = listed[number - 1] }
            else { chosen = here.first { $0.startable && (called($0).localizedCaseInsensitiveContains(wanted) || $0.name.localizedCaseInsensitiveContains(wanted)) } }
            guard chosen != nil else { throw MasonError("No model on this computer matches \"\(wanted)\". /models lists them.") }
        } else {
            let newer = here.filter { newest[$0.path] != nil }
            chosen = newer.first { $0.path == server?.modelPath } ?? (newer.count == 1 ? newer[0] : nil)
            if chosen == nil {
                guard !newer.isEmpty else { Term.line("  " + updates.nothing(here)); return }
                Term.line("  " + Term.paint(Term.bold, ModelUpdate.title))
                for model in newer { Term.line("    " + Term.clip(called(model), 47).padding(toLength: 48, withPad: " ", startingAt: 0) + (newerLine(model, waiting) ?? "")) }
                return
            }
        }
        guard let file = chosen else { return }
        let name = called(file)
        if ModelSwap.coming(file, in: waiting) != nil, let line = newerLine(file, waiting) { Term.line("  " + line); return }
        guard let repository = ModelUpdates.repository(of: file, DownloadRecords.load(home: home)) else {
            Term.line("  " + name + Term.paint(Term.dim, " didn’t come from Hugging Face, so Mason doesn’t know of a newer one."))
            return
        }
        // An answer from this morning can't start the wrong download: the repository is read once more.
        let now: HubRepository
        do { now = try await busy("Reading \(repository)") { _ in try await Hub.files(repository) } } catch is HubGone {
            updates.learnGone(repository)
            Term.line(Term.paint(Term.yellow, "  \(repository) isn’t on Hugging Face any more."))
            return
        }
        updates.learn(now)
        guard let newer = ModelUpdates.newer(file, repository: repository, builds: now.builds, records: DownloadRecords.load(home: home), models: here) else {
            Term.line("  " + name + " is up to date.")
            return
        }
        Term.line("  " + Term.paint(Term.bold, ModelUpdate.title) + "  " + name + Term.paint(Term.dim, "  " + ModelsWords.gb(newer.fetch) + " to download. " + newer.hint))
        guard confirm("Update it?") else { return }
        if newer.place != nil {
            guard let coming = try? ModelSwap.begin(newer, of: now), try await runUpdate(coming) != nil else { return }
        } else {
            for one in newer.files { guard try await runDownload(one, from: now) != nil else { return } }
        }
        listed = []
        Term.line(Term.paint(Term.green, "  ✓ \(name) is ready.") + Term.paint(Term.dim, loaded.file(file.path) != nil && newer.place != nil ? " " + ModelUpdate.nextTime : ""))
    }

    /// Brings (or goes on with) a newer version in the foreground. Esc pauses it; returns the model's file, or nil when paused.
    func runUpdate(_ coming: ComingUpdate) async throws -> URL? {
        if let going = getting, going.isRunning { throw MasonError("\(going.name) is still downloading, and one download runs at a time. /models pause stops it.") }
        do {
            return try await busy("Downloading \(coming.name)", stop: "Esc to pause") { progress in
                let waiting = Box(false)
                return try await ModelSwap.run(coming, note: { waiting.value = $0 != nil; if let note = $0 { progress(note) } }) { done, total in
                    if !waiting.value { progress("Downloading \(coming.name) · \(total > 0 ? Int(Double(done) / Double(total) * 100) : 0)% · \(ByteText.size(done)) of \(ByteText.size(total))") }
                }
            }
        } catch is CancellationError {
            if let now = coming.now { Term.line(Term.paint(Term.yellow, "  " + now.pausedLine) + Term.paint(Term.dim, " · /models resume continues it · /models cancel deletes it")) }
            return nil
        } catch let error as MasonError where (coming.now?.received ?? 0) > 0 {
            throw MasonError(error.description + " /models resume tries again.")
        }
    }

    // MARK: paused downloads, updates among them

    typealias Paused = (download: PartialDownload, target: URL, received: Int64)

    /// Every paused download, and the updates that wait to go on.
    func pausedDownloads() -> [Paused] {
        PartialDownloads.list() + ModelSwap.list().map { ($0.download, $0.note, $0.received) }
    }
    func pausedUpdate(_ item: Paused) -> ComingUpdate? { ModelSwap.list().first { $0.note == item.target } }
    func pausedLine(_ item: Paused) -> String {
        pausedUpdate(item).map { ModelUpdate.coming($0.pausedLine) } ?? PartialDownloads.pausedLine(received: item.received, total: item.download.build.bytes)
    }
}
