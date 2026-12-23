import Foundation

/// Saved rules for edits (docs/design/review-fixes.md §1). A rule names a file of the project or a folder that holds it,
/// and every file an edit touches is looked up: one denied file refuses all of it, and nothing is asked only when all of
/// them are allowed. A rule that refuses takes upper and lower case for the same, as most Mac disks do; for one that
/// allows, the disk has to say that both are one file.
public enum EditRules {
    /// The tool a rule for edits is kept under. It answers for every tool that writes a file; a rule kept under one of
    /// those tools allows only that one.
    public static let tool = "edits"

    public static func isEditTool(_ tool: String) -> Bool { tool == EditRules.tool || ["edit_file", "write_file"].contains(Agent.offeredName(tool)) }

    /// What the saved rules say about an edit of these files of the project, deny first. The offer is the folder of the
    /// first file without a rule, or the file itself when it is in the project folder.
    public static func judge(_ rules: [ApprovalRules.Rule], tool: String, project: String, files: [String], lookups: RuleLookups = .here) -> RuleVerdict {
        let known = rules.filter { $0.tool == "*" || isEditTool($0.tool) }.map { (rule: $0, names: clean($0.prefix)) }
        let root = lookups.real(RulePaths.trimmed(project))
        // Where a path of the project leads when its links are followed. One that leads out of it is no path of the project.
        func leads(_ path: [String]) -> [String] {
            let real = lookups.real(RulePaths.trimmed(root + "/" + path.joined(separator: "/")))
            return RulePaths.within(root, real) ? Array(RulePaths.pieces(real).dropFirst(RulePaths.pieces(root).count)) : [".."]
        }
        // Whether the folder or file these names say holds what is really there.
        func isIn(_ names: [String], _ path: [String]) -> Bool {
            guard holds(names, path) else { return false }
            let one = names.joined(separator: "/"), other = path.prefix(names.count).joined(separator: "/")
            return one.utf8.elementsEqual(other.utf8) || lookups.same(root + "/" + one, root + "/" + other)
        }
        let paths = files.map(clean), real = paths.map(leads)
        for (rule, names) in known where rule.deny == true {
            // A rule that names nothing can refuse everything, but it allows nothing.
            if names.isEmpty { return RuleVerdict(answer: .deny, rule: rule) }
            // A denied folder can itself be a link.
            let places = [names, leads(names)].filter { $0 != [".."] }
            if (paths + real).contains(where: { path in places.contains { holds($0, path) } }) { return RuleVerdict(answer: .deny, rule: rule) }
        }
        let allowed = known.filter { $0.rule.deny != true && !$0.names.isEmpty && (["*", EditRules.tool].contains($0.rule.tool) || Agent.offeredName($0.rule.tool) == Agent.offeredName(tool)) }
        var first: ApprovalRules.Rule?
        for (path, real) in zip(paths, real) {
            // Behind a link the name says one thing and the file is another: both have to pass.
            guard let rule = allowed.first(where: { isIn($0.names, path) && isIn($0.names, real) })?.rule else {
                return RuleVerdict(answer: .ask, offer: offer(path).flatMap { read($0, project: project).problem == nil && isIn(clean($0), real) ? $0 : nil })
            }
            first = first ?? rule
        }
        return first.map { RuleVerdict(answer: .allow, rule: $0) } ?? RuleVerdict(answer: .ask)
    }

    private static func holds(_ names: [String], _ path: [String]) -> Bool {
        names.count <= path.count && zip(names, path).allSatisfy { $0 == $1 || $0.folding(options: .caseInsensitive, locale: nil) == $1.folding(options: .caseInsensitive, locale: nil) }
    }

    /// The names in a path of the project, without . and ..; one that leaves the project keeps its .. and matches nothing.
    private static func clean(_ path: String) -> [String] {
        var names: [String] = []
        for name in RulePaths.pieces(path) where name != "." { if name == "..", let last = names.last, last != ".." { names.removeLast() } else { names.append(name) } }
        return names
    }

    private static func offer(_ path: [String]) -> String? {
        guard let file = path.last, path.first != ".." else { return nil }
        return path.count > 1 ? path.dropLast().joined(separator: "/") + "/" : file
    }

    /// The path of a new rule as it is kept: from the project, and with a / at the end of a folder. Or why it can't be a
    /// rule.
    public static func read(_ typed: String, project: String) -> (path: String, problem: String?) {
        let example = ", such as secrets/."
        var path = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        if path.utf8.count > 1, let quote = path.first, quote == "\"" || quote == "'", path.last == quote { path = String(path.dropFirst().dropLast()).trimmingCharacters(in: .whitespacesAndNewlines) }
        if path.isEmpty { return ("", "Type a file or a folder in the project" + example) }
        if path.utf16.count > CommandRules.maxRule { return ("", "A rule can have up to \(CommandRules.maxRule) characters.") }
        if path.unicodeScalars.contains(where: { $0.properties.generalCategory == .control }) { return ("", "Put the rule on one line.") }
        if path.utf8.contains(where: { $0 == UInt8(ascii: "*") || $0 == UInt8(ascii: "?") }) { return ("", "A rule covers everything in the folder it names. Leave out the *.") }
        let outside = "That is outside the project. Name a file or a folder in it" + example, isFolder = path.utf8.last == UInt8(ascii: "/")
        if path == "~" || path.hasPrefix("~/") { path = NSHomeDirectory() + path.dropFirst() }
        if RulePaths.isAbsolute(path) {
            let full = "/" + clean(path).joined(separator: "/"), root = RulePaths.trimmed(project)
            // /tmp/project is /private/tmp/project, and the project can be named by either.
            guard let (root, full) = [(root, full), (RuleLookups.here.real(root), RuleLookups.here.real(full))].first(where: { RulePaths.within($0.0, $0.1) }) else { return ("", outside) }
            path = RulePaths.pieces(full).dropFirst(RulePaths.pieces(root).count).joined(separator: "/")
        }
        let names = clean(path)
        if names.isEmpty { return ("", "That is the whole project. Name a file or a folder in it" + example) }
        if names.first == ".." { return ("", outside) }
        var there: ObjCBool = false
        let kept = names.joined(separator: "/")
        return (isFolder || FileManager.default.fileExists(atPath: RulePaths.trimmed(project) + "/" + kept, isDirectory: &there) && there.boolValue ? kept + "/" : kept, nil)
    }
}
