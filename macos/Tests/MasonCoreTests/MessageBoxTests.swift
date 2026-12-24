import XCTest
@testable import MasonCore

/// What is typed in each message box, and the messages that wait for a model (docs/design/review-fixes.md §18).
final class MessageBoxTests: XCTestCase {
    private var home: URL!
    override func setUpWithError() throws {
        home = FileManager.default.temporaryDirectory.appendingPathComponent("mason-boxes-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
    }
    override func tearDown() { try? FileManager.default.removeItem(at: home) }

    private let one = Drafts.Box.session(UUID()), two = Drafts.Box.session(UUID()), chat = Drafts.Box.chat(UUID())

    func testEachSessionAndChatKeepsWhatIsTypedInIt() throws {
        var drafts = Drafts()
        drafts[one] = "fix the header"
        XCTAssertEqual(drafts[two], "", "another session shows nothing of it")
        XCTAssertEqual(drafts[chat], "")
        drafts[two] = "add a test"
        drafts[chat] = "what is a monad?"
        drafts[files: chat] = [ChatAttachment(name: "notes.txt", content: "…")]
        XCTAssertEqual([drafts[one], drafts[two], drafts[chat]], ["fix the header", "add a test", "what is a monad?"])
        // With nothing open there is nothing to type in.
        drafts[nil] = "lost"
        XCTAssertEqual(drafts[nil], "")
        XCTAssertEqual(drafts[files: nil], [])
        // Kept across restarts; the files are not.
        drafts.save(home: home)
        let read = Drafts.load(home: home)
        XCTAssertEqual([read[one], read[two], read[chat]], ["fix the header", "add a test", "what is a monad?"])
        XCTAssertEqual(read[files: chat], [])
        XCTAssertFalse(try String(contentsOf: Drafts.file(home), encoding: .utf8).contains("notes.txt"))
        // Sending empties the box, and nothing is left of it in the file.
        drafts[one] = ""
        drafts.save(home: home)
        XCTAssertFalse(try String(contentsOf: Drafts.file(home), encoding: .utf8).contains("header"))
    }

    func testBoxesOfDeletedSessionsGo() throws {
        var drafts = Drafts()
        for box in [one, two, chat] { drafts[box] = "typed" }
        drafts[files: chat] = [ChatAttachment(name: "a.txt", content: "a")]
        drafts.forget(chat)
        XCTAssertEqual(drafts[chat], ""); XCTAssertEqual(drafts[files: chat], [])
        // One was deleted by another Mason meanwhile.
        drafts.keep(only: [two])
        XCTAssertEqual(drafts[one], ""); XCTAssertEqual(drafts[two], "typed")
        // A file that can't be read is no reason not to start.
        try Data("{\"sessions\": 3".utf8).write(to: Drafts.file(home))
        XCTAssertEqual(Drafts.load(home: home), Drafts())
        XCTAssertEqual(Drafts.load(home: home.appendingPathComponent("nowhere")), Drafts())
    }

    func testATextComesBackInFrontOfWhatWasTypedSince() {
        var drafts = Drafts()
        drafts.putBack("first message", in: one)
        XCTAssertEqual(drafts[one], "first message")
        drafts[one] = "typed since"
        drafts.putBack("first message", in: one)
        XCTAssertEqual(drafts[one], "first message\n\ntyped since")
        drafts.putBack("", in: one)
        XCTAssertEqual(drafts[one], "first message\n\ntyped since", "comments sent without words bring none back")
        let a = ChatAttachment(name: "a.txt", content: "a"), b = ChatAttachment(name: "b.txt", content: "b")
        drafts[files: chat] = [b, a]
        drafts.putBack("look", files: [a], in: chat)
        XCTAssertEqual(drafts[files: chat], [a, b])
    }

    func testTheTextGoesAlongToAnotherProject() {
        var drafts = Drafts()
        drafts[one] = "build a page"
        drafts.move(from: one, to: one)
        XCTAssertEqual(drafts[one], "build a page")
        drafts.move(from: one, to: two)
        XCTAssertEqual([drafts[one], drafts[two]], ["", "build a page"])
        // What is typed there already stays.
        drafts[one] = "something else"
        drafts.move(from: one, to: two)
        XCTAssertEqual([drafts[one], drafts[two]], ["something else", "build a page"])
    }

    func testAHeldMessageBelongsToItsSession() {
        var held = HeldMessages(), drafts = Drafts()
        held.hold(.init("fix the header", in: one))
        held.hold(.init("hello", files: [ChatAttachment(name: "a.txt", content: "a")], in: chat))
        held.hold(.init("add a test", in: two))
        XCTAssertTrue(held.holds(one)); XCTAssertTrue(held.holds(two)); XCTAssertTrue(held.holds(chat)); XCTAssertFalse(held.holds(nil))
        // More for the same box goes with what waits there.
        held.hold(.init("and the footer", in: one))
        XCTAssertEqual(held.waiting.map(\.text), ["fix the header\n\nand the footer", "hello", "add a test"])
        // Ready: one request at a time and one chat at a time, in the order they were sent.
        XCTAssertEqual(held.next(chat: false)?.box, one)
        let message = held.next(chat: true)
        XCTAssertEqual(message?.box, chat); XCTAssertEqual(message?.files.map(\.name), ["a.txt"])
        XCTAssertNil(held.next(chat: true))
        // The load fails before the second went out.
        drafts[two] = "typed since"
        held.giveBack(to: &drafts)
        XCTAssertEqual(drafts[two], "add a test\n\ntyped since")
        XCTAssertEqual(drafts[one], "", "sent, so it does not come back")
        XCTAssertTrue(held.waiting.isEmpty)
    }

    func testCancelInOneBoxLeavesTheOthersWaiting() {
        var held = HeldMessages(), drafts = Drafts()
        held.hold(.init("one", in: one)); held.hold(.init("two", in: two)); held.hold(.init("chat", in: chat))
        held.giveBack(to: &drafts, only: two)
        XCTAssertEqual(drafts[two], "two"); XCTAssertEqual(drafts[one], "")
        XCTAssertEqual(held.waiting.map(\.text), ["one", "chat"])
        held.forget(one)
        XCTAssertEqual(held.waiting.map(\.text), ["chat"])
        XCTAssertEqual(HeldMessages.afterRequest("Fix the header"), "Your message will send after the request in Fix the header.")
        XCTAssertEqual(HeldMessages.afterRequest(nil), "Your message will send after the request in another session.")
    }

    func testAMessageThatCannotBeSentGoesBackAndTheNextHasItsTurn() throws {
        var held = HeldMessages(), drafts = Drafts()
        for (text, box) in [("fix the header", one), ("add a test", two), ("/review src", one), ("hello", chat)] { held.hold(.init(text, in: box)) }
        drafts[one] = "typed since"
        // The first session is open in another mason: what waits for it goes back, in the order it was sent.
        held.giveBack(try XCTUnwrap(held.next(chat: false)), to: &drafts)
        XCTAssertEqual(drafts[one], "fix the header\n\n/review src\n\ntyped since")
        XCTAssertEqual(held.next(chat: false)?.box, two)
        XCTAssertEqual(held.waiting.map(\.text), ["hello"])
        // A chat's message comes back with its files. What a button asked for doesn't: the button is still there.
        held.giveBack(.init("look", files: [ChatAttachment(name: "a.txt", content: "a")], in: chat), to: &drafts)
        XCTAssertEqual(drafts[chat], "look\n\nhello"); XCTAssertEqual(drafts[files: chat].map(\.name), ["a.txt"])
        for text in ["/continue", "/queue"] { held.giveBack(.init(text, in: two), to: &drafts) }
        held.giveBack(.init("Variants of home · darker", design: DesignAsk(variants: .init(frame: "design/home.html", count: 3, direction: "darker")), in: two), to: &drafts)
        XCTAssertEqual(drafts[two], "")
        XCTAssertTrue(held.waiting.isEmpty)
    }

    /// Variants and Build it go out as what they are, and nothing of them is left for the next request.
    func testWhatTheDesignTabAsksGoesWithItsOwnMessage() {
        var held = HeldMessages(), drafts = Drafts()
        let ask = DesignAsk(variants: .init(frame: "design/home.html", count: 3, direction: "darker"))
        held.hold(.init("typed before", in: one))
        held.hold(.init("Variants of home · darker", design: ask, in: one))
        held.hold(.init("typed after", in: one))
        XCTAssertEqual(held.waiting.map(\.text), ["typed before", "Variants of home · darker", "typed after"])
        XCTAssertNil(held.next(chat: false)?.design)
        XCTAssertEqual(held.next(chat: false)?.design, ask)
        XCTAssertNil(held.next(chat: false)?.design)
        held.hold(.init("Build home", design: DesignAsk(building: true), in: one))
        held.hold(.init("and this", in: one))
        held.giveBack(to: &drafts)
        XCTAssertEqual(drafts[one], "Build home\n\nand this", "in the order they were sent")
        held.hold(.init("a plain request", in: one))
        XCTAssertNil(held.next(chat: false)?.design)
        // The words of variants alone would be a strange request; the frame still offers them.
        drafts[one] = "typed"
        held.hold(.init("Variants of home · darker", design: ask, in: one))
        held.giveBack(to: &drafts)
        XCTAssertEqual(drafts[one], "typed")
        XCTAssertTrue(held.waiting.isEmpty)
    }

    func testACommandIsNotJoinedWithAnotherMessage() {
        var held = HeldMessages()
        for text in ["/queue", "/queue", "fix the header", "and the footer", "/review src", "then this", "then this"] { held.hold(.init(text, in: one)) }
        XCTAssertEqual(held.waiting.map(\.text), ["/queue", "fix the header\n\nand the footer", "/review src", "then this"])
        // Continue and Send the waiting messages are buttons: they are still there, and nothing of them was typed.
        held.hold(.init("/continue", in: one))
        var drafts = Drafts()
        held.giveBack(to: &drafts)
        XCTAssertEqual(drafts[one], "fix the header\n\nand the footer\n\n/review src\n\nthen this")
    }

    /// What waits is on disk with what is typed, so closing Mason, or a crash, brings it back in its box.
    func testAMessageThatWaitsIsKeptWhenMasonCloses() {
        var held = HeldMessages(), drafts = Drafts()
        held.hold(.init("fix the header", in: one))
        drafts[one] = "typed since"
        var kept = drafts, waiting = held
        waiting.giveBack(to: &kept)
        kept.save(home: home)
        XCTAssertEqual(Drafts.load(home: home)[one], "fix the header\n\ntyped since")
        XCTAssertEqual(drafts[one], "typed since", "the box shows what is typed in it")
        XCTAssertTrue(held.holds(one))
    }

    func testAChatMessageThatIsTooLongGoesBackToTheBox() async throws {
        let store = try ChatStore(home: home)
        var chat = try store.create()
        let before = chat
        let model = ScriptedModel([ModelReply(text: "Hi.")])
        do { try await Chat.stream(&chat, text: String(repeating: "a", count: ChatContext.mostText + 1), model: model, store: store, onEvent: { _ in }); XCTFail("it is too long") }
        catch { XCTAssertEqual((error as? MasonError)?.description, "That message is too long for a chat.") }
        XCTAssertFalse(Chat.took(before: before, after: store.conversations.first { $0.id == before.id }))
        XCTAssertTrue(model.seen.isEmpty)
        // One that was taken stays in the chat, answered or not.
        try await Chat.stream(&chat, text: "Hello", model: model, store: store, onEvent: { _ in })
        XCTAssertTrue(Chat.took(before: before, after: store.conversations.first { $0.id == before.id }))
        let answered = try XCTUnwrap(store.conversations.first { $0.id == before.id })
        do { try await Chat.stream(&chat, text: "And again", model: ThrowingModel(MasonError("gone")), store: store, onEvent: { _ in }); XCTFail("the model is gone") } catch {}
        XCTAssertTrue(Chat.took(before: answered, after: store.conversations.first { $0.id == before.id }))
        // A second question joins the first when that one was never answered.
        let unanswered = try XCTUnwrap(store.conversations.first { $0.id == before.id })
        do { try await Chat.stream(&chat, text: "Once more", model: ThrowingModel(MasonError("gone")), store: store, onEvent: { _ in }); XCTFail("the model is gone") } catch {}
        XCTAssertTrue(Chat.took(before: unanswered, after: store.conversations.first { $0.id == before.id }))
        XCTAssertFalse(Chat.took(before: unanswered, after: nil), "the chat is gone")
    }

    /// Another chat can be opened, made or deleted while an answer is saved from its own task.
    func testTheChatListIsReadWhileAnAnswerIsSaved() throws {
        let store = try ChatStore(home: home)
        let answering = try store.create()
        DispatchQueue.concurrentPerform(iterations: 200) { round in
            switch round % 4 {
            case 0: var copy = answering; copy.title = "Round \(round)"; try? store.save(copy)
            case 1: _ = store.conversations.map(\.title)
            case 2: if let made = try? store.create() { store.delete(made.id) }
            default: _ = store.conversations.first { $0.id == answering.id }
            }
        }
        XCTAssertEqual(store.conversations.map(\.id), [answering.id])
    }
}
