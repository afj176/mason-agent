// Small pieces the Models page tabs share: labels in the page's type sizes, cards, buttons and links.
#pragma once
#include <adwaita.h>
#include <gtkmm.h>

#include "model_memory.hpp"

namespace mason::app::parts {

/// A left-aligned label with CSS classes ("mp-note", "mp-caps", "mp-mono" …).
inline Gtk::Label* label(const std::string& text, std::initializer_list<const char*> classes = {}) {
    auto* widget = Gtk::make_managed<Gtk::Label>(text);
    widget->set_xalign(0);
    for (const char* css : classes) widget->add_css_class(css);
    return widget;
}

/// A label that wraps.
inline Gtk::Label* wrapped(const std::string& text, std::initializer_list<const char*> classes = {}) {
    Gtk::Label* widget = label(text, classes);
    widget->set_wrap(true);
    widget->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
    return widget;
}

/// A label that ends in "…" when there is no room.
inline Gtk::Label* clipped(const std::string& text, std::initializer_list<const char*> classes = {}) {
    Gtk::Label* widget = label(text, classes);
    widget->set_ellipsize(Pango::EllipsizeMode::END);
    widget->set_tooltip_text(text);
    return widget;
}

/// The colour class for a tone: good, tight, over or muted.
inline const char* tone_class(Tone tone) {
    switch (tone) {
        case Tone::Good: return "mp-good";
        case Tone::Tight: return "mp-tight";
        case Tone::Over: return "mp-over";
        case Tone::Muted: break;
    }
    return "mp-muted";
}

inline Gtk::Box* box(Gtk::Orientation orientation, int spacing, std::initializer_list<const char*> classes = {}) {
    auto* widget = Gtk::make_managed<Gtk::Box>(orientation, spacing);
    for (const char* css : classes) widget->add_css_class(css);
    return widget;
}
inline Gtk::Box* row(int spacing = 8, std::initializer_list<const char*> classes = {}) { return box(Gtk::Orientation::HORIZONTAL, spacing, classes); }
inline Gtk::Box* column(int spacing = 8, std::initializer_list<const char*> classes = {}) { return box(Gtk::Orientation::VERTICAL, spacing, classes); }

/// A white card with a hairline and a 12 px radius.
inline Gtk::Box* card(int spacing = 0, Gtk::Orientation orientation = Gtk::Orientation::VERTICAL) { return box(orientation, spacing, {"mp-card"}); }

/// A table row's cells share its full height and sit in the middle of it (the row's min-height is in its CSS).
inline void center_cells(Gtk::Grid& grid) {
    for (Gtk::Widget* child = grid.get_first_child(); child; child = child->get_next_sibling()) {
        child->set_vexpand(true);
        child->set_valign(Gtk::Align::CENTER);
    }
    // The cells' expand stops at the row, so the row keeps its own height in the table.
    grid.set_vexpand(false);
}

/// A Change link that opens a picker: no arrow, like the other links.
inline void link_menu(Gtk::MenuButton& button, const std::string& text) {
    button.set_always_show_arrow(false);
    auto* words = Gtk::make_managed<Gtk::Label>(text);
    button.set_child(*words);
    button.add_css_class("mp-link");
}

inline Gtk::Widget* spacer() {
    auto* widget = Gtk::make_managed<Gtk::Box>();
    widget->set_hexpand(true);
    return widget;
}

/// A 28 px button; `accent` makes it the one accent button.
inline Gtk::Button* button(const std::string& text, std::function<void()> action, bool accent = false, bool enabled = true) {
    auto* widget = Gtk::make_managed<Gtk::Button>(text);
    widget->add_css_class("mp-button");
    if (accent) widget->add_css_class("suggested-action");
    widget->set_valign(Gtk::Align::CENTER);
    widget->set_sensitive(enabled);
    widget->signal_clicked().connect(std::move(action));
    return widget;
}

/// Text in the accent colour that acts like a link.
inline Gtk::Button* link(const std::string& text, std::function<void()> action, bool enabled = true) {
    auto* widget = Gtk::make_managed<Gtk::Button>(text);
    widget->add_css_class("mp-link");
    widget->set_valign(Gtk::Align::CENTER);
    widget->set_sensitive(enabled);
    widget->signal_clicked().connect(std::move(action));
    return widget;
}

/// A heading with a muted line beside it: "Jobs  Which model does what while Mason works".
inline Gtk::Box* section_head(const std::string& title, const std::string& line) {
    Gtk::Box* head = row(10);
    head->append(*label(title, {"mp-h2"}));
    if (!line.empty()) {
        Gtk::Label* words = clipped(line, {"mp-note"});
        words->set_valign(Gtk::Align::END);
        head->append(*words);
    }
    return head;
}

/// Opens a web address in the user's browser.
inline void open_uri(Gtk::Widget& from, const std::string& address) {
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(from.gobj()));
    GtkUriLauncher* launcher = gtk_uri_launcher_new(address.c_str());
    gtk_uri_launcher_launch(launcher, root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, nullptr, +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_uri_launcher_launch_finish(GTK_URI_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    }, nullptr);
}

inline void accessible(Gtk::Widget& widget, const std::string& text) {
    gtk_accessible_update_property(GTK_ACCESSIBLE(widget.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, text.c_str(), -1);
}

/// A segmented control (the job filters): one toggle per choice, the chosen one raised.
inline Gtk::Box* segmented(const std::vector<std::pair<std::string, std::string>>& choices, const std::string& chosen, std::function<void(const std::string&)> pick) {
    Gtk::Box* bar = row(0, {"mp-segmented"});
    Gtk::ToggleButton* first = nullptr;
    for (const auto& [key, text] : choices) {
        auto* toggle = Gtk::make_managed<Gtk::ToggleButton>(text);
        toggle->add_css_class("mp-segment");
        if (first) toggle->set_group(*first);
        else first = toggle;
        toggle->set_active(key == chosen);
        toggle->signal_toggled().connect([toggle, key, pick] {
            if (toggle->get_active()) pick(key);
        });
        bar->append(*toggle);
    }
    return bar;
}

}  // namespace mason::app::parts
