import XCTest
@testable import MasonCore

/// Letters with accents, and Korean and Japanese ones, reach a program and are found as they are written. A Mac takes them
/// apart in what a program is started with and in the names of files (docs/design/review-fixes.md §25).
final class ExactLettersTests: XCTestCase {
    private var area: URL!
    private let city = "Z\u{fc}rich \u{d55c}\u{ad6d}\u{c5b4} \u{304c}"

    override func setUpWithError() throws {
        area = FileManager.default.temporaryDirectory.appendingPathComponent("mason-letters-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: area.appendingPathComponent("project"), withIntermediateDirectories: true)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: area) }

    private var project: String { realPath(area.path) + "/project" }
    private func content(_ path: String) -> [UInt8] { [UInt8](FileManager.default.contents(atPath: path) ?? Data("no file".utf8)) }
    /// A file or folder with a name of exactly these bytes.
    private func make(_ name: String, _ text: String? = nil) throws {
        guard let text else { XCTAssertEqual(mkdir(project + "/" + name, 0o755), 0, name); return }
        let file = try XCTUnwrap(fopen(project + "/" + name, "w"), name)
        fputs(text, file); fclose(file)
    }

    func testEveryArgumentArrivesAsItIs() throws {
        let words = [city, "Zu\u{308}rich", "\u{304b}\u{3099}", "🐻 \\ \"two\" '$HOME' `x` $(x) %s \\n \\0303 \\c", "", ".", "\\", "two\nlines\n", " ", "\t\u{1}\u{7f}", "plain"]
        // printf ends each one with a NUL.
        let ways: [(String, (Process) -> Void)] = [
            ("as Mason starts a program", { $0.prepare("/usr/bin/printf", ["%s\\0"] + words, environment: [:]) }),
            ("through the shell", { $0.throughShell("/usr/bin/printf", ["%s\\0"] + words, environment: [:]) }),
        ]
        for (way, set) in ways {
            let process = Process(), output = Pipe()
            set(process)
            process.standardOutput = output
            try process.run()
            let said = [UInt8](output.fileHandleForReading.readDataToEndOfFile())
            process.waitUntilExit()
            XCTAssertEqual(process.terminationStatus, 0, way)
            XCTAssertEqual(said, words.flatMap { Array($0.utf8) + [0] }, way + ": " + String(decoding: said, as: UTF8.self))
        }
    }

    func testAVariableToo() throws {
        let given = ["GREETING": city, "PLAIN": "a \\n b", "PASSWORD": "p\u{e4}ss'w\"$x\\n ", "odd.name": city]
        let ways: [(String, (Process, String) -> Void)] = [
            ("as Mason starts a program", { $0.prepare("/usr/bin/printenv", [$1], environment: given) }),
            ("through the shell", { $0.throughShell("/usr/bin/printenv", [$1], environment: given) }),
        ]
        for (way, set) in ways {
            for name in ["GREETING", "PASSWORD", "PLAIN"] {
                let process = Process(), output = Pipe()
                set(process, name)
                XCTAssertFalse((process.arguments ?? []).joined().contains("ss'w"), "a password is not for everybody to see")
                process.standardOutput = output
                try process.run()
                let said = [UInt8](output.fileHandleForReading.readDataToEndOfFile())
                process.waitUntilExit()
                XCTAssertEqual(said, Array(((given[name] ?? "") + "\n").utf8), way + ": " + String(decoding: said, as: UTF8.self))
            }
        }
    }

    func testTheProgramIsTheProcessThatWasStarted() throws {
        for way in ["direct", "shell"] {
            let process = Process(), output = Pipe(), arguments = ["-c", "echo $$; exit 7", city]
            process.prepare("/bin/sh", arguments, environment: [:])
            if way == "shell" { process.throughShell("/bin/sh", arguments, environment: [:]) }
            process.standardOutput = output
            try process.run()
            let said = String(decoding: output.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
            process.waitUntilExit()
            XCTAssertEqual(said, "\(process.processIdentifier)\n", way); XCTAssertEqual(process.terminationStatus, 7, way)
        }
        let missing = Process()
        missing.prepare(project + "/none", [city], environment: [:])
        XCTAssertThrowsError(try missing.run())
    }

    func testACommandWritesAndSaysWhatItWasGiven() async throws {
        let workspace = try Workspace(path: project)
        for sandboxed in [false, true] where !sandboxed || Shell.sandboxAvailable {
            let result = try await Shell.run("printf '\(city)' > out.txt; echo '\(city)'; grep -c '\(city)' out.txt", in: workspace, sandboxed: sandboxed, timeout: 60, home: area.appendingPathComponent("home"))
            XCTAssertEqual(Array(result.output.utf8), Array((city + "\n1\n").utf8), result.output)
            XCTAssertEqual(content(project + "/out.txt"), Array(city.utf8))
        }
    }

    func testAHookAServerAndACommit() async throws {
        let hook = Hooks.execute("printf '\(city)'", input: Data(), folder: URL(fileURLWithPath: project), seconds: 20, environment: [:])
        XCTAssertEqual(Array(hook.out.utf8), Array(city.utf8)); XCTAssertEqual(hook.code, 0)

        let file = project + "/given.txt"
        let link = try McpStdio(McpServer(name: "notes", executable: "/bin/sh", arguments: ["-c", "printf %s \"$1\" > '\(file)'; exec cat > /dev/null", "notes", city], timeoutSeconds: 10))
        for _ in 0..<100 where content(file) != Array(city.utf8) { try await Task.sleep(nanoseconds: 50_000_000) }
        XCTAssertEqual(content(file), Array(city.utf8))
        link.process.terminate()

        // Git puts letters together itself on a Mac, unless a repository that came from elsewhere says otherwise.
        let made = try RunProject()
        defer { made.remove() }
        try made.git("config", "core.precomposeUnicode", "false")
        try await OwnGit(made.root).ask(["commit", "--quiet", "--allow-empty", "-m", city], use: .commit)
        XCTAssertEqual(Array(try made.git("log", "-1", "--format=%s").utf8), Array(city.utf8))
    }

    func testRipgrepLooksForTheSameWord() throws {
        let tools = area.path + "/tools", before = LoginPath.shared
        try FileManager.default.createDirectory(atPath: tools, withIntermediateDirectories: true)
        try "#!/bin/sh\nwhile [ \"$1\" != -e ]; do shift; done\nword=$2; shift 3\nexec grep -lF -e \"$word\" -- \"$@\"\n".write(toFile: tools + "/rg", atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: tools + "/rg")
        LoginPath.shared = LoginPath(given: tools + ":/usr/bin:/bin", shells: [], hasTerminal: true)
        defer { LoginPath.shared = before }
        try make("a.txt", "in \(city)\n"); try make("b.txt", "elsewhere\n")
        XCTAssertEqual(Ripgrep.filter(["a.txt", "b.txt"], query: try SearchQuery(city), in: try Workspace(path: project)), ["a.txt"])
    }

    func testANameIsListedAsItIsTyped() throws {
        let apart = "gemu\u{308}se.txt", typed = "gem\u{fc}se.txt"
        try make(apart, "x"); try make(".gitignore", "Ausg\u{e4}nge/\n")
        for folder in ["Ausga\u{308}nge", "Ka\u{308}se"] { try make(folder); try make(folder + "/x.txt", "x") }
        let workspace = try Workspace(path: project), paths = try workspace.files().paths
        func bytes(_ names: [String]) -> [[UInt8]] { names.map { Array($0.utf8) } }
        if access(project + "/" + typed, F_OK) == 0 {
            XCTAssertEqual(bytes(paths), bytes([".gitignore", "K\u{e4}se/x.txt", typed]))
            XCTAssertEqual(paths.filter { FileTools.matches($0, glob: "*m\u{fc}se*") }, [typed])
            for named in ["K\u{e4}se", "Ka\u{308}se"] { XCTAssertEqual(bytes(try workspace.files(under: named).paths), bytes(["K\u{e4}se/x.txt"])) }
        } else {
            // This disk tells the two apart, so a file keeps the name it has.
            XCTAssertEqual(bytes(paths), bytes([".gitignore", "Ausga\u{308}nge/x.txt", "Ka\u{308}se/x.txt", apart]))
            XCTAssertEqual(bytes(try workspace.files(under: "Ka\u{308}se").paths), bytes(["Ka\u{308}se/x.txt"]))
            try make(typed, "y")
            let both = bytes(try workspace.files().paths)
            XCTAssertEqual(both.count, 5); XCTAssertTrue(both.contains(Array(apart.utf8)) && both.contains(Array(typed.utf8)))
        }
    }
}
