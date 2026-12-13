#include "model_card.hpp"

#include <algorithm>
#include <cmath>
#include <regex>

namespace mason::model_card {

namespace {
std::string gb(double gib) { return gib_text(std::max(0.0, gib)) + " GB"; }

/// What a size needs where the model runs, in GiB: the lower estimate, or the weights alone when nothing more is known.
double need_of(const FitAssessment& fit) { return fit.estimated ? fit.low_gib : fit.weight_gib; }

bool started_before(const MemoryProfile& profile, int tokens) {
    const auto found = profile.observations.find(tokens);
    return found != profile.observations.end() && !found->second.empty();
}
}  // namespace

// ---- settings ---------------------------------------------------------------------------------------------------

std::vector<Choice> run_on(bool gpu, bool can_split) {
    std::vector<Choice> list;
    if (gpu) list.push_back({"gpu", "Graphics card", "Fastest"});
    if (gpu && can_split) list.push_back({"split", "Split", "Half on each. Slower, frees room."});
    list.push_back({"cpu", "Processor only", gpu ? "Slowest. Leaves the graphics card free." : "This computer has no graphics card Mason can use."});
    return list;
}

const std::vector<Choice>& context_memory() {
    static const std::vector<Choice> list = {
        {"f16", "Full quality", "Most accurate"},
        {"q8_0", "Smaller", "About half the size. Fits more context."},
        {"q4_0", "Smallest", "About a third. Can hurt long sessions."},
    };
    return list;
}

std::string run_on_key(const Settings& settings) { return settings.cpu ? "cpu" : settings.cache.layers > 0 ? "split" : "gpu"; }

Settings with_run_on(Settings settings, const std::string& key, int blocks) {
    if (key == run_on_key(settings)) return settings;
    settings.cpu = key == "cpu";
    settings.cache.layers = key == "split" && blocks > 1 ? blocks / 2 : -1;
    // The processor always keeps its context at full quality.
    if (settings.cpu) settings.cache = {};
    return settings;
}

Settings remembered(const LocalModel& model, const MemoryProfile& profile, const MemoryReading& memory, const Preferences& preferences, const ModelRecord* record) {
    Settings settings;
    if (const auto saved = preferences.setups.find(model.path); saved != preferences.setups.end() && saved->second.context > 0) {
        settings = {std::min(saved->second.context, std::max(profile.context_cap(), 512)), saved->second.cpu, saved->second.cache};
        if (settings.cache.layers > profile.blocks) settings.cache.layers = -1;
        if (settings.cpu || model.transformers) settings.cache = {};
        return settings;
    }
    const Recommendation suggestion = records::suggest(profile, memory, record);
    // Never below the sizes the card offers: less leaves the agent no room to work.
    settings.context = std::max(suggestion.context, contexts(profile).front());
    settings.cpu = !suggestion.gpu;
    // Too large for the graphics card: half of it there when that fits, else the processor.
    if (settings.cpu && memory.gpu && !model.transformers && profile.blocks > 1) {
        Settings split = with_run_on({settings.context, false, {}}, "split", profile.blocks);
        const MemoryProfile halved = configured(profile, split.cache);
        for (int size : contexts(profile)) {
            if (assess(halved, memory, size).fit == Fit::Likely) split.context = size;
        }
        const Fit fit = assess(halved, memory, split.context).fit;
        if (fit == Fit::Likely || fit == Fit::Tight) return split;
    }
    return settings;
}

MemoryProfile under(const LocalModel& model, const MemoryProfile& profile, const Settings& settings, const std::string& runtime, const MemoryReading& memory) {
    const CachePlan plan = settings.cpu || model.transformers ? CachePlan{} : settings.cache;
    MemoryProfile seen = configured(profile, plan);
    load_fit(seen, fit_file(model, runtime, memory, plan, settings.cpu));
    return seen;
}

double loaded_bytes(const MemoryProfile& under, const Settings& settings, const MemoryReading& memory) {
    if (settings.cpu && memory.gpu) return 0;
    return need_of(assess(under, memory, settings.context)) * kGiB;
}

// ---- room -------------------------------------------------------------------------------------------------------

double Room::other_apps() const {
    double mine = 0;
    for (const Loaded& model : loaded) mine += model.bytes;
    return std::max(0.0, memory.total_bytes - memory.free_bytes - mine);
}

const Loaded* Room::find(const std::string& path) const {
    const auto found = std::find_if(loaded.begin(), loaded.end(), [&](const Loaded& model) { return model.path == path; });
    return found == loaded.end() ? nullptr : &*found;
}

const Loaded* Room::in_use() const {
    const auto found = std::find_if(loaded.begin(), loaded.end(), [](const Loaded& model) { return model.in_use; });
    return found == loaded.end() ? nullptr : &*found;
}

std::vector<const Loaded*> Room::beside(const std::string& path) const {
    std::vector<const Loaded*> others;
    const bool stays = find(path) != nullptr;
    for (const Loaded& model : loaded) {
        if (model.path != path && (stays || !model.in_use)) others.push_back(&model);
    }
    return others;
}

MemoryReading Room::free_for(const std::string& path) const {
    MemoryReading free = memory;
    free.free_bytes = memory.total_bytes - other_apps();
    for (const Loaded* model : beside(path)) free.free_bytes -= model->bytes;
    free.free_bytes = std::max(0.0, free.free_bytes);
    return free;
}

// ---- the card ---------------------------------------------------------------------------------------------------

std::vector<int> contexts(const MemoryProfile& profile, int chosen) {
    const int cap = profile.context_cap();
    std::vector<int> sizes;
    for (int size : {16384, 32768, 65536, 131072}) {
        if (size <= cap) sizes.push_back(size);
    }
    if (sizes.empty() || (cap < 131072 && sizes.back() < cap)) sizes.push_back(cap);
    if (chosen > 0 && std::find(sizes.begin(), sizes.end(), chosen) == sizes.end()) {
        sizes.push_back(chosen);
        std::sort(sizes.begin(), sizes.end());
    }
    return sizes;
}

Card card(const std::string& name, const std::string& path, const Settings& chosen, const std::function<MemoryProfile(const Settings&)>& at,
          const std::optional<Settings>& running, bool loading, const Room& room) {
    Card card;
    const Loaded* in_use = room.in_use();
    const Loaded* mine = room.find(path);
    const bool using_it = mine && mine->in_use;
    const std::string other = in_use && !using_it ? in_use->name : !room.connected.empty() ? room.connected : "";
    card.state = loading ? State::Loading : using_it ? State::InUse : mine ? State::Loaded : !other.empty() ? State::OtherInUse : State::NotLoaded;
    switch (card.state) {
        case State::Loading: card.state_line = "Loading"; break;
        case State::InUse: card.state_line = "Ready"; break;
        case State::Loaded: card.state_line = other.empty() ? "Loaded" : "Loaded · " + other + " is in use"; break;
        case State::OtherInUse: card.state_line = "Not loaded · " + other + " is running"; break;
        case State::NotLoaded: card.state_line = "Not loaded"; break;
    }

    const MemoryProfile profile = at(chosen);
    const bool has_gpu = room.memory.gpu;
    // Beside a graphics card, a model on the processor takes none of the memory on show.
    const bool aside = chosen.cpu && has_gpu;
    const MemoryReading free = room.free_for(path);
    const double total = room.memory.total_gib(), others = room.other_apps() / kGiB;
    const std::vector<const Loaded*> beside = room.beside(path);
    double extra = 0;
    for (const Loaded* model : beside) extra += model->bytes / kGiB;

    for (int tokens : contexts(profile, chosen.context)) {
        Tile tile;
        tile.tokens = tokens;
        tile.label = context_label(tokens);
        tile.chosen = tokens == chosen.context;
        const FitAssessment fit = assess(profile, aside ? MemoryReading{} : free, tokens);
        const double need = need_of(fit);
        if (fit.estimated) tile.need = gb(need);
        if (aside) {
            tile.verdict = started_before(profile, tokens) ? "Ran here before" : "Uses system memory";
            tile.tone = started_before(profile, tokens) ? Tone::Good : Tone::Muted;
            tile.share = 0;
        } else if (!free.usable()) {
            tile.verdict = "Checked when it loads";
        } else {
            tile.share = total > 0 ? std::clamp((need + others + extra) / total, 0.0, 1.0) : 0;
            tile.spills = fit.fit == Fit::TooLarge;
            if (tile.spills) {
                const double over = need - free.free_gib();
                tile.verdict = has_gpu ? "Spills " + gb(over) : "Needs " + gb(over) + " more";
                tile.tone = Tone::Tight;
            } else if (started_before(profile, tokens)) {
                tile.verdict = "Ran here before";
                tile.tone = Tone::Good;
            } else if (fit.fit == Fit::Likely) {
                tile.verdict = "Fits";
                tile.tone = Tone::Good;
            } else if (fit.fit == Fit::Tight) {
                tile.verdict = "Tight";
                tile.tone = Tone::Tight;
            } else {
                tile.verdict = "Checked when it loads";
            }
        }
        card.tiles.push_back(tile);
    }

    const bool changed = running && !(*running == chosen);
    card.memory_title = has_gpu ? "Graphics memory" : "System memory";
    if (room.memory.usable()) card.memory_note = (has_gpu ? replace_all(short_device_name(room.memory.device), " GPU", "") + " · " : std::string()) + gb(total);

    const FitAssessment fit = assess(profile, free, chosen.context);
    const double need = need_of(fit);
    const double taken = aside ? 0 : need;
    const double whole = std::max(total, others + taken + extra);
    const auto share = [&](double gib) { return whole > 0 ? std::max(0.0, gib) / whole : 0; };
    if (room.memory.usable()) {
        card.segments.push_back({Segment::Kind::OtherApps, "", share(others)});
        if (!aside) {
            const double weights = std::min(fit.weight_gib, need);
            card.segments.push_back({Segment::Kind::Model, name, share(weights)});
            if (need > weights) card.segments.push_back({Segment::Kind::Context, context_label(chosen.context) + " context", share(need - weights)});
        }
        for (const Loaded* model : beside) {
            if (model->bytes > 0) card.segments.push_back({Segment::Kind::Loaded, model->name, share(model->bytes / kGiB)});
        }
    }

    // The one sentence: what is used and what is free.
    std::string lead = card.state == State::InUse ? (changed ? "If you reload: " : "In use: ")
                       : card.state == State::Loading ? "Loading: "
                       : card.state == State::Loaded ? (changed ? "If you reload: " : "Loaded: ")
                       : in_use ? "If you switch, " + in_use->name + " stops first: " : "If you load it: ";
    if (!room.memory.usable()) {
        card.sentence = "Mason can't read how much memory is free here.";
    } else {
        std::string said = lead;
        if (aside) said += (fit.estimated ? "about " + gb(need) + " of system memory" : "system memory") + " for the model and its context, none on the graphics card. ";
        else if (fit.estimated) said += gb(need) + " for the model and its context, ";
        else said += "at least " + gb(need) + " for the model, ";
        std::vector<std::string> rest;
        for (const Loaded* model : beside) {
            if (model->bytes > 0) rest.push_back(gb(model->bytes / kGiB) + " for " + model->name);
        }
        rest.push_back(gb(others) + " for other apps");
        const double left = total - others - extra - taken;
        if (left >= 0) rest.push_back(gb(left) + " free.");
        else rest.push_back(gb(-left) + (has_gpu ? " spills into system memory." : " more than this computer has free."));
        said += join(rest, ", ");
        if (card.state == State::OtherInUse && in_use && !aside && in_use->bytes > 0) {
            const double together = need + in_use->bytes / kGiB + extra;
            said += std::string(beside.empty() ? " Both" : " All") + " together: " + gb(together) + (together <= total - others ? ", which fits." : has_gpu ? ", which spills." : ", which is too much.");
        }
        card.sentence = said;
    }

    const std::string size = context_label(chosen.context);
    switch (card.state) {
        case State::Loading: break;
        case State::NotLoaded: card.buttons = {{Action::Load, "Load at " + size, true}}; break;
        case State::InUse:
            if (changed) card.buttons.push_back({Action::Reload, "Reload at " + size, true});
            card.buttons.push_back({Action::TestSpeed, "Test speed"});
            card.buttons.push_back({Action::Unload, "Unload"});
            break;
        case State::OtherInUse:
            if (in_use) card.buttons.push_back({Action::Alongside, "Load alongside"});
            card.buttons.push_back({Action::Switch, "Switch to this model", true});
            break;
        case State::Loaded:
            if (changed) card.buttons.push_back({Action::Reload, "Reload at " + size});
            card.buttons.push_back({Action::Unload, "Unload"});
            card.buttons.push_back({Action::Use, "Use this model", true});
            break;
    }
    return card;
}

Fits fits(const MemoryProfile& profile, const MemoryReading& memory) {
    const std::vector<int> sizes = contexts(profile);
    if (!memory.usable()) return {"Checked when it loads", Tone::Muted, 0};
    int best = 0;
    for (int size : sizes) {
        const Fit fit = assess(profile, memory, size).fit;
        if (fit == Fit::Likely || (fit != Fit::TooLarge && started_before(profile, size))) best = size;
    }
    if (best > 0) return {"Up to " + context_label(best), Tone::Good, best};
    const Fit smallest = assess(profile, memory, sizes.front()).fit;
    if (smallest == Fit::Tight) return {"Tight at " + context_label(sizes.front()), Tone::Tight, 0};
    if (smallest == Fit::TooLarge) return {(memory.gpu ? "Spills at " : "Too large at ") + context_label(sizes.front()), Tone::Tight, 0};
    return {"Checked when it loads", Tone::Muted, 0};
}

// ---- what it can do ---------------------------------------------------------------------------------------------

namespace {
/// The file or its server says the model can do something an agent needs: call tools, think or read images.
bool says(const DeclaredAbilities& declared) { return declared.tool_calls.value_or(false) || declared.thinks() || declared.reads_images(); }
}  // namespace

std::vector<Can> can_do(const DeclaredAbilities& declared) {
    if (!says(declared)) return {{"Doesn't say it writes code", false}};
    std::vector<Can> list;
    if (declared.tool_calls.value_or(false)) list.push_back({"Calls tools"});
    else list.push_back({declared.tool_calls ? "Can't call tools" : "Doesn't say it calls tools", false});
    if (declared.thinks()) list.push_back({"Thinks"});
    if (declared.reads_images()) list.push_back({"Reads images"});
    else list.push_back({"Can't read images", false, true});
    return list;
}

std::string reads_images(const DeclaredAbilities& declared) { return declared.reads_images() ? "Yes" : declared.vision.has_value() || says(declared) ? "No" : "Doesn't say"; }

std::string coding_test(const LocalModel& model, const DeclaredAbilities& declared, const std::optional<models_view::TestRecord>& test) {
    if (test) return test->needs_retest() ? "Test again" : models_view::test_tests(*test);
    return model.startable() && says(declared) ? "Not tested" : "Not for code";
}

std::optional<ImageModel> image_model(const std::vector<LocalModel>& models, const std::map<std::string, MemoryProfile>& profiles, const Room& room, const fs::path& home) {
    std::optional<ImageModel> best;
    for (const LocalModel& model : models) {
        const Loaded* loaded = room.find(model.path);
        if (!model.startable() || (loaded && loaded->in_use) || !abilities::known(model, home).reads_images()) continue;
        const auto profile = profiles.find(model.path);
        if (profile == profiles.end()) continue;
        const ImageModel found{model, fits(profile->second, room.free_for(model.path)).context, loaded != nullptr};
        if (!found.loaded && found.context < records::kAgentMinimum) continue;
        const auto rank = [](const ImageModel& item) { return std::tuple(item.loaded, item.context, item.model.bytes); };
        if (!best || rank(found) > rank(*best)) best = found;
    }
    return best;
}

std::string image_ask(const std::string& what, const std::optional<ImageModel>& found) {
    const std::string lead = "So it can't look at " + what + ". ";
    if (!found) return lead + "No model on this computer that reads images fits here.";
    return lead + display_name(found->model) + " can, and it " + (found->loaded ? "is already loaded." : "fits at " + context_label(found->context) + ".");
}

// ---- names ------------------------------------------------------------------------------------------------------

std::string quant(const LocalModel& model, const MemoryProfile* profile) {
    if (model.transformers) return "";
    std::string found = models_view::quant_of(HubBuild{fs::path(model.path).filename().string(), 0, ""});
    if (starts_with(found, "UD-")) found = found.substr(3);
    return found.empty() && profile ? file_type_name(profile->file_type) : found;
}

std::string display_name(const LocalModel& model) {
    std::string name = model.name.substr(model.name.rfind('/') + 1);
    static const std::regex part(R"(-\d{5}-of-\d{5}$)");
    name = std::regex_replace(name, part, "");
    const std::string ending = to_lower(quant(model, nullptr));
    if (!ending.empty() && name.size() > ending.size() && ends_with(to_lower(name), ending)) name.resize(name.size() - ending.size());
    if (ends_with(to_lower(name), "-ud-")) name.resize(name.size() - 4);
    while (name.size() > 1 && (name.back() == '-' || name.back() == '_' || name.back() == '.')) name.pop_back();
    return name.empty() ? model.name : name;
}

}  // namespace mason::model_card
