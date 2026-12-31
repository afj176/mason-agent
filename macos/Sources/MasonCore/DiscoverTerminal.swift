import Foundation

// Discover in the terminal (docs/design/discover.md, section 11, and model-pages.md, section 6), without a terminal: what
// /discover means, the lines it prints and the words in them. The full-screen browser is in DiscoverBrowser.swift; the CLI reads and writes.

/// Text for a terminal: made safe, measured in columns and cut to them.
public enum DiscoverText {
    /// Someone else's words without anything a terminal would act on.
    public static func plain(_ text: String) -> String {
        var kept = String.UnicodeScalarView()
        for scalar in text.unicodeScalars {
            switch scalar.properties.generalCategory {
            case .control, .format, .lineSeparator, .paragraphSeparator: continue
            default: kept.append(scalar)
            }
        }
        return String(kept)
    }
    static func columns(_ scalar: Unicode.Scalar) -> Int {
        switch scalar.properties.generalCategory {
        case .nonspacingMark, .enclosingMark, .format: return 0
        default: break
        }
        switch scalar.value {
        case 0x1100...0x115F, 0x2E80...0xA4CF, 0xAC00...0xD7A3, 0xF900...0xFAFF, 0xFE30...0xFE6F, 0xFF00...0xFF60, 0xFFE0...0xFFE6, 0x1F300...0x1FAFF, 0x20000...0x3FFFD: return 2
        default: return 1
        }
    }
    /// The text without Mason's own colours.
    static func bare(_ styled: String) -> String {
        styled.unicodeScalars.contains { $0 == "\u{1B}" || $0 == Visible.mark } ? DiscoverRx.replace(styled, "[\u{1B}\(Visible.mark)]\\[[0-9;]*m", "") : styled
    }
    public static func columns(_ styled: String) -> Int { bare(styled).unicodeScalars.reduce(0) { $0 + columns($1) } }
    /// Plain text cut to a width.
    static func cut(_ text: String, _ width: Int) -> String {
        if columns(text) <= width { return text }
        guard width > 0 else { return "" }
        var kept = String.UnicodeScalarView(), used = 0
        for scalar in text.unicodeScalars {
            let next = columns(scalar)
            if used + next > width - 1 { break }
            kept.append(scalar); used += next
        }
        return String(kept) + "…"
    }
    /// Text, styled or not, filled to a width. Text that is too long loses its colour with its end.
    static func fill(_ styled: String, _ width: Int) -> String {
        let text = columns(styled) > width ? cut(bare(styled), width) : styled
        return text + String(repeating: " ", count: max(0, width - columns(text)))
    }
    static func right(_ text: String, _ width: Int) -> String { String(repeating: " ", count: max(0, width - columns(text))) + text }
    static func wrap(_ text: String, _ width: Int) -> [String] {
        let width = max(1, width)
        var lines: [String] = [], line = ""
        for word in text.split(separator: " ") {
            let word = cut(String(word), width)
            if !line.isEmpty, columns(line) + 1 + columns(word) > width { lines.append(line); line = "" }
            line += (line.isEmpty ? "" : " ") + word
        }
        return line.isEmpty ? lines : lines + [line]
    }
    static func lowerFirst(_ text: String) -> String { text.prefix(1).lowercased() + text.dropFirst() }
}

/// The terminal's colours; all empty when it has none.
public struct DiscoverInk {
    public var accent = "", bold = "", dim = "", green = "", red = "", yellow = "", cyan = "", selected = "", reset = ""
    public init() {}
    public func paint(_ style: String, _ text: String) -> String { style.isEmpty || text.isEmpty ? text : style + text + reset }
    func heading(_ text: String) -> String { paint(accent + bold, text) }
    func faint(_ text: String) -> String { paint(dim, text) }
}

/// What was typed after /discover or mason discover.
public enum DiscoverCommand: Equatable {
    case day
    case search(DiscoverAsk)
    /// A number of the last list, or OWNER/NAME.
    case details(String)
    /// The same with every build of it.
    case builds(String)
    case get(String, build: String)

    public static let nothingListed = "List some first with /discover, or search with /discover TEXT."

    public static func parse(_ rest: String) throws -> DiscoverCommand {
        let words = rest.split(whereSeparator: \.isWhitespace).map(String.init)
        guard let first = words.first else { return .day }
        if first.lowercased() == "get", (2...3).contains(words.count), Int(words[1]) != nil || words[1].contains("/") {
            let ask = Discover.parse(words[1])
            return .get(ask.repository.isEmpty ? words[1] : ask.repository, build: words.count > 2 ? words[2] : "")
        }
        if words.count == 2, words[1].lowercased() == "builds", Int(first) != nil || first.contains("/") {
            let ask = Discover.parse(first)
            return .builds(ask.repository.isEmpty ? first : ask.repository)
        }
        if words.count == 1, Int(first) != nil { return .details(first) }
        let ask = Discover.parse(rest)
        return ask.repository.isEmpty ? .search(ask) : .details(ask.repository)
    }
}

/// The lines of Discover in the terminal, made from what was read and how it sits on this Mac.
public final class DiscoverLines {
    public var ink = DiscoverInk()
    public var day: DiscoverDay? { didSet { forget() } }
    public var here = DiscoverHere(memory: MemoryReading(freeBytes: 0, totalBytes: 0, label: MemoryReading.shared)) { didSet { forget() } }
    public var memory = CardMemory(ceiling: 0, physical: 0, others: 0, loaded: [])
    public var graphics = ""
    /// The models of the first list while it is read, and how many there will be.
    public var arriving: (models: [DiscoverModel], total: Int)? { didSet { here.arriving = arriving != nil } }
    /// Turns while something is being read: the full-screen browser moves it.
    var spinner = "⠋"
    /// The settings a loaded file runs with.
    public var running: (String) -> CardSetup? = { _ in nil }
    /// The day's list couldn't be read, and why.
    public var problem = ""
    /// Printed by mason discover for a pipe or a small window: the hints name shell commands.
    public var outside = false
    var now: () -> Date = { Date() }
    private let makers: (String) -> String
    private var fits: [String: DiscoverFit] = [:]

    public init(makers: @escaping (String) -> String) { self.makers = makers }

    /// What a header said, or the files here, changed: how each model sits is worked out again.
    public func forget() { fits = [:] }

    func maker(_ id: String) -> String { DiscoverText.plain(makers(id)) }
    func title(_ id: String) -> String { DiscoverText.plain(Discover.title(id)) }
    func titles(_ ids: [String]) -> [String: String] { Discover.titles(ids).mapValues(DiscoverText.plain) }
    private var codingKey: String { day?.codingKey ?? "" }

    // MARK: how a model sits here

    /// The build that was named, else the one on this Mac, else (or with `best`) the best fit; right now, or with `alone` with
    /// nothing else open.
    public func fit(_ m: DiscoverModel, _ build: HubBuild? = nil, ask: DiscoverAsk = DiscoverAsk(), best: Bool = false, alone: Bool = false) -> DiscoverFit {
        let alone = alone && here.open != nil, under = build == nil ? ask.underGb.map { String($0) } ?? "" : ""
        let key = [best ? "best" : "", m.id, m.build?.id ?? "", m.unread ? "?" : "", build.map { "file " + $0.file } ?? ask.quant, under, alone ? "alone" : ""].joined(separator: "|")
        if let known = fits[key] { return known }
        let fit = (build.map { here.hit(m, build: $0, alone: alone) } ?? here.hit(m, ask: ask, best: best, alone: alone)).fit
        fits[key] = fit
        return fit
    }
    /// The answer with nothing else open, when it is another one than right now.
    func other(_ m: DiscoverModel, _ build: HubBuild? = nil, best: Bool = false) -> DiscoverFit? {
        here.open == nil ? nil : DiscoverHere.other(fit(m, build, best: best), fit(m, build, best: best, alone: true))
    }
    /// With nothing else open some model of the day's list has another answer.
    var dayDiffers: Bool { here.open != nil && day?.models.contains { other($0) != nil } == true }
    /// "9 of today’s 24 models fit right now, 17 with nothing else open."; empty while it is worked out, or when it is the same number.
    var countLine: String {
        guard here.open != nil, let day else { return "" }
        let now = day.models.map { fit($0) }
        if now.contains(where: \.checking) { return "" }
        return Discover.fittingLine(now, day.models.map { fit($0, alone: true) })
    }
    /// What other apps hold and what would fit without them, where that is another answer. For the best fit another build may be it.
    func aloneLines(_ m: DiscoverModel, _ fit: DiscoverFit) -> [String] {
        guard let build = fit.build, here.open != nil else { return [] }
        let isBest = self.fit(m, best: true).build?.file == build.file
        guard let open = isBest ? other(m, best: true) : other(m, build) else { return [] }
        let named = open.build.flatMap { $0.file == build.file ? nil : Discover.buildName($0) + ", " } ?? ""
        return [memory.appsLine, DiscoverWords.withAlone + ": " + DiscoverText.plain(named) + DiscoverText.lowerFirst(open.word.text)]
    }
    /// "best fit", or "best fit now" when it is another one with nothing else open; empty for a build that isn't.
    func bestWord(_ m: DiscoverModel, _ fit: DiscoverFit) -> String {
        guard fit.wholly, self.fit(m, best: true).build?.file == fit.build?.file else { return "" }
        if let open = other(m, best: true), open.build?.file != fit.build?.file { return DiscoverText.lowerFirst(Discover.bestNow) }
        return DiscoverText.lowerFirst(Discover.bestFit)
    }
    func hit(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverHit { DiscoverHit(m, fit(m, ask: ask)) }
    func dayHits() -> [DiscoverHit] { day?.models.map { hit($0) } ?? [] }
    public func hits(_ search: DiscoverSearch) -> DiscoverFound { search.hits(day, judge: { self.hit($0, ask: $1) }, now: now()) }
    /// The builds to choose from, those here among them.
    public func builds(_ m: DiscoverModel, marked: HubBuild? = nil, all: Bool = false, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverBuilds {
        DiscoverBuilds(here.withFiles(m), chosen: marked, all: all, open: here.open != nil) { build, alone in self.fit(m, build, ask: ask, best: build == nil, alone: alone) }
    }
    /// The build someone named: its quant, its place among the builds ("smallest"), or a part of its file's name.
    public func build(_ m: DiscoverModel, named name: String) -> HubBuild? {
        let builds = Discover.runnable(m.build)
        func same(_ a: String) -> Bool { a.caseInsensitiveCompare(name) == .orderedSame }
        return builds.first { same(Discover.buildName($0)) } ?? self.builds(m).rows.first { same($0.step.label) }?.step.build ?? builds.first { $0.file.range(of: name, options: .caseInsensitive) != nil }
    }
    public func noBuild(_ m: DiscoverModel, named name: String) -> String {
        ink.paint(ink.yellow, "\(title(m.id)) has no build called \(DiscoverText.plain(name)). ")
            + ink.faint("It has " + Discover.distinct(Discover.runnable(m.build).map { DiscoverText.plain(Discover.buildName($0)) }) { $0 }.prefix(12).joined(separator: ", "))
    }
    /// Why a build can't be downloaded, or that it is here; nil when it can.
    public func refused(_ m: DiscoverModel, _ build: HubBuild?) -> (text: String, good: Bool)? {
        let name = title(m.id), fit = self.fit(m, build)
        if let file = build.map({ here.file($0) }) ?? here.file(m) { return ("\(name) is on this computer. /models start \(DiscoverText.plain(file.name)) loads it.", true) }
        if m.unread { return ("\(DiscoverWords.unreadTitle) of \(name). \(DiscoverWords.silent)", false) }
        guard let repository = m.build, fit.build != nil else { return ("Nobody has made a build of \(name) that Mason can run yet.", false) }
        if fit.place == .needsAccess { return ("\(name) needs access. Accept its terms at https://huggingface.co/\(DiscoverText.plain(repository.id)) first.", false) }
        return nil
    }

    private func card(_ m: DiscoverModel, _ fit: DiscoverFit) -> ModelCard? {
        guard let build = fit.build, fit.place != .needsAccess else { return nil }
        let file = here.file(build), setup = file.flatMap { running($0.path) }, own = file.flatMap { here.own?($0) }
        // A file that is here is judged from itself, as its own card does.
        guard let profile = own?.profile ?? here.known?(m, build) else { return nil }
        return ModelCard(name: title(m.id), path: file?.path ?? build.file, setup: setup ?? CardSetup.placed(profile, memory: own?.memory ?? here.memory, record: own?.record), running: setup,
                         inUse: here.inUse.map { (name: ($0 as NSString).lastPathComponent, path: $0) }, memory: memory, profile: profile, record: own?.record, graphics: graphics, repository: file == nil ? m.build?.id : nil)
    }

    // MARK: words and lines

    func tone(_ tone: CardTone) -> String {
        switch tone {
        case .good: return ink.green
        case .caution: return ink.yellow
        case .bad: return ink.red
        case .plain: return ink.dim
        }
    }
    /// A model's fit in the width of a list: "256K", "in use", "too big".
    func fitWord(_ fit: DiscoverFit) -> String {
        ink.paint(tone(fit.tone), fit.here == DiscoverFit.inUse ? "in use" : !fit.here.isEmpty ? "downloaded" : shortWord(fit))
    }
    private func shortWord(_ fit: DiscoverFit) -> String {
        if fit.checking { return "checking…" }
        switch fit.place {
        case .graphics: return ContextSizes.label(fit.room ?? 0)
        case .tooBig: return "too big"
        case .needsAccess: return "needs access"
        case .needsEngine: return "needs update"
        case .noBuild: return "no build yet"
        case .unread: return "couldn’t read"
        }
    }
    func size(_ fit: DiscoverFit) -> String { fit.build == nil ? "" : ModelsWords.gb(fit.bytes) }
    func about(_ m: DiscoverModel, licence: Bool = false) -> String { DiscoverText.plain(DiscoverWords.about(m, maker: maker(m.maker), now: now(), licence: licence)) }
    func asked(_ ask: DiscoverAsk) -> String {
        var parts = ask.name.isEmpty ? [] : ["“" + DiscoverText.plain(ask.name) + "”"]
        if !ask.repository.isEmpty { parts.append(DiscoverText.plain(ask.repository)) }
        for chip in Discover.chips(ask, makerName: maker(ask.maker)) { parts.append(parts.isEmpty || chip.label == ask.quant ? chip.label : DiscoverText.lowerFirst(chip.label)) }
        return DiscoverText.plain(parts.joined(separator: ", "))
    }
    /// The command that tries again, as it is typed here or in a shell.
    public func againLine(_ what: String) -> String { ink.paint(ink.accent, (outside ? "mason discover " : "/discover ") + DiscoverText.plain(what)) + ink.faint(" tries again") }
    /// "Apple M4 Max, 64 GB shared memory", or "Apple M4 Max, 21.4 of 64 GB free" where other apps change what fits.
    var mac: String {
        if dayDiffers { return DiscoverText.plain(memory.freeLine(graphics, stopping: [here.inUse].compactMap { $0 })) }
        let said = DiscoverWords.graphics(graphics, memory)
        return DiscoverText.plain(said.isEmpty && memory.physical > 0 ? "\(Int((Double(memory.physical) / ModelMemory.gib).rounded())) GB of memory" : said)
    }
    func bar(_ width: Int, _ parts: [(share: Double, ink: String)]) -> String {
        var bar = "", sum = 0.0, at = 0
        for part in parts {
            sum += part.share
            let to = min(width, max(at, Int(bounded: (sum * Double(width)).rounded())))
            bar += ink.paint(part.ink, String(repeating: "━", count: to - at))
            at = to
        }
        return bar + ink.faint(String(repeating: "─", count: width - at))
    }
    /// "━━━━━━━━──  83%, 0.1 of 0.1 GB · 38 MB/s".
    public func progress(_ download: DiscoverDownload, _ width: Int) -> String {
        bar(width, [(download.fraction, ink.accent)]) + "  " + ink.faint("\(Int(bounded: download.fraction * 100))%, " + download.line)
    }

    /// How a model sits here with the numbers and words of the model card; with `says` also that it is on this computer; and
    /// that its other builds couldn't be read. `again` is the line that says how to try again.
    func fitLines(_ m: DiscoverModel, _ fit: DiscoverFit, _ width: Int, says here: Bool, alone: Bool, again: String) -> [String] {
        var lines = fitLines(m, fit, width, alone: alone, again: again)
        let unread = m.unread && fit.build != nil
        // Without a header the first line says it already.
        if here || unread, !fit.here.isEmpty, !DiscoverText.bare(lines[0]).hasPrefix(fit.here) { lines.append(ink.paint(ink.green, fit.here)) }
        guard unread else { return lines }
        return lines + [""] + DiscoverText.wrap(DiscoverWords.othersUnread + " " + DiscoverWords.silent, width).map { ink.paint(ink.yellow, $0) } + [again]
    }
    /// `alone` says what would fit with nothing else open too; not where a column does.
    private func fitLines(_ m: DiscoverModel, _ fit: DiscoverFit, _ width: Int, alone: Bool, again: String) -> [String] {
        let best = bestWord(m, fit), mark = best.isEmpty ? "" : "   " + ink.paint(ink.green, best)
        func say(_ text: String, _ tone: CardTone) -> [String] { DiscoverText.wrap(DiscoverText.plain(text), width).map { ink.paint(tone == .good ? ink.dim : self.tone(tone), $0) } }
        if fit.place == .unread {
            let couldnt = DiscoverWords.unreadTitle + "."
            return (width > 62 ? [ink.paint(ink.yellow, couldnt) + " " + ink.faint(DiscoverWords.silent)] : say(couldnt, .caution) + say(DiscoverWords.silent, .plain)) + [again]
        }
        if fit.checking { return [ink.faint(spinner + " " + DiscoverWords.checking)] }
        let block = DiscoverFitBlock(m, fit: fit, best: self.fit(m, best: true), card: card(m, fit))
        let other = alone ? aloneLines(m, fit).flatMap { say($0, .plain) } : []
        guard fit.build != nil else { return [ink.paint(ink.bold, block.headline)] + say(block.note, .plain) }
        var lines = fit.place == .needsEngine ? say("Your llama.cpp doesn’t know this model yet. /models runtime updates it.", .caution) : []
        lines.append(ink.paint(ink.bold, block.headline) + (block.tooBig ? block.card == nil ? "" : "   " + ink.paint(ink.red, "too big") : mark))
        guard let card = block.card else { return lines + say(block.note, .plain) + other }
        if block.tooBig { return lines + block.lines.flatMap { say($0.text, .caution) } + other }
        let total = Double(max(1, card.barTotal)), parts = card.bar
        lines.append(bar(min(40, width), (parts.filter { $0.kind == .others || $0.kind == .loaded } + parts.filter { $0.kind == .model || $0.kind == .context })
            .map { (Double($0.bytes) / total, $0.kind == .model ? ink.accent : $0.kind == .context ? ink.cyan : ink.dim) }))
        // Placement and memory; the coding line is for the model that is loaded, unless the model was squeezed too far.
        return lines + block.lines.suffix(block.squeezed ? 3 : 2).flatMap { say($0.text, $0.tone) } + other
    }
    func abilities(_ m: DiscoverModel) -> [String] { Discover.canDo(m).map { ink.paint(ink.green, "✓") + " " + DiscoverText.lowerFirst($0) } }

    /// The builds to choose from as lines, smallest first: name, size, what fits and a tag. With `two` there is a column for
    /// right now and one for nothing else open, where some row differs and there is room for both.
    struct Table {
        var two = false
        var heads = ""
        var rows: [DiscoverBuilds.Row] = []
        var lines: [String] = []
        var printed: [String] { heads.isEmpty ? lines : [heads] + lines }
    }
    private struct Cell {
        var name: String, size: String, tag: String
        var now: DiscoverFit, open: DiscoverFit
        var marked: Bool
    }
    func table(_ m: DiscoverModel, marked: HubBuild?, all: Bool, width: Int, ask: DiscoverAsk = DiscoverAsk()) -> Table { table(builds(m, marked: marked, all: all, ask: ask), width: width) }
    func table(_ list: DiscoverBuilds, width: Int) -> Table {
        guard !list.rows.isEmpty else { return Table() }
        let nowHead = "right now", openHead = "nothing else open"
        let cells = list.rows.map { row -> Cell in
            let label = row.step.label, chosen = label.hasPrefix("Best") || label.hasPrefix("Closest")
            let style = label == Discover.bestAlone ? ink.accent : chosen ? ink.bold : ink.dim
            let tags = [ink.paint(style, DiscoverText.lowerFirst(label)), ink.paint(ink.green, DiscoverText.lowerFirst(row.fit.here))].filter { !$0.isEmpty }
            return Cell(name: DiscoverText.cut(DiscoverText.plain(row.name), 16), size: row.size, tag: tags.joined(separator: ink.faint(", ")), now: row.fit, open: row.open ?? row.fit, marked: row.chosen)
        }
        func word(_ fit: DiscoverFit, _ tight: Bool) -> String { tight || fit.place == .needsEngine ? shortWord(fit) : DiscoverText.lowerFirst(fit.word.text) }
        func widest(_ of: (Cell) -> String) -> Int { cells.map { DiscoverText.columns(of($0)) }.max() ?? 0 }
        let name = widest(\.name), size = widest(\.size), tags = widest(\.tag)
        func first(_ two: Bool, _ tight: Bool) -> Int { max(two ? nowHead.count : 0, widest { word($0.now, tight) }) }
        func second(_ tight: Bool) -> Int { max(openHead.count, widest { word($0.open, tight) }) }
        func whole(_ two: Bool, _ tight: Bool) -> Int { 2 + name + size + (tight ? 4 : 7) + first(two, tight) + (two ? 2 + second(tight) : 0) + tags }
        // Two columns only where they have the room; else the line under the fit says it.
        let two = list.two && whole(true, true) <= width, tight = whole(two, false) > width
        let gap = tight ? " " : "  ", wideGap = tight ? " " : "   ", left = first(two, tight), right = second(tight)
        func style(_ fit: DiscoverFit, now: Bool) -> String {
            if fit.checking { return ink.dim }
            switch fit.place {
            case .graphics: return now ? ink.green : ""
            case .tooBig: return ink.red
            case .needsAccess, .needsEngine: return ink.yellow
            case .noBuild, .unread: return ink.dim
            }
        }
        func line(_ cell: Cell) -> String {
            var text = cell.marked ? ink.paint(ink.accent, "› ") : "  "
            text += DiscoverText.fill(ink.paint(cell.marked ? ink.bold : "", cell.name), name) + gap
            text += DiscoverText.right(cell.size, size) + wideGap
            text += DiscoverText.fill(ink.paint(style(cell.now, now: true), word(cell.now, tight)), left) + "  "
            if two { text += DiscoverText.fill(ink.paint(style(cell.open, now: false), word(cell.open, tight)), right) + "  " }
            text += cell.tag
            if DiscoverText.columns(text) > width { text = DiscoverText.fill(text, width) }
            while text.hasSuffix(" ") { text.removeLast() }
            return text
        }
        let heads = String(repeating: " ", count: 2 + name + size) + gap + wideGap + ink.faint(DiscoverText.fill(nowHead, left) + "  " + openHead)
        return Table(two: two, heads: two ? heads : "", rows: list.rows, lines: cells.map(line))
    }
    func scores(_ m: DiscoverModel) -> [String] {
        let scores = Discover.shown(m, coding: codingKey)
        return scores.map { DiscoverText.fill(DiscoverText.cut(DiscoverText.plain(Discover.scoreName($0, day)), 26), 28) + ink.paint(ink.bold, Discover.scoreText($0.value)) }
            + [ink.faint(DiscoverText.plain(Discover.reportedBy(scores, maker: maker(m.maker))))]
    }
    /// "234 builds, 103 fine-tunes, 16 add-ons".
    func made(_ m: DiscoverModel) -> String {
        [(m.builds, "build"), (m.fineTunes, "fine-tune"), (m.addOns, "add-on"), (m.speedHelpers, "speed helper")].filter { $0.0 > 0 }
            .map { ModelMemory.grouped($0.0) + " " + $0.1 + ($0.0 == 1 ? "" : "s") }.joined(separator: ", ")
    }

    struct Row { var hit: DiscoverHit; var size: String; var word: String }
    /// The day's sections with what each says beside a model's name.
    func sections(_ all: [DiscoverHit], _ day: DiscoverDay) -> [(title: String, rows: [Row])] {
        func sized(_ hit: DiscoverHit) -> Row { Row(hit: hit, size: size(hit.fit), word: fitWord(hit.fit)) }
        let coding = Discover.bestAtCoding(all, day.codingKey).compactMap { hit in
            Discover.score(hit.model, day.codingKey).map { Row(hit: hit, size: Discover.scoreText($0.value), word: ink.faint(DiscoverText.plain(Discover.scoreName($0, day)))) }
        }
        return [(DiscoverWords.trending, Discover.trending(all, most: 5).map(sized)), ("Best at coding that fits", coding), (DiscoverWords.small, Discover.small(all).map(sized))].filter { !$0.1.isEmpty }
    }

    // MARK: what /discover prints

    public typealias Printed = (lines: [String], listed: [DiscoverModel])

    public func printDay(width: Int) -> Printed {
        guard let day else { return (["", "  " + ink.paint(ink.yellow, problem.isEmpty ? "There is no list yet." : problem), ink.faint("  Discover reads what is new from Hugging Face. Your own models still work: /models")], []) }
        let all = dayHits(), titles = self.titles(all.map(\.id)), name = min(34, max(20, width - 40)), count = countLine
        var listed: [DiscoverModel] = [], lines = ["", "  " + ink.paint(ink.bold, "Discover") + "   " + ink.faint(mac)]
        if !problem.isEmpty { lines.append("  " + ink.paint(ink.yellow, DiscoverWords.from(day.at, why: problem))) }
        for section in sections(all, day) {
            lines += ["", "      " + ink.heading(section.title)]
            for row in section.rows {
                let at = listed.firstIndex { $0.id == row.hit.id } ?? listed.count
                if at == listed.count { listed.append(row.hit.model) }
                lines.append("  " + ink.paint(ink.accent, DiscoverText.right(String(at + 1), 2)) + "  " + DiscoverText.fill(DiscoverText.cut(titles[row.hit.id] ?? row.hit.id, name), name) + "  "
                    + ink.faint(DiscoverText.right(row.size, 8)) + "  " + row.word)
            }
        }
        if !count.isEmpty { lines += ["", "  " + ink.faint(memory.appsLine), "  " + ink.faint(count)] }
        return (lines + hints(listed, "/discover reads images under 20 GB", "search in plain words"), listed)
    }

    private func hints(_ listed: [DiscoverModel], _ example: String, _ what: String = "") -> [String] {
        guard let first = listed.first else { return [] }
        if outside { return ["", "  " + ink.paint(ink.accent, "mason discover " + DiscoverText.plain(first.id)) + ink.faint(" details")] }
        return ["", "  " + ink.paint(ink.accent, "/discover 1") + ink.faint(" details   ") + ink.paint(ink.accent, "/discover get 1") + ink.faint(" download   ") + ink.paint(ink.accent, example) + (what.isEmpty ? "" : ink.faint(" " + what))]
    }

    /// The filters a search was read as; nothing where the words are only a name.
    public func searchHead(_ ask: DiscoverAsk) -> [String] {
        [""] + (Discover.chips(ask, makerName: maker(ask.maker)).isEmpty ? [] : ["  " + ink.faint(asked(ask)), ""])
    }
    /// What matches on the day's list, which is there at once.
    public func searchToday(_ hits: DiscoverFound, listed: inout [DiscoverModel], width: Int) -> [String] {
        hits.today.isEmpty ? [] : searchPart(DiscoverWords.today, hits.today, most: 10, listed: &listed, width: width)
    }
    /// What Hugging Face has besides, or why there is none; it comes under what is on the day's list.
    public func searchRest(_ search: DiscoverSearch, _ hits: DiscoverFound, typed: String, listed: inout [DiscoverModel], width: Int) -> [String] {
        guard search.problem.isEmpty else {
            let said = hits.today.isEmpty ? DiscoverWords.noFurther : DiscoverWords.moreThanToday
            return (listed.isEmpty ? [] : [""]) + ["  " + ink.paint(ink.yellow, search.problem) + ink.faint(" " + said), "  " + againLine(typed)]
        }
        var lines = hits.more.isEmpty ? [] : searchPart(DiscoverWords.more, hits.more, most: 10, listed: &listed, width: width)
        if !hits.close.isEmpty {
            if listed.isEmpty { lines.append(ink.faint("  " + DiscoverWords.onlyClose)) }
            lines += searchPart(DiscoverWords.close, hits.close, most: 4, listed: &listed, width: width)
        } else if hits.isEmpty {
            let named = !search.ask.name.isEmpty
            lines.append("  " + ink.paint(ink.bold, DiscoverText.plain(DiscoverWords.nothing(search.ask).title) + "."))
            return lines + [ink.faint("  " + (named ? DiscoverWords.searchedAll : DiscoverWords.lookedAtTrending))]
        }
        return lines + hints(listed, "/discover")
    }
    /// The rows go on with the numbers of `listed`.
    private func searchPart(_ title: String, _ hits: [DiscoverHit], most: Int, listed: inout [DiscoverModel], width: Int) -> [String] {
        let titles = self.titles(hits.map(\.id)), name = min(34, max(20, width - 48))
        var lines = (listed.isEmpty ? [] : [""]) + ["  " + ink.paint(ink.bold, title)]
        for hit in hits.prefix(most) {
            listed.append(hit.model)
            let number = ink.paint(ink.accent, DiscoverText.right(String(listed.count), 2))
            let named = DiscoverText.fill(ink.paint(ink.bold, DiscoverText.cut(titles[hit.id] ?? hit.id, name)), name)
            var says = ink.faint(DiscoverText.cut(DiscoverText.plain(hit.miss), max(10, width - name - 8)))
            if hit.miss.isEmpty {
                let fits = ink.paint(tone(hit.fit.tone), DiscoverText.lowerFirst(hit.fit.text))
                says = DiscoverText.right(size(hit.fit), 8) + "  " + fits
            }
            lines.append("  \(number)  \(named)  \(says)")
        }
        if hits.count > most { lines.append(ink.faint("      \(hits.count - most) more match. Add a word to narrow them.")) }
        return lines
    }
    /// A whole search in one go. `typed` is what was typed after /discover, for the line that tries again.
    public func printSearch(_ search: DiscoverSearch, typed: String = "", width: Int) -> Printed {
        let hits = self.hits(search)
        var listed: [DiscoverModel] = [], lines = searchHead(search.ask)
        lines += searchToday(hits, listed: &listed, width: width)
        lines += searchRest(search, hits, typed: typed, listed: &listed, width: width)
        return (lines, listed)
    }

    /// `listed` is the last list, so the hints can name the model's number. With `every` only its builds, all of them.
    public func printDetails(_ m: DiscoverModel, listed: [DiscoverModel], every: Bool = false, width: Int) -> [String] {
        let wide = min(92, width - 4), fit = self.fit(m), command = outside ? "mason discover " : "/discover "
        let which = outside ? DiscoverText.plain(m.id) : listed.firstIndex { $0.id == m.id }.map { String($0 + 1) } ?? DiscoverText.plain(m.id)
        let list = builds(m, marked: fit.build, all: every), table = self.table(list, width: wide)
        var lines = ["", "  " + ink.paint(ink.bold, title(m.id)) + "   " + ink.faint(about(m, licence: true))]
        func part(_ heading: String?, _ more: [String]) { lines.append(""); if let heading { lines.append("  " + ink.heading(heading)) }; lines += more.map { "  " + $0 } }
        if !every {
            if !m.words.isEmpty { part(nil, DiscoverText.wrap(DiscoverText.plain(m.words), wide)) }
            let can = abilities(m)
            if !can.isEmpty { part(nil, [can.joined(separator: "  ")]) }
        }
        if !every || list.count == 0 { part(nil, fitLines(m, fit, wide, says: true, alone: !table.two, again: againLine(which))) }
        if !table.rows.isEmpty {
            part(table.two ? nil : "Builds", table.printed)
            lines += from(m, list, fit, command + which, width)
            if table.two { part(nil, [ink.faint(memory.appsLine)]) }
        }
        if !every { lines += rest(m, fit) }
        return lines + gets(list, fit, command + "get " + which, width)
    }
    /// "16 in all, from Unsloth. /discover 2 builds lists every one.", or how Mason knows once they are all listed.
    private func from(_ m: DiscoverModel, _ list: DiscoverBuilds, _ fit: DiscoverFit, _ command: String, _ width: Int) -> [String] {
        let maker = self.maker(m.buildMaker)
        guard list.rows.count < list.count else {
            let known = (fit.build ?? list.rows.first?.step.build).flatMap { here.known?(m, $0) }
            return maker.isEmpty ? [] : ["    " + ink.faint(Discover.howKnown(maker, known, reading: false))]
        }
        let many = "    " + ink.faint("\(list.count) in all" + (maker.isEmpty ? ". " : ", from \(maker). "))
        let every = ink.paint(ink.accent, command + " builds") + ink.faint(" lists every one.")
        return DiscoverText.columns(many + every) < width ? [many + every] : [many, "    " + every]
    }
    private func rest(_ m: DiscoverModel, _ fit: DiscoverFit) -> [String] {
        var lines: [String] = []
        func part(_ heading: String?, _ more: [String]) { lines.append(""); if let heading { lines.append("  " + ink.heading(heading)) }; lines += more.map { "  " + $0 } }
        part("How it scores", scores(m))
        let made = self.made(m)
        if !made.isEmpty { part("Made from it", [made]) }
        if let day {
            let alike = Discover.alike(DiscoverHit(m, fit), dayHits(), day)
            if !alike.isEmpty { part("If you like this", alike.map { DiscoverText.fill(DiscoverText.cut(title($0.hit.id), 28), 30) + ink.faint(DiscoverText.plain($0.differs)) }) }
        }
        part(nil, [ink.faint("https://huggingface.co/" + DiscoverText.plain(m.id))])
        return lines
    }
    /// One way to get what is marked, and one to get another: the choice stays open also when a build is here.
    private func gets(_ list: DiscoverBuilds, _ fit: DiscoverFit, _ get: String, _ width: Int) -> [String] {
        guard let shown = fit.build, fit.place != .needsAccess else { return [] }
        var hints: [String] = []
        if fit.here.isEmpty { hints.append(ink.paint(ink.accent, get) + ink.faint(fit.wholly ? " gets the best fit" : " gets the closest fit")) }
        else if fit.here != DiscoverFit.inUse, !outside, let file = here.file(shown) { hints.append(ink.paint(ink.accent, "/models start " + DiscoverText.plain(file.name)) + ink.faint(" loads it")) }
        let at = list.rows.firstIndex { $0.step.build.file == shown.file } ?? 0
        let before = Array(list.rows.prefix(at).reversed()), order = Array(list.rows.dropFirst(at + 1)) + before
        if let another = order.first(where: { $0.fit.here.isEmpty }) {
            hints.append(ink.paint(ink.accent, get + " " + DiscoverText.plain(another.name).lowercased()) + ink.faint(" gets another"))
        }
        if hints.isEmpty { return [] }
        let row = hints.joined(separator: "   ")
        return [""] + (DiscoverText.columns(row) <= width - 4 ? ["  " + row] : hints.map { "  " + $0 })
    }

    /// /models builds: every build of a file's model, with what fits. `family` is the model on Hugging Face it belongs to, nil when
    /// it isn't known; `problem` says why its builds couldn't be read, and `again` how to try again.
    public func printBuilds(_ file: LocalModel, name: String, family: DiscoverModel?, files: [LocalModel], problem: String, again: String, width: Int) -> [String] {
        let m = Discover.withFiles(family ?? DiscoverModel(name), files), all = Discover.runnable(m.build), mine = all.first { here.file($0)?.path == file.path }
        let list = builds(m, marked: mine, all: true), table = self.table(list, width: width - 4), owned = all.filter { here.file($0) != nil }.count
        let says = ModelCard.buildsHere(owned, family == nil ? nil : all.count)
        let head = "  " + ink.paint(ink.bold, DiscoverText.plain(name))
        var lines = ["", says.isEmpty ? head : head + "   " + ink.faint(says), ""]
        lines += table.printed.map { "  " + $0 }
        if let family, let shown = mine ?? all.first { lines.append("    " + ink.faint(Discover.howKnown(maker(family.buildMaker), here.known?(family, shown), reading: false))) }
        if table.two { lines += ["", "  " + ink.faint(memory.appsLine)] }
        if !problem.isEmpty {
            lines += ["", "  " + ink.paint(ink.yellow, DiscoverWords.othersUnread) + " " + ink.faint(DiscoverText.plain(problem))]
            if !again.isEmpty { lines.append("  " + ink.paint(ink.accent, again) + ink.faint(" tries again")) }
        }
        var hints: [String] = []
        if let other = files.first(where: { $0.path != here.inUse && $0.startable && $0.cannotRun == nil }) {
            let build = Discover.buildName(other)
            hints.append(ink.paint(ink.accent, "/models start " + DiscoverText.plain(other.name)) + ink.faint((here.inUse == nil ? " loads " : " switches to ") + DiscoverText.plain(build)))
        }
        if let repository = family?.build, !repository.id.isEmpty {
            let best = list.rows.first { [Discover.bestFit, Discover.bestNow].contains($0.step.label) && $0.fit.here.isEmpty }
            if let next = best ?? list.rows.first(where: { $0.fit.here.isEmpty }) {
                let get = "/discover get " + DiscoverText.plain(repository.id) + " " + DiscoverText.plain(next.name).lowercased()
                hints.append(ink.paint(ink.accent, get) + ink.faint(best == nil ? " gets another" : " gets the best fit"))
            }
        }
        return lines + (hints.isEmpty ? [] : [""] + hints.map { "  " + $0 })
    }
}

/// How far a download is.
public struct DiscoverDownload: Equatable {
    public var name: String
    public var received: Int64
    public var total: Int64
    public var bytesPerSecond: Double?
    /// Why nothing arrives right now.
    public var note: String?
    public init(name: String, received: Int64, total: Int64, bytesPerSecond: Double? = nil, note: String? = nil) { self.name = name; self.received = received; self.total = total; self.bytesPerSecond = bytesPerSecond; self.note = note }
    public var fraction: Double { total > 0 ? min(1, max(0, Double(received) / Double(total))) : 0 }
    /// "0.1 of 0.1 GB · 38 MB/s", or why nothing arrives: "Connection lost. Trying again in 8 seconds."
    public var line: String { note ?? ModelsWords.downloadLine(done: received, total: total, bytesPerSecond: bytesPerSecond) }
}
