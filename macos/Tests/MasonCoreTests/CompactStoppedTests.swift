import XCTest
@testable import MasonCore

/// Stop while "Compact" writes its summary.
final class CompactStoppedTests: XCTestCase {
    private func talked() -> Session {
        var session = Session(workspace: "/somewhere")
        session.messages = [ChatMessage(role: "system", content: "You are Mason.")]
        for number in 1...4 { session.messages += [ChatMessage(role: "user", content: "Request \(number)."), ChatMessage(role: "assistant", content: "Answer \(number).")] }
        return session
    }
    /// What the window says, and the session as the work left it.
    private func compact(_ model: ChatModel) async -> (said: String?, session: Session) {
        var working = talked()
        do { return (try await Compaction.compact(&working, model: model, keep: 0) ? "A summary." : "Nothing.", working) } catch { return (Compaction.stopped(error), working) }
    }

    func testStopSaysThatTheConversationIsUnchanged() async throws {
        let model = ScriptedModel([ModelReply(text: "They talked.")]), asked = expectation(description: "the model is asked")
        model.delay = 60_000_000_000; model.onRequest = { _ in asked.fulfill() }
        let work = Task { await compact(model) }
        await fulfillment(of: [asked], timeout: 20)
        work.cancel()
        let end = await work.value
        XCTAssertEqual(end.said, "Compaction was stopped. The conversation is unchanged.")
        XCTAssertEqual(end.session.messages, talked().messages)
        XCTAssertNil(end.session.archived)
    }

    func testWhatElseWentWrongIsNotCalledStopped() async throws {
        let gone = await compact(ThrowingModel(MasonError("The model server is gone.")))
        XCTAssertNil(gone.said, "the window says what went wrong")
        let done = await compact(ScriptedModel([ModelReply(text: "They talked.")]))
        XCTAssertEqual(done.said, "A summary.")
    }
}
