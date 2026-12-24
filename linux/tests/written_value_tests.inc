// The values of a call written as <function=…><parameter=…> (docs/design/review-fixes.md §11): where a tool takes text, it
// gets the text as it was written, whatever it looks like.

void test_written_values() {
    const auto qwen = tool_call_markers(kQwenTemplate);
    const auto block = [](const std::string& tool, const std::vector<std::pair<std::string, std::string>>& parameters) {
        std::string text = "<function=" + tool + ">\n";
        for (const auto& [name, value] : parameters) text += "<parameter=" + name + ">\n" + value + "\n</parameter>\n";
        return text + "</function>";
    };
    for (const std::string content : {"{\n  \"name\": \"shop\",\n  \"private\": true\n}", "[1, 2]", "10", "true", "null", "\"10\"", " 10 ", "\nfirst\n\nlast\n\n"}) {
        const std::string written = block("write_file", {{"path", "package.json"}, {"content", content}});
        for (const std::string& reply : {written, "<tool_call>\n" + written + "\n</tool_call>"}) {
            const std::vector<ToolCall> calls = recover_tool_calls(reply, Agent::tools(), qwen);
            CHECK(calls.size() == 1 && json::parse(calls[0].arguments) == json({{"path", "package.json"}, {"content", content}}));
        }
    }
    const std::vector<ToolCall> part = recover_tool_calls(block("read_file", {{"path", "2026"}, {"limit", "40"}}), Agent::tools(), qwen);
    CHECK(part.size() == 1 && json::parse(part[0].arguments) == json({{"path", "2026"}, {"limit", 40}}));
    // The ways a server's own tools say that they take text, some of it left out when there is none.
    const json fields = json::parse(R"({"text":{"type":"string"},"title":{"anyOf":[{"type":"string"},{"type":"null"}]},"tag":{"type":["string","null"]},"either":{"type":["string","number"]},"count":{"anyOf":[{"type":"integer"},{"type":"null"}]},"open":{}})");
    const std::vector<ToolSpec> notes = {{"mcp__notes__add", "", {{"type", "object"}, {"properties", fields}}}};
    std::vector<std::pair<std::string, std::string>> tens;
    for (const auto& [name, schema] : fields.items()) tens.emplace_back(name, "10");
    const std::vector<ToolCall> added = recover_tool_calls(block("mcp__notes__add", tens), notes, qwen);
    CHECK(added.size() == 1 && json::parse(added[0].arguments) == json::parse(R"({"text":"10","title":"10","tag":"10","either":10,"count":10,"open":10})"));

    // A whole run: a package.json is written, and 10 becomes 20.
    Sandbox box;
    box.write("limits.js", "const most = 10;\n");
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    QwenModel model;
    const std::string package = R"({"name":"shop","version":"1.0.0"})";
    model.replies = {say(block("write_file", {{"path", "package.json"}, {"content", package}})), say(block("read_file", {{"path", "limits.js"}})), say(block("edit_file", {{"path", "limits.js"}, {"old_text", "10"}, {"new_text", "20"}})), say("Done.")};
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Add a package.json and raise the limit.");
    CHECK(session.state == "Completed" && fs::exists(box.project / "package.json") && box.read("package.json") == package && box.read("limits.js") == "const most = 20;\n");
}
