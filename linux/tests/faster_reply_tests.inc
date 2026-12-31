// Replies come sooner when something guesses ahead, and a model with experts is split by them
// (docs/design/faster-replies.md). shared/tests/faster-replies.json holds the cases every platform runs.

namespace faster_replies {
constexpr double kMiB = 1048576.0;
const json& shared() {
    static const json cases = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "faster-replies.json"));
    return cases;
}
/// The environment variables of a person's own choice for the engine, out of the way while a test runs.
struct Unset {
    std::map<std::string, std::string> had;
    Unset() {
        for (const char* name : {"LLAMA_ARG_SPEC_TYPE", "LLAMA_ARG_N_CPU_MOE"}) {
            if (const char* value = std::getenv(name)) had[name] = value;
            unsetenv(name);
        }
    }
    ~Unset() {
        for (const auto& [name, value] : had) setenv(name.c_str(), value.c_str(), 1);
    }
};
/// A model file with these header values and tensors.
void write(const fs::path& file, const json& one) {
    std::string out, list;
    GgufHeader values;
    for (const auto& [key, value] : one["values"].items()) value.is_string() ? values.text(key, value) : values.u32(key, value);
    uint64_t end = 0;
    for (const json& tensor : one["tensors"]) {
        GgufHeader::put_text(list, tensor[0]);
        GgufHeader::put<uint32_t>(list, 1);
        GgufHeader::put<uint64_t>(list, tensor[1]);
        GgufHeader::put<uint32_t>(list, tensor[2]);
        GgufHeader::put<uint64_t>(list, tensor[3]);
        end = std::max(end, tensor[3].get<uint64_t>() + tensor[1].get<uint64_t>() * 4);
    }
    GgufHeader::put<uint32_t>(out, 0x46554747);
    GgufHeader::put<uint32_t>(out, 3);
    GgufHeader::put<uint64_t>(out, one["tensors"].size());
    GgufHeader::put<uint64_t>(out, values.count);
    out += values.body + list;
    fs::create_directories(file.parent_path());
    std::ofstream(file, std::ios::binary) << out;
    fs::resize_file(file, (out.size() + 31) / 32 * 32 + end);
}
std::vector<double> bytes(const json& mib) {
    std::vector<double> all;
    for (const json& one : mib) all.push_back(one.get<double>() * kMiB);
    return all;
}
MemoryProfile model(const json& one, int tokens) {
    MemoryProfile profile;
    gguf::Tensors tensors;
    tensors.rest = one["rest"].get<double>() * kMiB;
    tensors.has_output = true;
    tensors.layers = bytes(one["layers"]);
    tensors.experts = bytes(one["experts"]);
    profile.blocks = one["blocks"];
    profile.experts = !tensors.experts.empty();
    profile.context_declared = true;
    profile.max_context = tokens;
    if (const json& ahead = one["prediction"]; ahead.is_object()) {
        profile.prediction = Prediction{ahead["layers"], 0, ahead["kvBytesPerToken"], ahead["hidden"]};
        for (size_t i = tensors.layers.size() - static_cast<size_t>(profile.prediction->layers); i < tensors.layers.size(); i++) profile.prediction->weight_bytes += std::exchange(tensors.layers[i], 0);
    }
    profile.weight_bytes = tensors.chip();
    profile.tensors = tensors;
    needs::Table table;
    const json& figure = one["figure"];
    table.figures[needs::Table::name("f16", false, -1, tokens)] = {figure["model"], figure["context"], figure["compute"], figure["host"]};
    profile.exact = std::make_shared<const needs::Table>(table);
    return profile;
}
std::string said(const CachePlan& plan, bool cpu) {
    return std::string(cpu ? "processor" : "chip") + " " + plan.kv + " layers " + std::to_string(plan.layers) + " experts out " + std::to_string(plan.experts_out) + (plan.predicts ? " predicts" : "");
}
}  // namespace faster_replies

void test_faster_replies_words() {
    using namespace faster_replies;
    const Unset unset;
    Sandbox box;
    for (const json& one : shared()["engines"]) {
        const EngineOptions wanted{one["cacheRam"], one["guessAhead"], one["predicts"], one["expertsOut"]};
        if (!(engine_options::parse(one["help"]) == wanted)) std::cerr << "  what a build's help says: " << one["name"] << "\n";
        CHECK(engine_options::parse(one["help"]) == wanted);
    }
    for (const json& one : shared()["guesses"]) CHECK(engine_options::guessing(one["conversation"], one["layers"]) == one["arguments"].get<std::vector<std::string>>());

    // A build is asked once, and told only what its help lists.
    const auto engine = [&](const std::string& name, const std::string& help) { return fake_program(box.base / name / "llama-server", "echo asked >> \"$0.asked\"\necho '" + help + "'\n").string(); };
    const std::string current = engine("current", "--spec-type none,draft-mtp,ngram-mod   kinds, -ncmoe, --n-cpu-moe N   experts");
    const EngineOptions has{false, true, true, true};
    CHECK(engine_options::of(current) == EngineOptions{});  // one that wasn't asked yet counts as a current one
    CHECK(engine_options::ask(current) == has && engine_options::ask(current) == has && engine_options::of(current) == has && read_file(current + ".asked") == "asked\n");
    setenv("LLAMA_ARG_SPEC_TYPE", "none", 1);
    CHECK((engine_options::of(current) == EngineOptions{false, false, false, true}));  // someone who chose the kinds for the engine gets those
    unsetenv("LLAMA_ARG_SPEC_TYPE");
    setenv("LLAMA_ARG_N_CPU_MOE", "3", 1);
    CHECK((engine_options::of(current) == EngineOptions{false, true, true, false}));
    unsetenv("LLAMA_ARG_N_CPU_MOE");
    CHECK(engine_options::ask((box.base / "none").string()) == engine_options::kNone && engine_options::ask("") == engine_options::kNone);
}

void test_faster_replies_files() {
    using namespace faster_replies;
    Sandbox box;
    int number = 0;
    for (const json& one : shared()["files"]) {
        const fs::path file = box.base / ("file-" + std::to_string(++number) + ".gguf");
        write(file, one);
        const MemoryProfile profile = read_gguf_profile(file);
        const auto wanted = one["experts"].get<std::vector<double>>();
        const json& ahead = one["prediction"];
        const bool right = profile.tensors && profile.tensors->chip() == one["card"].get<double>() && profile.tensors->experts == wanted && profile.prediction.has_value() == ahead.is_object();
        if (!right) std::cerr << "  a file: " << one["name"] << " · " << (profile.tensors ? std::to_string(profile.tensors->chip()) : "no list") << (profile.prediction ? " predicts" : "") << " " << profile.unknown << "\n";
        CHECK(right);
        MemoryProfile on = profile;
        on.plan.predicts = true;
        if (!ahead.is_object() || !right) {
            CHECK(profile.prediction_bytes(4096, true) == 0 && on.prediction_bytes(4096, true) == 0);
            continue;
        }
        const double weight = ahead["weightBytes"], each = ahead["kvBytesPerToken"], working = ahead["workingBytes"], working_there = ahead["workingBytesOnProcessor"];
        CHECK(profile.prediction->layers == ahead["layers"].get<int>() && profile.prediction_bytes(4096, true) == 0);
        CHECK(on.prediction_bytes(4096, true) == weight + working + 4096 * each && on.prediction_bytes(4096, false) == weight + working);
        MemoryProfile there = on, without = on;
        there.on_processor = true;
        without.plan.experts_out = profile.blocks;
        CHECK(there.prediction_bytes(4096, true) == weight + working_there + 4096 * each && without.prediction_bytes(4096, false) == weight + working - wanted.back());
        // The parts of a split file together, and another build of the same model.
        const auto both = gguf::sum({profile.tensors, profile.tensors});
        CHECK(both && both->experts[0] == 2 * wanted[0] && both->experts.size() == wanted.size());
        const HubBuild build{.file = "other.gguf", .bytes = static_cast<int64_t>(profile.weight_bytes) * 2};
        const MemoryProfile twice = hub::scaled(profile, profile.weight_bytes, build, std::nullopt);
        const double by = twice.tensors->chip() / profile.tensors->chip();
        CHECK(by > 1.5 && std::abs(twice.tensors->experts[0] / wanted[0] - by) < 1e-9 && std::abs(twice.prediction->weight_bytes / weight - by) < 1e-9);
    }
}

void test_faster_replies_places() {
    using namespace faster_replies;
    const int tokens = shared()["tokens"];
    std::map<std::string, MemoryProfile> models;
    for (const auto& [name, one] : shared()["models"].items()) models[name] = model(one, tokens);
    const auto room = [](const json& one) {
        MemoryReading memory{"NVIDIA GeForce RTX 4070", one["free"].get<double>() * kMiB, one["total"].get<double>() * kMiB, true};
        memory.system_free_bytes = one["systemFree"].get<double>() * kMiB;
        memory.system_total_bytes = one["systemTotal"].get<double>() * kMiB;
        memory.shared = one.contains("shared");
        if (memory.shared) memory.aside_total_bytes = memory.total_bytes, memory.aside_free_bytes = memory.free_bytes;
        memory.devices = one.contains("cards") ? "CUDA0,CUDA1" : "CUDA0";
        if (one.contains("engine")) memory.options.predicts = one["engine"].value("predicts", true), memory.options.experts_out = one["engine"].value("expertsOut", true);
        return memory;
    };
    const auto at = [&](const std::string& name) {
        return [profile = models.at(name)](const model_card::Settings& settings) {
            MemoryProfile seen = configured(profile, settings.cache);
            seen.on_processor = settings.cpu;
            return seen;
        };
    };
    for (const json& one : shared()["places"]) {
        const MemoryReading memory = room(one);
        const auto seen = at(one["model"]);
        const sizes::Under under = [&](const CachePlan& plan) { return seen({tokens, false, plan}); };
        const sizes::Placement placed = sizes::place(tokens, sizes::Answer::SystemMemory, under, memory, nullptr, true);
        const json& wanted = one.contains("placedOnLinux") ? one["placedOnLinux"] : one["placed"];
        const CachePlan plan{"f16", wanted["layers"], wanted["expertsOut"], wanted["predicts"]};
        const bool right = placed.cache == plan && placed.cpu == !wanted["gpu"].get<bool>();
        if (!right) std::cerr << "  placed: " << one["name"] << " · " << said(placed.cache, placed.cpu) << ", not " << said(plan, !wanted["gpu"].get<bool>()) << "\n";
        CHECK(right);
        if (placed.cpu) continue;
        const model_card::Settings settings = model_card::settings_of(placed);
        CHECK(sizes::need_gib(seen(settings), memory, tokens) <= memory.free_gib());
        // What is moved is what the card shows, without the prediction layers, which are no part of what the size needs.
        const model_card::Loaded loaded = model_card::loaded("Nova", "/m/nova.gguf", seen, settings, memory, "CUDA0", true);
        const double moved = loaded.system_bytes / kGiB - (memory.shared ? sizes::need_gib(seen(settings), memory, tokens) : 0);
        CHECK(std::abs(moved - placed.moved_gib) < 1e-9);
        // A model that fits only without its prediction layers fits.
        CHECK(placed.whole == !plan.partly() && (!placed.whole || sizes::judge(under({}), memory, tokens, nullptr) != sizes::Verdict::TooBig));
        model_card::Settings other = settings;
        other.cache.predicts = !other.cache.predicts;
        CHECK(settings == other);
    }

    const auto big = at("experts");
    const MemoryReading small = room(json{{"free", 5600}, {"total", 12288}, {"systemFree", 40960}, {"systemTotal", 65536}});
    const sizes::Under under = [&](const CachePlan& plan) { return big({tokens, false, plan}); };
    const sizes::Placement placed = sizes::place(tokens, sizes::Answer::SystemMemory, under, small, nullptr, true);
    CHECK(placed.cache.experts_out == 37 && placed.moved_gib > 5.9 && placed.moved_gib < 6.5);
    const model_card::Card card = model_card::card("Nova", "/m/nova.gguf", model_card::settings_of(placed), big, std::nullopt, false, {small, {}, {}});
    const std::string line = gib_text(placed.moved_gib) + " GB in system memory, slower replies";
    if (!(card.lines.size() > 1 && card.lines[1].text == line)) std::cerr << "  the card says: " << (card.lines.size() > 1 ? card.lines[1].text : "nothing") << "\n";
    CHECK(card.lines.size() > 1 && card.lines[1].text == line && !card.question);
    // What goes to system memory is not free for the saved prompts.
    const auto share = model_card::system_share(big, model_card::settings_of(placed), small);
    CHECK(share && std::abs(*share / kGiB - placed.moved_gib) < 1e-6);

    std::vector<std::string> arguments = {"-ngl", "999"};
    placed.cache.apply(arguments);
    CHECK((arguments == std::vector<std::string>{"-ngl", "999", "--n-cpu-moe", "37"}));
    CHECK(plan_detail(CachePlan{"f16", -1, 34}, models.at("experts")).find("the experts of 34 in RAM, about 5.7 GiB") != std::string::npos);
    const CachePlan hand = sizes::predicting({"q8_0", 10}, false, tokens, under, small);
    CHECK((hand == CachePlan{"q8_0", 10, 0, true}));  // layers and a format chosen by hand are kept
    for (const CachePlan& bad : {CachePlan{"f16", -1, 42}, CachePlan{"f16", 10, 3}, CachePlan{"f16", -1, -1}}) {
        bool refused = false;
        try {
            bad.validate(41);
        } catch (const Error&) {
            refused = true;
        }
        CHECK(refused);
    }
}

/// A build that can't guess the way it is asked to starts without it, and the model isn't blamed.
void test_faster_replies_starts() {
    using namespace faster_replies;
    const Unset unset;
    Sandbox box;
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);
    if (program_output({"python3", "-c", "print(1)"}).empty()) {
        std::cerr << "  (python3 is missing: the starts were skipped)\n";
        return;
    }
    const json ahead = json::parse(R"({"values":{"general.architecture":"llama","llama.block_count":3,"llama.context_length":65536,"llama.embedding_length":64,"llama.attention.head_count":4,"llama.nextn_predict_layers":1},
        "tensors":[["token_embd.weight",800,0,0],["output.weight",800,0,3200],["blk.0.attn_q.weight",80,0,6400],["blk.1.attn_q.weight",80,0,6720],["blk.2.attn_q.weight",80,0,7040],["blk.2.nextn.eh_proj.weight",40,0,7360]]})");
    json plain = ahead;
    plain["tensors"][5][0] = "blk.2.other.eh_proj.weight";
    const fs::path engine = fake_llama_server(box.base), tries = box.base / "tries";
    setenv("MASON_FAKE_SERVER", "ok", 1);
    setenv("MASON_FAKE_TRIES", tries.c_str(), 1);
    setenv("MASON_FAKE_HELP", "--cache-ram N\n--spec-type none,draft-mtp,ngram-mod\n--n-cpu-moe N", 1);
    setenv("MASON_FAKE_DEVICES", "  Vulkan0: Test Chip (48000 MiB, 47000 MiB free)\nggml_vulkan: 0 = Test Chip (test) | uma: 1 |", 1);
    Preferences preferences = Preferences::load();
    preferences.runtime = engine.string();
    preferences.save();
    devices::forget(true);
    forget_memory_reading();
    const auto save = [&](const std::string& name, const json& one) {
        const fs::path file = box.base / "models" / (name + ".gguf");
        write(file, one);
        return LocalModel{name, file.string(), static_cast<int64_t>(fs::file_size(file)), "Test"};
    };
    /// What each try was told, in turn, and whether the model runs with its prediction layers.
    const auto start = [&](const LocalModel& model, bool cpu = true) {
        std::error_code ignored;
        fs::remove(tries, ignored);
        std::string told;
        bool predicts = false;
        std::string failure;
        try {
            const auto server = ModelServer::start(model, engine.string(), 4096, cpu, nullptr);
            predicts = server->cache.predicts;
        } catch (const std::exception& error) {
            failure = error.what();
        }
        for (const std::string& line : split(trim(read_file(tries)), '\n', false)) {
            const std::vector<std::string> words = split(line, ' ');
            const auto at = std::find(words.begin(), words.end(), "--spec-type");
            told += (told.empty() ? "" : " then ") + (at == words.end() ? "none" : *(at + 1));
        }
        return told + (predicts ? ", predicts" : "") + (failure.empty() ? "" : ", " + failure.substr(0, 9));
    };
    const auto starts = [&](const LocalModel& model) {
        const auto record = records::find(abilities::key_of_file(model.path));
        const auto found = record ? record->contexts.find(4096) : std::map<int, ContextRecord>::const_iterator{};
        return !record || found == record->contexts.end() ? std::pair(0, 0) : std::pair(found->second.starts, found->second.start_failures);
    };
    const auto check = [](const std::string& what, const std::string& got, const std::string& wanted) {
        if (got != wanted) std::cerr << "  " << what << ": " << got << ", not " << wanted << "\n";
        return got == wanted;
    };
    const LocalModel both = save("Nova-ahead", ahead);
    CHECK(check("prediction layers", start(both), "ngram-mod,draft-mtp, predicts"));
    CHECK(check("on a chip", start(both, false), "ngram-mod,draft-mtp, predicts"));
    CHECK(check("without them", start(save("Nova-plain", plain)), "ngram-mod"));
    const LocalModel refuses = save("Nova-refuses-layers", ahead);
    CHECK(check("a build that can't use them", start(refuses), "ngram-mod,draft-mtp then ngram-mod"));
    // A start is written on the record beside the model that already runs.
    for (int i = 0; i < 500 && starts(refuses).first == 0; i++) std::this_thread::sleep_for(std::chrono::milliseconds(20));
    CHECK(starts(refuses) == std::pair(1, 0));
    CHECK(check("which is remembered", start(refuses), "ngram-mod") && llama::unpredicted(data_home(), engine.string(), refuses.path) && !llama::unpredicted(data_home(), engine.string(), both.path));
    const LocalModel memory = save("Nova-memory-layers", ahead);
    start(memory, false);
    CHECK(check("no memory for them is not", start(memory, false), "ngram-mod,draft-mtp then ngram-mod") && !llama::unpredicted(data_home(), engine.string(), memory.path));
    CHECK(check("a build that can't guess", start(save("Nova-refuses-guess", ahead)), "ngram-mod,draft-mtp then ngram-mod then none"));
    const LocalModel broken = save("Nova-refuses-start", ahead);
    CHECK(check("one that can't start at all", start(broken), "ngram-mod,draft-mtp then ngram-mod then none, llama.cpp") && starts(broken).second == 1 && !llama::unpredicted(data_home(), engine.string(), broken.path));
    setenv("LLAMA_ARG_SPEC_TYPE", "ngram-simple", 1);
    CHECK(check("someone's own choice", start(both), "none"));
    unsetenv("LLAMA_ARG_SPEC_TYPE");
    // What the daily check writes keeps what was learned about this build.
    llama::check(data_home(), true, 1'900'000'000, [] { return std::optional<llama::Release>(); });
    CHECK(llama::unpredicted(data_home(), engine.string(), refuses.path));
    for (const char* name : {"MASON_FAKE_SERVER", "MASON_FAKE_TRIES", "MASON_FAKE_HELP", "MASON_FAKE_DEVICES"}) unsetenv(name);
}
