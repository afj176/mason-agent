import Foundation

// Look, Match and Stretch (docs/design/design-canvas.md §6–§8): the design system's tokens by what the pages use them for
// and the values a change of look gives them, where the pages of a size disagree, and an open page at another width.
// shared/tests/design-look.json holds the cases every platform runs; the reference is CodeDesignLook.cs on Windows.

/// What the Look bar has changed so far. Corners is a size in px; nil leaves them.
public struct DesignLookState: Equatable, Sendable, Codable {
    public var colours: [String: String] = [:]
    public var spacing = 1.0
    public var titles = 1.0
    public var corners: Double?
    public init() {}
    public var changed: Bool { self != DesignLookState() }
}

/// §6: the design system as the Look bar offers it.
public struct DesignLook: Equatable, Sendable {
    public static let title = "Look", coloursWord = "Colours", shuffle = "Shuffle", spacing = "Spacing", cornersWord = "Corners", titles = "Titles"
    public static let before = "Hold for before", ownCornersWord = "Set in the pages"
    public static func kept(_ count: Int, file: String) -> String { "Kept the look: \(count) \(count == 1 ? "value" : "values") in \(file)." }
    static func note(_ values: [Value], file: String) -> String {
        "The user changed the look in \(file): " + values.map { $0.name + ": " + $0.value }.joined(separator: "; ") + "."
    }

    /// One colour family: a base colour and the colours named after it.
    public struct Family: Equatable, Sendable, Codable, Identifiable {
        public var base: String
        public var label: String
        public var names: [String]
        public var id: String { base }
    }
    /// A token with the value a look gives it.
    public struct Value: Equatable, Sendable {
        public var name: String
        public var value: String
        public init(name: String, value: String) { self.name = name; self.value = value }
    }
    /// A token used as a font size, with its size in px: what Match may name.
    public struct FontSize: Equatable, Sendable {
        public var name: String
        public var px: Double
        public init(name: String, px: Double) { self.name = name; self.px = px }
    }

    public private(set) var colours: [Family] = []
    /// Token names in file order. Empty: no page uses such a token, and the slider is not offered.
    public private(set) var spaces: [String] = []
    public private(set) var corners: [String] = []
    public private(set) var sizes: [String] = []
    /// No page takes its corners from a token, and at least one sets its own: Corners says so.
    public private(set) var ownCorners = false
    /// The largest corner in px that is not a pill: where the Corners slider starts.
    public private(set) var corner = 0.0
    public private(set) var fontSizes: [FontSize] = []
    private var tokens: [DesignToken] = []
    private var values: [String: String] = [:]

    public var any: Bool { !colours.isEmpty || !spaces.isEmpty || !corners.isEmpty || !sizes.isEmpty }

    /// The look of the design system in use, or nil without a tokens file. Frames being written are left out.
    public static func of(_ state: DesignState, workspace: Workspace, drafting: Set<String> = []) -> DesignLook? {
        guard let file = state.system?.tokensFile, let css = try? workspace.read(file) else { return nil }
        return DesignLook(css: css, pages: state.frames.filter { !drafting.contains($0.path) }.map { (try? workspace.read($0.path)) ?? "" })
    }

    private static let dimension = #"(?<![\w.#-])(\d*\.?\d+)(px|rem|em|vw|vh|vmin|vmax|ch|pt)\b"#
    private static let used = #"var\(\s*(--[A-Za-z0-9_-]+)"#

    /// `css` is tokens.css; `pages` the text of every frame.
    public init(css: String, pages: [String]) {
        let tokens = DesignState.tokens(in: css)
        var own = false
        var padding: Set<String> = [], radius: Set<String> = [], font: Set<String> = []
        for text in [css] + pages {
            own = own || text.range(of: "border-radius", options: .caseInsensitive) != nil
            guard text.contains("var(") else { continue }
            for use in Rx.matches(#"([a-zA-Z-]+)\s*:\s*([^;{}"]*var\([^;{}"]*)"#, in: text) {
                let property = use[1].lowercased(), names = Rx.matches(DesignLook.used, in: use[2]).map { $0[1] }
                if property.hasPrefix("padding") || property.hasPrefix("margin") || ["gap", "row-gap", "column-gap"].contains(property) { padding.formUnion(names) }
                else if property.hasSuffix("radius") { radius.formUnion(names) }
                else if property == "font-size" || property == "font" { font.formUnion(names) }
            }
        }
        // A token made from another one (--gap: var(--space-4)) is used where that one is.
        func follow(_ names: inout Set<String>) {
            var before = -1
            while before != names.count {
                before = names.count
                for token in tokens where names.contains(token.name) { names.formUnion(Rx.matches(DesignLook.used, in: token.value).map { $0[1] }) }
            }
        }
        follow(&padding); follow(&radius); follow(&font)
        func length(_ token: DesignToken) -> Bool {
            !token.value.contains("var(") && (token.value == "0" || Rx.first(DesignLook.dimension, in: token.value, options: [.caseInsensitive]) != nil)
        }
        let spaces = tokens.filter { padding.contains($0.name) && length($0) }.map(\.name)
        let round = tokens.filter { radius.contains($0.name) && !spaces.contains($0.name) && length($0) && DesignLook.px($0.value) < 100 }
        let fonts = tokens.filter { font.contains($0.name) && !spaces.contains($0.name) && length($0) }
        self.tokens = tokens
        for token in tokens { values[token.name] = token.value }
        colours = DesignLook.families(tokens)
        self.spaces = spaces
        corners = round.map(\.name)
        ownCorners = own && round.isEmpty
        corner = round.map { DesignLook.px($0.value) }.max() ?? 0
        // A title is a size a quarter larger than the browser's text or more.
        sizes = fonts.filter { DesignLook.px($0.value) >= 20 }.map(\.name)
        fontSizes = fonts.filter { Rx.first(#"^\d*\.?\d+(px|rem)$"#, in: $0.value) != nil }.map { FontSize(name: $0.name, px: DesignLook.px($0.value)) }
    }

    /// A length in px: the largest px or rem in it (a clamp's upper end).
    private static func px(_ value: String) -> Double {
        Rx.matches(dimension, in: value, options: [.caseInsensitive]).compactMap { part -> Double? in
            let unit = part[2].lowercased()
            guard ["px", "rem", "em"].contains(unit), let number = Double(part[1]) else { return nil }
            return number * (unit == "px" ? 1 : 16)
        }.max() ?? 0
    }

    // MARK: colours

    /// The least OKLCH chroma of a real colour.
    private static let strong = 0.075
    private static let most = 6

    private static func families(_ tokens: [DesignToken]) -> [Family] {
        let colours = tokens.filter { DesignSystemCheck.hex($0.value) != nil }
        func numbered(_ name: String) -> String? { Rx.first(#"^(.*[A-Za-z].*)-\d+$"#, in: name)?[1] }
        let stems = Set(colours.map(\.name) + colours.compactMap { numbered($0.name) })
        func stem(_ name: String) -> String { stems.filter { name == $0 || name.hasPrefix($0 + "-") }.min { $0.count < $1.count } ?? name }
        var order: [String] = [], groups: [String: [DesignToken]] = [:]
        for token in colours {
            let key = stem(token.name)
            if groups[key] == nil { order.append(key) }
            groups[key, default: []].append(token)
        }
        let all: [Family] = order.compactMap { key in
            let group = groups[key] ?? []
            // With only numbered names, the one nearest 500 leads.
            func away(_ token: DesignToken) -> Double { abs((Double(token.name.dropFirst(key.count + 1)) ?? 0) - 500) }
            guard let lead = group.first(where: { $0.name == key }) ?? group.filter({ numbered($0.name) == key }).min(by: { away($0) < away($1) }),
                  let hex = DesignSystemCheck.hex(lead.value), Lch(hex).c >= strong else { return nil }
            return Family(base: lead.name, label: words(key), names: group.map(\.name))
        }
        // With three families or more, colours that stand alone keep their meaning (success, danger).
        let wide = all.filter { $0.names.count > 1 }
        return Array((wide.count >= 3 ? wide : all).prefix(most))
    }

    private static func words(_ stem: String) -> String {
        let words = stem.split(whereSeparator: { $0 == "-" || $0 == "_" }).map(String.init)
        let kept = words.filter { $0.count > 1 && !["color", "colour"].contains($0.lowercased()) }
        let text = (kept.isEmpty ? words : kept).joined(separator: " ")
        return text.prefix(1).uppercased() + text.dropFirst()
    }

    private func hex(_ name: String) -> String { values[name].flatMap(DesignSystemCheck.hex) ?? "#000000" }

    /// The colour a well shows: the one chosen, or the token's own.
    public func shown(_ family: Family, _ state: DesignLookState) -> String { state.colours[family.base] ?? hex(family.base) }

    private static let sets: [[Double]] = [[0, 180, 60, 120, 270, 220], [0, 30, 200, 60, 230, 150], [0, 120, 240, 160, 300, 60], [0, 210, 45, 165, 280, 100]]
    /// A new hue for each family, which keeps its lightness and strength. The caller picks angle (0–360) and set (0–3).
    public func shuffled(_ state: DesignLookState, angle: Double, set: Int) -> DesignLookState {
        var next = state
        next.colours = [:]
        for (index, family) in colours.enumerated() {
            var colour = Lch(hex(family.base))
            colour.h = angle + DesignLook.sets[set % DesignLook.sets.count][index]
            next.colours[family.base] = colour.hex
        }
        return next
    }
    public func shuffled(_ state: DesignLookState) -> DesignLookState { shuffled(state, angle: Double.random(in: 0..<360), set: Int.random(in: 0..<4)) }

    // MARK: what a look gives the tokens

    /// Each token whose value the look changes, in file order.
    public func changes(_ state: DesignLookState) -> [Value] {
        var made: [String: String] = [:]
        for family in colours {
            guard let chosen = state.colours[family.base] else { continue }
            let from = Lch(hex(family.base)), to = Lch(chosen)
            for name in family.names {
                if name == family.base { made[name] = chosen; continue }
                var c = Lch(hex(name))
                // A tint near white hardly moves in lightness, so it stays a tint.
                c.l = min(0.985, max(0.1, c.l + (to.l - from.l) * (c.l > 0.9 ? 0.1 : 1)))
                c.c *= from.c > 0 ? to.c / from.c : 1
                c.h += to.h - from.h
                made[name] = c.hex
            }
        }
        if state.spacing != 1 { for name in spaces { made[name] = scaled(name, state.spacing) } }
        if state.titles != 1 { for name in sizes { made[name] = scaled(name, state.titles) } }
        if let size = state.corners { for name in corners { made[name] = corner > 0 ? scaled(name, size / corner) : DesignLook.number(size, "px") + "px" } }
        return tokens.compactMap { token in
            guard let value = made[token.name], value != token.value, value.lowercased() != DesignSystemCheck.hex(token.value) else { return nil }
            return Value(name: token.name, value: value)
        }
    }

    private func scaled(_ name: String, _ by: Double) -> String {
        let text = NSMutableString(string: values[name] ?? "")
        guard let expression = try? NSRegularExpression(pattern: DesignLook.dimension, options: [.caseInsensitive]) else { return text as String }
        for match in expression.matches(in: text as String, range: NSRange(location: 0, length: text.length)).reversed() {
            let unit = text.substring(with: match.range(at: 2))
            guard let size = Double(text.substring(with: match.range(at: 1))) else { continue }
            text.replaceCharacters(in: match.range, with: DesignLook.number(size * by, unit.lowercased()) + unit)
        }
        return text as String
    }

    private static func number(_ n: Double, _ unit: String) -> String { plain(unit == "px" ? floor(n + 0.5) : floor(n * 1000 + 0.5) / 1000) }
    /// A number with at most three decimals and no trailing zeros.
    static func plain(_ n: Double) -> String {
        var text = String(format: "%.3f", n)
        while text.hasSuffix("0") { text.removeLast() }
        if text.hasSuffix(".") { text.removeLast() }
        return text
    }

    // MARK: OKLCH

    private struct Lch {
        var l: Double, c: Double, h: Double

        init(_ hex: String) {
            let whole = Int(hex.dropFirst(), radix: 16) ?? 0
            func part(_ shift: Int) -> Double {
                let v = Double((whole >> shift) & 0xFF) / 255
                return v <= 0.04045 ? v / 12.92 : pow((v + 0.055) / 1.055, 2.4)
            }
            let r = part(16), g = part(8), b = part(0)
            let long = cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b)
            let mid = cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b)
            let short = cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b)
            let x = 1.9779984951 * long - 2.428592205 * mid + 0.4505937099 * short
            let y = 0.0259040371 * long + 0.7827717662 * mid - 0.808675766 * short
            l = 0.2104542553 * long + 0.793617785 * mid - 0.0040720468 * short
            c = (x * x + y * y).squareRoot()
            h = atan2(y, x) * 180 / Double.pi
        }

        /// #rrggbb, with less strength where the screen cannot show the colour.
        var hex: String {
            var strength = c
            while true {
                let x = strength * cos(h * Double.pi / 180), y = strength * sin(h * Double.pi / 180)
                let long = pow(l + 0.3963377774 * x + 0.2158037573 * y, 3)
                let mid = pow(l - 0.1055613458 * x - 0.0638541728 * y, 3)
                let short = pow(l - 0.0894841775 * x - 1.291485548 * y, 3)
                let red = 4.0767416621 * long - 3.3077115913 * mid + 0.2309699292 * short
                let green = -1.2684380046 * long + 2.6097574011 * mid - 0.3413193965 * short
                let blue = -0.0041960863 * long - 0.7034186147 * mid + 1.707614701 * short
                let rgb: [Double] = [red, green, blue]
                if strength >= 0.002, !rgb.allSatisfy({ $0 > -0.001 && $0 < 1.001 }) { strength *= 0.96; continue }
                return "#" + rgb.map { part -> String in
                    let v = min(1, max(0, part)), shown = v <= 0.0031308 ? v * 12.92 : 1.055 * pow(v, 1 / 2.4) - 0.055
                    return String(format: "%02x", Int(floor(255 * shown + 0.5)))
                }.joined()
            }
        }
    }

    // MARK: the bar

    /// How many rows the bar takes at a width.
    public static func rows(width: Double) -> Int { width >= 960 ? 1 : width >= 560 ? 2 : 3 }
    /// A slider's value at its nearest step.
    public static func step(_ value: Double, by step: Double) -> Double { ((value / step).rounded() * step * 1000).rounded() / 1000 }
    /// When a shuffle or a reset reaches a page, in seconds, by how far its middle is from the canvas's middle in points.
    public static func waveDelay(_ x: Double, _ y: Double) -> Double { min(0.7, (x * x + y * y).squareRoot() * 0.0008) }

    // MARK: Keep

    /// Writes every value into the tokens file at once, each where it is declared. Comments, line ends and the byte order
    /// mark stay. Returns how many it wrote.
    static func write(_ workspace: Workspace, file: String, values: [Value]) throws -> Int {
        var source = try DesignFileText(workspace, file)
        var kept = 0
        for item in values {
            guard !item.value.contains(where: { ";{}".contains($0) }), !item.value.contains("*/") else { throw MasonError("A token value cannot contain ; { } or */.") }
            // Comments become spaces of the same length, so what is found in `seen` is at the same place in the text.
            let seen = NSMutableString(string: source.text)
            for comment in DesignFileText.matches(#"/\*[\s\S]*?\*/"#, in: source.text) { seen.replaceCharacters(in: comment.range, with: String(repeating: " ", count: comment.range.length)) }
            let pattern = #"(?<![\w-])"# + NSRegularExpression.escapedPattern(for: item.name) + #"\s*:\s*([^;{}]+?)\s*(?:;|(?=\}))"#
            guard let found = DesignFileText.matches(pattern, in: seen as String).first else { continue }
            source.text = (source.text as NSString).replacingCharacters(in: found.range(at: 1), with: item.value)
            kept += 1
        }
        if kept > 0 { try source.write(workspace, file) }
        return kept
    }
}

/// A file's text without its byte order mark, which goes back when it is written.
struct DesignFileText {
    var text: String
    private var marked: Bool
    private static let mark = Data([0xEF, 0xBB, 0xBF])

    init(_ workspace: Workspace, _ path: String) throws {
        guard let data = try workspace.data(path) else { throw MasonError("\(path) does not exist.") }
        marked = data.starts(with: DesignFileText.mark)
        guard let text = String(data: Data(marked ? data.dropFirst(3) : data), encoding: .utf8) else { throw MasonError("\(path) is not UTF-8 text.") }
        self.text = text
    }

    func write(_ workspace: Workspace, _ path: String) throws { try workspace.write(path, data: (marked ? DesignFileText.mark : Data()) + Data(text.utf8)) }

    static func matches(_ pattern: String, in text: String, options: NSRegularExpression.Options = []) -> [NSTextCheckingResult] {
        guard let expression = try? NSRegularExpression(pattern: pattern, options: options) else { return [] }
        return expression.matches(in: text, range: NSRange(location: 0, length: (text as NSString).length))
    }
}

// MARK: Match (§7)

/// What a page's shared parts measure at its own size: the title in px, the bar at its top, its footer and the main
/// button on its first screen. Nil: the page has no such part.
public struct DesignParts: Equatable, Sendable, Codable {
    public var title: Double?
    public var header: Double?
    public var headerLinks: Int
    public var footer: Double?
    public var footerLinks: Int
    public var button: Double?
    public init(title: Double? = nil, header: Double? = nil, headerLinks: Int = 0, footer: Double? = nil, footerLinks: Int = 0, button: Double? = nil) {
        self.title = title; self.header = header; self.headerLinks = headerLinks; self.footer = footer; self.footerLinks = footerLinks; self.button = button
    }
}

/// Where the pages of a size disagree. A finding is a suggestion, never an issue.
public enum DesignMatch {
    public static let allMatch = "✓ All match", ask = "Ask Mason to match", leave = "Leave it"
    public static func count(_ count: Int) -> String { "\(count) to match" }
    public static func matched(_ px: Double, pages: Int) -> String { "Titles use \(DesignLook.plain(px)) px on \(pages) more \(pages == 1 ? "page" : "pages")." }

    /// One way to settle a finding: a token the other pages can use.
    public struct Use: Equatable, Sendable, Codable {
        public var label: String
        public var token: String
        public var px: Double
        public var paths: [String]
    }

    /// A part that most pages of a size agree on, and the pages that differ.
    public struct Finding: Equatable, Sendable, Codable, Identifiable {
        public var key: String
        public var title: String
        public var detail: String
        public var odd: [String]
        public var uses: [Use]
        public var request: String
        public var id: String { key }
    }

    /// The pages by group that can be compared: two or more of a size.
    static func groups(_ cards: [DesignBoard.Card]) -> [(group: String, cards: [DesignBoard.Card])] {
        var order: [String] = [], groups: [String: [DesignBoard.Card]] = [:]
        for card in cards where card.size != nil && !card.waiting {
            if groups[card.group] == nil { order.append(card.group) }
            groups[card.group, default: []].append(card)
        }
        return order.map { ($0, groups[$0] ?? []) }.filter { $0.1.count > 1 }
    }

    /// True once every page that can be compared has been measured.
    public static func ready(_ cards: [DesignBoard.Card], parts: [String: DesignParts]) -> Bool {
        let all = groups(cards)
        return !all.isEmpty && all.allSatisfy { $0.cards.allSatisfy { parts[$0.path] != nil } }
    }

    private struct Rule {
        var part: String, noun: String
        var of: (DesignParts) -> Double?
        var slack: Double, clear: Double
        var links = false, usable = false
    }
    private static let rules: [Rule] = [
        Rule(part: "titles", noun: "title size", of: { $0.title }, slack: 1, clear: 0.5, usable: true),
        Rule(part: "header", noun: "header", of: { $0.header == nil ? 0 : Double($0.headerLinks) }, slack: 0, clear: 0.5, links: true),
        Rule(part: "header", noun: "header height", of: { $0.header }, slack: 4, clear: 0.75),
        Rule(part: "footer", noun: "footer", of: { $0.footer == nil ? 0 : Double($0.footerLinks) }, slack: 0, clear: 0.5, links: true),
        Rule(part: "footer", noun: "footer height", of: { $0.footer }, slack: 24, clear: 0.75),
        Rule(part: "buttons", noun: "main button height", of: { $0.button }, slack: 4, clear: 0.75),
    ]

    /// The findings, in group order: titles, header, footer, buttons. `tokens` are the look's font sizes, `linked` the
    /// pages that use the system's tokens.
    public static func find(_ cards: [DesignBoard.Card], parts: [String: DesignParts], tokens: [DesignLook.FontSize], linked: Set<String>) -> [Finding] {
        var found: [Finding] = []
        for (group, pages) in groups(cards.filter { parts[$0.path] != nil }) {
            for rule in rules where !found.contains(where: { $0.key.hasPrefix(group + "|" + rule.part + "|") }) {
                let all: [Page] = pages.compactMap { card in parts[card.path].flatMap(rule.of).map { Page(card: card, value: $0) } }
                guard let sets = disagree(all, rule), let like = sets.first else { continue }
                func say(_ v: Double) -> String { rule.links ? v == 0 ? "none" : v == 1 ? "1 link" : "\(Int(bounded: v)) links" : DesignLook.plain((v * 10).rounded() / 10) + " px" }
                let odd = sets.dropFirst().flatMap { $0.cards.map(\.path) }
                var uses: [Use] = []
                if rule.usable {
                    for index in 0..<(sets.count == 2 ? 2 : 1) {
                        let others = sets.enumerated().filter { $0.offset != index }.flatMap { $0.element.cards.map(\.path) }
                        guard let token = tokens.first(where: { abs($0.px - sets[index].value) < 0.5 }), others.allSatisfy(linked.contains) else { continue }
                        uses.append(Use(label: "Use " + say(sets[index].value), token: token.name, px: sets[index].value, paths: others))
                    }
                }
                let said = sets.enumerated().map { index, set in
                    say(set.value) + " on " + (set.cards.count > (index == 0 ? 3 : 4) ? "\(set.cards.count) pages" : list(set.cards.map(\.title)))
                }.joined(separator: ", ") + "."
                found.append(Finding(key: "\(group)|\(rule.part)|\(say(like.value))|" + odd.joined(separator: ","), title: group + " " + rule.part,
                                     detail: said.prefix(1).uppercased() + said.dropFirst(), odd: odd, uses: uses,
                                     request: "Give \(list(odd)) the same \(rule.noun) as \(like.cards[0].path) (\(say(like.value)))."))
            }
        }
        return found
    }

    /// The findings for the project now, without those the user left.
    public static func of(_ state: DesignState, workspace: Workspace, cards: [DesignBoard.Card], parts: [String: DesignParts], look: DesignLook?) -> [Finding] {
        var linked: Set<String> = []
        if let file = state.system?.tokensFile {
            let name = (file as NSString).lastPathComponent
            for card in cards where ((try? workspace.read(card.path)) ?? "").range(of: name, options: .caseInsensitive) != nil { linked.insert(card.path) }
        }
        let left = Set(self.left(workspace))
        return find(cards, parts: parts, tokens: look?.fontSizes ?? [], linked: linked).filter { !left.contains($0.key) }
    }

    private struct Page { var card: DesignBoard.Card; var value: Double }
    private struct Same { var value: Double; var cards: [DesignBoard.Card] }

    /// The pages by value, the clear majority first, or nil when all agree or no value is clearly ahead.
    private static func disagree(_ all: [Page], _ rule: Rule) -> [Same]? {
        guard all.count > 1 else { return nil }
        var sets: [[Page]] = []
        for page in all.sorted(by: { $0.value < $1.value }) {
            if let first = sets.last?.first, page.value - first.value <= rule.slack { sets[sets.count - 1].append(page) } else { sets.append([page]) }
        }
        guard sets.count > 1 else { return nil }
        let made: [Same] = sets.map { set in
            var counts: [Double: Int] = [:]
            for page in set { counts[page.value, default: 0] += 1 }
            let most = counts.sorted { ($1.value, $0.key) < ($0.value, $1.key) }[0].key
            let paths = Set(set.map(\.card.path))
            return Same(value: most, cards: all.map(\.card).filter { paths.contains($0.path) })
        }.sorted { ($1.cards.count, $1.value) < ($0.cards.count, $0.value) }
        let lead = made[0].cards.count
        // A page that has the part leads one that has none.
        let clear = lead >= 2 && Double(lead) / Double(all.count) > (rule.clear == 0.5 ? 0.5 : rule.clear - 0.001)
        return clear || rule.links && made.count == 2 && lead == made[1].cards.count && made[1].value == 0 ? made : nil
    }

    private static func list(_ names: [String]) -> String {
        names.count < 2 ? names.first ?? "" : names.dropLast().joined(separator: ", ") + " and " + names[names.count - 1]
    }

    // MARK: Use

    /// The page with its title at a token: in the page's one own rule for its h1 when there is exactly one, else on the h1.
    public static func useTitle(_ html: String, token: String) throws -> String {
        let text = html as NSString, value = "var(" + token + ")"
        var places: [NSRange] = []
        for style in DesignFileText.matches(#"(<style\b[^>]*>)([\s\S]*?)(</style\s*>)"#, in: html, options: [.caseInsensitive]) {
            let css = text.substring(with: style.range(at: 2)), sheet = css as NSString
            for rule in DesignFileText.matches(#"([^{}]+)\{([^{}]*)\}"#, in: css) {
                // A rule for one screen size only is not the page's title size.
                let before = sheet.substring(to: rule.range.location), names = sheet.substring(with: rule.range(at: 1))
                guard before.filter({ $0 == "{" }).count == before.filter({ $0 == "}" }).count, !names.contains("@"),
                      names.split(separator: ",").contains(where: { Rx.first(#"(^|[\s>+~])h1([.#:\[][^\s>+~]*)?$"#, in: $0.trimmingCharacters(in: .whitespacesAndNewlines), options: [.caseInsensitive]) != nil }),
                      let size = DesignFileText.matches(#"(?<![\w-])(font-size\s*:\s*)([^;{}]+?)(\s*(?:;|$))"#, in: sheet.substring(with: rule.range(at: 2)), options: [.caseInsensitive]).first else { continue }
                places.append(NSRange(location: style.range(at: 2).location + rule.range(at: 2).location + size.range(at: 2).location, length: size.range(at: 2).length))
            }
        }
        if places.count == 1 { return text.replacingCharacters(in: places[0], with: value) }
        // The first h1 that is not in a comment, a script or a style.
        let tags = DesignFileText.matches(#"<!--[\s\S]*?-->|<script\b[\s\S]*?</script\s*>|<style\b[\s\S]*?</style\s*>|(<h1\b(?:"[^"]*"|'[^']*'|[^>"'])*>)"#, in: html, options: [.caseInsensitive])
        guard let place = tags.first(where: { $0.range(at: 1).location != NSNotFound })?.range else { throw MasonError("Mason could not find the page's title in its source.") }
        return text.replacingCharacters(in: place, with: styled(text.substring(with: place), "font-size", value))
    }

    /// An opening tag with one property set in its style attribute; the rest of the tag stays as it is written.
    private static func styled(_ tag: String, _ property: String, _ value: String) -> String {
        let text = tag as NSString
        let found = DesignFileText.matches(#"\sstyle\s*=\s*("([^"]*)"|'([^']*)'|([^\s>]+))"#, in: tag, options: [.caseInsensitive]).first
        var parts: [String] = []
        if let found, let inside = (2...4).map({ found.range(at: $0) }).first(where: { $0.location != NSNotFound }) {
            parts = text.substring(with: inside).split(separator: ";").map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
                .filter { !$0.isEmpty && $0.split(separator: ":", omittingEmptySubsequences: false)[0].trimmingCharacters(in: .whitespacesAndNewlines).lowercased() != property }
        }
        parts.append(property + ": " + value)
        let style = " style=\"" + parts.joined(separator: "; ").replacingOccurrences(of: "\"", with: "&quot;") + "\""
        return found.map { text.replacingCharacters(in: $0.range, with: style) } ?? DesignSource.insert(style, into: tag)
    }

    // MARK: Leave it

    static func leftFile(_ workspace: Workspace) throws -> SavedFile<[String]> {
        SavedFile(try workspace.resolve(".mason/design-match.json"), "The list of what you left as it is")
    }
    /// The findings the user left. One comes back when the pages or the value in it change.
    public static func left(_ workspace: Workspace) -> [String] { (try? leftFile(workspace).read()) ?? [] }
    public static func leaveIt(_ workspace: Workspace, key: String) throws {
        let file = try leftFile(workspace), all = try file.toChange() ?? []
        guard !all.contains(key) else { return }
        try file.write(JSONEncoder().encode(all + [key]))
    }
}

extension DesignRecord {
    /// Keep on Look, recorded: every value in the tokens file as one change of the user's. Returns how many it wrote.
    public static func keepLook(_ session: inout Session, workspace: Workspace, file: String, values: [DesignLook.Value]) throws -> Int {
        let before = try read(workspace, [file])
        let kept = try DesignLook.write(workspace, file: file, values: values)
        guard kept > 0 else { return 0 }
        if !record(&session, workspace: workspace, before: before, paths: [file], note: DesignLook.kept(kept, file: (file as NSString).lastPathComponent)).isEmpty {
            tell(&session, DesignLook.note(values, file: file))
        }
        return kept
    }

    /// Use 72 px, recorded: each page's title takes the token, as the user's change.
    public static func useTitle(_ session: inout Session, workspace: Workspace, use: DesignMatch.Use) throws {
        let before = try read(workspace, use.paths)
        // Every page is worked out before one is written, so a page without a title leaves them all as they were.
        var changed: [(path: String, file: DesignFileText)] = []
        for path in use.paths where workspace.exists(path) {
            var file = try DesignFileText(workspace, path)
            file.text = try DesignMatch.useTitle(file.text, token: use.token)
            changed.append((path, file))
        }
        for item in changed { try item.file.write(workspace, item.path) }
        if !record(&session, workspace: workspace, before: before, paths: use.paths, note: "Matched the title size").isEmpty {
            tell(&session, DesignMatch.matched(use.px, pages: use.paths.count) + " " + use.paths.joined(separator: ", ") + " now use " + use.token + ".")
        }
    }
}

// MARK: Stretch (§8)

/// An open page at another width, the sizes it has, and the group's other pages in a row under it.
public enum DesignStretch {
    public static let handle = "Page width"
    /// How far an arrow key moves the handle.
    public static let step = 20.0

    /// The width a page is shown at when the handle is at `wanted`: 320 to 1440, caught at a phone, a tablet and a desktop.
    public static func width(_ wanted: Double, own: Int) -> Int {
        let width = min(Double(max(1440, own)), max(320, wanted)).rounded()
        return [390, 834, 1440].first { abs(width - Double($0)) < 14 } ?? Int(bounded: width)
    }

    /// Whether a page has the handle: one of a size, not a slide, a piece or an SVG.
    public static func stretches(_ card: DesignBoard.Card?, _ frame: DesignFrame) -> Bool { card?.size != nil && frame.kind != .svg }

    /// `runs 116 px off the edge`, `fits` at another width, or nil when there is nothing to say.
    public static func note(over: Int, stretched: Bool) -> String? { over > 1 ? "runs \(over) px off the edge" : stretched ? "fits" : nil }

    /// The sizes a page is drawn at, when there are two or more.
    public static func sizes(_ cards: [DesignBoard.Card], of path: String) -> [DesignBoard.Card] {
        guard let page = cards.first(where: { $0.path == path })?.page else { return [] }
        let same = cards.filter { $0.page == page && $0.size != nil && !$0.waiting }
        return same.count > 1 ? same : []
    }

    private static func group(_ cards: [DesignBoard.Card], of path: String) -> [DesignBoard.Card] {
        guard let group = cards.first(where: { $0.path == path })?.group else { return [] }
        return cards.filter { $0.group == group && !$0.waiting }
    }

    /// The page before (-1) or after (1) an open one in its group.
    public static func neighbour(_ cards: [DesignBoard.Card], of path: String, by step: Int) -> String? {
        let all = group(cards, of: path)
        guard let at = all.firstIndex(where: { $0.path == path }), all.indices.contains(at + step) else { return nil }
        return all[at + step].path
    }

    /// The room the row takes under an open page, and how high a tab must be to have one.
    public static let rowHeight = 88.0, leastTab = 420.0
    public static let thumb = 64.0, between = 10.0

    /// A page in the row, with its width there.
    public struct Thumb: Equatable, Sendable, Identifiable {
        public var card: DesignBoard.Card
        public var width: Double
        public var id: String { card.path }
    }

    /// The pages before and after the open one that fit in one row, nearest first, in canvas order.
    public static func row(_ cards: [DesignBoard.Card], of path: String, width: Double) -> [Thumb] {
        let all = group(cards, of: path), room = width - 48
        guard let at = all.firstIndex(where: { $0.path == path }), all.count > 1 else { return [] }
        func wide(_ card: DesignBoard.Card) -> Double { thumb * min(1.8, max(0.4, Double(card.width) / Double(max(1, card.height)))) }
        var list: [Thumb] = [], used = -between, before = at - 1, after = at + 1
        while before >= 0 || after < all.count {
            var added = false
            if after < all.count, used + between + wide(all[after]) <= room {
                list.append(Thumb(card: all[after], width: wide(all[after]))); used += between + wide(all[after]); after += 1; added = true
            }
            if before >= 0, used + between + wide(all[before]) <= room {
                list.insert(Thumb(card: all[before], width: wide(all[before])), at: 0); used += between + wide(all[before]); before -= 1; added = true
            }
            if !added { break }
        }
        return list
    }

    /// The scale an open page fits the tab at, with its caption under it. `row`: the other pages stand below. `cover`: what
    /// the Look bar covers.
    public static func scale(width: Int, height: Int, tab: (width: Double, height: Double), row: Bool, cover: Double = 0) -> Double {
        let across = max(200, tab.width) - (row ? 96 : 48)
        let down = max(200, tab.height - cover - (row ? rowHeight + 60 : 76))
        return max(0.02, min(1, across / Double(max(1, width)), down / Double(max(1, height))))
    }

    /// The row goes when the page is zoomed over it.
    public static func clear(height: Double, tab: Double) -> Bool { 24 + height <= tab - rowHeight + 16 }
}

// MARK: what the pages run

/// Mason's script for Look, Match and Stretch in every frame. It posts objects to the app's "mason" message handler.
public enum DesignLookScript {
    /// A page is as wide as its frame: scrollbars take no room, as on a phone.
    public static let bars = #"""
        addEventListener('DOMContentLoaded', () => {
          const bare = document.createElement('style');
          bare.setAttribute('data-mason', 'bars');
          bare.textContent = 'html,body{scrollbar-width:none}html::-webkit-scrollbar,body::-webkit-scrollbar{display:none}';
          document.documentElement.appendChild(bare);
        });
        """#

    public static let source = #"""
        (() => {
          if (window.__masonLook) return;
          const post = m => { try { window.webkit.messageHandlers.mason.postMessage(m); } catch (e) {} };
          // §6: the look's token values on this page. A shuffle eases them; a slider does not.
          let kept = [], easing = 0;
          function show(vars, ease) {
            const root = document.documentElement;
            if (ease && !matchMedia('(prefers-reduced-motion:reduce)').matches) {
              let s = root.querySelector('style[data-mason="look"]');
              if (!s) {
                s = document.createElement('style');
                s.setAttribute('data-mason', 'look');
                s.textContent = '*,*::before,*::after{transition:color .45s,background-color .45s,border-color .45s,fill .45s,box-shadow .45s,font-size .45s,padding .45s,margin .45s,gap .45s,border-radius .45s!important}';
                root.appendChild(s);
              }
              clearTimeout(easing);
              easing = setTimeout(() => s.remove(), 700);
            }
            for (const n of kept) if (!(n in vars)) root.style.removeProperty(n);
            kept = Object.keys(vars);
            for (const n of kept) root.style.setProperty(n, vars[n]);
          }
          // §7: the parts pages share, measured at the page's own size. h is the height of its first screen.
          /*parts*/
          function measureParts(h){
            const W=innerWidth,Y=scrollY,box=e=>e.getBoundingClientRect(),round=v=>Math.round(v*10)/10;
            const seen=e=>{const r=box(e);return r.width>0&&r.height>0&&getComputedStyle(e).visibility!=='hidden'};
            const all=(root,q)=>[...root.querySelectorAll(q)].filter(seen),size=e=>parseFloat(getComputedStyle(e).fontSize);
            const title=all(document,'h1')[0],head=all(document,'header,nav,[role=banner],[role=navigation]').find(e=>{const r=box(e);return r.top+Y<24&&r.width>=W*.6&&r.height<h*.4&&!(title&&e.contains(title)&&size(title)>=32)});
            const foot=all(document,'footer,[role=contentinfo]').filter(e=>box(e).width>=W*.6).pop();
            const filled=e=>{const s=getComputedStyle(e);return s.backgroundImage!=='none'||!/^(transparent|rgba\(.*, 0\))$/.test(s.backgroundColor)};
            let button=null;
            for(let a=title&&title.parentElement;a&&a!==document.body&&a.tagName!=='MAIN'&&!button;a=a.parentElement)
              button=all(a,'button,a,[role=button]').filter(e=>filled(e)&&e.textContent.trim()&&box(e).top+Y<h&&!(head&&head.contains(e))).sort((x,y)=>box(y).width*box(y).height-box(x).width*box(x).height)[0]||null;
            return {title:title?round(size(title)):null,header:head?round(box(head).height):null,headerLinks:head?all(head,'a').length:0,footer:foot?round(box(foot).height):null,footerLinks:foot?all(foot,'a').length:0,button:button?round(box(button).height):null};
          }
          /*end parts*/
          // §8: how far the page runs past its right edge.
          let waiting = 0;
          function fits() {
            clearTimeout(waiting);
            waiting = setTimeout(() => {
              const e = document.documentElement;
              post({ over: Math.max(0, Math.round(e.scrollWidth - e.clientWidth)), wide: innerWidth });
            }, 16);
          }
          window.__masonLook = {
            show: show,
            measure: (h, wait) => setTimeout(() => document.fonts.ready.then(() => post({ parts: measureParts(h) })), wait),
            fits: () => { removeEventListener('resize', fits); addEventListener('resize', fits); fits(); }
          };
        })();
        """#

    public static func show(_ values: [DesignLook.Value], ease: Bool) -> String {
        var object: [String: String] = [:]
        for item in values { object[item.name] = item.value }
        let data = (try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys])) ?? Data("{}".utf8)
        return "window.__masonLook && window.__masonLook.show(\(String(decoding: data, as: UTF8.self)), \(ease));"
    }
    /// `height` is the page's first screen; `after` waits, in milliseconds, for a change of look to settle.
    public static func measure(height: Int, after: Int = 0) -> String { "window.__masonLook && window.__masonLook.measure(\(height), \(after));" }
    /// Says how the page fits now and each time its width changes.
    public static let fits = "window.__masonLook && window.__masonLook.fits();"

    public enum Message: Equatable {
        case parts(DesignParts)
        /// How far the page runs past its right edge at a width.
        case over(Int, width: Int)
    }

    /// What a page posted, or nil when it is not one of these.
    public static func message(_ body: Any) -> Message? {
        guard let object = body as? [String: Any] else { return nil }
        func number(_ value: Any?) -> Double? { (value as? NSNumber).map(\.doubleValue).flatMap { $0.isFinite ? min(100_000, max(0, $0)) : nil } }
        if let parts = object["parts"] as? [String: Any] {
            return .parts(DesignParts(title: number(parts["title"]), header: number(parts["header"]), headerLinks: Int(number(parts["headerLinks"]) ?? 0),
                                      footer: number(parts["footer"]), footerLinks: Int(number(parts["footerLinks"]) ?? 0), button: number(parts["button"])))
        }
        guard let over = number(object["over"]), let wide = number(object["wide"]) else { return nil }
        return .over(Int(over), width: Int(wide))
    }
}
