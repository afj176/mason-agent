import Foundation

/// The result card at the end of a run (docs/design/thread-first.md §2 and §4): one per run. Its headline comes only
/// from the checks, never from the model saying it is done. A requirement with no automatic check is for you to try:
/// it never counts as failed and never produces "0 passed". The app's card and the CLI's text both read from here, with
/// the same words as the Windows and Linux apps.
public struct RunCard: Equatable, Sendable {
    public enum State: String, Sendable { case kept, review, failed, couldntCheck, nothingChanged }
    public enum Mark: String, Sendable { case checked, failed, toTry }
    public enum Action: String, CaseIterable, Sendable {
        case seeChanges, undoRun, reviewChanges, keepAll, undoAll, commit, fixIt, reviewAnyway, openPreview
        public var title: String {
            switch self {
            case .seeChanges: return "See changes"
            case .undoRun: return "Undo run"
            case .reviewChanges: return "Review changes"
            case .keepAll: return "Keep all"
            case .undoAll: return "Undo all"
            case .commit: return "Commit…"
            case .fixIt: return "Fix it"
            case .reviewAnyway: return "Review anyway"
            case .openPreview: return "Open preview"
            }
        }
    }

    public struct Row: Equatable, Sendable {
        public var mark: Mark
        /// What was checked, or what to try, as a sentence.
        public var what: String
        /// How it was checked, short and muted at the right: "browser", "12 clicks tried". Empty for one to try.
        public var how: String
        public var expected: String?
        public var saw: String?
        /// The page a row is about, when there is one, for Try it and Open preview.
        public var page: String?
        public init(mark: Mark, what: String, how: String, expected: String? = nil, saw: String? = nil, page: String? = nil) {
            self.mark = mark; self.what = what; self.how = how; self.expected = expected; self.saw = saw; self.page = page
        }
    }

    public var state: State
    public var pose: Pose
    public var headline: String
    /// "3 checked · 1 for you to try", "3 passed", "No browser available · 5 for you to try", or empty.
    public var countLine: String
    public var files: Int
    public var added: Int
    public var removed: Int
    public var rows: [Row]
    public var actions: [Action]
    /// Each file the run changed, in the order it changed them, for the card's file list with Open
    /// (docs/design/rich-replies.md §7). Empty when the run was undone.
    public var changed: [ChangedFile] = []

    /// One changed file on the card: its path, its size and how Open shows it.
    public struct ChangedFile: Equatable, Sendable {
        public var path: String
        public var added: Int
        public var removed: Int
        /// Binary or too large to count lines; no size is shown.
        public var opaque: Bool
        /// The run deleted it, so there is nothing to open.
        public var deleted: Bool
        public init(path: String, added: Int, removed: Int, opaque: Bool = false, deleted: Bool = false) {
            self.path = path; self.added = added; self.removed = removed; self.opaque = opaque; self.deleted = deleted
        }
        /// A web page, which Open shows in Preview; any other file opens in the file viewer.
        public var isPage: Bool { ["html", "htm"].contains((path as NSString).pathExtension.lowercased()) }
    }
    /// How many files the card lists before "N more in Changes".
    public static let listedFiles = 12
    public var checked: Int { rows.filter { $0.mark == .checked }.count }
    public var failed: Int { rows.filter { $0.mark == .failed }.count }
    public var toTry: Int { rows.filter { $0.mark == .toTry }.count }
    /// The one accent button, when the state has one.
    public var primary: Action? {
        switch state {
        case .review: return .reviewChanges
        case .failed: return .fixIt
        default: return nil
        }
    }
    /// "6 files +620 −0", or empty when no file changed.
    public var filesText: String { files == 0 ? "" : "\(files) \(files == 1 ? "file" : "files") +\(added) −\(removed)" }

    // MARK: building

    /// The card for one finished run. `activities` are the run's own calls. `mode` is the session's mode for changes.
    public static func build(turn: Turn, activities: [Activity], mode: ChangesMode) -> RunCard {
        var rows = checkRows(turn) + pageRows(activities)
        // Things to try the user said look right are checked, by them.
        let confirmed = Set(turn.confirmed ?? [])
        for index in rows.indices where rows[index].mark == .toTry && confirmed.contains(rows[index].what) {
            rows[index].mark = .checked; rows[index].how = "you"
        }
        // The same sentence with the same mark shows once.
        var seen = Set<String>()
        rows = rows.filter { seen.insert($0.mark.rawValue + "\n" + $0.what).inserted }
        let changed = turn.undone ? [] : turn.changes
        var added = 0, removed = 0
        var list: [ChangedFile] = []
        for change in changed {
            if change.isOpaque { list.append(ChangedFile(path: change.path, added: 0, removed: 0, opaque: true, deleted: change.deleted)); continue }
            let counts = Diff.counts(before: change.before, after: change.deleted ? "" : change.after)
            added += counts.added; removed += counts.removed
            list.append(ChangedFile(path: change.path, added: counts.added, removed: counts.removed, deleted: change.deleted))
        }
        let files = turn.undone ? 0 : Agent.keptFiles(turn)
        let checked = rows.filter { $0.mark == .checked }.count, failed = rows.filter { $0.mark == .failed }.count, toTry = rows.filter { $0.mark == .toTry }.count
        let tryText = toTry == 0 ? "" : "\(toTry) for you to try"
        func joined(_ parts: String...) -> String { parts.filter { !$0.isEmpty }.joined(separator: " · ") }

        var card = RunCard(state: .nothingChanged, pose: .connected, headline: "Nothing changed", countLine: "", files: files, added: added, removed: removed, rows: rows, actions: [])
        card.changed = list
        if failed > 0 {
            card.state = .failed; card.pose = .needsAttention
            card.headline = "\(failed) \(failed == 1 ? "check" : "checks") failed"
            card.countLine = "\(checked) passed"
            card.actions = [.fixIt, .reviewAnyway]
        } else if files == 0 {
            card.countLine = checked == 0 && toTry == 0 ? "" : joined(checked == 0 ? "" : "\(checked) checked", tryText)
        } else if checked == 0 {
            card.state = .couldntCheck; card.pose = .runningChecks
            card.headline = "Couldn't check this one"
            card.countLine = joined(couldntReason(turn), tryText)
            card.actions = [.openPreview]
        } else if mode == .review {
            card.state = .review; card.pose = .readyToReview
            card.headline = "Ready to review"
            card.countLine = joined("\(checked) checked", tryText)
            card.actions = [.reviewChanges, .keepAll, .undoAll, .commit]
        } else {
            card.state = .kept; card.pose = .readyToReview
            card.headline = "Kept \(files) \(files == 1 ? "file" : "files")"
            card.countLine = joined("\(checked) checked", tryText)
            card.actions = [.seeChanges, .undoRun]
        }
        return card
    }

    /// Why nothing could be checked, in a few words.
    static func couldntReason(_ turn: Turn) -> String {
        if let notRun = turn.checks?.results.first(where: { $0.state == "notRun" && !$0.detail.isEmpty }) {
            if notRun.detail.contains("No Chrome, Chromium, Edge or Brave") { return "No browser available" }
            return CheckWords.notRunWhy(notRun.detail)
        }
        if turn.verification?.verdict == .notRun { return "The verify workflow needs your OK" }
        return "No automatic check for this"
    }

    /// The rows from the checks Mason worked out from the request, the project's tests and its verify workflow.
    static func checkRows(_ turn: Turn) -> [Row] {
        var rows: [Row] = []
        if let receipt = turn.checks, receipt.waiting != true {
            for result in receipt.results {
                let check = result.check, what = CheckWords.what(check)
                let page = check.kind.hasPrefix("browser_") ? CheckWords.trimPath(check.path) : nil
                switch result.state {
                case "passed":
                    let looked = result.detail.hasPrefix("checked by looking · ")
                    rows.append(Row(mark: .checked, what: what, how: looked ? "looked at" : how(check), page: page))
                case "failed":
                    rows.append(Row(mark: .failed, what: what, how: how(check), expected: CheckWords.expected(check), saw: CheckWords.saw(check, result.detail), page: page))
                default:
                    rows.append(Row(mark: .toTry, what: what, how: "", page: page))
                }
            }
            for text in receipt.unverified { rows.append(Row(mark: .toTry, what: CheckWords.sentence(text), how: "")) }
            for text in receipt.lookedAt ?? [] { rows.append(Row(mark: .checked, what: CheckWords.sentence(text), how: "looked at")) }
        }
        if let proof = turn.testProof {
            for row in CheckWords.tests(proof).rows {
                switch row.mark {
                case .passed, .looked: rows.append(Row(mark: .checked, what: row.what, how: "tests"))
                case .failed: rows.append(Row(mark: .failed, what: row.what, how: "tests", expected: row.expected, saw: row.saw))
                default: rows.append(Row(mark: .toTry, what: row.what, how: ""))
                }
            }
        }
        if let receipt = turn.verification {
            switch receipt.verdict {
            case .passed, .fixed: rows.append(Row(mark: .checked, what: "The \(receipt.workflow) workflow passes", how: "workflow"))
            case .regression, .failed:
                rows.append(Row(mark: .failed, what: "The \(receipt.workflow) workflow passes", how: "workflow", expected: "It passes" + (receipt.verdict == .regression ? ", as before" : ""),
                                saw: receipt.verdict == .regression ? "It passed before this request and fails now" : "It fails"))
            case .failingBefore: rows.append(Row(mark: .toTry, what: "The \(receipt.workflow) workflow fails, as it did before", how: ""))
            case .notRun: break
            }
        }
        return rows
    }

    /// Short words for how a check ran.
    static func how(_ check: DerivedCheck) -> String {
        switch check.kind {
        case "browser_click":
            let times = Derived.clicks(for: check.expected)
            return "\(times) \(times == 1 ? "click" : "clicks") tried"
        case "document_text": return "file"
        case "project_test", "python_test": return "tests"
        default: return check.kind.hasPrefix("browser_") ? "browser" : "checked"
        }
    }

    /// Mason's own page checks during the run (thread-first.md §4): one row per page from check_page, newest result
    /// wins, and one per acceptance scenario from verify_acceptance.
    public static func pageRows(_ activities: [Activity]) -> [Row] {
        var order: [String] = [], latest: [String: Row] = [:]
        func put(_ key: String, _ row: Row) {
            if latest[key] == nil { order.append(key) }
            latest[key] = row
        }
        for call in activities where call.state == .completed || call.state == .failed {
            switch call.tool {
            case "check_page":
                let page = CheckWords.trimPath(call.subject.trimmingCharacters(in: .whitespaces))
                // A call that never reached the page (declined, bad steps) is not a result.
                guard !page.isEmpty, call.result.hasPrefix("PASSED") || call.result.hasPrefix("FAILED") else { continue }
                let clicks = (call.clicked ?? []).count
                let clickedSteps = call.result.split(separator: "\n").filter { $0.range(of: #"^\d+\. click:"#, options: .regularExpression) != nil }.count
                let tried = max(clicks, clickedSteps)
                var labels: [String] = []
                for label in call.clicked ?? [] where !labels.contains(label) && labels.count < 3 { labels.append(label) }
                let what = tried > 0
                    ? (labels.isEmpty ? "Clicking on \(page) works" : "Clicking " + labels.map { "“\($0)”" }.joined(separator: ", ") + " works")
                    : "\(page) opens with no errors"
                let how = tried > 0 ? "\(tried) \(tried == 1 ? "click" : "clicks") tried" : "browser"
                if call.state == .completed, call.result.hasPrefix("PASSED") {
                    put("page:" + page.lowercased(), Row(mark: .checked, what: what, how: how, page: page))
                } else {
                    let failure = pageFailure(call.result)
                    put("page:" + page.lowercased(), Row(mark: .failed, what: what, how: how, expected: tried > 0 ? "Each click works" : "The page opens with no errors", saw: failure, page: page))
                }
            case "verify_acceptance":
                for line in call.result.split(separator: "\n") {
                    guard let match = Rx.first(#"^(PASSED|FAILED) (\S+) — (.+?) \(([^()]+)\)$"#, in: String(line)) else { continue }
                    let row = Row(mark: match[1] == "PASSED" ? .checked : .failed, what: CheckWords.sentence(match[3]), how: "browser",
                                  expected: match[1] == "PASSED" ? nil : "Every step of the test passes", saw: match[1] == "PASSED" ? nil : "A step didn't pass", page: CheckWords.trimPath(match[4]))
                    put("scenario:" + match[2], row)
                }
            default: continue
            }
        }
        return order.compactMap { latest[$0] }
    }

    /// What a failing page check saw, in plain words.
    static func pageFailure(_ report: String) -> String {
        let lines = report.split(separator: "\n").map(String.init)
        if let step = lines.first(where: { $0.range(of: #"^\d+\. \w+: FAILED"#, options: .regularExpression) != nil }) {
            let detail = Rx.first(#"FAILED \((.*)\)$"#, in: step)?[1] ?? ""
            let check = DerivedCheck(unit: 0, feature: "", kind: "browser_text", path: "", expected: "")
            let number = Rx.first(#"^(\d+)\."#, in: step)?[1] ?? ""
            let saw = CheckWords.saw(check, detail)
            return saw == "It didn't match" ? "Step \(number) didn't work" : saw
        }
        if lines.contains(where: { $0.hasPrefix("Script errors:") }) { return "The page raised a script error" }
        return "The page didn't open cleanly"
    }

    // MARK: text

    /// The card as text for the CLI: the headline, the count line, then the rows.
    public func text() -> String {
        var lines = [headline + (filesText.isEmpty ? "" : "  ·  " + filesText)]
        if !countLine.isEmpty { lines.append("  " + countLine) }
        for row in rows {
            let mark = row.mark == .checked ? "✓" : row.mark == .failed ? "✗" : "◌"
            lines.append("  \(mark) \(row.what)" + (row.how.isEmpty ? (row.mark == .toTry ? "  · for you to try" : "") : "  · " + row.how))
            if let expected = row.expected { lines.append("      Expected  " + expected) }
            if let saw = row.saw { lines.append("      Saw       " + saw) }
        }
        return lines.joined(separator: "\n")
    }
}

/// The folded line that stands for all of a run's tool steps: `Worked 1m 12s · created 6 files · ran 1 command ·
/// checked in a browser`.
public enum WorkLine {
    public static func text(turn: Turn, activities: [Activity], running: Bool = false, now: Date = Date()) -> String {
        let start = turn.started ?? activities.first?.at
        let end = running ? now : (turn.finished ?? activities.last?.at ?? start)
        var parts = [(running ? "Working " : "Worked ") + duration(start.flatMap { s in end.map { max(0, $0.timeIntervalSince(s)) } } ?? 0)]
        let changes = turn.undone ? [] : turn.changes
        let created = changes.filter { $0.created && !$0.deleted }.count
        let deleted = changes.filter { $0.deleted }.count
        let edited = changes.count - created - deleted
        if created > 0 { parts.append("created \(created) \(created == 1 ? "file" : "files")") }
        if edited > 0 { parts.append("changed \(edited) \(edited == 1 ? "file" : "files")") }
        if deleted > 0 { parts.append("deleted \(deleted) \(deleted == 1 ? "file" : "files")") }
        let commands = activities.filter { ["run_shell", "run_command", "run_workflow", "start_job", "start_terminal"].contains($0.tool) && $0.state != .skipped }.count
        if commands > 0 { parts.append("ran \(commands) \(commands == 1 ? "command" : "commands")") }
        if activities.contains(where: { ["check_page", "verify_acceptance", "visual_check"].contains($0.tool) && $0.state != .skipped }) { parts.append("checked in a browser") }
        if changes.isEmpty, commands == 0 {
            let reads = activities.filter { ["read_file", "read_lines", "list_files", "search_files", "search_next"].contains($0.tool) }.count
            if reads > 0 { parts.append("read \(reads) \(reads == 1 ? "time" : "times")") }
        }
        return parts.joined(separator: " · ")
    }

    /// "45s", "1m 12s", "1h 3m".
    public static func duration(_ seconds: TimeInterval) -> String {
        let total = Int(seconds.rounded())
        if total < 60 { return "\(total)s" }
        if total < 3600 { return "\(total / 60)m \(total % 60)s" }
        return "\(total / 3600)h \((total % 3600) / 60)m"
    }
}
