// docs/design/sandbox.md §3: what stands in for a project's missing protected files and folders is shared by every Mason
// that works there, as the app and `mason` in a terminal do. The last command that needs them removes them.

namespace {

/// Another Mason, which runs one command in the sandbox and ends.
struct MasonNextDoor {
    pid_t id = -1;
    MasonNextDoor(const std::string& project, const std::string& command) : id(::fork()) {
        if (id != 0) return;
        try {
            shell::run(command, Workspace(project), true, 60);
        } catch (const std::exception&) {
        }
        ::_exit(0);
    }
    void ends(bool killed = false) {
        if (id <= 0) return;
        if (killed) ::kill(id, SIGKILL);
        ::waitpid(id, nullptr, 0);
        id = -1;
    }
    ~MasonNextDoor() { ends(true); }
};

bool appears(const std::string& file) {
    for (int waited = 0; waited < 500 && !fs::exists(file); waited++) std::this_thread::sleep_for(std::chrono::milliseconds(20));
    return fs::exists(file);
}

}  // namespace

static void test_stand_ins_of_two_masons() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: not run)\n";
        return;
    }
    const auto until = [](const std::string& file) { return "for i in $(seq 300); do [ -e " + file + " ] && break; sleep 0.1; done; "; };
    // Tries to make what is protected.
    const std::string attempt = "mkdir -p .vscode .claude .git/hooks; for file in .vscode/tasks.json .claude/settings.json .git/commondir .git/config.worktree .git/hooks/pre-commit .git/config; "
                                "do (echo x > $file) 2>/dev/null && echo \"wrote $file\"; done; ";
    for (const bool repository : {true, false}) {
        const StandInArea area(repository ? "project" : "no-repository");
        if (!repository) fs::remove_all(area.project + "/.git");
        const std::vector<std::string> names = repository ? std::vector<std::string>{".vscode", ".claude", ".git/commondir", ".git/config.worktree"} : std::vector<std::string>{".vscode", ".claude", ".git"};
        const auto stand = [&] { return std::count_if(names.begin(), names.end(), [&](const std::string& name) { return fs::exists(area.project + "/" + name); }); };
        const auto put = [&](const std::string& file) { std::ofstream(area.project + "/" + file) << "{}"; };
        const auto here = [&](const std::string& command) { return shell::run(command, Workspace(area.project), true, 60).output; };
        const auto all = std::ssize(names);

        // The Mason that made them is done while the command of another one still runs.
        MasonNextDoor first(area.project, "touch first; " + until("enough"));
        CHECK(appears(area.project + "/first") && stand() == all);
        std::string said;
        std::thread second([&] { said = here("touch second; " + until("go") + attempt + (repository ? "git add -A && git stash -u && git stash pop && git status --short" : "ls -A")); });
        CHECK(appears(area.project + "/second"));
        put("enough");
        first.ends();
        CHECK(stand() == all);
        put("go");
        second.join();
        CHECK(!has(said, "wrote") && stand() == 0 && !fs::exists(area.project + "/.git/hooks/pre-commit"));
        // Git in the sandbox passes over the ones another Mason made too.
        CHECK(!repository || ends_with(said, "A  enough\nA  first\nA  go\nA  second\n"));
        if (has(said, "wrote") || stand() != 0) std::cerr << "    " << said << "\n";

        // One that is killed leaves them. The next command's end removes them, and an empty folder of the user's stays.
        fs::create_directories(area.project + "/.idea");
        MasonNextDoor killed(area.project, "touch third; sleep 60");
        CHECK(appears(area.project + "/third"));
        here("true");
        CHECK(stand() == all);  // still in use
        killed.ends(true);
        CHECK(stand() == all);
        here("true");
        CHECK(stand() == 0 && fs::is_directory(area.project + "/.idea"));

        // So does what somebody put there meanwhile.
        MasonNextDoor last(area.project, "touch fourth; sleep 60");
        CHECK(appears(area.project + "/fourth"));
        put(".vscode/settings.json");
        last.ends(true);
        here("true");
        CHECK(read_file(area.project + "/.vscode/settings.json") == "{}" && stand() == 1);
    }
}
