#include "discover.hpp"

#include <cmath>

#include "least_used.hpp"

using namespace mason;
using term::columns;
using term::cut;
using term::fill;
using term::paint;
using term::plain;

namespace {
bool same_id(const std::string& one, const std::string& other) { return to_lower(one) == to_lower(other); }
const char* const kUnread = "Mason couldn’t read the builds.";
const char* const kNoAnswer = "Hugging Face didn’t answer.";
const char* const kTooLong = "Hugging Face took too long to answer.";

/// A mark that turns while something is under way.
std::string spinner() {
    static const char* const marks[] = {"⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"};
    const auto now = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
    return paint(term::accent, marks[now / 120 % 10]);
}
}  // namespace

// ---- what is known -------------------------------------------------------------------------------------------------

/// This computer: the graphics memory with the model in use out of the way, the files here and what llama.cpp loads.
void DiscoverTerminal::read_pc() {
    files_ = host_.files(false);
    if (const std::string runtime = llama::find(); runtime != runtime_ || !library_) {
        runtime_ = runtime;
        library_.reset();
        if (!runtime.empty()) library_ = llama::read_library(runtime);
    }
    set_rooms(std::nullopt);
}

void DiscoverTerminal::set_rooms(const std::optional<MemoryReading>& reading) {
    pc_ = discover::pc_of(host_.room(reading));
    const std::optional<model_card::Room> open = least_used::room(pc_.room, host_.home);
    pc_open_ = open ? std::optional(discover::pc_of(*open)) : std::nullopt;
    reader_.use(discover::FitEngine::of(runtime_, pc_.room.memory));
    fits_.clear();
}

std::vector<discover::Model> DiscoverTerminal::by_trend() const {
    std::vector<Model> models = day_ ? day_->models : std::vector<Model>{};
    std::stable_sort(models.begin(), models.end(), [](const Model& a, const Model& b) { return a.trending > b.trending; });
    return models;
}

bool DiscoverTerminal::within(std::chrono::seconds most, const CancelToken& cancel, const std::function<void(const CancelToken&)>& work) {
    const CancelToken mine = make_cancel();
    const auto until = std::chrono::steady_clock::now() + most;
    std::future<void> answer = std::async(std::launch::async, [&] { work(mine); });
    bool slow = false;
    while (answer.wait_for(std::chrono::milliseconds(50)) != std::future_status::ready) {
        slow = slow || std::chrono::steady_clock::now() > until;
        if (*cancel || slow) mine->store(true);
    }
    try {
        answer.get();
    } catch (const Cancelled&) {
        if (!slow || *cancel) throw;
        return false;
    }
    return true;
}

std::function<std::vector<HubBuild>(const discover::Model&)> DiscoverTerminal::builds_to_read(bool every) {
    if (every) return [](const Model& model) { return discover::runnable(model.build); };
    std::vector<discover::Pc> rooms{pc_};
    if (pc_open_) rooms.push_back(*pc_open_);
    return [this, rooms](const Model& model) { return discover::best_in(model, rooms, [this](const Model& of, const HubBuild& one) { return reader_.known(of, one); }); };
}

/// The builds of a model that was opened and are here: the engine is asked about them as about the others, so the list
/// doesn't set an exact figure beside a guess.
std::vector<DiscoverTerminal::FileToMeasure> DiscoverTerminal::files_to_measure(const std::vector<Model>& models) const {
    std::vector<FileToMeasure> all;
    const std::string server = llama::find();
    if (server.empty() || needs::tool(server).empty()) return all;
    for (const Model& model : models) {
        for (const LocalModel* file : files_here(model)) {
            if (file->transformers) continue;
            if (const auto judged = host_.judged(*file, pc_.room)) all.push_back({file->path, server, judged->memory.devices, !judged->memory.gpu, needs::few_sizes(judged->profile)});
        }
    }
    return all;
}

void DiscoverTerminal::measure(const std::vector<FileToMeasure>& files, const CancelToken& cancel) const {
    for (const FileToMeasure& file : files) {
        if (is_cancelled(cancel)) return;
        needs::measure(file.path, file.server, file.devices, file.cpu, file.sizes, cancel, host_.home);
    }
}

void DiscoverTerminal::learn(const std::vector<Model>& models, size_t most, bool every) {
    static const std::string label = "Working out what fits";
    const auto builds = builds_to_read(every);
    host_.busy(label, [&](const CancelToken& cancel, const Host::Say& say) {
        const auto far = [&] {
            const auto left = std::count_if(models.begin(), models.end(), [&](const Model& model) { return reader_.checking(model); });
            say(models.size() > 1 && left > 0 ? label + ", " + std::to_string(models.size() - static_cast<size_t>(left)) + " of " + std::to_string(models.size()) + " models" : label);
        };
        within(std::chrono::seconds(60), cancel, [&, files = every ? files_to_measure(models) : std::vector<FileToMeasure>{}](const CancelToken& mine) {
            reader_.learn(models, most, far, mine, builds, std::chrono::seconds(40));
            measure(files, mine);
        });
        check_cancel(cancel);
    });
    fits_.clear();
}

/// The day's list: from this computer when it is fresh, else read again. The old one stays when that fails, and only what
/// couldn't be read is asked for again.
void DiscoverTerminal::read_day() {
    if (!day_) day_ = reader_.saved();
    problem_.clear();
    try {
        if (day_is_old()) {
            host_.busy("Reading today’s list on Hugging Face", [&](const CancelToken& cancel, const Host::Say& say) {
                day_ = reader_.day(cancel, [&](const std::vector<Model>& models, size_t total) { say(arriving_line(models.size(), total)); });
            });
        } else if (day_missed()) {
            host_.busy("Reading what was missing", [&](const CancelToken& cancel, const Host::Say&) { day_ = reader_.mend(*day_, cancel); });
        }
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception& error) {
        problem_ = trouble(error);
    }
    fits_.clear();
}

const LocalModel* DiscoverTerminal::file_of(const HubBuild& build) const {
    const std::string name = to_lower(fs::path(build.files().front().file).filename().string());
    for (const LocalModel& file : files_) {
        if (file.startable() && file.bytes == build.bytes && to_lower(fs::path(file.path).filename().string()) == name) return &file;
    }
    return nullptr;
}

std::vector<const LocalModel*> DiscoverTerminal::files_here(const Model& model) const {
    std::vector<const LocalModel*> found;
    for (const LocalModel& file : files_) {
        if (file.startable() && discover::is_file(model, file)) found.push_back(&file);
    }
    // The one in use first, then a loaded one.
    const auto rank = [this](const LocalModel* file) { return file->path == host_.in_use() ? 0 : host_.loaded(file->path) ? 1 : 2; };
    std::stable_sort(found.begin(), found.end(), [&](const auto* one, const auto* two) { return rank(one) < rank(two); });
    return found;
}

discover::Fit DiscoverTerminal::fit_here(const Model& model, const HubBuild* build, const discover::Ask* ask, bool best, bool alone) {
    alone = alone && pc_open_;
    const std::string key = model.id + "@" + (model.build ? model.build->id + "#" + std::to_string(model.build->builds.size()) : "") + (model.unread ? "?" : "") + (best ? "|best|" : "|") + (alone ? "alone|" : "|") + (build ? build->file : ask ? ask->quant : "") + "|" +
                            (build || !ask || !ask->under_gb ? "" : std::to_string(*ask->under_gb));
    if (const auto known = fits_.find(key); known != fits_.end()) return known->second;
    const discover::Pc& pc = alone ? *pc_open_ : pc_;
    const discover::Loads loads = [this](const std::string& architecture) -> std::optional<bool> { return library_ ? llama::loads(*library_, architecture) : std::nullopt; };
    const discover::Known known = [this](const Model& of, const HubBuild& one) { return reader_.known(of, one); };
    const std::string quant = ask ? ask->quant : "";
    const std::optional<double> under_gb = ask ? ask->under_gb : std::nullopt;
    // The file that is here and was asked for; without one, the best build, which may be here too.
    std::optional<HubBuild> own;
    if (build) own = *build;
    if (!own && !best) {
        const auto files = files_here(model);
        own = discover::mine(model, files, !files.empty() && (files.front()->path == host_.in_use() || host_.loaded(files.front()->path)), pc, known, quant, under_gb);
    }
    if (!own) own = discover::fit(model, pc, quant, loads, "", known, under_gb).build;
    if (!own) return fits_[key] = discover::fit(model, pc, "", nullptr, "", known);
    const LocalModel* file = file_of(*own);
    const std::string here = !file ? "" : file->path == host_.in_use() ? "In use" : "On this computer";
    Fit fit = discover::fit_of(model, *own, pc, loads, here, known);
    // A file that is here is judged as the card does, from the file itself and what Mason has seen of it.
    if (file) {
        if (const auto judged = host_.judged(*file, pc.room)) {
            fit = discover::placed(*own, fit.bytes, judged->profile, judged->memory, judged->record ? &*judged->record : nullptr);
            fit.here = here;
        }
    }
    if (file) fit.bytes = static_cast<double>(file->on_disk());
    if (here == "In use") fit.room = host_.loaded(file->path).value_or(fit.room);
    // Until it is worked out nothing is said; what was only estimated could be another answer.
    using discover::Place;
    if (here.empty() && (fit.place == Place::Graphics || fit.place == Place::Split || fit.place == Place::TooBig) && (reader_.checking(model) || (arriving_ && !reader_.known(model, *own)))) fit.checking = true;
    return fits_[key] = fit;
}

std::optional<discover::Fit> DiscoverTerminal::open_fit(const Model& model, const HubBuild* build, bool best) {
    if (!pc_open_) return std::nullopt;
    const Fit now = fit_here(model, build, nullptr, best), open = fit_here(model, build, nullptr, best, true);
    return now.checking || open.checking || !open.differs(now) ? std::nullopt : std::optional(open);
}

std::vector<discover::Hit> DiscoverTerminal::day_hits(bool alone) {
    std::vector<Hit> all;
    if (day_) {
        for (const Model& model : day_->models) all.push_back({model, fit_here(model, nullptr, nullptr, false, alone)});
    }
    return all;
}

bool DiscoverTerminal::day_differs() {
    return pc_open_ && day_ && std::any_of(day_->models.begin(), day_->models.end(), [this](const Model& model) { return open_fit(model).has_value(); });
}

std::string DiscoverTerminal::count_line() {
    if (!pc_open_ || !day_) return "";
    const auto fits = [this](bool alone) {
        std::vector<Fit> all;
        for (Hit& hit : day_hits(alone)) all.push_back(std::move(hit.fit));
        return all;
    };
    const std::vector<Fit> now = fits(false);
    return std::any_of(now.begin(), now.end(), [](const Fit& fit) { return fit.checking; }) ? "" : discover::fitting_line(now, fits(true));
}

std::vector<std::string> DiscoverTerminal::alone_lines() {
    if (!pc_open_) return {};
    std::vector<std::string> lines{least_used::apps_line(pc_.room, pc_open_->room), count_line()};
    std::erase(lines, "");
    return lines;
}

std::string DiscoverTerminal::maker_name(const std::string& maker) {
    const auto about = reader_.maker_of(maker);
    return plain(about && !about->name.empty() ? about->name : discover::maker_name(day_ ? &*day_ : nullptr, maker));
}

std::vector<discover::Model> DiscoverTerminal::Found::all() const {
    std::vector<Model> models;
    for (const auto* part : {&more, &today, &close}) {
        for (const Hit& hit : *part) models.push_back(hit.model);
    }
    return models;
}

DiscoverTerminal::Found DiscoverTerminal::search_hits(const discover::Ask& ask, discover::Order order, const std::vector<Model>* found) {
    const std::vector<Model> today = discover::on_the_list(day_ ? day_->models : std::vector<Model>{}, ask);
    std::vector<Model> more;
    for (const Model& model : found ? *found : std::vector<Model>{}) {
        const bool listed = std::any_of(today.begin(), today.end(), [&](const Model& one) { return same_id(one.id, model.id); });
        if (!listed) more.push_back(model);
    }
    const auto in = [&](const std::vector<Model>& models) {
        std::vector<Hit> judged;
        for (const Model& model : models) judged.push_back({model, fit_here(model, nullptr, &ask)});
        return discover::find(judged, ask, order, day_ ? day_->coding_key : "", std::time(nullptr));
    };
    discover::Results own = in(today), others = in(more);
    Found all{std::move(own.matches), std::move(others.matches), std::move(own.close)};
    std::move(others.close.begin(), others.close.end(), std::back_inserter(all.close));
    const size_t most = ask.name.empty() ? 4 : 12;
    if (all.close.size() > most) all.close.erase(all.close.begin() + static_cast<std::ptrdiff_t>(most), all.close.end());
    return all;
}

discover::Model DiscoverTerminal::whole(const Model& model, const std::string& asked) {
    if (!model.missed) return model;
    std::optional<Model> read;
    try {
        host_.busy("Reading the builds on Hugging Face", [&](const CancelToken& cancel, const Host::Say&) { read = reader_.model(asked, cancel); });
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception&) {
    }
    if (!read || (read->unread && !model.unread)) return model;
    if (day_ && same_id(read->id, asked)) day_ = reader_.with(*day_, {*read});
    for (Model& one : list_) {
        if (same_id(one.id, asked)) one = *read;
    }
    fits_.clear();
    return *read;
}

/// The model a number of the last list or an OWNER/NAME means, with its builds' needs read.
std::optional<discover::Model> DiscoverTerminal::listed(const std::string& word) {
    std::optional<Model> model;
    const bool counted = number(word);
    if (!day_) day_ = reader_.saved();
    if (counted) {
        if (list_.empty()) throw Error(prints_ ? "Name a model, such as mason discover OWNER/NAME." : "List some first with /discover, or search with /discover TEXT.");
        const size_t at = static_cast<size_t>(std::atoi(word.c_str()));
        if (at < 1 || at > list_.size()) throw Error("The last list has 1 to " + std::to_string(list_.size()) + ".");
        model = list_[at - 1];
    } else if (const auto known = opened_.find(to_lower(word)); known != opened_.end()) {
        model = known->second;
    } else {
        for (const Model& one : day_ ? day_->models : std::vector<Model>{}) {
            if (same_id(one.id, word)) model = one;
        }
        if (!model) {
            try {
                host_.busy("Reading " + word, [&](const CancelToken& cancel, const Host::Say&) { model = reader_.model(word, cancel); });
            } catch (const Cancelled&) {
                throw;
            } catch (const std::exception& error) {
                term::line();
                term::line("  " + warn(trouble(error)));
                term::line("  " + again_line(word));
                return std::nullopt;
            }
        }
        if (!model) {
            term::line("  " + warn("Mason couldn’t find that model. ") + dim(plain(word) + " isn’t on Hugging Face."));
            return std::nullopt;
        }
    }
    // Asked for by a repository of builds, it is that one that is read again.
    model = whole(*model, counted ? model->id : word);
    if (!counted && !model->missed) opened_[to_lower(word)] = *model;
    learn({*model}, 1, true);
    return model;
}

// ---- words and lines -----------------------------------------------------------------------------------------------

/// A model's fit in the width of a list: "256K", "slower", "in use", "too big".
std::string DiscoverTerminal::fit_word(const Fit& fit) { return paint(ink(fit.line().tone), fit.here == "In use" ? "in use" : !fit.here.empty() ? "downloaded" : short_word(fit)); }

std::string DiscoverTerminal::short_word(const Fit& fit) {
    using discover::Place;
    if (fit.checking) return "checking…";
    switch (fit.place) {
        case Place::Graphics: return context_label(fit.room);
        case Place::Split: return "slower";
        case Place::TooBig: return "too big";
        case Place::NeedsAccess: return "needs access";
        case Place::NeedsEngine: return "needs update";
        case Place::Unread: return "couldn’t read";
        case Place::Unchecked: return "unknown";
        case Place::NoBuild: break;
    }
    return "no build yet";
}

std::string DiscoverTerminal::about_line(const Model& model, bool licence) {
    std::vector<std::string> said;
    for (const std::string& part : {maker_name(model.maker()), discover::weight_beside(model), discover::age(model.created, std::time(nullptr)), licence ? plain(discover::licence(model.license)) : ""}) {
        if (!part.empty()) said.push_back(part);
    }
    return join(said, ", ");
}

std::string DiscoverTerminal::ask_line(const discover::Ask& ask) {
    std::vector<std::string> parts;
    if (!ask.name.empty()) parts.push_back("“" + plain(ask.name) + "”");
    for (const auto& [label, without] : discover::chips(ask, maker_name(ask.maker))) parts.push_back(parts.empty() || label == ask.quant ? label : lower_first(label));
    if (parts.empty() && !ask.repository.empty()) parts.push_back(plain(ask.repository));
    return join(parts, ", ");
}

std::string DiscoverTerminal::bar(int width, const std::vector<std::pair<double, std::string>>& parts) {
    std::string bar;
    double sum = 0;
    int at = 0;
    const auto repeat = [](const char* mark, int times) {
        std::string line;
        for (int i = 0; i < times; i++) line += mark;
        return line;
    };
    for (const auto& [part, style] : parts) {
        sum += part;
        const int to = std::clamp(static_cast<int>(std::lround(sum * width)), at, width);
        bar += paint(style, repeat("━", to - at));
        at = to;
    }
    return bar + dim(repeat("─", width - at));
}

std::string DiscoverTerminal::best_word(const Model& model, const Fit& fit) {
    if (!fit.wholly() || !fit.build) return "";
    const Fit best = fit_here(model, nullptr, nullptr, true);
    if (!best.build || best.build->file != fit.build->file) return "";
    const auto open = open_fit(model, nullptr, true);
    return open && open->build && open->build->file != fit.build->file ? "best fit now" : "best fit";
}

std::vector<std::string> DiscoverTerminal::alone_lines(const Model& model, const Fit& fit) {
    if (!fit.build || !pc_open_) return {};
    // For the best fit another build may be it.
    const Fit best = fit_here(model, nullptr, nullptr, true);
    const auto open = best.build && best.build->file == fit.build->file ? open_fit(model, nullptr, true) : open_fit(model, &*fit.build);
    if (!open || !open->build) return {};
    return {least_used::apps_line(pc_.room, pc_open_->room), "With nothing else open: " + (open->build->file == fit.build->file ? "" : plain(discover::build_name(*open->build)) + ", ") + lower_first(open->word().text)};
}

/// How a build sits here, with the numbers and words of the model card.
std::vector<std::string> DiscoverTerminal::fit_lines(const Model& model, const Fit& fit, int width, bool alone, const std::string& again) {
    std::vector<std::string> lines;
    const auto say = [&](const std::string& text, Tone tone) {
        for (const std::string& line : term::wrap(text, width)) lines.push_back(paint(tone == Tone::Good ? term::dim : ink(tone), line));
    };
    const auto with_alone = [&] {
        if (!alone) return lines;
        for (const std::string& text : alone_lines(model, fit)) say(text, Tone::Muted);
        return lines;
    };
    if (fit.place == discover::Place::Unread) {
        if (width > 62) {
            lines.push_back(warn(kUnread) + " " + dim(kNoAnswer));
        } else {
            say(kUnread, Tone::Tight);
            say(kNoAnswer, Tone::Muted);
        }
        lines.push_back(again);
        return lines;
    }
    if (fit.checking) return {spinner() + dim(" Checking the fit…")};
    if (!fit.build) {
        lines.push_back(bold("No build to run yet"));
        say("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", Tone::Muted);
        return lines;
    }
    if (fit.place == discover::Place::NeedsEngine) say("Your llama.cpp doesn’t know this model yet. /models runtime updates it.", Tone::Tight);
    const std::string word = best_word(model, fit), best = word.empty() ? "" : "   " + paint(term::green, word);
    // A file that is here says more of itself than its header on Hugging Face.
    const LocalModel* file = file_of(*fit.build);
    const auto judged = file ? host_.judged(*file, pc_.room) : std::nullopt;
    const std::optional<MemoryProfile> known = judged ? std::optional(judged->profile) : reader_.known(model, *fit.build);
    const std::optional<model_card::Card> card = discover::card_of(file ? discover::with_files(model, {file}) : model, fit, pc_, known, runtime_);
    if (!card) {
        lines.push_back(bold(fit.line().text) + best);
        say(model.build && model.build->gated ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", Tone::Muted);
        return with_alone();
    }
    if (card->label_tone == Tone::Over) {
        lines.push_back(bold(card->headline) + "   " + paint(term::red, "too big"));
        for (const model_card::Line& line : card->lines) say(line.text, line.tone);
        return with_alone();
    }
    lines.push_back(bold(card->headline) + (fit.wholly() ? best : "   " + warn("slower")));
    std::vector<std::pair<double, std::string>> parts;
    for (const model_card::Segment& segment : card->segments) {
        using Kind = model_card::Segment::Kind;
        parts.push_back({segment.share, segment.kind == Kind::Model ? term::accent : segment.kind == Kind::Context ? term::cyan : term::dim});
    }
    if (!parts.empty()) lines.push_back(bar(std::min(40, width), parts));
    // The coding line is left out: the context says as much. That the model was squeezed too far stays.
    for (size_t i = card->lines.size() > 2 && card->lines.front().text != kSqueezedTooFar ? 1 : 0; i < card->lines.size(); i++) say(card->lines[i].text, card->lines[i].tone);
    return with_alone();
}

std::vector<std::string> DiscoverTerminal::others_unread(const Model& model, const Fit& fit, int width, const std::string& again) {
    if (!model.unread || !fit.build) return {};
    std::vector<std::string> lines;
    if (!fit.here.empty()) lines.push_back(paint(term::green, fit.here));
    lines.push_back("");
    for (const std::string& line : term::wrap("Mason couldn’t read the other builds. " + std::string(kNoAnswer), width)) lines.push_back(warn(line));
    lines.push_back(again);
    return lines;
}

std::vector<std::string> DiscoverTerminal::abilities(const Model& model) {
    std::vector<std::string> can;
    for (const std::string& what : discover::can_do(model)) can.push_back(paint(term::green, "✓") + " " + lower_first(what));
    return can;
}

std::vector<std::string> DiscoverTerminal::Table::print() const {
    std::vector<std::string> all = lines;
    if (!heads.empty()) all.insert(all.begin(), heads);
    return all;
}

DiscoverTerminal::Table DiscoverTerminal::build_table(const Model& model, const std::string& marked, bool all, int width, const discover::Ask* ask) {
    const std::vector<HubBuild> builds = discover::runnable(model.build);
    const Fit best = fit_here(model, nullptr, ask, true);
    const auto rows_with = [&](const std::optional<HubBuild>& alone) {
        return discover::rows(builds, best.build, best.wholly(), alone, [&](const HubBuild& build) { return build.file == marked || file_of(build); }, all);
    };
    Table table;
    table.rows = rows_with(pc_open_ ? fit_here(model, nullptr, ask, true, true).build : std::nullopt);
    const bool differs = pc_open_ && std::any_of(table.rows.begin(), table.rows.end(), [&](const discover::BuildRow& row) { return open_fit(model, &row.build).has_value(); });
    if (!differs) table.rows = rows_with(std::nullopt);
    if (table.rows.empty()) return table;
    struct Cell {
        std::string name, size, tag;
        Fit now, open;
        bool marked = false;
    };
    std::vector<Cell> cells;
    for (const discover::BuildRow& row : table.rows) {
        Cell cell{cut(plain(discover::build_name(row.build)), 16), "", "", fit_here(model, &row.build), {}, row.build.file == marked};
        cell.size = size_word(cell.now);
        cell.open = differs ? fit_here(model, &row.build, nullptr, false, true) : cell.now;
        const std::string& ink = row.tag == "Best alone" ? term::accent : starts_with(row.tag, "Best") || starts_with(row.tag, "Closest") ? term::bold : term::dim;
        cell.tag = paint(ink, lower_first(row.tag));
        if (!cell.now.here.empty()) cell.tag += (row.tag.empty() ? "" : dim(", ")) + paint(term::green, lower_first(cell.now.here));
        cells.push_back(std::move(cell));
    }
    const std::string now_head = "right now", open_head = "nothing else open";
    const auto word = [](const Fit& fit, bool tight) { return tight || fit.place == discover::Place::NeedsEngine ? short_word(fit) : lower_first(fit.word().text); };
    const auto widest = [&](const std::function<std::string(const Cell&)>& part) {
        int most = 0;
        for (const Cell& cell : cells) most = std::max(most, columns(part(cell)));
        return most;
    };
    const int name = widest([](const Cell& cell) { return cell.name; }), size = widest([](const Cell& cell) { return cell.size; }), tags = widest([](const Cell& cell) { return cell.tag; });
    const auto now_wide = [&](bool two, bool tight) { return std::max(two ? columns(now_head) : 0, widest([&](const Cell& cell) { return word(cell.now, tight); })); };
    const auto open_wide = [&](bool tight) { return std::max(columns(open_head), widest([&](const Cell& cell) { return word(cell.open, tight); })); };
    const auto wide = [&](bool two, bool tight) { return 2 + name + size + (tight ? 4 : 7) + now_wide(two, tight) + (two ? 2 + open_wide(tight) : 0) + tags; };
    // Two columns only where they have the room; else the line under the fit says it.
    table.two = differs && wide(true, true) <= width;
    const bool tight = wide(table.two, false) > width;
    const auto gap = [&](int columns) { return std::string(static_cast<size_t>(tight ? 1 : columns), ' '); };
    const int first = now_wide(table.two, tight), second = open_wide(tight);
    const auto ink_of = [](const Fit& fit, bool now) -> std::string {
        using discover::Place;
        if (fit.checking) return term::dim;
        switch (fit.place) {
            case Place::Graphics: return now ? term::green : "";
            case Place::Split:
            case Place::NeedsAccess:
            case Place::NeedsEngine: return term::yellow;
            case Place::TooBig: return term::red;
            default: return term::dim;
        }
    };
    if (table.two) table.heads = std::string(static_cast<size_t>(2 + name + size), ' ') + gap(2) + gap(3) + dim(fill(now_head, first) + "  " + open_head);
    for (const Cell& cell : cells) {
        std::string line = (cell.marked ? accent("› ") : "  ") + fill(cell.marked ? bold(cell.name) : cell.name, name) + gap(2) + term::right_align(cell.size, static_cast<size_t>(size)) + gap(3) + fill(paint(ink_of(cell.now, true), word(cell.now, tight)), first) + "  " +
                           (table.two ? fill(paint(ink_of(cell.open, false), word(cell.open, tight)), second) + "  " : "") + cell.tag;
        line = fill(line, std::min(width, columns(line)));
        while (!line.empty() && line.back() == ' ') line.pop_back();
        table.lines.push_back(std::move(line));
    }
    return table;
}

std::vector<std::string> DiscoverTerminal::score_lines(const Model& model) {
    const discover::Day* day = day_ ? &*day_ : nullptr;
    const std::vector<discover::Score> scores = discover::shown(model, day ? day->coding_key : "");
    std::vector<std::string> lines;
    for (const discover::Score& score : scores) lines.push_back(fill(cut(plain(discover::score_name(score, day)), 26), 28) + bold(discover::score_text(score.value)));
    lines.push_back(dim(discover::reported_by(scores, maker_name(model.maker()))));
    return lines;
}

std::string DiscoverTerminal::made_line(const Model& model) {
    std::vector<std::string> said;
    for (const auto& [count, word] : {std::pair{model.builds, "build"}, {model.fine_tunes, "fine-tune"}, {model.add_ons, "add-on"}, {model.speed_helpers, "speed helper"}}) {
        if (count > 0) said.push_back(discover::whole(count) + " " + word + (count == 1 ? "" : "s"));
    }
    return join(said, ", ");
}

std::string DiscoverTerminal::pc_line() const {
    const MemoryReading& memory = pc_.room.memory;
    char size[48];
    if (memory.gpu && memory.total_bytes > 0) {
        std::snprintf(size, sizeof size, ", %.0f GB", memory.total_bytes / kGiB);
        return short_device_name(memory.device) + size;
    }
    if (memory.system_total_bytes <= 0) return "";
    std::snprintf(size, sizeof size, "%.0f GB of memory", memory.system_total_bytes / kGiB);
    return size;
}

/// The day's sections, with what each says beside a model's name.
std::vector<std::pair<std::string, std::vector<DiscoverTerminal::Row>>> DiscoverTerminal::sections(const std::vector<Hit>& all) {
    std::vector<std::pair<std::string, std::vector<Row>>> found;
    const auto add = [&](const char* name, const std::vector<Hit>& hits, bool scores) {
        if (hits.empty()) return;
        std::vector<Row> rows;
        for (const Hit& hit : hits) {
            const discover::Score* score = scores ? discover::score(hit.model, day_->coding_key) : nullptr;
            rows.push_back(score ? Row{hit, discover::score_text(score->value), dim(plain(discover::score_name(*score, &*day_)))} : Row{hit, size_word(hit.fit), fit_word(hit.fit)});
        }
        found.push_back({name, std::move(rows)});
    };
    add("Trending this week", discover::trending(all, 5), false);
    add("Best at coding that fits", discover::best_at_coding(all, day_->coding_key), true);
    add("Small and quick", discover::small_ones(all), false);
    return found;
}

// ---- the command ---------------------------------------------------------------------------------------------------

bool DiscoverTerminal::command(const std::string& text, bool prints) {
    prints_ = prints;
    const std::string rest = trim(text);
    const std::vector<std::string> words = split(rest, ' ', false);
    const auto which = [](const std::string& word) { return number(word) || word.find('/') != std::string::npos; };
    if ((words.size() == 2 || words.size() == 3) && to_lower(words[0]) == "get" && which(words[1])) return get(words[1], words.size() > 2 ? words[2] : "");
    read_pc();
    const bool every = words.size() == 2 && to_lower(words[1]) == "builds" && which(words[0]);
    const std::string named = every ? words[0] : rest;
    const auto details = [&](const std::string& word) {
        const auto model = listed(word);
        if (model) print_details(*model, every);
        return model.has_value();
    };
    if (number(named) && (every || !prints)) return details(named);
    read_day();
    if (rest.empty()) {
        if (day_) learn(by_trend(), discover::kDayModels);
        return print_day();
    }
    const discover::Ask ask = discover::parse(named);
    return ask.repository.empty() ? print_search(ask, rest) : details(ask.repository);
}

bool DiscoverTerminal::print_day() {
    term::line();
    if (!day_) {
        term::line("  " + warn(problem_.empty() ? "There is no list yet." : problem_));
        term::line(dim(std::string("  Discover reads what is new from Hugging Face. Your own models still work") + (prints_ ? "." : ": /models")));
        return false;
    }
    const std::vector<Hit> all = day_hits();
    std::vector<std::string> ids;
    for (const Hit& hit : all) ids.push_back(hit.model.id);
    const auto names = discover::titles(ids);
    std::vector<Model> shown;
    const int name = std::clamp(term::width() - 40, 20, 34);
    term::line("  " + bold("Discover") + "   " + dim(day_differs() ? model_card::free_line(pc_.free) : pc_line()));
    if (!problem_.empty()) term::line("  " + warn("From " + term::short_date(day_->at) + ". " + problem_));
    for (const auto& [heads, rows] : sections(all)) {
        term::line();
        term::line("      " + heading(heads));
        for (const Row& row : rows) {
            size_t at = 0;
            while (at < shown.size() && shown[at].id != row.hit.model.id) at++;
            if (at == shown.size()) shown.push_back(row.hit.model);
            term::line("  " + accent(term::left_pad(std::to_string(at + 1), 2)) + "  " + fill(cut(plain(names.at(row.hit.model.id)), name), name) + "  " + dim(term::right_align(row.size, 8)) + "  " + row.word);
        }
    }
    if (!count_line().empty()) {
        term::line();
        for (const std::string& line : alone_lines()) term::line("  " + dim(line));
    }
    list_ = std::move(shown);
    hints("search in plain words", "/discover reads images under 20 GB");
    return true;
}

void DiscoverTerminal::hints(const std::string& what, const std::string& example) {
    if (list_.empty()) return;
    term::line();
    if (prints_) term::line("  " + accent("mason discover " + plain(list_[0].id)) + dim(" details"));
    else term::line("  " + accent("/discover 1") + dim(" details   ") + accent("/discover get 1") + dim(" download   ") + accent(example) + (what.empty() ? "" : dim(" " + what)));
}

/// What matches on today's list is there at once; what Hugging Face has besides comes under it (docs/design/model-pages.md §3).
bool DiscoverTerminal::print_search(const discover::Ask& ask, const std::string& typed) {
    using discover::Order;
    const std::string more_heads = "More on Hugging Face";
    const int name = std::clamp(term::width() - 48, 20, 34);
    std::vector<Model> shown;
    bool space = false;
    const auto rows = [&](const std::string& heads, const std::vector<Hit>& hits, size_t most, const std::function<std::string(const Hit&)>& says) {
        std::vector<std::string> ids;
        for (const Hit& hit : hits) ids.push_back(hit.model.id);
        const auto names = discover::titles(ids);
        if (std::exchange(space, true)) term::line();
        term::line("  " + bold(heads));
        for (size_t i = 0; i < std::min(most, hits.size()); i++) {
            shown.push_back(hits[i].model);
            term::line("  " + accent(term::left_pad(std::to_string(shown.size()), 2)) + "  " + fill(bold(cut(plain(names.at(hits[i].model.id)), name)), name) + "  " + says(hits[i]));
        }
        if (hits.size() > most) term::line(dim("      " + std::to_string(hits.size() - most) + " more match. Add a word to narrow them."));
        list_ = shown;
    };
    const auto sized = [](const Hit& hit) { return term::right_align(size_word(hit.fit), 8) + "  " + paint(ink(hit.fit.line().tone), lower_first(hit.fit.line().text)); };
    Found all = search_hits(ask, Order::BestMatch, nullptr);
    if (all.today.size() + all.close.size() > 0) {
        learn(all.all(), 6);
        all = search_hits(ask, Order::BestMatch, nullptr);
    }
    term::line();
    if (!discover::chips(ask, maker_name(ask.maker)).empty()) {
        term::line("  " + dim(ask_line(ask)));
        term::line();
    }
    const std::vector<Hit> today = all.today;
    if (!today.empty()) rows("On today’s list", today, 10, sized);
    // The heading stands while it is asked, and goes again when there is nothing under it.
    struct Stands {
        explicit Stands(std::vector<std::string> lines) { term::set_rows(lines); }
        ~Stands() { term::set_rows({}); }
    };
    std::string problem;
    std::vector<Model> found;
    {
        const Stands stands(space ? std::vector<std::string>{"", "  " + bold(more_heads)} : std::vector<std::string>{"  " + bold(more_heads)});
        try {
            bool whole = true;
            host_.busy("Searching…", [&](const CancelToken& cancel, const Host::Say&) {
                whole = within(std::chrono::seconds(60), cancel, [&](const CancelToken& mine) { found = reader_.search(ask, day_ ? &*day_ : nullptr, mine); });
            });
            if (!whole) problem = kTooLong;
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception& error) {
            problem = trouble(error);
        }
        if (problem.empty()) {
            all = search_hits(ask, Order::BestMatch, &found);
            if (all.more.size() + all.close.size() > 0) {
                std::vector<Model> wanted;
                for (const auto* part : {&all.more, &all.close}) {
                    for (const Hit& hit : *part) wanted.push_back(hit.model);
                }
                learn(wanted, 6);
                all = search_hits(ask, Order::BestMatch, &found);
            }
        }
    }
    if (!problem.empty()) {
        if (space) term::line();
        term::line("  " + warn(problem) + dim(!today.empty() ? " There may be more than today’s list has." : " Mason couldn’t look any further than today’s list."));
        term::line("  " + again_line(typed));
        return !today.empty();
    }
    if (!all.more.empty()) rows(more_heads, all.more, 10, sized);
    if (!all.close.empty()) {
        if (today.empty() && all.more.empty()) term::line(dim("  Nothing matches all of that. These come close."));
        rows("Close to what you asked", all.close, 4, [&](const Hit& hit) { return dim(cut(plain(hit.miss), std::max(10, term::width() - name - 8))); });
    } else if (today.empty() && all.more.empty()) {
        const bool called = !ask.name.empty();
        term::line("  " + bold(called ? "No model is called “" + plain(ask.name) + "”." : "No model has all of that."));
        term::line(dim(called ? "  Mason searched today’s list and all of Hugging Face." : "  Mason looked at today’s list and what is trending on Hugging Face."));
        return true;
    }
    hints("", "/discover");
    return true;
}

void DiscoverTerminal::print_details(const Model& read, bool every) {
    const Model model = with_here(read);
    const int width = std::min(92, term::width() - 4);
    const Fit fit = fit_here(model);
    size_t at = 0;
    while (at < list_.size() && list_[at].id != model.id) at++;
    const std::string which = at < list_.size() && !prints_ ? std::to_string(at + 1) : plain(model.id);
    const std::vector<HubBuild> builds = discover::runnable(model.build);
    const Table table = build_table(model, fit.build ? fit.build->file : "", every, width);
    const auto part = [](const std::string& name) {
        term::line();
        term::line("  " + heading(name));
    };
    term::line();
    term::line("  " + bold(title(model.id)) + "   " + dim(about_line(model, true)));
    if (!every) {
        if (!model.words.empty()) {
            term::line();
            for (const std::string& line : term::wrap(plain(model.words), width)) term::line("  " + line);
        }
        if (const auto can = abilities(model); !can.empty()) {
            term::line();
            term::line("  " + join(can, "  "));
        }
    }
    if (!every || builds.empty()) {
        term::line();
        for (const std::string& line : fit_lines(model, fit, width, false, again_line(which))) term::line("  " + line);
        for (const std::string& line : others_unread(model, fit, width, again_line(which))) term::line("  " + line);
    }
    if (!builds.empty()) {
        // Files that are only here come from no repository.
        const std::string from = model.build_maker().empty() ? "" : maker_name(model.build_maker());
        term::line();
        if (!table.two) term::line("  " + bold("Builds"));
        for (const std::string& line : table.print()) term::line("  " + line);
        if (table.rows.size() < builds.size()) {
            const std::string many = "    " + dim(std::to_string(builds.size()) + " in all" + (from.empty() ? "." : ", from " + from + ".")), lists = accent((prints_ ? "mason discover " : "/discover ") + which + " builds") + dim(" lists every one.");
            if (columns(many + " " + lists) < term::width()) {
                term::line(many + " " + lists);
            } else {
                term::line(many);
                term::line("    " + lists);
            }
        } else if (!from.empty()) {
            term::line("    " + dim(discover::how_known(from, reader_.known(model, fit.build ? *fit.build : builds.front()), false)));
        }
        if (table.two) {
            term::line();
            for (const std::string& line : alone_lines()) term::line("  " + dim(line));
        }
    }
    if (!every) {
        part("How it scores");
        for (const std::string& line : score_lines(model)) term::line("  " + line);
        if (const std::string made = made_line(model); !made.empty()) {
            part("Made from it");
            term::line("  " + made);
        }
        if (day_) {
            if (const auto alike = discover::alike({model, fit}, day_hits(), *day_); !alike.empty()) {
                part("If you like this");
                for (const auto& [hit, differs] : alike) term::line("  " + fill(cut(title(hit.model.id), 28), 30) + dim(plain(differs)));
            }
        }
        term::line();
        term::line("  " + dim("https://huggingface.co/" + plain(model.id)));
    }
    if (!fit.build) return;
    // One way to get what is marked, and one to get another: the choice stays open also when a build is here.
    const std::string get = (prints_ ? "mason discover get " : "/discover get ") + which;
    std::vector<std::string> ways;
    if (fit.here.empty()) ways.push_back(accent(get) + dim(fit.wholly() ? " gets the best fit" : " gets the closest fit"));
    else if (const LocalModel* file = file_of(*fit.build); file && fit.here != "In use" && !prints_) ways.push_back(accent("/models start " + std::to_string(file - files_.data() + 1)) + dim(" loads it"));
    size_t row = 0;
    while (row < table.rows.size() && table.rows[row].build.file != fit.build->file) row++;
    // The next sharper one that isn't here, else the nearest smaller one.
    const HubBuild* other = nullptr;
    for (size_t i = row == table.rows.size() ? 0 : row + 1; i < table.rows.size() && !other; i++) {
        if (!file_of(table.rows[i].build)) other = &table.rows[i].build;
    }
    for (size_t i = row == table.rows.size() ? 0 : row; i > 0 && !other; i--) {
        if (!file_of(table.rows[i - 1].build)) other = &table.rows[i - 1].build;
    }
    if (other) ways.push_back(accent(get + " " + to_lower(plain(discover::build_name(*other)))) + dim(" gets another"));
    if (ways.empty()) return;
    term::line();
    if (const std::string one = join(ways, "   "); columns(one) <= term::width() - 4) {
        term::line("  " + one);
    } else {
        for (const std::string& way : ways) term::line("  " + way);
    }
}

void DiscoverTerminal::builds_of(const std::string& which, const std::string& connected) {
    prints_ = false;
    read_pc();
    const std::string used = host_.in_use();
    const LocalModel* file = nullptr;
    if (!which.empty()) {
        const size_t n = number(which) ? static_cast<size_t>(std::atoi(which.c_str())) : 0;
        if (n < 1 || n > files_.size()) throw Error("Use /models builds, or /models builds NUMBER from /models library.");
        file = &files_[n - 1];
    } else {
        for (const LocalModel& one : files_) {
            if (!used.empty() && one.path == used) file = &one;
        }
    }
    if (!file) {
        term::line("  " + (connected.empty() ? "No model is loaded." : plain(connected) + " is a connected server, so Mason doesn’t know its builds.") + dim(" /models builds NUMBER shows those of a file."));
        return;
    }
    const std::string name = plain(model_card::display_name(*file));
    if (file->transformers) {
        term::line("  " + name + dim(" has no other builds. It is a Transformers folder."));
        return;
    }
    if (!day_) day_ = reader_.saved();
    const std::string repository = file->repository();
    const auto look = [&]() -> std::optional<Model> {
        const auto ours = [&](const Model& model) { return !model.unread && (repository.empty() ? discover::is_file(model, *file) : model.build && same_id(model.build->id, repository)); };
        for (const auto& [id, model] : opened_) {
            if (ours(model)) return model;
        }
        for (const Model& model : day_ ? day_->models : std::vector<Model>{}) {
            if (ours(model)) return model;
        }
        return std::nullopt;
    };
    std::optional<Model> family = look();
    std::string problem;
    bool gone = false;
    if (!family && !repository.empty()) {
        try {
            std::optional<Model> read;
            host_.busy("Reading the builds on Hugging Face", [&](const CancelToken& cancel, const Host::Say&) { read = reader_.model(repository, cancel); });
            if (read) {
                opened_[to_lower(repository)] = *read;
                if (read->unread) problem = kNoAnswer;
            } else {
                gone = true;
                problem = plain(repository) + " isn’t on Hugging Face any more.";
            }
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception& error) {
            problem = trouble(error);
        }
        family = look();
    }
    std::vector<const LocalModel*> here;
    for (const LocalModel& one : files_) {
        if (one.transformers || !one.startable()) continue;
        if (&one == file || to_lower(model_card::display_name(one)) == to_lower(model_card::display_name(*file)) || (family && discover::is_file(*family, one))) here.push_back(&one);
    }
    Model base;
    base.id = model_card::display_name(*file);
    const Model model = discover::with_files(family ? *family : base, here);
    if (family) learn({*family}, 1, true);
    const std::vector<HubBuild> builds = discover::runnable(model.build);
    const HubBuild* mine = nullptr;
    int count = 0;
    for (const HubBuild& build : builds) {
        const LocalModel* own = file_of(build);
        count += own ? 1 : 0;
        if (own == file) mine = &build;
    }
    const Table table = build_table(model, mine ? mine->file : "", true, term::width() - 4);
    term::line();
    term::line("  " + bold(name) + dim("   " + model_card::builds_here(count, family ? std::optional(static_cast<int>(builds.size())) : std::nullopt)));
    term::line();
    for (const std::string& line : table.print()) term::line("  " + line);
    if (family && family->build && !builds.empty()) term::line("    " + dim(discover::how_known(maker_name(family->build_maker()), reader_.known(*family, mine ? *mine : builds.front()), false)));
    // How many of today's models fit belongs to Discover.
    if (const std::string apps = table.two && pc_open_ ? least_used::apps_line(pc_.room, pc_open_->room) : ""; !apps.empty()) term::line("  " + dim(apps));
    if (!problem.empty()) {
        term::line();
        term::line("  " + warn("Mason couldn’t read the other builds. ") + dim(problem));
        if (!gone) term::line("  " + accent("/models builds" + (which.empty() ? "" : " " + which)) + dim(" tries again"));
    }
    std::vector<std::string> ways;
    for (const LocalModel* other : here) {
        if (other->path == used) continue;
        HubBuild own;
        own.file = fs::path(other->path).filename().string();
        ways.push_back(accent("/models start " + std::to_string(other - files_.data() + 1)) + dim((used.empty() ? " loads " : " switches to ") + plain(discover::build_name(own))));
        break;
    }
    if (family && family->build && !family->build->id.empty()) {
        const discover::BuildRow* next = nullptr;
        bool best = false;
        for (const discover::BuildRow& row : table.rows) {
            if (!best && (row.tag == "Best fit" || row.tag == "Best fit now") && !file_of(row.build)) next = &row, best = true;
        }
        for (const discover::BuildRow& row : table.rows) {
            if (!next && !file_of(row.build)) next = &row;
        }
        if (next) ways.push_back(accent("/discover get " + plain(family->build->id) + " " + to_lower(plain(discover::build_name(next->build)))) + dim(best ? " gets the best fit" : " gets another"));
    }
    if (ways.empty()) return;
    term::line();
    for (const std::string& way : ways) term::line("  " + way);
}

// ---- getting one ---------------------------------------------------------------------------------------------------

DiscoverTerminal::Got DiscoverTerminal::get_build(const Model& model, const HubBuild* chosen) {
    const std::string name = title(model.id);
    const Fit fit = fit_here(model, chosen);
    const LocalModel* file = chosen ? file_of(*chosen) : fit.build ? file_of(*fit.build) : nullptr;
    if (!file && !chosen) {
        if (const auto files = files_here(model); !files.empty()) file = files.front();
    }
    if (file) {
        HubBuild own;
        own.file = fs::path(file->path).filename().string();
        return {name + " " + plain(discover::build_name(own)) + " is on this computer. " + (prints_ ? "Mason loads it with " : "") + "/models start " + std::to_string(file - files_.data() + 1) + (prints_ ? "." : " loads it."), true};
    }
    if (model.unread) return {"Mason couldn’t read the builds of " + name + ". " + kNoAnswer};
    if (!model.build || !fit.build) return {"Nobody has made a build of " + name + " that Mason can run yet."};
    if (fit.place == discover::Place::NeedsAccess) return {name + " needs access. Accept its terms at https://huggingface.co/" + plain(model.build->id) + ", then download it there."};
    const models_view::Found found = discover::found_of(model, *fit.build);
    Got got{"Getting " + name + ", " + models_view::gb_text(found.bytes) + ".", true};
    got.download = downloads::prepare(found.repository, found.build, found.companion);
    got.job = got.download->key();
    return got;
}

bool DiscoverTerminal::get(const std::string& which, const std::string& build) {
    read_pc();
    auto model = listed(which);
    if (!model) return false;
    model = with_here(*model);
    std::optional<HubBuild> chosen;
    if (!build.empty()) {
        const std::vector<HubBuild> builds = discover::runnable(model->build);
        const auto same = [&](const std::string& name) { return to_lower(name) == to_lower(build); };
        for (const HubBuild& one : builds) {
            if (!chosen && same(discover::build_name(one))) chosen = one;
        }
        for (const discover::BuildRow& row : build_table(*model, "", false, 200).rows) {
            if (!chosen && !row.tag.empty() && same(row.tag)) chosen = row.build;
        }
        for (const HubBuild& one : builds) {
            if (!chosen && contains_ci(one.file, build)) chosen = one;
        }
        if (!chosen) {
            std::vector<std::string> names;
            for (const HubBuild& one : builds) {
                const std::string name = plain(discover::build_name(one));
                if (names.size() < 12 && std::find(names.begin(), names.end(), name) == names.end()) names.push_back(name);
            }
            term::line("  " + warn(title(model->id) + " has no build called " + plain(build) + ". ") + dim(names.empty() ? "" : "It has " + join(names, ", ")));
            return false;
        }
    }
    const Got got = get_build(*model, chosen ? &*chosen : nullptr);
    if (!got.download) {
        term::line("  " + (got.good ? got.text : warn(got.text)));
        return got.good;
    }
    if (prints_) {
        term::line("  " + bold(got.text));
        return host_.download(*got.download);
    }
    if (const auto going = downloads::find(got.job, host_.home); going && going->running()) {
        term::line("  " + title(model->id) + " is downloading already. " + dim("/models pause pauses it."));
        return true;
    }
    queue(*got.download, title(model->id));
    term::line("  " + bold(got.text) + dim(" Keep working, Mason says when it’s ready."));
    term::line(dim("  /models pause pauses it, and /models resume continues it."));
    return true;
}

void DiscoverTerminal::queue(const UnfinishedDownload& download, const std::string& name) {
    std::lock_guard<std::mutex> guard(lock_);
    std::erase_if(jobs_, [&](const Job& job) { return job.what.key() == download.key() && job.state != "waiting" && job.state != "running"; });
    if (std::any_of(jobs_.begin(), jobs_.end(), [&](const Job& job) { return job.what.key() == download.key(); })) return;
    Job job;
    job.what = download;
    job.name = name;
    job.done = download.done();
    job.total = download.total();
    jobs_.push_back(std::move(job));
    if (!std::exchange(working_, true)) work_.start([this](const CancelToken& stop) { run_queue(stop); });
    more_.notify_all();
}

void DiscoverTerminal::run_queue(const CancelToken& stop) {
    std::unique_lock<std::mutex> guard(lock_);
    while (!stopping_) {
        const auto next = std::find_if(jobs_.begin(), jobs_.end(), [](const Job& job) { return job.state == "waiting"; });
        if (next == jobs_.end()) {
            more_.wait(guard);
            continue;
        }
        next->state = "running";
        const UnfinishedDownload what = next->what;
        const auto update = [&](const std::function<void(Job&)>& change) {
            for (Job& job : jobs_) {
                if (job.what.key() == what.key()) change(job);
            }
        };
        guard.unlock();
        std::string state = "ready", problem;
        try {
            auto last = std::chrono::steady_clock::now();
            int64_t before = -1;
            downloads::run(what, [&](int64_t done, int64_t total) {
                const auto now = std::chrono::steady_clock::now();
                const double seconds = std::chrono::duration<double>(now - last).count();
                if (before >= 0 && seconds < 0.5 && done < total) return;
                std::lock_guard<std::mutex> held(lock_);
                update([&](Job& job) {
                    if (before >= 0 && seconds > 0 && done > before) job.speed = job.speed > 0 ? job.speed * 0.7 + (done - before) / seconds * 0.3 : (done - before) / seconds;
                    job.done = done;
                    job.total = total;
                });
                before = done;
                last = now;
            }, stop, host_.home, downloads::Source(), [&](const std::string& note) {
                // A wait starts the measure of the speed again.
                before = -1;
                std::lock_guard<std::mutex> held(lock_);
                update([&](Job& job) {
                    job.note = note;
                    job.speed = 0;
                });
            });
        } catch (const DownloadPaused& paused) {
            // It keeps its reason when nobody paused it.
            const auto left = downloads::find(what.key(), host_.home);
            state = left && !left->problem.empty() ? "stopped" : "paused";
            problem = left ? left->problem : "";
        } catch (const Cancelled&) {
            state = "cancelled";
        } catch (const std::exception& error) {
            state = "stopped";
            problem = error.what();
        }
        guard.lock();
        update([&](Job& job) {
            job.state = state;
            job.problem = problem;
            job.note.clear();
        });
    }
}

std::optional<DiscoverTerminal::Job> DiscoverTerminal::job(const std::string& key) {
    std::lock_guard<std::mutex> guard(lock_);
    for (const Job& job : jobs_) {
        if (job.what.key() == key) return job;
    }
    return std::nullopt;
}

std::string DiscoverTerminal::job_bar(const Job& job, int width) {
    const double part = job.total > 0 ? static_cast<double>(job.done) / static_cast<double>(job.total) : 0;
    char percent[16];
    std::snprintf(percent, sizeof percent, "%.0f%%, ", std::floor(part * 100));
    if (!job.note.empty()) return bar(width, {{part, term::accent}}) + "  " + dim(percent + job.note);
    std::string said = percent + models_view::gb_number(static_cast<double>(job.done)) + " of " + models_view::gb_text(static_cast<double>(job.total));
    if (job.state == "waiting") said += ", waiting for the one before it";
    if (job.speed > 0 && job.done < job.total) {
        const double left = static_cast<double>(job.total - job.done) / job.speed;
        char speed[64];
        std::snprintf(speed, sizeof speed, " · %.0f MB/s · ", job.speed / 1e6);
        said += speed + (left < 90 ? std::string("1 min left") : std::to_string(std::lround(left / 60)) + " min left");
    }
    return bar(width, {{part, term::accent}}) + "  " + dim(said);
}

void DiscoverTerminal::announce() {
    std::vector<Job> news;
    {
        std::lock_guard<std::mutex> guard(lock_);
        for (Job& job : jobs_) {
            if (job.said || job.state == "waiting" || job.state == "running") continue;
            job.said = true;
            news.push_back(job);
        }
    }
    for (const Job& job : news) {
        if (job.state == "ready") {
            host_.files(true);
            const std::string file = job.what.files.empty() ? "" : fs::path(job.what.files.front().file).stem().string();
            term::line("  " + paint(term::green, "✓ " + job.name + " is ready.") + dim(" /models start " + file));
        } else if (job.state == "stopped") {
            term::line("  " + warn("The download of " + job.name + " stopped. ") + dim(plain(job.problem) + " /models resume tries again."));
        }
    }
}

// ---- mason discover, full screen -----------------------------------------------------------------------------------

/// The day's lists or a search on the left, the model under the cursor on the right. Enter opens a model with all its
/// builds, g downloads. One loop draws and reads keys; what is read from Hugging Face arrives as work for that loop.
class DiscoverTerminal::Browser {
public:
    explicit Browser(DiscoverTerminal& all) : all_(all) {}
    void run();

private:
    /// What a line without a model is: a heading (or a gap), words, words about something that went wrong, or what is waited for.
    enum class Kind { Heading, Said, Warns, Waits };
    /// One line of the left side; `all` opens the whole day.
    struct Line {
        std::string text;
        std::optional<Hit> hit = std::nullopt;
        std::string size = "", word = "";
        bool all = false;
        Kind kind = Kind::Heading;
        bool stops() const { return hit || all; }
    };
    struct Spot {
        Sight sight = Sight::Home;
        std::string id = "", chosen = "";
    };
    static constexpr std::pair<discover::Order, const char*> kOrders[] = {
        {discover::Order::BestMatch, "best match"}, {discover::Order::Trending, "trending"}, {discover::Order::Newest, "newest"}, {discover::Order::MostDownloaded, "most downloaded"}, {discover::Order::Smallest, "smallest"}};

    DiscoverTerminal& all_;
    StoppableThreads threads_;
    std::mutex inbox_lock_;
    std::vector<std::function<void()>> inbox_;
    Sight sight_ = Sight::Home;
    std::vector<Spot> back_;
    std::string open_, chosen_, typed_, note_, problem_, last_, job_, job_name_;
    bool typing_ = false, quit_ = false, leaving_ = false, reading_ = false;
    int build_ = -1, right_ = 0, order_ = 0;
    discover::Ask ask_;
    std::optional<std::vector<Model>> found_;
    CancelToken asking_;
    std::chrono::steady_clock::time_point asked_;
    /// Hugging Face is asked after a pause in the typing, or at once with Enter.
    static constexpr std::chrono::milliseconds kPause{700};
    std::optional<std::chrono::steady_clock::time_point> ask_at_;
    /// Models Hugging Face doesn't have, those it didn't answer for, and the ones being read. By id in lower case.
    std::set<std::string> missing_, unread_, opening_;
    std::vector<Line> rows_;
    std::vector<Model> alike_;
    std::vector<HubBuild> builds_;

    void later(std::function<void()> action) {
        std::lock_guard<std::mutex> guard(inbox_lock_);
        inbox_.push_back(std::move(action));
    }
    static std::string tries_again() { return accent("r") + dim(" tries again"); }
    std::optional<Model> model_of(const std::string& id) const;
    void learn(std::vector<Model> models, size_t most, bool every = false, std::optional<std::chrono::milliseconds> longest = std::nullopt);
    void learn_day();
    void read_day();
    void watch_memory();
    void stop_asking() {
        if (asking_) asking_->store(true);
        asking_ = nullptr;
        ask_at_.reset();
        problem_.clear();
    }
    void ask_hub();
    void read_model(const std::string& id);
    void go(Sight to, const std::string& id = "");
    void home() {
        sight_ = Sight::Home;
        back_.clear();
    }
    void back();
    void typed();
    void get(const Model& model, const HubBuild* build);
    std::vector<Line> rows();
    std::string key_of(size_t at) const { return std::to_string(at) + "|" + (rows_[at].all ? "all" : rows_[at].hit->model.id); }
    int at() const;
    std::optional<Model> current() const;
    std::vector<std::string> fits(const Model& model, const Fit& fit, int width, bool alone);
    std::vector<std::string> about(const Model& model, const Hit* hit, int width);
    std::vector<std::string> more(const Model& model, int width);
    std::vector<std::string> left(int width, int height);
    void draw(int width, int height);
    void press(int key);
    void press_typing(int key);
    void follow();
};

void DiscoverTerminal::browse() {
    read_pc();
    Browser(*this).run();
}

/// What was read whole counts before what something was missing of.
std::optional<discover::Model> DiscoverTerminal::Browser::model_of(const std::string& id) const {
    const std::string key = to_lower(id);
    const auto opened = all_.opened_.find(key);
    const Model* listed = nullptr;
    for (const std::vector<Model>* models : {all_.day_ ? &std::as_const(all_.day_->models) : nullptr, found_ ? &std::as_const(*found_) : nullptr, all_.arriving_ ? &std::as_const(all_.arriving_->first) : nullptr}) {
        if (!models) continue;
        for (const Model& model : *models) {
            if (!listed && to_lower(model.id) == key) listed = &model;
        }
    }
    if (opened != all_.opened_.end() && (!opened->second.missed || !listed || listed->missed)) return opened->second;
    return listed ? std::optional(*listed) : std::nullopt;
}

void DiscoverTerminal::Browser::learn(std::vector<Model> models, size_t most, bool every, std::optional<std::chrono::milliseconds> longest) {
    auto files = every ? all_.files_to_measure(models) : std::vector<FileToMeasure>{};
    threads_.start([this, models = std::move(models), files = std::move(files), most, longest, builds = all_.builds_to_read(every)](const CancelToken& stop) {
        try {
            all_.reader_.learn(models, most, [this] { later([this] { all_.fits_.clear(); }); }, stop, builds, longest);
            all_.measure(files, stop);
            if (!files.empty()) later([this] { all_.fits_.clear(); });
        } catch (const std::exception&) {
        }
    });
}

void DiscoverTerminal::Browser::learn_day() {
    if (all_.day_) learn(all_.by_trend(), discover::kDayModels, false, std::chrono::minutes(1));
}

void DiscoverTerminal::Browser::read_day() {
    if (reading_) return;
    if (!all_.day_) all_.day_ = all_.reader_.saved();
    all_.problem_.clear();
    const bool old = all_.day_is_old();
    if (!old && !all_.day_missed()) return learn_day();
    // An earlier list stays until the new one is whole; without one, models show as they arrive.
    reading_ = true;
    if (!all_.day_) all_.arriving_.emplace();
    threads_.start([this, old, before = all_.day_](const CancelToken& stop) {
        const auto arrived = [this](const std::vector<Model>& models, size_t total) {
            later([this, models, total] {
                if (!all_.arriving_ || models.size() < all_.arriving_->first.size()) return;
                all_.arriving_ = {models, total};
                all_.fits_.clear();
            });
        };
        try {
            later([this, day = old ? all_.reader_.day(stop, before ? discover::Reader::Arrived() : arrived) : all_.reader_.mend(*before, stop)] {
                all_.day_ = day;
                all_.arriving_.reset();
                reading_ = false;
                all_.fits_.clear();
                learn_day();
            });
        } catch (const Cancelled&) {
        } catch (const std::exception& error) {
            later([this, words = trouble(error)] {
                all_.problem_ = words;
                all_.arriving_.reset();
                reading_ = false;
                all_.fits_.clear();
                learn_day();
            });
        }
    });
}

/// What other programs hold changes while this is open.
void DiscoverTerminal::Browser::watch_memory() {
    threads_.start([this](const CancelToken& stop) {
        while (!*stop) {
            for (int i = 0; i < 40 && !*stop; i++) std::this_thread::sleep_for(std::chrono::milliseconds(100));
            if (*stop) return;
            try {
                later([this, now = read_memory()] {
                    if (now.usable() && !still(all_.pc_.room.memory, now)) all_.set_rooms(now);
                });
            } catch (const std::exception&) {
                // The reading in view stays.
            }
        }
    });
}

void DiscoverTerminal::Browser::ask_hub() {
    stop_asking();
    const CancelToken mine = make_cancel();
    asking_ = mine;
    asked_ = std::chrono::steady_clock::now();
    threads_.start([this, mine, wanted = ask_, day = all_.day_](const CancelToken&) {
        try {
            later([this, mine, answer = all_.reader_.search(wanted, day ? &*day : nullptr, mine)] {
                if (asking_ != mine) return;
                asking_ = nullptr;
                found_ = answer;
                all_.fits_.clear();
                learn(all_.search_hits(ask_, kOrders[order_].first, &*found_).all(), 6);
            });
        } catch (const Cancelled&) {
        } catch (const std::exception& error) {
            later([this, mine, words = trouble(error)] {
                if (asking_ != mine) return;
                asking_ = nullptr;
                problem_ = words;
            });
        }
    });
}

void DiscoverTerminal::Browser::read_model(const std::string& id) {
    if (const auto known = model_of(id); known && !known->missed) return learn({*known}, 1, true);
    const std::string key = to_lower(id);
    if (!opening_.insert(key).second) return;
    missing_.erase(key);
    unread_.erase(key);
    threads_.start([this, id, key](const CancelToken& stop) {
        std::optional<Model> model;
        bool answered = true;
        try {
            model = all_.reader_.model(id, stop);
        } catch (const Cancelled&) {
            return;
        } catch (const std::exception&) {
            answered = false;
        }
        later([this, key, model, answered] {
            opening_.erase(key);
            if (!model) {
                (answered ? missing_ : unread_).insert(key);
                return;
            }
            // What was read better before stays.
            if (const auto before = model_of(key); model->unread && before && !before->unread) return;
            all_.opened_[key] = *model;
            // A repository of builds that was asked for may be what couldn't be read, not the model's own.
            if (const auto own = model_of(model->id); !(model->unread && own && !own->unread)) all_.opened_[to_lower(model->id)] = *model;
            if (all_.day_ && to_lower(model->id) == key) all_.day_ = all_.reader_.with(*all_.day_, {*model});
            all_.fits_.clear();
            learn({*model}, 1, true);
        });
    });
}

void DiscoverTerminal::Browser::go(Sight to, const std::string& id) {
    back_.push_back({sight_, open_, chosen_});
    sight_ = to;
    open_ = id;
    build_ = -1;
    right_ = 0;
    if (to == Sight::Model) read_model(id);
}

void DiscoverTerminal::Browser::back() {
    right_ = 0;
    build_ = -1;
    if (!back_.empty()) {
        const Spot was = back_.back();
        back_.pop_back();
        sight_ = was.sight;
        open_ = was.id;
        chosen_ = was.chosen;
        if (sight_ == Sight::Home) {
            typed_.clear();
            ask_ = {};
            found_.reset();
            stop_asking();
        }
        return;
    }
    if (!job_.empty() && !leaving_) {
        leaving_ = true;
        note_ = job_name_ + " is still downloading. Leave now and it stops here, and continues next time. Esc again leaves.";
        return;
    }
    quit_ = true;
}

void DiscoverTerminal::Browser::typed() {
    // New words end the search before them at once: an answer to other words is never shown.
    ask_ = discover::parse(typed_);
    found_.reset();
    chosen_.clear();
    right_ = 0;
    stop_asking();
    // One letter is a search only when nothing on today's list has it.
    if (!ask_.empty() && (trim(typed_).size() > 1 || all_.search_hits(ask_, discover::Order::BestMatch, nullptr).today.empty())) ask_at_ = std::chrono::steady_clock::now() + kPause;
    if (ask_.empty()) {
        if (sight_ == Sight::Search) home();
        return;
    }
    if (sight_ != Sight::Search) {
        back_ = {Spot{}};
        sight_ = Sight::Search;
        order_ = 0;
    }
}

void DiscoverTerminal::Browser::get(const Model& model, const HubBuild* build) {
    const Got got = all_.get_build(model, build);
    note_ = got.text;
    if (!got.download) return;
    if (const auto going = downloads::find(got.job, all_.host_.home); going && going->running() && !all_.job(got.job)) {
        note_ = title(model.id) + " is downloading in another window.";
        return;
    }
    all_.queue(*got.download, title(model.id));
    job_ = got.job;
    job_name_ = title(model.id);
    note_.clear();
}

// ---- what is on the left ----

std::vector<DiscoverTerminal::Browser::Line> DiscoverTerminal::Browser::rows() {
    std::vector<Line> list;
    const auto group = [&](const std::string& heads) {
        if (!list.empty()) list.push_back({""});
        list.push_back({heads});
    };
    const auto say = [&](const std::string& text, Kind kind = Kind::Said) {
        Line line{text};
        line.kind = kind;
        list.push_back(std::move(line));
    };
    const auto names_of = [](const std::vector<const std::vector<Hit>*>& parts) {
        std::vector<std::string> ids;
        for (const auto* part : parts) {
            for (const Hit& hit : *part) ids.push_back(hit.model.id);
        }
        return discover::titles(ids);
    };
    const auto add = [&](const std::map<std::string, std::string>& names, const std::vector<Hit>& hits) {
        for (const Hit& hit : hits) list.push_back({plain(names.at(hit.model.id)), hit, size_word(hit.fit), fit_word(hit.fit)});
    };
    if (sight_ == Sight::Home) {
        if (!all_.day_) {
            if (!all_.arriving_ || all_.arriving_->first.empty()) return list;
            std::vector<Hit> here;
            for (const Model& model : all_.arriving_->first) here.push_back({model, all_.fit_here(model)});
            list.push_back({arriving_line(here.size(), all_.arriving_->second)});
            add(names_of({&here}), here);
            return list;
        }
        const std::vector<Hit> all = all_.day_hits();
        const auto names = names_of({&all});
        for (const auto& [heads, hits] : all_.sections(all)) {
            group(heads);
            for (const Row& row : hits) list.push_back({plain(names.at(row.hit.model.id)), row.hit, row.size, row.word});
            if (starts_with(heads, "Trending") && all.size() > hits.size()) {
                Line whole{"All " + std::to_string(all.size()) + " trending"};
                whole.all = true;
                list.push_back(whole);
            }
        }
        if (!all_.count_line().empty()) {
            list.push_back({""});
            for (const std::string& line : all_.alone_lines()) say(line);
        }
        return list;
    }
    const Found now = all_.search_hits(ask_, kOrders[order_].first, found_ ? &*found_ : nullptr);
    const auto names = names_of({&now.today, &now.more, &now.close});
    const std::string more = "More on Hugging Face";
    const bool waits = asking_ || ask_at_;
    if (!now.today.empty()) {
        group(ask_.empty() ? "All " + std::to_string(now.today.size()) + " trending" : "On today’s list");
        add(names, now.today);
    }
    // Hugging Face's answer comes under it: nothing above moves.
    if (waits) {
        group(more);
        say("Searching…", Kind::Waits);
    } else if (!problem_.empty()) {
        group(more);
        say(problem_, Kind::Warns);
        say(now.today.empty() ? "Mason couldn’t look any further than today’s list." : "There may be more than today’s list has.");
        say("Press r to try again.");
    } else if (!now.more.empty()) {
        group(more);
        add(names, now.more);
    } else if (now.today.empty() && now.close.empty() && found_) {
        const std::string called = !ask_.name.empty() ? ask_.name : ask_.repository;
        list.push_back({called.empty() ? "No model has all of that." : "No model is called “" + plain(called) + "”."});
        say(called.empty() ? "Mason looked at today’s list and what is trending on Hugging Face." : "Mason searched today’s list and all of Hugging Face.");
    }
    if (!now.close.empty() && !waits) {
        group("Close to what you asked");
        add(names, now.close);
    }
    return list;
}

/// The row under the cursor. A model can be in two sections, so it is known by where it is as well.
int DiscoverTerminal::Browser::at() const {
    int first = -1;
    for (size_t i = 0; i < rows_.size() && first < 0; i++) {
        if (rows_[i].stops()) first = static_cast<int>(i);
    }
    if (first < 0 || chosen_.empty()) return first;
    const size_t bar = chosen_.find('|'), was = static_cast<size_t>(std::atoi(chosen_.c_str()));
    if (was < rows_.size() && rows_[was].stops() && key_of(was) == chosen_) return static_cast<int>(was);
    for (size_t i = 0; i < rows_.size(); i++) {
        if (rows_[i].hit && rows_[i].hit->model.id == chosen_.substr(bar + 1)) return static_cast<int>(i);
    }
    return first;
}

std::optional<discover::Model> DiscoverTerminal::Browser::current() const {
    const int row = sight_ == Sight::Model ? -1 : at();
    const std::optional<Model> model = sight_ == Sight::Model ? model_of(open_) : row >= 0 && rows_[static_cast<size_t>(row)].hit ? std::optional<Model>(rows_[static_cast<size_t>(row)].hit->model) : std::nullopt;
    return model ? std::optional<Model>(all_.with_here(*model)) : std::nullopt;
}

// ---- drawing ----

/// How it fits. Builds that couldn't be read are read again with r; meanwhile that is what is said.
std::vector<std::string> DiscoverTerminal::Browser::fits(const Model& model, const Fit& fit, int width, bool alone) {
    if (model.unread && (reading_ || opening_.count(to_lower(sight_ == Sight::Model ? open_ : model.id)))) return {spinner() + " Reading the builds on Hugging Face."};
    std::vector<std::string> lines = all_.fit_lines(model, fit, width, alone, tries_again());
    for (std::string& line : others_unread(model, fit, width, tries_again())) lines.push_back(std::move(line));
    return lines;
}

std::vector<std::string> DiscoverTerminal::Browser::about(const Model& model, const Hit* hit, int width) {
    const discover::Ask* asked = sight_ == Sight::Search ? &ask_ : nullptr;
    const Fit fit = all_.fit_here(model, nullptr, asked);
    std::vector<std::string> lines{bold(cut(title(model.id), width)), dim(cut(all_.about_line(model), width)), ""};
    const auto add = [&](const std::vector<std::string>& more) { lines.insert(lines.end(), more.begin(), more.end()); };
    if (!model.words.empty()) {
        std::vector<std::string> said = term::wrap(plain(model.words), width);
        if (said.size() > 4) {
            said.resize(4);
            said.back() = cut(said.back() + " …", width);
        }
        add(said);
        lines.push_back("");
    }
    if (const auto can = abilities(model); !can.empty()) {
        if (const std::string one = join(can, "  "); columns(one) <= width) lines.push_back(one);
        else add(can);
        lines.push_back("");
    }
    const Table table = all_.build_table(model, fit.build ? fit.build->file : "", false, width, asked);
    add(fits(model, fit, width, !table.two));
    if (!fit.here.empty() && !model.unread) lines.push_back(paint(term::green, fit.here));
    if (table.rows.size() > 1) {
        lines.push_back("");
        if (!table.two) lines.push_back(heading("Builds"));
        add(table.print());
    }
    lines.push_back("");
    const discover::Day* day = all_.day_ ? &*all_.day_ : nullptr;
    if (const discover::Score* score = discover::score(model, day ? day->coding_key : "")) {
        for (const std::string& line : term::wrap(plain(discover::score_name(*score, day)) + " " + discover::score_text(score->value) + ", " + (score->verified ? "checked by Hugging Face" : "reported by " + all_.maker_name(model.maker())), width)) lines.push_back(dim(line));
    } else {
        lines.push_back(dim("No coding score reported yet."));
    }
    if (sight_ != Sight::Search || !hit || hit->miss.empty()) return lines;
    lines.push_back("");
    lines.push_back(heading("Why it’s only close"));
    add(term::wrap(plain(hit->miss) + ".", width));
    return lines;
}

std::vector<std::string> DiscoverTerminal::Browser::more(const Model& model, int width) {
    std::vector<std::string> lines{heading("From " + cut(all_.maker_name(model.maker()), width - 5))};
    const auto add = [&](const std::vector<std::string>& more) { lines.insert(lines.end(), more.begin(), more.end()); };
    add(term::wrap(model.words.empty() ? "Its page has no description." : plain(model.words), width));
    lines.push_back("");
    lines.push_back(heading("How it scores"));
    for (const std::string& line : all_.score_lines(model)) {
        if (columns(line) <= width) lines.push_back(line);
        else for (const std::string& part : term::wrap(term::bare(line), width)) lines.push_back(dim(part));
    }
    if (const std::string made = made_line(model); !made.empty()) {
        lines.push_back("");
        lines.push_back(heading("Made from it"));
        add(term::wrap(made, width));
    }
    alike_.clear();
    if (!all_.day_) return lines;
    const auto like = discover::alike({model, all_.fit_here(model)}, all_.day_hits(), *all_.day_);
    if (like.empty()) return lines;
    lines.push_back("");
    lines.push_back(heading("If you like this"));
    for (const auto& [hit, differs] : like) {
        alike_.push_back(hit.model);
        lines.push_back(accent(std::to_string(alike_.size())) + "  " + cut(title(hit.model.id), width - 3));
        lines.push_back("   " + dim(cut(plain(differs), width - 3)));
    }
    return lines;
}

std::vector<std::string> DiscoverTerminal::Browser::left(int width, int height) {
    std::vector<std::string> lines;
    const auto dimmed = [&](const std::string& text) {
        for (const std::string& line : term::wrap(text, width)) lines.push_back(dim(line));
    };
    if (sight_ == Sight::Model) {
        const auto model = current();
        if (!model) {
            const std::string name = plain(open_), key = to_lower(open_);
            if (unread_.count(key)) return {warn(kNoAnswer), tries_again()};
            if (!missing_.count(key)) return {spinner() + " Reading " + cut(name, width - 12)};
            lines.push_back("Mason couldn’t find that model.");
            dimmed(name + " isn’t on Hugging Face.");
            return lines;
        }
        builds_ = discover::runnable(model->build);
        const std::optional<HubBuild> best = all_.fit_here(*model).build;
        const int many = static_cast<int>(builds_.size());
        if (build_ < 0 || build_ >= many) {
            build_ = 0;
            for (int i = 0; i < many && best; i++) {
                if (builds_[static_cast<size_t>(i)].file == best->file) build_ = i;
            }
        }
        const HubBuild* chosen = many > 0 ? &builds_[static_cast<size_t>(build_)] : nullptr;
        lines.push_back(bold(cut(title(model->id), width)));
        dimmed(all_.about_line(*model, true));
        if (const auto can = abilities(*model); !can.empty()) lines.push_back(join(can, "  "));
        lines.push_back("");
        const Table table = all_.build_table(*model, chosen ? chosen->file : "", true, width);
        for (const std::string& line : fits(*model, all_.fit_here(*model, chosen), width, !table.two)) lines.push_back(line);
        if (!chosen) return lines;
        lines.push_back("");
        lines.push_back(heading(many == 1 ? "Its build" : "All " + std::to_string(many) + " builds") + (model->build_maker().empty() ? "" : dim(" from " + cut(all_.maker_name(model->build_maker()), 20))));
        if (!table.heads.empty()) lines.push_back(table.heads);
        const int count = static_cast<int>(table.lines.size()), room = std::max(3, height - static_cast<int>(lines.size())), from = std::clamp(build_ - room / 2, 0, std::max(0, count - room));
        for (int i = from; i < std::min(count, from + room); i++) {
            const std::string& line = table.lines[static_cast<size_t>(i)];
            lines.push_back(i == build_ ? paint(term::selected, fill(term::bare(line), width)) : line);
        }
        return lines;
    }
    const int cursor = at(), name = std::max(16, width - 26);
    int focus = 0, first = -1;
    for (int i = 0; i < static_cast<int>(rows_.size()); i++) {
        const Line& row = rows_[static_cast<size_t>(i)];
        if (i == cursor) focus = static_cast<int>(lines.size());
        if (!row.stops()) {
            if (row.kind == Kind::Said || row.kind == Kind::Warns) {
                for (const std::string& line : term::wrap(row.text, width - 2)) lines.push_back("  " + (row.kind == Kind::Warns ? warn(line) : dim(line)));
            } else {
                lines.push_back(row.text.empty() ? "" : row.kind == Kind::Waits ? "  " + spinner() + " " + dim(row.text) : "  " + heading(row.text));
            }
            continue;
        }
        if (first < 0) first = i;
        const std::string mark = i == cursor ? "› " : "  ";
        const std::string line = row.all ? mark + dim(row.text) : mark + fill(cut(row.text, name), name) + " " + dim(term::right_align(row.size, 8)) + "  " + row.word;
        lines.push_back(i == cursor ? paint(term::selected, fill(term::bare(line), width)) : line);
    }
    const int start = cursor == first ? 0 : std::clamp(focus - height * 2 / 3, 0, std::max(0, static_cast<int>(lines.size()) - height));
    lines.erase(lines.begin(), lines.begin() + start);
    return lines;
}

void DiscoverTerminal::Browser::draw(int width, int height) {
    std::vector<std::string> page;
    const int inner = width - 4;
    const auto edge = [&](const std::string& text) { page.push_back("  " + fill(text, inner)); };
    const auto ruled = [](int times) {
        std::string line;
        for (int i = 0; i < times; i++) line += "─";
        return line;
    };
    std::string top = all_.day_differs() ? model_card::free_line(all_.pc_.free) : all_.pc_line();
    if (reading_) top += "   " + term::bare(spinner()) + " " + (all_.arriving_ && all_.arriving_->second > 0 ? arriving_line(all_.arriving_->first.size(), all_.arriving_->second) : "Reading today’s list on Hugging Face");
    else if (!all_.problem_.empty() && sight_ == Sight::Home) top += "   " + (all_.day_ ? "From " + term::short_date(all_.day_->at) + ". " : std::string()) + all_.problem_ + " Press r to try again.";
    edge(bold("Discover") + "   " + dim(top));
    const std::string& frame = typing_ ? term::accent : term::dim;
    page.push_back("  " + paint(frame, "╭" + ruled(inner - 2) + "╮"));
    std::string shown = plain(typed_);
    while (columns(shown) > inner - 8) shown = shown.substr(utf8_prefix(shown, 1).size());
    const std::string box = heading("/") + " " + (typed_.empty() && !typing_ ? dim("Type to search, or say what you need") : shown + (typing_ ? accent("▏") : ""));
    page.push_back("  " + paint(frame, "│") + " " + fill(box, inner - 6) + " " + (asking_ ? spinner() : " ") + " " + paint(frame, "│"));
    page.push_back("  " + paint(frame, "╰" + ruled(inner - 2) + "╯"));
    if (sight_ == Sight::Search) edge("  " + dim((ask_.empty() ? "Every model of today’s list" : all_.ask_line(ask_)) + ", " + kOrders[order_].second + " first"));
    page.push_back("");
    const int body = height - static_cast<int>(page.size()) - 3;
    std::optional<Model> model;
    if (sight_ == Sight::Home && !all_.day_ && rows_.empty()) {
        for (int i = 0; i < body; i++) edge(i != 1 ? "" : reading_ ? "Reading today’s list on Hugging Face. The first time takes a few seconds." : "There is no list yet. Press r to try again.");
    } else {
        const int wide = std::clamp(inner * 48 / 100, 38, sight_ == Sight::Model ? 72 : 62), side = inner - wide - 5;
        const std::vector<std::string> here = left(wide, body);
        model = current();
        std::vector<std::string> there;
        if (model && sight_ == Sight::Model) there = more(*model, side);
        else if (model) there = about(*model, rows_[static_cast<size_t>(at())].hit ? &*rows_[static_cast<size_t>(at())].hit : nullptr, side);
        const int count = static_cast<int>(there.size());
        right_ = std::clamp(right_, 0, std::max(0, count - body));
        const bool below = count - right_ > body;
        for (int i = 0; i < body; i++) {
            page.push_back("  " + fill(i < static_cast<int>(here.size()) ? here[static_cast<size_t>(i)] : "", wide) + "  " + dim("│") + "  " +
                           fill(below && i == body - 1 ? dim("… pgdn for more") : i + right_ < count ? there[static_cast<size_t>(i + right_)] : "", side));
        }
    }
    page.push_back("  " + dim(ruled(inner)));
    const auto hint = [](const std::string& key, const std::string& what) { return heading(key) + dim(" " + what); };
    const std::optional<Job> going = job_.empty() ? std::nullopt : all_.job(job_);
    edge(!note_.empty() ? note_ : going ? fill("Getting " + cut(job_name_, 24), 34) + job_bar(*going, std::clamp(inner - 90, 10, 34)) : "");
    std::vector<std::string> keys;
    if (typing_) keys = {hint("enter", "search now"), hint("esc", "stop typing"), dim("reads images under 20 GB, new coding models, a name or a link")};
    else if (sight_ == Sight::Model) {
        keys = {hint("↑↓", "build"), hint("g", "get"), hint("o", "open its page")};
        if (!alike_.empty()) keys.push_back(hint(alike_.size() == 1 ? "1" : "1–" + std::to_string(alike_.size()), "like this"));
        keys.push_back(hint("esc", "back"));
    } else {
        keys = {hint("↑↓", "move"), hint("enter", "details"), hint("g", "get"), hint("/", "search")};
        if (sight_ == Sight::Search) keys.push_back(hint("s", "sort"));
        keys.push_back(hint("esc", sight_ == Sight::Home ? "leave" : "back"));
    }
    edge(join(keys, "   "));
    const std::string whole = join(page, "\n");
    if (whole == last_) return;
    last_ = whole;
    term::screen(page);
}

// ---- keys ----

void DiscoverTerminal::Browser::press_typing(int key) {
    if (key == term::kEscape || key == term::kDown) {
        typing_ = false;
    } else if (key == term::kEnter) {
        typing_ = false;
        if (!ask_.repository.empty()) {
            const std::string id = ask_.repository;
            typed_.clear();
            ask_ = {};
            if (sight_ == Sight::Search) home();
            go(Sight::Model, id);
        } else if (!ask_.empty() && !found_ && !asking_) {
            ask_hub();
        }
    } else if (key == 127 || key == 8 || key == 23 || key == 21) {
        if (typed_.empty()) return;
        if (key == 21) {
            typed_.clear();
        } else if (key == 23) {
            // Ctrl+W: the last word.
            while (!typed_.empty() && typed_.back() == ' ') typed_.pop_back();
            const size_t space = typed_.rfind(' ');
            typed_.resize(space == std::string::npos ? 0 : space + 1);
        } else {
            // Back one whole character, not one byte of it.
            while (typed_.size() > 1 && (static_cast<unsigned char>(typed_.back()) & 0xC0) == 0x80) typed_.pop_back();
            typed_.pop_back();
        }
        typed();
    } else if (key >= 32 && key < 256 && typed_.size() < 200) {
        typed_ += static_cast<char>(key);
        // The bytes of one character come one by one; it is read once whole.
        if (g_utf8_validate(typed_.data(), static_cast<gssize>(typed_.size()), nullptr)) typed();
    }
}

void DiscoverTerminal::Browser::press(int key) {
    if (key == 3) {
        quit_ = true;
        return;
    }
    if (key != term::kEscape) leaving_ = false;
    note_.clear();
    if (typing_) return press_typing(key);
    const std::optional<Model> model = current();
    const int page = std::max(4, term::height() - 14);
    const auto step = [&](int now, int count) { return key == term::kUp ? std::max(0, now - 1) : key == term::kDown ? std::min(count - 1, now + 1) : key == term::kHome ? 0 : count - 1; };
    switch (key) {
        case term::kLeft:
            if (back_.empty()) return;
            return back();
        case term::kEscape:
        case 127:
        case 8: return back();
        case term::kPageDown: right_ += page; return;
        case term::kPageUp: right_ = std::max(0, right_ - page); return;
        case term::kUp:
        case term::kDown:
        case term::kHome:
        case term::kEnd: {
            if (sight_ == Sight::Model) {
                if (!builds_.empty()) build_ = step(build_, static_cast<int>(builds_.size()));
                return;
            }
            std::vector<int> stops;
            for (size_t i = 0; i < rows_.size(); i++) {
                if (rows_[i].stops()) stops.push_back(static_cast<int>(i));
            }
            if (stops.empty()) return;
            const int now = static_cast<int>(std::find(stops.begin(), stops.end(), at()) - stops.begin());
            chosen_ = key_of(static_cast<size_t>(stops[static_cast<size_t>(step(now, static_cast<int>(stops.size())))]));
            right_ = 0;
            return;
        }
        case term::kEnter:
        case term::kRight: {
            if (sight_ == Sight::Model) return;
            const int row = at();
            if (row >= 0 && rows_[static_cast<size_t>(row)].all) {
                back_ = {{Sight::Home, "", chosen_}};
                sight_ = Sight::Search;
                ask_ = {};
                found_.reset();
                order_ = 1;
                chosen_.clear();
            } else if (model) {
                chosen_ = key_of(static_cast<size_t>(row));
                go(Sight::Model, model->id);
            }
            return;
        }
        default: break;
    }
    switch (key < 128 ? std::tolower(key) : 0) {
        case '/': typing_ = true; break;
        case 'q': quit_ = true; break;
        case 'g': {
            if (!model) break;
            if (sight_ == Sight::Model && !builds_.empty()) {
                const HubBuild build = builds_[static_cast<size_t>(build_)];
                get(*model, &build);
                break;
            }
            const Fit fit = all_.fit_here(*model, nullptr, sight_ == Sight::Search ? &ask_ : nullptr);
            get(*model, fit.here.empty() && fit.build ? &*fit.build : nullptr);
            break;
        }
        case 's':
            if (sight_ == Sight::Search) {
                order_ = (order_ + 1) % static_cast<int>(std::size(kOrders));
                chosen_.clear();
            }
            break;
        case 'r':
            if (sight_ == Sight::Search && !ask_.empty()) ask_hub();
            else if (sight_ == Sight::Model) read_model(open_);
            else read_day();
            break;
        case 'o':
            if (model) {
                note_ = "https://huggingface.co/" + plain(model->id);
                all_.host_.open("https://huggingface.co/" + model->id);
            }
            break;
        case '1':
        case '2':
        case '3':
            if (const size_t which = static_cast<size_t>(key - '1'); sight_ == Sight::Model && which < alike_.size()) go(Sight::Model, std::string(alike_[which].id));
            break;
        default: break;
    }
}

/// The last line follows the download until it is done.
void DiscoverTerminal::Browser::follow() {
    const std::optional<Job> job = job_.empty() ? std::nullopt : all_.job(job_);
    if (!job || job->state == "waiting" || job->state == "running") return;
    if (job->state == "ready") {
        const std::string file = job->what.files.empty() ? "" : fs::path(job->what.files.front().file).stem().string();
        note_ = job_name_ + " is ready. Start it with mason, /models start " + plain(file) + ".";
        all_.files_ = all_.host_.files(true);
        all_.fits_.clear();
    } else if (job->state == "stopped") {
        note_ = "The download of " + job_name_ + " stopped. " + plain(job->problem) + " Press g to try again.";
    }
    job_.clear();
}

void DiscoverTerminal::Browser::run() {
    // Whatever ends this, the terminal comes back as it was.
    struct Screen {
        Screen() {
            term::raw(true);
            term::full_screen(true);
        }
        ~Screen() {
            term::full_screen(false);
            term::raw(false);
        }
    };
    {
        const Screen screen;
        term::drain_keys();
        read_day();
        watch_memory();
        while (!quit_ && !all_.host_.ending()) {
            std::vector<std::function<void()>> arrived;
            {
                std::lock_guard<std::mutex> guard(inbox_lock_);
                arrived.swap(inbox_);
            }
            for (const auto& action : arrived) action();
            if (asking_ && std::chrono::steady_clock::now() - asked_ > std::chrono::seconds(60)) {
                stop_asking();
                problem_ = kTooLong;
            }
            if (ask_at_ && std::chrono::steady_clock::now() >= *ask_at_) {
                ask_at_.reset();
                if (sight_ == Sight::Search && !found_ && !ask_.empty()) ask_hub();
            }
            follow();
            if (sight_ == Sight::Home || sight_ == Sight::Search) rows_ = rows();
            const int width = term::width(), height = term::height();
            if (width < 80 || height < 20) {
                const std::string small = "small " + std::to_string(width) + " " + std::to_string(height);
                if (std::exchange(last_, small) != small) term::screen({cut("Make the window at least 80 by 20 to see Discover.", width)});
            } else {
                draw(width, height);
            }
            // Keys as they come; else the picture moves on eight times a second.
            pollfd input{0, POLLIN, 0};
            const int ready = poll(&input, 1, 120);
            if (ready > 0 && (input.revents & (POLLHUP | POLLERR | POLLNVAL)) && !(input.revents & POLLIN)) break;
            while (ready > 0 && !quit_) {
                const int key = term::read_key(true);
                if (key == term::kNoKey) break;
                press(key);
                if (sight_ == Sight::Home || sight_ == Sight::Search) rows_ = rows();
                if (poll(&input, 1, 0) <= 0) break;
            }
        }
        if (asking_) asking_->store(true);
    }
    threads_.stop();
}
