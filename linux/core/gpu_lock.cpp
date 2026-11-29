#include "gpu_lock.hpp"

#include <atomic>
#include <chrono>
#include <mutex>
#include <thread>

#include <cerrno>
#include <csignal>
#include <fcntl.h>
#include <sys/file.h>
#include <unistd.h>

namespace mason::gpu_lock {

namespace {

struct Config {
    std::mutex lock;
    bool on = false, background = false;
    fs::path home;
    std::function<void(bool)> on_wait;
};
Config& config() {
    static Config value;
    return value;
}

/// How many turns this thread holds; a nested turn does nothing.
thread_local int held = 0;
std::atomic<unsigned> waiter_number{0};

fs::path waiting_folder(const fs::path& home) { return home / "inference" / "foreground"; }

/// A foreground request says it is waiting with a file named after its process, removed once it has the lock.
struct Marker {
    fs::path path;
    Marker(const fs::path& home) {
        std::error_code ignored;
        fs::create_directories(waiting_folder(home), ignored);
        path = waiting_folder(home) / (std::to_string(getpid()) + "-" + std::to_string(waiter_number.fetch_add(1)));
        const int made = ::open(path.c_str(), O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
        if (made >= 0) ::close(made);
    }
    ~Marker() {
        std::error_code ignored;
        fs::remove(path, ignored);
    }
};

}  // namespace

fs::path file(const fs::path& home) { return home / "inference" / "gpu0.lock"; }

void configure(const fs::path& home, bool background) {
    std::lock_guard<std::mutex> guard(config().lock);
    config().on = true;
    config().home = home;
    config().background = background;
}

bool configured() {
    std::lock_guard<std::mutex> guard(config().lock);
    return config().on;
}

void set_waiting(std::function<void(bool)> on_wait) {
    std::lock_guard<std::mutex> guard(config().lock);
    config().on_wait = std::move(on_wait);
}

bool foreground_waiting(const fs::path& home) {
    std::error_code failure;
    for (fs::directory_iterator it(waiting_folder(home), failure), end; !failure && it != end; it.increment(failure)) {
        const std::string name = it->path().filename().string();
        const size_t dash = name.find('-');
        int pid = 0;
        try {
            pid = std::stoi(name.substr(0, dash));
        } catch (const std::exception&) {
            continue;
        }
        // A marker left by a process that has gone does not hold anyone back; it is removed.
        if (pid > 0 && (::kill(pid, 0) == 0 || errno == EPERM)) return true;
        std::error_code ignored;
        fs::remove(it->path(), ignored);
    }
    return false;
}

Turn::Turn(const CancelToken& cancel) {
    fs::path home;
    bool background = false;
    std::function<void(bool)> on_wait;
    {
        std::lock_guard<std::mutex> guard(config().lock);
        if (!config().on) return;
        home = config().home;
        background = config().background;
        on_wait = config().on_wait;
    }
    take(home, background, cancel, on_wait);
}

Turn::Turn(const fs::path& home, bool background, const CancelToken& cancel, const std::function<void(bool)>& on_wait) { take(home, background, cancel, on_wait); }

void Turn::take(const fs::path& home, bool background, const CancelToken& cancel, const std::function<void(bool)>& on_wait) {
    if (held > 0) return;
    std::error_code ignored;
    fs::create_directories(file(home).parent_path(), ignored);
    const int fd = ::open(file(home).c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    // Without a lock file there is nothing to take turns on; the request goes ahead rather than failing.
    if (fd < 0) return;
    std::optional<Marker> marker;
    if (!background) marker.emplace(home);
    auto wait = [&] {
        if (!waited_ && on_wait) on_wait(true);
        waited_ = true;
    };
    try {
        while (true) {
            if (is_cancelled(cancel)) throw Cancelled();
            // A background run lets a waiting foreground request go first.
            if (background && foreground_waiting(home)) {
                wait();
                std::this_thread::sleep_for(std::chrono::milliseconds(60));
                continue;
            }
            if (::flock(fd, LOCK_EX | LOCK_NB) == 0) {
                if (background && foreground_waiting(home)) {
                    ::flock(fd, LOCK_UN);
                    continue;
                }
                break;
            }
            if (errno != EWOULDBLOCK && errno != EINTR) break;  // a file system without locks: go ahead
            wait();
            std::this_thread::sleep_for(std::chrono::milliseconds(background ? 60 : 20));
        }
    } catch (...) {
        ::close(fd);
        if (waited_ && on_wait) on_wait(false);
        throw;
    }
    fd_ = fd;
    counted_ = true;
    held++;
    if (waited_ && on_wait) on_wait(false);
}

Turn::~Turn() {
    if (counted_) held--;
    if (fd_ >= 0) {
        ::flock(fd_, LOCK_UN);
        ::close(fd_);
    }
}

}  // namespace mason::gpu_lock
