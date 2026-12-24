#include "stand_ins.hpp"

#include "planning.hpp"

#include <algorithm>
#include <cerrno>
#include <chrono>
#include <thread>

#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

namespace mason::sandbox {

namespace {

/// Locks or unlocks one byte of the list, without waiting. The lock belongs to the open file, so the commands of one Mason
/// keep out of each other's way as those of two do.
bool lock(int file, short how, off_t at) {
    struct flock place {};
    place.l_type = how;
    place.l_whence = SEEK_SET;
    place.l_start = at;
    place.l_len = 1;
    int result = 0;
    do result = ::fcntl(file, F_OFD_SETLK, &place);
    while (result != 0 && errno == EINTR);
    return result == 0;
}

/// The byte that stands for a path. The first one is for the list itself.
off_t place_of(const std::string& path) { return static_cast<off_t>(1 + std::stoull(sha256_hex(path).substr(0, 15), nullptr, 16)); }

/// The list of what Mason made, by path, while nobody else changes it. A file that can't be locked at all is no list.
class List {
public:
    explicit List(int file) : file_(file) {
        if (file < 0) return;
        for (int tries = 0; tries < 600 && !(held_ = lock(file, F_WRLCK, 0)) && (errno == EAGAIN || errno == EACCES); tries++) std::this_thread::sleep_for(std::chrono::milliseconds(5));
        if (!held_) return;
        std::string text;
        char buffer[4096];
        for (ssize_t count = 0; (count = ::pread(file, buffer, sizeof buffer, static_cast<off_t>(text.size()))) > 0;) text.append(buffer, static_cast<size_t>(count));
        paths_ = split(text, '\0', false);
    }
    ~List() {
        save();
        if (held_) lock(file_, F_UNLCK, 0);
    }
    List(const List&) = delete;
    List& operator=(const List&) = delete;

    bool has(const std::string& path) const { return std::find(paths_.begin(), paths_.end(), path) != paths_.end(); }
    void add(const std::string& path) {
        paths_.push_back(path);
        changed_ = true;
    }
    void remove(const std::string& path) { changed_ = std::erase(paths_, path) > 0 || changed_; }
    void save() {
        if (!held_ || !changed_) return;
        std::string text;
        for (const std::string& path : paths_) text += path + '\0';
        if (::pwrite(file_, text.data(), text.size(), 0) == static_cast<ssize_t>(text.size()) && ::ftruncate(file_, static_cast<off_t>(text.size())) == 0) changed_ = false;
    }

private:
    int file_;
    bool held_ = false, changed_ = false;
    std::vector<std::string> paths_;
};

bool there(const std::string& path) {
    struct stat info {};
    return ::lstat(path.c_str(), &info) == 0;
}

bool make(const StandIn& each) {
    if (each.folder) return ::mkdir(each.path.c_str(), 0755) == 0;
    const int file = ::open(each.path.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0644);
    if (file < 0) return false;
    const bool written = ::write(file, each.content.data(), each.content.size()) == static_cast<ssize_t>(each.content.size());
    ::close(file);
    // Git would stop at an empty commondir.
    if (!written) ::unlink(each.path.c_str());
    return written;
}

/// Only as it was made: what somebody put there meanwhile, from outside the sandbox, stays.
void take_away(const StandIn& each) {
    if (each.folder) {
        ::rmdir(each.path.c_str());
        return;
    }
    struct stat info {};
    if (::lstat(each.path.c_str(), &info) != 0 || !S_ISREG(info.st_mode) || info.st_size != static_cast<off_t>(each.content.size())) return;
    try {
        if (each.content.empty() || read_file(each.path) == each.content) ::unlink(each.path.c_str());
    } catch (const std::exception&) {
    }
}

}  // namespace

StandIns::StandIns(const std::vector<StandIn>& wanted) {
    std::error_code failure;
    const fs::path home = data_home();
    fs::create_directories(home, failure);
    file_ = ::open((home / "stand-ins").c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    List list(file_);
    std::vector<StandIn> missing;
    for (const StandIn& each : wanted) {
        const auto same = [&](const StandIn& other) { return other.path == each.path; };
        if (std::any_of(used_.begin(), used_.end(), same) || std::any_of(missing.begin(), missing.end(), same)) continue;
        if (!there(each.path)) missing.push_back(each);
        else if (list.has(each.path)) used_.push_back(each);
    }
    // Listed first, so that one of a Mason that is killed right now is known.
    for (const StandIn& each : missing) {
        if (!list.has(each.path)) list.add(each.path);
    }
    list.save();
    for (const StandIn& each : missing) {
        if (make(each)) used_.push_back(each);
        else list.remove(each.path);
    }
    for (const StandIn& each : used_) lock(file_, F_RDLCK, place_of(each.path));
}

StandIns::~StandIns() {
    {
        List list(file_);
        // The last one first: a folder is empty again only when the others in it are gone.
        for (auto each = used_.rbegin(); each != used_.rend(); ++each) {
            const off_t place = place_of(each->path);
            const bool others = file_ >= 0 && !lock(file_, F_WRLCK, place) && (errno == EAGAIN || errno == EACCES);
            if (!others) {
                take_away(*each);
                list.remove(each->path);
            }
            // By name: a program that is being started may have the same open file for a moment.
            if (file_ >= 0) lock(file_, F_UNLCK, place);
        }
    }
    if (file_ >= 0) ::close(file_);
}

std::vector<std::string> StandIns::folders(const std::string& folder) const {
    std::vector<std::string> names;
    for (const StandIn& each : used_) {
        std::error_code failure;
        const fs::path path = each.path;
        if (each.folder && path.parent_path() == folder && fs::is_empty(path, failure)) names.push_back(path.filename().string());
    }
    return names;
}

}  // namespace mason::sandbox
