// docs/design/review-fixes.md §13 and §24: a file saved while its approval card is open, apply_patch (a hunk without
// context, line endings, several sections for one file), and a background run whose changes no longer all fit.

/// A run that asks before each edit. The user does `saved` while the first card is open, then allows it. Returns what
/// the model was told after each step.
static std::vector<std::string> waited(Repository& project, const std::function<void()>& saved, const std::vector<ModelReply>& steps) {
    project.session.permission = Permission::ReviewEdits;
    ScriptedModel model;
    model.replies.assign(steps.begin(), steps.end());
    model.replies.push_back(say("The edit is ready now."));
    bool open = true;
    const auto answer = [&](const ApprovalRequest&) {
        if (open) saved();
        open = false;
        return true;
    };
    Agent(project.store, model, answer, [](const AgentEvent&) {}).run(project.session, "Change a.txt");
    std::vector<std::string> told;
    for (size_t i = 1; i < model.seen.size(); i++) told.push_back(model.seen[i].back().content);
    return told;
}

static void test_saved_while_waiting() {
    const std::string words = " changed while the edit was waiting for approval, so nothing was written.";
    const auto start = [](Repository& p) {
        p.write("a.txt", "one\ntwo\n");
        p.write("b.txt", "bee\n");
    };
    const ModelReply read = call("read_file", {{"path", "a.txt"}});
    const std::vector<std::pair<std::string, ModelReply>> tools = {
        {"edit_file", call("edit_file", {{"path", "a.txt"}, {"old_text", "one"}, {"new_text", "ONE"}})},
        {"edits", call("edit_file", {{"path", "a.txt"}, {"edits", {{{"old_text", "one"}, {"new_text", "ONE"}}, {{"old_text", "two"}, {"new_text", "TWO"}}}}})},
        {"write_file", call("write_file", {{"path", "a.txt"}, {"content", "ONE\n"}})},
        {"apply_patch", call("apply_patch", {{"input", "*** Begin Patch\n*** Update File: b.txt\n-bee\n+BEE\n*** Update File: a.txt\n-one\n+ONE\n*** End Patch"}})},
    };
    for (const auto& [name, step] : tools) {
        Repository p(false);
        start(p);
        const std::vector<std::string> told = waited(p, [&] { p.write("a.txt", "one\ntwo\nmine\n"); }, {read, step, call("edit_file", {{"path", "a.txt"}, {"old_text", "mine"}, {"new_text", "mine too"}})});
        expect(told.size() == 3 && told[1].find("a.txt" + words + " Its current text:\n1\tone\n2\ttwo\n3\tmine\nMake your change against this text.") != std::string::npos, name + ": the model is told, with the current text: " + join(told, " | "));
        expect(p.read("a.txt") == "one\ntwo\nmine too\n" && p.read("b.txt") == "bee\n", name + ": your version stays, nothing else is written, and the next edit works on it: " + p.read("a.txt") + p.read("b.txt"));
        Agent::undo_latest(p.session, p.store);
        expect(p.read("a.txt") == "one\ntwo\nmine\n", name + ": Undo brings back your version, not the older text: " + p.read("a.txt"));
    }
    // The run had changed the file before: what it does after your version is a change of its own, and Undo says so.
    Repository later(false);
    start(later);
    later.session.permission = Permission::ReviewEdits;
    {
        ScriptedModel model;
        const auto edit = [](const std::string& from, const std::string& to) { return call("edit_file", {{"path", "a.txt"}, {"old_text", from}, {"new_text", to}}); };
        model.replies = {read, edit("one", "ONE"), edit("two", "TWO"), edit("mine", "mine too"), say("The edit is ready now.")};
        size_t cards = 0;
        const auto answer = [&](const ApprovalRequest&) {
            if (++cards == 2) later.write("a.txt", "ONE\ntwo\nmine\n");
            return true;
        };
        Agent(later.store, model, answer, [](const AgentEvent&) {}).run(later.session, "Change a.txt");
        expect(cards == 3 && later.read("a.txt") == "ONE\ntwo\nmine too\n", "the second card's edit is not made, and the third one's is: " + later.read("a.txt"));
        const std::optional<UndoResult> undone = Agent::undo_latest(later.session, later.store);
        expect(undone && undone->saved == "a.txt went back to the version you saved during the run." && later.read("a.txt") == "ONE\ntwo\nmine\n", "Undo goes back to the version you saved while the second card was open: " + later.read("a.txt"));
    }
    Repository appeared(false), gone(false), untouched(false), lengthy(false);
    std::vector<std::string> told = waited(appeared, [&] { appeared.write("new.txt", "yours\n"); }, {call("write_file", {{"path", "new.txt"}, {"content", "model\n"}})});
    expect(appeared.read("new.txt") == "yours\n" && !told.empty() && told.back().find("new.txt" + words + " Its current text:\n1\tyours\n") != std::string::npos, "a file that appeared while the card for creating it was open stays: " + join(told, " | "));
    start(gone);
    told = waited(gone, [&] { fs::remove(gone.box.project / "a.txt"); }, {read, tools[0].second});
    expect(gone.read("a.txt") == "<none>" && told.back().find("a.txt" + words) != std::string::npos && told.back().find("current text") == std::string::npos && gone.session.turns.back().changes.empty(), "a file deleted while its card was open is not written again: " + told.back());
    start(untouched);
    told = waited(untouched, [] {}, {read, tools[0].second});
    expect(untouched.read("a.txt") == "ONE\ntwo\n", "an approved edit of a file nobody touched is written: " + told.back());
    std::string text;
    for (int i = 1; i <= 400; i++) text += "line " + std::to_string(i) + "\n";
    lengthy.write("a.txt", text);
    told = waited(lengthy, [&] { lengthy.write("a.txt", replace_all(text, "line 300\n", "line 300 by me\n")); }, {read, call("edit_file", {{"path", "a.txt"}, {"old_text", "line 5\n"}, {"new_text", "five\n"}})});
    expect(told.back().find("a.txt" + words + " The current text where it changed:\n297\tline 297\n") != std::string::npos && told.back().find("300\tline 300 by me") != std::string::npos && told.back().size() < 1000, "of a long file the model gets the part that changed: " + told.back());
}

static void test_patches() {
    const auto apply = [](const std::string& text, const std::string& hunks) { return patch::apply(text, patch::parse("*** Begin Patch\n*** Update File: f\n" + hunks + "\n*** End Patch")[0].hunks, "f"); };
    const auto same = [](const std::string& found, const std::string& wanted, const std::string& what) { expect(found == wanted, what + ": " + json(found).dump()); };
    same(apply("one\ntwo\n", "+three"), "one\ntwo\nthree\n", "a hunk with only added lines goes to the end of the file");
    same(apply("one\ntwo\n", "@@\n+three\n+four"), "one\ntwo\nthree\nfour\n", "the same after an empty @@ line");
    same(apply("one\ntwo\n", "-one\n+ONE\n@@\n+three"), "ONE\ntwo\nthree\n", "the same when another hunk comes first");
    same(apply("one\ntwo", "+three"), "one\ntwo\nthree", "a file without a final newline stays without one");
    same(apply("", "+one"), "one\n", "an empty file gets its first line");
    same(apply("def a():\n  1\ndef b():\n  2\n", "@@ def a():\n+  0"), "def a():\n  0\n  1\ndef b():\n  2\n", "an added line goes below the place its @@ line names");
    std::string missing;
    try { missing = apply("one\n", "@@ def zzz():\n+two"); } catch (const Error& error) { missing = error.what(); }
    expect(starts_with(missing, "Hunk 1 of f does not match the file. Its lines were:\n  @@ def zzz():\n"), "an @@ line that is nowhere in the file is an error, not a guess: " + missing);
    same(apply("one\r\ntwo\nthree\nfour\n", "-two\n+TWO"), "one\r\nTWO\nthree\nfour\n", "one stray CRLF does not convert the file");
    same(apply("one\r\ntwo\r\nthree\r\n", " one\n-two\n+TWO\n+more"), "one\r\nTWO\r\nmore\r\nthree\r\n", "a CRLF file stays CRLF");
    same(apply("one\r\ntwo\r\nthree\nfour\r\n", " two\n three\n+more\n four"), "one\r\ntwo\r\nthree\nmore\r\nfour\r\n", "every line keeps its own ending, and an added one takes the usual one");
    same(apply("one  \ntwo\n", " one\n-two\n+TWO"), "one  \nTWO\n", "a kept line keeps its trailing spaces");

    Repository p(false);
    const auto patch = [&](const std::string& sections) {
        ScriptedModel model;
        model.replies = {call("apply_patch", {{"input", "*** Begin Patch\n" + sections + "\n*** End Patch"}}), say("The patch is applied now.")};
        Agent(p.store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(p.session, "Apply the patch");
        return model.seen.back().back().content;
    };
    const std::string text = "one\r\ntwo\r\nthree\r\nfour\r\n";
    p.write("a.txt", text);
    std::string said = patch("*** Update File: a.txt\n-one\n+ONE\n*** Add File: n.txt\n+first\n*** Update File: a.txt\n ONE\n-two\n+TWO\n*** Update File: n.txt\n first\n+second");
    expect(p.read("a.txt") == "ONE\r\nTWO\r\nthree\r\nfour\r\n" && p.read("n.txt") == "first\nsecond\n", "two sections for one file are applied in order, the second on what the first left: " + json(p.read("a.txt")).dump() + " · " + said);
    expect(p.changed() == std::vector<std::string>{"a.txt", "n.txt"} && p.session.turns.back().changes[0].before == text, "and count as one change to the file");
    Agent::undo_latest(p.session, p.store);
    expect(p.read("a.txt") == text && p.read("n.txt") == "<none>", "Undo puts back what was there before both");
    said = patch("*** Update File: a.txt\n-one\n+ONE\n*** Update File: a.txt\n-nowhere\n+x");
    expect(p.read("a.txt") == text && said.find("Hunk 1 of a.txt does not match the file.") != std::string::npos, "when a later section does not fit, the file stays as it was: " + said);
    said = patch("*** Update File: a.txt\n*** Move to: b.txt\n-one\n+ONE\n*** Update File: b.txt\n-two\n+TWO\n*** Add File: a.txt\n+new");
    expect(p.read("b.txt") == "ONE\r\nTWO\r\nthree\r\nfour\r\n" && p.read("a.txt") == "new\n", "a section may follow a moved file, and a new one take its place: " + json(p.read("b.txt")).dump() + " · " + said);
    said = patch("*** Update File: a.txt\n-new\n+newer\n*** Update File: a.txt\n-newer\n+new");
    expect(p.read("a.txt") == "new\n" && said.find("The patch changes nothing.") != std::string::npos, "sections that cancel each other change nothing, and the model is told: " + said);
}

/// A patch whose later file can't be written: the model hears which ones were, and only those count as changed.
static void test_partly_written_patch() {
    Repository p(false);
    const auto patch = [&](const std::string& sections) {
        ScriptedModel model;
        model.replies = {call("apply_patch", {{"input", "*** Begin Patch\n" + sections + "\n*** End Patch"}}), say("The patch is applied now.")};
        Agent(p.store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(p.session, "Apply the patch");
        return model.seen.back().back().content;
    };
    p.write("a.txt", "one\n");
    p.write("move.txt", "kept\n");
    p.write("old", "file\n");
    std::string said = patch("*** Update File: a.txt\n-one\n+ONE\n*** Add File: a.txt/in.txt\n+x\n*** Add File: c.txt\n+c");
    expect(p.read("a.txt") == "ONE\n" && p.read("c.txt") == "<none>", "the files before it are written, the ones after it are not");
    expect(said.find("a.txt/in.txt could not be written: ") != std::string::npos && said.find("\nNot changed: a.txt/in.txt, c.txt.\nChanged before that:\nEdited a.txt (+1 −1).") != std::string::npos && said.find(p.workspace.root()) == std::string::npos, "the model hears which is which: " + said);
    expect(p.changed() == std::vector<std::string>{"a.txt"}, "only what was written is on the card: " + join(p.changed(), ", "));
    Agent::undo_latest(p.session, p.store);
    expect(p.read("a.txt") == "one\n", "and Undo takes that back");

    said = patch("*** Update File: move.txt\n*** Move to: a.txt/moved.txt\n-kept\n+KEPT");
    expect(p.read("move.txt") == "kept\n" && p.changed().empty() && said.find("a.txt/moved.txt could not be written: ") != std::string::npos && said.find("\nNothing was changed.") != std::string::npos, "a file that can't be written at its new place stays at the old one: " + said);
    said = patch("*** Update File: a.txt\n-one\n+ONE\n*** Add File: big.txt\n+" + std::string(Workspace::kMaxFileBytes, 'x'));
    expect(p.read("a.txt") == "one\n" && said.find("big.txt would be larger than 2 MiB. Nothing was changed.") != std::string::npos, "a file that would be too large is known before the first is written: " + said.substr(0, 200));
    said = patch("*** Add File: old/in.txt\n+x\n*** Delete File: old");
    expect(p.read("old/in.txt") == "x\n", "a folder takes the place of a file the patch deletes: " + said);

    if (::geteuid() == 0) return;  // Root may write everywhere.
    p.write("closed/x.txt", "x\n");
    fs::permissions(p.box.project / "closed", fs::perms::owner_read | fs::perms::owner_exec);
    said = patch("*** Update File: a.txt\n-one\n+ONE\n*** Delete File: closed/x.txt");
    const std::string alone = patch("*** Update File: closed/x.txt\n-x\n+X");
    fs::permissions(p.box.project / "closed", fs::perms::owner_all);
    expect(p.read("closed/x.txt") == "x\n" && said.find("closed/x.txt could not be deleted: Permission denied.\nNot changed: closed/x.txt.\nChanged before that:\nEdited a.txt") != std::string::npos, "a file that can't be deleted is not said to be gone: " + said);
    expect(alone.find("closed/x.txt could not be written: Permission denied.\nNothing was changed.") != std::string::npos, "nor one that can't be written to be changed: " + alone);
}

/// edit_file and the line endings of the file it changes: a CRLF is never taken apart, and new lines end as the others do.
static void test_edits_keep_line_endings() {
    const auto same = [](const std::string& text, const std::string& old_text, const std::string& new_text, const std::string& wanted, const std::string& what) {
        const edits::Found found = edits::find(text, old_text);
        const std::string now = found.matches.size() == 1 ? edits::apply(text, found, new_text, false) : std::to_string(found.matches.size()) + " places";
        expect(now == wanted, what + ": " + json(now).dump());
    };
    const std::string text = "one\r\ntwo\r\nthree\r\n";
    same(text, "\ntwo", "\nTWO", "one\r\nTWO\r\nthree\r\n", "a bare line break first");
    same(text, "\ntwo", "\nTWO\nmore", "one\r\nTWO\r\nmore\r\nthree\r\n", "and a new line");
    same(text, "\ntwo\nthree", "\nTWO\nTHREE", "one\r\nTWO\r\nTHREE\r\n", "with a line break in it as well");
    same(text, "\ntwo", "", "one\r\nthree\r\n", "the line goes with its break");
    same(text, "two\n", "TWO\n", "one\r\nTWO\r\nthree\r\n", "a bare line break last");
    same(text, "two\n", "", "one\r\nthree\r\n", "the line goes with its break then too");
    same(text, "\r\ntwo", "\r\nTWO", "one\r\nTWO\r\nthree\r\n", "written as the file has it");
    same(text, "\ntwo", " two", "one two\r\nthree\r\n", "two lines become one");
    same("one\n\ntwo\r\nthree\r\n", "\ntwo", "\nTWO", "one\n\nTWO\r\nthree\r\n", "in a file with both kinds, at a line break without a CR");
    same("one\r\ntwo\nthree\n", "three", "THREE\nmore", "one\r\ntwo\nTHREE\nmore\n", "one stray CRLF does not give new lines a CR");
    same("one\ntwo\nthree\n", "two", "TWO\r\nmore", "one\nTWO\nmore\nthree\n", "nor does the model's own text");
    same("one\ntwo\nthree\n", "one\r\ntwo\r\n", "ONE\r\nTWO\r\n", "ONE\nTWO\nthree\n", "nor what it takes for the file's");
    same("a\rb\ntwo\n", "two", "TWO", "a\rb\nTWO\n", "a CR that stands alone stays");
    edits::Found all = edits::find("a\r\nx\r\nb\r\nx\r\n", "\nx");
    expect(all.matches.size() == 2 && edits::apply("a\r\nx\r\nb\r\nx\r\n", all, "\ny", true) == "a\r\ny\r\nb\r\ny\r\n", "every place of several");
}

/// The question for a long edit says how much it leaves out, in the app and in the terminal, which has less room.
static void test_long_edit_questions() {
    const auto lines = [](int count, const std::string& word = "line") {
        std::string text;
        for (int i = 1; i <= count; i++) text += word + " " + std::to_string(i) + "\n";
        return text;
    };
    const auto asked = [](const ModelReply& step, const std::map<std::string, std::string>& files = {}) {
        Repository p(false);
        for (const auto& [path, text] : files) p.write(path, text);
        p.session.permission = Permission::ReviewEdits;
        ScriptedModel model;
        for (const auto& [path, text] : files) model.replies.push_back(call("read_file", {{"path", path}}));
        model.replies.push_back(step);
        model.replies.push_back(say("All right, nothing is changed."));
        std::vector<std::string> rows;
        Agent(p.store, model, [&](const ApprovalRequest& request) { rows = split(request.detail, '\n'); return false; }, [](const AgentEvent&) {}).run(p.session, "Change the files");
        return rows.empty() ? std::vector<std::string>{"<nothing asked>"} : rows;
    };
    std::vector<std::string> rows = asked(call("write_file", {{"path", "a.txt"}, {"content", lines(300)}}));
    expect(rows.size() == 61 && rows.front() == "+ line 1" && rows[59] == "+ line 60" && rows.back() == "… 240 more changed lines", "the first 60 lines, and how many more there are: " + rows.back());
    expect(asked(call("write_file", {{"path", "a.txt"}, {"content", lines(61)}})).back() == "… 1 more changed line", "one more");
    expect(asked(call("write_file", {{"path", "a.txt"}, {"content", lines(60)}})).back() == "+ line 60", "nothing is missing, so nothing is said");
    rows = asked(call("edit_file", {{"path", "a.txt"}, {"old_text", "one\n"}, {"new_text", lines(100)}}), {{"a.txt", "one\ntwo\n"}});
    expect(rows.front() == "- one" && rows.back() == "… 41 more changed lines", "an edit: " + rows.back());
    rows = asked(call("edit_file", {{"path", "a.txt"}, {"edits", {{{"old_text", "one\n"}, {"new_text", lines(50)}}, {{"old_text", "two\n"}, {"new_text", lines(50, "more")}}}}}), {{"a.txt", "one\ntwo\n"}});
    expect(rows.back() == "… 42 more changed lines", "several edits: " + rows.back());

    // Every file of a patch is named, also when there is no room left for its lines.
    std::string sections;
    for (int file = 1; file <= 5; file++) sections += "*** Add File: " + std::to_string(file) + ".txt\n+" + replace_all(trim(lines(50)), "\n", "\n+") + "\n";
    rows = asked(call("apply_patch", {{"input", "*** Begin Patch\n" + sections + "*** Delete File: old.txt\n*** End Patch"}}), {{"old.txt", "old\n"}});
    std::string words;
    for (const std::string& row : rows) {
        if (!starts_with(row, "+ ")) words += row + "|";
    }
    expect(words == "Create 1.txt|… 10 more changed lines|Create 2.txt|… 10 more changed lines|Create 3.txt|… 12 more changed lines|Create 4.txt|… 50 more changed lines|Create 5.txt|… 50 more changed lines|Delete old.txt|… 1 more changed line|",
           "a patch of many files: " + words);

    // Where there is less room it is cut once more.
    const std::vector<std::string> longer = split(edits::question(std::nullopt, lines(300)), '\n');
    expect(edits::cut(longer, 40).size() == 41 && edits::cut(longer, 40)[39] == "+ line 40" && edits::cut(longer, 40).back() == "… 260 more changed lines", "the numbers add up: " + edits::cut(longer, 40).back());
    expect(edits::cut(longer, 60) == longer && edits::cut(longer, 100) == longer, "with room for all of it nothing changes");
    const std::vector<std::string> small = split(edits::question({{"Edit a.txt", "one\n", lines(3)}, {"Create b.txt", std::nullopt, "x\n"}, {"Delete c.txt", "c\n", std::nullopt}}), '\n');
    expect(small == std::vector<std::string>{"Edit a.txt", "- one", "+ line 1", "+ line 2", "+ line 3", "Create b.txt", "+ x", "Delete c.txt", "- c"}, "a small patch: " + join(small, "|"));
    expect(edits::cut(small, 4).back() == "… 3 more changed lines and 2 more files" && edits::cut(small, 7).back() == "… 1 more changed line and 1 more file" && edits::cut(small, 8).back() == "… 1 more changed line", "files that are not named are counted too: " + edits::cut(small, 4).back());
    expect(edits::question("… 5 more changed lines\n", lines(60)).find("… 1 more changed line") != std::string::npos, "a line of the file that reads like Mason's counts as one line");
}

/// Applying a background run: a file is written only when all its changes fit, and the others go on.
static void test_background_files_whole() {
    const auto lines = [](const std::map<int, std::string>& changed) {
        std::string text;
        for (int i = 1; i <= 60; i++) text += (changed.count(i) ? changed.at(i) : "line " + std::to_string(i)) + "\n";
        return text;
    };
    const auto blocks = [](const std::set<int>& changed) {
        std::string text;
        for (int i = 0; i < 20; i++) text += std::string("x {\n  ") + (changed.count(i) ? "z" : "y") + "\n}\n";
        return text;
    };
    Repository p;
    p.write("a.txt", lines({}));
    p.write("b.txt", lines({}));
    p.write("same.txt", blocks({}));
    p.write("gone.txt", "gone\n");
    p.commit("start");
    const std::string id = background::start("/bin/true", p.workspace, "Change two places", {"http://127.0.0.1:1", "m", ""}, Permission::WorkspaceEdits, p.box.home);
    const fs::path copy = background::task(id, p.box.home)->run_in;
    ScriptedModel model;
    model.replies = {say("Both places are changed.")};
    model.on_request = [&](size_t) {
        write_file_atomic(copy / "a.txt", lines({{5, "five by the run"}, {50, "fifty by the run"}}));
        write_file_atomic(copy / "b.txt", lines({{5, "five by the run"}, {50, "fifty by the run"}}));
        write_file_atomic(copy / "same.txt", blocks({4, 15}));
        write_file_atomic(copy / "new.txt", "new\n");
        fs::remove(copy / "gone.txt");
    };
    expect(background::work(id, p.box.home, &model) == 0, "the run ends");
    // The user goes on working in the project: the second change to a.txt no longer fits.
    p.write("a.txt", lines({{50, "fifty by me"}}));
    p.write("b.txt", "a line of mine\r\n" + lines({}));
    const background::Applied applied = background::apply(id, {}, p.box.home);
    expect(p.read("a.txt") == lines({{50, "fifty by me"}}), "a file with one change that does not fit stays exactly as it was: " + p.read("a.txt").substr(0, 60));
    expect(applied.left == std::vector<std::string>{"a.txt changed in the project since, so its changes do not fit and nothing was changed."}, "and it is named: " + join(applied.left, " | "));
    expect(applied.done == std::vector<std::string>{"b.txt", "gone.txt", "new.txt", "same.txt"} && p.read("b.txt") == "a line of mine\r\n" + lines({{5, "five by the run"}, {50, "fifty by the run"}}) && p.read("gone.txt") == "<none>" && p.read("new.txt") == "new\n",
           "the other files are applied whole, also where lines moved: " + join(applied.done, ", "));
    expect(p.read("same.txt") == blocks({4, 15}), "changes among repeated lines go where the run made them");
    expect(applied.words() == "Applied 4 files to this project: b.txt, gone.txt, new.txt, same.txt.\nNot applied: a.txt changed in the project since, so its changes do not fit and nothing was changed.", "in these words: " + applied.words());
    expect(background::applied(id, p.box.home) == applied.done, "and only those count as applied");
}
