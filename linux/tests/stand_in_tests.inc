// docs/design/sandbox.md §3: for the time of a sandboxed run, something empty stands in for a protected file or folder that
// isn't there, so that a command can't make it. The project's Git, in the sandbox and outside, must not trip over it.

namespace {

/// A repository in the home folder, where a run in the sandbox can see the user's own Git settings beside it.
struct StandInArea {
    fs::path base = fs::path(home_dir()) / ("mason-stand-in-" + new_id().substr(0, 10));
    std::string project;
    explicit StandInArea(const std::string& name = "project") : project((base / name).string()) {
        fs::create_directories(project);
        CHECK(outside("git init -q . && git config user.name t && git config user.email t@t.invalid && echo one > a.txt && git add . && git commit -qm start").exit_code == 0);
    }
    ~StandInArea() {
        std::error_code ignored;
        fs::remove_all(base, ignored);
    }
    CommandResult outside(const std::string& command) const { return shell::run(command, Workspace(project), false, 60); }
    /// In the sandbox, and it goes well.
    std::string inside(const std::string& command) const {
        const CommandResult done = shell::run(command, Workspace(project), true, 60);
        CHECK(done.exit_code == 0);
        if (done.exit_code != 0) std::cerr << "  " << command << ": " << done.output << "\n";
        return done.output;
    }
    /// What the user's own Git says.
    std::string status() const { return outside("git status --short --untracked-files=all").output; }
};

}  // namespace

static void test_stand_ins_and_git() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: not run)\n";
        return;
    }
    const StandInArea area;
    // What a command commits is what it did, and the project is clean after it.
    CHECK(area.inside("echo two >> a.txt && echo new > b.txt && git status --short").find("envrc") == std::string::npos);
    CHECK(area.inside("git add -A && git commit -qm work && git show --name-only --format= HEAD") == "a.txt\nb.txt\n");
    CHECK(area.status().empty());
    // Nothing shows outside either while a command runs.
    std::thread running([&] { area.inside("touch started && sleep 2"); });
    for (int waited = 0; waited < 200 && !fs::exists(area.project + "/started"); waited++) std::this_thread::sleep_for(std::chrono::milliseconds(20));
    CHECK(area.status() == "?? started\n" && fs::is_directory(area.project + "/.vscode"));
    running.join();
    CHECK(!fs::exists(area.project + "/.vscode"));

    // Putting work aside with its new files, and removing them.
    const std::string stashed = area.inside("echo three >> a.txt && echo c > c.txt && git stash -u && ls && echo -- && git stash pop -q && ls");
    CHECK(has(stashed, "\na.txt\nb.txt\n--\na.txt\nb.txt\nc.txt\n"));
    CHECK(has(area.inside("mkdir d && echo d > d/d.txt && git clean -fd"), "Removing d/") && !fs::exists(area.project + "/d"));

    // One that is there can't be changed; one that isn't can be made, and is the command's own.
    CHECK(!fs::exists(area.project + "/.envrc"));
    area.inside("echo 'export A=1' > .envrc");
    CHECK(read_file(area.project + "/.envrc") == "export A=1\n");
    for (const char* refused : {"echo 'export A=2' > .envrc", "rm .envrc", "mv .envrc old"}) CHECK(shell::run(refused, Workspace(area.project), true, 30).exit_code != 0);
    CHECK(read_file(area.project + "/.envrc") == "export A=1\n");
}

static void test_stand_ins_and_the_users_ignore_file() {
    // A project's name may hold what means something else in Git's patterns.
    const StandInArea area("we[i]rd * p?");
    const std::string mine = (area.base / "xdg").string();
    fs::create_directories(mine + "/git");
    std::ofstream(mine + "/git/ignore") << "*.log";
    const Variable settings("XDG_CONFIG_HOME", mine);
    const auto given = sandbox::ignore_variables(sandbox::git_files(area.project), {});
    CHECK(given.size() == 3 && given[0].second == "1" && ends_with(given[1].second, "/we\\[i]rd \\* p\\?/.git.path"));
    // Settings the project lets through stay the first ones.
    CHECK(sandbox::ignore_variables(sandbox::git_files(area.project), {{"GIT_CONFIG_COUNT", "2"}})[1].first == "GIT_CONFIG_KEY_2");
    CHECK(sandbox::ignore_variables(sandbox::git_files(area.base.string()), {}).empty());  // no repository, no list
    if (!shell::sandbox_available()) return;
    const std::string look = "touch x.log y.tmp z.txt && git status --short --untracked-files=all && git stash -uq && git stash pop -q >/dev/null";
    CHECK(area.inside(look) == "?? y.tmp\n?? z.txt\n");
    // The one the project names comes instead of it, as for the user.
    std::ofstream(area.base / "other") << "*.tmp\n";
    area.outside("git config core.excludesFile '" + (area.base / "other").string() + "'");
    CHECK(area.inside(look) == "?? x.log\n?? z.txt\n" && area.status() == "?? x.log\n?? z.txt\n");
    // Another repository keeps its own such folders.
    CHECK(area.inside("git init -q new && mkdir new/.vscode && echo {} > new/.vscode/tasks.json && cd new && git add -A && git status --short") == "A  .vscode/tasks.json\n");
    // Git settings in the environment are left out, all of them: with a part of them Git stops.
    const Variable count("GIT_CONFIG_COUNT", "1"), key("GIT_CONFIG_KEY_0", "alias.mine"), value("GIT_CONFIG_VALUE_0", "status");
    CHECK(area.inside("git status --short --untracked-files=no && env").find("alias.mine") == std::string::npos);
}

/// In a project without a repository, .git stands there almost empty while a sandboxed command runs. Nothing takes the project
/// for a repository then.
static void test_stand_ins_are_no_repository() {
    const Sandbox box;
    const Workspace workspace(box.project.string());
    Session session;
    session.workspace = workspace.root();
    // The project is a folder of a repository, whose instructions hold in it.
    CHECK(shell::run("git init -q .", Workspace(box.base.string()), false, 30).exit_code == 0);
    std::ofstream(box.base / "AGENTS.md") << "The outer rule.\n";
    const auto none = [&] {
        CHECK(!git_state::is_repository(workspace.root()) && !keep::in_git(session) && !background::has_repository(workspace) && !git_state::status(workspace.root()));
        std::string said;
        try { experiments::fork(workspace, "try", box.home); } catch (const std::exception& error) { said = error.what(); }
        CHECK(said == "Experiments need a Git repository, and this project is not one.");
        Imports imports(workspace.root(), true, (box.base / "user").string());
        CHECK(has(instructions::context(workspace.root(), imports), "The outer rule."));
    };
    if (shell::sandbox_available()) {
        std::thread running([&] { shell::run("touch started && sleep 2", workspace, true, 30); });
        for (int waited = 0; waited < 200 && !fs::exists(box.project / "started"); waited++) std::this_thread::sleep_for(std::chrono::milliseconds(20));
        CHECK(fs::is_directory(box.project / ".git"));
        none();
        running.join();
        CHECK(!fs::exists(box.project / ".git"));
    }
    fs::create_directories(box.project / ".git/hooks");
    std::ofstream(box.project / ".git/config").flush();
    none();
    // One made there now is one.
    background::initialise_repository(workspace);
    CHECK(git_state::is_repository(workspace.root()) && keep::in_git(session) && background::has_repository(workspace));
    // HEAD can be a link to a branch without a commit.
    fs::create_directories(box.base / "linked/.git");
    fs::create_symlink("refs/heads/main", box.base / "linked/.git/HEAD");
    CHECK(git_state::is_repository((box.base / "linked").string()));
}
