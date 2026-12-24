// A command that runs a second time after the sandbox question (docs/design/review-fixes.md §25): in the folder and
// with the time limit it had the first time.
void test_second_try() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: not run)\n";
        return;
    }
    Sandbox box;
    box.write("sub/keep.txt", "x");
    const std::string made = home_dir() + "/.mason-second-" + new_id().substr(0, 8);
    const std::string work = "pwd && mkdir " + made + " && echo ran > second.txt && sleep 8";
    // Both ways a model writes a command: a line for the shell, and a program with its arguments.
    for (const json& arguments : {json{{"command", work}, {"directory", "sub"}, {"timeout_seconds", 2}}, json{{"program", "sh"}, {"arguments", {"-c", work}}, {"directory", "sub"}, {"timeout_seconds", 2}}}) {
        SessionStore store(box.home);
        Session session = store.create(box.project.string());
        session.permission = Permission::Auto;
        ScriptedModel model;
        model.replies = {call("run_command", arguments), say("Done.")};
        std::vector<std::string> asked;
        std::string detail;
        Agent agent(store, model, [&](const ApprovalRequest& request) {
            asked.push_back(request.title);
            detail = request.detail;
            const auto outside = std::find(request.choices.begin(), request.choices.end(), step_out::kRunOutside);
            if (outside != request.choices.end() && request.chosen) *request.chosen = static_cast<int>(outside - request.choices.begin());
            return true;
        }, [](const AgentEvent&) {});
        const auto started = std::chrono::steady_clock::now();
        agent.run(session, "Make the folder.");
        const double took = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
        CHECK(asked == std::vector<std::string>{step_out::kBlockedTitle});
        // A yes runs all of it, so all of it can be read.
        CHECK(detail.find(work) != std::string::npos);
        const std::string result = session.activities.empty() ? "" : session.activities.back().result;
        CHECK(result.find("\n" + fs::weakly_canonical(box.project).string() + "/sub\n") != std::string::npos);
        CHECK(result.find("[Stopped: the command exceeded 2 seconds.]") != std::string::npos && result.find("[The user ran this once outside the sandbox.]") != std::string::npos);
        CHECK(took < 7 && box.read("sub/second.txt") == "ran\n" && !fs::exists(box.project / "second.txt") && fs::is_directory(made));
        std::error_code ignored;
        fs::remove(box.project / "sub/second.txt", ignored);
        fs::remove(made, ignored);
    }
}
