import XCTest
@testable import MasonCore

/// The chat `mason chat` begins with (docs/design/review-fixes.md §14): one of its own, saved with its first message.
final class ChatStartTests: XCTestCase {
    func testMasonChatHasAChatOfItsOwn() async throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-chat-start-" + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: home) }
        let app = try ChatStore(home: home), empty = try app.create()

        // Two programs on the same chats.
        let first = try ChatStore(home: home), second = try ChatStore(home: home)
        var one = ChatConversation(), two = ChatConversation()
        one.reasoning = "high"
        try first.saveSetting(one)
        try app.reload()
        XCTAssertEqual(app.conversations.map(\.id), [empty.id])

        let model = ScriptedModel([ModelReply(text: "Hello."), ModelReply(text: "Hi."), ModelReply(text: "Hello again.")])
        try await Chat.send(&one, text: "To the first", model: model, store: first) { _ in }
        try await Chat.send(&two, text: "To the second", model: model, store: second) { _ in }
        try await Chat.send(&one, text: "Again to the first", model: model, store: first) { _ in }
        try app.reload()
        let said = Dictionary(uniqueKeysWithValues: app.conversations.map { ($0.id, $0.messages.filter { $0.role == "user" }.map(\.content)) })
        XCTAssertEqual(said, [empty.id: [], one.id: ["To the first", "Again to the first"], two.id: ["To the second"]])
        XCTAssertEqual(app.conversations.first { $0.id == one.id }?.reasoning, "high")
        // A setting of a chat with messages is saved at once.
        one.reasoning = "low"
        try first.saveSetting(one)
        try app.reload()
        XCTAssertEqual(app.conversations.first { $0.id == one.id }?.reasoning, "low")
    }
}
