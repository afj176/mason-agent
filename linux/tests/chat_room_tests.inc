// The room a chat keeps for the answer (docs/design/review-fixes.md §25): as much as its limit asks for, up to a quarter of
// the context. A limit as large as the context leaves what was said before with the model.

namespace {

/// A server that wants room for all that an answer may take, as vLLM does. It counts every prompt.
struct StrictServer {
    struct Asked {
        std::string text;
        int prompt = 0, limit = 0;
        bool summary = false, refused = false;
    };
    int size = 8192;
    std::vector<Asked> asked;
    FakeHttp http{nullptr, [this](const std::string& request) { return reply(request); }};

    std::tuple<int, std::string, std::string> reply(const std::string& request) {
        if (!starts_with(request, "POST /v1/chat")) return {200, json{{"default_generation_settings", {{"n_ctx", size}}}}.dump(), ""};
        const size_t head = request.find("\r\n\r\n");
        const json body = json::parse(request.substr(head + 4), nullptr, false);
        Asked one;
        one.summary = has(to_lower(request.substr(0, head)), "x-mason-purpose: digest");
        for (const json& message : body["messages"]) one.text += message["content"].get<std::string>() + "\n";
        one.prompt = static_cast<int>(one.text.size() * 10 / 33);
        one.limit = body.value("max_tokens", 0);
        one.refused = one.prompt + std::max(1, one.limit) > size;
        asked.push_back(one);
        if (one.refused) {
            return {400, json{{"object", "error"}, {"message", "'max_tokens' or 'max_completion_tokens' is too large: " + std::to_string(one.limit) + ". This model's maximum context length is " + std::to_string(size) + " tokens and your request has " + std::to_string(one.prompt) + " input tokens."}}.dump(), ""};
        }
        const std::string text = one.summary ? "Exact facts: Zoë Müller." : "Answer. " + prose(static_cast<int>(asked.size()), 320);
        return {200, stream_event({{"content", text}}) + stream_event(json::object(), "stop") + "data: " + json{{"choices", json::array()}, {"usage", {{"prompt_tokens", one.prompt}}}}.dump() + "\n\ndata: [DONE]\n\n", ""};
    }
};

}  // namespace

void test_chat_answer_room() {
    Sandbox box;
    ChatStore store(box.home);
    const ChatTools tools = chat_tools(box);
    // Whatever the limit, a short chat goes whole.
    for (const int limit : {0, 1024, 4096, 6500, 8000, 8192, 1000000}) {
        const std::string how = "a limit of " + std::to_string(limit);
        ChatConversation chat = store.create();
        chat::configure(chat, "", limit, "");
        SmallModel model(8192);
        for (int number = 1; number <= 3; number++) CHECK(right(ask(chat, question(number), model, store, tools).empty(), how));
        CHECK(right(model.seen.size() == 3 && model.seen.back().size() == 6 && has(model.last(), "Zoë Müller"), how));
    }
    // A long one is shortened as it is without a limit, and every answer may be as long as the prompt leaves it room for.
    {
        StrictServer server;
        OpenAIClient client({server.http.url(), "m", ""});
        ChatConversation chat = store.create();
        chat::configure(chat, "", 8000, "");
        std::string problem;
        for (int number = 1; number <= 20 && problem.empty(); number++) {
            try {
                chat::send(chat, question(number), {}, client, store, nullptr);
            } catch (const std::exception& error) {
                problem = "question " + std::to_string(number) + ": " + error.what();
            }
        }
        CHECK(right(problem.empty() && said_by("assistant", chat).size() == 20 && chat.notice.empty(), problem + chat.notice));
        int answered = 0, refused = 0, summaries = 0;
        for (const StrictServer::Asked& one : server.asked) {
            refused += one.refused;
            summaries += one.summary;
            if (one.summary || one.refused) continue;
            answered++;
            // The count of the last prompt makes the next one almost exact.
            CHECK(right(one.limit >= 2048 && one.limit <= std::min(8000, server.size - one.prompt) && (answered == 1 || one.limit >= server.size - one.prompt - 100), std::to_string(one.prompt) + " tokens, a limit of " + std::to_string(one.limit)));
        }
        CHECK(right(answered == 20 && refused <= 20 && summaries >= 2 && summaries <= 5, std::to_string(refused) + " refused, " + std::to_string(summaries) + " summaries"));
        CHECK(has(server.asked.back().text, "Zoë Müller") && has(server.asked.back().text, question(19)) && has(server.asked.back().text, question(20)));
        CHECK(chat.max_tokens == 8000);
    }
    // Being turned down for the answer's length alone takes nothing away from a chat that may not be shortened.
    {
        StrictServer server;
        OpenAIClient client({server.http.url(), "m", ""});
        ChatConversation chat = grown(store, 5, 400);
        chat::configure(chat, "", 8000, "");
        chat.automatic_compaction = false;
        chat::send(chat, "Go on.", {}, client, store, nullptr);
        CHECK(!server.asked.back().refused && has(server.asked.back().text, "Part 1001") && said_by("user", chat).size() == 6);
    }
    // What tools bring leaves the answer its room too.
    {
        FakeWeb site;
        site.pages["https://pages.example.com/long"] = {200, "text/plain", "", prose(1, 9000), false};
        ChatTools web = chat_tools(box, true);
        web.resolve = site.resolve();
        web.fetch = site.fetch();
        ChatConversation chat = grown(store, 4, 200);
        chat::configure(chat, "", 8000, "");
        SmallModel model(8192);
        model.output = 2048;
        model.answer = [](size_t number) { return number > 6 ? say("Read.") : call("web_fetch", {{"url", "https://pages.example.com/long"}, {"offset", number * 1000}}); };
        const std::string why = refused(chat, "Read the whole page.", model, store, web);
        CHECK(right(why.empty() && chat.messages.back().content == "Read." && model.turned_down == 0 && chat.steps.size() == 6, why));
    }
    // One message that doesn't fit by itself: the limit may be why.
    for (const int limit : {0, 4000}) {
        ChatConversation chat = grown(store, 2, 50);
        chat::configure(chat, "", limit, "");
        SmallModel model(8192);
        model.output = std::max(1, std::min(limit, 2048));
        const std::string why = refused(chat, prose(6, limit > 0 ? 4300 : 6000), model, store, tools);
        CHECK(right(starts_with(why, limit > 0 ? "This message does not fit the model's context, even without the earlier ones. Shorten it or its attachments, leave the answer's length to the server, or load a larger context. Nothing was removed."
                                               : "This message does not fit the model's context, even without the earlier ones. Shorten it or its attachments, or load a larger context. Nothing was removed."), why));
        CHECK(said_by("user", chat).size() == 2);
    }
}
