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

}  // namespace

std::string UnfinishedDownload::key() const { return repository.id + "/" + (files.empty() ? std::string() : files.front().file); }

int64_t UnfinishedDownload::total() const {
    int64_t all = 0;
    for (const HubBuild& build : files) all += build.bytes;
    return all;
}

int64_t UnfinishedDownload::done() const {
    int64_t all = 0;
    for (const HubBuild& build : files) {
        if (size_of(downloads::target_of(repository.id, build)) == build.bytes) all += build.bytes;
        else all += std::max<int64_t>(0, std::min(build.bytes, size_of(downloads::partial_of(repository.id, build))));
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

fs::path partial_of(const std::string& repository, const HubBuild& build) {
    fs::path partial = target_of(repository, build);
    partial += ".partial";
    return partial;
}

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
    return download;
}

json list_from(const json& saved) {
    const json all = saved_file::object(saved);
    saved_file::list(all.value("unfinished", json()));
    saved_file::object(all.value("downloads", json()));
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

void discard(const UnfinishedDownload& download, const fs::path& home) {
    for (const HubBuild& build : download.files) remove_partial(partial_of(download.repository.id, build));
    forget(download.key(), home);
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
    if (download.files.empty()) return false;
    for (const HubBuild& build : download.files) {
        if (size_of(target_of(download.repository.id, build)) != build.bytes) return false;
    }
    return true;
}

size_t prune(const fs::path& home) {
    size_t forgotten = 0;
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
        for (const HubBuild& build : download.files) has = has || gone.count(target_of(download.repository.id, build).lexically_normal().string()) > 0;
        if (!has) continue;
        if (download.running()) request_stop(download.key(), "cancel", home);
        else discard(download, home);
        forgotten++;
    }
    return forgotten;
}

std::string file_url(const HubRepository& repository, const std::string& file, const Source& source) {
    std::vector<std::string> parts;
    for (const std::string& part : split(file, '/', false)) parts.push_back(url_part(part));
    return source.base + repository.id + "/resolve/" + repository.revision + "/" + join(parts, "/");
}

fs::path fetch_file(const HubRepository& repository, const HubBuild& build, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel,
                    const Source& source, DownloadResult* result, const Note& note) {
    // The folder the user chose for downloads is one of the saved settings.
    if (const std::string unread = Preferences::problem(); !unread.empty()) throw Error("Downloads aren't available: " + unread);
    const fs::path target = target_of(repository.id, build);
    std::error_code failure;
    if (!fs::create_directories(target.parent_path(), failure) && failure) throw Error(DownloadRetry::disk_words(failure.value()));
    if (size_of(target) == build.bytes) return target;
    const fs::path partial = partial_of(repository.id, build), meta = meta_of(partial);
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
    fs::rename(partial, target, failure);
    if (failure) throw Error(DownloadRetry::disk_words(failure.value()));
    fs::remove(meta, failure);
    return target;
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
    const int64_t total = download.total();
    std::vector<fs::path> saved;
    try {
        int64_t before = 0;
        for (const HubBuild& build : download.files) {
            saved.push_back(fetch_file(download.repository, build, [&](int64_t done, int64_t) { if (progress) progress(before + done, total); }, inner, source, nullptr, note));
            before += build.bytes;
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
    forget(download.key(), home);
    // What the model card declares stays with the download, so the model can show it before it is ever started.
    for (const fs::path& file : saved) {
        try {
            abilities::save_download(home, file, download.repository);
        } catch (const std::exception&) {
        }
    }
    return saved.front();
}

}  // namespace downloads

}  // namespace mason
