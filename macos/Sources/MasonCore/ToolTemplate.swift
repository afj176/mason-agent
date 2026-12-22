import Foundation

/// Whether a chat template writes out the tools it is given, or the calls a message made (docs/design/model-fit.md,
/// section 6). That is what llama.cpp finds out by running the template. The word alone proves nothing: a template may name tools only to refuse
/// them. Only the code in `{{ }}` and `{% %}` is read, not comments, plain text or the inside of quotes.
enum ToolTemplate {
    static let fields: Set<String> = ["tools", "tool_calls"]

    enum Token: Equatable {
        case name(String)
        case quoted(String)
        case sign(Character)
    }

    static func writesTools(_ template: String) -> Bool { tags(template).contains(where: writes) }

    /// The code of every tag, split into names, quoted texts and signs.
    static func tags(_ template: String) -> [[Token]] {
        let text = Array(template)
        var tags: [[Token]] = [], at = 0
        while at + 1 < text.count {
            guard text[at] == "{" else { at += 1; continue }
            switch text[at + 1] {
            case "#":
                at += 2
                while at + 1 < text.count, !(text[at] == "#" && text[at + 1] == "}") { at += 1 }
                at += 2
            case "{", "%":
                let end: Character = text[at + 1] == "%" ? "%" : "}"
                at += 2
                tags.append(code(text, &at, end: end))
            default: at += 1
            }
        }
        return tags
    }

    /// Reads one tag's code up to its end, which braces and quotes inside it don't count as.
    private static func code(_ text: [Character], _ at: inout Int, end: Character) -> [Token] {
        var tokens: [Token] = [], depth = 0
        while at < text.count {
            let sign = text[at]
            if sign == end, depth == 0, at + 1 < text.count, text[at + 1] == "}" { at += 2; return tokens }
            if sign == "\"" || sign == "'" {
                var inside = ""
                at += 1
                while at < text.count, text[at] != sign {
                    if text[at] == "\\" { at += 1 }
                    if at < text.count { inside.append(text[at]); at += 1 }
                }
                at += 1
                tokens.append(.quoted(inside))
            } else if sign.isLetter || sign.isNumber || sign == "_" {
                var name = ""
                while at < text.count, text[at].isLetter || text[at].isNumber || text[at] == "_" { name.append(text[at]); at += 1 }
                tokens.append(.name(name))
            } else {
                if sign == "{" { depth += 1 } else if sign == "}" { depth = max(0, depth - 1) }
                if !sign.isWhitespace { tokens.append(.sign(sign)) }
                at += 1
            }
        }
        return tokens
    }

    private static func writes(_ tag: [Token]) -> Bool {
        // {%- and {%+ start a tag too.
        let first = tag.first { $0 != .sign("-") && $0 != .sign("+") }
        if first == .name("if") || first == .name("elif") || first == .name("macro") || tag.contains(.name("raise_exception")) { return false }
        guard tag.contains(where: isField) else { return false }
        let paths = Paths(tag)
        return tag.indices.contains { index in
            guard let use = use(tag, index, paths) else { return false }
            if askedOrSet(tag, paths.afterClosers[use.end + 1]) { return false }
            let start = paths.starts[use.start], before = start > 0 ? paths.beforeParens[start - 1] : -1
            guard before >= 0, case .name(let word) = tag[before] else { return true }
            return !["if", "not", "and", "or"].contains(word)
        }
    }

    private static func isField(_ token: Token) -> Bool {
        switch token {
        case .name(let name), .quoted(let name): return fields.contains(name)
        case .sign: return false
        }
    }

    /// A name that is asked about (`tools is defined`) or given a value (`tools = none`) isn't written out there.
    /// `next` is the first token after it and the brackets that close behind it.
    private static func askedOrSet(_ tag: [Token], _ next: Int) -> Bool {
        guard next < tag.count else { return false }
        if tag[next] == .name("is") { return true }
        let equals = tag[next] == .sign("="), doubled = next + 1 < tag.count && tag[next + 1] == .sign("=")
        return equals && !doubled
    }

    /// The tokens of a use of either name: `tool_calls`, `['tool_calls']` or `.get('tool_calls')`.
    private static func use(_ tag: [Token], _ index: Int, _ paths: Paths) -> (start: Int, end: Int)? {
        guard isField(tag[index]) else { return nil }
        if case .name = tag[index] { return (index, index) }
        guard index > 0 else { return nil }
        if tag[index - 1] == .sign("["), index + 1 < tag.count, tag[index + 1] == .sign("]") { return (index - 1, index + 1) }
        guard index > 2, tag[index - 1] == .sign("("), tag[index - 2] == .name("get"), tag[index - 3] == .sign(".") else { return nil }
        return (index - 2, paths.closer[index - 1] ?? index)
    }

    /// Where the values and brackets of a tag begin and end. Worked out once, token by token, so that a template made to
    /// be slow, with thousands of brackets or names in a row, takes no longer than any other.
    private struct Paths {
        /// Where the value that ends at each token begins: the `message` of `message.tool_calls` or `messages[0]['tool_calls']`.
        private(set) var starts: [Int] = []
        /// The bracket that closes the one at each place.
        private(set) var closer: [Int: Int] = [:]
        /// The nearest token at or before each place that isn't `(`; -1 for none.
        private(set) var beforeParens: [Int] = []
        /// The nearest token at or after each place that doesn't close a bracket; one more place than there are tokens.
        private(set) var afterClosers: [Int]

        init(_ tag: [Token]) {
            var open: [Int] = []
            afterClosers = Array(repeating: tag.count, count: tag.count + 1)
            for (index, token) in tag.enumerated() {
                var from = index
                if token == .sign("(") || token == .sign("[") { open.append(index) }
                if token == .sign(")") || token == .sign("]"), let opener = open.popLast() { closer[opener] = index; from = opener }
                // `a.b` begins where `a` does, and so do `a[b]` and `a(b)`.
                if from == index, index > 0, tag[index - 1] == .sign(".") { from = index > 1 ? starts[index - 2] : 0 }
                else if from < index, from > 0, ToolTemplate.isValue(tag[from - 1]) { from = starts[from - 1] }
                starts.append(from)
                beforeParens.append(token == .sign("(") ? (index > 0 ? beforeParens[index - 1] : -1) : index)
            }
            for index in tag.indices.reversed() {
                let closes = tag[index] == .sign(")") || tag[index] == .sign("]")
                afterClosers[index] = closes ? afterClosers[index + 1] : index
            }
            // A use in brackets begins at the opening one.
            for opener in closer.keys where tag[opener] == .sign("[") && opener > 0 {
                if ToolTemplate.isValue(tag[opener - 1]) { starts[opener] = starts[opener - 1] }
            }
        }
    }

    private static func isValue(_ token: Token) -> Bool {
        switch token {
        case .name(let word): return !["if", "not", "and", "or", "in", "is", "else"].contains(word)
        case .quoted: return true
        case .sign(let sign): return sign == "]" || sign == ")"
        }
    }
}
