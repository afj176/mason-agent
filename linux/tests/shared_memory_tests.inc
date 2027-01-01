// Which graphics chip a model runs on, what is free there and what it needs (docs/design/model-fit.md): the engine's
// device list, shared memory, exact needs, and reading large headers.

/// A shell script that stands in for a program of the engine.
static fs::path fake_program(const fs::path& file, const std::string& script) {
    fs::create_directories(file.parent_path());
    std::ofstream(file) << "#!/bin/sh\n" << script;
    fs::permissions(file, fs::perms::owner_all);
    return file;
}

static const char* const kStrixDevices =
    "ggml_vulkan: Found 1 Vulkan devices:\n"
    "ggml_vulkan: 0 = AMD Radeon 8065S (RADV STRIX_HALO) (radv) | uma: 1 | fp16: dot2 | bf16: 1 | warp size: 64\n"
    "Available devices:\n"
    "  Vulkan0: AMD Radeon 8065S (RADV STRIX_HALO) (163840 MiB, 154010 MiB free)\n"
    "  BLAS0: OpenBLAS (0 MiB, 0 MiB free)\n";

/// A computer's own reading: its memory in GiB, and an AMD chip with this much set aside for it.
static SystemGraphics computer_with(double total, double free, double aside, double aside_used, double gtt) {
    SystemGraphics system;
    system.system = {"System memory", free * kGiB, total * kGiB, false};
    GpuAdapter chip;
    chip.name = "AMD Radeon 8065S";
    chip.vendor = "AMD";
    chip.total_bytes = static_cast<int64_t>(aside * kGiB);
    chip.used_bytes = static_cast<int64_t>(aside_used * kGiB);
    chip.gtt_total_bytes = static_cast<int64_t>(gtt * kGiB);
    system.listed = {chip};
    return system;
}

/// A model that needs `weights` GiB, and `gib_at_64k` more for a 64K conversation.
static MemoryProfile model_of(double weights, double gib_at_64k, int holds) {
    MemoryProfile profile;
    profile.weight_bytes = weights * kGiB;
    profile.kv_bytes_per_token = gib_at_64k * kGiB / 65536;
    profile.workspace_bytes = 0.5 * kGiB;
    profile.max_context = holds;
    profile.context_declared = true;
    profile.blocks = 48;
    return profile;
}

static void test_engine_devices() {
    using Engine = MemoryReading::Engine;
    // A shared Vulkan chip: the name keeps its brackets, and entries with no memory are passed over.
    const auto strix = devices::parse(kStrixDevices);
    CHECK(strix && strix->size() == 1 && strix->front().id == "Vulkan0" && strix->front().name == "AMD Radeon 8065S (RADV STRIX_HALO)" && strix->front().total_bytes == 160 * kGiB &&
          strix->front().free_bytes == 154010 * 1048576.0 && strix->front().shared == true);
    const auto cuda = devices::parse("Available devices:\n  CUDA0: NVIDIA GeForce RTX 5090 Laptop GPU (24435 MiB, 23151 MiB free)\n  RPC0: 10.0.0.2:50052 (9000 MiB, 9000 MiB free)\n");
    CHECK(cuda && cuda->size() == 1 && cuda->front().id == "CUDA0" && !cuda->front().shared && devices::backend("CUDA0,CUDA1") == "CUDA");
    const auto none = devices::parse("Available devices:\n  (none)\n");
    CHECK(devices::parse("ggml_vulkan: 0 = A | uma: 1 |\nggml_vulkan: 0 = A | uma: 1 |\nAvailable devices:\n  Vulkan0: A (9 MiB, 9 MiB free)\n")->size() == 1);  // said twice
    CHECK(none && none->empty() && !devices::parse("error: unknown argument") && !devices::parse(""));
    CHECK(short_device_name("AMD Radeon 8065S (RADV STRIX_HALO)") == "Radeon 8065S" && short_device_name("AMD Radeon(TM) 8065S Graphics") == "Radeon 8065S" &&
          short_device_name("AMD Radeon Graphics") == "Radeon Graphics" && short_device_name("NVIDIA GeForce RTX 5090 Laptop GPU") == "RTX 5090 Laptop");

    // A 192 GB computer whose chip has 0.5 GB of its own: 160 GB for models, and one memory, never counted twice.
    const SystemGraphics large = computer_with(188, 178, 0.5, 0.1, 160);
    const MemoryReading shared = devices::combine(strix, "Vulkan", large);
    CHECK(shared.gpu && shared.shared && shared.total_bytes == 160 * kGiB && shared.devices == "Vulkan0" && shared.engine == Engine::Ready && short_device_name(shared.device) == "Radeon 8065S");
    CHECK(shared.free_bytes == 154010 * 1048576.0 && shared.system_free_bytes == 178 * kGiB && shared.free_bytes <= shared.total_bytes);
    // Other apps fill the memory: what is free on the chip is no more than what is free on the computer.
    const MemoryReading busy = devices::combine(strix, "Vulkan", computer_with(188, 20, 0.5, 0.5, 160));
    CHECK(busy.shared && busy.free_bytes == 20 * kGiB);
    // The uma word missing: the total far above the memory of its own says the same.
    auto quiet = strix;
    quiet->front().shared.reset();
    CHECK(devices::combine(quiet, "Vulkan", large).shared);

    // 96 of 128 GB set aside in the BIOS: the system reports 32 GB, and the chip still has its memory.
    const auto aside = devices::parse("ggml_vulkan: 0 = AMD Radeon 8065S (radv) | uma: 1 |\nAvailable devices:\n  Vulkan0: AMD Radeon 8065S (114688 MiB, 112000 MiB free)\n");
    const MemoryReading kept = devices::combine(aside, "Vulkan", computer_with(32, 20, 96, 1, 16));
    CHECK(kept.shared && kept.total_bytes == 112 * kGiB && kept.free_bytes == 112000 * 1048576.0 && kept.aside_total_bytes == 96 * kGiB && kept.aside_free_bytes == 95 * kGiB && kept.system_total_bytes == 32 * kGiB);
    const MemoryProfile seventy = model_of(70, 4, 131072);
    const sizes::Under under70 = [&](const CachePlan& plan) { return configured(seventy, plan); };
    sizes::Placement placed = sizes::place(65536, sizes::Answer::SystemMemory, under70, kept, nullptr, true);
    CHECK(placed.whole && !placed.cpu && !placed.too_big && sizes::best_fit(seventy, kept, nullptr).context == 131072);
    // Too big only above the system's memory and the set-aside memory together.
    const MemoryProfile giant = model_of(125, 4, 131072);
    placed = sizes::place(65536, sizes::Answer::SystemMemory, [&](const CachePlan& plan) { return configured(giant, plan); }, kept, nullptr, true);
    CHECK(placed.too_big);

    // The model that was put on the processor: it takes its largest size, on the graphics chip.
    const MemoryProfile nemo = model_of(54, 8, 131072);
    const sizes::BestFit best = sizes::best_fit(nemo, shared, nullptr);
    CHECK(best.whole && !best.processor && !best.partly && best.context == 131072);
    placed = sizes::place(131072, sizes::Answer::SystemMemory, [&](const CachePlan& plan) { return configured(nemo, plan); }, shared, nullptr, true);
    CHECK(placed.whole && !placed.cpu && placed.cache.layers == -1);
    const std::vector<std::string> args = launch_arguments("llama-server", "/m/nemo.gguf", 8099, "nemo", 131072, false, shared.devices);
    const auto has = [](const std::vector<std::string>& list, const std::string& flag, const std::string& value) {
        for (size_t i = 0; i + 1 < list.size(); i++) if (list[i] == flag && list[i + 1] == value) return true;
        return false;
    };
    CHECK(has(args, "--device", "Vulkan0") && has(args, "--split-mode", "none") && has(args, "-ngl", "999"));
    CHECK(has(launch_arguments("llama-server", "/m/nemo.gguf", 8099, "nemo", 4096, true, "Vulkan0"), "--device", "none"));

    // A card with its own memory comes before a shared chip, however much the chip has.
    const auto both = devices::parse(std::string(kStrixDevices) + "  Vulkan1: AMD Radeon RX 9070 XT (RADV NAVI48) (16304 MiB, 15000 MiB free)\n  Vulkan2: AMD Radeon RX 7600 (RADV NAVI33) (8176 MiB, 8000 MiB free)\n");
    MemoryReading chosen = devices::combine(both, "Vulkan", {{}, {}, large.system, true});
    CHECK(both && both->size() == 3 && !chosen.shared && chosen.devices == "Vulkan1" && chosen.cards.size() == 3);
    // Two cards are used together only when no single one holds the model at a size enough for coding.
    const auto pooled = devices::together(chosen);
    CHECK(pooled && pooled->device == "2 graphics cards" && pooled->devices == "Vulkan1,Vulkan2" && pooled->total_bytes == (16304 + 8176) * 1048576.0 && pooled->free_bytes == 23000 * 1048576.0 - kGiB);
    const LocalModel file{"Model-Q4_K_M", "/m/model.gguf", 1, "Test"};
    const model_card::Room room{chosen, {}, ""};
    CHECK(model_card::room_for(room, file, model_of(6, 2, 131072), "").memory.devices == "Vulkan1");
    CHECK(model_card::room_for(room, file, model_of(15, 2, 131072), "").memory.devices == "Vulkan1,Vulkan2");
    CHECK(has(launch_arguments("s", "/m", 1, "a", 4096, false, "Vulkan1,Vulkan2"), "--device", "Vulkan1,Vulkan2") && !has(launch_arguments("s", "/m", 1, "a", 4096, false, "Vulkan1,Vulkan2"), "--split-mode", "none"));
    CHECK(devices::on(chosen, "Vulkan0").shared && devices::on(chosen, "Vulkan0").devices == "Vulkan0" && !devices::together(shared));

    // NVIDIA: the driver's own numbers are used, and a chip without a total of its own shares the computer's memory.
    SystemGraphics nvidia;
    nvidia.system = {"System memory", 100 * kGiB, 120 * kGiB, false};
    nvidia.nvidia = devices::parse_nvidia("NVIDIA GeForce RTX 5090 Laptop GPU, 20000, 24463\n");
    MemoryReading driver = devices::combine(cuda, "CUDA", nvidia);
    CHECK(!driver.shared && driver.free_bytes == 20000 * 1048576.0 && driver.total_bytes == 24463 * 1048576.0 && devices::measured(*cuda, nvidia));
    nvidia.nvidia = devices::parse_nvidia("NVIDIA GB10, [N/A], [N/A]\n");
    const auto spark = devices::parse("Available devices:\n  CUDA0: NVIDIA GB10 (122572 MiB, 110000 MiB free)\n");
    driver = devices::combine(spark, "CUDA", nvidia);
    CHECK(nvidia.nvidia.size() == 1 && driver.shared && driver.free_bytes == 100 * kGiB && !devices::measured(*spark, nvidia));
    // Intel graphics publish no memory at all; the engine's answer is enough.
    SystemGraphics intel;
    intel.system = {"System memory", 24 * kGiB, 32 * kGiB, false};
    GpuAdapter arc;
    arc.name = "Intel graphics (card0)";
    arc.vendor = "Intel";
    intel.listed = {arc};
    const auto xe = devices::parse("ggml_vulkan: 0 = Intel(R) Arc(tm) 140V Graphics (LNL) (Intel open-source Mesa driver) | uma: 1 |\nAvailable devices:\n  Vulkan0: Intel(R) Arc(tm) 140V Graphics (LNL) (16000 MiB, 15000 MiB free)\n");
    const MemoryReading lunar = devices::combine(xe, "Vulkan", intel);
    CHECK(lunar.gpu && lunar.shared && !sizes::best_fit(model_of(4, 2, 32768), lunar, nullptr).processor);

    // The engine can't use the chip the system lists: Mason says which of the three it is.
    const MemoryReading cpu_build = devices::combine(none, "CPU", large), blind = devices::combine(none, "Vulkan", large);
    SystemGraphics bare = large;
    bare.vulkan_loader = false;
    const MemoryReading no_driver = devices::combine(none, "CPU", bare), unasked = devices::combine(std::nullopt, "", large);
    CHECK(!cpu_build.gpu && cpu_build.engine == Engine::NoBackend && cpu_build.chip && blind.engine == Engine::NoDevice && no_driver.engine == Engine::NoDriver && unasked.engine == Engine::Unasked && unasked.gpu);
    const auto notice = model_card::engine_notice(cpu_build, false);
    CHECK(notice && notice->heading == "Your engine can't use your Radeon 8065S" && notice->text == "The Vulkan engine can. Models would run much faster." && notice->button == "Get the Vulkan engine");
    CHECK(model_card::engine_notice(cpu_build, true)->text == "The Vulkan engine can, and this model would run at full speed.");
    CHECK(model_card::engine_notice(blind, false)->heading == "Your engine can't see your Radeon 8065S" && model_card::engine_notice(blind, false)->button == "Check again" &&
          model_card::engine_notice(blind, false)->text == "Update its graphics driver, then check again.");
    CHECK(model_card::engine_notice(no_driver, false)->text == "Install your system's Vulkan driver, then get the Vulkan engine." && model_card::engine_notice(no_driver, false)->button.empty());
    CHECK(!model_card::engine_notice(shared, false) && !model_card::engine_notice(unasked, false));

    // A build for one maker's chips can't use another's, and no driver changes that: it is the engine to replace.
    SystemGraphics geforce;
    geforce.system = large.system;
    geforce.vulkan_loader = true;
    geforce.nvidia = devices::parse_nvidia("NVIDIA GeForce RTX 5090 Laptop GPU, 20000, 24463\n");
    CHECK(devices::combine(none, "CUDA", large).engine == Engine::NoBackend && devices::combine(none, "HIP", geforce).engine == Engine::NoBackend && devices::combine(none, "ROCM", geforce).engine == Engine::NoBackend);
    CHECK(devices::combine(none, "CUDA", geforce).engine == Engine::NoDevice && devices::combine(none, "HIP", large).engine == Engine::NoDevice && devices::combine(none, "CUDA", bare).engine == Engine::NoDriver);
    // Nothing to use, but only an engine that answered says so.
    const SystemGraphics plain{{}, {}, large.system, true};
    CHECK(devices::combine(none, "CPU", plain).engine == Engine::Ready && devices::combine(std::nullopt, "", plain).engine == Engine::Unasked);

    // Picks and downloads use the same reading: the shared memory once.
    const models_view::Machine machine = models_view::machine_of(shared);
    CHECK(machine.has_gpu() && machine.gpu_shared && machine.gpu_total == 160 * kGiB && models_view::usable_bytes(machine) <= shared.free_bytes && models_view::place(170 * kGiB, machine) == models_view::Placement::Split &&
          models_view::place(200 * kGiB, machine) == models_view::Placement::TooLarge);

    // The engine is a program that is really asked, and one that fails or hangs is not "no graphics chip".
    Sandbox box;
    const std::string server = fake_program(box.base / "engine" / "llama-server", "cat <<'LIST'\n" + std::string(kStrixDevices) + "LIST\n").string();
    const auto asked = devices::ask(server);
    CHECK(asked && asked->size() == 1 && asked->front().shared == true);
    CHECK(!devices::ask(fake_program(box.base / "broken" / "llama-server", "echo 'error: invalid argument' >&2\nexit 1\n").string()) && !devices::ask((box.base / "missing").string()));
    const auto before = std::chrono::steady_clock::now();
    CHECK(program_output({"/bin/sh", "-c", "sleep 30"}, std::chrono::milliseconds(300)).empty() && std::chrono::steady_clock::now() - before < std::chrono::seconds(5));
    const CancelToken stop = make_cancel();
    stop->store(true);
    CHECK(program_output({"/bin/sh", "-c", "sleep 30"}, std::chrono::seconds(20), true, stop).empty() && std::chrono::steady_clock::now() - before < std::chrono::seconds(8));
}

static void test_shared_card() {
    using namespace model_card;
    const MemoryReading shared = devices::combine(devices::parse(kStrixDevices), "Vulkan", computer_with(182.4, 172.8, 0.5, 0.1, 160));
    MemoryProfile profile = model_of(148, 6, 262144);
    const auto at = [&](const Settings& settings) { return configured(profile, settings.cpu ? CachePlan{} : settings.cache); };
    const sizes::Under under = [&](const CachePlan& plan) { return configured(profile, plan); };
    const auto lines = [](const Card& card) {
        std::string text;
        for (const Line& line : card.lines) text += (line.tone == Tone::Good ? "+" : line.tone == Tone::Tight ? "!" : " ") + line.text + "|";
        return text;
    };
    const Room room{shared, {}, ""};
    // Fits: one memory, shared by name (board 1).
    profile = model_of(54, 4, 65536);
    Card card = model_card::card("Nemo", "/m/n.gguf", placed(65536, sizes::Answer::SystemMemory, under, shared, nullptr, true), at, std::nullopt, false, room);
    CHECK(card.label == "Best fit for this computer" && card.lines.size() == 3 && card.lines[1].text == "All on your Radeon 8065S, full speed" && ends_with(card.lines[2].text, " of 160.0 GB shared memory"));
    CHECK(starts_with(card.sentence, "Your Radeon 8065S shares this computer's memory. Other apps are using ") && ends_with(card.sentence, " GB of it.") && !card.question && !card.notice);

    // Too big for the chip (board 2): the overflow runs on the processor, in the same memory.
    profile = model_of(80, 40, 131072);
    const Settings big = placed(131072, sizes::Answer::SystemMemory, under, shared, nullptr, true);
    card = model_card::card("Large", "/m/l.gguf", big, at, std::nullopt, false, room);
    CHECK(big.cache.layers > 0 && card.question && card.question->options.size() == 2 && ends_with(card.question->title, " too big for your Radeon 8065S. How should it fit?"));
    if (card.question) CHECK(starts_with(card.question->options[0].title, "Run ") && ends_with(card.question->options[0].title, " GB on the processor") && starts_with(card.question->options[1].hint, "Stays on the graphics chip at full speed. "));
    CHECK(ends_with(card.lines[1].text, " GB runs on the processor, slower replies") && card.lines[1].tone == Tone::Tight && ends_with(card.lines[2].text, " GB of shared memory in all"));
    CHECK(card.sentence == "Your Radeon 8065S can use up to 160.0 GB of this computer's memory.");

    // Nothing fits (board 4), whether Mason or the user chose the size.
    profile = model_of(243, 4, 131072);
    for (int size : {16384, 65536, 131072}) {
        card = model_card::card("Huge", "/m/h.gguf", placed(size, sizes::Answer::SystemMemory, under, shared, nullptr, true), at, std::nullopt, false, room);
        CHECK(card.label == "Too big for this computer" && card.label_tone == Tone::Over && starts_with(card.headline, "Needs ") && lines(card) == "!This computer has 173.2 GB free for a model|!It is likely to fail or stop responding if you load it|");
        CHECK(card.buttons.size() == 1 && card.buttons[0].text == "Load anyway" && !card.buttons[0].accent && !card.question);
        CHECK(std::all_of(card.chips.begin(), card.chips.end(), [](const Chip& chip) { return chip.line == "Too big for this computer" && chip.tone == Tone::Over; }));
    }

    // An engine that can't use the chip (board 3): system memory, the largest size that fits, and the notice.
    const MemoryReading cpu_build = devices::combine(devices::parse("Available devices:\n  (none)\n"), "CPU", computer_with(182.4, 172.8, 0.5, 0.1, 160));
    profile = model_of(54, 4, 131072);
    const sizes::BestFit best = sizes::best_fit(profile, cpu_build, nullptr);
    CHECK(best.processor && best.whole && best.context == 131072);
    card = model_card::card("Nemo", "/m/n.gguf", placed(131072, sizes::Answer::SystemMemory, under, cpu_build, nullptr, true), at, std::nullopt, false, {cpu_build, {}, ""});
    CHECK(card.notice && card.notice->text == "The Vulkan engine can, and this model would run at full speed." && card.label == "Largest that fits in memory" && card.lines[1].text == "Runs on the processor, slowest" &&
          card.lines[1].tone == Tone::Tight && ends_with(card.lines[2].text, " of 182.4 GB system memory") && card.sentence == "Other apps are using 9.6 GB of system memory.");
    CHECK(card.buttons.size() == 1 && card.buttons[0].text == "Load model" && !card.buttons[0].accent && card.chips.back().line == "Largest that fits" && card.chips.back().tone == Tone::Tight && !card.question);
    // An engine that was not asked is not claimed to be on the chip.
    const MemoryReading unasked = devices::combine(std::nullopt, "", computer_with(182.4, 172.8, 0.5, 0.1, 160));
    card = model_card::card("Nemo", "/m/n.gguf", placed(131072, sizes::Answer::SystemMemory, under, unasked, nullptr, true), at, std::nullopt, false, {unasked, {}, ""});
    CHECK(!card.notice && card.lines[1].text == "Checked when it loads");

    // One answer is no question: when only packing is left, the placement line says it.
    profile = model_of(10, 4, 131072);
    MemoryReading cramped{"NVIDIA GeForce RTX 5090 Laptop GPU", 18.2 * kGiB, 24 * kGiB, true};
    cramped.system_free_bytes = 0.2 * kGiB;
    card = model_card::card("Coder", "/m/c.gguf", placed(131072, sizes::Answer::SystemMemory, under, cramped, nullptr, true), at, std::nullopt, false, {cramped, {}, ""});
    CHECK(!card.question && card.lines[1].text == "All on your RTX 5090 Laptop, conversation packed tighter");

    // A million is a size like any other: on a shared chip, and on a card with room for it.
    MemoryReading discrete{"NVIDIA RTX PRO 6000", 95 * kGiB, 96 * kGiB, true};
    discrete.system_free_bytes = 100 * kGiB;
    discrete.devices = "CUDA0";
    profile = model_of(54, 1, 1048576);
    for (const MemoryReading& memory : {shared, discrete}) {
        const sizes::CustomSize typed = sizes::custom_size("1m", profile, "Nemo");
        CHECK(typed.tokens == 1048576 && parse_context_size("1m") == 1048576 && sizes::best_fit(profile, memory, nullptr).context == 1048576);
        const Settings million = placed(1048576, sizes::Answer::SystemMemory, under, memory, nullptr, true);
        card = model_card::card("Nemo", "/m/n.gguf", million, at, std::nullopt, false, {memory, {}, ""});
        CHECK(million == (Settings{1048576, false, {}}) && card.label == "Best fit for this computer" && card.headline == "1M context" && !card.question && !card.notice);
        CHECK(card.lines.size() == 3 && std::all_of(card.lines.begin(), card.lines.end(), [](const Line& line) { return line.tone == Tone::Good; }));
        const auto one = std::find_if(card.chips.begin(), card.chips.end(), [](const Chip& chip) { return chip.tokens == 1048576; });
        CHECK(one != card.chips.end() && one->line == "Best fit" && one->tone == Tone::Good && one->chosen);
        const std::vector<std::string> args = launch_arguments("llama-server", "/m/n.gguf", 8099, "n", million.context, million.cpu, memory.devices);
        const auto flag = std::find(args.begin(), args.end(), "-c");
        CHECK(flag != args.end() && *(flag + 1) == "1048576");
    }
    // Memory comes back once. What a model on the chip held of the memory set aside in the BIOS is not the system's.
    MemoryReading aside = shared;
    aside.total_bytes = 112 * kGiB;
    aside.free_bytes = 40 * kGiB;
    aside.system_total_bytes = 32 * kGiB;
    aside.system_free_bytes = 14 * kGiB;
    aside.aside_total_bytes = 96 * kGiB;
    aside.aside_free_bytes = 26 * kGiB;
    Room holding{aside, {{"A", "/m/a.gguf", 72 * kGiB, true, 72 * kGiB, "Vulkan0"}}, ""};
    const MemoryReading after = holding.free_for("/m/b.gguf");
    CHECK(after.free_bytes == 112 * kGiB && after.aside_free_bytes == 96 * kGiB && after.system_free_bytes == 16 * kGiB);
    // Seen from the processor, that part is not in the system's memory either.
    CHECK(holding.processor().loaded[0].bytes == 2 * kGiB && holding.processor().other_apps() == 16 * kGiB);
    holding.loaded[0].devices.clear();
    CHECK(holding.free_for("/m/b.gguf").aside_free_bytes == 26 * kGiB && holding.free_for("/m/b.gguf").system_free_bytes == 32 * kGiB);

    // The bar keeps the context's part when the file is larger than what the chip holds of it.
    needs::Table table;
    table.figures[needs::Table::name("f16", false, -1, 65536)] = {40 * 1024, 5 * 1024, 1024, 12 * 1024};
    profile = model_of(54, 4, 65536);
    profile.exact = std::make_shared<const needs::Table>(table);
    card = model_card::card("Nemo", "/m/n.gguf", {65536, false, {}}, at, std::nullopt, false, {discrete, {}, ""});
    CHECK(card.segments.size() == 3 && card.segments[2].kind == Segment::Kind::Context && std::abs(card.segments[2].share - 6 / 96.0) < 1e-6 && std::abs(card.segments[1].share - 40 / 96.0) < 1e-6);

    // A long load of a large file is not a stuck one.
    CHECK(load_minutes(0) == 5 && load_minutes(1) == 6 && load_minutes(5LL << 30) == 6 && load_minutes((5LL << 30) + 1) == 7 && load_minutes(243LL << 30) == 54);
}

/// Which cards a model goes on: every one is seen with what the models that leave give back.
static void test_several_cards() {
    using namespace model_card;
    const auto card = [](const std::string& id, double free, double total) {
        MemoryReading reading{"NVIDIA RTX " + id, free * kGiB, total * kGiB, true};
        reading.devices = id;
        reading.system_free_bytes = 60 * kGiB;
        reading.system_total_bytes = 64 * kGiB;
        return reading;
    };
    const auto computer = [](const std::vector<MemoryReading>& cards, size_t first) {
        MemoryReading reading = cards[first];
        reading.cards = cards;
        return reading;
    };
    const LocalModel file{"Model-Q4_K_M", "/m/model.gguf", 1, "Test"};
    const auto where = [&](const Room& room, const MemoryProfile& profile, const ModelRecord* record = nullptr, bool as_it_runs = true) { return room_for(room, file, profile, "", record, as_it_runs).memory.devices; };
    // The model in use leaves the larger card, which has the most free then though the other has it now.
    const MemoryReading now = computer({card("CUDA0", 4, 24), card("CUDA1", 11, 12)}, 1);
    const Room busy{now, {{"Old", "/m/old.gguf", 19 * kGiB, true, 0, "CUDA0"}}, ""};
    CHECK(where(busy, model_of(6, 2, 131072)) == "CUDA0" && room_for(busy, file, model_of(6, 2, 131072), "").free_for(file.path).free_bytes == 23 * kGiB);
    // One that is not in use stays, and so does what it holds.
    Room staying = busy;
    staying.loaded[0].in_use = false;
    CHECK(where(staying, model_of(6, 2, 131072)) == "CUDA1");
    // What it is too big for each alone at the coding floor goes on both, with what leaves counted there too.
    CHECK(where(busy, model_of(28, 2, 131072)) == "CUDA0,CUDA1" && room_for(busy, file, model_of(28, 2, 131072), "").free_for(file.path).free_bytes == 33 * kGiB);
    // A size that just fits stays on one card.
    const Room empty{computer({card("CUDA0", 23, 24), card("CUDA1", 11, 12)}, 0), {}, ""};
    const int floor = sizes::coding_floor();
    const MemoryProfile tight = model_of(20.5, 1.0 * 65536 / floor, 131072);
    CHECK(sizes::judge(tight, empty.memory, floor, nullptr) == sizes::Verdict::JustFits && where(empty, tight) == "CUDA0");
    // The record says what a start would: one that failed there for want of memory needs both.
    ModelRecord failed;
    failed.contexts[floor].start_failures = failed.contexts[floor * 2].start_failures = 1;
    CHECK(where(empty, tight, &failed) == "CUDA0,CUDA1");
    // A model that holds less than the coding floor is judged at all it holds.
    CHECK(where(empty, model_of(20, 30, 4096)) == "CUDA0");
    // A loaded model is seen where it runs, and another size of it where a start would put it.
    Room own{computer({card("CUDA0", 23, 24), card("CUDA1", 3, 12)}, 0), {{"Model", file.path, 8 * kGiB, true, 0, "CUDA1"}}, ""};
    CHECK(where(own, model_of(6, 2, 131072)) == "CUDA1" && where(own, model_of(6, 2, 131072), nullptr, false) == "CUDA0");
    // One on two cards holds half of itself on each, and 1 GiB of the second is kept again when it leaves.
    Room pooled{computer({card("CUDA0", 0, 24), card("CUDA1", 1, 24)}, 1), {{"Old", "/m/old.gguf", 40 * kGiB, true, 0, "CUDA0,CUDA1"}}, ""};
    CHECK(pooled.held(pooled.loaded[0]) == 20 * kGiB && pooled.free_for(file.path).free_bytes == 21 * kGiB);
    const Room both = room_for(pooled, file, model_of(30, 2, 131072), "");
    CHECK(both.memory.devices == "CUDA0,CUDA1" && both.held(pooled.loaded[0]) == 40 * kGiB && both.free_for(file.path).free_bytes == 40 * kGiB);
    // A shared chip comes after a card with its own memory, however much is free there.
    MemoryReading chip = card("Vulkan1", 60, 64);
    chip.shared = true;
    CHECK(where({computer({card("Vulkan0", 6, 8), chip}, 0), {}, ""}, model_of(6, 2, 131072)) == "Vulkan0");
}

/// A size that is enough for coding and just fits comes before a smaller one with room to spare.
static void test_just_enough_for_coding() {
    using sizes::Verdict;
    const int floor = sizes::coding_floor();
    const double each = 65536.0 / floor;  // GiB for a floor-sized conversation, as model_of takes it
    const std::string name = context_label(floor);
    const LocalModel file{"Model-Q4_K_M", "/m/model.gguf", 1, "Test"};
    // The most memory in which the coding floor fits with no reserve left.
    const auto snug = [&](const MemoryProfile& profile, MemoryReading memory) {
        while (sizes::judge(profile, memory, floor, nullptr) == Verdict::Fits) memory.free_bytes -= 0.05 * kGiB;
        return memory;
    };
    const MemoryReading card{"NVIDIA RTX 4090", 24 * kGiB, 24 * kGiB, true}, system{"System memory", 24 * kGiB, 24 * kGiB, false};
    // A conversation of 4 GiB leaves no room for twice the floor, one of half a GiB does.
    const MemoryProfile wide = model_of(8, 4 * each, 4 * floor), narrow = model_of(8, 0.5 * each, 4 * floor);
    for (const MemoryReading& whole : {card, system}) {
        const std::string where = whole.gpu ? "the graphics card" : "in system memory";
        MemoryReading now = snug(wide, whole);
        CHECK(sizes::judge(wide, now, floor / 2, nullptr) == Verdict::Fits && sizes::judge(wide, now, floor, nullptr) == Verdict::JustFits && sizes::judge(wide, now, 2 * floor, nullptr) == Verdict::TooBig);
        sizes::BestFit best = sizes::best_fit(wide, now, nullptr);
        CHECK(best.context == floor && !best.whole && !best.partly && !best.too_big && best.processor == !whole.gpu && best.largest && best.why == "just fits " + where);
        // Every list says the same.
        CHECK(model_card::fits(wide, now).text == "Just fits at " + name && sizes::summarize_fit(file, wide, now).note == "just fits at " + name);
        const discover::Fit found = discover::placed(HubBuild{}, 8 * kGiB, wide, now, nullptr);
        CHECK(found.room == floor && found.tight && found.wholly());
        // Once it failed to start there it is the largest that fits again.
        ModelRecord failed;
        failed.contexts[floor].start_failures = 1;
        if (whole.gpu) CHECK(sizes::best_fit(wide, now, &failed).context == floor / 2);
        // Of two that just fit it is the smaller one, which isn't called the largest.
        now = snug(narrow, whole);
        best = sizes::best_fit(narrow, now, nullptr);
        CHECK(sizes::judge(narrow, now, 2 * floor, nullptr) == Verdict::JustFits && best.context == floor && !best.largest);
        // Where one with the reserve is enough for coding, nothing changes.
        now.free_bytes += 1.5 * kGiB;
        CHECK(sizes::best_fit(narrow, now, nullptr).whole);
    }
    // A model that holds less than the floor keeps the largest that fits.
    MemoryProfile small = wide;
    small.max_context = floor / 2;
    CHECK(sizes::best_fit(small, snug(wide, card), nullptr).context == floor / 2 && sizes::best_fit(small, snug(wide, card), nullptr).whole);
}

/// The coding floor is too big for the computer: the largest smaller size that isn't.
static void test_below_the_floor() {
    const int floor = sizes::coding_floor();
    const double each = 65536.0 / floor;  // GiB for a floor-sized conversation, as model_of takes it
    const LocalModel file{"Model-Q4_K_M", "/m/model.gguf", 1, "Test"};
    // On the processor: 20 GiB free, 16 for the file, and 8 more at the floor. Half of that just fits.
    const MemoryReading system{"System memory", 20.8 * kGiB, 32 * kGiB, false};
    MemoryProfile profile = model_of(16, 8 * each, 131072);
    sizes::BestFit best = sizes::best_fit(profile, system, nullptr);
    CHECK(best.processor && !best.too_big && best.context == floor / 2 && sizes::judge(profile, system, floor, nullptr) == sizes::Verdict::TooBig && best.why == "just fits in system memory");
    CHECK(model_card::fits(profile, system).text == "Just fits at " + context_label(floor / 2) && sizes::summarize_fit(file, profile, system).note == "just fits at " + context_label(floor / 2));
    // Partly on a card: what leaves it has to fit in the system memory that is free.
    MemoryReading card{"NVIDIA RTX 4070", 11 * kGiB, 12 * kGiB, true};
    card.system_free_bytes = 9 * kGiB;
    card.system_total_bytes = 32 * kGiB;
    profile = model_of(16, 8 * each, 131072);
    best = sizes::best_fit(profile, card, nullptr);
    const auto at = [&](int size) { return sizes::place(size, sizes::Answer::SystemMemory, [&](const CachePlan& plan) { return configured(profile, plan); }, card, nullptr, true); };
    CHECK(at(floor).too_big && !best.too_big && best.partly && best.context < floor && !at(best.context).too_big && at(best.context * 2).too_big);
    CHECK(model_card::fits(profile, card).text == "Spills at " + context_label(best.context));
    // Nothing fits at any size: only then is the model too big.
    profile = model_of(60, 8 * each, 131072);
    CHECK(sizes::best_fit(profile, card, nullptr).too_big && sizes::best_fit(profile, system, nullptr).too_big && model_card::fits(profile, card).text == "Too big for this computer");
}

/// The engine is started with the memory arguments its needs were worked out with.
static void test_same_memory_arguments() {
    const auto facts = [](const std::vector<std::string>& args) {
        std::map<std::string, std::string> found;
        for (size_t i = 0; i + 1 < args.size(); i++) {
            for (const char* flag : {"-c", "--parallel", "--device", "--split-mode", "-ngl", "-b", "-ub", "-ctk", "-ctv", "-fa"}) {
                if (args[i] == flag) found[flag] = args[i + 1];
            }
        }
        return found;
    };
    for (const char* ids : {"Vulkan0", "CUDA0,CUDA1"}) {
        for (const char* kv : {"f16", "q8_0", "q4_0"}) {
            for (const bool cpu : {false, true}) {
                auto start = launch_arguments("llama-server", "/m/n.gguf", 8099, "n", 65536, cpu, cpu ? "" : ids);
                CachePlan{cpu ? "f16" : kv, -1}.apply(start);
                const auto asked = facts(needs::arguments("llama-fit-params", "/m/n.gguf", ids, kv, cpu, 65536)), started = facts(start);
                // Only the question leaves the processor's own arrangement out, so that every weight is counted.
                const auto question = needs::arguments("llama-fit-params", "/m/n.gguf", ids, kv, cpu, 65536);
                CHECK(std::count(question.begin(), question.end(), "--no-repack") == (cpu ? 1 : 0) && std::count(start.begin(), start.end(), "--no-repack") == 0);
                CHECK(asked == started && started.at("--parallel") == "1" && started.count("--split-mode") == (!cpu && std::string(ids) == "Vulkan0") && started.count("-ctk") == (!cpu && std::string(kv) != "f16"));
            }
        }
    }
}

static void test_exact_needs() {
    using needs::Table;
    const char* printed = "llama_params_fit: something\nVulkan0 16332 835 1575\nHost 469 0 126\n";
    const auto chip = needs::parse(printed, false);
    CHECK(chip && chip->model == 16332 && chip->context == 835 && chip->compute == 1575 && chip->host == 595);
    const auto two = needs::parse("CUDA0 100 20 3\nCUDA1 200 40 6\nHost 5 0 5\n", false);
    CHECK(two && two->model == 300 && two->context == 60 && two->compute == 9 && two->host == 10);
    const auto cpu = needs::parse("Host 16800 835 300\n", true);
    CHECK(cpu && cpu->model == 16800 && cpu->host == 0 && !needs::parse("error: no such file\n", false) && !needs::parse("Host 5 0 5\n", false));

    // Measured only on the chip, the processor's figure is all of it, with the engine's own part there.
    Table chip_only;
    chip_only.figures[Table::name("f16", false, -1, 32768)] = {1000, 100, 50, 10};
    CHECK(chip_only.bytes({}, true, 32768, 48) == 1160 * 1048576.0 && chip_only.context_bytes({}, true, 32768, 48) == 150 * 1048576.0 && !chip_only.bytes({}, true, 65536, 48));
    chip_only.figures[Table::name("f16", true, -1, 32768)] = {1010, 100, 30, 0};
    CHECK(chip_only.bytes({}, true, 32768, 48) == 1140 * 1048576.0);

    // Between two sizes it lies on the line between them; outside them nothing is made up.
    Table table;
    table.figures[Table::name("f16", false, -1, 32768)] = {1000, 100, 50, 10};
    table.figures[Table::name("f16", false, -1, 65536)] = {1000, 200, 70, 30};
    const auto middle = table.at("f16", false, -1, 49152);
    CHECK(middle && middle->model == 1000 && middle->context == 150 && middle->compute == 60 && middle->host == 20 && !table.at("f16", false, -1, 131072) && !table.at("f16", true, -1, 49152));
    // What the engine keeps in system memory counts where that is the chip's memory too, and only there.
    CHECK(table.bytes({}, false, 49152, 48) == 1210 * 1048576.0 && table.bytes({}, false, 49152, 48, true) == 1230 * 1048576.0);
    MemoryProfile profile = model_of(1, 1, 65536);
    profile.exact = std::make_shared<const Table>(table);
    MemoryReading own{"Card", 20 * kGiB, 24 * kGiB, true}, shared = own;
    shared.shared = true;
    CHECK(std::abs(assess(profile, own, 65536).low_gib - 1270 / 1024.0) < 1e-9 && assess(profile, own, 65536).high_gib == assess(profile, own, 65536).low_gib);
    CHECK(std::abs(assess(profile, shared, 65536).low_gib - 1300 / 1024.0) < 1e-9);

    // The whole way, with a stand-in tool: measured once for each size, kept, and a failure is not asked again.
    Sandbox box;
    const std::string server = fake_program(box.base / "bin" / "llama-server", "exit 0\n").string();
    CHECK(needs::tool(server).empty() && !needs::measure((box.base / "m.gguf").string(), server, "Vulkan0", false, {4096}, nullptr, box.home));
    fake_program(box.base / "bin" / "llama-fit-params", "echo \"$@\" >> '" + (box.base / "asked").string() + "'\ncase \"$*\" in *'-c 8192'*) exit 1;; esac\necho 'Vulkan0 16332 835 1575'\necho 'Host 469 0 126'\n");
    const std::string model = (box.base / "m.gguf").string();
    std::ofstream(model) << "x";
    CHECK(needs::measure(model, server, "Vulkan0", false, {4096, 8192, 16384}, nullptr, box.home));
    const auto kept = needs::find(model, server, "Vulkan0", box.home);
    CHECK(kept && kept->figures.size() == 2 && kept->at("f16", false, -1, 8192) && fs::exists(box.home / needs::kFile) && !needs::find(model, server, "CUDA0", box.home));
    CHECK(!needs::measure(model, server, "Vulkan0", false, {4096, 8192, 16384}, nullptr, box.home));
    const std::string asked = read_file(box.base / "asked");
    CHECK(std::count(asked.begin(), asked.end(), '\n') == 3 && asked.find("-c 4096 -ngl 999 -b 2048 -ub 1024 --parallel 1 --device Vulkan0 --split-mode none") != std::string::npos && asked.find("--fit-print on") != std::string::npos);
    // Three sizes say enough about a model; a small one has fewer.
    MemoryProfile size;
    size.context_declared = true;
    const auto few = [&](int most) { size.max_context = most; return needs::few_sizes(size); };
    CHECK((few(262144) == std::vector<int>{ladder_steps(size).front(), 131072, 262144}) && (few(131072) == std::vector<int>{ladder_steps(size).front(), 131072}) && few(32768).back() == 32768 && few(32768).size() == 2);
    // A file that changed is another file.
    std::ofstream(model) << "longer";
    CHECK(!needs::find(model, server, "Vulkan0", box.home));
}

static void test_large_headers() {
    Sandbox box;
    setenv("MASON_DATA_HOME", box.home.c_str(), 1);
    // Over 16 MiB of header: a vocabulary and more than a million merges come before the chat templates.
    const auto facts = [](GgufHeader& header) -> GgufHeader& {
        return header.text("general.architecture", "llama").u32("llama.block_count", 32).u32("llama.context_length", 1048576).u32("llama.attention.head_count", 32).u32("llama.embedding_length", 4096);
    };
    GgufHeader large;
    facts(large).words("tokenizer.ggml.tokens", 262144).words("tokenizer.ggml.merges", 1100000).text("tokenizer.chat_template", "{{ messages }}")
        .text("tokenizer.chat_template.tool_use", "{% for call in message.tool_calls %}<tool_call>{{ call }}{% endfor %}<think>");
    const fs::path file = box.base / "models" / "Large-Q8_0.gguf";
    large.write(file, 40'000'000);
    CHECK(large.body.size() > 16u * 1024 * 1024);
    const auto began = std::chrono::steady_clock::now();
    const MemoryProfile read = read_gguf_profile(file);
    CHECK(std::chrono::steady_clock::now() - began < std::chrono::seconds(3));
    CHECK(!read.unreadable && read.context_declared && read.max_context == 1048576 && read.blocks == 32 && read.chat_template.find("<tool_call>") != std::string::npos && read.chat_template.find("messages") != std::string::npos);
    const LocalModel model{"Large-Q8_0", file.string(), 40'000'000, "Test"};
    const DeclaredAbilities said = abilities::known(model, box.home);
    CHECK(said.tool_calls == true && said.thinks() && !said.unreadable && said.context_train == 1048576);

    // A value that can't be read keeps what came before it.
    GgufHeader cut;
    facts(cut);
    GgufHeader::put_text(cut.body, "tokenizer.ggml.tokens");
    GgufHeader::put<uint32_t>(cut.body, 9);
    GgufHeader::put<uint32_t>(cut.body, 8);
    GgufHeader::put<uint64_t>(cut.body, 1ull << 60);
    cut.count++;
    cut.write(box.base / "models" / "Cut-Q8_0.gguf", 8192);
    const MemoryProfile partial = read_gguf_profile(box.base / "models" / "Cut-Q8_0.gguf");
    CHECK(!partial.unreadable && partial.architecture == "llama" && partial.context_declared && partial.max_context == 1048576 && partial.blocks == 32);
    // Nothing at all: it could not be read, which is not the same as a file that says nothing.
    std::ofstream(box.base / "models" / "Junk.gguf") << "not a model";
    CHECK(read_gguf_profile(box.base / "models" / "Junk.gguf").unreadable);
    const auto cannot = model_card::can_do(abilities::known({"Junk", (box.base / "models" / "Junk.gguf").string(), 11, "Test"}, box.home));
    CHECK(cannot.size() == 1 && cannot[0].text == "Couldn't read what it can do" && !cannot[0].yes);

    // An empty list of effort levels leaves what the file said, also from an answer an earlier version kept.
    DeclaredAbilities server;
    server.source = "llama.cpp";
    server.tool_calls = true;
    abilities::remember(abilities::key_of_file(file.string()), server, box.home);
    CHECK(abilities::known(model, box.home).thinks());
    server.reasoning = {"none"};
    abilities::remember(abilities::key_of_file(file.string()), server, box.home);
    CHECK(abilities::known(model, box.home).thinks());

    // The companion file says what it reads: one with only an audio encoder doesn't make a model read images.
    const auto companion = [&](const std::string& folder, bool audio_only) {
        GgufHeader text, reader;
        facts(text).text("tokenizer.chat_template", "{{ message.tool_calls }}").write(box.base / folder / "Voice-Q8_0.gguf", 5'000'000);
        reader.text("general.architecture", "clip");
        if (audio_only) {
            GgufHeader::put_text(reader.body, "clip.has_audio_encoder");
            GgufHeader::put<uint32_t>(reader.body, 7);
            GgufHeader::put<uint8_t>(reader.body, 1);
            reader.count++;
        }
        reader.write(box.base / folder / "mmproj-Voice.gguf", 1'000'000);
        return abilities::known({"Voice-Q8_0", (box.base / folder / "Voice-Q8_0.gguf").string(), 5'000'000, "Test"}, box.home);
    };
    const DeclaredAbilities hears = companion("hears", true), sees = companion("sees", false);
    CHECK(!hears.reads_images() && hears.audio == true && sees.reads_images());

    // A Transformers folder's templates: a list of named ones, or a file of its own.
    const auto folder = [&](const std::string& name, const std::string& file_name, const std::string& text) {
        const fs::path at = box.base / "hf" / name;
        fs::create_directories(at);
        std::ofstream(at / "config.json") << R"({"model_type": "llama", "architectures": ["LlamaForCausalLM"], "max_position_embeddings": 8192})";
        std::ofstream(at / file_name) << text;
        LocalModel one{name, at.string(), 1, "Test"};
        one.transformers = true;
        return abilities::known(one, box.home);
    };
    CHECK(folder("named", "tokenizer_config.json", R"({"chat_template": [{"name": "default", "template": "{{ messages }}"}, {"name": "tool_use", "template": "{{ message.tool_calls }}"}]})").tool_calls == true);
    CHECK(folder("jinja", "chat_template.jinja", "{% if tools %}{{ tools }}{% endif %}{% if enable_thinking %}<think>{% endif %}").thinks());
    // A folder whose files are not what they should be is a model Mason can't read, not the end of the scan.
    CHECK(folder("odd", "tokenizer_config.json", R"(["not", "an", "object"])").tool_calls != true);
    std::ofstream(box.base / "hf" / "odd" / "config.json") << "[1, 2]";
    std::ofstream(box.base / "hf" / "odd" / "model.safetensors") << "x";
    LocalModel odd{"odd", (box.base / "hf" / "odd").string(), 1, "Test"};
    odd.transformers = true;
    CHECK(abilities::known(odd, box.home).architecture.empty() && !read_profile(odd).estimated());
    CHECK(scan_models({{ModelFolder::Kind::Added, "hf", box.base / "hf"}}).size() == 1);
    CHECK(folder("json", "chat_template.json", R"({"chat_template": "{{ message.tool_calls }}"})").tool_calls == true);
    unsetenv("MASON_DATA_HOME");
}
