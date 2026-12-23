// What the user does in a session while a run works on it (docs/design/review-fixes.md §19): names, comments and plan
// steps are kept when it ends, and a session a run works in can't be deleted.
#include "session_changes.hpp"

static ReviewComment comment_on(const std::string& path, const std::string& note) {
    ReviewComment made;
    made.path = path;
    made.line = 1;
    made.note = note;
    return made;
}

void test_changes_during_a_run() {
    // Field by field: only what the user did is made in the other copy.
    {
        Session before;
        before.title = "New session";
        before.comments = {comment_on("calc.py", "sent with the request"), comment_on("calc.py", "sent too")};
        before.milestones = {{"m1", "Parse", "", {}, {}, "", {}}, {"m2", "Draw", "", {}, {}, "", {}}};
        before.decisions = {{"calc.py", "kept", "1"}};
        Session after = before;
        after.title = "My name";
        after.comments.erase(after.comments.begin());
        after.comments.push_back(comment_on("calc.py", "made meanwhile"));
        after.milestones.erase(after.milestones.begin());
        after.milestones[0].title = "Draw it";
        after.milestones.push_back({"m3", "Print", "", {}, {}, "", {}});
        after.decisions.push_back({"other.py", "undone", "2"});
        // The run's own copy moved on: it was sent the comments, has a title of its own and an answer.
        Session run = before;
        run.title = "Fix the sum of two numbers";
        run.comments.clear();
        run.permission = Permission::Auto;
        run.turns.emplace_back();
        run.turns.back().answer = "Done.";
        const SessionChange change = session_changes::between(before, after);
        for (int round = 0; round < 2; round++) {
            session_changes::make(change, run);
            CHECK(run.title == "My name" && run.turns.size() == 1 && run.turns[0].answer == "Done." && run.permission == Permission::Auto);
            CHECK(run.comments.size() == 1 && run.comments[0].note == "made meanwhile");
            CHECK(run.milestones.size() == 2 && run.milestones[0].title == "Draw it" && run.milestones[1].id == "m3");
            CHECK(run.decisions.size() == 2 && run.decisions[0].state == "kept" && run.decisions[1].path == "other.py");
        }
        CHECK(session_changes::between(before, before).empty());
    }
    // In a run: what the app shows is another copy than the one the run works on.
    {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(box.project.string(), Permission::Auto);
        session.comments = {comment_on("calc.py", "wrong sign")};
        session.comments[0].revision = sha256_hex(box.read("calc.py"));
        store.save(session);
        Session shown = session;
        const auto user = [&](const std::function<void(Session&)>& does) {
            Session changed = shown;
            does(changed);
            store.change_during_run(shown, changed);
            shown = changed;
        };
        const auto on_disk = [&] {
            SessionStore::flush();
            return session_from_json(json::parse(read_file(box.home / "sessions" / (session.id + ".json"))));
        };
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "calc.py"}}), say("Fixed."), say("Second.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        size_t comments_in_second = 9;
        model.on_request = [&](size_t number) {
            if (number == 1) {
                user([](Session& s) { s.title = "The sum"; });
                user([](Session& s) { s.comments.push_back(comment_on("calc.py", "and add a test")); });
                user([](Session& s) { s.milestones.push_back({"m1", "Check it", "", {}, {}, "", {}}); });
                // On disk at once, beside what the run has saved so far.
                const Session now = on_disk();
                CHECK(now.title == "The sum" && now.milestones.size() == 1 && now.turns.size() == 1 && now.state == "Running");
                agent.send_while_running("And now the rest", false);
            } else if (number == 2) {
                const Session now = on_disk();
                CHECK(now.title == "The sum" && now.comments.size() == 1 && now.comments[0].note == "and add a test" && !now.activities.empty());
            } else {
                // The queued message is a request of its own; a comment waits for the message the user sends with it.
                std::string asked;
                for (const ChatMessage& message : model.seen.back()) asked += message.content;
                comments_in_second = asked.find("and add a test") == std::string::npos ? 0 : 1;
                user([](Session& s) { s.title = "The sum of two"; });
            }
        };
        agent.run(session, "Fix it");
        CHECK(model.seen.size() == 3 && comments_in_second == 0);
        CHECK(session.turns.size() == 2 && session.comments.empty());
        const Session with = store.with_changes(session);
        CHECK(with.title == "The sum of two" && with.comments.size() == 1);
        store.end_run(session);
        CHECK(session.title == "The sum of two" && session.comments.size() == 1 && session.comments[0].note == "and add a test" && session.milestones.size() == 1 && session.turns.size() == 2);
        CHECK(on_disk().title == "The sum of two" && on_disk().comments.size() == 1 && on_disk().turns.back().answer == "Second.");
        // Over: a later save is only what it says.
        session.title = "Another name";
        session.comments.clear();
        store.save(session);
        CHECK(on_disk().title == "Another name" && on_disk().comments.empty());
        // A run during which nothing was changed ends as it is.
        const std::string saved = on_disk().updated;
        store.end_run(session);
        CHECK(on_disk().updated == saved);
        // A deleted session takes its changes along.
        user([](Session& s) { s.title = "Gone"; });
        store.remove(session.id);
        store.save(session);
        CHECK(session.title == "Another name" && on_disk().title == "Another name");
    }
    // Which session a background run works in: that one can't be deleted either.
    {
        Sandbox box;
        const fs::path run = box.home / "background-tasks" / "0a1b2c3d";
        fs::create_directories(run);
        write_file_atomic(run / "request.json", json{{"id", "0a1b2c3d"}, {"workspace", box.project.string()}, {"prompt", "Fix add"}, {"endpoint", {{"url", "http://127.0.0.1:8080/"}, {"model", "test"}}}}.dump());
        const auto works = [&](const char* state) {
            write_file_atomic(run / "status.json", json{{"state", state}, {"pid", static_cast<int>(::getpid())}, {"started", static_cast<long long>(std::time(nullptr))}, {"session", "s1"}}.dump());
            return background::works_on("s1", box.home);
        };
        CHECK(works(background::kRunning) && works(background::kNeedsOk) && works(background::kWaitingGpu));
        CHECK(!background::works_on("s2", box.home) && !background::works_on("s1", box.home / "nowhere"));
        CHECK(!works(background::kDone) && !works(background::kStopped) && !works(background::kFailed));
    }
}
