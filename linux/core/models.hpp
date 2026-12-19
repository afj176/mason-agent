// Models on this computer: the files, the llama.cpp runtime that runs them, a server process for one of them,
// and the Hugging Face hub for finding more. Mason reaches the internet only for these, and only when asked.
#pragma once
#include <chrono>
#include <ctime>
#include <map>
#include <set>

#include "model.hpp"

namespace mason {

struct LocalModel {
    std::string name, path;
    int64_t bytes = 0;
    std::string source;
    /// True for a folder of Transformers weights rather than a GGUF file.
    bool transformers = false;
    /// Why the file can't be run whatever the engine ("The file is cut short."), or empty. It is listed all the same.
    std::string problem = "";

    /// coding, vision, projector, embeddings or reranker.
    std::string role() const;
    /// Exclude known non-chat model IDs from automatic server selection without probing files.
    static bool chat_name(const std::string& name);
    /// What the agent can do with this file, in plain words. Every file is listed with one of these; none are hidden.
    std::string verdict() const;
    bool startable() const;
    /// The mmproj file of a vision model, if any: beside it, else one folder up (projector_for).
    std::string projector() const;
    /// What it is to the agent, in a few words: "Coding agent", "Coding agent · vision", "Embeddings".
    std::string role_label() const;
    /// The Hugging Face repository it came from (OWNER/NAME), when the path says: Mason's downloads or the
    /// Hugging Face cache. Empty when not known.
    std::string repository() const;
};

/// The projector (mmproj) for GGUF weights: one beside them, as before; else, when the weights sit in a subfolder of a
/// Hugging Face snapshot or in a folder named for a quantisation, one in the parent folder with a generic name
/// (mmproj.gguf, mmproj-F16/BF16/F32.gguf, mmproj-model-…) or a name that shares the model's stem, F16 first
/// (docs/design/run-fixes.md §4). Empty when there is none.
std::string projector_for(const fs::path& weights);

/// Runs a small helper program and returns what it printed, or nothing when it is missing or fails.
std::string program_output(const std::vector<std::string>& arguments);

/// Where new downloads go: Mason's own folder, or the one the user chose.
fs::path download_folder();
/// `/models folders` and the Files and folders page: "add" or "remove" a folder, "downloads" to one, "common" "on" or
/// "off". Throws Error in plain words. Nothing is moved or deleted.
void change_model_folder(const std::string& action, const std::string& value);
/// A folder Mason looks for models in.
struct ModelFolder {
    enum class Kind { Mason, Usual, Earlier, Added };
    Kind kind;
    std::string name;  ///< "Mason's folder", "Hugging Face", or the path of an added one, with ~ for the home folder
    fs::path path;
};
/// Mason's folder, the usual places when they are on (the Hugging Face cache, LM Studio, llama.cpp's cache), folders
/// downloads went to before, and the ones the user added. A folder named twice is listed once.
std::vector<ModelFolder> model_folders();
/// The names of the usual places: "Hugging Face, LM Studio, llama.cpp, ~/models".
std::string usual_places();
/// Whether a model's file lies in a folder.
bool in_folder(const LocalModel& model, const fs::path& folder);
/// The vision companion files that load with a model in the list: part of that model, not models of their own.
std::set<std::string> companion_files(const std::vector<LocalModel>& models);
/// Every model file in the folders. None is left out: one Mason can't run says why.
std::vector<LocalModel> scan_models(const std::vector<ModelFolder>& folders = model_folders());

/// Memory a model may use: 85% of free NVIDIA video memory when there is some, else half of the computer's memory.
int64_t memory_budget_bytes();
std::string memory_budget_source();
/// Weights plus working memory for an 8K context: about 15% of the weights plus 1.5 GiB.
int64_t memory_needed_bytes(int64_t weights);
bool memory_fits(int64_t weights);

namespace llama {
/// Where Mason's llama.cpp builds come from: upstream llama.cpp plus the TQ1_S weight type (ternary models), released
/// with the same tags and file names as ggml-org/llama.cpp, until upstream has TQ1_S. Every runtime address derives from it.
constexpr const char* kRepository = "afj176/llama.cpp";
/// GitHub's API for the repository's releases, ending in a slash: append `latest` or `tags/<tag>`.
std::string releases_api();
/// The only download address a release file may have: https://github.com/<repository>/releases/download/<tag>/<name>.
std::string download_url(const std::string& tag, const std::string& name);
/// The release page of one tag, and of the newest release.
std::string release_page(const std::string& tag);
std::string latest_page();
fs::path managed_folder();
/// The file in a managed build's top folder that names the repository Mason installed it from: kRepository, nothing else.
constexpr const char* kSourceFile = "mason-source.txt";
/// Whether the runtime is a managed build from kRepository: its top folder holds kSourceFile naming it. A managed build
/// without the file, or naming another repository, came from ggml-org through an older Mason and can't read TQ1_S.
bool from_release_repository(const std::string& runtime);
/// llama-server the user chose in settings, else from a build Mason installed (managed_builds order), else from PATH.
/// A build the user chose is never shadowed by a managed one. Empty when there is none.
std::string find();
/// The managed build folders: those from kRepository first, then the others (from ggml-org, by an older Mason); within
/// each, the newest build number first.
std::vector<fs::path> managed_builds();
/// The build number in a tag or folder name ("b7102", "b7102-2"), or 0 when it has none.
int build_number(const std::string& tag);
/// The build number of a runtime path Mason installed (…/llama.cpp/b7102/…), or 0 for any other path.
int build_of(const std::string& runtime);
/// Whether the runtime is one Mason installed and manages.
bool managed(const std::string& runtime);
/// "Vulkan" or "CPU" for a managed build, from the libraries beside it.
std::string backend_of(const std::string& runtime);
struct Release {
    std::string tag, asset, url, sha256;
    int64_t size = 0;
    /// The release page on GitHub.
    std::string page;
    int build() const { return build_number(tag); }
};
/// The release asset for this computer: the Vulkan build when a GPU and the Vulkan loader are present, else the CPU build.
std::string asset_suffix();
/// The newest non-draft, non-prerelease release in GitHub's list that has a pinned asset with `suffix`. Nothing when none has.
std::optional<Release> parse_releases(const std::string& body, const std::string& suffix);
/// Resolve the stable release. Fetch receives zero for metadata or the exact size of nightly-tag.txt.
Release resolve_release(const std::string& suffix, const std::function<std::string(const std::string&, int64_t)>& fetch);
Release latest(const CancelToken& cancel = nullptr);
/// Downloads the release, checks its SHA-256 when GitHub publishes one, unpacks it (unpack) and returns the llama-server
/// path. A build of the release already here is used as it is (installed_build). Older builds are kept.
std::string install(const Release& release, const std::function<void(const std::string&)>& progress, const CancelToken& cancel = nullptr);
/// The llama-server of this release's build already here from kRepository, that nothing runs: the install it saves.
/// Empty when there is none; a folder of the same tag from ggml-org never counts, whatever its number.
std::string installed_build(const Release& release);
/// Unpacks a downloaded archive of the release into a folder of its own and writes kSourceFile there. A folder in use,
/// or one from another repository, is never touched: the build gets a fresh name beside it. Returns llama-server.
std::string unpack(const Release& release, const fs::path& archive, const std::function<void(const std::string&)>& progress = nullptr);
/// Removes builds from kRepository older than `kept` (itself from kRepository) that no running process uses, once the
/// new build has served a reply. A build from another repository (ggml-org's, by an older Mason) is never removed.
void prune_older(const std::string& kept);

/// The architectures a llama.cpp build can load, read from the bytes of its libllama (or llama-server when it is
/// linked in one piece): every architecture name llama.cpp knows is stored there as text.
struct Library {
    std::string bytes;
    /// The bytes look like a llama.cpp library (they name the common architectures).
    bool valid() const;
    bool names(const std::string& architecture) const;
};
/// The libllama beside a llama-server (or in ../lib), else the server itself.
fs::path library_path(const std::string& runtime);
Library read_library(const std::string& runtime);
/// Whether this build can load the architecture: nothing when it can't be told.
std::optional<bool> loads(const Library& library, const std::string& architecture);

/// The daily check for a newer llama.cpp, cached in `runtime-check.json` beside `update-check.json`.
struct CheckState {
    std::time_t checked_at = 0;
    std::optional<Release> latest;
};
CheckState load_check(const fs::path& home);
/// Checks when a day has passed (or `force`d). `get` stands in for GitHub in tests. Never throws. Once `cancel` is set
/// the check gives up and records nothing, so the next start asks again.
CheckState check(const fs::path& home, bool force, std::time_t now, const std::function<std::optional<Release>()>& get = nullptr, const CancelToken& cancel = nullptr);
/// The release to offer for this runtime. Never for the user's own build. For a managed build from kRepository, only a
/// higher number than its own (an unknown number never counts as outdated); for a managed build from elsewhere
/// (ggml-org's, by an older Mason), the latest release whatever the numbers, since it can't read TQ1_S.
std::optional<Release> update_for(const std::string& runtime, const CheckState& state);
}  // namespace llama

/// A model's architecture (or one of its weight types) is newer than the llama.cpp build: an update is the way on.
struct RuntimeTooOld : Error {
    /// The message is `runtime_too_old_text(architecture)` unless `text` is given. `architecture` is empty when the
    /// build refused a weight type rather than the architecture.
    RuntimeTooOld(const std::string& architecture, const std::string& runtime, const std::string& text = "");
    std::string architecture, runtime;
};
/// `This llama.cpp can't run <arch> models yet. Update llama.cpp and try again.`
std::string runtime_too_old_text(const std::string& architecture);
/// The words when llama.cpp refused a weight type it doesn't know ("tensor 'x' has invalid ggml type 150").
constexpr const char* kCantReadWeights = "This llama.cpp can't read this model's weight type yet. Update llama.cpp and try again.";
/// Reads why llama-server stopped from its log: an architecture or weight type it doesn't know, out of GPU memory, or
/// its last line. Empty when the log says nothing useful. `architecture` receives the unknown architecture when that was
/// the cause; `weight_type` is set when a weight type it doesn't know was.
std::string load_failure(const std::string& log_tail, std::string* architecture = nullptr, bool* weight_type = nullptr);

/// After a server lists the model: poll /health until 200 (503 is still loading; 404 is an older build, which goes on),
/// then send one warm-up reply (`Reply with OK.`, 8 tokens) and retry it on 503 or a timeout, until `deadline`.
/// `warming` is told when the warm-up starts. Throws Error with the reason when it fails, Cancelled when cancelled.
void wait_until_ready(const ModelEndpoint& endpoint, std::chrono::steady_clock::time_point deadline, const CancelToken& cancel,
                      const std::function<void()>& warming = nullptr, const std::function<bool()>& alive = nullptr, bool warm_up = true);
/// Whether nothing on this computer listens on the port (it can be bound on 127.0.0.1).
bool port_free(int port);
/// The first loading percentage in a llama-server log line ("… 62%"), or -1.
int load_percent(const std::string& line);

/// Models kept as Hugging Face Transformers folders (config.json, a tokenizer and .safetensors weights). They are
/// served by a small Python program that ships with Mason, in a Python environment the user already has with PyTorch
/// and Transformers installed. Nothing is downloaded and no code from the model folder is run.
namespace transformers {
/// The folder holding Serve-Transformers.py: beside the program as installed, or `MASON_TRANSFORMERS_DIR`. Empty when missing.
fs::path script_folder();
/// The Python to use: `MASON_PYTHON`, the one the user chose, else the first python3 on the PATH. Empty when there is none.
std::string python();
/// Where PyTorch runs the model: an NVIDIA GPU where its driver is installed, else the CPU.
std::string device(bool cpu_only = false);
/// True for a folder with a model config, a tokenizer and safetensors weights.
bool is_model_folder(const fs::path& folder);
LocalModel describe(const fs::path& folder, const std::string& source);
/// A model folder the user names. Throws Error when it is not one.
LocalModel model_at(const std::string& path);
/// Checks the folder and the Python environment without loading the weights, and says what was found.
std::string check(const LocalModel& model, bool cpu_only = false, const CancelToken& cancel = nullptr);
}  // namespace transformers

/// One llama-server process owned by this app or command line session. It stops when stopped, when this object goes
/// away, and when the owning process exits for any reason.
/// The steps of starting a model, in order, as the command line shows them.
inline const char* const kStartStages[] = {"inspect", "load", "check", "ready"};

/// llama-server's prompt batch and microbatch (docs/design/harness-speed.md §4): 2048/1024 on the GPU, 2048/512 on
/// the CPU. The memory estimate allows for the microbatch's compute buffer.
constexpr int kPromptBatch = 2048, kGpuMicrobatch = 1024, kCpuMicrobatch = 512, kCacheReuse = 256;
/// The llama-server command line for a model: context, layers on the GPU or none, batch sizes and --cache-reuse.
std::vector<std::string> launch_arguments(const std::string& runtime, const std::string& model, int port, const std::string& alias, int context, bool cpu_only);

struct CachePlan {
    std::string kv = "f16";
    int layers = -1;
    void validate(int blocks) const;
    void apply(std::vector<std::string>& args) const;
};

class ModelServer {
public:
    /// Starts the model and waits until the server lists it, up to five minutes. Progress carries the last log line while it loads.
    /// A context of 0 uses the suggestion for this computer's free memory. `stage` hears each step as it begins:
    /// 0 inspect, 1 load, 2 check, 3 ready.
    static std::unique_ptr<ModelServer> start(const LocalModel& model, const std::string& runtime, int context, bool cpu_only,
                                              const std::function<void(const std::string&)>& progress, const CancelToken& cancel = nullptr,
                                              const std::function<void(int)>& stage = nullptr, CachePlan cache = {});
    ~ModelServer();
    ModelServer(const ModelServer&) = delete;
    ModelServer& operator=(const ModelServer&) = delete;
    bool running() const;
    void stop();

    LocalModel model;
    ModelEndpoint endpoint;
    int context = 0;
    bool cpu_only = false;
    CachePlan cache;
    fs::path log;
    /// Said once it started, when it started at a smaller size than asked: "Started at 64K: 128K did not fit in the
    /// graphics card's memory." (docs/design/run-fixes.md §3).
    std::string note;
private:
    ModelServer() = default;
    static std::unique_ptr<ModelServer> start_process(const LocalModel& model, const std::string& runtime, int context, bool cpu_only,
                                                      const std::function<void(const std::string&)>& progress, const CancelToken& cancel, const std::function<void(int)>& stage, CachePlan cache);
    static std::unique_ptr<ModelServer> start_transformers(const LocalModel& model, int context, bool cpu_only, const std::function<void(const std::string&)>& progress, const CancelToken& cancel,
                                                           const std::function<void(int)>& stage);
    int pid_ = 0;
};

struct RunningServer {
    std::string name;
    ModelEndpoint endpoint;
};
/// Local OpenAI-compatible servers that are already running: llama.cpp, LM Studio, Ollama and Mason's own.
std::vector<RunningServer> detect_servers();

/// The models Mason has loaded and which one is in use (docs/design/models-page.md). Each stops when it is unloaded,
/// and all of them when this goes away. Not for use from two threads.
class LoadedModels {
public:
    using Server = std::shared_ptr<ModelServer>;
    const std::vector<Server>& all() const { return servers_; }
    bool empty() const { return servers_.empty(); }
    /// The one in use, or null when none is loaded or a connected server's model is in use.
    ModelServer* in_use() const;
    ModelServer* find(const std::string& path) const;
    ModelServer* find(const ModelEndpoint& endpoint) const;
    /// Before `path` is loaded: stops the one in use unless `alongside`, and the one already running that file.
    void make_room(const std::string& path, bool alongside);
    /// A model that has started: it is the one in use, unless it was loaded alongside another that is.
    void add(Server server, bool alongside);
    /// Uses a loaded model. False when it is not loaded.
    bool use(const std::string& path);
    /// A connected server's model is in use: the loaded ones stay loaded.
    void use_none() { in_use_.clear(); }
    /// Stops one. When it was in use, the one used before it is in use next, if any is left.
    void unload(const std::string& path);
    /// Forgets servers whose process has ended. True when there were any.
    bool drop_ended();
    void clear();

private:
    void leave(const std::string& path);
    std::vector<Server> servers_;  ///< the latest used last
    std::string in_use_;           ///< its path
};

/// What the app and command line remember between launches.
struct Preferences {
    std::optional<ModelEndpoint> last_endpoint;
    std::string last_model_path;
    int last_context = 0;
    /// `by_hand`: the cache and layers were chosen in the terminal (--kv, --gpu-layers, cpu), so Mason keeps them as they are
    /// instead of placing the model again for the memory free now.
    struct Setup { int context; bool cpu; CachePlan cache{}; bool by_hand = false; };
    std::map<std::string, Setup> setups;
    bool last_cpu = false;
    CachePlan last_cache;
    /// The Python that serves Transformers models, when the user chose one.
    std::string python;
    /// The user's own llama-server, when they chose one; it is used before any build Mason installed.
    std::string runtime;
    /// Folders and drives the user added to the library (Models › Library › Add a folder or drive…).
    std::vector<std::string> model_folders;
    /// "Show full step details" in a session's ⋯ menu: every step under "Worked …" opens with its full output.
    bool full_step_details = false;
    /// The step limit the user chose (1–500), or 0 for the default: no limit, for every run (Agent::step_limit,
    /// docs/design/harness-like-codex-claude.md §1). A saved 200, the old default, reads as 0.
    int step_limit = 0;
    /// The time limit for one request in minutes (docs/design/agent-loop.md §8); 0, the default, is none.
    int time_limit_minutes = 0;
    /// The thread's width beside a session's side panel, chosen by dragging the seam; 0 is the spec's 520 px
    /// (thread-first.md §3).
    int thread_beside_panel = 0;
    /// The sidebar's width when open, dragged at its edge (200–400); 0 is 252 px.
    int sidebar_width = 0;
    /// The list of changed files beside the diff in the Changes panel; 0 is 220 px.
    int changes_list_width = 0;
    /// The size of the window Chat's Preview opens in, as last left; 0 is 720 × 520.
    int chat_preview_width = 0, chat_preview_height = 0;
    /// Also look for models in the usual places.
    bool include_common = true;
    /// Where new downloads go when the user chose a folder, and where they went before: still looked in.
    std::string model_destination;
    std::vector<std::string> previous_downloads;
    static Preferences load();
    void save(bool report_failure = false) const;
};

// ---- Hugging Face ----------------------------------------------------------------------------------------------

struct HubModel {
    std::string id;
    int64_t downloads = 0, likes = 0;
    std::vector<std::string> tags;
    std::string task;
    bool gated = false;
    /// The search listing's own entry (its gguf block, task and tags), so declared abilities show in the list itself.
    json entry = nullptr;
    /// When the repository last changed (ISO), when the listing says.
    std::string modified = "";
    bool is_gguf() const;
    /// What the agent could do with this repository. Shown for every result.
    std::string verdict() const;
};

struct HubBuild {
    /// The file, or a split model's first part (the one llama.cpp is given).
    std::string file;
    /// All of it: a split model counts every part.
    int64_t bytes = 0;
    std::string sha256;
    /// A split model's parts in order (each with its own size and SHA-256); empty for a single file.
    std::vector<HubBuild> parts = {};
    std::string quant() const;
    bool is_projector() const;
    /// The files a download fetches: the parts of a split model, else the file itself.
    std::vector<HubBuild> files() const;
};

struct HubRepository {
    std::string id, revision, license;
    bool gated = false;
    std::vector<HubBuild> builds;
    /// What the model card declares: its task (pipeline_tag) and tags, kept with a download.
    std::string pipeline_tag = "";
    std::vector<std::string> tags = {};
    /// What the Hugging Face entry declares (its gguf block, task and tags), as JSON, before anything is downloaded.
    json entry = nullptr;
    /// Every variant of the model: one per single file and one per split model (its parts grouped, wherever they are in
    /// the repository), plus projectors and prediction heads, which the Discover table leaves out as rows. Smallest
    /// first. Importance-matrix files are not models and are not listed.
    /// Best quality first; the first single-file build that fits the memory budget.
    std::optional<HubBuild> suggested(int64_t budget = memory_budget_bytes()) const;
    /// The card's task is image-text-to-text: a download takes the projector along (docs/design/run-fixes.md §4).
    bool reads_images() const { return pipeline_tag == "image-text-to-text"; }
    /// The projector a download takes along: F16, else BF16, else F32, else the smallest. Nothing when there is none.
    std::optional<HubBuild> projector() const;
};

/// A publisher whose GGUF conversions are widely used (Qwen, unsloth, bartowski, ggml-org …), from the repository id.
bool widely_used_publisher(const std::string& id);
/// One repository's card as Hugging Face lists it: its task (pipeline_tag) and tags.
json hub_card(const std::string& id, const CancelToken& cancel = nullptr);
/// Every matching repository, GGUF builds first. Nothing is filtered out; each result carries a verdict. "task:<task>"
/// lists GGUF builds by declared task, "author:<publisher>" one publisher's GGUF repositories, most downloaded first.
std::vector<HubModel> hub_search(const std::string& query, const CancelToken& cancel = nullptr);
/// The repository's GGUF builds (single files and split models) with sizes and hashes, pinned to its current commit.
HubRepository hub_inspect(const std::string& id, const CancelToken& cancel = nullptr);
/// The variants among a repository's files (Hugging Face's "siblings" with their lfs size and SHA-256), as hub_inspect lists them.
std::vector<HubBuild> hub_builds(const json& siblings);
/// Downloads one build into Mason's model folder and verifies it against the hash Hugging Face publishes. Returns the file.
fs::path hub_download(const HubBuild& build, const HubRepository& repository, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel = nullptr);

}  // namespace mason
