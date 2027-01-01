import Foundation
import MasonCore

// Paused downloads and Thinking in the command line, with the Models page's words (docs/design/models-page.md).
// A download runs in the foreground here: Esc pauses it and keeps its bytes; /models resume continues it, also after
// mason or the app restarts; /models cancel deletes it.
extension CLI {
    /// /models pause [NAME]: what is paused. A download that is running is paused with Esc.
    func modelsPaused(_ argument: String) {
        if let going = getting, going.isRunning, argument.isEmpty || going.matches(argument) { stopGettingNow(going); return }
        let paused = pausedDownloads()
        guard !paused.isEmpty else {
            Term.line(Term.paint(Term.dim, "  No download is paused. Press Esc while a download runs to pause it."))
            return
        }
        if !argument.isEmpty, PartialDownloads.find(argument, in: paused) == nil { Term.line(Term.paint(Term.yellow, "  No paused download matches \"\(argument)\".")) }
        Term.line()
        for (index, item) in paused.enumerated() {
            Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.paint(Term.bold, item.download.name))" + Term.paint(Term.dim, "  " + pausedLine(item) + " · " + item.download.file))
        }
        Term.line(Term.paint(Term.dim, "  /models resume [NAME] continues one · /models cancel [NAME] deletes it."))
    }

    /// /models resume [NAME]: continues a paused download from the bytes already here, at the revision it began at.
    func modelsResume(_ argument: String) async throws {
        let paused = pausedDownloads()
        guard !paused.isEmpty else { Term.line(Term.paint(Term.dim, "  No download is paused.")); return }
        guard let item = PartialDownloads.find(argument, in: paused) else {
            if argument.isEmpty { modelsPaused(""); return }
            throw MasonError("No paused download matches \"\(argument)\". /models pause lists them.")
        }
        Term.line("  " + Term.paint(Term.bold, item.download.name) + Term.paint(Term.dim, " · " + pausedLine(item)))
        if let coming = pausedUpdate(item) {
            if try await runUpdate(coming) != nil { listed = []; Term.line(Term.paint(Term.green, "  ✓ \(coming.name) is ready.")) }
            return
        }
        _ = try await runDownload(item.download.build, from: item.download.hubRepository)
    }

    /// /models cancel [NAME]: deletes a paused download.
    func modelsCancelDownload(_ argument: String) throws {
        if let going = getting, going.isRunning { throw MasonError("\(going.name) is still downloading. /models pause stops it, then /models cancel deletes it.") }
        let paused = pausedDownloads()
        guard !paused.isEmpty else { Term.line(Term.paint(Term.dim, "  No download is paused.")); return }
        guard let item = PartialDownloads.find(argument, in: paused) else {
            if argument.isEmpty { modelsPaused(""); return }
            throw MasonError("No paused download matches \"\(argument)\". /models pause lists them.")
        }
        if let coming = pausedUpdate(item) { ModelSwap.discard(coming) } else { PartialDownloads.discard(item.download.build, repository: item.download.repository) }
        Term.line(Term.paint(Term.dim, "  Cancelled \(item.download.name); its \(ModelsWords.gb(item.received)) were deleted."))
    }

    /// Downloads (or resumes) one build in the foreground. Esc pauses it; returns the file, or nil when paused.
    func runDownload(_ build: HubBuild, from repository: HubRepository) async throws -> URL? {
        if let going = getting, going.isRunning { throw MasonError("\(going.name) is still downloading, and one download runs at a time. /models pause stops it.") }
        // An earlier version of it that Mason downloaded stays whole until all of this one is here.
        if let update = ModelSwap.replacing(build, reader: nil, of: repository) { return try await runUpdate(ModelSwap.begin(update, of: repository)) }
        do {
            return try await busy("Downloading \(build.file)", stop: "Esc to pause") { progress in
                // While nothing arrives the line says only why: behind a long file name it would be cut off.
                let waiting = Box(false)
                return try await Hub.download(build, from: repository, note: { waiting.value = $0 != nil; if let note = $0 { progress(note) } }) { done, total in
                    if !waiting.value { progress("Downloading \(build.file) · \(total > 0 ? Int(Double(done) / Double(total) * 100) : 0)% · \(ByteText.size(done)) of \(ByteText.size(total))") }
                }
            }
        } catch is CancellationError {
            Term.line(Term.paint(Term.yellow, "  " + PartialDownloads.pausedLine(received: PartialDownloads.received(build, repository: repository.id), total: build.bytes))
                      + Term.paint(Term.dim, " · /models resume continues it · /models cancel deletes it"))
            return nil
        } catch let error as MasonError where PartialDownloads.received(build, repository: repository.id) > 0 {
            throw MasonError(error.description + " /models resume tries again.")
        }
    }

    // MARK: Thinking

    /// /thinking [auto|off|low|medium|high]: how much the model thinks in this session. It is sent with each request
    /// and never reloads the model.
    func thinkingCommand(_ argument: String) async throws {
        guard !argument.isEmpty else {
            Term.line(ThinkingLevel(saved: session.reasoning).line(code: true) + Term.paint(Term.dim, "  ·  /thinking auto|off|low|medium|high"))
            return
        }
        guard let level = ThinkingLevel(typed: argument) else { throw MasonError("Use /thinking \(ThinkingLevel.choices).") }
        session.reasoning = level.saved
        try store.save(session)
        Term.line(level.line(code: true))
        if level != .auto, let endpoint, let client = try? OpenAIClient(endpoint), await !ModelAbilities.thinks(client, home: home) {
            Term.line(Term.paint(Term.dim, "  \(endpointName) doesn't say that it thinks, so this may change nothing."))
        }
    }
}

extension ThinkingLevel {
    func line(code: Bool) -> String { "  " + chip + Term.paint(Term.dim, " · " + hint(code: code)) }
}
