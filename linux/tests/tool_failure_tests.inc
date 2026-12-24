// What goes wrong in a step goes back to the model, and the run goes on (docs/design/review-fixes.md §7). Only Stop, a
// limit or a problem in Mason itself ends a run, and the time a question waits for the user counts toward neither.

namespace {
/// A run with these replies in a new project, and every question it asked. `answer` stands for the user.
struct StepRun {
    Sandbox box;
    ScriptedModel model;
    Session session;
    std::vector<ApprovalRequest> asked;
    std::function<bool(const ApprovalRequest&)> answer = [](const ApprovalRequest&) { return true; };
    /// Changes the agent before the run starts: its limit, its way to the web, or a message sent while it works.
    std::function<void(Agent&)> prepare;
    explicit StepRun(Permission permission = Permission::WorkspaceEdits) { session = SessionStore(box.home).create(Workspace(box.project.string()).root(), permission); }
    void run(std::deque<ModelReply> replies) {
        SessionStore store(box.home);
        model.replies = std::move(replies);
        model.replies.push_back(say("Done."));
        Agent agent(store, model, [this](const ApprovalRequest& request) { asked.push_back(request); return answer(request); }, [](const AgentEvent&) {});
        if (prepare) prepare(agent);
        agent.run(session, "Do it.");
    }
    bool went_on() const { return session.state == "Completed" && session.turns.back().answer == "Done." && model.replies.empty(); }
    std::string state(size_t step) const { return step < session.activities.size() ? session.activities[step].state : "no such step"; }
    std::string result(size_t step) const { return step < session.activities.size() ? session.activities[step].result : ""; }
    /// What the model read as the result of this step.
    std::string told(size_t step) const { return step + 1 < model.seen.size() ? model.seen[step + 1].back().content : ""; }
};
bool contains_text(const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; }
/// A home folder with these hooks of the user's own, while it lives.
struct HomeWithHooks {
    std::string before = home_dir();
    HomeWithHooks(const Sandbox& box, const std::string& hooks) {
        fs::create_directories(box.base / "user" / ".mason");
        std::ofstream(box.base / "user" / ".mason" / "hooks.json", std::ios::binary) << hooks;
        setenv("HOME", (box.base / "user").c_str(), 1);
    }
    ~HomeWithHooks() { setenv("HOME", before.c_str(), 1); }
};
}  // namespace

void test_tool_failures() {
    // Over its time limit: the output so far stays, for a command and for a workflow.
    for (const bool workflow : {false, true}) {
        StepRun late;
        late.box.write("mason.workflows.json", R"({"version":1,"workflows":{"slow":{"executable":"sh","arguments":["-c","echo before; sleep 30"]}}})");
        late.run({workflow ? call("run_workflow", {{"name", "slow"}, {"timeout_seconds", 1}}) : call("run_shell", {{"command", "echo before; sleep 30"}, {"timeout_seconds", 1}})});
        CHECK(late.went_on() && late.state(0) == "failed" && contains_text(late.told(0), "before\n") && contains_text(late.told(0), "[Stopped: the command exceeded 1 seconds.]"));
    }

    // A server that is down, answers with an error or does not answer in time.
    FakeHttp broken(nullptr, [](const std::string&) -> std::tuple<int, std::string, std::string> { return {200, R"({"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":"The index is being rebuilt"}})", ""}; });
    FakeHttp refusing(nullptr, [](const std::string&) -> std::tuple<int, std::string, std::string> { return {503, "", ""}; });
    FakeHttp silent(nullptr, [](const std::string&) -> std::tuple<int, std::string, std::string> { usleep(2500 * 1000); return {200, "{}", ""}; });
    for (const std::string& address : {std::string("http://127.0.0.1:9/"), broken.url(), refusing.url(), silent.url()}) {
        StepRun down;
        McpServer server;
        server.name = "docs";
        server.endpoint = address + "mcp";
        server.tools = {"find"};
        server.timeout_seconds = 1;
        mcp::save({server}, down.box.home);
        down.run({call("mcp_call", {{"server", "docs"}, {"tool", "find"}, {"arguments_json", "{}"}})});
        const bool right = down.went_on() && down.state(0) == "failed" && contains_text(down.result(0), "docs") && (address != broken.url() || contains_text(down.result(0), "The index is being rebuilt"));
        if (!right) std::cerr << "  " << address << ": " << down.session.state << ", " << down.state(0) << ", " << down.result(0) << "\n";
        CHECK(right);
    }

    // A question that is asked badly, also as a later call of a reply, and folders and files that are not there.
    StepRun asking;
    ModelReply both = call("read_file", {{"path", "calc.py"}});
    both.tool_calls.push_back(call("ask_user", {{"question", 5}}).tool_calls.front());
    asking.run({both});
    CHECK(asking.went_on() && asking.state(0) == "completed" && asking.state(1) == "failed" && !asking.session.ask);
    StepRun missing;
    missing.run({call("read_file", {{"path", "nowhere/a.txt"}}), call("run_shell", {{"command", "ls"}, {"directory", "nowhere"}}), call("read_file", {{"path", "elsewhere/b.txt"}}), call("edit_file", {{"path", "elsewhere/b.txt"}, {"old_text", "a"}, {"new_text", "b"}})});
    CHECK(missing.went_on() && missing.state(0) == "failed" && missing.state(1) == "failed" && missing.state(2) == "failed" && missing.state(3) == "failed");

    // Output of any size is read; the beginning and the end stay, with what was left out between them.
    const Workspace workspace(asking.box.project.string());
    const CommandResult much = shell::run("echo first; head -c 5000000 /dev/zero | tr '\\0' 'x'; echo; echo last", workspace, false, 60);
    CHECK(much.exit_code == 0 && !much.timed_out && starts_with(much.output, "first\n") && ends_with(much.output, "last\n") && much.output.size() < 70000 && contains_text(much.output, " KiB omitted "));

    // What a hook writes beside the rules says nothing, and a hook file with a wrong word is still read.
    StepRun hooked;
    const HomeWithHooks home(hooked.box, R"({"hooks":{"PreToolUse":[{"matcher":null,"hooks":[{"type":"command","command":"echo '{\"decision\":null,\"reason\":7}'"}]}],"PostToolUse":[{"hooks":[{"type":"command","command":"echo '{\"decision\":[],\"continue\":false,\"stopReason\":1}'"}]}]}})");
    hooked.run({call("read_file", {{"path", "calc.py"}})});
    CHECK(hooked.went_on() && hooked.state(0) == "completed" && contains_text(hooked.told(0), "A PostToolUse hook flagged this: A hook refused it."));

    // A step of the plan without a status is one to do; an edit whose text is no text is told what it needs.
    StepRun plan;
    plan.run({call("update_plan", {{"plan", {{{"step", "Read"}, {"status", nullptr}}}}}), call("edit_file", {{"path", "calc.py"}, {"edits", {{{"old_text", 5}, {"new_text", "x"}}}}})});
    CHECK(plan.went_on() && plan.state(0) == "completed" && plan.session.plan_steps.size() == 1 && plan.session.plan_steps[0].status == "pending" && plan.result(1) == "Edit 1 needs old_text and new_text.");

    // A mistake in Mason itself has one sentence, never a library's own words; what the system says about a file stays.
    CHECK(tool_failure::words(Error("No such tool.")) == "No such tool." && tool_failure::words(std::invalid_argument("stoi")) == tool_failure::kInternal);
    CHECK(tool_failure::words(fs::filesystem_error("rename", "/a/b", std::make_error_code(std::errc::permission_denied))) == "/a/b: Permission denied.");
    StepRun typed;
    typed.box.write("mason.workflows.json", R"({"version":"1","workflows":{}})");
    typed.run({call("run_workflow", {{"name", "slow"}})});
    CHECK(typed.went_on() && typed.state(0) == "failed" && !contains_text(typed.result(0), "json.exception"));

    // A wrong type where the model's answer or arguments should have a text.
    StepRun helper;
    helper.run({call("delegate_readonly", {{"question", "What is it?"}, {"paths", {"calc.py"}}}), say(R"({"findings":[{"answer":null,"path":null,"line":1,"quote":null}]})")});
    CHECK(helper.went_on() && helper.state(0) == "failed" && contains_text(helper.result(0), "did not answer in the expected form"));
    CHECK(!browser::wants_screenshot({{{"action", nullptr}}, {{"selector", "h1"}}}) && browser::wants_screenshot({{{"action", 5}}, {{"action", "screenshot"}}}));
    Session changed = helper.session;
    changed.turns.back().changes.push_back(FileChange{"calc.py", "", "def add(a, b):\n    return a - b\n"});
    ScriptedModel reviewer;
    reviewer.replies.push_back(say(R"([{"path":null,"line":1,"evidence":"def","problem":"It subtracts."}])"));
    CHECK(review::findings(changed, Workspace(helper.box.project.string()), reviewer).comments.empty());
}

/// The time a question waits for the user is neither the command's nor the run's.
void test_waiting_for_you() {
    StepRun waits(Permission::Auto);
    const Workspace workspace(waits.box.project.string());
    if (shell::run("command -v python3", workspace, false, 10).exit_code != 0) {
        std::cout << "  (python3 is missing; the checks of a question that waits were skipped.)\n";
        return;
    }
    waits.box.write("ask.py", "import socket,sys\ns=socket.socket(socket.AF_UNIX)\ns.settimeout(30)\ns.connect(sys.argv[1])\ns.sendall(('CONNECT '+sys.argv[2]+':443 HTTP/1.1\\r\\n\\r\\n').encode())\nprint(s.recv(64).decode('latin-1'))\n");
    NetworkRelay relay([](const std::string&, const CancelToken&) { usleep(4000 * 1000); return false; });
    const std::string ask = "python3 ask.py " + shell::quote(relay.socket_path().string());
    const CommandResult answered = shell::run(ask + " slow.example.com; echo after", workspace, false, 3, nullptr, nullptr, -1, &relay);
    CHECK(!answered.timed_out && answered.exit_code == 0 && contains_text(answered.output, "403") && contains_text(answered.output, "after") && relay.waited() >= std::chrono::milliseconds(3900));
    // Its own time still counts, and what was waited before it started does not.
    CHECK(shell::run("sleep 30", workspace, false, 1, nullptr, nullptr, -1, &relay).timed_out);

    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox here; a sandboxed command's question that waits was not checked.)\n";
        return;
    }
    waits.box.write("inside.py", "import socket\ns=socket.create_connection(('127.0.0.1', 3128), timeout=30)\ns.sendall(b'CONNECT slow.example.com:443 HTTP/1.1\\r\\n\\r\\n')\nprint(s.recv(64).decode('latin-1'))\n");
    waits.answer = [](const ApprovalRequest& request) { if (request.tool == "network") usleep(5000 * 1000); return false; };
    waits.prepare = [](Agent& agent) { agent.time_limit = std::chrono::milliseconds(4500); };
    waits.run({call("run_shell", {{"command", "python3 inside.py"}, {"timeout_seconds", 4}})});
    CHECK(waits.asked.size() == 1 && waits.went_on() && waits.session.ending && waits.session.ending->code == "done" && contains_text(waits.told(0), "403"));
}
