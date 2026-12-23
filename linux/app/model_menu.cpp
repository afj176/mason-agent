// The model in use as every screen shows it (docs/design/models-page.md): one shared state in the controller, and the
// title bar's list, the Thinking button and the "can't read images" card as views of it.
#include "model_menu.hpp"

#include "discover_page.hpp"
#include "models_parts.hpp"
#include "style.hpp"

namespace mason::app {

using namespace parts;

namespace {

/// Runs soon, after the click that asked for it is over: the widget clicked may be drawn again by it.
void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

}  // namespace

// ---- rows ----------------------------------------------------------------------------------------------------------

Gtk::Button* model_row(const ModelRow& row, int height, int fit_width, std::function<void()> picked) {
    auto* line = parts::row(12);
    auto* names = parts::row(8);
    names->set_hexpand(true);
    names->append(*clipped(row.name, {"mp-strong"}));
    if (!row.quant.empty()) names->append(*label(row.quant, {"mp-mono", "mp-muted"}));
    if (!row.status.empty()) names->append(*label(row.status, {"mp-small-text", row.status == "In use" ? "mp-good" : "mp-muted"}));
    line->append(*names);
    auto* fit = parts::row(8);
    fit->set_size_request(fit_width, -1);
    auto* dot = Gtk::make_managed<Gtk::Box>();
    dot->add_css_class("mp-dot");
    dot->add_css_class(tone_class(row.tone));
    dot->set_valign(Gtk::Align::CENTER);
    fit->append(*dot);
    fit->append(*label(row.fit, {"mp-muted"}));
    line->append(*fit);
    if (!row.size.empty()) {
        auto* size = label(row.size, {"mp-muted"});
        size->set_size_request(58, -1);
        size->set_xalign(1);
        line->append(*size);
    }
    auto* button = Gtk::make_managed<Gtk::Button>();
    button->set_child(*line);
    button->add_css_class("mp-list-row");
    if (row.chosen) button->add_css_class("mp-chosen");
    button->set_size_request(-1, height);
    button->signal_clicked().connect([picked = std::move(picked)] { soon(picked); });
    accessible(*button, join(std::vector<std::string>{row.name, row.quant, row.status, row.fit, row.size}, " "));
    return button;
}

ModelRow row_for(const Controller& controller, const LocalModel& model, const model_card::Room& room) {
    ModelRow row;
    const auto profile = controller.profiles.find(model.path);
    row.name = model_card::display_name(model);
    row.quant = model_card::quant(model, profile == controller.profiles.end() ? nullptr : &profile->second);
    if (const model_card::Loaded* loaded = room.find(model.path)) row.status = loaded->in_use ? "In use" : "Loaded";
    else if (controller.starting_path == model.path) row.status = "Loading";
    else if (controller.waiting_path() == model.path) row.status = "Loads next";
    if (controller.pick_state(model.path).kind != Controller::PickState::Kind::Selectable) {
        row.fit = "Needs a newer llama.cpp";
        row.tone = Tone::Tight;
    } else {
        const model_card::Room own = controller.room_of(room, model);
        const model_card::Fits fits = model_card::fits(controller.profile_under(model, {}, own.memory), own.free_for(model.path));
        row.fit = fits.text;
        row.tone = fits.tone;
        row.context = fits.context;
    }
    row.size = models_view::gb_text(static_cast<double>(model.bytes));
    return row;
}

// ---- a menu of choices ---------------------------------------------------------------------------------------------

ChoiceButton::ChoiceButton() {
    auto* content = parts::row(8);
    text_.set_xalign(0);
    text_.set_hexpand(true);
    content->append(text_);
    auto* arrow = Gtk::make_managed<Gtk::Image>();
    arrow->set_from_icon_name("pan-down-symbolic");
    arrow->add_css_class("mp-muted");
    content->append(*arrow);
    set_child(*content);
    menu_.set_has_arrow(false);
    menu_.add_css_class("mp-menu");
    menu_.set_child(list_);
    menu_.set_halign(Gtk::Align::START);
    set_popover(menu_);
}

void ChoiceButton::fill(const std::vector<Entry>& entries, const std::string& chosen, const std::string& name, const std::string& lead) {
    std::string print = chosen + "|" + lead;
    for (const Entry& entry : entries) print += "|" + entry.key + entry.hint;
    if (print == shown_) return;
    shown_ = print;
    clear(list_);
    for (const Entry& entry : entries) {
        const bool on = entry.key == chosen;
        if (on) {
            text_.set_text(lead + entry.label);
            accessible(*this, name + ": " + entry.label);
        }
        auto* line = parts::row(10);
        auto* words = column(1);
        words->set_hexpand(true);
        words->append(*label(entry.label, {"mp-strong"}));
        words->append(*label(entry.hint, {"mp-small-text", "mp-muted"}));
        line->append(*words);
        auto* tick = Gtk::make_managed<Gtk::Image>();
        tick->set_from_icon_name("object-select-symbolic");
        tick->add_css_class("mp-accent");
        tick->set_opacity(on ? 1 : 0);
        line->append(*tick);
        auto* item = Gtk::make_managed<Gtk::Button>();
        item->set_child(*line);
        item->add_css_class("mp-menu-row");
        if (on) item->add_css_class("mp-chosen");
        accessible(*item, entry.label + (on ? ", chosen. " : ". ") + entry.hint);
        item->signal_clicked().connect([this, key = entry.key] {
            menu_.popdown();
            soon([this, key] { picked.emit(key); });
        });
        list_.append(*item);
    }
}

// ---- Thinking ------------------------------------------------------------------------------------------------------

ThinkingButton::ThinkingButton(Controller& controller, bool in_chat) : controller_(controller), in_chat_(in_chat) {
    add_css_class("composer-chip");
    add_css_class("thinking-chip");
    set_menu_width(318);
    set_direction(Gtk::ArrowType::UP);
    set_valign(Gtk::Align::CENTER);
    picked.connect([this](const std::string& level) { controller_.set_thinking(level, in_chat_); });
    refresh();
}

void ThinkingButton::refresh() {
    // Thinking belongs to the conversation; without a model that thinks there is nothing to choose.
    set_visible(!folded_ && controller_.model_thinks());
    set_sensitive(in_chat_ ? !controller_.answering_here() : !controller_.running);
    std::vector<Entry> entries;
    for (const thinking::Choice& choice : thinking::choices()) entries.push_back({choice.key, choice.label, in_chat_ ? choice.chat : choice.code});
    const std::string level = controller_.thinking(in_chat_);
    fill(entries, level.empty() ? "auto" : level, "Thinking", "Thinking: ");
}

void ThinkingButton::set_folded(bool folded) {
    folded_ = folded;
    refresh();
}

// ---- the title bar's list ------------------------------------------------------------------------------------------

ModelMenu::ModelMenu(Controller& controller) : controller_(controller) {
    set_has_arrow(false);
    set_halign(Gtk::Align::END);
    set_offset(0, 5);
    add_css_class("mp-menu");
    auto* body = column(0);
    body->set_size_request(424, -1);
    auto* head = parts::row(8);
    head->set_margin_start(12);
    head->set_margin_end(12);
    head->set_margin_top(4);
    head->set_margin_bottom(8);
    auto* title = label("Model", {"mp-h2"});
    title->set_hexpand(true);
    head->append(*title);
    head->append(*label("Chat and code both use this one", {"mp-note"}));
    body->append(*head);
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    scroll->set_propagate_natural_height(true);
    scroll->set_max_content_height(440);
    scroll->set_child(rows_);
    body->append(*scroll);
    news_.add_css_class("dp-new");
    news_.set_margin_top(6);
    news_.set_visible(false);
    body->append(news_);
    auto* foot = column(10, {"mp-menu-foot"});
    note_.set_xalign(0);
    note_.add_css_class("mp-small-text");
    note_.add_css_class("mp-muted");
    foot->append(note_);
    auto* links = parts::row(8);
    auto* find = link("Discover models", [this] {
        popdown();
        soon([this] { controller_.discover_requested.emit(); });
    });
    find->add_css_class("mp-link-13");
    links->append(*find);
    links->append(*spacer());
    auto* open = link("Open Models", [this] {
        popdown();
        soon([this] { controller_.models_requested.emit(); });
    });
    open->add_css_class("mp-link-13");
    links->append(*open);
    foot->append(*links);
    body->append(*foot);
    set_child(*body);
    signal_show().connect([this] {
        controller_.read_memory_now();
        refresh();
    });
    controller_.memory_changed.connect([this] {
        if (get_mapped()) refresh();
    });
    controller_.discover_state().changed.connect([this] {
        if (get_mapped()) refresh_news();
    });
}

void ModelMenu::refresh_news() {
    DiscoverState& state = controller_.discover_state();
    const std::optional<discover::Hit> hit = state.new_and_fits();
    const std::string print = hit ? hit->model.id + "|" + state.picture(hit->model.maker()) : "";
    news_.set_visible(hit.has_value());
    if (print == news_shown_) return;
    news_shown_ = print;
    clear(news_);
    if (!hit) return;
    const std::string name = discover::title(hit->model.id), why = "Scores higher on code than the one in use";
    auto* line = parts::row(12);
    line->append(*maker_logo(state, hit->model.maker(), 38));
    auto* words = column(1);
    words->set_hexpand(true);
    words->set_valign(Gtk::Align::CENTER);
    words->append(*clipped("New and fits: " + name, {"mp-strong"}));
    words->append(*label(why, {"mp-note"}));
    line->append(*words);
    auto* next = Gtk::make_managed<Gtk::Image>();
    next->set_from_icon_name("go-next-symbolic");
    next->set_pixel_size(12);
    next->add_css_class("mp-muted");
    line->append(*next);
    auto* open = Gtk::make_managed<Gtk::Button>();
    open->set_child(*line);
    open->add_css_class("mp-list-row");
    open->set_hexpand(true);
    open->set_size_request(-1, 60);
    accessible(*open, "New and fits: " + name + ". " + why);
    open->signal_clicked().connect([this, id = hit->model.id] {
        popdown();
        soon([this, id] {
            DiscoverState& state = controller_.discover_state();
            state.put_away(id);
            controller_.discover_requested.emit();
            state.go({DiscoverState::Step::Model, id});
        });
    });
    news_.append(*open);
    auto* cross = Gtk::make_managed<Gtk::Button>();
    cross->set_icon_name("window-close-symbolic");
    cross->add_css_class("dp-icon");
    cross->set_valign(Gtk::Align::CENTER);
    cross->set_margin_end(8);
    accessible(*cross, "Don’t show " + name + " again");
    cross->set_tooltip_text("Don’t show it again");
    cross->signal_clicked().connect([this, id = hit->model.id] { soon([this, id] { controller_.discover_state().put_away(id); }); });
    news_.append(*cross);
}

void ModelMenu::refresh() {
    Controller& c = controller_;
    const model_card::Room room = c.room();
    std::vector<std::pair<ModelRow, LocalModel>> here;
    for (const LocalModel& model : c.local_models) {
        if (!model.startable()) continue;
        ModelRow row = row_for(c, model, room);
        row.size.clear();
        row.chosen = row.status == "In use";
        here.push_back({row, model});
    }
    std::vector<RunningServer> connected;
    for (const RunningServer& server : c.servers) {
        if (!c.loaded().find(server.endpoint)) connected.push_back(server);
    }
    std::string print = c.endpoint ? c.endpoint->url + c.endpoint->model : "";
    for (const auto& [row, model] : here) print += "|" + model.path + row.status + row.fit;
    for (const RunningServer& server : connected) print += "|" + server.endpoint.url + server.endpoint.model;
    note_.set_text(c.loaded().all().size() > 1 ? "Loaded models switch instantly." : c.server() ? "Picking one loads it and stops the other." : "Picking one loads it.");
    refresh_news();
    if (print == shown_) return;
    shown_ = print;
    clear(rows_);
    for (const auto& [row, model] : here) {
        rows_.append(*model_row(row, 42, 104, [this, model = model] {
            popdown();
            controller_.pick_model(model);
        }));
    }
    if (here.empty() && connected.empty()) {
        auto* none = wrapped(c.scanning_models() ? "Looking for models on this computer…" : "No models on this computer yet. Open Models to get one.", {"mp-muted"});
        none->set_margin_start(12);
        none->set_margin_top(6);
        none->set_margin_bottom(10);
        rows_.append(*none);
    }
    if (connected.empty()) return;
    auto* heading = label("Connected", {"mp-small-text", "mp-muted", "mp-strong"});
    heading->set_margin_start(12);
    heading->set_margin_top(8);
    heading->set_margin_bottom(4);
    rows_.append(*heading);
    for (const RunningServer& server : connected) {
        const bool used = c.endpoint && *c.endpoint == server.endpoint;
        ModelRow row{server.endpoint.model, "", used ? "In use" : "", server.name.empty() ? "Local server" : server.name, Tone::Good, "", used};
        rows_.append(*model_row(row, 42, 104, [this, server] {
            popdown();
            controller_.use(server.endpoint, server.endpoint.model);
        }));
    }
}

// ---- a model that can't read images --------------------------------------------------------------------------------

std::string image_card_print(const Controller& controller) {
    const std::optional<model_card::ImageModel> found = controller.image_model();
    return "images|" + controller.running_session + "|" + controller.selection + "|" + controller.starting_path + "|" + controller.endpoint_name + "|" +
           (found ? found->model.path + std::to_string(found->context) : "");
}

Gtk::Widget* image_card(Controller& controller, const ApprovalRequest& request) {
    auto* card = parts::row(16, {"mp-card", "image-card"});
    // As wide as the thread and the message box.
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 720);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 720);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(card->gobj()));
    Gtk::Widget* placed = Glib::wrap(clamp);
    placed->set_margin_start(24);
    placed->set_margin_end(24);
    placed->set_margin_top(8);
    auto* words = column(3);
    words->set_hexpand(true);
    words->set_valign(Gtk::Align::CENTER);
    const bool elsewhere = !controller.running_session.empty() && controller.running_session != controller.selection;
    const std::string about = elsewhere ? " · " + controller.running_title() : "";
    auto buttons = [&] {
        auto* row = parts::row(16);
        row->set_valign(Gtk::Align::CENTER);
        if (elsewhere) row->append(*button("Go to it", [&controller] { soon([&controller] { controller.go_to_running(); }); }));
        return row;
    };
    if (!controller.starting_path.empty()) {
        // The other model is on its way: the request waits for it.
        std::string name = fs::path(controller.starting_path).stem().string();
        for (const LocalModel& model : controller.local_models) {
            if (model.path == controller.starting_path) name = model_card::display_name(model);
        }
        card->append(*pose_picture(pose::loading_model, 48, "loading"));
        words->append(*wrapped("Loading " + name + about, {"mp-strong"}));
        words->append(*wrapped("This request carries on when it's ready.", {"mp-muted"}));
        card->append(*words);
        auto* row = buttons();
        row->append(*button("Cancel", [&controller] { soon([&controller] { controller.cancel_load(); }); }));
        card->append(*row);
        return placed;
    }
    const std::optional<model_card::ImageModel> found = controller.image_model();
    words->append(*wrapped((controller.endpoint_name.empty() ? "This model" : controller.endpoint_name) + " can't read images" + about, {"mp-strong"}));
    words->append(*wrapped(model_card::image_ask(request.detail, found), {"mp-muted"}));
    card->append(*words);
    auto* row = buttons();
    row->append(*button("Keep going without", [&controller] { soon([&controller] { controller.answer_images(false); }); }));
    if (found) row->append(*button("Switch model", [&controller] { soon([&controller] { controller.switch_for_images(); }); }, true));
    else row->append(*button("Open Models", [&controller] { soon([&controller] { controller.models_requested.emit(); }); }, true));
    card->append(*row);
    return placed;
}

}  // namespace mason::app
