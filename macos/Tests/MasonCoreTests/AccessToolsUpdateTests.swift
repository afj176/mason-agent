import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// /access, /tools and the update check, shared by the app and the command line.
final class AccessToolsUpdateTests: XCTestCase {
    var folder: URL!
    var home: URL!

    override func setUpWithError() throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-access-tests-" + UUID().uuidString)
        folder = base.appendingPathComponent("project"); home = base.appendingPathComponent("home")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }

    func session(_ permission: Permission = .auto) throws -> (Workspace, Session) {
        let workspace = try Workspace(path: folder.path)
        var made = Session(workspace: workspace.root.path)
        made.permission = permission
        return (workspace, made)
    }

    // MARK: /access

    func testAccessParsesLevelAndInternetWords() {
        XCTAssertEqual(Access.parse(""), .show)
        XCTAssertEqual(Access.parse("plan"), .level(.plan))
        XCTAssertEqual(Access.parse("look"), .level(.plan), "the old word still means plan")
        XCTAssertEqual(Access.parse("ASK"), .level(.ask))
        XCTAssertEqual(Access.parse("edits"), .level(.edits))
        XCTAssertEqual(Access.parse("auto"), .level(.auto))
        XCTAssertEqual(Access.parse("ask before changes"), .level(.ask))
        XCTAssertEqual(Access.parse("Edit files"), .level(.edits))
        XCTAssertEqual(Access.parse("internet off"), .internet("off"))
        XCTAssertEqual(Access.parse("internet web"), .internet("web"))
        XCTAssertEqual(Access.parse("internet all"), .internet("ask"))
        XCTAssertEqual(Access.parse("internet"), .show)
        XCTAssertEqual(Access.parse("internet maybe"), .usage)
        XCTAssertEqual(Access.parse("sometimes"), .usage)
    }

    func testAccessPrintsAndSetsTheSession() throws {
        var (_, current) = try session(.auto)
        XCTAssertEqual(Access.label(current, home: home), "Auto · All ask")
        let shown = Access.command("", session: &current, home: home)
        XCTAssertEqual(shown.split(separator: "\n").map(String.init), [
            "Auto · All ask",
            "  Level     ○ plan   ○ ask   ○ edits   ● auto   ○ full",
            "  Internet  ○ off    ○ web asks   ● all ask",
            "  Shell     " + Shell.path,
            "  Review changes when done: on · Also commit after each run: off",
            "/access plan|ask|edits|auto|full · /access internet off|web|all",
        ])
        // Plan turns ask-only on and leaves the permission as it was.
        _ = Access.command("plan", session: &current, home: home)
        XCTAssertEqual(current.permission, .auto)
        XCTAssertTrue(current.askOnly)
        XCTAssertEqual(Access.label(current, home: home), "Plan · All ask")
        _ = Access.command("ask", session: &current, home: home)
        XCTAssertEqual(current.permission, .reviewEdits)
        XCTAssertFalse(current.askOnly)
        XCTAssertEqual(Access.command("", session: &current, home: home).split(separator: "\n").first, "Ask before changes · All ask")
        _ = Access.command("look", session: &current, home: home)
        XCTAssertTrue(current.askOnly)
        XCTAssertEqual(current.permission, .reviewEdits)
        _ = Access.command("edits", session: &current, home: home)
        XCTAssertEqual(current.permission, .workspaceEdits)
        XCTAssertFalse(current.askOnly)
        XCTAssertEqual(Access.command("sometimes", session: &current, home: home), Access.usage)
        _ = Access.command("internet off", session: &current, home: home)
        XCTAssertEqual(current.network, "off")
        XCTAssertEqual(Access.label(current, home: home), "Edit files · Offline")
        _ = Access.command("internet web", session: &current, home: home)
        XCTAssertEqual(current.network, "web")
        XCTAssertEqual(Access.internet(current, home: home).word, "web")
        XCTAssertTrue(NetworkSettings.webAllowed(current, home: home))
        XCTAssertFalse(NetworkSettings.asks(current, home: home))
        _ = Access.command("internet all", session: &current, home: home)
        XCTAssertNil(current.network, "all ask is the computer's default, so the session follows it")

        // With the computer set to web only, the session keeps all ask as its own choice so the choice takes effect.
        _ = try NetworkSettings.command("web", home: home)
        XCTAssertEqual(Access.internet(current, home: home).word, "web", "the effective mode is the computer's")
        _ = Access.command("internet all", session: &current, home: home)
        XCTAssertEqual(current.network, "ask")
        XCTAssertEqual(Access.internet(current, home: home).word, "all")
        XCTAssertTrue(NetworkSettings.asks(current, home: home))

        // A session saved with "default" before 2.19 chose web only, and still does.
        current.network = "default"
        XCTAssertEqual(Access.internet(current, home: home).word, "web")
        XCTAssertFalse(NetworkSettings.asks(current, home: home))

        // Ask mode from /ask counts as Plan.
        current.permission = .auto; current.askOnly = true
        XCTAssertEqual(Access.level(current).word, "plan")
    }

    // MARK: access levels (docs/design/access.md)

    func testAccessLevelsMapOntoAskOnlyAndThePermission() throws {
        XCTAssertEqual(AccessLevel.allCases.map(\.name), ["Plan", "Ask before changes", "Edit files", "Auto", "Full access"])
        XCTAssertEqual(AccessLevel.allCases.map(\.detail), [
            "Reads and answers. Changes nothing, runs nothing.",
            "You OK each edit and each command.",
            "Edits land; asks before running commands.",
            "Edits and runs commands in a sandbox limited to this project.",
            "Edits, runs any command and opens any site without asking.",
        ])
        XCTAssertEqual(AccessLevel.allCases.map(\.word), ["plan", "ask", "edits", "auto", "full"])
        XCTAssertEqual(AccessLevel.menuTitle.uppercased(), "WHAT MASON MAY DO")
        XCTAssertEqual(AccessLevel.switchHint, "Shift+Tab to switch")
        XCTAssertEqual(AccessLevel.moreSettings, "More access settings…")

        // Reading a session.
        var (_, current) = try session(.reviewEdits)
        XCTAssertEqual(AccessLevel.of(current), .ask, "a new session is at Ask before changes")
        XCTAssertEqual(AccessLevel.of(Session(workspace: folder.path)), .ask)
        current.permission = .workspaceEdits
        XCTAssertEqual(AccessLevel.of(current), .edits)
        current.permission = .auto
        XCTAssertEqual(AccessLevel.of(current), .auto)
        current.askOnly = true
        XCTAssertEqual(AccessLevel.of(current), .plan)
        current.askOnly = false; current.permission = .readOnly
        XCTAssertEqual(AccessLevel.of(current), .plan, "build with the read-only permission shows as Plan")

        // The model is told the level by the same name the user sees.
        var asking = Session(workspace: folder.path)
        asking.permission = .reviewEdits
        let askPrompt = Agent.levelContext(asking)
        XCTAssertTrue(askPrompt.contains("Access level: Ask before changes. " + AccessLevel.ask.detail), askPrompt)
        XCTAssertTrue(askPrompt.contains("ask the user to pick it from the access chip"), askPrompt)
        var planning = Session(workspace: folder.path)
        planning.askOnly = true
        let planPrompt = Agent.levelContext(planning)
        XCTAssertTrue(planPrompt.contains("Access level: Plan. "), planPrompt)
        XCTAssertTrue(planPrompt.contains("If the request needs changes, call request_access with the reason."), planPrompt)
        XCTAssertFalse(askPrompt.contains("request_access"), askPrompt)
        for old in ["Build mode", "Ask mode", "read-only", "Agent mode", "Permission", "write permission"] {
            XCTAssertFalse(planPrompt.contains(old), old)
            XCTAssertFalse(askPrompt.contains(old), old)
        }

        // Setting a level.
        current.permission = .workspaceEdits
        AccessLevel.apply(.plan, to: &current)
        XCTAssertTrue(current.askOnly)
        XCTAssertEqual(current.permission, .workspaceEdits, "Plan leaves the permission unchanged")
        AccessLevel.apply(.auto, to: &current)
        XCTAssertFalse(current.askOnly)
        XCTAssertEqual(current.permission, .auto)
        AccessLevel.apply(.ask, to: &current)
        XCTAssertEqual(current.permission, .reviewEdits)
        current.permission = .readOnly
        AccessLevel.apply(.edits, to: &current)
        XCTAssertEqual(current.permission, .workspaceEdits)
        XCTAssertFalse(current.askOnly)

        // Shift+Tab goes round the five.
        XCTAssertEqual(AccessLevel.plan.next, .ask)
        XCTAssertEqual(AccessLevel.ask.next, .edits)
        XCTAssertEqual(AccessLevel.edits.next, .auto)
        XCTAssertEqual(AccessLevel.auto.next, .full)
        XCTAssertEqual(AccessLevel.full.next, .plan)
        var cycled = Session(workspace: folder.path)
        for expected in [AccessLevel.edits, .auto, .full, .plan, .ask] {
            AccessLevel.apply(AccessLevel.of(cycled).next, to: &cycled)
            XCTAssertEqual(AccessLevel.of(cycled), expected)
        }

        // The words a level can be named by.
        XCTAssertEqual(AccessLevel.named("look"), .plan)
        XCTAssertEqual(AccessLevel.named(" Auto "), .auto)
        XCTAssertNil(AccessLevel.named("build"))
    }

    // MARK: /tools

    func testToolsParsesOnOffAndAdd() {
        XCTAssertEqual(ToolRows.parse(""), .list)
        XCTAssertEqual(ToolRows.parse("on files"), .set("files", true))
        XCTAssertEqual(ToolRows.parse("OFF Run commands"), .set("Run commands", false))
        XCTAssertEqual(ToolRows.parse("off"), .usage)
        XCTAssertEqual(ToolRows.parse("add"), .addMenu)
        XCTAssertEqual(ToolRows.parse("add skill release"), .add(command: "/skills", rest: "new release"))
        XCTAssertEqual(ToolRows.parse("add connector notes http://127.0.0.1:9/mcp"), .add(command: "/mcp", rest: "add notes http://127.0.0.1:9/mcp"))
        XCTAssertEqual(ToolRows.parse("add extension /tmp/kit"), .add(command: "/bundle", rest: "install /tmp/kit"))
        XCTAssertEqual(ToolRows.parse("add language python"), .add(command: "/languages", rest: "install python"))
        XCTAssertEqual(ToolRows.parse("add widget"), .addMenu)
        XCTAssertEqual(ToolRows.parse("frobnicate"), .usage)
    }

    func testToolRowsSwitchThroughThePolicyAndLockByAccess() throws {
        var (workspace, current) = try session(.auto)
        try FileManager.default.createDirectory(at: folder.appendingPathComponent(".mason/skills/release"), withIntermediateDirectories: true)
        try "---\ndescription: Cut a release\n---\nTag it.".write(to: folder.appendingPathComponent(".mason/skills/release/SKILL.md"), atomically: true, encoding: .utf8)
        try Mcp.save([McpServer(name: "notes", endpoint: "http://127.0.0.1:9/mcp", tools: ["search", "add"], enabled: true),
                      McpServer(name: "wiki", endpoint: "https://Docs.example.com/mcp", tools: ["search"], enabled: true)], home: home)

        var rows = ToolRows.rows(current, workspace: workspace, home: home)
        XCTAssertEqual(Array(rows.filter { $0.kind == .builtIn }.map(\.name).prefix(5)), ["Files and search", "Run commands", "Web search and pages", "Browser preview", "Computer use"])
        XCTAssertEqual(ToolRows.find("commands", in: rows)?.detail, "Runs in the sandbox")
        XCTAssertEqual(ToolRows.find("files", in: rows)?.detail, "Read, list and search this project")
        XCTAssertEqual(ToolRows.find("release", in: rows)?.detail, "Project skill")
        XCTAssertEqual(ToolRows.find("notes", in: rows)?.detail, "HTTP on this computer · 2 tools")
        XCTAssertEqual(ToolRows.find("wiki", in: rows)?.detail, "HTTPS on docs.example.com · 1 tool")
        XCTAssertEqual(ToolRows.find("NOTES", in: rows)?.accessibleName, "Use notes")
        let all = ToolRows.count(rows)
        XCTAssertEqual(all, rows.count)

        // Switching a group switches every tool in it, in the project policy.
        XCTAssertEqual(try ToolRows.command("off run commands", session: current, workspace: workspace, home: home), "Run commands is off for this project.")
        let off = Set(Policies.load(home: home, workspace: folder.path)?.disabledTools ?? [])
        XCTAssertTrue(off.isSuperset(of: ["run_command", "run_workflow", "start_job", "start_terminal"]))
        XCTAssertFalse(off.contains("read_file"))
        rows = ToolRows.rows(current, workspace: workspace, home: home)
        XCTAssertEqual(ToolRows.count(rows), all - 1)
        _ = try ToolRows.command("on commands", session: current, workspace: workspace, home: home)
        XCTAssertEqual(Policies.load(home: home, workspace: folder.path)?.disabledTools, [])

        // Skills and connectors use their own switches.
        _ = try ToolRows.command("off release", session: current, workspace: workspace, home: home)
        XCTAssertEqual(Policies.load(home: home, workspace: folder.path)?.disabledSkills, ["release"])
        _ = try ToolRows.command("off notes", session: current, workspace: workspace, home: home)
        XCTAssertEqual(try Mcp.all(home: home).first?.enabled, false)
        // A single catalogue tool still switches, as /tools did before.
        // An older name switches the tool it now runs as.
        XCTAssertEqual(try ToolRows.command("off run_shell", session: current, workspace: workspace, home: home), "run_command is off for this project.")
        XCTAssertThrowsError(try ToolRows.command("off nothing_here", session: current, workspace: workspace, home: home))

        // Plan and Internet off lock rows without touching the stored policy.
        _ = try ToolRows.command("on run_shell", session: current, workspace: workspace, home: home)
        _ = Access.command("plan", session: &current, home: home)
        _ = Access.command("internet off", session: &current, home: home)
        rows = ToolRows.rows(current, workspace: workspace, home: home)
        let commands = try XCTUnwrap(ToolRows.find("commands", in: rows))
        XCTAssertEqual(commands.detail, "Off in Plan")
        XCTAssertTrue(commands.locked && commands.on && !commands.effectivelyOn)
        XCTAssertEqual(ToolRows.find("web", in: rows)?.detail, "Off while Internet is off")
        XCTAssertEqual(Policies.load(home: home, workspace: folder.path)?.disabledTools, [])
        current.permission = .reviewEdits; current.askOnly = false
        XCTAssertEqual(ToolRows.find("commands", in: ToolRows.rows(current, workspace: workspace, home: home))?.detail, "Asks before each run")

        let listing = try ToolRows.command("", session: current, workspace: workspace, home: home).split(separator: "\n").map(String.init)
        XCTAssertTrue(listing[0].hasPrefix("What Mason can use · in this project · "))
        XCTAssertEqual(listing[1], "BUILT IN")
        XCTAssertTrue(listing.contains("SKILLS"))
        XCTAssertTrue(listing.contains("CONNECTORS · MCP"))
        XCTAssertTrue(listing.contains { $0.hasPrefix("  ○ web ") && $0.hasSuffix("Off while Internet is off") }, listing.joined(separator: "\n"))
        XCTAssertTrue(listing.contains { $0.hasPrefix("  ○ notes ") }, listing.joined(separator: "\n"))
        XCTAssertEqual(listing.last, "/tools on NAME · /tools off NAME · /tools add")
    }

    func testEmptyToolGroupsSayNoneYet() throws {
        let (workspace, current) = try session()
        let listing = ToolRows.render(ToolRows.rows(current, workspace: workspace, home: home)).split(separator: "\n").map(String.init)
        let skills = try XCTUnwrap(listing.firstIndex(of: "SKILLS"))
        XCTAssertEqual(listing[skills + 1], "  None yet")
        XCTAssertEqual(listing[listing.count - 2], "  None yet")
    }

    func testLanguageSupportListsTheProjectThenEveryOtherLanguage() throws {
        try "print(1)".write(to: folder.appendingPathComponent("main.py"), atomically: true, encoding: .utf8)
        try "let a = 1".write(to: folder.appendingPathComponent("app.ts"), atomically: true, encoding: .utf8)
        let lists = AddTools.languages(workspace: try Workspace(path: folder.path), home: home)
        XCTAssertEqual(lists.project.map(\.name), ["Python", "TypeScript and JavaScript"])
        XCTAssertEqual(lists.project.last?.state, "Built in")
        XCTAssertEqual(lists.all.count, LanguageServers.known.count - 1)
        XCTAssertFalse(lists.all.contains { $0.id == "python" }, "a project language is not repeated")
        for row in lists.all + lists.project {
            XCTAssertTrue(row.state.hasPrefix("Installed · ") || row.state == "Built in" || row.canInstall || !row.hint.isEmpty, row.name)
        }
        XCTAssertEqual(AddTools.filter(lists.all, "RUST").map(\.id), ["rust"])
        XCTAssertEqual(AddTools.languages(workspace: nil, home: home).all.count, LanguageServers.known.count)
    }

    // MARK: update check

    func testVersionComparison() {
        XCTAssertTrue(UpdateCheck.isNewer("2.10.0", than: "2.9.0"))
        XCTAssertEqual(UpdateCheck.compare("2.9.0", "2.10.0"), -1)
        XCTAssertEqual(UpdateCheck.compare("2.9.0", "v2.9.0"), 0)
        XCTAssertFalse(UpdateCheck.isNewer("v2.9.0", than: "2.9.0"))
        XCTAssertTrue(UpdateCheck.isNewer("2.9.1", than: "2.9.0"))
        XCTAssertFalse(UpdateCheck.isNewer("2.8.9", than: "2.9.0"))
        for junk in ["", "latest", "2.x.0", "2.9.0-beta", "1.2.3.4", "v", "2..0"] {
            XCTAssertNil(UpdateCheck.compare(junk, "2.9.0"), junk)
            XCTAssertFalse(UpdateCheck.isNewer(junk, than: "2.9.0"), junk)
        }
        var cache = UpdateCheck.Cache()
        cache.latest = "nonsense"; cache.url = "https://example.com"
        XCTAssertNil(UpdateCheck.available(cache, current: "2.9.0"), "junk gives no notice")
        XCTAssertEqual(UpdateCheck.parse(Data(#"{"tag_name": "v2.10.0", "html_url": "https://github.com/afj176/mason-agent/releases/tag/v2.10.0"}"#.utf8)),
                       UpdateCheck.Release(version: "2.10.0", url: "https://github.com/afj176/mason-agent/releases/tag/v2.10.0"))
        XCTAssertNil(UpdateCheck.parse(Data(#"{"tag_name": "nightly", "html_url": "https://x"}"#.utf8)))
    }

    func testTheCheckRunsAtMostOnceADayAndCanBeDismissedOrSwitchedOff() async {
        let calls = FetchCounter()
        let fetch: UpdateCheck.Fetch = { request in
            calls.add()
            XCTAssertEqual(request.value(forHTTPHeaderField: "User-Agent"), "MasonAgent-UpdateCheck")
            return Data(#"{"tag_name": "v2.10.0", "html_url": "https://github.com/afj176/mason-agent/releases/tag/v2.10.0"}"#.utf8)
        }
        let start = Date(timeIntervalSince1970: 1_800_000_000)
        var cache = await UpdateCheck.refresh(home: home, now: start, fetch: fetch)
        XCTAssertEqual(calls.value, 1)
        XCTAssertEqual(cache.latest, "2.10.0")
        XCTAssertTrue(FileManager.default.fileExists(atPath: home.appendingPathComponent("update-check.json").path))
        XCTAssertEqual(UpdateCheck.load(home: home).checkedAt, start)

        // Within 24 hours the cache answers.
        cache = await UpdateCheck.refresh(home: home, now: start.addingTimeInterval(23 * 3600), fetch: fetch)
        XCTAssertEqual(calls.value, 1)
        await UpdateCheck.refresh(home: home, now: start.addingTimeInterval(25 * 3600), fetch: fetch)
        XCTAssertEqual(calls.value, 2)

        let release = UpdateCheck.notice(cache, current: "2.9.0")
        XCTAssertEqual(release.map(UpdateCheck.noticeText), "Mason 2.10.0 is available.")
        XCTAssertEqual(release.map(UpdateCheck.cliLine), "Mason 2.10.0 is available: https://github.com/afj176/mason-agent/releases/tag/v2.10.0")
        XCTAssertNil(UpdateCheck.notice(cache, current: "2.10.0"))

        // Dismissing hides the notice for that version only.
        UpdateCheck.dismiss("2.10.0", home: home)
        XCTAssertNil(UpdateCheck.notice(UpdateCheck.load(home: home), current: "2.9.0"))
        var later = UpdateCheck.load(home: home)
        later.latest = "2.11.0"
        XCTAssertEqual(UpdateCheck.notice(later, current: "2.9.0")?.version, "2.11.0")

        // Off: no request, even when due or asked for.
        let said = await UpdateCheck.command("off", home: home, fetch: fetch)
        XCTAssertTrue(said.hasPrefix("Update checks are off."))
        await UpdateCheck.refresh(home: home, now: start.addingTimeInterval(100 * 3600), fetch: fetch)
        _ = await UpdateCheck.command("", home: home, fetch: fetch)
        XCTAssertEqual(calls.value, 2)
        XCTAssertFalse(UpdateCheck.load(home: home).enabled)
        _ = await UpdateCheck.command("on", home: home, fetch: fetch)
        let now = await UpdateCheck.command("", home: home, current: "2.9.0", fetch: fetch)
        XCTAssertEqual(calls.value, 3)
        XCTAssertEqual(now, "Mason 2.10.0 is available: https://github.com/afj176/mason-agent/releases/tag/v2.10.0")

        // A failure is silent and keeps what was known.
        let failing: UpdateCheck.Fetch = { _ in throw MasonError("offline") }
        let kept = await UpdateCheck.refresh(home: home, now: start.addingTimeInterval(200 * 3600), fetch: failing)
        XCTAssertEqual(kept.latest, "2.10.0")
        let unreachable = await UpdateCheck.command("", home: home, fetch: failing)
        XCTAssertEqual(unreachable, "Mason could not reach GitHub to check for updates.")
    }
}

/// Counts calls from a fetch closure.
final class FetchCounter: @unchecked Sendable {
    private let lock = NSLock()
    private var count = 0
    func add() { lock.lock(); count += 1; lock.unlock() }
    var value: Int { lock.lock(); defer { lock.unlock() }; return count }
}
