import Foundation
#if os(macOS)
import CoreServices
#endif

// Design in Mason (docs/design/design-tools.md): designs are files under design/, and one design state per project and
// session is rebuilt from them. The app's Design tab, the thread's cards, the message box chips and `mason` all read it;
// none keeps a copy of its own. The same shapes and words as Windows and Linux (§9).

/// The words people read, copied from design-tools.md §9.3.
public enum DesignWords {
    public static func tab(_ count: Int) -> String { count > 0 ? "Design \(count)" : "Design" }
    public static let export = "Export"
    public static let buildIt = "Build it"
    public static let comment = "Comment", editText = "Edit text", knobs = "Knobs", variants = "Variants"
    public static let back = "‹ All frames"
    public static func under(_ frame: DesignFrame) -> String { "\(frame.name) · \(frame.size)" }
    public static func drawing(_ frame: DesignFrame) -> String { "\(frame.name) · drawing" }
    #if os(macOS)
    public static let showInFolder = "Show in Finder"
    #else
    public static let showInFolder = "Show in folder"
    #endif
    public static let focusedHint = "Click an element to comment · Edit text: click text and type · Knobs change the frame live"
    public static func variantsHint(_ frame: String) -> String { "Keep this one replaces \(frame); the others move to design/old/" }
    public static let exportHint = "Build it asks Mason to build this frame into the app with the project's own components"
    public static let emptyTitle = "No designs yet"
    public static let emptyBody = "Ask Mason to design a page, a screen or a slide deck, and it appears here."
    public static func commentOn(_ description: String) -> String { "Comment on \(description)" }
    public static let cancel = "Cancel", add = "Add"
    /// The chip above the message box, without its ×: `2 comments · home.html`, or `3 comments on 2 frames`.
    public static func chip(_ comments: [ReviewComment]) -> String {
        let design = comments.filter(\.isDesign)
        let frames = design.reduce(into: [String]()) { if !$0.contains($1.path) { $0.append($1.path) } }
        let count = design.count
        if frames.count > 1 { return "\(count) comments on \(frames.count) frames" }
        return "\(count) \(count == 1 ? "comment" : "comments") · \(DesignState.name(of: frames.first ?? ""))"
    }
    public static let chipPlaceholder = "Add anything else, or send the comments"
    public static func textChanged(_ frame: String, old: String, new: String) -> String { "You changed text in \(frame): \"\(old)\" → \"\(new)\"" }
    public static func ambiguous(_ text: String) -> String { "Couldn't tell which \"\(text)\" to change: sent as a comment" }
    public static let reset = "Reset", keep = "Keep"
    public static func variantsAsk(_ frame: String) -> String { "How many variants of \(frame)?" }
    public static let variantCounts = ["2", "3", "4"]
    public static let direction = "Direction (optional)"
    public static func variantsHeader(_ frame: String) -> String { "Variants of \(frame)" }
    public static func helpers(_ count: Int) -> String { "\(count) helpers · same model" }
    public static let keepThisOne = "Keep this one"
    public static let thisFrame = "This frame", all = "All", deck = "Deck"
    public static let exportRows: [(DesignExport.Format, String, String)] = [
        (.png, "PNG", "1× · 2×"), (.pdf, "PDF", "a page per slide"), (.svg, "SVG", "SVG frames only"), (.html, "Standalone HTML", "one file"),
    ]
    public static func savedToDownloads(_ file: String) -> String { "Saved \(file) to Downloads" }
    /// What Build it sends, for a frame named inside design/ (home.html).
    public static func buildRequest(_ frame: String) -> String { "Build design/\(frame) into the app using the project's own components." }
    /// What Make a design system and `/design system` send; the design-system skill goes with it.
    public static let makeSystemRequest = "Make the project's design system: write design/DESIGN.md and design/tokens.css from what the project already uses."
    public static let makeSystem = "Make a design system"
    public static func drew(_ count: Int) -> String { count == 1 ? "Drew 1 frame" : "Drew \(count) frames" }
    public static func systemLine(_ name: String?) -> String { name.map { "design/ · \($0) design system" } ?? "design/" }
    public static let openInDesign = "Open in Design"
    public static func made(_ name: String) -> String { "Made the \(name) design system" }
    public static let madeLine = "design/DESIGN.md · design/tokens.css"
    public static let open = "Open"
    // The command line (board E).
    public static func drewLine(_ frame: DesignFrame, picture: String?) -> String {
        "Drew \(frame.path) · \(frame.size)" + (picture.map { " · picture: \($0)" } ?? "")
    }
    public static func opened(_ name: String) -> String { "Opened \(name) in Mason Agent · this session, Design tab" }
    public static func saved(_ file: String, pages: Int? = nil) -> String { "Saved .mason/out/\(file)" + (pages.map { " · \($0) pages" } ?? "") }
    public static let helpRow = "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html"
    // Starting a design (run-fixes.md §6).
    public static let startDesign = "Start a design"
    /// What Start a design and `/design new` put in the message box, with the cursor after it.
    public static let startDraft = "Design "
    /// The placeholder after `Design `.
    public static let startPlaceholder = "a page, a screen, an app or a logo"

    /// True when a draft that Start a design began is still a design request: it starts with `Design` and says more.
    public static func stillDesign(_ text: String) -> Bool {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed.lowercased().hasPrefix(startDraft.lowercased()) && trimmed.count > startDraft.count
    }
}

/// A frame: one .html or .svg file under design/ (§2).
public struct DesignFrame: Equatable, Sendable, Identifiable {
    public enum Kind: String, Sendable { case page, slide, svg }
    /// Relative to the project: design/home.html.
    public var path: String
    public var width: Int
    public var height: Int
    public var kind: Kind
    /// The deck's folder for a slide (design/pitch), else nil.
    public var deck: String?
    /// The original's path for a variant (design/home.v2.html → design/home.html), else nil.
    public var variantOf: String?
    /// What the frame says it is (mason:kind, design-canvas.md §1), or nil.
    public var declared: String?
    public var id: String { path }
    /// The path inside design/: home.html, pitch/01-title.html.
    public var name: String { DesignState.name(of: path) }
    public var size: String { "\(width)×\(height)" }
    public init(path: String, width: Int, height: Int, kind: Kind, deck: String? = nil, variantOf: String? = nil, declared: String? = nil) {
        self.path = path; self.width = width; self.height = height; self.kind = kind; self.deck = deck; self.variantOf = variantOf; self.declared = declared
    }

    public static let presets: [(name: String, width: Int, height: Int)] = [("Desktop", 1440, 900), ("Tablet", 834, 1194), ("Phone", 390, 844), ("Slide", 1920, 1080)]
}

/// A CSS custom property of the design system's tokens.css.
public struct DesignToken: Equatable, Sendable {
    public enum Kind: String, Sendable { case color, length, number, other }
    public var name: String
    public var value: String
    public var kind: Kind
    public init(name: String, value: String, kind: Kind) { self.name = name; self.value = value; self.kind = kind }
}

/// A knob: a slider or colour well for a variable a frame declares, or for a token (§4.3).
public struct DesignKnob: Equatable, Sendable, Identifiable {
    public enum Source: String, Sendable { case frame, tokens }
    public var label: String
    public var variable: String
    public var value: String
    public var kind: DesignToken.Kind
    public var min: Double?
    public var max: Double?
    public var source: Source
    public var id: String { source.rawValue + variable }
}

/// A design system: DESIGN.md and tokens.css in design/ or in design/<name>/.
public struct DesignSystemInfo: Equatable, Sendable {
    /// design, or design/<name>.
    public var folder: String
    public var name: String
    public var designFile: String?
    public var tokensFile: String?
}

/// A variant helper the host started (§4.5).
public struct DesignVariantRun: Equatable, Sendable {
    public var frame: String
    public var file: String
    public var helperId: UUID
    public var state: String
    public init(frame: String, file: String, helperId: UUID, state: String) { self.frame = frame; self.file = file; self.helperId = helperId; self.state = state }
}

/// The one design state of a project and session (§9.1). Rebuilt from files; nothing in it is a second source of truth.
public struct DesignState: Equatable, Sendable {
    /// The design folder: design/, or designs/ for a doop export that has no design/.
    public var root = "design"
    public var exists = false
    public var frames: [DesignFrame] = []
    public var systems: [DesignSystemInfo] = []
    public var system: DesignSystemInfo?
    public var tokens: [DesignToken] = []
    /// What the user and the run are doing right now; not read from files.
    public var focus: String?
    /// Frames being written right now, with the text written so far when the model's call streams it.
    public var drawing: [String: String] = [:]
    public var variants: [DesignVariantRun] = []

    public init() {}

    /// A path inside design/: design/pitch/01.html → pitch/01.html.
    public static func name(of path: String) -> String {
        for prefix in ["design/", "designs/"] where path.hasPrefix(prefix) { return String(path.dropFirst(prefix.count)) }
        return path
    }

    /// Which folder holds the designs: design/, or a doop export's designs/ when there is no design/.
    public static func root(_ workspace: Workspace) -> String {
        if workspace.isFolder("design") { return "design" }
        if workspace.isFolder("designs") { return "designs" }
        return "design"
    }

    /// True for a path under design/ that is a frame: .html or .svg, outside design/old/, design/assets/ and design/ds*/.
    public static func isFramePath(_ path: String, root: String = "design") -> Bool {
        let clean = normalize(path)
        guard clean.hasPrefix(root + "/") else { return false }
        let inside = clean.dropFirst(root.count + 1).split(separator: "/").map(String.init)
        guard !inside.isEmpty, ["html", "htm", "svg"].contains((clean as NSString).pathExtension.lowercased()) else { return false }
        if inside.count > 1 {
            let top = inside[0].lowercased()
            if top == "old" || top == "assets" || top.hasPrefix("ds") { return false }
        }
        return true
    }

    /// A path as the project names it: no leading ./ or /.
    public static func normalize(_ path: String) -> String {
        var clean = path.replacingOccurrences(of: "\\", with: "/")
        while clean.hasPrefix("./") { clean.removeFirst(2) }
        while clean.hasPrefix("/") { clean.removeFirst() }
        return clean
    }

    /// The state from the project's files. `chosen` is the system folder picked in the tab; nil reads the saved choice.
    public static func load(_ workspace: Workspace, home: URL = DataHome.url, chosen: String? = nil) -> DesignState {
        var state = DesignState()
        state.root = root(workspace)
        state.exists = workspace.isFolder(state.root)
        guard state.exists else { return state }
        let paths = (try? workspace.files(under: state.root, limit: 5000).paths) ?? []
        for path in paths where isFramePath(path, root: state.root) {
            let text = (try? workspace.read(path)) ?? ""
            state.frames.append(frame(path, text: text, root: state.root))
        }
        state.frames.sort { $0.path < $1.path }
        // Design systems: DESIGN.md or tokens.css in design/, and DESIGN.md in a folder of its own.
        var folders: [String] = []
        for path in paths {
            let file = (path as NSString).lastPathComponent
            let folder = (path as NSString).deletingLastPathComponent
            if file == "DESIGN.md" || file == "tokens.css", !folders.contains(folder) { folders.append(folder) }
        }
        // A doop export's token CSS has its own name.
        if !folders.contains(state.root), let token = paths.first(where: { ($0 as NSString).deletingLastPathComponent == state.root && $0.lowercased().hasSuffix(".css") && $0.lowercased().contains("token") }) {
            folders.append((token as NSString).deletingLastPathComponent)
        }
        for folder in folders.sorted() {
            let design = folder + "/DESIGN.md"
            var tokens = folder + "/tokens.css"
            if !workspace.exists(tokens), let other = paths.first(where: { ($0 as NSString).deletingLastPathComponent == folder && $0.lowercased().hasSuffix(".css") && $0.lowercased().contains("token") }) { tokens = other }
            let hasDesign = workspace.exists(design), hasTokens = workspace.exists(tokens)
            guard hasDesign || hasTokens else { continue }
            let heading = hasDesign ? systemName(fromDesign: (try? workspace.read(design)) ?? "") : nil
            let fallback = folder == state.root ? workspace.root.lastPathComponent : (folder as NSString).lastPathComponent
            state.systems.append(DesignSystemInfo(folder: folder, name: heading ?? fallback, designFile: hasDesign ? design : nil, tokensFile: hasTokens ? tokens : nil))
        }
        let wanted = chosen ?? savedSystem(workspace, home: home)
        state.system = state.systems.first { $0.folder == wanted } ?? state.systems.first { $0.folder == state.root } ?? state.systems.first
        if let file = state.system?.tokensFile, let text = try? workspace.read(file) { state.tokens = tokens(in: text) }
        return state
    }

    /// One frame's size and kind from its text (§9.1).
    public static func frame(_ path: String, text: String, root: String = "design") -> DesignFrame {
        let clean = normalize(path)
        let inside = String(clean.dropFirst(root.count + 1))
        let folder = (inside as NSString).deletingLastPathComponent
        let svg = (clean as NSString).pathExtension.lowercased() == "svg"
        let kind: DesignFrame.Kind = svg ? .svg : folder.isEmpty ? .page : .slide
        var size = metaSize(text) ?? (svg ? svgSize(text) : nil)
        if size == nil { size = kind == .slide ? (1920, 1080) : (1440, 900) }
        let deck = kind == .slide ? root + "/" + folder : nil
        var variant: String?
        if let match = Rx.first(#"^(.*)\.v(\d+)\.(html?|svg)$"#, in: clean, options: [.caseInsensitive]), match.count > 3 { variant = match[1] + "." + match[3] }
        return DesignFrame(path: clean, width: size!.0, height: size!.1, kind: kind, deck: deck, variantOf: variant, declared: svg ? nil : DesignBoard.declared(text))
    }

    /// `<meta name="mason:frame" content="1440x900">`, with its attributes in either order.
    static func metaSize(_ text: String) -> (Int, Int)? {
        for tag in Rx.matches(#"<meta\b[^>]*>"#, in: text, options: [.caseInsensitive]) {
            guard Rx.first(#"name\s*=\s*["']mason:frame["']"#, in: tag[0], options: [.caseInsensitive]) != nil,
                  let size = Rx.first(#"content\s*=\s*["']\s*(\d+)\s*[x×X]\s*(\d+)\s*["']"#, in: tag[0]), let width = Int(size[1]), let height = Int(size[2]),
                  width > 0, height > 0 else { continue }
            return (width, height)
        }
        return nil
    }

    /// The root svg element's viewBox, else its width and height.
    static func svgSize(_ text: String) -> (Int, Int)? {
        guard let tag = Rx.first(#"<svg\b[^>]*>"#, in: text, options: [.caseInsensitive])?.first else { return nil }
        if let box = Rx.first(#"viewBox\s*=\s*["']\s*[-\d.]+[\s,]+[-\d.]+[\s,]+([\d.]+)[\s,]+([\d.]+)\s*["']"#, in: tag, options: [.caseInsensitive]),
           let width = Double(box[1]), let height = Double(box[2]), width > 0, height > 0 { return (Int(bounded: width.rounded()), Int(bounded: height.rounded())) }
        if let width = Rx.first(#"\swidth\s*=\s*["']\s*([\d.]+)(?:px)?\s*["']"#, in: tag).flatMap({ Double($0[1]) }),
           let height = Rx.first(#"\sheight\s*=\s*["']\s*([\d.]+)(?:px)?\s*["']"#, in: tag).flatMap({ Double($0[1]) }), width > 0, height > 0 {
            return (Int(bounded: width.rounded()), Int(bounded: height.rounded()))
        }
        return nil
    }

    /// DESIGN.md's first `# ` heading, without "design system" said again: "# Kiln design system" → Kiln.
    public static func systemName(fromDesign text: String) -> String? {
        guard let line = text.components(separatedBy: "\n").first(where: { $0.hasPrefix("# ") }) else { return nil }
        var name = line.dropFirst(2).split(whereSeparator: \.isWhitespace).joined(separator: " ")
        name = name.replacingOccurrences(of: #"(?i)\s*[-—:·]?\s*design\s+system\s*$"#, with: "", options: .regularExpression)
        name = name.replacingOccurrences(of: #"(?i)^design\s+system\s*[-—:·]?\s*"#, with: "", options: .regularExpression)
        name = name.trimmingCharacters(in: .whitespaces)
        return name.isEmpty ? nil : name
    }

    /// The custom properties a stylesheet declares, first declaration of each name.
    public static func tokens(in css: String) -> [DesignToken] {
        let text = css.replacingOccurrences(of: #"/\*(?!\s*knob:)[\s\S]*?\*/"#, with: "", options: .regularExpression)
        var found: [DesignToken] = [], seen: Set<String> = []
        for match in Rx.matches(#"(--[A-Za-z0-9_-]+)\s*:\s*([^;}]+)"#, in: text) where seen.insert(match[1]).inserted {
            let value = match[2].replacingOccurrences(of: #"/\*[\s\S]*?\*/"#, with: "", options: .regularExpression).trimmingCharacters(in: .whitespacesAndNewlines)
            found.append(DesignToken(name: match[1], value: value, kind: kind(of: value, name: match[1])))
        }
        return found
    }

    /// What a CSS value is: a colour, a length, a bare number, or something else.
    public static func kind(of value: String, name: String = "") -> DesignToken.Kind {
        let v = value.trimmingCharacters(in: .whitespaces).lowercased()
        if v.range(of: #"^#[0-9a-f]{3,8}$"#, options: .regularExpression) != nil || v.range(of: #"^(rgba?|hsla?|oklch|oklab|lab|lch|color|hwb)\("#, options: .regularExpression) != nil { return .color }
        if v.range(of: #"^-?\d*\.?\d+(px|rem|em|%|vh|vw|pt|ch)$"#, options: .regularExpression) != nil { return .length }
        if v.range(of: #"^-?\d*\.?\d+$"#, options: .regularExpression) != nil { return .number }
        if name.lowercased().hasPrefix("--color"), v.range(of: #"^[a-z]+$"#, options: .regularExpression) != nil { return .color }
        return .other
    }

    /// The frame's own knobs, then the design system's colour and length tokens (§9.1).
    public func knobs(_ frame: DesignFrame, workspace: Workspace) -> [DesignKnob] {
        DesignState.knobs(frameText: (try? workspace.read(frame.path)) ?? "", tokens: tokens)
    }

    public static func knobs(frameText: String, tokens: [DesignToken]) -> [DesignKnob] {
        var knobs: [DesignKnob] = []
        let pattern = #"(--[A-Za-z0-9_-]+)\s*:\s*([^;]+);\s*/\*\s*knob:\s*([^,*]+?)\s*(?:,\s*(-?[\d.]+)\s*(?:–|-|—|to)\s*(-?[\d.]+)[^*]*)?\*/"#
        for match in Rx.matches(pattern, in: frameText) where !knobs.contains(where: { $0.variable == match[1] }) {
            let value = match[2].trimmingCharacters(in: .whitespaces)
            let kind = DesignState.kind(of: value, name: match[1])
            var knob = DesignKnob(label: match[3], variable: match[1], value: value, kind: kind, min: Double(match[4]), max: Double(match[5]), source: .frame)
            if knob.min == nil, kind == .length || kind == .number { (knob.min, knob.max) = range(value) }
            knobs.append(knob)
        }
        for token in tokens where token.kind == .color || token.kind == .length {
            let (low, high) = token.kind == .length ? range(token.value) : (nil, nil)
            knobs.append(DesignKnob(label: label(token.name), variable: token.name, value: token.value, kind: token.kind, min: low, max: high, source: .tokens))
        }
        return knobs
    }

    /// --color-accent → Color accent.
    static func label(_ name: String) -> String {
        let words = name.drop { $0 == "-" }.replacingOccurrences(of: "-", with: " ").replacingOccurrences(of: "_", with: " ")
        return words.prefix(1).uppercased() + words.dropFirst()
    }

    /// A slider's range for a value without one: from 0 to four times the value (at least 64).
    static func range(_ value: String) -> (Double?, Double?) {
        guard let number = DesignState.number(value) else { return (nil, nil) }
        return (min(0, number), Swift.max(64, (abs(number) * 4).rounded()))
    }

    /// The number at the start of a CSS value: 24px → 24.
    public static func number(_ value: String) -> Double? {
        Rx.first(#"^\s*(-?\d*\.?\d+)"#, in: value).flatMap { Double($0[1]) }
    }

    /// The unit after the number: 24px → px.
    public static func unit(_ value: String) -> String {
        Rx.first(#"^\s*-?\d*\.?\d+([a-z%]*)"#, in: value, options: [.caseInsensitive])?[1] ?? ""
    }

    public func frame(_ path: String) -> DesignFrame? {
        let clean = DesignState.normalize(path)
        return frames.first { $0.path == clean }
    }

    /// The frame a person names: design/home.html, home.html or home.
    public func find(_ name: String) -> DesignFrame? {
        let given = DesignState.normalize(name.trimmingCharacters(in: .whitespaces))
        guard !given.isEmpty else { return nil }
        return frames.first { $0.path == given } ?? frames.first { $0.name == given }
            ?? frames.first { ($0.name as NSString).deletingPathExtension == given } ?? frames.first { ($0.path as NSString).lastPathComponent == given }
    }

    /// The design comments waiting in a session, in the order they were made.
    public static func comments(_ session: Session) -> [ReviewComment] { (session.comments ?? []).filter(\.isDesign) }

    /// The pins on a frame: the comments waiting to be sent, and while a request runs, the ones it answers. They clear
    /// when that run ends (§4.7).
    public static func pins(_ session: Session, frame: String, running: Bool) -> [ReviewComment] {
        let answering = running ? (session.turns.last?.answering ?? []) : []
        return (answering + comments(session)).filter { $0.path == frame }
    }

    /// The frames of a deck, in order.
    public func slides(_ deck: String) -> [DesignFrame] { frames.filter { $0.deck == deck } }

    /// Decks, by folder, in order.
    public var decks: [String] { frames.compactMap(\.deck).reduce(into: [String]()) { if !$0.contains($1) { $0.append($1) } } }

    // MARK: the design system in use, saved per project

    static func choices(_ home: URL) -> SavedFile<[String: String]> { SavedFile(home.appendingPathComponent("design-systems.json"), "The saved design systems") }

    public static func savedSystem(_ workspace: Workspace, home: URL = DataHome.url) -> String? {
        let saved = (try? choices(home).read()) ?? [:]
        return saved[workspace.root.path]
    }

    public static func chooseSystem(_ folder: String, workspace: Workspace, home: URL = DataHome.url) throws {
        var saved = try choices(home).toChange() ?? [:]
        saved[workspace.root.path] = folder
        try choices(home).write(JSONEncoder().encode(saved))
    }
}

// MARK: one change event

/// The one `designChanged(paths)` event (§9.1): the watcher and the model's own writes both raise it, and every view
/// (tab, cards, chips, CLI) listens to it.
public final class DesignHub: @unchecked Sendable {
    public static let shared = DesignHub()
    private let lock = NSLock()
    private var listeners: [UUID: (String, [String]) -> Void] = [:]

    public init() {}

    /// Listens for changes; the handler gets the project folder and the changed paths. Returns the key to stop.
    @discardableResult
    public func listen(_ handler: @escaping (_ workspace: String, _ paths: [String]) -> Void) -> UUID {
        let key = UUID()
        lock.lock(); listeners[key] = handler; lock.unlock()
        return key
    }

    public func stop(_ key: UUID) { lock.lock(); listeners[key] = nil; lock.unlock() }

    /// Raises designChanged for these paths of a project. Paths outside design/ are left out; nothing is raised for none.
    public func post(workspace: String, paths: [String]) {
        let design = paths.map(DesignState.normalize).filter { $0.hasPrefix("design/") || $0.hasPrefix("designs/") || $0 == "design" }
        guard !design.isEmpty else { return }
        lock.lock(); let handlers = Array(listeners.values); lock.unlock()
        for handler in handlers { handler(workspace, design) }
    }
}

/// Watches a project's design/ folder and raises one designChanged event per burst of changes, 80 ms after the last
/// (§9.1). FSEvents on macOS; elsewhere (Linux test builds) a light poll of the folder's files.
public final class DesignWatcher: @unchecked Sendable {
    public let workspace: Workspace
    public static let debounce = 0.08
    private let queue = DispatchQueue(label: "mason.design.watch")
    private let hub: DesignHub
    private var pending: Set<String> = []
    /// Bumped by each change heard; only the latest one's wait raises the event.
    private var generation = 0
    private var stopped = false
    private var known: [String: String] = [:]
    private var timer: DispatchSourceTimer?
    #if os(macOS)
    private var stream: FSEventStreamRef?
    #endif

    public init(workspace: Workspace, hub: DesignHub = .shared) {
        self.workspace = workspace
        self.hub = hub
        queue.async { [self] in start() }
    }

    deinit { stopNow() }

    public func stop() { queue.sync { stopNow() } }

    private func stopNow() {
        stopped = true
        timer?.cancel(); timer = nil
        #if os(macOS)
        if let stream {
            FSEventStreamStop(stream)
            FSEventStreamInvalidate(stream)
            FSEventStreamRelease(stream)
            self.stream = nil
        }
        #endif
    }

    private func start() {
        #if os(macOS)
        if startEvents() { return }
        #endif
        known = listing()
        let source = DispatchSource.makeTimerSource(queue: queue)
        // Polled more often than the 80 ms wait, so one burst of writes is one event.
        source.schedule(deadline: .now() + 0.05, repeating: 0.05)
        source.setEventHandler { [weak self] in self?.poll() }
        source.resume()
        timer = source
    }

    #if os(macOS)
    /// The project folder is watched, so design/ being made is seen too; only paths under it count.
    private func startEvents() -> Bool {
        var context = FSEventStreamContext(version: 0, info: Unmanaged.passUnretained(self).toOpaque(), retain: nil, release: nil, copyDescription: nil)
        let callback: FSEventStreamCallback = { _, info, _, paths, _, _ in
            guard let info else { return }
            let watcher = Unmanaged<DesignWatcher>.fromOpaque(info).takeUnretainedValue()
            let list = (unsafeBitCast(paths, to: NSArray.self) as? [String]) ?? []
            watcher.heard(absolute: list)
        }
        let flags = FSEventStreamCreateFlags(kFSEventStreamCreateFlagUseCFTypes | kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagNoDefer)
        guard let made = FSEventStreamCreate(kCFAllocatorDefault, callback, &context, [workspace.root.path] as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow), 0.03, flags) else { return false }
        FSEventStreamSetDispatchQueue(made, queue)
        guard FSEventStreamStart(made) else { FSEventStreamInvalidate(made); FSEventStreamRelease(made); return false }
        stream = made
        return true
    }
    #endif

    /// Absolute paths from the system, as project paths under design/.
    func heard(absolute: [String]) {
        let root = workspace.root.path
        var bases = [root]
        if root.hasPrefix("/private/") { bases.append(String(root.dropFirst("/private".count))) } else { bases.append("/private" + root) }
        var relative: [String] = []
        for path in absolute {
            guard let base = bases.first(where: { path.hasPrefix($0 + "/") }) else { continue }
            let inside = String(path.dropFirst(base.count + 1))
            // The design folder itself is not a frame: FSEvents names it alongside the files that changed in it.
            if inside.hasPrefix("design/") || inside.hasPrefix("designs/") { relative.append(inside) }
        }
        heard(relative)
    }

    /// Collects changed paths and raises the event once they stop coming for 80 ms.
    func heard(_ given: [String]) {
        // macOS atomic writes can also report a visible <filename>.sb-<hex>-<random> temporary copy.
        let paths = given.filter {
            let name = ($0 as NSString).lastPathComponent
            return !name.hasPrefix(".") && name.range(of: #"\.sb-[0-9a-fA-F]{8}-[a-zA-Z0-9]{6}$"#, options: .regularExpression) == nil
        }
        guard !paths.isEmpty, !stopped else { return }
        pending.formUnion(paths)
        generation += 1
        let mine = generation
        queue.asyncAfter(deadline: .now() + DesignWatcher.debounce) { [weak self] in self?.flush(mine) }
    }

    private func flush(_ mine: Int) {
        guard mine == generation, !stopped, !pending.isEmpty else { return }
        let paths = pending.sorted()
        pending = []
        hub.post(workspace: workspace.root.path, paths: paths)
    }

    /// Each file under design/ with its size and change time.
    private func listing() -> [String: String] {
        var found: [String: String] = [:]
        for folder in ["design", "designs"] {
            let base = workspace.root.appendingPathComponent(folder)
            guard let walker = FileManager.default.enumerator(at: base, includingPropertiesForKeys: [.contentModificationDateKey, .fileSizeKey, .isDirectoryKey]) else { continue }
            for case let url as URL in walker {
                let values = try? url.resourceValues(forKeys: [.contentModificationDateKey, .fileSizeKey, .isDirectoryKey])
                if values?.isDirectory == true { continue }
                let path = folder + "/" + String(url.path.dropFirst(base.path.count + 1))
                found[path] = "\(values?.fileSize ?? 0)-\(values?.contentModificationDate?.timeIntervalSince1970 ?? 0)"
            }
        }
        return found
    }

    private func poll() {
        guard !stopped else { return }
        let now = listing()
        var changed: [String] = []
        for (path, mark) in now where known[path] != mark { changed.append(path) }
        for path in known.keys where now[path] == nil { changed.append(path) }
        known = now
        heard(changed)
    }
}

// MARK: comments on elements (§4.2)

public enum DesignComments {
    /// A comment on an element of a frame. It rides with the session like a comment on a line, and goes with the next
    /// request.
    public static func make(frame: String, selector: String, text: String, description: String, x: Double, y: Double, note: String) throws -> ReviewComment {
        let trimmed = note.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty, trimmed.count <= 2000 else { throw MasonError("Write a comment of 1–2,000 characters.") }
        guard !selector.isEmpty, selector.count <= 1000 else { throw MasonError("Click an element of the frame first.") }
        var comment = ReviewComment(path: DesignState.normalize(frame), revision: "", original: false, line: 0, quote: String(text.prefix(80)), note: trimmed)
        comment.selector = selector
        comment.element = String(text.prefix(80))
        comment.elementDescription = String(description.prefix(120))
        comment.x = x.rounded(); comment.y = y.rounded()
        return comment
    }

    /// Takes the design comments out of a session: removing the chip removes the pins.
    public static func clear(_ session: inout Session, frame: String? = nil) {
        session.comments?.removeAll { $0.isDesign && (frame == nil || $0.path == frame) }
        if session.comments?.isEmpty == true { session.comments = nil }
    }

    /// One comment as the request names it: the frame, the element by description, selector, text and position.
    static func row(_ comment: ReviewComment) -> String {
        let text = (comment.element ?? comment.quote).replacingOccurrences(of: "\n", with: " ")
        let what = comment.elementDescription.map { "the \($0)" } ?? "an element"
        return "On \(comment.path), \(what) (selector `\(comment.selector ?? "")`" + (text.isEmpty ? "" : ", text “\(text)”")
            + ", at \(Int(bounded: comment.x ?? 0)),\(Int(bounded: comment.y ?? 0))): \(comment.note)"
    }
}

/// Edit text: a change made by typing in a frame is written back by replacing that exact text in the source; when it
/// appears more than once (or not at all), it becomes a comment instead (§4.2).
public enum DesignTextEdit {
    public enum Outcome: Equatable {
        /// Written; the note for the thread.
        case written(String)
        /// Sent as a comment instead; the note for the thread.
        case comment(ReviewComment, String)
    }

    public static func apply(_ workspace: Workspace, frame: String, old: String, new: String, selector: String, description: String, x: Double = 0, y: Double = 0) throws -> Outcome {
        let path = DesignState.normalize(frame)
        let source = try workspace.read(path)
        let before = old.trimmingCharacters(in: .whitespacesAndNewlines), after = new.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !before.isEmpty, before != after else { throw MasonError("Nothing changed.") }
        // As typed, and as the source would escape it.
        for candidate in [before, escaped(before)] {
            let count = source.components(separatedBy: candidate).count - 1
            if count == 1 {
                let replacement = candidate == before ? after : escaped(after)
                try workspace.write(path, source.replacingOccurrences(of: candidate, with: replacement))
                return .written(DesignWords.textChanged(DesignState.name(of: path), old: before, new: after))
            }
            if count > 1 { break }
        }
        let comment = try DesignComments.make(frame: path, selector: selector, text: before, description: description, x: x, y: y, note: "Change the text “\(before)” to “\(after)”.")
        return .comment(comment, DesignWords.ambiguous(before))
    }

    static func escaped(_ text: String) -> String {
        text.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;").replacingOccurrences(of: ">", with: "&gt;")
    }

    /// Puts an edit's outcome in the session: the note shows in the thread under the latest request, a comment joins
    /// the chips, and a written change is told to the model with the next request, as an undo outside the
    /// conversation is.
    public static func record(_ outcome: Outcome, in session: inout Session) {
        let note: String
        switch outcome {
        case .written(let text):
            note = text
            DesignRecord.tell(&session, text)
        case .comment(let comment, let text):
            note = text
            session.comments = (session.comments ?? []) + [comment]
        }
        guard let last = session.turns.indices.last else { return }
        session.turns[last].notes = (session.turns[last].notes ?? []) + [TurnNote(at: session.activities.count, text: note)]
    }
}

/// Changes made in the Design tab (Edit text, Keep on knobs, Keep this one) are file changes of the session, so the
/// Changes list, Undo file and Undo all cover them (§4.7). They are kept beside the latest request's own, merged per file
/// as the model's writes are: they are yours, so Undo run and Rewind leave them (docs/design/review-fixes.md §2). A session
/// with no request yet gets a turn of its own named by what was done.
public enum DesignRecord {
    /// Said when the Design tab is asked to change files while a run works on the session.
    public static let busy = "Mason is working on this session. Change the design when the run ends."
    /// Heads the user's own design changes, told to the model once with the next request.
    public static let header = "The user changed the design files themselves since your last reply. Keep these changes:"

    /// Adds one change to what the next request tells the model, under `header`.
    public static func tell(_ session: inout Session, _ line: String) {
        let item = "- " + line
        guard let note = session.pendingNote, !note.isEmpty else { session.pendingNote = header + "\n" + item; return }
        session.pendingNote = note.contains(header) ? note + "\n" + item : note + "\n\n" + header + "\n" + item
    }

    /// The files' text before a change; nil for a file that does not exist. One that is there and can't be read is an error
    /// before anything is written: Undo could not bring back what is in it, and would remove the file as a new one.
    public static func read(_ workspace: Workspace, _ paths: [String]) throws -> [String: String?] {
        var found: [String: String?] = [:]
        for path in paths { found[path] = try workspace.exists(path) ? workspace.read(path) : nil }
        return found
    }

    /// Records what changed in `paths` since `before`. Returns the paths that changed.
    @discardableResult
    public static func record(_ session: inout Session, workspace: Workspace, before: [String: String?], paths: [String], note: String) -> [String] {
        var changed: [String] = []
        for path in paths {
            let old = before[path] ?? nil
            let new: String? = workspace.exists(path) ? (try? workspace.read(path)) : nil
            guard old != new else { continue }
            let change = FileChange(path: path, before: old, after: new ?? "", afterMissing: new == nil ? true : nil, yours: true)
            if session.turns.isEmpty {
                var turn = Turn(request: note, firstActivity: session.activities.count)
                turn.started = Date(); turn.finished = Date()
                turn.firstMessage = session.messages.count
                turn.changes = [change]
                session.turns.append(turn)
            } else { session.turns[session.turns.count - 1].add(yours: change) }
            let turn = session.turns[session.turns.count - 1].id
            // That you kept or undid the file was said of how it was before this.
            session.decisions?.removeAll { $0.path == path && $0.turn == turn }
            changed.append(path)
            // A user change of a frame is a version of it, and the frame is not checked until Mason looks again
            // (design-live.md §1, §5).
            if let new, DesignState.isFramePath(path, root: DesignState.root(workspace)) {
                DesignVersions.save(workspace, frame: path, content: new, who: "you", request: note)
                DesignChecks.wrote(&session, path)
            }
        }
        if !changed.isEmpty { DesignHub.shared.post(workspace: session.workspace, paths: changed) }
        return changed
    }

    /// Edit text, recorded: written back or sent as a comment, with the thread note.
    public static func textEdit(_ session: inout Session, workspace: Workspace, frame: String, old: String, new: String, selector: String, description: String,
                                x: Double = 0, y: Double = 0) throws -> DesignTextEdit.Outcome {
        let path = DesignState.normalize(frame)
        let before = try read(workspace, [path])
        let outcome = try DesignTextEdit.apply(workspace, frame: path, old: old, new: new, selector: selector, description: description, x: x, y: y)
        DesignTextEdit.record(outcome, in: &session)
        if case .written(let note) = outcome { record(&session, workspace: workspace, before: before, paths: [path], note: note) }
        return outcome
    }

    /// Keep on knobs, recorded: each changed value written into the frame or tokens.css.
    public static func keepKnobs(_ session: inout Session, workspace: Workspace, values: [(DesignKnob, String)], frame: DesignFrame, state: DesignState) throws -> [String] {
        // Only the files these knobs are in have to be readable.
        var files: [String] = []
        if values.contains(where: { $0.0.source == .frame }) { files.append(frame.path) }
        if let tokens = state.system?.tokensFile, values.contains(where: { $0.0.source == .tokens }) { files.append(tokens) }
        let before = try read(workspace, files)
        var lines: [String] = []
        for (knob, value) in values {
            let file = try DesignKnobs.keep(workspace, knob: knob, value: value, frame: frame, state: state)
            lines.append("Set \(knob.variable) to \(value) in \(file)")
        }
        let changed = record(&session, workspace: workspace, before: before, paths: files, note: "Kept knobs on \(frame.name)")
        if !changed.isEmpty { for line in lines { tell(&session, line) } }
        return changed
    }

    /// Keep this one, recorded: the renames are changes of every file involved, so Undo puts them all back.
    public static func keepVariant(_ session: inout Session, workspace: Workspace, chosen: String, state: DesignState) throws -> [(from: String, to: String)] {
        let pick = DesignState.normalize(chosen)
        guard let original = state.frame(pick)?.variantOf else { throw MasonError("\(pick) is not a variant.") }
        let involved = [original] + state.frames.filter { $0.variantOf == original }.map(\.path)
        let before = try read(workspace, involved)
        // What Keep this one replaces is saved as versions first, so nothing a variant did is lost (design-live.md §5).
        for path in involved { if let text = before[path] ?? nil { DesignVersions.save(workspace, frame: path, content: text, who: path == pick ? "mason" : "you", request: DesignWords.keepThisOne) } }
        let moves = try DesignVariants.keep(workspace, chosen: pick, state: state)
        let paths = involved + moves.map(\.to).filter { !involved.contains($0) }
        record(&session, workspace: workspace, before: before, paths: paths, note: DesignWords.keepThisOne + ": " + DesignState.name(of: pick))
        tell(&session, "Kept \(pick) as \(original); the other versions moved to \(state.root)/old/")
        return moves
    }
}

/// Code blocks in a reply (§4.1): an ```svg block is drawn as a still picture as it streams, and an ```html block
/// can become a frame with Open in Design.
public enum DesignInline {
    public struct Block: Equatable, Sendable {
        public enum Kind: String, Sendable { case svg, html }
        public var kind: Kind
        public var text: String
        /// False while the block is still streaming (no closing fence yet).
        public var complete: Bool
        /// Its place among the reply's blocks of the same kind, from 1.
        public var number: Int
    }

    /// The svg and html blocks of a reply, in order, the last one possibly still open.
    public static func blocks(_ answer: String) -> [Block] {
        var found: [Block] = [], counts: [Block.Kind: Int] = [:]
        // An ```xml block counts as SVG when what it holds starts with <svg.
        var open: (kind: Block.Kind, lines: [String], xml: Bool)?
        // Inside a fence of another language, whose lines are not looked at.
        var other = false
        func close(_ current: (kind: Block.Kind, lines: [String], xml: Bool), complete: Bool) {
            let text = current.lines.joined(separator: "\n")
            if current.xml, !text.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().hasPrefix("<svg") { return }
            counts[current.kind, default: 0] += 1
            found.append(Block(kind: current.kind, text: text, complete: complete, number: counts[current.kind]!))
        }
        for line in answer.components(separatedBy: "\n") {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if other { if trimmed.hasPrefix("```") { other = false }; continue }
            if let current = open {
                if trimmed.hasPrefix("```") { close(current, complete: true); open = nil } else { open?.lines.append(line) }
                continue
            }
            guard trimmed.hasPrefix("```") else { continue }
            let word = trimmed.dropFirst(3).trimmingCharacters(in: .whitespaces).lowercased()
            if word == "xml" { open = (.svg, [], true) } else if let kind = Block.Kind(rawValue: word) { open = (kind, [], false) } else { other = true }
        }
        if let current = open { close(current, complete: false) }
        return found
    }

    /// Inline pictures are fitted inside 560×420, keeping their shape; never drawn larger than they are.
    public static let fitWidth = 560, fitHeight = 420
    public static func fitted(_ svg: String) -> (width: Int, height: Int) {
        guard let (width, height) = DesignState.svgSize(svg), width > 0, height > 0 else { return (fitWidth, fitHeight) }
        let scale = min(1, Double(fitWidth) / Double(width), Double(fitHeight) / Double(height))
        return (max(1, Int((Double(width) * scale).rounded())), max(1, Int((Double(height) * scale).rounded())))
    }

    /// A streaming SVG drawn so far: the text up to its last complete tag, closed, so it can be drawn as it grows.
    /// Scripts and event handlers are taken out: the picture is still.
    public static func still(_ svg: String, complete: Bool) -> String {
        var text = svg
        if !complete, let end = text.range(of: ">", options: .backwards) { text = String(text[..<end.upperBound]) }
        text = text.replacingOccurrences(of: #"<script[\s\S]*?(</script>|$)"#, with: "", options: [.regularExpression, .caseInsensitive])
        text = text.replacingOccurrences(of: #"\son[a-z]+\s*=\s*("[^"]*"|'[^']*')"#, with: "", options: [.regularExpression, .caseInsensitive])
        if !complete, text.contains("<svg"), !text.contains("</svg>") { text += "</svg>" }
        return text
    }

    /// The frame an ```html block becomes: named from its <title>, else reply-N, never over an existing file.
    public static func frameName(_ html: String, number: Int, root: String, workspace: Workspace) -> String {
        var stem = "reply-\(number)"
        if let match = html.range(of: #"<title[^>]*>([\s\S]*?)</title>"#, options: [.regularExpression, .caseInsensitive]) {
            let title = String(html[match]).replacingOccurrences(of: #"<[^>]+>"#, with: "", options: .regularExpression)
            let slug = title.lowercased().map { $0.isLetter || $0.isNumber ? String($0) : "-" }.joined()
                .split(separator: "-").joined(separator: "-")
            if !slug.isEmpty { stem = String(slug.prefix(48)) }
        }
        var path = "\(root)/\(stem).html", count = 2
        while workspace.exists(path) { path = "\(root)/\(stem)-\(count).html"; count += 1 }
        return path
    }

    /// Open in Design on an ```html block: writes it as a new frame, recorded as a change of the session.
    public static func saveFrame(_ session: inout Session, workspace: Workspace, block: Block) throws -> String {
        let root = DesignState.root(workspace)
        let path = frameName(block.text, number: block.number, root: root, workspace: workspace)
        try workspace.write(path, block.text)
        DesignRecord.record(&session, workspace: workspace, before: [path: nil], paths: [path], note: "Opened a reply's page in Design")
        DesignRecord.tell(&session, "Saved the page from your reply as \(path)")
        return path
    }

    /// The command line's copy of an ```svg block: .mason/out/reply-N.svg (a free name). Returns the path shown.
    public static func saveSVG(_ block: Block, workspace: Workspace) throws -> String {
        let folder = try workspace.resolve(".mason/out")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let file = DesignExport.free("reply-\(block.number).svg", in: folder, mark: "-")
        try still(block.text, complete: true).write(to: file, atomically: true, encoding: .utf8)
        return ".mason/out/" + file.lastPathComponent
    }
}

/// Keep on a knob writes its value into the file it came from: the frame, or the design system's tokens.css (§4.3).
public enum DesignKnobs {
    public static func keep(_ workspace: Workspace, knob: DesignKnob, value: String, frame: DesignFrame, state: DesignState) throws -> String {
        guard let file = knob.source == .frame ? frame.path : state.system?.tokensFile else { throw MasonError("There is no tokens.css to keep this in.") }
        let text = try workspace.read(file)
        let changed = try replace(knob.variable, with: value, in: text)
        try workspace.write(file, changed)
        return file
    }

    /// The first declaration of a variable with a new value; its knob comment stays.
    public static func replace(_ variable: String, with value: String, in text: String) throws -> String {
        let clean = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty, !clean.contains(";"), !clean.contains("}"), !clean.contains("\n") else { throw MasonError("That is not a value a CSS variable can hold.") }
        let pattern = "(" + NSRegularExpression.escapedPattern(for: variable) + #"\s*:\s*)([^;}]*)"#
        guard let expression = try? NSRegularExpression(pattern: pattern), let match = expression.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              let range = Range(match.range(at: 2), in: text) else { throw MasonError("\(variable) is not declared in that file.") }
        var changed = text
        changed.replaceSubrange(range, with: clean)
        return changed
    }
}

/// Variants of a frame (§4.5): each a helper on the same model writing name.vN.html beside it.
public enum DesignVariants {
    /// The next free variant files: design/home.html → design/home.v2.html, design/home.v3.html…
    public static func files(for frame: String, count: Int, existing: [String]) -> [String] {
        let path = DesignState.normalize(frame)
        let original = Rx.first(#"^(.*)\.v\d+\.(html?|svg)$"#, in: path).map { $0[1] + "." + $0[2] } ?? path
        let base = (original as NSString).deletingPathExtension, ext = (original as NSString).pathExtension
        var found: [String] = [], number = 2
        while found.count < count, number < 100 {
            let name = "\(base).v\(number).\(ext)"
            if !existing.contains(name) { found.append(name) }
            number += 1
        }
        return found
    }

    /// The helper's task for one variant.
    public static func task(frame: String, file: String, index: Int, of count: Int, direction: String) -> String {
        let way = direction.trimmingCharacters(in: .whitespacesAndNewlines)
        return "Make variant \(index) of \(count) of \(frame) as \(file): the same content and purpose, in a visibly different design direction"
            + (way.isEmpty ? "" : " (\(way))") + ". Read \(frame) first. Keep it one self-contained frame with the same <meta name=\"mason:frame\">, linking design/tokens.css when it exists and using its variables. Look at it with view_design before you finish."
    }

    /// Keep this one: the chosen variant takes the original's name; the original and the other variants move to
    /// design/old/. Returns what moved where.
    @discardableResult
    public static func keep(_ workspace: Workspace, chosen: String, state: DesignState) throws -> [(from: String, to: String)] {
        let pick = DesignState.normalize(chosen)
        guard let picked = state.frame(pick), let original = picked.variantOf else { throw MasonError("\(pick) is not a variant.") }
        let others = state.frames.filter { $0.variantOf == original && $0.path != pick }.map(\.path)
        var moves: [(String, String)] = []
        let old = state.root + "/old/"
        func free(_ path: String) -> String {
            let inside = DesignState.name(of: path)
            var target = old + inside, number = 2
            while workspace.exists(target) {
                target = old + (inside as NSString).deletingPathExtension + "-\(number)." + (inside as NSString).pathExtension
                number += 1
            }
            return target
        }
        for path in ([original] + others) where workspace.exists(path) {
            let target = free(path)
            try FileManager.default.createDirectory(at: try workspace.resolve(target).deletingLastPathComponent(), withIntermediateDirectories: true)
            try FileManager.default.moveItem(at: try workspace.resolve(path), to: try workspace.resolve(target))
            moves.append((path, target))
        }
        try FileManager.default.moveItem(at: try workspace.resolve(pick), to: try workspace.resolve(original))
        moves.append((pick, original))
        DesignHub.shared.post(workspace: workspace.root.path, paths: moves.flatMap { [$0.0, $0.1] })
        return moves
    }
}

// MARK: thread cards (§9.3)

/// The design cards at the end of a run: "Drew N frames" and "Made the … design system". Built from the run's changes
/// and the design state, so the card, the tab and `/design` agree.
public struct DesignCard: Equatable, Sendable {
    public enum Kind: String, Sendable { case frames, system, review }
    public struct Row: Equatable, Sendable {
        public var path: String; public var name: String; public var size: String
        /// `✓ Checked`, `2 issues` or `Not checked` (design-live.md §1); nil when this session has no record of the frame.
        public var check: String? = nil
        public var caption: DesignFrameCheck.Caption? = nil
    }
    public struct Swatch: Equatable, Sendable { public var name: String; public var value: String }
    public var kind: Kind
    public var headline: String
    public var line: String
    public var rows: [Row] = []
    public var swatches: [Swatch] = []
    /// `Display · Heading · Body` and the font family.
    public var typeLine = ""
    public var components: [String] = []
    /// The tokens the samples are drawn with: accent, surface, ink and radius.
    public var sample: [String: String] = [:]
    public var action: String
    /// The frame Open in Design focuses.
    public var focus: String?

    /// The frames a run wrote, and those you changed after it, that are still there.
    public static func framesWritten(_ turn: Turn, state: DesignState) -> [DesignFrame] {
        guard !turn.undone else { return [] }
        return turn.listed.filter { !$0.deleted }.compactMap { state.frame($0.path) }
    }

    /// True when the run also changed files that are not frames, so Ready to review shows below.
    public static func otherChanges(_ turn: Turn, state: DesignState) -> Bool {
        turn.changes.contains { !DesignState.isFramePath($0.path, root: state.root) }
    }

    public static func cards(_ turn: Turn, state: DesignState, workspace: Workspace?, session: Session? = nil) -> [DesignCard] {
        var cards: [DesignCard] = []
        let frames = framesWritten(turn, state: state)
        if !frames.isEmpty {
            var card = DesignCard(kind: .frames, headline: DesignWords.drew(frames.count), line: DesignWords.systemLine(state.system?.name), action: DesignWords.openInDesign)
            card.rows = frames.map { frame in
                let check = DesignChecks.caption(session, frame: frame.path, workspace: workspace)
                return Row(path: frame.path, name: frame.name, size: frame.size, check: check?.captionText, caption: check?.caption)
            }
            card.focus = frames.first?.path
            cards.append(card)
        }
        // A design system read from the project waits for its review (design-live.md §4).
        if !turn.undone, let workspace, turn.changes.contains(where: { $0.path.hasPrefix(DesignProposal.folder + "/") && !$0.deleted }),
           let card = DesignProposal.reviewCard(workspace, session: session) {
            cards.append(card)
        }
        if !turn.undone, let system = state.systems.first(where: { system in
            [system.designFile, system.tokensFile].compactMap { $0 }.allSatisfy { file in turn.listed.contains { $0.path == file && !$0.deleted } } && system.designFile != nil && system.tokensFile != nil
        }) {
            let tokens = system.tokensFile.flatMap { try? workspace?.read($0) }.map(DesignState.tokens) ?? state.tokens
            var card = DesignCard(kind: .system, headline: DesignWords.made(system.name), line: DesignWords.madeLine, action: DesignWords.open)
            card.swatches = tokens.filter { $0.kind == .color }.prefix(5).map { Swatch(name: DesignState.label($0.name), value: $0.value) }
            let family = tokens.first { $0.name.hasPrefix("--font") && !$0.name.contains("size") && !$0.name.contains("weight") }?.value
            card.typeLine = "Display · Heading · Body" + (family.map { " · " + ($0.split(separator: ",").first.map { $0.trimmingCharacters(in: CharacterSet(charactersIn: " \"'")) } ?? $0) } ?? "")
            let design = system.designFile.flatMap { try? workspace?.read($0) } ?? ""
            card.components = DesignCard.components(design)
            func first(_ words: [String], kind: DesignToken.Kind?) -> String? {
                tokens.first { token in (kind == nil || token.kind == kind) && words.contains { token.name.lowercased().contains($0) } }?.value
            }
            card.sample = ["accent": first(["accent", "primary", "brand"], kind: .color) ?? tokens.first { $0.kind == .color }?.value ?? "",
                           "surface": first(["surface", "background", "bg"], kind: .color) ?? "",
                           "ink": first(["ink", "text", "foreground", "fg"], kind: .color) ?? "",
                           "radius": first(["radius"], kind: nil) ?? ""]
            card.focus = state.frames.first?.path
            cards.append(card)
        }
        return cards
    }

    /// Up to three component names from DESIGN.md's components section.
    public static func components(_ design: String) -> [String] {
        var inside = false, names: [String] = []
        for line in design.components(separatedBy: "\n") {
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("#") {
                if inside, trimmed.hasPrefix("## ") { break }
                inside = trimmed.lowercased().contains("component")
                if inside, trimmed.hasPrefix("### ") { names.append(String(trimmed.dropFirst(4))) }
                continue
            }
            if inside, trimmed.hasPrefix("- ") || trimmed.hasPrefix("* ") {
                let item = String(trimmed.dropFirst(2)).replacingOccurrences(of: "**", with: "")
                names.append(String(item.split(whereSeparator: { ":—–(".contains($0) }).first ?? Substring(item)).trimmingCharacters(in: .whitespaces))
            }
            if names.count >= 3 { break }
        }
        return Array(names.filter { !$0.isEmpty }.prefix(3))
    }
}

// MARK: the hand-off from mason to the app (§9.4)

public enum DesignHandOff {
    public static let bundleIdentifier = "site.masonagent.MasonAgent"
    /// Posted to a running app, with the session file as the object and the frame in userInfo["design"].
    public static let notification = "site.masonagent.MasonAgent.openSession"

    public static func arguments(file: String, frame: String?) -> [String] {
        ["--open-session", file] + (frame.map { ["--design", $0] } ?? [])
    }

    /// `--open-session FILE [--design FRAME]` from the app's launch arguments, or nil.
    public static func parse(_ arguments: [String]) -> (file: String, frame: String?)? {
        guard let at = arguments.firstIndex(of: "--open-session"), at + 1 < arguments.count else { return nil }
        let file = arguments[at + 1]
        guard !file.hasPrefix("--") else { return nil }
        var frame: String?
        if let design = arguments.firstIndex(of: "--design"), design + 1 < arguments.count, !arguments[design + 1].hasPrefix("--") { frame = arguments[design + 1] }
        return (file, frame)
    }

    /// The session as a file the app reads: saved, exported with the session transfer, under the data folder.
    public static func export(_ session: Session, home: URL = DataHome.url) throws -> URL {
        let folder = home.appendingPathComponent("handoff")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let file = folder.appendingPathComponent(session.id.uuidString + ".json")
        try SessionTransfer.export(session, sanitize: false).write(to: file, options: .atomic)
        return file
    }

    /// The app's side: a session it already has is opened, not duplicated; another is added with its comments.
    public static func adopt(_ file: URL, store: SessionStore) throws -> Session {
        let data = try Data(contentsOf: file)
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        if let exported = try? decoder.decode(SessionTransfer.Exported.self, from: data) {
            if let known = store.reload(exported.session.id) ?? store.session(exported.session.id) {
                // The terminal's latest: its turns, messages and comments replace what the store had saved.
                var latest = exported.session
                latest.updated = Date()
                if latest.turns.count >= known.turns.count { try store.save(latest); return latest }
                return known
            }
            var imported = try SessionTransfer.importSession(data, store: store, workspace: exported.session.workspace)
            imported.comments = exported.session.comments
            try store.save(imported)
            return imported
        }
        throw MasonError("That file is not a Mason session export.")
    }
}

// MARK: streaming a frame as it is written

public enum DesignDraft {
    /// The text of the `content` argument written so far, from a write_file call's partial JSON arguments.
    public static func partialContent(_ arguments: String) -> String? {
        guard let start = arguments.range(of: #""content"\s*:\s*""#, options: .regularExpression) else { return nil }
        var out = "", scalars = arguments[start.upperBound...].unicodeScalars.makeIterator()
        var pendingHigh: UInt32?
        while let c = scalars.next() {
            if c == "\"" { break }
            if c != "\\" { out.unicodeScalars.append(c); continue }
            guard let e = scalars.next() else { break }
            switch e {
            case "n": out += "\n"
            case "t": out += "\t"
            case "r": out += "\r"
            case "b": out += "\u{08}"
            case "f": out += "\u{0C}"
            case "u":
                var hex = ""
                for _ in 0..<4 { if let h = scalars.next() { hex.unicodeScalars.append(h) } }
                guard hex.count == 4, let code = UInt32(hex, radix: 16) else { return out }
                if (0xD800...0xDBFF).contains(code) { pendingHigh = code; continue }
                if (0xDC00...0xDFFF).contains(code), let high = pendingHigh {
                    pendingHigh = nil
                    if let scalar = Unicode.Scalar(0x10000 + ((high - 0xD800) << 10) + (code - 0xDC00)) { out.unicodeScalars.append(scalar) }
                    continue
                }
                if let scalar = Unicode.Scalar(code) { out.unicodeScalars.append(scalar) }
            default: out.unicodeScalars.append(e)
            }
        }
        return out
    }

    /// The write_file calls whose drafts are sent: a frame under design/.
    public static func wanted(tool: String, path: String?) -> Bool {
        guard let path, ["write_file", "create_file", "replace_file"].contains(tool) else { return false }
        return DesignState.isFramePath(path, root: "design") || DesignState.isFramePath(path, root: "designs")
    }
}

/// What a focused frame in the Design tab runs before the frame's own scripts (§4.2, §4.3): Comment picks the clicked
/// element, Edit text makes the clicked text editable and reports the change, and knobs set CSS variables live. It
/// posts JSON to the app's "mason" message handler; the frame itself is not changed until the user keeps something.
public enum DesignFrameScript {
    public static let source = #"""
        (function () {
          if (window.__masonDesign) return;
          var tool = 'none', box = null;
          function selector(element) {
            var parts = [];
            while (element && element.nodeType === 1 && element !== document.documentElement) {
              if (element.id) { parts.unshift('#' + CSS.escape(element.id)); break; }
              var part = element.tagName.toLowerCase();
              var same = Array.prototype.filter.call(element.parentNode ? element.parentNode.children : [], function (c) { return c.tagName === element.tagName; });
              if (same.length > 1) part += ':nth-of-type(' + (same.indexOf(element) + 1) + ')';
              parts.unshift(part);
              element = element.parentElement;
            }
            return parts.join(' > ');
          }
          var words = { h1: 'heading', h2: 'heading', h3: 'heading', h4: 'heading', h5: 'heading', h6: 'heading', a: 'link', button: 'button',
                        img: 'picture', p: 'paragraph', input: 'field', textarea: 'field', li: 'list item', nav: 'navigation', header: 'header',
                        footer: 'footer', section: 'section', svg: 'drawing', label: 'label', span: 'text', div: 'box' };
          function describe(element) {
            var kind = element.getAttribute('role') || words[element.tagName.toLowerCase()] || element.tagName.toLowerCase();
            var label = String(element.getAttribute('aria-label') || element.innerText || element.getAttribute('alt') || '').trim().replace(/\s+/g, ' ');
            return label && label.length <= 24 ? label + ' ' + kind : kind;
          }
          function text(element) { return String(element.innerText || element.textContent || '').trim().replace(/\s+/g, ' ').slice(0, 200); }
          function post(message) { try { window.webkit.messageHandlers.mason.postMessage(JSON.stringify(message)); } catch (e) {} }
          var markColor = '#e8590c';
          function mark(element) {
            if (!element) { if (box) box.style.display = 'none'; return; }
            if (!box) {
              box = document.createElement('div');
              box.style.cssText = 'position:fixed;pointer-events:none;z-index:2147483647;border:2px solid ' + markColor + ';border-radius:2px;box-sizing:border-box';
              (document.body || document.documentElement).appendChild(box);
            }
            var place = element.getBoundingClientRect();
            box.style.display = 'block';
            box.style.left = place.left + 'px'; box.style.top = place.top + 'px'; box.style.width = place.width + 'px'; box.style.height = place.height + 'px';
          }
          // Select (design-live.md §3): the element's short name, its computed values and the tokens they come from.
          var props = ['font-family','font-size','font-weight','line-height','color','width','height','padding','margin','gap','border-radius','border','background-color','box-shadow','opacity','display','flex-direction','align-items','justify-content'];
          function short(e) {
            if (!e || e.nodeType !== 1) return '';
            if (e.id) return '#' + e.id;
            var cls = typeof e.className === 'string' ? e.className.trim().split(/\s+/).filter(Boolean)[0] : '';
            return e.tagName.toLowerCase() + (cls ? '.' + cls : '');
          }
          function tokensOf(e) {
            var found = {}, sheets = document.styleSheets;
            function look(style) { for (var i = 0; i < props.length; i++) { var v = style.getPropertyValue(props[i]); var m = /var\(\s*(--[\w-]+)/.exec(v || ''); if (m) found[props[i]] = m[1]; } }
            for (var s = 0; s < sheets.length; s++) {
              var rules; try { rules = sheets[s].cssRules; } catch (x) { continue; }
              for (var r = 0; rules && r < rules.length; r++) { var rule = rules[r]; try { if (rule.selectorText && e.matches(rule.selectorText)) look(rule.style); } catch (x) {} }
            }
            look(e.style);
            return found;
          }
          function selected(e) {
            var cs = getComputedStyle(e), styles = {}, b = e.getBoundingClientRect();
            for (var i = 0; i < props.length; i++) styles[props[i]] = cs.getPropertyValue(props[i]);
            return { selector: selector(e), label: short(e), tag: e.tagName.toLowerCase(), id: e.id || '', text: text(e).slice(0, 80), styles: styles, tokens: tokensOf(e),
                     x: Math.round(b.left + window.scrollX), y: Math.round(b.top + window.scrollY), w: Math.round(b.width), h: Math.round(b.height) };
          }
          var chosen = [], outlines = [], drag = null, band = null, dragged = false;
          function outline(list) {
            outlines.forEach(function (o) { o.remove(); }); outlines = [];
            list.forEach(function (e) {
              var b = e.getBoundingClientRect(), o = document.createElement('div');
              o.style.cssText = 'position:absolute;pointer-events:none;z-index:2147483646;border:2px solid ' + markColor + ';box-sizing:border-box;left:' + (b.left + window.scrollX) + 'px;top:' + (b.top + window.scrollY) + 'px;width:' + b.width + 'px;height:' + b.height + 'px';
              var tag = document.createElement('span');
              tag.textContent = short(e) + ' · ' + Math.round(b.width) + '×' + Math.round(b.height);
              tag.style.cssText = 'position:absolute;left:100%;top:0;margin-left:6px;white-space:nowrap;font:600 11px ui-monospace,monospace;background:' + markColor + ';color:#fff;padding:2px 5px;border-radius:3px';
              o.appendChild(tag);
              (document.body || document.documentElement).appendChild(o); outlines.push(o);
            });
          }
          document.addEventListener('mousedown', function (event) {
            if (tool !== 'select') return;
            drag = { x: event.clientX, y: event.clientY }; dragged = false;
          }, true);
          document.addEventListener('mousemove', function (event) {
            if (tool !== 'select' || !drag) return;
            var w = event.clientX - drag.x, h = event.clientY - drag.y;
            if (!dragged && Math.abs(w) + Math.abs(h) < 6) return;
            dragged = true;
            if (!band) { band = document.createElement('div'); band.style.cssText = 'position:fixed;pointer-events:none;z-index:2147483647;border:1px dashed ' + markColor + ';background:transparent'; (document.body || document.documentElement).appendChild(band); }
            band.style.left = Math.min(drag.x, event.clientX) + 'px'; band.style.top = Math.min(drag.y, event.clientY) + 'px';
            band.style.width = Math.abs(w) + 'px'; band.style.height = Math.abs(h) + 'px';
          }, true);
          document.addEventListener('mouseup', function (event) {
            if (tool !== 'select' || !drag) return;
            var start = drag; drag = null;
            if (band) { band.remove(); band = null; }
            if (!dragged) return;
            var left = Math.min(start.x, event.clientX), right = Math.max(start.x, event.clientX), top = Math.min(start.y, event.clientY), bottom = Math.max(start.y, event.clientY);
            var all = document.body ? document.body.querySelectorAll('*') : [], picked = [];
            for (var i = 0; i < all.length && picked.length < 20; i++) {
              var e = all[i], b = e.getBoundingClientRect();
              if (b.width < 1 || b.height < 1 || b.left < left || b.right > right || b.top < top || b.bottom > bottom) continue;
              if (picked.some(function (p) { return p.contains(e); })) continue;
              picked.push(e);
            }
            if (picked.length) { chosen = picked; outline(picked); post({ kind: 'select', items: picked.map(selected) }); }
          }, true);
          document.addEventListener('mouseover', function (event) { if (tool !== 'none') mark(event.target); }, true);
          document.addEventListener('click', function (event) {
            if (tool === 'none') return;
            var element = event.target;
            if (tool === 'select') {
              event.preventDefault(); event.stopPropagation(); event.stopImmediatePropagation();
              if (dragged) { dragged = false; return; }
              chosen = [element]; outline(chosen); mark(null);
              post({ kind: 'select', items: [selected(element)] });
              return;
            }
            if (tool === 'text' && element.isContentEditable) return;
            event.preventDefault(); event.stopPropagation(); event.stopImmediatePropagation();
            var x = Math.round(event.clientX + window.scrollX), y = Math.round(event.clientY + window.scrollY);
            if (tool === 'comment') {
              post({ kind: 'pick', selector: selector(element), text: text(element), description: describe(element), x: x, y: y });
              return;
            }
            if (element.children.length > 0 && !text(element)) return;
            var before = text(element);
            mark(null);
            element.contentEditable = 'true';
            element.focus();
            element.addEventListener('blur', function done() {
              element.removeEventListener('blur', done);
              element.contentEditable = 'false';
              var after = text(element);
              if (after !== before) post({ kind: 'text', selector: selector(element), description: describe(element), old: before, new: after, x: x, y: y });
            });
          }, true);
          document.addEventListener('keydown', function (event) {
            if (event.key === 'Enter' && !event.shiftKey && document.activeElement && document.activeElement.isContentEditable) { event.preventDefault(); document.activeElement.blur(); }
          }, true);
          window.__masonDesign = {
            use: function (name) { tool = name; if (name === 'none') mark(null); if (name !== 'select') outline([]); },
            set: function (name, value) { document.documentElement.style.setProperty(name, value); },
            reset: function (name) { document.documentElement.style.removeProperty(name); },
            // Select's adjustments, live on the frame and never written to it.
            style: function (sel, name, value) { try { var e = document.querySelector(sel); if (e) { e.style.setProperty(name, value); if (chosen.indexOf(e) >= 0) outline(chosen); } } catch (x) {} },
            unstyle: function (sel, name) { try { var e = document.querySelector(sel); if (e) e.style.removeProperty(name); } catch (x) {} },
            // Draw: the frame's visible elements with their selector, own text and box (frame CSS pixels), so the host
            // names a mark by the same rule on every platform.
            elements: function () {
              var all = document.body ? document.body.querySelectorAll('*') : [], out = [];
              for (var i = 0; i < all.length && out.length < 3000; i++) {
                var e = all[i], b = e.getBoundingClientRect();
                if (b.width < 1 || b.height < 1) continue;
                var own = '';
                for (var c = e.firstChild; c; c = c.nextSibling) if (c.nodeType === 3) own += c.nodeValue;
                out.push({ selector: selector(e), text: own.replace(/\s+/g, ' ').trim().slice(0, 80),
                           x: b.left + window.scrollX, y: b.top + window.scrollY, w: b.width, h: b.height });
              }
              return out;
            },
            // The theme's light-mode accent, for Select's outline (design-live.md §3).
            accent: function (color) { markColor = color; if (chosen.length) outline(chosen); }
          };
        })();
        """#

    /// A message from the frame script.
    public enum Message: Equatable {
        /// Comment: an element was clicked; x and y are in the frame's own pixels.
        case pick(selector: String, text: String, description: String, x: Double, y: Double)
        /// Edit text: an element's text was changed in place.
        case text(selector: String, description: String, old: String, new: String, x: Double, y: Double)
        /// Select: one element clicked, or several dragged around (design-live.md §3).
        case select([DesignSelection])
        /// Play: a link was followed (§8).
        case follow(href: String)
    }

    public static func message(_ json: String) -> Message? {
        guard let object = try? JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any] else { return nil }
        if object["kind"] as? String == "select" {
            let items = (object["items"] as? [[String: Any]] ?? []).prefix(20).compactMap(DesignSelection.init(object:))
            return items.isEmpty ? nil : .select(Array(items))
        }
        if object["kind"] as? String == "follow" {
            guard let href = object["href"] as? String, !href.isEmpty, href.count <= 2000 else { return nil }
            return .follow(href: href)
        }
        guard let selector = object["selector"] as? String, !selector.isEmpty, selector.count <= 1000 else { return nil }
        func string(_ key: String, _ limit: Int = 200) -> String { String((object[key] as? String ?? "").prefix(limit)) }
        func number(_ key: String) -> Double { (object[key] as? NSNumber)?.doubleValue ?? 0 }
        switch object["kind"] as? String {
        case "pick": return .pick(selector: selector, text: string("text"), description: string("description", 60), x: number("x"), y: number("y"))
        case "text": return .text(selector: selector, description: string("description", 60), old: string("old"), new: string("new"), x: number("x"), y: number("y"))
        default: return nil
        }
    }

    /// The JavaScript that switches the focused frame's tool: none, comment or text.
    public static func use(_ tool: String) -> String { "window.__masonDesign && window.__masonDesign.use(\(quoted(tool)));" }
    /// Sets a knob's CSS variable on the frame, live.
    public static func set(_ variable: String, _ value: String) -> String { "window.__masonDesign && window.__masonDesign.set(\(quoted(variable)), \(quoted(value)));" }
    public static func reset(_ variable: String) -> String { "window.__masonDesign && window.__masonDesign.reset(\(quoted(variable)));" }
    /// The colour of Select's outlines: the theme family's light-mode accent, in both app themes.
    public static func accent(_ color: String) -> String { "window.__masonDesign && window.__masonDesign.accent(\(quoted(color)));" }
    /// Select's adjustments shown live on the element; the file is not changed.
    public static func style(_ selector: String, _ property: String, _ value: String) -> String {
        "window.__masonDesign && window.__masonDesign.style(\(quoted(selector)), \(quoted(property)), \(quoted(value)));"
    }
    public static func unstyle(_ selector: String, _ property: String) -> String {
        "window.__masonDesign && window.__masonDesign.unstyle(\(quoted(selector)), \(quoted(property)));"
    }

    /// Read before a frame redraws, and given back after: a redraw keeps the scroll (§4.1).
    public static let readScroll = "[window.scrollX || 0, window.scrollY || 0]"
    public static func scroll(_ point: [Double]) -> String? {
        guard point.count == 2, point.allSatisfy({ $0.isFinite }), point != [0, 0] else { return nil }
        return "window.scrollTo(\(Int(bounded: point[0])), \(Int(bounded: point[1])));"
    }

    static func quoted(_ text: String) -> String {
        let data = (try? JSONSerialization.data(withJSONObject: [text])) ?? Data("[\"\"]".utf8)
        return String(String(decoding: data, as: UTF8.self).dropFirst().dropLast())
    }
}
