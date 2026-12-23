// A conversation goes on whatever the size of the model's context: it is shortened when the next prompt reaches 75% of it
// (docs/design/review-fixes.md §9), and a message that fits by itself is always sent.

namespace {
/// A model with a small context. It counts what it is sent, as a server does, and refuses what does not fit.
struct CountingModel : ScriptedModel {
    size_t answer = 2800;  ///< Characters of each answer.
    int answered = 0, summaries = 0, refused = 0;
    int fixed = 0;  ///< What each prompt of a run holds beside its messages and tools.
    std::vector<int> prompts;
    double per = 4;  ///< Characters a token.
    bool counts = true, sums_up = true;
    CountingModel(int tokens) { window = tokens; }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>& on_text, const CancelToken& cancel) override {
        size_t characters = 1000;  // the template
        for (const ChatMessage& message : messages) {
            characters += message.content.size() + 20;
            for (const ToolCall& call : message.tool_calls) characters += call.name.size() + call.arguments.size() + 40;
        }
        for (const ToolSpec& tool : tools) characters += tool.name.size() + tool.description.size() + tool.parameters.dump().size() + 40;
        const bool digest = starts_with(messages.front().content, "You condense a coding session");
        const int prompt = static_cast<int>(static_cast<double>(characters) / per) + (digest ? 0 : fixed);
        if (prompt + 100 > window) {
            refused++;
            throw ModelUnavailable("The model server returned HTTP 400. the request exceeds the available context size", 400);
        }
        ModelReply reply;
        if (!digest) prompts.push_back(prompt);
        if (digest) {
            summaries++;
            reply = say(sums_up ? "## Request\nThe launch is on 14 May.\n" + std::string(1500, 's') : "");
        } else if (replies.empty()) {
            seen.push_back(messages);
            reply = say("Answer " + std::to_string(++answered) + ". " + std::string(answer, 'a'));
        } else {
            reply = ScriptedModel::complete(messages, tools, on_text, cancel);
        }
        reply.prompt_tokens = counts ? prompt : 0;
        return reply;
    }
};
}  // namespace

void test_long_chat() {
    Sandbox box;
    ChatStore chats(box.home);
    const auto send = [&](ChatConversation& chat, ChatModel& model, const std::string& text) {
        try {
            chat::send(chat, text, {}, model, chats, nullptr);
            return true;
        } catch (const ModelUnavailable&) {
            return false;
        }
    };
    struct Case { int window; size_t question, answer; bool counts, sums_up; };
    for (const Case& given : {Case{8192, 200, 2800, true, true}, Case{8192, 6000, 6000, true, true}, Case{4096, 100, 800, true, true}, Case{8192, 200, 2800, false, true}, Case{8192, 3000, 2800, true, false}}) {
        ChatConversation chat = chats.create();
        CountingModel model(given.window);
        model.answer = given.answer;
        model.counts = given.counts;
        model.sums_up = given.sums_up;
        int sent = 0;
        for (int number = 1; number <= 20; number++) sent += send(chat, model, "Question " + std::to_string(number) + " " + std::string(given.question, 'q'));
        const bool right = sent == 20 && model.answered == 20 && model.refused == 0 && model.summaries > 0 && !chat.archived.empty();
        if (!right) std::cerr << "  " << given.window << " tokens, questions of " << given.question << ": " << sent << " of 20 answered, " << model.refused << " refused, " << model.summaries << " summaries\n";
        CHECK(right);
        // What is newest goes along word for word, and the summary stands before it.
        const std::vector<ChatMessage>& last = model.seen.back();
        CHECK(last.back().content.find("Question 20 ") != std::string::npos && last.back().content.size() >= given.question);
        CHECK(!given.sums_up || std::any_of(last.begin(), last.end(), [](const ChatMessage& message) { return message.content.find("The launch is on 14 May.") != std::string::npos; }));
    }

    // A long message in a chat that is half full, and one that fits no context: the message after it is answered.
    ChatConversation chat = chats.create();
    CountingModel model(8192);
    for (int number = 1; number <= 4; number++) CHECK(send(chat, model, "Question " + std::to_string(number)));
    CHECK(send(chat, model, "Read this: " + std::string(18000, 'r')) && model.refused == 0);
    CHECK(!send(chat, model, "And this: " + std::string(40000, 'r')) && model.refused == 1);
    CHECK(send(chat, model, "Never mind. What is next?") && model.refused == 1 && model.seen.back().back().content.find("And this") == std::string::npos);
    CHECK(std::any_of(chat.archived.begin(), chat.archived.end(), [](const ChatMessage& message) { return starts_with(message.content, "And this: "); }));
    // The same as the first message of a chat. A question that fits is still joined by the next one.
    ChatConversation fresh = chats.create();
    CHECK(!send(fresh, model, std::string(40000, 'r')) && send(fresh, model, "Hello?"));
    fresh.messages.push_back({"user", "Stopped before it was answered.", {}, ""});
    CHECK(send(fresh, model, "And this one?") && model.seen.back().back().content == "Stopped before it was answered.\n\nAnd this one?");
}

/// A run counts what its last step read before it sends the next prompt: several files at once fill a small context.
void test_long_run_in_small_context() {
    Sandbox box;
    std::string text;
    for (int line = 0; line < 6000; line++) text += "line " + std::to_string(line) + " " + std::string(50, 'x') + "\n";
    box.write("a.txt", text);
    for (const bool sums_up : {true, false}) {
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root());
        CountingModel model(32768);
        model.sums_up = sums_up;
        model.answer = 5;
        for (int step = 0; step < 6; step++) {
            ModelReply reply;
            for (int part = 0; part < 4; part++) reply.tool_calls.push_back({"call_" + std::to_string(step * 4 + part), "read_file", json{{"path", "a.txt"}, {"offset", (step * 4 + part) * 240 + 1}, {"limit", 240}}.dump()});
            model.replies.push_back(reply);
        }
        Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Read it.");
        const bool right = session.state == "Completed" && model.refused == 0 && session.activities.size() == 24 && !session.archived.empty();
        if (!right) std::cerr << "  " << session.state << ": " << session.detail << " after " << session.activities.size() << " steps, " << model.refused << " refused\n";
        CHECK(right);
    }

    // One reply that reads more than the whole context holds: the newest results are there, and the others can be read again.
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root());
    CountingModel model(32768);
    model.answer = 5;
    ModelReply many;
    for (int part = 0; part < 12; part++) many.tool_calls.push_back({"call_" + std::to_string(part), "read_file", json{{"path", "a.txt"}, {"offset", part * 240 + 1}, {"limit", 240}}.dump()});
    model.replies = {many, call("read_file", {{"path", "a.txt"}, {"offset", 1}, {"limit", 240}})};
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Read it.");
    CHECK(session.state == "Completed" && model.refused == 0 && session.activities.size() == 13);
    const std::vector<ChatMessage>& second = model.seen.at(1);
    CHECK(second.back().content.find("line 2640 ") != std::string::npos && std::any_of(second.begin(), second.end(), [](const ChatMessage& message) { return starts_with(message.content, "[Cleared to save room: read_file a.txt"); }));
    CHECK(model.seen.back().back().content.find("line 0 ") != std::string::npos);
}

namespace {
/// A session that has read this many files of this size.
Session read_before(SessionStore& store, const std::string& root, int files, size_t size) {
    Session session = store.create(root);
    session.messages = {{"system", "Rules.", {}, ""}, {"user", "Read the modules.", {}, ""}};
    for (int index = 0; index < files; index++) {
        const std::string number = std::to_string(index);
        session.messages.push_back({"assistant", "", {{"c" + number, "read_file", json{{"path", "module" + number + ".py"}}.dump()}}, ""});
        session.messages.push_back({"tool", "1\tmodule " + number + "\n" + std::string(size, 'm'), {}, "c" + number});
    }
    session.messages.push_back({"assistant", "Read.", {}, ""});
    Turn turn;
    turn.request = "Read the modules.";
    turn.answer = "Read.";
    session.turns.push_back(turn);
    session.state = "Completed";
    return session;
}
size_t cleared_results(const Session& session) {
    return static_cast<size_t>(std::count_if(session.messages.begin(), session.messages.end(), [](const ChatMessage& message) { return starts_with(message.content, "[Cleared to save room: "); }));
}
}  // namespace

/// A session goes on in a context smaller than the one its last step was made in, and after a request that fits none.
void test_smaller_context() {
    Sandbox box;
    const std::string root = Workspace(box.project.string()).root();
    SessionStore store(box.home);
    const auto quiet = [](const AgentEvent&) {};
    std::string text;
    for (int line = 0; line < 2000; line++) text += "value_" + std::to_string(line) + " = " + std::to_string(line * 7 % 1000) + "\n";
    box.write("long.txt", text);
    // What a prompt holds beside what is said.
    CountingModel probe(262144);
    Session empty = store.create(root);
    Agent(store, probe, nullptr, quiet).run(empty, "Hello.");
    const int beside = probe.prompts.at(0);

    // The newest result alone is too long: it gives up its middle.
    {
        Session session = store.create(root);
        CountingModel large(262144), small(beside + 5000);
        small.answer = 5;
        large.replies = {call("read_file", {{"path", "long.txt"}})};
        Agent paused(store, large, nullptr, quiet);
        paused.action_limit = 1;
        paused.run(session, "Read the file.");
        CHECK(session.ending && session.ending->code == "step_limit" && session.messages.back().content.size() > 25000);
        Agent(store, small, nullptr, quiet).run(session, Agent::kContinue);
        const auto result = std::find_if(session.messages.begin(), session.messages.end(), [](const ChatMessage& message) { return message.role == "tool"; });
        const bool right = session.state == "Completed" && small.refused == 0 && small.summaries == 0 && result != session.messages.end();
        if (!right) std::cerr << "  " << session.state << ": " << session.detail << ", " << small.refused << " refused, " << beside << " tokens beside the messages\n";
        CHECK(right);
        const std::string read = right ? result->content : "";
        CHECK(read.find("value_1 ") != std::string::npos && read.find(" characters left out of the middle to fit the model's context. Read a smaller range") != std::string::npos);
        CHECK(read.size() > 2000 && read.size() < result_budget::characters(small.window) + 200);
    }

    // A request that fits no context is turned down with the server's words, once, and does not stop the next ones.
    for (const bool sums_up : {true, false}) {
        Session session = store.create(root);
        CountingModel model(beside + 4000);
        model.answer = 5;
        model.sums_up = sums_up;
        session.references = {"long.txt"};
        Agent(store, model, nullptr, quiet).run(session, "Read this.");
        session.references.clear();
        CHECK(session.state != "Completed" && session.detail.find("exceeds the available context size") != std::string::npos && model.refused == 1);
        for (const std::string& next : {std::string("Never mind. What is in long.txt?"), std::string("And now?")}) {
            Agent(store, model, nullptr, quiet).run(session, next);
            const bool right = session.state == "Completed" && model.refused == 1 && model.seen.back().back().content.find(next) != std::string::npos;
            if (!right) std::cerr << "  " << (sums_up ? "with" : "without") << " a summary, \"" << next << "\": " << session.state << ": " << session.detail << ", " << model.refused << " refused\n";
            CHECK(right);
        }
        CHECK(std::any_of(session.archived.begin(), session.archived.end(), [](const ChatMessage& message) { return starts_with(message.content, "Read this.") && message.content.find("value_1999 ") != std::string::npos; }));
    }

    // Rules and tools alone fill most of this context, so no summary brings it under three quarters: not one at every step.
    {
        Session session = store.create(root);
        CountingModel model(40000);
        model.fixed = 32000 - beside;
        model.answer = 5;
        for (int step = 0; step < 14; step++) model.replies.push_back(call("read_file", {{"path", "long.txt"}, {"offset", step + 1}, {"limit", 1}}));
        Agent(store, model, nullptr, quiet).run(session, "Read it line by line.");
        CHECK(session.state == "Completed" && session.activities.size() == 14);
        if (model.summaries > 2) std::cerr << "  " << model.summaries << " summaries in " << model.prompts.size() << " steps\n";
        CHECK(model.summaries <= 2);
    }

    // No summary came and the conversation still has room: it goes on whole, with every result as it was.
    {
        Session session = read_before(store, root, 10, 4000);
        session.prompt_tokens = beside + 10000;
        CountingModel model((beside + 10000) * 10 / 8);
        model.sums_up = false;
        model.answer = 5;
        Agent(store, model, nullptr, quiet).run(session, "Go on.");
        const auto& notes = session.turns.back().notes;
        CHECK(session.state == "Completed" && cleared_results(session) == 0 && std::any_of(notes.begin(), notes.end(), [](const auto& note) { return note.text == compaction::kNotShortened; }));
    }

    // A session that grew in a large context goes on in a small one, after 64 requests for a summary at most.
    {
        Session session = store.create(root);
        session.messages = {{"system", "Rules.", {}, ""}};
        for (int number = 0; number < 400; number++) {
            session.messages.push_back({"user", "Question " + std::to_string(number) + " " + std::string(3900, 'q'), {}, ""});
            session.messages.push_back({"assistant", "Answer " + std::to_string(number) + " " + std::string(3900, 'a'), {}, ""});
        }
        CountingModel model(beside + 6000);
        model.answer = 5;
        Agent(store, model, nullptr, quiet).run(session, "Go on.");
        const bool right = session.state == "Completed" && model.refused == 0 && model.summaries > 1 && model.summaries <= 64;
        if (!right) std::cerr << "  " << session.state << ": " << session.detail << ", " << model.summaries << " summaries, " << model.refused << " refused\n";
        CHECK(right);
    }
}

/// What the model has not answered yet stays as it is while the rest is shortened, or it would have to ask for it again.
void test_unanswered_results() {
    Sandbox box;
    const std::string root = Workspace(box.project.string()).root();
    SessionStore store(box.home);
    const auto quiet = [](const AgentEvent&) {};
    std::string text;
    for (int line = 0; line < 3000; line++) text += "value_" + std::to_string(line) + " = " + std::to_string(line * 7 % 1000) + "\n";
    box.write("long.txt", text);
    CountingModel probe(262144);
    Session empty = store.create(root);
    Agent(store, probe, nullptr, quiet).run(empty, "Hello.");
    const int beside = probe.prompts.at(0);
    const auto results = [](const std::vector<ChatMessage>& sent) {
        std::vector<std::string> found;
        for (const ChatMessage& message : sent) {
            if (message.role == "tool") found.push_back(message.content);
        }
        return found;
    };
    /// A run that stopped at its step limit after it read a file, in a context large enough for anything.
    const auto paused = [&](int files) {
        Session session = read_before(store, root, files, 2000);
        CountingModel large(262144);
        large.replies = {call("read_file", {{"path", "long.txt"}})};
        Agent agent(store, large, nullptr, quiet);
        agent.action_limit = 1;
        agent.run(session, "Read the file.");
        CHECK(session.ending && session.ending->code == "step_limit" && session.messages.back().role == "tool" && session.messages.back().content.size() > 25000);
        return session;
    };

    // One reply that reads twelve files: together they fill 83% of the context, and all are there when the model answers.
    {
        Session session = store.create(root);
        ModelReply many;
        for (int part = 0; part < 12; part++) many.tool_calls.push_back({"call_" + std::to_string(part), "read_file", json{{"path", "long.txt"}, {"offset", part * 100 + 1}, {"limit", 100}}.dump()});
        CountingModel measured(262144);
        measured.answer = 5;
        measured.replies = {many};
        Agent(store, measured, nullptr, quiet).run(session, "Read it.");
        const int whole = measured.prompts.at(1);
        Session again = store.create(root);
        CountingModel model(whole * 100 / 83);
        model.answer = 5;
        model.replies = {many};
        Agent(store, model, nullptr, quiet).run(again, "Read it.");
        const std::vector<std::string> read = results(model.seen.at(1));
        const bool right = again.state == "Completed" && read.size() == 12 && std::none_of(read.begin(), read.end(), [](const std::string& result) { return starts_with(result, "[Cleared"); });
        if (!right) std::cerr << "  " << again.state << ": " << again.detail << ", " << read.size() << " results, " << cleared_results(again) << " cleared, " << whole << " of " << model.window << " tokens\n";
        CHECK(right);
    }
    // Ten files that are more than the context holds: the oldest are left out, and as many of the newest stay as fit.
    {
        ModelReply many;
        for (int part = 0; part < 10; part++) many.tool_calls.push_back({"call_" + std::to_string(part), "read_file", json{{"path", "long.txt"}, {"offset", part * 200 + 1}, {"limit", 200}}.dump()});
        const auto read_all = [&](CountingModel& model) {
            Session session = store.create(root);
            model.answer = 5;
            model.replies = {many};
            Agent(store, model, nullptr, quiet).run(session, "Read it.");
            CHECK(session.state == "Completed" && model.refused == 0);
            return results(model.seen.at(1));
        };
        CountingModel measured(262144);
        const std::vector<std::string> whole = read_all(measured);
        CountingModel model(measured.prompts.at(1) * 100 / 110);
        const std::vector<std::string> read = read_all(model);
        const auto left_out = [](const std::string& result) { return starts_with(result, "[Cleared"); };
        const auto stay = std::count_if(read.begin(), read.end(), [&](const std::string& result) { return !left_out(result); });
        const int one = static_cast<int>((whole.at(0).size() - read.at(0).size()) / 4);
        const bool right = read.size() == 10 && left_out(read.at(0)) && std::is_partitioned(read.begin(), read.end(), left_out) && read.back() == whole.back() && model.prompts.at(1) + one > model.window * 7 / 8;
        if (!right) std::cerr << "  " << stay << " of 10 stay: " << model.prompts.at(1) << " of " << model.window << " tokens, one takes " << one << "\n";
        CHECK(right);
    }
    // A paused run goes on in a context where its last result takes more than a third: the older steps give way, it does not.
    {
        Session session = paused(6);
        const std::string last = session.messages.back().content;
        CountingModel model((beside + 11000) * 100 / 88);
        model.answer = 5;
        Agent(store, model, nullptr, quiet).run(session, Agent::kContinue);
        const std::vector<std::string> read = results(model.seen.at(0));
        const bool right = session.state == "Completed" && model.summaries == 1 && model.refused == 0 && !read.empty() && read.back() == last;
        if (!right) std::cerr << "  " << session.state << ": " << session.detail << ", " << read.size() << " results, " << model.summaries << " summaries, " << model.refused << " refused, " << model.window << " tokens\n";
        CHECK(right);
    }
    // A request that fits no context, sent while the last result was still unread: the next one is answered.
    {
        Session session = paused(0);
        CountingModel model(beside + 5000);
        model.answer = 5;
        session.references = {"long.txt"};
        Agent(store, model, nullptr, quiet).run(session, "Read this.");
        session.references.clear();
        CHECK(session.state != "Completed" && session.detail.find("exceeds the available context size") != std::string::npos && model.refused == 1);
        Agent(store, model, nullptr, quiet).run(session, "Never mind. What is in long.txt?");
        const bool right = session.state == "Completed" && model.refused == 1 && model.seen.back().back().content.find("Never mind.") != std::string::npos;
        if (!right) std::cerr << "  " << session.state << ": " << session.detail << ", " << model.refused << " refused\n";
        CHECK(right);
    }

    // What counts as unanswered: from the calls whose results no reply followed, else from the request.
    Session session;
    const auto waiting = [&](const std::vector<ChatMessage>& messages, std::ptrdiff_t request) {
        session.messages = {{"system", "Rules.", {}, ""}};
        session.messages.insert(session.messages.end(), messages.begin(), messages.end());
        session.turns.assign(1, Turn());
        session.turns.back().first_message = request;
        return compaction::unanswered(session);
    };
    const ChatMessage user{"user", "Go on.", {}, ""}, answer{"assistant", "Done.", {}, ""}, nothing{"assistant", " \n", {}, ""}, result{"tool", "1", {}, "a"};
    const ChatMessage calls{"assistant", "", {{"a", "read_file", "{}"}, {"b", "read_file", "{}"}}, ""};
    CHECK(waiting({user}, 1) == 1 && waiting({user, answer, user}, 3) == 1 && waiting({user, user}, 2) == 1);
    CHECK(waiting({user, calls, result, result}, 1) == 3 && waiting({user, calls, result, result, user}, 1) == 4 && waiting({user, calls, result, result, user}, 5) == 4);
    CHECK(waiting({user, calls, result, nothing, user}, 1) == 4 && waiting({user, nothing, user}, 1) == 3);
    CHECK(waiting({user, calls, result, answer, user}, 1) == 1 && waiting({user, calls, result, answer}, 1) == 1 && waiting({user, user, answer}, turn_places::kGone) == 1);
}

/// A server that sends no counts leaves Mason its own estimate of all it sends, and a count from before says nothing.
void test_server_without_counts() {
    Sandbox box;
    const std::string root = Workspace(box.project.string()).root();
    SessionStore store(box.home);
    std::string text;
    for (int line = 0; line < 6000; line++) text += "value_" + std::to_string(line) + " = " + std::to_string(line * 7 % 1000) + "\n";
    box.write("long.txt", text);
    const auto steps = [](CountingModel& model, int count) {
        for (int step = 0; step < count; step++) {
            ModelReply reply;
            for (int part = 0; part <= step % 2; part++) reply.tool_calls.push_back({"call_" + std::to_string(step) + "_" + std::to_string(part), "read_file", json{{"path", "long.txt"}, {"offset", step * 100 + part * 50 + 1}, {"limit", 60 + step * 37 % 90}}.dump()});
            model.replies.push_back(reply);
        }
    };
    for (const int window : {16384, 32768}) {
        for (const double per : {4.0, 3.3, 3.0, 2.6}) {
            Session session = store.create(root);
            CountingModel model(window);
            model.answer = 5;
            // The last server counted, this one does not.
            Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Hello.");
            CHECK(session.prompt_tokens > 0);
            model.counts = false;
            model.per = per;
            steps(model, 50);
            Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Read it all.");
            const bool right = session.state == "Completed" && session.activities.size() == 75 && model.refused == 0 && session.prompt_tokens == 0;
            if (!right) std::cerr << "  " << window << " tokens at " << per << " characters a token: " << session.state << ": " << session.detail << " after " << session.activities.size() << " steps, " << model.refused << " refused\n";
            CHECK(right);
        }
    }
}

/// Mason cannot count every prompt before it is sent. One the server turns down is shortened and asked once more.
void test_refused_prompt() {
    Sandbox box;
    const std::string root = Workspace(box.project.string()).root();
    SessionStore store(box.home);
    /// Says nothing about its context, and turns the first prompts down.
    struct Server : ScriptedModel {
        std::function<void()> refuse;
        int times = 1, asked = 0, summaries = 0;
        ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>&, const std::function<void(const std::string&)>&, const CancelToken&) override {
            if (starts_with(messages.front().content, "You condense a coding session")) {
                summaries++;
                return say("## Request\nRead the modules.");
            }
            asked++;
            if (times-- > 0) refuse();
            return say("Done.");
        }
    };
    const auto http = [](const std::string& answer) {
        return [answer] {
            ModelUnavailable error("The model server returned HTTP 400. " + answer, 400);
            error.answer = answer;
            throw error;
        };
    };
    const auto run = [&](Server& model, Session& session, int steps = 0) {
        Agent agent(store, model, nullptr, [](const AgentEvent&) {});
        agent.action_limit = steps;
        agent.run(session, "Go on.");
    };
    const std::string llama = R"({"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error","n_prompt_tokens":90000,"n_ctx":65536}})";
    const std::vector<std::function<void()>> answers = {
        http(llama),
        http(R"({"object":"error","message":"This model's maximum context length is 65,536 tokens. However, your request has 90,000 input tokens."})"),
        http(R"({"error":"Prompt is too long for the context"})"),
        [] { throw Error("The model server reported: Trying to keep the first 90000 tokens when context the overflows. However, the model is loaded with context length of only 65536 tokens, which is not enough."); },
    };
    for (size_t index = 0; index < answers.size(); index++) {
        // Old results are enough here; a talk without any needs a summary.
        for (const bool results : {true, false}) {
            Session session = read_before(store, root, 60, 4000);
            if (!results) {
                for (ChatMessage& message : session.messages) {
                    if (message.role == "tool") message.role = "user";
                    message.tool_calls.clear();
                }
            }
            Server model;
            model.refuse = answers[index];
            run(model, session, 1);  // a prompt the model never saw is not a step
            const bool right = session.state == "Completed" && session.turns.back().answer == "Done." && model.asked == 2 && (results ? cleared_results(session) == 52 && model.summaries == 0 : model.summaries > 0 && !session.archived.empty());
            if (!right) std::cerr << "  answer " << index << (results ? ", results: " : ", a talk: ") << session.state << ": " << session.detail << ", asked " << model.asked << " times, " << model.summaries << " summaries, " << cleared_results(session) << " cleared\n";
            CHECK(right);
        }
    }

    // Turned down again: the run ends with the server's words. A session with nothing to shorten is not asked twice.
    for (const int files : {60, 0}) {
        Session session = files > 0 ? read_before(store, root, files, 4000) : store.create(root);
        Server model;
        model.refuse = http(llama);
        model.times = 5;
        run(model, session);
        CHECK(session.state != "Completed" && session.detail.find("the request exceeds the available context size") != std::string::npos && model.asked == (files > 0 ? 2 : 1));
    }
    // With shortening off the run stops, and says why. Nothing is taken out.
    {
        Session session = read_before(store, root, 60, 4000);
        session.automatic_compaction = false;
        Server model;
        model.refuse = http(llama);
        run(model, session);
        CHECK(session.state == "Failed" && session.detail == compaction::kFullMessage && model.asked == 1 && model.summaries == 0 && cleared_results(session) == 0);
    }
    // Any other answer is shown at once.
    {
        Session session = read_before(store, root, 60, 4000);
        Server model;
        model.refuse = http(R"({"error":{"message":"messages must alternate in this context"}})");
        run(model, session);
        CHECK(session.state != "Completed" && session.detail.find("messages must alternate") != std::string::npos && model.asked == 1 && cleared_results(session) == 0);
    }
}
