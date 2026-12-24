// A hook's time limit and Stop hold until the hook has ended, also for one that closed its output. Stop loses nothing of
// the thread: the request keeps its turn and a call that was made keeps its result.

void test_hooks_end_in_time() {
    Sandbox box;
    const std::string project = box.project.string();
    const auto hook = [](const std::string& command, double limit) {
        hooks::Command made;
        made.event = "PreToolUse";
        made.command = command;
        made.timeout_seconds = limit;
        return std::vector<hooks::Command>{made};
    };
    const auto seconds = [](const std::function<void()>& work) {
        const auto started = std::chrono::steady_clock::now();
        work();
        return std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
    };
    const auto pid_in = [&](const std::string& name) { return fs::exists(box.project / name) ? std::atoi(box.read(name).c_str()) : 0; };
    hooks::Outcome outcome;
    for (const std::string quiet : {"exec >/dev/null 2>&1; ", "exec >&- 2>&-; ", ""}) {
        CHECK(seconds([&] { outcome = hooks::run(hook(quiet + "echo $$ > pid.txt; sleep 8", 0.5), "PreToolUse", "read_file", json::object(), project, "s"); }) < 4);
        CHECK(!outcome.deny && contains_text(outcome.context, "ran past its time limit and was stopped.") && pid_in("pid.txt") > 0 && !mcp_servers::runs(pid_in("pid.txt")));
        // What it says when it ends by itself still counts.
        CHECK(seconds([&] { outcome = hooks::run(hook(quiet + "sleep 0.2; exit 2", 5), "PreToolUse", "read_file", json::object(), project, "s"); }) < 4);
        CHECK(outcome.deny && outcome.context.empty());

        const CancelToken stop = make_cancel();
        std::thread stopper([&] { usleep(300 * 1000); stop->store(true); });
        bool stopped = false;
        CHECK(seconds([&] {
            try {
                hooks::run(hook(quiet + "echo $$ > pid.txt; sleep 8", 20), "PreToolUse", "read_file", json::object(), project, "s", stop);
            } catch (const Cancelled&) {
                stopped = true;
            }
        }) < 4);
        stopper.join();
        CHECK(stopped && !mcp_servers::runs(pid_in("pid.txt")));
    }

    // In a run, stopped while the hook works.
    const auto run = [&](const std::string& event) {
        const HomeWithHooks home(box, json{{"hooks", {{event, json::array({{{"hooks", json::array({{{"type", "command"}, {"command", "touch begun; exec >/dev/null 2>&1; sleep 8"}, {"timeout", 20}}})}}})}}}}.dump());
        fs::remove(box.project / "begun");
        SessionStore store(box.home);
        Session session = store.create(Workspace(project).root(), Permission::Auto);
        ScriptedModel model;
        model.replies = {call("read_file", {{"path", "calc.py"}}), say("It subtracts.")};
        const CancelToken stop = make_cancel();
        std::thread stopper([&] {
            for (int i = 0; i < 500 && !fs::exists(box.project / "begun"); i++) usleep(10 * 1000);
            stop->store(true);
        });
        CHECK(seconds([&] { Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "What does calc.py do?", stop); }) < 5);
        stopper.join();
        CHECK(session.state == "Stopped" && session.turns.size() == 1 && session.turns[0].request == "What does calc.py do?");
        return session;
    };
    CHECK(run("UserPromptSubmit").activities.empty());
    CHECK(run("PreToolUse").activities.size() == 1);
    const Session made = run("PostToolUse");
    CHECK(made.activities.size() == 1 && made.activities[0].state == "completed" && std::any_of(made.messages.begin(), made.messages.end(), [](const ChatMessage& message) { return message.role == "tool" && contains_text(message.content, "return a - b"); }));
}
