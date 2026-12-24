import Foundation

/// Project instructions, layered as in Codex and Claude Code (docs/design/harness-parity.md §4): the user's own file,
/// then the repository root, then each folder down to the file being worked on. AGENTS.md and CLAUDE.md count the
/// same, CLAUDE.local.md is read too, `@path` imports are followed one level (Imports says which), and too long is
/// clipped with a note.
public enum ProjectInstructions {
    public static let names = ["AGENTS.md", "CLAUDE.md", "CLAUDE.local.md"]
    /// The user's files, relative to the home folder.
    public static let userFiles = [".mason/AGENTS.md", ".codex/AGENTS.md", ".claude/CLAUDE.md"]
    /// The most instructions a request carries.
    public static let limit = 16_000
    public static let clippedNote = "[Instructions clipped here: they are longer than 16,000 characters.]"

    /// The user's and the project root's instructions, for the system prompt; nil when there are none.
    public static func base(_ workspace: Workspace, imports: Imports) -> String? {
        var parts: [String] = []
        for file in userFiles {
            let url = URL(fileURLWithPath: imports.home).appendingPathComponent(file)
            if let text = read(url, imports: imports, personal: true) { parts.append("Your instructions (~/" + file + "):\n" + text) }
        }
        for name in names {
            if let text = read(workspace.root.appendingPathComponent(name), imports: imports) { parts.append("Project instructions (" + name + "):\n" + text) }
        }
        return parts.isEmpty ? nil : clip(parts.joined(separator: "\n\n"))
    }

    /// The instructions of the folders between the root and `path` (a project-relative file or folder) that are not
    /// in `included` yet; `included` gains them. Nil when there are none new.
    public static func folders(toward path: String, in workspace: Workspace, included: inout Set<String>, imports: Imports) -> String? {
        let relative = workspace.alias(path) ?? path
        var folders = relative.split(separator: "/").map(String.init).filter { $0 != "." }
        guard !folders.isEmpty else { return nil }
        // A path to a file stops at its folder; a folder counts itself.
        if !workspace.isFolder(relative) { folders.removeLast() }
        var parts: [String] = []
        var current = ""
        for folder in folders {
            current = current.isEmpty ? folder : current + "/" + folder
            guard !included.contains(current) else { continue }
            included.insert(current)
            for name in names {
                guard let url = try? workspace.resolve(current + "/" + name), let text = read(url, imports: imports) else { continue }
                parts.append("Instructions for " + current + "/ (" + name + "):\n" + text)
            }
        }
        return parts.isEmpty ? nil : clip(parts.joined(separator: "\n\n"))
    }

    /// One file's text with its `@path` imports added after it, one level deep. A line whose file is not read stays as
    /// written, with the reason after it.
    static func read(_ url: URL, imports: Imports, personal: Bool = false) -> String? {
        guard let file = imports.open(url, personal: personal), let data = try? Data(contentsOf: URL(fileURLWithPath: file)), data.count <= 2 * 1024 * 1024 else { return nil }
        let text = String(decoding: data, as: UTF8.self).replacingOccurrences(of: "\r\n", with: "\n").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return nil }
        var lines: [String] = [], imported: [String] = [], fenced = false
        for written in text.components(separatedBy: "\n") {
            var line = written
            if line.trimmingCharacters(in: .whitespaces).hasPrefix("```") { fenced.toggle() }
            // "@path" at the start of a line or after a space, outside code fences. Without a path it is only a name.
            let targets = fenced ? [] : Rx.matches(#"(?:^|\s)@((?:~/|\.{0,2}/)?[A-Za-z0-9_\-./]+[A-Za-z0-9_\-])"#, in: written).map { $0[1] }.filter { $0.contains("/") || $0.contains(".") }
            for target in targets {
                let found = imports.find(target, from: url, personal: personal)
                if let refused = found.refused { line += (targets.count > 1 ? " [@" + target + " not read: " : " [not read: ") + refused + "]" }
                guard let path = found.file, let more = try? Data(contentsOf: URL(fileURLWithPath: path)), more.count <= 512 * 1024 else { continue }
                let body = String(decoding: more, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
                if !body.isEmpty { imported.append("Imported from @" + target + ":\n" + body) }
            }
            lines.append(line)
        }
        return ([lines.joined(separator: "\n")] + imported).joined(separator: "\n\n")
    }

    static func clip(_ text: String) -> String {
        text.count <= limit ? text : String(text.prefix(limit)) + "\n" + clippedNote
    }
}
