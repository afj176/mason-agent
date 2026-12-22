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
/// "16k", "128k", "1M": context_label with a small k.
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
    /// The graphics chip shares the computer's memory, with this much set aside for it that is still free.
    bool gpu_shared = false;
    double gpu_aside_free = 0;
    bool has_gpu() const { return !gpu.empty() && gpu_total > 0; }
};
/// The memory models can use: free graphics memory less a reserve, or available RAM without a GPU.
double usable_bytes(const Machine& machine);
/// /proc/cpuinfo: the processor's model name ("Intel(R) Core(TM) Ultra 9 275HX" becomes "Core Ultra 9 275HX") and its count.
std::pair<std::string, int> parse_cpuinfo(const std::string& text);
/// This computer from the one reading every page uses (read_memory). Cards used together count as one: a model that
/// fits on none of them alone runs on them all.
Machine machine_of(const MemoryReading& reading);
/// machine_of a reading taken now, or moments ago.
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
// ---- the record ---------------------------------------------------------------------------------------------------

/// One row of a model's details: ability · declared · proven.
struct AbilityRow {
    std::string ability, declared, proven;
    bool proven_good = false;
};
/// Calls tools, Finishes coding requests, Long context, Thinking, Reads images.
std::vector<AbilityRow> ability_rows(const DeclaredAbilities& declared, const ModelRecord* record, int64_t max_context);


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
    int revision = 2;
    std::vector<std::string> failed_scenarios;
    bool needs_retest() const { return revision != 2 || of != 4; }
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

/// A chat model eligible for the ranked list.
struct Candidate {
    HubRepository repository;
    bool thinking = false;
    std::string architecture;
    int64_t downloads = 0;
    bool tools = false;
};
/// The candidate from a repository read with hub_inspect: what its entry declares (tool calls, thinking, architecture).
/// Exclude specialist and non-chat repositories.
std::optional<Candidate> candidate_of(const HubRepository& repository);
/// The publishers picks are read from: ggml-org, unsloth, bartowski, Qwen, lmstudio-community.
const std::vector<std::string>& pick_publishers();
/// Sample 100 releases per publisher, reserving file checks for smaller models.
std::vector<Candidate> find_candidates(const std::function<void(const std::string&)>& progress, const CancelToken& cancel,
                                       const std::function<std::vector<HubModel>(const std::string&)>& search = nullptr,
                                       const std::function<HubRepository(const std::string&)>& inspect = nullptr);
/// The candidates read within the last 24 hours (picks-cache.json), or nothing.
std::optional<std::vector<Candidate>> cached_candidates(const fs::path& home = data_home(), std::time_t now = std::time(nullptr));
void cache_candidates(const std::vector<Candidate>& candidates, const fs::path& home = data_home(), std::time_t now = std::time(nullptr));
/// The cached candidates when fresh, else find_candidates and cache them. `again` skips the cache (Look again).
std::vector<Candidate> load_candidates(const std::function<void(const std::string&)>& progress, const CancelToken& cancel, bool again = false, const fs::path& home = data_home());
struct Pick {
    double needed = 0, download = 0;
    std::string name, publisher, quant;
    HubRepository repository;
    HubBuild build;
    std::string fit;      ///< "About 19.8 GB at 32k context"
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
/// What a file not yet downloaded needs at a context, in bytes: the file, a twentieth more, 0.5 GiB of workspace, and for
/// the conversation 64 KiB a token, or a tenth of the file for every 16,384 tokens when that is more.
double catalog_need(double bytes, int context);
/// The largest of the model's sizes (ladder_steps of what its entry declares; `cap` 0 is undeclared) that fits, or 0.
int catalog_room(double bytes, double usable, int64_t cap);
/// Prefer a build with room for the coding floor (sizes::coding_floor), then the next sizes down within the declared limit.
std::optional<HubBuild> sized_build(const HubRepository& repository, double usable, bool include_reader = false);
/// Rank all fitting chat models by tool support, context, local record and downloads.
std::vector<Pick> choose_picks(const std::vector<Candidate>& candidates, const Machine& machine, const std::vector<LocalModel>& local,
                               const std::map<std::string, std::string>& architectures, const std::map<std::string, ModelRecord>& records,
                               const std::string& loaded_architecture, const std::vector<std::pair<double, double>>& speeds);
/// One repository under "On Hugging Face" in the model list: the build Mason would get, whether it fits and what it can do.
struct Found {
    std::string name, id;
    std::string fit;  ///< "Up to 32K", "Just fits at 4K", "Spills at 4K"
    std::string why;  ///< "Calls tools · Reads images", or that it doesn't say
    Tone tone = Tone::Muted;
    HubRepository repository;
    HubBuild build;
    std::optional<HubBuild> companion;  ///< the picture reader that comes with it
    double bytes = 0;                   ///< all of the download
};
/// The build that fits best in `usable` bytes, else the smallest one. Nothing when the repository has no model file.
std::optional<Found> found_on_hub(const HubRepository& repository, double usable, bool gpu, bool shared = false);
/// The line under the picks: what Mason favors, with the coding floor as the context it wants room for.
std::string picks_note();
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
/// Discover uses the same sizing as Picks.
std::optional<std::string> best_fit(const HubRepository& repository, const Machine& machine, bool include_reader = false);
/// One file row's fit: "● All on graphics card · 16k context", "◐ Just fits · keep context near 8k",
/// "◐ Graphics + memory", "● Too large for this PC", with "· about <n> tok/s" when measured.
struct FileFit {
    std::string text;
    Placement placement = Placement::Graphics;
    Tone tone = Tone::Good;
};
FileFit file_fit(const HubBuild& build, const Machine& machine, const std::vector<std::pair<double, double>>& speeds, int64_t cap = 0, double extra = 0);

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
