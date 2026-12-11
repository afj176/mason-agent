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
    ]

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
