import Foundation

/// One thing Mason caught a model doing and set right during a run: a reply it repaired, a loop it stopped, a page
/// error it sent back. Kept on the session and on the request it happened in, so the feed, the end card and the
/// model's track record can all say what Mason did. The same kinds and labels as Windows and Linux.
public struct Caught: Codable, Equatable, Identifiable {
    public var id = UUID()
    /// One of `CaughtKinds.all`.
    public var kind: String
    /// The tool call it is about, when there is one.
    public var activityId: UUID?
    public var at = Date()
    public var detail: String
    public init(kind: String, activityId: UUID? = nil, at: Date = Date(), detail: String) {
        self.kind = kind; self.activityId = activityId; self.at = at; self.detail = detail
    }
}

public enum CaughtKinds {
    /// Every kind, in the order the breakdowns list them.
    public static let all = ["format", "early_finish", "script_error", "loop", "escaped_write", "path", "stale_edit", "check_failed",
                             "visual_no", "regression", "type_note", "recovered_call", "compaction"]

    /// The short label a feed moment shows.
    public static func label(_ kind: String) -> String {
        switch kind {
        case "format": return "Fixed a malformed reply"
        case "early_finish": return "Rejected an early finish"
        case "script_error": return "Caught a JavaScript error"
        case "loop": return "Stopped a loop"
        case "escaped_write": return "Refused an escaped write"
        case "path": return "Corrected a path"
        case "stale_edit": return "Made it re-read a changed file"
        case "check_failed": return "Handed back a failed check"
        case "visual_no": return "Visual check said no"
        case "regression": return "Blocked a change that broke a check"
        case "type_note": return "Reported type errors"
        case "recovered_call": return "Recovered a tool call"
        case "compaction": return "Compacted the context"
        default: return "Caught something"
        }
    }

    /// A count of one kind, as the outcome line says it: "2 loops stopped", "1 JavaScript error".
    public static func phrase(_ kind: String, _ count: Int) -> String {
        let one = count == 1
        switch kind {
        case "format": return "\(count) malformed \(one ? "reply" : "replies") fixed"
        case "early_finish": return "\(count) early \(one ? "finish" : "finishes") rejected"
        case "script_error": return "\(count) JavaScript \(one ? "error" : "errors")"
        case "loop": return "\(count) \(one ? "loop" : "loops") stopped"
        case "escaped_write": return "\(count) escaped \(one ? "write" : "writes") refused"
        case "path": return "\(count) \(one ? "path" : "paths") corrected"
        case "stale_edit": return "\(count) stale \(one ? "edit" : "edits") re-read"
        case "check_failed": return "\(count) failed \(one ? "check" : "checks") handed back"
        case "visual_no": return "\(count) visual \(one ? "check" : "checks") said no"
        case "regression": return "\(count) breaking \(one ? "change" : "changes") blocked"
        case "type_note": return "\(count) type error \(one ? "report" : "reports")"
        case "recovered_call": return "\(count) tool \(one ? "call" : "calls") recovered"
        case "compaction": return "\(count) \(one ? "compaction" : "compactions")"
        default: return "\(count) other"
        }
    }

    /// How many of each kind, in the order of `all`; kinds with none are left out.
    public static func counts(_ entries: [Caught]) -> [(kind: String, count: Int)] {
        var tally: [String: Int] = [:]
        for entry in entries { tally[entry.kind, default: 0] += 1 }
        let known = all.compactMap { kind in tally[kind].map { (kind: kind, count: $0) } }
        let other = tally.filter { !all.contains($0.key) }.sorted { $0.key < $1.key }.map { (kind: $0.key, count: $0.value) }
        return known + other
    }

    /// "Mason caught 3: 2 loops stopped, 1 JavaScript error", or nil when nothing was caught.
    public static func summary(_ entries: [Caught]) -> String? {
        guard !entries.isEmpty else { return nil }
        return "Mason caught \(entries.count): " + counts(entries).map { phrase($0.kind, $0.count) }.joined(separator: ", ")
    }

    /// Where an entry sits among the session's tool calls: just after the call it is about, else after the calls
    /// that had started by the time it happened.
    public static func position(_ entry: Caught, activities: [Activity]) -> Int {
        if let id = entry.activityId, let index = activities.firstIndex(where: { $0.id == id }) { return index + 1 }
        return activities.filter { $0.at <= entry.at }.count
    }
}

extension Agent {
    /// Adds an entry to the ledger of the session and of the request that is running, and tells the user interface.
    func caught(_ kind: String, _ detail: String, activity: UUID? = nil, session: inout Session) {
        let entry = Caught(kind: kind, activityId: activity, detail: String(detail.prefix(300)))
        session.caught = Array(((session.caught ?? []) + [entry]).suffix(2000))
        if !session.turns.isEmpty { session.turns[session.turns.count - 1].caught = (session.turns[session.turns.count - 1].caught ?? []) + [entry] }
        emit(.caught(entry))
    }
}

/// The strip beside the context counter: what Mason caught, how the checks stand, how fast the model writes and how
/// full its context is. Each part is left out when there is nothing true to say.
public enum LiveStrip {
    /// 5,445 → "5.4k", 32,768 → "32k": the request box's context count.
    public static func compact(_ tokens: Int) -> String {
        if tokens < 1000 { return String(tokens) }
        if tokens < 10000 {
            let tenths = Int((Double(tokens) / 100).rounded())
            return tenths % 10 == 0 ? "\(tenths / 10)k" : "\(tenths / 10).\(tenths % 10)k"
        }
        return "\(tokens / 1000)k"
    }

    /// The request box's footer count: "5.4k / 32k", or "none yet" before the server has said.
    public static func contextCount(_ session: Session) -> String {
        guard let used = session.promptTokens, let window = session.contextWindow, window > 0 else { return "none yet" }
        return compact(used) + " / " + compact(window)
    }

    /// How full the context is, from 0 to 1.
    public static func contextFraction(_ session: Session) -> Double {
        guard let used = session.promptTokens, let window = session.contextWindow, window > 0 else { return 0 }
        return min(1, Double(used) / Double(window))
    }

    /// - Parameter context: false leaves out the context count, which the request box's footer shows.
    public static func parts(_ session: Session, caught: Int? = nil, context: Bool = true) -> [String] {
        var parts: [String] = []
        let count = caught ?? (session.turns.last?.caught?.count ?? 0)
        if count > 0 { parts.append("Mason caught \(count)") }
        if let checks = session.turns.last?.checks, checks.waiting != true, !checks.results.isEmpty {
            let ran = checks.results.filter { $0.state != "notRun" }
            if !ran.isEmpty { parts.append("\(ran.filter { $0.state == "passed" }.count) of \(checks.results.count) checks pass") }
        }
        if let speed = session.tokensPerSecond, speed > 0 { parts.append(speed >= 10 ? "\(Int(speed.rounded())) tok/s" : String(format: "%.1f tok/s", speed)) }
        if context, let used = session.promptTokens, let window = session.contextWindow, window > 0 {
            parts.append(ModelMemory.label(used) + " / " + ModelMemory.label(window))
        }
        return parts
    }
}

extension ModelAbilities {
    /// The local models that declare image input, by their server's word when it was cached or by their files and card.
    public static func imageModels(_ models: [LocalModel], home: URL = DataHome.url) -> [(model: LocalModel, record: String)] {
        models.filter(\.startable).compactMap { model in
            let key = ModelRecords.key(file: model.path)
            guard readsImages(server: cached(key, home: home).flatMap { $0.source == "file" ? nil : $0 }, file: fromFile(model, home: home)) else { return nil }
            return (model, ModelJobs.imageRecord(ModelRecords.record(key, home: home)))
        }
    }

    /// Whether a local model reads images, by its cached server declaration, else its files and card.
    public static func readsImages(_ model: LocalModel, home: URL = DataHome.url) -> Bool {
        readsImages(server: cached(ModelRecords.key(file: model.path), home: home).flatMap { $0.source == "file" ? nil : $0 }, file: fromFile(model, home: home))
    }
}
