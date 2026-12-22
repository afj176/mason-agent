#include "models_view.hpp"

#include <algorithm>
#include <cmath>
#include <regex>
#include <set>
#include <sstream>

#include "engine_devices.hpp"
#include "model_sizes.hpp"

namespace mason::models_view {

namespace {

std::string one_decimal(double value) {
    char buffer[32];
    std::snprintf(buffer, sizeof buffer, "%.1f", value);
    return buffer;
}

constexpr double kMiB = 1048576.0;

}  // namespace

// ---- sizes ------------------------------------------------------------------------------------------------------

std::string gb_text(double bytes) {
    if (bytes >= kGiB) return one_decimal(bytes / kGiB) + " GB";
    return std::to_string(static_cast<int64_t>(std::llround(std::max(0.0, bytes) / kMiB))) + " MB";
}

std::string gb_number(double bytes) { return one_decimal(std::max(0.0, bytes) / kGiB); }

std::string tokens_text(int tokens) { return group_digits(tokens) + " tokens"; }

std::string k_text(int tokens) {
    // context_label is the one rule for a size's label; this is its small-k spelling.
    std::string label = context_label(tokens);
    if (!label.empty() && label.back() == 'K') label.back() = 'k';
    return label;
}

std::string picks_note() {
    const std::string floor = k_text(sizes::coding_floor());
    return "Mason favors declared tool calls, room for " + floor + " context and models that worked well here. Below " + floor +
           ", try short questions or small edits. Models without declared tools use Mason’s action format and may miss steps.";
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

Machine machine_of(const MemoryReading& reading) {
    Machine machine;
    const std::optional<MemoryReading> all = reading.gpu && !reading.shared ? devices::together(reading) : std::nullopt;
    const MemoryReading& where = all ? *all : reading;
    if (where.gpu && where.usable()) {
        machine.gpu = where.device;
        machine.gpu_total = where.total_bytes;
        machine.gpu_used = where.total_bytes - where.free_bytes;
        machine.gpu_shared = where.shared;
        machine.gpu_aside_free = where.aside_free_bytes;
    }
    const MemoryReading system = reading.processor();
    machine.ram_total = system.total_bytes;
    machine.ram_used = system.total_bytes - system.free_bytes;
    return machine;
}

Machine read_machine() {
    Machine machine = machine_of(recent_memory(std::chrono::seconds(5)));
    try {
        const auto [name, cores] = parse_cpuinfo(read_file("/proc/cpuinfo"));
        machine.cpu = name;
        machine.cores = cores;
    } catch (const std::exception&) {
    }
    return machine;
}

// ---- what a model needs -------------------------------------------------------------------------------------------

double estimate_need(double weight_bytes, int tokens) { return rough_need(weight_bytes, tokens); }

double need_at(const MemoryProfile& profile, double weight_bytes, int tokens) {
    if (!profile.estimated() || profile.weight_bytes <= 0) return estimate_need(weight_bytes, tokens);
    const double cache = profile.kv_bytes_per_token * tokens;
    const double work = profile.workspace_bytes + profile.workspace_per_token * tokens;
    return profile.weight_bytes + cache + work;
}

Placement place(double need, const Machine& machine) {
    const double usable = usable_bytes(machine);
    if (need <= usable) return Placement::Graphics;
    // Shared memory is one memory: it is not counted once for the chip and once for the system.
    if (machine.gpu_shared) return need <= machine.ram_total - machine.ram_used + machine.gpu_aside_free ? Placement::Split : Placement::TooLarge;
    if (machine.has_gpu() && need <= usable + std::min(machine.ram_total * 0.6, std::max(0.0, machine.ram_total - machine.ram_used))) return Placement::Split;
    return Placement::TooLarge;
}

// ---- the record ---------------------------------------------------------------------------------------------------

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
        finishes.proven_good = record->coding.completed * 2 >= record->coding.runs;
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
    rows.push_back({"Thinking", declared.thinks() ? "declared" : "not declared", "not yet used"});
    rows.push_back({"Reads images", declared.reads_images() ? "declared" : "not declared", "not yet used"});
    return rows;
}

// ---- the coding test ----------------------------------------------------------------------------------------------

json test_to_json(const TestRecord& record) {
    return {{"revision", record.revision}, {"failedScenarios", record.failed_scenarios}, {"runs", record.runs}, {"finished", record.finished}, {"seconds", std::llround(record.seconds)}, {"toolsRight", record.tools_right}, {"toolsWrong", record.tools_wrong},
            {"toolsFixed", record.tools_fixed}, {"passing", record.passing}, {"of", record.of}, {"tokensPerSecond", std::round(record.tokens_per_second * 10) / 10}, {"at", record.at}};
}

std::optional<TestRecord> test_from_json(const json& value) {
    if (!value.is_object() || !value.contains("runs")) return std::nullopt;
    TestRecord record;
    auto number = [&](const char* key) { return value.contains(key) && value[key].is_number() ? value[key].get<double>() : 0.0; };
    record.revision = static_cast<int>(number("revision"));
    if (value.contains("failedScenarios") && value["failedScenarios"].is_array())
        for (const auto& id : value["failedScenarios"]) if (id.is_string()) record.failed_scenarios.push_back(id.get<std::string>());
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
    for (const auto& event : session.caught) {
        if (event.kind == "format" || event.kind == "recovered_call" || event.kind == "path" || event.kind == "stale_edit")
            result.tools_fixed++;
    }
    for (const auto& step : session.activities) {
        if (step.state == "completed") {
            result.tools_right++;
        } else if (step.state == "failed" || step.state == "skipped" || step.state == "denied") {
            result.tools_wrong++;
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
    if (record.needs_retest()) return "Retest needed";
    if (record.finished) return "yes · " + duration_text(record.seconds);
    return "no · " + duration_text(record.seconds);
}

std::string test_tools(const TestRecord& record) {
    if (record.needs_retest()) return "—";
    std::string text = std::to_string(record.tools_right) + " right";
    if (record.tools_wrong > 0) text += " · " + std::to_string(record.tools_wrong) + " wrong";
    if (record.tools_fixed > 0) text += " · " + std::to_string(record.tools_fixed) + " fixed";
    return text;
}

std::string test_tests(const TestRecord& record) { return record.needs_retest() ? "—" : std::to_string(record.passing) + " of " + std::to_string(record.of) + " pass"; }

std::string test_speed(const TestRecord& record) {
    if (record.needs_retest()) return "—";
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
    static const std::regex helper(R"((?:^|[-_.])(?:dspark|draft|eagle3?|dflash)(?:$|[-_.]))");
    return starts_with(name, "mtp-") || starts_with(name, "eagle") || starts_with(name, "draft") || name.find("-draft") != std::string::npos || folder == "mtp" || std::regex_search(name, helper);
}

bool too_coarse(const HubBuild& build) {
    std::string quant = quant_of(build);
    if (starts_with(quant, "UD-")) quant = quant.substr(3);
    for (const char* low : {"IQ1", "IQ2", "Q1", "Q2", "TQ1", "TQ2"}) {
        if (starts_with(quant, low)) return true;
    }
    return quant == "Q3_K_S" || quant == "IQ3_XXS" || quant == "IQ3_XS" || quant == "IQ3_S";
}

namespace {
/// What a file not yet downloaded needs at a context: the file, a twentieth more, 0.5 GiB of workspace, and for the
/// conversation 64 KiB a token, or a tenth of the file for every 16,384 tokens when that is more.
double catalog_need(double bytes, int context) {
    constexpr double kTokensPerTenth = 16384;
    return bytes * 1.05 + 0.5 * kGiB + std::max<double>(kGiB, bytes * 0.1) * context / kTokensPerTenth;
}

/// The largest of the model's sizes (ladder_steps of what its entry declares; `cap` 0 is undeclared) that fits, or 0.
int catalog_room(double bytes, double usable, int64_t cap) {
    int room = 0;
    for (int size : ladder_steps(cap)) {
        if (catalog_need(bytes, size) <= usable) room = size;
    }
    return room;
}

int quality(const HubBuild& build) {
    static const std::vector<std::string> order = {"Q8_0", "Q6_K", "Q5_K_M", "Q5_K_S", "Q4_K_M", "Q4_K_S", "IQ4_XS", "IQ4_NL", "Q3_K_L", "Q3_K_M", "IQ3_M"};
    std::string quant = quant_of(build);
    if (starts_with(quant, "UD-")) quant = quant.substr(3);
    return static_cast<int>(std::find(order.begin(), order.end(), quant) - order.begin());
}

double reader_bytes(const HubRepository& repo, bool include) {
    if (include || repo.reads_images()) {
        if (auto reader = repo.projector()) return static_cast<double>(reader->bytes);
    }
    return 0;
}
}  // namespace

std::optional<HubBuild> sized_build(const HubRepository& repository, double usable, bool include_reader) {
    const auto declared = abilities::parse_hub(repository.entry);
    const double extra = reader_bytes(repository, include_reader);
    std::optional<HubBuild> best;
    int best_room = 0;
    for (const HubBuild& build : repository.builds) {
        if (build.bytes <= 0 || build.is_projector() || split_part(build) || draft_head(build) || too_coarse(build)) continue;
        const int room = std::min(sizes::coding_floor(), catalog_room(build.bytes + extra, usable, declared.context_train));
        if (!room) continue;
        if (!best || std::tuple(room, -quality(build), build.bytes) > std::tuple(best_room, -quality(*best), best->bytes)) {
            best = build;
            best_room = room;
        }
    }
    return best;
}

std::optional<Found> found_on_hub(const HubRepository& repository, double usable, bool gpu, bool shared) {
    std::optional<HubBuild> build = sized_build(repository, usable);
    if (!build) {
        for (const HubBuild& item : repository.builds) {
            if (item.bytes <= 0 || item.is_projector() || split_part(item) || draft_head(item)) continue;
            if (!build || item.bytes < build->bytes) build = item;
        }
    }
    if (!build) return std::nullopt;
    const DeclaredAbilities declared = abilities::parse_hub(repository.entry);
    Found found;
    found.id = repository.id;
    found.name = repository.id.substr(repository.id.find('/') + 1);
    for (const char* suffix : {"-GGUF", "-gguf", "_GGUF"}) {
        if (ends_with(found.name, suffix)) found.name.resize(found.name.size() - std::string(suffix).size());
    }
    found.repository = repository;
    found.build = *build;
    if (repository.reads_images()) found.companion = repository.projector();
    found.bytes = static_cast<double>(build->bytes) + reader_bytes(repository, false);
    const int room = catalog_room(found.bytes, usable, declared.context_train);
    if (usable <= 0) found.fit = "Checked when it loads";
    else if (sizes::enough_for_coding(room, nullptr)) found.fit = "Up to " + context_label(room), found.tone = Tone::Good;
    else if (room > 0) found.fit = "Tight at " + context_label(room), found.tone = Tone::Tight;
    else found.fit = gpu ? shared ? "Spills onto the processor" : "Spills out of graphics memory" : "Too large for this computer", found.tone = Tone::Tight;
    std::vector<std::string> can;
    if (declared.tool_calls.value_or(false)) can.push_back("Calls tools");
    if (declared.thinks()) can.push_back("Thinks");
    if (declared.reads_images() || repository.reads_images()) can.push_back("Reads images");
    found.why = can.empty() ? "Doesn't say it writes code" : join(can, " · ");
    return found;
}

std::string expected_speed(double weight_bytes, const std::vector<std::pair<double, double>>& speeds) {
    for (const auto& [size, rate] : speeds) {
        if (rate > 0 && size > 0 && std::abs(size - weight_bytes) <= weight_bytes * 0.25) return "about " + std::to_string(static_cast<int>(std::lround(rate))) + " tok/s";
    }
    return "";
}

static bool chat_model(const std::string& id, const DeclaredAbilities& declared) {
    static const std::regex other("embed|rerank|ocr|^bge-|^mtp-|^eagle|draft", std::regex::icase);
    const auto& task = declared.pipeline_tag;
    if ((!task.empty() && task != "text-generation" && task != "image-text-to-text" && task != "any-to-any") ||
        (declared.context_train > 0 && declared.context_train < 4096) || !abilities::card_specialty(declared).empty() ||
        std::regex_search(fs::path(id).filename().string(), other)) return false;
    return declared.chats || std::find(declared.card_tags.begin(), declared.card_tags.end(), "conversational") != declared.card_tags.end();
}

std::optional<Candidate> candidate_of(const HubRepository& repository) {
    const DeclaredAbilities declared = abilities::parse_hub(repository.entry);
    if (repository.gated || !chat_model(repository.id, declared)) return std::nullopt;
    Candidate candidate;
    candidate.repository = repository;
    candidate.tools = declared.tool_calls.value_or(false);
    candidate.thinking = declared.thinks();
    candidate.architecture = declared.architecture;
    return candidate;
}

const std::vector<std::string>& pick_publishers() {
    static const std::vector<std::string> publishers = {"ggml-org", "unsloth", "bartowski", "Qwen", "lmstudio-community"};
    return publishers;
}

std::vector<Candidate> find_candidates(const std::function<void(const std::string&)>& progress, const CancelToken& cancel,
                                       const std::function<std::vector<HubModel>(const std::string&)>& search, const std::function<HubRepository(const std::string&)>& inspect) {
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
    std::sort(listed.begin(), listed.end(), [](const HubModel& a, const HubModel& b) {
        return a.downloads != b.downloads ? a.downloads > b.downloads : a.id < b.id;
    });
    std::vector<const HubModel*> selected, rest;
    std::set<std::string> names;
    int tiny = 0, small = 0;
    for (const HubModel& result : listed) {
        if (!result.is_gguf() || result.gated) continue;
        const auto declared = abilities::parse_hub(result.entry);
        if (!chat_model(result.id, declared)) continue;
        static const std::regex alias(R"(^([^_]+)_(?=\1)|[-_]gguf$)");
        auto key = std::regex_replace(to_lower(fs::path(result.id).filename().string()), alias, "");
        if (!names.insert(key).second) continue;
        const auto count = declared.parameters;
        if ((count > 0 && count <= 1000000000 && tiny++ < 8) ||
            (count > 1000000000 && count <= 3000000000 && small++ < 8)) selected.push_back(&result);
        else rest.push_back(&result);
    }
    selected.insert(selected.end(), rest.begin(), rest.end());
    if (selected.size() > 30) selected.resize(30);
    std::vector<Candidate> found;
    for (const auto* model : selected) {
        check_cancel(cancel);
        const auto& result = *model;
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
/// 3: tool calls are declared by a template that writes them out. What was kept by the older rule is read again.
constexpr int kPicksVersion = 3;
}

std::optional<std::vector<Candidate>> cached_candidates(const fs::path& home, std::time_t now) {
    try {
        const fs::path file = home / kPicksCache;
        if (!fs::exists(file)) return std::nullopt;
        const json saved = json::parse(read_file(file));
        const std::time_t at = saved.value("at", static_cast<std::time_t>(0));
        if (saved.value("version", 0) != kPicksVersion || at <= 0 || now - at > 24 * 3600 || now < at || !saved.contains("candidates") || !saved["candidates"].is_array()) return std::nullopt;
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
            candidate.tools = item.value("tools", false);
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
                        {"tools", candidate.tools}, {"thinking", candidate.thinking}, {"architecture", candidate.architecture}, {"downloads", candidate.downloads}});
    }
    try {
        fs::create_directories(home);
        write_file_atomic(home / kPicksCache, json{{"version", kPicksVersion}, {"at", now}, {"candidates", list}}.dump(1, ' ', false, json::error_handler_t::replace));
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
        if (candidate.repository.gated) continue;
        if (const auto build = sized_build(candidate.repository, usable)) {
            const auto cap = abilities::parse_hub(candidate.repository.entry).context_train;
            sized.push_back({&candidate, *build, catalog_room(build->bytes + reader_bytes(candidate.repository, false), usable, cap)});
        }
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
    auto rank = [&](const Sized& item) {
        const auto [done, runs] = history[item.candidate->architecture];
        return std::tuple(item.candidate->tools, std::min(item.room, sizes::coding_floor()), runs > 0 && done * 2 >= runs, item.candidate->downloads);
    };
    std::sort(sized.begin(), sized.end(), [&](const Sized& a, const Sized& b) {
        return rank(a) != rank(b) ? rank(a) > rank(b) : a.candidate->repository.id < b.candidate->repository.id;
    });
    auto make = [&](const Sized& item, bool recommended) {
        Pick pick;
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
        pick.download = bytes + reader_bytes(pick.repository, false);
        pick.needed = catalog_need(pick.download, item.room);
        pick.fit = "About " + gb_text(pick.needed) + " at " + k_text(item.room) + " context";
        pick.share = usable > 0 ? std::min(1.0, pick.needed / usable) : 0;
        pick.tight = item.room <= sizes::coding_floor();
        const bool tools = item.candidate->tools;
        pick.checklist.push_back({tools, std::string(tools ? "Declares tool calls" : "Tool calls not declared") + (item.candidate->thinking ? " · thinking" : "")});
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
        pick.button = !pick.local_path.empty() ? "On this PC · Use" : "Download · " + gb_text(pick.download);
        return pick;
    };
    std::vector<Pick> picks;
    for (const auto& item : sized) picks.push_back(make(item, picks.empty()));
    return picks;
}

// ---- discover -----------------------------------------------------------------------------------------------------

std::vector<Fact> result_facts(const HubModel& result, int on_pc) {
    std::vector<Fact> facts;
    const DeclaredAbilities declared = abilities::parse_hub(result.entry.is_object() ? result.entry : json{{"pipeline_tag", result.task}, {"tags", result.tags}});
    if (declared.tool_calls.value_or(false)) facts.push_back({"tool calls", Tone::Good});
    else facts.push_back({"tool calls not declared", Tone::Muted});
    if (declared.reads_images()) facts.push_back({"reads pictures", Tone::Muted, true});
    if (declared.thinks()) facts.push_back({"thinking", Tone::Muted, true});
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

std::optional<std::string> best_fit(const HubRepository& repository, const Machine& machine, bool include_reader) {
    if (const auto build = sized_build(repository, usable_bytes(machine), include_reader)) return build->file;
    return std::nullopt;
}

FileFit file_fit(const HubBuild& build, const Machine& machine, const std::vector<std::pair<double, double>>& speeds, int64_t cap, double extra) {
    FileFit fit;
    const double bytes = static_cast<double>(build.bytes);
    const double usable = usable_bytes(machine);
    const int room = catalog_room(bytes + extra, usable, cap);
    const std::string speed = expected_speed(bytes, speeds);
    const std::string where = machine.has_gpu() ? machine.gpu_shared ? "All on graphics chip" : "All on graphics card" : "All in memory";
    if (room > sizes::coding_floor()) {
        fit.text = "● " + where + " · " + k_text(room) + " context" + (speed.empty() ? "" : " · " + speed);
        return fit;
    }
    if (room > 0) {
        fit.text = "◐ Just fits · keep context near " + k_text(room);
        fit.tone = Tone::Tight;
        return fit;
    }
    fit.placement = place(catalog_need(bytes + extra, kSmallestContext), machine);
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
