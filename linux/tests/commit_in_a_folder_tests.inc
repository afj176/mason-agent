// docs/design/review-fixes.md §3: "Also commit after each run" in a project that is a folder inside a repository. The commit
// holds only files of the project, and Mason names them from there. The rules are those of run_commit_tests.inc.

/// The project "apps/web shop", or another folder, of the repository "site", which has files beside it too.
struct FolderProject : Committed {
    const fs::path site = box.base / "site";

    explicit FolderProject(const std::string& folder = "apps/web shop") : Committed(false) {
        fs::create_directories(site / folder);
        box.project = site / folder;
        workspace = Workspace(box.project.string());
        session = store.create(workspace.root(), Permission::WorkspaceEdits);
        session.commit_after_run = true;
        run("git init -q -b main " + shell::quote(site.string()));
        settings();
        for (const std::string name : {"a", "b", "c"}) write(name + ".txt", name + "\n");
        write("in/ü \"x\".txt", "x\n");
        beside("top.txt", "top\n");
        beside(".gitignore", "out/\n");
        commit("start");
    }
    void beside(const std::string& name, const std::string& text) const { std::ofstream(site / name) << text; }
    /// The words after the run, the files of the last commit and what Git still lists as changed, both by their names in Git.
    void check(const std::string& what, const std::string& note, const std::string& held, const std::string& open) const {
        const auto listed = [&](const std::string& command) { return replace_all(run("git -c core.quotepath=false " + command), "\n", ", "); };
        const std::string last = listed("show --name-only --no-renames --format= HEAD"), left = listed("status --porcelain -uall | sed 's/^ *//'");
        expect(finished_note(session) == note, what + ": the words: " + finished_note(session));
        expect(last == held, what + ": the commit holds: " + last);
        expect(left == open, what + ": still open: " + left);
    }
};

static void test_commit_in_a_folder() {
    // Beside the project you have work of your own, staged and not, and a command of the run writes there too.
    FolderProject p;
    p.beside("top.txt", "mine\n");
    p.beside("staged.txt", "mine\n");
    p.run("git add ../../staged.txt");
    p.ask({line("echo two > a.txt; rm b.txt; echo more >> 'in/ü \"x\".txt'; echo made > 'new one.txt'; echo by a command > ../../made.txt")});
    p.check("a run", "Committed 4 files.", "apps/web shop/a.txt, apps/web shop/b.txt, \"apps/web shop/in/ü \\\"x\\\".txt\", apps/web shop/new one.txt", "A  staged.txt, M top.txt, ?? made.txt");
    expect(p.run("git log -1 --format=%b") == "Changed by Mason:\n- a.txt\n- b.txt\n- in/ü \"x\".txt\n- new one.txt", "the message names them from the project: " + p.run("git log -1 --format=%b"));
    p.ask({add("more", {"a"})});
    p.check("the next one", "Committed 1 file.", "apps/web shop/a.txt", "A  staged.txt, M top.txt, ?? made.txt");
    Agent::undo_latest(p.session, p.store);
    expect(p.read("a.txt") == "two\n" && p.commits() == "The files are ready now | The files are ready now | start", "Undo puts the file back, and the commit stays: " + p.read("a.txt"));

    // You changed b.txt before, save c.txt while the run is busy with a.txt, and a.txt after its last step.
    FolderProject open;
    open.write("b.txt", "b\nmine\n");
    open.ask({add("more", {"a"}), add("more", {"b", "c", "new"})}, {.meanwhile = {{2, [&] { open.write("c.txt", "c\nmine\n"); }}, {3, [&] { open.write("a.txt", "mine\n"); }}}});
    open.check("your own changes", "Committed 2 files. b.txt and c.txt stay out: they had other uncommitted changes.", "apps/web shop/a.txt, apps/web shop/new.txt", "M \"apps/web shop/a.txt\", M \"apps/web shop/b.txt\", M \"apps/web shop/c.txt\"");
    expect(open.run("git show HEAD:./a.txt") == "a\nmore" && open.read("a.txt") == "mine\n", "each version is where it belongs: " + open.run("git show HEAD:./a.txt"));

    // A commit the run makes itself takes your lines in, and needs no other.
    FolderProject half;
    half.write("a.txt", "a\nmine\n");
    half.ask({line("echo more >> b.txt; git commit -q -a -m half"), add("again", {"a", "c"})});
    half.check("after its own commit", "Committed 2 files.", "apps/web shop/a.txt, apps/web shop/c.txt", "");
    expect(half.commits() == "The files are ready now | half | start", "on top of that commit: " + half.commits());
}

static void test_commit_in_a_folder_of_other_kinds() {
    // A merge that waits in the repository isn't concluded.
    FolderProject merging;
    merging.run("git switch -q -c other; echo o > ../../other.txt; git add ../../other.txt; git commit -q -m other; git switch -q main; git commit -q --allow-empty -m main; git merge -q --no-commit other");
    merging.ask({add("more", {"a"})});
    merging.check("a merge", "Not committed: a merge or rebase is not finished yet.", "", "M \"apps/web shop/a.txt\", A  other.txt");

    // Another Git program is at work in the repository.
    FolderProject busy;
    busy.beside(".git/index.lock", "");
    busy.ask({add("more", {"a"})});
    busy.check("a busy repository", "Not committed: another Git program is working in this repository.", ".gitignore, apps/web shop/a.txt, apps/web shop/b.txt, apps/web shop/c.txt, \"apps/web shop/in/ü \\\"x\\\".txt\", top.txt",
               "M \"apps/web shop/a.txt\"");

    // The .git of a linked worktree is a file.
    FolderProject linked;
    linked.run("git worktree add -q -b copy '" + (linked.box.base / "copy").string() + "'");
    linked.session = linked.store.create((linked.box.base / "copy/apps/web shop").string(), Permission::WorkspaceEdits);
    linked.session.commit_after_run = true;
    linked.ask({add("more", {"a"})});
    expect(finished_note(linked.session) == "Committed 1 file." && linked.run("git log --format=%s copy") == "The files are ready now\nstart" && linked.commits() == "start", "in a worktree: " + finished_note(linked.session));

    // Git ignores this folder, so its files are not the repository's, unless you added some all the same.
    const std::string none = "Not committed: this project isn't a Git repository.";
    FolderProject ignored("out/web");
    ignored.ask({add("more", {"a"})});
    ignored.check("a folder that Git ignores", none, ".gitignore, top.txt", "");
    ignored.run("git add -f b.txt; git commit -q -m added");
    ignored.ask({add("more", {"b"})});
    ignored.check("with a file you added", "Committed 1 file.", "out/web/b.txt", "");
    Committed plain(false);
    plain.write("a.txt", "a\n");
    plain.ask({add("more", {"a"})});
    expect(finished_note(plain.session) == none, "no repository: " + finished_note(plain.session));

    // The run makes the folder a repository of its own, where only what you had changed before is known to be yours.
    FolderProject own;
    own.write("b.txt", "mine\n");
    own.ask({line("git init -q -b main; git config user.name Check; git config user.email check@localhost; git config commit.gpgsign false"), add("more", {"a", "b", "made"})});
    own.check("a repository of its own", "Committed 2 files. b.txt stays out: it had other uncommitted changes.", "a.txt, made.txt", "?? b.txt, ?? c.txt, ?? \"in/ü \\\"x\\\".txt\"");
    expect(own.run("git -C ../.. log --format=%s") == "start", "and the one around it stays as it was");
}
