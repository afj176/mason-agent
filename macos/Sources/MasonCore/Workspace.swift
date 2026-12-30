import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// The path with every link followed, as the system itself names it. On macOS this keeps the /private prefix of
/// temporary folders, which the sandbox and directory listings use; Foundation's own resolution drops it.
func realPath(_ path: String) -> String {
    guard let resolved = realpath(path, nil) else { return path }
    defer { free(resolved) }
    return String(cString: resolved)
}

public struct MasonError: Error, CustomStringConvertible, LocalizedError {
    public let description: String
    /// True when the model server could not be reached or answered with an HTTP error, so the run ends as model_unavailable.
    public var modelUnavailable = false
    public init(_ description: String) { self.description = description }
    public static func unavailable(_ description: String) -> MasonError { var error = MasonError(description); error.modelUnavailable = true; return error }
    /// The HTTP status the model server answered with, when it answered with an error.
    public var httpStatus: Int?
    /// What it answered with then, as it came; `description` holds only the server's words.
    var answer: String?
    public static func http(_ status: Int, _ description: String) -> MasonError { var error = unavailable(description); error.httpStatus = status; return error }
    /// True when a path was rejected: outside the project, absolute, or naming excluded content.
    public var invalidPath = false
    /// The model server's connection went away mid-reply (harness-parity §2).
    public var connectionLost = false
    /// The reply stream stopped before it said it was done.
    public var incomplete = false
    /// The server's Retry-After, in seconds.
    public var retryAfter: TimeInterval?
    /// The step was retried and the server still dropped it: the run pauses with Continue instead of failing.
    public var dropped = false
    /// The model's reply repeated itself and was stopped (docs/design/repeating-replies.md §1).
    public var repeated = false
    static func rejected(_ description: String) -> MasonError { var error = MasonError(description); error.invalidPath = true; return error }
    public var errorDescription: String? { description }
}

public struct SearchMatch: Equatable {
    public let path: String
    /// The line number; in files and count output, the number of matching lines.
    public let line: Int
    public let text: String
    /// Context lines before and after, when asked for.
    public var before: [String] = []
    public var after: [String] = []
    public init(path: String, line: Int, text: String) { self.path = path; self.line = line; self.text = text }
}

/// A project folder. Every file tool goes through `resolve`, which keeps paths inside the folder,
/// refuses links that lead out of it, and never addresses credentials or dependency folders.
public struct Workspace {
    public let root: URL
    /// The project this folder belongs to: itself, or the one a background run has its copy of. What the user chose or wrote
    /// down for a project is looked up under it, so it holds in the copy too.
    public let project: String

    /// The only names refused by name are secrets: git's internals, private keys and .env files (harness-parity §1).
    /// What a listing or search leaves out comes from the project's ignore files (IgnoreRules), never from a list.
    static let excludedFolders: Set<String> = [".git"]
    static let secretSuffixes = [".pem", ".key", ".pfx", ".p12", ".kdbx", ".keychain", ".keychain-db", ".mobileprovision"]
    public static let maxFileBytes = 2 * 1024 * 1024

    public init(path: String, project: String? = nil) throws {
        let url = URL(fileURLWithPath: Workspace.real(path))
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDirectory), isDirectory.boolValue else {
            throw MasonError("Open an existing project folder.")
        }
        root = url
        self.project = project.map(Workspace.real) ?? url.path
    }
    /// The folder a session works in, and the project that one belongs to.
    public init(_ session: Session) throws { try self.init(path: session.workspace, project: session.project) }
    private static func real(_ path: String) -> String { realPath(URL(fileURLWithPath: path).standardizedFileURL.path) }

    static func forbidden(_ name: String) -> Bool {
        let lower = name.lowercased()
        return excludedFolders.contains(lower) || lower == ".env" || lower.hasPrefix(".env.") || lower.hasPrefix("id_rsa") || lower.hasPrefix("id_ed25519")
            || secretSuffixes.contains { lower.hasSuffix($0) }
    }

    /// Names that no listing shows, whatever the ignore files say.
    static func unlisted(_ name: String) -> Bool { forbidden(name) || name == ".DS_Store" || name == ".svn" || name == ".hg" }

    /// The project-relative path for the ways small models name the project itself: "/", "/workspace",
    /// "/workspace/<rest>", "./", the absolute project folder and "<project folder>/<rest>". nil for any other path,
    /// which is then taken as written (and anything else absolute is refused).
    public func alias(_ path: String) -> String? {
        let given = path.trimmingCharacters(in: .whitespaces)
        if given == "/" || given == "/workspace" || given == "/workspace/" || given == "./" { return "." }
        if given.hasPrefix("/workspace/") { return Workspace.rest(given.dropFirst("/workspace/".count)) }
        var bases = [root.path]
        // macOS names temporary folders both with and without /private.
        if root.path.hasPrefix("/private/") { bases.append(String(root.path.dropFirst("/private".count))) }
        for base in bases {
            if given == base || given == base + "/" { return "." }
            if given.hasPrefix(base + "/") { return Workspace.rest(given.dropFirst(base.count + 1)) }
        }
        return nil
    }

    static func rest(_ rest: Substring) -> String {
        let trimmed = rest.drop { $0 == "/" }
        return trimmed.isEmpty ? "." : String(trimmed)
    }

    /// The file URL for a project-relative path, or an error when the path leaves the project or names excluded content.
    public func resolve(_ given: String) throws -> URL {
        let relative = alias(given) ?? given
        let shown = relative.count > 160 ? String(relative.prefix(160)) + "…" : relative
        guard !relative.isEmpty, relative.count <= 1000, !relative.hasPrefix("/"), !relative.hasPrefix("~"),
              !relative.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) else {
            throw MasonError.rejected("Rejected path \"\(shown)\". Use a path relative to the project folder.")
        }
        let parts = relative.split(separator: "/", omittingEmptySubsequences: true).map(String.init).filter { $0 != "." }
        let excluded = MasonError.rejected("Rejected path \"\(shown)\". It is outside the project or addresses excluded content.")
        guard !parts.contains(".."), !parts.contains(where: Workspace.forbidden) else { throw excluded }
        let url = parts.reduce(root) { $0.appendingPathComponent($1) }
        // A link inside the project must not lead out of it. For a file that does not exist yet, check its nearest existing parent.
        var existing = url
        while !FileManager.default.fileExists(atPath: existing.path), existing.path.count > root.path.count { existing.deleteLastPathComponent() }
        let real = realPath(existing.path)
        guard real == root.path || real.hasPrefix(root.path + "/") else {
            throw MasonError.rejected("Rejected path \"\(shown)\". It follows a link out of the project.")
        }
        // Nor may it lead to one of the names refused above, as `example.txt` can to `.env` and `settings` to `.git`.
        let below = real.dropFirst(root.path.count).split(separator: "/").map(String.init)
        guard !below.contains(where: Workspace.forbidden) else { throw excluded }
        return url
    }

    public func read(_ relative: String) throws -> String {
        let url = try resolve(relative)
        var isDirectory: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDirectory) else { throw MasonError("\(relative) does not exist.") }
        guard !isDirectory.boolValue else { throw MasonError("\(relative) is a folder. Use list_files.") }
        let data = try Data(contentsOf: url)
        guard data.count <= Workspace.maxFileBytes else { throw MasonError("\(relative) is larger than 2 MiB.") }
        guard let text = String(data: data, encoding: .utf8) else { throw MasonError("\(relative) is not UTF-8 text.") }
        return text
    }

    public func exists(_ relative: String) -> Bool {
        guard let url = try? resolve(relative) else { return false }
        return FileManager.default.fileExists(atPath: url.path)
    }

    public func write(_ relative: String, _ content: String) throws {
        let url = try resolve(relative)
        guard content.utf8.count <= Workspace.maxFileBytes else { throw MasonError("Refusing to write more than 2 MiB to \(relative).") }
        try Workspace.put(Data(content.utf8), at: url)
    }

    /// Writes a file in one go. One that was there keeps its permissions, so a script stays executable.
    static func put(_ data: Data, at url: URL) throws {
        let files = FileManager.default, known = try? files.attributesOfItem(atPath: url.path)
        try files.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: url, options: .atomic)
        guard known?[.type] as? FileAttributeType == .typeRegular, let mode = known?[.posixPermissions] else { return }
        try? files.setAttributes([.posixPermissions: mode], ofItemAtPath: url.path)
    }

    static func isExecutable(_ attributes: [FileAttributeKey: Any]) -> Bool { ((attributes[.posixPermissions] as? NSNumber)?.intValue ?? 0) & 0o100 != 0 }
    func isExecutable(_ relative: String?) -> Bool {
        guard let relative, let url = try? resolve(relative), let attributes = try? FileManager.default.attributesOfItem(atPath: url.path) else { return false }
        return Workspace.isExecutable(attributes)
    }

    /// Everyone who may read the file may run it then, or nobody.
    static func setExecutable(_ url: URL, _ on: Bool) {
        let files = FileManager.default
        guard let mode = ((try? files.attributesOfItem(atPath: url.path))?[.posixPermissions] as? NSNumber)?.intValue else { return }
        try? files.setAttributes([.posixPermissions: on ? mode | (mode & 0o444) >> 2 : mode & ~0o111], ofItemAtPath: url.path)
    }

    /// A file's bytes, or nil when it does not exist. Used to compare and restore files of any kind.
    public func data(_ relative: String) throws -> Data? {
        let url = try resolve(relative)
        guard FileManager.default.fileExists(atPath: url.path) else { return nil }
        return try Data(contentsOf: url)
    }

    public func write(_ relative: String, data: Data) throws {
        try Workspace.put(data, at: resolve(relative))
    }

    public func delete(_ relative: String) throws {
        let url = try resolve(relative)
        if FileManager.default.fileExists(atPath: url.path) { try FileManager.default.removeItem(at: url) }
    }

    /// Project-relative file paths in a stable order, skipping what the project's ignore files ignore and other version
    /// control folders. `truncated` is true when the limit cut the listing.
    public func files(under relative: String = ".", limit: Int = 2000) throws -> (paths: [String], truncated: Bool) {
        var unused = WalkNotes()
        return try files(under: relative, limit: limit, notes: &unused)
    }

    /// The same, with what is there and was not listed.
    func files(under relative: String = ".", limit: Int, notes: inout WalkNotes) throws -> (paths: [String], truncated: Bool) {
        let ignore = IgnoreRules(root: root)
        let named = alias(relative) ?? relative
        let start = named == "." || named.isEmpty ? root : try resolve(named)
        guard start == root || FileManager.default.fileExists(atPath: start.path) else { throw MasonError("\(relative) does not exist.") }
        var found: [String] = []
        // Each folder travels with its project-relative prefix, so the result never depends on how the system spells the root.
        let startPrefix = start.path == root.path ? "" : Workspace.typed(String(start.path.dropFirst(root.path.count + 1)), in: root.path) + "/"
        var pending = [(start, startPrefix)]
        var truncated = false
        while let (folder, prefix) = pending.popLast(), !truncated {
            // Sort names once. Construct URLs only for folders and inspect links without following them.
            let directory = folder.path
            guard let entries = try? FileManager.default.contentsOfDirectory(atPath: directory) else { notes.leftOut.insert(String(prefix.dropLast())); continue }
            for listed in entries.sorted() {
                if Workspace.unlisted(listed) { continue }
                var metadata = stat()
                guard lstat(directory + "/" + listed, &metadata) == 0 else { notes.leftOut.insert(prefix + listed); continue }
                let name = Workspace.typed(listed, in: directory)
                let kind = metadata.st_mode & mode_t(S_IFMT)
                let isFolder = kind == mode_t(S_IFDIR)
                guard isFolder || kind == mode_t(S_IFREG), !ignore.ignored(prefix + name, isFolder: isFolder, parentsChecked: true) else { notes.leftOut.insert(prefix + name); continue }
                if isFolder { pending.append((folder.appendingPathComponent(name, isDirectory: true), prefix + name + "/")); continue }
                if found.count >= limit {
                    truncated = true
                    notes.cut = (String(prefix.dropLast()), name); notes.unseen = Set(pending.map { String($0.1.dropLast()) })
                    break
                }
                found.append(prefix + name)
            }
        }
        return (found.sorted(), truncated)
    }

    /// A name as people, models and Git write it. The folder of a Mac may list an "ü" as a "u" with its dots after it, and
    /// patterns and ignore rules compare letter by letter. Only where the disk has one file under both.
    private static func typed(_ name: String, in folder: String) -> String {
        guard !name.utf8.allSatisfy({ $0 < 128 }) else { return name }
        let composed = name.precomposedStringWithCanonicalMapping
        var one = stat(), other = stat()
        guard !composed.utf8.elementsEqual(name.utf8), lstat(folder + "/" + name, &one) == 0, lstat(folder + "/" + composed, &other) == 0,
              one.st_dev == other.st_dev, one.st_ino == other.st_ino else { return name }
        return composed
    }

    /// True when the path names a folder of the project ("." is the project itself).
    public func isFolder(_ relative: String) -> Bool {
        let named = alias(relative) ?? relative
        if named == "." || named.isEmpty { return true }
        guard let url = try? resolve(named) else { return false }
        var isDirectory: ObjCBool = false
        return FileManager.default.fileExists(atPath: url.path, isDirectory: &isDirectory) && isDirectory.boolValue
    }

    /// Case-insensitive text search over the project's UTF-8 files.
    public func search(_ query: String, limit: Int = 100, skip: Int = 0) throws -> [SearchMatch] {
        try search(query, in: try files(limit: 5000).paths, limit: limit, skip: skip).matches
    }

    /// Case-insensitive text search over the given files, in order. Binary files (a NUL byte in the first 8 KB) and
    /// files over 2 MiB are skipped. `from` resumes at a file and line a previous page stopped at, instead of counting
    /// `skip` matches again; `next` is where this page stopped when it filled up.
    public func search(_ query: String, in paths: [String], limit: Int = 100, skip: Int = 0, from: (file: Int, line: Int)? = nil) throws -> (matches: [SearchMatch], next: (file: Int, line: Int)?) {
        try search(SearchQuery(query), in: paths, limit: limit, skip: skip, from: from)
    }
}

/// A small wrapper over NSRegularExpression: each match as its groups, by number.
enum Rx {
    static func matches(_ pattern: String, in text: String, options: NSRegularExpression.Options = []) -> [[String]] {
        guard let expression = try? NSRegularExpression(pattern: pattern, options: options) else { return [] }
        return expression.matches(in: text, range: NSRange(text.startIndex..., in: text)).map { match in
            (0..<match.numberOfRanges).map { Range(match.range(at: $0), in: text).map { String(text[$0]) } ?? "" }
        }
    }
    static func first(_ pattern: String, in text: String, options: NSRegularExpression.Options = []) -> [String]? { matches(pattern, in: text, options: options).first }
}
