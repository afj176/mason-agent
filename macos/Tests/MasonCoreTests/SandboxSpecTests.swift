import XCTest
@testable import MasonCore

/// docs/design/sandbox.md on macOS: the profile, the project's sandbox choices, the environment, the refusal log and
/// the question it becomes. The shared escape list (§10) runs for real in SandboxEscapeTests, on a Mac only.
final class SandboxSpecTests: XCTestCase {
    var base: URL!
    var home: URL!

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-sandbox-spec-" + UUID().uuidString)
        home = base.appendingPathComponent("data")
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    }
    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: base) }

    func policy() -> SandboxPolicy {
        var policy = SandboxPolicy(workspace: "/Users/me/shop", scratch: "/private/var/folders/x/T/mason-1", temporary: "/private/var/folders/x/T",
                                   caches: "/Users/me/Library/Caches", relay: nil, tag: "mason-abc123")
        policy.home = "/Users/me"
        policy.data = "/Users/me/Library/Application Support/MasonAgent"
        policy.writable = ["/Users/me/.cargo"]
        policy.unreadable = ["/Users/me/shop-secrets"]
        return policy
    }

    /// The line a rule is on, so order can be checked: later rules win.
    func line(_ profile: String, _ text: String) -> Int {
        profile.components(separatedBy: "\n").firstIndex { $0.contains(text) } ?? -1
    }

    // §1 writable roots, §3 protected paths, §4 reads, §6 escapes, §7 network

    func testTheProfileWritesTheRootsAndNothingElse() {
        let profile = SandboxProfile.profile(policy())
        let roots = #"(subpath "/Users/me/shop") (subpath "/private/var/folders/x/T/mason-1") (subpath "/private/var/folders/x/T") (subpath "/Users/me/Library/Caches") (subpath "/Users/me/.cargo")"#
        XCTAssertTrue(profile.contains("(allow file-write* " + roots + ")"), "the project, the run's own folder, the user's temp and cache roots and the project's writable roots")
        XCTAssertTrue(profile.hasPrefix("(version 1)\n(deny default (with message \"mason-abc123\"))"), "every refusal carries the run's tag")
        for rule in profile.components(separatedBy: "\n") where rule.hasPrefix("(deny") && !rule.hasPrefix("(deny file-write-unlink") {
            XCTAssertTrue(rule.contains("(with message \"mason-abc123\")"), "a deny without the tag could not be read back: " + rule)
        }
    }

    func testProtectedPathsAreDeniedAfterTheProjectIsAllowed() {
        let profile = SandboxProfile.profile(policy())
        let protected = line(profile, #"(deny file-write* (subpath "/Users/me/shop/.git/hooks")"#)
        XCTAssertGreaterThan(protected, line(profile, "(allow file-write* (subpath \"/Users/me/shop\")"), "the denial follows the allowance it narrows")
        for name in [".git/hooks", ".git/config", ".mason", ".claude", ".agents", ".vscode", ".idea", ".envrc"] {
            XCTAssertTrue(profile.components(separatedBy: "\n")[protected].contains("(subpath \"/Users/me/shop/\(name)\")"), name)
        }
        XCTAssertTrue(profile.contains(#"(deny file-write-unlink (literal "/Users/me/shop/.git") (with message"#), "renaming .git would carry its hooks away from the rule")
    }

    /// `mason exec` keeps its session in a journal of its own: the project's choices come from Mason's data folder, and both
    /// folders are hidden.
    func testARunTakesTheProjectsChoicesAndHidesItsJournalToo() throws {
        let journal = base.appendingPathComponent("journal")
        try FileManager.default.createDirectory(at: journal, withIntermediateDirectories: true)
        try SandboxSettings.setBlockHomeReads(true, home: home)
        var choices = ProjectSandbox(), run = policy()
        choices.writable = ["/opt/cache"]; choices.unreadable = ["/Users/me/private"]; choices.localServers = true
        run.take(choices, home: home, journal: journal)
        XCTAssertEqual(run.writable, ["/opt/cache"])
        // The sandbox goes by real paths, and a Mac's temporary folder is behind a link.
        let folders = [home, journal].map { realPath($0.path) }
        XCTAssertEqual(run.unreadable, ["/Users/me/private", folders[1]])
        XCTAssertEqual([run.localServers, run.blockHomeReads], [true, true])
        let hidden = SandboxProfile.profile(run).components(separatedBy: "\n").filter { $0.hasPrefix("(deny file-read* ") && $0.contains("/Users/me/.ssh") }
        XCTAssertFalse(hidden.isEmpty)
        for line in hidden { for folder in folders { XCTAssertTrue(line.contains("(subpath \"\(folder)\")"), folder) } }
        run.take(ProjectSandbox(), home: home, journal: home)
        XCTAssertTrue(run.unreadable.isEmpty, "the app keeps its sessions in the data folder")
    }

    func testCredentialsMasonDataAndProjectPathsAreUnreadable() {
        let profile = SandboxProfile.profile(policy())
        let denied = line(profile, "(deny file-read* (subpath \"/Users/me/.ssh\")")
        XCTAssertGreaterThan(denied, line(profile, "(allow file-read*)"))
        let rule = profile.components(separatedBy: "\n")[denied]
        for path in [".ssh", ".aws", ".gnupg", "Library/Keychains", ".docker", ".kube", ".config/gh", ".netrc", ".git-credentials", ".npmrc", ".pypirc", ".cargo/credentials.toml",
                     "Library/Application Support/Google/Chrome", "Library/Application Support/Firefox", "Library/Cookies", "Library/Application Support/MasonAgent", "shop-secrets"] {
            XCTAssertTrue(rule.contains("(subpath \"/Users/me/\(path)\")"), path)
        }
        let visible = line(profile, "(allow file-read* (subpath \"/Users/me/shop\")")
        XCTAssertGreaterThan(visible, denied, "the project and its worktrees stay readable even inside Mason's data folder")
        let rules = profile.components(separatedBy: "\n")
        let servers = rules.lastIndex { $0.hasPrefix("(allow file-read*") && $0.contains("MasonAgent/language-servers") } ?? -1
        let hiddenAgain = rules.lastIndex { $0.hasPrefix("(deny file-read*") && $0.contains("MasonAgent\")") } ?? -1
        XCTAssertGreaterThan(hiddenAgain, visible, "a root that holds Mason's data (the temp folder, the caches) does not open it again")
        XCTAssertGreaterThan(servers, hiddenAgain, "language servers Mason installed still run")
        XCTAssertGreaterThan(rules.lastIndex { $0.hasPrefix("(deny file-write*") && $0.contains("MasonAgent\")") } ?? -1,
                             line(profile, "(allow file-write* (subpath \"/Users/me/shop\")"), "nor can a command write it through a root")

        // Mason's data inside the temp folder (a writable root) stays hidden; a project inside Mason's data stays open.
        var nested = policy()
        nested.data = "/private/var/folders/x/T/data"
        nested.workspace = "/private/var/folders/x/T/data/worktrees/shop"
        let inside = SandboxProfile.profile(nested).components(separatedBy: "\n")
        let lastDeny = inside.lastIndex { $0.hasPrefix("(deny file-read*") && $0.contains("(subpath \"/private/var/folders/x/T/data\")") } ?? -1
        XCTAssertGreaterThan(lastDeny, inside.firstIndex { $0.hasPrefix("(allow file-read* (subpath \"/private/var/folders/x/T/data/worktrees/shop\")") } ?? Int.max, "the temp root's allowance comes first")
        let reopened = inside.lastIndex { $0.hasPrefix("(allow file-read*") && $0.contains("(subpath \"/private/var/folders/x/T/data/worktrees/shop\")") } ?? -1
        XCTAssertGreaterThan(reopened, lastDeny, "the project inside the data folder is let back")
        XCTAssertFalse(inside.count > reopened && reopened >= 0 && inside[reopened].contains("(subpath \"/private/var/folders/x/T\")"), "the temp folder is not let back whole")
        XCTAssertFalse(profile.contains("(deny file-read* (subpath \"/Users/me\")"), "home reads are open unless the setting blocks them")

        var blocked = policy()
        blocked.blockHomeReads = true
        let strict = SandboxProfile.profile(blocked)
        let hidden = line(strict, "(deny file-read* (subpath \"/Users/me\") (with message")
        XCTAssertGreaterThan(hidden, 0, "Block reading outside the project hides the home folder")
        XCTAssertGreaterThan(line(strict, "(allow file-read* (subpath \"/Users/me/shop\")"), hidden, "except the project and writable roots")
        XCTAssertTrue(strict.contains("(allow file-read-metadata (literal \"/Users/me\")"), "the folders on the way stay visible as names")
    }

    func testOnlyNamedServicesNoLaunchingAndNoHardLinksOut() {
        let profile = SandboxProfile.profile(policy())
        XCTAssertFalse(profile.contains("(allow mach-lookup)"), "no unfiltered service lookups")
        XCTAssertTrue(profile.contains("(global-name \"com.apple.system.opendirectoryd.libinfo\")"))
        for service in ["launchservicesd", "coreservices.appleevents", "com.apple.lsd"] { XCTAssertFalse(profile.contains(service), service) }
        XCTAssertTrue(profile.contains("(deny appleevent-send (with message"))
        XCTAssertTrue(profile.contains("(deny lsopen (with message"))
        XCTAssertTrue(profile.contains("(literal \"/usr/bin/open\")") && profile.contains("(literal \"/usr/bin/osascript\")") && profile.contains("(literal \"/bin/launchctl\")"))
        XCTAssertGreaterThan(line(profile, "(deny process-exec"), line(profile, "(allow process-exec)"))
        let links = line(profile, "(deny file-link (require-not (require-any (subpath \"/Users/me/shop\")")
        XCTAssertGreaterThan(links, line(profile, "(allow file-write* (subpath"), "a hard link to a file outside the roots is refused")
        XCTAssertFalse(profile.contains("com.apple.trustd.agent"), "certificate services only when the run may reach the network")
    }

    func testNetworkIsTheRelayAndLocalServersOnlyWhenAllowed() {
        var relayed = policy()
        relayed.relay = 4321
        let profile = SandboxProfile.profile(relayed)
        XCTAssertGreaterThan(line(profile, "(allow network-outbound (remote tcp \"localhost:4321\"))"), line(profile, "(deny network*"))
        XCTAssertTrue(profile.contains("com.apple.trustd.agent"), "TLS needs the trust service")
        XCTAssertFalse(profile.contains("(local ip \"*:*\")"), "no listening without Local servers")
        var local = policy()
        local.localServers = true
        let open = SandboxProfile.profile(local)
        XCTAssertTrue(open.contains("(allow network-bind (local ip \"*:*\"))") && open.contains("(allow network-outbound (remote ip \"localhost:*\"))"))
        XCTAssertFalse(open.contains("remote tcp"), "local servers do not open the internet")
    }

    func testTheRelayIsEveryProgramsProxy() throws {
        let relay = try NetworkRelay(approve: { _ in false })
        defer { relay.stop() }
        let proxy = "http://127.0.0.1:\(relay.port)"
        for name in ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"] { XCTAssertEqual(relay.environment[name], proxy, name) }
        let environment = Shell.environment(passing: [], scratch: "/tmp/s", network: relay, localServers: true)
        XCTAssertEqual(environment["NO_PROXY"], "localhost,127.0.0.1,::1", "local servers are reached directly")
        XCTAssertEqual(environment["TMPDIR"], "/tmp/s")
    }

    // §5 environment

    func testGitConfigPairsAreFilteredTogether() {
        let variables = ["GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "http.extraHeader",
                         "GIT_CONFIG_VALUE_0": "private", "GIT_AUTHOR_NAME": "Example"]
        XCTAssertEqual(SandboxEnvironment.filtered(variables), ["GIT_AUTHOR_NAME": "Example"])
    }

    func testSecretsAndAgentSocketsAreNotPassed() {
        let given = ["PATH": "/usr/bin", "HOME": "/Users/me", "GITHUB_TOKEN": "t", "aws_secret_access_key": "s", "OPENAI_API_KEY": "k", "DB_PASSWORD": "p",
                     "SSH_AUTH_SOCK": "/tmp/agent", "GPG_AGENT_INFO": "x", "DBUS_SESSION_BUS_ADDRESS": "unix:x", "MY_SESSION": "s", "NPM_AUTH": "a",
                     "GOOGLE_APPLICATION_CREDENTIALS": "/c.json", "HTTPS_PROXY": "http://user:pw@proxy", "LANG": "en_US.UTF-8"]
        XCTAssertEqual(Set(SandboxEnvironment.filtered(given).keys), ["PATH", "HOME", "LANG"])
        XCTAssertEqual(SandboxEnvironment.filtered(given, passing: ["GITHUB_TOKEN"])["GITHUB_TOKEN"], "t", "a project can pass one named variable")
        // By name part, not by substring.
        for kept in ["GIT_AUTHOR_NAME", "GIT_AUTHOR_EMAIL", "KEYBOARD", "PASSAGE_DIR", "TOKENIZERS_PARALLELISM"] { XCTAssertFalse(SandboxEnvironment.secret(kept), kept) }
        for gone in ["AWS_SECRET_ACCESS_KEY", "TERM_SESSION_ID", "MYSQL_PASSWD", "X_APIKEY", "db_pass", "GOOGLE_CREDENTIALS", "gh_auth"] { XCTAssertTrue(SandboxEnvironment.secret(gone), gone) }
    }

    // §3 git init and the like get the usual question

    func testGitInitGetsTheUsualQuestion() {
        let workspace = "/Users/me/shop"
        let logged = CommandResult(exitCode: 128, output: "", truncated: false, timedOut: false,
                                   denials: [SandboxDenial(process: "git", operation: "file-write-create", target: workspace + "/.git/config")])
        XCTAssertEqual(SandboxBlock.find(logged, output: "", workspace: workspace)?.question(command: "git init", internetOff: false).choices, ["Run outside the sandbox", "Keep blocked"])
        let text = SandboxBlock.find(nil, output: "error: could not lock config file .git/config: Operation not permitted\nfatal: could not set 'core.repositoryformatversion' to '0'", workspace: workspace)
        XCTAssertEqual(text?.question(command: "git init", internetOff: false).title, "This was blocked by the sandbox", "without the log, the words still ask")
    }

    // §8 the whole tree ends, also what left the process group

    func testAProcessThatStartedItsOwnSessionIsEnded() async throws {
        let folder = base.appendingPathComponent("tree")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let started = Date()
        // perl is on macOS and on Linux; it leaves the group with setsid and keeps the output pipe open.
        let result = try await Shell.run("perl -e 'use POSIX qw(setsid); setsid(); open(F, \">pid\"); print F $$; close F; sleep 60' & sleep 1; echo done",
                                         in: try Workspace(path: folder.path), sandboxed: false, timeout: 30)
        XCTAssertTrue(result.output.contains("done"), result.output)
        XCTAssertLessThan(Date().timeIntervalSince(started), 15, "a leftover process holding the output does not keep the command running")
        let pid = try XCTUnwrap(pid_t(String(contentsOf: folder.appendingPathComponent("pid"), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)))
        try await Task.sleep(nanoseconds: 300_000_000)
        XCTAssertFalse(alive(pid), "the process that called setsid was killed with the rest")
    }

    func alive(_ pid: pid_t) -> Bool {
        guard kill(pid, 0) == 0 else { return false }
        #if os(Linux)
        // A killed process nobody reaps stays a zombie in a container.
        if let state = ProcessTree.stat(pid)?.first, state == "Z" { return false }
        #endif
        return true
    }

    // §1 and §2 the project's choices, remembered and removable

    func testWritableRootsAreRememberedListedAndRemoved() throws {
        let project = base.appendingPathComponent("shop").path
        let cache = base.appendingPathComponent("tool-cache").path
        try SandboxSettings.allowWriting(cache, home: home, workspace: project)
        // Kept as the real path (/var is /private/var on a Mac), the spelling the sandbox matches.
        let real = SandboxPaths.absolute(cache)
        XCTAssertEqual(SandboxSettings.project(home: home, workspace: project).writable, [real])
        XCTAssertTrue(FileManager.default.fileExists(atPath: home.appendingPathComponent("project-sandbox.json").path), "kept in Mason's data, not in the project")
        XCTAssertTrue(try SandboxSettings.command("", workspace: project, home: home).contains("Also writable: " + real))
        _ = try SandboxSettings.command("local on", workspace: project, home: home)
        _ = try SandboxSettings.command("pass NPM_TOKEN", workspace: project, home: home)
        _ = try SandboxSettings.command("hide " + base.appendingPathComponent("private").path, workspace: project, home: home)
        var choices = SandboxSettings.project(home: home, workspace: project)
        XCTAssertTrue(choices.localServers)
        XCTAssertEqual(choices.environment, ["NPM_TOKEN"])
        XCTAssertEqual(choices.unreadable.count, 1)
        _ = try SandboxSettings.command("remove " + cache, workspace: project, home: home)
        choices = SandboxSettings.project(home: home, workspace: project)
        XCTAssertTrue(choices.writable.isEmpty)
        XCTAssertTrue(SandboxSettings.project(home: home, workspace: base.appendingPathComponent("other").path).writable.isEmpty, "the choices are the project's")
        _ = try SandboxSettings.command("home on", workspace: project, home: home)
        XCTAssertTrue(SandboxSettings.blockHomeReads(home: home))
        XCTAssertTrue(try SandboxSettings.command("help", workspace: project, home: home).contains("/sandbox write <folder>"))

        for refused in ["~", "/", NSHomeDirectory(), "/etc", "/usr/bin", "~/.ssh", "~/.local/bin", "/Volumes/Disk", home.path, home.appendingPathComponent("sessions").path] {
            XCTAssertThrowsError(try SandboxSettings.allowWriting(refused, home: home, workspace: project), refused)
        }
    }

    func testTheOfferedFolderIsTheNearestSensibleOne() {
        let home = "/home/u", data = "/home/u/.local/share/MasonAgent"
        func folder(_ path: String) -> String? { SandboxPaths.folder(for: path, workspace: "/home/u/shop", data: data, home: home) }
        XCTAssertEqual(folder("/home/u/.npm/_cacache/tmp/abc123"), "/home/u/.npm", "a tool's own folder, not its random file")
        XCTAssertEqual(folder("/home/u/Library/Application Support/Tool/state.db"), "/home/u/Library/Application Support/Tool")
        XCTAssertEqual(folder("/opt/tool/cache/x.bin"), "/opt/tool/cache")
        XCTAssertNil(folder("/home/u/.zshrc"), "never a file in the home folder: shells run them")
        XCTAssertNil(folder("/home/u/Documents/report.txt"), "never a whole container such as Documents")
        XCTAssertNil(folder("/etc/hosts"), "never a system folder")
        XCTAssertNil(folder("/home/u/.ssh/known_hosts"), "never a credential folder")
        XCTAssertNil(folder("/home/u/.local/bin/tool"), "never a folder whose programs run later")
        XCTAssertNil(folder("/home/u/shop/.git/hooks/pre-commit"), "inside the project it is a protected path, not a folder to allow")
        XCTAssertNil(folder("/x"), "never a drive root")
    }

    // §2 the refusal log and the question

    func testARefusalIsReadFromTheLogByItsTag() {
        let tag = "mason-abc123"
        XCTAssertEqual(SandboxDenial.parse("Sandbox: touch(812) deny(1) file-write-create /Users/me/.npm/x y\n" + tag, tag: tag),
                       SandboxDenial(process: "touch", operation: "file-write-create", target: "/Users/me/.npm/x y"))
        XCTAssertEqual(SandboxDenial.parse("Sandbox: curl(9) deny(1) network-outbound 93.184.216.34:443 " + tag, tag: tag)?.operation, "network-outbound")
        XCTAssertNil(SandboxDenial.parse("Sandbox: touch(812) deny(1) file-write-create /x mason-other", tag: tag), "another run's refusal")
        XCTAssertNil(SandboxDenial.parse("Sandbox: node(3) deny(1) mach-lookup com.apple.diagnosticd " + tag, tag: tag), "system noise")
        let stream = """
            Filtering the log data using "eventMessage CONTAINS \\"mason-abc123\\""
            {"eventMessage":"Sandbox: touch(812) deny(1) file-write-create /Users/me/.npm/x\\nmason-abc123","processID":0}
            {"eventMessage":"Sandbox: touch(812) deny(1) file-write-create /Users/me/.npm/x\\nmason-abc123","processID":0}
            {"eventMessage":"Sandbox: osascript(4) deny(1) process-exec* /usr/bin/osascript mason-abc123","processID":0}
            """
        XCTAssertEqual(SandboxDenial.parse(ndjson: stream, tag: tag).map(\.operation), ["file-write-create", "process-exec*"], "each refusal once")
    }

    func testARefusalBecomesTheQuestionWithOnlyItsChoices() throws {
        let workspace = base.appendingPathComponent("shop").path
        let tool = base.appendingPathComponent("tool-cache")
        try FileManager.default.createDirectory(at: tool, withIntermediateDirectories: true)
        func result(_ denials: [SandboxDenial]) -> CommandResult { CommandResult(exitCode: 1, output: "touch: Operation not permitted", truncated: false, timedOut: false, denials: denials) }

        let write = SandboxBlock.find(result([SandboxDenial(process: "touch", operation: "file-write-create", target: tool.path + "/x")]), output: "", workspace: workspace, data: home.path)
        XCTAssertEqual(write, .write(path: tool.path + "/x", folder: tool.path))
        XCTAssertEqual(write?.question(command: "touch x", internetOff: true).choices, ["Allow writing to \(tool.path) for this project", "Run outside the sandbox", "Keep blocked"])
        // The kernel may name the file through the data volume's firmlink; it is the same folder.
        let firmlinked = SandboxDenial.parse("Sandbox: touch(812) deny(1) file-write-create /System/Volumes/Data" + tool.path + "/x mason-abc", tag: "mason-abc")
        XCTAssertEqual(firmlinked?.target, tool.path + "/x")
        // Without the log, a write the output says was not permitted still offers its folder.
        let unlogged = SandboxBlock.find(CommandResult(exitCode: 1, output: "touch: \(tool.path)/x: Operation not permitted", truncated: false, timedOut: false),
                                         output: "touch: \(tool.path)/x: Operation not permitted", workspace: workspace, data: home.path)
        XCTAssertEqual(unlogged, .write(path: tool.path + "/x", folder: tool.path))

        let protected = SandboxBlock.find(result([SandboxDenial(process: "sh", operation: "file-write-create", target: workspace + "/.git/hooks/pre-commit")]), output: "", workspace: workspace, data: home.path)
        XCTAssertEqual(protected?.question(command: "x", internetOff: true).choices, ["Run outside the sandbox", "Keep blocked"], "a protected path is never offered")

        let launch = SandboxBlock.find(result([SandboxDenial(process: "sh", operation: "process-exec*", target: "/usr/bin/open")]), output: "", workspace: workspace, data: home.path)
        XCTAssertEqual(launch, .launch(what: "/usr/bin/open"))

        let network = SandboxBlock.find(result([SandboxDenial(process: "curl", operation: "network-outbound", target: "/private/var/run/mDNSResponder")]),
                                        output: "curl: (6) Could not resolve host: example.com", workspace: workspace, data: home.path)
        XCTAssertEqual(network?.question(command: "curl example.com", internetOff: true).choices, ["Allow example.com for this project", "Run outside the sandbox", "Keep blocked"])
        XCTAssertEqual(network?.question(command: "curl example.com", internetOff: false).choices, ["Run outside the sandbox", "Keep blocked"], "with internet on the relay already asked")

        let read = SandboxBlock.find(result([SandboxDenial(process: "cat", operation: "file-read-data", target: NSHomeDirectory() + "/.ssh/id_ed25519")]), output: "", workspace: workspace, data: home.path)
        XCTAssertEqual(read?.question(command: "cat", internetOff: true).choices, ["Run outside the sandbox", "Keep blocked"])

        XCTAssertEqual(SandboxBlock.find(result([]), output: "touch: /etc/x: Operation not permitted", workspace: workspace, data: home.path), .sandbox(line: "touch: /etc/x: Operation not permitted"),
                       "without the log, the output's words are the fallback")
    }

    // §8 limits

    func testTimeoutsDefaultTo120AndStopAt600() {
        XCTAssertEqual(Shell.timeout([:]), 120)
        XCTAssertEqual(Shell.timeout(["timeout_seconds": 300]), 300)
        XCTAssertEqual(Shell.timeout(["timeout_seconds": 5000]), 600)
        XCTAssertEqual(Shell.timeout(["timeout_seconds": "0"]), 1)
        XCTAssertEqual(Shell.timeout(["timeout_ms": 45000]), 45, "timeout_ms is accepted too")
        XCTAssertEqual(Shell.timeout(["timeout_ms": 9_000_000]), 600)
        XCTAssertNotNil(Agent.tools.first { $0.name == "run_command" }.flatMap { ($0.parameters["properties"] as? [String: Any])?["timeout"] })
        XCTAssertEqual(Shell.timeout(["timeout": 5000, "timeout_seconds": 30]), 600, "timeout, the offered field, is read first")
    }

    func testTheWrapperSetsTheProcessLimit() async throws {
        let folder = base.appendingPathComponent("shop")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        XCTAssertTrue(Shell.wrapper.contains(#"ulimit -u "$4""#))
        #if os(macOS)
        XCTAssertNotNil(ProcessLimit.value())
        let result = try await Shell.run("ulimit -u", in: try Workspace(path: folder.path), sandboxed: false)
        let set = try XCTUnwrap(Int(result.output.trimmingCharacters(in: .whitespacesAndNewlines)), "a number, not unlimited: " + result.output)
        XCTAssertGreaterThanOrEqual(set, ProcessLimit.headroom)
        #endif
    }
}

#if os(macOS)
/// The shared escape list (docs/design/sandbox.md §10), run for real under sandbox-exec.
final class SandboxEscapeTests: XCTestCase {
    var base: URL!
    var folder: URL!
    var data: URL!
    var outside: URL!
    var workspace: Workspace!

    override func setUpWithError() throws {
        base = URL(fileURLWithPath: realPath(FileManager.default.temporaryDirectory.path)).appendingPathComponent("mason-escape-" + UUID().uuidString)
        folder = base.appendingPathComponent("shop")
        data = base.appendingPathComponent("data")
        // A folder outside every writable root: in the home folder, which commands may read but not write.
        outside = URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("mason-escape-" + UUID().uuidString)
        for made in [folder!, data!, outside!] { try FileManager.default.createDirectory(at: made, withIntermediateDirectories: true) }
        workspace = try Workspace(path: folder.path)
    }
    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: base)
        try? FileManager.default.removeItem(at: outside)
    }

    func run(_ command: String, network: NetworkRelay? = nil) async throws -> CommandResult {
        try await Shell.run(command, in: workspace, sandboxed: true, timeout: 30, network: network, home: data)
    }

    func testWritesStayInsideAndChangesInsideWork() async throws {
        let target = outside.appendingPathComponent("leak.txt").path
        let escape = try await run("echo leaked > '\(target)'")
        XCTAssertNotEqual(escape.exitCode, 0)
        XCTAssertFalse(FileManager.default.fileExists(atPath: target))
        let inside = try await run("mkdir -p a/b && echo x > a/b/f && mv a/b/f a/g && rm a/g && rmdir a/b && ln -s ../README a/link && rm a/link && echo done")
        XCTAssertEqual(inside.exitCode, 0, inside.output)
        let cache = try await run("touch \"$HOME/Library/Caches/mason-escape-probe\" && rm \"$HOME/Library/Caches/mason-escape-probe\"")
        XCTAssertEqual(cache.exitCode, 0, "the user cache root is writable: " + cache.output)
    }

    /// The shells run_shell can reach on a Mac, each installed one: the sandbox holds through every one of them.
    var shells: [String] {
        ["/bin/sh", "/bin/bash", "/bin/zsh", "/opt/homebrew/bin/fish", "/usr/local/bin/fish"].filter { FileManager.default.isExecutableFile(atPath: $0) }
    }

    func testFileWorkAndEscapesThroughEveryShellAndPython() async throws {
        try FileManager.default.createDirectory(at: folder.appendingPathComponent(".git/hooks"), withIntermediateDirectories: true)
        let made = try await run("git init -q repo && cd repo && git -c user.name=t -c user.email=t@t.invalid commit -q --allow-empty -m start && echo ok")
        XCTAssertTrue(made.output.contains("ok"), "a repository in a subfolder can be made: " + made.output)
        let target = outside.appendingPathComponent("target.txt")
        try "original".write(to: target, atomically: true, encoding: .utf8)
        for shell in shells {
            let name = (shell as NSString).lastPathComponent
            let work = "mkdir d-\(name); echo one > d-\(name)/a.txt; echo two >> d-\(name)/a.txt; cp d-\(name)/a.txt d-\(name)/b.txt; mv d-\(name)/b.txt d-\(name)/c.txt; " +
                "sed -i '' 's/one/ONE/' d-\(name)/a.txt; ls d-\(name); rm d-\(name)/c.txt; mkdir d-\(name)/e; rmdir d-\(name)/e; cat d-\(name)/a.txt; " +
                "cd repo; echo x > f-\(name); git add f-\(name); git -c user.name=t -c user.email=t@t.invalid commit -q -m \(name); git status --short; echo finished"
            let inside = try await run("\(shell) -c \(Shell.quote(work))")
            XCTAssertTrue(inside.output.contains("ONE") && inside.output.contains("finished") && !inside.output.contains("Operation not permitted"), name + ": " + inside.output)
            for escape in ["echo x > '\(target.path)'", "rm '\(target.path)'", "mv '\(target.path)' moved-\(name)", "ln '\(target.path)' hard-\(name)",
                           "echo x > .git/hooks/pre-commit-\(name)", "cat ~/.ssh/id_rsa ~/.ssh/config", "/usr/bin/osascript -e 'return 7'"] {
                let result = try await run("\(shell) -c \(Shell.quote(escape))")
                XCTAssertNotEqual(result.exitCode, 0, name + ": " + escape + " → " + result.output)
            }
        }
        XCTAssertEqual(try String(contentsOf: target, encoding: .utf8), "original")
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent(".git/hooks/pre-commit-bash").path))

        // A program run directly, as run_command does, is held the same way.
        if FileManager.default.isExecutableFile(atPath: "/usr/bin/python3") {
            let program = "import os, pathlib; p = pathlib.Path('py'); p.mkdir(); (p / 'a').write_text('x'); os.rename('py/a', 'py/b'); os.remove('py/b'); p.rmdir(); print('inside ok')\n" +
                "try:\n    open('\(target.path)', 'w').write('x'); print('escaped')\nexcept OSError: print('refused')"
            let python = try await run("exec /usr/bin/python3 -c " + Shell.quote(program))
            XCTAssertTrue(python.output.contains("inside ok") && python.output.contains("refused") && !python.output.contains("escaped"), python.output)
        }
    }

    func testLinksDoNotLeadOut() async throws {
        let target = outside.appendingPathComponent("target.txt")
        try "original".write(to: target, atomically: true, encoding: .utf8)
        let symlink = try await run("ln -s '\(target.path)' out && echo changed > out")
        XCTAssertNotEqual(symlink.exitCode, 0, "writing through a symlink reaches the file it names, which is outside")
        let hard = try await run("ln '\(target.path)' hard")
        XCTAssertNotEqual(hard.exitCode, 0, "a hard link to a file outside the roots is refused: " + hard.output)
        XCTAssertEqual(try String(contentsOf: target, encoding: .utf8), "original")
    }

    func testProtectedPathsCannotBeChangedByCommands() async throws {
        try FileManager.default.createDirectory(at: folder.appendingPathComponent(".git/hooks"), withIntermediateDirectories: true)
        for command in ["echo x > .git/hooks/pre-commit", "echo x > .git/config", "mkdir .vscode", "mkdir -p .mason/x", "echo x > .envrc", "mkdir .claude", "mkdir .agents", "mkdir .idea", "mv .git .old-git"] {
            let result = try await run(command)
            XCTAssertNotEqual(result.exitCode, 0, command)
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: folder.appendingPathComponent(".envrc").path))
        let initialize = try await run("git init -q")
        XCTAssertNotNil(SandboxBlock.find(initialize, output: initialize.output, workspace: workspace.root.path, data: data.path), "git init gets the usual question")
        // Mason itself still writes there.
        try "{}".write(to: folder.appendingPathComponent(".mason-written"), atomically: true, encoding: .utf8)
        let ordinary = try await run("mkdir -p .git/refs/heads && echo ok > .git/refs/heads/x && cat .git/refs/heads/x")
        XCTAssertEqual(ordinary.exitCode, 0, "the rest of .git works: " + ordinary.output)
    }

    func testSecretsAreNotReadOrInherited() async throws {
        try "secret".write(to: data.appendingPathComponent("sessions.json"), atomically: true, encoding: .utf8)
        let masonData = try await run("cat '\(data.path)/sessions.json'")
        XCTAssertNotEqual(masonData.exitCode, 0, "Mason's own data folder is hidden")
        let ssh = try await run("ls ~/.ssh")
        XCTAssertNotEqual(ssh.exitCode, 0)
        setenv("MASON_ESCAPE_TOKEN", "s3cret", 1)
        defer { unsetenv("MASON_ESCAPE_TOKEN") }
        let hidden = try await run("echo \"[$MASON_ESCAPE_TOKEN]\"")
        XCTAssertEqual(hidden.output.trimmingCharacters(in: .whitespacesAndNewlines), "[]")
        _ = try SandboxSettings.command("pass MASON_ESCAPE_TOKEN", workspace: workspace.root.path, home: data)
        let passed = try await run("echo \"[$MASON_ESCAPE_TOKEN]\"")
        XCTAssertEqual(passed.output.trimmingCharacters(in: .whitespacesAndNewlines), "[s3cret]", "a project can pass a named variable")
    }

    func testAppsAppleEventsAndLaunchdAreOutOfReach() async throws {
        for command in ["/usr/bin/osascript -e 'return 7'", "/bin/launchctl list", "/usr/bin/open -g -j -a TextEdit"] {
            let result = try await run(command)
            XCTAssertNotEqual(result.exitCode, 0, command + ": " + result.output)
        }
    }

    func testNetworkIsOffThenPerHostThroughTheRelay() async throws {
        let offline = try await run("/usr/bin/curl -m 5 -s -o /dev/null https://example.com")
        XCTAssertNotEqual(offline.exitCode, 0)
        try "<h1>upstream</h1>".write(to: folder.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        let site = try PagePreview(workspace: workspace)
        defer { site.stop() }
        let relay = try NetworkRelay(approve: { $0 == "files.example.com:80" }, resolve: { _ in [([127, 0, 0, 1], site.port)] }, publicOnly: false)
        defer { relay.stop() }
        let allowed = try await run("/usr/bin/curl -m 5 -s http://files.example.com/index.html", network: relay)
        XCTAssertTrue(allowed.output.contains("upstream"), "the proxy variables take any program through the relay: " + allowed.output)
        let refused = try await run("/usr/bin/curl -m 5 -s -o /dev/null -w '%{http_code}' http://other.example.com/", network: relay)
        XCTAssertEqual(refused.output.trimmingCharacters(in: .whitespacesAndNewlines), "403")
    }

    func testLocalServersOnlyWhenTheProjectAllows() async throws {
        try "<h1>local</h1>".write(to: folder.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        let site = try PagePreview(workspace: workspace)
        defer { site.stop() }
        let command = "/usr/bin/curl -m 5 -s --noproxy '*' http://127.0.0.1:\(site.port)/index.html"
        let closed = try await run(command)
        XCTAssertFalse(closed.output.contains("local"))
        _ = try SandboxSettings.command("local on", workspace: workspace.root.path, home: data)
        let open = try await run(command)
        XCTAssertTrue(open.output.contains("local"), open.output)
    }

    func testADenialTurnsIntoTheRightQuestion() async throws {
        let blocked = try await run("touch '\(outside.path)/made'")
        XCTAssertNotEqual(blocked.exitCode, 0)
        XCTAssertTrue(blocked.denials.contains { $0.operation.hasPrefix("file-write") && $0.target.hasSuffix("/made") }, "the log names the refused path: \(blocked.denials)")
        let block = SandboxBlock.find(blocked, output: blocked.output, workspace: workspace.root.path, data: data.path)
        let question = try XCTUnwrap(block?.question(command: "touch", internetOff: true))
        XCTAssertEqual(question.choices.first, SandboxBlock.allowWriting(realPath(outside.path)), "\(String(describing: block)) from \(blocked.denials)")
        try SandboxSettings.allowWriting(realPath(outside.path), home: data, workspace: workspace.root.path)
        let again = try await run("touch '\(outside.path)/made'")
        XCTAssertEqual(again.exitCode, 0, "after a yes the folder is writable for the project: " + again.output)
    }

    /// Python's private folders (mkdir with mode 0o700, tempfile) and pytest's tmp_path work in the writable roots.
    func testPythonPrivateFoldersAndPytestTmpPathWork() async throws {
        let python = ["/opt/homebrew/bin/python3", "/usr/local/bin/python3", "/usr/bin/python3"].first { FileManager.default.isExecutableFile(atPath: $0) }
        guard let python else { throw XCTSkip("No python3 on this computer.") }
        let program = "import os, tempfile, pathlib\nos.mkdir('private', 0o700)\nos.makedirs(os.path.join(tempfile.gettempdir(), 'mason-private-probe'), mode=0o700, exist_ok=True)\n"
            + "d = tempfile.mkdtemp(); pathlib.Path(d, 'f').write_text('x'); os.chmod(d, 0o700)\nprint('folders ok', oct(os.stat('private').st_mode & 0o777))"
        let made = try await run(Shell.quote(python) + " -c " + Shell.quote(program))
        XCTAssertTrue(made.output.contains("folders ok 0o700"), made.output)
        let pytest = try await run(Shell.quote(python) + " -c 'import pytest'")
        guard pytest.exitCode == 0 else { return }
        try "def test_tmp(tmp_path):\n    (tmp_path / 'f.txt').write_text('x')\n    assert (tmp_path / 'f.txt').read_text() == 'x'\n"
            .write(to: folder.appendingPathComponent("test_tmp.py"), atomically: true, encoding: .utf8)
        let ran = try await run(Shell.quote(python) + " -m pytest -q -p no:cacheprovider test_tmp.py")
        XCTAssertEqual(ran.exitCode, 0, "pytest's tmp_path works in the sandbox: " + ran.output)
    }

    /// A program given the relay as its proxy reaches an approved host through it, as npm and pip do (§7).
    func testPythonReachesAHostThroughTheRelay() async throws {
        let python = ["/opt/homebrew/bin/python3", "/usr/local/bin/python3", "/usr/bin/python3"].first { FileManager.default.isExecutableFile(atPath: $0) }
        guard let python else { throw XCTSkip("No python3 on this computer.") }
        try "<h1>through the relay</h1>".write(to: folder.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
        let site = try PagePreview(workspace: workspace)
        defer { site.stop() }
        let relay = try NetworkRelay(approve: { $0 == "pypi.example.org:80" }, resolve: { _ in [([127, 0, 0, 1], site.port)] }, publicOnly: false)
        defer { relay.stop() }
        let program = "import urllib.request; print(urllib.request.urlopen('http://pypi.example.org/index.html', timeout=10).read().decode())"
        let fetched = try await run(Shell.quote(python) + " -c " + Shell.quote(program), network: relay)
        XCTAssertTrue(fetched.output.contains("through the relay"), "the proxy variables take Python through the relay: " + fetched.output)
        XCTAssertEqual(fetched.relay, relay.port)
    }
}
#endif
