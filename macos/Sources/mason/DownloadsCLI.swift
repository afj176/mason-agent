import Foundation
import MasonCore

// Paused downloads and Thinking in the command line, with the Models page's words (docs/design/models-page.md).
// A download runs in the foreground here: Esc pauses it and keeps its bytes; /models resume continues it, also after
// mason or the app restarts; /models cancel deletes it.
extension CLI {
    /// /models pause [NAME]: what is paused. A download that is running is paused with Esc.
    func modelsPaused(_ argument: String) {
        let paused = PartialDownloads.list()
        guard !paused.isEmpty else {
            Term.line(Term.paint(Term.dim, "  No download is paused. Press Esc while a download runs to pause it."))
            return
        }
        if !argument.isEmpty, PartialDownloads.find(argument, in: paused) == nil { Term.line(Term.paint(Term.yellow, "  No paused download matches \"\(argument)\".")) }
        Term.line()
        for (index, item) in paused.enumerated() {
            Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.paint(Term.bold, item.download.name))" + Term.paint(Term.dim, "  " + PartialDownloads.pausedLine(received: item.received, total: item.download.bytes) + " · " + item.download.file))
        }
        Term.line(Term.paint(Term.dim, "  /models resume [NAME] continues one · /models cancel [NAME] deletes it."))
    }

    /// /models resume [NAME]: continues a paused download from the bytes already here, at the revision it began at.
    func modelsResume(_ argument: String) async throws {
        let paused = PartialDownloads.list()
        guard !paused.isEmpty else { Term.line(Term.paint(Term.dim, "  No download is paused.")); return }
        guard let item = PartialDownloads.find(argument, in: paused) else {
            if argument.isEmpty { modelsPaused(""); return }
            throw MasonError("No paused download matches \"\(argument)\". /models pause lists them.")
        }
        Term.line("  " + Term.paint(Term.bold, item.download.name) + Term.paint(Term.dim, " · " + PartialDownloads.pausedLine(received: item.received, total: item.download.bytes)))
        _ = try await runDownload(item.download.build, from: item.download.hubRepository)
    }

    /// /models cancel [NAME]: deletes a paused download.
    func modelsCancelDownload(_ argument: String) throws {
        let paused = PartialDownloads.list()
        guard !paused.isEmpty else { Term.line(Term.paint(Term.dim, "  No download is paused.")); return }
        guard let item = PartialDownloads.find(argument, in: paused) else {
            if argument.isEmpty { modelsPaused(""); return }
            throw MasonError("No paused download matches \"\(argument)\". /models pause lists them.")
        }
        PartialDownloads.discard(item.target)
        Term.line(Term.paint(Term.dim, "  Cancelled \(item.download.name); its \(ModelsWords.gb(item.received)) were deleted."))
    }

    /// Downloads (or resumes) one build in the foreground. Esc pauses it; returns the file, or nil when paused.
    func runDownload(_ build: HubBuild, from repository: HubRepository) async throws -> URL? {
        do {
            return try await busy("Downloading \(build.file)", stop: "Esc to pause") { progress in
                try await Hub.download(build, from: repository) { done, total in
                    progress("Downloading \(build.file) · \(total > 0 ? Int(Double(done) / Double(total) * 100) : 0)% · \(ByteText.size(done)) of \(ByteText.size(total))")
                }
            }
        } catch is CancellationError {
            let target = PartialDownloads.target(build.file, repository: repository.id)
            Term.line(Term.paint(Term.yellow, "  " + PartialDownloads.pausedLine(received: PartialDownloads.received(target), total: build.bytes))
                      + Term.paint(Term.dim, " · /models resume continues it · /models cancel deletes it"))
            return nil
        }
    }

    // MARK: Thinking

    /// /thinking [off|on|planning]: Thinking for the model in use, saved for that model. Off takes effect when the
    /// model starts again; On and On for planning only switch per request.
    func thinkingCommand(_ argument: String) async throws {
        guard let endpoint else { throw MasonError("No model is running. /models start NUMBER loads one.") }
        // Thinking is kept per model file, so it is set for a model this session started.
        guard let running = server, running.endpoint.url == endpoint.url else {
            throw MasonError("Thinking is set for models Mason starts. /models start NUMBER loads one.")
        }
        let key = ModelRecords.key(file: running.model.path)
        let declared = ModelAbilities.cached(key, home: home)?.reasoning == true || ModelAbilities.fromFile(running.model, home: home).reasoning == true
        guard declared else { Term.line(Term.paint(Term.dim, "  \(running.model.name) does not declare thinking.")); return }
        let current = ModelThinking.saved(file: running.model.path, home: home)
        guard !argument.isEmpty else {
            Term.line("  Thinking: " + current.words + Term.paint(Term.dim, "  ·  /thinking off|on|planning"))
            return
        }
        guard let chosen = ModelThinking(words: argument) else { throw MasonError("Use /thinking off, on or planning.") }
        try ModelThinking.save(chosen, file: running.model.path, home: home)
        Term.line(Term.paint(Term.dim, "  Thinking: " + chosen.words + (chosen.hint.isEmpty ? "" : " · " + chosen.hint)))
        if ModelThinking.needsRestart(from: current, to: chosen) {
            Term.line(Term.paint(Term.dim, "  It applies when \(running.model.name) starts again: /models start \(running.model.name)"))
        }
    }
}
