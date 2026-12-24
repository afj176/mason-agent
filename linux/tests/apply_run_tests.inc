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
    wanted.insert({{"runs.sh", "#x #!/bin/sh\necho two\n"}, {"made.sh", "#x #!/bin/sh\n"}, {"made-runnable.sh", "#x #!/bin/sh\n"}, {"no-longer.sh", "#!/bin/sh\n"}});
    for (const char* time : {"once", "twice"}) {
        const background::Applied applied = run.apply();
        expect(applied.left.empty() && applied.done.size() == files.size() + 4, std::string("applied ") + time + ": every file: " + applied.words());
        expect(p.files() == wanted, std::string("applied ") + time + ", byte for byte: " + differences(wanted, p.files()));
    }
    expect((fs::status(p.box.project / "latin.txt").permissions() & fs::perms::group_read) == fs::perms::none, "a file that only you may read stays so");
    expect(p.run("git diff --cached --name-only").empty(), "nothing is staged");
}

/// Git writes a file that became a link, or a link that became a file, as two changes of one name.
static void test_background_files_and_links() {
    Repository p;
    for (const char* name : {"kept.txt", "to-link.txt", "empty.txt", "changed.txt"}) p.write(name, name == std::string("empty.txt") ? "" : numbered(9));
    p.run("ln -s kept.txt to-file && ln -s kept.txt turned && ln -s kept.txt gone && mkdir folder && ln -s ../kept.txt folder/to-folder");
    p.commit("start");
    const BackgroundRun run(p, [&](const fs::path& copy) {
        for (const char* name : {"to-link.txt", "empty.txt", "changed.txt", "to-file", "turned", "gone", "folder/to-folder"}) fs::remove(copy / name);
        for (const char* name : {"to-link.txt", "empty.txt", "changed.txt", "new"}) fs::create_symlink("kept.txt", copy / name);
        fs::create_symlink("to-link.txt", copy / "turned");
        write_file_atomic(copy / "to-file", "a file now\n");
        write_file_atomic(copy / "folder/to-folder/in.txt", "in\n");
    });
    p.write("changed.txt", numbered(9) + "mine\n");
    const auto link = [&](const char* name) {
        std::error_code failure;
        const fs::path to = fs::read_symlink(p.box.project / name, failure);
        return failure ? std::string("no link") : to.string();
    };
    for (const std::string time : {"once", "twice"}) {
        const background::Applied applied = run.apply();
        for (const char* name : {"to-link.txt", "empty.txt", "new"}) {
            expect(link(name) == "kept.txt", "applied " + time + ": " + name + " is the link that the run made of it: " + link(name) + " · " + applied.words());
        }
        expect(link("turned") == "to-link.txt", "applied " + time + ": a link leads where the run left it: " + link("turned"));
        expect(link("to-file") == "no link" && p.read("to-file") == "a file now\n", "applied " + time + ": a link that became a file is a file");
        expect(link("folder/to-folder") == "no link" && p.read("folder/to-folder/in.txt") == "in\n", "applied " + time + ": one that became a folder is a folder: " + applied.words());
        std::error_code ignored;
        expect(!fs::exists(fs::symlink_status(p.box.project / "gone", ignored)), "applied " + time + ": a link the run deleted is gone");
        expect(applied.left == std::vector<std::string>{"changed.txt changed in the project since, so its changes do not fit and nothing was changed."} && p.read("changed.txt") == numbered(9) + "mine\n",
               "applied " + time + ": only one that you changed meanwhile stays and is named: " + join(applied.left, " | "));
    }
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

/// Where a change may go in a file, and how its lines end there.
static void test_places_of_a_change() {
    const auto apply = [](const std::string& hunks, const std::string& file, bool as_found = false) {
        return patch_places::applied("diff --git a/f b/f\n--- a/f\n+++ b/f\n" + hunks, file, as_found).value_or("<no place>");
    };
    const auto is = [](const std::string& got, const std::string& wanted, const std::string& what) { expect(got == wanted, what + ": " + got); };
    const std::string change = "@@ -2,3 +2,3 @@\n a\n-b\n+B\n c\n", none = "<no place>";
    is(apply(change, "x\na\nb\nc\na\nb\nc\n", true), "x\na\nB\nc\na\nb\nc\n", "where the run made it, although the lines are there twice");
    is(apply(change, "x\na\nb\nc\na\nb\nc\n"), none, "not in a file that changed since: it could be the other place");
    is(apply(change, "new\nx\na\nb\nc\n"), "new\nx\na\nB\nc\n", "elsewhere, when it is the only place");
    is(apply(change, "new\nx\na\nb\nc\n", true), none, "a file is only as the run found it when the lines are at their place");
    is(apply(change, "x\na\nc\n"), none, "not when a line is gone");
    const std::string two = "@@ -1 +1 @@\n-one\n+ONE\n@@ -9 +9 @@\n-nine\n+NINE\n";
    is(apply(two, "zero\none\nnine\n"), "zero\nONE\nNINE\n", "two changes");
    is(apply(two, "nine\none\n"), none, "two changes that traded places");
    is(apply(two, "one\n"), none, "one of two");
    is(apply("@@ -0,0 +1 @@\n+first\n", "", true), "first\n", "an empty file");
    is(apply("@@ -0,0 +1 @@\n+first\n", "mine\n"), none, "one that is not empty any more");
    is(apply("GIT binary patch\n", "x\n"), none, "what is no text");
    is(apply("@@ -1,3 +1,4 @@\n a\n-b\n+B\n+new\n c\n", "a\r\nb\r\nc\r\nd\r\n"), "a\r\nB\r\nnew\r\nc\r\nd\r\n", "in a file whose endings the repository keeps another way");
    is(apply("@@ -1,3 +1,4 @@\n a\r\n-b\n+B\n+new\r\n c\n", "0\na\r\nb\nc\n"), "0\na\r\nB\nnew\r\nc\n", "as the run wrote them, where both are used");
    is(apply("@@ -1,2 +1,3 @@\n a\n-b\n\\ No newline at end of file\n+b\n+c\n\\ No newline at end of file\n", "0\na\nb"), "0\na\nb\nc", "a last line without an ending");
    is(apply("@@ -1,2 +1,2 @@\n a\n-b\n\\ No newline at end of file\n+B\n\\ No newline at end of file\n", "a\nb\nmine\n"), none, "which is not the last one any more");
    is(apply("@@ -1,3 +1,3 @@\n a\n-x\fy\rz\n+X\n\n", "\xEF\xBB\xBF" "0\na\nx\fy\rz\n\n"), "\xEF\xBB\xBF" "0\na\nX\n\n", "only a line feed ends a line, and a blank one may come without its space");
}

/// "top", twelve equal blocks of three lines with one of them changed, and three lines more at the top.
static std::string blocks(int changed = -1, bool more = false) {
    std::string text = std::string("top\n") + (more ? "more 1\nmore 2\nmore 3\n" : "");
    for (int i = 0; i < 12; i++) text += i == changed ? "begin\n  y\nend\n" : "begin\n  x\nend\n";
    return text;
}

/// A change among lines that are there several times goes where the run made it, or nowhere: never into another block.
static void test_equal_places() {
    const std::string block = "begin\n  x\nend\n", mine = "begin\n  x\nend\n";
    Repository p;
    for (const char* name : {"as-found.txt", "above.txt", "script.sh", "made-runnable.sh"}) p.write(name, blocks());
    p.write("two.txt", block + block);
    p.write("script.sh", "#!/bin/sh\n" + numbered(40));
    p.write("made-runnable.sh", "#!/bin/sh\n" + numbered(40));
    p.run("chmod 750 script.sh");
    p.commit("start");
    const BackgroundRun run(p, [&](const fs::path& copy) {
        for (const char* name : {"as-found.txt", "above.txt"}) write_file_atomic(copy / name, blocks(8, true));
        write_file_atomic(copy / "two.txt", block + "begin\n  y\nend\n");
        for (const char* name : {"script.sh", "made-runnable.sh"}) {
            write_file_atomic(copy / name, "#!/bin/sh\n" + numbered(40, {{35, "thirty-five"}}));
            fs::permissions(copy / name, fs::perms::owner_exec | fs::perms::group_exec | fs::perms::others_exec, fs::perm_options::add);
        }
    });
    p.write("two.txt", mine + block + block);
    p.write("above.txt", std::string("mine\nmine\nmine\n") + blocks());
    for (const char* name : {"script.sh", "made-runnable.sh"}) p.write(name, "#!/bin/sh\n# mine\n" + numbered(40));
    p.run("chmod 750 script.sh");
    const background::Applied applied = run.apply();
    const std::string since = " changed in the project since, so its changes do not fit and nothing was changed.";
    expect(applied.left == std::vector<std::string>{"above.txt" + since, "two.txt" + since}, "a change that could be another block's is not made, and the file is named: " + applied.words());
    expect(p.read("two.txt") == mine + block + block && p.read("above.txt") == "mine\nmine\nmine\n" + blocks(), "those files stay as you left them: " + p.read("two.txt"));
    expect(p.read("as-found.txt") == blocks(8, true), "in a file that is as the run found it, the changes go where they were made: " + p.read("as-found.txt"));
    // A script you changed in another place has both changes, and can still be run.
    const std::string both = "#!/bin/sh\n# mine\n" + numbered(40, {{35, "thirty-five"}});
    const auto mode = [&](const char* name) { return static_cast<unsigned>(fs::status(p.box.project / name).permissions()) & 0777U; };
    expect(p.read("script.sh") == both && p.read("made-runnable.sh") == both && mode("script.sh") == 0750 && (mode("made-runnable.sh") & 0111U) == 0111U, "scripts can still be run");

    // One change of an experiment at a time.
    Repository q;
    for (const char* name : {"a.txt", "b.txt"}) q.write(name, blocks());
    q.commit("start");
    const Experiment copy = experiments::capture(q.workspace, "try", "mason/try", (q.box.base / "copy").string());
    for (const char* name : {"a.txt", "b.txt"}) write_file_atomic(fs::path(copy.path) / name, blocks(8, true));
    expect(experiments::hunks(copy, "a.txt").size() == 2, "two changes");
    experiments::apply(copy, "a.txt", experiments::hunks(copy, "a.txt")[1].id);
    expect(q.read("a.txt") == blocks(8), "the second change alone goes into the block it was made in: " + q.read("a.txt"));
    const std::string moved = "mine\nmine\nmine\nmine\nmine\nmine\n" + blocks();
    q.write("b.txt", moved);
    std::string why;
    try { experiments::apply(copy, "b.txt", experiments::hunks(copy, "b.txt")[1].id); } catch (const Error& error) { why = error.what(); }
    expect(why == "The hunk does not fit the project as it is now, so nothing was changed." && q.read("b.txt") == moved, "where the lines have moved it could be another block, so it is not made: " + why);
    experiments::discard(copy);
}

/// Some of a file's changes, chosen in a draft pull request or taken from an experiment one at a time: the rest of the file
/// stays byte for byte, whatever its encoding and line endings.
static void test_chosen_parts() {
    struct Kind {
        std::string path, start, line;
        std::function<std::string(int)> end;
    };
    const auto lf = [](int) { return "\n"; };
    const std::vector<Kind> kinds = {
        {"crlf.txt", "", "line ", [](int) { return "\r\n"; }},
        {"feed.c", "", "a\fb\rc\u2028", lf},
        {"latin.txt", "", "l\xEFne \xE9", lf},
        {"mark.cs", "\xEF\xBB\xBF", "line ", [](int) { return "\r\n"; }},
        {"mixed.txt", "", "line ", [](int line) { return line % 3 == 0 ? "\r\n" : "\n"; }},
        {"open é.txt", "", "line ", [](int line) { return line == 40 ? "" : "\n"; }},
        {"run.sh", "#!/bin/sh\n", "# ", lf},
        {"~blocks.txt", "", "", nullptr},
    };
    const auto text = [&](const Kind& kind, bool first, bool second) {
        if (!kind.end) return blocks(second ? 8 : -1, first);
        std::string made = kind.start;
        for (int i = 1; i <= 40; i++) {
            if (i == 5 && first) made += kind.line + "five" + kind.end(i) + "and more" + kind.end(i);
            else made += (i == 38 && second ? "thirty-eight" : kind.line + std::to_string(i)) + kind.end(i);
        }
        return made;
    };
    const auto put_all = [&](Repository& p, bool first, bool second) {
        for (const Kind& kind : kinds) p.write(kind.path, text(kind, first, second));
        p.run("chmod +x run.sh");
    };
    for (const int chosen : {1, 2, 3}) {
        const std::string name = chosen == 1 ? "the first changes" : chosen == 2 ? "the second ones" : "both";
        Repository p;
        put_all(p, false, false);
        p.commit("start");
        put_all(p, true, true);
        const DeliveryReview review = delivery::review(p.workspace, "main");
        std::set<std::string> ids;
        for (size_t i = 0; i < review.patches.size(); i++) {
            if (chosen & (i % 2 == 0 ? 1 : 2)) ids.insert(review.patches[i].hunk.id);
        }
        expect(review.patches.size() == kinds.size() * 2, "two changes in each file");
        const DeliveryDraft draft = delivery::draft(p.workspace, "main", review.revision, "Some of it", ids, p.box.home);
        put_all(p, chosen & 1, chosen & 2);
        p.run("git add -A");
        const std::string differs = p.run("git -c core.quotepath=false --no-pager diff --cached --name-status " + draft.commit);
        expect(draft.commit.size() == 40 && differs.empty(), "a draft of " + name + " holds them and nothing else: " + differs);
    }
    Repository p;
    put_all(p, false, false);
    p.commit("start");
    const Experiment copy = experiments::capture(p.workspace, "try", "mason/try", (p.box.base / "copy").string());
    for (const Kind& kind : kinds) write_file_atomic(fs::path(copy.path) / kind.path, text(kind, true, true));
    fs::permissions(fs::path(copy.path) / "run.sh", fs::perms::owner_exec | fs::perms::group_exec | fs::perms::others_exec, fs::perm_options::add);
    for (const Kind& kind : kinds) {
        experiments::apply(copy, kind.path, experiments::hunks(copy, kind.path)[1].id);
        expect(p.read(kind.path) == text(kind, false, true), kind.path + ": the second change alone");
        experiments::apply(copy, kind.path, experiments::hunks(copy, kind.path)[0].id);
        expect(p.read(kind.path) == text(kind, true, true), kind.path + ": and then the first");
    }
    expect(p.files().at("run.sh").rfind("#x ", 0) == 0, "a script can still be run");
    experiments::discard(copy);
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
        const std::map<std::string, std::string> wanted = {{"src/a.txt", change(change(mine, "6", "six"), "35", "thirty-five")}, {"src/new.txt", "new \n\n"}, {"tool.sh", "#x #!/bin/sh\n"}};
        expect(applied.left.empty() && p.files() == wanted, name + ": the run's changes go where they belong: " + differences(wanted, p.files()) + " · " + applied.words());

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
