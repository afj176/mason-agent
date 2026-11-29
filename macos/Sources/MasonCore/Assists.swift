import Foundation

// What Mason does so a small model is not held back by its own slips: paths it names the project by, files too long to
// read at once, edits copied with line numbers, and a look at a finished page by a model that reads images.

extension Agent {
    /// The argument names that hold a path in the project.
    static let pathArguments = ["path", "directory"]

    /// Rewrites the ways small models name the project ("/", "/workspace/…", the absolute project folder) to relative
    /// paths, in place. Returns each change as (what the model wrote, what Mason read it as).
    static func correctPaths(_ arguments: inout [String: Any], workspace: Workspace) -> [(String, String)] {
        var changed: [(String, String)] = []
        func fix(_ given: String) -> String {
            guard let relative = workspace.alias(given), relative != given else { return given }
            // "./" already means the project; only a path that really changed is worth noting.
            if given != "./" { changed.append((given, relative)) }
            return relative
        }
        for key in pathArguments { if let given = arguments[key] as? String { arguments[key] = fix(given) } }
        if let paths = arguments["paths"] as? [String] { arguments["paths"] = paths.map(fix) }
        return changed
    }

    /// What read_file and a clipped read say about the rest of a file.
    static func readRest(from line: Int) -> String { "Read the rest with read_lines start=\(line) count=200." }

    /// The most text read_file returns at once.
    static let readLimit = 60_000

    /// A file's text with each line numbered, cut at a whole line when it is long, saying where to read on.
    static func numbered(_ content: String) -> String {
        let lines = content.split(separator: "\n", omittingEmptySubsequences: false)
        var shown: [String] = [], size = 0
        for (index, line) in lines.enumerated() {
            let row = "\(index + 1)\t\(line)"
            if size + row.count + 1 > readLimit, !shown.isEmpty {
                return shown.joined(separator: "\n") + "\n[Lines 1–\(shown.count) of \(lines.count) shown. " + readRest(from: shown.count + 1) + "]"
            }
            shown.append(size + row.count + 1 > readLimit ? String(row.prefix(readLimit)) : row)
            size += row.count + 1
        }
        return shown.joined(separator: "\n")
    }

    /// True when every line of a passage starts with a line number as read_file writes them ("12\t") or "12: ".
    static func lineNumbered(_ text: String) -> Bool {
        let lines = text.split(separator: "\n", omittingEmptySubsequences: true).filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
        guard !lines.isEmpty else { return false }
        return lines.allSatisfy { $0.range(of: #"^\s*\d+(\t|: )"#, options: .regularExpression) != nil }
    }

    static let lineNumbersMessage = "old_text starts with line numbers from read_file; copy the text without them."

    /// Why an old_text did not match exactly once, and what to do about it.
    static func snippetProblem(_ old: String, occurrences: Int, path: String) -> String {
        if occurrences == 0, lineNumbered(old) { return lineNumbersMessage }
        return occurrences == 0 ? "old_text was not found in \(path). Read the file again and copy the passage exactly."
                                : "old_text matches \(occurrences) places in \(path). Include more surrounding lines so it matches once."
    }

    /// After a call ran: whatever in its outcome Mason caught and set right goes on the ledger.
    func noteCaught(_ call: ToolCall, _ activity: Activity, session: inout Session) {
        let result = activity.result
        if activity.state == .failed {
            if result.contains(Agent.escapedTwiceMessage) {
                caught("escaped_write", "Refused \(activity.subject): its line breaks were escaped twice.", activity: activity.id, session: &session)
            } else if rejectedPath {
                caught("path", "Rejected \(activity.subject.prefix(120)) and said to use a path inside the project.", activity: activity.id, session: &session)
            } else if result.contains(Agent.lineNumbersMessage) || (result.contains("old_text ") && (result.contains("was not found in") || result.contains(" places in "))) {
                caught("stale_edit", "The passage to replace in \(activity.subject) did not match the file, so it has to read it again.", activity: activity.id, session: &session)
            }
        }
        if call.name == "check_page", let range = result.range(of: "\nScript errors:\n") {
            let first = result[range.upperBound...].split(separator: "\n").first.map { $0.trimmingCharacters(in: .whitespaces) } ?? ""
            caught("script_error", first.isEmpty ? "The page raised a script error." : first, activity: activity.id, session: &session)
        }
    }

    /// The page a passing receipt checked in a browser, which a model that reads images can look at.
    static func visualPage(_ receipt: DerivedReceipt) -> String? {
        receipt.results.first { $0.state == "passed" && ($0.check.kind.hasPrefix("browser_")) && ["html", "htm"].contains(($0.check.path as NSString).pathExtension.lowercased()) }?.check.path
    }

    /// The model that judges a page by looking at it: the visual role when one is set, otherwise the coding model when
    /// its server declares image input, otherwise none.
    func pageJudge() async -> ChatModel? {
        if let visualJudge { return visualJudge }
        if let chosen = Roles.load(home: home).visual, let client = try? OpenAIClient(chosen) { return client }
        if let declared = await ModelAbilities.declared(for: model, home: home), declared.vision == true { return model }
        return nil
    }

    /// Takes a picture of a page whose checks all passed and asks a model that reads images whether it matches the
    /// request. Records a visual_check call with the picture. Returns the verdict, or nil when nobody looked.
    func lookAtPage(_ page: String, request: String, receipt: DerivedReceipt, workspace: Workspace, session: inout Session) async -> VisualVerdict? {
        guard BrowserCheck.findBrowser() != nil else { return nil }
        var activity = Activity(tool: "visual_check", subject: page, state: .running, result: "")
        session.activities.append(activity)
        emit(.activityStarted(activity))
        func done(_ result: String, screenshot: String? = nil) {
            activity.state = .completed; activity.result = result; activity.screenshot = screenshot
            session.activities[session.activities.count - 1] = activity
            emit(.activityFinished(activity))
        }
        guard let judge = await pageJudge() else { done(VisualJudge.noJudge); return nil }
        emit(.status("Looking at \(page)"))
        let folder = home.appendingPathComponent("screenshots").appendingPathComponent(session.id.uuidString)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let picture = folder.appendingPathComponent(activity.id.uuidString + ".png")
        _ = try? await BrowserCheck.run(workspace, page: page, steps: [], screenshot: picture)
        guard let png = try? Data(contentsOf: picture), !png.isEmpty else { done("The page could not be captured, so it was not looked at."); return nil }
        do {
            var verdict = try await VisualJudge.ask(judge, request: request, unverified: receipt.unverified, png: png)
            verdict.judge = judge.name
            done(VisualJudge.describe(verdict), screenshot: picture.path)
            // The judge's own track record: how many pages it looked at and what it said.
            ModelRecords.recordLook(verdict.verdict, key: ModelRecords.key(for: judge, home: home), name: judge.name, home: home)
            return verdict
        } catch {
            done("The model that reads images did not answer: " + ((error as? MasonError)?.description ?? error.localizedDescription), screenshot: picture.path)
            return nil
        }
    }
}

/// What a model that looked at a page said about it.
public struct VisualVerdict: Equatable, Codable {
    /// yes, no or unsure.
    public var verdict: String
    public var reason: String
    public var missing: String
    /// The model that looked, as its server names it.
    public var judge: String? = nil
    public init(verdict: String, reason: String, missing: String) { self.verdict = verdict; self.reason = reason; self.missing = missing }
}

public enum VisualJudge {
    public static let system = "You check a web page against a request. Reply with JSON only."
    public static let noJudge = "No model that reads images is set, so the page was not looked at."

    /// The words sent with the picture.
    public static func prompt(request: String, unverified: [String]) -> String {
        "Request:\n\(request)\n\nRequirements no check could verify yet:\n" + (unverified.isEmpty ? "(none)" : unverified.map { "- " + $0 }.joined(separator: "\n"))
            + "\n\nThe picture shows the page at 1280 px wide. Does it match the request? Reply with JSON only: {\"verdict\":\"yes|no|unsure\",\"reason\":\"<=300 chars\",\"missing\":\"<=300 chars\"}"
    }

    /// The verdict in a reply, or nil when the reply holds none.
    public static func parse(_ text: String) -> VisualVerdict? {
        guard let start = text.firstIndex(of: "{"), let end = text.lastIndex(of: "}"), start < end,
              let object = try? JSONSerialization.jsonObject(with: Data(text[start...end].utf8)) as? [String: Any],
              let said = (object["verdict"] as? String)?.lowercased().trimmingCharacters(in: .whitespaces), ["yes", "no", "unsure"].contains(said) else { return nil }
        func clip(_ key: String) -> String { String(((object[key] as? String) ?? "").trimmingCharacters(in: .whitespacesAndNewlines).prefix(300)) }
        return VisualVerdict(verdict: said, reason: clip("reason"), missing: clip("missing"))
    }

    /// Asks `model` about the picture. A reply without a verdict counts as unsure.
    public static func ask(_ model: ChatModel, request: String, unverified: [String], png: Data) async throws -> VisualVerdict {
        var message = ChatMessage(role: "user", content: prompt(request: request, unverified: unverified))
        message.images = ["data:image/png;base64," + png.base64EncodedString()]
        let reply = try await model.complete(messages: [ChatMessage(role: "system", content: system), message], tools: []) { _ in }
        return parse(reply.text) ?? VisualVerdict(verdict: "unsure", reason: "The reply held no verdict.", missing: "")
    }

    /// What the coding model is told when the judge said no.
    public static func handBack(_ verdict: VisualVerdict) -> String {
        "A model that looked at the page says it does not match yet: \(verdict.reason) Missing: \(verdict.missing)"
    }

    /// The visual_check call's result line.
    public static func describe(_ verdict: VisualVerdict) -> String {
        "Verdict: \(verdict.verdict)" + (verdict.reason.isEmpty ? "" : ". " + verdict.reason) + (verdict.missing.isEmpty ? "" : "\nMissing: " + verdict.missing)
    }

    /// The verdict a visual_check call recorded, read back from its result.
    public static func recorded(_ activity: Activity) -> String? {
        guard activity.tool == "visual_check", activity.result.hasPrefix("Verdict: ") else { return nil }
        let word = activity.result.dropFirst("Verdict: ".count).prefix { $0.isLetter }
        return ["yes", "no", "unsure"].contains(String(word)) ? String(word) : nil
    }
}
