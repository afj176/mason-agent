// One model at a time (docs/design/models-page.md): the card's states, words and memory, the folders and files, the
// loaded models, thinking on the message box, and the ask when a model can't read a picture.

static void test_model_card() {
    using namespace model_card;
    MemoryProfile profile;
    profile.weight_bytes = 10 * kGiB;
    profile.kv_bytes_per_token = 4 * kGiB / 65536;
    profile.workspace_bytes = 0.5 * kGiB;
    profile.max_context = 262144;
    profile.context_declared = true;
    profile.blocks = 48;
    const auto at = [&](const Settings& settings) { return configured(profile, settings.cache); };
    const auto texts = [](const Card& card) {
        std::vector<std::string> list;
        for (const Button& button : card.buttons) list.push_back(button.text + (button.accent ? "*" : ""));
        return list;
    };
    using Texts = std::vector<std::string>;
    Room room{{"NVIDIA GeForce RTX 5090 Laptop GPU", 22 * kGiB, 24 * kGiB, true}, {}, ""};
    const Settings chosen{65536, false, {}};

    // Nothing loaded: four sizes, what each needs, and what loading would take.
    Card card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, room);
    CHECK(card.state == State::NotLoaded && card.state_line == "Not loaded" && texts(card) == (Texts{"Load at 64K*"}));
    CHECK(card.tiles.size() == 4 && card.tiles[0].label == "16K" && card.tiles[2].chosen && !card.tiles[3].chosen && !card.tiles[2].need.empty());
    CHECK(card.tiles[0].share < card.tiles[3].share && card.memory_title == "Graphics memory" && card.memory_note == "RTX 5090 Laptop · 24.0 GB");
    CHECK(starts_with(card.sentence, "If you load it: ") && card.sentence.find("for the model and its context") != std::string::npos && card.sentence.find("2.0 GB for other apps") != std::string::npos && ends_with(card.sentence, "free."));
    CHECK(card.segments.size() == 3 && card.segments[1].text == "Coder" && card.segments[2].text == "64K context");
    double filled = 0;
    for (const Segment& segment : card.segments) filled += segment.share;
    CHECK(filled > 0.5 && filled < 1);

    // In use: test and unload; another choice asks for a reload and says what it would take.
    room.loaded = {{"Coder", "/m/coder.gguf", 15 * kGiB, true}};
    room.memory.free_bytes = 7 * kGiB;
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, chosen, false, room);
    CHECK(card.state == State::InUse && card.state_line == "Ready" && texts(card) == (Texts{"Test speed", "Unload"}) && starts_with(card.sentence, "In use: "));
    card = model_card::card("Coder", "/m/coder.gguf", {32768, false, {}}, at, chosen, false, room);
    CHECK(texts(card) == (Texts{"Reload at 32K*", "Test speed", "Unload"}) && starts_with(card.sentence, "If you reload: "));
    CHECK(model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, true, Room{room.memory, {}, ""}).state_line == "Loading");

    // Another model in use: the switch is the main button, and both together are added up.
    card = model_card::card("Other", "/m/other.gguf", chosen, at, std::nullopt, false, room);
    CHECK(card.state == State::OtherInUse && card.state_line == "Not loaded · Coder is running" && texts(card) == (Texts{"Load alongside", "Switch to this model*"}));
    CHECK(starts_with(card.sentence, "If you switch, Coder stops first: ") && card.sentence.find("Both together: ") != std::string::npos && ends_with(card.sentence, "which spills."));
    // Both loaded: use it or unload it. Its memory is in the bar beside the other.
    room.loaded.push_back({"Other", "/m/other.gguf", 5 * kGiB, false});
    room.memory.free_bytes = 2 * kGiB;
    card = model_card::card("Other", "/m/other.gguf", chosen, at, chosen, false, room);
    CHECK(card.state == State::Loaded && card.state_line == "Loaded · Coder is in use" && texts(card) == (Texts{"Unload", "Use this model*"}));
    CHECK(card.segments.back().kind == Segment::Kind::Loaded && card.segments.back().text == "Coder" && card.sentence.find("for Coder") != std::string::npos);
    CHECK(room.other_apps() == 2 * kGiB && room.beside("/m/other.gguf").size() == 1 && room.beside("/m/third.gguf").size() == 1);
    // A connected server's model has no server to load alongside.
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, {{"NVIDIA GeForce RTX 5090 Laptop GPU", 22 * kGiB, 24 * kGiB, true}, {}, "Remote"});
    CHECK(card.state_line == "Not loaded · Remote is running" && texts(card) == (Texts{"Switch to this model*"}));
    // Nothing to read: no bar and no made-up numbers.
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, {});
    CHECK(card.segments.empty() && card.sentence == "Mason can't read how much memory is free here." && card.tiles[0].verdict == "Checked when it loads");

    // Too big for the card: it spills, in words and on the tile.
    Room small{{"NVIDIA GeForce RTX 4070", 9 * kGiB, 12 * kGiB, true}, {}, ""};
    card = model_card::card("Coder", "/m/coder.gguf", chosen, at, std::nullopt, false, small);
    CHECK(card.tiles[2].spills && starts_with(card.tiles[2].verdict, "Spills ") && card.tiles[2].tone == Tone::Tight && card.sentence.find("spills into system memory.") != std::string::npos);

    // Run on and Context memory.
    Settings settings{65536, false, {}};
    CHECK(run_on(true, true).size() == 3 && run_on(true, false).size() == 2 && run_on(false, true).size() == 1 && run_on(false, true)[0].key == "cpu");
    CHECK(run_on_key(settings) == "gpu" && context_memory().size() == 3 && context_memory()[0].key == "f16" && context_memory()[1].key == "q8_0" && context_memory()[2].key == "q4_0");
    settings = with_run_on(settings, "split", 48);
    CHECK(run_on_key(settings) == "split" && settings.cache.layers == 24 && !settings.cpu);
    // A layer count chosen in the terminal is a split, and choosing Split again keeps it.
    settings.cache.layers = 31;
    CHECK(run_on_key(settings) == "split" && with_run_on(settings, "split", 48).cache.layers == 31);
    settings.cache.kv = "q8_0";
    settings = with_run_on(settings, "cpu", 48);
    CHECK(run_on_key(settings) == "cpu" && settings.cache.kv == "f16" && settings.cache.layers == -1);
    CHECK(run_on_key(with_run_on(settings, "gpu", 48)) == "gpu");

    // Sizes stop at the model's own limit, and a size chosen elsewhere is kept.
    MemoryProfile short_one = profile;
    short_one.max_context = 40960;
    CHECK(contexts(short_one) == (std::vector<int>{16384, 32768, 40960}) && contexts(profile, 98304) == (std::vector<int>{16384, 32768, 65536, 98304, 131072}));
    short_one.max_context = 8192;
    CHECK(contexts(short_one) == std::vector<int>{8192});
}

static void test_model_words() {
    using namespace model_card;
    const LocalModel coder{"Qwen3-Coder-30B-UD-Q4_K_M", "/m/Qwen3-Coder-30B-UD-Q4_K_M.gguf", 18'000'000'000, "Test"};
    CHECK(display_name(coder) == "Qwen3-Coder-30B" && quant(coder, nullptr) == "Q4_K_M");
    CHECK(display_name({"Big-Q8_0-00001-of-00003", "/m/Big-Q8_0-00001-of-00003.gguf", 1, "Test"}) == "Big" && display_name({"plain", "/m/plain.gguf", 1, "Test"}) == "plain");

    DeclaredAbilities tools, seer, silent;
    tools.tool_calls = true;
    tools.reasons = true;
    tools.vision = false;
    seer.tool_calls = true;
    seer.vision = true;
    const auto words = [](const DeclaredAbilities& declared) {
        std::string text;
        for (const Can& can : can_do(declared)) text += (can.yes ? "+" : "-") + can.text + (can.images ? "!" : "") + " ";
        return text;
    };
    CHECK(words(tools) == "+Calls tools +Thinks -Can't read images! " && words(seer) == "+Calls tools +Reads images " && words(silent) == "-Doesn't say it writes code ");
    // A server that says no to everything leaves the same words as a file that says nothing.
    DeclaredAbilities refuses;
    refuses.tool_calls = false;
    refuses.vision = false;
    CHECK(words(refuses) == words(silent) && reads_images(refuses) == "No" && coding_test(coder, refuses, std::nullopt) == "Not for code");
    CHECK(reads_images(seer) == "Yes" && reads_images(tools) == "No" && reads_images(silent) == "Doesn't say");
    models_view::TestRecord test;
    test.passing = 4;
    test.of = 4;
    test.runs = 1;
    CHECK(coding_test(coder, tools, std::nullopt) == "Not tested" && coding_test(coder, silent, std::nullopt) == "Not for code");
    const std::string after = coding_test(coder, tools, test);
    CHECK(after == (test.needs_retest() ? "Test again" : "4 of 4 pass"));
    LocalModel cut = coder;
    cut.problem = "The file is cut short.";
    CHECK(coding_test(cut, tools, std::nullopt) == "Not for code");

    // The lists' fit, in the memory it would have.
    MemoryProfile profile;
    profile.weight_bytes = 10 * kGiB;
    profile.kv_bytes_per_token = 4 * kGiB / 65536;
    profile.max_context = 131072;
    profile.context_declared = true;
    CHECK(fits(profile, {}).text == "Checked when it loads" && fits(profile, {"Card", 24 * kGiB, 24 * kGiB, true}).text == "Up to 128K");
    CHECK(fits(profile, {"Card", 6 * kGiB, 24 * kGiB, true}).text == "Spills at 16K" && fits(profile, {"System memory", 6 * kGiB, 24 * kGiB, false}).text == "Too large at 16K");

    // A model that reads images: loaded first, then the one with the most room; none when none fits.
    Sandbox box;
    const LocalModel sees{"Seer-Q4_K_M", (box.base / "Seer-Q4_K_M.gguf").string(), 4'000'000'000, "Test"}, wide{"Wide-Q4_K_M", (box.base / "Wide-Q4_K_M.gguf").string(), 5'000'000'000, "Test"};
    for (const LocalModel& model : {sees, wide}) {
        std::ofstream(model.path) << "x";
        abilities::remember(abilities::key_of_file(model.path), seer, box.home);
    }
    MemoryProfile narrow = profile;
    narrow.max_context = 32768;
    const std::map<std::string, MemoryProfile> profiles = {{sees.path, narrow}, {wide.path, profile}};
    Room room{{"Card", 24 * kGiB, 24 * kGiB, true}, {}, ""};
    std::optional<ImageModel> found = image_model({coder, sees, wide}, profiles, room, box.home);
    CHECK(found && found->model.path == wide.path && !found->loaded);
    CHECK(image_ask("the page", found) == "So it can't look at the page. Wide can, and it fits at 128K.");
    room.loaded = {{"Seer", sees.path, 12 * kGiB, false}};
    found = image_model({coder, sees, wide}, profiles, room, box.home);
    CHECK(found && found->model.path == sees.path && image_ask("the window", found) == "So it can't look at the window. Seer can, and it is already loaded.");
    room = {{"Card", 2 * kGiB, 24 * kGiB, true}, {}, ""};
    CHECK(!image_model({coder, sees, wide}, profiles, room, box.home) && image_ask("the page", std::nullopt) == "So it can't look at the page. No model on this computer that reads images fits here.");

    // A model found online always has a row, with the size that fits best here.
    HubRepository repository;
    repository.id = "maker/Coder-7B-GGUF";
    repository.builds = {{"Coder-7B-Q4_K_M.gguf", 4'700'000'000, ""}, {"Coder-7B-Q8_0.gguf", 8'100'000'000, ""}};
    const auto online = models_view::found_on_hub(repository, 20 * kGiB, true);
    CHECK(online && online->name == "Coder-7B" && starts_with(online->fit, "Up to ") && online->why == "Doesn't say it writes code");
    const auto tight = models_view::found_on_hub(repository, 1 * kGiB, true);
    CHECK(tight && tight->build.file == "Coder-7B-Q4_K_M.gguf" && tight->fit == "Spills out of graphics memory");
}

static void test_model_folders() {
    Sandbox box;
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    const char* home_before = std::getenv("HOME");
    const std::string kept = home_before ? home_before : "";
    setenv("HOME", (box.base / "user").c_str(), 1);
    const fs::path mine = box.base / "user" / "AI";
    GgufHeader().text("general.architecture", "llama").write(mine / "Good-Q4_K_M.gguf", 5'000'000);
    GgufHeader().text("general.architecture", "llama").write(mine / "Short-Q4_K_M.gguf", 100);
    const auto has = [](const fs::path& path) {
        const std::vector<ModelFolder> folders = model_folders();
        return std::count_if(folders.begin(), folders.end(), [&](const ModelFolder& folder) { return fs::weakly_canonical(folder.path) == fs::weakly_canonical(path); });
    };
    change_model_folder("add", mine.string() + "/");
    change_model_folder("add", "~/AI");
    CHECK(Preferences::load().model_folders.size() == 1 && has(mine) == 1 && model_folders().front().kind == ModelFolder::Kind::Mason);
    // Every file is listed; one Mason can't run says why.
    const std::vector<LocalModel> files = scan_models();
    CHECK(files.size() == 2 && files[0].name == "Good-Q4_K_M" && files[0].startable() && !files[1].startable() && !files[1].problem.empty());
    // The usual places can be left out, and looked in again.
    const fs::path usual = box.base / "user" / "models";
    GgufHeader().text("general.architecture", "llama").write(usual / "Usual-Q4_K_M.gguf", 5'000'000);
    CHECK(has(usual) == 1 && scan_models().size() == 3);
    change_model_folder("common", "off");
    CHECK(has(usual) == 0 && scan_models().size() == 2);
    change_model_folder("common", "on");
    CHECK(scan_models().size() == 3);
    // Downloads go to an empty folder; the one before stays in the list, so nothing disappears.
    const fs::path first = download_folder(), next = box.base / "user" / "New";
    fs::create_directories(first);
    fs::create_directories(next);
    CHECK_THROWS(change_model_folder("downloads", mine.string()));
    change_model_folder("downloads", next.string());
    CHECK(fs::weakly_canonical(download_folder()) == fs::weakly_canonical(next) && has(first) == 1);
    change_model_folder("remove", mine.string());
    CHECK(has(mine) == 0 && fs::exists(mine / "Good-Q4_K_M.gguf"));
    CHECK_THROWS(change_model_folder("remove", mine.string()));
    CHECK_THROWS(change_model_folder("add", (box.base / "missing").string()));
    setenv("HOME", kept.c_str(), 1);
    unsetenv("MASON_DATA_HOME");
}

static void test_loaded_models() {
    Sandbox box;
    if (program_output({"python3", "-c", "print(1)"}).empty()) {
        std::cerr << "  (python3 is missing: the loaded models checks were skipped)\n";
        return;
    }
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);
    setenv("MASON_FAKE_SERVER", "ok", 1);
    const fs::path runtime = fake_llama_server(box.base);
    const auto load = [&](const std::string& name) -> LoadedModels::Server {
        const fs::path file = box.base / "models" / (name + ".gguf");
        GgufHeader().text("general.architecture", "qwen3moe").write(file, 4096);
        return ModelServer::start({name, file.string(), 4096, "Test"}, runtime.string(), 4096, true, nullptr, nullptr);
    };
    const auto path = [&](const std::string& name) { return (box.base / "models" / (name + ".gguf")).string(); };
    std::vector<ModelEndpoint> started;
    // Whether the model still answers: a later one may have taken its port.
    const auto answers = [](const ModelEndpoint& endpoint) {
        const auto names = OpenAIClient::models(endpoint.url, "", 0.5);
        return names && std::find(names->begin(), names->end(), endpoint.model) != names->end();
    };
    {
        LoadedModels models;
        const auto start = [&](const std::string& name, bool alongside) {
            models.make_room(path(name), alongside);
            models.add(load(name), alongside);
            started.push_back(models.find(path(name))->endpoint);
        };
        CHECK(models.empty() && !models.in_use());
        // Loading another replaces the one in use.
        start("One", false);
        start("Two", false);
        CHECK(models.all().size() == 1 && models.in_use() && models.in_use()->endpoint.model == started[1].model && !answers(started[0]));
        // Alongside keeps it, and it stays the one in use until the other is picked.
        start("Three", true);
        CHECK(models.all().size() == 2 && models.in_use() == models.find(path("Two")) && models.find(started[2]) == models.find(path("Three")));
        CHECK(models.use(path("Three")) && models.in_use() == models.find(path("Three")) && !models.use(path("One")));
        CHECK(answers(started[1]) && answers(started[2]));
        // Another replaces only the one in use.
        start("Four", false);
        CHECK(models.all().size() == 2 && models.find(path("Two")) && !models.find(path("Three")) && models.in_use() == models.find(path("Four")));
        // Unloading the one in use goes back to the one used before it.
        models.unload(path("Four"));
        CHECK(models.all().size() == 1 && models.in_use() == models.find(path("Two")));
        // A connected server's model in use leaves the loaded ones loaded.
        models.use_none();
        CHECK(models.all().size() == 1 && !models.in_use());
        models.use(path("Two"));
        start("Five", true);
        CHECK(models.all().size() == 2);
    }
    // All of them end with Mason.
    for (const ModelEndpoint& endpoint : started) {
        bool gone = false;
        for (int i = 0; i < 40 && !gone; i++) {
            gone = !answers(endpoint);
            if (!gone) usleep(100 * 1000);
        }
        CHECK(gone);
    }
    unsetenv("MASON_FAKE_SERVER");
    unsetenv("MASON_DATA_HOME");
}

static void test_thinking_choice() {
    CHECK(thinking::choices().size() == 5 && thinking::label("") == "Auto");
    CHECK(thinking::level_of("default").empty() && thinking::level_of("auto").empty() && thinking::level_of("max") == "high" && thinking::level_of("medium") == "medium" && thinking::level_of("off") == "off" && thinking::level_of("nonsense").empty());
    CHECK(thinking::parse("auto") == std::optional<std::string>("") && thinking::parse("HIGH") == std::optional<std::string>("high") && !thinking::parse("loud"));
    // Sessions saved before this, with a reviewer's report and the old levels, open; what is gone is ignored.
    Sandbox box;
    json old = {{"id", "a"}, {"workspace", box.project.string()}, {"reasoning", "max"}, {"reviewStatus", "passed"}, {"reviewReport", "Looks right."}, {"roleTraces", {{{"role", "review"}}}}, {"messages", {{{"role", "user"}, {"content", "Hi"}}}}};
    Session session = session_from_json(old);
    CHECK(session.reasoning == "high" && session.messages.size() == 1 && !session.asked_for_images);
    old["reasoning"] = "default";
    CHECK(session_from_json(old).reasoning.empty());
    session.asked_for_images = true;
    CHECK(session_from_json(to_json(session)).asked_for_images && to_json(session)["reasoning"] == "high");
    // So do preferences that still name role models.
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    fs::create_directories(box.home);
    std::ofstream(box.home / "preferences.json") << R"({"lastModelPath": "/m/coder.gguf", "lastContext": 65536, "roles": {"review": {"model": "x"}}, "thinking": {"coder.gguf": "planning"}, "modelSetups": {"/m/coder.gguf": {"context": 32768, "cpu": false, "kv": "q8_0", "layers": 20, "thinking": "off"}}})";
    const Preferences prefs = Preferences::load();
    CHECK(prefs.last_model_path == "/m/coder.gguf" && prefs.setups.at("/m/coder.gguf").cache.layers == 20);
    // The card opens with what loaded last, a custom split included.
    MemoryProfile profile;
    profile.context_declared = true;
    profile.max_context = 131072;
    profile.blocks = 48;
    const model_card::Settings settings = model_card::remembered({"coder", "/m/coder.gguf", 1, "Test"}, profile, {}, prefs, nullptr);
    CHECK(settings.context == 32768 && settings.cache.kv == "q8_0" && model_card::run_on_key(settings) == "split");
    unsetenv("MASON_DATA_HOME");
}

/// A model that says it can't read images meets a picture: the user is asked once, and the request carries on with the
/// model they switched to.
static void test_read_images_ask() {
    Sandbox box;
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    box.write("shot.png", std::string("\x89PNG\r\n\x1a\n", 8) + std::string(200, 'x'));
    std::mutex lock;
    struct Side {
        std::vector<std::string> bodies;
        int reads = 0;
    } blind, sighted;
    const auto serve = [&](Side& side, bool sees) {
        return [&, sees](const std::string& request) {
            std::string body, type = "application/json";
            if (starts_with(request, "GET /props")) {
                body = json({{"modalities", {{"vision", sees}, {"audio", false}}}, {"chat_template_caps", {{"supports_tools", true}, {"supports_tool_calls", true}}}, {"default_generation_settings", {{"n_ctx", 32768}}}}).dump();
            } else if (starts_with(request, "POST ") && request.find("/chat/completions") != std::string::npos) {
                std::lock_guard<std::mutex> hold(lock);
                side.bodies.push_back(request.substr(request.find("\r\n\r\n") + 4));
                json delta;
                if (side.reads > 0) {
                    side.reads--;
                    delta = {{"tool_calls", {{{"index", 0}, {"id", "c" + std::to_string(side.reads)}, {"function", {{"name", "read_file"}, {"arguments", side.reads % 2 ? R"({"path":"shot.png"})" : R"({"path":"./shot.png"})"}}}}}}};
                } else {
                    delta = {{"content", "It is a picture."}};
                }
                body = "data: " + json({{"choices", {{{"delta", delta}, {"finish_reason", delta.contains("content") ? "stop" : "tool_calls"}}}}}).dump() + "\n\ndata: [DONE]\n\n";
                type = "text/event-stream";
            } else {
                body = json({{"data", {{{"id", "m"}}}}}).dump();
            }
            return RawHttp::Reply{"HTTP/1.1 200 OK\r\nContent-Type: " + type + "\r\nContent-Length: " + std::to_string(body.size()) + "\r\nConnection: close\r\n\r\n" + body};
        };
    };
    RawHttp without(serve(blind, false)), with(serve(sighted, true));
    const Workspace workspace(box.project.string());
    SessionStore store(box.home);
    std::vector<std::string> asked;
    const auto run = [&](Session& session, const std::string& request, bool change) {
        OpenAIClient client({without.url(), "m", ""});
        Agent agent(store, client, [&](const ApprovalRequest& ask) {
            if (ask.tool != ApprovalRequest::kReadImages) return true;
            asked.push_back(ask.title + " | " + ask.detail + " | " + join(ask.choices, ", "));
            *ask.chosen = change ? 1 : 0;
            if (change) *ask.switched = ModelEndpoint{with.url(), "m", ""};
            return change;
        }, [](const AgentEvent&) {});
        agent.offers_model_switch = true;
        agent.run(session, request);
    };
    // Keep going without: the model is told, and it is not asked again in this session.
    blind.reads = 2;
    Session session = store.create(workspace.root(), Permission::FullAccess);
    run(session, "Look at shot.png", false);
    CHECK(asked.size() == 1 && asked[0] == "This model can't read images | the picture | Keep going without, Switch model" && session.asked_for_images && session.state == "Completed");
    CHECK(sighted.bodies.empty() && blind.bodies.size() == 3 && blind.bodies.back().find("image_url") == std::string::npos);
    // Switch model: the same request carries on there, with the picture.
    asked.clear();
    blind.bodies.clear();
    blind.reads = 1;
    Session next = store.create(workspace.root(), Permission::FullAccess);
    run(next, "Look at shot.png", true);
    CHECK(asked.size() == 1 && blind.bodies.size() == 1 && sighted.bodies.size() == 1 && next.state == "Completed" && next.turns.back().answer == "It is a picture.");
    CHECK(!sighted.bodies.empty() && sighted.bodies.back().find("image_url") != std::string::npos && sighted.bodies.back().find("Look at shot.png") != std::string::npos);
    unsetenv("MASON_DATA_HOME");
}
