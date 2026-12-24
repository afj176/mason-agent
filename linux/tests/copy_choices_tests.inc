// A background run works in a copy of the project. What the user chose for the project's commands, tools and skills holds
// there too, and an answer given there is kept for the project.

void test_choices_in_a_copy() {
    DataAtHome box;
    const Workspace project(box.project.string());
    const std::string& root = project.root();
    for (const char* folder : {"private", "other", ".mason/skills/release"}) fs::create_directories(box.project / folder);
    for (const char* file : {"private/key.txt", "other/key.txt"}) std::ofstream(box.project / file) << "top secret\n";
    std::ofstream(box.project / "open.txt") << "plain\n";
    std::ofstream(box.project / ".mason/skills/release/SKILL.md") << "---\nname: release\ndescription: Makes a release.\n---\nTag it.\n";
    fs::create_directories(box.data / "worktrees");
    fs::copy(box.project, box.data / "worktrees/copy", fs::copy_options::recursive);
    const Workspace copy((box.data / "worktrees/copy").string(), root);
    SessionStore store(box.data);
    const auto session_in_copy = [&] {
        Session session = store.create(copy.root(), Permission::Auto);
        session.project = root;
        return session;
    };

    // Tools and skills, switched in the project or from a session in the copy.
    policies::set_tool("find_symbol", false, root, box.data);
    policies::set_skill("release", false, root, box.data);
    CHECK(skills::all(copy, box.data).size() == 1 && !skills::all(copy, box.data)[0].enabled);
    Session session = session_in_copy();
    CHECK(ends_with(access_tools::tools_command("off web", session, box.data).text, " is off in this project."));
    const std::vector<std::string> off = policies::disabled_tools(box.data, root);
    CHECK(off.size() > 1 && policies::disabled_tools(box.data, copy.root()).empty());
    ScriptedModel model;
    model.replies = {say("Done.")};
    Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Look around.");
    CHECK(session.state == "Completed" && model.seen_tools.size() == 1 && std::none_of(model.seen_tools[0].begin(), model.seen_tools[0].end(), [&](const std::string& tool) { return std::find(off.begin(), off.end(), tool) != off.end(); }));

    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: its choices were not run)\n";
        return;
    }
    // A path hidden from commands is hidden in the project and in the copy, however it was written.
    const fs::path shared = box.base / "shared";
    fs::create_directories(shared);
    sandbox::deny_read(box.data, root, "private");
    sandbox::deny_read(box.data, root, root + "/other");
    sandbox::allow_write(box.data, root, shared.string());
    sandbox::pass_env(box.data, root, "MASON_CHECK_TOKEN");
    ::setenv("MASON_CHECK_TOKEN", "passed", 1);
    std::vector<ApprovalRequest> asked;
    const auto run = [&](const std::string& command) {
        Session in = session_in_copy();
        ScriptedModel script;
        script.replies = {call("run_command", {{"command", command}}), say("Done.")};
        asked.clear();
        Agent(store, script, [&](const ApprovalRequest& request) {
            asked.push_back(request);
            if (request.chosen) *request.chosen = 0;
            return true;
        }, [](const AgentEvent&) {}).run(in, "Run it.");
        return in.activities.empty() ? std::string() : in.activities.back().result;
    };
    const std::string seen = run("cat private/key.txt other/key.txt " + shell::quote(root + "/private/key.txt") + " " + shell::quote(root + "/other/key.txt") + " open.txt 2>/dev/null; echo \"token $MASON_CHECK_TOKEN\"; echo x > " + shell::quote((shared / "made.txt").string()));
    CHECK(seen.find("top secret") == std::string::npos && seen.find("plain") != std::string::npos && seen.find("token passed") != std::string::npos && fs::exists(shared / "made.txt") && asked.empty());
    ::unsetenv("MASON_CHECK_TOKEN");
    // A folder allowed when the sandbox asks is kept for the project.
    const fs::path more = fs::path(home_dir()) / (".mason-more-" + new_id().substr(0, 8));
    fs::create_directories(more);
    run("echo x > " + shell::quote((more / "made.txt").string()));
    CHECK(asked.size() == 1 && asked[0].choices.size() == 3 && asked[0].choices[0] == step_out::allow_folder(more.string()) && fs::exists(more / "made.txt"));
    fs::remove_all(more);
    const std::vector<std::string> writable = sandbox::load(box.data, root).writable;
    CHECK(std::find(writable.begin(), writable.end(), more.string()) != writable.end() && sandbox::load(box.data, copy.root()).writable.empty());
}
