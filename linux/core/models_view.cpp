#include "models_view.hpp"

#include <algorithm>
#include <cmath>
#include <regex>
#include <set>
#include <sstream>

#include "gpu.hpp"

namespace mason::models_view {

namespace {

std::string one_decimal(double value) {
    char buffer[32];
    std::snprintf(buffer, sizeof buffer, "%.1f", value);
    return buffer;
}

constexpr double kMiB = 1048576.0;
constexpr int kPickContext = 16384;

}  // namespace

// ---- sizes ------------------------------------------------------------------------------------------------------

std::string gb_text(double bytes) {
    if (bytes >= kGiB) return one_decimal(bytes / kGiB) + " GB";
    return std::to_string(static_cast<int64_t>(std::llround(std::max(0.0, bytes) / kMiB))) + " MB";
}

std::string gb_number(double bytes) { return one_decimal(std::max(0.0, bytes) / kGiB); }

std::string tokens_text(int tokens) { return group_digits(tokens) + " tokens"; }

std::string k_text(int tokens) {
    if (tokens >= 1000000) return std::to_string(static_cast<int>(std::llround(tokens / 1048576.0))) + "M";
    return std::to_string(static_cast<int>(std::llround(tokens / 1024.0))) + "k";
}

// ---- this PC ------------------------------------------------------------------------------------------------------

double usable_bytes(const Machine& machine) {
    const double total = machine.has_gpu() ? machine.gpu_total : machine.ram_total;
    const double used = machine.has_gpu() ? machine.gpu_used : machine.ram_used;
    if (used < 0 || used > total) return 0;
    return std::max(0.0, total - used - std::max(0.5 * kGiB, total * 0.06));
}

std::pair<std::string, int> parse_cpuinfo(const std::string& text) {
    std::string name;
    int count = 0;
    std::istringstream lines(text);
    std::string line;
    while (std::getline(lines, line)) {
        const size_t colon = line.find(':');
        if (colon == std::string::npos) continue;
        const std::string key = trim(line.substr(0, colon)), value = trim(line.substr(colon + 1));
        if (key == "processor") count++;
        if (key == "model name" && name.empty()) name = value;
    }
    // The brand words say nothing a person needs: "Intel(R) Core(TM) Ultra 9 275HX" is a "Core Ultra 9 275HX".
    for (const char* noise : {"(R)", "(TM)", "(tm)"}) name = replace_all(name, noise, "");
    const size_t at = name.find(" @ ");
    if (at != std::string::npos) name = name.substr(0, at);
    name = std::regex_replace(name, std::regex(R"(^\s*(Intel|AMD)\s+)"), "");
    name = std::regex_replace(name, std::regex(R"(\s+(\d+-Core\s+)?(CPU|Processor)\s*$)", std::regex::icase), "");
    // Folds the spaces the removals left.
    std::string folded;
    for (char c : trim(name)) {
        if (c == ' ' && !folded.empty() && folded.back() == ' ') continue;
        folded += c;
    }
    return {folded, count};
}

int cpu_busy_percent(const std::string& before, const std::string& after) {
    auto parse = [](const std::string& line, int64_t& idle, int64_t& total) {
        std::istringstream in(line);
        std::string label;
        in >> label;
        if (label != "cpu") return false;
        int64_t value = 0;
        int index = 0;
        idle = total = 0;
        while (in >> value) {
            total += value;
            if (index == 3 || index == 4) idle += value;
            index++;
        }
        return index >= 4;
    };
    int64_t idle_a = 0, total_a = 0, idle_b = 0, total_b = 0;
    if (!parse(before, idle_a, total_a) || !parse(after, idle_b, total_b) || total_b <= total_a) return -1;
    const double busy = 1.0 - static_cast<double>(idle_b - idle_a) / static_cast<double>(total_b - total_a);
    return std::clamp(static_cast<int>(std::lround(busy * 100)), 0, 100);
}

Machine read_machine() {
    Machine machine;
    const GpuSample sample = gpu::read();
    for (const GpuAdapter& adapter : sample.adapters) {
        if (adapter.total_bytes > 0 && (machine.gpu.empty() || static_cast<double>(adapter.total_bytes - adapter.used_bytes) > machine.gpu_total - machine.gpu_used)) {
            machine.gpu = adapter.name;
            machine.gpu_total = static_cast<double>(adapter.total_bytes);
            machine.gpu_used = static_cast<double>(adapter.used_bytes);
        }
    }
    try {
        if (const auto memory = parse_meminfo(read_file("/proc/meminfo"))) {
            machine.ram_total = memory->total_bytes;
            machine.ram_used = memory->total_bytes - memory->free_bytes;
        }
    } catch (const std::exception&) {
    }
    try {
        const auto [name, cores] = parse_cpuinfo(read_file("/proc/cpuinfo"));
        machine.cpu = name;
        machine.cores = cores;
    } catch (const std::exception&) {
    }
    return machine;
}

// ---- what a model needs -------------------------------------------------------------------------------------------

double estimate_need(double weight_bytes, int tokens) { return weight_bytes * 1.1 + 0.5 * kGiB + 65536.0 * tokens; }

double need_at(const MemoryProfile& profile, double weight_bytes, int tokens) {
    if (!profile.estimated() || profile.weight_bytes <= 0) return estimate_need(weight_bytes, tokens);
    const double cache = profile.kv_bytes_per_token * tokens;
    const double work = profile.workspace_bytes + profile.workspace_per_token * tokens;
    return profile.weight_bytes + cache + work;
}

Placement place(double need, const Machine& machine) {
    const double usable = usable_bytes(machine);
    if (need <= usable) return Placement::Graphics;
    if (machine.has_gpu() && need <= usable + std::min(machine.ram_total * 0.6, std::max(0.0, machine.ram_total - machine.ram_used))) return Placement::Split;
    return Placement::TooLarge;
}

std::string placement_text(Placement placement) {
    switch (placement) {
        case Placement::Graphics: return "● On graphics card";
        case Placement::Split: return "◐ Graphics + memory";
        case Placement::TooLarge: break;
    }
    return "● Too large";
}

std::string placement_text(Placement placement, const Machine& machine) {
    if (placement == Placement::Graphics && !machine.has_gpu()) return "● All in memory";
    return placement_text(placement);
}

Tone placement_tone(Placement placement) {
    return placement == Placement::Graphics ? Tone::Good : placement == Placement::Split ? Tone::Tight : Tone::Over;
}

int room_for(double weight_bytes, double usable, int cap, const MemoryProfile* profile) {
    // Without the model's context-memory profile the room is a guess: it stays within 32K; 128K only when known.
    if (!profile || !profile->estimated()) cap = std::min(cap, 32768);
    int room = 0;
    for (int tokens : {16384, 32768, 65536, 131072}) {
        if (tokens > cap && tokens != 16384) break;
        const double need = profile ? need_at(*profile, weight_bytes, tokens) : estimate_need(weight_bytes, tokens);
        if (need <= usable) room = tokens;
    }
    return room;
}

std::string fit_sentence(double weight_bytes, const Machine& machine) {
    const double usable = usable_bytes(machine);
    const int room = room_for(weight_bytes, usable);
    const std::string where = machine.has_gpu() ? "All on the graphics card" : "All in memory";
    if (room >= 32768) return where + ", room for " + k_text(room) + " tokens";
    if (room == 16384) return "Just fits · keep the context near 16k";
    if (place(estimate_need(weight_bytes, kPickContext), machine) == Placement::Split) return "Graphics + memory · slower";
    return "Too large for this PC";
}

std::vector<FitRow> fit_rows(const MemoryProfile& profile, double weight_bytes, const Machine& machine) {
    std::vector<int> sizes = {8192, 32768, 131072};
    // Context memory unknown: the 32K cap. 128K only when the profile says what context costs.
    const int cap = !profile.estimated() ? std::min(profile.context_declared ? profile.max_context : 32768, 32768) : profile.context_declared ? profile.max_context : 131072;
    if (cap < 131072) {
        sizes.pop_back();
        if (cap > 32768) sizes.push_back(cap);
        else if (cap > 8192 && cap < 32768) sizes.back() = cap;
    }
    const double usable = usable_bytes(machine);
    std::vector<FitRow> rows;
    for (int tokens : sizes) {
        FitRow row;
        row.tokens = tokens;
        row.label = k_text(tokens);
        const double need = need_at(profile, weight_bytes, tokens);
        row.share = usable > 0 ? std::min(1.0, need / usable) : 0;
        const Placement where = place(need, machine);
        row.words = where == Placement::Graphics ? "fits" : where == Placement::Split ? "spills to RAM" : "too large";
        row.tone = placement_tone(where);
        rows.push_back(row);
    }
    return rows;
}

// ---- jobs ---------------------------------------------------------------------------------------------------------

const std::vector<std::string>& job_keys() {
    static const std::vector<std::string> keys = {"all", "code", "pages", "search", "none"};
    return keys;
}

std::string job_title(const std::string& key) {
    if (key == "code") return "Writes code";
    if (key == "pages") return "Looks at pages";
    if (key == "search") return "Searches code";
    if (key == "none") return "Not for Mason";
    return "All";
}

std::string parse_job(const std::string& text) {
    const std::string value = to_lower(trim(text));
    if (value.empty() || value == "all") return value.empty() ? "" : "all";
    if (value == "code" || value == "writes code" || value == "coding") return "code";
    if (value == "pages" || value == "looks at pages" || value == "vision") return "pages";
    if (value == "search" || value == "searches code" || value == "embeddings") return "search";
    if (value == "none" || value == "not for mason" || value == "other") return "none";
    return "";
}

std::vector<std::string> jobs_of(const LocalModel& model, const DeclaredAbilities& declared) {
    const std::string role = model.role();
    if (role == "projector") return {};
    if (role == "embeddings" || role == "reranker") return {"search"};
    std::vector<std::string> jobs;
    const bool specialty = !abilities::card_specialty(declared).empty();
    // A model whose file or server says it can't call tools doesn't write code with Mason.
    if (!specialty && declared.tool_calls.value_or(true)) jobs.push_back("code");
    if (declared.reads_images() || role == "vision") jobs.push_back("pages");
    if (jobs.empty()) jobs.push_back("none");
    return jobs;
}

std::string job_column(const std::vector<std::string>& jobs) {
    const bool code = in_job(jobs, "code"), pages = in_job(jobs, "pages");
    if (code && pages) return "Code and pages";
    if (code) return "Writes code";
    if (pages) return "Looks at pages";
    if (in_job(jobs, "search")) return "Searches code";
    return "Not for Mason";
}

bool in_job(const std::vector<std::string>& jobs, const std::string& key) {
    if (key.empty() || key == "all") return !jobs.empty();
    return std::find(jobs.begin(), jobs.end(), key) != jobs.end();
}

// ---- the record ---------------------------------------------------------------------------------------------------

std::string runs_text(const ModelRecord* record) {
    if (!record || record->coding.runs == 0) return "not used yet";
    return std::to_string(record->coding.completed) + " of " + std::to_string(record->coding.runs) + " finished";
}

bool runs_poor(const ModelRecord* record) { return record && record->coding.runs > 0 && record->coding.completed * 2 < record->coding.runs; }

std::vector<AbilityRow> ability_rows(const DeclaredAbilities& declared, const ModelRecord* record, int64_t max_context) {
    std::vector<AbilityRow> rows;
    const bool ran = record && record->coding.runs > 0;
    int tool_calls = 0;
    if (record) {
        for (const auto& [family, tally] : record->tools) tool_calls += tally.ok;
    }
    AbilityRow tools{"Calls tools", declared.tool_calls ? (*declared.tool_calls ? "declared" : "not declared") : "not declared", "not yet used"};
    if (ran && tool_calls > 0) {
        tools.proven = "proven · " + std::to_string(record->coding.runs) + (record->coding.runs == 1 ? " run" : " runs");
        tools.proven_good = true;
    }
    rows.push_back(tools);
    AbilityRow finishes{"Finishes coding requests", "—", "not yet used"};
    if (ran) {
        finishes.proven = std::to_string(record->coding.completed) + " of " + std::to_string(record->coding.runs);
        finishes.proven_good = !runs_poor(record);
    }
    rows.push_back(finishes);
    const int64_t context = declared.context_train > 0 ? declared.context_train : max_context;
    AbilityRow longer{"Long context", context > 0 ? k_text(static_cast<int>(std::min<int64_t>(context, 2147483647))) + " declared" : "not declared", "not yet used"};
    int peak = 0;
    if (record) {
        for (const auto& [tokens, at] : record->contexts) peak = std::max(peak, at.peak_prompt_tokens);
    }
    if (peak > 0) {
        longer.proven = "proven to " + k_text(std::max(peak, 1024));
        longer.proven_good = true;
    }
    rows.push_back(longer);
    rows.push_back({"Thinking", declared.reasons || !declared.reasoning.empty() ? "declared" : "not declared", "not yet used"});
    AbilityRow pages{"Looks at pages", declared.reads_images() ? "declared" : "no picture reader", "not yet used"};
    if (!declared.reads_images()) {
        pages.proven = "Pick a helper";
        pages.pick_helper = true;
    }
    rows.push_back(pages);
    return rows;
}

// ---- the coding test ----------------------------------------------------------------------------------------------

json test_to_json(const TestRecord& record) {
    return {{"runs", record.runs}, {"finished", record.finished}, {"seconds", std::llround(record.seconds)}, {"toolsRight", record.tools_right}, {"toolsWrong", record.tools_wrong},
            {"toolsFixed", record.tools_fixed}, {"passing", record.passing}, {"of", record.of}, {"tokensPerSecond", std::round(record.tokens_per_second * 10) / 10}, {"at", record.at}};
}

std::optional<TestRecord> test_from_json(const json& value) {
    if (!value.is_object() || !value.contains("runs")) return std::nullopt;
    TestRecord record;
    auto number = [&](const char* key) { return value.contains(key) && value[key].is_number() ? value[key].get<double>() : 0.0; };
    record.runs = static_cast<int>(number("runs"));
    record.finished = value.value("finished", false);
    record.seconds = number("seconds");
    record.tools_right = static_cast<int>(number("toolsRight"));
    record.tools_wrong = static_cast<int>(number("toolsWrong"));
    record.tools_fixed = static_cast<int>(number("toolsFixed"));
    record.passing = static_cast<int>(number("passing"));
    record.of = value.contains("of") ? static_cast<int>(number("of")) : 4;
    record.tokens_per_second = number("tokensPerSecond");
    record.at = value.contains("at") && value["at"].is_string() ? value["at"].get<std::string>() : "";
    if (record.runs <= 0) return std::nullopt;
    return record;
}

// The "test" record sits with the model's other job records: models.<key>.jobs.test.
std::optional<TestRecord> load_test(const std::string& key, const fs::path& home) {
    const std::optional<ModelRecord> record = records::find(key, home);
    if (!record) return std::nullopt;
    return test_from_json(record->test);
}

void save_test(const std::string& key, const std::string& name, TestRecord result, const fs::path& home) {
    if (key.empty()) return;
    if (result.at.empty()) result.at = now_iso();
    // Read again under the records' lock, so a run recorded meanwhile is kept and runs counts every test.
    records::update(home, key, [&](ModelRecord& record) {
        if (record.name.empty()) record.name = name;
        const std::optional<TestRecord> before = test_from_json(record.test);
        result.runs = (before ? before->runs : 0) + 1;
        record.test = test_to_json(result);
    });
}

TestRecord score(const Session& session, int passing, int of, double seconds) {
    TestRecord result;
    result.of = of;
    result.passing = std::clamp(passing, 0, of);
    result.finished = session.state == "Completed" && !session.turns.empty() && seconds >= 0 && seconds < 20 * 60 &&
                      of == 4 && passing == of;
    result.seconds = seconds;
    result.tokens_per_second = session.tokens_per_second;
    const std::vector<Activity>& steps = session.activities;
    for (size_t i = 0; i < steps.size(); i++) {
        const Activity& step = steps[i];
        if (step.state == "completed") {
            result.tools_right++;
        } else if (step.state == "failed" || step.state == "skipped" || step.state == "denied") {
            // A failed call the model put right: a later call of the same tool completed.
            const bool fixed = std::any_of(steps.begin() + static_cast<std::ptrdiff_t>(i) + 1, steps.end(), [&](const Activity& later) { return later.tool == step.tool && later.state == "completed"; });
            (fixed ? result.tools_fixed : result.tools_wrong)++;
        }
    }
    result.at = now_iso();
    return result;
}

std::string duration_text(double seconds) {
    const int64_t whole = std::max<int64_t>(0, std::llround(seconds));
    if (whole < 60) return std::to_string(whole) + "s";
    return std::to_string(whole / 60) + "m " + std::to_string(whole % 60) + "s";
}

std::string test_finished(const TestRecord& record) {
    if (record.finished) return "yes · " + duration_text(record.seconds);
    return "no · stuck";
}

std::string test_tools(const TestRecord& record) {
    std::string text = std::to_string(record.tools_right) + " right";
    if (record.tools_wrong > 0) text += " · " + std::to_string(record.tools_wrong) + " wrong";
    if (record.tools_fixed > 0) text += " · " + std::to_string(record.tools_fixed) + " fixed";
    return text;
}

std::string test_tests(const TestRecord& record) { return std::to_string(record.passing) + " of " + std::to_string(record.of) + " pass"; }

std::string test_speed(const TestRecord& record) {
    if (record.tokens_per_second <= 0) return "";
    return std::to_string(static_cast<int>(std::lround(record.tokens_per_second))) + " tok/s";
}

std::string test_button(double weight_bytes) {
    const int minutes = std::max(2, static_cast<int>(std::ceil(weight_bytes / (8 * kGiB))));
    return "Test · ~" + std::to_string(minutes) + " min";
}

// ---- picks --------------------------------------------------------------------------------------------------------

std::string quant_of(const HubBuild& build) {
    // The last quantisation-shaped part of the file name, so names the short list doesn't know (UD-Q8_K_XL, MXFP4,
    // Q4_1 …) keep their whole name; else the short list's.
    static const std::regex shaped(R"((?:UD-)?(?:I?Q\d[A-Z0-9_]*|MXFP\d[A-Z0-9_]*|BF16|F16|F32))", std::regex::icase);
    const std::string stem = fs::path(build.file).stem().string();
    std::string found;
    for (auto it = std::sregex_iterator(stem.begin(), stem.end(), shaped); it != std::sregex_iterator(); ++it) found = it->str();
    std::transform(found.begin(), found.end(), found.begin(), [](unsigned char c) { return static_cast<char>(std::toupper(c)); });
    return found.empty() ? build.quant() : found;
}

bool split_part(const HubBuild& build) {
    static const std::regex part(R"(-\d{5}-of-\d{5}\.gguf$)", std::regex::icase);
    return std::regex_search(build.file, part);
}

bool draft_head(const HubBuild& build) {
    const std::string name = to_lower(fs::path(build.file).filename().string());
    const std::string folder = to_lower(fs::path(build.file).parent_path().string());
    return starts_with(name, "mtp-") || starts_with(name, "eagle") || starts_with(name, "draft") || name.find("-draft") != std::string::npos || folder == "mtp";
}

bool too_coarse(const HubBuild& build) {
    std::string quant = quant_of(build);
    if (starts_with(quant, "UD-")) quant = quant.substr(3);
    for (const char* low : {"IQ1", "IQ2", "Q1", "Q2", "TQ1", "TQ2"}) {
        if (starts_with(quant, low)) return true;
    }
    return quant == "Q3_K_S" || quant == "IQ3_XXS" || quant == "IQ3_XS" || quant == "IQ3_S";
}

std::optional<HubBuild> sized_build(const HubRepository& repository, double usable) {
    std::optional<HubBuild> best;
    for (const HubBuild& build : repository.builds) {
        // One file only: a part of a split model would look far smaller than the model.
        if (build.bytes <= 0 || build.is_projector() || split_part(build) || draft_head(build) || too_coarse(build)) continue;
        if (estimate_need(static_cast<double>(build.bytes), kPickContext) > usable) continue;
        if (!best || build.bytes > best->bytes) best = build;
    }
    return best;
}

std::string expected_speed(double weight_bytes, const std::vector<std::pair<double, double>>& speeds) {
    for (const auto& [size, rate] : speeds) {
        if (rate > 0 && size > 0 && std::abs(size - weight_bytes) <= weight_bytes * 0.25) return "about " + std::to_string(static_cast<int>(std::lround(rate))) + " tok/s";
    }
    return "";
}

std::optional<Candidate> candidate_of(const HubRepository& repository) {
    const json entry = repository.entry.is_object() ? repository.entry : json{{"pipeline_tag", repository.pipeline_tag}, {"tags", repository.tags}};
    const DeclaredAbilities declared = abilities::parse_hub(entry);
    if (declared.context_train > 0 && declared.context_train < records::kAgentMinimum) return std::nullopt;
    if (!declared.tool_calls.value_or(false) || !abilities::card_specialty(declared).empty()) return std::nullopt;
    Candidate candidate;
    candidate.repository = repository;
    candidate.thinking = declared.reasons || !declared.reasoning.empty();
    candidate.architecture = declared.architecture;
    return candidate;
}

const std::vector<std::string>& pick_publishers() {
    static const std::vector<std::string> publishers = {"ggml-org", "unsloth", "bartowski", "Qwen", "lmstudio-community"};
    return publishers;
}

namespace {

/// Seconds since 1970 from an ISO date, or -1.
std::time_t iso_time(const std::string& iso) {
    std::tm parsed{};
    if (iso.size() < 10 || std::sscanf(iso.c_str(), "%4d-%2d-%2d", &parsed.tm_year, &parsed.tm_mon, &parsed.tm_mday) != 3) return -1;
    parsed.tm_year -= 1900;
    parsed.tm_mon -= 1;
    return timegm(&parsed);
}

}  // namespace

std::vector<Candidate> find_candidates(const std::function<void(const std::string&)>& progress, const CancelToken& cancel,
                                       const std::function<std::vector<HubModel>(const std::string&)>& search, const std::function<HubRepository(const std::string&)>& inspect,
                                       std::time_t now) {
    std::vector<HubModel> listed;
    std::set<std::string> seen;
    for (const std::string& publisher : pick_publishers()) {
        check_cancel(cancel);
        if (progress) progress("Reading " + publisher + " on Hugging Face");
        try {
            for (HubModel& result : search ? search("author:" + publisher) : hub_search("author:" + publisher, cancel)) {
                if (seen.insert(result.id).second) listed.push_back(std::move(result));
            }
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception&) {
            // One publisher that can't be read doesn't stop the others.
        }
    }
    // The 30 with the most downloads that changed in the last 12 months.
    const std::time_t year_ago = now - 365 * 86400;
    listed.erase(std::remove_if(listed.begin(), listed.end(), [&](const HubModel& result) {
        const std::time_t changed = iso_time(result.modified);
        return !result.is_gguf() || result.gated || changed < year_ago;
    }), listed.end());
    std::stable_sort(listed.begin(), listed.end(), [](const HubModel& a, const HubModel& b) { return a.downloads > b.downloads; });
    if (listed.size() > 30) listed.resize(30);
    std::vector<Candidate> found;
    for (const HubModel& result : listed) {
        check_cancel(cancel);
        // The listing's own entry carries the chat template; only those declaring tool calls are read in full.
        const DeclaredAbilities declared = abilities::parse_hub(result.entry.is_object() ? result.entry : json{{"pipeline_tag", result.task}, {"tags", result.tags}});
        if (!declared.tool_calls.value_or(false) || !abilities::card_specialty(declared).empty()) continue;
        if (progress) progress("Checking " + result.id);
        try {
            HubRepository repository = inspect ? inspect(result.id) : hub_inspect(result.id, cancel);
            if (!repository.entry.is_object()) repository.entry = result.entry;
            if (auto candidate = candidate_of(repository)) {
                candidate->downloads = result.downloads;
                found.push_back(std::move(*candidate));
            }
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception&) {
            // One repository that can't be read doesn't stop the others.
        }
    }
    return found;
}

namespace {
constexpr const char* kPicksCache = "picks-cache.json";
}

std::optional<std::vector<Candidate>> cached_candidates(const fs::path& home, std::time_t now) {
    try {
        const fs::path file = home / kPicksCache;
        if (!fs::exists(file)) return std::nullopt;
        const json saved = json::parse(read_file(file));
        const std::time_t at = saved.value("at", static_cast<std::time_t>(0));
        if (at <= 0 || now - at > 24 * 3600 || now < at || !saved.contains("candidates") || !saved["candidates"].is_array()) return std::nullopt;
        std::vector<Candidate> candidates;
        for (const json& item : saved["candidates"]) {
            Candidate candidate;
            candidate.repository.id = item.value("id", "");
            candidate.repository.revision = item.value("revision", "");
            candidate.repository.license = item.value("license", "");
            candidate.repository.pipeline_tag = item.value("pipelineTag", "");
            candidate.repository.tags = item.value("tags", std::vector<std::string>{});
            candidate.repository.entry = item.contains("entry") ? item["entry"] : json(nullptr);
            for (const json& build : item.value("builds", json::array())) {
                HubBuild found{build.value("file", ""), build.value("bytes", int64_t{0}), build.value("sha256", "")};
                for (const json& part : build.value("parts", json::array())) found.parts.push_back({part.value("file", ""), part.value("bytes", int64_t{0}), part.value("sha256", "")});
                candidate.repository.builds.push_back(std::move(found));
            }
            candidate.thinking = item.value("thinking", false);
            candidate.architecture = item.value("architecture", "");
            candidate.downloads = item.value("downloads", int64_t{0});
            if (!candidate.repository.id.empty()) candidates.push_back(std::move(candidate));
        }
        return candidates;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

void cache_candidates(const std::vector<Candidate>& candidates, const fs::path& home, std::time_t now) {
    json list = json::array();
    for (const Candidate& candidate : candidates) {
        json builds = json::array();
        for (const HubBuild& build : candidate.repository.builds) {
            json saved = {{"file", build.file}, {"bytes", build.bytes}, {"sha256", build.sha256}};
            if (!build.parts.empty()) {
                saved["parts"] = json::array();
                for (const HubBuild& part : build.parts) saved["parts"].push_back({{"file", part.file}, {"bytes", part.bytes}, {"sha256", part.sha256}});
            }
            builds.push_back(saved);
        }
        list.push_back({{"id", candidate.repository.id}, {"revision", candidate.repository.revision}, {"license", candidate.repository.license},
                        {"pipelineTag", candidate.repository.pipeline_tag}, {"tags", candidate.repository.tags}, {"entry", candidate.repository.entry}, {"builds", builds},
                        {"thinking", candidate.thinking}, {"architecture", candidate.architecture}, {"downloads", candidate.downloads}});
    }
    try {
        fs::create_directories(home);
        write_file_atomic(home / kPicksCache, json{{"at", now}, {"candidates", list}}.dump(1, ' ', false, json::error_handler_t::replace));
    } catch (const std::exception&) {
        // Without the cache, picks are read again next time.
    }
}

std::vector<Candidate> load_candidates(const std::function<void(const std::string&)>& progress, const CancelToken& cancel, bool again, const fs::path& home) {
    if (!again) {
        if (auto cached = cached_candidates(home)) return *cached;
    }
    std::vector<Candidate> found = find_candidates(progress, cancel);
    if (!found.empty()) cache_candidates(found, home);
    return found;
}

std::vector<Pick> choose_picks(const std::vector<Candidate>& candidates, const Machine& machine, const std::vector<LocalModel>& local,
                               const std::map<std::string, std::string>& architectures, const std::map<std::string, ModelRecord>& records,
                               const std::string& loaded_architecture, const std::vector<std::pair<double, double>>& speeds) {
    const double usable = usable_bytes(machine);
    struct Sized {
        const Candidate* candidate;
        HubBuild build;
        int room;
    };
    std::vector<Sized> sized;
    for (const Candidate& candidate : candidates) {
        if (const auto build = sized_build(candidate.repository, usable)) sized.push_back({&candidate, *build, room_for(static_cast<double>(build->bytes), usable)});
    }
    if (sized.empty()) return {};
    // The user's own runs with models of an architecture: (finished, runs).
    std::map<std::string, std::pair<int64_t, int64_t>> history;
    for (const LocalModel& model : local) {
        const auto found = architectures.find(model.path);
        if (found == architectures.end() || found->second.empty()) continue;
        const auto record = records.find(abilities::key_of_file(model.path));
        if (record == records.end()) continue;
        auto& tally = history[found->second];
        tally.first += record->second.coding.completed;
        tally.second += record->second.coding.runs;
    }
    // QUICK the smallest that fits, MOST CAREFUL the largest, BALANCED the most downloaded in between.
    std::vector<const Sized*> order;
    for (const Sized& item : sized) order.push_back(&item);
    std::stable_sort(order.begin(), order.end(), [](const Sized* a, const Sized* b) { return a->build.bytes < b->build.bytes; });
    const Sized* quick = order.size() >= 2 ? order.front() : nullptr;
    const Sized* careful = order.size() >= 3 ? order.back() : nullptr;
    const Sized* balanced = nullptr;
    auto better = [&](const Sized* a, const Sized* b) {
        // A family the user's own runs mostly finished with moves up; then the most downloaded.
        const auto [a_done, a_runs] = history[a->candidate->architecture];
        const auto [b_done, b_runs] = history[b->candidate->architecture];
        const bool a_proven = a_runs > 0 && a_done * 2 >= a_runs, b_proven = b_runs > 0 && b_done * 2 >= b_runs;
        if (a_proven != b_proven) return a_proven;
        return a->candidate->downloads > b->candidate->downloads;
    };
    for (const Sized* item : order) {
        if (item == quick || item == careful) continue;
        if (!balanced || better(item, balanced)) balanced = item;
    }
    if (!balanced) {
        // Two that fit: the larger is balanced.
        balanced = order.back();
    }

    auto make = [&](const Sized& item, const std::string& kind, const std::string& purpose, bool recommended) {
        Pick pick;
        pick.kind = kind;
        pick.purpose = purpose;
        pick.recommended = recommended;
        pick.repository = item.candidate->repository;
        pick.build = item.build;
        const std::string& id = pick.repository.id;
        const size_t slash = id.find('/');
        pick.publisher = slash == std::string::npos ? "" : id.substr(0, slash);
        pick.name = slash == std::string::npos ? id : id.substr(slash + 1);
        for (const char* suffix : {"-GGUF", "-gguf", "_GGUF"}) {
            if (ends_with(pick.name, suffix)) pick.name = pick.name.substr(0, pick.name.size() - std::string(suffix).size());
        }
        pick.quant = quant_of(item.build);
        const double bytes = static_cast<double>(item.build.bytes);
        pick.fit = fit_sentence(bytes, machine);
        pick.share = usable > 0 ? std::min(1.0, estimate_need(bytes, kPickContext) / usable) : 0;
        pick.tight = item.room < 32768;
        pick.checklist.push_back({true, std::string("Declares tool calls") + (item.candidate->thinking ? " · thinking" : "")});
        int64_t projector = 0;
        for (const HubBuild& build : pick.repository.builds) {
            if (build.is_projector() && (projector == 0 || build.bytes < projector)) projector = build.bytes;
        }
        pick.checklist.push_back(projector > 0 ? std::pair<bool, std::string>{true, "Picture reader · " + gb_text(static_cast<double>(projector))} : std::pair<bool, std::string>{false, "No picture reader"});
        // The user's own runs with models of the same architecture.
        const std::string& architecture = item.candidate->architecture;
        if (!architecture.empty()) {
            int runs = 0, finished = 0;
            for (const LocalModel& model : local) {
                const auto found = architectures.find(model.path);
                if (found == architectures.end() || found->second != architecture) continue;
                const auto record = records.find(abilities::key_of_file(model.path));
                if (record == records.end()) continue;
                runs += record->second.coding.runs;
                finished += record->second.coding.completed;
            }
            if (runs > 0) {
                const std::string lead = architecture == loaded_architecture ? "Same family you use now: " : "Same family as your " + architecture + " models: ";
                pick.checklist.push_back({finished * 2 >= runs, lead + std::to_string(finished) + " of " + std::to_string(runs) + " runs finished"});
            }
        }
        if (const std::string speed = expected_speed(bytes, speeds); !speed.empty()) {
            std::string said = speed;
            said[0] = 'A';
            pick.checklist.push_back({false, said + " expected here"});
        }
        // Already downloaded: used where it is.
        for (const LocalModel& model : local) {
            if (fs::path(model.path).filename() == fs::path(item.build.file).filename() && (model.repository().empty() || model.repository() == id)) {
                pick.local_path = model.path;
                break;
            }
        }
        pick.button = !pick.local_path.empty() ? "On this PC · Use" : recommended ? "Download and use · " + gb_text(bytes) : "Download · " + gb_text(bytes);
        return pick;
    };
    std::vector<Pick> picks;
    if (quick) picks.push_back(make(*quick, "QUICK", "Fast replies for small fixes and questions", false));
    picks.push_back(make(*balanced, "BALANCED · RECOMMENDED", "The best fit for coding on this PC", true));
    if (careful) picks.push_back(make(*careful, "MOST CAREFUL", "Slower; worth it for big changes across many files", false));
    return picks;
}

// ---- discover -----------------------------------------------------------------------------------------------------

std::vector<Fact> result_facts(const HubModel& result, int on_pc) {
    std::vector<Fact> facts;
    const DeclaredAbilities declared = abilities::parse_hub(result.entry.is_object() ? result.entry : json{{"pipeline_tag", result.task}, {"tags", result.tags}});
    if (declared.tool_calls.value_or(false)) facts.push_back({"tool calls", Tone::Good});
    else facts.push_back({"tool calls not declared", Tone::Muted});
    if (declared.reads_images()) facts.push_back({"reads pictures", Tone::Muted, true});
    if (declared.reasons || !declared.reasoning.empty()) facts.push_back({"thinking", Tone::Muted, true});
    if (on_pc > 0) facts.push_back({std::to_string(on_pc) + " on this PC", Tone::Good});
    return facts;
}

std::string downloads_text(int64_t downloads) {
    if (downloads >= 1'000'000) {
        const double millions = static_cast<double>(downloads) / 1e6;
        std::string text = one_decimal(millions);
        if (ends_with(text, ".0")) text = text.substr(0, text.size() - 2);
        return text + "M";
    }
    if (downloads >= 10'000) return std::to_string(downloads / 1000) + "k";
    return group_digits(downloads);
}

std::string date_text(const std::string& iso, std::time_t now) {
    std::tm parsed{};
    if (iso.size() < 10 || std::sscanf(iso.c_str(), "%4d-%2d-%2d", &parsed.tm_year, &parsed.tm_mon, &parsed.tm_mday) != 3) return "";
    parsed.tm_year -= 1900;
    parsed.tm_mon -= 1;
    parsed.tm_hour = 12;
    const std::time_t at = timegm(&parsed);
    const double days = std::difftime(now, at) / 86400.0;
    if (days >= 0 && days < 1.5) return days < 1 ? "today" : "1 day ago";
    if (days >= 0 && days < 7) return std::to_string(static_cast<int>(std::lround(days))) + " days ago";
    static const char* const months[] = {"Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"};
    std::tm current{};
    gmtime_r(&now, &current);
    std::string text = std::to_string(parsed.tm_mday) + " " + months[std::clamp(parsed.tm_mon, 0, 11)];
    if (parsed.tm_year != current.tm_year) text += " " + std::to_string(parsed.tm_year + 1900);
    return text;
}

std::optional<std::string> best_fit(const HubRepository& repository, const Machine& machine) {
    if (const auto build = sized_build(repository, usable_bytes(machine))) return build->file;
    return std::nullopt;
}

FileFit file_fit(const HubBuild& build, const Machine& machine, const std::vector<std::pair<double, double>>& speeds) {
    FileFit fit;
    const double bytes = static_cast<double>(build.bytes);
    const double usable = usable_bytes(machine);
    const int room = room_for(bytes, usable);
    const std::string speed = expected_speed(bytes, speeds);
    const std::string where = machine.has_gpu() ? "All on graphics card" : "All in memory";
    if (room >= 16384) {
        fit.text = "● " + where + " · " + k_text(room) + " context" + (speed.empty() ? "" : " · " + speed);
        return fit;
    }
    if (estimate_need(bytes, 8192) <= usable) {
        fit.text = "◐ Just fits · keep context near 8k";
        fit.tone = Tone::Tight;
        return fit;
    }
    fit.placement = place(estimate_need(bytes, kPickContext), machine);
    if (fit.placement == Placement::Split) {
        fit.text = "◐ Graphics + memory" + (speed.empty() ? "" : " · " + speed);
        fit.tone = Tone::Tight;
    } else {
        fit.placement = Placement::TooLarge;
        fit.text = "● Too large for this PC";
        fit.tone = Tone::Over;
    }
    return fit;
}

std::string discover_note(const Machine& machine) {
    const double memory = machine.ram_total > 0 ? machine.ram_total : machine.gpu_total;
    return "Only GGUF releases that fit in " + std::to_string(static_cast<int>(std::lround(memory / kGiB))) + " GB of memory";
}

// ---- thinking -----------------------------------------------------------------------------------------------------

const std::vector<std::pair<std::string, std::string>>& thinking_choices() {
    static const std::vector<std::pair<std::string, std::string>> choices = {{"off", "Off"}, {"planning", "On for planning only"}, {"on", "On"}};
    return choices;
}

bool declares_thinking(const DeclaredAbilities& declared) { return declared.reasons || !declared.reasoning.empty(); }

std::vector<std::pair<std::string, std::string>> thinking_options(bool declares) {
    std::vector<std::pair<std::string, std::string>> options;
    for (const auto& option : thinking_choices()) {
        if (option.first != "planning" || declares) options.push_back(option);
    }
    return options;
}

namespace {
std::string full_path(const std::string& path) {
    std::error_code failure;
    const fs::path absolute = fs::absolute(path, failure);
    return (failure ? fs::path(path) : absolute).lexically_normal().string();
}
json saved_thinking_all(const fs::path& home) {
    try {
        const json saved = json::parse(read_file(home / "model-thinking.json"), nullptr, false);
        if (saved.is_object()) return saved;
    } catch (const std::exception&) {
    }
    return json::object();
}
bool known_choice(const std::string& choice) { return choice == "off" || choice == "planning" || choice == "on"; }
}  // namespace

std::string saved_thinking(const std::string& path, const fs::path& home) {
    const json saved = saved_thinking_all(home);
    const std::string key = full_path(path);
    if (saved.contains(key) && saved[key].is_string() && known_choice(saved[key].get<std::string>())) return saved[key].get<std::string>();
    // Before Thinking was kept per model, one choice was kept for every model.
    const std::string older = Preferences::load().thinking;
    return known_choice(older) ? older : "on";
}

void save_thinking(const std::string& path, const std::string& choice, const fs::path& home) {
    if (!known_choice(choice)) throw Error("Use off, on or planning.");
    json saved = saved_thinking_all(home);
    saved[full_path(path)] = choice;
    write_file_atomic(home / "model-thinking.json", saved.dump(1));
}

std::string thinking_choice(const std::string& path, bool declares, const fs::path& home) {
    const std::string saved = saved_thinking(path, home);
    return saved == "planning" && !declares ? "on" : saved;
}

std::string thinking_choice_for(const ModelEndpoint& endpoint, const std::optional<LocalModel>& file, const fs::path& home) {
    if (file && !file->path.empty()) return thinking_choice(file->path, declares_thinking(abilities::known(*file, home)), home);
    // A server Mason started earlier (another window, a background run) is known by its file's record key.
    const std::string key = abilities::key_for(endpoint);
    const json saved = saved_thinking_all(home);
    for (auto item = saved.begin(); item != saved.end(); ++item) {
        if (abilities::key_of_file(item.key()) != key || !item.value().is_string()) continue;
        const std::optional<DeclaredAbilities> declared = abilities::remembered(key, home);
        const std::string choice = item.value().get<std::string>();
        if (!known_choice(choice)) return "on";
        return choice == "planning" && !(declared && declares_thinking(*declared)) ? "on" : choice;
    }
    return "";
}

std::string thinking_for(const std::string& choice, Permission permission, bool ask_only) {
    if (choice == "off" || choice == "on") return choice;
    if (choice == "planning") return permission == Permission::ReadOnly || ask_only ? "on" : "planning";
    return "";
}

// ---- no model, no send ----------------------------------------------------------------------------------------------

std::string SendGate::text() const {
    if (kind == Kind::None) return "Choose a model to start.";
    if (blocks()) return "No model is running.";
    return "";
}

bool mason_alias(const std::string& model) { return starts_with(model, "mason-"); }

SendGate send_gate(bool in_use, bool loading, const std::optional<ModelEndpoint>& last, const std::string& last_path,
                   const std::vector<LocalModel>& library, bool file_here) {
    SendGate gate;
    if (in_use) {
        gate.kind = SendGate::Kind::Ready;
        return gate;
    }
    if (loading) {
        gate.kind = SendGate::Kind::Loading;
        return gate;
    }
    // A server the user runs themselves: Mason cannot tell whether it is up, so it is not gated.
    if (last && !mason_alias(last->model)) {
        gate.kind = SendGate::Kind::Ready;
        return gate;
    }
    if (!last && last_path.empty()) return gate;  // nothing chosen yet
    const auto known = std::find_if(library.begin(), library.end(), [&](const LocalModel& model) { return !last_path.empty() && model.path == last_path; });
    if (known != library.end()) {
        gate.kind = SendGate::Kind::StoppedKnown;
        gate.name = known->name;
        gate.path = known->path;
        return gate;
    }
    if (!last_path.empty() && file_here) {
        const fs::path file(last_path);
        gate.kind = SendGate::Kind::StoppedKnown;
        gate.name = to_lower(file.extension().string()) == ".gguf" ? file.stem().string() : file.filename().string();
        gate.path = last_path;
        return gate;
    }
    gate.kind = SendGate::Kind::StoppedUnknown;
    return gate;
}

}  // namespace mason::models_view
