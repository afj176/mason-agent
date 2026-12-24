import Foundation

/// The readable text of a web page, read once from start to end, so a page with thousands of tags that never close takes no
/// longer than any other page of its size (docs/design/review-fixes.md §25). An element that is left out goes with all it
/// held when its end comes; one that never ends hides nothing.
struct PageText {
    private static let dropped: Set<String> = ["script", "style", "noscript", "svg", "head", "nav", "footer", "template", "iframe"]
    private static let blocks: Set<String> = ["p", "div", "br", "tr", "table", "section", "article", "main", "header", "aside", "ul", "ol", "dl", "dt", "dd", "blockquote", "pre", "hr", "form", "figure", "figcaption", "body", "html"]
    private static let href = try? NSRegularExpression(pattern: #"\bhref\s*=\s*("([^"]*)"|'([^']*)'|([^\s>]+))"#, options: .caseInsensitive)

    static func read(_ html: String, base: URL?) -> (title: String, text: String) {
        var page = PageText(html: Array(html.utf8), base: base)
        page.read()
        return (page.title ?? "", page.collapsed())
    }

    private let html: [UInt8]
    private let base: URL?
    private var title: String?
    private var out: [UInt8] = []
    /// Where the words of the open link and of the open heading begin in `out`, -1 when there is none, and how many
    /// elements were being left out by then.
    private struct Open { var link = -1, linkAfter = 0, address = "", heading = -1, headingAfter = 0, level = 0 }
    private var now = Open()
    /// The elements being left out, with where they began, and how many of each name there are.
    private var hidden: [(name: String, at: Int, before: Open)] = []
    private var waiting: [String: Int] = [:]
    private var linkEnd = -1
    /// Inside a sample of code the lines stay lines.
    private var code = 0

    private init(html: [UInt8], base: URL?) {
        self.html = html; self.base = base
        out.reserveCapacity(html.count / 4)
    }

    private mutating func read() {
        var at = 0, comments = true, endless: Set<String> = []
        while at < html.count {
            let start = find(PageText.opens, from: at) ?? html.count
            say(at..<start)
            guard start < html.count else { break }
            let next: UInt8 = start + 1 < html.count ? html[start + 1] : 32
            // "a < b" is text.
            guard PageText.letter(next) || PageText.marks.contains(next) else { out.append(PageText.opens); at = start + 1; continue }
            if comments, stands(PageText.comment, at: start) {
                if let over = find("-->", from: start + 4) { at = over + 3; continue }
                comments = false // no later one ends either
            }
            guard let close = find(PageText.closes, from: start) else { say(start..<html.count); break }
            at = close + 1
            let ends = next == PageText.slash, alone = html[close - 1] == PageText.slash
            let from = start + (ends ? 2 : 1)
            var to = from
            while to < close, PageText.letter(html[to]) || PageText.digit(html[to]) { to += 1 }
            let name = String(decoding: html[from..<max(from, to)], as: UTF8.self).lowercased()
            if name == "title", !ends, title == nil {
                guard let over = find("</title", from: at) else { title = ""; continue }
                title = HTMLText.inline(String(decoding: html[at..<over], as: UTF8.self))
                at = over
            } else if PageText.dropped.contains(name) {
                if ends {
                    guard waiting[name, default: 0] > 0 else { continue }
                    while let top = hidden.popLast() {
                        waiting[top.name, default: 1] -= 1
                        if top.name == name { out.removeSubrange(top.at...); now = top.before; break }
                    }
                } else if name == "script" || name == "style" {
                    // What they hold is code, not tags: only their own end counts.
                    if !alone, !endless.contains(name) {
                        if let over = find("</" + name, from: at), let end = find(PageText.closes, from: over) { at = end + 1 } else { endless.insert(name) }
                    }
                } else if !alone {
                    hidden.append((name, out.count, now))
                    waiting[name, default: 0] += 1
                }
                gap()
            } else if name == "a" {
                endLink()
                if !ends, let address = address(to..<close) { now.link = out.count; now.linkAfter = hidden.count; now.address = address }
            } else if let level = PageText.level(name) {
                if ends, now.heading >= 0 {
                    if now.link >= now.heading { endLink() }
                    let words = since(now.heading, now.headingAfter)
                    if !words.isEmpty { write(String(repeating: "#", count: now.level) + " "); out += words }
                }
                write("\n\n")
                // Inside a link only its words count.
                now.level = level
                now.heading = ends || now.link >= 0 ? -1 : out.count
                now.headingAfter = hidden.count
            } else if name == "li" { write(ends || now.link >= 0 ? "\n" : "\n- ") }
            else if name == "td" || name == "th" { gap() }
            else if PageText.blocks.contains(name) {
                if name == "pre" { code = ends ? max(0, code - 1) : code + 1 }
                // A paragraph inside a list item begins beside its mark.
                if !out.suffix(3).elementsEqual("\n- ".utf8) { out.append(10) }
            }
        }
    }

    // MARK: writing

    private mutating func write(_ text: String) { out.append(contentsOf: text.utf8) }
    private mutating func gap() { if let last = out.last, !PageText.space(last) { out.append(32) } }

    /// Text between tags: character references read, every run of spaces made one.
    private mutating func say(_ range: Range<Int>) {
        var at = range.lowerBound
        while at < range.upperBound {
            let byte = html[at]
            if byte == PageText.and, let end = html[at..<min(at + 12, range.upperBound)].firstIndex(of: PageText.ended),
               let named = HTMLText.reference(String(decoding: html[(at + 1)..<end], as: UTF8.self)) {
                if named.allSatisfy(\.isWhitespace) { gap() } else { write(named) }
                at = end + 1
            } else if byte == 0xC2, at + 1 < range.upperBound, html[at + 1] == 0xA0 { gap(); at += 2 }
            else {
                let kept = PageText.space(byte) ? byte == 10 && code > 0 : true
                if kept { out.append(byte) } else { gap() }
                at += 1
            }
        }
    }

    /// What was written since `from`, as one line, taken out so it can be written again with its marks. An element that
    /// began since then, after the first `kept`, hides nothing any more.
    private mutating func since(_ from: Int, _ kept: Int) -> [UInt8] {
        let words = PageText.line(out[from...])
        out.removeSubrange(from...)
        while hidden.count > kept, let top = hidden.popLast() { waiting[top.name, default: 1] -= 1 }
        return words
    }

    private mutating func endLink() {
        guard now.link >= 0 else { return }
        let start = now.link
        now.link = -1
        let opens = out.count > start && PageText.space(out[start]), closes = out.count > start && PageText.space(out[out.count - 1])
        let words = since(start, now.linkAfter)
        // The space around the words stands outside the link, and two links never touch.
        if opens || linkEnd == out.count { gap() }
        if !words.isEmpty {
            write("["); out += words; write("](\(now.address))")
            linkEnd = out.count
        }
        if closes { gap() }
    }

    /// Where a link leads, or nil when a reader cannot follow it.
    private func address(_ attributes: Range<Int>) -> String? {
        let tag = String(decoding: html[attributes], as: UTF8.self)
        guard let match = PageText.href?.firstMatch(in: tag, range: NSRange(tag.startIndex..., in: tag)) else { return nil }
        for group in 2...4 { if let range = Range(match.range(at: group), in: tag) { return HTMLText.absolute(String(tag[range]), base: base) } }
        return nil
    }

    // MARK: finding

    private func find(_ byte: UInt8, from: Int) -> Int? { html[min(from, html.count)...].firstIndex(of: byte) }
    private func find(_ word: String, from: Int) -> Int? {
        let word = Array(word.utf8)
        var at = from
        while let start = find(word[0], from: at) {
            if stands(word, at: start) { return start }
            at = start + 1
        }
        return nil
    }
    /// Whether this word, written in small letters, stands there in any case.
    private func stands(_ word: [UInt8], at start: Int) -> Bool {
        guard start + word.count <= html.count else { return false }
        for (index, byte) in word.enumerated() {
            let there = html[start + index]
            if there == byte { continue }
            guard PageText.letter(byte), there | 0x20 == byte else { return false }
        }
        return true
    }

    // MARK: lines

    private static let opens = UInt8(ascii: "<"), closes = UInt8(ascii: ">"), slash = UInt8(ascii: "/"), dash = UInt8(ascii: "-")
    private static let and = UInt8(ascii: "&"), ended = UInt8(ascii: ";")
    private static let comment = Array("<!--".utf8), marks = Set("/!?".utf8)
    private static func letter(_ byte: UInt8) -> Bool { (97...122).contains(byte | 0x20) }
    private static func digit(_ byte: UInt8) -> Bool { (48...57).contains(byte) }
    private static func space(_ byte: UInt8) -> Bool { byte == 32 || (9...13).contains(byte) }
    private static func level(_ name: String) -> Int? {
        guard name.utf8.count == 2, name.hasPrefix("h"), let level = Int(name.dropFirst()), (1...6).contains(level) else { return nil }
        return level
    }
    /// Runs of spaces made one, none at the ends.
    private static func line(_ text: ArraySlice<UInt8>) -> [UInt8] {
        var line: [UInt8] = []
        for byte in text {
            if !space(byte) { line.append(byte) } else if let last = line.last, last != 32 { line.append(32) }
        }
        if line.last == 32 { line.removeLast() }
        return line
    }
    /// Empty list marks left out and at most one empty line in a row, none between the items of a list.
    private func collapsed() -> String {
        var text: [UInt8] = [], empty = false, afterItem = false
        text.reserveCapacity(out.count)
        for raw in out.split(separator: 10, omittingEmptySubsequences: false) {
            let line = PageText.line(raw)
            if line.isEmpty || (line.count == 1 && line[0] == PageText.dash) { empty = true; continue }
            let item = line.count > 1 && line[0] == PageText.dash && line[1] == 32
            if !text.isEmpty {
                text.append(10)
                if empty, !(item && afterItem) { text.append(10) }
            }
            text += line
            empty = false; afterItem = item
        }
        return String(decoding: text, as: UTF8.self)
    }
}
