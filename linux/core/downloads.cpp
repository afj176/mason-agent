#include "downloads.hpp"
#include "abilities.hpp"
#include "download_retry.hpp"
#include "rx.hpp"
#include "saved_file.hpp"

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cerrno>
#include <cstdio>
#include <chrono>
#include <condition_variable>
#include <fcntl.h>
#include <fstream>
#include <mutex>
#include <set>
#include <signal.h>
#include <sys/file.h>
#include <thread>
#include <unistd.h>

namespace mason {

namespace {

/// Holds an exclusive lock on model-downloads.lock (the same lock save_download takes) for as long as it lives.
struct ListLock {
    int fd = -1;
    explicit ListLock(const fs::path& home) {
        std::error_code ignored;
        fs::create_directories(home, ignored);
        fd = ::open((home / "model-downloads.lock").c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0600);
        if (fd >= 0) ::flock(fd, LOCK_EX);
    }
    ~ListLock() {
        if (fd >= 0) {
            ::flock(fd, LOCK_UN);
            ::close(fd);
        }
    }
    ListLock(const ListLock&) = delete;
    ListLock& operator=(const ListLock&) = delete;
};

json read_list(const fs::path& home) { return saved_file::read_or_nothing(home / "model-downloads.json", downloads::list_from); }

json build_json(const HubBuild& build) { return {{"file", build.file}, {"bytes", build.bytes}, {"sha256", build.sha256}}; }

json download_json(const UnfinishedDownload& download) {
    json files = json::array();
    for (const HubBuild& build : download.files) files.push_back(build_json(build));
    json item = {{"name", download.name}, {"repository", download.repository.id}, {"revision", download.repository.revision}, {"license", download.repository.license},
                 {"gated", download.repository.gated}, {"pipelineTag", download.repository.pipeline_tag}, {"tags", download.repository.tags}, {"files", files},
                 {"useAfter", download.use_after}};
    if (download.pid > 0) item["pid"] = download.pid;
    if (!download.stop.empty()) item["stop"] = download.stop;
    if (!download.problem.empty()) item["problem"] = download.problem;
    if (download.update()) {
        item["folder"] = download.folder.string();
        item["kept"] = download.kept;
        item["former"] = download.former;
        if (!download.own.empty()) item["own"] = download.own;
        if (download.placing) item["placing"] = true;
    }
    return item;
}

std::optional<UnfinishedDownload> download_from(const json& item) {
    if (!item.is_object()) return std::nullopt;
    UnfinishedDownload download;
    download.name = item.value("name", "");
    download.repository.id = item.value("repository", "");
    download.repository.revision = item.value("revision", "");
    download.repository.license = item.value("license", "");
    download.repository.gated = item.value("gated", false);
    download.repository.pipeline_tag = item.value("pipelineTag", "");
    if (item.contains("tags") && item["tags"].is_array()) {
        for (const json& tag : item["tags"]) {
            if (tag.is_string()) download.repository.tags.push_back(tag.get<std::string>());
        }
    }
    download.use_after = item.value("useAfter", false);
    download.pid = item.value("pid", 0);
    download.stop = item.value("stop", "");
    download.problem = item.value("problem", "");
    static const rx::regex repository(R"([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+)"), revision("[a-f0-9]{40}"), hash("[a-f0-9]{64}");
    if (!rx::regex_match(download.repository.id, repository) || download.repository.id.find("..") != std::string::npos || !rx::regex_match(download.repository.revision, revision)) return std::nullopt;
    if (!item.contains("files") || !item["files"].is_array()) return std::nullopt;
    for (const json& file : item["files"]) {
        if (!file.is_object()) return std::nullopt;
        HubBuild build{file.value("file", ""), file.value("bytes", int64_t{0}), to_lower(file.value("sha256", ""))};
        // A saved name is a file name inside the repository, never a way out of Mason's model folder.
        if (build.file.empty() || build.file.find("..") != std::string::npos || starts_with(build.file, "/") || build.bytes <= 0 || !rx::regex_match(build.sha256, hash)) return std::nullopt;
        download.files.push_back(std::move(build));
    }
    if (download.files.empty()) return std::nullopt;
    download.folder = item.value("folder", "");
    if (!download.folder.empty() && !download.folder.is_absolute()) return std::nullopt;
    if (download.update()) {
        for (const json& name : item.value("kept", json::array())) {
            if (name.is_string()) download.kept.insert(name.get<std::string>());
        }
        for (const auto& [key, names] : {std::pair{"former", &download.former}, std::pair{"own", &download.own}}) {
            for (const json& name : item.value(key, json::array())) {
                // A model file in that folder, never anything else.
                if (name.is_string() && fs::path(name.get<std::string>()).filename() == name.get<std::string>() && ends_with(to_lower(name.get<std::string>()), ".gguf")) names->push_back(name.get<std::string>());
            }
        }
        download.placing = item.value("placing", false);
    }
    if (download.name.empty()) download.name = downloads::shown_name(download.repository, download.files.front());
    return download;
}

int64_t size_of(const fs::path& path) {
    std::error_code failure;
    const auto size = fs::file_size(path, failure);
    return failure ? -1 : static_cast<int64_t>(size);
}

fs::path meta_of(const fs::path& partial) {
    fs::path meta = partial;
    meta += ".json";
    return meta;
}

/// One part of a file's path in a Hugging Face URL.
std::string url_part(const std::string& text) {
    std::string out;
    char buffer[4];
    for (unsigned char c : text) {
        if (std::isalnum(c) || c == '-' || c == '_' || c == '.' || c == '~') out += static_cast<char>(c);
        else {
            std::snprintf(buffer, sizeof buffer, "%%%02X", c);
            out += buffer;
        }
    }
    return out;
}

void remove_partial(const fs::path& partial) {
    std::error_code failure;
    fs::remove(partial, failure);
    fs::remove(meta_of(partial), failure);
}

fs::path with(fs::path path, const std::string& ending) {
    path += ending;
    return path;
}

/// A file of a newer version that is here and checked, and waits for the others.
fs::path ready_of(const UnfinishedDownload& download, const HubBuild& build) { return with(download.target(build), ".new"); }

/// Whether two files have the same contents.
bool same_contents(const fs::path& one, const fs::path& other) {
    if (size_of(one) < 0 || size_of(one) != size_of(other)) return false;
    std::ifstream a(one, std::ios::binary), b(other, std::ios::binary);
    std::vector<char> x(1 << 20), y(1 << 20);
    while (a && b) {
        a.read(x.data(), static_cast<std::streamsize>(x.size()));
        b.read(y.data(), static_cast<std::streamsize>(y.size()));
        if (a.gcount() != b.gcount() || !std::equal(x.begin(), x.begin() + a.gcount(), y.begin())) return false;
    }
    return a.eof() && b.eof();
}

/// Moves a file of the user's out of the way of a new one, to a name nothing has yet.
void keep_beside(const fs::path& file) {
    std::error_code failure;
    fs::path beside = with(file, ".before-update");
    for (int n = 2; fs::exists(fs::symlink_status(beside, failure)); n++) beside = with(file, ".before-update-" + std::to_string(n));
    fs::rename(file, beside, failure);
    if (failure) throw Error(DownloadRetry::disk_words(failure.value()));
}

/// Whether a file's contents are what was published.
bool matches(const fs::path& file, const HubBuild& build, const CancelToken& cancel) {
    if (size_of(file) != build.bytes) return false;
    std::ifstream in(file, std::ios::binary);
    Sha256 whole;
    std::vector<char> buffer(1 << 20);
    while (in) {
        check_cancel(cancel);
        in.read(buffer.data(), static_cast<std::streamsize>(buffer.size()));
        whole.update(buffer.data(), static_cast<size_t>(in.gcount()));
    }
    return in.eof() && whole.hex() == to_lower(build.sha256);
}

/// Has the disk write down what is in a file, or which names a folder has.
void keep_on_disk(const fs::path& path) {
    const int fd = ::open(path.c_str(), O_RDONLY | O_CLOEXEC);
    if (fd < 0) return;
    ::fsync(fd);
    ::close(fd);
}

}  // namespace

std::string UnfinishedDownload::key() const { return repository.id + "/" + (files.empty() ? std::string() : files.front().file); }

int64_t UnfinishedDownload::total() const {
    int64_t all = 0;
    for (const HubBuild& build : files) all += kept.count(build.file) ? 0 : build.bytes;
    return all;
}

fs::path UnfinishedDownload::target(const HubBuild& build) const { return update() ? folder / fs::path(build.file).filename() : downloads::target_of(repository.id, build); }
fs::path UnfinishedDownload::partial(const HubBuild& build) const { return with(target(build), ".partial"); }

int64_t UnfinishedDownload::done() const {
    int64_t all = 0;
    for (const HubBuild& build : files) {
        if (kept.count(build.file)) continue;
        if (size_of(update() ? ready_of(*this, build) : target(build)) == build.bytes || (placing && size_of(target(build)) == build.bytes)) all += build.bytes;
        else all += std::max<int64_t>(0, std::min(build.bytes, size_of(partial(build))));
    }
    return all;
}

bool UnfinishedDownload::running() const {
    if (pid <= 0) return false;
    return ::kill(static_cast<pid_t>(pid), 0) == 0 || errno == EPERM;
}

namespace downloads {

fs::path target_of(const std::string& repository, const HubBuild& build) {
    return download_folder() / replace_all(repository, "/", "--") / fs::path(build.file).filename();
}

fs::path partial_of(const std::string& repository, const HubBuild& build) { return with(target_of(repository, build), ".partial"); }

std::string shown_name(const HubRepository& repository, const HubBuild& build) {
    std::string shown = repository.id.substr(repository.id.find('/') + 1);
    for (const char* suffix : {"-GGUF", "-gguf"}) {
        if (ends_with(shown, suffix)) shown = shown.substr(0, shown.size() - std::string(suffix).size());
    }
    // The last quantisation-shaped part of the name, so UD-Q4_K_XL or Q4_1 are named in full.
    static const rx::regex shaped(R"((?:UD-)?(?:I?Q\d[A-Z0-9_]*|MXFP\d[A-Z0-9_]*|BF16|F16|F32))", rx::regex::icase);
    const std::string stem = fs::path(build.file).stem().string();
    std::string quant;
    for (auto it = rx::sregex_iterator(stem.begin(), stem.end(), shaped); it != rx::sregex_iterator(); ++it) quant = it->str();
    std::transform(quant.begin(), quant.end(), quant.begin(), [](unsigned char c) { return static_cast<char>(std::toupper(c)); });
    if (quant.empty()) quant = build.quant();
    if (!quant.empty()) shown += " " + quant;
    return shown;
}

UnfinishedDownload prepare(const HubRepository& repository, const HubBuild& build, const std::optional<HubBuild>& companion, bool use_after) {
    UnfinishedDownload download;
    download.name = shown_name(repository, build);
    download.repository = repository;
    download.repository.builds.clear();
    download.repository.entry = nullptr;
    for (const HubBuild& file : build.files()) download.files.push_back(file);
    if (companion) download.files.push_back(*companion);
    download.use_after = use_after;
    // Another version of the model is here under these names. It stays whole until this one is, and what has the same size is
    // only fetched when it turns out to be something else.
    const bool other = std::any_of(download.files.begin(), download.files.end(), [&](const HubBuild& file) {
        const int64_t here = file.is_projector() ? -1 : size_of(download.target(file));
        return here >= 0 && here != file.bytes;
    });
    if (other) {
        std::set<std::string> same;
        for (const HubBuild& file : download.files) {
            if (size_of(download.target(file)) == file.bytes) same.insert(file.file);
        }
        // A record from before names only the first part of a split model.
        const auto known = records(data_home());
        std::set<std::string> ours;
        for (const HubBuild& file : download.files) {
            const fs::path target = download.target(file);
            if (!known.count(place_of(target))) continue;
            ours.insert(target.filename().string());
            for (const fs::path& part : gguf_parts(target)) ours.insert(part.filename().string());
        }
        for (const HubBuild& file : download.files) {
            if (const std::string name = download.target(file).filename().string(); !ours.count(name)) download.own.push_back(name);
        }
        download.kept = std::move(same);
        download.folder = download.target(download.files.front()).parent_path();
    }
    return download;
}

json list_from(const json& saved) {
    const json all = saved_file::object(saved);
    saved_file::list(all.value("unfinished", json()));
    saved_file::object(all.value("downloads", json()));
    saved_file::object(all.value("files", json()));
    return all;
}

std::vector<UnfinishedDownload> unfinished(const fs::path& home) {
    std::vector<UnfinishedDownload> found;
    const json saved = read_list(home);
    if (!saved.contains("unfinished")) return found;
    for (const json& item : saved["unfinished"]) {
        if (auto download = download_from(item)) found.push_back(std::move(*download));
    }
    return found;
}

std::optional<UnfinishedDownload> find(const std::string& text, const fs::path& home) {
    const std::string wanted = trim(text);
    for (const UnfinishedDownload& download : unfinished(home)) {
        if (wanted.empty() || contains_ci(download.name, wanted) || contains_ci(download.key(), wanted)) return download;
    }
    return std::nullopt;
}

namespace {
/// Changes the list under its lock: `change` gets the "unfinished" array and edits it in place.
void edit_list(const fs::path& home, const std::function<void(json&)>& change) {
    const ListLock lock(home);
    json saved = saved_file::read_or_put_aside(home / "model-downloads.json", list_from);
    if (!saved.contains("unfinished")) saved["unfinished"] = json::array();
    if (!saved.contains("version")) saved["version"] = 1;
    change(saved["unfinished"]);
    write_file_atomic(home / "model-downloads.json", saved.dump(1));
}
std::string key_of_item(const json& item) {
    if (!item.is_object() || !item.contains("files") || !item["files"].is_array() || item["files"].empty() || !item["files"][0].is_object()) return "";
    return item.value("repository", "") + "/" + item["files"][0].value("file", "");
}
}  // namespace

void remember(const UnfinishedDownload& download, const fs::path& home) {
    edit_list(home, [&](json& list) {
        for (json& item : list) {
            if (key_of_item(item) == download.key()) {
                item = download_json(download);
                return;
            }
        }
        list.push_back(download_json(download));
    });
}

void forget(const std::string& key, const fs::path& home) {
    edit_list(home, [&](json& list) {
        json kept = json::array();
        for (const json& item : list) {
            if (key_of_item(item) != key) kept.push_back(item);
        }
        list = kept;
    });
}

bool request_stop(const std::string& key, const std::string& how, const fs::path& home) {
    std::optional<UnfinishedDownload> found;
    for (const UnfinishedDownload& download : unfinished(home)) {
        if (download.key() == key) found = download;
    }
    if (!found) return false;
    if (!found->running()) {
        if (how == "cancel") discard(*found, home);
        return true;
    }
    edit_list(home, [&](json& list) {
        for (json& item : list) {
            if (key_of_item(item) == key) item["stop"] = how;
        }
    });
    return true;
}

namespace {
/// What the model card declares stays with the download, so the model can show it before it is ever started.
void keep_card(const UnfinishedDownload& download, const fs::path& home) {
    for (const HubBuild& build : download.files) {
        try {
            abilities::save_download(home, download.target(build), download.repository);
        } catch (const std::exception&) {
        }
    }
}

/// Deletes what is here of a download that isn't finished, and forgets it.
void drop(const UnfinishedDownload& download, const fs::path& home) {
    std::error_code failure;
    for (const HubBuild& build : download.files) {
        remove_partial(download.partial(build));
        if (download.update()) fs::remove(ready_of(download, build), failure);
    }
    forget(download.key(), home);
}

/// Puts the files of a newer version that is whole in the places of the old ones. Doing it again after it was stopped
/// anywhere on the way ends the same.
void place(UnfinishedDownload& download, const fs::path& home) {
    std::error_code failure;
    for (const HubBuild& build : download.files) {
        if (download.kept.count(build.file) || size_of(ready_of(download, build)) == build.bytes || size_of(download.target(build)) == build.bytes) continue;
        download.placing = false;
        throw Error("A file of the newer version is missing. Retry to fetch it again.");
    }
    std::vector<std::pair<fs::path, HubBuild>> here;
    for (const HubBuild& build : download.files) {
        const fs::path target = download.target(build), ready = ready_of(download, build);
        if (size_of(ready) >= 0) {
            const bool theirs = std::count(download.own.begin(), download.own.end(), target.filename().string()) > 0;
            if (theirs && fs::exists(fs::symlink_status(target, failure)) && !same_contents(target, ready)) keep_beside(target);
            fs::rename(ready, target, failure);
            if (failure) throw Error(DownloadRetry::disk_words(failure.value()));
        }
        here.emplace_back(target, build);
    }
    std::vector<fs::path> gone;
    for (const std::string& name : download.former) {
        const fs::path file = download.folder / name;
        if (std::any_of(here.begin(), here.end(), [&](const auto& one) { return one.first == file; })) continue;
        fs::remove(file, failure);
        gone.push_back(file);
    }
    keep_on_disk(download.folder);
    record(download.repository, here, gone, home);
    keep_card(download, home);
    forget(download.key(), home);
}
}  // namespace

size_t settle(const fs::path& home) {
    size_t settled = 0;
    for (UnfinishedDownload download : unfinished(home)) {
        if (!download.placing || download.running()) continue;
        // Two that start at once: one of them does it.
        bool ours = false;
        edit_list(home, [&](json& list) {
            for (json& item : list) {
                if (key_of_item(item) != download.key()) continue;
                const std::optional<UnfinishedDownload> now = download_from(item);
                if (!now || !now->placing || now->running()) continue;
                item["pid"] = static_cast<int>(::getpid());
                ours = true;
            }
        });
        if (!ours) continue;
        try {
            place(download, home);
            settled++;
        } catch (const std::exception& error) {
            download.pid = 0;
            download.problem = error.what();
            remember(download, home);
        }
    }
    return settled;
}

void discard(const UnfinishedDownload& download, const fs::path& home) {
    // Once some of it is in place, only the whole of it is a model.
    if (download.placing) settle(home);
    else drop(download, home);
}

std::string place_of(const fs::path& file) {
    std::error_code failure;
    const fs::path folder = fs::weakly_canonical(file.parent_path(), failure);
    return ((failure ? file.parent_path().lexically_normal() : folder) / file.filename()).string();
}

std::map<std::string, Record> records(const fs::path& home) {
    std::map<std::string, Record> found;
    const json saved = read_list(home);
    if (!saved.is_object()) return found;
    // A download from before its size and hash were kept says only where it came from.
    for (const json& item : saved.value("downloads", json::object())) {
        if (item.is_object() && !item.value("path", "").empty()) found[place_of(item.value("path", ""))] = {item.value("repository", ""), item.value("file", ""), -1, ""};
    }
    const json files = saved.value("files", json::object());
    for (const auto& [path, item] : files.items()) {
        if (item.is_object()) found[path] = {item.value("repository", ""), item.value("file", ""), item.value("bytes", int64_t{-1}), to_lower(item.value("sha256", ""))};
    }
    return found;
}

void record(const HubRepository& repository, const std::vector<std::pair<fs::path, HubBuild>>& files, const std::vector<fs::path>& gone, const fs::path& home) {
    const ListLock lock(home);
    json saved = saved_file::read_or_put_aside(home / "model-downloads.json", list_from);
    if (!saved.contains("files")) saved["files"] = json::object();
    if (!saved.contains("version")) saved["version"] = 1;
    for (const auto& [file, build] : files) {
        saved["files"][place_of(file)] = {{"repository", repository.id}, {"file", build.file}, {"revision", repository.revision}, {"bytes", build.bytes}, {"sha256", to_lower(build.sha256)}};
    }
    for (const fs::path& file : gone) {
        const std::string place = place_of(file), key = abilities::key_of_file(place);
        saved["files"].erase(place);
        if (saved.contains("downloads") && saved["downloads"].contains(key) && saved["downloads"][key].is_object() && place_of(saved["downloads"][key].value("path", "")) == place) saved["downloads"].erase(key);
    }
    write_file_atomic(home / "model-downloads.json", saved.dump(1));
}

std::vector<UnfinishedDownload> in_list_order(std::vector<UnfinishedDownload> waiting) {
    std::stable_partition(waiting.begin(), waiting.end(), [](const UnfinishedDownload& item) { return !item.problem.empty(); });
    return waiting;
}

std::string button_text(const std::string& running, int percent, const std::vector<UnfinishedDownload>& waiting, const std::string& ready) {
    if (!running.empty()) return "Downloading " + running + " · " + std::to_string(percent) + "%" + (waiting.empty() ? "" : " · +" + std::to_string(waiting.size()) + " more");
    const size_t attention = static_cast<size_t>(std::count_if(waiting.begin(), waiting.end(), [](const UnfinishedDownload& item) { return !item.problem.empty(); }));
    if (attention > 0) return "Downloads · " + std::to_string(attention) + (attention == 1 ? " needs attention" : " need attention");
    if (!waiting.empty()) return "Downloads · " + std::to_string(waiting.size()) + " paused";
    if (!ready.empty()) return "Ready · " + ready;
    return "";
}

bool complete(const UnfinishedDownload& download) {
    // What an update replaces may have the same size: only the one that runs it knows when it is whole.
    if (download.files.empty() || download.update()) return false;
    for (const HubBuild& build : download.files) {
        if (size_of(target_of(download.repository.id, build)) != build.bytes) return false;
    }
    return true;
}

size_t prune(const fs::path& home) {
    size_t forgotten = settle(home);
    for (const UnfinishedDownload& download : unfinished(home)) {
        if (download.running() || !complete(download)) continue;
        forget(download.key(), home);
        forgotten++;
    }
    return forgotten;
}

size_t forget_files(const std::vector<fs::path>& files, const fs::path& home) {
    std::set<std::string> gone;
    for (const fs::path& file : files) gone.insert(file.lexically_normal().string());
    size_t forgotten = 0;
    for (const UnfinishedDownload& download : unfinished(home)) {
        bool has = false;
        for (const HubBuild& build : download.files) has = has || gone.count(download.target(build).lexically_normal().string()) > 0;
        for (const std::string& name : download.former) has = has || gone.count((download.folder / name).lexically_normal().string()) > 0;
        if (!has) continue;
        if (download.running()) request_stop(download.key(), "cancel", home);
        else drop(download, home);
        forgotten++;
    }
    // A file that comes here under the same name later is another one.
    const std::map<std::string, Record> known = records(home);
    std::vector<fs::path> recorded;
    std::copy_if(files.begin(), files.end(), std::back_inserter(recorded), [&](const fs::path& file) { return known.count(place_of(file)) > 0; });
    if (!recorded.empty()) record({}, {}, recorded, home);
    return forgotten;
}

std::string file_url(const HubRepository& repository, const std::string& file, const Source& source) {
    std::vector<std::string> parts;
    for (const std::string& part : split(file, '/', false)) parts.push_back(url_part(part));
    return source.base + repository.id + "/resolve/" + repository.revision + "/" + join(parts, "/");
}

namespace {
/// Fetches a file as `target`, from its partial beside it, and gives it the name `whole` once it is checked.
fs::path fetch_to(const fs::path& target, const fs::path& whole, const HubRepository& repository, const HubBuild& build, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel,
                  const Source& source, DownloadResult* result, const Note& note) {
    // The folder the user chose for downloads is one of the saved settings.
    if (const std::string unread = Preferences::problem(); !unread.empty()) throw Error("Downloads aren't available: " + unread);
    std::error_code failure;
    if (!fs::create_directories(target.parent_path(), failure) && failure) throw Error(DownloadRetry::disk_words(failure.value()));
    if (size_of(whole) == build.bytes) return whole;
    const fs::path partial = with(target, ".partial"), meta = meta_of(partial);
    const std::string sha256 = to_lower(build.sha256);
    // The bytes on disk belong to this published file only when their record says the same revision, hash and size.
    // Anything else (another revision, a changed file, no record) starts again from nothing.
    std::string etag;
    if (size_of(partial) >= 0) {
        json saved = nullptr;
        try {
            saved = json::parse(read_file(meta), nullptr, false);
        } catch (const std::exception&) {
        }
        const bool same = saved.is_object() && saved.value("repository", "") == repository.id && saved.value("file", "") == build.file && saved.value("revision", "") == repository.revision && saved.value("sha256", "") == sha256 && saved.value("bytes", int64_t{-1}) == build.bytes;
        if (same) etag = saved.value("etag", "");
        else remove_partial(partial);
    }
    const auto write_meta = [&](const std::string& tag) {
        // The same shape as on macOS: what the bytes are, and the ETag the first answer gave.
        const json what = {{"repository", repository.id}, {"revision", repository.revision}, {"file", build.file}, {"bytes", build.bytes}, {"sha256", sha256},
                           {"etag", tag}, {"task", repository.pipeline_tag}, {"tags", repository.tags}, {"updated", now_iso()}};
        try {
            write_file_atomic(meta, what.dump(1));
        } catch (const Error&) {
            const auto space = fs::space(meta.parent_path(), failure);
            throw Error(DownloadRetry::disk_words(!failure && space.available < 65536 ? ENOSPC : EIO));
        }
    };
    write_meta(etag);
    const std::string url = file_url(repository, build.file, source);
    DownloadResult outcome;
    try {
        outcome = http_download_resume(url, partial, build.bytes, source.hosts, etag, [&](const std::string& tag) { write_meta(tag); }, progress, cancel, {note, source.second});
    } catch (const DownloadRefused&) {
        throw Error(DownloadRetry::refused(repository.id));
    }
    if (result) *result = outcome;
    if (outcome.sha256 != sha256) {
        remove_partial(partial);
        throw Error("The download of " + build.file + " didn't match the published file, so it was discarded.");
    }
    fs::rename(partial, whole, failure);
    if (failure) throw Error(DownloadRetry::disk_words(failure.value()));
    fs::remove(meta, failure);
    return whole;
}
}  // namespace

fs::path fetch_file(const HubRepository& repository, const HubBuild& build, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel,
                    const Source& source, DownloadResult* result, const Note& note) {
    const fs::path target = target_of(repository.id, build);
    return fetch_to(target, target, repository, build, progress, cancel, source, result, note);
}

fs::path run(UnfinishedDownload download, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel, const fs::path& home, const Source& source, const Note& note) {
    if (download.files.empty()) throw Error("Nothing to download.");
    for (const UnfinishedDownload& other : unfinished(home)) {
        if (other.key() == download.key() && other.running() && other.pid != static_cast<int>(::getpid())) throw Error(download.name + " is downloading in another Mason window.");
    }
    download.pid = static_cast<int>(::getpid());
    download.stop.clear();
    download.problem.clear();
    remember(download, home);
    // A pause or cancel asked from elsewhere (the app's strip, `/models pause`) is read from the list twice a second.
    const CancelToken inner = make_cancel();
    if (is_cancelled(cancel)) inner->store(true);
    std::mutex lock;
    std::condition_variable wake;
    bool finished = false;
    std::string asked;
    std::thread watcher([&] {
        std::unique_lock<std::mutex> hold(lock);
        while (!finished) {
            wake.wait_for(hold, std::chrono::milliseconds(400));
            if (finished) break;
            if (is_cancelled(cancel)) {
                inner->store(true);
                continue;
            }
            hold.unlock();
            std::string stop;
            bool listed = false;
            for (const UnfinishedDownload& item : unfinished(home)) {
                if (item.key() == download.key()) {
                    listed = true;
                    stop = item.stop;
                }
            }
            hold.lock();
            // Taken off the list by another window: that is a cancel.
            if (!listed) stop = "cancel";
            if (!stop.empty()) {
                asked = stop;
                inner->store(true);
            }
        }
    });
    const auto stop_watching = [&] {
        {
            std::lock_guard<std::mutex> hold(lock);
            finished = true;
        }
        wake.notify_all();
        if (watcher.joinable()) watcher.join();
    };
    // `problem` is empty for a pause asked for, and says why for one that stopped by itself.
    const auto stopped = [&](const std::string& problem) {
        download.pid = 0;
        download.stop.clear();
        download.problem = problem;
        try {
            remember(download, home);
        } catch (const std::exception&) {
            // Why it stopped matters more than that the list couldn't be written.
        }
    };
    const auto paused = [&](const std::string& why, const std::string& problem) {
        stopped(problem);
        return DownloadPaused(why);
    };
    int64_t total = download.total(), before = 0;
    const auto say = [&](const char* text) {
        if (note) note(text);
    };
    const auto fetch = [&](const HubBuild& build) {
        const fs::path target = download.target(build), whole = download.update() ? ready_of(download, build) : target;
        const bool here = size_of(whole) == build.bytes;
        if (download.update() && size_of(whole) >= 0) {
            // It was here before this start, so it is checked once more.
            say("Checking what is here already.");
            if (!matches(whole, build, inner)) {
                std::error_code failure;
                fs::remove(whole, failure);
            }
            say("");
        }
        fetch_to(target, whole, download.repository, build, [&](int64_t done, int64_t) { if (progress) progress(before + done, total); }, inner, source, nullptr, note);
        if (download.update()) keep_on_disk(whole);
        // Only of what was checked on its way here Mason knows what it is.
        else if (!here) {
            try {
                record(download.repository, {{target, build}}, {}, home);
            } catch (const std::exception&) {
                // Without it only another size says later that there is a newer version.
            }
        }
        before += build.bytes;
    };
    try {
        if (!download.placing) {
            for (const HubBuild& build : download.files) {
                if (!download.kept.count(build.file)) fetch(build);
            }
            // The files that didn't change become part of the newer version, so they have to be what was published too.
            for (const HubBuild& build : download.files) {
                if (!download.kept.count(build.file)) continue;
                say("Checking the files that didn’t change.");
                const bool good = matches(download.target(build), build, inner);
                say("");
                if (good) continue;
                download.kept.erase(build.file);
                total = download.total();
                edit_list(home, [&](json& list) {
                    for (json& item : list) {
                        if (key_of_item(item) == download.key()) item["kept"] = download.kept;
                    }
                });
                fetch(build);
            }
            check_cancel(inner);
        }
    } catch (const Cancelled&) {
        stop_watching();
        if (asked == "cancel") {
            discard(download, home);
            throw Cancelled();
        }
        throw paused("Paused " + download.name + " at " + byte_text(download.done()) + " of " + byte_text(total) + ".", "");
    } catch (const DownloadInterrupted& error) {
        stop_watching();
        throw paused(error.what(), error.what());
    } catch (const std::exception& error) {
        // A file that did not match what was published, a full disk, a refused request: kept in the list as needing
        // attention, so Retry can try again and Cancel clears it.
        stop_watching();
        stopped(error.what());
        throw;
    } catch (...) {
        stop_watching();
        forget(download.key(), home);
        throw;
    }
    stop_watching();
    if (download.update()) {
        // From here on it can't be stopped any more, unless that was asked for just now. It is noted before the first file
        // moves, so a start after this one knows what to finish.
        if (!download.placing) {
            asked = "cancel";
            try {
                edit_list(home, [&](json& list) {
                    for (json& item : list) {
                        if (key_of_item(item) != download.key()) continue;
                        asked = item.value("stop", "");
                        if (asked.empty()) item["placing"] = true;
                    }
                });
            } catch (const std::exception& error) {
                stopped(error.what());
                throw;
            }
            if (asked == "cancel") {
                discard(download, home);
                throw Cancelled();
            }
            if (!asked.empty()) throw paused("Paused " + download.name + " at " + byte_text(download.done()) + " of " + byte_text(total) + ".", "");
            download.placing = true;
            keep_on_disk(home / "model-downloads.json");
            keep_on_disk(home);
        }
        try {
            place(download, home);
        } catch (const std::exception& error) {
            stopped(error.what());
            throw;
        }
        return download.target(download.files.front());
    }
    forget(download.key(), home);
    keep_card(download, home);
    return download.target(download.files.front());
}

}  // namespace downloads

}  // namespace mason
