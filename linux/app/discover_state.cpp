#include "discover_state.hpp"

#include "controller.hpp"

namespace mason::app {

namespace {

constexpr const char* kKeptFile = "discover-state.json";
constexpr const char* kNoAnswer = "Hugging Face didn’t answer.";

/// What went wrong, in words for the page.
std::string said(const std::exception& error) { return dynamic_cast<const HubBusy*>(&error) ? error.what() : kNoAnswer; }
std::string test_key(const std::string& file, int64_t bytes) { return fs::path(file).filename().string() + "|" + std::to_string(bytes); }

}  // namespace

DiscoverState::DiscoverState(Controller& controller, Post post) : controller_(controller), post_(std::move(post)), reader_(data_home()) {
    controller_.changed.connect([this] {
        if (!stopped_) run_waiting_test();
    });
}

DiscoverState::~DiscoverState() {
    stop();
    for (Job& job : jobs_) {
        if (job.thread.joinable()) job.thread.join();
    }
}

void DiscoverState::stop() {
    *alive_ = false;
    stopped_ = true;
    for (Job& job : jobs_) job.cancel->store(true);
}

CancelToken DiscoverState::run(Work work, CancelToken cancel) {
    if (!cancel) cancel = make_cancel();
    if (stopped_) return cancel;
    jobs_.remove_if([](Job& job) {
        if (!*job.done) return false;
        job.thread.join();
        return true;
    });
    Job& job = jobs_.emplace_back();
    job.done = std::make_shared<std::atomic<bool>>(false);
    job.cancel = cancel;
    job.thread = std::thread([this, work = std::move(work), cancel, done = job.done, alive = alive_] {
        std::function<void()> after;
        try {
            after = work(cancel);
        } catch (const std::exception&) {
            // Cancelled, or a failure the work had nothing to say about.
        }
        if (after && *alive) {
            post_([after, alive] {
                if (*alive) after();
            });
        }
        *done = true;
    });
    return cancel;
}

// ---- the day's list ------------------------------------------------------------------------------------------------

const discover::Day* DiscoverState::known_day() {
    if (!day_ && !std::exchange(saved_read_, true)) day_ = reader_.saved();
    return day_ ? &*day_ : nullptr;
}

void DiscoverState::read_day(bool again) {
    if (reading_) return;
    const discover::Day* day = known_day();
    const auto learn_all = [this] {
        std::vector<discover::Model> models = day_->models;
        std::stable_sort(models.begin(), models.end(), [](const auto& a, const auto& b) { return a.trending > b.trending; });
        learn(std::move(models), discover::kDayModels, nullptr);
    };
    if (!again && day && std::time(nullptr) - day->at <= discover::kFresh) {
        // The headers this list still needs.
        learn_all();
        return;
    }
    reading_ = true;
    problem_.clear();
    run([this, learn_all](const CancelToken& cancel) -> std::function<void()> {
        try {
            return [this, learn_all, read = reader_.day(cancel)] {
                reading_ = false;
                day_ = read;
                fits_.clear();
                changed.emit();
                learn_all();
            };
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception& error) {
            return [this, words = said(error)] {
                reading_ = false;
                problem_ = words;
                changed.emit();
            };
        }
    });
    changed.emit();
}

void DiscoverState::learn(std::vector<discover::Model> models, size_t most, const CancelToken& cancel) {
    run([this, models = std::move(models), most, alive = alive_](const CancelToken& stop) -> std::function<void()> {
        reader_.learn(models, most, [this, alive] {
            if (!*alive) return;
            post_([this, alive] {
                if (!*alive) return;
                shapes_++;
                changed.emit();
            });
        }, stop);
        return nullptr;
    }, cancel);
}

// ---- how models sit here -------------------------------------------------------------------------------------------

const discover::Pc& DiscoverState::pc() {
    const model_card::Room room = controller_.room();
    std::string key = std::to_string(shapes_) + "|" + controller_.runtime_path + (controller_.engine_read() ? "*" : "");
    const auto add = [&](double bytes) { key += "|" + std::to_string(static_cast<int64_t>(bytes / (64 * 1024 * 1024))); };
    for (const double bytes : {room.memory.free_bytes, room.memory.total_bytes, room.memory.system_free_bytes, room.memory.system_total_bytes}) add(bytes);
    for (const MemoryReading& card : room.memory.cards) add(card.free_bytes);
    for (const model_card::Loaded& loaded : room.loaded) key += "|" + loaded.path + (loaded.in_use ? "*" : "");
    for (const LocalModel& model : controller_.local_models) key += "|" + model.path;
    if (key != pc_for_) {
        pc_for_ = key;
        fits_.clear();
        pc_ = discover::pc_of(room);
    }
    return pc_;
}

std::vector<const LocalModel*> DiscoverState::files_here(const discover::Model& model) const {
    std::vector<const LocalModel*> found;
    for (const LocalModel& file : controller_.local_models) {
        if (file.startable() && discover::is_file(model, file)) found.push_back(&file);
    }
    // The one in use first, then a loaded one.
    const auto rank = [this](const LocalModel* file) {
        const ModelServer* live = controller_.loaded().find(file->path);
        return !live ? 2 : live == controller_.server() ? 0 : 1;
    };
    std::stable_sort(found.begin(), found.end(), [&](const auto* one, const auto* two) { return rank(one) < rank(two); });
    return found;
}

const LocalModel* DiscoverState::file_here(const discover::Model& model, const discover::Fit& fit) const {
    if (fit.build && model.build) {
        // Another build of it is not this one.
        return controller_.on_this_computer(discover::found_of(model, *fit.build));
    }
    const auto files = files_here(model);
    return files.empty() ? nullptr : files.front();
}

discover::Fit DiscoverState::fit(const discover::Model& model, const HubBuild* build, const discover::Ask* ask, bool best) {
    const discover::Pc& now = pc();
    const std::string key = model.id + "@" + (model.build ? model.build->id : "") + (best ? "|best|" : "|") + (build ? build->file : ask ? ask->quant : "") + "|" + (build || !ask || !ask->under_gb ? "" : std::to_string(*ask->under_gb));
    if (const auto found = fits_.find(key); found != fits_.end()) return found->second;
    const discover::Loads loads = [this](const std::string& architecture) { return controller_.engine_loads(architecture); };
    const discover::Known known = [this](const discover::Model& of, const HubBuild& one) { return reader_.known(of, one); };
    const std::string quant = ask ? ask->quant : "";
    const std::optional<double> under_gb = ask ? ask->under_gb : std::nullopt;
    // The build that is here is the one shown, unless another was asked for.
    std::optional<HubBuild> own;
    if (!build && !best) {
        for (const LocalModel* one : files_here(model)) {
            if ((own = discover::mine(model, *one, quant, under_gb))) break;
        }
    }
    discover::Fit fit;
    if (build) own = *build;
    else if (!own) {
        fit = discover::fit(model, now, quant, loads, "", known, under_gb);
        own = fit.build;
    }
    fit.build = own;
    const LocalModel* file = file_here(model, fit);
    const ModelServer* live = file ? controller_.loaded().find(file->path) : nullptr;
    const bool used = live && live == controller_.server();
    const std::string here = !file ? "" : used ? "In use" : "On this computer";
    fit = own ? discover::fit_of(model, *own, now, loads, here, known) : discover::fit(model, now, quant, loads, here, known, under_gb);
    if (used) fit.room = live->context;
    return fits_[key] = fit;
}

discover::Fit DiscoverState::picked_fit(const discover::Model& model, const discover::Ask* ask) {
    if (const auto name = picked_.find(model.id); name != picked_.end() && model.build) {
        for (const HubBuild& build : model.build->builds) {
            if (build.file == name->second) return fit(model, &build);
        }
    }
    return fit(model, nullptr, ask);
}

void DiscoverState::pick(const discover::Model& model, const HubBuild& build) {
    picked_[model.id] = build.file;
    changed.emit();
}

std::vector<discover::Hit> DiscoverState::day_hits() {
    std::vector<discover::Hit> hits;
    if (const discover::Day* day = known_day()) {
        for (const discover::Model& model : day->models) hits.push_back({model, fit(model)});
    }
    return hits;
}

std::vector<discover::Hit> DiscoverState::known_hits() {
    std::vector<discover::Hit> hits = day_hits();
    if (found_) {
        for (const discover::Model& model : *found_) {
            if (std::none_of(hits.begin(), hits.end(), [&](const discover::Hit& hit) { return hit.model.id == model.id; })) hits.push_back({model, fit(model)});
        }
    }
    return hits;
}

const discover::Model* DiscoverState::model_of(const std::string& id) const {
    const std::string key = to_lower(id);
    if (const auto found = opened_.find(key); found != opened_.end()) return &found->second;
    const auto in = [&](const std::vector<discover::Model>& models) -> const discover::Model* {
        const auto found = std::find_if(models.begin(), models.end(), [&](const discover::Model& model) { return to_lower(model.id) == key; });
        return found == models.end() ? nullptr : &*found;
    };
    if (const discover::Model* found = day_ ? in(day_->models) : nullptr) return found;
    return found_ ? in(*found_) : nullptr;
}

const discover::Model* DiscoverState::in_use() const {
    const ModelServer* server = controller_.server();
    if (!server) return nullptr;
    for (const std::vector<discover::Model>* models : {day_ ? &day_->models : nullptr, found_ ? &*found_ : nullptr}) {
        if (!models) continue;
        for (const discover::Model& model : *models) {
            if (discover::is_file(model, server->model)) return &model;
        }
    }
    for (const auto& [id, model] : opened_) {
        if (discover::is_file(model, server->model)) return &model;
    }
    return nullptr;
}

std::string DiscoverState::maker_name(const std::string& maker) {
    if (const auto about = reader_.maker_of(maker); about && !about->name.empty()) return about->name;
    return discover::maker_name(day_ ? &*day_ : nullptr, maker);
}

std::string DiscoverState::picture(const std::string& maker) {
    if (maker.empty()) return "";
    if (const auto known = pictures_.find(maker); known != pictures_.end()) return known->second;
    pictures_[maker] = reader_.kept_picture(maker);
    run([this, maker, had = pictures_[maker]](const CancelToken& cancel) -> std::function<void()> {
        const std::string file = reader_.picture(maker, cancel);
        if (file == had) return nullptr;
        return [this, maker, file] {
            pictures_[maker] = file;
            changed.emit();
        };
    });
    return pictures_[maker];
}

// ---- moving about --------------------------------------------------------------------------------------------------

void DiscoverState::go(const Spot& spot) {
    if (spot == at_) return;
    back_.push_back({at_, scroll});
    enter(spot, 0);
}

void DiscoverState::back() {
    if (back_.empty()) return enter({}, 0);
    const auto [spot, where] = back_.back();
    back_.pop_back();
    enter(spot, where);
}

void DiscoverState::home() {
    back_.clear();
    enter(ask_.empty() ? Spot{} : Spot{Step::Search}, 0);
}

void DiscoverState::enter(const Spot& spot, double where) {
    at_ = spot;
    scroll = where;
    turn++;
    if (spot.step == Step::Model) open_model(spot.id);
    if (spot.step == Step::Compare) {
        for (const std::string& id : spot.ids) open_model(id);
    }
    if (spot.step == Step::Made) read_made(spot);
    changed.emit();
}

void DiscoverState::compare_these(std::vector<std::string> ids) { enter({Step::Compare, "", "", std::move(ids)}, scroll); }

void DiscoverState::compare_with(const discover::Model& model) {
    std::vector<std::string> ids{model.id};
    if (const discover::Model* used = in_use(); used && used->id != model.id) {
        ids.push_back(used->id);
    } else {
        std::vector<discover::Hit> fits = day_hits();
        std::erase_if(fits, [&](const discover::Hit& hit) { return !hit.fit.wholly() || hit.model.id == model.id; });
        const auto next = std::max_element(fits.begin(), fits.end(), [](const auto& a, const auto& b) { return a.model.trending < b.model.trending; });
        if (next != fits.end()) ids.push_back(next->model.id);
    }
    go({Step::Compare, "", "", ids});
}

void DiscoverState::open_model(const std::string& id) {
    const discover::Model* known = model_of(id);
    if (!known) return read_model(id);
    const discover::Model model = *known;
    opened_.try_emplace(to_lower(model.id), model);
    learn({model}, 1, nullptr);
}

void DiscoverState::read_model(const std::string& id) {
    const std::string key = to_lower(id);
    if (!opening_.insert(key).second) return;
    missing_.erase(key);
    run([this, id, key](const CancelToken& cancel) -> std::function<void()> {
        std::optional<discover::Model> model;
        try {
            model = reader_.model(id, cancel);
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception&) {
        }
        return [this, key, model] {
            opening_.erase(key);
            if (model) {
                opened_[key] = *model;
                opened_[to_lower(model->id)] = *model;
                learn({*model}, 1, nullptr);
            } else {
                missing_.insert(key);
            }
            changed.emit();
        };
    });
}

// ---- what was made from a model ------------------------------------------------------------------------------------

void DiscoverState::read_made(const Spot& spot) {
    const std::string key = spot.kind + ":" + spot.id;
    if (key == made_for_ && made_ && !made_->empty()) return;
    made_for_ = key;
    made_.reset();
    made_problem_.clear();
    run([this, key, spot](const CancelToken& cancel) -> std::function<void()> {
        return [this, key, list = reader_.made_from(spot.id, spot.kind, cancel)] {
            if (made_for_ != key) return;
            made_ = list;
            if (list.empty()) made_problem_ = "Hugging Face didn’t give a list.";
            changed.emit();
        };
    });
}

void DiscoverState::open_build(const std::string& id, const std::string& repository, std::function<void(const std::string&)> failed) {
    run([this, id, repository, failed, from = at_](const CancelToken& cancel) -> std::function<void()> {
        std::optional<HubRepository> build;
        try {
            build = reader_.build(repository, cancel);
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception&) {
            return [failed] { failed("Its files couldn’t be read."); };
        }
        if (discover::runnable(build).empty()) return [failed] { failed("That repository has no file Mason can run."); };
        return [this, id, build, from] {
            const discover::Model* known = model_of(id);
            if (!known) return;
            discover::Model model = *known;
            model.build = discover::whole_model(build, model.parameters);
            opened_[to_lower(id)] = opened_[to_lower(model.id)] = model;
            picked_.erase(model.id);
            fits_.clear();
            if (at_ == from) back();
            else changed.emit();
        };
    });
}

// ---- search --------------------------------------------------------------------------------------------------------

void DiscoverState::search_for(const discover::Ask& kept, const std::string& words) {
    keep_ = kept;
    typed = words;
    start_search(true);
}

void DiscoverState::start_search(bool hub) {
    ask_ = discover::joined(discover::parse(typed), keep_);
    if (search_cancel_) search_cancel_->store(true);
    search_cancel_ = nullptr;
    if (ask_.empty()) {
        found_.reset();
        if (at_.step == Step::Search) {
            back_.clear();
            enter({}, 0);
        }
        return;
    }
    // Enter or a pasted link opens the model itself; typed by hand, it is listed first.
    if (hub && !ask_.repository.empty()) return go({Step::Model, ask_.repository});
    chosen.clear();
    found_.reset();
    search_problem_.clear();
    if (at_.step != Step::Search) {
        back_ = {{Spot{}, 0.0}};
        enter({Step::Search}, 0);
    }
    if (hub) ask_hub();
    changed.emit();
}

void DiscoverState::ask_hub() {
    if (search_cancel_) search_cancel_->store(true);
    search_problem_.clear();
    const CancelToken mine = make_cancel();
    search_cancel_ = mine;
    known_day();
    run([this, mine, asked = ask_, day = day_](const CancelToken& cancel) -> std::function<void()> {
        try {
            return [this, mine, models = reader_.search(asked, day ? &*day : nullptr, cancel)] {
                if (search_cancel_ != mine) return;
                search_cancel_ = nullptr;
                found_ = models;
                changed.emit();
                std::vector<discover::Model> shown;
                const discover::Results now = results();
                for (const auto* hits : {&now.matches, &now.close}) {
                    for (const discover::Hit& hit : *hits) shown.push_back(hit.model);
                }
                learn(std::move(shown), 6, nullptr);
            };
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception& error) {
            return [this, mine, words = said(error)] {
                if (search_cancel_ != mine) return;
                search_cancel_ = nullptr;
                search_problem_ = words;
                changed.emit();
            };
        }
    }, mine);
    // A search that takes this long isn't coming.
    Glib::signal_timeout().connect_once([this, mine, alive = alive_] {
        if (!*alive || search_cancel_ != mine) return;
        mine->store(true);
        search_cancel_ = nullptr;
        search_problem_ = "Hugging Face took too long to answer.";
        changed.emit();
    }, 60000);
}

void DiscoverState::show_all_trending() {
    if (search_cancel_) search_cancel_->store(true);
    search_cancel_ = nullptr;
    ask_ = keep_ = {};
    typed.clear();
    order = discover::Order::Trending;
    found_ = day_ ? day_->models : std::vector<discover::Model>{};
    chosen.clear();
    search_problem_.clear();
    back_ = {{Spot{}, scroll}};
    enter({Step::Search}, 0);
}

discover::Results DiscoverState::results() {
    const discover::Day* day = known_day();
    std::vector<discover::Model> all = found_ ? *found_ : day ? day->models : std::vector<discover::Model>{};
    if (!found_) {
        const std::vector<std::string> words = split(ask_.name, ' ', false);
        if (!ask_.repository.empty()) std::erase_if(all, [&](const discover::Model& model) { return to_lower(model.id).rfind(to_lower(ask_.repository), 0) != 0; });
        std::erase_if(all, [&](const discover::Model& model) { return std::any_of(words.begin(), words.end(), [&](const std::string& word) { return !contains_ci(model.id + " " + discover::title(model.id), word); }); });
    }
    // The day's list is there for asks without a maker; a maker's search holds only that maker's.
    if (!ask_.maker.empty()) std::erase_if(all, [&](const discover::Model& model) { return to_lower(model.maker()) != to_lower(ask_.maker); });
    std::vector<discover::Hit> hits;
    for (discover::Model& model : all) {
        discover::Fit own = fit(model, nullptr, &ask_);
        hits.push_back({std::move(model), std::move(own)});
    }
    return discover::find(hits, ask_, order, day ? day->coding_key : "", std::time(nullptr));
}

// ---- kept between starts -------------------------------------------------------------------------------------------

DiscoverState::Kept& DiscoverState::kept() {
    if (kept_) return *kept_;
    kept_.emplace();
    std::error_code problem;
    if (fs::exists(data_home() / kKeptFile, problem)) {
        try {
            const json saved = json::parse(read_file(data_home() / kKeptFile));
            kept_->order = saved.value("putAway", std::vector<std::string>{});
            kept_->put_away = {kept_->order.begin(), kept_->order.end()};
            kept_->to_test = saved.value("toTest", std::vector<std::string>{});
        } catch (const std::exception&) {
            // A file that can't be read is as good as none.
        }
    }
    return *kept_;
}

void DiscoverState::keep() {
    Kept& own = kept();
    if (own.order.size() > 200) own.order.erase(own.order.begin(), own.order.end() - 200);
    if (own.to_test.size() > 20) own.to_test.erase(own.to_test.begin(), own.to_test.end() - 20);
    own.put_away = {own.order.begin(), own.order.end()};
    try {
        fs::create_directories(data_home());
        write_file_atomic(data_home() / kKeptFile, json{{"putAway", own.order}, {"toTest", own.to_test}}.dump());
    } catch (const std::exception&) {
        // It still holds until Mason closes.
    }
    changed.emit();
}

std::optional<discover::Hit> DiscoverState::new_and_fits() {
    const discover::Day* day = known_day();
    if (!day) return std::nullopt;
    return discover::new_and_fits(day_hits(), day->coding_key, in_use(), kept().put_away, std::time(nullptr));
}

void DiscoverState::put_away(const std::string& id) {
    kept().order.push_back(id);
    keep();
}

bool DiscoverState::tests_later(const HubBuild& build) {
    const std::vector<std::string>& list = kept().to_test;
    return std::find(list.begin(), list.end(), test_key(build.file, build.bytes)) != list.end();
}

void DiscoverState::test_later(const HubBuild& build, bool on) {
    std::vector<std::string>& list = kept().to_test;
    std::erase(list, test_key(build.file, build.bytes));
    if (on) list.push_back(test_key(build.file, build.bytes));
    keep();
}

void DiscoverState::run_waiting_test() {
    if (kept().to_test.empty() || controller_.running || controller_.chat_running || !controller_.testing_path.empty() || !controller_.starting_path.empty() || controller_.scanning_models()) return;
    for (const LocalModel& file : controller_.local_models) {
        const std::string key = test_key(file.path, file.bytes);
        std::vector<std::string>& list = kept().to_test;
        if (std::find(list.begin(), list.end(), key) == list.end()) continue;
        std::erase(list, key);
        keep();
        if (file.startable() && controller_.pick_state(file.path).kind == Controller::PickState::Kind::Selectable) {
            controller_.run_test(LocalModel(file));
            return;
        }
        return;
    }
}

}  // namespace mason::app
