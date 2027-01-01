// Small pieces Discover's pages share, beside the Models page's own (models_parts.hpp).
#pragma once
#include "models_page.hpp"
#include "models_parts.hpp"

namespace mason::app::parts {

/// Equal columns, as many in a row as `across`.
inline Gtk::Grid* even(int across, int spacing, const std::vector<Gtk::Widget*>& items) {
    auto* grid = Gtk::make_managed<Gtk::Grid>();
    grid->set_column_homogeneous(true);
    grid->set_column_spacing(spacing);
    grid->set_row_spacing(spacing);
    across = std::max(1, across);
    for (size_t i = 0; i < items.size(); i++) {
        items[i]->set_hexpand(true);
        grid->attach(*items[i], static_cast<int>(i) % across, static_cast<int>(i) / across);
    }
    return grid;
}

/// One row whose parts take their share of the width.
inline Gtk::Grid* shares(int spacing, const std::vector<std::pair<Gtk::Widget*, int>>& items) {
    auto* grid = Gtk::make_managed<Gtk::Grid>();
    grid->set_column_homogeneous(true);
    grid->set_column_spacing(spacing);
    grid->set_hexpand(true);
    int at = 0;
    for (const auto& [item, share] : items) {
        item->set_hexpand(true);
        grid->attach(*item, at, 0, share);
        at += share;
    }
    return grid;
}

/// A filled bar for a score, or for how far something is.
inline SegmentBar* meter(double fraction, int height = 11, const char* color = "accent_bg_color", double alpha = 1) {
    auto* bar = Gtk::make_managed<SegmentBar>(height);
    bar->set_parts({{fraction, color, alpha}});
    bar->set_valign(Gtk::Align::CENTER);
    return bar;
}

inline Gtk::Image* tick(const char* icon = "object-select-symbolic", const char* css = "mp-good") {
    auto* mark = Gtk::make_managed<Gtk::Image>();
    mark->set_from_icon_name(icon);
    mark->set_pixel_size(14);
    mark->set_valign(Gtk::Align::START);
    mark->set_margin_top(2);
    mark->add_css_class(css);
    return mark;
}

inline Gtk::Box* divider() { return column(0, {"dp-line"}); }

/// The hollow ring that marks everything about "nothing else open".
inline Gtk::Box* ring() {
    auto* mark = row(0, {"dp-ring"});
    mark->set_valign(Gtk::Align::CENTER);
    return mark;
}

/// The round mark of a list where one is chosen.
inline Gtk::Box* round_mark(bool on) {
    auto* mark = row(0, {"dp-mark"});
    mark->set_valign(Gtk::Align::CENTER);
    // Its dot asks for all the room inside it; the mark itself stays round.
    mark->set_hexpand(false);
    mark->set_vexpand(false);
    if (!on) return mark;
    mark->add_css_class("dp-on");
    auto* dot = Gtk::make_managed<Gtk::Box>();
    dot->set_hexpand(true);
    dot->set_vexpand(true);
    dot->set_halign(Gtk::Align::CENTER);
    dot->set_valign(Gtk::Align::CENTER);
    mark->append(*dot);
    return mark;
}

/// A quiet bar in the place of words that are still being read. Without a width it takes what there is.
inline Gtk::Box* quiet(int width = -1, int height = 12) {
    auto* bar = row(0, {"dp-bar"});
    bar->set_size_request(width, height);
    bar->set_valign(Gtk::Align::CENTER);
    if (width < 0) bar->set_hexpand(true);
    else bar->set_halign(Gtk::Align::START);
    return bar;
}

inline Gtk::Spinner* busy(int size = 14) {
    auto* wheel = Gtk::make_managed<Gtk::Spinner>();
    wheel->set_size_request(size, size);
    wheel->set_valign(Gtk::Align::CENTER);
    wheel->start();
    return wheel;
}

/// Words in a column of their own width, whatever they are.
inline Gtk::Label* cell(const std::string& text, int width, std::initializer_list<const char*> classes = {}, float align = 0) {
    Gtk::Label* widget = clipped(text, classes);
    widget->set_max_width_chars(1);
    widget->set_width_chars(1);
    widget->set_size_request(width, -1);
    widget->set_xalign(align);
    return widget;
}

/// What went wrong, in the page's own colours: an amber mark, two lines and the button that helps.
inline Gtk::Box* trouble(const std::string& title, const std::string& text, Gtk::Widget& act) {
    auto* box = row(14, {"dp-trouble"});
    auto* mark = tick("dialog-warning-symbolic", "mp-tight");
    mark->set_pixel_size(17);
    mark->set_valign(Gtk::Align::CENTER);
    mark->set_margin_top(0);
    box->append(*mark);
    auto* words = column(2);
    words->set_hexpand(true);
    words->set_valign(Gtk::Align::CENTER);
    words->append(*wrapped(title, {"mp-strong", "dp-13"}));
    words->append(*wrapped(text, {"mp-muted", "dp-13"}));
    box->append(*words);
    box->append(act);
    return box;
}

}  // namespace mason::app::parts
