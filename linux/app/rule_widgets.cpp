#include "rule_widgets.hpp"

#include "discover_page.hpp"
#include "visible.hpp"
#include "window.hpp"

#include <chrono>
#include <memory>

namespace mason::app {

namespace {

/// Two choices side by side, one of them chosen.
Gtk::Widget* either(const std::string& label, const std::string& first, const std::string& second, bool second_chosen, std::function<void(bool second)> chosen) {
    auto* both = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
    both->add_css_class("segmented");
    gtk_accessible_update_property(GTK_ACCESSIBLE(both->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, label.c_str(), -1);
    auto* one = Gtk::make_managed<Gtk::ToggleButton>(first);
    auto* other = Gtk::make_managed<Gtk::ToggleButton>(second);
    other->set_group(*one);
    (second_chosen ? other : one)->set_active(true);
    other->signal_toggled().connect([other, chosen] { chosen(other->get_active()); });
    for (Gtk::ToggleButton* choice : {one, other}) {
        choice->add_css_class("segment");
        both->append(*choice);
    }
    return both;
}

}  // namespace

GtkWidget* add_rule_row(NewRule& rule, std::function<void(const std::string& typed)> add) {
    auto* text = Gtk::make_managed<Gtk::Entry>();
    text->add_css_class("monospace");
    text->set_width_chars(22);
    text->set_hexpand(true);
    auto* problem = Gtk::make_managed<Gtk::Label>();
    problem->set_xalign(0);
    problem->set_wrap(true);
    problem->set_visible(false);
    problem->add_css_class("error");
    problem->add_css_class("caption");
    const auto say = [problem](const std::string& words) {
        problem->set_text(words);
        problem->set_visible(!words.empty());
    };
    const auto name = [text, &rule] {
        text->set_placeholder_text(rule.edits ? "secrets/" : "git push");
        gtk_accessible_update_property(GTK_ACCESSIBLE(text->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, rule.edits ? "A file or a folder in the project" : "The start of a command", -1);
    };
    name();
    const auto save = [text, say, add] {
        try {
            add(text->get_text());
            text->set_text("");
            say("");
        } catch (const std::exception& error) {
            say(error.what());
        }
    };
    text->signal_activate().connect(save);
    text->signal_changed().connect([text, say] { if (!text->get_text().empty()) say(""); });
    auto* button = Gtk::make_managed<Gtk::Button>("Add rule");
    button->signal_clicked().connect(save);

    // One line; in a narrow page the text and its button go under the two choices.
    auto* line = Gtk::make_managed<WrapRow>(8, 8);
    line->append(*either("What the rule does", "Always allow", "Always deny", !rule.allow, [&rule](bool deny) { rule.allow = !deny; }));
    line->append(*either("What the rule is for", "Commands", "Edits", rule.edits, [&rule, name, say](bool edits) {
        rule.edits = edits;
        name();
        say("");
    }));
    auto* typed = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    typed->set_hexpand(true);
    typed->append(*text);
    typed->append(*button);
    line->append(*typed);

    auto* inside = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    inside->add_css_class("rule-line");
    inside->set_margin(12);
    inside->append(*line);
    inside->append(*problem);
    GtkWidget* row = adw_preferences_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(row), "Add a rule");
    gtk_list_box_row_set_activatable(GTK_LIST_BOX_ROW(row), FALSE);
    gtk_widget_set_focusable(row, FALSE);
    gtk_list_box_row_set_child(GTK_LIST_BOX_ROW(row), GTK_WIDGET(inside->gobj()));
    return row;
}

Gtk::Widget* always_allow(const ApprovalRequest& request, std::function<void(const std::string& typed)> save) {
    if (!request.offer) return nullptr;
    const bool edit = !request.files.empty();
    const bool command = saved_rules::is_command(request.tool);
    auto* title = Gtk::make_managed<Gtk::Label>(edit ? "Always allow changes to" : request.tool == saved_rules::kHosts ? "Always allow this host" : command ? "Always allow " + label_of(request.tool) + " when it starts with" : "Only for");
    title->set_xalign(0);
    auto* text = Gtk::make_managed<Gtk::Entry>();
    text->set_text(*request.offer);
    text->set_width_chars(36);
    text->add_css_class("monospace");
    gtk_accessible_update_property(GTK_ACCESSIBLE(text->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, title->get_text().c_str(), -1);
    // The Windows words, with Linux's place for the list (Settings › Saved rules).
    auto* note = dim_label(command ? "Commands that start with this run without asking in this project. Each part of a chained command must be allowed. Remove it in Settings."
                                   : std::string(!edit && request.offer->find('/') != std::string::npos ? "With / at the end it is for everything below. " : "") +
                                         "Saved for this project in your Mason profile. Remove it in Settings.");
    note->set_max_width_chars(40);
    note->set_wrap(true);
    note->set_xalign(0);
    note->add_css_class("caption");
    auto* keep = Gtk::make_managed<Gtk::Button>("Save Rule and Allow");
    keep->add_css_class("suggested-action");
    const auto done = [text, note, save] {
        try {
            save(text->get_text());
        } catch (const std::exception& error) {
            note->set_text(error.what());
            note->remove_css_class("dim-label");
            note->add_css_class("error");
        }
    };
    keep->signal_clicked().connect(done);
    text->signal_activate().connect(done);
    auto* rule = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    rule->set_margin(12);
    for (Gtk::Widget* part : std::initializer_list<Gtk::Widget*>{title, text, note, keep}) rule->append(*part);
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    popover->set_child(*rule);
    auto* always = Gtk::make_managed<Gtk::MenuButton>();
    always->set_label("Always Allow…");
    always->set_popover(*popover);
    return always;
}

Gtk::Widget* command_box(const std::string& command) {
    auto* script = Gtk::make_managed<Gtk::Label>(visible::text(visible::part(command, 20000)));
    script->set_xalign(0);
    script->set_yalign(0);
    wrap_text(*script);
    script->set_selectable(true);
    script->set_hexpand(true);
    script->add_css_class("monospace");
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    scroll->set_child(*script);
    scroll->set_max_content_height(8 * 20);
    scroll->set_propagate_natural_height(true);
    scroll->add_css_class("command-box");
    return scroll;
}

std::function<bool()> answers_count(Gtk::Widget& card) {
    using Clock = std::chrono::steady_clock;
    const auto since = std::make_shared<Clock::time_point>(Clock::now());
    card.signal_map().connect([since] { *since = Clock::now(); });
    return [since] { return Clock::now() - *since >= std::chrono::milliseconds(400); };
}

}  // namespace mason::app
