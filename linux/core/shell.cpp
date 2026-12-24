#include "shell.hpp"

#include "network.hpp"
#include "programs.hpp"
#include "sandbox.hpp"
#include "sandbox_worktree.hpp"

#include <algorithm>
#include <sched.h>
#include <sys/syscall.h>
#include <cerrno>
#include <chrono>
#include <csignal>
#include <cstring>
#include <map>
#include <mutex>
#include <fcntl.h>
#include <poll.h>
#include <sys/file.h>
#include <sys/prctl.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

namespace mason::shell {

namespace {

bool executable(const std::string& file) { return ::access(file.c_str(), X_OK) == 0; }

std::vector<char*> to_argv(const std::vector<std::string>& arguments) {
    std::vector<char*> argv;
    for (const std::string& argument : arguments) argv.push_back(const_cast<char*>(argument.c_str()));
    argv.push_back(nullptr);
    return argv;
}

/// In the child between fork and exec: default signal handling and an empty mask, whatever the parent thread had.
void reset_signals() {
    sigset_t none;
    sigemptyset(&none);
    sigprocmask(SIG_SETMASK, &none, nullptr);
    for (int number : {SIGINT, SIGTERM, SIGHUP, SIGPIPE, SIGQUIT, SIGCHLD}) ::signal(number, SIG_DFL);
}

double seconds_since(const std::chrono::steady_clock::time_point& start) {
    return std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
}

}  // namespace

std::string path() {
    for (const char* candidate : {"/bin/bash", "/usr/bin/bash", "/bin/sh"}) {
        if (executable(candidate)) return candidate;
    }
    return "/bin/sh";
}

namespace {
/// Some systems install bubblewrap but forbid unprivileged user namespaces; then it cannot create a sandbox.
bool makes_a_sandbox(const std::string& tool) {
    const pid_t child = fork();
    if (child == 0) {
        const int null = open("/dev/null", O_RDWR);
        dup2(null, 0); dup2(null, 1); dup2(null, 2);
        execl(tool.c_str(), "bwrap", "--ro-bind", "/", "/", "--unshare-net", "--die-with-parent", "/bin/true", static_cast<char*>(nullptr));
        _exit(127);
    }
    int status = 0;
    return child > 0 && waitpid(child, &status, 0) > 0 && WIFEXITED(status) && WEXITSTATUS(status) == 0;
}
}  // namespace

std::string sandbox_tool(const std::string& project) {
    // Looked up once for a project, and each one found is tried once.
    static std::mutex lock;
    static std::map<std::string, std::string> found;
    static std::map<std::string, bool> tried;
    std::lock_guard<std::mutex> guard(lock);
    const auto [tool, first] = found.try_emplace(project);
    if (!first) return tool->second;
    const std::string program = programs::find("bwrap", project);
    if (program.empty()) return "";
    const auto [works, untried] = tried.try_emplace(program);
    if (untried) works->second = makes_a_sandbox(program);
    if (works->second) tool->second = program;
    return tool->second;
}

bool sandbox_available() { return !sandbox_tool().empty(); }

std::vector<std::string> sandbox_arguments(const std::string& workspace, const std::string& relay_folder) {
    sandbox::Policy policy = sandbox::policy_for(workspace);
    policy.relay_folder = relay_folder;
    return sandbox::arguments(policy);
}

std::string quote(const std::string& argument) {
    std::string quoted = "'";
    for (char c : argument) {
        if (c == '\'') quoted += "'\\''";
        else quoted += c;
    }
    return quoted + "'";
}

CommandResult run(const std::string& command, const Workspace& workspace, bool sandboxed, double timeout_seconds, const CancelToken& cancel,
                  const std::function<void(const char*, size_t)>& on_output, int input_fd, NetworkRelay* network) {
    struct Closer {
        int fd;
        ~Closer() { if (fd >= 0) ::close(fd); }
    } input{input_fd};
    if (command.empty() || command.size() > 8000 || command.find('\0') != std::string::npos) throw Error("Use a shell command of 1–8,000 characters.");
    std::vector<std::string> arguments;
    sandbox::Policy policy;
    std::unique_ptr<sandbox::Placeholders> placeholders;
    std::unique_ptr<sandbox::WorktreePlaceholder> worktree_settings;
    std::unique_ptr<sandbox::GitPlaceholders> git_placeholders;
    struct NamespaceFiles {
        int user = -1, net = -1;
        ~NamespaceFiles() { if (user >= 0) ::close(user); if (net >= 0) ::close(net); }
    } shared;
    // §2 the home folder's throwaway layer for this run, removed afterwards.
    struct Layer {
        fs::path base;
        ~Layer() {
            if (base.empty()) return;
            std::error_code ignored;
            for (auto it = fs::recursive_directory_iterator(base, fs::directory_options::skip_permission_denied, ignored); it != fs::recursive_directory_iterator(); it.increment(ignored)) {
                if (it->is_directory(ignored)) ::chmod(it->path().c_str(), 0700);
            }
            ::chmod((base / "work" / "work").c_str(), 0700);
            fs::remove_all(base, ignored);
        }
    } layer;
    if (sandboxed) {
        const std::string tool = sandbox_tool(workspace.root());
        if (tool.empty()) throw Error("The sandbox (bubblewrap) is unavailable, so Auto cannot run commands here. No unrestricted fallback was run.");
        policy = sandbox::policy_for(workspace.root(), workspace.project());
        if (policy.executable.empty()) throw Error("The sandbox could not find Mason's own program to start the command with. No unrestricted fallback was run.");
        if (network) {
            policy.relay_folder = network->folder().string();
            policy.relay_socket = network->socket_path().string();
        }
        // §7 Local servers: the command joins the project's long-lived network.
        if (policy.project.local_servers) {
            if (const int door = sandbox::shared_network(workspace.root(), policy.relay_socket); door > 0) {
                shared.user = ::open(("/proc/" + std::to_string(door) + "/ns/user").c_str(), O_RDONLY | O_CLOEXEC);
                shared.net = ::open(("/proc/" + std::to_string(door) + "/ns/net").c_str(), O_RDONLY | O_CLOEXEC);
                policy.shared_network = shared.user >= 0 && shared.net >= 0;
            }
        }
        if (!policy.project.hide_home && sandbox::overlay_supported()) {
            layer.base = fs::temp_directory_path() / ("mason-layer-" + new_id().substr(0, 12));
            std::error_code failure;
            fs::create_directories(layer.base / "upper", failure);
            fs::create_directories(layer.base / "work", failure);
            ::chmod(layer.base.c_str(), 0700);
            if (!failure) {
                policy.overlay_upper = (layer.base / "upper").string();
                policy.overlay_work = (layer.base / "work").string();
            }
        }
        placeholders = std::make_unique<sandbox::Placeholders>(workspace.root());
        worktree_settings = std::make_unique<sandbox::WorktreePlaceholder>(workspace.root());
        git_placeholders = std::make_unique<sandbox::GitPlaceholders>(policy.git);
        arguments = sandbox::arguments(policy);
        arguments.insert(arguments.begin(), tool);
        const std::vector<std::string> inner = sandbox::inner_command(policy, path(), command);
        arguments.insert(arguments.end(), inner.begin(), inner.end());
    } else {
        arguments.insert(arguments.end(), {path(), "-c", command});
    }

    int pipe_ends[2];
    if (pipe2(pipe_ends, O_CLOEXEC) != 0) throw Error("The command could not start: no pipe.");
    std::vector<char*> argv = to_argv(arguments);
    std::optional<NetworkRelay::Command> reaching;
    if (network) reaching.emplace(*network);
    const pid_t child = fork();
    if (child < 0) {
        close(pipe_ends[0]); close(pipe_ends[1]);
        throw Error(std::string("The command could not start: ") + std::strerror(errno));
    }
    if (child == 0) {
        // Its own session and process group: a stop reaches the command and everything it started, and it has no terminal.
        setsid();
        reset_signals();
        prctl(PR_SET_PDEATHSIG, SIGKILL);
        const int standard_input = input.fd >= 0 ? input.fd : open("/dev/null", O_RDONLY);
        dup2(standard_input, 0); dup2(pipe_ends[1], 1); dup2(pipe_ends[1], 2);
        if (chdir(workspace.root().c_str()) != 0) _exit(126);
        if (policy.shared_network && (setns(shared.user, CLONE_NEWUSER) != 0 || setns(shared.net, CLONE_NEWNET) != 0)) {
            static const char said[] = "Mason: the project's shared network could not be joined, so the command was not run.\n";
            if (write(2, said, sizeof said - 1) < 0) {}
            _exit(126);
        }
        // Nothing of Mason's is handed on: no socket, file or pipe besides the three standard ones.
        if (sandboxed) {
#ifdef SYS_close_range
            if (syscall(SYS_close_range, 3U, ~0U, 0U) != 0)
#endif
                for (int fd = 3; fd < 4096; fd++) ::close(fd);
        }
        execv(argv[0], argv.data());
        _exit(127);
    }
    close(pipe_ends[1]);
    if (input.fd >= 0) { ::close(input.fd); input.fd = -1; }
    fcntl(pipe_ends[0], F_SETFL, fcntl(pipe_ends[0], F_GETFL) | O_NONBLOCK);

    CommandResult result;
    OutputKeeper kept;
    const auto started = std::chrono::steady_clock::now();
    // The time a question about a host waits for the user is not the command's (docs/design/review-fixes.md §7).
    const auto waited = [network] { return network ? static_cast<double>(network->waited().count()) / 1000 : 0; };
    const double waited_before = waited();
    bool killed = false, stopped_by_user = false, exited = false;
    int status = 0;
    char buffer[4096];
    auto kill_group = [&] {
        if (!killed) { ::kill(-child, SIGKILL); killed = true; }
    };
    while (true) {
        pollfd waiting{pipe_ends[0], POLLIN, 0};
        poll(&waiting, 1, 100);
        while (true) {
            const ssize_t count = read(pipe_ends[0], buffer, sizeof buffer);
            if (count <= 0) break;
            if (on_output) on_output(buffer, static_cast<size_t>(count));
            kept.add(buffer, static_cast<size_t>(count));
        }
        if (!exited && waitpid(child, &status, WNOHANG) == child) exited = true;
        if (is_cancelled(cancel) && !killed) { stopped_by_user = true; kill_group(); }
        if (!killed && seconds_since(started) - (waited() - waited_before) > timeout_seconds) { result.timed_out = true; kill_group(); }
        if (exited) {
            // The shell is gone. Anything it left running in its session still holds the pipe; end it so the output can close.
            kill_group();
            // Drain what is already buffered, then stop.
            for (int spins = 0; spins < 20; spins++) {
                const ssize_t count = read(pipe_ends[0], buffer, sizeof buffer);
                if (count == 0) break;
                if (count < 0) { if (errno == EAGAIN) { usleep(10'000); continue; } break; }
                if (on_output) on_output(buffer, static_cast<size_t>(count));
                kept.add(buffer, static_cast<size_t>(count));
            }
            break;
        }
    }
    reaching.reset();
    close(pipe_ends[0]);
    if (stopped_by_user) throw Cancelled();
    result.exit_code = WIFEXITED(status) ? WEXITSTATUS(status) : 128 + (WIFSIGNALED(status) ? WTERMSIG(status) : 0);
    result.truncated = kept.clipped();
    result.output = kept.text();
    // Model output must be valid text; replace anything that is not.
    if (!is_valid_utf8(result.output)) {
        for (char& c : result.output) {
            if (static_cast<unsigned char>(c) >= 0x80) c = '?';
        }
    }
    if (result.timed_out) result.output += "\n[Stopped: the command exceeded " + std::to_string(static_cast<int>(timeout_seconds)) + " seconds.]";
    if (sandboxed) {
        // §2 what the sandbox refused: exactly, from the throwaway layer, else from the failure's own words.
        if (!policy.overlay_upper.empty()) {
            result.refused = sandbox::overlay_writes(policy.overlay_upper, policy.home);
            if (!result.refused.empty()) {
                const std::vector<std::string> shown(result.refused.begin(), result.refused.begin() + static_cast<std::ptrdiff_t>(std::min<size_t>(8, result.refused.size())));
                result.output += "\n[Sandbox: writes outside the writable folders were thrown away: " + join(shown, ", ") + (result.refused.size() > 8 ? " and more" : "") + "]";
            }
        }
        if (result.refused.empty() && result.exit_code != 0) result.refused = sandbox::refused_paths(result.output, policy);
    }
    return result;
}

void OutputKeeper::add(const char* data, size_t count) {
    total_ += count;
    const size_t room = kOutputPart - std::min(kOutputPart, head_.size());
    const size_t to_head = std::min(room, count);
    head_.append(data, to_head);
    if (to_head == count) return;
    tail_.append(data + to_head, count - to_head);
    // Trim in large steps, so a long stream is not copied for every small read.
    if (tail_.size() > 4 * kOutputPart) tail_.erase(0, tail_.size() - kOutputPart);
}

std::string OutputKeeper::text() const {
    std::string tail = tail_.size() > kOutputPart ? tail_.substr(tail_.size() - kOutputPart) : tail_;
    if (!clipped()) return head_ + tail;
    // Start the tail at a line break when there is one near its start, so it does not begin mid-character or mid-line.
    if (const size_t line = tail.find('\n'); line != std::string::npos && line < 4096) tail.erase(0, line + 1);
    std::string head = head_;
    // Neither part may start or end inside a character, and anything that is still not text becomes "?" there, so
    // the line between them stays readable.
    while (!head.empty() && (static_cast<unsigned char>(head.back()) & 0xC0) == 0x80) head.pop_back();
    if (!head.empty() && static_cast<unsigned char>(head.back()) >= 0xC0) head.pop_back();
    while (!tail.empty() && (static_cast<unsigned char>(tail.front()) & 0xC0) == 0x80) tail.erase(0, 1);
    for (std::string* part : {&head, &tail}) {
        if (is_valid_utf8(*part)) continue;
        for (char& c : *part) {
            if (static_cast<unsigned char>(c) >= 0x80) c = '?';
        }
    }
    const size_t omitted = total_ - head.size() - tail.size();
    const size_t kib = std::max<size_t>(1, (omitted + 512) / 1024);
    return head + (head.empty() || head.back() == '\n' ? "" : "\n") + "[\u2026 " + std::to_string(kib) + " KiB omitted \u2026]\n" + tail;
}

void trim_log(const char* path, char* buffer, const LogCap& limits) {
    static const char note[] = "[Mason kept the newest 1 MB of this log; older lines were removed.]\n";
    const int fd = open(path, O_RDWR);
    if (fd < 0) return;
    struct stat info {};
    if (fstat(fd, &info) == 0 && info.st_size > limits.cap && lseek(fd, info.st_size - limits.tail, SEEK_SET) >= 0) {
        long long got = 0;
        while (got < limits.tail) {
            const ssize_t n = read(fd, buffer + got, static_cast<size_t>(limits.tail - got));
            if (n <= 0) break;
            got += n;
        }
        // The kept part starts at a whole line.
        long long start = 0;
        while (start < got && buffer[start] != '\n') start++;
        if (start < got) start++;
        if (ftruncate(fd, 0) == 0 && lseek(fd, 0, SEEK_SET) == 0) {
            auto put = [fd](const char* data, long long size) {
                while (size > 0) {
                    const ssize_t n = write(fd, data, static_cast<size_t>(size));
                    if (n <= 0) return;
                    data += n;
                    size -= n;
                }
            };
            put(note, static_cast<long long>(sizeof note - 1));
            put(buffer + start, got - start);
        }
    }
    close(fd);
}

void prune_server_logs(const fs::path& folder, size_t keep) {
    std::error_code ignored;
    std::vector<std::pair<fs::file_time_type, fs::path>> logs;
    for (const auto& entry : fs::directory_iterator(folder, ignored)) {
        if (entry.path().extension() != ".log") continue;
        logs.emplace_back(entry.last_write_time(ignored), entry.path());
    }
    std::sort(logs.begin(), logs.end(), [](const auto& a, const auto& b) { return a.first > b.first; });
    for (size_t i = keep; i < logs.size(); i++) {
        fs::path base = logs[i].second;
        base.replace_extension();
        if (fs::exists(fs::path(base.string() + ".run"), ignored)) continue;  // still running
        // A running server's watcher holds a shared lock on its log.
        const int fd = open(logs[i].second.c_str(), O_RDONLY);
        if (fd >= 0) {
            const bool unlocked = flock(fd, LOCK_EX | LOCK_NB) == 0;
            close(fd);
            if (!unlocked) continue;
        }
        fs::remove(logs[i].second, ignored);
        fs::remove(fs::path(base.string() + ".json"), ignored);
    }
}

void wait_for_end(const fs::path& log, std::chrono::steady_clock::time_point until, const CancelToken& cancel) {
    const int fd = open(log.c_str(), O_RDONLY | O_CLOEXEC);
    if (fd < 0) return;
    while (flock(fd, LOCK_EX | LOCK_NB) != 0 && errno == EWOULDBLOCK && !is_cancelled(cancel) && std::chrono::steady_clock::now() < until) usleep(10'000);
    close(fd);
}

namespace {
/// Closes every descriptor but the standard ones. For a forked child, so it allocates nothing.
void close_inherited() {
#ifdef SYS_close_range
    if (syscall(SYS_close_range, 3U, ~0U, 0U) == 0) return;
#endif
    for (int fd = 3; fd < 4096; fd++) close(fd);
}
}  // namespace

int spawn_owned(const std::vector<std::string>& arguments, const fs::path& log, LogCap limits) {
    if (arguments.empty()) throw Error("Nothing to start.");
    std::vector<char*> argv = to_argv(arguments);
    const std::string log_path = log.string();
    // Allocated before the fork: the watcher may not allocate memory.
    std::vector<char> tail(static_cast<size_t>(std::max(1LL, limits.tail)));
    const pid_t parent = getpid();
    const pid_t child = fork();
    if (child < 0) throw Error(std::string("The program could not start: ") + std::strerror(errno));
    if (child == 0) {
        // This process is a watcher in its own session. It starts the program and ends it when Mason goes away for any
        // reason, including a crash. (A parent-death signal is not used: it is tied to the thread that forked, and
        // Mason starts models from short-lived worker threads.)
        setsid();
        reset_signals();
        // It never becomes another program, so it drops what Mason has open here itself: a session's lock, say, would
        // outlive Mason with it.
        close_inherited();
        // Appending: every write lands at the current end, so the watcher can cut the log back while it runs. The
        // shared lock is held by this watcher and the program for as long as either runs, so pruning leaves it alone.
        const int out = open(log_path.c_str(), O_WRONLY | O_CREAT | O_TRUNC | O_APPEND, 0600);
        if (out >= 0) flock(out, LOCK_SH);
        const pid_t program = fork();
        if (program == 0) {
            const int null = open("/dev/null", O_RDONLY);
            dup2(null, 0); dup2(out, 1); dup2(out, 2);
            execv(argv[0], argv.data());
            _exit(127);
        }
        if (program < 0) _exit(126);
        for (int tick = 1;; tick++) {
            if (limits.every > 0 && tick % limits.every == 0) trim_log(log_path.c_str(), tail.data(), limits);
            int status = 0;
            if (waitpid(program, &status, WNOHANG) == program) _exit(WIFEXITED(status) ? WEXITSTATUS(status) : 1);
            if (getppid() != parent) {
                ::kill(program, SIGKILL);
                _exit(1);
            }
            usleep(300'000);
        }
    }
    return child;
}

bool is_running(int pid) {
    if (pid <= 0) return false;
    int status = 0;
    const pid_t result = waitpid(pid, &status, WNOHANG);
    if (result == 0) return true;
    if (result == pid) return false;
    return ::kill(pid, 0) == 0;
}

void stop_owned(int pid) {
    if (pid <= 0) return;
    ::kill(-pid, SIGKILL);
    ::kill(pid, SIGKILL);
    int status = 0;
    waitpid(pid, &status, 0);
}

}  // namespace mason::shell
