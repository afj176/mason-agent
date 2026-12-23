#include "session_lock.hpp"

#include <algorithm>
#include <cerrno>
#include <chrono>
#include <map>
#include <mutex>
#include <set>
#include <thread>

#include <fcntl.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <unistd.h>

namespace mason::session_lock {
namespace {

/// This program's locks. An flock belongs to the open file, so every store in the program shares one per session.
struct Mine {
    std::mutex lock;
    std::map<fs::path, int> files;
};
Mine& mine() {
    static Mine one;
    return one;
}

bool same_file(int fd, const struct stat& other) {
    struct stat one {};
    return ::fstat(fd, &one) == 0 && one.st_dev == other.st_dev && one.st_ino == other.st_ino;
}
/// Whether the open file is one of this program's locks, reached by another path to the same folder.
bool ours(const Mine& all, int fd) {
    struct stat found {};
    return ::fstat(fd, &found) == 0 && std::any_of(all.files.begin(), all.files.end(), [&](const auto& item) { return same_file(item.second, found); });
}

bool lock(int fd, int how) {
    int result = 0;
    do result = ::flock(fd, how | LOCK_NB);
    while (result != 0 && errno == EINTR);
    return result == 0;
}

}  // namespace

std::string skipped(const std::vector<std::string>& titles) {
    if (titles.empty()) return "";
    if (titles.size() == 1) return "“" + titles.front() + "” is open in another mason. This is the newest session that is free.";
    return std::to_string(titles.size()) + " newer sessions are open in another mason. This is the newest one that is free.";
}

bool leaves_alone(const std::string& typed) {
    const std::vector<std::string> words = split(to_lower(typed), ' ', false);
    const std::string name = words.empty() ? "" : words[0], first = words.size() > 1 ? words[1] : "", second = words.size() > 2 ? words[2] : "";
    using Words = std::set<std::string>;
    static const Words always = {
        "/exit", "/quit", "/help", "/?", "/status", "/diff", "/files", "/file", "/new", "/resume", "/sessions", "/import", "/theme", "/steps", "/timelimit", "/rules",
        "/generation", "/policy", "/sandbox", "/search", "/remote", "/notes", "/note", "/schedule", "/schedules", "/task", "/tasks", "/bundle", "/bundles", "/languages",
        "/language", "/mcp", "/model", "/models", "/discover", "/roles", "/role", "/update", "/updates", "/computer", "/window", "/windows",
    };
    if (always.count(name)) return true;
    // A background run and an experiment have a folder of their own, and a fork its own session.
    if (name == "/bg" || name == "/experiment" || name == "/experiments") return first != "apply";
    if (name == "/fork") return second != "files";
    if (name == "/skills" || name == "/commands") return first != "new";
    if (name == "/tools") return first != "add" || second != "skill";
    if (name == "/deliver") return Words{"", "help", "review"}.count(first) || (first == "feedback" && second != "send");
    // Without a word after them they show how things are; so do these words.
    static const std::map<std::string, Words> shows = {
        {"/access", {}}, {"/permission", {}}, {"/permissions", {}}, {"/thinking", {}}, {"/reasoning", {}}, {"/agent", {}}, {"/agents", {}},
        {"/changes", {"help"}}, {"/network", {"help", "computer"}}, {"/comment", {"help"}}, {"/comments", {"help"}}, {"/milestone", {"help"}}, {"/milestones", {"help"}},
        {"/design", {"list", "help", "history", "compare", "export"}},
    };
    const auto found = shows.find(name);
    return found != shows.end() && (first.empty() || found->second.count(first));
}

bool take(const fs::path& file) {
    Mine& all = mine();
    std::lock_guard<std::mutex> guard(all.lock);
    if (all.files.count(file)) return true;
    // Another program that only looks whether a session is in use has the lock for a moment, so a no is asked again.
    for (int tries = 0; tries < 5;) {
        const int fd = ::open(file.c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0600);
        if (fd < 0) return true;
        if (!lock(fd, LOCK_EX)) {
            // Files that can't be locked at all keep nobody out.
            const bool taken = errno == EWOULDBLOCK && !ours(all, fd);
            ::close(fd);
            if (!taken) return true;
            tries++;
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
            continue;
        }
        // The program that had it may have taken the file away as it left; a lock on that one would hold nobody off.
        struct stat there {};
        if (::stat(file.c_str(), &there) == 0 && same_file(fd, there)) {
            all.files[file] = fd;
            return true;
        }
        ::close(fd);
    }
    return false;
}

bool held(const fs::path& file) {
    std::lock_guard<std::mutex> guard(mine().lock);
    return mine().files.count(file) > 0;
}

void release(const fs::path& file) {
    Mine& all = mine();
    std::lock_guard<std::mutex> guard(all.lock);
    const auto found = all.files.find(file);
    if (found == all.files.end()) return;
    ::unlink(file.c_str());
    // Unlocked by name: a program this one started may still have the same open file.
    ::flock(found->second, LOCK_UN);
    ::close(found->second);
    all.files.erase(found);
}

std::vector<fs::path> held_in(const fs::path& folder) {
    std::lock_guard<std::mutex> guard(mine().lock);
    std::vector<fs::path> files;
    for (const auto& [file, fd] : mine().files) {
        if (file.parent_path() == folder) files.push_back(file);
    }
    return files;
}

bool elsewhere(const fs::path& file) {
    Mine& all = mine();
    std::lock_guard<std::mutex> guard(all.lock);
    if (all.files.count(file)) return false;
    const int fd = ::open(file.c_str(), O_RDWR | O_CLOEXEC);
    if (fd < 0) return false;
    const bool taken = !lock(fd, LOCK_SH) && errno == EWOULDBLOCK && !ours(all, fd);
    if (!taken) ::flock(fd, LOCK_UN);
    ::close(fd);
    return taken;
}

}  // namespace mason::session_lock
