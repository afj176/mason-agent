#include "search_settings.hpp"
#include "engine_devices.hpp"
#include "model_needs.hpp"
#include "web.hpp"

#include <cstdlib>
#include <iostream>
#include "abilities.hpp"
#include "sandbox.hpp"
#include "generation.hpp"
#include "notes.hpp"
#include "language.hpp"
#include "controller.hpp"
#include "discover_state.hpp"
#include "documents.hpp"
#include "background.hpp"
#include "background_command.hpp"
#include "gpu_lock.hpp"
#include "helpers.hpp"
#include "bundles.hpp"
#include "mcp_environment.hpp"
#include "delivery.hpp"
#include "experiments.hpp"
#include "network.hpp"
#include "policy.hpp"
#include "access.hpp"
#include "updates.hpp"
#include "step_out.hpp"
#include "session_lock.hpp"
#include "visible.hpp"
#include "trust.hpp"
#include "project_command.hpp"

#include <gio/gio.h>
#include <fstream>
#include <set>

#include <algorithm>
#include <cctype>
#include <chrono>

namespace mason::app {

namespace {
constexpr const char* kStillGoing = "This run is still going in the background. Watch it here, or stop it first in Settings › Background.";
constexpr const char* kOpenThere = "This session is open in another Mason. Close it there before you delete it.";
}  // namespace

Controller::Controller() {
    dispatcher_.connect(sigc::mem_fun(*this, &Controller::drain));
    try {
        // Before anything is added: the projects Mason knows now are the ones trusted without asking.
        trust::first_start(data_home());
        store_ = std::make_unique<SessionStore>();
        // The list from the session index: each session is read whole when it is opened (session()).
        sessions_ = store_->listing();
        // The newest one that can be read is shown first.
        for (size_t left = sessions_.size(); left > 0 && !sessions_.empty() && !readable(sessions_.front().id); left--) {
        }
        if (!sessions_.empty()) selection = sessions_.front().id;
        open_ = std::make_unique<OpenSessions>(*store_);
        look_at_session(false);
        // Connected before the window is, so what it draws is already opened.
        changed.connect([this] { if (selection != looked_at_) look_at_session(false); });
    } catch (const std::exception& error) {
        const std::string message = error.what();
        post([this, message] { notice.emit("Mason could not open its data folder: " + message); });
    }
    try {
        chat_store_ = std::make_unique<ChatStore>();
        chats_ = chat_store_->all();
        if (!chats_.empty()) chat_selection = chats_.front().id;
    } catch (const std::exception&) {
        // Chat stays empty when its folder cannot be opened; the coding sessions are unaffected.
    }
    if (store_) {
        std::set<std::string> boxes;
        for (const Session& item : sessions_) boxes.insert(item.id);
        for (const ChatConversation& item : chats_) boxes.insert(message_box::of_chat(item.id));
        try {
            drafts = message_box::load(store_->home() / "drafts.json", boxes);
        } catch (const std::exception&) {
            // It can't be opened. The boxes start empty.
        }
        drafts_saved_ = message_box::saved(drafts, held);
    }
    runtime_path = llama::find();
    refresh_downloads();
    start_remembered();
    refresh_models(true);
    // Scheduled requests are checked shortly after launch and then every minute while the app is open.
    Glib::signal_timeout().connect_seconds_once([this] { run_due_schedules(); }, 8);
    schedule_timer_ = Glib::signal_timeout().connect_seconds([this] { run_due_schedules(); return true; }, 60);
    // The download of a release that is installed by now has no more use.
    if (store_) updates::prune(store_->home());
    check_updates();
    check_runtime();
}

Controller::~Controller() {
    *alive_ = false;
    keep_drafts();
    if (discover_) discover_->stop();
    // The design watchers stop before anything they post to goes.
    design_states_.clear();
    if (review_thread_.joinable()) review_thread_.join();
    SessionStore::flush();  // every save is on disk before Mason closes
    if (update_cancel_ && update.stage == UpdateStage::Downloading) update_cancel_->store(true);
    if (update_thread_.joinable()) update_thread_.join();
    update_wait_.disconnect();
    runtime_timer_.disconnect();
    if (run_cancel_) run_cancel_->store(true);
    for (Task* task : {&engine_task_, &load_task_, &adopt_task_, &hub_task_, &header_task_, &defaults_task_, &download_task_, &newer_task_, &get_newer_task_}) {
        if (task->cancel) task->cancel->store(true);
    }
    if (chat_cancel_) chat_cancel_->store(true);
    if (schedule_cancel_) schedule_cancel_->store(true);
    schedule_timer_.disconnect();
    if (plan_cancel_) plan_cancel_->store(true);
    if (speed_thread_.joinable()) speed_thread_.join();
    if (run_thread_.joinable()) run_thread_.join();
    if (plan_thread_.joinable()) plan_thread_.join();
    for (Task* task : {&engine_task_, &load_task_, &adopt_task_, &hub_task_, &header_task_, &defaults_task_, &download_task_, &newer_task_, &get_newer_task_}) {
        if (task->thread.joinable()) task->thread.join();
    }
    discover_.reset();
    if (scan_cancel_) scan_cancel_->store(true);
    if (scan_thread_.joinable()) scan_thread_.join();
    if (needs_cancel_) needs_cancel_->store(true);
    if (needs_thread_.joinable()) needs_thread_.join();
    if (chat_thread_.joinable()) chat_thread_.join();
    if (schedule_thread_.joinable()) schedule_thread_.join();
    if (mcp_thread_.joinable()) mcp_thread_.join();
    loaded_.clear();
    // Every thread that saves has ended: another mason can open the sessions now.
    if (store_) store_->leave();
    // When I quit: the verified update installs as Mason closes, and Mason is not reopened.
    if (update.on_quit && update.stage == UpdateStage::Ready) install_update(false);
}

void Controller::post(std::function<void()> work, bool state) {
    {
        std::lock_guard<std::mutex> guard(queue_lock_);
        queue_.emplace_back(std::move(work), state);
    }
    dispatcher_.emit();
}

void Controller::drain() {
    bool state = false;
    while (true) {
        std::pair<std::function<void()>, bool> work;
        {
            std::lock_guard<std::mutex> guard(queue_lock_);
            if (queue_.empty()) break;
            work = std::move(queue_.front());
            queue_.pop_front();
        }
        work.first();
        state = state || work.second;
    }
    if (state) changed.emit();
}

void Controller::feed(bool chat, AgentEvent event) {
    {
        std::lock_guard<std::mutex> guard(feed_lock_);
        feed_.push_back({chat, std::move(event)});
        if (feed_posted_) return;
        feed_posted_ = true;
    }
    post([this] { flush_feed(); }, false);
}

void Controller::flush_feed() {
    std::vector<FeedEntry> taken;
    {
        std::lock_guard<std::mutex> guard(feed_lock_);
        taken.swap(feed_);
        feed_posted_ = false;
    }
    bool state = false;
    for (FeedEntry& entry : taken) {
        const AgentEvent& event = entry.event;
        if (entry.chat) {
            switch (event.kind) {
                case AgentEvent::Kind::ActivityStarted:
                case AgentEvent::Kind::ActivityFinished: {
                    const auto found = std::find_if(chat_steps.begin(), chat_steps.end(), [&](const Activity& item) { return item.id == event.activity.id; });
                    if (found != chat_steps.end()) *found = event.activity;
                    else chat_steps.push_back(event.activity);
                    break;
                }
                default: break;
            }
            chat_turn.apply(event);
            continue;
        }
        if (!running) continue;
        switch (event.kind) {
            case AgentEvent::Kind::ActivityStarted:
                live_activities.push_back(event.activity);
                state = true;
                break;
            case AgentEvent::Kind::ActivityFinished:
            case AgentEvent::Kind::Helper:
                for (Activity& item : live_activities) {
                    if (item.id == event.activity.id) item = event.activity;
                }
                if (event.kind == AgentEvent::Kind::Helper) {
                    // The helper's card is on its delegate_task call; its live step shows in the activity line.
                    if (const auto card = helpers::Card::from_text(event.activity.helper); card && card->running) live.set_phrase(helpers::title(*card) + " · step " + std::to_string(std::max(1, card->step)));
                }
                state = true;
                break;
            case AgentEvent::Kind::Caught: live_caught.push_back(event.caught); state = true; break;
            case AgentEvent::Kind::Computer:
                computer_app = event.text;
                computer_changed.emit(computer_app);
                break;
            case AgentEvent::Kind::Progress: live_progress = event.progress; break;
            case AgentEvent::Kind::Steered: {
                // A steering message joined the running request: it shows under the request, which keeps running.
                for (Session& item : sessions_) {
                    if (item.turns.empty() || item.turns.back().id != live_turn_id) continue;
                    item.turns.back().steering.push_back(event.text);
                    session_versions_[item.id]++;
                }
                // The model has it now: its caption goes.
                waiting_steers.apply(event);
                waiting_follow_ups = std::max(0, waiting_follow_ups - 1);
                state = true;
                break;
            }
            case AgentEvent::Kind::FollowUp: {
                // The previous request is finished: show it as it ended, and the follow-up as the request now running.
                Session shown = store_->with_changes(*event.session);
                Turn turn;
                turn.request = event.text;
                turn.first_activity = shown.activities.size();
                live_turn_id = turn.id;
                shown.turns.push_back(std::move(turn));
                shown.state = "Running";
                replace(shown);
                live_activities.clear();
                live_caught.clear();
                // A steer the model was not given before the run ended is this next request: its caption goes.
                waiting_steers.apply(event);
                waiting_follow_ups = std::max(0, waiting_follow_ups - 1);
                state = true;
                break;
            }
            default: break;
        }
        live.apply(event);
    }
    stream_changed.emit();
    if (state) changed.emit();
}

// ---- sessions --------------------------------------------------------------------------------------------------

const Session* Controller::session() const {
    for (Session& item : sessions_) {
        if (item.id != selection) continue;
        if (Session* full = whole(item.id)) return full;
        return &item;
    }
    return nullptr;
}

Session* Controller::whole(const std::string& id) const {
    for (Session& item : sessions_) {
        if (item.id != id) continue;
        // A session listed from the index is read whole before anything copies it to change, save or export it.
        if (item.partial && store_) {
            if (std::optional<Session> full = store_->load(item.id)) item = std::move(*full);
        }
        return item.partial ? nullptr : &item;
    }
    return nullptr;
}

void Controller::look_at_session(bool say) {
    if (!open_) return;
    looked_at_ = selection;
    const OpenSessions::View view = open_->show(selection, running ? running_session : "");
    if (view.changed) replace(*view.changed);
    const std::string before = elsewhere;
    elsewhere = !view.elsewhere ? "" : works_in_background(selection) ? kStillGoing : session_lock::kReading;
    if (say && (view.changed || elsewhere != before)) changed.emit();
}

bool Controller::works_in_background(const std::string& id) const { return store_ && background::works_on(id, store_->home()); }

bool Controller::claim(const std::string& id) {
    std::optional<Session> changed_there;
    if (!open_ || !open_->claim(id, changed_there)) {
        notice.emit(session_lock::kReading);
        return false;
    }
    if (changed_there) replace(*changed_there);
    return true;
}

const Session* Controller::editable() {
    const Session* current = session();
    return current && claim(current->id) ? session() : nullptr;
}

void Controller::relist() {
    // The store lists summaries; a session already read whole here stays whole unless the list has a newer save.
    std::vector<Session> listed = store_->listing();
    for (Session& item : listed) {
        if (!item.partial) continue;
        const auto had = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& each) { return each.id == item.id; });
        if (had != sessions_.end() && !had->partial && had->updated >= item.updated) item = *had;
    }
    sessions_ = std::move(listed);
    sessions_epoch_++;
}

std::vector<std::string> Controller::projects() const {
    std::vector<std::string> seen;
    for (const Session& item : sessions_) {
        if (std::find(seen.begin(), seen.end(), item.listed_under()) == seen.end()) seen.push_back(item.listed_under());
    }
    return seen;
}

void Controller::replace(const Session& session) {
    session_versions_[session.id]++;
    auto existing = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& item) { return item.id == session.id; });
    if (existing != sessions_.end()) *existing = session;
    else sessions_.insert(sessions_.begin(), session);
}

void Controller::fork_session(const std::string& turn_id, bool restore_files) {
    // Putting files back changes this session too; without it only its copy is new.
    const Session* current = restore_files ? editable() : session();
    if (!current || !store_ || running) return;
    try {
        Session source = *current;
        size_t index = source.turns.size();
        for (size_t i = 0; i < source.turns.size(); i++) {
            if (source.turns[i].id == turn_id) index = i;
        }
        const SessionFork made = transfer::fork(source, *store_, index, restore_files);
        replace(source);
        replace(made.session);
        selection = made.session.id;
        drafts.put_back(made.session.id, {made.request});
        if (restore_files) restored_at = std::chrono::steady_clock::now();
        notice.emit(made.session.detail);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

std::string Controller::thinking(bool in_chat) const {
    if (in_chat) return chat() ? chat()->reasoning : "";
    return session() ? session()->reasoning : "";
}

void Controller::set_thinking(const std::string& choice, bool in_chat) {
    const std::optional<std::string> level = thinking::parse(choice);
    if (!level) {
        notice.emit(thinking::kUsage);
        return;
    }
    if (*level == thinking(in_chat)) return;
    if (in_chat) {
        if (const ChatConversation* current = chat()) configure_chat(*level, current->max_tokens, current->reference);
        return;
    }
    const Session* current = session();
    if (!current || !store_) return;
    if (running) {
        notice.emit("Thinking can change when the running request ends.");
        return;
    }
    if (!(current = editable())) return;
    Session updated = *current;
    updated.reasoning = *level;
    keep(updated);
}

const std::vector<std::string>& Controller::project_files() {
    const Session* current = session();
    return files_of(current ? current->workspace : "");
}

const std::vector<std::string>& Controller::files_of(const std::string& root) {
    const auto now = std::chrono::steady_clock::now();
    if (root != project_files_root_ || now - project_files_read_ > std::chrono::seconds(5)) {
        project_files_root_ = root;
        project_files_read_ = now;
        project_files_.clear();
        if (!root.empty()) {
            try {
                project_files_ = Workspace(root).files(".", 2000).paths;
            } catch (const std::exception&) {
            }
        }
    }
    return project_files_;
}

mason::file_mentions::Marks Controller::file_marks() {
    const Session* current = session();
    if (!current) return {};
    std::vector<std::string> undone;
    for (const mason::keep::File& file : changed_files()) {
        if (file.state == "undone") undone.push_back(file.path);
    }
    return mason::file_mentions::marks(*current, undone);
}

void Controller::remove_reference(const std::string& path) {
    const Session* current = editable();
    if (!current || !store_ || running) return;
    Session updated = *current;
    const auto found = std::find(updated.references.begin(), updated.references.end(), path);
    if (found == updated.references.end()) return;
    updated.references.erase(found);
    keep(updated);
}

void Controller::fork_into_worktree(const std::string& name) {
    const Session* current = session();
    if (!current || !store_ || running) return;
    try {
        const std::string slug = trim(name);
        if (slug.empty() || slug.size() > 49 || !std::isalnum(static_cast<unsigned char>(slug[0])) ||
            std::any_of(slug.begin(), slug.end(), [](char c) { return !std::isalnum(static_cast<unsigned char>(c)) && c != '-' && c != '_'; })) {
            throw Error("Use a short task name with letters, digits, hyphens or underscores.");
        }
        const Experiment made = experiments::fork(Workspace(current->workspace), slug, store_->home());
        // Full access belongs to the session: a fork starts at Ask before changes instead (docs/design/access.md).
        Session fork = store_->create(made.path, current->permission == Permission::FullAccess ? Permission::ReviewEdits : current->permission);
        fork.ask_only = current->ask_only;
        fork.network = current->network;
        fork.reasoning = current->reasoning;
        fork.messages = current->messages;
        fork.earlier = current->earlier;
        fork.pending_note = current->pending_note;
        for (const Turn& turn : current->turns) {
            if (turn.undone) continue;
            Turn copied;
            copied.request = turn.request;
            copied.answer = turn.answer;
            copied.started = turn.started;
            copied.finished = turn.finished;
            copied.notes = turn.notes;
            copied.first_activity = 0;
            copied.first_message = turn.first_message;
            fork.turns.push_back(std::move(copied));
        }
        fork.title = slug;
        store_->save(fork);
        replace(fork);
        selection = fork.id;
        notice.emit("Continuing in " + made.path + " on " + made.branch + ".");
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::export_session(const std::string& id, const std::string& path, bool sanitize) {
    const Session* found = whole(id);
    if (!found) return;
    try {
        write_file_atomic(path, transfer::export_session(*found, sanitize));
        notice.emit(std::string("Saved ") + (sanitize ? "a sanitized copy of " : "") + "the session to " + path);
    } catch (const std::exception& error) {
        notice.emit(std::string("The session could not be saved: ") + error.what());
    }
}

void Controller::import_session(const std::string& path, const std::string& workspace) {
    if (!store_) return;
    try {
        const Session imported = transfer::import_session(read_file(path), *store_, workspace);
        replace(imported);
        selection = imported.id;
        notice.emit(imported.detail);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

computer::Settings Controller::computer_settings() const { return computer::Settings::load((home().empty() ? data_home() : home())); }

void Controller::set_computer_enabled(bool on) {
    try {
        computer::Settings settings = computer_settings();
        settings.enabled = on;
        settings.save((home().empty() ? data_home() : home()));
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::set_show_hidden_after(bool on) {
    try {
        computer::Settings settings = computer_settings();
        settings.show_hidden_after = on;
        settings.save((home().empty() ? data_home() : home()));
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::forget_computer_app(const std::string& id, bool denied) {
    try {
        computer::Settings settings = computer_settings();
        auto& list = denied ? settings.denied : settings.always_allowed;
        list.erase(std::remove_if(list.begin(), list.end(), [&](const computer::Settings::Entry& entry) { return entry.id == id; }), list.end());
        settings.save((home().empty() ? data_home() : home()));
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::retry_save(const std::string& id) {
    // Look up the latest copy. A notification may outlive the run or a switch to another session.
    if (running && running_session == id) return;
    if (Session* current = whole(id)) {
        try {
            store_->save(*current);
            SessionStore::flush();
            const auto failure = store_->take_write_error(id);
            if (!failure.empty()) save_failed.emit(id, failure);
            else notice.emit("Session saved.");
        } catch (const std::exception& error) {
            save_failed.emit(id, error.what());
        }
    }
}

void Controller::keep(Session& session) {
    try {
        // A run works on a copy of its own and saves that one: what the user changes meanwhile has to be in it too.
        const auto shown = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& item) { return item.id == session.id; });
        if (running && session.id == running_session && shown != sessions_.end()) store_->change_during_run(*shown, session);
        else store_->save(session);
        // A write of this session that failed in the background is said now; the newest copy is kept for the next.
        if (const std::string failed = store_->take_write_error(session.id); !failed.empty()) notice.emit(failed);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    replace(session);
    changed.emit();
}

bool Controller::add_comment(const std::string& path, const DiffLine& row, const std::string& note) {
    const Session* current = editable();
    if (!current || !store_) return false;
    try {
        if (current->comments.size() >= review::kLimit) throw Error("At most " + std::to_string(review::kLimit) + " comments can wait at once.");
        Session updated = *current;
        updated.comments.push_back(review::comment(Workspace(updated.workspace), path, row.number, note, row.kind == '-' ? std::optional<std::string>(row.text) : std::nullopt));
        keep(updated);
        return true;
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
}

void Controller::remove_comment(const std::string& id) {
    const Session* current = editable();
    if (!current || !store_) return;
    Session updated = *current;
    updated.comments.erase(std::remove_if(updated.comments.begin(), updated.comments.end(), [&](const ReviewComment& item) { return item.id == id; }), updated.comments.end());
    keep(updated);
}

design::DesignState* Controller::design_state() {
    const Session* current = session();
    if (!current || current->workspace.empty() || !store_) return nullptr;
    try {
        const std::string project = Workspace(current->workspace).root();
        auto& slot = design_states_[project];
        if (!slot) {
            slot = std::make_unique<design::DesignState>(project, store_->home());
            const auto alive = alive_;
            // The watcher calls on its own thread; the views hear it on the main thread.
            slot->listen([this, alive](const std::vector<std::string>& paths) {
                if (!*alive) return;
                post([this, paths] { design_changed.emit(paths); }, false);
            });
            // Screen captures only: a seeded check, comparison or proposal (core/design.hpp seed_capture).
            if (const char* seed = std::getenv("MASON_DESIGN_CAPTURE_SEED"); seed && *seed) {
                try {
                    design::seed_capture(*slot, seed);
                } catch (const std::exception& error) {
                    std::cerr << error.what() << "\n";
                }
            }
        }
        // Adjustments and marks are the session's own: the state shows the ones of the session in view.
        slot->set_session(current->id);
        return slot.get();
    } catch (const std::exception&) {
        return nullptr;
    }
}

bool Controller::add_design_comment(const std::string& frame, const std::string& selector, const std::string& text, const std::string& description, double x, double y, const std::string& note) {
    const Session* current = editable();
    if (!current || !store_ || trim(note).empty()) return false;
    try {
        if (current->comments.size() >= review::kLimit) throw Error("At most " + std::to_string(review::kLimit) + " comments can wait at once.");
        Session updated = *current;
        updated.comments.push_back(design::comment(frame, selector, text, description, x, y, trim(note)));
        keep(updated);
        return true;
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
}

bool Controller::design_busy() {
    const Session* current = session();
    if (!running || !current || current->id != running_session) return false;
    notice.emit(design::kBusy);
    return true;
}

bool Controller::design_change(const std::function<void(Session&)>& change) {
    const Session* current = editable();
    if (!current || !store_ || design_busy()) return false;
    try {
        Session updated = *current;
        change(updated);
        keep(updated);
        if (design::DesignState* state = design_state()) state->reload({});
        return true;
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
}

std::string Controller::open_reply_page(const std::string& html, int reply) {
    const Session* current = editable();
    if (!current || !store_ || design_busy()) return "";
    try {
        Session updated = *current;
        const std::string path = design::save_reply_page(Workspace(updated.workspace), updated, html, reply);
        keep(updated);
        if (design::DesignState* state = design_state()) state->reload({path});
        return path;
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return "";
    }
}

void Controller::design_text_edit(const std::string& frame, const std::string& before, const std::string& after) {
    const Session* current = editable();
    if (!current || !store_ || before == after) return;
    if (design_busy()) return;
    try {
        Session updated = *current;
        const design::TextEdit done = design::edit_text(Workspace(updated.workspace), updated, frame, before, after);
        if (!done.written) {
            // Couldn't tell which: the change goes as a comment on the frame instead.
            updated.comments.push_back(design::comment(frame, "body", before, "\"" + before + "\"", 0, 0, "Change \"" + before + "\" to \"" + after + "\""));
            notice.emit(done.note);
        }
        keep(updated);
        if (design::DesignState* state = design_state()) state->reload({frame});
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::keep_design_variant(const std::string& original, const std::string& chosen) {
    const Session* current = editable();
    if (!current || !store_ || design_busy()) return;
    try {
        Session updated = *current;
        const std::vector<std::string> moved = design::keep_variant(Workspace(updated.workspace), updated, original, chosen);
        keep(updated);
        if (design::DesignState* state = design_state()) {
            state->set_variants({});
            state->reload(moved);
        }
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::run_design_variants(const std::string& frame, int count, const std::string& direction) {
    if (!session() || !trusts(session()->workspace, [this, frame, count, direction] { run_design_variants(frame, count, direction); })) return;
    submit(design::variants_request(frame, count, direction),
           [frame, count, direction](Agent& agent, Session& working, const CancelToken& cancel) { agent.run_variants(working, frame, count, direction, cancel); });
}

bool Controller::open_handed_off(const std::string& file) {
    if (!store_) return false;
    try {
        std::ifstream in(file, std::ios::binary);
        if (!in) throw Error("Cannot read " + file + ".");
        const std::string data((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        const json parsed = outside_json(data);
        std::string id;
        if (parsed.is_object()) {
            const json& inner = parsed.contains("session") && parsed["session"].is_object() ? parsed["session"] : parsed;
            if (inner.contains("id") && inner["id"].is_string()) id = inner["id"].get<std::string>();
        }
        // The terminal saved it last, and perhaps made it after the app started: the app shows what it said, and both
        // go on with it.
        if (const std::optional<Session> latest = store_->reload(id)) {
            open_->share(id);
            replace(*latest);
        } else {
            std::string workspace;
            if (parsed.is_object()) {
                const json& inner = parsed.contains("session") && parsed["session"].is_object() ? parsed["session"] : parsed;
                if (inner.contains("workspace") && inner["workspace"].is_string()) workspace = inner["workspace"].get<std::string>();
            }
            Session made = transfer::import_session(data, *store_, workspace);
            replace(made);
            id = made.id;
        }
        selection.clear();
        select(id);
        return true;
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
}

bool Controller::answer_suggestion(const std::string& choice) {
    const Session* current = editable();
    if (!current || !store_ || running || current->suggested_note.empty()) return false;
    try {
        const Workspace workspace(current->workspace);
        if (choice == "remember") project_notes::add(current->suggested_note, "", workspace, store_->home());
        else if (choice == "dismiss") project_notes::dismiss(current->suggested_note, workspace.root(), store_->home());
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
    Session updated = *current;
    updated.suggested_note.clear();
    keep(updated);
    return true;
}

void Controller::review_changes() {
    const Session* current = session();
    if (!current || !store_ || running || reviewing || !milestone_busy.empty() || !(current = editable())) return;
    if (!endpoint) {
        notice.emit("No model is running. Open Models to start one.");
        return;
    }
    if (plan_thread_.joinable()) plan_thread_.join();
    reviewing = true;
    plan_cancel_ = make_cancel();
    changed.emit();
    const auto alive = alive_;
    plan_thread_ = std::thread([this, alive, working = *current, target = *endpoint, cancel = plan_cancel_] {
        ReviewFindings found;
        std::string problem;
        try {
            OpenAIClient model(target);
            const Workspace folder(working.workspace);
            found = review::findings(working, folder, model, cancel);
        } catch (const Cancelled&) {
            problem = "The review was stopped.";
        } catch (const std::exception& error) {
            problem = error.what();
        }
        if (!*alive) return;
        post([this, found, problem, id = working.id] {
            reviewing = false;
            const Session* latest = problem.empty() && !found.comments.empty() && claim(id) ? whole(id) : nullptr;
            if (latest) {
                Session updated = *latest;
                for (const ReviewComment& item : found.comments) {
                    if (updated.comments.size() < review::kLimit) updated.comments.push_back(item);
                }
                keep(updated);
            }
            notice.emit(!problem.empty() ? problem : found.comments.empty() ? review::summary(found)
                        : "The review pinned " + std::to_string(found.comments.size()) + (found.comments.size() == 1 ? " comment" : " comments") + " above the request box. A model wrote them: check each before sending.");
            changed.emit();
        });
    });
}

std::vector<MilestoneStatus> Controller::milestone_status() const {
    const Session* current = session();
    if (!current || current->milestones.empty()) return {};
    try {
        return milestones::inspect(Workspace(current->workspace), current->milestones);
    } catch (const std::exception&) {
        return {};
    }
}

std::vector<std::string> Controller::workflow_names() const {
    std::vector<std::string> names;
    const Session* current = session();
    if (!current) return names;
    try {
        for (const auto& [name, workflow] : workflows::load(Workspace(current->workspace))) names.push_back(name);
    } catch (const std::exception&) {
    }
    return names;
}

bool Controller::put_milestone(const Milestone& item) {
    const Session* current = editable();
    if (!current || !store_) return false;
    try {
        Session updated = *current;
        updated.milestones = milestones::put(Workspace(updated.workspace), updated.milestones, item);
        keep(updated);
        return true;
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
}

void Controller::remove_milestone(const std::string& id) {
    const Session* current = editable();
    if (!current || !store_) return;
    Session updated = *current;
    updated.milestones = milestones::remove(id, updated.milestones);
    keep(updated);
}

void Controller::check_milestone(const std::string& id, const std::string& observation) {
    const Session* current = editable();
    if (!current || !store_ || !milestone_busy.empty()) return;
    const auto found = std::find_if(current->milestones.begin(), current->milestones.end(), [&](const Milestone& item) { return item.id == id; });
    if (found == current->milestones.end()) return;
    const bool automatic = current->permission == Permission::Auto;
    bool allowed = false;
    try {
        allowed = project_command::may_check(found->workflow, Workspace(current->workspace), *current, store_->home());
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return;
    }
    if (plan_thread_.joinable()) plan_thread_.join();
    milestone_busy = id;
    plan_cancel_ = make_cancel();
    changed.emit();
    const auto alive = alive_;
    plan_thread_ = std::thread([this, alive, item = *found, plan = current->milestones, folder = current->workspace, project = current->project, session_id = current->id, allowed, automatic, observation, cancel = plan_cancel_] {
        std::optional<MilestoneReceipt> receipt;
        std::string problem;
        try {
            receipt = milestones::check(Workspace(folder, project), item, plan, allowed, automatic, observation, cancel);
        } catch (const Cancelled&) {
        } catch (const std::exception& error) {
            problem = error.what();
        }
        if (!*alive) return;
        post([this, receipt, problem, session_id, id = item.id] {
            milestone_busy.clear();
            // The session may have moved on while the workflow ran; only the receipt is added.
            const Session* latest = receipt && claim(session_id) ? whole(session_id) : nullptr;
            if (latest) {
                Session updated = *latest;
                for (Milestone& each : updated.milestones) {
                    if (each.id == id) each.receipt = receipt;
                }
                keep(updated);
            }
            if (!problem.empty()) notice.emit(problem);
            changed.emit();
        });
    });
}

void Controller::select(const std::string& id) {
    if (selection == id) return;
    if (!readable(id)) {
        notice.emit(store_->unreadable_words().empty() ? "That session is gone." : store_->unreadable_words());
        changed.emit();
        return;
    }
    selection = id;
    changed.emit();
}

bool Controller::readable(const std::string& id) {
    const auto listed = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& item) { return item.id == id; });
    if (listed == sessions_.end() || !listed->partial || whole(id)) return true;
    relist();
    return false;
}

std::string Controller::unreadable_sessions() const { return store_ ? store_->unreadable_words() : ""; }

void Controller::new_session(const std::string& folder) {
    if (!store_) return;
    const Session* current = session();
    const std::string path = !folder.empty() ? folder : current ? current->workspace : "";
    if (path.empty() || !trusts(path, [this, path] { new_session(path); })) return;
    try {
        const Workspace workspace(path);
        // Reuse an untouched session rather than collecting empty ones; one that another mason has open is left to it, and
        // one with a message in its box, or waiting for a model, is not empty.
        std::vector<std::string> empty;
        for (const Session& item : sessions_) {
            if (item.workspace == workspace.root() && item.turn_count() == 0 && !drafts.has(item.id) && !held.holds(item.id)) empty.push_back(item.id);
        }
        for (const std::string& id : empty) {
            std::optional<Session> changed_there;
            if (!open_->claim(id, changed_there)) continue;
            if (changed_there) replace(*changed_there);
            if (changed_there && !changed_there->turns.empty()) continue;
            selection = id;
            changed.emit();
            return;
        }
        Session created = store_->create(workspace.root(), Permission::ReviewEdits);
        // A new session starts at Ask before changes, with "Review changes when done" from Settings (docs/design/access.md).
        access_tools::start(created, store_->home());
        store_->save(created);
        replace(created);
        selection = created.id;
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

bool Controller::may_delete(const std::string& id) {
    if ((running && id == running_session) || works_in_background(id)) notice.emit("Stop the run before deleting this session.");
    else if (store_ && store_->elsewhere(id)) notice.emit(kOpenThere);
    else return true;
    return false;
}

void Controller::delete_session(const std::string& id) {
    const auto found = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& item) { return item.id == id; });
    if (found == sessions_.end() || !may_delete(id)) return;
    asks_first.emit({"Delete coding session?",
                     found->title + "\n" + found->workspace + "\n\nDeletes this session's conversation, activity, checkpoints and saved change history. Workspace files stay on disk; deleting a session does not undo its edits.",
                     "Delete session", [this, id] { remove_session(id); }});
}

void Controller::remove_session(const std::string& id) {
    // It may have started to work, or was opened elsewhere, while the question was open.
    if (!may_delete(id)) return;
    try {
        if (store_) store_->remove(id);
    } catch (const std::exception&) {
        notice.emit(kOpenThere);
        return;
    }
    drafts.forget(id);
    held.forget(id);
    const auto gone = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& item) { return item.id == id; });
    if (gone != sessions_.end()) {
        const std::string project = gone->listed_under();
        sessions_.erase(gone);
        // With its last session a project leaves the list, and Mason asks again when it comes back.
        if (std::none_of(sessions_.begin(), sessions_.end(), [&](const Session& item) { return item.listed_under() == project; })) trust::forget(project, home());
    }
    if (selection == id) selection = sessions_.empty() ? "" : sessions_.front().id;
    changed.emit();
}

void Controller::set_internet(int index) {
    const Session* current = session();
    if (!current || running || !store_) return;
    const std::string value = access_tools::network_value(index);
    if (current->network == value || !(current = editable())) return;
    Session updated = *current;
    updated.network = value;
    keep(updated);
}

void Controller::discover_new_mcp(const McpServer& server, std::function<void(const std::vector<McpTool>&, const std::string&)> done) {
    const auto alive = alive_;
    std::thread([this, alive, server, done] {
        std::vector<McpTool> offered;
        std::string problem;
        try {
            offered = mcp::discover(server);
        } catch (const std::exception& error) {
            problem = error.what();
        }
        if (!*alive) return;
        post([alive, offered, problem, done] {
            if (*alive) done(offered, problem);
        });
    }).detach();
}

void Controller::test_web_search(std::function<void(const web::SearchCheck&)> done) {
    const auto alive = alive_;
    const fs::path where = home().empty() ? data_home() : home();
    std::thread([this, alive, where, done] {
        web::SearchCheck check;
        try {
            check = web::test_search(where);
        } catch (const std::exception&) {
            check.text = web::search_error(search_settings::load(where).provider, 0);
        }
        if (!*alive) return;
        post([alive, check, done] {
            if (*alive) done(check);
        }, false);
    }).detach();
}

void Controller::set_permission(Permission permission) {
    const Session* current = session();
    if (!current || running || !store_ || (current->permission == permission && current->ask_only == (permission == Permission::ReadOnly)) || !(current = editable())) return;
    Session updated = *current;
    updated.permission = permission;
    updated.ask_only = permission == Permission::ReadOnly;
    try {
        store_->save(updated);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    replace(updated);
    changed.emit();
}

void Controller::set_level(access_tools::Level level) {
    const Session* current = session();
    if (!current || running || !store_) return;
    Session updated = *current;
    access_tools::apply(updated, level);
    if (updated.ask_only == current->ask_only && updated.permission == current->permission) return;
    if (!(current = editable())) return;
    updated = *current;
    access_tools::apply(updated, level);
    keep(updated);
}

// ---- running a request -----------------------------------------------------------------------------------------

void Controller::host_command(const std::string& name, const std::string& rest) {
    const Session* current = session();
    if (!current || !store_) return;
    const std::string folder = current->workspace;
    const fs::path home = store_->home();
    const std::optional<ModelEndpoint> target = endpoint;
    // A background run from a Full access session starts at Auto: background runs never start at Full access.
    const bool automatic = auto_or_full(current->permission) && !current->ask_only;
    const auto alive = alive_;
    // Some of these run git, so they work off the main thread and report back.
    if (name == "/network") {
        // The choice is this session's, so it is made here, where the session is kept.
        if (!(current = editable())) return;
        Session updated = *current;
        std::string said;
        try {
            said = network_settings::session_command(rest, updated, home);
            store_->save(updated);
        } catch (const std::exception& error) {
            said = error.what();
        }
        replace(updated);
        notice.emit(said);
        changed.emit();
        return;
    }
    if (name == "/sandbox") {
        try {
            notice.emit(sandbox::command(rest, home, current->listed_under()));
        } catch (const std::exception& error) {
            notice.emit(error.what());
        }
        changed.emit();
        return;
    }
    if (name == "/access") {
        // Changes and Internet are this session's, like /network.
        if (!(current = editable())) return;
        Session updated = *current;
        std::string said;
        try {
            said = access_tools::command(rest, updated, home);
            store_->save(updated);
        } catch (const std::exception& error) {
            said = error.what();
        }
        replace(updated);
        notice.emit(said);
        changed.emit();
        return;
    }
    if (name == "/tools") {
        try {
            const access_tools::ToolsSaid said = access_tools::tools_command(rest, *current, home);
            if (!said.add.empty()) {
                // The app adds through the Add tools dialog, opened on the matching section.
                add_tools_requested.emit(said.add == "skill" ? "skills" : said.add == "connector" ? "connectors" : said.add == "extension" ? "extensions" : "languages");
                return;
            }
            notice.emit(said.text);
        } catch (const std::exception& error) {
            notice.emit(error.what());
        }
        changed.emit();
        return;
    }
    if (name == "/skills") {
        const std::string verb = to_lower(split(trim(rest), ' ', false).empty() ? "" : split(trim(rest), ' ', false)[0]);
        // /skills new opens an editor on the command line; here it is the New skill… flow of the Add tools dialog.
        if (verb == "new") { add_tools_requested.emit("skills"); return; }
        try {
            notice.emit(skills::command(rest, Workspace(folder, current->project), home));
        } catch (const std::exception& error) {
            notice.emit(error.what());
        }
        changed.emit();
        return;
    }
    const Permission permission = current->ask_only ? Permission::ReadOnly : current->permission;
    const std::string model_path = loaded_.in_use() ? loaded_.in_use()->model.path : "";
    std::thread([this, alive, name, rest, folder, project = current->project, home, target, automatic, permission, model_path, from = box()] {
        std::string said, request;
        try {
            const Workspace workspace(folder, project);
            if (name == "/experiment" || name == "/experiments") said = experiments::command(rest, workspace, home);
            else if (name == "/deliver") {
                const delivery::Said answer = delivery::command(rest, workspace, home);
                said = answer.text;
                request = answer.request;
            } else if (name == "/task" || name == "/tasks") {
                // The mason command line tool beside this program is what runs a background task.
                const fs::path program = fs::path(background::own_program()).parent_path() / "mason";
                said = background::command(rest, workspace, target, automatic, program.string(), home);
            } else if (name == "/bg") {
                said = background::bg_command(rest, workspace, target, permission, mason_program(), home);
            } else if (name == "/policy") said = policies::command(rest, workspace, home);
            else if (name == "/remote") said = remote_command(rest, home);
            else if (name == "/bundle" || name == "/bundles") said = bundles::command(rest, home);
            else if (name == "/notes" || name == "/note") said = project_notes::command(project_notes::arguments(name, rest), workspace, home);
            else if (name == "/generation") {
                // What an unset one means is asked for only when the settings are shown.
                said = generation::command(rest, target, home, trim(rest).empty() && target ? generation::defaults(*target, model_path) : generation::Defaults{});
            }
            else if (name == "/languages" || name == "/language") said = language_servers::command(rest, &workspace, home);
            else said = network_settings::command(rest, home);
        } catch (const std::exception& error) {
            said = error.what();
        }
        post([this, alive, name, said, request, from] {
            if (!*alive) return;
            notice.emit(said + (name == "/remote" && drop_removed_servers() ? " Its model was in use, so no model is in use now." : ""));
            // Feedback to act on is put in the session's message box for the user to send.
            if (!request.empty()) {
                drafts.put_back(from, {request});
                if (from == box()) draft_suggested.emit();
            }
            // What the command changed shows on the Settings page at once.
            changed.emit();
        });
    }).detach();
}

bool Controller::send(const std::string& text) {
    const std::string input = trim(text);
    const Session* current = session();
    // Comments pinned to lines are a request of their own, with or without typed text.
    if (busy_elsewhere() || running || !current || !store_ || (input.empty() && current->comments.empty())) return false;
    if (!trusts(current->workspace, [this, text] { send(text); })) return false;
    // Two commands act on the session itself. Any other /name is a custom command, which the engine expands.
    const std::string lowered = to_lower(input);
    if (lowered == "/compact") { compact(); return true; }
    if (lowered == "/compact auto" || starts_with(lowered, "/compact auto ")) {
        try {
            const auto [on, said] = compaction::auto_text(lowered.substr(13), current->automatic_compaction);
            if (on != current->automatic_compaction) set_automatic_compaction(current->id, on);
            else notice.emit(said);
        } catch (const std::exception& error) {
            notice.emit(error.what());
        }
        return true;
    }
    if (lowered == "/mcp") { show_mcp_servers(); return true; }
    if (lowered == "/mcp import") {
        try {
            notice.emit(mcp::import_project(current->workspace, store_->home()));
        } catch (const std::exception& error) {
            notice.emit(error.what());
        }
        return true;
    }
    if (lowered == "/schedule" || lowered == "/schedules" || starts_with(lowered, "/schedule ")) {
        const size_t space = input.find(' ');
        schedule_command(space == std::string::npos ? "" : trim(input.substr(space)));
        return true;
    }
    {
        // Commands that act on the project or on Mason itself, shared with the command line.
        const size_t space = input.find(' ');
        const std::string word = lowered.substr(0, space);
        if (word == "/bg") {
            const std::string rest = space == std::string::npos ? "" : trim(input.substr(space));
            background::BgCommand asked;
            try {
                const Workspace project(current->workspace);
                asked = background::read_bg_command(rest, background::all(&project, store_->home()).size());
            } catch (const std::exception& error) {
                // What was typed stays in the box, to be put right.
                notice.emit(error.what());
                return false;
            }
            // "/bg REQUEST" is the same as Run in the background; the rest (list, allow, apply…) is the shared command.
            if (asked.verb != "start" || !asked.git.empty()) {
                host_command(word, rest);
                return true;
            }
            if (!asked.doubtful) return run_in_background(asked.request);
            // It stays in the box until the user says that it is a request.
            asks_first.emit({"There is no /bg " + asked.request, "Start it as a request?", "Start", [this, request = asked.request, from = box()] {
                                 if (from != box() || !run_in_background(request)) return;
                                 drafts[from].text.clear();
                                 draft_suggested.emit();
                             }, false});
            return false;
        }
        static const std::set<std::string> hosted = {"/experiment", "/experiments", "/deliver", "/task", "/tasks", "/remote", "/policy", "/network", "/sandbox", "/bundle", "/bundles", "/languages", "/language", "/generation", "/notes", "/note", "/access", "/tools", "/skills"};
        if (hosted.count(word)) { host_command(word, space == std::string::npos ? "" : trim(input.substr(space))); return true; }
    }
    if (lowered == "/roles" || lowered == "/role" || starts_with(lowered, "/roles ") || starts_with(lowered, "/role ")) {
        notice.emit(model_words::kOneModel);
        return true;
    }
    if (lowered == "/thinking" || lowered == "/reasoning" || starts_with(lowered, "/thinking ") || starts_with(lowered, "/reasoning ")) {
        const size_t space = input.find(' ');
        if (space == std::string::npos) notice.emit("Thinking: " + thinking::label(current->reasoning) + ". " + thinking::kUsage);
        else set_thinking(trim(input.substr(space)), false);
        return true;
    }
    if (lowered == "/agent" || starts_with(lowered, "/agent ")) { choose_agent(trim(input.substr(6))); return true; }
    return submit(text);
}

bool Controller::may_start(const std::string& id) {
    // A background run's session can be continued here once it has finished, not while its worker still writes it.
    if (works_in_background(id)) {
        notice.emit(kStillGoing);
        return false;
    }
    return claim(id);
}

bool Controller::begin(const message_box::Outgoing& message) {
    if (running || !endpoint || !store_ || !whole(message.box) || !may_start(message.box)) return false;
    const Session* current = whole(message.box);
    const std::string input = trim(message.message.text), lowered = to_lower(input);
    if (!current || (input.empty() && current->comments.empty())) return false;
    if (run_thread_.joinable()) run_thread_.join();
    running = true;
    running_session = current->id;
    live.start();
    live_activities.clear();
    live_caught.clear();
    live_progress = RunProgress{};
    // Show the request at once; the engine's copy replaces it when the run ends.
    Session working = *current;
    // Pictures from Attach image go with this request, as @image.png does.
    for (const auto& image : message.message.pictures) working.pending_images.push_back(image.second);
    // Files named as @path join the session's references, so the model gets their contents (at most six).
    if (!mason::file_mentions::attach(working, input, files_of(working.workspace)).empty()) {
        try {
            store_->save(working);
        } catch (const std::exception&) {
        }
    }
    {
        Session shown = working;
        if (lowered == Agent::kContinue && !shown.turns.empty()) {
            // Continue resumes the paused request: its turn goes on, nothing new is added.
            live_turn_id = shown.turns.back().id;
        } else {
            Turn turn;
            turn.request = review::request(input, shown.comments);
            answering_pins = design::comments(shown);
            // They went with this request; what is pinned from now on waits for the next one.
            shown.comments.clear();
            turn.first_activity = shown.activities.size();
            live_turn_id = turn.id;
            shown.turns.push_back(std::move(turn));
        }
        shown.state = "Running";
        replace(shown);
    }
    run_cancel_ = make_cancel();
    const ModelEndpoint target = *endpoint;
    const CancelToken cancel = run_cancel_;
    const auto alive = alive_;
    run_endpoint_ = target;
    // Variants (or other host work) replace the plain request for this one run.
    run_thread_ = std::thread([this, working, input, target, cancel, alive, message, before = working.turns.size()]() mutable {
        try {
            OpenAIClient model(target);
            Agent agent(
                *store_, model,
                [&](const ApprovalRequest& request) {
                    return question_.ask(request, [this] { post([this] { show_question(question_, approval); }); }).value_or(false);
                },
                [&](const AgentEvent& event) { feed(false, event); });
            agent.offers_model_switch = true;
            agent.set_presenter([this](const std::string& kind, const std::string& path, int line) { post([this, kind, path, line] { present.emit(kind, path, line); }); });
            // Settings › Step limit: none unless the user chose 1–500. Settings › Time limit: none unless the user set one.
            const Preferences chosen = Preferences::load();
            agent.action_limit = Agent::step_limit(chosen.step_limit);
            agent.time_limit = Agent::time_limit_for(chosen.time_limit_minutes);
            { std::lock_guard<std::mutex> guard(agent_lock_); active_agent_ = &agent; }
            if (message.work) message.work(agent, working, cancel);
            else agent.run(working, input, cancel);
            { std::lock_guard<std::mutex> guard(agent_lock_); active_agent_ = nullptr; }
        } catch (const std::exception& error) {
            { std::lock_guard<std::mutex> guard(agent_lock_); active_agent_ = nullptr; }
            working.state = "Failed";
            working.detail = error.what();
            working.repeat_stop.reset();
            working.ending = RunEnding{dynamic_cast<const ModelUnavailable*>(&error) ? "model_unavailable" : "failed", 0};
        }
        if (!*alive) return;
        SessionStore::flush();
        const auto save_error = store_->take_write_error(working.id);
        post([this, working, save_error, message, before]() mutable {
            approval.reset();
            if (!computer_app.empty()) {
                computer_app.clear();
                computer_changed.emit("");
            }
            // One that could not begin is not in the session: what was typed and attached goes back to its box.
            const bool begun = message_box::took(message, before, working);
            if (!begun) working.pending_images.clear();
            end_run(working);
            replace(working);
            const std::optional<EndingStyle> look = working.ending ? ending_style(working.ending->code) : std::nullopt;
            notification.emit(working.title, (look ? look->headline : working.state) + (working.detail.empty() ? "" : ": " + working.detail));
            running = false;
            if (!begun) {
                held.give_back(drafts, message);
                if (message.box == box()) draft_suggested.emit();
            }
            if (!save_error.empty()) save_failed.emit(working.id, save_error);
            waiting_follow_ups = 0;
            // What was not given to the model is queued as the next request now; no caption stays.
            waiting_steers.clear();
            live.finish();
            live_turn_id.clear();
            // The pins the run answered clear with it.
            answering_pins.clear();
            live_activities.clear();
            paused_model_.reset();
            start_waiting();
            send_held();
        });
    });
    changed.emit();
    return true;
}

void Controller::end_run(Session& session) {
    // Its name, comments and plan as the user left them while it ran (docs/design/review-fixes.md §19).
    try {
        store_->end_run(session);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

bool Controller::follow_up(const std::string& text, bool steer) {
    if (!running_here() || trim(text).empty() || approval) return false;
    try {
        std::lock_guard<std::mutex> guard(agent_lock_);
        if (!active_agent_) throw Error("This request cannot take a follow-up. Wait for it to finish, or stop it.");
        active_agent_->send_while_running(text, steer);
        waiting_follow_ups++;
        // A steer shows in the thread at once (docs/design/run-fixes.md §2).
        if (steer) waiting_steers.sent(text);
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
    changed.emit();
    return true;
}

void Controller::run_queued() {
    const Session* current = session();
    if (running || !current || current->pending_input.empty()) return;
    send("/queue");
}

std::string Controller::running_title() const {
    for (const Session& item : sessions_) {
        if (item.id == running_session) return utf8_length(item.title) > 40 ? utf8_prefix(item.title, 39) + "…" : item.title;
    }
    return "";
}

void Controller::stop() {
    if (run_cancel_) run_cancel_->store(true);
    if (approval) answer(false);
}

void Controller::answer_choice(size_t index) {
    if (!approval || approval->choices.empty()) return;
    index = std::min(index, approval->choices.size() - 1);
    if (approval->chosen) *approval->chosen = static_cast<int>(index);
    // The last choice (Keep blocked) is a no; any other is a yes with the choice in `chosen`.
    answer(index + 1 < approval->choices.size());
}

void Controller::allow_commands_this_session() {
    if (!approval) return;
    const Session* current = session();
    const std::string id = !running_session.empty() ? running_session : current ? current->id : "";
    if (!id.empty()) access_tools::set_commands_allowed(id, true);
    answer(true);
}

void Controller::ask_commands_again() {
    const Session* current = session();
    if (!current) return;
    access_tools::set_commands_allowed(current->id, false);
    changed.emit();
}

void Controller::allow_always(const std::string& typed) {
    if (!approval || !store_) return;
    // The session that asked need not be the one in view.
    const Session* current = nullptr;
    for (const Session& item : sessions_) {
        if (item.id == running_session) current = &item;
    }
    if (!current) current = session();
    if (current) ApprovalRules(store_->home(), current->listed_under()).add(approval->files.empty() ? approval->tool : saved_rules::kEdits, typed);
    answer(true);
}

void Controller::answer(bool allow) {
    if (!approval) return;
    question_.answer(approval->number, allow);
    approval.reset();
    changed.emit();
}

template <typename Answer>
void Controller::show_question(const OpenQuestion<Answer>& question, std::optional<ApprovalRequest>& card) {
    const std::shared_ptr<const ApprovalRequest> asked = question.now();
    if (asked && card && card->number == asked->number) return;
    card.reset();
    if (!asked) return;
    card = *asked;
    notification.emit("Mason needs your approval", visible::line(asked->title));
}

// ---- chat ------------------------------------------------------------------------------------------------------

const ChatConversation* Controller::chat() const {
    for (const ChatConversation& item : chats_) {
        if (item.id == chat_selection) return &item;
    }
    return nullptr;
}

void Controller::select_chat(const std::string& id) {
    if (id == chat_selection) return;
    chat_selection = id;
    changed.emit();
}

void Controller::reload_chats() {
    if (!chat_store_ || chat_running) return;
    // Each focus of the window asks: the chats are read and parsed again only when their folder changed.
    const std::string print = disk_print({chat_store_->folder()}, 1);
    if (print == chats_print_) return;
    chats_print_ = print;
    const std::string unreadable = unreadable_chats();
    chat_store_->reload();
    std::vector<ChatConversation> fresh = chat_store_->all();
    // Only a change on disk is shown; the selected chat follows its newer version, or the newest when it is gone.
    auto same = [](const std::vector<ChatConversation>& a, const std::vector<ChatConversation>& b) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); i++) {
            if (a[i].id != b[i].id || a[i].updated != b[i].updated || a[i].messages.size() != b[i].messages.size()) return false;
        }
        return true;
    };
    if (same(fresh, chats_) && unreadable_chats() == unreadable) return;
    chats_ = std::move(fresh);
    const bool kept = std::any_of(chats_.begin(), chats_.end(), [&](const ChatConversation& item) { return item.id == chat_selection; });
    if (!kept) chat_selection = chats_.empty() ? "" : chats_.front().id;
    changed.emit();
}

void Controller::read_chats() {
    std::vector<ChatConversation> fresh = chat_store_->all();
    // The one being answered stays as it was: its question and what is written so far are drawn under it as they come.
    for (ChatConversation& item : fresh) {
        const auto shown = std::find_if(chats_.begin(), chats_.end(), [&](const ChatConversation& chat) { return chat.id == item.id; });
        if (chat_running && item.id == running_chat && shown != chats_.end()) item = *shown;
    }
    chats_ = std::move(fresh);
}

void Controller::configure_chat(const std::string& reasoning, int max_tokens, const std::string& reference) {
    const ChatConversation* current = chat();
    if (!current || !chat_store_ || answering_here()) return;
    ChatConversation updated = *current;
    try {
        chat::configure(updated, reasoning, max_tokens, reference);
        chat_store_->save(updated);
        read_chats();
        chat_selection = updated.id;
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::new_chat() {
    if (!chat_store_) return;
    // Reuse an untouched chat rather than collecting empty ones. One with a message in its box, waiting for a model or
    // being answered is not empty.
    for (const ChatConversation& item : chats_) {
        const std::string its_box = message_box::of_chat(item.id);
        if (item.messages.size() > 1 || drafts.has(its_box) || held.holds(its_box) || (chat_running && item.id == running_chat)) continue;
        chat_selection = item.id;
        changed.emit();
        return;
    }
    try {
        const ChatConversation created = chat_store_->create();
        read_chats();
        chat_selection = created.id;
        changed.emit();
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::delete_chat(const std::string& id) {
    const auto found = std::find_if(chats_.begin(), chats_.end(), [&](const ChatConversation& item) { return item.id == id; });
    if (found == chats_.end()) return;
    if (chat_running && id == running_chat) { notice.emit("Stop the answer before deleting this chat."); return; }
    asks_first.emit({"Delete this chat?", "“" + found->title + "” and its messages will be removed from this computer.", "Delete", [this, id] { remove_chat(id); }});
}

void Controller::remove_chat(const std::string& id) {
    if (!chat_store_) return;
    if (chat_running && id == running_chat) { notice.emit("Stop the answer before deleting this chat."); return; }
    drafts.forget(message_box::of_chat(id));
    held.forget(message_box::of_chat(id));
    chat_store_->remove(id);
    read_chats();
    if (chat_selection == id) chat_selection = chats_.empty() ? "" : chats_.front().id;
    changed.emit();
}

void Controller::attach_to_chat(const std::string& path) {
    std::vector<ChatAttachment>& files = chat_draft().files;
    if (files.size() >= ChatAttachment::kMaxPerMessage) { notice.emit("Attach at most 5 files to one message."); return; }
    try {
        ChatAttachment file = ChatAttachment::from_file(path);
        for (const ChatAttachment& existing : files) {
            if (existing.name == file.name) return;
        }
        files.push_back(std::move(file));
        changed.emit();
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::detach_from_chat(const std::string& name) {
    std::erase_if(chat_draft().files, [&](const ChatAttachment& file) { return file.name == name; });
    changed.emit();
}

bool Controller::send_chat(const std::string& text) {
    if (!chat() || !chat_store_ || (trim(text).empty() && chat_draft().files.empty())) return false;
    if (chat_running) {
        // One chat is answered at a time. What was typed here stays here.
        const auto other = std::find_if(chats_.begin(), chats_.end(), [&](const ChatConversation& item) { return item.id == running_chat; });
        if (!answering_here()) notice.emit(message_box::chat_busy(other == chats_.end() ? "" : other->title));
        return false;
    }
    const bool loading = !endpoint && !starting_path.empty();
    if (!endpoint && !loading) {
        no_model.emit();
        return false;
    }
    message_box::Outgoing message{chat_box(), {text, {}, std::exchange(chat_draft().files, {})}};
    if (loading) {
        held.hold(std::move(message));
        changed.emit();
        return true;
    }
    if (begin_chat(message)) return true;
    chat_draft().files = std::move(message.message.files);
    return false;
}

bool Controller::begin_chat(const message_box::Outgoing& message) {
    const auto current = std::find_if(chats_.begin(), chats_.end(), [&](const ChatConversation& item) { return message_box::of_chat(item.id) == message.box; });
    if (chat_running || !endpoint || !chat_store_ || current == chats_.end()) return false;
    if (chat_thread_.joinable()) chat_thread_.join();
    chat_running = true;
    running_chat = current->id;
    chat_turn.start();
    chat_problem.clear();
    chat_steps.clear();
    chat_approval.reset();
    chat_sending = trim(message.message.text);
    for (const ChatAttachment& file : message.message.files) chat_sending += (chat_sending.empty() ? "" : "\n") + std::string("📎 ") + file.name;
    chat_cancel_ = make_cancel();
    const ModelEndpoint target = *endpoint;
    chat_endpoint_ = target;
    const CancelToken cancel = chat_cancel_;
    const fs::path home = store_ ? store_->home() : data_home();
    chat_thread_ = std::thread([this, before = *current, message, target, cancel, home] {
        ChatConversation working = before;
        std::string problem;
        try {
            OpenAIClient model(target);
            ChatTools tools;
            tools.home = home;
            tools.calls_tools = chat::calls_tools(model);
            // A question waits for the user's answer on the card in the conversation; stopping the chat answers no.
            tools.approve = [this, cancel](ApprovalRequest request) {
                request.over = [cancel] { return is_cancelled(cancel); };
                return chat_question_.ask(std::move(request), [this] { post([this] { show_question(chat_question_, chat_approval); }); }).value_or(ChatAnswer::No);
            };
            tools.step = [this](const Activity& step) {
                AgentEvent event{step.state == "running" ? AgentEvent::Kind::ActivityStarted : AgentEvent::Kind::ActivityFinished, "", step};
                feed(true, event);
            };
            tools.event = [this](const AgentEvent& event) { feed(true, event); };
            StreamSink sink;
            sink.text = [this](const std::string& piece) { feed(true, {AgentEvent::Kind::Text, piece, {}}); };
            sink.reasoning = [this](const std::string& piece) { feed(true, {AgentEvent::Kind::Reasoning, piece, {}}); };
            sink.tool_call_started = [this](size_t index, const std::string& name) {
                AgentEvent event{AgentEvent::Kind::ToolCallStarted, name, {}};
                event.index = index;
                feed(true, event);
            };
            sink.tool_args = [this](size_t index, size_t bytes, size_t lines, const std::string& head) {
                AgentEvent event{AgentEvent::Kind::ToolArgs, head, {}};
                event.index = index;
                event.bytes = bytes;
                event.lines = lines;
                feed(true, event);
            };
            chat::send(working, message.message.text, message.message.files, model, *chat_store_, sink, cancel, &tools);
        } catch (const Cancelled&) {
        } catch (const std::exception& error) {
            problem = error.what();
        }
        post([this, problem, before, message] {
            // The store has the conversation as far as it got: with the answer, or with the question alone. A message it did
            // not take, such as one that is too long, is back in its box.
            chat_running = false;
            read_chats();
            const auto after = std::find_if(chats_.begin(), chats_.end(), [&](const ChatConversation& item) { return item.id == before.id; });
            if (!message_box::took(before, after == chats_.end() ? nullptr : &*after)) drafts.put_back(message);
            chat_turn.finish();
            chat_steps.clear();
            chat_approval.reset();
            chat_sending.clear();
            chat_problem = problem;
            changed.emit();
            if (!problem.empty()) notice.emit(problem);
            start_waiting();
            send_held();
        });
    });
    changed.emit();
    return true;
}

void Controller::stop_chat() {
    if (chat_cancel_) chat_cancel_->store(true);
    if (chat_approval) answer_chat(ChatAnswer::No);
}

void Controller::answer_chat(ChatAnswer answer) {
    if (!chat_approval) return;
    chat_question_.answer(chat_approval->number, answer);
    chat_approval.reset();
    changed.emit();
}

bool Controller::chat_calls_tools() const {
    return !endpoint || chat::calls_tools(*endpoint);
}

void Controller::set_chat_tool(const std::string& group, bool on) {
    const ChatConversation* current = chat();
    if (!current || !chat_store_ || answering_here()) return;
    ChatConversation updated = *current;
    try {
        chat::set_tool(updated, group, on);
        chat_store_->save(updated);
        read_chats();
        chat_selection = updated.id;
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::compact() {
    const Session* current = editable();
    if (!current || running || !store_) return;
    if (current->messages.size() <= 2) { notice.emit("There is nothing to compact yet."); return; }
    if (!endpoint) { notice.emit("Compaction needs a running model. Open Models to start one."); return; }
    if (run_thread_.joinable()) run_thread_.join();
    running = true;
    running_session = current->id;
    live.start();
    live.set_phrase("Compacting the conversation");
    live_turn_id.clear();
    live_activities.clear();
    changed.emit();
    run_cancel_ = make_cancel();
    const ModelEndpoint target = *endpoint;
    const CancelToken cancel = run_cancel_;
    const auto alive = alive_;
    run_thread_ = std::thread([this, working = *current, target, cancel, alive]() mutable {
        std::string message;
        bool done = false;
        try {
            OpenAIClient model(target);
            done = compaction::compact(working, model, 0, cancel);
            if (done) store_->save(working);
            message = done ? "The conversation was replaced by a summary, which goes with your next request. The original messages are kept." : "There is nothing to compact yet.";
        } catch (const Cancelled&) {
            message = "Compaction was stopped. The conversation is unchanged.";
        } catch (const std::exception& error) {
            message = error.what();
        }
        post([this, working, done, message]() mutable {
            // Without a summary the session stays as it is shown.
            const Session* shown = done ? nullptr : whole(working.id);
            if (shown) working = *shown;
            if (done || shown) {
                end_run(working);
                replace(working);
            }
            running = false;
            live.finish();
            changed.emit();
            notice.emit(message);
            send_held();
        });
    });
}

void Controller::set_automatic_compaction(const std::string& id, bool on) {
    if (running || !store_ || !claim(id)) return;
    const Session* found = whole(id);
    if (!found) return;
    Session updated = *found;
    updated.automatic_compaction = on;
    try {
        store_->save(updated);
        replace(updated);
        changed.emit();
        notice.emit(compaction::auto_text(on ? "on" : "off", on).second);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::set_chat_automatic_compaction(bool on) {
    const ChatConversation* current = chat();
    if (!current || !chat_store_ || answering_here() || current->automatic_compaction == on) return;
    ChatConversation updated = *current;
    updated.automatic_compaction = on;
    try {
        chat_store_->save(updated);
        read_chats();
        chat_selection = updated.id;
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::choose_agent(const std::string& name) {
    const Session* current = session();
    if (!current || running || !store_) return;
    const std::vector<Definition> agents = customization::agents(store_->home(), current->workspace);
    if (name.empty()) {
        if (agents.empty()) { notice.emit("No custom agents. Add a Markdown file to .mason/agents (or .claude/agents) in this project."); return; }
        std::vector<std::string> names;
        for (const Definition& agent : agents) names.push_back(agent.name);
        notice.emit("Agents: " + join(names, ", ") + ". Type /agent NAME to use one, or /agent none for the default." + (current->agent.empty() ? "" : " Current: " + current->agent + "."));
        return;
    }
    if (!(current = editable())) return;
    Session updated = *current;
    const std::string wanted = to_lower(name);
    if (wanted == "none" || wanted == "default" || wanted == "off") {
        updated.agent.clear();
    } else {
        const auto found = std::find_if(agents.begin(), agents.end(), [&](const Definition& agent) { return to_lower(agent.name) == wanted; });
        if (found == agents.end()) { notice.emit("No agent named " + name + "."); return; }
        updated.agent = found->name;
    }
    try {
        store_->save(updated);
        replace(updated);
        notice.emit(updated.agent.empty() ? "Default agent." : "Agent: " + updated.agent + ".");
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::schedule_command(const std::string& arguments) {
    if (!store_) return;
    if (starts_with(to_lower(arguments), "run ")) {
        const std::string name = trim(arguments.substr(4));
        bool known = false;
        try {
            for (const Schedule& item : schedules::read_list(store_->home())) known = known || to_lower(item.name) == to_lower(name);
        } catch (const std::exception& error) {
            notice.emit(error.what());
            return;
        }
        if (!known) { notice.emit("No schedule named " + name + "."); return; }
        notice.emit("Running " + name + " now, unattended. Its session appears in the sidebar when it finishes.");
        run_due_schedules(name);
        return;
    }
    try {
        const Session* current = session();
        notice.emit(schedules::command(arguments, store_->home(), current ? current->workspace : home_dir(), endpoint));
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::run_due_schedules(const std::string& only) {
    if (!store_ || schedules_running_) return;
    std::vector<Schedule> chosen;
    const std::vector<Schedule> all = schedules::load(store_->home());
    if (only.empty()) {
        chosen = schedules::due(all);
    } else {
        for (const Schedule& item : all) {
            if (to_lower(item.name) == to_lower(only)) chosen.push_back(item);
        }
    }
    if (chosen.empty()) return;
    if (schedule_thread_.joinable()) schedule_thread_.join();
    schedules_running_ = true;
    schedule_cancel_ = make_cancel();
    const CancelToken cancel = schedule_cancel_;
    const auto alive = alive_;
    const std::string program = mason_program();
    schedule_thread_ = std::thread([this, chosen, cancel, alive, program, when_due = only.empty()] {
        for (const Schedule& schedule : chosen) {
            if (is_cancelled(cancel)) break;
            // A due schedule starts a background run, the same way Run in the background does.
            const std::string outcome = schedules::start(schedule, store_->home(), program, when_due);
            if (!*alive) return;
            if (outcome.empty()) continue;  // mason --run-due has this one
            const std::string name = schedule.name;
            post([this, name, outcome] {
                relist();
                changed.emit();
                notification.emit("Scheduled: " + name, outcome);
            });
        }
        if (!*alive) return;
        post([this] { schedules_running_ = false; });
    });
}

bool Controller::trusts(const std::string& folder, std::function<void()> then, std::function<void()> kept) {
    // A folder that isn't there has nothing to trust: what it is for says that it is missing.
    std::error_code failure;
    if (trust::trusted(folder, home()) || !fs::is_directory(folder, failure)) return true;
    // One question at a time.
    if (trust_then_) {
        if (kept) kept();
        return false;
    }
    trust_folder_ = trust::project_of(folder, home());
    trust_then_ = std::move(then);
    trust_kept_ = std::move(kept);
    trust_question.emit(trust_folder_);
    return false;
}

void Controller::answer_trust(bool yes) {
    if (!trust_then_) return;
    const auto then = std::exchange(trust_then_, nullptr), kept = std::exchange(trust_kept_, nullptr);
    if (!yes) {
        if (kept) kept();
        return;
    }
    if (const std::string note = trust::accept(trust_folder_, home()); !note.empty()) notice.emit(note);
    then();
}

std::string Controller::mason_program() const { return (fs::path(background::own_program()).parent_path() / "mason").string(); }

bool Controller::run_in_background(const std::string& text, const std::string& git) {
    const Session* current = session();
    const std::string input = trim(text);
    if (!current || !store_ || input.empty()) return false;
    // After a no the request is in the message box: the field it was typed in may be empty by now.
    const auto kept = [this, input, from = box()] {
        drafts.put_back(from, {input});
        draft_suggested.emit();
    };
    if (!trusts(current->workspace, [this, text, git] { run_in_background(text, git); }, kept)) return false;
    if (!endpoint) {
        no_model.emit();
        return false;
    }
    const fs::path home = store_->home();
    std::string answer = git;
    try {
        const Workspace workspace(current->workspace);
        if (answer.empty() && !background::has_repository(workspace)) {
            // Asked once per project: the answer "run in this folder" is remembered.
            if (!background::runs_here(workspace, home)) {
                git_question.emit(input);
                return true;
            }
            answer = "here";
        }
        if (git == "here") background::remember_here(workspace, home);
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return false;
    }
    const std::string folder = current->workspace, program = mason_program();
    const Permission permission = current->ask_only ? Permission::ReadOnly : current->permission;
    const ModelEndpoint target = *endpoint;
    const auto alive = alive_;
    notice.emit("Starting in the background: copying the project into its own worktree");
    std::thread([this, alive, input, answer, folder, program, permission, target, home, from = box()] {
        std::string said;
        bool started = false;
        try {
            said = background::start_command(input, answer, Workspace(folder), target, permission, program, home);
            started = true;
        } catch (const std::exception& error) {
            said = error.what();
        }
        if (!*alive) return;
        post([this, said, started, input, from] {
            if (!started) drafts.put_back(from, {input});
            notice.emit(said);
            changed.emit();
        });
    }).detach();
    return true;
}

void Controller::background_answer(const std::string& id, const std::string& request, bool allow, int choice) {
    if (!store_) return;
    try {
        const TaskStatus state = background::status(id, store_->home());
        if (!state.approval) throw Error("This run is not waiting for your OK.");
        if (state.approval->id != request) throw Error("This run asks something else now. Look at it again.");
        background::decide(id, request, allow, store_->home(), choice);
        const bool chosen = choice >= 0 && static_cast<size_t>(choice) < state.approval->choices.size();
        notice.emit((chosen ? state.approval->choices[static_cast<size_t>(choice)] + ": " : allow ? "Allowed: " : "Denied: ") + visible::line(state.approval->title));
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::background_apply(const std::string& id, const std::vector<std::string>& paths) {
    if (!store_) return;
    const fs::path home = store_->home();
    const auto alive = alive_;
    std::thread([this, alive, id, paths, home] {
        std::string said;
        try {
            said = background::apply(id, paths, home).words();
        } catch (const std::exception& error) {
            said = error.what();
        }
        if (!*alive) return;
        post([this, said] {
            notice.emit(said);
            changed.emit();
        });
    }).detach();
}

void Controller::background_discard(const std::string& id) {
    if (!store_) return;
    try {
        const auto found = background::task(id, store_->home());
        background::discard(id, store_->home());
        if (found) notice.emit(found->isolated() ? "Discarded " + found->title() + ": removed its worktree and the branch " + found->branch + "." : "Removed " + found->title() + " from the list.");
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::background_stop(const std::string& id) {
    if (!store_) return;
    try {
        background::cancel(id, store_->home());
        if (const auto found = background::task(id, store_->home())) notice.emit("Asked " + found->title() + " to stop.");
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

void Controller::open_background(const std::string& id) {
    if (!store_) return;
    try {
        const TaskStatus state = background::status(id, store_->home());
        if (state.session.empty()) throw Error("This run has no session yet. It appears once its worker starts.");
        const std::optional<Session> found = store_->reload(state.session);
        if (!found) throw Error("This run's session could not be read.");
        replace(*found);
        selection = found->id;
        changed.emit();
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
}

void Controller::poll_background() {
    if (!store_) return;
    // A session that is open elsewhere, such as a background run's, is followed as it goes, and opened here once it is
    // free.
    look_at_session(true);
    // Every second: nothing is read or parsed unless the runs' folder changed on disk.
    {
        const std::string print = disk_print({store_->home() / "background-tasks"}, 2) + (running ? "r" : "-");
        if (print == background_print_) return;
        background_print_ = print;
    }
    try {
        std::vector<std::pair<BackgroundTask, TaskStatus>> waiting;
        for (const auto& item : background::all(nullptr, store_->home())) {
            if (item.second.state == background::kNeedsOk && item.second.approval) waiting.push_back(item);
        }
        std::string before, after;
        for (const auto& item : background_waiting) before += item.second.approval->id;
        for (const auto& item : waiting) after += item.second.approval->id;
        background_waiting = waiting;
        if (before != after) changed.emit();
        background_watcher_.poll(store_->home(), [this](const std::string& id, const std::string& title, const std::string& body) {
            background_focus = id;
            background_notification.emit(id, title, body);
        });
    } catch (const std::exception&) {
    }
    // Each background run is a session of its own, written by its worker: a new one joins the session list.
    bool added = false;
    try {
        for (const auto& [run, state] : background::all(nullptr, store_->home())) {
            if (state.session.empty() || std::any_of(sessions_.begin(), sessions_.end(), [&](const Session& item) { return item.id == state.session; })) continue;
            if (const std::optional<Session> fresh = store_->reload(state.session)) {
                replace(*fresh);
                added = true;
            }
        }
    } catch (const std::exception&) {
    }
    if (added) changed.emit();
}

void Controller::discover_mcp(const std::string& name) {
    if (!store_ || !mcp_busy.empty()) return;
    std::optional<McpServer> found;
    try {
        for (const McpServer& server : mcp::all(store_->home())) {
            if (server.name == name) found = server;
        }
    } catch (const std::exception& error) {
        notice.emit(error.what());
        return;
    }
    if (!found) return;
    if (mcp_thread_.joinable()) mcp_thread_.join();
    mcp_busy = name;
    changed.emit();
    const auto alive = alive_;
    mcp_thread_ = std::thread([this, server = *found, alive] {
        std::vector<McpTool> offered;
        std::string problem;
        try {
            offered = mcp::discover(server);
        } catch (const std::exception& error) {
            problem = error.what();
        }
        if (!*alive) return;
        post([this, name = server.name, offered, problem] {
            mcp_busy.clear();
            if (problem.empty()) mcp_offered[name] = offered;
            else notice.emit(name + " did not answer: " + problem);
            changed.emit();
        });
    });
}

void Controller::show_mcp_servers() {
    if (!store_) return;
    if (const std::string unread = mcp::problem(store_->home()); !unread.empty()) {
        notice.emit(unread);
        return;
    }
    // Servers are registered for every project in Mason's data folder; the mason command manages them.
    const std::vector<McpServer> servers = mcp::enabled(store_->home());
    // A project's .mcp.json is offered for import (docs/design/harness-parity.md §11).
    const Session* current = session();
    const std::vector<std::string> offered = current ? mcp::importable(current->workspace, store_->home()) : std::vector<std::string>{};
    const std::string import_hint = offered.empty() ? "" : "\nThis project's .mcp.json lists " + join(offered, ", ") + ". Type /mcp import to register them.";
    if (servers.empty() && !import_hint.empty()) {
        notice.emit("No MCP servers are registered." + import_hint);
        return;
    }
    if (servers.empty()) {
        notice.emit("No MCP servers are registered. In a terminal, run mason and type /mcp add NAME http://127.0.0.1:PORT/mcp (or the full path of a program).");
        return;
    }
    std::string text;
    for (const McpServer& server : servers) {
        text += server.name + ": " + (server.tools.empty() ? std::string("no tools allowed yet") : join(server.tools, ", ")) + "\n";
        if (!server.env.empty()) text += "  environment: " + mcp::variable_names(server) + "\n";
    }
    notice.emit(text + "\nEvery call asks first. Manage servers with /mcp in the mason command." + import_hint);
}

void Controller::undo(bool redo) {
    const Session* current = editable();
    if (!current || running || !store_) return;
    Session updated = *current;
    try {
        const std::optional<UndoResult> result = Agent::undo_latest(updated, *store_, redo);
        if (!result) {
            notice.emit(redo ? "Nothing to redo." : "Nothing to undo in this session.");
            return;
        }
        replace(updated);
        restored_at = std::chrono::steady_clock::now();
        std::string message = std::to_string(result->restored.size()) + (result->restored.size() == 1 ? " file " : " files ") + (redo ? "reapplied." : "put back.");
        if (!result->saved.empty()) message += " " + result->saved;
        if (!result->skipped.empty()) message += " Changed since and left alone: " + join(result->skipped, ", ") + ".";
        if (!result->kept.empty()) message += " Could not be put back: " + result->kept + ".";
        notice.emit(message);
    } catch (const std::exception& error) {
        notice.emit(error.what());
    }
    changed.emit();
}

// ---- the model in use --------------------------------------------------------------------------------------------

DiscoverState& Controller::discover_state() {
    if (!discover_) discover_ = std::make_unique<DiscoverState>(*this, [this](std::function<void()> work) { post(std::move(work), false); });
    return *discover_;
}

void Controller::run_task(Task& task, const std::string& label, TaskWork work) {
    if (task.busy()) return;
    if (task.thread.joinable()) task.thread.join();
    task.label = label;
    task.cancel = make_cancel();
    const CancelToken cancel = task.cancel;
    const auto alive = alive_;
    task.thread = std::thread([this, &task, work = std::move(work), cancel, alive] {
        std::function<void()> done;
        std::string failure;
        try {
            done = work([this, &task, alive](const std::string& text) {
                if (*alive && !text.empty()) post([&task, text] { if (task.busy()) task.label = text; });
            }, cancel);
        } catch (const Cancelled&) {
        } catch (const std::exception& error) {
            failure = error.what();
        }
        if (!*alive) return;
        post([this, &task, done, failure] {
            task.label.clear();
            if (!failure.empty()) notice.emit(failure);
            if (done) done();
        });
    });
    changed.emit();
}

void Controller::after_switch() {
    // The request that waits because its model can't read images carries on with whichever model is in use now.
    if (image_ask() && endpoint && !(*endpoint == run_endpoint_)) answer_images(true);
    send_held();
    changed.emit();
}

void Controller::use(const ModelEndpoint& chosen, const std::string& name) {
    // A model Mason loaded is used as one, whichever list it was picked in.
    if (const ModelServer* own = loaded_.find(chosen)) {
        use_loaded(std::string(own->model.path));
        return;
    }
    loaded_.use_none();
    endpoint = chosen;
    endpoint_name = name;
    load_failure.clear();
    Preferences preferences = Preferences::load();
    preferences.last_endpoint = chosen;
    preferences.save();
    // What the server declares about the model is read once it is connected, and kept with its record.
    const auto alive = alive_;
    std::thread([this, alive, chosen] {
        try {
            abilities::read_server(chosen);
        } catch (const std::exception&) {
        }
        if (*alive) post([] {});
    }).detach();
    after_switch();
}

void Controller::use_loaded(const std::string& path) {
    hub_open.reset();  // another model was picked
    if (!loaded_.use(path)) return;
    show_in_use();
    const ModelServer* now = loaded_.in_use();
    Preferences preferences = Preferences::load();
    preferences.last_endpoint = now->endpoint;
    preferences.last_model_path = now->model.path;
    preferences.last_context = now->context;
    preferences.last_cpu = now->cpu_only;
    preferences.last_cache = now->cache;
    preferences.save();
    load_failure.clear();
    after_switch();
}

bool Controller::drop_removed_servers() {
    servers.erase(std::remove_if(servers.begin(), servers.end(), [](const RunningServer& server) { return !may_connect(server.endpoint.url); }), servers.end());
    if (!endpoint || may_connect(endpoint->url)) return false;
    Preferences preferences = Preferences::load();
    if (preferences.last_endpoint == endpoint) {
        preferences.last_endpoint.reset();
        preferences.save();
    }
    endpoint.reset();
    endpoint_name.clear();
    return true;
}

void Controller::show_in_use() {
    if (const ModelServer* now = loaded_.in_use()) {
        endpoint = now->endpoint;
        endpoint_name = model_card::display_name(now->model);
    } else {
        endpoint.reset();
        endpoint_name.clear();
    }
}

void Controller::pick_model(const LocalModel& model) {
    if (loaded_.find(model.path)) use_loaded(model.path);
    else start_model(model);
}

bool Controller::answering(const ModelServer& server) const {
    if (running && !image_ask() && run_endpoint_ == server.endpoint) return true;
    return chat_running && chat_endpoint_ == server.endpoint;
}

MemoryProfile Controller::raw_profile(const LocalModel& model) const {
    if (hub_open && hub_open->model.path == model.path && hub_open->header) return hub_open->known ? *hub_open->known : hub_open->header->of(hub_open->found.build, hub_open->found.companion);
    if (const auto found = profiles.find(model.path); found != profiles.end()) return found->second;
    MemoryProfile profile;
    profile.unknown = "not read yet";
    profile.weight_bytes = static_cast<double>(model.bytes);
    return profile;
}

MemoryProfile Controller::profile_under(const LocalModel& model, const model_card::Settings& settings, const MemoryReading& where) const {
    return model_card::under(model, raw_profile(model), settings, runtime_path, where);
}

model_card::Room Controller::room_of(const model_card::Room& all, const LocalModel& model, bool as_it_runs) const {
    // With the model's record, as a start judges it, so the card and the start agree on where it goes. Only a choice
    // between cards needs it.
    const std::optional<ModelRecord> record = all.memory.cards.size() > 1 ? records::find(abilities::key_of_file(model.path), home()) : std::nullopt;
    return model_card::room_for(all, model, raw_profile(model), runtime_path, record ? &*record : nullptr, as_it_runs);
}

model_card::Settings Controller::settings_for(const LocalModel& model) const {
    const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path), home());
    const model_card::Room own = room_of(room(), model, false);
    return model_card::remembered(model, [&](const CachePlan& plan) { return profile_under(model, {0, false, plan}, own.memory); }, own.free_for(model.path), Preferences::load(), record ? &*record : nullptr);
}

model_card::Room Controller::room() const {
    model_card::Room room{memory, {}, {}};
    for (const auto& server : loaded_.all()) {
        // Judged where it runs: on its own card, or where PyTorch does.
        const MemoryReading where = server->model.transformers && memory.python ? *memory.python : devices::on(memory, server->devices);
        model_card::Loaded loaded = model_card::loaded(model_card::display_name(server->model), server->model.path,
                                                       [&](const model_card::Settings& settings) { return profile_under(server->model, settings, where); }, settings_of(*server), where, server->devices,
                                                       loaded_.in_use() == server.get());
        room.loaded.push_back(std::move(loaded));
    }
    if (endpoint && !loaded_.in_use()) room.connected = endpoint_name;
    return room;
}

void Controller::read_memory_now() {
    if (reading_memory_) return;
    reading_memory_ = true;
    read_memory_again_ = false;
    const auto alive = alive_;
    std::thread([this, alive] {
        const MemoryReading now = read_memory();
        if (!*alive) return;
        post([this, now] {
            reading_memory_ = false;
            // The engine changed meanwhile: this is what the one before it could use.
            if (read_memory_again_) {
                read_memory_now();
                return;
            }
            memory_read = true;
            // While a model loads it fills the memory: the reading from before says what it will have.
            if (!starting_path.empty() && memory.usable()) return;
            // A small move changes nothing on the pages, so nothing on them blinks (docs/design/model-pages.md §2).
            if (still(memory, now)) return;
            memory = now;
            memory_changed.emit();
        }, false);
    }).detach();
}

void Controller::check_engine() {
    devices::forget(true);
    forget_memory_reading();
    read_memory_again_ = reading_memory_;
    read_memory_now();
}

void Controller::measure_needs(const LocalModel& model, const MemoryReading& where, bool cpu, std::vector<int> sizes) {
    // Not beside a load, which reads the same file and wants the memory.
    if (model.transformers || runtime_path.empty() || !where.usable() || !starting_path.empty() || (!cpu && where.devices.empty())) return;
    std::error_code failure;
    const auto changed_at = fs::last_write_time(runtime_path, failure);
    const std::string key = model.path + "|" + runtime_path + "|" + std::to_string(failure ? 0 : changed_at.time_since_epoch().count()) + "|" + where.devices + (cpu ? "|cpu" : "");
    if (key == needs_key_) {
        measure_files();
        return;
    }
    // The model on the card now comes first: the work under way for another stops, and this is asked for again.
    if (needs_cancel_) {
        needs_cancel_->store(true);
        return;
    }
    needs_key_ = key;
    needs_cancel_ = make_cancel();
    if (needs_thread_.joinable()) needs_thread_.join();
    needs_thread_ = std::thread([this, alive = alive_, cancel = needs_cancel_, path = model.path, server = runtime_path, ids = where.devices, cpu, sizes = std::move(sizes)] {
        for (int size : sizes) {
            if (is_cancelled(cancel)) break;
            if (needs::measure(path, server, ids, cpu, {size}, cancel) && *alive) post([this] { figures++, memory_changed.emit(); }, false);
        }
        if (!*alive) return;
        post([this, cancel] {
            needs_cancel_.reset();
            if (!is_cancelled(cancel)) {
                measure_files();
                return;
            }
            needs_key_.clear();
            memory_changed.emit();
        }, false);
    });
}

void Controller::measure_files() {
    if (needs_cancel_ || runtime_path.empty() || !starting_path.empty() || needs::tool(runtime_path).empty()) return;
    const model_card::Room all = room();
    if (!all.memory.usable()) return;
    std::error_code failure;
    const auto changed_at = fs::last_write_time(runtime_path, failure);
    const std::string engine = runtime_path + "|" + std::to_string(failure ? 0 : changed_at.time_since_epoch().count()) + "|" + all.memory.devices + "|";
    struct File {
        std::string key, path, devices;
        std::vector<int> sizes;
    };
    std::vector<File> files;
    for (const LocalModel& model : local_models) {
        // One whose header isn't read yet waits for the next time.
        const auto profile = profiles.find(model.path);
        if (!model.startable() || model.transformers || profile == profiles.end()) continue;
        std::string key = engine + model.path + "|" + std::to_string(model.bytes);
        if (!files_measured_.insert(key).second) continue;
        files.push_back({std::move(key), model.path, room_of(all, model, false).memory.devices, needs::few_sizes(profile->second)});
    }
    if (files.empty()) return;
    needs_cancel_ = make_cancel();
    if (needs_thread_.joinable()) needs_thread_.join();
    needs_thread_ = std::thread([this, alive = alive_, cancel = needs_cancel_, server = runtime_path, cpu = !all.memory.gpu, files = std::move(files)] {
        std::vector<std::string> left;
        for (const File& file : files) {
            if (!is_cancelled(cancel) && needs::measure(file.path, server, file.devices, cpu, file.sizes, cancel) && *alive) post([this] { figures++, memory_changed.emit(); }, false);
            if (is_cancelled(cancel)) left.push_back(file.key);
        }
        if (!*alive) return;
        post([this, cancel, left = std::move(left)] {
            needs_cancel_.reset();
            for (const std::string& key : left) files_measured_.erase(key);
            // Stopped for another model on the card, which is asked for again.
            if (is_cancelled(cancel)) memory_changed.emit();
        }, false);
    });
}

const DeclaredAbilities& Controller::declared(const LocalModel& model) const {
    // What a server declares is written down once it has loaded (model-declared.json), and what the engine is too old
    // for in runtime-check.json: everything is read again then, and with another engine.
    std::error_code failure;
    long long stamp = static_cast<long long>(std::hash<std::string>{}(runtime_path) >> 2);
    for (const char* file : {"model-declared.json", "runtime-check.json"}) {
        const auto written = fs::last_write_time(home() / file, failure);
        stamp = static_cast<long long>(static_cast<unsigned long long>(stamp) * 31 + (failure ? 0 : static_cast<unsigned long long>(written.time_since_epoch().count())));
    }
    if (stamp != declared_stamp_) {
        declared_stamp_ = stamp;
        declared_.clear();
    }
    const auto found = declared_.find(model.path);
    if (found != declared_.end()) return found->second;
    DeclaredAbilities read;
    try {
        read = abilities::known(model, home());
    } catch (const std::exception&) {
    }
    return declared_[model.path] = read;
}

bool Controller::model_thinks() const {
    if (const ModelServer* now = loaded_.in_use()) return declared(now->model).thinks();
    if (!endpoint) return false;
    const std::optional<DeclaredAbilities> said = abilities::remembered(abilities::key_for(*endpoint), home());
    return said && said->thinks();
}

void Controller::start_remembered() {
    const Preferences preferences = Preferences::load();
    // A server the last session used that still listens is adopted once /health says it is ready.
    const auto local = [](const std::string& url) { return starts_with(url, "http://127.0.0.1:") || starts_with(url, "http://localhost:"); };
    if (preferences.last_endpoint && local(preferences.last_endpoint->url) && local_port_open(preferences.last_endpoint->url)) {
        const ModelEndpoint remembered = *preferences.last_endpoint;
        run_task(adopt_task_, "Checking that " + remembered.model + " answers…", [this, remembered](const auto&, const CancelToken& cancel) -> std::function<void()> {
            try {
                wait_until_ready(remembered, std::chrono::steady_clock::now() + std::chrono::seconds(30), cancel, nullptr, nullptr, false);
            } catch (const Cancelled&) {
                throw;
            } catch (const std::exception&) {
                // It did not answer. The scan's choice is made again (a found server, or the model used last), since
                // the scan running beside this one left the choice to it.
                return [this] {
                    if (!endpoint && starting_path.empty()) refresh_models(true);
                };
            }
            return [this, remembered] {
                if (endpoint || !starting_path.empty()) return;
                endpoint = remembered;
                endpoint_name = remembered.model;
                notice.emit(model_words::picked(endpoint_name, model_words::kPickRecent));
            };
        });
        return;
    }
    // Otherwise the model used last starts now, without waiting for the scan.
    if (preferences.last_model_path.empty() || runtime_path.empty()) return;
    std::error_code failure;
    const fs::path file(preferences.last_model_path);
    if (!fs::is_regular_file(file, failure) || to_lower(file.extension().string()) != ".gguf") return;
    const LocalModel last{file.stem().string(), file.string(), static_cast<int64_t>(fs::file_size(file, failure)), "Remembered"};
    if (!last.startable()) return;
    start_model(last, {preferences.last_context, preferences.last_cpu, preferences.last_cache});
}

/// The model servers answering on this computer, with the one used last.
static std::vector<RunningServer> running_servers() {
    std::vector<RunningServer> found = detect_servers();
    // The endpoint used last may be on a port the scan does not cover (a server the user started themselves).
    const Preferences remembered = Preferences::load();
    if (remembered.last_endpoint && std::none_of(found.begin(), found.end(), [&](const RunningServer& s) { return s.endpoint == *remembered.last_endpoint; })) {
        const auto listed = OpenAIClient::models(remembered.last_endpoint->url);
        if (listed && std::find(listed->begin(), listed->end(), remembered.last_endpoint->model) != listed->end()) found.insert(found.begin(), {"Local server", *remembered.last_endpoint});
    }
    return found;
}

void Controller::look_for_servers() {
    if (servers_looking) return;
    servers_looking = true;
    const auto alive = alive_;
    std::thread([this, alive] {
        const std::vector<RunningServer> found = running_servers();
        if (!*alive) return;
        post([this, found] {
            servers_looking = false;
            servers_known = true;
            servers = found;
        });
    }).detach();
    changed.emit();
}

void Controller::refresh_models(bool start_last_if_needed) {
    const std::optional<ModelEndpoint> current = endpoint;
    const std::string known_library = runtime_library_path_;
    // The scan has its own thread, so a model can start or be adopted while it runs.
    if (scanning_) {
        scan_again_ = true;
        return;
    }
    scanning_ = true;
    if (scan_thread_.joinable()) scan_thread_.join();
    scan_cancel_ = make_cancel();
    const bool show_last = models_checked_at == 0;
    const auto alive = alive_;
    auto work = [this, start_last_if_needed, current, known_library, show_last, alive](const CancelToken& cancel) -> std::function<void()> {
        // The models from last time are there at once; the check below decides what stays.
        if (show_last) {
            try {
                if (const auto last = last_models(); last && !last->models.empty()) {
                    std::map<std::string, MemoryProfile> kept;
                    for (const LocalModel& model : last->models) {
                        abilities::known(model);
                        kept[model.path] = read_profile(model);
                    }
                    if (*alive) {
                        post([this, last = *last, kept] {
                            if (models_checked_at != 0) return;
                            companions = companion_files(last.models);
                            local_models = last.models;
                            profiles = kept;
                            models_checked_at = last.at;
                        });
                    }
                }
            } catch (const std::exception&) {
            }
        }
        std::vector<RunningServer> found = running_servers();
        std::vector<LocalModel> files = look_for_models();
        // Models from the Hugging Face cache name their repository; its card is fetched once and kept.
        try {
            abilities::fetch_cards(files);
        } catch (const std::exception&) {
        }
        // Headers (and their chat templates) are read here, off the main loop; the pages then read the cached results.
        for (const LocalModel& model : files) {
            try {
                abilities::known(model);
            } catch (const std::exception&) {
            }
        }
        // Metadata only: headers are read, never the weights.
        std::map<std::string, MemoryProfile> read;
        for (const LocalModel& model : files) read[model.path] = read_profile(model);
        const MemoryReading free = read_memory();
        std::string runtime = llama::find();
        const Preferences remembered = Preferences::load();
        // What this llama.cpp build can load, read once per build.
        std::shared_ptr<const llama::Library> library;
        if (!runtime.empty() && runtime != known_library) library = std::make_shared<const llama::Library>(llama::read_library(runtime));
        // A server already running is adopted only once it is healthy and has answered a real reply.
        auto listed_now = [&](const ModelEndpoint& wanted) { return std::any_of(found.begin(), found.end(), [&](const RunningServer& s) { return s.endpoint == wanted; }); };
        std::optional<RunningServer> adopted;
        if (!(current && listed_now(*current))) {
            std::vector<RunningServer> candidates;
            if (remembered.last_endpoint && listed_now(*remembered.last_endpoint)) candidates.push_back({"", *remembered.last_endpoint});
            for (const RunningServer& item : found) {
                if (candidates.size() < 2 && std::none_of(candidates.begin(), candidates.end(), [&](const RunningServer& c) { return c.endpoint == item.endpoint; })) candidates.push_back(item);
            }
            for (const RunningServer& candidate : candidates) {
                try {
                    wait_until_ready(candidate.endpoint, std::chrono::steady_clock::now() + std::chrono::minutes(2), cancel, nullptr, nullptr, false);  // /health only
                    adopted = candidate;
                    break;
                } catch (const Cancelled&) {
                    throw;
                } catch (const std::exception&) {
                    // Not answering yet: not called ready.
                }
            }
        }
        return [this, found, files, read, free, runtime, start_last_if_needed, library, adopted] {
            servers = found;
            servers_known = true;
            models_checked_at = std::time(nullptr);
            companions = companion_files(files);
            local_models = files;
            profiles = read;
            if (starting_path.empty() || !memory.usable()) memory = steady(memory, free);
            memory_read = true;
            runtime_path = runtime;
            if (library) {
                runtime_library_ = library;
                runtime_library_path_ = runtime;
            } else if (runtime.empty()) {
                runtime_library_.reset();
                runtime_library_path_.clear();
            }
            const llama::CheckState last = llama::load_check(data_home());
            runtime_update = llama::update_for(runtime_path, last);
            runtime_checked_at = last.checked_at;
            // A model whose program ended on its own is no longer loaded.
            const bool own = endpoint && loaded_.find(*endpoint);
            if (loaded_.drop_ended() && own && !loaded_.find(*endpoint)) show_in_use();
            auto listed = [&](const ModelEndpoint& wanted) { return std::any_of(found.begin(), found.end(), [&](const RunningServer& s) { return s.endpoint == wanted; }); };
            if (endpoint && (loaded_.find(*endpoint) || listed(*endpoint))) return;
            // A model started meanwhile, or started at launch beside this scan, is not replaced.
            if (!starting_path.empty() || adopt_task_.busy()) return;
            if (!loaded_.empty()) {
                use_loaded(std::string(loaded_.all().back()->model.path));
                return;
            }
            const Preferences preferences = Preferences::load();
            if (adopted) {
                endpoint = adopted->endpoint;
                endpoint_name = adopted->endpoint.model;
                // Say which model was picked and why, so a run never starts on a model nobody chose without a word.
                const bool recent = preferences.last_endpoint && *preferences.last_endpoint == adopted->endpoint;
                notice.emit(model_words::picked(endpoint_name, recent ? model_words::kPickRecent : model_words::kPickRunning));
                return;
            }
            endpoint.reset();
            endpoint_name.clear();
            // With nothing answering at launch, restart the model used last.
            if (start_last_if_needed && !runtime.empty() && found.empty() && load_failure.empty()) {
                for (const LocalModel& model : files) {
                    if (model.path == preferences.last_model_path) {
                        const model_card::Settings settings{preferences.last_context, preferences.last_cpu, preferences.last_cache};
                        post([this, last = model, settings] { start_model(last, settings); });
                        break;
                    }
                }
            }
        };
    };
    const CancelToken cancel = scan_cancel_;
    scan_thread_ = std::thread([this, work, cancel, alive] {
        std::function<void()> done;
        try {
            done = work(cancel);
        } catch (const std::exception&) {
        }
        if (!*alive) return;
        post([this, done] {
            scanning_ = false;
            if (done) done();
            if (scan_again_) {
                scan_again_ = false;
                refresh_models();
            }
        });
    });
    changed.emit();
}

void Controller::start_model(const LocalModel& model, model_card::Settings settings, bool alongside, bool remember) {
    hub_open.reset();  // another model was picked
    waiting_load_.reset();
    const std::string name = model_card::display_name(model);
    // Another load is on its way: the latest choice wins.
    if (load_task_.busy()) {
        next_load_ = [this, model, settings, alongside, remember] { start_model(model, settings, alongside, remember); };
        load_task_.cancel->store(true);
        return;
    }
    if (engine_task_.busy()) {
        notice.emit("Load " + name + " again when llama.cpp is ready.");
        return;
    }
    if (!model.startable()) {
        notice.emit(name + " can't be loaded. " + model.verdict() + ".");
        return;
    }
    // The build is gone when the terminal installed another one and that has answered since.
    if (std::error_code missing; !runtime_path.empty() && !fs::exists(runtime_path, missing)) runtime_path = llama::find();
    // Transformers weights run through Python, not llama.cpp.
    if (runtime_path.empty() && !model.transformers) {
        notice.emit("Install llama.cpp first; it runs GGUF models.");
        return;
    }
    // Every load path checks first that this llama.cpp can run the model's architecture.
    if (const PickState pick = pick_state(model.path); pick.kind != PickState::Kind::Selectable) {
        load_failure_model = name;
        load_failure = pick.kind == PickState::Kind::NeedsRuntime ? runtime_too_old_text(profiles.count(model.path) ? profiles.at(model.path).architecture : "") : pick.text;
        notice.emit(pick.text);
        changed.emit();
        return;
    }
    // A request keeps the model it started with until it ends: what would stop that model waits for it.
    const ModelServer* replaced = alongside ? nullptr : loaded_.in_use();
    const ModelServer* same = loaded_.find(model.path);
    if ((replaced && answering(*replaced)) || (same && answering(*same))) {
        waiting_load_ = WaitingLoad{model, settings, alongside, remember};
        notice.emit(name + " loads when the running request ends.");
        changed.emit();
        return;
    }
    if (settings.context <= 0 && memory.usable()) settings = settings_for(model);
    if (adopt_task_.busy()) adopt_task_.cancel->store(true);
    // A connected server's model is used again when this one doesn't start.
    const bool connected = endpoint && !loaded_.find(*endpoint);
    const std::optional<ModelEndpoint> before = connected ? endpoint : std::nullopt;
    const std::string before_name = endpoint_name;
    if (image_ask() && replaced) paused_model_ = WaitingLoad{replaced->model, settings_of(*replaced), false, false};
    // The one it replaces is stopped first, so both never hold memory at once.
    loaded_.make_room(model.path, alongside);
    forget_memory_reading();
    if (!alongside || (endpoint && !connected && !loaded_.find(*endpoint))) {
        endpoint.reset();
        endpoint_name.clear();
    }
    if (needs_cancel_) needs_cancel_->store(true);  // the load reads the same file and wants the memory
    starting_path = model.path;
    starting_stage = kStartStages[0];
    starting = settings;
    load_failure.clear();
    load_failure_model.clear();
    load_percent = -1;
    const std::string runtime = runtime_path;
    const auto alive = alive_;
    // Ends a load that did not finish: what still runs is used again.
    auto gave_up = [this, before, before_name] {
        starting_path.clear();
        starting_stage.clear();
        load_percent = -1;
        if (!endpoint && before) {
            endpoint = before;
            endpoint_name = before_name;
        } else if (!endpoint && loaded_.in_use()) {
            show_in_use();
        }
        read_memory_now();
        // The newer choice that cancelled this one starts now, and what waited for a model waits for that one. Otherwise it
        // goes back where it was typed.
        const auto next = std::exchange(next_load_, nullptr);
        if (next) next();
        if (starting_path.empty()) held.give_back(drafts);
        if (!next && image_ask()) {
            // The request still waits: the model it was using comes back for it.
            if (endpoint) after_switch();
            else if (const auto back = std::exchange(paused_model_, std::nullopt)) start_model(back->model, back->settings);
            else answer_images(false);
        }
    };
    run_task(load_task_, "Loading " + name, [=, this](const auto&, const CancelToken& cancel) -> std::function<void()> {
        std::shared_ptr<ModelServer> started;
        try {
            // Every size is placed for this engine and the memory free now, not where it once ran or where the card put it
            // a while ago. One placed by hand stays as it is.
            const model_card::Settings chosen = model_card::placed_again(model, runtime, settings);
            if (*alive) post([this, chosen, path = model.path] { if (starting_path == path) starting = chosen; });
            started = ModelServer::start(model, runtime, chosen.context, chosen.cpu, [&](const std::string& line) {
                if (const int percent = mason::load_percent(line); percent >= 0 && *alive) post([this, percent] { load_percent = percent; });
            }, cancel, [this, alive](int stage) {
                if (*alive) post([this, stage] { if (!starting_path.empty()) starting_stage = kStartStages[std::clamp(stage, 0, 3)]; });
            }, chosen.cache);
        } catch (const Cancelled&) {
            return gave_up;
        } catch (const std::exception& error) {
            // The server it started has already stopped; the chip turns red with the reason.
            const std::string reason = error.what();
            return [this, gave_up, reason, name] {
                load_failure = reason;
                load_failure_model = name;
                notice.emit(reason);
                gave_up();
            };
        }
        return [=, this] {
            starting_path.clear();
            starting_stage.clear();
            load_percent = -1;
            loaded_.add(started, alongside);
            // Beside a connected server's model, the one in use stays in use.
            if (alongside && endpoint && !loaded_.find(*endpoint)) loaded_.use_none();
            else show_in_use();
            const bool in_use = loaded_.in_use() == started.get();
            Preferences preferences = Preferences::load();
            if (in_use) {
                preferences.last_endpoint = started->endpoint;
                preferences.last_model_path = model.path;
                preferences.last_context = started->context;
                preferences.last_cpu = started->cpu_only;
                preferences.last_cache = started->cache;
            }
            if (remember) {
                // A placement made by hand in the terminal stays one while it is loaded unchanged.
                const auto before = preferences.setups.find(model.path);
                const bool by_hand = before != preferences.setups.end() && before->second.by_hand && before->second.cpu == started->cpu_only && before->second.cache.kv == started->cache.kv &&
                                     before->second.cache.layers == started->cache.layers && before->second.cache.experts_out == started->cache.experts_out;
                preferences.setups[model.path] = {started->context, started->cpu_only, started->cache, by_hand};
            }
            try {
                preferences.save(remember);
            } catch (const std::exception& error) {
                notice.emit(error.what());
            }
            if (in_use) model_ready_now();
            // Started at a smaller size than asked, because the larger one did not fit (docs/design/run-fixes.md §3).
            if (!started->note.empty()) notice.emit(started->note);
            // Without its picture reader: a newer llama.cpp is looked for now, past the stable release.
            if (!started->reader_note.empty()) {
                notice.emit(started->reader_note);
                check_runtime();
            }
            after_switch();
            read_memory_now();
            refresh_models();
            if (auto next = std::exchange(next_load_, nullptr)) next();
        };
    });
}

void Controller::start_waiting() {
    if (!waiting_load_) return;
    const WaitingLoad wanted = *waiting_load_;
    if (const ModelServer* now = loaded_.in_use(); now && !wanted.alongside && answering(*now)) return;
    if (const ModelServer* same = loaded_.find(wanted.model.path); same && answering(*same)) return;
    start_model(wanted.model, wanted.settings, wanted.alongside, wanted.remember);
}

void Controller::unload(const std::string& path) {
    const ModelServer* server = loaded_.find(path);
    if (!server) return;
    const std::string name = model_card::display_name(server->model);
    if (answering(*server) || (running && run_endpoint_ == server->endpoint)) {
        notice.emit(name + " is answering a request. Stop it or let it finish before you unload.");
        return;
    }
    const bool in_use = loaded_.in_use() == server;
    loaded_.unload(path);
    forget_memory_reading();
    if (in_use) {
        show_in_use();
        if (endpoint) notice.emit(endpoint_name + " is in use now.");
    }
    read_memory_now();
    changed.emit();
}

void Controller::trash_model(const LocalModel& model) {
    if (loaded_.find(model.path) || starting_path == model.path) {
        notice.emit("Unload " + model_card::display_name(model) + " before moving it to the Trash.");
        return;
    }
    // Every part of a split model goes, and in the Hugging Face cache the stored file behind each link too.
    const std::vector<fs::path> paths = trash_paths(model);
    std::string problem;
    for (const fs::path& path : paths) {
        GFile* file = g_file_new_for_path(path.c_str());
        GError* error = nullptr;
        if (!g_file_trash(file, nullptr, &error)) {
            if (problem.empty()) problem = error ? error->message : "The file could not be moved to the Trash.";
            if (error) g_error_free(error);
        }
        g_object_unref(file);
    }
    notice.emit(problem.empty() ? "Moved " + model.name + " to the Trash." : model.name + " was not fully moved to the Trash: " + problem);
    // Its download is forgotten too, so it is not offered again.
    try {
        downloads::forget_files(paths, home());
    } catch (const std::exception&) {
    }
    refresh_downloads();
    refresh_models();
}

void Controller::install_runtime() {
    // With a llama.cpp already here this is the update, which keeps the old build until the new one has answered, and offers
    // to reload.
    if (!runtime_path.empty()) {
        update_runtime();
        return;
    }
    run_task(engine_task_, "Finding the current llama.cpp release…", [this](const auto& progress, const CancelToken& cancel) -> std::function<void()> {
        const llama::Release release = llama::latest(cancel);
        const std::string path = install_engine(release, progress, cancel);
        return [this, path] {
            runtime_path = path;
            runtime_update.reset();
            notice.emit("llama.cpp is installed.");
            refresh_models();
        };
    });
}

// ---- models on Hugging Face ----------------------------------------------------------------------------------------

double Controller::room_for_download() const {
    // A model that fits on none of two cards alone runs on both.
    model_card::Room all = room();
    if (all.memory.gpu && !all.memory.shared) all.memory = devices::together(all.memory).value_or(all.memory);
    const MemoryReading free = all.free_for("");
    return std::max(0.0, free.free_bytes - std::max(0.5 * kGiB, free.total_bytes * 0.06));
}

void Controller::search(const std::string& query) {
    const std::string text = trim(query);
    hub_wanted_ = text;
    if (hub_task_.busy()) {
        // The latest words win: the search under way stops and this one follows it.
        if (text != hub_query) hub_task_.cancel->store(true);
        return;
    }
    if (text == hub_query && hub_problem.empty()) return;
    hub_query = text;
    hub_found.clear();
    hub_problem.clear();
    if (text.empty()) {
        changed.emit();
        return;
    }
    const double usable = room_for_download();
    const bool gpu = memory.gpu;
    const auto alive = alive_;
    run_task(hub_task_, "Searching Hugging Face", [this, text, usable, gpu, shared = memory.shared, alive](const auto&, const CancelToken& cancel) -> std::function<void()> {
        std::string problem;
        try {
            int read = 0;
            for (const HubModel& result : hub_search(text, cancel)) {
                // Mason downloads GGUF files, and reads at most eight repositories for one search.
                if (!result.is_gguf() || result.gated) continue;
                if (++read > 8) break;
                try {
                    HubRepository repository = hub_inspect(result.id, cancel);
                    if (!repository.entry.is_object()) repository.entry = result.entry;
                    if (const auto found = models_view::found_on_hub(repository, usable, gpu, shared); found && *alive) post([this, found, text] { if (hub_query == text) hub_found.push_back(*found); });
                } catch (const Cancelled&) {
                    throw;
                } catch (const std::exception&) {
                    // One repository that can't be read does not stop the others.
                }
            }
        } catch (const Cancelled&) {
        } catch (const std::exception&) {
            problem = "Hugging Face didn't answer. Check your connection and try again.";
        }
        return [this, text, problem] {
            if (hub_wanted_ != text) search(hub_wanted_);
            else hub_problem = problem;
        };
    });
}

void Controller::find_suggestions() {
    if (hub_task_.busy() || suggestions_read_) return;
    suggestions_read_ = true;
    const double usable = room_for_download();
    const bool gpu = memory.gpu;
    run_task(hub_task_, "Finding models for this computer", [this, usable, gpu, shared = memory.shared](const auto& progress, const CancelToken& cancel) -> std::function<void()> {
        std::vector<models_view::Found> found;
        try {
            for (const models_view::Pick& pick : models_view::choose_picks(models_view::load_candidates(progress, cancel), models_view::read_machine(), {}, {}, {}, "")) {
                if (const auto item = models_view::found_on_hub(pick.repository, usable, gpu, shared)) found.push_back(*item);
                if (found.size() == 5) break;
            }
        } catch (const std::exception&) {
            // Offline, or a search took over: the box still searches.
        }
        return [this, found] {
            suggestions = found;
            if (!hub_wanted_.empty()) search(hub_wanted_);
        };
    });
}

const LocalModel* Controller::on_this_computer(const models_view::Found& found) const {
    const std::string name = fs::path(found.build.files().front().file).filename().string();
    const auto here = std::find_if(local_models.begin(), local_models.end(), [&](const LocalModel& model) { return model.startable() && model.bytes == found.build.bytes && fs::path(model.path).filename() == name; });
    return here == local_models.end() ? nullptr : &*here;
}

std::pair<std::string, bool> Controller::get_words(const models_view::Found& found) const {
    const UnfinishedDownload job = downloads::prepare(found.repository, found.build, found.companion, false);
    const std::string key = job.key();
    if (download && download->key == key) return {"Downloading · " + std::to_string(static_cast<int>(download->fraction * 100)) + "%", false};
    // Every file is there at its full size: the scan that finds it may still be under way.
    if (on_this_computer(found) || downloads::complete(job)) return {"On this computer", false};
    for (const UnfinishedDownload& item : paused_downloads) {
        if (item.key() == key) return {item.running() ? "Downloading" : item.problem.empty() ? "Paused" : "Needs attention", false};
    }
    return {"Get · " + models_view::gb_text(found.bytes), true};
}

void Controller::open_on_card(const models_view::Found& found) {
    hub_open = HubModelOpen{found, hub::stand_in(found.repository, found.build), std::nullopt, std::nullopt, false, ++hub_turn_};
    if (header_task_.busy()) header_task_.cancel->store(true);  // this one follows it
    else read_open_header();
}

void Controller::know_open() {
    if (!hub_open) return;
    DiscoverState& state = discover_state();
    if (const discover::Model* family = state.family_of(hub_open->found.repository.id)) hub_open->known = state.known(*family, hub_open->found.build);
}

void Controller::read_open_header() {
    if (!hub_open || hub_open->header || hub_open->failed) return;
    know_open();
    models_view::Found from = hub_open->found;
    // The header that was read to work out what fits says it for every build beside it, so it isn't read again for each.
    if (hub_open->known) {
        const discover::Model* family = discover_state().family_of(from.repository.id);
        if (const std::vector<HubBuild> builds = family ? discover::runnable(family->build) : std::vector<HubBuild>(); !builds.empty()) from.build = builds.front();
    }
    run_task(header_task_, "Reading the file on Hugging Face", [this, found = std::move(from), turn = hub_open->turn](const auto&, const CancelToken& cancel) -> std::function<void()> {
        std::optional<hub::Header> header;
        try {
            header = hub::read(found.repository, found.build, cancel);
        } catch (const std::exception&) {
            // The card says it couldn't be read, unless another one was opened meanwhile.
        }
        return [this, turn, header] {
            if (!hub_open) return;
            if (hub_open->turn != turn) {
                read_open_header();
                return;
            }
            hub_open->header = header;
            hub_open->failed = !header;
        };
    });
}

const generation::Defaults& Controller::generation_defaults() {
    const std::string path = loaded_.in_use() ? loaded_.in_use()->model.path : "";
    const auto now = std::chrono::steady_clock::now();
    if (!(defaults_of_ == endpoint) || defaults_path_ != path) {
        // What another model said is not for this one: an answer on its way for it is not waited for.
        defaults_ = {};
        defaults_of_ = endpoint;
        defaults_path_ = path;
        defaults_at_ = {};
        if (defaults_task_.busy()) defaults_task_.cancel->store(true);
    }
    if (!endpoint || defaults_task_.busy() || (defaults_at_ != std::chrono::steady_clock::time_point{} && now - defaults_at_ < std::chrono::seconds(30))) return defaults_;
    defaults_at_ = now;
    run_task(defaults_task_, "Reading the generation settings", [this, asked = *endpoint, path](const auto&, const CancelToken& cancel) -> std::function<void()> {
        const generation::Defaults found = generation::defaults(asked, path, cancel);
        return [this, asked, path, found, cancel] {
            if (!is_cancelled(cancel) && defaults_of_ && *defaults_of_ == asked && defaults_path_ == path) defaults_ = found;
        };
    });
    return defaults_;
}

// ---- downloads -----------------------------------------------------------------------------------------------------

void Controller::fetch(const models_view::Found& found) {
    if (download) {
        notice.emit("One download at a time. " + found.name + " can start when " + download->name + " is done.");
        return;
    }
    run_download(downloads::prepare(found.repository, found.build, found.companion, false));
}

void Controller::run_download(const UnfinishedDownload& job) {
    if (download) return;
    const auto alive = alive_;
    // It shows at once, before the first bytes arrive.
    DownloadState first;
    first.name = job.name;
    first.key = job.key();
    first.done = job.done();
    first.total = job.total();
    first.fraction = first.total > 0 ? static_cast<double>(first.done) / static_cast<double>(first.total) : 0;
    paused_downloads.erase(std::remove_if(paused_downloads.begin(), paused_downloads.end(), [&](const UnfinishedDownload& item) { return item.key() == job.key(); }), paused_downloads.end());
    const fs::path folder = home();
    download = first;
    download_job_ = job;
    run_task(download_task_, "Downloading " + job.name, [this, job, alive, folder](const auto&, const CancelToken& cancel) -> std::function<void()> {
        // The speed is that of the connection there is now: it leaves out the bytes a resume found on disk, and a wait
        // starts the measure again.
        auto began = std::chrono::steady_clock::now();
        int64_t had = job.done();
        auto last = began - std::chrono::seconds(1);
        DownloadState state;
        state.name = job.name;
        state.key = job.key();
        state.done = had;
        state.total = job.total();
        auto show = [&] {
            const auto now = std::chrono::steady_clock::now();
            last = now;
            state.fraction = state.total > 0 ? static_cast<double>(state.done) / static_cast<double>(state.total) : 0;
            const double seconds = std::chrono::duration<double>(now - began).count();
            state.bytes_per_second = seconds > 1 ? static_cast<double>(std::max<int64_t>(0, state.done - had)) / seconds : 0;
            state.seconds_left = state.bytes_per_second > 0 ? static_cast<double>(state.total - state.done) / state.bytes_per_second : -1;
            post([this, state] {
                if (!download) return;
                const bool pausing = download->pausing;
                download = state;
                download->pausing = pausing;
            });
        };
        auto report = [&](int64_t done, int64_t all) {
            if (done < state.done) had = done;
            state.done = done;
            state.total = all;
            if (std::chrono::steady_clock::now() - last >= std::chrono::milliseconds(250) && *alive) show();
        };
        auto note = [&](const std::string& text) {
            state.note = text;
            began = std::chrono::steady_clock::now();
            had = state.done;
            if (*alive) show();
        };
        try {
            downloads::run(job, report, cancel, folder, downloads::Source(), note);
        } catch (const Cancelled&) {
            return [this] {
                download.reset();
                refresh_downloads();
            };
        } catch (const std::exception& error) {
            // Paused, or stopped by a problem: it stays in the list with Resume or Retry.
            return [this, why = std::string(error.what())] {
                download.reset();
                notice.emit(why);
                refresh_downloads();
            };
        }
        return [this, name = job.name, folder = job.folder] {
            download.reset();
            const auto& running = loaded_.all();
            const bool loaded = !folder.empty() && std::any_of(running.begin(), running.end(), [&](const auto& server) { return fs::path(server->model.path).parent_path() == folder; });
            notice.emit(folder.empty() ? name + " is downloaded and checked. Find it in Models." : name + " is updated." + (loaded ? std::string(" ") + ModelUpdate::kNextTime : ""));
            if (!folder.empty()) {
                // The same name is another file now, so what was measured of it is measured again.
                if (!needs_cancel_) needs_key_.clear();
                std::erase_if(files_measured_, [&](const std::string& key) { return key.find(folder.string()) != std::string::npos; });
            }
            refresh_downloads();
            refresh_models();
        };
    });
}

void Controller::refresh_downloads() {
    std::vector<UnfinishedDownload> found;
    try {
        // One whose files are all here already is done, not paused: it leaves the list.
        downloads::prune(home());
        for (UnfinishedDownload& item : downloads::unfinished(home())) {
            if (download && item.key() == download->key) continue;
            found.push_back(std::move(item));
        }
    } catch (const std::exception&) {
    }
    paused_downloads = found;
    changed.emit();
}

void Controller::pause_download() {
    if (!download || download->pausing) return;
    download->pausing = true;
    // The download stops within a second and keeps its partial file.
    downloads::request_stop(download->key, "pause", home());
    changed.emit();
}

void Controller::resume_download(const std::string& key) {
    for (const UnfinishedDownload& item : downloads::unfinished(home())) {
        if (item.key() != key) continue;
        if (item.running()) notice.emit(item.name + " is downloading in another Mason window.");
        else if (download) notice.emit("One download at a time. " + item.name + " can go on when " + download->name + " is done.");
        else run_download(item);
        return;
    }
    refresh_downloads();
}

void Controller::cancel_download(const std::string& key) {
    downloads::request_stop(key, "cancel", home());
    if (!download || download->key != key) refresh_downloads();
}

std::vector<model_panels::Job> Controller::download_jobs() const {
    std::vector<model_panels::Job> jobs;
    if (download) jobs.push_back({model_panels::Job::State::Downloading, static_cast<double>(download->done), static_cast<double>(download->total)});
    for (const UnfinishedDownload& item : paused_downloads) jobs.push_back(model_panels::job_of(item));
    return jobs;
}

model_panels::Disk Controller::download_disk() const { return model_panels::disk(model_panels::free_bytes(), download_jobs(), model_panels::runnable_sizes(local_models, companions)); }

// ---- newer versions of the models that are here ----------------------------------------------------------------------

std::optional<ModelUpdate> Controller::newer_of(const LocalModel& model) { return model_updates_.of(model, local_models); }

std::optional<UnfinishedDownload> Controller::newer_coming(const LocalModel& model) {
    if (download && download_job_) {
        if (const auto running = model_updates_.coming(model, {*download_job_})) return running;
    }
    return model_updates_.coming(model, paused_downloads);
}

void Controller::look_for_newer() {
    const auto now = std::chrono::steady_clock::now();
    if (newer_task_.busy() || scanning_ || local_models.empty() || (newer_scan_ == models_checked_at && now - newer_looked_ < std::chrono::minutes(10))) return;
    newer_looked_ = now;
    newer_scan_ = models_checked_at;
    run_task(newer_task_, "Looking for newer versions of your models", [this, models = local_models](const auto&, const CancelToken& cancel) -> std::function<void()> {
        model_updates_.check(models, cancel);
        return nullptr;
    });
}

void Controller::get_newer(const LocalModel& model) {
    if (get_newer_task_.busy()) return;
    const std::optional<ModelUpdate> known = newer_of(model);
    if (!known) return;
    const std::string name = model_card::display_name(model);
    if (download) {
        notice.emit("One download at a time. " + name + " can be updated when " + download->name + " is done.");
        return;
    }
    getting_newer = model.path;
    run_task(get_newer_task_, "Asking Hugging Face", [this, model, id = known->repository](const auto&, const CancelToken& cancel) -> std::function<void()> {
        std::optional<HubRepository> now;
        std::string problem;
        try {
            now = model_updates_.ask(id, cancel);
        } catch (const HubMissing&) {
            problem = id + " isn’t on Hugging Face any more.";
        } catch (const std::exception&) {
            problem = "Hugging Face didn’t answer. Try again in a few minutes.";
        }
        return [this, model, now, problem] {
            getting_newer.clear();
            if (!problem.empty()) notice.emit(problem);
            else if (const auto newer = model_updates_.newer(model, *now, local_models); newer && !download) run_download(newer->download(*now));
        };
    });
}

// ---- trying a model ------------------------------------------------------------------------------------------------

void Controller::test_speed() {
    if (!endpoint || speed_testing) return;
    if (speed_thread_.joinable()) speed_thread_.join();
    speed_testing = true;
    const ModelEndpoint target = *endpoint;
    const auto alive = alive_;
    speed_thread_ = std::thread([this, target, alive, folder = home(), name = endpoint_name] {
        double speed = 0;
        bool failed = false;
        try {
            OpenAIClient client(target);
            client.add_extra_body({{"max_tokens", records::kSpeedTokens}});
            ChatMessage ask;
            ask.role = "user";
            ask.content = records::kSpeedPrompt;
            // The server's own timing of the reply, as on Windows and macOS.
            speed = client.complete({ask}, {}, [](const std::string&) {}, nullptr).tokens_per_second;
            // Kept with the model's record, so the card, Files and the terminal all show the same number.
            records::record_speed(folder, abilities::key_for(target), name, speed);
        } catch (const std::exception&) {
            failed = true;
        }
        if (!*alive) return;
        post([this, speed, failed] {
            speed_testing = false;
            if (failed) notice.emit(records::kSpeedFailed);
            else if (speed <= 0) notice.emit(records::kSpeedUnsaid);
        });
    });
    changed.emit();
}

// ---- a model that can't read images --------------------------------------------------------------------------------

std::optional<model_card::ImageModel> Controller::image_model() const { return model_card::image_model(local_models, profiles, room(), home()); }

void Controller::switch_for_images() {
    if (!image_ask()) return;
    const std::optional<model_card::ImageModel> found = image_model();
    if (!found) return;
    if (found->loaded) {
        use_loaded(found->model.path);
        return;
    }
    // The size the card named, unless this model has settings of its own that Mason remembers.
    const bool has_own = Preferences::load().setups.count(found->model.path) > 0;
    start_model(found->model, has_own ? settings_for(found->model) : model_card::Settings{found->context, false, {}});
}

void Controller::answer_images(bool switched) {
    if (!image_ask()) return;
    if (switched && endpoint && approval->switched) {
        *approval->switched = *endpoint;
        run_endpoint_ = *endpoint;
    }
    paused_model_.reset();
    answer(true);
}

}  // namespace mason::app
