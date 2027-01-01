// docs/design/agent-loop.md §16: what a model thought goes back with its earlier replies when its template keeps it, and gives
// way before anything else when the context fills up.

namespace {
/// A scripted model whose template keeps earlier thinking.
struct ThinkingModel : ScriptedModel {
    bool keeps = true;
    bool keeps_thinking() override { return keeps; }
};
size_t thoughts(const std::vector<ChatMessage>& messages) {
    return static_cast<size_t>(std::count_if(messages.begin(), messages.end(), [](const ChatMessage& message) { return !message.reasoning.empty(); }));
}
}  // namespace

static void test_kept_thinking() {
    const auto quiet = [](const AgentEvent&) {};
    // What goes to the server: with the template's word, natively and with the tools as text; without it, never.
    for (const bool native : {true, false}) {
        for (const bool keeps : {true, false}) {
            std::vector<json> bodies;
            std::mutex lock;
            FakeHttp server(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
                if (starts_with(request, "GET /props")) return {200, json{{"chat_template_caps", {{"supports_preserve_reasoning", keeps}}}, {"default_generation_settings", {{"n_ctx", 8192}}}}.dump(), ""};
                if (!starts_with(request, "POST /v1/chat")) return {404, "{}", ""};
                const json body = json::parse(request.substr(request.find("\r\n\r\n") + 4));
                if (!native && body.contains("tools")) return {400, R"({"error": "tools are not supported"})", ""};
                const std::lock_guard guard(lock);
                bodies.push_back(body);
                return {200, stream_of("Done."), "Content-Type: text/event-stream\r\n"};
            });
            OpenAIClient client(ModelEndpoint{server.url(), "m", ""});
            CHECK(client.context_window() == 8192 && client.keeps_thinking() == keeps);
            std::vector<ChatMessage> messages = {{"system", "sys", {}, ""}, {"user", "Check a.txt", {}, ""}};
            messages.push_back({"assistant", "", {{"c1", "read_file", R"({"path": "a.txt"})"}}, "", {}, "I should read a.txt."});
            messages.push_back({"tool", "alpha", {}, "c1"});
            client.complete(messages, {{"read_file", "Reads a file.", json::object()}}, nullptr, nullptr);
            CHECK(bodies.size() == 1);
            if (bodies.size() != 1) continue;
            const json& reply = bodies[0]["messages"][2];
            CHECK(reply["role"] == "assistant" && reply.contains("reasoning_content") == keeps && (!keeps || reply["reasoning_content"] == "I should read a.txt."));
            for (const json& message : bodies[0]["messages"]) CHECK(message["role"] == "assistant" || !message.contains("reasoning_content"));
        }
    }

    // A run keeps the thinking with the reply it led to, and sends it with the next step.
    Sandbox box;
    box.write("a.txt", "alpha\n");
    SessionStore store(box.home);
    const std::string root = Workspace(box.project.string()).root();
    for (const bool keeps : {true, false}) {
        Session session = store.create(root, Permission::ReadOnly);
        ThinkingModel model;
        model.keeps = keeps;
        ModelReply look = call("read_file", {{"path", "a.txt"}}), answer = say("It says alpha.");
        look.reasoning = "I should read a.txt.";
        answer.reasoning = "It says alpha.";
        model.replies = {look, answer};
        Agent(store, model, nullptr, quiet).run(session, "What does a.txt say?");
        CHECK(session.state == "Completed" && model.seen.size() == 2 && thoughts(model.seen[1]) == (keeps ? 1u : 0u) && thoughts(session.messages) == (keeps ? 2u : 0u));
        SessionStore::flush();
        CHECK(thoughts(store.reload(session.id).value_or(Session{}).messages) == (keeps ? 2u : 0u));
        // Either way the thread shows it.
        CHECK(std::count_if(session.turns.back().notes.begin(), session.turns.back().notes.end(), [](const auto& note) { return note.kind == "thinking"; }) == 2);
    }

    // At three quarters of the context the oldest thinking gives way: as little as brings the prompt under 60%.
    const auto long_session = [&](int steps, size_t thinking, size_t result) {
        Session session = store.create(root, Permission::ReadOnly);
        ScriptedModel first;
        first.replies = {say("Hello.")};
        Agent(store, first, nullptr, quiet).run(session, "start");
        for (int i = 0; i < steps; i++) {
            const std::string id = "old" + std::to_string(i);
            session.messages.push_back({"assistant", "", {{id, "read_file", json({{"path", "a.txt"}}).dump()}}, "", {}, std::string(thinking, 't')});
            session.messages.push_back({"tool", std::string(result, 'x'), {}, id});
        }
        session.messages.push_back({"assistant", "Read them all.", {}, ""});
        session.prompt_tokens = compaction::estimate_tokens(session.messages);
        return session;
    };
    const auto says = [](const Session& session, const char* line) {
        return std::count_if(session.turns.back().notes.begin(), session.turns.back().notes.end(), [&](const auto& note) { return note.text == line; });
    };
    {
        Session session = long_session(20, 4000, 200);
        const int before = session.prompt_tokens;
        ThinkingModel model;
        model.window = static_cast<int>(before / 0.8);
        model.replies = {say("Answer.")};
        Agent(store, model, nullptr, quiet).run(session, "next question");
        const size_t left = model.seen.empty() ? 0 : thoughts(model.seen[0]);
        CHECK(session.state == "Completed" && model.seen.size() == 1 && left > 1 && left < 20);
        if (!model.seen.empty()) {
            const int after = compaction::estimate_tokens(model.seen[0]);
            CHECK(after < model.window * 0.6 && after > model.window * 0.5);  // no more than it takes
            // What is left stands at the end, and no result was cleared.
            size_t seen = 0;
            for (auto message = model.seen[0].rbegin(); message != model.seen[0].rend() && seen < left; ++message) {
                if (message->role != "assistant" || message->tool_calls.empty()) continue;
                CHECK(!message->reasoning.empty());
                seen++;
            }
            CHECK(std::none_of(model.seen[0].begin(), model.seen[0].end(), [](const ChatMessage& message) { return starts_with(message.content, "[Cleared to save room"); }));
        }
        CHECK(says(session, compaction::kThinkingLine) == 1 && says(session, compaction::kClearedLine) == 0 && session.turns.back().cleared == 0 && session.compactions == 0);
    }
    // When that is not enough, old results are cleared as well. The newest thought stays.
    {
        Session session = long_session(20, 400, 4000);
        ThinkingModel model;
        model.window = static_cast<int>(session.prompt_tokens / 0.8);
        model.replies = {say("Answer.")};
        Agent(store, model, nullptr, quiet).run(session, "next question");
        CHECK(session.state == "Completed" && model.seen.size() == 1 && thoughts(model.seen[0]) == 1 && says(session, compaction::kClearedLine) == 1 && says(session, compaction::kThinkingLine) == 0);
    }
    // One thought can be longer than a small context. It goes before anything the model has to read.
    {
        Session session = long_session(1, 24000, 200);
        const std::vector<ChatMessage> before = session.messages;
        const prompt_size::Measure measure(session.messages, {}, compaction::estimate_tokens(session.messages), 0);
        CHECK(compaction::make_room(session, measure, compaction::estimate_tokens(session.messages) - 2000) && thoughts(session.messages) == 0);
        for (size_t index = 0; index < before.size(); index++) CHECK(session.messages[index].content == before[index].content);
    }
    CHECK(std::string(compaction::kThinkingLine) == "Cleared old thinking to make room");
}
