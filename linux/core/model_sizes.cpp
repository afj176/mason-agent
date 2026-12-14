#include "model_sizes.hpp"

#include <algorithm>
#include <cmath>

#include "agent.hpp"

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
    const double low = fit.estimated ? fit.low_gib : rough_need(profile.weight_bytes, fit.tokens) / kGiB, high = fit.estimated ? fit.high_gib : low;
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
    return fit.estimated ? fit.low_gib : rough_need(profile.weight_bytes, fit.tokens) / kGiB;
}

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

BestFit best_fit(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record) {
    const int cap = profile.context_cap();
    std::vector<int> sizes = ladder_steps(profile);
    if (record) {
        for (const auto& [tokens, at] : record->contexts) {
            if (tokens > 0 && tokens <= cap && std::find(sizes.begin(), sizes.end(), tokens) == sizes.end()) sizes.push_back(tokens);
        }
    }
    std::sort(sizes.rbegin(), sizes.rend());
    BestFit best;
    best.processor = memory.usable() && !memory.gpu;
    const std::string where = best.processor ? "in system memory" : "the graphics card";
    const auto found = [&](int size) {
        best.context = size;
        best.whole = true;
        best.why = started_here(profile, size, record) ? "ran here before" : !profile.estimated() ? "memory is measured when it loads" : "largest that fits " + where;
        return best;
    };
    for (int size : sizes) {
        if (enough_for_coding(size, record) && sits_wholly(profile, memory, size, record)) return found(size);
    }
    for (int size : sizes) {
        if (sits_wholly(profile, memory, size, record)) return found(size);
    }
    best.context = std::min(coding_floor(), cap);
    if (judge(profile, memory, best.context, record) == Verdict::JustFits) {
        best.why = best.processor ? "just fits in system memory" : "just fits the graphics card";
        return best;
    }
    best.why = !memory.usable() ? "memory is measured when it loads" : best.processor ? "more than the system memory free now" : "too big for the graphics card, so part goes to system memory";
    return best;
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

Placement place(int context, Answer answer, const Under& under, const MemoryReading& memory, const ModelRecord* record, bool gguf) {
    Placement placed;
    placed.context = context;
    const MemoryProfile full = under({});
    const Verdict verdict = judge(full, memory, context, record);
    if (!memory.usable()) {
        placed.unread = true;
        return placed;
    }
    if (!memory.gpu) {
        placed.cpu = placed.processor = true;
        placed.just = verdict == Verdict::JustFits;
        if (verdict == Verdict::TooBig) {
            placed.whole = false;
            placed.too_big = true;
            placed.over_gib = std::max(0.1, need_gib(full, memory, context) - memory.free_gib());
        }
        return placed;
    }
    // A size that just fits loads wholly on the card with no question; a failed start steps down.
    if (verdict != Verdict::TooBig) {
        placed.just = verdict == Verdict::JustFits;
        return placed;
    }
    placed.whole = false;
    const double all = need_gib(full, memory, context);
    if (gguf) {
        for (const char* kv : {"q8_0", "q4_0"}) {
            if (sits_wholly(under({kv, -1}), memory, context, nullptr)) {
                placed.pack_kv = kv;
                break;
            }
        }
        // The most layers that fit on the card: fewer layers always take less, so the search halves.
        int fits = 0, low = 1, high = full.blocks - 1;
        while (low <= high) {
            const int middle = low + (high - low) / 2;
            if (sits_wholly(under({"f16", middle}), memory, context, nullptr)) {
                fits = middle;
                low = middle + 1;
            } else {
                high = middle - 1;
            }
        }
        placed.split_layers = fits;
    }
    // One number: what really goes to system memory, for the question, its answer, the line and the sentence.
    placed.split_gib = placed.split_layers > 0 ? std::max(0.1, all - need_gib(under({"f16", placed.split_layers}), memory, context)) : all;
    placed.over_gib = placed.split_gib;
    // System memory is checked too: the part that leaves the card has to fit in what is free there.
    placed.no_room = memory.system_free_bytes > 0 && placed.split_gib * kGiB > memory.system_free_bytes;
    if ((answer == Answer::Pack || placed.no_room) && !placed.pack_kv.empty()) {
        placed.cache.kv = placed.pack_kv;
        placed.packed = true;
    } else if (placed.split_layers > 0) {
        placed.cache.layers = placed.split_layers;
        placed.moved_gib = placed.split_gib;
        placed.too_big = placed.no_room;
    } else {
        placed.cpu = placed.processor = true;
        placed.moved_gib = all;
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
        const double spare = std::max(0.5, memory.total_gib() * 0.05), weights = profile.weight_bytes / kGiB;
        if (weights + spare <= memory.free_gib()) return {{{"●", Tone::Good}}, "fits"};
        return {{{"✕", Tone::Over}}, "weights alone exceed free memory"};
    }
    if (assess(profile, memory, kSmallestContext).lower_bound) return {{{"✕", Tone::Over}}, "weights alone exceed free memory"};
    const BestFit best = best_fit(profile, memory, nullptr);
    const std::vector<int> steps = chips(ladder_steps(profile), best.context);
    FitSummary summary;
    bool any = false;
    int just = 0;
    for (int step : steps) {
        const Verdict verdict = judge(profile, memory, step, nullptr);
        summary.marks.push_back({verdict == Verdict::Fits ? "●" : verdict == Verdict::JustFits ? "◐" : "○", verdict == Verdict::Fits ? Tone::Good : verdict == Verdict::JustFits ? Tone::Tight : Tone::Muted});
        any = any || verdict != Verdict::TooBig;
        if (verdict == Verdict::JustFits) just = step;
    }
    if (!any) return {{{"✕", Tone::Over}}, "needs " + gib_text(need_gib(profile, memory, steps.front())) + "+ GiB · try CPU"};
    summary.note = best.whole ? "up to " + context_label(best.context) : "just fits at " + context_label(just);
    return summary;
}

}  // namespace mason::sizes
