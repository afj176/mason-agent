import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// Writing to a program or a connection that has gone is an ordinary error of that write, not the end of Mason
/// (docs/design/review-fixes.md §25).
public enum BrokenPipe {
    /// Called when the app or `mason` starts, and before Mason writes to a program it started. The signal gets a handler
    /// that does nothing. It is not set to be ignored: every program Mason starts would inherit that, and a loop writing to
    /// `head` would then never end.
    public static func handle() { _ = handled }
    private static let handled: Void = { _ = signal(SIGPIPE) { _ in } }()

    /// Ends this program as the signal would have: for `mason`, when what reads its output has gone (`mason … | head`).
    public static func end() {
        signal(SIGPIPE, SIG_DFL)
        raise(SIGPIPE)
    }
}
