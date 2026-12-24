import Foundation
import MasonCore

// `/design` in mason (docs/design/design-tools.md §5, board E): the frames with their sizes, the hand-off to Mason
// Agent, a design system, variants and exports. Pictures and exports go to the project's .mason/out.

extension CLI {
    var outFolder: URL { get throws { try workspace.resolve(".mason/out") } }

    /// The frames the run just drew, each with its picture saved as .mason/out/{name}.png (nil when none was made).
    func drawnFrames(turnsBefore: Int) async -> [(frame: DesignFrame, picture: String?)] {
        guard session.turns.count > turnsBefore, let turn = session.turns.last else { return [] }
        let state = DesignState.load(workspace, home: home)
        let frames = DesignCard.framesWritten(turn, state: state)
        var drew: [(frame: DesignFrame, picture: String?)] = []
        for frame in frames {
            let name = DesignExport.stem(frame.path) + ".png"
            var shown: String?
            if let folder = try? outFolder, let data = try? await DesignRender.picture(workspace, frame: frame) {
                try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                if (try? data.write(to: folder.appendingPathComponent(name), options: .atomic)) != nil { shown = ".mason/out/" + name }
            }
            drew.append((frame, shown))
        }
        return drew
    }

    /// `Saved .mason/out/reply-N.svg` for each finished ```svg block of the reply.
    func savedReplyPictures(_ turn: Turn?) -> [String] {
        guard let turn else { return [] }
        return DesignInline.blocks(turn.answer).filter { $0.kind == .svg && $0.complete }.compactMap { block in
            (try? DesignInline.saveSVG(block, workspace: workspace)).map { DesignWords.saved(($0 as NSString).lastPathComponent) }
        }
    }

    func design(_ rest: String) async throws {
        func say(_ text: String) { for line in text.split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) } }
        let state = DesignState.load(workspace, home: home)
        switch DesignCommand.parse(rest) {
        case .list:
            say(DesignCommand.listing(state))
        case .new:
            // A short numbered prompt with the Start a design panel's choices (design-live.md §6); without a terminal
            // to answer it, the next line starts as `Design ` as before (run-fixes.md §6).
            guard Term.interactive else {
                Term.line(Term.paint(Term.dim, "  " + DesignWords.startDraft + "… " + DesignWords.startPlaceholder))
                typeAhead = DesignWords.startDraft
                session.designNext = true
                return
            }
            var picked: [String] = []
            for question in DesignStart.questions(state) {
                var answer: String?
                while answer == nil {
                    Term.write("  " + DesignStart.line(question) + "  › ")
                    answer = DesignStart.pick(readLine() ?? "", from: question.options)
                    if answer == nil { Term.line(Term.paint(Term.dim, "  Type a number from 1 to \(question.options.count), or Enter for the first.")) }
                }
                picked.append(answer!)
            }
            // Make one first: the design system is made before anything is drawn.
            if picked[2] == DesignWords.makeOneFirst { await send(DesignWords.makeSystemRequest); return }
            Term.write("  " + DesignWords.describeIt + ": " + Term.paint(Term.dim, DesignWords.describePlaceholder) + "\n  › ")
            let described = readLine() ?? ""
            let choices = DesignStartChoices(what: picked[0], look: picked[1], system: picked[2] == DesignWords.noneYet ? nil : picked[2])
            session.designNext = true
            await send(DesignStart.request(choices, describe: described))
        case .help(let text):
            say(text)
        case .review(let words):
            // The proposal read from the project: keep or drop each item, then Done writes only kept ones (design-live.md §4).
            guard DesignProposal.exists(workspace) else { say("No design system waits for review. Make one with /design system."); return }
            if words.lowercased() == "done" {
                let written = try DesignProposal.finish(&session, workspace: workspace)
                try store.save(session)
                say(written.isEmpty ? DesignWords.onlyKept : "Wrote " + written.joined(separator: ", ") + ".")
                return
            }
            if !words.isEmpty {
                guard DesignProposal.choose(words, session: &session, workspace: workspace) else { say("Use /design review keep N, drop N, keep all or done."); return }
                try store.save(session)
            }
            say(DesignProposal.listing(workspace, session: session))
        case .open(let name):
            guard let frame = state.find(name) else { throw MasonError("\(name) is not a frame in design/. /design lists them.") }
            try openInApp(frame: frame)
            say(DesignWords.opened(frame.name))
        case .system:
            await send(DesignWords.makeSystemRequest)
        case .variants(let name, let count):
            guard let frame = state.find(name) else { throw MasonError("\(name) is not a frame in design/. /design lists them.") }
            say(DesignWords.variantsHeader(frame.name) + " · " + DesignWords.helpers(count))
            await send(DesignWords.variantsHeader(frame.name), variants: (frame.path, count))
        case .export(let name, let format):
            let frames = DesignCommand.frames(name, state: state)
            guard !frames.isEmpty else { throw MasonError("\(name) is not a frame or a deck in design/. /design lists them.") }
            let saved = try await busy("Exporting") { _ in try await DesignExport.export(self.workspace, frames: frames, format: format, to: self.outFolder) }
            for file in saved.files { say(DesignWords.saved(file.lastPathComponent, pages: saved.pages)) }
        }
    }

    /// `/design open NAME`: saves this session, exports it with the session transfer, and starts or activates Mason
    /// Agent with `--open-session FILE --design FRAME` (§9.4). A running app hears it through a distributed notification.
    func openInApp(frame: DesignFrame) throws {
        try store.save(session)
        let file = try DesignHandOff.export(session, home: home)
        // The app opens the session when it works in it, and this terminal takes it back for its next request
        // (docs/design/review-fixes.md §14).
        store.leave()
        #if os(macOS)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        process.arguments = ["-b", DesignHandOff.bundleIdentifier, "--args"] + DesignHandOff.arguments(file: file.path, frame: frame.path)
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
        try process.run()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { throw MasonError("Mason Agent could not be opened. It comes with mason; open it once from Applications.") }
        handedOff = session.id
        DistributedNotificationCenter.default().postNotificationName(Notification.Name(DesignHandOff.notification), object: file.path,
                                                                     userInfo: ["design": frame.path], deliverImmediately: true)
        #else
        throw MasonError("Mason Agent could not be opened from here.")
        #endif
    }
}
