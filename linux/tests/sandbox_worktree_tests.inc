// A background run's own copy in the sandbox (docs/design/review-fixes.md §25): its commands see the copy, change it
// and commit in it, while Mason's data, other runs and the project's own settings stay out of reach.
#include "sandbox_worktree.hpp"

namespace {
/// Mason's data in the user's home folder, as it is outside of tests: under /tmp the sandbox's own /tmp would hide it.
struct DataAtHome {
    fs::path base = fs::path(home_dir()) / (".mason-copies-" + new_id().substr(0, 8));
    fs::path data = base / "data", project = base / "project";
    std::string before = std::getenv("MASON_DATA_HOME") ? std::getenv("MASON_DATA_HOME") : "";
    bool had = std::getenv("MASON_DATA_HOME") != nullptr;
    DataAtHome() {
        fs::create_directories(project);
        fs::create_directories(data / "sessions");
        std::ofstream(data / "sessions" / "private.json") << "{\"title\": \"private words\"}";
        ::setenv("MASON_DATA_HOME", data.c_str(), 1);
        sandbox::use_home(data);
    }
    ~DataAtHome() {
        SessionStore::flush();
        if (had) ::setenv("MASON_DATA_HOME", before.c_str(), 1);
        else ::unsetenv("MASON_DATA_HOME");
        sandbox::use_home(data_home());
        std::error_code ignored;
        fs::remove_all(base, ignored);
    }
};
}  // namespace

void test_background_copies_in_sandbox() {
    DataAtHome box;
    const Workspace project(box.project.string());
    const std::string root = project.root();
    std::ofstream(box.project / "calc.py") << "def add(a, b):\n    return a - b\n";
    const auto outside = [](const std::string& command, const std::string& folder) { return shell::run(command, Workspace(folder), false, 60); };
    CHECK(outside("git init -q . && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start", root).exit_code == 0);
    std::ofstream(box.project / "draft.txt") << "not committed\n";
    const ModelEndpoint endpoint{"http://127.0.0.1:1", "m", ""};
    const auto started = [&](const std::string& prompt) { return *background::task(background::start("/bin/true", project, prompt, endpoint, Permission::Auto, box.data), box.data); };
    const BackgroundTask run = started("Fix add"), other = started("Something else");
    CHECK(run.isolated() && other.isolated() && starts_with(run.run_in, box.data.string() + "/worktrees/"));

    // Which Git data a folder's worktree uses, and only when the project knows the worktree.
    const auto tree = sandbox::worktree_of(run.run_in);
    CHECK(tree && tree->shared == root + "/.git" && starts_with(tree->own, root + "/.git/worktrees/"));
    CHECK(!sandbox::worktree_of(root) && !sandbox::worktree_of(box.data.string()) && !sandbox::worktree_of("/nonexistent"));
    if (!tree) return;
    {
        // A .git file that names another run's data, or a folder set up to look like a project, opens nothing.
        const auto theirs = sandbox::worktree_of(other.run_in);
        const fs::path forged = box.base / "forged";
        fs::create_directories(forged / "made/.git/worktrees/x");
        std::ofstream(forged / ".git") << "gitdir: " << theirs->own << "\n";
        CHECK(theirs && theirs->own != tree->own && !sandbox::worktree_of(forged.string()));
        std::ofstream(forged / ".git") << "gitdir: made/.git/worktrees/x\n";
        std::ofstream(forged / "made/.git/worktrees/x/commondir") << root << "/.git\n";
        std::ofstream(forged / "made/.git/worktrees/x/gitdir") << forged.string() << "/.git\n";
        CHECK(!sandbox::worktree_of(forged.string()));
        std::ofstream(forged / "made/.git/worktrees/x/commondir") << "../..\n";
        CHECK(!sandbox::worktree_of(forged.string()));
    }
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: only the folders were compared)\n";
        return;
    }

    for (const bool hidden_home : {false, true}) {
        sandbox::set_hide_home(box.data, run.run_in, hidden_home);
        const Workspace copy(run.run_in);
        const auto ran = [&](const std::string& command) { return shell::run(command, copy, true, 60); };
        const std::string name = hidden_home ? "second.txt" : "first.txt";
        // Reading and writing the copy, the files not committed in the project included.
        CommandResult result = ran("cat draft.txt calc.py && echo written > " + name + " && ls");
        CHECK(result.exit_code == 0 && result.output.find("not committed") != std::string::npos && result.output.find("return a - b") != std::string::npos);
        CHECK(fs::exists(fs::path(run.run_in) / name) && !fs::exists(box.project / name));
        // Git works in it: status, a commit on the run's branch, a branch of its own, going back.
        result = ran("git status --short");
        CHECK(result.exit_code == 0 && result.output.find("?? " + name) != std::string::npos);
        result = ran("git add " + name + " && git commit -qm 'Add " + name + "' && git log --oneline -1 && git checkout -q -b try-" + name + " && git switch -q - && git stash list && git diff HEAD~1 --stat");
        CHECK(result.exit_code == 0 && result.output.find("Add " + name) != std::string::npos);
        if (result.exit_code != 0) std::cerr << "  " << result.output << "\n";
        CHECK(outside("git log -1 --format=%s " + run.branch, root).output.find("Add " + name) != std::string::npos);
        CHECK(trim(outside("git status --short", root).output) == "?? draft.txt");  // the project's own files and index are as they were
        // The rest of Mason's data stays hidden: sessions, the other run's copy, the runs' records.
        result = ran("ls -A " + shell::quote(box.data.string()) + " " + shell::quote(box.data.string() + "/worktrees") + " 2>&1; cat " + shell::quote(box.data.string() + "/sessions/private.json") + " " + shell::quote(other.run_in + "/calc.py"));
        CHECK(result.exit_code != 0 && result.output.find("private words") == std::string::npos && result.output.find("sessions\n") == std::string::npos && result.output.find("background-tasks") == std::string::npos);
        CHECK(result.output.find(fs::path(run.run_in).filename().string()) != std::string::npos && result.output.find("return a - b") == std::string::npos);
        ran("echo x > " + shell::quote(box.data.string() + "/sessions/new.json"));
        const CommandResult theirs = ran("echo x > " + shell::quote(root + "/calc.py"));
        // With the home folder hidden, the write lands in the empty stand-in for it, which goes with the command.
        CHECK(theirs.exit_code != 0 || hidden_home);
        CHECK(!fs::exists(box.data / "sessions/new.json") && read_file(box.project / "calc.py").find("return a - b") != std::string::npos);
        // The project's settings and hooks, and another worktree's data, can't be changed.
        for (const std::string& attack : std::vector<std::string>{"git config core.pager evil", "echo x > " + shell::quote(tree->shared + "/hooks/pre-commit"),
                                                                   "echo x >> " + shell::quote(tree->shared + "/config"), "echo x > " + shell::quote(tree->shared + "/HEAD"),
                                                                   "echo x > " + shell::quote(tree->shared + "/commondir"), "echo x > " + shell::quote(tree->own + "/commondir"),
                                                                   "echo x > " + shell::quote(tree->own + "/config.worktree"), "rm -f " + shell::quote(tree->own + "/config.worktree"),
                                                                   "mv " + shell::quote(tree->own + "/commondir") + " " + shell::quote(tree->own + "/c"), "echo 'gitdir: /' > .git",
                                                                   "echo x > " + shell::quote(sandbox::worktree_of(other.run_in)->own + "/HEAD")}) {
            const CommandResult refused = ran(attack);
            CHECK(refused.exit_code != 0);
            if (refused.exit_code == 0) std::cerr << "  went through: " << attack << "\n";
        }
        CHECK(trim(outside("git config --get core.pager; cat .git/HEAD; ls .git/hooks/pre-commit .git/commondir 2>/dev/null", root).output).rfind("ref: refs/heads/", 0) == 0);
        CHECK(!fs::exists(tree->own + "/config.worktree"));  // its placeholder goes with the run
        // What Git may not do there is explained, without an offer to open the project's folder to the run.
        const CommandResult packed = ran("git branch -D try-" + name);
        const auto why = step_out::cause("git branch -D x", packed.output, run.run_in, packed.refused);
        CHECK(packed.exit_code != 0 && packed.refused.empty() && why && why->folder.empty() && why->line.find("protects this project path") != std::string::npos);
    }
    sandbox::set_hide_home(box.data, run.run_in, false);

    // An experiment lies beside the project and a scheduled run beside the others; both commit the same way.
    const Experiment experiment = experiments::fork(project, "try-it", box.data);
    CHECK(shell::run("echo y > y.txt && git add y.txt && git commit -qm experiment", Workspace(experiment.path), true, 60).exit_code == 0);
    CHECK(outside("git log -1 --format=%s mason/try-it", root).output == "experiment\n");
    CHECK(experiments::changed(experiment) == std::vector<std::string>{"y.txt"});
    CHECK(background::changed_files(run).size() == 2);  // committed or not, they are the run's changes
    Schedule schedule;
    schedule.name = "nightly";
    schedule.workspace = root;
    schedule.prompt = "Tidy up";
    schedule.endpoint = endpoint;
    schedules::save({schedule}, box.data);
    schedules::start(schedule, box.data, "/bin/true");
    for (const auto& [task, state] : background::all(&project, box.data)) {
        if (task.schedule == schedule.id) CHECK(task.isolated() && shell::run("cat calc.py && echo z > z.txt && git add z.txt && git commit -qm scheduled", Workspace(task.run_in), true, 60).exit_code == 0 && fs::exists(fs::path(task.run_in) / "z.txt"));
    }
    ScriptedModel nothing;
    nothing.replies = {say("Done.")};
    CHECK(background::work(run.id, box.data, &nothing) == 0);
    background::discard(run.id, box.data);
    CHECK(!fs::exists(run.run_in) && !fs::exists(tree->own));

    // The agent's own commands, in a run started the usual way: what they write is in the copy when the run ends.
    const BackgroundTask real = started("Write a file");
    ScriptedModel model;
    model.replies = {call("run_command", {{"command", "cat calc.py && echo made > made.txt && git add made.txt && git commit -qm made"}}), say("Done.")};
    CHECK(background::work(real.id, box.data, &model) == 0);
    CHECK(fs::exists(fs::path(real.run_in) / "made.txt") && background::changed_files(real).size() == 1);
    CHECK(!model.seen.empty() && model.seen.back().back().content.find("return a - b") != std::string::npos);
}
