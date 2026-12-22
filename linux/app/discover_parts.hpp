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

/// A filled bar for a score.
inline SegmentBar* meter(double fraction) {
    auto* bar = Gtk::make_managed<SegmentBar>(11);
    bar->set_parts({{fraction, "accent_bg_color", 1.0}});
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

}  // namespace mason::app::parts
