import Foundation

/// One ignore engine (docs/design/harness-parity.md §1): nested .gitignore files, .git/info/exclude, the global git
/// excludes file and .masonignore, with git's own pattern rules. It filters listing, search and the repository map;
/// it never blocks reading or editing a path the model names.
public final class IgnoreRules: @unchecked Sendable {
    struct Rule {
        let base: String        // the folder the rule's file is in, project-relative ("" for the root)
        let regex: NSRegularExpression
        let negated: Bool
        let folderOnly: Bool
    }

    public let root: URL
    private let lock = NSLock()
    private var rules: [String: [Rule]] = [:]   // by folder, project-relative
    private let global: [Rule]

    public init(root: URL, home: String = NSHomeDirectory()) {
        self.root = root
        var top: [Rule] = []
        if let file = IgnoreRules.globalExcludesFile(root: root, home: home), let text = try? String(contentsOfFile: file, encoding: .utf8) {
            top += IgnoreRules.parse(text, base: "")
        }
        if let text = try? String(contentsOf: root.appendingPathComponent(".git/info/exclude"), encoding: .utf8) { top += IgnoreRules.parse(text, base: "") }
        global = top
    }

    /// core.excludesFile from the user's git configuration, or git's default ~/.config/git/ignore.
    static func globalExcludesFile(root: URL, home: String) -> String? {
        for config in [root.appendingPathComponent(".git/config").path, home + "/.gitconfig", (ProcessInfo.processInfo.environment["XDG_CONFIG_HOME"] ?? home + "/.config") + "/git/config"] {
            guard let text = try? String(contentsOfFile: config, encoding: .utf8) else { continue }
            var inCore = false
            for raw in text.split(whereSeparator: \.isNewline) {
                let line = raw.trimmingCharacters(in: .whitespaces)
                if line.hasPrefix("[") { inCore = line.lowercased().hasPrefix("[core") ; continue }
                guard inCore, let equals = line.firstIndex(of: "=") else { continue }
                guard line[..<equals].trimmingCharacters(in: .whitespaces).lowercased() == "excludesfile" else { continue }
                var value = line[line.index(after: equals)...].trimmingCharacters(in: .whitespaces).trimmingCharacters(in: CharacterSet(charactersIn: "\""))
                if value.hasPrefix("~/") { value = home + value.dropFirst() }
                return value
            }
        }
        let fallback = (ProcessInfo.processInfo.environment["XDG_CONFIG_HOME"] ?? home + "/.config") + "/git/ignore"
        return FileManager.default.fileExists(atPath: fallback) ? fallback : nil
    }

    /// The rules of the ignore files in one folder, read once.
    private func folderRules(_ folder: String) -> [Rule] {
        lock.lock(); defer { lock.unlock() }
        if let known = rules[folder] { return known }
        var found: [Rule] = []
        let url = folder.isEmpty ? root : root.appendingPathComponent(folder)
        for name in [".gitignore", ".masonignore"] {
            if let text = try? String(contentsOf: url.appendingPathComponent(name), encoding: .utf8) { found += IgnoreRules.parse(text, base: folder) }
        }
        rules[folder] = found
        return found
    }

    /// Whether a project-relative path is ignored. Later rules win, deeper files after shallower ones, as in git;
    /// a path inside an ignored folder is ignored too.
    /// `parentsChecked` is for a walk that already left out ignored folders.
    public func ignored(_ path: String, isFolder: Bool, parentsChecked: Bool = false) -> Bool {
        let parts = path.split(separator: "/").map(String.init)
        guard !parts.isEmpty else { return false }
        if parts.contains(".git") { return true }
        // A parent folder that is ignored hides everything under it.
        for depth in 1..<max(1, parts.count) where !parentsChecked && depth < parts.count {
            if decide(parts.prefix(depth).joined(separator: "/"), isFolder: true) == true { return true }
        }
        return decide(path, isFolder: isFolder) ?? false
    }

    private func decide(_ path: String, isFolder: Bool) -> Bool? {
        let parts = path.split(separator: "/").map(String.init)
        var candidates = global
        var folder = ""
        candidates += folderRules("")
        for part in parts.dropLast() {
            folder = folder.isEmpty ? part : folder + "/" + part
            candidates += folderRules(folder)
        }
        var verdict: Bool?
        for rule in candidates {
            if rule.folderOnly, !isFolder { continue }
            let relative: String
            if rule.base.isEmpty { relative = path } else {
                guard path.hasPrefix(rule.base + "/") else { continue }
                relative = String(path.dropFirst(rule.base.count + 1))
            }
            if rule.regex.firstMatch(in: relative, range: NSRange(relative.startIndex..., in: relative)) != nil { verdict = !rule.negated }
        }
        return verdict
    }

    /// The rules of one ignore file, in order.
    static func parse(_ text: String, base: String) -> [Rule] {
        var parsed: [Rule] = []
        for raw in text.split(whereSeparator: \.isNewline) {
            var line = String(raw)
            while line.hasSuffix(" ") && !line.hasSuffix("\\ ") { line.removeLast() }
            if line.isEmpty || line.hasPrefix("#") { continue }
            var negated = false
            if line.hasPrefix("!") { negated = true; line.removeFirst() } else if line.hasPrefix("\\!") || line.hasPrefix("\\#") { line.removeFirst() }
            var folderOnly = false
            if line.hasSuffix("/") { folderOnly = true; line.removeLast() }
            guard !line.isEmpty else { continue }
            // A pattern with a slash before its end is anchored to its file's folder; otherwise it matches at any depth.
            let anchored = line.contains("/")
            if line.hasPrefix("/") { line.removeFirst() }
            guard let regex = try? NSRegularExpression(pattern: "^" + (anchored ? "" : "(?:.*/)?") + translate(line) + "$") else { continue }
            parsed.append(Rule(base: base, regex: regex, negated: negated, folderOnly: folderOnly))
        }
        return parsed
    }

    /// A glob as a regular expression: ** crosses folders, * and ? stay inside one, [...] is a class.
    static func translate(_ glob: String) -> String {
        var out = ""
        let chars = Array(glob)
        var index = 0
        while index < chars.count {
            let c = chars[index]
            if c == "*" {
                if index + 1 < chars.count, chars[index + 1] == "*" {
                    let slashAfter = index + 2 < chars.count && chars[index + 2] == "/"
                    let atStart = index == 0 || chars[index - 1] == "/"
                    if atStart && slashAfter { out += "(?:.*/)?"; index += 3; continue }
                    out += ".*"; index += 2; continue
                }
                out += "[^/]*"
            } else if c == "?" {
                out += "[^/]"
            } else if c == "[" , let close = chars[(index + 1)...].firstIndex(of: "]") {
                var body = String(chars[(index + 1)..<close])
                if body.hasPrefix("!") { body = "^" + body.dropFirst() }
                out += "[" + body.replacingOccurrences(of: "\\", with: "\\\\") + "]"
                index = close + 1
                continue
            } else if c == "\\", index + 1 < chars.count {
                out += NSRegularExpression.escapedPattern(for: String(chars[index + 1])); index += 2; continue
            } else {
                out += NSRegularExpression.escapedPattern(for: String(c))
            }
            index += 1
        }
        return out
    }
}
