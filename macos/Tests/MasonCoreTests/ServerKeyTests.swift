import XCTest
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif
@testable import MasonCore

/// A model server's key goes with every request to it, and to no other server (docs/design/review-fixes.md §21).
final class ServerKeyTests: XCTestCase {
    /// A server that was started with a key: without it, it only says that it is there and which models it has.
    private func server(_ kind: String) throws -> AskedServer {
        try AskedServer { request in
            switch request.path {
            case "/health": return .init(200, #"{"status": "ok"}"#)
            case "/v1/models": return .init(200, #"{"data": [{"id": "nova", "meta": {"n_ctx_train": 131072}}]}"#)
            case _ where request.headers["authorization"] != "Bearer k1": return .init(401, #"{"error": {"message": "Invalid API Key"}}"#)
            case "/v1/chat/completions" where request.json["stream"] as? Bool == true:
                return .init(200, "data: {\"choices\": [{\"delta\": {\"content\": \"Hello.\"}, \"finish_reason\": \"stop\"}]}\n\ndata: [DONE]\n\n")
            case "/v1/chat/completions": return .init(200, #"{"choices": [{"message": {"content": "OK"}}]}"#)
            case "/props" where kind == "llama.cpp":
                return .init(200, #"{"default_generation_settings": {"n_ctx": 32768, "params": {"temperature": 0.25}}, "chat_template": "<tool_call></tool_call>", "modalities": {"vision": true}}"#)
            case "/api/show" where kind == "Ollama": return .init(200, #"{"template": "<tool_call></tool_call>", "capabilities": ["completion", "vision"]}"#)
            case "/api/v0/models" where kind == "LM Studio": return .init(200, #"{"data": [{"id": "nova", "type": "vlm"}]}"#)
            default: return .init(404, "{}")
            }
        }
    }
    /// The addresses asked, each once; "without a key" stands after one that came without it.
    private func asked(_ server: AskedServer) -> String {
        Set(server.requests.map { $0.path + ($0.headers["authorization"] == "Bearer k1" ? "" : " without a key") }).sorted().joined(separator: " ")
    }
    private let marks = [CallMarkers(open: "<tool_call>", close: "</tool_call>")]

    func testTheKeyGoesWithEveryRequest() async throws {
        let server = try server("llama.cpp"); defer { server.stop() }
        let nova = ModelEndpoint(url: server.url + "/", model: "nova", key: "k1"), client = try OpenAIClient(nova)
        let window = await client.contextWindow(), markers = await client.toolCallMarkers(), sampling = await Generation.defaults(for: nova, path: nil)
        XCTAssertEqual(window, 32768, "without it a long session would never be shortened")
        XCTAssertEqual(markers, marks)
        XCTAssertEqual(sampling.engine["temperature"], 0.25)
        let declared = await ModelAbilities.fromServer(nova), models = await OpenAIClient.models(at: nova.url, key: nova.key)
        XCTAssertEqual(declared?.vision, true); XCTAssertEqual(declared?.contextTrain, 131072); XCTAssertEqual(models, ["nova"])
        try await ModelReadiness.wait(nova, deadline: Date().addingTimeInterval(20), interval: 0.05)
        let reply = try await client.complete(messages: [ChatMessage(role: "user", content: "Hello")], tools: []) { _ in }
        XCTAssertEqual(reply.text, "Hello.")
        XCTAssertEqual(asked(server), "/health /props /v1/chat/completions /v1/models", "each of them with the key, every time")
    }

    func testOllamaAndLMStudioGetItToo() async throws {
        let ollama = try server("Ollama"), studio = try server("LM Studio"); defer { ollama.stop(); studio.stop() }
        let first = ModelEndpoint(url: ollama.url + "/", model: "nova", key: "k1"), second = ModelEndpoint(url: studio.url + "/", model: "nova", key: "k1")
        let markers = try await OpenAIClient(first).toolCallMarkers(), shown = await ModelAbilities.fromServer(first), listed = await ModelAbilities.fromServer(second)
        XCTAssertEqual(markers, marks); XCTAssertEqual(shown?.source, "Ollama"); XCTAssertEqual(listed?.source, "LM Studio")
        XCTAssertEqual(asked(ollama), "/api/show /props"); XCTAssertEqual(asked(studio), "/api/show /api/v0/models /props")
        // A server that needs no key isn't sent an empty one.
        let bare = try server("llama.cpp"); defer { bare.stop() }
        let window = try await OpenAIClient(ModelEndpoint(url: bare.url + "/", model: "nova")).contextWindow()
        XCTAssertNil(window); XCTAssertEqual(bare.requests.map { $0.headers["authorization"] }, [nil])
    }

    func testAServerThatPointsElsewhereKeepsTheKey() async throws {
        let props = #"{"default_generation_settings": {"n_ctx": 4096}, "modalities": {"vision": true}}"#
        let other = try AskedServer { _ in .init(200, props) }; defer { other.stop() }
        // Another port on this computer is another server: Mason goes there, without the key.
        let near = try AskedServer { .init(307, "", headers: ["Location": other.url + $0.path]) }; defer { near.stop() }
        let window = try await OpenAIClient(ModelEndpoint(url: near.url + "/", model: "nova", key: "k1")).contextWindow()
        XCTAssertEqual(window, 4096); XCTAssertEqual(asked(near), "/props"); XCTAssertEqual(asked(other), "/props without a key")
        // Another computer (here only by its name) is asked nothing: not whether it is there, and not the chat.
        let far = try AskedServer { .init(307, "", headers: ["Location": other.url.replacingOccurrences(of: "127.0.0.1", with: "localhost") + $0.path]) }; defer { far.stop() }
        let nova = ModelEndpoint(url: far.url + "/", model: "nova", key: "k1"), client = try OpenAIClient(nova), before = other.requests.count
        let unknown = await client.contextWindow(), declared = await ModelAbilities.fromServer(nova), models = await OpenAIClient.models(at: nova.url, key: nova.key)
        XCTAssertNil(unknown); XCTAssertNil(declared); XCTAssertNil(models)
        do { _ = try await client.complete(messages: [ChatMessage(role: "user", content: "Hello")], tools: []) { _ in }; XCTFail("the chat went to another computer") }
        catch { XCTAssertEqual((error as? MasonError)?.description, "The model server returned HTTP 307.") }
        XCTAssertEqual(other.requests.count, before)
        XCTAssertEqual(asked(far), "/api/show /api/v0/models /props /v1/chat/completions /v1/models")
    }

    func testWhatFollowsAnAnswerThatPointsOn() throws {
        func next(_ from: String, _ to: String) throws -> URLRequest? {
            var first = URLRequest(url: try XCTUnwrap(URL(string: from))), second = URLRequest(url: try XCTUnwrap(URL(string: to)))
            first.setValue("Bearer k1", forHTTPHeaderField: "Authorization"); second.setValue("Bearer k1", forHTTPHeaderField: "Authorization")
            return ModelWeb.redirected(second, from: first)
        }
        let same = try next("http://192.168.1.20:8080/v1/models", "http://192.168.1.20:8080/v1/models/"), secure = try next("http://ai.local/props", "https://ai.local/props")
        XCTAssertEqual(same?.value(forHTTPHeaderField: "Authorization"), "Bearer k1")
        XCTAssertEqual(secure?.url?.absoluteString, "https://ai.local/props"); XCTAssertNil(secure?.value(forHTTPHeaderField: "Authorization"), "another port is another server")
        XCTAssertNil(try next("http://192.168.1.20:8080/props", "http://192.168.1.21:8080/props")); XCTAssertNil(try next("http://ai.local/props", "https://ai.local.example.com/props"))
    }

    func testAQuestionThatIsCancelledEnds() async throws {
        // It never answers, so only the cancel can end the question.
        let silent = try AskedServer { _ in Thread.sleep(forTimeInterval: 5); return .init() }; defer { silent.stop() }
        let nova = ModelEndpoint(url: silent.url + "/", model: "nova")
        let started = Date(), question = Task { await ModelWeb.answer(nova, "props", timeout: 60) }
        try await Task.sleep(nanoseconds: 200_000_000); question.cancel()
        let answer = await question.value
        XCTAssertNil(answer); XCTAssertLessThan(Date().timeIntervalSince(started), 4)
        // Cancelled before it began.
        let late = Task { () -> Data? in while !Task.isCancelled { await Task.yield() }; return await ModelWeb.answer(nova, "props", timeout: 60) }
        late.cancel(); let nothing = await late.value
        XCTAssertNil(nothing); XCTAssertLessThan(Date().timeIntervalSince(started), 4)
    }
}
