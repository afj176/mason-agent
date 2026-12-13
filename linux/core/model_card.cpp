#include "model_card.hpp"

#include <algorithm>
#include <cmath>
#include <regex>

namespace mason::model_card {

namespace {
std::string gb(double gib) { return gib_text(std::max(0.0, gib)) + " GB"; }

}  // namespace

// ---- settings ---------------------------------------------------------------------------------------------------

Settings settings_of(const sizes::Placement& placed) { return {placed.context, placed.cpu, placed.cache}; }

sizes::Answer answer_of(const Settings& settings) {
    return !settings.cpu && settings.cache.kv != "f16" && settings.cache.layers < 0 ? sizes::Answer::Pack : sizes::Answer::SystemMemory;
}

Settings placed(int context, sizes::Answer answer, const sizes::Under& under, const MemoryReading& memory, const ModelRecord* record, bool gguf) {
    return settings_of(sizes::place(context, answer, under, memory, record, gguf));
}

Settings remembered(const LocalModel& model, const sizes::Under& under, const MemoryReading& memory, const Preferences& preferences, const ModelRecord* record) {
    const MemoryProfile profile = under({});
    const bool gguf = !model.transformers;
    if (const auto saved = preferences.setups.find(model.path); saved != preferences.setups.end() && saved->second.context > 0) {
        const int context = profile.context_declared ? std::min(saved->second.context, profile.max_context) : saved->second.context;
        if (saved->second.by_hand) {
            // Placed by hand in the terminal: kept as chosen.
            Settings settings{context, saved->second.cpu, saved->second.cache};
            if (settings.cache.layers > profile.blocks) settings.cache.layers = -1;
            if (settings.cpu || model.transformers) settings.cache = {};
            return settings;
        }
        return placed(context, answer_of({context, saved->second.cpu, saved->second.cache}), under, memory, record, gguf);
    }
    return placed(sizes::best_fit(profile, memory, record).context, sizes::Answer::SystemMemory, under, memory, record, gguf);
}

MemoryProfile under(const LocalModel& model, const MemoryProfile& profile, const Settings& settings, const std::string& runtime, const MemoryReading& memory) {
    const CachePlan plan = settings.cpu || model.transformers ? CachePlan{} : settings.cache;
    MemoryProfile seen = configured(profile, plan);
    load_fit(seen, fit_file(model, runtime, memory, plan, settings.cpu));
    return seen;
}

double loaded_bytes(const MemoryProfile& under, const Settings& settings, const MemoryReading& memory) {
    if (settings.cpu && memory.gpu) return 0;
    return sizes::need_gib(under, memory, settings.context) * kGiB;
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

static const char* const kTooBig = "Too big for this computer's memory";

Card card(const std::string& name, const std::string& path, const Settings& chosen, const std::function<MemoryProfile(const Settings&)>& at,
          const std::optional<Settings>& running, bool loading, const Room& room, const ModelRecord* record, bool gguf) {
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

    const bool has_gpu = room.memory.gpu, readable = room.memory.usable();
    const MemoryReading free = room.free_for(path);
    const double total = room.memory.total_gib(), others = room.other_apps() / kGiB;
    const std::vector<const Loaded*> beside = room.beside(path);
    double extra = 0;
    for (const Loaded* model : beside) extra += model->bytes / kGiB;
    const std::string device = replace_all(short_device_name(room.memory.device), " GPU", "");
    const std::string size = context_label(chosen.context);

    // The rules, each from its one function: the best fit, where Mason would place the size chosen, and what was chosen.
    const sizes::Under plan = [&](const CachePlan& cache) { return at({chosen.context, false, cache}); };
    const MemoryProfile full = plan({});
    const MemoryProfile profile = at(chosen);
    const sizes::BestFit best = sizes::best_fit(full, free, record);
    const sizes::Answer answer = answer_of(chosen);
    const sizes::Placement automatic = sizes::place(chosen.context, answer, plan, free, record, gguf);
    const bool split = !chosen.cpu && chosen.cache.layers > 0, packed = !chosen.cpu && chosen.cache.kv != "f16";
    // Placed by hand in the terminal: something Mason's own placement would not do for this size.
    const bool by_hand = chosen.cpu ? !automatic.cpu
                         : split ? automatic.whole || automatic.unread || packed
                         : packed ? automatic.pack_kv.empty()
                         : !automatic.whole && !automatic.unread;
    // Beside a graphics card, a model on the processor takes none of the memory on show.
    const bool aside = chosen.cpu && has_gpu;
    const double all = sizes::need_gib(full, free, chosen.context), need = sizes::need_gib(profile, free, chosen.context);
    const double taken = aside ? 0 : need;
    const double moved = split ? std::max(0.0, all - need) : 0;
    const std::string about = full.estimated() ? "" : "About ";

    // The size in view.
    card.best = chosen.context == best.context && !by_hand;
    card.label = card.best ? "Best fit for this computer" : "Your choice";
    card.headline = size + " context";
    card.lines.push_back(sizes::enough_for_coding(chosen.context, record) ? Line{"Enough for coding sessions", Tone::Good} : Line{"Small for coding. Short chats only.", Tone::Tight});
    const std::string hand = ", placed by hand in the terminal";
    if (!readable) card.lines.push_back({"Checked when it loads", Tone::Muted});
    else if (automatic.too_big && !by_hand) card.lines.push_back({kTooBig, Tone::Over});
    else if (!has_gpu) card.lines.push_back({"Runs on the processor", Tone::Good});
    else if (chosen.cpu) card.lines.push_back({by_hand ? "Runs on the processor" + hand : "Runs on the processor, slowest", by_hand ? Tone::Muted : Tone::Tight});
    else if (split && by_hand) card.lines.push_back({std::to_string(chosen.cache.layers) + " of " + std::to_string(profile.blocks) + " layers on your " + device + hand, Tone::Muted});
    else if (split) card.lines.push_back({gb(std::max(0.1, moved)) + " in system memory, slower replies", Tone::Tight});
    else if (packed) card.lines.push_back({by_hand ? "Conversation packed tighter" + hand : "All on your " + device + ", conversation packed tighter", by_hand ? Tone::Muted : Tone::Good});
    else card.lines.push_back(by_hand ? Line{"All on your " + device + hand, Tone::Muted} : Line{"All on your " + device + ", full speed", Tone::Good});
    if (readable) {
        if (aside) card.lines.push_back({"About " + gb(all) + " of system memory", Tone::Muted});
        else {
            const double used = others + extra + taken;
            card.lines.push_back({about + gib_text(used) + " of " + gb(total) + (has_gpu ? " graphics memory" : " system memory"), used <= total ? Tone::Good : Tone::Tight});
        }
    }

    // The memory bar: other apps, the model, its context, then any other loaded model. Nothing of zero size.
    const double whole = std::max(total, others + taken + extra);
    const auto share = [&](double gib) { return whole > 0 ? std::max(0.0, gib) / whole : 0; };
    const auto worth = [](double gib) { return gib >= 0.05; };
    if (readable) {
        if (worth(others)) card.segments.push_back({Segment::Kind::OtherApps, "", share(others)});
        if (!aside) {
            const double weights = std::min(profile.weight_bytes / kGiB, need);
            if (worth(weights)) card.segments.push_back({Segment::Kind::Model, name, share(weights)});
            if (worth(need - weights)) card.segments.push_back({Segment::Kind::Context, size + " context", share(need - weights)});
        }
        for (const Loaded* model : beside) {
            if (worth(model->bytes / kGiB)) card.segments.push_back({Segment::Kind::Loaded, model->name, share(model->bytes / kGiB)});
        }
    }

    // The sentence under the bar: only what there is to say, and never zero of anything.
    std::vector<std::string> said;
    if (!readable) {
        said.push_back("Mason can't read how much memory is free here.");
    } else {
        if (has_gpu && worth(others)) said.push_back("Other apps are using " + gb(others) + " of graphics memory.");
        // The models that would be loaded with it: the ones that stay, and the one in use when this loads alongside.
        double with = extra;
        size_t count = beside.size();
        if (card.state == State::OtherInUse && in_use && worth(in_use->bytes / kGiB)) {
            with += in_use->bytes / kGiB;
            count++;
        }
        if (!aside && count > 0 && worth(with)) {
            const double together = need + with;
            said.push_back(std::string(count == 1 ? "Both" : "All") + " together: " + gb(together) + (together <= total - others ? ", which fits." : ", which doesn't fit."));
        }
        if (worth(moved)) said.push_back(gb(moved) + " of " + name + " goes to system memory.");
    }
    card.sentence = join(said, " ");

    // Other sizes: every size has the same one line wherever it shows.
    card.floor_note = "Coding sessions need " + context_label(sizes::coding_floor()) + " or more";
    const std::vector<int> ladder = ladder_steps(full);
    std::vector<int> every = ladder;
    if (std::find(every.begin(), every.end(), chosen.context) == every.end()) {
        every.push_back(chosen.context);
        std::sort(every.begin(), every.end());
    }
    const auto after_best = std::upper_bound(ladder.begin(), ladder.end(), best.context);
    const auto chip = [&](int tokens) {
        Chip one;
        one.tokens = tokens;
        one.label = context_label(tokens);
        one.chosen = tokens == chosen.context;
        if (readable) one.need = about + gb(sizes::need_gib(full, free, tokens));
        const sizes::Verdict verdict = sizes::judge(full, free, tokens, record);
        const bool fits = verdict != sizes::Verdict::TooBig;
        const sizes::Placement where = fits ? sizes::Placement{} : sizes::place(tokens, sizes::Answer::SystemMemory, [&](const CachePlan& cache) { return at({tokens, false, cache}); }, free, record, gguf);
        // The most the model holds says so when it is on show only for that: not the best fit, nor the size above it.
        const bool most = !ladder.empty() && tokens == ladder.back() && tokens != best.context && (after_best == ladder.end() || *after_best != tokens);
        if (tokens == best.context) one.line = "Best fit", one.tone = best.whole ? Tone::Good : readable ? Tone::Tight : Tone::Muted;
        else if (!readable) one.line = "Checked when it loads";
        else if (where.too_big) one.line = "Too big for this computer", one.tone = Tone::Over;
        else if (most) one.line = "Most this model holds", one.tone = fits ? Tone::Muted : Tone::Tight;
        else if (!fits) one.line = (has_gpu ? "Slower: " : "") + gb(where.over_gib) + " too big", one.tone = Tone::Tight;
        else if (verdict == sizes::Verdict::JustFits) one.line = "Just fits", one.tone = Tone::Tight;
        else if (!sizes::enough_for_coding(tokens, record)) one.line = "Short chats only";
        else if (sizes::started_here(full, tokens, record)) one.line = "Ran here before";
        else one.line = full.estimated() ? "Fits" : "Checked when it loads";
        return one;
    };
    for (int tokens : sizes::chips(ladder, best.context, chosen.context)) card.chips.push_back(chip(tokens));
    for (int tokens : every) card.sizes.push_back(chip(tokens));
    if (ladder.size() > card.chips.size()) card.all_sizes = "All " + std::to_string(ladder.size()) + " sizes";

    // How should it fit? Only when the chosen size is too big for graphics memory.
    if (readable && has_gpu && !automatic.whole && !automatic.too_big) {
        Question question;
        question.title = size + " is " + gb(automatic.over_gib) + " too big for this card. How should it fit?";
        const bool layers = automatic.split_layers > 0;
        if (!automatic.no_room) question.options.push_back({sizes::Answer::SystemMemory, layers ? "Put " + gb(automatic.split_gib) + " in system memory" : "Run it on the processor",
                                    layers ? "Full accuracy. Replies are slower." : "Full accuracy. The slowest way to run it.", !by_hand && answer == sizes::Answer::SystemMemory});
        if (!automatic.pack_kv.empty()) {
            question.options.push_back({sizes::Answer::Pack, "Pack the conversation tighter", "Stays on the graphics card at full speed. Very long sessions can lose a little accuracy.",
                                        !by_hand && answer == sizes::Answer::Pack});
        }
        card.question = question;
    }
    card.remembers = "Mason places the model for you and remembers your choice for " + name + ".";

    const bool changed = running && !(*running == chosen);
    switch (card.state) {
        case State::Loading: break;
        case State::NotLoaded: card.buttons = {{Action::Load, "Load model", true}}; break;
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

Fits fits(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record) {
    if (!memory.usable()) return {"Checked when it loads", Tone::Muted, 0};
    const sizes::BestFit best = sizes::best_fit(profile, memory, record);
    if (best.whole) return {"Up to " + context_label(best.context), sizes::enough_for_coding(best.context, record) ? Tone::Good : Tone::Tight, best.context};
    if (sizes::judge(profile, memory, best.context, record) == sizes::Verdict::JustFits) return {"Just fits at " + context_label(best.context), Tone::Tight, best.context};
    return {(memory.gpu ? "Spills at " : "Too large at ") + context_label(best.context), Tone::Tight, 0};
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
        if (!found.loaded && (found.context <= 0 || !sizes::enough_for_coding(found.context, nullptr))) continue;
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
