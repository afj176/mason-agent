// Every schedule stands on its own (docs/design/review-fixes.md §17): its time is saved before it runs, one whose project
// folder is gone waits for its next time, and any of them can be switched off.

static void test_schedules_alone() {
    setenv("TZ", "UTC", 1);
    tzset();
    Sandbox box;
    const fs::path shop = box.project / "shop", away = box.project / "away", moved = box.project / "away for now", blog = box.project / "blog";
    for (const fs::path& folder : {shop, away, blog}) fs::create_directories(folder);
    // Stands in for the worker: it notes what was saved about its schedule when it started, and ends.
    const fs::path program = box.project / "worker";
    write_file_atomic(program, "#!/bin/sh\ncp " + (box.home / "schedules.json").string() + " " + (box.project / "saved-$$").string() + "\n");
    fs::permissions(program, fs::perms::owner_all);
    const ModelEndpoint endpoint{"http://127.0.0.1:1/", "stand-in", ""};
    const std::time_t noon = 1764332400;  // 12:20 UTC
    const auto hourly = [&](const std::string& name, const fs::path& folder) {
        Schedule made;
        made.name = name;
        made.workspace = folder.string();
        made.prompt = "Look around";
        made.endpoint = endpoint;
        made.cadence = Schedule::Cadence::Hourly;
        made.minute = 15;
        made.created = noon - 3 * 3600;
        return made;
    };
    schedules::save({hourly("tidy", shop), hourly("report", away), hourly("tests", blog)}, box.home);
    fs::rename(away, moved);
    const auto named = [&](const std::string& name) {
        for (const Schedule& item : schedules::load(box.home)) if (item.name == name) return item;
        throw Error("no " + name);
    };
    // What mason --run-due and the app do: everything that is due, one after another.
    const auto run_due = [&](std::time_t now) {
        std::map<std::string, std::string> said;
        for (const Schedule& item : schedules::due(schedules::load(box.home), now)) {
            const std::string outcome = schedules::start(item, box.home, program.string(), true, now);
            if (!outcome.empty()) said[item.name] = outcome;
        }
        return said;
    };
    std::map<std::string, std::string> said = run_due(noon);
    CHECK(said.size() == 3 && starts_with(said["tidy"], "Started") && starts_with(said["tests"], "Started") && said["report"] == "Project folder not found");
    CHECK(named("tidy").last_run == noon && named("report").last_run == noon && !named("tidy").last_session.empty() && named("report").last_session.empty());
    CHECK(run_due(noon + 60).empty() && run_due(noon + 1800).empty());  // none starts again before its next time
    // Its time was saved when the worker started.
    for (int tries = 0; tries < 100; tries++) {
        int copies = 0;
        for (const auto& entry : fs::directory_iterator(box.project)) copies += starts_with(entry.path().filename().string(), "saved-") ? 1 : 0;
        if (copies >= 2) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
    }
    int copies = 0;
    for (const auto& entry : fs::directory_iterator(box.project)) {
        if (!starts_with(entry.path().filename().string(), "saved-")) continue;
        copies++;
        const json kept = json::parse(read_file(entry.path()), nullptr, false);
        CHECK(kept.is_array() && kept[0].value("lastRun", "") == "2025-11-28T12:20:00Z");
    }
    CHECK(copies == 2);

    // What the list says, and every one can still be changed.
    const auto command_at = [&](std::time_t now, const std::string& text) { return schedules::command(text, box.home, shop.string(), endpoint, now); };
    const auto command = [&](const std::string& text) { return command_at(noon, text); };
    const std::vector<std::string> lines = split(command(""), '\n');
    CHECK(lines.size() == 9 && starts_with(lines[3], "report") && lines[3].find("next ") != std::string::npos && lines[5] == "    Project folder not found" && lines[2].find("Started") != std::string::npos);
    CHECK(command("off tidy") == "tidy is off." && !named("tidy").enabled && command("off report") == "report is off." && !named("report").enabled);
    CHECK(command("on tidy") == "tidy is on." && command("on report") == "report is on." && named("report").enabled);
    CHECK(starts_with(command("add extra daily 09:00 -- Read the news"), "Scheduled extra") && command("remove extra") == "Removed extra." && schedules::load(box.home).size() == 3);
    CHECK_THROWS(schedules::command("add nowhere daily 09:00 -- Look", box.home, away.string(), endpoint, noon));  // a new one needs a folder that is there

    // The drive is back: it runs at its next time, not at once.
    fs::rename(moved, away);
    CHECK(run_due(noon + 1860).empty() && command("").find("· Project folder not found") != std::string::npos);
    said = run_due(noon + 3600);
    CHECK(said.size() == 3 && starts_with(said["report"], "Started"));

    // The app and mason --run-due check in the same minute: each run starts once.
    std::mutex lock;
    std::vector<std::string> started;
    std::vector<std::thread> threads;
    for (int i = 0; i < 6; i++) {
        threads.emplace_back([&] {
            const std::map<std::string, std::string> mine = run_due(noon + 2 * 3600);
            const std::lock_guard<std::mutex> guard(lock);
            for (const auto& [name, outcome] : mine) started.push_back(name + " " + outcome.substr(0, 7));
        });
    }
    for (std::thread& each : threads) each.join();
    std::sort(started.begin(), started.end());
    CHECK((started == std::vector<std::string>{"report Started", "tests Started", "tidy Started"}));

    // Seen as due, and switched off or removed before it could start.
    const std::time_t later = noon + 3 * 3600;
    const std::vector<Schedule> due = schedules::due(schedules::load(box.home), later);
    CHECK(due.size() == 3);
    command_at(later, "off tidy");
    command_at(later, "remove tests");
    CHECK(schedules::start(due[0], box.home, program.string(), true, later).empty() && schedules::start(due[2], box.home, program.string(), true, later).empty() && !named("tidy").enabled && schedules::load(box.home).size() == 2);
    CHECK(starts_with(schedules::start(named("tidy"), box.home, program.string()), "Started") && !named("tidy").enabled);  // the user asked for it

    // A time that can't be saved: better no run than one every minute.
    fs::permissions(box.home, fs::perms::owner_read | fs::perms::owner_exec);
    said = run_due(noon + 4 * 3600);
    fs::permissions(box.home, fs::perms::owner_all);
    CHECK(said.size() == 1 && starts_with(said["report"], "Not started: its time could not be saved.") && named("report").last_run == noon + 2 * 3600);
}

// A list that can't be read is never written over: what it holds would be lost.
static void test_unreadable_schedules() {
    Sandbox box;
    const fs::path file = box.home / "schedules.json";
    const ModelEndpoint endpoint{"http://127.0.0.1:1/", "stand-in", ""};
    const auto said = [&](const std::string& text) {
        try {
            return schedules::command(text, box.home, box.project.string(), endpoint);
        } catch (const std::exception& error) {
            return std::string(error.what());
        }
    };
    write_file_atomic(file, "\n");
    CHECK(starts_with(said(""), "No schedules.") && starts_with(said("add tidy hourly :15 -- Look around"), "Scheduled tidy"));
    const std::string good = read_file(file);
    for (const std::string& bad : {good.substr(0, good.size() / 2), std::string("{}"), good.substr(0, good.rfind(']')) + ", 7]", std::string(R"([{"name": "tidy", "hour": "nine"}])")}) {
        write_file_atomic(file, bad);
        CHECK(said("") == "The list of schedules could not be read: schedules.json.");
        for (const char* change : {"add more hourly :15 -- Look around", "on tidy", "off tidy", "remove tidy"}) CHECK(said(change) == "The list of schedules could not be read: schedules.json. Nothing was changed.");
        CHECK(read_file(file) == bad && schedules::load(box.home).empty());
    }
    write_file_atomic(file, good);
    CHECK(said("off tidy") == "tidy is off.");
}
