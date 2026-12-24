// The Settings page: saved rules, agents and commands, MCP servers, and schedules, in one place.
#include <cmath>
#include "window.hpp"

#include "background.hpp"
#include "bundles.hpp"
#include "mcp_environment.hpp"
#include "catalogue.hpp"
#include "generation.hpp"
#include "language.hpp"
#include "delivery.hpp"
#include "experiments.hpp"
#include "network.hpp"
#include "sandbox.hpp"
#include "policy.hpp"
#include "search_settings.hpp"
#include "web.hpp"
#include "updates.hpp"

namespace mason::app {

namespace {

AdwPreferencesGroup* group(Gtk::Box& parent, const std::string& title, const std::string& description) {
    GtkWidget* widget = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(widget), title.c_str());
    adw_preferences_group_set_description(ADW_PREFERENCES_GROUP(widget), Glib::Markup::escape_text(description).c_str());
    gtk_box_append(parent.gobj(), widget);
    return ADW_PREFERENCES_GROUP(widget);
}

AdwActionRow* row(AdwPreferencesGroup* into, const std::string& title, const std::string& subtitle) {
    GtkWidget* widget = adw_action_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(widget), Glib::Markup::escape_text(title).c_str());
    adw_action_row_set_subtitle(ADW_ACTION_ROW(widget), Glib::Markup::escape_text(subtitle).c_str());
    adw_action_row_set_subtitle_lines(ADW_ACTION_ROW(widget), 3);
    adw_preferences_group_add(into, widget);
    return ADW_ACTION_ROW(widget);
}

/// A row for a file that can't be read, out of sight while it can.
GtkWidget* unread_row(GtkWidget* into) {
    GtkWidget* line = GTK_WIDGET(row(ADW_PREFERENCES_GROUP(into), "", ""));
    gtk_widget_set_visible(line, false);
    return line;
}

void say_unread(GtkWidget* line, const std::string& problem, const fs::path& folder) {
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(line), Glib::Markup::escape_text(problem).c_str());
    adw_action_row_set_subtitle(ADW_ACTION_ROW(line), Glib::Markup::escape_text(folder.string()).c_str());
    gtk_widget_set_visible(line, !problem.empty());
}

Gtk::Button* button(AdwActionRow* on, const std::string& label, std::function<void()> action, bool enabled = true) {
    auto* widget = Gtk::make_managed<Gtk::Button>(label);
    widget->set_valign(Gtk::Align::CENTER);
    widget->set_sensitive(enabled);
    widget->signal_clicked().connect(std::move(action));
    adw_action_row_add_suffix(on, GTK_WIDGET(widget->gobj()));
    return widget;
}

Gtk::Switch* toggle(AdwActionRow* on, bool active, const std::string& label, std::function<void(bool)> changed) {
    auto* widget = Gtk::make_managed<Gtk::Switch>();
    widget->set_active(active);
    widget->set_valign(Gtk::Align::CENTER);
    gtk_accessible_update_property(GTK_ACCESSIBLE(widget->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, label.c_str(), -1);
    widget->property_active().signal_changed().connect([widget, changed] { changed(widget->get_active()); });
    adw_action_row_add_suffix(on, GTK_WIDGET(widget->gobj()));
    return widget;
}

/// A row to type into, with a button that hands over the text.
Gtk::Entry* entry_row(AdwPreferencesGroup* into, const std::string& title, const std::string& placeholder, const std::string& action, std::function<void(const std::string&)> submit) {
    AdwActionRow* line = row(into, title, "");
    auto* entry = Gtk::make_managed<Gtk::Entry>();
    entry->set_placeholder_text(placeholder);
    entry->set_hexpand(true);
    entry->set_valign(Gtk::Align::CENTER);
    entry->set_width_chars(44);
    gtk_accessible_update_property(GTK_ACCESSIBLE(entry->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, title.c_str(), -1);
    auto send = [entry, submit] {
        const std::string text = trim(entry->get_text());
        if (text.empty()) return;
        entry->set_text("");
        submit(text);
    };
    entry->signal_activate().connect(send);
    adw_action_row_add_suffix(line, GTK_WIDGET(entry->gobj()));
    button(line, action, send);
    return entry;
}

}  // namespace

SettingsPage::SettingsPage(Controller& controller) : controller_(controller) {
    page_.set_margin(24);
    build_general();
    build_web_search();
    build_changes();
    build_appearance();
    page_.append(content_);
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 860);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(page_.gobj()));
    gtk_scrolled_window_set_child(gobj(), clamp);
    set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
}

namespace {

/// A small picture of one mode of a family: the window, its side pane, a card, a line of text and an accent button.
Gtk::DrawingArea* theme_preview(const theme::Family& family, bool dark) {
    auto* area = Gtk::make_managed<Gtk::DrawingArea>();
    area->set_content_width(76);
    area->set_content_height(50);
    const theme::Tokens tokens = family.tokens(dark);
    area->set_draw_func([tokens](const Cairo::RefPtr<Cairo::Context>& cr, int width, int height) {
        auto colour = [&cr](uint32_t rgb) { cr->set_source_rgb(((rgb >> 16) & 0xFF) / 255.0, ((rgb >> 8) & 0xFF) / 255.0, (rgb & 0xFF) / 255.0); };
        auto rounded = [&cr](double x, double y, double w, double h, double r) {
            cr->begin_new_sub_path();
            cr->arc(x + w - r, y + r, r, -M_PI / 2, 0);
            cr->arc(x + w - r, y + h - r, r, 0, M_PI / 2);
            cr->arc(x + r, y + h - r, r, M_PI / 2, M_PI);
            cr->arc(x + r, y + r, r, M_PI, 3 * M_PI / 2);
            cr->close_path();
        };
        rounded(0.5, 0.5, width - 1, height - 1, 7);
        colour(tokens.background);
        cr->fill_preserve();
        colour(tokens.line);
        cr->set_line_width(1);
        cr->stroke();
        cr->save();
        rounded(0.5, 0.5, width - 1, height - 1, 7);
        cr->clip();
        colour(tokens.pane);
        cr->rectangle(0, 0, width * 0.26, height);
        cr->fill();
        cr->restore();
        const double left = width * 0.26 + 6;
        rounded(left, 7, width - left - 6, height - 14, 4);
        colour(tokens.card);
        cr->fill_preserve();
        colour(tokens.line);
        cr->stroke();
        colour(tokens.text);
        cr->rectangle(left + 5, 13, (width - left - 16) * 0.8, 3);
        cr->fill();
        cr->rectangle(left + 5, 19, (width - left - 16) * 0.5, 3);
        cr->fill();
        rounded(left + 5, height - 20, 22, 8, 4);
        colour(tokens.accent);
        cr->fill();
    });
    return area;
}

}  // namespace

void SettingsPage::build_general() {
    GtkWidget* general = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(general), "General");
    // Shared with the command line's /update on and /update off.
    updates_row_ = adw_switch_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(updates_row_), "Check for updates");
    adw_action_row_set_subtitle(ADW_ACTION_ROW(updates_row_), Glib::Markup::escape_text(updates::kNote).c_str());
    adw_action_row_set_subtitle_lines(ADW_ACTION_ROW(updates_row_), 3);
    const fs::path home = controller_.home();
    adw_switch_row_set_active(ADW_SWITCH_ROW(updates_row_), home.empty() || updates::load(home).enabled);
    g_signal_connect(updates_row_, "notify::active", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer self) {
        auto* page = static_cast<SettingsPage*>(self);
        const fs::path where = page->controller_.home();
        if (where.empty() || page->showing_saved_) return;
        const bool on = adw_switch_row_get_active(ADW_SWITCH_ROW(row));
        try {
            updates::set_enabled(on, where);
        } catch (const std::exception& error) {
            page->controller_.notice.emit(error.what());
        }
        if (on) page->controller_.check_updates();
        else page->controller_.update_version.clear();
        page->controller_.changed.emit();
    }), this);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(general), updates_row_);
    // Off by default: when on, a new release downloads by itself and the card opens on Ready to install.
    automatic_row_ = adw_switch_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(automatic_row_), "Install updates automatically");
    adw_action_row_set_subtitle(ADW_ACTION_ROW(automatic_row_), "Downloads and verifies a new release by itself. Mason asks before it restarts.");
    adw_switch_row_set_active(ADW_SWITCH_ROW(automatic_row_), !home.empty() && updates::load(home).automatic);
    g_signal_connect(automatic_row_, "notify::active", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer self) {
        auto* page = static_cast<SettingsPage*>(self);
        const fs::path where = page->controller_.home();
        if (where.empty() || page->showing_saved_) return;
        const bool on = adw_switch_row_get_active(ADW_SWITCH_ROW(row));
        try {
            updates::set_automatic(on, where);
        } catch (const std::exception& error) {
            page->controller_.notice.emit(error.what());
        }
        if (on) page->controller_.check_updates();
        page->controller_.changed.emit();
    }), this);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(general), automatic_row_);
    updates_unread_ = unread_row(general);
    gtk_box_append(page_.gobj(), general);
}

void SettingsPage::build_web_search() {
    gtk_box_append(page_.gobj(), GTK_WIDGET(web_search_.gobj()));
    fill_web_search();
}

void SettingsPage::fill_web_search() {
    while (Gtk::Widget* child = web_search_.get_first_child()) web_search_.remove(*child);
    web_result_ = nullptr;
    const fs::path home = controller_.home().empty() ? data_home() : controller_.home();
    const search_settings::Choice choice = search_settings::load(home);
    GtkWidget* group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(group), "Web search");
    adw_preferences_group_set_description(ADW_PREFERENCES_GROUP(group), Glib::Markup::escape_text(search_settings::kIntro).c_str());
    web_unread_ = search_settings::problem(home);
    say_unread(unread_row(group), web_unread_, home);
    bool chosen = true;  // none is, while nobody knows which one
    try {
        search_settings::to_change(home);
    } catch (const std::exception&) {
        chosen = false;
    }
    Gtk::CheckButton* first = nullptr;
    for (const std::string& provider : search_settings::providers()) {
        // One row per provider: a radio, the bold name and its note (§1).
        GtkWidget* line = adw_action_row_new();
        adw_preferences_row_set_title(ADW_PREFERENCES_ROW(line), ("<b>" + Glib::Markup::escape_text(search_settings::name(provider)) + "</b>").c_str());
        adw_action_row_set_subtitle(ADW_ACTION_ROW(line), Glib::Markup::escape_text(search_settings::note(provider)).c_str());
        adw_action_row_set_subtitle_lines(ADW_ACTION_ROW(line), 3);
        auto* radio = Gtk::make_managed<Gtk::CheckButton>();
        if (first) radio->set_group(*first);
        else first = radio;
        radio->set_active(chosen && provider == choice.provider);
        radio->set_valign(Gtk::Align::CENTER);
        gtk_accessible_update_property(GTK_ACCESSIBLE(radio->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, search_settings::name(provider).c_str(), -1);
        adw_action_row_add_prefix(ADW_ACTION_ROW(line), GTK_WIDGET(radio->gobj()));
        adw_action_row_set_activatable_widget(ADW_ACTION_ROW(line), GTK_WIDGET(radio->gobj()));
        radio->signal_toggled().connect([this, radio, provider, home] {
            if (!radio->get_active()) return;
            bool saved = false;
            try {
                search_settings::Choice now = search_settings::to_change(home);
                if (now.provider == provider) return;
                now.provider = provider;
                // The choice is saved even when the test that follows fails (§3).
                search_settings::save(home, now);
                saved = true;
            } catch (const std::exception& error) {
                controller_.notice.emit(error.what());
            }
            web_result_text_.clear();
            Glib::signal_idle().connect_once([this, saved] {
                fill_web_search();
                if (saved) test_web_search();
            });
        });
        adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), line);
        if (!chosen || provider != choice.provider) continue;
        // The chosen row opens: the address or the key, Test, Remove key, the result line and where to get a key.
        GtkWidget* detail = adw_preferences_row_new();
        gtk_list_box_row_set_activatable(GTK_LIST_BOX_ROW(detail), FALSE);
        auto* inside = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
        inside->set_margin_start(48);
        inside->set_margin_end(12);
        inside->set_margin_top(8);
        inside->set_margin_bottom(12);
        auto* controls = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        Gtk::Editable* field = nullptr;
        std::function<bool()> save_field;  // true when something was saved
        if (provider == search_settings::kSearxng) {
            auto* address = Gtk::make_managed<Gtk::Entry>();
            address->set_text(choice.searxng);
            address->set_placeholder_text("http://localhost:8888");
            address->set_hexpand(true);
            gtk_accessible_update_property(GTK_ACCESSIBLE(address->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "SearXNG address", -1);
            controls->append(*address);
            field = address;
            save_field = [this, address, home] {
                const std::string typed = trim(address->get_text());
                search_settings::Choice now = search_settings::load(home);
                const std::optional<std::string> kept = search_settings::searxng_address(typed);
                if (!kept) {
                    if (!typed.empty() && web_result_) {
                        web_result_text_ = search_settings::kBadAddress;
                        web_result_good_ = false;
                        web_result_->set_text(web_result_text_);
                        web_result_->remove_css_class("success");
                        web_result_->add_css_class("warning");
                    }
                    return false;
                }
                address->set_text(*kept);
                if (*kept == now.searxng) return false;
                now.searxng = *kept;
                try {
                    search_settings::save(home, now);
                } catch (const std::exception& error) {
                    controller_.notice.emit(error.what());
                    return false;
                }
                return true;
            };
        } else if (search_settings::needs_key(provider)) {
            const bool saved = !search_settings::key(home, provider).empty();
            auto* key = Gtk::make_managed<Gtk::PasswordEntry>();
            key->set_show_peek_icon(true);
            // The saved key is never shown: only that one is saved.
            g_object_set(key->gobj(), "placeholder-text", saved ? "Key saved" : "Paste your API key", nullptr);
            key->set_hexpand(true);
            gtk_accessible_update_property(GTK_ACCESSIBLE(key->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (search_settings::name(provider) + " API key").c_str(), -1);
            controls->append(*key);
            field = key;
            save_field = [this, key, provider, home] {
                const std::string typed = trim(key->get_text());
                if (typed.empty()) return false;
                try {
                    search_settings::save_key(home, provider, typed);
                } catch (const std::exception& error) {
                    controller_.notice.emit(error.what());
                    return false;
                }
                key->set_text("");
                return true;
            };
        }
        auto* test = Gtk::make_managed<Gtk::Button>("Test");
        test->signal_clicked().connect([this, save_field] {
            const bool changed = save_field && save_field();
            if (changed) {
                Glib::signal_idle().connect_once([this] {
                    fill_web_search();
                    test_web_search();
                });
            } else {
                test_web_search();
            }
        });
        controls->append(*test);
        if (search_settings::needs_key(provider)) {
            auto* remove = Gtk::make_managed<Gtk::Button>("Remove key");
            remove->set_sensitive(!search_settings::key(home, provider).empty());
            remove->signal_clicked().connect([this, provider, home] {
                try {
                    search_settings::remove_key(home, provider);
                } catch (const std::exception& error) {
                    controller_.notice.emit(error.what());
                }
                web_result_text_.clear();
                Glib::signal_idle().connect_once([this] { fill_web_search(); });
            });
            controls->append(*remove);
        }
        if (field && save_field) {
            // Saving the key or address (Enter) runs Test once (§3).
            auto submit = [this, save_field] {
                if (!save_field()) return;
                Glib::signal_idle().connect_once([this] {
                    fill_web_search();
                    test_web_search();
                });
            };
            if (auto* entry = dynamic_cast<Gtk::Entry*>(field)) entry->signal_activate().connect(submit);
            else if (auto* password = dynamic_cast<Gtk::PasswordEntry*>(field)) g_signal_connect_data(password->gobj(), "activate", G_CALLBACK(+[](GtkPasswordEntry*, gpointer data) { (*static_cast<std::function<void()>*>(data))(); }),
                                                                                                  new std::function<void()>(submit), +[](gpointer data, GClosure*) { delete static_cast<std::function<void()>*>(data); }, GConnectFlags(0));
        }
        inside->append(*controls);
        auto* result = Gtk::make_managed<Gtk::Label>();
        result->set_xalign(0);
        result->set_wrap(true);
        result->set_selectable(false);
        result->set_text(web_result_text_);
        result->add_css_class(web_result_good_ ? "success" : "warning");
        result->set_visible(!web_result_text_.empty());
        inside->append(*result);
        web_result_ = result;
        if (search_settings::needs_key(provider)) {
            auto* link = Gtk::make_managed<Gtk::LinkButton>(search_settings::key_link(provider), search_settings::key_link_text(provider));
            link->set_halign(Gtk::Align::START);
            inside->append(*link);
        }
        gtk_list_box_row_set_child(GTK_LIST_BOX_ROW(detail), GTK_WIDGET(inside->gobj()));
        adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), detail);
    }
    gtk_box_append(web_search_.gobj(), group);
    auto* footer = Gtk::make_managed<Gtk::Label>(search_settings::kFooter);
    footer->set_xalign(0);
    footer->set_wrap(true);
    footer->set_margin_top(8);
    footer->add_css_class("dim-label");
    footer->add_css_class("caption");
    web_search_.append(*footer);
}

void SettingsPage::test_web_search() {
    const int round = ++web_test_round_;
    web_result_text_ = "Testing…";
    web_result_good_ = false;
    if (web_result_) {
        web_result_->set_text(web_result_text_);
        web_result_->remove_css_class("success");
        web_result_->remove_css_class("warning");
        web_result_->set_visible(true);
    }
    const fs::path home = controller_.home().empty() ? data_home() : controller_.home();
    controller_.test_web_search([this, round, home](const web::SearchCheck& check) {
        if (round != web_test_round_) return;  // a newer test, or another provider, came since
        const std::string provider = search_settings::load(home).provider;
        web_result_good_ = check.found;
        web_result_text_ = check.found ? "✓ " + check.text + (search_settings::needs_key(provider) ? " Key saved on this computer only." : "") : check.text;
        if (!web_result_) return;
        web_result_->set_text(web_result_text_);
        web_result_->remove_css_class(check.found ? "warning" : "success");
        web_result_->add_css_class(check.found ? "success" : "warning");
        web_result_->set_visible(true);
    });
}

void SettingsPage::build_changes() {
    // The defaults for new sessions; each session changes them from the access chip (docs/design/access.md).
    GtkWidget* group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(group), "When Mason changes files");
    adw_preferences_group_set_description(ADW_PREFERENCES_GROUP(group), "The defaults for new sessions, which start at Ask before changes. Each session can change them from the access chip in the request box.");
    const keep::Defaults chosen = controller_.keep_defaults();
    review_row_ = adw_switch_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(review_row_), keep::kReviewLabel);
    adw_action_row_set_subtitle(ADW_ACTION_ROW(review_row_), "On: the result card offers Review. Off: changes are kept automatically, and every run can still be undone.");
    adw_switch_row_set_active(ADW_SWITCH_ROW(review_row_), chosen.mode != keep::Mode::Keep);
    g_signal_connect(review_row_, "notify::active", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer self) {
        auto* page = static_cast<SettingsPage*>(self);
        if (page->showing_saved_) return;
        keep::Defaults now = page->controller_.keep_defaults();
        now.mode = adw_switch_row_get_active(ADW_SWITCH_ROW(row)) ? keep::Mode::Review : keep::Mode::Keep;
        page->controller_.set_keep_defaults(now);
    }), this);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), review_row_);
    commit_row_ = adw_switch_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(commit_row_), keep::kCommitLabel);
    adw_action_row_set_subtitle(ADW_ACTION_ROW(commit_row_), "Each finished run that changed files becomes a commit on the current branch.");
    adw_switch_row_set_active(ADW_SWITCH_ROW(commit_row_), chosen.commit);
    g_signal_connect(commit_row_, "notify::active", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer self) {
        auto* page = static_cast<SettingsPage*>(self);
        if (page->showing_saved_) return;
        keep::Defaults now = page->controller_.keep_defaults();
        now.commit = adw_switch_row_get_active(ADW_SWITCH_ROW(row));
        page->controller_.set_keep_defaults(now);
    }), this);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), commit_row_);
    changes_unread_ = unread_row(group);
    // docs/design/harness-like-codex-claude.md §1: No limit by default (0, shown as "No limit"), or 1–500 model steps.
    // Runs nobody watches (background agents, helpers, mason exec) stop at 200 unless a number is set here.
    GtkWidget* steps = steps_row_ = adw_spin_row_new_with_range(0, Agent::kMaxActionLimit, 1);
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(steps), "Step limit");
    adw_action_row_set_subtitle(ADW_ACTION_ROW(steps), "No limit by default: a request runs until it is done or you stop it. Set a number from 1 to 500 to pause each request after that many steps; Continue on the pause card goes on. A limit set here applies to background agents, helpers and mason exec too.");
    g_signal_connect(steps, "output", G_CALLBACK(+[](AdwSpinRow* row, gpointer) -> gboolean {
        const int value = static_cast<int>(adw_spin_row_get_value(row));
        if (value > 0) return FALSE;
        gtk_editable_set_text(GTK_EDITABLE(row), "No limit");
        return TRUE;
    }), nullptr);
    g_signal_connect(steps, "input", G_CALLBACK(+[](AdwSpinRow* row, double* value, gpointer) -> gint {
        const std::string typed = to_lower(trim(gtk_editable_get_text(GTK_EDITABLE(row))));
        if (typed != "no limit" && typed != "none" && typed != "off") return FALSE;
        *value = 0;
        return TRUE;
    }), nullptr);
    adw_spin_row_set_value(ADW_SPIN_ROW(steps), Agent::step_limit(Preferences::load().step_limit));
    g_signal_connect(steps, "notify::value", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer self) {
        const int chosen = static_cast<int>(adw_spin_row_get_value(ADW_SPIN_ROW(row)));
        static_cast<SettingsPage*>(self)->save_limit([chosen](Preferences& preferences) { preferences.step_limit = chosen <= 0 ? 0 : std::clamp(chosen, Agent::kMinActionLimit, Agent::kMaxActionLimit); });
    }), this);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), steps);
    // No time limit by default; time spent waiting for you never counts (docs/design/agent-loop.md §8).
    GtkWidget* minutes = minutes_row_ = adw_spin_row_new_with_range(0, 1440, 5);
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(minutes), "Time limit");
    adw_action_row_set_subtitle(ADW_ACTION_ROW(minutes), "Minutes one request may work before Mason pauses it. 0 is no limit. Time spent waiting for you never counts.");
    adw_spin_row_set_value(ADW_SPIN_ROW(minutes), Preferences::load().time_limit_minutes);
    g_signal_connect(minutes, "notify::value", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer self) {
        const int chosen = static_cast<int>(adw_spin_row_get_value(ADW_SPIN_ROW(row)));
        static_cast<SettingsPage*>(self)->save_limit([chosen](Preferences& preferences) { preferences.time_limit_minutes = std::max(0, chosen); });
    }), this);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), minutes);
    limits_unread_ = unread_row(group);
    gtk_box_append(page_.gobj(), group);
}

void SettingsPage::save_limit(const std::function<void(Preferences&)>& change) {
    if (showing_saved_) return;
    try {
        Preferences preferences = Preferences::to_change();
        change(preferences);
        preferences.save(true);
    } catch (const std::exception& error) {
        controller_.notice.emit(error.what());
        // Back to what is saved, once the row's own handling is over.
        Glib::signal_idle().connect_once([this] { show_saved(); });
    }
}

void SettingsPage::show_saved() {
    const fs::path home = controller_.home();
    if (home.empty()) return;
    const updates::State update = updates::load(home);
    const keep::Defaults changes = controller_.keep_defaults();
    const Preferences limits = Preferences::load();
    showing_saved_ = true;
    adw_switch_row_set_active(ADW_SWITCH_ROW(updates_row_), update.enabled);
    adw_switch_row_set_active(ADW_SWITCH_ROW(automatic_row_), update.automatic);
    adw_switch_row_set_active(ADW_SWITCH_ROW(review_row_), changes.mode != keep::Mode::Keep);
    adw_switch_row_set_active(ADW_SWITCH_ROW(commit_row_), changes.commit);
    // Only another value: setting the same one would take away what is being typed there.
    for (const auto& [line, value] : {std::pair{steps_row_, Agent::step_limit(limits.step_limit)}, std::pair{minutes_row_, limits.time_limit_minutes}}) {
        if (static_cast<int>(adw_spin_row_get_value(ADW_SPIN_ROW(line))) != value) adw_spin_row_set_value(ADW_SPIN_ROW(line), value);
    }
    showing_saved_ = false;
    say_unread(updates_unread_, updates::problem(home), home);
    say_unread(changes_unread_, keep::defaults_problem(home), home);
    say_unread(limits_unread_, Preferences::problem(), data_home());
    if (search_settings::problem(home) != web_unread_) fill_web_search();
}

void SettingsPage::build_appearance() {
    GtkWidget* group = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(group), "Appearance");
    adw_preferences_group_set_description(ADW_PREFERENCES_GROUP(group), "Light, dark, or the system's choice, and a theme family. The mason command uses the same family for its accent.");

    mode_row_ = adw_combo_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(mode_row_), "Style");
    GtkStringList* modes = gtk_string_list_new(nullptr);
    for (const char* name : {"Follow System", "Light", "Dark"}) gtk_string_list_append(modes, name);
    adw_combo_row_set_model(ADW_COMBO_ROW(mode_row_), G_LIST_MODEL(modes));
    g_object_unref(modes);
    g_signal_connect(mode_row_, "notify::selected", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer self) {
        auto* page = static_cast<SettingsPage*>(self);
        if (page->showing_appearance_) return;
        const guint chosen = adw_combo_row_get_selected(ADW_COMBO_ROW(row));
        set_appearance(chosen == 1 ? Appearance::Light : chosen == 2 ? Appearance::Dark : Appearance::System);
    }), this);
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), mode_row_);

    // One choice per family: the name, then its light and dark previews.
    auto* choices = Gtk::make_managed<Gtk::FlowBox>();
    choices->set_selection_mode(Gtk::SelectionMode::NONE);
    choices->set_homogeneous(true);
    choices->set_min_children_per_line(2);
    choices->set_max_children_per_line(5);
    choices->set_column_spacing(10);
    choices->set_row_spacing(10);
    choices->set_margin_top(12);
    gtk_accessible_update_property(GTK_ACCESSIBLE(choices->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Theme family", -1);
    Gtk::ToggleButton* first = nullptr;
    for (const theme::Family& item : theme::families()) {
        auto* button = Gtk::make_managed<Gtk::ToggleButton>();
        button->add_css_class("theme-choice");
        if (first) button->set_group(*first);
        else first = button;
        auto* inside = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
        auto* name = Gtk::make_managed<Gtk::Label>(item.name);
        name->add_css_class("theme-choice-name");
        name->set_xalign(0);
        auto* previews = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        previews->append(*theme_preview(item, false));
        previews->append(*theme_preview(item, true));
        inside->append(*name);
        inside->append(*previews);
        button->set_child(*inside);
        button->set_tooltip_text(item.name + (&item == &theme::default_family() ? " (default): light and dark" : ": light and dark"));
        gtk_accessible_update_property(GTK_ACCESSIBLE(button->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (item.name + " theme").c_str(), -1);
        const theme::Family* chosen = &item;
        button->signal_toggled().connect([this, button, chosen] {
            if (showing_appearance_ || !button->get_active()) return;
            set_family(*chosen);
        });
        choices->append(*button);
        family_buttons_.push_back({button, chosen});
    }
    adw_preferences_group_add(ADW_PREFERENCES_GROUP(group), GTK_WIDGET(choices->gobj()));
    gtk_box_append(page_.gobj(), group);
    show_appearance();
    // The header's Appearance menu changes the same choices.
    appearance_changed().connect([this] { show_appearance(); });
}

void SettingsPage::show_appearance() {
    showing_appearance_ = true;
    const Appearance mode = appearance();
    adw_combo_row_set_selected(ADW_COMBO_ROW(mode_row_), mode == Appearance::Light ? 1 : mode == Appearance::Dark ? 2 : 0);
    for (const auto& [button, item] : family_buttons_) button->set_active(item == &family());
    showing_appearance_ = false;
}

void SettingsPage::refresh() {
    Controller& c = controller_;
    const fs::path home = c.home();
    if (home.empty()) return;
    show_saved();
    const Session* session = c.session();
    const std::string workspace = session ? session->workspace : "";
    // First of all: asking for them can refresh this page.
    const generation::Defaults unset = c.generation_defaults();

    std::vector<McpServer> servers;
    std::string problem;
    try {
        servers = mcp::all(home);
    } catch (const std::exception& error) {
        problem = error.what();
    }
    std::vector<Schedule> all_schedules;
    std::string unreadable_schedules;
    try {
        all_schedules = schedules::read_list(home);
    } catch (const std::exception& error) {
        unreadable_schedules = error.what();
    }
    // A background run's session follows the rules of the project it was started in.
    const std::string rules_of = session ? session->listed_under() : "";
    const ApprovalRules rules(home, rules_of);
    const std::vector<Definition> agents = workspace.empty() ? std::vector<Definition>{} : customization::agents(home, workspace);
    const std::vector<Definition> commands = workspace.empty() ? std::vector<Definition>{} : customization::commands(home, workspace);

    // A list that can't be read says so in its place (docs/design/review-fixes.md §26).
    const std::string unread_policy = workspace.empty() ? "" : policies::problem(home, rules_of);
    const std::string unread_computer = computer::Settings::problem(home), unread_hosts = network_settings::chat_hosts_problem(home), unread_projects = network_settings::projects_problem(home), unread_internet = network_settings::computer_problem(home), unread_remote = remote_servers_problem(home), unread_generation = generation::problem(home),
                      unread_languages = language_servers::problem(home);
    std::string unread_trials, unread_draft;
    const std::optional<ProjectPolicy> policy = workspace.empty() || !unread_policy.empty() ? std::nullopt : policies::load(home, rules_of, true);
    const std::string network_mode = network_settings::mode(home);
    const std::set<std::string> project_hosts = workspace.empty() ? std::set<std::string>{} : network_settings::always_allowed(home, rules_of);
    const std::set<std::string> chat_hosts = network_settings::chat_hosts(home);
    std::vector<Skill> skill_list;
    if (!workspace.empty()) {
        try {
            skill_list = skills::all(Workspace(workspace, rules_of), home);
        } catch (const std::exception&) {
        }
    }
    const std::vector<InstalledBundle> installed = bundles::list(home);
    std::vector<Experiment> trials;
    std::optional<DeliveryDraft> draft;
    std::vector<std::pair<BackgroundTask, TaskStatus>> tasks;
    if (!workspace.empty()) {
        try {
            const Workspace project(workspace);
            try {
                trials = experiments::list(project, home);
            } catch (const std::exception& error) {
                unread_trials = error.what();
            }
            try {
                draft = delivery::current(project, home);
            } catch (const std::exception& error) {
                unread_draft = error.what();
            }
            const Workspace owner(background::project_of(project.root(), home));
            tasks = background::all(&owner, home);
            if (tasks.size() > 12) tasks.resize(12);
        } catch (const std::exception&) {
        }
    }
    // The page is rebuilt only when what it lists changes, so typing in an entry is not interrupted.
    std::string print = workspace + "|" + rules_of + "|" + (session ? session->agent : "") + "|" + problem + "|" + c.mcp_busy;
    for (const auto& rule : rules.rules()) print += (rule.allow ? "+" : "-") + rule.tool + rule.prefix + "|";
    print += rules.problem() + "|";
    print += policy ? policy->name + (policy->hooks ? "h" : "") + join(policy->disabled_tools, ",") + (policy->workflows ? join(*policy->workflows, ",") : "any") + std::to_string(policy->expires) + "|" : "nopolicy|";
    print += network_mode + "|";
    for (const InstalledBundle& bundle : installed) print += bundle.name + bundle.version + "|";
    print += policy ? join(policy->disabled_skills, ",") + "|" : "|";
    for (const std::string& host : project_hosts) print += "h:" + host + "|";
    for (const std::string& host : chat_hosts) print += "c:" + host + "|";
    for (const Skill& skill : skill_list) print += skill.name + skill.source + skill.state() + skill.description + "|";
    for (const Experiment& trial : trials) print += trial.name + "|";
    print += draft ? draft->id + draft->url + "|" : "nodraft|";
    background_shown_ = background_print(tasks, home);
    print += background_shown_;
    for (const Definition& item : agents) print += item.name + "|";
    for (const Definition& item : commands) print += item.name + "|";
    for (const McpServer& server : servers) print += server.name + server.transport() + (server.enabled ? "1" : "0") + join(server.tools, ",") + mcp::variable_names(server) + "|";
    for (const auto& [name, offered] : c.mcp_offered) print += name + std::to_string(offered.size()) + "|";
    for (const Schedule& schedule : all_schedules) print += schedule.id + (schedule.enabled ? "1" : "0") + schedule.last_outcome + std::to_string(schedule.last_run) + "|";
    print += unreadable_schedules + unread_policy + unread_computer + unread_hosts + unread_projects + unread_internet + unread_remote + unread_generation + unread_languages + unread_trials + unread_draft + "|";
    const std::vector<RemoteServer> remote = remote_servers(home);
    for (const RemoteServer& server : remote) print += "r:" + server.url + (server.key.empty() ? "|" : "k|");
    const computer::Settings computer_use = c.computer_settings();
    print += std::string("cu:") + (computer_use.enabled ? "1" : "0") + (computer_use.show_hidden_after ? "1" : "0");
    for (const auto& entry : computer_use.always_allowed) print += "a:" + entry.id + "|";
    for (const auto& entry : computer_use.denied) print += "d:" + entry.id + "|";
    if (c.endpoint) {
        const std::map<std::string, double> kept = generation::values(*c.endpoint, home);
        print += "g:" + c.endpoint->url + " " + c.endpoint->model + "|";
        for (const GenerationField& field : generation::fields()) print += (kept.count(field.key) ? generation::shown(kept.at(field.key), field) : generation::unset(field, unset)) + "|";
    }
    if (print == shown_) return;
    shown_ = print;
    delivery_group_ = task_group_ = computer_group_ = nullptr;
    // A switch flipped on the page rebuilds it; the page stays where it was scrolled.
    const double scrolled = get_vadjustment()->get_value();
    clear(content_);
    Glib::signal_idle().connect_once([this, scrolled] { get_vadjustment()->set_value(scrolled); });

    auto report = [this, &c](const std::function<void()>& work) {
        try {
            work();
        } catch (const std::exception& error) {
            c.notice.emit(error.what());
            // Nothing was changed: a switch goes back to what holds.
            shown_.clear();
        }
        c.changed.emit();
    };
    const auto unread = [&home](AdwPreferencesGroup* into, const std::string& problem) {
        if (!problem.empty()) row(into, problem, home.string());
        return !problem.empty();
    };
    const std::string project = workspace.empty() ? "" : fs::path(workspace).filename().string();

    // ---- computer use (docs/design/computer-use.md §4.1, board B) ----
    {
        AdwPreferencesGroup* computer_group = group(content_, "Computer use", "");
        computer_group_ = GTK_WIDGET(computer_group);
        unread(computer_group, unread_computer);
        AdwActionRow* on = row(computer_group, computer::kSettingsSwitch, computer::kSettingsDetail);
        toggle(on, computer_use.enabled, computer::kSettingsSwitch, [this, &c](bool active) { Glib::signal_idle().connect_once([this, &c, active] { shown_.clear(); c.set_computer_enabled(active); }); });
        AdwPreferencesGroup* always = group(content_, "Always-allowed apps", "");
        if (computer_use.always_allowed.empty() && !unread(always, unread_computer)) row(always, "No apps yet", "Choose Always allow when Mason asks to use an app.");
        for (const auto& entry : computer_use.always_allowed) {
            AdwActionRow* line = row(always, entry.name, "");
            adw_action_row_add_prefix(line, GTK_WIDGET(app_mark(computer::icon_of(entry.id), entry.name, 24)->gobj()));
            const std::string id = entry.id;
            button(line, "Remove", [&c, id] { Glib::signal_idle().connect_once([&c, id] { c.forget_computer_app(id, false); }); });
        }
        AdwPreferencesGroup* denied = group(content_, "Denied apps", computer::kDeniedDetail);
        if (computer_use.denied.empty() && !unread(denied, unread_computer)) row(denied, "No apps", "Add one with /computer deny NAME in mason.");
        for (const auto& entry : computer_use.denied) {
            AdwActionRow* line = row(denied, entry.name, "");
            adw_action_row_add_prefix(line, GTK_WIDGET(app_mark(computer::icon_of(entry.id), entry.name, 24)->gobj()));
            const std::string id = entry.id;
            button(line, "Remove", [&c, id] { Glib::signal_idle().connect_once([&c, id] { c.forget_computer_app(id, true); }); });
        }
        AdwPreferencesGroup* hidden = group(content_, "", "");
        AdwActionRow* again = row(hidden, computer::kShowHidden, computer::kShowHiddenDetail);
        toggle(again, computer_use.show_hidden_after, computer::kShowHidden, [this, &c](bool active) { Glib::signal_idle().connect_once([this, &c, active] { shown_.clear(); c.set_show_hidden_after(active); }); });
        // On Wayland the desktop's own screen-share and remote-control prompt appears the first time.
        const char* type = std::getenv("XDG_SESSION_TYPE");
        if (type && std::string(type) == "wayland") {
            AdwPreferencesGroup* note = group(content_, "", "");
            row(note, "Wayland", "The first time Mason uses an app, your desktop asks to share the screen and allow remote control. Its answer is kept.");
        }
    }

    // ---- saved rules ----
    AdwPreferencesGroup* saved = group(content_, "Saved rules", workspace.empty() ? "Open a project to see the rules saved for it."
        : "What Mason may do in " + fs::path(rules_of).filename().string() + " without asking, and what it never does. Rules never widen the sandbox.");
    if (!workspace.empty()) {
        adw_preferences_group_add(saved, add_rule_row(new_rule_, [this, home, rules_of](const std::string& typed) {
            ApprovalRules(home, rules_of).add(new_rule_.edits ? saved_rules::kEdits : "run_command", typed, new_rule_.allow);
            Glib::signal_idle().connect_once([this] {
                controller_.notice.emit("Rule saved.");
                controller_.changed.emit();
            });
        }));
        if (!rules.problem().empty()) row(saved, rules.problem(), ApprovalRules::folder(home).string());
        else if (rules.rules().empty()) row(saved, "No saved rules", "Add one here, or choose Always Allow… on a question to stop being asked for that command, folder or MCP tool in this project.");
    }
    for (size_t index = 0; index < rules.rules().size(); index++) {
        const auto& rule = rules.rules()[index];
        // The sandbox's own choices are listed under Sandbox.
        if (starts_with(rule.tool, "sandbox_")) continue;
        AdwActionRow* line = row(saved, std::string(rule.allow ? "Allow " : "Deny ") + replace_all(rule.tool, "_", " "), rule.covers());
        button(line, "Revoke", [report, home, rules_of, index] {
            report([&] {
                ApprovalRules current(home, rules_of);
                if (index < current.rules().size()) current.remove(index);
            });
        });
    }

    // ---- agents and commands ----
    AdwPreferencesGroup* agent_group = group(content_, "Agents", "Standing instructions for a session, as Markdown files in .mason/agents (also .agents/agents and .claude/agents) in the project.");
    if (agents.empty()) row(agent_group, "No custom agents", workspace.empty() ? "Open a project first." : "Add a Markdown file to .mason/agents in " + project + ".");
    for (const Definition& agent : agents) {
        const bool current = session && to_lower(session->agent) == to_lower(agent.name);
        AdwActionRow* line = row(agent_group, agent.name, agent.description + "  ·  " + agent.source);
        const std::string name = agent.name;
        button(line, current ? "In Use" : "Use", [&c, name] { c.choose_agent(name); }, !current && !c.running);
    }
    if (session && !session->agent.empty()) {
        AdwActionRow* line = row(agent_group, "Default agent", "Go back to Mason without extra instructions.");
        button(line, "Use Default", [&c] { c.choose_agent("none"); }, !c.running);
    }
    AdwPreferencesGroup* command_group = group(content_, "Slash commands", "Requests you run by name, as Markdown files in .mason/commands (also .claude/commands and .opencode/command). Type the name in the request box.");
    if (commands.empty()) row(command_group, "No custom commands", workspace.empty() ? "Open a project first." : "Add a Markdown file to .mason/commands in " + project + ".");
    for (const Definition& command : commands) row(command_group, "/" + command.name, command.description + "  ·  " + command.source);

    // ---- skills ----
    AdwPreferencesGroup* skill_group = group(content_, "Skills", "Instructions for particular kinds of work, as SKILL.md files in .mason/skills (also .claude/skills and .agents/skills) and in your bundles. Mason reads one when the work fits. A skill switched off is left out for this project.");
    if (workspace.empty()) row(skill_group, "No project open", "Open a project to see its skills.");
    else if (skill_list.empty() && !unread(skill_group, unread_policy)) row(skill_group, "No skills yet", "Choose New Skill… to make one in .mason/skills.");
    for (const Skill& skill : skill_list) {
        AdwActionRow* line = row(skill_group, skill.name, skill.source + "  ·  " + skill.description);
        const std::string path = skill.file.string(), name = skill.name, title = skill.name;
        button(line, "Open", [this, path] { open_file(path, false); });
        button(line, "Show in Folder", [this, path] { open_file(path, true); });
        button(line, "View", [this, path, title] {
            std::string text;
            try {
                text = read_file(path);
            } catch (const std::exception& error) {
                text = error.what();
            }
            show_text(title + " · SKILL.md", path, text);
        });
        if (skill.shadowed()) {
            auto* hidden = dim_label("Hidden by " + skill.shadowed_by);
            hidden->set_valign(Gtk::Align::CENTER);
            adw_action_row_add_suffix(line, GTK_WIDGET(hidden->gobj()));
        } else {
            toggle(line, skill.enabled, "Use the skill " + name, [report, home, rules_of, name](bool on) { report([&] { policies::set_skill(name, on, rules_of, home); }); });
        }
    }
    if (!workspace.empty()) {
        AdwActionRow* new_row = row(skill_group, "New skill", "Makes .mason/skills/NAME/SKILL.md from a short template and opens it.");
        button(new_row, "New Skill…", [this, workspace] { new_skill(workspace); });
    }

    // ---- tools ----
    AdwPreferencesGroup* tools_group = group(content_, "Tools", workspace.empty() ? "Every tool Mason can be offered. Open a project to switch tools off for it."
        : "Every tool Mason can be offered in " + project + ". A tool switched off is not offered at all. Kept in the project's policy, outside the project.");
    unread(tools_group, unread_policy);
    const std::vector<std::string> tools_off = policy ? policy->disabled_tools : std::vector<std::string>{};
    for (const auto& [group_key, group_title] : tool_catalogue::groups()) {
        int total = 0, on = 0;
        for (const CatalogueTool& tool : tool_catalogue::all()) {
            if (tool.group != group_key) continue;
            total++;
            if (tool.always_on || std::find(tools_off.begin(), tools_off.end(), tool.name) == tools_off.end()) on++;
        }
        GtkWidget* expander = adw_expander_row_new();
        adw_preferences_row_set_title(ADW_PREFERENCES_ROW(expander), group_title.c_str());
        adw_expander_row_set_subtitle(ADW_EXPANDER_ROW(expander), (std::to_string(on) + " of " + std::to_string(total) + " on").c_str());
        // An open group stays open when the page is rebuilt.
        adw_expander_row_set_expanded(ADW_EXPANDER_ROW(expander), open_tool_groups_.count(group_key) > 0);
        auto* key = new std::string(group_key);
        using Opened = std::pair<SettingsPage*, std::string*>;
        g_signal_connect_data(expander, "notify::expanded", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer data) {
            auto* page = static_cast<Opened*>(data);
            if (adw_expander_row_get_expanded(ADW_EXPANDER_ROW(row))) page->first->open_tool_groups_.insert(*page->second);
            else page->first->open_tool_groups_.erase(*page->second);
        }), new Opened(this, key), +[](gpointer data, GClosure*) {
            auto* pair = static_cast<Opened*>(data);
            delete pair->second;
            delete pair;
        }, GConnectFlags(0));
        for (const CatalogueTool& tool : tool_catalogue::all()) {
            if (tool.group != group_key) continue;
            GtkWidget* tool_row = adw_action_row_new();
            adw_preferences_row_set_title(ADW_PREFERENCES_ROW(tool_row), tool.name.c_str());
            std::string about = tool.line;
            if (tool.changes) about += "  ·  Changes files or runs commands";
            if (tool.internet) about += "  ·  Uses the internet";
            adw_action_row_set_subtitle(ADW_ACTION_ROW(tool_row), Glib::Markup::escape_text(about).c_str());
            if (tool.always_on) {
                auto* always = dim_label("Always on");
                always->set_valign(Gtk::Align::CENTER);
                adw_action_row_add_suffix(ADW_ACTION_ROW(tool_row), GTK_WIDGET(always->gobj()));
            } else {
                const std::string name = tool.name;
                const bool active = std::find(tools_off.begin(), tools_off.end(), tool.name) == tools_off.end();
                Gtk::Switch* control = toggle(ADW_ACTION_ROW(tool_row), active, "Offer " + name, [report, home, rules_of, name](bool enabled) { report([&] { policies::set_tool(name, enabled, rules_of, home); }); });
                control->set_sensitive(!workspace.empty());
            }
            adw_expander_row_add_row(ADW_EXPANDER_ROW(expander), tool_row);
        }
        adw_preferences_group_add(tools_group, expander);
    }

    // ---- MCP servers ----
    AdwPreferencesGroup* mcp_group = group(content_, "MCP servers", "Servers on this computer whose tools Mason may call. Every call shows its arguments and asks first. Registered for all projects, in Mason's data folder.");
    unread(mcp_group, problem);
    for (const McpServer& server : servers) {
        const std::string name = server.name;
        AdwActionRow* line = row(mcp_group, server.name, server.transport() + "\n" + (server.tools.empty() ? "No tools allowed yet" : "May call: " + join(server.tools, ", ")) + (server.env.empty() ? "" : "\nEnvironment: " + mcp::variable_names(server)));
        if (!server.env.empty()) adw_action_row_set_subtitle_lines(line, 4);
        button(line, c.mcp_busy == name ? "Asking…" : "Discover Tools", [&c, name] { c.discover_mcp(name); }, c.mcp_busy.empty());
        button(line, "Remove", [report, home, name] {
            report([&] {
                std::vector<McpServer> all = mcp::to_change(home);
                all.erase(std::remove_if(all.begin(), all.end(), [&](const McpServer& item) { return item.name == name; }), all.end());
                mcp::save(all, home);
            });
        });
        toggle(line, server.enabled, "Use " + name, [report, home, name](bool on) {
            report([&] {
                std::vector<McpServer> all = mcp::to_change(home);
                for (McpServer& item : all) {
                    if (item.name == name) item.enabled = on;
                }
                mcp::save(all, home);
            });
        });
        const auto offered = c.mcp_offered.find(name);
        if (offered == c.mcp_offered.end()) continue;
        for (const McpTool& tool : offered->second) {
            AdwActionRow* tool_row = row(mcp_group, "      " + tool.name, "      " + tool.description);
            const std::string tool_name = tool.name;
            toggle(tool_row, server.allows_tool(tool.name), "Allow " + tool.name, [report, home, name, tool_name](bool on) {
                report([&] {
                    std::vector<McpServer> all = mcp::to_change(home);
                    for (McpServer& item : all) {
                        if (item.name != name) continue;
                        item.tools.erase(std::remove(item.tools.begin(), item.tools.end(), tool_name), item.tools.end());
                        if (on) item.tools.push_back(tool_name);
                    }
                    mcp::save(all, home);
                });
            });
        }
    }
    entry_row(mcp_group, "Add a server", "NAME  http://127.0.0.1:PORT/mcp   or   NAME  [--env NAME=VALUE]  PROGRAM  arguments", "Add", [report, home, &c](const std::string& text) {
        std::string added;
        report([&] {
            const std::vector<std::string> words = mcp::command_words(text);
            if (words.size() < 2) throw Error("Give a name, then the server's http address on this computer or a program.");
            std::vector<McpServer> all = mcp::to_change(home);
            const McpServer server = mcp::typed(words);
            mcp::validate(server);
            all.push_back(server);
            mcp::save(all, home);
            added = server.name;
        });
        if (!added.empty()) c.discover_mcp(added);
    });

    // ---- internet ----
    AdwPreferencesGroup* internet_group = group(content_, "Internet", "Web pages are read over HTTPS from public hosts only. Every new host asks first.");
    if (!unread_internet.empty()) {
        unread(internet_group, unread_internet + " It counts as off.");
    } else {
        // Three choices, as on Windows: the default (commands and the web tools ask), web only, or off for both.
        GtkWidget* choice = adw_combo_row_new();
        adw_preferences_row_set_title(ADW_PREFERENCES_ROW(choice), "Internet for new sessions and Chat");
        adw_action_row_set_subtitle(ADW_ACTION_ROW(choice), (network_settings::describe(network_mode) + " Sandboxed commands in Auto and web_fetch/web_search. Each session can change its own with /network.").c_str());
        adw_action_row_set_subtitle_lines(ADW_ACTION_ROW(choice), 4);
        GtkStringList* modes = gtk_string_list_new(nullptr);
        for (const char* name : network_settings::labels()) gtk_string_list_append(modes, name);
        adw_combo_row_set_model(ADW_COMBO_ROW(choice), G_LIST_MODEL(modes));
        g_object_unref(modes);
        guint selected_mode = 0;
        for (guint i = 0; i < network_settings::modes().size(); i++) {
            if (network_mode == network_settings::modes()[i]) selected_mode = i;
        }
        adw_combo_row_set_selected(ADW_COMBO_ROW(choice), selected_mode);
        auto* chosen = new std::function<void(guint)>([report, home](guint selected) {
            report([&] { network_settings::set_computer(home, network_settings::modes()[std::min<guint>(selected, 2)]); });
        });
        g_signal_connect_data(choice, "notify::selected", G_CALLBACK(+[](GObject* row, GParamSpec*, gpointer data) {
            const guint selected = adw_combo_row_get_selected(ADW_COMBO_ROW(row));
            // Run once the combo's own handling is over, as the page rebuilds itself.
            auto* call = new std::function<void()>([action = *static_cast<std::function<void(guint)>*>(data), selected] { action(selected); });
            g_idle_add_once(+[](gpointer pending) {
                auto* run = static_cast<std::function<void()>*>(pending);
                (*run)();
                delete run;
            }, call);
        }), chosen, +[](gpointer data, GClosure*) { delete static_cast<std::function<void(guint)>*>(data); }, GConnectFlags(0));
        adw_preferences_group_add(internet_group, choice);
    }
    if (!workspace.empty()) {
        const std::string where = fs::path(rules_of).filename().string();
        if (!rules.problem().empty()) row(internet_group, rules.problem(), ApprovalRules::folder(home).string());
        else if (project_hosts.empty()) row(internet_group, "No hosts always allowed in " + where, "Choose Always Allow when Mason asks to read a host or a command asks to reach one.");
        for (const std::string& host : project_hosts) {
            AdwActionRow* line = row(internet_group, host, "Always allowed in " + where);
            button(line, "Remove", [report, home, rules_of, host] { report([&] { network_settings::forget(home, rules_of, host); }); });
        }
    }
    unread(internet_group, unread_projects);
    unread(internet_group, unread_hosts);
    for (const std::string& host : chat_hosts) {
        AdwActionRow* line = row(internet_group, host, "Always allowed in Chat, on this computer");
        button(line, "Remove", [report, home, host] { report([&] { network_settings::forget_in_chat(home, host); }); });
    }

    // ---- sandbox (docs/design/sandbox.md) ----
    if (!workspace.empty()) {
        const sandbox::ProjectSettings box = sandbox::load(home, rules_of);
        AdwPreferencesGroup* sandbox_group = group(content_, "Sandbox", "Commands in Auto write " + project + ", your cache folder and a private /tmp. Credential folders and Mason's data are hidden. When something is blocked, Mason asks and keeps your answer here.");
        if (!box.problem.empty()) row(sandbox_group, box.problem, ApprovalRules::folder(home).string());
        for (const std::string& folder : box.writable) {
            AdwActionRow* line = row(sandbox_group, folder, "Commands may write here in " + project);
            button(line, "Remove", [report, home, rules_of, folder] { report([&] { sandbox::forget_write(home, rules_of, folder); }); });
        }
        for (const std::string& path : box.deny_read) {
            AdwActionRow* line = row(sandbox_group, path, "Hidden from commands in " + project);
            button(line, "Remove", [report, home, rules_of, path] { report([&] { sandbox::forget_deny_read(home, rules_of, path); }); });
        }
        for (const std::string& name : box.env_pass) {
            AdwActionRow* line = row(sandbox_group, name, "Passed through to commands although its name looks secret");
            button(line, "Remove", [report, home, rules_of, name] { report([&] { sandbox::forget_env(home, rules_of, name); }); });
        }
        AdwActionRow* reads = row(sandbox_group, "Block reading outside the project", "Hides your whole home folder from commands, except the folders they may write.");
        toggle(reads, box.hide_home, "Block reading outside the project", [report, home, rules_of](bool on) { report([&] { sandbox::set_hide_home(home, rules_of, on); }); });
        std::string servers_detail = "A server one command starts can be reached by later commands and by your browser at the same localhost port.";
        if (box.local_servers) {
            for (int port : sandbox::forwarded_ports(workspace)) servers_detail += "\nhttp://127.0.0.1:" + std::to_string(port);
        }
        AdwActionRow* servers = row(sandbox_group, "Local servers", servers_detail);
        toggle(servers, box.local_servers, "Local servers", [report, home, rules_of](bool on) { report([&] { sandbox::set_local_servers(home, rules_of, on); }); });
        entry_row(sandbox_group, "Allow writing to a folder", "~/.npm  or  /full/path", "Allow", [report, home, rules_of](const std::string& text) { report([&] { sandbox::allow_write(home, rules_of, text); }); });
        entry_row(sandbox_group, "Hide a path from commands", "~/secrets  or  config/local.env", "Hide", [report, home, rules_of](const std::string& text) { report([&] { sandbox::deny_read(home, rules_of, text); }); });
        entry_row(sandbox_group, "Pass a variable through", "NPM_TOKEN", "Pass", [report, home, rules_of](const std::string& text) { report([&] { sandbox::pass_env(home, rules_of, text); }); });
    }

    // ---- schedules ----
    AdwPreferencesGroup* schedule_group = group(content_, "Schedules", "Requests Mason runs by itself while this app is open (or when mason --run-due is run). A scheduled run is unattended: nothing is approved for it, so it runs at Plan unless it is marked Auto.");
    if (!unreadable_schedules.empty()) row(schedule_group, unreadable_schedules, home.string());
    else if (all_schedules.empty()) row(schedule_group, "No schedules", "Add one below. It will work in the current project with the model that is running now.");
    for (const Schedule& schedule : all_schedules) {
        const std::string name = schedule.name;
        std::string detail = schedule.summary() + "  ·  " + (schedule.automatic ? "Auto" : "Plan") + "  ·  " + fs::path(schedule.workspace).filename().string() + "\n" + utf8_prefix(schedule.prompt, 120);
        if (!schedules::folder_there(schedule)) detail += std::string("\n") + schedules::kFolderGone + ": " + schedule.workspace;
        else if (!schedule.last_outcome.empty()) detail += "\nLast run: " + schedule.last_outcome;
        AdwActionRow* line = row(schedule_group, schedule.name, detail);
        button(line, "Run Now", [&c, name] { c.schedule_command("run " + name); });
        button(line, "Remove", [&c, name] { c.schedule_command("remove " + name); c.changed.emit(); });
        toggle(line, schedule.enabled, "Run " + name + " on schedule", [&c, name](bool on) { c.schedule_command(std::string(on ? "on " : "off ") + name); c.changed.emit(); });
    }
    entry_row(schedule_group, "Add a schedule", "NAME  daily 09:00  [auto]  --  what to do    (also hourly :MM, weekdays HH:MM, weekly DAY HH:MM)", "Add", [&c](const std::string& text) {
        c.schedule_command("add " + text);
        c.changed.emit();
    });

    // ---- what follows shares its code with the command line: each control runs the command it names ----
    auto run = [&c](const std::string& name, const std::string& rest) { c.host_command(name, rest); };

    // ---- project policy ----
    if (session) {
        AdwPreferencesGroup* policy_group = group(content_, "Project policy", "Limits for this project, kept outside it so nothing in the project can change them.");
        if (!unread_policy.empty()) button(row(policy_group, unread_policy, "Nothing runs in this project until then."), "Remove Policy", [run] { run("/policy", "clear"); });
        AdwActionRow* hooks = row(policy_group, "Run the project's hooks", "At Auto and Full access, workflows marked afterEdit run after each edit, and ones marked beforeVerify must pass before a request may finish. Below those, Mason asks before it runs one marked beforeVerify.");
        toggle(hooks, policy && policy->hooks, "Run the project's hooks", [this, run](bool on) { shown_.clear(); run("/policy", on ? "hooks on" : "hooks off"); });
        row(policy_group, "Workflows that may run", policy && policy->workflows ? (policy->workflows->empty() ? std::string("None") : join(*policy->workflows, ", ")) : "Any workflow in mason.workflows.json.");
        entry_row(policy_group, "Limit workflows", "test lint    (or: any)", "Set", [run](const std::string& text) { run("/policy", "workflows " + text); });
        if (policy) {
            AdwActionRow* clear_row = row(policy_group, "Policy " + policy->name, policy->expires != 0 ? "It lapses by itself; see /policy for the date." : "It stays until you remove it.");
            button(clear_row, "Remove Policy", [run] { run("/policy", "clear"); });
        }
    }

    // ---- model servers on other computers (docs/design/harness-parity.md §15) ----
    {
        AdwPreferencesGroup* remote_group = group(content_, "Model servers on other computers", "A model server elsewhere on your network, used only once you add it here. Its API key is sent to that host only.");
        unread(remote_group, unread_remote);
        for (const RemoteServer& server : remote) {
            const std::string url = server.url;
            AdwActionRow* line = row(remote_group, url, std::string("Remote") + (server.key.empty() ? "" : " · with an API key"));
            button(line, "Remove", [run, url] { run("/remote", "remove " + url); });
        }
        entry_row(remote_group, "Add a server", "http://192.168.1.20:8080  [API_KEY]", "Add", [run](const std::string& text) { run("/remote", "add " + text); });
    }

    // ---- generation settings ----
    AdwPreferencesGroup* generation_group = group(content_, "Generation settings", "Kept for the model in use, and sent whenever it works as the coding agent. A setting you leave alone is the server's. "
                                                                                     "Top K, Min P and repeat penalty are llama.cpp's. Chats have their own options.");
    unread(generation_group, unread_generation);
    if (!c.endpoint) {
        row(generation_group, "No model in use", "Start or choose a model first.");
    } else {
        const std::map<std::string, double> kept = generation::values(*c.endpoint, home);
        for (const GenerationField& field : generation::fields()) {
            const auto found = kept.find(field.key);
            const std::string key = field.key;
            const std::string range = key == "seed" ? "A whole number, or off" : generation::shown(field.low, field) + " to " + generation::shown(field.high, field) + ", or off";
            entry_row(generation_group, field.label + ": " + (found == kept.end() ? generation::unset(field, unset) : generation::shown(found->second, field)), range, "Set",
                      [run, key](const std::string& text) { run("/generation", key + " " + text); });
        }
        if (!kept.empty()) {
            AdwActionRow* clear_generation = row(generation_group, "All of them", c.endpoint->model + " at " + c.endpoint->url);
            button(clear_generation, "Use the Server's Defaults", [run] { run("/generation", "clear"); });
        }
    }

    // ---- bundles ----
    AdwPreferencesGroup* bundle_group = group(content_, "Bundles", "Folders of skills and documentation, installed once for every project. A bundle may also name MCP servers; they are added switched off.");
    if (installed.empty()) row(bundle_group, "No bundles", "A bundle is a folder with bundle.json, skills/NAME/SKILL.md and docs/*.md.");
    for (const InstalledBundle& bundle : installed) {
        const std::string name = bundle.name;
        AdwActionRow* line = row(bundle_group, bundle.name + " " + bundle.version, bundle.description);
        button(line, "Add Its Servers", [run, name] { run("/bundle", "servers " + name + " add"); });
        button(line, "Remove", [run, name] { run("/bundle", "remove " + name); });
    }
    AdwActionRow* install_row = row(bundle_group, "Install a bundle", "Choose the bundle's folder.");
    button(install_row, "Choose Folder…", [this, run] {
        auto dialog = Gtk::FileDialog::create();
        dialog->set_title("Install a Bundle");
        auto* window = dynamic_cast<Gtk::Window*>(get_root());
        if (!window) return;
        dialog->select_folder(*window, [dialog, run](const Glib::RefPtr<Gio::AsyncResult>& result) {
            try {
                if (const auto folder = dialog->select_folder_finish(result)) run("/bundle", "install " + folder->get_path());
            } catch (const Glib::Error&) {
                // Cancelled.
            }
        });
    });

    // ---- language servers ----
    AdwPreferencesGroup* language_group = group(content_, "Language servers", "After each edit Mason hands the file to its language's server, and the errors the server reports go back to the model. "
                                                                               "A server runs in the sandbox in Auto, and asks first otherwise. Mason installs one only when you choose Install, using that language's own tool.");
    std::vector<const Language*> languages;
    if (!workspace.empty()) {
        try {
            languages = language_servers::present(Workspace(workspace));
        } catch (const std::exception&) {
        }
    }
    const bool every_language = languages.empty();
    if (every_language) {
        for (const Language& entry : language_servers::known()) languages.push_back(&entry);
    }
    unread(language_group, unread_languages);
    for (const Language* language : languages) {
        const LanguageState found = language_servers::state(*language, home, workspace);
        const auto [said, can_install] = language_servers::described(*language, home, workspace);
        // With no project open every language is listed, so only the ones that can be acted on are shown.
        if (every_language && !found.installed && !can_install) continue;
        AdwActionRow* line = row(language_group, language->name, said);
        const std::string key = language->key;
        if (can_install) button(line, "Install", [run, key] { run("/languages", "install " + key); });
    }

    if (!session) return;

    // ---- experiments ----
    AdwPreferencesGroup* experiment_group = group(content_, "Experiments", "Copies of this project in their own Git worktrees, each started from the project exactly as it stood. Try something there, then bring back the hunks you want.");
    if (trials.empty() && !unread(experiment_group, unread_trials)) row(experiment_group, "No experiments", "Name one below to copy the project, uncommitted and untracked files included, into a worktree beside it.");
    for (const Experiment& trial : trials) {
        const std::string name = trial.name, path = trial.path;
        AdwActionRow* line = row(experiment_group, trial.name, trial.path + "\nBranch " + trial.branch);
        button(line, "What Changed", [run, name] { run("/experiment", "diff " + name); });
        button(line, "Open Here", [&c, path] { c.new_session(path); });
        button(line, "Forget", [run, name] { run("/experiment", "forget " + name); });
    }
    entry_row(experiment_group, "Start an experiment", "name", "Start", [run](const std::string& text) { run("/experiment", "new " + text); });
    entry_row(experiment_group, "See one file's hunks", "NAME  PATH", "Show", [run](const std::string& text) { run("/experiment", "diff " + text); });
    entry_row(experiment_group, "Apply a hunk to this project", "NAME  PATH  ID    (or: all)", "Apply", [run](const std::string& text) { run("/experiment", "apply " + text); });

    // ---- pull request ----
    AdwPreferencesGroup* delivery_group = group(content_, "Pull request", "One commit made from the hunks you choose, without touching your files, index or branches. Publishing pushes it to a new branch and opens a draft pull request through gh.");
    delivery_group_ = GTK_WIDGET(delivery_group);
    if (draft) {
        AdwActionRow* line = row(delivery_group, draft->title, "Onto " + draft->base + "  ·  commit " + draft->commit.substr(0, 12) + "  ·  " + std::to_string(draft->paths.size()) + (draft->paths.size() == 1 ? " file" : " files") +
                                                                 (draft->url.empty() ? "\nNot published" : "\n" + draft->url));
        if (draft->url.empty()) button(line, "Publish", [run] { run("/deliver", "publish"); });
        else {
            button(line, "Feedback", [run] { run("/deliver", "feedback"); });
            button(line, "Send to Mason", [run] { run("/deliver", "feedback send"); });
        }
    } else if (!unread(delivery_group, unread_draft)) {
        row(delivery_group, "No draft", "Review against a branch, then draft from the hunks listed.");
    }
    entry_row(delivery_group, "Review against a branch", "main", "Review", [run](const std::string& text) { run("/deliver", "review " + text); });
    entry_row(delivery_group, "Draft a pull request", "main  all  Fix the cart total    (or hunk ids separated by commas)", "Draft", [run](const std::string& text) { run("/deliver", "draft " + text); });

    // ---- background runs ----
    AdwPreferencesGroup* task_group = group(content_, "Background", std::string(background::kExplainer) + " Runs keep going after you close Mason; approvals they need wait here.");
    task_group_ = GTK_WIDGET(task_group);
    if (tasks.empty()) row(task_group, "No background runs", "Start one with Run in the background beside Run here (Ctrl+Shift+Enter), or below.");
    for (const auto& [task, status] : tasks) {
        const std::string id = task.id;
        const bool gone = background::discarded(id, home);
        const std::string tone = status.state == background::kDone ? "done" : status.state == background::kNeedsOk ? "recheck" : status.state == background::kFailed ? "danger"
                               : status.active() ? "ready" : "blocked";
        auto state_pill = [&](const std::string& text) {
            auto* label = Gtk::make_managed<Gtk::Label>(text);
            label->add_css_class("state-pill");
            label->add_css_class("state-" + tone);
            label->set_valign(Gtk::Align::CENTER);
            return GTK_WIDGET(label->gobj());
        };
        if (status.state == background::kDone && task.isolated() && !gone && !status.files.empty()) {
            // The Done card: where it worked and what Mason caught, each changed file to tick, and what to do with them.
            GtkWidget* card = adw_expander_row_new();
            adw_preferences_row_set_title(ADW_PREFERENCES_ROW(card), Glib::Markup::escape_text(task.title()).c_str());
            adw_expander_row_set_subtitle(ADW_EXPANDER_ROW(card), Glib::Markup::escape_text(background::done_line(task, status)).c_str());
            adw_expander_row_add_prefix(ADW_EXPANDER_ROW(card), state_pill(background::kDone));
            const std::vector<std::string> done = background::applied(id, home);
            auto apply_button = Gtk::make_managed<Gtk::Button>();
            std::set<std::string>& unticked = unticked_[id];
            auto count = [this, id, files = status.files, apply_button] {
                const std::set<std::string>& off = unticked_[id];
                int chosen = 0;
                for (const ChangedFile& file : files) chosen += off.count(file.path) ? 0 : 1;
                apply_button->set_label("Apply " + std::to_string(chosen) + (chosen == 1 ? " file" : " files"));
                apply_button->set_sensitive(chosen > 0);
            };
            for (const ChangedFile& file : status.files) {
                GtkWidget* line = adw_action_row_new();
                adw_preferences_row_set_title(ADW_PREFERENCES_ROW(line), Glib::Markup::escape_text(file.path).c_str());
                const bool was_applied = std::find(done.begin(), done.end(), file.path) != done.end();
                const std::string counts = "+" + std::to_string(file.added) + " \u2212" + std::to_string(file.removed) + " · " + std::to_string(file.hunks) + (file.hunks == 1 ? " hunk" : " hunks") + (was_applied ? " · applied" : "");
                adw_action_row_set_subtitle(ADW_ACTION_ROW(line), counts.c_str());
                auto* tick = Gtk::make_managed<Gtk::CheckButton>();
                tick->set_active(!unticked.count(file.path));
                tick->set_valign(Gtk::Align::CENTER);
                gtk_accessible_update_property(GTK_ACCESSIBLE(tick->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Apply " + file.path).c_str(), -1);
                tick->signal_toggled().connect([this, id, path = file.path, tick, count] {
                    if (tick->get_active()) unticked_[id].erase(path);
                    else unticked_[id].insert(path);
                    count();
                });
                adw_action_row_add_prefix(ADW_ACTION_ROW(line), GTK_WIDGET(tick->gobj()));
                adw_action_row_set_activatable_widget(ADW_ACTION_ROW(line), GTK_WIDGET(tick->gobj()));
                adw_expander_row_add_row(ADW_EXPANDER_ROW(card), line);
            }
            GtkWidget* actions = adw_action_row_new();
            adw_preferences_row_set_title(ADW_PREFERENCES_ROW(actions), Glib::Markup::escape_text("Branch " + task.branch).c_str());
            apply_button->set_valign(Gtk::Align::CENTER);
            apply_button->add_css_class("suggested-action");
            apply_button->signal_clicked().connect([this, id, files = status.files] {
                std::vector<std::string> chosen;
                for (const ChangedFile& file : files) {
                    if (!unticked_[id].count(file.path)) chosen.push_back(file.path);
                }
                if (!chosen.empty()) controller_.background_apply(id, chosen);
            });
            count();
            auto* open = Gtk::make_managed<Gtk::Button>("Open the run");
            open->set_valign(Gtk::Align::CENTER);
            open->signal_clicked().connect([this, id] { controller_.open_background(id); });
            auto* drop = Gtk::make_managed<Gtk::Button>("Discard");
            drop->set_valign(Gtk::Align::CENTER);
            drop->add_css_class("destructive-action");
            drop->signal_clicked().connect([this, id, title = task.title(), branch = task.branch, place = task.run_in] { confirm_discard(id, title, branch, place); });
            adw_action_row_add_suffix(ADW_ACTION_ROW(actions), GTK_WIDGET(apply_button->gobj()));
            adw_action_row_add_suffix(ADW_ACTION_ROW(actions), GTK_WIDGET(open->gobj()));
            adw_action_row_add_suffix(ADW_ACTION_ROW(actions), GTK_WIDGET(drop->gobj()));
            adw_expander_row_add_row(ADW_EXPANDER_ROW(card), actions);
            // A card stays open across rebuilds, and the one a notification was about opens by itself.
            if (controller_.background_focus == id || expanded_.count(id)) adw_expander_row_set_expanded(ADW_EXPANDER_ROW(card), true);
            auto* remembered = new std::pair<SettingsPage*, std::string>(this, id);
            auto toggled = +[](GObject* row, GParamSpec*, gpointer data) {
                auto* pair = static_cast<std::pair<SettingsPage*, std::string>*>(data);
                if (adw_expander_row_get_expanded(ADW_EXPANDER_ROW(row))) pair->first->expanded_.insert(pair->second);
                else pair->first->expanded_.erase(pair->second);
            };
            auto forget = +[](gpointer data, GClosure*) { delete static_cast<std::pair<SettingsPage*, std::string>*>(data); };
            g_signal_connect_data(card, "notify::expanded", G_CALLBACK(toggled), remembered, forget, GConnectFlags(0));
            adw_preferences_group_add(task_group, card);
            continue;
        }
        std::string detail = background::state_line(task, status);
        if (status.state == background::kDone || status.state == background::kStopped || status.state == background::kFailed) detail += "\n" + background::done_line(task, status);
        if (gone) detail += "\nDiscarded";
        else if (task.isolated()) detail += "\nIn worktree " + task.branch;
        else detail += "\n" + std::string(background::kNoGitWarning);
        AdwActionRow* line = row(task_group, task.title(), detail);
        const std::string pill_text = status.state == background::kRunning ? std::string(background::kRunning) : status.state;
        adw_action_row_add_prefix(line, state_pill(pill_text));
        // Its question is answered in the run, where all of it stands with every answer (docs/design/review-fixes.md §22).
        if (!status.session.empty()) button(line, status.approval ? "Answer" : "Open the run", [this, id] { controller_.open_background(id); });
        if (status.active()) button(line, "Stop", [this, id] { controller_.background_stop(id); });
        else if (!gone) button(line, "Discard", [this, id, title = task.title(), branch = task.branch, place = task.run_in] { confirm_discard(id, title, branch, place); });
    }
    entry_row(task_group, "Run in the background", "What to do", "Start", [this](const std::string& text) { controller_.run_in_background(text); });
}

std::string SettingsPage::background_print(const std::vector<std::pair<BackgroundTask, TaskStatus>>& tasks, const fs::path& home) const {
    std::string print;
    for (const auto& [task, status] : tasks) {
        print += task.id + status.state + status.detail + std::to_string(status.step) + "." + std::to_string(status.caught) +
                 (status.approval ? status.approval->id : "") + std::to_string(status.files.size()) + (background::discarded(task.id, home) ? "d" : "") +
                 std::to_string(background::applied(task.id, home).size()) + "|";
    }
    return print + controller_.background_focus;
}

void SettingsPage::refresh_background() {
    if (!get_mapped()) return;
    const Session* session = controller_.session();
    const fs::path home = controller_.home();
    if (!session || home.empty()) return;
    std::vector<std::pair<BackgroundTask, TaskStatus>> tasks;
    try {
        const Workspace project(background::project_of(session->workspace, home));
        tasks = background::all(&project, home);
        if (tasks.size() > 12) tasks.resize(12);
    } catch (const std::exception&) {
        return;
    }
    if (background_print(tasks, home) == background_shown_) return;
    // Someone typing in one of the page's boxes keeps their text: the list catches up once they leave it.
    if (GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()))) {
        GtkWidget* focus = gtk_root_get_focus(root);
        if (focus && GTK_IS_EDITABLE(focus) && gtk_widget_is_ancestor(focus, GTK_WIDGET(gobj()))) return;
    }
    shown_.clear();
    refresh();
}

void SettingsPage::confirm_discard(const std::string& id, const std::string& title, const std::string& branch, const std::string& place) {
    const std::string heading = "Discard " + title + "?";
    const std::string body = branch.empty() ? "It worked in the project folder, so its changes stay. Only its entry in this list is removed."
                                            : "This removes its worktree " + place + " and the branch " + branch + ", and any changes you have not applied.";
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* pair = static_cast<std::pair<SettingsPage*, std::string>*>(data);
        if (response && std::string(response) == "discard") pair->first->controller_.background_discard(pair->second);
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<std::pair<SettingsPage*, std::string>*>(data); };
    auto* request = new std::pair<SettingsPage*, std::string>(this, id);
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(heading.c_str(), body.c_str());
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "cancel", "Keep it");
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "discard", "Discard");
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "discard", ADW_RESPONSE_DESTRUCTIVE);
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(gobj()));
#else
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
    GtkWidget* dialog = adw_message_dialog_new(root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, heading.c_str(), body.c_str());
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "cancel", "Keep it");
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "discard", "Discard");
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "discard", ADW_RESPONSE_DESTRUCTIVE);
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

void SettingsPage::open_file(const std::string& path, bool folder) {
    GFile* file = g_file_new_for_path(path.c_str());
    GtkFileLauncher* launcher = gtk_file_launcher_new(file);
    g_object_unref(file);
    GtkWindow* window = GTK_WINDOW(gtk_widget_get_root(GTK_WIDGET(gobj())));
    auto finished = +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_file_launcher_launch_finish(GTK_FILE_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    };
    auto finished_folder = +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_file_launcher_open_containing_folder_finish(GTK_FILE_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    };
    if (folder) gtk_file_launcher_open_containing_folder(launcher, window, nullptr, finished_folder, nullptr);
    else gtk_file_launcher_launch(launcher, window, nullptr, finished, nullptr);
}

void SettingsPage::show_text(const std::string& title, const std::string& path, const std::string& text) {
    auto* view = Gtk::make_managed<Gtk::TextView>();
    view->set_editable(false);
    view->set_cursor_visible(false);
    view->set_monospace(true);
    view->set_wrap_mode(Gtk::WrapMode::WORD_CHAR);
    view->set_left_margin(12);
    view->set_right_margin(12);
    view->set_top_margin(12);
    view->set_bottom_margin(12);
    view->get_buffer()->set_text(text);
    gtk_accessible_update_property(GTK_ACCESSIBLE(view->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, title.c_str(), -1);
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_child(*view);
    scroll->set_vexpand(true);
    auto* where = dim_label(path);
    where->add_css_class("caption");
    where->set_margin(8);
    where->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
    auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    body->append(*scroll);
    body->append(*where);
    GtkWidget* toolbar = adw_toolbar_view_new();
    GtkWidget* header = adw_header_bar_new();
    adw_header_bar_set_title_widget(ADW_HEADER_BAR(header), adw_window_title_new(title.c_str(), ""));
    adw_toolbar_view_add_top_bar(ADW_TOOLBAR_VIEW(toolbar), header);
    adw_toolbar_view_set_content(ADW_TOOLBAR_VIEW(toolbar), GTK_WIDGET(body->gobj()));
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_dialog_new();
    adw_dialog_set_title(dialog, title.c_str());
    adw_dialog_set_content_width(dialog, 680);
    adw_dialog_set_content_height(dialog, 560);
    adw_dialog_set_child(dialog, toolbar);
    adw_dialog_present(dialog, GTK_WIDGET(gobj()));
#else
    GtkWidget* window = adw_window_new();
    gtk_window_set_title(GTK_WINDOW(window), title.c_str());
    gtk_window_set_default_size(GTK_WINDOW(window), 680, 560);
    gtk_window_set_modal(GTK_WINDOW(window), true);
    gtk_window_set_transient_for(GTK_WINDOW(window), GTK_WINDOW(gtk_widget_get_root(GTK_WIDGET(gobj()))));
    adw_window_set_content(ADW_WINDOW(window), toolbar);
    gtk_window_present(GTK_WINDOW(window));
#endif
}

void SettingsPage::new_skill(const std::string& workspace) {
    struct Request {
        SettingsPage* page;
        std::string workspace;
        GtkWidget *name, *description;
    };
    auto* fields = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    auto* name = Gtk::make_managed<Gtk::Entry>();
    name->set_placeholder_text("Name, such as release-notes");
    gtk_accessible_update_property(GTK_ACCESSIBLE(name->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Skill name", -1);
    auto* description = Gtk::make_managed<Gtk::Entry>();
    description->set_placeholder_text("When to use it, in one line");
    gtk_accessible_update_property(GTK_ACCESSIBLE(description->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Skill description", -1);
    fields->append(*name);
    fields->append(*description);
    auto* request = new Request{this, workspace, GTK_WIDGET(name->gobj()), GTK_WIDGET(description->gobj())};
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* request = static_cast<Request*>(data);
        if (std::string(response) != "create") return;
        Controller& c = request->page->controller_;
        try {
            const std::string typed = gtk_editable_get_text(GTK_EDITABLE(request->name));
            const std::string about = gtk_editable_get_text(GTK_EDITABLE(request->description));
            const fs::path made = skills::create(Workspace(request->workspace), trim(typed), about);
            c.notice.emit("Made " + made.string());
            request->page->open_file(made.string(), false);
        } catch (const std::exception& error) {
            c.notice.emit(error.what());
        }
        c.changed.emit();
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Request*>(data); };
    const std::string body = "Mason makes .mason/skills/NAME/SKILL.md in this project from a short template and opens it.";
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new("New Skill", body.c_str());
    adw_alert_dialog_set_extra_child(ADW_ALERT_DIALOG(dialog), GTK_WIDGET(fields->gobj()));
    adw_alert_dialog_add_responses(ADW_ALERT_DIALOG(dialog), "cancel", "Cancel", "create", "Create", nullptr);
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "create", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "create");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(gobj()));
#else
    GtkWidget* dialog = adw_message_dialog_new(GTK_WINDOW(gtk_widget_get_root(GTK_WIDGET(gobj()))), "New Skill", body.c_str());
    adw_message_dialog_set_extra_child(ADW_MESSAGE_DIALOG(dialog), GTK_WIDGET(fields->gobj()));
    adw_message_dialog_add_responses(ADW_MESSAGE_DIALOG(dialog), "cancel", "Cancel", "create", "Create", nullptr);
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "create", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "create");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
    name->grab_focus();
}

void SettingsPage::show_section(const std::string& section) {
    // Tasks run on their own, so the page is read again before it is shown.
    shown_.clear();
    refresh();
    // Once laid out, the section's top is scrolled to. The first frames may come before the page has its size.
    // The section is looked up each frame, as a rebuild of the page replaces it.
    auto frames = std::make_shared<int>(0);
    GtkWidget* page = GTK_WIDGET(page_.gobj());
    const Glib::RefPtr<Gtk::Adjustment> adjustment = get_vadjustment();
    add_tick_callback([this, section, page, adjustment, frames](const Glib::RefPtr<Gdk::FrameClock>&) {
        GtkWidget* target = section == "background" ? task_group_ : section == "computer-use" ? computer_group_ : delivery_group_;
        graphene_rect_t bounds;
        if (target && adjustment->get_upper() > 0 && gtk_widget_compute_bounds(target, page, &bounds)) {
            adjustment->set_value(std::max(0.0, static_cast<double>(bounds.origin.y) + page_.get_margin_top() - 12));
        }
        return ++*frames < 6;
    });
}

}  // namespace mason::app
