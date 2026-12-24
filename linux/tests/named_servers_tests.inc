// A list of language servers that can't be read is named, not passed over (docs/design/review-fixes.md §26): where the
// languages are listed, and once in a run that would have used it.

void test_named_servers() {
    Sandbox box;
    const std::string sentence = "The list of language servers could not be read: language-servers.json.";
    const fs::path file = box.home / "language-servers.json";
    const Workspace workspace(box.project.string());
    fs::create_directories(box.home);
    const auto holds = [&](const std::string& text) { std::ofstream(file, std::ios::binary | std::ios::trunc) << text; };
    const auto listed = [&] { return language_servers::command("", &workspace, box.home); };
    const auto found = [&](const char* kind) { return language_servers::server_for(kind, box.home).has_value(); };

    CHECK(language_servers::problem(box.home).empty() && !has(listed(), "could not be read"));
    for (const char* right : {R"({"klingon": ["/bin/cat"], "zig": ["/bin/cat", "--stdio"]})", "", " \n", "{}"}) {
        holds(right);
        CHECK(language_servers::problem(box.home).empty() && !has(listed(), "could not be read") && found("klingon") == has(right, "klingon"));
    }
    for (const char* wrong : {R"({"klingon": ["/bin/cat"])", "[]", "3", R"({"klingon": "/bin/cat"})", R"({"klingon": []})", R"({"klingon": [1]})"}) {
        holds(wrong);
        CHECK(language_servers::problem(box.home) == sentence && ends_with(listed(), "\n" + sentence) && !found("klingon"));
    }
    // One wrong entry doesn't take the others with it.
    holds(R"({"klingon": ["/bin/cat"], "zig": "/bin/cat"})");
    CHECK(language_servers::problem(box.home) == sentence && has(listed(), ".klingon files  ·  /bin/cat, named by you\n") && ends_with(listed(), "\n" + sentence) && found("klingon"));

    // A run that edits a file of such a language says it once.
    holds("{ not json");
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    ScriptedModel model;
    model.replies = {call("write_file", {{"path", "a.klingon"}, {"content", "Qapla\n"}}), call("write_file", {{"path", "b.klingon"}, {"content", "Qapla\n"}}), say("Done."), say("Done again.")};
    Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
    agent.run(session, "Write two files.");
    CHECK(session.state == "Completed" && run_notes(session) == std::vector<std::string>{sentence});
    agent.run(session, "Go on.");
    CHECK(run_notes(session).empty());

    // A script reads it on stderr, apart from the answers.
    DataAtHome own;
    std::ofstream(own.data / "language-servers.json") << "{ not json";
    ScriptedModel scripted;
    scripted.replies = {call("write_file", {{"path", "a.klingon"}, {"content", "Qapla\n"}}), say("Done.")};
    std::ostringstream errors;
    std::string lines;
    std::streambuf* const screen = std::cerr.rdbuf(errors.rdbuf());
    const int code = script::run({"exec", "--workspace", Workspace(own.project.string()).root(), "--profile", (own.base / "journal").string(), "--prompt", "Write a file.", "--edits"},
                                 [&](const std::string& line) { lines += line + "\n"; }, &scripted);
    std::cerr.rdbuf(screen);
    CHECK(code == 0 && errors.str() == sentence + "\n" && !has(lines, sentence));
}
