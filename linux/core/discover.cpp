#include "discover.hpp"

#include <charconv>
#include <cmath>
#include <cstring>
#include <limits>
#include <mutex>
#include <regex>
#include <tuple>
#include <unordered_set>

#include "engine_devices.hpp"
#include "hub_header.hpp"

namespace mason::discover {

namespace {

std::string repo(const std::string& id) { return id.substr(id.find('/') == std::string::npos ? 0 : id.find('/') + 1); }
std::string owner(const std::string& id) { return id.substr(0, id.find('/')); }
std::string upper(std::string text) {
    std::transform(text.begin(), text.end(), text.begin(), [](unsigned char c) { return static_cast<char>(std::toupper(c)); });
    return text;
}
bool alnum(char c) { return std::isalnum(static_cast<unsigned char>(c)); }
bool digit(char c) { return c >= '0' && c <= '9'; }

/// Splits at any of these characters, without empty parts.
std::vector<std::string> parts_of(const std::string& text, const char* separators) {
    std::vector<std::string> parts;
    for (size_t at = 0; (at = text.find_first_not_of(separators, at)) != std::string::npos;) {
        const size_t end = text.find_first_of(separators, at);
        parts.push_back(text.substr(at, end - at));
        at = end;
    }
    return parts;
}
/// A number with this many decimals and a point, whatever the system's language.
std::string fixed(double value, int decimals) {
    char out[400];
    const auto end = std::to_chars(out, out + sizeof out, value, std::chars_format::fixed, decimals).ptr;
    return {out, end};
}
/// One decimal, left out when it is nothing: "12.5", "20".
std::string short_number(double value) {
    const std::string text = fixed(value, 1);
    return ends_with(text, ".0") ? text.substr(0, text.size() - 2) : text;
}
double number_of(const std::string& text) {
    double value = 0;
    std::from_chars(text.data(), text.data() + text.size(), value);
    return value;
}
bool named(const std::string& id, const std::vector<std::string>& words) {
    return !words.empty() && std::all_of(words.begin(), words.end(), [&](const std::string& word) { return contains_ci(repo(id), word); });
}
/// The words name it or whoever made it.
bool names_it(const std::string& id, const std::vector<std::string>& words) {
    return !words.empty() && std::all_of(words.begin(), words.end(), [&](const std::string& word) { return contains_ci(id, word); });
}
bool full_precision(const HubBuild& build) {
    static const std::regex full("(^|[^A-Z0-9])(BF16|F16|F32)(?![A-Z0-9])");
    return std::regex_search(upper(build.file), full);
}
bool coarse(const HubBuild& build) {
    static const std::regex bits("(^|[^A-Z0-9])[IT]?Q([1-8])(?![0-9])");
    std::smatch found;
    const std::string name = upper(build.file);
    return std::regex_search(name, found, bits) && found[2].str()[0] < '4';
}
std::string lower_first(std::string text) {
    if (!text.empty()) text[0] = static_cast<char>(std::tolower(static_cast<unsigned char>(text[0])));
    return text;
}
std::string upper_first(std::string text) {
    if (!text.empty()) text[0] = static_cast<char>(std::toupper(static_cast<unsigned char>(text[0])));
    return text;
}
double coding_score(const Model& model, const std::string& key) {
    const Score* own = score(model, key);
    return own ? own->value : -1;
}
std::vector<Hit> first_of(std::vector<Hit> hits, size_t most) {
    if (hits.size() > most) hits.resize(most);
    return hits;
}
template <typename Keep>
std::vector<Hit> kept(const std::vector<Hit>& hits, Keep keep) {
    std::vector<Hit> out;
    std::copy_if(hits.begin(), hits.end(), std::back_inserter(out), keep);
    return out;
}
std::vector<Hit> by_trending(std::vector<Hit> hits) {
    std::stable_sort(hits.begin(), hits.end(), [](const Hit& a, const Hit& b) { return a.model.trending > b.model.trending; });
    return hits;
}

}  // namespace

std::string Model::maker() const { return id.find('/') == std::string::npos ? "" : owner(id); }
std::string Model::build_maker() const { return build && build->id.find('/') != std::string::npos ? owner(build->id) : ""; }

const char* order_name(Order order) {
    switch (order) {
        case Order::Trending: return "Trending";
        case Order::Newest: return "Newest";
        case Order::MostDownloaded: return "Most downloaded";
        case Order::Smallest: return "Smallest";
        case Order::BestMatch: break;
    }
    return "Best match";
}

// ---- names ----------------------------------------------------------------------------------------------------------

std::string title(const std::string& id) {
    static const std::regex left_out(R"(^(gguf|it|instruct|hf|bf16|fp?16|fp?32|fp8|a\d+(\.\d+)?b)$)", std::regex::icase);
    std::vector<std::string> kept;
    for (const std::string& word : parts_of(repo(id), "-_ ")) {
        if (kept.empty() || !std::regex_match(word, left_out)) kept.push_back(word);
    }
    return join(kept, " ");
}

std::map<std::string, std::string> titles(const std::vector<std::string>& ids) {
    std::map<std::string, std::set<std::string>> same;
    for (const std::string& id : ids) same[to_lower(title(id))].insert(to_lower(id));
    std::map<std::string, std::string> names;
    for (const std::string& id : ids) names[id] = same[to_lower(title(id))].size() > 1 ? replace_all(replace_all(repo(id), "-", " "), "_", " ") : title(id);
    return names;
}

std::string weight(int64_t parameters) {
    if (parameters <= 0) return "";
    const double n = static_cast<double>(parameters);
    if (n >= 1e10) return fixed(n / 1e9, 0) + "B";
    if (n >= 1e9) return short_number(n / 1e9) + "B";
    return fixed(n / 1e6, 0) + "M";
}

std::string count(int64_t n) {
    const double value = static_cast<double>(n);
    return n >= 1'000'000 ? fixed(value / 1e6, 1) + "M" : n >= 1000 ? fixed(value / 1e3, 0) + "K" : std::to_string(n);
}

std::string whole(int64_t n) {
    std::string text = std::to_string(n);
    for (int at = static_cast<int>(text.size()) - 3; at > (n < 0 ? 1 : 0); at -= 3) text.insert(static_cast<size_t>(at), ",");
    return text;
}

std::string age(const std::optional<std::time_t>& created, std::time_t now) {
    if (!created) return "";
    if (now - *created < 7 * 86400) return "this week";
    std::tm then{}, today{};
    gmtime_r(&*created, &then);
    gmtime_r(&now, &today);
    const int months = (today.tm_year - then.tm_year) * 12 + today.tm_mon - then.tm_mon;
    if (months <= 1) return months <= 0 ? "this month" : "last month";
    static const char* const kMonths[] = {"January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"};
    return std::string(kMonths[then.tm_mon]) + " " + std::to_string(then.tm_year + 1900);
}

bool is_new(const Model& model, std::time_t now) { return model.created && now - *model.created <= static_cast<std::time_t>(kNewDays) * 86400; }

std::string licence(const std::string& license) {
    if (license.empty() || starts_with(license, "Not declared")) return "Not stated";
    if (to_lower(license) == "other") return "Its own terms";
    std::vector<std::string> words;
    for (const std::string& word : parts_of(license, "-_")) words.push_back(word.size() <= 3 && std::none_of(word.begin(), word.end(), digit) ? upper(word) : upper_first(word));
    return join(words, " ");
}

std::optional<std::time_t> parse_time(const std::string& iso) {
    std::tm at{};
    if (std::sscanf(iso.c_str(), "%4d-%2d-%2dT%2d:%2d:%2d", &at.tm_year, &at.tm_mon, &at.tm_mday, &at.tm_hour, &at.tm_min, &at.tm_sec) != 6) return std::nullopt;
    at.tm_year -= 1900;
    at.tm_mon -= 1;
    if (at.tm_year < 0 || at.tm_mon < 0 || at.tm_mon > 11 || at.tm_mday < 1 || at.tm_mday > 31) return std::nullopt;
    return timegm(&at);
}

// ---- grouping -------------------------------------------------------------------------------------------------------

std::string root(std::string id, std::optional<Parent> made, const std::function<std::optional<Parent>(const std::string&)>& parent, const std::vector<std::string>& words) {
    std::set<std::string> seen{to_lower(id)};
    for (int step = 0; step < 6; step++) {
        if (!made || made->models.size() != 1) return id;
        const std::string up = made->models.front();
        const bool own_tune = made->relation == "finetune" && to_lower(owner(up)) == to_lower(owner(id));
        // The same model saved again in another precision by its maker is no model of its own.
        if ((own_tune && !plain_copy(id, up)) || (named(id, words) && !named(up, words)) || (names_it(id, words) && !names_it(up, words) && !plain_copy(id, up)) || !seen.insert(to_lower(up)).second) return id;
        made = parent(up);
        id = up;
    }
    return id;
}

bool chats(const std::string& task) {
    for (const char* known : {"", "text-generation", "image-text-to-text", "any-to-any", "audio-text-to-text", "video-text-to-text"}) {
        if (task == known) return true;
    }
    return false;
}

bool helper(const std::string& id, const std::vector<std::string>& tags) {
    static const std::regex speeds(R"(^(draft|drafter|speculator|eagle\d?|dflash\d?)$)", std::regex::icase);
    const std::vector<std::string> words = parts_of(repo(id), "-_.");
    return std::any_of(tags.begin(), tags.end(), [](const std::string& tag) { return to_lower(tag) == "draft-model"; }) ||
           std::any_of(words.begin(), words.end(), [](const std::string& word) { return std::regex_match(word, speeds); });
}

// ---- builds ---------------------------------------------------------------------------------------------------------

bool plain_copy(const std::string& build, const std::string& model) {
    static const std::regex format(R"(^([a-z0-9]|xs|xl|xxl|nl|ud|gguf|i1|imatrix|imat|(iq|q|tq)\d+|bf16|f16|f32|fp8|qat|unquantized|\d+bit)$)");
    const std::string name = to_lower(repo(build)), base = to_lower(repo(model)), by = to_lower(owner(build));
    const size_t at = name.find(base);
    if (at == std::string::npos) return false;
    const std::vector<std::string> rest = parts_of(name.substr(0, at) + " " + name.substr(at + base.size()), "-_. ");
    return std::all_of(rest.begin(), rest.end(), [&](const std::string& word) { return word == by || std::regex_match(word, format); });
}

std::string build_of(const std::string& model, const std::vector<std::pair<std::string, bool>>& made) {
    for (const auto& [id, gated] : made) {
        if (!gated && plain_copy(id, model)) return id;
    }
    for (const auto& [id, gated] : made) {
        if (!gated) return id;
    }
    return made.empty() ? "" : made.front().first;
}

std::string quant(const std::string& name) {
    static const std::regex shaped(R"((^|[^A-Z0-9])(IQ\d_[A-Z]+|Q\d_K_(?:XXL|XL|[SML])|Q\d_K|Q\d_\d|Q\d_[A-Z]+)(?![A-Z0-9]))");
    std::smatch found;
    const std::string text = upper(name);
    return std::regex_search(text, found, shaped) ? found[2].str() : "";
}

std::vector<HubBuild> runnable(const std::optional<HubRepository>& repository) {
    std::vector<HubBuild> builds;
    if (!repository) return builds;
    for (const HubBuild& build : repository->builds) {
        // A lone part of a split model is not a model; the parts together are.
        if (build.bytes <= 0 || build.is_projector() || models_view::draft_head(build) || (build.parts.empty() && models_view::split_part(build))) continue;
        const std::string role = hub::stand_in(*repository, build).role();
        if (role == "coding" || role == "vision") builds.push_back(build);
    }
    std::stable_sort(builds.begin(), builds.end(), [](const HubBuild& a, const HubBuild& b) { return a.bytes < b.bytes; });
    return builds;
}

double bytes_of(const HubRepository& repository, const HubBuild& build) {
    // A file from elsewhere is counted as it is.
    const bool own = std::any_of(repository.builds.begin(), repository.builds.end(), [&](const HubBuild& one) { return one.file == build.file; });
    const std::optional<HubBuild> reader = own ? repository.projector() : std::nullopt;
    return static_cast<double>(build.bytes) + (reader ? static_cast<double>(reader->bytes) : 0);
}

std::optional<HubRepository> whole_model(std::optional<HubRepository> repository, int64_t parameters) {
    if (!repository || parameters <= 0) return repository;
    const auto beside = [&](const HubBuild& build) { return !build.is_projector() && static_cast<double>(build.bytes) * 8 < static_cast<double>(parameters) * 0.7; };
    if (std::any_of(repository->builds.begin(), repository->builds.end(), [&](const HubBuild& build) { return !build.is_projector() && !beside(build); })) std::erase_if(repository->builds, beside);
    return repository;
}

std::string build_name(const HubBuild& build) {
    if (const std::string own = quant(build.file); !own.empty()) return own;
    static const std::regex full(R"((^|[^A-Z0-9])(BF16|F16|F32)(?![A-Z0-9]))", std::regex::icase);
    if (std::smatch found; std::regex_search(build.file, found, full)) {
        std::string name = found[2].str();
        for (char& c : name) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
        return name;
    }
    static const std::regex ending(R"((-\d+-of-\d+)?\.gguf$)", std::regex::icase);
    const std::string file = std::regex_replace(fs::path(build.file).filename().string(), ending, "");
    return file.substr(file.rfind('-') == std::string::npos ? 0 : file.rfind('-') + 1);
}

std::string weight_beside(const Model& model) {
    const std::string own = weight(model.parameters);
    const std::vector<std::string> words = parts_of(to_lower(title(model.id)), " ");
    return std::find(words.begin(), words.end(), to_lower(own)) == words.end() ? own : "";
}

std::vector<std::pair<std::string, HubBuild>> ladder(std::vector<HubBuild> builds, const HubBuild& best, bool fits) {
    std::stable_sort(builds.begin(), builds.end(), [](const HubBuild& a, const HubBuild& b) { return a.bytes < b.bytes; });
    const std::string label = fits ? "Best fit" : "Closest fit";
    const auto at = std::find_if(builds.begin(), builds.end(), [&](const HubBuild& build) { return build.file == best.file; });
    std::vector<std::pair<std::string, HubBuild>> steps;
    std::vector<HubBuild> above;
    if (at != builds.end()) std::copy_if(at + 1, builds.end(), std::back_inserter(above), [&](const HubBuild& build) { return build.bytes > best.bytes && !full_precision(build); });
    const std::ptrdiff_t below = at == builds.end() ? 0 : at - builds.begin();
    if (below > 0) steps.push_back({"Smallest", builds.front()});
    if (below > 1) steps.push_back({"Smaller", *(at - 1)});
    steps.push_back({label, best});
    if (above.size() > 1) steps.push_back({"Sharper", above.front()});
    if (!above.empty()) steps.push_back({"Sharpest", above.back()});
    return steps;
}

models_view::Found found_of(const Model& model, const HubBuild& build) {
    models_view::Found found;
    found.name = title(model.id);
    found.id = model.build->id;
    found.repository = *model.build;
    found.build = build;
    found.companion = model.build->projector();
    found.bytes = bytes_of(*model.build, build);
    return found;
}

// ---- what fits ------------------------------------------------------------------------------------------------------

models_view::Fact Fit::line() const {
    if (!here.empty()) return {here + (here == "In use" && room > 0 ? ", " + context_label(room) + " context" : ""), Tone::Good};
    switch (place) {
        case Place::Graphics: return {context_label(room) + " context", Tone::Good};
        case Place::Split: return {"Slower: part in system memory", Tone::Tight};
        case Place::TooBig: return {"Too big, needs " + fixed(need_gib, 0) + " GB", Tone::Over};
        case Place::NeedsAccess: return {"Needs access", Tone::Tight};
        case Place::NeedsEngine: return {"Needs a newer llama.cpp", Tone::Tight};
        case Place::Unread: return {"Checked when it loads", Tone::Muted};
        case Place::NoBuild: break;
    }
    return {"No build to run yet", Tone::Muted};
}

Pc pc_of(const model_card::Room& room) {
    Pc pc{room, 0, {}};
    // A model that fits on none of two cards alone runs on both.
    model_card::Room all = room;
    if (all.memory.gpu && !all.memory.shared) all.memory = devices::together(all.memory).value_or(all.memory);
    pc.free = all.free_for("");
    pc.usable = std::max(0.0, pc.free.free_bytes - std::max(0.5 * kGiB, pc.free.total_bytes * 0.06));
    return pc;
}

int long_session() { return static_cast<int>(std::min<int64_t>(std::numeric_limits<int>::max(), 8LL * sizes::coding_floor())); }

namespace {
/// The rules of the card for one build, else the estimate from its size.
Fit judge(const Model& model, const HubBuild& build, const Pc& pc, const Known& known) {
    Fit fit;
    fit.build = build;
    fit.bytes = bytes_of(*model.build, build);
    if (!pc.free.usable()) {
        fit.place = Place::Unread;
        return fit;
    }
    const LocalModel file = hub::stand_in(*model.build, build);
    if (const std::optional<MemoryProfile> profile = known ? known(model, build) : std::nullopt) {
        // The very rules of the card, so opening the model never says something else.
        const MemoryReading memory = model_card::room_for(pc.room, file, *profile, "", nullptr, false).free_for(file.path);
        MemoryProfile seen = configured(*profile, {});
        seen.on_processor = !memory.gpu;
        const sizes::BestFit best = sizes::best_fit(seen, memory, nullptr);
        fit.processor = !memory.gpu;
        fit.need_gib = sizes::need_gib(seen, memory, best.context);
        fit.place = best.too_big ? Place::TooBig : best.partly || (best.processor && memory.gpu) ? Place::Split : Place::Graphics;
        if (fit.wholly()) fit.room = best.context, fit.tight = !best.whole;
        else if (profile->tensors && memory.gpu && !memory.shared) fit.need_gib += profile->tensors->host / kGiB;
        return fit;
    }
    fit.processor = !pc.free.gpu;
    fit.room = models_view::catalog_room(fit.bytes, pc.usable, model.context);
    const double need = models_view::catalog_need(fit.bytes, fit.room > 0 ? fit.room : ladder_steps(model.context).front());
    fit.need_gib = need / kGiB;
    const MemoryReading& free = pc.free;
    const double system = free.shared ? 0 : std::min(free.system_total_bytes * 0.6, free.system_free_bytes);
    const bool split = free.gpu && need <= (free.shared ? free.system_free_bytes + free.aside_free_bytes : pc.usable + system);
    fit.place = fit.room > 0 ? Place::Graphics : split ? Place::Split : Place::TooBig;
    return fit;
}

/// The build shown first. Four bits or more beat fewer as long as they leave enough for coding wholly on the graphics;
/// then room to spare beats just fitting; then the most context up to a long session; then the sharpest. Full precision
/// is only taken when there is nothing else.
std::optional<HubBuild> best_build(const std::vector<HubBuild>& builds, const std::function<Fit(const HubBuild&)>& judged) {
    std::optional<HubBuild> best;
    std::tuple<bool, bool, int, bool, int64_t> rank;
    for (const HubBuild& build : builds) {
        if (models_view::too_coarse(build)) continue;
        const Fit fit = judged(build);
        if (!fit.wholly()) continue;
        const auto own = std::tuple(!coarse(build) && fit.enough(), !fit.tight, std::min(long_session(), fit.room), !full_precision(build), build.bytes);
        if (!best || own > rank) best = build, rank = own;
    }
    return best;
}
}  // namespace

Fit fit(const Model& model, const Pc& pc, const std::string& quant_asked, const Loads& loads, const std::string& here, const Known& known, const std::optional<double>& under_gb) {
    std::vector<HubBuild> builds = runnable(model.build);
    if (builds.empty()) {
        Fit none;
        none.here = here;
        return none;
    }
    // A size that was asked for picks among the builds under it; with none, the model comes close and says so.
    if (under_gb) {
        std::vector<HubBuild> under;
        std::copy_if(builds.begin(), builds.end(), std::back_inserter(under), [&](const HubBuild& build) { return bytes_of(*model.build, build) / kGiB <= *under_gb && !models_view::too_coarse(build); });
        if (!under.empty()) builds = under;
    }
    std::optional<HubBuild> build;
    if (!quant_asked.empty()) {
        const auto asked = std::find_if(builds.begin(), builds.end(), [&](const HubBuild& item) { return quant(item.file) == upper(quant_asked); });
        if (asked != builds.end()) build = *asked;
    }
    if (!build) build = best_build(builds, [&](const HubBuild& item) { return judge(model, item, pc, known); });
    if (!build) {
        const auto fine = std::find_if(builds.begin(), builds.end(), [](const HubBuild& item) { return !models_view::too_coarse(item); });
        build = fine == builds.end() ? builds.front() : *fine;
    }
    return fit_of(model, *build, pc, loads, here, known);
}

Fit fit_of(const Model& model, const HubBuild& build, const Pc& pc, const Loads& loads, const std::string& here, const Known& known) {
    Fit fit = judge(model, build, pc, known);
    if (here.empty() && model.build->gated) fit.place = Place::NeedsAccess;
    else if (here.empty() && loads && !model.architecture.empty() && loads(model.architecture) == false) fit.place = Place::NeedsEngine;
    fit.here = here;
    return fit;
}

std::optional<model_card::Card> card_of(const Model& model, const Fit& fit, const Pc& pc, const std::optional<MemoryProfile>& known, const std::string& runtime) {
    if (!known || !fit.build || !model.build || !pc.free.usable()) return std::nullopt;
    const LocalModel file = hub::stand_in(*model.build, *fit.build);
    const model_card::Room room = model_card::room_for(pc.room, file, *known, runtime, nullptr, false);
    const auto at = [&](const model_card::Settings& settings) { return model_card::under(file, *known, settings, runtime, room.memory); };
    const auto under = [&](const CachePlan& plan) { return at({0, false, plan}); };
    const MemoryReading free = room.free_for(file.path);
    const int tokens = fit.room > 0 ? fit.room : sizes::best_fit(under({}), free, nullptr).context;
    const model_card::Settings settings = model_card::placed(tokens, sizes::Answer::SystemMemory, under, free, nullptr, true);
    return model_card::card(title(model.id), file.path, settings, at, std::nullopt, false, room);
}

bool is_file(const Model& model, const LocalModel& file) {
    const auto flat = [](std::string text) {
        text = to_lower(text);
        if (ends_with(text, "-gguf")) text.resize(text.size() - 5);
        return replace_all(text, "_", "-");
    };
    if (flat(model_card::display_name(file)) == flat(repo(model.id))) return true;
    if (!model.build) return false;
    const std::string name = to_lower(fs::path(file.path).filename().string());
    return std::any_of(model.build->builds.begin(), model.build->builds.end(), [&](const HubBuild& build) { return build.bytes == file.bytes && to_lower(fs::path(build.files().front().file).filename().string()) == name; });
}

std::optional<HubBuild> mine(const Model& model, const LocalModel& file, const std::string& quant, const std::optional<double>& under_gb) {
    if (!model.build) return std::nullopt;
    const std::string name = fs::path(file.path).filename().string();
    HubBuild own{name, file.bytes, ""};
    for (const HubBuild& build : model.build->builds) {
        if (build.bytes == file.bytes && to_lower(fs::path(build.files().front().file).filename().string()) == to_lower(name)) own = build;
    }
    if (!quant.empty() && to_lower(discover::quant(own.file)) != to_lower(quant)) return std::nullopt;
    if (under_gb && bytes_of(*model.build, own) / kGiB > *under_gb) return std::nullopt;
    return own;
}

std::vector<std::string> can_do(const Model& model) {
    std::vector<std::string> can;
    if (model.tools == true) can.push_back("Calls tools");
    if (model.thinks == true) can.push_back("Thinks");
    if (model.images == true) can.push_back("Reads images");
    if (model.audio == true) can.push_back("Hears audio");
    return can;
}

std::string sentence(const std::vector<std::string>& parts) {
    std::string text;
    for (size_t i = 0; i < parts.size(); i++) text += (i == 0 ? "" : i + 1 == parts.size() ? " and " : ", ") + (i == 0 ? parts[i] : lower_first(parts[i]));
    return text;
}

// ---- scores ---------------------------------------------------------------------------------------------------------

const Score* score(const Model& model, const std::string& key) {
    static const std::regex with_tools(R"(\b(with|using)\b[^.;,]*\btools?\b)", std::regex::icase);
    if (key.empty()) return nullptr;
    const Score* best = nullptr;
    std::tuple<bool, bool, double> rank;
    for (const Score& one : model.scores) {
        if (one.key() != key) continue;
        const auto own = std::tuple(!one.verified, std::regex_search(one.notes, with_tools), one.value);
        if (!best || own < rank) best = &one, rank = own;
    }
    return best;
}

std::string coding_key(const std::vector<Model>& models, const std::function<std::vector<std::string>(const std::string&)>& tags) {
    std::map<std::string, int> counts;
    for (const Model& model : models) {
        std::set<std::string> keys;
        for (const Score& one : model.scores) keys.insert(one.key());
        for (const std::string& key : keys) counts[key]++;
    }
    std::string best;
    int most = 0;
    // The map is in the order of the alphabet, so the first of a tie stays.
    for (const auto& [key, times] : counts) {
        if (times <= most) continue;
        const std::vector<std::string> own = tags(key.substr(0, key.find('|')));
        if (std::none_of(own.begin(), own.end(), [](const std::string& tag) { const std::string name = to_lower(tag); return name == "code" || name == "coding" || name == "coding-agents" || name == "software-engineering"; })) continue;
        best = key;
        most = times;
    }
    return best;
}

std::vector<Score> shown(const Model& model, const std::string& coding, size_t most) {
    std::vector<std::string> keys;
    for (const Score& one : model.scores) {
        if (std::find(keys.begin(), keys.end(), one.key()) == keys.end()) keys.push_back(one.key());
    }
    std::stable_partition(keys.begin(), keys.end(), [&](const std::string& key) { return key == coding; });
    std::vector<Score> list;
    std::set<std::string> datasets;
    for (const std::string& key : keys) {
        if (list.size() == most) break;
        if (const Score* one = score(model, key); datasets.insert(one->dataset).second) list.push_back(*one);
    }
    return list;
}

std::string score_name(const Score& score, const Day* day) {
    return day && score.key() == day->coding_key && !day->coding_name.empty() ? day->coding_name : replace_all(repo(score.dataset), "_", " ");
}
std::string score_text(double value) { return fixed(value, 1); }
std::string reported_by(const std::vector<Score>& scores, const std::string& maker) {
    if (scores.empty()) return "No scores reported yet.";
    return std::all_of(scores.begin(), scores.end(), [](const Score& one) { return one.verified; }) ? "Checked by Hugging Face." : "Reported by " + maker + " for the full-size model.";
}

// ---- the maker's words ----------------------------------------------------------------------------------------------
// By hand and not with std::regex, which needs a stack frame for every character of a long page.

namespace {
/// Takes out everything from `open` to the next `close`; what isn't closed stays.
std::string without(const std::string& text, const std::string& open, const std::string& close) {
    std::string out;
    size_t at = 0;
    for (size_t from; (from = text.find(open, at)) != std::string::npos;) {
        const size_t end = text.find(close, from + open.size());
        if (end == std::string::npos) break;
        out += text.substr(at, from - at);
        at = end + close.size();
    }
    return out + text.substr(at);
}
/// Takes out every `![words](address)`, or with `open` "[" every link but its words.
std::string without_links(const std::string& text, const std::string& open) {
    std::string out;
    for (size_t at = 0; at < text.size();) {
        if (text.compare(at, open.size(), open) == 0) {
            const size_t words = at + open.size(), close = text.find(']', words);
            const size_t end = close != std::string::npos && close + 1 < text.size() && text[close + 1] == '(' ? text.find(')', close + 2) : std::string::npos;
            if (end != std::string::npos) {
                if (open == "[") out += text.substr(words, close - words);
                at = end + 1;
                continue;
            }
        }
        out += text[at++];
    }
    return out;
}
std::string without_tags(const std::string& text) {
    std::string out;
    for (size_t at = 0; at < text.size();) {
        if (text[at] == '<') {
            const size_t end = text.find('>', at + 1);
            if (end != std::string::npos && end - at - 1 >= 1 && end - at - 1 <= 400) {
                at = end + 1;
                continue;
            }
        }
        out += text[at++];
    }
    return out;
}
/// The marks of bold, italics and code, footnotes such as "[1]" and doubled spaces.
std::string plain(const std::string& text) {
    std::string out;
    for (size_t at = 0; at < text.size();) {
        const char c = text[at];
        if (c == '*' || c == '`') {
            at++;
            continue;
        }
        if (c == '[') {
            size_t end = at + 1;
            while (end < text.size() && digit(text[end])) end++;
            if (end > at + 1 && end < text.size() && text[end] == ']') {
                while (!out.empty() && out.back() == ' ') out.pop_back();
                at = end + 1;
                continue;
            }
        }
        if (std::isspace(static_cast<unsigned char>(c))) {
            if (!out.empty() && out.back() != ' ') out += ' ';
        } else {
            out += c;
        }
        at++;
    }
    return trim(out);
}
bool sentence_end(char c) { return c == '.' || c == '!' || c == '?'; }
std::vector<std::string> sentences(const std::string& text) {
    std::vector<std::string> list;
    size_t from = 0;
    for (size_t at = 1; at + 1 < text.size(); at++) {
        const char next = text[at + 1];
        if (text[at] != ' ' || !sentence_end(text[at - 1])) continue;
        if (!((next >= 'A' && next <= 'Z') || digit(next) || next == '"' || next == '(' || text.compare(at + 1, 3, "“") == 0)) continue;
        list.push_back(text.substr(from, at - from));
        from = at + 1;
    }
    list.push_back(text.substr(from));
    return list;
}
bool says_what_it_is(const std::string& sentence) {
    for (const char* verb : {" is ", " are "}) {
        for (const char* article : {"a ", "an ", "the ", "our "}) {
            if (sentence.find(std::string(verb) + article) != std::string::npos) return true;
        }
    }
    return false;
}
bool real_paragraph(const std::string& text) {
    for (size_t at = 0; at < text.size(); at++) {
        if (sentence_end(text[at]) && (at + 1 == text.size() || text[at + 1] == ' ')) return utf8_length(text) >= 60;
    }
    return false;
}
/// A heading, list, table, quote or picture; a paragraph may still start in bold or with a link.
bool no_paragraph(const std::string& block) {
    size_t digits = 0;
    while (digits < block.size() && digit(block[digits])) digits++;
    if (digits > 0) return digits + 1 < block.size() && (block[digits] == '.' || block[digits] == ')') && block[digits + 1] == ' ';
    if (!std::strchr("#>|<![-*+$=", block[0])) return false;
    const size_t marks = starts_with(block, "**") ? 2 : block[0] == '[' ? 1 : 0;
    return marks == 0 || marks >= block.size() || !std::isalpha(static_cast<unsigned char>(block[marks]));
}
}  // namespace

std::string words(std::string page, const std::string& id, size_t most) {
    if (page.size() > 200'000) page.resize(200'000);
    page = replace_all(replace_all(page, "\r\n", "\n"), "\r", "\n");
    // What stands between two lines of "---" at the top is for Hugging Face.
    if (const size_t top = page.find_first_not_of(" \t\n"); top != std::string::npos && page.compare(top, 4, "---\n") == 0) {
        for (size_t end = page.find("\n---", top + 4); end != std::string::npos; end = page.find("\n---", end + 1)) {
            const size_t after = page.find_first_not_of(" \t", end + 4);
            if (after != std::string::npos && page[after] != '\n') continue;
            page = after == std::string::npos ? "" : page.substr(after + 1);
            break;
        }
    }
    page = without(without(page, "<!--", "-->"), "```", "```");
    std::string family;
    for (char c : repo(id)) {
        if (!std::isalpha(static_cast<unsigned char>(c))) break;
        family += c;
    }
    family = to_lower(family);
    std::vector<std::string> found;
    std::string block;
    const auto take = [&] {
        const std::string text = trim(std::exchange(block, ""));
        if (text.empty() || no_paragraph(text)) return;
        const std::string read = plain(without_tags(without_links(without_links(text, "!["), "[")));
        if (real_paragraph(read)) found.push_back(read);
    };
    for (const std::string& line : split(page, '\n')) {
        if (found.size() == 12) break;
        if (trim(line).empty()) take();
        else block += line + "\n";
    }
    if (found.size() < 12) take();
    if (found.empty()) return "";
    std::vector<std::string> chosen = sentences(found.front());
    bool said_name = false;
    // A sentence that says what the model is beats one that only names it, and that beats an opening about something else.
    for (size_t i = 0; i < found.size(); i++) {
        const std::vector<std::string> parts = sentences(found[i]);
        const auto at = std::find_if(parts.begin(), parts.end(), [&](const std::string& part) { return !family.empty() && starts_with(to_lower(part), family); });
        if (at == parts.end()) continue;
        const bool says = says_what_it_is(*at);
        if (says || (!said_name && i < 3)) chosen.assign(at, parts.end());
        said_name = true;
        if (says) break;
    }
    std::string said;
    for (const std::string& one : chosen) {
        if (!said.empty() && utf8_length(said) + 1 + utf8_length(one) > most) break;
        said += (said.empty() ? "" : " ") + one;
    }
    if (utf8_length(said) <= most) return said;
    said = utf8_prefix(said, most);
    const size_t cut = said.rfind(' ');
    said = cut == std::string::npos || cut == 0 ? utf8_prefix(said, most - 1) : said.substr(0, cut);
    while (!said.empty() && std::strchr(",;: ", said.back())) said.pop_back();
    return said + "…";
}

// ---- search ---------------------------------------------------------------------------------------------------------

namespace {
/// The text still to be read. What a filter was read from is taken out of it.
class Reading {
public:
    explicit Reading(const std::string& text) : left(" " + text + " ") {}
    std::string left;
    std::optional<std::smatch> take(const char* pattern) {
        static std::mutex lock;
        static std::map<std::string, std::regex> known;
        const std::regex* words = nullptr;
        {
            std::lock_guard<std::mutex> guard(lock);
            const auto [item, fresh] = known.try_emplace(pattern);
            if (fresh) item->second = std::regex("(?:" + std::string(pattern) + R"()(?![\w-]))", std::regex::icase);
            words = &item->second;
        }
        read_ = left;
        // Only whole words: nothing that belongs to a name stands before them.
        for (size_t at = 0; at < read_.size(); at++) {
            if (at > 0 && (alnum(read_[at - 1]) || std::strchr("_.-", read_[at - 1]))) continue;
            std::smatch found;
            if (!std::regex_search(read_.cbegin() + static_cast<std::ptrdiff_t>(at), read_.cend(), found, *words, std::regex_constants::match_continuous)) continue;
            left = read_.substr(0, at) + " " + read_.substr(at + static_cast<size_t>(found.length()));
            return found;
        }
        return std::nullopt;
    }
    bool has(const char* pattern) {
        bool any = false;
        while (take(pattern)) any = true;
        return any;
    }

private:
    std::string read_;
};
const std::unordered_set<std::string>& filler() {
    static const std::unordered_set<std::string> words = {
        "a", "an", "the", "and", "or", "for", "with", "which", "that", "to", "in", "on", "of", "by", "from", "at", "is", "it", "its", "i", "me", "my", "this", "can", "could", "please", "want", "need", "needs", "find", "show",
        "get", "give", "some", "something", "one", "ones", "model", "models", "llm", "llms", "ai", "best", "good", "great", "top", "nice", "really", "very", "read", "reads", "see", "sees", "call", "calls", "has", "have", "does", "do", "what", "runs", "run",
        "work", "works", "well", "local", "gguf", "build", "builds", "month", "computer", "pc", "mac", "laptop", "machine", "least", "over", "context"};
    return words;
}
}  // namespace

Ask parse(std::string text) {
    static const std::regex link(R"(^(?:https?://)?(?:www\.)?(?:huggingface\.co|hf\.co)/([A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*))", std::regex::icase), exact(R"(^[A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*$)");
    text = trim(utf8_prefix(trim(text), 200));
    Ask ask;
    std::smatch found;
    if (std::regex_search(text, found, link)) {
        ask.repository = found[1].str();
        return ask;
    }
    if (std::regex_match(text, exact)) {
        ask.repository = text;
        return ask;
    }
    Reading reading(text);
    if (const auto size = reading.take(R"((?:(?:under|below|less than|smaller than|up to|at most|max|maximum|fits? in|within)\s+|<=?\s*)?(\d{1,4}(?:\.\d+)?)\s*(?:gb|gib|gigs?|gigabytes?)(?:\s+(?:or less|max))?)")) ask.under_gb = number_of((*size)[1].str());
    if (const auto room = reading.take(R"((?:at least\s+|over\s+)?(\d{1,4}(?:\.\d+)?)\s*([km])\s+(?:tokens?\s+)?(?:of\s+)?(?:context|window|tokens)(?:\s+(?:window|or more))?)"))
        ask.context = static_cast<int>(std::min<double>(1 << 30, number_of((*room)[1].str()) * (to_lower((*room)[2].str()) == "m" ? 1048576 : 1024)));
    else if (reading.has(R"((?:long|longer|large|big|huge)\s+(?:context|window))")) ask.context = kLongContext;
    if (reading.has("small|smaller|smallest|tiny|light|lightweight|little") && !ask.under_gb) ask.under_gb = kSmallGb;
    if (reading.has(R"((?:fits?|runs?|works?)\s+(?:on\s+|in\s+)?(?:here|(?:this|my)\s+(?:computer|pc|mac|machine|laptop|card|gpu))|fits?)")) ask.fits = true;
    if (reading.has("images?|pictures?|photos?|screenshots?|vision")) ask.images = true;
    if (reading.has("audio|speech|voice|hears?")) ask.audio = true;
    if (reading.has("(?:tool|function)[ -]calls?|(?:tool|function)[ -]calling|tools?")) ask.tools = true;
    if (reading.has("thinks?|thinking|reasoning|reasons")) ask.thinks = true;
    if (reading.has(R"((?:code|coding|programming)(?:\s+scores?)?)")) ask.coding = true;
    if (reading.has("new|newest|latest|recent|this month")) ask.fresh = true;
    std::vector<std::string> name;
    for (std::string word : parts_of(replace_all(replace_all(reading.left, "“", " "), "”", " "), " ,;\t\"?!")) {
        const size_t from = word.find_first_not_of(".:()'");
        if (from == std::string::npos) continue;
        word = word.substr(from, word.find_last_not_of(".:()'") - from + 1);
        if (filler().count(to_lower(word))) continue;
        if (const std::string build = quant(word); !build.empty()) {
            ask.quant = build;
            // What comes before the build is the model's own name.
            static const std::regex maker_mark(R"((^|[-_.])ud$)", std::regex::icase);
            std::string before = word.substr(0, upper(word).find(build));
            const auto trimmed = [](std::string text) { while (!text.empty() && std::string("-_.").find(text.back()) != std::string::npos) text.pop_back(); return text; };
            before = trimmed(std::regex_replace(trimmed(before), maker_mark, ""));
            if (!before.empty()) name.push_back(before);
        } else name.push_back(word);
    }
    ask.name = join(name, " ");
    if (ask.any_need() && ask.name.empty() && ask.quant.empty()) ask.fits = true;
    return ask;
}

Ask joined(Ask typed, const Ask& kept) {
    // A link names the very model: nothing kept from the last search hides it.
    if (!typed.repository.empty()) return typed;
    if (typed.maker.empty()) typed.maker = kept.maker;
    if (typed.quant.empty()) typed.quant = kept.quant;
    if (!typed.under_gb) typed.under_gb = kept.under_gb;
    if (!typed.context) typed.context = kept.context;
    typed.fits |= kept.fits;
    typed.images |= kept.images;
    typed.audio |= kept.audio;
    typed.tools |= kept.tools;
    typed.thinks |= kept.thinks;
    typed.coding |= kept.coding;
    typed.fresh |= kept.fresh;
    return typed;
}

std::vector<std::pair<std::string, Ask>> chips(const Ask& ask, const std::string& maker_name) {
    std::vector<std::pair<std::string, Ask>> list;
    const auto add = [&](const std::string& label, const std::function<void(Ask&)>& remove) {
        Ask left = ask;
        remove(left);
        list.push_back({label, left});
    };
    if (!ask.maker.empty()) add("By " + (maker_name.empty() ? ask.maker : maker_name), [](Ask& left) { left.maker.clear(); });
    if (ask.images) add("Reads images", [](Ask& left) { left.images = false; });
    if (ask.audio) add("Hears audio", [](Ask& left) { left.audio = false; });
    if (ask.tools) add("Calls tools", [](Ask& left) { left.tools = false; });
    if (ask.thinks) add("Thinks", [](Ask& left) { left.thinks = false; });
    if (ask.coding) add("Coding score", [](Ask& left) { left.coding = false; });
    if (ask.context) add(context_label(*ask.context) + " context", [](Ask& left) { left.context.reset(); });
    if (ask.under_gb) add("Under " + short_number(*ask.under_gb) + " GB", [](Ask& left) { left.under_gb.reset(); });
    if (ask.fresh) add("New this month", [](Ask& left) { left.fresh = false; });
    if (!ask.quant.empty()) add(ask.quant, [](Ask& left) { left.quant.clear(); });
    if (ask.fits) add("Fits this computer", [](Ask& left) { left.fits = false; });
    return list;
}

std::vector<std::pair<std::string, Ask>> quick() {
    Ask fits;
    fits.fits = true;
    Ask images = fits, long_context = fits, small = fits, fresh = fits, coding = fits;
    images.images = true;
    long_context.context = 1048576;
    small.under_gb = kSmallGb;
    fresh.fresh = true;
    coding.coding = true;
    return {{"Fits this computer", fits}, {"Reads images", images}, {"1M context", long_context}, {"Under 10 GB", small}, {"New this month", fresh}, {"Coding score", coding}};
}

std::vector<std::string> misses(const Model& model, const Fit& fit, const Ask& ask, const std::string& key, std::time_t now) {
    std::vector<std::string> list;
    if (ask.under_gb && fit.build && fit.bytes / kGiB > *ask.under_gb) list.push_back(models_view::gb_text(fit.bytes) + ", over your " + short_number(*ask.under_gb) + " GB");
    if (ask.context && model.context < *ask.context) list.push_back(model.context > 0 ? "Holds up to " + context_label(static_cast<int>(std::min<int64_t>(std::numeric_limits<int>::max(), model.context))) : "Doesn’t say its context");
    if (ask.images && model.images != true) list.push_back("Can’t read images");
    if (ask.audio && model.audio != true) list.push_back("Can’t hear audio");
    if (ask.tools && model.tools != true) list.push_back("Doesn’t say it calls tools");
    if (ask.thinks && model.thinks != true) list.push_back("Doesn’t say it thinks");
    if (ask.coding && !score(model, key)) list.push_back("No coding score");
    if (ask.fresh && !is_new(model, now)) {
        const std::string when = age(model.created, now);
        list.push_back("Released " + (when.empty() ? "earlier" : when));
    }
    if (ask.fits && !fit.wholly() && fit.here.empty()) list.push_back(fit.line().text);
    return list;
}

/// A repository of builds that names no original stands after the originals when a name was typed.
bool build_name(const std::string& id) {
    const std::string name = to_lower(id);
    return ends_with(name, "-gguf") || ends_with(name, "_gguf") || ends_with(name, ".gguf");
}

std::vector<Hit> ordered(std::vector<Hit> all, Order order, const std::string& key, const std::vector<std::string>& words) {
    const auto sort = [&](auto rank) { std::stable_sort(all.begin(), all.end(), [&](const Hit& a, const Hit& b) { return rank(a) > rank(b); }); };
    switch (order) {
        case Order::Trending: sort([](const Hit& hit) { return std::tuple(hit.model.trending, hit.model.downloads); }); break;
        case Order::Newest: sort([](const Hit& hit) { return hit.model.created.value_or(std::numeric_limits<std::time_t>::min()); }); break;
        case Order::MostDownloaded: sort([](const Hit& hit) { return hit.model.downloads; }); break;
        case Order::Smallest: sort([](const Hit& hit) { return hit.fit.build ? -hit.fit.bytes : -std::numeric_limits<double>::max(); }); break;
        case Order::BestMatch: sort([&](const Hit& hit) { return std::tuple(names_it(hit.model.id, words), hit.fit.wholly(), words.empty() || !build_name(hit.model.id), hit.fit.enough() || (!words.empty() && hit.model.context > 0 && hit.model.context < sizes::coding_floor()), coding_score(hit.model, key), hit.model.trending, hit.model.downloads); }); break;
    }
    return all;
}

Results find(const std::vector<Hit>& all, const Ask& ask, Order order, const std::string& key, std::time_t now) {
    const std::vector<std::string> words = parts_of(ask.name, " ");
    Results results;
    for (Hit& hit : ordered(all, order, key, words)) {
        const std::vector<std::string> missed = misses(hit.model, hit.fit, ask, key, now);
        if (missed.empty()) {
            results.matches.push_back(std::move(hit));
        } else if ((missed.size() == 1 || !words.empty()) && results.close.size() < (words.empty() ? 4 : 12)) {
            hit.miss = join(missed, ". ");
            results.close.push_back(std::move(hit));
        }
    }
    return results;
}

std::string why_first(const Hit& first, const std::vector<Hit>& matches, const Ask& ask, Order order, const Day* day, std::time_t now) {
    std::vector<std::string> why;
    const auto most_trending = [&] { return std::all_of(matches.begin(), matches.end(), [&](const Hit& hit) { return hit.model.trending <= first.model.trending; }); };
    switch (order) {
        case Order::Trending: why.push_back("is the most trending of these"); break;
        case Order::Newest: {
            // Without a date there is nothing true to say.
            if (const std::string when = age(first.model.created, now); !when.empty()) why.push_back("came out " + when);
            break;
        }
        case Order::MostDownloaded: why.push_back("has the most downloads, " + count(first.model.downloads)); break;
        case Order::Smallest: why.push_back("is the smallest download"); break;
        case Order::BestMatch: {
            if (!ask.name.empty() && names_it(first.model.id, parts_of(ask.name, " "))) why.push_back("matches the name");
            if (ask.images) why.push_back("reads images");
            if (ask.audio) why.push_back("hears audio");
            if (ask.tools) why.push_back("calls tools");
            if (ask.thinks) why.push_back("thinks");
            if (ask.under_gb) why.push_back("is under " + short_number(*ask.under_gb) + " GB");
            if (first.fit.enough()) why.push_back("has room for coding sessions here");
            else if (first.fit.wholly()) why.push_back("fits here");
            const std::string key = day ? day->coding_key : "";
            const Score* own = score(first.model, key);
            if (own && matches.size() > 1 && std::all_of(matches.begin(), matches.end(), [&](const Hit& hit) { return coding_score(hit.model, key) <= own->value; }))
                why.push_back("has the top " + score_name(*own, day) + " score of these results (" + score_text(own->value) + ")");
            else if (matches.size() > 1 && most_trending()) why.push_back("is the most trending of these");
            break;
        }
    }
    return why.empty() ? "" : upper_first(sentence(why)) + ".";
}

// ---- the page's sections --------------------------------------------------------------------------------------------

std::vector<Hit> spotlight(const std::vector<Hit>& day) { return first_of(by_trending(kept(day, [](const Hit& hit) { return hit.fit.enough() && hit.fit.here.empty(); })), 5); }
std::vector<Hit> trending(const std::vector<Hit>& day, size_t most) { return first_of(by_trending(day), most); }
std::vector<Hit> best_at_coding(const std::vector<Hit>& day, const std::string& key) {
    std::vector<Hit> hits = kept(day, [&](const Hit& hit) { return hit.fit.wholly() && score(hit.model, key); });
    std::stable_sort(hits.begin(), hits.end(), [&](const Hit& a, const Hit& b) { return coding_score(a.model, key) > coding_score(b.model, key); });
    return first_of(std::move(hits), 5);
}
std::vector<Hit> small_ones(const std::vector<Hit>& day) { return first_of(by_trending(kept(day, [](const Hit& hit) { return hit.fit.wholly() && hit.fit.build && hit.fit.bytes / kGiB < kSmallGb; })), 4); }

std::vector<std::string> makers(const Day& day) {
    std::vector<std::pair<std::string, double>> sums;
    for (const Model& model : day.models) {
        const auto own = std::find_if(sums.begin(), sums.end(), [&](const auto& item) { return to_lower(item.first) == to_lower(model.maker()); });
        if (own == sums.end()) sums.push_back({model.maker(), model.trending});
        else own->second += model.trending;
    }
    std::stable_sort(sums.begin(), sums.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
    std::vector<std::string> list;
    for (const auto& [maker, sum] : sums) {
        if (list.size() < 8) list.push_back(maker);
    }
    return list;
}

std::string maker_name(const Day* day, const std::string& maker) {
    if (day) {
        if (const auto known = day->makers.find(to_lower(maker)); known != day->makers.end() && !known->second.name.empty()) return known->second.name;
    }
    return maker;
}

std::vector<std::string> facts(const Hit& hit, const Day& day, const std::vector<Hit>& all) {
    std::vector<std::string> list;
    // On a computer without a graphics chip nothing runs on the graphics.
    if (hit.fit.wholly()) list.push_back(context_label(hit.fit.room) + " context. " + (hit.fit.processor ? "Runs on the processor" : "All on your graphics, full speed"));
    if (const Score* own = score(hit.model, day.coding_key)) {
        const std::vector<Hit> best = best_at_coding(all, day.coding_key);
        list.push_back(score_text(own->value) + " on " + score_name(*own, &day) + (!best.empty() && best.front().model.id == hit.model.id ? ", the top coding score of today’s models that fit here" : ""));
    }
    if (const std::string can = sentence(can_do(hit.model)); !can.empty()) list.push_back(can);
    return list;
}

std::string about(const Model& model, const Day* day, std::time_t now) {
    std::vector<std::string> parts;
    for (const std::string& part : {maker_name(day, model.maker()), weight(model.parameters), age(model.created, now)}) {
        if (!part.empty()) parts.push_back(part);
    }
    return join(parts, " · ");
}

std::string numbers(const Model& model) {
    return count(model.downloads) + (model.downloads == 1 ? " download" : " downloads") + (model.builds > 0 ? ", " + whole(model.builds) + (model.builds == 1 ? " build" : " builds") : "");
}

// ---- a model, compare and the title bar -----------------------------------------------------------------------------

std::vector<std::pair<Hit, std::string>> alike(const Hit& one, const std::vector<Hit>& day, const Day& list) {
    std::vector<std::pair<Hit, std::string>> found;
    const Score* mine = score(one.model, list.coding_key);
    std::set<std::string> kinds;
    for (const Hit& hit : by_trending(kept(day, [&](const Hit& other) { return other.fit.wholly() && other.model.id != one.model.id; }))) {
        const double part = one.fit.bytes > 0 ? hit.fit.bytes / one.fit.bytes : 1;
        if (part > 4) continue;
        const Score* own = score(hit.model, list.coding_key);
        std::vector<std::string> all;
        if (own && mine && own->value > mine->value) all.push_back("Scores higher on " + score_name(*own, &list));
        if (one.fit.room > 0 && hit.fit.room > one.fit.room) all.push_back("Longer context, " + context_label(hit.fit.room));
        if (one.model.images != true && hit.model.images == true) all.push_back("Reads images");
        if (part <= 0.22) all.push_back("A fifth of the size or less");
        else if (part <= 0.55) all.push_back("Half the size or less");
        // Each suggestion says something the ones before it don't.
        for (const std::string& differs : all) {
            if (!kinds.insert(differs.substr(0, differs.find(','))).second) continue;
            found.push_back({hit, differs});
            break;
        }
        if (found.size() == 3) break;
    }
    return found;
}

std::vector<CompareRow> compare(const std::vector<Hit>& models, const Day* day, const std::function<std::string(const Model&)>& tested) {
    using Values = std::vector<std::optional<double>>;
    std::vector<CompareRow> rows;
    const auto add = [&](const std::string& name, const std::function<std::string(const Hit&)>& cell) {
        CompareRow row{name, {}};
        for (const Hit& hit : models) row.cells.push_back(cell(hit));
        rows.push_back(row);
    };
    const auto numbers = [&](const std::string& name, const Values& values, const std::function<std::string(double)>& say, const std::string& none) {
        CompareRow row{name, {}};
        std::optional<double> most;
        for (const auto& value : values) {
            row.cells.push_back(value ? say(*value) : none);
            if (value && (!most || *value > *most)) most = value;
        }
        // The best is marked when at least two have one, and only one is the best.
        if (std::count_if(values.begin(), values.end(), [](const auto& value) { return value.has_value(); }) > 1 && std::count(values.begin(), values.end(), most) == 1)
            row.best = static_cast<int>(std::find(values.begin(), values.end(), most) - values.begin());
        rows.push_back(row);
    };
    const auto values = [&](const std::function<std::optional<double>(const Hit&)>& value) {
        Values list;
        for (const Hit& hit : models) list.push_back(value(hit));
        return list;
    };
    numbers("Context here", values([](const Hit& hit) { return hit.fit.wholly() ? std::optional<double>(hit.fit.room) : std::nullopt; }), [](double n) { return context_label(static_cast<int>(n)); }, "Doesn’t fit wholly");
    add("Where it runs", [](const Hit& hit) {
        Fit plain = hit.fit;
        plain.here.clear();
        return hit.fit.wholly() ? hit.fit.processor ? "On the processor" : "All on graphics" : hit.fit.place == Place::Split ? "Part in system memory" : plain.line().text;
    });
    const std::string coding = day ? day->coding_key : "";
    std::map<std::string, int> counts;
    std::map<std::string, Score> one_of;
    for (const Hit& hit : models) {
        for (const Score& own : shown(hit.model, coding, 20)) counts[own.key()]++, one_of.try_emplace(own.key(), own);
    }
    std::vector<std::string> keys;
    for (const auto& [key, times] : counts) keys.push_back(key);
    std::stable_sort(keys.begin(), keys.end(), [&](const std::string& a, const std::string& b) { return std::tuple(a == coding, counts[a]) > std::tuple(b == coding, counts[b]); });
    if (keys.size() > 3) keys.resize(3);
    for (const std::string& key : keys) {
        numbers(score_name(one_of.at(key), day), values([&](const Hit& hit) { const Score* own = score(hit.model, key); return own ? std::optional(own->value) : std::nullopt; }), score_text, "Not reported");
    }
    add("Reads images", [](const Hit& hit) { return hit.model.images ? *hit.model.images ? "Yes" : "No" : "Not stated"; });
    add("Longest context", [](const Hit& hit) { return hit.model.context > 0 ? context_label(static_cast<int>(std::min<int64_t>(std::numeric_limits<int>::max(), hit.model.context))) : "Not stated"; });
    add("Licence", [](const Hit& hit) { return licence(hit.model.license); });
    numbers("Downloads", values([](const Hit& hit) { return std::optional<double>(static_cast<double>(hit.model.downloads)); }), [](double n) { return count(static_cast<int64_t>(n)); }, "Not stated");
    add("Your coding test", [&](const Hit& hit) {
        const std::string said = tested ? tested(hit.model) : "";
        return said.empty() ? "Not tried" : said;
    });
    return rows;
}

std::optional<Hit> new_and_fits(const std::vector<Hit>& day, const std::string& key, const Model* in_use, const std::set<std::string>& put_away, std::time_t now) {
    const Score* own = in_use ? score(*in_use, key) : nullptr;
    if (!own) return std::nullopt;
    const Hit* best = nullptr;
    for (const Hit& hit : day) {
        if (!hit.fit.enough() || !hit.fit.here.empty() || !is_new(hit.model, now) || put_away.count(hit.model.id) || coding_score(hit.model, key) <= own->value) continue;
        if (!best || coding_score(hit.model, key) > coding_score(best->model, key)) best = &hit;
    }
    return best ? std::optional(*best) : std::nullopt;
}

// ---- keeping it -----------------------------------------------------------------------------------------------------

namespace {
constexpr int kDayVersion = 1;

json flag(const std::optional<bool>& value) { return value ? json(*value) : json(nullptr); }
std::optional<bool> flag_from(const json& item, const char* key) { return item.contains(key) && item[key].is_boolean() ? std::optional(item[key].get<bool>()) : std::nullopt; }

json build_json(const HubBuild& build) {
    json saved = {{"file", build.file}, {"bytes", build.bytes}, {"sha256", build.sha256}};
    for (const HubBuild& part : build.parts) saved["parts"].push_back(build_json(part));
    return saved;
}
HubBuild build_from(const json& saved) {
    HubBuild build{saved.value("file", ""), saved.value("bytes", int64_t{0}), saved.value("sha256", "")};
    for (const json& part : saved.value("parts", json::array())) build.parts.push_back(build_from(part));
    return build;
}
}  // namespace

json to_json(const Day& day) {
    json models = json::array(), makers = json::object();
    for (const Model& model : day.models) {
        json saved = {{"id", model.id}, {"task", model.task}, {"license", model.license}, {"parameters", model.parameters}, {"downloads", model.downloads}, {"trending", model.trending}, {"builds", model.builds},
                      {"fineTunes", model.fine_tunes}, {"addOns", model.add_ons}, {"speedHelpers", model.speed_helpers}, {"words", model.words}, {"tools", flag(model.tools)}, {"thinks", flag(model.thinks)},
                      {"images", flag(model.images)}, {"audio", flag(model.audio)}, {"context", model.context}, {"architecture", model.architecture}, {"scores", json::array()}};
        if (model.created) saved["created"] = *model.created;
        for (const Score& own : model.scores) saved["scores"].push_back({{"dataset", own.dataset}, {"task", own.task}, {"value", own.value}, {"verified", own.verified}, {"notes", own.notes}});
        if (model.build) {
            const HubRepository& from = *model.build;
            json builds = json::array();
            for (const HubBuild& build : from.builds) builds.push_back(build_json(build));
            saved["build"] = {{"id", from.id}, {"revision", from.revision}, {"license", from.license}, {"gated", from.gated}, {"pipelineTag", from.pipeline_tag}, {"tags", from.tags}, {"entry", from.entry}, {"builds", builds}};
        }
        models.push_back(std::move(saved));
    }
    for (const auto& [id, maker] : day.makers) makers[id] = {{"name", maker.name}, {"picture", maker.picture}};
    return {{"version", kDayVersion}, {"at", day.at}, {"models", models}, {"makers", makers}, {"codingKey", day.coding_key}, {"codingName", day.coding_name}};
}

std::optional<Day> day_from(const json& saved) {
    try {
        if (!saved.is_object() || saved.value("version", 0) != kDayVersion || !saved.contains("models") || !saved["models"].is_array()) return std::nullopt;
        Day day;
        day.at = saved.value("at", std::time_t{0});
        day.coding_key = saved.value("codingKey", "");
        day.coding_name = saved.value("codingName", "");
        for (const json& item : saved["models"]) {
            Model model;
            model.id = item.at("id").get<std::string>();
            model.task = item.value("task", "");
            model.license = item.value("license", "");
            model.parameters = item.value("parameters", int64_t{0});
            model.downloads = item.value("downloads", int64_t{0});
            model.trending = item.value("trending", 0.0);
            model.builds = item.value("builds", 0);
            model.fine_tunes = item.value("fineTunes", 0);
            model.add_ons = item.value("addOns", 0);
            model.speed_helpers = item.value("speedHelpers", 0);
            model.words = item.value("words", "");
            model.tools = flag_from(item, "tools");
            model.thinks = flag_from(item, "thinks");
            model.images = flag_from(item, "images");
            model.audio = flag_from(item, "audio");
            model.context = item.value("context", int64_t{0});
            model.architecture = item.value("architecture", "");
            if (item.contains("created") && item["created"].is_number_integer()) model.created = item["created"].get<std::time_t>();
            for (const json& own : item.value("scores", json::array())) model.scores.push_back({own.value("dataset", ""), own.value("task", ""), own.value("value", 0.0), own.value("verified", false), own.value("notes", "")});
            if (item.contains("build") && item["build"].is_object()) {
                const json& from = item["build"];
                HubRepository build;
                build.id = from.value("id", "");
                build.revision = from.value("revision", "");
                build.license = from.value("license", "");
                build.gated = from.value("gated", false);
                build.pipeline_tag = from.value("pipelineTag", "");
                build.tags = from.value("tags", std::vector<std::string>{});
                build.entry = from.contains("entry") ? from["entry"] : json(nullptr);
                for (const json& file : from.value("builds", json::array())) build.builds.push_back(build_from(file));
                model.build = std::move(build);
            }
            day.models.push_back(std::move(model));
        }
        const json makers = saved.value("makers", json::object());
        for (const auto& [id, maker] : makers.items()) day.makers[to_lower(id)] = {maker.value("name", ""), maker.value("picture", "")};
        return day;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

}  // namespace mason::discover
