// A reply that repeats itself is stopped, and a model that is squeezed too far says so (docs/design/repeating-replies.md).
// shared/tests/repeating-replies.json holds the cases every platform runs.

namespace repeating_replies {
const std::string kLine = "- The site will be a simple, single-page, and will have no external links.\n";
std::string many(const std::string& text, int times) {
    std::string all;
    for (int number = 1; number <= times; number++) all += replace_all(text, "{n}", std::to_string(number));
    return all;
}
const json& shared() {
    static const json cases = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "repeating-replies.json"));
    return cases;
}
/// How many UTF-16 units a UTF-8 text has. A character that is cut off at its end is not there yet.
size_t units(const std::string& text) {
    size_t count = 0;
    for (size_t at = 0; at < text.size();) {
        const unsigned char byte = static_cast<unsigned char>(text[at]);
        at += byte >= 0xF0 ? 4 : byte >= 0xE0 ? 3 : byte >= 0xC0 ? 2 : 1;
        if (at <= text.size()) count += byte >= 0xF0 ? 2 : 1;
    }
    return count;
}
/// A reply that arrives in small pieces, the way a model writes. It has no end: only one that is stopped gets past it.
std::string pieces(const std::string& text, const std::function<json(const std::string&)>& delta, size_t size = 7) {
    std::string stream;
    for (size_t at = 0; at < text.size(); at += size) stream += stream_event(delta(text.substr(at, size)));
    return stream;
}
json content(const std::string& piece) { return {{"content", piece}}; }
json thought(const std::string& piece) { return {{"reasoning_content", piece}}; }
json arguments(const std::string& piece) { return {{"tool_calls", json::array({{{"index", 0}, {"function", {{"arguments", piece}}}}})}}; }
json call(int index, const std::string& name, const std::string& text) {
    return {{"tool_calls", json::array({{{"index", index}, {"id", "c" + std::to_string(index)}, {"type", "function"}, {"function", {{"name", name}, {"arguments", text}}}}})}};
}
/// Answers each chat request with the next of these, and the last one from then on, and keeps what it was asked.
struct Asked {
    std::vector<std::string> replies;
    std::vector<json> bodies;
    RawHttp http;
    explicit Asked(std::vector<std::string> given)
        : replies(std::move(given)), http([this](const std::string& request) -> RawHttp::Reply {
              if (!starts_with(request, "POST /v1/chat")) return {"HTTP/1.1 404 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"};
              bodies.push_back(json::parse(request.substr(request.find("\r\n\r\n") + 4)));
              return {"HTTP/1.1 200 X\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n" + replies[std::min(bodies.size(), replies.size()) - 1]};
          }) {}
};
}  // namespace repeating_replies

void test_repeating_texts() {
    using namespace repeating_replies;
    for (const json& one : shared()["texts"]) {
        std::string text;
        for (const json& part : one["parts"]) text += many(part[0], part[1]);
        for (const size_t size : {size_t{1}, size_t{3}, size_t{399}, size_t{400}, size_t{401}, size_t{5000}, text.size()}) {
            ReplyRepeats watch(one["kind"] == "written");
            size_t fed = 0;
            while (fed < text.size() && !watch.found()) {
                watch.add(std::string_view(text).substr(fed, size));
                fed += std::min(size, text.size() - fed);
            }
            const json kept = watch.found() ? json(units(text.substr(0, fed)) - watch.excess()) : json();
            CHECK(kept == one["keeps"]);
            if (kept != one["keeps"]) std::cerr << "  " << one["name"] << " in pieces of " << size << ": wanted " << one["keeps"] << ", got " << kept << "\n";
        }
    }
    for (const json& one : shared()["calls"]) {
        bool stopped = false;
        try {
            StreamAssembler assembler;
            int index = 0;
            for (const json& each : one["calls"]) {
                for (int number = 1; number <= each[2].get<int>(); number++, index++) {
                    std::string line = stream_event(call(index, each[0], replace_all(each[1], "{n}", std::to_string(number))));
                    assembler.feed(trim(line));
                }
            }
            assembler.finish();
        } catch (const ReplyRepeated&) {
            stopped = true;
        }
        CHECK(stopped == one["stops"].get<bool>());
        if (stopped != one["stops"].get<bool>()) std::cerr << "  " << one["name"] << "\n";
    }
}

void test_squeezed_models() {
    using namespace repeating_replies;
    for (const json& one : shared()["squeezed"]) {
        MemoryProfile profile;
        profile.numbers = one["numbers"];
        profile.layer_bits = one["layerBits"];
        const bool far = one["tooFar"];
        const model_card::Line line = model_card::coding_line(65536, nullptr, profile);
        CHECK(profile.squeezed_too_far() == far && line.text == (far ? "Squeezed too far to follow instructions. Try a 4-bit size." : "Enough for coding sessions") && line.tone == (far ? Tone::Tight : Tone::Good));
    }
    CHECK(model_card::coding_line(2048, nullptr, {}).text == "Small for coding. Short chats only.");
    for (const json& one : shared()["lists"]) {
        std::vector<gguf::Listed> list;
        for (const json& tensor : one["tensors"]) list.push_back({tensor[0], tensor[1], tensor[2], tensor[3]});
        const std::optional<gguf::Tensors> known = gguf::add_up(list, 0, one["file"]);
        const std::optional<gguf::Tensors> both = gguf::sum({known, known});
        const double numbers = one["numbers"], bits = one["layerBits"];
        CHECK(known && both && known->numbers == numbers && std::abs(known->layer_bits() - bits) < .001 && both->numbers == 2 * numbers && std::abs(both->layer_bits() - bits) < .001);
        if (known && std::abs(known->layer_bits() - bits) >= .001) std::cerr << "  " << one["name"] << ": " << known->layer_bits() << "\n";
    }
    // Another build of the same model has the same numbers in fewer bits.
    MemoryProfile fine;
    fine.numbers = 4e9;
    fine.layer_bits = 4.8;
    fine.weight_bytes = 2.4e9;
    fine.tensors = gguf::Tensors{};
    fine.tensors->layers = {2.4e9};
    fine.tensors->numbers = fine.tensors->squeezed_numbers = 4e9;
    fine.tensors->squeezed_bytes = 2.4e9;
    HubBuild small;
    small.bytes = 1'200'000'000;
    const MemoryProfile other = hub::scaled(fine, 2.4e9, small, std::nullopt);
    CHECK(!fine.squeezed_too_far() && other.squeezed_too_far() && std::abs(other.layer_bits - 2.4) < .001);
}

void test_repeating_replies() {
    using namespace repeating_replies;
    const std::string said = "It is built.";
    std::string calls;
    for (int index = 0; index < 60; index++) calls += stream_event(call(index, "read_file", R"({"path":"a.txt"})"));
    const std::vector<std::pair<std::string, std::string>> loops = {
        {"its words", pieces("I will build it.\n\n" + many(kLine, 400), content)},
        {"its thinking", pieces(many("So 17 + 26 is 43. The answer is 43. ", 900), thought)},
        {"a file it writes", stream_event(call(0, "write_file", "{\"path\":\"index.html\",\"content\":\"<html>\\n")) + pieces(many("</body>\\n</html>\\n", 900), arguments, 11)},
        {"the same call", calls},
    };
    Sandbox box;
    box.write("a.txt", "alpha\n");
    SessionStore store(box.home);
    const auto run = [&](Asked& server, const std::function<void(const AgentEvent&)>& emit = [](const AgentEvent&) {}) {
        OpenAIClient client({server.http.url(), "m", ""});
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        Agent agent(store, client, nullptr, emit);
        agent.retry_unit = std::chrono::milliseconds(1);
        agent.run(session, "Build me a site.");
        return session;
    };
    for (const auto& [how, body] : loops) {
        // It is stopped and asked again, and the model never reads its own loop.
        Asked server({body, body, stream_of(said)});
        live::Turn shown;
        shown.start();
        const Session session = run(server, [&](const AgentEvent& event) { shown.apply(event); });
        CHECK(session.state == "Completed" && session.turns.back().answer == said && server.bodies.size() == 3 && session.activities.empty());
        if (session.state != "Completed") std::cerr << "  " << how << ": " << session.state << " " << session.detail << "\n";
        if (server.bodies.size() == 3) {
            const std::string last = server.bodies[2].dump();
            size_t notes = 0;
            for (const json& message : server.bodies[2]["messages"]) notes += message["role"] == "user" && starts_with(message["content"].get<std::string>(), ReplyRepeats::kAskAgain);
            CHECK(notes == 2 && last.find("single-page, and will") == std::string::npos && server.bodies[1]["repeat_penalty"] == 1.18 && !server.bodies[0].contains("repeat_penalty"));
        }
        CHECK(std::count_if(session.turns.back().caught.begin(), session.turns.back().caught.end(), [](const Caught& entry) { return entry.kind == "loop"; }) == 2);
        // What it wrote leaves the thread.
        CHECK(std::all_of(shown.items.begin(), shown.items.end(), [&](const live::Item& item) { return item.kind != live::ItemKind::Tool && item.kind != live::ItemKind::Thinking && (item.kind != live::ItemKind::Text || trim(item.text) == said); }));

        // The third in a row ends the run.
        Asked never({body});
        const Session stuck = run(never);
        CHECK(stuck.state == "Stopped" && never.bodies.size() == 3 && stuck.ending && stuck.ending->code == "model_loop" && stuck.repeat_stop && stuck.repeat_stop->tool.empty() && stuck.repeat_stop->times == 3);
        CHECK(ends_with(stuck.detail, " kept repeating itself, so Mason stopped it. Nothing was changed.") && stuck.repeat_stop &&
              ends_with(stuck.repeat_stop->explanation(), " wrote the same text over and over, 3 replies in a row. Mason stopped here instead of looping. Nothing was changed."));
    }
    // Only replies in a row count, and the work so far is kept.
    const std::string writes = stream_event(call(0, "write_file", R"({"path":"b.txt","content":"beta\n"})")) + stream_event(json::object(), "tool_calls") + "data: [DONE]\n\n";
    Asked between({loops[0].second, loops[0].second, writes, loops[0].second});
    const Session mixed = run(between);
    CHECK(between.bodies.size() == 6 && mixed.ending && mixed.ending->code == "model_loop" && ends_with(mixed.detail, "Your work so far is kept.") && box.read("b.txt") == "beta\n");
    // A file with the same line many times is written.
    const std::string list = "<ul>\n" + many("  <li>Lorem ipsum dolor sit amet</li>\n", 60) + "</ul>\n";
    Asked page({stream_event(call(0, "write_file", json({{"path", "list.html"}, {"content", list}}).dump())) + stream_event(json::object(), "tool_calls") + "data: [DONE]\n\n", stream_of("Done.")});
    CHECK(run(page).state == "Completed" && box.read("list.html") == list);

    // Chat says so and keeps the question. An answer may say the same line forty times.
    ChatStore chats(box.home);
    Asked looping({loops[0].second});
    OpenAIClient client({looping.http.url(), "m", ""});
    ChatConversation chat = chats.create();
    std::string why;
    try {
        chat::send(chat, "Tell me.", {}, client, chats, nullptr);
    } catch (const std::exception& error) {
        why = error.what();
    }
    CHECK(why == "The model kept repeating itself, so Mason stopped the reply. Try again, or choose another model." && chat.messages.back().role == "user" && looping.bodies.size() == 1);
    Asked poem({stream_of(many(kLine, 40))});
    OpenAIClient poet({poem.http.url(), "m", ""});
    ChatConversation verses = chats.create();
    chat::send(verses, "Say it forty times.", {}, poet, chats, nullptr);
    CHECK(trim(verses.messages.back().content) == trim(many(kLine, 40)));
}
