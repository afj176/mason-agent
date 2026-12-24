import Foundation

/// What a call that went wrong says to the model and in the thread. Whatever a tool ran into is that call's result, and the
/// run goes on; only the user's Stop, a limit or a problem in Mason itself ends it (docs/design/review-fixes.md §7).
enum ToolFailure {
    /// A step that was given up although nobody pressed Stop.
    static let tookTooLong = "This did not finish in the time Mason gives it, so it was stopped. Try something smaller, or another way."

    static func words(_ error: Error) -> String {
        if error is CancellationError { return tookTooLong }
        return (error as? MasonError)?.description ?? error.localizedDescription
    }
}
