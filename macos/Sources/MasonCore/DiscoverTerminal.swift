import Foundation

// Discover in the terminal (docs/design/discover.md, section 11), without a terminal: what /discover means, the lines it
// prints and the words in them. The full-screen browser is in DiscoverBrowser.swift; the CLI reads and writes.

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
    static func bare(_ styled: String) -> String { styled.contains("\u{1B}") ? DiscoverRx.replace(styled, "\u{1B}\\[[0-9;]*m", "") : styled }
    static func columns(_ styled: String) -> Int { bare(styled).unicodeScalars.reduce(0) { $0 + columns($1) } }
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
    case get(String, build: String)
    case compare([String])

    public static let compareUse = "Use /discover compare NUMBER NUMBER, with up to three.", compareSame = "Name two different models to compare."
    public static let nothingListed = "List some first with /discover, or search with /discover TEXT."

    public static func parse(_ rest: String) throws -> DiscoverCommand {
        let words = rest.split(whereSeparator: \.isWhitespace).map(String.init)
        guard let first = words.first else { return .day }
        if first.lowercased() == "get", (2...3).contains(words.count), Int(words[1]) != nil || words[1].contains("/") {
            let ask = Discover.parse(words[1])
            return .get(ask.repository.isEmpty ? words[1] : ask.repository, build: words.count > 2 ? words[2] : "")
        }
        if first.lowercased() == "compare" {
            guard (3...4).contains(words.count) else { throw MasonError(compareUse) }
            return .compare(Array(words.dropFirst()))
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
    public var records: [String: ModelRecord] = [:]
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

    /// The build that was named, else the one on this Mac, else (or with `best`) the best fit.
    public func fit(_ m: DiscoverModel, _ build: HubBuild? = nil, ask: DiscoverAsk = DiscoverAsk(), best: Bool = false) -> DiscoverFit {
        let key = [best ? "best" : "", m.id, m.build?.id ?? "", build.map { "file " + $0.file } ?? ask.quant, build == nil ? ask.underGb.map { String($0) } ?? "" : ""].joined(separator: "|")
        if let known = fits[key] { return known }
        let fit = (build.map { here.hit(m, build: $0) } ?? here.hit(m, ask: ask, best: best)).fit
        fits[key] = fit
        return fit
    }
    func hit(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> DiscoverHit { DiscoverHit(m, fit(m, ask: ask)) }
    func dayHits() -> [DiscoverHit] { day?.models.map { hit($0) } ?? [] }
    func hits(_ search: DiscoverSearch) -> (matches: [DiscoverHit], close: [DiscoverHit]) { search.hits(day, judge: { self.hit($0, ask: $1) }, now: now()) }
    func ladder(_ m: DiscoverModel, ask: DiscoverAsk = DiscoverAsk()) -> [Discover.Step] {
        let fit = self.fit(m, ask: ask, best: true)
        guard let best = fit.build else { return [] }
        var steps = Discover.ladder(Discover.runnable(m.build), best: best, fits: fit.wholly)
        // The build that is on this computer is always among those shown.
        let own = self.fit(m)
        if !own.here.isEmpty, let mine = own.build, !steps.contains(where: { $0.build.file == mine.file }) {
            steps.append(Discover.Step(label: DiscoverWords.yourChoice, build: mine))
            steps.sort { ($0.build.bytes, $0.build.file) < ($1.build.bytes, $1.build.file) }
        }
        return steps
    }
    /// The build someone named: its quant, its place among the builds ("smallest"), or a part of its file's name.
    public func build(_ m: DiscoverModel, named name: String) -> HubBuild? {
        let builds = Discover.runnable(m.build)
        func same(_ a: String) -> Bool { a.caseInsensitiveCompare(name) == .orderedSame }
        return builds.first { same(Discover.buildName($0)) } ?? ladder(m).first { same($0.label) }?.build ?? builds.first { $0.file.range(of: name, options: .caseInsensitive) != nil }
    }
    public func noBuild(_ m: DiscoverModel, named name: String) -> String {
        ink.paint(ink.yellow, "\(title(m.id)) has no build called \(DiscoverText.plain(name)). ")
            + ink.faint("It has " + Discover.distinct(Discover.runnable(m.build).map { DiscoverText.plain(Discover.buildName($0)) }) { $0 }.prefix(12).joined(separator: ", "))
    }
    /// Why a build can't be downloaded, or that it is here; nil when it can.
    public func refused(_ m: DiscoverModel, _ build: HubBuild?) -> (text: String, good: Bool)? {
        let name = title(m.id), fit = self.fit(m, build)
        if let file = build.map({ here.file($0) }) ?? here.file(m) { return ("\(name) is on this computer. /models start \(DiscoverText.plain(file.name)) loads it.", true) }
        guard let repository = m.build, fit.build != nil else { return ("Nobody has made a build of \(name) that Mason can run yet.", false) }
        if fit.place == .needsAccess { return ("\(name) needs access. Accept its terms at https://huggingface.co/\(DiscoverText.plain(repository.id)) first.", false) }
        return nil
    }

    private func card(_ m: DiscoverModel, _ fit: DiscoverFit) -> ModelCard? {
        guard let build = fit.build, fit.place != .needsAccess, let profile = here.known?(m, build) else { return nil }
        let file = here.file(build), setup = file.flatMap { running($0.path) }
        return ModelCard(name: title(m.id), path: file?.path ?? build.file, setup: setup ?? CardSetup.placed(profile, memory: here.memory), running: setup,
                         inUse: here.inUse.map { (name: ($0 as NSString).lastPathComponent, path: $0) }, memory: memory, profile: profile, graphics: graphics, repository: file == nil ? m.build?.id : nil)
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
        let word: String
        if !fit.here.isEmpty { word = fit.here == DiscoverFit.inUse ? "in use" : "downloaded" }
        else {
            switch fit.place {
            case .graphics: word = ContextSizes.label(fit.room ?? 0)
            case .tooBig: word = "too big"
            case .needsAccess: word = "needs access"
            case .needsEngine: word = "needs update"
            case .noBuild: word = "no build yet"
            }
        }
        return ink.paint(tone(fit.tone), word)
    }
    func size(_ fit: DiscoverFit) -> String { fit.build == nil ? "" : ModelsWords.gb(fit.bytes) }
    func about(_ m: DiscoverModel, licence: Bool = false) -> String { DiscoverText.plain(DiscoverWords.about(m, maker: maker(m.maker), now: now(), licence: licence)) }
    /// "Reads images and calls tools. DeepSWE 74.1 from Meta."
    func result(_ m: DiscoverModel) -> String {
        var said: [String] = []
        let can = Discover.sentence(Discover.canDo(m))
        if !can.isEmpty { said.append(can + ".") }
        if let score = Discover.score(m, codingKey) {
            said.append(DiscoverText.plain(Discover.scoreName(score, day)) + " " + Discover.scoreText(score.value) + (score.verified ? ", checked by Hugging Face." : " from " + maker(m.maker) + "."))
        }
        return said.isEmpty ? DiscoverText.plain(m.words) : said.joined(separator: " ")
    }
    func asked(_ ask: DiscoverAsk) -> String {
        var parts = ask.name.isEmpty ? [] : ["“" + DiscoverText.plain(ask.name) + "”"]
        if !ask.repository.isEmpty { parts.append(DiscoverText.plain(ask.repository)) }
        for chip in Discover.chips(ask, makerName: maker(ask.maker)) { parts.append(parts.isEmpty || chip.label == ask.quant ? chip.label : DiscoverText.lowerFirst(chip.label)) }
        return DiscoverText.plain(parts.joined(separator: ", "))
    }
    /// "Apple M4 Max, 64 GB shared memory".
    var mac: String {
        let said = DiscoverWords.graphics(graphics, memory)
        return DiscoverText.plain(said.isEmpty && memory.physical > 0 ? "\(Int((Double(memory.physical) / ModelMemory.gib).rounded())) GB of memory" : said)
    }
    func bar(_ width: Int, _ parts: [(share: Double, ink: String)]) -> String {
        var bar = "", sum = 0.0, at = 0
        for part in parts {
            sum += part.share
            let to = min(width, max(at, Int((sum * Double(width)).rounded())))
            bar += ink.paint(part.ink, String(repeating: "━", count: to - at))
            at = to
        }
        return bar + ink.faint(String(repeating: "─", count: width - at))
    }
    /// "━━━━━━━━──  83%, 0.1 of 0.1 GB · 38 MB/s".
    public func progress(_ download: DiscoverDownload, _ width: Int) -> String {
        bar(width, [(download.fraction, ink.accent)]) + "  " + ink.faint("\(Int(download.fraction * 100))%, " + ModelsWords.downloadLine(done: download.received, total: download.total, bytesPerSecond: download.bytesPerSecond))
    }

    /// How a build sits here and, with `says`, that it is on this computer, with the numbers and words of the model card.
    func fitLines(_ m: DiscoverModel, _ fit: DiscoverFit, _ width: Int, says here: Bool) -> [String] {
        let lines = fitLines(m, fit, width)
        // Without a header the first line says it already.
        return !here || fit.here.isEmpty || DiscoverText.bare(lines[0]).hasPrefix(fit.here) ? lines : lines + [ink.paint(ink.green, fit.here)]
    }
    func fitLines(_ m: DiscoverModel, _ fit: DiscoverFit, _ width: Int) -> [String] {
        let own = fit.build?.file == self.fit(m, best: true).build?.file
        func say(_ text: String, _ tone: CardTone) -> [String] { DiscoverText.wrap(DiscoverText.plain(text), width).map { ink.paint(tone == .good ? ink.dim : self.tone(tone), $0) } }
        let block = DiscoverFitBlock(m, fit: fit, best: self.fit(m, best: true), card: card(m, fit))
        guard fit.build != nil else { return [ink.paint(ink.bold, block.headline)] + say(block.note, .plain) }
        var lines = fit.place == .needsEngine ? say("Your llama.cpp doesn’t know this model yet. /models runtime updates it.", .caution) : []
        lines.append(ink.paint(ink.bold, block.headline) + (block.tooBig ? block.card == nil ? "" : "   " + ink.paint(ink.red, "too big") : own && fit.wholly ? "   " + ink.paint(ink.green, "best fit") : ""))
        guard let card = block.card else { return lines + say(block.note, .plain) }
        if block.tooBig { return lines + block.lines.flatMap { say($0.text, .caution) } }
        let total = Double(max(1, card.barTotal)), parts = card.bar
        lines.append(bar(min(40, width), (parts.filter { $0.kind == .others || $0.kind == .loaded } + parts.filter { $0.kind == .model || $0.kind == .context })
            .map { (Double($0.bytes) / total, $0.kind == .model ? ink.accent : $0.kind == .context ? ink.cyan : ink.dim) }))
        // Placement and memory; the coding line is for the model that is loaded.
        return lines + block.lines.suffix(2).flatMap { say($0.text, $0.tone) }
    }
    func abilities(_ m: DiscoverModel) -> [String] { Discover.canDo(m).map { ink.paint(ink.green, "✓") + " " + DiscoverText.lowerFirst($0) } }
    func buildLine(_ m: DiscoverModel, _ build: HubBuild, _ label: String, chosen: Bool, names: Bool) -> String {
        let tint = label == "Best fit" ? ink.green : ""
        return (chosen ? ink.paint(ink.accent, "› ") : "  ") + ink.paint(tint, DiscoverText.right(ModelsWords.gb(m.bytes(build)), 8)) + "  " + DiscoverText.fill(fitWord(fit(m, build)), 12) + "  "
            + (names ? DiscoverText.fill(ink.faint(DiscoverText.cut(DiscoverText.plain(Discover.buildName(build)), 10)), 12) : "") + ink.paint(tint, DiscoverText.lowerFirst(label))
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
        let all = dayHits(), titles = self.titles(all.map(\.id)), name = min(34, max(20, width - 40))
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
        return (lines + hints(listed, "/discover reads images under 20 GB", "search in plain words"), listed)
    }

    private func hints(_ listed: [DiscoverModel], _ example: String, _ what: String = "") -> [String] {
        guard let first = listed.first else { return [] }
        if outside { return ["", "  " + ink.paint(ink.accent, "mason discover " + DiscoverText.plain(first.id)) + ink.faint(" details")] }
        return ["", "  " + ink.paint(ink.accent, "/discover 1") + ink.faint(" details   ") + ink.paint(ink.accent, "/discover get 1") + ink.faint(" download   ") + ink.paint(ink.accent, example) + (what.isEmpty ? "" : ink.faint(" " + what))]
    }

    public func printSearch(_ search: DiscoverSearch, width: Int) -> Printed {
        let hits = self.hits(search), matches = Array(hits.matches.prefix(10)), close = Array(hits.close.prefix(4))
        let all = matches + close, titles = self.titles(all.map(\.id))
        let name = min(max(18, all.map { DiscoverText.columns(titles[$0.id] ?? "") }.max() ?? 20), max(20, width - 64)), makerWidth = min(20, max(8, all.map { DiscoverText.columns(maker($0.model.maker)) }.max() ?? 8))
        var lines = ["", "  " + ink.faint(asked(search.ask))]
        if !search.problem.isEmpty { lines.append("  " + ink.paint(ink.yellow, search.problem + (all.isEmpty ? "" : " " + DiscoverWords.fromDay))) }
        else if matches.isEmpty { lines.append("  " + (close.isEmpty ? "Nothing on Hugging Face matches that. Try fewer words." : DiscoverWords.onlyClose)) }
        for (index, hit) in matches.enumerated() {
            lines.append("")
            lines.append("  " + ink.paint(ink.accent + ink.bold, DiscoverText.right(String(index + 1), 2)) + "  " + ink.paint(ink.bold, DiscoverText.fill(DiscoverText.cut(titles[hit.id] ?? hit.id, name), name)) + "  "
                + DiscoverText.fill(ink.faint(DiscoverText.cut(maker(hit.model.maker), makerWidth)), makerWidth) + "  " + DiscoverText.right(size(hit.fit), 8) + "   " + ink.paint(tone(hit.fit.tone), DiscoverText.lowerFirst(hit.fit.text)))
            lines.append("      " + ink.faint(DiscoverText.cut(result(hit.model), width - 8)))
        }
        if hits.matches.count > matches.count { lines += ["", ink.faint("  \(hits.matches.count - matches.count) more match. Add a word to narrow them.")] }
        if !close.isEmpty { lines.append("") }
        for (index, hit) in close.enumerated() {
            let title = titles[hit.id] ?? hit.id
            lines.append((index == 0 ? "  Close: " : "         ") + ink.paint(ink.accent, DiscoverText.right(String(matches.count + index + 1), 2)) + "  " + title
                + ink.faint("  " + DiscoverText.cut(DiscoverText.plain(hit.miss), max(10, width - 16 - DiscoverText.columns(title)))))
        }
        let listed = all.map(\.model)
        return (lines + hints(listed, all.count > 2 ? "/discover compare 1 3" : all.count == 2 ? "/discover compare 1 2" : "/discover"), listed)
    }

    /// `listed` is the last list, so the hint can name the model's number.
    public func printDetails(_ m: DiscoverModel, listed: [DiscoverModel], width: Int) -> [String] {
        let wide = min(92, width - 4), fit = self.fit(m), steps = ladder(m), builds = Discover.runnable(m.build)
        var lines = ["", "  " + ink.paint(ink.bold, title(m.id)) + "   " + ink.faint(about(m, licence: true))]
        func part(_ heading: String?, _ more: [String]) { lines.append(""); if let heading { lines.append("  " + ink.heading(heading)) }; lines += more.map { "  " + $0 } }
        if !m.words.isEmpty { part(nil, DiscoverText.wrap(DiscoverText.plain(m.words), wide)) }
        let can = abilities(m)
        if !can.isEmpty { part(nil, [can.joined(separator: "  ")]) }
        part(nil, fitLines(m, fit, wide, says: true))
        if !steps.isEmpty { part("Builds", steps.map { buildLine(m, $0.build, $0.label, chosen: false, names: true) } + (builds.count > steps.count ? [ink.faint("  \(builds.count) in all, from \(maker(m.buildMaker))")] : [])) }
        part("How it scores", scores(m))
        let made = self.made(m)
        if !made.isEmpty { part("Made from it", [made]) }
        if let day {
            let alike = Discover.alike(DiscoverHit(m, fit), dayHits(), day)
            if !alike.isEmpty { part("If you like this", alike.map { DiscoverText.fill(DiscoverText.cut(title($0.hit.id), 28), 30) + ink.faint(DiscoverText.plain($0.differs)) }) }
        }
        part(nil, [ink.faint("https://huggingface.co/" + DiscoverText.plain(m.id))])
        if fit.here.isEmpty, let best = fit.build, fit.place != .needsAccess {
            let which = outside ? DiscoverText.plain(m.id) : listed.firstIndex { $0.id == m.id }.map { String($0 + 1) } ?? DiscoverText.plain(m.id)
            let get = (outside ? "mason discover get " : "/discover get ") + which
            lines.append("  " + ink.paint(ink.accent, get) + ink.faint(" downloads the best build, ")
                + ink.paint(ink.accent, get + " " + DiscoverText.plain(Discover.buildName(steps.last?.build ?? best)).lowercased()) + ink.faint(" picks one"))
        }
        return lines
    }

    func compare(_ models: [DiscoverModel], _ width: Int) -> [String] {
        let hits = models.map { hit($0) }, titles = self.titles(models.map(\.id)), each = min(34, (width - 18) / max(1, hits.count)), side = String(repeating: " ", count: 18)
        var lines = [side + hits.map { DiscoverText.fill(ink.paint(ink.bold, DiscoverText.cut(titles[$0.id] ?? $0.id, each - 2)), each) }.joined(),
                     side + hits.map { DiscoverText.fill(ink.faint(DiscoverText.cut(maker($0.model.maker) + ($0.fit.build == nil ? "" : ", " + size($0.fit)), each - 2)), each) }.joined(), ""]
        for row in Discover.compare(hits, day, tested: { self.here.tested($0, records: self.records) }) {
            lines.append(DiscoverText.fill(ink.faint(DiscoverText.cut(DiscoverText.plain(row.name), 16)), 18) + row.cells.enumerated().map { index, cell in
                DiscoverText.fill(ink.paint(index == row.best ? ink.green + ink.bold : "", DiscoverText.cut(DiscoverText.plain(cell), each - 2)), each)
            }.joined())
        }
        return lines
    }
    public func printCompare(_ models: [DiscoverModel], width: Int) -> [String] { [""] + compare(models, width - 4).map { "  " + $0 } }
}

/// How far a download is.
public struct DiscoverDownload: Equatable {
    public var name: String
    public var received: Int64
    public var total: Int64
    public var bytesPerSecond: Double?
    public init(name: String, received: Int64, total: Int64, bytesPerSecond: Double? = nil) { self.name = name; self.received = received; self.total = total; self.bytesPerSecond = bytesPerSecond }
    public var fraction: Double { total > 0 ? min(1, max(0, Double(received) / Double(total))) : 0 }
}
