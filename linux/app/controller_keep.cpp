// Keeping and undoing what Mason changed, and "When Mason changes files" (docs/design/thread-first.md §4–5).
// The engine work is mason::keep; this applies it to the session in view, saves it and tells the window.
#include "controller.hpp"

#include <algorithm>
#include <functional>

namespace mason::app {

namespace {
fs::path home_or_default(const fs::path& home) { return home.empty() ? data_home() : home; }
}  // namespace

mason::keep::Mode Controller::changes_mode() const {
    const Session* current = session();
    return current ? mason::keep::mode_of(*current, home_or_default(home())) : keep_defaults().mode;
}

bool Controller::review_when_done() const {
    const Session* current = session();
    return current ? access_tools::review_when_done(*current, home_or_default(home())) : keep_defaults().mode != mason::keep::Mode::Keep;
}

void Controller::set_review_when_done(bool on) {
    const Session* current = session();
    if (!current || running) return;
    Session updated = *current;
    access_tools::set_review_when_done(updated, on);
    keep(updated);
}

bool Controller::commit_after_run() const {
    const Session* current = session();
    return current ? mason::keep::commits(*current, home_or_default(home())) : keep_defaults().commit;
}

mason::keep::Defaults Controller::keep_defaults() const { return mason::keep::defaults(home_or_default(home())); }

void Controller::set_keep_defaults(const mason::keep::Defaults& chosen) {
    try {
        mason::keep::save_defaults(home_or_default(home()), chosen);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::set_changes_mode(mason::keep::Mode mode) {
    const Session* current = session();
    if (!current || running) return;
    Session updated = *current;
    mason::keep::set_mode(updated, mode);
    keep(updated);
}

void Controller::set_commit_after_run(bool on) {
    const Session* current = session();
    if (!current || running) return;
    Session updated = *current;
    updated.commit_after_run = on;
    keep(updated);
}

std::vector<mason::keep::File> Controller::changed_files() const { return changed_files(""); }

std::vector<mason::keep::File> Controller::changed_files(const std::string& turn_id) const {
    const Session* current = session();
    if (!current) return {};
    // Reading the stored versions and diffing them is slow, so the answer is kept until the changes or decisions move.
    const std::string key = current->id + "|" + turn_id;
    // Every change to a session in view goes through replace(), which counts it: no file bodies are hashed here.
    const std::string print = current->id + "|" + std::to_string(session_version(current->id));
    auto found = files_cache_.find(key);
    if (found != files_cache_.end() && found->second.first == print) return found->second.second;
    std::vector<mason::keep::File> files = turn_id.empty() ? mason::keep::files(*current, home_or_default(home())) : mason::keep::files_of(*current, home_or_default(home()), turn_id);
    if (files_cache_.size() > 64) files_cache_.clear();
    files_cache_[key] = {print, files};
    return files;
}

bool Controller::has_review(const Session& item) const {
    if (running && item.id == running_session) return false;
    return mason::keep::has_review(item, home_or_default(home()));
}

std::optional<bool> Controller::review_known(const Session& item) {
    const std::string key = std::to_string(item.turn_count()) + "|" + std::to_string(item.decisions.size()) + "|" + item.state + "|" + item.updated;
    const auto cached = review_cache_.find(item.id);
    if (cached != review_cache_.end() && cached->second.first == key) return cached->second.second;
    const std::optional<bool> last = cached == review_cache_.end() ? std::nullopt : std::optional<bool>(cached->second.second);
    if (const auto asked = review_asked_.find(item.id); asked != review_asked_.end() && asked->second == key) return last;
    review_asked_[item.id] = key;
    const std::shared_ptr<ReviewWork> work = review_work_;
    {
        std::lock_guard<std::mutex> guard(work->lock);
        work->jobs.emplace_back(key, item.id, item.partial ? std::nullopt : std::optional<Session>(item));
        if (work->running) return last;
        work->running = true;
    }
    // The last worker has said it is done; it is joined before the next starts, and ~Controller joins the current one.
    if (review_thread_.joinable()) review_thread_.join();
    const fs::path home = home_or_default(this->home());
    review_thread_ = std::thread([this, work, home, alive = alive_] {
        while (true) {
            std::tuple<std::string, std::string, std::optional<Session>> job;
            {
                std::lock_guard<std::mutex> taken(work->lock);
                if (work->jobs.empty() || !*alive) {
                    work->running = false;
                    return;
                }
                job = std::move(work->jobs.front());
                work->jobs.pop_front();
            }
            auto& [key, id, whole] = job;
            bool review = false;
            try {
                if (!whole) {
                    SessionStore::flush();
                    whole = session_from_json(json::parse(read_file(home / "sessions" / (id + ".json"))));
                }
                review = mason::keep::has_review(*whole, home);
            } catch (const std::exception&) {
            }
            if (!*alive) return;
            post([this, alive, id = id, key = key, review] {
                if (!*alive) return;
                review_cache_[id] = {key, review};
                if (const auto asked = review_asked_.find(id); asked != review_asked_.end() && asked->second == key) review_asked_.erase(asked);
            });
        }
    });
    return last;
}

namespace {
/// Runs one keep or undo operation on a copy of the session in view, then saves it and says what happened.
template <typename Operation>
void apply(Controller& controller, const Session* current, bool running, Operation operation, const std::function<void(Session&)>& keep, const std::function<void(const std::string&)>& say, bool restored,
           std::chrono::steady_clock::time_point& restored_at) {
    if (!current) return;
    if (running) {
        say("Wait for the run to finish, then keep or undo its changes.");
        return;
    }
    Session updated = *current;
    try {
        const mason::keep::Outcome outcome = operation(updated);
        if (restored && !outcome.done.empty()) restored_at = std::chrono::steady_clock::now();
        keep(updated);
        if (!outcome.message.empty()) say(outcome.message);
    } catch (const std::exception& error) {
        say(error.what());
    }
    (void)controller;
}
}  // namespace

void Controller::keep_file(const std::string& path) {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::keep_file(s, where, path); }, [this](Session& s) { keep(s); }, [](const std::string&) {}, false, restored_at);
}

void Controller::keep_all() {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::keep_all(s, where); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, false, restored_at);
}

void Controller::undo_file(const std::string& path) {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::undo_file(s, where, path); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, true, restored_at);
}

void Controller::undo_all() {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::undo_all(s, where); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, true, restored_at);
}

void Controller::undo_part(const std::string& path, size_t hunk) {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::undo_part(s, where, path, hunk); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, true, restored_at);
}

void Controller::undo_run(const std::string& turn_id) {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::undo_run(s, where, turn_id); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, true, restored_at);
}

void Controller::keep_these(const std::vector<std::string>& paths) {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::keep_these(s, where, paths); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, false, restored_at);
}

void Controller::undo_these(const std::vector<std::string>& paths) {
    const fs::path where = home_or_default(home());
    apply(*this, session(), running, [&](Session& s) { return mason::keep::undo_these(s, where, paths); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, true, restored_at);
}

std::optional<std::string> Controller::rewind(const std::string& turn_id, mason::keep::Rewind what) {
    const Session* current = session();
    if (!current) return std::nullopt;
    if (running) {
        notice.emit("Stop the run first, then rewind.");
        return std::nullopt;
    }
    size_t index = current->turns.size();
    for (size_t i = 0; i < current->turns.size(); ++i) {
        if (current->turns[i].id == turn_id) index = i;
    }
    if (index == current->turns.size()) return std::nullopt;
    const std::string request = current->turns[index].request;
    const fs::path where = home_or_default(home());
    bool done = false;
    apply(*this, current, running, [&](Session& s) { done = true; return mason::keep::rewind(s, where, index, what); }, [this](Session& s) { keep(s); }, [this](const std::string& said) { notice.emit(said); }, what != mason::keep::Rewind::Conversation, restored_at);
    if (!done) return std::nullopt;
    return request;
}

void Controller::looks_right(const std::string& turn_id, const std::string& item) {
    const Session* current = session();
    if (!current) return;
    Session updated = *current;
    for (Turn& turn : updated.turns) {
        if (turn.id == turn_id && std::find(turn.looked_right.begin(), turn.looked_right.end(), item) == turn.looked_right.end()) turn.looked_right.push_back(item);
    }
    keep(updated);
}

void Controller::rename_session(const std::string& id, const std::string& title) {
    const std::string name = trim(title);
    if (name.empty()) return;
    for (const Session& item : sessions_) {
        if (item.id != id) continue;
        Session updated = item;
        updated.title = utf8_prefix(name, 120);
        keep(updated);
        return;
    }
}

}  // namespace mason::app
