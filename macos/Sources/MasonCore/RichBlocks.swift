import Foundation

// Rich replies (docs/design/rich-replies.md): tables, ```chart``` and ```mermaid``` blocks, code with a header,
// pictures and file rows, and what Preview lists. Everything here is plain data the app draws natively and the command
// line prints or saves as SVG.

// MARK: - Charts

/// A ```chart``` block: `{"kind":"bar|line|area|donut|number","title","x":[...],"series":[{"name","values":[...]}],"unit"}`.
public struct ChartSpec: Codable, Equatable, Sendable {
    public enum Kind: String, Codable, CaseIterable, Sendable { case bar, line, area, donut, number }
    public struct Series: Codable, Equatable, Sendable {
        public var name: String
        public var values: [Double]
        public init(name: String, values: [Double]) { self.name = name; self.values = values }
    }
    public var kind: Kind
    public var title: String
    public var x: [String]
    public var series: [Series]
    public var unit: String?

    public init(kind: Kind, title: String, x: [String], series: [Series], unit: String? = nil) {
        self.kind = kind; self.title = title; self.x = x; self.series = series; self.unit = unit
    }

    enum Keys: String, CodingKey { case kind, title, x, series, unit }

    public init(from decoder: Decoder) throws {
        let box = try decoder.container(keyedBy: Keys.self)
        let named = (try? box.decode(String.self, forKey: .kind))?.lowercased() ?? "bar"
        guard let kind = Kind(rawValue: named) else { throw MasonError("“\(named)” is not a kind of chart (bar, line, area, donut or number)") }
        self.kind = kind
        title = (try? box.decode(String.self, forKey: .title)) ?? ""
        // x may be strings or numbers.
        if let strings = try? box.decode([String].self, forKey: .x) { x = strings }
        else if let numbers = try? box.decode([Double].self, forKey: .x) { x = numbers.map { number in number == number.rounded() ? Int(given: number).map { String($0) } ?? String(number) : String(number) } }
        else { x = [] }
        series = (try? box.decode([Series].self, forKey: .series)) ?? []
        unit = try? box.decode(String.self, forKey: .unit)
    }

    public func encode(to encoder: Encoder) throws {
        var box = encoder.container(keyedBy: Keys.self)
        try box.encode(kind, forKey: .kind); try box.encode(title, forKey: .title); try box.encode(x, forKey: .x)
        try box.encode(series, forKey: .series); try box.encodeIfPresent(unit, forKey: .unit)
    }

    /// The most labels and series a chart is drawn with, as on Windows; past them nothing in it can be read.
    static let mostLabels = 500, mostSeries = 12

    /// A number that can be drawn: finite, and within ±1e15 (docs/design/review-fixes.md §10).
    static func drawable(_ value: Double) -> Bool { value.isFinite && abs(value) <= 1e15 }

    /// The block's text as a chart, or why it cannot be drawn.
    public static func parse(_ text: String) -> Result<ChartSpec, ChartProblem> {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return .failure(ChartProblem("the block is empty")) }
        let spec: ChartSpec
        do { spec = try JSONDecoder().decode(ChartSpec.self, from: Data(trimmed.utf8)) }
        catch let error as MasonError { return .failure(ChartProblem(error.description)) }
        catch { return .failure(ChartProblem("it is not valid JSON")) }
        guard !spec.series.isEmpty, spec.series.contains(where: { !$0.values.isEmpty }) else { return .failure(ChartProblem("it has no values")) }
        if spec.kind != .number {
            guard !spec.x.isEmpty else { return .failure(ChartProblem("it has no x labels")) }
            if let bad = spec.series.first(where: { $0.values.count != spec.x.count }) {
                return .failure(ChartProblem("“\(bad.name)” has \(bad.values.count) values for \(spec.x.count) labels"))
            }
            guard spec.x.count <= mostLabels else { return .failure(ChartProblem("it has more than \(mostLabels) labels")) }
            guard spec.series.count <= mostSeries else { return .failure(ChartProblem("it has more than \(mostSeries) series")) }
        }
        guard spec.series.allSatisfy({ $0.values.allSatisfy(drawable) }) else { return .failure(ChartProblem("a number in it is too large")) }
        if spec.kind == .donut, let first = spec.series.first {
            guard !first.values.contains(where: { $0 < 0 }) else { return .failure(ChartProblem("a donut can't show negative values")) }
            guard first.values.contains(where: { $0 > 0 }) else { return .failure(ChartProblem("it has nothing to show")) }
        }
        return .success(spec)
    }

    /// The largest value, for scaling the axis.
    public var maximum: Double { series.flatMap(\.values).max() ?? 0 }

    /// "$6k", "1.2M", "40%" for axis labels: the unit as a prefix when it is a currency sign, else as a suffix.
    public func label(_ value: Double) -> String {
        let magnitude = abs(value)
        var number: String
        if magnitude >= 1_000_000 { number = Self.trim(value / 1_000_000) + "M" }
        else if magnitude >= 1_000 { number = Self.trim(value / 1_000) + "k" }
        else { number = Self.trim(value) }
        guard let unit, !unit.isEmpty else { return number }
        if ["$", "€", "£", "¥"].contains(unit) { return unit + number }
        if unit == "%" { return number + "%" }
        if unit.count <= 3, unit.uppercased() == unit, ["USD", "EUR", "GBP"].contains(unit) { number = (unit == "USD" ? "$" : unit == "EUR" ? "€" : "£") + number; return number }
        return number + (unit.count <= 2 ? unit : "")
    }

    static func trim(_ value: Double) -> String {
        let rounded = (value * 10).rounded() / 10
        return rounded == rounded.rounded() ? String(Int(bounded: rounded)) : String(format: "%.1f", rounded)
    }

    /// Up to five round steps from 0 to above the maximum: 0, 2k, 4k, 6k.
    public var ticks: [Double] {
        let top = max(maximum, 0)
        guard top > 0 else { return [0, 1] }
        let rough = top / 4
        let power = pow(10, floor(log10(rough)))
        let step = [1, 2, 2.5, 5, 10].map { $0 * power }.first { $0 >= rough } ?? rough
        var ticks: [Double] = []
        var value = 0.0
        while value < top + step * 0.999 { ticks.append(value); value += step; if ticks.count > 6 { break } }
        return ticks
    }

    /// The same data as another kind: Preview's Bars · Line switch.
    public func with(kind: Kind) -> ChartSpec { var copy = self; copy.kind = kind; return copy }

    /// The data as a table: Preview's Table switch.
    public var table: TableData {
        let headers = [""] + series.map(\.name)
        let rows = x.enumerated().map { index, label in [label] + series.map { index < $0.values.count ? Self.trim($0.values[index]) : "" } }
        return TableData(headers: headers, rows: rows, series: series.map { TableData.Series(name: $0.name, values: $0.values) })
    }

    /// The chart as a ```chart``` block, for Copy and the command line's source.
    public var source: String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        return String(decoding: (try? encoder.encode(self)) ?? Data(), as: UTF8.self)
    }

    /// A chart from a table (Chart it): bars for number columns against the first, a line when the first column looks
    /// like dates. nil when the table has no number column, or a number in it that cannot be drawn.
    public static func from(_ table: TableData) -> ChartSpec? {
        guard !table.series.isEmpty, table.series.allSatisfy({ $0.values.allSatisfy(drawable) }) else { return nil }
        let labels = table.labels.map { $0.replacingOccurrences(of: "*", with: "") }
        let dated = looksLikeDates(labels)
        let series = table.series.map { Series(name: $0.name, values: $0.values) }
        let first = table.headers.first?.trimmingCharacters(in: .whitespaces) ?? ""
        let title = series.map(\.name).prefix(2).joined(separator: " and ") + (first.isEmpty ? "" : " by " + first.lowercased())
        let unit = table.rows.first.flatMap { row -> String? in
            guard let column = table.headers.firstIndex(of: table.series[0].name), column < row.count else { return nil }
            let cell = row[column].trimmingCharacters(in: .whitespaces)
            if let sign = cell.first, "$€£".contains(sign) { return String(sign) }
            return cell.hasSuffix("%") ? "%" : nil
        }
        return ChartSpec(kind: dated ? .line : .bar, title: title, x: labels, series: series, unit: unit)
    }

    static let months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]

    /// Month names, quarters, years, ISO dates and days of the week.
    public static func looksLikeDates(_ labels: [String]) -> Bool {
        guard !labels.isEmpty else { return false }
        let patterns = [#"^\d{4}$"#, #"^\d{4}-\d{1,2}(-\d{1,2})?$"#, #"^\d{1,2}/\d{1,2}(/\d{2,4})?$"#, #"^q[1-4]( \d{2,4})?$"#, #"^\d{4} ?q[1-4]$"#,
                        #"^(mon|tue|wed|thu|fri|sat|sun)[a-z]*$"#, #"^week \d+$"#]
        return labels.allSatisfy { raw in
            let label = raw.trimmingCharacters(in: .whitespaces).lowercased()
            if months.contains(where: { label.hasPrefix($0) }) && label.count <= 14 { return true }
            return patterns.contains { label.range(of: $0, options: .regularExpression) != nil }
        }
    }
}

public struct ChartProblem: Error, Equatable, Sendable {
    public let reason: String
    public init(_ reason: String) { self.reason = reason }
}

// MARK: - Diagrams

/// A ```mermaid``` block: a flowchart or a sequence diagram, or a kind that is not drawn yet.
public enum Diagram: Equatable, Sendable {
    case flowchart(Flowchart)
    case sequence(SequenceDiagram)
    case unsupported(kind: String)

    /// Under the source of a kind Mason doesn't draw: nothing is wrong with the block.
    public static let notDrawnYet = "This kind of diagram isn't drawn yet"

    /// The most boxes, participants and messages a diagram is drawn with, as on Windows: past them it is a picture
    /// too large to hold in memory, let alone to read.
    static let mostBoxes = 60, mostParticipants = 12, mostMessages = 80

    /// True when there is something to draw and it is not too large (docs/design/review-fixes.md §10).
    public var drawable: Bool {
        switch self {
        case .flowchart(let chart): return (1...Diagram.mostBoxes).contains(chart.nodes.count)
        case .sequence(let sequence): return (1...Diagram.mostParticipants).contains(sequence.participants.count) && sequence.messages.count <= Diagram.mostMessages
        case .unsupported: return false
        }
    }

    public static func parse(_ source: String) -> Diagram {
        // Spaces count as one, as Mermaid shows them; a long run of them would keep the patterns below busy for seconds.
        let lines = source.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n")
            .map { $0.split(whereSeparator: \.isWhitespace).joined(separator: " ") }
            .filter { !$0.isEmpty && !$0.hasPrefix("%%") }
        guard let header = lines.first else { return .unsupported(kind: "") }
        let words = header.split(separator: " ").map(String.init)
        let kind = words.first?.lowercased() ?? ""
        switch kind {
        case "flowchart", "graph":
            let direction = Flowchart.Direction(rawValue: (words.dropFirst().first ?? "TD").uppercased()) ?? .topDown
            return .flowchart(Flowchart.parse(Array(lines.dropFirst()), direction: direction))
        case "sequencediagram":
            return .sequence(SequenceDiagram.parse(Array(lines.dropFirst())))
        default:
            return .unsupported(kind: words.first ?? "")
        }
    }
}

public struct Flowchart: Equatable, Sendable {
    public enum Direction: String, Equatable, Sendable {
        case leftRight = "LR", rightLeft = "RL", topDown = "TD", topBottom = "TB", bottomTop = "BT"
        public var horizontal: Bool { self == .leftRight || self == .rightLeft }
    }
    public enum Shape: String, Equatable, Sendable { case box, round, diamond, circle }
    public struct Node: Equatable, Sendable {
        public let id: String
        public var label: String
        public var shape: Shape
        /// The layer from the start (0 first) and the place within the layer, set by `layout`.
        public var rank = 0
        public var order = 0
    }
    public struct Edge: Equatable, Sendable {
        public let from: String
        public let to: String
        public var label: String
        public var dashed: Bool
        public var arrow: Bool
    }
    public var direction: Direction
    public var nodes: [Node]
    public var edges: [Edge]

    // `A`, `A[Label]`, `A(Label)`, `A{Label}`, `A((Label))`, `A([Label])`, `A>Label]`, `A[[Label]]`. A hyphen is part of a
    // name only in front of a letter or a number, so `A-->B` is two boxes and an arrow.
    static let nodePattern = try! NSRegularExpression(pattern: #"^([\p{L}\p{N}_][\w.]*(?:-(?=\w)[\w.]*)*)\s*(\(\(.*?\)\)|\(\[.*?\]\)|\[\[.*?\]\]|\[.*?\]|\(.*?\)|\{.*?\}|>.*?\])?"#)
    // `-->`, `---`, `-.->`, `==>`, `--x`, `--o`, with an optional `|label|` after, or `-- label -->`, `-. label .->` in between.
    static let edgePattern = try! NSRegularExpression(pattern: #"^\s*(?:(--|==|-\.)\s+([^-=>|][^>]*?)\s+)?(-->|---|-\.->|\.->|-\.-|==>|===|--x|--o|<-->)\s*(?:\|([^|]*)\|)?\s*"#)

    /// What follows a match: nothing when an accent stands right after the box or arrow, since it is one letter with its end.
    private static func after(_ match: NSTextCheckingResult, in text: String) -> Substring {
        Range(match.range, in: text).map { text[$0.upperBound...] } ?? ""
    }

    public static func parse(_ lines: [String], direction: Direction) -> Flowchart {
        var chart = Flowchart(direction: direction, nodes: [], edges: [])
        func node(_ id: String, _ shapeText: String?) {
            var label = id, shape = Shape.box
            if let text = shapeText, !text.isEmpty {
                if text.hasPrefix("((") { label = String(text.dropFirst(2).dropLast(2)); shape = .circle }
                else if text.hasPrefix("([") { label = String(text.dropFirst(2).dropLast(2)); shape = .round }
                else if text.hasPrefix("[[") { label = String(text.dropFirst(2).dropLast(2)) }
                else if text.hasPrefix("{") { label = String(text.dropFirst().dropLast()); shape = .diamond }
                else if text.hasPrefix("(") { label = String(text.dropFirst().dropLast()); shape = .round }
                else { label = String(text.dropFirst().dropLast()) }
                label = label.trimmingCharacters(in: CharacterSet(charactersIn: "\"' ")).replacingOccurrences(of: "<br>", with: " ").replacingOccurrences(of: "<br/>", with: " ")
            }
            if let at = chart.nodes.firstIndex(where: { $0.id == id }) {
                if shapeText != nil { chart.nodes[at].label = label; chart.nodes[at].shape = shape }
            } else { chart.nodes.append(Node(id: id, label: label, shape: shape)) }
        }
        let skipped = ["classdef", "class", "style", "linkstyle", "click", "subgraph", "end", "direction"]
        for raw in lines {
            for statement in raw.split(separator: ";").map({ $0.trimmingCharacters(in: .whitespaces) }) where !statement.isEmpty {
                if let first = statement.split(separator: " ").first, skipped.contains(first.lowercased()) { continue }
                var rest = Substring(statement)
                var previous: [String] = []
                var pending: (label: String, dashed: Bool, arrow: Bool)?
                while !rest.isEmpty {
                    // One node, or several joined with &.
                    var group: [String] = []
                    repeat {
                        let text = String(rest)
                        guard let match = nodePattern.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
                              let idRange = Range(match.range(at: 1), in: text) else { rest = ""; break }
                        let id = String(text[idRange])
                        let shape = Range(match.range(at: 2), in: text).map { String(text[$0]) }
                        node(id, shape)
                        group.append(id)
                        rest = after(match, in: text).drop { $0 == " " }
                        if rest.hasPrefix("&") { rest = rest.dropFirst().drop { $0 == " " } } else { break }
                    } while !rest.isEmpty
                    if let edge = pending { for from in previous { for to in group { chart.edges.append(Edge(from: from, to: to, label: edge.label, dashed: edge.dashed, arrow: edge.arrow)) } } }
                    pending = nil
                    previous = group
                    let text = String(rest)
                    guard !text.isEmpty, let match = edgePattern.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
                          let opRange = Range(match.range(at: 3), in: text) else { break }
                    let op = String(text[opRange])
                    let inner = Range(match.range(at: 2), in: text).map { String(text[$0]) }
                    let piped = Range(match.range(at: 4), in: text).map { String(text[$0]) }
                    let label = (piped ?? inner ?? "").trimmingCharacters(in: CharacterSet(charactersIn: "\"' "))
                    pending = (label, op.contains("."), op.hasSuffix(">") || op.hasSuffix("x") || op.hasSuffix("o"))
                    rest = after(match, in: text)
                }
            }
        }
        chart.layout()
        return chart
    }

    /// Layers by the longest path from a start (cycles cut where they close), then order within a layer as first seen.
    public mutating func layout() {
        var rank: [String: Int] = [:]
        let ids = nodes.map(\.id)
        let incoming = Set(edges.map(\.to))
        var starts = ids.filter { !incoming.contains($0) }
        if starts.isEmpty, let first = ids.first { starts = [first] }
        for id in starts { rank[id] = 0 }
        // Relax up to node-count rounds, which stops cycles from climbing forever.
        for _ in 0..<max(1, ids.count) {
            var changed = false
            for edge in edges where edge.from != edge.to {
                guard let from = rank[edge.from] else { continue }
                if (rank[edge.to] ?? -1) < from + 1, from + 1 < ids.count { rank[edge.to] = from + 1; changed = true }
            }
            if !changed { break }
        }
        var next: [Int: Int] = [:]
        for index in nodes.indices {
            let layer = rank[nodes[index].id] ?? 0
            nodes[index].rank = layer
            nodes[index].order = next[layer, default: 0]
            next[layer, default: 0] += 1
        }
    }

    public var layers: Int { (nodes.map(\.rank).max() ?? -1) + 1 }
    public var widest: Int { Dictionary(grouping: nodes, by: \.rank).values.map(\.count).max() ?? 0 }

    /// Where each node sits, in points, for boxes `size` apart: centres, and the whole size.
    public func frames(box: (width: Double, height: Double) = (120, 36), gap: (along: Double, across: Double) = (56, 22)) -> (centres: [String: (x: Double, y: Double)], width: Double, height: Double) {
        var centres: [String: (x: Double, y: Double)] = [:]
        let counts = Dictionary(grouping: nodes, by: \.rank).mapValues(\.count)
        let across = Double(widest)
        for node in nodes {
            let inLayer = Double(counts[node.rank] ?? 1)
            // Each layer is centred across the widest one.
            let offset = (across - inLayer) / 2 + Double(node.order)
            var layer = Double(node.rank)
            if direction == .rightLeft || direction == .bottomTop { layer = Double(layers - 1 - node.rank) }
            if direction.horizontal {
                centres[node.id] = (box.width / 2 + layer * (box.width + gap.along), box.height / 2 + offset * (box.height + gap.across))
            } else {
                centres[node.id] = (box.width / 2 + offset * (box.width + gap.across), box.height / 2 + layer * (box.height + gap.along))
            }
        }
        let width = direction.horizontal ? Double(layers) * box.width + Double(max(0, layers - 1)) * gap.along : across * box.width + max(0, across - 1) * gap.across
        let height = direction.horizontal ? across * box.height + max(0, across - 1) * gap.across : Double(layers) * box.height + Double(max(0, layers - 1)) * gap.along
        return (centres, width, height)
    }
}

public struct SequenceDiagram: Equatable, Sendable {
    public struct Participant: Equatable, Sendable { public let id: String; public var label: String }
    public struct Message: Equatable, Sendable {
        public let from: String
        public let to: String
        public let text: String
        public let dashed: Bool
    }
    public var participants: [Participant]
    public var messages: [Message]

    static let messagePattern = try! NSRegularExpression(pattern: #"^([^-+>:]+?)\s*(-->>|->>|-->|->|--x|-x|--\)|-\))\s*[+-]?\s*([^:]+?)\s*:\s*(.*)$"#)

    public static func parse(_ lines: [String]) -> SequenceDiagram {
        var diagram = SequenceDiagram(participants: [], messages: [])
        func add(_ id: String, _ label: String? = nil) {
            if let at = diagram.participants.firstIndex(where: { $0.id == id }) { if let label { diagram.participants[at].label = label } }
            else { diagram.participants.append(Participant(id: id, label: label ?? id)) }
        }
        for line in lines {
            let lower = line.lowercased()
            if lower.hasPrefix("participant ") || lower.hasPrefix("actor ") {
                let rest = line.drop { $0 != " " }.trimmingCharacters(in: .whitespaces)
                if let range = rest.range(of: " as ") { add(String(rest[..<range.lowerBound]).trimmingCharacters(in: .whitespaces), String(rest[range.upperBound...]).trimmingCharacters(in: .whitespaces)) }
                else { add(rest) }
                continue
            }
            guard let match = messagePattern.firstMatch(in: line, range: NSRange(line.startIndex..., in: line)),
                  let a = Range(match.range(at: 1), in: line), let op = Range(match.range(at: 2), in: line),
                  let b = Range(match.range(at: 3), in: line), let text = Range(match.range(at: 4), in: line) else { continue }
            let from = line[a].trimmingCharacters(in: .whitespaces), to = line[b].trimmingCharacters(in: .whitespaces)
            add(from); add(to)
            diagram.messages.append(Message(from: from, to: to, text: String(line[text]).trimmingCharacters(in: .whitespaces), dashed: line[op].hasPrefix("--")))
        }
        return diagram
    }
}

// MARK: - Code

/// What a code block's header says: the file and lines when it names a project file, else the language.
public struct CodeHeader: Equatable, Sendable {
    public var language: String
    public var path: String?
    public var lines: ClosedRange<Int>?

    /// "src/checkout.js · lines 18–22", "src/checkout.js", or the language ("swift"), or "Code".
    public var label: String {
        if let path {
            guard let lines else { return path }
            return path + (lines.count == 1 ? " · line \(lines.lowerBound)" : " · lines \(lines.lowerBound)–\(lines.upperBound)")
        }
        return language.isEmpty ? "Code" : language
    }

    static let pathPattern = try! NSRegularExpression(pattern: #"([A-Za-z0-9_][\w./-]*\.[A-Za-z0-9]{1,8})(?:[:#]L?(\d+)(?:\s*[-–]\s*L?(\d+))?|\s*\(lines?\s+(\d+)(?:\s*[-–]\s*(\d+))?\))?"#)

    /// From the fence's info (` ```js path=src/checkout.js:18-22 `) or, failing that, a path on the line before
    /// (`` `src/checkout.js` lines 18–22: ``).
    public static func parse(info: String, lineBefore: String? = nil) -> CodeHeader {
        let words = info.trimmingCharacters(in: .whitespaces).split(separator: " ").map(String.init)
        var header = CodeHeader(language: "", path: nil, lines: nil)
        for word in words {
            if let eq = word.firstIndex(of: "="), ["path", "file", "title", "filename"].contains(word[..<eq].lowercased()) {
                let value = String(word[word.index(after: eq)...]).trimmingCharacters(in: CharacterSet(charactersIn: "\"'"))
                apply(value, to: &header)
            } else if header.language.isEmpty, !word.contains("."), !word.contains("/") {
                header.language = word.lowercased()
            } else if header.path == nil, word.contains(".") || word.contains("/") {
                apply(word, to: &header)
            }
        }
        if header.language.isEmpty, let path = header.path { header.language = (path as NSString).pathExtension.lowercased() }
        if header.path == nil, let before = lineBefore?.trimmingCharacters(in: .whitespaces), !before.isEmpty, before.count < 160,
           before.hasSuffix(":") || before.hasPrefix("`") || before.hasPrefix("**") {
            let cleaned = before.replacingOccurrences(of: "`", with: "").replacingOccurrences(of: "*", with: "")
            var found = CodeHeader(language: header.language, path: nil, lines: nil)
            apply(cleaned, to: &found, search: true)
            // A path before the block counts only when it has a folder or a file name with an extension the block's language matches loosely.
            if let path = found.path, path.contains("/") || header.language.isEmpty || (path as NSString).pathExtension.lowercased() == header.language || language(of: path) == header.language {
                header.path = path; header.lines = found.lines
            }
        }
        return header
    }

    static func apply(_ text: String, to header: inout CodeHeader, search: Bool = false) {
        // No path is this long, and looking for one in a long run of one letter takes seconds.
        guard text.utf8.count <= 1024 else { return }
        guard let match = pathPattern.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              let pathRange = Range(match.range(at: 1), in: text) else { return }
        let path = String(text[pathRange])
        guard !path.hasPrefix("http"), !path.contains("://"), path.rangeOfCharacter(from: .letters) != nil else { return }
        // A version number or a sentence's end is not a path.
        if search, path.range(of: #"^\d+(\.\d+)+$"#, options: .regularExpression) != nil { return }
        header.path = ActivityScenes.normalize(path)
        func number(_ group: Int) -> Int? { Range(match.range(at: group), in: text).flatMap { Int(text[$0]) }.map { Int(bounded: $0) } }
        if let start = number(2) ?? number(4) {
            let end = number(3) ?? number(5) ?? start
            header.lines = start...max(start, end)
        }
    }

    /// The fence language a file's extension goes with.
    public static func language(of path: String) -> String {
        let ext = (path as NSString).pathExtension.lowercased()
        let names = ["js": "javascript", "mjs": "javascript", "cjs": "javascript", "ts": "typescript", "tsx": "typescript", "jsx": "javascript",
                     "py": "python", "rb": "ruby", "rs": "rust", "kt": "kotlin", "cs": "csharp", "cpp": "cpp", "cc": "cpp", "hpp": "cpp", "h": "c",
                     "sh": "bash", "yml": "yaml", "md": "markdown", "htm": "html"]
        return names[ext] ?? ext
    }
}

/// Colours for code by language: keywords, strings, numbers and comments.
public enum Syntax {
    public enum Kind: String, Equatable, Sendable { case plain, keyword, string, number, comment }
    public struct Token: Equatable, Sendable { public let text: String; public let kind: Kind }

    static let common: Set<String> = ["if", "else", "for", "while", "return", "break", "continue", "switch", "case", "default", "do", "in", "try", "catch",
                                      "throw", "throws", "true", "false", "null", "nil", "new", "class", "struct", "enum", "import", "from", "export",
                                      "const", "let", "var", "func", "function", "def", "async", "await", "public", "private", "static", "self", "this",
                                      "and", "or", "not", "is", "as", "with", "yield", "lambda", "pass", "None", "True", "False", "interface", "type",
                                      "extends", "implements", "fn", "mut", "pub", "use", "mod", "impl", "where", "guard", "extension", "protocol",
                                      "package", "go", "defer", "chan", "select", "void", "int", "string", "bool", "final", "override", "elif", "end",
                                      "then", "fi", "echo", "local", "namespace", "using", "readonly", "of", "typeof", "instanceof", "super"]
    static let hashComments: Set<String> = ["python", "py", "ruby", "rb", "bash", "sh", "shell", "zsh", "yaml", "yml", "toml", "r", "perl", "dockerfile", "makefile", "ini", "conf"]
    static let plainLanguages: Set<String> = ["text", "txt", "plain", "output", "console", "log", "csv", "diff"]

    /// One line of code as coloured pieces. Block comments are not followed across lines.
    public static func tokens(_ line: String, language: String) -> [Token] {
        let lang = language.lowercased()
        if plainLanguages.contains(lang) { return [Token(text: line, kind: .plain)] }
        let hash = hashComments.contains(lang)
        let html = ["html", "xml", "svg", "vue"].contains(lang)
        var tokens: [Token] = []
        var plain = ""
        func flush() { if !plain.isEmpty { tokens.append(Token(text: plain, kind: .plain)); plain = "" } }
        let chars = Array(line)
        var i = 0
        while i < chars.count {
            let c = chars[i]
            let next = i + 1 < chars.count ? chars[i + 1] : "\0"
            if (!hash && !html && c == "/" && next == "/") || (hash && c == "#") || (lang == "sql" && c == "-" && next == "-") || (html && c == "<" && chars[i...].starts(with: "<!--")) {
                flush(); tokens.append(Token(text: String(chars[i...]), kind: .comment)); return tokens
            }
            if !hash, !html, c == "/", next == "*" {
                flush()
                var j = i + 2
                while j + 1 < chars.count, !(chars[j] == "*" && chars[j + 1] == "/") { j += 1 }
                j = min(chars.count, j + 2)
                tokens.append(Token(text: String(chars[i..<j]), kind: .comment)); i = j; continue
            }
            if c == "\"" || c == "'" || c == "`" {
                flush()
                var j = i + 1
                while j < chars.count, chars[j] != c { j += chars[j] == "\\" ? 2 : 1 }
                j = min(chars.count, j + 1)
                tokens.append(Token(text: String(chars[i..<j]), kind: .string)); i = j; continue
            }
            if c.isNumber, plain.last.map({ !$0.isLetter && $0 != "_" }) ?? true {
                flush()
                var j = i
                while j < chars.count, chars[j].isNumber || chars[j] == "." || chars[j] == "_" || chars[j] == "x" || chars[j].isHexDigit && j > i { j += 1 }
                tokens.append(Token(text: String(chars[i..<j]), kind: .number)); i = j; continue
            }
            if c.isLetter || c == "_" {
                var j = i
                while j < chars.count, chars[j].isLetter || chars[j].isNumber || chars[j] == "_" { j += 1 }
                let word = String(chars[i..<j])
                if !html, common.contains(word), plain.last != "." { flush(); tokens.append(Token(text: word, kind: .keyword)) } else { plain += word }
                i = j; continue
            }
            plain.append(c); i += 1
        }
        flush()
        return tokens
    }
}

// MARK: - Pictures, files and Preview

/// A Markdown picture in a reply: `![alt](path)`.
public struct ReplyPicture: Equatable, Sendable {
    public let alt: String
    public let source: String

    static let pattern = try! NSRegularExpression(pattern: #"!\[([^\]]*)\]\(([^)\s]+)(?:\s+"[^"]*")?\)"#)

    public static func find(_ text: String) -> [ReplyPicture] {
        pattern.matches(in: text, range: NSRange(text.startIndex..., in: text)).compactMap { match in
            guard let alt = Range(match.range(at: 1), in: text), let source = Range(match.range(at: 2), in: text) else { return nil }
            return ReplyPicture(alt: String(text[alt]), source: String(text[source]))
        }
    }

    /// A prose line that is only a picture.
    public static func only(_ line: String) -> ReplyPicture? {
        let trimmed = line.trimmingCharacters(in: .whitespaces)
        guard let found = find(trimmed).first, trimmed.hasPrefix("!["), trimmed.hasSuffix(")") else { return nil }
        return found
    }
}

/// A file a reply made or names, shown as a row with Open: badge, name, "new file · 84 lines".
public struct ReplyFile: Equatable, Sendable {
    public let path: String
    public let created: Bool
    public let lines: Int?

    public static let kinds: Set<String> = ["html", "htm", "pdf", "png", "jpg", "jpeg", "gif", "webp", "svg", "csv"]

    /// "html", "pdf", "png"…: the badge.
    public var badge: String { (path as NSString).pathExtension.lowercased() }
    public var detail: String {
        let what = created ? "new file" : "changed"
        guard let lines, !["png", "jpg", "jpeg", "gif", "webp", "pdf"].contains(badge) else { return what }
        return what + " · \(lines) \(lines == 1 ? "line" : "lines")"
    }
    public var isPicture: Bool { ["png", "jpg", "jpeg", "gif", "webp", "svg"].contains(badge) }

    static let mention = try! NSRegularExpression(pattern: #"`([^`\s]+\.(?:html?|pdf|png|jpe?g|gif|webp|svg|csv))`"#, options: [.caseInsensitive])

    /// The files to show under a reply: the ones the run created or changed of these kinds, then ones the text names in
    /// `code`, each once.
    public static func rows(answer: String, changes: [FileChange]) -> [ReplyFile] {
        var rows: [ReplyFile] = [], seen: Set<String> = []
        for change in changes where !change.deleted && kinds.contains((change.path as NSString).pathExtension.lowercased()) {
            guard seen.insert(change.path.lowercased()).inserted else { continue }
            rows.append(ReplyFile(path: change.path, created: change.created, lines: change.isOpaque ? nil : Steps.lineCount(change.after)))
        }
        for match in mention.matches(in: answer, range: NSRange(answer.startIndex..., in: answer)) {
            guard let range = Range(match.range(at: 1), in: answer) else { continue }
            let path = ActivityScenes.normalize(String(answer[range]))
            guard !path.contains("://"), seen.insert(path.lowercased()).inserted else { continue }
            rows.append(ReplyFile(path: path, created: false, lines: nil))
        }
        return Array(rows.prefix(8))
    }
}

/// Something Preview can show: from this conversation (charts, tables, diagrams, pages, pictures in reply order) or
/// the project's pages.
public struct PreviewItem: Equatable, Identifiable, Sendable {
    public enum Kind: String, Equatable, Sendable { case chart, table, diagram, page, picture, pdf }
    public let kind: Kind
    public let title: String
    /// The block's text (chart JSON, table Markdown, mermaid source) or the file's path.
    public let source: String
    public let fromConversation: Bool

    public init(kind: Kind, title: String, source: String, fromConversation: Bool) {
        self.kind = kind; self.title = title; self.source = source; self.fromConversation = fromConversation
    }
    public var id: String { kind.rawValue + ":" + source.prefix(200) }

    /// What the picker calls the kind: "chart", "table", "diagram", "page".
    public var kindWord: String { kind.rawValue }

    /// The items a reply holds, in reply order.
    public static func items(in answer: String, changes: [FileChange] = []) -> [PreviewItem] {
        var items: [PreviewItem] = []
        for block in MarkdownBlocks.split(answer, final: true) {
            switch block.kind {
            case .code:
                let language = block.fenceLanguage
                if language == "chart", case .success(let spec) = ChartSpec.parse(block.text) {
                    items.append(PreviewItem(kind: .chart, title: spec.title.isEmpty ? "Chart" : spec.title, source: block.text, fromConversation: true))
                } else if language == "mermaid" {
                    let diagram = Diagram.parse(block.text)
                    guard diagram.drawable else { continue }
                    items.append(PreviewItem(kind: .diagram, title: diagramTitle(diagram), source: block.text, fromConversation: true))
                }
            case .table:
                if let table = Tables.find(in: block.text).first {
                    items.append(PreviewItem(kind: .table, title: "Table · \(table.rows.count) \(table.rows.count == 1 ? "row" : "rows")", source: block.text, fromConversation: true))
                }
            case .prose:
                for picture in ReplyPicture.find(block.text) {
                    items.append(PreviewItem(kind: .picture, title: picture.alt.isEmpty ? (picture.source as NSString).lastPathComponent : picture.alt, source: picture.source, fromConversation: true))
                }
            }
        }
        for file in ReplyFile.rows(answer: answer, changes: changes) {
            let kind: Kind = file.isPicture ? .picture : file.badge == "pdf" ? .pdf : .page
            guard file.badge != "csv" else { continue }
            items.append(PreviewItem(kind: kind, title: file.path, source: file.path, fromConversation: true))
        }
        return items
    }

    static func diagramTitle(_ diagram: Diagram) -> String {
        switch diagram {
        case .flowchart(let chart): return chart.nodes.isEmpty ? "Diagram" : "Diagram · " + chart.nodes.prefix(3).map(\.label).joined(separator: " → ")
        case .sequence(let sequence): return "Diagram · " + sequence.participants.prefix(3).map(\.label).joined(separator: ", ")
        case .unsupported: return "Diagram"
        }
    }

    /// The project's pages for the picker's "The project" part: HTML files, the top ones first.
    public static func projectPages(_ paths: [String]) -> [PreviewItem] {
        paths.filter { ["html", "htm"].contains(($0 as NSString).pathExtension.lowercased()) && !$0.contains("node_modules/") && !$0.hasPrefix(".") }
            .sorted { ($0.split(separator: "/").count, $0) < ($1.split(separator: "/").count, $1) }
            .prefix(30)
            .map { PreviewItem(kind: .page, title: $0, source: $0, fromConversation: false) }
    }
}

extension MarkdownBlock {
    /// The fence's first word, lowercased: "chart", "mermaid", "swift".
    public var fenceLanguage: String { language.split(separator: " ").first.map { $0.lowercased() } ?? "" }

    /// How a finished block is shown: drawn, as its source with `undrawn` under it when it was meant to be drawn and
    /// cannot be, or as the code or text it is.
    public enum Shown: Equatable { case chart(ChartSpec), diagram(Diagram), table(TableData), notDrawn, code, text }

    public var shown: Shown {
        switch kind {
        case .code:
            if fenceLanguage == "chart" {
                guard case .success(let spec) = ChartSpec.parse(text) else { return .notDrawn }
                return .chart(spec)
            }
            if fenceLanguage == "mermaid" {
                let diagram = Diagram.parse(text)
                return diagram.drawable ? .diagram(diagram) : .notDrawn
            }
            return .code
        case .table:
            if let table = Tables.find(in: text).first { return .table(table) }
            // A row of dashes says a table was meant; without one these are lines that begin with a bar.
            let lines = text.components(separatedBy: "\n").map { $0.trimmingCharacters(in: .whitespaces) }
            return lines.contains { $0.contains("-") && $0.allSatisfy { "|-: ".contains($0) } } ? .notDrawn : .text
        case .prose: return .text
        }
    }

    /// The line under the source of a block that is not drawn.
    public var undrawn: String {
        if fenceLanguage == "mermaid", case .unsupported(let kind) = Diagram.parse(text), !kind.isEmpty { return Diagram.notDrawnYet }
        return RichBlocks.notDrawn
    }
}

extension TableData {
    /// The most rows a table shows in the thread before "Showing 200 of N · Open".
    public static let shownRows = 200

    /// "Table · 4 rows".
    public var label: String { "Table · \(rows.count) \(rows.count == 1 ? "row" : "rows")" }

    /// Columns whose cells are all numbers, shown right-aligned with tabular figures.
    public var numericColumns: Set<Int> {
        Set(headers.indices.filter { column in column > 0 && !rows.isEmpty && rows.allSatisfy { column < $0.count && (Tables.number($0[column]) != nil || $0[column].isEmpty) } })
    }

    /// The table as Markdown, for Copy.
    public var markdown: String {
        let line = { (cells: [String]) in "| " + cells.joined(separator: " | ") + " |" }
        return ([line(headers), line(headers.indices.map { numericColumns.contains($0) ? "---:" : "---" })] + rows.map(line)).joined(separator: "\n")
    }

    /// The table as CSV, for Shift-Copy.
    public var csv: String {
        func cell(_ text: String) -> String {
            let plain = Tables.plain(text)
            return plain.contains(",") || plain.contains("\"") || plain.contains("\n") ? "\"" + plain.replacingOccurrences(of: "\"", with: "\"\"") + "\"" : plain
        }
        return ([headers] + rows).map { $0.map(cell).joined(separator: ",") }.joined(separator: "\n") + "\n"
    }

    /// The rows sorted by one column: numbers by value, the rest by text. Preview's sort by column.
    public func sorted(by column: Int, ascending: Bool) -> [[String]] {
        rows.sorted { a, b in
            let x = column < a.count ? a[column] : "", y = column < b.count ? b[column] : ""
            if let p = Tables.number(x), let q = Tables.number(y) { return ascending ? p < q : p > q }
            let order = Tables.plain(x).localizedStandardCompare(Tables.plain(y))
            return ascending ? order == .orderedAscending : order == .orderedDescending
        }
    }
}

extension Tables {
    /// A cell's inline Markdown as runs of text, bold or not: `**bold**` and `__bold__` are bold; `*italic*`,
    /// `_italic_`, `~~struck~~` and `` `code` `` lose their markers; `[text](url)` keeps its text. For the command
    /// line and CSV; the app draws the same Markdown itself.
    public static func runs(_ text: String) -> [(text: String, bold: Bool)] {
        let chars = Array(text)
        var out: [(text: String, bold: Bool)] = [], current = "", bold = false, italic: Character? = nil, i = 0
        func flush() { if !current.isEmpty { out.append((current, bold)); current = "" } }
        func alnum(_ at: Int) -> Bool { at >= 0 && at < chars.count && (chars[at].isLetter || chars[at].isNumber) }
        func space(_ at: Int) -> Bool { at < 0 || at >= chars.count || chars[at].isWhitespace }
        func pair(_ marker: Character, from: Int) -> Bool {
            var j = from
            while j + 1 < chars.count { if chars[j] == marker && chars[j + 1] == marker { return true }; j += 1 }
            return false
        }
        while i < chars.count {
            let c = chars[i], next: Character? = i + 1 < chars.count ? chars[i + 1] : nil
            if c == "\\", let next, "\\`*_[]~()#|".contains(next) { current.append(next); i += 2; continue }
            if c == "`", let end = chars[(i + 1)...].firstIndex(of: "`") { current += String(chars[(i + 1)..<end]); i = end + 1; continue }
            if c == "*" || c == "_", next == c, bold || (!space(i + 2) && pair(c, from: i + 2)) { flush(); bold.toggle(); i += 2; continue }
            if c == "~", next == "~" { i += 2; continue }
            if c == "*" || c == "_" {
                if italic == c, !space(i - 1), c == "*" || !alnum(i + 1) { italic = nil; i += 1; continue }
                if italic == nil, !space(i + 1), c == "*" || !alnum(i - 1), chars[(i + 1)...].contains(c) { italic = c; i += 1; continue }
            }
            if c == "[", let close = chars[(i + 1)...].firstIndex(of: "]"), close + 1 < chars.count, chars[close + 1] == "(",
               let end = chars[(close + 2)...].firstIndex(of: ")") {
                current += String(chars[(i + 1)..<close]); i = end + 1; continue
            }
            current.append(c); i += 1
        }
        flush()
        return out
    }

    /// A cell without its inline Markdown markers: "**Temporary structures**" → "Temporary structures".
    public static func plain(_ text: String) -> String { runs(text).map(\.text).joined() }
}

public enum RichBlocks {
    /// Under the source of a block that cannot be read or drawn (docs/design/review-fixes.md §10).
    public static let notDrawn = "This block could not be drawn."

    /// Taught to the model in the chat and Ask system prompts (rich-replies.md §3).
    public static let promptLine = """
        To show numbers as a chart, write a fenced block with the language chart holding JSON, for example:
        ```chart
        {"kind":"bar","title":"Revenue by month","x":["Jan","Feb","Mar"],"series":[{"name":"Revenue","values":[4200,5100,6100]}],"unit":"$"}
        ```
        kind is bar, line, area, donut or number. Flowcharts and sequence diagrams can be written as mermaid blocks.
        """

    /// "revenue-by-month": a file name from a title.
    public static func slug(_ title: String) -> String {
        let lowered = title.lowercased().map { $0.isLetter || $0.isNumber ? $0 : "-" }
        let joined = String(lowered).split(separator: "-").joined(separator: "-")
        return joined.isEmpty ? "chart" : String(joined.prefix(60))
    }
}
