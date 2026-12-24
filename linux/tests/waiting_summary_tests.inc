// After /compact the summary of the whole conversation goes with the next request. Putting files back before that adds a
// sentence for the model and leaves the summary there.

static void test_waiting_summary() {
    using Way = std::function<void(Session&, SessionStore&)>;
    const std::string relied = "before relying on what you saw earlier.";
    const std::vector<std::pair<std::string, Way>> ways = {
        {"The user undid the file changes of the request \"Change both files\".", [](Session& session, SessionStore& store) { CHECK(Agent::undo_latest(session, store).has_value()); }},
        {"The user reapplied the changes of an earlier request.", [](Session& session, SessionStore& store) { CHECK(Agent::undo_latest(session, store) && Agent::undo_latest(session, store, true)); }},
        {"The user undid your changes to calc.py.", [](Session& session, SessionStore& store) { CHECK(keep::undo_file(session, store.home(), "calc.py").ok()); }},
        {"The user undid your changes to calc.py, long.txt.", [](Session& session, SessionStore& store) { CHECK(keep::undo_all(session, store.home()).ok()); }},
        {"The user undid part of your change to long.txt", [](Session& session, SessionStore& store) { CHECK(keep::undo_part(session, store.home(), "long.txt", 0).ok()); }},
        {"The user undid the file changes of the request \"Change both files\".", [](Session& session, SessionStore& store) { CHECK(keep::undo_run(session, store.home(), session.turns[1].id).ok()); }},
        {"The user put the files back as they were before the request \"Change both files\".", [](Session& session, SessionStore& store) { CHECK(keep::rewind(session, store.home(), 1, keep::Rewind::Files).ok()); }},
    };
    std::string lines;
    for (int i = 1; i <= 20; i++) lines += "line " + std::to_string(i) + "\n";
    const auto count = [](const std::string& text, const std::string& what) {
        size_t found = 0;
        for (size_t at = text.find(what); at != std::string::npos; at = text.find(what, at + what.size())) found++;
        return found;
    };
    // What the model gets with the next request, when this happens after /compact.
    const auto sent = [&](const Way& way) {
        Sandbox box;
        box.write("long.txt", lines);
        SessionStore store(box.home);
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {say("Noted."),
                         call("edit_file", {{"path", "calc.py"}, {"old_text", "a - b"}, {"new_text", "a + b"}}),
                         call("edit_file", {{"path", "long.txt"}, {"edits", {{{"old_text", "line 2\n"}, {"new_text", "line two\n"}}, {{"old_text", "line 19\n"}, {"new_text", "line nineteen\n"}}}}}),
                         say("Changed both."), say("The door code is 4711."), say("Hello again.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        agent.run(session, "The door code is 4711");
        agent.run(session, "Change both files");
        CHECK(compaction::compact(session, model, 0) && session.messages.size() == 1);
        way(session, store);
        agent.run(session, "Go on");
        std::string text;
        for (const ChatMessage& message : model.seen.back()) text += message.role == "user" ? message.content + "\n" : "";
        return text;
    };
    for (const auto& [sentence, way] : ways) {
        const std::string text = sent(way);
        const size_t summary = text.find("The door code is 4711."), told = text.find(sentence);
        const bool both = summary < told && told < text.find("Go on") && count(text, "The door code is 4711.") == 1 && count(text, sentence) == 1 && has(text, relied);
        CHECK(both);
        if (!both) std::cerr << "  after \"" << sentence << "\" the model gets: " << text << "\n";
    }
    // Each file put back is told, and a rewind over several requests says one sentence.
    const std::string two = sent([](Session& session, SessionStore& store) {
        CHECK(keep::undo_file(session, store.home(), "calc.py").ok() && keep::undo_file(session, store.home(), "long.txt").ok());
    });
    CHECK(has(two, "The user undid your changes to calc.py.") && has(two, "The user undid your changes to long.txt."));
    CHECK(count(sent(ways.back().second), relied) == 1);
}
