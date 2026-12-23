// After you say no (docs/design/review-fixes.md §8): it holds for that host, for exactly that command and for exactly
// that edit, until the user writes a message or answers a question. Helpers share it with their run.

void test_after_no() {
    const auto edit = [](const std::string& from, const std::string& to) { return call("edit_file", {{"path", "calc.py"}, {"old_text", from}, {"new_text", to}}); };
    const auto subjects = [](const StepRun& run) {
        std::vector<std::string> said;
        for (const ApprovalRequest& request : run.asked) said.push_back(request.subject);
        return said;
    };
    const auto detail_with = [](const std::string& part) { return [part](const ApprovalRequest& request) { return contains_text(request.detail, part); }; };

    // Exactly that edit: another one of the same file is a new question, the same one is not asked about again.
    StepRun edits(Permission::ReviewEdits);
    edits.answer = detail_with("a * b");
    edits.run({edit("a - b", "a + b"), edit("a - b", "a + b"), call("edit_file", {{"path", "./calc.py"}, {"edits", {{{"old_text", "a - b"}, {"new_text", "a + b"}}}}}), edit("a - b", "a * b")});
    CHECK(edits.asked.size() == 2 && edits.state(0) == "denied" && edits.state(1) == "denied" && edits.result(1) == edits.result(0) && edits.state(2) == "denied" && edits.state(3) == "completed" && edits.went_on() && contains_text(edits.box.read("calc.py"), "a * b"));
    StepRun files(Permission::ReviewEdits);
    files.answer = detail_with("second");
    const auto write = [](const std::string& path, const std::string& content) { return call("write_file", {{"path", path}, {"content", content}}); };
    files.run({write("new.txt", "first\n"), write("./new.txt", "first\n"), write("new.txt", "second\n"), write("other.txt", "first\n")});
    CHECK(subjects(files) == (std::vector<std::string>{"new.txt", "new.txt", "other.txt"}) && files.box.read("new.txt") == "second\n" && !fs::exists(files.box.project / "other.txt") && files.went_on());
    StepRun patches(Permission::ReviewEdits);
    patches.answer = detail_with("a * b");
    const auto patch = [](const std::string& to) { return "*** Begin Patch\n*** Update File: calc.py\n def add(a, b):\n-    return a - b\n+    return " + to + "\n*** End Patch"; };
    patches.run({call("apply_patch", {{"input", patch("a + b")}}), call("apply_patch", {{"patch", patch("a + b") + "\n"}}), call("apply_patch", {{"input", patch("a * b")}})});
    CHECK(patches.asked.size() == 2 && patches.state(1) == "denied" && patches.state(2) == "completed" && patches.went_on());
    // Several different edits said no to are not the model being stuck; the same one again and again is, after one question.
    StepRun thrice(Permission::ReviewEdits);
    thrice.answer = [](const ApprovalRequest&) { return false; };
    thrice.run({edit("a - b", "1"), edit("a - b", "2"), edit("a - b", "3"), edit("a - b", "4")});
    CHECK(thrice.asked.size() == 4 && thrice.went_on());
    StepRun stubborn(Permission::ReviewEdits);
    stubborn.answer = thrice.answer;
    stubborn.run({edit("a - b", "1"), edit("a - b", "1"), edit("a - b", "1"), edit("a - b", "1")});
    CHECK(stubborn.asked.size() == 1 && stubborn.session.ending && stubborn.session.ending->code == "model_stuck");

    // Exactly that command, whatever its time limit; in another folder it is another question.
    StepRun commands;
    fs::create_directories(commands.box.project / "web");
    commands.answer = [](const ApprovalRequest& request) { return request.subject == "echo b"; };
    commands.run({call("run_shell", {{"command", "echo a"}}), call("run_shell", {{"command", "echo a"}, {"timeout_seconds", 20}}), call("run_shell", {{"command", "echo a"}, {"directory", "web"}}), call("run_shell", {{"command", "echo b"}})});
    CHECK(subjects(commands) == (std::vector<std::string>{"echo a", "echo a", "echo b"}) && commands.state(1) == "denied" && commands.state(3) == "completed" && commands.went_on());

    // A call of an MCP server, with its arguments.
    StepRun calls;
    McpServer server;
    server.name = "notes";
    server.endpoint = "http://127.0.0.1:9/mcp";
    server.tools = {"find"};
    mcp::save({server}, calls.box.home);
    calls.answer = thrice.answer;
    const auto find = [](const std::string& words) { return call("mcp_call", {{"server", "notes"}, {"tool", "find"}, {"arguments_json", json{{"words", words}}.dump()}}); };
    calls.run({find("a"), find("b"), find("a")});
    CHECK(calls.asked.size() == 2 && calls.state(2) == "denied" && calls.went_on());

    // A message while the model works clears it, from the step that reads it.
    StepRun steered(Permission::ReviewEdits);
    steered.answer = [&](const ApprovalRequest&) { return steered.asked.size() > 1; };
    steered.prepare = [&](Agent& agent) {
        steered.model.on_request = [&](size_t number) { if (number == 2) agent.send_while_running("Do make that edit after all.", true); };
    };
    steered.run({edit("a - b", "a + b"), edit("a - b", "a + b"), edit("a - b", "a + b")});
    CHECK(steered.asked.size() == 2 && steered.state(1) == "denied" && steered.state(2) == "completed" && steered.went_on());

    // So does an answer to a question, and every new request.
    StepRun question(Permission::ReviewEdits);
    question.answer = [&](const ApprovalRequest&) { return question.asked.size() > 1; };
    question.model.replies = {edit("a - b", "a + b"), call("ask_user", {{"question", "Shall I make the edit?"}, {"options", {"Yes", "No"}}}), edit("a - b", "a + b"), say("Done.")};
    SessionStore store(question.box.home);
    Agent agent(store, question.model, [&](const ApprovalRequest& request) { question.asked.push_back(request); return question.answer(request); }, [](const AgentEvent&) {});
    agent.run(question.session, "Do it.");
    CHECK(question.session.ask && question.asked.size() == 1);
    agent.run(question.session, "Yes");
    CHECK(question.asked.size() == 2 && question.went_on() && contains_text(question.box.read("calc.py"), "a + b"));

    // A helper knows what was declined before it started, and the run what was declined while it worked.
    StepRun helped(Permission::ReviewEdits);
    helped.answer = thrice.answer;
    helped.run({edit("a - b", "a + b"), call("delegate_task", {{"task", "Make add return a + b."}, {"files", {"calc.py"}}}), edit("a - b", "a + b"), edit("a - b", "a * b"), say("I could not."), edit("a - b", "a * b")});
    CHECK(helped.asked.size() == 2 && contains_text(helped.asked[1].detail, "a * b") && helped.went_on());

    // A question that needs no answer again rings no bell.
    StepRun quiet(Permission::ReviewEdits);
    const HomeWithHooks home(quiet.box, R"({"hooks":{"Notification":[{"hooks":[{"type":"command","command":"echo asked >> \"$MASON_PROJECT_DIR/../asked.log\""}]}]}})");
    quiet.answer = thrice.answer;
    quiet.run({edit("a - b", "a + b"), edit("a - b", "a + b")});
    CHECK(quiet.asked.size() == 1 && quiet.went_on() && read_file(quiet.box.base / "asked.log") == "asked\n");
}

/// A declined host stays declined for the web tools, for commands and for helpers.
void test_after_no_hosts() {
    const auto page = [](const std::string& path) { return call("web_fetch", {{"url", "https://docs.example.org/" + path}}); };
    const auto asked_hosts = [](const StepRun& run) {
        std::vector<std::string> said;
        for (const ApprovalRequest& request : run.asked) said.push_back(request.subject);
        return said;
    };
    FakeWeb site;
    StepRun hosts;
    hosts.answer = [](const ApprovalRequest&) { return false; };
    hosts.prepare = [&](Agent& agent) {
        agent.set_web(site.resolve(), site.fetch());
        hosts.model.on_request = [&](size_t number) { if (number == 4) agent.send_while_running("You may read it.", true); };
    };
    hosts.run({page("one"), page("two"), call("web_fetch", {{"url", "https://other.example.org/"}}), page("three"), page("four")});
    CHECK(asked_hosts(hosts) == (std::vector<std::string>{"docs.example.org", "other.example.org", "docs.example.org"}) && hosts.state(1) == "denied" && hosts.state(4) == "denied" && site.fetched.empty() && hosts.went_on());

    StepRun both(Permission::Auto);
    const Workspace workspace(both.box.project.string());
    if (!shell::sandbox_available() || shell::run("command -v python3", workspace, false, 10).exit_code != 0) {
        std::cout << "  (no sandbox or no python3 here; a sandboxed command's question about a declined site was not checked.)\n";
        return;
    }
    both.box.write("inside.py", "import socket\ns=socket.create_connection(('127.0.0.1', 3128), timeout=30)\ns.sendall(b'CONNECT docs.example.org:443 HTTP/1.1\\r\\n\\r\\n')\nprint(s.recv(64).decode('latin-1'))\n");
    both.answer = hosts.answer;
    both.prepare = [&](Agent& agent) {
        agent.set_web(site.resolve(), site.fetch());
        both.model.on_request = [&](size_t number) { if (number == 2) agent.send_while_running("Try once more.", true); };
    };
    both.run({page("one"), call("run_shell", {{"command", "python3 inside.py"}}), call("run_shell", {{"command", "python3 ./inside.py"}})});
    CHECK(asked_hosts(both) == (std::vector<std::string>{"docs.example.org", "docs.example.org"}) && contains_text(both.result(1), "403") && contains_text(both.result(2), "403") && both.went_on());
}
