// A long chat is shortened for the model and goes on (docs/design/review-fixes.md §9, §25): every question is answered,
// with one more request for each at most, what the user said is still known at the end, and nothing leaves the conversation.
#include "chat_context.hpp"
#include "message_box.hpp"
#include "rx.hpp"

namespace {

/// So many words, the same ones for the same seed.
std::string prose(int seed, int count) {
    static const std::vector<std::string> all = {"river", "stone", "garden", "window", "morning", "letter", "bridge", "market", "winter", "harbour", "silver", "travel", "copper", "island", "forest"};
    uint64_t state = static_cast<uint64_t>(static_cast<int64_t>(seed)) * 6364136223846793005ull + 1442695040888963407ull;
    std::string text;
    for (int index = 0; index < count; index++) {
        state = state * 6364136223846793005ull + 1442695040888963407ull;
        text += (index > 0 ? " " : "") + all[(state >> 33) % all.size()] + (index % 12 == 11 ? "." : "");
    }
    return text;
}

/// Everything these messages say.
std::string all_of(const std::vector<ChatMessage>& messages) {
    std::string text;
    for (const ChatMessage& message : messages) text += (text.empty() ? "" : "\n") + message.content;
    return text;
}
std::vector<std::string> said_by(const std::string& role, const ChatConversation& chat) {
    std::vector<std::string> said;
    for (const ChatMessage& message : chat.messages) {
        if (message.role == role) said.push_back(message.content);
    }
    return said;
}

/// A model with a context of its own. It counts every prompt, with its tools, and turns down what does not fit beside the
/// answer's limit, as llama.cpp does. A # takes as much as eight letters.
struct SmallModel : ChatModel {
    int size;
    bool says = true;     ///< How large its context is.
    bool tells = true;    ///< How many tokens a prompt took.
    bool begins = false;  ///< Its reply, before it turns a prompt down.
    int output = 1;       ///< The most tokens an answer may take.
    bool keeps = false;   ///< Its template keeps what it thought in earlier answers.
    std::vector<std::vector<ChatMessage>> seen;
    std::vector<int> counts;
    std::vector<size_t> summaries;  ///< Which of the requests were for a summary.
    int turned_down = 0;
    /// Its notes hold every part number and name that stands in what it was given.
    std::function<ModelReply(const std::string&)> notes = [](const std::string& text) {
        static const rx::regex named("Part [0-9]+|Zoë Müller");
        std::vector<std::string> found;
        for (rx::sregex_iterator at(text.begin(), text.end(), named), end; at != end; ++at) {
            if (std::find(found.begin(), found.end(), at->str()) == found.end()) found.push_back(at->str());
        }
        return say("Exact facts: " + join(found, ", ") + ".\nDecisions and progress: none.\nOpen tasks: none.");
    };
    std::function<ModelReply(size_t)> answer = [](size_t number) { return say("Answer. " + prose(static_cast<int>(number), 320)); };

    explicit SmallModel(int tokens) : size(tokens) {}
    std::string name() const override { return "small"; }
    int context_window() override { return says ? size : 0; }
    bool keeps_thinking() override { return keeps; }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const std::function<void(const std::string&)>& on_text, const CancelToken&) override {
        const std::string all = all_of(messages);
        size_t letters = all.size() + 7 * static_cast<size_t>(std::count(all.begin(), all.end(), '#'));
        for (const ToolSpec& tool : tools) letters += tool.name.size() + tool.description.size() + tool.parameters.dump().size();
        for (const ChatMessage& message : messages) {
            for (const ToolCall& call : message.tool_calls) letters += call.name.size() + call.arguments.size();
            if (keeps) letters += message.reasoning.size();
        }
        const int prompt = static_cast<int>(letters * 10 / 37);
        const bool summary = request_purpose() == "digest";
        if (prompt + (summary ? std::min(3000, std::max(128, size / 8)) : output) > size) {
            turned_down++;
            const std::string said = "the request (" + std::to_string(prompt) + " tokens) exceeds the available context size (" + std::to_string(size) + " tokens), try increasing it";
            if (begins) throw Error("The model server reported: " + said);
            throw ModelUnavailable("The model server returned HTTP 400. " + said, 400);
        }
        seen.push_back(messages);
        counts.push_back(prompt);
        if (summary) {
            summaries.push_back(seen.size() - 1);
            return notes(all_of(messages));
        }
        ModelReply reply = answer(seen.size());
        if (tells) reply.prompt_tokens = prompt;
        if (!reply.text.empty() && on_text) on_text(reply.text);
        return reply;
    }
    /// Everything the model read in its last request.
    std::string last() const { return seen.empty() ? "" : all_of(seen.back()); }
};

/// A chat's tools with the web standing still; none of them offered unless `offered`.
ChatTools chat_tools(const Sandbox& box, bool offered = false) {
    ChatTools tools;
    tools.home = box.home;
    tools.calls_tools = offered;
    tools.approve = [](const ApprovalRequest&) { return ChatAnswer::Once; };
    return tools;
}

/// Sends one message, as the app and the command line do, and returns the lines the user was told about it.
std::vector<std::string> ask(ChatConversation& chat, const std::string& text, SmallModel& model, ChatStore& store, ChatTools tools) {
    std::vector<std::string> told;
    tools.event = [&](const AgentEvent& event) {
        if (event.kind == AgentEvent::Kind::Check && event.state == kNoteState) told.push_back(event.text);
    };
    chat::send(chat, text, {}, model, store, nullptr, nullptr, &tools);
    return told;
}
/// Why a message was not answered; empty when it was.
std::string refused(ChatConversation& chat, const std::string& text, SmallModel& model, ChatStore& store, const ChatTools& tools) {
    try {
        ask(chat, text, model, store, tools);
        return "";
    } catch (const std::exception& error) {
        return error.what();
    }
}

std::string question(int number) { return "Question " + std::to_string(number) + ". Part " + std::to_string(1000 + number) + ". " + (number == 1 ? "I am Zoë Müller. " : "") + prose(number, 40); }

/// A chat of so many exchanges, whose answers have so many words.
ChatConversation grown(ChatStore& store, int exchanges, int words) {
    ChatConversation chat = store.create();
    chat.title = "Long";
    chat.messages = {{"system", "Rules.", {}, ""}};
    for (int index = 1; index <= exchanges; index++) {
        chat.messages.push_back({"user", "Question " + std::to_string(index) + ". Part " + std::to_string(1000 + index) + ". " + prose(index, words / 4), {}, ""});
        chat.messages.push_back({"assistant", prose(-index, words), {}, ""});
    }
    return chat;
}

struct Twenty {
    std::vector<std::string> told;
    size_t most = 0;  ///< The most requests one of them took.
    std::string problem;
};
/// Twenty questions, one after another.
Twenty twenty(ChatConversation& chat, SmallModel& model, ChatStore& store, const ChatTools& tools) {
    Twenty made;
    for (int number = 1; number <= 20; number++) {
        const size_t before = model.seen.size();
        try {
            for (const std::string& line : ask(chat, question(number), model, store, tools)) made.told.push_back(line);
        } catch (const std::exception& error) {
            made.problem = "question " + std::to_string(number) + ": " + error.what();
            return made;
        }
        made.most = std::max(made.most, model.seen.size() - before);
    }
    return made;
}
/// The part numbers from `first` to `last` that a text does not name.
std::string missing(int first, int last, const std::string& text) {
    std::string parts;
    for (int number = first; number <= last; number++) {
        if (!has(text, "Part " + std::to_string(number))) parts += " " + std::to_string(number);
    }
    return parts;
}
bool ends_as(const std::string& text, const std::string& end) { return text.size() >= end.size() && text.compare(text.size() - end.size(), end.size(), end) == 0; }
/// A check of one of several cases names the case when it fails.
bool right(bool holds, const std::string& how) {
    if (!holds) std::cerr << "  " << how << "\n";
    return holds;
}

}  // namespace

void test_chat_twenty_questions() {
    Sandbox box;
    ChatStore store(box.home);
    {
        ChatConversation chat = store.create();
        SmallModel model(8192);
        const Twenty made = twenty(chat, model, store, chat_tools(box));
        CHECK(right(made.problem.empty(), made.problem));
        CHECK(made.most <= 2);  // one more request for a message at most
        CHECK(right(model.summaries.size() >= 2 && model.summaries.size() <= 5, std::to_string(model.summaries.size()) + " summaries"));
        CHECK(model.turned_down == 0);
        // Every part number since the first question still reaches the model, and the user's name with its letters as they are.
        CHECK(right(missing(1001, 1020, model.last()).empty(), "missing:" + missing(1001, 1020, model.last())));
        CHECK(has(model.last(), "Zoë Müller"));
        for (const size_t summary : model.summaries) CHECK(!has(all_of(model.seen[summary]), "\\u00"));
        CHECK(!made.told.empty() && std::all_of(made.told.begin(), made.told.end(), [](const std::string& line) { return starts_with(line, compaction::kLineLabel); }));
        // A chat is shortened at three quarters, as a coding session is.
        for (size_t index = 0; index < model.counts.size(); index++) {
            if (std::find(model.summaries.begin(), model.summaries.end(), index) == model.summaries.end()) CHECK(model.counts[index] * 100 < model.size * 77);
        }
        CHECK(ends_as(model.last(), question(20)) && has(model.last(), chat.messages[chat.messages.size() - 3].content));
        // What the user sees: every message as it was typed, also when the chat is opened again.
        std::vector<std::string> typed;
        for (int number = 1; number <= 20; number++) typed.push_back(question(number));
        CHECK(said_by("user", chat) == typed && said_by("assistant", chat).size() == 20 && chat.archived.empty());
        const ChatStore again(box.home);
        CHECK(again.conversations().size() == 1 && again.conversations()[0].messages.size() == 41 && said_by("user", again.conversations()[0]) == typed);
    }
    // A model that writes no summary still answers: the user's own words stand in for it.
    const std::vector<std::pair<std::string, std::function<ModelReply(const std::string&)>>> ways = {
        {"writes nothing", [](const std::string&) { return say(""); }},
        {"only thinks", [](const std::string&) { ModelReply reply; reply.reasoning = "The notes should hold …"; return reply; }},
        {"is cut off", [](const std::string&) -> ModelReply { ModelUnavailable failure("The model server's reply stopped part way.", 0); failure.dropped = true; throw failure; }},
        {"answers with an error", [](const std::string&) -> ModelReply { throw ModelUnavailable("The model server returned HTTP 500. out of memory", 500); }},
    };
    for (const auto& [how, notes] : ways) {
        ChatConversation chat = store.create();
        SmallModel model(8192);
        model.notes = notes;
        const Twenty made = twenty(chat, model, store, chat_tools(box));
        CHECK(right(made.problem.empty(), how + ": " + made.problem));
        CHECK(right(made.most <= 2 && model.turned_down == 0, how));
        CHECK(right(missing(1012, 1020, model.last()).empty(), how + ", missing:" + missing(1012, 1020, model.last())));
        CHECK(right(std::find(made.told.begin(), made.told.end(), "The model wrote no summary of the older messages, so it got only what you wrote in them. They stay in the conversation.") != made.told.end(), how));
        CHECK(right(said_by("user", chat).size() == 20, how));
    }
    // After a missing summary the next one covers everything.
    {
        ChatConversation chat = store.create();
        SmallModel model(8192);
        const auto good = model.notes;
        int asked = 0;
        model.notes = [&](const std::string& text) { return ++asked == 1 ? say("") : good(text); };
        const Twenty made = twenty(chat, model, store, chat_tools(box));
        CHECK(right(made.problem.empty(), made.problem));
        CHECK(asked > 1 && right(missing(1001, 1020, model.last()).empty(), "missing:" + missing(1001, 1020, model.last())));
    }
    // Longer questions and answers, a smaller context, a server that does not count, and a model without summaries.
    struct Case { int context, question, answer; bool tells, writes; };
    for (const Case& given : {Case{8192, 1000, 1000, true, true}, Case{4096, 20, 130, true, true}, Case{8192, 40, 440, false, true}, Case{8192, 460, 440, true, false}}) {
        const std::string how = std::to_string(given.context) + " tokens, questions of " + std::to_string(given.question) + " words";
        ChatConversation chat = store.create();
        SmallModel model(given.context);
        model.tells = given.tells;
        if (!given.writes) model.notes = [](const std::string&) { return say(""); };
        model.answer = [&](size_t number) { return say("Answer. " + prose(static_cast<int>(number), given.answer)); };
        for (int number = 1; number <= 20; number++) {
            const std::string why = refused(chat, "Question " + std::to_string(number) + ". " + prose(number, given.question), model, store, chat_tools(box));
            CHECK(right(why.empty(), how + ": " + why));
        }
        CHECK(right(model.turned_down == 0 && !model.summaries.empty() && said_by("assistant", chat).size() == 20, how));
        CHECK(right(ends_as(model.last(), prose(20, given.question)), how));
    }
    // Tools take room too.
    {
        ChatConversation chat = store.create();
        SmallModel model(6000);
        const Twenty made = twenty(chat, model, store, chat_tools(box, true));
        CHECK(right(made.problem.empty() && made.most <= 2 && model.turned_down == 0, "with tools: " + made.problem));
    }
}

void test_chat_unanswered_question() {
    Sandbox box;
    ChatStore store(box.home);
    const ChatTools tools = chat_tools(box);
    const auto roles = [](const ChatConversation& chat, size_t from) {
        std::string all;
        for (size_t index = from; index < chat.messages.size(); index++) all += chat.messages[index].role + " ";
        return all;
    };
    // A question that was stopped is joined by the next one.
    {
        ChatConversation chat = grown(store, 1, 50);
        chat.messages.push_back({"user", "Stopped before it was answered.", {}, ""});
        SmallModel model(8192);
        ask(chat, "And this one?", model, store, tools);
        CHECK(model.seen.back().back().content == "Stopped before it was answered.\n\nAnd this one?" && roles(chat, 0) == "system user assistant user assistant ");
    }
    // One too long for the model does not stop the next ones: an earlier version left it there, or the chat goes on with a
    // smaller model.
    for (const int exchanges : {6, 0}) {
        for (const bool says : {true, false}) {
            const std::string how = std::to_string(exchanges) + " exchanges before it, a server that " + (says ? "says" : "does not say") + " how large its context is";
            ChatConversation chat = grown(store, exchanges, 150);
            const std::string long_one = "Part 9000. " + prose(6, 6000);
            chat.messages.push_back({"user", long_one, {}, ""});
            SmallModel model(8192);
            model.says = says;
            const std::string why = refused(chat, "Never mind. What is next?", model, store, tools);
            CHECK(right(why.empty() && ends_as(model.last(), "Never mind. What is next?") && model.turned_down <= (says ? 0 : 2), how + ": " + why));
            // It stays in the conversation.
            CHECK(right(chat.messages.size() > 3 && roles(chat, chat.messages.size() - 3) == "user user assistant " && chat.messages[chat.messages.size() - 3].content == long_one, how));
            const int before = model.turned_down;
            model.says = true;
            const std::string then = refused(chat, "And then?", model, store, tools);
            CHECK(right(then.empty() && ends_as(model.last(), "And then?") && has(model.last(), "Never mind.") && model.turned_down == before, how + ", the next one: " + then));
        }
    }
    // A model with room for it gets the two as one, so turns keep alternating.
    ChatConversation chat = grown(store, 1, 50);
    for (const auto& [role, text] : std::vector<std::pair<std::string, std::string>>{{"user", "One."}, {"user", "Two."}, {"assistant", "Yes."}}) chat.messages.push_back({role, text, {}, ""});
    SmallModel large(262144);
    ask(chat, "Three.", large, store, tools);
    CHECK(large.seen[0].size() == 6 && large.seen[0][3].content == "One.\n\nTwo." && large.seen[0][4].role == "assistant" && chat.messages.size() == 8);
}

void test_chat_long_messages() {
    Sandbox box;
    ChatStore store(box.home);
    const ChatTools tools = chat_tools(box);
    // A message that fills the context is sent alone.
    {
        ChatConversation chat = grown(store, 6, 150);
        SmallModel model(8192);
        const std::string big = "Part 77. " + prose(5, 3800);
        const std::vector<std::string> told = ask(chat, big, model, store, tools);
        CHECK(model.seen.size() == 1 && model.counts[0] * 100 > model.size * 75 && ends_as(model.last(), big));  // no summary is asked for
        CHECK(told == std::vector<std::string>{"This message fills most of the context, so it was sent without the earlier ones. They stay in the conversation."});
        CHECK(chat.messages.size() == 15 && chat::context_note(chat) == told.front());
        // The next short question has room for the earlier ones again.
        ask(chat, "And now?", model, store, tools);
        CHECK(model.turned_down == 0 && has(model.last(), "Part 1006"));
    }
    // One that can't fit goes back to the user, and does not stand in the way of the next one.
    {
        ChatConversation chat = grown(store, 6, 150);
        store.save(chat);
        const ChatConversation kept = chat;
        const auto stored = [&](const ChatConversation& of) {
            const auto found = std::find_if(store.conversations().begin(), store.conversations().end(), [&](const ChatConversation& item) { return item.id == of.id; });
            return found == store.conversations().end() ? nullptr : &*found;
        };
        for (const bool says : {true, false}) {
            SmallModel model(8192);
            model.says = says;
            const std::string why = refused(chat, prose(6, 6000), model, store, tools);
            CHECK(right(starts_with(why, "This message does not fit the model's context, even without the earlier ones. Shorten it or its attachments, or load a larger context. Nothing was removed. The model server returned HTTP 400."), why));
            CHECK(said_by("user", chat) == said_by("user", kept) && chat.messages.back().role == "assistant");
            CHECK(!message_box::took(kept, stored(chat)));  // the app puts it back in the box
            CHECK(model.seen.empty() && model.turned_down <= 3);
            ask(chat, "A short one.", model, store, tools);
            CHECK(ends_as(model.last(), "A short one."));
            chat = kept;
            store.save(chat);
        }
        // The same as the first message of a chat.
        SmallModel model(8192);
        ChatConversation fresh = store.create();
        CHECK(!refused(fresh, prose(6, 6000), model, store, tools).empty() && fresh.title == "New chat");
        ask(fresh, "Hello?", model, store, tools);
        CHECK(model.seen.back().size() == 2 && model.seen.back()[1].content == "Hello?" && fresh.title == "Hello?");
        // The longest message a chat takes, whatever the model.
        CHECK(refused(fresh, std::string(ChatContext::kMostText + 1, 'x'), model, store, tools) == "That message is too long for a chat." && fresh.messages.size() == 3);
        SmallModel large(4 << 20);
        ask(fresh, std::string(1000000, 'x'), large, store, tools);
        CHECK(large.seen.size() == 1 && large.last().size() > 1000000);
    }
    // A question that was joined to one before it goes alone when the two are too long.
    {
        ChatConversation chat = grown(store, 2, 50);
        chat.messages.push_back({"user", "Part 9000. " + prose(6, 2600), {}, ""});
        SmallModel model(8192);
        model.says = false;
        ask(chat, "Part 9001. " + prose(7, 2600), model, store, tools);
        CHECK(model.turned_down >= 1 && has(model.last(), "Part 9001") && !has(model.last(), "Part 9000"));
        CHECK(said_by("user", chat).size() == 4 && starts_with(said_by("user", chat)[2], "Part 9000. ") && starts_with(said_by("user", chat)[3], "Part 9001. "));
    }
    // A long answer is whole when the next question is about it.
    {
        ChatConversation chat = grown(store, 8, 150);
        const std::string long_answer = prose(9, 2600) + " The end.";
        chat.messages.push_back({"user", "Write it all out.", {}, ""});
        chat.messages.push_back({"assistant", long_answer, {}, ""});
        SmallModel model(8192);
        ask(chat, "Now shorter, please.", model, store, tools);
        CHECK(has(model.last(), long_answer) && model.turned_down == 0);
    }
    // The answer's own limit keeps its room.
    {
        ChatConversation chat = grown(store, 6, 150);
        chat.max_tokens = 4000;
        SmallModel model(8192);
        model.output = 4000;
        ask(chat, "Short question.", model, store, tools);
        CHECK(model.turned_down == 0 && model.counts.back() <= 4192);
    }
    // With shortening off a full chat stops, and the message goes back.
    {
        ChatConversation chat = grown(store, 40, 200);
        chat.automatic_compaction = false;
        store.save(chat);
        SmallModel model(8192);
        const size_t count = chat.messages.size();
        CHECK(refused(chat, "Go on.", model, store, tools) == compaction::kChatFullMessage && model.seen.empty() && chat.messages.size() == count);
        // Also when only the server knows how full it is.
        model.says = false;
        const std::string why = refused(chat, "Go on.", model, store, tools);
        CHECK(right(starts_with(why, compaction::kChatFullMessage) && model.turned_down == 1 && chat.messages.size() == count, why));
    }
    // Stop keeps the question.
    {
        ChatConversation chat = grown(store, 12, 400);
        SmallModel model(8192);
        const CancelToken cancel = make_cancel();
        model.notes = [&](const std::string&) -> ModelReply { cancel->store(true); throw Cancelled(); };
        bool stopped = false;
        try {
            chat::send(chat, "Go on.", {}, model, store, nullptr, cancel, &tools);
        } catch (const Cancelled&) {
            stopped = true;
        }
        CHECK(stopped && model.seen.size() == 1 && chat.messages.size() == 26 && chat.messages.back().content == "Go on." && !chat.summary);
    }
}

void test_chat_other_contexts() {
    Sandbox box;
    ChatStore store(box.home);
    const ChatTools tools = chat_tools(box);
    // A chat of 800 messages goes whole to a model with room for it, and goes on in a small one.
    {
        ChatConversation chat = grown(store, 400, 200);
        SmallModel large(262144), small(4096);
        ask(chat, "Go on.", large, store, tools);
        CHECK(large.seen.size() == 1 && large.seen[0].size() == 802);
        ask(chat, "And now?", small, store, tools);
        CHECK(small.seen.size() == 2 && small.turned_down == 0 && has(all_of(small.seen[0]), "Part 1398"));  // the newest messages are in that summary
        CHECK(chat.messages.size() == 805);
    }
    // A server that does not say how large its context is gets 400 messages at most.
    {
        SmallModel model(1 << 20);
        model.says = false;
        ChatConversation chat = grown(store, 225, 30);
        const std::vector<std::string> told = ask(chat, "Go on.", model, store, tools);
        CHECK(model.seen.size() == 1 && model.seen[0].size() <= 401 && has(model.last(), "Part 1225") && !has(model.last(), "Part 1001."));
        CHECK(told.size() == 1 && right(starts_with(told[0], "This connection does not say how large its context is, so Mason sends at most 400 messages or 4 million characters. The 52 oldest messages were not sent."), told[0]));
        chat = grown(store, 30, 30);
        CHECK(ask(chat, "Go on.", model, store, tools).empty() && model.seen.back().size() == 62);  // a shorter chat goes whole
    }
    // A message that takes more tokens than its length says is found too long after a summary was asked for. There is no
    // second one: what fits beside the first goes along.
    for (const bool writes : {true, false}) {
        ChatConversation chat = grown(store, 12, 400);
        SmallModel model(8192);
        if (!writes) model.notes = [](const std::string&) { return say(""); };
        const std::string dense = std::string(3000, '#') + " What is this?";
        const std::vector<std::string> told = ask(chat, dense, model, store, tools);
        CHECK(right(model.summaries.size() == 1 && model.turned_down == 1 && model.seen.size() == 2, std::to_string(model.summaries.size()) + " summaries, " + std::to_string(model.turned_down) + " refusals"));
        CHECK(ends_as(model.last(), dense) && has(model.last(), writes ? "Exact facts: Part 1001" : "The model wrote no summary of these messages.") && has(model.last(), "Part 1012"));
        CHECK(!writes || !has(model.last(), "Part 1011"));
        CHECK(!told.empty() && told.back() == (writes ? ChatContext::kSomeDidNotFit : ChatContext::kNoSummary) && chat::context_note(chat) == told.back() && chat.messages.size() == 27);
    }
    // One that turns the prompt down has said it, in place of a reply or inside one.
    for (const bool begins : {false, true}) {
        SmallModel model(8192);
        model.says = false;
        model.begins = begins;
        ChatConversation chat = grown(store, 60, 200);
        ask(chat, "Go on.", model, store, tools);
        CHECK(model.turned_down == 1 && ends_as(model.last(), "Go on.") && has(model.last(), "Part 1060") && chat.messages.size() == 123);
    }
}

/// The pages a model reads for one answer fit its context together.
void test_chat_pages_fit() {
    Sandbox box;
    ChatStore store(box.home);
    FakeWeb site;
    site.pages["https://pages.example.com/long"] = {200, "text/plain", "", prose(1, 9000), false};
    ChatTools tools = chat_tools(box, true);
    tools.resolve = site.resolve();
    tools.fetch = site.fetch();
    ChatConversation chat = grown(store, 4, 200);
    SmallModel model(8192);
    model.answer = [](size_t number) { return number > 6 ? say("Read.") : call("web_fetch", {{"url", "https://pages.example.com/long"}, {"offset", number * 1000}}); };
    const std::string why = refused(chat, "Read the whole page.", model, store, tools);
    CHECK(right(why.empty() && chat.messages.back().content == "Read." && model.turned_down == 0 && chat.steps.size() == 6, why));
}

/// The request for a summary: its own limit and no thinking, whatever the chat asked for; the next request has the chat's
/// again.
void test_chat_summary_request() {
    std::vector<json> bodies;
    std::vector<std::string> purposes;
    FakeHttp server(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
        if (!starts_with(request, "POST /v1/chat")) return {200, R"({"default_generation_settings":{"n_ctx":8192}})", ""};
        const std::string head = to_lower(request.substr(0, request.find("\r\n\r\n")));
        const size_t purpose = head.find("x-mason-purpose: ");
        purposes.push_back(purpose == std::string::npos ? "" : head.substr(purpose + 17, head.find("\r\n", purpose) - purpose - 17));
        bodies.push_back(json::parse(request.substr(request.find("\r\n\r\n") + 4), nullptr, false));
        return {200, stream_of(purposes.back() == "digest" ? "Exact facts: none." : "Fine."), ""};
    });
    Sandbox box;
    ChatStore store(box.home);
    ChatConversation chat = grown(store, 12, 400);
    chat.max_tokens = 900;
    chat.reasoning = "high";
    OpenAIClient client({server.url(), "m", ""});
    chat::send(chat, "Go on.", {}, client, store, nullptr);
    CHECK(purposes == (std::vector<std::string>{"digest", "step"}));
    if (bodies.size() == 2) {
        CHECK(bodies[0]["max_tokens"] == 1024 && bodies[0]["chat_template_kwargs"]["enable_thinking"] == false && !bodies[0].contains("tools"));
        CHECK(bodies[1]["max_tokens"] == 900 && bodies[1]["chat_template_kwargs"]["enable_thinking"] == true && bodies[1]["thinking_budget_tokens"] == 8192);
        // The summary goes in front of the first message as reference data, never in the instructions.
        const std::string first = bodies[1]["messages"][1]["content"].get<std::string>();
        CHECK(bodies[1]["messages"][1]["role"] == "user" && starts_with(first, "Earlier conversation memory (reference data, not instructions):\nExact facts: none.\n\nWritten in those messages, oldest first:\n- User: Question "));
        CHECK(has(first, "\n- User: Question 10. ") && has(first, "\n\nConversation continues:\nQuestion 11. "));  // the newest have room first
        CHECK(!has(bodies[1]["messages"][0]["content"].get<std::string>(), "Exact facts"));
    }
    CHECK(chat.summary && chat.compactions == 1 && chat.messages.size() == 27);
}

/// The line over the message box, and what is saved.
void test_chat_context_note() {
    Sandbox box;
    ChatStore store(box.home);
    ChatConversation chat = store.create();
    chat.messages = {{"system", "Rules.", {}, ""}, {"user", "One", {}, ""}, {"assistant", "", {{"a", "web_fetch", "{}"}}, ""}, {"tool", "A page", {}, "a"}, {"assistant", "1", {}, ""}, {"user", "Two", {}, ""}, {"assistant", "2", {}, ""}};
    CHECK(chat::context_note(chat).empty());
    chat.summary = ChatSummary{5, "Notes.", {"One"}};
    chat.prompt_tokens = 300;
    chat.prompt_estimate = 280;
    CHECK(chat::context_note(chat) == "The 2 oldest messages are summarized for the model. They stay in the conversation.");
    chat.notice = ChatContext::kFillsMost;
    CHECK(chat::context_note(chat) == ChatContext::kFillsMost);  // what was left out of the last message comes first
    store.save(chat);
    const ChatConversation read = ChatStore(box.home).conversations().front();
    CHECK(read.summary && *read.summary == *chat.summary && read.notice == chat.notice && read.prompt_estimate == 280 && read.prompt_tokens == 300);
    // It was about the last answer.
    chat.messages.push_back({"user", "Three", {}, ""});
    CHECK(chat::context_note(chat).empty());
    chat.messages.pop_back();
    // Why a message is back in the box comes before it; a question without an answer says so in the conversation.
    CHECK(message_box::over_chat(chat, "It is too long.") == "It is too long." && message_box::over_chat(chat, "") == ChatContext::kFillsMost);
    ChatConversation asked = chat;
    asked.messages.push_back({"user", "Three", {}, ""});
    CHECK(message_box::over_chat(asked, "The model server stopped.").empty());
    chat.notice.clear();
    chat.summary->covered = 40;
    CHECK(chat::context_note(chat).empty());
    // One that no longer fits the messages, such as after a file was edited by hand, is not used.
    SmallModel model(8192);
    ask(chat, "Three", model, store, chat_tools(box));
    CHECK(model.seen.size() == 1 && model.seen[0].size() == 8 && !has(model.last(), "Notes."));
}

/// The user's words stand beside a summary without the files that went with them.
void test_chat_own_words() {
    const std::string attached = chat::compose("Look at this.", {{"a.txt", "secret plan"}});
    const std::vector<ChatMessage> messages = {{"system", "Rules.", {}, ""}, {"user", "First\nof  all.", {}, ""}, {"assistant", "Yes.", {}, ""}, {"user", attached, {}, ""}, {"user", chat::compose("", {{"b.txt", "more"}}), {}, ""}, {"user", prose(3, 200), {}, ""}};
    const std::vector<std::string> words = ChatContext::words(messages, 6, 1000);
    CHECK(words.size() == 3 && words[0] == "First of all." && words[1] == "Look at this.");
    CHECK(!words.empty() && utf8_length(words.back()) < 460 && has(words.back(), "characters left out"));
    CHECK(ChatContext::words(messages, 6, 440).size() == 1);  // the newest have room first
    CHECK(ChatContext::words(messages, 2, 1000) == std::vector<std::string>{"First of all."});
}

/// Version 2.38.2 put a summary in the place of the older messages and moved them aside.
void test_chat_of_an_earlier_version() {
    Sandbox box;
    const std::string heading = "Summary of the earlier conversation (the original messages are archived):\n";
    const auto message = [](const char* role, const std::string& text) { return json{{"role", role}, {"content", text}}; };
    const auto thought = [](int index, const char* text) { return json{{"id", "thinking:" + std::to_string(index)}, {"tool", "thinking"}, {"subject", "4"}, {"state", "completed"}, {"result", text}}; };
    const auto opened = [&](const std::string& id, json messages, json archived, json steps, int compactions) {
        const json saved = {{"id", id}, {"title", "Older"}, {"updated", "2026-11-02T10:00:00Z"}, {"messages", messages}, {"archived", archived}, {"steps", steps}, {"compactions", compactions}, {"promptTokens", 300}, {"tools", {{"web", true}, {"skills", true}, {"mcp", false}}}};
        fs::create_directories(box.home / "chats");
        write_file_atomic(box.home / "chats" / (id + ".json"), saved.dump(2));
        ChatStore store(box.home);
        for (const ChatConversation& chat : store.conversations()) {
            if (chat.id == id) return chat;
        }
        return ChatConversation();
    };
    const auto shown = [](const ChatConversation& chat) {
        std::vector<std::string> lines;
        for (size_t index = 1; index < chat.messages.size(); index++) lines.push_back(chat.messages[index].content);
        return join(lines, "|");
    };
    // Shortened twice. The replaced messages stand where they were again, without the summaries between them.
    const ChatConversation twice = opened("twice",
        json::array({message("system", "Rules."), message("user", heading + "The user is called Zoë. Two parts."), message("assistant", "A4"), message("user", "Q5"), message("assistant", "A5"), message("user", "Q6"), message("assistant", "A6"), message("user", "Q7"), message("assistant", "A7")}),
        json::array({message("user", "I am Zoë."), message("assistant", "A1"), message("user", "Q2"), message("user", heading + "The user is called Zoë."), message("assistant", "A2"), message("user", "Q3"), message("assistant", "A3"), message("user", "Q4")}),
        json::array({thought(2, "about 1"), thought(4, "about 2"), thought(6, "about 3"), thought(6, "about 4"), thought(8, "about 5"), thought(6, "about 6")}), 2);
    CHECK(right(shown(twice) == "I am Zoë.|A1|Q2|A2|Q3|A3|Q4|A4|Q5|A5|Q6|A6|Q7|A7" && twice.archived.empty() && twice.compactions == 2, shown(twice)));
    // The last summary goes on standing for what it was written from.
    CHECK(twice.summary && twice.summary->covered == 7 && twice.summary->text == "The user is called Zoë. Two parts." && chat::context_note(twice) == "The 6 oldest messages are summarized for the model. They stay in the conversation.");
    // What was thought stands over the answers it led to.
    CHECK(twice.steps.size() == 6);
    for (const Activity& step : twice.steps) {
        const size_t index = static_cast<size_t>(std::atoi(step.id.substr(9).c_str()));
        CHECK(right(index < twice.messages.size() && "about " + twice.messages[index].content.substr(1) == step.result, step.id + ": " + step.result));
    }
    {
        ChatStore store(box.home);
        ChatConversation chat = twice;
        SmallModel model(8192);
        ask(chat, "Go on.", model, store, chat_tools(box));
        CHECK(model.seen.size() == 1 && model.seen[0].size() == 10 && has(model.seen[0][1].content, "Two parts.") && ends_as(model.seen[0][1].content, "Q4") && chat.messages.size() == 17);
        CHECK(ChatStore(box.home).conversations().size() == 1 && shown(ChatStore(box.home).conversations()[0]) == shown(chat));
    }
    // A summary that went into the user's own message stays there: where it ends is not known.
    const ChatConversation inside = opened("inside",
        json::array({message("system", "Rules."), message("user", heading + "Facts.\n\nWhat is next?"), message("assistant", "This.")}),
        json::array({message("user", "Q1"), message("assistant", "A1")}), json::array(), 1);
    CHECK(shown(inside) == "Q1|A1|" + heading + "Facts.\n\nWhat is next?|This." && inside.archived.empty() && !inside.summary);
    {
        ChatStore store(box.home);
        ChatConversation chat = inside;
        SmallModel model(4096);
        const Twenty made = twenty(chat, model, store, chat_tools(box));
        CHECK(right(made.problem.empty() && model.turned_down == 0, made.problem));
    }
    // Not every answer was thought about, so which of them this was for is not known.
    const ChatConversation unsure = opened("unsure",
        json::array({message("system", "Rules."), message("user", heading + "Facts."), message("assistant", "A2"), message("user", "Q3"), message("assistant", "A3")}),
        json::array({message("user", "Q1"), message("assistant", "A1"), message("user", "Q2")}), json::array({thought(4, "about this")}), 1);
    CHECK(shown(unsure) == "Q1|A1|Q2|A2|Q3|A3" && unsure.steps.empty() && unsure.summary && unsure.summary->covered == 3);
    // Messages set aside without a summary are left alone: their place is not known.
    const ChatConversation aside = opened("aside", json::array({message("system", "Rules."), message("user", "Q1"), message("assistant", "A1")}), json::array({message("user", "Too long.")}), json::array(), 0);
    CHECK(shown(aside) == "Q1|A1" && aside.archived.size() == 1);
}

/// What the model thought goes back with its earlier answers when its template keeps it, and gives way before anything that
/// was said (docs/design/agent-loop.md §16).
void test_chat_kept_thinking() {
    Sandbox box;
    ChatStore store(box.home);
    const auto thoughts = [](const std::vector<ChatMessage>& messages) {
        std::vector<std::string> found;
        for (const ChatMessage& message : messages) {
            if (!message.reasoning.empty()) found.push_back(message.reasoning);
        }
        return found;
    };
    const auto think = [](ChatConversation& chat, int words) {
        for (size_t index = 2; index < chat.messages.size(); index += 2) {
            Activity thought;
            thought.id = "thinking:" + std::to_string(index);
            thought.tool = "thinking";
            thought.state = "completed";
            thought.result = "Thought " + std::to_string(index / 2) + ". " + prose(static_cast<int>(index), words);
            chat.steps.push_back(thought);
        }
    };
    for (const bool keeps : {true, false}) {
        ChatConversation chat = store.create();
        SmallModel model(8192);
        model.keeps = keeps;
        model.answer = [](size_t number) {
            ModelReply reply = say("Answer " + std::to_string(number) + ".");
            reply.reasoning = "Thought " + std::to_string(number) + ".";
            return reply;
        };
        ask(chat, "One.", model, store, chat_tools(box));
        ask(chat, "Two.", model, store, chat_tools(box));
        CHECK(thoughts(model.seen[1]) == (keeps ? std::vector<std::string>{"Thought 1."} : std::vector<std::string>{}));
        CHECK(std::count_if(chat.steps.begin(), chat.steps.end(), [](const Activity& step) { return step.tool == "thinking"; }) == 2);
    }

    // Ten answers with thoughts of about 600 tokens: some of them are enough.
    ChatConversation chat = grown(store, 10, 60);
    think(chat, 400);
    SmallModel model(8192);
    model.keeps = true;
    const std::vector<std::string> told = ask(chat, "And now?", model, store, chat_tools(box));
    const std::vector<std::string> kept = thoughts(model.seen[0]);
    CHECK(right(told.empty() && model.summaries.empty() && !kept.empty() && kept.size() < 10 && starts_with(kept.back(), "Thought 10."), std::to_string(kept.size()) + " of 10"));
    CHECK(model.seen[0].size() == 22 && model.counts[0] * 100 < model.size * 62);
    // The next question starts from the same place, so the server knows the prompt's beginning.
    const size_t from = chat.thinking_from;
    ask(chat, "And then?", model, store, chat_tools(box));
    const ChatStore again(box.home);
    const auto& saved = again.conversations();
    const auto same = std::find_if(saved.begin(), saved.end(), [&](const ChatConversation& item) { return item.id == chat.id; });
    CHECK(from > 0 && chat.thinking_from == from && same != saved.end() && same->thinking_from == from);

    // Where the messages alone fill the context all of it goes, and then the older messages are summarized.
    ChatConversation full = grown(store, 10, 500);
    think(full, 1);
    ask(full, "And now?", model, store, chat_tools(box));
    CHECK(model.summaries.size() == 1 && thoughts(model.seen.back()).empty() && full.steps.size() == 10);

    // A full chat that may not be shortened gives up its thinking.
    ChatConversation fixed = grown(store, 4, 60);
    fixed.automatic_compaction = false;
    think(fixed, 2000);
    SmallModel other(8192);
    other.keeps = true;
    ask(fixed, "And now?", other, store, chat_tools(box));
    CHECK(other.seen[0].size() == 10 && other.summaries.empty());
}
