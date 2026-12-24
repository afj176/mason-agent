// A mason.workflows.json that can't be read leaves the workflows out, and the run says which file and why
// (docs/design/review-fixes.md §7). Fields Mason doesn't know are ignored.

static void test_workflow_file() {
    const auto manifest = [](const std::string& flow, const std::string& name = "hi") { return R"({"version": 1, "workflows": {")" + name + "\": " + flow + "}}"; };
    const std::string good = R"({"executable": "sh", "arguments": ["-c", "echo hello"]})";

    for (const std::string& file : {std::string(R"({"$schema": "x", "version": 1, "workflows": {"hi": {"executable": "sh", "arguments": ["-c", "echo hello"], "description": "Says hello", "timeout": {"seconds": 5}, "directory": null, "events": null}}})"),
                                    "\xEF\xBB\xBF" + manifest(good)}) {
        StepRun used;
        used.box.write("mason.workflows.json", file);
        used.run({call("run_workflow", {{"name", "hi"}})});
        CHECK(used.went_on() && used.state(0) == "completed" && contains_text(used.result(0), "hello") && run_notes(used.session).empty());
    }

    const std::string version = "mason.workflows.json must be version 1 with at most 24 workflows.", bad = "The workflow hi in mason.workflows.json is not valid.";
    const std::vector<std::pair<std::string, std::string>> damaged = {
        {"{\n  \"version\": 1\n  \"workflows\": {}\n}", "Line 3 of mason.workflows.json is not valid JSON."}, {"", "Line 1 of mason.workflows.json is not valid JSON."},
        {"{\"version\": 1,\n\"workflows\": {\"a\n", "Line 2 of mason.workflows.json is not valid JSON."},
        {"[]", version}, {R"({"version": 1})", version}, {R"({"version": 2, "workflows": {}})", version}, {R"({"version": "one", "workflows": {}})", version},
        {manifest(R"({"executable": "", "arguments": []})"), bad}, {manifest(R"({"executable": "sh", "arguments": "-c ls"})"), bad}, {manifest("null"), bad}, {manifest(R"({"executable": "sh", "directory": 5})"), bad},
        // A check the project asks for is not skipped without a word.
        {manifest(R"({"executable": "sh", "events": "beforeVerify"})"), bad}, {manifest(R"({"executable": "sh", "beforeVerify": "yes"})"), bad},
        {manifest(good, "say hi"), "The workflow say hi in mason.workflows.json is not valid."}, {manifest(good, std::string(90, 'a')), "The workflow " + std::string(60, 'a') + "… in mason.workflows.json is not valid."},
        {manifest(R"({"executable": "sh", "events": ["onSave"]})"), "The workflow hi in mason.workflows.json names an event other than afterPlan, afterEdit or beforeVerify."},
        {manifest(R"({"executable": "sh", "directory": "../.."})"), "The workflow hi in mason.workflows.json runs in a folder that is not in this project."}};
    for (const auto& [file, words] : damaged) {
        StepRun left_out;
        left_out.box.write("mason.workflows.json", file);
        left_out.run({});
        const std::vector<std::string> notes = run_notes(left_out.session);
        if (notes.size() != 1 || notes[0] != workflows::kLeftOut + words) std::printf("  said \"%s\" where it should say: %s\n", notes.empty() ? "" : notes[0].c_str(), words.c_str());
        CHECK(left_out.went_on() && notes == std::vector<std::string>{workflows::kLeftOut + words});
    }

    // The model that asks for one reads why, a helper doesn't say it again, and Plan says it too.
    StepRun asked;
    asked.box.write("mason.workflows.json", "[");
    asked.run({call("run_workflow", {{"name", "hi"}}), call("delegate_task", {{"task", "Look."}, {"files", {"calc.py"}}}), say("Looked.")});
    CHECK(asked.went_on() && asked.state(0) == "failed" && contains_text(asked.result(0), "Line 1 of mason.workflows.json is not valid JSON.") && run_notes(asked.session).size() == 1);
    CHECK(asked.session.verification == "Project verification unavailable or changed");  // a check that can't be read isn't waived
    StepRun plan(Permission::ReadOnly);
    plan.box.write("mason.workflows.json", "[]");
    plan.run({});
    CHECK(plan.went_on() && run_notes(plan.session).size() == 1);
    StepRun none;
    none.run({});
    CHECK(none.went_on() && run_notes(none.session).empty() && workflows::unread(Workspace(none.box.project.string())).empty());
}
