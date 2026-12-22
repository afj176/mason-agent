// The estimate from a file's own tensors, cut-off files, what a template declares, recommended settings, and a model on
// Hugging Face before it is downloaded (docs/design/model-fit.md, sections 3, 6, 8 and 9).

/// A model whose blocks are 1, 2, 3 and 4 MB, with 10 MB of tables in system memory and a 2 MB output.
static GgufHeader uneven_model(bool tied = false) {
    GgufHeader file;
    file.text("general.architecture", "uneven").u32("uneven.block_count", 4).u32("uneven.context_length", 32768).u32("uneven.attention.head_count", 8)
        .u32("uneven.attention.head_count_kv", 8).u32("uneven.embedding_length", 1024);
    file.tensor("token_embd.weight", 3'200'000).tensor("per_layer_token_embd.weight", 6'400'000).tensor("position_embd.weight", 320'000).tensor("token_types.weight", 80'000);
    for (int block = 0; block < 4; block++) {
        for (int half = 0; half < 2; half++) file.tensor("blk." + std::to_string(block) + (half ? ".attn_q.weight" : ".ffn_up.weight"), 500'000 * (block + 1ULL));
    }
    file.tensor("output_norm.weight", 32'000);
    if (!tied) file.tensor("output.weight", 1'968'000);
    return file;
}

static void test_tensor_estimate() {
    Sandbox box;
    const auto profile_of = [&](const std::string& name, const GgufHeader& file) {
        file.save(box.base / name);
        return read_gguf_profile(box.base / name);
    };
    const MemoryProfile own = profile_of("own.gguf", uneven_model()), tied = profile_of("tied.gguf", uneven_model(true));
    if (!(own.tensors && tied.tensors)) throw Error("Nothing to check.");
    CHECK(own.tensors->host == 10'000'000 && own.tensors->layers == (std::vector<double>{1e6, 2e6, 3e6, 4e6}) && own.tensors->all() == 22'000'000);
    // -ngl counts the output first, then the last layers.
    CHECK(own.tensors->chip() == 12'000'000 && own.tensors->chip(0, 4) == 0 && own.tensors->chip(1, 4) == 2'000'000 && own.tensors->chip(2, 4) == 6'000'000 && own.tensors->chip(3, 4) == 9'000'000 && own.tensors->chip(5, 4) == 12'000'000 &&
          own.tensors->chip(999, 4) == 12'000'000);
    // Without an output of its own, the chip has a copy of token_embd.
    CHECK(tied.tensors->chip() == 10'032'000 + 3'200'000 && tied.tensors->all() == 20'032'000);

    // A card with its own memory doesn't hold the tables; a shared chip and the processor do.
    const MemoryReading card{"NVIDIA GeForce RTX 4070", 8 * kGiB, 12 * kGiB, true};
    MemoryReading shared = card, processor = card;
    shared.shared = true;
    processor.gpu = false;
    CHECK(weights_at(own, card) == 12'000'000 && weights_at(own, shared) == 22'000'000 && weights_at(own, processor) == 22'000'000);
    CachePlan part;
    part.layers = 2;
    const MemoryProfile some = configured(own, part);
    CHECK(weights_at(some, card) == 6'000'000 && weights_at(some, shared) == 16'000'000);
    // Known weights get a margin of 2%, weights taken from the size 12%.
    MemoryProfile by_size = own;
    by_size.tensors.reset();
    const auto high = [&](MemoryProfile profile, double extra) {
        const FitAssessment now = assess(profile, card, 4096);
        if (!profile.tensors) profile.weight_bytes += extra;
        else for (double& layer : profile.tensors->layers) layer += extra / 4;
        return (assess(profile, card, 4096).high_gib - now.high_gib) * kGiB / extra;
    };
    CHECK(std::abs(high(own, 4e8) - 1.02) < 1e-6 && std::abs(high(by_size, 4e8) - 1.12) < 1e-6);

    // The last nextn_predict_layers blocks are not loaded, and -ngl still counts them.
    GgufHeader ahead = uneven_model();
    ahead.u32("uneven.nextn_predict_layers", 1);
    const MemoryProfile predicts = profile_of("nextn.gguf", ahead);
    if (!(predicts.tensors.has_value())) throw Error("Nothing to check.");
    CHECK(predicts.tensors->chip() == 8'000'000 && predicts.tensors->chip(2, 4) == 2'000'000 && predicts.tensors->chip(3, 4) == 5'000'000);

    // A file that leaves them out altogether has the layers it says.
    GgufHeader left_out = uneven_model();
    left_out.u32("uneven.block_count", 5).u32("uneven.nextn_predict_layers", 1);
    const MemoryProfile without = profile_of("leftout.gguf", left_out);
    CHECK(without.tensors && !without.tensors->even && without.tensors->chip(2, 5) == 2'000'000 && without.tensors->chip(3, 5) == 6'000'000);
    // A list with another number of layers than the model says: the weights are known, each layer counts the same, and
    // the margin is the wide one.
    GgufHeader other_count = uneven_model();
    other_count.u32("uneven.block_count", 8);
    const MemoryProfile even = profile_of("even.gguf", other_count);
    if (!even.tensors) throw Error("Nothing to check.");
    CHECK(even.tensors->even && even.tensors->chip() == 12'000'000 && even.tensors->chip(2, 8) == 3'000'000 && std::abs(high(even, 4e8) - 1.12) < 1e-6);
    // Nothing for the chip, or a context cost that isn't known: the file's size.
    GgufHeader only_tables, no_context;
    only_tables.text("general.architecture", "uneven").u32("uneven.block_count", 4).u32("uneven.attention.head_count", 8).u32("uneven.embedding_length", 1024).tensor("per_layer_token_embd.weight", 64'000).tensor("blk.3.a.weight", 0);
    no_context.text("general.architecture", "strange").u32("strange.block_count", 1).tensor("token_embd.weight", 64'000).tensor("blk.0.a.weight", 64'000);
    const MemoryProfile tables_only = profile_of("tables.gguf", only_tables), unknown = profile_of("unknown.gguf", no_context);
    CHECK(!tables_only.tensors && weights_at(tables_only, card) == tables_only.weight_bytes && tables_only.weight_bytes > 64'000);
    CHECK(!unknown.tensors && !unknown.estimated() && weights_at(unknown, card) == unknown.weight_bytes && unknown.weight_bytes > 128'000);

    // A looped model is never split.
    GgufHeader looped = uneven_model(), once = uneven_model();
    looped.u32("uneven.loop.count", 3);
    once.u32("uneven.loop.count", 1);
    CHECK(!profile_of("loop.gguf", looped).splits && profile_of("once.gguf", once).splits && own.splits);
    const auto placed = [&](const MemoryProfile& kind, double free) {
        MemoryProfile big = kind;
        big.kv_bytes_per_token = 100'000;
        big.workspace_bytes = 0.1 * kGiB;
        big.tensors->layers = {2 * kGiB, 2 * kGiB, 2 * kGiB, 2 * kGiB};
        MemoryReading reading{"NVIDIA GeForce RTX 4070", free * kGiB, 12 * kGiB, true};
        reading.system_free_bytes = 60 * kGiB;
        reading.system_total_bytes = 64 * kGiB;
        return model_card::placed(16384, sizes::Answer::SystemMemory, [&](const CachePlan& plan) { return configured(big, plan); }, reading, nullptr, true);
    };
    MemoryProfile repeats = own;
    repeats.splits = false;
    const model_card::Settings splits = placed(own, 6), whole = placed(repeats, 6);
    CHECK(!splits.cpu && splits.cache.layers >= 0);
    CHECK(whole.cpu && whole.cache.layers < 0);

    // On the processor a model also needs its tables, and a part in system memory needs room beside them.
    const auto beside = [&](double host, double free, double system, bool looped_one) {
        MemoryProfile big = own;
        big.splits = !looped_one;
        big.kv_bytes_per_token = 0;
        big.workspace_bytes = 0;
        big.tensors->layers = {2 * kGiB, 2 * kGiB, 2 * kGiB, 2 * kGiB};
        big.tensors->host = host * kGiB;
        MemoryReading reading{"NVIDIA GeForce RTX 4070", free * kGiB, 12 * kGiB, true};
        reading.system_free_bytes = system * kGiB;
        reading.system_total_bytes = 64 * kGiB;
        return sizes::place(16384, sizes::Answer::SystemMemory, [&](const CachePlan& plan) { return configured(big, plan); }, reading, nullptr, true);
    };
    const sizes::Placement moved = beside(5, 6, 60, true), none_fits = beside(5, 0.3, 60, false), tight = beside(5, 6, 10, true), part_of_it = beside(5, 6, 10, false), no_room = beside(5, 6, 7, false);
    CHECK(moved.cpu && !moved.too_big && std::abs(moved.moved_gib - 13) < 0.01 && moved.over_gib == moved.moved_gib);
    CHECK(none_fits.cpu && std::abs(none_fits.moved_gib - 13) < 0.01);
    CHECK(tight.cpu && tight.too_big);
    CHECK(!part_of_it.cpu && !part_of_it.too_big && part_of_it.moved_gib < 5 && part_of_it.split_layers >= 1);
    CHECK(no_room.too_big);
    // What it says it needs is all of it, where it goes: 8 GB and the tables beside the card or on the processor.
    for (const sizes::Placement* one : {&moved, &none_fits, &tight, &part_of_it, &no_room}) CHECK(std::abs(one->needs_gib - 13) < 0.01);
    CHECK(std::abs(beside(5, 10, 60, false).needs_gib - 8) < 0.01);
    MemoryProfile big = own;
    big.kv_bytes_per_token = big.workspace_bytes = 0;
    big.tensors->layers = {2 * kGiB, 2 * kGiB, 2 * kGiB, 2 * kGiB};
    big.tensors->host = 5 * kGiB;
    const auto shown = [&](double free, double system) {
        MemoryReading reading{"NVIDIA GeForce RTX 4070", free * kGiB, 12 * kGiB, true};
        reading.system_free_bytes = system * kGiB;
        reading.system_total_bytes = 64 * kGiB;
        CHECK(system > 8 || ends_with(sizes::summarize_fit({"Big", "/big.gguf", 1, "Test"}, big, reading).note, "needs 13.0 GB"));
        return model_card::card("Big", "/big.gguf", model_card::placed(16384, sizes::Answer::SystemMemory, [&](const CachePlan& plan) { return configured(big, plan); }, reading, nullptr, true), [&](const model_card::Settings& settings) {
            MemoryProfile at = configured(big, settings.cache);
            at.on_processor = settings.cpu;
            return at;
        }, std::nullopt, false, {reading, {}, {}}, nullptr, true);
    };
    CHECK(shown(6, 7).headline == "Needs 13.0 GB" && shown(0.3, 7).headline == "Needs 13.0 GB");
    for (const model_card::Chip& chip : shown(0.3, 60).chips) CHECK(ends_with(chip.need, "13.0 GB"));
    for (const model_card::Chip& chip : shown(10, 60).chips) CHECK(ends_with(chip.need, "8.0 GB"));

    // Another build of the repository: the tables stay as they are and the rest takes the difference.
    const gguf::Tensors larger = own.tensors->resized(22'000'000, 34'000'000), smaller = own.tensors->resized(22'000'000, 11'000'000);
    CHECK(larger.host == 10'000'000 && std::abs(larger.chip() - 24'000'000) < 1 && std::abs(larger.layers[3] - 8'000'000) < 1);
    CHECK(smaller.host == 5'000'000 && std::abs(smaller.chip() - 6'000'000) < 1);
}

static void test_cut_off_files() {
    Sandbox box;
    const auto file = [&](const std::string& name) { return box.base / "models" / name; };
    const auto listed = [&](const std::string& name) {
        for (const LocalModel& model : scan_models({{ModelFolder::Kind::Added, "models", box.base / "models"}})) {
            if (fs::path(model.path).filename() == name) return model;
        }
        return LocalModel{};
    };
    uneven_model().save(file("Whole.gguf"));
    CHECK(gguf::incomplete(file("Whole.gguf")).empty() && listed("Whole.gguf").startable());
    // One byte short is short: no numbers when they would be the same.
    uneven_model().save(file("Byte.gguf"), 0x46554747, 1);
    CHECK(gguf::incomplete(file("Byte.gguf")) == "This file is incomplete. Download it again.");
    // Cut off in the data: listed, with why, and it can't be loaded.
    GgufHeader large = uneven_model();
    large.tensor("blk.3.ffn_gate.weight", 3ULL << 30).save(file("Data.gguf"), 0x46554747, 2LL << 30);
    const std::string said = gguf::incomplete(file("Data.gguf"));
    CHECK(said == "This file is incomplete: 1.0 of 3.0 GB is here. Download it again.");
    CHECK(listed("Data.gguf").problem == said && !listed("Data.gguf").startable());
    // Cut off in the header, in its list or in its metadata.
    const std::string header = uneven_model().header();
    std::ofstream(file("List.gguf"), std::ios::binary) << header.substr(0, header.size() - 20);
    std::ofstream(file("Facts.gguf"), std::ios::binary) << header.substr(0, 120);
    // Anywhere after the magic and the version, even before its first fact; with less it is not a GGUF.
    int cut = 0;
    for (size_t bytes : {8, 12, 24, 30, 6}) {
        const fs::path start = file("Start" + std::to_string(cut++) + ".gguf");
        std::ofstream(start, std::ios::binary) << header.substr(0, bytes);
        CHECK(gguf::incomplete(start) == (bytes >= 8 ? "This file is incomplete. Download it again." : "") && read_gguf_profile(start).unreadable);
    }
    CHECK(gguf::incomplete(file("List.gguf")) == "This file is incomplete. Download it again." && read_gguf_profile(file("List.gguf")).max_context == 32768);
    CHECK(gguf::incomplete(file("Facts.gguf")) == "This file is incomplete. Download it again.");
    // A last tensor of a type Mason doesn't know is only checked by where it starts.
    GgufHeader strange = uneven_model();
    strange.tensor("blk.3.new.weight", 1000, 200, 64000);
    strange.save(file("New.gguf"));
    CHECK(gguf::incomplete(file("New.gguf")).empty());
    strange.save(file("NewCut.gguf"), 0x46554747, 1100);
    CHECK(!gguf::incomplete(file("NewCut.gguf")).empty());

    // A split file: every part has a list of its own, and a part that is short or missing is said.
    GgufHeader first, second;
    first.text("general.architecture", "uneven").u32("uneven.block_count", 2).u32("uneven.attention.head_count", 8).u32("uneven.embedding_length", 1024).tensor("token_embd.weight", 6'400'000).tensor("blk.0.ffn_up.weight", 12'800'000);
    second.u32("split.no", 1).tensor("blk.1.ffn_up.weight", 25'600'000).tensor("output.weight", 3'200'000);
    first.save(file("Two-00001-of-00002.gguf"));
    second.save(file("Two-00002-of-00002.gguf"));
    const auto both = gguf::all_tensors(file("Two-00001-of-00002.gguf"));
    if (!(both.has_value())) throw Error("Nothing to check.");
    CHECK(both->host == 6'400'000 && both->layers == (std::vector<double>{12'800'000, 25'600'000}) && both->chip() == 41'600'000 && listed("Two-00001-of-00002.gguf").startable());
    second.save(file("Two-00002-of-00002.gguf"), 0x46554747, 100);
    CHECK(listed("Two-00001-of-00002.gguf").problem == "This file is incomplete. Download it again.");
    first.save(file("Gone-00001-of-00002.gguf"));
    CHECK(listed("Gone-00001-of-00002.gguf").problem == "Needs local files: 1 of 2 shards are present.");
    first.save(file("Gone-00001-of-00002.gguf"), 0x46554747, 100);
    CHECK(listed("Gone-00001-of-00002.gguf").problem == "Needs local files: 1 of 2 shards are present.");
    // However many keys it has, only so much of a header is kept; what is past that is skipped, and the rest still counts.
    GgufHeader heavy;
    for (int i = 0; i < 20; i++) heavy.text("tokenizer.chat_template.t" + std::to_string(i), std::string(1'000'000, 'x'));
    for (int i = 0; i < 400; i++) {
        GgufHeader::put_text(heavy.body, "a" + std::to_string(i) + ".attention.head_count_kv");
        GgufHeader::put<uint32_t>(heavy.body, 9);
        GgufHeader::put<uint32_t>(heavy.body, 0);
        GgufHeader::put<uint64_t>(heavy.body, 4096);
        heavy.body.append(4096, '\1');
        heavy.count++;
    }
    heavy.text("general.architecture", "uneven").u32("uneven.context_length", 32768).tensor("blk.0.a.weight", 64);
    heavy.save(file("Heavy.gguf"));
    const auto light = gguf::read(file("Heavy.gguf"));
    if (!light) throw Error("Nothing to check.");
    size_t numbers = 0, letters = 0;
    for (const auto& [key, value] : light->values) numbers += value.numbers.size(), letters += value.text.size();
    CHECK(numbers > 900'000 && numbers <= 1'000'000 && letters > 7'000'000 && letters <= 8'500'000 && light->tensors && read_gguf_profile(file("Heavy.gguf")).max_context == 32768);
    // Offsets and numbers no file has: no estimate from the list, and nothing overflows.
    GgufHeader hostile = uneven_model();
    GgufHeader::put_text(hostile.body, "general.parameter_count");
    GgufHeader::put<uint32_t>(hostile.body, 10);
    GgufHeader::put<uint64_t>(hostile.body, 1ULL << 63);
    hostile.count++;
    hostile.tensor("blk.3.a.weight", 1ULL << 62).tensor("blk.3.b.weight", 1ULL << 62);
    std::ofstream(file("Hostile.gguf"), std::ios::binary) << hostile.header() << std::string(4096, '\0');
    CHECK(!gguf::all_tensors(file("Hostile.gguf")) && read_gguf_profile(file("Hostile.gguf")).parameters == 0);
}

static void test_template_tools() {
    const auto declares = [](const std::string& text) { return abilities::read_template(text).tools; };
    for (const char* text : {
             "{{ message.tool_calls }}", "{%- for call in message.tool_calls -%}{% endfor %}", "{{ message['tool_calls'] | tojson }}", "{{ message[\"tool_calls\"] }}", "{{ message.get('tool_calls') }}",
             "{% for t in tools %}{{ t }}{% endfor %}", "{% set list = tools %}", "{{ tools | tojson }}", "{% if tools %}{{ tools }}{% endif %}", "{{ {'a': {'b': tools}} }}",
             "{{ tojson(tools, ensure_ascii=False) }}", "{{ r(m.tool_calls, first=true) }}", "{{ messages[0].get('tool_calls')[0] }}", "{% for m in messages %}{{ (m.tool_calls) }}{% endfor %}", "{{ f(first=tools) }}"}) {
        if (!declares(text)) std::cerr << "  not declared: " << text << "\n";
        CHECK(declares(text));
    }
    for (const char* text : {
             "{% if message.tool_calls %}{{ raise_exception('no tool_calls here') }}{% endif %}", "{{ raise_exception(message.tool_calls) }}", "{# message.tool_calls and tools #}", "tool_calls and tools", "{{ 'uses tool_calls and tools' }}",
             "{% if tools %}yes{% endif %}", "{% if message.get('tool_calls') %}x{% elif message['tool_calls'] %}y{% endif %}", "{% macro show(tools) %}{% endmacro %}", "{% set tools = none %}", "{% set has = tools is defined %}",
             "{% set none_here = not tools %}", "{{ 'a' if tools else 'b' }}", "{{ my_tools }}{{ tools_list }}", "", "{{ not ((messages[0].tool_calls)) }}", "{% set x = not(m).tools %}", "{% set ns.tools = 1 %}", "{{ m['tools'] is defined }}"}) {
        if (declares(text)) std::cerr << "  declared: " << text << "\n";
        CHECK(!declares(text));
    }
    // A template that ends inside a tag or a quote is read to its end and no further.
    for (const char* text : {"{{", "{%", "{#", "{{ '", "{{ 'tools", "{{ message['tool_calls", "{{ message.get('", "{{ \"\\", "{% set x = tools", "{{ tools", "{{ tools ="}) declares(text);
    CHECK(!declares("{{ 'tools"));
    // A megabyte made to be slow takes no longer than any other.
    const auto repeated = [](const std::string& start, const std::string& part) {
        std::string text = start;
        while (text.size() < 1'000'000) text += part;
        return text;
    };
    const std::vector<std::pair<std::string, std::string>> hostile = {{"{{ ", " "}, {"{{ ", "'"}, {"{{ ", "\""}, {"{{ not x", ".tools"}, {"{{ not ", "("}, {"{{ not ", "(tools"}, {"{{ not x", "[tools"}, {"{{ x", ".get('tools'"}, {"", "{{"}, {"", "{#"}, {"", "{{ not tools }}"}, {"{{ ", "{"}};
    for (const auto& [start, part] : hostile) {
        const std::string text = repeated(start, part);
        const auto began = std::chrono::steady_clock::now();
        declares(text);
        const double took = std::chrono::duration<double>(std::chrono::steady_clock::now() - began).count();
        if (took > 2) std::cerr << "  " << start << part << " took " << took << " s\n";
        CHECK(took < 2);
    }
    CHECK(!declares(repeated("{{ not x", ".tools")));
}

static void test_recommended_sampling() {
    Sandbox box;
    GgufHeader file = uneven_model();
    const auto number = [&](const std::string& key, float value) {
        GgufHeader::put_text(file.body, key);
        GgufHeader::put<uint32_t>(file.body, 6);
        GgufHeader::put<float>(file.body, value);
        file.count++;
    };
    number("general.sampling.temp", 0.005f);
    number("general.sampling.top_p", 0.95f);
    file.u32("general.sampling.top_k", 40);
    file.save(box.base / "model.gguf");
    generation::Defaults defaults;
    defaults.author = read_gguf_profile(box.base / "model.gguf").sampling;
    const auto text = [&](const std::string& key) {
        for (const GenerationField& field : generation::fields()) {
            if (field.key == key) return generation::unset(field, defaults);
        }
        return std::string();
    };
    // The file recommends it, and no engine is running.
    CHECK(text("temperature") == "0.005 · set by the model" && text("top_p") == "0.95 · set by the model" && text("top_k") == "40 · set by the model" && text("min_p") == "Model default");
    // The running engine uses the same, uses another, or has a default of its own.
    defaults.server = generation::parse_props(json::parse(R"({"default_generation_settings": {"params": {"temperature": 0.004999999888241291, "top_p": 0.8, "top_k": 40, "min_p": 0.05000000074505806, "repeat_penalty": 1.0}}})"));
    CHECK(text("temperature") == "0.005 · set by the model" && text("top_k") == "40 · set by the model");
    CHECK(text("top_p") == "0.8 · server default" && text("min_p") == "0.05 · server default" && text("repeat_penalty") == "1 · server default");
    // Neither says.
    defaults = {};
    CHECK(text("temperature") == "Model default" && text("seed") == "Model default");
    CHECK(!generation::parse_props(json::parse("[]")).temperature && !generation::parse_props(json::parse(R"({"default_generation_settings": 1})")).temperature);

    // Not a number a sampler takes: dropped, whoever says it. A Top K of 0 means off, and is shown.
    defaults.author.top_k = 1e300;
    defaults.author.temperature = -1;
    defaults.author.min_p = std::numeric_limits<double>::infinity();
    CHECK(text("temperature") == "Model default" && text("top_k") == "Model default" && text("min_p") == "Model default");
    defaults.server = generation::parse_props(json::parse(R"({"default_generation_settings": {"params": {"temperature": -2, "top_k": 0, "min_p": 0}}})"));
    CHECK(text("temperature") == "Model default" && text("top_k") == "0 · server default" && text("min_p") == "0 · server default");
    defaults.author.top_k = 0;
    CHECK(text("top_k") == "0 · set by the model");
    defaults = {};

    // The command shows them, and nothing is saved or sent.
    defaults.author.temperature = 0.005;
    const ModelEndpoint endpoint{"http://127.0.0.1:1", "m", ""};
    CHECK(generation::command("", endpoint, box.home, defaults).find("temperature  ·  0.005 · set by the model") != std::string::npos);
    CHECK(generation::values(endpoint, box.home).empty());
}

static void test_model_on_hugging_face() {
    // The file is served 100 KB at a time, by a storage host the first one leads to.
    struct Fake {
        std::string file;
        std::string storage = "https://cdn-lfs.hf.co/file";
        size_t sent = 0;
        std::vector<std::string> urls;
        std::vector<std::vector<std::string>> headers;
        RangeRequest request() {
            return [this](const std::string& url, const std::vector<std::string>& given, const std::function<bool(const char*, size_t)>& take, const CancelToken&, double) -> RangeReply {
                urls.push_back(url);
                headers.push_back(given);
                if (!storage.empty() && url != storage) return {302, storage};
                for (size_t at = 0; at < file.size(); at += 100'000) {
                    const size_t part = std::min<size_t>(100'000, file.size() - at);
                    sent += part;
                    if (!take(file.data() + at, part)) break;
                }
                return {206, ""};
            };
        }
    };
    const auto repository = [](const std::string& id, std::vector<HubBuild> builds) {
        HubRepository one;
        one.id = id;
        one.revision = "abc";
        one.builds = std::move(builds);
        return one;
    };
    GgufHeader model = uneven_model();
    model.text("tokenizer.chat_template", "{% for t in tools %}{{ t }}{% endfor %}").words("tokenizer.ggml.tokens", 60'000);
    const std::string header = model.header();
    const int64_t size = static_cast<int64_t>(model.start() + model.data);

    // It stops soon after the list of tensors ends.
    Fake fake;
    fake.file = header + std::string(static_cast<size_t>(size) - header.size(), '\0');
    const HubBuild q4{"Uneven-Q4_K_M.gguf", size, ""}, q8{"Uneven-Q8_0.gguf", size + 12'000'000, ""}, images{"mmproj-F16.gguf", 5'000'000, ""};
    const HubRepository uneven = repository("maker/Uneven-GGUF", {q4, q8, images});
    const hub::Header read = hub::read(uneven, q4, nullptr, {}, fake.request());
    CHECK(fake.sent >= header.size() && fake.sent < header.size() + 700'000 && fake.sent < fake.file.size() / 4);
    if (!(fake.urls.size() == 2)) throw Error("Nothing to check.");
    CHECK(fake.urls[0] == "https://huggingface.co/maker/Uneven-GGUF/resolve/abc/Uneven-Q4_K_M.gguf" && fake.urls[1] == fake.storage);
    // Mason has no Hugging Face token on Linux: no host is ever sent one.
    for (const auto& headers : fake.headers) CHECK(headers == std::vector<std::string>{"Range: bytes=0-" + std::to_string(size - 1)});
    CHECK(read.profile.architecture == "uneven" && read.profile.max_context == 32768 && read.profile.weight_bytes == static_cast<double>(size) && read.declared.tool_calls == true);
    if (!(read.profile.tensors.has_value())) throw Error("Nothing to check.");
    CHECK(read.profile.tensors->host == 10'000'000 && read.profile.tensors->chip() == 12'000'000);
    // Kept while Mason is open.
    hub::read(uneven, q4, nullptr, {}, fake.request());
    CHECK(fake.urls.size() == 2);
    // The other builds are rated from it, and a file for the images counts by its size.
    const MemoryProfile larger = read.of(q8, images);
    CHECK(larger.weight_bytes == static_cast<double>(q8.bytes) && larger.kv_bytes_per_token == read.profile.kv_bytes_per_token && larger.tensors->host == 10'000'000);
    CHECK(std::abs(larger.tensors->chip() / 12'000'000 - (q8.bytes - 1e7) / (q4.bytes - 1e7)) < 1e-9 && larger.projector_bytes == 5'000'000 && larger.workspace_bytes == read.profile.workspace_bytes + 5'000'000);
    CHECK(read.of(q4, std::nullopt).tensors->chip() == 12'000'000);
    const MemoryReading card{"NVIDIA GeForce RTX 4070", 11 * kGiB, 12 * kGiB, true};
    CHECK(!hub::fits(read, uneven, q4, std::nullopt, card).text.empty());

    // A header that never ends: 64 MiB is asked for, and nothing past it is taken.
    GgufHeader endless;
    endless.text("general.architecture", "endless");
    GgufHeader::put_text(endless.body, "tokenizer.ggml.scores");
    GgufHeader::put<uint32_t>(endless.body, 9);
    GgufHeader::put<uint32_t>(endless.body, 12);
    GgufHeader::put<uint64_t>(endless.body, 16'000'000);
    endless.count++;
    endless.tensor("blk.0.weight", 1000);
    Fake long_one;
    long_one.file = endless.header() + std::string(80 << 20, '\0');
    const HubBuild huge{"Endless.gguf", 5'000'000'000, ""};
    bool failed = false;
    try {
        hub::read(repository("maker/Endless", {huge}), huge, nullptr, {}, long_one.request());
    } catch (const std::exception&) {
        failed = true;
    }
    CHECK(failed && long_one.sent >= static_cast<size_t>(hub::kPartLimit) && long_one.sent < static_cast<size_t>(hub::kPartLimit) + 200'000);
    CHECK(long_one.headers[0][0] == "Range: bytes=0-67108863");

    // A redirect to a host downloads don't use is refused before it is asked anything, and so is a plain one.
    for (const char* elsewhere : {"https://example.com/file", "http://huggingface.co/file", "https://huggingface.co.example.com/file"}) {
        Fake away = fake;
        away.storage = elsewhere;
        away.urls.clear();
        bool refused = false;
        try {
            hub::read(repository("maker/Away", {q4}), q4, nullptr, {}, away.request());
        } catch (const std::exception&) {
            refused = true;
        }
        CHECK(refused && away.urls.size() == 1);
    }

    // Every part of a split model is asked for its own list.
    GgufHeader first, second;
    first.text("general.architecture", "uneven").u32("uneven.block_count", 2).u32("uneven.attention.head_count", 8).u32("uneven.embedding_length", 1024).tensor("token_embd.weight", 64'000).tensor("blk.0.ffn_up.weight", 128'000);
    second.u32("split.no", 1).tensor("blk.1.ffn_up.weight", 256'000).tensor("output.weight", 32'000);
    const auto part_size = [](const GgufHeader& part) { return static_cast<int64_t>(part.start() + part.data); };
    HubBuild split{"Two-00001-of-00002.gguf", part_size(first) + part_size(second), ""};
    split.parts = {{"Two-00001-of-00002.gguf", part_size(first), ""}, {"Two-00002-of-00002.gguf", part_size(second), ""}};
    std::vector<std::string> asked;
    std::mutex asking;  // the parts are read side by side
    const hub::Header two = hub::read(repository("maker/Two", {split}), split, nullptr, {}, [&](const std::string& url, const auto&, const auto& take, const CancelToken&, double) -> RangeReply {
        {
            std::lock_guard<std::mutex> guard(asking);
            asked.push_back(url);
        }
        const std::string bytes = (ends_with(url, "00001-of-00002.gguf") ? first : second).header() + std::string(300'000, '\0');
        take(bytes.data(), bytes.size());
        return {200, ""};
    });
    CHECK(asked.size() == 2 && two.profile.tensors && two.profile.tensors->chip() == 416'000 && two.profile.tensors->host == 64'000);

    // A size no file has is not offered, and is never asked for.
    const auto with_hash = [](std::string text) {
        for (size_t at; (at = text.find("HASH")) != std::string::npos;) text.replace(at, 4, std::string(64, 'a'));
        return text;
    };
    CHECK(hub_builds(json::parse(with_hash(R"([{"rfilename": "a-Q4_K_M.gguf", "lfs": {"size": -5, "sha256": "HASH"}}, {"rfilename": "b.gguf", "lfs": {"size": 0, "sha256": "HASH"}},
        {"rfilename": "c.gguf", "lfs": {"size": 1e30, "sha256": "HASH"}}, {"rfilename": "d.gguf", "lfs": {"size": 18446744073709551615, "sha256": "HASH"}},
        {"rfilename": "e.gguf", "lfs": {"size": "big", "sha256": "HASH"}}, {"rfilename": "f.gguf", "lfs": {"size": 5000000, "sha256": "HASH"}}])"))).size() == 1);
    for (int64_t bytes : {int64_t{0}, int64_t{-5}}) {
        bool asked_for = false, refused = false;
        const HubBuild none{"None.gguf", bytes, ""};
        try {
            hub::read(repository("maker/None", {none}), none, nullptr, {}, [&](const auto&, const auto&, const auto&, const CancelToken&, double) -> RangeReply { asked_for = true; return {500, ""}; });
        } catch (const std::exception&) {
            refused = true;
        }
        CHECK(refused && !asked_for);
    }
    CHECK(abilities::parse_hub(json::parse(R"({"gguf": {"total": 1e300, "context_length": -4}})")).parameters == 0);

    // All of it ends in 90 seconds: each request gets what is left.
    double given = 0;
    try {
        hub::read(repository("maker/Slow", {q4}), q4, nullptr, {}, [&](const auto&, const auto&, const auto&, const CancelToken&, double seconds) -> RangeReply { given = seconds; return {500, ""}; });
    } catch (const std::exception&) {
    }
    CHECK(given > 80 && given <= 90);
    bool late = false;
    try {
        http_first_bytes("https://huggingface.co/x", 10, {"huggingface.co"}, [](const char*, size_t) { return true; }, nullptr, std::chrono::steady_clock::now() - std::chrono::seconds(1), fake.request());
    } catch (const std::exception&) {
        late = true;
    }
    CHECK(late);

    // Up to four parts are read at once, and all of them are added; one that can't be read fails them all.
    HubBuild many{"Many-00001-of-00009.gguf", 0, ""};
    for (int i = 1; i <= 9; i++) {
        many.parts.push_back({"Many-0000" + std::to_string(i) + "-of-00009.gguf", part_size(i == 1 ? first : second), ""});
        many.bytes += many.parts.back().bytes;
    }
    std::atomic<int> now = 0, most = 0, requests = 0;
    const auto beside = [&](const std::string& bad) {
        return [&, bad](const std::string& url, const auto&, const auto& take, const CancelToken&, double) -> RangeReply {
            requests++;
            const int running = ++now;
            for (int seen = most; running > seen && !most.compare_exchange_weak(seen, running);) {}
            std::this_thread::sleep_for(std::chrono::milliseconds(40));
            now--;
            if (!bad.empty() && ends_with(url, bad)) return {404, ""};
            const std::string bytes = (ends_with(url, "00001-of-00009.gguf") ? first : second).header() + std::string(300'000, '\0');
            take(bytes.data(), bytes.size());
            return {206, ""};
        };
    };
    const hub::Header nine = hub::read(repository("maker/Many", {many}), many, nullptr, {}, beside(""));
    CHECK(requests == 9 && most > 1 && most <= 4 && nine.profile.architecture == "uneven" && nine.profile.tensors && nine.profile.tensors->layers == (std::vector<double>{128'000, 8 * 256'000}));
    bool broken = false;
    try {
        hub::read(repository("maker/Broken", {many}), many, nullptr, {}, beside("00002-of-00009.gguf"));
    } catch (const std::exception&) {
        broken = true;
    }
    CHECK(broken && now == 0);

    // Files that only help another model are not run on their own.
    for (const char* name : {"mtp-Model-Q8_0.gguf", "Model-draft-Q4_K_M.gguf", "Model-DFlash-Q8_0.gguf", "model-eagle3.gguf"}) CHECK(models_view::draft_head({name, 1, ""}));
    CHECK(!models_view::draft_head(q4) && !models_view::draft_head({"Craftdraftsman-Q4_K_M.gguf", 1, ""}));
}
