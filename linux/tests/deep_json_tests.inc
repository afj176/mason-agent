// JSON from outside that nests too deep counts as text that can't be read. Copying or writing it would fill the stack, and
// that ends Mason with everything in it.

void test_deep_json() {
    const auto nested = [](size_t depth) { return std::string(depth, '[') + std::string(depth, ']'); };
    CHECK(outside_json(nested(kDeepestJson)).is_array() && outside_json(nested(kDeepestJson + 1)).is_discarded());
    const std::string deep = nested(200000), quoted = json{{"text", std::string(2000, '[') + "\"" + std::string(2000, '{')}}.dump();
    CHECK(outside_json(deep).is_discarded() && outside_json(std::string(200000, '{')).is_discarded() && outside_json("[" + deep).is_discarded());
    CHECK(outside_json(quoted).is_object());  // brackets in a text are text

    // A model's server: its error, a piece of its reply, and the arguments of a call.
    Sandbox box;
    SessionStore store(box.home);
    const std::string root = Workspace(box.project.string()).root();
    const auto run = [&](std::vector<std::tuple<int, std::string, std::string>> replies) {
        ScriptedServer server(std::move(replies));
        OpenAIClient client(server.endpoint());
        Session session = store.create(root, Permission::WorkspaceEdits);
        Agent agent(store, client, nullptr, [](const AgentEvent&) {});
        agent.retry_unit = std::chrono::milliseconds(1);
        agent.run(session, "What does calc.py do?");
        return session;
    };
    CHECK(run({{400, "{\"error\":" + deep + "}", ""}}).state == "Failed");
    const std::string call = "{\"index\":0,\"id\":\"a\",\"type\":\"function\",\"function\":{\"name\":\"read_file\",\"arguments\":";
    const Session as_object = run({{200, odd_replies::wire_calls(call + "{\"path\":" + deep + "}}}") + odd_replies::kEnd, ""}, {200, stream_of("It adds."), ""}});
    CHECK(as_object.state == "Completed" && as_object.turns.back().answer == "It adds.");
    // Numbered: the same bracket over and over is stopped before anyone reads it (repeating_reply_tests.inc).
    std::string open, close;
    for (int level = 0; level < 200000; level++) {
        open += "[" + std::to_string(level) + ",";
        close += "," + std::to_string(level) + "]";
    }
    const std::string counted = open + "0" + close;
    for (const std::string& arguments : {"{\"path\":" + counted + "}", "{\"path\":\"calc.py\",\"limit\":" + open, counted}) {
        const Session as_text = run({{200, odd_replies::wire_calls(call + json(arguments).dump() + "}}") + odd_replies::kEnd, ""}, {200, stream_of("It adds."), ""}});
        CHECK(as_text.state == "Completed" && as_text.turns.back().answer == "It adds." && as_text.activities.size() == 1 && as_text.activities[0].state == "failed");
        // It would be sent again with every request.
        CHECK(std::none_of(as_text.messages.begin(), as_text.messages.end(), [](const ChatMessage& message) { return std::any_of(message.tool_calls.begin(), message.tool_calls.end(), [](const ToolCall& made) { return nests_too_deep(made.arguments); }); }));
    }
    const std::string written = "{\"name\":\"read_file\",\"arguments\":{\"path\":" + deep + "}}";
    for (const std::string& reply : {"<tool_call>" + written + "</tool_call>", "```json\n" + written + "\n```", "{\"version\":2,\"message\":\"Reading.\",\"tools\":[" + written + "]}", "<function=read_file>\n<parameter=limit>\n" + deep + "\n</parameter>\n</function>"}) {
        (void)recover_tool_calls(reply, Agent::tools(), tool_call_markers(kQwenTemplate));
    }

    // A tool server: its list, its answer, and what the model gives it as text.
    FakeHttp http(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
        const json body = json::parse(request.substr(request.find("\r\n\r\n") + 4), nullptr, false);
        if (!body.is_object() || !body.contains("id")) return {202, "", ""};
        const auto result = [&](const std::string& value) { return "{\"jsonrpc\":\"2.0\",\"id\":" + body["id"].dump() + ",\"result\":" + value + "}"; };
        if (body["method"] == "initialize") return {200, result(R"({"protocolVersion":"2025-06-18","capabilities":{}})"), ""};
        if (body["method"] == "tools/list") return {200, result("{\"tools\":[{\"name\":\"find\",\"inputSchema\":{\"type\":\"object\",\"properties\":" + deep + "}}]}"), ""};
        return {200, result("{\"content\":[{\"type\":\"text\",\"text\":\"hi\"}],\"structuredContent\":" + deep + "}"), ""};
    });
    McpServer server;
    server.name = "docs";
    server.endpoint = http.url() + "mcp";
    server.tools = {"find"};
    CHECK(mcp_servers::said([&] { mcp::discover(server); }) == "docs did not answer tools/list.");
    CHECK(mcp_servers::said([&] { mcp::call(server, "find", json::object()); }) == "docs did not answer tools/call.");
    StepRun given;
    mcp::save({server}, given.box.home);
    given.run({::call("mcp_call", {{"server", "docs"}, {"tool", "find"}, {"arguments_json", "{\"a\":" + deep + "}"}})});
    CHECK(given.went_on() && given.state(0) == "failed" && contains_text(given.result(0), "arguments_json must be a JSON object."));

    // Files of the project.
    box.write(".mcp.json", "{\"mcpServers\":" + nested(100000) + "}");  // the most it may hold is 256 KiB
    CHECK(mcp::import_project(root, box.home) == "This project's .mcp.json can't be read.");
    box.write("mason.workflows.json", "{\"version\":1,\"workflows\":" + deep + "}");
    CHECK_THROWS(workflows::load(Workspace(root)));
    CHECK(hooks::parse("{\"hooks\":" + deep + "}", "hooks.json", true).empty());
    box.write("schema.json", "{\"items\":" + deep + "}");
    std::string said;
    CHECK(script::run({"exec", "--workspace", root, "--prompt", "Count", "--output-schema", root + "/schema.json"}, [&](const std::string& line) { said += line; }, nullptr) == 1);
    CHECK(contains_text(said, "The output schema is not a JSON object."));

    // What Mason saved, in its own folder or in the project's.
    box.write("saved.json", deep);
    CHECK(saved_file::read_or_nothing(box.project / "saved.json", saved_file::list).empty() && saved_file::problem(box.project / "saved.json", "The saved notes", saved_file::list) == "The saved notes could not be read: saved.json.");
}
