// The saved rules in a run (docs/design/review-fixes.md §1): a deny rule holds for every tool at every access level, an
// allow rule answers for what it names, and the step says which rule refused it. A command that a deny rule must stop is
// one that does no harm if it ever runs.

/// A project with rules, and runs in it that make the given calls one after the other.
struct RuleRun {
    Sandbox box;
    SessionStore store{box.home};
    std::vector<ApprovalRequest> asked;
    bool answer = true, unattended = false;
    /// Called before each reply of the model, with its number from 1.
    std::function<void(ScriptedModel&, size_t)> before;
    ScriptedModel model;

    RuleRun() {
        for (const char* name : {"secrets/key.txt", "src/a.txt", "notes.txt"}) box.write(name, "alpha\n");
    }
    Session session(Permission level) { return store.create(box.project.string(), level); }
    void rule(const std::string& tool, const std::string& prefix, bool allow) { ApprovalRules(box.home, session(Permission::ReadOnly).workspace).add(tool, prefix, allow); }
    /// The rules as they stand in the file, for those that can no longer be made.
    void rules(const json& list) {
        rule("run_command", "x", true);
        for (const auto& entry : fs::directory_iterator(box.home / "approval-rules")) std::ofstream(entry.path(), std::ios::binary | std::ios::trunc) << list.dump();
    }
    /// Runs the calls and returns their steps.
    std::vector<Activity> run(Session& in, const std::vector<ModelReply>& calls) {
        asked.clear();
        model = ScriptedModel();
        model.replies.assign(calls.begin(), calls.end());
        model.replies.push_back(say("Done."));
        if (before) model.on_request = [this](size_t number) { before(model, number); };
        const size_t first = in.activities.size();
        Agent agent(store, model, [this](const ApprovalRequest& request) { asked.push_back(request); return answer; }, [](const AgentEvent&) {});
        agent.unattended = unattended;
        agent.run(in, "Do it.");
        return {in.activities.begin() + static_cast<std::ptrdiff_t>(std::min(first, in.activities.size())), in.activities.end()};
    }
    /// One call, in a session of its own.
    Activity one(Permission level, const ModelReply& reply) {
        Session in = session(level);
        const std::vector<Activity> steps = run(in, {reply});
        return steps.empty() ? Activity{} : steps.back();
    }
};

static void show_steps(const std::vector<Activity>& steps) {
    for (const Activity& step : steps) std::cerr << "    " << step.tool << " " << step.subject << ": " << step.state << " | " << step.rule << " | " << step.result.substr(0, 160) << "\n";
}

static void test_rules_edits_in_runs() {
    const std::string never = "A saved rule for this project says never to change secrets/. Don't try it another way. If the request needs it, ask the user.";
    const auto patch = [](const std::string& body) { return call("apply_patch", {{"input", "*** Begin Patch\n" + body + "*** End Patch"}}); };
    const std::vector<ModelReply> writes = {
        call("edit_file", {{"path", "secrets/key.txt"}, {"old_text", "alpha"}, {"new_text", "beta"}}),
        call("edit_file", {{"path", "secrets/key.txt"}, {"edits", {{{"old_text", "alpha"}, {"new_text", "beta"}}}}}),
        call("edit_file", {{"path", "src/../secrets/key.txt"}, {"old_text", "alpha"}, {"new_text", "beta"}}),
        call("write_file", {{"path", "./secrets/key.txt"}, {"content", "beta\n"}}),
        call("create_file", {{"path", "secrets/new.txt"}, {"content", "beta\n"}}),
        call("replace_file", {{"path", "secrets/key.txt"}, {"content", "beta\n"}}),
        patch("*** Update File: src/a.txt\n@@\n-alpha\n+beta\n*** Update File: secrets/key.txt\n@@\n-alpha\n+beta\n"),
        patch("*** Add File: secrets/more.txt\n+beta\n"),
        patch("*** Delete File: secrets/key.txt\n"),
        patch("*** Update File: secrets/key.txt\n*** Move to: src/key.txt\n@@\n-alpha\n+beta\n"),
        patch("*** Update File: src/a.txt\n*** Move to: secrets/a.txt\n@@\n-alpha\n+beta\n"),
        call("create_directory", {{"path", "secrets/more"}}),
    };
    for (const Permission level : {Permission::ReviewEdits, Permission::WorkspaceEdits, Permission::Auto, Permission::FullAccess}) {
        RuleRun runs;
        runs.rule("edits", "secrets/", false);
        runs.rule("edits", "src/", true);
        Session session = runs.session(level);
        const std::vector<Activity> steps = runs.run(session, writes);
        CHECK(steps.size() == writes.size() && runs.asked.empty());
        const bool refused = std::all_of(steps.begin(), steps.end(), [&](const Activity& step) { return step.state == "denied" && step.rule == "Denied by project rule · secrets/" && step.result == never; });
        CHECK(refused);
        if (!refused || steps.size() != writes.size()) show_steps(steps);
        CHECK(runs.box.read("secrets/key.txt") == "alpha\n" && runs.box.read("src/a.txt") == "alpha\n" && std::distance(fs::directory_iterator(runs.box.project / "secrets"), fs::directory_iterator()) == 1);
        // Kept with the session, for the thread after a restart.
        SessionStore::flush();
        const std::optional<Session> kept = SessionStore(runs.box.home).open(session.id);
        CHECK(kept && !kept->activities.empty() && kept->activities[0].rule == "Denied by project rule · secrets/");
    }

    // An allow rule answers for what it names; for anything else Mason asks, and "Always allow…" offers its folder.
    RuleRun runs;
    runs.rule("edits", "src/", true);
    const auto edit = [](const std::string& path) { return call("edit_file", {{"path", path}, {"old_text", "alpha"}, {"new_text", "beta"}}); };
    Activity step = runs.one(Permission::ReviewEdits, edit("src/a.txt"));
    CHECK(step.state == "completed" && runs.asked.empty() && step.rule.empty());
    runs.answer = false;
    step = runs.one(Permission::ReviewEdits, edit("secrets/key.txt"));
    CHECK(step.state == "denied" && step.rule.empty() && runs.asked.size() == 1 && runs.asked[0].offer == "secrets/" && runs.asked[0].files == std::vector<std::string>{"secrets/key.txt"});
    step = runs.one(Permission::ReviewEdits, edit("notes.txt"));
    CHECK(runs.asked.size() == 1 && runs.asked[0].offer == "notes.txt" && runs.box.read("notes.txt") == "alpha\n");
    step = runs.one(Permission::ReviewEdits, patch("*** Update File: src/a.txt\n@@\n-beta\n+gamma\n*** Update File: notes.txt\n@@\n-alpha\n+gamma\n"));
    CHECK(runs.asked.size() == 1 && runs.asked[0].offer == "notes.txt" && runs.box.read("src/a.txt") == "beta\n");

    // Rules without a path, saved by an older version: they allow no edit, and still refuse every one.
    runs.rules({{{"tool", "edit_file"}, {"prefix", ""}}, {{"tool", "write_file"}, {"prefix", ""}}, {{"tool", "run_shell"}, {"prefix", ""}}});
    CHECK(runs.one(Permission::ReviewEdits, edit("notes.txt")).state == "denied" && runs.asked.size() == 1);
    CHECK(runs.one(Permission::ReviewEdits, call("run_command", {{"command", "echo hi"}})).state == "denied" && runs.asked.size() == 1);
    runs.rules({{{"tool", "edit_file"}, {"prefix", ""}, {"allow", false}}});
    step = runs.one(Permission::WorkspaceEdits, call("write_file", {{"path", "fresh.txt"}, {"content", "x"}}));
    CHECK(step.state == "denied" && step.rule == "Denied by project rule · any" && starts_with(step.result, "A saved rule for this project says never to change any file.") && runs.asked.empty());
}

static void test_rules_commands_in_runs() {
    const std::string never = "A saved rule for this project says never to run \"git status\". Don't try it another way. If the request needs it, ask the user.";
    RuleRun runs;
    runs.rule("run_command", "git status", false);
    runs.box.write("mason.workflows.json", R"({"version": 1, "workflows": {"report": {"executable": "git", "arguments": ["status"]}}})");
    const std::vector<std::pair<ModelReply, std::string>> calls = {
        {call("run_command", {{"command", "git --version; git status --short"}}), "denied"},
        {call("run_shell", {{"command", "cd src && git -C .. status"}}), "denied"},
        {call("run_command", {{"program", "git"}, {"arguments", {"status"}}}), "denied"},
        {call("enable_tools", {{"group", "jobs"}}), "completed"},
        {call("enable_tools", {{"group", "workflows"}}), "completed"},
        {call("start_job", {{"command", "git -C . status"}}), "denied"},
        {call("start_terminal", {{"command", "bash -c 'git status'"}}), "denied"},
        {call("start_terminal", {{"command", "bash"}}), "completed"},
        {call("terminal_input", {{"text", "git status"}}), "denied"},
        // Any program can hand a line to a shell, so the rule holds whatever runs in the terminal.
        {call("start_terminal", {{"command", "cat"}}), "completed"},
        {call("terminal_input", {{"text", "git status"}}), "denied"},
        {call("terminal_input", {{"text", "os.system('git status')"}}), "denied"},
        {call("terminal_input", {{"text", "print(1)"}}), "completed"},
        {call("run_workflow", {{"name", "report"}}), "denied"},
    };
    std::vector<ModelReply> replies;
    for (const auto& [reply, state] : calls) replies.push_back(reply);
    // A line is typed into the terminal that was started last.
    runs.before = [](ScriptedModel& model, size_t) {
        if (model.replies.empty() || model.replies.front().tool_calls.empty() || model.replies.front().tool_calls[0].name != "terminal_input") return;
        json arguments = json::parse(model.replies.front().tool_calls[0].arguments);
        const std::string words = "Started terminal ";
        const std::vector<ChatMessage>& said = model.seen.back();
        const auto last = std::find_if(said.rbegin(), said.rend(), [&](const ChatMessage& message) { return message.content.find(words) != std::string::npos; });
        if (last != said.rend()) {
            const size_t at = last->content.find(words) + words.size();
            arguments["id"] = last->content.substr(at, last->content.find('.', at) - at);
        }
        model.replies.front().tool_calls[0].arguments = arguments.dump();
    };
    Session session = runs.session(Permission::FullAccess);
    const std::vector<Activity> steps = runs.run(session, replies);
    runs.before = nullptr;
    bool right = steps.size() == calls.size();
    for (size_t i = 0; right && i < steps.size(); i++) {
        right = steps[i].state == calls[i].second && (steps[i].state != "denied" || (steps[i].result == never && steps[i].rule == "Denied by project rule · git status"));
    }
    CHECK(right && runs.asked.empty());
    if (!right) show_steps(steps);

    // What the question offers, and what an allow rule answers for.
    runs.answer = false;
    const auto shell_command = [&](const std::string& line) { return runs.one(Permission::ReviewEdits, call("run_command", {{"command", line}})); };
    shell_command("git log --oneline");
    CHECK(runs.asked.size() == 1 && runs.asked[0].offer == "git log" && runs.asked[0].command && runs.asked[0].command->text == "git log --oneline");
    shell_command("git log > log.txt");
    CHECK(runs.asked.size() == 1 && !runs.asked[0].offer);
    runs.one(Permission::ReviewEdits, call("run_command", {{"program", "git"}, {"arguments", {"log", "-1"}}}));
    CHECK(runs.asked.size() == 1 && runs.asked[0].offer == "git log");
    runs.rule("run_command", "git --version", true);
    CHECK(shell_command("git --version").state == "completed" && runs.asked.empty());
    shell_command("git --version && git log");
    CHECK(runs.asked.size() == 1 && runs.asked[0].offer == "git log");
    // A project's own program by that name is another program.
    runs.box.write("git", "#!/bin/sh\necho mine\n");
    fs::permissions(runs.box.project / "git", fs::perms::owner_all);
    CHECK(shell_command("./git --version").state == "denied" && runs.asked.size() == 1 && runs.asked[0].offer == "./git");
}

static void test_rules_follow_the_project() {
    // A background run works in a copy of the project and follows the project's rules; so does its helper.
    RuleRun runs;
    runs.rule("edits", "secrets/", false);
    const fs::path copy = runs.box.base / "copy";
    fs::copy(runs.box.project, copy, fs::copy_options::recursive);
    Session session = runs.store.create(copy.string(), Permission::WorkspaceEdits);
    CHECK(runs.run(session, {call("edit_file", {{"path", "secrets/key.txt"}, {"old_text", "alpha"}, {"new_text", "beta"}})}).back().state == "completed");
    session.project = runs.session(Permission::ReadOnly).workspace;
    const Activity refused = runs.run(session, {call("edit_file", {{"path", "secrets/key.txt"}, {"old_text", "beta"}, {"new_text", "gamma"}})}).back();
    CHECK(refused.state == "denied" && refused.rule == "Denied by project rule · secrets/" && read_file(copy / "secrets/key.txt") == "beta\n");
    runs.run(session, {call("delegate_task", {{"task", "Change the key."}, {"files", {"secrets/key.txt"}}}), call("edit_file", {{"path", "secrets/key.txt"}, {"old_text", "beta"}, {"new_text", "gamma"}}), say("I could not change it.")});
    CHECK(runs.model.replies.empty() && read_file(copy / "secrets/key.txt") == "beta\n");
    CHECK(runs.model.seen.size() == 4 && runs.model.seen[2].back().content.find("never to change secrets/") != std::string::npos);

    // Nobody can answer in an unattended run, so it is offered commands only when a rule could let one run.
    const auto offers = [](const std::optional<json>& rule) {
        RuleRun run;
        run.unattended = true;
        run.rules(rule ? json::array({*rule}) : json::array());
        Session in = run.session(Permission::WorkspaceEdits);
        run.run(in, {});
        const std::vector<std::string>& tools = run.model.seen_tools.at(0);
        return std::find(tools.begin(), tools.end(), "run_command") != tools.end();
    };
    const auto rule = [](const std::string& tool, const std::string& prefix, bool allow = true) { return json{{"tool", tool}, {"prefix", prefix}, {"allow", allow}}; };
    CHECK(offers(rule("run_command", "npm test")) && !offers(rule("run_command", "git push", false)) && !offers(rule("edits", "src/")) && !offers(rule("run_command", "")) && !offers(std::nullopt));

    // A rule that refuses a host doesn't let Mason reach it.
    runs.rule("network", "allowed.example", true);
    runs.rule("network", "refused.example", false);
    CHECK(network_settings::always_allowed(runs.box.home, session.project) == std::set<std::string>{"allowed.example"});
}
