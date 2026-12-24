// What two lines typed in the terminal mean: /export with a name and the word "sanitized", and /new.

void test_export_line() {
    struct Line {
        const char *typed, *file;
        bool sanitize;
    };
    const Line lines[] = {
        {"session.json", "session.json", false},
        {"session.json sanitized", "session.json", true},
        {"My chat of today.json sanitized", "My chat of today.json", true},  // a name with spaces
        {"  ~/My chat.json   Sanitized ", "~/My chat.json", true},
        {"sanitized My chat.json", "My chat.json", true},
        {"My chat of today.json", "My chat of today.json", false},
        {"my sanitized chat.json", "my sanitized chat.json", false},
        {"sanitized.json", "sanitized.json", false},
        {"sanitized", "", true},  // no name: never a file with everything in it
        {"", "", false},
    };
    for (const Line& line : lines) {
        const transfer::ExportLine read = transfer::export_line(line.typed);
        const bool right = read.file == line.file && read.sanitize == line.sanitize;
        CHECK(right);
        if (!right) std::cerr << "    /export " << line.typed << "\n";
    }
}

void test_session_after_another() {
    using access_tools::Level;
    Sandbox box;
    SessionStore store(box.home);
    const std::string project = box.project.string();
    const auto after = [&](const Session& before) {
        Session next = store.create(project);
        access_tools::start_after(before, next, box.home);
        return next;
    };
    for (const keep::Mode chosen : {keep::Mode::Review, keep::Mode::Keep}) {
        keep::save_defaults(box.home, {chosen, false});
        for (const Level level : {Level::Plan, Level::Ask, Level::Edits, Level::Auto, Level::Full}) {
            Session before = store.create(project);
            access_tools::start(before, box.home);
            access_tools::apply(before, level);
            access_tools::set_review_when_done(before, chosen != keep::Mode::Review);
            const Session next = after(before);
            // The level goes on, but for Full access. The rest is as Settings says, whatever the session before had.
            CHECK(access_tools::level_of(next) == (level == Level::Full ? Level::Ask : level) && next.changes_mode == keep::key(chosen) && keep::mode_of(next, box.home) == chosen);
        }
    }
    // Plan picked in a session at Full access: the next one plans, and what comes after Plan asks.
    Session before = store.create(project);
    access_tools::apply(before, Level::Full);
    access_tools::apply(before, Level::Plan);
    const Session next = after(before);
    CHECK(access_tools::level_of(next) == Level::Plan && next.permission == Permission::ReviewEdits);
}
