import XCTest
@testable import MasonCore

/// Files access, option C: the @ picker's Typing and Insert, Find and Attach on send, the finder's Suggest, the /files
/// Tree with its A/M marks, and paths in replies as links. Mirrors the Windows and Linux checks of the same names.
final class FileMentionsTests: XCTestCase {
    let files = ["README.md", "src/app.swift", "src/App/main.swift", "src/models/user.swift", "docs/my notes.md", "Package.swift"]

    // MARK: Typing

    func testTypingFindsThePartialAfterAnAt() {
        XCTAssertEqual(FileMentions.typing("look at @src/ap", caret: 15), "src/ap")
        XCTAssertEqual(FileMentions.typing("@", caret: 1), "")
        XCTAssertEqual(FileMentions.typing("@read", caret: 3), "re")
        XCTAssertEqual(FileMentions.typing("fix @app now", caret: 8), "app")
    }

    func testTypingIsNilOutsideAMention() {
        XCTAssertNil(FileMentions.typing("no mention here", caret: 5))
        XCTAssertNil(FileMentions.typing("fix @app now", caret: 12))
        XCTAssertNil(FileMentions.typing("mail me@example.com", caret: 19), "an @ inside a word is an email address")
        XCTAssertNil(FileMentions.typing("", caret: 0))
        XCTAssertEqual(FileMentions.typing("@x", caret: 99), "x", "the caret is clamped")
    }

    // MARK: Insert

    func testInsertReplacesThePartialWithThePathAndASpace() {
        let done = FileMentions.insert("look at @src/ap", caret: 15, path: "src/app.swift")
        XCTAssertEqual(done.text, "look at @src/app.swift ")
        XCTAssertEqual(done.caret, done.text.count)
    }

    func testInsertReplacesTheWholeWordAndKeepsWhatFollows() {
        let done = FileMentions.insert("fix @ap then test", caret: 7, path: "src/app.swift")
        XCTAssertEqual(done.text, "fix @src/app.swift then test")
        XCTAssertEqual(done.caret, "fix @src/app.swift ".count)
    }

    func testInsertQuotesAPathWithSpacesAndAddsAnAtWhenThereIsNone() {
        XCTAssertEqual(FileMentions.insert("see @my", caret: 7, path: "docs/my notes.md").text, "see @\"docs/my notes.md\" ")
        let bare = FileMentions.insert("see ", caret: 4, path: "README.md")
        XCTAssertEqual(bare.text, "see @README.md ")
        XCTAssertEqual(bare.caret, bare.text.count)
    }

    // MARK: Find

    func testFindNamesWorkspaceFilesInOrderWithoutRepeats() {
        let found = FileMentions.find("Compare @src/app.swift and @README.md, then @src/app.swift again", files: files)
        XCTAssertEqual(found, ["src/app.swift", "README.md"])
    }

    func testFindReadsQuotesCaseBackslashesAndDotSlash() {
        XCTAssertEqual(FileMentions.find("open @\"docs/my notes.md\" please", files: files), ["docs/my notes.md"])
        XCTAssertEqual(FileMentions.find("open @readme.md.", files: files), ["README.md"])
        XCTAssertEqual(FileMentions.find("open @src\\app.swift and @./Package.swift)", files: files), ["src/app.swift", "Package.swift"])
    }

    func testFindIgnoresEmailsUnknownFilesAndBareAts() {
        XCTAssertEqual(FileMentions.find("mail me@README.md or @missing.txt or @ alone", files: files), [])
        XCTAssertEqual(FileMentions.find("@\"unclosed", files: files), [])
    }

    // MARK: Attach

    func testAttachAddsUpToSixReferencesWithoutRepeats() {
        var session = Session(workspace: "/tmp/project")
        XCTAssertEqual(FileMentions.attach(&session, request: "@README.md and @src/app.swift", files: files), ["README.md", "src/app.swift"])
        XCTAssertEqual(FileMentions.attach(&session, request: "again @readme.md", files: files), [])
        let many = (1...10).map { "f\($0).txt" }
        FileMentions.attach(&session, request: many.map { "@" + $0 }.joined(separator: " "), files: many)
        XCTAssertEqual(session.references?.count, FileMentions.referenceLimit)
        XCTAssertEqual(Array(session.references!.prefix(2)), ["README.md", "src/app.swift"])
    }

    func testARequestWithAnAtPathSendsTheFileAndKeepsTheRequest() async throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-fm-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: base) }
        let folder = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder.appendingPathComponent("src"), withIntermediateDirectories: true)
        try "let answer = 42\n".write(to: folder.appendingPathComponent("src/app.swift"), atomically: true, encoding: .utf8)
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        var session = try store.create(workspace: try Workspace(path: folder.path).root.path, permission: .readOnly)
        let model = ScriptedModel([ModelReply(text: "It is 42.")])
        await Agent(store: store, model: model, approve: { _ in true }, emit: { _ in }).run(&session, request: "What is in @src/app.swift?")
        XCTAssertEqual(session.references, ["src/app.swift"])
        XCTAssertEqual(session.turns.last?.request, "What is in @src/app.swift?")
        let sent = model.seen.first?.last { $0.role == "user" }?.content ?? ""
        XCTAssertTrue(sent.contains("--- src/app.swift\nlet answer = 42"), sent)
    }

    // MARK: Suggest

    func testSuggestRanksNameStartThenNameThenPathThenLetters() {
        let list = ["lib/zapp.swift", "src/app.swift", "apps/readme.txt", "a/p/p.txt", "App.swift"]
        XCTAssertEqual(FileMentions.suggest("app", files: list), ["App.swift", "src/app.swift", "lib/zapp.swift", "apps/readme.txt", "a/p/p.txt"])
    }

    func testSuggestWithNothingTypedListsShallowShortFilesFirstAndHonoursTheLimit() {
        XCTAssertEqual(FileMentions.suggest("", files: files, limit: 3), ["README.md", "Package.swift", "src/app.swift"])
        XCTAssertEqual(FileMentions.suggest("swift", files: files).count, 4)
        XCTAssertEqual(FileMentions.suggest("zzz", files: files), [])
        XCTAssertEqual(FileMentions.suggest("src\\app", files: files).first, "src/app.swift")
    }

    // MARK: Tree

    func testTreeShowsFoldersFirstWithDepthsAndMarks() {
        let rows = FileMentions.tree(["b.txt", "src/z.swift", "src/a/inner.swift", "a.txt", "src/b.swift"], marks: ["src/z.swift": "M", "a.txt": "A"])
        XCTAssertEqual(rows.map { "\($0.depth) \($0.name) \($0.mark)" }, [
            "0 src/ ", "1 a/ ", "2 inner.swift ", "1 b.swift ", "1 z.swift M", "0 a.txt A", "0 b.txt ",
        ])
        XCTAssertEqual(rows.filter(\.folder).map(\.path), ["src", "src/a"])
        XCTAssertEqual(rows.last?.path, "b.txt")
    }

    func testMarksAreAddedOrModifiedAndLeaveOutUndoneRequests() {
        var session = Session(workspace: "/tmp/project")
        var first = Turn(request: "one")
        first.changes = [FileChange(path: "new.txt", before: nil, after: "x"), FileChange(path: "old.txt", before: "a", after: "b")]
        var undone = Turn(request: "two")
        undone.changes = [FileChange(path: "gone.txt", before: "a", after: "c")]
        undone.undone = true
        session.turns = [first, undone]
        XCTAssertEqual(FileMentions.marks(session), ["new.txt": "A", "old.txt": "M"])
    }

    // MARK: paths in replies

    func testRepliesLinkTheProjectFilesTheyName() {
        let known = Set(files)
        let linked = FileMentions.linkPaths("I changed `src/app.swift` and src/models/user.swift:12, not `other.swift`.", known: known)
        XCTAssertEqual(linked, "I changed [`src/app.swift`](mason-file:src/app.swift) and [src/models/user.swift:12](mason-file:src/models/user.swift#L12), not `other.swift`.")
        XCTAssertEqual(FileMentions.linkPaths("see [the readme](https://x.y/README.md)", known: known), "see [the readme](https://x.y/README.md)")
        let spaced = FileMentions.link("docs/my notes.md", line: 3)
        let opened = FileMentions.opened(URL(string: spaced)!)
        XCTAssertEqual(opened?.path, "docs/my notes.md")
        XCTAssertEqual(opened?.line, 3)
        // Apple's Foundation can return the # encoded; the line must still come back.
        let encodedHash = FileMentions.opened(URL(string: "mason-file:docs/my%20notes.md%23L3")!)
        XCTAssertEqual(encodedHash?.path, "docs/my notes.md")
        XCTAssertEqual(encodedHash?.line, 3)
        XCTAssertNil(FileMentions.opened(URL(string: "https://example.com")!))
    }
}
