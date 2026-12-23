import XCTest
import Foundation
@testable import MasonCore

/// One damaged session file is left out and named, and every other one shows (docs/design/review-fixes.md §25). The file
/// itself is never changed or deleted.
final class DamagedFileTests: XCTestCase {
    var base: URL!, home: URL!, folder: String!
    let half = Data("{\"id\": \"half a ses".utf8)

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-damaged-" + UUID().uuidString)
        home = base.appendingPathComponent("home")
        let project = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: project, withIntermediateDirectories: true)
        folder = try Workspace(path: project.path).root.path
    }
    override func tearDown() { try? FileManager.default.removeItem(at: base) }

    private func used(_ store: SessionStore, _ title: String) throws -> UUID {
        var session = Session(workspace: folder)
        session.title = title
        session.turns = [Turn(request: title, firstActivity: 0)]
        session.messages = [ChatMessage(role: "user", content: title)]
        try store.save(session)
        return session.id
    }
    private func file(_ id: UUID) -> URL { home.appendingPathComponent("sessions/" + id.uuidString + ".json") }

    func testADamagedSessionIsNamedAndTheOthersShow() throws {
        let made = try SessionStore(home: home)
        let first = try used(made, "The cart"), second = try used(made, "A post"), third = try used(made, "The total")
        XCTAssertEqual(made.unreadable, [])
        XCTAssertNil(made.unreadableWords)
        made.leave(); made.flush()

        // Damaged since it was last listed: known when Mason starts, whichever way the list is read.
        try half.write(to: file(first), options: .atomic)
        for lazily in [false, true] {
            let store = try SessionStore(home: home, lazily: lazily)
            XCTAssertEqual(Set(store.summaries.map(\.title)), ["The total", "A post"])
            XCTAssertEqual(Set(store.sessions.map(\.title)), ["The total", "A post"])
            XCTAssertEqual(store.unreadable, [first.uuidString + ".json"])
            XCTAssertEqual(store.unreadableWords, "1 session could not be read: \(first.uuidString).json")
            store.flush()
        }

        // Damaged without a change the list could see: known once the session is opened.
        let good = try Data(contentsOf: file(third))
        let time = try XCTUnwrap(try FileManager.default.attributesOfItem(atPath: file(third).path)[.modificationDate] as? Date)
        try Data(good.prefix(good.count / 2)).write(to: file(third), options: .atomic)
        try FileManager.default.setAttributes([.modificationDate: time], ofItemAtPath: file(third).path)
        do {
            let store = try SessionStore(home: home, lazily: true)
            if store.summaries.count == 2 {
                XCTAssertNil(try store.open(third))
                XCTAssertFalse(store.has(third), "nobody is kept from putting it right")
            }
            let both = [first, third].map { $0.uuidString + ".json" }.sorted().joined(separator: ", ")
            XCTAssertEqual(store.unreadableWords, "2 sessions could not be read: " + both)
            XCTAssertEqual(store.summaries.map(\.title), ["A post"])
            var skipped: [String] = []
            XCTAssertEqual(store.openNewest(in: folder, used: true, skipped: &skipped)?.id, second)
            XCTAssertNoThrow(try store.create(workspace: folder))
            store.leave(); store.flush()
        }
        XCTAssertEqual(try Data(contentsOf: file(third)).count, good.count / 2, "the file stays as it is")

        // Put right again, it is back.
        try good.write(to: file(third), options: .atomic)
        let store = try SessionStore(home: home, lazily: true)
        XCTAssertTrue(store.summaries.contains { $0.title == "The total" })
        XCTAssertEqual(store.unreadable, [first.uuidString + ".json"])
        XCTAssertEqual(try Data(contentsOf: file(first)), half)
    }
}
