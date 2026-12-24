// How a reply's stream ends (docs/design/review-fixes.md §7). The server's reason counts on a line of its own too, and so does
// a last line without its line break, also when the connection breaks right after it. A reply that stopped in the middle is
// one that was cut off: a run asks for it again, and Chat keeps no half answer.

namespace stream_ends {
/// What comes of a message when the server answers with this stream and closes the connection, and with a whole reply when it
/// is asked again: the answer or the reason why there is none, and how often it was asked. `broken`: the connection ends
/// before the server's answer does.
std::string said(const std::string& stream, bool in_chat, bool broken) {
    std::atomic<int> asked{0};
    RawHttp server([&](const std::string& request) -> RawHttp::Reply {
        if (!starts_with(request, "POST /v1/chat")) return {"HTTP/1.1 404 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"};
        const std::string head = "HTTP/1.1 200 X\r\nContent-Type: text/event-stream\r\nConnection: close\r\n";
        if (asked++ > 0) return {head + "\r\n" + stream_of("Once more.")};
        return {head + (broken ? "Content-Length: " + std::to_string(stream.size() + 1) + "\r\n" : "") + "\r\n" + stream};
    });
    OpenAIClient client({server.url(), "m", ""});
    Sandbox box;
    std::string answer;
    if (in_chat) {
        ChatStore store(box.home);
        ChatConversation chat = store.create();
        try {
            chat::send(chat, "What is two and two?", {}, client, store, nullptr);
            answer = chat.messages.back().content;
        } catch (const std::exception& error) {
            answer = (chat.messages.back().role == "user" ? "Failed: " : "Kept: ") + std::string(error.what());
        }
    } else {
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        Agent agent(store, client, nullptr, [](const AgentEvent&) {});
        agent.retry_unit = std::chrono::milliseconds(1);
        agent.run(session, "What is two and two?");
        answer = session.state == "Completed" ? session.turns.back().answer : session.state + ": " + session.detail;
    }
    return answer + " (" + std::to_string(asked) + ")";
}
}  // namespace stream_ends

void test_stream_ends() {
    using namespace stream_ends;
    using odd_replies::wire;
    const std::string reason = R"({"error":{"message":"CUDA out of memory"}})", begun = wire(R"({"delta":{"content":"It is "}})"), whole = wire(R"({"delta":{"content":"It is four."}})");
    const auto becomes = [](const std::string& stream, const std::function<bool(const std::string&, bool)>& right) {
        for (const bool in_chat : {false, true}) {
            for (const bool broken : {false, true}) {
                const std::string got = said(stream, in_chat, broken);
                const bool as_expected = right(got, in_chat);
                CHECK(as_expected);
                if (!as_expected) std::cerr << "  " << (in_chat ? "Chat" : "A run") << (broken ? ", broken off: " : ": ") << stream << "\n  gives " << got << "\n";
            }
        }
    };
    for (const std::string& stream : {reason, reason + "\n", reason + "\r\n\r\n", reason + "\n\ndata: [DONE]\n\n", begun + reason, begun + "data: " + reason, begun + "error: " + reason, std::string(R"({"detail":"CUDA out of memory"})")}) {
        becomes(stream, [](const std::string& got, bool) { return got == "Failed: The model server reported: CUDA out of memory (1)"; });
    }
    for (const std::string& stream : {begun + R"(data: {"choices":[{"delta":{"content":"four."},"finish_reason":"stop"}]})", whole + R"(data: {"choices":[{"delta":{},"finish_reason":"stop"}]})", whole + "data: [DONE]", "{\"type\":\"ping\"}\n{\"error\":null}\n" + whole + "data: [DONE]\n\n"}) {
        becomes(stream, [](const std::string& got, bool) { return got == "It is four. (1)"; });
    }
    for (const std::string& stream : {begun + R"(data: {"choices":[{"delta":{"content":"fo)", begun + R"(data: {"choices":[{"delta":{"content":"four."}}]})", whole + R"(data: {"choices":[{"delta":{},"finish_rea)", begun + reason.substr(0, 30), whole + "data: [DO"}) {
        becomes(stream, [](const std::string& got, bool in_chat) { return in_chat ? starts_with(got, "Failed: ") && ends_with(got, " (1)") : got == "Once more. (2)"; });
    }
}
