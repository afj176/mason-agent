import Foundation

/// What the user chose for a project and Mason keeps outside it: its policy with the tools and skills that are off, its
/// notes, its saved rules, the sandbox choices for its commands and its internet setting. An experiment is a project of its
/// own beside it. It begins with all of these, and what is changed later stays where it is changed. A background run has no
/// choices of its own (`Workspace.project`).
struct ProjectChoices {
    private let project: String
    private let policy: ProjectPolicy?
    private let notes: [ProjectNote]
    private let rules: ApprovalRules
    private let sandbox: ProjectSandbox
    private let internet: String?

    /// Read before the copy is made. When one of the files can't be read there is no copy: what was off or refused would be
    /// back in it (docs/design/review-fixes.md §26).
    init(of project: String, for copy: String, home: URL) throws {
        self.project = realPath(project)
        policy = try Policies.current(Policies.saved(home, project).toChange(), project, true)
        notes = try ProjectNotes.toChange(home: home, workspace: project)
        rules = ApprovalRules(home: home, workspace: project)
        try rules.mayChange()
        let place = NetworkSettings.projectKey(project)
        sandbox = try SandboxSettings.saved(home).toChange()?[place] ?? ProjectSandbox()
        let mode = try NetworkSettings.projects(home).toChange()?[place]
        internet = mode.flatMap { NetworkSettings.modes.contains($0) ? $0 : nil }
        // An earlier copy with this name can have left files of its own, which these take the place of.
        let copy = SandboxPaths.absolute(copy)
        _ = try Policies.saved(home, copy).toChange()
        _ = try ProjectNotes.toChange(home: home, workspace: copy)
        try ApprovalRules(home: home, workspace: copy).mayChange()
    }

    func save(for copy: String, home: URL) throws {
        var policy = policy
        policy?.workspace = realPath(copy)
        try Policies.set(policy, home: home, workspace: copy)
        if notes != ProjectNotes.load(home: home, workspace: copy) { try ProjectNotes.save(notes, home: home, workspace: copy) }
        var kept = ApprovalRules(home: home, workspace: copy)
        if kept.rules != rules.rules { try kept.replace(with: rules) }
        // The folders and files of the project that are hidden from commands are hidden in the copy too.
        var sandbox = sandbox
        sandbox.unreadable += sandbox.unreadable.compactMap { SandboxPaths.copied($0, of: project, to: copy) }
        sandbox.writable = sandbox.writable.map { SandboxPaths.copied($0, of: project, to: copy) ?? $0 }
        if sandbox != SandboxSettings.project(home: home, workspace: copy) { try SandboxSettings.save(sandbox, home: home, workspace: copy) }
        if internet != NetworkSettings.project(home: home, workspace: copy) { try NetworkSettings.setProject(internet, home: home, workspace: copy) }
    }
}
