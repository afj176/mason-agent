// A command with a folder of its own (`directory`) runs there from its first word to its last, however it is chained.

void test_command_folder() {
    Sandbox box;
    const std::string script = "#!/bin/sh\nbasename \"$PWD\" >> \"$PWD\"/../ran.txt\n";
    for (const std::string folder : {"sub", "-odd", "two words"}) {
        box.write(folder + "/run.sh", script);
        fs::permissions(box.project / folder / "run.sh", fs::perms::owner_all);
    }
    // The one that must not run.
    box.write("run.sh", "#!/bin/sh\necho no > wrong.txt\n");
    fs::permissions(box.project / "run.sh", fs::perms::owner_all);
    SessionStore store(box.home);
    for (const std::string folder : {"sub", "-odd", "two words"}) {
        for (const std::string line : {"./run.sh", "true & ./run.sh", "false && true; ./run.sh", "false || ./run.sh", "true\n./run.sh", "# first\n./run.sh"}) {
            fs::remove(box.project / "ran.txt");
            Session session = store.create(Workspace(box.project.string()).root(), Permission::FullAccess);
            ScriptedModel model;
            model.replies = {call("run_command", {{"command", line}, {"directory", folder}}), say("Done.")};
            Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Run it.");
            const bool right = session.activities.size() == 1 && session.activities[0].state == "completed" && fs::exists(box.project / "ran.txt") && box.read("ran.txt") == folder + "\n" && !fs::exists(box.project / "wrong.txt");
            if (!right) std::cerr << "  " << line << " in " << folder << ": " << (session.activities.empty() ? "" : session.activities[0].result) << "\n";
            CHECK(right);
        }
    }
}
