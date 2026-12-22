import Foundation

// mason discover, full screen (docs/design/discover.md, section 11): the day's lists or a search on the left, the model
// under the cursor on the right. Return opens a model with all its builds, c puts models side by side, g downloads. This
// keeps where the person is, takes keys and makes the lines of the screen; the CLI draws them and does the reading.

/// A key of the terminal.
public enum DiscoverKey: Equatable {
    case up, down, left, right, home, end, pageUp, pageDown, enter, escape, backspace, eraseWord, interrupt
    /// What was typed, or pasted in one go.
    case text(String)

    /// The keys in the bytes a terminal in raw mode sent. The start of a key that hasn't all arrived stays in `bytes`, unless
    /// nothing more is coming (`last`): then an escape byte was the Esc key.
    public static func read(_ bytes: inout [UInt8], last: Bool) -> [DiscoverKey] {
        var keys: [DiscoverKey] = [], text = "", at = 0
        func say() { if !text.isEmpty { keys.append(.text(text)); text = "" } }
        reading: while at < bytes.count {
            let byte = bytes[at]
            switch byte {
            case 27:
                guard at + 1 < bytes.count else { if last { say(); keys.append(.escape); at += 1 }; break reading }
                let next = bytes[at + 1]
                if next == 27 { say(); keys.append(.escape); at += 1; continue }
                // Alt with a letter is no key of Discover's.
                guard next == UInt8(ascii: "[") || next == UInt8(ascii: "O") else { at += 2; continue }
                guard let end = bytes[(at + 2)...].firstIndex(where: { (0x40...0x7E).contains($0) }) else { if last { at = bytes.count }; break reading }
                say()
                let number = String(decoding: bytes[(at + 2)..<end].prefix { $0 != UInt8(ascii: ";") }, as: UTF8.self)
                switch (Character(UnicodeScalar(bytes[end])), number) {
                case ("A", _): keys.append(.up)
                case ("B", _): keys.append(.down)
                case ("C", _): keys.append(.right)
                case ("D", _): keys.append(.left)
                case ("H", _), ("~", "1"), ("~", "7"): keys.append(.home)
                case ("F", _), ("~", "4"), ("~", "8"): keys.append(.end)
                case ("~", "5"): keys.append(.pageUp)
                case ("~", "6"): keys.append(.pageDown)
                default: break
                }
                at = end + 1
            case 3: say(); keys.append(.interrupt); at += 1
            case 13, 10:
                say(); keys.append(.enter)
                at += byte == 13 && at + 1 < bytes.count && bytes[at + 1] == 10 ? 2 : 1
            case 8, 127: say(); keys.append(.backspace); at += 1
            case 21, 23: say(); keys.append(.eraseWord); at += 1
            case 0..<32: at += 1
            default:
                let length = byte < 0x80 ? 1 : byte >= 0xF0 ? 4 : byte >= 0xE0 ? 3 : byte >= 0xC0 ? 2 : 1
                guard at + length <= bytes.count else { if last { at = bytes.count }; break reading }
                // Bytes that are no character are dropped.
                if let typed = String(validatingUTF8: bytes[at..<(at + length)].map { CChar(bitPattern: $0) } + [0]) { text += DiscoverText.plain(typed) }
                at += length
            }
        }
        say()
        bytes.removeFirst(at)
        return keys
    }
}

public final class DiscoverBrowser {
    enum Sight { case home, search, model, compare }
    /// What the browser asks the CLI to do. What comes of it is told with `dayRead`, `found` and `modelRead`.
    public struct Work {
        public var readDay: () -> Void = {}
        public var search: (DiscoverAsk) -> Void = { _ in }
        public var stopSearch: () -> Void = {}
        public var readModel: (String) -> Void = { _ in }
        public var learn: ([DiscoverModel], Int) -> Void = { _, _ in }
        /// Starts a download; what it says when it can't is for the line at the bottom.
        public var get: (DiscoverModel, HubBuild?) -> String = { _, _ in "" }
        public var open: (URL) -> Void = { _ in }
        public init() {}
    }
    public static let leastWidth = 80, leastHeight = 20
    public static let tooSmall = "Make the window at least 80 by 20 to see Discover."

    public let lines: DiscoverLines
    public var work = Work()
    public private(set) var quit = false
    /// The download that is running.
    public var download: DiscoverDownload?
    /// Said on the line above the keys until the next key.
    public var note = ""

    private(set) var sight = Sight.home
    private(set) var search = DiscoverSearch()
    private(set) var typing = false
    private(set) var marks: [String] = []
    private var back: [(sight: Sight, id: String, chosen: String)] = []
    private var openId = "", chosen = "", leaving = false
    private var reading = false, searching = false
    private var opened: [String: DiscoverModel] = [:], opening = Set<String>(), missing = Set<String>()
    private var build = -1, scrolled = 0, height = 24
    private var rows: [Row] = [], builds: [HubBuild] = [], alike: [DiscoverModel] = []
    private var spinner = "⠋"

    public init(lines: DiscoverLines) { self.lines = lines }
    private var ink: DiscoverInk { lines.ink }

    // MARK: what was read

    public func start() { readDay() }
    private func readDay() { guard !reading else { return }; reading = true; lines.problem = ""; work.readDay() }
    /// The day's list, or why there is no newer one.
    public func dayRead(_ day: DiscoverDay?, problem: String = "") {
        reading = false
        if let day { lines.day = day }
        lines.problem = problem
        if let day = lines.day { work.learn(day.models.sorted { $0.trending > $1.trending }, DiscoverReader.dayModels) }
    }
    /// What Hugging Face answered to `ask`; an answer to an earlier one is dropped.
    public func found(_ models: [DiscoverModel]?, problem: String = "", for ask: DiscoverAsk) {
        guard searching, ask == search.ask else { return }
        searching = false
        search.problem = problem
        guard let models else { return }
        search.found = models
        let hits = lines.hits(search)
        work.learn((hits.matches + hits.close).map(\.model), 6)
    }
    public func modelRead(_ id: String, _ model: DiscoverModel?) {
        opening.remove(id.lowercased())
        guard let model else { missing.insert(id.lowercased()); return }
        opened[id.lowercased()] = model; opened[model.id.lowercased()] = model
        work.learn([model], 1)
    }

    private func model(_ id: String) -> DiscoverModel? {
        let key = id.lowercased()
        return opened[key] ?? lines.day?.models.first { $0.id.lowercased() == key } ?? search.found?.first { $0.id.lowercased() == key }
    }
    private func readModel(_ id: String) {
        // Kept, so it stays when the search it came from is gone.
        if let known = model(id) { opened[id.lowercased()] = known; work.learn([known], 1); return }
        guard opening.insert(id.lowercased()).inserted else { return }
        missing.remove(id.lowercased())
        work.readModel(id)
    }
    private func askHub() { searching = true; search.problem = ""; work.search(search.ask) }
    private func stopAsking() { if searching { searching = false; work.stopSearch() } }

    // MARK: moving about

    private func go(_ to: Sight, _ id: String = "") {
        back.append((sight, openId, chosen))
        sight = to; openId = id; build = -1; scrolled = 0; builds = []; alike = []
        if to == .model { readModel(id) }
        if to == .compare { marks.forEach(readModel) }
    }
    private func goBack() {
        scrolled = 0; build = -1
        if let was = back.popLast() {
            (sight, openId, chosen) = was
            if sight == .home { stopAsking(); search = DiscoverSearch() }
            return
        }
        if let download, !leaving {
            leaving = true
            note = "\(download.name) is still downloading. Leave now and it stops here, and continues next time. Esc again leaves."
            return
        }
        quit = true
    }
    private func typed(_ text: String) {
        stopAsking()
        let order = sight == .search ? search.order : .bestMatch, pasted = search.type(text)
        search.order = order
        chosen = ""; scrolled = 0
        if search.ask.isEmpty { if sight == .search { sight = .home; back = [] }; return }
        if sight != .search { back = [(.home, "", "")]; sight = .search }
        if pasted { openTyped() }
    }
    /// A link or owner/name: that model's page.
    private func openTyped() {
        let id = search.ask.repository
        typing = false; search = DiscoverSearch()
        if sight == .search { sight = .home; back = [] }
        go(.model, id)
    }
    private func mark(_ m: DiscoverModel) {
        guard sight != .compare else { return }
        let name = lines.title(m.id)
        if let at = marks.firstIndex(of: m.id) { marks.remove(at: at); note = name + " is out of the comparison."; return }
        marks = Array((marks + [m.id]).suffix(3))
        if marks.count > 1 { go(.compare) } else { note = name + " is picked. Press c on another to compare them." }
    }

    // MARK: keys

    public func press(_ key: DiscoverKey) {
        if key == .interrupt { quit = true; return }
        if key != .escape { leaving = false }
        note = ""
        if sight == .home || sight == .search { rows = listRows() }
        if typing { type(key); return }
        switch key {
        case .escape, .backspace: goBack()
        case .left: if !back.isEmpty { goBack() }
        case .pageDown: scrolled += max(4, height - 14)
        case .pageUp: scrolled = max(0, scrolled - max(4, height - 14))
        case .up, .down, .home, .end: move(key)
        case .enter, .right: openChosen()
        case .text(let text):
            // More than one letter at once was pasted, which is no key: only a search can start that way.
            if text.hasPrefix("/") { typing = true; if text.count > 1 { type(.text(String(text.dropFirst()))) } }
            else if text.count == 1 { letter(text.lowercased()) }
        case .eraseWord, .interrupt: break
        }
    }
    private func type(_ key: DiscoverKey) {
        switch key {
        case .escape, .down: typing = false
        case .enter:
            typing = false
            if !search.ask.repository.isEmpty { openTyped() } else if !search.ask.isEmpty { askHub() }
        case .backspace: if !search.text.isEmpty { typed(String(search.text.dropLast())) }
        case .eraseWord:
            let kept = search.text.reversed().drop { $0 == " " }.drop { $0 != " " }
            if !search.text.isEmpty { typed(String(kept.reversed())) }
        case .text(let text): if search.text.count < 200 { typed(String((search.text + text).prefix(200))) }
        default: break
        }
    }
    private func move(_ key: DiscoverKey) {
        func next(_ now: Int, _ count: Int) -> Int { key == .up ? max(0, now - 1) : key == .down ? min(count - 1, now + 1) : key == .home ? 0 : count - 1 }
        switch sight {
        case .compare: break
        case .model: if !builds.isEmpty { build = next(max(0, build), builds.count) }
        case .home, .search:
            let stops = rows.indices.filter { rows[$0].stops }
            guard !stops.isEmpty else { return }
            chosen = place(stops[next(stops.firstIndex(of: at) ?? 0, stops.count)]); scrolled = 0
        }
    }
    private func openChosen() {
        guard sight == .home || sight == .search, at >= 0 else { return }
        if rows[at].all {
            back = [(.home, "", chosen)]; sight = .search; chosen = ""
            search.showAll(lines.day)
        } else if let hit = rows[at].hit { chosen = place(at); go(.model, hit.id) }
    }
    private func letter(_ letter: String) {
        let current = self.current
        switch letter {
        case "q": quit = true
        case "g":
            guard let current else { return }
            let build = sight == .model ? builds.indices.contains(self.build) ? builds[self.build] : nil : lines.fit(current, ask: search.ask).build
            // One that is here in another build says so instead of getting a second.
            note = work.get(current, sight != .model && !lines.fit(current).here.isEmpty ? nil : build)
        case "c": if let current { mark(current) }
        case "x": if sight == .compare { marks = []; goBack() }
        case "s":
            guard sight == .search, let now = DiscoverOrder.allCases.firstIndex(of: search.order) else { return }
            search.order = DiscoverOrder.allCases[(now + 1) % DiscoverOrder.allCases.count]; chosen = ""
        case "r":
            if sight == .search, !search.ask.isEmpty { askHub() } else if sight == .model { readModel(openId) } else if sight == .compare { marks.forEach(readModel) } else { readDay() }
        case "o": if let current, let url = Discover.page(current.id) { work.open(url) }
        default: if sight == .model, let number = Int(letter), alike.indices.contains(number - 1) { go(.model, alike[number - 1].id) }
        }
    }

    // MARK: the left side

    /// One line of the left side. A line without a model is a heading, a gap or a sentence; `all` opens the whole day.
    private struct Row {
        var text = ""
        var hit: DiscoverHit?
        var size = "", word = ""
        var all = false, sentence = false
        var stops: Bool { hit != nil || all }
    }
    private func listRows() -> [Row] {
        var list: [Row] = []
        if sight == .home {
            guard let day = lines.day else { return [] }
            let all = lines.dayHits(), titles = lines.titles(all.map(\.id))
            for section in lines.sections(all, day) {
                if !list.isEmpty { list.append(Row()) }
                list.append(Row(text: section.title))
                list += section.rows.map { Row(text: titles[$0.hit.id] ?? $0.hit.id, hit: $0.hit, size: $0.size, word: $0.word) }
                if section.title == DiscoverWords.trending, all.count > section.rows.count { list.append(Row(text: "All \(all.count) trending", all: true)) }
            }
            return list
        }
        let hits = lines.hits(search), titles = lines.titles((hits.matches + hits.close).map(\.id))
        func row(_ hit: DiscoverHit) -> Row { Row(text: titles[hit.id] ?? hit.id, hit: hit, size: lines.size(hit.fit), word: lines.fitWord(hit.fit)) }
        list.append(Row(text: DiscoverWords.models(hits.matches.count)))
        if hits.matches.isEmpty, !searching { list.append(Row(text: hits.close.isEmpty ? "Nothing matches that. Try fewer words." : "Nothing matches all of that.", sentence: true)) }
        list += hits.matches.map(row)
        if !hits.close.isEmpty { list += [Row(), Row(text: DiscoverWords.close)] + hits.close.map(row) }
        return list
    }
    /// A model can be in two sections, so a row is known by where it is as well.
    private func place(_ index: Int) -> String { "\(index)|" + (rows[index].hit?.id ?? "all") }
    private var at: Int {
        guard let first = rows.firstIndex(where: \.stops) else { return -1 }
        guard let bar = chosen.firstIndex(of: "|"), let was = Int(chosen[..<bar]) else { return first }
        if rows.indices.contains(was), rows[was].stops, place(was) == chosen { return was }
        return rows.firstIndex { $0.hit?.id == String(chosen[chosen.index(after: bar)...]) } ?? first
    }
    private var current: DiscoverModel? {
        switch sight {
        case .model: return model(openId)
        case .compare: return nil
        case .home, .search: return at < 0 ? nil : rows[at].hit?.model
        }
    }

    // MARK: drawing

    /// The lines of the whole window. `frame` turns the spinner.
    public func draw(width: Int, height: Int, frame: Int = 0) -> [String] {
        guard width >= DiscoverBrowser.leastWidth, height >= DiscoverBrowser.leastHeight else { return [DiscoverText.cut(DiscoverBrowser.tooSmall, width)] }
        self.height = height
        let marks = Array("⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏")
        spinner = String(marks[frame % marks.count])
        if sight == .home || sight == .search { rows = listRows() }
        let inner = width - 4
        func edge(_ text: String) -> String { "  " + DiscoverText.fill(text, inner) }

        var top = lines.mac
        if reading { top += "   " + spinner + " Reading what’s new on Hugging Face" }
        else if !lines.problem.isEmpty, sight == .home { top += "   " + (lines.day.map { DiscoverWords.from($0.at, why: lines.problem) } ?? lines.problem) + " Press r to try again." }
        var page = [edge(ink.paint(ink.bold, "Discover") + "   " + ink.faint(top))]
        page += box(inner)
        if sight == .search { page.append(edge("  " + searchLine)) }
        page.append("")
        let body = height - page.count - 3
        page += self.body(inner, body)

        page.append("  " + ink.faint(String(repeating: "─", count: inner)))
        page.append(edge(!note.isEmpty ? note : download.map { DiscoverText.fill("Getting " + DiscoverText.cut($0.name, 24), 34) + lines.progress($0, min(34, max(10, inner - 90))) } ?? ""))
        page.append(edge(keys.joined(separator: "   ")))
        return page
    }
    private func box(_ inner: Int) -> [String] {
        let edge = typing ? ink.accent : ink.dim
        var shown = search.text
        while DiscoverText.columns(shown) > inner - 8 { shown.removeFirst() }
        let text = ink.paint(ink.accent + ink.bold, "/") + " " + (shown.isEmpty && !typing ? ink.faint("Type to search, or say what you need") : shown + (typing ? ink.paint(ink.accent, "▏") : ""))
        return ["  " + ink.paint(edge, "╭" + String(repeating: "─", count: inner - 2) + "╮"),
                "  " + ink.paint(edge, "│") + " " + DiscoverText.fill(text, inner - 4) + " " + ink.paint(edge, "│"),
                "  " + ink.paint(edge, "╰" + String(repeating: "─", count: inner - 2) + "╯")]
    }
    private var searchLine: String {
        let ask = search.ask
        if searching { return spinner + " Looking on Hugging Face" + ink.faint("   " + lines.asked(ask)) }
        if !search.problem.isEmpty { return ink.paint(ink.yellow, search.problem + " " + DiscoverWords.fromDay + " Press r to try again.") }
        let more = search.found != nil || ask.isEmpty ? "" : ask.repository.isEmpty ? ". Enter looks on Hugging Face" : ". Enter opens it"
        return ink.faint((ask.isEmpty ? "Every model of today’s list" : lines.asked(ask)) + ", " + search.order.rawValue.lowercased() + " first" + more)
    }
    private func body(_ inner: Int, _ height: Int) -> [String] {
        func padded(_ lines: [String]) -> [String] { (0..<height).map { "  " + DiscoverText.fill($0 < lines.count ? lines[$0] : "", inner) } }
        if sight == .compare {
            let models = marks.compactMap(model)
            if models.count == marks.count { return padded(lines.compare(models, inner)) }
            return padded([marks.contains { missing.contains($0.lowercased()) } ? "Mason couldn’t read one of these. Press r to try again." : spinner + " Reading on Hugging Face"])
        }
        if sight == .home, lines.day == nil { return padded(["", reading ? "Reading what’s new on Hugging Face. The first time takes a few seconds." : "There is no list yet. Press r to try again."]) }
        let wide = min(62, max(38, inner * 48 / 100)), side = inner - wide - 5
        let left = sight == .model ? modelLeft(wide, height) : listLeft(wide, height)
        let right = current.map { sight == .model ? more($0, side) : about($0, side) } ?? []
        scrolled = min(scrolled, max(0, right.count - height))
        let below = right.count - scrolled > height
        return (0..<height).map { line in
            let there = below && line == height - 1 ? ink.faint("… pgdn for more") : line + scrolled < right.count ? right[line + scrolled] : ""
            return "  " + DiscoverText.fill(line < left.count ? left[line] : "", wide) + "  " + ink.faint("│") + "  " + DiscoverText.fill(there, side)
        }
    }
    private var keys: [String] {
        func hint(_ key: String, _ what: String) -> String { ink.paint(ink.accent + ink.bold, key) + ink.faint(" " + what) }
        if typing { return [hint("enter", "search"), hint("esc", "stop typing"), ink.faint("reads images under 20 GB, new coding models, a name or a link")] }
        switch sight {
        case .compare: return [hint("x", "start over"), hint("/", "search"), hint("esc", "back")]
        case .model: return [hint("↑↓", "build"), hint("g", "get"), hint("c", "compare"), hint("o", "open its page")] + (alike.isEmpty ? [] : [hint(alike.count == 1 ? "1" : "1–\(alike.count)", "like this")]) + [hint("esc", "back")]
        case .home, .search:
            return [hint("↑↓", "move"), hint("enter", "details"), hint("g", "get"), hint("c", "compare"), hint("/", "search")] + (sight == .search ? [hint("s", "sort")] : []) + [hint("esc", sight == .home ? "leave" : "back")]
        }
    }

    private func listLeft(_ width: Int, _ height: Int) -> [String] {
        let at = self.at, name = max(16, width - 25)
        let list = rows.enumerated().map { index, row -> String in
            guard row.stops else { return row.text.isEmpty ? "" : "  " + (row.sentence ? row.text : ink.heading(row.text)) }
            let mark = index == at ? "› " : row.hit.map { marks.contains($0.id) } == true ? "+ " : "  "
            let line = row.all ? mark + ink.faint(row.text) : mark + DiscoverText.fill(DiscoverText.cut(row.text, name), name) + " " + ink.faint(DiscoverText.right(row.size, 8)) + "  " + row.word
            return index == at ? ink.paint(ink.selected, DiscoverText.fill(DiscoverText.bare(line), width)) : line
        }
        let first = at == rows.firstIndex(where: \.stops)
        return Array(list.dropFirst(first ? 0 : min(max(0, list.count - height), max(0, at - height * 2 / 3))))
    }
    private func modelLeft(_ width: Int, _ height: Int) -> [String] {
        guard let m = model(openId) else {
            guard missing.contains(openId.lowercased()) else { return [spinner + " Reading " + DiscoverText.cut(openId, width - 12)] }
            return [DiscoverWords.missing + "."] + DiscoverText.wrap(openId + " isn’t on Hugging Face, or it didn’t answer.", width).map(ink.faint)
        }
        let first = lines.fit(m).build
        builds = Discover.runnable(m.build)
        let count = builds.count
        // A file from elsewhere is among them: it is the one that is here.
        if let first, !builds.contains(where: { $0.file == first.file }) { builds = (builds + [first]).sorted { $0.bytes < $1.bytes } }
        if !builds.indices.contains(build) { build = builds.firstIndex { $0.file == first?.file } ?? 0 }
        let shown = builds.isEmpty ? nil : builds[build], can = lines.abilities(m)
        var left = [ink.paint(ink.bold, DiscoverText.cut(lines.title(m.id), width))] + DiscoverText.wrap(lines.about(m, licence: true), width).map(ink.faint)
        if !can.isEmpty { left.append(can.joined(separator: "  ")) }
        left += [""] + lines.fitLines(m, shown.map { lines.fit(m, $0) } ?? lines.fit(m), width)
        guard count > 0 else { return left }
        left += ["", ink.heading(count == 1 ? "Its build" : "All \(count) builds") + ink.faint(" from " + DiscoverText.cut(lines.maker(m.buildMaker), 20))]
        let steps = lines.ladder(m), room = max(3, height - left.count), from = min(max(0, builds.count - room), max(0, build - room / 2))
        for index in from..<min(builds.count, from + room) {
            let line = lines.buildLine(m, builds[index], steps.first { $0.build.file == builds[index].file }?.label ?? "", chosen: index == build, names: true)
            left.append(index == build ? ink.paint(ink.selected, DiscoverText.fill(DiscoverText.bare(line), width)) : line)
        }
        return left
    }

    // MARK: the right side

    /// The model under the cursor.
    private func about(_ m: DiscoverModel, _ width: Int) -> [String] {
        let ask = sight == .search ? search.ask : DiscoverAsk(), fit = lines.fit(m, ask: ask), hit = rows[at].hit
        var about = [ink.paint(ink.bold, DiscoverText.cut(lines.title(m.id), width)), ink.faint(DiscoverText.cut(lines.about(m), width)), ""]
        let said = DiscoverText.wrap(DiscoverText.plain(m.words), width)
        if !said.isEmpty { about += said.prefix(4).enumerated().map { $0 == 3 && said.count > 4 ? DiscoverText.cut($1 + " …", width) : $1 } + [""] }
        let can = lines.abilities(m), row = can.joined(separator: "  ")
        if !can.isEmpty { about += (DiscoverText.columns(row) <= width ? [row] : can) + [""] }
        about += lines.fitLines(m, fit, width)
        if !fit.here.isEmpty { about.append(ink.paint(ink.green, fit.here)) }
        let steps = lines.ladder(m, ask: ask)
        if steps.count > 1 { about += ["", ink.heading("Builds")] + steps.map { lines.buildLine(m, $0.build, $0.label, chosen: $0.build.file == fit.build?.file, names: false) } }
        about.append("")
        if let score = Discover.score(m, lines.day?.codingKey ?? "") {
            about += DiscoverText.wrap(DiscoverText.plain("\(Discover.scoreName(score, lines.day)) \(Discover.scoreText(score.value)), \(score.verified ? "checked by Hugging Face" : "reported by " + lines.maker(m.maker))"), width).map(ink.faint)
        } else { about.append(ink.faint("No coding score reported yet.")) }
        if sight == .search, !ask.isEmpty, let hit {
            let matches = rows.compactMap(\.hit).filter { $0.miss.isEmpty }
            let why = matches.first?.id == m.id ? Discover.whyFirst(matches[0], of: matches, ask, order: search.order, day: lines.day, now: lines.now()) : hit.miss.isEmpty ? "" : hit.miss + "."
            if !why.isEmpty { about += ["", ink.heading(hit.miss.isEmpty ? DiscoverWords.why : DiscoverWords.whyClose)] + DiscoverText.wrap(DiscoverText.plain(why), width) }
        }
        return about
    }
    /// The rest of an open model's page.
    private func more(_ m: DiscoverModel, _ width: Int) -> [String] {
        var more = [ink.heading("From " + DiscoverText.cut(lines.maker(m.maker), width - 5))] + DiscoverText.wrap(m.words.isEmpty ? DiscoverWords.noWords : DiscoverText.plain(m.words), width)
        more += ["", ink.heading("How it scores")] + lines.scores(m).flatMap { DiscoverText.columns($0) > width ? DiscoverText.wrap(DiscoverText.bare($0), width).map(ink.faint) : [$0] }
        let made = lines.made(m)
        if !made.isEmpty { more += ["", ink.heading("Made from it")] + DiscoverText.wrap(made, width) }
        let like = lines.day.map { Discover.alike(lines.hit(m), lines.dayHits(), $0) } ?? []
        alike = like.map(\.hit.model)
        if !like.isEmpty { more += ["", ink.heading("If you like this")] }
        for (index, one) in like.enumerated() {
            more += [ink.paint(ink.accent, String(index + 1)) + "  " + DiscoverText.cut(lines.title(one.hit.id), width - 3), "   " + ink.faint(DiscoverText.cut(DiscoverText.plain(one.differs), width - 3))]
        }
        return more
    }
}
