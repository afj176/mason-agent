import SwiftUI
import AppKit
import Charts
import PDFKit
import UniformTypeIdentifiers
import MasonCore

// Rich replies (docs/design/rich-replies.md, boards V1–V3): every table, chart, diagram, code block and picture in a
// reply sits in a white card (1 point line, 10 point radius) whose 34 point header holds a plain label on the left and
// quiet text buttons on the right. Every Open shows the item in the side panel's Preview, with a picker of what the
// conversation and the project hold.

extension AppModel {
    /// Open: the item goes to Preview — the side panel beside a session, a sheet beside a chat.
    func openInPreview(_ item: PreviewItem) {
        if item.kind == .page, session != nil, pane == .code {
            previewItem = nil
            openPreview(item.source)
            return
        }
        previewItem = item
        if pane == .code, session != nil { panel = "website"; showChanges = true } else { previewSheet = true }
    }

    /// Whether an item is the one Preview shows now: the sheet is open with it, or the side panel beside this session
    /// is open on Preview with it. Closing Preview, showing something else in it, or going to another session or
    /// chat (which clears the item) ends "Showing in Preview".
    func isShowing(_ source: String) -> Bool {
        guard let item = previewItem, item.source == source else { return false }
        return previewSheet || (pane == .code && session != nil && showChanges && panel == "website")
    }

    /// A file in the project the reply belongs to, when there is one and the file is there.
    func projectFile(_ path: String) -> String? {
        guard pane == .code, let root = session?.workspace, !path.hasPrefix("/"), !path.contains("..") else { return nil }
        return FileManager.default.fileExists(atPath: URL(fileURLWithPath: root).appendingPathComponent(path).path) ? path : nil
    }
}

/// The card every rich block sits in: header (label · buttons) over the content.
struct BlockCard<Buttons: View, Content: View>: View {
    let label: String
    var showing = false
    @ViewBuilder let buttons: () -> Buttons
    @ViewBuilder let content: () -> Content

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 12) {
                Text(label).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                if showing { Text("Showing in Preview").font(.system(size: 12)).foregroundStyle(Brand.muted) }
                Spacer(minLength: 8)
                HStack(spacing: 12) { buttons() }
                    .buttonStyle(.plain).font(.system(size: 12)).foregroundStyle(Brand.muted)
            }
            .padding(.horizontal, 12)
            .frame(height: 34)
            .overlay(alignment: .bottom) { Rectangle().fill(Brand.seam.opacity(0.6)).frame(height: 1) }
            content()
        }
        .background(Brand.surface)
        .clipShape(RoundedRectangle(cornerRadius: 10))
        .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
    }
}

func copyToPasteboard(_ text: String) {
    NSPasteboard.general.clearContents()
    NSPasteboard.general.setString(text, forType: .string)
}

/// A view as a picture on the pasteboard (Copy image).
@MainActor
func copyImage<V: View>(_ view: V, width: CGFloat, height: CGFloat) {
    let renderer = ImageRenderer(content: view.frame(width: width, height: height).background(Color.white))
    renderer.scale = 2
    guard let image = renderer.nsImage else { return }
    NSPasteboard.general.clearContents()
    NSPasteboard.general.writeObjects([image])
}

/// Save…: PNG or SVG, picked by the name's extension.
@MainActor
func saveImage<V: View>(_ view: V, width: CGFloat, height: CGFloat, name: String, svg: String?) {
    let panel = NSSavePanel()
    panel.nameFieldStringValue = RichBlocks.slug(name) + (svg == nil ? ".png" : ".svg")
    panel.allowedContentTypes = svg == nil ? [.png] : [.svg, .png]
    panel.message = "Save as a PNG picture, or an SVG drawing that stays sharp."
    guard panel.runModal() == .OK, let url = panel.url else { return }
    if url.pathExtension.lowercased() == "svg", let svg {
        try? Data(svg.utf8).write(to: url, options: .atomic)
        return
    }
    let renderer = ImageRenderer(content: view.frame(width: width, height: height).background(Color.white))
    renderer.scale = 2
    guard let image = renderer.nsImage, let tiff = image.tiffRepresentation, let bitmap = NSBitmapImageRep(data: tiff),
          let png = bitmap.representation(using: .png, properties: [:]) else { return }
    try? png.write(to: url, options: .atomic)
}

// MARK: - Code

/// Code: header with the file and lines when the block names a project file, else the language; Copy everywhere and
/// Open file for a project file; colours by language. `note` is a quiet line under it.
struct CodeCard: View {
    @EnvironmentObject var model: AppModel
    let block: MarkdownBlock
    var lineBefore: String?
    var note: String?

    var header: CodeHeader { CodeHeader.parse(info: block.language, lineBefore: lineBefore) }

    var body: some View {
        let header = self.header
        let file = header.path.flatMap { model.projectFile($0) }
        VStack(alignment: .leading, spacing: 6) {
            BlockCard(label: file != nil ? header.label : (header.language.isEmpty ? "Code" : header.language)) {
                Button("Copy") { copyToPasteboard(block.text) }
                if let file { Button("Open file") { model.openFile(file, line: header.lines?.lowerBound ?? 1) } }
            } content: {
                CodeLines(text: block.text, language: header.language.isEmpty ? CodeHeader.language(of: header.path ?? "") : header.language)
            }
            if let note { Text(note).font(.system(size: 12)).foregroundStyle(Brand.muted) }
        }
    }
}

/// Lines of code with colours, scrolling sideways.
struct CodeLines: View {
    let text: String
    let language: String

    static func coloured(_ line: String, _ language: String) -> Text {
        Syntax.tokens(line, language: language).reduce(Text("")) { sum, token in
            let piece = Text(token.text)
            switch token.kind {
            case .keyword: return sum + piece.foregroundColor(Color(red: 0.64, green: 0.25, blue: 0.12))
            case .string: return sum + piece.foregroundColor(Color(red: 0.18, green: 0.48, blue: 0.27))
            case .number: return sum + piece.foregroundColor(Color(red: 0.24, green: 0.44, blue: 0.66))
            case .comment: return sum + piece.foregroundColor(Color(red: 0.54, green: 0.51, blue: 0.48))
            case .plain: return sum + piece
            }
        }
    }

    var body: some View {
        ScrollView(.horizontal) {
            VStack(alignment: .leading, spacing: 0) {
                ForEach(Array(text.components(separatedBy: "\n").enumerated()), id: \.offset) { _, line in
                    CodeLines.coloured(line.isEmpty ? " " : line, language).fixedSize()
                }
            }
            .font(.system(size: 12, design: .monospaced))
            .lineSpacing(3)
            .textSelection(.enabled)
            .padding(.horizontal, 12).padding(.vertical, 10)
        }
    }
}

// MARK: - Tables

/// A real table: header row, numbers right-aligned in tabular figures, row lines, up to 200 rows. Copy (Markdown; with
/// Shift held, CSV) · Chart it (a chart card right under it) · Open. No chart is added automatically.
struct TableCard: View {
    @EnvironmentObject var model: AppModel
    let table: TableData
    let source: String
    @State private var charted = false

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            BlockCard(label: table.label, showing: model.isShowing(source)) {
                Button("Copy") { copyToPasteboard(NSEvent.modifierFlags.contains(.shift) ? table.csv : table.markdown) }
                    .help("Copy as Markdown; hold Shift for CSV")
                if ChartSpec.from(table) != nil { Button("Chart it") { charted.toggle() } }
                Button("Open") { model.openInPreview(PreviewItem(kind: .table, title: table.label, source: source, fromConversation: true)) }
            } content: {
                TableGrid(table: table, rows: Array(table.rows.prefix(TableData.shownRows)))
                if table.rows.count > TableData.shownRows {
                    HStack {
                        Text("Showing \(TableData.shownRows) of \(table.rows.count)").foregroundStyle(Brand.muted)
                        Button("Open") { model.openInPreview(PreviewItem(kind: .table, title: table.label, source: source, fromConversation: true)) }.buttonStyle(LinkButtonStyle())
                    }
                    .font(.system(size: 12)).padding(.horizontal, 12).frame(height: 30)
                }
            }
            if charted, let spec = ChartSpec.from(table) { ChartCard(spec: spec, source: spec.source) }
        }
    }
}

/// The grid of a table. `sort` makes the headers buttons that sort by their column (Preview).
struct TableGrid: View {
    let table: TableData
    let rows: [[String]]
    var sort: ((Int) -> Void)?

    /// The width the table has to fill, read from the card.
    @State private var available: CGFloat = 600

    /// The side padding of a cell, and the narrowest a wrapped text column gets before the table scrolls sideways.
    static let padding: CGFloat = 24, textMinimum: CGFloat = 140

    var body: some View {
        let numeric = table.numericColumns
        let widths = TableGrid.widths(natural: natural(), numeric: numeric, available: available)
        ScrollView(.horizontal) {
            Grid(alignment: .leading, horizontalSpacing: 0, verticalSpacing: 0) {
                GridRow {
                    ForEach(Array(table.headers.enumerated()), id: \.offset) { column, header in
                        Group {
                            if let sort {
                                Button { sort(column) } label: { Text(MarkdownBlockView.inline(header)).fixedSize(horizontal: false, vertical: true) }.buttonStyle(.plain)
                            } else { Text(MarkdownBlockView.inline(header)).fixedSize(horizontal: false, vertical: true) }
                        }
                        .font(.system(size: 12, weight: .semibold)).foregroundStyle(Brand.muted)
                        .multilineTextAlignment(numeric.contains(column) ? .trailing : .leading)
                        .frame(width: max(0, widths[column] - TableGrid.padding), alignment: numeric.contains(column) ? .trailing : .leading)
                        .padding(.horizontal, TableGrid.padding / 2).padding(.vertical, 7).frame(minHeight: 30)
                    }
                }
                ForEach(Array(rows.enumerated()), id: \.offset) { _, row in
                    Divider().gridCellUnsizedAxes(.horizontal)
                    GridRow {
                        ForEach(Array(row.enumerated()), id: \.offset) { column, cell in
                            // Text wraps within its column; numbers stay on one line, right-aligned.
                            Text(MarkdownBlockView.inline(cell))
                                .font(.system(size: 13)).monospacedDigit()
                                .foregroundStyle(Brand.ink)
                                .lineLimit(numeric.contains(column) ? 1 : nil)
                                .fixedSize(horizontal: false, vertical: true)
                                .textSelection(.enabled)
                                .frame(width: max(0, (column < widths.count ? widths[column] : TableGrid.textMinimum) - TableGrid.padding),
                                       alignment: numeric.contains(column) ? .trailing : .leading)
                                .padding(.horizontal, TableGrid.padding / 2).padding(.vertical, 6).frame(minHeight: 30)
                        }
                    }
                }
            }
            .padding(.bottom, 2)
        }
        .background(GeometryReader { proxy in Color.clear.preference(key: TableWidthKey.self, value: proxy.size.width) })
        .onPreferenceChange(TableWidthKey.self) { width in if width > 0, abs(width - available) > 0.5 { available = width } }
    }

    /// Each column's width on one line: its widest cell (bold cells measured bold) plus padding.
    func natural() -> [CGFloat] {
        let head = NSFont.systemFont(ofSize: 12, weight: .semibold)
        let plain = NSFont.monospacedDigitSystemFont(ofSize: 13, weight: .regular), bold = NSFont.monospacedDigitSystemFont(ofSize: 13, weight: .bold)
        func measure(_ text: String, _ font: NSFont) -> CGFloat { (Tables.plain(text) as NSString).size(withAttributes: [.font: font]).width }
        return table.headers.indices.map { column in
            var widest = measure(table.headers[column], head)
            for row in rows where column < row.count {
                widest = max(widest, measure(row[column], row[column].contains("**") || row[column].contains("__") ? bold : plain))
            }
            return ceil(widest) + TableGrid.padding + 4
        }
    }

    /// Numbers keep their width. Text columns share the rest: a short one keeps its width, longer ones split what is
    /// left evenly (never below `textMinimum`, past which the table scrolls sideways) and wrap; room to spare goes to
    /// the widest text column, so the table fills the card.
    static func widths(natural: [CGFloat], numeric: Set<Int>, available: CGFloat) -> [CGFloat] {
        var widths = natural
        let text = natural.indices.filter { !numeric.contains($0) }
        guard !text.isEmpty else { return widths }
        var left = available - natural.indices.filter { numeric.contains($0) }.reduce(0) { $0 + natural[$1] }
        var open = text.sorted { natural[$0] < natural[$1] }
        while let first = open.first {
            let share = max(textMinimum, left / CGFloat(open.count))
            if natural[first] <= share { widths[first] = natural[first]; left -= natural[first]; open.removeFirst(); continue }
            for column in open { widths[column] = share }
            open = []
        }
        let total = widths.reduce(0, +)
        if total < available, let widest = text.max(by: { natural[$0] < natural[$1] }) { widths[widest] += available - total }
        return widths
    }
}

private struct TableWidthKey: PreferenceKey {
    static let defaultValue: CGFloat = 0
    static func reduce(value: inout CGFloat, nextValue: () -> CGFloat) { value = max(value, nextValue()) }
}

// MARK: - Charts

/// A chart drawn with Swift Charts, ~170 points tall. Header: title · Copy image · Save · Open.
struct ChartCard: View {
    @EnvironmentObject var model: AppModel
    let spec: ChartSpec
    let source: String

    var body: some View {
        BlockCard(label: spec.title.isEmpty ? "Chart" : spec.title, showing: model.isShowing(source)) {
            Button("Copy image") { copyImage(ChartDrawing(spec: spec).padding(16), width: 640, height: 300) }
            Button("Save") { saveImage(ChartDrawing(spec: spec).padding(16), width: 640, height: 300, name: spec.title.isEmpty ? "chart" : spec.title, svg: ReplySVG.chart(spec)) }
            Button("Open") { model.openInPreview(PreviewItem(kind: .chart, title: spec.title.isEmpty ? "Chart" : spec.title, source: source, fromConversation: true)) }
        } content: {
            ChartDrawing(spec: spec).frame(height: 170).padding(12)
        }
    }
}

/// The app's own drawing of a chart: bars, a line, an area, a donut or one number.
struct ChartDrawing: View {
    let spec: ChartSpec

    struct Point: Identifiable {
        let id: Int
        let label: String
        let series: String
        let value: Double
    }

    var points: [Point] {
        var made: [Point] = []
        for series in spec.series {
            for (index, value) in series.values.enumerated() where index < max(spec.x.count, 1) {
                made.append(Point(id: made.count, label: index < spec.x.count ? spec.x[index] : "", series: series.name, value: value))
            }
        }
        return made
    }

    var body: some View {
        switch spec.kind {
        case .number:
            VStack(alignment: .leading, spacing: 4) {
                Text(spec.label(spec.series.first?.values.last ?? 0)).font(.system(size: 44, weight: .semibold)).foregroundStyle(Brand.ink)
                Text(spec.series.first?.name ?? "").font(.system(size: 13)).foregroundStyle(Brand.muted)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
        case .donut:
            Chart(points.filter { $0.series == spec.series.first?.name }) { point in
                SectorMark(angle: .value(point.series, point.value), innerRadius: .ratio(0.6), angularInset: 1)
                    .foregroundStyle(by: .value("Label", point.label))
            }
            .accessibilityLabel(spec.title)
        default:
            Chart(points) { point in
                switch spec.kind {
                case .line:
                    LineMark(x: .value("x", point.label), y: .value(point.series, point.value))
                        .foregroundStyle(by: .value("Series", point.series))
                case .area:
                    AreaMark(x: .value("x", point.label), y: .value(point.series, point.value))
                        .foregroundStyle(by: .value("Series", point.series))
                default:
                    BarMark(x: .value("x", point.label), y: .value(point.series, point.value))
                        .foregroundStyle(by: .value("Series", point.series))
                        .position(by: .value("Series", point.series))
                }
            }
            .chartLegend(spec.series.count > 1 ? .visible : .hidden)
            .chartYAxis {
                AxisMarks { value in
                    AxisGridLine()
                    AxisValueLabel { if let number = value.as(Double.self) { Text(spec.label(number)) } }
                }
            }
            .accessibilityLabel(spec.title)
        }
    }
}

// MARK: - Diagrams

/// A mermaid flowchart or sequence diagram drawn natively. Header: Diagram · Show source · Copy image · Open.
struct DiagramCard: View {
    @EnvironmentObject var model: AppModel
    let diagram: Diagram
    let source: String
    @State private var sourceShown = false

    var body: some View {
        BlockCard(label: "Diagram", showing: model.isShowing(source)) {
            Button(sourceShown ? "Hide source" : "Show source") { sourceShown.toggle() }
            Button("Copy image") { let size = DiagramDrawing.size(diagram); copyImage(DiagramDrawing(diagram: diagram), width: size.width, height: size.height) }
            Button("Open") { model.openInPreview(PreviewItem(kind: .diagram, title: "Diagram", source: source, fromConversation: true)) }
        } content: {
            if sourceShown {
                CodeLines(text: source, language: "text")
            } else {
                ScrollView(.horizontal) { DiagramDrawing(diagram: diagram).padding(12) }
            }
        }
    }
}

/// Boxes, arrows and labels for a flowchart; lifelines and messages for a sequence diagram. Node text is monospace.
struct DiagramDrawing: View {
    let diagram: Diagram
    static let box = (width: 130.0, height: 36.0)

    static func size(_ diagram: Diagram) -> CGSize {
        switch diagram {
        case .flowchart(let chart):
            let frames = chart.frames(box: box, gap: (56, 22))
            return CGSize(width: frames.width + 4, height: frames.height + 4)
        case .sequence(let sequence):
            return CGSize(width: Double(max(1, sequence.participants.count)) * 160, height: 60 + Double(sequence.messages.count + 1) * 38)
        case .unsupported: return .zero
        }
    }

    var body: some View {
        let size = DiagramDrawing.size(diagram)
        Canvas { context, _ in
            switch diagram {
            case .flowchart(let chart): drawFlowchart(chart, in: &context)
            case .sequence(let sequence): drawSequence(sequence, in: &context)
            case .unsupported: break
            }
        }
        .frame(width: size.width, height: size.height)
        .accessibilityLabel("Diagram")
    }

    func arrow(_ context: inout GraphicsContext, from start: CGPoint, to end: CGPoint, dashed: Bool, head: Bool, colour: Color) {
        var line = Path()
        line.move(to: start); line.addLine(to: end)
        context.stroke(line, with: .color(colour), style: StrokeStyle(lineWidth: 1.4, dash: dashed ? [4, 3] : []))
        guard head else { return }
        let angle = atan2(end.y - start.y, end.x - start.x)
        var tip = Path()
        tip.move(to: end)
        tip.addLine(to: CGPoint(x: end.x - 8 * cos(angle - 0.4), y: end.y - 8 * sin(angle - 0.4)))
        tip.addLine(to: CGPoint(x: end.x - 8 * cos(angle + 0.4), y: end.y - 8 * sin(angle + 0.4)))
        tip.closeSubpath()
        context.fill(tip, with: .color(colour))
    }

    func drawFlowchart(_ chart: Flowchart, in context: inout GraphicsContext) {
        let box = DiagramDrawing.box
        let frames = chart.frames(box: box, gap: (56, 22))
        let offset = 2.0
        for edge in chart.edges {
            guard let a = frames.centres[edge.from], let b = frames.centres[edge.to] else { continue }
            let (x1, y1, x2, y2) = ReplySVG.clipEnds(a, b, box, horizontal: chart.direction.horizontal)
            arrow(&context, from: CGPoint(x: x1 + offset, y: y1 + offset), to: CGPoint(x: x2 + offset, y: y2 + offset), dashed: edge.dashed, head: edge.arrow, colour: Brand.muted)
            if !edge.label.isEmpty {
                context.draw(Text(edge.label).font(.system(size: 11)).foregroundColor(Brand.muted), at: CGPoint(x: (x1 + x2) / 2 + offset, y: (y1 + y2) / 2 + offset - 8))
            }
        }
        for node in chart.nodes {
            guard let c = frames.centres[node.id] else { continue }
            let rect = CGRect(x: c.x - box.width / 2 + offset, y: c.y - box.height / 2 + offset, width: box.width, height: box.height)
            let shape: Path
            switch node.shape {
            case .diamond:
                var path = Path()
                path.move(to: CGPoint(x: rect.midX, y: rect.minY)); path.addLine(to: CGPoint(x: rect.maxX, y: rect.midY))
                path.addLine(to: CGPoint(x: rect.midX, y: rect.maxY)); path.addLine(to: CGPoint(x: rect.minX, y: rect.midY)); path.closeSubpath()
                shape = path
            case .circle: shape = Path(ellipseIn: rect)
            case .round: shape = Path(roundedRect: rect, cornerRadius: 18)
            case .box: shape = Path(roundedRect: rect, cornerRadius: 8)
            }
            context.fill(shape, with: .color(Brand.surface))
            context.stroke(shape, with: .color(Brand.seam), lineWidth: 1)
            context.draw(Text(node.label).font(.system(size: 12, design: .monospaced)).foregroundColor(Brand.ink), in: rect.insetBy(dx: 6, dy: 9))
        }
    }

    func drawSequence(_ sequence: SequenceDiagram, in context: inout GraphicsContext) {
        let column = 160.0, height = DiagramDrawing.size(.sequence(sequence)).height
        func x(_ id: String) -> Double { Double(sequence.participants.firstIndex { $0.id == id } ?? 0) * column + column / 2 }
        for participant in sequence.participants {
            let cx = x(participant.id)
            let rect = CGRect(x: cx - 60, y: 4, width: 120, height: 32)
            context.fill(Path(roundedRect: rect, cornerRadius: 8), with: .color(Brand.surface))
            context.stroke(Path(roundedRect: rect, cornerRadius: 8), with: .color(Brand.seam), lineWidth: 1)
            context.draw(Text(participant.label).font(.system(size: 12, design: .monospaced)).foregroundColor(Brand.ink), at: CGPoint(x: cx, y: 20))
            var life = Path()
            life.move(to: CGPoint(x: cx, y: 36)); life.addLine(to: CGPoint(x: cx, y: height - 4))
            context.stroke(life, with: .color(Brand.seam), style: StrokeStyle(lineWidth: 1, dash: [3, 3]))
        }
        for (index, message) in sequence.messages.enumerated() {
            let y = 56 + Double(index + 1) * 38
            let a = x(message.from), b = x(message.to)
            arrow(&context, from: CGPoint(x: a, y: y), to: CGPoint(x: b == a ? a + 30 : b, y: y), dashed: message.dashed, head: true, colour: Brand.muted)
            context.draw(Text(message.text).font(.system(size: 11)).foregroundColor(Brand.ink), at: CGPoint(x: (a + b) / 2, y: y - 10))
        }
    }
}

// MARK: - Pictures and files

/// A picture a reply shows: inline up to 480 points wide, with Open for full size.
struct PictureCard: View {
    @EnvironmentObject var model: AppModel
    let picture: ReplyPicture
    /// Whether a picture on the web has been read and is shown.
    @State private var read = false

    var url: URL? {
        if picture.source.hasPrefix("file://") { return URL(string: picture.source) }
        if picture.source.hasPrefix("/") { return URL(fileURLWithPath: picture.source) }
        guard let root = model.session?.workspace, model.pane == .code else { return nil }
        return URL(fileURLWithPath: root).appendingPathComponent(picture.source)
    }

    var body: some View {
        BlockCard(label: picture.alt.isEmpty ? (picture.source as NSString).lastPathComponent : picture.alt, showing: model.isShowing(picture.source)) {
            if read || WebPictures.address(picture.source) == nil {
                Button("Open") { model.openInPreview(PreviewItem(kind: .picture, title: picture.alt, source: picture.source, fromConversation: true)) }
            }
        } content: {
            Group {
                if let address = WebPictures.address(picture.source) { WebPictureView(address: address, read: $read) } else { PictureView(url: url) }
            }
            .frame(maxWidth: 480, maxHeight: 360, alignment: .leading).padding(10)
        }
        .frame(maxWidth: 500, alignment: .leading)
    }
}

extension AppModel {
    /// Which sites the pictures of the reply in view may be read from without asking.
    var pictureSites: (String) -> Bool {
        let home = dataHome
        if pane == .chat { return { [chat] host in chat.map { WebPictures.allows(host, in: $0, home: home) } ?? false } }
        return { [session] host in session.map { WebPictures.allows(host, in: $0, home: home) } ?? false }
    }
}

/// A picture on the web: its address as a link, and the picture instead once Mason may read it and has.
struct WebPictureView: View {
    @EnvironmentObject var model: AppModel
    let address: URL
    @Binding var read: Bool
    @State private var image: NSImage?
    /// What was read already: the thread draws its rows again as they scroll by.
    private static let seen = NSCache<NSURL, NSImage>()

    var body: some View {
        // A stack, not a Group: the task belongs to it, and does not start again when the picture takes the link's place.
        ZStack(alignment: .topLeading) {
            if let image {
                Image(nsImage: image).resizable().aspectRatio(contentMode: .fit)
            } else {
                Link(address.absoluteString, destination: address)
                    .font(.system(size: 12)).multilineTextAlignment(.leading).lineLimit(6)
                    .help("Open it in your browser")
            }
        }
        .task(id: address) {
            image = Self.seen.object(forKey: address as NSURL)
            if image == nil, let data = await WebPictures.read(address, allows: model.pictureSites), let made = NSImage(data: data), !Task.isCancelled {
                Self.seen.setObject(made, forKey: address as NSURL)
                image = made
            }
            read = image != nil
        }
    }
}

/// A picture from a file, fitted.
struct PictureView: View {
    let url: URL?

    var body: some View {
        if let url, url.isFileURL, let image = NSImage(contentsOf: url) {
            Image(nsImage: image).resizable().aspectRatio(contentMode: .fit)
        } else {
            Text("The picture could not be found.").font(.system(size: 12)).foregroundStyle(Brand.muted)
        }
    }
}

/// Files the reply made or names: badge, name, "new file · 84 lines", Open.
struct ReplyFileRows: View {
    @EnvironmentObject var model: AppModel
    let files: [ReplyFile]

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            ForEach(files, id: \.path) { file in
                HStack(spacing: 10) {
                    Text(file.badge).font(.system(size: 10, weight: .semibold, design: .monospaced)).foregroundStyle(Brand.accent)
                        .padding(.horizontal, 6).frame(height: 18)
                        .background(Brand.accent.opacity(0.1), in: RoundedRectangle(cornerRadius: 4))
                    Text(file.path).font(.system(size: 13, design: .monospaced)).foregroundStyle(Brand.ink).lineLimit(1).truncationMode(.middle)
                    Text(file.detail).font(.system(size: 12)).foregroundStyle(Brand.muted)
                    Spacer(minLength: 8)
                    Button("Open") { open(file) }.buttonStyle(LinkButtonStyle())
                }
                .padding(.horizontal, 12).frame(height: 40)
                .background(Brand.surface, in: RoundedRectangle(cornerRadius: 10))
                .overlay(RoundedRectangle(cornerRadius: 10).stroke(Brand.seam, lineWidth: 1))
            }
        }
    }

    func open(_ file: ReplyFile) {
        if file.badge == "csv" { model.openFile(file.path); return }
        let kind: PreviewItem.Kind = file.isPicture ? .picture : file.badge == "pdf" ? .pdf : .page
        model.openInPreview(PreviewItem(kind: kind, title: file.path, source: file.path, fromConversation: true))
    }
}

// MARK: - Preview

/// One item from the conversation in Preview: a chart (Bars · Line · Table, Copy image, Save…), a table sorted by any
/// column, a diagram, a picture or a PDF.
struct PreviewItemView: View {
    @EnvironmentObject var model: AppModel
    let item: PreviewItem
    @State private var chartKind: String = "chart"
    @State private var sortColumn: Int?
    @State private var ascending = true

    var body: some View {
        switch item.kind {
        case .chart:
            if case .success(let spec) = ChartSpec.parse(item.source) {
                let shown = chartKind == "Bars" ? spec.with(kind: .bar) : chartKind == "Line" ? spec.with(kind: .line) : spec
                VStack(alignment: .leading, spacing: 10) {
                    HStack(spacing: 10) {
                        Text(spec.title.isEmpty ? "Chart" : spec.title).font(.system(size: 14, weight: .semibold)).foregroundStyle(Brand.ink)
                        Spacer()
                        FilterSegments(options: ["Bars", "Line", "Table"], chosen: chartKind == "chart" ? (spec.kind == .line || spec.kind == .area ? "Line" : "Bars") : chartKind, title: { $0 }) { chartKind = $0 }
                        Button("Copy image") { copyImage(ChartDrawing(spec: shown).padding(16), width: 640, height: 300) }.buttonStyle(ShellButtonStyle())
                        Button("Save…") { saveImage(ChartDrawing(spec: shown).padding(16), width: 640, height: 300, name: spec.title, svg: ReplySVG.chart(shown)) }.buttonStyle(ShellButtonStyle())
                    }
                    if chartKind == "Table" {
                        TableGrid(table: spec.table, rows: spec.table.rows)
                    } else {
                        ChartDrawing(spec: shown).frame(minHeight: 280)
                    }
                    Spacer(minLength: 0)
                }
                .padding(16)
            } else { notDrawn("chart") }
        case .table:
            if let table = Tables.find(in: item.source).first {
                ScrollView {
                    TableGrid(table: table, rows: sortColumn.map { table.sorted(by: $0, ascending: ascending) } ?? table.rows) { column in
                        if sortColumn == column { ascending.toggle() } else { sortColumn = column; ascending = true }
                    }
                    .padding(12)
                }
            } else { notDrawn("") }
        case .diagram:
            let diagram = Diagram.parse(item.source)
            if diagram.drawable { ScrollView([.horizontal, .vertical]) { DiagramDrawing(diagram: diagram).padding(16) } } else { notDrawn("mermaid") }
        case .picture:
            Group {
                if let address = WebPictures.address(item.source) { WebPictureView(address: address, read: .constant(false)) } else { PictureView(url: url(item.source)) }
            }
            .padding(12).frame(maxWidth: .infinity, maxHeight: .infinity)
        case .pdf:
            PDFHost(url: url(item.source))
        case .page:
            Text(item.source).font(.system(size: 12)).foregroundStyle(Brand.muted).padding(16)
        }
    }

    /// Its source, as in the reply.
    func notDrawn(_ language: String) -> some View {
        let block = MarkdownBlock(kind: .code, text: item.source, language: language, closed: true)
        return ScrollView { CodeCard(block: block, note: block.undrawn).padding(16) }
    }

    func url(_ source: String) -> URL? {
        if source.hasPrefix("file://") { return URL(string: source) }
        if source.hasPrefix("/") { return URL(fileURLWithPath: source) }
        guard let root = model.session?.workspace else { return nil }
        return URL(fileURLWithPath: root).appendingPathComponent(source)
    }
}

/// A PDF, page by page.
struct PDFHost: NSViewRepresentable {
    let url: URL?
    func makeNSView(context: Context) -> PDFView {
        let view = PDFView()
        view.autoScales = true
        view.displayMode = .singlePageContinuous
        if let url { view.document = PDFDocument(url: url) }
        return view
    }
    func updateNSView(_ view: PDFView, context: Context) {
        if view.document?.documentURL != url, let url { view.document = PDFDocument(url: url) }
    }
}

/// The picker at the top of Preview: "From this conversation" (charts, tables, diagrams, pages, in reply order) then
/// "The project" (its pages).
struct PreviewPicker: View {
    @EnvironmentObject var model: AppModel
    let conversation: [PreviewItem]
    let project: [PreviewItem]
    let current: String

    var body: some View {
        Menu {
            if !conversation.isEmpty {
                Section("From this conversation") {
                    ForEach(conversation) { item in Button(item.title + " · " + item.kindWord) { model.openInPreview(item) } }
                }
            }
            if !project.isEmpty {
                Section("The project") {
                    ForEach(project) { item in Button(item.title + " · page") { model.previewItem = nil; model.openPreview(item.source) } }
                }
            }
        } label: {
            Text(current).font(.system(size: 13, weight: .medium)).lineLimit(1)
        }
        .menuStyle(.borderlessButton)
        .fixedSize()
        .help("Something else from this conversation or the project")
    }
}

/// Preview beside a chat: the item in a sheet, with Done. The sheet resizes from its edges (no largest size) and opens
/// next time at the size it was left at; 720 × 520 at first.
struct PreviewSheet: View {
    @EnvironmentObject var model: AppModel
    @AppStorage("previewSheetWidth") private var savedWidth: Double = 720
    @AppStorage("previewSheetHeight") private var savedHeight: Double = 520
    /// The size it is shown at, saved when it closes rather than on every change of a resize.
    @State private var shown: CGSize = .zero

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(model.previewItem?.title ?? "Preview").font(.system(size: 13, weight: .semibold))
                Spacer()
                Button("Done") { model.previewSheet = false }.keyboardShortcut(.cancelAction)
            }
            .padding(.horizontal, 14).frame(height: 44)
            Divider()
            if let item = model.previewItem { PreviewItemView(item: item) } else { Spacer() }
        }
        .frame(minWidth: 420, idealWidth: max(420, savedWidth), maxWidth: .infinity,
               minHeight: 320, idealHeight: max(320, savedHeight), maxHeight: .infinity)
        .background(Brand.surface)
        .background(GeometryReader { space in
            Color.clear
                .onAppear { shown = space.size }
                .onChange(of: space.size) { _, size in shown = size }
        })
        .onDisappear {
            guard shown.width >= 420, shown.height >= 320 else { return }
            savedWidth = Double(shown.width); savedHeight = Double(shown.height)
        }
    }
}
