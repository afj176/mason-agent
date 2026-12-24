// A background run is one request run by a separate `mason` process that keeps going after the app or the terminal
// that started it has closed. By default it works in its own copy of the project (a Git worktree on a mason/ branch),
// so the user reviews and applies its changes when it is done. The worker is the only writer of its own status; anyone
// else reads it, answers the approval it is waiting on, or asks it to stop, through files in the run's folder.
#pragma once
#include "model.hpp"
#include "workspace.hpp"

#include <ctime>
#include <map>

namespace mason {

struct BackgroundTask {
    std::string id;
    std::string workspace;  ///< The project it belongs to.
    std::string prompt;
    ModelEndpoint endpoint;
    Permission permission = Permission::ReviewEdits;
    bool automatic = false;  ///< Auto: edits and sandboxed commands without asking.
    std::time_t created = 0;
    long long created_ms = 0;  ///< The same, to the millisecond, so runs started in one second keep their order.
    std::string run_in;            ///< Where it works: its worktree, or the project itself for a same-folder run.
    std::string branch, revision;  ///< The worktree's branch and starting commit; empty for a same-folder run.
    std::string schedule;          ///< The schedule that started it, if one did.
    bool isolated() const { return !branch.empty(); }
    /// The request's first line, clipped: what lists and notifications call the run.
    std::string title() const;
};

/// One file a finished run changed in its worktree, for the Done card and /bg apply.
struct ChangedFile {
    std::string path;
    int added = 0, removed = 0, hunks = 0;
};

struct TaskApproval {
    std::string id, tool, title, detail, subject;
    /// A question with its own answers (the sandbox question): one button each; the last one is the "no".
    std::vector<std::string> choices = {};
};

struct TaskStatus {
    std::string state, detail;
    int pid = 0;
    std::time_t started = 0;
    std::string session;
    std::optional<TaskApproval> approval;
    int step = 0, caught = 0;
    std::string ending;  ///< How the run ended (a run ending code), once it has.
    bool active() const;
    std::vector<ChangedFile> files;  ///< What a finished run changed, as the worker found it when it ended.
};

namespace background {

// The states, the same words on every platform.
inline constexpr const char* kRunning = "Running";
inline constexpr const char* kWaitingGpu = "Waiting for the GPU";
inline constexpr const char* kNeedsOk = "Needs your OK";
inline constexpr const char* kDone = "Done";
inline constexpr const char* kStopped = "Stopped";
inline constexpr const char* kFailed = "Failed";

extern const char* const kUsage;
extern const char* const kBgUsage;
/// Under the "Run in the background" button.
inline constexpr const char* kExplainer = "Works in its own copy of the project (a worktree). You review and apply its changes when it's done.";
/// Said when a run works in the project folder because there is no Git repository.
inline constexpr const char* kNoGitWarning = "No git repository: this run edits your project folder directly";

/// A project that is not a Git repository cannot get its own copy. The caller asks the user once: initialise one,
/// or run in the project folder.
struct NotARepository : Error {
    NotARepository() : Error("This project is not a Git repository, so a background run cannot work in its own copy. Initialise one, or run it in the project folder.") {}
};

struct StartOptions {
    bool here = false;     ///< Work in the project folder itself, not a worktree.
    std::string schedule;  ///< The schedule starting it.
};

/// The path of the running program, which is what a worker is started from.
std::string own_program();
/// The project a folder belongs to: the project a run's worktree was copied from, or the folder itself. A background
/// run's session works in its worktree; its list and actions are the project's.
std::string project_of(const std::string& folder, const fs::path& home);
/// Whether a background run of this project can have its own worktree.
bool has_repository(const Workspace& workspace);
/// Makes the project a Git repository with one empty commit, so a background run can copy it into a worktree.
/// The user's files are left as they are: not added, not committed.
void initialise_repository(const Workspace& workspace);
/// Whether the user already said to run this project's background work in its folder, and saying it.
bool runs_here(const Workspace& workspace, const fs::path& home);
void remember_here(const Workspace& workspace, const fs::path& home);

/// Records the run, makes its worktree, and starts its worker, `program task-run --id ID`, detached from this process.
/// Throws NotARepository when a worktree is wanted and the project has no Git repository. Returns the id.
std::string start(const std::string& program, const Workspace& workspace, const std::string& prompt, const ModelEndpoint& endpoint, Permission permission, const fs::path& home, const StartOptions& options = {});
/// The run's state. A worker that has gone without finishing is reported as stopped.
TaskStatus status(const std::string& id, const fs::path& home);
std::optional<BackgroundTask> task(const std::string& id, const fs::path& home);
/// Whether a run that has not ended works in this session. Its own worker writes the session then.
bool works_on(const std::string& session, const fs::path& home);
/// Every run, newest first; only one project's when `workspace` is given.
std::vector<std::pair<BackgroundTask, TaskStatus>> all(const Workspace* workspace, const fs::path& home);
/// The end of what the run has done so far, one JSON object per line.
std::vector<std::string> tail(const std::string& id, size_t lines, const fs::path& home);
/// Answers the approval the run is waiting on. `request` must be that approval's id, so an answer meant for an
/// earlier question cannot allow a later one.
/// Answers a run's approval. For one with choices, `choice` (0-based) picks the answer and is required for a yes; a
/// no is the last choice. A bare yes never stands for a choice.
void decide(const std::string& id, const std::string& request, bool allow, const fs::path& home, int choice = -1);
void cancel(const std::string& id, const fs::path& home);

/// The files a finished run changed in its worktree, with +/− and hunk counts.
std::vector<ChangedFile> changed_files(const BackgroundTask& task);
/// What applying a run's files did: the files written, and for each one left alone a sentence that names it.
struct Applied {
    std::vector<std::string> done, left;
    /// "Applied 2 files to this project: a.txt, b.txt.", then "Not applied: c.txt changed in the project since, …".
    std::string words() const;
};
/// Copies the chosen files' changes (all of them when `paths` is empty) from the worktree into the project. A file is
/// written only when every change in it fits (docs/design/review-fixes.md §24); one that does not is left as it is and
/// named, and the others go on.
Applied apply(const std::string& id, const std::vector<std::string>& paths, const fs::path& home);
/// Removes the run's worktree and branch. Its record stays, marked discarded.
void discard(const std::string& id, const fs::path& home);
/// The files already applied from a run, and whether it was discarded.
std::vector<std::string> applied(const std::string& id, const fs::path& home);
bool discarded(const std::string& id, const fs::path& home);

/// Runs the task to its end. This is what `mason task-run` does. `model` replaces the endpoint in tests.
int work(const std::string& id, const fs::path& home, ChatModel* model = nullptr);
/// The worker leaves the terminal or app that started it: its own session, and no hang-up when that one closes.
void detach();

/// "step 3 · Mason caught 1 · 2 of 3 checks pass", the parts that are known, for a running run.
std::string progress_words(const TaskStatus& status);
/// The state with its words: "Running · step 3 · Mason caught 1", "Needs your OK · Edit index.html", "Done · 2 files changed".
std::string state_line(const BackgroundTask& task, const TaskStatus& status);
/// The Done card's line: "In worktree mason/fix-cart-3fa2 · Mason caught 2 · Visual check: yes".
std::string done_line(const BackgroundTask& task, const TaskStatus& status);

/// Watches every run and says when one is done or needs the user's OK, once each. The first look only notes where
/// things stand, so runs that ended before Mason opened do not all announce themselves.
class Watcher {
public:
    using Notify = std::function<void(const std::string& id, const std::string& title, const std::string& body)>;
    void poll(const fs::path& home, const Notify& notify);

private:
    std::map<std::string, std::string> seen_;
    bool primed_ = false;
};

/// The /bg command (background_command.hpp reads it), shared by the command line and the app. Returns what to tell the
/// user. `permission` is the session's, which the run gets; NotARepository is thrown for a project without Git (the
/// caller asks).
std::string bg_command(const std::string& rest, const Workspace& workspace, const std::optional<ModelEndpoint>& endpoint, Permission permission, const std::string& program, const fs::path& home);
/// Starts a request as a background run and says so. `git` is how a project without Git was answered: "" (ask:
/// NotARepository is thrown unless the user chose the folder before), "init" or "here".
std::string start_command(const std::string& request, const std::string& git, const Workspace& workspace, const std::optional<ModelEndpoint>& endpoint, Permission permission, const std::string& program, const fs::path& home);
/// What /bg open, apply and discard do with one run, and say. `n` is its number in the list. `choice` is "all" or the
/// files' numbers; without it the files are only listed. A worktree goes only when `sure`; otherwise this is the question
/// to ask first, with the command that answers it at its end.
std::string open_text(const BackgroundTask& run, const TaskStatus& status, const fs::path& home);
std::string apply_text(const std::string& n, const BackgroundTask& run, const std::string& choice, const fs::path& home);
std::string discard_text(const std::string& n, const BackgroundTask& run, bool sure, const fs::path& home);

/// The older /task command. Returns what to tell the user.
std::string command(const std::string& rest, const Workspace& workspace, const std::optional<ModelEndpoint>& endpoint, bool automatic, const std::string& program, const fs::path& home);

/// How many of these runs are still going (running, waiting for the GPU, or needing an OK).
int active_count(const std::vector<std::pair<BackgroundTask, TaskStatus>>& tasks);
/// The session bar's chip for running runs, "2 background", or empty when none is going.
std::string chip_label(int active);

}  // namespace background
}  // namespace mason
