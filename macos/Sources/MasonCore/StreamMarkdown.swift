import Foundation

/// Answer text split into Markdown blocks as it streams (docs/design/live-runs.md, "Rendering"): paragraphs, code
/// fences and tables. Every block but the last is closed and never changes again, so a view can build it once; only
/// the open tail is parsed again as text arrives. A table is laid out once it closes.
public struct MarkdownBlock: Equatable, Sendable {
    public enum Kind: String, Equatable, Sendable { case prose, code, table }
    public var kind: Kind
    /// Prose and tables: their lines. Code: the lines inside the fence, without the fence lines.
    public var text: String
    /// The fence's language, when it names one.
    public var language: String
    /// False only for the block text is still arriving into.
    public var closed: Bool
}

public enum MarkdownBlocks {
    static func fence(_ line: String) -> Bool { line.trimmingCharacters(in: .whitespaces).hasPrefix("```") }
    static func tableLine(_ line: String) -> Bool { line.trimmingCharacters(in: .whitespaces).hasPrefix("|") }

    /// The blocks of `text`. With `final`, the text is complete and every block is closed.
    public static func split(_ text: String, final: Bool = false) -> [MarkdownBlock] {
        let lines = text.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n")
        var blocks: [MarkdownBlock] = []
        var current: [String] = [], kind = MarkdownBlock.Kind.prose, language = ""
        func close() {
            let joined = current.joined(separator: "\n")
            let body = kind == .code ? joined : joined.trimmingCharacters(in: .newlines)
            if kind == .code || !body.trimmingCharacters(in: .whitespaces).isEmpty { blocks.append(MarkdownBlock(kind: kind, text: body, language: language, closed: true)) }
            current = []; kind = .prose; language = ""
        }
        // The last piece after the final newline is a line still arriving; with `final` it is complete.
        var complete = lines
        let partial = complete.removeLast()
        if final || !partial.isEmpty { complete.append(partial) }
        for line in complete {
            if kind == .code {
                if fence(line) { close() } else { current.append(line) }
                continue
            }
            if fence(line) {
                close()
                kind = .code
                language = String(line.trimmingCharacters(in: .whitespaces).dropFirst(3)).trimmingCharacters(in: .whitespaces)
                continue
            }
            if tableLine(line) {
                if kind != .table { close(); kind = .table }
                current.append(line)
                continue
            }
            if kind == .table { close() }
            if line.trimmingCharacters(in: .whitespaces).isEmpty {
                if !current.isEmpty { close() }
                continue
            }
            current.append(line)
        }
        // What is left is the block text is still arriving into, unless the text is complete. Everything before it
        // was closed by what followed it.
        if !current.isEmpty || kind == .code {
            let joined = current.joined(separator: "\n")
            blocks.append(MarkdownBlock(kind: kind, text: kind == .code ? joined : joined.trimmingCharacters(in: .newlines), language: language, closed: final))
        }
        return blocks
    }
}

/// Streamed answer text cut into what the terminal can print now (docs/design/live-runs.md, "`mason`"): each finished
/// line as it completes, a code fence or a table whole once it closes. Only the unfinished last line, an open fence or
/// an open table is held back.
public struct StreamLines {
    private var pending = ""
    private var held: [String] = []
    private var inFence = false
    public init() {}

    /// The unfinished last line, for the status area.
    public var tail: String { pending }
    /// Whether a fence or a table is being held back.
    public var holding: Bool { !held.isEmpty }

    /// Feeds streamed text. Returns the blocks ready to print, each a list of lines to print together.
    public mutating func feed(_ text: String) -> [[String]] {
        pending += text.replacingOccurrences(of: "\r\n", with: "\n")
        var out: [[String]] = []
        while let newline = pending.firstIndex(of: "\n") {
            let line = String(pending[..<newline])
            pending = String(pending[pending.index(after: newline)...])
            take(line, into: &out)
        }
        return out
    }

    /// Rows of a long unfinished line that already fill `width`, cut at a space, so a long paragraph joins the output
    /// a row at a time instead of all at once when it ends. Fences and tables are left whole.
    public mutating func takeRows(_ width: Int) -> [String] {
        guard width > 20, held.isEmpty, !MarkdownBlocks.tableLine(pending), !MarkdownBlocks.fence(pending) else { return [] }
        var rows: [String] = []
        while pending.count > width {
            let limit = pending.index(pending.startIndex, offsetBy: width)
            guard let space = pending[..<limit].lastIndex(of: " "), space > pending.startIndex else { break }
            rows.append(String(pending[..<space]))
            pending = String(pending[pending.index(after: space)...])
        }
        return rows
    }

    /// The text ended: everything held back, as it stands.
    public mutating func finish() -> [[String]] {
        var out: [[String]] = []
        if !pending.isEmpty { take(pending, into: &out); pending = "" }
        if !held.isEmpty { out.append(held); held = [] }
        inFence = false
        return out
    }

    private mutating func take(_ line: String, into out: inout [[String]]) {
        if inFence {
            held.append(line)
            if MarkdownBlocks.fence(line) { out.append(held); held = []; inFence = false }
            return
        }
        if MarkdownBlocks.fence(line) {
            if !held.isEmpty { out.append(held) }
            held = [line]; inFence = true
            return
        }
        if MarkdownBlocks.tableLine(line) { held.append(line); return }
        if !held.isEmpty { out.append(held); held = [] }
        out.append([line])
    }
}
