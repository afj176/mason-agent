import XCTest
@testable import MasonCore

/// PATH from the person's login shell (docs/design/review-fixes.md §25): whatever its start-up files do, Mason gets
/// the value or goes on without it.
final class LoginPathTests: XCTestCase {
    var folder: URL!
    let system = "/usr/bin:/bin"

    override func setUpWithError() throws {
        folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-path-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder.appendingPathComponent("tools"), withIntermediateDirectories: true)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: folder); LoginPath.shared = LoginPath() }

    /// A program of the folder that runs these lines.
    func program(_ name: String, _ lines: String) throws -> String {
        let file = folder.appendingPathComponent(name)
        try ("#!/bin/sh\n" + lines + "\n").write(to: file, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: file.path)
        return file.path
    }
    /// A shell whose start-up files are `lines`; it then runs the command it was given, as a shell does.
    func shell(_ lines: String, named name: String = "shell", after: String = "") throws -> String {
        try program(name, lines + "\nfor command; do :; done\neval \"$command\"\n" + after)
    }
    func reader(_ shells: [String], given: String? = nil, limit: TimeInterval = 5, hasTerminal: Bool = false) -> LoginPath {
        LoginPath(given: given ?? system, shells: shells, limit: limit, hasTerminal: hasTerminal)
    }
    /// The answer as a caller off the main thread gets it, and how long it took.
    func answer(_ path: LoginPath) async -> (String, TimeInterval) {
        let started = Date()
        let value = await Task.detached { path.path }.value
        return (value, Date().timeIntervalSince(started))
    }

    func testTheShellsFoldersComeFirstInItsOrder() async throws {
        let quiet = try shell("PATH=/opt/tools:/usr/local/bin:/bin; export PATH")
        let app = reader([quiet], given: "/usr/bin:/bin:/usr/sbin")
        app.read(anyway: true)
        let (path, _) = await answer(app)
        XCTAssertEqual(path, "/opt/tools:/usr/local/bin:/bin:/usr/bin:/usr/sbin")
    }

    func testAStartUpFileThatPrintsOrAsksDoesNoHarm() async throws {
        let loud = try shell("""
            echo "Welcome back"; printf 'PATH=/wrong no newline'
            read answer; echo "you said $answer"
            echo to-the-terminal > /dev/tty
            PATH=/opt/tools:$PATH; export PATH
            """, after: "echo bye; exit 3")
        let (path, time) = await answer(reader([loud]))
        XCTAssertTrue(path.hasPrefix("/opt/tools:"), path)
        XCTAssertFalse(path.contains("wrong"))
        XCTAssertLessThan(time, 4)
    }

    func testAStartUpFileThatHangsIsEndedAndTheUsualFoldersAreUsed() async throws {
        let hanging = try shell("echo $$ > \(folder.path)/pid; sleep 60")
        let (path, time) = await answer(reader([hanging], limit: 1))
        XCTAssertEqual(path, "/usr/bin:/bin:/opt/homebrew/bin:/usr/local/bin")
        XCTAssertLessThan(time, 4)
        let pid = try XCTUnwrap(pid_t(String(contentsOf: folder.appendingPathComponent("pid"), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)))
        for _ in 0..<100 where ProcessTree.running(pid) { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertFalse(ProcessTree.running(pid))
        let endless = try shell("while :; do echo noise; done", named: "endless")
        let (other, longer) = await answer(reader([endless], limit: 1))
        XCTAssertEqual(other, "/usr/bin:/bin:/opt/homebrew/bin:/usr/local/bin")
        XCTAssertLessThan(longer, 4)
    }

    func testAShellIsStartedOnce() async throws {
        // Started again it would not answer in time, as one whose start-up files take most of the time there is.
        let starts = folder.path + "/starts"
        let slow = try shell("echo started >> \(starts)\n[ $(wc -l < \(starts)) -gt 1 ] && sleep 60\nPATH=/opt/tools:/usr/bin; export PATH")
        let next = try shell("echo next >> \(starts)\nPATH=/opt/other:/usr/bin; export PATH", named: "next")
        let (path, _) = await answer(reader([slow, next], limit: 3))
        XCTAssertEqual(path, "/opt/tools:/usr/bin:/bin")
        XCTAssertEqual(try String(contentsOfFile: starts, encoding: .utf8), "started\n", "the next shell is asked only when this one gives nothing")
    }

    func testAShellThatFailsOrIsNotThereGivesTheUsualFolders() async throws {
        let failing = try program("failing", "exit 1")
        let odd = try program("odd", "echo hello")
        for shells in [[failing], [odd], [folder.path + "/none"], []] {
            let (path, _) = await answer(reader(shells))
            XCTAssertEqual(path, "/usr/bin:/bin:/opt/homebrew/bin:/usr/local/bin", "\(shells)")
        }
        // The next shell is asked when one gives nothing.
        let good = try shell("PATH=/opt/tools:$PATH; export PATH", named: "good")
        let (path, _) = await answer(reader([failing, good]))
        XCTAssertTrue(path.hasPrefix("/opt/tools:"))
    }

    func testAnInteractiveShellHandedOverToAnotherProgramIsAskedWithoutThat() async throws {
        let handed = try shell("[ \"$2\" = -i ] && exec cat\nPATH=/opt/tools:$PATH; export PATH")
        let (path, time) = await answer(reader([handed]))
        XCTAssertTrue(path.hasPrefix("/opt/tools:"), path)
        XCTAssertLessThan(time, 4)
    }

    func testWhatAStartUpFileStartsGoesOn() async throws {
        // An agent started by a start-up file belongs to the person, and holding the output open keeps nobody waiting.
        let agent = try shell("sleep 6 & echo $! > \(folder.path)/agent\nPATH=/opt/tools:$PATH; export PATH")
        let (path, time) = await answer(reader([agent]))
        XCTAssertTrue(path.hasPrefix("/opt/tools:"), path)
        XCTAssertLessThan(time, 3)
        let pid = try XCTUnwrap(pid_t(String(contentsOf: folder.appendingPathComponent("agent"), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)))
        try await Task.sleep(nanoseconds: 400_000_000)
        XCTAssertTrue(ProcessTree.running(pid))
        kill(pid, SIGKILL)
    }

    func testARealShellReadsItsOwnFiles() async throws {
        guard FileManager.default.isExecutableFile(atPath: "/bin/bash") else { throw XCTSkip("No bash here.") }
        try "echo hello from the profile\nexport PATH=/opt/profile:$PATH\n".write(to: folder.appendingPathComponent(".bash_profile"), atomically: true, encoding: .utf8)
        let bash = try program("bash", "HOME=\(folder.path) exec /bin/bash \"$@\"")
        let (path, _) = await answer(reader([bash]))
        XCTAssertTrue(path.hasPrefix("/opt/profile:"), path)
    }

    func testOnlyAProgramWithoutAPersonsPathAsks() async throws {
        let marker = folder.appendingPathComponent("asked")
        let asking = try shell("touch \(marker.path)\nPATH=/opt/tools:$PATH; export PATH")
        // From a terminal, and with folders of the person's own, PATH stays exactly as it was given.
        for path in [reader([asking], hasTerminal: true), reader([asking], given: "/home/me/bin:/usr/bin")] {
            let (value, _) = await answer(path)
            XCTAssertFalse(value.contains("/opt/"), value)
        }
        let terminal = reader([asking], hasTerminal: true)
        terminal.read(anyway: true)
        _ = await answer(terminal)
        XCTAssertFalse(FileManager.default.fileExists(atPath: marker.path), "nobody asked the shell")
        // The app asks also when its PATH was changed for apps.
        let app = reader([asking], given: "/home/me/bin:/usr/bin")
        app.read(anyway: true)
        let (value, _) = await answer(app)
        XCTAssertTrue(value.hasPrefix("/opt/tools:"), value)
        XCTAssertTrue(LoginPath.systemOnly("/usr/bin:/bin")); XCTAssertTrue(LoginPath.systemOnly("")); XCTAssertFalse(LoginPath.systemOnly("/usr/bin:/opt/homebrew/bin"))
    }

    @MainActor
    func testTheMainThreadIsNeverHeld() throws {
        let hanging = try shell("sleep 60")
        let path = reader([hanging], limit: 2)
        let started = Date()
        XCTAssertEqual(path.path, "/usr/bin:/bin:/opt/homebrew/bin:/usr/local/bin")
        XCTAssertLessThan(Date().timeIntervalSince(started), 1)
    }

    func testEverythingMasonStartsFindsWhatTheTerminalFinds() async throws {
        _ = try program("tools/mason-test-tool", "echo found it")
        LoginPath.shared = reader([try shell("PATH=\(folder.path)/tools:$PATH; export PATH")])
        let workspace = try Workspace(path: folder.path)
        let command = try await Shell.run("mason-test-tool", in: workspace, sandboxed: false, timeout: 20)
        XCTAssertEqual(command.output, "found it\n", "commands, checks, jobs, terminals and Git")
        let own = folder!
        let hook = await Task.detached { Hooks.execute("mason-test-tool", input: Data(), folder: own, seconds: 20, environment: [:]) }.value
        XCTAssertEqual(hook.out, "found it\n")
        let installer = await LanguageServers.runProgram(["/bin/sh", "-c", "mason-test-tool"], environment: [:], timeout: 20)
        XCTAssertEqual(installer.output, "found it\n")
        XCTAssertEqual(LanguageServers.find("mason-test-tool", home: folder), folder.path + "/tools/mason-test-tool")
        XCTAssertEqual(SymbolService.onPath("mason-test-tool"), folder.path + "/tools/mason-test-tool")
        // A project of its own: a server's program inside the project is passed over.
        let project = folder.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        try #"{"mcpServers": {"notes": {"command": "mason-test-tool"}}}"#.write(to: project.appendingPathComponent(".mcp.json"), atomically: true, encoding: .utf8)
        XCTAssertEqual(Mcp.projectServers(project).first?.executable, folder.path + "/tools/mason-test-tool")
        let link = try McpStdio(McpServer(name: "notes", executable: "/bin/sh", arguments: ["-c", "mason-test-tool > \(folder.path)/said"]))
        for _ in 0..<200 where link.process.isRunning { try await Task.sleep(nanoseconds: 20_000_000) }
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("said"), encoding: .utf8), "found it\n")
    }
}
