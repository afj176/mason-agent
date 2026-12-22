#include "discover.hpp"

#include <cmath>

using namespace mason;
using term::cut;
using term::fill;
using term::paint;
using term::plain;

// ---- what is known -------------------------------------------------------------------------------------------------

/// This computer: the graphics memory with the model in use out of the way, the files here and what llama.cpp loads.
void DiscoverTerminal::read_pc() {
    files_ = host_.files(false);
    pc_ = discover::pc_of(host_.room());
    if (const std::string runtime = llama::find(); runtime != runtime_ || !library_) {
        runtime_ = runtime;
        library_.reset();
        if (!runtime.empty()) library_ = llama::read_library(runtime);
    }
    fits_.clear();
}

std::vector<discover::Model> DiscoverTerminal::by_trend() const {
    std::vector<Model> models = day_ ? day_->models : std::vector<Model>{};
    std::stable_sort(models.begin(), models.end(), [](const Model& a, const Model& b) { return a.trending > b.trending; });
    return models;
}

void DiscoverTerminal::learn(const std::vector<Model>& models, size_t most) {
    host_.busy("Working out what fits", [&](const CancelToken& cancel) { reader_.learn(models, most, nullptr, cancel); });
    fits_.clear();
}

/// The day's list: from this computer when it is fresh, else read again. The old one stays when that fails.
void DiscoverTerminal::read_day() {
    if (!day_) day_ = reader_.saved();
    problem_.clear();
    try {
        if (day_is_old()) host_.busy("Reading what’s new on Hugging Face", [&](const CancelToken& cancel) { day_ = reader_.day(cancel); });
        learn(by_trend(), discover::kDayModels);
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception& error) {
        problem_ = trouble(error);
    }
    fits_.clear();
}

const LocalModel* DiscoverTerminal::file_of(const Model& model, const HubBuild& build) const {
    if (!model.build) return nullptr;
    const std::string name = to_lower(fs::path(build.file).filename().string());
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

const LocalModel* DiscoverTerminal::file_here(const Model& model, const Fit& fit) const {
    // Another build of it is not this one.
    if (fit.build && model.build) return file_of(model, *fit.build);
    const auto files = files_here(model);
    return files.empty() ? nullptr : files.front();
}

discover::Fit DiscoverTerminal::fit_here(const Model& model, const HubBuild* build, const discover::Ask* ask, bool best) {
    const std::string key = model.id + "@" + (model.build ? model.build->id : "") + (best ? "|best|" : "|") + (build ? build->file : ask ? ask->quant : "") + "|" + (build || !ask || !ask->under_gb ? "" : std::to_string(*ask->under_gb));
    if (const auto known = fits_.find(key); known != fits_.end()) return known->second;
    const discover::Loads loads = [this](const std::string& architecture) -> std::optional<bool> { return library_ ? llama::loads(*library_, architecture) : std::nullopt; };
    const discover::Known known = [this](const Model& of, const HubBuild& one) { return reader_.known(of, one); };
    const std::string quant = ask ? ask->quant : "";
    const std::optional<double> under_gb = ask ? ask->under_gb : std::nullopt;
    // The build that is here is the one shown, unless another was asked for.
    std::optional<HubBuild> own;
    if (!build && !best) {
        for (const LocalModel* one : files_here(model)) {
            if ((own = discover::mine(model, *one, quant, under_gb))) break;
        }
    }
    Fit fit;
    if (build) own = *build;
    else if (!own) {
        fit = discover::fit(model, pc_, quant, loads, "", known, under_gb);
        own = fit.build;
    }
    fit.build = own;
    const LocalModel* file = file_here(model, fit);
    const std::string here = !file ? "" : file->path == host_.in_use() ? "In use" : "On this computer";
    fit = own ? discover::fit_of(model, *own, pc_, loads, here, known) : discover::fit(model, pc_, quant, loads, here, known, under_gb);
    if (here == "In use") fit.room = host_.loaded(file->path).value_or(fit.room);
    return fits_[key] = fit;
}

bool DiscoverTerminal::is_best(const Model& model, const Fit& fit) {
    const Fit best = fit_here(model, nullptr, nullptr, true);
    return best.build && fit.build && best.build->file == fit.build->file;
}

std::vector<discover::Hit> DiscoverTerminal::day_hits() {
    std::vector<Hit> all;
    if (day_) {
        for (const Model& model : day_->models) all.push_back({model, fit_here(model)});
    }
    return all;
}

std::string DiscoverTerminal::maker_name(const std::string& maker) {
    const auto about = reader_.maker_of(maker);
    return plain(about && !about->name.empty() ? about->name : discover::maker_name(day_ ? &*day_ : nullptr, maker));
}

/// The results in order. Until Hugging Face has answered (no `found`) they come from the day's list.
discover::Results DiscoverTerminal::hits(const discover::Ask& ask, discover::Order order, const std::vector<Model>* found) {
    std::vector<Model> all = found ? *found : day_ ? day_->models : std::vector<Model>{};
    if (!found) {
        const std::vector<std::string> words = split(ask.name, ' ', false);
        std::erase_if(all, [&](const Model& model) {
            if (!ask.repository.empty() && to_lower(model.id).rfind(to_lower(ask.repository), 0) != 0) return true;
            return std::any_of(words.begin(), words.end(), [&](const std::string& word) { return !contains_ci(model.id + " " + discover::title(model.id), word); });
        });
    }
    if (!ask.maker.empty()) std::erase_if(all, [&](const Model& model) { return to_lower(model.maker()) != to_lower(ask.maker); });
    std::vector<Hit> judged;
    for (const Model& model : all) judged.push_back({model, fit_here(model, nullptr, &ask)});
    return discover::find(judged, ask, order, day_ ? day_->coding_key : "", std::time(nullptr));
}

/// The model a number of the last list or an OWNER/NAME means, with its builds' needs read.
std::optional<discover::Model> DiscoverTerminal::listed(const std::string& word) {
    std::optional<Model> model;
    if (number(word)) {
        if (list_.empty()) throw Error(prints_ ? "Name a model, such as mason discover OWNER/NAME." : "List some first with /discover, or search with /discover TEXT.");
        const size_t at = static_cast<size_t>(std::atoi(word.c_str()));
        if (at < 1 || at > list_.size()) throw Error("The last list has 1 to " + std::to_string(list_.size()) + ".");
        model = list_[at - 1];
    } else if (const auto known = opened_.find(to_lower(word)); known != opened_.end()) {
        model = known->second;
    } else {
        try {
            host_.busy("Reading " + word, [&](const CancelToken& cancel) { model = reader_.model(word, cancel); });
        } catch (const Cancelled&) {
            throw;
        } catch (const HubBusy& busy) {
            term::line("  " + warn(busy.what()));
            return std::nullopt;
        } catch (const std::exception&) {
        }
        // Without an answer, what the last list knows of it still helps.
        if (!model) {
            if (const auto saved = reader_.saved()) {
                for (const Model& one : saved->models) {
                    if (to_lower(one.id) == to_lower(word)) model = one;
                }
            }
        }
        if (!model) {
            term::line("  " + warn("Mason couldn’t find that model. ") + dim(plain(word) + " isn’t on Hugging Face, or it didn’t answer."));
            return std::nullopt;
        }
        opened_[to_lower(word)] = *model;
    }
    learn({*model}, 1);
    return model;
}

// ---- words and lines -----------------------------------------------------------------------------------------------

/// A model's fit in the width of a list: "256K", "slower", "in use", "too big".
std::string DiscoverTerminal::fit_word(const Fit& fit) {
    using discover::Place;
    std::string word;
    if (!fit.here.empty()) word = fit.here == "In use" ? "in use" : "downloaded";
    else {
        switch (fit.place) {
            case Place::Graphics: word = context_label(fit.room); break;
            case Place::Split: word = "slower"; break;
            case Place::TooBig: word = "too big"; break;
            case Place::NeedsAccess: word = "needs access"; break;
            case Place::NeedsEngine: word = "needs update"; break;
            case Place::Unread: word = "unknown"; break;
            default: word = "no build yet";
        }
    }
    return paint(ink(fit.line().tone), word);
}

std::string DiscoverTerminal::about_line(const Model& model, bool licence) {
    std::vector<std::string> said;
    for (const std::string& part : {maker_name(model.maker()), discover::weight_beside(model), discover::age(model.created, std::time(nullptr)), licence ? plain(discover::licence(model.license)) : ""}) {
        if (!part.empty()) said.push_back(part);
    }
    return join(said, ", ");
}

/// "Reads images and calls tools. DeepSWE 74.1 from Meta."
std::string DiscoverTerminal::result_line(const Model& model) {
    std::string can = discover::sentence(discover::can_do(model));
    if (!can.empty()) can += ". ";
    if (const discover::Score* score = discover::score(model, day_ ? day_->coding_key : "")) {
        can += plain(discover::score_name(*score, day_ ? &*day_ : nullptr)) + " " + discover::score_text(score->value) + (score->verified ? ", checked by Hugging Face." : " from " + maker_name(model.maker()) + ".");
    }
    return can.empty() ? plain(model.words) : trim(can);
}

std::string DiscoverTerminal::ask_line(const discover::Ask& ask) {
    std::vector<std::string> parts;
    if (!ask.name.empty()) parts.push_back("“" + plain(ask.name) + "”");
    for (const auto& [label, without] : discover::chips(ask, maker_name(ask.maker))) parts.push_back(parts.empty() || label == ask.quant ? label : lower_first(label));
    if (parts.empty() && !ask.repository.empty()) parts.push_back(plain(ask.repository));
    return join(parts, ", ");
}

std::string DiscoverTerminal::bar(int width, const std::vector<std::pair<double, const char*>>& parts) {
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

/// How a build sits here, with the numbers and words of the model card.
std::vector<std::string> DiscoverTerminal::fit_lines(const Model& model, const Fit& fit, bool own, int width) {
    std::vector<std::string> lines;
    const auto say = [&](const std::string& text, Tone tone) {
        for (const std::string& line : term::wrap(text, width)) lines.push_back(paint(tone == Tone::Good ? term::dim : ink(tone), line));
    };
    if (!fit.build) {
        lines.push_back(bold("No build to run yet"));
        say("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", Tone::Muted);
        return lines;
    }
    if (fit.place == discover::Place::NeedsEngine) say("Your llama.cpp doesn’t know this model yet. /models runtime updates it.", Tone::Tight);
    const std::string best = own && fit.wholly() ? paint(term::green, "best fit") : "";
    const std::optional<model_card::Card> card = discover::card_of(model, fit, pc_, reader_.known(model, *fit.build), runtime_);
    if (!card) {
        lines.push_back(bold(fit.line().text) + (best.empty() ? "" : "   " + best));
        say(model.build->gated ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", Tone::Muted);
        return lines;
    }
    if (card->label_tone == Tone::Over) {
        lines.push_back(bold(card->headline) + "   " + paint(term::red, "too big"));
        for (const model_card::Line& line : card->lines) say(line.text, line.tone);
        return lines;
    }
    const std::string mark = !best.empty() ? best : fit.wholly() ? "" : warn("slower");
    lines.push_back(bold(card->headline) + (mark.empty() ? "" : "   " + mark));
    std::vector<std::pair<double, const char*>> parts;
    for (const model_card::Segment& segment : card->segments) {
        using Kind = model_card::Segment::Kind;
        parts.push_back({segment.share, segment.kind == Kind::Model ? term::accent : segment.kind == Kind::Context ? term::cyan : term::dim});
    }
    if (!parts.empty()) lines.push_back(bar(std::min(40, width), parts));
    // The coding line is left out: the context says as much.
    for (size_t i = card->lines.size() > 2 ? 1 : 0; i < card->lines.size(); i++) say(card->lines[i].text, card->lines[i].tone);
    return lines;
}

std::vector<std::string> DiscoverTerminal::abilities(const Model& model) {
    std::vector<std::string> can;
    for (const std::string& what : discover::can_do(model)) can.push_back(paint(term::green, "✓") + " " + lower_first(what));
    return can;
}

std::vector<std::pair<std::string, HubBuild>> DiscoverTerminal::ladder(const Model& model, const discover::Ask* ask) {
    const Fit fit = fit_here(model, nullptr, ask, true);
    if (!fit.build) return {};
    auto steps = discover::ladder(discover::runnable(model.build), *fit.build, fit.wholly());
    // The build that is on this computer is always among those shown.
    const Fit own = fit_here(model);
    if (!own.here.empty() && own.build && std::none_of(steps.begin(), steps.end(), [&](const auto& step) { return step.second.file == own.build->file; })) {
        steps.push_back({"Your choice", *own.build});
        std::stable_sort(steps.begin(), steps.end(), [](const auto& a, const auto& b) { return a.second.bytes < b.second.bytes; });
    }
    return steps;
}

std::string DiscoverTerminal::build_line(const Model& model, const HubBuild& build, const std::string& label, bool chosen, bool names) {
    const char* style = label == "Best fit" ? term::green : "";
    return (chosen ? accent("› ") : "  ") + paint(style, term::right_align(models_view::gb_text(discover::bytes_of(*model.build, build)), 8)) + "  " + fill(fit_word(fit_here(model, &build)), 12) + "  " +
           (names ? fill(dim(cut(plain(discover::build_name(build)), 10)), 12) : "") + paint(style, lower_first(label));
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

std::vector<std::string> DiscoverTerminal::compare_lines(const std::vector<Model>& models, int width) {
    std::vector<Hit> hits;
    std::vector<std::string> ids;
    for (const Model& model : models) {
        hits.push_back({model, fit_here(model)});
        ids.push_back(model.id);
    }
    const auto names = discover::titles(ids);
    const int each = std::min(34, (width - 18) / std::max(1, static_cast<int>(hits.size())));
    std::string top(18, ' '), under(18, ' ');
    for (const Hit& hit : hits) {
        top += fill(bold(cut(plain(names.at(hit.model.id)), each - 2)), each);
        under += fill(dim(cut(maker_name(hit.model.maker()) + (hit.fit.build ? ", " + size_word(hit.fit) : ""), each - 2)), each);
    }
    std::vector<std::string> lines{top, under, ""};
    const auto tested = [&](const Model& model) -> std::string {
        const LocalModel* file = file_here(model, fit_here(model));
        const auto test = file ? models_view::load_test(mason::abilities::key_of_file(file->path), host_.home) : std::nullopt;
        return !test ? "" : test->needs_retest() ? "Test again" : models_view::test_tests(*test);
    };
    for (const discover::CompareRow& row : discover::compare(hits, day_ ? &*day_ : nullptr, tested)) {
        std::string line = fill(dim(cut(plain(row.name), 16)), 18);
        for (size_t i = 0; i < row.cells.size(); i++) line += fill(paint(static_cast<int>(i) == row.best ? std::string(term::green) + term::bold : "", cut(plain(row.cells[i]), each - 2)), each);
        lines.push_back(line);
    }
    return lines;
}

// ---- the command ---------------------------------------------------------------------------------------------------

bool DiscoverTerminal::command(const std::string& text, bool prints) {
    prints_ = prints;
    const std::string rest = trim(text);
    const std::vector<std::string> words = split(rest, ' ', false);
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    if (verb == "get" && (words.size() == 2 || words.size() == 3) && (number(words[1]) || words[1].find('/') != std::string::npos)) return get(words[1], words.size() > 2 ? words[2] : "");
    if (verb == "compare") {
        if (words.size() < 3 || words.size() > 4) throw Error(prints ? "Use mason discover compare OWNER/NAME OWNER/NAME, with up to three." : "Use /discover compare NUMBER NUMBER, with up to three.");
        read_pc();
        if (!day_) read_day();
        std::vector<Model> models;
        for (size_t i = 1; i < words.size(); i++) {
            const auto model = listed(words[i]);
            if (!model) return false;
            if (std::none_of(models.begin(), models.end(), [&](const Model& other) { return other.id == model->id; })) models.push_back(*model);
        }
        if (models.size() < 2) throw Error("Name two different models to compare.");
        print_compare(models);
        return true;
    }
    read_pc();
    const auto details = [&](const std::string& word) {
        const auto model = listed(word);
        if (model) print_details(*model);
        return model.has_value();
    };
    if (words.size() == 1 && number(words[0]) && !prints) return details(words[0]);
    read_day();
    if (rest.empty()) return print_day();
    const discover::Ask ask = discover::parse(rest);
    return ask.repository.empty() ? print_search(ask) : details(ask.repository);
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
    term::line("  " + bold("Discover") + "   " + dim(pc_line()));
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

bool DiscoverTerminal::print_search(const discover::Ask& ask) {
    using discover::Order;
    std::optional<std::vector<Model>> found;
    std::string problem;
    bool slow = false;
    try {
        host_.busy("Looking on Hugging Face", [&](const CancelToken& cancel) {
            // A search that takes this long isn't coming.
            const CancelToken mine = make_cancel();
            const auto from = std::chrono::steady_clock::now();
            std::future<std::vector<Model>> answer = std::async(std::launch::async, [&] { return reader_.search(ask, day_ ? &*day_ : nullptr, mine); });
            while (answer.wait_for(std::chrono::milliseconds(50)) != std::future_status::ready) {
                slow = slow || std::chrono::steady_clock::now() - from > std::chrono::seconds(60);
                if (*cancel || slow) mine->store(true);
            }
            found = answer.get();
        });
        const discover::Results first = hits(ask, Order::BestMatch, &*found);
        std::vector<Model> wanted;
        for (const auto* part : {&first.matches, &first.close}) {
            for (const Hit& hit : *part) wanted.push_back(hit.model);
        }
        learn(wanted, 6);
    } catch (const Cancelled&) {
        if (!slow) throw;
        problem = "Hugging Face took too long to answer.";
    } catch (const std::exception& error) {
        problem = trouble(error);
    }
    auto [matches, close] = hits(ask, Order::BestMatch, found ? &*found : nullptr);
    const size_t most = matches.size();
    if (matches.size() > 10) matches.erase(matches.begin() + 10, matches.end());
    if (close.size() > 4) close.erase(close.begin() + 4, close.end());
    std::vector<std::string> ids;
    list_.clear();
    for (const auto* part : {&matches, &close}) {
        for (const Hit& hit : *part) {
            ids.push_back(hit.model.id);
            list_.push_back(hit.model);
        }
    }
    const auto names = discover::titles(ids);
    const auto named = [&](const Hit& hit) { return plain(names.at(hit.model.id)); };
    int name = 18, maker = 8;
    for (const auto* part : {&matches, &close}) {
        for (const Hit& hit : *part) {
            name = std::max(name, term::columns(named(hit)));
            maker = std::max(maker, term::columns(maker_name(hit.model.maker())));
        }
    }
    name = std::min(name, std::max(20, term::width() - 64));
    maker = std::min(maker, 20);
    term::line();
    term::line("  " + dim(ask_line(ask)));
    if (!problem.empty()) term::line("  " + warn(problem + (ids.empty() ? "" : " These are from today’s list.")));
    if (matches.empty() && problem.empty()) term::line(close.empty() ? "  Nothing on Hugging Face matches that. Try fewer words." : "  Nothing matches all of that. These come close.");
    for (size_t i = 0; i < matches.size(); i++) {
        const Hit& hit = matches[i];
        term::line();
        term::line("  " + heading(term::left_pad(std::to_string(i + 1), 2)) + "  " + bold(fill(cut(named(hit), name), name)) + "  " + fill(dim(cut(maker_name(hit.model.maker()), maker)), maker) + "  " +
                   term::right_align(size_word(hit.fit), 8) + "   " + paint(ink(hit.fit.line().tone), lower_first(hit.fit.line().text)));
        term::line("      " + dim(cut(result_line(hit.model), term::width() - 8)));
    }
    if (most > matches.size()) {
        term::line();
        term::line(dim("  " + std::to_string(most - matches.size()) + " more match. Add a word to narrow them."));
    }
    if (!close.empty()) term::line();
    for (size_t i = 0; i < close.size(); i++) {
        term::line((i == 0 ? "  Close: " : "         ") + accent(term::left_pad(std::to_string(matches.size() + i + 1), 2)) + "  " + named(close[i]) + dim("  " + cut(plain(close[i].miss), std::max(10, term::width() - 16 - term::columns(named(close[i]))))));
    }
    hints("", ids.size() > 2 ? "/discover compare 1 3" : ids.size() == 2 ? "/discover compare 1 2" : "/discover");
    return !ids.empty() || problem.empty();
}

void DiscoverTerminal::print_details(const Model& model) {
    const int width = std::min(92, term::width() - 4);
    const Fit fit = fit_here(model);
    const auto part = [](const std::string& name) {
        term::line();
        term::line("  " + heading(name));
    };
    term::line();
    term::line("  " + bold(title(model.id)) + "   " + dim(about_line(model, true)));
    if (!model.words.empty()) {
        term::line();
        for (const std::string& line : term::wrap(plain(model.words), width)) term::line("  " + line);
    }
    if (const auto can = abilities(model); !can.empty()) {
        term::line();
        term::line("  " + join(can, "  "));
    }
    term::line();
    for (const std::string& line : fit_lines(model, fit, is_best(model, fit), width)) term::line("  " + line);
    if (!fit.here.empty()) term::line("  " + paint(term::green, fit.here));
    const auto steps = ladder(model);
    if (!steps.empty()) {
        part("Builds");
        for (const auto& [label, build] : steps) term::line("  " + build_line(model, build, label, false, true));
        if (const size_t many = discover::runnable(model.build).size(); many > steps.size()) term::line("  " + dim("  " + std::to_string(many) + " in all, from " + maker_name(model.build_maker())));
    }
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
    if (!fit.here.empty() || !fit.build) return;
    size_t at = 0;
    while (at < list_.size() && list_[at].id != model.id) at++;
    const std::string which = at < list_.size() && !prints_ ? std::to_string(at + 1) : plain(model.id), get = (prints_ ? "mason discover get " : "/discover get ") + which;
    term::line("  " + accent(get) + dim(" downloads the best build, ") + accent(get + " " + to_lower(plain(discover::build_name(steps.empty() ? *fit.build : steps.back().second)))) + dim(" picks one"));
}

void DiscoverTerminal::print_compare(const std::vector<Model>& models) {
    term::line();
    for (const std::string& line : compare_lines(models, term::width() - 4)) term::line("  " + line);
}

// ---- getting one ---------------------------------------------------------------------------------------------------

DiscoverTerminal::Got DiscoverTerminal::get_build(const Model& model, const HubBuild* chosen) {
    const std::string name = title(model.id);
    const Fit fit = fit_here(model, chosen);
    const LocalModel* file = file_here(model, fit);
    if (file) return {name + " is on this computer. /models start " + model_card::display_name(*file) + " loads it.", true};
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
    const auto model = listed(which);
    if (!model) return false;
    std::optional<HubBuild> chosen;
    if (!build.empty()) {
        const std::vector<HubBuild> builds = discover::runnable(model->build);
        const auto same = [&](const std::string& name) { return to_lower(name) == to_lower(build); };
        for (const HubBuild& one : builds) {
            if (!chosen && same(discover::build_name(one))) chosen = one;
        }
        for (const auto& [label, one] : ladder(*model)) {
            if (!chosen && same(label)) chosen = one;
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
            }, stop, host_.home);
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
/// builds, c puts models side by side, g downloads. One loop draws and reads keys; what is read from Hugging Face arrives
/// as work for that loop.
class DiscoverTerminal::Browser {
public:
    explicit Browser(DiscoverTerminal& all) : all_(all) {}
    void run();

private:
    /// One line of the left side. A line without a model is a heading or a gap; `all` opens the whole day.
    struct Line {
        std::string text;
        std::optional<Hit> hit = std::nullopt;
        std::string size = "", word = "";
        bool all = false, said = false;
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
    int build_ = -1, right_ = 0, order_ = 0, frame_ = 0;
    std::vector<std::string> marks_;
    discover::Ask ask_;
    std::optional<std::vector<Model>> found_;
    CancelToken asking_;
    std::chrono::steady_clock::time_point asked_;
    std::set<std::string> missing_, opening_;
    std::vector<Line> rows_;
    std::vector<Model> alike_;
    std::vector<HubBuild> builds_;

    void later(std::function<void()> action) {
        std::lock_guard<std::mutex> guard(inbox_lock_);
        inbox_.push_back(std::move(action));
    }
    std::string spinner() const {
        static const char* const marks[] = {"⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"};
        return accent(marks[frame_ % 10]);
    }
    std::optional<Model> model_of(const std::string& id) const;
    void learn(std::vector<Model> models, size_t most);
    void read_day();
    void stop_asking() {
        if (asking_) asking_->store(true);
        asking_ = nullptr;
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
    void mark(const Model& model);
    std::vector<Line> rows();
    std::string key_of(size_t at) const { return std::to_string(at) + "|" + (rows_[at].all ? "all" : rows_[at].hit->model.id); }
    int at() const;
    std::optional<Model> current() const;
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

std::optional<discover::Model> DiscoverTerminal::Browser::model_of(const std::string& id) const {
    const std::string key = to_lower(id);
    if (const auto known = all_.opened_.find(key); known != all_.opened_.end()) return known->second;
    for (const std::vector<Model>* models : {all_.day_ ? &std::as_const(all_.day_->models) : nullptr, found_ ? &std::as_const(*found_) : nullptr}) {
        if (!models) continue;
        for (const Model& model : *models) {
            if (to_lower(model.id) == key) return model;
        }
    }
    return std::nullopt;
}

void DiscoverTerminal::Browser::learn(std::vector<Model> models, size_t most) {
    threads_.start([this, models = std::move(models), most](const CancelToken& stop) {
        try {
            all_.reader_.learn(models, most, [this] { later([this] { all_.fits_.clear(); }); }, stop);
        } catch (const std::exception&) {
        }
    });
}

void DiscoverTerminal::Browser::read_day() {
    if (reading_) return;
    if (!all_.day_) all_.day_ = all_.reader_.saved();
    all_.problem_.clear();
    if (!all_.day_is_old()) return learn(all_.by_trend(), discover::kDayModels);
    reading_ = true;
    threads_.start([this](const CancelToken& stop) {
        try {
            later([this, day = all_.reader_.day(stop)] {
                all_.day_ = day;
                reading_ = false;
                all_.fits_.clear();
                learn(all_.by_trend(), discover::kDayModels);
            });
        } catch (const Cancelled&) {
        } catch (const std::exception& error) {
            later([this, words = trouble(error)] {
                all_.problem_ = words;
                reading_ = false;
                if (all_.day_) learn(all_.by_trend(), discover::kDayModels);
            });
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
                const discover::Results now = all_.hits(ask_, kOrders[order_].first, &*found_);
                std::vector<Model> shown;
                for (const auto* part : {&now.matches, &now.close}) {
                    for (const Hit& hit : *part) shown.push_back(hit.model);
                }
                learn(std::move(shown), 6);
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
    if (const auto known = model_of(id)) return learn({*known}, 1);
    const std::string key = to_lower(id);
    if (!opening_.insert(key).second) return;
    missing_.erase(key);
    threads_.start([this, id, key](const CancelToken& stop) {
        std::optional<Model> model;
        try {
            model = all_.reader_.model(id, stop);
        } catch (const Cancelled&) {
            return;
        } catch (const std::exception&) {
        }
        later([this, key, model] {
            opening_.erase(key);
            if (!model) {
                missing_.insert(key);
                return;
            }
            all_.opened_[key] = all_.opened_[to_lower(model->id)] = *model;
            learn({*model}, 1);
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
    if (to == Sight::Compare) {
        for (const std::string& mark : marks_) read_model(mark);
    }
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
    ask_ = discover::parse(typed_);
    found_.reset();
    chosen_.clear();
    right_ = 0;
    stop_asking();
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

void DiscoverTerminal::Browser::mark(const Model& model) {
    if (sight_ == Sight::Compare) return;
    if (const auto was = std::find(marks_.begin(), marks_.end(), model.id); was != marks_.end()) {
        marks_.erase(was);
        note_ = title(model.id) + " is out of the comparison.";
        return;
    }
    marks_.push_back(model.id);
    if (marks_.size() > 3) marks_.erase(marks_.begin());
    if (marks_.size() > 1) go(Sight::Compare);
    else note_ = title(model.id) + " is picked. Press c on another to compare them.";
}

// ---- what is on the left ----

std::vector<DiscoverTerminal::Browser::Line> DiscoverTerminal::Browser::rows() {
    std::vector<Line> list;
    if (sight_ == Sight::Home) {
        if (!all_.day_) return list;
        const std::vector<Hit> all = all_.day_hits();
        std::vector<std::string> ids;
        for (const Hit& hit : all) ids.push_back(hit.model.id);
        const auto names = discover::titles(ids);
        for (const auto& [heads, hits] : all_.sections(all)) {
            if (!list.empty()) list.push_back({""});
            list.push_back({heads});
            for (const Row& row : hits) list.push_back({plain(names.at(row.hit.model.id)), row.hit, row.size, row.word});
            if (starts_with(heads, "Trending") && all.size() > hits.size()) {
                Line whole{"All " + std::to_string(all.size()) + " trending"};
                whole.all = true;
                list.push_back(whole);
            }
        }
        return list;
    }
    const std::vector<Model>* from = found_ ? &*found_ : ask_.empty() && all_.day_ ? &all_.day_->models : nullptr;
    const discover::Results now = all_.hits(ask_, kOrders[order_].first, from);
    std::vector<std::string> ids;
    for (const auto* part : {&now.matches, &now.close}) {
        for (const Hit& hit : *part) ids.push_back(hit.model.id);
    }
    const auto names = discover::titles(ids);
    const auto row = [&](const Hit& hit) { return Line{plain(names.at(hit.model.id)), hit, size_word(hit.fit), fit_word(hit.fit)}; };
    list.push_back({now.matches.size() == 1 ? "1 model" : std::to_string(now.matches.size()) + " models"});
    if (now.matches.empty() && !asking_) {
        Line none{now.close.empty() ? "Nothing matches that. Try fewer words." : "Nothing matches all of that."};
        none.said = true;
        list.push_back(none);
    }
    for (const Hit& hit : now.matches) list.push_back(row(hit));
    if (!now.close.empty()) {
        list.push_back({""});
        list.push_back({"Close to what you asked"});
        for (const Hit& hit : now.close) list.push_back(row(hit));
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
    if (sight_ == Sight::Model) return model_of(open_);
    if (sight_ == Sight::Compare) return std::nullopt;
    const int row = at();
    return row >= 0 && rows_[static_cast<size_t>(row)].hit ? std::optional<Model>(rows_[static_cast<size_t>(row)].hit->model) : std::nullopt;
}

// ---- drawing ----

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
        if (const std::string one = join(can, "  "); term::columns(one) <= width) lines.push_back(one);
        else add(can);
        lines.push_back("");
    }
    add(all_.fit_lines(model, fit, all_.is_best(model, fit), width));
    if (!fit.here.empty()) lines.push_back(paint(term::green, fit.here));
    if (const auto steps = all_.ladder(model, asked); steps.size() > 1) {
        lines.push_back("");
        lines.push_back(heading("Builds"));
        for (const auto& [label, build] : steps) lines.push_back(all_.build_line(model, build, label, fit.build && build.file == fit.build->file, false));
    }
    lines.push_back("");
    const discover::Day* day = all_.day_ ? &*all_.day_ : nullptr;
    if (const discover::Score* score = discover::score(model, day ? day->coding_key : "")) {
        for (const std::string& line : term::wrap(plain(discover::score_name(*score, day)) + " " + discover::score_text(score->value) + ", " + (score->verified ? "checked by Hugging Face" : "reported by " + all_.maker_name(model.maker())), width)) lines.push_back(dim(line));
    } else {
        lines.push_back(dim("No coding score reported yet."));
    }
    if (sight_ != Sight::Search || ask_.empty()) return lines;
    std::vector<Hit> matches;
    for (const Line& row : rows_) {
        if (row.hit && row.hit->miss.empty()) matches.push_back(*row.hit);
    }
    const bool close = hit && !hit->miss.empty();
    const std::string why = !matches.empty() && matches.front().model.id == model.id ? discover::why_first(matches.front(), matches, ask_, kOrders[order_].first, day, std::time(nullptr)) : close ? hit->miss + "." : "";
    if (why.empty()) return lines;
    lines.push_back("");
    lines.push_back(heading(close ? "Why it’s only close" : "Why it’s first"));
    add(term::wrap(plain(why), width));
    return lines;
}

std::vector<std::string> DiscoverTerminal::Browser::more(const Model& model, int width) {
    std::vector<std::string> lines{heading("From " + cut(all_.maker_name(model.maker()), width - 5))};
    const auto add = [&](const std::vector<std::string>& more) { lines.insert(lines.end(), more.begin(), more.end()); };
    add(term::wrap(model.words.empty() ? "Its page has no description." : plain(model.words), width));
    lines.push_back("");
    lines.push_back(heading("How it scores"));
    for (const std::string& line : all_.score_lines(model)) {
        if (term::columns(line) <= width) lines.push_back(line);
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
        const auto model = model_of(open_);
        if (!model) {
            const std::string name = plain(open_);
            if (missing_.count(to_lower(open_)) == 0) return {spinner() + " Reading " + cut(name, width - 12)};
            lines.push_back("Mason couldn’t find that model.");
            dimmed(name + " isn’t on Hugging Face, or it didn’t answer.");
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
        const Fit fit = all_.fit_here(*model, chosen);
        for (const std::string& line : all_.fit_lines(*model, fit, all_.is_best(*model, fit), width)) lines.push_back(line);
        if (!fit.here.empty()) lines.push_back(paint(term::green, fit.here));
        if (!chosen) return lines;
        lines.push_back("");
        lines.push_back(heading(many == 1 ? "Its build" : "All " + std::to_string(many) + " builds") + dim(" from " + cut(all_.maker_name(model->build_maker()), 20)));
        const auto steps = all_.ladder(*model);
        const int room = std::max(3, height - static_cast<int>(lines.size())), from = std::clamp(build_ - room / 2, 0, std::max(0, many - room));
        for (int i = from; i < std::min(many, from + room); i++) {
            const HubBuild& build = builds_[static_cast<size_t>(i)];
            std::string label;
            for (const auto& [name, step] : steps) {
                if (step.file == build.file) label = name;
            }
            const std::string line = all_.build_line(*model, build, label, i == build_, true);
            lines.push_back(i == build_ ? paint(term::selected, fill(term::bare(line), width)) : line);
        }
        return lines;
    }
    const int cursor = at(), name = std::max(16, width - 25);
    int focus = 0, first = -1;
    for (int i = 0; i < static_cast<int>(rows_.size()); i++) {
        const Line& row = rows_[static_cast<size_t>(i)];
        if (i == cursor) focus = i;
        if (!row.stops()) {
            lines.push_back(row.text.empty() ? "" : row.said ? "  " + row.text : "  " + heading(row.text));
            continue;
        }
        if (first < 0) first = i;
        const std::string mark = i == cursor ? "› " : row.hit && std::find(marks_.begin(), marks_.end(), row.hit->model.id) != marks_.end() ? "+ " : "  ";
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
    std::string top = all_.pc_line();
    if (reading_) top += "   " + term::bare(spinner()) + " Reading what’s new on Hugging Face";
    else if (!all_.problem_.empty() && sight_ == Sight::Home) top += "   " + (all_.day_ ? "From " + term::short_date(all_.day_->at) + ". " : std::string()) + all_.problem_ + " Press r to try again.";
    edge(bold("Discover") + "   " + dim(top));
    const char* frame = typing_ ? term::accent : term::dim;
    page.push_back("  " + paint(frame, "╭" + ruled(inner - 2) + "╮"));
    std::string shown = plain(typed_);
    while (term::columns(shown) > inner - 8) shown = shown.substr(utf8_prefix(shown, 1).size());
    const std::string box = heading("/") + " " + (typed_.empty() && !typing_ ? dim("Type to search, or say what you need") : shown + (typing_ ? accent("▏") : ""));
    page.push_back("  " + paint(frame, "│") + " " + fill(box, inner - 4) + " " + paint(frame, "│"));
    page.push_back("  " + paint(frame, "╰" + ruled(inner - 2) + "╯"));
    if (sight_ == Sight::Search) {
        const std::string asked = all_.ask_line(ask_);
        edge("  " + (asking_ ? spinner() + " Looking on Hugging Face" + dim("   " + asked) : !problem_.empty() ? warn(problem_ + " These are from today’s list. Press r to try again.") :
                     dim((ask_.empty() ? "Every model of today’s list" : asked) + ", " + kOrders[order_].second + " first" + (!found_ && !ask_.empty() ? ask_.repository.empty() ? ". Enter looks on Hugging Face" : ". Enter opens it" : ""))));
    }
    page.push_back("");
    const int body = height - static_cast<int>(page.size()) - 3;
    std::optional<Model> model;
    if (sight_ == Sight::Compare) {
        std::vector<Model> models;
        for (const std::string& id : marks_) {
            if (auto one = model_of(id)) models.push_back(*one);
        }
        const std::vector<std::string> table = models.size() < 2 ? std::vector<std::string>{spinner() + " Reading on Hugging Face"} : all_.compare_lines(models, inner);
        for (int i = 0; i < body; i++) edge(i < static_cast<int>(table.size()) ? table[static_cast<size_t>(i)] : "");
    } else if (sight_ == Sight::Home && !all_.day_) {
        for (int i = 0; i < body; i++) edge(i != 1 ? "" : reading_ ? "Reading what’s new on Hugging Face. The first time takes a few seconds." : "There is no list yet. Press r to try again.");
    } else {
        const int wide = std::clamp(inner * 48 / 100, 38, 62), side = inner - wide - 5;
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
    if (typing_) keys = {hint("enter", "search"), hint("esc", "stop typing"), dim("reads images under 20 GB, new coding models, a name or a link")};
    else if (sight_ == Sight::Compare) keys = {hint("x", "start over"), hint("/", "search"), hint("esc", "back")};
    else if (sight_ == Sight::Model) {
        keys = {hint("↑↓", "build"), hint("g", "get"), hint("c", "compare"), hint("o", "open its page")};
        if (!alike_.empty()) keys.push_back(hint(alike_.size() == 1 ? "1" : "1–" + std::to_string(alike_.size()), "like this"));
        keys.push_back(hint("esc", "back"));
    } else {
        keys = {hint("↑↓", "move"), hint("enter", "details"), hint("g", "get"), hint("c", "compare"), hint("/", "search")};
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
        } else if (!ask_.empty()) {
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
            if (sight_ == Sight::Compare) return;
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
            if (sight_ == Sight::Model || sight_ == Sight::Compare) return;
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
        case 'c':
            if (model) mark(*model);
            break;
        case 'x':
            if (sight_ == Sight::Compare) {
                marks_.clear();
                back();
            }
            break;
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
        while (!quit_ && !all_.host_.ending()) {
            std::vector<std::function<void()>> arrived;
            {
                std::lock_guard<std::mutex> guard(inbox_lock_);
                arrived.swap(inbox_);
            }
            for (const auto& action : arrived) action();
            if (asking_ && std::chrono::steady_clock::now() - asked_ > std::chrono::seconds(60)) {
                stop_asking();
                problem_ = "Hugging Face took too long to answer.";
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
            frame_++;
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
