// Where a value ends in a call written as <function=…><parameter=…> (docs/design/review-fixes.md §11): the file being
// written may hold the same tags. shared/tests/parameter-ends.json holds the cases every platform runs.

void test_parameter_ends() {
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "parameter-ends.json"));
    const auto qwen = tool_call_markers(kQwenTemplate);
    const auto each = [&](const char* list, const std::function<void(const std::string&)>& use) {
        CHECK(!shared[list].empty());
        for (const json& one : shared[list]) use(one.get<std::string>());
    };
    const auto wrote = [](const WrittenCalls& read, const std::string& reply, const std::string& content) {
        const bool two = reply.find("b.txt") != std::string::npos;
        const bool right = read.calls.size() == (two ? 2u : 1u) && read.calls[0].name == "write_file" && json::parse(read.calls[0].arguments) == json({{"path", "notes.md"}, {"content", content}}) && !read.calls[0].cut &&
                           (!two || (read.calls[1].name == "read_file" && json::parse(read.calls[1].arguments) == json({{"path", "b.txt"}}) && !read.calls[1].cut));
        if (!right) std::cerr << "  the reply " << reply << "\n";
        CHECK(right);
    };
    each("texts", [&](const std::string& text) {
        each("calls", [&](const std::string& call) {
            each("whole", [&](const std::string& reply) {
                const std::string written = replace_all(replace_all(reply, "{call}", call), "{text}", text);
                wrote(written_calls(written, Agent::tools(), qwen, false), written, text);
            });
        });
        // Half a file isn't written, and what stands in it isn't run.
        each("cut", [&](const std::string& reply) {
            const std::string written = replace_all(reply, "{text}", text);
            const WrittenCalls read = written_calls(written, Agent::tools(), qwen, true);
            const bool right = read.calls.size() == 1 && read.calls[0].name == "write_file" && read.calls[0].cut;
            if (!right) std::cerr << "  the cut reply " << written << "\n";
            CHECK(right);
        });
        // A whole run writes the file.
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        QwenModel model;
        model.replies = {say(replace_all(replace_all(shared["whole"][1], "{call}", shared["calls"][0]), "{text}", text)), say("Done.")};
        Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Write the notes.");
        CHECK(session.state == "Completed" && fs::exists(box.project / "notes.md") && box.read("notes.md") == text);
    });
    // Models also leave out the end of a call, or write a sentence between two values.
    each("loose", [&](const std::string& reply) { wrote(written_calls(reply, Agent::tools(), qwen, false), reply, "Hello."); });
}
