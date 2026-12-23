import Foundation

/// Files named with @ in a request, and the file finder behind the Files panel, ⌘P and the @ picker.
/// The same rules are in Windows CodeFileMentions.cs and Linux core/file_mentions.cpp.
public enum FileMentions {
    /// The most files one session keeps as references.
    public static let referenceLimit = 6
    public static let filterHint = "Filter files (⌘P)"
    public static let buttonTip = "Browse the project's files (⌘⇧E)"

    /// The partial name after an @ that the caret is in, or nil when the caret is not in one. The caret counts
    /// characters.
    public static func typing(_ text: String, caret: Int) -> String? {
        let chars = Array(text)
        let caret = max(0, min(caret, chars.count))
        var start = caret
        while start > 0, !chars[start - 1].isWhitespace, chars[start - 1] != "@" { start -= 1 }
        if start == 0 || chars[start - 1] != "@" { return nil }
        // An @ inside a word (an email address) is not a mention.
        if start >= 2, !chars[start - 2].isWhitespace { return nil }
        return String(chars[start..<caret])
    }

    /// Replaces the @partial the caret is in with @path and a space; returns the new text and caret.
    public static func insert(_ text: String, caret: Int, path: String) -> (text: String, caret: Int) {
        var chars = Array(text)
        var caret = max(0, min(caret, chars.count))
        let typed = typing(text, caret: caret) ?? ""
        var start = caret - typed.count - 1
        if start < 0 || chars[start] != "@" { start = caret; chars.insert("@", at: caret); caret += 1 }
        var end = caret
        while end < chars.count, !chars[end].isWhitespace { end += 1 }
        let inserted = Array("@" + quote(path) + " ")
        var rest = chars[end...]
        while rest.first == " " { rest = rest.dropFirst() }
        let result = Array(chars[..<start]) + inserted + Array(rest)
        return (String(result), start + inserted.count)
    }

    static func quote(_ path: String) -> String { path.contains(" ") ? "\"" + path + "\"" : path }

    /// Workspace files named as @path or @"path with spaces" in a request, in order, without repeats.
    public static func find(_ text: String, files: [String]) -> [String] {
        var found: [String] = []
        let exact = Set(files)
        let chars = Array(text)
        var i = 0
        while i < chars.count {
            defer { i += 1 }
            if chars[i] != "@" || (i > 0 && !chars[i - 1].isWhitespace) { continue }
            var token: String
            if i + 1 < chars.count, chars[i + 1] == "\"" {
                guard let close = chars[(i + 2)...].firstIndex(of: "\"") else { continue }
                token = String(chars[(i + 2)..<close]); i = close
            } else {
                var end = i + 1
                while end < chars.count, !chars[end].isWhitespace { end += 1 }
                var word = chars[(i + 1)..<end]
                while let last = word.last, ".,;:!?)'\"".contains(last) { word = word.dropLast() }
                token = String(word); i = end - 1
            }
            token = token.replacingOccurrences(of: "\\", with: "/")
            if token.hasPrefix("./") { token = String(token.dropFirst(2)) }
            if token.isEmpty { continue }
            let lowered = token.lowercased()
            let match = exact.contains(token) ? token : files.first { $0.lowercased() == lowered }
            if let match, !found.contains(match) { found.append(match) }
        }
        return found
    }

    /// Files matching what was typed: the name starting with it first, then the name containing it, then the path
    /// containing it, then the letters in order; shorter paths first within each.
    public static func suggest(_ query: String, files: [String], limit: Int = 8) -> [String] {
        let query = query.trimmingCharacters(in: .whitespacesAndNewlines).replacingOccurrences(of: "\\", with: "/")
        if query.isEmpty {
            return Array(files.sorted { a, b in
                let da = a.filter { $0 == "/" }.count, db = b.filter { $0 == "/" }.count
                if da != db { return da < db }
                if a.count != b.count { return a.count < b.count }
                return a.uppercased() < b.uppercased()
            }.prefix(limit))
        }
        let needle = query.lowercased()
        var ranked: [(rank: Int, path: String)] = []
        for file in files {
            let path = file.lowercased()
            let name = path.split(separator: "/", omittingEmptySubsequences: false).last.map(String.init) ?? path
            let rank = name.hasPrefix(needle) ? 0 : name.contains(needle) ? 1 : path.contains(needle) ? 2 : inOrder(path, needle) ? 3 : -1
            if rank >= 0 { ranked.append((rank, file)) }
        }
        return ranked.sorted { a, b in
            if a.rank != b.rank { return a.rank < b.rank }
            if a.path.count != b.path.count { return a.path.count < b.path.count }
            return a.path.uppercased() < b.path.uppercased()
        }.prefix(limit).map(\.path)
    }

    static func inOrder(_ file: String, _ query: String) -> Bool {
        let wanted = Array(query)
        var at = 0
        for c in file where at < wanted.count && c == wanted[at] { at += 1 }
        return at == wanted.count
    }

    /// Adds the files a request names to the session's references, up to the limit; returns the ones added.
    @discardableResult
    public static func attach(_ session: inout Session, request: String, files: [String]) -> [String] {
        var added: [String] = []
        var references = session.references ?? []
        for path in find(request, files: files) {
            if references.contains(where: { $0.lowercased() == path.lowercased() }) { continue }
            if references.count >= referenceLimit { break }
            references.append(path); added.append(path)
        }
        session.references = references.isEmpty ? nil : references
        return added
    }

    /// One row of the file tree: folders end in /, changed files carry their mark. `path` is the folder's or file's
    /// project-relative path.
    public struct TreeRow: Equatable {
        public let depth: Int
        public let name: String
        public let folder: Bool
        public let mark: String
        public let path: String
    }

    /// The file tree as rows for the command line and the Files panel.
    public static func tree(_ files: [String], marks: [String: String]) -> [TreeRow] {
        var rows: [TreeRow] = []
        var seen = Set<String>()
        let lowered = Dictionary(marks.map { ($0.key.lowercased(), $0.value) }, uniquingKeysWith: { _, last in last })
        for file in files.sorted(by: { compareTreeOrder($0, $1) < 0 }) {
            let parts = file.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
            var key = ""
            for (i, part) in parts.enumerated() {
                key = i == 0 ? part : key + "/" + part
                let folder = i < parts.count - 1
                guard seen.insert((key + (folder ? "/" : "")).lowercased()).inserted else { continue }
                rows.append(TreeRow(depth: i, name: part + (folder ? "/" : ""), folder: folder,
                                    mark: folder ? "" : lowered[file.lowercased()] ?? "", path: key))
            }
        }
        return rows
    }

    /// Folders before files at each level, then by name, the way the Files panel shows them.
    static func compareTreeOrder(_ a: String, _ b: String) -> Int {
        let x = a.split(separator: "/", omittingEmptySubsequences: false), y = b.split(separator: "/", omittingEmptySubsequences: false)
        for i in 0..<min(x.count, y.count) {
            let fx = i < x.count - 1, fy = i < y.count - 1
            if fx != fy { return fx ? -1 : 1 }
            let ux = x[i].uppercased(), uy = y[i].uppercased()
            if ux != uy { return ux < uy ? -1 : 1 }
        }
        return x.count == y.count ? 0 : x.count < y.count ? -1 : 1
    }

    /// A/M marks for the files a session changed (undone changes excluded).
    public static func marks(_ session: Session) -> [String: String] {
        var marks: [String: String] = [:]
        for entry in Keeping.merged(session) where Keeping.decision(session, path: entry.change.path, turn: entry.turn) != .undone {
            marks[entry.change.path] = entry.change.created ? "A" : "M"
        }
        return marks
    }

    // MARK: the files a request references

    /// The most characters of one referenced file the model is sent.
    public static let referenceCharacters = 60_000

    static let referencedHeader = "Files the user referenced, as they are now:"

    /// The referenced files with their contents, for the request's user message; nil when there are none.
    public static func context(_ session: Session, workspace: Workspace) -> String? {
        guard let references = session.references, !references.isEmpty else { return nil }
        var parts = [referencedHeader]
        for path in references {
            // A picture goes beside the request as an image, or as a note (harness-parity §13), not as text.
            if Documents.isImage(path) { parts.append("--- \(path)\n[an image: sent with the request]"); continue }
            do {
                var text = try workspace.read(path)
                if text.count > referenceCharacters { text = String(text.prefix(referenceCharacters)) + "\n[… cut at \(referenceCharacters) characters]" }
                parts.append("--- \(path)\n\(text)")
            } catch {
                parts.append("--- \(path)\n[not attached: \((error as? MasonError)?.description ?? error.localizedDescription)]")
            }
        }
        return parts.joined(separator: "\n\n")
    }

    // MARK: paths in replies

    /// The scheme of the links paths in replies become.
    public static let linkScheme = "mason-file"

    /// The project file a word of a reply names, with a line when it ends in :LINE; nil when it names none.
    public static func target(_ word: String, known: Set<String>) -> (path: String, line: Int)? {
        var token = word.replacingOccurrences(of: "\\", with: "/")
        if token.hasPrefix("./") { token = String(token.dropFirst(2)) }
        var line = 1
        // path:12 or path:12:5
        let pieces = token.split(separator: ":", omittingEmptySubsequences: false)
        if pieces.count >= 2, pieces.count <= 3, pieces.dropFirst().allSatisfy({ !$0.isEmpty && $0.allSatisfy(\.isNumber) }) {
            token = String(pieces[0]); line = Int(pieces[1]).map { Int(bounded: $0) } ?? 1
        }
        guard !token.isEmpty, !token.contains("://") else { return nil }
        // Exact names only: replies are drawn often, and a set lookup keeps that cheap.
        return known.contains(token) ? (token, max(1, line)) : nil
    }

    /// The link for a project file: mason-file:PATH, with #L12 for a line.
    public static func link(_ path: String, line: Int = 1) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "/._-~")
        let encoded = path.addingPercentEncoding(withAllowedCharacters: allowed) ?? path
        return linkScheme + ":" + encoded + (line > 1 ? "#L\(line)" : "")
    }

    /// The file and line a mason-file link points at.
    public static func opened(_ url: URL) -> (path: String, line: Int)? {
        guard url.scheme == linkScheme else { return nil }
        // Apple's URL may hand the # back encoded as %23, so decode first and then read a trailing #L and digits.
        let raw = String(url.absoluteString.dropFirst(linkScheme.count + 1))
        guard var path = raw.removingPercentEncoding else { return nil }
        var line = 1
        if let hash = path.range(of: "#L", options: .backwards), let number = Int(path[hash.upperBound...]), number > 0 {
            line = Int(bounded: number); path = String(path[..<hash.lowerBound])
        }
        guard !path.isEmpty else { return nil }
        return (path, line)
    }

    /// Markdown with the project files a line names turned into links: `code` spans and bare words that are a file
    /// of the project (optionally with :LINE). Existing links and anything that is not a known file stay as written.
    public static func linkPaths(_ text: String, known: Set<String>) -> String {
        guard !known.isEmpty, !text.isEmpty else { return text }
        let chars = Array(text)
        var out = ""
        var i = 0
        func previousIsBoundary(_ at: Int) -> Bool { at == 0 || chars[at - 1].isWhitespace || chars[at - 1] == "(" && (at < 2 || chars[at - 2] != "]") }
        while i < chars.count {
            let c = chars[i]
            if c == "`" {
                if let close = chars[(i + 1)...].firstIndex(of: "`") {
                    let span = String(chars[i...close]), inner = String(chars[(i + 1)..<close])
                    let insideLink = i > 0 && chars[i - 1] == "["
                    if !insideLink, let found = target(inner, known: known) { out += "[\(span)](\(link(found.path, line: found.line)))" } else { out += span }
                    i = close + 1
                    continue
                }
                out.append(c); i += 1; continue
            }
            if !c.isWhitespace, c != "(", previousIsBoundary(i) {
                var end = i
                // A word with one of these in it names no file, so the rest of it isn't read.
                while end < chars.count, !chars[end].isWhitespace, !"`[](<>*".contains(chars[end]) { end += 1 }
                let word = chars[i..<end], whole = end == chars.count || chars[end].isWhitespace
                var core = word
                while let last = core.last, ".,;:!?'\")".contains(last) { core = core.dropLast() }
                if whole, !core.isEmpty, !core.contains(")") {
                    let trailing = String(word[(word.startIndex + core.count)...])
                    let named = String(core)
                    if named.contains("/") || named.contains("."), let found = target(named, known: known) {
                        out += "[\(named)](\(link(found.path, line: found.line)))" + trailing
                    } else {
                        out += String(word)
                    }
                    i = end
                    continue
                }
            }
            out.append(c); i += 1
        }
        return out
    }
}
