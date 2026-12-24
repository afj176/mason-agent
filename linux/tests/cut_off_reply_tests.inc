// A reply that stops in the middle of a tool call (docs/design/review-fixes.md §6): the call is not run, the complete
// ones before it are, and the model reads why.

namespace {
const std::string kCutWords = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts: for a long file, write the first part with write_file, then add the rest with edit_file.";
const std::string kCutChatWords = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts.";
/// A reply with calls of the tool-call channel, their arguments as the server sent them.
ModelReply native_calls(const std::vector<std::pair<std::string, std::string>>& calls, const std::string& finish) {
    ModelReply reply;
    for (const auto& [name, arguments] : calls) reply.tool_calls.push_back({"c" + std::to_string(reply.tool_calls.size()) + "_" + new_id().substr(0, 4), name, arguments});
    reply.finish_reason = finish;
    return reply;
}
ModelReply say_until(const std::string& text, const std::string& finish) {
    ModelReply reply = say(text);
    reply.finish_reason = finish;
    return reply;
}
/// A run with these replies in a new project: the session, the project and what the model was sent.
struct ReplyRun {
    Sandbox box;
    QwenModel model;
    Session session;
    explicit ReplyRun(std::deque<ModelReply> replies) {
        SessionStore store(box.home);
        session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        model.replies = std::move(replies);
        Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Write the server.");
    }
    bool wrote(const std::string& name) const { return fs::exists(box.project / name); }
    std::vector<std::string> states() const {
        std::vector<std::string> made;
        for (const Activity& activity : session.activities) made.push_back(activity.state);
        return made;
    }
    bool said(const std::string& text) const {
        return std::any_of(session.messages.begin(), session.messages.end(), [&](const ChatMessage& message) {
            return message.content.find(text) != std::string::npos || std::any_of(message.tool_calls.begin(), message.tool_calls.end(), [&](const ToolCall& call) { return call.arguments.find(text) != std::string::npos; });
        });
    }
};
}  // namespace

void test_cut_off_replies() {
    std::string full = "import http.server\n";
    for (int line = 0; line < 60; line++) full += "print(\"starting " + std::to_string(line) + "\")\n";
    const std::string arguments = "{\"path\":\"server.py\",\"content\":" + json(full).dump() + "}";
    const std::string half = arguments.substr(0, arguments.size() * 6 / 10), small = R"({"path":"a.txt","content":"one\n"})";
    const std::string named = "{\"name\":\"write_file\",\"arguments\":" + half;
    const auto in_time = [&](const std::string& how, ModelReply cut) {
        ReplyRun run({std::move(cut), native_calls({{"write_file", arguments}}, "tool_calls"), say("Done.")});
        const bool right = run.session.state == "Completed" && run.model.seen.size() == 3 && run.wrote("server.py") && run.box.read("server.py") == full && run.states() == std::vector<std::string>{"failed", "completed"} &&
                           run.session.activities[0].tool == "write_file" && run.session.activities[0].result == kCutWords && run.model.seen[1].back().role == "tool" && run.model.seen[1].back().content.find(kCutWords) != std::string::npos &&
                           std::none_of(run.model.seen[1].begin(), run.model.seen[1].end(), [](const ChatMessage& message) { return message.content.find("starting 3") != std::string::npos; });
        if (!right) std::cerr << "  " << how << ": " << run.session.state << ", " << join(run.states(), " ") << "\n";
        CHECK(right);
        // What the server gets of the call is valid JSON.
        for (const ChatMessage& message : run.session.messages) {
            for (const ToolCall& call : message.tool_calls) CHECK(json::accept(call.arguments));
        }
    };
    for (const std::string finish : {"length", "stop", ""}) {
        in_time("a call of the tool-call channel, " + finish, native_calls({{"write_file", half}}, finish));
        in_time("a call between markers, " + finish, say_until("I'll write it.\n<tool_call>\n" + named, finish));
        in_time("a call in a code block, " + finish, say_until("```json\n" + named, finish));
        in_time("a function block, " + finish, say_until("<tool_call>\n<function=write_file>\n<parameter=path>\nserver.py\n</parameter>\n<parameter=content>\n" + full.substr(0, full.size() / 2), finish));
        in_time("a function block without markers, " + finish, say_until("<function=write_file>\n<parameter=path>\nserver.py\n</parameter>\n<parameter=content>\n" + full.substr(0, full.size() / 2), finish));
        in_time("a call in the JSON fallback, " + finish, say_until("{\"version\":2,\"message\":\"Writing it.\",\"tools\":[" + named, finish));
    }

    // Only brackets missing: closed and run, unless the reply stopped at its length limit.
    for (const std::string& written : {small.substr(0, small.size() - 1), small}) {
        for (const std::string finish : {"tool_calls", "length"}) {
            ReplyRun run({native_calls({{"write_file", written}}, finish), say("Done.")});
            CHECK(run.session.state == "Completed" && run.wrote("a.txt") == (written == small || finish == "tool_calls"));
        }
    }

    // Complete calls before it are run, and nothing after it.
    const std::string call = "{\"name\":\"write_file\",\"arguments\":" + small + "}";
    for (ModelReply& reply : std::vector<ModelReply>{native_calls({{"write_file", small}, {"write_file", half}}, "length"), say_until("<tool_call>\n" + call + "\n</tool_call>\n<tool_call>\n" + named, "length"),
                                                     say_until("[TOOL_CALLS][" + call + "," + named, "length"), say_until("{\"version\":2,\"message\":\"Two files.\",\"tools\":[" + call + "," + named, "length")}) {
        ReplyRun run({reply, say("Stopped there.")});
        CHECK(run.session.state == "Completed" && run.wrote("a.txt") && !run.wrote("server.py") && run.states() == (std::vector<std::string>{"completed", "failed"}));
    }
    ReplyRun after({native_calls({{"write_file", half}, {"write_file", small}}, "tool_calls"), say("Stopped there.")});
    CHECK(after.session.state == "Completed" && after.states() == std::vector<std::string>{"failed"} && !after.wrote("a.txt") && after.model.seen[1].back().content == Agent::kNotRunInBatch);
    // A call without arguments is complete once another one follows it.
    ReplyRun bare({native_calls({{"list_files", ""}, {"list_files", ""}}, "length"), say("Stopped there.")});
    CHECK(bare.states() == (std::vector<std::string>{"completed", "failed"}));

    // Cut before the tool's name arrived: the model reads the same words.
    for (const std::string begun : {"<tool_call>\n{\"name\": \"write_f", "I'll write it.\n<tool_call>", "{\"version\":2,\"message\":\"Writing it.\",\"tools\":[{\"na"}) {
        ReplyRun run({say_until(begun, "length"), say("In smaller parts, then.")});
        CHECK(run.session.state == "Completed" && run.session.activities.empty() && run.model.seen.size() == 2 && run.model.seen[1].back().role == "user" && run.model.seen[1].back().content == kCutWords);
    }
    // An answer that was cut is still an answer: its words are shown, in the JSON fallback too.
    for (const std::string cut : {"The server listens on port 8000 and", "{\"version\":2,\"message\":\"The server listens on port 8000 and"}) {
        ReplyRun run({say_until(cut, "length")});
        CHECK(run.session.state == "Completed" && run.session.turns.back().answer == std::string("The server listens on port 8000 and\n\n") + Agent::kSummaryCutShort);
    }
}

/// The same from the server's stream, and in Chat.
void test_cut_off_streams() {
    const auto event = [](const json& delta, const json& finish) { return "data: " + json{{"choices", json::array({{{"index", 0}, {"delta", delta}, {"finish_reason", finish}}})}}.dump() + "\n\n"; };
    std::vector<std::string> bodies;
    FakeHttp server(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
        if (!starts_with(request, "POST /v1/chat")) return {404, "{}", ""};
        bodies.push_back(request.substr(request.find("\r\n\r\n") + 4));
        if (bodies.size() > 1) return {200, event({{"content", "I could not search."}}, "stop") + "data: [DONE]\n\n", ""};
        const json call = {{"index", 0}, {"id", "c1"}, {"type", "function"}, {"function", {{"name", "web_search"}, {"arguments", "{\"query\":\"mason ag"}}}};
        return {200, event({{"tool_calls", json::array({call})}}, nullptr) + event(json::object(), "length") + "data: [DONE]\n\n", ""};
    });
    Sandbox box;
    network_settings::set_computer(box.home, "ask");
    ChatStore store(box.home);
    ChatConversation conversation = store.create();
    OpenAIClient client({server.url(), "m", ""});
    int asked = 0;
    std::vector<Activity> steps;
    ChatTools tools;
    tools.home = box.home;
    tools.calls_tools = true;
    tools.approve = [&](const ApprovalRequest&) { asked++; return ChatAnswer::No; };
    tools.step = [&](const Activity& step) { if (step.state != "running") steps.push_back(step); };
    chat::send(conversation, "Look it up.", {}, client, store, nullptr, nullptr, &tools);
    CHECK(asked == 0 && steps.size() == 1 && steps[0].tool == "web_search" && steps[0].state == "failed" && steps[0].result == kCutChatWords && ends_with(steps[0].subject, "not run · the reply was cut off"));
    CHECK(conversation.messages.back().content == "I could not search." && bodies.size() == 2);
    const json sent = bodies.size() == 2 ? json::parse(bodies[1]) : json({{"messages", json::array({json::object()})}});
    CHECK(sent["messages"].back().value("content", "") == kCutChatWords);
}
