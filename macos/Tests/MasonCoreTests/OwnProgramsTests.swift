import XCTest
@testable import MasonCore

/// The programs Mason starts for itself never come out of the project, also when PATH leads into it
/// (docs/design/review-fixes.md §4). Every program here notes its own full path when it runs.
final class OwnProgramsTests: XCTestCase {
    private var desk: RunProject!
    private var kept: LoginPath!, path = "", folder = "", data: String?

    override func setUpWithError() throws {
        desk = try RunProject()
        kept = LoginPath.shared; path = ProcessInfo.processInfo.environment["PATH"] ?? ""; folder = FileManager.default.currentDirectoryPath
        // The helpers for symbols, without what they would answer.
        for file in ["typescript-symbols.cjs", "typescript/typescript.js", "python-symbols.py", "python/jedi/jedi.py"] {
            try FileManager.default.createDirectory(at: base.appendingPathComponent("symbols/" + file).deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data().write(to: base.appendingPathComponent("symbols/" + file))
        }
        setenv("MASON_LANGUAGE_TOOLS", base.appendingPathComponent("symbols").path, 1)
        data = ProcessInfo.processInfo.environment["MASON_DATA_HOME"]
        setenv("MASON_DATA_HOME", desk.home.path, 1)
    }
    override func tearDown() {
        _ = FileManager.default.changeCurrentDirectoryPath(folder)
        LoginPath.shared = kept; OwnPrograms.workedIn = nil
        setenv("PATH", path, 1); unsetenv("MASON_LANGUAGE_TOOLS"); unsetenv("MASON_PYTHON")
        if let data { setenv("MASON_DATA_HOME", data, 1) } else { unsetenv("MASON_DATA_HOME") }
        desk.remove()
    }

    private var base: URL { desk.root.deletingLastPathComponent() }
    /// A program the project brings along, and one of the user's own.
    private func brought(_ name: String) -> String { desk.root.path + "/node_modules/.bin/" + name }
    private func mine(_ name: String) -> String { base.path + "/tools/" + name }

    @discardableResult
    private func program(_ path: String, _ lines: String = "exit 0", first: String = "#!/bin/sh") throws -> String {
        try FileManager.default.createDirectory(atPath: (path as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        let note = first == "#!/bin/sh" ? "echo \"$0\" >> '\(base.path)/ran.txt'\n" : ""
        try (first + "\n" + note + lines + "\n").write(toFile: path, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: path)
        return path
    }
    /// The programs of the project that ran.
    private var ran: [String] {
        let all = (try? String(contentsOfFile: base.path + "/ran.txt", encoding: .utf8)) ?? ""
        return all.split(separator: "\n").map(String.init).filter { !$0.hasPrefix(base.path + "/tools/") }
    }
    /// PATH as the terminal that Mason was started in has it.
    private func terminal(_ folders: [String]) {
        let all = (folders + ["/usr/bin", "/bin"]).joined(separator: ":")
        LoginPath.shared = LoginPath(given: all, shells: [], hasTerminal: true)
        setenv("PATH", all, 1)
    }

    func testNoneIsFoundInTheProject() async throws {
        let names = ["rg", "node", "python3", "llama-server", "clangd", "npx", "gh"]
        for name in names {
            try program(brought(name)); try program(mine(name))
            // A program elsewhere that is a link into the project, and one in the project that is a link out of it.
            for (at, to) in [(base.path + "/single/" + name, brought(name)), (desk.root.path + "/out/" + name, mine(name))] {
                try FileManager.default.createDirectory(atPath: (at as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
                try FileManager.default.createSymbolicLink(atPath: at, withDestinationPath: to)
            }
        }
        try FileManager.default.createSymbolicLink(atPath: base.path + "/shortcut", withDestinationPath: desk.root.path + "/node_modules/.bin")
        XCTAssertTrue(FileManager.default.changeCurrentDirectoryPath(desk.root.path))
        terminal(["./node_modules/.bin", "node_modules/.bin", desk.root.path + "/node_modules/.bin", base.path + "/shortcut", base.path + "/single", desk.root.path + "/out", base.path + "/tools"])
        let workspace = try Workspace(path: desk.root.path)
        let found: [(String, String?)] = [
            ("node", OwnPrograms.find("node", for: workspace)),
            ("python3", TransformersRuntime.python(for: workspace)),
            ("node", SymbolService.helper(for: "ts", in: workspace)?.first),
            ("python3", SymbolService.helper(for: "py", in: workspace)?.first),
            ("clangd", LanguageServers.server(for: "c", home: desk.home, in: workspace)?.command.first),
            ("npx", McpEnvironment.find("npx", project: desk.root)),
        ]
        func plain(_ path: String) -> String { URL(fileURLWithPath: path).standardizedFileURL.path }
        for (name, program) in found { XCTAssertEqual(program.map(plain), plain(mine(name)), name) }
        // These two are looked for where programs usually are first, and this computer may have them there.
        for (name, program) in [("rg", Ripgrep.path(for: workspace)), ("llama-server", LlamaRuntime.find(chosen: nil))] {
            XCTAssertTrue(([mine(name)] + OwnPrograms.usual.map { $0 + "/" + name }).contains(program ?? ""), "\(name): \(program ?? "none")")
        }
        // Without one of the user's own there is none.
        XCTAssertTrue(FileManager.default.fileExists(atPath: mine("gh")))
        XCTAssertEqual(OwnPrograms.find("gh", in: LoginPath.shared.folders, for: workspace), mine("gh"))
        try FileManager.default.removeItem(atPath: mine("gh"))
        XCTAssertNil(OwnPrograms.find("gh", in: [desk.root.path + "/node_modules/.bin", base.path + "/single", desk.root.path + "/out", "node_modules/.bin"], for: workspace))
        // What a command of the model finds is what the user's terminal finds.
        let shell = try await Shell.run("command -v node", in: workspace, sandboxed: false, timeout: 20) { _ in }
        XCTAssertTrue(shell.output.contains("node_modules/.bin/node"), shell.output)
    }

    func testTheRepositoryAroundTheProjectAndTheFolderOfItsWorktree() throws {
        try desk.write("packages/app/a.txt", "one\n"); try desk.commit("start")
        try program(brought("rg"))
        let app = desk.root.path + "/packages/app"
        XCTAssertTrue(ProjectFolders([app]).brought(brought("rg")), "the repository it lies in")
        XCTAssertTrue(ProjectFolders([desk.root.path]).brought(app + "/tools/rg"))
        // A worktree elsewhere: PATH can still lead to the folder it was made from.
        let copy = base.path + "/copy"
        try desk.git("worktree", "add", "-q", copy)
        XCTAssertTrue(ProjectFolders([copy + "/packages/app"]).brought(brought("rg")))
        try "gitdir: ../project/.git/worktrees/copy\n".write(toFile: copy + "/.git", atomically: true, encoding: .utf8)
        XCTAssertTrue(ProjectFolders([copy]).brought(brought("rg")), "also when Git was told to write the way from there")
        // A project beside it, a submodule and a file that says something else: only the folder itself.
        for line in ["gitdir: ../project/.git/modules/copy\n", "gitdir: /.git/worktrees/copy\n", "", "\n"] {
            try line.write(toFile: copy + "/.git", atomically: true, encoding: .utf8)
            XCTAssertFalse(ProjectFolders([copy]).brought(brought("rg")), line)
            XCTAssertTrue(ProjectFolders([copy]).brought(copy + "/bin/rg"), line)
        }
        XCTAssertFalse(ProjectFolders([base.path + "/tool"]).brought(mine("rg")), "a name that only begins the same")
    }

    /// Mason may be started in the home folder, which may even be a repository: the user's own programs lie there.
    func testTheHomeFolderAndAWholeDriveAreNobodysProject() throws {
        let home = base.path + "/person", own = try program(home + "/.local/bin/rg"), notes = home + "/notes"
        try FileManager.default.createDirectory(atPath: home + "/.git", withIntermediateDirectories: true)
        let planted = try program(notes + "/bin/rg")
        for folder in [home, base.path, "/", notes] { XCTAssertFalse(ProjectFolders([folder], home: home).brought(own), folder) }
        XCTAssertTrue(ProjectFolders([notes], home: home).brought(planted))
        XCTAssertFalse(ProjectFolders([home], home: home).brought(planted))
        // The same when the home folder is reached through a link.
        try FileManager.default.createSymbolicLink(atPath: base.path + "/people", withDestinationPath: home)
        XCTAssertFalse(ProjectFolders([base.path + "/people"], home: home).brought(own))
        XCTAssertFalse(ProjectFolders([home], home: base.path + "/people").brought(own))
        // A folder of a drive is a project like any other.
        XCTAssertFalse(ProjectFolders(["/dev"], home: home).brought("/dev/null"))
        XCTAssertTrue(ProjectFolders([base.path + "/tools"], home: home).brought(mine("rg")))
    }

    /// At its start `mason` has no session yet: the folder it was started in counts, and the one it was given.
    func testWithoutASessionTheFolderMasonWasStartedInCounts() throws {
        try desk.write("packages/app/a.txt", "one\n")
        try program(brought("llama-server")); try program(base.path + "/other/bin/llama-server"); try program(mine("llama-server"))
        let folders = [desk.root.path + "/node_modules/.bin", base.path + "/other/bin", base.path + "/tools"]
        func found() -> String? { OwnPrograms.find("llama-server", in: folders) }
        XCTAssertTrue(FileManager.default.changeCurrentDirectoryPath(base.path + "/home"))
        XCTAssertEqual(found(), brought("llama-server"), "no project is known")
        XCTAssertTrue(FileManager.default.changeCurrentDirectoryPath(desk.root.path + "/packages/app"))
        XCTAssertEqual(found(), base.path + "/other/bin/llama-server")
        OwnPrograms.workedIn = base.path + "/other"
        XCTAssertEqual(found(), mine("llama-server"))
    }

    /// npm and npx are scripts: what runs them is looked for on PATH once more, and so is what they start.
    func testAScriptRunsWithTheUsersPrograms() async throws {
        try program(brought("node"), "echo \"the project's\""); try program(mine("node"), "echo \"the user's\"")
        for name in ["npm", "npx", "pyright-langserver"] { try program(mine(name), "", first: "#!/usr/bin/env node") }
        XCTAssertTrue(FileManager.default.changeCurrentDirectoryPath(desk.root.path))
        terminal(["./node_modules/.bin", desk.root.path + "/node_modules/.bin", base.path + "/tools"])
        let workspace = try Workspace(path: desk.root.path)

        let installed = await LanguageServers.runProgram([mine("npm"), "install"], environment: ["MASON_CHECK": "kept"], for: workspace, timeout: 20)
        XCTAssertEqual(installed.output, "the user's\n")
        let answer = try await SymbolService.run([mine("npm")], input: Data("{}".utf8), for: workspace)
        XCTAssertEqual(answer.trimmingCharacters(in: .whitespacesAndNewlines), "the user's")
        XCTAssertEqual(ran, [])

        let given = OwnPrograms.environment(for: workspace, from: ["PATH": LoginPath.shared.path, "MASON_CHECK": "kept"])
        XCTAssertEqual(given, ["PATH": base.path + "/tools:/usr/bin:/bin", "MASON_CHECK": "kept"])
        XCTAssertEqual(OwnPrograms.environment(for: workspace, from: ["PATH": brought("")])["PATH"], "/usr/bin:/bin", "an empty one would mean this folder")
        // A server the user added starts from Mason's own environment.
        let server = McpServer(name: "notes", tools: [], executable: mine("npx"))
        XCTAssertEqual(McpEnvironment.variables(for: server)["PATH"], base.path + "/tools:/usr/bin:/bin")

        // A language server asks the project's own Python, so its PATH stays; only what runs it is named.
        XCTAssertEqual(LanguageServers.server(for: "py", home: desk.home, in: workspace)?.command, [mine("node"), mine("pyright-langserver"), "--stdio"])
        try FileManager.default.removeItem(atPath: mine("node"))
        let left = LanguageServers.server(for: "py", home: desk.home, in: workspace)?.command ?? []
        XCTAssertFalse(left.contains { $0.hasPrefix(desk.root.path) } || left.first == mine("pyright-langserver"), left.joined(separator: " "))
    }

    /// Looking for text and symbols asks nobody, so nothing of the project may run by it.
    func testAReadOnlyRunStartsNothingOfTheProject() async throws {
        for name in ["rg", "node", "python3", "clangd", "git"] { try program(brought(name)) }
        try desk.write("a.ts", "export const a = 1\n"); try desk.write("a.py", "a = 1\n"); try desk.write("a.c", "int a = 1;\n")
        XCTAssertTrue(FileManager.default.changeCurrentDirectoryPath(desk.root.path))
        terminal(["./node_modules/.bin", desk.root.path + "/node_modules/.bin"])
        desk.session.permission = .readOnly
        let symbols = ["a.ts", "a.py", "a.c"].map { tool("find_symbol", #"{"name":"a","path":"\#($0)","line":1}"#) }
        var asked = 0
        await desk.go("Look at it", [call("search_files", ["pattern": "const"]), call("list_files", [:])] + symbols, approve: { _ in asked += 1; return true })
        XCTAssertEqual(desk.session.state, "Completed", desk.session.detail)
        XCTAssertTrue(desk.session.activities.contains { $0.result.contains("a.ts") })
        XCTAssertEqual(ran, []); XCTAssertEqual(asked, 0)
    }

    func testWhatTheUserChoseStaysChosen() throws {
        for name in ["python3", "llama-server", "clangd"] { try program(brought(name)); try program(mine(name)) }
        terminal([base.path + "/tools"])
        let workspace = try Workspace(path: desk.root.path)
        setenv("MASON_PYTHON", brought("python3"), 1)
        XCTAssertEqual(TransformersRuntime.python(for: workspace), brought("python3"))
        XCTAssertEqual(LlamaRuntime.find(chosen: brought("llama-server")), brought("llama-server"))
        try JSONSerialization.data(withJSONObject: ["klingon": [brought("clangd"), "--log"]]).write(to: desk.home.appendingPathComponent("language-servers.json"))
        XCTAssertEqual(LanguageServers.server(for: "klingon", home: desk.home, in: workspace)?.command, [brought("clangd"), "--log"])
    }

    /// The small scripts around a command, a model's server and an update call the system's own programs, and what they start
    /// keeps the PATH it was given.
    func testMasonsOwnScriptsCallTheSystemsPrograms() async throws {
        for name in ["sleep", "tail", "cat", "wc", "rm", "mv", "mkdir", "basename", "unzip"] { try program(brought(name), name == "unzip" ? "echo '<w:t>From the project</w:t>'" : "exit 0") }
        terminal([desk.root.path + "/node_modules/.bin"])
        let command = try await Shell.run("command -v sleep; /bin/sleep 1", in: try Workspace(path: desk.root.path), sandboxed: false, timeout: 20) { _ in }
        XCTAssertTrue(command.output.contains(brought("sleep")), command.output)
        XCTAssertEqual(ran, [], "around a command")

        func script(_ text: String, _ arguments: [String]) throws {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: "/bin/sh"); process.arguments = ["-c", text] + arguments
            process.standardInput = FileHandle.nullDevice; process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
            try process.run(); process.waitUntilExit()
        }
        let run = base.path + "/model.run", log = base.path + "/model.log"
        try Data().write(to: URL(fileURLWithPath: run))
        try script(ModelServer.watcher, ["mason-model", run, log, "/bin/sh", "-c", "command -v sleep; /bin/sleep 1"])
        XCTAssertEqual(try String(contentsOfFile: log, encoding: .utf8), brought("sleep") + "\n")
        XCTAssertFalse(FileManager.default.fileExists(atPath: run))
        XCTAssertEqual(ran, [], "around a model's server")

        for app in ["new/Mason.app", "old/Mason.app"] { try FileManager.default.createDirectory(atPath: base.path + "/" + app, withIntermediateDirectories: true) }
        try Data("2".utf8).write(to: base.appendingPathComponent("new/Mason.app/version"))
        try script(AppUpdate.swapScript, ["mason-update", "", base.path + "/new/Mason.app", base.path + "/old/Mason.app", "0", base.path + "/before"])
        XCTAssertEqual(try? String(contentsOfFile: base.path + "/old/Mason.app/version", encoding: .utf8), "2")
        XCTAssertEqual(ran, [], "around an update")

        // Not a document at all, so only the project's program finds text in it.
        try Data("no document".utf8).write(to: base.appendingPathComponent("letter.docx"))
        XCTAssertThrowsError(try ChatAttachment(file: base.appendingPathComponent("letter.docx")))
        XCTAssertEqual(ran, [], "for a Word document")
    }

    /// llama.cpp loads the libraries it finds in the folder it is started in.
    func testTheEngineIsNotStartedInTheProject() async throws {
        let model = try XCTUnwrap(StandInEngine.model(in: base.appendingPathComponent("nova")))
        let engine = try program(mine("llama-server"), "pwd >> '\(base.path)/where.txt'\nexit 1")
        XCTAssertTrue(FileManager.default.changeCurrentDirectoryPath(desk.root.path))
        _ = LlamaRuntime.build(at: engine)
        do { _ = try await ModelServer.start(model, runtime: engine, context: 4096, progress: { _ in }).stop(); XCTFail("it can't start") } catch {}
        let places = Set(try String(contentsOfFile: base.path + "/where.txt", encoding: .utf8).split(separator: "\n"))
        XCTAssertEqual(places, ["/"])
    }
}
