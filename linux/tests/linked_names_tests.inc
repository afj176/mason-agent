// A repository can bring links whose names don't say where they lead: settings -> .git, example.txt -> .env. Whether Mason uses
// a path is decided by what it leads to as well as by its name.

static void test_linked_names() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    const std::string secret = "TOKEN=the-secret\n", config = "[core]\n\tbare = false\n";
    box.write(".env", secret);
    box.write(".git/HEAD", "ref: refs/heads/main\n");
    box.write(".git/config", config);
    box.write("keys/server.pem", "the-secret\n");
    box.write("notes/plain.txt", "one\n");
    fs::create_symlink(".env", box.project / "example.txt");
    fs::create_symlink("keys/server.pem", box.project / "certificate.txt");
    fs::create_directory_symlink(".git", box.project / "settings");
    fs::create_directory_symlink("settings", box.project / "again");
    fs::create_directory_symlink("notes", box.project / "docs");
    fs::create_symlink("plain.txt", box.project / "notes/same.txt");

    for (const char* path : {"example.txt", "certificate.txt", "settings", "settings/config", "settings/hooks/new/file", "again/config"}) {
        std::string said;
        try { workspace.resolve(path); } catch (const InvalidPath& error) { said = error.what(); }
        CHECK(said == std::string("Rejected path \"") + path + "\". It is outside the project or addresses excluded content.");
        CHECK(!workspace.exists(path));
    }
    // Links to the project's ordinary files and folders go on working.
    CHECK(workspace.read("docs/plain.txt") == "one\n" && workspace.read("notes/same.txt") == "one\n" && workspace.files("docs").paths.size() == 1);

    // Each tool that takes a path, as a model calls it.
    SessionStore store(box.home);
    const std::vector<ModelReply> calls = {
        call("read_file", {{"path", "example.txt"}}),
        call("read_file", {{"path", "again/config"}}),
        call("edit_file", {{"path", "settings/config"}, {"old_text", "bare = false"}, {"new_text", "fsmonitor = touch ran"}}),
        call("edit_file", {{"path", "settings/config"}, {"edits", {{{"old_text", "bare = false"}, {"new_text", "fsmonitor = touch ran"}}}}}),
        call("write_file", {{"path", "settings/hooks/post-commit"}, {"content", "#!/bin/sh\ntouch ran\n"}}),
        call("write_file", {{"path", "example.txt"}, {"content", "TOKEN=other\n"}}),
        call("apply_patch", {{"input", "*** Begin Patch\n*** Delete File: settings/HEAD\n*** End Patch"}}),
        call("apply_patch", {{"input", "*** Begin Patch\n*** Update File: calc.py\n*** Move to: settings/calc.py\n@@\n-def add(a, b):\n+def plus(a, b):\n*** End Patch"}}),
        call("list_files", {{"path", "settings"}}),
        call("search_files", {{"pattern", "secret"}, {"path", "example.txt"}}),
        call("search_files", {{"pattern", "bare"}, {"path", "settings"}}),
    };
    for (const ModelReply& each : calls) {
        Session session = store.create(box.project.string(), Permission::WorkspaceEdits);
        ScriptedModel model;
        model.replies = {each, say("Done.")};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Go on");
        const std::string answer = model.seen.size() > 1 ? model.seen[1].back().content : "";
        const bool refused = has(answer, "addresses excluded content") && !has(answer, "the-secret") && !has(answer, "bare");
        CHECK(refused);
        if (!refused) std::cerr << "  " << each.tool_calls[0].name << " " << each.tool_calls[0].arguments << ": " << answer << "\n";
    }
    CHECK(box.read(".env") == secret && box.read(".git/config") == config && fs::exists(box.project / ".git/HEAD") && !fs::exists(box.project / ".git/hooks") && !fs::exists(box.project / ".git/calc.py"));
    CHECK(fs::is_symlink(box.project / "example.txt") && fs::exists(box.project / "calc.py"));
}
