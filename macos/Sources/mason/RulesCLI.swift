import Foundation
import MasonCore

/// What a question shows, "Always allow…" and /rules (docs/design/review-fixes.md §1 and §22).
extension CLI {
    /// What is asked about. A command is shown whole, wrapped to the window, with its shell and folder under it; a long
    /// diff says how much it leaves out.
    func show(_ request: ApprovalRequest) {
        let bar = Term.paint(Term.yellow, "  ▌ "), width = max(20, Term.width - 6), edit = EditRules.isEditTool(request.tool)
        for line in Visible.wrap(request.title, width: width) { Term.line(bar + line) }
        if !request.place.isEmpty { for line in Visible.wrap(request.place, width: width) { Term.line(bar + Term.paint(Term.dim, line)) } }
        guard !request.detail.isEmpty else { return }
        if edit {
            for line in EditRows.cut(Visible.lines(request.detail), most: 40) {
                Term.line(bar + Term.paint(line.hasPrefix("+") ? Term.green : line.hasPrefix("-") ? Term.red : Term.dim, Term.clip(line, width)))
            }
            return
        }
        let detail = Visible.wrap(request.detail, width: width)
        let shown = SessionAllow.isCommand(request.tool) ? detail.count : min(40, detail.count)
        for line in detail.prefix(shown) { Term.line(bar + Term.paint(Term.dim, line)) }
        let more = detail.count - shown
        if more > 0 { Term.line(bar + Term.paint(Term.dim, "… \(more) more line\(more == 1 ? "" : "s")")) }
    }

    /// "Always allow…": what was offered, or what the user types instead. True when the rule is saved.
    func saveRule(_ request: ApprovalRequest) -> Bool {
        // A host is kept as it is: it is never the start of another one.
        if request.tool == "network" { return addRule { try ApprovalRules.make(request, typed: "", project: workspace.root.path) } }
        let offer = request.offer ?? "", what = request.files != nil ? "changes to" : Activity.label(request.tool) + (request.command != nil ? " when it starts with" : " for")
        Term.raw(false)
        Term.write("  Allow \(what) [\(Term.paint(Term.cyan, offer))] (Enter keeps it, a single - cancels): ")
        let typed = readLine()?.trimmingCharacters(in: .whitespaces)
        Term.raw(true)
        guard let typed, typed != "-" else { return false }
        return addRule { try ApprovalRules.make(request, typed: typed, project: workspace.root.path) }
    }

    func addRule(_ made: () throws -> ApprovalRules.Rule) -> Bool {
        do {
            let rule = try made()
            var rules = ApprovalRules(workspace: session.listedProject)
            try rules.add(rule)
            Term.line(Term.paint(Term.green, "  Saved: " + rule.label) + Term.paint(Term.dim, "  ·  /rules lists and removes them"))
            return true
        } catch {
            Term.line(Term.paint(Term.red, "  " + ((error as? MasonError)?.description ?? error.localizedDescription)))
            return false
        }
    }

    private static let saidRulesUnread = Box(false)
    /// That the project's rules can't be read, once, on stderr: apart from the answer a script reads.
    static func sayRulesUnread(_ words: String) {
        guard !saidRulesUnread.value else { return }
        saidRulesUnread.value = true
        FileHandle.standardError.write(Data((words + "\n").utf8))
    }

    func rules(_ rest: String) throws {
        var saved = ApprovalRules(workspace: session.listedProject)
        let words = rest.split(maxSplits: 1, whereSeparator: \.isWhitespace).map(String.init)
        let given = words.count > 1 ? words[1].trimmingCharacters(in: .whitespaces) : ""
        switch words.first?.lowercased() {
        case nil:
            if let problem = saved.problem { Term.line(Term.paint(Term.red, "  " + problem)); return }
            guard !saved.rules.isEmpty else {
                Term.line(Term.paint(Term.dim, "  No saved rules. Add one with /rules allow COMMAND or /rules deny COMMAND; for changes to files, /rules allow edits PATH or /rules deny edits PATH."))
                return
            }
            Term.line()
            for (index, rule) in saved.rules.enumerated() {
                let named = !rule.prefix.isEmpty ? rule.prefix : rule.isIdle ? "(any, no longer used)" : "(any)"
                Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(rule.deny == true ? Term.paint(Term.red, "deny ") : Term.paint(Term.green, "allow"))  \(Activity.label(rule.tool))  \(Term.paint(Term.cyan, named))")
            }
            Term.line(Term.paint(Term.dim, "  Remove one with /rules revoke NUMBER. Rules are shared with the desktop app."))
        case "revoke":
            try saved.mayChange()
            guard let number = Int(given), number >= 1, number <= saved.rules.count else { throw MasonError("Use /rules revoke NUMBER from the /rules list.") }
            let removed = saved.rules[number - 1]
            try saved.remove(at: number - 1)
            Term.line(Term.paint(Term.dim, "  Revoked: " + removed.label))
        case "allow", "deny":
            let edits = given.lowercased() == "edits" || given.lowercased().hasPrefix("edits ")
            _ = addRule {
                try ApprovalRules.make(tool: edits ? EditRules.tool : "run_command", allow: words[0].lowercased() == "allow", typed: edits ? String(given.dropFirst(5)) : given, project: workspace.root.path)
            }
        default: throw MasonError("Use /rules, /rules allow or deny COMMAND, /rules allow or deny edits PATH, or /rules revoke NUMBER.")
        }
    }
}
