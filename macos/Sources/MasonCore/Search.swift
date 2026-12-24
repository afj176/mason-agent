import Foundation

/// What search_files looks for (docs/design/harness-parity.md §7): `pattern`, literal by default or a regular
/// expression, case-insensitive unless asked, with context lines around each match.
public struct SearchQuery: Equatable {
    public var pattern: String
    public var regex = false
    public var caseSensitive = false
    public var context = 0
    /// lines, files or count.
    public var outputMode = "lines"
    public static let modes = ["lines", "files", "count"]
    let expression: NSRegularExpression?

    public init(_ pattern: String, regex: Bool = false, caseSensitive: Bool = false, context: Int = 0, outputMode: String = "lines") throws {
        guard !pattern.isEmpty, pattern.count <= 400 else { throw MasonError("Search for 1–400 characters.") }
        guard SearchQuery.modes.contains(outputMode) else { throw MasonError("output_mode is lines, files or count.") }
        self.pattern = pattern; self.regex = regex; self.caseSensitive = caseSensitive
        self.context = max(0, min(10, context)); self.outputMode = outputMode
        if regex {
            do { expression = try NSRegularExpression(pattern: pattern, options: caseSensitive ? [] : [.caseInsensitive]) }
            catch { throw MasonError("pattern is not a valid regular expression: \(pattern)") }
        } else { expression = nil }
    }

    public static func == (a: SearchQuery, b: SearchQuery) -> Bool {
        a.pattern == b.pattern && a.regex == b.regex && a.caseSensitive == b.caseSensitive && a.context == b.context && a.outputMode == b.outputMode
    }

    /// Whether one line holds a match.
    func matches<S: StringProtocol>(_ line: S) -> Bool {
        if let expression {
            let text = String(line)
            return expression.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) != nil
        }
        return caseSensitive ? line.contains(pattern) : line.lowercased().contains(pattern.lowercased())
    }

    /// A quick look at a whole file before its lines: false means no line can match.
    func mayMatch(_ text: String) -> Bool {
        if regex { return true }
        return caseSensitive ? text.contains(pattern) : text.lowercased().contains(pattern.lowercased())
    }

    /// The query from search_files arguments; `query` is accepted as the older name of `pattern`.
    public static func from(_ arguments: [String: Any]) throws -> SearchQuery {
        guard let pattern = arguments["pattern"] as? String ?? arguments["query"] as? String else { throw MasonError("search_files needs a pattern.") }
        func flag(_ key: String) -> Bool { arguments[key] as? Bool ?? ((arguments[key] as? String).map { $0.lowercased() == "true" } ?? false) }
        let context = arguments["context"] as? Int ?? (arguments["context"] as? String).flatMap { Int($0) } ?? 0
        return try SearchQuery(pattern, regex: flag("regex"), caseSensitive: flag("case_sensitive"), context: context,
                               outputMode: (arguments["output_mode"] as? String)?.lowercased() ?? "lines")
    }
}

/// Ripgrep, when one is installed or bundled: it narrows the files the scanner reads. The files it is given are the
/// ones the ignore engine listed, so the results are the scanner's either way.
public enum Ripgrep {
    public static var disabled = false
    static func path(for workspace: Workspace? = nil) -> String? {
        if disabled { return nil }
        let bundled = Bundle.main.bundleURL.appendingPathComponent("Contents/Resources/rg").path
        if FileManager.default.isExecutableFile(atPath: bundled) { return bundled }
        return OwnPrograms.find("rg", in: OwnPrograms.usual + LoginPath.shared.folders, for: workspace)
    }

    /// The files among `paths` that hold a match, in their order; nil when ripgrep is not there or failed.
    static func filter(_ paths: [String], query: SearchQuery, in workspace: Workspace) -> [String]? {
        guard !paths.isEmpty, let rg = path(for: workspace) else { return nil }
        let process = Process()
        process.executableURL = URL(fileURLWithPath: rg)
        process.environment = OwnPrograms.environment(for: workspace)
        process.currentDirectoryURL = workspace.root
        var arguments = ["--no-config", "--files-with-matches", "--no-ignore", "--hidden", "--no-messages", "--max-filesize", "2M"]
        if !query.regex { arguments.append("--fixed-strings") }
        if !query.caseSensitive { arguments.append("--ignore-case") }
        process.arguments = arguments + ["-e", query.pattern, "--"] + paths
        let output = Pipe()
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        do { try process.run() } catch { return nil }
        let data = output.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        // 0: matches, 1: none, 2: an error (an expression ripgrep reads differently, say): the scanner reads them all.
        guard process.terminationStatus == 0 || process.terminationStatus == 1 else { return nil }
        let hits = Set(String(decoding: data, as: UTF8.self).split(separator: "\n").map { line -> String in
            let name = String(line)
            return name.hasPrefix("./") ? String(name.dropFirst(2)) : name
        })
        return paths.filter { hits.contains($0) }
    }
}

extension Workspace {
    /// The search over `paths` with `query`. Lines mode pages by matches; files and count page by files.
    public func search(_ query: SearchQuery, in paths: [String], limit: Int = 100, skip: Int = 0, from: (file: Int, line: Int)? = nil) throws -> (matches: [SearchMatch], next: (file: Int, line: Int)?) {
        let first = from?.file ?? 0
        guard first < paths.count else { return ([], nil) }
        let rest = Array(paths[first...])
        // Ripgrep narrows the files to read; positions still count in `paths`.
        var position: [String: Int] = [:]
        for (offset, path) in rest.enumerated() where position[path] == nil { position[path] = first + offset }
        let candidates = Ripgrep.filter(rest, query: query, in: self) ?? rest
        var matches: [SearchMatch] = []
        var seen = 0
        for path in candidates {
            let index = position[path] ?? first
            guard let url = try? resolve(path), let data = try? Data(contentsOf: url), data.count <= Workspace.maxFileBytes,
                  !data.prefix(8192).contains(0) else { continue }
            let text = String(decoding: data, as: UTF8.self)
            guard query.mayMatch(text) else { continue }
            let lines = text.split(omittingEmptySubsequences: false, whereSeparator: { $0 == "\n" || $0 == "\r\n" || $0 == "\r" })
            let startLine = index == first ? (from?.line ?? 0) : 0
            if query.outputMode != "lines" {
                guard startLine == 0 else { continue }
                let count = lines.reduce(0) { $0 + (query.matches($1) ? 1 : 0) }
                guard count > 0 else { continue }
                seen += 1
                if seen <= skip { continue }
                matches.append(SearchMatch(path: path, line: count, text: ""))
                if matches.count >= limit { return (matches, (index + 1, 0)) }
                continue
            }
            for (offset, line) in lines.enumerated() {
                let number = offset + 1
                if number <= startLine || !query.matches(line) { continue }
                seen += 1
                if seen <= skip { continue }
                var match = SearchMatch(path: path, line: number, text: String(line.prefix(300)))
                if query.context > 0 {
                    match.before = lines[max(0, offset - query.context)..<offset].map { String($0.prefix(300)) }
                    match.after = lines[(offset + 1)..<min(lines.count, offset + 1 + query.context)].map { String($0.prefix(300)) }
                }
                matches.append(match)
                if matches.count >= limit { return (matches, (index, number)) }
            }
        }
        return (matches, nil)
    }

    /// The result text search_files gives the model, in the asked output mode.
    public static func searchReport(_ matches: [SearchMatch], query: SearchQuery) -> String {
        switch query.outputMode {
        case "files": return matches.map(\.path).joined(separator: "\n")
        case "count": return matches.map { "\($0.path): \($0.line)" }.joined(separator: "\n")
        default:
            guard query.context > 0 else { return matches.map { "\($0.path):\($0.line): \($0.text)" }.joined(separator: "\n") }
            return matches.map { match in
                let before = match.before.enumerated().map { "\(match.path)-\(match.line - match.before.count + $0.offset)- \($0.element)" }
                let after = match.after.enumerated().map { "\(match.path)-\(match.line + 1 + $0.offset)- \($0.element)" }
                return (before + ["\(match.path):\(match.line): \(match.text)"] + after).joined(separator: "\n")
            }.joined(separator: "\n--\n")
        }
    }
}
