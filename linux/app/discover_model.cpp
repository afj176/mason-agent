// One model on Discover and what was made from it (docs/design/discover.md, section 8).

#include "discover_page.hpp"
#include "discover_parts.hpp"
#include "rx.hpp"

namespace mason::app {

using namespace parts;
using Step = DiscoverState::Step;

namespace {

void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

const char* made_title(const std::string& kind) { return kind == "quantized" ? "Builds" : kind == "finetune" ? "Fine-tunes" : kind == "adapter" ? "Add-ons" : "Speed helpers"; }

/// A build's fit in the room of a tile: "64K context", "Slower", "Too big".
models_view::Fact short_fit(const discover::Fit& fit) {
    if (!fit.here.empty()) return {fit.here, Tone::Good};
    if (fit.place == discover::Place::Split) return {"Slower", Tone::Tight};
    if (fit.place == discover::Place::TooBig) return {"Too big", Tone::Over};
    return fit.line();
}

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

// ---- what fits -----------------------------------------------------------------------------------------------------

std::optional<model_card::Card> DiscoverPage::card_of(const discover::Model& model, const discover::Fit& fit) {
    if (!fit.build) return std::nullopt;
    return discover::card_of(model, fit, state_.pc(), state_.known(model, *fit.build), controller_.runtime_path);
}

void DiscoverPage::fill_fit(Gtk::Box& block, const discover::Model& model, const discover::Fit& fit, bool whole) {
    if (!fit.build) {
        block.append(*heading("No build to run yet", whole ? "dp-24" : "dp-20"));
        block.append(*prose("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", 0, {"mp-muted", "dp-13"}));
        return;
    }
    const discover::Fit chosen = state_.best_fit(model);
    const std::vector<HubBuild> builds = discover::runnable(model.build);
    auto steps = chosen.build ? discover::ladder(builds, *chosen.build, chosen.wholly()) : std::vector<std::pair<std::string, HubBuild>>{};
    const auto best = std::find_if(steps.begin(), steps.end(), [](const auto& step) { return step.first == "Best fit" || step.first == "Closest fit"; });
    const bool own = best != steps.end() && best->second.file == fit.build->file;
    if (fit.place == discover::Place::NeedsEngine) block.append(*prose("Your llama.cpp doesn’t know this model yet. Update it on the Engine page.", 0, {"mp-tight", "dp-13"}));
    auto* head = column(whole ? 4 : 2);
    block.append(*head);
    if (const std::optional<model_card::Card> card = card_of(model, fit)) {
        const bool too_big = card->label_tone == Tone::Over;
        head->append(*label(too_big || own ? card->label : "Your choice", {too_big ? "mp-over" : "mp-accent", "mp-strong", "dp-13"}));
        head->append(*heading(card->headline, whole ? "dp-40" : "dp-28"));
        if (whole || too_big) {
            auto* lines = column(6);
            lines->set_margin_top(6);
            for (const model_card::Line& line : card->lines) {
                auto* one = row(10);
                one->append(*tick(line.tone == Tone::Good ? "object-select-symbolic" : line.tone == Tone::Muted ? "dialog-information-symbolic" : "dialog-warning-symbolic", tone_class(line.tone)));
                one->append(*prose(line.text, 0, {"dp-13"}));
                lines->append(*one);
            }
            head->append(*lines);
        } else {
            // The coding line is left out: the headline and the build tiles say as much. That the model was squeezed too far stays.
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
            block.append(*bar);
        }
    } else {
        // Until the file's header is read, only what its size says.
        head->append(*label(own && fit.wholly() ? "Best fit for this computer" : "Your choice", {"mp-accent", "mp-strong", "dp-13"}));
        auto* line = prose(fit.line().text, 2, {whole ? "dp-34" : "dp-28"});
        head->append(*line);
        head->append(*prose(model.build->gated ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", 0, {"mp-muted", "dp-13"}));
    }
    if (builds.size() < 2) return;

    // Pick a build.
    if (std::none_of(steps.begin(), steps.end(), [&](const auto& step) { return step.second.file == fit.build->file; })) {
        steps.push_back({"Your choice", *fit.build});
        std::stable_sort(steps.begin(), steps.end(), [](const auto& a, const auto& b) { return a.second.bytes < b.second.bytes; });
    }
    auto* pick = column(9);
    auto* top = row(12);
    top->append(*heading("Pick a build", "mp-strong"));
    auto* note = text(whole && room_ == 2 ? "Smaller downloads on the left, sharper answers on the right" : "", {"mp-note"});
    note->set_hexpand(true);
    note->set_xalign(1);
    top->append(*note);
    const std::string many = "All " + std::to_string(builds.size()) + " builds";
    auto* link_words = label(many);
    top->append(*menu(*link_words, many, *all_builds(model, builds, fit.build->file), "mp-link"));
    pick->append(*top);
    std::vector<Gtk::Widget*> tiles;
    for (const auto& [name, build] : steps) tiles.push_back(build_tile(model, name, build, build.file == fit.build->file, whole));
    pick->append(*even(room_ == 0 ? 2 : static_cast<int>(tiles.size()), 8, tiles));
    block.append(*pick);
}

Gtk::Widget* DiscoverPage::build_tile(const discover::Model& model, const std::string& name, const HubBuild& build, bool chosen, bool whole) {
    const models_view::Fact says = short_fit(state_.fit(model, &build));
    const std::string size = models_view::gb_text(discover::bytes_of(*model.build, build)), code = discover::build_name(build);
    auto* words = column(3);
    words->set_valign(Gtk::Align::START);
    auto* title = text(name, {"mp-strong"});
    if (name == "Best fit") title->add_css_class("mp-good");
    words->append(*title);
    words->append(*text(size, {"mp-strong"}));
    words->append(*prose(says.text, 2, {"mp-small-text", says.tone == Tone::Good || says.tone == Tone::Muted ? "mp-muted" : tone_class(says.tone)}));
    if (whole) words->append(*text(code, {"mp-mono", "mp-muted"}));
    return tile(*words, name + ". " + size + ". " + says.text + ". " + code, [this, model, build] { state_.pick(model, build); }, "dp-build", chosen);
}

Gtk::Widget* DiscoverPage::all_builds(const discover::Model& model, const std::vector<HubBuild>& builds, const std::string& chosen) {
    auto* list = column(2);
    list->set_size_request(420, -1);
    for (const HubBuild& build : builds) {
        const models_view::Fact fact = state_.fit(model, &build).line();
        const std::string code = discover::build_name(build), size = models_view::gb_text(discover::bytes_of(*model.build, build));
        auto* line = row(10);
        auto* name = label(code, {"mp-mono"});
        name->set_size_request(110, -1);
        line->append(*name);
        auto* bytes = label(size);
        bytes->set_size_request(74, -1);
        line->append(*bytes);
        line->append(*label(fact.text, {"mp-small-text", tone_class(fact.tone)}));
        Gtk::Button* one = tile(*line, code + ". " + size + ". " + fact.text, [this, model, build] { state_.pick(model, build); }, "mp-menu-row");
        if (build.file == chosen) one->add_css_class("mp-chosen");
        one->signal_clicked().connect([one] {
            if (Gtk::Widget* popover = one->get_ancestor(GTK_TYPE_POPOVER)) gtk_popover_popdown(GTK_POPOVER(popover->gobj()));
        });
        list->append(*one);
    }
    return list;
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
    const discover::Model* known = state_.model_of(id);
    if (!known) {
        if (!state_.missing(id)) {
            page.append(*prose("Reading " + id + " on Hugging Face…", 0, {"mp-muted", "dp-13"}));
            return;
        }
        auto* sorry = panel(8);
        sorry->append(*heading("Mason couldn’t find that model", "dp-17"));
        sorry->append(*prose(id + " isn’t on Hugging Face, or it didn’t answer.", 0, {"mp-muted", "dp-13"}));
        auto* again = act("Try again", [this, id] {
            state_.read_model(id);
            state_.changed.emit();
        }, true);
        again->set_halign(Gtk::Align::START);
        again->set_margin_top(6);
        sorry->append(*again);
        page.append(*sorry);
        return;
    }
    const discover::Model model = *known;
    const bool wide = room_ == 2;
    const discover::Fit fit = state_.picked_fit(model);
    auto* title = column(4);
    title->set_hexpand(true);
    title->append(*heading(discover::title(model.id), wide ? "dp-32" : "dp-24"));
    title->append(*text(about(model, true, true), {"mp-muted", "dp-13"}));
    if (Gtk::Widget* can = abilities(model)) title->append(*can);
    auto* buttons = row(16);
    if (Gtk::Button* get = get_or_use(model, fit, true)) {
        get->set_size_request(150, 42);
        buttons->append(*get);
    }
    auto* top = row(wide ? 20 : 16);
    top->append(*maker_logo(state_, model.maker(), wide ? 72 : 52));
    top->append(*title);
    if (wide) {
        top->append(*buttons);
        page.append(*top);
    } else {
        auto* both = column(14);
        both->append(*top);
        both->append(*buttons);
        page.append(*both);
    }

    auto* left = column(16);
    auto* here = panel(14);
    fill_fit(*here, model, fit, true);
    if (fit.build) {
        const char* how = state_.known(model, *fit.build) ? "Worked out from the file on Hugging Face." : model.build->gated ? "" : "Reading the file on Hugging Face…";
        here->append(*prose("From " + state_.maker_name(model.build_maker()) + ". " + how, 0, {"mp-note"}));
    }
    left->append(*here);
    auto* words = panel(10);
    words->append(*heading("From " + state_.maker_name(model.maker()), "dp-17"));
    words->append(*prose(model.words.empty() ? "Its page has no description." : model.words, 0, {"dp-13"}));
    auto* read = link("Read the full card on Hugging Face", [this, id = model.id] { soon([this, id] { open_on_hub(id); }); });
    read->add_css_class("mp-link-13");
    read->set_halign(Gtk::Align::START);
    read->set_name("full-card");
    words->append(*read);
    left->append(*words);

    auto* right = column(16);
    right->append(*score_card(model, fit));
    std::vector<Gtk::Widget*> small;
    if (Gtk::Widget* made = made_card(model)) small.push_back(made);
    if (const discover::Day* day = state_.known_day()) {
        if (const auto alike = discover::alike({model, state_.fit(model)}, state_.day_hits(), *day); !alike.empty()) small.push_back(alike_card(alike));
    }
    if (!small.empty()) right->append(*even(room_ == 0 ? 1 : static_cast<int>(small.size()), 16, small));
    for (Gtk::Widget* part : {static_cast<Gtk::Widget*>(left), static_cast<Gtk::Widget*>(right)}) part->set_valign(Gtk::Align::START);
    if (wide) {
        page.append(*shares(16, {{left, 6}, {right, 5}}));
    } else {
        page.append(*left);
        page.append(*right);
    }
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
    const Kind kinds[] = {{model.builds, "quantized", "build in another size", "builds in other sizes"}, {model.fine_tunes, "finetune", "fine-tune", "fine-tunes"},
                          {model.add_ons, "adapter", "add-on", "add-ons"}, {model.speed_helpers, "drafter", "speed helper", "speed helpers"}};
    if (std::all_of(std::begin(kinds), std::end(kinds), [](const Kind& kind) { return kind.count <= 0; })) return nullptr;
    auto* card = panel(10);
    card->append(*heading("Made from it", "dp-17"));
    auto* list = column(2);
    for (const Kind& kind : kinds) {
        if (kind.count <= 0) continue;
        const std::string number = discover::whole(kind.count), what = kind.count == 1 ? kind.one : kind.many;
        auto* line = row(12);
        line->append(*label(number, {"dp-16"}));
        auto* words = prose(what, 2, {"dp-13"});
        words->set_valign(Gtk::Align::CENTER);
        words->set_hexpand(true);
        line->append(*words);
        auto* next = Gtk::make_managed<Gtk::Image>();
        next->set_from_icon_name("go-next-symbolic");
        next->add_css_class("mp-muted");
        line->append(*next);
        Gtk::Button* one = tile(*line, number + " " + what, [this, id = model.id, what = std::string(kind.kind)] { state_.go({Step::Made, id, what}); }, "dp-row");
        one->set_size_request(-1, 42);
        list->append(*one);
    }
    card->append(*list);
    return card;
}

Gtk::Widget* DiscoverPage::alike_card(const std::vector<std::pair<Hit, std::string>>& alike) {
    auto* card = panel(10);
    card->append(*heading("If you like this", "dp-17"));
    auto* list = column(2);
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
        Gtk::Button* one = tile(*line, name + ". " + differs, [this, model = hit.model] { open(model); }, "dp-row");
        one->set_size_request(-1, 54);
        list->append(*one);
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
        auto* again = link("Try again", [this, spot] {
            soon([this, spot] {
                state_.read_made(spot);
                state_.changed.emit();
            });
        });
        again->add_css_class("mp-link-13");
        again->set_name("Try again");
        line->append(*again);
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
        }, "mp-list-row");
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
