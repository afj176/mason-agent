// llama-server's saved prompts have a limit that follows the computer's memory and what the model leaves of it. They are
// optional: no model is called too big for them, only the suggested size makes room (docs/design/review-fixes.md §21).
#include <sys/file.h>

static constexpr const char* kPromptsVariable = "LLAMA_ARG_CACHE_RAM";

/// How much they get, and that a build is asked for the option once.
static void saved_prompts_amount(const Sandbox& box) {
    // An eighth of the memory, in steps of 256 MB, at most 8 GB. What Linux reports is a little under what is built in.
    const std::vector<std::pair<double, int>> amounts = {{0, 256}, {1, 256}, {3.8, 512}, {7.7, 1024}, {15.5, 2048}, {23.4, 3072}, {31.2, 4096}, {46.9, 5888}, {62.6, 7936}, {125, 8192}, {503, 8192}};
    for (const auto& [gib, mib] : amounts) CHECK(saved_prompts::limit_mib(gib * kGiB) == mib);
    // A start gets what the model leaves: at least one step, at most that limit, and the limit when that isn't known.
    const std::vector<std::pair<double, int>> left = {{40, 8192}, {8, 8192}, {7.9, 7936}, {4, 4096}, {0.8, 768}, {0.3, 256}, {0.1, 256}, {0, 256}, {-3000, 256}};
    for (const auto& [gib, mib] : left) CHECK(saved_prompts::amount_mib(64 * kGiB, gib * kGiB) == mib);
    CHECK(saved_prompts::amount_mib(64 * kGiB, std::nullopt) == 8192 && saved_prompts::amount_mib(16 * kGiB, 40 * kGiB) == 2048);

    // A build is asked once, from its own help, which is long.
    const auto engine = [&](const std::string& name, const std::string& help) {
        return fake_program(box.base / name / "llama-server", "echo asked >> \"$0.asked\"\ni=0; while [ $i -lt 1000 ]; do echo '--an-option-with-a-name N   what it does, in about a hundred characters, as the real help has them'; i=$((i+1)); done\necho '" + help + "'\n").string();
    };
    const auto times = [](const std::string& server) { return static_cast<int>(split(trim(read_file(server + ".asked")), '\n', false).size()); };
    const std::string current = engine("current", "-cram, --cache-ram N   set the maximum cache size in MiB"), old = engine("old", "-c, --ctx-size N   size of the prompt context");
    CHECK(saved_prompts::room(old, 64 * kGiB) == 8 * kGiB);  // one that wasn't asked yet counts as having it
    CHECK(saved_prompts::limited(engine_options::ask(current)) && saved_prompts::limited(engine_options::ask(current)) && times(current) == 1);
    CHECK(!saved_prompts::limited(engine_options::ask(old)) && saved_prompts::room(old, 64 * kGiB) == 0 && saved_prompts::room(current, 64 * kGiB) == 8 * kGiB);
    CHECK(!saved_prompts::limited(engine_options::ask((box.base / "none").string())) && !saved_prompts::limited(engine_options::ask("")) && saved_prompts::room("", 64 * kGiB) == 8 * kGiB);
    // An amount the user set is left alone, and is the room they get.
    setenv(kPromptsVariable, "512", 1);
    CHECK(!saved_prompts::limited(engine_options::ask(current)) && saved_prompts::room(current, 64 * kGiB) == 0.5 * kGiB);
    setenv(kPromptsVariable, "0", 1);
    CHECK(saved_prompts::room(current, 64 * kGiB) == 0);
    setenv(kPromptsVariable, "-1", 1);
    CHECK(!saved_prompts::limited(engine_options::ask(current)) && saved_prompts::room(current, 64 * kGiB) == 8 * kGiB);
    setenv(kPromptsVariable, "999999999", 1);
    CHECK(saved_prompts::room(current, 64 * kGiB) == 64 * kGiB);
    unsetenv(kPromptsVariable);
}

/// What the pages and the terminal say about a model with room for them and without.
static void saved_prompts_fit() {
    using model_card::Room;
    using model_card::Settings;
    const int floor = sizes::coding_floor();
    // A model whose sizes go up to `top`, in GiB: its weights, what the largest size takes for the conversation, and working memory.
    const auto model = [](double weights, double talk, double work, int top) {
        MemoryProfile profile = model_of(weights, talk * 65536 / top, top);
        profile.workspace_bytes = work * kGiB;
        return profile;
    };
    const auto with = [](MemoryReading reading, double prompts) {
        reading.prompt_bytes = prompts * kGiB;
        for (MemoryReading& card : reading.cards) card.prompt_bytes = reading.prompt_bytes;
        return reading;
    };
    const auto place_of = [](const MemoryProfile& profile, const MemoryReading& memory, int tokens) {
        return sizes::place(tokens, sizes::Answer::SystemMemory, [&](const CachePlan& plan) { return configured(profile, plan); }, memory, nullptr, true);
    };
    const auto card_of = [&](const MemoryProfile& profile, const MemoryReading& memory, int tokens) {
        return model_card::card("Nova", "/m/nova.gguf", model_card::settings_of(place_of(profile, memory, tokens)), [&](const Settings& settings) {
            MemoryProfile at = configured(profile, settings.cpu ? CachePlan{} : settings.cache);
            at.on_processor = settings.cpu;
            return at;
        }, std::nullopt, false, {memory, {}, {}});
    };
    // Everything that is said about how a model fits, but which size is suggested.
    const auto said = [&](const MemoryProfile& profile, const MemoryReading& memory) {
        const Room room{memory, {}, {}};
        const MemoryReading free = room.free_for("/m/nova.gguf");
        std::string all = model_card::fits(profile, free).text + "; " + sizes::summarize_fit({"Nova", "/m/nova.gguf", 1, "Test"}, profile, free).note + "; " + gib_text(free.free_gib()) + " and " +
                          gib_text(free.system_free_bytes / kGiB) + " free, " + gib_text(room.other_apps() / kGiB) + " used";
        for (const int tokens : ladder_steps(profile)) {
            const model_card::Card card = card_of(profile, memory, tokens);
            all += "\n" + card.headline + ": ";
            for (const model_card::Line& line : card.lines) all += line.text + "; ";
            all += card.sentence + "; " + card.buttons[0].text + "; " + std::to_string(place_of(profile, free, tokens).cache.layers) + " layers";
        }
        return all;
    };
    const auto suggested = [&](const MemoryProfile& profile, const MemoryReading& memory) {
        const int tokens = sizes::best_fit(profile, Room{memory, {}, {}}.free_for("/m/nova.gguf"), nullptr).context;
        return std::pair(tokens, card_of(profile, memory, tokens).label);
    };
    const auto share = [](const MemoryProfile& profile, const MemoryReading& memory, const Settings& settings) {
        return model_card::system_share([&](const Settings& at) {
            MemoryProfile seen = configured(profile, at.cpu ? CachePlan{} : at.cache);
            seen.on_processor = at.cpu;
            return seen;
        }, settings, memory);
    };
    const auto starts = [&](const MemoryProfile& profile, const MemoryReading& memory, const Settings& settings) {
        return saved_prompts::amount_mib(memory.system_total_bytes, memory.system_free_bytes - share(profile, memory, settings).value_or(0));
    };
    const std::string largest = "Largest that fits in memory", best = "Best fit for this computer", good = "Suggested for this computer";

    // A computer whose memory is almost full: 8 of 64 GB are free, as much as the prompts may take.
    const auto processor = [](double total, double free) { return devices::combine(std::vector<EngineDevice>{}, "CPU", {{}, {}, {"System memory", free * kGiB, total * kGiB, false}, true}); };
    const MemoryReading full = processor(64, 8);
    const MemoryProfile tiny = model(0.6, 0.4, 0.3, 8 * floor);
    CHECK(said(tiny, with(full, 8)) == said(tiny, full) && said(tiny, full).find("Too big") == std::string::npos && said(tiny, full).find("Load anyway") == std::string::npos);
    CHECK(suggested(tiny, with(full, 8)) == std::pair(8 * floor, largest) && model_card::fits(tiny, with(full, 8)).text == "Up to " + context_label(8 * floor));
    CHECK(starts(tiny, with(full, 8), {8 * floor, true, {}}) == 6656);  // the 6.7 GB it leaves, in whole steps

    // One that takes nearly all there is: it is offered as always, and starts with what it leaves.
    const MemoryReading half = processor(64, 50), third = processor(64, 29.5);
    const MemoryProfile large = model(40, 4, 2, 2 * floor), middle = model(20, 2, 1, 2 * floor);
    CHECK(said(large, with(half, 8)) == said(large, half) && suggested(large, with(half, 8)) == suggested(large, half) && said(large, half).find("Too big") == std::string::npos);
    CHECK(starts(large, with(half, 8), {2 * floor, true, {}}) == 4096);
    CHECK(said(middle, with(third, 8)) == said(middle, third) && suggested(middle, with(third, 8)) == std::pair(2 * floor, largest) && starts(middle, with(third, 8), {2 * floor, true, {}}) == 6656);

    // The same with a part of it on a card.
    SystemGraphics nvidia;
    nvidia.nvidia = {{"NVIDIA GeForce RTX 4090", 22564 * 1048576.0, 24564 * 1048576.0, true}};
    const auto beside_card = [&](double total, double free) {
        nvidia.system = {"System memory", free * kGiB, total * kGiB, false};
        return devices::combine(devices::parse("Available devices:\n  CUDA0: NVIDIA GeForce RTX 4090 (24564 MiB, 22564 MiB free)\n"), "CUDA", nvidia);
    };
    const MemoryReading card = beside_card(64, 50), narrow = beside_card(32, 9);
    const MemoryProfile split = model(60.3, 4, 2, 2 * floor), wide = model(24, 1, 1, 2 * floor);
    const sizes::Placement placed = place_of(split, with(card, 8), floor);
    CHECK(said(split, with(card, 8)) == said(split, card) && suggested(split, with(card, 8)) == std::pair(floor, good));
    CHECK(!placed.too_big && placed.cache.layers > 0 && placed.moved_gib > 43 && placed.moved_gib < 49);
    CHECK(starts(split, with(card, 8), {floor, false, placed.cache}) == static_cast<int>((50 - placed.moved_gib) * 4) * 256);
    CHECK(said(wide, with(narrow, 4)) == said(wide, narrow) && !place_of(wide, with(narrow, 4), floor).too_big);

    // A chip that shares the computer's memory: 40 of 64 GB free. The largest size fits, and one half of it leaves the
    // prompts their room.
    const auto shared = [](double free) { return devices::combine(devices::parse("Available devices:\n  Vulkan0: AMD Radeon 8065S (48000 MiB, 47000 MiB free)\n"), "Vulkan", computer_with(64, free, 0.5, 0.5, 47)); };
    const MemoryProfile nova = model(14, 16, 1, 8 * floor);
    CHECK(shared(40).shared && said(nova, with(shared(40), 8)) == said(nova, shared(40)));
    CHECK(suggested(nova, shared(40)) == std::pair(8 * floor, best) && suggested(nova, with(shared(40), 8)) == std::pair(4 * floor, best));
    CHECK(sizes::best_fit(nova, with(shared(40), 8), nullptr).why == "fits the graphics chip with room to spare" && sizes::best_fit(nova, shared(40), nullptr).why == "largest that fits the graphics chip");
    // The larger one still fits, in every list and beside the suggested one.
    CHECK(model_card::fits(nova, with(shared(40), 8)).text == "Up to " + context_label(8 * floor));
    const model_card::Card seen = card_of(nova, with(shared(40), 8), 4 * floor);
    CHECK(seen.chips.back().tokens == 8 * floor && seen.chips.back().line == "Fits" && std::any_of(seen.chips.begin(), seen.chips.end(), [&](const model_card::Chip& chip) { return chip.tokens == 4 * floor && chip.line == "Best fit"; }));
    // A size too small for coding isn't suggested for their sake: then it is the largest that fits.
    CHECK(sizes::judge(nova, *saved_prompts::leaving_room(with(shared(23.5), 2.5)), floor / 2, nullptr) == sizes::Verdict::Fits && suggested(nova, with(shared(23.5), 2.5)) == std::pair(floor, best) && suggested(nova, shared(23.5)) == std::pair(floor, best));
    // What the BIOS set aside fills first, here with 10 GB of other apps; 86 GB of it are left for the model.
    const MemoryReading halo = devices::combine(devices::parse("Available devices:\n  Vulkan0: AMD Radeon 8065S (122880 MiB, 112640 MiB free)\n"), "Vulkan", computer_with(32, 20, 96, 10, 24));
    CHECK(halo.shared && share(nova, shared(40), {8 * floor, false, {}}) == 31 * kGiB && share(nova, halo, {8 * floor, false, {}}) == 0 && share(model(90, 5, 1, 8 * floor), halo, {8 * floor, false, {}}) == 10 * kGiB);
    CHECK(starts(nova, with(shared(32), 8), {8 * floor, false, {}}) == 1024 && share(nova, halo, {8 * floor, true, {}}) == 31 * kGiB);
    // A model that leaves gives its memory back, and the room asked for stays the same.
    model_card::Loaded loaded{"Nova", "/m/nova.gguf", 10 * kGiB, true, 10 * kGiB, "Vulkan0"};
    const MemoryReading after = Room{with(shared(30), 2), {loaded}, {}}.free_for("/m/other.gguf");
    CHECK(after.free_bytes == 40 * kGiB && after.system_free_bytes == 39.5 * kGiB && after.prompt_bytes == 2 * kGiB && after.processor().prompt_bytes == 2 * kGiB);

    // The same on the processor, where the words must not call it the largest.
    const MemoryReading plain = processor(64, 40);
    CHECK(suggested(nova, plain) == std::pair(8 * floor, largest) && suggested(nova, with(plain, 8)) == std::pair(4 * floor, good) && said(nova, with(plain, 8)) == said(nova, plain));
    const model_card::Card there = card_of(nova, with(plain, 8), 4 * floor);
    CHECK(std::any_of(there.chips.begin(), there.chips.end(), [&](const model_card::Chip& chip) { return chip.tokens == 4 * floor && chip.line == "Suggested" && chip.tone == Tone::Good; }));
    CHECK(sizes::best_fit(nova, with(plain, 8), nullptr).why == "fits in system memory with room to spare" && sizes::best_fit(nova, plain, nullptr).why == "largest that fits in system memory");

    // Discover, for a model that isn't here yet: the size and the card behind it.
    discover::Model found = discover_model("maker/Nova", 1, std::nullopt, 14);
    found.context = 8 * floor;
    const auto look = [&](const MemoryReading& memory) { return discover::fit(found, discover::pc_of({memory, {}, {}}), "", nullptr, "", [&](const discover::Model&, const HubBuild&) { return std::optional(nova); }); };
    CHECK(look(shared(40)).room == 8 * floor && look(with(shared(40), 8)).room == 4 * floor && look(with(shared(40), 8)).place == discover::Place::Graphics);
    CHECK(look(with(shared(23.5), 2.5)).room == floor && !look(with(shared(23.5), 2.5)).tight && discover::pc_of({with(shared(30), 2), {}, {}}).usable == discover::pc_of({shared(30), {}, {}}).usable);
    const auto behind = discover::card_of(found, look(with(shared(40), 8)), discover::pc_of({with(shared(40), 8), {}, {}}), nova, "");
    CHECK(behind && behind->label == best && behind->headline == context_label(4 * floor) + " context");

    // A card with its own memory: nothing changes for a model that runs entirely on it, and only its tables are beside it.
    MemoryProfile fits = model(14, 2, 1, 131072);
    CHECK(said(fits, with(card, 8)) == said(fits, card) && suggested(fits, with(card, 8)) == suggested(fits, card) && suggested(fits, card) == std::pair(131072, best) && share(fits, card, {131072, false, {}}) == 0);
    fits.tensors = gguf::Tensors{0.5 * kGiB, 0.5 * kGiB, 0, true, false, std::vector<double>(48, 13.5 * kGiB / 48), 0};
    CHECK(share(fits, card, {131072, false, {}}) == 0.5 * kGiB);
    const auto spill = share(model(30, 1, 1, floor), card, {floor, false, {}});  // what the card can't hold is in system memory too
    CHECK(spill && std::abs(*spill / kGiB - (32 - 22564 / 1024.)) < 0.01);
    // A share that Mason can't work out isn't guessed.
    MemoryProfile silent = model(4, 1, 1, floor);
    silent.unreadable = true;
    CHECK(!share(silent, full, {floor, true, {}}) && !share(model(0, 0, 0, floor), full, {floor, true, {}}) && !share(nova, MemoryReading{"NVIDIA GeForce RTX 4090", 0, 0, true}, {floor, false, {}}));
    // A Transformers model keeps no prompts.
    CHECK(shared(40).python && with(shared(40), 8).python->prompt_bytes == 0 && !saved_prompts::leaving_room(*with(shared(40), 8).python));
}

/// Real starts of a scripted engine.
static void saved_prompts_starts(const Sandbox& box) {
    if (program_output({"python3", "-c", "print(1)"}).empty()) {
        std::cerr << "  (python3 is missing: the starts were skipped)\n";
        return;
    }
    // One whose header says nothing, and one that needs 2 MB for every token: more than any computer has at a million.
    const fs::path silent = box.base / "models" / "Nova-1B-Q4_K_M.gguf", hungry = box.base / "models" / "Hungry-1B-Q4_K_M.gguf", said = box.base / "args";
    fs::create_directories(silent.parent_path());
    std::ofstream(silent, std::ios::binary) << "GGUF" << std::string("\3\0\0\0", 4);
    GgufHeader().text("general.architecture", "llama").u32("llama.context_length", 1048576).u32("llama.block_count", 64).u32("llama.embedding_length", 8192).u32("llama.attention.head_count", 64).write(hungry, 4096);
    setenv("MASON_FAKE_SERVER", "ok", 1);
    setenv("MASON_FAKE_ARGS", said.c_str(), 1);
    setenv("MASON_FAKE_HELP", "-cram, --cache-ram N", 1);
    setenv("MASON_FAKE_DEVICES", "  Vulkan0: Test Chip (48000 MiB, 47000 MiB free)\nggml_vulkan: 0 = Test Chip (test) | uma: 1 |", 1);
    const fs::path engine = fake_llama_server(box.base / "one"), earlier = fake_llama_server(box.base / "two");
    const auto use = [](const fs::path& server) {
        Preferences preferences = Preferences::load();
        preferences.runtime = server.string();
        preferences.save();
        devices::forget(true);
        forget_memory_reading();
    };
    const auto begin = [&](const fs::path& server, const fs::path& file, int context, bool cpu) { return ModelServer::start({file.stem().string(), file.string(), 4096, "Test"}, server.string(), context, cpu, nullptr, nullptr); };
    const auto start = [&](const fs::path& server, const fs::path& file, int context, bool cpu = true) { return begin(server, file, context, cpu) ? read_file(said) : ""; };
    const auto amount = [](const std::string& arguments) {
        const std::vector<std::string> words = split(arguments, ' ');
        const auto at = std::find(words.begin(), words.end(), "--cache-ram");
        return at == words.end() ? "none" : std::count(words.begin(), words.end(), "--cache-ram") == 1 && at + 1 != words.end() ? *(at + 1) : "wrong";
    };
    use(engine);
    const std::string limit = std::to_string(saved_prompts::limit_mib(parse_meminfo(read_file("/proc/meminfo"))->total_bytes));
    CHECK(amount(start(engine, silent, 4096)) == limit && amount(start(engine, hungry, 1048576)) == "256");
    // Also on a chip that shares the computer's memory.
    const std::string on_chip = start(engine, hungry, 1048576, false);
    CHECK(amount(on_chip) == "256" && on_chip.find("--device Vulkan0") != std::string::npos && amount(start(engine, silent, 4096, false)) == limit);
    setenv(kPromptsVariable, "1024", 1);
    CHECK(amount(start(engine, silent, 4096)) == "none");
    unsetenv(kPromptsVariable);

    // What a server that was stopped held is free once it has ended: the next look at the memory and the next start wait
    // for that. A lock on its log stands in for one that takes its time.
    using Clock = fs::file_time_type::clock;
    const auto waits = [&](const std::function<fs::file_time_type()>& then) {
        const auto server = begin(engine, silent, 4096, true);
        server->stop();
        const int slow = open(server->log.c_str(), O_RDONLY | O_CLOEXEC);
        CHECK(slow >= 0 && flock(slow, LOCK_SH) == 0);
        fs::file_time_type ended;
        std::thread later([&] {
            std::this_thread::sleep_for(std::chrono::milliseconds(1500));
            ended = Clock::now();
            close(slow);
        });
        const auto looked = then();
        later.join();
        return looked >= ended;
    };
    CHECK(waits([] { read_memory(); return Clock::now(); }));
    CHECK(waits([&] { begin(engine, silent, 4096, true); return fs::last_write_time(said); }));
    // Not for ever.
    const fs::path stuck = box.base / "stuck.log";
    std::ofstream(stuck) << "still here";
    const int held = open(stuck.c_str(), O_RDONLY | O_CLOEXEC);
    CHECK(held >= 0 && flock(held, LOCK_SH) == 0);
    const auto began = std::chrono::steady_clock::now();
    shell::wait_for_end(stuck, began + std::chrono::milliseconds(200));
    CHECK(std::chrono::steady_clock::now() - began >= std::chrono::milliseconds(200) && std::chrono::steady_clock::now() - began < std::chrono::seconds(5));
    close(held);

    setenv("MASON_FAKE_HELP", "-c, --ctx-size N", 1);
    use(earlier);
    CHECK(amount(start(earlier, silent, 4096)) == "none");
    for (const char* name : {"MASON_FAKE_SERVER", "MASON_FAKE_ARGS", "MASON_FAKE_HELP", "MASON_FAKE_DEVICES"}) unsetenv(name);
    devices::forget(true);
    forget_memory_reading();
}

static void test_saved_prompts() {
    Sandbox box;
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);
    unsetenv(kPromptsVariable);
    saved_prompts_amount(box);
    saved_prompts_fit();
    saved_prompts_starts(box);
    unsetenv("MASON_DATA_HOME");
}
