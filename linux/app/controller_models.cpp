// The update card, the llama.cpp notice, models that need a newer llama.cpp, and the title-bar model chip
// (docs/design/updates-models.md). State lives on the main thread; downloads and installs run on threads and come back
// through `post`.
#include "controller.hpp"

#include <glibmm/main.h>

namespace mason::app {

// ---- a new Mason -------------------------------------------------------------------------------------------------

void Controller::check_updates() {
    if (!store_) return;
    const fs::path home = store_->home();
    auto apply = [this, home](const updates::State& state) {
        update_version = updates::notice(state, true);
        update_url = state.url;
        // A download or an install in progress keeps its card.
        if (update.stage == UpdateStage::Downloading || update.stage == UpdateStage::Ready) return;
        if (update_version.empty()) {
            update = UpdateCard{};
            return;
        }
        update.version = update_version;
        update.notes = state.notes;
        update.stage = UpdateStage::Available;
        update_kind_ = updates::install_kind(updates::self());
        // Already downloaded and verified: ready to install.
        if (const fs::path file = updates::downloaded(state, update_kind_, home); !file.empty()) {
            update_file_ = file;
            update.stage = UpdateStage::Ready;
        } else if (state.automatic && update_kind_ != updates::Kind::None) {
            start_update();
        }
    };
    apply(updates::load(home));
    changed.emit();
    if (!updates::due(updates::load(home), std::time(nullptr))) return;
    // In the background, and silent when it fails: startup never waits for GitHub.
    const auto alive = alive_;
    std::thread([this, alive, home, apply] {
        const updates::State checked = updates::check(home, false, std::time(nullptr));
        if (!*alive) return;
        post([this, alive, checked, apply] {
            if (!*alive) return;
            apply(checked);
            changed.emit();
        });
    }).detach();
}

void Controller::dismiss_update() {
    if (!store_ || update_version.empty()) return;
    try {
        updates::dismiss(update_version, store_->home());
    } catch (const std::exception&) {
    }
    update_version.clear();
    update = UpdateCard{};
    changed.emit();
}

void Controller::start_update() {
    if (!store_ || update.stage == UpdateStage::Downloading) return;
    const fs::path home = store_->home();
    const updates::State state = updates::load(home);
    update_kind_ = updates::install_kind(updates::self());
    // A copy that was not installed from a release (a build folder) can't replace itself: the release page opens.
    if (update_kind_ == updates::Kind::None) {
        open_update_page();
        return;
    }
    const std::optional<updates::Asset> asset = updates::asset_for(state, update_kind_);
    update.version = state.latest;
    update.notes = state.notes;
    if (!asset) {
        update.stage = UpdateStage::Failed;
        update.reason = "This release has no " + updates::asset_name(update_kind_, state.latest) + " to download.";
        changed.emit();
        return;
    }
    if (const fs::path file = updates::downloaded(state, update_kind_, home); !file.empty()) {
        update_file_ = file;
        update.stage = UpdateStage::Ready;
        changed.emit();
        return;
    }
    if (update_thread_.joinable()) update_thread_.join();
    update.stage = UpdateStage::Downloading;
    update.done = 0;
    update.total = asset->size;
    update.reason.clear();
    update_cancel_ = make_cancel();
    const CancelToken cancel = update_cancel_;
    const auto alive = alive_;
    update_thread_ = std::thread([this, alive, cancel, state, asset = *asset, home] {
        int64_t shown = 0;
        std::string reason;
        fs::path file;
        bool cancelled = false;
        try {
            file = updates::download(state, asset, home, [&](int64_t done, int64_t total) {
                // About a hundred steps, not one per network packet.
                if (done - shown < std::max<int64_t>(total / 100, 256 * 1024) && done < total) return;
                shown = done;
                if (*alive) post([this, alive, done, total] {
                    if (!*alive || update.stage != UpdateStage::Downloading) return;
                    update.done = done;
                    update.total = total;
                    changed.emit();
                });
            }, cancel);
        } catch (const Cancelled&) {
            cancelled = true;
        } catch (const std::exception& error) {
            reason = error.what();
        }
        if (!*alive) return;
        post([this, alive, file, reason, cancelled] {
            if (!*alive) return;
            if (cancelled) update.stage = UpdateStage::Available;
            else if (!reason.empty()) {
                update.stage = UpdateStage::Failed;
                update.reason = reason;
            } else {
                update_file_ = file;
                update.stage = UpdateStage::Ready;
            }
            changed.emit();
        });
    });
    changed.emit();
}

void Controller::cancel_update() {
    if (update_cancel_) update_cancel_->store(true);
}

bool Controller::install_update(bool relaunch) {
    const fs::path program = updates::self();
    try {
        updates::install(update_file_, update_kind_, program);
        if (relaunch) {
            // The models Mason started stop with it; the new version starts on its own a moment later.
            loaded_.clear();
            updates::relaunch_after_exit(updates::relaunch_target(update_kind_, program));
        }
        return true;
    } catch (const std::exception& error) {
        update.stage = UpdateStage::Failed;
        update.reason = error.what();
        update.restart_waiting = false;
        return false;
    }
}

void Controller::restart_to_update() {
    if (update.stage != UpdateStage::Ready) return;
    // While a run is working, Restart now waits for it to end.
    if (running || chat_running) {
        update.restart_waiting = true;
        update_wait_.disconnect();
        update_wait_ = Glib::signal_timeout().connect_seconds([this] {
            if (running || chat_running) return true;
            update.restart_waiting = false;
            restart_to_update();
            return false;
        }, 1);
        changed.emit();
        return;
    }
    // The installer can ask for a password (pkexec), so it runs off the main loop.
    if (update_thread_.joinable()) update_thread_.join();
    update_file_ = update_file_.empty() ? updates::downloaded(updates::load(home()), update_kind_, home()) : update_file_;
    const fs::path file = update_file_;
    const updates::Kind kind = update_kind_;
    // Where this Mason was started from, read before the installer puts the new program there.
    const fs::path program = updates::self();
    const auto alive = alive_;
    update.restart_waiting = true;
    changed.emit();
    update_thread_ = std::thread([this, alive, file, kind, program] {
        std::string reason;
        try {
            updates::install(file, kind, program);
        } catch (const std::exception& error) {
            reason = error.what();
        }
        if (!*alive) return;
        post([this, alive, reason, kind, program]() mutable {
            if (!*alive) return;
            update.restart_waiting = false;
            if (reason.empty()) {
                try {
                    updates::relaunch_after_exit(updates::relaunch_target(kind, program));
                } catch (const std::exception& error) {
                    reason = error.what();
                }
            }
            if (!reason.empty()) {
                update.stage = UpdateStage::Failed;
                update.reason = reason;
                changed.emit();
                return;
            }
            loaded_.clear();
            update = UpdateCard{};
            quit_requested.emit();
        });
    });
}

void Controller::update_when_quit() {
    if (update.stage != UpdateStage::Ready) return;
    update.on_quit = true;
    changed.emit();
}

void Controller::open_update_page() {
    // Always this project's release page on GitHub; never an address from anywhere else.
    std::string page = update_url;
    if (!starts_with(page, "https://github.com/afj176/mason-agent/releases/")) page = "https://github.com/afj176/mason-agent/releases/latest";
    updates::open(page);
}

// ---- a newer llama.cpp -------------------------------------------------------------------------------------------

void Controller::check_runtime() {
    const fs::path home = data_home();
    const llama::CheckState last = llama::load_check(home);
    runtime_update = llama::update_for(runtime_path, last);
    runtime_checked_at = last.checked_at;
    if (!runtime_timer_.connected()) {
        // Once a day while the app stays open: both checks are asked hourly and answer only when a day has passed.
        runtime_timer_ = Glib::signal_timeout().connect_seconds([this] {
            check_runtime();
            check_updates();
            return true;
        }, 3600);
    }
    const auto alive = alive_;
    std::thread([this, alive, home] {
        const llama::CheckState state = llama::check(home, false, std::time(nullptr));
        if (!*alive) return;
        post([this, alive, state] {
            if (!*alive) return;
            runtime_update = llama::update_for(runtime_path, state);
            runtime_checked_at = state.checked_at;
            changed.emit();
        });
    }).detach();
}

model_panels::Engine Controller::engine_state() const {
    return {!runtime_path.empty(), model_card::engine_notice(memory, false).has_value(), engine_task_.busy(), runtime_update.has_value()};
}

std::string Controller::install_engine(const llama::Release& release, const std::function<void(const std::string&)>& progress, const CancelToken& cancel) {
    const auto alive = alive_;
    const auto here = [this, alive](double fraction) {
        if (*alive) post([this, fraction] { engine_fraction = fraction; }, false);
    };
    here(0);
    return llama::install(release, progress, cancel, [here](int64_t done, int64_t total) { here(total > 0 ? static_cast<double>(done) / static_cast<double>(total) : 0); });
}

void Controller::update_runtime(bool vulkan) {
    const std::optional<llama::Release> known = vulkan ? std::nullopt : runtime_update;
    run_task(engine_task_, "Finding the current llama.cpp release…", [this, known, vulkan, current = runtime_path](const auto& progress, const CancelToken& cancel) -> std::function<void()> {
        const int beyond = llama::beyond(data_home(), current);
        const llama::Release release = known ? *known : llama::latest(cancel, vulkan, beyond);
        if (!vulkan) llama::require_newer(release, beyond);
        const std::string path = install_engine(release, progress, cancel);
        auto library = std::make_shared<const llama::Library>(llama::read_library(path));
        return [this, release, path, library, vulkan] {
            const std::string previous = runtime_path;
            // Asked for from the card: it is used, also where the user's own build could not use the graphics chip.
            if (Preferences preferences = Preferences::load(); vulkan && !preferences.runtime.empty()) {
                preferences.runtime.clear();
                preferences.save();
            }
            runtime_path = llama::find();
            if (runtime_path == path) {
                runtime_library_ = library;
                runtime_library_path_ = path;
            }
            runtime_update.reset();
            notice.emit("llama.cpp " + release.tag + " is installed.");
            // A model running on the old build is reloaded only when the user says so.
            if (const ModelServer* now = loaded_.in_use(); now && !now->model.transformers && runtime_path != previous) {
                reload_path_ = now->model.path;
                reload_asked.emit(model_card::display_name(now->model), release.tag);
            }
            check_engine();
            changed.emit();
        };
    });
}

void Controller::reload_on_new_runtime() {
    if (reload_path_.empty()) return;
    const std::string path = std::exchange(reload_path_, "");
    // With the settings it runs with now, and in use as it is now.
    if (const ModelServer* now = loaded_.find(path)) start_model(LocalModel(now->model), settings_of(*now));
}

void Controller::choose_runtime(const std::string& path) {
    Preferences preferences = Preferences::load();
    preferences.runtime = path;
    preferences.save();
    runtime_path = llama::find();
    runtime_library_.reset();
    runtime_library_path_.clear();
    runtime_update = llama::update_for(runtime_path, llama::load_check(data_home()));
    refresh_models();
}

// ---- a model that needs a newer llama.cpp ----------------------------------------------------------------------

Controller::PickState Controller::pick_state(const std::string& path) const {
    PickState state;
    const auto model = std::find_if(local_models.begin(), local_models.end(), [&](const LocalModel& m) { return m.path == path; });
    if (model == local_models.end() || model->transformers || runtime_path.empty()) return state;
    // Until the build's library has been read, nothing is known and the model can be picked.
    if (!runtime_library_ || runtime_library_path_ != runtime_path) return state;
    const auto profile = profiles.find(path);
    const std::string architecture = profile == profiles.end() ? "" : profile->second.architecture;
    if (llama::loads(*runtime_library_, architecture) != false) return state;
    if (llama::managed(runtime_path)) {
        state.kind = PickState::Kind::NeedsRuntime;
        state.text = "Needs a newer llama.cpp · you have b" + std::to_string(llama::build_of(runtime_path));
    } else {
        state.kind = PickState::Kind::OwnRuntimeTooOld;
        state.text = "Needs a newer llama.cpp than the one at " + fs::path(runtime_path).parent_path().string();
    }
    return state;
}

void Controller::update_runtime_and_load(const std::string& path) {
    const auto found = std::find_if(local_models.begin(), local_models.end(), [&](const LocalModel& m) { return m.path == path; });
    if (found == local_models.end()) return;
    const LocalModel model = *found;
    run_task(engine_task_, "Updating llama.cpp for " + model_card::display_name(model) + "…", [this, model, current = runtime_path](const auto& progress, const CancelToken& cancel) -> std::function<void()> {
        // The stable release may be no newer than the build that is too old for it.
        llama::save_lack(data_home(), current, model.path);
        const int beyond = llama::beyond(data_home(), current);
        const llama::Release release = llama::latest(cancel, false, beyond);
        llama::require_newer(release, beyond);
        const std::string server = install_engine(release, progress, cancel);
        auto library = std::make_shared<const llama::Library>(llama::read_library(server));
        return [this, model, server, library, release] {
            runtime_path = llama::find();
            if (runtime_path == server) {
                runtime_library_ = library;
                runtime_library_path_ = server;
            }
            runtime_update.reset();
            notice.emit("llama.cpp " + release.tag + " is installed.");
            start_model(model);
        };
    });
}

// ---- loaded means ready ------------------------------------------------------------------------------------------

Controller::ModelChip Controller::model_chip() const {
    ModelChip chip;
    // A model loading alongside leaves the one in use as it is.
    if (!starting_path.empty() && !endpoint) {
        chip.state = ModelChip::State::Loading;
        std::string name = fs::path(starting_path).stem().string();
        for (const LocalModel& model : local_models) {
            if (model.path == starting_path) name = model_card::display_name(model);
        }
        chip.text = name + " · loading" + (load_percent >= 0 ? " " + std::to_string(load_percent) + "%" : "");
        return chip;
    }
    if (!load_failure.empty() && !endpoint) {
        chip.state = ModelChip::State::Failed;
        chip.text = "Couldn't load " + load_failure_model;
        chip.reason = load_failure;
        return chip;
    }
    if (endpoint) {
        chip.state = ModelChip::State::Ready;
        chip.text = (endpoint_name.empty() ? endpoint->model : endpoint_name) + " · local";
        return chip;
    }
    chip.text = "No model running";
    return chip;
}

// ---- no model, no send ----------------------------------------------------------------------------------------------

models_view::SendGate Controller::send_gate() const {
    const Preferences preferences = Preferences::load();
    std::error_code failure;
    const bool here = !preferences.last_model_path.empty() && fs::exists(preferences.last_model_path, failure);
    return models_view::send_gate(endpoint.has_value(), !starting_path.empty() && !endpoint, preferences.last_endpoint, preferences.last_model_path, local_models, here);
}

void Controller::load_chosen() {
    const models_view::SendGate gate = send_gate();
    if (gate.kind != models_view::SendGate::Kind::StoppedKnown) return;
    const Preferences preferences = Preferences::load();
    const auto found = std::find_if(local_models.begin(), local_models.end(), [&](const LocalModel& m) { return m.path == gate.path; });
    LocalModel model;
    if (found != local_models.end()) {
        model = *found;
    } else {
        // Not scanned yet: the file itself, as at launch.
        std::error_code failure;
        const fs::path file(gate.path);
        if (fs::is_directory(file, failure)) {
            try {
                model = transformers::describe(file, "Remembered");
            } catch (const std::exception& error) {
                notice.emit(error.what());
                return;
            }
        } else {
            model = LocalModel{gate.name, gate.path, static_cast<int64_t>(fs::file_size(file, failure)), "Remembered"};
        }
    }
    start_model(model, {preferences.last_context, preferences.last_cpu, preferences.last_cache});
    changed.emit();
}

void Controller::cancel_load() {
    waiting_load_.reset();
    next_load_ = nullptr;
    // What waited for the model is back where it was typed at once.
    if (!starting_path.empty()) held.give_back(drafts);
    if (load_task_.busy()) load_task_.cancel->store(true);
    changed.emit();
}

void Controller::model_ready_now() {
    // The new build has served a reply: older builds nothing uses can go.
    if (const ModelServer* now = loaded_.in_use(); now && !now->model.transformers && loaded_.all().size() == 1 && llama::managed(runtime_path)) {
        const std::string kept = runtime_path;
        std::thread([kept] { llama::prune_older(kept); }).detach();
    }
    send_held();
}

}  // namespace mason::app
