// A path the user hid from the project's sandboxed commands is hidden in a background run too: at its place in the project
// and at the same place in the copy the run works in, which lies in Mason's own hidden folder and is opened again for the
// run. A folder made writable in the project is the copy's own there.

void test_hidden_in_a_copy() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: nothing was run in a copy)\n";
        return;
    }
    DataAtHome box;
    const Workspace project(box.project.string());
    const std::string& root = project.root();
    const auto put = [](const fs::path& file, const std::string& text) {
        fs::create_directories(file.parent_path());
        std::ofstream(file) << text;
    };
    const fs::path outside = box.base / "outside", link = box.base / "way-in";
    fs::create_directory_symlink(box.project, link);
    for (const char* file : {"private/key.txt", "keys.txt", "linked/key.txt", "open.txt"}) put(box.project / file, std::string(file) == "open.txt" ? "plain\n" : "top secret\n");
    put(outside / "folder/key.txt", "top secret\n");
    put(outside / "key.txt", "top secret\n");
    put(outside / "open.txt", "plain\n");
    put(box.project / "build/made.txt", "the project's\n");
    CHECK(shell::run("git init -q . && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start", project, false, 60).exit_code == 0);
    // A folder and a file, in the project and outside it, as typed after /sandbox; and one written through a link.
    for (const std::string& path : {std::string("private"), root + "/keys.txt", (link / "linked").string(), (outside / "folder").string(), (outside / "key.txt").string()}) sandbox::deny_read(box.data, root, path);
    sandbox::allow_write(box.data, root, "build");

    const BackgroundTask task = *background::task(background::start("/bin/true", project, "Tidy", {"http://127.0.0.1:1", "m", ""}, Permission::Auto, box.data), box.data);
    CHECK(task.isolated() && fs::exists(fs::path(task.run_in) / "private/key.txt") && fs::exists(fs::path(task.run_in) / "build/made.txt"));
    std::string reads;
    for (const std::string& folder : {task.run_in, root}) {
        for (const char* file : {"private/key.txt", "keys.txt", "linked/key.txt", "open.txt"}) reads += " " + shell::quote(folder + "/" + file);
    }
    for (const char* file : {"folder/key.txt", "key.txt", "open.txt"}) reads += " " + shell::quote((outside / file).string());
    const std::string command = "cat" + reads + " 2>/dev/null; echo by the run > build/made.txt; echo by the run 2>/dev/null > " + shell::quote(root + "/build/made.txt") + "; true";

    // The run's own command, a job it starts, and a command of its helper.
    SessionStore store(box.data);
    Session session = store.create(task.run_in, Permission::Auto);
    session.project = root;
    ScriptedModel model;
    model.replies = {call("run_command", {{"command", command}}), call("start_job", {{"command", "{ " + command + "; echo by the job; } > job.txt; mv job.txt job-done.txt"}}),
                     call("run_command", {{"command", "for i in $(seq 200); do [ -e job-done.txt ] && break; sleep 0.1; done; cat job-done.txt"}}),
                     call("delegate_task", {{"task", "Look around."}, {"files", {"open.txt"}}}), call("run_command", {{"command", command + "; echo by the helper"}}), say("I looked."), say("Done.")};
    int asked = 0;
    Agent(store, model, [&](const ApprovalRequest&) { return ++asked > 100; }, [](const AgentEvent&) {}).run(session, "Look around.");
    const auto told = [&](size_t request) { return model.seen.size() > request ? model.seen[request].back().content : std::string(); };
    CHECK(session.state == "Completed" && model.seen.size() == 7 && asked == 0);
    for (const size_t request : {size_t(1), size_t(3), size_t(5)}) CHECK(times(told(request), "plain\n") == 3 && !has(told(request), "top secret"));
    CHECK(has(told(3), "by the job") && has(told(5), "by the helper"));
    CHECK(read_file(fs::path(task.run_in) / "build/made.txt") == "by the run\n" && read_file(box.project / "build/made.txt") == "the project's\n");

    // A write to the project's own folder from the copy is refused, and that folder isn't offered: it would be asked again.
    std::vector<ApprovalRequest> questions;
    ScriptedModel writes;
    writes.replies = {call("run_command", {{"command", "echo x > " + shell::quote(root + "/build/more.txt")}}), say("Done.")};
    Agent(store, writes, [&](const ApprovalRequest& request) { questions.push_back(request); return false; }, [](const AgentEvent&) {}).run(session, "Write there.");
    CHECK(questions.size() == 1 && questions[0].choices == (std::vector<std::string>{step_out::kRunOutside, step_out::kKeepBlocked}) && !fs::exists(box.project / "build/more.txt"));
}
