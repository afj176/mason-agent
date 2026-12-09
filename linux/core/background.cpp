#include "background.hpp"

#include "agent.hpp"
#include "experiments.hpp"
#include "gpu_lock.hpp"
#include "models.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <csignal>
#include <fstream>
#include <mutex>
#include <regex>
#include <set>
#include <thread>

#include <fcntl.h>
#include <sys/wait.h>
#include <unistd.h>

namespace mason {

bool TaskStatus::active() const {
    return state == background::kRunning || state == background::kWaitingGpu || state == background::kNeedsOk || state == "Starting" || starts_with(state, "Waiting for ");
}

std::string BackgroundTask::title() const {
    std::string line = trim(prompt.substr(0, prompt.find('\n')));
    return utf8_length(line) > 60 ? utf8_prefix(line, 59) + "…" : line;
}

namespace background {

namespace {

fs::path folder(const std::string& id, const fs::path& home) { return home / "background-tasks" / id; }

std::string checked(const std::string& id) {
    if (!std::regex_match(id, std::regex("[a-f0-9]{8,32}"))) throw Error("That is not a task id.");
    return id;
}

json files_json(const std::vector<ChangedFile>& files) {
    json list = json::array();
    for (const ChangedFile& file : files) list.push_back({{"path", file.path}, {"added", file.added}, {"removed", file.removed}, {"hunks", file.hunks}});
    return list;
}

json to_json(const TaskStatus& status, const std::vector<ChangedFile>& files) {
    json value = {{"state", status.state}, {"detail", status.detail}, {"pid", status.pid}, {"started", static_cast<long long>(status.started)}, {"session", status.session},
                  {"step", status.step}, {"caught", status.caught}, {"checksPassed", status.checks_passed}, {"checksTotal", status.checks_total},
                  {"ending", status.ending}, {"verdict", status.verdict}, {"files", files_json(files)}};
    if (status.approval) value["approval"] = {{"id", status.approval->id}, {"tool", status.approval->tool}, {"title", status.approval->title}, {"detail", status.approval->detail}, {"subject", status.approval->subject}, {"choices", status.approval->choices}};
    return value;
}

std::optional<json> read_json(const fs::path& file) {
    std::error_code ignored;
    if (!fs::exists(file, ignored) || fs::file_size(file, ignored) > 2 * 1024 * 1024) return std::nullopt;
    try {
        const json parsed = json::parse(read_file(file), nullptr, false);
        if (parsed.is_object() || parsed.is_array()) return parsed;
    } catch (const std::exception&) {
    }
    return std::nullopt;
}

void write_json(const fs::path& file, const json& value) {
    try {
        write_file_atomic(file, value.dump(-1, ' ', false, json::error_handler_t::replace));
    } catch (const std::exception&) {
    }
}

std::string real(const std::string& path) {
    std::error_code ignored;
    const fs::path resolved = fs::weakly_canonical(path, ignored);
    return resolved.empty() ? path : resolved.string();
}

/// "fix-the-cart-total" from "Fix the cart total, and…", for the branch name.
std::string slug(const std::string& prompt) {
    std::string out, word;
    auto flush = [&] {
        if (word.empty()) return;
        if (out.size() + word.size() + 1 <= 28) out += (out.empty() ? "" : "-") + word;
        word.clear();
    };
    for (unsigned char c : to_lower(prompt)) {
        if (std::isalnum(c) && c < 128) word += static_cast<char>(c);
        else {
            flush();
            if (out.size() >= 20) break;
        }
    }
    flush();
    return out.empty() ? "run" : out;
}

Experiment experiment_of(const BackgroundTask& task) {
    Experiment found;
    found.name = task.id;
    found.parent = task.workspace;
    found.path = task.run_in;
    found.branch = task.branch;
    found.revision = task.revision;
    return found;
}

std::vector<ChangedFile> files_from(const json& value) {
    std::vector<ChangedFile> files;
    if (!value.is_array()) return files;
    for (const json& item : value) {
        if (item.is_object()) files.push_back({item.value("path", ""), item.value("added", 0), item.value("removed", 0), item.value("hunks", 0)});
    }
    return files;
}


std::string plural(int count, const std::string& one, const std::string& many) { return std::to_string(count) + " " + (count == 1 ? one : many); }

std::string clip(const std::string& text, size_t limit) {
    const std::string flat = replace_all(text, "\n", " ");
    return utf8_length(flat) > limit ? utf8_prefix(flat, limit - 1) + "…" : flat;
}

std::string summary(const BackgroundTask& task, const TaskStatus& status) {
    std::string prompt = clip(task.prompt, 70);
    std::string text = task.id + "  " + state_line(task, status) + "  ·  " + prompt;
    if (status.approval && !status.approval->choices.empty()) {
        text += "\n    waiting on: " + status.approval->title;
        for (size_t i = 0; i < status.approval->choices.size(); i++) text += "\n      " + std::to_string(i + 1) + ". " + status.approval->choices[i] + "  ·  /task allow " + task.id + " " + std::to_string(i + 1);
    } else if (status.approval) text += "\n    waiting on: " + status.approval->title + "  ·  /task allow " + task.id + " or /task deny " + task.id;
    return text;
}

std::vector<int> chosen_numbers(const std::string& text, size_t count) {
    std::vector<int> numbers;
    for (const std::string& part : split(replace_all(text, " ", ","), ',', false)) {
        if (part.empty() || part.size() > 4 || part.find_first_not_of("0123456789") != std::string::npos) throw Error("Choose files by their numbers, such as 1,3, or all.");
        const int number = std::stoi(part);
        if (number < 1 || static_cast<size_t>(number) > count) throw Error("There is no file " + part + " in this run's list.");
        if (std::find(numbers.begin(), numbers.end(), number) == numbers.end()) numbers.push_back(number);
    }
    if (numbers.empty()) throw Error("Choose files by their numbers, such as 1,3, or all.");
    return numbers;
}

}  // namespace

const char* const kUsage =
    "/task                     This project's background runs, by id\n"
    "/task start REQUEST       Run a request in the background, in its own worktree; it keeps going after you close Mason\n"
    "/task show ID             What a run has done, and the approval it is waiting on\n"
    "/task allow ID            Allow what the run is waiting on (deny: /task deny ID)\n"
    "/task cancel ID           Stop a run\n"
    "/bg is the shorter way: it numbers the runs and can apply or discard their changes.";

const char* const kBgUsage =
    "/bg                       This project's background runs, numbered, newest first\n"
    "/bg REQUEST               Run a request in the background, in its own copy of the project (a worktree)\n"
    "/bg --here REQUEST        Run it in the project folder itself\n"
    "/bg allow N · /bg deny N  Answer what run N needs your OK for\n"
    "/bg open N                What run N has done so far, and its session\n"
    "/bg apply N               The files run N changed; /bg apply N all, or /bg apply N 1,3, copies them into the project\n"
    "/bg discard N             Remove run N's worktree and branch (asks first)\n"
    "/bg stop N                Stop run N";

std::string own_program() {
    std::error_code ignored;
    const fs::path self = fs::read_symlink("/proc/self/exe", ignored);
    return self.string();
}

std::string project_of(const std::string& folder, const fs::path& home) {
    const std::string root = real(folder);
    for (const auto& [run, state] : all(nullptr, home)) {
        if (run.isolated() && real(run.run_in) == root) return run.workspace;
    }
    return folder;
}

bool has_repository(const Workspace& workspace) {
    std::error_code ignored;
    return fs::exists(fs::path(workspace.root()) / ".git", ignored);
}

void initialise_repository(const Workspace& workspace) {
    if (has_repository(workspace)) return;
    experiments::git(workspace, {"init", "-q"});
    experiments::git(workspace, {"commit", "-q", "--allow-empty", "-m", "Start (made by Mason so background runs can work in their own copy)"});
}

namespace {
fs::path here_file(const fs::path& home) { return home / "background-here.json"; }
}  // namespace

bool runs_here(const Workspace& workspace, const fs::path& home) {
    const auto saved = read_json(here_file(home));
    if (!saved || !saved->is_array()) return false;
    const std::string root = real(workspace.root());
    return std::any_of(saved->begin(), saved->end(), [&](const json& item) { return item.is_string() && item.get<std::string>() == root; });
}

void remember_here(const Workspace& workspace, const fs::path& home) {
    json saved = read_json(here_file(home)).value_or(json::array());
    if (!saved.is_array()) saved = json::array();
    const std::string root = real(workspace.root());
    if (std::none_of(saved.begin(), saved.end(), [&](const json& item) { return item == root; })) saved.push_back(root);
    fs::create_directories(home);
    write_json(here_file(home), saved);
}

std::string start(const std::string& program, const Workspace& workspace, const std::string& given, const ModelEndpoint& endpoint, Permission permission, const fs::path& home, const StartOptions& options) {
    const std::string prompt = trim(given);
    if (prompt.empty() || utf8_length(prompt) > 16000) throw Error("Describe the task in 1–16,000 characters.");
    validated_endpoint(endpoint.url);
    if (program.empty() || ::access(program.c_str(), X_OK) != 0) throw Error("The mason program that would run the task was not found at " + program + ".");
    const bool here = options.here;
    if (!here && !has_repository(workspace)) throw NotARepository();
    std::string id = new_id();
    id.erase(std::remove(id.begin(), id.end(), '-'), id.end());
    id = id.substr(0, 12);
    const fs::path place = folder(id, home);
    fs::create_directories(place);
    const std::string root = real(workspace.root());
    std::string run_in = root, branch, revision;
    if (!here) {
        // Its own copy of the project as it stands now, uncommitted and untracked files included.
        fs::create_directories(home / "worktrees");
        try {
            // Named for the project and the request, so the folder says what it is: shop-fix-the-cart-3fa2.
            std::string project = slug(fs::path(root).filename().string());
            if (project.size() > 24) project.resize(24);
            const std::string name = slug(prompt) + "-" + id.substr(0, 4);
            const Experiment made = experiments::capture(workspace, id, "mason/" + name, (home / "worktrees" / (project + "-" + name)).string());
            run_in = made.path;
            branch = made.branch;
            revision = made.revision;
        } catch (...) {
            std::error_code ignored;
            fs::remove_all(place, ignored);
            throw;
        }
    }
    write_json(place / "request.json", {{"id", id}, {"workspace", root}, {"prompt", prompt}, {"endpoint", {{"url", endpoint.url}, {"model", endpoint.model}, {"key", endpoint.key}}},
                                        {"auto", permission == Permission::Auto}, {"permission", permission_key(permission)}, {"created", static_cast<long long>(std::time(nullptr))},
                                        {"createdMs", static_cast<long long>(std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count())},
                                        {"runIn", run_in}, {"branch", branch}, {"revision", revision}, {"schedule", options.schedule}});
    TaskStatus starting;
    starting.state = kRunning;
    starting.detail = "Starting";
    starting.started = std::time(nullptr);
    write_json(place / "status.json", to_json(starting, {}));

    // A child that starts the worker and leaves at once, so the worker belongs to nobody here; the worker then takes
    // its own session, so closing this terminal or app does not reach it.
    const std::string log = (place / "worker.log").string(), home_text = home.string();
    const pid_t child = fork();
    if (child < 0) throw Error("The task could not start.");
    if (child == 0) {
        if (fork() == 0) {
            setsid();
            const int null = open("/dev/null", O_RDONLY);
            const int out = open(log.c_str(), O_WRONLY | O_CREAT | O_APPEND, 0600);
            dup2(null, 0); dup2(out, 1); dup2(out, 2);
            for (int fd = 3; fd < 256; fd++) close(fd);
            execl(program.c_str(), program.c_str(), "task-run", "--id", id.c_str(), "--task-home", home_text.c_str(), static_cast<char*>(nullptr));
            _exit(127);
        }
        _exit(0);
    }
    int ended = 0;
    waitpid(child, &ended, 0);
    return id;
}

std::optional<BackgroundTask> task(const std::string& id, const fs::path& home) {
    const auto value = read_json(folder(id, home) / "request.json");
    if (!value || !value->is_object()) return std::nullopt;
    BackgroundTask found;
    found.id = value->value("id", id);
    found.workspace = value->value("workspace", "");
    found.prompt = value->value("prompt", "");
    if (value->contains("endpoint") && (*value)["endpoint"].is_object()) {
        const json& endpoint = (*value)["endpoint"];
        found.endpoint = ModelEndpoint{endpoint.value("url", ""), endpoint.value("model", ""), endpoint.value("key", "")};
    }
    found.automatic = value->value("auto", false);
    found.permission = value->contains("permission") ? permission_from_key(value->value("permission", "reviewEdits")) : found.automatic ? Permission::Auto : Permission::ReviewEdits;
    found.automatic = found.permission == Permission::Auto;
    found.created = static_cast<std::time_t>(value->value("created", 0LL));
    found.created_ms = value->value("createdMs", static_cast<long long>(found.created) * 1000);
    found.run_in = value->value("runIn", "");
    if (found.run_in.empty()) found.run_in = found.workspace;
    found.branch = value->value("branch", "");
    found.revision = value->value("revision", "");
    found.schedule = value->value("schedule", "");
    return found;
}

TaskStatus status(const std::string& id, const fs::path& home) {
    const auto value = read_json(folder(checked(id), home) / "status.json");
    if (!value || !value->is_object()) throw Error("No task " + id + ".");
    TaskStatus found;
    found.state = value->value("state", "");
    // Runs recorded before these words.
    if (found.state == "Starting") { found.state = kRunning; found.detail = "Starting"; }
    else if (found.state == "Waiting for approval") found.state = kNeedsOk;
    else if (found.state == "Completed") found.state = kDone;
    else if (found.state == "Cancelled") found.state = kStopped;
    if (found.detail.empty()) found.detail = value->value("detail", "");
    found.pid = value->value("pid", 0);
    found.started = static_cast<std::time_t>(value->value("started", 0LL));
    found.session = value->value("session", "");
    found.step = value->value("step", 0);
    found.caught = value->value("caught", 0);
    found.checks_passed = value->value("checksPassed", 0);
    found.checks_total = value->value("checksTotal", 0);
    found.ending = value->value("ending", "");
    found.verdict = value->value("verdict", "");
    if (value->contains("files")) found.files = files_from((*value)["files"]);
    if (value->contains("approval") && (*value)["approval"].is_object()) {
        const json& approval = (*value)["approval"];
        found.approval = TaskApproval{approval.value("id", ""), approval.value("tool", ""), approval.value("title", ""), approval.value("detail", ""), approval.value("subject", "")};
        if (approval.contains("choices") && approval["choices"].is_array()) {
            for (const json& choice : approval["choices"]) {
                if (choice.is_string()) found.approval->choices.push_back(choice.get<std::string>());
            }
        }
    }
    if (found.active() && found.pid > 0 && ::kill(found.pid, 0) != 0 && errno == ESRCH) {
        found.state = kStopped;
        found.detail = "The worker is no longer running and did not finish.";
        found.approval.reset();
    } else if (found.active() && found.pid == 0 && std::time(nullptr) - found.started > 30) {
        found.state = kFailed;
        found.detail = "The worker did not start. See worker.log in the run's folder.";
    }
    return found;
}

std::vector<std::pair<BackgroundTask, TaskStatus>> all(const Workspace* workspace, const fs::path& home) {
    std::vector<std::pair<BackgroundTask, TaskStatus>> found;
    std::error_code ignored;
    const std::string root = workspace ? real(workspace->root()) : "";
    if (!fs::is_directory(home / "background-tasks", ignored)) return found;
    for (const auto& entry : fs::directory_iterator(home / "background-tasks", ignored)) {
        const std::string id = entry.path().filename().string();
        const auto one = task(id, home);
        if (!one || (workspace && one->workspace != root)) continue;
        try {
            found.emplace_back(*one, status(id, home));
        } catch (const std::exception&) {
        }
    }
    std::sort(found.begin(), found.end(), [](const auto& a, const auto& b) { return a.first.created_ms != b.first.created_ms ? a.first.created_ms > b.first.created_ms : a.first.id > b.first.id; });
    return found;
}

std::vector<std::string> tail(const std::string& id, size_t lines, const fs::path& home) {
    const fs::path file = folder(checked(id), home) / "events.jsonl";
    if (!fs::exists(file)) return {};
    std::vector<std::string> all_lines = split(read_file(file), '\n', false);
    if (all_lines.size() > lines) all_lines.erase(all_lines.begin(), all_lines.end() - static_cast<std::ptrdiff_t>(lines));
    return all_lines;
}

void decide(const std::string& id, const std::string& request, bool allow, const fs::path& home, int choice) {
    const TaskStatus found = status(id, home);
    if (found.state != kNeedsOk || !found.approval) throw Error("Task " + id + " is not waiting for your OK.");
    if (found.approval->id != request) throw Error("Task " + id + " is now waiting on a different approval (" + found.approval->id + "). Look at it again.");
    const std::vector<std::string>& choices = found.approval->choices;
    if (!choices.empty()) {
        const int last = static_cast<int>(choices.size()) - 1;
        if (!allow) choice = last;
        if (choice < 0 || choice > last) {
            std::string offered;
            for (size_t i = 0; i < choices.size(); i++) offered += (i ? ", " : "") + std::to_string(i + 1) + " " + choices[i];
            throw Error("This asks for one of its answers: " + offered + ". Give the number after allow.");
        }
        write_json(folder(id, home) / "decision.json", {{"request", request}, {"decision", choice == last ? "deny" : "allow"}, {"choice", choice}});
        return;
    }
    write_json(folder(id, home) / "decision.json", {{"request", request}, {"decision", allow ? "allow" : "deny"}});
}

void cancel(const std::string& id, const fs::path& home) {
    status(id, home);
    std::ofstream(folder(id, home) / "cancel").put('\n');
}

std::vector<ChangedFile> changed_files(const BackgroundTask& task) {
    std::vector<ChangedFile> files;
    if (!task.isolated()) return files;
    std::error_code ignored;
    if (!fs::exists(task.run_in, ignored)) return files;
    const Experiment experiment = experiment_of(task);
    for (const std::string& path : experiments::changed(experiment)) {
        ChangedFile file{path, 0, 0, 0};
        for (const ExperimentHunk& hunk : experiments::hunks(experiment, path)) {
            const auto [added, removed] = experiments::counts(hunk.patch);
            file.added += added;
            file.removed += removed;
            file.hunks++;
        }
        files.push_back(file);
    }
    return files;
}

std::vector<std::string> applied(const std::string& id, const fs::path& home) {
    std::vector<std::string> files;
    if (const auto saved = read_json(folder(checked(id), home) / "applied.json"); saved && saved->is_array()) {
        for (const json& item : *saved) {
            if (item.is_string()) files.push_back(item.get<std::string>());
        }
    }
    return files;
}

bool discarded(const std::string& id, const fs::path& home) {
    std::error_code ignored;
    return fs::exists(folder(checked(id), home) / "discarded", ignored);
}

std::vector<std::string> apply(const std::string& id, const std::vector<std::string>& paths, const fs::path& home) {
    const auto found = task(checked(id), home);
    if (!found) throw Error("No task " + id + ".");
    if (!found->isolated()) throw Error("This run worked in the project folder, so its changes are already there.");
    if (discarded(id, home)) throw Error("This run was discarded; its changes are gone.");
    if (status(id, home).active()) throw Error("This run is still going. Apply its changes when it is done.");
    const Experiment experiment = experiment_of(*found);
    const std::vector<std::string> changed = experiments::changed(experiment);
    std::vector<std::string> wanted = paths.empty() ? changed : paths;
    for (const std::string& path : wanted) {
        if (std::find(changed.begin(), changed.end(), path) == changed.end()) throw Error("The run did not change " + path + ".");
    }
    std::vector<std::string> done = applied(id, home);
    std::vector<std::string> now;
    for (const std::string& path : wanted) {
        try {
            for (const ExperimentHunk& hunk : experiments::hunks(experiment, path)) experiments::apply(experiment, path, hunk.id);
        } catch (const std::exception& error) {
            if (!now.empty()) write_json(folder(id, home) / "applied.json", done);
            throw Error("Applied " + std::to_string(now.size()) + (now.size() == 1 ? " file" : " files") + " before " + path + ", which does not fit the project as it is now: " + error.what());
        }
        now.push_back(path);
        if (std::find(done.begin(), done.end(), path) == done.end()) done.push_back(path);
    }
    write_json(folder(id, home) / "applied.json", done);
    return now;
}

void discard(const std::string& id, const fs::path& home) {
    const auto found = task(checked(id), home);
    if (!found) throw Error("No task " + id + ".");
    if (status(id, home).active()) throw Error("This run is still going. Stop it first.");
    if (found->isolated() && !discarded(id, home)) experiments::discard(experiment_of(*found));
    std::ofstream(folder(id, home) / "discarded").put('\n');
}

void detach() {
    setsid();
    std::signal(SIGHUP, SIG_IGN);
}

int work(const std::string& given, const fs::path& home, ChatModel* model) {
    std::optional<BackgroundTask> spec;
    try {
        spec = task(checked(given), home);
    } catch (const std::exception&) {
    }
    if (!spec) return 1;
    const std::string id = spec->id;
    const fs::path place = folder(id, home);
    std::mutex lock;
    TaskStatus record;
    record.state = kRunning;
    record.pid = static_cast<int>(getpid());
    record.started = std::time(nullptr);
    std::vector<ChangedFile> files;
    auto change = [&](const std::function<void(TaskStatus&)>& body) {
        std::lock_guard<std::mutex> guard(lock);
        body(record);
        write_json(place / "status.json", to_json(record, files));
    };
    change([](TaskStatus&) {});
    auto log = [&](const std::string& type, const json& data) {
        std::lock_guard<std::mutex> guard(lock);
        std::ofstream file(place / "events.jsonl", std::ios::app | std::ios::binary);
        file << json{{"type", type}, {"data", data}, {"at", static_cast<long long>(std::time(nullptr))}}.dump(-1, ' ', false, json::error_handler_t::replace) << "\n";
    };
    const fs::path cancel_file = place / "cancel", decision_file = place / "decision.json";
    const CancelToken cancelling = make_cancel();
    std::atomic<bool> finished{false};
    std::thread watcher([&] {
        while (!finished.load()) {
            std::error_code ignored;
            if (fs::exists(cancel_file, ignored)) { cancelling->store(true); return; }
            std::this_thread::sleep_for(std::chrono::milliseconds(300));
        }
    });
    int code = 1;
    try {
        std::unique_ptr<OpenAIClient> owned;
        if (!model) {
            owned = std::make_unique<OpenAIClient>(spec->endpoint);
            model = owned.get();
            // The model the run needs may not be the one loaded now. It waits for it, and never stops a model the
            // user started: when the user loads it again, or another Mason does, the run goes on.
            for (bool told = false;;) {
                check_cancel(cancelling);
                const auto listed = OpenAIClient::models(spec->endpoint.url, spec->endpoint.key);
                if (!listed || listed->empty() || std::find(listed->begin(), listed->end(), spec->endpoint.model) != listed->end()) break;
                if (!told) {
                    told = true;
                    change([&](TaskStatus& status) { status.state = "Waiting for " + spec->endpoint.model + " to be free"; });
                }
                for (int i = 0; i < 30 && !cancelling->load(); i++) std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
            change([](TaskStatus& status) { status.state = kRunning; });
        }
        // Each model request takes its turn on the GPU; a foreground request goes first.
        gpu_lock::TakingTurns turns(*model, home, true, [&](bool waiting) {
            change([&](TaskStatus& status) {
                if (status.state == kNeedsOk) return;
                status.state = waiting ? kWaitingGpu : kRunning;
            });
        });
        const Workspace workspace(spec->run_in);
        SessionStore store(home);
        Session session = store.create(workspace.root(), spec->permission);
        session.title = "Background: " + spec->title();
        // Listed under the project it was copied from, not under its worktree.
        if (spec->isolated()) session.project = spec->workspace;
        store.save(session);
        change([&](TaskStatus& status) { status.session = session.id; status.detail.clear(); });
        log("task.started", {{"session", session.id}, {"workspace", spec->run_in}, {"branch", spec->branch}, {"mode", permission_key(spec->permission)}});
        Agent agent(store, turns,
                    [&](const ApprovalRequest& request) {
                        TaskApproval approval{new_id().substr(0, 8), request.tool, request.title, utf8_length(request.detail) > 4000 ? utf8_prefix(request.detail, 4000) : request.detail, request.subject, request.choices};
                        change([&](TaskStatus& status) { status.state = kNeedsOk; status.approval = approval; });
                        log("approval.required", {{"id", approval.id}, {"tool", approval.tool}, {"title", approval.title}, {"subject", approval.subject}});
                        bool allowed = false;
                        while (!cancelling->load()) {
                            if (const auto answer = read_json(decision_file); answer && answer->is_object()) {
                                std::error_code ignored;
                                fs::remove(decision_file, ignored);
                                if (answer->value("request", "") == approval.id) {
                                    allowed = answer->value("decision", "") == "allow";
                                    // A question with choices takes the chosen one; anything else is its last (no).
                                    if (!request.choices.empty() && request.chosen) {
                                        const int last = static_cast<int>(request.choices.size()) - 1;
                                        int picked = answer->value("choice", -1);
                                        if (picked < 0 || picked > last || !allowed) picked = last;
                                        *request.chosen = picked;
                                        allowed = picked != last;
                                    }
                                    break;
                                }
                            }
                            std::this_thread::sleep_for(std::chrono::milliseconds(200));
                        }
                        change([](TaskStatus& status) { status.state = kRunning; status.approval.reset(); });
                        log("approval.decided", {{"id", approval.id}, {"allowed", allowed}});
                        return allowed;
                    },
                    [&](const AgentEvent& event) {
                        if (event.kind == AgentEvent::Kind::ActivityStarted) change([](TaskStatus& status) { status.step++; });
                        if (event.kind == AgentEvent::Kind::Caught || event.kind == AgentEvent::Kind::Progress) {
                            change([&](TaskStatus& status) {
                                status.caught = event.progress.caught;
                                status.checks_passed = event.progress.checks_passed;
                                status.checks_total = event.progress.checked ? event.progress.checks_total : 0;
                            });
                        }
                        if (event.kind != AgentEvent::Kind::ActivityFinished) return;
                        log("tool.result", {{"tool", event.activity.tool}, {"subject", event.activity.subject}, {"state", event.activity.state},
                                            {"result", utf8_length(event.activity.result) > 2000 ? utf8_prefix(event.activity.result, 2000) : event.activity.result}});
                    });
        {
            const Preferences chosen = Preferences::load();
            agent.action_limit = Agent::step_limit(chosen.step_limit);
            agent.time_limit = Agent::time_limit_for(chosen.time_limit_minutes);
            agent.prove_changes = chosen.prove_changes;
            agent.unattended = true;
        }
        agent.run(session, spec->prompt, cancelling);
        const bool stopped = cancelling->load();
        const std::string state = stopped ? kStopped : session.state == "Completed" ? kDone : session.state == "Failed" ? kFailed : kStopped;
        std::string verdict;
        for (const Activity& activity : session.activities) {
            if (activity.tool == "visual_check" && !activity.verdict.empty()) verdict = activity.verdict;
        }
        try {
            if (spec->isolated()) files = changed_files(*spec);
            else if (!session.turns.empty()) {
                for (const FileChange& changed : session.turns.back().changes) {
                    const DiffCounts counts = changed.opaque() ? DiffCounts{} : diff_counts(changed.before, changed.deleted() ? "" : changed.after);
                    files.push_back({changed.path, counts.added, counts.removed, 0});
                }
            }
        } catch (const std::exception&) {
        }
        change([&](TaskStatus& status) {
            status.state = state;
            status.detail = session.detail;
            status.approval.reset();
            status.ending = session.ending ? session.ending->code : "";
            status.verdict = verdict;
            status.caught = static_cast<int>(session.turns.empty() ? 0 : session.turns.back().caught.size());
            if (!session.turns.empty() && session.turns.back().checks) {
                status.checks_total = static_cast<int>(session.turns.back().checks->results.size());
                status.checks_passed = static_cast<int>(std::count_if(session.turns.back().checks->results.begin(), session.turns.back().checks->results.end(), [](const DerivedResult& result) { return result.state == "passed"; }));
            }
        });
        log("task.finished", {{"state", state}, {"detail", session.detail}, {"answer", session.turns.empty() ? "" : session.turns.back().answer}});
        code = state == kDone ? 0 : 2;
    } catch (const Cancelled&) {
        change([&](TaskStatus& status) { status.state = kStopped; status.detail = "Stopped before it began."; status.approval.reset(); });
        log("task.finished", {{"state", kStopped}, {"detail", "Stopped before it began."}});
        code = 2;
    } catch (const std::exception& error) {
        const std::string message = error.what();
        change([&](TaskStatus& status) { status.state = kFailed; status.detail = message; status.approval.reset(); });
        log("task.finished", {{"state", kFailed}, {"detail", message}});
    }
    finished.store(true);
    watcher.join();
    return code;
}

std::string progress_words(const TaskStatus& status) {
    std::vector<std::string> parts;
    if (status.step > 0) parts.push_back("step " + std::to_string(status.step));
    parts.push_back("Mason caught " + std::to_string(status.caught));
    if (status.checks_total > 0) parts.push_back(std::to_string(status.checks_passed) + " of " + std::to_string(status.checks_total) + " checks pass");
    return join(parts, " · ");
}

std::string state_line(const BackgroundTask&, const TaskStatus& status) {
    if (status.state == kRunning) return std::string(kRunning) + " · " + progress_words(status);
    if (status.state == kNeedsOk) return std::string(kNeedsOk) + (status.approval ? " · " + clip(status.approval->title, 80) : "");
    if (status.state == kDone) return std::string(kDone) + " · " + plural(static_cast<int>(status.files.size()), "file changed", "files changed") + " · Mason caught " + std::to_string(status.caught);
    if (status.state == kStopped || status.state == kFailed) return status.state + (status.detail.empty() ? "" : " · " + clip(status.detail, 100));
    return status.state;
}

std::string done_line(const BackgroundTask& task, const TaskStatus& status) {
    std::string line = task.isolated() ? "In worktree " + task.branch : "In the project folder";
    line += " · Mason caught " + std::to_string(status.caught);
    if (status.checks_total > 0) line += " · " + std::to_string(status.checks_passed) + " of " + std::to_string(status.checks_total) + " checks pass";
    if (!status.verdict.empty()) line += " · Visual check: " + status.verdict;
    return line;
}

void Watcher::poll(const fs::path& home, const Notify& notify) {
    for (const auto& [task, status] : all(nullptr, home)) {
        const std::string key = status.state + "|" + (status.approval ? status.approval->id : "");
        const auto seen = seen_.find(task.id);
        const bool changed = seen == seen_.end() || seen->second != key;
        seen_[task.id] = key;
        if (!primed_ || !changed || !notify) continue;
        if (status.state == kNeedsOk && status.approval) notify(task.id, task.title() + " needs your OK", status.approval->title);
        else if (status.state == kDone) notify(task.id, task.title() + " is done", done_line(task, status));
    }
    primed_ = true;
}

std::pair<BackgroundTask, TaskStatus> numbered(const std::string& number, const Workspace& workspace, const fs::path& home) {
    const std::string text = trim(number);
    if (text.empty() || text.size() > 4 || text.find_first_not_of("0123456789") != std::string::npos) throw Error("Name the run by its number in /bg's list.");
    const auto mine = all(&workspace, home);
    const size_t at = static_cast<size_t>(std::stoi(text));
    if (at < 1 || at > mine.size()) throw Error("There is no run " + text + " in this project. /bg lists them.");
    return mine[at - 1];
}

namespace {

std::string list_line(size_t number, const BackgroundTask& task, const TaskStatus& status, const fs::path& home) {
    const std::string state = state_line(task, status);
    std::string text = std::to_string(number) + "  " + state + "  ·  " + task.title();
    const std::string n = std::to_string(number);
    if (status.state == kNeedsOk) text += "\n   /bg allow " + n + " or /bg deny " + n;
    else if (status.state == kDone && task.isolated() && !discarded(task.id, home)) {
        const std::vector<std::string> done = applied(task.id, home);
        text += "\n   " + done_line(task, status) + (done.empty() ? "  ·  /bg apply " + n : "  ·  applied " + plural(static_cast<int>(done.size()), "file", "files"));
    } else if (discarded(task.id, home)) text += "\n   discarded";
    return text;
}

std::string open_text(const BackgroundTask& task, const TaskStatus& status, const fs::path& home) {
    std::string text = task.title() + "\n" + state_line(task, status);
    text += "\n" + (task.isolated() ? "In worktree " + task.branch + " at " + task.run_in : std::string("In the project folder ") + task.workspace);
    if (status.approval && !status.approval->detail.empty()) text += "\n" + status.approval->detail;
    for (const std::string& line : tail(task.id, 14, home)) {
        const json object = json::parse(line, nullptr, false);
        if (!object.is_object() || !object.contains("data") || !object["data"].is_object()) continue;
        const json& data = object["data"];
        const std::string type = object.value("type", "");
        if (type == "tool.result") text += "\n  " + data.value("tool", "") + " " + clip(data.value("subject", ""), 80) + "  →  " + data.value("state", "");
        if (type == "task.finished") {
            const std::string answer = data.value("answer", "");
            text += "\n  " + (answer.empty() ? "finished: " + data.value("state", "") : (utf8_length(answer) > 1200 ? utf8_prefix(answer, 1200) : answer));
        }
    }
    if (!status.session.empty()) text += "\nIts session is " + status.session + " (\"Background: " + clip(task.prompt, 40) + "\" in the session list).";
    return text;
}

}  // namespace

std::string bg_command(const std::string& rest, const Workspace& workspace, const std::optional<ModelEndpoint>& endpoint, Permission permission, const std::string& program, const fs::path& home) {
    const std::string trimmed = trim(rest);
    const std::vector<std::string> words = split(trimmed, ' ', false);
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    static const std::set<std::string> verbs = {"allow", "deny", "open", "apply", "discard", "stop"};
    const bool numbered_verb = verbs.count(verb) && words.size() >= 2 && words[1].find_first_not_of("0123456789") == std::string::npos;
    if (verb.empty() || (verb == "list" && words.size() == 1)) {
        const auto mine = all(&workspace, home);
        if (mine.empty()) return "No background runs in this project. /bg REQUEST starts one.";
        std::string text;
        for (size_t i = 0; i < mine.size() && i < 20; i++) text += (i ? "\n" : "") + list_line(i + 1, mine[i].first, mine[i].second, home);
        return text;
    }
    if (verb == "help" && words.size() == 1) return kBgUsage;
    if (numbered_verb) {
        const auto [run, state] = numbered(words[1], workspace, home);
        const std::string n = words[1];
        if (verb == "allow" || verb == "deny") {
            if (state.state != kNeedsOk || !state.approval) throw Error("Run " + n + " is not waiting for your OK.");
            const int choice = words.size() >= 3 && words[2].find_first_not_of("0123456789") == std::string::npos && words[2].size() < 4 ? std::stoi(words[2]) - 1 : -1;
            decide(run.id, state.approval->id, verb == "allow", home, choice);
            return (verb == "allow" ? "Allowed: " : "Denied: ") + state.approval->title;
        }
        if (verb == "open") return open_text(run, state, home);
        if (verb == "stop") {
            if (!state.active()) return "Run " + n + " is not going; it is " + to_lower(state.state) + ".";
            cancel(run.id, home);
            return "Asked " + run.title() + " to stop.";
        }
        if (verb == "discard") {
            if (state.active()) throw Error("Run " + n + " is still going. Stop it first with /bg stop " + n + ".");
            if (discarded(run.id, home)) return run.title() + " was already discarded.";
            if (!run.isolated()) {
                discard(run.id, home);
                return "Removed " + run.title() + " from the list. It worked in the project folder, so its changes stay.";
            }
            if (words.size() < 3 || to_lower(words[2]) != "confirm") {
                return "Discard " + run.title() + "? This removes its worktree " + run.run_in + " and the branch " + run.branch + ", and any changes not applied. /bg discard " + n + " confirm does it.";
            }
            discard(run.id, home);
            return "Discarded " + run.title() + ": removed its worktree and the branch " + run.branch + ".";
        }
        // apply
        if (state.active()) throw Error("Run " + n + " is still going. Apply its changes when it is done.");
        if (!run.isolated()) return run.title() + " worked in the project folder, so its changes are already there.";
        if (discarded(run.id, home)) throw Error(run.title() + " was discarded; its changes are gone.");
        const std::vector<ChangedFile> files = changed_files(run);
        if (files.empty()) return run.title() + " changed nothing in its worktree.";
        if (words.size() < 3) {
            std::string text = run.title() + " changed " + plural(static_cast<int>(files.size()), "file", "files") + " in worktree " + run.branch + ":";
            for (size_t i = 0; i < files.size(); i++) {
                text += "\n  " + std::to_string(i + 1) + "  " + files[i].path + "  +" + std::to_string(files[i].added) + " −" + std::to_string(files[i].removed) + " · " + plural(files[i].hunks, "hunk", "hunks");
            }
            return text + "\n/bg apply " + n + " all copies every file into the project; /bg apply " + n + " 1,3 copies the ones you choose.";
        }
        std::vector<std::string> paths;
        const std::string choice = trim(trimmed.substr(trimmed.find(words[1]) + words[1].size()));
        if (to_lower(choice) != "all") {
            for (const int number : chosen_numbers(choice, files.size())) paths.push_back(files[static_cast<size_t>(number - 1)].path);
        } else {
            for (const ChangedFile& file : files) paths.push_back(file.path);
        }
        const std::vector<std::string> done = apply(run.id, paths, home);
        return "Applied " + plural(static_cast<int>(done.size()), "file", "files") + " to this project: " + join(done, ", ") + ".";
    }
    // Anything else is a request to run in the background.
    std::string request = trimmed;
    std::string git;
    if (verb == "--here" || verb == "--init") {
        git = verb.substr(2);
        request = trim(trimmed.substr(words[0].size()));
    }
    return start_command(request, git, workspace, endpoint, permission, program, home);
}

std::string start_command(const std::string& request, const std::string& git, const Workspace& workspace, const std::optional<ModelEndpoint>& endpoint, Permission permission, const std::string& program, const fs::path& home) {
    if (!endpoint) throw Error("Choose a model first; a background run uses the one this session uses.");
    StartOptions options;
    options.here = git == "here";
    if (git == "init") initialise_repository(workspace);
    const bool no_git = !has_repository(workspace);
    if (!options.here && no_git && runs_here(workspace, home)) options.here = true;
    const std::string id = start(program, workspace, request, *endpoint, permission, home, options);
    const auto made = task(id, home);
    const std::string title = made ? made->title() : request;
    if (made && made->isolated()) {
        return "Started in the background: " + title + ". It works in its own copy of the project (worktree " + made->run_in + ", branch " + made->branch +
               "). /bg lists it; you review and apply its changes when it's done.";
    }
    return "Started in the background: " + title + ". " + (no_git ? std::string(kNoGitWarning) + "." : std::string("It works in the project folder itself.")) + " /bg lists it.";
}

std::string command(const std::string& rest, const Workspace& workspace, const std::optional<ModelEndpoint>& endpoint, bool automatic, const std::string& program, const fs::path& home) {
    const std::string trimmed = trim(rest);
    const size_t space = trimmed.find(' ');
    const std::string verb = to_lower(trimmed.substr(0, space));
    const std::string argument = space == std::string::npos ? "" : trim(trimmed.substr(space + 1));
    if (verb.empty() || verb == "list") {
        const auto mine = all(&workspace, home);
        if (mine.empty()) return "No background tasks in this project. /task start REQUEST runs one.";
        std::string text;
        for (size_t i = 0; i < mine.size() && i < 20; i++) text += (i ? "\n" : "") + summary(mine[i].first, mine[i].second);
        return text;
    }
    if (verb == "start") {
        if (!endpoint) throw Error("Choose a model first; a background task uses the one this session uses.");
        StartOptions options;
        options.here = !has_repository(workspace);
        const std::string id = start(program, workspace, argument, *endpoint, automatic ? Permission::Auto : Permission::ReviewEdits, home, options);
        const auto made = task(id, home);
        return "Started task " + id + " in the background" + (automatic ? ", at Auto." : " at Ask before changes; it will wait for /task allow before each edit and command.") +
               (made && made->isolated() ? " It works in worktree " + made->run_in + " (branch " + made->branch + ")." : " " + std::string(kNoGitWarning) + ".") + " /task show " + id + " follows it.";
    }
    if (verb == "show") {
        const TaskStatus state = status(argument, home);
        const auto one = task(argument, home);
        if (!one) throw Error("No task " + argument + ".");
        std::string text = summary(*one, state);
        if (state.approval && !state.approval->detail.empty()) text += "\n" + state.approval->detail;
        for (const std::string& line : tail(argument, 12, home)) {
            const json object = json::parse(line, nullptr, false);
            if (!object.is_object() || !object.contains("data") || !object["data"].is_object()) continue;
            const json& data = object["data"];
            const std::string type = object.value("type", "");
            if (type == "tool.result") text += "\n  " + data.value("tool", "") + " " + data.value("subject", "") + "  →  " + data.value("state", "");
            if (type == "task.finished") {
                const std::string answer = data.value("answer", "");
                text += "\n  " + (answer.empty() ? "finished: " + data.value("state", "") : (utf8_length(answer) > 1200 ? utf8_prefix(answer, 1200) : answer));
            }
        }
        if (!state.session.empty() && !state.active()) text += "\nIts session is " + state.session + "; /resume shows it in that project.";
        return text;
    }
    if (verb == "allow" || verb == "deny") {
        const std::vector<std::string> parts = split(argument, ' ', false);
        const std::string task = parts.empty() ? argument : parts[0];
        const TaskStatus state = status(task, home);
        if (!state.approval) throw Error("Task " + task + " is not waiting for your OK.");
        const int choice = parts.size() >= 2 && parts[1].find_first_not_of("0123456789") == std::string::npos && parts[1].size() < 4 ? std::stoi(parts[1]) - 1 : -1;
        decide(task, state.approval->id, verb == "allow", home, choice);
        return (verb == "allow" ? "Allowed: " : "Denied: ") + state.approval->title;
    }
    if (verb == "cancel") {
        cancel(argument, home);
        return "Asked task " + argument + " to stop.";
    }
    return kUsage;
}

int active_count(const std::vector<std::pair<BackgroundTask, TaskStatus>>& tasks) {
    int count = 0;
    for (const auto& item : tasks) {
        if (item.second.active()) count++;
    }
    return count;
}

std::string chip_label(int active) { return active > 0 ? std::to_string(active) + " background" : ""; }

}  // namespace background
}  // namespace mason
