// docs/design/review-fixes.md §2 and §3: Undo, Redo and Rewind around ignored files, commits the run made, other commits
// and branches, and "Also commit after each run". Every run goes through the real agent with real Git.
#include "design.hpp"
#include "put_back.hpp"
#include "sanitized.hpp"

static void expect(bool ok, const std::string& what) {
    if (ok) return;
    failures++;
    std::cerr << "  FAILED " << what << "\n";
}

/// Sets a variable for as long as it lives.
struct Variable {
    std::string name;
    std::optional<std::string> before;
    Variable(const std::string& name, const std::string& value) : name(name) {
        if (const char* given = std::getenv(name.c_str())) before = given;
        setenv(name.c_str(), value.c_str(), 1);
    }
    ~Variable() {
        if (before) setenv(name.c_str(), before->c_str(), 1);
        else unsetenv(name.c_str());
    }
};

/// A project in a fresh folder, with its session and what the checks need to look at it.
struct Repository {
    Sandbox box;
    Workspace workspace;
    SessionStore store;
    Session session;

    explicit Repository(bool git = true) : workspace(box.project.string()), store(box.home), session(store.create(workspace.root(), Permission::WorkspaceEdits)) {
        fs::remove(box.project / "calc.py");
        if (!git) return;
        run("git init -q -b main");
        settings();
    }
    void settings() const { run("git config user.name Check && git config user.email check@localhost && git config commit.gpgsign false"); }
    std::string run(const std::string& line) const {
        const CommandResult said = shell::run(line, workspace, false, 60);
        expect(said.exit_code == 0, line + ": " + said.output);
        return trim(said.output);
    }
    void write(const std::string& path, const std::string& text) const { box.write(path, text); }
    std::string read(const std::string& path) const { return fs::exists(box.project / path) ? box.read(path) : "<none>"; }
    void commit(const std::string& message) const { run("git add -A && git commit -q -m '" + message + "'"); }
    std::string commits() const { return replace_all(run("git log --format=%s"), "\n", " | "); }
    /// Every file outside .git, with what is in it. "#x " is in front when the file can be run.
    std::map<std::string, std::string> files() const {
        std::map<std::string, std::string> all;
        for (fs::recursive_directory_iterator it(box.project), end; it != end; ++it) {
            const std::string name = it->path().string().substr(box.project.string().size() + 1);
            if (name == ".git") it.disable_recursion_pending();
            else if (fs::is_regular_file(it->symlink_status())) all[name] = (Workspace::can_run(it->path()) ? "#x " : "") + read_file(it->path());
        }
        return all;
    }
    /// One request through the agent: these calls, then an answer. `meanwhile` runs just before reply number `at`, or
    /// before the answer.
    void ask(std::vector<ModelReply> steps, const std::function<void()>& meanwhile = nullptr, size_t at = 0) {
        ask_while(steps, {{at == 0 ? steps.size() + 1 : at, meanwhile}});
    }
    void ask_while(const std::vector<ModelReply>& steps, const std::map<size_t, std::function<void()>>& meanwhile) {
        const size_t first = session.activities.size();
        ScriptedModel model;
        model.replies.assign(steps.begin(), steps.end());
        model.replies.push_back(say("The files are ready now."));
        model.on_request = [&](size_t number) {
            if (const auto found = meanwhile.find(number); found != meanwhile.end() && found->second) found->second();
        };
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [&](const AgentEvent& event) { if (event.kind == AgentEvent::Kind::Status) said = event.text; }).run(session, "Do the work");
        expect(session.state == "Completed", "the scripted run ended as written: " + session.state + " · " + session.detail);
        for (size_t i = first; i < session.activities.size(); i++) {
            const Activity& step = session.activities[i];
            expect(step.state == "completed" && (step.tool != "run_command" || starts_with(step.result, "exit 0")), "the scripted run went as written: " + step.tool + " " + step.subject + ": " + step.result);
        }
    }
    std::vector<std::string> changed() const {
        std::vector<std::string> paths;
        for (const FileChange& change : session.turns.back().changes) paths.push_back(change.path);
        std::sort(paths.begin(), paths.end());
        return paths;
    }
    std::string said;  ///< The agent's last status line: what became of the commit after a run.
};

static ModelReply line(const std::string& command) { return call("run_command", {{"command", command}}); }

static std::string differences(const std::map<std::string, std::string>& wanted, const std::map<std::string, std::string>& found) {
    std::string text;
    for (const auto& [path, content] : wanted) {
        if (!found.count(path)) text += path + " is gone, ";
        else if (found.at(path) != content) text += path + " has other content, ";
    }
    for (const auto& [path, content] : found) text += wanted.count(path) ? "" : path + " is there, ";
    return text;
}

/// Undo, Redo, Rewind and "Undo all" around one run: the files go back, come again and go back; the commits stay.
static void there_and_back(const std::string& name, Repository& project, std::vector<std::string> changed, const std::vector<ModelReply>& steps) {
    const auto before = project.files();
    project.ask(steps);
    const auto after = project.files();
    const bool git = fs::exists(project.box.project / ".git");
    const std::string log = git ? project.run("git log --all --format=%H") : "";
    std::sort(changed.begin(), changed.end());
    expect(project.changed() == changed, name + ": the run's files are listed: " + join(project.changed(), ", "));
    expect(project.session.ending && project.session.ending->kept == static_cast<int>(changed.size()), name + ": and counted: " + std::to_string(project.session.ending ? project.session.ending->kept : -1));
    // Everything again from the saved file: nothing it needs is only in memory.
    SessionStore::flush();
    project.session = session_from_json(json::parse(to_json(project.session).dump()));
    const auto put = [&](const std::optional<UndoResult>& result, const std::map<std::string, std::string>& wanted, const std::string& what) {
        expect(result && result->skipped.empty(), name + ": " + what + " takes nothing for the user's own change: " + (result ? join(result->skipped, ", ") : "nothing happened"));
        expect(project.files() == wanted, name + ": " + what + ": " + differences(wanted, project.files()));
    };
    put(Agent::undo_latest(project.session, project.store), before, "Undo puts the files back as they were");
    put(Agent::undo_latest(project.session, project.store, true), after, "Redo brings the run's files again");
    const keep::Outcome rewound = keep::rewind(project.session, project.box.home, project.session.turns.size() - 1, keep::Rewind::Files);
    expect(rewound.ok() && project.files() == before, name + ": Rewind puts the files back: " + rewound.message + " " + differences(before, project.files()));
    put(Agent::undo_latest(project.session, project.store, true), after, "Redo after Rewind");
    const keep::Outcome each = keep::undo_all(project.session, project.box.home);
    expect(each.ok() && project.files() == before, name + ": undoing every file puts them back: " + each.message + " " + differences(before, project.files()));
    if (git) expect(project.run("git log --all --format=%H") == log, name + ": the commits themselves stay");
}

/// What the ignore rules hid before the run is never deleted, however short the list is afterwards.
static void test_undo_and_ignored_files() {
    const auto hidden = [](Repository& project) {
        project.write("app.c", "one\n");
        project.commit("first");
        project.write(".gitignore", "local.db\nuploads/\n*.log\n");
        project.write("app.c", "two\n");
        project.commit("second");
        for (const auto& [path, text] : std::map<std::string, std::string>{{"local.db", "my data"}, {"uploads/photo.jpg", "a photo"}, {"uploads/deep/other.jpg", "another"}, {"notes.log", "a log"}}) project.write(path, text);
    };
    Repository older, rewritten, longer;
    hidden(older);
    there_and_back("an older commit with a shorter ignore list", older, {".gitignore", "app.c"}, {line("git checkout -q HEAD~1")});
    hidden(rewritten);
    there_and_back("a rewritten .gitignore", rewritten, {".gitignore"}, {line("echo '*.log' > .gitignore")});
    longer.write("app.c", "one\n");
    longer.commit("first");
    longer.write("local.db", "my data");
    longer.write("out/a.txt", "a");
    there_and_back("a longer ignore list", longer, {".gitignore"}, {line("printf 'local.db\\nout/\\n' > .gitignore")});

    // The same without Git, where the snapshot walks the folder.
    Repository plain(false), large(false);
    plain.write("app.c", "one\n");
    plain.write(".gitignore", "local.db\nuploads/\n");
    plain.write("local.db", "my data");
    plain.write("uploads/photo.jpg", "a photo");
    there_and_back("a rewritten .gitignore without Git", plain, {".gitignore", "new.txt"}, {line("echo new > new.txt; : > .gitignore")});
    // A file over the size limit is noted too: shrinking it does not make it new.
    large.write("a.txt", "a\n");
    large.write("video.bin", std::string(snapshot::kMaxFileBytes + 1, 'v'));
    large.ask({line("echo small > video.bin")});
    Agent::undo_latest(large.session, large.store);
    expect(large.changed().empty() && large.read("video.bin") == "small\n", "a file that was too large to keep is neither listed nor deleted: " + join(large.changed(), ", "));
}

/// What the run itself hides was known before it, so what became of it is listed and put back.
static void test_undo_of_newly_ignored_files() {
    const std::vector<std::string> wanted = {".gitignore", "dist/changed.js", "dist/deleted.js"};
    const auto built = [](Repository& project) {
        for (const auto& [path, text] : std::map<std::string, std::string>{{"dist/deleted.js", "deleted\n"}, {"dist/changed.js", "one\n"}, {"dist/same.js", "same\n"}}) project.write(path, text);
    };
    for (const bool git : {false, true}) {
        const std::string where = git ? " in a repository" : "";
        const auto start = [&](Repository& project) {
            project.write("app.c", "one\n");
            if (git) project.commit("start");
            built(project);
        };
        Repository once(git), apart(git), edited(git), helped(git), made(git), user(git);
        start(once);
        there_and_back("a folder the run hides" + where, once, wanted, {line("echo dist/ > .gitignore; rm dist/deleted.js; echo two > dist/changed.js")});
        start(apart);
        there_and_back("a folder hidden by one command and changed by the next ones" + where, apart, wanted, {line("echo dist/ > .gitignore"), line("rm dist/deleted.js"), line("echo two > dist/changed.js")});
        start(edited);
        there_and_back("a folder hidden by an edit and changed by a command" + where, edited, wanted, {call("write_file", {{"path", ".gitignore"}, {"content", "dist/\n"}}), line("rm dist/deleted.js; echo two > dist/changed.js")});
        start(helped);
        there_and_back("a folder hidden by the run and changed by its helper" + where, helped, wanted,
                       {line("echo dist/ > .gitignore"), call("delegate_task", {{"task", "Build it again"}, {"files", {"dist/changed.js"}}}), line("rm dist/deleted.js; echo two > dist/changed.js"), say("Built again.")});
        start(made);
        made.ask({line("echo dist/ > .gitignore; echo new > dist/new.js; echo two > dist/changed.js")});
        expect(made.changed() == std::vector<std::string>{".gitignore", "dist/changed.js"}, "a file made in the folder the run hides is not listed" + where + ": " + join(made.changed(), ", "));
        Agent::undo_latest(made.session, made.store);
        expect(made.read("dist/new.js") == "new\n" && made.read("dist/changed.js") == "one\n" && made.read(".gitignore") == "<none>", "and stays" + where);
        start(user);
        user.ask({line("echo dist/ > .gitignore"), line("echo two > app.c")}, [&] { user.write("dist/changed.js", "my own edit\n"); }, 2);
        expect(user.changed() == std::vector<std::string>{".gitignore", "app.c"}, "what the user changes there between two commands is not the run's" + where + ": " + join(user.changed(), ", "));
        Agent::undo_latest(user.session, user.store);
        expect(user.read("dist/changed.js") == "my own edit\n" && user.read("app.c") == "one\n", "and stays theirs" + where);

        // The list after the run is cut off at the file limit before it reaches the files that were known.
        Repository many(git);
        start(many);
        std::vector<std::string> all = {"dist/changed.js", "dist/deleted.js"};
        for (size_t i = 0; i < snapshot::kMaxFiles; i++) all.push_back("a" + std::to_string(10000 + i));
        there_and_back("more files than a list holds" + where, many, all, {line("i=10000; while [ $i -lt " + std::to_string(10000 + snapshot::kMaxFiles) + " ]; do echo x > a$i; i=$((i+1)); done; rm dist/deleted.js; echo two > dist/changed.js")});
    }
    Repository tracked, taken;
    for (Repository* project : {&tracked, &taken}) {
        built(*project);
        project->commit("start");
    }
    there_and_back("a tracked folder the run deletes and hides", tracked, {".gitignore", "dist/changed.js", "dist/deleted.js", "dist/same.js"}, {line("rm -r dist; echo dist/ > .gitignore")});
    there_and_back("a folder the run takes out of Git", taken, wanted, {line("git rm -r -q --cached dist && echo dist/ > .gitignore && git add .gitignore && git commit -q -m 'without dist'"), line("rm dist/deleted.js; echo two > dist/changed.js")});
}

/// A file Mason can't read any more can't be put back safely: it stays, and Undo names it unless it is what it was.
static void test_undo_of_unreadable_files() {
    const auto reload = [](Repository& project) {
        SessionStore::flush();
        project.session = session_from_json(json::parse(to_json(project.session).dump()));
    };
    const std::string grow = "head -c " + std::to_string(snapshot::kMaxFileBytes + 1) + " /dev/zero > ";
    for (const bool git : {false, true}) {
        const std::string where = git ? " in a repository" : "";
        // Too large now. In a repository one of the two is in the last commit as it is.
        Repository grown(git), shrunk(git);
        for (Repository* project : {&grown, &shrunk}) {
            project->write("a.txt", "one\n");
            project->write("old.log", "old\n");
            if (git) project->commit("start");
            project->write("app.log", "small\n");
        }
        const std::vector<std::string> logs = {"app.log", "old.log"};
        grown.ask({line("echo two > a.txt; " + grow + "app.log; " + grow + "old.log")});
        expect(grown.changed() == std::vector<std::string>{"a.txt"}, "a file that grew too large is not listed" + where + ": " + join(grown.changed(), ", "));
        reload(grown);
        keep::Outcome undone = keep::undo_all(grown.session, grown.box.home);
        expect(undone.done == std::vector<std::string>{"a.txt"} && undone.conflicts == logs, "undoing every file names it" + where + ": " + undone.message);
        grown.write("a.txt", "two\n");
        undone = keep::rewind(grown.session, grown.box.home, 0, keep::Rewind::Files);
        expect(undone.message == "Put back 1 file. app.log, old.log changed after Mason edited them, so they were left alone." && fs::file_size(grown.box.project / "app.log") == snapshot::kMaxFileBytes + 1, "and so does Rewind" + where + ": " + undone.message);
        there_and_back("a file that was too large for a while" + where, shrunk, logs, {line(grow + "app.log; " + grow + "old.log"), line("echo new > app.log; rm old.log")});

        // Nothing but such a file: there is no list, and /undo still says so.
        Repository only(git);
        only.write("app.log", "small\n");
        only.ask({line(grow + "app.log")});
        const std::optional<UndoResult> said = Agent::undo_latest(only.session, only.store);
        expect(only.changed().empty() && said && said->restored.empty() && said->skipped == std::vector<std::string>{"app.log"} && !Agent::undo_latest(only.session, only.store, true), "a run that left nothing else" + where);

        // Moved, with a link left behind: what the link leads to is not deleted for good.
        for (const bool apart : {false, true}) {
            Repository moved(git);
            moved.write("a.txt", "one\n");
            moved.write("b.txt", "bee\n");
            moved.write("dist/a.js", "a\n");
            moved.write("dist/deep/b.js", "b\n");
            if (git) moved.commit("start");
            const std::string move = "mv dist real; mv b.txt c.txt; echo two > a.txt", link = "ln -s real dist; ln -s c.txt b.txt";
            moved.ask(apart ? std::vector<ModelReply>{line(move), line(link)} : std::vector<ModelReply>{line(move + "; " + link)});
            reload(moved);
            undone = keep::undo_run(moved.session, moved.box.home, moved.session.turns.back().id);
            expect(undone.ok() && moved.read("a.txt") == "one\n" && moved.read("b.txt") == "bee\n" && moved.read("dist/a.js") == "a\n" && moved.read("dist/deep/b.js") == "b\n" && moved.read("c.txt") == "<none>",
                   std::string("a folder and a file moved behind links") + (apart ? " by the next command" : "") + where + ": " + undone.message + " " + join(moved.changed(), ", "));
        }

        // No access. The administrator can read everything, so there is nothing to see then.
        if (::geteuid() == 0) continue;
        for (const bool open_again : {false, true}) {
            Repository locked(git);
            locked.write("a.txt", "one\n");
            if (git) locked.commit("start");
            // Size and time say that the second one is what it was; the first was written too lately to go by them.
            for (const char* name : {"locked.txt", "older.txt"}) locked.write(name, "mine\n");
            locked.run("touch -d '1 hour' locked.txt; touch -d '1 hour ago' older.txt");
            locked.write("closed/b.txt", "mine too\n");
            locked.ask({line("echo two > a.txt; chmod 000 locked.txt older.txt closed")});
            expect(locked.changed() == std::vector<std::string>{"a.txt"}, "files without access are not listed" + where + ": " + join(locked.changed(), ", "));
            const auto unlock = [&] { locked.run("chmod 644 locked.txt older.txt; chmod 755 closed"); };
            if (open_again) unlock();
            undone = keep::undo_run(locked.session, locked.box.home, locked.session.turns.back().id);
            if (!open_again) unlock();
            expect(undone.message == (open_again ? "Undid the run: put back 1 file." : "Undid the run: put back 1 file. b.txt, locked.txt changed after Mason edited them, so they were left alone."),
                   std::string(open_again ? "files that were only locked need no word" : "files that are still locked are named") + where + ": " + undone.message);
            expect(locked.read("locked.txt") == "mine\n" && locked.read("older.txt") == "mine\n" && locked.read("closed/b.txt") == "mine too\n", "and nothing is written to them" + where);
        }
    }
    // Mason keeps no versions of links, so it writes no file in the place of one.
    Repository link;
    link.write("a.txt", "one\n");
    link.run("ln -s a.txt link");
    link.commit("start");
    link.ask({line("rm link; echo two > a.txt")});
    Agent::undo_latest(link.session, link.store);
    expect(link.changed() == std::vector<std::string>{"a.txt"} && link.read("a.txt") == "one\n" && link.read("link") == "<none>", "a link the run deleted does not come back as a file: " + join(link.changed(), ", "));
}

/// A project with three files in its first commit.
static void three_files(Repository& project) {
    project.write("a.txt", "one\n");
    project.write("b.txt", "bee\n");
    project.write("gone.txt", "to delete\n");
    project.commit("start");
}

static void test_undo_past_commits() {
    Repository commit, own, two, amend, reset, stash, branch, rename, first, made, names, endings, again;
    three_files(commit);
    there_and_back("a commit", commit, {"a.txt", "gone.txt", "new/n.txt"},
                   {call("read_file", {{"path", "a.txt"}}), call("edit_file", {{"path", "a.txt"}, {"old_text", "one"}, {"new_text", "two"}}), call("write_file", {{"path", "new/n.txt"}, {"content", "new\n"}}),
                    line("rm gone.txt"), line("git add -A && git commit -q -m 'by the model'")});
    three_files(own);
    own.write("b.txt", "my own edit\n");
    own.write("mine.txt", "not added yet\n");
    there_and_back("a commit that takes the user's open edits along", own, {"a.txt"}, {line("echo two > a.txt"), line("git add -A && git commit -q -m everything")});
    three_files(two);
    there_and_back("two commits", two, {"a.txt", "b.txt"}, {line("echo two > a.txt; git commit -q -a -m a"), line("echo boo > b.txt; git commit -q -a -m b")});
    three_files(amend);
    there_and_back("git commit --amend", amend, {"a.txt"}, {line("echo two > a.txt && git commit -q -a --amend -m 'start again'")});
    three_files(reset);
    reset.write("a.txt", "two\n");
    reset.write("more.txt", "more\n");
    reset.commit("second");
    reset.write("b.txt", "an open edit\n");
    there_and_back("git reset --hard", reset, {"a.txt", "b.txt", "more.txt"}, {line("git reset -q --hard HEAD~1")});
    three_files(stash);
    stash.write("a.txt", "an open edit\n");
    stash.write("untracked.txt", "new\n");
    there_and_back("git stash", stash, {"a.txt", "untracked.txt"}, {line("git stash -q -u")});
    three_files(again);
    again.write("a.txt", "an open edit\n");
    again.ask({line("git stash -q"), line("git stash pop -q")});
    expect(again.changed().empty() && again.read("a.txt") == "an open edit\n", "a file put away and taken back is no change: " + join(again.changed(), ", "));
    three_files(branch);
    branch.run("git switch -q -c other && mkdir only && echo there > only/there.txt && echo other > a.txt && rm gone.txt && ln -s a.txt link && git add -A && git commit -q -m other && git switch -q main");
    there_and_back("another branch", branch, {"a.txt", "gone.txt", "only/there.txt"}, {line("git switch -q other")});
    expect(branch.run("git branch --show-current") == "other", "another branch: Undo does not switch back");
    three_files(rename);
    there_and_back("a rename", rename, {"a.txt", "moved/a.txt"}, {line("mkdir moved && git mv a.txt moved/a.txt && git commit -q -m moved")});
    first.write("a.txt", "one\n");
    there_and_back("a first commit", first, {"b.txt"}, {call("write_file", {{"path", "b.txt"}, {"content", "bee\n"}}), line("git add -A && git commit -q -m first")});
    const std::vector<std::string> odd = {"with space.txt", "it's 'quoted'.txt", "say \"hi\".txt", "back\\slash.txt", "ünïcødé ✓.txt", "名前/ファイル.txt", "a,b;c=d.txt", "[x]{y}$z%.txt", "-dash.txt"};
    for (const std::string& name : odd) names.write(name, "one\n");
    names.commit("names");
    there_and_back("names with spaces, quotes and other alphabets", names, odd, {line("find . -name '*.txt' -exec sh -c 'echo two > \"$1\"' _ {} ';' && git add -A && git commit -q -m again")});
    endings.run("git config core.autocrlf true");
    endings.write("a.txt", "one\r\ntwo\r\n");
    endings.write("lf.txt", "one\ntwo\n");
    endings.commit("start");
    there_and_back("line endings Git converts", endings, {"a.txt", "lf.txt"}, {line("printf 'three\\r\\n' > a.txt; echo three > lf.txt; git commit -q -a -m three")});
    // A folder in the place of a file, and a file in the place of a folder.
    Repository places;
    places.write("a", "a file\n");
    places.write("b/c.txt", "in a folder\n");
    places.commit("start");
    there_and_back("a file that became a folder", places, {"a", "a/x.txt", "b", "b/c.txt"}, {line("rm -r a b && mkdir a && echo x > a/x.txt && echo b > b && git add -A && git commit -q -m swapped")});

    Repository repository(false);
    repository.write("a.txt", "one\n");
    repository.write("sub/b.txt", "bee\n");
    there_and_back("a repository made by the run", repository, {"a.txt"},
                   {line("echo two > a.txt; git init -q && git add -A && git -c user.name=Check -c user.email=check@localhost -c commit.gpgsign=false commit -q -m first")});

    // Files the user changed after the run stay theirs, across the run's commit.
    Repository later;
    three_files(later);
    later.ask({line("echo two > a.txt; echo boo > b.txt; git commit -q -a -m 'by the model'")});
    later.write("a.txt", "my later edit\n");
    std::optional<UndoResult> kept = Agent::undo_latest(later.session, later.store);
    expect(kept && kept->skipped == std::vector<std::string>{"a.txt"} && later.read("a.txt") == "my later edit\n" && later.read("b.txt") == "bee\n", "Undo past a commit leaves a file changed since alone and names it");
    later.write("b.txt", "mine now\n");
    kept = Agent::undo_latest(later.session, later.store, true);
    expect(kept && kept->skipped == std::vector<std::string>{"a.txt", "b.txt"} && later.read("a.txt") == "my later edit\n" && later.read("b.txt") == "mine now\n", "Redo past a commit never writes over the user's own edit");

    // The commit is gone: its files are left alone and named.
    Repository lost;
    lost.write("a.txt", "one\n");
    lost.commit("first");
    lost.write("a.txt", "two\n");
    lost.write("n.txt", "new\n");
    lost.commit("second");
    lost.ask({line("git reset -q --hard HEAD~1; echo three > a.txt; echo free > free.txt; git reflog expire --expire=now --expire-unreachable=now --all; git update-ref -d ORIG_HEAD; git gc -q --prune=now")});
    const auto now = lost.files();
    const keep::Outcome undone = keep::undo_run(lost.session, lost.box.home, lost.session.turns.back().id);
    expect(!undone.ok() && lost.files() == now && undone.message == "Undid the run: put back 0 files. Could not be put back: a.txt (its version can't be read from Git), free.txt (its version can't be read from Git).",
           "a version Git no longer has is not guessed: the file is left alone and named: " + undone.message + " " + differences(now, lost.files()));
}

/// "Also commit after each run" builds on the commit that is current and holds what is left.
static void test_commit_after_own_commits() {
    const auto start = [](Repository& project) {
        project.session.commit_after_run = true;
        project.write("a.txt", "one\n");
        project.write("b.txt", "bee\n");
        project.commit("start");
    };
    Repository all, rest, user, other, none, ignored, hides, merging, gone;
    start(all);
    all.ask({call("read_file", {{"path", "a.txt"}}), call("edit_file", {{"path", "a.txt"}, {"old_text", "one"}, {"new_text", "two"}}), line("echo boo > b.txt"), line("git commit -q -a -m 'by the model'")});
    expect(all.commits() == "by the model | start" && all.run("git show HEAD:a.txt") == "two" && all.run("git status --porcelain").empty() && all.said.find("ommit") == std::string::npos,
           "changes the model committed are not committed again, and nothing is said: " + all.commits() + " · " + all.said);
    start(rest);
    rest.ask({line("echo two > a.txt; git commit -q -a -m 'by the model'"), call("read_file", {{"path", "b.txt"}}), call("edit_file", {{"path", "b.txt"}, {"old_text", "bee"}, {"new_text", "boo"}}), line("echo made > made.txt")},
             [&] { rest.write("mine.txt", "mine\n"); });
    expect(rest.commits() == "The files are ready now | by the model | start" && rest.run("git show --name-only --format= HEAD") == "b.txt\nmade.txt" && rest.run("git status --porcelain") == "?? mine.txt" && rest.said == "Committed 2 files.",
           "what the model left is committed on top of its commit, without the user's file: " + rest.commits() + " · " + rest.said);
    expect(rest.run("git log -1 --format=%b") == "Changed by Mason:\n- b.txt\n- made.txt", "the message names the files that are in the commit");
    start(user);
    user.ask({line("echo two > a.txt; git commit -q -a -m 'by the model'")}, [&] { user.write("a.txt", "my own edit\n"); });
    expect(user.commits() == "by the model | start", "an edit the user makes meanwhile to a file the model committed stays out: " + user.commits());
    expect(user.run("git show HEAD:a.txt") == "two" && user.read("a.txt") == "my own edit\n", "and stays in the folder");
    start(other);
    other.run("git branch other");
    other.ask({line("echo made > made.txt; git switch -q other")});
    expect(other.commits() == "The files are ready now | start" && other.run("git log --format=%s main") == "start", "the commit goes to the branch that is current when the run ends: " + other.commits() + " · " + other.said);
    none.session.commit_after_run = true;
    none.write("mine.txt", "mine\n");
    none.ask({call("write_file", {{"path", "a b ü.txt"}, {"content", "one\n"}})});
    expect(none.commits() == "The files are ready now" && none.run("git -c core.quotepath=false ls-tree -r --name-only HEAD") == "a b ü.txt" && none.said == "Committed 1 file.", "the first commit of a new repository holds only the run's file: " + none.said);
    start(ignored);
    ignored.write(".gitignore", "secret.txt\n");
    ignored.commit("ignore");
    ignored.ask({call("write_file", {{"path", "secret.txt"}, {"content", "one\n"}})});
    expect(ignored.commits() == "ignore | start" && ignored.said.find("ommit") == std::string::npos, "a file Git ignores needs no commit and gives no error: " + ignored.said);
    start(hides);
    hides.write("dist/a.js", "one\n");
    hides.write("dist/b.js", "one\n");
    hides.ask({line("echo dist/ > .gitignore; echo two > dist/a.js; rm dist/b.js")});
    expect(hides.said == "Committed 1 file." && hides.run("git show --name-only --format= HEAD") == ".gitignore" && hides.changed().size() == 3, "what the run hides from Git stays out of the commit: " + hides.said);
    start(merging);
    merging.run("git switch -q -c other && echo other > other.txt && git add -A && git commit -q -m other && git switch -q main && echo sea > c.txt && git add -A && git commit -q -m main");
    merging.ask({line("git merge -q --no-commit other; echo made > made.txt")});
    expect(merging.commits() == "main | start" && merging.said == "Not committed: a merge or rebase is not finished yet." && fs::exists(merging.box.project / ".git/MERGE_HEAD"), "a merge in progress is not concluded: " + merging.commits() + " · " + merging.said);
    // A file the run removed, and one it made runnable.
    start(gone);
    gone.ask({line("rm a.txt; printf '#!/bin/sh\\n' > run.sh; chmod +x run.sh")});
    expect(gone.said == "Committed 2 files." && gone.run("git show --format= --summary HEAD") == "delete mode 100644 a.txt\n create mode 100755 run.sh" && gone.run("git status --porcelain").empty(), "a removed file and a runnable one: " + gone.said);
}

/// "Also commit after each run" holds every file the run changed, whichever tool did it and however the model wrote its
/// name, with the mode it has, and says so also when Git's index can't follow at once.
static void test_commit_holds_every_file() {
    const auto start = [](Repository& project) {
        project.session.commit_after_run = true;
        for (const char* name : {"a.txt", "b.txt", "src/d.txt", "src/e.txt", "src/f.txt"}) project.write(name, "one\ntwo\nthree\n");
        project.commit("start");
    };
    const auto held = [](const Repository& project) { return replace_all(project.run("git show --name-status --no-renames --format= HEAD"), "\t", " "); };
    Repository moved, spelled, runs, busy, stale;
    start(moved);
    const std::string patch = "*** Begin Patch\n*** Update File: a.txt\n*** Move to: sub/moved.txt\n@@\n-two\n+TWO\n*** Delete File: b.txt\n*** Add File: c/new.txt\n+new\n*** End Patch";
    const auto before = moved.files();
    moved.ask({call("read_file", {{"path", "a.txt"}}), call("read_file", {{"path", "b.txt"}}), call("apply_patch", {{"input", patch}})});
    expect(held(moved) == "D a.txt\nD b.txt\nA c/new.txt\nA sub/moved.txt" && moved.said == "Committed 4 files." && moved.run("git status --porcelain").empty(), "files a patch moved, deleted and added: " + held(moved) + " · " + moved.said);
    expect(moved.changed().size() == 4 && moved.session.ending->kept == 4, "the card counts the same files");
    Agent::undo_latest(moved.session, moved.store);
    expect(moved.files() == before, "and Undo puts all of them back: " + differences(before, moved.files()));

    // "./x", doubled slashes, the whole path and a linked folder all mean one file, under the name Git has.
    start(spelled);
    spelled.run("ln -s src link && git add link && git commit -q -m link");
    const std::string whole = spelled.workspace.root() + "/src/e.txt";
    spelled.ask({call("read_file", {{"path", "./a.txt"}}), call("edit_file", {{"path", "./a.txt"}, {"old_text", "one"}, {"new_text", "ONE"}}), call("read_file", {{"path", "src//d.txt"}}),
                 call("edit_file", {{"path", "src//d.txt"}, {"edits", {{{"old_text", "one"}, {"new_text", "ONE"}}, {{"old_text", "two"}, {"new_text", "TWO"}}}}}), call("write_file", {{"path", "./src/./new.txt"}, {"content", "new\n"}}),
                 call("apply_patch", {{"input", "*** Begin Patch\n*** Update File: ./b.txt\n@@\n-one\n+ONE\n*** Update File: " + whole + "\n@@\n-one\n+ONE\n*** Update File: link/f.txt\n@@\n-one\n+ONE\n*** Update File: src/f.txt\n@@\n-two\n+TWO\n*** End Patch"}}),
                 line("echo four >> a.txt")});
    expect(held(spelled) == "M a.txt\nM b.txt\nM src/d.txt\nM src/e.txt\nM src/f.txt\nA src/new.txt" && spelled.said == "Committed 6 files." && spelled.run("git status --porcelain").empty(), "files the model named in other ways: " + held(spelled) + " · " + spelled.said);
    expect(spelled.changed() == std::vector<std::string>{"a.txt", "b.txt", "src/d.txt", "src/e.txt", "src/f.txt", "src/new.txt"} && spelled.read("src/f.txt") == "ONE\nTWO\nthree\n", "each is one file in the list, and gets both sections of a patch: " + join(spelled.changed(), ", "));

    // Mason's own version of a file the user changed again is committed as runnable as the file is.
    start(runs);
    runs.write("run.sh", "#!/bin/sh\necho one\n");
    runs.run("chmod +x run.sh && git add -A && git commit -q -m script");
    runs.ask({call("read_file", {{"path", "run.sh"}}), call("edit_file", {{"path", "run.sh"}, {"old_text", "echo one"}, {"new_text", "echo two"}})}, [&] { runs.write("run.sh", "#!/bin/sh\necho mine\n"); });
    expect(runs.run("git ls-tree HEAD run.sh").substr(0, 6) == "100755" && runs.run("git show HEAD:run.sh") == "#!/bin/sh\necho two" && runs.read("run.sh") == "#!/bin/sh\necho mine\n" && runs.said == "Committed 1 file.",
           "a runnable file stays runnable: " + runs.run("git ls-tree HEAD run.sh") + " · " + runs.said);

    // Another Git program is at work when the run ends: for a moment, and for good.
    const std::vector<ModelReply> edit = {call("read_file", {{"path", "a.txt"}}), call("edit_file", {{"path", "a.txt"}, {"old_text", "one"}, {"new_text", "ONE"}})};
    // It ends 600 ms after its lock is there.
    const auto ends = [](const Repository& project) {
        return std::thread([lock = project.box.project / ".git/index.lock"] {
            for (int i = 0; i < 6000 && !fs::exists(lock); i++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
            std::this_thread::sleep_for(std::chrono::milliseconds(600));
            fs::remove(lock);
        });
    };
    start(busy);
    std::thread other = ends(busy);
    busy.ask(edit, [&] { busy.write(".git/index.lock", ""); });
    other.join();
    expect(busy.said == "Committed 1 file." && finished_note(busy.session) == busy.said && busy.commits() == "The files are ready now | start" && busy.run("git status --porcelain").empty(),
           "the commit waits for it: " + finished_note(busy.session) + " · " + busy.run("git status --porcelain"));
    start(stale);
    stale.ask(edit, [&] { stale.write(".git/index.lock", ""); });
    expect(finished_note(stale.session) == "Not committed: another Git program is working in this repository." && stale.commits() == "start" && stale.read("a.txt") == "ONE\ntwo\nthree\n",
           "and is not made when that takes too long: " + finished_note(stale.session));

    // What the user saves while it waits stays theirs. Here another program is at work, and then their own "git commit -a",
    // with a second in the editor for the message.
    Repository saves, commits;
    for (Repository* project : {&saves, &commits}) {
        start(*project);
        const fs::path lock = project->box.project / ".git/index.lock";
        std::thread user;
        project->ask({line("echo two >> a.txt; echo two > made.txt")}, [&] {
            user = std::thread([&, project] {
                if (project == &saves) {
                    project->write(".git/index.lock", "");
                    std::this_thread::sleep_for(std::chrono::milliseconds(500));
                    project->write("a.txt", "mine\n");
                    std::this_thread::sleep_for(std::chrono::milliseconds(500));
                    fs::remove(lock);
                } else {
                    project->write("a.txt", "mine\n");
                    project->run("GIT_EDITOR='sleep 1; echo mine >' git commit -q -a");
                }
            });
            for (int i = 0; i < 10000 && !fs::exists(lock); i++) std::this_thread::sleep_for(std::chrono::milliseconds(1));
        });
        user.join();
    }
    expect(finished_note(saves.session) == "Committed 2 files." && saves.run("git show HEAD:a.txt") == "one\ntwo\nthree\ntwo" && saves.read("a.txt") == "mine\n" && saves.run("git status --porcelain") == "M a.txt",
           "a file they save goes in as the run left it: " + finished_note(saves.session) + " · " + saves.run("git show HEAD:a.txt; git status --porcelain"));
    expect(finished_note(commits.session) == "Committed 1 file." && commits.commits() == "The files are ready now | mine | start" && commits.run("git show HEAD:a.txt") == "mine" && commits.run("git status --porcelain").empty(),
           "and one they commit stays as they committed it: " + finished_note(commits.session) + " · " + commits.run("git show HEAD:a.txt; git status --porcelain"));

    // It begins right after the commit was made, which a hook that the user has for all repositories sees to here. The
    // commit stands, and what is staged follows as soon as it can.
    for (const bool moment : {true, false}) {
        Repository late;
        start(late);
        const fs::path hook = late.box.base / "hooks/post-commit";
        write_file_atomic(hook, "#!/bin/sh\necho > .git/index.lock\n");
        fs::permissions(hook, fs::perms::owner_all);
        write_file_atomic(late.box.base / "own.gitconfig", "[core]\n\thooksPath = " + hook.parent_path().string() + "\n");
        const Variable own("GIT_CONFIG_GLOBAL", (late.box.base / "own.gitconfig").string());
        std::thread after = moment ? ends(late) : std::thread();
        late.ask(edit);
        if (moment) after.join();
        expect(finished_note(late.session) == "Committed 1 file." + std::string(moment ? "" : " Another Git program was busy, so Git lists them as changed until you run git reset.") &&
                   late.commits() == "The files are ready now | start" && late.run("git status --porcelain") == (moment ? "" : "MM a.txt"),
               "a commit that was made is said to be made: " + finished_note(late.session) + " · " + late.run("git status --porcelain"));
    }

    // The setting for every session holds for a helper's session too. What it did is in the run's one commit.
    Repository helped;
    start(helped);
    helped.session.commit_after_run.reset();
    keep::Defaults chosen = keep::defaults(helped.box.home);
    chosen.commit = true;
    keep::save_defaults(helped.box.home, chosen);
    helped.ask({call("delegate_task", {{"task", "Change a.txt."}, {"files", {"a.txt"}}}), call("read_file", {{"path", "a.txt"}}), call("edit_file", {{"path", "a.txt"}, {"old_text", "one"}, {"new_text", "ONE"}}), say("Changed."), line("echo made > made.txt")});
    expect(helped.said == "Committed 2 files." && finished_note(helped.session) == helped.said && helped.commits() == "The files are ready now | start" && held(helped) == "M a.txt\nA made.txt", "a run with a helper is one commit: " + helped.said + " " + helped.commits() + " " + held(helped));

    // The words stay with the session, after the ones about the project's check, which has a place of its own.
    Session told = session_from_json(json::parse(to_json(stale.session).dump()));
    expect(finished_note(told) == finished_note(stale.session), "they are saved");
    told.verification = "Project verification passed";
    told.detail = told.verification + " Couldn't commit: no \x1b[2Kname";
    expect(finished_note(told) == "Couldn't commit: no ␛[2Kname", "only what the check doesn't say: " + finished_note(told));
    told.detail = told.verification;
    expect(finished_note(told).empty(), "a run without a commit has nothing to add");
    told.detail = "Stopped. Completed edits are kept.";
    told.state = "Stopped";
    expect(finished_note(told).empty(), "nor has one that did not finish");
}

/// Sessions an earlier version saved, and lists that were cut off.
static void test_undo_of_old_records() {
    Repository project(false);
    project.write("local.db", "my data");
    project.write("made.txt", "by the run\n");
    const auto saved = [&](const std::string& path, long shift) {
        Turn turn;
        turn.id = new_id();
        turn.request = "An old request";
        const std::time_t at = std::time(nullptr) + shift;
        std::tm parts{};
        gmtime_r(&at, &parts);
        char text[32];
        std::strftime(text, sizeof text, "%Y-%m-%dT%H:%M:%SZ", &parts);
        turn.started = text;
        FileChange change{path, std::nullopt, project.read(path)};
        change.by_command = true;
        turn.changes.push_back(change);
        project.session.turns = {turn};
    };
    // This request began before the file was made, and that one after.
    saved("made.txt", -3600);
    expect(Agent::undo_latest(project.session, project.store)->restored == std::vector<std::string>{"made.txt"} && project.read("made.txt") == "<none>", "a session of an earlier version: a file made during the request is deleted");
    saved("local.db", 3600);
    const keep::Outcome undone = keep::undo_run(project.session, project.box.home, project.session.turns.back().id);
    expect(project.read("local.db") == "my data" && undone.message == "Undid the run: put back 0 files. Could not be put back: local.db (it was there before the run).", "one that is older than the request is not, and is named: " + undone.message);
    saved("local.db", 3600);
    design::record(project.session, "local.db", "my data", "my new data", false, "Changed text");
    project.write("local.db", "my new data");
    Agent::undo_latest(project.session, project.store);
    expect(keep::undo_file(project.session, project.box.home, "local.db").ok() && project.read("local.db") == "my data", "nor after a change in the Design tab that goes back once the run is undone: " + project.read("local.db"));
    saved("local.db", 3600);
    expect(!keep::undo_file(project.session, project.box.home, "local.db").ok() && keep::undo_all(project.session, project.box.home).done.empty() && project.read("local.db") == "my data", "nor by undoing the file itself, or all of them");

    // A list that was cut off at the file limit does not know what else was there.
    for (const bool git : {false, true}) {
        const std::string name = git ? "past the file limit in a repository" : "past the file limit";
        Repository many(git);
        if (git) {
            many.write("start.txt", "start\n");
            many.commit("start");
        }
        fs::create_directories(many.box.project / "n");
        for (size_t i = 0; i < snapshot::kMaxFiles; i++) std::ofstream(many.box.project / "n" / std::to_string(10000 + i)) << i;
        many.write("z-old.txt", "was there\n");
        const auto before = many.files();
        many.ask({line("rm n/10001 n/10002; echo new > z-new.txt")});
        expect(many.changed() == std::vector<std::string>{"n/10001", "n/10002", "z-new.txt"}, name + ": only a file made after the snapshot began counts as created: " + join(many.changed(), ", "));
        Agent::undo_latest(many.session, many.store);
        expect(many.files() == before, name + ": Undo keeps what was there: " + differences(before, many.files()));
    }
}

/// Redo goes forward the way the files came back, whichever way they did and whichever version undid them.
static void test_redo_order() {
    const auto go = [](Repository& p, bool redo, const std::vector<std::string>& texts, const std::string& how) {
        for (const std::string& text : texts) {
            const std::optional<UndoResult> said = Agent::undo_latest(p.session, p.store, redo);
            expect(said && said->skipped.empty() && said->kept.empty() && p.read("a.txt") == text + "\n",
                   how + ": " + (redo ? "Redo" : "Undo") + " brings \"" + text + "\", not \"" + trim(p.read("a.txt")) + "\"" + (said ? "" : ": nothing happened"));
            // As the next start of Mason finds it.
            p.session = session_from_json(json::parse(to_json(p.session).dump()));
        }
    };
    const auto numbers = [](const Repository& p) {
        const json whole = to_json(p.session);
        std::string text;
        for (const json& turn : whole["turns"]) text += (text.empty() ? "" : " ") + (turn.contains("undoNumber") ? turn["undoNumber"].dump() : std::string("-"));
        return text;
    };
    // Three requests on one file, with one between them that changes nothing.
    Repository p(false);
    p.write("a.txt", "zero\n");
    for (const char* text : {"one", "two", "", "three"}) p.ask({line(*text ? std::string("echo ") + text + " > a.txt" : "true")});
    go(p, false, {"two", "one", "zero"}, "three requests undone");
    expect(numbers(p) == "3 2 - 1", "each undo has its number: " + numbers(p));
    const Session shared = sanitized::copy(p.session), other = transfer::import_session(transfer::export_session(p.session, false), p.store, p.workspace.root());
    expect(shared.turns[0].undone && to_json(shared)["turns"][0].value("undoNumber", 0) == 3 && !other.turns[0].undone && !to_json(other)["turns"][0].contains("undoNumber"),
           "a sanitized copy says what was undone in which order, and an imported session starts anew");
    go(p, true, {"one", "two", "three"}, "three requests undone and made again");
    expect(numbers(p) == "- - - -" && !Agent::undo_latest(p.session, p.store, true), "then nothing is left to redo: " + numbers(p));
    // Halfway back and forward again.
    go(p, false, {"two", "one"}, "two requests undone");
    go(p, true, {"two"}, "one of them made again");
    go(p, false, {"one", "zero"}, "and all undone");
    go(p, true, {"one", "two", "three"}, "after going back and forth");

    const keep::Outcome rewound = keep::rewind(p.session, p.box.home, 0, keep::Rewind::Files);
    expect(rewound.ok() && p.read("a.txt") == "zero\n", "Rewind puts the first text back: " + rewound.message);
    go(p, true, {"one", "two", "three"}, "after Rewind");

    // An older version undid them, so nothing says in which order.
    go(p, false, {"two", "one", "zero"}, "three requests undone");
    json saved = to_json(p.session);
    for (json& turn : saved["turns"]) turn.erase("undoNumber");
    p.session = session_from_json(saved);
    go(p, true, {"one", "two", "three"}, "undone by an older version");

    // A request made after an undo is the one Redo brings back once it is undone. The one before it no longer fits.
    Repository q(false);
    q.write("a.txt", "zero\n");
    q.ask({line("echo one > a.txt")});
    go(q, false, {"zero"}, "one request undone");
    q.ask({line("echo new > a.txt")});
    go(q, false, {"zero"}, "a new request undone");
    go(q, true, {"new"}, "a new request after an undo");
    const std::optional<UndoResult> last = Agent::undo_latest(q.session, q.store, true);
    expect(last && last->restored.empty() && last->skipped == std::vector<std::string>{"a.txt"} && q.read("a.txt") == "new\n", "the earlier one leaves the newer text alone");

    // Which of several comes first. u2: undone, with that number; u: undone by an older version; -: not undone; .: changed no files.
    for (const auto& [marks, first] : std::vector<std::pair<std::string, std::string>>{
             {"u1 u3 u2", "2"}, {"u2 u2 u1", "1"}, {"u u1 u", "2"}, {"u - u . u", "3"}, {"- u u", "2"}, {"u u -", "1"}, {". u", "2"}, {"- .", ""}}) {
        Repository r(false);
        const std::vector<std::string> each = split(marks, ' ');
        for (size_t i = 0; i < each.size(); i++) {
            Turn turn;
            if (each[i] != ".") turn.changes.push_back(FileChange{std::to_string(i + 1), std::nullopt, "text\n"});
            turn.undone = each[i][0] == 'u';
            r.session.turns.push_back(std::move(turn));
        }
        saved = to_json(r.session);
        for (size_t i = 0; i < each.size(); i++) {
            if (each[i].size() > 1) saved["turns"][i]["undoNumber"] = std::stoi(each[i].substr(1));
        }
        r.session = session_from_json(saved);
        Agent::undo_latest(r.session, r.store, true);
        std::string made;
        for (const auto& [path, text] : r.files()) made += path;
        expect(made == first, "of \"" + marks + "\" Redo takes number " + first + ", not " + made);
    }
}

/// What the user writes between two requests, or while one runs, is never undone with Mason's own changes.
static void test_work_between_requests() {
    std::string text;
    for (int i = 1; i <= 20; i++) text += "line " + std::to_string(i) + "\n";
    const auto change = [](Repository& p, const std::string& from, const std::string& to) {
        p.ask({call("read_file", {{"path", "a.txt"}}), call("edit_file", {{"path", "a.txt"}, {"old_text", from + "\n"}, {"new_text", to + "\n"}})});
    };
    const std::string first = replace_all(text, "line 1\n", "ONE\n"), mine = replace_all(first, "line 10\n", "my own line\n"), last = replace_all(mine, "line 20\n", "TWENTY\n");
    // Mason changes the first line, the user the tenth, Mason the last one.
    const auto begin = [&](Repository& p) {
        p.write("a.txt", text);
        p.write("b.txt", "bee\n");
        change(p, "line 1", "ONE");
        p.write("a.txt", mine);
        change(p, "line 20", "TWENTY");
        expect(p.read("a.txt") == last, "the three changes are made");
        p.session = session_from_json(json::parse(to_json(p.session).dump()));
    };
    for (const bool git : {false, true}) {
        const std::string name = git ? "in a repository" : "without Git";
        Repository file(git), part(git), run(git), back(git);
        begin(file);
        const std::vector<keep::File> listed = keep::files(file.session, file.box.home);
        expect(listed.size() == 1 && listed[0].before == mine && listed[0].after == last && listed[0].added == 1 && listed[0].removed == 1 && !listed[0].created && keep::hunks(listed[0].before, *listed[0].after).size() == 1,
               name + ": the list shows the change from the user's own version on");
        keep::Outcome said = keep::undo_file(file.session, file.box.home, "a.txt");
        expect(said.ok() && file.read("a.txt") == mine, name + ": Undo file goes back to that version: " + said.message + " " + file.read("a.txt"));
        begin(part);
        said = keep::undo_part(part.session, part.box.home, "a.txt", 0);
        expect(part.read("a.txt") == mine, name + ": so does undoing its one part: " + said.message);
        begin(run);
        expect(Agent::undo_latest(run.session, run.store)->skipped.empty() && run.read("a.txt") == mine, name + ": and Undo of the run");
        begin(back);
        back.write("b.txt", "my own bee\n");
        back.write("mine.txt", "a new file\n");
        const std::optional<keep::RewindPlan> plan = keep::rewind_plan(back.session, back.box.home, 0);
        expect(plan && plan->files.size() == 1 && plan->files[0].added == 1 && plan->files[0].removed == 1 && !plan->files[0].created, name + ": the question before a rewind counts no line of the user's");
        said = keep::rewind(back.session, back.box.home, 0, keep::Rewind::Files);
        expect(back.read("a.txt") == mine && back.read("b.txt") == "my own bee\n" && back.read("mine.txt") == "a new file\n" && said.conflicts == std::vector<std::string>{"a.txt"} &&
                   said.message.find("a.txt changed after Mason edited it, so it was left alone.") != std::string::npos,
               name + ": Rewind to before the first request keeps the user's work and names the file: " + said.message);
    }

    // The question before a rewind names files as they are called, also those that begin with a dot.
    Repository dots(false);
    dots.ask({call("write_file", {{"path", ".gitignore"}, {"content", "out/\n"}}), call("write_file", {{"path", "docs/.order"}, {"content", "a\n"}})});
    std::string names;
    for (const keep::RewindFile& file : keep::rewind_plan(dots.session, dots.box.home, 0).value_or(keep::RewindPlan{}).files) names += file.path + " ";
    expect(names == ".gitignore docs/.order ", "names that begin with a dot: " + names);

    // A rewind and a fork over two requests: what the user did between them stays, the rest goes back.
    for (const bool fork : {false, true}) {
        const std::string name = fork ? "a fork with the files" : "a rewind";
        Repository p;
        p.write("a.txt", "one\n");
        p.write("b.txt", "bee\n");
        p.write("gone.txt", "gone\n");
        p.commit("start");
        p.ask({call("write_file", {{"path", "new.txt"}, {"content", "new\n"}}), line("echo two > a.txt; echo changed > b.txt; rm gone.txt")});
        p.write("b.txt", "my bee\n");
        p.write("mine.txt", "a new file\n");
        p.write("gone.txt", "mine again\n");
        p.ask({line("echo three > a.txt; echo more >> new.txt")});
        std::vector<std::string> named;
        std::string words;
        if (fork) {
            const SessionFork made = transfer::fork(p.session, p.store, 0, true);
            named = made.skipped;
            words = made.session.detail;
            expect(words.find(" Files put back: 2; changed since and left alone: ") != std::string::npos && p.session.turns[0].undone && p.session.turns[1].undone, "each file counts once, and the session it came from can redo them: " + words);
        } else {
            const keep::Outcome said = keep::rewind(p.session, p.box.home, 0, keep::Rewind::Files);
            named = said.conflicts;
            words = said.message;
        }
        std::sort(named.begin(), named.end());
        const std::map<std::string, std::string> wanted = {{"a.txt", "one\n"}, {"b.txt", "my bee\n"}, {"gone.txt", "mine again\n"}, {"mine.txt", "a new file\n"}};
        expect(p.files() == wanted, name + ": " + differences(wanted, p.files()));
        expect(named == std::vector<std::string>{"b.txt", "gone.txt"} && words.find("b.txt") != std::string::npos && words.find("gone.txt") != std::string::npos, name + ": what stays is named: " + words);
    }

    // A file the first request made: the user's version of it stays. One the user deleted: the next request made it anew.
    Repository made(false);
    made.ask({call("write_file", {{"path", "n.txt"}, {"content", "one\n"}}), call("write_file", {{"path", "d.txt"}, {"content", "one\n"}}), call("write_file", {{"path", "s.txt"}, {"content", "one\n"}})});
    made.write("n.txt", "one\nmine\n");
    fs::remove(made.box.project / "d.txt");
    made.ask({line("echo two >> n.txt; echo two > d.txt; echo two > s.txt")});
    expect(keep::undo_file(made.session, made.box.home, "n.txt").message == "Put back n.txt." && made.read("n.txt") == "one\nmine\n", "a file Mason made and the user went on with is not deleted: " + made.read("n.txt"));
    expect(keep::undo_file(made.session, made.box.home, "d.txt").message == "Removed d.txt." && made.read("d.txt") == "<none>", "one the user had deleted goes again");
    expect(keep::undo_file(made.session, made.box.home, "s.txt").message == "Removed s.txt." && made.read("s.txt") == "<none>", "and one nobody else touched goes back past both requests");

    // The same for a file Mason keeps as bytes: its versions are known by their names in the store.
    Repository bytes(false);
    bytes.write("b.bin", std::string("a\0b", 3));
    bytes.ask({line("printf 'one\\000\\377' > b.bin")});
    bytes.ask({line("printf 'two\\000\\377' > b.bin")});
    expect(keep::undo_file(bytes.session, bytes.box.home, "b.bin").ok() && bytes.read("b.bin") == std::string("a\0b", 3), "a binary file nobody else touched goes back to the start");

    // While a request runs, between two of its steps.
    for (const bool command : {false, true}) {
        const std::string name = command ? "the next step is a command" : "the next step is an edit";
        Repository p(false);
        p.write("a.txt", text);
        const auto edit = [](const std::string& from, const std::string& to) { return call("edit_file", {{"path", "a.txt"}, {"old_text", from + "\n"}, {"new_text", to + "\n"}}); };
        std::vector<ModelReply> steps = {call("read_file", {{"path", "a.txt"}}), edit("line 1", "ONE"), call("read_file", {{"path", "a.txt"}})};
        steps.push_back(command ? line("sed -i 's/^line 20$/TWENTY/' a.txt") : edit("line 20", "TWENTY"));
        steps.push_back(line("echo done > other.txt"));
        p.ask(steps, [&] { p.write("a.txt", mine); }, 3);
        expect(p.read("a.txt") == last, name + ": the changes are made: " + p.read("a.txt"));
        p.session = session_from_json(json::parse(to_json(p.session).dump()));
        const std::vector<keep::File> listed = keep::files(p.session, p.box.home);
        expect(listed.size() == 2 && listed[0].before == mine && listed[0].added == 1, name + ": the list shows the change from the user's version on");
        expect(keep::undo_file(p.session, p.box.home, "a.txt").ok() && p.read("a.txt") == mine, name + ": and Undo file goes back to it: " + p.read("a.txt"));
    }
}

/// A file the user saves while a request runs: the request's change of it begins at that version, so nothing takes it
/// back past that, each says so, and Redo brings again what the run left.
static void test_undo_of_what_you_saved_during_a_run() {
    const std::string start = "one\ntwo\nthree\nfour\n", mine = "mine\nTWO\nthree\nfour\n", last = "mine\nTWO\nthree\nFOUR\n";
    const auto read = [](const std::string& path) { return call("read_file", {{"path", path}}); };
    const auto edit = [](const std::string& path, const std::string& from, const std::string& to) { return call("edit_file", {{"path", path}, {"old_text", from}, {"new_text", to}}); };
    const auto patched = [](const std::string& from, const std::string& to) { return call("apply_patch", {{"input", "*** Begin Patch\n*** Update File: a.txt\n-" + from + "\n+" + to + "\n*** End Patch"}}); };
    const auto write = [](const std::string& text) { return call("write_file", {{"path", "a.txt"}, {"content", text}}); };
    struct Way {
        std::string name;
        ModelReply first, second;
        std::string left, end;  ///< What the first step leaves, and the run.
        int added = 1, removed = 1;
    };
    const std::vector<Way> ways = {
        {"edit_file", edit("a.txt", "two", "TWO"), edit("a.txt", "four", "FOUR"), "one\nTWO\nthree\nfour\n", last},
        {"write_file", write("one\nTWO\nthree\nfour\n"), write(last), "one\nTWO\nthree\nfour\n", last},
        {"apply_patch", patched("two", "TWO"), patched("four", "FOUR"), "one\nTWO\nthree\nfour\n", last},
        {"a command", line("echo five >> a.txt"), line("echo six >> a.txt"), start + "five\n", mine + "six\n", 1, 0},
        {"a command that deletes it", line("echo five >> a.txt"), line("rm a.txt"), start + "five\n", "<none>", 0, 4},
    };
    const std::string words = "a.txt went back to the version you saved during the run.";
    for (const bool git : {false, true}) {
        for (const Way& way : ways) {
            const std::string name = way.name + (git ? ", in a repository" : ", without Git");
            const auto begin = [&](Repository& p) {
                p.write("a.txt", start);
                if (git) p.commit("start");
                p.ask({read("a.txt"), way.first, read("a.txt"), way.second}, [&] {
                    expect(p.read("a.txt") == way.left, name + ": the first step is made: " + p.read("a.txt"));
                    p.write("a.txt", mine);
                }, 3);
                expect(p.read("a.txt") == way.end, name + ": and the second one: " + p.read("a.txt"));
                p.session = session_from_json(json::parse(to_json(p.session).dump()));
            };
            const auto is_mine = [&](const Repository& p, const std::string& what, const std::string& said) {
                expect(p.read("a.txt") == mine, name + ": " + what + " goes back to your version: " + p.read("a.txt"));
                expect(said.find(words) != std::string::npos, name + ": " + what + " says so: " + said);
            };
            Repository run(git), card(git), all(git), back(git);
            begin(run);
            for (int time = 0; time < 2; time++) {
                const std::optional<UndoResult> undone = Agent::undo_latest(run.session, run.store);
                is_mine(run, "Undo", undone ? undone->saved : "");
                expect(undone && undone->restored == std::vector<std::string>{"a.txt"} && undone->skipped.empty() && undone->kept.empty(), name + ": and takes nothing for a change made since");
                const std::optional<UndoResult> again = Agent::undo_latest(run.session, run.store, true);
                expect(again && again->restored.size() == 1 && again->skipped.empty() && again->saved.empty() && run.read("a.txt") == way.end, name + ": Redo brings what the run left: " + run.read("a.txt"));
            }
            begin(card);
            const std::vector<keep::File> listed = keep::files_of(card.session, card.box.home, card.session.turns[0].id);
            expect(listed.size() == 1 && listed[0].before == mine && listed[0].added == way.added && listed[0].removed == way.removed, name + ": the card counts what goes back");
            is_mine(card, "Undo run", keep::undo_run(card.session, card.box.home, card.session.turns[0].id).message);
            begin(all);
            is_mine(all, "Undo all", keep::undo_all(all.session, all.box.home).message);
            begin(back);
            const std::optional<keep::RewindPlan> plan = keep::rewind_plan(back.session, back.box.home, 0);
            expect(plan && plan->files.size() == 1 && plan->files[0].added == way.added && plan->files[0].removed == way.removed, name + ": so does the question before a rewind");
            const keep::Outcome rewound = keep::rewind(back.session, back.box.home, 0, keep::Rewind::Both);
            is_mine(back, "Rewind", rewound.message);
            expect(rewound.done == std::vector<std::string>{"a.txt"} && rewound.ok(), name + ": and Rewind leaves nothing alone");
        }
    }

    // Several files, one the user deleted meanwhile and the run made again, and one nobody else touched.
    Repository p(false);
    const std::vector<std::string> names = {"a.txt", "b.txt", "c.txt", "d.txt", "gone.txt", "mason.txt"};
    for (const std::string& name : names) p.write(name, start);
    const auto append = [&](const std::string& text) { return line("for f in " + join(names, " ") + "; do echo " + text + " >> $f; done"); };
    p.ask({append("five"), append("six")}, [&] {
        for (const std::string& name : names) {
            if (name == "gone.txt") fs::remove(p.box.project / name);
            else if (name != "mason.txt") p.write(name, mine);
        }
    }, 2);
    const std::string said = keep::undo_run(p.session, p.box.home, p.session.turns[0].id).message;
    expect(said == "Undid the run: put back 6 files. a.txt, b.txt, c.txt and 1 more went back to the versions you saved during the run.", "several files are named: " + said);
    expect(p.files() == std::map<std::string, std::string>{{"a.txt", mine}, {"b.txt", mine}, {"c.txt", mine}, {"d.txt", mine}, {"mason.txt", start}}, "each is as you had it");

    // The last version you saved counts, whatever the run did before it, also when the file is no text.
    const auto back_to = [&](const std::string& what, const std::string& path, const std::string& before, const std::vector<ModelReply>& steps, const std::map<size_t, std::string>& saves, const std::string& wanted) {
        Repository one(false);
        one.write(path, before);
        std::map<size_t, std::function<void()>> meanwhile;
        for (const auto& [number, text] : saves) meanwhile[number] = [&one, path, text] { one.write(path, text); };
        one.ask_while(steps, meanwhile);
        const std::string said = keep::undo_all(one.session, one.box.home).message;
        expect(one.read(path) == wanted && said == "Put back 1 file. " + path + " went back to the version you saved during the run.", what + ": " + one.read(path) + said);
    };
    back_to("saved twice", "a.txt", start, {line("echo 1 >> a.txt"), line("echo 2 >> a.txt"), line("echo 3 >> a.txt")}, {{2, "first\n"}, {3, "second\n"}}, "second\n");
    back_to("made again after rm", "a.txt", start, {line("rm a.txt"), line("echo more >> a.txt")}, {{2, mine}}, mine);
    back_to("made again after a patch", "a.txt", start, {call("apply_patch", {{"input", "*** Begin Patch\n*** Delete File: a.txt\n*** End Patch"}}), line("echo more >> a.txt")}, {{2, mine}}, mine);
    back_to("no text", "a.bin", std::string("\xff\0", 2), {line("printf '\\377\\001' > a.bin"), line("printf '\\377\\002' > a.bin")}, {{2, "\xff\x03"}}, "\xff\x03");
    const ModelReply helper = call("delegate_task", {{"task", "Change it."}, {"files", {"a.txt"}}}), done = say("Done.");
    back_to("saved before a helper's first step", "a.txt", start, {read("a.txt"), edit("a.txt", "one", "ONE"), helper, read("a.txt"), edit("a.txt", "four", "FOUR"), done}, {{3, mine}}, mine);
    back_to("saved between two steps of a helper", "a.txt", start, {helper, read("a.txt"), edit("a.txt", "one", "ONE"), read("a.txt"), edit("a.txt", "four", "FOUR"), done}, {{4, mine}}, mine);

    // Mason's own steps are never taken for yours, whichever way they change a file.
    Repository own(false);
    std::string lengthy;
    while (lengthy.size() <= Workspace::kMaxFileBytes) lengthy += "a long line of text\n";
    own.write("a.txt", start);
    own.write("long.txt", lengthy);
    own.write("a.bin", std::string("\xff\0", 2));
    const ModelReply twice = line("printf '\\377\\001' >> a.bin; echo more >> long.txt; echo more >> new.txt");
    own.ask({read("a.txt"), edit("a.txt", "one", "ONE"), line("echo five >> a.txt; printf '\\r\\n' >> a.txt"), edit("a.txt", "two", "TWO"), patched("five", "FIVE"), helper, read("a.txt"), edit("a.txt", "FIVE", "5"), done,
             line("echo six >> a.txt"), line("rm a.txt"), write("again\n"), line("echo more >> a.txt"), twice, twice, line("rm new.txt; echo new > new.txt"), line("mv new.txt moved.txt"), line("echo more >> moved.txt")});
    expect(own.changed() == std::vector<std::string>{"a.bin", "a.txt", "long.txt", "moved.txt"} &&
               std::none_of(own.session.turns[0].changes.begin(), own.session.turns[0].changes.end(), [](const FileChange& change) { return change.since.has_value(); }),
           "nothing Mason did is yours: " + join(own.changed(), ", "));
    const std::string all_of_it = keep::undo_all(own.session, own.box.home).message;
    expect(all_of_it == "Put back 4 files." && own.read("a.txt") == start && own.read("a.bin") == std::string("\xff\0", 2) && own.read("long.txt") == lengthy && own.read("new.txt") == "<none>" && own.read("moved.txt") == "<none>",
           "and all of it goes back: " + all_of_it);

    // Two requests: the one before finds your version, leaves the file and names it.
    for (const bool fork : {false, true}) {
        Repository two(false);
        two.write("a.txt", start);
        two.write("b.txt", start);
        two.ask({read("a.txt"), edit("a.txt", "two", "TWO"), read("b.txt"), edit("b.txt", "two", "TWO")});
        two.ask({read("a.txt"), edit("a.txt", "one", "ONE"), read("a.txt"), edit("a.txt", "four", "FOUR"), read("b.txt"), edit("b.txt", "four", "FOUR"), read("b.txt"), edit("b.txt", "three", "THREE")}, [&] { two.write("a.txt", mine); }, 3);
        const std::optional<keep::RewindPlan> plan = keep::rewind_plan(two.session, two.box.home, 0);
        expect(plan && plan->files.size() == 2 && plan->files[0].path == "a.txt" && plan->files[0].added == 1 && plan->files[0].removed == 1 && plan->files[1].added == 3, "the question counts the lines that go back");
        std::string words, left;
        if (fork) {
            const SessionFork made = transfer::fork(two.session, two.store, 0, true);
            words = made.session.detail;
            left = join(made.skipped, ", ");
        } else {
            const keep::Outcome outcome = keep::rewind(two.session, two.box.home, 0, keep::Rewind::Files);
            words = outcome.message;
            left = join(outcome.conflicts, ", ");
        }
        expect(two.read("a.txt") == mine && two.read("b.txt") == start && left == "a.txt", std::string(fork ? "a fork" : "a rewind") + " over two requests keeps your version: " + two.read("a.txt") + two.read("b.txt") + left);
        expect(words.ends_with(fork ? " Files put back: 2; changed since and left alone: a.txt. a.txt went back to the version you saved during the run."
                                    : "Put back 2 files. a.txt went back to the version you saved during the run. a.txt changed after Mason edited it, so it was left alone."),
               "both are said: " + words);
        for (int time = 0; time < 2; time++) Agent::undo_latest(two.session, two.store, true);
        expect(two.read("a.txt") == last && two.read("b.txt") == "one\nTWO\nTHREE\nFOUR\n", "and Redo ends where the second request did: " + two.read("a.txt") + two.read("b.txt"));
    }

    // The words for one, two and three files.
    expect(put_back::saved_words({"src/a.txt"}) == words && put_back::saved_words({"src/a.txt", "b.txt"}) == "a.txt and b.txt went back to the versions you saved during the run." &&
               put_back::saved_words({"a.txt", "b.txt", "c.txt"}) == "a.txt, b.txt and c.txt went back to the versions you saved during the run." && put_back::saved_words({}).empty(),
           "the words");
}

/// A change in the Design tab is the user's own, made through Mason: it can be undone, and what Mason does next begins
/// after it.
static void test_undo_and_the_design_tab() {
    const std::string page = "design/page.html", start = "<h1>Hello</h1>\n<p>text</p>\n", mine = "<h1>Hello there</h1>\n<p>text</p>\n";
    Repository p(false);
    const auto in_tab = [&](const std::string& from, const std::string& to) {
        expect(design::edit_text(p.workspace, p.session, page, from, to).written, "the text is changed in the tab: " + to);
        p.session = session_from_json(json::parse(to_json(p.session).dump()));
    };
    const auto goes_to = [&](const std::string& version, const std::string& what) {
        const std::vector<keep::File> listed = keep::files(p.session, p.box.home);
        expect(listed.size() == 1 && listed[0].before == version && !listed[0].created, what + ": the list shows the change from that version on");
        const keep::Outcome said = keep::undo_file(p.session, p.box.home, page);
        expect(said.ok() && p.read(page) == version, what + ": " + said.message + " " + p.read(page));
    };
    p.write(page, start);
    p.ask({call("read_file", {{"path", page}})});
    in_tab("Hello", "Hello there");
    // Mason asks the model to look at the page it changed, so there is one more answer.
    p.ask({call("read_file", {{"path", page}}), call("edit_file", {{"path", page}, {"old_text", "text"}, {"new_text", "text by Mason"}}), say("The page is ready.")});
    goes_to(mine, "an edit of Mason's after it goes back to the user's version");
    in_tab("text", "more text");
    in_tab("Hello there", "Hi there");
    goes_to(mine, "two changes in the tab go back together");
    in_tab("text", "more text");
    const std::string outside = p.read(page) + "<footer>mine</footer>\n";
    p.write(page, outside);
    in_tab("Hello there", "Hi there");
    goes_to(outside, "one after an edit outside Mason goes back to that edit");
    in_tab("Hello there", "Hi there");
    const std::string hi = p.read(page);
    p.ask({line("sed -i 's/mine/by a command/' " + page)});
    in_tab("by a command", "by a command and me");
    goes_to(hi, "a command of Mason's begins after it too, and what the user does then goes with it");

    // Undoing the run, or a rewind, leaves the page as the user made it. It is named, and the rest goes back.
    for (const bool made : {false, true}) {
        for (const bool typing : {false, true}) {
            for (const std::string way : {"Undo", "Undo run", "a rewind", "a run that only answered, and Undo"}) {
                const std::string what = way + (made ? ", a page the run made" : ", a page that was there") + (typing ? ", typed in before" : "");
                Repository q(false);
                q.write("b.txt", "bee\n");
                if (!made) q.write(page, start);
                q.ask({line("mkdir -p design; echo '<h1>Hello</h1>' > " + page + "; echo boo > b.txt")});
                if (starts_with(way, "a run")) q.ask({});
                if (typing) q.write(page, q.read(page) + "<p>mine</p>\n");
                const std::string before = q.read(page);
                design::edit_text(q.workspace, q.session, page, "Hello", "Welcome");
                q.session = session_from_json(json::parse(to_json(q.session).dump()));
                const std::string mine = q.read(page);
                const auto listed = [&] {
                    std::string found;
                    for (const keep::File& file : keep::files(q.session, q.box.home)) found += file.path == page ? file.before.value_or("<none>") + " → " + file.after.value_or("<none>") : "";
                    return found;
                };
                // As before the run, or as they had typed in it: that is what the Changes list says, and where Undo file goes.
                const std::string first = typing ? before : made ? "<none>" : start;
                const std::optional<keep::RewindPlan> plan = keep::rewind_plan(q.session, q.box.home, 0);
                expect(plan && plan->files.size() == 1 && plan->files[0].path == "b.txt", what + ": a rewind says what it puts back");
                std::vector<std::string> left;
                std::string words;
                if (way == "a rewind") {
                    const keep::Outcome said = keep::rewind(q.session, q.box.home, 0, keep::Rewind::Files);
                    left = said.conflicts;
                    words = said.message;
                } else if (way == "Undo run") {
                    const keep::Outcome said = keep::undo_run(q.session, q.box.home, q.session.turns.back().id);
                    left = said.conflicts;
                    words = said.message;
                } else if (const std::optional<UndoResult> said = Agent::undo_latest(q.session, q.store)) {
                    left = said->skipped;
                }
                expect(mine == replace_all(before, "Hello", "Welcome") && q.read(page) == mine && q.read("b.txt") == "bee\n" && left == std::vector<std::string>{page},
                       what + ": the page stays: " + q.read(page) + q.read("b.txt") + join(left, ", ") + words);
                expect(words.empty() || words == (way == "a rewind" ? "Put back 1 file." : "Undid the run: put back 1 file.") + std::string(" page.html changed after Mason edited it, so it was left alone."), what + ": " + words);
                for (const bool redo : {true, false}) {
                    const std::optional<UndoResult> again = Agent::undo_latest(q.session, q.store, redo);
                    expect(again && again->skipped == std::vector<std::string>{page} && q.read(page) == mine && q.read("b.txt") == (redo ? "boo\n" : "bee\n"), what + (redo ? ", and Redo" : ", and Undo again") + ": the page stays: " + q.read(page) + q.read("b.txt"));
                    expect(listed() == first + " → " + mine, what + ": the Changes list has all of it: " + listed());
                }
                const keep::Outcome back = keep::undo_file(q.session, q.box.home, page);
                expect(back.ok() && q.read(page) == first, what + ": Undo file leaves nothing of the run in it: " + back.message + " " + q.read(page));
            }
        }
    }

    // Nothing of the user's is left in a page they put back as the run had it, so it goes with the run again.
    for (const std::string way : {"Undo file", "a second change", "a second change, typed in before"}) {
        Repository q(false);
        q.write(page, start);
        q.ask({line("echo '<h1>Hello</h1>' > " + page)});
        const std::string drawn = q.read(page), there = way == "a second change, typed in before" ? "Hey" : "Hello";
        q.write(page, replace_all(drawn, "Hello", there));
        design::edit_text(q.workspace, q.session, page, there, "Welcome");
        if (way == "Undo file") expect(keep::undo_file(q.session, q.box.home, page).ok() && q.read(page) == start, way + ": " + q.read(page));
        else design::edit_text(q.workspace, q.session, page, "Welcome", "Hello");
        for (const bool redo : {false, true}) {
            const std::optional<UndoResult> said = Agent::undo_latest(q.session, q.store, redo);
            expect(said && said->skipped.empty() && q.read(page) == (redo ? drawn : start), way + (redo ? ", Undo run and Redo: " : ", then Undo run: ") + q.read(page));
        }
        const std::vector<keep::File> now = keep::files(q.session, q.box.home);
        expect(now.size() == 1 && now[0].before == start && now[0].after == drawn, way + ": the Changes list has what the run did");
    }
}

/// A script that comes back can be run again, whatever took it away and whatever brings it.
static void test_undo_and_scripts() {
    const auto scripts = [](Repository& p) {
        for (const std::string name : {"gone.sh", "old/moved.sh", "plain.txt"}) p.write(name, "echo " + name + "\n");
        p.run("chmod 755 gone.sh old/moved.sh");
    };
    const std::vector<std::string> all = {"gone.sh", "made.sh", "moved.sh", "old/moved.sh", "plain.txt"};
    const ModelReply by_command = line("rm gone.sh plain.txt && mv old/moved.sh moved.sh && echo new > made.sh && chmod +x made.sh");
    Repository folder(false), tracked, untracked, committed, patched(false), later(false);
    scripts(folder);
    there_and_back("scripts in a folder", folder, all, {by_command});
    scripts(tracked);
    tracked.commit("start");
    there_and_back("scripts in a repository", tracked, all, {by_command});
    untracked.run("git commit -q --allow-empty -m start");
    scripts(untracked);
    there_and_back("scripts Git does not have", untracked, all, {by_command});
    scripts(committed);
    committed.commit("start");
    there_and_back("scripts in a commit of the run", committed, {"gone.sh", "moved.sh", "old/moved.sh"}, {line("git rm -q gone.sh && git mv old/moved.sh moved.sh && git commit -q -m moved")});
    scripts(patched);
    there_and_back("scripts in a patch", patched, {"gone.sh", "moved.sh", "old/moved.sh", "plain.txt"},
                   {call("apply_patch", {{"input", "*** Begin Patch\n*** Delete File: gone.sh\n*** Delete File: plain.txt\n*** Update File: old/moved.sh\n*** Move to: moved.sh\n@@\n-echo old/moved.sh\n+echo moved\n*** End Patch"}})});
    for (const bool redo : {false, true}) Agent::undo_latest(patched.session, patched.store, redo);
    expect(patched.files() == std::map<std::string, std::string>{{"moved.sh", "#x echo moved\n"}}, "a script a patch moves stays one");
    there_and_back("a script made runnable after it was written", later, {"new.sh"}, {call("write_file", {{"path", "new.sh"}, {"content", "echo new\n"}}), line("chmod +x new.sh")});
}

/// What a hook makes of an edited file, as a formatter does, is part of the edit: it goes back with it, and into the commit.
static void test_undo_of_what_a_hook_made() {
    const auto start = [](Repository& p, const std::string& event, const std::string& besides = "") {
        p.write("a.txt", "one\ntwo\n");
        p.write(".mason/hooks.json", R"({"hooks": {")" + event + R"(": [{"matcher": "Edit|Write", "hooks": [{"type": "command", "command": "tr a-z A-Z < a.txt > t && cat t > a.txt && rm t)" + besides + R"("}]}]}})");
        trust::accept(p.workspace.root(), p.box.home);
    };
    const std::vector<ModelReply> edit = {call("read_file", {{"path", "a.txt"}}), call("edit_file", {{"path", "a.txt"}, {"old_text", "two"}, {"new_text", "three"}})};
    for (const std::string event : {"PostToolUse", "Stop"}) {
        Repository p(false), committed;
        start(p, event);
        there_and_back("a file that a " + event + " hook formats", p, {"a.txt"}, edit);
        for (const bool redo : {false, true}) Agent::undo_latest(p.session, p.store, redo);
        expect(p.read("a.txt") == "ONE\nTHREE\n" && !p.session.turns.back().changes[0].by_command, event + ": the change holds what the hook made: " + p.read("a.txt"));
        start(committed, event);
        committed.commit("start");
        committed.session.commit_after_run = true;
        committed.ask(edit);
        expect(committed.said == "Committed 1 file." && committed.run("git show HEAD:a.txt") == "ONE\nTHREE" && committed.run("git status --porcelain").empty(),
               event + ": and so does the commit: " + committed.said + " " + committed.run("git show HEAD:a.txt") + " " + committed.run("git status --porcelain"));
    }
    // What else a hook writes, a log for one, is not the request's.
    Repository logged(false);
    start(logged, "PostToolUse", "; echo formatted >> log.txt");
    logged.write("log.txt", "started\n");
    logged.ask(edit);
    expect(logged.changed() == std::vector<std::string>{"a.txt"} && Agent::undo_latest(logged.session, logged.store)->skipped.empty() && logged.read("a.txt") == "one\ntwo\n" && logged.read("log.txt") == "started\nformatted\n",
           "a hook's own log is no change of the request's: " + join(logged.changed(), ", ") + " " + logged.read("log.txt"));
    // The user's own version stays theirs, also when a hook goes over it.
    Repository mine(false);
    start(mine, "PostToolUse");
    std::vector<ModelReply> more = edit;
    more.push_back(call("write_file", {{"path", "b.txt"}, {"content", "bee\n"}}));
    mine.ask(more, [&] { mine.write("a.txt", "mine\n"); }, 3);
    const std::optional<UndoResult> said = Agent::undo_latest(mine.session, mine.store);
    expect(said && said->skipped == std::vector<std::string>{"a.txt"} && mine.read("a.txt") == "MINE\n" && mine.read("b.txt") == "<none>", "a version of your own stays: " + mine.read("a.txt") + (said ? join(said->skipped, ", ") : ""));
}

/// Undoing one part of a change leaves the rest of the file as it is, line endings and all.
static void test_undo_of_one_part() {
    const auto undone = [](const std::string& before, const std::string& after, size_t part) {
        Repository p(false);
        p.write("a.txt", before);
        p.ask({line("printf '%b' '" + replace_all(replace_all(after, "\r", "\\r"), "\n", "\\n") + "' > a.txt")});
        expect(p.read("a.txt") == after, "the change is made: " + json(p.read("a.txt")).dump());
        const keep::Outcome said = keep::undo_part(p.session, p.box.home, "a.txt", part);
        const std::vector<keep::File> left = keep::files(p.session, p.box.home);
        expect(said.done == std::vector<std::string>{"a.txt"} && (left.empty() || left[0].state == "undone" || left[0].after == p.read("a.txt")), "and the record follows: " + said.message);
        return p.read("a.txt");
    };
    const auto same = [](const std::string& found, const std::string& wanted, const std::string& what) { expect(found == wanted, what + ": " + json(found).dump()); };
    // Three unchanged lines between two changes make them parts of their own.
    const std::string before = "one\r\n2\n3\r\n4\nfive\r\nsix\n", after = "ONE\r\n2\n3\r\n4\nFIVE\nsix\n";
    same(undone(before, after, 0), "one\r\n2\n3\r\n4\nFIVE\nsix\n", "a file with both kinds of line ending");
    same(undone(before, after, 1), "ONE\r\n2\n3\r\n4\nfive\r\nsix\n", "the line that comes back has its own ending");
    same(undone("one\n2\n3\n4\nfive\n", "ONE\r\n2\r\n3\r\n4\r\nFIVE\r\n", 0), "one\r\n2\r\n3\r\n4\r\nFIVE\r\n", "in a file that has only one kind now, it takes that");
    same(undone("one\n2\n3\n4\nfive", "ONE\n2\n3\n4\nFIVE\nmore", 1), "ONE\n2\n3\n4\nfive", "a last line without an ending");
    same(undone("one\n2\n3\n4\nfive", "ONE\n2\n3\n4\nFIVE\nmore", 0), "one\n2\n3\n4\nFIVE\nmore", "and one before it");
    same(undone("a\n2\n3\n4\nb\nc\n", "A\n2\n3\n4\n", 1), "A\n2\n3\n4\nb\nc\n", "lines that were deleted at the end");
    same(undone("a\r\r\nb\n3\n4\n5\nc\n", "a\r\r\nB\n3\n4\n5\nC\n", 0), "a\r\r\nb\n3\n4\n5\nC\n", "a CR that stands alone");
    same(undone("one\ntwo\n", "ONE\r\ntwo\r\n", 0), "one\ntwo\n", "with the only part the whole file goes back");

    // A file the run made or deleted is one part, and that goes the way of Undo file.
    for (const bool mine : {false, true}) {
        Repository p(false);
        p.write("old.txt", "one\n2\n3\n4\nfive\n");
        p.ask({line("rm old.txt; echo new > new.txt")});
        if (mine) {
            p.write("old.txt", "mine\n");
            p.write("new.txt", "mine\n");
        }
        for (const auto& [path, was, words] : std::vector<std::array<std::string, 3>>{{"new.txt", "<none>", "Removed new.txt."}, {"old.txt", "one\n2\n3\n4\nfive\n", "Put back old.txt."}}) {
            const keep::Outcome said = keep::undo_part(p.session, p.box.home, path, 0);
            expect(said.ok() == !mine && p.read(path) == (mine ? "mine\n" : was) && said.message == (mine ? path + " changed after Mason edited it, so it was left alone." : words),
                   path + (mine ? ", with a file of the user's own there" : "") + ": " + said.message + " " + p.read(path));
        }
    }
}
