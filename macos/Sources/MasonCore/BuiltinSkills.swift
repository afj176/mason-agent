import Foundation

/// Built-in skills (docs/design/harness-like-codex-claude.md §2): know-how for one kind of project, moved word for word
/// out of the built-in prompt. Mason checks each one's "when" test itself (no model call) and adds the skills that match
/// to the request's context, the way a project skill is read with read_skill. The run's record lists them.
public enum BuiltinSkills {
    public struct Skill: Equatable {
        public let name: String
        public let when: String
        public let text: String
    }

    /// The text of each is the built-in prompt's line as it was, word for word (open models keep their scaffolding).
    public static let all: [Skill] = [
        Skill(name: "winui-project", when: "the project has a .csproj referencing Microsoft.WindowsAppSDK, or the request names WinUI",
              text: "Frameworks are usually packages, not SDK workloads or templates: when a template is missing, write the project files yourself and restore the packages (for example a WinUI 3 app is a hand-written csproj that references the Microsoft.WindowsAppSDK NuGet package; it needs no workload)."),
        Skill(name: "browser-javascript", when: "the project has .html with .js, and no build tool config",
              text: "For a browser HTML/CSS/JavaScript task, Node --check may validate JavaScript syntax without changing the project stack; it does not prove browser rendering or behavior."),
        Skill(name: "node-loader", when: "NODE_OPTIONS is set by Mason's Auto runtime", text: "Preserve Auto's NODE_OPTIONS loader settings."),
        // Design in Mason (design-tools.md §9.2): the frame rules, word for word, so small models get them without a
        // bigger prompt for everyone else.
        Skill(name: "design", when: "the project has design/ and the request concerns design, or the request asks to design, mock up, prototype or draw a page, screen, slide, deck, logo or icon",
              text: askFirst + " Design work in this project lives in design/. A frame is one self-contained .html or .svg file; set its size with <meta name=\"mason:frame\" content=\"1440x900\"> (Desktop 1440x900, Tablet 834x1194, Phone 390x844, Slide 1920x1080). For anything else, such as a poster, banner or email, also say what it is with <meta name=\"mason:kind\" content=\"Poster\">. Name another size of a page after it: mobile-home.html is home.html on a phone. A deck is a folder of slides ordered by file name. Link design/tokens.css and use its variables, never raw colours or sizes, so the design system stays the one source. Read design/DESIGN.md first when it exists. Frames load only local files: copy fonts and pictures into design/assets/. Declare a knob by putting /* knob: Label, min–max */ after a CSS variable. Look at every frame you write with view_design before you finish, and fix what it reports. When you have looked, pass verdict to view_design: ok, or the issues you still see, one per line. Omit if unknown. Never describe what you plan to check. Link screens with real links (<a href=\"shop.html\">) so the flow can be played. The Design tab redraws by itself when a file changes: never ask the user to refresh it. When the request already gives What, Look, Design system or References (Start a design sends them), do not ask about those; a Sketch look is a rough wireframe in greys."),
        Skill(name: "design-system", when: "the request is to make the project's design system",
              text: "Make the project's design system from what it already uses. Read its stylesheets, theme files and main components (buttons, cards, inputs, navigation) and any pictures or documents attached. Write design/DESIGN.md (purpose, voice, colours with names and uses, type scale, spacing, radius, components with their states) and design/tokens.css (the same as CSS variables: --color-*, --font-*, --text-*, --space-*, --radius-*). Use the values the code really uses; name what you inferred as inferred. DESIGN.md follows the open DESIGN.md layout: sections for Purpose, Colours, Type, Spacing, Components, and Do and don't; read a DESIGN.md another tool wrote as it is. When the request says to read it from this project, also read its fonts and logo, use browse_page with capture on the running preview when there is one, and write the proposal to .mason/design-proposal/DESIGN.md and .mason/design-proposal/tokens.css instead of design/: the user keeps or drops each item, and Mason writes the kept ones to design/."),
    ]

    /// The design skill's first words (run-fixes.md §6): ask before designing something new, as Claude does.
    public static let askFirst = "When the request is a new design and does not already say who it is for, how it should feel, and which pages or screens to draw, ask first: one short message with two or three questions, each with offered answers (use the ask tool). For example: who it is for; the look (offer three directions in a few words each, such as \"bright and playful\", \"clean and calm\", \"bold and editorial\"); which pages or screens. If the user says to just go, or the request already answers these, start drawing. Draw the first frame early so the user sees it in the Design tab."

    /// The request asks to design, mock up, prototype or draw a page, screen, slide, deck, logo or icon.
    public static func asksForDesign(_ request: String) -> Bool {
        request.range(of: #"\b(design|redesign|mock[ -]?up|prototype|wireframe|draw|sketch)\w*\b[^\n]{0,80}?\b(pages?|screens?|slides?|decks?|logos?|icons?|landing|frames?|banners?|posters?|mockups?)\b"#,
                      options: [.regularExpression, .caseInsensitive]) != nil
    }

    /// The request is about design work: frames, the design system, tokens, knobs, variants, or a file under design/.
    public static func concernsDesign(_ request: String) -> Bool {
        request.range(of: #"\b(design|designs|frames?|mock[ -]?ups?|prototypes?|wireframes?|slides?|decks?|tokens?|knobs?|variants?|colou?rs?|fonts?|typography|spacing|layout|logo|icon)\b"#,
                      options: [.regularExpression, .caseInsensitive]) != nil
    }

    /// The request is to make (or remake) the project's design system.
    public static func asksForSystem(_ request: String) -> Bool {
        request.range(of: #"\bdesign[ -]system\b"#, options: [.regularExpression, .caseInsensitive]) != nil
            && request.range(of: #"\b(make|create|build|write|generate|extract|set up|update|redo|refresh)\b"#, options: [.regularExpression, .caseInsensitive]) != nil
    }

    /// What the tests look at, so tests can give them without a real project.
    public struct Facts {
        /// Project-relative paths.
        public var files: [String]
        /// A project file's text, or nil.
        public var read: (String) -> String?
        public var request: String
        /// Mason's Auto runtime sets NODE_OPTIONS for this run. Never on macOS today.
        public var nodeOptionsByAuto = false
        public init(files: [String], read: @escaping (String) -> String?, request: String, nodeOptionsByAuto: Bool = false) {
            self.files = files; self.read = read; self.request = request; self.nodeOptionsByAuto = nodeOptionsByAuto
        }
    }

    /// A file that sets up a JavaScript build: package.json, tsconfig.json, or a tool's *.config.js / .mjs / .cjs / .ts.
    static func buildConfig(_ path: String) -> Bool {
        let name = (path as NSString).lastPathComponent.lowercased()
        if name == "package.json" || name == "tsconfig.json" { return true }
        return [".config.js", ".config.mjs", ".config.cjs", ".config.ts"].contains { name.hasSuffix($0) }
    }

    /// The names of the skills whose test matches, in the order of `all`.
    public static func matching(_ facts: Facts) -> [String] {
        var winui = facts.request.lowercased().contains("winui")
        var html = false, script = false, built = false
        for path in facts.files {
            let kind = (path as NSString).pathExtension.lowercased()
            if !winui, kind == "csproj", facts.read(path)?.contains("Microsoft.WindowsAppSDK") == true { winui = true }
            html = html || kind == "html" || kind == "htm"
            script = script || kind == "js" || kind == "mjs"
            built = built || buildConfig(path)
        }
        var found: [String] = []
        if winui { found.append("winui-project") }
        if html && script && !built { found.append("browser-javascript") }
        if facts.nodeOptionsByAuto { found.append("node-loader") }
        let designFolder = facts.files.contains { $0.hasPrefix("design/") || $0.hasPrefix("designs/") }
        if asksForDesign(facts.request) || asksForSystem(facts.request) || (designFolder && concernsDesign(facts.request)) { found.append("design") }
        if asksForSystem(facts.request) { found.append("design-system") }
        return found
    }

    /// The skills that match a request in a project.
    public static func matching(_ workspace: Workspace, request: String) -> [String] {
        let files = (try? workspace.files(limit: 5000).paths) ?? []
        return matching(Facts(files: files, read: { try? workspace.read($0) }, request: request))
    }

    /// The text added to the request's context for these skills, or empty.
    public static func context(_ names: [String]) -> String {
        names.compactMap { name in all.first { $0.name == name } }
            .map { "Built-in skill \($0.name) (added because \($0.when)):\n\($0.text)\n" }.joined()
    }
}
