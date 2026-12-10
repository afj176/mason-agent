// What the Models page and `/models` say (docs/design/models-page.md): the words and the rules behind them, shared
// by the app and the command line so both read the same. Values come from the PC, Hugging Face and Mason's records;
// an estimate always says "about".
#pragma once
#include <map>

#include "abilities.hpp"
#include "model_memory.hpp"

namespace mason::models_view {

// ---- sizes ------------------------------------------------------------------------------------------------------

/// "19.8 GB", "908 MB", "35 MB": GiB with one decimal from 1 GiB up, whole MiB below.
std::string gb_text(double bytes);
/// "19.8": the number only, in GiB.
std::string gb_number(double bytes);
/// "16,384 tokens".
std::string tokens_text(int tokens);
/// "16k", "128k", "1M".
std::string k_text(int tokens);

// ---- this PC ------------------------------------------------------------------------------------------------------

struct Machine {
    /// The graphics card models run on, or empty when there is none Mason can read.
    std::string gpu;
    double gpu_total = 0, gpu_used = 0;
    /// The computer's memory.
    double ram_total = 0, ram_used = 0;
    std::string cpu;
    int cores = 0;
    int cpu_percent = -1;
    bool has_gpu() const { return !gpu.empty() && gpu_total > 0; }
};
/// The memory models can use: the graphics card's, less about 6% the desktop keeps; the computer's memory without one.
double usable_bytes(const Machine& machine);
/// /proc/cpuinfo: the processor's model name ("Intel(R) Core(TM) Ultra 9 275HX" becomes "Core Ultra 9 275HX") and its count.
std::pair<std::string, int> parse_cpuinfo(const std::string& text);
/// Two readings of /proc/stat's first line: the share of time busy in between, or -1.
int cpu_busy_percent(const std::string& before, const std::string& after);
/// Reads the graphics card, memory and processor now.
Machine read_machine();

// ---- what a model needs -------------------------------------------------------------------------------------------

/// About how much memory a model of these weights needs at a context, when its header can't be read: the weights,
/// a tenth more for buffers, 0.5 GiB of workspace and 64 KiB a token.
double estimate_need(double weight_bytes, int tokens);
/// The same from the model's header when it says enough, else the estimate above.
double need_at(const MemoryProfile& profile, double weight_bytes, int tokens);

enum class Placement { Graphics, Split, TooLarge };
/// All on the graphics card, part on it and part in memory, or too large for both.
Placement place(double need, const Machine& machine);
/// "● On graphics card", "◐ Graphics + memory", "● Too large".
std::string placement_text(Placement placement);
/// The same for this PC: without a graphics card, a model that fits is "● All in memory".
std::string placement_text(Placement placement, const Machine& machine);
/// good, tight or over, for the colour.
Tone placement_tone(Placement placement);

/// The largest context of 16k, 32k, 64k and 128k (up to `cap`) that fits all on the card, or 0 when 16k doesn't.
int room_for(double weight_bytes, double usable, int cap = 131072, const MemoryProfile* profile = nullptr);
/// The sentence under a pick's bar: "All on the graphics card, room for 64k tokens", "Just fits · keep the context
/// near 16k", "Graphics + memory · slower", "Too large for this PC". Without a graphics card: "All in memory, …".
std::string fit_sentence(double weight_bytes, const Machine& machine);

/// The fit rows of the detail panel: 8k, 32k and 128k, or the model's maximum when it is smaller.
struct FitRow {
    int tokens = 0;
    std::string label;   ///< "8k"
    double share = 0;    ///< of the usable memory, up to 1
    std::string words;   ///< "fits", "spills to RAM", "too large"
    Tone tone = Tone::Muted;
};
std::vector<FitRow> fit_rows(const MemoryProfile& profile, double weight_bytes, const Machine& machine);

// ---- jobs ---------------------------------------------------------------------------------------------------------

/// The Library's job filter, in order: "all", "code", "pages", "search", "none".
const std::vector<std::string>& job_keys();
/// "All", "Writes code", "Looks at pages", "Searches code", "Not for Mason".
std::string job_title(const std::string& key);
/// "code", "pages" …, from what a person types: "code", "writes code", "pages", "search", "none" (empty when unknown).
std::string parse_job(const std::string& text);
/// The jobs a library model can take ("code", "pages", "search"), or "none" alone. Companion files have none.
std::vector<std::string> jobs_of(const LocalModel& model, const DeclaredAbilities& declared);
/// The Job column: "Writes code", "Code and pages", "Looks at pages", "Searches code", "Not for Mason".
std::string job_column(const std::vector<std::string>& jobs);
bool in_job(const std::vector<std::string>& jobs, const std::string& key);

// ---- the record ---------------------------------------------------------------------------------------------------

/// "11 of 14 finished", or "not used yet".
std::string runs_text(const ModelRecord* record);
/// Under half finished: shown in red.
bool runs_poor(const ModelRecord* record);

/// One row of WHAT IT CAN DO: ability · declared · proven.
struct AbilityRow {
    std::string ability, declared, proven;
    bool proven_good = false;
    /// Looks at pages without a projector: the proven column offers `Pick a helper`.
    bool pick_helper = false;
};
/// Calls tools, Finishes coding requests, Long context, Thinking, Looks at pages.
std::vector<AbilityRow> ability_rows(const DeclaredAbilities& declared, const ModelRecord* record, int64_t max_context);
constexpr const char* kAbilityNote = "Declared comes from the model file and server. Proven comes from Mason's record of your own runs on this PC.";

// ---- the coding test ----------------------------------------------------------------------------------------------

/// One model's coding-test record, kept in model-records.json under "test".
struct TestRecord {
    int runs = 0;
    bool finished = false;
    double seconds = 0;
    int tools_right = 0, tools_wrong = 0, tools_fixed = 0;
    int passing = 0, of = 4;
    double tokens_per_second = 0;
    std::string at;
};
json test_to_json(const TestRecord& record);
std::optional<TestRecord> test_from_json(const json& value);
/// The test record kept for a model, or nothing when it was never tested.
std::optional<TestRecord> load_test(const std::string& key, const fs::path& home = data_home());
/// Saves a run's result: the latest result replaces the last, and runs counts every run.
void save_test(const std::string& key, const std::string& name, TestRecord result, const fs::path& home = data_home());
/// Scores a finished test run from its session: tool calls right, wrong and fixed (a failed call followed by a
/// completed call of the same tool), the scenarios passing, finished when all pass, its time and speed.
TestRecord score(const Session& session, int passing, int of, double seconds);
/// The test table's cells.
std::string test_finished(const TestRecord& record);  ///< "yes · 3m 10s", "no · stuck"
std::string test_tools(const TestRecord& record);     ///< "21 right · 1 fixed", "6 right · 4 wrong"
std::string test_tests(const TestRecord& record);     ///< "4 of 4 pass"
std::string test_speed(const TestRecord& record);     ///< "131 tok/s"
/// "Test · ~2 min": about a minute per 8 GB of weights, at least two.
std::string test_button(double weight_bytes);
/// "3m 10s", "45s".
std::string duration_text(double seconds);

// ---- picks --------------------------------------------------------------------------------------------------------

/// A repository Mason could suggest: from a publisher whose conversions are widely used, declaring tool calls.
struct Candidate {
    HubRepository repository;
    bool thinking = false;
    std::string architecture;
    int64_t downloads = 0;
};
/// The candidate from a repository read with hub_inspect: what its entry declares (tool calls, thinking, architecture).
/// Nothing when it doesn't declare tool calls or its card names another specialty.
std::optional<Candidate> candidate_of(const HubRepository& repository);
/// The publishers picks are read from: ggml-org, unsloth, bartowski, Qwen, lmstudio-community.
const std::vector<std::string>& pick_publishers();
/// Picks are read live, never from a hand-kept list: each publisher's 20 most downloaded GGUF repositories
/// ("author:<publisher>"), the 30 with the most downloads updated in the last 12 months, then those whose chat
/// template declares tool calls, each read in full for its files. `search` and `inspect` stand in for Hugging Face in
/// tests; `now` is the time the 12 months count back from.
std::vector<Candidate> find_candidates(const std::function<void(const std::string&)>& progress, const CancelToken& cancel,
                                       const std::function<std::vector<HubModel>(const std::string&)>& search = nullptr,
                                       const std::function<HubRepository(const std::string&)>& inspect = nullptr, std::time_t now = std::time(nullptr));
/// The candidates read within the last 24 hours (picks-cache.json), or nothing.
std::optional<std::vector<Candidate>> cached_candidates(const fs::path& home = data_home(), std::time_t now = std::time(nullptr));
void cache_candidates(const std::vector<Candidate>& candidates, const fs::path& home = data_home(), std::time_t now = std::time(nullptr));
/// The cached candidates when fresh, else find_candidates and cache them. `again` skips the cache (Look again).
std::vector<Candidate> load_candidates(const std::function<void(const std::string&)>& progress, const CancelToken& cancel, bool again = false, const fs::path& home = data_home());
struct Pick {
    std::string kind;     ///< "QUICK", "BALANCED · RECOMMENDED", "MOST CAREFUL"
    std::string purpose;  ///< the one line under it
    std::string name, publisher, quant;
    HubRepository repository;
    HubBuild build;
    std::string fit;      ///< fit_sentence
    double share = 0;     ///< of the usable memory, for the bar
    bool tight = false;   ///< amber bar
    std::vector<std::pair<bool, std::string>> checklist;  ///< (✓ or ○, words)
    std::string button;   ///< "Download and use · 15.3 GB", "Download · 9.1 GB", "On this PC · Use"
    std::string local_path;  ///< the file on this PC, for On this PC · Use
    bool recommended = false;
};
/// The build's quantisation: Q4_K_M, or a name the short list doesn't know (UD-Q8_K_XL, MXFP4), or empty.
std::string quant_of(const HubBuild& build);
/// One part of a model split across files (…-00001-of-00003.gguf).
bool split_part(const HubBuild& build);
/// A small draft head shipped beside the model for speculative decoding (mtp-…, eagle3-…, …-draft), not the model.
bool draft_head(const HubBuild& build);
/// Below Q3_K_M / IQ3_M (IQ1, IQ2, Q2, Q3_K_S, IQ3_XXS/XS/S): never a pick; a model that only fits that small is left out.
bool too_coarse(const HubBuild& build);
/// The largest single-file build (not a picture reader) that fits all on the card with a 16k context.
std::optional<HubBuild> sized_build(const HubRepository& repository, double usable);
/// Up to three picks, each sized to this PC: QUICK (the smallest that fits), MOST CAREFUL (the largest that fits), and
/// BALANCED · RECOMMENDED (the most downloaded in between; a family the user's own runs finished with moves up). Each checklist adds the picture reader and the user's own record for the
/// same architecture; `speeds` are measured tok/s by weight size from the coding test.
std::vector<Pick> choose_picks(const std::vector<Candidate>& candidates, const Machine& machine, const std::vector<LocalModel>& local,
                               const std::map<std::string, std::string>& architectures, const std::map<std::string, ModelRecord>& records,
                               const std::string& loaded_architecture, const std::vector<std::pair<double, double>>& speeds);
constexpr const char* kPicksNote = "Picks are models that declare tool calls, from publishers whose conversions are widely used. Sizes include a 16k context. Your own results below count for more than any list.";
/// "about 35 tok/s" when a coding test measured a model within a quarter of this size here, else empty.
std::string expected_speed(double weight_bytes, const std::vector<std::pair<double, double>>& speeds);

// ---- discover -----------------------------------------------------------------------------------------------------

/// The facts under a search result: `tool calls`, `reads pictures`, `thinking`, `tool calls not declared`.
struct Fact {
    std::string text;
    Tone tone = Tone::Muted;  ///< Good for green, Tight for amber, Muted for grey; Over is never used
    bool plain = false;       ///< normal text colour
};
std::vector<Fact> result_facts(const HubModel& result, int on_pc);
/// "11.2M", "908k", "4,120".
std::string downloads_text(int64_t downloads);
/// "3 days ago", "26 Aug", "2 Dec 2024" from an ISO date, against `now`.
std::string date_text(const std::string& iso, std::time_t now);
/// The row that gets BEST FIT: the largest build that fits all on the card at 16k.
std::optional<std::string> best_fit(const HubRepository& repository, const Machine& machine);
/// One file row's fit: "● All on graphics card · 16k context", "◐ Just fits · keep context near 8k",
/// "◐ Graphics + memory", "● Too large for this PC", with "· about <n> tok/s" when measured.
struct FileFit {
    std::string text;
    Placement placement = Placement::Graphics;
    Tone tone = Tone::Good;
};
FileFit file_fit(const HubBuild& build, const Machine& machine, const std::vector<std::pair<double, double>>& speeds);
/// "Only GGUF releases that fit in 64 GB of memory".
std::string discover_note(const Machine& machine);

// ---- thinking -----------------------------------------------------------------------------------------------------

/// "off", "planning", "on": the Thinking select. "Off", "On for planning only", "On".
const std::vector<std::pair<std::string, std::string>>& thinking_choices();
/// The model says it can think: its chat template or server declares it. Only then is "On for planning only" offered.
bool declares_thinking(const DeclaredAbilities& declared);
/// The choices the select offers: Off and On always, "On for planning only" between them when the model declares thinking.
std::vector<std::pair<std::string, std::string>> thinking_options(bool declares);
/// Thinking is kept per model file in model-thinking.json ({"<full path of the model file>": "off" | "planning" |
/// "on"}, as on Windows and macOS), shared by the app and `mason`. The saved choice for a file, else the older single
/// choice in preferences.json, else "on".
std::string saved_thinking(const std::string& path, const fs::path& home = data_home());
void save_thinking(const std::string& path, const std::string& choice, const fs::path& home = data_home());
/// The choice in force for a model file: the saved one, with "planning" read as "on" when the model doesn't declare thinking.
std::string thinking_choice(const std::string& path, bool declares, const fs::path& home = data_home());
/// The choice for the model behind an endpoint: the file Mason started there; else the saved file whose record key
/// the server is known by; else empty (a server Mason didn't start: nothing is sent).
std::string thinking_choice_for(const ModelEndpoint& endpoint, const std::optional<LocalModel>& file, const fs::path& home = data_home());
/// How a session sends the choice: "off" for every request; "on" sends nothing (the server's own, thinking available);
/// "planning" per request (thinks on Mason's planning calls, not on tool-call steps), except in Read only and Ask,
/// where every request is planning, so "on". Empty sends nothing.
std::string thinking_for(const std::string& choice, Permission permission, bool ask_only);

// ---- no model, no send (docs/design/small-model-harness.md §7) ----------------------------------------------------

/// Whether the composer may send, and what the line above it says when it may not.
struct SendGate {
    enum class Kind {
        Ready,           ///< a model is in use, or the one chosen is a server the user runs (never gated)
        Loading,         ///< Mason is starting a model: a message is held until it is ready
        StoppedKnown,    ///< the model chosen is one Mason runs, it is stopped, and its file is known: `Load <name>`
        StoppedUnknown,  ///< the model chosen is one Mason ran, stopped, and its file is not known
        None,            ///< no model was ever chosen
    };
    Kind kind = Kind::None;
    /// For StoppedKnown: the model Load starts.
    std::string name, path;
    /// Send is disabled and the line shows.
    bool blocks() const { return kind == Kind::StoppedKnown || kind == Kind::StoppedUnknown || kind == Kind::None; }
    /// `No model is running.` or `Choose a model to start.`; empty when not blocked.
    std::string text() const;
};
/// Mason's own servers are started with the alias "mason-<id>".
bool mason_alias(const std::string& model);
/// `in_use`: a model is connected (Mason's or the user's own). `loading`: Mason is starting one. `last` and
/// `last_path`: the endpoint and the file chosen last (preferences). `library`: the models on this PC, for the name.
/// `file_here`: the last file still exists (the library may not have been scanned yet).
SendGate send_gate(bool in_use, bool loading, const std::optional<ModelEndpoint>& last, const std::string& last_path,
                   const std::vector<LocalModel>& library, bool file_here);

}  // namespace mason::models_view
