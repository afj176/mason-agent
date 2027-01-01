#include "model_updates.hpp"

#include "models_view.hpp"
#include "rx.hpp"
#include "updates.hpp"

#include <algorithm>
#include <fcntl.h>
#include <sys/file.h>
#include <thread>
#include <unistd.h>

namespace mason {
namespace {

constexpr int64_t kLargestList = 16 << 20;
constexpr std::time_t kAgain = 60 * 60;

/// Holds an exclusive lock on the list for as long as it lives.
struct Hold {
    int fd = -1;
    explicit Hold(const fs::path& home) {
        std::error_code ignored;
        fs::create_directories(home, ignored);
        fd = ::open((home / "model-updates.lock").c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0600);
        if (fd >= 0) ::flock(fd, LOCK_EX);
    }
    ~Hold() {
        if (fd >= 0) {
            ::flock(fd, LOCK_UN);
            ::close(fd);
        }
    }
    Hold(const Hold&) = delete;
    Hold& operator=(const Hold&) = delete;
};

std::string iso(std::time_t at) {
    std::tm parts{};
    gmtime_r(&at, &parts);
    char buffer[32];
    std::strftime(buffer, sizeof buffer, "%Y-%m-%dT%H:%M:%SZ", &parts);
    return buffer;
}

/// "2026-12-31T09:30:00Z", also with a part of a second and another time zone. 0 when it is neither.
std::time_t from_iso(const std::string& text) {
    static const rx::regex shape(R"(^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.\d+)?(?:Z|([+-])(\d{2}):(\d{2}))$)");
    rx::smatch found;
    if (!rx::regex_match(text, found, shape)) return 0;
    std::tm parts{};
    if (!strptime(found[1].str().c_str(), "%Y-%m-%dT%H:%M:%S", &parts)) return 0;
    const std::time_t at = timegm(&parts);
    if (!found[2].matched) return at;
    const std::time_t zone = std::stoi(found[3].str()) * 3600 + std::stoi(found[4].str()) * 60;
    return found[2].str() == "+" ? at - zone : at + zone;
}

/// A build's name without its parts: it is the same build when it is split another way.
std::string whole(const std::string& path) {
    static const rx::regex parts(R"(-\d{5}-of-\d{5}\.gguf$)", rx::regex::icase);
    return to_lower(rx::regex_replace(path, parts, ".gguf"));
}

std::string name_of(const std::string& path) { return fs::path(path).filename().string(); }

/// Its path in a Hugging Face cache's copy of the repository; empty for a file that isn't in one.
std::string cached(const std::string& path) {
    static const rx::regex inside(R"(/models--[^/]+/snapshots/[^/]+/(.+)$)");
    rx::smatch found;
    return rx::regex_search(path, found, inside) ? found[1].str() : "";
}

/// The hash a Hugging Face cache names a file's contents by; empty where it keeps no such names.
std::string stored(const fs::path& file) {
    std::error_code failure;
    const std::string name = fs::read_symlink(file, failure).filename().string();
    static const rx::regex hash("[a-fA-F0-9]{64}");
    return !failure && rx::regex_match(name, hash) ? to_lower(name) : "";
}

int64_t size_of(const fs::path& file) {
    std::error_code failure;
    const auto size = fs::file_size(file, failure);
    return failure ? -1 : static_cast<int64_t>(size);
}

json listed(const std::vector<HubBuild>& builds) {
    json files = json::array();
    for (const HubBuild& build : builds) {
        for (const HubBuild& file : build.files()) files.push_back({{"Path", file.file}, {"Size", file.bytes}, {"Hash", file.sha256}, {"Lfs", true}});
    }
    return files;
}

std::vector<HubBuild> builds_of(const json& files) {
    json siblings = json::array();
    for (const json& file : files) siblings.push_back({{"rfilename", file.at("Path")}, {"lfs", {{"size", file.at("Size")}, {"sha256", file.at("Hash")}}}});
    return hub_builds(siblings);
}

bool counts(const LocalModel& model) { return !model.transformers && model.startable(); }

}  // namespace

std::string ModelUpdate::button() const { return (replaces() ? "Update, " : "Get it, ") + models_view::gb_text(static_cast<double>(fetch)); }

std::string ModelUpdate::hint() const {
    if (!replaces()) return "The file you have belongs to another program and stays where it is.";
    return kept.empty() ? "It takes the place of the one you have." : "Only what changed is downloaded. It takes the place of the one you have.";
}

UnfinishedDownload ModelUpdate::download(const HubRepository& read) const {
    UnfinishedDownload download = downloads::prepare(read, build, reader);
    if (!replaces()) return download;
    download.folder = folder;
    download.kept = kept;
    download.former = former;
    download.own = own;
    return download;
}

std::string ModelUpdate::coming_text(const UnfinishedDownload& download, const std::string& progress) {
    return download.problem.empty() ? "Newer version: " + progress : "The newer version stopped downloading";
}

ModelUpdates::ModelUpdates(fs::path home) : home_(std::move(home)), path_(home_ / "model-updates.json") { refresh(); }

std::map<std::string, ModelUpdates::Known> ModelUpdates::load() const {
    std::map<std::string, Known> found;
    try {
        const int64_t size = size_of(path_);
        if (size < 0 || size > kLargestList) return found;
        const json saved = outside_json(read_file(path_));
        if (!saved.is_object() || saved.value("Version", 0) != 1 || !saved.contains("Repositories") || !saved["Repositories"].is_object()) return found;
        for (const auto& [id, one] : saved["Repositories"].items()) {
            if (!one.is_object() || !one.contains("Checked") || !one["Checked"].is_string() || !one.contains("Files") || !one["Files"].is_array()) continue;
            const bool whole = std::all_of(one["Files"].begin(), one["Files"].end(), [](const json& file) {
                return file.is_object() && file.contains("Path") && file["Path"].is_string() && file.contains("Hash") && file["Hash"].is_string() && file.contains("Size") && file["Size"].is_number();
            });
            if (whole) found[id] = {from_iso(one["Checked"].get<std::string>()), one["Files"]};
        }
    } catch (const std::exception&) {
        // It is only what Hugging Face said, so a list that can't be read is asked for again.
        found.clear();
    }
    return found;
}

/// Takes over what the app or a `mason` beside this one has read since.
void ModelUpdates::refresh() {
    const std::string print = disk_print({path_}, 0);
    if (print == seen_) return;
    seen_ = print;
    for (auto& [id, one] : load()) {
        const std::string key = to_lower(id);
        const auto mine = read_.find(key);
        if (mine != read_.end() && mine->second.checked >= one.checked) continue;
        read_[key] = std::move(one);
        written_[key] = id;
    }
}

void ModelUpdates::keep(const std::string& repository, json files, std::time_t at) {
    const std::lock_guard<std::recursive_mutex> guard(lock_);
    const Hold hold(home_);
    refresh();
    const std::string key = to_lower(repository);
    read_[key] = {at, std::move(files)};
    written_.emplace(key, repository);
    json all = json::object();
    for (const auto& [id, one] : read_) all[written_[id]] = {{"Checked", iso(one.checked)}, {"Files", one.files}};
    try {
        write_file_atomic(path_, json{{"Version", 1}, {"Repositories", all}}.dump(-1, ' ', false, json::error_handler_t::replace));
        seen_ = disk_print({path_}, 0);
    } catch (const std::exception&) {
        // Without the file it is asked for again at the next start.
    }
}

HubRepository ModelUpdates::ask(const std::string& id, const CancelToken& cancel, const Read& read, std::time_t now) {
    try {
        HubRepository repository = read(id, cancel);
        keep(id, listed(repository.builds), now);
        return repository;
    } catch (const HubMissing&) {
        keep(id, json::array(), now);
        throw;
    }
}

/// "Check for updates" in the settings. Every row of a list asks, so the file is read every few seconds at most.
bool ModelUpdates::allowed() {
    const auto now = std::chrono::steady_clock::now();
    if (!on_at_ || now - *on_at_ > std::chrono::seconds(3)) {
        on_ = updates::load(home_).enabled;
        on_at_ = now;
    }
    return on_;
}

const ModelUpdates::Records& ModelUpdates::records() {
    const std::string print = disk_print({home_ / "model-downloads.json"}, 0);
    if (print != records_seen_) {
        records_ = downloads::records(home_);
        records_seen_ = print;
    }
    return records_;
}

std::string ModelUpdates::source_of(const LocalModel& model) {
    const Records& all = records();
    const auto record = all.find(downloads::place_of(model.path));
    return record != all.end() && !record->second.repository.empty() ? record->second.repository : model.repository();
}

std::string ModelUpdates::repository_of(const LocalModel& model) {
    const std::lock_guard<std::recursive_mutex> guard(lock_);
    return source_of(model);
}

std::vector<std::string> ModelUpdates::sources(const std::vector<LocalModel>& models) {
    std::map<std::string, std::string> found;
    for (const LocalModel& model : models) {
        if (!counts(model)) continue;
        if (const std::string id = source_of(model); !id.empty()) found.emplace(to_lower(id), id);
    }
    std::vector<std::string> ids;
    for (const auto& [key, id] : found) ids.push_back(id);
    return ids;
}

bool ModelUpdates::check(const std::vector<LocalModel>& models, const CancelToken& cancel, const Read& read, std::time_t now) {
    std::vector<std::string> due;
    {
        const std::lock_guard<std::recursive_mutex> guard(lock_);
        if (!allowed()) return false;
        refresh();
        for (const std::string& id : sources(models)) {
            const std::string key = to_lower(id);
            if (const auto failed = tried_.find(key); failed != tried_.end() && now >= failed->second && now - failed->second < kAgain) continue;
            const auto last = read_.find(key);
            // One from a clock that was ahead would never be a day old.
            if (last == read_.end() || now - last->second.checked >= updates::kInterval || last->second.checked - now > kAgain) due.push_back(id);
        }
    }
    std::atomic<size_t> next{0};
    std::atomic<bool> any{false};
    const auto work = [&] {
        for (size_t at = next++; at < due.size() && !is_cancelled(cancel); at = next++) {
            const std::string& id = due[at];
            try {
                ask(id, cancel, read, now);
                any = true;
            } catch (const HubMissing&) {
                // That is an answer too.
            } catch (const std::exception&) {
                if (is_cancelled(cancel)) return;
                const std::lock_guard<std::recursive_mutex> guard(lock_);
                tried_[to_lower(id)] = now;
            }
        }
    };
    std::vector<std::thread> threads;
    for (size_t i = 1; i < std::min<size_t>(4, due.size()); i++) threads.emplace_back(work);
    work();
    for (std::thread& thread : threads) thread.join();
    return any;
}

std::string ModelUpdates::nothing(const std::vector<LocalModel>& models, std::time_t now) {
    const std::lock_guard<std::recursive_mutex> guard(lock_);
    if (!allowed()) return "Update checks are off. /update on switches them back on.";
    const std::vector<std::string> from = sources(models);
    if (from.empty()) return "None of these models came from Hugging Face, so Mason doesn’t know of newer ones.";
    const bool all = std::all_of(from.begin(), from.end(), [&](const std::string& id) {
        const auto last = read_.find(to_lower(id));
        return last != read_.end() && now - last->second.checked < updates::kInterval;
    });
    return all ? "Your models are up to date." : "Hugging Face didn’t answer, so Mason doesn’t know of newer ones. Try again later.";
}

std::optional<ModelUpdate> ModelUpdates::of(const LocalModel& model, const std::vector<LocalModel>& models) {
    const std::lock_guard<std::recursive_mutex> guard(lock_);
    if (!counts(model) || !allowed()) return std::nullopt;
    const std::string repository = source_of(model);
    if (repository.empty()) return std::nullopt;
    refresh();
    const auto known = read_.find(to_lower(repository));
    if (known == read_.end() || known->second.files.empty()) return std::nullopt;
    if (!known->second.builds) known->second.builds = builds_of(known->second.files);
    return compare(model, repository, *known->second.builds, models);
}

std::optional<ModelUpdate> ModelUpdates::newer(const LocalModel& model, const HubRepository& repository, const std::vector<LocalModel>& models) {
    const std::lock_guard<std::recursive_mutex> guard(lock_);
    return counts(model) ? compare(model, repository.id, repository.builds, models) : std::nullopt;
}

std::optional<ModelUpdate> ModelUpdates::compare(const LocalModel& model, const std::string& repository, const std::vector<HubBuild>& builds, const std::vector<LocalModel>& models) {
    const Records& all = records();
    const fs::path folder = fs::path(model.path).parent_path();
    const auto record_of = [&](const std::string& name) -> std::optional<downloads::Record> {
        const auto found = all.find(downloads::place_of(folder / name));
        if (found == all.end() || to_lower(found->second.repository) != to_lower(repository)) return std::nullopt;
        return found->second;
    };
    const std::string inside = cached(model.path), name = name_of(model.path);
    const std::optional<downloads::Record> own = record_of(name);
    // Mason's own folder names the repository, also where a record is missing.
    const bool ours = inside.empty() && (own || to_lower(model.repository()) == to_lower(repository));
    if (!ours && inside.empty()) return std::nullopt;
    // A record from before says only the file's name.
    const bool by_path = !inside.empty() || (own && own->bytes >= 0);
    const std::string mine = !inside.empty() ? inside : by_path ? own->file : name;
    const auto same_build = [&](const HubBuild& build) { return !build.is_projector() && whole(by_path ? build.file : name_of(build.file)) == whole(mine); };
    const auto build = std::find_if(builds.begin(), builds.end(), same_build);
    if (build == builds.end()) return std::nullopt;
    // The build as it is now may be here already, as another file.
    for (const LocalModel& other : models) {
        if (other.path != model.path && counts(other) && other.bytes == build->bytes && to_lower(name_of(other.path)) == to_lower(name_of(build->file)) && to_lower(source_of(other)) == to_lower(repository)) return std::nullopt;
    }
    // The image reader that loads with it, as the repository has it now.
    std::optional<HubBuild> reader;
    if (!model.reader.empty()) {
        for (const HubBuild& one : builds) {
            if (one.is_projector() && name_of(one.file) == name_of(model.reader) && (!reader || one.file.size() < reader->file.size())) reader = one;
        }
    }
    const std::vector<HubBuild> files = build->files();
    if (!ours) {
        bool same = model.bytes == build->bytes;
        const std::vector<fs::path> parts = gguf_parts(model.path);
        for (size_t i = 0; same && i < files.size() && i < parts.size(); i++) {
            const std::string hash = stored(parts[i]);
            same = hash.empty() || hash == files[i].sha256;
        }
        if (same) return std::nullopt;
        return ModelUpdate{repository, *build, reader, build->bytes + (reader ? reader->bytes : 0)};
    }
    const auto has = [&](const HubBuild& file) {
        const std::string here = name_of(file.file);
        const std::optional<downloads::Record> record = record_of(here);
        if (record && !record->sha256.empty()) return record->bytes == file.bytes && record->sha256 == file.sha256;
        // Nobody wrote down what it was, so only its size can tell.
        return size_of(folder / here) == file.bytes;
    };
    // A reader that Mason didn't download with it isn't this download's to change.
    if (reader && (fs::path(model.reader).parent_path() != folder || !record_of(name_of(model.reader)))) reader.reset();
    ModelUpdate update{repository, *build, reader, 0, folder};
    std::vector<HubBuild> wanted = files;
    if (reader) wanted.push_back(*reader);
    for (const HubBuild& file : wanted) {
        if (has(file)) update.kept.insert(file.file);
        else update.fetch += file.bytes;
    }
    if (update.fetch == 0) return std::nullopt;
    std::set<std::string> old;
    for (const fs::path& part : gguf_parts(model.path)) old.insert(part.filename().string());
    for (const HubBuild& file : files) {
        const std::string here = name_of(file.file);
        if (!old.erase(here) && !record_of(here)) update.own.push_back(here);
    }
    update.former.assign(old.begin(), old.end());
    return update;
}

std::optional<UnfinishedDownload> ModelUpdates::coming(const LocalModel& model, const std::vector<UnfinishedDownload>& unfinished) {
    const std::lock_guard<std::recursive_mutex> guard(lock_);
    const bool copy = !cached(model.path).empty();
    for (const UnfinishedDownload& download : unfinished) {
        if (download.files.empty()) continue;
        const std::string& first = download.files.front().file;
        if (download.update() ? downloads::place_of(model.path) == downloads::place_of(download.folder / name_of(model.path)) && whole(name_of(first)) == whole(name_of(model.path))
                              : copy && to_lower(source_of(model)) == to_lower(download.repository.id) && whole(first) == whole(cached(model.path))) return download;
    }
    return std::nullopt;
}

}  // namespace mason
