// Look, Match and the open page's width in the Design tab (docs/design/design-canvas.md §6 to §8). The rules are in
// core/design_look.hpp. The look being tried is one state here: the canvas, Flow and the open page all show it.
#include "window.hpp"

#include "design.hpp"
#include "design_look.hpp"
#include "saved_file.hpp"

#include <cmath>
#include <random>

#ifdef MASON_HAVE_WEBKIT
#include <webkit/webkit.h>
#endif

namespace mason::app {

#ifdef MASON_HAVE_WEBKIT
void set_frame_scale(GtkWidget* view, int width, int height, double scale);
#endif

namespace {

constexpr int kBarMargin = 16, kWidestBar = 1000;
constexpr int kFilmHeight = 64, kFilmGap = 10;
constexpr int kFilmRoom = 88;        ///< the row of pages with its padding
constexpr int kShortestFilmTab = 420;

/// Puts Look's token values on a page. A wave eases them; a slider does not.
const char* const kLookScript = R"JS((function (vars, ease) {
  const root = document.documentElement, held = window.__masonLook = window.__masonLook || { set: [], easing: 0 };
  if (ease && !matchMedia('(prefers-reduced-motion:reduce)').matches) {
    let sheet = root.querySelector('style[data-mason="look"]');
    if (!sheet) {
      sheet = document.createElement('style');
      sheet.setAttribute('data-mason', 'look');
      sheet.textContent = '*,*::before,*::after{transition:color .45s,background-color .45s,border-color .45s,fill .45s,box-shadow .45s,font-size .45s,padding .45s,margin .45s,gap .45s,border-radius .45s!important}';
      root.appendChild(sheet);
    }
    clearTimeout(held.easing);
    held.easing = setTimeout(() => sheet.remove(), 700);
  }
  for (const name of held.set) if (!(name in vars)) root.style.removeProperty(name);
  held.set = Object.keys(vars);
  for (const name of held.set) root.style.setProperty(name, vars[name]);
})(VARS, EASE);)JS";

Gtk::Label* look_words(const std::string& text, const char* css) {
    auto* made = Gtk::make_managed<Gtk::Label>(text);
    made->set_xalign(0);
    if (css && *css) made->add_css_class(css);
    return made;
}

void name_widget(Gtk::Widget& widget, const std::string& name) { gtk_accessible_update_property(GTK_ACCESSIBLE(widget.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, name.c_str(), -1); }

bool may_move() {
    const auto settings = Gtk::Settings::get_default();
    return settings && settings->property_gtk_enable_animations();
}

std::string hex_of(const GdkRGBA& colour) {
    char text[8];
    const auto part = [](float value) { return static_cast<int>(std::lround(std::clamp(value, 0.0F, 1.0F) * 255)); };
    std::snprintf(text, sizeof text, "#%02x%02x%02x", part(colour.red), part(colour.green), part(colour.blue));
    return text;
}

}  // namespace

// ---- §6 the bar ------------------------------------------------------------------------------------------------------

void MainWindow::build_design_look() {
    DesignLook& bar = design_look_;
    bar.card.add_css_class("design-look");
    bar.card.set_valign(Gtk::Align::END);
    bar.card.set_halign(Gtk::Align::CENTER);
    bar.card.set_margin_bottom(kBarMargin);
    bar.card.set_column_spacing(22);
    bar.card.set_row_spacing(10);
    bar.card.set_focusable(true);
    bar.card.set_visible(false);
    name_widget(bar.card, design::kLook);

    bar.colours.append(*look_words(design::kLookColours, "design-look-name"));
    bar.wells.set_size_request(-1, 32);
    bar.colours.append(bar.wells);
    const auto button = [](Gtk::Button& made, const char* text, bool primary) {
        made.set_label(text);
        made.add_css_class("header-button");
        made.add_css_class(primary ? "suggested-action" : "design-look-button");
        made.set_valign(Gtk::Align::END);
    };
    button(bar.shuffle, design::kShuffle, false);
    bar.shuffle.set_tooltip_text(std::string(design::kShuffle) + " · Space");
    button(bar.hold, design::kHoldForBefore, false);
    button(bar.reset, design::kResetLook, false);
    button(bar.keep, design::kKeepLook, true);
    bar.left.append(bar.colours);
    bar.left.append(bar.shuffle);
    bar.left.set_hexpand(true);
    bar.right.append(bar.hold);
    bar.right.append(bar.reset);
    bar.right.append(bar.keep);
    bar.right.set_halign(Gtk::Align::END);

    // The value is read from the slider in steps; the same step as the last one changes nothing.
    const auto slider = [this, &bar](DesignLookSlider& made, const char* name, double low, double high, double step, std::function<void(double)> apply) {
        made.view.append(*look_words(name, "design-look-name"));
        made.scale.set_range(low, high);
        made.scale.set_increments(step, step * 5);
        made.scale.set_draw_value(false);
        made.scale.set_size_request(96, 32);
        made.scale.set_hexpand(true);
        name_widget(made.scale, name);
        made.scale.signal_change_value().connect([this, &made, step, apply = std::move(apply)](Gtk::ScrollType, double value) {
            const auto range = made.scale.get_adjustment();
            value = std::clamp(std::round(value / step) * step, range->get_lower(), range->get_upper());
            apply(std::round(value * 1000) / 1000);
            design_look_changed(false);
            return false;
        }, false);
        made.view.append(made.scale);
        made.view.set_hexpand(true);
        bar.middle.append(made.view);
    };
    slider(bar.spacing, design::kSpacing, 0.6, 1.6, 0.02, [&bar](double value) { bar.state.spacing = value; });
    slider(bar.corners, design::kCorners, 0, 28, 1, [&bar](double value) {
        if (bar.look && value == bar.look->corner) bar.state.corners.reset();
        else bar.state.corners = value;
    });
    slider(bar.titles, design::kTitles, 0.75, 1.25, 0.01, [&bar](double value) { bar.state.titles = value; });
    bar.own_corners.set_text(design::kOwnCorners);
    bar.own_corners.add_css_class("design-look-own");
    bar.own_corners.set_xalign(0);
    bar.corners.view.append(bar.own_corners);
    bar.middle.set_homogeneous(true);
    bar.middle.set_hexpand(true);

    bar.shuffle.signal_clicked().connect([this] { shuffle_design_look(); });
    bar.reset.signal_clicked().connect([this] {
        design_look_.state = {};
        fill_design_look();
        send_design_look(true);
    });
    bar.keep.signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { keep_design_look(); }); });
    // Held with the mouse, the button is pressed until it is let go or the pointer leaves it. Space and Enter hold it too.
    bar.hold.signal_state_flags_changed().connect([this](Gtk::StateFlags) {
        hold_design_look((design_look_.hold.get_state_flags() & Gtk::StateFlags::ACTIVE) == Gtk::StateFlags::ACTIVE);
    });
    auto held = Gtk::EventControllerKey::create();
    held->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    const auto holds = [](guint key) { return key == GDK_KEY_space || key == GDK_KEY_KP_Space || key == GDK_KEY_Return || key == GDK_KEY_KP_Enter; };
    held->signal_key_pressed().connect([this, holds](guint key, guint, Gdk::ModifierType) {
        if (holds(key)) hold_design_look(true);
        return holds(key);
    }, false);
    held->signal_key_released().connect([this, holds](guint key, guint, Gdk::ModifierType) {
        if (holds(key)) hold_design_look(false);
    });
    bar.hold.add_controller(held);
    auto left = Gtk::EventControllerFocus::create();
    left->signal_leave().connect([this] { hold_design_look(false); });
    bar.hold.add_controller(left);
    design_over_.add_overlay(bar.card);
    // One row, two or three, as the tab gets narrower.
    design_scroll_.get_hadjustment()->property_page_size().signal_changed().connect([this] {
        if (design_look_.open) Glib::signal_idle().connect_once([this] { arrange_design_look(); });
    });
    // The open page is as large as fits, in height too.
    design_scroll_.get_vadjustment()->property_page_size().signal_changed().connect([this] {
        if (!design_focus_.empty()) relayout_design();
    });
}

void MainWindow::arrange_design_look() {
    DesignLook& bar = design_look_;
    if (!bar.open) return;
    const int width = std::min(kWidestBar, std::max(200, design_scroll_.get_width() - 2 * kBarMargin));
    const int shape = width >= 960 ? 0 : width >= 560 ? 1 : 2;
    if (shape != bar.shape) {
        for (Gtk::Widget* part : {static_cast<Gtk::Widget*>(&bar.left), static_cast<Gtk::Widget*>(&bar.middle), static_cast<Gtk::Widget*>(&bar.right)}) {
            if (part->get_parent()) bar.card.remove(*part);
        }
        bar.shape = shape;
        bar.left.set_hexpand(shape != 0);
        if (shape == 0) {
            bar.card.attach(bar.left, 0, 0);
            bar.card.attach(bar.middle, 1, 0);
            bar.card.attach(bar.right, 2, 0);
        } else if (shape == 1) {
            bar.card.attach(bar.left, 0, 0);
            bar.card.attach(bar.right, 1, 0);
            bar.card.attach(bar.middle, 0, 1, 2);
        } else {
            bar.card.attach(bar.left, 0, 0);
            bar.card.attach(bar.middle, 0, 1);
            bar.card.attach(bar.right, 0, 2);
        }
    }
    bar.card.set_size_request(width, -1);
    // The canvas can be scrolled until what is under the bar is clear of it.
    int least = 0, natural = 0, above = 0, below = 0;
    bar.card.measure(Gtk::Orientation::VERTICAL, width, least, natural, above, below);
    const int cover = natural + kBarMargin;
    if (cover == bar.cover) return;
    bar.cover = cover;
    if (design_board_.shown) lay_out_design_board(false);
    else relayout_design();
}

/// The design system and the findings are read again when the project's files changed.
void MainWindow::read_design_look() {
#ifdef MASON_HAVE_WEBKIT
    DesignLook& bar = design_look_;
    design::DesignState* state = controller_.design_state();
    if (!state) return;
    const auto snapshot = state->now();
    if (bar.project != state->project()) {
        // Another project's look is not this one's.
        open_design_look(false);
        bar.project = state->project();
        bar.snapshot.reset();
        design_parts_.clear();
        design_findings_.clear();
        design_pictures_.clear();
    }
    if (bar.snapshot == snapshot && bar.running == controller_.running) return;
    bar.snapshot = snapshot;
    bar.running = controller_.running;
    bar.look = design::look_of(*snapshot, state->project(), state->drawing());
    if (bar.look && !bar.look->any()) bar.look.reset();
    if (bar.open && !bar.look) open_design_look(false);
    if (bar.open) {
        fill_design_look();
        if (bar.state.changed()) send_design_look(false);
    }
    read_design_match();
#endif
}

void MainWindow::fill_design_look() {
    DesignLook& bar = design_look_;
    if (!bar.look) return;
    const design::Look& look = *bar.look;
    bar.colours.set_visible(!look.colours.empty());
    bar.shuffle.set_visible(!look.colours.empty());
    bar.spacing.view.set_visible(!look.spaces.empty());
    bar.titles.view.set_visible(!look.sizes.empty());
    bar.corners.view.set_visible(!look.corners.empty() || look.own_corners);
    bar.corners.scale.set_visible(!look.corners.empty());
    bar.own_corners.set_visible(look.own_corners);
    bar.corners.scale.set_range(0, std::max(28.0, look.corner));
    bar.spacing.scale.set_value(bar.state.spacing);
    bar.titles.scale.set_value(bar.state.titles);
    bar.corners.scale.set_value(bar.state.corners.value_or(look.corner));
    clear(bar.wells);
    for (const design::Colours& family : look.colours) bar.wells.append(*design_look_well(family));
    ready_design_look();
}

void MainWindow::ready_design_look() {
    const bool changed = design_look_.state.changed();
    design_look_.reset.set_sensitive(changed);
    design_look_.hold.set_sensitive(changed);
    design_look_.keep.set_sensitive(changed && !controller_.running);
}

/// A colour of the bar: a square that opens the colour picker. The pages follow the picker as it moves.
Gtk::Widget* MainWindow::design_look_well(const design::Colours& family) {
    auto* well = Gtk::make_managed<Gtk::MenuButton>();
    well->add_css_class("flat");
    well->add_css_class("design-look-well");
    well->set_valign(Gtk::Align::CENTER);
    well->set_tooltip_text(family.label);
    auto* square = Gtk::make_managed<Gtk::DrawingArea>();
    square->set_content_width(28);
    square->set_content_height(28);
    square->set_draw_func([this, family](const Cairo::RefPtr<Cairo::Context>& cr, int width, int height) {
        if (!design_look_.look) return;
        Gdk::RGBA colour;
        colour.set(design_look_.look->shown(family, design_look_.state));
        const double r = 6;
        cr->arc(width - r, r, r, -M_PI / 2, 0);
        cr->arc(width - r, height - r, r, 0, M_PI / 2);
        cr->arc(r, height - r, r, M_PI / 2, M_PI);
        cr->arc(r, r, r, M_PI, 3 * M_PI / 2);
        cr->close_path();
        cr->set_source_rgb(colour.get_red(), colour.get_green(), colour.get_blue());
        cr->fill_preserve();
        cr->set_source_rgba(0.5, 0.5, 0.5, 0.3);
        cr->clip();
        cr->set_line_width(2);
        cr->rectangle(0, 0, width, height);
        cr->stroke();
    });
    well->set_child(*square);
    const auto say = [this, well, family] { name_widget(*well, family.label + " colour, " + design_look_.look->shown(family, design_look_.state)); };
    say();
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    popover->set_position(Gtk::PositionType::TOP);
    popover->signal_show().connect([this, popover, square, family, say] {
        if (popover->get_child() || !design_look_.look) return;
        G_GNUC_BEGIN_IGNORE_DEPRECATIONS
        // The colour dialog reports a colour only once it is closed; this widget reports each one while it is dragged.
        GtkWidget* picker = gtk_color_chooser_widget_new();
        gtk_color_chooser_set_use_alpha(GTK_COLOR_CHOOSER(picker), FALSE);
        GdkRGBA now;
        gdk_rgba_parse(&now, design_look_.look->shown(family, design_look_.state).c_str());
        gtk_color_chooser_set_rgba(GTK_COLOR_CHOOSER(picker), &now);
        g_object_set(picker, "show-editor", TRUE, nullptr);
        G_GNUC_END_IGNORE_DEPRECATIONS
        auto* held = Glib::wrap(picker);
        held->set_margin(8);
        popover->set_child(*held);
        g_signal_connect_data(picker, "notify::rgba", G_CALLBACK(+[](GtkWidget* source, GParamSpec*, gpointer data) {
            GdkRGBA colour;
            G_GNUC_BEGIN_IGNORE_DEPRECATIONS
            gtk_color_chooser_get_rgba(GTK_COLOR_CHOOSER(source), &colour);
            G_GNUC_END_IGNORE_DEPRECATIONS
            (*static_cast<std::function<void(const std::string&)>*>(data))(hex_of(colour));
        }), new std::function<void(const std::string&)>([this, square, family, say](const std::string& hex) {
            if (!design_look_.look || design_look_.look->shown(family, design_look_.state) == hex) return;
            design_look_.state.colours[family.base] = hex;
            square->queue_draw();
            say();
            design_look_changed(false);
        }), +[](gpointer data, GClosure*) { delete static_cast<std::function<void(const std::string&)>*>(data); }, G_CONNECT_DEFAULT);
    });
    well->set_popover(*popover);
    return well;
}

void MainWindow::open_design_look(bool open) {
    DesignLook& bar = design_look_;
    if (open == bar.open || (open && !bar.look)) return;
    bar.open = open;
    if (open) {
        // Knobs and Look change the same tokens: one at a time.
        if (design_tool_ == "knobs") {
            design_tool_.clear();
            if (design::DesignState* state = controller_.design_state()) {
                state->reset_knobs(design_focus_);
                if (bar.snapshot && bar.snapshot->system) state->reset_knobs(bar.snapshot->system->tokens_path());
            }
        }
        fill_design_look();
    } else {
        const bool changed = bar.state.changed();
        bar.state = {};
        bar.before = false;
        if (changed) send_design_look(true);
    }
    bar.card.set_visible(open);
    if (open) {
        arrange_design_look();
        // Space shuffles from here on.
        bar.card.grab_focus();
    } else {
        bar.cover = 0;
        if (design_board_.shown) lay_out_design_board(false);
    }
}

void MainWindow::shuffle_design_look() {
    DesignLook& bar = design_look_;
    if (!bar.open || !bar.look || bar.look->colours.empty()) return;
    static std::mt19937 chance{std::random_device{}()};
    const double angle = std::uniform_real_distribution<double>(0, 360)(chance);
    bar.state = bar.look->shuffled(bar.state, angle, std::uniform_int_distribution<int>(0, 3)(chance));
    fill_design_look();
    send_design_look(true);
}

void MainWindow::hold_design_look(bool on) {
    if (design_look_.before == on) return;
    design_look_.before = on;
    send_design_look(false);
}

void MainWindow::design_look_changed(bool wave) {
    ready_design_look();
    if (design_look_.sending.connected()) return;
    // A slider moves faster than twenty pages can follow: they get its latest value 30 times a second.
    design_look_.sending = Glib::signal_timeout().connect([this, wave] {
        send_design_look(wave);
        return false;
    }, 33);
}

std::string MainWindow::design_look_script(bool ease) const {
    json vars = json::object();
    if (design_look_.look && !design_look_.before) {
        for (const auto& [name, value] : design_look_.look->changes(design_look_.state)) vars[name] = value;
    }
    return replace_all(replace_all(kLookScript, "EASE", ease ? "true" : "false"), "VARS", vars.dump());
}

/// Every page shown gets the look. A wave starts in the middle of the canvas and reaches its edges in 0.7 seconds.
void MainWindow::send_design_look(bool wave) {
#ifdef MASON_HAVE_WEBKIT
    const auto run = [](GtkWidget* view, const std::string& script) {
        if (view) webkit_web_view_evaluate_javascript(WEBKIT_WEB_VIEW(view), script.c_str(), -1, nullptr, nullptr, nullptr, nullptr, nullptr);
    };
    wave = wave && may_move();
    const std::string now = design_look_script(wave);
    for (const auto& [path, tile] : design_tiles_) run(tile.view, now);
    const double top = design_scroll_.get_vadjustment()->get_value(), middle_x = design_scroll_.get_width() / 2.0, middle_y = design_scroll_.get_height() / 2.0;
    for (const auto& [name, card] : design_board_.cards) {
        const auto item = design_board_.items.find("card|" + name);
        if (!wave || !design_board_.shown || item == design_board_.items.end()) {
            run(card.tile.view, now);
            continue;
        }
        const double away = std::hypot(item->second.x + card.width / 2.0 - middle_x, item->second.y + card.height / 2.0 - top - middle_y);
        // The values are read when the wave arrives, so a slider moved meanwhile is not undone.
        Glib::signal_timeout().connect_once([this, path = name, run, alive = std::weak_ptr<bool>(design_alive_)] {
            if (alive.expired()) return;
            const auto card = design_board_.cards.find(path);
            if (card != design_board_.cards.end()) run(card->second.tile.view, design_look_script(true));
        }, static_cast<unsigned>(std::min(700.0, away * 0.8)));
    }
#else
    (void)wave;
#endif
}

void MainWindow::keep_design_look() {
    DesignLook& bar = design_look_;
    if (!bar.look || !bar.snapshot || !bar.snapshot->system) return;
    const design::Values values = bar.look->changes(bar.state);
    if (values.empty()) return;
    const std::string file = bar.snapshot->system->tokens_path();
    // The pages keep the values they show until they are read again with the file's own.
    const design::LookState tried = std::exchange(bar.state, {});
    int kept = 0;
    if (!controller_.design_change([&](Session& session) { kept = design::keep_look(Workspace(session.workspace), session, file, values); })) {
        bar.state = tried;
        send_design_look(false);
        return;
    }
    controller_.notice.emit(design::kept_look(kept, fs::path(file).filename().string()));
    open_design_look(false);
    design_shown_.clear();
    refresh_design();
}

Gtk::Widget* MainWindow::design_look_toggle() {
    auto* look = Gtk::make_managed<Gtk::ToggleButton>(design::kLook);
    look->add_css_class("panel-tab");
    if (design_look_.open) look->add_css_class("panel-tab-selected");
    look->set_active(design_look_.open);
    look->set_tooltip_text("Try colours, spacing, corners and title sizes on every page");
    look->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            open_design_look(!design_look_.open);
            design_shown_.clear();
            refresh_design();
        });
    });
    return look;
}

/// Space shuffles and Esc closes while the bar is open; Left and Right open the page before and after the open one.
bool MainWindow::design_look_key(guint key) {
    const bool typing = design_tool_ == "text" || design_tool_ == "comment";
    if (design_look_.open && !typing && key == GDK_KEY_space) {
        shuffle_design_look();
        return true;
    }
    if (design_look_.open && key == GDK_KEY_Escape) {
        Glib::signal_idle().connect_once([this] {
            open_design_look(false);
            design_shown_.clear();
            refresh_design();
        });
        return true;
    }
    if (design_focus_.empty() || !design_tool_.empty() || (key != GDK_KEY_Left && key != GDK_KEY_Right)) return false;
    const std::vector<design::Card> group = design_group(design_focus_);
    const auto at = std::find_if(group.begin(), group.end(), [this](const design::Card& card) { return card.path == design_focus_; });
    if (at != group.end() && (key == GDK_KEY_Left ? at != group.begin() : at + 1 != group.end())) focus_design((key == GDK_KEY_Left ? at - 1 : at + 1)->path);
    return true;
}

// ---- §7 Match ----------------------------------------------------------------------------------------------------------

/// What a page on the canvas measured. The report is bound to its view, never to a path the page supplies.
void MainWindow::design_parts_measured(GtkWidget* view, const std::string& report) {
    for (const auto& [path, card] : design_board_.cards) {
        if (card.tile.view != view || card.drawing) continue;
        const std::optional<design::Parts> parts = design::parts_of(json::parse(report, nullptr, false));
        if (!parts) return;
        design_parts_[path] = *parts;
        // Pages finish loading together: the findings are worked out once for all of them.
        if (design_matching_.connected()) return;
        design_matching_ = Glib::signal_timeout().connect([this] {
            read_design_match();
            return false;
        }, 80);
        return;
    }
}

void MainWindow::read_design_match() {
    design::DesignState* state = controller_.design_state();
    design_findings_.clear();
    if (state && !controller_.running && !design_board_.list.empty()) design_findings_ = design::matches_of(*state->now(), state->project(), design_board_.list, design_parts_, design_look_.look);
    show_design_match();
}

/// `2 to match`, which opens the list, or `✓ All match`. Said once every page that can be compared has been measured.
void MainWindow::show_design_match() {
    if (!design_match_) return;
    std::map<std::string, std::vector<std::string>> groups;
    for (const design::Card& card : design_board_.list) {
        if (!card.size.empty() && !card.waiting) groups[card.group].push_back(card.path);
    }
    bool any = false, ready = true;
    for (const auto& [name, paths] : groups) {
        if (paths.size() < 2) continue;
        any = true;
        ready = ready && std::all_of(paths.begin(), paths.end(), [this](const std::string& path) { return design_parts_.count(path) > 0; });
    }
    const bool said = any && ready && !controller_.running, found = !design_findings_.empty();
    design_all_match_->set_visible(said && !found);
    design_match_->set_visible(said && found);
    if (found) {
        // As its child, and not its label: a label brings an arrow.
        design_match_->set_child(*look_words(design::to_match(design_findings_.size()), ""));
        name_widget(*design_match_, design::to_match(design_findings_.size()));
    }
    if (auto* popover = design_match_->get_popover(); popover && popover->get_visible()) {
        if (found && said) fill_design_match();
        else popover->popdown();
    }
}

void MainWindow::add_design_match() {
    design_all_match_ = look_words(design::kAllMatch, "design-all-match");
    design_all_match_->set_visible(false);
    design_row_.append(*design_all_match_);
    design_match_ = Gtk::make_managed<Gtk::MenuButton>();
    design_match_->add_css_class("flat");
    design_match_->add_css_class("design-match");
    design_match_->set_visible(false);
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    popover->signal_show().connect([this] { fill_design_match(); });
    popover->signal_closed().connect([this] { mark_design_cards({}); });
    design_match_->set_popover(*popover);
    design_row_.append(*design_match_);
    show_design_match();
}

void MainWindow::fill_design_match() {
    auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 14);
    list->set_margin(8);
    list->set_size_request(320, -1);
    std::set<std::string> odd;
    for (const design::Finding& finding : design_findings_) {
        odd.insert(finding.odd.begin(), finding.odd.end());
        if (list->get_first_child()) list->append(*Gtk::make_managed<Gtk::Separator>());
        auto* section = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
        section->append(*look_words(finding.title, "design-match-title"));
        auto* detail = look_words(finding.detail, "design-match-detail");
        detail->set_wrap(true);
        detail->set_max_width_chars(44);
        section->append(*detail);
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        row->set_margin_top(6);
        const auto act = [&](const std::string& text, const char* css, bool sensitive, std::function<void()> run) {
            auto* button = Gtk::make_managed<Gtk::Button>(text);
            button->add_css_class("result-action");
            if (css && *css) button->add_css_class(css);
            button->set_sensitive(sensitive);
            name_widget(*button, text + ", " + finding.title);
            button->signal_clicked().connect([run = std::move(run)] { Glib::signal_idle().connect_once(run); });
            row->append(*button);
        };
        for (size_t i = 0; i < finding.uses.size(); i++) {
            act(finding.uses[i].label, i ? "" : "suggested-action", !controller_.running, [this, use = finding.uses[i]] {
                if (design_match_ && design_match_->get_popover()) design_match_->get_popover()->popdown();
                std::string said;
                if (controller_.design_change([&](Session& session) { said = design::use_match(Workspace(session.workspace), session, use); })) controller_.notice.emit(said);
            });
        }
        if (finding.uses.empty()) {
            act(design::kAskToMatch, "", true, [this, request = finding.request] {
                if (design_match_ && design_match_->get_popover()) design_match_->get_popover()->popdown();
                add_to_message(request);
            });
        }
        act(design::kLeaveIt, "flat", true, [this, key = finding.key] {
            design::DesignState* state = controller_.design_state();
            if (!state) return;
            try {
                design::leave_match(state->project(), key);
            } catch (const saved_file::Refused& error) {
                controller_.notice.emit(error.what());
            } catch (const std::exception&) {
                controller_.notice.emit("Mason could not save that in the project's .mason folder.");
            }
            read_design_match();
        });
        section->append(*row);
        list->append(*section);
    }
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    scroll->set_propagate_natural_height(true);
    scroll->set_max_content_height(440);
    scroll->set_child(*list);
    design_match_->get_popover()->set_child(*scroll);
    mark_design_cards(odd);
}

/// The pages that differ are outlined while the list is open, and the first is brought into view when none is.
void MainWindow::mark_design_cards(const std::set<std::string>& odd) {
    const auto along = design_scroll_.get_vadjustment();
    const double top = along->get_value(), page = along->get_page_size();
    double first = -1;
    bool seen = odd.empty();
    for (auto& [path, card] : design_board_.cards) {
        if (!odd.count(path)) {
            card.tile.overlay->remove_css_class("design-card-odd");
            continue;
        }
        card.tile.overlay->add_css_class("design-card-odd");
        const double y = design_board_.items.at("card|" + path).to_y;
        seen = seen || (y >= top && y + 40 < top + page);
        if (first < 0 || y < first) first = y;
    }
    if (!seen && first >= 0) along->set_value(std::max(0.0, first - 60));
}

/// Adds a request to what is in the message box; the user sends it.
void MainWindow::add_to_message(const std::string& request) {
    std::string text = draft_.get_buffer()->get_text();
    while (!text.empty() && std::isspace(static_cast<unsigned char>(text.back()))) text.pop_back();
    draft_.get_buffer()->set_text(text.empty() ? request : text + "\n" + request);
    draft_.get_buffer()->place_cursor(draft_.get_buffer()->end());
    draft_.grab_focus();
}

// ---- §8 the open page -----------------------------------------------------------------------------------------------------

/// The cards the canvas would have, also when a frame was opened without it.
std::vector<design::Card> MainWindow::design_card_list() {
    design::DesignState* state = controller_.design_state();
    if (!state) return {};
    const auto snapshot = state->now();
    std::vector<design::Frame> frames = design_frames(*snapshot);
    std::erase_if(frames, [](const design::Frame& frame) { return !frame.variant_of.empty(); });
    return design::cards(frames, snapshot->folder, design::start_frame(*snapshot));
}

std::vector<design::Card> MainWindow::design_group(const std::string& path) {
    std::vector<design::Card> cards = design_card_list();
    const auto own = std::find_if(cards.begin(), cards.end(), [&](const design::Card& card) { return card.path == path; });
    if (own == cards.end()) return {};
    const std::string group = own->group;
    std::erase_if(cards, [&](const design::Card& card) { return card.group != group; });
    return cards;
}

/// Opens another page in place of the open one.
void MainWindow::focus_design(const std::string& path) {
    Glib::signal_idle().connect_once([this, path] {
        design_version_.clear();
        design_version_before_ = false;
        design_selected_.clear();
        open_design(path);
        design_scroll_.grab_focus();
    });
}

/// `Desktop · Phone`: the sizes the open page is drawn in.
Gtk::Widget* MainWindow::design_size_switch(const std::string& path) {
    std::vector<design::Card> cards = design_card_list();
    const auto own = std::find_if(cards.begin(), cards.end(), [&](const design::Card& card) { return card.path == path; });
    if (own == cards.end() || own->page.empty() || own->size.empty()) return nullptr;
    const std::string page = own->page;
    std::erase_if(cards, [&](const design::Card& card) { return card.page != page || card.size.empty(); });
    if (cards.size() < 2) return nullptr;
    auto* sizes = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
    sizes->add_css_class("segmented");
    sizes->set_valign(Gtk::Align::CENTER);
    sizes->set_margin_start(8);
    for (const design::Card& card : cards) {
        auto* size = Gtk::make_managed<Gtk::ToggleButton>(card.size);
        size->add_css_class("segment");
        size->set_active(card.path == path);
        size->signal_clicked().connect([this, size, there = card.path, on = card.path == path] {
            if (on) size->set_active(true);
            else focus_design(there);
        });
        sizes->append(*size);
    }
    return sizes;
}

/// The room an open page has: the tab without the row of pages, which is there or not, and without the Look bar.
int MainWindow::design_open_height() const {
    const int shown = design_scroll_.get_height();
    return shown <= 1 ? 0 : shown + (design_film_.get_visible() ? design_film_.get_height() : 0);
}

/// The largest scale, up to 100%, at which a page of this size fits with its caption.
double MainWindow::design_open_fit(int width, int height) const {
    const DesignOpen& open = design_open_;
    double fit = std::min(1.0, (open.room - (open.sized ? 40.0 : 0.0)) / width);
    // History has its versions under the page: the tab scrolls there.
    if (const int high = design_open_height(); high && !design_history_) fit = std::min(fit, std::max(120.0, high - (open.film ? kFilmRoom : 0) - design_look_.cover - 64.0) / height);
    return fit;
}

/// What the open page's caption says: `home.html · 390×900 · runs 116 px off the edge`.
std::string MainWindow::design_open_caption(const design::Frame& frame) const {
    std::string text = frame.name() + " · " + frame.size();
    if (!design_open_.sized || frame.path != design_open_.frame.path || design_open_.over < 0) return text;
    if (design_open_.over > 1) return text + " · " + design::runs_off(design_open_.over);
    return design_open_.width != design_open_.frame.width ? text + " · " + design::kFits : text;
}

void MainWindow::design_over_measured(GtkWidget* view, int over) {
    const auto tile = design_tiles_.find(design_focus_);
    if (tile == design_tiles_.end() || tile->second.view != view) return;
    design_open_.over = std::max(0, over);
    say_design_width();
}

void MainWindow::say_design_width() {
    const auto tile = design_tiles_.find(design_focus_);
    if (tile == design_tiles_.end() || design_open_.frame.path != design_focus_) return;
    design::Frame shown = design_open_.frame;
    shown.width = design_open_.width;
    if (tile->second.caption && !tile->second.progress) tile->second.caption->set_text(design_open_caption(shown));
    if (design_zoom_button_) design_zoom_button_->set_label(std::to_string(static_cast<int>(std::lround(tile->second.scale * 100))) + "%");
    if (!design_open_.grip) return;
    gtk_accessible_update_property(GTK_ACCESSIBLE(design_open_.grip->gobj()), GTK_ACCESSIBLE_PROPERTY_VALUE_MIN, 320.0, GTK_ACCESSIBLE_PROPERTY_VALUE_MAX,
                                   static_cast<double>(std::max(1440, design_open_.frame.width)), GTK_ACCESSIBLE_PROPERTY_VALUE_NOW, static_cast<double>(design_open_.width), -1);
}

/// Shows the open page at another width, in the page already loaded. `largest` is the scale it may not grow past.
void MainWindow::set_design_width(double width, double largest) {
#ifdef MASON_HAVE_WEBKIT
    const auto found = design_tiles_.find(design_focus_);
    if (found == design_tiles_.end() || !design_open_.sized || design_open_.frame.path != design_focus_) return;
    DesignTile& tile = found->second;
    design_open_.width = design::stretched_width(width, design_open_.frame.width);
    design_zoom_ = 0;
    tile.page_width = design_open_.width;
    tile.scale = std::min(largest, design_open_fit(tile.page_width, tile.page_height));
    tile.width = std::max(1, static_cast<int>(std::lround(tile.page_width * tile.scale)));
    tile.height = std::max(1, static_cast<int>(std::lround(tile.page_height * tile.scale)));
    set_frame_scale(tile.view, tile.page_width, tile.page_height, tile.scale);
    tile.clip->set_size_request(tile.width, tile.height);
    tile.overlay->set_size_request(tile.width, tile.height);
    design_fit_ = design_draw_scale_ = tile.scale;
    for (const DesignPin& pin : design_open_.pins) {
        pin.label->set_margin_start(std::max(0, static_cast<int>(pin.x * tile.scale) - 10));
        pin.label->set_margin_top(std::max(0, static_cast<int>(pin.y * tile.scale) - 10));
    }
    say_design_width();
#else
    (void)width;
    (void)largest;
#endif
}

/// The handle at the page's right edge.
Gtk::Widget* MainWindow::design_grip() {
    auto* grip = Glib::wrap(GTK_WIDGET(g_object_new(GTK_TYPE_BOX, "accessible-role", GTK_ACCESSIBLE_ROLE_SLIDER, nullptr)));
    Gtk::manage(grip);
    grip->add_css_class("design-grip");
    grip->set_size_request(12, 72);
    grip->set_margin_start(8);
    grip->set_valign(Gtk::Align::CENTER);
    grip->set_focusable(true);
    grip->set_cursor(Gdk::Cursor::create("ew-resize"));
    grip->set_tooltip_text(design::kPageWidth);
    name_widget(*grip, design::kPageWidth);
    auto keys = Gtk::EventControllerKey::create();
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType) {
        const int by = key == GDK_KEY_Left || key == GDK_KEY_Down ? -20 : key == GDK_KEY_Right || key == GDK_KEY_Up ? 20 : 0;
        if (by) set_design_width(design_open_.width + by, 1);
        return by != 0;
    }, false);
    grip->add_controller(keys);
    return design_open_.grip = grip;
}

/// The drag is followed on the tab, which stays still, and not on the handle, which moves with the page.
void MainWindow::build_design_grip() {
    auto drag = Gtk::GestureDrag::create();
    drag->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    drag->signal_drag_begin().connect([this, gesture = drag.get()](double x, double y) {
        double gx = 0, gy = 0;
        Gtk::Widget* grip = design_board_.shown ? nullptr : design_open_.grip;
        // A little wider than it looks, so it is easy to catch.
        if (!grip || !design_over_.translate_coordinates(*grip, x, y, gx, gy) || gx < -4 || gx > grip->get_width() + 8 || gy < -8 || gy > grip->get_height() + 8) {
            gesture->set_state(Gtk::EventSequenceState::DENIED);
            return;
        }
        gesture->set_state(Gtk::EventSequenceState::CLAIMED);
        grip->grab_focus();
        grip->add_css_class("design-grip-on");
        const gint64 now = g_get_monotonic_time();
        int slowest = 400;
        g_object_get(gtk_settings_get_default(), "gtk-double-click-time", &slowest, nullptr);
        const bool twice = now - std::exchange(design_open_.pressed, now) < slowest * gint64{1000};
        const auto tile = design_tiles_.find(design_focus_);
        design_open_.from = design_open_.width;
        design_open_.from_scale = tile == design_tiles_.end() ? 0 : tile->second.scale;
        if (!twice) return;
        design_open_.from_scale = 0;
        set_design_width(design_open_.frame.width, 1);
    });
    drag->signal_drag_update().connect([this](double dx, double) {
        // The page stays in the middle, so its edge follows the pointer at twice the change.
        if (design_open_.from_scale > 0 && std::abs(dx) >= 1) set_design_width(design_open_.from + dx * 2 / design_open_.from_scale, design_open_.from_scale);
    });
    drag->signal_drag_end().connect([this](double dx, double) {
        if (design_open_.grip) design_open_.grip->remove_css_class("design-grip-on");
        if (design_open_.from_scale > 0 && std::abs(dx) >= 1) set_design_width(design_open_.width, 1);
        design_open_.from_scale = 0;
    });
    design_over_.add_controller(drag);
    // A click on the canvas brings the keyboard to it: Left and Right, Space and F work from there on.
    auto press = Gtk::GestureClick::create();
    press->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    press->signal_pressed().connect([this](int, double, double) {
        GtkWidget* own = GTK_WIDGET(design_.gobj());
        GtkRoot* root = gtk_widget_get_root(own);
        GtkWidget* focused = root ? gtk_root_get_focus(root) : nullptr;
        if (!focused || !gtk_widget_is_ancestor(focused, own)) design_scroll_.grab_focus();
    });
    design_over_.add_controller(press);
}

/// The pages of the open page's group, in a row under it: as many as fit, nearest first, in the canvas's order.
std::vector<design::Card> MainWindow::design_film_cards(const std::string& path) {
#ifdef MASON_HAVE_WEBKIT
    if (path.empty() || design_history_ || design_look_.open || design_tool_ == "variants" || design_open_height() <= kShortestFilmTab) return {};
    const std::vector<design::Card> all = design_group(path);
    const auto own = std::find_if(all.begin(), all.end(), [&](const design::Card& card) { return card.path == path; });
    if (all.size() < 2 || own == all.end()) return {};
    const int room = design_scroll_.get_width() - 48;
    size_t before = static_cast<size_t>(own - all.begin()), after = before + 1;
    std::vector<design::Card> film;
    int used = -kFilmGap;
    const auto add = [&](const design::Card& card, bool front) {
        const int width = kFilmGap + film_width(card);
        if (used + width > room) return false;
        used += width;
        film.insert(front ? film.begin() : film.end(), card);
        return true;
    };
    for (bool any = true; any && (before > 0 || after < all.size());) {
        any = false;
        if (after < all.size() && add(all[after], false)) {
            after++;
            any = true;
        }
        if (before > 0 && add(all[before - 1], true)) {
            before--;
            any = true;
        }
    }
    return film;
#else
    (void)path;
    return {};
#endif
}

int MainWindow::film_width(const design::Card& card) { return static_cast<int>(std::lround(kFilmHeight * std::clamp(static_cast<double>(card.width) / card.height, 0.4, 1.8))); }

void MainWindow::fill_design_film() {
    design_picturing_ = {};
    design_picture_stop_.disconnect();
    clear(design_film_);
    design_film_pages_.clear();
    const std::vector<design::Card> cards = design_film_cards(design_focus_);
    design_film_.set_visible(!cards.empty());
    for (const design::Card& card : cards) {
        auto* page = Gtk::make_managed<Gtk::Button>();
        page->add_css_class("flat");
        page->add_css_class("design-film-page");
        page->set_size_request(film_width(card), kFilmHeight);
        page->set_overflow(Gtk::Overflow::HIDDEN);
        page->set_valign(Gtk::Align::CENTER);
        page->set_tooltip_text(card.title);
        name_widget(*page, card.title);
        page->signal_clicked().connect([this, path = card.path] { focus_design(path); });
        design_film_.append(*page);
        design_film_pages_[card.path] = page;
        if (const auto picture = design_pictures_.find(card.path); picture != design_pictures_.end()) show_design_picture(card.path);
    }
    next_design_picture();
}

void MainWindow::show_design_picture(const std::string& path) {
    const auto page = design_film_pages_.find(path);
    const auto made = design_pictures_.find(path);
    if (page == design_film_pages_.end() || made == design_pictures_.end() || !made->second) return;
    auto* picture = Gtk::make_managed<Gtk::Picture>();
    picture->set_paintable(made->second);
    picture->set_can_shrink(true);
    picture->set_content_fit(Gtk::ContentFit::COVER);
    page->second->set_child(*picture);
}

/// A web view costs too much memory for a small picture (§9): each page is loaded once, one at a time, and its picture kept.
void MainWindow::next_design_picture() {
#ifdef MASON_HAVE_WEBKIT
    if (design_picturing_.view) return;
    design::DesignState* state = controller_.design_state();
    if (!state) return;
    const auto snapshot = state->now();
    const std::map<std::string, std::string> drawing = state->drawing();
    for (const auto& [path, page] : design_film_pages_) {
        const design::Frame* frame = snapshot->find(path);
        if (!frame || design_pictures_.count(path) || drawing.count(path)) continue;
        DesignTile& tile = design_picturing_;
        tile.path = path;
        tile.page_width = frame->width;
        tile.page_height = frame->height;
        auto* sheet = design_sheet(tile, *frame, false);
        sheet->set_can_target(false);
        sheet->remove_css_class("design-frame");
        const double scale = static_cast<double>(page->get_width() > 1 ? page->get_width() : kFilmHeight) / frame->width;
        set_frame_scale(tile.view, frame->width, frame->height, scale);
        tile.clip->set_size_request(1, 1);
        page->set_child(*sheet);
        g_signal_connect(tile.view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer self) {
            if (event != WEBKIT_LOAD_FINISHED) return;
            // Its fonts and first frame are drawn a moment after the load ends.
            auto* window = static_cast<MainWindow*>(self);
            window->design_picture_stop_.disconnect();
            window->design_picture_stop_ = Glib::signal_timeout().connect([window, web] {
                window->take_design_picture(GTK_WIDGET(web));
                return false;
            }, 200);
        }), this);
        // A page that never finishes does not hold up the others.
        design_picture_stop_ = Glib::signal_timeout().connect([this, path] {
            design_pictures_[path] = {};
            design_picturing_ = {};
            next_design_picture();
            return false;
        }, 8000);
        load_design_tile(tile, "");
        return;
    }
#endif
}

void MainWindow::take_design_picture(GtkWidget* view) {
#ifdef MASON_HAVE_WEBKIT
    if (design_picturing_.view != view) return;
    struct Taking {
        MainWindow* window;
        std::string path;
        std::weak_ptr<bool> alive;
    };
    webkit_web_view_get_snapshot(WEBKIT_WEB_VIEW(view), WEBKIT_SNAPSHOT_REGION_VISIBLE, WEBKIT_SNAPSHOT_OPTIONS_NONE, nullptr, +[](GObject* source, GAsyncResult* result, gpointer data) {
        const std::unique_ptr<Taking> taking(static_cast<Taking*>(data));
        GdkTexture* full = webkit_web_view_get_snapshot_finish(WEBKIT_WEB_VIEW(source), result, nullptr);
        if (taking->alive.expired() || taking->window->design_picturing_.view != GTK_WIDGET(source)) {
            g_clear_object(&full);
            return;
        }
        MainWindow& window = *taking->window;
        Glib::RefPtr<Gdk::Texture> small;
        if (full) {
            // Kept at three times its size on screen, not the page's own: a few hundred kilobytes and still sharp.
            const int width = gdk_texture_get_width(full), height = gdk_texture_get_height(full);
            auto page = Cairo::ImageSurface::create(Cairo::Surface::Format::ARGB32, width, height);
            gdk_texture_download(full, page->get_data(), static_cast<gsize>(page->get_stride()));
            page->mark_dirty();
            const double scale = std::min(1.0, 3.0 * kFilmHeight / height);
            auto picture = Cairo::ImageSurface::create(Cairo::Surface::Format::ARGB32, std::max(1, static_cast<int>(width * scale)), std::max(1, static_cast<int>(height * scale)));
            auto cr = Cairo::Context::create(picture);
            cr->scale(scale, scale);
            cr->set_source(page, 0, 0);
            cairo_pattern_set_filter(cairo_get_source(cr->cobj()), CAIRO_FILTER_BEST);
            cr->paint();
            picture->flush();
            auto bytes = Glib::Bytes::create(picture->get_data(), static_cast<gsize>(picture->get_stride()) * static_cast<gsize>(picture->get_height()));
            small = Gdk::MemoryTexture::create(picture->get_width(), picture->get_height(), Gdk::MemoryTexture::Format::B8G8R8A8_PREMULTIPLIED, bytes, static_cast<gsize>(picture->get_stride()));
            g_object_unref(full);
        }
        window.design_pictures_[taking->path] = small;
        window.design_picturing_ = {};
        if (const auto page = window.design_film_pages_.find(taking->path); page != window.design_film_pages_.end()) page->second->unset_child();
        window.show_design_picture(taking->path);
        window.next_design_picture();
    }, new Taking{this, design_picturing_.path, design_alive_});
#else
    (void)view;
#endif
}

}  // namespace mason::app
