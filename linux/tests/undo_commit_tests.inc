// docs/design/review-fixes.md §2 and §3: Undo, Redo and Rewind around ignored files, commits the run made, other commits
// and branches, and "Also commit after each run". Every run goes through the real agent with real Git.
#include "put_back.hpp"

static void expect(bool ok, const std::string& what) {
    if (ok) return;
    failures++;
    std::cerr << "  FAILED " << what << "\n";
}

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
    /// Every file outside .git, with what is in it.
    std::map<std::string, std::string> files() const {
        std::map<std::string, std::string> all;
        for (fs::recursive_directory_iterator it(box.project), end; it != end; ++it) {
            const std::string name = it->path().string().substr(box.project.string().size() + 1);
            if (name == ".git") it.disable_recursion_pending();
            else if (fs::is_regular_file(it->symlink_status())) all[name] = read_file(it->path());
        }
        return all;
    }
    /// One request through the agent: these calls, then an answer. `last` runs just before the answer.
    void ask(std::vector<ModelReply> steps, const std::function<void()>& last = nullptr) {
        const size_t first = session.activities.size(), count = steps.size() + 1;
        ScriptedModel model;
        model.replies.assign(steps.begin(), steps.end());
        model.replies.push_back(say("The files are ready now."));
        model.on_request = [&](size_t number) { if (number == count && last) last(); };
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
    Repository all, rest, user, other, none, ignored, merging, gone;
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
    start(merging);
    merging.run("git switch -q -c other && echo other > other.txt && git add -A && git commit -q -m other && git switch -q main && echo sea > c.txt && git add -A && git commit -q -m main");
    merging.ask({line("git merge -q --no-commit other; echo made > made.txt")});
    expect(merging.commits() == "main | start" && merging.said == "Not committed: a merge or rebase is not finished yet." && fs::exists(merging.box.project / ".git/MERGE_HEAD"), "a merge in progress is not concluded: " + merging.commits() + " · " + merging.said);
    // A file the run removed, and one it made runnable.
    start(gone);
    gone.ask({line("rm a.txt; printf '#!/bin/sh\\n' > run.sh; chmod +x run.sh")});
    expect(gone.said == "Committed 2 files." && gone.run("git show --format= --summary HEAD") == "delete mode 100644 a.txt\n create mode 100755 run.sh" && gone.run("git status --porcelain").empty(), "a removed file and a runnable one: " + gone.said);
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
