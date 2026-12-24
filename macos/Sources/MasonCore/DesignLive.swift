import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// Mason Design, round 2 (docs/design/design-live.md): live drawing beside the conversation, checked frames, compare,
// select and adjust, a design system read from the code, versions, a guided start, drawing on frames, and linked
// screens with Play. Everything here is part of the one design state of a project and session (design-tools.md §9.1):
// the files under design/, and the session's DesignSessionState. The same words and file formats as Windows and Linux.

// MARK: words (design-live.md, "Words (exact)")

public extension DesignWords {
    // Live (§0).
    /// `Drawing home.html · 212 lines`; one line or none reads `Drawing home.html`.
    static func drawingLive(_ name: String, lines: Int) -> String { "Drawing \(name)" + (lines > 1 ? " · \(lines) lines" : "") }
    /// `Drew home.html`.
    static func drewLive(_ name: String) -> String { "Drew \(name)" }
    /// What `mason` prints once, after the first frame.
    static func seeItLive(_ name: String) -> String { "See it live: /design open \(name)" }
    /// The note on a frame whose part written so far draws nothing yet: `Writing the styles · 34 lines`.
    static func writingStyles(_ lines: Int) -> String { "Writing the styles" + (lines > 0 ? " · \(lines) \(lines == 1 ? "line" : "lines")" : "") }
    static let clickToFocus = "Click to focus it in Design"
    // Check (§1).
    static let checked = "✓ Checked"
    static let notChecked = "Not checked"
    static func issues(_ count: Int) -> String { count == 1 ? "1 issue" : "\(count) issues" }
    static func issuesHeader(_ count: Int, frame: String) -> String { issues(count) + " · " + frame }
    static func lastLook(_ time: String) -> String { "From Mason’s last look, \(time)" }
    /// The host's extra step before a run ends (§1).
    static func lookAtFrames(_ names: [String]) -> String {
        "Look at the frames you changed before you finish: \(names.joined(separator: ", ")). Use view_design, compare each with the request and design/DESIGN.md, and fix what does not match."
    }
    // Compare (§2).
    static func compareHeader(_ frame: String, page: String) -> String { "Compare · \(frame) with \(page)" }
    static let sideBySide = "Side by side", overlay = "Overlay", difference = "Difference"
    static let fixDifferences = "Fix the differences", looksRight = "Looks right"
    static let compareEmpty = "Mason could not open the built page. Set it in Preview, then Compare again."
    static func differences(_ count: Int) -> String { count == 1 ? "1 difference" : "\(count) differences" }
    static let compareLine = "Mason compared the two pictures region by region"
    static let opacity = "Opacity"
    static let compareHint = "Side by side: both at the frame's width · Overlay and Difference use the same two pictures · Esc closes Compare"
    // Select (§3).
    static let select = "Select"
    static func adjustments(_ count: Int, frame: String) -> String { "\(count) \(count == 1 ? "adjustment" : "adjustments") · \(frame)" }
    static let beforeAfter = "Before/After", undo = "Undo", clear = "Clear", sendToMason = "Send to Mason", applyMyself = "Apply myself"
    static let linkTo = "Link to…"
    static let properties = "Properties"
    static let adjustmentsLine = "Shown live on the frame. Nothing is written until sent."
    static let tokensFirst = "Tokens are offered first when a value comes from one."
    static let selectHint = "Select: click an element, or drag to select several · S · changes apply live and stay pending"
    // System (§4).
    static let readFromProject = "Read it from this project"
    static let keepItem = "Keep", drop = "Drop", keepAll = "Keep all", done = "Done"
    static func offSystem(_ items: [String]) -> String { "Off-system: " + items.joined(separator: ", ") }
    static func keptOf(_ kept: Int, _ count: Int) -> String { "\(kept) of \(count) kept" }
    static let reviewTitle = "Design system to review"
    static func reviewLine(_ count: Int, kept: Int) -> String { "\(count) items · \(kept) kept, \(count - kept) dropped" }
    static let openReview = "Open review"
    static let onlyKept = "Only kept items are written to DESIGN.md and tokens.css."
    static let reviewHint = "Make a design system · Read it from this project · Keep or Drop each item, then Done"
    /// What `Read it from this project` sends; the design-system skill goes with it.
    static let readSystemRequest = "Make the project's design system. Read it from this project: its styles, theme files, components, fonts and logo, and capture the running preview if there is one. Write the proposal to .mason/design-proposal/DESIGN.md and .mason/design-proposal/tokens.css; the user keeps or drops each item, and only kept items go into design/."
    // History (§5).
    static let history = "History", restore = "Restore", nameVersion = "Name this version"
    static func historyHeader(_ count: Int) -> String { "History · newest first · \(count) \(count == 1 ? "version" : "versions")" }
    static let now = "Now"
    static let historyHint = "History: click a version to show it · Restore writes it back as your change · named versions are kept"
    // Start (§6).
    static let what = "What", look = "Look", designSystem = "Design system", references = "References", describeIt = "Describe it"
    static let whatChoices = ["A page", "An app screen", "Slides", "A logo or icon", "Something else"]
    static let sketch = "Sketch", finished = "Finished"
    static let lookChoices = [sketch, finished]
    static let sketchHint = "Sketch is a rough wireframe in greys"
    static let noneYet = "None yet", makeOneFirst = "Make one first"
    static let attachPictures = "Attach pictures", capturePage = "Capture a page…"
    static let describePlaceholder = "What should it be for, and who will use it?"
    static let startFooter = "Send passes these choices with the request; Mason skips the questions they answer."
    // Draw (§7).
    static let draw = "Draw"
    /// The chip on the message box, without its ×.
    static func drawingChip(_ frame: String) -> String { "Drawing · \(frame)" }
    static func marks(_ count: Int) -> String { count == 1 ? "1 mark" : "\(count) marks" }
    static let drawHint = "Draw: pen, arrow, box and eraser · D · marks go with your next message and clear when the run ends"
    static let penHint = "Pen · marks sit over the frame and are not part of it"
    // Play (§8).
    static let play = "Play"
    static func missingLink(_ target: String) -> String { "Link to \(target): no such frame" }
    static func playHeader(_ frame: String) -> String { "Play · \(frame)" }
    static let escToLeave = "Esc to leave", linksMove = "Links move between frames", start = "start"
    static let playHint = "Pages · Click a link count to see its flow"
}

// MARK: the session's part of the design state

/// What the session adds to the files under design/ (design-live.md): the frame checks, pending adjustments, drawn marks,
/// the last comparison and the design system review. Kept with the session, never in the project.
public struct DesignSessionState: Codable, Equatable, Sendable {
    /// What Mason saw of each frame, by path (§1).
    public var checks: [String: DesignFrameCheck] = [:]
    /// Bumped by each write and look, so "viewed after the last write" never depends on clock precision.
    public var tick = 0
    /// Select's changes, shown live and not written until sent (§3).
    public var adjustments: [DesignAdjustment] = []
    /// Draw's marks, sent with the next request and cleared when it ends (§7).
    public var marks: [DesignMark] = []
    /// The last Compare (§2).
    public var compare: DesignComparison?
    /// The design system review: item id → kept (§4). Items not named are kept.
    public var proposal: [String: Bool] = [:]

    public init() {}

    enum CodingKeys: String, CodingKey { case checks, tick, adjustments, marks, compare, proposal }
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        checks = try c.decodeIfPresent([String: DesignFrameCheck].self, forKey: .checks) ?? [:]
        tick = try c.decodeIfPresent(Int.self, forKey: .tick) ?? 0
        adjustments = try c.decodeIfPresent([DesignAdjustment].self, forKey: .adjustments) ?? []
        marks = try c.decodeIfPresent([DesignMark].self, forKey: .marks) ?? []
        compare = try c.decodeIfPresent(DesignComparison.self, forKey: .compare)
        proposal = try c.decodeIfPresent([String: Bool].self, forKey: .proposal) ?? [:]
    }

    public var isEmpty: Bool { checks.isEmpty && adjustments.isEmpty && marks.isEmpty && compare == nil && proposal.isEmpty }
}

public extension Session {
    /// The session's part of the design state; empty when there is none yet.
    var designState: DesignSessionState {
        get { design ?? DesignSessionState() }
        set { design = newValue.isEmpty && newValue.tick == 0 ? nil : newValue }
    }
}

// MARK: live drawing (§0)

public enum DesignLive {
    /// How often a streaming frame redraws, at most.
    public static let redraw = 0.25
    /// The live row's thumbnail.
    public static let thumbnail = (width: 96, height: 60)
    /// Under this window width, the side panel opens at half the window.
    public static let narrowWindow = 1200.0

    /// The part of a frame written so far, cut at its last whole tag, so it can be drawn as it grows.
    /// True while the part written so far draws nothing: only the head, styles, scripts, the title and comments (an
    /// unclosed one takes the rest, since it is still being written), with no words or elements in the body (§0).
    public static func nothingVisible(_ partial: String) -> Bool {
        var text = partial.lowercased()
        func cut(_ open: String, _ close: String) {
            var offset = 0
            while true {
                let from = text.index(text.startIndex, offsetBy: min(offset, text.count))
                guard let found = text.range(of: open, range: from..<text.endIndex) else { return }
                // <header> is not <head>.
                if open.count > 1, open.last != "-", found.upperBound < text.endIndex,
                   let next = text[found.upperBound].unicodeScalars.first, CharacterSet.alphanumerics.contains(next) || next == "-" {
                    offset = text.distance(from: text.startIndex, to: found.upperBound)
                    continue
                }
                offset = text.distance(from: text.startIndex, to: found.lowerBound)
                if let end = text.range(of: close, range: found.upperBound..<text.endIndex) {
                    text.removeSubrange(found.lowerBound..<end.upperBound)
                } else {
                    text.removeSubrange(found.lowerBound..<text.endIndex)
                }
            }
        }
        cut("<!--", "-->"); cut("<head", "</head>"); cut("<style", "</style>"); cut("<script", "</script>"); cut("<title", "</title>")
        let quiet: Set<String> = ["!doctype", "html", "/html", "body", "/body", "meta", "link", "base", "br", "/head", "head"]
        var at = text.startIndex
        while at < text.endIndex {
            let open = text[at...].firstIndex(of: "<")
            let words = text[at..<(open ?? text.endIndex)]
            if words.contains(where: { !$0.isWhitespace }) { return false }
            guard let open, let close = text[open...].firstIndex(of: ">") else { break }
            var name = String(text[text.index(after: open)..<close])
            if let first = name.first {
                let start = first == "/" ? 1 : 0
                let rest = name.dropFirst(start)
                if let stop = rest.firstIndex(where: { $0.isWhitespace || $0 == "/" || $0 == ">" }) { name = String(name[..<stop]) }
            }
            if !name.isEmpty, !quiet.contains(name) { return false }
            at = text.index(after: close)
        }
        return true
    }

    public static func partial(_ text: String) -> String {
        guard let end = text.range(of: ">", options: .backwards) else { return "" }
        var cut = String(text[..<end.upperBound])
        // A `>` inside an unfinished attribute value is not the end of a tag: go back to the tag before it.
        if let open = cut.range(of: "<", options: .backwards), cut[open.lowerBound...].filter({ $0 == "\"" }).count % 2 == 1 {
            cut = String(cut[..<open.lowerBound])
            if let previous = cut.range(of: ">", options: .backwards) { cut = String(cut[..<previous.upperBound]) } else { return "" }
        }
        return cut
    }

    /// The side panel's width when it opens for a drawing: half the window when the window is narrower than 1200 px.
    public static func panelWidth(window: Double, current: Double) -> Double {
        window < narrowWindow ? (window / 2).rounded() : current
    }

    /// The once-per-request rule (§0): the tab opens on the first streamed bytes of a frame, even after the user closed
    /// the panel earlier in the session, but only once per request; closed during that request, it stays closed.
    public struct Opener: Equatable, Sendable {
        public private(set) var request: UUID?
        public private(set) var opened = false
        public private(set) var closed = false
        public init() {}

        /// A frame started streaming in this request: true when the panel should open now.
        public mutating func drawing(request id: UUID) -> Bool {
            if request != id { request = id; opened = false; closed = false }
            guard !opened, !closed else { return false }
            opened = true
            return true
        }

        /// The user closed the panel during this request.
        public mutating func userClosed(request id: UUID?) {
            guard let id, id == request else { return }
            closed = true
        }
    }

    /// True for a tool row that writes a frame: its label reads Drawing and then Drew.
    public static func isFrameWrite(tool: String, path: String) -> Bool {
        guard ["write_file", "create_file", "replace_file", "edit_file", "apply_edits"].contains(tool) else { return false }
        let clean = DesignState.normalize(path)
        return DesignState.isFramePath(clean, root: "design") || DesignState.isFramePath(clean, root: "designs")
    }
}

// MARK: checked frames (§1)

/// What Mason saw of one frame, from view_design, and what the model concluded (its verdict).
public struct DesignFrameCheck: Codable, Equatable, Sendable {
    /// The design state's tick at the last write and the last look; nil for never.
    public var written: Int?
    public var viewed: Int?
    /// When the last look was, for `From Mason's last look, 3:44 PM`.
    public var viewedAt: Date?
    public var overflow: [String] = []
    public var console: [String] = []
    public var blocked: [String] = []
    public var offSystem: [String] = []
    public var missingLinks: [String] = []
    /// The model's verdict: empty for ok, else its issues; nil when it gave none.
    public var verdict: [String]?
    public var sawPicture = false
    /// Presentation only, excluded from CodingKeys.
    public var activity: String?

    public init() {}

    enum CodingKeys: String, CodingKey { case written, viewed, viewedAt, overflow, console, blocked, offSystem, missingLinks, verdict, sawPicture }
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        written = try c.decodeIfPresent(Int.self, forKey: .written)
        viewed = try c.decodeIfPresent(Int.self, forKey: .viewed)
        viewedAt = try c.decodeIfPresent(Date.self, forKey: .viewedAt)
        overflow = try c.decodeIfPresent([String].self, forKey: .overflow) ?? []
        console = try c.decodeIfPresent([String].self, forKey: .console) ?? []
        blocked = try c.decodeIfPresent([String].self, forKey: .blocked) ?? []
        offSystem = try c.decodeIfPresent([String].self, forKey: .offSystem) ?? []
        missingLinks = try c.decodeIfPresent([String].self, forKey: .missingLinks) ?? []
        verdict = try c.decodeIfPresent([String].self, forKey: .verdict)?.flatMap(DesignChecks.verdict)
        sawPicture = try c.decodeIfPresent(Bool.self, forKey: .sawPicture) ?? false
    }

    public enum Caption: Equatable, Sendable { case checked, issues(Int), notChecked }

    /// Viewed after the last write.
    public var lookedAfterWrite: Bool {
        guard let viewed else { return false }
        return written.map { viewed > $0 } ?? true
    }

    /// The open issues: overflow, console errors, off-system values, missing links and the verdict's issues.
    public var issues: [String] {
        guard lookedAfterWrite else { return [] }
        return overflow + console.filter { $0.lowercased().hasPrefix("error") } + offSystem.map { DesignWords.offSystem([$0]) } + missingLinks + (verdict ?? [])
    }

    public var caption: Caption {
        guard activity == nil, lookedAfterWrite else { return .notChecked }
        let open = issues.count
        return open == 0 ? .checked : .issues(open)
    }

    public var captionText: String {
        if let activity { return activity }
        switch caption {
        case .checked: return DesignWords.checked
        case .issues(let count): return DesignWords.issues(count)
        case .notChecked: return viewed == nil ? DesignWords.notChecked : "Needs recheck"
        }
    }
}

public enum DesignChecks {
    /// A run (or the user) wrote a frame: it is not checked until it is looked at again.
    public static func wrote(_ session: inout Session, _ path: String) {
        let clean = DesignState.normalize(path)
        var state = session.designState
        state.tick += 1
        var check = state.checks[clean] ?? DesignFrameCheck()
        check.written = state.tick
        state.checks[clean] = check
        session.designState = state
    }

    /// view_design looked at a frame: what it saw, and the model's verdict (`ok`, or issues one per line).
    public static func viewed(_ session: inout Session, view: DesignView, verdict: String?, at: Date = Date()) {
        var state = session.designState
        state.tick += 1
        var check = state.checks[view.path] ?? DesignFrameCheck()
        check.viewed = state.tick
        check.viewedAt = at
        check.overflow = view.overflow
        check.console = view.console
        check.blocked = view.blocked
        check.offSystem = view.offSystem
        check.missingLinks = view.missingLinks
        check.sawPicture = view.picture != nil
        check.verdict = verdict.map(DesignChecks.verdict)
        state.checks[view.path] = check
        session.designState = state
    }

    /// Ignore inspection intent and clean status lines, retaining findings in mixed lists.
    public static func verdict(_ text: String) -> [String] {
        let status = #"^(?:(?:ok|looks good|no issues(?: found)?|all clear|fixed|resolved)[.!]?|(?:re-?checking|checking|verifying|inspecting)\b(?!.*(?:[:;]|\b(?:but|still|failed|broken|missing|overflows?|clipped)\b)).*)$"#
        return text.components(separatedBy: "\n").compactMap { line in
            let item = line.trimmingCharacters(in: .whitespacesAndNewlines)
                .replacingOccurrences(of: #"^(?:[-*•]+|\d+[.)])\s*"#, with: "", options: .regularExpression)
            return item.isEmpty || item.range(of: status, options: [.regularExpression, .caseInsensitive]) != nil ? nil : item
        }
    }

    public static func generating(_ session: Session) -> Bool {
        session.state == "Running" || session.state == "Awaiting review"
    }

    /// Project transient activity and the current destinations onto the last inspection.
    public static func caption(_ session: Session?, frame: String, workspace: Workspace? = nil, activity: Activity? = nil) -> DesignFrameCheck? {
        guard let session else { return nil }
        let path = DesignState.normalize(frame)
        var check = session.design?.checks[path]
        if generating(session) {
            check?.missingLinks = []
            if let step = activity ?? session.activities.last, step.state == .running, DesignState.normalize(step.subject) == path {
                if step.tool == "view_design" {
                    if check == nil { check = DesignFrameCheck() }
                    check?.activity = "Checking…"
                } else if ["write_file", "edit_file"].contains(step.tool), var prior = check {
                    prior.activity = prior.issues.isEmpty ? "Updating…" : "Fixing…"
                    check = prior
                }
            }
        } else if check?.missingLinks.isEmpty == false, let workspace, let source = try? workspace.read(path) {
            check?.missingLinks = DesignLinks.missing(source, from: path, workspace: workspace)
        }
        return check
    }

    /// At most one follow-up, only after an inspection and another edit.
    public static func needsLook(_ session: Session, workspace: Workspace, asked: [String: Int]) -> [String] {
        guard let turn = session.turns.last, !turn.undone else { return [] }
        let root = DesignState.root(workspace)
        var found: [String] = []
        for change in turn.changes where !change.deleted && DesignState.isFramePath(change.path, root: root) && workspace.exists(change.path) {
            let check = session.design?.checks[change.path]
            guard check?.lookedAfterWrite != true else { continue }
            if let previous = asked[change.path], (check?.viewed ?? 0) <= previous { continue }
            if !found.contains(change.path) { found.append(change.path) }
        }
        return found
    }
}

// MARK: off-system values and links (§4, §8)

public enum DesignSystemCheck {
    /// A CSS colour as #rrggbb, or nil for a transparent or unreadable one.
    public static func hex(_ value: String) -> String? {
        let v = value.trimmingCharacters(in: .whitespaces).lowercased()
        if let m = Rx.first(#"^#([0-9a-f]{3,8})$"#, in: v) {
            var digits = m[1]
            if digits.count == 3 || digits.count == 4 { digits = digits.map { "\($0)\($0)" }.joined() }
            if digits.count == 8 { if digits.suffix(2) == "00" { return nil }; digits = String(digits.prefix(6)) }
            return digits.count == 6 ? "#" + digits : nil
        }
        if let m = Rx.first(#"^rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)(?:[\s,/]+([\d.]+%?))?\s*\)$"#, in: v) {
            if !m[4].isEmpty { let alpha = m[4].hasSuffix("%") ? (Double(m[4].dropLast()) ?? 100) / 100 : (Double(m[4]) ?? 1); if alpha == 0 { return nil } }
            let parts = [m[1], m[2], m[3]].map { max(0, min(255, Int(bounded: (Double($0) ?? 0).rounded()))) }
            return String(format: "#%02x%02x%02x", parts[0], parts[1], parts[2])
        }
        return nil
    }

    /// The design system's colours (as #rrggbb) and font families, with var() references followed.
    public static func palette(_ tokens: [DesignToken]) -> (colors: Set<String>, fonts: Set<String>) {
        var values: [String: String] = [:]
        for token in tokens { values[token.name] = token.value }
        func resolve(_ value: String, depth: Int = 0) -> String {
            guard depth < 8, let m = Rx.first(#"var\(\s*(--[A-Za-z0-9_-]+)\s*(?:,\s*([^)]*))?\)"#, in: value) else { return value }
            let inner = values[m[1]] ?? m[2]
            return resolve(value.replacingOccurrences(of: m[0], with: inner), depth: depth + 1)
        }
        var colors: Set<String> = [], fonts: Set<String> = []
        for token in tokens {
            let value = resolve(token.value)
            if let color = hex(value) { colors.insert(color) }
            for found in Rx.matches(#"#[0-9a-fA-F]{3,8}\b|rgba?\([^)]*\)"#, in: value) { if let color = hex(found[0]) { colors.insert(color) } }
            let name = token.name.lowercased()
            if name.contains("font"), !name.contains("size"), !name.contains("weight") {
                for family in families(value) { fonts.insert(family) }
            }
        }
        return (colors, fonts)
    }

    /// The families of a font-family value, lowercased and unquoted, generic families left out.
    public static func families(_ value: String) -> [String] {
        value.split(separator: ",").map { $0.trimmingCharacters(in: CharacterSet(charactersIn: " \"'")).lowercased() }
            .filter { !$0.isEmpty && !generic($0) }
    }

    static func generic(_ family: String) -> Bool {
        ["serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "emoji", "math", "fangsong", "inherit", "initial", "unset"].contains(family)
            || family.hasPrefix("ui-") || family.hasPrefix("-apple-system") || family.hasPrefix("blinkmacsystemfont")
    }

    /// Colours and fonts the frame uses that the system does not have: `#ff4d9d (2 elements)`, `font Comic Sans`.
    /// `colors` and `fonts` count the elements using each value. Nothing is reported without a design system.
    public static func offSystem(colors: [String: Int], fonts: [String: Int], tokens: [DesignToken]) -> [String] {
        guard !tokens.isEmpty else { return [] }
        let system = palette(tokens)
        var found: [String] = []
        var counted: [String: Int] = [:], order: [String] = []
        for (value, count) in colors {
            guard let color = hex(value), !system.colors.contains(color) else { continue }
            if counted[color] == nil { order.append(color) }
            counted[color, default: 0] += count
        }
        for color in order.sorted(by: { (counted[$0] ?? 0, $1) > (counted[$1] ?? 0, $0) }) {
            let count = counted[color] ?? 0
            found.append("\(color) (\(count) \(count == 1 ? "element" : "elements"))")
        }
        if !system.fonts.isEmpty {
            var shown: Set<String> = []
            for (value, _) in fonts.sorted(by: { $0.value > $1.value }) {
                guard let first = value.split(separator: ",").first.map({ $0.trimmingCharacters(in: CharacterSet(charactersIn: " \"'")) }), !first.isEmpty,
                      !generic(first.lowercased()), !families(value).contains(where: system.fonts.contains), shown.insert(first.lowercased()).inserted else { continue }
                found.append("font \(first)")
            }
        }
        return found
    }

    /// The same from the frame's source, for when no browser can draw it: each colour and font-family it writes.
    public static func offSystem(source: String, tokens: [DesignToken]) -> [String] {
        var colors: [String: Int] = [:], fonts: [String: Int] = [:]
        let text = source.replacingOccurrences(of: #"--[A-Za-z0-9_-]+\s*:[^;}]*"#, with: "", options: .regularExpression)
        for match in Rx.matches(#"#[0-9a-fA-F]{6}\b|#[0-9a-fA-F]{3}\b|rgba?\([^)]*\)"#, in: text) { colors[match[0], default: 0] += 1 }
        for match in Rx.matches(#"font-family\s*:\s*([^;}"]+)"#, in: text, options: [.caseInsensitive]) where !match[1].contains("var(") { fonts[match[1].trimmingCharacters(in: .whitespaces), default: 0] += 1 }
        return offSystem(colors: colors, fonts: fonts, tokens: tokens)
    }
}

/// Links between frames (§8): the model writes normal links, Flow groups them by source, Play follows them, and
/// view_design reports the ones that point to no frame.
public enum DesignLinks {
    public struct Link: Equatable, Sendable {
        public var from: String
        /// The frame it points to, as a project path.
        public var to: String
        /// The link's text, for the arrow's label.
        public var label: String
        public var missing: Bool
    }

    /// The links in a frame's source to other frames: <a href> and location.href = '…', relative .html or .svg files.
    public static func targets(_ source: String, from path: String) -> [(to: String, label: String)] {
        let folder = (DesignState.normalize(path) as NSString).deletingLastPathComponent
        var found: [(String, String)] = []
        for match in Rx.matches(#"<a\b[^>]*\bhref\s*=\s*["']([^"']+)["'][^>]*>([\s\S]*?)</a>"#, in: source, options: [.caseInsensitive]) {
            if let target = resolve(match[1], folder: folder) { found.append((target, label(match[2]))) }
        }
        for match in Rx.matches(#"<(\w+)\b[^>]*\bonclick\s*=\s*["'][^"']*location(?:\.href)?\s*=\s*\\?['"]([^'"\\]+)\\?['"][^>]*>([\s\S]*?)</\1>"#, in: source, options: [.caseInsensitive]) {
            if let target = resolve(match[2], folder: folder) { found.append((target, label(match[3]))) }
        }
        var seen: Set<String> = []
        return found.filter { seen.insert($0.0).inserted }.map { (to: $0.0, label: $0.1) }
    }

    static func label(_ html: String) -> String {
        let text = html.replacingOccurrences(of: #"<[^>]+>"#, with: " ", options: .regularExpression)
            .replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
        return String(text.prefix(24))
    }

    /// A relative link to a page or picture file, as a project path; nil for anything else.
    public static func resolve(_ href: String, folder: String) -> String? {
        let bare = href.split(separator: "#").first.map(String.init)?.split(separator: "?").first.map(String.init) ?? ""
        guard !bare.isEmpty, !bare.contains(":"), !bare.hasPrefix("//"), ["html", "htm", "svg"].contains((bare as NSString).pathExtension.lowercased()) else { return nil }
        let joined = bare.hasPrefix("/") ? String(bare.dropFirst()) : (folder.isEmpty ? bare : folder + "/" + bare)
        var parts: [String] = []
        for part in joined.split(separator: "/").map(String.init) {
            if part == "." { continue }
            if part == ".." { if parts.isEmpty { return nil }; parts.removeLast(); continue }
            parts.append(part)
        }
        return parts.joined(separator: "/")
    }

    /// `Link to checkout.html: no such frame` for each link of a frame that points to no frame.
    public static func missing(_ source: String, from path: String, workspace: Workspace) -> [String] {
        let root = DesignState.root(workspace)
        return targets(source, from: path).filter { !workspace.exists($0.to) || !DesignState.isFramePath($0.to, root: root) }
            .map { DesignWords.missingLink(DesignState.name(of: $0.to)) }
    }

    /// Every link between frames, for Flow; a link to no frame is marked missing.
    public static func graph(_ state: DesignState, workspace: Workspace, generating: Bool = false, drawing: Set<String> = []) -> [Link] {
        var links: [Link] = []
        for frame in state.frames where frame.variantOf == nil && !drawing.contains(frame.path) {
            guard let source = try? workspace.read(frame.path) else { continue }
            for target in targets(source, from: frame.path) where target.to != frame.path {
                let missing = state.frame(target.to) == nil
                if drawing.contains(target.to) || (missing && (generating || !drawing.isEmpty)) { continue }
                links.append(Link(from: frame.path, to: target.to, label: target.label, missing: missing))
            }
        }
        return links
    }
}

/// Play (§8): the start frame full size; links move between frames; Back and Esc leave.
public enum DesignPlay {
    /// home.html (or index.html) at the top of design/, else the first page.
    public static func start(_ state: DesignState) -> DesignFrame? {
        let pages = state.frames.filter { $0.variantOf == nil }
        for name in ["home.html", "index.html", "home.svg"] { if let frame = pages.first(where: { $0.name == name }) { return frame } }
        return pages.first { $0.kind == .page } ?? pages.first
    }

    /// The frame a clicked link opens, or nil when it is not a frame.
    public static func follow(_ href: String, from path: String, state: DesignState) -> String? {
        let folder = (DesignState.normalize(path) as NSString).deletingLastPathComponent
        guard let target = DesignLinks.resolve(href, folder: folder) else { return nil }
        return state.frame(target)?.path
    }

    /// Where Play is: the frames visited, Back goes to the one before.
    public struct Trail: Equatable, Sendable {
        public private(set) var frames: [String]
        public init(start: String) { frames = [start] }
        public var current: String { frames.last ?? "" }
        public mutating func go(_ frame: String) { if frames.last != frame { frames.append(frame) } }
        /// Back: the previous frame, or nil to leave Play.
        public mutating func back() -> String? {
            guard frames.count > 1 else { return nil }
            frames.removeLast()
            return frames.last
        }
        /// `home → shop → sign-in`.
        public var line: String { frames.map { (DesignState.name(of: $0) as NSString).deletingPathExtension }.joined(separator: " → ") }
    }

    /// The script Play runs in the frame: a click on a link posts {kind:"follow", href} instead of navigating.
    public static let script = #"""
        (function () {
          if (window.__masonPlay) return; window.__masonPlay = true;
          function post(m) { try { window.webkit.messageHandlers.mason.postMessage(JSON.stringify(m)); } catch (e) {} }
          document.addEventListener('click', function (event) {
            var a = event.target.closest ? event.target.closest('a[href],[onclick]') : null;
            if (!a) return;
            var href = a.getAttribute('href');
            if (!href) { var m = /location(?:\.href)?\s*=\s*['"]([^'"]+)['"]/.exec(a.getAttribute('onclick') || ''); href = m ? m[1] : ''; }
            if (!href) return;
            event.preventDefault(); event.stopPropagation();
            post({ kind: 'follow', href: href });
          }, true);
        })();
        """#
}

// MARK: versions (§5)

/// Versions of each frame in `.mason/design-versions/<frame path with / as __>/`: `<yyyyMMdd-HHmmss-fff>-<mason|you>.html`
/// (or .svg) and `index.json`, an array of {file, at, who, request, name}. The same format on every platform.
public enum DesignVersions {
    public static let folder = ".mason/design-versions"
    /// The newest versions kept per frame; named versions are never pruned.
    public static let kept = 50

    public struct Entry: Codable, Equatable, Sendable, Identifiable {
        public var file: String
        public var at: Date
        /// "mason" or "you".
        public var who: String
        /// The request's title, or "".
        public var request: String
        public var name: String?
        public var id: String { file }

        public init(file: String, at: Date, who: String, request: String, name: String?) { self.file = file; self.at = at; self.who = who; self.request = request; self.name = name }

        enum CodingKeys: String, CodingKey { case file, at, who, request, name }
        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            file = try c.decode(String.self, forKey: .file)
            let text = try c.decode(String.self, forKey: .at)
            guard let date = DesignVersions.date(text) else { throw DecodingError.dataCorruptedError(forKey: .at, in: c, debugDescription: "Not an ISO-8601 time") }
            at = date
            who = try c.decodeIfPresent(String.self, forKey: .who) ?? "mason"
            request = try c.decodeIfPresent(String.self, forKey: .request) ?? ""
            name = try c.decodeIfPresent(String.self, forKey: .name)
        }
        public func encode(to encoder: Encoder) throws {
            var c = encoder.container(keyedBy: CodingKeys.self)
            try c.encode(file, forKey: .file)
            try c.encode(DesignVersions.iso(at), forKey: .at)
            try c.encode(who, forKey: .who)
            try c.encode(request, forKey: .request)
            // Written as null when there is no name, as the other platforms do.
            if let name { try c.encode(name, forKey: .name) } else { try c.encodeNil(forKey: .name) }
        }
    }

    /// The folder of one frame's versions: design/home.html → .mason/design-versions/design__home.html.
    public static func folder(for frame: String) -> String { folder + "/" + DesignState.normalize(frame).replacingOccurrences(of: "/", with: "__") }

    static func iso(_ date: Date) -> String {
        let format = ISO8601DateFormatter()
        format.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        format.timeZone = TimeZone(identifier: "UTC")
        return format.string(from: date)
    }

    static func date(_ text: String) -> Date? {
        let format = ISO8601DateFormatter()
        format.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let date = format.date(from: text) { return date }
        format.formatOptions = [.withInternetDateTime]
        return format.date(from: text)
    }

    /// `yyyyMMdd-HHmmss-fff`, in UTC.
    public static func stamp(_ date: Date) -> String {
        let format = DateFormatter()
        format.locale = Locale(identifier: "en_US_POSIX")
        format.timeZone = TimeZone(identifier: "UTC")
        format.dateFormat = "yyyyMMdd-HHmmss-SSS"
        return format.string(from: date)
    }

    /// Where a frame's versions are, or one of the files there. A link that came with the project must not lead Mason out of it.
    static func url(_ workspace: Workspace, _ frame: String, _ file: String = "") throws -> URL {
        try workspace.resolve(folder(for: frame) + (file.isEmpty ? "" : "/" + file))
    }

    static func index(_ workspace: Workspace, _ frame: String) throws -> SavedFile<[Entry]> { SavedFile(try url(workspace, frame, "index.json")) }

    /// A name `save` gives. The list lies in the project, and what else it names is not Mason's to open or to delete.
    static func isVersion(_ file: String) -> Bool {
        file.range(of: #"\A[0-9]{8}-[0-9]{6}-[0-9]{3}-(you|mason)\.(html|svg)\z"#, options: .regularExpression) != nil
    }

    /// A frame's versions, newest first.
    public static func list(_ workspace: Workspace, frame: String) -> [Entry] {
        let entries = (try? index(workspace, frame).read()) ?? []
        return entries.filter { isVersion($0.file) }.sorted { ($0.at, $0.file) > ($1.at, $1.file) }
    }

    static func store(_ workspace: Workspace, frame: String, _ entries: [Entry]) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try index(workspace, frame).write(encoder.encode(entries.sorted { ($0.at, $0.file) > ($1.at, $1.file) }))
    }

    /// A version's text.
    public static func content(_ workspace: Workspace, frame: String, file: String) -> String? {
        guard isVersion(file) else { return nil }
        return try? String(contentsOf: url(workspace, frame, file), encoding: .utf8)
    }

    /// Saves a version of a frame; the same text as the newest version is not saved again. Prunes to the 50 newest,
    /// named versions kept. Returns the new entry, or nil when nothing was saved.
    @discardableResult
    public static func save(_ workspace: Workspace, frame: String, content text: String, who: String, request: String, at: Date = Date()) -> Entry? {
        let path = DesignState.normalize(frame)
        var entries = list(workspace, frame: path)
        if let newest = entries.first, content(workspace, frame: path, file: newest.file) == text { return nil }
        let ext = (path as NSString).pathExtension.lowercased() == "svg" ? "svg" : "html"
        var moment = at, file = stamp(moment) + "-\(who).\(ext)"
        while entries.contains(where: { $0.file == file }) { moment = moment.addingTimeInterval(0.001); file = stamp(moment) + "-\(who).\(ext)" }
        do {
            let folder = try url(workspace, path)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            try Data(text.utf8).write(to: folder.appendingPathComponent(file), options: .atomic)
            let entry = Entry(file: file, at: moment, who: who, request: String(request.prefix(200)), name: nil)
            entries.insert(entry, at: 0)
            entries = prune(entries, folder: folder)
            try store(workspace, frame: path, entries)
            return entry
        } catch { return nil }
    }

    /// The 50 newest, and every named one; the files of the rest are removed.
    static func prune(_ entries: [Entry], folder: URL) -> [Entry] {
        let sorted = entries.sorted { ($0.at, $0.file) > ($1.at, $1.file) }
        var keep: [Entry] = []
        for (index, entry) in sorted.enumerated() {
            if index < kept || entry.name != nil { keep.append(entry) } else { unlink(folder.appendingPathComponent(entry.file).path) }
        }
        return keep
    }

    /// Name this version: a named version is never pruned.
    public static func name(_ workspace: Workspace, frame: String, file: String, name: String) throws {
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard (1...80).contains(clean.count) else { throw MasonError("Name the version in 1–80 characters.") }
        var entries = list(workspace, frame: frame)
        guard let index = entries.firstIndex(where: { $0.file == file }) else { throw MasonError("That version is no longer there.") }
        entries[index].name = clean
        try store(workspace, frame: frame, entries)
    }

    /// Restore: writes the version back as the user's change, so Changes, Undo and the model are told (§5).
    public static func restore(_ session: inout Session, workspace: Workspace, frame: String, file: String) throws {
        let path = DesignState.normalize(frame)
        guard let text = content(workspace, frame: path, file: file), let entry = list(workspace, frame: path).first(where: { $0.file == file }) else {
            throw MasonError("That version is no longer there.")
        }
        let before = try DesignRecord.read(workspace, [path])
        try workspace.write(path, text)
        let label = entry.name ?? ((entry.who == "you" ? "You" : "Mason") + " · " + DesignVersions.time(entry.at))
        let note = "Restored \(DesignState.name(of: path)) to the version “\(label)”"
        if !DesignRecord.record(&session, workspace: workspace, before: before, paths: [path], note: note).isEmpty {
            DesignRecord.tell(&session, "Restored \(path) to an earlier version (\(label))")
        }
    }

    /// `3:42 PM`, in the person's own clock.
    public static func time(_ date: Date) -> String {
        let format = DateFormatter()
        format.timeStyle = .short
        format.dateStyle = .none
        return format.string(from: date)
    }

    /// `You · 3:51 PM` or `Mason · 3:42 PM`.
    public static func caption(_ entry: Entry) -> String { (entry.who == "you" ? "You" : "Mason") + " · " + time(entry.at) }
}

// MARK: select and adjust (§3)

/// One property changed on one element with Select, pending until sent.
public struct DesignAdjustment: Codable, Equatable, Sendable, Identifiable {
    public var id = UUID()
    public var frame: String
    /// The element's selector, as the frame script names it, and the short name people read (`a.cta`).
    public var selector: String
    public var label: String
    public var tag: String
    public var elementId: String?
    /// The element's text, its first 80 characters.
    public var text: String
    /// The CSS property: font-size, background-color…
    public var property: String
    public var old: String
    public var new: String
    /// The token the new value uses (`--color-accent`), when one was chosen.
    public var token: String?

    public init(frame: String, selector: String, label: String, tag: String, elementId: String? = nil, text: String, property: String, old: String, new: String, token: String? = nil) {
        self.frame = DesignState.normalize(frame); self.selector = selector; self.label = label; self.tag = tag.lowercased(); self.elementId = elementId
        self.text = String(text.prefix(80)); self.property = property; self.old = old; self.new = new; self.token = token
    }

    /// The value written: the token as var(--name) when one was chosen.
    public var written: String { token.map { "var(\($0))" } ?? new }
    /// What people read for the new value: the token's name, or the value.
    public var shown: String { token ?? new }
}

/// An element the Select tool picked: where it is in the frame, its computed values and the tokens they come from.
public struct DesignSelection: Equatable, Sendable {
    public var selector: String
    public var label: String
    public var tag: String
    public var elementId: String
    public var text: String
    /// The computed value of each property in the Properties column.
    public var styles: [String: String]
    /// The token each property's value comes from, when its rule says var(--name).
    public var tokens: [String: String]
    public var x: Double, y: Double, w: Double, h: Double

    public init(selector: String, label: String, tag: String, elementId: String = "", text: String = "", styles: [String: String] = [:],
                tokens: [String: String] = [:], x: Double = 0, y: Double = 0, w: Double = 0, h: Double = 0) {
        self.selector = selector; self.label = label; self.tag = tag; self.elementId = elementId; self.text = text
        self.styles = styles; self.tokens = tokens; self.x = x; self.y = y; self.w = w; self.h = h
    }

    init?(object: [String: Any]) {
        guard let selector = object["selector"] as? String, !selector.isEmpty, selector.count <= 1000 else { return nil }
        func string(_ key: String, _ limit: Int = 200) -> String { String((object[key] as? String ?? "").prefix(limit)) }
        func number(_ key: String) -> Double { (object[key] as? NSNumber)?.doubleValue ?? 0 }
        func map(_ key: String) -> [String: String] {
            (object[key] as? [String: Any] ?? [:]).reduce(into: [:]) { if let value = $1.value as? String, DesignAdjust.properties.contains($1.key) { $0[$1.key] = String(value.prefix(200)) } }
        }
        self.init(selector: selector, label: string("label", 80), tag: string("tag", 20), elementId: string("id", 80), text: string("text", 80),
                  styles: map("styles"), tokens: map("tokens"), x: number("x"), y: number("y"), w: number("w"), h: number("h"))
    }

    /// `a.cta · 122×48`
    public var title: String { "\(label) · \(Int(bounded: w.rounded()))×\(Int(bounded: h.rounded()))" }

    /// An adjustment of one property of this element.
    public func adjustment(frame: String, property: String, new: String, token: String? = nil, old: String? = nil) -> DesignAdjustment {
        DesignAdjustment(frame: frame, selector: selector, label: label, tag: tag, elementId: elementId.isEmpty ? nil : elementId, text: text,
                         property: property, old: old ?? styles[property] ?? "", new: new, token: token)
    }
}

public enum DesignAdjust {
    /// The Properties column (§3): its groups and their CSS properties, as labelled on the board.
    public static let groups: [(title: String, rows: [(label: String, property: String)])] = [
        ("TEXT", [("Font", "font-family"), ("Size", "font-size"), ("Weight", "font-weight"), ("Line height", "line-height"), ("Colour", "color")]),
        ("BOX", [("Width", "width"), ("Height", "height"), ("Padding", "padding"), ("Margin", "margin"), ("Gap", "gap"), ("Radius", "border-radius"),
                 ("Border", "border"), ("Background", "background-color"), ("Shadow", "box-shadow"), ("Opacity", "opacity")]),
        ("LAYOUT", [("Display", "display"), ("Direction", "flex-direction"), ("Align", "align-items"), ("Justify", "justify-content")]),
    ]

    /// Every property Select reads.
    public static var properties: [String] { groups.flatMap { $0.rows.map(\.property) } }

    /// Adds or changes one pending adjustment: the same element and property again keeps the first old value; back to
    /// the old value removes it.
    public static func set(_ list: inout [DesignAdjustment], _ change: DesignAdjustment) {
        if let index = list.firstIndex(where: { $0.frame == change.frame && $0.selector == change.selector && $0.property == change.property }) {
            var merged = change
            merged.id = list[index].id
            merged.old = list[index].old
            list.remove(at: index)
            if merged.written == merged.old { return }
            list.append(merged)
        } else if change.written != change.old {
            list.append(change)
        }
    }

    /// Undo: the latest adjustment goes.
    @discardableResult
    public static func undo(_ list: inout [DesignAdjustment]) -> DesignAdjustment? { list.popLast() }

    /// The bar's words: `3 adjustments · home.html`, or `3 adjustments · 2 frames`.
    public static func bar(_ list: [DesignAdjustment]) -> String {
        let frames = list.reduce(into: [String]()) { if !$0.contains($1.frame) { $0.append($1.frame) } }
        return DesignWords.adjustments(list.count, frame: frames.count == 1 ? DesignState.name(of: frames[0]) : "\(frames.count) frames")
    }

    /// The element as people read it: `a.cta “Start free”`.
    public static func element(_ change: DesignAdjustment) -> String {
        change.label + (change.text.isEmpty ? "" : " “\(change.text)”")
    }

    /// What Send to Mason sends (§3): each element (selector and text) and each property `old → new`; the pictures of each
    /// element before and after go with it.
    public static func request(_ list: [DesignAdjustment]) -> String {
        var lines = ["Make these adjustments from the Design tab in the source, using the design system's tokens where they exist. The pictures show each element before and after."]
        var frames: [String] = []
        for change in list where !frames.contains(change.frame) { frames.append(change.frame) }
        for frame in frames {
            lines.append("")
            lines.append("On \(frame):")
            var elements: [String] = []
            for change in list where change.frame == frame && !elements.contains(change.selector) { elements.append(change.selector) }
            for selector in elements {
                let changes = list.filter { $0.frame == frame && $0.selector == selector }
                guard let first = changes.first else { continue }
                lines.append("- \(element(first)) (selector `\(selector)`): " + changes.map { "\($0.property) \($0.old) → \($0.shown)" }.joined(separator: "; "))
            }
        }
        return lines.joined(separator: "\n")
    }

    /// Apply myself (§3): simple cases written straight to the frame as inline styles (a token as var()). Counts as the
    /// user's change: Changes, Undo and the model are told. Returns the adjustments left, which could not be placed.
    public static func applyMyself(_ session: inout Session, workspace: Workspace) throws -> [DesignAdjustment] {
        let list = session.designState.adjustments
        guard !list.isEmpty else { return [] }
        var left: [DesignAdjustment] = []
        var frames: [String] = []
        for change in list where !frames.contains(change.frame) { frames.append(change.frame) }
        for frame in frames {
            guard var source = try? workspace.read(frame) else { left += list.filter { $0.frame == frame }; continue }
            let before: [String: String?] = [frame: source]
            var told: [String] = []
            var elements: [String] = []
            for change in list where change.frame == frame && !elements.contains(change.selector) { elements.append(change.selector) }
            for selector in elements {
                let changes = list.filter { $0.frame == frame && $0.selector == selector }
                guard let first = changes.first, let range = DesignSource.openingTag(in: source, tag: first.tag, id: first.elementId, text: first.text) else { left += changes; continue }
                let tag = String(source[range])
                source.replaceSubrange(range, with: DesignSource.withStyle(tag, changes.map { ($0.property, $0.written) }))
                for change in changes { told.append("Set \(change.property) of \(element(change)) in \(frame) to \(change.shown) (was \(change.old))") }
            }
            guard !told.isEmpty else { continue }
            try workspace.write(frame, source)
            if !DesignRecord.record(&session, workspace: workspace, before: before, paths: [frame], note: "Adjusted \(DesignState.name(of: frame))").isEmpty {
                for line in told { DesignRecord.tell(&session, line) }
            }
        }
        var state = session.designState
        state.adjustments = left
        session.designState = state
        return left
    }
}

/// Finding an element's opening tag in a frame's source, and changing it, for Apply myself and Link to….
public enum DesignSource {
    /// The element's opening tag: by id, else the one tag of its kind whose text begins with the element's text.
    public static func openingTag(in source: String, tag: String, id: String?, text: String) -> Range<String.Index>? {
        let name = NSRegularExpression.escapedPattern(for: tag.lowercased())
        if let id, !id.isEmpty {
            let pattern = "<" + name + #"\b[^>]*\bid\s*=\s*["']"# + NSRegularExpression.escapedPattern(for: id) + #"["'][^>]*>"#
            let found = ranges(pattern, in: source)
            if found.count == 1 { return found[0] }
        }
        let wanted = squeeze(text)
        guard !wanted.isEmpty else { return nil }
        let probe = String(wanted.prefix(40))
        var matches: [Range<String.Index>] = []
        for range in ranges("<" + name + #"\b[^>]*>"#, in: source) {
            let after = String(source[range.upperBound...].prefix(4000))
            let shown = squeeze(after.replacingOccurrences(of: #"<[^>]*>"#, with: " ", options: .regularExpression)
                .replacingOccurrences(of: "&amp;", with: "&").replacingOccurrences(of: "&lt;", with: "<").replacingOccurrences(of: "&gt;", with: ">"))
            if shown.hasPrefix(probe) { matches.append(range) }
        }
        // The innermost match: an outer element of the same kind starts with the same text too.
        if matches.count == 1 { return matches[0] }
        return nil
    }

    static func squeeze(_ text: String) -> String {
        text.replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression).trimmingCharacters(in: .whitespaces)
    }

    static func ranges(_ pattern: String, in text: String) -> [Range<String.Index>] {
        guard let expression = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) else { return [] }
        return expression.matches(in: text, range: NSRange(text.startIndex..., in: text)).compactMap { Range($0.range, in: text) }
    }

    /// An opening tag with these style properties set in its style attribute, others kept.
    public static func withStyle(_ tag: String, _ properties: [(String, String)]) -> String {
        var declarations: [(String, String)] = []
        var rest = tag
        if let match = Rx.first(#"\sstyle\s*=\s*"([^"]*)""#, in: tag, options: [.caseInsensitive]) ?? Rx.first(#"\sstyle\s*=\s*'([^']*)'"#, in: tag, options: [.caseInsensitive]) {
            for part in match[1].split(separator: ";") {
                let pair = part.split(separator: ":", maxSplits: 1).map { $0.trimmingCharacters(in: .whitespaces) }
                if pair.count == 2, !pair[0].isEmpty { declarations.append((pair[0].lowercased(), pair[1])) }
            }
            rest = tag.replacingOccurrences(of: match[0], with: "")
        }
        for (property, value) in properties {
            if let index = declarations.firstIndex(where: { $0.0 == property }) { declarations[index].1 = value } else { declarations.append((property, value)) }
        }
        let style = " style=\"" + declarations.map { "\($0.0): \($0.1.replacingOccurrences(of: "\"", with: "'"))" }.joined(separator: "; ") + "\""
        return insert(style, into: rest)
    }

    /// An opening tag with an attribute set (replaced when it is there).
    public static func withAttribute(_ tag: String, name: String, value: String) -> String {
        let clean = value.replacingOccurrences(of: "\"", with: "&quot;")
        let pattern = #"\s"# + NSRegularExpression.escapedPattern(for: name) + #"\s*=\s*("[^"]*"|'[^']*'|[^\s>]+)"#
        let rest = tag.replacingOccurrences(of: pattern, with: "", options: [.regularExpression, .caseInsensitive])
        return insert(" \(name)=\"\(clean)\"", into: rest)
    }

    static func insert(_ attribute: String, into tag: String) -> String {
        var rest = tag
        if rest.hasSuffix("/>") { rest.removeLast(2); return rest.trimmingCharacters(in: .whitespaces) + attribute + " />" }
        if rest.hasSuffix(">") { rest.removeLast() }
        return rest + attribute + ">"
    }

    /// Link to… (§8): writes the link into the element as the user's change. A link gets href; any other element
    /// navigates on click, which Play follows too.
    public static func link(_ session: inout Session, workspace: Workspace, frame: String, tag: String, id: String?, text: String, label: String, to target: String) throws {
        let path = DesignState.normalize(frame)
        var source = try workspace.read(path)
        guard let range = openingTag(in: source, tag: tag, id: id, text: text) else {
            throw MasonError("Mason could not find that element in \(DesignState.name(of: path))'s source. Ask Mason to link it.")
        }
        let folder = (path as NSString).deletingLastPathComponent
        let to = DesignState.normalize(target)
        let href = relative(to, from: folder)
        let opening = String(source[range])
        let changed = tag.lowercased() == "a" ? withAttribute(opening, name: "href", value: href) : withAttribute(opening, name: "onclick", value: "location.href='\(href)'")
        let before = try DesignRecord.read(workspace, [path])
        source.replaceSubrange(range, with: changed)
        try workspace.write(path, source)
        if !DesignRecord.record(&session, workspace: workspace, before: before, paths: [path], note: "Linked \(label) on \(DesignState.name(of: path)) to \(DesignState.name(of: to))").isEmpty {
            DesignRecord.tell(&session, "Linked \(label)\(text.isEmpty ? "" : " “\(text)”") in \(path) to \(to)")
        }
    }

    /// A path relative to a folder: design/shop.html from design → shop.html.
    static func relative(_ path: String, from folder: String) -> String {
        let to = path.split(separator: "/").map(String.init), base = folder.split(separator: "/").map(String.init)
        var common = 0
        while common < base.count, common < to.count - 1, base[common] == to[common] { common += 1 }
        return (Array(repeating: "..", count: base.count - common) + to[common...]).joined(separator: "/")
    }
}

// MARK: drawing on a frame (§7)

/// One mark drawn over a frame: a pen stroke, an arrow or a box, in the frame's pixels, with the elements it touches.
public struct DesignMark: Codable, Equatable, Sendable, Identifiable {
    public enum Kind: String, Codable, Sendable { case pen, arrow, box }
    public var id = UUID()
    public var frame: String
    public var kind: Kind
    /// [x, y] points in the frame's own pixels.
    public var points: [[Double]]
    /// The mark in words, named by the frame's elements when it was drawn: `circle around .hero h1`.
    public var described: String?

    public init(frame: String, kind: Kind, points: [[Double]], described: String? = nil) {
        self.frame = DesignState.normalize(frame); self.kind = kind; self.points = points; self.described = described
    }

    /// The box around its points.
    public var bounds: (x: Double, y: Double, w: Double, h: Double) {
        let xs = points.compactMap(\.first), ys = points.compactMap { $0.count > 1 ? $0[1] : nil }
        guard let minX = xs.min(), let maxX = xs.max(), let minY = ys.min(), let maxY = ys.max() else { return (0, 0, 0, 0) }
        return (minX, minY, maxX - minX, maxY - minY)
    }

    /// A pen stroke goes around something when it has more than 4 points and ends within 35% of its box's diagonal of
    /// where it began.
    public var closed: Bool {
        guard kind == .pen, points.count > 4, let first = points.first, let last = points.last, first.count > 1, last.count > 1 else { return false }
        let size = hypot(bounds.w, bounds.h)
        return size > 0 && hypot(first[0] - last[0], first[1] - last[1]) < size * 0.35
    }
}

/// An element of a frame, as the frame script lists it for naming marks: selector, own text and box in CSS pixels.
public struct DesignMarkElement: Equatable, Sendable {
    public var selector: String
    public var text: String
    public var x: Double, y: Double, w: Double, h: Double
    public init(selector: String, text: String = "", x: Double, y: Double, w: Double, h: Double) {
        self.selector = selector; self.text = text; self.x = x; self.y = y; self.w = w; self.h = h
    }

    /// The frame script's list (`window.__masonDesign.elements()`), as WebKit or JSON hands it back.
    public static func list(_ value: Any?) -> [DesignMarkElement] {
        let items: [[String: Any]]
        if let array = value as? [[String: Any]] { items = array }
        else if let text = value as? String, let data = text.data(using: .utf8), let array = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] { items = array }
        else { return [] }
        func number(_ object: [String: Any], _ key: String) -> Double { (object[key] as? NSNumber)?.doubleValue ?? 0 }
        return items.prefix(3000).map { object in
            DesignMarkElement(selector: String((object["selector"] as? String ?? "").prefix(300)), text: String((object["text"] as? String ?? "").prefix(80)),
                              x: number(object, "x"), y: number(object, "y"), w: number(object, "w"), h: number(object, "h"))
        }
    }
}

public enum DesignMarks {
    /// The script that lists the frame's elements for naming a mark.
    public static let elementsScript = "window.__masonDesign ? window.__masonDesign.elements() : []"

    /// An element's name: its selector, or `an element`.
    static func named(_ element: DesignMarkElement) -> String { element.selector.isEmpty ? "an element" : element.selector }

    /// The element at a point: the smallest one whose box holds it.
    public static func element(at x: Double, _ y: Double, in elements: [DesignMarkElement]) -> DesignMarkElement? {
        var best: DesignMarkElement?
        for element in elements where !(x < element.x || y < element.y || x >= element.x + element.w || y >= element.y + element.h) {
            if best == nil || element.w * element.h < best!.w * best!.h { best = element }
        }
        return best
    }

    /// The element a box encloses: at least 70% of it inside and no more than 1.2× the box's area; one with text beats
    /// one without, then the largest; else the element at the box's centre.
    public static func enclosed(_ box: (x: Double, y: Double, w: Double, h: Double), in elements: [DesignMarkElement]) -> DesignMarkElement? {
        var best: DesignMarkElement?
        for element in elements {
            let w = min(box.x + box.w, element.x + element.w) - max(box.x, element.x)
            let h = min(box.y + box.h, element.y + element.h) - max(box.y, element.y)
            let inside = w > 0 && h > 0 ? w * h : 0
            let area = max(1, element.w * element.h)
            guard inside >= 0.7 * area, area <= box.w * box.h * 1.2 else { continue }
            if let current = best {
                let better = element.text.isEmpty == current.text.isEmpty ? area > current.w * current.h : !element.text.isEmpty
                if better { best = element }
            } else { best = element }
        }
        return best ?? element(at: box.x + box.w / 2, box.y + box.h / 2, in: elements)
    }

    /// One mark in words (§7), named by the frame's elements.
    public static func describe(_ mark: DesignMark, elements: [DesignMarkElement]) -> String {
        let box = mark.bounds
        let corner = "\(Int(bounded: box.x)),\(Int(bounded: box.y))"
        switch mark.kind {
        case .arrow:
            let first = mark.points.first ?? [0, 0], last = mark.points.last ?? [0, 0]
            let from = element(at: first[0], first.count > 1 ? first[1] : 0, in: elements)
            let to = element(at: last[0], last.count > 1 ? last[1] : 0, in: elements)
            if let from, let to, from != to { return "arrow from \(named(from)) to \(named(to))" }
            if let to { return "arrow pointing at \(named(to))" }
            return "arrow to \(Int(bounded: last[0])),\(Int(bounded: last.count > 1 ? last[1] : 0))"
        case .box:
            return enclosed(box, in: elements).map { "box around \(named($0))" } ?? "box at \(corner)"
        case .pen:
            if mark.closed { return enclosed(box, in: elements).map { "circle around \(named($0))" } ?? "circle at \(corner)" }
            return element(at: box.x + box.w / 2, box.y + box.h / 2, in: elements).map { "line over \(named($0))" } ?? "line at \(corner)"
        }
    }

    /// The words kept with the mark, or worked out with no elements.
    public static func describe(_ mark: DesignMark) -> String { mark.described ?? describe(mark, elements: []) }

    /// What the next request gets (§7): `The user drew on design/home.html: circle around .hero h1; arrow from .cta to .footer.`
    public static func request(_ marks: [DesignMark]) -> String {
        var frames: [String] = []
        for mark in marks where !frames.contains(mark.frame) { frames.append(mark.frame) }
        return frames.map { frame in
            "The user drew on \(frame): " + marks.filter { $0.frame == frame }.map { describe($0) }.joined(separator: "; ") + "."
        }.joined(separator: "\n")
    }

    /// The chip's words: `Drawing · home.html`.
    public static func chip(_ marks: [DesignMark]) -> String? {
        guard let first = marks.first else { return nil }
        let frames = Set(marks.map(\.frame))
        return DesignWords.drawingChip(frames.count == 1 ? DesignState.name(of: first.frame) : "\(frames.count) frames")
    }

    /// The eraser: the marks within `reach` of a point go.
    public static func erase(_ marks: inout [DesignMark], frame: String, at point: (Double, Double), reach: Double = 12) {
        marks.removeAll { mark in
            mark.frame == frame && mark.points.contains { $0.count > 1 && hypot($0[0] - point.0, $0[1] - point.1) <= reach }
        }
    }

}

// MARK: a guided start (§6)

public struct DesignStartChoices: Equatable, Sendable {
    public var what: String
    public var look: String
    /// The system's name, or nil for none yet.
    public var system: String?
    /// Project paths of attached pictures and captures.
    public var references: [String]
    public init(what: String = DesignWords.whatChoices[0], look: String = DesignWords.finished, system: String? = nil, references: [String] = []) {
        self.what = what; self.look = look; self.system = system; self.references = references
    }
}

public enum DesignStart {
    /// What Send passes (§6): the choices first, then what the person wrote. It reads `Design …`, so it stays design work.
    public static func request(_ choices: DesignStartChoices, describe: String) -> String {
        let thing: String
        switch choices.what {
        case DesignWords.whatChoices[0]: thing = "a page"
        case DesignWords.whatChoices[1]: thing = "an app screen"
        case DesignWords.whatChoices[2]: thing = "slides"
        case DesignWords.whatChoices[3]: thing = "a logo or icon"
        default: thing = "something"
        }
        var lines = ["Design \(thing)."]
        lines.append("Look: " + (choices.look == DesignWords.sketch ? "Sketch (a rough wireframe in greys)." : "Finished."))
        lines.append("Design system: " + (choices.system.map { $0 + "." } ?? "none yet."))
        if !choices.references.isEmpty { lines.append("References: " + choices.references.joined(separator: ", ") + ".") }
        let text = describe.trimmingCharacters(in: .whitespacesAndNewlines)
        return lines.joined(separator: "\n") + (text.isEmpty ? "" : "\n\n" + text)
    }

    /// The CLI's short numbered prompt (§6): each question and its numbered answers.
    public static func questions(_ state: DesignState) -> [(title: String, options: [String])] {
        let systems = state.systems.map(\.name)
        return [(DesignWords.what, DesignWords.whatChoices), (DesignWords.look, DesignWords.lookChoices),
                (DesignWords.designSystem, systems.isEmpty ? [DesignWords.noneYet, DesignWords.makeOneFirst] : systems + [DesignWords.noneYet])]
    }

    /// `  What: 1 A page · 2 An app screen · …`.
    public static func line(_ question: (title: String, options: [String])) -> String {
        question.title + ": " + question.options.enumerated().map { "\($0.offset + 1) \($0.element)" }.joined(separator: " · ")
    }

    /// The answer a person typed: a number or the words; Enter takes the first. Nil when it matches nothing.
    public static func pick(_ typed: String, from options: [String]) -> String? {
        let answer = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        if answer.isEmpty { return options.first }
        if let number = Int(answer), (1...options.count).contains(number) { return options[number - 1] }
        return options.first { $0.lowercased() == answer.lowercased() } ?? options.first { $0.lowercased().hasPrefix(answer.lowercased()) }
    }

    /// Capture a page… (§6): a picture of a page on this computer, saved under design/assets/. Returns its path.
    public static func capture(_ workspace: Workspace, url: String) async throws -> String {
        guard let address = URL(string: url.trimmingCharacters(in: .whitespaces)), let host = address.host, ["http", "https"].contains(address.scheme?.lowercased() ?? "") else {
            throw MasonError("Give the page's address, such as http://localhost:5173/pricing.")
        }
        guard let browser = BrowserCheck.findBrowser() else { throw MasonError(DesignRender.noBrowser) }
        let slug = ((address.path as NSString).lastPathComponent.isEmpty || address.path == "/" ? host : (address.path as NSString).lastPathComponent)
            .lowercased().map { $0.isLetter || $0.isNumber ? String($0) : "-" }.joined().split(separator: "-").joined(separator: "-")
        let name = "design/assets/\(slug.isEmpty ? "page" : slug)-capture.png"
        let scratch = FileManager.default.temporaryDirectory.appendingPathComponent("mason-capture-" + UUID().uuidString + ".png")
        defer { BrowserCheck.removeIfPresent(scratch) }
        await BrowserCheck.capture(browser: browser, address: address.absoluteString, to: scratch)
        guard let data = try? Data(contentsOf: scratch), !data.isEmpty else { throw MasonError("The browser could not open \(url). Frames and captures load only pages on this computer.") }
        var path = name, number = 2
        while workspace.exists(path) { path = (name as NSString).deletingPathExtension + "-\(number).png"; number += 1 }
        try workspace.write(path, data: data)
        return path
    }
}

// MARK: a design system read from the code (§4)

/// The proposal the design-system skill writes to .mason/design-proposal/ when the system is read from the project;
/// the review keeps or drops each item, and Done writes only the kept ones to design/.
public enum DesignProposal {
    public static let folder = ".mason/design-proposal"
    public static var designFile: String { folder + "/DESIGN.md" }
    public static var tokensFile: String { folder + "/tokens.css" }

    public enum Group: String, CaseIterable, Sendable {
        case colours = "COLOURS", type = "TYPE", spacing = "SPACING", radius = "RADIUS AND SHADOW", components = "COMPONENTS"
    }

    public struct Item: Equatable, Sendable, Identifiable {
        public var id: String
        public var group: Group
        public var name: String
        /// The value (a token's), or the component's line.
        public var value: String
        /// The token's name, for token items.
        public var token: String?
    }

    public static func exists(_ workspace: Workspace) -> Bool { workspace.exists(tokensFile) || workspace.exists(designFile) }

    /// The review card while a proposal waits in .mason/design-proposal/: read back from disk, so it shows again when
    /// the app or the command line starts (§4).
    public static func reviewCard(_ workspace: Workspace, session: Session?) -> DesignCard? {
        guard exists(workspace) else { return nil }
        let all = items(workspace)
        guard !all.isEmpty else { return nil }
        let keptCount = session.map { session in all.filter { DesignProposal.kept($0, in: session) }.count } ?? all.count
        return DesignCard(kind: .review, headline: DesignWords.reviewTitle, line: DesignWords.reviewLine(all.count, kept: keptCount), action: DesignWords.openReview)
    }

    /// `/design review` on the command line: the items numbered by group, each kept or dropped.
    public static func listing(_ workspace: Workspace, session: Session) -> String {
        let all = items(workspace)
        guard !all.isEmpty else { return "No design system waits for review. Make one with /design system." }
        var lines = [DesignWords.reviewTitle + " · " + DesignWords.keptOf(all.filter { kept($0, in: session) }.count, all.count)]
        var group: Group?
        for (index, item) in all.enumerated() {
            if item.group != group { group = item.group; lines.append(item.group.rawValue) }
            lines.append("  \(index + 1). " + (kept(item, in: session) ? "[Keep] " : "[Drop] ") + item.name + (item.value.isEmpty ? "" : " · " + item.value))
        }
        lines.append("/design review keep N · drop N · keep all · done. " + DesignWords.onlyKept)
        return lines.joined(separator: "\n")
    }

    /// `keep N`, `drop N` (1-based) and `keep all` change what is kept; false when the words mean nothing.
    public static func choose(_ words: String, session: inout Session, workspace: Workspace) -> Bool {
        let parts = words.lowercased().split(separator: " ").map(String.init)
        let all = items(workspace)
        var state = session.designState
        if parts == ["keep", "all"] { state.proposal = [:]; session.designState = state; return true }
        guard parts.count == 2, ["keep", "drop"].contains(parts[0]), let number = Int(parts[1]), (1...all.count).contains(number) else { return false }
        state.proposal[all[number - 1].id] = parts[0] == "keep"
        session.designState = state
        return true
    }

    /// Which group a token belongs to, from its name and value.
    public static func group(_ token: DesignToken) -> Group {
        let name = token.name.lowercased()
        if token.kind == .color || name.contains("color") || name.contains("colour") { return .colours }
        if name.contains("radius") || name.contains("rounded") || name.contains("shadow") || name.contains("elevation") { return .radius }
        if name.contains("font") || name.contains("text") || name.contains("line") || name.contains("leading") || name.contains("weight") || name.contains("type") { return .type }
        return .spacing
    }

    /// The proposal's items: each token of tokens.css, then each component DESIGN.md names.
    public static func items(_ workspace: Workspace) -> [Item] {
        var items: [Item] = []
        if let css = try? workspace.read(tokensFile) {
            for token in DesignState.tokens(in: css) {
                items.append(Item(id: "token:" + token.name, group: group(token), name: DesignState.label(token.name), value: token.value, token: token.name))
            }
        }
        if let design = try? workspace.read(designFile) {
            for name in components(design) { items.append(Item(id: "component:" + name, group: .components, name: name, value: "", token: nil)) }
        }
        return items
    }

    /// Every component DESIGN.md's components section names.
    public static func components(_ design: String) -> [String] {
        var inside = false, names: [String] = []
        for line in design.components(separatedBy: "\n") {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("#") {
                if inside, trimmed.hasPrefix("## ") { inside = trimmed.lowercased().contains("component"); continue }
                if trimmed.hasPrefix("### "), inside { names.append(String(trimmed.dropFirst(4)).trimmingCharacters(in: .whitespaces)); continue }
                inside = trimmed.lowercased().contains("component")
                continue
            }
            if inside, trimmed.hasPrefix("- ") || trimmed.hasPrefix("* ") {
                let item = String(trimmed.dropFirst(2)).replacingOccurrences(of: "**", with: "")
                names.append(String(item.split(whereSeparator: { ":—–(".contains($0) }).first ?? Substring(item)).trimmingCharacters(in: .whitespaces))
            }
        }
        var seen: Set<String> = []
        return names.filter { !$0.isEmpty && seen.insert($0).inserted }
    }

    /// Whether an item is kept: items not decided are kept.
    public static func kept(_ item: Item, in session: Session) -> Bool { session.design?.proposal[item.id] ?? true }

    /// tokens.css with only the kept tokens: the declarations of dropped ones are taken out, with their comments.
    public static func keptTokens(_ css: String, dropped: Set<String>) -> String {
        var text = css
        for name in dropped {
            let pattern = #"[ \t]*"# + NSRegularExpression.escapedPattern(for: name) + #"\s*:[^;}]*;?[ \t]*(?:/\*[^*]*\*/)?[ \t]*\n?"#
            text = text.replacingOccurrences(of: pattern, with: "", options: .regularExpression)
        }
        return text
    }

    /// DESIGN.md with only the kept items: lines naming a dropped token, and dropped components' lines and sections, go.
    public static func keptDesign(_ design: String, droppedTokens: Set<String>, droppedComponents: Set<String>) -> String {
        var out: [String] = []
        var skipping = false
        for line in design.components(separatedBy: "\n") {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("#") {
                skipping = trimmed.hasPrefix("### ") && droppedComponents.contains(String(trimmed.dropFirst(4)).trimmingCharacters(in: .whitespaces))
                if skipping { continue }
            } else if skipping { continue }
            if droppedTokens.contains(where: { line.range(of: NSRegularExpression.escapedPattern(for: $0) + #"(?![A-Za-z0-9_-])"#, options: .regularExpression) != nil }) { continue }
            if trimmed.hasPrefix("- ") || trimmed.hasPrefix("* ") {
                let item = String(trimmed.dropFirst(2)).replacingOccurrences(of: "**", with: "")
                let name = String(item.split(whereSeparator: { ":—–(".contains($0) }).first ?? Substring(item)).trimmingCharacters(in: .whitespaces)
                if droppedComponents.contains(name) { continue }
            }
            out.append(line)
        }
        return out.joined(separator: "\n")
    }

    /// Done (§4): only the kept items are written to design/DESIGN.md and design/tokens.css, as the user's change; the
    /// proposal goes. Returns the files written.
    @discardableResult
    public static func finish(_ session: inout Session, workspace: Workspace) throws -> [String] {
        let all = items(workspace)
        guard !all.isEmpty else { throw MasonError("There is no proposal to review.") }
        let dropped = all.filter { !kept($0, in: session) }
        let droppedTokens = Set(dropped.compactMap(\.token)), droppedComponents = Set(dropped.filter { $0.group == .components }.map(\.name))
        let root = DesignState.root(workspace)
        let targets = [root + "/DESIGN.md", root + "/tokens.css"]
        let design = try? workspace.read(designFile), css = try? workspace.read(tokensFile)
        var written: [String] = []
        if design != nil { written.append(targets[0]) }
        if css != nil { written.append(targets[1]) }
        let before = try DesignRecord.read(workspace, written)
        if let design { try workspace.write(targets[0], keptDesign(design, droppedTokens: droppedTokens, droppedComponents: droppedComponents)) }
        if let css { try workspace.write(targets[1], keptTokens(css, dropped: droppedTokens)) }
        let keptCount = all.count - dropped.count
        let note = "Kept \(keptCount) of \(all.count) design system items"
        if !DesignRecord.record(&session, workspace: workspace, before: before, paths: written, note: note).isEmpty {
            DesignRecord.tell(&session, note + (dropped.isEmpty ? "" : "; dropped " + dropped.map(\.name).joined(separator: ", ")) + ". They are in " + written.joined(separator: " and "))
        }
        if let done = try? workspace.resolve(folder) { try? FileManager.default.removeItem(at: done) }
        var state = session.designState
        state.proposal = [:]
        session.designState = state
        return written
    }
}

// MARK: compare (§2)

/// The last Compare of an approved frame with the built page.
public struct DesignComparison: Codable, Equatable, Sendable {
    public var frame: String
    /// The built page as people read it: /index.html.
    public var page: String
    /// The address the built page was opened at.
    public var address: String
    public var differences: [DesignDifference]
    /// Project paths of the two pictures, when they were made.
    public var framePicture: String?
    public var builtPicture: String?
    /// The built page could not be opened.
    public var failed: Bool
    public init(frame: String, page: String, address: String = "", differences: [DesignDifference] = [], framePicture: String? = nil, builtPicture: String? = nil, failed: Bool = false) {
        self.frame = frame; self.page = page; self.address = address; self.differences = differences; self.framePicture = framePicture; self.builtPicture = builtPicture; self.failed = failed
    }
}

/// One differing region, named as an element with the kind of difference.
public struct DesignDifference: Codable, Equatable, Sendable {
    public enum Kind: String, Codable, Sendable { case position, size, colour, missing }
    public var selector: String
    public var text: String
    public var kind: Kind
    /// `#3b5bdb in the frame, #6d5ce7 built`, `18px lower than the frame`, `Not on the built page`.
    public var detail: String
    /// Where it is, in the built page's pixels (the frame's for a missing element).
    public var x: Double, y: Double, w: Double, h: Double
    public var title: String { selector + (text.isEmpty ? "" : " “\(text)”") }
}

public enum DesignCompare {
    /// An element as the compare harness saw it.
    public struct Element: Codable, Equatable, Sendable {
        public var selector: String
        public var tag: String
        public var text: String
        public var x: Double, y: Double, w: Double, h: Double
        public var color: String
        public var background: String
        public init(selector: String, tag: String, text: String, x: Double, y: Double, w: Double, h: Double, color: String = "", background: String = "") {
            self.selector = selector; self.tag = tag; self.text = text; self.x = x; self.y = y; self.w = w; self.h = h; self.color = color; self.background = background
        }
    }

    /// The most differences listed.
    public static let limit = 8

    /// What differs between the frame's elements and the built page's (§2): each frame element is matched by its text
    /// and kind, else by its selector; then missing, size, position and colour, in that order, one each.
    public static func differences(frame: [Element], built: [Element], tolerance: Double = 4) -> [DesignDifference] {
        var found: [DesignDifference] = []
        var used: Set<Int> = []
        func key(_ text: String) -> String { String(DesignSource.squeeze(text).lowercased().prefix(40)) }
        for element in frame where found.count < limit {
            let candidates = built.indices.filter { !used.contains($0) && (
                (!element.text.isEmpty && key(built[$0].text) == key(element.text) && built[$0].tag == element.tag)
                || (element.text.isEmpty && built[$0].selector == element.selector)) }
            let match = candidates.min { hypot(built[$0].x - element.x, built[$0].y - element.y) < hypot(built[$1].x - element.x, built[$1].y - element.y) }
            guard let index = match else {
                found.append(DesignDifference(selector: element.selector, text: element.text, kind: .missing, detail: "Not on the built page", x: element.x, y: element.y, w: element.w, h: element.h))
                continue
            }
            used.insert(index)
            let other = built[index]
            func diff(_ kind: DesignDifference.Kind, _ detail: String) -> DesignDifference {
                DesignDifference(selector: element.selector, text: element.text, kind: kind, detail: detail, x: other.x, y: other.y, w: other.w, h: other.h)
            }
            if abs(other.w - element.w) > tolerance {
                found.append(diff(.size, "\(Int(bounded: element.w.rounded())) wide in the frame, \(Int(bounded: other.w.rounded())) built"))
            } else if abs(other.h - element.h) > tolerance {
                found.append(diff(.size, "\(Int(bounded: element.h.rounded())) high in the frame, \(Int(bounded: other.h.rounded())) built"))
            } else if abs(other.y - element.y) > tolerance {
                let by = Int(bounded: abs(other.y - element.y).rounded())
                found.append(diff(.position, "\(by)px \(other.y > element.y ? "lower" : "higher") than the frame"))
            } else if abs(other.x - element.x) > tolerance {
                let by = Int(bounded: abs(other.x - element.x).rounded())
                found.append(diff(.position, "\(by)px further \(other.x > element.x ? "right" : "left") than the frame"))
            } else if let a = DesignSystemCheck.hex(element.background), let b = DesignSystemCheck.hex(other.background), a != b {
                found.append(diff(.colour, "\(a) in the frame, \(b) built"))
            } else if let a = DesignSystemCheck.hex(element.color), let b = DesignSystemCheck.hex(other.color), a != b {
                found.append(diff(.colour, "text \(a) in the frame, \(b) built"))
            }
        }
        return found
    }

    /// A picture as RGBA bytes, for the region difference.
    public struct Picture: Equatable, Sendable {
        public var width: Int
        public var height: Int
        public var pixels: [UInt8]
        public init(width: Int, height: Int, pixels: [UInt8]) { self.width = width; self.height = height; self.pixels = pixels }
    }

    /// The region difference of two pictures (§2): the picture is cut into cells, and a cell differs when enough of its
    /// pixels differ. Returns the differing regions as rectangles, neighbouring cells merged, largest first.
    public static func regions(_ a: Picture, _ b: Picture, cell: Int = 16, threshold: Int = 32, share: Double = 0.04) -> [(x: Int, y: Int, w: Int, h: Int)] {
        let width = min(a.width, b.width), height = min(a.height, b.height)
        guard width > 0, height > 0, cell > 0 else { return [] }
        let columns = (width + cell - 1) / cell, rows = (height + cell - 1) / cell
        var grid = [Bool](repeating: false, count: columns * rows)
        for row in 0..<rows {
            for column in 0..<columns {
                var differing = 0, total = 0
                for y in (row * cell)..<min(height, (row + 1) * cell) {
                    for x in (column * cell)..<min(width, (column + 1) * cell) {
                        let i = (y * a.width + x) * 4, j = (y * b.width + x) * 4
                        guard i + 3 < a.pixels.count, j + 3 < b.pixels.count else { continue }
                        total += 1
                        let delta = abs(Int(a.pixels[i]) - Int(b.pixels[j])) + abs(Int(a.pixels[i + 1]) - Int(b.pixels[j + 1])) + abs(Int(a.pixels[i + 2]) - Int(b.pixels[j + 2]))
                        if delta > threshold { differing += 1 }
                    }
                }
                if total > 0, Double(differing) / Double(total) >= share { grid[row * columns + column] = true }
            }
        }
        // Neighbouring cells join into one region.
        var seen = [Bool](repeating: false, count: grid.count)
        var found: [(x: Int, y: Int, w: Int, h: Int)] = []
        for start in grid.indices where grid[start] && !seen[start] {
            var stack = [start], minX = Int.max, minY = Int.max, maxX = 0, maxY = 0
            seen[start] = true
            while let next = stack.popLast() {
                let column = next % columns, row = next / columns
                minX = min(minX, column); maxX = max(maxX, column); minY = min(minY, row); maxY = max(maxY, row)
                for (dx, dy) in [(1, 0), (-1, 0), (0, 1), (0, -1)] {
                    let c = column + dx, r = row + dy
                    guard c >= 0, c < columns, r >= 0, r < rows else { continue }
                    let index = r * columns + c
                    if grid[index], !seen[index] { seen[index] = true; stack.append(index) }
                }
            }
            let x = minX * cell, y = minY * cell
            found.append((x, y, min(width, (maxX + 1) * cell) - x, min(height, (maxY + 1) * cell) - y))
        }
        return found.sorted { $0.w * $0.h > $1.w * $1.h }
    }

    /// The differences that fall in a differing region of the pictures; all of them when there are no pictures.
    public static func inRegions(_ differences: [DesignDifference], regions: [(x: Int, y: Int, w: Int, h: Int)]?) -> [DesignDifference] {
        guard let regions else { return differences }
        return differences.filter { d in
            d.kind == .missing || regions.contains { r in d.x < Double(r.x + r.w) && d.x + d.w > Double(r.x) && d.y < Double(r.y + r.h) && d.y + d.h > Double(r.y) }
        }
    }

    /// True for the request Build it sends.
    public static func isBuildRequest(_ request: String) -> Bool {
        request.hasPrefix("Build design/") && request.hasSuffix(" into the app using the project's own components.")
    }

    /// The frame a Build it request names.
    public static func builtFrame(_ request: String) -> String? {
        guard isBuildRequest(request) else { return nil }
        let inner = request.dropFirst("Build ".count).dropLast(" into the app using the project's own components.".count)
        return String(inner)
    }

    /// The built page (§2): the page the model named in its answer, else the changed page whose name matches the frame's,
    /// else the first page the run changed.
    public static func page(answer: String, changes: [String], frame: String, root: String = "design") -> String? {
        let pages = changes.filter { ["html", "htm"].contains(($0 as NSString).pathExtension.lowercased()) && !DesignState.isFramePath($0, root: root) && !$0.hasPrefix(".mason/") }
        for match in Rx.matches(#"(?:^|[\s`(“"'])(/?[A-Za-z0-9_./-]+\.html?)\b"#, in: answer) {
            let named = DesignState.normalize(match[1])
            if let page = pages.first(where: { $0 == named || $0.hasSuffix("/" + named) }) { return page }
        }
        let stem = ((DesignState.name(of: frame) as NSString).lastPathComponent as NSString).deletingPathExtension.lowercased()
        return pages.first { (($0 as NSString).lastPathComponent as NSString).deletingPathExtension.lowercased() == stem } ?? pages.first
    }

    /// The route people read for a built page: /index.html.
    public static func route(_ page: String) -> String { page.hasPrefix("/") || page.hasPrefix("http") ? page : "/" + (page as NSString).lastPathComponent }

    /// The launch file's preview: `.mason/launch.json`, else `.claude/launch.json` (formerly). The first configuration
    /// with a port: its command and port, and its url when it names one.
    public struct Launch: Equatable, Sendable {
        public var command: String
        public var port: Int
        public var url: String?
    }

    public static func launch(_ workspace: Workspace) -> Launch? {
        for file in [".mason/launch.json", ".claude/launch.json"] {
            guard let data = try? workspace.data(file), let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let configurations = object["configurations"] as? [[String: Any]] else { continue }
            for item in configurations {
                guard let port = (item["port"] as? NSNumber)?.intValue ?? (item["port"] as? String).flatMap(Int.init) else { continue }
                let program = item["runtimeExecutable"] as? String ?? ""
                let arguments = (item["runtimeArgs"] as? [Any] ?? []).map { "\($0)" }
                let command = ([program] + arguments).filter { !$0.isEmpty }.map { $0.contains(" ") ? "'\($0)'" : $0 }.joined(separator: " ")
                return Launch(command: command, port: port, url: item["url"] as? String)
            }
        }
        return nil
    }

    /// The model's check after Build it (§2), given once: the list, and what to do with it.
    public static func check(_ comparison: DesignComparison) -> String {
        var lines = ["Mason compared \(comparison.frame) with the built page \(comparison.page) at the frame's size, region by region, and found \(DesignWords.differences(comparison.differences.count)):"]
        for (index, d) in comparison.differences.enumerated() { lines.append("\(index + 1). \(d.title): \(d.kind.rawValue), \(d.detail)") }
        lines.append("Change the built page so it matches the approved frame.")
        return lines.joined(separator: "\n")
    }

    /// Fix the differences (§2): the list, sent as a new request with both pictures.
    public static func fixRequest(_ comparison: DesignComparison) -> String {
        var lines = ["Fix the differences between the approved frame \(comparison.frame) and the built page \(comparison.page). The two pictures show the frame and the built page:"]
        for (index, d) in comparison.differences.enumerated() { lines.append("\(index + 1). \(d.title): \(d.kind.rawValue), \(d.detail)") }
        return lines.joined(separator: "\n")
    }

    /// The page the compare harness loads: both pages in frames of the frame's size, and what each shows.
    static let harness = """
        <!doctype html><meta charset="utf-8"><title>Mason compare</title><style>html,body{margin:0}</style>
        <iframe id="a" style="border:0;display:block"></iframe><iframe id="b" style="border:0;display:block"></iframe><pre id="mason-result"></pre>
        <script>
        (async function () {
          var q = new URLSearchParams(location.search), w = Number(q.get('w')) || 1440, h = Number(q.get('h')) || 900;
          var out = { a: [], b: [], errors: [] };
          function done() { document.getElementById('mason-result').textContent = 'MASON:' + btoa(unescape(encodeURIComponent(JSON.stringify(out)))) + ':MASON'; }
          function name(e) {
            var tag = e.tagName.toLowerCase(), cls = typeof e.className === 'string' ? e.className.trim().split(/\\s+/).filter(Boolean)[0] : '';
            var own = tag + (cls ? '.' + cls : ''), p = e.parentElement;
            for (var i = 0; p && i < 3 && !cls; i++, p = p.parentElement) {
              var pc = typeof p.className === 'string' ? p.className.trim().split(/\\s+/).filter(Boolean)[0] : '';
              if (pc) return '.' + pc + ' ' + own;
              if (p.id) return '#' + p.id + ' ' + own;
            }
            return e.id ? '#' + e.id : own;
          }
          function read(doc, win) {
            var list = [], all = doc.body ? doc.body.querySelectorAll('*') : [];
            for (var i = 0; i < all.length && list.length < 300; i++) {
              var e = all[i], tag = e.tagName.toLowerCase();
              if (/^(script|style|head|meta|link|br)$/.test(tag)) continue;
              var st = win.getComputedStyle(e); if (st.display === 'none' || st.visibility === 'hidden') continue;
              var r = e.getBoundingClientRect(); if (!(r.width > 0 && r.height > 0)) continue;
              var own = ''; for (var c = e.firstChild; c; c = c.nextSibling) if (c.nodeType === 3) own += c.textContent;
              own = own.replace(/\\s+/g, ' ').trim();
              var drawn = /^(img|svg|button|input|select|textarea|canvas|video)$/.test(tag);
              if (!own && !drawn) continue;
              list.push({ selector: name(e), tag: tag, text: own.slice(0, 80), x: r.left + win.scrollX, y: r.top + win.scrollY, w: r.width, h: r.height, color: st.color, background: st.backgroundColor });
            }
            return list;
          }
          async function load(id, src) {
            var f = document.getElementById(id); f.style.width = w + 'px'; f.style.height = h + 'px';
            await new Promise(function (r) { f.onload = r; f.onerror = r; f.src = src; });
            await new Promise(function (r) { setTimeout(r, 900); });
            return read(f.contentDocument, f.contentWindow);
          }
          try { out.a = await load('a', q.get('a')); } catch (error) { out.errors.push('frame: ' + String(error && error.message || error)); }
          try { out.b = await load('b', q.get('b')); } catch (error) { out.errors.push('built: ' + String(error && error.message || error)); out.failed = true; }
          done();
        })();
        </script>
        """

    /// Compares a frame with the built page (§2): both drawn at the frame's size, elements matched and pictures compared
    /// region by region. `address` is where the built page is served; nil serves the project file `page` locally.
    /// The pictures are saved under .mason/design-compare/.
    public static func run(_ workspace: Workspace, frame: DesignFrame, page: String, address given: String? = nil) async -> DesignComparison {
        var result = DesignComparison(frame: frame.path, page: route(given.flatMap { URL(string: $0)?.path }.flatMap { $0.isEmpty ? nil : $0 } ?? page))
        guard let browser = BrowserCheck.findBrowser(), let server = try? BrowserCheck.Server(workspace: workspace) else { result.failed = true; return result }
        defer { server.stop() }
        let local = "http://127.0.0.1:\(server.port)/"
        func encoded(_ path: String) -> String { path.split(separator: "/").map { $0.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? String($0) }.joined(separator: "/") }
        let built = given ?? local + encoded(page)
        result.address = built
        var query = URLComponents()
        query.queryItems = [URLQueryItem(name: "a", value: "/" + encoded(frame.path)), URLQueryItem(name: "b", value: built),
                            URLQueryItem(name: "w", value: String(frame.width)), URLQueryItem(name: "h", value: String(frame.height))]
        // A built page from a development server is another origin: this one run may read it.
        let crossOrigin = given != nil
        guard let (dom, _) = try? await BrowserCheck.dumpPage(browser: browser, address: local + "__mason/design-compare?" + (query.percentEncodedQuery ?? ""),
                                                             extra: crossOrigin ? ["--disable-web-security"] : []),
              let start = dom.range(of: "MASON:"), let end = dom.range(of: ":MASON", range: start.upperBound..<dom.endIndex),
              let json = Data(base64Encoded: String(dom[start.upperBound..<end.lowerBound])),
              let object = try? JSONSerialization.jsonObject(with: json) as? [String: Any] else { result.failed = true; return result }
        func elements(_ key: String) -> [Element] {
            guard let list = object[key] as? [Any], let data = try? JSONSerialization.data(withJSONObject: list) else { return [] }
            return (try? JSONDecoder().decode([Element].self, from: data)) ?? []
        }
        let builtElements = elements("b")
        if object["failed"] as? Bool == true || builtElements.isEmpty { result.failed = true; return result }
        let differences = differences(frame: elements("a"), built: builtElements)
        // The pictures, for Side by side, Overlay and Difference.
        let stem = DesignExport.stem(frame.path)
        if let folder = try? workspace.resolve(".mason/design-compare") {
            try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            if let data = await DesignRender.screenshot(browser: browser, address: local + encoded(frame.path), width: frame.width, height: frame.height, scale: 1),
               (try? data.write(to: folder.appendingPathComponent(stem + "-frame.png"), options: .atomic)) != nil { result.framePicture = ".mason/design-compare/\(stem)-frame.png" }
            if let data = await DesignRender.screenshot(browser: browser, address: built, width: frame.width, height: frame.height, scale: 1),
               (try? data.write(to: folder.appendingPathComponent(stem + "-built.png"), options: .atomic)) != nil { result.builtPicture = ".mason/design-compare/\(stem)-built.png" }
        }
        result.differences = Array(differences.prefix(limit))
        return result
    }

    /// The built page's address when a preview already answers (the launch file's port); nil serves the file itself.
    public static func runningAddress(_ workspace: Workspace, page: String) -> String? {
        guard let launch = launch(workspace), SitePreview.listening(launch.port) else { return nil }
        let base = launch.url.flatMap { URL(string: $0) }.map { "\($0.scheme ?? "http")://127.0.0.1:\(launch.port)" } ?? "http://127.0.0.1:\(launch.port)"
        return base + route(page)
    }
}
