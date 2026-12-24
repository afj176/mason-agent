import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// What a walk of the project saw and did not list, and how far it came (docs/design/review-fixes.md §2).
struct WalkNotes {
    /// Paths that are there but not listed: what the ignore rules hide (a folder's name stands for all it holds), links
    /// and other things that are no plain file, and what can't be read. The project folder itself is "".
    var leftOut: Set<String> = []
    /// The folders still to visit when the limit ended the walk.
    var unseen: Set<String> = []
    /// The folder the limit was reached in, and the first name there that was not taken.
    var cut: (folder: String, name: String)?

    /// Whether `path` was there without being listed, or lies in a folder that was.
    func hides(_ path: String) -> Bool {
        !leftOut.isEmpty && WalkNotes.withParents(path).contains(where: leftOut.contains)
    }

    /// Whether the walk came to where `path` would be, so that a file it did not name was not there.
    func reached(_ path: String) -> Bool {
        if !unseen.isEmpty, WalkNotes.withParents(path).contains(where: unseen.contains) { return false }
        guard let cut, cut.folder.isEmpty || path.hasPrefix(cut.folder + "/") else { return true }
        return String(path.dropFirst(cut.folder.isEmpty ? 0 : cut.folder.count + 1).prefix { $0 != "/" }) < cut.name
    }

    /// "a/b/c.txt", "a/b", "a" and "", the project folder.
    static func withParents(_ path: String) -> [String] {
        var all = [path], rest = path[...]
        while let slash = rest.lastIndex(of: "/") { rest = rest[..<slash]; all.append(String(rest)) }
        return all + [""]
    }
}

extension Snapshot {
    /// The files of one capture by path, with what the capture knows it could not see.
    public struct Files: ExpressibleByDictionaryLiteral {
        var entries: [String: Entry]
        var notes = WalkNotes()
        /// Files that are still there but can't be read any more, such as one that grew too large: `entries` has them as they
        /// were last.
        var unread: Set<String> = []
        /// The files Git keeps although an ignore rule matches them, which are files like any other (docs/design/review-fixes.md
        /// §2); nil when Git was not asked. A capture hands them on to the next one of a run.
        var kept: [String]?
        var root: URL?
        /// When the capture began, by the clock files are stamped with.
        var began: Date?
        public init(dictionaryLiteral elements: (String, Entry)...) { entries = Dictionary(elements) { $1 } }
        public subscript(path: String) -> Entry? { entries[path] }
    }

    /// Now, as the disk stamps files: on Linux that clock runs a few milliseconds behind.
    static func diskClock() -> Date {
        #if canImport(Darwin)
        return Date()
        #else
        var now = timespec()
        clock_gettime(CLOCK_REALTIME_COARSE, &now)
        return Date(timeIntervalSince1970: Double(now.tv_sec) + Double(now.tv_nsec) / 1e9)
        #endif
    }

    /// When a file was made, which moving it does not change; nil when its disk does not keep that.
    static func born(_ path: String) -> Date? {
        let made: (seconds: Int, nanoseconds: Int)
        #if canImport(Darwin)
        var found = stat()
        guard lstat(path, &found) == 0 else { return nil }
        made = (found.st_birthtimespec.tv_sec, found.st_birthtimespec.tv_nsec)
        #else
        // Foundation gives the time of the last move here, and Swift's view of the C library leaves this call out.
        typealias Statx = @convention(c) (Int32, UnsafePointer<CChar>, Int32, UInt32, UnsafeMutableRawPointer) -> Int32
        guard let statx = dlsym(nil, "statx").map({ unsafeBitCast($0, to: Statx.self) }) else { return nil }
        var found = [Int64](repeating: 0, count: 32)
        let wanted: UInt32 = 0x800   // STATX_BTIME
        guard statx(AT_FDCWD, path, AT_SYMLINK_NOFOLLOW, wanted, &found) == 0, UInt32(truncatingIfNeeded: found[0]) & wanted != 0 else { return nil }
        made = (Int(found[10]), Int(UInt32(truncatingIfNeeded: found[11])))
        #endif
        return made.seconds > 0 ? Date(timeIntervalSince1970: Double(made.seconds) + Double(made.nanoseconds) / 1e9) : nil
    }

    /// What differs between two captures, in path order; `after` was taken with `before` as its `previous`. What only the
    /// earlier one left out counts as unchanged: nobody knows what was there then (docs/design/review-fixes.md §2).
    public static func changes(from before: Files, to after: Files) -> [Change] {
        var found: [Change] = []
        for (path, old) in before.entries where !after.unread.contains(path) {
            let now = after.entries[path]?.data
            if now != old.data { found.append(Change(path: path, before: old.data, after: now, executable: old.executable)) }
        }
        // Contents that are still there or that Undo brings back: such a file under a new name is no loss when Undo takes
        // the new name away.
        lazy var known = Dictionary(grouping: before.entries.filter { !after.unread.contains($0.key) }.values.map(\.data), by: \.count)
        for (path, new) in after.entries where before.entries[path] == nil && !before.notes.hides(path) {
            let looked = before.notes.reached(path)
            // The limit ended the earlier list before it came here: only a file made since then is new.
            if !looked { guard let born = new.born, let began = before.began, born >= began else { continue } }
            // A file that is older than the command came from elsewhere, perhaps from where no capture looks.
            let made = looked && (before.began.map { new.isSince($0) } ?? true || new.data.isEmpty || known[new.data.count]?.contains(new.data) == true)
            found.append(Change(path: path, before: nil, after: new.data, made: made, executable: new.executable))
        }
        return found.sorted { $0.path < $1.path }
    }
}

extension Snapshot.Entry {
    /// Whether the file was made after `moment`; where the disk does not say, whether it was written after it. A disk that
    /// keeps whole seconds only rounds them down.
    fileprivate func isSince(_ moment: Date) -> Bool {
        let time = (born ?? modified).timeIntervalSince1970, start = moment.timeIntervalSince1970
        return time >= start || (time == time.rounded(.down) && time == start.rounded(.down))
    }
}

extension Snapshot.Files {
    /// What a run once knew stays known: a file that the ignore rules hide now, that new ones pushed past the limit, or that
    /// can't be read any more. The project itself is asked about it (docs/design/review-fixes.md §2).
    mutating func keep(_ earlier: Snapshot.Files) {
        var project = Snapshot.Look(root: root)
        for (path, known) in earlier.entries where entries[path] == nil && (notes.hides(path) || !notes.reached(path)) {
            switch project.look(at: path, known: known) {
            case .there(let now): entries[path] = now
            case .unknown: entries[path] = known; unread.insert(path)
            case .gone: break
            }
        }
        // A file where one of these had its folder is new, and it has to go before the folder can come back.
        for path in project.inPlace where entries[path] == nil {
            if case .there(let now) = project.look(at: path) { entries[path] = now }
        }
        for path in kept ?? [] where entries[path] == nil && earlier.entries[path] == nil && entries.count < Snapshot.maxFiles {
            switch project.look(at: path) {
            case .there(let now): entries[path] = now
            case .unknown: notes.leftOut.insert(path)
            case .gone: break
            }
        }
    }
}

extension Snapshot {
    /// Asks the project about single files. A name counts only as its folder spells it: where letter case makes no
    /// difference, a renamed file would answer to its old name too.
    struct Look {
        enum Answer { case there(Entry), gone, unknown }
        private enum Folder { case holds(Set<String>), gone, unknown }

        let root: URL?
        private let started = Date()
        private var folders: [String: Folder] = [:], total = 0
        /// Files that stand where a folder was asked for.
        private(set) var inPlace: Set<String> = []
        init(root: URL?) { self.root = root }

        /// Unknown is what the project can't say: a folder on the way that can't be listed, a link, or a file over a limit.
        mutating func look(at path: String, known: Entry? = nil) -> Answer {
            let (parent, name) = Look.split(path)
            switch folder(parent) {
            case .unknown: return .unknown
            case .gone: return .gone
            case .holds(let names):
                guard names.contains(name) else { return .gone }
                switch kind(path) {
                case S_IFDIR: return .gone
                case S_IFREG:
                    guard let root, let entry = Snapshot.entry(root.appendingPathComponent(path), known: known, total: &total, started: started) else { return .unknown }
                    return .there(entry)
                default: return .unknown
                }
            }
        }

        private mutating func folder(_ path: String) -> Folder {
            if let known = folders[path] { return known }
            let found = read(path)
            folders[path] = found
            return found
        }

        private mutating func read(_ path: String) -> Folder {
            if !path.isEmpty {
                let (parent, name) = Look.split(path), above = folder(parent)
                guard case .holds(let names) = above else { return above }
                guard names.contains(name) else { return .gone }
                switch kind(path) {
                case S_IFDIR: break
                case S_IFREG: inPlace.insert(path); return .gone
                default: return .unknown
                }
            }
            guard let root, let names = try? FileManager.default.contentsOfDirectory(atPath: root.appendingPathComponent(path).path) else { return .unknown }
            return .holds(Set(names))
        }

        /// What stands at a path, not following a link; nil when that can't be said.
        private func kind(_ path: String) -> mode_t? {
            var found = stat()
            guard let root, lstat(root.appendingPathComponent(path).path, &found) == 0 else { return nil }
            return found.st_mode & S_IFMT
        }

        private static func split(_ path: String) -> (folder: String, name: String) {
            guard let slash = path.lastIndex(of: "/") else { return ("", path) }
            return (String(path[..<slash]), String(path[path.index(after: slash)...]))
        }
    }
}
