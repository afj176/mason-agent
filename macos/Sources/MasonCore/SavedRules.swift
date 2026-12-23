import Foundation

/// What a saved rule is called, and how one is made (docs/design/review-fixes.md §1).
extension ApprovalRules.Rule {
    private var isEmpty: Bool { prefix.unicodeScalars.allSatisfy(\.properties.isWhitespace) }

    /// A rule for commands or edits that names nothing. It can refuse, but it no longer allows anything.
    public var isIdle: Bool { deny != true && isEmpty && (CommandRules.isCommandTool(tool) || EditRules.isEditTool(tool)) }

    /// What the rule is for, as the list in Settings shows it.
    public var covers: String {
        if prefix.isEmpty { return isIdle ? "Any, no longer used" : "Any" }
        return EditRules.isEditTool(tool) ? prefix : "Starts with " + prefix
    }

    /// The whole rule on one line: "Always allow run command · git status".
    public var label: String {
        (deny == true ? "Always deny " : "Always allow ") + tool.replacingOccurrences(of: "_", with: " ") + (prefix.isEmpty ? isIdle ? " (any, no longer used)" : " (any)" : " · " + prefix)
    }

    /// What a step this rule refused shows.
    public var denied: String { ApprovalRules.deniedBy + (prefix.isEmpty ? "any" : prefix) }

    /// What the model hears when this rule refuses a command or an edit: what it names, and not to look for a way around it.
    public func refusal(edit: Bool) -> String {
        let never = edit ? "change " + (isEmpty ? "any file" : prefix) : "run " + (isEmpty ? "any command" : "\"" + prefix + "\"")
        return "A saved rule for this project says never to \(never). Don't try it another way. If the request needs it, ask the user."
    }
}

extension ApprovalRules {
    static let deniedBy = "Denied by project rule · "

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
}
