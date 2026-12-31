#include "model_sizes.hpp"

#include <algorithm>
#include <cmath>

#include "agent.hpp"
#include "saved_prompts.hpp"

namespace mason::sizes {

namespace {

const ContextRecord* record_at(const ModelRecord* record, int tokens) {
    if (!record) return nullptr;
    const auto found = record->contexts.find(tokens);
    return found == record->contexts.end() ? nullptr : &found->second;
}

/// One size judged by itself: the estimate from the file, or the rough one from its size, and the record.
Verdict alone(const MemoryProfile& profile, const MemoryReading& memory, int tokens, const ModelRecord* record) {
    const FitAssessment fit = assess(profile, memory, tokens);
    if (fit.fit == Fit::TooLarge) return Verdict::TooBig;
    if (started_here(profile, tokens, record)) return Verdict::Fits;
    if (const ContextRecord* at = record_at(record, tokens); at && at->start_failures > 0) return Verdict::TooBig;
    const double low = fit.estimated ? fit.low_gib : rough_need(fit.weight_gib * kGiB, fit.tokens) / kGiB, high = fit.estimated ? fit.high_gib : low;
    return high + fit.spare_gib <= fit.free_gib ? Verdict::Fits : low <= fit.free_gib ? Verdict::JustFits : Verdict::TooBig;
}

/// How far apart two sizes are on a ladder that doubles.
double apart(int a, int b) { return std::abs(std::log2(static_cast<double>(std::max(a, 1))) - std::log2(static_cast<double>(std::max(b, 1)))); }

}  // namespace

// ---- the coding floor -------------------------------------------------------------------------------------------

int instructions_tokens() { return Agent::instructions_tokens(); }

int coding_floor(int instructions) {
    const int64_t wanted = static_cast<int64_t>(std::max(instructions, 0)) * 4;
    int64_t floor = kSmallestContext;
    while (floor < wanted && floor < INT32_MAX / 2) floor *= 2;
    return static_cast<int>(floor);
}

int coding_floor() {
    static const int floor = coding_floor(instructions_tokens());
    return floor;
}

bool enough_for_coding(int tokens, const ModelRecord* record) {
    if (const ContextRecord* at = record_at(record, tokens); at && at->runs > 0) {
        if (at->ran_out_of_room * 2 > at->runs) return false;
        if (at->runs > at->ran_out_of_room) return true;
    }
    return tokens >= coding_floor();
}

// ---- what fits --------------------------------------------------------------------------------------------------

double need_gib(const MemoryProfile& profile, const MemoryReading& memory, int tokens) {
    const FitAssessment fit = assess(profile, memory, tokens);
    return fit.estimated ? fit.low_gib : rough_need(fit.weight_gib * kGiB, fit.tokens) / kGiB;
}

bool known(const MemoryProfile& profile, int tokens) { return assess(profile, {}, tokens).estimated; }

bool started_here(const MemoryProfile& profile, int tokens, const ModelRecord* record) {
    if (const auto seen = profile.observations.find(tokens); seen != profile.observations.end() && !seen->second.empty()) return true;
    // The record does not say which settings a start used, so it speaks only for a profile not narrowed to settings.
    const ContextRecord* at = profile.scoped ? nullptr : record_at(record, tokens);
    return at && (at->starts > 0 || at->runs > 0);
}

Verdict judge(const MemoryProfile& profile, const MemoryReading& memory, int tokens, const ModelRecord* record) {
    if (!memory.usable()) return Verdict::Unread;
    Verdict verdict = alone(profile, memory, tokens, record);
    if (verdict == Verdict::Fits) return verdict;
    // Fit never goes backwards: a size is never tighter than a larger one.
    std::vector<int> larger = ladder_steps(profile);
    for (const auto& [size, seen] : profile.observations) larger.push_back(size);
    if (record) {
        for (const auto& [size, at] : record->contexts) larger.push_back(size);
    }
    for (int size : larger) {
        if (size <= tokens || size > profile.context_cap()) continue;
        const Verdict other = alone(profile, memory, size, record);
        if (other == Verdict::Fits) return other;
        if (other == Verdict::JustFits) verdict = other;
    }
    return verdict;
}

bool sits_wholly(const MemoryProfile& profile, const MemoryReading& memory, int tokens, const ModelRecord* record) {
    return judge(profile, memory, tokens, record) == Verdict::Fits;
}

MemoryProfile on_processor(MemoryProfile profile) {
    // Starts seen on the graphics chip say nothing about the processor.
    if (!profile.on_processor) profile.observations.clear();
    profile.on_processor = true;
    return profile;
}

namespace {
/// The rule for the size Mason picks, in the memory given. `most` is false when a larger size is known to fit elsewhere.
BestFit fit_in(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record, bool most) {
    const int cap = profile.context_cap(), floor = std::min(coding_floor(), cap);
    std::vector<int> sizes = ladder_steps(profile);
    if (record) {
        for (const auto& [tokens, at] : record->contexts) {
            if (tokens > 0 && tokens <= cap && std::find(sizes.begin(), sizes.end(), tokens) == sizes.end()) sizes.push_back(tokens);
        }
    }
    std::sort(sizes.rbegin(), sizes.rend());
    const auto enough = std::find_if(sizes.rbegin(), sizes.rend(), [&](int size) { return enough_for_coding(size, record); });
    const int least = enough == sizes.rend() ? 0 : *enough;
    BestFit best;
    // A size that fits there with no reserve left. It is the largest only when no other one does the same.
    const auto just_fits = [&](const MemoryProfile& needs, const MemoryReading& where, const ModelRecord* judged, int size, const std::string& name) {
        if (judge(needs, where, size, judged) != Verdict::JustFits) return false;
        best.context = size;
        best.why = "just fits " + name;
        best.largest = most && std::none_of(sizes.begin(), sizes.end(), [&](int other) { return other > size && judge(needs, where, other, judged) == Verdict::JustFits; });
        return true;
    };
    // The largest that is enough for coding and sits wholly there; with none, the smallest that is enough for coding, when
    // that just fits; with none of those, the largest that sits wholly. `judged` is the record as far as it speaks for this
    // place.
    const auto largest = [&](const MemoryProfile& needs, const MemoryReading& where, const ModelRecord* judged, const std::string& name) {
        for (const bool coding : {true, false}) {
            best.largest = most;
            for (int size : sizes) {
                if (!sits_wholly(needs, where, size, judged)) continue;
                if (coding && !enough_for_coding(size, record)) {
                    best.largest = false;
                    continue;
                }
                best.context = size;
                best.whole = true;
                best.why = started_here(needs, size, judged) ? "ran here before" : !assess(needs, where, size).estimated ? "memory is measured when it loads"
                           : best.largest ? "largest that fits " + name : "fits " + name + " with room to spare";
                return true;
            }
            if (coding && least > 0 && just_fits(needs, where, judged, least, name)) return true;
        }
        return false;
    };
    const auto on_chip = [&](int size) {
        return place(size, Answer::SystemMemory, [&](const CachePlan& plan) {
            MemoryProfile part = configured(profile, plan);
            if (plan != CachePlan{}) part.observations.clear();
            return part;
        }, memory, record, profile.blocks > 0);
    };
    const std::string chip = memory.shared ? "graphics chip" : "graphics card";
    // A size that is placed on the chip, wholly or in part.
    const auto placed_there = [&](const Placement& placed) {
        best.context = placed.context;
        best.partly = !placed.whole;
        best.why = placed.whole ? "just fits the " + chip : placed.packed ? "fits the " + chip + " with the conversation packed tighter"
                   : "too big for the " + chip + (memory.shared ? ", so part runs on the processor" : ", so part goes to system memory");
    };
    best.context = floor;
    if (!memory.usable()) {
        best.why = "memory is measured when it loads";
        return best;
    }
    if (memory.gpu) {
        if (largest(profile, memory, record, memory.shared ? "the graphics chip" : "the graphics card")) return best;
        if (just_fits(profile, memory, record, floor, "the " + chip)) return best;
        const Placement placed = on_chip(floor);
        if (!placed.too_big && (!placed.cpu || !memory.processor().usable())) {
            placed_there(placed);
            best.processor = placed.cpu;
            return best;
        }
        if (!placed.cpu) {
            // The coding floor is too big for the computer: the largest smaller size that isn't, for short chats.
            for (int size : sizes) {
                if (size >= floor) continue;
                const Placement smaller = on_chip(size);
                if (smaller.too_big) continue;
                placed_there(smaller);
                best.processor = smaller.cpu;
                return best;
            }
            best.partly = best.too_big = true;
            best.why = "more than the memory free now";
            return best;
        }
    }
    // On the processor. What failed to start on the graphics chip may well fit here.
    best.processor = true;
    const MemoryProfile needs = memory.gpu ? on_processor(profile) : profile;
    const MemoryReading system = memory.processor();
    const ModelRecord* judged = memory.gpu ? nullptr : record;
    if (largest(needs, system, judged, "in system memory")) return best;
    for (int size : sizes) {
        // The coding floor, else the largest smaller size that isn't too big. A smaller one can still go partly on the chip.
        if (size > floor) continue;
        if (just_fits(needs, system, judged, size, "in system memory")) return best;
        if (const Placement smaller = memory.gpu && size < floor ? on_chip(size) : Placement{}; memory.gpu && size < floor && !smaller.cpu && !smaller.too_big) {
            best.processor = false;
            placed_there(smaller);
            return best;
        }
    }
    best.too_big = true;
    best.why = "more than the system memory free now";
    return best;
}
}  // namespace

BestFit most_fit(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record) { return fit_in(profile, memory, record, true); }

BestFit best_fit(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record) {
    const BestFit most = most_fit(profile, memory, record);
    // The prompts a model's server keeps are optional and the model comes first (docs/design/review-fixes.md §21): they
    // make no size too big, but one that is enough for coding and leaves them room comes before a larger one that doesn't.
    const std::optional<MemoryReading> less = most.whole ? saved_prompts::leaving_room(memory) : std::nullopt;
    if (!less) return most;
    const BestFit roomy = fit_in(profile, *less, record, false);
    return roomy.whole && roomy.processor == most.processor && roomy.context < most.context && enough_for_coding(roomy.context, record) ? roomy : most;
}

// ---- the chips --------------------------------------------------------------------------------------------------

std::vector<int> chips(const std::vector<int>& sizes, int best, int chosen) {
    std::vector<int> all = sizes;
    if (best > 0) all.push_back(best);
    std::sort(all.begin(), all.end());
    all.erase(std::unique(all.begin(), all.end()), all.end());
    std::vector<int> picked;
    const auto has = [&](int size) { return std::find(picked.begin(), picked.end(), size) != picked.end(); };
    const auto add = [&](int size) {
        if (size > 0 && !has(size)) picked.push_back(size);
    };
    if (!all.empty()) {
        if (best <= 0) best = all.back();
        const auto at = std::find(all.begin(), all.end(), best);
        add(best);
        if (at != all.begin()) add(*(at - 1));
        if (at + 1 != all.end()) add(*(at + 1));
        add(all.back());
        // The nearest remaining sizes fill in.
        while (picked.size() < std::min(kChips, all.size())) {
            int nearest = 0;
            for (int size : all) {
                if (!has(size) && (nearest == 0 || apart(size, best) < apart(nearest, best))) nearest = size;
            }
            add(nearest);
        }
    }
    if (chosen > 0 && !has(chosen)) {
        // It takes the place of the neighbour nearest to it; the best fit and the most the model holds stay.
        int* nearest = nullptr;
        for (int& size : picked) {
            const bool kept = size == best || (!all.empty() && size == all.back());
            if (!kept && (!nearest || apart(size, chosen) < apart(*nearest, chosen))) nearest = &size;
        }
        if (picked.size() < kChips || !nearest) picked.push_back(chosen);
        else *nearest = chosen;
    }
    std::sort(picked.begin(), picked.end());
    return picked;
}

// ---- a custom size ----------------------------------------------------------------------------------------------

CustomSize custom_size(const std::string& text, const MemoryProfile& profile, const std::string& name) {
    const std::optional<int> tokens = parse_context_size(text);
    if (!tokens) return {std::nullopt, "Type a size such as 48k, 200000 or 1m."};
    // A typed size that reads the same as the declared one means the declared one: "1m" on a model that holds 1,000,000.
    if (profile.context_declared && context_label(*tokens) == context_label(profile.max_context)) return {profile.max_context, ""};
    if (profile.context_declared && *tokens > profile.max_context) {
        return {std::nullopt, name + " holds up to " + context_label(profile.max_context) + "."};
    }
    return {tokens, ""};
}

// ---- placement --------------------------------------------------------------------------------------------------

namespace {
/// The least that does, of something that does better the more there is of it; one more than `most` when nothing does.
int least(int most, const std::function<bool(int)>& does) {
    int low = 1, high = most + 1;
    while (low < high) {
        const int middle = low + (high - low) / 2;
        if (does(middle)) high = middle;
        else low = middle + 1;
    }
    return low;
}

/// The part of a model that stays on the card when it doesn't fit whole. The prediction layers make up for the little more
/// that goes to make room for them.
std::optional<CachePlan> part_of(const MemoryProfile& full, const MemoryReading& memory, const std::function<bool(const CachePlan&)>& fits) {
    if (!full.splits) return std::nullopt;
    const std::vector<bool> ways = full.prediction && memory.options.predicts ? std::vector<bool>{true, false} : std::vector<bool>{false};
    // Several cards share the layers by themselves, and a chip in the computer's own memory gains no room by this.
    if (memory.options.experts_out && !memory.shared && memory.devices.find(',') == std::string::npos && full.tensors && !full.tensors->experts.empty()) {
        for (const bool ahead : ways) {
            const int most = full.blocks - (!ahead && full.prediction ? full.prediction->layers : 0);
            const int out = least(most, [&](int n) { return fits({"f16", -1, n, ahead}); });
            if (out <= most) return CachePlan{"f16", -1, out, ahead};
        }
    }
    for (const bool ahead : ways) {
        const int gone = least(full.blocks - 1, [&](int n) { return fits({"f16", full.blocks - n, 0, ahead}); });
        if (gone < full.blocks) return CachePlan{"f16", full.blocks - gone, 0, ahead};
    }
    return std::nullopt;
}
}  // namespace

CachePlan predicting(CachePlan plan, bool cpu, int context, const Under& under, const MemoryReading& memory) {
    plan.predicts = false;
    if (!memory.options.predicts || !memory.usable() || !under({}).prediction) return plan;
    cpu = cpu || !memory.gpu;
    CachePlan with = cpu ? CachePlan{} : plan;
    with.predicts = true;
    const FitAssessment fit = assess(cpu ? on_processor(under(with)) : under(with), cpu ? memory.processor() : memory, context);
    plan.predicts = fit.estimated && (!cpu && plan.partly() ? fit.low_gib <= fit.free_gib : fit.fit == Fit::Likely);
    return plan;
}

Placement place(int context, Answer answer, const Under& under, const MemoryReading& memory, const ModelRecord* record, bool gguf) {
    Placement placed;
    placed.context = context;
    const MemoryProfile full = under({});
    const Verdict verdict = judge(full, memory, context, record);
    placed.needs_gib = need_gib(full, memory, context);
    if (!memory.usable()) {
        placed.unread = true;
        return placed;
    }
    if (!memory.gpu) {
        placed.cpu = placed.processor = true;
        placed.cache = predicting({}, true, context, under, memory);
        placed.just = verdict == Verdict::JustFits;
        if (verdict == Verdict::TooBig) {
            placed.whole = false;
            placed.too_big = true;
            placed.over_gib = std::max(0.1, placed.needs_gib - memory.free_gib());
        }
        return placed;
    }
    // A size that just fits loads wholly on the card with no question; a failed start steps down.
    if (verdict != Verdict::TooBig) {
        placed.cache = predicting({}, false, context, under, memory);
        placed.just = verdict == Verdict::JustFits;
        return placed;
    }
    placed.whole = false;
    const double all = placed.needs_gib;
    // On the processor it also needs the tables that take nothing from a card with its own memory.
    const double elsewhere = need_gib(on_processor(full), memory.processor(), context);
    if (gguf) {
        for (const char* kv : {"q8_0", "q4_0"}) {
            if (sits_wholly(under({kv, -1}), memory, context, nullptr)) {
                placed.pack_kv = kv;
                break;
            }
        }
        placed.part = part_of(full, memory, [&](const CachePlan& plan) { return sits_wholly(under(plan), memory, context, nullptr); });
    }
    // One number: what really leaves the graphics chip, for the question, its answer, the line and the sentence.
    // The prediction layers are no part of what the size needs, on either side.
    if (placed.part) {
        CachePlan bare = *placed.part;
        bare.predicts = false;
        placed.split_gib = std::max(0.1, all - need_gib(under(bare), memory, context));
    } else {
        placed.split_gib = elsewhere;
    }
    placed.over_gib = placed.split_gib;
    // System memory is checked too, once. With a card's own memory, the part that leaves the card has to fit in what is
    // free there, beside the tables that are always there. With shared memory the whole model does, beside what is set aside for the chip.
    const bool splits = placed.part.has_value();
    const double tables = memory.shared || !full.tensors ? 0 : full.tensors->host / kGiB;
    const double needed = !splits ? elsewhere : memory.shared ? all : placed.split_gib + tables;
    const double room = memory.system_free_bytes + (memory.shared && splits ? memory.aside_free_bytes : 0);
    placed.no_room = memory.system_free_bytes > 0 && needed * kGiB > room;
    if ((answer == Answer::Pack || placed.no_room) && !placed.pack_kv.empty()) {
        placed.cache = predicting({placed.pack_kv}, false, context, under, memory);
        placed.packed = true;
    } else if (splits) {
        placed.cache = *placed.part;
        placed.moved_gib = placed.split_gib;
        placed.needs_gib = all + tables;
        placed.too_big = placed.no_room;
    } else {
        placed.cpu = placed.processor = true;
        placed.cache = predicting({}, true, context, under, memory);
        placed.moved_gib = placed.needs_gib = elsewhere;
        placed.too_big = placed.no_room;
    }
    return placed;
}

// ---- the lists' marks -------------------------------------------------------------------------------------------

FitSummary summarize_fit(const LocalModel& model, const MemoryProfile& profile, const MemoryReading& memory) {
    const std::string role = model.role();
    if (role == "projector") return {{{"─", Tone::Muted}}, "vision companion"};
    if (!memory.usable()) return {{{"?", Tone::Muted}}, "waiting for a memory reading"};
    if (role == "embeddings" || role == "reranker") {
        const double spare = std::max(0.5, memory.total_gib() * 0.05), weights = weights_at(profile, memory) / kGiB;
        if (weights + spare <= memory.free_gib()) return {{{"●", Tone::Good}}, "fits"};
        return {{{"✕", Tone::Over}}, "weights alone exceed free memory"};
    }
    if (assess(profile, memory, kSmallestContext).lower_bound) return {{{"✕", Tone::Over}}, "weights alone exceed free memory"};
    const BestFit best = most_fit(profile, memory, nullptr);
    const std::vector<int> steps = chips(ladder_steps(profile), best.context);
    if (best.too_big) {
        // All it needs where it would go, with the tables in system memory.
        const double needs = best.processor && memory.gpu ? need_gib(on_processor(profile), memory.processor(), best.context)
                                                          : need_gib(profile, memory, best.context) + (memory.gpu && !memory.shared && profile.tensors ? profile.tensors->host / kGiB : 0);
        return {{{"✕", Tone::Over}}, "too big for this computer · needs " + gib_text(needs) + " GB"};
    }
    // On the processor every size is judged in system memory, where it would run.
    const bool aside = best.processor && memory.gpu && memory.processor().usable();
    const MemoryReading where = aside ? memory.processor() : memory;
    const MemoryProfile needs = aside ? on_processor(profile) : profile;
    FitSummary summary;
    int just = 0;
    for (int step : steps) {
        const Verdict verdict = judge(needs, where, step, nullptr);
        summary.marks.push_back({verdict == Verdict::Fits ? "●" : verdict == Verdict::JustFits ? "◐" : "○", verdict == Verdict::Fits ? Tone::Good : verdict == Verdict::JustFits ? Tone::Tight : Tone::Muted});
        if (verdict == Verdict::JustFits) just = step;
    }
    summary.note = best.partly ? "spills at " + context_label(best.context) : best.whole ? "up to " + context_label(best.context) + (aside || memory.engine >= MemoryReading::Engine::NoBackend ? ", slowest" : "") : "just fits at " + context_label(just);
    return summary;
}

}  // namespace mason::sizes
