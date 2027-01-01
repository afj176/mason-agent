// Models: the one card (docs/design/models-page.md). Words and numbers come from core/model_card; the state is the
// controller's, shared with the title bar and both message boxes.
#include "models_page.hpp"

#include <cmath>

#include "discover_state.hpp"
#include "least_used.hpp"
#include "models_parts.hpp"
#include "newer_version.hpp"

namespace mason::app {

using namespace parts;
using model_card::Action;

namespace {

void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

// The pages' own styles, over the theme family's colours: they follow light, dark and every family.
const char* const kCss = R"css(
.mp-h2 { font-size: 15px; font-weight: 700; }
.mp-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; }
.mp-model-card { padding: 20px 24px; }
.mp-strong { font-weight: 600; }
.mp-medium { font-weight: 500; }
.mp-note, .mp-small-text { font-size: 12px; }
.mp-note, .mp-muted { color: @mason_muted; }
.mp-notice { padding: 12px 14px; border: 1px solid alpha(@mason_fit_tight, 0.4); border-radius: 8px; background: alpha(@mason_fit_tight, 0.07); }
.mp-notice.mp-new { border-color: alpha(@accent_bg_color, 0.45); background: alpha(@accent_bg_color, 0.1); }
.mp-notice.mp-wide { padding: 17px 24px; border-radius: 12px; }
.mp-panel { padding: 16px 18px 14px 18px; }
.mp-download { padding: 10px 14px; font-size: 13px; }
.mp-foot { padding-top: 12px; border-top: 1px solid @mason_seam; }
.mp-13 { font-size: 13px; }
.mp-state { font-size: 12px; font-weight: 600; color: @mason_muted; }
.mp-mono { font-family: monospace; font-size: 12px; }
.mp-good { color: @mason_fit_good; }
.mp-tight { color: @mason_fit_tight; }
.mp-over { color: @mason_fit_over; }
.mp-accent { color: @accent_color; }
menubutton.mp-name > button { min-height: 36px; padding: 0 10px; border: 1px solid @mason_seam; border-radius: 8px; background: mix(@card_bg_color, @view_fg_color, 0.05); box-shadow: none; }
menubutton.mp-name > button:hover { background: mix(@card_bg_color, @view_fg_color, 0.09); }
menubutton.mp-name { margin-left: -10px; }
menubutton.mp-name > button label { font-size: 24px; font-weight: 700; }
menubutton.mp-build { margin-left: -10px; }
menubutton.mp-build > button { min-height: 30px; padding: 0 12px; border: 1px solid @mason_seam; border-radius: 8px; background: mix(@card_bg_color, @view_fg_color, 0.05); box-shadow: none; font-size: 13px; font-weight: 400; }
menubutton.mp-build > button:hover { background: mix(@card_bg_color, @view_fg_color, 0.09); }
menubutton.mp-build > button:checked { border-color: @accent_color; }
menubutton.mp-build > button .mp-mono { font-size: 13px; }
.mp-tile { padding: 10px 12px; border-radius: 7px; border: 1px solid @mason_seam; background: transparent; box-shadow: none; font-weight: 400; min-height: 0; }
.mp-tile:hover { background: alpha(@view_fg_color, 0.04); }
.mp-tile:checked, .mp-tile.mp-picked { border-color: @accent_bg_color; background: alpha(@accent_bg_color, 0.1); }
.mp-size-label { font-size: 12px; font-weight: 600; color: @accent_color; }
.mp-size-label.mp-over { color: @mason_fit_over; }
.mp-headline { font-size: 36px; font-weight: 600; letter-spacing: -0.5px; }
.mp-model-card button.mp-button { min-height: 34px; }
menubutton.mp-select > button { min-height: 30px; padding: 0 11px; border: 1px solid @mason_seam; border-radius: 6px; background: mix(@card_bg_color, @view_fg_color, 0.05); box-shadow: none; font-weight: 400; font-size: 13px; }
menubutton.mp-select > button:hover { background: mix(@card_bg_color, @view_fg_color, 0.09); }
popover.mp-menu > contents { padding: 12px 8px; border-radius: 12px; background-clip: border-box; border: 1px solid alpha(@view_fg_color, 0.16); }
menubutton.mp-select popover.mp-menu > contents, menubutton.thinking-chip popover.mp-menu > contents { padding: 5px; border-radius: 10px; }
popover.mp-menu.mp-builds > contents { padding: 16px 10px 14px 10px; }
.mp-menu-row { padding: 8px 10px; border-radius: 6px; background: transparent; box-shadow: none; font-weight: 400; min-height: 0; font-size: 13px; }
.mp-list-row { padding: 0 12px; border-radius: 8px; background: transparent; box-shadow: none; font-weight: 400; min-height: 0; font-size: 13px; }
.mp-menu-row:hover, .mp-list-row:hover, .mp-menu-row:focus-visible, .mp-list-row:focus-visible { background: alpha(@view_fg_color, 0.05); }
.mp-chosen, .mp-folder.mp-chosen { background: alpha(@view_fg_color, 0.07); }
.mp-menu-foot { margin: 8px 5px 0 5px; padding: 10px 7px 0 7px; border-top: 1px solid @mason_seam; }
.mp-dot { min-width: 7px; min-height: 7px; border-radius: 4px; background: @mason_muted; }
.mp-dot.mp-good { background: @mason_fit_good; }
.mp-dot.mp-tight, .mp-dot.mp-over { background: @mason_fit_tight; }
entry.mp-find, .mp-find { min-height: 30px; border-radius: 7px; font-size: 13px; }
.mp-hub-row { padding: 2px 0; border-bottom: 1px solid @mason_seam; }
button.mp-button { min-height: 28px; padding: 0 13px; font-size: 13px; font-weight: 400; border-radius: 6px; box-shadow: none; }
button.mp-button:not(.suggested-action):not(.destructive-action) { border: 1px solid @mason_seam; background: mix(@card_bg_color, @view_fg_color, 0.05); }
button.mp-button:not(.suggested-action):not(.destructive-action):hover { background: mix(@card_bg_color, @view_fg_color, 0.1); }
button.mp-button.suggested-action { font-weight: 600; }
menubutton.mp-menu > button { min-height: 34px; padding: 0 13px; font-size: 13px; font-weight: 400; border-radius: 6px; box-shadow: none; border: 1px solid @mason_seam; background: mix(@card_bg_color, @view_fg_color, 0.05); }
menubutton.mp-menu > button:hover { background: mix(@card_bg_color, @view_fg_color, 0.1); }
button.mp-small-button { min-height: 26px; padding: 0 11px; font-size: 12px; }
button.mp-link, menubutton.mp-link > button { background: none; box-shadow: none; color: @accent_color; padding: 0; min-height: 0; min-width: 0; font-size: 12px; font-weight: 400; }
button.mp-link.mp-link-13 { font-size: 13px; }
button.mp-link.mp-strong, menubutton.mp-link.mp-strong > button { font-size: 13px; font-weight: 600; }
button.mp-link:disabled { color: @mason_muted; }
.mp-folder { padding: 8px 12px; border-radius: 8px; background: transparent; box-shadow: none; font-weight: 400; font-size: 13px; min-height: 0; }
.mp-folder:hover { background: alpha(@view_fg_color, 0.04); }
.mp-table-head { padding: 0 10px; min-height: 33px; border-bottom: 1px solid @mason_seam; font-size: 12px; font-weight: 600; color: @mason_muted; }
.mp-table-row { padding: 0 10px; min-height: 47px; border-bottom: 1px solid @mason_seam; font-size: 13px; }
menubutton.mp-more > button { min-height: 28px; min-width: 28px; padding: 0; border-radius: 6px; background: transparent; box-shadow: none; }
menubutton.mp-more > button:hover { background: alpha(@view_fg_color, 0.07); }
.mp-rule { min-height: 1px; background: @mason_seam; }
.image-card { padding: 16px 18px; }
)css";

/// A column as wide as the card, in the middle.
Gtk::Widget* card_column(Gtk::Box& column) {
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 880);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 880);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(column.gobj()));
    return Glib::wrap(clamp);
}

}  // namespace

// ---- a bar in parts ------------------------------------------------------------------------------------------------

SegmentBar::SegmentBar(int height, int gap, double radius) : height_(height), gap_(gap), radius_(radius < 0 ? height / 2.0 : radius) {
    set_content_height(height);
    set_hexpand(true);
    set_valign(Gtk::Align::CENTER);
    set_draw_func([this](const Cairo::RefPtr<Cairo::Context>& cr, int width, int height) {
        const Gdk::RGBA text = get_color();
        auto colour = [&](const std::string& name, double alpha) {
            GdkRGBA rgba{text.get_red(), text.get_green(), text.get_blue(), 1.0f};
            G_GNUC_BEGIN_IGNORE_DEPRECATIONS
            if (!name.empty()) gtk_style_context_lookup_color(gtk_widget_get_style_context(GTK_WIDGET(gobj())), name.c_str(), &rgba);
            G_GNUC_END_IGNORE_DEPRECATIONS
            cr->set_source_rgba(rgba.red, rgba.green, rgba.blue, rgba.alpha * alpha);
        };
        // The track, then the parts clipped to it.
        cr->begin_new_sub_path();
        cr->arc(width - radius_, radius_, radius_, -M_PI / 2, 0);
        cr->arc(width - radius_, height - radius_, radius_, 0, M_PI / 2);
        cr->arc(radius_, height - radius_, radius_, M_PI / 2, M_PI);
        cr->arc(radius_, radius_, radius_, M_PI, 3 * M_PI / 2);
        cr->close_path();
        colour("", 0.07);
        cr->fill_preserve();
        cr->clip();
        const double room = width - gap_ * static_cast<double>(parts_.empty() ? 0 : parts_.size() - 1);
        double x = 0;
        for (const Part& part : parts_) {
            const double w = std::clamp(part.fraction, 0.0, 1.0) * room;
            if (w <= 0) continue;
            colour(part.color, part.alpha);
            cr->rectangle(x, 0, w, height);
            cr->fill();
            if (!part.text.empty()) {
                auto words = create_pango_layout(part.text);
                Pango::FontDescription font = get_pango_context()->get_font_description();
                font.set_absolute_size(12 * Pango::SCALE);
                font.set_weight(Pango::Weight::SEMIBOLD);
                words->set_font_description(font);
                int tall = 0, wide = 0;
                words->get_pixel_size(wide, tall);
                // Whole when it fits, cut short in a part wide enough to still say something, else left out.
                const bool whole = wide <= w - 8;
                if (!whole) {
                    words->set_width(static_cast<int>((w - 24) * Pango::SCALE));
                    words->set_ellipsize(Pango::EllipsizeMode::END);
                }
                if (whole || w >= 90) {
                    colour(part.on_accent ? "accent_fg_color" : "", 1);
                    cr->move_to(x + std::min(12.0, whole ? (w - wide) / 2 : 12.0), (height - tall) / 2.0);
                    words->show_in_cairo_context(cr);
                }
            }
            x += w + gap_;
        }
    });
}

std::string SegmentBar::print() const {
    std::string print = std::to_string(height_) + ":";
    for (const Part& part : parts_) print += std::to_string(std::lround(part.fraction * 200)) + part.color + part.text + ",";
    return print;
}

void SegmentBar::set_parts(std::vector<Part> parts) {
    parts_ = std::move(parts);
    queue_draw();
}

// ---- the pages -----------------------------------------------------------------------------------------------------

ModelsPage::ModelsPage(Controller& controller) : Gtk::Box(Gtk::Orientation::VERTICAL), controller_(controller) {
    static bool styled = false;
    if (!styled) {
        styled = true;
        auto provider = Gtk::CssProvider::create();
        provider->load_from_data(kCss);
        Gtk::StyleProvider::add_provider_for_display(Gdk::Display::get_default(), provider, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
    }
    stack_.set_vexpand(true);
    stack_.set_transition_type(Gtk::StackTransitionType::NONE);
    append(stack_);
    // Every page is as wide as Discover, so the tabs stay where they are.
    auto page = [this](const std::string& name) {
        auto* body = column(18);
        body->set_margin_top(22);
        body->set_margin_bottom(22);
        auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
        // News on a tab never makes the window wider, and a window too narrow for the table of files scrolls.
        scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::AUTOMATIC);
        body->set_margin_start(24);
        body->set_margin_end(24);
        GtkWidget* clamp = adw_clamp_new();
        adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 1164);
        adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 1164);
        adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(body->gobj()));
        scroll->set_child(*Glib::wrap(clamp));
        scroll->get_hadjustment()->signal_changed().connect([this, scroll] {
            const int width = std::min(1116, static_cast<int>(scroll->get_hadjustment()->get_page_size()) - 48);
            if (width > 0 && width != width_) soon([this, alive = alive_, width] { if (*alive) measured(width); });
        });
        stack_.add(*scroll, name);
        return body;
    };
    build_card(*page("card"));
    discover_ = Gtk::make_managed<DiscoverPage>(controller_, DiscoverPage::Links{[this](const std::string& name) { show_page(name); },
                                                                                 [this](const std::string& path) {
                                                                                     show_page("card");
                                                                                     select(path);
                                                                                 },
                                                                                 [this](const std::string& heading, const std::string& body) { tell(heading, body); }});
    stack_.add(*discover_, "discover");
    build_files(*page("files"));
    {
        // The tabs, then a column as wide as the card.
        Gtk::Box* body = page("engine");
        body->append(*(tabs_["engine"] = Gtk::make_managed<ModelsTabs>(controller_, "engine", [this](const std::string& name) { show_page(name); })));
        engine_body_ = column(14);
        body->append(*card_column(*engine_body_));
    }
    auto keys = Gtk::EventControllerKey::create();
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType) {
        if (key != GDK_KEY_Escape || page_ == "card") return false;
        show_page("card");
        return true;
    }, false);
    add_controller(keys);
    controller_.reload_asked.connect([this](const std::string& model, const std::string& build) {
        confirm("Reload " + model + " on " + build + "?", "It runs on the older llama.cpp until you reload it.", "Reload", false, [this] { controller_.reload_on_new_runtime(); });
    });
    controller_.memory_changed.connect([this] {
        if (get_mapped()) refresh();
    });
    // What other apps use changes by itself: it is read again while the page is on screen.
    timer_ = Glib::signal_timeout().connect([this] {
        if (get_mapped()) controller_.read_memory_now();
        return true;
    }, 2000);
    signal_map().connect([this] { controller_.read_memory_now(); });
}

ModelsPage::~ModelsPage() {
    *alive_ = false;
    timer_.disconnect();
    search_wait_.disconnect();
}

void ModelsPage::show_page(const std::string& name) {
    page_ = name;
    stack_.set_visible_child(name);
    if (name == "engine") {
        check_python();
        probe_servers();
    }
    if (name == "discover") discover_->opened();
    refresh();
}

void ModelsPage::find_model() {
    if (page_ != "discover") show_page("discover");
    discover_->focus_search();
}

void ModelsPage::refresh() {
    if (page_ == "files") refresh_files();
    else if (page_ == "engine") refresh_engine();
    else if (page_ == "discover") discover_->refresh();
    else {
        refresh_card();
        refresh_panels();
    }
    if (const auto tabs = tabs_.find(page_); tabs != tabs_.end()) tabs->second->refresh();
    soon([this, alive = alive_] { if (*alive && get_mapped()) controller_.look_for_newer(); });
}

void ModelsPage::measured(int width) {
    width_ = width;
    for (const auto& [name, tabs] : tabs_) tabs->set_room(width);
    // Side by side and equally high, or one above the other.
    const bool beside = width >= 700;
    panels_.set_orientation(beside ? Gtk::Orientation::HORIZONTAL : Gtk::Orientation::VERTICAL);
    panels_.set_homogeneous(beside);
}

void ModelsPage::confirm(const std::string& heading, const std::string& body, const std::string& action, bool destructive, std::function<void()> accepted) {
    struct Request {
        std::function<void()> accepted;
        std::shared_ptr<bool> alive;
    };
    auto* request = new Request{std::move(accepted), alive_};
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* asked = static_cast<Request*>(data);
        if (*asked->alive && asked->accepted && std::string(response) == "yes") asked->accepted();
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Request*>(data); };
    const char* no = action.empty() ? "Close" : "Cancel";
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(heading.c_str(), body.empty() ? nullptr : body.c_str());
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "no", no);
    if (!action.empty()) {
        adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "yes", action.c_str());
        adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "yes", destructive ? ADW_RESPONSE_DESTRUCTIVE : ADW_RESPONSE_SUGGESTED);
    }
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), destructive || action.empty() ? "no" : "yes");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "no");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(gobj()));
#else
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
    GtkWidget* dialog = adw_message_dialog_new(root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, heading.c_str(), body.empty() ? nullptr : body.c_str());
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "no", no);
    if (!action.empty()) {
        adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "yes", action.c_str());
        adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "yes", destructive ? ADW_RESPONSE_DESTRUCTIVE : ADW_RESPONSE_SUGGESTED);
    }
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), destructive || action.empty() ? "no" : "yes");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "no");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

void ModelsPage::tell(const std::string& heading, const std::string& body) { confirm(heading, body, "", false, nullptr); }

// ---- the card ------------------------------------------------------------------------------------------------------

const LocalModel* ModelsPage::selected() const {
    if (const Controller::HubModelOpen* open = hub_model()) return &open->model;
    const auto found = std::find_if(controller_.local_models.begin(), controller_.local_models.end(), [&](const LocalModel& model) { return model.path == selected_; });
    return found == controller_.local_models.end() ? nullptr : &*found;
}

const Controller::HubModelOpen* ModelsPage::hub_model() const { return controller_.hub_open && controller_.hub_open->model.path == selected_ ? &*controller_.hub_open : nullptr; }

void ModelsPage::open_found(const models_view::Found& found) {
    if (const LocalModel* here = controller_.on_this_computer(found)) {
        select(here->path);
        return;
    }
    selected_ = hub::stand_in(found.repository, found.build).path;
    draft_set_ = draft_changed_ = false;
    controller_.open_on_card(found);
    refresh();
}

void ModelsPage::select(const std::string& path) {
    selected_ = path;
    draft_set_ = draft_changed_ = false;
    refresh();
}

void ModelsPage::change(const model_card::Settings& settings) {
    draft_ = settings;
    draft_changed_ = true;
    refresh_card();
}

void ModelsPage::build_card(Gtk::Box& page) {
    // The tabs keep Discover's width, so they stay where they are; the card is a column of 880 under them.
    page.append(*(tabs_["card"] = Gtk::make_managed<ModelsTabs>(controller_, "card", [this](const std::string& name) { show_page(name); })));
    auto* column_of_card = column(14);
    page.append(*card_column(*column_of_card));
    Gtk::Box& body = *column_of_card;

    card_.add_css_class("mp-card");
    card_.add_css_class("mp-model-card");
    // The state, the name that opens the list, what the file is and what it can do; the bear follows the state.
    auto* top = row(14);
    auto* about = column(5);
    about->set_hexpand(true);
    about->set_valign(Gtk::Align::CENTER);
    state_.set_xalign(0);
    state_.add_css_class("mp-state");
    about->append(state_);
    auto* name = row(10);
    name_label_.set_ellipsize(Pango::EllipsizeMode::MIDDLE);
    name->append(name_label_);
    auto* arrow = Gtk::make_managed<Gtk::Image>();
    arrow->set_from_icon_name("pan-down-symbolic");
    arrow->add_css_class("mp-muted");
    name->append(*arrow);
    name_button_.set_child(*name);
    name_button_.add_css_class("mp-name");
    name_button_.set_halign(Gtk::Align::START);
    about->append(name_button_);
    kind_.set_xalign(0);
    kind_.add_css_class("mp-mono");
    kind_.add_css_class("mp-muted");
    about->append(kind_);
    build_builds(*about);
    can_.set_margin_top(5);
    about->append(can_);
    top->append(*about);
    bear_.set_valign(Gtk::Align::CENTER);
    top->append(bear_);
    card_.append(*top);
    notice_.add_css_class("mp-notice");
    notice_.set_visible(false);
    card_.append(notice_);

    // The size in view on the left, the buttons on the right.
    auto* fit = row(28);
    size_label_.set_xalign(0);
    size_label_.add_css_class("mp-size-label");
    size_block_.append(size_label_);
    headline_.set_xalign(0);
    headline_.add_css_class("mp-headline");
    size_block_.append(headline_);
    lines_.set_margin_top(4);
    size_block_.append(lines_);
    fit->append(size_block_);
    auto* gap = spacer();
    fit->append(*gap);
    buttons_.set_valign(Gtk::Align::END);
    buttons_.set_size_request(200, -1);
    fit->append(buttons_);
    card_.append(*fit);

    // One slim bar, and a sentence only when there is something to say.
    auto* shared = column(8);
    shared->append(memory_bar_);
    shared->append(open_part_);
    sentence_.set_xalign(0);
    sentence_.set_wrap(true);
    sentence_.add_css_class("mp-small-text");
    sentence_.add_css_class("mp-muted");
    shared->append(sentence_);
    details_.append(*shared);

    // The context sizes: four chips, then every size and a size of your own.
    auto* other = column(8);
    auto* heading = row(10);
    heading->append(*label("Context size", {"mp-strong"}));
    heading->append(*spacer());
    floor_note_.add_css_class("mp-note");
    heading->append(floor_note_);
    other->append(*heading);
    chip_row_.set_homogeneous(true);
    other->append(chip_row_);
    size_links_.set_margin_top(2);
    for (Gtk::MenuButton* menu : {&all_sizes_, &custom_size_}) {
        menu->add_css_class("mp-link");
        menu->add_css_class("mp-strong");
        menu->set_halign(Gtk::Align::START);
        size_links_.append(*menu);
    }
    all_popover_.set_has_arrow(false);
    all_popover_.add_css_class("mp-menu");
    all_popover_.set_halign(Gtk::Align::START);
    auto* all_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    all_scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    all_scroll->set_propagate_natural_height(true);
    all_scroll->set_max_content_height(420);
    all_list_.set_size_request(430, -1);
    all_scroll->set_child(all_list_);
    all_popover_.set_child(*all_scroll);
    all_sizes_.set_popover(all_popover_);
    // A label of its own, so the links carry no menu arrow.
    all_sizes_.set_child(all_label_);
    custom_size_.set_child(*label("Custom size"));
    accessible(custom_size_, "Custom size");
    custom_popover_.set_has_arrow(false);
    custom_popover_.add_css_class("mp-menu");
    custom_popover_.set_halign(Gtk::Align::START);
    auto* custom = column(8);
    custom->set_margin_start(6);
    custom->set_margin_end(6);
    custom->set_size_request(280, -1);
    custom->append(*label("A size of your own", {"mp-strong"}));
    auto* typed = row(8);
    custom_entry_.set_placeholder_text("48k, 200000 or 1m");
    custom_entry_.set_hexpand(true);
    custom_entry_.add_css_class("mp-find");
    accessible(custom_entry_, "Custom size, such as 48k, 200000 or 1m");
    typed->append(custom_entry_);
    typed->append(*button("Use", [this] { use_custom_size(); }, true));
    custom->append(*typed);
    custom_problem_.set_xalign(0);
    custom_problem_.set_wrap(true);
    custom_problem_.add_css_class("mp-small-text");
    custom_problem_.add_css_class("mp-tight");
    custom_problem_.set_visible(false);
    custom->append(custom_problem_);
    custom_popover_.set_child(*custom);
    custom_size_.set_popover(custom_popover_);
    custom_entry_.signal_activate().connect([this] { use_custom_size(); });
    custom_popover_.signal_show().connect([this] {
        custom_problem_.set_visible(false);
        custom_entry_.set_text("");
        custom_entry_.grab_focus();
    });
    other->append(size_links_);
    details_.append(*other);

    // How should it fit? Only for a size that is too big for graphics memory.
    question_title_.set_xalign(0);
    question_title_.set_wrap(true);
    question_title_.add_css_class("mp-strong");
    question_.append(question_title_);
    question_.append(options_);
    details_.append(question_);
    card_.append(details_);

    problem_.set_xalign(0);
    problem_.set_wrap(true);
    problem_.set_selectable(true);
    problem_.add_css_class("mp-small-text");
    problem_.add_css_class("mp-tight");
    card_.append(problem_);
    remembers_.set_xalign(0);
    remembers_.set_wrap(true);
    remembers_.add_css_class("mp-note");
    card_.append(remembers_);
    body.append(card_);

    build_panels(body);
    build_picker();
}

// ---- the builds of the model on the card (docs/design/model-pages.md §1) -------------------------------------------

const discover::Model* ModelsPage::family_of(const LocalModel& model) const {
    if (model.transformers) return nullptr;
    DiscoverState& state = controller_.discover_state();
    state.known_day();
    if (const Controller::HubModelOpen* open = hub_model(); open && open->model.path == model.path) return state.family_of(open->found.repository.id);
    return state.family_of(model);
}

bool ModelsPage::same_model(const LocalModel& one, const LocalModel& other, const discover::Model* family) const {
    if (one.transformers || other.transformers) return false;
    return to_lower(model_card::display_name(one)) == to_lower(model_card::display_name(other)) || (family && discover::is_file(*family, one) && discover::is_file(*family, other));
}

discover::Model ModelsPage::builds_of(const LocalModel& model, bool& whole) const {
    const discover::Model* family = family_of(model);
    const Controller::HubModelOpen* open = hub_model();
    if (open && open->model.path != model.path) open = nullptr;
    discover::Model all;
    if (family) {
        all = *family;
    } else if (open) {
        // As far as the list under the name knows it: its page reads the rest.
        all.id = open->found.id;
        all.build = open->found.repository;
        all.missed = true;
    } else {
        all.id = model_card::display_name(model);
    }
    whole = family || open;
    std::vector<const LocalModel*> here;
    for (const LocalModel& file : controller_.local_models) {
        if (file.startable() && !file.transformers && (file.path == model.path || same_model(file, model, family))) here.push_back(&file);
    }
    return discover::with_files(std::move(all), here);
}

std::string ModelsPage::build_of(const LocalModel& model) const {
    if (const Controller::HubModelOpen* open = hub_model(); open && open->model.path == model.path) return discover::build_name(open->found.build);
    return discover::build_name({fs::path(model.path).filename().string(), model.bytes, ""});
}

std::string ModelsPage::sibling_in_use(const LocalModel& model) const {
    const ModelServer* used = controller_.server();
    if (!used || used->model.path == model.path || controller_.starting_path == model.path || controller_.loaded().find(model.path)) return "";
    return same_model(used->model, model, family_of(model)) ? build_of(used->model) : "";
}

void ModelsPage::build_builds(Gtk::Box& about) {
    auto* face = row(10);
    face->append(*label("Build", {"mp-muted"}));
    build_name_.add_css_class("mp-mono");
    build_name_.add_css_class("mp-strong");
    face->append(build_name_);
    face->append(build_size_);
    auto* arrow = Gtk::make_managed<Gtk::Image>();
    arrow->set_from_icon_name("pan-down-symbolic");
    arrow->add_css_class("mp-muted");
    face->append(*arrow);
    build_button_.set_child(*face);
    build_button_.add_css_class("mp-build");
    build_button_.set_valign(Gtk::Align::CENTER);
    build_row_.append(build_button_);
    builds_here_.set_xalign(0);
    builds_here_.set_ellipsize(Pango::EllipsizeMode::END);
    builds_here_.add_css_class("mp-13");
    builds_here_.add_css_class("mp-muted");
    build_row_.append(builds_here_);
    build_row_.set_margin_top(1);
    build_row_.set_visible(false);
    about.append(build_row_);
    newer_.set_margin_top(3);
    newer_.set_visible(false);
    about.append(newer_);

    auto* top = row(12);
    top->set_margin_start(12);
    top->set_margin_end(12);
    auto* title = label("Choose a build", {"dp-17"});
    title->set_hexpand(true);
    top->append(*title);
    top->append(*label("Bigger files give sharper answers", {"mp-13", "mp-muted"}));
    builds_body_.append(*top);
    builds_scroll_.set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    builds_scroll_.set_propagate_natural_height(true);
    builds_scroll_.set_child(builds_list_);
    builds_body_.append(builds_scroll_);
    builds_body_.append(*box(Gtk::Orientation::HORIZONTAL, 0, {"mp-rule"}));
    auto* foot = row(12);
    foot->set_margin_start(12);
    foot->set_margin_end(12);
    builds_note_.set_xalign(0);
    builds_note_.set_hexpand(true);
    builds_note_.set_wrap(true);
    builds_note_.add_css_class("mp-13");
    builds_note_.add_css_class("mp-muted");
    foot->append(builds_note_);
    for (const char* css : {"mp-link", "mp-strong"}) builds_see_.add_css_class(css);
    builds_see_.set_valign(Gtk::Align::CENTER);
    builds_see_.signal_clicked().connect([this] {
        builds_.popdown();
        soon([this, alive = alive_] { if (*alive) see_in_discover(); });
    });
    foot->append(builds_see_);
    builds_body_.append(*foot);
    builds_.set_has_arrow(false);
    builds_.set_halign(Gtk::Align::START);
    builds_.add_css_class("mp-menu");
    builds_.add_css_class("mp-builds");
    builds_.set_child(builds_body_);
    build_button_.set_popover(builds_);
    builds_.signal_show().connect([this] {
        // What the repository has is asked only now, and then what each build needs is worked out.
        const LocalModel* model = selected();
        if (!model) return;
        DiscoverState& state = controller_.discover_state();
        const Controller::HubModelOpen* open = hub_model();
        const std::string repository = open ? open->found.repository.id : model->repository();
        if (const discover::Model* family = family_of(*model)) state.learn_builds(discover::Model(*family));
        else if (!repository.empty()) state.read_model(repository);
        builds_body_.set_size_request(std::clamp(width_ - 40, 320, 588), -1);
        builds_scroll_.set_max_content_height(std::clamp(get_height() - 330, 240, 620));
        fill_builds();
        soon([this, alive = alive_] {
            Gtk::Widget* list = *alive ? builds_list_.get_first_child() : nullptr;
            for (Gtk::Widget* line = list ? list->get_first_child() : nullptr; line; line = line->get_next_sibling()) {
                if (line->has_css_class("dp-chosen")) line->grab_focus();
            }
        });
    });
    controller_.discover_state().changed.connect([this, alive = alive_] {
        soon([this, alive] {
            if (*alive && page_ == "card" && get_mapped()) refresh();
        });
    });
}

void ModelsPage::refresh_builds(const LocalModel& model) {
    kind_.set_visible(model.transformers);
    build_row_.set_visible(!model.transformers);
    if (model.transformers) return;
    const std::string name = build_of(model), size = models_view::gb_text(static_cast<double>(model.on_disk()));
    build_name_.set_text(name);
    build_size_.set_text(size);
    accessible(build_button_, "Choose a build. " + name + ", " + size);
    bool whole = false;
    const discover::Model all = builds_of(model, whole);
    const std::vector<HubBuild> builds = discover::runnable(all.build);
    int here = 0;
    for (const HubBuild& build : builds) here += controller_.on_this_computer(discover::found_of(all, build)) != nullptr;
    builds_here_.set_text(model_card::builds_here(here, whole ? std::optional(static_cast<int>(builds.size())) : std::nullopt));
    if (builds_.get_visible()) fill_builds();
}

void ModelsPage::fill_builds() {
    const LocalModel* model = selected();
    if (!model || model->transformers) {
        builds_.popdown();
        return;
    }
    DiscoverState& state = controller_.discover_state();
    const Controller::HubModelOpen* open = hub_model();
    const std::string repository = open ? open->found.repository.id : model->repository();
    bool whole = false;
    const discover::Model all = builds_of(*model, whole);
    const std::string chosen = open ? open->found.build.file : discover::mine(all, *model)->file;
    // The card is about loading now, so what fits with nothing else open has no column here.
    auto next = std::make_unique<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    next->append(*build_list(state, all, chosen, true, 36, [this, alive = alive_](const HubBuild& build) { if (*alive) pick_build(build.file); }, BuildsIn::Card));
    if (!whole && !repository.empty()) {
        if (state.reading_model(repository)) {
            next->append(*builds_reading(state, repository, 34));
        } else if (state.missing(repository)) {
            auto* gone = wrapped(repository + " isn’t on Hugging Face any more.", {"mp-13", "mp-muted"});
            gone->set_margin_start(13);
            gone->set_margin_end(13);
            gone->set_margin_top(4);
            next->append(*gone);
        } else if (state.failed(repository)) {
            next->append(*builds_unread(state, repository, false));
        }
    }
    settle_lines(builds_list_, *next);
    builds_note_.set_text(controller_.server() ? "Picking one doesn’t stop the model that is running." : "Picking one doesn’t load it yet.");
    const std::string see = whole ? "See it in Discover" : "Find it in Discover";
    if (builds_see_.get_label().raw() != see) builds_see_.set_label(see);
}

void ModelsPage::pick_build(const std::string& file) {
    builds_.popdown();
    const LocalModel* model = selected();
    if (!model) return;
    bool whole = false;
    const discover::Model all = builds_of(*model, whole);
    const Controller::HubModelOpen* open = hub_model();
    if (file == (open ? open->found.build.file : discover::mine(all, *model)->file)) return;
    for (const HubBuild& build : discover::runnable(all.build)) {
        if (build.file != file) continue;
        const models_view::Found found = discover::found_of(all, build);
        if (!found.id.empty() || controller_.on_this_computer(found)) open_found(found);
        return;
    }
}

void ModelsPage::see_in_discover() {
    const LocalModel* model = selected();
    if (!model) return;
    bool whole = false;
    const discover::Model all = builds_of(*model, whole);
    if (!whole) {
        const std::string name = replace_all(model_card::display_name(*model), "-", " ");
        show_page("discover");
        discover_->search(name);
        return;
    }
    // The page has the builds that were in the list here, with the one on the card picked.
    const Controller::HubModelOpen* open = hub_model();
    const HubBuild build = open ? open->found.build : *discover::mine(all, *model);
    const discover::Model* family = family_of(*model);
    controller_.discover_state().go_to(family ? *family : all, build);
    show_page("discover");
}

void ModelsPage::refresh_newer(const LocalModel* model) {
    const std::string print = model ? newer_print(controller_, *model) : "";
    newer_.set_visible(!print.empty());
    if (const std::string shown = print.empty() ? "" : model->path + "|" + print; shown != newer_shown_) {
        newer_shown_ = shown;
        clear(newer_);
        if (Gtk::Widget* line = print.empty() ? nullptr : newer_line(controller_, *model, [this] { show_page("files"); })) newer_.append(*line);
    }
}

void ModelsPage::refresh_card() {
    Controller& c = controller_;
    // The card shows the model in use until another is picked, and follows it when it changes elsewhere.
    const std::string in_use = c.server() ? c.server()->model.path : "";
    if (in_use != in_use_before_) {
        in_use_before_ = in_use;
        if (!in_use.empty() && in_use != selected_) {
            selected_ = in_use;
            draft_set_ = draft_changed_ = false;
        } else if (in_use == selected_) {
            draft_set_ = draft_changed_ = false;
        }
    }
    // Downloaded: the card shows the file on this computer.
    if (const Controller::HubModelOpen* open = hub_model()) {
        if (const LocalModel* here = c.on_this_computer(open->found)) {
            // A size chosen before the download stays chosen.
            selected_ = here->path;
            if (!draft_changed_) draft_set_ = false;
            c.hub_open.reset();
        }
    } else {
        c.hub_open.reset();  // another model was picked
    }
    if (!selected()) {
        draft_set_ = draft_changed_ = false;
        const std::string last = Preferences::load().last_model_path;
        selected_ = c.starting_path;
        for (const LocalModel& model : c.local_models) {
            if (model.startable() && (selected_.empty() || (model.path == last && selected_ != c.starting_path))) selected_ = model.path;
        }
    }
    const LocalModel* model = selected();

    refresh_picker();
    refresh_newer(model && !hub_model() ? model : nullptr);
    notice_now_.reset();

    auto set_buttons = [this](const std::string& print, std::vector<std::tuple<std::string, bool, std::function<void()>>> list) {
        if (print == buttons_shown_) return;
        buttons_shown_ = print;
        clear(buttons_);
        for (auto& [text, accent, action] : list) buttons_.append(*button(text, [action = action] { if (action) soon(action); }, accent, static_cast<bool>(action)));
    };
    auto set_bear = [this](const std::string& name, int height, const std::string& meaning) {
        if (bear_shown_ == name) return;
        bear_shown_ = name;
        set_pose(bear_, name, height, meaning);
    };
    auto show_state = [this](const std::string& text, const char* tone) {
        state_.set_text(text);
        for (const char* css : {"mp-good", "mp-accent"}) state_.remove_css_class(css);
        if (*tone) state_.add_css_class(tone);
    };

    if (!model) {
        // Nothing to load yet: the list under the name finds one.
        const bool looking = c.scanning_models() && c.models_checked_at == 0;
        show_state(looking ? "Looking for models on this computer" : "No models on this computer yet", "");
        name_label_.set_text("Choose a model");
        accessible(name_button_, "Choose a model");
        kind_.set_visible(false);
        build_row_.set_visible(false);
        tabs_["card"]->set_free("");
        can_.set_visible(false);
        notice_.set_visible(false);
        details_.set_visible(false);
        size_block_.set_visible(false);
        problem_.set_visible(false);
        set_bear(pose::choose_model, 92, "choose a model");
        remembers_.set_text("Mason needs a model to chat and write code. Get one that fits this computer, or add a folder that has some.");
        set_buttons("empty", {{"Add folder", false, [this] { choose_folder(false); }}, {"Find a model", true, [this] { show_page("discover"); }}});
        return;
    }

    // A model on Hugging Face: the same card, with Get in place of what needs the file here.
    c.know_open();
    const Controller::HubModelOpen* open = hub_model();
    // Another build of this very model is in use: the two are told apart by the build, and one takes the other's place.
    const std::string sibling = sibling_in_use(*model);
    const auto set_get = [&](bool accent) {
        auto [text, can_get] = c.get_words(open->found);
        if (can_get) text = "Get " + build_of(open->model) + ", " + models_view::gb_text(open->found.bytes);
        std::vector<std::tuple<std::string, bool, std::function<void()>>> list{{text, accent && can_get, can_get ? std::function<void()>([this, found = open->found] { controller_.fetch(found); }) : nullptr}};
        const std::string keep = sibling.empty() ? "" : model_card::switch_buttons(sibling, "").second;
        if (!sibling.empty()) list.push_back({keep, false, [this] { act(Action::Keep); }});
        set_buttons("hub|" + open->model.path + "|" + text + (accent ? "*" : "") + "|" + keep, std::move(list));
    };
    const std::string publisher = open ? "On Hugging Face · " + open->found.id.substr(0, open->found.id.find('/')) : "";
    if (open && !open->header) {
        const std::string shown = model_card::display_name(*model);
        show_state(sibling.empty() ? publisher : model_card::build_in_use(sibling), sibling.empty() ? "" : "mp-good");
        name_label_.set_text(shown);
        accessible(name_button_, shown + ". Choose another model");
        tabs_["card"]->set_free("");
        refresh_builds(*model);
        for (Gtk::Widget* part : std::initializer_list<Gtk::Widget*>{&can_, &notice_, &details_, &size_block_, &problem_}) part->set_visible(false);
        set_bear(pose::choose_model, 92, "not on this computer");
        remembers_.set_text(open->failed ? "Mason couldn't read the file on Hugging Face. It checks the model after the download." : "Reading the file on Hugging Face…");
        set_get(true);
        return;
    }

    const ModelServer* server = c.loaded().find(model->path);
    const bool loading = c.starting_path == model->path;
    // Until a size is picked the card follows the model: what it runs with, else Mason's placement for the memory free now.
    if (!draft_set_ || !draft_changed_) {
        draft_ = loading && c.starting.context > 0 ? c.starting : server ? Controller::settings_of(*server) : c.settings_for(*model);
        draft_set_ = c.memory.usable() || server;
    }
    // Seen where it runs, until another size is picked: that one goes where a start would put it.
    const model_card::Room room = c.room_of(c.room(), *model, !draft_changed_ || (server && draft_.context == server->context));
    // A size picked here is placed again each time: the memory, the exact figures or the engine may have changed.
    if (draft_changed_ && !loading) {
        draft_ = place(*model, room, draft_.context);
        // Picking what is running already is no change.
        if (const auto now = server ? std::optional(Controller::settings_of(*server)) : std::nullopt; now && now->context == draft_.context && now->cpu == draft_.cpu && model_card::answer_of(*now) == draft_answer_) draft_ = *now;
    }
    const std::string name = model_card::display_name(*model);
    const std::optional<model_card::Settings> running = server ? std::optional(Controller::settings_of(*server)) : std::nullopt;
    const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model->path), c.home());
    model_card::Card card = model_card::card(name, model->path, draft_, [&](const model_card::Settings& settings) { return c.profile_under(*model, settings, room.memory); }, running, loading, room,
                                                   record ? &*record : nullptr, !model->transformers);

    if (!sibling.empty()) model_card::beside_build(card, sibling, build_of(*model), !open);
    // The same sizes with nothing else open, said only where they give another answer (docs/design/model-pages.md §5).
    model_card::Alone alone;
    std::string apps;
    if (const std::optional<model_card::Room> all = least_used::room(c.room(), c.home())) {
        const model_card::Room then = c.room_of(*all, *model, !draft_changed_ || (server && draft_.context == server->context));
        alone = model_card::beside_open(card, model_card::card(name, model->path, draft_, [&](const model_card::Settings& settings) { return c.profile_under(*model, settings, then.memory); }, running, loading, then,
                                                               record ? &*record : nullptr, !model->transformers));
        apps = least_used::apps_line(room, then);
    }
    tabs_["card"]->set_free(alone.differs ? model_card::free_line(model_card::emptied(room)) : "");

    if (!card.notice && server && !server->reader_note.empty()) card.notice = model_card::reader_notice(server->reader_note, c.runtime_update ? c.runtime_update->tag : "", llama::managed(c.runtime_path));

    // What it needs exactly, worked out behind the card: the sizes on show first, then the rest.
    if (!loading && !open) {
        std::vector<int> sizes;
        for (const std::vector<model_card::Chip>& group : {card.chips, card.sizes}) {
            for (const model_card::Chip& chip : group) {
                if (std::find(sizes.begin(), sizes.end(), chip.tokens) == sizes.end()) sizes.push_back(chip.tokens);
            }
        }
        c.measure_needs(*model, room.memory, draft_.cpu || !room.memory.gpu, std::move(sizes));
    } else {
        c.measure_files();
    }

    const bool waiting = c.waiting_path() == model->path;
    // The model in use says how fast it is beside its state: "Ready · 131 tok/s", or "Ready · testing speed".
    std::string state_line = card.state_line;
    if (card.state == model_card::State::InUse) state_line += records::speed_mark(c.speed_testing, record ? &*record : nullptr);
    show_state(open && sibling.empty() ? publisher : waiting ? "Loads when the running request ends" : state_line, card.state == model_card::State::InUse || (!sibling.empty() && !waiting) ? "mp-good" : loading ? "mp-accent" : "");
    name_label_.set_text(name);
    accessible(name_button_, name + ". Choose another model");
    kind_.set_text("Safetensors · " + models_view::gb_text(static_cast<double>(model->on_disk())));
    refresh_builds(*model);
    can_.set_visible(true);
    details_.set_visible(true);
    size_block_.set_visible(true);

    DeclaredAbilities abilities = open ? open->header->declared : c.declared(*model);
    if (server && !server->reader_note.empty()) abilities.companion = false, abilities.vision = false;  // it runs without its reader
    const std::vector<model_card::Can> can = model_card::can_do(abilities);
    std::string can_print;
    for (const model_card::Can& item : can) can_print += item.text + "|";
    if (can_print != can_shown_) {
        can_shown_ = can_print;
        clear(can_);
        for (const model_card::Can& item : can) {
            auto* one = row(6);
            auto* mark = Gtk::make_managed<Gtk::Image>();
            mark->set_from_icon_name(item.yes ? "object-select-symbolic" : "window-close-symbolic");
            mark->set_pixel_size(14);
            mark->add_css_class(item.yes ? "mp-good" : "mp-tight");
            one->append(*mark);
            one->append(*label(item.text, {"mp-muted"}));
            can_.append(*one);
            if (item.images) {
                auto* show = link("Show ones that can", [this] { soon([this] { open_picker(true); }); });
                show->add_css_class("mp-link-13");
                can_.append(*show);
            }
        }
    }
    if (loading) set_bear(pose::loading_model, 92, "loading");
    else if (card.state == model_card::State::InUse) set_bear(pose::running, 80, "running");
    else set_bear(pose::choose_model, 92, "not running");

    // An engine that can't use the graphics chip, and what puts it right.
    notice_now_ = card.notice;
    notice_.set_visible(card.notice.has_value());
    const std::string notice_print = card.notice ? card.notice->heading + "|" + card.notice->text + "|" + card.notice->button : "";
    if (notice_print != notice_shown_) {
        notice_shown_ = notice_print;
        clear(notice_);
        if (card.notice) fill_notice(notice_, *card.notice);
    }
    if (card.notice) update_notice(notice_, *card.notice);

    // The size in view: the label, the headline and its lines.
    size_label_.set_text(card.label);
    if (card.label_tone == Tone::Over) size_label_.add_css_class("mp-over"), size_label_.remove_css_class("mp-accent");
    else size_label_.add_css_class("mp-accent"), size_label_.remove_css_class("mp-over");
    headline_.set_text(card.headline);
    std::string lines_print;
    for (const model_card::Line& line : card.lines) lines_print += line.text + "|" + std::to_string(static_cast<int>(line.tone)) + "|";
    if (lines_print != lines_shown_) {
        lines_shown_ = lines_print;
        clear(lines_);
        for (const model_card::Line& line : card.lines) {
            auto* one = row(10);
            auto* mark = Gtk::make_managed<Gtk::Image>();
            mark->set_from_icon_name(line.tone == Tone::Good ? "object-select-symbolic" : line.tone == Tone::Muted ? "dialog-information-symbolic" : "dialog-warning-symbolic");
            mark->set_pixel_size(14);
            mark->add_css_class(tone_class(line.tone));
            one->append(*mark);
            one->append(*wrapped(line.text));
            lines_.append(*one);
        }
    }
    accessible(size_block_, card.label + ": " + card.headline);

    // The bar: other apps, the model, its context, then any other loaded model.
    std::vector<SegmentBar::Part> parts;
    std::string shares;
    for (const model_card::Segment& segment : card.segments) {
        using Kind = model_card::Segment::Kind;
        SegmentBar::Part part{segment.share, "", 0.32};
        if (segment.kind == Kind::Model) part = {segment.share, "accent_bg_color", 1.0};
        else if (segment.kind == Kind::Context) part = {segment.share, "accent_bg_color", 0.35};
        else if (segment.kind == Kind::Loaded) part.alpha = 0.2;
        parts.push_back(part);
        shares += (segment.kind == Kind::OtherApps ? "Other apps" : segment.text) + ", ";
    }
    memory_bar_.set_parts(parts);
    memory_bar_.set_visible(!parts.empty());
    if (const std::string shown = alone.answer.empty() ? "" : apps + "|" + alone.answer; shown != open_shown_) {
        open_shown_ = shown;
        clear(open_part_);
        if (!shown.empty()) open_part_.append(*open_lines(apps, alone.answer));
    }
    open_part_.set_visible(!alone.answer.empty());
    // Before the first reading comes back there is nothing to say about it yet.
    const bool said = !card.sentence.empty() && (c.memory_read || c.memory.usable()) && (alone.answer.empty() || !sibling.empty());
    sentence_.set_text(said ? card.sentence : "");
    sentence_.set_visible(said);
    accessible(memory_bar_, "How the memory is shared: " + shares + card.sentence);

    // The chips stay the same widgets while the sizes do, so the keyboard keeps its place.
    floor_note_.set_text(card.floor_note);
    std::string chips_print;
    for (const model_card::Chip& chip : card.chips) chips_print += chip.label + "|";
    filling_ = true;
    if (chips_print != chips_shown_) {
        chips_shown_ = chips_print;
        clear(chip_row_);
        chips_.clear();
        for (const model_card::Chip& chip : card.chips) {
            ChipView view{};
            auto* inside = column(1);
            inside->append(*label(chip.label, {"mp-strong"}));
            view.line = label("", {"mp-small-text"});
            // No chip line ends in an ellipsis: a text too long for the chip wraps to a second line.
            view.line->set_wrap(true);
            view.line->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
            view.line->set_lines(2);
            view.line->set_width_chars(8);
            view.line->set_max_width_chars(8);
            view.line->set_xalign(0);
            inside->append(*view.line);
            view.button = Gtk::make_managed<Gtk::ToggleButton>();
            view.button->set_child(*inside);
            view.button->add_css_class("mp-tile");
            if (!chips_.empty()) view.button->set_group(*chips_.front().button);
            view.button->signal_toggled().connect([this, button = view.button, tokens = chip.tokens] {
                if (filling_ || !button->get_active()) return;
                soon([this, tokens] { choose_size(tokens); });
            });
            chip_row_.append(*view.button);
            chips_.push_back(view);
        }
    }
    for (size_t i = 0; i < card.chips.size(); i++) {
        const model_card::Chip& chip = card.chips[i];
        const ChipView& view = chips_[i];
        view.button->set_active(chip.chosen);
        view.button->set_sensitive(!loading);
        view.line->set_text(chip.line);
        view.line->set_tooltip_text(chip.line);
        for (const char* css : {"mp-good", "mp-tight", "mp-over", "mp-muted"}) view.line->remove_css_class(css);
        view.line->add_css_class(tone_class(chip.tone));
        accessible(*view.button, join(std::vector<std::string>{chip.label, "context.", chip.line + ".", chip.need.empty() ? "" : "Needs " + chip.need + "."}, " "));
    }
    filling_ = false;

    // Every size, and a size of your own, when the model has more than the chips show.
    size_links_.set_visible(!card.all_sizes.empty());
    all_sizes_.set_sensitive(!loading);
    custom_size_.set_sensitive(!loading);
    std::string sizes_print = card.all_sizes;
    for (const model_card::Chip& size : card.sizes) sizes_print += "|" + size.label + size.need + size.line + (size.chosen ? "*" : "");
    if (sizes_print != sizes_shown_) {
        sizes_shown_ = sizes_print;
        all_label_.set_text(card.all_sizes);
        accessible(all_sizes_, card.all_sizes);
        clear(all_list_);
        for (const model_card::Chip& size : card.sizes) {
            auto* line = row(12);
            auto* name_cell = label(size.label, {"mp-strong"});
            name_cell->set_size_request(56, -1);
            line->append(*name_cell);
            auto* need = label(size.need, {"mp-muted"});
            need->set_size_request(96, -1);
            line->append(*need);
            auto* words = label(size.line, {tone_class(size.tone)});
            words->set_hexpand(true);
            line->append(*words);
            auto* tick = Gtk::make_managed<Gtk::Image>();
            tick->set_from_icon_name("object-select-symbolic");
            tick->add_css_class("mp-accent");
            tick->set_opacity(size.chosen ? 1 : 0);
            line->append(*tick);
            auto* item = Gtk::make_managed<Gtk::Button>();
            item->set_child(*line);
            item->add_css_class("mp-menu-row");
            if (size.chosen) item->add_css_class("mp-chosen");
            accessible(*item, join(std::vector<std::string>{size.label, size.chosen ? "context, chosen." : "context.", size.need.empty() ? "" : "Needs " + size.need + ".", size.line}, " "));
            item->signal_clicked().connect([this, tokens = size.tokens] {
                all_popover_.popdown();
                soon([this, tokens] { choose_size(tokens); });
            });
            all_list_.append(*item);
        }
    }

    // How should it fit?
    question_.set_visible(card.question.has_value());
    std::string question_print;
    if (card.question) {
        question_print = card.question->title + (loading ? "|loading" : "");
        for (const model_card::Option& option : card.question->options) question_print += "|" + option.title + (option.chosen ? "*" : "");
    }
    if (question_print != question_shown_) {
        question_shown_ = question_print;
        clear(options_);
        if (card.question) {
            question_title_.set_text(card.question->title);
            for (const model_card::Option& option : card.question->options) {
                auto* line = row(12);
                auto* mark = Gtk::make_managed<Gtk::Image>();
                mark->set_from_icon_name(option.chosen ? "radio-checked-symbolic" : "radio-symbolic");
                mark->set_valign(Gtk::Align::START);
                mark->set_margin_top(3);
                mark->add_css_class(option.chosen ? "mp-accent" : "mp-muted");
                line->append(*mark);
                auto* words = column(1);
                words->set_hexpand(true);
                words->append(*label(option.title, {"mp-strong"}));
                words->append(*wrapped(option.hint, {"mp-small-text", "mp-muted"}));
                line->append(*words);
                auto* item = Gtk::make_managed<Gtk::Button>();
                item->set_child(*line);
                item->add_css_class("mp-tile");
                if (option.chosen) item->add_css_class("mp-picked");
                item->set_sensitive(!loading);
                accessible(*item, option.title + (option.chosen ? ", chosen. " : ". ") + option.hint);
                item->signal_clicked().connect([this, answer = option.answer] { soon([this, answer] { choose_size(draft_.context, answer); }); });
                options_.append(*item);
            }
        }
    }

    if (open) {
        problem_.set_visible(false);
        remembers_.set_text("Worked out from the file on Hugging Face.");
        set_get(card.label_tone != Tone::Over);
        return;
    }
    const Controller::PickState pick = c.pick_state(model->path);
    const bool no_engine = c.runtime_path.empty() && !model->transformers;
    const bool needs_update = pick.kind != Controller::PickState::Kind::Selectable;
    const std::string failed = !c.load_failure.empty() && c.load_failure_model == name ? c.load_failure : no_engine ? "Mason runs this file with llama.cpp, which isn't installed yet." : pick.text;
    problem_.set_text(failed);
    problem_.set_visible(!failed.empty() && !loading);

    const std::string& remembers = card.remembers;
    if (loading) {
        remembers_.set_text("Loading…" + (c.load_percent >= 0 ? " " + std::to_string(c.load_percent) + "%" : std::string()));
        set_buttons("loading", {{"Cancel", false, [this] { controller_.cancel_load(); }}});
        return;
    }
    remembers_.set_text(remembers);
    if (waiting) {
        set_buttons("waiting", {{"Cancel", false, [this] { controller_.cancel_load(); }}});
        return;
    }
    if (!c.engine_busy().empty() && (no_engine || needs_update)) {
        remembers_.set_text(c.engine_busy());
        set_buttons("engine", {});
        return;
    }
    if (no_engine) {
        set_buttons("install", {{"Install llama.cpp", true, [this] { controller_.install_runtime(); }}});
        return;
    }
    if (pick.kind == Controller::PickState::Kind::NeedsRuntime) {
        set_buttons("update", {{"Update llama.cpp and load", true, [this] { controller_.update_runtime_and_load(selected_); }}});
        return;
    }
    if (needs_update) {
        set_buttons("own", {{"Open Engine", true, [this] { show_page("engine"); }}});
        return;
    }
    std::string print = model->path;
    std::vector<std::tuple<std::string, bool, std::function<void()>>> list;
    for (const model_card::Button& item : card.buttons) {
        print += "|" + item.text + (item.accent ? "*" : "");
        list.push_back({item.text, item.accent, [this, action = item.action] { act(action); }});
    }
    set_buttons(print, std::move(list));
}

void ModelsPage::act(Action action) {
    const LocalModel* model = selected();
    if (!model) return;
    const LocalModel chosen = *model;
    switch (action) {
        case Action::Load:
        case Action::Reload:
        case Action::Switch: {
            // A loaded model that waits is reloaded where it is; the one in use stays in use.
            const bool waits = controller_.loaded().find(chosen.path) && controller_.server() && controller_.server()->model.path != chosen.path;
            controller_.start_model(chosen, draft_, waits, true);
            break;
        }
        case Action::Alongside: controller_.start_model(chosen, draft_, true, true); break;
        case Action::Use: controller_.use_loaded(chosen.path); break;
        case Action::Unload:
            controller_.unload(chosen.path);
            // The card stays on the model that was unloaded.
            in_use_before_ = controller_.server() ? controller_.server()->model.path : "";
            break;
        case Action::TestSpeed: controller_.test_speed(); break;
        case Action::Keep:
            // Back to the build in use: the card follows it again.
            if (const ModelServer* used = controller_.server()) selected_ = used->model.path;
            break;
    }
    draft_set_ = draft_changed_ = false;
    refresh();
}

model_card::Settings ModelsPage::place(const LocalModel& model, const model_card::Room& room, int tokens) {
    const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path), controller_.home());
    return model_card::placed(tokens, draft_answer_, [&](const CachePlan& plan) { return controller_.profile_under(model, {tokens, false, plan}, room.memory); }, room.free_for(model.path), record ? &*record : nullptr,
                              !model.transformers);
}

void ModelsPage::choose_size(int tokens, std::optional<sizes::Answer> answer) {
    const LocalModel* model = selected();
    if (!model) return;
    // Mason places the size: wholly on the card when it fits, else by the answer to "How should it fit?".
    draft_answer_ = answer.value_or(draft_changed_ ? draft_answer_ : model_card::answer_of(draft_));
    const ModelServer* server = controller_.loaded().find(model->path);
    change(place(*model, controller_.room_of(controller_.room(), *model, server && server->context == tokens), tokens));
}

void ModelsPage::use_custom_size() {
    const LocalModel* model = selected();
    if (!model) return;
    const sizes::CustomSize typed = sizes::custom_size(custom_entry_.get_text(), controller_.profile_under(*model, {}, controller_.memory), model_card::display_name(*model));
    custom_problem_.set_text(typed.problem);
    custom_problem_.set_visible(!typed.tokens);
    if (!typed.tokens) return;
    custom_popover_.popdown();
    soon([this, tokens = *typed.tokens] { choose_size(tokens); });
}

// ---- the list under the model's name -------------------------------------------------------------------------------

void ModelsPage::build_picker() {
    picker_.set_has_arrow(false);
    picker_.add_css_class("mp-menu");
    picker_.set_halign(Gtk::Align::START);
    picker_.set_position(Gtk::PositionType::BOTTOM);
    picker_.set_offset(0, 5);
    auto* body = column(8);
    body->set_size_request(582, -1);
    find_.set_placeholder_text("Filter, or search Hugging Face");
    find_.add_css_class("mp-find");
    find_.set_margin_start(6);
    find_.set_margin_end(6);
    accessible(find_, "Filter, or search Hugging Face");
    body->append(find_);
    images_row_.set_margin_start(12);
    images_row_.append(*label("Showing models that read images", {"mp-small-text", "mp-muted"}));
    auto* all = link("Show all", [this] {
        images_only_ = false;
        soon([this] { refresh_picker(); });
    });
    all->add_css_class("mp-link-13");
    images_row_.append(*all);
    body->append(images_row_);
    found_scroll_.set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    found_scroll_.set_propagate_natural_height(true);
    found_scroll_.set_max_content_height(400);
    found_scroll_.set_child(found_);
    body->append(found_scroll_);
    picker_note_.set_xalign(0);
    picker_note_.set_margin_start(12);
    picker_note_.add_css_class("mp-note");
    body->append(picker_note_);
    picker_.set_child(*body);
    name_button_.set_popover(picker_);
    picker_.signal_show().connect([this] {
        refresh_picker();
        find_.grab_focus();
    });
    picker_.signal_closed().connect([this] {
        images_only_ = false;
        find_.set_text("");
    });
    // Typing filters at once; Hugging Face is asked when it pauses, or on Enter.
    find_.signal_changed().connect([this] {
        soon([this] { refresh_picker(); });
        search_wait_.disconnect();
        const std::string text = trim(find_.get_text());
        if (text.size() < 2) {
            controller_.search("");
            return;
        }
        search_wait_ = Glib::signal_timeout().connect([this, text] {
            controller_.search(text);
            return false;
        }, 600);
    });
    find_.signal_activate().connect([this] {
        search_wait_.disconnect();
        controller_.search(find_.get_text());
    });
    find_.signal_stop_search().connect([this] { picker_.popdown(); });
}

void ModelsPage::open_picker(bool images_only) {
    images_only_ = images_only;
    name_button_.popup();
    refresh_picker();
}

void ModelsPage::refresh_picker() {
    Controller& c = controller_;
    if (!picker_.get_visible()) return;
    images_row_.set_visible(images_only_);
    picker_note_.set_text(std::string(c.loaded().all().size() > 1 ? "" : "One model runs at a time. ") + "Picking one doesn't load it yet.");
    const std::string text = trim(find_.get_text());
    const model_card::Room room = c.room();
    std::vector<std::pair<ModelRow, std::string>> here;
    size_t others = 0;
    for (const LocalModel& model : c.local_models) {
        if (!model.startable()) {
            others += c.companions.count(model.path) ? 0 : 1;
            continue;
        }
        if (images_only_ && !c.declared(model).reads_images()) continue;
        ModelRow row = row_for(c, model, room);
        if (!contains_ci(row.name + " " + row.quant + " " + model.repository(), text)) continue;
        row.chosen = model.path == selected_;
        here.push_back({row, model.path});
    }
    // On Hugging Face: what the search found, or models that fit while this computer has none.
    const bool searching = text.size() >= 2;
    const bool suggesting = !searching && c.local_models.empty();
    if (suggesting) c.find_suggestions();
    const std::vector<models_view::Found>& hub = searching ? c.hub_found : c.suggestions;
    std::string print = text + (images_only_ ? "i" : "") + (c.hub_busy() ? "b" : "") + c.hub_problem + std::to_string(others);
    for (const auto& [row, path] : here) print += "|" + path + row.status + row.fit + (row.chosen ? "*" : "");
    if (searching || suggesting) {
        for (const models_view::Found& item : hub) print += "|" + item.id + item.build.file;
        print += hub_model() ? "|" + selected_ : "";
    }
    if (print == found_shown_) {
        for (const auto& [item, get] : hub_buttons_) {
            const auto [words, can_get] = c.get_words(item);
            if (get->get_label().raw() != words) get->set_label(words);
            get->set_sensitive(can_get);
        }
        return;
    }
    found_shown_ = print;
    hub_buttons_.clear();
    clear(found_);
    for (const auto& [row, path] : here) {
        found_.append(*model_row(row, 46, 106, [this, path = path] {
            picker_.popdown();
            select(path);
        }));
    }
    auto note = [&](const std::string& words) {
        auto* line = wrapped(words, {"mp-muted"});
        line->set_margin_start(12);
        line->set_margin_end(12);
        line->set_margin_top(6);
        line->set_margin_bottom(6);
        found_.append(*line);
    };
    if (here.empty() && !suggesting) note(images_only_ && text.empty() ? "No model on this computer says it reads images." : "Nothing on this computer matches that.");
    if (others > 0 && text.empty() && !images_only_) note(std::to_string(others) + (others == 1 ? " more file can't chat or write code. Files says why." : " more files can't chat or write code. Files says why."));
    if (!searching && !suggesting) return;
    auto* section = column(0);
    section->set_margin_start(2);
    section->set_margin_end(12);
    section->set_margin_top(8);
    auto* title = label("On Hugging Face", {"mp-note", "mp-strong"});
    title->set_margin_start(10);
    section->append(*title);
    for (const models_view::Found& item : hub) {
        auto* line = row(14, {"mp-hub-row"});
        auto* words = column(1);
        words->set_hexpand(true);
        words->append(*clipped(item.name, {"mp-strong"}));
        words->append(*clipped(item.fit + " · " + item.why, {"mp-small-text", "mp-muted"}));
        // The row opens the model on the card; Get downloads it straight away.
        auto* about = Gtk::make_managed<Gtk::Button>();
        about->set_child(*words);
        about->set_hexpand(true);
        about->add_css_class("mp-menu-row");
        if (hub::stand_in(item.repository, item.build).path == selected_) about->add_css_class("mp-chosen");
        accessible(*about, "See " + item.name + ". " + item.fit);
        about->signal_clicked().connect([this, item] {
            picker_.popdown();
            soon([this, item] { open_found(item); });
        });
        line->append(*about);
        const auto [get_text, can_get] = c.get_words(item);
        auto* get = button(get_text, [this, item] { soon([this, item] { controller_.fetch(item); }); }, false, can_get);
        get->add_css_class("mp-small-button");
        hub_buttons_.push_back({item, get});
        line->append(*get);
        section->append(*line);
    }
    if (c.hub_busy()) {
        auto* line = row(8);
        line->set_margin_top(10);
        line->set_margin_start(10);
        auto* spinner = Gtk::make_managed<Gtk::Spinner>();
        spinner->start();
        line->append(*spinner);
        line->append(*label(suggesting ? "Finding models that fit this computer…" : "Searching…", {"mp-muted"}));
        section->append(*line);
    } else if (hub.empty()) {
        auto* none = wrapped(!c.hub_problem.empty() ? c.hub_problem : suggesting ? "Type a name to search, such as Qwen coder." : "Nothing Mason can download matches that.", {"mp-muted"});
        none->set_margin_top(8);
        none->set_margin_start(10);
        section->append(*none);
    }
    if (searching) {
        auto* all = link("See all in Discover", [this, text] {
            picker_.popdown();
            soon([this, text] {
                show_page("discover");
                discover_->search(text);
            });
        });
        all->add_css_class("mp-link-13");
        all->set_halign(Gtk::Align::START);
        all->set_margin_start(10);
        all->set_margin_top(10);
        all->set_margin_bottom(4);
        section->append(*all);
    }
    found_.append(*section);
}

}  // namespace mason::app
