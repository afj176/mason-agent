import Foundation

// A hook can rewrite what a request wrote, as a formatter does. That is Mason's own work and belongs to the request's change,
// so Undo takes it back too, and it is not taken for a version you saved (docs/design/review-fixes.md §2).

extension Agent {
    /// Runs your hooks for an event, and notes what they made of the files this request changed.
    func askHooks(_ event: String, _ subject: String = "", input: [String: Any], workspace: Workspace, session: inout Session) async -> HookOutcome {
        let changed: Snapshot.Files = Hooks.chosen(hooks, event: event, subject: subject).isEmpty ? [:] : asLeft(workspace, session)
        let said = await Hooks.run(hooks, event: event, subject: subject, input: input, project: workspace.root, sessionId: session.id.uuidString)
        noteRewrites(of: changed, workspace: workspace, session: &session)
        return said
    }

    /// The files this request changed that are still as it left them.
    func asLeft(_ workspace: Workspace, _ session: Session) -> Snapshot.Files {
        let changes: [FileChange] = session.turns.last?.changes ?? []
        var files = look(at: changes.map(\.path), known: snapshot, in: workspace)
        for change in changes where !change.left(files[change.path]?.data) { files.entries[change.path] = nil }
        return files
    }

    /// Notes what a hook made of these files.
    func noteRewrites(of files: Snapshot.Files, workspace: Workspace, session: inout Session) {
        let now = look(at: Array(files.entries.keys), known: files, in: workspace)
        let paths = record(Snapshot.changes(from: files, to: now), byCommand: nil, session: &session)
        if !paths.isEmpty { DesignHub.shared.post(workspace: session.workspace, paths: paths) }
    }

    /// These files as they are now. One that did not change since `known` is not read again.
    private func look(at paths: [String], known: Snapshot.Files, in workspace: Workspace) -> Snapshot.Files {
        var files: Snapshot.Files = [:], total = 0
        let started = Date()
        for path in paths {
            let url = try? workspace.resolve(path), entry = url.flatMap { Snapshot.entry($0, known: known[path], total: &total, started: started) }
            if let entry { files.entries[path] = entry } else if url.map({ FileManager.default.fileExists(atPath: $0.path) }) ?? true { files.unread.insert(path) }
        }
        return files
    }
}
