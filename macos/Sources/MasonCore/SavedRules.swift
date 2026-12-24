import Foundation

/// What a saved rule is called, and how one is made (docs/design/review-fixes.md §1).
extension ApprovalRules.Rule {
    private var isEmpty: Bool { prefix.unicodeScalars.allSatisfy(\.properties.isWhitespace) }

    /// A rule that names nothing. It can refuse, but it allows nothing.
    public var isIdle: Bool { deny != true && isEmpty }

    /// What the rule is for, as the list in Settings shows it.
    public var covers: String {
        if prefix.isEmpty { return isIdle ? "Any, no longer used" : "Any" }
        return EditRules.isEditTool(tool) || deny != true && !CommandRules.isCommandTool(tool) ? prefix : "Starts with " + prefix
    }

    /// Whether the rule answers for this, which is no command and no edit: a workflow, a tool of a server, a site. One that
    /// allows is for exactly what it names, or with a / at its end for everything below it. One that refuses also holds for
    /// longer names, whatever their capitals: refusing too much is seen, refusing too little is not.
    func names(_ subject: String) -> Bool {
        if deny == true { return isEmpty || subject.lowercased().unicodeScalars.starts(with: prefix.lowercased().unicodeScalars) }
        if isEmpty { return false }
        // A site has no capitals of its own.
        if tool == "network" { return subject.lowercased() == prefix.lowercased() }
        let own = prefix.unicodeScalars, asked = subject.unicodeScalars
        guard asked.starts(with: own) else { return false }
        if asked.count == own.count { return true }
        guard own.last == "/", let below = String(String.UnicodeScalarView(asked.dropFirst(own.count))).removingPercentEncoding else { return false }
        // What leads out again is not below it.
        return !below.unicodeScalars.split(whereSeparator: { "/\\?#".unicodeScalars.contains($0) }).contains { $0.elementsEqual("..".unicodeScalars) }
    }

    /// The whole rule on one line: "Always allow run command · git status".
    public var label: String {
        (deny == true ? "Always deny " : "Always allow ") + tool.replacingOccurrences(of: "_", with: " ") + (prefix.isEmpty ? isIdle ? " (any, no longer used)" : " (any)" : " · " + prefix)
    }

    /// What a step this rule let through or refused shows.
    public var allowed: String { "Allowed by project rule · " + prefix }
    public var denied: String { "Denied by project rule · " + (prefix.isEmpty ? "any" : prefix) }

    /// What the model hears when this rule refuses a command or an edit: what it names, and not to look for a way around it.
    public func refusal(edit: Bool) -> String {
        let never = edit ? "change " + (isEmpty ? "any file" : prefix) : "run " + (isEmpty ? "any command" : "\"" + prefix + "\"")
        return "A saved rule for this project says never to \(never). Don't try it another way. If the request needs it, ask the user."
    }
}

extension ApprovalRules {
    /// What is said where the rules are listed when their file can't be read; nil when it can.
    public var problem: String? { isUnreadable ? what + " could not be read: \(file.lastPathComponent)." : nil }
    /// The same when a run starts.
    public var warning: String? { problem.map { $0 + " Rules that refuse don't apply until it is put right." } }

    /// Throws when the file can't be read: it is never written over, because everything in it would be lost
    /// (docs/design/review-fixes.md §26).
    public func mayChange() throws {
        if isUnreadable { throw MasonError(what + " could not be read, so nothing was changed. Repair or remove this file first: \(file.path)") }
    }

    /// What "Always allow…" would keep for a host.
    func offer(_ host: String) -> String? { isUnreadable ? nil : host }

    /// What the rules say about a host; nil asks the user.
    func site(_ host: String) -> Bool? { denies(tool: "network", subject: host) ? false : allows(tool: "network", subject: host) ? true : nil }

    /// What the rules say about a request, deny first, and what "Always allow…" would save for it. The paths of an edit
    /// start from `project`.
    public func judge(_ request: ApprovalRequest, project: String) -> RuleVerdict {
        if isUnreadable { return RuleVerdict(answer: .ask) }
        let tool = Agent.offeredName(request.tool), subject = request.subject
        if let command = request.command { return CommandRules.judge(rules, tool: tool, command: command) }
        if let files = request.files { return EditRules.judge(rules, tool: tool, project: project, files: files) }
        // Text of a command whose shell is not known can only be refused by a rule.
        if CommandRules.isCommandTool(tool) { return CommandRules.judge(rules, tool: tool, command: RuleCommand(subject, shell: .unknown, folder: project, project: project)) }
        if EditRules.isEditTool(tool) { return EditRules.judge(rules, tool: tool, project: project, files: [subject]) }
        let mine = rules.filter { ($0.tool == "*" || Agent.offeredName($0.tool) == tool) && $0.names(subject) }
        if let rule = mine.first(where: { $0.deny == true }) ?? mine.first { return RuleVerdict(answer: rule.deny == true ? .deny : .allow, rule: rule) }
        // A yes to the project's hooks is kept with them, and one to the clipboard for the session.
        let offers = !["hooks", "read_clipboard"].contains(tool) && !subject.isEmpty && subject.utf16.count <= CommandRules.maxRule
        return RuleVerdict(answer: .ask, offer: offers ? subject : nil)
    }

    /// Whether a rule lets through, or refuses, a request that is no command and no edit, such as one for a host.
    public func allows(tool: String, subject: String) -> Bool { judge(ApprovalRequest(tool: tool, title: "", detail: "", subject: subject), project: "/").answer == .allow }
    public func denies(tool: String, subject: String) -> Bool { judge(ApprovalRequest(tool: tool, title: "", detail: "", subject: subject), project: "/").answer == .deny }

    /// A rule typed by hand: in Settings, with /rules, or beside "Always allow…". Throws what is wrong with it. A path is
    /// kept from the project, with a / at the end of a folder.
    public static func make(tool: String, allow: Bool, typed: String, project: String) throws -> Rule {
        var tool = Agent.offeredName(tool), text = typed.trimmingCharacters(in: .whitespacesAndNewlines), problem: String?
        if EditRules.isEditTool(tool) { (text, problem) = EditRules.read(typed, project: project); tool = EditRules.tool }
        else if CommandRules.isCommandTool(tool) { problem = CommandRules.problem(text) }
        else if text.isEmpty { problem = "Type what the rule is for." }
        else if text.utf16.count > CommandRules.maxRule { problem = "A rule can have up to \(CommandRules.maxRule) characters." }
        if let problem { throw MasonError(problem) }
        return Rule(tool: tool, prefix: text, deny: allow ? nil : true)
    }

    /// The rule "Always allow…" saves for a question: what was offered, or what the user typed instead.
    public static func make(_ request: ApprovalRequest, typed: String, project: String) throws -> Rule {
        let text = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        return try make(tool: request.files != nil ? EditRules.tool : request.tool, allow: true, typed: text.isEmpty ? request.offer ?? "" : text, project: project)
    }
}

extension ApprovalRequest {
    /// What stands over the text "Always allow…" saves, and what to know about it.
    public var ruleWords: String { files != nil ? "Allow changes to" : command != nil ? "Allow when it starts with" : "Only for" }
    public var ruleNote: String {
        let kept = " Remove it in Settings › Approvals."
        if command != nil { return "Commands that start with this run without asking in this project. Each part of a chained command must be allowed." + kept }
        let below = files == nil && offer?.utf8.contains(UInt8(ascii: "/")) == true
        return (below ? "With / at the end it is for everything below. " : "") + "Saved for this project in your Mason profile." + kept
    }
}

/// The saved rule that answered a question while it waited in line, for its step to name.
final class SettledByRule: @unchecked Sendable {
    private let lock = NSLock()
    private var kept: ApprovalRules.Rule?
    var rule: ApprovalRules.Rule? { lock.withLock { kept } }

    /// The rules' answer. Nil asks the user.
    func answer(_ said: RuleVerdict) -> Bool? {
        guard said.answer != .ask, let rule = said.rule else { return nil }
        lock.withLock { kept = rule }
        return said.answer == .allow
    }
}

extension PatchPlan {
    /// Every file a patch names, both names of a move, as the patch writes them.
    static func named(_ patch: String) -> [String] {
        var names: [String] = []
        for op in (try? ApplyPatch.parse(patch)) ?? [] {
            names.append(op.path)
            if let to = op.moveTo { names.append(to) }
        }
        return names
    }
}

/// The saved rules in a run. A rule that refuses holds at every access level, also where nothing is asked.
extension Agent {
    /// Mason's data folder, with everything the user set up. `mason exec` reads it there too, and keeps what it writes in
    /// `home`, a journal of its own. Only a renewed sign-in of an MCP server goes back to where it came from: the old one
    /// may no longer work.
    var settingsHome: URL { trustHome ?? home }

    /// The rules of the project a session belongs to: a background run works in a copy of it, and a helper beside it.
    func savedRules(_ session: Session) -> ApprovalRules { ApprovalRules(home: settingsHome, workspace: session.listedProject) }

    /// Tells the user, once in a run, that the rules can't be read: those that refuse don't hold then.
    func sayRulesUnread(_ session: inout Session) {
        guard !saidRulesUnread, helperScope == nil, !session.turns.isEmpty, let words = savedRules(session).warning else { return }
        saidRulesUnread = true
        session.turns[session.turns.count - 1].rulesUnread = words
        emit(.rulesUnread(words))
    }

    /// The same about the project's workflows, which a run goes on without (docs/design/review-fixes.md §7).
    func sayWorkflowsUnread(_ session: inout Session, _ workspace: Workspace) {
        if !saidWorkflowsUnread { saidWorkflowsUnread = say(unread: ProjectWorkflows.unread(workspace), &session) }
    }

    /// The same about the language servers the user named, in a run that looks for one (docs/design/review-fixes.md §26).
    func sayServersUnread(_ session: inout Session) {
        if !saidServersUnread { saidServersUnread = say(unread: LanguageServers.problem(home: settingsHome), &session) }
    }

    private func say(unread words: String?, _ session: inout Session) -> Bool {
        guard helperScope == nil, let words, let last = session.turns.indices.last, session.turns[last].rulesUnread?.contains(words) != true else { return false }
        session.turns[last].rulesUnread = [session.turns[last].rulesUnread, words].compactMap { $0 }.joined(separator: "\n")
        emit(.rulesUnread(words))
        return true
    }

    /// What they say about a question. A refusal is kept for the step and for the model.
    func judged(_ request: ApprovalRequest, _ session: Session) -> RuleVerdict {
        let said = savedRules(session).judge(request, project: session.workspace)
        refusal = nil
        if said.answer == .deny, let rule = said.rule { refuse(rule, request) }
        return said
    }

    func refuse(_ rule: ApprovalRules.Rule, _ request: ApprovalRequest) {
        let named = request.command != nil || request.files != nil
        refusal = (rule.denied, named ? rule.refusal(edit: request.files != nil) : "A saved project rule denies this operation. Do not retry it; ask the user if it is required.")
    }

    /// What the model hears when a rule refuses this; nil when none does.
    func refused(_ request: ApprovalRequest, _ session: Session) -> String? { judged(request, session).answer == .deny ? refusal?.said : nil }
    func refused(_ command: RuleCommand, _ session: Session) -> String? { refused(ApprovalRequest(tool: "run_shell", title: "", detail: "", subject: command.text, command: command), session) }
    func refused(files: [String], _ session: Session) -> String? { refused(ApprovalRequest(tool: EditRules.tool, title: "", detail: "", subject: "", files: files), session) }
}
