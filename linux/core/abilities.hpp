// What a model can do, from two sources only: what the model and its server declare, and Mason's own record of
// real runs with it. No list of model names decides anything here. A declaration says what a model accepts, not
// how well it does it; how well comes only from the record.
#pragma once
#include <map>

#include "model_memory.hpp"
#include "models.hpp"

namespace mason {

/// What a model declares about itself. An empty optional means it did not say.
struct DeclaredAbilities {
    std::optional<bool> vision, audio, video, tool_calls;
    /// The reasoning effort levels the chat template accepts, as declared ("low", "medium", "high").
    std::vector<std::string> reasoning;
    /// The chat template takes a reasoning switch; the levels themselves are listed only when llama.cpp reports them.
    bool reasons = false;
    int64_t context_train = 0, parameters = 0;
    std::string architecture;
    /// A vision companion file sits beside the model, so it reads images once loaded with it.
    bool companion = false;
    /// What the Hugging Face model card says, saved when Mason downloaded the file.
    std::string pipeline_tag;
    std::vector<std::string> card_tags;
    /// The Hugging Face repository id or the model's own name, so card tags that only name the maker or the model
    /// family ("google", "gemma") are not shown as abilities.
    std::string identity;
    /// Who declared the abilities: "llama.cpp", "ollama", "lmstudio", "file", or empty when nothing was declared.
    std::string source;
    /// The model reads images: declared by its server, or through a companion file beside it.
    bool reads_images() const { return vision.value_or(false) || (companion && !vision.has_value()); }
    /// Some ability or size was declared by the model or its server.
    bool any() const;
};

/// A group of ability chips and who declared them: "Declared by the model file and llama.cpp" with "Reads images", "Calls tools".
struct AbilityGroup {
    std::string source;
    std::vector<std::string> chips;
};

namespace abilities {

/// What a Jinja chat template declares: tool calls when it refers to tools, reasoning when it refers to thinking.
struct TemplateReading {
    bool tools = false, reasoning = false;
};
TemplateReading read_template(const std::string& chat_template);
/// The Hugging Face entry (GET /api/models/{id}?expand[]=gguf&expand[]=pipeline_tag&expand[]=tags), before any download.
DeclaredAbilities parse_hub(const json& entry);
/// llama.cpp's GET /props and GET /v1/models.
DeclaredAbilities parse_llama(const json& props, const json& models);
/// Ollama's POST /api/show.
DeclaredAbilities parse_ollama(const json& show);
/// LM Studio's GET /api/v0/models, for one model id.
DeclaredAbilities parse_lmstudio(const json& listing, const std::string& model);

/// Asks a running server what the model declares, trying llama.cpp, then Ollama, then LM Studio, and remembers the
/// answer under the model's record key. Nothing declared when the server says nothing.
DeclaredAbilities read_server(const ModelEndpoint& endpoint, const fs::path& home = data_home());
/// What was last read from a server for this record key.
std::optional<DeclaredAbilities> remembered(const std::string& key, const fs::path& home = data_home());
void remember(const std::string& key, const DeclaredAbilities& declared, const fs::path& home = data_home());
/// What the files declare before the model is started: the GGUF header, a companion vision file in the folder, and
/// the model card saved when Mason downloaded it.
DeclaredAbilities from_files(const LocalModel& model, const fs::path& home = data_home());
/// The best that is known for a local model: what its server said when it last ran, else what its files declare.
DeclaredAbilities known(const LocalModel& model, const fs::path& home = data_home());

/// Keeps the card's task and tags with a file Mason downloaded (model-downloads.json in the data home).
void save_download(const fs::path& home, const fs::path& file, const HubRepository& repository);
/// The card saved for a downloaded file: task and tags, or nothing.
std::optional<std::pair<std::string, std::vector<std::string>>> card_of(const fs::path& file, const fs::path& home = data_home());
/// The card of a Hugging Face repository, as fetched once and kept in model-cards.json: task and tags, or nothing
/// when it was never fetched or the repository had no card.
std::optional<std::pair<std::string, std::vector<std::string>>> cached_card(const std::string& repository, const fs::path& home = data_home());
/// Fetches, once each, the cards of local models whose folder names their Hugging Face repository (Mason's downloads
/// and the Hugging Face cache, "models--<org>--<name>"). `fetch` returns the repository's API entry; left empty it
/// asks Hugging Face. A repository that could not be read is remembered too, so it is not asked again.
void fetch_cards(const std::vector<LocalModel>& models, const fs::path& home = data_home(), const std::function<json(const std::string&)>& fetch = nullptr);
/// Up to `limit` tags that say what a model is for, in words ("OCR", "documents"), skipping format, licence, region and base-model tags.
std::vector<std::string> meaningful_tags(const std::string& pipeline_tag, const std::vector<std::string>& tags, size_t limit = 3, const std::string& identity = "");
/// The card declares a specialty that is not coding or chat (OCR, speech, embeddings): such a model is not counted as ready for coding.
std::string card_specialty(const DeclaredAbilities& declared);
/// What a model is for in a list row: its card's specialty when it has one ("OCR · reads images"), else the file's own role label.
std::string role_label(const LocalModel& model, const DeclaredAbilities& declared);

/// "256K", "1M": a context size in binary thousands of tokens (262,144 is 256K), as every context size is shown.
std::string context_words(int64_t tokens);
/// "27.3B", "494M".
std::string parameter_words(int64_t parameters);
/// The chips in groups by who declared them. A model that declares nothing has one group with "Not declared".
std::vector<AbilityGroup> chips(const DeclaredAbilities& declared);
/// The chips on one line per group: "Declared by its Hugging Face entry: Reads images · Calls tools · 27.3B parameters".
std::vector<std::string> chip_lines(const DeclaredAbilities& declared);
/// "Declared by the model file and llama.cpp", "Declared by its model card" and the others, by source.
std::string source_label(const std::string& source);

// ---- which record a model's runs go to --------------------------------------------------------------------------

/// The record key of a local file: its file name, lower case.
std::string key_of_file(const std::string& path);
/// Tells which file a server Mason started is running, so its runs are kept under the file's key.
void register_server(const ModelEndpoint& endpoint, const std::string& path);
/// The record key for a model reached at this endpoint: the file's key when Mason started it, else "endpoint|model id".
std::string key_for(const ModelEndpoint& endpoint);
/// The record key for whatever is behind a chat model, through role wrappers; its name in lower case when it has no endpoint.
std::string key_for(ChatModel& model);

}  // namespace abilities

// ---- the track record -------------------------------------------------------------------------------------------

struct ContextRecord {
    int starts = 0, start_failures = 0;
    std::string last_start_error;
    std::optional<double> memory_gib;
    int runs = 0, peak_prompt_tokens = 0, compactions = 0, ran_out_of_room = 0;
    /// Compactions that only cleared old tool results, with no summary (docs/design/run-fixes.md §3); `compactions`
    /// counts the summaries.
    int cleared = 0;
};

struct ToolTally {
    int ok = 0, failed = 0;
};

/// One model's record of real runs on this computer, kept in model-records.json in the data home.
struct ModelRecord {
    std::string name;
    struct Coding { int runs = 0, completed = 0, stopped = 0, failed = 0; } coding;
    struct ComputerUse { int steps = 0, worked = 0; } computer_use;
    /// Tasks the model took as a helper of another run (delegate_task), and how many it finished.
    struct Helper { int runs = 0, done = 0; } helper;
    std::map<std::string, ToolTally> tools;  ///< by family: read, search, edit, command, page, desktop, web, other
    std::map<std::string, int> caught;        ///< by ledger kind
    std::map<int, ContextRecord> contexts;    ///< by context size in tokens
    /// Runs that had each built-in skill added to their context, and how many of them completed
    /// (docs/design/harness-like-codex-claude.md §2), so we can see later whether small models need them.
    std::map<std::string, ToolTally> skills;  ///< ok: completed, failed: did not
    /// Mason's coding test (docs/design/models-page.md), kept as jobs.test: {"runs", "finished", "seconds", "toolsRight",
    /// "toolsWrong", "toolsFixed", "passing", "of", "tokensPerSecond", "at"}. Null when the model was never tested.
    json test = nullptr;
    std::string updated;
    int caught_total() const;
};

namespace records {

constexpr const char* kFile = "model-records.json";
constexpr int kAgentMinimum = 16384;
constexpr const char* kNoRuns = "No runs yet. This fills in as you use the model.";

json to_json(const ModelRecord& record);
ModelRecord from_json(const json& value);
std::map<std::string, ModelRecord> load(const fs::path& home = data_home());
std::optional<ModelRecord> find(const std::string& key, const fs::path& home = data_home());
/// Adds `delta`'s counts to `into`; the name and the latest start error and memory come from `delta` when it has them.
void merge(ModelRecord& into, const ModelRecord& delta);
/// Reads the file again, applies `change` to one model's record, and writes it atomically. The app and the command
/// line may both write; each re-reads under a lock first, so neither loses the other's runs.
void update(const fs::path& home, const std::string& key, const std::function<void(ModelRecord&)>& change);

/// Which family a tool belongs to: read, search, edit, command, page, desktop, web or other.
std::string tool_family(const std::string& tool);
/// What one request added to the coding model's record: its outcome, the tools it used, what Mason caught and the
/// context it ran in (`window`, 0 when not known).
ModelRecord from_turn(const Session& session, size_t turn, int window, const std::string& name);
/// Records the latest request of the session for the model with this key.
void record_run(const fs::path& home, const std::string& key, const std::string& name, const Session& session, int window);
/// Records a helper's task (the helper session's only request) under the job "helper": one run, done or not, and its
/// tools and what Mason caught added to the model's totals. It is not counted as a coding run.
void record_helper(const fs::path& home, const std::string& key, const std::string& name, const Session& helper, bool done);
/// Records a server start at a context size: whether it started, why not, and the memory it took when known.
void record_start(const fs::path& home, const std::string& key, const std::string& name, int context, bool started, const std::string& error, std::optional<double> memory_gib);

/// A job a model can take, and where it stands for this model.
struct JobState {
    std::string job;    ///< "Coding agent", "Visual checks", "Computer use"
    bool possible = false;
    std::string state;  ///< "Not declared", "Declared · not tried yet", "Works through Mason's action format", or the record
};
std::vector<JobState> jobs(const DeclaredAbilities& declared, const ModelRecord* record);

/// A row of the track record: a label, what it says, and the share for a bar when there is one.
struct TrackRow {
    std::string label, value;
    std::optional<double> share;
};
/// "Track record here · from your last N runs", or the empty-record line.
std::string track_heading(const ModelRecord* record);
std::vector<TrackRow> track(const ModelRecord& record);

/// For the agent readiness panel: per job, the best model by record then declaration, or what is missing.
struct Readiness {
    std::string job;      ///< "Coding agent", "Visual checks", "Computer use"
    std::string best;     ///< The model's name, or empty when none can take the job
    std::string why;      ///< "Completed 3 of 4 runs", "Declared · not tried yet"
    std::string missing;  ///< "No model that reads images", when no model can take the job
};
/// The search that finds GGUF models whose card declares image input, for the Discover link.
constexpr const char* kImageSearch = "task:image-text-to-text";
std::vector<Readiness> readiness(const std::vector<LocalModel>& models, const fs::path& home = data_home());
/// Models whose card declares a specialty other than coding, as "name · Card: OCR"; they are not counted as ready for coding.
std::vector<std::string> specialties(const std::vector<LocalModel>& models, const fs::path& home = data_home());

/// A model that reads images, for the choice offered when computer use or visual checks are turned on.
struct ImageCandidate {
    LocalModel model;
    std::string state;  ///< Its record for the job, or "not tried for this yet"
};
/// "<model> doesn't read images (its model file says text only). Computer use and visual checks need a model that does."
/// Empty when the model declares image input.
std::string image_warning(const std::string& name, const DeclaredAbilities& declared);
/// The models here that declare image input, each with its record for `job` ("visual" or "computerUse").
std::vector<ImageCandidate> image_models(const std::vector<LocalModel>& models, const std::string& job, const fs::path& home = data_home());

/// The context to suggest: the largest size of at least 16K that fits, up to 128K (kSuggestedContextCap), else 0.
int suggest_context(const std::vector<int>& sizes, const std::function<bool(int)>& fits);
/// docs/design/run-fixes.md §3: the context to start a model at. The largest size up to 128K and the declared capacity
/// that is known to fit from the record (it started there), else estimated to fit, else, when there is no estimate, not
/// yet recorded as failing to start. A start at one size says that size fits, not that larger ones do not. When nothing
/// qualifies, recommend()'s answer (the CPU, or a small starting point).
Recommendation suggest(const MemoryProfile& profile, const MemoryReading& memory, const ModelRecord* record);
/// A start that failed for memory is tried again at half the size, down to this.
constexpr int kStepDownFloor = 32768;
/// A start error that says the model did not fit in memory.
bool memory_failure(const std::string& error);
/// "Started at 64K: 128K did not fit in the graphics card's memory."
std::string stepped_down(int started, int failed);
/// Below 16K the agent has no room to work, unless a run there did not run out of room.
bool too_small(int tokens, const ModelRecord* record);
/// What to say beside a size: the record at that size, else `estimate` when it is a real one for this size, else
/// "memory measured when started". Below the agent minimum, "too small for the agent" leads.
std::string context_note(int tokens, const ModelRecord* record, const std::string& estimate = "");
/// "21.4K": prompt tokens in thousands, one decimal.
std::string thousands(int tokens);

}  // namespace records

}  // namespace mason
