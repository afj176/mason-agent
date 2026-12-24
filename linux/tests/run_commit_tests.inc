// docs/design/review-fixes.md §3: which files "Also commit after each run" commits. Everything a request changed goes in,
// except files with uncommitted changes that aren't Mason's: from before the request, or saved while it worked. Every run
// goes through the real agent, the shell and Git, and each request begins with what is in the session's file.

struct RunSetup {
    std::map<size_t, std::function<void()>> meanwhile = {};  ///< What you do while the model thinks about this reply.
    int limit = 0;                                            ///< It pauses after this many steps.
    size_t stop = 0;                                          ///< You press Stop while it thinks about this reply.
    std::string request = "Change them";
    std::string state = "Completed";
};

/// A project with five committed files, a.txt to e.txt, whose runs are committed.
struct Committed : Repository {
    explicit Committed(bool git = true) : Repository(git) {
        session.commit_after_run = true;
        if (!git) return;
        for (const std::string name : {"a", "b", "c", "d", "e"}) write(name + ".txt", name + "\n");
        commit("start");
    }
    void ask(std::vector<ModelReply> steps, const RunSetup& how = {}) {
        session = session_from_json(json::parse(to_json(session).dump()));
        const size_t first = session.activities.size();
        const CancelToken cancel = make_cancel();
        ScriptedModel model;
        model.replies.assign(steps.begin(), steps.end());
        model.replies.push_back(how.stop > 0 ? line("echo never >> a.txt") : say("The files are ready now."));
        model.on_request = [&](size_t number) {
            if (const auto act = how.meanwhile.find(number); act != how.meanwhile.end()) act->second();
            if (number != how.stop) return;
            cancel->store(true);
            std::this_thread::sleep_for(std::chrono::milliseconds(200));  // The agent looks at it every now and then.
        };
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        agent.action_limit = how.limit;
        agent.run(session, how.request, cancel);
        expect(session.state == how.state, "the scripted run ended as written: " + session.state + " · " + session.detail);
        for (size_t i = first; i < session.activities.size(); i++) {
            const Activity& step = session.activities[i];
            expect(step.state == "completed" && (step.tool != "run_command" || starts_with(step.result, "exit 0")), "the scripted run went as written: " + step.tool + " " + step.subject + ": " + step.result);
        }
    }
    /// The words after the run, the files of the last commit, and what Git still lists as changed.
    void check(const std::string& what, const std::string& note, const std::string& held, const std::string& open) const {
        const std::string noted = finished_note(session), last = replace_all(run("git show --name-only --no-renames --format= HEAD"), "\n", " ");
        std::vector<std::string> left;
        for (const std::string& one : split(run("git status --porcelain -uall"), '\n', false)) left.push_back(trim(one));
        expect(noted == note, what + ": the words: " + noted);
        expect(last == held, what + ": the commit holds: " + last);
        expect(join(left, ", ") == open, what + ": still open: " + join(left, ", "));
    }
};

/// Adds a line to each of these files (by their names without ".txt").
static ModelReply add(const std::string& text, const std::vector<std::string>& names) {
    std::vector<std::string> steps;
    for (const std::string& name : names) steps.push_back("echo " + text + " >> " + name + ".txt");
    return line(join(steps, "; "));
}

static void test_run_commit_and_open_files() {
    Committed p;
    p.write("a.txt", "a\nmine\n");
    p.write("c.txt", "c\nmine\n");
    p.run("git add c.txt");
    p.write("mine.txt", "mine\n");
    p.ask({add("more", {"a", "b", "c", "mine"}), line("echo made > made.txt")});
    p.check("files that were open before", "Committed 2 files. a.txt, c.txt and mine.txt stay out: they had other uncommitted changes.", "b.txt made.txt", "M a.txt, MM c.txt, ?? mine.txt");
    expect(p.run("git show :c.txt") == "c\nmine" && p.read("a.txt") == "a\nmine\nmore\n", "what you staged is staged as it was, and the folder has everything");

    // One to five files with other changes, with and without another file to commit.
    for (const auto& [count, names] : std::vector<std::pair<int, std::string>>{{1, "f1.txt"}, {2, "f1.txt and f2.txt"}, {3, "f1.txt, f2.txt and f3.txt"}, {5, "f1.txt, f2.txt and 3 more"}}) {
        for (const bool more : {true, false}) {
            Committed q;
            for (int i = 1; i <= count; i++) q.write("f" + std::to_string(i) + ".txt", "mine\n");
            q.ask({line(std::string("for f in f*.txt; do echo more >> $f; done") + (more ? "; echo more >> a.txt" : ""))});
            const std::string note = finished_note(q.session);
            expect(note == (more ? "Committed 1 file. " + names + (count == 1 ? " stays out: it" : " stay out: they") + " had other uncommitted changes." : "Not committed: " + names + " had other uncommitted changes."), "the files are named: " + note);
            expect(q.commits() == (more ? "The files are ready now | start" : "start"), "and stay out: " + q.commits());
        }
    }
    // By its path from the project, with nothing in it that a terminal would obey.
    Committed odd;
    odd.write("in/x\x1b[2Ky.txt", "mine\n");
    odd.ask({line("for f in in/*; do echo more >> \"$f\"; done")});
    expect(finished_note(odd.session) == "Not committed: in/x␛[2Ky.txt had other uncommitted changes.", "a name with control characters: " + finished_note(odd.session));
}

/// You save a file while the request is busy with another one, and only then Mason changes it: for the first time, or again.
static void test_run_commit_and_files_saved_meanwhile() {
    const ModelReply read = call("read_file", {{"path", "b.txt"}});
    const std::vector<std::pair<std::string, std::vector<ModelReply>>> ways = {
        {"edit_file", {read, call("edit_file", {{"path", "b.txt"}, {"old_text", "mine"}, {"new_text", "mine, more"}})}},
        {"write_file", {read, call("write_file", {{"path", "b.txt"}, {"content", "b\nmine, more\n"}})}},
        {"apply_patch", {read, call("apply_patch", {{"input", "*** Begin Patch\n*** Update File: b.txt\n@@\n-mine\n+mine, more\n*** End Patch"}})}},
        {"a command", {line("printf 'b\\nmine, more\\n' > b.txt")}},
        {"a helper", {call("delegate_task", {{"task", "Change b.txt."}, {"files", {"b.txt"}}}), read, call("edit_file", {{"path", "b.txt"}, {"old_text", "mine"}, {"new_text", "mine, more"}}), say("Changed.")}}};
    const std::string words = "Committed 1 file. b.txt stays out: it had other uncommitted changes.";
    for (const auto& [way, steps] : ways) {
        for (const bool again : {false, true}) {
            Committed p;
            const std::string what = way + (again ? ", again" : ", for the first time");
            std::vector<ModelReply> all = {add("more", again ? std::vector<std::string>{"a", "b"} : std::vector<std::string>{"a"})};
            all.insert(all.end(), steps.begin(), steps.end());
            p.ask(all, {.meanwhile = {{2, [&] { p.write("b.txt", "b\nmine\n"); }}}});
            expect(p.read("b.txt") == "b\nmine, more\n", what + ": it is changed: " + p.read("b.txt"));
            p.check(what, words, "a.txt", "M b.txt");
            // Your line is still in it, so the next request keeps it out as well.
            p.ask({add("again", {"a", "b"})});
            p.check(what + ", the next request", words, "a.txt", "M b.txt");
        }
    }
    Committed made;
    made.ask({add("more", {"a"}), add("more", {"notes"})}, {.meanwhile = {{2, [&] { made.write("notes.txt", "mine\n"); }}}});
    made.check("a file you made meanwhile", "Committed 1 file. notes.txt stays out: it had other uncommitted changes.", "a.txt", "?? notes.txt");
    // After Mason's last step on it: Mason's version is committed and yours stays in the folder. The next request keeps it out.
    Committed after;
    after.ask({add("more", {"a", "b"}), add("more", {"c"})}, {.meanwhile = {{2, [&] { after.write("a.txt", "mine\n"); }}}});
    after.check("a file you save after Mason's last step", "Committed 3 files.", "a.txt b.txt c.txt", "M a.txt");
    expect(after.run("git show HEAD:a.txt") == "a\nmore" && after.read("a.txt") == "mine\n", "each version is where it belongs");
    after.ask({add("again", {"a", "b"})});
    after.check("and the next request", "Committed 1 file. a.txt stays out: it had other uncommitted changes.", "b.txt", "M a.txt");
}

/// Git may keep a file with other line endings, as a pointer (Git LFS), or in a form only a program of the project can read.
static void test_run_commit_and_files_in_another_form() {
    Committed p;
    const std::string script = (p.box.base / "clean.sh").string(), kept = (p.box.base / "lfs").string();
    std::ofstream(script) << "cat > '" + kept + "'; printf 'version https://git-lfs.github.com/spec/v1\\noid sha256:%s\\nsize %d\\n' $(sha256sum < '" + kept + "' | cut -c1-64) $(wc -c < '" + kept + "')\n";
    for (const std::string& setting : std::vector<std::string>{"core.autocrlf true", "filter.lfs.clean \"sh '" + script + "'\"", "filter.turned.clean 'tr a-z n-za-m'", "filter.turned.smudge 'tr a-z n-za-m'"}) p.run("git config " + setting);
    p.write(".gitattributes", "*.png filter=lfs -text\n*.rot filter=turned\n");
    const std::vector<std::string> names = {"1.png", "2.png", "1.rot", "2.rot", "1.md", "2.md"};
    for (const std::string& name : names) p.write(name, "text\r\n");
    p.run("touch -d '1 minute ago' [12].*");
    p.commit("more");
    expect(starts_with(p.run("git show HEAD:1.png"), "version https://git-lfs") && p.run("git show HEAD:1.rot") == "grkg" && p.run("git cat-file -s HEAD:1.md") == "5", "Git keeps them in another form: " + p.run("git show HEAD:1.png HEAD:1.rot"));
    // You save the second one of each before Mason changes it.
    p.ask({line("for f in [12].*; do printf 'more\\r\\n' >> $f; done")}, {.meanwhile = {{1, [&] { for (const std::string name : {"2.png", "2.rot", "2.md"}) p.write(name, "text\r\nmine\r\n"); }}}});
    expect(finished_note(p.session) == "Committed 3 files. 2.md, 2.png and 2.rot stay out: they had other uncommitted changes.", "in another form: " + finished_note(p.session));
    expect(p.run("git show HEAD:1.rot") == "grkg\nzber" && p.run("git show HEAD:1.png").find("size 12") != std::string::npos && p.run("git show HEAD:2.rot") == "grkg", "Mason's versions, in that form: " + p.run("git show HEAD:1.rot HEAD:1.png"));
}

/// Continue goes on with the same request: what it changed before the pause is its own, and what it found stays out.
static void test_run_commit_and_a_pause() {
    for (const bool known : {true, false}) {
        Committed p;
        p.write("c.txt", "c\nmine\n");
        p.write("f.txt", "mine\n");
        p.ask({add("more", {"a", "b", "d", "e"}), add("made", {"made"})}, {.limit = 2, .state = "Stopped"});
        expect(p.commits() == "start", "a paused request is not committed: " + p.commits());
        // Meanwhile you save three of its files and one it comes to later, and commit f.txt.
        for (const std::string name : {"b", "d", "e"}) p.write(name + ".txt", name + "\nmine\n");
        p.write("later.txt", "mine\n");
        p.run("git add f.txt && git commit -q -m mine");
        if (!known) {
            // A session of an earlier version doesn't say what the request found.
            json saved = to_json(p.session);
            saved["turns"][0].erase("others");
            p.session = session_from_json(saved);
        }
        p.ask({add("again", {"a", "c", "d", "f", "later"})}, {.request = Agent::kContinue});
        expect(p.session.turns.size() == 1, "it is one request");
        if (known) {
            p.check("Continue", "Committed 5 files. c.txt, d.txt and later.txt stay out: they had other uncommitted changes.", "a.txt b.txt e.txt f.txt made.txt", "M b.txt, M c.txt, M d.txt, M e.txt, ?? later.txt");
            expect(p.run("git show HEAD:a.txt HEAD:b.txt HEAD:e.txt HEAD:f.txt") == "a\nmore\nagain\nb\nmore\ne\nmore\nmine\nagain" && p.read("b.txt") == "b\nmine\n", "each file as Mason left it: " + p.run("git show HEAD:a.txt HEAD:b.txt HEAD:e.txt HEAD:f.txt"));
        } else {
            p.check("Continue without a list", "Committed 1 file. a.txt, b.txt and 5 more stay out: they had other uncommitted changes.", "f.txt", "M a.txt, M b.txt, M c.txt, M d.txt, M e.txt, ?? later.txt, ?? made.txt");
        }
    }
}

/// What an earlier request of the session left uncommitted is Mason's, unless you changed the file too.
static void test_run_commit_after_an_uncommitted_run() {
    const std::vector<ModelReply> first = {add("one", {"a", "b", "c", "d"}), add("one", {"made"})};
    for (const std::string way : {"stopped", "a question", "paused"}) {
        Committed p;
        p.write("c.txt", "c\nmine\n");
        std::vector<ModelReply> steps = first;
        if (way == "a question") steps.push_back(call("ask_user", {{"question", "Shall I go on?"}, {"options", {"Yes", "No"}}}));
        p.ask(steps, {.limit = way == "paused" ? 2 : 0, .stop = way == "stopped" ? size_t{3} : size_t{0}, .state = way == "a question" ? "Needs your answer" : "Stopped"});
        expect(p.commits() == "start", way + ": nothing is committed: " + p.commits());
        p.write("d.txt", "d\none\nmine\n");
        p.ask({add("two", {"a", "c", "d", "made"})});
        const std::string out = " c.txt and d.txt stay out: they had other uncommitted changes.";
        p.check(way, "Committed 2 files." + out, "a.txt made.txt", "M b.txt, M c.txt, M d.txt");
        expect(p.run("git show HEAD:a.txt") == "a\none\ntwo", way + ": with what both requests did: " + p.run("git show HEAD:a.txt"));
        // Your changes are still in these two, whoever changed them last.
        p.ask({add("three", {"a", "b", "c", "d"})});
        p.check(way + ", a third request", "Committed 2 files." + out, "a.txt b.txt", "M c.txt, M d.txt");
        // Once you have committed them they are like any other file.
        p.run("git commit -q -a -m mine");
        p.ask({add("four", {"c", "d"})});
        p.check(way + ", after your commit", "Committed 2 files.", "c.txt d.txt", "");
    }

    // A version that Undo brings back is Mason's too.
    Committed undone;
    for (const std::string text : {"one", "two"}) undone.ask({add(text, {"a", "made"})}, {.stop = 2, .state = "Stopped"});
    Agent::undo_latest(undone.session, undone.store);
    expect(undone.read("a.txt") == "a\none\n", "the second request is undone: " + undone.read("a.txt"));
    undone.ask({add("three", {"a", "made"})});
    undone.check("after an undo", "Committed 2 files.", "a.txt made.txt", "");

    // What you change in the Design tab between two requests is yours, also in a file that Mason changed before.
    Committed tab;
    tab.ask({add("more", {"a", "b"})}, {.stop = 2, .state = "Stopped"});
    for (const auto& [name, text] : std::vector<std::pair<std::string, std::string>>{{"a.txt", "a\nmore\nmine\n"}, {"c.txt", "c\nmine\n"}, {"new.txt", "mine\n"}}) {
        const std::string before = tab.read(name);
        tab.write(name, text);
        design::record(tab.session, name, before == "<none>" ? std::nullopt : std::optional(before), text, false, "Changed text");
    }
    tab.ask({add("again", {"a", "b", "c", "d", "new"})});
    tab.check("changed in the Design tab", "Committed 2 files. a.txt, c.txt and new.txt stay out: they had other uncommitted changes.", "b.txt d.txt", "M a.txt, M c.txt, ?? new.txt");

    // Nobody noted what a request found while the switch was off, or in an earlier version.
    Committed off;
    off.session.commit_after_run = false;
    off.ask({add("one", {"a", "made"})});
    expect(finished_note(off.session).empty() && off.commits() == "start", "the switch is off: " + finished_note(off.session));
    off.session.commit_after_run = true;
    off.ask({add("two", {"a", "b", "made"})});
    off.check("a request while the switch was off", "Committed 1 file. a.txt and made.txt stay out: they had other uncommitted changes.", "b.txt", "M a.txt, ?? made.txt");
}

/// Once a commit of the run holds your lines, what the run changes after it is only its own.
static void test_run_commit_after_its_own_commits() {
    struct Case {
        std::string name;
        bool stays;
        std::vector<ModelReply> steps;
        size_t mine = 0;  ///< When you change a.txt: before this reply, or before the run.
        bool partly = false;
    };
    const ModelReply all = line("git commit -q -a -m half"), both = add("again", {"a", "b"});
    for (const Case& one : std::vector<Case>{
             {"open before", false, {all, both}},
             {"open before, and changed by the run", false, {add("more", {"a"}), all, both}},
             {"in one command", false, {line("git commit -q -a -m half; echo again >> a.txt; echo again >> b.txt")}},
             {"into the last commit", false, {line("git commit -q -a --amend -m start"), both}},
             {"a commit of another file", true, {line("echo c >> c.txt; git commit -q -m half c.txt"), both}},
             {"a commit that is undone again", true, {line("git commit -q -a -m half; git reset -q --soft HEAD~1; git reset -q"), both}},
             {"staged in part", true, {line("git commit -q -m half"), both}, 0, true},
             {"put aside meanwhile", true, {line("git stash -q"), line("echo c >> c.txt; git commit -q -a -m half"), line("git stash pop -q"), both}},
             {"saved before its commit", false, {add("more", {"b"}), all, both}, 2},
             {"saved between two changes, before its commit", false, {add("more", {"a"}), add("more", {"a"}), all, both}, 2},
             {"saved after its commit", true, {add("more", {"a"}), all, both}, 3},
             {"saved after its commit, and changed twice", true, {add("more", {"a"}), all, both, both}, 3},
             {"open before, and saved after its commit", true, {add("more", {"a"}), all, line("echo c >> c.txt; git commit -q -a -m c"), both}, 4}}) {
        Committed p;
        const auto mine = [&] { p.write("a.txt", p.read("a.txt") + "mine\n"); };
        if (one.mine == 0 || one.mine == 4) mine();
        if (one.partly) {
            p.run("git add a.txt");
            mine();
        }
        p.ask(one.steps, {.meanwhile = one.mine > 0 ? std::map<size_t, std::function<void()>>{{one.mine, mine}} : std::map<size_t, std::function<void()>>{}});
        p.check(one.name, one.stays ? "Committed 1 file. a.txt stays out: it had other uncommitted changes." : "Committed 2 files.", one.stays ? "b.txt" : "a.txt b.txt", one.stays ? "M a.txt" : "");
    }

    // A pull changes the file, but it takes nothing of yours in. Here the file is put aside for it, as `--autostash` does.
    for (const std::string how : {"git merge -q theirs", "git rebase -q theirs"}) {
        Committed pulled;
        for (const std::string name : {"a", "b"}) pulled.write(name + ".txt", "1\n2\n3\n4\n5\n");
        pulled.commit("five lines");
        pulled.run("git switch -q -c theirs; sed -i 's/1/theirs/' a.txt b.txt; git commit -q -a -m theirs; git switch -q main");
        if (how == "git rebase -q theirs") pulled.run("sed -i 's/3/ours/' a.txt; git commit -q -a -m ours");
        pulled.write("a.txt", pulled.read("a.txt") + "mine\n");
        pulled.ask({add("more", {"a", "b"}), line("git stash -q; " + how + "; git stash pop -q"), add("again", {"a", "b"})});
        pulled.check(how, "Committed 1 file. a.txt stays out: it had other uncommitted changes.", "b.txt", "M a.txt");
        expect(pulled.run("git show HEAD:b.txt") == "theirs\n2\n3\n4\n5\nmore\nagain", how + ": on top of theirs: " + pulled.run("git show HEAD:b.txt"));
    }

    // Under its new name a file still holds what was uncommitted in it.
    const ModelReply moved = call("apply_patch", {{"input", "*** Begin Patch\n*** Update File: a.txt\n*** Move to: moved.txt\n@@\n-a\n+more\n*** End Patch"}});
    for (const auto& [way, step] : std::vector<std::pair<std::string, ModelReply>>{{"mv", line("mv a.txt moved.txt; echo more >> moved.txt")}, {"git mv", line("git mv a.txt moved.txt; echo more >> moved.txt")}, {"apply_patch", moved}}) {
        Committed p;
        p.write("a.txt", "a\nmine\nmine too\n");
        p.write("notes.txt", "mine\n");
        p.ask({call("read_file", {{"path", "a.txt"}}), step, line("mv notes.txt kept.txt; mv b.txt other.txt"), add("more", {"kept", "other", "new"})});
        expect(finished_note(p.session) == "Committed 3 files. a.txt, kept.txt and moved.txt stay out: they had other uncommitted changes.", way + ": the words: " + finished_note(p.session));
        const std::string held = replace_all(p.run("git show --name-only --no-renames --format= HEAD"), "\n", " ");
        expect(held == "b.txt new.txt other.txt", way + ": the commit holds: " + held);
        // The next request finds your lines there too.
        p.ask({add("again", {"moved", "kept", "new"})});
        expect(finished_note(p.session) == "Committed 1 file. kept.txt and moved.txt stay out: they had other uncommitted changes.", way + ", the next request: " + finished_note(p.session));
    }
    // Once the run has committed it there, it is the run's.
    Committed taken;
    taken.write("a.txt", "a\nmine\n");
    taken.ask({line("mv a.txt moved.txt; git add moved.txt; git commit -q -m moved"), add("more", {"moved", "b"})});
    expect(finished_note(taken.session) == "Committed 2 files. a.txt stays out: it had other uncommitted changes.", "a commit of the new name: " + finished_note(taken.session));

    // Another request goes on after one that made a commit of its own and was stopped.
    Committed stopped;
    stopped.write("a.txt", "a\nmine\n");
    stopped.ask({all, add("one", {"a"})}, {.stop = 3, .state = "Stopped"});
    stopped.ask({add("two", {"a"})});
    stopped.check("a request after one with a commit of its own", "Committed 1 file.", "a.txt", "");

    // The first commit of a repository.
    const auto start = [](Committed& p) {
        p.session.commit_after_run = true;
        p.write("a.txt", "mine\n");
        p.write("b.txt", "mine\n");
    };
    const auto empty = [&](Committed& p) {
        p.run("git init -q -b main");
        p.settings();
        start(p);
    };
    const ModelReply made = add("made", {"made"});
    Committed yours(false), whole(false), fresh(false);
    empty(yours);
    yours.ask({add("more", {"a"}), made});
    yours.check("a repository without a commit", "Committed 1 file. a.txt stays out: it had other uncommitted changes.", "made.txt", "?? a.txt, ?? b.txt");
    empty(whole);
    whole.ask({line("git add -A; git commit -q -m first"), add("more", {"a"}), made});
    whole.check("one the run made the first commit of", "Committed 2 files.", "a.txt made.txt", "");
    expect(whole.commits() == "The files are ready now | first", "on top of that commit: " + whole.commits());
    // The run makes the repository too. Before that nothing was uncommitted.
    start(fresh);
    fresh.ask({line("git init -q -b main; git config user.name Check; git config user.email check@localhost; git config commit.gpgsign false"), add("more", {"a"}), made});
    fresh.check("a repository the run made", "Committed 2 files.", "a.txt made.txt", "?? b.txt");
}

/// Why there is no commit, in words.
static void test_run_commit_reasons() {
    // Git is asked when the request begins. Without an answer nobody knows whose changes there are.
    Committed broken;
    const std::string index = broken.read(".git/index");
    broken.write(".git/index", "not an index");
    broken.ask({call("write_file", {{"path", "new.txt"}, {"content", "new\n"}})}, {.meanwhile = {{2, [&] { broken.write(".git/index", index); }}}});
    broken.check("Git can't say", "Not committed: Git couldn't say which files had other changes.", "a.txt b.txt c.txt d.txt e.txt", "?? new.txt");

    // Another Git program is at work. Its lock is beside the index, and a linked worktree has an index of its own.
    for (const bool here : {true, false}) {
        Committed p(false);
        p.run("git init -q -b main ../main && cd ../main && git config user.name Check && git config user.email check@localhost && git config commit.gpgsign false && "
              "echo a > a.txt && git add -A && git commit -q -m start && git worktree add -q -b work ../project");
        p.write(here ? "../main/.git/worktrees/project/index.lock" : "../main/.git/index.lock", "");
        p.ask({add("more", {"a"})});
        p.check(here ? "Git is at work here" : "Git is at work in another worktree", here ? "Not committed: another Git program is working in this repository." : "Committed 1 file.", "a.txt", here ? "M a.txt" : "");
    }

    // The project's check passed; it is switched off here; it passed, and then you pressed Stop.
    for (const auto& [way, note] : std::vector<std::pair<std::string, std::string>>{
             {"passed", "Committed 1 file."}, {"switched off", "Not committed: the project's check was not run."}, {"stopped", "Not committed: you stopped the run."}}) {
        Committed p;
        p.write("mason.workflows.json", json{{"version", 1}, {"workflows", {{"gate", {{"executable", "true"}, {"arguments", json::array()}, {"beforeVerify", true}}}}}}.dump());
        p.commit("gate");
        trust::accept(p.workspace.root(), p.box.home);
        policies::command(way == "switched off" ? "hooks off" : "hooks on", p.workspace, p.box.home);
        p.session.permission = Permission::Auto;
        ScriptedModel model;
        // Not with a command: where there is no sandbox, Auto runs none.
        model.replies = {call("read_file", {{"path", "a.txt"}}), call("write_file", {{"path", "a.txt"}, {"content", "a\nmore\n"}}), say("The files are ready now.")};
        const CancelToken cancel = make_cancel();
        Agent agent(p.store, model, [](const ApprovalRequest&) { return true; }, [&](const AgentEvent& event) {
            if (way == "stopped" && event.kind == AgentEvent::Kind::Status && starts_with(event.text, "Project verification passed")) cancel->store(true);
        });
        agent.set_hooks_need_sandbox(false);
        agent.run(p.session, "Change it", cancel);
        p.check("the project's check: " + way + " (" + p.session.state + ", " + p.session.verification + ")", note, way == "passed" ? "a.txt" : "mason.workflows.json", way == "passed" ? "" : "M a.txt");
    }
}

/// The names of files a request has nothing to do with don't make a session long, and don't leave this computer.
static void test_run_commit_and_the_session() {
    Committed p;
    p.write("plans.txt", "one\n");
    p.commit("plans");
    p.write("plans.txt", "two\n");
    p.write("b.txt", "b\nmine\n");
    p.run("mkdir pile && for i in $(seq 3000); do echo x > pile/$i.txt; done");
    const auto has = [&](const std::string& name) { return to_json(p.session).dump().find(name) != std::string::npos; };
    p.ask({add("more", {"a", "b"}), add("more", {"a"})}, {.limit = 1, .state = "Stopped"});
    expect(has("pile/2999.txt") && has("plans.txt"), "a paused request keeps its whole list");
    for (const bool sanitize : {true, false}) {
        const std::string exported = transfer::export_session(p.session, sanitize);
        expect(sanitize == (exported.find("plans.txt") == std::string::npos), "a sanitized copy has no names");
        const Session there = transfer::import_session(exported, p.store, p.workspace.root());
        expect(to_json(there).dump().find("plans.txt") == std::string::npos, "and another project has other files");
    }
    p.ask({add("more", {"a", "c"})});
    p.check("the next request", "Committed 2 files.", "a.txt c.txt", p.run("git status --porcelain -uall | sed 's/^ *//' | paste -sd, | sed 's/,/, /g'"));
    expect(!has("pile/") && !has("plans.txt"), "a request that is over keeps only the names of its own files");
    p.ask({add("more", {"b"})});
    p.check("one that changes your file", "Not committed: b.txt had other uncommitted changes.", "a.txt c.txt", p.run("git status --porcelain -uall | sed 's/^ *//' | paste -sd, | sed 's/,/, /g'"));
}
