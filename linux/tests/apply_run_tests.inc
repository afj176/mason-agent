// docs/design/review-fixes.md §24: the files of a background run come into the project, and into a draft pull request, as
// the run left them: whatever their encoding, line endings, names and modes, and whatever the user's Git settings for diffs.

/// A background run in its own copy of the project, with what it does there. Nothing is applied yet.
struct BackgroundRun {
    std::string id;
    fs::path copy, home;

    BackgroundRun(const Repository& p, const std::function<void(const fs::path&)>& work) : home(p.box.home) {
        id = background::start("/bin/true", p.workspace, "Change the files", {"http://127.0.0.1:1", "m", ""}, Permission::WorkspaceEdits, home);
        copy = background::task(id, home)->run_in;
        ScriptedModel model;
        model.replies = {say("The files are ready now.")};
        model.on_request = [&](size_t) { work(copy); };
        expect(background::work(id, home, &model) == 0, "the background run ends");
    }
    background::Applied apply() const { return background::apply(id, {}, home); }
};

/// A file before a run and after it.
struct Kept {
    std::string path;
    std::optional<std::string> before, after;
};

static std::string numbered(int count, const std::map<int, std::string>& changed = {}, const std::string& end = "\n") {
    std::string text;
    for (int i = 1; i <= count; i++) text += (changed.count(i) ? changed.at(i) : "line " + std::to_string(i)) + end;
    return text;
}

/// Files of every kind, each with a change like one a run makes.
static std::vector<Kept> kinds_of_files() {
    const std::string mark = "\xEF\xBB\xBF", cafe = "caf\xE9 Gr\xF6\xDF" "e\n";
    const auto wide = [](const std::string& text) {
        std::string bytes = "\xFF\xFE";
        for (const char letter : text) bytes += std::string{letter, '\0'};
        return bytes;
    };
    std::string noise;
    for (int i = 0; i < 5000; i++) noise += static_cast<char>(i * 7);
    return {
        // Encodings.
        {"mark-first.cs", mark + "using System;\r\nusing B;\r\nclass A\r\n{\r\n}\r\n", mark + "using System;\r\nusing System.IO;\r\nusing B;\r\nclass A\r\n{\r\n}\r\n"},
        {"mark-far.cs", mark + numbered(20), mark + numbered(20, {{15, "LINE 15"}})},
        {"mark-added.cs", numbered(9), mark + numbered(9)},
        {"latin.txt", cafe + "b\nc\nd\ne\nf\ng\n", cafe + "b\nc\nd\ne\nf\nG\n"},
        {"latin-new.txt", std::nullopt, cafe},
        {"latin-gone.txt", cafe, std::nullopt},
        {"utf16.txt", wide("one\r\ntwo\r\n"), wide("one\r\nTWO\r\n")},
        // Characters that some programs take for the end of a line.
        {"feed.c", "one\n\f\ntwo\nthree\n", "one\n\f\ntwo\nTHREE\n"},
        {"feed-inside.c", "one\nx\fy\ntwo\nthree\n", "one\nx\fy\ntwo\nTHREE\n"},
        {"separator.js", "one\nx\u2028y\ntwo\nthree\n", "one\nx\u2028y\ntwo\nTHREE\nx\u2028y\n"},
        {"return.txt", "one\nx\ry\ntwo\nthree\n", "one\nx\ry\ntwo\nTHREE\n"},
        // Line endings, and the last line without one.
        {"crlf.txt", numbered(9, {}, "\r\n"), numbered(9, {{5, "five\r\nand more"}}, "\r\n")},
        {"crlf-new.txt", std::nullopt, "a\r\nb\r\n"},
        {"endings.txt", numbered(9, {}, "\r\n"), numbered(9)},
        {"mixed.txt", "a\r\nb\nc\r\nd\ne\nf\ng\n", "a\r\nnew\r\nb\nc\r\nd\ne\nf\nG\nh\n"},
        {"open.txt", "a\nb\nc", "A\nb\nc"},
        {"open-added.txt", "a\nb\nc", "a\nb\nc\n"},
        {"open-removed.txt", "a\nb\nc\n", "a\nb\nc"},
        {"blank.txt", "a\n\n\nb\n\n\nc\n", "a\n\n\n\nb\n\n\nC\n"},
        {"patch.txt", "-- a\n++ b\n@@ -1 +1 @@\n\\ No newline\nend\n", "-- a\n++ b\n@@ -1 +1 @@\nnew mode 100755\n-- x\n++ y\n@@ -9 +9 @@\nend\n"},
        // Not text, and empty.
        {"a.bin", std::string("\0\1\2\3\xFF\xFE", 6), std::string("\0\x9\2\3\xFF\xFE\r\n", 8)},
        {"new.bin", std::nullopt, noise},
        {"emptied.txt", "a\nb\n", ""},
        {"filled.txt", "", "a\nb\n"},
        {"sub/__init__.py", std::nullopt, ""},
        // A file and a folder that change places, a file that moves, and names of every kind.
        {"swap", "a file\n", std::nullopt},
        {"swap/in.txt", std::nullopt, "in\n"},
        {"folder/a", "a\n", std::nullopt},
        {"folder", std::nullopt, "a file now\n"},
        {"moved.txt", numbered(9), std::nullopt},
        {"é ü/b c.txt", std::nullopt, numbered(9)},
        {"é ü'q'.txt", "a\n", "b\n"},
        {"名前/ファイル.txt", "a\n", "b\n"},
        {"名前/新 しい.txt", std::nullopt, "n\n"},
        {"[x]{y}$z%.txt", "a\n", "b\n"},
        {"-dash.txt", "a\n", "b\n"},
        {"-new.txt", std::nullopt, "n\n"},
    };
}

static void put(const fs::path& root, const std::vector<Kept>& files, bool after) {
    for (const Kept& file : files) {
        if (!after || file.after) continue;
        fs::remove(root / file.path);
        if (const fs::path folder = (root / file.path).parent_path(); fs::is_empty(folder)) fs::remove(folder);
    }
    for (const Kept& file : files) {
        const std::optional<std::string>& text = after ? file.after : file.before;
        if (!text) continue;
        fs::create_directories((root / file.path).parent_path());
        write_file_atomic(root / file.path, *text);
    }
}

static std::map<std::string, std::string> texts(const std::vector<Kept>& files, bool after) {
    std::map<std::string, std::string> all;
    for (const Kept& file : files) {
        if (const std::optional<std::string>& text = after ? file.after : file.before) all[file.path] = *text;
    }
    return all;
}

static bool runnable(const fs::path& file) { return (fs::status(file).permissions() & fs::perms::owner_exec) != fs::perms::none; }

static void test_background_files_as_bytes() {
    // Everything arrives as the run left it, and a second time changes nothing.
    const std::vector<Kept> files = kinds_of_files();
    Repository p;
    put(p.box.project, files, false);
    p.write("runs.sh", "#!/bin/sh\necho one\n");
    p.write("made-runnable.sh", "#!/bin/sh\n");
    p.write("no-longer.sh", "#!/bin/sh\n");
    p.run("chmod +x runs.sh no-longer.sh && chmod 600 latin.txt");
    p.commit("start");
    const BackgroundRun run(p, [&](const fs::path& copy) {
        put(copy, files, true);
        write_file_atomic(copy / "runs.sh", "#!/bin/sh\necho two\n");
        write_file_atomic(copy / "made.sh", "#!/bin/sh\n");
        const fs::perms all = fs::perms::owner_exec | fs::perms::group_exec | fs::perms::others_exec;
        for (const char* name : {"runs.sh", "made.sh", "made-runnable.sh"}) fs::permissions(copy / name, all, fs::perm_options::add);
        fs::permissions(copy / "no-longer.sh", all, fs::perm_options::remove);
    });
    std::map<std::string, std::string> wanted = texts(files, true);
    wanted.insert({{"runs.sh", "#!/bin/sh\necho two\n"}, {"made.sh", "#!/bin/sh\n"}, {"made-runnable.sh", "#!/bin/sh\n"}, {"no-longer.sh", "#!/bin/sh\n"}});
    for (const char* time : {"once", "twice"}) {
        const background::Applied applied = run.apply();
        expect(applied.left.empty() && applied.done.size() == files.size() + 4, std::string("applied ") + time + ": every file: " + applied.words());
        expect(p.files() == wanted, std::string("applied ") + time + ", byte for byte: " + differences(wanted, p.files()));
    }
    expect(runnable(p.box.project / "runs.sh") && runnable(p.box.project / "made.sh") && runnable(p.box.project / "made-runnable.sh") && !runnable(p.box.project / "no-longer.sh"), "what can be run can be run");
    expect((fs::status(p.box.project / "latin.txt").permissions() & fs::perms::group_read) == fs::perms::none, "a file that only you may read stays so");
    expect(p.run("git diff --cached --name-only").empty(), "nothing is staged");
}

/// What the user did in the project while the run worked.
static void test_background_files_meanwhile() {
    const std::string left = ", so its changes do not fit and nothing was changed.", since = " changed in the project since" + left;
    Repository p;
    for (const char* name : {"other.txt", "same.txt", "gone.txt", "already.txt", "changed.txt", "both.txt", "locked.txt", "staged.txt", "filtered.enc"}) p.write(name, numbered(40));
    p.write("made/a.txt", "a\n");
    p.write(".gitignore", "*.log\n");
    p.write(".gitattributes", "*.enc filter=enc\n");
    p.run("git config filter.enc.clean 'tr a-z b-za' && git config filter.enc.smudge 'tr b-za a-z'");
    // Older than the index, so Git has no reason to look into it.
    p.run("touch -d '1 hour ago' filtered.enc");
    p.commit("start");
    p.write("made/build.log", "kept by nobody\n");
    p.write("staged.txt", numbered(40, {{39, "staged by me"}}));
    p.run("git add staged.txt");
    const BackgroundRun run(p, [&](const fs::path& copy) {
        for (const char* name : {"other.txt", "same.txt", "gone.txt", "already.txt", "locked.txt"}) write_file_atomic(copy / name, numbered(40, {{5, "five"}, {35, "thirty-five"}}));
        write_file_atomic(copy / "staged.txt", numbered(40, {{5, "five"}, {39, "staged by me"}}));
        write_file_atomic(copy / "filtered.enc", read_file(copy / "filtered.enc") + "more\n");
        fs::remove(copy / "changed.txt");
        fs::remove(copy / "both.txt");
        fs::remove_all(copy / "made");
        write_file_atomic(copy / "made", "a file now\n");
        write_file_atomic(copy / "there.txt", "by the run\n");
        write_file_atomic(copy / "there-too.txt", "the same\n");
    });
    p.write("other.txt", "mine\n" + numbered(40, {{20, "twenty by me"}}));
    p.write("same.txt", numbered(40, {{35, "thirty-five by me"}}));
    fs::remove(p.box.project / "gone.txt");
    p.write("already.txt", numbered(40, {{5, "five"}, {35, "thirty-five"}}));
    p.write("changed.txt", numbered(40) + "mine\n");
    fs::remove(p.box.project / "both.txt");
    const bool root = ::geteuid() == 0;  // Root can read everything.
    if (!root) fs::permissions(p.box.project / "locked.txt", fs::perms::none);
    p.write("there.txt", "mine\n");
    p.write("there-too.txt", "the same\n");
    const std::string index = p.run("git ls-files -s");
    const background::Applied applied = run.apply();
    fs::permissions(p.box.project / "locked.txt", fs::perms::owner_read | fs::perms::owner_write);
    if (root) return;
    expect(applied.done == std::vector<std::string>{"already.txt", "both.txt", "gone.txt", "made/a.txt", "other.txt", "staged.txt", "there-too.txt"}, "what fits is applied: " + join(applied.done, ", "));
    const std::vector<std::string> why = {"changed.txt" + since, "filtered.enc goes through a Git filter" + left, "locked.txt can't be read, so nothing was changed.",
                                          "made · a folder with other files is in its place, so nothing was changed.", "same.txt" + since, "there.txt" + since};
    expect(applied.left == why, "the others are named with the true reason: " + join(applied.left, " | "));
    expect(p.read("other.txt") == "mine\n" + numbered(40, {{5, "five"}, {20, "twenty by me"}, {35, "thirty-five"}}), "a file you changed in another place has both changes");
    expect(p.read("gone.txt") == numbered(40, {{5, "five"}, {35, "thirty-five"}}) && p.read("both.txt") == "<none>", "one you deleted comes back with the run's changes");
    expect(p.read("same.txt") == numbered(40, {{35, "thirty-five by me"}}) && p.read("changed.txt") == numbered(40) + "mine\n" && p.read("there.txt") == "mine\n" && p.read("locked.txt") == numbered(40) && p.read("filtered.enc") == numbered(40) &&
               p.read("made/build.log") == "kept by nobody\n",
           "what does not fit stays as you left it");
    expect(p.run("git ls-files -s") == index, "what you staged stays staged");
}

/// The user's own settings for diffs and patches change nothing: not in the list, not in what is applied, not in a draft.
static void test_diff_settings_change_nothing() {
    const std::vector<std::pair<std::string, std::string>> settings = {
        {"no prefix", "diff.noprefix=true"},
        {"mnemonic prefixes", "diff.mnemonicPrefix=true"},
        {"other prefixes", "diff.srcPrefix=old/x/ diff.dstPrefix=new/x/"},
        {"all others", "diff.suppressBlankEmpty=true diff.context=0 diff.interHunkContext=9 diff.relative=true diff.orderFile=/nowhere/order diff.algorithm=histogram diff.renames=copies diff.wordRegex=. "
                       "diff.external=/bin/false diff.colorMoved=zebra color.ui=always core.quotepath=true core.whitespace=blank-at-eol,cr-at-eol apply.whitespace=fix apply.ignoreWhitespace=change status.showUntrackedFiles=no"},
    };
    std::string plain;
    for (int i = 1; i <= 40; i++) plain += "line " + std::to_string(i) + " \n" + (i % 3 == 0 ? "\n" : "");
    const auto change = [](std::string text, const std::string& line, const std::string& by) { return replace_all(text, "line " + line + " \n", by + "\n"); };
    const std::string mine = "mine\n" + change(plain, "20", "twenty by me"), by_run = change(change(plain, "6", "six"), "35", "thirty-five");
    for (const auto& [name, values] : settings) {
        Repository p;
        for (const std::string& value : split(values, ' ')) p.run("git config " + replace_all(value, "=", " "));
        p.write("src/a.txt", plain);
        p.write("src/gone.txt", "gone\n");
        p.write("tool.sh", "#!/bin/sh\n");
        p.run("git add -A && git commit -q -m start");
        const auto work = [&](const fs::path& folder) {
            write_file_atomic(folder / "src/a.txt", by_run);
            write_file_atomic(folder / "src/new.txt", "new \n\n");
            fs::remove(folder / "src/gone.txt");
            fs::permissions(folder / "tool.sh", fs::perms::owner_exec, fs::perm_options::add);
        };
        const BackgroundRun run(p, work);
        std::string counts;
        for (const ChangedFile& file : background::changed_files(*background::task(run.id, run.home))) counts += (counts.empty() ? "" : ", ") + file.path + " +" + std::to_string(file.added) + " -" + std::to_string(file.removed);
        expect(counts == "src/a.txt +2 -2, src/gone.txt +0 -1, src/new.txt +2 -0, tool.sh +0 -0", name + ": the list counts the lines: " + counts);
        p.write("src/a.txt", mine);
        const background::Applied applied = run.apply();
        const std::map<std::string, std::string> wanted = {{"src/a.txt", change(change(mine, "6", "six"), "35", "thirty-five")}, {"src/new.txt", "new \n\n"}, {"tool.sh", "#!/bin/sh\n"}};
        expect(applied.left.empty() && p.files() == wanted && runnable(p.box.project / "tool.sh"), name + ": the run's changes go where they belong: " + differences(wanted, p.files()) + " · " + applied.words());

        // The same change as a draft pull request.
        p.run("git checkout -q -- . && rm src/new.txt");
        work(p.box.project);
        const DeliveryReview review = delivery::review(p.workspace, "main");
        std::set<std::string> all;
        for (const auto& patch : review.patches) all.insert(patch.hunk.id);
        const DeliveryDraft draft = delivery::draft(p.workspace, "main", review.revision, "Change it", all, p.box.home);
        p.run("git add -A");
        const std::string differs = p.run("git --no-pager -c diff.orderFile=/dev/null diff --no-ext-diff --no-color --cached --name-status " + draft.commit);
        expect(draft.commit.size() == 40 && differs.empty(), name + ": the draft holds the files as they are: " + differs);
    }

    // Files of every kind in a draft.
    const std::vector<Kept> files = kinds_of_files();
    Repository p;
    put(p.box.project, files, false);
    p.commit("start");
    put(p.box.project, files, true);
    const DeliveryReview review = delivery::review(p.workspace, "main");
    std::set<std::string> all;
    for (const auto& patch : review.patches) all.insert(patch.hunk.id);
    const DeliveryDraft draft = delivery::draft(p.workspace, "main", review.revision, "Change it", all, p.box.home);
    p.run("git add -A");
    const std::string differs = p.run("git --no-pager diff --cached --name-status " + draft.commit);
    expect(draft.commit.size() == 40 && differs.empty(), "a draft holds files of every kind byte for byte: " + differs);
}
