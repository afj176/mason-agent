import XCTest
@testable import MasonCore

/// What a background run did in its copy, brought into the project: byte for byte where the project still has a file as the
/// run found it, and else only when every change fits (docs/design/review-fixes.md §24).
final class ApplyRunTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    private func lines(_ changed: [Int: String] = [:], _ end: String = "\n") -> String { (1...40).map { (changed[$0] ?? "line \($0)") + end }.joined() }
    private func latin(_ text: String) -> Data { text.data(using: .isoLatin1)! }

    /// A project with these files committed, and the copy of it that a background run works in.
    private func start(_ files: [String: Data], settings: [(String, String)] = []) async throws -> (project: RunProject, task: BackgroundTask, copy: URL) {
        let project = try RunProject(); made.append(project)
        for (key, value) in settings { try project.git("config", key, value) }
        for (name, data) in files {
            try project.write(name, data)
            // Git looks again at a file that was written in the second it was added.
            try FileManager.default.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -60)], ofItemAtPath: project.at(name).path)
        }
        try project.commit("start")
        let endpoint = ModelEndpoint(url: "http://127.0.0.1:1/", model: "scripted"), workspace = try Workspace(path: project.root.path)
        let task = try await BackgroundTasks.create(workspace: workspace, prompt: "Change files", endpoint: endpoint, permission: .workspaceEdits, isolation: .worktree, home: project.home)
        BackgroundTasks.write(TaskStatus(state: "Done", detail: "", pid: 0, started: Date()), BackgroundTasks.folder(task.id, project.home).appendingPathComponent("status.json"))
        return (project, task, URL(fileURLWithPath: try XCTUnwrap(task.runIn)))
    }
    /// The run's work: these files are written, and the ones that are nil deleted, with a folder that is left empty.
    private func work(in copy: URL, _ files: [String: Data?]) throws {
        for (name, data) in files where data == nil {
            try FileManager.default.removeItem(at: copy.appendingPathComponent(name))
            var folder = copy.appendingPathComponent(name).deletingLastPathComponent()
            while folder.path.count > copy.path.count, try FileManager.default.contentsOfDirectory(atPath: folder.path).isEmpty { try FileManager.default.removeItem(at: folder); folder.deleteLastPathComponent() }
        }
        for (name, data) in files {
            guard let data else { continue }
            let file = copy.appendingPathComponent(name)
            try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
            try data.write(to: file)
        }
    }
    private func mode(_ url: URL) -> Int { ((try? FileManager.default.attributesOfItem(atPath: url.path))?[.posixPermissions] as? NSNumber)?.intValue ?? 0 }

    /// Files in every encoding and with every kind of line ending, before the run and after it.
    private func manyFiles() -> (before: [String: Data], after: [String: Data?]) {
        var before: [String: Data] = [:], after: [String: Data?] = [:]
        func file(_ name: String, _ was: Data?, _ now: Data?) { before[name] = was; after[name] = .some(now) }
        func text(_ name: String, _ was: String?, _ now: String?) { file(name, was.map { Data($0.utf8) }, now.map { Data($0.utf8) }) }
        text("mark/first line.cs", "\u{FEFF}using A;\r\nclass A\r\n", "\u{FEFF}using A;\r\nusing B;\r\nclass A\r\n")
        text("mark/far.cs", "\u{FEFF}" + lines(), "\u{FEFF}" + lines([15: "LINE 15"]))
        text("mark/added.cs", lines(), "\u{FEFF}" + lines())
        file("latin/new.txt", nil, latin("café\nGröße\n"))
        file("latin/changed.txt", latin("café\n" + lines()), latin("café\n" + lines([2: "é"])))
        file("latin/gone.txt", latin("café\n"), nil)
        file("utf16.txt", Data([0xFF, 0xFE]) + "one\r\ntwo\r\n".data(using: .utf16LittleEndian)!, Data([0xFF, 0xFE]) + "one\r\ntwo é\r\n".data(using: .utf16LittleEndian)!)
        text("form feed.c", "one\nx\u{0C}y\n\u{0C}\nthree\n", "one\nx\u{0C}y\n\u{0C}\nTHREE\n")
        text("separator.js", "one\nx\u{2028}y\nthree\n", "one\nx\u{2028}y\nTHREE\nz\u{2028}\n")
        text("lone cr.txt", "one\nx\ry\nthree\n", "one\nx\ry\nTHREE\n")
        text("crlf/changed.txt", lines([:], "\r\n"), lines([5: "five\r\nand more"], "\r\n"))
        text("crlf/new.txt", nil, "a\r\nb\r\n")
        text("crlf/to lf.txt", lines([:], "\r\n"), lines())
        text("crlf/mixed.txt", "a\r\nb\nc\r\nd\ne\nf\ng\n", "a\r\nnew\r\nb\nc\r\nd\ne\nf\nG\nh\n")
        text("end/kept.txt", "a\nb\nc", "A\nb\nc")
        text("end/added.txt", "a\nb\nc", "a\nb\nc\n")
        text("end/removed.txt", "a\nb\nc\n", "a\nb\nc")
        text("end/more.txt", "a\nb\nc", "a\nb\nc\nd")
        text("blank lines.txt", "a\n\n\nb\n\n\nc\n", "a\n\n\n\nb\n\n\nC\n")
        text("like a patch.txt", "-- a\n++ b\n@@ -1 +1 @@\n\\ No newline\nend\n", "-- a\n++ b\n@@ -1 +1 @@\n\\ No newline\n-- x\n++ y\n@@ -9 +9 @@\nend\n")
        file("data.bin", Data([0, 1, 2, 255]), Data([0, 9, 2, 255, 13, 10]))
        file("new.bin", nil, Data((0..<5000).map { UInt8(truncatingIfNeeded: $0 &* 7) }))
        text("emptied.txt", "a\n", "")
        text("filled.txt", "", "a\nb\n")
        text("new/empty/__init__.py", nil, "")
        text("é ü/'q' \"d\".txt", "a\n", "b\n")
        text("名前/ファイル.txt", nil, "n\n")
        text("[x]{y}$z%.txt", "a\n", "b\n")
        text("-dash.txt", "a\n", "b\n")
        text("file", "a file\n", nil)
        text("file/in it.txt", nil, "now a folder\n")
        text("folder/deep/in it.txt", "a folder\n", nil)
        text("folder", nil, "now a file\n")
        return (before, after)
    }

    func testEveryFileComesAsTheRunLeftIt() async throws {
        let (before, after) = manyFiles(), (project, task, copy) = try await start(before.merging(["same.txt": Data("same\n".utf8)]) { $1 })
        try work(in: copy, after)
        let said = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(said.refused, []); XCTAssertEqual(said.applied, after.keys.sorted { $0.utf8.lexicographicallyPrecedes($1.utf8) })
        XCTAssertEqual(RunProject.differences(try RunProject.files(in: copy), try project.files()), "")
    }

    func testSettingsForLineEndings() async throws {
        let crlf = lines([:], "\r\n"), rules = "*.c ident\n*.win text eol=crlf\n"
        let (project, task, copy) = try await start(["a.txt": Data(crlf.utf8), "b.txt": Data(crlf.utf8), "lf.txt": Data(lines().utf8), "a.c": Data("/* $Id$ */\none\ntwo\n".utf8), "a.win": Data(crlf.utf8), ".gitattributes": Data(rules.utf8)],
                                                    settings: [("core.autocrlf", "true")])
        try work(in: copy, ["a.txt": Data(lines([5: "five\r\nand more"], "\r\n").utf8), "b.txt": Data(lines([5: "five\r\nand more"], "\r\n").utf8), "lf.txt": Data(lines([5: "five"]).utf8), "a.c": Data("/* $Id$ */\none\nTWO\n".utf8),
                             "a.win": Data(lines([5: "five"], "\r\n").utf8), "new.sh": Data("#!/bin/sh\necho hi\n".utf8), "new.txt": Data("a\r\nb\r\n".utf8)])
        // One file changed in the project since, at another place.
        try project.write("b.txt", "mine\r\n" + crlf)
        let said = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(said.refused, [])
        var wanted = try RunProject.files(in: copy)
        wanted["b.txt"] = Data(("mine\r\n" + lines([5: "five\r\nand more"], "\r\n")).utf8); wanted[".gitattributes"] = Data(rules.utf8)
        XCTAssertEqual(RunProject.differences(wanted, try project.files()), "", "each file keeps the line endings of the folder")
    }

    /// Changes between the user's own, read from a diff that their settings would write another way.
    func testSettingsForDiffsChangeNothing() async throws {
        let settings: [[(String, String)]] = [
            [("diff.noprefix", "true"), ("diff.suppressBlankEmpty", "true"), ("diff.context", "0"), ("diff.relative", "true"), ("status.showUntrackedFiles", "no")],
            [("diff.mnemonicPrefix", "true"), ("diff.srcPrefix", "old/x/"), ("diff.dstPrefix", "new/x/"), ("diff.algorithm", "histogram"), ("color.ui", "always"), ("diff.wordRegex", "."), ("diff.renames", "copies"), ("diff.interHunkContext", "9"),
             ("core.quotepath", "true"), ("core.whitespace", "blank-at-eol,cr-at-eol"), ("apply.whitespace", "fix"), ("apply.ignoreWhitespace", "change")]]
        for chosen in settings {
            let blank = lines([4: "", 6: "", 33: "", 34: " "]), (project, task, copy) = try await start(["src/é.txt": Data(blank.utf8), "src/gone.txt": Data("gone\n".utf8)], settings: chosen)
            try work(in: copy, ["src/é.txt": Data(lines([4: "", 5: "five", 6: "", 33: "", 34: " ", 35: "thirty-five  "]).utf8), "src/gone.txt": nil, "src/new.txt": Data("new \n".utf8)])
            try project.write("src/é.txt", "mine\n" + blank.replacingOccurrences(of: "line 20\n", with: "twenty, mine\n"))
            let said = try await BackgroundTasks.apply(task, home: project.home)
            XCTAssertEqual(said.refused, []); XCTAssertEqual(said.applied, ["src/gone.txt", "src/new.txt", "src/é.txt"])
            assertSame(project.read("src/é.txt"), "mine\n" + lines([4: "", 5: "five", 6: "", 20: "twenty, mine", 33: "", 34: " ", 35: "thirty-five  "]), "\(chosen[0].0)")
            XCTAssertEqual(try project.files().keys.sorted(), ["src/new.txt", "src/é.txt"]); XCTAssertEqual(project.read("src/new.txt"), "new \n")
        }
    }

    /// What the project's file is by then, and what becomes of it.
    func testAFileThatChangedInTheProjectMeanwhile() async throws {
        let blocks = String(repeating: "begin\n  x\nend\n", count: 12), changed = (0..<12).map { (index: Int) -> String in index == 3 || index == 8 ? "begin\n  y\nend\n" : "begin\n  x\nend\n" }.joined()
        let two = lines([5: "five", 35: "thirty-five"])
        var before: [String: Data] = [:], after: [String: Data?] = [:], meanwhile: [String: Data?] = [:], wanted: [String: Data?] = [:], refused: Set<String> = []
        func file(_ name: String, _ was: String?, run: String?, mine: String?, _ result: String?, fits: Bool) {
            func data(_ text: String?) -> Data? { text.map { Data($0.utf8) } }
            before[name] = data(was); after[name] = .some(data(run)); meanwhile[name] = .some(data(mine)); wanted[name] = .some(data(result))
            if !fits { refused.insert(name) }
        }
        file("already there.txt", lines(), run: two, mine: two, two, fits: true)
        file("another place.txt", lines(), run: two, mine: "mine\n" + lines([20: "mine"]), "mine\n" + lines([5: "five", 20: "mine", 35: "thirty-five"]), fits: true)
        file("blocks moved.txt", blocks, run: changed, mine: "begin\n  x\nend\n" + blocks, "begin\n  x\nend\n" + blocks, fits: false)
        file("deleted and changed.txt", lines(), run: nil, mine: lines() + "mine\n", lines() + "mine\n", fits: false)
        file("deleted twice.txt", lines(), run: nil, mine: nil, nil, fits: true)
        file("gone.txt", lines(), run: two, mine: nil, nil, fits: false)
        file("new and mine.txt", nil, run: "by the run\n", mine: "mine\n", "mine\n", fits: false)
        file("new and the same.txt", nil, run: "by the run\n", mine: "by the run\n", "by the run\n", fits: true)
        file("other line endings.txt", lines(), run: two, mine: lines([20: "mine"], "\r\n"), lines([5: "five", 20: "mine", 35: "thirty-five"], "\r\n"), fits: true)
        file("the same place.txt", lines(), run: two, mine: lines([35: "mine"]), lines([35: "mine"]), fits: false)
        let (project, task, copy) = try await start(before)
        try work(in: copy, after)
        for (name, data) in meanwhile { if let data { try project.write(name, data) } else { try FileManager.default.removeItem(at: project.at(name)) } }
        // What is staged stays staged.
        try project.git("add", "another place.txt")
        let index = try project.git("ls-files", "-s"), said = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(said.refused, refused.sorted().map { $0 + " changed in the project since, so its changes do not fit and nothing was changed." })
        XCTAssertEqual(said.applied, after.keys.filter { !refused.contains($0) }.sorted())
        for (name, data) in wanted {
            if let data { assertSame(project.read(name), String(decoding: data, as: UTF8.self), name) } else { XCTAssertNil(project.read(name), name) }
        }
        XCTAssertEqual(try project.git("ls-files", "-s"), index)
        // A second time changes nothing.
        let files = try project.files(), again = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(again.applied, said.applied.filter { $0 != "another place.txt" && $0 != "other line endings.txt" }); XCTAssertEqual(RunProject.differences(files, try project.files()), "")
    }

    /// What the repository holds of such a file is not what the folder holds, so nobody can say that it changed.
    func testAFileThatGoesThroughAFilter() async throws {
        let (project, task, copy) = try await start([".gitattributes": Data("*.enc filter=turn\n".utf8), "a.enc": Data("one\ntwo\n".utf8), "b.enc": Data("one\n".utf8), "c.txt": Data("one\n".utf8)],
                                                    settings: [("filter.turn.clean", "tr a-z n-za-m"), ("filter.turn.smudge", "tr a-z n-za-m")])
        try work(in: copy, ["a.enc": Data("changed\n".utf8), "b.enc": nil, "c.txt": Data("two\n".utf8)])
        let said = try await BackgroundTasks.apply(task, home: project.home), why = " goes through a Git filter, so its changes do not fit and nothing was changed."
        XCTAssertEqual(said.applied, ["c.txt"]); XCTAssertEqual(said.refused, ["a.enc" + why, "b.enc" + why])
        XCTAssertEqual(project.read("a.enc"), "one\ntwo\n"); XCTAssertEqual(project.read("b.enc"), "one\n")
    }

    func testLinks() async throws {
        let (project, task, copy) = try await start(["a.txt": Data("a\n".utf8), "b.txt": Data("b\n".utf8), "becomes a link": Data("a file\n".utf8), "links/keep": Data("keep\n".utf8)])
        func link(_ folder: URL, _ name: String, _ target: String?) throws {
            let place = folder.appendingPathComponent(name)
            try? FileManager.default.removeItem(at: place)
            if let target { try FileManager.default.createSymbolicLink(atPath: place.path, withDestinationPath: target) }
        }
        func targets(_ folder: URL) -> [String?] { ["becomes a link", "links/new", "links/changed", "links/gone", "links/mine"].map { try? FileManager.default.destinationOfSymbolicLink(atPath: folder.appendingPathComponent($0).path) } }
        // A second run starts from links that are there.
        try link(copy, "becomes a link", "a.txt"); try link(copy, "links/new", "../a.txt")
        for name in ["changed", "gone", "mine"] { try link(copy, "links/" + name, "../a.txt") }
        let said = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(said.refused, []); XCTAssertEqual(targets(project.root), ["a.txt", "../a.txt", "../a.txt", "../a.txt", "../a.txt"])
        let workspace = try Workspace(path: project.root.path)
        let next = try await BackgroundTasks.create(workspace: workspace, prompt: "Change the links", endpoint: ModelEndpoint(url: "http://127.0.0.1:1/", model: "scripted"), permission: .workspaceEdits, isolation: .worktree, home: project.home)
        BackgroundTasks.write(TaskStatus(state: "Done", detail: "", pid: 0, started: Date()), BackgroundTasks.folder(next.id, project.home).appendingPathComponent("status.json"))
        let second = URL(fileURLWithPath: try XCTUnwrap(next.runIn))
        try link(second, "links/changed", "../b.txt"); try link(second, "links/gone", nil); try link(second, "links/mine", "../b.txt")
        try link(project.root, "links/mine", "keep")
        for _ in 1...2 {
            let said = try await BackgroundTasks.apply(next, home: project.home)
            XCTAssertEqual(said.applied, ["links/changed", "links/gone"]); XCTAssertEqual(said.refused, ["links/mine changed in the project since, so its changes do not fit and nothing was changed."])
            XCTAssertEqual(targets(project.root), ["a.txt", "../a.txt", "../b.txt", nil, "keep"], "and a second time changes nothing")
        }
    }

    func testScriptsStayExecutable() async throws {
        let names = ["changed.sh", "made executable.sh", "both.sh", "no longer.sh", "elsewhere.sh"]
        let project = try RunProject(); made.append(project)
        func set(_ mode: Int, _ url: URL) throws { try FileManager.default.setAttributes([.posixPermissions: mode], ofItemAtPath: url.path) }
        for name in names { try project.write(name, lines()) }
        for name in ["changed.sh", "no longer.sh", "elsewhere.sh"] { try set(0o755, project.at(name)) }
        try project.commit("start")
        let workspace = try Workspace(path: project.root.path)
        _ = try await Experiments.command("new try", workspace: workspace, home: project.home)
        let copy = URL(fileURLWithPath: try XCTUnwrap(Experiments.list(workspace, home: project.home).first).path)
        for name in ["changed.sh", "both.sh", "elsewhere.sh"] { try Data(lines([5: "five"]).utf8).write(to: copy.appendingPathComponent(name)) }
        try Data("new\n".utf8).write(to: copy.appendingPathComponent("new.sh"))
        for name in ["made executable.sh", "both.sh", "new.sh"] { try set(0o755, copy.appendingPathComponent(name)) }
        try set(0o644, copy.appendingPathComponent("no longer.sh"))
        try project.write("elsewhere.sh", "mine\n" + lines()); try set(0o700, project.at("changed.sh"))
        for name in names + ["new.sh"] { _ = try await Experiments.command("apply try \(name) all", workspace: workspace, home: project.home) }
        XCTAssertEqual((names + ["new.sh"]).map { mode(project.at($0)) & 0o100 != 0 }, [true, true, true, false, true, true])
        XCTAssertEqual(mode(project.at("changed.sh")), 0o700, "what the run did not change stays the user's"); assertSame(project.read("both.sh"), lines([5: "five"]), "both")
        assertSame(project.read("elsewhere.sh"), "mine\n" + lines([5: "five"]), "elsewhere")
    }

    /// A file that can't be written says why, and the user's file or folder stays.
    func testWhatIsInTheWay() async throws {
        let (project, task, copy) = try await start(["a.txt": Data("a\n".utf8), "out/in.txt": Data("in\n".utf8)])
        try work(in: copy, ["made": Data("a file\n".utf8), "deep/er/new.txt": Data("new\n".utf8), "empty": Data("a file\n".utf8), "out/in.txt": Data("changed\n".utf8), "out/new.txt": Data("new\n".utf8)])
        try project.write("made/mine.txt", "mine\n"); try project.write("deep", "a file of mine\n")
        try FileManager.default.createDirectory(at: project.at("empty"), withIntermediateDirectories: true)
        let elsewhere = project.base.appendingPathComponent("elsewhere")
        try FileManager.default.moveItem(at: project.at("out"), to: elsewhere)
        try FileManager.default.createSymbolicLink(at: project.at("out"), withDestinationURL: elsewhere)
        let said = try await BackgroundTasks.apply(task, home: project.home)
        XCTAssertEqual(said.applied, ["empty"]); XCTAssertEqual(said.refused.count, 4)
        for (words, start) in zip(said.refused, ["deep/er/new.txt could not be written: ", "made · a folder with other files is in its place, so nothing was changed.", "out/in.txt could not be written: ", "out/new.txt could not be written: "]) {
            XCTAssertTrue(words.hasPrefix(start), words)
        }
        XCTAssertEqual(project.read("empty"), "a file\n", "an empty folder makes way")
        XCTAssertEqual(project.read("deep"), "a file of mine\n"); XCTAssertEqual(project.read("made/mine.txt"), "mine\n")
        XCTAssertEqual(try RunProject.files(in: elsewhere), ["in.txt": Data("in\n".utf8)], "nothing is written through a link that leads out of the project")
    }

    func testTheNumbersOfALineEndingInCrLf() async throws {
        let (_, task, copy) = try await start(["crlf.txt": Data(lines([:], "\r\n").utf8), "lf.txt": Data(lines().utf8), "gone.txt": Data("a\r\nb\r\n".utf8), "data.bin": Data([0, 1])])
        for (name, end) in [("crlf.txt", "\r\n"), ("lf.txt", "\n")] { try work(in: copy, [name: Data(lines([5: "five" + end + "and more", 35: "thirty-five"], end).utf8)]) }
        try work(in: copy, ["gone.txt": nil, "new.txt": Data("a\r\nb\r\nc\r\n".utf8), "data.bin": Data([0, 2])])
        let files = try await BackgroundTasks.changes(task)
        XCTAssertEqual(files.map { "\($0.path) +\($0.added) -\($0.removed) \($0.hunks)" }, ["crlf.txt +3 -2 2", "data.bin +0 -0 1", "gone.txt +0 -2 1", "lf.txt +3 -2 2", "new.txt +3 -0 1"])
    }

    /// Twelve equal blocks of three lines, one of them changed, and three lines more at the top: a change that is looked for
    /// where it is in the new file finds the wrong block.
    private func equal(more: Bool = false, changed: Int? = nil) -> String {
        "top\n" + (more ? "more 1\nmore 2\nmore 3\n" : "") + (0..<12).map { $0 == changed ? "begin\n  y\nend\n" : "begin\n  x\nend\n" }.joined()
    }

    /// One change of an experiment at a time.
    func testOneHunkGoesWhereItWasMade() async throws {
        let project = try RunProject(), blocks = equal(); made.append(project)
        for name in ["a.txt", "b.txt"] { try project.write(name, blocks) }
        try project.write("crlf.txt", lines([:], "\r\n")); try project.commit("start")
        let workspace = try Workspace(path: project.root.path)
        _ = try await Experiments.command("new try", workspace: workspace, home: project.home)
        let experiment = try XCTUnwrap(Experiments.list(workspace, home: project.home).first), copy = URL(fileURLWithPath: experiment.path)
        for name in ["a.txt", "b.txt"] { try Data(equal(more: true, changed: 8).utf8).write(to: copy.appendingPathComponent(name)) }
        try Data(lines([5: "five\r\nand more", 35: "thirty-five"], "\r\n").utf8).write(to: copy.appendingPathComponent("crlf.txt"))
        func hunks(_ path: String) async throws -> [ExperimentHunk] { try await Experiments.hunks(experiment, path: path) }
        // The file is as the experiment found it, so its second change goes where it was made, among equal lines.
        let second = try await hunks("a.txt")
        XCTAssertEqual(second.count, 2)
        try await Experiments.apply(experiment, path: "a.txt", hunk: second[1].id)
        assertSame(project.read("a.txt"), equal(changed: 8), "block 8")
        // Here the lines have moved, and it could be another block.
        let mine = String(repeating: "mine\n", count: 6) + blocks
        try project.write("b.txt", mine)
        let other = try await hunks("b.txt")
        do { try await Experiments.apply(experiment, path: "b.txt", hunk: other[1].id); XCTFail("one of several equal places") }
        catch { XCTAssertEqual("\(error)", "The hunk does not fit the project as it is now, so nothing was changed.") }
        assertSame(project.read("b.txt"), mine, "nothing was changed")
        // One after the other, in any order.
        for index in [1, 0] {
            let all = try await hunks("crlf.txt")
            try await Experiments.apply(experiment, path: "crlf.txt", hunk: all[index].id)
        }
        assertSame(project.read("crlf.txt"), lines([5: "five\r\nand more", 35: "thirty-five"], "\r\n"), "both changes, one at a time")
    }

    // MARK: a draft pull request

    func testADraftHoldsEveryFileAsItIs() async throws {
        let project = try RunProject(), (before, after) = manyFiles(); made.append(project)
        for (key, value) in [("diff.noprefix", "true"), ("diff.suppressBlankEmpty", "true"), ("apply.whitespace", "fix"), ("apply.ignoreWhitespace", "change"), ("diff.mnemonicPrefix", "true")] { try project.git("config", key, value) }
        for (name, data) in before { try project.write(name, data) }
        try project.commit("start"); try work(in: project.root, after)
        try project.write("run.sh", "#!/bin/sh\n"); try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: project.at("run.sh").path)
        let workspace = try Workspace(path: project.root.path), review = try await Delivery.review(workspace, base: "main")
        let draft = try await Delivery.draft(workspace, base: "main", pinned: review.revision, title: "Everything", selected: Set(review.patches.map(\.hunk.id)), home: project.home)
        try project.git("add", "-A"); let wanted = try project.git("write-tree")
        XCTAssertEqual(try project.git("diff-tree", "-r", "--name-status", draft.commit, wanted), "", "the commit holds what the folder does")
    }

    func testAChosenChangeOfADraftGoesWhereItWasMade() async throws {
        let project = try RunProject(); made.append(project)
        try project.write("a.txt", equal()); try project.commit("start"); try project.write("a.txt", equal(more: true, changed: 6))
        let workspace = try Workspace(path: project.root.path), review = try await Delivery.review(workspace, base: "main")
        XCTAssertEqual(review.patches.count, 2)
        let draft = try await Delivery.draft(workspace, base: "main", pinned: review.revision, title: "The second change", selected: [review.patches[1].hunk.id], home: project.home)
        assertSame(try project.git("show", draft.commit + ":a.txt") + "\n", equal(changed: 6), "the first change is left out, and the second stays at its place")
    }
}
