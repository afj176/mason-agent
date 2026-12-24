#include "trust.hpp"

#include "background.hpp"
#include "saved_file.hpp"
#include "schedules.hpp"

#include <fcntl.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <unistd.h>

#include <algorithm>
#include <cerrno>
#include <cstring>
#include <mutex>
#include <set>

namespace mason::trust {

namespace {

std::mutex unsaved_lock;
/// Answers that could not be saved, with the data folder they are for. They count until Mason closes.
std::vector<std::pair<std::string, std::string>>& unsaved() {
    static std::vector<std::pair<std::string, std::string>> all;
    return all;
}

std::string written(const std::string& folder) {
    std::error_code failure;
    const fs::path whole = fs::absolute(folder, failure);
    std::string path = (failure ? fs::path(folder) : whole).lexically_normal().string();
    while (path.size() > 1 && path.back() == '/') path.pop_back();
    return path;
}

/// The saved folders: none when nothing was saved yet, nothing at all when the file is there and can't be read.
std::optional<std::vector<std::string>> load(const fs::path& home) {
    try {
        std::vector<std::string> folders;
        const json saved = saved_file::read(home / kFile);
        if (saved.is_null()) return folders;
        for (const json& folder : saved.at("folders")) {
            if (folder.is_string() && !trim(folder.get<std::string>()).empty()) folders.push_back(folder.get<std::string>());
        }
        return folders;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

void save(const std::vector<std::string>& folders, const fs::path& home) {
    write_file_atomic(home / kFile, json{{"version", 1}, {"folders", folders}}.dump(2) + "\n");
}

/// Runs `body` while no other Mason program changes the list. A disk without file locks goes without.
void locked(const fs::path& home, const std::function<void()>& body) {
    std::error_code failure;
    fs::create_directories(home, failure);
    struct File {
        int descriptor;
        ~File() { if (descriptor >= 0) ::close(descriptor); }
    } lock{::open((home / (std::string(kFile) + ".lock")).c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0644)};
    if (lock.descriptor < 0) throw Error(std::string(std::strerror(errno)) + ".");
    while (::flock(lock.descriptor, LOCK_EX) != 0 && errno == EINTR) {}
    body();
}

/// The top folder of a drive: the folder it is in belongs to another one.
bool is_drive(const std::string& path) {
    struct stat folder {}, parent {};
    return path == "/" || (::stat(path.c_str(), &folder) == 0 && ::stat(fs::path(path).parent_path().c_str(), &parent) == 0 && folder.st_dev != parent.st_dev);
}

/// The folders Mason already works in: its sessions' projects and its schedules'. The home folder and a drive's top
/// folder are left out, because trusting those covers everything inside.
std::vector<std::string> known(const fs::path& home, const std::string& user) {
    std::set<std::string> found;
    const std::string own = real(home.string()), yours = real(user);
    const auto add = [&](const std::string& folder) {
        if (!starts_with(folder, "/") || !is_valid_utf8(folder)) return;
        const std::string place = real(folder);
        if (!within(place, yours) && !within(own, place) && !is_drive(place)) found.insert(place);
    };
    const auto project = [](const json& session) { return session.value("project", "").empty() ? session.value("workspace", "") : session.value("project", ""); };
    const auto read = [](const fs::path& file) {
        try {
            return json::parse(read_file(file), nullptr, false);
        } catch (const std::exception&) {
            return json();
        }
    };
    // The index names each session's project; a session it doesn't list yet is read from its own file.
    const json index = read(home / "session-index.json");
    const json listed = index.is_object() ? index.value("sessions", json::object()) : json::object();
    std::error_code failure;
    for (fs::directory_iterator item(home / "sessions", failure), end; !failure && item != end; item.increment(failure)) {
        if (item->path().extension() != ".json") continue;
        const auto entry = listed.find(item->path().stem().string());
        try {
            const json session = entry != listed.end() ? entry->at("light") : read(item->path());
            if (session.is_object()) add(project(session));
        } catch (const std::exception&) {
            // One session that can't be read says nothing about the others.
        }
    }
    for (const Schedule& schedule : schedules::load(home)) add(schedule.workspace);
    return {found.begin(), found.end()};
}

}  // namespace

std::string real(const std::string& folder) {
    std::error_code failure;
    const fs::path place = fs::weakly_canonical(written(folder), failure);
    return failure ? written(folder) : written(place.string());
}

bool within(const std::string& folder, const std::string& path) { return path == folder || starts_with(path, ends_with(folder, "/") ? folder : folder + "/"); }

bool trusted(const std::string& folder, const fs::path& home) {
    const std::string place = real(project_of(folder, home));
    {
        std::lock_guard<std::mutex> guard(unsaved_lock);
        for (const auto& [data, answered] : unsaved()) {
            if (data == real(home.string()) && within(answered, place)) return true;
        }
    }
    const std::optional<std::vector<std::string>> folders = load(home);
    return folders && std::any_of(folders->begin(), folders->end(), [&](const std::string& each) { return within(each, place); });
}

std::string accept(const std::string& folder, const fs::path& home) {
    const std::string place = real(project_of(folder, home));
    std::string note;
    try {
        if (!is_valid_utf8(place)) throw Error("Its name isn't UTF-8 text.");
        locked(home, [&] {
            std::optional<std::vector<std::string>> folders = load(home);
            if (!folders) {
                // A list that can't be read may name folders trusted before: it is put aside, never written over (§26).
                std::error_code failure;
                fs::path kept = home / "trusted-folders.damaged.json";
                for (int number = 2; fs::exists(kept, failure); number++) kept = home / ("trusted-folders.damaged-" + std::to_string(number) + ".json");
                fs::rename(home / kFile, kept, failure);
                if (failure) throw Error(failure.message() + ".");
                note = "Mason couldn't read its list of trusted folders and started a new one. The old list is kept as " + kept.string() + ".";
                folders.emplace();
            }
            if (std::any_of(folders->begin(), folders->end(), [&](const std::string& each) { return within(each, place); })) return;
            folders->push_back(place);
            save(*folders, home);
        });
    } catch (const std::exception& error) {
        std::lock_guard<std::mutex> guard(unsaved_lock);
        unsaved().emplace_back(real(home.string()), place);
        return std::string("Mason couldn't save that you trust this folder, so it asks again next time. ") + error.what();
    }
    return note;
}

void accept_copy(const std::string& project, const std::string& copy, const fs::path& home) {
    if (trusted(project, home)) accept(copy, home);
}

void forget(const std::string& folder, const fs::path& home) {
    const std::string place = real(folder), given = written(folder);
    const auto same = [&](const std::string& each) { return each == place || each == given; };
    {
        std::lock_guard<std::mutex> guard(unsaved_lock);
        std::erase_if(unsaved(), [&](const auto& each) { return each.first == real(home.string()) && same(each.second); });
    }
    const auto listed = [&](const std::optional<std::vector<std::string>>& folders) { return folders && std::any_of(folders->begin(), folders->end(), same); };
    if (!listed(load(home))) return;
    try {
        locked(home, [&] {
            std::optional<std::vector<std::string>> folders = load(home);
            if (!listed(folders)) return;
            std::erase_if(*folders, same);
            save(*folders, home);
        });
    } catch (const std::exception&) {
        // The folder stays trusted, as it was.
    }
}

std::string project_of(const std::string& folder, const fs::path& home) {
    const std::string place = real(folder);
    if (!within(real(home.string()), place)) return folder;
    // Mason's own record says where the copy came from; what is inside the copy could have been changed by a run.
    for (const auto& [run, state] : background::all(nullptr, home)) {
        if (run.isolated() && within(real(run.run_in), place)) return run.workspace;
    }
    return folder;
}

void first_start(const fs::path& home, const std::string& user) {
    std::error_code failure;
    if (fs::exists(home / kFile, failure)) return;
    try {
        locked(home, [&] {
            // The app and mason can start at the same time: the first one to get here writes the list.
            if (!fs::exists(home / kFile, failure)) save(known(home, user), home);
        });
    } catch (const std::exception&) {
        // Mason asks about each folder, and tries again at its next start.
    }
}

}  // namespace mason::trust
