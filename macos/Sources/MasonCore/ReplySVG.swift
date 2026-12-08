import Foundation

// Charts and diagrams as SVG, for the command line (rich-replies.md §8: the terminal does not draw them, it saves them
// to .mason/out and prints one line) and for Save in the apps.

public enum ReplySVG {
    static let ink = "#1F1D1A", muted = "#8A837A", line = "#E2DDD5", accent = "#A3401F"
    static let palette = ["#A3401F", "#2F7A45", "#3D6FA8", "#B7791F", "#7A4FA3", "#4C8C8C"]

    static func escape(_ text: String) -> String {
        text.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;").replacingOccurrences(of: ">", with: "&gt;").replacingOccurrences(of: "\"", with: "&quot;")
    }
    static func n(_ value: Double) -> String { String(format: "%.1f", value) }

    /// A chart as an SVG document, 640 × 300.
    public static func chart(_ spec: ChartSpec) -> String {
        let width = 640.0, height = 300.0
        var body = ""
        if !spec.title.isEmpty { body += "<text x=\"16\" y=\"24\" font-size=\"14\" font-weight=\"600\" fill=\"\(ink)\">\(escape(spec.title))</text>" }
        switch spec.kind {
        case .number:
            let value = spec.series.first?.values.last ?? 0
            body += "<text x=\"16\" y=\"120\" font-size=\"56\" font-weight=\"600\" fill=\"\(ink)\">\(escape(spec.label(value)))</text>"
            if let name = spec.series.first?.name { body += "<text x=\"16\" y=\"150\" font-size=\"13\" fill=\"\(muted)\">\(escape(name))</text>" }
        case .donut:
            let values = spec.series.first?.values ?? []
            let total = max(values.reduce(0, +), 0.0001)
            let cx = 160.0, cy = 165.0, r = 100.0, inner = 60.0
            var angle = -Double.pi / 2
            for (index, value) in values.enumerated() {
                let sweep = value / total * 2 * .pi
                let end = angle + sweep
                let large = sweep > .pi ? 1 : 0
                let path = "M\(n(cx + r * cos(angle))),\(n(cy + r * sin(angle))) A\(n(r)),\(n(r)) 0 \(large) 1 \(n(cx + r * cos(end))),\(n(cy + r * sin(end))) L\(n(cx + inner * cos(end))),\(n(cy + inner * sin(end))) A\(n(inner)),\(n(inner)) 0 \(large) 0 \(n(cx + inner * cos(angle))),\(n(cy + inner * sin(angle))) Z"
                body += "<path d=\"\(path)\" fill=\"\(palette[index % palette.count])\"/>"
                let label = index < spec.x.count ? spec.x[index] : ""
                body += "<rect x=\"300\" y=\"\(n(70 + Double(index) * 24))\" width=\"10\" height=\"10\" rx=\"2\" fill=\"\(palette[index % palette.count])\"/>"
                body += "<text x=\"318\" y=\"\(n(79 + Double(index) * 24))\" font-size=\"12\" fill=\"\(ink)\">\(escape(label)) · \(escape(spec.label(value)))</text>"
                angle = end
            }
        case .bar, .line, .area:
            let left = 56.0, right = width - 16, top = 44.0, bottom = height - 34
            let ticks = spec.ticks
            let top_ = max(ticks.last ?? 1, 0.0001)
            func y(_ value: Double) -> Double { bottom - (value / top_) * (bottom - top) }
            for tick in ticks {
                body += "<line x1=\"\(n(left))\" y1=\"\(n(y(tick)))\" x2=\"\(n(right))\" y2=\"\(n(y(tick)))\" stroke=\"\(line)\"/>"
                body += "<text x=\"\(n(left - 8))\" y=\"\(n(y(tick) + 4))\" font-size=\"11\" text-anchor=\"end\" fill=\"\(muted)\">\(escape(spec.label(tick)))</text>"
            }
            let count = max(spec.x.count, 1)
            let slot = (right - left) / Double(count)
            for (index, label) in spec.x.enumerated() {
                body += "<text x=\"\(n(left + slot * (Double(index) + 0.5)))\" y=\"\(n(bottom + 18))\" font-size=\"11\" text-anchor=\"middle\" fill=\"\(muted)\">\(escape(label))</text>"
            }
            for (s, series) in spec.series.enumerated() {
                let colour = palette[s % palette.count]
                if spec.kind == .bar {
                    let barWidth = slot * 0.6 / Double(spec.series.count)
                    for (index, value) in series.values.enumerated() {
                        let x = left + slot * Double(index) + slot * 0.2 + barWidth * Double(s)
                        body += "<rect x=\"\(n(x))\" y=\"\(n(y(max(0, value))))\" width=\"\(n(barWidth))\" height=\"\(n(bottom - y(max(0, value))))\" rx=\"2\" fill=\"\(colour)\"/>"
                    }
                } else {
                    let points = series.values.enumerated().map { "\(n(left + slot * (Double($0.offset) + 0.5))),\(n(y($0.element)))" }
                    if spec.kind == .area, let first = points.first, let last = points.last {
                        let start = first.split(separator: ",")[0], end = last.split(separator: ",")[0]
                        body += "<polygon points=\"\(start),\(n(bottom)) \(points.joined(separator: " ")) \(end),\(n(bottom))\" fill=\"\(colour)\" fill-opacity=\"0.18\"/>"
                    }
                    body += "<polyline points=\"\(points.joined(separator: " "))\" fill=\"none\" stroke=\"\(colour)\" stroke-width=\"2\"/>"
                }
            }
        }
        return document(width: width, height: height, body)
    }

    /// A drawable diagram as an SVG document; nil for a kind that is not drawn yet.
    public static func diagram(_ diagram: Diagram) -> String? {
        switch diagram {
        case .unsupported: return nil
        case .flowchart(let chart):
            let box = (width: 140.0, height: 38.0), margin = 20.0
            let frames = chart.frames(box: box, gap: (60, 24))
            var body = "<defs><marker id=\"a\" markerWidth=\"8\" markerHeight=\"8\" refX=\"7\" refY=\"4\" orient=\"auto\"><path d=\"M0,0 L8,4 L0,8 Z\" fill=\"\(muted)\"/></marker></defs>"
            for edge in chart.edges {
                guard let a = frames.centres[edge.from], let b = frames.centres[edge.to] else { continue }
                let (x1, y1, x2, y2) = clipEnds(a, b, box, horizontal: chart.direction.horizontal)
                body += "<line x1=\"\(n(x1 + margin))\" y1=\"\(n(y1 + margin))\" x2=\"\(n(x2 + margin))\" y2=\"\(n(y2 + margin))\" stroke=\"\(muted)\" stroke-width=\"1.4\"\(edge.dashed ? " stroke-dasharray=\"4 3\"" : "")\(edge.arrow ? " marker-end=\"url(#a)\"" : "")/>"
                if !edge.label.isEmpty {
                    body += "<text x=\"\(n((x1 + x2) / 2 + margin))\" y=\"\(n((y1 + y2) / 2 + margin - 5))\" font-size=\"11\" text-anchor=\"middle\" fill=\"\(muted)\">\(escape(edge.label))</text>"
                }
            }
            for node in chart.nodes {
                guard let c = frames.centres[node.id] else { continue }
                let x = c.x - box.width / 2 + margin, y = c.y - box.height / 2 + margin
                switch node.shape {
                case .diamond:
                    body += "<polygon points=\"\(n(c.x + margin)),\(n(y)) \(n(x + box.width)),\(n(c.y + margin)) \(n(c.x + margin)),\(n(y + box.height)) \(n(x)),\(n(c.y + margin))\" fill=\"#FFFFFF\" stroke=\"\(line)\"/>"
                case .circle:
                    body += "<ellipse cx=\"\(n(c.x + margin))\" cy=\"\(n(c.y + margin))\" rx=\"\(n(box.width / 2))\" ry=\"\(n(box.height / 2))\" fill=\"#FFFFFF\" stroke=\"\(line)\"/>"
                default:
                    body += "<rect x=\"\(n(x))\" y=\"\(n(y))\" width=\"\(n(box.width))\" height=\"\(n(box.height))\" rx=\"\(node.shape == .round ? 18 : 8)\" fill=\"#FFFFFF\" stroke=\"\(line)\"/>"
                }
                body += "<text x=\"\(n(c.x + margin))\" y=\"\(n(c.y + margin + 4))\" font-size=\"12\" font-family=\"monospace\" text-anchor=\"middle\" fill=\"\(ink)\">\(escape(node.label))</text>"
            }
            return document(width: frames.width + margin * 2, height: frames.height + margin * 2, body)
        case .sequence(let sequence):
            let column = 160.0, margin = 20.0, row = 40.0
            let width = Double(max(1, sequence.participants.count)) * column + margin
            let height = 60 + Double(sequence.messages.count + 1) * row
            var body = "<defs><marker id=\"a\" markerWidth=\"8\" markerHeight=\"8\" refX=\"7\" refY=\"4\" orient=\"auto\"><path d=\"M0,0 L8,4 L0,8 Z\" fill=\"\(muted)\"/></marker></defs>"
            func x(_ id: String) -> Double { Double(sequence.participants.firstIndex { $0.id == id } ?? 0) * column + column / 2 + margin / 2 }
            for participant in sequence.participants {
                let cx = x(participant.id)
                body += "<rect x=\"\(n(cx - 60))\" y=\"10\" width=\"120\" height=\"32\" rx=\"8\" fill=\"#FFFFFF\" stroke=\"\(line)\"/>"
                body += "<text x=\"\(n(cx))\" y=\"30\" font-size=\"12\" font-family=\"monospace\" text-anchor=\"middle\" fill=\"\(ink)\">\(escape(participant.label))</text>"
                body += "<line x1=\"\(n(cx))\" y1=\"42\" x2=\"\(n(cx))\" y2=\"\(n(height - 10))\" stroke=\"\(line)\" stroke-dasharray=\"3 3\"/>"
            }
            for (index, message) in sequence.messages.enumerated() {
                let y = 60 + Double(index + 1) * row
                let a = x(message.from), b = x(message.to)
                body += "<line x1=\"\(n(a))\" y1=\"\(n(y))\" x2=\"\(n(b == a ? a + 30 : b))\" y2=\"\(n(y))\" stroke=\"\(muted)\" stroke-width=\"1.4\"\(message.dashed ? " stroke-dasharray=\"4 3\"" : "") marker-end=\"url(#a)\"/>"
                body += "<text x=\"\(n((a + b) / 2))\" y=\"\(n(y - 6))\" font-size=\"11\" text-anchor=\"middle\" fill=\"\(ink)\">\(escape(message.text))</text>"
            }
            return document(width: width, height: height, body)
        }
    }

    /// Where a line between two box centres meets each box's edge.
    public static func clipEnds(_ a: (x: Double, y: Double), _ b: (x: Double, y: Double), _ box: (width: Double, height: Double), horizontal: Bool) -> (Double, Double, Double, Double) {
        let dx = b.x - a.x, dy = b.y - a.y
        guard dx != 0 || dy != 0 else { return (a.x, a.y, b.x, b.y) }
        let tx = dx == 0 ? Double.infinity : (box.width / 2) / abs(dx)
        let ty = dy == 0 ? Double.infinity : (box.height / 2) / abs(dy)
        let t = min(tx, ty)
        return (a.x + dx * t, a.y + dy * t, b.x - dx * t, b.y - dy * t)
    }

    static func document(width: Double, height: Double, _ body: String) -> String {
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"\(Int(width.rounded(.up)))\" height=\"\(Int(height.rounded(.up)))\" viewBox=\"0 0 \(n(width)) \(n(height))\" font-family=\"-apple-system, Segoe UI, sans-serif\">"
            + "<rect width=\"100%\" height=\"100%\" fill=\"#FFFFFF\"/>" + body + "</svg>\n"
    }
}

/// How the command line prints a reply's rich blocks (rich-replies.md §8).
public enum ReplyPrint {
    /// A table as aligned columns; box rules only on a terminal. Numbers right-aligned and never wrapped. Cells lose
    /// their inline Markdown markers; `bold` styles the header and `**bold**` text (identity when piped). With a
    /// `width`, text columns wrap so the table fits it.
    public static func table(_ table: TableData, tty: Bool, width: Int? = nil, bold: (String) -> String = { $0 }) -> [String] {
        let numeric = table.numericColumns
        let columns = table.headers.count
        typealias Cell = [(char: Character, bold: Bool)]
        func cell(_ text: String, header: Bool) -> Cell { Tables.runs(text).flatMap { run in run.text.map { ($0, header || run.bold) } } }
        let head = table.headers.map { cell($0, header: true) }
        let body = table.rows.map { row in (0..<columns).map { cell($0 < row.count ? row[$0] : "", header: false) } }
        let natural = (0..<columns).map { column in ([head] + body).map { column < $0.count ? $0[column].count : 0 }.max() ?? 0 }
        let widths = fitted(natural, numeric: numeric, width: width.map { $0 - (tty ? 3 * columns + 1 : 2 * max(0, columns - 1)) })

        func render(_ piece: ArraySlice<(char: Character, bold: Bool)>) -> String {
            var text = "", run = "", runBold = false
            for item in piece {
                if item.bold != runBold, !run.isEmpty { text += runBold ? bold(run) : run; run = "" }
                runBold = item.bold; run.append(item.char)
            }
            return text + (runBold && !run.isEmpty ? bold(run) : run)
        }
        func row(_ cells: [Cell]) -> [String] {
            let wrapped = (0..<columns).map { wrap(cells[$0], numeric.contains($0) ? Int.max : widths[$0]) }
            let height = wrapped.map(\.count).max() ?? 1
            return (0..<height).map { line in
                let padded = (0..<columns).map { column -> String in
                    let piece = line < wrapped[column].count ? wrapped[column][line] : []
                    let space = String(repeating: " ", count: max(0, widths[column] - piece.count))
                    return numeric.contains(column) ? space + render(piece[...]) : render(piece[...]) + space
                }
                return tty ? "│ " + padded.joined(separator: " │ ") + " │" : padded.joined(separator: "  ")
            }
        }
        guard tty else { return row(head) + body.flatMap(row) }
        func rule(_ left: String, _ mid: String, _ right: String) -> String { left + widths.map { String(repeating: "─", count: $0 + 2) }.joined(separator: mid) + right }
        return [rule("┌", "┬", "┐")] + row(head) + [rule("├", "┼", "┤")] + body.flatMap(row) + [rule("└", "┴", "┘")]
    }

    /// Column widths within `room`: numbers keep their width; text columns share what is left, a narrow one keeping
    /// its own width and the rest splitting the remainder evenly (never below 8).
    static func fitted(_ natural: [Int], numeric: Set<Int>, width room: Int?) -> [Int] {
        guard let room, natural.reduce(0, +) > room else { return natural }
        var widths = natural
        var left = room - natural.indices.filter { numeric.contains($0) }.reduce(0) { $0 + natural[$1] }
        var text = natural.indices.filter { !numeric.contains($0) }.sorted { natural[$0] < natural[$1] }
        while let first = text.first {
            let share = max(8, left / text.count)
            if natural[first] <= share { widths[first] = natural[first]; left -= natural[first]; text.removeFirst(); continue }
            for column in text { widths[column] = min(natural[column], share) }
            break
        }
        return widths
    }

    /// Words of a cell wrapped to `width` columns; a word longer than the width is cut.
    static func wrap(_ cell: [(char: Character, bold: Bool)], _ width: Int) -> [[(char: Character, bold: Bool)]] {
        guard cell.count > width, width > 0 else { return [cell] }
        var lines: [[(char: Character, bold: Bool)]] = [], line: [(char: Character, bold: Bool)] = [], word: [(char: Character, bold: Bool)] = []
        func place() {
            while word.count > width {
                if !line.isEmpty { lines.append(line); line = [] }
                lines.append(Array(word.prefix(width))); word.removeFirst(width)
            }
            guard !word.isEmpty else { return }
            if line.isEmpty { line = word }
            else if line.count + 1 + word.count <= width { line.append((" ", false)); line += word }
            else { lines.append(line); line = word }
            word = []
        }
        for item in cell { if item.char == " " { place() } else { word.append(item) } }
        place()
        if !line.isEmpty { lines.append(line) }
        return lines.isEmpty ? [[]] : lines
    }

    /// Saves a chart or diagram block to `.mason/out/<slug>.svg` in the project and returns the line to print:
    /// `▸ Chart “Revenue by month” saved to .mason/out/revenue-by-month.svg`. A block that cannot be drawn says why.
    public static func save(_ block: MarkdownBlock, in root: URL) -> String? {
        let language = block.fenceLanguage
        guard language == "chart" || language == "mermaid" else { return nil }
        let svg: String, what: String, title: String
        if language == "chart" {
            switch ChartSpec.parse(block.text) {
            case .failure(let problem): return "▸ " + problem.message
            case .success(let spec):
                svg = ReplySVG.chart(spec); what = "Chart"; title = spec.title.isEmpty ? "chart" : spec.title
            }
        } else {
            let diagram = Diagram.parse(block.text)
            guard let drawn = ReplySVG.diagram(diagram) else { return "▸ Diagram · " + Diagram.notDrawn }
            svg = drawn; what = "Diagram"
            title = PreviewItem.diagramTitle(diagram).replacingOccurrences(of: "Diagram · ", with: "").replacingOccurrences(of: " → ", with: " ")
        }
        let folder = root.appendingPathComponent(".mason/out")
        let base = RichBlocks.slug(title)
        var name = base + ".svg", counter = 2
        while FileManager.default.fileExists(atPath: folder.appendingPathComponent(name).path),
              (try? String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8)) != svg {
            name = "\(base)-\(counter).svg"; counter += 1
        }
        do {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            try Data(svg.utf8).write(to: folder.appendingPathComponent(name), options: .atomic)
        } catch { return "▸ \(what) “\(title)” could not be saved: \(error.localizedDescription)" }
        return "▸ \(what) “\(title)” saved to .mason/out/\(name)"
    }

    /// A picture line: `▸ Picture “alt” · path`.
    public static func picture(_ picture: ReplyPicture) -> String {
        "▸ Picture “\(picture.alt.isEmpty ? (picture.source as NSString).lastPathComponent : picture.alt)” · " + picture.source
    }
}
