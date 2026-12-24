// Scheduled requests: things Mason starts by itself at set times.
#pragma once
#include <ctime>

#include "agent.hpp"

namespace mason {

/// Schedules live in `schedules.json` in Mason's data folder, never in a project. The app checks them while it is
/// open, and `mason --run-due` runs whatever is due from a terminal or a system timer. A run missed while nothing
/// was checking starts once at the next check, never repeatedly.
struct Schedule {
    enum class Cadence { Hourly, Daily, Weekdays, Weekly };

    std::string id = new_id();
    std::string name, workspace, prompt;
    /// The model server to use. When it is not answering at run time, the run is recorded as skipped.
    ModelEndpoint endpoint;
    /// Auto: edits apply and commands run sandboxed. Otherwise the run is at Plan. Nothing is ever approved for it.
    bool automatic = false;
    Cadence cadence = Cadence::Daily;
    int hour = 9, minute = 0;
    int weekday = 1;  ///< 0 is Sunday. Only used by a weekly schedule.
    bool enabled = true;
    /// When the schedule was made or last switched on. Run times are counted from here or from the last run, whichever is later.
    std::time_t created = std::time(nullptr);
    std::time_t last_run = 0;  ///< 0 when it has not run.
    std::string last_session, last_outcome;

    /// The first run time strictly after `after`, in local time.
    std::time_t next(std::time_t after) const;
    std::string summary() const;
};

namespace schedules {

constexpr size_t kLimit = 32;
extern const char* const kUsage;
/// What a schedule shows while its project folder is gone, such as one on a drive that isn't connected. It waits for its
/// next time (docs/design/review-fixes.md §17).
extern const char* const kFolderGone;

/// What stands where the list would be when its file is there but can't be read as one.
extern const char* const kUnreadable;

/// The list. Throws `kUnreadable` when the file is there but can't be read as one: then nothing may be written over it.
std::vector<Schedule> read_list(const fs::path& home);
/// The list, and none when it can't be read.
std::vector<Schedule> load(const fs::path& home);
void save(const std::vector<Schedule>& schedules, const fs::path& home);
/// Whether the schedule's project folder is there now.
bool folder_there(const Schedule& schedule);
/// Enabled schedules whose next run after their last run (or creation) has come.
std::vector<Schedule> due(const std::vector<Schedule>& schedules, std::time_t now = std::time(nullptr));
/// Runs one schedule now as its own session, with nobody to ask: every approval is declined. Auto runs edits and
/// sandboxed commands; otherwise the run is at Plan. The schedule's last run and outcome are saved.
/// Returns the session, or nothing when the run was skipped. `model` replaces the schedule's endpoint in tests.
std::optional<Session> run(const Schedule& schedule, const fs::path& home, SessionStore& store, ChatModel* model = nullptr, const CancelToken& cancel = nullptr);
/// Starts one schedule now as a background run, the same way /bg does: in its own worktree (or the project folder when
/// it has no Git repository), with the schedule's permission (Auto, otherwise Plan). Its approvals reach the
/// user like any background run's. Returns the outcome words, which are saved too. `program` is the mason program that
/// runs the worker. The run's time is saved before anything starts, so no run happens twice, whatever comes next and
/// whoever else is checking. With `when_due` it starts only while it still is due at `now`, and the words are empty when
/// another Mason has taken it, or it was switched off or removed; without, the user asked for this run.
std::string start(const Schedule& schedule, const fs::path& home, const std::string& program, bool when_due = false, std::time_t now = std::time(nullptr));
/// The /schedule command, shared by the command line and the app: everything except "run". Returns what to tell the user.
/// `workspace` and `endpoint` are where a new schedule will work and which model it will use.
std::string command(const std::string& arguments, const fs::path& home, const std::string& workspace, const std::optional<ModelEndpoint>& endpoint, std::time_t now = std::time(nullptr));

}  // namespace schedules

}  // namespace mason
