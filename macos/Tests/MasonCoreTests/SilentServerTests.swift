import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// docs/design/review-fixes.md §25: the time limit of a model request counts the server's silence, not the whole reply, and
/// after real silence Mason says so instead of asking again and again.
final class SilentServerTests: XCTestCase {
    override func setUp() { super.setUp(); OpenAIClient.silence = 1; OpenAIClient.backoff = [0] }
    override func tearDown() { OpenAIClient.silence = 600; OpenAIClient.backoff = [1, 2, 4, 8, 16]; super.tearDown() }

    func testAReplyThatTakesLongerThanTheLimitIsReadWhileItKeepsComing() async throws {
        let server = try StreamingStubServer(pause: 0.06)
        defer { server.stop() }
        let client = try OpenAIClient(ModelEndpoint(url: server.url, model: "stub")), began = Date()
        let reply = try await client.stream(messages: [ChatMessage(role: "user", content: "Write it."), ChatMessage(role: "tool", content: "Created index.html", toolCallId: "1")], tools: []) { _ in }
        XCTAssertGreaterThan(Date().timeIntervalSince(began), 1.2, "it took longer than the limit")
        XCTAssertEqual(reply.text, StreamingStubServer.answer)
    }

    func testASilentServerIsGivenUpOnceAndSaidSo() async throws {
        let server = try AskedServer { request in
            if request.path.hasSuffix("/chat/completions") { Thread.sleep(forTimeInterval: 4) }
            return .init(404)
        }
        defer { server.stop() }
        let client = try OpenAIClient(ModelEndpoint(url: server.url, model: "stub"))
        do {
            _ = try await client.stream(messages: [ChatMessage(role: "user", content: "Hello")], tools: []) { _ in }
            XCTFail("nothing came")
        } catch {
            XCTAssertEqual((error as? MasonError)?.description, "The model server sent nothing for 1 minute, so Mason stopped waiting. Partial output is incomplete.")
            XCTAssertEqual((error as? MasonError)?.modelUnavailable, true)
            XCTAssertEqual((error as? MasonError)?.dropped, false)
        }
        XCTAssertEqual(server.requests.filter { $0.path.hasSuffix("/chat/completions") }.count, 1, "it is not asked again")
    }

    func testSilenceInTheMiddleOfALineIsNotTakenForAReplyThatWasCutOff() async throws {
        let stream = EventStream(onDelta: { _ in }), task = URLSession.shared.dataTask(with: try XCTUnwrap(URL(string: "http://127.0.0.1:9/")))
        do {
            _ = try await withCheckedThrowingContinuation { (waiting: CheckedContinuation<ModelReply, Error>) in
                stream.continuation = waiting
                stream.status = 200
                stream.urlSession(.shared, dataTask: task, didReceive: Data("data: {\"choices\":[{\"del".utf8))
                stream.heard = Date(timeIntervalSinceNow: -OpenAIClient.silence)
                stream.urlSession(.shared, task: task, didCompleteWithError: URLError(.timedOut))
            }
            XCTFail("nothing more came")
        } catch let error as MasonError {
            XCTAssertTrue(error.description.hasPrefix("The model server sent nothing for "), error.description)
            XCTAssertFalse(OpenAIClient.isDrop(error), "asking again would only wait as long once more")
        }
    }
}
