import Foundation

/// The checks card in plain words (docs/design/run-screen.md): a headline that follows the run's state, and one row per
/// check saying what was checked and how, with Expected / Saw for a failure. Check kinds, hashes, requirement IDs and raw
/// exception text never reach these strings. The app's card and the CLI's list both read from here. The same wording as
/// Windows' CodeCheckWords and Linux's check words.
public enum CheckWords {
    public enum Mark: String, Sendable { case passed, looked, failed, notChecked, pending }
    public enum Tone: String, Sendable { case good, look, bad, running, idle }

    public struct Row: Equatable, Sendable {
        public var mark: Mark
        public var what: String
        public var how: String
        public var expected: String?
        public var saw: String?
        public var details: String
        public init(mark: Mark, what: String, how: String, expected: String? = nil, saw: String? = nil, details: String = "") {
            self.mark = mark; self.what = what; self.how = how; self.expected = expected; self.saw = saw; self.details = details
        }
    }

    public struct Group: Equatable, Sendable {
        public var label: String
        public var rows: [Row]
        public init(label: String, rows: [Row]) { self.label = label; self.rows = rows }
    }

    public struct Card: Equatable, Sendable {
        public var tone: Tone
        public var headline: String
        public var subline: String
        public var passed: Int
        public var failed: Int
        public var total: Int
        public var groups: [Group]
        public var replaced: [String]
        public var rows: [Row] { groups.flatMap(\.rows) }
    }

    /// The state the card follows for a session: a request that ended needing a look reads as "Needs verification".
    public static func state(of session: Session) -> String {
        session.ending?.code == "unverified" ? "Needs verification" : session.state
    }

    /// - Parameters:
    ///   - state: the session state: Running, Completed, Needs verification, Failed, Stopped…
    ///   - detail: the session detail; its reason clause becomes the subline when the run needs a look.
    ///   - superseded: checks replaced by a later request, as "Feature [kind] · expected: X".
    public static func build(_ receipt: DerivedReceipt, state: String, detail: String, running: Bool, superseded: [String] = []) -> Card {
        build(receipt, proof: nil, state: state, detail: detail, running: running, superseded: superseded)
    }

    /// The card for a request's checks and its test proof (docs/design/test-proof.md §5); either may be missing.
    public static func build(_ given: DerivedReceipt?, proof: TestProofResult?, state: String, detail: String, running: Bool, superseded: [String] = []) -> Card {
        let receipt = given ?? DerivedReceipt(results: [], unverified: [], repairs: 0)
        let units = receipt.units ?? []
        let waiting = receipt.waiting == true
        // Each check, then each requirement nothing could check or a model looked at, in the order of the request.
        var entries: [(unit: Int, row: Row, ran: Bool)] = []
        for result in receipt.results {
            let row = waiting ? pendingRow(result.check, running: running) : rowFor(result, running: running)
            entries.append((result.check.unit, row, !waiting && (result.state == "passed" || result.state == "failed")))
        }
        for text in receipt.unverified {
            entries.append((unitNumber(text, units), Row(mark: .notChecked, what: sentence(text), how: "No automatic check for this"), false))
        }
        let page = receipt.results.first { $0.check.kind.hasPrefix("browser_") }.map { trimPath($0.check.path) } ?? ""
        for text in receipt.lookedAt ?? [] {
            let row = Row(mark: .looked, what: sentence(text), how: modelName(receipt.lookedBy ?? "") + " looked at the page",
                          details: "Looked at " + (page.isEmpty ? "the page" : page) + " at desktop width")
            entries.append((unitNumber(text, units), row, true))
        }
        let ordered = entries.enumerated().sorted { ($0.element.unit, $0.offset) < ($1.element.unit, $1.offset) }.map(\.element)

        var groups: [Group] = []
        var seen = Set<String>()
        var ran = 0
        for entry in ordered {
            if entry.ran { ran += 1 }
            let label = entry.unit >= 1 && entry.unit <= units.count ? sentence(units[entry.unit - 1]) : ""
            guard seen.insert(label + "\n" + entry.row.mark.rawValue + "\n" + entry.row.what).inserted else { continue }
            if let index = groups.firstIndex(where: { $0.label == label }) { groups[index].rows.append(entry.row) }
            else { groups.append(Group(label: label, rows: [entry.row])) }
        }
        // A group with one label for the whole request reads as noise: drop the label when there is only one group,
        // and when a group's row already says the same thing.
        if groups.count == 1 { groups[0].label = "" }
        for index in groups.indices where groups[index].rows.contains(where: { same(groups[index].label, $0.what) }) { groups[index].label = "" }
        if let proof {
            let group = tests(proof)
            if !group.rows.isEmpty { groups.append(group); ran += 1 }
        }
        let rows = groups.flatMap(\.rows)
        let passed = rows.filter { $0.mark == .passed || $0.mark == .looked }.count
        let failed = rows.filter { $0.mark == .failed }.count
        let firstNotRun = receipt.results.first { $0.state == "notRun" && !$0.detail.isEmpty }.map { notRunWhy($0.detail) }
        let head = headline(rows, passed: passed, failed: failed, ran: ran, state: state, detail: detail, running: running, notRun: firstNotRun)
        return Card(tone: head.tone, headline: head.headline, subline: head.subline, passed: passed, failed: failed, total: rows.count,
                    groups: groups, replaced: superseded.map(replaced))
    }

    /// The Tests group: one row per test that matters, and one row for the rest (docs/design/test-proof.md §5).
    public static func tests(_ proof: TestProofResult) -> Group {
        var rows: [Row] = []
        var names: [String] = []
        for suite in proof.suites where !names.contains(suite.name) { names.append(suite.name) }
        func place(_ suite: ProofSuite) -> String { suite.name + (suite.folder.isEmpty ? "" : " in " + suite.folder) }
        func details(_ t: ProofTest) -> String {
            var parts: [String] = []
            if !t.id.isEmpty { parts.append(t.id) }
            if let suite = proof.suites.first(where: { $0.key == t.suite }) { parts.append(place(suite)) }
            return parts.joined(separator: " · ")
        }
        func first(_ message: String) -> String {
            let line = message.replacingOccurrences(of: "\r", with: "").split(separator: "\n").map { $0.trimmingCharacters(in: .whitespaces) }.first { !$0.isEmpty } ?? ""
            if line.count > 140 { return String(line.prefix(137)).trimmingCharacters(in: .whitespaces) + "…" }
            return line.isEmpty ? "It failed" : line
        }
        func name(_ t: ProofTest) -> String { TestProof.display(t) }
        func with(_ verdict: String) -> [ProofTest] { proof.tests.filter { $0.verdict == verdict } }
        for t in with(TestVerdicts.broke) {
            rows.append(Row(mark: .failed, what: "\(name(t)) broke", how: "Passed before your change", expected: "Passes, as before", saw: first(t.message), details: details(t)))
        }
        for t in with(TestVerdicts.fails) {
            rows.append(Row(mark: .failed, what: t.id.isEmpty ? "The project's tests fail" : "\(name(t)) fails", how: "Ran after your change", expected: "Passes", saw: first(t.message), details: details(t)))
        }
        for t in with(TestVerdicts.proven) {
            rows.append(Row(mark: .passed, what: t.id.isEmpty ? "The project's tests prove the change" : "\(name(t)) proves the change",
                            how: t.before == "missing" ? "Couldn't run before your change, passes now" : "Failed before your change, passes now", details: details(t)))
        }
        for t in with(TestVerdicts.new) { rows.append(Row(mark: .passed, what: "\(name(t)) passes", how: "Added with the change", details: details(t))) }
        for t in with(TestVerdicts.doesntProve) {
            rows.append(Row(mark: .notChecked, what: "\(name(t)) passes with or without your change", how: "So it doesn't show the change works", details: details(t)))
        }
        for t in with(TestVerdicts.flaky) { rows.append(Row(mark: .notChecked, what: "\(name(t)) is flaky", how: "It has passed and failed on the same code", details: details(t))) }
        for t in with(TestVerdicts.alreadyFailing) {
            rows.append(Row(mark: .notChecked, what: t.id.isEmpty ? "The project's tests were already failing" : "\(name(t)) was already failing", how: "It failed before your change too", details: details(t)))
        }
        let still = proof.suites.reduce(0) { $0 + $1.stillPassing }
        if still > 0 {
            let compared = proof.suites.contains { $0.comparedBefore }
            let others = rows.contains { $0.mark == .passed }
            var what = still == 1 && proof.tests.isEmpty && proof.suites.allSatisfy({ $0.reader == "exit" }) ? "The project's tests pass"
                : "\(still) \(others ? "other " : "")\(still == 1 ? "test still passes" : "tests still pass")"
            if proof.onlyTestsChanged { what = "\(still) \(still == 1 ? "test passes" : "tests pass")" }
            rows.append(Row(mark: .passed, what: what, how: proof.onlyTestsChanged ? "Only tests changed, so there's nothing to compare" : compared ? "Ran before and after your change" : "Ran after your change",
                            details: proof.suites.map(place).joined(separator: " · ")))
        }
        for suite in proof.suites {
            if !suite.problem.isEmpty {
                rows.append(Row(mark: .notChecked, what: "The tests couldn't run", how: problem(suite.problem), details: place(suite)))
            } else if suite.uncompared > 0 {
                rows.append(Row(mark: .notChecked, what: "The tests don't run on the old code", how: suite.beforeProblem.isEmpty ? "Nothing to compare" : "Usually because they use something the change adds",
                                details: place(suite) + (suite.beforeProblem.isEmpty ? "" : " · " + suite.beforeProblem)))
            }
        }
        if !proof.conflicts.isEmpty {
            rows.append(Row(mark: .notChecked, what: "Some files changed while the tests ran", how: "They were left as they were: " + proof.conflicts.prefix(3).joined(separator: ", ")))
        }
        return Group(label: names.count == 1 ? "Tests · " + names[0] : "Tests", rows: rows)
    }

    /// Why a suite couldn't run, in plain words.
    static func problem(_ problem: String) -> String {
        if problem.hasPrefix("timed out") { return "They ran for more than 10 minutes" }
        if let range = problem.range(of: "No module named") {
            return "A module they need isn't installed: " + String(problem[range.upperBound...]).trimmingCharacters(in: CharacterSet(charactersIn: " '\""))
        }
        if problem.contains("not recognized") || problem.contains("not found") { return "Their program isn't installed" }
        return problem.count > 120 ? String(problem.prefix(117)) + "…" : problem
    }

    static func headline(_ rows: [Row],passed: Int, failed: Int, ran: Int, state: String, detail: String, running: Bool, notRun: String?) -> (tone: Tone, headline: String, subline: String) {
        let total = rows.count
        if running { return (.running, "Checking…", "\(passed + failed) of \(total) done") }
        if total == 0 { return (.idle, "No checks for this request", "Nothing in it could be checked automatically.") }
        if ran == 0 {
            let why = reason(detail)
            return (.idle, "Checks didn't run", !why.isEmpty ? why : notRun ?? "The run stopped before checking.")
        }
        if failed > 0, let first = rows.first(where: { $0.mark == .failed }) {
            return (.bad, "\(failed) of \(total) \(total == 1 ? "check" : "checks") failed", first.what)
        }
        // A row nobody could check automatically is for you to try: it never turns a passing run into "take a look".
        let checkable = rows.filter { $0.mark != .notChecked }.count
        if ["Needs verification", "Stopped", "Blocked"].contains(state) || passed < checkable {
            let why = reason(detail)
            let lead = "\(passed) \(passed == 1 ? "check" : "checks") passed"
            return (.look, "Works, but take a look", why.isEmpty ? lead : lead + " · " + why)
        }
        return (.good, passed == 1 ? "The check passed" : "All \(passed) checks passed", goodSubline(rows.filter { $0.mark != .notChecked }))
    }

    /// "In Edge at phone and desktop width" when every check opened the page in one browser, else how they ran.
    static func goodSubline(_ rows: [Row]) -> String {
        let browsers = Set(rows.compactMap { row -> String? in
            guard let range = row.how.range(of: " in ") , row.how.hasPrefix("Opened ") else { return nil }
            return String(row.how[range.upperBound...].split(separator: "·").first ?? "").trimmingCharacters(in: .whitespaces)
        })
        let allBrowser = rows.allSatisfy { $0.how.hasPrefix("Opened ") }
        guard allBrowser, browsers.count == 1, let browser = browsers.first else { return "Each one ran after the last change" }
        let both = rows.allSatisfy { $0.how.hasSuffix("phone and desktop width") }
        let named = browser == "the browser" ? "In the browser" : "In " + browser
        return named + (both ? " at phone and desktop width" : " at desktop width")
    }

    /// The reason clause of a session detail, shortened: "The model could not design valid independent browser tests,
    /// so that extra review did not run. Look at…" becomes "the extra review couldn't run on this page".
    public static func reason(_ detail: String) -> String {
        if detail.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return "" }
        if detail.contains("could not design valid independent browser tests") { return "the extra review couldn't run on this page" }
        if detail.range(of: "disagree", options: .caseInsensitive) != nil { return "the model and Mason's checks disagree" }
        if detail.contains("kept repeating") { return "Mason stopped a loop" }
        // Drop a leading "N feature checks passed." and keep the next sentence.
        var text = detail.replacingOccurrences(of: #"^\s*\d+(?:/\d+)? feature checks? passed\.?\s*"#, with: "", options: .regularExpression)
        text = text.replacingOccurrences(of: #"^(Completed|Needs verification)\s*·\s*"#, with: "", options: .regularExpression)
        if let stop = text.range(of: ". "), stop.lowerBound > text.startIndex { text = String(text[..<stop.lowerBound]) }
        while text.hasSuffix(".") { text.removeLast() }
        if text.count > 90 { text = String(text.prefix(87)).trimmingCharacters(in: .whitespaces) + "…" }
        guard let first = text.first else { return "" }
        return first.lowercased() + text.dropFirst()
    }

    static func pendingRow(_ check: DerivedCheck, running: Bool) -> Row {
        Row(mark: running ? .pending : .notChecked, what: what(check), how: running ? "Waiting to run" : "Not run yet")
    }

    public static func rowFor(_ result: DerivedResult, running: Bool) -> Row {
        let check = result.check, text = what(check), detail = result.detail
        if detail.hasPrefix("checked by looking · ") {
            let judge = Rx.first(#"^checked by looking · (.+?) looked at the page"#, in: detail).map { modelName($0[1]) } ?? "The model"
            let page = trimPath(check.path)
            return Row(mark: .looked, what: text, how: judge + " looked at the page", details: "Looked at " + (page.isEmpty ? "the page" : page) + " at desktop width")
        }
        switch result.state {
        case "passed": return Row(mark: .passed, what: text, how: how(check, result), details: details(check, result))
        case "failed": return Row(mark: .failed, what: text, how: how(check, result), expected: expected(check), saw: saw(check, detail), details: details(check, result))
        default:
            if detail.isEmpty { return pendingRow(check, running: running) }
            return Row(mark: .notChecked, what: text, how: check.kind == "unverified" ? "No automatic check for this" : notRunWhy(detail))
        }
    }

    /// What was checked, as a sentence.
    public static func what(_ check: DerivedCheck) -> String {
        let feature = check.feature.replacingOccurrences(of: #"^Independent review\s*·\s*"#, with: "", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        let file = trimPath(check.path)
        switch check.kind {
        case "browser_heading" where !check.expected.isEmpty: return "Heading reads “\(check.expected)”"
        case "browser_text" where !check.expected.isEmpty: return "Page says “\(check.expected)”"
        case "browser_click" where !check.target.isEmpty:
            let times = Derived.clicks(for: check.expected)
            return times > 1 ? "Clicking “\(check.target)” \(times) times shows “\(check.expected)”" : "Clicking “\(check.target)” shows “\(check.expected)”"
        case "document_text" where !check.expected.isEmpty: return "\(file) contains “\(check.expected)”"
        case "browser_canvas": return feature.isEmpty ? "The canvas draws a picture" : sentence(feature)
        case "python_test", "project_test": return feature.isEmpty ? "The project's tests pass" : sentence(feature) + " · tests pass"
        default: return feature.isEmpty ? "Check on " + file : sentence(feature)
        }
    }

    /// The browser that opened the page: recorded with the result, or named in its detail.
    static func browser(_ result: DerivedResult) -> String? {
        if let name = result.browser, !name.isEmpty { return name }
        return Rx.first(#"\b(Edge|Chrome|Chromium|Brave) \d+(?:\.\d+)*"#, in: result.detail)?[1]
    }

    static func bothWidths(_ result: DerivedResult) -> Bool {
        result.check.kind == "browser_flow" || result.detail.contains("390px and 1280px")
    }

    static func how(_ check: DerivedCheck, _ result: DerivedResult) -> String {
        let file = trimPath(check.path)
        let independent = check.feature.hasPrefix("Independent review")
        if check.kind.hasPrefix("browser_") {
            let place = "Opened \(file) in " + (browser(result) ?? "the browser")
            if check.kind == "browser_canvas" { return place + " · measured what the canvas draws" }
            if independent { return place + " · a test the model wrote after the work" }
            return place + (bothWidths(result) ? " · phone and desktop width" : " · desktop width")
        }
        switch check.kind {
        case "document_text": return "Read " + file
        case "python_test": return "Ran the Python tests"
        case "project_test": return "Ran the project's tests"
        default: return "Checked " + file
        }
    }

    static func details(_ check: DerivedCheck, _ result: DerivedResult) -> String {
        var parts: [String] = []
        let file = trimPath(check.path)
        if !file.isEmpty { parts.append(file) }
        if let version = Rx.first(#"\b(Edge|Chrome|Chromium|Brave) (\d+(?:\.\d+)*)"#, in: result.detail) { parts.append(version[1] + " " + version[2]) }
        else if let name = browser(result), check.kind.hasPrefix("browser_") { parts.append(name) }
        if check.kind.hasPrefix("browser_") { parts.append(bothWidths(result) ? "390 and 1280 px wide" : "1280 px wide") }
        if let exit = exitCode(result.detail) { parts.append("exit code " + exit) }
        return parts.joined(separator: " · ")
    }

    static func exitCode(_ detail: String) -> String? {
        (Rx.first(#"· exit (-?\d+)"#, in: detail) ?? Rx.first(#"\bexited (-?\d+)"#, in: detail))?[1]
    }

    static func expected(_ check: DerivedCheck) -> String? {
        switch check.kind {
        case "browser_flow": return "Every step of the test passes"
        case "python_test", "project_test": return "The tests pass"
        case "browser_canvas": return "Something visible is drawn"
        default: return check.expected.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? nil : check.expected
        }
    }

    /// What Mason saw, in plain words, from a failure's raw detail.
    public static func saw(_ check: DerivedCheck, _ detail: String) -> String {
        // "Step 2 after click #add, text #cart: expected '1 item', observed '' (0 visible)" (Windows), or
        // "at 390px, step 2, text #cart: expected '1 item', observed '' (0 visible)" (here).
        if let step = Rx.first(#"step (\d+)(?: after [^,]+)?, \w+ [^:]+: expected '([^']*)', observed '([^']*)' \((\d+) visible\)"#, in: detail, options: [.caseInsensitive]) {
            let seen = step[4] == "0" ? "Nothing matching was on the page" : step[3].isEmpty ? "It was empty" : "“\(step[3])”"
            return "\(seen), at step \(step[1])"
        }
        if let step = Rx.first(#"step (\d+), [^:]+: nothing (?:visible|on the page) matches"#, in: detail, options: [.caseInsensitive]) {
            return "What step \(step[1]) acts on wasn't on the page"
        }
        if let timeout = Rx.first(#"Timeout (\d+)ms exceeded"#, in: detail), let ms = Double(timeout[1]) {
            let seconds = (ms / 100).rounded() / 10
            let shown = seconds == seconds.rounded() ? String(Int(seconds)) : String(format: "%.1f", seconds)
            return "Not on the page after \(shown) seconds"
        }
        if detail.contains("text missing") || detail.contains("does not contain it") { return "The file doesn't contain it" }
        if detail.contains("changed during this request") { return "The test's own files changed during the request" }
        if let exit = exitCode(detail) { return "The tests failed (exit code \(exit))" }
        if detail.contains("did not finish within") || detail.contains("exceeded its time budget") { return "The page didn't finish loading in time" }
        if detail.hasSuffix(" does not exist.") { return "\(trimPath(check.path)) doesn't exist" }
        if detail.contains("no visible heading reads exactly that") { return "No heading on the page reads that" }
        if detail.contains("is already shown before the click") { return "It was already on the page before the click" }
        if let clicks = Rx.first(#"^Clicked '.*' (\d+) times and the page does not show"#, in: detail) { return "Not on the page after \(clicks[1]) clicks" }
        if let clicks = Rx.first(#"^Clicked '.*' (\d+) times, then the next click failed"#, in: detail) { return "The click after \(clicks[1]) clicks didn't work" }
        if detail.contains("the page does not show it") { return check.kind == "browser_click" ? "Not on the page after the click" : "Not on the page" }
        if detail.contains("nothing on the page matches") { return check.target.isEmpty ? "Nothing on the page matches it" : "Nothing on the page matches “\(check.target)”" }
        if detail.contains("page raised") { return "The page raised a script error" }
        if detail.contains("shows a single colour") { return "Nothing visible is drawn" }
        if detail.contains("No visible canvas") { return "No visible canvas on the page" }
        if detail.contains("WebGL"), detail.contains("could not provide") { return "The check browser couldn't provide WebGL" }
        // The last clause of "path · assertion · reason" (or the first line of a longer report), without code-ish noise.
        var tail = String(detail.split(separator: "\n").first ?? "")
        tail = tail.components(separatedBy: " · ").last?.trimmingCharacters(in: .whitespaces) ?? ""
        tail = tail.replacingOccurrences(of: #"\b[0-9a-f]{16,}\b"#, with: "", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        tail = tail.replacingOccurrences(of: #"(?i)^(error|exception|invalid\w*exception):\s*"#, with: "", options: .regularExpression)
        tail = tail.replacingOccurrences(of: #"^(?:expect_\w+|click|fill|accept)[^:]*:\s*"#, with: "", options: .regularExpression)
        if tail.count > 140 { tail = String(tail.prefix(137)).trimmingCharacters(in: .whitespaces) + "…" }
        return tail.isEmpty ? "It didn't match" : tail
    }

    static func notRunWhy(_ detail: String) -> String {
        if detail.contains("requires Auto or approval") { return "Needs Auto, or your OK, to open the page" }
        if detail.contains("changed during") { return "Files changed while checking · run again" }
        if detail.contains("changed after planning") { return "The test changed after planning" }
        if detail.contains("No Chrome, Chromium, Edge or Brave") { return "No browser on this computer to open the page" }
        if detail.contains("sandbox is unavailable") { return "The sandbox isn't available here, so it didn't run" }
        return "Not checked automatically"
    }

    /// A replaced check ("Feature [kind] · expected: X") without its kind.
    public static func replaced(_ line: String) -> String {
        if let match = Rx.first(#"^(.*?) \[[a-z_]+\] · expected: (.*)$"#, in: line) {
            return match[2].isEmpty ? sentence(match[1]) : "\(sentence(match[1])) · “\(match[2])”"
        }
        return line.replacingOccurrences(of: #" \[[a-z_]+\]"#, with: "", options: .regularExpression)
    }

    /// A served alias such as "mason-chat-2ab9a710f231" is not a name a person knows: say "The model".
    public static func modelName(_ judge: String) -> String {
        let name = judge.trimmingCharacters(in: .whitespaces)
        return name.isEmpty || Rx.first(#"^mason-[a-z]+-[0-9a-f]{6,}$"#, in: name) != nil ? "The model" : name
    }

    /// The status line above the request box: "6 feature checks passed. The model could not design…" becomes
    /// "6 checks passed · the extra review couldn't run on this page". Other details are left as they are.
    public static func statusLine(_ detail: String) -> String {
        // "0/5 feature checks passed." (a Windows session) is never shown raw: the passed part, then the reason.
        if let match = Rx.first(#"^\s*(\d+)/(\d+) feature checks? passed\.?\s*(.*)$"#, in: detail, options: [.dotMatchesLineSeparators]), let count = Int(match[1]) {
            let why = reason(detail)
            let lead = count == 0 ? "" : "\(count) checked"
            return [lead, why].filter { !$0.isEmpty }.joined(separator: " · ")
        }
        guard let match = Rx.first(#"^\s*(\d+) feature checks? passed\.\s*(.+)$"#, in: detail, options: [.dotMatchesLineSeparators]), let count = Int(match[1]) else { return detail }
        let why = reason(detail)
        return "\(count) \(count == 1 ? "check" : "checks") passed" + (why.isEmpty ? "" : " · " + why)
    }

    /// An assistant message that only repeats what the checks card says ("6 feature checks passed. …").
    public static func repeatsCard(_ answer: String) -> Bool {
        Rx.first(#"^(Completed · \d+ feature checks? passed · \d+ files? changed|\d+ feature checks? passed\. .*)$"#, in: answer, options: [.dotMatchesLineSeparators]) != nil
    }

    static func unitNumber(_ text: String, _ units: [String]) -> Int { (units.firstIndex(of: text) ?? -1) + 1 }
    static func trimPath(_ path: String) -> String { String(path.drop { $0 == "." || $0 == "/" }) }
    static func same(_ a: String, _ b: String) -> Bool {
        func plain(_ s: String) -> String { var t = s.trimmingCharacters(in: .whitespaces); while t.hasSuffix(".") { t.removeLast() }; return t.lowercased() }
        return plain(a) == plain(b)
    }
    static func sentence(_ text: String) -> String {
        var s = text.trimmingCharacters(in: .whitespacesAndNewlines)
        while s.hasSuffix(".") { s.removeLast() }
        guard let first = s.first else { return s }
        return first.uppercased() + s.dropFirst()
    }

    /// The card as text for the CLI: headline, then each group's rows with a mark, the how-line, and Expected / Saw for
    /// failures.
    public static func text(_ card: Card, details: Bool = false) -> String {
        var lines: [String] = [card.headline]
        if !card.subline.isEmpty { lines.append("  " + card.subline) }
        for group in card.groups {
            lines.append("")
            if !group.label.isEmpty { lines.append(group.label) }
            for row in group.rows {
                lines.append("  \(mark(row.mark)) \(row.what)")
                lines.append("      " + row.how)
                if let expected = row.expected { lines.append("      Expected  " + expected) }
                if let saw = row.saw { lines.append("      Saw       " + saw) }
                if details, !row.details.isEmpty { lines.append("      " + row.details) }
            }
        }
        if !card.replaced.isEmpty {
            lines.append("")
            lines.append("Replaced by a later request (\(card.replaced.count))")
            lines += card.replaced.map { "  " + $0 }
        }
        var text = lines.joined(separator: "\n")
        while text.last?.isWhitespace == true { text.removeLast() }
        return text
    }

    public static func mark(_ mark: Mark) -> String {
        switch mark {
        case .passed: return "✓"
        case .looked: return "◉"
        case .failed: return "✗"
        case .pending: return "…"
        case .notChecked: return "·"
        }
    }
}
