// The model pages (docs/design/model-pages.md): choosing a build, what couldn't be read, fits from the header and what fits
// with nothing else open.
#include "fit_check.hpp"
#include "least_used.hpp"

namespace {

void test_pages_examples() {
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "discover" / "rules.json"));
    const auto file = [](const json& quant) { return "Nova-30B-" + quant.get<std::string>() + ".gguf"; };
    const auto builds_of = [](const json& listed) {
        std::vector<HubBuild> builds;
        for (const json& one : listed) builds.push_back(discover_build(one[0], one[1]));
        return builds;
    };
    for (const json& c : shared["ladders"]) {
        const auto named = [&](const char* key) -> std::optional<HubBuild> {
            if (!c.contains(key)) return std::nullopt;
            for (const HubBuild& build : builds_of(c["builds"])) {
                if (build.file == file(c[key])) return build;
            }
            return std::nullopt;
        };
        std::vector<std::string> got, want;
        for (const auto& [label, build] : discover::ladder(builds_of(c["builds"]), *named("best"), c["fits"], named("alone"))) got.push_back(label + "=" + build.file);
        for (const json& one : c["is"]) want.push_back(one[0].get<std::string>() + "=" + file(one[1]));
        same(joined_with(got, "|"), joined_with(want, "|"), "ladder");
    }
    for (const json& c : shared["rows"]) {
        std::set<std::string> also;
        for (const json& one : c["also"]) also.insert(file(one));
        HubBuild best;
        for (const HubBuild& build : builds_of(c["builds"])) {
            if (build.file == file(c["best"])) best = build;
        }
        std::vector<std::string> got, want;
        for (const discover::BuildRow& row : discover::rows(builds_of(c["builds"]), best, c["fits"], std::nullopt, [&](const HubBuild& build) { return also.count(build.file) > 0; }, c["all"])) got.push_back(row.build.file + "=" + row.tag);
        for (const json& one : c["is"]) want.push_back(file(one[0]) + "=" + one[1].get<std::string>());
        same(joined_with(got, "|"), joined_with(want, "|"), "rows, " + c["about"].get<std::string>());
    }
    for (const json& c : shared["leastUsed"]) {
        const auto value = [](const json& number) { return number.is_number() ? std::optional(number.get<double>()) : std::nullopt; };
        std::optional<double> least = value(c["least"]), before;
        for (const json& now : c["values"]) {
            least = least_used::next(least, before, now);
            before = now.get<double>();
        }
        if (least != value(c["is"])) std::cerr << "Least used, " << c["about"] << ": " << least.value_or(-1) << "\n";
        CHECK(least == value(c["is"]));
    }
    for (const json& c : shared["fittingLines"]) {
        const auto of = [&](int fit) {
            std::vector<discover::Fit> all(c[2].get<size_t>());
            for (size_t i = 0; i < all.size(); i++) all[i].place = static_cast<int>(i) < fit ? discover::Place::Graphics : discover::Place::TooBig;
            return all;
        };
        same(discover::fitting_line(of(c[0]), of(c[1])), c[3], "how many fit");
    }
    std::vector<discover::Model> day;
    for (const json& id : shared["onTheList"]["ids"]) {
        discover::Model model;
        model.id = id;
        day.push_back(model);
    }
    for (const json& c : shared["onTheList"]["cases"]) {
        std::vector<std::string> got;
        for (const discover::Model& model : discover::on_the_list(day, discover::parse(c[0]))) got.push_back(model.id);
        same(joined_with(got, "|"), joined_with(c[1].get<std::vector<std::string>>(), "|"), "on the list for " + c[0].get<std::string>());
    }
    for (const json& c : shared["buildsHere"]) same(model_card::builds_here(c[0], c[1].is_number() ? std::optional(c[1].get<int>()) : std::nullopt), c[2], "builds here");
    for (const json& c : shared["howKnown"]) {
        const std::string how = c[0];
        MemoryProfile profile;
        if (how == "engine") profile.exact = std::make_shared<const needs::Table>();
        same(discover::how_known("Unsloth", how == "engine" || how == "header" ? std::optional(profile) : std::nullopt, how == "reading"), c[1], "how the fit is known");
    }
    for (const json& c : shared["when"]) same(model_card::when(c[0], c[1]), c[2], "now or alone");
}

void test_pages_fits() {
    discover::Fit fits;
    fits.place = discover::Place::Graphics;
    fits.build = discover_build("Q4_K_M", 15);
    fits.room = 131072;
    fits.need_gib = 18;
    discover::Fit slow = fits, big = fits, waiting = fits;
    slow.place = discover::Place::Split;
    slow.room = 0;
    big.place = discover::Place::TooBig;
    big.here = "On this computer";
    waiting.checking = true;
    CHECK(fits.word().text == "128K context" && slow.word().text == "Slower" && slow.word().tone == Tone::Tight && big.word().text == "Too big" && waiting.word().text == "Checking…" && waiting.line().text == "Checking the fit…");
    // Another answer is another build, another context, or that it fits.
    discover::Fit more = fits, shorter = fits, other = fits;
    more.need_gib = 19;
    shorter.room = 65536;
    other.build = discover_build("Q5_K_M", 18);
    CHECK(!fits.differs(more) && fits.differs(shorter) && fits.differs(slow) && fits.differs(other));

    MemoryReading memory{"NVIDIA GeForce RTX 4090", 24 * kGiB, 24 * kGiB, true};
    memory.system_free_bytes = memory.system_total_bytes = 64 * kGiB;
    const discover::Pc pc = discover::pc_of({memory, {}, ""});
    discover::Model none;
    none.id = "n/Nova-30B";
    discover::Model unread = none;
    unread.unread = unread.missed = true;
    CHECK(discover::fit(none, pc).place == discover::Place::NoBuild && discover::fit(unread, pc).place == discover::Place::Unread);
    same(discover::fit(unread, pc).line().text, "Couldn’t read its builds", "builds that couldn't be read");
    // A file that is here is judged and listed also while nothing on Hugging Face could be read.
    LocalModel here;
    here.name = "Nova-30B-Q4_K_M";
    here.path = "/m/Nova-30B-Q4_K_M.gguf";
    here.bytes = static_cast<int64_t>(15 * kGiB);
    const discover::Model with = discover::with_files(unread, {&here});
    CHECK(with.build && with.build->builds.size() == 1 && with.build->builds[0].file == "Nova-30B-Q4_K_M.gguf");
    CHECK(discover::fit_of(unread, *discover::mine(unread, here), pc, nullptr, "On this computer").wholly());
    discover::Model listed = none;
    listed.build = HubRepository{};
    listed.build->builds = {discover_build("Q4_K_M", 15), discover_build("Q8_0", 15)};
    CHECK(discover::with_files(listed, {&here}).build->builds.size() == 2 && !discover::with_files(none, {}).build);

    // An older file of a build that has been replaced since, here in parts: it stands for the newer one, in its place.
    LocalModel older = here;
    older.name = "Nova-30B-UD-IQ1_S-00001-of-00002";
    older.path = "/m/UD-IQ1_S/" + older.name + ".gguf";
    older.bytes = static_cast<int64_t>(20 * kGiB);
    HubBuild newer{"UD-IQ1_S/" + older.name + ".gguf", static_cast<int64_t>(21 * kGiB), "a"};
    newer.parts = {{newer.file, static_cast<int64_t>(10 * kGiB), "a"}, {"UD-IQ1_S/Nova-30B-UD-IQ1_S-00002-of-00002.gguf", static_cast<int64_t>(11 * kGiB), "b"}};
    listed.build->builds = {discover_build("Q8_0", 28), newer, discover_build("Q2_K", 20.5)};
    const std::vector<HubBuild> stands = discover::runnable(discover::with_files(listed, {&older}).build);
    CHECK(stands.size() == 3 && discover::build_name(stands[0]) == "IQ1_S" && stands[0].bytes == older.bytes && discover::build_name(stands[1]) == "Q2_K");
    listed.build->builds = {{"a/model.gguf", static_cast<int64_t>(15 * kGiB), "a"}, {"b/model.gguf", static_cast<int64_t>(28 * kGiB), "b"}};
    older.path = "/m/model.gguf";
    CHECK(discover::with_files(listed, {&older}).build->builds.size() == 3);

    // A list with something missing is read again after an hour, one from an earlier Mason at once.
    discover::Day day;
    const std::time_t now = day.at = discover_now();
    day.facts = discover::Day::kFacts;
    discover::Day loose = day, earlier = day;
    loose.loose = true;
    earlier.facts = 0;
    CHECK(!day.old(now + 23 * 3600) && day.old(now + 25 * 3600) && day.old(now - 1) && loose.old(now + 2 * 3600) && !loose.old(now + 50 * 60) && earlier.old(now));
    CHECK(discover::day_from(discover::to_json(loose))->loose && !discover::day_from(discover::to_json(day))->loose && discover::day_from(discover::to_json(day))->facts == discover::Day::kFacts);

    // The card's words while another build of its model is in use.
    CHECK(model_card::build_in_use("Q4_K_M") == "Q4_K_M is in use" && model_card::switch_buttons("Q4_K_M", "Q6_K") == std::make_pair(std::string("Switch to Q6_K"), std::string("Keep Q4_K_M")));
    same(model_card::keeps_running("Q4_K_M", "Q6_K", true), "Q4_K_M keeps running until you switch. Mason unloads it first, then loads Q6_K.", "what runs until then");
    same(model_card::keeps_running("Q4_K_M", "Q6_K", false), "Q4_K_M keeps running until you switch.", "what runs until then");
}

/// An RTX 4090 with so many MiB in use, and so much of 64 GiB of system memory free.
MemoryReading pages_reading(double used_mib, double free_gib = 40, bool shared = false) {
    constexpr double kMiB = 1048576.0;
    MemoryReading memory{"NVIDIA GeForce RTX 4090", (24576 - used_mib) * kMiB, 24576 * kMiB, true};
    memory.devices = "CUDA0";
    memory.shared = shared;
    memory.system_total_bytes = 64 * kGiB;
    memory.system_free_bytes = free_gib * kGiB;
    memory.cards = {memory};
    return memory;
}

void test_nothing_else_open() {
    Sandbox box;
    constexpr double kMiB = 1048576.0;
    const fs::path home = box.home / "least", file = home / least_used::kFile;
    fs::create_directories(home);
    const auto on = [&] { return least_used::read(home).on(pages_reading(0)); };
    const auto written = [&](const std::string& text, int later) {
        write_file_atomic(file, text);
        fs::last_write_time(file, fs::file_time_type::clock::now() + std::chrono::seconds(later));
    };
    // One reading alone is not learned, two in a row are.
    least_used::learn(pages_reading(700, 52), home);
    CHECK(!fs::exists(file) && least_used::read(home).devices.empty() && !least_used::read(home).system_gib);
    least_used::learn(pages_reading(720, 51), home);
    CHECK(on() == 720.0 && least_used::read(home).system_gib == 13.0 && fs::exists(file));
    // The same number right away may be the same answer of the engine, so it does not count twice.
    const fs::path again = box.home / "again";
    least_used::learn(pages_reading(100, 60), again);
    least_used::learn(pages_reading(100, 60), again);
    CHECK(least_used::read(again).devices.empty());
    least_used::learn(pages_reading(720, 51), home);
    // More in use changes nothing, a reading that failed neither, and another card has its own.
    least_used::learn(pages_reading(9000, 30), home);
    least_used::learn(pages_reading(9000, 30), home);
    least_used::learn({}, home);
    MemoryReading smaller = pages_reading(0);
    smaller.total_bytes = 8192 * kMiB;
    CHECK(on() == 720.0 && !least_used::read(home).on(smaller));
    // The other Mason (the terminal) wrote a lower one.
    json lower = json::parse(read_file(file));
    lower["Devices"].begin().value() = 300;
    written(lower.dump(), 5);
    CHECK(on() == 300.0);
    written("{ broken", 9);
    CHECK(least_used::read(home).devices.empty());

    // Other apps then hold the least they ever did, and never more than they hold now.
    const least_used::Least known{{{least_used::key(pages_reading(0)), 700}}, 12};
    model_card::Room full{pages_reading(10240 + 8192, 44), {{"A", "/m/a.gguf", 10 * kGiB, true, 0, "CUDA0"}}, ""};
    const model_card::Room open = least_used::opened(full, known);
    const auto near = [](double a, double b) { return std::abs(a - b) < 1; };
    CHECK(near(full.other_apps(), 8192 * kMiB) && near(open.other_apps(), 700 * kMiB) && near(model_card::emptied(full).free_bytes, 16384 * kMiB) && near(model_card::emptied(open).free_bytes, 23876 * kMiB));
    CHECK(near(open.memory.system_free_bytes, 52 * kGiB) && near(open.memory.cards[0].free_bytes, open.memory.free_bytes) && near(open.memory.cards[0].system_free_bytes, 52 * kGiB));
    const model_card::Room little{pages_reading(500, 58), {}, ""};
    CHECK(least_used::opened(little, known).memory.free_bytes == little.memory.free_bytes && least_used::opened(little, known).memory.system_free_bytes == 58 * kGiB);
    const least_used::Gain gain = least_used::gain(full, open);
    CHECK(near(gain.graphics_mib, 7492) && std::abs(gain.system_gib - 8) < 0.001);
    same(least_used::apps_line(full, open), "Other apps are using 8.0 GB of graphics memory.", "what other apps use");
    written(json{{"Devices", known.devices}, {"System", 12.0}}.dump(), 12);
    CHECK(least_used::room(full, home) && !least_used::room({pages_reading(900, 51.5), {}, ""}, home));
    const model_card::Room in_ram{pages_reading(700, 20), {}, ""};
    same(least_used::apps_line(in_ram, least_used::opened(in_ram, known)), "Other apps are using 44.0 GB of system memory.", "or of system memory");
    const model_card::Room shared{pages_reading(2048, 40, true), {}, ""};
    same(least_used::apps_line(shared, least_used::opened(shared, known)), "Other apps are using 2.0 GB of this computer’s memory.", "or of the memory a chip shares");
    // The memory line and the two bars.
    same(model_card::free_line(model_card::emptied(full)), "RTX 4090, 16.0 of 24 GB free", "the memory line");
    same(model_card::free_only(model_card::emptied(full), true), "16.0 GB graphics memory free", "the memory in the popover");
    const std::vector<model_card::Hold> hold = model_card::apps_hold(full);
    CHECK(hold.size() == 2 && hold[0].name == "Graphics memory" && std::abs(hold[0].apps_gib - 8) < 0.01 && hold[0].total_gib == 24 && hold[1].name == "System memory" && std::abs(hold[1].apps_gib - 20) < 0.01 && hold[1].total_gib == 64);
    CHECK(model_card::apps_hold(shared).size() == 1 && model_card::apps_hold(shared)[0].name == "Shared memory");
    // Two cards that a model can run on together: each has its own least.
    MemoryReading pair = pages_reading(8192, 40);
    MemoryReading second = pages_reading(4096, 40);
    second.devices = "CUDA1";
    pair.cards = {pages_reading(8192, 40), second};
    const model_card::Room two{pair, {}, ""}, apart = least_used::opened(two, known);
    CHECK(near(apart.memory.cards[0].free_bytes, (24576 - 700) * kMiB) && near(apart.memory.cards[1].free_bytes, (24576 - 4096) * kMiB));

    // The pages keep what they show while readings only shiver.
    const MemoryReading shown = pages_reading(8000, 40);
    CHECK(steady(shown, pages_reading(8200, 40.3)).free_bytes == shown.free_bytes && steady(shown, pages_reading(8300, 40)).free_bytes == pages_reading(8300).free_bytes);
    CHECK(steady(shown, pages_reading(8000, 41)).system_free_bytes == 41 * kGiB && steady(std::nullopt, shown).free_bytes == shown.free_bytes);
}

/// The In use card while another build of its model runs, and with what would fit with nothing else open.
void test_card_beside() {
    MemoryProfile profile;
    profile.weight_bytes = 9 * kGiB;
    profile.kv_bytes_per_token = kGiB / 16384;
    profile.max_context = 262144;
    profile.context_declared = true;
    profile.blocks = 48;
    const auto at = [&](const model_card::Settings&) { return profile; };
    const auto draw = [&](const model_card::Room& room, int tokens) { return model_card::card("Nova-30B", "/m/Nova-30B-IQ3_XXS.gguf", {tokens, false, {}}, at, std::nullopt, false, room); };
    const auto best = [](const model_card::Card& card) {
        const auto found = std::find_if(card.sizes.begin(), card.sizes.end(), [](const model_card::Chip& chip) { return chip.best; });
        return found == card.sizes.end() ? model_card::Chip{} : *found;
    };
    const auto find = [](const model_card::Card& card, model_card::Action action) {
        return std::find_if(card.buttons.begin(), card.buttons.end(), [&](const model_card::Button& button) { return button.action == action; });
    };
    // Other apps hold 9 GB, and the build in use 6 GB that it gives back.
    const model_card::Room room{pages_reading(15 * 1024.0, 50), {{"Nova-30B", "/m/Nova-30B-Q4_K_M.gguf", 6 * kGiB, true, 0, "CUDA0"}}, ""};
    const model_card::Room open = least_used::opened(room, {{{least_used::key(room.memory), 700}}, 10});
    const int now = best(draw(room, 32768)).tokens, then = best(draw(open, 32768)).tokens;
    CHECK(now > 0 && then > now);

    model_card::Card beside = draw(room, now);
    model_card::beside_build(beside, "Q4_K_M", "IQ3_XXS", true);
    CHECK(beside.state_line == "Q4_K_M is in use" && beside.label == "Your choice" && beside.sentence == model_card::keeps_running("Q4_K_M", "IQ3_XXS", true) && beside.buttons.size() == 2);
    CHECK(find(beside, model_card::Action::Switch)->text == "Switch to IQ3_XXS" && find(beside, model_card::Action::Switch)->accent && find(beside, model_card::Action::Keep)->text == "Keep Q4_K_M" && !find(beside, model_card::Action::Keep)->accent);
    // One that isn't here has its Get where the switch would be.
    model_card::Card away = draw(room, now);
    model_card::beside_build(away, "Q4_K_M", "IQ3_XXS", false);
    CHECK(away.buttons.size() == 1 && away.buttons[0].action == model_card::Action::Keep && away.sentence == "Q4_K_M keeps running until you switch.");

    // With nothing else open the answer is another one: the label says which of the two is on show, and the sizes that only
    // fit then say so.
    model_card::Card card = draw(room, now);
    same(card.label, "Best fit for this computer", "the label before");
    const model_card::Alone alone = model_card::beside_open(card, draw(open, now));
    same(alone.answer, context_label(then) + " context", "what fits with nothing else open");
    same(card.label, "Best fit right now", "the label then");
    CHECK(alone.differs && best(card).line == "Best fit");
    for (const model_card::Chip& chip : draw(open, now).sizes) {
        const model_card::Card before = draw(room, now);
        const auto same_size = [&](const model_card::Chip& other) { return other.tokens == chip.tokens; };
        const bool freed = chip.fits && !std::find_if(before.sizes.begin(), before.sizes.end(), same_size)->fits;
        CHECK((std::find_if(card.sizes.begin(), card.sizes.end(), same_size)->line == model_card::kFitsAlone) == freed && (chip.tokens != then || freed));
    }
    // The same room says nothing.
    model_card::Card still = draw(room, now);
    const model_card::Alone none = model_card::beside_open(still, draw(room, now));
    CHECK(!none.differs && none.answer.empty() && still.label == "Best fit for this computer");

    // The builds that would be shown first in the two rooms, each one once.
    discover::Model model;
    model.id = "n/Nova-30B";
    model.build = HubRepository{};
    model.build->builds = {discover_build("Q4_K_M", 9), discover_build("Q6_K", 13), discover_build("Q8_0", 17)};
    const discover::Pc small = discover::pc_of(room), large = discover::pc_of(open);
    const std::vector<HubBuild> both = discover::best_in(model, {small, large}, nullptr);
    CHECK(both.size() == 2 && both[0].file == discover::fit(model, small).build->file && both[1].file == discover::fit(model, large).build->file && discover::best_in(model, {small, small}, nullptr).size() == 1);
}

/// A stand-in for Hugging Face with three models, where some questions get no answer.
struct DroppingHub {
    std::mutex lock;
    std::vector<std::string> asked;
    std::function<bool(const std::string&)> silent = nullptr, gone = nullptr;
    size_t count(const std::string& part = "") {
        std::lock_guard<std::mutex> guard(lock);
        return static_cast<size_t>(std::count_if(asked.begin(), asked.end(), [&](const std::string& one) { return one.find(part) != std::string::npos; }));
    }
    discover::WebGet web() {
        return [this](const std::string& address, double, size_t, const CancelToken&) { return answer(address); };
    }
    discover::WebReply answer(const std::string& address) {
        std::string url = address.substr(address.find('/', 8));
        for (const auto& [code, letter] : {std::pair{"%3A", ":"}, {"%2F", "/"}, {"%5B", "["}, {"%5D", "]"}}) url = replace_all(url, code, letter);
        bool drop = false, missing = false;
        {
            std::lock_guard<std::mutex> guard(lock);
            asked.push_back(url);
            drop = silent && silent(url);
            missing = gone && gone(url);
        }
        if (drop) throw Error("the line dropped");
        if (missing) return {404, ""};
        const auto has = [&](const std::string& text) { return url.find(text) != std::string::npos; };
        const auto made = [](const std::string& of) { return json{{"relation", "quantized"}, {"models", {{{"id", "n/" + of}}}}}; };
        // A repository that was renamed leads to its new name.
        if (starts_with(url, "/api/models/n/Old?")) return {307, "", "", "/api/models/n/Ada?" + url.substr(url.find('?') + 1)};
        if (starts_with(url, "/api/models/n/Away?")) return {308, "", "", "https://example.com/api/models/n/Ada"};
        const std::vector<std::string> all = {"Ada", "Bo", "Cy"};
        std::string one;
        for (const std::string& name : all) {
            if (has("/" + name + "?") || has("/" + name + "/") || has("n/" + name + "&") || has("/" + name + "-GGUF") || has("/" + name + "-Other-GGUF")) one = name;
        }
        if (starts_with(url, "/api/models?")) {
            if (!one.empty()) return {200, json::array({{{"id", "u/" + one + "-GGUF"}, {"tags", {"gguf"}}, {"gguf", {{"total", 3000000000}, {"context_length", 262144}, {"architecture", "nova"}}}}}).dump()};
            if (has("search=") && !has("search=a") && !has("search=n/ad") && !has("search=n%2Fad")) return {200, "[]"};
            json list = json::array();
            for (size_t i = 0; i < all.size(); i++) list.push_back({{"id", "u/" + all[i] + "-GGUF"}, {"pipeline_tag", "text-generation"}, {"tags", {"gguf"}}, {"trendingScore", 30 - i}, {"baseModels", made(all[i])}});
            return {200, list.dump()};
        }
        if (one.empty()) return url == "/api/organizations/n/overview" ? discover::WebReply{200, R"({"fullname":"Nova Labs"})"} : discover::WebReply{404, ""};
        if (starts_with(url, "/api/models/n/" + one + "?")) return {200, json{{"id", "n/" + one}, {"pipeline_tag", "text-generation"}, {"tags", json::array()}, {"createdAt", "2026-12-10T00:00:00Z"}}.dump()};
        for (const char* kind : {"-GGUF", "-Other-GGUF"}) {
            const std::string id = "u/" + one + kind;
            if (url == "/api/models/" + id + "?blobs=true")
                return {200, json{{"id", id}, {"sha", std::string(40, 'b')}, {"tags", {"gguf"}}, {"siblings", {{{"rfilename", one + "-Q4_K_M.gguf"}, {"size", 2000000000}, {"lfs", {{"sha256", std::string(64, 'a')}, {"size", 2000000000}}}}}}}.dump()};
            if (starts_with(url, "/api/models/" + id + "?")) return {200, json{{"id", id}, {"tags", {"gguf"}}, {"baseModels", made(one)}}.dump()};
        }
        return {404, ""};
    }
};

void test_unread_builds() {
    Sandbox box;
    DroppingHub hub;
    const auto reader_at = [&](const char* name) {
        auto reader = std::make_unique<discover::Reader>(box.home / name, hub.web());
        reader->again = std::chrono::milliseconds(5);
        return reader;
    };
    const auto of = [](const discover::Day& day, const char* id) {
        for (const discover::Model& model : day.models) {
            if (model.id == id) return model;
        }
        throw Error("Nothing to check.");
    };
    const auto silence = [&](std::function<bool(const std::string&)> silent) {
        std::lock_guard<std::mutex> guard(hub.lock);
        hub.silent = std::move(silent);
    };
    const auto part = [](const char* text) { return [text](const std::string& url) { return url.find(text) != std::string::npos; }; };
    // One answer that never comes: the model is there, says so, and is asked for again.
    silence(part("/Bo-GGUF?blobs"));
    auto reader = reader_at("unread");
    std::mutex stepping;
    std::vector<std::pair<size_t, size_t>> steps;
    const discover::Day day = reader->day(nullptr, [&](const std::vector<discover::Model>& models, size_t total) {
        std::lock_guard<std::mutex> guard(stepping);
        steps.push_back({models.size(), total});
    });
    CHECK(day.models.size() == 3 && of(day, "n/Bo").unread && of(day, "n/Bo").missed && !of(day, "n/Bo").build && !of(day, "n/Ada").missed && of(day, "n/Ada").build && !of(day, "n/Cy").missed && !day.loose);
    CHECK(hub.count("/Bo-GGUF?blobs") == 2);
    CHECK(steps == (std::vector<std::pair<size_t, size_t>>{{0, 3}, {1, 3}, {2, 3}, {3, 3}}));
    // Only that one is read again, and it is whole once it answers, in its place, and kept.
    size_t before = hub.count(), others = hub.count("Ada") + hub.count("Cy");
    const discover::Day still = reader->mend(day, nullptr);
    CHECK(of(still, "n/Bo").unread && hub.count() > before && hub.count("Ada") + hub.count("Cy") == others);
    silence(nullptr);
    const discover::Day mended = reader->mend(still, nullptr);
    CHECK(mended.models.size() == 3 && !of(mended, "n/Bo").missed && of(mended, "n/Bo").build && mended.models[1].id == "n/Bo" && mended.at == day.at);
    CHECK(!of(*reader_at("unread")->saved(), "n/Bo").missed);
    before = hub.count();
    CHECK(discover::to_json(reader->mend(mended, nullptr)) == discover::to_json(mended) && hub.count() == before);
    // What is worse than what the list had doesn't take its place.
    discover::Model worse = of(day, "n/Bo");
    CHECK(of(reader->with(mended, {worse}), "n/Bo").build);

    // A line that drops once for every question changes nothing.
    auto dropped = std::make_shared<std::set<std::string>>();
    silence([dropped](const std::string& url) { return url.find("blobs") == std::string::npos && dropped->insert(url).second; });
    const discover::Day once = reader_at("once")->day(nullptr);
    CHECK(once.models.size() == 3 && std::none_of(once.models.begin(), once.models.end(), [](const discover::Model& model) { return model.missed; }) && !once.loose);
    // A model Hugging Face said nothing of is read again.
    silence([](const std::string& url) { return starts_with(url, "/api/models/n/Cy?"); });
    const discover::Day partly = reader_at("loose")->day(nullptr);
    CHECK(partly.loose || std::any_of(partly.models.begin(), partly.models.end(), [](const discover::Model& model) { return model.missed; }));

    // "None" is only said of an answer, of a search and of a model.
    reader = reader_at("search");
    silence(part("search="));
    CHECK_THROWS(reader->search(discover::parse("quasar"), nullptr, nullptr));
    silence(nullptr);
    CHECK(reader->search(discover::parse("quasar"), nullptr, nullptr).empty());
    silence([](const std::string&) { return true; });
    CHECK_THROWS(reader->model("n/Ada", nullptr));
    silence(nullptr);
    CHECK(!reader->model("x/Nothing", nullptr) && reader->model("n/Ada", nullptr)->build);
    // A repository that was renamed is followed, on Hugging Face's own hosts only.
    CHECK(reader->model("n/Old", nullptr) && reader->model("n/Old", nullptr)->id == "n/Ada");
    CHECK_THROWS(reader->model("n/Away", nullptr));
    // A repository of builds that was asked for shows its own, not those most people get.
    CHECK(reader->model("u/Ada-GGUF", nullptr)->build->id == "u/Ada-GGUF" && reader->model("u/Ada-Other-GGUF", nullptr)->id == "n/Ada" && reader->model("u/Ada-Other-GGUF", nullptr)->build->id == "u/Ada-Other-GGUF");
    // Its files got no answer: that is said, and what other repositories have isn't shown for them.
    silence(part("/Ada-Other-GGUF?blobs"));
    const auto unanswered = reader_at("asked")->model("u/Ada-Other-GGUF", nullptr);
    CHECK(unanswered && unanswered->id == "n/Ada" && unanswered->unread && unanswered->missed && !unanswered->build);
    silence(nullptr);
    CHECK(reader_at("asked-again")->model("u/Ada-Other-GGUF", nullptr)->build->id == "u/Ada-Other-GGUF");
    // That it has none is an answer: the model's own builds stay.
    {
        std::lock_guard<std::mutex> guard(hub.lock);
        hub.gone = part("/Ada-Other-GGUF?blobs");
    }
    const auto none = reader_at("asked-gone")->model("u/Ada-Other-GGUF", nullptr);
    CHECK(none && !none->unread && !none->missed && none->build->id == "u/Ada-GGUF");
    CHECK_THROWS(reader_at("asked-gone")->build("u/Ada-Other-GGUF", nullptr));
    // A list of what was made from a model that didn't come isn't an empty one.
    silence(part("filter=base_model:finetune"));
    CHECK_THROWS(reader->made_from("n/Ada", "finetune", nullptr));
    silence(nullptr);
    CHECK(!reader->made_from("n/Ada", "finetune", nullptr).empty());
    // A search with something missing isn't kept for an hour.
    silence(part("/Ada-GGUF?blobs"));
    const auto found = reader_at("partly")->search(discover::parse("a"), nullptr, nullptr);
    CHECK(std::any_of(found.begin(), found.end(), [](const discover::Model& model) { return model.unread; }) && !fs::exists(box.home / "partly" / discover::kSearchFile));

    // Importance files are no builds; a build that was made with one is.
    const auto listed = [](const char* name) { return json{{"rfilename", name}, {"size", 5000000}, {"lfs", {{"sha256", std::string(64, 'a')}, {"size", 5000000}}}}; };
    const auto builds = hub_builds(json::array({listed("Nova-Q4_K_M.gguf"), listed("imatrix_unsloth.gguf"), listed("Nova.imatrix.gguf"), listed("Nova-imatrix-Q5_K_M.gguf"), listed("Nova-f16.imatrix.gguf"), listed("imatrix-Q4_K_M.gguf")}));
    CHECK(builds.size() == 2);

    // An OWNER/NAME typed by hand may be the start of one: it is looked for like any other words, and "none" is only said of that answer.
    silence([](const std::string&) { return false; });
    const auto begun = reader_at("begun");
    const auto start = begun->search(discover::parse("n/ad"), nullptr, nullptr);
    CHECK(std::any_of(start.begin(), start.end(), [](const discover::Model& model) { return model.id == "n/Ada"; }));
    CHECK(begun->search(discover::parse("n/quasar"), nullptr, nullptr).empty());
    CHECK(begun->search(discover::parse("n/Ada"), nullptr, nullptr).size() == 1);

    // "Your choice" is only said of a build that was chosen.
    discover::Fit sized;
    sized.place = discover::Place::Graphics;
    same(discover::label_of(sized, true), "Best fit for this computer", "the best fit");
    same(discover::label_of(sized, false), "Your choice", "a build that was chosen");
    sized.place = discover::Place::Split;
    same(discover::label_of(sized, true), "Suggested for this computer", "the best that is slower");
    sized.place = discover::Place::TooBig;
    same(discover::label_of(sized, true), "Too big for this computer", "none that fits");
    sized.place = discover::Place::NeedsAccess;
    same(discover::label_of(sized, true), "", "nothing can be said yet");
}

/// Serves files by name from two builds of one model, whole or a part of them.
struct PartServer {
    std::map<std::string, std::string> files;
    std::mutex lock;
    std::vector<std::pair<std::string, size_t>> served;
    std::string never;
    size_t bytes(const std::string& name) {
        std::lock_guard<std::mutex> guard(lock);
        size_t all = 0;
        for (const auto& [file, sent] : served) all += file == name ? sent : 0;
        return all;
    }
    size_t count() {
        std::lock_guard<std::mutex> guard(lock);
        return served.size();
    }
    RangeRequest request() {
        return [this](const std::string& url, const std::vector<std::string>& headers, const std::function<bool(const char*, size_t)>& take, const CancelToken& cancel, double) -> RangeReply {
            const std::string name = url.substr(url.rfind('/') + 1), range = headers.at(0).substr(std::string("Range: bytes=").size());
            while (name == never) {
                check_cancel(cancel);
                std::this_thread::sleep_for(std::chrono::milliseconds(5));
            }
            const std::string& all = files.at(name);
            const size_t from = std::stoull(range), to = std::min<size_t>(all.size(), std::stoull(range.substr(range.find('-') + 1)) + 1);
            {
                std::lock_guard<std::mutex> guard(lock);
                served.push_back({name, to - from});
            }
            take(all.data() + from, to - from);
            return {206, ""};
        };
    }
};

void test_exact_fits_before_a_download() {
    Sandbox box;
    // Two builds of one model: the second keeps its middle block in 32 bits, and its name is longer. The third has other names.
    constexpr double kNarrow = 256 * 4096 / 32 * 34, kWide = 256 * 4096 * 4, kMiB = 1048576.0;
    const auto file = [&](const std::string& name, bool sharp, bool other = false) {
        GgufHeader all;
        all.text("general.architecture", "llama").text("general.name", name).u32("llama.context_length", 262144).u32("llama.block_count", 3).u32("llama.embedding_length", 256).u32("llama.attention.head_count", 4);
        const auto add = [&](const std::string& tensor, bool wide) { all.tensor(tensor, static_cast<uint64_t>(wide ? kWide : kNarrow), wide ? 0 : 8, 256 * 4096); };
        add(other ? "first.weight" : "token_embd.weight", false);
        for (int block = 0; block < 3; block++) add("blk." + std::to_string(block) + ".ffn_up.weight", sharp && block == 1);
        add("output.weight", false);
        all.tensor("output_norm.weight", 1024, 0, 256);
        std::string bytes = all.header();
        bytes.resize(all.start() + all.data, '\0');
        return bytes;
    };
    const std::string small = file("Nova", false), sharp = file("Nova, a build with a longer name", true), odd = file("Nova", true, true);
    gguf::FirstBytes source(small, static_cast<int64_t>(small.size()));
    const gguf::Header first = gguf::read(source);
    if (!first.place || !first.tensors) throw Error("Nothing to check.");
    const gguf::Place place = *first.place;
    CHECK(place.first == "token_embd.weight" && place.end > place.start && first.tensors->chip() == kNarrow * 4 + 1024);
    // The list of another build is found by its first name, also in a part of the file.
    const auto found = gguf::list_in(sharp, 0, place, static_cast<int64_t>(sharp.size()));
    CHECK(found && found->chip() == kNarrow * 3 + kWide + 1024 && found->host == kNarrow);
    const int64_t cut = place.start - 20;
    const auto parted = gguf::list_in(sharp.substr(static_cast<size_t>(cut), static_cast<size_t>(place.end + 200 - cut)), cut, place, static_cast<int64_t>(sharp.size()));
    CHECK(parted && parted->chip() == found->chip());
    // One that doesn't end with the file, has other names or is cut off isn't taken.
    CHECK(!gguf::list_in(sharp, 0, place, static_cast<int64_t>(sharp.size()) + 4096) && !gguf::list_in(odd, 0, place, static_cast<int64_t>(odd.size())) &&
          !gguf::list_in(sharp.substr(0, static_cast<size_t>(place.end - 100)), 0, place, static_cast<int64_t>(sharp.size())));

    PartServer server;
    server.files = {{"Nova-Q4_K_M.gguf", small}, {"Nova-Q8_0.gguf", sharp}, {"Nova-Q6_K.gguf", odd}};
    const HubBuild q4{"Nova-Q4_K_M.gguf", static_cast<int64_t>(small.size()), std::string(64, 'a')}, q8{"Nova-Q8_0.gguf", static_cast<int64_t>(sharp.size()), std::string(64, 'b')},
        q6{"Nova-Q6_K.gguf", static_cast<int64_t>(odd.size()), std::string(64, 'c')};
    discover::Model model;
    model.id = "n/Nova";
    model.architecture = "llama";
    model.parameters = 5'000'000;
    model.context = 262144;
    model.build = HubRepository{};
    model.build->id = "u/Nova-GGUF";
    model.build->revision = std::string(40, '0');
    model.build->builds = {q4, q8, q6};

    // Stand-ins: as long as the file, empty but for the header, and gone afterwards. A disk that can't do that has none.
    const fs::path home = box.home / "headers";
    fs::path folder;
    if (const auto copies = FitCheck::open(home)) {
        const hub::Header header = hub::read(*model.build, q4, nullptr, {}, server.request(), copies.get());
        folder = fs::path(copies->model()).parent_path();
        const std::string stand = read_file(copies->model());
        CHECK(header.copied && stand.size() == small.size() && stand.substr(0, static_cast<size_t>(place.end)) == small.substr(0, static_cast<size_t>(place.end)));
        CHECK(copies->add("Big.gguf", "GGUF", int64_t{80} << 30) && fs::file_size(folder / "Big.gguf") == uintmax_t{80} << 30);
    }
    CHECK(folder.empty() || !fs::exists(folder));
    // What a stopped Mason left goes, what another one uses stays.
    const fs::path left = box.home / "elsewhere" / FitCheck::kFolder;
    fs::create_directories(left / "new");
    fs::create_directories(left / "old");
    fs::last_write_time(left / "old", fs::file_time_type::clock::now() - std::chrono::hours(2));
    FitCheck::open(left.parent_path());
    CHECK(!fs::exists(left / "old") && fs::exists(left / "new"));

    // The reader: the header once, then each build's own list.
    const auto weight = [](discover::Reader& reader, const discover::Model& of, const HubBuild& build) {
        const auto known = reader.known(of, build);
        return known && known->tensors ? known->tensors->chip() : 0;
    };
    const auto only = [](const HubBuild& build) { return [build](const discover::Model&) { return std::vector<HubBuild>{build}; }; };
    const auto near = [](double a, double b) { return std::abs(a - b) < 1; };
    discover::Reader reader(home, nullptr, server.request());
    CHECK(!reader.known(model, q8) && !reader.checking(model));
    server.served.clear();
    std::atomic<int> told = 0;
    discover::Model tuned = model, elsewhere = model;
    tuned.id = "n/Nova-Tuned";
    elsewhere.id = "n/Other-Tune";
    reader.learn({model, tuned}, 9, [&] { told++; }, nullptr, only(q8));
    CHECK(near(weight(reader, model, q4), kNarrow * 4 + 1024) && near(weight(reader, model, q8), kNarrow * 3 + kWide + 1024) && reader.known(elsewhere, q8));
    CHECK(server.bytes("Nova-Q8_0.gguf") > 0 && server.bytes("Nova-Q8_0.gguf") < 64 * 1024 && told > 0 && !reader.checking(model));
    // The next start still knows, and a build without the same names follows its size and isn't read again.
    size_t before = server.count();
    discover::Reader next(home, nullptr, server.request());
    next.learn({model}, 9, nullptr, nullptr, only(q8));
    CHECK(server.count() == before && near(weight(next, model, q8), kNarrow * 3 + kWide + 1024));
    reader.learn({model}, 9, nullptr, nullptr, only(q6));
    before = server.count();
    reader.learn({model}, 9, nullptr, nullptr, only(q6));
    CHECK(server.count() == before && std::abs(weight(reader, model, q6) - (kNarrow * 4 + 1024) * (static_cast<double>(odd.size()) - kNarrow) / (static_cast<double>(small.size()) - kNarrow)) < 4096);

    // Waiting ends while the second header is still on its way: the first one stays known.
    discover::Model slow = model;
    slow.id = "n/Slow";
    slow.parameters = 6'000'000;
    slow.build->id = "u/Slow-GGUF";
    slow.build->builds = {q6};
    server.never = "Nova-Q6_K.gguf";
    const fs::path cancelled = box.home / "cancelled";
    {
        discover::Reader stopping(cancelled, nullptr, server.request());
        const CancelToken stop = std::make_shared<std::atomic_bool>(false);
        std::atomic<bool> checked = false;
        bool ended = false;
        try {
            stopping.learn({model, slow}, 9, [&] {
                if (stopping.checking(slow)) checked = true;
                if (stopping.known(model, q4)) *stop = true;
            }, stop);
        } catch (const Cancelled&) {
            ended = true;
        }
        CHECK(ended && checked && !stopping.checking(slow));
    }
    discover::Reader after(cancelled, nullptr, server.request());
    CHECK(after.known(model, q4) && !after.known(slow, q6));
    server.never.clear();
    // On a slow line no further header is begun after a while.
    before = server.count();
    after.learn({slow}, 9, nullptr, nullptr, nullptr, std::chrono::milliseconds(0));
    CHECK(server.count() == before && !after.known(slow, q6));

    // The engine's own figures, for the build it was asked about and moved by the weights of another.
    const fs::path exact = box.home / "exact";
    fs::create_directories(exact);
    fs::copy_file(home / discover::kShapesFile, exact / discover::kShapesFile);
    const std::string name = needs::hub_key("llama|5000000|262144", static_cast<double>(small.size()), "CUDA0");
    write_file_atomic(exact / needs::kFile, json{{name, {{"at", std::time(nullptr)}, {"figures", {{needs::Table::name("f16", false, -1, 16384), {5.0, 100.0, 50.0, 7.0}}, {needs::Table::name("f16", false, -1, 262144), {5.0, 1600.0, 80.0, 7.0}}}}}}}.dump());
    discover::Reader asked(exact, nullptr, server.request());
    CHECK(asked.known(model, q4) && !asked.known(model, q4)->exact);
    asked.use(discover::FitEngine{"/engine/llama-server", "CUDA0", false});
    const auto own = asked.known(model, q4), moved = asked.known(model, q8);
    if (!own->exact || !moved->exact) throw Error("Nothing to check.");
    const auto at = own->exact->at("f16", false, -1, 16384), other = moved->exact->at("f16", false, -1, 16384);
    CHECK(at && at->model == 5 && at->context == 100 && other && other->context == 100 && other->compute == 50 && std::abs(other->model - (5 + (kWide - kNarrow) / kMiB)) < 0.001 && other->host == 7);
    // Which engine is asked, and where the model would run with it.
    const auto engine = discover::FitEngine::of("/e/llama-server", pages_reading(0));
    MemoryReading plain = pages_reading(0).processor(), unasked = pages_reading(0);
    unasked.engine = MemoryReading::Engine::Unasked;
    CHECK(engine && engine->devices == "CUDA0" && !engine->cpu && discover::FitEngine::of("/e/llama-server", plain)->cpu && !discover::FitEngine::of("/e/llama-server", unasked) && !discover::FitEngine::of("", plain));
}

}  // namespace
