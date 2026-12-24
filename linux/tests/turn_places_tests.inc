// Rewind and fork cut the conversation where the request's messages begin (docs/design/review-fixes.md §15), whatever went
// with the request or came in between.
#include "turn_places.hpp"

namespace {

/// Five requests: a plain one, one that names a file, one that reads a picture, one steered while it ran, and a plain one.
Session placed_conversation(SessionStore& store, const Sandbox& box) {
    box.write("shot.png", std::string("\x89PNG\r\n\x1a\n\0\0\0\0", 12));
    Session session = store.create(Workspace(box.project.string()).root(), Permission::Auto);
    ScriptedModel model;
    model.replies = {say("One."), say("Two."), call("read_file", {{"path", "shot.png"}}), say("Three."), call("read_file", {{"path", "calc.py"}}), say("Four."), say("Five.")};
    Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
    bool steered = false;
    model.on_request = [&](size_t number) { if (number == 5 && !steered) { steered = true; agent.send_while_running("Use tabs, please.", true); } };
    for (const char* request : {"First question", "Look at @calc.py", "What is in the picture?", "Tidy the sum", "Last question"}) {
        file_mentions::attach(session, request, Workspace(session.workspace).files("", 100).paths);
        agent.run(session, request);
    }
    CHECK(session.turns.size() == 5 && session.turns[3].steering == std::vector<std::string>{"Use tabs, please."} && session.turns[4].answer == "Five.");
    return session;
}

/// The answers left in the conversation, which is what the model remembers.
std::vector<std::string> answers(const Session& session) {
    std::vector<std::string> found;
    for (const ChatMessage& message : session.messages) if (message.role == "assistant" && message.tool_calls.empty()) found.push_back(message.content);
    return found;
}

std::string remembered(const Session& session) {
    std::string all = session.pending_note;
    for (const ChatMessage& message : session.messages) all += "\n" + message.content;
    return all;
}

std::string why_not(const std::function<void()>& work) {
    try { work(); } catch (const std::exception& error) { return error.what(); }
    return "";
}

}  // namespace

static void test_turn_places() {
    Sandbox box;
    SessionStore store(box.home);
    const Session whole = placed_conversation(store, box);
    const std::vector<std::string> all = {"One.", "Two.", "Three.", "Four.", "Five."};
    // Whatever went with a request, rewind and fork cut right before it.
    for (size_t index = 0; index < whole.turns.size(); index++) {
        const std::vector<std::string> left(all.begin(), all.begin() + static_cast<std::ptrdiff_t>(index));
        Session session = whole;
        keep::rewind(session, box.home, index, keep::Rewind::Conversation);
        CHECK(answers(session) == left && session.turns.size() == index && session.messages.front().role == "system");
        CHECK(remembered(session).find(whole.turns[index].request) == std::string::npos);
        Session source = whole;
        const SessionFork fork = transfer::fork(source, store, index, false);
        CHECK(answers(fork.session) == left && fork.session.turns.size() == index);
    }
    // A session that was rewound can be rewound again; the places are saved.
    Session again = whole;
    keep::rewind(again, box.home, 3, keep::Rewind::Conversation);
    ScriptedModel model;
    model.replies = {say("Six."), say("Seven.")};
    Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
    agent.run(again, "Look at @calc.py again");
    agent.run(again, "And now?");
    const std::optional<Session> reread = store.reload(again.id);
    CHECK(reread && reread->turns.size() == 5 && reread->turns[4].first_message == again.turns[4].first_message && again.turns[4].first_message);
    keep::rewind(again, box.home, 3, keep::Rewind::Conversation);
    CHECK((answers(again) == std::vector<std::string>{"One.", "Two.", "Three."}));

    // A call that never ran gets its answer after the fact; the requests after it move on.
    Session open = whole;
    open.messages[2].tool_calls = {{"open", "run_command", "{}"}};
    Agent::close_open_calls(open);
    CHECK(open.messages.size() == whole.messages.size() + 1);
    for (const Turn& turn : open.turns) CHECK(open.messages.at(static_cast<size_t>(*turn.first_message)).content.find(turn.request) != std::string::npos);

    // An imported copy keeps the places.
    Session imported = transfer::import_session(transfer::export_session(whole, true), store, whole.workspace);
    keep::rewind(imported, box.home, 3, keep::Rewind::Conversation);
    CHECK((answers(imported) == std::vector<std::string>{"One.", "Two.", "Three."}));
}

static void test_turn_places_shortened() {
    Sandbox box;
    SessionStore store(box.home);
    const Session whole = placed_conversation(store, box);
    // The newest messages stay; what went before them is a summary in the first message after it.
    size_t summarized = 0;
    for (size_t kept = 2; kept + 3 <= whole.messages.size(); kept++) {
        for (const bool failed : {false, true}) {
            Session session = whole;
            ScriptedModel model;
            model.replies = {say("They talked about the sum.")};
            // Without a summary, when the model could write none: a note stands in its place.
            const bool shortened = failed ? compaction::keep_newest(session, 1, kept) : compaction::compact(session, model, kept);
            if (!shortened) continue;
            const std::string note = failed ? compaction::kKeptNewest : "They talked about the sum.";
            for (size_t index = 0; index < whole.turns.size(); index++) {
                Session rewound = session;
                CHECK(session.turns[index].first_message.has_value());
                if (*session.turns[index].first_message == turn_places::kGone) {
                    summarized++;
                    const std::string said = why_not([&] { keep::rewind(rewound, box.home, index, keep::Rewind::Both); });
                    CHECK(said == "That message was replaced by a summary when the session was compacted. The conversation stays as it is. Rewind to a later one, or the files only.");
                    CHECK(rewound.messages.size() == session.messages.size() && rewound.turns.size() == whole.turns.size());
                    CHECK(why_not([&] { transfer::fork(rewound, store, index, false); }) == "That request was replaced by a summary when the session was compacted. Fork from a later one.");
                    continue;
                }
                const ChatMessage& first = session.messages.at(static_cast<size_t>(*session.turns[index].first_message));
                CHECK(first.role == "user" && first.content.find(whole.turns[index].request) != std::string::npos);
                keep::rewind(rewound, box.home, index, keep::Rewind::Conversation);
                CHECK(remembered(rewound).find(note) != std::string::npos);                                  // the summary stays
                CHECK(remembered(rewound).find(whole.turns[index].request) == std::string::npos);           // nothing of the request is left
                CHECK(answers(rewound).size() <= index);
                const SessionFork fork = transfer::fork(session, store, index, false);
                CHECK(remembered(fork.session).find(note) != std::string::npos && remembered(fork.session).find(whole.turns[index].request) == std::string::npos);
            }
        }
    }
    CHECK(summarized > 4);
    // The summary went with the first request after it, so it travels with the next one, and a later rewind finds it again.
    Session session = whole;
    ScriptedModel model;
    model.replies = {say("They talked about the sum."), say("Six.")};
    const size_t last = static_cast<size_t>(*whole.turns[4].first_message);
    CHECK(compaction::compact(session, model, whole.messages.size() - last) && *session.turns[4].first_message == 1);
    keep::rewind(session, box.home, 4, keep::Rewind::Conversation);
    CHECK(session.messages.size() == 1 && session.pending_note.find("They talked about the sum.") != std::string::npos);
    Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
    agent.run(session, "Something else");
    CHECK(session.messages[1].content.find("They talked about the sum.") != std::string::npos && session.pending_note.empty());
    // Kept in the file, and still there after the list of sessions was read from its index.
    SessionStore::flush();
    SessionStore second(box.home);
    std::optional<Session> found = second.load(session.id);
    CHECK(found && found->earlier && found->turns.size() == 5);
    keep::rewind(*found, box.home, 4, keep::Rewind::Conversation);
    CHECK(found->pending_note.find("They talked about the sum.") != std::string::npos);
}

/// Sessions of 2.38.2 have no places: a request is searched for, and only one certain match is used.
static void test_turn_places_of_old_sessions() {
    Sandbox box;
    SessionStore store(box.home);
    Session old = placed_conversation(store, box);
    for (Turn& turn : old.turns) turn.first_message.reset();
    const std::vector<std::string> all = {"One.", "Two.", "Three.", "Four.", "Five."};
    for (const size_t index : {1u, 2u, 4u}) {
        Session session = session_from_json(to_json(old));
        CHECK(!session.turns[index].first_message);
        keep::rewind(session, box.home, index, keep::Rewind::Conversation);
        CHECK(answers(session) == std::vector<std::string>(all.begin(), all.begin() + static_cast<std::ptrdiff_t>(index)));
    }
    // The same words twice: either could be meant, so the conversation stays as it is and Mason says so.
    ScriptedModel model;
    model.replies = {say("Again.")};
    Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
    agent.run(old, "First question");
    old.turns[5].first_message.reset();
    const size_t messages = old.messages.size();
    for (const size_t index : {0u, 5u}) {
        const std::string said = why_not([&] { keep::rewind(old, box.home, index, keep::Rewind::Both); });
        CHECK(said == "That message can't be found in this conversation, which an earlier version of Mason saved. The conversation stays as it is. Rewind to another one, or the files only.");
        CHECK(!why_not([&] { transfer::fork(old, store, index, false); }).empty());
    }
    CHECK(old.messages.size() == messages && old.turns.size() == 6);
    // Only the files can still go back.
    CHECK(why_not([&] { keep::rewind(old, box.home, 0, keep::Rewind::Files); }).empty() && old.messages.size() == messages);
    // A summary lists the latest requests in their own words; it is no request.
    Session brief = placed_conversation(store, box);
    for (Turn& turn : brief.turns) turn.first_message.reset();
    model.replies = {say("They talked about the sum.")};
    CHECK(compaction::compact(brief, model, 2));
    CHECK(!why_not([&] { keep::rewind(brief, box.home, 3, keep::Rewind::Conversation); }).empty());
}
