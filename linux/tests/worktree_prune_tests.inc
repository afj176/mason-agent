// docs/design/sandbox.md §3: Git takes a worktree it can't see for gone, and commands don't see Mason's data, where the copies
// of background runs are. `git worktree prune` must not delete what Git keeps in the project for those that are there.
#include <future>

static void test_worktrees_out_of_sight() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: not run)\n";
        return;
    }
    const DataAtHome box;
    const Workspace project(box.project.string());
    const std::string &root = project.root(), git = root + "/.git/worktrees", beside = (box.base / "beside").string();
    const std::string in_tmp = (fs::temp_directory_path() / ("mason-worktree-" + new_id().substr(0, 8))).string();
    const auto outside = [](const std::string& command, const std::string& folder) { return shell::run(command, Workspace(folder), false, 60); };
    CHECK(outside("git init -q . && git config user.name t && git config user.email t@t.invalid && echo one > a.txt && printf '.worktrees/\\n' > .gitignore && git add . && git commit -qm start", root).exit_code == 0);
    const auto started = [&] {
        const std::string id = background::start("/bin/true", project, "Tidy", {"http://127.0.0.1:1", "m", ""}, Permission::Auto, box.data);
        ScriptedModel model;
        model.replies = {say("Done.")};
        CHECK(background::work(id, box.data, &model) == 0);
        return *background::task(id, box.data);
    };
    const BackgroundTask first = started(), second = started();
    // The user's own: beside the project, in /tmp, which commands have for themselves, and one whose folder is gone.
    CHECK(outside("git worktree add -q ../beside -b beside && git worktree add -q " + shell::quote(in_tmp) + " -b in-tmp && git worktree add -q ../gone -b gone", root).exit_code == 0);
    fs::remove_all(box.base / "gone");
    for (const std::string& folder : {first.run_in, second.run_in, beside, in_tmp}) CHECK(outside("echo new > new.txt && git add new.txt", folder).exit_code == 0);
    const auto whole = [&](const std::string& folder) { return outside("git status --short", folder).output == "A  new.txt\n"; };
    const auto locks = [&] {
        int found = 0;
        for (const auto& entry : fs::directory_iterator(git)) found += fs::exists(entry.path() / "locked");
        return found;
    };

    // In the project. All else Git does with its worktrees goes on.
    CHECK(shell::run("git worktree prune && git gc -q && git reflog expire --all", project, true, 60).exit_code == 0);
    CHECK(whole(first.run_in) && whole(second.run_in) && whole(beside) && whole(in_tmp) && locks() == 0);
    CHECK(!fs::exists(git + "/gone/HEAD") && outside("git worktree prune", root).exit_code == 0 && !fs::exists(git + "/gone"));
    // With the home folder hidden, the user's own beside the project is out of sight too.
    sandbox::set_hide_home(box.data, root, true);
    CHECK(shell::run("git worktree prune", project, true, 60).exit_code == 0);
    CHECK(whole(first.run_in) && whole(beside) && whole(in_tmp));
    sandbox::set_hide_home(box.data, root, false);

    // In a copy, which writes its own HEAD, index and log. The others stay as they are.
    shell::run("git worktree prune", Workspace(first.run_in, root), true, 60);
    CHECK(shell::run("git commit -qm more && git switch -qc another && git status --short", Workspace(first.run_in, root), true, 60).exit_code == 0);
    CHECK(outside("git log -1 --format=%s", first.run_in).output == "more\n" && whole(second.run_in) && whole(beside) && whole(in_tmp));

    // One the model makes in the project comes and goes. Its removal asks to run outside, where it goes through.
    CHECK(shell::run("git worktree add -q .worktrees/mine -b mine && cd .worktrees/mine && echo two > b.txt && git add b.txt && git commit -qm two", project, true, 60).exit_code == 0);
    CHECK(shell::run("git worktree prune && git -C .worktrees/mine status --short", project, true, 60).exit_code == 0);
    sandbox::deny_read(box.data, root, root + "/.worktrees");
    CHECK(shell::run("git worktree prune", project, true, 60).exit_code == 0);
    sandbox::forget_deny_read(box.data, root, root + "/.worktrees");
    CHECK(outside("git -C .worktrees/mine status --short", root).exit_code == 0);
    const std::string remove = "git worktree remove .worktrees/mine";
    const CommandResult removed = shell::run(remove, project, true, 60);
    CHECK(removed.exit_code != 0 && step_out::cause(remove, removed.output, root, removed.refused) && outside(remove, root).exit_code == 0 && !fs::exists(git + "/mine"));

    // Mason's own Discard doesn't wait for a command that runs in the project.
    const std::future<void> running = std::async(std::launch::async, [&] { shell::run("touch now; sleep 3", project, true, 60); });
    CHECK(appears(root + "/now") && locks() == 3);
    background::discard(second.id, box.data);
    CHECK(!fs::exists(second.run_in) && outside("git branch --list " + second.branch, root).output.empty());
    running.wait();
    CHECK(locks() == 0 && whole(beside) && whole(in_tmp));
    CHECK(outside("git worktree remove --force " + shell::quote(in_tmp), root).exit_code == 0);
}
