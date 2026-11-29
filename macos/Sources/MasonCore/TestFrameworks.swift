import Foundation

/// One marker of a framework: a file (a glob relative to the folder) that, when `contains` / `lacks` are given, must or
/// must not contain that text.
public struct TestMarker: Equatable, Sendable {
    public var file: String
    public var contains: String?
    public var lacks: String?
}

/// One row of the shared test framework catalog (shared/test-proof/frameworks.json).
public struct TestFramework: Equatable, Sendable {
    public var key: String
    public var name: String
    public var language: String
    public var group: String
    public var markers: [TestMarker]
    public var tests: [String]
    public var program: [String]
    public var command: String
    public var report: String
    public var reader: String
    public var buildDirs: [String]?
    public var exclusive = false
}

/// A framework found in a folder of the project, with the program that runs it.
public struct TestSuite: Equatable, Sendable {
    public var framework: TestFramework
    /// The suite's folder, absolute.
    public var folder: String
    public var program: String
    public var buildDir: String?
    /// The folder relative to the project root; "" for the root.
    public var relative: String = ""
    public var label: String { framework.name + (relative.isEmpty ? "" : " in " + relative) }
}

/// Finds the project's test suites from its own files (docs/design/test-proof.md §1). Nothing is configured: a row
/// matches a folder when one of its marker files is there and its program can be found. The same rules as Windows'
/// CodeTestFrameworks and Linux's.
public enum TestFrameworks {
    public static let maxSuites = 4
    static let maxDepth = 3
    static let skipped: Set<String> = [
        "node_modules", ".git", ".hg", ".svn", "vendor", ".venv", "venv", "target", "build", "dist", "bin", "obj", "out", ".gradle", ".idea", ".vs",
        "__pycache__", ".mason-sandbox", ".mason", ".cache", ".tox", ".nox", ".pytest_cache", "_build", "deps", ".dart_tool", ".build", "zig-cache", ".zig-cache",
        "dist-newstyle", ".stack-work",
    ]
    static let skippedLower = Set(skipped.map { $0.lowercased() })
    static func isSkipped(_ name: String) -> Bool { skippedLower.contains(name.lowercased()) }

    public static let catalog: [TestFramework] = (try? parse(catalogJSON)) ?? []

    public static func parse(_ json: String) throws -> [TestFramework] {
        guard let root = try JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any], let rows = root["frameworks"] as? [[String: Any]] else {
            throw MasonError("The test framework catalog is not readable.")
        }
        return rows.map { e in
            func s(_ name: String) -> String { e[name] as? String ?? "" }
            func a(_ name: String) -> [String] { (e[name] as? [Any])?.map { $0 as? String ?? "" } ?? [] }
            let markers = ((e["markers"] as? [[String: Any]]) ?? []).map { TestMarker(file: $0["file"] as? String ?? "", contains: $0["contains"] as? String, lacks: $0["lacks"] as? String) }
            return TestFramework(key: s("key"), name: s("name"), language: s("language"), group: s("group"), markers: markers, tests: a("tests"),
                                 program: a("program"), command: s("command"), report: s("report"), reader: s("reader"),
                                 buildDirs: e["buildDirs"] == nil ? nil : a("buildDirs"), exclusive: e["exclusive"] as? Bool ?? false)
        }
    }

    static func trimmed(_ root: String) -> String {
        var path = URL(fileURLWithPath: root).standardizedFileURL.path
        while path.count > 1, path.hasSuffix("/") { path.removeLast() }
        return path
    }

    static func join(_ folder: String, _ relative: String) -> String {
        URL(fileURLWithPath: folder).appendingPathComponent(relative).standardizedFileURL.path
    }

    /// Every folder's suites, the root's first.
    /// - Parameter find: finds a row's program in a folder; tests pass their own so detection does not depend on what is installed.
    public static func suites(_ root: String, hasWorkflow: ((String) -> Bool)? = nil, find: ((TestFramework, String) -> String?)? = nil) -> [(folder: String, suites: [TestSuite])] {
        let root = trimmed(root)
        var byFolder: [(folder: String, suites: [TestSuite])] = []
        for folder in folders(root) {
            var found: [TestSuite] = []
            var groups = Set<String>()
            // Groups a parent folder already runs: a nested folder of the same kind counts only with its own project file
            // (a nested package.json), not because it holds test files (a pytest project's tests/ folder).
            let inherited = Set(byFolder.filter { folder.hasPrefix($0.folder + "/") }.flatMap { $0.suites.map(\.framework.group) })
            for framework in catalog {
                if groups.contains(framework.group) { continue }
                let markers = inherited.contains(framework.group) ? framework.markers.filter { !isTestPattern(framework, $0.file) } : framework.markers
                if !markers.contains(where: { matches(folder, $0) }) { continue }
                guard let program = find != nil ? find!(framework, folder) : findProgram(framework, folder: folder, hasWorkflow: hasWorkflow) else { continue }
                var build: String?
                if let dirs = framework.buildDirs, !dirs.isEmpty {
                    build = dirs.map { join(folder, $0) }.first { isDirectory($0) }
                    if build == nil { continue }
                }
                let relative = folder == root ? "" : String(folder.dropFirst(root.count + 1))
                let suite = TestSuite(framework: framework, folder: folder, program: program, buildDir: build, relative: relative)
                if framework.exclusive { found = [suite]; break }
                found.append(suite); groups.insert(framework.group)
            }
            if !found.isEmpty { byFolder.append((folder, found)) }
        }
        return byFolder
    }

    /// The suites that cover `changed` (paths relative to the root). Each changed file belongs to the suites of the
    /// deepest folder that has any; at most four run.
    public static func detect(_ root: String, changed: [String], hasWorkflow: ((String) -> Bool)? = nil, find: ((TestFramework, String) -> String?)? = nil) -> [TestSuite] {
        let root = trimmed(root)
        let byFolder = suites(root, hasWorkflow: hasWorkflow, find: find)
        var chosen: [TestSuite] = []
        for path in changed {
            let full = path.isEmpty ? root : join(root, path)
            guard let owner = byFolder.filter({ full == $0.folder || full.hasPrefix($0.folder + "/") }).max(by: { $0.folder.count < $1.folder.count }) else { continue }
            for suite in owner.suites where !chosen.contains(suite) { chosen.append(suite) }
        }
        return Array(chosen.prefix(maxSuites))
    }

    /// The root and its folders up to three levels down, skipping dependency, build and tool folders and links.
    static func folders(_ root: String) -> [String] {
        var result: [String] = []
        var pending: [(String, Int)] = [(root, 0)]
        var index = 0
        while index < pending.count {
            let (folder, depth) = pending[index]; index += 1
            result.append(folder)
            if depth >= maxDepth { continue }
            for name in children(folder, directories: true) {
                if isSkipped(name) || name.hasPrefix(".") { continue }
                pending.append((folder + "/" + name, depth + 1))
            }
        }
        return result
    }

    /// The names of a folder's sub-folders (or files), sorted, never following links.
    static func children(_ folder: String, directories: Bool) -> [String] {
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: folder) else { return [] }
        return names.filter { name in
            let path = folder + "/" + name
            guard let attributes = try? FileManager.default.attributesOfItem(atPath: path), let type = attributes[.type] as? FileAttributeType else { return false }
            if type == .typeSymbolicLink { return false }
            return directories ? type == .typeDirectory : type == .typeRegular
        }.sorted { $0.lowercased() < $1.lowercased() }
    }

    static func isDirectory(_ path: String) -> Bool {
        var directory: ObjCBool = false
        return FileManager.default.fileExists(atPath: path, isDirectory: &directory) && directory.boolValue
    }

    static func isFile(_ path: String) -> Bool {
        var directory: ObjCBool = false
        return FileManager.default.fileExists(atPath: path, isDirectory: &directory) && !directory.boolValue
    }

    /// A marker that names test files (test_*.py, spec/*_spec.lua) rather than a project file.
    static func isTestPattern(_ framework: TestFramework, _ marker: String) -> Bool {
        framework.tests.contains { globMatches($0, marker) }
    }

    static func matches(_ folder: String, _ marker: TestMarker) -> Bool {
        for file in glob(folder, marker.file) {
            if marker.contains == nil && marker.lacks == nil { return true }
            guard let size = (try? FileManager.default.attributesOfItem(atPath: file))?[.size] as? NSNumber, size.intValue <= 2_000_000,
                  let data = FileManager.default.contents(atPath: file) else { continue }
            let text = String(decoding: data, as: UTF8.self).replacingOccurrences(of: "\r\n", with: "\n")
            if let contains = marker.contains, !text.contains(contains) { continue }
            if let lacks = marker.lacks, text.contains(lacks) { continue }
            return true
        }
        return false
    }

    /// Files under `folder` matching a relative glob (*, ?, **/), at most three levels down and never inside skipped folders.
    public static func glob(_ folder: String, _ pattern: String) -> [String] {
        guard let regex = globRegex(pattern) else { return [] }
        let depth = pattern.contains("**") ? maxDepth : pattern.filter { $0 == "/" }.count
        var found: [String] = []
        var pending: [(String, String, Int)] = [(folder, "", 0)]
        while let (current, prefix, level) = pending.popLast() {
            for name in children(current, directories: false) where matches(regex, prefix + name) { found.append(current + "/" + name) }
            if level < depth {
                for name in children(current, directories: true) where !isSkipped(name) { pending.append((current + "/" + name, prefix + name + "/", level + 1)) }
            }
        }
        return found
    }

    public static func globRegex(_ pattern: String) -> NSRegularExpression? {
        var out = "^"
        let chars = Array(pattern)
        var i = 0
        while i < chars.count {
            let c = chars[i]
            if c == "*", i + 1 < chars.count, chars[i + 1] == "*" {
                let slash = i + 2 < chars.count && chars[i + 2] == "/"
                out += slash ? "(?:.*/)?" : ".*"; i += slash ? 3 : 2; continue
            }
            if c == "*" { out += "[^/]*" } else if c == "?" { out += "[^/]" } else { out += NSRegularExpression.escapedPattern(for: String(c)) }
            i += 1
        }
        return try? NSRegularExpression(pattern: out + "$", options: [.caseInsensitive])
    }

    static func matches(_ regex: NSRegularExpression, _ text: String) -> Bool {
        regex.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)) != nil
    }

    public static func globMatches(_ pattern: String, _ path: String) -> Bool { globRegex(pattern).map { matches($0, path) } ?? false }

    /// Whether a changed file (relative to the project root) is one of the suite's test files.
    public static func isTestFile(_ suite: TestSuite, root: String, path: String) -> Bool {
        let full = join(trimmed(root), path), folder = trimmed(suite.folder)
        guard full.hasPrefix(folder + "/") else { return false }
        let relative = String(full.dropFirst(folder.count + 1))
        return suite.framework.tests.contains { globMatches($0, relative) }
    }

    /// The first of the row's programs that exists: a relative path in the suite folder, or a name on the PATH. A
    /// program with spaces ("bundle exec rspec") is found by its first word.
    public static func findProgram(_ framework: TestFramework, folder: String, hasWorkflow: ((String) -> Bool)? = nil) -> String? {
        for alternative in framework.program {
            if alternative.hasPrefix("workflow:") {
                if hasWorkflow?(String(alternative.dropFirst("workflow:".count))) == true { return alternative }
                continue
            }
            let words = alternative.split(separator: " ", maxSplits: 1).map(String.init)
            guard let first = words.first else { continue }
            guard let found = first.contains("/") ? local(folder, first) : onPath(first) else { continue }
            let quoted = found.contains(" ") ? "\"" + found + "\"" : found
            return words.count > 1 ? quoted + " " + words[1] : quoted
        }
        return nil
    }

    static func local(_ folder: String, _ relative: String) -> String? {
        let path = join(folder, relative.hasPrefix("./") ? String(relative.dropFirst(2)) : relative)
        return isFile(path) ? path : nil
    }

    static func onPath(_ name: String) -> String? {
        for directory in (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map(String.init) where directory.hasPrefix("/") {
            let full = directory + "/" + name
            if isFile(full), FileManager.default.isExecutableFile(atPath: full) { return full }
        }
        return nil
    }
}
