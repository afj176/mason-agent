// Stop takes back the question that is open (docs/design/review-fixes.md §16). Nobody said no, so the model doesn't read
// one when the request goes on.

namespace {
struct StopKind {
    const char* name;
    const char* asks;
    std::vector<ModelReply> steps;
    Permission level = Permission::WorkspaceEdits;
    std::function<void(Sandbox&, Agent&)> prepare = nullptr;
};

/// One request, stopped at its first question the way the window and `mason` stop it.
Session stopped_at(const StopKind& kind, Sandbox& box) {
    box.write("a.txt", "one\n");
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), kind.level);
    ScriptedModel model;
    model.replies.assign(kind.steps.begin(), kind.steps.end());
    model.replies.push_back(say("Done."));
    const CancelToken stop = make_cancel();
    std::vector<std::string> asked;
    Agent agent(store, model, [&](const ApprovalRequest& request) {
        asked.push_back(request.tool);
        stop->store(true);
        return false;
    }, [](const AgentEvent&) {});
    if (kind.prepare) kind.prepare(box, agent);
    agent.run(session, "Do it.", stop);
    if (asked != std::vector<std::string>{kind.asks} || session.state != "Stopped") std::cout << "    " << kind.name << ": asked " << join(asked, ", ") << "; " << session.state << "\n";
    CHECK(asked == std::vector<std::string>{kind.asks} && session.state == "Stopped");
    return session;
}
}  // namespace

static void test_stop_at_a_question() {
    FakeWeb site;
    site.pages["https://shop.example/page"] = {200, "text/html", "", "<p>A shop.</p>", false};
    const auto web = [&](Sandbox&, Agent& agent) { agent.set_web(site.resolve(), site.fetch()); };
    const auto server = [](const std::string& endpoint) {
        return [endpoint](Sandbox& box, Agent&) {
            McpServer notes;
            notes.name = "notes";
            notes.endpoint = endpoint;
            notes.tools = {"find"};
            mcp::save({notes}, box.home);
        };
    };
    const auto computer = [](Sandbox& box, Agent& agent) {
        computer::Settings settings;
        settings.enabled = true;
        settings.save(box.home);
        agent.set_computer(std::make_shared<FakeComputer>());
    };
    const std::string patch = "*** Begin Patch\n*** Update File: a.txt\n@@\n-one\n+two\n*** End Patch";
    const ModelReply find = call("mcp_call", {{"server", "notes"}, {"tool", "find"}, {"arguments_json", "{}"}});
    const std::vector<StopKind> kinds = {
        {"a command", "run_command", {call("run_command", {{"command", "echo x > made.txt"}})}},
        {"an edit", "edit_file", {call("edit_file", {{"path", "a.txt"}, {"old_text", "one"}, {"new_text", "two"}})}, Permission::ReviewEdits},
        {"a new file", "write_file", {call("write_file", {{"path", "made.txt"}, {"content", "x\n"}})}, Permission::ReviewEdits},
        {"a patch", "apply_patch", {call("apply_patch", {{"input", patch}})}, Permission::ReviewEdits},
        {"a site", "network", {call("web_fetch", {{"url", "https://shop.example/page"}})}, Permission::WorkspaceEdits, web},
        {"a tool of an MCP server", "mcp_call", {find}, Permission::WorkspaceEdits, server("http://127.0.0.1:9/mcp")},
        {"an MCP server on another computer", "mcp_host", {find}, Permission::WorkspaceEdits, server("https://mcp.example.invalid/mcp")},
        {"a helper's command", "run_command", {call("delegate_task", {{"task", "Make a file."}, {"files", {"b.txt"}}}), call("run_command", {{"command", "echo x > made.txt"}})}},
        {"an app", "request_app_access", {call("request_app_access", {{"app", "Paint"}, {"reason", "To draw."}})}, Permission::WorkspaceEdits, computer},
        {"the clipboard", "request_app_access", {call("computer", {{"actions", {{{"action", "read_clipboard"}}}}})}, Permission::WorkspaceEdits, computer},
    };
    for (const StopKind& kind : kinds) {
        Sandbox box;
        const Session session = stopped_at(kind, box);
        std::string read;
        for (const ChatMessage& message : session.messages) read += message.role == "tool" ? message.content + "\n" : "";
        const bool said_no = contains_text(read, "declined") || contains_text(read, "did not") || contains_text(read, "said no");
        const bool as_stopped = !session.activities.empty() && session.activities.back().state == "failed" && contains_text(session.activities.back().result, "Stopped");
        if (said_no || !as_stopped || !contains_text(read, "Stopped")) std::cout << "    " << kind.name << ": " << read << "\n";
        CHECK(!said_no && as_stopped && contains_text(read, "Stopped"));
        CHECK(!fs::exists(box.project / "made.txt") && box.read("a.txt") == "one\n");
    }

    // Mason asks before it runs the project's own check below Auto. Stop there ends the request, not only the question.
    Sandbox box;
    const Session checked = stopped_at({"the project's check", "run_workflow", {call("write_file", {{"path", "b.txt"}, {"content", "bee\n"}})}, Permission::WorkspaceEdits, [](Sandbox& at, Agent&) {
        at.write("mason.workflows.json", R"J({"version": 1, "workflows": {"gate": {"executable": "sh", "arguments": ["-c", "true"], "beforeVerify": true}}})J");
        policies::command("hooks on", Workspace(at.project.string()), at.home);
        trust::accept(Workspace(at.project.string()).root(), at.home);
    }}, box);
    CHECK(box.read("b.txt") == "bee\n" && checked.verification != "Project verification passed");

    // In a chat the question goes the same way.
    ChatStore chats(box.home);
    ChatConversation chat = chats.create();
    ScriptedModel model;
    model.replies = {call("web_fetch", {{"url", "https://shop.example/page"}}), say("Done.")};
    const CancelToken stop = make_cancel();
    ChatTools tools;
    tools.home = box.home;
    tools.resolve = site.resolve();
    tools.fetch = site.fetch();
    tools.approve = [&](const ApprovalRequest&) { stop->store(true); return ChatAnswer::No; };
    CHECK_THROWS(chat::send(chat, "What does it say?", {}, model, chats, nullptr, stop, &tools));
    std::string told;
    for (const ChatMessage& message : chat.messages) told += message.role + ": " + message.content + "\n";
    // The call keeps an answer: a server turns down a conversation with an open one.
    CHECK(chat.messages.back().role == "tool" && chat.messages.back().content == "Error: Stopped by the user." && !contains_text(told, "declined"));
    CHECK(!chat.steps.empty() && chat.steps.back().state == "failed" && !contains_text(chat.steps.back().subject, "denied"));
}
