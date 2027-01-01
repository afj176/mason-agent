// One model on Discover and what was made from it (docs/design/discover.md, section 8).

#include "discover_page.hpp"
#include "discover_parts.hpp"
#include "least_used.hpp"
#include "newer_version.hpp"
#include "rx.hpp"

namespace mason::app {

using namespace parts;
using Step = DiscoverState::Step;

namespace {

void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

const char* made_title(const std::string& kind) { return kind == "quantized" ? "Builds" : kind == "finetune" ? "Fine-tunes" : kind == "adapter" ? "Add-ons" : "Speed helpers"; }

}  // namespace

Gtk::Widget* DiscoverPage::abilities(const discover::Model& model) const {
    const std::vector<std::string> can = discover::can_do(model);
    if (can.empty()) return nullptr;
    auto* all = Gtk::make_managed<WrapRow>(16, 4);
    for (const std::string& what : can) {
        auto* one = row(7);
        one->append(*tick());
        one->append(*label(what, {"mp-muted", "dp-13"}));
        all->append(*one);
    }
    return all;
}

// ---- choosing a build (docs/design/model-pages.md, section 1) ------------------------------------------------------

namespace {
/// "64K context", "Slower", "Too big" in a line of the list. `narrow`: "64K".
Gtk::Label* fit_word(const discover::Fit& fit, int width) {
    const models_view::Fact word = fit.word();
    Gtk::Label* says = cell(word.text, width);
    if (fit.checking || fit.place != discover::Place::Graphics) says->add_css_class(tone_class(word.tone));
    return says;
}
}  // namespace

Gtk::Box* build_list(DiscoverState& state, const discover::Model& model, const std::string& chosen, bool all, int height, const std::function<void(const HubBuild&)>& pick, BuildsIn place) {
    const std::vector<HubBuild> builds = discover::runnable(model.build);
    const bool narrow = place == BuildsIn::Narrow, shown = narrow && state.alone();
    const discover::Fit now = state.fit(model, nullptr, nullptr, true, shown);
    const std::optional<discover::Fit> open = place != BuildsIn::Page || !state.open_pc() ? std::nullopt : std::optional(state.fit(model, nullptr, nullptr, true, true));
    const auto rows_with = [&](const std::optional<HubBuild>& alone) {
        return discover::rows(builds, now.build, now.wholly(), alone, [&](const HubBuild& build) { return build.file == chosen || !state.fit(model, &build, nullptr, false, false).here.empty(); }, all);
    };
    std::vector<discover::BuildRow> rows = rows_with(open ? open->build : std::nullopt);
    // Two columns only where they say something different.
    const bool two = open && std::any_of(rows.begin(), rows.end(), [&](const discover::BuildRow& one) { return state.fit(model, &one.build, nullptr, false, false).differs(state.fit(model, &one.build, nullptr, false, true)); });
    if (!two) rows = rows_with(std::nullopt);

    // "On this computer" has to fit where the tag stands, unless it has its own place at the end.
    const int gap = narrow ? 10 : two ? 12 : 14, name_room = narrow || two ? 72 : 90, tag_room = narrow || two ? 121 : 78, size_room = narrow ? 56 : two ? 62 : 60, now_room = narrow || two ? 86 : 110;
    auto* list = column(height > 40 ? 0 : 2);
    if (two) {
        auto* heads = row(gap, {"dp-build-heads"});
        for (const int width : {17, name_room, tag_room, size_room}) heads->append(*cell("", width));
        heads->append(*cell("Right now", now_room, {"mp-note"}));
        auto* alone = row(7);
        alone->append(*ring());
        alone->append(*label("Nothing else open", {"mp-note"}));
        heads->append(*alone);
        list->append(*heads);
    }
    for (const discover::BuildRow& one : rows) {
        const discover::Fit fit = state.fit(model, &one.build, nullptr, false, shown);
        const std::string name = discover::build_name(one.build), size = models_view::gb_text(fit.bytes);
        const bool on = one.build.file == chosen;
        auto* line = row(gap);
        line->append(*round_mark(on));
        line->append(*cell(name, name_room, {"mp-mono", "mp-strong"}));
        // Where there is no room at the end, what is here says it where the tag stands.
        const bool instead = one.tag.empty() && (narrow || two);
        line->append(*cell(instead ? fit.here : one.tag, tag_room, {"mp-small-text", "mp-strong", one.tag == "Best alone" ? "mp-accent" : one.best() || instead ? "mp-good" : "mp-muted"}));
        line->append(*cell(size, size_room, {}, 1));
        std::string said = name + (one.tag.empty() ? "" : ". " + one.tag) + ". " + size + ". " + fit.word().text;
        Gtk::Label* says = fit_word(fit, now_room);
        line->append(*says);
        if (two) {
            const discover::Fit then = state.fit(model, &one.build, nullptr, false, true);
            Gtk::Label* later = fit_word(then, now_room);
            later->set_hexpand(true);
            line->append(*later);
            said += ". With nothing else open: " + then.word().text;
        } else {
            says->set_hexpand(true);
            if (!narrow) line->append(*label(fit.here, {"mp-good"}));
        }
        if (!fit.here.empty()) said += ". " + fit.here;
        auto* button = Gtk::make_managed<Gtk::Button>();
        button->set_child(*line);
        button->add_css_class("dp-build");
        if (on) button->add_css_class("dp-chosen");
        button->set_size_request(-1, height);
        button->set_name("build|" + model.id + "|" + one.build.file);
        button->set_tooltip_text(fs::path(one.build.file).filename().string());
        accessible(*button, said + (on ? ". Chosen" : ""));
        button->signal_clicked().connect([pick, build = one.build] { soon([pick, build] { pick(build); }); });
        list->append(*button);
    }
    return list;
}

Gtk::Box* builds_reading(DiscoverState& state, const std::string& id, int height) {
    auto* list = column(0);
    for (const int name : {66, 72, 50, 60, 44}) {
        auto* line = row(14, {"dp-build-heads"});
        line->set_size_request(-1, height);
        line->append(*quiet(17, 17));
        for (const auto& [width, room] : {std::pair(name, 90), std::pair(52, 78), std::pair(54, 60), std::pair(96, 96)}) {
            auto* place = row(0);
            place->set_size_request(room, -1);
            place->append(*quiet(width));
            line->append(*place);
        }
        list->append(*line);
    }
    auto* foot = row(11, {"dp-build-heads"});
    foot->set_margin_top(10);
    foot->set_margin_bottom(4);
    foot->append(*busy());
    Gtk::Label* said = wrapped(std::string("Reading the builds on Hugging Face.") + (state.slowly(id) ? " This is slower than usual, Mason keeps going." : ""), {"mp-muted", "dp-13"});
    said->set_hexpand(true);
    foot->append(*said);
    list->append(*foot);
    return list;
}

Gtk::Box* builds_unread(DiscoverState& state, const std::string& id, bool page) {
    auto* all = column(14);
    auto* again = Gtk::make_managed<Gtk::Button>();
    auto* face = row(9);
    auto* icon = Gtk::make_managed<Gtk::Image>();
    icon->set_from_icon_name("view-refresh-symbolic");
    face->append(*icon);
    face->append(*label("Try again"));
    again->set_child(*face);
    again->add_css_class("dp-act");
    again->add_css_class("suggested-action");
    again->set_valign(Gtk::Align::CENTER);
    again->set_name("read-builds|" + id);
    accessible(*again, "Try to read the builds again");
    again->signal_clicked().connect([&state, id] { soon([&state, id] { state.read_model(id); }); });
    all->append(*trouble("Mason couldn’t read the builds", "Hugging Face didn’t answer. There are probably builds, Mason just hasn’t seen them yet.", *again));
    if (page) all->append(*wrapped("Mason also tries again by itself the next time you open this page.", {"mp-note"}));
    return all;
}

Gtk::Box* open_lines(const std::string& apps, const std::string& answer) {
    auto* all = column(5);
    if (!apps.empty()) all->append(*wrapped(apps, {"mp-note"}));
    auto* line = row(9);
    line->append(*ring());
    line->append(*label("With nothing else open:", {"mp-muted", "dp-13"}));
    Gtk::Label* says = clipped(answer, {"dp-13b"});
    says->set_hexpand(true);
    line->append(*says);
    all->append(*line);
    return all;
}

Gtk::Widget* DiscoverPage::no_build() const {
    auto* all = column(8);
    all->append(*heading("No build to run yet", "dp-17"));
    all->append(*prose("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", 0, {"mp-muted", "dp-13"}));
    return all;
}

Gtk::Widget* DiscoverPage::builds_card(const discover::Model& model, const discover::Fit& fit, const std::string& asked) {
    const bool reading = state_.reading_model(asked);
    auto* card = column(12, {"dp-panel"});
    if (!model.unread && !fit.build) {
        card->append(*no_build());
        return card;
    }
    auto* top = row(12);
    top->append(*heading("Choose a build", "dp-17"));
    Gtk::Label* hint = text(room_ == 0 ? "" : "Bigger files give sharper answers", {"mp-muted", "dp-13"});
    hint->set_hexpand(true);
    hint->set_xalign(1);
    top->append(*hint);
    card->append(*top);
    if (model.unread) {
        Gtk::Box* builds = reading ? builds_reading(state_, asked, 44) : builds_unread(state_, asked);
        if (reading) builds->add_css_class("dp-builds");
        card->append(*builds);
        return card;
    }
    const bool all = state_.all_builds(model.id);
    Gtk::Box* list = build_list(state_, model, fit.build->file, all, 44, [this, id = model.id](const HubBuild& build) {
        if (const discover::Model* now = state_.model_of(id)) state_.pick(*now, build);
    }, narrow_ ? BuildsIn::Narrow : BuildsIn::Page);
    list->add_css_class("dp-builds");
    size_t shown = 0;
    for (Gtk::Widget* child = list->get_first_child(); child; child = child->get_next_sibling()) shown += dynamic_cast<Gtk::Button*>(child) != nullptr;
    const size_t count = discover::runnable(model.build).size();
    card->append(*list);
    auto* foot = box(room_ == 0 ? Gtk::Orientation::VERTICAL : Gtk::Orientation::HORIZONTAL, room_ == 0 ? 8 : 16);
    if (shown < count || (all && count > 5)) {
        foot->append(*strong_link(all ? "Show fewer" : "Show all " + std::to_string(count) + " builds", [this, id = model.id] { state_.show_all_builds(id, !state_.all_builds(id)); }, model.id));
    }
    // Files that are only here come from no repository.
    Gtk::Label* from = prose(model.build_maker().empty() ? "" : discover::how_known(state_.maker_name(model.build_maker()), state_.known(model, *fit.build), fit.checking), 0, {"mp-note"});
    from->set_hexpand(true);
    from->set_xalign(room_ == 0 || !foot->get_first_child() ? 0 : 1);
    from->set_valign(Gtk::Align::CENTER);
    foot->append(*from);
    card->append(*foot);
    return card;
}

// ---- how the chosen build does here --------------------------------------------------------------------------------

std::optional<model_card::Card> DiscoverPage::card_of(const discover::Model& model, const discover::Fit& fit) {
    if (!fit.build) return std::nullopt;
    const discover::Pc& pc = state_.shown_pc();
    // A file that is here says more of itself than its header on Hugging Face.
    const LocalModel* file = fit.here.empty() ? nullptr : state_.file_here(model, fit);
    if (file) {
        if (const auto own = controller_.profiles.find(file->path); own != controller_.profiles.end() && !own->second.unreadable) {
            const model_card::Room room = controller_.room_of(pc.room, *file);
            return discover::card_of(discover::with_files(model, {file}), fit, pc, controller_.profile_under(*file, {}, room.memory), controller_.runtime_path);
        }
    }
    return discover::card_of(model, fit, pc, state_.known(model, *fit.build), controller_.runtime_path);
}

Gtk::Widget* DiscoverPage::fit_reading(bool whole) const {
    auto* all = column(whole ? 13 : 10);
    all->append(*label("Working out the fit", {"mp-muted", "dp-13b"}));
    all->append(*quiet(220, whole ? 34 : 26));
    auto* lines = column(10);
    for (const int width : {278, 314, 296}) lines->append(*quiet(width));
    all->append(*lines);
    all->append(*quiet(-1, 10));
    return all;
}

Gtk::Widget* DiscoverPage::fit_words(const discover::Model& model, const discover::Fit& fit, bool whole) {
    if (fit.checking) return fit_reading(whole);
    auto* block = column(whole ? 14 : 10);
    const discover::Fit best = state_.best_fit(model);
    const bool own = best.build && fit.build && best.build->file == fit.build->file, alone = state_.alone();
    // For the best fit another build may be it in the other room.
    const std::optional<discover::Fit> other = own ? state_.other_fit(model, nullptr, true) : state_.other_fit(model, &*fit.build);
    const auto called = [&](const std::string& name) { return other ? model_card::when(name, alone) : name; };
    if (fit.place == discover::Place::NeedsEngine) block->append(*prose("Your llama.cpp doesn’t know this model yet. Update it on the Engine page.", 0, {"mp-tight", "dp-13"}));
    auto* head = column(whole ? 4 : 2);
    block->append(*head);
    if (const std::optional<model_card::Card> card = card_of(model, fit)) {
        const bool too_big = card->label_tone == Tone::Over;
        head->append(*label(too_big || own ? called(card->label) : "Your choice", {too_big ? "mp-over" : "mp-accent", "dp-13b"}));
        head->append(*heading(card->headline, whole ? "dp-38" : "dp-28"));
        if (whole || too_big) {
            auto* lines = column(6);
            lines->set_margin_top(6);
            for (const model_card::Line& line : card->lines) {
                auto* one = row(10);
                one->append(*tick(line.tone == Tone::Good ? "object-select-symbolic" : line.tone == Tone::Muted ? "dialog-information-symbolic" : "dialog-warning-symbolic", tone_class(line.tone)));
                one->append(*prose(line.text, 0, {"dp-13"}));
                one->get_last_child()->set_hexpand(true);
                lines->append(*one);
            }
            head->append(*lines);
        } else {
            // The coding line is left out: the headline and the list say as much. That the model was squeezed too far stays.
            if (card->lines.front().text == kSqueezedTooFar) head->append(*prose(kSqueezedTooFar, 0, {"dp-13", tone_class(Tone::Tight)}));
            std::string said;
            for (size_t i = card->lines.size() > 2 ? 1 : 0; i < card->lines.size(); i++) said += (said.empty() ? "" : ". ") + card->lines[i].text;
            head->append(*prose(said, 0, {"dp-13"}));
        }
        std::vector<SegmentBar::Part> parts;
        std::string shares;
        for (const model_card::Segment& segment : card->segments) {
            using Kind = model_card::Segment::Kind;
            SegmentBar::Part part{segment.share, "", segment.kind == Kind::Loaded ? 0.2 : 0.32};
            if (segment.kind == Kind::Model) part = {segment.share, "accent_bg_color", 1.0};
            else if (segment.kind == Kind::Context) part = {segment.share, "accent_bg_color", 0.35};
            parts.push_back(part);
            shares += (shares.empty() ? "" : ", ") + (segment.kind == Kind::OtherApps ? "Other apps" : segment.text);
        }
        if (!parts.empty()) {
            auto* bar = Gtk::make_managed<SegmentBar>(10);
            bar->set_parts(parts);
            accessible(*bar, "How the memory is shared: " + shares);
            block->append(*bar);
        }
    } else {
        // Until the file's header is read, only what its size says.
        if (const std::string text = discover::label_of(fit, own); !text.empty()) head->append(*label(own ? called(text) : text, {own && fit.place == discover::Place::TooBig ? "mp-over" : "mp-accent", "dp-13b"}));
        head->append(*prose(fit.line().text, 2, {whole ? "dp-34" : "dp-28"}));
        head->append(*prose(model.build && model.build->gated ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", 0, {"mp-muted", "dp-13"}));
    }
    if (!other) return block;
    const bool same = !other->build || !fit.build || other->build->file == fit.build->file;
    const std::string answer = (same ? "" : discover::build_name(*other->build) + ", ") + other->word().text;
    if (alone) block->append(*prose("Right now: " + answer, 0, {"mp-muted", "dp-13"}));
    else block->append(*open_lines(least_used::apps_line(state_.pc().room, state_.open_pc()->room), answer));
    return block;
}

Gtk::Widget* DiscoverPage::fit_card(const discover::Model& model, const discover::Fit& fit, const std::string& asked) {
    auto* card = panel(14);
    if (model.unread && state_.reading_model(asked)) {
        card->append(*fit_reading(true));
        Gtk::Button* wait = act("Get", [] {}, false, "folder-download-symbolic");
        wait->set_size_request(-1, 38);
        wait->set_sensitive(false);
        card->append(*wait);
        return card;
    }
    if (model.unread) {
        auto* words = column(5);
        words->append(*label("Fit for this computer", {"mp-muted", "dp-13b"}));
        words->append(*heading("Not known yet", "dp-30"));
        words->append(*prose("Mason works this out as soon as it has read the builds.", 0, {"mp-muted", "dp-13"}));
        card->append(*words);
        return card;
    }
    card->append(*fit_words(model, fit, true));
    if (const LocalModel* file = fit.here.empty() ? nullptr : state_.file_here(model, fit)) {
        if (Gtk::Widget* newer = newer_line(controller_, *file, [this] { links_.show("files"); })) card->append(*newer);
    }
    if (Gtk::Widget* get = get_part(model, fit, true)) card->append(*get);
    if (const discover::Fit best = state_.best_fit(model); best.build && fit.build && best.build->file != fit.build->file) {
        card->append(*strong_link("Back to the best fit", [this, id = model.id] {
            const discover::Model* now = state_.model_of(id);
            if (!now) return;
            if (const discover::Fit again = state_.best_fit(state_.with_here(*now)); again.build) state_.pick(*now, *again.build);
        }, model.id));
    }
    return card;
}

// ---- the model's page ----------------------------------------------------------------------------------------------

namespace {
/// "‹ Discover", or the page before this one.
std::string back_words(DiscoverState& state) {
    const DiscoverState::Spot* before = state.before();
    if (!before) return "Discover";
    switch (before->step) {
        case Step::Model:
            if (const discover::Model* model = state.model_of(before->id)) return discover::title(model->id);
            break;
        case Step::Made: return made_title(before->kind);
        default: break;
    }
    return "Discover";
}
Gtk::Button* back_link(DiscoverState& state) {
    const std::string words = back_words(state);
    auto* link = Gtk::make_managed<Gtk::Button>();
    auto* face = row(8);
    auto* arrow = Gtk::make_managed<Gtk::Image>();
    arrow->set_from_icon_name("go-previous-symbolic");
    face->append(*arrow);
    face->append(*label(words));
    link->set_child(*face);
    link->add_css_class("dp-back");
    link->set_halign(Gtk::Align::START);
    link->set_name("back");
    accessible(*link, "Back to " + words);
    link->signal_clicked().connect([&state] { soon([&state] { state.back(); }); });
    return link;
}
}  // namespace

void DiscoverPage::open_on_hub(const std::string& id) {
    static const rx::regex shaped(R"(^[\w.-]+/[\w.-]+$)");
    if (rx::regex_match(id, shaped)) open_uri(*this, "https://huggingface.co/" + id);
}

void DiscoverPage::fill_model(Gtk::Box& page, const std::string& id) {
    page.append(*back_link(state_));
    const discover::Model* listed = state_.model_of(id);
    if (!listed && state_.missing(id)) {
        auto* sorry = panel(8);
        sorry->append(*heading("Mason couldn’t find that model", "dp-17"));
        sorry->append(*prose(id + " isn’t on Hugging Face.", 0, {"mp-muted", "dp-13"}));
        auto* again = act("Try again", [this, id] { state_.read_model(id); }, true, "", id);
        again->set_halign(Gtk::Align::START);
        again->set_margin_top(6);
        sorry->append(*again);
        page.append(*sorry);
        return;
    }
    // The page has its shape from the start: a model that isn't read yet has its name and maker, and quiet parts for the rest.
    discover::Model model;
    if (listed) {
        model = state_.with_here(*listed);
    } else {
        model.id = id;
        model.unread = model.missed = true;
    }
    const bool known = !model.architecture.empty() || model.downloads > 0 || !model.missed, wide = room_ == 2;
    const bool reading = state_.reading_model(id);
    const discover::Fit fit = state_.picked_fit(model);
    auto* title = column(4);
    title->set_hexpand(true);
    title->set_valign(Gtk::Align::CENTER);
    title->append(*heading(discover::title(model.id), wide ? "dp-32" : "dp-24"));
    title->append(*text(known ? about(model, true, true) : state_.maker_name(model.maker()), {"mp-muted", "dp-13"}));
    if (Gtk::Widget* can = abilities(model)) title->append(*can);
    auto* top = row(wide ? 20 : 16);
    top->append(*maker_logo(state_, model.maker(), wide ? 72 : 52));
    top->append(*title);
    page.append(*top);

    Gtk::Widget* builds = builds_card(model, fit, id);
    Gtk::Widget* result = model.unread || fit.build ? fit_card(model, fit, id) : nullptr;
    Gtk::Widget* words = nullptr;
    if (!model.words.empty() || !model.missed) {
        auto* card = panel(10);
        card->append(*heading("From " + state_.maker_name(model.maker()), "dp-17"));
        card->append(*prose(model.words.empty() ? "Its page has no description." : model.words, 0, {"dp-13"}));
        card->append(*strong_link("Read the full card on Hugging Face", [this, id = model.id] { open_on_hub(id); }, model.id));
        words = card;
    } else if (reading) {
        auto* card = panel(12);
        card->append(*heading("From " + state_.maker_name(model.maker()), "dp-17"));
        for (const int width : {-1, -1, 240}) card->append(*quiet(width));
        words = card;
    }
    Gtk::Widget* scores = known ? score_card(model, fit) : nullptr;
    std::vector<Gtk::Widget*> small;
    if (Gtk::Widget* made = made_card(model)) small.push_back(made);
    if (const discover::Day* day = known ? state_.known_day() : nullptr) {
        if (const auto alike = discover::alike({model, state_.fit(model)}, state_.day_hits(), *day); !alike.empty()) small.push_back(alike_card(alike));
        else if (model.unread && reading) small.push_back(quiet_alike());
    }
    Gtk::Widget* under = small.empty() ? nullptr : even(room_ == 0 ? 1 : static_cast<int>(small.size()), 16, small);
    const auto side = [](std::initializer_list<Gtk::Widget*> parts) {
        auto* all = column(16);
        all->set_valign(Gtk::Align::START);
        for (Gtk::Widget* part : parts) {
            if (part) all->append(*part);
        }
        return all;
    };
    if (wide) page.append(*shares(16, {{side({builds, words}), 6}, {side({result, scores, under}), 5}}));
    else page.append(*side({builds, result, words, scores, under}));
}

Gtk::Widget* DiscoverPage::score_card(const discover::Model& model, const discover::Fit& fit) {
    const discover::Day* day = state_.known_day();
    auto* card = panel(13);
    card->append(*heading("How it scores", "dp-17"));
    const std::vector<discover::Score> scores = discover::shown(model, day ? day->coding_key : "");
    for (const discover::Score& score : scores) {
        const std::string name = discover::score_name(score, day), value = discover::score_text(score.value);
        auto* line = row(12);
        line->append(*shares(12, {{text(name, {"mp-strong", "dp-13"}), 7}, {meter(score.value / std::max(100.0, score.value)), 10}}));
        auto* number = label(value, {"mp-strong", "dp-13"});
        number->set_size_request(40, -1);
        number->set_xalign(1);
        line->append(*number);
        line->set_tooltip_text(name + (score.notes.empty() ? "" : ". " + score.notes));
        accessible(*line, name + " " + value);
        card->append(*line);
    }
    card->append(*prose(discover::reported_by(scores, state_.maker_name(model.maker())), 0, {"mp-note"}));

    // What it has done here, once its file is on this computer.
    if (const LocalModel* file = state_.file_here(model, fit)) {
        const std::optional<ModelRecord> record = records::find(abilities::key_of_file(file->path), controller_.home());
        auto* own = column(2);
        own->append(*heading("On your computer", "mp-strong"));
        own->append(*prose(records::here(record ? &*record : nullptr), 0, {"mp-muted", "dp-13"}));
        card->append(*divider());
        card->append(*own);
    }
    return card;
}

Gtk::Widget* DiscoverPage::made_card(const discover::Model& model) {
    struct Kind {
        int count;
        const char *kind, *one, *many;
    };
    const Kind kinds[] = {{model.builds, "quantized", "other build", "other builds"}, {model.fine_tunes, "finetune", "fine-tune", "fine-tunes"},
                          {model.add_ons, "adapter", "add-on", "add-ons"}, {model.speed_helpers, "drafter", "speed helper", "speed helpers"}};
    if (std::all_of(std::begin(kinds), std::end(kinds), [](const Kind& kind) { return kind.count <= 0; })) return nullptr;
    auto* card = panel(10);
    card->append(*heading("Made from it", "dp-17"));
    auto* list = column(0);
    // The words stand under each other, whatever the numbers are.
    int width = 32;
    for (const Kind& kind : kinds) {
        int own = 0;
        for (const char c : discover::whole(kind.count)) own += c == ',' ? 5 : 11;
        width = std::max(width, own);
    }
    for (const Kind& kind : kinds) {
        if (kind.count <= 0) continue;
        const std::string number = discover::whole(kind.count), what = kind.count == 1 ? kind.one : kind.many;
        auto* line = row(12);
        Gtk::Label* figure = label(number, {"dp-16"});
        figure->set_size_request(width, -1);
        line->append(*figure);
        auto* words = prose(what, 2, {"dp-13"});
        words->set_valign(Gtk::Align::CENTER);
        words->set_hexpand(true);
        line->append(*words);
        auto* next = Gtk::make_managed<Gtk::Image>();
        next->set_from_icon_name("go-next-symbolic");
        next->add_css_class("mp-muted");
        line->append(*next);
        Gtk::Button* one = tile(*line, number + " " + what, [this, id = model.id, what = std::string(kind.kind)] { state_.go({Step::Made, id, what}); }, "dp-row", false, std::string(kind.kind) + "|" + model.id);
        one->set_size_request(-1, 37);
        list->append(*one);
    }
    card->append(*list);
    return card;
}

Gtk::Widget* DiscoverPage::alike_card(const std::vector<std::pair<Hit, std::string>>& alike) {
    auto* card = panel(10);
    card->append(*heading("If you like this", "dp-17"));
    auto* list = column(0);
    for (const auto& [hit, differs] : alike) {
        const std::string name = discover::title(hit.model.id);
        auto* line = row(11);
        line->append(*maker_logo(state_, hit.model.maker(), 32));
        auto* words = column(0);
        words->set_hexpand(true);
        words->set_valign(Gtk::Align::CENTER);
        words->append(*text(name, {"mp-strong"}));
        words->append(*prose(differs, 2, {"mp-note"}));
        line->append(*words);
        Gtk::Button* one = tile(*line, name + ". " + differs, [this, id = hit.model.id] { open(id); }, "dp-row", false, "alike|" + hit.model.id);
        one->set_size_request(-1, 49);
        list->append(*one);
    }
    card->append(*list);
    return card;
}

/// Its place while the builds are read: what is like a model depends on how it fits.
Gtk::Widget* DiscoverPage::quiet_alike() const {
    auto* card = panel(10);
    card->append(*heading("If you like this", "dp-17"));
    auto* list = column(0);
    for (int i = 0; i < 3; i++) {
        auto* line = row(11);
        line->set_size_request(-1, 49);
        line->append(*quiet(32, 32));
        auto* words = column(7);
        words->set_valign(Gtk::Align::CENTER);
        words->append(*quiet(92));
        words->append(*quiet(120, 10));
        line->append(*words);
        list->append(*line);
    }
    card->append(*list);
    return card;
}

// ---- what was made from it -----------------------------------------------------------------------------------------

void DiscoverPage::fill_made(Gtk::Box& page, const DiscoverState::Spot& spot) {
    page.append(*back_link(state_));
    page.append(*heading(std::string(made_title(spot.kind)) + " of " + discover::title(spot.id), "dp-24"));
    const bool builds = spot.kind == "quantized", tunes = spot.kind == "finetune";
    page.append(*prose(builds ? "The same model packed smaller. Open one to pick its files." : tunes ? "The same model trained further by others." :
                       spot.kind == "adapter" ? "Small files that change how the model answers. They open on Hugging Face." : "Small models that help this one answer faster. They open on Hugging Face.", 0, {"mp-muted", "dp-13"}));
    if (!state_.made()) {
        page.append(*label("Reading the list on Hugging Face…", {"mp-muted", "dp-13"}));
        return;
    }
    if (state_.made()->empty()) {
        auto* line = row(12);
        line->append(*label(state_.made_problem(), {"mp-tight", "dp-13"}));
        line->append(*strong_link("Try again", [this, spot] {
            state_.read_made(spot);
            state_.changed.emit();
        }, spot.kind + "|" + spot.id));
        page.append(*line);
        return;
    }
    auto* list = column(0, {"mp-card"});
    list->add_css_class("dp-up");
    for (const discover::Reader::Made& made : *state_.made()) {
        const size_t slash = made.id.find('/');
        const std::string owner = made.id.substr(0, slash), repo = made.id.substr(slash + 1), downloads = discover::count(made.downloads) + " downloads";
        const bool outside = !(builds && made.gguf) && !tunes;
        auto* line = row(14);
        auto* name = text(replace_all(replace_all(repo, "-", " "), "_", " "), {"mp-strong"});
        name->set_hexpand(true);
        line->append(*name);
        if (room_ > 0) {
            auto* maker = text(state_.maker_name(owner), {"mp-muted"});
            maker->set_size_request(180, -1);
            line->append(*maker);
        }
        auto* count = label(downloads, {"mp-note"});
        count->set_size_request(130, -1);
        count->set_xalign(1);
        line->append(*count);
        auto* next = Gtk::make_managed<Gtk::Image>();
        next->set_from_icon_name(outside ? "external-link-symbolic" : "go-next-symbolic");
        next->add_css_class("mp-muted");
        line->append(*next);
        Gtk::Button* one = tile(*line, repo + " by " + state_.maker_name(owner) + ". " + downloads + (outside ? ". Opens Hugging Face" : ""), [this, spot, id = made.id, outside, builds] {
            if (outside) open_on_hub(id);
            else if (builds) state_.open_build(spot.id, id, [this](const std::string& why) { links_.tell("Discover", why); });
            else state_.go({Step::Model, id});
        }, "mp-list-row", false, spot.kind + "|" + made.id);
        one->set_size_request(-1, 44);
        one->set_margin_start(8);
        one->set_margin_end(8);
        list->append(*one);
    }
    list->get_first_child()->set_margin_top(8);
    list->get_last_child()->set_margin_bottom(8);
    page.append(*list);
}

}  // namespace mason::app
