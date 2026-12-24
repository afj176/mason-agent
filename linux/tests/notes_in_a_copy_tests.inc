// A background run works in a copy of the project and has the project's notes. Whether a note about a file still holds is
// decided by the file in the copy.

void test_notes_in_a_copy() {
    DataAtHome box;
    const Workspace project(box.project.string());
    std::ofstream(box.project / "calc.py") << "def add(a, b):\n    return a - b\n";
    CHECK(shell::run("git init -q . && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start", project, false, 60).exit_code == 0);
    project_notes::add("The API is at /v2.", "", project, box.data);
    project_notes::add("It subtracts on purpose.", "calc.py", project, box.data);
    project_notes::dismiss("Use tabs.", project.root(), box.data);
    const BackgroundTask run = *background::task(background::start("/bin/true", project, "Tidy", {"http://127.0.0.1:1", "m", ""}, Permission::Auto, box.data), box.data);
    CHECK(run.isolated());
    const Workspace copy(run.run_in, project.root());
    SessionStore store(box.data);
    // What the model of the run is told, and what becomes of a note it suggests.
    const auto told = [&](const std::string& suggested) {
        Session session = store.create(copy.root(), Permission::Auto);
        session.project = project.root();
        ScriptedModel model;
        model.replies = {call("suggest_note", {{"text", suggested}}), say("Done.")};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Look around.");
        CHECK(model.seen.size() == 2);
        return all_of(model.seen.back());
    };
    std::string text = told("use tabs.");
    CHECK(has(text, "- The API is at /v2.") && has(text, "- It subtracts on purpose. (about calc.py)") && has(text, "The user dismissed that note before."));
    std::ofstream(fs::path(run.run_in) / "calc.py") << "def add(a, b):\n    return a + b\n";
    text = told("The API is at /v2.");
    CHECK(has(text, "- The API is at /v2.") && !has(text, "It subtracts on purpose.") && has(text, "The project already has that note."));
    CHECK(project_notes::sent(project_notes::load(box.data, project.root()), project) == 2);
    // One that is kept from a session in the copy is the project's.
    project_notes::add("Kept during the run.", "", copy, box.data);
    CHECK(project_notes::load(box.data, project.root()).size() == 3 && project_notes::load(box.data, copy.root()).size() == 3);
}
