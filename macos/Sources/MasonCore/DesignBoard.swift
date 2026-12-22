import Foundation

// The aligned canvas (docs/design/design-canvas.md): which frames belong together, where each card goes in By size and
// By page, the places a run has promised, and the request that draws what is missing.

extension DesignWords {
    public static let bySize = "By size", byPage = "By page", flow = "Flow", cardSize = "Card size"
    public static let boardHint = "Point at a page to scroll it · Click to open it · F to fit"
    /// `9 pages`, `1 slide`, `2 of 9 pages`.
    public static func count(_ count: Int, _ unit: String, of total: Int = 0) -> String {
        total > count ? "\(count) of \(total) \(unit)s" : "\(count) \(unit)" + (count == 1 ? "" : "s")
    }
    public static func drawOther(_ count: Int) -> String { "Draw the other \(count)" }
    /// `Draw phone`.
    public static func drawSize(_ size: String) -> String { "Draw " + size.lowercased() }
}

/// Groups come from what a frame declares, then its shape; never from a list of names (§1).
public enum DesignBoard {
    public static let desktop = "Desktop", tablet = "Tablet", phone = "Phone", graphics = "Graphics"
    public static let sizes = [desktop, tablet, phone]

    /// One card on the canvas: its group, the page it is when the group is a size, its title, and whether it is only a
    /// reserved place (§4).
    public struct Card: Equatable, Sendable {
        public var path: String
        public var width: Int
        public var height: Int
        public var group: String
        /// Desktop 0, Tablet 1, Phone 2, decks 3, declared and own-size groups 4, Graphics 5.
        public var rank: Int
        public var page: String?
        public var size: String?
        public var title: String
        public var waiting = false
        /// What a count of this group's cards is counted in.
        public var unit: String { size != nil ? "page" : rank == 3 ? "slide" : "piece" }
    }

    // MARK: groups (§1)

    private static let kindTag = #"<meta\s+[^>]*name\s*=\s*["']mason:kind["'][^>]*content\s*=\s*(?:"([^"]*)"|'([^']*)')|<meta\s+[^>]*content\s*=\s*(?:"([^"]*)"|'([^']*)')[^>]*name\s*=\s*["']mason:kind["']"#
    private static let sizeWord = #"^(mobile|phone|tablet|desktop)[-_.]+(?=.)|(?<=.)[-_.]+(mobile|phone|tablet|desktop)$"#
    private static let sizeFolders: Set<String> = ["mobile", "phone", "tablet", "desktop"]

    /// The kind a frame declares with mason:kind, or nil.
    public static func declared(_ text: String) -> String? {
        guard let match = Rx.first(kindTag, in: text, options: [.caseInsensitive]) else { return nil }
        var value = match.dropFirst().joined()
        for (entity, character) in [("&lt;", "<"), ("&gt;", ">"), ("&quot;", "\""), ("&#39;", "'"), ("&apos;", "'"), ("&amp;", "&")] { value = value.replacingOccurrences(of: entity, with: character) }
        value = value.replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        value = String(value.prefix(24)).trimmingCharacters(in: .whitespaces)
        guard !value.isEmpty else { return nil }
        return sizes.first { $0.lowercased() == value.lowercased() } ?? value
    }

    /// A path in its parts: the folders under design/, the file's stem and its extension with the dot.
    private struct Name {
        var folders: [String]
        var stem: String
        var ext: String
        init(_ path: String) {
            folders = path.split(separator: "/").map(String.init)
            let file = folders.popLast() ?? ""
            let dot = file.lastIndex(of: ".") ?? file.endIndex
            stem = String(file[..<dot]); ext = String(file[dot...])
        }
        /// Without one size word: a folder of that name, else the word at the start or end of the file name.
        var bare: Name {
            var name = self
            if let at = folders.firstIndex(where: { DesignBoard.sizeFolders.contains($0.lowercased()) }) { name.folders.remove(at: at) } else { name.stem = DesignBoard.withoutSizeWord(stem) }
            return name
        }
        var path: String { (folders + [stem + ext]).joined(separator: "/") }
        var key: String { (folders + [stem]).joined(separator: "/").lowercased() }
    }

    private static func withoutSizeWord(_ stem: String) -> String {
        guard let range = stem.range(of: sizeWord, options: [.regularExpression, .caseInsensitive]) else { return stem }
        return stem.replacingCharacters(in: range, with: "")
    }

    private static func words(_ name: String, else original: String) -> String {
        let spaced = name.replacingOccurrences(of: #"[-_.\s]+"#, with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        let shown = spaced.isEmpty ? original : spaced
        return shown.prefix(1).uppercased() + shown.dropFirst()
    }

    private static func inside(_ path: String, _ root: String) -> String { path.hasPrefix(root + "/") ? String(path.dropFirst(root.count + 1)) : path }

    /// A frame's card. The first rule that fits decides its group.
    public static func card(_ frame: DesignFrame, root: String = "design") -> Card {
        let name = Name(inside(frame.path, root)), w = frame.width, h = frame.height
        func sized(_ size: String) -> Card {
            let bare = name.bare
            return Card(path: frame.path, width: w, height: h, group: size, rank: sizes.firstIndex(of: size)!, page: bare.key, size: size, title: words(bare.stem, else: name.stem))
        }
        func other(_ group: String, _ rank: Int, _ title: String) -> Card {
            Card(path: frame.path, width: w, height: h, group: group, rank: rank, title: words(title, else: name.stem))
        }
        if let declared = frame.declared { return sizes.contains(declared) ? sized(declared) : other(declared, 4, name.stem) }
        if let deck = frame.deck, h <= w {
            let folder = (deck as NSString).lastPathComponent
            return other("Slides · " + words(folder, else: folder), 3, name.stem.replacingOccurrences(of: #"^\d+[-_.\s]*"#, with: "", options: .regularExpression))
        }
        if frame.kind == .svg { return other(graphics, 5, name.stem) }
        if (300...480).contains(w), h > w { return sized(phone) }
        if (481...1024).contains(w) && h * 5 >= w * 6 || (1000...1199).contains(w) && h >= 700 && w * 5 >= h * 6 { return sized(tablet) }
        if (1200...1920).contains(w), h >= 700 { return sized(desktop) }
        return other("\(w) × \(h)", 4, name.stem)
    }

    /// Every card in canvas order: groups by rank, then the start page first and the rest by page, or by path. Variants
    /// stay out. `places` are §4's promised frames.
    public static func cards(_ frames: [DesignFrame], root: String = "design", start: String? = nil, places: [Card] = []) -> [Card] {
        var cards = frames.filter { $0.variantOf == nil }.sorted { ($0.path.uppercased(), $0.path) < ($1.path.uppercased(), $1.path) }.map { card($0, root: root) }
        let known = Set(cards.map(\.path))
        cards += places.filter { !known.contains($0.path) }
        // A second frame with the same page and size stays a page of its own.
        var taken: Set<String> = []
        for index in cards.indices {
            guard let size = cards[index].size, let page = cards[index].page, !taken.insert(size + "|" + page).inserted else { continue }
            let own = inside(cards[index].path, root)
            cards[index].page = own.lowercased()
            cards[index].title = words(Name(own).stem, else: Name(own).stem)
        }
        let first = cards.first { $0.path == start }?.page
        // Decks sort by their folder; other groups of a rank by their name.
        func order(_ card: Card) -> (Int, String, Int, String, String) {
            let name = card.rank == 3 ? (card.path as NSString).deletingLastPathComponent : card.group
            return (card.rank, name.lowercased(), card.page != nil && card.page == first ? 0 : 1, (card.page ?? card.path).lowercased(), card.path)
        }
        return cards.map { (order($0), $0) }.sorted { $0.0 < $1.0 }.map(\.1)
    }

    // MARK: reserved places (§4)

    /// While a run draws, a place for each frame that finished frames link to and that does not exist yet, at the size
    /// of the page that links to it.
    public static func places(_ state: DesignState, workspace: Workspace, running: Bool, drawing: Set<String> = []) -> [Card] {
        guard running else { return [] }
        var places: [Card] = []
        for frame in state.frames where frame.variantOf == nil && frame.kind != .svg && frame.deck == nil && !drawing.contains(frame.path) {
            guard let source = try? workspace.read(frame.path) else { continue }
            for link in DesignLinks.targets(source, from: frame.path) where state.frame(link.to) == nil && !drawing.contains(link.to) {
                guard DesignState.isFramePath(link.to, root: state.root), !places.contains(where: { $0.path == link.to }) else { continue }
                var promised = frame
                promised.path = link.to
                var place = card(promised, root: state.root)
                place.waiting = true
                places.append(place)
            }
        }
        return places
    }

    /// A frame written for the first time, and whether its text says its size yet.
    public struct Drafting: Equatable, Sendable {
        public var frame: DesignFrame
        public var sized: Bool
    }

    public static func drafting(_ drafts: [String: String], state: DesignState) -> [Drafting] {
        drafts.keys.filter { state.frame($0) == nil }.sorted().map { path in
            let text = drafts[path] ?? ""
            return Drafting(frame: DesignState.frame(path, text: text, root: state.root), sized: DesignState.metaSize(text) != nil)
        }
    }

    /// What the canvas shows: the frames, the ones being drawn included, their cards and places in order, and the links.
    public struct Content: Equatable, Sendable {
        public var frames: [DesignFrame] = []
        public var cards: [Card] = []
        public var links: [DesignLinks.Link] = []
        public init() {}
    }

    public static func content(_ state: DesignState, workspace: Workspace, drafting: [Drafting] = [], drawing: Set<String> = [], generating: Bool = false) -> Content {
        var content = Content()
        // A frame that has not said its size yet keeps the size of the place it takes, so nothing jumps.
        let promised = drafting.contains { !$0.sized } ? places(state, workspace: workspace, running: true) : []
        content.frames = state.frames.filter { $0.variantOf == nil } + drafting.map { draft in
            guard !draft.sized, let place = promised.first(where: { $0.path == draft.frame.path }) else { return draft.frame }
            var frame = draft.frame
            frame.width = place.width; frame.height = place.height
            return frame
        }.filter { $0.variantOf == nil }
        content.cards = cards(content.frames, root: state.root, start: DesignPlay.start(state)?.path,
                              places: places(state, workspace: workspace, running: generating || !drawing.isEmpty, drawing: drawing))
        content.links = DesignLinks.graph(state, workspace: workspace, generating: generating, drawing: drawing)
        return content
    }

    // MARK: draw what is missing (§5)

    /// The pages not drawn at a size other pages have, in canvas order. Empty with fewer than two sizes.
    public static func missing(_ cards: [Card], size: String) -> [Card] {
        let pages = cards.filter { $0.size != nil }
        guard Set(pages.map(\.size)).count > 1, pages.contains(where: { $0.size == size }) else { return [] }
        let drawn = Set(pages.filter { $0.size == size }.map(\.page))
        // Cards are ordered by size, so the first card of a page is its largest.
        var seen: Set<String?> = []
        return pages.filter { !drawn.contains($0.page) && seen.insert($0.page).inserted }
    }

    /// The request that draws pages at a size they do not have, named the way the project names that size.
    public static func drawRequest(_ cards: [Card], size: String, pages: [Card]) -> String? {
        let drawn = cards.filter { $0.size == size && !$0.waiting }
        guard let like = drawn.first, !pages.isEmpty else { return nil }
        let word = size == phone ? "mobile" : size.lowercased()
        // `mobile-*.html`, `*.phone.html` or `phone/*.html`: the first frame of this size that carries a size word shows how.
        var name: (Name) -> Name = { var new = $0; new.stem = word + "-" + new.stem; return new }
        for card in drawn {
            let own = Name(card.path)
            if let folder = own.folders.first(where: { sizeFolders.contains($0.lowercased()) }) {
                name = { var new = $0; new.folders.append(folder); return new }
                break
            }
            guard let range = own.stem.range(of: sizeWord, options: [.regularExpression, .caseInsensitive]) else { continue }
            let part = String(own.stem[range]), leads = range.lowerBound == own.stem.startIndex
            name = { var new = $0; new.stem = leads ? part + new.stem : new.stem + part; return new }
            break
        }
        // The new name comes from the page's own name without the size word it has.
        let from = pages.map(\.path), to = from.map { name(Name($0).bare).path }
        let at = "at \(like.width)x\(like.height). Match \(like.path)."
        return pages.count == 1
            ? "Draw the \(size.lowercased()) version of \(from[0]). Save it as \(to[0]) \(at)"
            : "Draw the \(size.lowercased()) version of these pages: \(from.joined(separator: ", ")). Save them as \(to.joined(separator: ", ")) \(at)"
    }

    // MARK: geometry (§3)

    public enum View: String, Sendable { case size, page }

    public struct Box: Equatable, Sendable {
        public var x: Double, y: Double, w: Double, h: Double
        public init(x: Double, y: Double, w: Double, h: Double) { self.x = x; self.y = y; self.w = w; self.h = h }
    }

    /// A heading: a group with its count, or a page's title in By page (count 0).
    public struct Head: Equatable, Sendable {
        public var key: String
        public var title: String
        public var count = 0
        public var unit = ""
        /// All pages, when some lack this size; else 0.
        public var of = 0
        /// The size `Draw the other N` draws.
        public var draw: String?
        public var x = 0.0
        public var y: Double
    }

    /// A page's empty place at a size, in By page.
    public struct Slot: Equatable, Sendable, Identifiable {
        public var page: String
        public var size: String
        public var box: Box
        public var id: String { page + "|" + size }
    }

    public struct Layout: Equatable, Sendable {
        public var boxes: [String: Box] = [:]
        public var heads: [Head] = []
        public var slots: [Slot] = []
        public var height = 0.0
        /// The card size used, as a percentage.
        public var zoom = 100.0
    }

    /// Where each card goes: board() in windows/src/Mason.Code.Core/CodeDesignCanvas.cs, whose results every platform's
    /// tests check (shared/tests/design-board.json). `zoom` is a percentage, or nil for the largest cards that show
    /// every group without scrolling.
    public static func layout(_ cards: [Card], view: View, width: Double, height: Double, zoom: Double? = nil) -> Layout {
        let pad = 24.0, gap = 20.0, head = 30.0, label = 28.0
        let W = max(160, width - pad * 2)
        func ratio(_ card: Card) -> Double { Double(card.width) / Double(max(1, card.height)) }
        var pages: [(key: String, cards: [Card])] = [], groups: [(key: String, cards: [Card])] = []
        var pageAt: [String: Int] = [:], groupAt: [String: Int] = [:]
        for card in cards {
            if let at = groupAt[card.group] { groups[at].cards.append(card) } else { groupAt[card.group] = groups.count; groups.append((card.group, [card])) }
            guard let page = card.page else { continue }
            if let at = pageAt[page] { pages[at].cards.append(card) } else { pageAt[page] = pages.count; pages.append((page, [card])) }
        }
        // A reserved place takes a card's room but is not counted.
        let drawn = pages.filter { $0.cards.contains { !$0.waiting } }.count
        let sizes = DesignBoard.sizes.filter { size in cards.contains { $0.size == size } }

        /// Columns that fit at about the wanted width; one more when that leaves fewer holes in the last row.
        func columns(_ n: Int, _ want: Double, _ gap: Double) -> Int {
            let c = max(1, Int((W + gap) / (want + gap)))
            func holes(_ t: Int) -> Int { (t - n % t) % t }
            if n <= c { return n }
            return (W + gap) / Double(c + 1) - gap >= want * 0.72 && holes(c + 1) < holes(c) ? c + 1 : c
        }

        func arrange(_ zoom: Double) -> Layout {
            var made = Layout()
            made.zoom = zoom
            let H0 = 225 * zoom / 100

            // Groups one after another; those that fit on one row share a shelf.
            func shelves(_ list: [(key: String, cards: [Card])], _ top: Double) -> Double {
                var y = top, x = 0.0, row = 0.0
                for (group, all) in list {
                    let size = all[0].size, wide = size == desktop, H = wide ? H0 : max(H0, 215), big = all.map(ratio).max() ?? 1, n = all.count
                    func aspect(_ card: Card) -> Double { size != nil ? big : ratio(card) }
                    let have = all.filter { !$0.waiting }.count, lack = size != nil && sizes.count > 1 ? drawn - have : 0
                    var title = Head(key: group, title: group, count: have, unit: all[0].unit, of: lack > 0 ? drawn : 0, draw: lack > 0 ? size : nil, y: y)
                    func run(_ list: ArraySlice<Card>, _ h: Double) -> Double { list.reduce(-gap) { $0 + h * aspect($1) + gap } }
                    // Three or more slides that would take over half the row become a sheet two rows deep.
                    let sheet = all[0].unit == "slide" && n > 2 && run(all[...], H) > W * 0.55
                    let h = sheet ? (H - label - 16) / 2 : H, across = sheet ? (n + 1) / 2 : n
                    let line = stride(from: 0, to: n, by: across).map { run(all[$0..<min(n, $0 + across)], h) }.max() ?? 0
                    if line > W || (wide && n > 2) {
                        if x > 0 { y += row + 34; x = 0; row = 0 }
                        let cols = columns(n, max(150, H * big * (size == phone ? 0.8 : 1)), gap)
                        let w = min((W - Double(cols - 1) * gap) / Double(cols), H * big * 1.7), ch = w / big
                        title.y = y
                        made.heads.append(title)
                        for (i, card) in all.enumerated() {
                            made.boxes[card.path] = Box(x: Double(i % cols) * (w + gap), y: y + head + label + Double(i / cols) * (ch + label + 16), w: w, h: ch)
                        }
                        y += head + label + Double((n + cols - 1) / cols) * (ch + label + 16) + 4
                    } else {
                        let need = max(line, lack > 0 ? 250 : 160)
                        if x > 0, x + need > W { y += row + 34; x = 0 }
                        title.x = x; title.y = y
                        made.heads.append(title)
                        var cx = x
                        for (i, card) in all.enumerated() {
                            if i % across == 0 { cx = x }
                            let w = h * aspect(card)
                            made.boxes[card.path] = Box(x: cx, y: y + head + label + Double(i / across) * (h + label + 16), w: w, h: h)
                            cx += w + gap
                        }
                        x += need + 44; row = head + label + H
                    }
                }
                return y + (x > 0 ? row : 0)
            }

            var bottom = 18.0
            if view == .page, !pages.isEmpty {
                let between = 10.0, out = 30.0, k = Double(sizes.count - 1)
                let aspect = Dictionary(uniqueKeysWithValues: sizes.map { size in (size, cards.filter { $0.size == size }.map(ratio).max() ?? 1) })
                let unit = sizes.reduce(0) { $0 + aspect[$1]! }, n = pages.count
                let cols = columns(n, max(150, H0 * 0.82 * unit + between * k), out)
                let set = min((W - Double(cols - 1) * out) / Double(cols), H0 * 1.7 * unit + between * k), h = (set - between * k) / unit
                for (i, page) in pages.enumerated() {
                    var x = Double(i % cols) * (set + out)
                    let y = bottom + Double(i / cols) * (h + 58)
                    made.heads.append(Head(key: "page:" + page.key, title: page.cards[0].title, x: x, y: y))
                    for size in sizes {
                        let box = Box(x: x, y: y + head + 2, w: h * aspect[size]!, h: h)
                        if let card = page.cards.first(where: { $0.size == size }) { made.boxes[card.path] = box } else { made.slots.append(Slot(page: page.key, size: size, box: box)) }
                        x += box.w + between
                    }
                }
                bottom += Double((n + cols - 1) / cols) * (h + 58) + 8
                let rest = groups.filter { $0.cards[0].size == nil }
                if !rest.isEmpty { bottom = shelves(rest, bottom) }
            } else { bottom = shelves(groups, bottom) }
            for path in made.boxes.keys { made.boxes[path]!.x += pad }
            for i in made.heads.indices { made.heads[i].x += pad }
            for i in made.slots.indices { made.slots[i].box.x += pad }
            made.height = bottom + 30
            return made
        }

        if let zoom { return arrange(zoom) }
        for zoom in stride(from: 150.0, to: 62, by: -4) {
            let all = arrange(zoom)
            if all.height <= height + 6 { return all }
        }
        return arrange(62)
    }
}
