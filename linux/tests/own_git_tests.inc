// docs/design/review-fixes.md §4: the Git calls Mason makes for itself start none of the programs a repository names
// (hooks, file monitor, filters, diff and text conversion programs, signing programs), and Git LFS files show as they are.
#include "git_state.hpp"
#include "own_git.hpp"

/// A repository whose settings name one of every program Git can start. Each writes its name into ran.txt.
struct Armed {
    Repository p;
    const fs::path ran = p.box.base / "ran.txt", mark = p.box.base / "mark.sh";
    const std::vector<std::string> files = {"a.ab", "b.inc", "c.work", "d.txt"};

    std::string program(const std::string& name) const { return "sh '" + mark.string() + "' " + name; }
    static void append(const fs::path& file, const std::string& text) { std::ofstream(file, std::ios::app) << text; }
    void arm(const fs::path& root, const std::string& prefix) const {
        const fs::path git = root / ".git";
        for (const char* hook : {"pre-commit", "prepare-commit-msg", "commit-msg", "post-commit", "post-checkout", "post-index-change", "reference-transaction", "pre-auto-gc"}) {
            write_file_atomic(git / "hooks" / hook, "#!/bin/sh\necho " + prefix + "hook-" + hook + " >> '" + ran.string() + "'\n");
            fs::permissions(git / "hooks" / hook, fs::perms::owner_all);
        }
        append(git / "config", "\n[core]\n\tfsmonitor = " + program(prefix + "fsmonitor") + "\n\tpager = " + program(prefix + "pager") + "\n\teditor = " + program(prefix + "editor") +
                                   "\n[filter \"a=b\"]\n\tclean = " + program(prefix + "clean-a=b") + "\n\tsmudge = " + program(prefix + "smudge-a=b") + "\n\trequired = true\n[filter \"p.q r\"]\n\tprocess = " + program(prefix + "process") +
                                   "\n[diff]\n\texternal = " + program(prefix + "external-diff") + "\n[diff \"evil\"]\n\ttextconv = " + program(prefix + "textconv") + "\n[hook \"in config\"]\n\tcommand = " + program(prefix + "hook-in-config") +
                                   "\n\tevent = pre-commit\n\tevent = post-commit\n\tevent = post-index-change\n[include]\n\tpath = more.config\n[extensions]\n\tworktreeConfig = true\n");
        write_file_atomic(git / "more.config", "[filter \"included\"]\n\tclean = " + program(prefix + "clean-included") + "\n\tsmudge = " + program(prefix + "smudge-included") + "\n");
        write_file_atomic(git / "config.worktree", "[filter \"work\"]\n\tclean = " + program(prefix + "clean-work") + "\n\tsmudge = " + program(prefix + "smudge-work") + "\n");
    }
    Armed() {
        write_file_atomic(mark, "#!/bin/sh\necho \"$1\" >> '" + ran.string() + "'\ncat\n");
        p.write(".gitattributes", "*.ab filter=a=b\n*.inc filter=included\n*.work filter=work\n*.txt diff=evil\n");
        change("one\ntwo\nthree\n");
        p.run("rm new.ab; git init -q sub && cd sub && git add -A && git -c user.name=Check -c user.email=check@localhost commit -q -m sub");
        p.run("git add .gitattributes " + join(files, " ") + " && git update-index --add --cacheinfo \"160000,$(git -C sub rev-parse HEAD),sub\" && git commit -q -m start");
        arm(p.box.project, "");
        arm(p.box.project / "sub", "sub-");
    }
    /// Text of the same length as before makes Git read a file, through its filter, to know whether it changed.
    void change(const std::string& text) const {
        for (const std::string& name : files) p.write(name, text);
        p.write("sub/s.txt", text);
        p.write("new.ab", text);
    }
    /// The programs that ran since the last time, each once.
    std::string said() const {
        std::vector<std::string> names;
        if (!fs::exists(ran)) return "";
        for (const std::string& name : split(read_file(ran), '\n', false)) {
            if (std::find(names.begin(), names.end(), name) == names.end()) names.push_back(name);
        }
        fs::remove(ran);
        std::sort(names.begin(), names.end());
        return join(names, ", ");
    }
};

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

static std::string paths_of(const std::vector<keep::File>& files) {
    std::string text;
    for (const keep::File& file : files) text += file.path + " ";
    return trim(text);
}

static void test_own_git_programs() {
    Armed armed;
    Repository& p = armed.p;
    const std::string root = p.workspace.root();
    const std::string guarded = "git -c core.hooksPath=/dev/null ";

    // The fixture does run programs when nothing holds them back: otherwise the checks below would say nothing.
    armed.change("one\nTWO\nthree\n");
    p.run("git status --porcelain && git -c core.pager=cat diff -- d.txt && git -c core.pager=cat diff --no-ext-diff -- d.txt && git branch armed");
    std::string said = armed.said();
    for (const char* name : {"fsmonitor", "clean-a=b", "clean-included", "clean-work", "sub-fsmonitor", "external-diff", "textconv", "hook-reference-transaction"}) expect((", " + said + ",").find(std::string(", ") + name + ",") != std::string::npos, std::string("the test repository does start ") + name + ": " + said);
    const std::vector<std::string> programs = own_git::programs(root);
    for (const char* name : {"filter.a=b", "filter.p.q r", "filter.included", "filter.work", "hook.in config"}) expect(std::find(programs.begin(), programs.end(), name) != programs.end(), std::string("Mason finds ") + name);
    expect(armed.said().empty(), "and looking for them starts none");

    armed.change("one\nTWo\nthree\n");
    const auto [code, status] = git_state::status_text(root);
    said = armed.said();
    expect(code == 0 && said.empty() && status == "## main\n M a.ab\n M b.inc\n M c.work\n M d.txt\n?? new.ab\n", "the status: nothing runs, and submodules are not entered: " + said + " · " + status);
    armed.change("one\nTwO\nthree\n");
    std::vector<keep::File> open = keep::uncommitted(p.session, p.box.home);
    said = armed.said();
    expect(said.empty() && paths_of(open) == "a.ab b.inc c.work d.txt new.ab" && open[3].before == "one\ntwo\nthree\n", "the Not committed list: nothing runs: " + said + " · " + paths_of(open));

    // Snapshots around a command, with commits between them.
    armed.change("one\nTwo\nthree\n");
    const snapshot::Map before = snapshot::capture(p.workspace);
    p.run(guarded + "commit -q -a -m second");
    armed.change("one\ntwO\nthree\n");
    armed.said();
    const snapshot::Map after = snapshot::capture(p.workspace, before);
    std::vector<snapshot::Change> changes = snapshot::changes(before, after, &p.workspace);
    said = armed.said();
    expect(said.empty() && changes.size() == 5 && changes[3].path == "d.txt" && *changes[3].before == "one\nTwo\nthree\n", "a snapshot past a commit: nothing runs: " + said + " · " + std::to_string(changes.size()));
    p.run(guarded + "add -A && " + guarded + "commit -q -m third");
    const snapshot::Map clean = snapshot::capture(p.workspace);
    p.run("echo 'another version' > a.ab; echo 'another version' > d.txt; " + guarded + "commit -q -a -m fourth");
    armed.said();
    changes = snapshot::changes(clean, snapshot::capture(p.workspace, clean), &p.workspace);
    said = armed.said();
    expect(said.empty() && changes.size() == 2 && changes[0].path == "a.ab" && changes[0].lost && !changes[1].lost && *changes[1].before == "one\ntwO\nthree\n",
           "a version only a filter program could bring back is known to be missing, not taken as the repository stores it: " + said);

    // Copies for background runs and experiments, their lists and what comes back.
    p.write("d.txt", "one\nmine\nthree\n");
    armed.said();
    const Experiment copy = experiments::capture(p.workspace, "try", "mason/try", (p.box.base / "copy").string());
    said = armed.said();
    expect(said.empty() && read_file(fs::path(copy.path) / "d.txt") == "one\nmine\nthree\n", "a copy of the project: nothing runs: " + said);
    write_file_atomic(fs::path(copy.path) / "d.txt", "one\nmine\nthree\nfour\n");
    write_file_atomic(fs::path(copy.path) / "made.ab", "made\n");
    const std::vector<std::string> changed = experiments::changed(copy);
    for (const std::string& path : changed) experiments::apply_file(copy, path);
    said = armed.said();
    expect(said.empty() && changed == std::vector<std::string>{"d.txt", "made.ab"} && p.read("d.txt") == "one\nmine\nthree\nfour\n" && p.read("made.ab") == "made\n", "listing and applying what it changed: nothing runs: " + said + " · " + join(changed, ", "));
    experiments::discard(copy);
    said = armed.said();
    expect(said.empty() && !fs::exists(copy.path), "removing it: nothing runs: " + said);

    // A pull request's commit holds files as their filters store them; nothing else runs.
    p.run("rm made.ab new.ab");
    p.write("fresh.ab", "fresh\n");
    armed.said();
    const DeliveryReview review = delivery::review(p.workspace, "main");
    std::set<std::string> all;
    for (const auto& patch : review.patches) all.insert(patch.hunk.id);
    const DeliveryDraft draft = delivery::draft(p.workspace, "main", review.revision, "Change it", all, p.box.home);
    said = armed.said();
    expect(said == "clean-a=b" && draft.commit.size() == 40, "a pull request's commit: only the filter of the added file runs: " + said);

    // What the user's own environment gives Git this way stays, and Mason's settings come after it.
    const Variable count("GIT_CONFIG_COUNT", "1"), key("GIT_CONFIG_KEY_0", "mine.setting"), value("GIT_CONFIG_VALUE_0", "kept");
    const std::string mine = own_git::run(root, programs, {"config", "--get-regexp", R"(^(mine\.|filter\.a=b\.clean|hook\.in config\.enabled))"}).output;
    expect(mine.find("mine.setting kept\n") != std::string::npos && mine.find("filter.a=b.clean \n") != std::string::npos && mine.find("hook.in config.enabled false\n") != std::string::npos, "settings in the user's own environment stay: " + mine);
}

/// The commit after a run: the filters of the files it adds run, as with "git add". Hooks and signing programs come from
/// the user's own settings only.
static void test_own_git_commit() {
    Armed armed;
    Repository& p = armed.p;
    // What makes Git tidy up after a commit: more loose objects than its limit, and old ones.
    p.run("for i in 134 331 1030; do printf \"loose $i\" | git hash-object -w --stdin > /dev/null; done; touch -d '40 days ago' .git/objects/17/*");
    Armed::append(p.box.project / ".git/config", "[gc]\n\tauto = 1\n\tautoDetach = false\n\trecentObjectsHook = echo housekeeping >> '" + armed.ran.string() + "'\n[maintenance]\n\tautoDetach = false\n");
    p.session.commit_after_run = true;
    const std::string settings = (p.box.base / "own.gitconfig").string(), tools = (p.box.base / "bin").string();
    write_file_atomic(settings, "");
    // A stand-in for a signing program: it notes its name and answers as Git expects.
    const auto signer = [&](const std::string& name) {
        const fs::path file = fs::path(tools) / name;
        write_file_atomic(file, "#!/bin/sh\necho " + name + " >> '" + armed.ran.string() + "'\ncat > /dev/null\nprintf '\\n[GNUPG:] SIG_CREATED \\n' >&2\nprintf -- '-----BEGIN PGP SIGNATURE-----\\n\\n" + name + "\\n-----END PGP SIGNATURE-----\\n'\n");
        fs::permissions(file, fs::perms::owner_all);
        return file.string();
    };
    // "gpg" and "gpgsm" on PATH are stand-ins too: the real ones would make keys folders in the home folder.
    signer("gpg");
    signer("gpgsm");
    const Variable own("GIT_CONFIG_GLOBAL", settings), path("PATH", tools + ":" + (std::getenv("PATH") ? std::getenv("PATH") : ""));
    int number = 0;
    const auto commit = [&] {
        armed.said();
        const std::string name = "secret" + std::to_string(number++) + ".ab";
        p.ask({call("write_file", {{"path", name}, {"content", "secret\n"}})});
        const std::string ran = armed.said();
        expect(p.said == "Committed 1 file." && p.run("git -c log.showSignature=false show --name-only --format= HEAD") == name, "the file is committed: " + p.said);
        armed.said();
        return ran;
    };
    std::string said = commit();
    expect(said == "clean-a=b", "a commit after a run: only the filter of the added file runs, and no housekeeping: " + said);

    // The repository asks for signed commits and names the programs for it.
    Armed::append(p.box.project / ".git/config", "[commit]\n\tgpgSign = true\n[user]\n\tsigningKey = theirs\n[gpg]\n\tprogram = " + signer("repository-gpg") + "\n[gpg \"openpgp\"]\n\tprogram = " + signer("repository-openpgp") +
                                                     "\n[gpg \"ssh\"]\n\tprogram = " + signer("repository-ssh") + "\n\tdefaultKeyCommand = " + signer("repository-key") + "\n");
    Armed::append(p.box.project / ".git/config.worktree", "[gpg \"x509\"]\n\tprogram = " + signer("repository-x509") + "\n");
    said = commit();
    expect(said == "clean-a=b, gpg", "a signed commit: Git's usual program signs, not the one the repository names: " + said);
    p.run("git config gpg.format x509");
    said = commit();
    expect(said == "clean-a=b, gpgsm", "the same for another kind of signature: " + said);
    p.run("git config --unset gpg.format");
    write_file_atomic(settings, "[gpg]\n\tprogram = " + signer("my-gpg") + "\n");
    said = commit();
    expect(said == "clean-a=b, my-gpg" && p.run("git cat-file commit HEAD").find("my-gpg") != std::string::npos, "or the program the user's own settings name: " + said);

    // Hooks the user set up for all their repositories run; a relative folder would lead back into the repository.
    const fs::path hooks = p.box.base / "my-hooks";
    write_file_atomic(hooks / "pre-commit", "#!/bin/sh\necho my-pre-commit >> '" + armed.ran.string() + "'\n");
    fs::permissions(hooks / "pre-commit", fs::perms::owner_all);
    write_file_atomic(settings, "[core]\n\thooksPath = " + hooks.string() + "\n[commit]\n\tgpgSign = false\n");
    p.run("git config --replace-all commit.gpgSign false && git config core.hooksPath .git/hooks");
    said = commit();
    expect(said.find("my-pre-commit") != std::string::npos && said.find("hook-") == std::string::npos, "the user's own hooks run, the repository's do not: " + said);
    write_file_atomic(settings, "[core]\n\thooksPath = .git/hooks\n");
    said = commit();
    expect(said == "clean-a=b", "a folder inside the repository is not the user's own: " + said);
    // A hook of theirs that says no stops the commit, in Git's words.
    write_file_atomic(settings, "[core]\n\thooksPath = " + hooks.string() + "\n");
    write_file_atomic(hooks / "pre-commit", "#!/bin/sh\necho 'No commits today.' >&2\nexit 1\n");
    fs::permissions(hooks / "pre-commit", fs::perms::owner_all);
    p.ask({call("write_file", {{"path", "late.md"}, {"content", "late\n"}})});
    const std::string open = p.run("git -c core.fsmonitor= status --porcelain -- late.md");
    expect(p.said == "Couldn't commit: No commits today." && open == "?? late.md", "and one that says no stops the commit: " + p.said + " · " + open);
}

static void test_own_git_lfs() {
    Repository p;
    const fs::path ran = p.box.base / "lfs-ran.txt";
    const std::string root = p.workspace.root();
    // Git LFS's own settings, with programs that must not start: the checks need no Git LFS on this computer.
    const auto arm = [&] {
        for (const char* kind : {"clean", "smudge", "process"}) p.run(std::string("git config filter.lfs.") + kind + " \"sh -c 'echo " + kind + " >> " + ran.string() + "; cat'\"");
        p.run("git config filter.lfs.required true");
    };
    const auto keep_original = [&](const std::string& text) {
        const std::string hash = sha256_hex(text);
        write_file_atomic(p.box.project / ".git/lfs/objects" / hash.substr(0, 2) / hash.substr(2, 2) / hash, text);
        return hash;
    };
    const auto commit = [&](const std::string& message, const std::vector<std::pair<std::string, std::string>>& files) {
        p.run("git config --remove-section filter.lfs || true");
        for (const auto& [path, text] : files) {
            p.write(".git/pointer", "version https://git-lfs.github.com/spec/v1\noid sha256:" + keep_original(text) + "\nsize " + std::to_string(text.size()) + "\n");
            p.write(path, text);
            // As Git LFS does it: Git stores the pointer and knows the file in the folder for unchanged.
            p.run("touch -d '1 minute ago' '" + path + "' && git -c filter.lfs.clean='cat > /dev/null; cat .git/pointer' add '" + path + "'");
        }
        p.run("git commit -q -m " + message);
        arm();
    };
    std::string one, two;
    for (int i = 0; i < 500; i++) { one += "one picture "; two += "another picture "; }
    p.write(".gitattributes", "*.png filter=lfs diff=lfs merge=lfs -text\n");
    p.run("git add .gitattributes");
    commit("start", {{"a.png", one}, {"art/b c.png", one + "b"}});
    p.run("touch a.png");  // so Git looks at it again, and finds that it is not what the repository stores

    expect(git_state::status_text(root).second == "## main\n", "Git LFS files nobody changed do not show as changed: " + git_state::status_text(root).second);
    expect(keep::uncommitted(p.session, p.box.home).empty(), "nor in the Not committed list");
    p.write("a.png", two);
    expect(git_state::status_text(root).second == "## main\n M a.png\n" && paths_of(keep::uncommitted(p.session, p.box.home)) == "a.png", "one that did change does: " + git_state::status_text(root).second);
    p.write("a.png", one);
    // A run that replaces the picture, and one that commits a new one.
    p.ask({line("printf 'drawn by the run' > a.png; touch 'art/b c.png'")});
    expect(p.changed() == std::vector<std::string>{"a.png"}, "a run's change is seen, and only that: " + join(p.changed(), ", "));
    Agent::undo_latest(p.session, p.store);
    expect(p.read("a.png") == one && !fs::exists(ran), "Undo puts the picture back, not its pointer");
    const snapshot::Map began = snapshot::capture(p.workspace);
    commit("second", {{"a.png", two}});
    const std::vector<snapshot::Change> changes = snapshot::changes(began, snapshot::capture(p.workspace, began), &p.workspace);
    expect(changes.size() == 1 && changes[0].path == "a.png" && changes[0].before && *changes[0].before == one && *changes[0].after == two && !fs::exists(ran), "past a commit too: " + std::to_string(changes.size()));
    // Its original is not on this computer: the file is still known to be unchanged, or the version to be missing.
    fs::remove_all(p.box.project / ".git/lfs/objects");
    const snapshot::Map kept = snapshot::capture(p.workspace);
    p.run("touch a.png 'art/b c.png'");
    expect(snapshot::changes(kept, snapshot::capture(p.workspace, kept), &p.workspace).empty() && keep::uncommitted(p.session, p.box.home).empty(), "a picture without its original here is not taken for a changed one");
    p.write("a.png", "drawn again");
    const std::vector<snapshot::Change> missing = snapshot::changes(kept, snapshot::capture(p.workspace, kept), &p.workspace);
    expect(missing.size() == 1 && missing[0].path == "a.png" && missing[0].lost, "and one that changed is known to have lost its version");
    p.write("a.png", two);

    // A background run works with the pictures themselves, and one it changed is copied back whole.
    for (const std::string& text : {two, one + "b"}) keep_original(text);
    const Experiment copy = experiments::capture(p.workspace, "draw", "mason/draw", (p.box.base / "copy").string());
    expect(read_file(fs::path(copy.path) / "a.png") == two && read_file(fs::path(copy.path) / "art/b c.png") == one + "b", "a copy of the project has the pictures, not their pointers");
    expect(experiments::changed(copy).empty(), "and none of them shows as changed: " + join(experiments::changed(copy), ", "));
    write_file_atomic(fs::path(copy.path) / "a.png", "drawn by the run");
    write_file_atomic(fs::path(copy.path) / "art/b c.png", "drawn too");
    p.write("art/b c.png", "changed by me");
    experiments::apply_file(copy, "a.png");
    std::string why;
    try { experiments::apply_file(copy, "art/b c.png"); } catch (const Error& error) { why = error.what(); }
    expect(p.read("a.png") == "drawn by the run" && p.read("art/b c.png") == "changed by me" && why == "art/b c.png changed in the project since, so its changes do not fit and nothing was changed." && !fs::exists(ran),
           "a picture the run changed is copied back, one the user changed since is not: " + why);
}
