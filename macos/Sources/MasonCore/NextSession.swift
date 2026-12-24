import Foundation

extension SessionStore {
    /// The session that takes the place of another one in `mason`, after /new or once that one is deleted. It takes the
    /// choices for new sessions from Settings and goes on at the same access level. Full access belongs to the session it was
    /// given, so it doesn't go on (docs/design/access.md).
    public func create(after previous: Session, in workspace: String) throws -> Session {
        var next = try create(workspace: workspace, permission: previous.permission == .fullAccess ? .reviewEdits : previous.permission)
        next.askOnly = previous.askOnly
        ChangesDefaults.load(home: folder.deletingLastPathComponent()).apply(to: &next)
        try save(next)
        return next
    }
}
