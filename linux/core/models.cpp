#include "models.hpp"
#include "downloads.hpp"
#include "abilities.hpp"
#include "model_sizes.hpp"
#include "saved_file.hpp"

#include <algorithm>
#include <chrono>
#include <future>
#include <map>
#include <mutex>
#include <set>
#include <thread>
#include <utility>
#include <arpa/inet.h>
#include <fcntl.h>
#include <poll.h>
#include <sys/prctl.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>

#include "engine_devices.hpp"
#include "model_card.hpp"
#include "model_memory.hpp"
#include "programs.hpp"
#include "saved_prompts.hpp"
#include "shell.hpp"
#include "rx.hpp"

namespace mason {

// ---- local model files -----------------------------------------------------------------------------------------

std::string projector_for(const fs::path& weights) {
    if (weights.empty() || !weights.has_parent_path()) return "";
    std::error_code failure;
    for (fs::directory_iterator it(weights.parent_path(), failure), end; !failure && it != end; it.increment(failure)) {
        const std::string file = to_lower(it->path().filename().string());
        if (starts_with(file, "mmproj") && ends_with(file, ".gguf")) return it->path().string();
    }
    // docs/design/run-fixes.md §4: Hugging Face repositories often keep one projector at the top, with each quant in a
    // folder of its own. From a subfolder, the parent's projector is taken when its name is generic or shares the
    // model's stem.
    const fs::path parent = weights.parent_path().parent_path();
    if (parent.empty() || parent == weights.parent_path()) return "";
    // Only from a Hugging Face snapshot, or from a folder named for a quantisation (a folder of one model's quants).
    const bool snapshot = parent.parent_path().filename() == "snapshots";
    const bool quant_folder = !quant_in_name(weights.parent_path().filename().string()).empty();
    if (!snapshot && !quant_folder) return "";
    // The model's stem: its name without the shard suffix, the quantisation and what follows it.
    std::string stem = to_lower(weights.stem().string());
    static const rx::regex shard("-\\d{5}-of-\\d{5}$");
    stem = rx::regex_replace(stem, shard, "");
    if (const std::string quant = to_lower(quant_in_name(stem)); !quant.empty()) {
        const size_t at = stem.find(quant);
        if (at != std::string::npos) stem = stem.substr(0, at);
    }
    for (const char* tail : {"-ud", "_ud", ".ud"}) {
        if (ends_with(stem, tail)) stem.erase(stem.size() - 3);
    }
    while (!stem.empty() && (stem.back() == '-' || stem.back() == '_' || stem.back() == '.')) stem.pop_back();
    static const rx::regex generic("^mmproj(-(f16|bf16|f32))?\\.gguf$|^mmproj-model-.*\\.gguf$");
    std::vector<std::string> found;
    for (fs::directory_iterator it(parent, failure), end; !failure && it != end; it.increment(failure)) {
        if (!it->is_regular_file(failure)) continue;
        const std::string file = to_lower(it->path().filename().string());
        if (!starts_with(file, "mmproj") || !ends_with(file, ".gguf")) continue;
        if (rx::regex_match(file, generic) || (stem.size() >= 4 && file.find(stem) != std::string::npos)) found.push_back(it->path().string());
    }
    if (found.empty()) return "";
    // F16 first, then BF16, then F32, as a download picks it.
    std::sort(found.begin(), found.end(), [](const std::string& a, const std::string& b) {
        auto rank = [](const std::string& path) {
            const std::string name = to_lower(fs::path(path).filename().string());
            return name.find("bf16") != std::string::npos ? 1 : name.find("f16") != std::string::npos ? 0 : name.find("f32") != std::string::npos ? 2 : 3;
        };
        return rank(a) != rank(b) ? rank(a) < rank(b) : a < b;
    });
    return found.front();
}

std::string LocalModel::projector() const { return transformers ? "" : projector_for(path); }

static std::string role_from_name(const std::string& name) {
    const std::string lower = to_lower(name);
    if (starts_with(lower, "mmproj") || lower.find("-mmproj") != std::string::npos) return "projector";
    if (lower.find("rerank") != std::string::npos) return "reranker";
    if (lower.find("embed") != std::string::npos || starts_with(lower, "bge-")) return "embeddings";
    return "coding";
}

bool LocalModel::chat_name(const std::string& name) { return role_from_name(name) == "coding"; }

std::string LocalModel::role() const {
    if (transformers) return "coding";
    const auto kind = role_from_name(name);
    return kind == "coding" && !projector().empty() ? "vision" : kind;
}

std::string LocalModel::verdict() const {
    if (!problem.empty()) return problem;
    if (transformers) return "Coding agent · Transformers weights · runs through Python with PyTorch";
    const std::string kind = role();
    if (kind == "coding") return "Coding agent · runs in llama.cpp as a chat model";
    if (kind == "vision") return "Coding agent · vision · runs in llama.cpp with its projector";
    if (kind == "projector") return "Vision companion file · loaded with the chat model beside it";
    if (kind == "embeddings") return "Makes embeddings for search. It can't chat or write code";
    return "Ranks search results. It can't chat or write code";
}

std::string LocalModel::role_label() const {
    if (transformers) return "Coding agent";
    const std::string kind = role();
    if (kind == "coding") return "Coding agent";
    if (kind == "vision") return "Coding agent · vision";
    if (kind == "projector") return "Vision companion";
    if (kind == "embeddings") return "Embeddings";
    return "Reranker";
}

std::string LocalModel::repository() const {
    static const rx::regex valid(R"([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+)");
    const fs::path file(path);
    // The Hugging Face cache names the repository in a folder above: models--org--name/snapshots/…
    for (const fs::path& part : file) {
        const std::string text = part.string();
        if (starts_with(text, "models--")) {
            const std::string id = replace_all(text.substr(8), "--", "/");
            return rx::regex_match(id, valid) ? id : "";
        }
    }
    // Mason's downloads keep each repository in a folder named org--name.
    std::error_code failure;
    const fs::path downloads = fs::weakly_canonical(download_folder(), failure);
    const fs::path folder = fs::weakly_canonical(transformers ? file : file.parent_path(), failure);
    if (!failure && folder.parent_path() == downloads) {
        const std::string name = folder.filename().string();
        const size_t split = name.find("--");
        if (split != std::string::npos && split > 0) {
            const std::string id = name.substr(0, split) + "/" + name.substr(split + 2);
            return rx::regex_match(id, valid) ? id : "";
        }
    }
    return "";
}

bool LocalModel::startable() const {
    const std::string kind = role();
    return problem.empty() && (kind == "coding" || kind == "vision");
}

fs::path download_folder() {
    const fs::path path = Preferences::load().model_destination;
    return path.is_absolute() ? path : data_home() / "Models";
}

namespace {
/// A folder as it is kept and compared: absolute, ~ opened, links and a closing slash taken out.
std::string folder_path(const std::string& typed) {
    std::string text = trim(typed);
    if (text.size() > 1 && (text.front() == '"' || text.front() == '\'') && text.back() == text.front()) text = text.substr(1, text.size() - 2);
    if (text == "~") text = home_dir();
    else if (starts_with(text, "~/")) text = home_dir() + text.substr(1);
    std::error_code failure;
    const fs::path absolute = fs::absolute(text, failure);
    const fs::path real = fs::weakly_canonical(absolute, failure);
    fs::path path = (failure ? absolute : real).lexically_normal();
    if (path.filename().empty() && path.has_relative_path()) path = path.parent_path();
    return path.string();
}
bool same_folder(const std::string& a, const std::string& b) { return folder_path(a) == folder_path(b); }
}  // namespace

void change_model_folder(const std::string& action, const std::string& value) {
    Preferences prefs = Preferences::to_change();
    const auto same = [](const std::string& path) { return [path](const std::string& other) { return same_folder(other, path); }; };
    if (action == "common" && (value == "on" || value == "off")) {
        prefs.include_common = value == "on";
    } else if (!trim(value).empty() && (action == "add" || action == "remove" || action == "downloads")) {
        const std::string path = folder_path(value);
        std::error_code failure;
        if (action == "remove") {
            if (std::erase_if(prefs.model_folders, same(path)) + std::erase_if(prefs.previous_downloads, same(path)) == 0) throw Error("Mason is not looking in " + path + " because you added it.");
        } else if (!fs::is_directory(path, failure)) {
            throw Error("Choose an existing folder.");
        } else if (action == "add") {
            if (std::none_of(prefs.model_folders.begin(), prefs.model_folders.end(), same(path))) prefs.model_folders.push_back(path);
        } else {
            const std::string before = download_folder().string();
            if (same_folder(before, path)) return;
            if (!downloads::unfinished().empty()) throw Error("Finish or cancel pending downloads first.");
            if (::access(path.c_str(), W_OK | X_OK) != 0) throw Error("Mason can't save files in that folder.");
            const bool used_before = std::erase_if(prefs.previous_downloads, same(path)) > 0 || same_folder(path, (data_home() / "Models").string());
            if (!used_before && !fs::is_empty(path, failure)) throw Error("Choose an empty folder for Mason downloads.");
            prefs.previous_downloads.push_back(before);
            prefs.model_destination = path;
        }
    } else {
        throw Error("Use /models folders [add PATH | remove PATH | downloads PATH | common on|off].");
    }
    prefs.save(true);
}

namespace {
std::vector<ModelFolder> usual_folders() {
    const fs::path home = home_dir();
    const auto usual = ModelFolder::Kind::Usual;
    std::vector<ModelFolder> folders = {
        {usual, "Hugging Face", home / ".cache/huggingface/hub"}, {usual, "LM Studio", home / ".lmstudio/models"},   {usual, "LM Studio", home / ".cache/lm-studio/models"},
        {usual, "llama.cpp", home / ".cache/llama.cpp"},          {usual, "~/models", home / "models"},
    };
    if (const char* custom = std::getenv("HF_HOME"); custom && *custom) folders.push_back({usual, "Hugging Face", fs::path(custom) / "hub"});
    return folders;
}
}  // namespace

std::vector<ModelFolder> model_folders() {
    const Preferences prefs = Preferences::load();
    std::vector<ModelFolder> folders = {{ModelFolder::Kind::Mason, "Mason's folder", download_folder()}};
    const auto add = [&](ModelFolder folder) {
        const bool known = std::any_of(folders.begin(), folders.end(), [&](const ModelFolder& other) { return same_folder(other.path.string(), folder.path.string()); });
        if (!known) folders.push_back(std::move(folder));
    };
    const auto named = [](const std::string& path) { return starts_with(path, home_dir() + "/") ? "~" + path.substr(home_dir().size()) : path; };
    for (const std::string& path : prefs.model_folders) {
        if (!path.empty()) add({ModelFolder::Kind::Added, named(path), path});
    }
    for (const std::string& path : prefs.previous_downloads) {
        if (!path.empty()) add({ModelFolder::Kind::Earlier, same_folder(path, (data_home() / "Models").string()) ? "Mason's first folder" : named(path), path});
    }
    if (prefs.include_common) {
        for (ModelFolder& folder : usual_folders()) add(std::move(folder));
    }
    return folders;
}

std::string usual_places() {
    std::vector<std::string> names;
    for (const ModelFolder& folder : usual_folders()) {
        if (std::find(names.begin(), names.end(), folder.name) == names.end()) names.push_back(folder.name);
    }
    return join(names, ", ");
}

std::set<std::string> companion_files(const std::vector<LocalModel>& models) {
    std::set<std::string> used;
    for (const LocalModel& model : models) {
        if (model.role() == "vision") used.insert(model.projector());
    }
    return used;
}

int64_t together(const std::vector<const LocalModel*>& models) {
    int64_t all = 0;
    std::set<std::string> readers;
    for (const LocalModel* model : models) all += model->bytes + (!model->reader.empty() && readers.insert(model->reader).second ? model->reader_bytes : 0);
    return all;
}

bool in_folder(const LocalModel& model, const fs::path& folder) {
    const fs::path inside = fs::path(model.path).lexically_relative(folder);
    return !inside.empty() && *inside.begin() != ".." && inside != ".";
}

// The files a link leads to, nearest first. None for a plain file, and a link to a folder is not followed.
static std::vector<fs::path> behind(const fs::path& link) {
    std::vector<fs::path> hops;
    fs::path at = link;
    std::error_code failure;
    for (int hop = 0; hop < 8 && fs::is_symlink(at, failure); hop++) {
        const fs::path to = fs::read_symlink(at, failure);
        if (failure) break;
        at = (to.is_absolute() ? to : at.parent_path() / to).lexically_normal();
        const fs::file_status found = fs::symlink_status(at, failure);
        if (failure || !fs::exists(found) || fs::is_directory(found) || at == link || std::find(hops.begin(), hops.end(), at) != hops.end()) break;
        hops.push_back(at);
    }
    return hops;
}

std::vector<fs::path> trash_paths(const LocalModel& model) {
    std::vector<fs::path> paths = model.transformers ? std::vector<fs::path>{model.path} : gguf_parts(model.path);
    std::vector<fs::path> links = paths;
    std::error_code failure;
    if (model.transformers) {
        links.clear();
        if (!fs::is_symlink(model.path, failure))
            for (fs::directory_iterator it(model.path, failure), end; !failure && it != end; it.increment(failure)) links.push_back(it->path());
        std::sort(links.begin(), links.end());
    }
    for (const fs::path& link : links) {
        for (const fs::path& stored : behind(link)) {
            // What a folder's link keeps inside the folder goes with the folder.
            const fs::path inside = stored.lexically_relative(model.path);
            if (model.transformers && !inside.empty() && *inside.begin() != ".." && inside != ".") continue;
            if (std::find(paths.begin(), paths.end(), stored) == paths.end()) paths.push_back(stored);
        }
    }
    return paths;
}

std::vector<LocalModel> scan_models(const std::vector<ModelFolder>& folders) {
    static const rx::regex part(R"(-(\d{5})-of-(\d{5})\.gguf$)", rx::regex::icase);
    std::map<std::string, LocalModel> found;  // by real path, so a cache link and its blob count once
    // The first folder that holds a file names it; a folder inside another doesn't list it again.
    for (const auto& [kind, source, root] : folders) {
        std::error_code failure;
        if (!fs::is_directory(root, failure)) continue;
        for (fs::recursive_directory_iterator it(root, fs::directory_options::skip_permission_denied, failure), end; !failure && it != end; it.increment(failure)) {
            const fs::path file = it->path();
            std::error_code ignored;
            if (file.filename() == "config.json" && transformers::is_model_folder(file.parent_path())) {
                // A folder of Transformers weights: a config, a tokenizer and safetensors files.
                const fs::path real = fs::canonical(file.parent_path(), ignored);
                if (!ignored && !found.count(real.string())) found.emplace(real.string(), transformers::describe(file.parent_path(), source));
                continue;
            }
            if (to_lower(file.extension().string()) != ".gguf" || fs::is_directory(file, ignored)) continue;
            LocalModel model{file.stem().string(), file.string(), 0, source};
            // Parts 2…n of a split model belong to part 1.
            rx::smatch numbered;
            const std::string name = file.filename().string();
            if (rx::regex_search(name, numbered, part) && numbered[1].str() != "00001") {
                std::string first = name;
                first.replace(static_cast<size_t>(numbered.position(1)), 5, "00001");
                if (fs::exists(file.parent_path() / first, ignored)) continue;
                model.problem = "The first part of this model is missing.";
            }
            const fs::path real = fs::canonical(file, ignored);
            if (ignored) {
                model.problem = "The file it points to is missing.";
                found.emplace(file.string(), model);
                continue;
            }
            const auto size = fs::file_size(real, ignored);
            // A split model counts all its parts.
            model.bytes = ignored ? 0 : std::max<int64_t>(static_cast<int64_t>(size), gguf_total_bytes(file));
            if (rx::smatch split; model.problem.empty() && rx::regex_search(name, split, part)) {
                const size_t parts = gguf_parts(file).size(), wanted = static_cast<size_t>(std::stoi(split[2].str()));
                if (parts < wanted) model.problem = "Needs local files: " + std::to_string(parts) + " of " + std::to_string(wanted) + " shards are present.";
            }
            if (model.problem.empty()) model.problem = gguf::incomplete(file);
            if (model.problem.empty() && model.bytes <= 1'000'000) model.problem = "The file is too small to be a model. It may be cut short.";
            found.emplace(real.string(), model);
        }
    }
    std::vector<LocalModel> models;
    for (auto& entry : found) {
        LocalModel& model = entry.second;
        std::error_code failure;
        if (const std::string reader = model.role() == "vision" ? model.projector() : ""; !reader.empty()) {
            const auto size = fs::file_size(reader, failure);
            if (!failure) model.reader = reader, model.reader_bytes = static_cast<int64_t>(size);
        }
        models.push_back(std::move(model));
    }
    std::sort(models.begin(), models.end(), [](const LocalModel& a, const LocalModel& b) {
        const int ka = a.startable() ? 0 : 1, kb = b.startable() ? 0 : 1;
        return ka != kb ? ka < kb : to_lower(a.name) < to_lower(b.name);
    });
    return models;
}

namespace {
/// Raise it when Mason reads something else from a file, so every file is read again.
constexpr int kModelListFormat = 1;
std::mutex recall_lock;
std::set<std::string> recalled;  // the homes whose list was read
}  // namespace

std::optional<ModelList> last_models(const fs::path& home, const std::vector<ModelFolder>& folders) {
    {
        std::lock_guard<std::mutex> guard(recall_lock);
        recalled.insert(home.string());
    }
    std::error_code problem;
    if (!fs::exists(home / kModelListFile, problem)) return std::nullopt;
    try {
        const json saved = json::parse(read_file(home / kModelListFile));
        if (saved.at("format") != kModelListFormat) return std::nullopt;
        ModelList list{saved.at("at").get<std::time_t>(), {}};
        for (const json& one : saved.at("models")) {
            LocalModel model{one.at("name").get<std::string>(), one.at("path").get<std::string>(), one.at("bytes").get<int64_t>(), one.at("source").get<std::string>(), one.at("transformers").get<bool>(), one.at("problem").get<std::string>(), one.value("reader", ""), one.value("reader_bytes", int64_t{0})};
            if (std::any_of(folders.begin(), folders.end(), [&](const ModelFolder& folder) { return in_folder(model, folder.path); })) list.models.push_back(std::move(model));
        }
        gguf::recall(saved.at("headers"));
        return list;
    } catch (const std::exception&) {
    } catch (const gguf::Invalid&) {
    }
    return std::nullopt;
}

std::vector<LocalModel> look_for_models(const fs::path& home, const std::vector<ModelFolder>& folders) {
    bool read = false;
    {
        std::lock_guard<std::mutex> guard(recall_lock);
        read = recalled.count(home.string()) > 0;
    }
    if (!read) last_models(home, folders);
    std::vector<LocalModel> found = scan_models(folders);
    json models = json::array();
    std::set<std::string> files;
    for (const LocalModel& model : found) {
        models.push_back({{"name", model.name}, {"path", model.path}, {"bytes", model.bytes}, {"source", model.source}, {"transformers", model.transformers}, {"problem", model.problem}, {"reader", model.reader}, {"reader_bytes", model.reader_bytes}});
        if (model.transformers) continue;
        for (const fs::path& part : gguf_parts(model.path)) files.insert(part.string());
    }
    try {
        fs::create_directories(home);
        write_file_atomic(home / kModelListFile, json{{"format", kModelListFormat}, {"at", std::time(nullptr)}, {"models", models}, {"headers", gguf::remembered(files)}}.dump(-1, ' ', false, json::error_handler_t::replace));
    } catch (const std::exception&) {
        // Without the file every model is read again next time.
    }
    return found;
}

// ---- memory ----------------------------------------------------------------------------------------------------

std::string program_output(const std::vector<std::string>& arguments, std::chrono::milliseconds limit, bool errors, const CancelToken& cancel) {
    if (arguments.empty()) return "";
    const std::string program = arguments[0].find('/') == std::string::npos ? programs::find(arguments[0]) : arguments[0];
    if (program.empty()) return "";
    std::vector<char*> argv;
    for (const std::string& argument : arguments) argv.push_back(const_cast<char*>(argument.c_str()));
    argv.push_back(nullptr);
    const bool timed = limit.count() > 0;
    int ends[2];
    if (pipe2(ends, O_CLOEXEC) != 0) return "";
    const pid_t child = fork();
    if (child == 0) {
        if (timed) {
            // A group of its own, so that whatever it starts is stopped with it; and it never outlives Mason.
            setpgid(0, 0);
            prctl(PR_SET_PDEATHSIG, SIGKILL);
            const int nothing = open("/dev/null", O_RDWR);
            if (nothing >= 0) { dup2(nothing, 0); if (!errors) dup2(nothing, 2); }
        }
        dup2(ends[1], 1);
        if (errors) dup2(ends[1], 2);
        execv(program.c_str(), argv.data());
        _exit(127);
    }
    close(ends[1]);
    std::string output;
    char buffer[4096];
    const auto deadline = std::chrono::steady_clock::now() + limit;
    bool finished = child >= 0 && !timed;
    // A timed program is asked for more only while there is time; one without a limit is read to its end.
    while (child >= 0) {
        if (timed) {
            if (std::chrono::steady_clock::now() >= deadline || is_cancelled(cancel)) break;
            pollfd waiting = {ends[0], POLLIN, 0};
            if (poll(&waiting, 1, 100) <= 0) continue;
        }
        const ssize_t count = read(ends[0], buffer, sizeof buffer);
        if (count <= 0) { finished = true; break; }
        if (!timed || output.size() < 1024 * 1024) output.append(buffer, static_cast<size_t>(count));
    }
    close(ends[0]);
    if (child < 0) return "";
    int status = 0;
    if (timed) {
        // It has closed its output: it is given the rest of its time to end.
        pid_t ended = 0;
        while (finished && (ended = waitpid(child, &status, WNOHANG)) == 0 && std::chrono::steady_clock::now() < deadline) std::this_thread::sleep_for(std::chrono::milliseconds(5));
        if (ended == child) return WIFEXITED(status) && WEXITSTATUS(status) == 0 ? output : "";
        kill(-child, SIGKILL);
        kill(child, SIGKILL);
        waitpid(child, &status, 0);
        return "";
    }
    if (waitpid(child, &status, 0) < 0 || !WIFEXITED(status) || WEXITSTATUS(status) != 0) return "";
    return output;
}

int64_t memory_budget_bytes() {
    // The one reading of where models run (read_memory), so a suggestion agrees with every page.
    const MemoryReading reading = recent_memory(std::chrono::seconds(60));
    if (!reading.usable()) return 8LL << 30;
    return static_cast<int64_t>(reading.gpu ? reading.free_bytes * 0.85 : reading.total_bytes * 0.5);
}

std::string memory_budget_source() {
    const MemoryReading reading = recent_memory(std::chrono::seconds(60));
    return !reading.gpu ? "system memory" : reading.shared ? "free shared memory" : "free video memory";
}
int64_t memory_needed_bytes(int64_t weights) { return static_cast<int64_t>(weights * 1.15) + 1'610'612'736LL; }
bool memory_fits(int64_t weights) { return memory_needed_bytes(weights) <= memory_budget_bytes(); }

// ---- llama.cpp runtime -----------------------------------------------------------------------------------------

namespace llama {

fs::path managed_folder() { return data_home() / "runtimes" / "llama.cpp"; }

int build_number(const std::string& tag) {
    static const rx::regex pattern(R"(^b([0-9]{1,9})(-[0-9]+)?$)");
    rx::smatch match;
    if (!rx::regex_match(tag, match, pattern)) return 0;
    try { return std::stoi(match[1].str()); } catch (const std::exception&) { return 0; }
}

std::vector<fs::path> managed_builds() {
    std::vector<fs::path> builds;
    std::error_code failure;
    for (fs::directory_iterator it(managed_folder(), failure), end; !failure && it != end; it.increment(failure)) {
        if (it->is_directory(failure) && build_number(it->path().filename().string()) > 0) builds.push_back(it->path());
    }
    // By build number, not as text: b10000 is newer than b9999. Within one number, the later fresh folder first.
    std::sort(builds.begin(), builds.end(), [](const fs::path& a, const fs::path& b) {
        const int na = build_number(a.filename().string()), nb = build_number(b.filename().string());
        return na != nb ? na > nb : a.filename().string().size() != b.filename().string().size() ? a.filename().string().size() > b.filename().string().size() : a.filename() > b.filename();
    });
    return builds;
}

namespace {
/// llama-server inside one build folder. Release archives have changed their inner layout over time, so look for it by name.
std::string server_in(const fs::path& build) {
    std::error_code failure;
    for (fs::recursive_directory_iterator it(build, fs::directory_options::skip_permission_denied, failure), end; !failure && it != end; it.increment(failure)) {
        if (it->path().filename() == "llama-server" && ::access(it->path().c_str(), X_OK) == 0) return it->path().string();
    }
    return "";
}

/// The managed build folder a runtime path sits in, or empty.
fs::path build_folder_of(const std::string& runtime) {
    if (runtime.empty()) return {};
    std::error_code failure;
    const fs::path root = fs::weakly_canonical(managed_folder(), failure);
    const fs::path path = fs::weakly_canonical(runtime, failure);
    if (failure) return {};
    const fs::path relative = path.lexically_relative(root);
    if (relative.empty() || *relative.begin() == ".." || relative == ".") return {};
    return root / *relative.begin();
}
}  // namespace

bool managed(const std::string& runtime) { return !build_folder_of(runtime).empty(); }

int build_of(const std::string& runtime) {
    const fs::path folder = build_folder_of(runtime);
    return folder.empty() ? 0 : build_number(folder.filename().string());
}

namespace {
/// The part of a ggml library's name that says which backend it is ("libggml-vulkan.so.0" → "vulkan"), or empty for
/// the ones every build has.
std::string backend_library(const std::string& file) {
    if (!starts_with(file, "libggml-") || file.find(".so") == std::string::npos) return "";
    const std::string name = file.substr(8, file.find(".so") - 8);
    return starts_with(name, "cpu") || name == "base" || name == "blas" || name == "rpc" ? "" : name;
}
std::string backend_words(const std::string& library) {
    if (library.empty()) return "CPU";
    if (library == "vulkan") return "Vulkan";
    std::string name = library;
    std::transform(name.begin(), name.end(), name.begin(), [](unsigned char c) { return static_cast<char>(std::toupper(c)); });
    return name;
}
}  // namespace

std::string backend_of(const std::string& runtime) {
    if (runtime.empty()) return "CPU";
    std::error_code failure;
    if (const fs::path folder = build_folder_of(runtime); !folder.empty()) {
        for (fs::recursive_directory_iterator it(folder, fs::directory_options::skip_permission_denied, failure), end; !failure && it != end; it.increment(failure)) {
            if (const std::string library = backend_library(it->path().filename().string()); !library.empty()) return backend_words(library);
        }
        return "CPU";
    }
    // The user's own build: its libraries lie beside it or in ../lib, or it is linked in one piece and names them inside.
    const fs::path server = fs::weakly_canonical(runtime, failure);
    static std::mutex lock;
    static std::map<std::string, std::string> known;
    const auto size = fs::file_size(server, failure);
    const std::string key = server.string() + "|" + std::to_string(failure ? 0 : size);
    std::lock_guard<std::mutex> guard(lock);
    if (const auto found = known.find(key); found != known.end()) return found->second;
    bool libraries = false;
    for (const fs::path& place : {server.parent_path(), server.parent_path().parent_path() / "lib", server.parent_path().parent_path() / "lib64"}) {
        std::error_code missing;
        for (fs::directory_iterator it(place, missing), end; !missing && it != end; it.increment(missing)) {
            const std::string file = it->path().filename().string();
            libraries = libraries || starts_with(file, "libggml");
            if (const std::string library = backend_library(file); !library.empty()) return known[key] = backend_words(library);
        }
    }
    if (!libraries && !failure && size < 512ull * 1024 * 1024) {
        try {
            const std::string bytes = read_file(server);
            for (const char* name : {"vulkan", "cuda", "hip", "sycl"}) {
                if (bytes.find(std::string("ggml_backend_") + name) != std::string::npos || bytes.find(std::string("ggml_") + name + ":") != std::string::npos) return known[key] = backend_words(name);
            }
        } catch (const std::exception&) {
        }
    }
    return known[key] = "CPU";
}

std::string find() {
    // The user's own build, chosen in settings, comes first and is never shadowed by a managed one.
    if (const std::string chosen = Preferences::load().runtime; !chosen.empty() && ::access(chosen.c_str(), X_OK) == 0) return chosen;
    // Then builds Mason installed, newest build number first.
    for (const fs::path& build : managed_builds()) {
        if (const std::string server = server_in(build); !server.empty()) return server;
    }
    return programs::find("llama-server");
}

bool vulkan_loader() {
    std::error_code failure;
    for (const char* library : {"/usr/lib/x86_64-linux-gnu/libvulkan.so.1", "/usr/lib/aarch64-linux-gnu/libvulkan.so.1", "/usr/lib64/libvulkan.so.1", "/usr/lib/libvulkan.so.1"}) {
        if (fs::exists(library, failure)) return true;
    }
    return false;
}

std::string asset_suffix(bool vulkan) {
#if defined(__aarch64__)
    const std::string arch = "arm64";
#else
    const std::string arch = "x64";
#endif
    std::error_code failure;
    bool gpu = vulkan;
    for (fs::directory_iterator it("/dev/dri", failure), end; !failure && it != end; it.increment(failure)) {
        gpu = gpu || starts_with(it->path().filename().string(), "renderD");
    }
    return std::string("bin-ubuntu-") + (gpu && (vulkan || vulkan_loader()) ? "vulkan-" : "") + arch + ".tar.gz";
}

namespace {
std::optional<Release> verified_asset(const json& release, const std::string& tag, const std::string& name) {
    if (!release.contains("assets") || !release["assets"].is_array()) return std::nullopt;
    const std::string url = "https://github.com/ggml-org/llama.cpp/releases/download/" + tag + "/" + name;
    static const rx::regex digest_pattern("sha256:[a-fA-F0-9]{64}");
    for (const auto& asset : release["assets"]) {
        if (!asset.is_object() || asset.value("name", "") != name || asset.value("browser_download_url", "") != url ||
            !asset.contains("size") || !asset["size"].is_number_integer() || !asset.contains("digest") || !asset["digest"].is_string()) continue;
        const auto size = asset["size"].get<int64_t>();
        const auto digest = asset["digest"].get<std::string>();
        if (size > 0 && rx::regex_match(digest, digest_pattern))
            return Release{tag, name, url, to_lower(digest.substr(7)), size, "https://github.com/ggml-org/llama.cpp/releases/tag/" + tag};
    }
    return std::nullopt;
}

std::optional<Release> build_release(const json& release, const std::string& suffix, const std::string& pinned = "") {
    if (!release.is_object() || release.value("draft", false)) return std::nullopt;
    const std::string tag = release.value("tag_name", "");
    if (build_number(tag) == 0 || tag.find('-') != std::string::npos) return std::nullopt;
    if (pinned.empty() ? release.value("prerelease", false) : tag != pinned) return std::nullopt;
    return verified_asset(release, tag, "llama-" + tag + "-" + suffix);
}
}  // namespace

std::optional<Release> parse_releases(const std::string& body, const std::string& suffix) {
    const json releases = outside_json(body);
    if (!releases.is_array()) return std::nullopt;
    std::optional<Release> best;
    for (const auto& release : releases) {
        auto found = build_release(release, suffix);
        if (found && (!best || found->build() > best->build())) best = found;
    }
    return best;
}

namespace {
Release resolve_stable(const std::string& suffix, const std::function<std::string(const std::string&, int64_t)>& fetch) {
    const std::string api = "https://api.github.com/repos/ggml-org/llama.cpp/releases/";
    const json stable = outside_json(fetch(api + "latest", 0));
    if (!stable.is_object() || stable.value("draft", false) || stable.value("prerelease", false))
        throw Error("GitHub did not return a stable llama.cpp release.");
    if (auto direct = build_release(stable, suffix)) return *direct;

    // Only the numbered build referenced by the stable v-tag may be a prerelease.
    const std::string version = stable.value("tag_name", "");
    if (!rx::regex_match(version, rx::regex(R"(v[0-9]+\.[0-9]+\.[0-9]+)"))) throw Error("No verified llama.cpp build for " + suffix + ".");
    const auto pointer = verified_asset(stable, version, "nightly-tag.txt");
    if (!pointer || pointer->size > 32) throw Error("The stable llama.cpp release has no verified build reference.");
    const std::string bytes = fetch(pointer->url, pointer->size);
    Sha256 hash;
    hash.update(bytes.data(), bytes.size());
    const std::string tag = trim(bytes);
    if (bytes.size() != static_cast<size_t>(pointer->size) || hash.hex() != pointer->sha256 || !rx::regex_match(tag, rx::regex("b[0-9]{1,9}")))
        throw Error("Could not verify the llama.cpp build reference for " + version + ".");
    const json build = outside_json(fetch(api + "tags/" + tag, 0));
    if (auto result = build_release(build, suffix, tag)) return *result;
    throw Error("llama.cpp " + version + " points to " + tag + ", but it has no verified " + suffix + " download.");
}
}  // namespace

Release resolve_release(const std::string& suffix, const std::function<std::string(const std::string&, int64_t)>& fetch, int beyond) {
    Release stable = resolve_stable(suffix, fetch);
    if (beyond <= 0 || stable.build() > beyond) return stable;
    const json releases = outside_json(fetch("https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10", 0));
    if (!releases.is_array()) return stable;
    std::optional<Release> newest;
    for (const auto& release : releases) {
        // The newest one may still be uploading its files, so only those with this computer's count.
        const std::string tag = release.is_object() ? release.value("tag_name", "") : "";
        const auto found = tag.empty() ? std::nullopt : build_release(release, suffix, tag);
        if (found && (!newest || found->build() > newest->build())) newest = found;
    }
    return newest && newest->build() > beyond ? *newest : stable;
}

void require_newer(const Release& release, int beyond) {
    if (beyond > 0 && release.build() <= beyond) throw Error("You have b" + std::to_string(beyond) + ", the newest llama.cpp there is. Mason looks for a newer one every day.");
}

Release latest(const CancelToken& cancel, bool vulkan, int beyond) {
    return resolve_release(asset_suffix(vulkan), [&](const std::string& url, int64_t size) {
        if (size == 0) {
            const HttpResponse response = http_get(url, {"Accept: application/vnd.github+json"}, 30, cancel);
            if (response.status != 200) throw Error("GitHub did not return the llama.cpp release (HTTP " + std::to_string(response.status) + ").");
            return response.body;
        }
        fs::create_directories(managed_folder());
        const fs::path file = managed_folder() / (".nightly-tag-" + new_id());
        struct Cleanup {
            fs::path path;
            ~Cleanup() { std::error_code ignored; fs::remove(path, ignored); }
        } cleanup{file};
        http_download(url, file, size, {"github.com", "githubusercontent.com"}, nullptr, cancel);
        return read_file(file);
    }, beyond);
}

namespace {
/// Every process whose program lies inside the folder.
bool folder_in_use(const fs::path& folder) {
    std::error_code failure;
    const std::string prefix = fs::weakly_canonical(folder, failure).string() + "/";
    for (fs::directory_iterator it("/proc", failure), end; !failure && it != end; it.increment(failure)) {
        const std::string name = it->path().filename().string();
        if (name.empty() || !std::all_of(name.begin(), name.end(), [](char c) { return c >= '0' && c <= '9'; })) continue;
        std::error_code ignored;
        const fs::path program = fs::read_symlink(it->path() / "exe", ignored);
        if (!ignored && starts_with(program.string(), prefix)) return true;
    }
    return false;
}
}  // namespace

std::string install(const Release& release, const std::function<void(const std::string&)>& progress, const CancelToken& cancel, const std::function<void(int64_t, int64_t)>& bytes) {
    if (!rx::regex_match(release.tag, rx::regex("[A-Za-z0-9._-]+")) || release.tag.find("..") != std::string::npos) throw Error("That release has an unexpected name.");
    fs::create_directories(managed_folder());
    // The build already here is used as it is. A release has one build for each backend under the same tag: the CPU one
    // is not the Vulkan one, and keeps its folder while this gets a fresh one.
    const bool vulkan = release.asset.find("vulkan") != std::string::npos;
    const auto other_backend = [&](const fs::path& folder) {
        const std::string server = server_in(folder);
        return !server.empty() && vulkan && backend_of(server) != "Vulkan";
    };
    for (const fs::path& existing : managed_builds()) {
        if (existing.filename() != release.tag && !(vulkan && starts_with(existing.filename().string(), release.tag + "-"))) continue;
        if (folder_in_use(existing) && existing.filename() == release.tag) continue;
        if (const std::string server = server_in(existing); !server.empty() && !other_backend(existing)) return server;
    }
    const fs::path archive = managed_folder() / (release.asset + ".partial");
    struct Cleanup {
        fs::path file;
        ~Cleanup() { std::error_code ignored; fs::remove(file, ignored); }
    } cleanup{archive};
    const std::string digest = http_download(release.url, archive, release.size, {"github.com", "githubusercontent.com"},
        [&](int64_t done, int64_t total) {
            if (bytes) bytes(done, total);
            if (progress) progress("Downloading llama.cpp " + release.tag + " · " + byte_text(done) + " of " + byte_text(total));
        }, cancel);
    if (!release.sha256.empty() && to_lower(release.sha256) != digest) throw Error("The download of " + release.asset + " didn't match the published file, so it was discarded.");
    // A loaded build is never deleted: when its folder is in use, the new one gets a fresh name beside it.
    fs::path target = managed_folder() / release.tag;
    std::error_code failure;
    for (int attempt = 2; fs::exists(target, failure) && (folder_in_use(target) || other_backend(target)) && attempt < 100; attempt++) target = managed_folder() / (release.tag + "-" + std::to_string(attempt));
    fs::remove_all(target, failure);
    fs::create_directories(target);
    if (progress) progress("Unpacking llama.cpp " + release.tag);
    program_output({"tar", "-xzf", archive.string(), "-C", target.string()});
    const std::string server = server_in(target);
    if (server.empty()) {
        fs::remove_all(target, failure);
        throw Error("The llama.cpp release did not unpack to a usable llama-server.");
    }
    return server;
}

namespace {
/// What a build is called while it is removed, so one is there whole or not at all, also when Mason is closed meanwhile.
constexpr const char* kGoing = ".removing-";
bool is_link(const fs::path& path) {
    std::error_code failure;
    return fs::is_symlink(path, failure);
}
}  // namespace

void prune_older(const std::string& answered) {
    const fs::path root = managed_folder();
    const int build = build_of(answered);
    // A link leads to a folder that isn't Mason's own.
    if (build == 0 || is_link(root) || is_link(root.parent_path())) return;
    std::error_code failure;
    // Without its settings Mason doesn't know which build was chosen, so nothing goes.
    if (!Preferences::problem().empty()) return;
    std::set<fs::path> kept;
    for (const std::string& runtime : {answered, Preferences::load().runtime, find()}) kept.insert(build_folder_of(runtime).filename());
    std::vector<fs::path> going;
    // What was left of an earlier removal.
    for (fs::directory_iterator it(root, failure), end; !failure && it != end; it.increment(failure)) {
        const std::string name = it->path().filename().string();
        const size_t mark = name.find(kGoing);
        if (mark != std::string::npos && build_number(name.substr(0, mark)) > 0 && !is_link(it->path())) going.push_back(it->path());
    }
    for (const fs::path& folder : managed_builds()) {
        const int number = build_number(folder.filename().string());
        if (number > build || kept.count(folder.filename()) || is_link(folder) || folder_in_use(folder)) continue;
        // Another Mason may be unpacking the same release for another chip.
        if (number == build && server_in(folder).empty()) continue;
        const fs::path aside = root / (folder.filename().string() + kGoing + new_id().substr(0, 8));
        std::error_code stays;
        fs::rename(folder, aside, stays);
        if (!stays) going.push_back(aside);
    }
    if (going.empty()) return;
    std::thread([going] {
        for (const fs::path& folder : going) {
            std::error_code ignored;
            fs::remove_all(folder, ignored);
        }
    }).detach();
}

// ---- what a build can load ----

bool Library::valid() const { return names("llama") && names("qwen2") && names("gemma"); }

bool Library::names(const std::string& name) const {
    if (name.empty() || name.size() > 64 || std::any_of(name.begin(), name.end(), [](unsigned char c) { return c > 127 || c < 32; })) return false;
    // Names are stored NUL-terminated in the architecture table; a name followed by its terminator is that name, not a
    // longer one that starts with it ("qwen3" in "qwen3moe").
    std::string exact = name;
    exact.push_back('\0');
    return bytes.find(exact) != std::string::npos;
}

fs::path library_path(const std::string& runtime) {
    if (runtime.empty()) return {};
    std::error_code failure;
    const fs::path server = fs::weakly_canonical(runtime, failure);
    const fs::path folder = server.parent_path();
    for (const fs::path& place : {folder, folder.parent_path() / "lib", folder.parent_path() / "lib64"}) {
        for (fs::directory_iterator it(place, failure), end; !failure && it != end; it.increment(failure)) {
            const std::string file = it->path().filename().string();
            if (starts_with(file, "libllama.so")) return it->path();
        }
        failure.clear();
    }
    return server;
}

Library read_library(const std::string& runtime) {
    Library library;
    const fs::path path = library_path(runtime);
    if (path.empty()) return library;
    std::error_code failure;
    const auto size = fs::file_size(path, failure);
    // A library past 512 MiB is not read; then nothing is known and loading is simply tried.
    if (failure || size > 512ull * 1024 * 1024) return library;
    try { library.bytes = read_file(path); } catch (const std::exception&) { library.bytes.clear(); }
    return library;
}

std::optional<bool> loads(const Library& library, const std::string& architecture) {
    if (architecture.empty() || !library.valid()) return std::nullopt;
    return library.names(architecture);
}

// ---- the daily check ----

namespace {
fs::path check_path(const fs::path& home) { return home / "runtime-check.json"; }
/// A build as it is now: its path and the time of the file it leads to.
std::string stamp(const std::string& runtime) {
    std::error_code failure;
    const auto changed = fs::last_write_time(runtime, failure);
    return runtime + "|" + std::to_string(failure ? 0 : changed.time_since_epoch().count());
}
void write_check(const fs::path& home, const CheckState& state) {
    try {
        json value = {{"checkedAt", state.checked_at}};
        if (state.latest) {
            value["latest"] = {{"tag", state.latest->tag}, {"asset", state.latest->asset}, {"url", state.latest->url}, {"sha256", state.latest->sha256}, {"size", state.latest->size}, {"page", state.latest->page}};
        }
        if (!state.lacks.empty()) value["lacks"] = state.lacks, value["lacksIn"] = state.lacks_in;
        if (!state.unpredicted.empty()) value["unpredicted"] = state.unpredicted, value["unpredictedIn"] = state.unpredicted_in;
        fs::create_directories(home);
        write_file_atomic(check_path(home), value.dump(2));
    } catch (const std::exception&) {
    }
}
}  // namespace

CheckState load_check(const fs::path& home) {
    CheckState state;
    try {
        const json value = json::parse(read_file(check_path(home)), nullptr, false);
        if (!value.is_object()) return state;
        state.checked_at = value.value("checkedAt", std::time_t{0});
        if (value.contains("lacks")) state.lacks = value["lacks"].get<std::vector<std::string>>(), state.lacks_in = value.value("lacksIn", "");
        if (value.contains("unpredicted")) state.unpredicted = value["unpredicted"].get<std::vector<std::string>>(), state.unpredicted_in = value.value("unpredictedIn", "");
        if (value.contains("latest") && value["latest"].is_object()) {
            const json& r = value["latest"];
            Release release{r.value("tag", ""), r.value("asset", ""), r.value("url", ""), r.value("sha256", ""), r.value("size", int64_t{0}), r.value("page", "")};
            const std::string pinned = "https://github.com/ggml-org/llama.cpp/releases/download/" + release.tag + "/" + release.asset;
            if (release.build() > 0 && release.url == pinned && starts_with(release.page, "https://github.com/ggml-org/llama.cpp/releases/")) state.latest = release;
        }
    } catch (const std::exception&) {
        // A damaged or missing cache is the same as none.
    }
    return state;
}

std::vector<std::string> lacks(const fs::path& home, const std::string& runtime) {
    if (runtime.empty()) return {};
    const CheckState state = load_check(home);
    return state.lacks.empty() || state.lacks_in != stamp(runtime) ? std::vector<std::string>{} : state.lacks;
}

void save_lack(const fs::path& home, const std::string& runtime, const std::string& model) {
    std::vector<std::string> known = lacks(home, runtime);
    if (runtime.empty() || std::find(known.begin(), known.end(), model) != known.end()) return;
    known.push_back(model);
    CheckState state = load_check(home);
    state.lacks = std::move(known);
    state.lacks_in = stamp(runtime);
    state.checked_at = 0;  // asked again now, for a build that is newer than the stable one
    write_check(home, state);
}

bool unpredicted(const fs::path& home, const std::string& runtime, const std::string& model) {
    const CheckState state = load_check(home);
    return !runtime.empty() && state.unpredicted_in == stamp(runtime) && std::find(state.unpredicted.begin(), state.unpredicted.end(), model) != state.unpredicted.end();
}

void save_unpredicted(const fs::path& home, const std::string& runtime, const std::string& model) {
    if (runtime.empty() || unpredicted(home, runtime, model)) return;
    CheckState state = load_check(home);
    if (state.unpredicted_in != stamp(runtime)) state.unpredicted.clear();
    state.unpredicted.push_back(model);
    state.unpredicted_in = stamp(runtime);
    write_check(home, state);
}

int beyond(const fs::path& home, const std::string& runtime) { return lacks(home, runtime).empty() ? 0 : build_of(runtime); }

CheckState check(const fs::path& home, bool force, std::time_t now, const std::function<std::optional<Release>()>& get, const CancelToken& cancel) {
    CheckState state = load_check(home);
    if (!force && state.checked_at != 0 && now >= state.checked_at && now - state.checked_at < 24 * 60 * 60) return state;
    state.checked_at = now;
    try {
        check_cancel(cancel);
        if (get) state.latest = get();
        else state.latest = latest(cancel, false, beyond(home, find()));
    } catch (const std::exception&) {
        // Offline: asked again tomorrow, and the last answer stays.
    }
    // Stopped on the way out: nothing was learned, so nothing is recorded and the next start asks again.
    if (is_cancelled(cancel)) return load_check(home);
    // A model found too new while GitHub was asked is not forgotten.
    const CheckState meanwhile = load_check(home);
    state.lacks = meanwhile.lacks;
    state.lacks_in = meanwhile.lacks_in;
    state.unpredicted = meanwhile.unpredicted;
    state.unpredicted_in = meanwhile.unpredicted_in;
    write_check(home, state);
    return state;
}

std::optional<Release> update_for(const std::string& runtime, const CheckState& state) {
    const int have = build_of(runtime);
    // Only the build Mason manages, and an unknown build number never counts as outdated.
    if (have == 0 || !state.latest || state.latest->build() <= have) return std::nullopt;
    return state.latest;
}

}  // namespace llama

// ---- model server ----------------------------------------------------------------------------------------------

namespace {
std::string last_lines(const fs::path& log, size_t count) {
    std::string text;
    try { text = read_file(log); } catch (const Error&) { return ""; }
    if (text.size() > 4000) text = text.substr(text.size() - 4000);
    std::vector<std::string> lines = split(text, '\n', false);
    if (lines.size() > count) lines.erase(lines.begin(), lines.end() - static_cast<std::ptrdiff_t>(count));
    return join(lines, " · ");
}

/// The tail of a log as raw text.
std::string log_tail(const fs::path& log) {
    std::string text;
    try { text = read_file(log); } catch (const Error&) { return ""; }
    return text.size() > 8000 ? text.substr(text.size() - 8000) : text;
}
}  // namespace

std::string runtime_too_old_text(const std::string& architecture) {
    return "This llama.cpp can't run " + (architecture.empty() ? std::string("these") : architecture) + " models yet. Update llama.cpp and try again.";
}

RuntimeTooOld::RuntimeTooOld(const std::string& arch, const std::string& server) : Error(runtime_too_old_text(arch)), architecture(arch), runtime(server) {}

std::string load_failure(const std::string& tail, std::string* architecture) {
    static const rx::regex unknown(R"(unknown model architecture:?\s*'([^']{1,64})')");
    rx::smatch match;
    if (rx::regex_search(tail, match, unknown)) {
        if (architecture) *architecture = match[1].str();
        return runtime_too_old_text(match[1].str());
    }
    const std::string lower = to_lower(tail);
    if (lower.find("out of memory") != std::string::npos || lower.find("outofdevicememory") != std::string::npos || lower.find("failed to allocate") != std::string::npos) return "Not enough GPU memory";
    std::vector<std::string> lines = split(tail, '\n', false);
    while (!lines.empty() && trim(lines.back()).empty()) lines.pop_back();
    return lines.empty() ? "" : "llama.cpp stopped while loading: " + utf8_prefix(trim(lines.back()), 300);
}

bool unknown_reader(const std::string& tail) { return tail.find("unknown projector type") != std::string::npos; }

bool reader_failed(const std::string& tail) {
    return unknown_reader(tail) || (tail.find("failed to load multimodal model") != std::string::npos && load_failure(tail) != "Not enough GPU memory");
}

std::string reader_off_text(bool too_new, bool sees) {
    return std::string(sees ? "Images are off: " : "Sound is off: ") +
           (too_new ? std::string("this llama.cpp can't read ") + (sees ? "them" : "it") + " for this model yet." : std::string("the ") + (sees ? "image" : "sound") + " reader beside this model didn't load.");
}

ReaderFailed::ReaderFailed(bool newer) : Error(reader_off_text(newer, true)), too_new(newer) {}

int load_percent(const std::string& line) {
    static const rx::regex percent(R"((\d{1,3})(\.\d+)?\s*%)");
    rx::smatch match;
    if (!rx::regex_search(line, match, percent)) return -1;
    const int value = std::stoi(match[1].str());
    return value <= 100 ? value : -1;
}

bool port_free(int port) {
    const int sock = ::socket(AF_INET, SOCK_STREAM, 0);
    if (sock < 0) return false;
    const int yes = 1;
    ::setsockopt(sock, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof yes);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_port = htons(static_cast<uint16_t>(port));
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    const bool free = ::bind(sock, reinterpret_cast<sockaddr*>(&address), sizeof address) == 0;
    ::close(sock);
    return free;
}

/// How often a starting server is asked whether it is ready: often, because each answer is a local connect.
constexpr int kReadyPollMs = 75;

void wait_until_ready(const ModelEndpoint& endpoint, std::chrono::steady_clock::time_point deadline, const CancelToken& cancel, const std::function<void()>& warming,
                      const std::function<bool()>& alive, bool warm_up) {
    using clock = std::chrono::steady_clock;
    auto left = [&] { return std::chrono::duration<double>(deadline - clock::now()).count(); };
    auto still_there = [&] {
        if (alive && !alive()) throw Error("The model server stopped while loading.");
    };
    // 1. /health: 503 while the weights load, 200 when it takes requests, 404 on builds without it.
    std::string last;
    while (true) {
        check_cancel(cancel);
        still_there();
        if (left() <= 0) throw Error(endpoint.model + " did not finish loading in time." + (last.empty() ? "" : " " + last));
        try {
            const HttpResponse response = http_get(endpoint.url + "health", key_headers(endpoint.url, endpoint.key), std::min(5.0, std::max(0.5, left())), cancel);
            if (response.status == 200 || response.status == 404) break;
            if (response.status != 503) last = "The server answered HTTP " + std::to_string(response.status) + ".";
        } catch (const Cancelled&) {
            throw;
        } catch (const Error& error) {
            last = error.what();
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(kReadyPollMs));
    }
    // A server already running (adopted, not started here) is ready once healthy: no warm-up chat.
    if (!warm_up) return;
    // 2. Warm-up: one short real reply. A 503 means still loading, and a timeout is tried again, until the deadline.
    if (warming) warming();
    const json body = {{"model", endpoint.model}, {"messages", json::array({{{"role", "user"}, {"content", "Reply with OK."}}})}, {"max_tokens", 8}, {"stream", false}};
    std::vector<std::string> headers = key_headers(endpoint.url, endpoint.key);
    headers.insert(headers.end(), {"Content-Type: application/json", "X-Mason-Purpose: measure"});
    while (true) {
        check_cancel(cancel);
        still_there();
        if (left() <= 0) throw Error(endpoint.model + " loaded but did not answer a test reply in time." + (last.empty() ? "" : " " + last));
        try {
            const HttpResponse response = http_send("POST", endpoint.url + "v1/chat/completions", headers, body.dump(), std::min(120.0, std::max(1.0, left())), 1 << 20, nullptr, cancel);
            if (response.status == 200) return;
            if (response.status != 503) {
                const json reply = outside_json(response.body);
                std::string message = reply.is_object() && reply.contains("error") && reply["error"].is_object() ? reply["error"].value("message", "") : "";
                throw ModelUnavailable("The test reply failed (HTTP " + std::to_string(response.status) + ")" + (message.empty() ? "." : ": " + utf8_prefix(message, 300)), static_cast<int>(response.status));
            }
            last = "The server is still loading.";
        } catch (const Cancelled&) {
            throw;
        } catch (const ModelUnavailable&) {
            throw;
        } catch (const Error& error) {
            last = error.what();  // a timeout: tried again
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(500));
    }
}

namespace {
/// The servers Mason told to stop, by their logs, and until when they are waited for.
std::vector<std::pair<fs::path, std::chrono::steady_clock::time_point>> stopped_servers;
std::mutex stopped_lock;
}  // namespace

void ModelServer::wait_for_stopped(const CancelToken& cancel) {
    std::unique_lock<std::mutex> guard(stopped_lock);
    const auto waiting = stopped_servers;
    guard.unlock();
    for (const auto& [log, until] : waiting) shell::wait_for_end(log, until, cancel);
    if (is_cancelled(cancel)) return;
    guard.lock();
    std::erase_if(stopped_servers, [&](const auto& server) { return std::find(waiting.begin(), waiting.end(), server) != waiting.end(); });
}

std::unique_ptr<ModelServer> ModelServer::start(const LocalModel& model, const std::string& runtime, int context, bool cpu_only,
                                                const std::function<void(const std::string&)>& progress, const CancelToken& cancel, const std::function<void(int)>& stage, CachePlan cache) {
    if (!model.startable()) throw Error(model.name + " is not a chat model: " + model.verdict() + ".");
    if (stage) stage(0);
    // Every load path comes here: a model whose architecture this llama.cpp build doesn't know is not tried.
    if (!model.transformers) {
        const auto header = read_gguf_profile(model.path);
        cache.validate(header.blocks);
        const std::string architecture = header.architecture;
        if (llama::loads(llama::read_library(runtime), architecture) == false) throw RuntimeTooOld(architecture, runtime);
    }
    // The engine is asked what it knows beside the other questions, so it takes no time of its own.
    auto asking = std::async(std::launch::async, [runtime, python = model.transformers] { return python ? engine_options::kNone : engine_options::ask(runtime); });
    // Every start goes on the model's record at this size: whether it started, why not, and the video memory it took
    // when the GPU can be read before and after.
    const std::string key = abilities::key_of_file(model.path);
    if (context <= 0) {
        // Nothing chosen: the panel's suggestion (docs/design/run-fixes.md §3), from the record, the estimate and the
        // free memory now.
        const std::optional<ModelRecord> record = records::find(key);
        // The best fit, placed as the Models card places it: wholly on the card when it fits, else as many layers as fit.
        const MemoryProfile profile = read_profile(model);
        const MemoryReading free = model_card::room_for({recent_memory(std::chrono::seconds(30)), {}, {}}, model, profile, runtime, record ? &*record : nullptr).memory;
        const auto under = [&](const CachePlan& plan) { return model_card::under(model, profile, {0, false, plan}, runtime, free); };
        const sizes::BestFit best = sizes::best_fit(under({}), free, record ? &*record : nullptr);
        context = best.context;
        if (!cpu_only) {
            const sizes::Placement placed = sizes::place(context, sizes::Answer::SystemMemory, under, free, record ? &*record : nullptr, !model.transformers);
            cpu_only = placed.cpu;
            if (cache.kv == "f16" && cache.layers == -1) cache = placed.cache;
        }
    }
    // The reading the picker took moments ago will do; nvidia-smi is not run again on the way to the start.
    // The engine is always told which chip: the one the reading chose for this model.
    MemoryReading before = recent_memory(std::chrono::seconds(2));
    const MemoryProfile profile = read_profile(model);
    {
        const std::optional<ModelRecord> record = records::find(key);
        before = model_card::room_for({before, {}, {}}, model, profile, runtime, record ? &*record : nullptr).memory;
    }
    // An engine that was asked and has no chip to use runs it on the processor whatever was typed, and the start is
    // kept as one.
    if (!model.transformers && !before.gpu && before.engine != MemoryReading::Engine::Unasked) cpu_only = true;
    const std::string devices = cpu_only || model.transformers ? "" : before.devices;
    if (cpu_only || model.transformers) cache = {};
    const EngineOptions engine = asking.get();
    before.options = engine;
    const sizes::Under under = [&](const CachePlan& plan) { return model_card::under(model, profile, {0, false, plan}, runtime, before); };
    if (cache.experts_out > 0 && !engine.experts_out) {
        // It was placed before this build was asked, and it can't leave only experts out: whole layers then.
        const sizes::Placement again = sizes::place(context, sizes::Answer::SystemMemory, under, before, nullptr, true);
        cache = again.cpu ? CachePlan{"f16", 1} : again.cache;
    }
    // Guessing ahead only makes replies sooner, so a start that fails goes again without it before anything else changes.
    bool conversation = engine.guess_ahead, unusable = false, ahead = !model.transformers && !llama::unpredicted(data_home(), runtime, model.path);
    std::unique_ptr<ModelServer> server;
    int failed_at = 0;
    // A model whose reader this llama.cpp can't use still runs, without images. One found out before isn't tried again.
    const bool has_reader = !model.transformers && model.role() == "vision" && !model.projector().empty();
    const auto off = [&](bool too_new) { return reader_off_text(too_new, abilities::from_files(model, data_home()).companion); };
    std::string reader_note;
    if (has_reader) {
        const std::vector<std::string> known = llama::lacks(data_home(), runtime);
        if (std::find(known.begin(), known.end(), model.path) != known.end()) reader_note = off(true);
    }
    // What the prompts it keeps may take is worked out for every try: the size can be smaller by then.
    const auto prompts = [&](bool reader) {
        if (!saved_prompts::limited(engine)) return std::vector<std::string>{};
        wait_for_stopped(cancel);
        return saved_prompts::arguments(model_card::system_share([&](const model_card::Settings& settings) {
            MemoryProfile seen = model_card::under(model, profile, settings, runtime, before);
            if (!reader) seen.workspace_bytes -= std::exchange(seen.projector_bytes, 0);
            return seen;
        }, {context, cpu_only, cache}, before));
    };
    while (!server) try {
        const bool reader = has_reader && reader_note.empty();
        // The room there is now says whether the model's own prediction layers are used, whoever placed the model.
        cache = sizes::predicting(cache, cpu_only, context, under, before);
        cache.predicts = cache.predicts && ahead;
        std::vector<std::string> more = engine_options::guessing(conversation, cache.predicts);
        for (std::string& word : prompts(reader)) more.push_back(std::move(word));
        server = start_process(model, runtime, context, cpu_only, progress, cancel, stage, cache, devices, reader, more);
    } catch (const Cancelled&) {
        throw;
    } catch (const ReaderFailed& error) {
        if (error.too_new) llama::save_lack(data_home(), runtime, model.path);
        reader_note = off(error.too_new);
        if (progress) progress(reader_note);
    } catch (const std::exception& error) {
        // Nothing is known to be wrong but the guessing: that goes first, and the try is not held against the model.
        const bool memory = records::memory_failure(error.what());
        if (dynamic_cast<const LoadFailed*>(&error) && (cache.predicts || (conversation && !memory))) {
            if (cache.predicts) ahead = false, unusable = !memory;
            else conversation = unusable = false;
            continue;
        }
        try {
            records::record_start(data_home(), key, model.name, context, false, error.what(), std::nullopt);
        } catch (const std::exception&) {
        }
        // Out of memory at a large context: the failure is recorded, and it starts again at half the size, down to the
        // coding floor.
        if (memory && !cpu_only && context > sizes::coding_floor()) {
            failed_at = context;
            context = std::max(sizes::coding_floor(), context / 2);
            if (progress) progress(context_label(failed_at) + " did not fit; trying " + context_label(context));
            continue;
        }
        // Out of GPU memory, in numbers when the model's needs can be estimated.
        if (std::string(error.what()) == "Not enough GPU memory" && !cpu_only) {
            const FitAssessment fit = assess(configured(read_profile(model), cache), before, context);
            if (fit.estimated && before.gpu) {
                char text[160];
                std::snprintf(text, sizeof text, "Not enough GPU memory: needs %.0f GB, %.0f GB free", fit.high_gib, before.free_gib());
                throw Error(text);
            }
            throw Error("Not enough GPU memory to load " + model.name + ".");
        }
        throw;
    }
    if (failed_at > 0) server->note = records::stepped_down(server->context, failed_at);
    server->reader_note = reader_note;
    // Only now is it known that the prediction layers were the reason.
    if (unusable) llama::save_unpredicted(data_home(), runtime, model.path);
    // It has answered, so the builds this one replaces can go (docs/design/review-fixes.md §21).
    if (!model.transformers) llama::prune_older(runtime);
    forget_memory_reading();
    abilities::register_server(server->endpoint, model.path);
    try {
        abilities::read_server(server->endpoint);
    } catch (const std::exception&) {
    }
    // The memory it took is measured after the model is ready, off the start path: the record is written when
    // nvidia-smi answers, and the model is in use meanwhile.
    const auto history = fit_file(model, runtime, before, cache, server->cpu_only);
    // It fits without its prediction layers too, which is what a size is judged by.
    CachePlan bare = cache;
    bare.predicts = false;
    const auto plain = cache.predicts && !server->cpu_only ? fit_file(model, runtime, before, bare, false) : fs::path();
    std::thread([home = data_home(), key, name = model.name, context = server->context, measure = before.gpu && !before.shared && !server->cpu_only, whole = reader_note.empty(), before, history, plain] {
        std::optional<double> used;
        if (measure) {
            // On a chip that shares the computer's memory, what every other app does would be counted too.
            const MemoryReading after = devices::on(read_memory(), before.devices);
            if (after.gpu && after.device == before.device && after.total_bytes == before.total_bytes && before.free_bytes > after.free_bytes) used = (before.free_bytes - after.free_bytes) / kGiB;
        }
        try {
            learn_fit(history, context, used.value_or(0));
            learn_fit(plain, context, 0);
            records::record_start(home, key, name, context, true, "", whole ? used : std::nullopt);  // what it took without its reader isn't what it takes
        } catch (const std::exception&) {
        }
    }).detach();
    return server;
}

int load_minutes(int64_t bytes) {
    constexpr int64_t kPerMinute = 5LL << 30;
    return 5 + static_cast<int>((std::max<int64_t>(0, bytes) + kPerMinute - 1) / kPerMinute);
}

std::vector<std::string> launch_arguments(const std::string& runtime, const std::string& model, int port, const std::string& alias, int context, bool cpu_only, const std::string& devices) {
    std::vector<std::string> arguments = {runtime, "-m", model, "--host", "127.0.0.1", "--port", std::to_string(port), "--alias", alias, "-c", std::to_string(context), "--parallel", "1", "--jinja", "-ngl", cpu_only ? "0" : "999",
            "-b", std::to_string(kPromptBatch), "-ub", std::to_string(cpu_only ? kCpuMicrobatch : kGpuMicrobatch), "--cache-reuse", std::to_string(kCacheReuse)};
    // One request at a time, as the memory it needs is worked out. The engine runs the model where Mason says it does,
    // never on another chip it also sees.
    if (cpu_only) arguments.insert(arguments.end(), {"--device", "none"});
    else if (!devices.empty()) arguments.insert(arguments.end(), {"--device", devices});
    if (!cpu_only && !devices.empty() && devices.find(',') == std::string::npos) arguments.insert(arguments.end(), {"--split-mode", "none"});
    return arguments;
}

std::unique_ptr<ModelServer> ModelServer::start_process(const LocalModel& model, const std::string& runtime, int context, bool cpu_only,
                                                        const std::function<void(const std::string&)>& progress, const CancelToken& cancel, const std::function<void(int)>& stage, CachePlan cache,
                                                        const std::string& devices, bool with_reader, const std::vector<std::string>& more) {
    if (model.transformers) return start_transformers(model, context, cpu_only, progress, cancel, stage);
    int port = 0;
    // A port is free only when nothing listens on it at all, whatever that program speaks.
    for (int candidate = 18310; candidate < 18330 && port == 0; candidate++) {
        if (port_free(candidate)) port = candidate;
    }
    if (port == 0) throw Error("Ports 18310–18329 on this computer are all in use.");
    const int tokens = context;
    const std::string alias = "mason-" + new_id().substr(0, 8);
    const fs::path folder = data_home() / "model-servers";
    fs::create_directories(folder);
    shell::prune_server_logs(folder, 9);  // the newest ten, this one included; running servers' logs stay

    std::unique_ptr<ModelServer> server(new ModelServer());
    server->model = model;
    server->endpoint = {"http://127.0.0.1:" + std::to_string(port) + "/", alias, ""};
    server->context = tokens;
    server->cpu_only = cpu_only;
    server->log = folder / (alias + ".log");
    // Prompt batch 2048 and microbatch 1024 on the GPU (512 on the CPU) read prompts fast; the fit estimate allows for
    // their compute buffer. --cache-reuse lets a prompt that differs only in a moved chunk keep its cache.
    std::vector<std::string> arguments = launch_arguments(runtime, model.path, port, alias, tokens, cpu_only, devices);
    server->cache = cache;
    server->devices = devices;
    cache.apply(arguments);
    if (with_reader) arguments.insert(arguments.end(), {"--mmproj", model.projector()});
    arguments.insert(arguments.end(), more.begin(), more.end());
    server->pid_ = shell::spawn_owned(arguments, server->log);
    if (stage) stage(1);

    // Loaded means ready: listed, healthy, and one real reply. Any failure stops the server (when `server` goes away)
    // and says why in plain words.
    ModelServer* raw = server.get();
    // Always throws: why the server stopped, from its log.
    auto stopped = [&]() {
        std::string architecture;
        const std::string tail = log_tail(raw->log);
        if (with_reader && reader_failed(tail)) throw ReaderFailed(unknown_reader(tail));
        const std::string why = load_failure(tail, &architecture);
        if (!architecture.empty()) throw RuntimeTooOld(architecture, runtime);
        throw LoadFailed(why.empty() ? "llama.cpp stopped while loading " + model.name + "." : why);
    };
    // It would read all the weights before it stopped.
    auto check_reader = [&] { if (with_reader && unknown_reader(log_tail(raw->log))) throw ReaderFailed(true); };
    const int minutes = load_minutes(gguf_total_bytes(model.path));
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::minutes(minutes);
    const std::string late = model.name + " did not finish loading in " + std::to_string(minutes) + " minutes.";
    // 1. The port Mason gave it is listening. The server is Mason's own child with Mason's alias, so there is no model
    // list to wait for: a cheap connect every 75 ms, then /health (docs/design/harness-speed.md §9).
    while (true) {
        if (is_cancelled(cancel)) throw Cancelled();  // the server stops when `server` is destroyed
        if (!raw->running()) stopped();
        check_reader();
        if (std::chrono::steady_clock::now() >= deadline) throw Error(late + " Log: " + raw->log.string());
        if (port_listening(port, 50)) break;
        if (progress) progress(last_lines(raw->log, 1));
        std::this_thread::sleep_for(std::chrono::milliseconds(kReadyPollMs));
    }
    // 2–3. /health, then the warm-up reply. "check" begins with the warm-up; "ready" only after its reply.
    try {
        wait_until_ready(raw->endpoint, deadline, cancel, [&] { if (stage) stage(2); }, [&] {
            if (progress) progress(last_lines(raw->log, 1));
            check_reader();
            return raw->running();
        });
    } catch (const Cancelled&) {
        throw;
    } catch (const ReaderFailed&) {
        throw;
    } catch (const Error& error) {
        if (!raw->running()) stopped();
        // The alias it answers to means nothing to a person.
        if (std::chrono::steady_clock::now() >= deadline) throw Error(late + " Log: " + raw->log.string());
        throw LoadFailed(error.what());
    }
    if (stage) stage(3);
    return server;
}

// ---- the loaded models ------------------------------------------------------------------------------------------

ModelServer* LoadedModels::in_use() const { return in_use_.empty() ? nullptr : find(in_use_); }

ModelServer* LoadedModels::find(const std::string& path) const {
    const auto found = std::find_if(servers_.begin(), servers_.end(), [&](const Server& server) { return server->model.path == path; });
    return found == servers_.end() ? nullptr : found->get();
}

ModelServer* LoadedModels::find(const ModelEndpoint& endpoint) const {
    const auto found = std::find_if(servers_.begin(), servers_.end(), [&](const Server& server) { return server->endpoint == endpoint; });
    return found == servers_.end() ? nullptr : found->get();
}

void LoadedModels::make_room(const std::string& path, bool alongside) {
    if (!alongside && !in_use_.empty()) unload(std::string(in_use_));
    if (find(path)) unload(path);
}

void LoadedModels::add(Server server, bool alongside) {
    if (!server) return;
    unload(server->model.path);
    // Loaded alongside, it waits its turn: the one in use stays in use.
    if (alongside && in_use()) {
        servers_.insert(servers_.end() - 1, std::move(server));
        return;
    }
    in_use_ = server->model.path;
    servers_.push_back(std::move(server));
}

bool LoadedModels::use(const std::string& path) {
    const auto found = std::find_if(servers_.begin(), servers_.end(), [&](const Server& server) { return server->model.path == path; });
    if (found == servers_.end()) return false;
    std::rotate(found, found + 1, servers_.end());
    in_use_ = path;
    return true;
}

void LoadedModels::leave(const std::string& path) {
    if (in_use_ == path) in_use_ = servers_.empty() ? "" : servers_.back()->model.path;
}

void LoadedModels::unload(const std::string& path) {
    const auto found = std::find_if(servers_.begin(), servers_.end(), [&](const Server& server) { return server->model.path == path; });
    if (found == servers_.end()) return;
    const std::string gone = (*found)->model.path;
    (*found)->stop();
    servers_.erase(found);
    leave(gone);
}

bool LoadedModels::drop_ended() {
    std::vector<std::string> ended;
    for (const Server& server : servers_) {
        if (!server->running()) ended.push_back(server->model.path);
    }
    for (const std::string& path : ended) unload(path);
    return !ended.empty();
}

void LoadedModels::clear() {
    for (const Server& server : servers_) server->stop();
    servers_.clear();
    in_use_.clear();
}

// ---- Transformers weights through Python ------------------------------------------------------------------------

namespace transformers {

namespace {

struct Status {
    std::string text;
    bool failed = false;
    int context = 0;
};

Status read_status(const fs::path& manifest) {
    Status found;
    try {
        const json object = json::parse(read_file(manifest), nullptr, false);
        if (!object.is_object()) return found;
        found.text = object.value("status", "");
        found.failed = object.value("error", false);
        found.context = object.value("contextTokens", 0);
    } catch (const std::exception&) {
        // Not written yet.
    }
    return found;
}

std::vector<std::string> command(const LocalModel& model, const std::string& program, const fs::path& scripts, const std::string& alias, const std::string& where, int port, int context,
                                 const fs::path& manifest, bool check_only = false) {
    std::vector<std::string> arguments = {program, "-I", "-B", (scripts / "Serve-Transformers.py").string(), "--model-dir", model.path, "--model-id", alias, "--device", where,
                                          "--port", std::to_string(port), "--context", std::to_string(context), "--manifest", manifest.string()};
    if (check_only) arguments.push_back("--check-only");
    return arguments;
}

bool executable(const std::string& path) {
    std::error_code failure;
    return access(path.c_str(), X_OK) == 0 && !fs::is_directory(path, failure);
}

}  // namespace

fs::path script_folder() {
    std::vector<fs::path> candidates;
    if (const char* named = std::getenv("MASON_TRANSFORMERS_DIR"); named && *named) candidates.push_back(named);
    std::error_code failure;
    const fs::path program = fs::read_symlink("/proc/self/exe", failure);
    if (!failure) candidates.push_back(program.parent_path().parent_path() / "share" / "mason-agent" / "transformers");
    candidates.push_back("/usr/share/mason-agent/transformers");
    for (const fs::path& candidate : candidates) {
        if (fs::exists(candidate / "Serve-Transformers.py", failure)) return candidate;
    }
    return {};
}

std::string python(const std::string& project) {
    if (const char* named = std::getenv("MASON_PYTHON"); named && *named && executable(named)) return named;
    if (const std::string chosen = Preferences::load().python; !chosen.empty() && executable(chosen)) return chosen;
    return programs::find("python3", project, {"/usr/local/bin", "/usr/bin"});
}

std::string device(bool cpu_only) {
    if (cpu_only) return "cpu";
    // The same reading the pages show for these models.
    const MemoryReading reading = recent_memory(std::chrono::seconds(30));
    return (reading.python ? reading.python->gpu : reading.gpu) ? "cuda" : "cpu";
}

bool is_model_folder(const fs::path& folder) {
    std::error_code failure;
    if (!fs::exists(folder / "config.json", failure) || !fs::exists(folder / "tokenizer_config.json", failure)) return false;
    for (fs::directory_iterator it(folder, failure), end; !failure && it != end; it.increment(failure)) {
        if (it->path().extension() == ".safetensors") return true;
    }
    return false;
}

LocalModel describe(const fs::path& folder, const std::string& source) {
    LocalModel model;
    model.name = folder.filename().string();
    // In the Hugging Face cache the repository is named by a folder above: models--org--name/snapshots/…
    for (const fs::path& part : folder) {
        if (starts_with(part.string(), "models--")) model.name = replace_all(part.string().substr(8), "--", "/");
    }
    model.path = folder.string();
    model.source = source;
    model.transformers = true;
    std::error_code failure;
    for (fs::directory_iterator it(folder, failure), end; !failure && it != end; it.increment(failure)) {
        if (it->path().extension() != ".safetensors") continue;
        std::error_code ignored;
        const auto size = fs::file_size(fs::canonical(it->path(), ignored), ignored);
        if (!ignored) model.bytes += static_cast<int64_t>(size);
    }
    return model;
}

LocalModel model_at(const std::string& path) {
    fs::path folder = starts_with(path, "~") ? fs::path(home_dir()) / path.substr(path.size() > 1 ? 2 : 1) : fs::path(path);
    std::error_code failure;
    folder = fs::weakly_canonical(folder, failure);
    if (failure || !is_model_folder(folder)) throw Error(folder.string() + " is not a Transformers model folder: it needs config.json, tokenizer files and .safetensors weights.");
    return describe(folder, "Folder");
}

std::string check(const LocalModel& model, bool cpu_only, const CancelToken& cancel) {
    const fs::path scripts = script_folder();
    if (scripts.empty()) throw Error("The Transformers server that ships with Mason was not found.");
    const std::string program = python();
    if (program.empty()) throw Error("No python3 was found. Install Python with PyTorch and Transformers, or choose one with /models python PATH.");
    const fs::path manifest = fs::temp_directory_path() / ("mason-transformers-" + new_id().substr(0, 12) + ".json");
    const fs::path log = fs::temp_directory_path() / ("mason-transformers-" + new_id().substr(0, 12) + ".log");
    const int pid = shell::spawn_owned(command(model, program, scripts, "check", device(cpu_only), 18399, 8192, manifest, true), log);
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::minutes(2);
    bool stopped = false;
    while (shell::is_running(pid)) {
        if (is_cancelled(cancel) || std::chrono::steady_clock::now() > deadline) { stopped = true; break; }
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
    }
    shell::stop_owned(pid);
    const Status found = read_status(manifest);
    std::error_code ignored;
    fs::remove(manifest, ignored);
    fs::remove(log, ignored);
    check_cancel(cancel);
    if (stopped) throw Error("The check did not finish in two minutes.");
    if (found.failed || found.text.empty()) throw Error(found.text.empty() ? program + " could not run the check." : found.text);
    return found.text + (found.context > 0 ? " Context: " + std::to_string(found.context) + " tokens." : "") + " Python: " + program + ".";
}

}  // namespace transformers

/// Serves a folder of Transformers weights with the Python program that ships with Mason. Loading large weights can
/// take minutes, so this waits fifteen, or longer for a large model.
std::unique_ptr<ModelServer> ModelServer::start_transformers(const LocalModel& model, int context, bool cpu_only, const std::function<void(const std::string&)>& progress, const CancelToken& cancel,
                                                             const std::function<void(int)>& stage) {
    const fs::path scripts = transformers::script_folder();
    if (scripts.empty()) throw Error("The Transformers server that ships with Mason was not found.");
    const std::string program = transformers::python();
    if (program.empty()) throw Error("No python3 was found. Install Python with PyTorch and Transformers, or choose one with /models python PATH.");
    int port = 0;
    for (int candidate = 18310; candidate < 18330 && port == 0; candidate++) {
        if (port_free(candidate)) port = candidate;
    }
    if (port == 0) throw Error("Ports 18310–18329 on this computer are all in use.");
    const std::string alias = "mason-" + new_id().substr(0, 8);
    const fs::path folder = data_home() / "model-servers";
    fs::create_directories(folder);
    shell::prune_server_logs(folder, 9);  // the newest ten, this one included; running servers' logs stay
    const fs::path manifest = folder / (alias + ".json");
    std::unique_ptr<ModelServer> server(new ModelServer());
    server->model = model;
    server->endpoint = {"http://127.0.0.1:" + std::to_string(port) + "/", alias, ""};
    server->context = context > 0 ? context : 8192;
    server->cpu_only = cpu_only;
    server->log = folder / (alias + ".log");
    server->pid_ = shell::spawn_owned(transformers::command(model, program, scripts, alias, transformers::device(cpu_only), port, server->context, manifest), server->log);
    if (stage) stage(1);
    const int minutes = std::max(15, load_minutes(model.bytes));
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::minutes(minutes);
    while (std::chrono::steady_clock::now() < deadline) {
        if (is_cancelled(cancel)) throw Cancelled();  // the server stops when `server` is destroyed
        const transformers::Status found = transformers::read_status(manifest);
        if (!server->running() || found.failed) throw Error(found.text.empty() ? "Python stopped while loading " + model.name + ". " + last_lines(server->log, 4) : found.text);
        if (const auto listed = OpenAIClient::models(server->endpoint.url, "", 1); listed && std::find(listed->begin(), listed->end(), alias) != listed->end()) {
            if (found.context > 0) server->context = found.context;
            // Ready only after a real reply, as for llama.cpp.
            ModelServer* raw = server.get();
            wait_until_ready(raw->endpoint, deadline, cancel, [&] { if (stage) stage(2); }, [raw] { return raw->running(); });
            if (stage) stage(3);
            return server;
        }
        if (progress) progress(found.text);
        std::this_thread::sleep_for(std::chrono::milliseconds(700));
    }
    throw Error(model.name + " did not finish loading in " + std::to_string(minutes) + " minutes. Log: " + server->log.string());
}

ModelServer::~ModelServer() { stop(); }
bool ModelServer::running() const { return shell::is_running(pid_); }
void ModelServer::stop() {
    if (pid_ > 0) {
        shell::stop_owned(pid_);
        {
            std::lock_guard<std::mutex> guard(stopped_lock);
            stopped_servers.emplace_back(log, std::chrono::steady_clock::now() + std::chrono::seconds(5));
        }
        forget_memory_reading();  // its memory is free again
    }
    pid_ = 0;
}

std::vector<RunningServer> detect_servers() {
    std::vector<std::pair<std::string, int>> ports = {{"llama.cpp", 8080}, {"LM Studio", 1234}, {"Ollama", 11434}};
    for (int port = 18310; port < 18320; port++) ports.push_back({"Mason", port});
    std::vector<std::future<std::vector<RunningServer>>> checks;
    for (const auto& [name, port] : ports) {
        checks.push_back(std::async(std::launch::async, [name = name, port = port] {
            std::vector<RunningServer> found;
            const std::string url = "http://127.0.0.1:" + std::to_string(port) + "/";
            if (!port_listening(port)) return found;  // nothing there: no HTTP request at all
            if (const auto listed = OpenAIClient::models(url, "", 0.8)) {
                for (size_t i = 0; i < listed->size(); i++) found.push_back({name, {url, (*listed)[i], ""}});
            }
            return found;
        }));
    }
    std::vector<RunningServer> all;
    for (auto& check : checks) {
        for (RunningServer& server : check.get()) all.push_back(std::move(server));
    }
    return all;
}

namespace {
constexpr const char* kSavedSettings = "The saved settings";
fs::path preferences_file() { return data_home() / "preferences.json"; }

Preferences preferences_from(const json& given) {
    Preferences preferences;
    const json saved = saved_file::object(given);
    if (saved.contains("lastEndpoint") && saved["lastEndpoint"].is_object()) {
        preferences.last_endpoint = ModelEndpoint{saved["lastEndpoint"].value("url", ""), saved["lastEndpoint"].value("model", ""), ""};
    }
    preferences.last_model_path = saved.value("lastModelPath", "");
    preferences.last_context = saved.value("lastContext", 0);
    preferences.last_cpu = saved.value("lastCpu", false);
    preferences.last_cache = {saved.value("lastKv", "f16"), saved.value("lastLayers", -1)};
    if (saved.contains("modelSetups") && saved["modelSetups"].is_object()) {
        for (const auto& [path, value] : saved["modelSetups"].items()) {
            if (!value.is_object() || !value.contains("context") || !value["context"].is_number_integer() ||
                !value.contains("cpu") || !value["cpu"].is_boolean()) continue;
            const auto context = value["context"].get<int64_t>();
            if (context >= 64 && context <= INT32_MAX) preferences.setups[path] = {static_cast<int>(context), value["cpu"].get<bool>(), {value.value("kv", "f16"), value.value("layers", -1)}, value.value("byHand", false)};
        }
    }
    preferences.python = saved.value("python", "");
    preferences.runtime = saved.value("runtime", "");
    preferences.full_step_details = saved.value("fullStepDetails", false);
    preferences.step_limit = saved.value("stepLimit", 0);
    preferences.time_limit_minutes = std::max(0, saved.value("timeLimitMinutes", 0));
    preferences.thread_beside_panel = std::max(0, saved.value("threadBesidePanel", 0));
    preferences.sidebar_width = std::max(0, saved.value("sidebarWidth", 0));
    preferences.changes_list_width = std::max(0, saved.value("changesListWidth", 0));
    preferences.chat_preview_width = std::max(0, saved.value("chatPreviewWidth", 0));
    preferences.chat_preview_height = std::max(0, saved.value("chatPreviewHeight", 0));
    preferences.include_common = saved.value("includeCommonModelFolders", true);
    preferences.model_destination = saved.value("modelDestination", "");
    preferences.previous_downloads = saved.value("previousDownloads", std::vector<std::string>{});
    if (saved.contains("modelFolders") && saved["modelFolders"].is_array()) {
        for (const json& folder : saved["modelFolders"]) {
            if (folder.is_string()) preferences.model_folders.push_back(folder.get<std::string>());
        }
    }
    return preferences;
}
}  // namespace

Preferences Preferences::load() { return saved_file::read_or_nothing(preferences_file(), preferences_from); }

std::string Preferences::problem() { return saved_file::problem(preferences_file(), kSavedSettings, preferences_from); }

Preferences Preferences::read() { return saved_file::read(preferences_file(), kSavedSettings, preferences_from); }

Preferences Preferences::to_change() { return saved_file::to_change(preferences_file(), kSavedSettings, preferences_from); }

void Preferences::save(bool report_failure) const {
    json saved = {{"lastModelPath", last_model_path}, {"lastContext", last_context}, {"lastCpu", last_cpu}};
    saved["lastKv"] = last_cache.kv;
    saved["lastLayers"] = last_cache.layers;
    for (const auto& [path, setup] : setups) saved["modelSetups"][path] = {{"context", setup.context}, {"cpu", setup.cpu}, {"kv", setup.cache.kv}, {"layers", setup.cache.layers}, {"byHand", setup.by_hand}};
    if (!python.empty()) saved["python"] = python;
    if (!runtime.empty()) saved["runtime"] = runtime;
    if (full_step_details) saved["fullStepDetails"] = true;
    if (step_limit > 0) saved["stepLimit"] = step_limit;
    if (time_limit_minutes > 0) saved["timeLimitMinutes"] = time_limit_minutes;
    if (thread_beside_panel > 0) saved["threadBesidePanel"] = thread_beside_panel;
    if (sidebar_width > 0) saved["sidebarWidth"] = sidebar_width;
    if (changes_list_width > 0) saved["changesListWidth"] = changes_list_width;
    if (chat_preview_width > 0 && chat_preview_height > 0) {
        saved["chatPreviewWidth"] = chat_preview_width;
        saved["chatPreviewHeight"] = chat_preview_height;
    }
    saved["includeCommonModelFolders"] = include_common;
    if (!model_destination.empty()) saved["modelDestination"] = model_destination;
    if (!previous_downloads.empty()) saved["previousDownloads"] = previous_downloads;
    if (!model_folders.empty()) saved["modelFolders"] = model_folders;
    if (last_endpoint) saved["lastEndpoint"] = {{"url", last_endpoint->url}, {"model", last_endpoint->model}};
    try { saved_file::write(preferences_file(), saved.dump(1), kSavedSettings, preferences_from); } catch (const Error&) { if (report_failure) throw; }
}

// ---- Hugging Face ----------------------------------------------------------------------------------------------

namespace {

bool has_tag(const HubModel& model, const char* tag) { return std::find(model.tags.begin(), model.tags.end(), tag) != model.tags.end(); }

std::string checked_repository(const std::string& id) {
    if (!rx::regex_match(id, rx::regex(R"([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+)")) || id.find("..") != std::string::npos) throw Error("Use a repository as OWNER/NAME.");
    return id;
}

json hub_get(const std::string& path, const CancelToken& cancel) {
    const HttpResponse response = http_get("https://huggingface.co/api/" + path, {}, 45, cancel);
    if (response.status == 401 || response.status == 403) throw HubMissing("Hugging Face refused access (HTTP " + std::to_string(response.status) + ").");
    if (response.status == 404) throw HubMissing("Hugging Face has no such repository.");
    if (response.status == 429) throw HubBusy("Hugging Face asked Mason to wait a few minutes.");
    if (response.status != 200) throw Error("Hugging Face returned HTTP " + std::to_string(response.status) + ".");
    return outside_json(response.body);
}

bool gated_flag(const json& item) { return item.contains("gated") && (item["gated"].is_string() || (item["gated"].is_boolean() && item["gated"].get<bool>())); }

std::string url_encode(const std::string& text) {
    std::string out;
    char buffer[4];
    for (unsigned char c : text) {
        if (std::isalnum(c) || c == '-' || c == '_' || c == '.' || c == '~') out += static_cast<char>(c);
        else { std::snprintf(buffer, sizeof buffer, "%%%02X", c); out += buffer; }
    }
    return out;
}

const char* const kQuality[] = {"Q8_0", "Q6_K", "Q5_K_M", "Q5_K_S", "Q4_K_M", "Q4_K_S", "IQ4_XS", "IQ4_NL", "Q3_K_L", "Q3_K_M"};
const char* const kTrusted[] = {"Qwen/", "unsloth/", "bartowski/", "ggml-org/", "lmstudio-community/", "mistralai/", "google/", "microsoft/", "deepseek-ai/", "ibm-granite/", "LiquidAI/", "openai/"};

}  // namespace

bool widely_used_publisher(const std::string& id) {
    return std::any_of(std::begin(kTrusted), std::end(kTrusted), [&](const char* owner) { return starts_with(id, owner); });
}

bool HubModel::is_gguf() const { return has_tag(*this, "gguf"); }

std::string HubModel::verdict() const {
    const std::string lower = to_lower(id);
    auto one_of = [&](std::initializer_list<const char*> tasks) { return std::any_of(tasks.begin(), tasks.end(), [&](const char* t) { return task == t; }); };
    if (has_tag(*this, "mlx") && !is_gguf()) return "Coding agent · MLX weights run on Apple silicon only; look for a GGUF build of this model";
    if (one_of({"text-to-image", "text-to-speech", "automatic-speech-recognition", "text-to-video", "image-to-image"})) {
        return "Not used by the agent · " + replace_all(task, "-", " ") + " models don't take part in coding work";
    }
    if (one_of({"feature-extraction", "sentence-similarity"}) || lower.find("embed") != std::string::npos) return "Not used by the agent · makes embeddings for search";
    if (task == "text-ranking" || lower.find("rerank") != std::string::npos) return "Not used by the agent · ranks search results";
    if (!is_gguf()) return "Coding agent · not a GGUF build; look for a GGUF build of this model";
    return task == "image-text-to-text" ? "Coding agent · vision · GGUF, runs in llama.cpp" : "Coding agent · GGUF, runs in llama.cpp";
}

std::string HubBuild::quant() const {
    std::string upper = file;
    std::transform(upper.begin(), upper.end(), upper.begin(), [](unsigned char c) { return static_cast<char>(std::toupper(c)); });
    for (const char* name : {"Q8_0", "Q6_K", "Q5_K_M", "Q5_K_S", "Q4_K_M", "Q4_K_S", "Q4_0", "IQ4_XS", "IQ4_NL", "Q3_K_L", "Q3_K_M", "Q3_K_S", "IQ3_M", "Q2_K", "BF16", "FP16", "F16"}) {
        if (upper.find(name) != std::string::npos) return name;
    }
    return "";
}

bool HubBuild::is_projector() const { return to_lower(file).find("mmproj") != std::string::npos; }

std::optional<HubBuild> HubRepository::projector() const {
    std::optional<HubBuild> chosen;
    int chosen_rank = 99;
    for (const HubBuild& build : builds) {
        if (!build.is_projector()) continue;
        const std::string name = to_lower(fs::path(build.file).filename().string());
        const int rank = name.find("bf16") != std::string::npos ? 1 : name.find("f16") != std::string::npos ? 0 : name.find("f32") != std::string::npos ? 2 : 3;
        if (!chosen || rank < chosen_rank || (rank == chosen_rank && build.bytes < chosen->bytes)) {
            chosen = build;
            chosen_rank = rank;
        }
    }
    return chosen;
}

std::vector<HubBuild> HubBuild::files() const {
    if (parts.empty()) return {HubBuild{file, bytes, sha256}};
    return parts;
}

std::optional<HubBuild> HubRepository::suggested(int64_t budget) const {
    for (const char* quality : kQuality) {
        for (const HubBuild& build : builds) {
            if (!build.is_projector() && build.parts.empty() && build.quant() == quality && memory_needed_bytes(build.bytes) <= budget) return build;
        }
    }
    return std::nullopt;
}

json hub_card(const std::string& id, const CancelToken& cancel) { return hub_get("models/" + checked_repository(id) + "?expand[]=pipeline_tag&expand[]=tags", cancel); }

std::vector<HubModel> hub_search(const std::string& query, const CancelToken& cancel) {
    const std::string text = trim(query);
    if (text.empty() || text.size() > 200) throw Error("Search for 1–200 characters.");
    // "task:image-text-to-text" lists GGUF builds by the task their card declares, instead of by name.
    // With expand the listing returns only the fields named (plus the id), so every field read below is named, and
    // gguf brings parameters, context and the chat template into the list itself.
    const std::string fields = "&expand%5B%5D=downloads&expand%5B%5D=likes&expand%5B%5D=tags&expand%5B%5D=pipeline_tag&expand%5B%5D=gated&expand%5B%5D=gguf&expand%5B%5D=lastModified";
    // "author:unsloth" lists one publisher's GGUF repositories, most downloaded first (Models › Picks for this PC).
    const std::string address = (starts_with(text, "task:")     ? "models?pipeline_tag=" + url_encode(trim(text.substr(5))) + "&filter=gguf&sort=downloads&direction=-1&limit=40"
                                 : starts_with(text, "author:") ? "models?author=" + url_encode(trim(text.substr(7))) + "&filter=gguf&sort=downloads&direction=-1&limit=100"
                                                                : "models?search=" + url_encode(text) + "&sort=downloads&direction=-1&limit=40") + fields;
    const json list = hub_get(address, cancel);
    std::vector<HubModel> gguf, other;
    if (!list.is_array()) return gguf;
    for (const json& item : list) {
        if (!item.is_object()) continue;
        HubModel model;
        model.id = item.value("id", item.value("modelId", ""));
        if (model.id.empty()) continue;
        model.downloads = item.value("downloads", int64_t{0});
        model.likes = item.value("likes", int64_t{0});
        if (item.contains("tags") && item["tags"].is_array()) {
            for (const json& tag : item["tags"]) {
                if (tag.is_string()) model.tags.push_back(tag.get<std::string>());
            }
        }
        model.task = item.contains("pipeline_tag") && item["pipeline_tag"].is_string() ? item["pipeline_tag"].get<std::string>() : "";
        model.gated = gated_flag(item);
        model.modified = item.contains("lastModified") && item["lastModified"].is_string() ? item["lastModified"].get<std::string>() : "";
        model.entry = item;
        (model.is_gguf() ? gguf : other).push_back(std::move(model));
    }
    gguf.insert(gguf.end(), other.begin(), other.end());
    return gguf;
}

HubRepository hub_inspect(const std::string& id, const CancelToken& cancel) {
    const json info = hub_get("models/" + checked_repository(id) + "?blobs=true", cancel);
    // The entry with its gguf block: parameters, context length and chat template, read before any download.
    json entry = nullptr;
    try {
        entry = hub_get("models/" + checked_repository(id) + "?expand[]=gguf&expand[]=pipeline_tag&expand[]=tags", cancel);
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception&) {
        // The page alone still lists the files.
    }
    return hub_repository(id, info, entry);
}

HubRepository hub_files(const std::string& id, const CancelToken& cancel) { return hub_repository(id, hub_get("models/" + checked_repository(id) + "?blobs=true", cancel), nullptr); }

HubRepository hub_repository(const std::string& id, const json& info, const json& entry) {
    HubRepository repository;
    repository.entry = entry;
    repository.id = id;
    repository.revision = info.is_object() ? info.value("sha", "") : "";
    if (!rx::regex_match(repository.revision, rx::regex("[a-f0-9]{40}"))) throw Error("Hugging Face did not return a pinned commit for " + id + ".");
    if (info.contains("cardData") && info["cardData"].is_object() && info["cardData"].contains("license") && info["cardData"]["license"].is_string()) {
        repository.license = info["cardData"]["license"].get<std::string>();
    }
    repository.gated = gated_flag(info);
    if (info.is_object()) {
        repository.pipeline_tag = info.value("pipeline_tag", "");
        for (const json& tag : info.value("tags", json::array())) {
            if (tag.is_string()) repository.tags.push_back(tag.get<std::string>());
        }
    }
    repository.builds = hub_builds(info.value("siblings", json::array()));
    return repository;
}

std::vector<HubBuild> hub_builds(const json& siblings) {
    // A split model's parts ("…-00001-of-00003.gguf") become one build, under the name of its first part; they may sit
    // in a folder of their own (BF16/…). The parts must all be listed, or the build is left out.
    static const rx::regex split_part(R"(^(.*)-(\d{5})-of-(\d{5})\.gguf$)", rx::regex::icase);
    std::vector<HubBuild> builds;
    std::map<std::string, std::vector<std::pair<int, HubBuild>>> splits;
    std::map<std::string, int> counts;
    if (!siblings.is_array()) return builds;
    for (const json& file : siblings) {
        if (!file.is_object()) continue;
        const std::string name = file.value("rfilename", "");
        if (!ends_with(to_lower(name), ".gguf") || name.find("..") != std::string::npos || starts_with(name, "/")) continue;
        // An importance matrix (imatrix*.gguf) is what the quantiser used, not a model. A build made with one may have the word in its
        // name too, beside its quant.
        const std::string own = to_lower(fs::path(name).filename().string());
        if (starts_with(own, "imatrix") || ends_with(own, ".imatrix.gguf") || (own.find("imatrix") != std::string::npos && quant_in_name(own).empty())) continue;
        if (!file.contains("lfs") || !file["lfs"].is_object()) continue;
        const std::string hash = file["lfs"].value("sha256", "");
        if (!rx::regex_match(hash, rx::regex("[a-f0-9]{64}"))) continue;
        // A size no file has (none, below zero, over 100 TB) is not a file to offer, and would not add up.
        const json& given = file["lfs"].contains("size") ? file["lfs"]["size"] : file.contains("size") ? file["size"] : file;
        const double said = given.is_number() ? given.get<double>() : 0;
        if (!(said >= 1 && said <= 1e14)) continue;
        const int64_t size = static_cast<int64_t>(said);
        rx::smatch part;
        if (rx::regex_match(name, part, split_part)) {
            const std::string stem = part[1].str() + "|" + part[3].str();
            splits[stem].push_back({std::stoi(part[2].str()), HubBuild{name, size, hash}});
            counts[stem] = std::stoi(part[3].str());
            continue;
        }
        builds.push_back({name, size, hash});
    }
    for (auto& [stem, found] : splits) {
        std::sort(found.begin(), found.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
        bool whole = static_cast<int>(found.size()) == counts[stem];
        for (size_t i = 0; whole && i < found.size(); i++) whole = found[i].first == static_cast<int>(i) + 1;
        if (!whole) continue;
        HubBuild build = found.front().second;
        build.bytes = 0;
        for (const auto& [index, piece] : found) {
            build.bytes += piece.bytes;
            build.parts.push_back(piece);
        }
        builds.push_back(std::move(build));
    }
    std::sort(builds.begin(), builds.end(), [](const HubBuild& a, const HubBuild& b) { return a.bytes < b.bytes; });
    return builds;
}

fs::path hub_download(const HubBuild& build, const HubRepository& repository, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel) {
    checked_repository(repository.id);
    // A partial file of the same published file is resumed; Cancelled and interruptions keep it for later.
    // A split model is fetched part by part; the first part is the one returned.
    fs::path target;
    int64_t before = 0;
    for (const HubBuild& file : build.files()) {
        const fs::path saved = downloads::fetch_file(repository, file, [&](int64_t done, int64_t) { if (progress) progress(before + done, build.bytes); }, cancel);
        if (target.empty()) target = saved;
        before += file.bytes;
    }
    // What the model card declares stays with the download, so the model can show it before it is ever started.
    try {
        abilities::save_download(data_home(), target, repository);
    } catch (const std::exception&) {
    }
    return target;
}

}  // namespace mason
