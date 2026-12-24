import Foundation

// What the host (the app or `mason`) starts itself for Design: variant helpers on the same model, and the `/design`
// command's words. design-tools.md §4.5, §5 and §9.3.

extension Agent {
    /// Variants (§4.5): the host starts one helper per variant on the same model, side by side, each writing
    /// name.vN.html. They show as helper steps of one request in the session, as delegate_task's do, and the files they
    /// write are that request's changes, so Changes and Undo cover them.
    public func designVariants(_ session: inout Session, frame: String, count: Int, direction: String) async {
        defer { store.flush() }
        func fail(_ text: String) {
            session.state = "Failed"; session.detail = text; session.ending = RunEnding(code: "failed")
        }
        guard let workspace = try? Workspace(path: session.workspace) else { fail("The project folder \(session.workspace) is no longer available."); return }
        if session.askOnly || session.permission == .readOnly { fail(AccessLevel.needsChanges("Variants")); return }
        let state = DesignState.load(workspace, home: settingsHome)
        guard let picked = state.find(frame) else { fail("\(frame) is not a frame in design/."); return }
        let original = picked.variantOf.flatMap { state.frame($0) } ?? picked
        let way = direction.trimmingCharacters(in: .whitespacesAndNewlines)
        let existing = (try? workspace.files(under: state.root, limit: 5000).paths) ?? []
        let files = DesignVariants.files(for: original.path, count: max(2, min(4, count)), existing: existing)
        var turn = Turn(request: DesignWords.variantsHeader(original.name) + (way.isEmpty ? "" : " · " + way), firstActivity: session.activities.count)
        turn.started = Date()
        turn.firstMessage = session.messages.count
        session.turns.append(turn)
        session.state = "Running"; session.detail = ""; session.ending = nil
        let base = session
        var jobs: [(task: String, file: String, activity: Activity)] = []
        for (index, file) in files.enumerated() {
            let task = DesignVariants.task(frame: original.path, file: file, index: index + 1, of: files.count, direction: way)
            let activity = Activity(tool: "delegate_task", subject: HelperWords.firstLine(task), state: .running, result: "")
            session.activities.append(activity)
            emit(.activityStarted(activity))
            jobs.append((task, file, activity))
        }
        persist(session)
        let parent = self
        let results = await withTaskGroup(of: (Int, Session, Activity.State, String, HelperTrace?).self) { group -> [(Int, Session, Activity.State, String, HelperTrace?)] in
            for (index, job) in jobs.enumerated() {
                group.addTask {
                    // Each helper has a host agent of its own, so their reads and writes are not mixed.
                    let host = Agent(store: parent.store, model: parent.model, approve: parent.approve, emit: parent.emit)
                    host.choose = parent.choose
                    // They are made for one request: what the user declined for one variant is declined for the others.
                    host.runAnswers = parent.runAnswers
                    host.stepLimit = parent.stepLimit; host.timeLimit = parent.timeLimit
                    host.computer = parent.computer
                    host.webTransport = parent.webTransport; host.webResolve = parent.webResolve
                    host.hooksNeedSandbox = parent.hooksNeedSandbox
                    host.userHome = parent.userHome; host.trustHome = parent.trustHome
                    host.visionPinned = parent.visionPinned
                    var copy = base
                    do {
                        let (state, result, trace) = try await host.delegate(["task": job.task, "files": [job.file]], workspace: workspace, session: &copy, activity: job.activity)
                        return (index, copy, state, result, trace)
                    } catch {
                        return (index, copy, .failed, (error as? MasonError)?.description ?? error.localizedDescription, nil)
                    }
                }
            }
            var all: [(Int, Session, Activity.State, String, HelperTrace?)] = []
            for await result in group { all.append(result) }
            return all.sorted { $0.0 < $1.0 }
        }
        let last = session.turns.count - 1
        var done = 0
        for (index, copy, state, result, trace) in results {
            for change in copy.turns.last?.changes ?? [] where !session.turns[last].changes.contains(where: { $0.path == change.path }) {
                session.turns[last].changes.append(change)
            }
            var activity = jobs[index].activity
            activity.state = state; activity.result = result; activity.helper = trace
            if let at = session.activities.firstIndex(where: { $0.id == activity.id }) { session.activities[at] = activity }
            emit(.activityFinished(activity))
            if state == .completed { done += 1 }
        }
        session.turns[last].finished = Date()
        let written = session.turns[last].changes.map(\.path)
        session.turns[last].answer = written.isEmpty ? "No variant was written." : DesignWords.variantsHeader(original.name) + ": " + written.joined(separator: ", ") + "."
        if Task.isCancelled {
            session.state = "Stopped"; session.ending = RunEnding(code: "stopped", kept: Agent.keptFiles(session.turns[last]))
        } else {
            session.state = done > 0 ? "Completed" : "Failed"
            session.detail = done == results.count ? "" : "\(results.count - done) of \(results.count) helpers did not finish."
            session.ending = RunEnding(code: done > 0 ? "done" : "failed", kept: Agent.keptFiles(session.turns[last]))
        }
        DesignHub.shared.post(workspace: session.workspace, paths: written)
        persist(session)
    }
}

/// `/design` in `mason` and in the app's message box (§5, board E).
public enum DesignCommand: Equatable {
    case list
    /// `/design new`: the message box (or the command line) reads `Design `, marked as design work (run-fixes.md §6).
    case new
    case open(String)
    case system
    case variants(String, Int)
    case export(String, DesignExport.Format)
    case help(String)
    /// `/design review [keep N | drop N | keep all | done]`: the design system read from the project (design-live.md §4).
    case review(String)

    public static func parse(_ rest: String) -> DesignCommand {
        let words = rest.split(separator: " ").map(String.init)
        guard let verb = words.first?.lowercased() else { return .list }
        switch verb {
        case "review": return .review(words.dropFirst().joined(separator: " "))
        case "new" where words.count == 1: return .new
        case "open" where words.count == 2: return .open(words[1])
        case "system" where words.count == 1: return .system
        case "variants" where words.count == 3:
            guard let count = Int(words[2]), (2...4).contains(count) else { return .help("Use /design variants NAME N, with N from 2 to 4.") }
            return .variants(words[1], count)
        case "variants" where words.count == 2: return .variants(words[1], 3)
        case "export" where words.count == 3:
            guard let format = DesignExport.format(words[2]) else { return .help("Use /design export NAME png|pdf|svg|html.") }
            return .export(words[1], format)
        default: return .help(DesignWords.helpRow)
        }
    }

    /// `/design`: the design system line, then the frames under the canvas's headings and in its order
    /// (design-canvas.md §5); a deck is one line, and variants come last.
    public static func listing(_ state: DesignState) -> String {
        guard state.exists else { return DesignWords.emptyTitle + ". " + DesignWords.emptyBody }
        var lines = [DesignWords.systemLine(state.system?.name)]
        let cards = DesignBoard.cards(state.frames, root: state.root, start: DesignPlay.start(state)?.path)
        let pages = Set(cards.compactMap(\.page)).count
        var shown: Set<String> = []
        for first in cards where shown.insert(first.group).inserted {
            let group = cards.filter { $0.group == first.group }
            if first.unit == "slide" {
                lines.append("  " + DesignState.name(of: (first.path as NSString).deletingLastPathComponent) + "/ · " + DesignWords.count(group.count, "slide") + " · \(first.width)×\(first.height)")
                continue
            }
            lines.append(first.group + " · " + DesignWords.count(group.count, first.unit, of: first.size != nil ? pages : 0))
            lines += group.map { "  " + DesignState.name(of: $0.path) + " · \($0.width)×\($0.height)" }
        }
        let variants = state.frames.filter { $0.variantOf != nil }
        if !variants.isEmpty { lines.append(DesignWords.variants); lines += variants.map { "  " + $0.name + " · " + $0.size } }
        if state.frames.isEmpty { lines.append("  " + DesignWords.emptyTitle) }
        return lines.joined(separator: "\n")
    }

    /// The frames `/design export NAME` means: one frame, a deck's slides, or all of them for "all".
    public static func frames(_ name: String, state: DesignState) -> [DesignFrame] {
        let given = DesignState.normalize(name).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        if given.lowercased() == "all" { return state.frames }
        if let frame = state.find(given) { return [frame] }
        let deck = given.hasPrefix(state.root + "/") ? given : state.root + "/" + given
        return state.slides(deck)
    }
}
