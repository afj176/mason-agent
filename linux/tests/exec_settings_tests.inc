// A run whose session is kept in a folder of its own, as that of `mason exec`: what the user set up is read from Mason's
// data folder, and only the session goes into its own.

void test_settings_in_exec() {
    using namespace mcp_servers;
    OddServer odd;
    const Sandbox& box = odd.box;
    const fs::path &home = box.home, journal = box.base / "journal";
    const Workspace project(box.project.string());
    const std::string& root = project.root();
    const auto git = [&](const std::string& what) { return trim(shell::run("git " + what, project, false, 60).output); };
    git("init -q . && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start");
    const McpServer desk = odd.server("desk");
    mcp::save({desk}, home);
    mcp::remember_start(desk, home);
    ApprovalRules(home, root).add("mcp_call", "desk/about");
    policies::set_tool("find_symbol", false, root, home);
    project_notes::command("add The checks live in checks/.", project, home);
    keep::save_defaults(home, {keep::Mode::Review, true});
    for (const fs::path& folder : {home / "commands", box.base / "kit/skills/release-notes"}) fs::create_directories(folder);
    std::ofstream(home / "commands/greet.md") << "Say hello to $ARGUMENTS.\n";
    std::ofstream(box.base / "kit/bundle.json") << R"({"name": "release-kit", "version": "1.0.0"})";
    std::ofstream(box.base / "kit/skills/release-notes/SKILL.md") << "---\nname: release-notes\ndescription: Writes the notes of a release.\n---\nStart with the date.\n";
    bundles::install((box.base / "kit").string(), home);

    const char* before = std::getenv("MASON_DATA_HOME");
    const std::string kept = before ? before : "";
    ::setenv("MASON_DATA_HOME", home.c_str(), 1);
    ScriptedModel model;
    model.replies = {call("mcp__desk__about", {{"name", "WORD"}}), call("read_skill", {{"name", "release-notes"}}), call("write_file", {{"path", "hello.txt"}, {"content", "Hello Ada\n"}}), say("Done.")};
    std::vector<json> results;
    const int code = script::run({"exec", "--workspace", root, "--profile", journal.string(), "--prompt", "/greet Ada", "--edits"}, [&](const std::string& line) {
        const json event = json::parse(line, nullptr, false);
        if (event.is_object() && event["type"] == "tool.result") results.push_back(event["data"]);
    }, &model);
    if (kept.empty()) ::unsetenv("MASON_DATA_HOME");
    else ::setenv("MASON_DATA_HOME", kept.c_str(), 1);

    const bool right = code == 0 && results.size() == 3 && std::all_of(results.begin(), results.end(), [](const json& result) { return result["state"] == "completed"; });
    CHECK(right);
    if (!right) for (const json& result : results) std::cerr << "  " << result.dump() << "\n";
    CHECK(results.size() > 1 && results[1]["result"].get<std::string>().find("Start with the date.") != std::string::npos);
    const std::vector<std::string> offered = model.seen_tools.empty() ? std::vector<std::string>{} : model.seen_tools[0];
    const auto has = [&](const std::string& tool) { return std::find(offered.begin(), offered.end(), tool) != offered.end(); };
    CHECK(has("mcp__desk__about") && has("read_skill") && has("read_file") && !has("find_symbol"));
    const std::string asked = model.seen.empty() ? "" : model.seen[0].back().content;
    CHECK(asked.find("Say hello to Ada.") != std::string::npos && asked.find("The checks live in checks/.") != std::string::npos);
    CHECK(git("rev-list --count HEAD") == "2" && git("status --short").empty());
    // The session is in its own folder, and nothing else is.
    SessionStore::flush();
    CHECK(SessionStore(journal).sessions_in(root).size() == 1 && SessionStore(home).sessions_in(root).empty());
    CHECK(!fs::exists(journal / "mcp-servers.json") && !fs::exists(journal / "project-policies") && !fs::exists(journal / "approval-rules"));
}
