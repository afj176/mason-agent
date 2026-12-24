import XCTest
@testable import MasonCore

/// Saved rules for commands and edits (docs/design/review-fixes.md §1): what they answer for, what "Always allow…" offers
/// and how a rule is made. shared/tests/command-rules.json holds the cases every platform runs.
final class SavedRulesTests: XCTestCase {
    typealias Rule = ApprovalRules.Rule

    /// A Mac that has only the programs, folders and variables a test names.
    private final class Sheet: RuleLookups, @unchecked Sendable {
        /// The files a name runs, in the order PATH finds them.
        var programs: [String: [String]] = [:]
        var links: [String: String] = [:], missing: Set<String> = [], variables: Set<String> = [], ignoresCase = false

        override func onPath(_ name: String, folder: String?, outside: String?) -> String? {
            let found = programs[name] ?? (ignoresCase ? programs[name.lowercased()]?.map { RulePaths.folder($0) + "/" + name } : nil)
            return found?.first { file in outside.map { !RulePaths.within($0, file) } ?? true }
        }
        override func canEnter(_ folder: String) -> Bool { !missing.contains(folder) }
        override func real(_ path: String) -> String {
            links.first { RulePaths.within($0.key, path) }.map { $0.value + path.dropFirst($0.key.count) } ?? path
        }
        override func same(_ one: String, _ other: String) -> Bool { ignoresCase ? one.lowercased() == other.lowercased() : one == other }
        override func isSet(_ variable: String) -> Bool { variables.contains(variable) }
    }

    private struct Shared: Decodable {
        struct Programs: Decodable { var unix: [String: String] }
        struct Command: Decodable { var shell: String?; var command: String; var allow: [String]?; var deny: [String]?; var expect: String; var windows: Bool? }
        struct Suggestion: Decodable { var shell: String?; var command: String; var suggest: String?; var windows: Bool? }
        struct Edit: Decodable { var paths: [String]; var allow: [String]?; var deny: [String]?; var expect: String; var windows: Bool? }
        struct EditSuggestion: Decodable { var path: String; var suggest: String }
        struct Name: Decodable { var tool: String; var name: String; var allow: [String]?; var deny: [String]?; var expect: String; var windows: Bool? }
        struct Typed: Decodable { var line: String; var allow: [String]?; var deny: [String]?; var expect: String; var windows: Bool? }
        var root: [String: String]; var programs: Programs; var variables: [String]
        var commands: [Command]; var suggestions: [Suggestion]; var edits: [Edit]; var edit_suggestions: [EditSuggestion]
        var names: [Name]; var typed: [Typed]
    }

    private let project = "/home/me/project"
    private var folder: URL!

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-rules-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: folder) }

    private func shared() throws -> Shared {
        var root = URL(fileURLWithPath: #filePath)
        while root.path != "/", !FileManager.default.fileExists(atPath: root.appendingPathComponent("shared/tests/command-rules.json").path) { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(Shared.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/command-rules.json")))
    }
    private func sheet() throws -> Sheet {
        let shared = try shared(), sheet = Sheet()
        sheet.programs = shared.programs.unix.mapValues { [$0] }; sheet.variables = Set(shared.variables)
        return sheet
    }

    private func rules(_ tool: String, _ allow: [String]?, _ deny: [String]?) -> [Rule] {
        (allow ?? []).map { Rule(tool: tool, prefix: $0) } + (deny ?? []).map { Rule(tool: tool, prefix: $0, deny: true) }
    }
    private func allow(_ text: String, _ tool: String = "run_command") -> [Rule] { [Rule(tool: tool, prefix: text)] }
    private func deny(_ text: String, _ tool: String = "run_command") -> [Rule] { [Rule(tool: tool, prefix: text, deny: true)] }

    /// What the rules say about a line that zsh reads in the project.
    private func judge(_ rules: [Rule], _ text: String, _ sheet: Sheet, tool: String = "run_command", shell: String = "/bin/zsh") -> RuleVerdict {
        CommandRules.judge(rules, tool: tool, command: RuleCommand(text, shell: .of(shell), folder: project, project: project), lookups: sheet)
    }

    func testTheSharedCases() throws {
        let shared = try shared(), sheet = try sheet()
        XCTAssertEqual(shared.root["unix"], project)
        let commands = shared.commands.filter { $0.shell ?? "posix" == "posix" && $0.windows != true }
        for item in commands { XCTAssertEqual(judge(rules("run_command", item.allow, item.deny), item.command, sheet).answer.rawValue, item.expect, "\(item)") }
        let suggestions = shared.suggestions.filter { $0.shell ?? "posix" == "posix" && $0.windows != true }
        for item in suggestions {
            let offer = judge([], item.command, sheet).offer
            XCTAssertEqual(offer, item.suggest, "\(item)")
            // What is offered has to end the question.
            if let offer, !item.command.contains("&&") { XCTAssertEqual(judge(allow(offer), item.command, sheet).answer, .allow, "\(item)") }
        }
        let edits = shared.edits.filter { $0.windows != true }
        for item in edits { XCTAssertEqual(EditRules.judge(rules(EditRules.tool, item.allow, item.deny), tool: "edit_file", project: project, files: item.paths, lookups: sheet).answer.rawValue, item.expect, "\(item)") }
        for item in shared.edit_suggestions { XCTAssertEqual(EditRules.judge([], tool: "edit_file", project: project, files: [item.path], lookups: sheet).offer, item.suggest, item.path) }
        XCTAssertGreaterThan(commands.count, 100); XCTAssertGreaterThan(suggestions.count, 12); XCTAssertGreaterThan(edits.count, 20)
    }

    func testRulesOfOtherToolsAndOlderNames() throws {
        let sheet = try sheet()
        XCTAssertEqual(judge(allow("git status", "run_shell"), "git status", sheet).answer, .allow, "run_shell is the older name of run_command")
        XCTAssertEqual(judge(allow("git status", "start_job"), "git status", sheet).answer, .ask, "a rule allows only its own tool")
        XCTAssertEqual(judge(allow("git status", "start_job"), "git status", sheet, tool: "start_job").answer, .allow)
        // A rule that refuses holds for every tool that runs a command line.
        for (saved, asked) in [("start_job", "run_command"), ("run_command", "start_terminal"), ("run_shell", "start_job")] { XCTAssertEqual(judge(deny("git push", saved), "git push", sheet, tool: asked).answer, .deny, asked) }
        XCTAssertEqual(judge(allow("git", "*"), "git status", sheet).answer, .allow)
        for other in [EditRules.tool, "edit_file", "mcp_call"] { XCTAssertEqual(judge(allow("git", other) + deny("git", other), "git status", sheet).answer, .ask, other) }
        // A rule that names nothing refuses everything and allows nothing.
        XCTAssertEqual(judge(deny(""), "git status $(", sheet).answer, .deny)
        XCTAssertEqual(judge(allow(" "), "git status", sheet).answer, .ask)
        // In a shell Mason doesn't know a rule can only refuse.
        let fish = judge(allow("git status"), "git status", sheet, shell: "/opt/homebrew/bin/fish")
        XCTAssertEqual(fish, RuleVerdict(answer: .ask, plain: false))
        XCTAssertEqual(judge(deny("git push"), "git push", sheet, shell: "/opt/homebrew/bin/fish").answer, .deny)
    }

    func testOneProgramThatNoShellReads() throws {
        let sheet = try sheet()
        func said(_ rules: [Rule], _ words: String...) -> RuleAnswer { CommandRules.judge(rules, tool: "run_command", command: .program(words, folder: project, project: project), lookups: sheet).answer }
        XCTAssertEqual(said(allow("git status"), "git", "status", "; rm -rf build"), .allow, "without a shell the words are what they are")
        XCTAssertEqual(said(allow("git log"), "git", "log", "$(x)", "> y"), .allow)
        XCTAssertEqual(said(allow("git status"), "git status"), .ask, "a word with a blank in it is not two words")
        XCTAssertEqual(said(allow("git status"), "git", "status x"), .ask)
        XCTAssertEqual(said(allow("./build.sh"), "./build.sh"), .allow)
        XCTAssertEqual(said(allow("~/run"), "~/run"), .ask, "a ~ is a folder of that name here")
        for words in [["git", "-C", ".", "push"], ["bash", "-c", "git push"], ["env", "-S", "git push"], ["sudo", "zsh", "-c", "git push"]] {
            XCTAssertEqual(CommandRules.judge(deny("git push"), tool: "run_command", command: .program(words, folder: project, project: project), lookups: sheet).answer, .deny, "\(words)")
        }
        XCTAssertEqual(said(allow("bash"), "bash", "-c", "git push"), .ask)
        XCTAssertEqual(said(allow("bash"), "bash", "build.sh"), .allow)
        // Mason starts it with exec: that takes an option as its own, and in zsh it runs a built-in too.
        for words in [["-a", "x", "git", "push"], ["eval", "git push"], ["trap", "git push", "EXIT"], ["printf", "%d", "path[$(git push)]"], []] {
            let rules = words.first.map { allow($0) } ?? allow("git")
            XCTAssertEqual(CommandRules.judge(rules, tool: "run_command", command: .program(words, folder: project, project: project), lookups: sheet).answer, .ask, "\(words)")
        }
    }

    func testTheFileThatRunsIsWhatCounts() throws {
        let sheet = try sheet()
        func said(_ rule: String, _ text: String) -> RuleAnswer { judge(allow(rule), text, sheet).answer }
        sheet.programs["tool"] = [project + "/bin/tool"]
        XCTAssertEqual(said("tool", "tool x"), .allow)
        XCTAssertEqual(said("./bin/tool", "tool x"), .allow)
        XCTAssertEqual(said("tool", "./bin/tool x"), .allow)
        XCTAssertEqual(said("tool", "./other/tool x"), .ask)
        XCTAssertEqual(said("nothere x", "nothere x"), .allow, "a built-in, or a program that is not there")
        XCTAssertEqual(said("nothere x", "./nothere x"), .ask)
        XCTAssertEqual(said("./nothere", "nothere"), .ask)
        // The project has a git of its own in front of the one a rule means.
        sheet.programs["git"] = [project + "/bin/git", "/usr/bin/git"]
        for text in ["git status", "./bin/git status", "bin/git status"] { XCTAssertEqual(said("git status", text), .ask, text) }
        XCTAssertEqual(said("./bin/git status", "./bin/git status"), .allow, "unless the rule names that one")
        sheet.programs["git"] = ["/usr/bin/git"]

        // Upper and lower case: the disk says whether they are one program. A rule that refuses doesn't ask it.
        XCTAssertEqual(said("git status", "GIT status"), .ask)
        XCTAssertEqual(judge(deny("git push"), "GIT push", sheet).answer, .deny)
        XCTAssertEqual(judge(deny("git push"), "/USR/BIN/Git push", sheet).answer, .deny)
        sheet.ignoresCase = true
        XCTAssertEqual(said("git status", "GIT status"), .allow)
        XCTAssertEqual(said("git status", "git STATUS"), .ask, "only the program is a file")
        XCTAssertEqual(said("bash", "BASH -c 'git push'"), .ask, "a shell is a shell in capitals too")
        sheet.ignoresCase = false

        // Behind a link .. goes up from where the link leads, but a cd takes away the name before it.
        sheet.links[project + "/link"] = "/srv/other/deep"
        XCTAssertEqual(said("./link/build.sh", "./link/build.sh"), .allow)
        XCTAssertEqual(said("./build.sh", "link/../build.sh"), .ask)
        XCTAssertEqual(said("./build.sh", "cd link && ./build.sh"), .ask)
        XCTAssertEqual(said("npm test", "cd link && npm test"), .ask, "cd leaves the project")
        // A folder that can't be entered: what follows a ; runs where it was.
        sheet.missing = [project + "/gone"]
        XCTAssertEqual(said("./gone/run.sh", "cd gone && ./run.sh"), .allow)
        XCTAssertEqual(said("./gone/run.sh", "cd gone; ./run.sh"), .ask)
        XCTAssertEqual(said("./sub/run.sh", "cd sub; ./run.sh"), .allow)
        sheet.variables.insert("CDPATH")
        XCTAssertEqual(said("npm test", "cd sub && npm test"), .ask)
        XCTAssertEqual(said("npm test", "cd ./sub && npm test"), .allow)
        XCTAssertEqual(said("./.sub/run.sh", "cd .sub && ./run.sh"), .ask)
    }

    func testWhatShellsReadDifferentlyAsks() throws {
        let sheet = try sheet()
        // Two digits, or a line that goes on between the digit and the >, are a stream in bash and a word in zsh.
        XCTAssertEqual(judge(allow("npm test"), "npm test 2>/dev/null", sheet).answer, .allow)
        for text in ["npm test 22>/dev/null", "npm test 2\\\n>/dev/null", "2\\\n>/dev/null npm test", "22>/dev/null npm test"] { XCTAssertEqual(judge(allow("npm test") + allow("2") + allow("22"), text, sheet), RuleVerdict(answer: .ask, plain: false), text) }
        // $'…' and $"…" are quotes.
        for text in ["$'git' push", "$\"git\" push", "g$'it' push"] { XCTAssertEqual(judge(allow("git"), text, sheet).answer, .ask, text); XCTAssertEqual(judge(deny("git push"), text, sheet).answer, .deny, text) }
        // zsh's &! lets a command run on, and the next one starts right behind it.
        XCTAssertEqual(judge(allow("git status") + allow("!git push"), "git status &!git push", sheet), RuleVerdict(answer: .ask, plain: false))
        XCTAssertEqual(judge(allow("git") + deny("git push"), "git status &!git push", sheet).answer, .deny)
        // However many options stand before it.
        XCTAssertEqual(judge(allow("git") + deny("git push"), "git " + String(repeating: "-c a=b ", count: 60) + "push", sheet).answer, .deny)
        XCTAssertEqual(judge(allow("sudo") + deny("git push"), "sudo -u me git --no-pager push", sheet).answer, .deny)

        // Letters the Mac's disk takes for plain ones: ſh is sh, and gıt is not git.
        for text in ["ba\u{17F}h -c 'git push'", "\u{17F}udo git push", "\u{212A}sh -c 'git push'"] {
            XCTAssertEqual(judge(allow(CommandRules.words(text)[0]), text, sheet), RuleVerdict(answer: .ask, plain: false), text)
            XCTAssertEqual(judge(deny("git push"), text, sheet).answer, .deny, text)
        }
        XCTAssertEqual(judge(deny("ls"), "l\u{17F}", sheet).answer, .deny)
        XCTAssertEqual(judge(allow("git commit"), "git commit -m 'Straße, OK \u{212A}'", sheet).answer, .allow, "in the text of an argument they are only text")

        // Control characters show nowhere, so a command that holds one always asks.
        for text in ["git status \u{1}", "git status \r", "git status \u{7F}", "git status \u{9B}", "git status \0"] { XCTAssertEqual(judge(allow("git status"), text, sheet), RuleVerdict(answer: .ask, plain: false), text.debugDescription) }
        XCTAssertEqual(judge(allow("git commit"), "git commit -m \"Größe geändert ✓ 日本語\"", sheet).answer, .allow)
        XCTAssertEqual(judge(deny("git push"), "git push\r", sheet).answer, .deny)
        XCTAssertEqual(judge(deny("git push"), "git push \u{1}", sheet).answer, .deny)
        // An accent after a / or a blank joins it in Swift's own characters. The shell reads bytes.
        XCTAssertEqual(judge(allow("git status"), "git \u{301}status", sheet).answer, .ask)
        XCTAssertEqual(judge(deny("git push"), "git push;\u{301}ls", sheet).answer, .deny)
    }

    /// 100,000 characters are judged in a few milliseconds, whatever is in them, also in a debug build. The limit is for slow
    /// machines; time that grew with the square of the length would be many seconds.
    func testAVeryLongCommandIsReadAtOnce() throws {
        let sheet = try sheet(), rules = allow("git status") + deny("git push") + deny("rm")
        var times: [(String, Double)] = []
        for unit in ["a", "git status;", "\\\"", "$a", "'a' ", "''", "{git,push ", "git -a ", "$(git ", "\"$a ", "~", "@{a", "sudo git ", "env -S ", "cd a;", "../", "a/../", "printf -a ", "env printf ", "set -e ", "command test ", "command exit 1 ", "sudo set -e printf - ", "git\n", "é", "x=git ", "\u{17F}"] {
            let text = String(repeating: unit, count: 100_000 / unit.utf8.count)
            var best = Double.infinity
            for _ in 0..<4 {
                let started = DispatchTime.now().uptimeNanoseconds
                _ = judge(rules, text, sheet)
                best = min(best, Double(DispatchTime.now().uptimeNanoseconds - started) / 1_000_000)
            }
            times.append((unit, best))
        }
        print("100,000 characters:", times.sorted { $0.1 > $1.1 }.map { "\($0.0.debugDescription) \(String(format: "%.1f", $0.1)) ms" }.joined(separator: ", "))
        for (unit, time) in times { XCTAssertLessThan(time, 1000, unit) }
    }

    func testEdits() throws {
        let project = folder.appendingPathComponent("project").path, files = FileManager.default
        for place in ["secrets", "src"] { try files.createDirectory(atPath: project + "/" + place, withIntermediateDirectories: true) }
        try "x".write(toFile: project + "/secrets/key.txt", atomically: true, encoding: .utf8)
        try files.createSymbolicLink(atPath: project + "/notes", withDestinationPath: "secrets")
        try files.createSymbolicLink(atPath: project + "/away", withDestinationPath: "/usr")
        func said(_ rules: [Rule], _ files: String..., tool: String = "edit_file") -> RuleAnswer { EditRules.judge(rules, tool: tool, project: project, files: files).answer }

        // A rule kept under one of the tools that write a file allows that one; one that refuses holds for all of them.
        XCTAssertEqual(said(allow("src/", "create_file"), "src/app.js", tool: "write_file"), .allow)
        XCTAssertEqual(said(allow("src/", "create_file"), "src/app.js"), .ask)
        for tool in ["edit_file", "write_file", "apply_patch", "create_directory"] {
            XCTAssertEqual(said(deny("src/", "write_file"), "src/app.js", tool: tool), .deny, tool)
            XCTAssertEqual(said(allow("src/", EditRules.tool), "src/app.js", tool: tool), .allow, tool)
        }
        XCTAssertEqual(said(deny("src/"), "src/a.txt"), .ask, "a rule for commands is none for edits")
        // Upper and lower case.
        XCTAssertEqual(said(deny("secrets/", EditRules.tool), "Secrets/key.txt"), .deny)
        XCTAssertEqual(said(deny("Src/", EditRules.tool), "src/new/a.txt"), .deny)
        let ignoresCase = files.fileExists(atPath: project + "/SRC")
        XCTAssertEqual(said(allow("src/", EditRules.tool), "SRC/a.txt"), ignoresCase ? .allow : .ask)
        // A link to the folder is that folder, and one that leads out of the project is no place in it.
        XCTAssertEqual(said(deny("secrets/", EditRules.tool), "notes/key.txt"), .deny)
        XCTAssertEqual(said(deny("secrets/", EditRules.tool), "notes/new.txt"), .deny)
        XCTAssertEqual(said(deny("notes/", EditRules.tool), "secrets/key.txt"), .deny)
        XCTAssertEqual(said(allow("notes/", EditRules.tool), "notes/key.txt"), .ask)
        XCTAssertEqual(said(allow("away/", EditRules.tool), "away/x.txt"), .ask)

        func offer(_ rules: [Rule], _ files: String...) -> String? { EditRules.judge(rules, tool: "apply_patch", project: project, files: files).offer }
        XCTAssertEqual(offer(allow("src/", EditRules.tool), "src/a.txt", "docs/b.md"), "docs/", "the first file without a rule is the one to allow next")
        XCTAssertNil(offer([], "../x.txt")); XCTAssertNil(offer([], "")); XCTAssertNil(offer([]))
        XCTAssertNil(offer([], "notes/key.txt"), "a rule for a link could never answer")
        XCTAssertNil(offer([], "away/x.txt")); XCTAssertNil(offer([], "what?/x.txt"))
    }

    func testWhatARuleIsCalled() {
        XCTAssertEqual(deny("git push")[0].refusal(edit: false), "A saved rule for this project says never to run \"git push\". Don't try it another way. If the request needs it, ask the user.")
        XCTAssertEqual(deny("secrets/", EditRules.tool)[0].refusal(edit: true), "A saved rule for this project says never to change secrets/. Don't try it another way. If the request needs it, ask the user.")
        XCTAssertTrue(deny("", "edit_file")[0].refusal(edit: true).hasPrefix("A saved rule for this project says never to change any file. "))
        XCTAssertTrue(deny("")[0].refusal(edit: false).hasPrefix("A saved rule for this project says never to run any command. "))
        XCTAssertEqual(deny("git push")[0].denied, "Denied by project rule · git push")
        XCTAssertEqual(deny("", EditRules.tool)[0].denied, "Denied by project rule · any")
        // An old rule that names nothing still shows as any, and says when it no longer allows.
        XCTAssertEqual(allow("")[0].label, "Always allow run command (any, no longer used)")
        XCTAssertEqual(deny("", "edit_file")[0].label, "Always deny edit file (any)")
        XCTAssertEqual(allow("", "mcp_call")[0].label, "Always allow mcp call (any, no longer used)")
        XCTAssertEqual(allow("src/", EditRules.tool)[0].label, "Always allow edits · src/")
        XCTAssertEqual(allow("shop.example", "network")[0].covers, "shop.example", "a site is named whole")
        XCTAssertEqual([allow("src/", EditRules.tool), allow("git status"), allow(""), deny(""), allow("", "mcp_call")].map { $0[0].covers }, ["src/", "Starts with git status", "Any, no longer used", "Any", "Any, no longer used"])
        XCTAssertEqual([allow("docs/", "mcp_call"), allow("workflow test", "run_workflow"), deny("docs/delete", "mcp_call"), deny("bad.example", "network"), deny("src/", EditRules.tool)].map { $0[0].covers },
                       ["docs/", "workflow test", "Starts with docs/delete", "Starts with bad.example", "src/"])
    }

    /// What the rules in a project's file say about something that is no command and no edit.
    private func said(_ rules: [Rule], _ tool: String, _ name: String) throws -> RuleAnswer {
        var saved = ApprovalRules(home: folder.appendingPathComponent("home"), workspace: "/" + UUID().uuidString)
        for rule in rules { try saved.add(rule) }
        return saved.judge(ApprovalRequest(tool: tool, title: "", detail: "", subject: name), project: project).answer
    }

    func testARuleForAWorkflowOrATool() throws {
        for item in try shared().names where item.windows != true {
            XCTAssertEqual(try said(rules(item.tool, item.allow, item.deny), item.tool, item.name).rawValue, item.expect, "\(item)")
        }
        // Capitals count for a rule that allows, except in the name of a site, and not for one that refuses.
        XCTAssertEqual(try said(allow("srv/get", "mcp_call"), "mcp_call", "SRV/get"), .ask)
        XCTAssertEqual(try said(deny("srv/get", "mcp_call"), "mcp_call", "SRV/get"), .deny)
        XCTAssertEqual(try said(allow("Shop.example", "network"), "network", "shop.example"), .allow)
        // A name that leads out again is not below the folder.
        for name in ["site/../private.html", "site/a/../../private.html", "site/%2E%2e/private.html", "site/..?a", "site/%2e./%zz"] { XCTAssertEqual(try said(allow("site/", "browse_page"), "browse_page", name), .ask, name) }
        for name in ["site/", "site/a..b/index.html", "site/a%20b.html?to=1"] { XCTAssertEqual(try said(allow("site/", "browse_page"), "browse_page", name), .allow, name) }
        XCTAssertEqual(try said(allow("", "mcp_call"), "mcp_call", "srv/get"), .ask, "a rule that names nothing allows nothing")
        XCTAssertEqual(try said(deny("", "mcp_call"), "mcp_call", "srv/get"), .deny)
    }

    /// A line typed into a terminal: what reads it is not known. A rule can refuse it, and never allows it.
    func testALineTypedIntoATerminal() throws {
        let sheet = try sheet()
        func said(_ rules: [Rule], _ line: String) -> RuleAnswer {
            CommandRules.judge(rules, tool: "terminal_input", command: RuleCommand(line, shell: .unknown, folder: project, project: project), lookups: sheet).answer
        }
        for item in try shared().typed where item.windows != true {
            XCTAssertEqual(said(rules("run_command", item.allow, item.deny), item.line).rawValue, item.expect, "\(item)")
        }
        // Only a shell takes the quotes as one word, and only the plain text shows what another program runs.
        XCTAssertEqual(said(deny("node \"my script.js\""), "node 'my script.js'"), .deny)
        for line in ["!'git push'", "\\! git push", "alias.p=!git push", "a=git push", "a=b=git push"] { XCTAssertEqual(said(deny("git push"), line), .deny, line) }
        XCTAssertEqual(said(deny("git push"), "a=git=b push"), .ask)
    }

    func testTheWordsBesideAlwaysAllow() {
        func words(_ tool: String, _ offer: String, command: RuleCommand? = nil, files: [String]? = nil) -> [String] {
            let request = ApprovalRequest(tool: tool, title: "", detail: "", subject: offer, command: command, files: files, offer: offer)
            return [request.ruleWords, request.ruleNote]
        }
        let kept = "Saved for this project in your Mason profile. Remove it in Settings › Approvals."
        XCTAssertEqual(words("run_command", "git status", command: RuleCommand("git status", shell: .posix, folder: project, project: project)),
                       ["Allow when it starts with", "Commands that start with this run without asking in this project. Each part of a chained command must be allowed. Remove it in Settings › Approvals."])
        XCTAssertEqual(words("edit_file", "src/", files: ["src/a.txt"]), ["Allow changes to", kept])
        XCTAssertEqual(words("mcp_call", "docs/search"), ["Only for", "With / at the end it is for everything below. " + kept])
        XCTAssertEqual(words("run_workflow", "workflow test"), ["Only for", kept])
    }

    func testMakingARule() throws {
        let project = folder.appendingPathComponent("making").path
        try FileManager.default.createDirectory(atPath: project + "/docs", withIntermediateDirectories: true)
        func made(_ tool: String, _ typed: String) -> String {
            do { let rule = try ApprovalRules.make(tool: tool, allow: false, typed: typed, project: project); XCTAssertEqual(rule.deny, true); return rule.tool + "|" + rule.prefix } catch { return "- " + error.localizedDescription }
        }
        let start = "- Type the start of a command, such as git push.", program = "- Start the rule with a program's name, such as git."
        let outside = "- That is outside the project. Name a file or a folder in it, such as secrets/.", whole = "- That is the whole project. Name a file or a folder in it, such as secrets/."
        for (tool, typed, want) in [
            ("run_command", " git push ", "run_command|git push"), ("run_shell", "git push", "run_command|git push"), ("run_command", "node \"my script.js\"", "run_command|node \"my script.js\""), ("run_command", "./build.sh", "run_command|./build.sh"),
            ("run_command", "  ", start), ("run_command", "\"\"", start), ("run_command", "git push; ls", "- A rule names one command, without ;."), ("run_command", "npm test > x", "- A rule names one command, without >."),
            ("run_command", "git log \"a;b\"", "run_command|git log \"a;b\""), ("run_command", "git push *", "- A rule covers every command that starts with it. Leave out the *."), ("run_command", "say \"hi", "- A quote is not closed."),
            ("run_command", "$GIT push", program), ("run_command", "A=1 git push", program), ("run_command", "git\npush", "- Put the rule on one line."), ("run_command", String(repeating: "a", count: 401), "- A rule can have up to 400 characters."), ("run_command", "écho ✓", "run_command|écho ✓"),
            ("edit_file", "secrets/", "edits|secrets/"), ("edits", "./src/app/", "edits|src/app/"), ("edits", "docs", "edits|docs/"), ("edits", "README.md", "edits|README.md"), ("edits", "\"my notes/\"", "edits|my notes/"), ("edits", "src/../docs/a.md", "edits|docs/a.md"),
            ("edits", project + "/src/", "edits|src/"), ("edits", "", "- Type a file or a folder in the project, such as secrets/."), ("edits", "src/*.cs", "- A rule covers everything in the folder it names. Leave out the *."),
            ("edits", "../other", outside), ("edits", "/etc", outside), ("edits", "~/other", outside), ("edits", project + "2/x", outside), ("edits", "./", whole), ("edits", project, whole), ("edits", "a\nb", "- Put the rule on one line."),
            ("mcp_call", " github/ ", "mcp_call|github/"), ("mcp_call", " ", "- Type what the rule is for.")
        ] { XCTAssertEqual(made(tool, typed), want, typed) }
    }

    /// Rules saved by an earlier version are read as they are, and answer as the tool they are for is called now.
    func testAFileOfAnEarlierVersion() throws {
        let home = folder.appendingPathComponent("home"), workspace = folder.appendingPathComponent("old").path
        var saved = ApprovalRules(home: home, workspace: workspace)
        try saved.add(tool: "mcp_call", prefix: "github/")
        let kept = try FileManager.default.contentsOfDirectory(at: home.appendingPathComponent("approval-rules"), includingPropertiesForKeys: nil)
        XCTAssertEqual(kept.count, 1)
        try #"[{"tool":"run_shell","prefix":"git status"},{"tool":"run_command","prefix":"git push","deny":true},{"tool":"write_file","prefix":"src/"},{"tool":"edit_file","prefix":"README.md","deny":true}]"#.write(to: kept[0], atomically: true, encoding: .utf8)
        let rules = ApprovalRules(home: home, workspace: workspace).rules, sheet = try sheet()
        XCTAssertEqual(rules.map(\.label), ["Always allow run shell · git status", "Always deny run command · git push", "Always allow write file · src/", "Always deny edit file · README.md"])
        XCTAssertEqual(judge(rules, "git status --short", sheet).answer, .allow)
        XCTAssertEqual(judge(rules, "git push", sheet).answer, .deny)
        XCTAssertEqual(EditRules.judge(rules, tool: "write_file", project: project, files: ["src/a.txt"], lookups: sheet).answer, .allow)
        XCTAssertEqual(EditRules.judge(rules, tool: "write_file", project: project, files: ["README.md"], lookups: sheet).answer, .deny)
    }

    /// What the rules ask the computer when no test answers.
    func testTheComputersOwnAnswers() throws {
        let place = realPath(folder.path), files = FileManager.default, here = RuleLookups.here
        try files.createDirectory(atPath: place + "/real/deep", withIntermediateDirectories: true)
        try files.createSymbolicLink(atPath: place + "/link", withDestinationPath: place + "/real/deep")
        try files.createSymbolicLink(atPath: place + "/nowhere", withDestinationPath: place + "/none")
        let real = here.real(place)
        XCTAssertEqual(here.real(place + "/link/new/a.txt"), real + "/real/deep/new/a.txt")
        XCTAssertEqual(here.real(place + "/nowhere/a.txt"), "/", "a link to nothing could lead anywhere")
        XCTAssertEqual(here.real("/"), "/")
        XCTAssertTrue(here.canEnter(place + "/link")); XCTAssertFalse(here.canEnter(place + "/none"))
        XCTAssertTrue(here.same(place + "/link", place + "/real/deep")); XCTAssertFalse(here.same(place + "/real", place + "/real/deep"))

        // PATH, with a folder that is named from where the command runs.
        try "#!/bin/sh\n".write(toFile: place + "/real/mytool", atomically: true, encoding: .utf8)
        try files.setAttributes([.posixPermissions: 0o755], ofItemAtPath: place + "/real/mytool")
        LoginPath.shared = LoginPath(given: "real:/usr/bin:/bin", shells: [])
        defer { LoginPath.shared = LoginPath() }
        XCTAssertEqual(here.onPath("mytool", folder: place, outside: nil), place + "/real/mytool")
        XCTAssertNil(here.onPath("mytool", folder: place, outside: real))
        XCTAssertEqual(here.onPath("mytool", folder: nil, outside: nil), "mytool", "it depends on a folder that is not known")
        XCTAssertNil(here.onPath("mytool", folder: "/", outside: nil))
        XCTAssertTrue(here.onPath("sh", folder: place, outside: nil)?.hasSuffix("/bin/sh") == true)
    }
}
