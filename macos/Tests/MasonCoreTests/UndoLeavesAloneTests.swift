import XCTest
@testable import MasonCore

/// Undo, Redo and Rewind never touch a file the run did not make or change, however little a snapshot knew about it
/// (docs/design/review-fixes.md §2).
final class UndoLeavesAloneTests: XCTestCase {
    var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }
    func project(git: Bool = true) throws -> RunProject { let new = try RunProject(git: git); made.append(new); return new }

    /// A project whose second commit hides files that are the user's own.
    func hidden() throws -> RunProject {
        let project = try project()
        try project.write("app.cs", "one\n"); try project.commit("first")
        try project.write(".gitignore", "local.db\nuploads/\n*.log\n"); try project.write("app.cs", "two\n"); try project.commit("second")
        try project.write("local.db", "my data"); try project.write("uploads/photo.jpg", "a photo"); try project.write("uploads/deep/other.jpg", "another"); try project.write("notes.log", "a log")
        return project
    }

    // MARK: what the ignore rules hide

    func testAnOlderCommitWithAShorterIgnoreList() async throws {
        try await hidden().round("an older commit", changes: [".gitignore", "app.cs"], [shell("git checkout -q HEAD~1")])
    }

    func testARewrittenIgnoreList() async throws {
        try await hidden().round("a rewritten .gitignore", changes: [".gitignore"], [shell("echo '# nothing' > .gitignore"), shell("ls")])
        // The same when an edit tool rewrites it and commands follow.
        try await hidden().round("an edited .gitignore", changes: [".gitignore", "made.txt"], [
            call("edit_file", ["path": ".gitignore", "old_text": "local.db\nuploads/\n", "new_text": ""]), shell("echo made > made.txt"), shell("ls")])
    }

    func testALongerIgnoreList() async throws {
        let project = try project()
        try project.write("app.cs", "one\n"); try project.commit("first"); try project.write("local.db", "my data"); try project.write("out/a.txt", "a")
        try await project.round("a longer ignore list", changes: [".gitignore"], [shell("printf 'local.db\\nout/\\n' > .gitignore")])
        XCTAssertEqual(project.read("local.db"), "my data"); XCTAssertEqual(project.read("out/a.txt"), "a")
    }

    func testWithoutGit() async throws {
        let project = try project(git: false)
        try project.write("app.cs", "one\n"); try project.write(".gitignore", "local.db\nuploads/\n"); try project.write("local.db", "my data"); try project.write("uploads/photo.jpg", "a photo")
        try await project.round("without Git", changes: [".gitignore", "new.txt"], [shell("echo '#' > .gitignore; echo new > new.txt")])
    }

    func testUndoFileAndTheChangesListKnowItToo() async throws {
        let project = try hidden()
        await project.run("Go back one commit", [shell("git checkout -q HEAD~1; echo made > made.txt")])
        XCTAssertEqual(Keeping.files(project.session, workspace: try Workspace(path: project.root.path)).map(\.path), [".gitignore", "app.cs", "made.txt"])
        XCTAssertThrowsError(try Keeping.undo(&project.session, path: "local.db", store: project.store))
        XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).done, [".gitignore", "app.cs", "made.txt"])
        XCTAssertEqual(project.read("local.db"), "my data"); XCTAssertEqual(project.read("uploads/photo.jpg"), "a photo"); XCTAssertNil(project.read("made.txt"))
    }

    // MARK: what Git keeps

    func testAnIgnoreRuleHasNoSayOverWhatGitKeeps() async throws {
        for rules in [".gitignore", ".masonignore"] {
            let project = try project()
            try project.write("dist/bundle.js", "one\n"); try project.write("dist/other.js", "other\n"); try project.write("dist/.env", "KEY=1\n"); try project.write(rules, "dist/\n")
            try project.git("add", "--force", "."); try project.git("commit", "-q", "-m", "first")
            try project.write("dist/mine.js", "mine\n")
            try await project.round("kept files, " + rules, changes: ["dist/bundle.js", "dist/other.js"], [shell("echo two > dist/bundle.js"), shell("rm dist/other.js")])

            project.session.commitAfterRun = true
            // What an ignore rule hides and Git does not keep is still not known, and a secret is never read.
            await project.run("Build it", [shell("echo three > dist/bundle.js; echo x > dist/made.js; echo changed > dist/mine.js; echo KEY=2 > dist/.env")])
            XCTAssertEqual(project.listed, ["dist/bundle.js"], rules); XCTAssertEqual(project.session.detail, "Committed 1 file.", rules)
            XCTAssertEqual(try project.git("show", "--name-only", "--format=", "HEAD"), "dist/bundle.js", rules)
            _ = try Agent.undoLatest(&project.session, store: project.store)
            XCTAssertEqual(project.read("dist/bundle.js"), "one\n"); XCTAssertEqual(project.read("dist/mine.js"), "changed\n"); XCTAssertEqual(project.read("dist/made.js"), "x\n")
        }
    }

    // MARK: what a run hides

    /// A project whose dist folder no rule hides yet.
    private func published(git: Bool = true) throws -> RunProject {
        let project = try project(git: git)
        try project.write(".gitignore", "local.db\n"); try project.write("local.db", "my data")
        for name in ["changed", "deleted", "untouched"] { try project.write("dist/js/\(name).js", name + "\n") }
        if git { try project.commit("first") }
        return project
    }
    private let all = [".gitignore", "dist/js/changed.js", "dist/js/deleted.js", "dist/js/untouched.js"]

    func testAFolderIsRemovedAndIgnored() async throws {
        let hide = call("edit_file", ["path": ".gitignore", "old_text": "local.db\n", "new_text": "local.db\ndist/\n"])
        let patch = call("apply_patch", ["input": "*** Begin Patch\n*** Update File: .gitignore\n local.db\n+dist/\n*** End Patch"])
        let ways: [(name: String, steps: [ModelReply])] = [
            ("in one command", [shell("rm -r dist; echo dist/ >> .gitignore")]), ("ignored first", [shell("echo dist/ >> .gitignore"), shell("git rm -rq dist")]),
            ("ignored by an edit", [hide, shell("rm -rf dist"), shell("ls")]), ("ignored by a patch", [patch, shell("git rm -rq --cached dist"), shell("rm -rf dist")]),
            ("made anew, empty", [hide, shell("rm -rf dist && mkdir dist")])]
        for way in ways { try await published().round(way.name, changes: all, way.steps) }
    }

    func testFilesInAFolderTheRunHides() async throws {
        for git in [true, false] {
            let changes = [".gitignore", "dist/js/changed.js", "dist/js/deleted.js"], work = "rm dist/js/deleted.js; echo other > dist/js/changed.js"
            try await published(git: git).round("in one command", changes: changes, [shell("echo dist/ >> .gitignore; " + work)])
            try await published(git: git).round("one after the other", changes: changes, [shell("echo dist/ >> .gitignore"), shell("rm dist/js/deleted.js"), shell("echo other > dist/js/changed.js")])
            try await published(git: git).round("a file taken out of it", changes: [".gitignore", "dist/js/untouched.js", "main.js"], [shell("echo dist/ >> .gitignore; mv dist/js/untouched.js main.js")])
            try await published(git: git).round("a file in its folder's place", changes: all + ["dist/js"], [shell("echo dist/ >> .gitignore; rm -r dist/js; echo x > dist/js"), shell("ls dist")])
        }
    }

    func testWhatTheRunMadeInAFolderItHidesStays() async throws {
        let project = try published()
        await project.run("Build it", [shell("echo dist/ >> .gitignore; echo new > dist/js/made.js")])
        XCTAssertEqual(project.listed, [".gitignore"])
        _ = try Agent.undoLatest(&project.session, store: project.store)
        XCTAssertEqual(project.read("dist/js/made.js"), "new\n"); XCTAssertEqual(project.read(".gitignore"), "local.db\n")
    }

    func testAHelperKnowsWhatTheRunKnew() async throws {
        let project = try published(), before = try project.files()
        let ask = ModelReply(toolCalls: [ToolCall(id: "h", name: "delegate_task", arguments: #"{"task":"Remove the folder.","files":["dist/js/deleted.js"]}"#)])
        await project.go("Let the helper do it", [shell("echo dist/ >> .gitignore"), ask, shell("rm dist/js/deleted.js"), ModelReply(text: "Removed it."), shell("echo other > dist/js/changed.js")])
        XCTAssertEqual(project.listed, [".gitignore", "dist/js/changed.js", "dist/js/deleted.js"])
        _ = try Agent.undoLatest(&project.session, store: project.store)
        XCTAssertEqual(RunProject.differences(before, try project.files()), "")
    }

    // MARK: what Mason can't read any more

    func testAFolderBehindALinkKeepsItsFiles() async throws {
        let project = try published(git: false), files = ["changed", "deleted", "untouched"]
        try await Task.sleep(nanoseconds: 60_000_000)
        await project.run("Move the folder", [shell("mv dist public; ln -s public dist; echo other > public/js/changed.js")])
        // Nobody can say whether dist still holds the files, so these may be the only copies.
        XCTAssertEqual(project.listed, files.map { "public/js/\($0).js" })
        let undone = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        let stay: [NotPutBack] = files.map { NotPutBack(path: "public/js/\($0).js", why: "it may be yours, so it stays") }
        let unknown: [NotPutBack] = files.map { NotPutBack(path: "dist/js/\($0).js", why: "Mason could not read it any more") }
        XCTAssertEqual(undone.restored, []); XCTAssertEqual(undone.left, stay + unknown)
        XCTAssertEqual(project.read("dist/js/untouched.js"), "untouched\n"); XCTAssertEqual(project.read("public/js/changed.js"), "other\n")
    }

    func testAFolderThatCantBeRead() async throws {
        guard getuid() != 0 else { throw XCTSkip("This user may read every folder.") }
        let project = try published(git: false), folder = project.at("dist").path
        addTeardownBlock { _ = chmod(folder, 0o755) }
        await project.run("Close it", [shell("rm dist/js/deleted.js; chmod 000 dist; echo x > new.txt")])
        XCTAssertEqual(project.listed, ["new.txt"])
        XCTAssertEqual(chmod(folder, 0o755), 0)
        // What is as it was is not named.
        let undone = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        XCTAssertEqual(undone.restored, ["new.txt"]); XCTAssertEqual(undone.left, [NotPutBack(path: "dist/js/deleted.js", why: "Mason could not read it any more")])
    }

    // MARK: what the limits leave out

    func testAFileThatWasTooLargeToKeepIsNotNewWhenItShrinks() async throws {
        let project = try project(git: false)
        try project.write("a.txt", "a\n")
        try project.write("video.bin", Data(count: Snapshot.maxFileBytes + 1))
        await project.run("Shrink it", [shell("echo small > video.bin")])
        XCTAssertEqual(project.listed, [])
        _ = try Agent.undoLatest(&project.session, store: project.store)
        XCTAssertEqual(project.read("video.bin"), "small\n")
    }

    func testAFileThatGrowsTooLargeStaysAndIsNamed() async throws {
        let project = try project(git: false), grow = shell("head -c \(Snapshot.maxFileBytes + 1) /dev/zero > grows.bin")
        let named = "Could not be put back: grows.bin (Mason could not read it any more)."
        try project.write("grows.bin", "small\n"); try project.write("a.txt", "a\n")
        await project.run("Change another file", [shell("echo b > a.txt")])
        await project.run("Grow it", [grow])
        XCTAssertEqual(project.listed, [], "a file that is still there is not listed as deleted")
        let saved = project.session
        // The request has nothing else to put back, and the one before it is not undone in its place.
        let undone = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        XCTAssertEqual(undone.restored, []); XCTAssertEqual(NotPutBack.words(undone.left), named)
        XCTAssertEqual(project.read("a.txt"), "b\n"); XCTAssertEqual(try project.files()["grows.bin"]?.count, Snapshot.maxFileBytes + 1)
        XCTAssertNil(try Agent.undoLatest(&project.session, store: project.store, redo: true))
        XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store)?.restored, ["a.txt"])
        // Undo all and Rewind name it too.
        try project.write("a.txt", "b\n"); project.session = saved
        XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, "Put back 1 file. " + named)
        try project.write("a.txt", "b\n"); project.session = saved
        XCTAssertEqual(Rewind.summary(try Rewind.apply(&project.session, turn: 0, choice: .files, store: project.store), choice: .files), "Put back 1 file. " + named)
        // Once it is as it was, there is nothing to say, and Undo goes to the request before.
        try project.write("a.txt", "b\n"); try project.write("grows.bin", "small\n"); project.session = saved
        let quiet = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        XCTAssertEqual(quiet.restored, ["a.txt"]); XCTAssertEqual(quiet.left, [])
    }

    func testAFileThatWasTooLargeForAWhileGoesBack() async throws {
        let grow = shell("head -c \(Snapshot.maxFileBytes + 1) /dev/zero > data.db")
        for (name, last) in [("then removed", "rm data.db"), ("then made anew", "rm data.db; echo new > data.db")] {
            let project = try project(git: false)
            try project.write("data.db", "my data\n")
            try await project.round(name, changes: ["data.db"], [grow, shell("ls"), shell(last)])
        }
    }

    func testPastTheFileLimitOnlyAFileMadeSinceIsNew() async throws {
        let project = try project(git: false)
        for number in 0..<Snapshot.maxFiles + 20 { try project.write(String(format: "many/%05d.txt", number), "x") }
        try await Task.sleep(nanoseconds: 60_000_000)
        // What goes makes room in the list for files that were there all along.
        try await project.round("past the limit", changes: (0..<10).map { String(format: "many/%05d.txt", $0) } + ["many/00000-new.txt"],
                                [shell("rm many/0000?.txt; echo new > many/00000-new.txt")])
    }

    func testWhatNewFilesPushPastTheLimit() async throws {
        let project = try project(git: false)
        for number in 0..<Snapshot.maxFiles { try project.write(String(format: "many/%05d.txt", number), "x") }
        // The project's own folder is read first, so these take the places of the last ones in the list.
        try await project.round("pushed past the limit", changes: (0..<8).map { "new\($0).txt" } + ["many/04997.txt", "many/04998.txt", "many/04999.txt"],
                                [shell("for n in 0 1 2 3 4 5 6 7; do echo $n > new$n.txt; done; echo other > many/04999.txt; rm many/04998.txt"), shell("rm many/04997.txt")])
    }

    // MARK: what can't be read, and links

    func testALinkOrAnUnreadableFolderIsNotNewLater() async throws {
        let project = try project(git: false)
        let outside = project.base.appendingPathComponent("outside")
        try FileManager.default.createDirectory(at: outside, withIntermediateDirectories: true)
        try Data("shared".utf8).write(to: outside.appendingPathComponent("file.txt"))
        try FileManager.default.createSymbolicLink(at: project.at("linked"), withDestinationURL: outside)
        try FileManager.default.createSymbolicLink(at: project.at("link.txt"), withDestinationURL: outside.appendingPathComponent("file.txt"))
        await project.run("Replace the links", [shell("cp -RL linked real && rm linked && mv real linked && cp link.txt copy.txt && rm link.txt && mv copy.txt link.txt")])
        XCTAssertEqual(project.listed, [])
        _ = try Agent.undoLatest(&project.session, store: project.store)
        XCTAssertEqual(project.read("linked/file.txt"), "shared"); XCTAssertEqual(project.read("link.txt"), "shared")
    }

    // MARK: helpers, background runs and forks

    func testAHelpersCommandLeavesThemAloneToo() async throws {
        let project = try hidden()
        let before = try project.files()
        let ask = ModelReply(toolCalls: [ToolCall(id: "h", name: "delegate_task", arguments: #"{"task":"Go back one commit.","files":["app.cs"]}"#)])
        let model = ScriptedModel([ask, shell("git checkout -q HEAD~1"), ModelReply(text: "Went back."), ModelReply(text: "Done with it.")])
        await Agent(store: project.store, model: model, approve: { _ in true }, emit: { _ in }).run(&project.session, request: "Let the helper do it")
        XCTAssertEqual(project.listed, [".gitignore", "app.cs"])
        _ = try Agent.undoLatest(&project.session, store: project.store)
        XCTAssertEqual(RunProject.differences(before, try project.files()), "")
    }

    // MARK: several files, one of which can't go back

    func testAFileThatCantGoBackIsNamedAndTheOthersStillDo() async throws {
        let project = try project(git: false)
        try project.write("a.txt", "a\n"); try project.write("b.txt", "b\n"); try project.write("c.txt", "c\n")
        await project.run("Remove them", [shell("rm a.txt b.txt c.txt; echo new > d.txt")])
        // A folder with something in it stands where b.txt was.
        try project.write("b.txt/mine.txt", "mine")
        let undone = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        XCTAssertEqual(undone.restored, ["a.txt", "c.txt", "d.txt"]); XCTAssertEqual(undone.skipped, [])
        XCTAssertEqual(NotPutBack.words(undone.left), "Could not be put back: b.txt (a folder is in its place).")
        XCTAssertEqual(project.read("a.txt"), "a\n"); XCTAssertEqual(project.read("c.txt"), "c\n"); XCTAssertNil(project.read("d.txt"))
        XCTAssertEqual(project.read("b.txt/mine.txt"), "mine")
        XCTAssertTrue(project.session.turns[0].undone)
    }

    func testAFileAndAFolderThatTradedPlaces() async throws {
        let project = try project(git: false)
        try project.write("x", "a file\n"); try project.write("y/one/two.txt", "deep\n")
        try await project.round("a file and a folder trade places", changes: ["x", "x/inner/new.txt", "y", "y/one/two.txt"], [shell("rm x && mkdir -p x/inner && echo n > x/inner/new.txt && rm -r y && echo now > y")])
    }

    // MARK: files from elsewhere, and parts no snapshot reached

    func testAFileFromElsewhereStaysAndIsNamed() async throws {
        let project = try hidden()
        try Data("from outside".utf8).write(to: project.base.appendingPathComponent("outside.txt"))
        try await Task.sleep(nanoseconds: 60_000_000)
        await project.run("Move them", [shell("mv local.db data.db; mv ../outside.txt in.txt; mv app.cs main.cs; echo new > new.txt")])
        XCTAssertEqual(project.listed, ["app.cs", "data.db", "in.txt", "main.cs", "new.txt"])
        let undone = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        XCTAssertEqual(undone.left, [NotPutBack(path: "data.db", why: "it may be yours, so it stays"), NotPutBack(path: "in.txt", why: "it may be yours, so it stays")])
        XCTAssertEqual(NotPutBack.words(undone.left), "Could not be put back: data.db (it may be yours, so it stays), in.txt (it may be yours, so it stays).")
        XCTAssertEqual(project.read("data.db"), "my data"); XCTAssertEqual(project.read("in.txt"), "from outside")
        // A file under a new name, whose text Mason has, and one the command made go; the first name is back.
        XCTAssertNil(project.read("main.cs")); XCTAssertNil(project.read("new.txt")); XCTAssertEqual(project.read("app.cs"), "two\n")
        let after = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store, redo: true))
        XCTAssertEqual(after.skipped, []); XCTAssertEqual(after.left, [])
        XCTAssertEqual(project.read("data.db"), "my data"); XCTAssertEqual(project.read("main.cs"), "two\n"); XCTAssertNil(project.read("app.cs"))
        let rewound = try Rewind.apply(&project.session, turn: 0, choice: .files, store: project.store)
        XCTAssertEqual(Rewind.summary(rewound, choice: .files), "Put back 3 files. Could not be put back: data.db (it may be yours, so it stays), in.txt (it may be yours, so it stays).")
        XCTAssertEqual(project.read("data.db"), "my data"); XCTAssertEqual(project.read("in.txt"), "from outside")
    }

    func testAPartOfTheProjectTheSnapshotNeverReached() async throws {
        let project = try project(git: false)
        // Folders are read from the last name to the first, so this one fills the list.
        for number in 0..<Snapshot.maxFiles + 5 { try project.write(String(format: "zz/%05d.txt", number), "x") }
        try project.write("aa/old.txt", "old\n"); try project.write("aa/edited.txt", "mine\n")
        try await Task.sleep(nanoseconds: 60_000_000)
        await project.run("Work there", [shell("rm zz/0000*.txt; echo new > aa/new.txt; sed -i.bak s/mine/theirs/ aa/edited.txt; rm aa/edited.txt.bak")])
        XCTAssertFalse(project.listed.contains("aa/old.txt")); XCTAssertTrue(project.listed.contains("aa/new.txt"))
        let undone = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        XCTAssertEqual(project.read("aa/old.txt"), "old\n")
        // sed wrote a new file in the place of the old one, so the disk calls it new. It can't be told from one the run made.
        XCTAssertEqual(project.read("aa/edited.txt"), "theirs\n"); XCTAssertEqual(project.read("aa/new.txt"), "new\n")
        XCTAssertEqual(undone.left.map(\.path), ["aa/edited.txt", "aa/new.txt"])
        XCTAssertEqual(project.read("zz/00000.txt"), "x")
    }

    // MARK: sessions of earlier versions

    func testASessionSavedBeforeStillOpensAndAsksTheDisk() throws {
        let project = try project(git: false)
        try project.write("local.db", "my data"); try project.write("new.txt", "new\n"); try project.write("edited.txt", "by an edit tool\n")
        func turn(_ request: String, started: TimeInterval, _ changes: [FileChange]) throws -> Turn {
            var turn = Turn(request: request, firstActivity: 0)
            turn.started = Date().addingTimeInterval(started); turn.changes = changes
            let encoder = JSONEncoder(), decoder = JSONDecoder()
            encoder.dateEncodingStrategy = .iso8601; decoder.dateDecodingStrategy = .iso8601
            let saved = try encoder.encode(turn)
            XCTAssertFalse(String(decoding: saved, as: UTF8.self).contains("\"made\""))
            return try decoder.decode(Turn.self, from: saved)
        }
        project.session.turns = [
            // This one began after local.db was made: a snapshot of then could only have missed it.
            try turn("Shorten the ignore list", started: 60, [FileChange(path: "local.db", before: nil, after: "my data", byCommand: true), FileChange(path: "edited.txt", before: nil, after: "by an edit tool\n")]),
            try turn("Make a file", started: -60, [FileChange(path: "new.txt", before: nil, after: "new\n", byCommand: true)])]
        XCTAssertEqual(try Agent.undoLatest(&project.session, store: project.store)?.restored, ["new.txt"])
        let first = try XCTUnwrap(Agent.undoLatest(&project.session, store: project.store))
        XCTAssertEqual(first.restored, ["edited.txt"]); XCTAssertEqual(first.left.map(\.path), ["local.db"])
        XCTAssertEqual(project.read("local.db"), "my data"); XCTAssertNil(project.read("new.txt")); XCTAssertNil(project.read("edited.txt"))
        // Undo file and Undo all keep to the same rule.
        project.session.turns[0].undone = false
        let outcome = try Keeping.undo(&project.session, path: "local.db", store: project.store)
        XCTAssertEqual(outcome.message, "local.db could not be put back: it may be yours, so it stays."); XCTAssertEqual(outcome.conflicts, ["local.db"])
        XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, "Put back 1 file. Could not be put back: local.db (it may be yours, so it stays).")
        XCTAssertEqual(project.read("local.db"), "my data")
    }

    func testWhatAnOlderVersionSetAsideLeavesHiddenFilesAlone() throws {
        let project = try project(git: false), root = project.root.path
        func snapshot(_ files: [String: String]) throws -> UUID {
            let base = StoredSnapshots.folder(project.home, root)
            try FileManager.default.createDirectory(at: base.appendingPathComponent("blobs"), withIntermediateDirectories: true)
            let listed = try files.map { path, text -> StoredSnapshots.File in
                let hash = StoredSnapshots.hash(Data(text.utf8))
                try Data(text.utf8).write(to: base.appendingPathComponent("blobs").appendingPathComponent(hash))
                return StoredSnapshots.File(path: path, hash: hash)
            }
            let manifest = StoredSnapshots.Manifest(id: UUID(), files: listed, complete: true)
            try JSONEncoder().encode(manifest).write(to: base.appendingPathComponent(manifest.id.uuidString + ".json"))
            return manifest.id
        }
        try project.write("local.db", "my data")
        Thread.sleep(forTimeInterval: 0.06)
        let original = try snapshot(["a.txt": "old\n", "local.db": "my data", "gone.txt": "gone\n"]), changed = try snapshot(["a.txt": "new\n"])
        Thread.sleep(forTimeInterval: 0.06)
        try project.write("a.txt", "old\n"); try project.write("gone.txt", "gone\n")
        let result = try StoredSnapshots.restore(home: project.home, workspace: Workspace(path: root), from: original, to: changed)
        XCTAssertEqual(result, StoredSnapshots.Restore(restored: ["a.txt", "gone.txt"], conflicts: ["local.db"]))
        XCTAssertEqual(project.read("local.db"), "my data"); XCTAssertEqual(project.read("a.txt"), "new\n"); XCTAssertNil(project.read("gone.txt"))
    }

    // MARK: files that came back in between

    func testAFileTheUserMadeAgainIsNotMasonsToDelete() async throws {
        let project = try project(git: false)
        await project.run("Make it", [call("write_file", ["path": "list.txt", "content": "Mason's\n"])])
        await project.run("Remove it", [shell("rm list.txt")])
        try project.write("list.txt", "my own\n")
        await project.run("Add a line", [shell("echo more >> list.txt")])
        XCTAssertEqual(try Keeping.undoAll(&project.session, store: project.store).message, "Put back 1 file.")
        XCTAssertEqual(project.read("list.txt"), "my own\n")
    }

    func testAToolAndACommandThatNameOneFileDifferently() async throws {
        let project = try project(git: false)
        try project.write("src/calc.py", "one\n")
        try await project.round("one file under two names", changes: ["new.txt", "src/calc.py"], [
            call("edit_file", ["path": "./src//calc.py", "old_text": "one", "new_text": "two"]), call("write_file", ["path": "./new.txt", "content": "new\n"]),
            shell("echo three >> src/calc.py; echo more >> new.txt")])
    }
}
