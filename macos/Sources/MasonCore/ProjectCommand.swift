import Foundation

/// A command from the project's own files that Mason starts by itself: a workflow before a check, the server for a page.
/// It is a command like any other (docs/design/review-fixes.md §4): the user sees it and answers, unless a saved rule or
/// the access level did.
public enum ProjectCommand {
    /// The question for a workflow of the project. Always allow saves the same rule as for one the model asked to run.
    static func question(_ name: String, _ workflow: ProjectWorkflows.Workflow, _ what: String) -> ApprovalRequest {
        ApprovalRequest(tool: "run_workflow", title: "Run the workflow \(name): \(ProjectWorkflows.commandLine(workflow))",
                        detail: "The project's workflow \(name), from mason.workflows.json. " + what + " It is not sandboxed.",
                        subject: "workflow " + name, place: ApprovalRequest.place(shell: ApprovalRequest.shellName, directory: nil))
    }

    /// What the saved rules say: those for the command line and those for the workflow's name. A refusal wins; nil asks.
    static func answered(_ rules: ApprovalRules, _ name: String, _ workflow: ProjectWorkflows.Workflow) -> Bool? {
        let command = ProjectWorkflows.commandLine(workflow), subject = "workflow " + name
        if rules.denies(tool: "run_command", subject: command) || rules.denies(tool: "run_workflow", subject: subject) { return false }
        return rules.allows(tool: "run_command", subject: command) || rules.allows(tool: "run_workflow", subject: subject) ? true : nil
    }
}

extension Agent {
    /// Whether the user trusts the session's folder.
    func trusts(_ session: Session) -> Bool { Trust.trusted(session.workspace, home: trustHome ?? home) }

    /// Tells the user, once, that a run nobody was asked about went on without parts of the project.
    func sayLeftOut(_ session: inout Session) {
        guard !saidLeftOut, helperScope == nil, !session.turns.isEmpty else { return }
        saidLeftOut = true
        session.turns[session.turns.count - 1].leftOut = true
        emit(.leftOut)
    }

    /// Whether a workflow the project starts by itself may run now. In Auto it runs in the sandbox and at Full access
    /// outside it, as any command; below those the user is asked. A saved rule answers at every level.
    func mayRun(_ name: String, _ workflow: ProjectWorkflows.Workflow, session: inout Session) async -> Bool {
        if let saved = ProjectCommand.answered(ApprovalRules(home: home, workspace: session.workspace), name, workflow) { return saved }
        if session.permission.allowsAuto { return true }
        // What a hook said about the model's last call does not answer for this one.
        hookAllows = false
        defer { allowedNote = nil }
        return await allowed(ProjectCommand.question(name, workflow, "Mason runs it by itself before it checks the work, with your account."), session: &session)
    }
}
