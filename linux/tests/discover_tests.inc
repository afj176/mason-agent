// Discover (docs/design/discover.md): the shared examples, what fits, search, compare, the title bar's row and the reader
// against a stand-in for Hugging Face.
#include "discover_reader.hpp"

namespace {

namespace discover = mason::discover;

HubBuild discover_build(const std::string& quant, double gib, const std::string& name = "Nova-30B") { return {name + "-" + quant + ".gguf", static_cast<int64_t>(gib * kGiB), std::string(64, 'a')}; }
std::time_t discover_now() { return *discover::parse_time("2026-12-22T12:00:00Z"); }
discover::Model discover_model(const std::string& id, double trending, std::optional<double> score, double gib, bool images = false, int days = 5) {
    discover::Model model;
    model.id = id;
    model.trending = trending;
    model.downloads = static_cast<int64_t>(trending * 1000);
    model.created = discover_now() - days * 24 * 3600;
    model.context = 262144;
    model.images = images;
    model.tools = model.thinks = true;
    model.license = "apache-2.0";
    if (score) model.scores.push_back({"b/swe", "main", *score});
    HubRepository build;
    build.id = id + "-GGUF";
    build.revision = std::string(40, '0');
    build.builds = {discover_build("Q4_K_M", gib), discover_build("Q8_0", gib * 1.8)};
    model.build = build;
    return model;
}
std::string joined_with(const std::vector<std::string>& parts, const char* between) {
    std::string all;
    for (const std::string& part : parts) all += (all.empty() ? "" : between) + part;
    return all;
}
std::string ids_of(const std::vector<discover::Hit>& hits) {
    std::vector<std::string> ids;
    for (const auto& hit : hits) ids.push_back(hit.model.id);
    return joined_with(ids, ",");
}
void same(const std::string& got, const std::string& want, const std::string& what) {
    if (got != want) std::cerr << "Discover " << what << ": '" << got << "' (wants '" << want << "')\n";
    CHECK(got == want);
}

void test_discover_examples() {
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "discover" / "rules.json"));
    for (const json& c : shared["titles"]) same(discover::title(c[0]), c[1], "title");
    const auto ids = shared["sameTitles"]["ids"].get<std::vector<std::string>>();
    const auto names = discover::titles(ids);
    for (size_t i = 0; i < ids.size(); i++) same(names.at(ids[i]), shared["sameTitles"]["names"][i], "same titles");
    for (const json& c : shared["counts"]) same(discover::count(c[0]), c[1], "count");
    for (const json& c : shared["weights"]) same(discover::weight(c[0]), c[1], "weight");
    for (const json& c : shared["licences"]) same(discover::licence(c[0]), c[1], "licence");
    for (const json& c : shared["ages"]["cases"]) same(discover::age(discover::parse_time(c[0]), *discover::parse_time(shared["ages"]["now"])), c[1], "age");
    const json& parents = shared["roots"]["parents"];
    const auto parent = [&](const std::string& id) -> std::optional<discover::Parent> {
        if (!parents.contains(id) || !parents[id].is_array()) return std::nullopt;
        return discover::Parent{parents[id][0], parents[id][1].get<std::vector<std::string>>()};
    };
    for (const json& c : shared["roots"]["cases"]) same(discover::root(c[0], parent(c[0]), parent, split(c[1], ' ', false)), c[2], "root of " + c[0].get<std::string>() + " for '" + c[1].get<std::string>() + "'");
    for (const json& c : shared["helpers"]) CHECK(discover::helper(c[0], c[1].get<std::vector<std::string>>()) == c[2].get<bool>());
    for (const json& c : shared["plainCopies"]) CHECK(discover::plain_copy(c[0], c[1]) == c[2].get<bool>());
    for (const json& c : shared["buildOf"]) {
        std::vector<std::pair<std::string, bool>> made;
        for (const json& one : c["made"]) made.push_back({one[0], one[1]});
        same(discover::build_of(c["model"], made), c["is"], "build");
    }
    for (const json& c : shared["whole"]) {
        HubRepository repository;
        std::vector<std::string> got, want;
        for (const json& one : c["builds"]) repository.builds.push_back(discover_build(one[0], one[1]));
        const auto whole = discover::whole_model(repository, c["parameters"]);
        for (const HubBuild& build : whole->builds) got.push_back(build.file);
        for (const json& one : c["is"]) want.push_back("Nova-30B-" + one.get<std::string>() + ".gguf");
        same(joined_with(got, "|"), joined_with(want, "|"), "files that hold the model");
    }
    for (const json& c : shared["ladders"]) {
        std::vector<HubBuild> builds;
        for (const json& one : c["builds"]) builds.push_back(discover_build(one[0], one[1]));
        const auto best = std::find_if(builds.begin(), builds.end(), [&](const HubBuild& one) { return one.file.find(c["best"].get<std::string>()) != std::string::npos; });
        std::vector<std::string> got, want;
        for (const auto& [label, build] : discover::ladder(builds, *best, c["fits"])) got.push_back(label + "=" + build.file);
        for (const json& one : c["is"]) want.push_back(one[0].get<std::string>() + "=Nova-30B-" + one[1].get<std::string>() + ".gguf");
        same(joined_with(got, "|"), joined_with(want, "|"), "ladder");
    }
    for (const json& c : shared["scores"]) {
        discover::Model model;
        for (const json& one : c["results"]) model.scores.push_back({"b/x", "t", one[0], one[1], one[2]});
        CHECK(discover::score(model, "b/x|t") && discover::score(model, "b/x|t")->value == c["is"].get<double>());
    }
    std::vector<discover::Model> scored;
    for (const json& own : shared["codingKey"]["models"]) {
        discover::Model model;
        for (const json& key : own) model.scores.push_back({split(key, '|', false)[0], split(key, '|', false)[1], 1});
        scored.push_back(model);
    }
    same(discover::coding_key(scored, [&](const std::string& id) { return shared["codingKey"]["tags"][id].get<std::vector<std::string>>(); }), shared["codingKey"]["is"], "coding score");
    for (const json& c : shared["asks"]) {
        const json& want = c[1];
        discover::Ask ask;
        ask.name = want.value("name", "");
        ask.repository = want.value("repository", "");
        ask.quant = want.value("quant", "");
        if (want.contains("underGb")) ask.under_gb = want["underGb"].get<double>();
        if (want.contains("context")) ask.context = want["context"].get<int>();
        ask.fits = want.value("fits", false);
        ask.images = want.value("images", false);
        ask.audio = want.value("audio", false);
        ask.tools = want.value("tools", false);
        ask.thinks = want.value("thinks", false);
        ask.coding = want.value("coding", false);
        ask.fresh = want.value("new", false);
        if (!(discover::parse(c[0]) == ask)) std::cerr << "Discover ask '" << c[0] << "' gives name '" << discover::parse(c[0]).name << "'\n";
        CHECK(discover::parse(c[0]) == ask);
    }
    for (const json& c : shared["chips"]) {
        std::vector<std::string> got;
        for (const auto& [label, without] : discover::chips(discover::parse(c[0]))) got.push_back(label);
        same(joined_with(got, "|"), joined_with(c[1].get<std::vector<std::string>>(), "|"), "chips");
    }
    for (const json& c : shared["words"]) same(discover::words(c["page"], c["id"]), c["is"], "words");
    for (const json& c : shared["sentences"]) same(discover::sentence(c[0].get<std::vector<std::string>>()), c[1], "sentence");
}

void test_discover_rules() {
    // What fits, on a 24 GB card and 64 GB of system memory.
    MemoryReading memory{"NVIDIA GeForce RTX 4090", 24 * kGiB, 24 * kGiB, true};
    memory.system_free_bytes = memory.system_total_bytes = 64 * kGiB;
    const discover::Pc pc = discover::pc_of({memory, {}, ""});
    const std::string key = "b/swe|main";
    const auto strong = discover_model("a/Strong-30B", 50, 74.1, 14.6, true), popular = discover_model("b/Popular-27B", 90, 42.2, 16.4, true), tiny = discover_model("c/Tiny-3B", 20, 21.2, 2.6);
    const auto wide = discover_model("d/Wide-95B", 70, 60, 30), huge = discover_model("e/Huge-600B", 80, 80, 217);
    auto none = strong;
    none.id = "f/None";
    none.build.reset();
    discover::Day day;
    day.at = discover_now();
    day.models = {strong, popular, tiny, wide, huge};
    day.makers = {{"a", {"Acme", ""}}};
    day.coding_key = key;
    day.coding_name = "SWE";
    const auto hit = [&](const discover::Model& model, const std::string& here = "") { return discover::Hit{model, discover::fit(model, pc, "", nullptr, here)}; };
    CHECK(hit(strong).fit.wholly() && hit(strong).fit.enough() && hit(strong).fit.line().tone == Tone::Good);
    CHECK(hit(wide).fit.place == discover::Place::Split);
    same(hit(wide).fit.line().text, "Slower: part in system memory", "a model that needs system memory");
    CHECK(hit(huge).fit.place == discover::Place::TooBig && starts_with(hit(huge).fit.line().text, "Too big, needs 2"));
    same(hit(none).fit.line().text, "No build to run yet", "no build");
    same(hit(strong, "On this computer").fit.line().text, "On this computer", "here already");
    auto gated = strong;
    gated.build->gated = true;
    same(discover::fit(gated, pc).line().text, "Needs access", "access");
    auto newer = strong;
    newer.architecture = "nova2";
    same(discover::fit(newer, pc, "", [](const std::string&) { return std::optional(false); }).line().text, "Needs a newer llama.cpp", "engine");
    CHECK(discover::fit(discover_model("g/Big-30B", 1, std::nullopt, 11.5), pc, "", nullptr, "", nullptr, 12.0).build->file.find("Q4_K_M") != std::string::npos);
    CHECK(discover::fit(strong, pc, "", nullptr, "", nullptr, 5.0).build->bytes > 5 * kGiB);
    same(discover::quant(discover::fit(strong, pc, "Q8_0").build->file), "Q8_0", "a build asked for by name");
    // A read header is judged by the card's own rules, and changes what the estimate said.
    MemoryReading used = memory;
    used.free_bytes = 23 * kGiB;
    used.system_free_bytes = 48 * kGiB;
    const discover::Pc reading = discover::pc_of({used, {}, ""});
    const discover::Known need = [](const discover::Model&, const HubBuild& build) {
        MemoryProfile profile;
        profile.weight_bytes = static_cast<double>(build.bytes);
        profile.kv_bytes_per_token = 2000;
        profile.workspace_bytes = kGiB;
        profile.max_context = 262144;
        profile.context_declared = true;
        profile.blocks = 32;
        return std::optional(profile);
    };
    const discover::Fit read = discover::fit(strong, reading, "", nullptr, "", need);
    CHECK(read.place == discover::Place::Graphics && read.room == 262144);
    CHECK(discover::fit(huge, reading, "", nullptr, "", need).place == discover::Place::TooBig && discover::fit(wide, reading, "", nullptr, "", need).place == discover::Place::Split);

    // Search.
    std::vector<discover::Hit> all;
    for (const auto& model : {popular, tiny, wide, huge, strong, none}) all.push_back(hit(model));
    const std::time_t now = discover_now();
    const discover::Ask ask = discover::parse("reads images, under 20 GB");
    const auto found = discover::find(all, ask, discover::Order::BestMatch, key, now);
    same(ids_of(found.matches), "a/Strong-30B,b/Popular-27B", "matches in order of the coding score");
    CHECK(std::any_of(found.close.begin(), found.close.end(), [](const auto& one) { return one.model.id == "c/Tiny-3B" && one.miss == "Can’t read images"; }));
    CHECK(std::none_of(found.close.begin(), found.close.end(), [](const auto& one) { return one.model.id == "d/Wide-95B"; }));
    same(discover::why_first(found.matches[0], found.matches, ask, discover::Order::BestMatch, &day, now), "Reads images, is under 20 GB, has room for coding sessions here and has the top SWE score of these results (74.1).", "why it's first");
    same(discover::find(all, ask, discover::Order::Trending, key, now).matches[0].model.id, "b/Popular-27B", "trending order");
    same(discover::find(all, {}, discover::Order::Smallest, key, now).matches[0].model.id, "c/Tiny-3B", "smallest order");
    // With a name, a match that misses more is still listed.
    same(discover::find(all, discover::parse("huge under 10 gb with audio"), discover::Order::BestMatch, key, now).close.at(0).model.id, "e/Huge-600B", "close by name");
    for (const auto& [label, without] : discover::chips(ask)) {
        if (label == "Under 20 GB") CHECK(!without.under_gb && without.images && without.fits);
    }
    // A quick filter stays while more is typed, and what is typed goes first.
    discover::Ask kept;
    kept.images = true;
    kept.under_gb = 10;
    const discover::Ask both = discover::joined(discover::parse("nova under 20 gb"), kept);
    CHECK(both.name == "nova" && both.images && both.under_gb == 20.0);
    CHECK(discover::joined(discover::parse("Qwen/Qwen3.5-9B"), kept) == discover::parse("Qwen/Qwen3.5-9B"));
    CHECK(discover::joined(discover::parse("https://huggingface.co/Qwen/Qwen3.5-9B"), kept).repository == "Qwen/Qwen3.5-9B" && !discover::joined(discover::parse("https://huggingface.co/Qwen/Qwen3.5-9B"), kept).images);
    // A search that names the maker puts that maker's first.
    same(discover::ordered({hit(strong), hit(discover_model("swarm/Little-1B", 1, std::nullopt, 1))}, discover::Order::BestMatch, key, {"swarm"}).at(0).model.id, "swarm/Little-1B", "a maker by name");
    same(discover::build_name({"x/Nova-30B-NVFP4.gguf", 1, ""}), "NVFP4", "a build without a usual name");
    same(discover::build_name({"Nova-30B-Q4_K_M-00001-of-00002.gguf", 1, ""}), "Q4_K_M", "a build in parts");
    same(discover::build_name({"Nova-30B-bf16.gguf", 1, ""}), "BF16", "a build at full precision");
    auto heavy = strong;
    heavy.parameters = 30000000000;
    same(discover::weight_beside(heavy), "", "the size is in the name");
    heavy.id = "a/Strong";
    same(discover::weight_beside(heavy), "30B", "the size beside the name");

    // The page's sections.
    std::vector<discover::Hit> hits;
    for (const auto& model : day.models) hits.push_back(hit(model));
    same(ids_of(discover::spotlight(hits)), "b/Popular-27B,a/Strong-30B,c/Tiny-3B", "the spotlight fits and trends");
    same(discover::trending(hits, 2).at(1).model.id, "e/Huge-600B", "trending hides nothing");
    same(ids_of(discover::best_at_coding(hits, key)), "a/Strong-30B,b/Popular-27B,c/Tiny-3B", "best at coding");
    same(ids_of(discover::small_ones(hits)), "c/Tiny-3B", "small and quick");
    const auto facts = discover::facts(hit(strong), day, hits);
    CHECK(facts.size() == 3);
    same(facts.at(1), "74.1 on SWE, the top coding score of today’s models that fit here", "a fact");
    same(facts.at(2), "Calls tools, thinks and reads images", "a fact");
    const auto alike = discover::alike(hit(popular), hits, day);
    CHECK(alike.size() >= 2 && alike[0].second == "Scores higher on SWE" && (alike[1].second == "Longer context, 256K" || alike[1].second == "A fifth of the size or less"));

    // A name finds the original before its copies, also when the model itself is made with little context.
    auto mini = tiny;
    mini.id = "o/Mini-1B";
    mini.context = 8192;
    mini.trending = 9;
    mini.scores.clear();
    auto copy = mini;
    copy.id = "q/Mini-1B-GGUF";
    copy.context = 0;
    copy.trending = 1;
    auto tuned = copy;
    tuned.id = "r/Mini-1B-Wild";
    same(ids_of(discover::find({hit(copy), hit(tuned), hit(mini)}, discover::parse("mini 1b"), discover::Order::BestMatch, key, now).matches), "o/Mini-1B,r/Mini-1B-Wild,q/Mini-1B-GGUF", "a name finds the original first");

    // Compare and the title bar.
    const auto rows = discover::compare({hit(strong), hit(tiny), hit(huge)}, &day, [](const discover::Model& model) { return std::string(model.id == "c/Tiny-3B" ? "4 of 4 pass" : ""); });
    const auto row = [&](const std::string& name) { return *std::find_if(rows.begin(), rows.end(), [&](const auto& one) { return one.name == name; }); };
    CHECK(row("SWE").best == 2 && row("SWE").cells[0] == "74.1");
    same(row("Context here").cells[2], "Doesn’t fit wholly", "compare");
    CHECK(row("Your coding test").best == -1 && row("Your coding test").cells == (std::vector<std::string>{"Not tried", "4 of 4 pass", "Not tried"}));
    same(row("Licence").cells[0], "Apache 2.0", "compare");
    CHECK(discover::new_and_fits(hits, key, &popular, {}, now) && discover::new_and_fits(hits, key, &popular, {}, now)->model.id == "a/Strong-30B");
    CHECK(!discover::new_and_fits(hits, key, &strong, {}, now) && !discover::new_and_fits(hits, key, &popular, {"a/Strong-30B"}, now) && !discover::new_and_fits(hits, key, nullptr, {}, now));
    auto unscored = popular, old = strong;
    unscored.scores.clear();
    old.created = now - 31 * 24 * 3600;
    CHECK(!discover::new_and_fits(hits, key, &unscored, {}, now) && !discover::new_and_fits({hit(old)}, key, &popular, {}, now));
    LocalModel file;
    file.name = "Strong-30B-Q4_K_M";
    file.path = "/m/Strong-30B-Q4_K_M.gguf";
    file.bytes = 1;
    CHECK(discover::is_file(strong, file));
    file.name = "Other-Q4_K_M";
    file.path = "/m/Other-Q4_K_M.gguf";
    CHECK(!discover::is_file(strong, file));
    // The build that is here is the one shown; a file from elsewhere keeps its own size, and one that isn't what was asked
    // for steps aside.
    discover::Model two = strong;
    const auto gib = [](double size) { return static_cast<int64_t>(size * kGiB); };
    two.build->builds = {{"Nova-30B-Q2_K.gguf", gib(10), ""}, {"Nova-30B-Q4_K_M.gguf", gib(20), ""}};
    const auto here = [&](const std::string& name, double size) {
        LocalModel one;
        one.name = name;
        one.path = "/m/" + name;
        one.bytes = gib(size);
        return one;
    };
    const auto small = discover::mine(two, here("Nova-30B-Q2_K.gguf", 10)), other = discover::mine(two, here("Nova-30B-Q3_K_M.gguf", 14));
    CHECK(small && small->file == two.build->builds[0].file && other && other->file == "Nova-30B-Q3_K_M.gguf" && discover::bytes_of(*two.build, *other) == static_cast<double>(gib(14)));
    CHECK(!discover::mine(two, here("Nova-30B-Q2_K.gguf", 10), "Q4_K_M") && !discover::mine(two, here("Nova-30B-Q4_K_M.gguf", 20), "", 15.0) && discover::mine(two, here("Nova-30B-Q2_K.gguf", 10), "Q2_K", 15.0));
}

/// A stand-in for Hugging Face: one model with two copies, a page, scores, a benchmark and a maker.
struct StandInHub {
    std::mutex lock;
    std::vector<std::string> asked;
    bool busy = false, down = false;
    size_t count() {
        std::lock_guard<std::mutex> guard(lock);
        return asked.size();
    }
    discover::WebReply answer(const std::string& address) {
        std::string url;
        for (size_t i = address.find('/', 8); i < address.size(); i++) {
            if (address[i] == '%' && i + 2 < address.size()) {
                url += static_cast<char>(std::stoi(address.substr(i + 1, 2), nullptr, 16));
                i += 2;
            } else {
                url += address[i];
            }
        }
        {
            std::lock_guard<std::mutex> guard(lock);
            asked.push_back(url);
        }
        if (down) throw Error("no network");
        if (busy) return {429, ""};
        const auto has = [&](const char* text) { return url.find(text) != std::string::npos; };
        const json made = {{"relation", "quantized"}, {"models", {{{"id", "acme/Nova-30B"}}}}};
        const json gguf = {{"total", 30000000000}, {"context_length", 262144}, {"architecture", "nova"}, {"chat_template", "{% if tools %}{% for tool in tools %}<tool_call>{% endfor %}{% endif %}"}};
        const auto file = [](const char* name, int64_t size) { return json{{"rfilename", name}, {"size", size}, {"lfs", {{"sha256", std::string(64, 'a')}, {"size", size}}}}; };
        if (starts_with(url, "/api/models?")) {
            if (has("base_model:quantized:acme/Nova-30B")) return {200, json::array({{{"id", "u/Nova-30B-GGUF"}, {"tags", {"gguf"}}, {"downloads", 500}, {"gguf", gguf}}}).dump()};
            if (has("search=nothing")) return {200, "[]"};
            return {200, json::array({{{"id", "u/Nova-30B-GGUF"}, {"pipeline_tag", "image-text-to-text"}, {"tags", {"gguf"}}, {"trendingScore", 40}, {"baseModels", made}},
                                      {{"id", "w/Nova-30B-Wild-GGUF"}, {"tags", {"gguf"}}, {"trendingScore", 2}, {"baseModels", made}},
                                      {{"id", "v/Speak"}, {"pipeline_tag", "text-to-speech"}, {"trendingScore", 90}}}).dump()};
        }
        if (starts_with(url, "/api/models/acme/Nova-30B?")) {
            return {200, json{{"id", "acme/Nova-30B"}, {"pipeline_tag", "image-text-to-text"}, {"tags", json::array()}, {"downloads", 2000000}, {"createdAt", "2026-12-10T00:00:00Z"}, {"cardData", {{"license", "mit"}}},
                              {"childrenModelCount", {{"quantized", 338}, {"finetune", 83}, {"adapter", 19}, {"drafter", 12}}},
                              {"evalResults", {{{"verified", false}, {"data", {{"dataset", {{"id", "b/swe"}, {"task_id", "m"}}}, {"value", 74.1}}}}}}}.dump()};
        }
        if (url == "/api/models/u/Nova-30B-GGUF?blobs=true") {
            return {200, json{{"id", "u/Nova-30B-GGUF"}, {"sha", std::string(40, 'b')}, {"tags", {"gguf"}}, {"siblings", {file("Nova-30B-Q4_K_M.gguf", 15000000000), file("mmproj-F16.gguf", 900000000), {{"rfilename", "README.md"}, {"size", 10}}}}}.dump()};
        }
        if (starts_with(url, "/api/models/u/Nova-30B-GGUF?")) return {200, json{{"id", "u/Nova-30B-GGUF"}, {"tags", {"gguf"}}, {"baseModels", made}}.dump()};
        if (url == "/acme/Nova-30B/raw/main/README.md") return {200, "# Nova\n\nNova 30B is a model for coding and long agent work on your own computer. It reads images."};
        if (url == "/api/organizations/acme/overview") return {200, json{{"fullname", "Acme Inc."}, {"avatarUrl", "https://cdn-avatars.huggingface.co/a.png"}}.dump()};
        if (url == "/a.png") return {200, "png", "image/png"};
        return {404, ""};
    }
};

void test_discover_reader() {
    Sandbox box;
    const fs::path home = box.home / "discover";
    StandInHub hub;
    const discover::WebGet web = [&](const std::string& url, double, size_t, const CancelToken&) { return hub.answer(url); };
    discover::Reader reader(home, web);
    CHECK(!reader.saved() && hub.count() == 0);  // Nothing is asked before Discover opens.
    const discover::Day day = reader.day(nullptr);
    CHECK(day.models.size() == 1);
    const discover::Model& one = day.models.at(0);
    CHECK(one.id == "acme/Nova-30B" && one.trending == 42 && one.downloads == 2000500);
    CHECK(one.builds == 338 && one.fine_tunes == 83 && one.add_ons == 19 && one.speed_helpers == 12 && one.license == "mit");
    CHECK(one.context == 262144 && one.images == true && one.tools == true && one.architecture == "nova" && one.scores.size() == 1);
    CHECK(one.build && one.build->id == "u/Nova-30B-GGUF" && discover::runnable(one.build).size() == 1 && one.build->projector());
    CHECK(discover::bytes_of(*one.build, discover::runnable(one.build)[0]) == 15900000000.0);
    CHECK(starts_with(one.words, "Nova 30B is a model"));
    same(day.makers.at("acme").name, "Acme", "the maker's display name");
    // The day's list is kept and read again, whole.
    const auto kept = discover::Reader(home, web).saved();
    CHECK(kept && discover::to_json(*kept) == discover::to_json(day) && kept->models[0].build && discover::runnable(kept->models[0].build).size() == 1);
    const std::string picture = reader.picture("acme", nullptr);
    CHECK(!picture.empty() && read_file(picture) == "png" && reader.kept_picture("acme") == picture && reader.picture("../evil", nullptr).empty());
    size_t before = hub.count();
    const auto found = reader.search(discover::parse("nova"), &day, nullptr);
    CHECK(found.size() == 1 && found[0].id == "acme/Nova-30B" && hub.count() - before <= 2);  // A model read before isn't read again.
    CHECK(reader.search(discover::parse("nothing"), &day, nullptr).empty());                 // No match is no error.
    CHECK(reader.model("u/Nova-30B-GGUF", nullptr) && reader.model("u/Nova-30B-GGUF", nullptr)->id == "acme/Nova-30B");
    CHECK(reader.build("u/Nova-30B-GGUF", nullptr).builds.size() == 2);
    // Searches are kept: the same words again, also after a restart, ask nothing.
    const fs::path searches = home / discover::kSearchFile;
    const auto older = [&](int hours) {
        json all = json::parse(read_file(searches));
        for (json& one : all) one["answer"]["at"] = std::time(nullptr) - hours * 3600;
        write_file_atomic(searches, all.dump());
    };
    before = hub.count();
    discover::Reader fresh(home, web);
    const auto again = fresh.search(discover::parse("NOVA reads images"), &day, nullptr);
    CHECK(again.size() == 1 && again[0].id == "acme/Nova-30B" && again[0].build && hub.count() == before && fresh.maker_of("acme"));
    older(2);
    CHECK(discover::Reader(home, web).search(discover::parse("nova"), &day, nullptr).size() == 1 && hub.count() > before);  // After an hour it is asked again.
    older(2);
    hub.down = true;
    CHECK(discover::Reader(home, web).search(discover::parse("nova"), &day, nullptr).size() == 1);  // Without a network the older answer is shown.
    CHECK_THROWS(discover::Reader(home, web).search(discover::parse("other words"), &day, nullptr));
    CHECK(read_file(searches).find("other words") == std::string::npos);  // No answer isn't kept.
    hub.down = false;
    write_file_atomic(searches, "[ broken");
    before = hub.count();
    CHECK(discover::Reader(home, web).search(discover::parse("nova"), &day, nullptr).size() == 1 && hub.count() > before);
    before = hub.count();
    hub.busy = true;
    bool busy = false;
    try {
        discover::Reader(home, web).day(nullptr);
    } catch (const HubBusy&) {
        busy = true;
    }
    CHECK(busy);
    hub.busy = false;
    hub.down = true;
    before = hub.count();
    bool down = false;
    try {
        discover::Reader(home, web).day(nullptr);
    } catch (const HubBusy&) {
    } catch (const Error&) {
        down = true;
    }
    CHECK(down && hub.count() - before <= 2);
    CHECK(discover::Reader(home, web).saved());  // The last list stays when Hugging Face doesn't answer.
    // Someone who leaves stops the reading.
    hub.down = false;
    const CancelToken cancel = std::make_shared<std::atomic_bool>(true);
    bool stopped = false;
    try {
        discover::Reader(home, web).day(cancel);
    } catch (const Cancelled&) {
        stopped = true;
    }
    CHECK(stopped);
}

/// Someone else's words in the terminal: nothing in them acts on it, and columns line up whatever the letters.
void test_discover_terminal() {
    CHECK(term::plain("Nova\x1b[31m 9B\x1b]0;own\x07\r\n\tnow") == "Nova[31m 9B]0;ownnow");
    CHECK(term::plain("a\u202Eb\u200Bc\u2028d") == "abcd" && term::plain("“Qwen4”, größer 模型") == "“Qwen4”, größer 模型");
    CHECK(term::columns("模型 9B") == 7 && term::columns("\x1b[1mbold\x1b[0m") == 4 && term::columns("e\u0301") == 1);
    CHECK(term::cut("模型模型", 5) == "模型…" && term::cut("short", 5) == "short" && term::cut("longer", 5) == "long…");
    CHECK(term::fill("模型", 6) == "模型  " && term::fill("\x1b[1mlonger\x1b[0m", 4) == "lon…");
    CHECK(term::columns(term::fill("模型模型", 4)) == 4);
}

}  // namespace
