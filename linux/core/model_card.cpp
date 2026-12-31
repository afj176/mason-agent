#include "model_card.hpp"

#include <algorithm>
#include <cmath>
#include <functional>

#include "engine_devices.hpp"
#include "model_needs.hpp"
#include "rx.hpp"

namespace mason::model_card {

namespace {
std::string gb(double gib) { return gib_text(std::max(0.0, gib)) + " GB"; }

}  // namespace

// ---- settings ---------------------------------------------------------------------------------------------------

Settings settings_of(const sizes::Placement& placed) { return {placed.context, placed.cpu, placed.cache}; }

sizes::Answer answer_of(const Settings& settings) {
    return !settings.cpu && settings.cache.kv != "f16" && !settings.cache.partly() ? sizes::Answer::Pack : sizes::Answer::SystemMemory;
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

Settings placed_again(const LocalModel& model, const std::string& runtime, const Settings& last) {
    const Preferences preferences = Preferences::load();
    if (const auto saved = preferences.setups.find(model.path); saved != preferences.setups.end() && saved->second.by_hand && saved->second.context == last.context) return last;
    const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path));
    const ModelRecord* seen = record ? &*record : nullptr;
    const MemoryProfile profile = read_profile(model);
    const Room room = room_for({recent_memory(std::chrono::seconds(15)), {}, {}}, model, profile, runtime, seen);
    const auto plan = [&](const CachePlan& cache) { return under(model, profile, {0, false, cache}, runtime, room.memory); };
    if (last.context <= 0) return remembered(model, plan, room.memory, preferences, seen);
    return placed(profile.context_declared ? std::min(last.context, profile.max_context) : last.context, answer_of(last), plan, room.memory, seen, !model.transformers);
}

MemoryProfile under(const LocalModel& model, const MemoryProfile& profile, const Settings& settings, const std::string& runtime, const MemoryReading& memory) {
    CachePlan plan = settings.cache;
    if (settings.cpu || model.transformers) {
        plan = {};
        plan.predicts = settings.cache.predicts && !model.transformers;
    }
    MemoryProfile seen = configured(profile, plan);
    // No graphics chip the engine can use: everything runs on the processor.
    seen.on_processor = settings.cpu || !memory.gpu;
    // A build that isn't here brings the engine's figures along, when it was asked (discover::Reader::known).
    if (!model.transformers && !starts_with(model.path, "hf://")) seen.exact = needs::find(model.path, runtime, memory.devices);
    load_fit(seen, fit_file(model, runtime, memory, plan, settings.cpu));
    return seen;
}

/// What a setup keeps off the chip. The prediction layers are no part of what the size needs, on either side.
static double kept_off(const Settings& settings, const std::function<double(const CachePlan&)>& need) {
    if (settings.cpu || !settings.cache.partly()) return 0;
    CachePlan bare = settings.cache;
    bare.predicts = false;
    return std::max(0.0, need({}) - need(bare));
}

Loaded loaded(const std::string& name, const std::string& path, const std::function<MemoryProfile(const Settings&)>& at, const Settings& settings, const MemoryReading& memory,
              const std::string& devices, bool in_use) {
    const auto need = [&](const CachePlan& plan) { return sizes::need_gib(at({settings.context, settings.cpu, plan}), memory, settings.context) * kGiB; };
    const double here = need(settings.cache), moved = kept_off(settings, need);
    Loaded model{name, path, here, in_use, 0, devices};
    if (settings.cpu || !memory.gpu) model.system_bytes = here;
    else model.system_bytes = memory.shared ? here + moved : moved;
    // One memory: what runs on the processor takes it from the chip too.
    if (memory.shared) model.bytes = model.system_bytes;
    else if (settings.cpu && memory.gpu) model.bytes = 0;
    return model;
}

std::optional<double> system_share(const std::function<MemoryProfile(const Settings&)>& at, const Settings& settings, const MemoryReading& memory) {
    const MemoryProfile full = at({settings.context, settings.cpu, {}});
    const bool on_chip = !settings.cpu && memory.gpu;
    if (full.unreadable || full.weight_bytes <= 0 || (on_chip && !memory.usable())) return std::nullopt;
    const double held = loaded("", "", at, settings, memory, "", true).system_bytes;
    if (!on_chip) return held;
    // What the BIOS set aside for the chip is not part of the computer's own memory, and is filled first.
    if (memory.shared) return std::max(0.0, held - memory.aside_free_bytes);
    // Beside the layers kept off a card: the tables llama.cpp never puts on one, and what is more than it has free.
    const double there = sizes::need_gib(at(settings), memory, settings.context) * kGiB;
    return held + (full.tensors ? full.tensors->host : 0) + std::max(0.0, there - memory.free_bytes);
}

// ---- room -------------------------------------------------------------------------------------------------------

/// Whether a loaded model takes the memory on show: one on another card does not.
bool Room::here(const Loaded& model) const {
    if (model.devices.empty() || memory.devices.empty()) return true;
    const std::vector<std::string> mine = split(memory.devices, ',');
    for (const std::string& id : split(model.devices, ',')) {
        if (std::find(mine.begin(), mine.end(), id) != mine.end()) return true;
    }
    return false;
}

double Room::held(const Loaded& model) const {
    if (model.devices.empty() || memory.devices.empty()) return model.bytes;
    const std::vector<std::string> mine = split(memory.devices, ','), its = split(model.devices, ',');
    const auto on = std::count_if(its.begin(), its.end(), [&](const std::string& id) { return std::find(mine.begin(), mine.end(), id) != mine.end(); });
    return model.bytes * static_cast<double>(on) / static_cast<double>(its.size());
}

double Room::other_apps() const {
    double mine = 0;
    for (const Loaded& model : loaded) mine += held(model);
    return std::max(0.0, memory.total_bytes - memory.free_bytes - memory.kept_bytes - mine);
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
        if (model.path != path && here(model) && (stays || !model.in_use)) others.push_back(&model);
    }
    return others;
}

namespace {
/// How much of a loaded model lies in the memory set aside in the BIOS, of which this much is in use. A model on the
/// chip is there first, and only the rest of it is the system's.
double set_aside(const MemoryReading& memory, const Loaded& model, double in_use) {
    const bool on_chip = memory.shared && (!model.devices.empty() || memory.devices.empty());
    return on_chip ? std::clamp(in_use, 0.0, model.system_bytes) : 0;
}
}  // namespace

MemoryReading Room::free_for(const std::string& path) const {
    MemoryReading free = memory;
    // Cards used together keep back 1 GiB for each after the first, also when they were too full for it before.
    const double kept = std::max(memory.kept_bytes, static_cast<double>(std::count(memory.devices.begin(), memory.devices.end(), ',')) * kGiB);
    free.free_bytes = memory.total_bytes - kept - other_apps();
    for (const Loaded* model : beside(path)) free.free_bytes -= held(*model);
    free.free_bytes = std::max(0.0, free.free_bytes);
    if (!memory.gpu) {
        if (memory.system_free_bytes > 0) free.system_free_bytes = free.free_bytes;
        return free;
    }
    // System memory gets back what the models that leave hold of it.
    if (memory.system_free_bytes > 0) {
        const bool stays = find(path) != nullptr;
        for (const Loaded& model : loaded) {
            if (model.path != path && (stays || !model.in_use)) continue;
            const double aside = set_aside(memory, model, memory.aside_total_bytes - free.aside_free_bytes);
            free.aside_free_bytes += aside;
            free.system_free_bytes += model.system_bytes - aside;
        }
        if (memory.system_total_bytes > 0) free.system_free_bytes = std::min(free.system_free_bytes, memory.system_total_bytes);
    }
    return free;
}

Room Room::processor() const {
    if (!memory.gpu) return *this;
    Room system = *this;
    system.memory = memory.processor();
    double aside = memory.aside_total_bytes - memory.aside_free_bytes;
    for (Loaded& model : system.loaded) {
        // The memory set aside for the chip is not in the system's own total.
        const double there = set_aside(memory, model, aside);
        aside -= there;
        model.bytes = model.system_bytes = model.system_bytes - there;
        model.devices.clear();
    }
    return system;
}

Room room_for(const Room& room, const LocalModel& model, const MemoryProfile& profile, const std::string& runtime, const ModelRecord* record, bool as_it_runs) {
    Room own = room;
    if (model.transformers) {
        if (room.memory.python) own.memory = *room.memory.python;
        return own;
    }
    if (const Loaded* loaded = room.find(model.path); as_it_runs && loaded && !loaded->devices.empty()) {
        own.memory = devices::on(room.memory, loaded->devices);
        return own;
    }
    if (!room.memory.gpu || room.memory.cards.size() < 2) return own;
    // The card with the most free now can be one the model it replaces isn't on, so every card is seen as it will be.
    MemoryReading after = room.memory;
    for (MemoryReading& card : after.cards) card = Room{devices::on(room.memory, card.devices), room.loaded, room.connected}.free_for(model.path);
    const MemoryReading& best = *std::min_element(after.cards.begin(), after.cards.end(), [](const MemoryReading& a, const MemoryReading& b) { return a.shared != b.shared ? !a.shared : a.free_bytes > b.free_bytes; });
    own.memory = devices::on(room.memory, best.devices);
    if (best.shared) return own;
    if (const auto all = devices::together(after)) {
        const int floor = std::min(sizes::coding_floor(), profile.context_cap());
        if (sizes::judge(under(model, profile, {}, runtime, best), best, floor, record) == sizes::Verdict::TooBig) own.memory = devices::on(room.memory, all->devices);
    }
    return own;
}

MemoryReading emptied(const Room& room) {
    Room all = room;
    if (all.memory.gpu && !all.memory.shared) all.memory = devices::together(all.memory).value_or(all.memory);
    return all.free_for("");
}

// ---- another build of the same model ----------------------------------------------------------------------------

std::string build_in_use(const std::string& used) { return used + " is in use"; }
std::pair<std::string, std::string> switch_buttons(const std::string& used, const std::string& next) { return {"Switch to " + next, "Keep " + used}; }
std::string keeps_running(const std::string& used, const std::string& next, bool here) {
    return used + " keeps running until you switch." + (here ? " Mason unloads it first, then loads " + next + "." : "");
}
std::string builds_here(int here, const std::optional<int>& all) {
    if (all && *all > 1) return std::to_string(here) + " of " + std::to_string(*all) + (here == 1 ? " builds is" : " builds are") + " on this computer";
    return here > 1 ? std::to_string(here) + " builds are on this computer" : "";
}

// ---- nothing else open ------------------------------------------------------------------------------------------

std::string when(const std::string& label, bool alone) { return replace_all(label, " for this computer", alone ? " with nothing else open" : " right now"); }

std::string free_line(const MemoryReading& free) {
    if (!free.usable()) return "";
    return (free.gpu ? short_device_name(free.device) : "This computer") + ", " + gib_text(free.free_gib()) + " of " + std::to_string(std::llround(free.total_gib())) + " GB free";
}

std::string free_only(const MemoryReading& free, bool kind) {
    return gb(free.free_gib()) + (!kind ? "" : !free.gpu ? " system memory" : free.shared ? " shared memory" : " graphics memory") + " free";
}

std::vector<Hold> apps_hold(const Room& room) {
    std::vector<Hold> all;
    if (room.memory.gpu && room.memory.usable()) {
        Room cards = room;
        if (!cards.memory.shared) cards.memory = devices::together(cards.memory).value_or(cards.memory);
        all.push_back({cards.memory.shared ? "Shared memory" : "Graphics memory", cards.other_apps() / kGiB, cards.memory.total_gib()});
        if (cards.memory.shared) return all;
    }
    const Room system = room.processor();
    if (system.memory.usable()) all.push_back({"System memory", system.other_apps() / kGiB, system.memory.total_gib()});
    return all;
}

std::optional<Notice> engine_notice(const MemoryReading& memory, bool full_speed) {
    if (!memory.chip) return std::nullopt;
    const std::string name = short_device_name(memory.chip->device);
    switch (memory.engine) {
        case MemoryReading::Engine::NoBackend:
            return Notice{"Your engine can't use your " + name, full_speed ? "The Vulkan engine can, and this model would run at full speed." : "The Vulkan engine can. Models would run much faster.", "Get the Vulkan engine",
                          Notice::Fix::GetVulkan};
        case MemoryReading::Engine::NoDevice: return Notice{"Your engine can't see your " + name, "Update its graphics driver, then check again.", "Check again", Notice::Fix::CheckAgain};
        case MemoryReading::Engine::NoDriver: return Notice{"Your engine can't use your " + name, "Install your system's Vulkan driver, then get the Vulkan engine.", "", Notice::Fix::None};
        default: return std::nullopt;
    }
}

Notice reader_notice(const std::string& note, const std::string& update, bool managed) {
    if (!update.empty()) return {note, "llama.cpp " + update + " is out.", "Update llama.cpp", Notice::Fix::UpdateEngine};
    if (!managed) return {note, "", "Release page", Notice::Fix::OpenReleases};
    return {note, "", "", Notice::Fix::None};
}

// ---- the card ---------------------------------------------------------------------------------------------------

static const char* const kTooBig = "Too big for this computer";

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

    const bool has_gpu = room.memory.gpu, shared = has_gpu && room.memory.shared, readable = room.memory.usable();
    // The engine could not be asked, so the card does not claim a chip it may not be able to use.
    const bool unasked = has_gpu && room.memory.engine == MemoryReading::Engine::Unasked;
    // There is a graphics chip here, whether or not the engine can use it: the processor is the slow way then.
    const bool chip_here = has_gpu || room.memory.chip != nullptr;
    const MemoryReading free = room.free_for(path);
    // A model on the processor is shown in the memory it takes: the system's.
    const bool aside = chosen.cpu && has_gpu;
    const Room shown = aside ? room.processor() : room;
    const bool counted = shown.memory.usable();
    const double total = shown.memory.total_gib(), others = shown.other_apps() / kGiB;
    const std::vector<const Loaded*> beside = shown.beside(path);
    double extra = 0;
    for (const Loaded* model : beside) extra += shown.held(*model) / kGiB;
    const std::string device = has_gpu ? short_device_name(room.memory.device) : "";
    const std::string yours = "your " + device;
    const std::string size = context_label(chosen.context);

    // The rules, each from its one function: the best fit, where Mason would place the size chosen, and what was chosen.
    const sizes::Under plan = [&](const CachePlan& cache) { return at({chosen.context, false, cache}); };
    const MemoryProfile full = plan({});
    const MemoryProfile profile = at(chosen);
    const sizes::BestFit best = sizes::best_fit(full, free, record);
    const sizes::Answer answer = answer_of(chosen);
    const sizes::Placement automatic = sizes::place(chosen.context, answer, plan, free, record, gguf);
    const bool split = !chosen.cpu && chosen.cache.partly(), packed = !chosen.cpu && chosen.cache.kv != "f16";
    // Placed by hand in the terminal: something Mason's own placement would not do for this size.
    const bool by_hand = chosen.cpu ? !automatic.cpu
                         : split ? chosen.cache.layers > 0 && (automatic.whole || automatic.unread || packed)
                         : packed ? automatic.pack_kv.empty()
                         : !automatic.whole && !automatic.unread;
    const double need = sizes::need_gib(profile, free, chosen.context);
    const double moved = kept_off(chosen, [&](const CachePlan& cache) { return sizes::need_gib(plan(cache), free, chosen.context); });
    // With shared memory the part on the processor is in the same memory.
    const double taken = shared ? need + moved : need;
    const std::string about = sizes::known(full, chosen.context) ? "" : "About ";
    const bool too_big = automatic.too_big && !by_hand;

    // An engine that can't use the graphics chip is the first thing to put right.
    if (room.memory.chip) {
        const Room chip{*room.memory.chip, {}, {}};
        MemoryProfile there = full;
        there.on_processor = false;
        there.observations.clear();
        card.notice = engine_notice(room.memory, chip.memory.usable() && sizes::judge(there, chip.memory, chosen.context, nullptr) != sizes::Verdict::TooBig);
    }

    // The size in view.
    card.best = chosen.context == best.context && !by_hand && !too_big;
    card.label = too_big ? kTooBig : !card.best ? "Your choice" : best.processor && best.largest ? "Largest that fits in memory" : best.processor || best.partly ? "Suggested for this computer" : "Best fit for this computer";
    if (too_big) card.label_tone = Tone::Over;
    card.headline = too_big ? "Needs " + gb(automatic.needs_gib) : size + " context";
    if (too_big) {
        // What could hold it: the chip's memory and the system's, which are one when they are shared.
        const double room_here = !has_gpu ? free.free_bytes : shared ? free.system_free_bytes + free.aside_free_bytes : free.free_bytes + free.system_free_bytes;
        card.lines.push_back({"This computer has " + gb(room_here / kGiB) + " free for a model", Tone::Tight});
        card.lines.push_back({"It is likely to fail or stop responding if you load it", Tone::Tight});
    } else {
        card.lines.push_back(coding_line(chosen.context, record, profile));
        const std::string hand = ", placed by hand in the terminal";
        if (!readable) card.lines.push_back({"Checked when it loads", Tone::Muted});
        else if (!has_gpu) card.lines.push_back(chip_here ? Line{"Runs on the processor, slowest", Tone::Tight} : Line{"Runs on the processor", Tone::Good});
        else if (chosen.cpu) card.lines.push_back({by_hand ? "Runs on the processor" + hand : "Runs on the processor, slowest", by_hand ? Tone::Muted : Tone::Tight});
        else if (split && by_hand) card.lines.push_back({std::to_string(chosen.cache.layers) + " of " + std::to_string(profile.blocks) + " layers on " + yours + hand, Tone::Muted});
        else if (split) card.lines.push_back({gb(std::max(0.1, moved)) + (shared ? " runs on the processor, slower replies" : " in system memory, slower replies"), Tone::Tight});
        else if (unasked && !by_hand) card.lines.push_back({"Checked when it loads", Tone::Muted});
        else if (packed) card.lines.push_back({by_hand ? "Conversation packed tighter" + hand : "All on " + yours + ", conversation packed tighter", by_hand ? Tone::Muted : Tone::Good});
        else card.lines.push_back(by_hand ? Line{"All on " + yours + hand, Tone::Muted} : Line{"All on " + yours + ", full speed", Tone::Good});
        if (readable && !counted) {
            card.lines.push_back({"About " + gb(need) + " of system memory", Tone::Muted});
        } else if (readable) {
            const double used = others + extra + taken;
            if (shared && split) card.lines.push_back({about + gb(used) + " of shared memory in all", Tone::Tight});
            else card.lines.push_back({about + gib_text(used) + " of " + gb(total) + (!has_gpu || aside ? " system memory" : shared ? " shared memory" : " graphics memory"), used <= total ? Tone::Good : Tone::Tight});
        }
    }

    // The memory bar: other apps, the model, its context, then any other loaded model. Nothing of zero size.
    const double whole = std::max(total, others + taken + extra);
    const auto share = [&](double gib) { return whole > 0 ? std::max(0.0, gib) / whole : 0; };
    const auto worth = [](double gib) { return gib >= 0.05; };
    if (readable && counted) {
        if (worth(others)) card.segments.push_back({Segment::Kind::OtherApps, "", share(others)});
        // The file can be larger than what the chip holds of it: with exact figures the context is what it says it is.
        const MemoryProfile& held = shared && split ? full : profile;
        const auto talk = held.exact ? held.exact->context_bytes(held.plan, held.on_processor, chosen.context, held.blocks) : std::nullopt;
        const double weights = talk ? std::max(0.0, taken - *talk / kGiB) : std::min(weights_at(held, free) / kGiB, taken);
        if (worth(weights)) card.segments.push_back({Segment::Kind::Model, name, share(weights)});
        if (worth(taken - weights)) card.segments.push_back({Segment::Kind::Context, size + " context", share(taken - weights)});
        for (const Loaded* model : beside) {
            if (const double held = shown.held(*model) / kGiB; worth(held)) card.segments.push_back({Segment::Kind::Loaded, model->name, share(held)});
        }
    }

    // The sentence under the bar: only what there is to say, and never zero of anything.
    std::vector<std::string> said;
    if (!readable) {
        said.push_back("Mason can't read how much memory is free here.");
    } else {
        if (shared && !aside && !automatic.whole && !too_big) {
            said.push_back("Your " + device + " can use up to " + gb(total) + " of this computer's memory.");
        } else if (shared && !aside) {
            said.push_back("Your " + device + " shares this computer's memory." + (worth(others) ? " Other apps are using " + gb(others) + " of it." : ""));
        } else if (counted && worth(others)) {
            said.push_back("Other apps are using " + gb(others) + (has_gpu && !aside ? " of graphics memory." : " of system memory."));
        }
        // The models that would be loaded with it: the ones that stay, and the one in use when this loads alongside.
        double with = extra;
        size_t count = beside.size();
        const Loaded* other_loaded = shown.in_use();
        if (card.state == State::OtherInUse && other_loaded && worth(shown.held(*other_loaded) / kGiB)) {
            with += shown.held(*other_loaded) / kGiB;
            count++;
        }
        if (counted && !too_big && count > 0 && worth(with)) {
            const double together = taken + with;
            said.push_back(std::string(count == 1 ? "Both" : "All") + " together: " + gb(together) + (together <= total - others ? ", which fits." : ", which doesn't fit."));
        }
        if (worth(moved) && !shared && !too_big) said.push_back(gb(moved) + " of " + name + " goes to system memory.");
    }
    card.sentence = join(said, " ");

    // The context sizes: every one has the same one line wherever it shows.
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
        if (readable) one.need = (sizes::known(full, tokens) ? "" : "About ") + gb(sizes::need_gib(full, free, tokens));
        const sizes::Verdict verdict = sizes::judge(full, free, tokens, record);
        const bool fits = verdict != sizes::Verdict::TooBig;
        one.best = tokens == best.context;
        one.fits = readable && fits;
        const sizes::Placement where = fits ? sizes::Placement{} : sizes::place(tokens, sizes::Answer::SystemMemory, [&](const CachePlan& cache) { return at({tokens, false, cache}); }, free, record, gguf);
        if (readable && !fits) one.need = (sizes::known(full, tokens) ? "" : "About ") + gb(where.needs_gib);
        // The most the model holds says so when it is on show only for that: not the best fit, nor the size above it.
        const bool most = !ladder.empty() && tokens == ladder.back() && tokens != best.context && (after_best == ladder.end() || *after_best != tokens);
        // Where it would run on the processor, it is judged in system memory: every size still says one thing.
        const bool slow = chip_here && (has_gpu ? where.cpu : true);
        const sizes::Verdict verdict_there = where.cpu && has_gpu ? sizes::judge(sizes::on_processor(at({tokens, true, {}})), free.processor(), tokens, nullptr) : verdict;
        if (where.too_big) one.line = kTooBig, one.tone = Tone::Over;
        else if (tokens == best.context) {
            one.line = best.processor && best.largest ? "Largest that fits" : best.processor || best.partly ? "Suggested" : "Best fit";
            one.tone = !readable ? Tone::Muted : best.whole && !(best.processor && chip_here) ? Tone::Good : Tone::Tight;
        }
        else if (!readable) one.line = "Checked when it loads";
        else if (most) one.line = "Most this model holds", one.tone = fits ? Tone::Muted : Tone::Tight;
        else if (!fits && where.packed) one.line = "Fits, packed tighter", one.tone = Tone::Tight;
        else if (!fits && !where.cpu) one.line = "Slower: " + gb(where.over_gib) + " too big", one.tone = Tone::Tight;
        else if (verdict_there == sizes::Verdict::JustFits) one.line = "Just fits", one.tone = Tone::Tight;
        else if (!sizes::enough_for_coding(tokens, record)) one.line = "Short chats only";
        else if (sizes::started_here(full, tokens, record)) one.line = "Ran here before";
        else if (!sizes::known(full, tokens)) one.line = "Checked when it loads";
        else if (slow) one.line = "Fits, slowest", one.tone = Tone::Tight;
        else one.line = "Fits";
        return one;
    };
    for (int tokens : sizes::chips(ladder, best.context, chosen.context)) card.chips.push_back(chip(tokens));
    for (int tokens : every) card.sizes.push_back(chip(tokens));
    if (ladder.size() > card.chips.size()) card.all_sizes = "All " + std::to_string(ladder.size()) + " context sizes";

    // How should it fit? Only when the chosen size is too big for graphics memory, and there is something to choose:
    // with one answer the placement line has said it.
    if (readable && has_gpu && !automatic.whole && !automatic.too_big && !automatic.no_room && !automatic.pack_kv.empty()) {
        Question question;
        question.title = size + " is " + gb(automatic.over_gib) + " too big for " + (shared ? yours : "this card") + ". How should it fit?";
        const bool layers = automatic.part.has_value();
        question.options.push_back({sizes::Answer::SystemMemory, !layers ? "Run it on the processor" : shared ? "Run " + gb(automatic.split_gib) + " on the processor" : "Put " + gb(automatic.split_gib) + " in system memory",
                                    layers ? "Full accuracy. Replies are slower." : "Full accuracy. The slowest way to run it.", !by_hand && answer == sizes::Answer::SystemMemory});
        question.options.push_back({sizes::Answer::Pack, "Pack the conversation tighter", std::string("Stays on the graphics ") + (shared ? "chip" : "card") + " at full speed. Very long sessions can lose a little accuracy.",
                                    !by_hand && answer == sizes::Answer::Pack});
        card.question = question;
    }
    card.remembers = "Mason places the model for you and remembers your choice for " + name + ".";

    const bool changed = running && !(*running == chosen);
    // Loading one that is too big, or in an engine that wants putting right first, is not what the card suggests.
    const bool suggested = !too_big && !(card.notice && !card.notice->button.empty());
    switch (card.state) {
        case State::Loading: break;
        case State::NotLoaded: card.buttons = {{Action::Load, too_big ? "Load anyway" : "Load model", suggested}}; break;
        case State::InUse:
            if (changed) card.buttons.push_back({Action::Reload, "Reload at " + size, suggested});
            card.buttons.push_back({Action::TestSpeed, "Test speed"});
            card.buttons.push_back({Action::Unload, "Unload"});
            break;
        case State::OtherInUse:
            if (in_use) card.buttons.push_back({Action::Alongside, "Load alongside"});
            card.buttons.push_back({Action::Switch, "Switch to this model", suggested});
            break;
        case State::Loaded:
            if (changed) card.buttons.push_back({Action::Reload, "Reload at " + size});
            card.buttons.push_back({Action::Unload, "Unload"});
            card.buttons.push_back({Action::Use, "Use this model", true});
            break;
    }
    return card;
}

void beside_build(Card& card, const std::string& used, const std::string& next, bool here) {
    const auto [go, keep] = switch_buttons(used, next);
    const auto own = std::find_if(card.buttons.begin(), card.buttons.end(), [](const Button& button) { return button.action == Action::Switch; });
    const bool suggested = own == card.buttons.end() || own->accent;
    card.state_line = build_in_use(used);
    card.best = false;
    if (card.label_tone != Tone::Over) card.label = "Your choice";
    card.sentence = keeps_running(used, next, here);
    card.buttons.clear();
    if (here) card.buttons.push_back({Action::Switch, go, suggested});
    card.buttons.push_back({Action::Keep, keep});
}

Alone beside_open(Card& card, const Card& open) {
    const auto best_of = [](const Card& of) -> const Chip* {
        const auto found = std::find_if(of.sizes.begin(), of.sizes.end(), [](const Chip& chip) { return chip.best; });
        return found == of.sizes.end() ? nullptr : &*found;
    };
    Alone alone;
    const Chip *now = best_of(card), *then = best_of(open);
    if (now && then && then->fits && (then->tokens != now->tokens || !now->fits)) {
        alone.answer = then->label + " context";
        card.label = when(card.label, false);
    }
    alone.differs = !alone.answer.empty();
    for (std::vector<Chip>* group : {&card.chips, &card.sizes}) {
        for (Chip& chip : *group) {
            const bool freed = !chip.best && !chip.fits && std::any_of(open.sizes.begin(), open.sizes.end(), [&](const Chip& other) { return other.tokens == chip.tokens && other.fits; });
            if (!freed) continue;
            alone.differs = true;
            chip.line = kFitsAlone;
            chip.tone = Tone::Muted;
        }
    }
    return alone;
}

Line coding_line(int tokens, const ModelRecord* record, const MemoryProfile& profile) {
    if (profile.squeezed_too_far()) return {kSqueezedTooFar, Tone::Tight};
    return sizes::enough_for_coding(tokens, record) ? Line{"Enough for coding sessions", Tone::Good} : Line{"Small for coding. Short chats only.", Tone::Tight};
}

Fits fits(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record) {
    if (!memory.usable()) return {"Checked when it loads", Tone::Muted, 0};
    const sizes::BestFit best = sizes::most_fit(profile, memory, record);
    // On the processor beside a graphics chip it fits, in the slowest place there is.
    const bool slow = best.processor && (memory.gpu || memory.chip);
    if (best.whole) return {"Up to " + context_label(best.context) + (slow ? ", slowest" : ""), sizes::enough_for_coding(best.context, record) && !slow ? Tone::Good : Tone::Tight, best.context};
    if (best.too_big) return {"Too big for this computer", Tone::Over, 0};
    if (!best.partly) return {"Just fits at " + context_label(best.context), Tone::Tight, best.context};
    return {"Spills at " + context_label(best.context), Tone::Tight, 0};
}

// ---- what it can do ---------------------------------------------------------------------------------------------

namespace {
/// The file or its server says the model can do something an agent needs: call tools, think or read images.
bool says(const DeclaredAbilities& declared) { return declared.tool_calls.value_or(false) || declared.thinks() || declared.reads_images(); }
}  // namespace

std::vector<Can> can_do(const DeclaredAbilities& declared) {
    if (!says(declared)) return {{declared.unreadable ? "Couldn't read what it can do" : "Doesn't say it writes code", false}};
    std::vector<Can> list;
    if (declared.unreadable && !declared.tool_calls) list.push_back({"Couldn't read what it can do", false});
    else if (declared.tool_calls.value_or(false)) list.push_back({"Calls tools"});
    else list.push_back({declared.tool_calls ? "Can't call tools" : "Doesn't say it calls tools", false});
    if (declared.thinks()) list.push_back({"Thinks"});
    if (declared.reads_images()) list.push_back({"Reads images"});
    else list.push_back({"Can't read images", false, true});
    return list;
}

std::string reads_images(const DeclaredAbilities& declared) { return declared.reads_images() ? "Yes" : declared.vision.has_value() || says(declared) ? "No" : declared.unreadable ? "Couldn't read" : "Doesn't say"; }

std::optional<ImageModel> image_model(const std::vector<LocalModel>& models, const std::map<std::string, MemoryProfile>& profiles, const Room& room, const fs::path& home) {
    std::optional<ImageModel> best;
    for (const LocalModel& model : models) {
        const Loaded* loaded = room.find(model.path);
        if (!model.startable() || (loaded && loaded->in_use) || !abilities::known(model, home).reads_images()) continue;
        const auto profile = profiles.find(model.path);
        if (profile == profiles.end()) continue;
        const Room own = room_for(room, model, profile->second, "", nullptr);
        const ImageModel found{model, fits(profile->second, own.free_for(model.path)).context, loaded != nullptr};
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
    static const rx::regex part(R"(-\d{5}-of-\d{5}$)");
    name = rx::regex_replace(name, part, "");
    const std::string ending = to_lower(quant(model, nullptr));
    if (!ending.empty() && name.size() > ending.size() && ends_with(to_lower(name), ending)) name.resize(name.size() - ending.size());
    if (ends_with(to_lower(name), "-ud-")) name.resize(name.size() - 4);
    while (name.size() > 1 && (name.back() == '-' || name.back() == '_' || name.back() == '.')) name.pop_back();
    return name.empty() ? model.name : name;
}

}  // namespace mason::model_card
