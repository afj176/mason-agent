import Foundation

// Steps in the thread (docs/design/steps-and-rewind.md §2): the "Worked …" line opens into one row per step, and each
// row opens in place under itself. There is no Moments feed any more; what it used to work out for its cards lives here.

/// One step of a run, as a row under the "Worked …" line: a glyph, a label and a detail on the right.
public struct StepRow: Equatable, Identifiable, Sendable {
    public var id: String { "s\(first)" }
    public let kind: ActivitySceneKind
    /// Where the step's calls start in the turn's calls, and how many there are.
    public let first: Int
    public let count: Int
    public var indices: Range<Int> { first..<(first + count) }
    /// "◔" read, "✎" edit, ">_" command, "◎" page, "·" anything else.
    public let glyph: String
    /// "Read 3 files", "Created style.css", "Ran npx html-validate *.html", "Checked in a browser".
    public let label: String
    /// Quiet text after the label: "index.html, README.md, package.json".
    public let detail: String
    /// The figure on the right: "+19", "Finished", "5 pages · 12 clicks tried · no errors".
    public let figure: String
    /// The figure is a count of added lines, shown green.
    public let figureIsAdded: Bool
    public let failed: Bool
}

/// What a step row shows when it is opened in place.
public enum StepOpened: Equatable {
    /// One file created or edited: its first changed lines, how many more there are and the file, for "Open in Changes".
    case diff(path: String, lines: [DiffLine], more: Int)
    /// Several files: each with its counts.
    case files([StepFile])
    /// A command: its command line, the last lines of its output and how it ended.
    case command(line: String, output: [String], status: String, failed: Bool)
    /// Reads: the files read and the searches made.
    case reads([String])
    /// A browser check: pages, clicks, errors found.
    case page([String])
    /// Anything else: what it said.
    case text([String])
    /// Computer use: one line per action, each with its screenshot when one was saved.
    case computer([ComputerStep])
}

/// One file of a step that edited several, with its counts.
public struct StepFile: Equatable, Sendable {
    public let path: String
    public let added: Int
    public let removed: Int
}

/// An entry of the opened "Worked …" line: the thinking, what the model said between steps, or a step.
public enum StepEntry: Equatable, Sendable {
    case thought(Double)
    case note(String)
    case step(StepRow)
    /// A muted line where the conversation was compacted: "Context compacted · 26k → 14k".
    case marker(String)
}

public enum Steps {
    /// How many diff lines an edit shows opened, before "N more lines · Open in Changes".
    public static let diffLines = 6
    /// How many output lines a command shows opened.
    public static let outputLines = 12
    /// The most lines anything shows with "Show full step details" on.
    public static let fullLines = 400

    // MARK: Rows

    /// The rows of a turn's calls, with what the model said between them, in order.
    public static func entries(_ turn: Turn, activities: [Activity]) -> [StepEntry] {
        var entries: [StepEntry] = []
        if let thought = turn.thought, thought > 0 { entries.append(.thought(thought)) }
        let notes = turn.notes ?? [], marks = turn.compacted ?? []
        var used = 0, marked = 0
        for row in rows(activities, changes: turn.changes) {
            let position = turn.firstActivity + row.first
            while marked < marks.count, marks[marked].at <= position { entries.append(.marker(marks[marked].line)); marked += 1 }
            while used < notes.count, notes[used].at <= position { entries.append(.note(notes[used].text)); used += 1 }
            entries.append(.step(row))
        }
        while marked < marks.count { entries.append(.marker(marks[marked].line)); marked += 1 }
        while used < notes.count { entries.append(.note(notes[used].text)); used += 1 }
        return entries
    }

    /// One row per scene: consecutive reads are one row, consecutive edits one row, and so on.
    public static func rows(_ activities: [Activity], changes: [FileChange]) -> [StepRow] {
        ActivityScenes.group(activities).map { row($0, activities, changes: changes) }
    }

    static func names(_ paths: [String], limit: Int = 5, dropExtension: Bool = false) -> String {
        let shown = paths.prefix(limit).map { path -> String in
            let name = (path as NSString).lastPathComponent
            return dropExtension ? (name as NSString).deletingPathExtension : name
        }
        return shown.joined(separator: ", ") + (paths.count > limit ? " +\(paths.count - limit) more" : "")
    }

    static func distinctPaths(_ calls: [Activity]) -> [String] {
        var seen: Set<String> = [], ordered: [String] = []
        for call in calls { if let path = ActivityScenes.path(of: call), seen.insert(path.lowercased()).inserted { ordered.append(path) } }
        return ordered
    }

    static func isPage(_ path: String) -> Bool { ["html", "htm"].contains((path as NSString).pathExtension.lowercased()) }

    public static func row(_ scene: ActivityScene, _ activities: [Activity], changes: [FileChange]) -> StepRow {
        let calls = scene.indices.filter { $0 < activities.count }.map { activities[$0] }
        let failed = ActivityScenes.failed(scene, activities)
        // "Allowed by Full access" or "Denied by project rule · git push" where Mason answered the step's ask itself.
        let allowed = calls.compactMap(\.allowedBy).last
        func make(_ glyph: String, _ label: String, _ detail: String, _ figure: String, added: Bool = false) -> StepRow {
            let shown = allowed.map { detail.isEmpty ? $0 : detail + " · " + $0 } ?? detail
            return StepRow(kind: scene.kind, first: scene.first, count: scene.count, glyph: glyph, label: label, detail: shown, figure: figure, figureIsAdded: added, failed: failed)
        }
        switch scene.kind {
        case .read:
            return make("◔", ActivityScenes.label(scene, activities), names(distinctPaths(calls.filter { !ActivityScenes.isSearch($0.tool) })), "")
        case .edit:
            let paths = distinctPaths(calls)
            let found = paths.compactMap { ActivityScenes.change(for: $0, in: changes) }
            let created = !found.isEmpty && found.count == paths.count && found.allSatisfy(\.created)
            let verb = created ? "Created" : "Edited"
            let counts = found.map(ActivityScenes.lineCounts)
            let added = counts.reduce(0) { $0 + $1.added }, removed = counts.reduce(0) { $0 + $1.removed }
            let figure = found.isEmpty ? "" : "+\(added)" + (removed > 0 ? " −\(removed)" : "")
            if paths.count == 1 { return make("✎", verb + " " + (paths[0] as NSString).lastPathComponent, "", figure, added: true) }
            let pages = !paths.isEmpty && paths.allSatisfy(isPage)
            let label = verb + " " + ActivityScenes.plural(paths.count, pages ? "page" : "file", pages ? "pages" : "files")
            return make("✎", label, names(paths, dropExtension: pages), figure, added: true)
        case .command:
            let last = calls.last
            var figure = "Finished"
            if let last {
                let summary = ActivityScenes.command(last)
                if ActivityScenes.failed(last) { figure = last.state == .denied ? last.refusedBy == nil ? "Declined" : "" : "Failed" }
                else if let exit = summary.exitCode, exit != 0 { figure = "Exit \(exit)" }
                else if let bad = summary.failed, bad > 0 { figure = "\(bad) failed" + (summary.passed.map { " · \($0) passed" } ?? "") }
                else if let good = summary.passed { figure = "\(good) passed" }
                else if last.state == .running { figure = "Running" }
            }
            return make(">_", ActivityScenes.label(scene, activities), "", figure)
        case .page:
            if calls.contains(where: { ActivityScenes.computerTools.contains($0.tool) }) {
                let steps = calls.reduce(0) { $0 + ($1.computer?.count ?? 0) }
                let app = calls.compactMap(\.app).last ?? "the computer"
                return make("◎", ComputerWords.used(app, steps: steps), "", failed ? "Failed" : "")
            }
            return make("◎", "Checked in a browser", "", pageFigure(calls))
        case .other:
            let label = calls.count == 1 ? sentence(Activity.label(calls[0].tool)) : ActivityScenes.label(scene, activities)
            return make("·", label, calls.count == 1 ? clip(calls[0].subject, 60) : "", failed ? "Failed" : "")
        }
    }

    /// "5 pages · 12 clicks tried · no errors".
    static func pageFigure(_ calls: [Activity]) -> String {
        let pages = Set(calls.map { $0.subject.trimmingCharacters(in: .whitespaces).lowercased() }.filter { !$0.isEmpty }).count
        let clicks = calls.reduce(0) { $0 + ($1.clicked?.count ?? 0) }
        let errors = calls.filter(ActivityScenes.failed).count
        var parts = [ActivityScenes.plural(max(1, pages), "page", "pages")]
        if clicks > 0 { parts.append(ActivityScenes.plural(clicks, "click tried", "clicks tried")) }
        parts.append(errors == 0 ? "no errors" : ActivityScenes.plural(errors, "error", "errors"))
        return parts.joined(separator: " · ")
    }

    static func clip(_ text: String, _ limit: Int) -> String {
        let line = text.replacingOccurrences(of: "\n", with: " ").trimmingCharacters(in: .whitespaces)
        return line.count > limit ? String(line.prefix(limit - 1)) + "…" : line
    }

    // MARK: Opened in place

    /// What a row shows opened. `full` is "Show full step details": every line instead of the first few.
    public static func opened(_ row: StepRow, _ activities: [Activity], changes: [FileChange], full: Bool = false) -> StepOpened {
        let calls = row.indices.filter { $0 < activities.count }.map { activities[$0] }
        switch row.kind {
        case .edit:
            let paths = distinctPaths(calls)
            if paths.count == 1, let change = ActivityScenes.change(for: paths[0], in: changes), !change.isOpaque {
                let all = Diff.lines(before: change.created ? nil : change.before, after: change.deleted ? "" : change.after).filter { $0.kind != .same }
                let limit = full ? fullLines : diffLines
                return .diff(path: change.path, lines: Array(all.prefix(limit)), more: max(0, all.count - limit))
            }
            return .files(paths.map { path in
                let counts = ActivityScenes.change(for: path, in: changes).map(ActivityScenes.lineCounts) ?? (added: 0, removed: 0)
                return StepFile(path: path, added: counts.added, removed: counts.removed)
            })
        case .command:
            guard let last = calls.last else { return .text([]) }
            let summary = ActivityScenes.command(last)
            var lines = summary.output.split(separator: "\n", omittingEmptySubsequences: false).map(String.init)
            while lines.last?.trimmingCharacters(in: .whitespaces).isEmpty == true { lines.removeLast() }
            let output = Array(lines.suffix(full ? fullLines : outputLines))
            let failed = Steps.commandFailed(last)
            let status: String
            if last.state == .denied { status = last.refusedBy ?? "Declined" }
            else if let exit = summary.exitCode { status = exit == 0 ? "Finished · exit 0" : "Exit \(exit)" }
            else { status = failed ? "Failed" : last.state == .running ? "Running" : "Finished" }
            return .command(line: "$ " + ActivityScenes.commandLine(last.subject), output: output, status: status, failed: failed)
        case .read:
            return .reads(calls.map { call in
                ActivityScenes.isSearch(call.tool) && ActivityScenes.path(of: call) == nil ? "Searched “\(clip(call.subject, 60))”" : (ActivityScenes.path(of: call) ?? call.subject)
            }.reduce(into: [String]()) { if !$0.contains($1) { $0.append($1) } })
        case .page where calls.contains(where: { ActivityScenes.computerTools.contains($0.tool) }):
            let steps = calls.flatMap { $0.computer ?? [] }
            return .computer(Array(steps.prefix(full ? fullLines : 40)))
        case .page:
            var lines: [String] = []
            for call in calls {
                var line = clip(call.subject, 80)
                if let clicked = call.clicked, !clicked.isEmpty { line += " · clicked " + clicked.prefix(full ? 40 : 6).joined(separator: ", ") }
                if ActivityScenes.failed(call) { line += " · " + clip(call.result, 80) }
                lines.append(line)
            }
            lines.append(pageFigure(calls))
            return .page(lines)
        case .other:
            let text = calls.map { $0.result }.joined(separator: "\n")
            return .text(Array(text.split(separator: "\n").map(String.init).prefix(full ? fullLines : 6)))
        }
    }

    // MARK: Words shared with the result card and helpers

    /// A label with a capital first letter, for a quiet line.
    public static func sentence(_ label: String) -> String {
        guard let first = label.first else { return label }
        return first.uppercased() + label.dropFirst()
    }

    /// How many lines a file has.
    public static func lineCount(_ text: String) -> Int {
        let breaks = text.reduce(0) { $0 + ($1 == "\n" ? 1 : 0) }
        return breaks + (text.isEmpty || text.hasSuffix("\n") ? 0 : 1)
    }

    /// A command that failed, exited with a code other than 0 or reported failing tests.
    public static func commandFailed(_ call: Activity) -> Bool {
        let summary = ActivityScenes.command(call)
        return ActivityScenes.failed(call) || (summary.exitCode ?? 0) != 0 || (summary.failed ?? 0) > 0
    }
}

/// Facts the session's header chips show: an open pull request and the project's running background tasks.
public enum SessionChips {
    /// The pull request's address when the project's delivery draft has been published, otherwise nil.
    public static func pullRequest(_ draft: DeliveryDraft?) -> String? {
        guard let url = draft?.url?.trimmingCharacters(in: .whitespacesAndNewlines), !url.isEmpty else { return nil }
        return url
    }

    /// How many background tasks are starting, running or waiting for an approval.
    public static func activeTasks(_ statuses: [TaskStatus]) -> Int { statuses.filter(\.active).count }

    /// "2 background", or nil when none is running.
    public static func backgroundLabel(_ active: Int) -> String? { active > 0 ? "\(active) background" : nil }
}
