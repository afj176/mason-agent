#include "discover_state.hpp"

#include "controller.hpp"
#include "least_used.hpp"
#include "saved_file.hpp"

namespace mason::app {

namespace {

constexpr const char* kKeptFile = "discover-state.json";
constexpr const char* kNoAnswer = "Hugging Face didn’t answer.";
/// After this long the page says that it is slower than usual.
constexpr std::chrono::seconds kSlow{10};

/// What went wrong, in words for the page.
std::string said(const std::exception& error) { return dynamic_cast<const HubBusy*>(&error) ? error.what() : kNoAnswer; }

}  // namespace

DiscoverState::DiscoverState(Controller& controller, Post post) : controller_(controller), post_(std::move(post)), reader_(data_home()) {}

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
    const bool whole = again || !day || day->old(std::time(nullptr));
    if (!whole && std::none_of(day->models.begin(), day->models.end(), [](const discover::Model& model) { return model.missed; })) return learn_day();
    reading_ = true;
    if (again) problem_.clear();
    // An earlier list stays in view until the new one is whole.
    if (!day) arriving_.emplace();
    run([this, whole, had = day ? std::optional(*day) : std::nullopt, alive = alive_](const CancelToken& cancel) -> std::function<void()> {
        const auto arrived = [this, alive](const std::vector<discover::Model>& models, size_t total) {
            if (!*alive) return;
            post_([this, alive, models, total] {
                if (!*alive || !arriving_ || models.size() < arriving_->models.size()) return;
                arriving_ = Arriving{models, total};
                fits_.clear();
                changed.emit();
            });
        };
        try {
            discover::Day read = whole ? reader_.day(cancel, had ? discover::Reader::Arrived() : arrived) : reader_.mend(*had, cancel);
            return [this, whole, read = std::move(read)] {
                reading_ = false;
                arriving_.reset();
                // One of its models may have been read on its own page meanwhile.
                std::vector<discover::Model> opened;
                for (const auto& [id, model] : opened_) {
                    // The list has the builds most people get, not those of a repository that was asked for.
                    const bool asked = std::any_of(opened_.begin(), opened_.end(), [&](const auto& other) { return other.first != to_lower(model.id) && to_lower(other.second.id) == to_lower(model.id); });
                    if (!model.missed && !asked) opened.push_back(model);
                }
                day_ = opened.empty() ? read : reader_.with(read, opened);
                if (whole) problem_.clear();
                fits_.clear();
                changed.emit();
                learn_day();
            };
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception& error) {
            return [this, words = said(error)] {
                reading_ = false;
                arriving_.reset();
                problem_ = words;
                fits_.clear();
                changed.emit();
                if (day_) learn_day();
            };
        }
    });
    changed.emit();
}

void DiscoverState::learn_day() {
    std::vector<discover::Model> models = day_->models;
    std::stable_sort(models.begin(), models.end(), [](const auto& a, const auto& b) { return a.trending > b.trending; });
    learn(std::move(models), discover::kDayModels, nullptr, false, std::chrono::minutes(1));
}

void DiscoverState::learn(std::vector<discover::Model> models, size_t most, const CancelToken& cancel, bool every, std::optional<std::chrono::milliseconds> longest) {
    // On its own thread: what it asks about this computer is taken along.
    std::vector<discover::Pc> rooms{pc()};
    if (const discover::Pc* open = open_pc()) rooms.push_back(*open);
    run([this, models = std::move(models), rooms = std::move(rooms), most, every, longest, alive = alive_](const CancelToken& stop) -> std::function<void()> {
        const auto builds = [this, &rooms, every](const discover::Model& model) {
            if (every) return discover::runnable(model.build);
            return discover::best_in(model, rooms, [this](const discover::Model& of, const HubBuild& one) { return reader_.known(of, one); });
        };
        reader_.learn(models, most, [this, alive] {
            if (!*alive) return;
            post_([this, alive] {
                if (!*alive) return;
                shapes_++;
                changed.emit();
            });
        }, stop, builds, longest);
        return nullptr;
    }, cancel);
}

// ---- how models sit here -------------------------------------------------------------------------------------------

const discover::Pc& DiscoverState::pc() {
    const model_card::Room room = controller_.room();
    std::string key = std::to_string(shapes_) + "|" + std::to_string(controller_.figures) + "|" + controller_.runtime_path + (controller_.engine_read() ? "*" : "");
    const auto add = [&](double bytes) { key += "|" + std::to_string(static_cast<int64_t>(bytes / (64 * 1024 * 1024))); };
    for (const double bytes : {room.memory.free_bytes, room.memory.total_bytes, room.memory.system_free_bytes, room.memory.system_total_bytes, room.memory.prompt_bytes}) add(bytes);
    for (const MemoryReading& card : room.memory.cards) add(card.free_bytes);
    for (const model_card::Loaded& loaded : room.loaded) key += "|" + loaded.path + (loaded.in_use ? "*" : "");
    for (const LocalModel& model : controller_.local_models) key += "|" + model.path;
    if (key != pc_for_) {
        pc_for_ = key;
        fits_.clear();
        pc_ = discover::pc_of(room);
        const std::optional<model_card::Room> open = least_used::room(room, controller_.home());
        open_ = open ? std::optional(discover::pc_of(*open)) : std::nullopt;
        reader_.use(discover::FitEngine::of(controller_.runtime_path, pc_.room.memory));
    }
    return pc_;
}

const discover::Pc* DiscoverState::open_pc() {
    pc();
    return open_ ? &*open_ : nullptr;
}

void DiscoverState::show_alone(bool alone) {
    if (std::exchange(show_alone_, alone) != alone) changed.emit();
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

discover::Fit DiscoverState::fit(const discover::Model& model, const HubBuild* build, const discover::Ask* ask, bool best, std::optional<bool> alone) {
    const bool open = alone.value_or(show_alone_) && open_pc();
    const discover::Pc& now = open ? *open_pc() : pc();
    const std::string key = model.id + "@" + (model.build ? model.build->id + "#" + std::to_string(model.build->builds.size()) : "") + (model.unread ? "?" : "") + (best ? "|best|" : "|") + (open ? "alone|" : "|") + (build ? build->file : ask ? ask->quant : "") + "|" +
                            (build || !ask || !ask->under_gb ? "" : std::to_string(*ask->under_gb));
    if (const auto found = fits_.find(key); found != fits_.end()) return found->second;
    const discover::Loads loads = [this](const std::string& architecture) { return controller_.engine_loads(architecture); };
    const discover::Known known = [this](const discover::Model& of, const HubBuild& one) { return reader_.known(of, one); };
    const std::string quant = ask ? ask->quant : "";
    const std::optional<double> under_gb = ask ? ask->under_gb : std::nullopt;
    // The file that is here and was asked for; without one, the best build, which may be here too.
    std::optional<HubBuild> own;
    if (build) own = *build;
    if (!own && !best) {
        const auto files = files_here(model);
        own = discover::mine(model, files, !files.empty() && controller_.loaded().find(files.front()->path), now, known, quant, under_gb);
    }
    if (!own) own = discover::fit(model, now, quant, loads, "", known, under_gb).build;
    if (!own) return fits_[key] = discover::fit(model, now, "", nullptr, "", known);
    discover::Fit named;
    named.build = own;
    const LocalModel* file = file_here(model, named);
    const ModelServer* live = file ? controller_.loaded().find(file->path) : nullptr;
    const bool used = live && live == controller_.server();
    const std::string here = !file ? "" : used ? "In use" : "On this computer";
    discover::Fit fit = discover::fit_of(model, *own, now, loads, here, known);
    // A file that is here is judged as the card does, from the file itself and what Mason has seen of it.
    if (const auto profile = file ? controller_.profiles.find(file->path) : controller_.profiles.end(); profile != controller_.profiles.end() && !profile->second.unreadable) {
        const model_card::Room room = controller_.room_of(now.room, *file);
        const std::optional<ModelRecord> record = records::find(abilities::key_of_file(file->path), controller_.home());
        fit = discover::placed(*own, fit.bytes, controller_.profile_under(*file, {}, room.memory), room.free_for(file->path), record ? &*record : nullptr);
        fit.here = here;
    }
    if (file) fit.bytes = static_cast<double>(file->on_disk());
    if (used) fit.room = live->context;
    // Until it is worked out nothing is said; what was only estimated could be another answer.
    using discover::Place;
    if (here.empty() && (fit.place == Place::Graphics || fit.place == Place::Split || fit.place == Place::TooBig) && (reader_.checking(model) || (arriving_ && !reader_.known(model, *own)))) fit.checking = true;
    // What was seen of a file that is here changes with every start, so it isn't kept.
    if (!file) fits_[key] = fit;
    return fit;
}

std::optional<discover::Fit> DiscoverState::other_fit(const discover::Model& model, const HubBuild* build, bool best) {
    if (!open_pc()) return std::nullopt;
    const bool shown = alone();
    const discover::Fit now = fit(model, build, nullptr, best, shown);
    discover::Fit other = fit(model, build, nullptr, best, !shown);
    return now.checking || other.checking || !now.differs(other) ? std::nullopt : std::optional(std::move(other));
}

bool DiscoverState::day_differs() {
    const discover::Day* day = open_pc() ? known_day() : nullptr;
    return day && std::any_of(day->models.begin(), day->models.end(), [this](const discover::Model& model) { return other_fit(model).has_value(); });
}

bool DiscoverState::search_differs() {
    return open_pc() && found_ && std::any_of(found_->begin(), found_->end(), [this](const discover::Model& model) { return other_fit(model).has_value(); });
}

std::pair<int, int> DiscoverState::day_fits(bool alone) {
    std::vector<discover::Fit> fits;
    for (discover::Hit& hit : day_hits(alone)) fits.push_back(std::move(hit.fit));
    return {discover::fitting(fits), static_cast<int>(fits.size())};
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

std::vector<discover::Hit> DiscoverState::hits_of(const std::vector<discover::Model>& models, std::optional<bool> alone) {
    std::vector<discover::Hit> hits;
    for (const discover::Model& model : models) hits.push_back({model, fit(model, nullptr, nullptr, false, alone)});
    return hits;
}

std::vector<discover::Hit> DiscoverState::day_hits(std::optional<bool> alone) {
    const discover::Day* day = known_day();
    return day ? hits_of(day->models, alone) : std::vector<discover::Hit>{};
}

const discover::Model* DiscoverState::model_of(const std::string& id) const {
    const std::string key = to_lower(id);
    const auto in = [&](const std::vector<discover::Model>* models) -> const discover::Model* {
        if (!models) return nullptr;
        const auto found = std::find_if(models->begin(), models->end(), [&](const discover::Model& model) { return to_lower(model.id) == key; });
        return found == models->end() ? nullptr : &*found;
    };
    const auto own = opened_.find(key);
    const discover::Model* opened = own == opened_.end() ? nullptr : &own->second;
    if (opened && !opened->missed) return opened;
    const discover::Model* listed = in(day_ ? &day_->models : arriving_ ? &arriving_->models : nullptr);
    if (!listed) listed = in(found_ ? &*found_ : nullptr);
    return listed && (!listed->missed || !opened) ? listed : opened;
}

const discover::Model* DiscoverState::family_of(const std::string& repository) const {
    const auto own = [&](const discover::Model& model) { return !repository.empty() && !model.unread && model.build && to_lower(model.build->id) == to_lower(repository); };
    for (const auto& [id, model] : opened_) {
        if (own(model)) return &model;
    }
    for (const std::vector<discover::Model>* models : {day_ ? &day_->models : nullptr, found_ ? &*found_ : nullptr}) {
        if (!models) continue;
        if (const auto found = std::find_if(models->begin(), models->end(), own); found != models->end()) return &*found;
    }
    return nullptr;
}

const discover::Model* DiscoverState::family_of(const LocalModel& file) const {
    if (const discover::Model* known = family_of(file.repository())) return known;
    const auto own = [&](const discover::Model& model) { return !model.unread && model.build && discover::is_file(model, file); };
    for (const auto& [id, model] : opened_) {
        if (own(model)) return &model;
    }
    for (const std::vector<discover::Model>* models : {day_ ? &day_->models : nullptr, found_ ? &*found_ : nullptr}) {
        if (!models) continue;
        if (const auto found = std::find_if(models->begin(), models->end(), own); found != models->end()) return &*found;
    }
    return nullptr;
}

void DiscoverState::show_all_builds(const std::string& id, bool all) {
    if (all ? all_builds_.insert(to_lower(id)).second : all_builds_.erase(to_lower(id)) > 0) changed.emit();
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
    if (spot.step == Step::Made) read_made(spot);
    changed.emit();
}

void DiscoverState::open_model(const std::string& id) {
    known_day();
    const discover::Model* known = model_of(id);
    // What was missing of it is asked for again.
    if (!known || known->missed) return read_model(id);
    const discover::Model model = *known;
    opened_[to_lower(model.id)] = model;
    learn({model}, 1, nullptr, true);
}

bool DiscoverState::slowly(const std::string& id) const {
    const auto since = opening_.find(to_lower(id));
    return since != opening_.end() && std::chrono::steady_clock::now() - since->second > kSlow;
}

void DiscoverState::read_model(const std::string& id) {
    const std::string key = to_lower(id);
    if (stopped_ || !opening_.try_emplace(key, std::chrono::steady_clock::now()).second) return;
    missing_.erase(key);
    failed_.erase(key);
    run([this, id, key](const CancelToken& cancel) -> std::function<void()> {
        std::optional<discover::Model> model;
        bool answered = false;
        try {
            model = reader_.model(id, cancel);
            answered = true;
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception&) {
        }
        return [this, id, key, model, answered] {
            opening_.erase(key);
            if (answered && !model) missing_.insert(key);
            if (!answered || (model && model->unread)) failed_.insert(key);
            const discover::Model* had = model_of(id);
            // One without its builds never takes the place of one with them.
            if (model && !(model->unread && had && !had->unread)) {
                opened_[key] = *model;
                // A repository of builds that was asked for may be what couldn't be read, not the model's own.
                const discover::Model* own = model_of(model->id);
                if (!(model->unread && own && !own->unread)) opened_[to_lower(model->id)] = *model;
                // Only what was missing in the lists, which have the builds most people get.
                if (key == to_lower(model->id)) {
                    if (day_) day_ = reader_.with(*day_, {*model});
                    for (discover::Model& found : found_ ? *found_ : std::vector<discover::Model>{}) {
                        if (found.missed && to_lower(found.id) == key) found = *model;
                    }
                }
                fits_.clear();
                if (!model->unread) learn({*model}, 1, nullptr, true);
            }
            changed.emit();
        };
    });
    // Then the page says that it is slower than usual.
    Glib::signal_timeout().connect_once([this, key, alive = alive_] {
        if (*alive && opening_.count(key)) changed.emit();
    }, static_cast<unsigned>(std::chrono::milliseconds(kSlow).count()) + 100);
    changed.emit();
}

void DiscoverState::go_to(const discover::Model& model, const HubBuild& build) {
    // It may be a part of what is about to be replaced.
    const discover::Model own = model;
    picked_[own.id] = build.file;
    opened_[to_lower(own.id)] = own;
    const Spot spot{Step::Model, own.id};
    if (spot == at_) changed.emit();
    else go(spot);
}

// ---- what was made from a model ------------------------------------------------------------------------------------

void DiscoverState::read_made(const Spot& spot) {
    const std::string key = spot.kind + ":" + spot.id;
    if (key == made_for_ && made_ && !made_->empty()) return;
    made_for_ = key;
    made_.reset();
    made_problem_.clear();
    run([this, key, spot](const CancelToken& cancel) -> std::function<void()> {
        std::vector<discover::Reader::Made> list;
        std::string problem;
        try {
            list = reader_.made_from(spot.id, spot.kind, cancel);
            if (list.empty()) problem = "Hugging Face didn’t give a list.";
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception& error) {
            problem = said(error);
        }
        return [this, key, list, problem] {
            if (made_for_ != key) return;
            made_ = list;
            made_problem_ = problem;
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
            model.unread = false;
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
    // New words end the search before them at once: an answer to other words is never shown.
    end_search();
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

void DiscoverState::end_search() {
    for (CancelToken* one : {&search_cancel_, &search_fits_}) {
        if (*one) (*one)->store(true);
        *one = nullptr;
    }
}

void DiscoverState::ask_hub() {
    end_search();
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
                const Groups now = groups();
                for (const auto* hits : {&now.more, &now.today, &now.close}) {
                    for (const discover::Hit& hit : *hits) shown.push_back(hit.model);
                }
                // New words end this too.
                learn(std::move(shown), 6, search_fits_ = make_cancel());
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
    end_search();
    ask_ = keep_ = {};
    typed.clear();
    order = discover::Order::Trending;
    found_.emplace();  // all of them are on the day's list
    chosen.clear();
    search_problem_.clear();
    back_ = {{Spot{}, scroll}};
    enter({Step::Search}, 0);
}

std::vector<discover::Hit> DiscoverState::Groups::all() const {
    std::vector<discover::Hit> hits = today;
    hits.insert(hits.end(), more.begin(), more.end());
    hits.insert(hits.end(), close.begin(), close.end());
    return hits;
}

DiscoverState::Groups DiscoverState::groups() {
    const discover::Day* day = known_day();
    const std::vector<discover::Model> today = discover::on_the_list(day ? day->models : std::vector<discover::Model>{}, ask_);
    std::vector<discover::Model> more;
    for (const discover::Model& model : found_ ? *found_ : std::vector<discover::Model>{}) {
        const std::string id = to_lower(model.id);
        const bool listed = std::any_of(today.begin(), today.end(), [&](const discover::Model& one) { return to_lower(one.id) == id; });
        if (!listed) more.push_back(model);
    }
    const auto in = [&](const std::vector<discover::Model>& models) {
        std::vector<discover::Hit> hits;
        for (const discover::Model& model : models) hits.push_back({model, fit(model, nullptr, &ask_)});
        return discover::find(hits, ask_, order, day ? day->coding_key : "", std::time(nullptr));
    };
    discover::Results own = in(today), others = in(more);
    Groups all{std::move(own.matches), std::move(others.matches), std::move(own.close)};
    std::move(others.close.begin(), others.close.end(), std::back_inserter(all.close));
    if (const size_t most = ask_.name.empty() ? 4 : 12; all.close.size() > most) all.close.erase(all.close.begin() + static_cast<std::ptrdiff_t>(most), all.close.end());
    return all;
}

// ---- kept between starts -------------------------------------------------------------------------------------------

DiscoverState::Kept& DiscoverState::kept() {
    if (kept_) return *kept_;
    kept_.emplace();
    try {
        kept_->order = saved_file::read_or_put_aside(data_home() / kKeptFile, [](const json& saved) { return saved_file::object(saved).value("putAway", std::vector<std::string>{}); });
        kept_->put_away = {kept_->order.begin(), kept_->order.end()};
    } catch (const std::exception&) {
        // One that can't be opened is as good as none.
    }
    return *kept_;
}

void DiscoverState::keep() {
    Kept& own = kept();
    if (own.order.size() > 200) own.order.erase(own.order.begin(), own.order.end() - 200);
    own.put_away = {own.order.begin(), own.order.end()};
    try {
        fs::create_directories(data_home());
        write_file_atomic(data_home() / kKeptFile, json{{"putAway", own.order}}.dump());
    } catch (const std::exception&) {
        // It still holds until Mason closes.
    }
    changed.emit();
}

std::optional<discover::Hit> DiscoverState::new_and_fits() {
    const discover::Day* day = known_day();
    if (!day) return std::nullopt;
    // The title bar speaks of right now, whatever Discover shows.
    return discover::new_and_fits(day_hits(false), day->coding_key, in_use(), kept().put_away, std::time(nullptr));
}

void DiscoverState::put_away(const std::string& id) {
    kept().order.push_back(id);
    keep();
}

}  // namespace mason::app
