import XCTest
@testable import MasonCore

/// A script can still be run after an edit moved it and after Undo or Redo brought it back.
final class ScriptsStayExecutableTests: XCTestCase {
    private var made: [RunProject] = []
    override func tearDown() { made.forEach { $0.remove() }; made = [] }

    /// Two scripts and a text file.
    private func project() throws -> RunProject {
        let project = try RunProject(); made.append(project)
        for name in ["a.sh", "b.sh", "text.txt"] { try project.write(name, "one\n") }
        for name in ["a.sh", "b.sh"] { try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: project.at(name).path) }
        try project.commit("start")
        return project
    }
    /// The files that can be run, by the disk.
    private func scripts(_ project: RunProject) throws -> [String] {
        try project.files().keys.sorted().filter { ((try FileManager.default.attributesOfItem(atPath: project.at($0).path)[.posixPermissions] as? NSNumber)?.intValue ?? 0) & 0o100 != 0 }
    }

    func testUndoAndRedo() async throws {
        let ways: [(name: String, steps: [ModelReply], after: [String])] = [
            ("deleted by a command", [shell("rm a.sh b.sh text.txt")], []),
            ("deleted by a patch", [call("apply_patch", ["input": "*** Begin Patch\n*** Delete File: a.sh\n*** Delete File: b.sh\n*** Delete File: text.txt\n*** End Patch"])], []),
            ("moved by a command", [shell("mkdir bin; mv a.sh b.sh text.txt bin")], ["bin/a.sh", "bin/b.sh"]),
            ("moved by a patch", [call("apply_patch", ["input": "*** Begin Patch\n*** Update File: a.sh\n*** Move to: bin/a.sh\n-one\n+two\n*** Update File: b.sh\n*** Move to: b.sh/run\n-one\n+two\n*** Update File: text.txt\n*** Move to: bin/text.txt\n-one\n+two\n*** End Patch"])], ["b.sh/run", "bin/a.sh"]),
            ("edited and deleted", [call("read_file", ["path": "a.sh"]), call("edit_file", ["path": "a.sh", "old_text": "one", "new_text": "two"]), shell("rm a.sh; echo new > new.sh; chmod 755 new.sh")], ["b.sh", "new.sh"])]
        for (name, steps, after) in ways {
            let project = try project()
            await project.run(name, steps)
            XCTAssertEqual(try scripts(project), after, name)
            _ = try Agent.undoLatest(&project.session, store: project.store)
            XCTAssertEqual(try scripts(project), ["a.sh", "b.sh"], name + ", and undone"); XCTAssertEqual(try project.git("status", "--porcelain"), "", name)
            // The session is read from the disk again, as after closing Mason.
            project.session = try XCTUnwrap(project.store.reload(project.session.id))
            _ = try Agent.undoLatest(&project.session, store: project.store, redo: true)
            XCTAssertEqual(try scripts(project), after, name + ", and done again")
        }
    }
}
