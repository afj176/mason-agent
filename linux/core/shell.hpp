// Running shell commands for the agent, optionally inside a sandbox.
#pragma once
#include <chrono>
#include "workspace.hpp"

namespace mason {
class NetworkRelay;
}

namespace mason {

struct CommandResult {
    int exit_code = 0;
    std::string output;
    bool truncated = false;
    bool timed_out = false;
    /// A sandboxed run's refused writes (docs/design/sandbox.md §2): the exact paths from the home folder's throwaway
    /// layer, or those the failure's EROFS/EACCES lines name.
    std::vector<std::string> refused;
};

namespace shell {

/// A command's output keeps its first and its last kOutputPart bytes; what lies between is replaced with a line
/// that says how much was left out.
constexpr size_t kOutputPart = 32 * 1024;
constexpr size_t kOutputLimit = 2 * kOutputPart;

/// Collects output as it arrives, keeping the head and the tail. `text()` is what the model reads.
class OutputKeeper {
public:
    void add(const char* data, size_t count);
    bool clipped() const { return total_ > kOutputLimit; }
    size_t total() const { return total_; }
    /// The head, then "[… N KiB omitted …]" and the tail when the output was longer than both together.
    std::string text() const;
private:
    std::string head_, tail_;
    size_t total_ = 0;
};

/// The shell commands run in: bash, else sh.
std::string path();
/// Path of bubblewrap (bwrap), which provides the Auto sandbox, or empty when it is missing or cannot create a sandbox here.
/// Not one that came with `project`.
std::string sandbox_tool(const std::string& project = "");
bool sandbox_available();
/// The bubblewrap arguments for Auto (docs/design/sandbox.md, built by sandbox::arguments): the whole system read-only,
/// the project, the cache root, a private /tmp and the project's writable folders writable, protected project paths
/// read-only, credentials and Mason's data hidden, host sockets hidden, a filtered environment, no capabilities, no
/// network, and everything stopped when Mason exits.
/// `relay_folder`, when given, is also visible inside: it holds the socket of Mason's network relay.
std::vector<std::string> sandbox_arguments(const std::string& workspace, const std::string& relay_folder = "");

/// Runs one shell command in the project folder and returns its combined output. The command gets no terminal input.
/// It runs in its own session, so a deadline or a stop ends it together with every program it started.
/// `on_output` receives the command's output as it arrives, for a caller that wants to show it before the command ends.
/// `network`, for a sandboxed command, is the relay it may reach hosts through; without it the sandbox has no network. What
/// the relay still asks the user about when the command has ended is taken back.
/// `input_fd`, when given, becomes the command's standard input and is closed here in every case; without it the command reads nothing.
CommandResult run(const std::string& command, const Workspace& workspace, bool sandboxed, double timeout_seconds = 120, const CancelToken& cancel = nullptr,
                  const std::function<void(const char*, size_t)>& on_output = nullptr, int input_fd = -1, NetworkRelay* network = nullptr);

/// One argument as the shell reads it literally: nothing inside is expanded or interpreted.
std::string quote(const std::string& argument);

/// How a long-running program's log is kept bounded: past `cap` bytes it is cut back to its newest `tail` bytes,
/// checked every `every` watcher ticks (0.3 s each). The defaults match Windows and macOS: 10 MB, 1 MB, 30 s.
struct LogCap {
    long long cap = 10LL << 20;
    long long tail = 1LL << 20;
    int every = 100;
};

/// Starts a long-running program with its output in a log file. It is killed when the calling process exits.
/// The program appends to the log, and its watcher keeps the log under `limits`. Returns its process id.
int spawn_owned(const std::vector<std::string>& arguments, const fs::path& log, LogCap limits = {});

/// Cuts a log back to its newest part once it passes the cap; the writer must append. Uses only calls that are safe
/// in a forked child. `buffer` holds at least `limits.tail` bytes.
void trim_log(const char* path, char* buffer, const LogCap& limits);

/// Removes all but the newest `keep` model server logs in `folder` (alias.log, with the alias's .json manifest).
/// A server still running (its alias.run file exists) is left alone.
void prune_server_logs(const fs::path& folder, size_t keep = 10);
bool is_running(int pid);
void stop_owned(int pid);
/// Waits until a program that was stopped has ended and given its memory back: it and its watcher hold a lock on its log
/// for as long as they run. Not longer than `until`.
void wait_for_end(const fs::path& log, std::chrono::steady_clock::time_point until, const CancelToken& cancel = nullptr);

}  // namespace shell
}  // namespace mason
