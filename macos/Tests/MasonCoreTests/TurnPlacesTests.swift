import XCTest
import Foundation
@testable import MasonCore

/// Rewind and fork cut the conversation where the request's messages begin (docs/design/review-fixes.md §15), whatever
/// went with the request or came in between.
final class TurnPlacesTests: XCTestCase {
    var base: URL!, folder: URL!, store: SessionStore!

    override func setUpWithError() throws {
        base = FileManager.default.temporaryDirectory.appendingPathComponent("mason-places-" + UUID().uuidString)
        folder = base.appendingPathComponent("project")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "total = 3\n".write(to: folder.appendingPathComponent("cart.py"), atomically: true, encoding: .utf8)
        try Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]).write(to: folder.appendingPathComponent("shot.png"))
        store = try SessionStore(home: base.appendingPathComponent("home"))
    }
    override func tearDown() { try? FileManager.default.removeItem(at: base) }

    private func call(_ name: String, _ arguments: [String: Any]) -> ModelReply {
        ModelReply(toolCalls: [ToolCall(id: UUID().uuidString, name: name, arguments: String(decoding: try! JSONSerialization.data(withJSONObject: arguments), as: UTF8.self))])
    }

    /// Four requests: a plain one, one that names a file, one that reads a picture and one steered while it ran.
    private func conversation() async throws -> Session {
        var session = try store.create(workspace: folder.path, permission: .auto)
        let model = ScriptedModel([ModelReply(text: "One."), ModelReply(text: "Two."), call("read_file", ["path": "shot.png"]), ModelReply(text: "Three."),
                                   call("read_file", ["path": "cart.py"]), ModelReply(text: "Four."), ModelReply(text: "Five.")])
        let agent = Agent(store: store, model: model, approve: { _ in true }, emit: { _ in })
        agent.visionPinned = true
        var steered = false
        model.onRequest = { number in if number == 5, !steered { steered = true; try? agent.sendWhileRunning("Use tabs, please.", steer: true) } }
        for request in ["First question", "Look at @cart.py", "What is in the picture?", "Tidy the cart", "Last question"] { await agent.run(&session, request: request) }
        XCTAssertEqual(session.turns.map(\.answer), ["One.", "Two.", "Three.", "Four.", "Five."])
        XCTAssertEqual(session.turns[3].steering, ["Use tabs, please."])
        XCTAssertTrue(session.messages.contains { $0.images?.isEmpty == false }, "the picture went to the model in a message of its own")
        return session
    }

    /// The answers left in the conversation, which is what the model remembers.
    private func answers(_ session: Session) -> [String] { session.messages.filter { $0.role == "assistant" && $0.toolCalls == nil }.map(\.content) }

    func testRewindCutsBeforeTheRequestWhateverWentWithIt() async throws {
        let whole = try await conversation()
        let expected = ["One.", "Two.", "Three.", "Four.", "Five."]
        for index in whole.turns.indices {
            var session = whole
            try Rewind.apply(&session, turn: index, choice: .conversation, store: store)
            XCTAssertEqual(answers(session), Array(expected.prefix(index)), "rewound to \(whole.turns[index].request)")
            XCTAssertEqual(session.messages.first?.role, "system")
            XCTAssertNotEqual(session.messages.last?.role, "user", "nothing of the request is left")
            var source = whole
            let fork = try SessionTransfer.fork(&source, store: store, turn: index, restoreFiles: false)
            XCTAssertEqual(answers(fork.session), Array(expected.prefix(index)), "forked before \(whole.turns[index].request)")
        }
    }

    func testARewoundSessionCanBeRewoundAgain() async throws {
        var session = try await conversation()
        try Rewind.apply(&session, turn: 3, choice: .conversation, store: store)
        let agent = Agent(store: store, model: ScriptedModel([ModelReply(text: "Six."), ModelReply(text: "Seven.")]), approve: { _ in true }, emit: { _ in })
        await agent.run(&session, request: "Look at @cart.py again")
        await agent.run(&session, request: "And now?")
        try Rewind.apply(&session, turn: 3, choice: .conversation, store: store)
        XCTAssertEqual(answers(session), ["One.", "Two.", "Three."])
        XCTAssertEqual(store.reload(session.id)?.turns.map(\.firstMessage), session.turns.map(\.firstMessage), "places are saved")
    }

    func testShorteningMovesThePlaces() async throws {
        let whole = try await conversation()
        // The newest requests stay; what went before them is a summary in the first message after it.
        for keep in 2...(whole.messages.count - 3) {
            var session = whole
            guard try await Compaction.compact(&session, model: ScriptedModel([ModelReply(text: "They talked about the cart.")]), keep: keep) else { continue }
            for index in whole.turns.indices {
                var rewound = session
                if session.turns[index].firstMessage == TurnPlaces.gone {
                    let before = rewound.messages
                    XCTAssertThrowsError(try Rewind.apply(&rewound, turn: index, choice: .both, store: store)) { XCTAssertTrue("\($0)".contains("was replaced by a summary"), "\($0)") }
                    XCTAssertEqual(rewound.messages, before)
                    XCTAssertEqual(rewound.turns.count, whole.turns.count)
                    continue
                }
                let place = try XCTUnwrap(session.turns[index].firstMessage)
                XCTAssertTrue(session.messages[place].content.contains(whole.turns[index].request), "keep \(keep), request \(index + 1)")
                try Rewind.apply(&rewound, turn: index, choice: .conversation, store: store)
                let remembered = rewound.messages.map(\.content).joined(separator: "\n") + (rewound.pendingNote ?? "")
                XCTAssertTrue(remembered.contains("They talked about the cart."), "the summary stays: keep \(keep), request \(index + 1)")
                XCTAssertFalse(remembered.contains(whole.turns[index].request), "nothing of the request is left: keep \(keep), request \(index + 1)")
                XCTAssertEqual(answers(rewound), answers(session).filter { answer in whole.turns.prefix(index).contains { $0.answer == answer } })
            }
        }
        // Without a summary, when the model could write none.
        var trimmed = whole
        XCTAssertTrue(Compaction.trim(&trimmed, window: 1))
        for turn in trimmed.turns { if let place = turn.firstMessage, place != TurnPlaces.gone { XCTAssertTrue(trimmed.messages[place].content.contains(turn.request)) } }
        XCTAssertNotNil(trimmed.earlier)
    }

    func testASessionWithoutPlacesIsSearchedOnlyWhenOneMessageFits() async throws {
        var old = try await conversation()
        for index in old.turns.indices { old.turns[index].firstMessage = nil }
        for (index, expected) in [1: ["One."], 2: ["One.", "Two."], 4: ["One.", "Two.", "Three.", "Four."]] {
            var session = old
            try Rewind.apply(&session, turn: index, choice: .conversation, store: store)
            XCTAssertEqual(answers(session), expected)
        }
        // The same words twice: either could be meant, so the conversation stays as it is and Mason says so.
        let agent = Agent(store: store, model: ScriptedModel([ModelReply(text: "Again.")]), approve: { _ in true }, emit: { _ in })
        await agent.run(&old, request: "First question")
        old.turns[5].firstMessage = nil
        let messages = old.messages
        for index in [0, 5] {
            XCTAssertThrowsError(try Rewind.apply(&old, turn: index, choice: .both, store: store)) { XCTAssertTrue("\($0)".contains("The conversation stays as it is"), "\($0)") }
            XCTAssertThrowsError(try SessionTransfer.fork(&old, store: store, turn: index, restoreFiles: false))
        }
        XCTAssertEqual(old.messages, messages)
        XCTAssertEqual(old.turns.count, 6)
        // A summary lists the latest requests in their own words; it is no request.
        var short = try await conversation()
        for index in short.turns.indices { short.turns[index].firstMessage = nil }
        _ = try await Compaction.compact(&short, model: ScriptedModel([ModelReply(text: "They talked about the cart.")]), keep: 2)
        XCTAssertThrowsError(try Rewind.apply(&short, turn: 3, choice: .conversation, store: store))
    }

    func testAnInterruptedCallMovesThePlacesAfterIt() async throws {
        var session = try await conversation()
        session.messages[2].toolCalls = [ToolCall(id: "open", name: "run_command", arguments: "{}")]
        let places = session.turns.compactMap(\.firstMessage)
        Agent.closeOpenCalls(&session)
        XCTAssertEqual(session.turns.compactMap(\.firstMessage), [places[0]] + places.dropFirst().map { $0 + 1 })
        for turn in session.turns { XCTAssertTrue(session.messages[turn.firstMessage!].content.contains(turn.request)) }
    }

    func testAnImportedCopyKeepsThePlaces() async throws {
        let session = try await conversation()
        var imported = try SessionTransfer.importSession(SessionTransfer.export(session, sanitize: true), store: store, workspace: folder.path)
        try Rewind.apply(&imported, turn: 3, choice: .conversation, store: store)
        XCTAssertEqual(answers(imported), ["One.", "Two.", "Three."])
    }
}
