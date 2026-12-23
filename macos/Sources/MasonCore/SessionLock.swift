import Foundation

/// A session is open in one program at a time (docs/design/review-fixes.md §14). A program that has a session open holds
/// an flock on a small file next to it until it leaves the session or ends, whatever ends it. The commands Mason starts
/// don't inherit it.
public enum SessionLock {
    /// What mason says when another program has the session that was named.
    public static let elsewhereWords = "That session is open in another mason. Close it there, or start a new one with mason."
    /// What the app says about the session in view, which it shows for reading.
    public static let readingWords = "This session is open in another Mason. Close it there, or start a new session."
    /// Beside --resume, when newer sessions than the one it opened are in use: `titles` are theirs, newest first.
    public static func skippedWords(_ titles: [String]) -> String? {
        guard let first = titles.first else { return nil }
        return titles.count == 1 ? "“\(first)” is open in another mason. This is the newest session that is free."
            : "\(titles.count) newer sessions are open in another mason. This is the newest one that is free."
    }

    /// Whether something typed in `mason` leaves its session and the project's files as they are: a command that shows
    /// something, goes on in another session or sets up this computer. Only those run while Mason Agent works in the
    /// session. A command that isn't known here counts as one that changes them.
    public static func leavesAlone(_ typed: String) -> Bool {
        let words = typed.lowercased().split(separator: " ").map(String.init)
        let first = words.count > 1 ? words[1] : "", second = words.count > 2 ? words[2] : ""
        switch words.first ?? "" {
        case "/exit", "/quit", "/help", "/?", "/status", "/diff", "/files", "/new", "/resume", "/sessions", "/import", "/theme", "/steps",
             "/time", "/rules", "/generation", "/policy", "/sandbox", "/search", "/notes", "/note", "/schedule", "/schedules", "/task",
             "/tasks", "/bundle", "/bundles", "/languages", "/language", "/mcp", "/model", "/models", "/discover", "/roles", "/role",
             "/update", "/computer", "/window", "/windows": return true
        // A background run and an experiment have a folder of their own, and a fork its own session.
        case "/bg", "/experiment", "/experiments": return first != "apply"
        case "/fork": return second != "files"
        case "/skills", "/commands": return first != "new"
        case "/tools": return first != "add" || second != "skill"
        case "/deliver": return ["", "help", "review"].contains(first) || (first == "feedback" && second != "send")
        // Like /diff, but for the words that set something.
        case "/changes": return !["ask", "review", "keep", "commit"].contains(first)
        // Without a word after them they show how things are; so do these words.
        case "/access", "/permission", "/permissions", "/thinking", "/reasoning", "/agent", "/agents": return first.isEmpty
        case "/network": return ["", "help", "computer"].contains(first)
        case "/comment", "/comments", "/milestone", "/milestones": return ["", "help"].contains(first)
        case "/design": return ["", "list", "help", "export"].contains(first) || (first == "review" && second.isEmpty)
        default: return false
        }
    }

    /// This program's locks, by path. An flock belongs to the open file, so every store in the program shares one per
    /// session.
    private static var files: [String: Int32] = [:]
    private static let guarded = NSLock()

    private static func sameFile(_ descriptor: Int32, _ other: stat) -> Bool {
        var one = stat()
        return fstat(descriptor, &one) == 0 && one.st_dev == other.st_dev && one.st_ino == other.st_ino
    }
    /// Whether the open file is one of this program's locks, reached by another path to the same folder.
    private static func ours(_ descriptor: Int32) -> Bool {
        var found = stat()
        return fstat(descriptor, &found) == 0 && files.values.contains { sameFile($0, found) }
    }
    private static func lock(_ descriptor: Int32, _ how: Int32) -> Bool {
        while true {
            if flock(descriptor, how | LOCK_NB) == 0 { return true }
            if errno != EINTR { return false }
        }
    }

    /// Takes the session's lock for this program, until `release` or the program's end. True as well when this program
    /// has it already, and where files can't be locked at all; false while another program has it.
    static func take(_ file: URL) -> Bool {
        guarded.lock(); defer { guarded.unlock() }
        if files[file.path] != nil { return true }
        // Another program that only looks whether a session is in use has the lock for a moment, so a no is asked again.
        var tries = 0
        while tries < 5 {
            let descriptor = open(file.path, O_RDWR | O_CREAT | O_CLOEXEC, 0o600)
            guard descriptor >= 0 else { return true }
            guard lock(descriptor, LOCK_EX) else {
                // Files that can't be locked at all keep nobody out.
                let taken = errno == EWOULDBLOCK && !ours(descriptor)
                close(descriptor)
                if !taken { return true }
                tries += 1
                usleep(10_000)
                continue
            }
            // The program that had it may have taken the file away as it left; a lock on that one would hold nobody off.
            var there = stat()
            if stat(file.path, &there) == 0, sameFile(descriptor, there) {
                files[file.path] = descriptor
                return true
            }
            close(descriptor)
        }
        return false
    }

    static func has(_ file: URL) -> Bool { guarded.lock(); defer { guarded.unlock() }; return files[file.path] != nil }

    static func release(_ file: URL) {
        guarded.lock(); defer { guarded.unlock() }
        guard let descriptor = files.removeValue(forKey: file.path) else { return }
        unlink(file.path)
        _ = flock(descriptor, LOCK_UN)
        close(descriptor)
    }

    /// The lock files this program has in the folder.
    static func held(in folder: URL) -> [URL] {
        guarded.lock(); defer { guarded.unlock() }
        return files.keys.map { URL(fileURLWithPath: $0) }.filter { $0.deletingLastPathComponent().path == folder.path }
    }

    /// Whether another program has the lock now.
    static func elsewhere(_ file: URL) -> Bool {
        guarded.lock(); defer { guarded.unlock() }
        if files[file.path] != nil { return false }
        let descriptor = open(file.path, O_RDWR | O_CLOEXEC)
        guard descriptor >= 0 else { return false }
        defer { close(descriptor) }
        if lock(descriptor, LOCK_SH) { _ = flock(descriptor, LOCK_UN); return false }
        return errno == EWOULDBLOCK && !ours(descriptor)
    }
}
