// What a run does when the model's reply is empty or is an error, and when no summary comes (docs/design/review-fixes.md
// §7). Nothing here ends as completed without an answer.
#include "chat_context.hpp"

namespace {
/// One event of a reply's stream, and a whole reply as a server sends it.
std::string stream_event(const json& delta, const json& finish = nullptr) { return "data: " + json{{"choices", json::array({{{"index", 0}, {"delta", delta}, {"finish_reason", finish}}})}}.dump() + "\n\n"; }
std::string stream_of(const std::string& text) { return stream_event({{"content", text}}) + stream_event(json::object(), "stop") + "data: [DONE]\n\n"; }
/// A model server that answers each chat request with the next of these, and the last one from then on.
struct ScriptedServer {
    std::vector<std::tuple<int, std::string, std::string>> replies;
    std::atomic<size_t> asked{0};
    FakeHttp http;
    explicit ScriptedServer(std::vector<std::tuple<int, std::string, std::string>> given)
        : replies(std::move(given)), http(nullptr, [this](const std::string& request) -> std::tuple<int, std::string, std::string> {
              if (!starts_with(request, "POST /v1/chat")) return {404, "{}", ""};
              const size_t number = asked++;
              return replies[std::min(number, replies.size() - 1)];
          }) {}
    ModelEndpoint endpoint() const { return {http.url(), "m", ""}; }
};
/// A model that sums up as it is told to: each text in turn, and the last one from then on.
struct SummaryModel : ScriptedModel {
    std::vector<std::string> summaries;
    size_t asked = 0;
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override {
        if (request_purpose() == "digest") return say(summaries[std::min(asked++, summaries.size() - 1)]);
        return ScriptedModel::complete(messages, tools, on_text, cancel);
    }
};
}  // namespace

void test_empty_replies() {
    const auto never = [](const ApprovalRequest&) { return false; };
    const auto quiet = [](const AgentEvent&) {};
    const auto thinking = [](const std::string& finish) {
        ModelReply reply;
        reply.reasoning = "I should answer now.";
        reply.finish_reason = finish;
        return reply;
    };
    Sandbox box;
    box.write("a.txt", "alpha\n");
    SessionStore store(box.home);
    const std::string root = Workspace(box.project.string()).root();
    for (const ModelReply& empty : {say(""), thinking("stop"), thinking("length"), say(" \n"), say("{\"version\":2,\"message\":\" \",\"tools\":[]}")}) {
        // Asked again with the reason, up to two times.
        Session session = store.create(root);
        ScriptedModel model;
        model.replies = {empty, empty, say("It says alpha.")};
        Agent(store, model, never, quiet).run(session, "What does a.txt say?");
        CHECK(session.state == "Completed" && session.turns.back().answer == "It says alpha." && model.seen.size() == 3);
        CHECK(model.seen.size() == 3 && model.seen[1].back().role == "user" && model.seen[1].back().content == "Your reply was empty. Continue the request with a tool call, or answer in plain text." && model.seen[2].back().content == model.seen[1].back().content);
        // The third in a row pauses the run; Continue asks again.
        Session silent = store.create(root);
        ScriptedModel mute;
        mute.replies = {empty, empty, empty, say("It says alpha.")};
        Agent agent(store, mute, never, quiet);
        agent.run(silent, "What does a.txt say?");
        CHECK(silent.state == "Stopped" && mute.seen.size() == 3 && silent.ending && silent.ending->code == "empty_reply" && silent.detail == "The model sent an empty reply three times." && silent.turns.back().answer.empty());
        agent.run(silent, Agent::kContinue);
        CHECK(silent.state == "Completed" && silent.turns.size() == 1 && silent.turns.back().answer == "It says alpha." && mute.seen.size() == 4);
    }
    // Only empty replies in a row count.
    Session between = store.create(root);
    ScriptedModel mixed;
    mixed.replies = {say(""), say(""), call("read_file", {{"path", "a.txt"}}), say(""), say(""), say("It says alpha.")};
    Agent(store, mixed, never, quiet).run(between, "What does a.txt say?");
    CHECK(between.state == "Completed" && mixed.seen.size() == 6);

    CHECK(ending_style("empty_reply") && ending_style("empty_reply")->glyph == "⏸" && ending_style("empty_reply")->tone == "warning" && ending_style("empty_reply")->headline == "Paused: the model sent no answer" && ending_style("empty_reply")->cause == "model");
    CHECK(resumable_ending("empty_reply") && ending_hint("empty_reply") == "Type /continue to ask again, or choose another model with /model." && ending_hint("empty_reply", false) == "Continue asks again, or choose another model.");
    CHECK(helpers::stopped_because("empty_reply") == "empty replies");
}

/// An error the model's server sends is shown with the server's own words.
void test_server_words() {
    const std::string own = "Failed to parse tool call arguments as JSON";
    const json error = {{"code", 500}, {"message", own}, {"type", "server_error"}};
    Sandbox box;
    SessionStore store(box.home);
    const std::string root = Workspace(box.project.string()).root();
    const auto detail_of = [&](std::tuple<int, std::string, std::string> reply) {
        ScriptedServer server({std::move(reply)});
        OpenAIClient client(server.endpoint());
        Session session = store.create(root);
        Agent(store, client, nullptr, [](const AgentEvent&) {}).run(session, "What does a.txt say?");
        CHECK(session.state == "Failed");
        return session.detail;
    };
    for (const std::string& stream : {stream_event({{"content", "Let me"}}) + "data: " + json{{"error", error}}.dump() + "\n\n", "data: " + json{{"error", own}}.dump() + "\n\n", "data: " + error.dump() + "\n\n", stream_event({{"content", "Let me"}}) + "error: " + error.dump() + "\n\n"}) {
        CHECK(detail_of({200, stream, ""}) == "The model server reported: " + own);
    }
    CHECK(detail_of({400, json{{"error", {{"code", 400}, {"message", "the request exceeds the available context size"}, {"type", "invalid_request_error"}}}}.dump(), ""}) == "The model server returned HTTP 400. the request exceeds the available context size");
    CHECK(detail_of({404, json{{"error", "model 'x' not found"}}.dump(), ""}) == "The model server returned HTTP 404. model 'x' not found");
    CHECK(detail_of({404, "model 'x' not found\n", ""}) == "The model server returned HTTP 404. model 'x' not found");
    CHECK(detail_of({403, "<html><body>Forbidden</body></html>", ""}) == "The model server returned HTTP 403.");
    CHECK(detail_of({404, "", ""}) == "The model server returned HTTP 404.");
    // An event that is not part of the reply is passed over.
    ScriptedServer pinged({{200, "data: {\"type\":\"ping\"}\n\n: comment\n\ndata: {\"error\":null}\n\n" + stream_of("Hello."), ""}});
    OpenAIClient client(pinged.endpoint());
    CHECK(client.complete({{"user", "Hello.", {}, ""}}, {}, nullptr, nullptr).text == "Hello.");
    // What the server says about tools beside its words still counts as refusing them.
    ScriptedServer refuses({{400, json{{"error", {{"message", "Unsupported parameter"}, {"param", "functions"}}}}.dump(), ""}});
    OpenAIClient older(refuses.endpoint());
    try {
        older.complete({{"user", "Hello.", {}, ""}}, {}, nullptr, nullptr);
        CHECK(false);
    } catch (const ModelUnavailable& refused) {
        CHECK(chat::refuses_tools(refused) && std::string(refused.what()) == "The model server returned HTTP 400. Unsupported parameter");
    }
}

/// A summary that comes back empty is asked for once more; then the conversation goes on as it is while it fits.
void test_empty_summaries() {
    const auto never = [](const ApprovalRequest&) { return false; };
    Sandbox box;
    std::string text;
    for (int line = 0; line < 400; line++) text += "alpha " + std::to_string(line) + " " + std::string(40, 'a') + "\n";
    box.write("a.txt", text);
    SessionStore store(box.home);
    const std::string root = Workspace(box.project.string()).root();
    // Eight steps in a window of 10,000 tokens; the prompt takes this many of them from the first step on, and each step
    // reads this many lines.
    const auto run = [&](SummaryModel& model, int used, int growth, int limit = 4) {
        Session session = store.create(root);
        model.window = 10000;
        for (int step = 0; step < 8; step++) {
            ModelReply reply = call("read_file", {{"path", "a.txt"}, {"offset", step * 20 + 1}, {"limit", limit}});
            reply.prompt_tokens = used + step * growth;
            model.replies.push_back(reply);
        }
        model.replies.push_back(say("Done."));
        Agent(store, model, never, [](const AgentEvent&) {}).run(session, "Read it.");
        CHECK(session.state == "Completed");
        return session;
    };
    const auto lines = [](const Session& session, const std::string& text) {
        return std::count_if(session.turns.back().notes.begin(), session.turns.back().notes.end(), [&](const TurnNote& note) { return starts_with(note.text, text); });
    };
    SummaryModel once;
    once.summaries = {"", "## Request\nRead it."};
    const Session recovered = run(once, 8000, 0);
    CHECK(once.asked >= 2 && recovered.compactions >= 1 && lines(recovered, compaction::kNotShortened) == 0);
    SummaryModel empty;
    empty.summaries = {""};
    const Session whole = run(empty, 8000, 0);
    CHECK(empty.asked == 2 && whole.compactions == 0 && whole.archived.empty() && lines(whole, compaction::kNotShortened) == 1 && lines(whole, compaction::kLineLabel) == 0);
    // Asked again once the conversation has grown.
    SummaryModel grows;
    grows.summaries = {""};
    const Session grown = run(grows, 7600, 150);
    CHECK(grows.asked == 4 && lines(grown, compaction::kNotShortened) == 2);
    // When it no longer fits, the newest steps are kept.
    SummaryModel full;
    full.summaries = {""};
    const Session kept = run(full, 500, 1300, 100);
    CHECK(!kept.archived.empty() && std::any_of(kept.messages.begin(), kept.messages.end(), [](const ChatMessage& message) { return compaction::carries_summary(message.content); }));

    // Chat asks for one once, and the message is answered without it.
    ChatStore chats(box.home);
    for (const bool longer : {false, true}) {
        ChatConversation conversation = chats.create();
        SummaryModel model;
        model.window = 10000;
        model.summaries = {""};
        for (int i = 0; i < 9; i++) {
            ModelReply reply = say("Answer " + std::to_string(i));
            reply.prompt_tokens = i < 7 ? 100 : longer ? 9500 : 8000;
            model.replies.push_back(reply);
            chat::send(conversation, "Question " + std::to_string(i) + " " + std::string(longer ? 3000 : 1000, 'q'), {}, model, chats, nullptr);
        }
        CHECK(model.asked == 1 && conversation.messages.back().content == "Answer 8" && conversation.messages.size() == 19 && conversation.notice == ChatContext::kNoSummary);
    }
}
