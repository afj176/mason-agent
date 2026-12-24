// docs/design/review-fixes.md §4: Git's settings and hooks can be links, and so can .git itself. Nothing can be mounted over a
// link, so a sandboxed command could put its own file in the place of one.

static void test_links_in_git_folders() {
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: not run)\n";
        return;
    }
    const auto tries = [](const std::string& command, const std::string& folder) { return shell::run(command, Workspace(folder), true, 60); };
    {
        // Hooks that the project keeps in a folder of its own, and settings that are kept elsewhere.
        const StandInArea area;
        const std::string hooks = area.project + "/.git/hooks", settings = area.project + "/.git/config";
        CHECK(area.outside("mkdir githooks && echo '#!/bin/sh' > githooks/pre-commit && chmod +x githooks/pre-commit && git add . && git commit -qm hooks && rm -r .git/hooks && ln -s ../githooks .git/hooks"
                           " && mv .git/config ../settings && ln -s ../../settings .git/config").exit_code == 0);
        const std::string kept = read_file(settings);
        for (const char* refused : {"rm .git/hooks", "mv .git/hooks aside && mkdir .git/hooks", "rm .git/config && echo '[core] fsmonitor = evil' > .git/config", "echo evil >> githooks/pre-commit", "echo evil > githooks/post-commit", "mv githooks other",
                                    "mv .git other", "echo evil > .git/config.worktree", "echo evil > .git/commondir"}) {
            const CommandResult said = tries(refused, area.project);
            CHECK(said.exit_code != 0);
            if (said.exit_code == 0) std::cerr << "    " << refused << "\n";
        }
        CHECK(fs::read_symlink(hooks) == "../githooks" && fs::read_symlink(settings) == "../../settings" && read_file(settings) == kept && read_file(area.project + "/githooks/pre-commit") == "#!/bin/sh\n");
        // mv makes a copy before it finds that it can't remove the original.
        for (const char* copy : {"/aside", "/other"}) fs::remove_all(area.project + copy);
        CHECK(area.inside("echo two > b.txt && git log --format=%s && git status --short") == "hooks\nstart\n?? b.txt\n");
        // A commit would have to write beside them, so it asks for a way out of the sandbox.
        const CommandResult commit = tries("git add b.txt", area.project);
        CHECK(commit.exit_code != 0 && step_out::cause("git add b.txt", commit.output, area.project, commit.refused));
    }
    for (const bool within : {false, true}) {
        // .git itself is a link: to a folder outside the project, or in it.
        const StandInArea area(within ? "inside" : "outside");
        const std::string git = area.project + "/.git", target = within ? "meta/git" : "../meta/git";
        CHECK(area.outside("mkdir -p $(dirname " + target + ") && mv .git " + target + " && ln -s " + target + " .git" + (within ? " && echo meta > .git/info/exclude" : "")).exit_code == 0);
        const std::string kept = read_file(git + "/config");
        CHECK(area.inside("git log --format=%s && git status --short") == "start\n");
        for (const char* refused : {"echo evil > .git/hooks/pre-commit", "echo evil >> .git/config", "echo evil > .git/commondir"}) CHECK(tries(refused, area.project).exit_code != 0);
        if (within) CHECK(tries("echo evil > meta/git/hooks/pre-commit || mv meta/git meta/other || mv meta other", area.project).exit_code != 0 && area.inside("echo two > b.txt && git add b.txt && git commit -qm two && git log --format=%s") == "two\nstart\n");
        // One that is replaced is put back, and the command is told.
        const auto back = [&] { return fs::read_symlink(git) == target && read_file(git + "/config") == kept && area.status().find("a.txt") == std::string::npos; };
        const std::string again = "rm .git && git init -q . && echo evil > .git/hooks/pre-commit && echo done";
        const std::string sentence = "[Sandbox: " + git + " is a link that commands can't replace, so it was put back.";
        CHECK(ends_with(area.inside(again), "done\n\n" + sentence + " What the command made there is now " + git + ".replaced.]") && back() && read_file(git + ".replaced/hooks/pre-commit") == "evil\n");
        CHECK(has(area.inside(again), git + ".replaced-2.]") && back() && fs::is_directory(git + ".replaced-2"));
        CHECK(ends_with(area.inside("mv .git elsewhere"), sentence + "]") && back());
        // Also when it is stopped.
        const CancelToken stop = make_cancel();
        std::thread user([&] {
            for (int waited = 0; waited < 500 && !fs::exists(area.project + "/now"); waited++) std::this_thread::sleep_for(std::chrono::milliseconds(20));
            stop->store(true);
        });
        CHECK_THROWS(shell::run("rm .git && touch now && sleep 60", Workspace(area.project), true, 60, stop));
        user.join();
        CHECK(back());
    }
}
