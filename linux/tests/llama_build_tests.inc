// After a llama.cpp build has served a reply, the ones it replaces are removed, and nothing else is
// (docs/design/review-fixes.md §21). Everything here happens in data folders of its own.

static void test_replaced_builds() {
    Sandbox box;
    const auto data = [&](const std::string& name) {
        setenv("MASON_DATA_HOME", (box.base / name).c_str(), 1);
        fs::create_directories(llama::managed_folder());
    };
    const auto build = [](const std::string& name) { return fake_program(llama::managed_folder() / name / "bin" / "llama-server", "exit 0\n").string(); };
    // They are moved aside at once, and deleted beside the start.
    const auto left = [] {
        std::string names;
        for (int wait = 0; wait < 200; wait++) {
            std::set<std::string> there;
            for (const auto& entry : fs::directory_iterator(llama::managed_folder())) there.insert(entry.path().filename().string());
            names = join({there.begin(), there.end()}, " ");
            if (names.find(".removing-") == std::string::npos) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }
        return names;
    };
    const auto choose = [](const std::string& runtime) {
        Preferences preferences = Preferences::load();
        preferences.runtime = runtime;
        preferences.save();
    };

    data("older");
    const std::string now = build("b9100");
    for (const char* name : {"b8000", "b9000", "b9000-2", "b9100-2", "b12000", "b9000.partial", "mine"}) build(name);
    fs::create_directories(llama::managed_folder() / "b9100-3" / "bin");  // another Mason is unpacking it
    std::ofstream(llama::managed_folder() / "b1-notes.txt") << "kept";
    const std::string own = fake_program(box.base / "own" / "b8000" / "llama-server", "exit 0\n").string();
    const std::string before = left();
    llama::prune_older(own);
    CHECK(left() == before);  // a build of the user's own that answered replaces none of Mason's
    build("b7000.removing-0a1b2c3d");  // Mason was closed while it removed this one
    llama::prune_older(now);
    CHECK(left() == "b1-notes.txt b12000 b9000.partial b9100 b9100-3 mine" && fs::exists(now) && fs::exists(own));

    // The one Mason starts next stays: the terminal may just have installed it.
    data("next");
    const std::string first = build("b9100");
    build("b9100-2"), build("b9000");
    llama::prune_older(first);
    CHECK(left() == "b9100 b9100-2");

    data("chosen");
    const std::string newest = build("b9100");
    build("b9000");
    choose(build("b8000"));
    llama::prune_older(newest);
    CHECK(left() == "b8000 b9100");
    // Settings that can't be read may name a build, so nothing goes.
    const fs::path settings = box.base / "chosen" / "preferences.json";
    std::ofstream(settings, std::ios::trunc) << "{\"runtime\": \"";
    llama::prune_older(newest);
    CHECK(left() == "b8000 b9100");
    fs::remove(settings);
    llama::prune_older(newest);
    CHECK(left() == "b9100");

    // A build that is running stays, whoever started it, and goes the next time.
    data("running");
    const std::string current = build("b9100"), running = build("b9000");
    fs::copy_file("/bin/sleep", running, fs::copy_options::overwrite_existing);
    const pid_t server = ::fork();
    if (server == 0) {
        ::execl(running.c_str(), "llama-server", "600", static_cast<char*>(nullptr));
        ::_exit(127);
    }
    std::error_code failure;
    for (int wait = 0; wait < 200 && fs::read_symlink("/proc/" + std::to_string(server) + "/exe", failure) != fs::weakly_canonical(running); wait++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    llama::prune_older(current);
    CHECK(left() == "b9000 b9100" && ::kill(server, 0) == 0);
    ::kill(server, SIGKILL);
    ::waitpid(server, nullptr, 0);
    llama::prune_older(current);
    CHECK(left() == "b9100");

    // Links stay, and what they lead to is left alone.
    data("links");
    const std::string answered = build("b9100");
    build("b9000");
    const fs::path elsewhere = fs::path(fake_program(box.base / "elsewhere" / "llama-server", "exit 0\n")).parent_path();
    fs::create_directory_symlink(elsewhere, llama::managed_folder() / "b8000");
    fs::create_directory_symlink(elsewhere, llama::managed_folder() / "b9000" / "models");
    llama::prune_older(answered);
    CHECK(left() == "b8000 b9100" && fs::exists(elsewhere / "llama-server"));
    build("b7000");
    const fs::path whole = llama::managed_folder();
    fs::create_directories(box.base / "linked" / "runtimes");
    fs::create_directory_symlink(whole, box.base / "linked" / "runtimes" / "llama.cpp");
    data("linked");
    CHECK(llama::build_of(answered) == 9100);
    llama::prune_older(answered);
    CHECK(left() == "b7000 b8000 b9100");  // the folder for builds is itself a link

    // A real start: the old build goes when the new one has answered, and stays when it doesn't start.
    if (program_output({"python3", "-c", "print(1)"}).empty()) {
        std::cerr << "  (python3 is missing: the starts were skipped)\n";
    } else {
        data("served");
        build("b9000");
        const fs::path file = box.base / "models" / "Coder-7B-Q4_K_M.gguf", fresh = fake_llama_server(llama::managed_folder() / "b9100");
        GgufHeader().text("general.architecture", "qwen3moe").write(file, 4096);
        const auto start = [&](const char* how) {
            setenv("MASON_FAKE_SERVER", how, 1);
            return ModelServer::start({"Coder-7B-Q4_K_M", file.string(), 4096, "Test"}, fresh.string(), 4096, true, nullptr, nullptr);
        };
        CHECK_THROWS(start("memory"));
        CHECK(left() == "b9000 b9100");
        const auto started = start("ok");
        CHECK(started && started->running() && left() == "b9100");
        unsetenv("MASON_FAKE_SERVER");
    }
    unsetenv("MASON_DATA_HOME");
}
