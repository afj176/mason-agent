#include "schedules.hpp"
#include "background.hpp"
#include "models.hpp"

#include <fcntl.h>
#include <sys/file.h>
#include <unistd.h>

#include <algorithm>
#include <cerrno>
#include <cstring>
#include <functional>
#include <memory>

namespace mason {

namespace {

const char* const kDays[] = {"Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"};
const char* const kCadences[] = {"hourly", "daily", "weekdays", "weekly"};

std::string iso(std::time_t when) {
    std::tm parts{};
    gmtime_r(&when, &parts);
    char buffer[32];
    std::strftime(buffer, sizeof buffer, "%Y-%m-%dT%H:%M:%SZ", &parts);
    return buffer;
}

std::time_t from_iso(const std::string& text) {
    std::tm parts{};
    if (!strptime(text.c_str(), "%Y-%m-%dT%H:%M:%SZ", &parts)) return 0;
    return timegm(&parts);
}

std::string two(int value) {
    char buffer[8];
    std::snprintf(buffer, sizeof buffer, "%02d", value);
    return buffer;
}

std::string local_text(std::time_t when) {
    std::tm parts{};
    localtime_r(&when, &parts);
    char buffer[40];
    std::strftime(buffer, sizeof buffer, "%a %e %b %H:%M", &parts);
    return buffer;
}

}  // namespace

std::time_t Schedule::next(std::time_t after) const {
    std::tm parts{};
    localtime_r(&after, &parts);
    parts.tm_sec = 0;
    parts.tm_isdst = -1;
    if (cadence == Cadence::Hourly) {
        parts.tm_min = minute;
        std::time_t candidate = mktime(&parts);
        if (candidate <= after) {
            parts.tm_hour += 1;
            parts.tm_isdst = -1;
            candidate = mktime(&parts);
        }
        return candidate;
    }
    parts.tm_hour = hour;
    parts.tm_min = minute;
    std::time_t candidate = mktime(&parts);
    for (int tries = 0; tries < 8; tries++) {
        std::tm day{};
        localtime_r(&candidate, &day);
        const bool fits = cadence == Cadence::Daily || (cadence == Cadence::Weekdays && day.tm_wday != 0 && day.tm_wday != 6) || (cadence == Cadence::Weekly && day.tm_wday == weekday);
        if (candidate > after && fits) return candidate;
        // The same clock time on the next day, whatever daylight saving does in between.
        day.tm_mday += 1;
        day.tm_hour = hour;
        day.tm_min = minute;
        day.tm_sec = 0;
        day.tm_isdst = -1;
        candidate = mktime(&day);
    }
    return candidate;
}

std::string Schedule::summary() const {
    const std::string time = two(hour) + ":" + two(minute);
    switch (cadence) {
        case Cadence::Hourly: return "Every hour at :" + two(minute);
        case Cadence::Daily: return "Every day at " + time;
        case Cadence::Weekdays: return "Weekdays at " + time;
        case Cadence::Weekly: return std::string("Every ") + kDays[std::clamp(weekday, 0, 6)] + " at " + time;
    }
    return time;
}

namespace schedules {

const char* const kUsage =
    "/schedule                                       list schedules\n"
    "/schedule add NAME hourly :MM [auto] -- REQUEST\n"
    "/schedule add NAME daily|weekdays HH:MM [auto] -- REQUEST\n"
    "/schedule add NAME weekly DAY HH:MM [auto] -- REQUEST\n"
    "/schedule on|off|remove NAME";
const char* const kFolderGone = "Project folder not found";
const char* const kUnreadable = "The list of schedules could not be read: schedules.json.";

std::vector<Schedule> read_list(const fs::path& home) {
    std::vector<Schedule> found;
    const fs::path file = home / "schedules.json";
    std::error_code failure;
    if (!fs::exists(file, failure) && !failure) return found;
    try {
        const std::string text = read_file(file);
        if (trim(text).empty()) return found;
        const json parsed = json::parse(text);
        if (!parsed.is_array()) throw Error("not a list");
        for (const json& item : parsed) {
            if (!item.is_object()) throw Error("not a schedule");
            Schedule schedule;
            schedule.name = item.value("name", "");
            schedule.id = item.value("id", schedule.name);
            schedule.workspace = item.value("workspace", "");
            schedule.prompt = item.value("prompt", "");
            if (item.contains("endpoint") && item["endpoint"].is_object()) schedule.endpoint = {item["endpoint"].value("url", ""), item["endpoint"].value("model", ""), ""};
            schedule.automatic = item.value("auto", false);
            const std::string cadence = item.value("cadence", "daily");
            for (int index = 0; index < 4; index++) {
                if (cadence == kCadences[index]) schedule.cadence = static_cast<Schedule::Cadence>(index);
            }
            schedule.hour = item.value("hour", 9);
            schedule.minute = item.value("minute", 0);
            schedule.weekday = item.value("weekday", 1);
            schedule.enabled = item.value("enabled", true);
            schedule.created = from_iso(item.value("created", ""));
            schedule.last_run = from_iso(item.value("lastRun", ""));
            schedule.last_session = item.value("lastSession", "");
            schedule.last_outcome = item.value("lastOutcome", "");
            found.push_back(std::move(schedule));
        }
    } catch (const std::exception&) {
        throw Error(kUnreadable);
    }
    return found;
}

std::vector<Schedule> load(const fs::path& home) {
    try {
        return read_list(home);
    } catch (const std::exception&) {
        return {};
    }
}

bool folder_there(const Schedule& schedule) {
    std::error_code failure;
    return fs::is_directory(schedule.workspace, failure);
}

void save(const std::vector<Schedule>& all, const fs::path& home) {
    json list = json::array();
    for (const Schedule& schedule : all) {
        json item = {{"id", schedule.id}, {"name", schedule.name}, {"workspace", schedule.workspace}, {"prompt", schedule.prompt},
                     {"endpoint", {{"url", schedule.endpoint.url}, {"model", schedule.endpoint.model}}}, {"auto", schedule.automatic},
                     {"cadence", kCadences[static_cast<int>(schedule.cadence)]}, {"hour", schedule.hour}, {"minute", schedule.minute}, {"weekday", schedule.weekday},
                     {"enabled", schedule.enabled}, {"created", iso(schedule.created)}, {"lastOutcome", schedule.last_outcome}};
        if (schedule.last_run > 0) item["lastRun"] = iso(schedule.last_run);
        if (!schedule.last_session.empty()) item["lastSession"] = schedule.last_session;
        list.push_back(std::move(item));
    }
    fs::create_directories(home);
    write_file_atomic(home / "schedules.json", list.dump(2));
}

namespace {

/// The list to change. One that can't be read stays as it is: what it holds would be lost.
std::vector<Schedule> to_change(const fs::path& home) {
    try {
        return read_list(home);
    } catch (const std::exception& error) {
        throw Error(std::string(error.what()) + " Nothing was changed.");
    }
}

/// Changes the list as it is on disk now, while no other Mason does. It is written when `edit` returns true.
void change(const fs::path& home, const std::function<bool(std::vector<Schedule>&)>& edit) {
    fs::create_directories(home);
    const fs::path file = home / "schedules.json.lock";
    const int fd = ::open(file.c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0600);
    if (fd < 0) throw Error("Cannot write " + file.string() + ": " + std::strerror(errno));
    // Closing the file gives the lock back. Where files can't be locked this goes on without one.
    const std::shared_ptr<void> lock(nullptr, [fd](void*) { ::close(fd); });
    while (::flock(fd, LOCK_EX) != 0 && errno == EINTR) {
    }
    std::vector<Schedule> all = to_change(home);
    if (edit(all)) save(all, home);
}

Schedule* with_id(std::vector<Schedule>& all, const std::string& id) {
    const auto found = std::find_if(all.begin(), all.end(), [&](const Schedule& item) { return item.id == id; });
    return found == all.end() ? nullptr : &*found;
}

/// Saves the time of a run before it starts. False when the run isn't this program's to start (see `start`).
bool take(const Schedule& schedule, const fs::path& home, bool when_due, std::time_t now) {
    bool mine = !when_due;
    change(home, [&](std::vector<Schedule>& all) {
        Schedule* item = with_id(all, schedule.id);
        if (!item || (when_due && due({*item}, now).empty())) return false;
        item->last_run = now;
        item->last_outcome = "Starting";
        return mine = true;
    });
    return mine;
}

/// Saves how a run went. Only this schedule's record changes: the others may have run or been edited meanwhile.
void record(const Schedule& schedule, const fs::path& home, const std::string& session, const std::string& outcome) {
    try {
        change(home, [&](std::vector<Schedule>& all) {
            Schedule* item = with_id(all, schedule.id);
            if (!item) return false;
            item->last_session = session;
            item->last_outcome = utf8_prefix(outcome, 300);
            return true;
        });
    } catch (const std::exception&) {
        // Its time is saved, so it doesn't start again.
    }
}

/// Adds a schedule. Only this one is looked at: another one whose folder is gone is no reason to refuse it.
void add(const Schedule& schedule, const fs::path& home) {
    const std::string name = trim(schedule.name), prompt = trim(schedule.prompt);
    if (name.empty() || utf8_length(name) > 80 || name.find(' ') != std::string::npos || prompt.empty() || utf8_length(prompt) > 16000 || !folder_there(schedule) || schedule.hour < 0 || schedule.hour > 23 ||
        schedule.minute < 0 || schedule.minute > 59 || schedule.weekday < 0 || schedule.weekday > 6) {
        throw Error("A schedule needs a one-word name, a request of up to 16,000 characters, a time, and an existing project folder.");
    }
    change(home, [&](std::vector<Schedule>& all) {
        if (all.size() >= kLimit) throw Error("Keep up to " + std::to_string(kLimit) + " schedules.");
        for (const Schedule& item : all) {
            if (to_lower(item.name) == to_lower(name)) throw Error("Each schedule needs its own name.");
        }
        all.push_back(schedule);
        return true;
    });
}

}  // namespace

std::vector<Schedule> due(const std::vector<Schedule>& all, std::time_t now) {
    std::vector<Schedule> found;
    for (const Schedule& schedule : all) {
        if (schedule.enabled && schedule.next(std::max(schedule.last_run, schedule.created)) <= now) found.push_back(schedule);
    }
    return found;
}

std::optional<Session> run(const Schedule& schedule, const fs::path& home, SessionStore& store, ChatModel* model, const CancelToken& cancel) {
    std::string outcome;
    std::optional<Session> result;
    take(schedule, home, false, std::time(nullptr));
    try {
        std::unique_ptr<OpenAIClient> owned;
        if (!model) {
            const auto listed = OpenAIClient::models(schedule.endpoint.url);
            if (!listed || std::find(listed->begin(), listed->end(), schedule.endpoint.model) == listed->end()) {
                throw Error("Skipped: " + schedule.endpoint.model + " was not answering at " + schedule.endpoint.url + ".");
            }
            owned = std::make_unique<OpenAIClient>(schedule.endpoint);
            model = owned.get();
        }
        const Workspace workspace(schedule.workspace);
        Session session = store.create(workspace.root(), schedule.automatic ? Permission::Auto : Permission::ReadOnly);
        session.title = "Scheduled: " + schedule.name;
        session.ask_only = !schedule.automatic;
        Agent agent(store, *model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {});
        // A scheduled run is unattended, with no step limit unless the user set one (§1).
        agent.action_limit = Agent::step_limit(Preferences::load().step_limit);
        agent.unattended = true;
        agent.run(session, schedule.prompt, cancel);
        outcome = session.state + (session.detail.empty() ? "" : ": " + session.detail);
        result = session;
    } catch (const std::exception& error) {
        outcome = error.what();
    }
    record(schedule, home, result ? result->id : "", outcome);
    return result;
}

std::string start(const Schedule& schedule, const fs::path& home, const std::string& program, bool when_due, std::time_t now) {
    try {
        if (!take(schedule, home, when_due, now)) return "";
    } catch (const std::exception& error) {
        return std::string("Not started: its time could not be saved. ") + error.what();
    }
    std::string outcome, task;
    try {
        if (!folder_there(schedule)) throw Error(kFolderGone);
        const Workspace workspace(schedule.workspace);
        background::StartOptions options;
        options.schedule = schedule.id;
        options.here = !background::has_repository(workspace);
        task = background::start(program, workspace, schedule.prompt, schedule.endpoint, schedule.automatic ? Permission::Auto : Permission::ReadOnly, home, options);
        outcome = "Started in the background" + std::string(options.here ? " (" + std::string(background::kNoGitWarning) + ")" : "") + ". /bg lists it.";
    } catch (const std::exception& error) {
        outcome = error.what();
    }
    record(schedule, home, task, outcome);
    return outcome;
}

std::string command(const std::string& arguments, const fs::path& home, const std::string& workspace, const std::optional<ModelEndpoint>& endpoint, std::time_t now) {
    const size_t separator = arguments.find(" -- ");
    const std::string head = separator == std::string::npos ? arguments : arguments.substr(0, separator);
    const std::string prompt = separator == std::string::npos ? "" : trim(arguments.substr(separator + 4));
    const std::vector<std::string> words = split(head, ' ', false);
    const std::string verb = words.empty() ? "list" : to_lower(words[0]);
    const std::vector<Schedule> all = verb == "list" ? read_list(home) : to_change(home);
    auto index = [&](size_t word) -> size_t {
        const std::string wanted = word < words.size() ? to_lower(words[word]) : "";
        for (size_t i = 0; i < all.size(); i++) {
            if (to_lower(all[i].name) == wanted) return i;
        }
        throw Error("No schedule named " + wanted + ". /schedule lists them.");
    };
    if (verb == "list") {
        if (all.empty()) return std::string("No schedules. Add one with:\n") + kUsage;
        std::string text;
        for (const Schedule& schedule : all) {
            const std::string next = schedule.enabled ? "next " + local_text(schedule.next(std::max({schedule.last_run, schedule.created, now}))) : "off";
            const std::string last = !folder_there(schedule) ? kFolderGone : schedule.last_run > 0 ? "last " + local_text(schedule.last_run) + (schedule.last_outcome.empty() ? "" : " · " + schedule.last_outcome) : "not run yet";
            text += (text.empty() ? "" : "\n") + schedule.name + "  ·  " + schedule.summary() + "  ·  " + (schedule.automatic ? "Auto" : "Plan") + "  ·  " + next + "\n    " +
                    fs::path(schedule.workspace).filename().string() + ": " + utf8_prefix(schedule.prompt, 80) + "\n    " + last;
        }
        return text;
    }
    if (verb == "add") {
        if (separator == std::string::npos || words.size() < 4) throw Error(std::string("Use:\n") + kUsage);
        Schedule schedule;
        int cadence = -1;
        for (int i = 0; i < 4; i++) {
            if (to_lower(words[2]) == kCadences[i]) cadence = i;
        }
        if (cadence < 0) throw Error(std::string("Use:\n") + kUsage);
        if (!endpoint) throw Error("A schedule uses the model that is running now. Start one first.");
        schedule.cadence = static_cast<Schedule::Cadence>(cadence);
        size_t at = 3;
        if (schedule.cadence == Schedule::Cadence::Weekly) {
            const std::string day = to_lower(words[at]);
            int found = -1;
            for (int i = 0; i < 7; i++) {
                if (day.size() >= 3 && starts_with(to_lower(kDays[i]), day)) found = i;
            }
            if (found < 0) throw Error("Name the day for a weekly schedule, such as Monday.");
            schedule.weekday = found;
            at++;
        }
        const std::string time = at < words.size() ? words[at] : "";
        const size_t colon = time.find(':');
        const std::string hours = colon == std::string::npos ? "" : time.substr(0, colon), minutes = colon == std::string::npos ? "" : time.substr(colon + 1);
        auto number = [](const std::string& digits) { return !digits.empty() && digits.size() <= 2 && digits.find_first_not_of("0123456789") == std::string::npos ? std::stoi(digits) : -1; };
        schedule.hour = schedule.cadence == Schedule::Cadence::Hourly ? 0 : number(hours);
        schedule.minute = number(minutes);
        if (colon == std::string::npos || schedule.hour < 0 || schedule.hour > 23 || schedule.minute < 0 || schedule.minute > 59) throw Error("Give the time as HH:MM, or :MM for an hourly schedule.");
        for (size_t i = at + 1; i < words.size(); i++) schedule.automatic = schedule.automatic || to_lower(words[i]) == "auto";
        schedule.name = words[1];
        schedule.workspace = workspace;
        schedule.prompt = prompt;
        schedule.endpoint = *endpoint;
        schedule.created = now;
        add(schedule, home);
        return "Scheduled " + schedule.name + ": " + to_lower(schedule.summary()) + ", " + (schedule.automatic ? "at Auto (edits and sandboxed commands)" : "at Plan (reads and answers)") + ", with " + endpoint->model +
               ". It runs while the Mason app is open, or when mason --run-due is run.";
    }
    if (verb == "on" || verb == "off") {
        const Schedule chosen = all[index(1)];
        change(home, [&](std::vector<Schedule>& latest) {
            Schedule* item = with_id(latest, chosen.id);
            if (!item) return false;
            item->enabled = verb == "on";
            // Switching on counts from now, so a long-paused schedule does not fire at once for a time long past.
            if (item->enabled) item->created = now;
            return true;
        });
        return chosen.name + " is " + verb + ".";
    }
    if (verb == "remove") {
        const Schedule removed = all[index(1)];
        change(home, [&](std::vector<Schedule>& latest) { return std::erase_if(latest, [&](const Schedule& item) { return item.id == removed.id; }) > 0; });
        return "Removed " + removed.name + ".";
    }
    throw Error(std::string("Use:\n") + kUsage);
}

}  // namespace schedules

}  // namespace mason
