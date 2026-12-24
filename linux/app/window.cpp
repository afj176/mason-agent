#include "harness.hpp"
#include "window.hpp"

#include "background.hpp"
#include "delivery.hpp"
#include "edits.hpp"
#include "network.hpp"
#include "shell.hpp"
#include "visuals.hpp"
#include "step_out.hpp"
#include "experiments.hpp"
#include "sanitized.hpp"
#include "visible.hpp"

#include <array>

#include <algorithm>
#include <cctype>
#include <cmath>

namespace mason::app {

std::string escape(const std::string& text) {
    // GTK reads a text up to its first zero byte: what follows one, the closing tags with it, would be lost.
    if (text.find('\0') != std::string::npos) return escape(replace_all(text, std::string(1, '\0'), ""));
    return Glib::Markup::escape_text(text);
}

AdwToast* notice_toast(const std::string& text) {
    // A toast reads its text as markup, and a question's command often holds & or <.
    AdwToast* toast = adw_toast_new(escape(text).c_str());
    adw_toast_set_timeout(toast, 6);
    if (utf8_length(text) <= 80) return toast;
    GtkWidget* words = gtk_label_new(replace_all(text, std::string(1, '\0'), "").c_str());
    gtk_widget_add_css_class(words, "heading");
    gtk_label_set_xalign(GTK_LABEL(words), 0);
    gtk_label_set_wrap(GTK_LABEL(words), true);
    gtk_label_set_wrap_mode(GTK_LABEL(words), PANGO_WRAP_WORD_CHAR);
    gtk_label_set_ellipsize(GTK_LABEL(words), PANGO_ELLIPSIZE_END);
    gtk_label_set_lines(GTK_LABEL(words), 5);
    adw_toast_set_custom_title(toast, words);
    return toast;
}

/// Binary thousands, as every context size is shown: 5,445 -> "5.3k", 32,768 -> "32k", 131,072 -> "128k".
std::string compact_tokens(int n) {
    if (n < 1024) return std::to_string(n);
    char text[24];
    if (n < 10240) std::snprintf(text, sizeof text, "%.1fk", n / 1024.0);
    else std::snprintf(text, sizeof text, "%ldk", std::lround(n / 1024.0));
    std::string out = text;
    if (out.size() > 3 && out.compare(out.size() - 3, 3, ".0k") == 0) out = out.substr(0, out.size() - 3) + "k";
    return out;
}

/// A sidebar group's name in capitals, the way the design writes project labels.
std::string caps(const std::string& text) { return Glib::ustring(text).uppercase(); }

namespace {
/// A path a reply names that is one of the project's files, as a link the thread opens in Files: "src/app.js" or
/// "src/app.js:12". Empty when it is not a file of the project in view.
std::string file_link(const std::string& given) {
    if (!rich_host().workspace) return "";
    std::string path = trim(given);
    if (path.empty() || path.size() > 260 || path.find_first_of(" \t\n<>|*?\"'`") != std::string::npos) return "";
    int line = 1;
    if (const size_t colon = path.find(':'); colon != std::string::npos) {
        const std::string rest = path.substr(colon + 1);
        size_t digits = 0;
        while (digits < rest.size() && std::isdigit(static_cast<unsigned char>(rest[digits]))) digits++;
        if (digits == 0 || digits > 7) return "";
        line = std::max(1, std::atoi(rest.substr(0, digits).c_str()));
        path = path.substr(0, colon);
    }
    if (starts_with(path, "./")) path = path.substr(2);
    // A bare word is not taken for a file; a path names a folder or has an extension.
    if (path.empty() || path[0] == '/' || path.find("..") != std::string::npos || (path.find('/') == std::string::npos && path.find('.') == std::string::npos)) return "";
    if (path.back() == '.' || path.back() == '/') return "";
    const std::string root = rich_host().workspace();
    if (root.empty()) return "";
    std::error_code failure;
    if (!fs::is_regular_file(fs::path(root) / path, failure)) return "";
    return "mason-file:" + path + "#" + std::to_string(line);
}

/// Plain words with the project's file paths in them made into links.
std::string linked_words(const std::string& text) {
    std::string out;
    size_t at = 0;
    while (at < text.size()) {
        size_t start = text.find_first_not_of(" \t\n", at);
        out += escape(text.substr(at, (start == std::string::npos ? text.size() : start) - at));
        if (start == std::string::npos) break;
        size_t end = text.find_first_of(" \t\n", start);
        if (end == std::string::npos) end = text.size();
        std::string token = text.substr(start, end - start);
        // Punctuation around a path is not part of it: "(see src/app.js)." links only src/app.js.
        size_t lead = 0;
        while (lead < token.size() && (token[lead] == '(' || token[lead] == '[')) lead++;
        size_t tail = token.size();
        while (tail > lead && std::string(".,;!?)]").find(token[tail - 1]) != std::string::npos) tail--;
        const std::string core = token.substr(lead, tail - lead);
        const std::string link = (core.find('/') != std::string::npos || core.find('.') != std::string::npos) ? file_link(core) : "";
        if (link.empty()) out += escape(token);
        else out += escape(token.substr(0, lead)) + "<a href=\"" + escape(link) + "\" title=\"Open in Files\">" + escape(core) + "</a>" + escape(token.substr(tail));
        at = end;
    }
    return out;
}
}  // namespace

std::string inline_markup(const std::string& text) {
    std::string out;
    for (const visuals::Span& span : visuals::inline_spans(text)) {
        const bool web = !span.link.empty() && (starts_with(span.link, "http://") || starts_with(span.link, "https://"));
        // A path of the project in a reply opens the file in Files: in code (`src/app.js:12`) or in the words.
        const std::string file = span.code && !web ? file_link(span.text) : "";
        std::string piece = span.code || web ? escape(span.text) : linked_words(span.text);
        if (span.code) piece = "<tt>" + piece + "</tt>";
        if (span.italic) piece = "<i>" + piece + "</i>";
        if (span.bold) piece = "<b>" + piece + "</b>";
        // Web addresses become links too; anything else keeps its words.
        if (web) piece = "<a href=\"" + escape(span.link) + "\">" + piece + "</a>";
        else if (!file.empty()) piece = "<a href=\"" + escape(file) + "\" title=\"Open in Files\">" + piece + "</a>";
        out += piece;
    }
    return out;
}

void follow_file_links(Gtk::Label& label) {
    label.signal_activate_link().connect([](const Glib::ustring& uri) {
        const std::string address = uri;
        if (!starts_with(address, "mason-file:")) return false;
        const size_t hash = address.rfind('#');
        const std::string path = address.substr(11, hash == std::string::npos ? std::string::npos : hash - 11);
        const int line = hash == std::string::npos ? 1 : std::max(1, std::atoi(address.c_str() + hash + 1));
        if (rich_host().open_file) Glib::signal_idle().connect_once([path, line] { rich_host().open_file(path, line); });
        return true;
    }, false);
}

namespace {
/// What Preview shows now, as the thread's blocks compare it; empty while Preview is closed or on another tab.
std::string showing_now() {
    if (!rich_host().showing) return "";
    const PreviewItem item = rich_host().showing();
    return item.empty() ? "" : item.kind + "|" + item.source;
}
}  // namespace

void clear(Gtk::Box& box) {
    while (Gtk::Widget* child = box.get_first_child()) box.remove(*child);
}

void show_typed(Gtk::TextView& field, const std::string& text, bool same_box) {
    const auto buffer = field.get_buffer();
    const int behind = same_box ? buffer->get_char_count() - buffer->get_iter_at_mark(buffer->get_insert()).get_offset() : 0;
    buffer->set_text(text);
    buffer->place_cursor(buffer->get_iter_at_offset(std::max(0, buffer->get_char_count() - behind)));
}

Gtk::Label* dim_label(const std::string& text) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    label->set_wrap(true);
    label->add_css_class("dim-label");
    return label;
}

void wrap_text(Gtk::Label& label) {
    const auto fit = [&label] { label.set_wrap_mode(visuals::unbroken(label.get_text()) ? Pango::WrapMode::CHAR : Pango::WrapMode::WORD_CHAR); };
    label.set_wrap(true);
    fit();
    // A reply's label gets more words while they arrive.
    label.property_label().signal_changed().connect(fit);
}

Gtk::Label* text_label(const std::string& text, bool selectable) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    wrap_text(*label);
    label->set_selectable(selectable);
    // Text can be selected with the pointer, but moving the keyboard through the window does not select whole messages.
    label->set_can_focus(false);
    follow_file_links(*label);
    return label;
}

std::string label_of(const std::string& tool) { return replace_all(tool, "_", " "); }

namespace {

/// The endings that get a card at the end of the transcript: the ones the user should understand before going on.
bool has_end_card(const std::string& code) {
    return code == "model_loop" || code == "model_stuck" || code == "step_limit" || code == "time_limit" || code == "model_dropped" || code == "empty_reply" || code == "model_unavailable" || code == "blocked";
}

/// At the end of a request that a loop, a limit, the model server or the project's checks ended: a calm card in the
/// ending's tone (warning, or danger only when the model server is gone), never a failure for what the model did.
Gtk::Widget* ending_card(const Session& session, const EndingStyle& look, const std::function<void()>& review, const std::function<void()>& resume) {
    const RunEnding& ending = *session.ending;
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
    card->add_css_class("ending-card");
    card->add_css_class(look.tone == "danger" ? "tone-danger" : "tone-warning");
    card->set_margin_start(38);
    auto* glyph = Gtk::make_managed<Gtk::Image>();
    glyph->set_from_icon_name(ending.code == "model_loop" ? "view-refresh-symbolic"
                              : ending.code == "step_limit" || ending.code == "time_limit" || ending.code == "empty_reply" ? "media-playback-pause-symbolic"
                              : ending.code == "model_unavailable" ? "network-offline-symbolic" : "action-unavailable-symbolic");
    glyph->set_pixel_size(20);
    glyph->set_valign(Gtk::Align::START);
    glyph->add_css_class("ending-glyph");
    auto* text = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
    text->set_hexpand(true);
    auto* title = Gtk::make_managed<Gtk::Label>(look.headline);
    title->set_xalign(0);
    title->add_css_class("ending-title");
    text->append(*title);
    const std::string body = ending.code == "model_loop" && session.repeat_stop ? session.repeat_stop->explanation() : session.detail;
    if (!body.empty()) text->append(*text_label(body));
    if (const std::string hint = ending_hint(ending.code, false); !hint.empty()) {
        auto* line = dim_label(hint);
        line->add_css_class("caption");
        text->append(*line);
    }
    if (ending.kept > 0) {
        auto* kept = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        auto* count = dim_label(std::to_string(ending.kept) + (ending.kept == 1 ? " file kept ·" : " files kept ·"));
        count->add_css_class("caption");
        count->set_hexpand(false);
        auto* open = Gtk::make_managed<Gtk::Button>("Review changes");
        open->add_css_class("flat");
        open->add_css_class("changed-link");
        open->add_css_class("caption");
        open->signal_clicked().connect(review);
        kept->append(*count);
        kept->append(*open);
        text->append(*kept);
    }
    card->append(*glyph);
    card->append(*text);
    if (resumable_ending(ending.code)) {
        // Continue goes on with a paused request from where it stopped (docs/design/harness-speed.md §8).
        auto* go_on = Gtk::make_managed<Gtk::Button>("Continue");
        go_on->set_tooltip_text("Continue this request from where it stopped");
        go_on->add_css_class("suggested-action");
        go_on->set_valign(Gtk::Align::CENTER);
        go_on->signal_clicked().connect(resume);
        card->append(*go_on);
    }
    return card;
}

}  // namespace

std::vector<DiffLine> visible_rows(const std::vector<DiffLine>& rows) {
    std::vector<bool> keep(rows.size(), false);
    for (size_t i = 0; i < rows.size(); i++) {
        if (rows[i].kind == ' ') continue;
        for (size_t near = i >= 2 ? i - 2 : 0; near <= std::min(rows.size() - 1, i + 2); near++) keep[near] = true;
    }
    std::vector<DiffLine> out;
    bool gap = false;
    for (size_t i = 0; i < rows.size() && out.size() < 600; i++) {
        if (!keep[i]) { gap = true; continue; }
        if (gap && !out.empty()) out.push_back({0, "", 0});
        gap = false;
        out.push_back(rows[i]);
    }
    return out;
}

MainWindow::MainWindow(Gtk::Application& application, Controller& controller) : controller_(controller), model_menu_(controller), thinking_(controller, false), models_(controller), chat_(controller), settings_(controller) {
    install_style();
    chat_.open_settings = [this] { open_settings(); };
    rich_host().open = [this](const PreviewItem& item) { show_in_preview(item); };
    rich_host().open_file = [this](const std::string& path, int line) { show_file(path, line); };
    rich_host().workspace = [this]() -> std::string {
        const Session* session = controller_.session();
        return session ? session->workspace : std::string();
    };
    rich_host().showing = [this]() -> PreviewItem { return changes_toggle_.get_active() && panel_ == "website" && center_ == "code" ? preview_item_ : PreviewItem{}; };
    // Open in Design on a reply's ```html block: a new frame from it, focused in the Design tab. The reply's number names
    // it when the page has no <title>.
    rich_host().open_in_design = [this](const std::string& html) {
        const Session* session = controller_.session();
        if (!session) return;
        int reply = static_cast<int>(session->turns.size());
        for (size_t i = 0; i < session->turns.size(); i++) {
            if (session->turns[i].answer.find(html) != std::string::npos) reply = static_cast<int>(i) + 1;
        }
        const std::string path = controller_.open_reply_page(html, reply);
        if (!path.empty()) open_design(path);
    };

    window_ = ADW_APPLICATION_WINDOW(adw_application_window_new(application.gobj()));
    gtk_window_set_title(GTK_WINDOW(window_), "Mason Agent");
    gtk_window_set_default_size(GTK_WINDOW(window_), 1180, 760);
    gtk_window_set_icon_name(GTK_WINDOW(window_), "site.masonagent.MasonAgent");

    // ---- sidebar (docs/design/thread-first.md §1): New session, Search, Models; the projects and their sessions, then
    // Chats; the update card, Add project and Settings at the foot. 252 px, or a 52 px rail. ----
    const auto nav_row = [this](const char* icon, const std::string& text, const std::string& accel, const std::string& name) {
        auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        auto* image = Gtk::make_managed<Gtk::Image>();
        image->set_from_icon_name(icon);
        image->set_pixel_size(14);
        box->append(*image);
        auto* words = Gtk::make_managed<Gtk::Label>(text);
        words->set_xalign(0);
        words->set_hexpand(true);
        words->add_css_class("rail-hide");
        box->append(*words);
        if (name == "models") {
            // A newer llama.cpp puts a dot on Models (docs/design/updates-models.md "Shared contracts").
            auto* dot = Gtk::make_managed<Gtk::Box>();
            dot->add_css_class("nav-dot");
            dot->set_valign(Gtk::Align::CENTER);
            dot->set_visible(false);
            models_dot_ = dot;
            box->append(*dot);
        }
        if (!accel.empty()) {
            auto* key = Gtk::make_managed<Gtk::Label>(accel);
            key->add_css_class("nav-accel");
            key->add_css_class("rail-hide");
            box->append(*key);
        }
        auto* row = Gtk::make_managed<Gtk::ListBoxRow>();
        row->set_child(*box);
        row->set_name(name);
        row->set_tooltip_text(text + (accel.empty() ? "" : " (" + accel + ")"));
        gtk_accessible_update_property(GTK_ACCESSIBLE(row->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, text.c_str(), -1);
        return row;
    };
    nav_.add_css_class("navigation-sidebar");
    nav_.add_css_class("sidebar-nav");
    nav_.set_selection_mode(Gtk::SelectionMode::NONE);
    auto* new_row = nav_row("list-add-symbolic", "New session", "Ctrl N", "new");
    new_row->add_css_class("new-session-row");
    nav_.append(*new_row);
    nav_.append(*nav_row("system-search-symbolic", "Search", "Ctrl K", "search"));
    nav_.append(*nav_row("applications-science-symbolic", "Models", "", "models"));
    nav_.signal_row_activated().connect([this](Gtk::ListBoxRow* row) {
        const std::string name = row ? row->get_name() : "";
        if (name == "new") new_session_here();
        else if (name == "search") show_palette();
        else if (name == "models") show_center("models");
    });
    foot_.add_css_class("navigation-sidebar");
    foot_.add_css_class("sidebar-nav");
    foot_.set_selection_mode(Gtk::SelectionMode::NONE);
    foot_.append(*nav_row("folder-new-symbolic", "Add project", "", "add"));
    foot_.append(*nav_row("emblem-system-symbolic", "Settings", "", "settings"));
    foot_.signal_row_activated().connect([this](Gtk::ListBoxRow* row) {
        const std::string name = row ? row->get_name() : "";
        if (name == "add") open_project();
        else if (name == "settings") show_center("settings");
    });
    sidebar_.set_selection_mode(Gtk::SelectionMode::SINGLE);
    sidebar_.add_css_class("navigation-sidebar");
    sidebar_.add_css_class("session-list");
    sidebar_.signal_row_activated().connect([this](Gtk::ListBoxRow* row) {
        if (updating_ || !row) return;
        const std::string id = row->get_name();
        if (starts_with(id, "chat:")) {
            controller_.select_chat(id.substr(5));
            show_center("chat");
        } else if (!id.empty() && id[0] != '/') {
            show_center("code");
            controller_.select(id);
        }
    });
    auto* sidebar_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    sidebar_scroll->set_child(sidebar_);
    sidebar_scroll->set_vexpand(true);
    sidebar_scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    sidebar_scroll->add_css_class("rail-hide");
    sidebar_box_.add_css_class("sidebar-pane");
    sidebar_box_.append(nav_);
    sidebar_box_.append(*sidebar_scroll);
    sidebar_box_.append(update_card());
    sidebar_box_.append(foot_);
    {
        const Preferences saved = Preferences::load();
        sidebar_width_ = saved.sidebar_width;
        thread_beside_ = saved.thread_beside_panel;
        changes_list_width_ = saved.changes_list_width;
    }
    // The sidebar's right edge drags (200–400 px) while it is open; the rail keeps its 52 px.
    auto* sidebar_overlay = Gtk::make_managed<Gtk::Overlay>();
    sidebar_overlay->set_child(sidebar_box_);
    sidebar_seam_ = panel_seam(
        "Resize sidebar", [this](double change) { set_sidebar_width(sidebar_width() + static_cast<int>(std::lround(change))); },
        [this] { save_seams(); }, [this] { set_sidebar_width(0); save_seams(); });
    sidebar_seam_->add_css_class("panel-seam-bare");
    sidebar_seam_->set_halign(Gtk::Align::END);
    sidebar_overlay->add_overlay(*sidebar_seam_);
    GtkWidget* sidebar_view = GTK_WIDGET(sidebar_overlay->gobj());

    // ---- session page ----
    transcript_.set_margin(24);
    transcript_.set_margin_top(28);
    transcript_.set_spacing(18);
    transcript_.set_valign(Gtk::Align::START);
    GtkWidget* clamp = adw_clamp_new();
    // 720 px of thread inside 24 px margins; 520 px while the side panel is open.
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 720 + 48);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 720 + 48);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(transcript_.gobj()));
    thread_clamp_ = clamp;
    gtk_scrolled_window_set_child(transcript_scroll_.gobj(), clamp);
    transcript_scroll_.set_vexpand(true);
    transcript_scroll_.set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    transcript_.append(turns_);
    transcript_.append(thread_tail_);
    // New content is followed only while the thread is within 40 px of the bottom; scrolled up, a pill offers the way back.
    thread_overlay_.set_child(transcript_scroll_);
    thread_overlay_.set_vexpand(true);
    jump_.set_label("Jump to latest");
    jump_.add_css_class("jump-pill");
    jump_.add_css_class("pill");
    jump_.set_halign(Gtk::Align::CENTER);
    jump_.set_valign(Gtk::Align::END);
    jump_.set_margin_bottom(12);
    jump_.set_visible(false);
    jump_.signal_clicked().connect([this] { scroll_to_latest(); });
    thread_overlay_.add_overlay(jump_);
    {
        const auto adjustment = transcript_scroll_.get_vadjustment();
        adjustment->signal_value_changed().connect([this] {
            if (scrolling_) return;
            pinned_ = near_bottom();
            if (pinned_) jump_.set_visible(false);
        });
        adjustment->signal_changed().connect([this] {
            if (pinned_) scroll_to_latest();
            else if (!near_bottom()) jump_.set_visible(true);
        });
    }

    draft_.set_wrap_mode(Gtk::WrapMode::WORD_CHAR);
    draft_.set_accepts_tab(false);
    draft_.set_top_margin(6);
    draft_.set_bottom_margin(6);
    draft_.set_left_margin(8);
    draft_.set_right_margin(8);
    draft_.set_tooltip_text("Ask about this project or describe a change. Enter sends; Shift+Enter starts a new line.");
    gtk_accessible_update_property(GTK_ACCESSIBLE(draft_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Request", -1);
    auto keys = Gtk::EventControllerKey::create();
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType state) {
        const bool control = (state & Gdk::ModifierType::CONTROL_MASK) == Gdk::ModifierType::CONTROL_MASK;
        const bool shift = (state & Gdk::ModifierType::SHIFT_MASK) == Gdk::ModifierType::SHIFT_MASK;
        // The @ picker takes Up, Down, Enter, Tab and Esc while it shows.
        if (!control && mention_key(key)) return true;
        if ((key == GDK_KEY_Return || key == GDK_KEY_KP_Enter) && control && shift) {
            // Ctrl+Shift+Enter runs the request in the background, even while another runs here.
            g_signal_emit_by_name(background_.gobj(), "clicked");
            return true;
        }
        // Esc Esc in an empty request box opens the picker of your messages to rewind to.
        if (key == GDK_KEY_Escape && !control && !shift && draft_.get_buffer()->get_char_count() == 0) {
            const gint64 now = g_get_monotonic_time();
            if (last_escape_ > 0 && now - last_escape_ < 700000) {
                last_escape_ = 0;
                Glib::signal_idle().connect_once([this] { show_rewind_picker(); });
                return true;
            }
            last_escape_ = now;
            return false;
        }
        // Shift+Tab moves the access chip to the next level (docs/design/access.md).
        if (key == GDK_KEY_ISO_Left_Tab || (key == GDK_KEY_Tab && shift && !control)) {
            next_level();
            return true;
        }
        // Enter sends (or queues while a request runs), as Ctrl+Enter does; Shift+Enter starts a new line. It sends now, not
        // after the button's animation, by when another session could be in view.
        if ((key == GDK_KEY_Return || key == GDK_KEY_KP_Enter) && !shift) {
            g_signal_emit_by_name(controller_.running_here() ? queue_.gobj() : send_.gobj(), "clicked");
            return true;
        }
        return false;
    }, false);
    draft_.add_controller(keys);
    draft_.get_buffer()->signal_changed().connect([this] {
        if (showing_draft_) return;
        // What is typed belongs to its session, and is there again when that one is opened (docs/design/review-fixes.md §18).
        controller_.drafts[box_shown_].text = draft_.get_buffer()->get_text();
        refresh_composer();
    });
    build_mention_picker();
    auto* draft_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    draft_scroll->set_child(draft_);
    draft_scroll->set_min_content_height(40);
    draft_scroll->set_max_content_height(150);
    draft_scroll->set_propagate_natural_height(true);
    draft_.set_tooltip_text("");

    // Send: a 28 px accent square with an arrow.
    {
        auto* arrow = Gtk::make_managed<Gtk::Image>();
        arrow->set_from_icon_name("go-up-symbolic");
        arrow->set_pixel_size(14);
        send_.set_child(*arrow);
        send_.add_css_class("send-square");
    }
    send_.set_tooltip_text("Send (Enter)");
    gtk_accessible_update_property(GTK_ACCESSIBLE(send_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Send", -1);
    {
        auto* square = Gtk::make_managed<Gtk::Image>();
        square->set_from_icon_name("media-playback-stop-symbolic");
        square->set_pixel_size(14);
        stop_.set_child(*square);
        stop_.add_css_class("send-square");
    }
    stop_.set_tooltip_text("Stop the running request");
    gtk_accessible_update_property(GTK_ACCESSIBLE(stop_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Stop", -1);
    // The same request as a background run in its own worktree, from the "+" menu or Ctrl+Shift+Enter.
    {
        auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        auto* branch = branch_icon(14);
        branch->set_valign(Gtk::Align::CENTER);
        content->append(*branch);
        auto* words = Gtk::make_managed<Gtk::Label>("Run in the background");
        words->set_xalign(0);
        words->set_hexpand(true);
        content->append(*words);
        auto* key = Gtk::make_managed<Gtk::Label>("Ctrl Shift Enter");
        key->add_css_class("nav-accel");
        content->append(*key);
        background_.set_child(*content);
        background_.add_css_class("flat");
        background_.add_css_class("plus-row");
    }
    background_.set_tooltip_text(std::string("Run in the background · Ctrl+Shift+Enter\n") + background::kExplainer);
    gtk_accessible_update_property(GTK_ACCESSIBLE(background_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Run in the background", -1);
    background_.signal_clicked().connect([this] {
        const std::string text = draft_.get_buffer()->get_text();
        if (trim(text).empty() || !trusted_to_send(background_) || !controller_.run_in_background(text)) return;
        clear_draft(box_shown_);
        if (notes_open()) open_notes(false);
    });
    controller_.git_question.connect([this](const std::string& text) { ask_git(text); });
    controller_.trust_question.connect([this](const std::string& folder) { ask_trust(folder); });
    send_.add_css_class("suggested-action");
    send_.signal_clicked().connect([this] {
        const std::string text = draft_.get_buffer()->get_text();
        const Session* current = controller_.session();
        if ((trim(text).empty() && (!current || current->comments.empty())) || controller_.running_here()) return;
        // /note or /notes alone opens the Notes tray, and /notes clear asks there first.
        const std::string typed = to_lower(trim(text));
        if (typed == "/note" || typed == "/notes" || typed == "/notes clear") {
            draft_.get_buffer()->set_text("");
            open_notes(true);
            if (typed == "/notes clear" && !notes_.empty()) {
                notes_confirming_ = true;
                refresh_notes();
            }
            return;
        }
        if (!controller_.elsewhere.empty() || controller_.busy_elsewhere() || !trusted_to_send(send_)) return;
        // design-live.md §6 and §7: the start panel's choices and the drawing on a frame go with the message. One that
        // can't be sent stays in the box, with them.
        const std::string box = box_shown_, whole = design_compose(text);
        controller_.drafts[box].text = whole;
        if (controller_.send(whole)) {
            clear_draft(box);
            if (notes_open()) open_notes(false);
        } else {
            design_marks_sent_.clear();
            refresh_composer();
        }
    });
    stop_.signal_clicked().connect([this] { controller_.stop(); });
    // While a request runs, the request box sends follow-ups: queued for afterwards, or steering it now.
    auto follow_up = [this](bool steer) {
        const std::string text = draft_.get_buffer()->get_text();
        if (trim(text).empty() || !controller_.follow_up(text, steer)) return;
        clear_draft(box_shown_);
        if (notes_open()) open_notes(false);
    };
    queue_.set_tooltip_text("Handle this message after the current request completes (Enter)");
    queue_.signal_clicked().connect([follow_up] { follow_up(false); });
    steer_.set_tooltip_text("Add this message before Mason's next step, without stopping what it is doing");
    steer_.signal_clicked().connect([follow_up] { follow_up(true); });
    run_queued_.set_tooltip_text("Run the messages that were waiting when the last request stopped");
    run_queued_.signal_clicked().connect([this] { controller_.run_queued(); });
    waiting_.add_css_class("dim-label");
    waiting_.add_css_class("caption");
    // The access chip sits in the row; Tools lives in the "+" menu (access_tools.cpp builds the chip and Tools;
    // docs/design/access.md). Computer use has no per-session window to attach: apps are allowed as they are needed.
    build_access();
    build_tools_chip();
    // ---- the request box (docs/design/thread-first.md §2): the message, then one row of 28 px controls ----
    {
        auto* menu = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        menu->set_margin(6);
        menu->add_css_class("plus-menu");
        auto* notes = Gtk::make_managed<Gtk::Button>();
        {
            auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            auto* icon = Gtk::make_managed<Gtk::Image>();
            icon->set_from_icon_name("accessories-text-editor-symbolic");
            icon->set_pixel_size(14);
            auto* words = Gtk::make_managed<Gtk::Label>("Notes");
            words->set_xalign(0);
            words->set_hexpand(true);
            auto* key = Gtk::make_managed<Gtk::Label>("Ctrl Shift N");
            key->add_css_class("nav-accel");
            content->append(*icon);
            content->append(*words);
            content->append(*key);
            notes->set_child(*content);
        }
        notes->add_css_class("flat");
        notes->add_css_class("plus-row");
        notes->set_tooltip_text("Notes Mason reads with every request");
        notes->signal_clicked().connect([this] {
            plus_popover_.popdown();
            Glib::signal_idle().connect_once([this] { open_notes(true); });
        });
        menu->append(*notes);
        // Attach image: a picture for the next request, the same as @image.png (docs/design/harness-parity.md §13).
        auto* image = Gtk::make_managed<Gtk::Button>();
        {
            auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            auto* icon = Gtk::make_managed<Gtk::Image>();
            icon->set_from_icon_name("image-x-generic-symbolic");
            icon->set_pixel_size(14);
            auto* words = Gtk::make_managed<Gtk::Label>("Attach image…");
            words->set_xalign(0);
            words->set_hexpand(true);
            content->append(*icon);
            content->append(*words);
            image->set_child(*content);
        }
        image->add_css_class("flat");
        image->add_css_class("plus-row");
        image->set_tooltip_text("Send pictures with the next request (png, jpg, gif or webp, up to 5)");
        image->signal_clicked().connect([this] {
            plus_popover_.popdown();
            Glib::signal_idle().connect_once([this] { choose_images(); });
        });
        menu->append(*image);
        for (Gtk::MenuButton* chip : {&tools_button_}) {
            chip->add_css_class("plus-row");
            chip->set_direction(Gtk::ArrowType::RIGHT);
            menu->append(*chip);
        }
        menu->append(background_);
        plus_popover_.set_child(*menu);
        plus_popover_.set_has_arrow(false);
        plus_.set_popover(plus_popover_);
        plus_.set_icon_name("list-add-symbolic");
        plus_.add_css_class("composer-icon");
        plus_.set_tooltip_text("Notes, tools, a window, or run in the background");
        gtk_accessible_update_property(GTK_ACCESSIBLE(plus_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "More for this request", -1);
    }
    // The new-session screen's project chip, at the left of the row.
    project_chip_.add_css_class("composer-chip");
    project_chip_.set_tooltip_text("The project for this session");
    project_list_.set_margin(6);
    project_popover_.set_child(project_list_);
    project_popover_.set_has_arrow(false);
    project_chip_.set_popover(project_popover_);
    project_popover_.signal_show().connect([this] { fill_project_list(); });
    project_chip_.set_visible(false);
    // Comments on lines, waiting to go with the next message.
    comments_pill_.add_css_class("comments-pill");
    comments_pill_.set_halign(Gtk::Align::START);
    comments_list_.set_margin(8);
    comments_popover_.set_child(comments_list_);
    comments_pill_.set_popover(comments_popover_);
    comments_pill_.set_visible(false);
    for (Gtk::Widget* control : std::initializer_list<Gtk::Widget*>{&steer_, &queue_, &run_queued_}) {
        control->add_css_class("composer-chip");
        control->set_valign(Gtk::Align::CENTER);
    }
    send_.set_valign(Gtk::Align::CENTER);
    stop_.set_valign(Gtk::Align::CENTER);
    // + · project · access chip · gap · follow-ups · Shift+Tab to switch · context · Send (docs/design/access.md).
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    row->add_css_class("composer-row");
    row->append(plus_);
    row->append(project_chip_);
    row->append(access_button_);
    row->append(thinking_);
    row->append(commands_pill_);
    auto* spacer = Gtk::make_managed<Gtk::Box>();
    spacer->set_hexpand(true);
    row->append(*spacer);
    row->append(waiting_);
    row->append(steer_);
    row->append(queue_);
    row->append(run_queued_);
    access_hint_.set_text("Shift+Tab to switch");
    access_hint_.add_css_class("access-hint");
    access_hint_.set_valign(Gtk::Align::CENTER);
    row->append(access_hint_);
    // The hint needs room: it is checked again when the window's size changes.
    for (const char* property : {"notify::default-width", "notify::maximized", "notify::fullscreened"}) {
        g_signal_connect(window_, property, G_CALLBACK(+[](GObject*, GParamSpec*, gpointer self) {
            Glib::signal_idle().connect_once([window = static_cast<MainWindow*>(self)] { window->update_access_hint(); });
        }), this);
    }
    context_count_.add_css_class("context-count");
    context_count_.set_valign(Gtk::Align::CENTER);
    row->append(context_count_);
    rewind_hint_.set_text("Esc Esc to rewind");
    rewind_hint_.add_css_class("rewind-hint");
    rewind_hint_.set_valign(Gtk::Align::CENTER);
    rewind_hint_.set_visible(false);
    row->append(rewind_hint_);
    row->append(stop_);
    row->append(send_);
    auto* composer_card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    composer_card->add_css_class("composer-card");
    // A hint in the empty request box, in front of the text and out of the way of the pointer.
    auto* placeholder = Gtk::make_managed<Gtk::Label>("Ask for a change, or ask about the project");
    placeholder->add_css_class("composer-hint");
    placeholder->set_halign(Gtk::Align::START);
    placeholder->set_valign(Gtk::Align::START);
    placeholder->set_margin_start(14);
    placeholder->set_margin_top(12);
    placeholder->set_can_target(false);
    // After Start a design's "Design ": "a page, a screen, an app or a logo" in the hint's colour, after the typed word
    // (docs/design/run-fixes.md §6). The word itself is drawn see-through so the hint lines up after the cursor.
    auto* start_hint = Gtk::make_managed<Gtk::Label>();
    start_hint->set_markup("<span alpha=\"1\">" + Glib::Markup::escape_text(design::kStartDraft) + "</span>" + Glib::Markup::escape_text(design::kStartPlaceholder));
    start_hint->add_css_class("composer-hint");
    start_hint->add_css_class("composer-start-hint");
    start_hint->set_halign(Gtk::Align::START);
    start_hint->set_valign(Gtk::Align::START);
    start_hint->set_margin_start(14);
    start_hint->set_margin_top(12);
    start_hint->set_can_target(false);
    start_hint->set_visible(false);
    draft_.get_buffer()->signal_changed().connect([this, placeholder, start_hint] {
        placeholder->set_visible(draft_.get_buffer()->get_char_count() == 0);
        start_hint->set_visible(design::start_placeholder_shows(draft_.get_buffer()->get_text()));
    });
    draft_.set_top_margin(12);
    draft_.set_left_margin(14);
    draft_.set_right_margin(14);
    draft_.set_bottom_margin(4);
    auto* draft_overlay = Gtk::make_managed<Gtk::Overlay>();
    draft_overlay->set_child(*draft_scroll);
    draft_overlay->add_overlay(*placeholder);
    draft_overlay->add_overlay(*start_hint);
    comments_.set_visible(false);
    auto* pill_row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
    pill_row->set_margin_start(10);
    pill_row->set_margin_top(8);
    pill_row->append(comments_pill_);
    pill_row->append(design_chip_clear_);
    images_pill_.add_css_class("comments-pill");
    images_pill_.set_halign(Gtk::Align::START);
    images_pill_.set_visible(false);
    images_pill_.set_tooltip_text("Remove the attached images");
    images_pill_.signal_clicked().connect([this] {
        controller_.draft().pictures.clear();
        refresh_composer();
    });
    pill_row->append(images_pill_);
    // design-live.md §7: "Drawing · home.html ×": the marks go with the next message; × drops them.
    design_draw_chip_.add_css_class("comments-pill");
    design_draw_chip_.set_halign(Gtk::Align::START);
    design_draw_chip_.set_visible(false);
    design_draw_chip_.set_tooltip_text("Remove the drawing");
    design_draw_chip_.signal_clicked().connect([this] {
        if (design::DesignState* state = controller_.design_state()) state->clear_marks();
    });
    pill_row->append(design_draw_chip_);
    references_.set_visible(false);
    pill_row->append(references_);
    // While a model loads, or a message waits for its turn: the held-message line and Cancel, in a box of their own above
    // the request box (docs/design/updates-models.md §D, board 5).
    held_text_.add_css_class("held-note");
    held_text_.set_xalign(0);
    held_text_.set_hexpand(true);
    held_text_.set_wrap(true);
    held_cancel_.add_css_class("header-button");
    held_cancel_.set_valign(Gtk::Align::CENTER);
    held_cancel_.signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.cancel_held(false); }); });
    held_row_.add_css_class("held-row");
    held_row_.append(held_text_);
    held_row_.append(held_cancel_);
    held_row_.set_visible(false);
    // No model to answer: the same box, with Load <model> and Open Models; Send stays off until one loads.
    gate_text_.add_css_class("held-note");
    gate_text_.set_xalign(0);
    gate_text_.set_hexpand(true);
    gate_text_.set_wrap(true);
    gate_load_.add_css_class("suggested-action");
    gate_load_.set_valign(Gtk::Align::CENTER);
    gate_load_.signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.load_chosen(); }); });
    gate_models_.add_css_class("header-button");
    gate_models_.set_valign(Gtk::Align::CENTER);
    gate_models_.signal_clicked().connect([this] { show_center("models"); });
    gate_row_.add_css_class("held-row");
    gate_row_.append(gate_text_);
    gate_row_.append(gate_load_);
    gate_row_.append(gate_models_);
    gate_row_.set_visible(false);
    // The session is open in another mason: it can be read here, and Send stays off until it is free.
    away_text_.add_css_class("held-note");
    away_text_.set_xalign(0);
    away_text_.set_hexpand(true);
    away_text_.set_wrap(true);
    away_new_.add_css_class("header-button");
    away_new_.set_valign(Gtk::Align::CENTER);
    away_new_.signal_clicked().connect([this] {
        const Session* current = controller_.session();
        if (current) Glib::signal_idle().connect_once([this, project = current->listed_under()] { controller_.new_session(project); });
    });
    away_row_.add_css_class("held-row");
    away_row_.append(away_text_);
    away_row_.append(away_new_);
    away_row_.set_visible(false);
    composer_card->append(*pill_row);
    composer_card->append(*draft_overlay);
    composer_card->append(*row);
    composer_pills_ = pill_row;
    composer_draft_ = draft_overlay;
    composer_row_ = row;
    composer_placeholder_ = placeholder;
    auto* composer_stack = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    composer_stack->append(held_row_);
    composer_stack->append(away_row_);
    composer_stack->append(gate_row_);
    build_asks();
    composer_stack->append(design_ask_);
    // design-live.md §6 and §3: Start a design's panel and the adjustments bar sit on top of the message box.
    design_start_.set_visible(false);
    composer_stack->append(design_start_);
    design_adjust_bar_.set_visible(false);
    composer_stack->append(design_adjust_bar_);
    // §4: a design system read from the project waits for review in a card at the foot of the thread.
    design_proposal_card_.set_visible(false);
    composer_stack->append(design_proposal_card_);
    composer_stack->append(asks_panel_);
    composer_stack->append(*composer_card);
    GtkWidget* composer_clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(composer_clamp), 720);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(composer_clamp), 720);
    adw_clamp_set_child(ADW_CLAMP(composer_clamp), GTK_WIDGET(composer_stack->gobj()));
    composer_clamp_ = composer_clamp;
    auto* composer = Glib::wrap(composer_clamp);
    composer->set_margin_start(24);
    composer->set_margin_end(24);
    composer->set_margin_top(12);
    composer->set_margin_bottom(18);
    composer_card_ = composer_card;

    // The new-session screen: centred, an 88 px pose, the question, the request box and three suggestions.
    new_hero_.set_halign(Gtk::Align::CENTER);
    new_hero_.append(*pose_picture(pose::listening, 88, "listening"));
    new_title_.add_css_class("new-title");
    new_title_.set_wrap(true);
    new_title_.set_justify(Gtk::Justification::CENTER);
    new_hero_.append(new_title_);
    new_top_.set_vexpand(true);
    new_bottom_.set_vexpand(true);
    new_suggestions_.set_halign(Gtk::Align::CENTER);
    auto* conversation = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    conversation->append(new_top_);
    conversation->append(new_hero_);
    conversation->append(thread_overlay_);
    conversation->append(approval_slot_);
    conversation->append(*composer);
    conversation->append(new_suggestions_);
    conversation->append(new_bottom_);
    conversation->set_size_request(420, -1);

    // ---- the side panel (docs/design/thread-first.md §3): Changes, Preview and Files; closed until asked for ----
    changes_.set_margin(12);
    changes_.set_margin_top(4);
    changes_scroll_.set_child(changes_);
    changes_scroll_.set_vexpand(true);
    surface_.add_css_class("surface-header");
    side_.add_css_class("side-panel");
    side_.append(surface_);
    review_.set_vexpand(true);
    side_stack_.add(changes_scroll_, "panel");
    side_stack_.add(review_, "review");
    build_design();
    side_stack_.add(design_, "design");
    side_stack_.set_vexpand(true);
    side_.append(side_stack_);
    side_.set_size_request(360, -1);
    side_.set_visible(false);
    conversation_overlay_.set_child(*conversation);
    build_notes();
    notes_tab_.set_visible(false);
    auto* paned = Gtk::make_managed<Gtk::Paned>(Gtk::Orientation::HORIZONTAL);
    // The session header sits over the thread only; the side panel beside it runs the full height with its own header.
    auto* thread_column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    thread_column->append(session_header_);
    thread_column->append(conversation_overlay_);
    conversation_overlay_.set_vexpand(true);
    paned->set_start_child(*thread_column);
    paned->set_end_child(side_);
    paned->set_resize_start_child(false);
    paned->set_resize_end_child(true);
    paned->set_shrink_start_child(false);
    paned->set_shrink_end_child(false);
    // The seam's position is the thread column's width (the thread and its 48 px of margins) while the panel is open.
    // Only the user's moves are kept: a drag (a button is down) or F8 then Left/Right (the paned has focus). Mason
    // placing it, and a narrowing window pushing it, are not.
    session_paned_ = paned;
    paned->property_position().signal_changed().connect([this] {
        if (!changes_toggle_.get_active()) return;
        fit_thread(true);
        relayout_design();
        if (placing_seam_ || !(seam_pressed_ || session_paned_->has_focus())) return;
        thread_beside_ = std::max(420, session_paned_->get_position() - 48);
        if (seam_pressed_) seam_moved_ = true;
        else save_seams();
    });
    // A wider window gives the thread back the width that was chosen.
    paned->property_max_position().signal_changed().connect([this] {
        if (changes_toggle_.get_active() && !seam_pressed_) Glib::signal_idle().connect_once([this] { place_seam(); });
    });
    {
        // A double-click on the seam puts the thread back to 520 px. It is read from the presses themselves: the paned
        // claims a press on its handle for dragging, which stops a click gesture from counting to two.
        GtkEventController* presses = gtk_event_controller_legacy_new();
        gtk_event_controller_set_propagation_phase(presses, GTK_PHASE_CAPTURE);
        g_signal_connect(presses, "event", G_CALLBACK((+[](GtkEventControllerLegacy*, GdkEvent* event, gpointer self) -> gboolean {
            auto* window = static_cast<MainWindow*>(self);
            if (gdk_event_get_event_type(event) == GDK_BUTTON_PRESS) {
                window->seam_pressed_ = true;
                GtkWidget* paned = GTK_WIDGET(window->session_paned_->gobj());
                GtkNative* native = gtk_widget_get_native(paned);
                double x = 0, y = 0, shift_x = 0, shift_y = 0;
                gdk_event_get_position(event, &x, &y);
                gtk_native_get_surface_transform(native, &shift_x, &shift_y);
                graphene_point_t at = GRAPHENE_POINT_INIT(static_cast<float>(x - shift_x), static_cast<float>(y - shift_y)), in;
                const bool on_seam = gtk_widget_compute_point(GTK_WIDGET(native), paned, &at, &in) &&
                                     std::abs(in.x - window->session_paned_->get_position()) <= 10;
                int twice_within = 400;
                g_object_get(gtk_widget_get_settings(paned), "gtk-double-click-time", &twice_within, nullptr);
                const guint32 time = gdk_event_get_time(event);
                const bool twice = on_seam && window->seam_last_press_ && time - window->seam_last_press_ <= static_cast<guint32>(twice_within);
                window->seam_last_press_ = on_seam && !twice ? std::max<guint32>(time, 1) : 0;
                if (twice && window->changes_toggle_.get_active()) {
                    window->thread_beside_ = 0;
                    // What the rest of this press does to the seam (the panel's own minimum pushing it) is not a choice.
                    window->seam_pressed_ = false;
                    window->seam_moved_ = false;
                    window->place_seam();
                    window->save_seams();
                }
            }
            if (gdk_event_get_event_type(event) == GDK_BUTTON_RELEASE) {
                if (window->seam_pressed_ && window->seam_moved_) window->save_seams();
                window->seam_pressed_ = false;
                window->seam_moved_ = false;
            }
            return FALSE;
        })), this);
        gtk_widget_add_controller(GTK_WIDGET(paned->gobj()), presses);
        // The handle is the paned's child that is neither side; it gets the seam's name.
        for (Gtk::Widget* child = paned->get_first_child(); child; child = child->get_next_sibling()) {
            if (child != thread_column && child != &side_) {
                gtk_accessible_update_property(GTK_ACCESSIBLE(child->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Resize side panel", -1);
                child->set_tooltip_text("Resize side panel");
            }
        }
    }

    // The session header (48 px): title, "<project> · <branch>", then Changes +N, Preview and ⋯.
    session_header_.add_css_class("session-header");
    header_title_.add_css_class("session-title");
    header_title_.set_ellipsize(Pango::EllipsizeMode::END);
    header_title_.set_xalign(0);
    header_where_.add_css_class("session-where");
    header_where_.set_ellipsize(Pango::EllipsizeMode::END);
    header_where_.set_xalign(0);
    header_where_.set_hexpand(true);
    {
        auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        content->append(*Gtk::make_managed<Gtk::Label>("Changes"));
        header_added_.add_css_class("figure-added");
        header_added_.add_css_class("monospace-figure");
        content->append(header_added_);
        header_changes_.set_child(*content);
    }
    header_changes_.add_css_class("header-button");
    header_changes_.set_valign(Gtk::Align::CENTER);
    header_preview_.set_valign(Gtk::Align::CENTER);
    header_more_.set_valign(Gtk::Align::CENTER);
    header_changes_.set_tooltip_text("Review what this session changed");
    header_changes_.signal_clicked().connect([this] { open_panel("changes"); });
    {
        auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        auto* folder = Gtk::make_managed<Gtk::Image>();
        folder->set_from_icon_name("folder-symbolic");
        folder->set_pixel_size(14);
        content->append(*folder);
        content->append(*Gtk::make_managed<Gtk::Label>("Files"));
        header_files_.set_child(*content);
    }
    header_files_.add_css_class("header-button");
    header_files_.set_valign(Gtk::Align::CENTER);
    header_files_.set_tooltip_text(file_mentions::kButtonTip);
    gtk_accessible_update_property(GTK_ACCESSIBLE(header_files_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Files", -1);
    header_files_.signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { toggle_files(); }); });
    header_preview_.set_label("Preview");
    header_preview_.add_css_class("header-button");
    header_preview_.set_tooltip_text("Look at the project's pages");
    header_preview_.signal_clicked().connect([this] { open_panel("website"); });
    header_more_.set_icon_name("view-more-horizontal-symbolic");
    header_more_.add_css_class("flat");
    header_more_.add_css_class("header-icon");
    header_more_.set_tooltip_text("More for this session");
    gtk_accessible_update_property(GTK_ACCESSIBLE(header_more_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "More", -1);
    {
        auto menu = Gio::Menu::create();
        // Rename · Notes · — · Show full step details · — · Session settings · Delete session (board S1). Under More, only
        // what Codex and Claude Code also offer for a session (follow-codex-claude), as on Windows: background tasks,
        // commit and pull request, the model and its reasoning, undo, fork and export. Mason's other pages and actions
        // stay reachable from the command palette and the slash commands.
        auto first = Gio::Menu::create();
        first->append("Rename", "session.rename");
        first->append("Notes", "session.notes");
        menu->append_section(first);
        auto steps = Gio::Menu::create();
        steps->append("Show full step details", "session.full-steps");
        menu->append_section(steps);
        auto more = Gio::Menu::create();
        auto pages = Gio::Menu::create();
        pages->append("Background tasks", "session.tasks");
        pages->append("Commit & pull request", "session.delivery");
        more->append_section(pages);
        auto model = Gio::Menu::create();
        model->append("Model", "session.model");
        more->append_section(model);
        auto work = Gio::Menu::create();
        work->append("Undo last request", "session.undo");
        work->append("Fork from a request…", "session.fork");
        work->append("Fork into a worktree…", "session.worktree");
        work->append("Export session…", "session.export");
        more->append_section(work);
        auto last = Gio::Menu::create();
        last->append_submenu("More", more);
        last->append("Session settings", "session.settings");
        last->append("Delete session", "session.delete");
        menu->append_section(last);
        auto actions = Gio::SimpleActionGroup::create();
        const auto later = [this](std::function<void()> work) { return [this, work] { Glib::signal_idle().connect_once(work); }; };
        actions->add_action("rename", later([this] { rename_session(); }));
        // A checkbox: its state is the preference, kept with the app's other preferences.
        full_steps_ = Preferences::load().full_step_details;
        auto full = Gio::SimpleAction::create_bool("full-steps", full_steps_);
        full->signal_activate().connect([this, full](const Glib::VariantBase&) {
            bool on = false;
            full->get_state(on);
            full->change_state(!on);
            Glib::signal_idle().connect_once([this, on] { set_full_steps(!on); });
        });
        actions->add_action(full);
        actions->add_action("notes", later([this] { open_notes(true); }));
        actions->add_action("tasks", later([this] {
            adw_view_stack_set_visible_child_name(stack_, "settings");
            settings_.show_section("background");
        }));
        actions->add_action("delivery", later([this] {
            adw_view_stack_set_visible_child_name(stack_, "settings");
            settings_.show_section("pull-request");
        }));
        actions->add_action("model", later([this] { show_center("models"); }));
        actions->add_action("undo", later([this] { controller_.undo(); }));
        actions->add_action("fork", later([this] { choose_fork(); }));
        actions->add_action("worktree", later([this] { choose_worktree_fork(); }));
        actions->add_action("export", later([this] { if (const Session* s = controller_.session()) choose_export(s->id, s->title, false); }));
        actions->add_action("settings", later([this] { show_center("settings"); }));
        actions->add_action("delete", later([this] { if (const Session* s = controller_.session()) controller_.delete_session(s->id); }));
        header_more_.set_menu_model(menu);
        header_more_.insert_action_group("session", actions);
    }
    session_header_.append(header_title_);
    session_header_.append(header_where_);
    session_header_.append(pr_chip_);
    session_header_.append(tasks_chip_);
    session_header_.append(header_changes_);
    session_header_.append(header_files_);
    session_header_.append(header_preview_);
    session_header_.append(header_more_);
    auto* session_page = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    session_page->append(*paned);
    paned->set_vexpand(true);

    // Before any project: the first-launch pose (88 px, an empty screen), and the way to open one.
    auto* welcome = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 14);
    welcome->set_valign(Gtk::Align::CENTER);
    welcome->set_halign(Gtk::Align::CENTER);
    welcome->set_margin(32);
    welcome_pose_ = pose_picture(pose::first_launch, 88, "welcome");
    welcome->append(*welcome_pose_);
    auto* welcome_title = Gtk::make_managed<Gtk::Label>("Open a project to start");
    welcome_title->add_css_class("new-title");
    auto* welcome_lede = Gtk::make_managed<Gtk::Label>("Mason reads, explains and changes the projects you open. It runs on your own local model.");
    welcome_lede->add_css_class("welcome-lede");
    welcome_lede->set_justify(Gtk::Justification::CENTER);
    welcome_lede->set_wrap(true);
    welcome_lede->set_max_width_chars(52);
    auto* open_first = Gtk::make_managed<Gtk::Button>("Add project…");
    open_first->add_css_class("suggested-action");
    open_first->add_css_class("result-action");
    open_first->set_halign(Gtk::Align::CENTER);
    open_first->set_margin_top(8);
    open_first->signal_clicked().connect([this] { open_project(); });
    welcome->append(*welcome_title);
    welcome->append(*welcome_lede);
    welcome->append(*open_first);
    GtkWidget* empty = GTK_WIDGET(welcome->gobj());
    session_stack_.add(*session_page, "session");
    gtk_stack_add_named(session_stack_.gobj(), empty, "empty");

    // ---- the centre: a session, a chat, Models or Settings; chosen from the sidebar, with no tabs ----
    stack_ = ADW_VIEW_STACK(adw_view_stack_new());
    adw_view_stack_add_named(stack_, GTK_WIDGET(session_stack_.gobj()), "code");
    adw_view_stack_add_named(stack_, GTK_WIDGET(chat_.gobj()), "chat");
    adw_view_stack_add_named(stack_, GTK_WIDGET(models_.gobj()), "models");
    adw_view_stack_add_named(stack_, GTK_WIDGET(settings_.gobj()), "settings");

    changes_toggle_.signal_toggled().connect([this] {
        const bool open = changes_toggle_.get_active();
        // design-live.md §0: closed while a request draws, the panel stays closed for the rest of that request.
        if (!open && controller_.running) design_live_open_.closed(controller_.live_turn_id);
        side_.set_visible(open);
        // The thread shrinks to 520 px (or the width the seam was dragged to) and the sidebar folds to the rail while
        // the panel is open.
        session_paned_->get_start_child()->set_size_request(open ? 420 + 48 : -1, -1);
        if (open) place_seam();
        fit_thread(open);
        if (!rail_chosen_) set_rail(open);
        if (!open) side_stack_.set_visible_child("panel");
        set_compact_composer(open);
        // With the panel open its own tabs do what Changes and Preview do; the header keeps the title and project.
        header_shown_.clear();
        refresh_header();
        refresh_changes();
    });

    // The session bar's chips: the project's published pull request, and its background tasks while any is going.
    // Each opens its section of Settings.
    pr_chip_.set_label("Pull request");
    pr_chip_.add_css_class("session-chip");
    pr_chip_.set_tooltip_text("This project's pull request and its checks, in Settings");
    pr_chip_.set_visible(false);
    pr_chip_.signal_clicked().connect([this] {
        adw_view_stack_set_visible_child_name(stack_, "settings");
        settings_.show_section("pull-request");
    });
    tasks_chip_.add_css_class("session-chip");
    tasks_chip_.add_css_class("session-chip-live");
    tasks_chip_.set_tooltip_text("Background tasks running for this project, in Settings");
    tasks_chip_.set_visible(false);
    tasks_chip_.signal_clicked().connect([this] {
        adw_view_stack_set_visible_child_name(stack_, "settings");
        settings_.show_section("background");
    });
    chips_timer_ = Glib::signal_timeout().connect_seconds([this] {
        refresh_chips(true);
        // Skills and connectors can change on disk; the Tools count is read again only when their files moved.
        const Session* session = controller_.session();
        const fs::path home = controller_.home();
        std::vector<fs::path> watched = {home / "project-policies", home / "mcp-servers.json", home / "bundles"};
        if (session && !session->workspace.empty()) {
            for (const char* folder : {".mason", ".claude/skills", ".agents/skills", ".claude/commands"}) watched.push_back(fs::path(session->workspace) / folder);
        }
        const std::string print = disk_print(watched, 3);
        if (print != tools_disk_print_) {
            tools_disk_print_ = print;
            tools_dirty_ = true;
        }
        refresh_tools(false);
        return true;
    }, 4);

    // The title bar (40 px): the app icon at 20 px, "Mason Agent", a flexible gap, the model chip and the window buttons.
    // No search box and no tabs.
    GtkWidget* header = adw_header_bar_new();
    gtk_widget_add_css_class(header, "title-bar");
    adw_header_bar_set_title_widget(ADW_HEADER_BAR(header), GTK_WIDGET(Gtk::make_managed<Gtk::Box>()->gobj()));
    {
        auto* brand = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        brand->append(*app_icon(20));
        auto* name = Gtk::make_managed<Gtk::Label>("Mason Agent");
        name->add_css_class("brand-title");
        brand->append(*name);
        rail_toggle_.set_icon_name("sidebar-show-symbolic");
        rail_toggle_.add_css_class("flat");
        rail_toggle_.add_css_class("header-icon");
        rail_toggle_.set_tooltip_text("Fold the sidebar");
        gtk_accessible_update_property(GTK_ACCESSIBLE(rail_toggle_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Fold the sidebar", -1);
        rail_toggle_.signal_clicked().connect([this] {
            rail_chosen_ = !rail_;
            set_rail(!rail_);
        });
        brand->append(rail_toggle_);
        adw_header_bar_pack_start(ADW_HEADER_BAR(header), GTK_WIDGET(brand->gobj()));
    }
    // The model chip: a dot and "<model> · local". The model is picked here (docs/design/thread-first.md §2).
    {
        auto* dot = Gtk::make_managed<Gtk::Box>();
        dot->add_css_class("model-dot");
        dot->set_valign(Gtk::Align::CENTER);
        model_dot_ = dot;
        model_chip_box_.append(*dot);
        model_chip_label_.set_ellipsize(Pango::EllipsizeMode::MIDDLE);
        model_chip_label_.set_max_width_chars(36);
        model_chip_box_.append(model_chip_label_);
        auto* arrow = Gtk::make_managed<Gtk::Image>();
        arrow->set_from_icon_name("pan-down-symbolic");
        arrow->set_pixel_size(12);
        model_chip_box_.append(*arrow);
        model_button_.set_child(model_chip_box_);
        model_button_.add_css_class("model-chip-button");
        model_button_.set_popover(model_menu_);
        model_button_.set_valign(Gtk::Align::CENTER);
        // "Why?" follows the chip's words, as drawn: a plain link with no arrow.
        auto* why_words = Gtk::make_managed<Gtk::Label>("Why?");
        model_why_.set_child(*why_words);
        model_why_.add_css_class("flat");
        model_why_.add_css_class("why-button");
        model_why_.set_valign(Gtk::Align::CENTER);
        model_why_.set_tooltip_text("Why the model couldn't load");
        model_why_text_.set_wrap(true);
        model_why_text_.set_max_width_chars(48);
        model_why_text_.set_xalign(0);
        model_why_text_.set_margin(10);
        model_why_text_.set_selectable(true);
        auto* why_popover = Gtk::make_managed<Gtk::Popover>();
        why_popover->set_child(model_why_text_);
        model_why_.set_popover(*why_popover);
        // The text can be copied, but opens unselected.
        why_popover->signal_show().connect([this] { Glib::signal_idle().connect_once([this] { model_why_text_.select_region(0, 0); }); });
        model_why_.set_visible(false);
        auto* chip_row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 2);
        chip_row->set_valign(Gtk::Align::CENTER);
        chip_row->append(model_button_);
        chip_row->append(model_why_);
        adw_header_bar_pack_end(ADW_HEADER_BAR(header), GTK_WIDGET(chip_row->gobj()));
    }

    GtkWidget* content_view = adw_toolbar_view_new();
    adw_toolbar_view_set_content(ADW_TOOLBAR_VIEW(content_view), GTK_WIDGET(stack_));

    // The sidebar is on every page: 252 px (or as dragged), or the 52 px rail.
    split_ = adw_overlay_split_view_new();
    adw_overlay_split_view_set_sidebar(ADW_OVERLAY_SPLIT_VIEW(split_), sidebar_view);
    adw_overlay_split_view_set_content(ADW_OVERLAY_SPLIT_VIEW(split_), content_view);
    adw_overlay_split_view_set_min_sidebar_width(ADW_OVERLAY_SPLIT_VIEW(split_), sidebar_width());
    adw_overlay_split_view_set_max_sidebar_width(ADW_OVERLAY_SPLIT_VIEW(split_), sidebar_width());
    adw_overlay_split_view_set_sidebar_width_fraction(ADW_OVERLAY_SPLIT_VIEW(split_), 0.25);
    GtkWidget* window_view = adw_toolbar_view_new();
    adw_toolbar_view_add_top_bar(ADW_TOOLBAR_VIEW(window_view), header);
    adw_toolbar_view_set_content(ADW_TOOLBAR_VIEW(window_view), split_);
    // The sidebar shows which page is open.
    g_signal_connect(stack_, "notify::visible-child-name", G_CALLBACK(+[](GObject* stack, GParamSpec*, gpointer self) {
        const char* page = adw_view_stack_get_visible_child_name(ADW_VIEW_STACK(stack));
        auto* window = static_cast<MainWindow*>(self);
        window->center_ = page ? page : "code";
        window->sidebar_shown_.clear();
        window->refresh_sidebar();
        for (Gtk::ListBox* list : {&window->nav_, &window->foot_}) {
            for (int i = 0; Gtk::ListBoxRow* row = list->get_row_at_index(i); i++) {
                if (std::string(row->get_name()) == window->center_) row->add_css_class("nav-current");
                else row->remove_css_class("nav-current");
            }
        }
        // The page now shown catches up with what changed while it was hidden.
        if (window->center_ == "models") window->models_.refresh();
        else if (window->center_ == "chat") window->chat_.refresh();
        else if (window->center_ == "settings") window->settings_.refresh();
    }), this);
    // Chats that mason chat made or continued are read again when Chat is opened and when the window is focused.
    g_signal_connect(stack_, "notify::visible-child-name", G_CALLBACK(+[](GObject* stack, GParamSpec*, gpointer self) {
        const char* page = adw_view_stack_get_visible_child_name(ADW_VIEW_STACK(stack));
        if (page && std::string(page) == "chat") static_cast<Controller*>(self)->reload_chats();
    }), &controller_);
    g_signal_connect(window_, "notify::is-active", G_CALLBACK(+[](GObject* window, GParamSpec*, gpointer self) {
        if (gtk_window_is_active(GTK_WINDOW(window))) static_cast<Controller*>(self)->reload_chats();
    }), &controller_);

    toasts_ = ADW_TOAST_OVERLAY(adw_toast_overlay_new());
    adw_toast_overlay_set_child(toasts_, window_view);
    adw_application_window_set_content(window_, GTK_WIDGET(toasts_));

    controller_.changed.connect([this] { refresh(); });
    controller_.computer_changed.connect([this](const std::string& app) { show_strip(app); });
    // With no model to run, say so in a dialog that leads to Models, not in a toast where it is easy to miss.
    controller_.no_model.connect([this] { show_no_model(); });
    controller_.asks_first.connect([this](const Controller::Question& question) { ask_first(question); });
    controller_.models_requested.connect([this] {
        show_center("models");
        models_.show_page("card");
    });
    controller_.discover_requested.connect([this] {
        show_center("models");
        models_.show_page("discover");
    });
    // The live turn: only its rows, at most once a frame (16 ms), whatever the stream's pace.
    controller_.stream_changed.connect([this] {
        if (frame_pending_) return;
        frame_pending_ = true;
        Glib::signal_timeout().connect_once([this] {
            frame_pending_ = false;
            live_frame();
        }, 16);
    });
    live_timer_ = Glib::signal_timeout().connect_seconds([this] {
        if (controller_.running || controller_.chat_running) live_tick();
        return true;
    }, 1);
    // The model may show the user a file at a line, or one of the project's pages.
    controller_.present.connect([this](const std::string& kind, const std::string& path, int line) {
        if (kind == "page") show_page(path);
        else show_file(path, line);
    });
    // System notifications are for when the window is not the one in use.
    controller_.notification.connect([this](const std::string& title, const std::string& body) {
        if (gtk_window_is_active(GTK_WINDOW(window_))) return;
        GApplication* application = g_application_get_default();
        if (!application) return;
        GNotification* notification = g_notification_new(title.c_str());
        const std::string shown = utf8_length(body) > 180 ? utf8_prefix(body, 180) + "…" : body;
        g_notification_set_body(notification, shown.c_str());
        g_application_send_notification(application, nullptr, notification);
        g_object_unref(notification);
    });
    // A background run that finished or needs an OK: a toast when the window is in use, else a system notification
    // that opens the run's card in Settings › Background.
    application.add_action("show-background", [this] {
        present();
        adw_view_stack_set_visible_child_name(stack_, "settings");
        settings_.show_section("background");
    });
    controller_.background_notification.connect([this](const std::string&, const std::string& title, const std::string& body) {
        if (gtk_window_is_active(GTK_WINDOW(window_))) {
            controller_.notice.emit(title + ". " + body);
            return;
        }
        GApplication* application = g_application_get_default();
        if (!application) return;
        GNotification* notification = g_notification_new(title.c_str());
        g_notification_set_body(notification, (utf8_length(body) > 180 ? utf8_prefix(body, 180) + "…" : body).c_str());
        g_notification_set_default_action(notification, "app.show-background");
        g_application_send_notification(application, "mason-background", notification);
        g_object_unref(notification);
    });
    background_timer_ = Glib::signal_timeout().connect_seconds([this] {
        controller_.keep_drafts();
        controller_.poll_background();
        settings_.refresh_background();
        return true;
    }, 1);
    controller_.draft_suggested.connect([this] { refresh_composer(); draft_.grab_focus(); });
    controller_.add_tools_requested.connect([this](const std::string& section) { show_add_tools(section); });
    // Ctrl+K opens the search box from anywhere in the window.
    auto shortcuts = Gtk::EventControllerKey::create();
    shortcuts->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    shortcuts->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType state) {
        const bool control = (state & Gdk::ModifierType::CONTROL_MASK) == Gdk::ModifierType::CONTROL_MASK;
        const bool shifted = (state & Gdk::ModifierType::SHIFT_MASK) == Gdk::ModifierType::SHIFT_MASK;
        if ((key == GDK_KEY_k || key == GDK_KEY_K) && control) {
            show_palette();
            return true;
        }
        // Ctrl+F on Models: Discover's search box.
        if ((key == GDK_KEY_f || key == GDK_KEY_F) && control && !shifted && center_ == "models") {
            models_.find_model();
            return true;
        }
        // Ctrl+N: a new session in the project in view.
        if ((key == GDK_KEY_n || key == GDK_KEY_N) && control && !shifted) {
            new_session_here();
            return true;
        }
        // In the review panel: J / K move between files and Ctrl+Enter keeps the file shown, unless typing.
        if (changes_toggle_.get_active() && panel_ == "changes") {
            Gtk::Widget* focus = Glib::wrap(GTK_WINDOW(window_), true)->get_focus();
            const bool typing = focus && (dynamic_cast<Gtk::Text*>(focus) || dynamic_cast<Gtk::TextView*>(focus) || dynamic_cast<Gtk::Entry*>(focus));
            if (!typing && !control && (key == GDK_KEY_j || key == GDK_KEY_k)) {
                review_step(key == GDK_KEY_j ? 1 : -1);
                return true;
            }
            if (!typing && control && (key == GDK_KEY_Return || key == GDK_KEY_KP_Enter) && !review_path_.empty()) {
                const std::string path = review_path_;
                controller_.keep_file(path);
                review_step(1);
                return true;
            }
        }
        // Ctrl+Shift+N opens and closes the Notes tray on the Code page; Esc closes it.
        const bool on_code = adw_view_stack_get_visible_child(stack_) == GTK_WIDGET(session_stack_.gobj()) && controller_.session();
        const Gdk::ModifierType chord = Gdk::ModifierType::CONTROL_MASK | Gdk::ModifierType::SHIFT_MASK;
        if ((key == GDK_KEY_n || key == GDK_KEY_N) && (state & chord) == chord && on_code) {
            open_notes(!notes_open());
            return true;
        }
        // Ctrl+Shift+E opens or closes Files; Ctrl+P opens it with the focus in its filter box.
        if ((key == GDK_KEY_e || key == GDK_KEY_E) && (state & chord) == chord && on_code) {
            toggle_files();
            return true;
        }
        if ((key == GDK_KEY_p || key == GDK_KEY_P) && control && !shifted && on_code) {
            focus_files_filter();
            return true;
        }
        // Ctrl+Shift+M compacts the current session's conversation, as /compact does.
        if ((key == GDK_KEY_m || key == GDK_KEY_M) && (state & chord) == chord && on_code) {
            controller_.compact();
            return true;
        }
        if (key == GDK_KEY_Escape && notes_open() && notes_editing_.empty() && !notes_about_popover_.get_visible()) {
            open_notes(false);
            return true;
        }
        return false;
    }, false);
    Glib::wrap(GTK_WINDOW(window_), true)->add_controller(shortcuts);
    controller_.save_failed.connect([this](const std::string& id, const std::string& reason) {
        AdwToast* toast = notice_toast(reason);
        adw_toast_set_timeout(toast, 0);
        adw_toast_set_button_label(toast, "Retry save");
        auto* retry = new std::function<void()>([this, id] { controller_.retry_save(id); });
        g_signal_connect_data(toast, "button-clicked", G_CALLBACK(+[](AdwToast*, gpointer data) {
            (*static_cast<std::function<void()>*>(data))();
        }), retry, +[](gpointer data, GClosure*) { delete static_cast<std::function<void()>*>(data); }, GConnectFlags(0));
        adw_toast_overlay_add_toast(toasts_, toast);
    });
    controller_.notice.connect([this](const std::string& message) {
        // Why a message got no answer is said in the chat itself while it is open.
        if (center_ == "chat" && chat_.says(message)) return;
        // Several lines do not fit a toast: a command's answer is shown in a dialog, where it can be read and copied.
        const size_t first = message.find('\n');
        if (first != std::string::npos) {
            auto dialog = Gtk::AlertDialog::create(message.substr(0, first));
            dialog->set_detail(message.substr(first + 1));
            dialog->set_modal(true);
            dialog->show(*Glib::wrap(GTK_WINDOW(window_), true));
            return;
        }
        adw_toast_overlay_add_toast(toasts_, notice_toast(message));
    });
    refresh();
}

void MainWindow::present() { gtk_window_present(GTK_WINDOW(window_)); }

void MainWindow::ask_git(const std::string& text) {
    const std::string body = "This project is not a Git repository, so a background run cannot work in its own copy. Initialise one (an empty first commit; your files are left as they are), or run it in the project folder, where it edits your files directly.";
    struct Request {
        MainWindow* window;
        std::string box, text;
    };
    auto respond = +[](GObject*, const char* response, gpointer data) {
        const auto* asked = static_cast<const Request*>(data);
        Controller& controller = asked->window->controller_;
        const std::string chosen = response ? response : "cancel";
        if ((chosen == "init" || chosen == "here") && controller.run_in_background(asked->text, chosen)) return;
        // Cancelled: the text is back in the box it came from.
        controller.drafts.put_back(asked->box, {asked->text});
        asked->window->refresh_composer();
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Request*>(data); };
    auto* request = new Request{this, controller_.box(), text};
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new("No Git repository", body.c_str());
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "cancel", "Cancel");
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "here", "Run in this folder");
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "init", "Initialise");
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "init", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(window_));
#else
    GtkWidget* dialog = adw_message_dialog_new(GTK_WINDOW(window_), "No Git repository", body.c_str());
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "cancel", "Cancel");
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "here", "Run in this folder");
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "init", "Initialise");
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "init", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

void MainWindow::ask_first(const Controller::Question& question) {
    auto respond = +[](GObject*, const char* response, gpointer data) {
        if (std::string(response ? response : "") == "yes") Glib::signal_idle().connect_once(*static_cast<std::function<void()>*>(data));
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<std::function<void()>*>(data); };
    auto* yes = new std::function<void()>(question.yes);
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(question.title.c_str(), question.text.c_str());
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "cancel", "Cancel");
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "yes", question.button.c_str());
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "yes", question.removes ? ADW_RESPONSE_DESTRUCTIVE : ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "cancel");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), yes, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(window_));
#else
    GtkWidget* dialog = adw_message_dialog_new(GTK_WINDOW(window_), question.title.c_str(), question.text.c_str());
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "cancel", "Cancel");
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "yes", question.button.c_str());
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "yes", question.removes ? ADW_RESPONSE_DESTRUCTIVE : ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), yes, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

void MainWindow::refresh_chips(bool force) {
    const Session* session = controller_.session();
    const std::string project = session ? session->workspace : "";
    // The draft and the tasks are files on disk: read when the project changes, and when those files move.
    if (!force && project == chips_project_) return;
    const std::string print = project + "|" + disk_print({controller_.home() / "background-tasks", controller_.home() / "deliveries.json"}, 2);
    if (force && project == chips_project_ && print == chips_disk_print_) return;
    chips_disk_print_ = print;
    chips_project_ = project;
    std::optional<std::string> pull_request;
    int active = 0;
    if (!project.empty() && !controller_.home().empty()) {
        try {
            const Workspace workspace(project);
            const Workspace owner(background::project_of(workspace.root(), controller_.home()));
            active = background::active_count(background::all(&owner, controller_.home()));
            pull_request = delivery::pull_request(delivery::current(workspace, controller_.home()));
        } catch (const std::exception&) {
        }
    }
    pr_chip_.set_visible(pull_request.has_value());
    if (pull_request) pr_chip_.set_tooltip_text("Pull request " + *pull_request + " and its checks, in Settings");
    tasks_chip_.set_visible(active > 0);
    tasks_chip_.set_label(background::chip_label(active));
}

void MainWindow::open_project() {
    auto dialog = Gtk::FileDialog::create();
    dialog->set_title("Open Project");
    dialog->set_accept_label("Open Project");
    dialog->select_folder(*Glib::wrap(GTK_WINDOW(window_)), [this, dialog](const Glib::RefPtr<Gio::AsyncResult>& result) {
        try {
            if (const auto folder = dialog->select_folder_finish(result)) open_folder(folder->get_path());
        } catch (const Glib::Error&) {
            // The dialog was dismissed.
        }
    });
}

void MainWindow::refresh() {
    updating_ = true;
    refresh_sidebar();
    load_notes(false);
    refresh_notes();
    if (const Session* now = controller_.session(); (now ? now->id : "") != panel_session_) {
        // Another session starts with the side panel closed, on Changes.
        panel_session_ = now ? now->id : "";
        panel_ = "changes";
        review_path_.clear();
        comment_at_.clear();
        changes_filter_.reset();
        preview_item_ = {};
        preview_source_ = false;
        changes_shown_.clear();
        // The design state follows the session: its tab starts on the canvas.
        design_focus_.clear();
        design_tool_.clear();
        design_shown_.clear();
        design_ask_.set_visible(false);
        design_history_ = false;
        design_version_.clear();
        design_play_ = false;
        design_review_open_ = false;
        design_selected_.clear();
        design_start_open_ = false;
        design_start_.set_visible(false);
        if (changes_toggle_.get_active()) changes_toggle_.set_active(false);
        // Adjustments and marks are the session's own: the bar and the drawing chip show this session's.
        refresh_adjust_bar();
    }
    refresh_transcript();
    // Whether there is a model to answer, read once per change (the composer is refreshed on every key too).
    gate_ = controller_.send_gate();
    refresh_composer();
    refresh_header();
    refresh_changes();
    refresh_chips(false);
    // A run ending clears "drawing" in the Design tab, and Build it opens Preview on what it built.
    design_run_ended();
    // Pages that are not shown are refreshed when they are opened, not on every change (Settings reads many files).
    if (center_ == "models") models_.refresh();
    if (center_ == "chat") chat_.refresh();
    if (center_ == "settings") settings_.refresh();
    const Session* session = controller_.session();
    session_stack_.set_visible_child(session ? "session" : "empty");
    refresh_update_card();
    if (add_tools_ && gtk_widget_get_mapped(add_tools_)) refresh_add_tools();
    refresh_model_chip();
    gtk_window_set_title(GTK_WINDOW(window_), session ? (session->title + " · Mason Agent").c_str() : "Mason Agent");
    updating_ = false;
}

void MainWindow::refresh_model_chip() {
    using State = Controller::ModelChip::State;
    const Controller::ModelChip chip = controller_.model_chip();
    model_chip_label_.set_text(chip.text);
    if (model_dot_) {
        for (const char* tone : {"dot-ready", "dot-loading", "dot-failed", "dot-none"}) model_dot_->remove_css_class(tone);
        model_dot_->add_css_class(chip.state == State::Ready ? "dot-ready" : chip.state == State::Loading ? "dot-loading" : chip.state == State::Failed ? "dot-failed" : "dot-none");
    }
    // A model that couldn't load tints the chip, and `Why?` opens the reason.
    const bool failed = chip.state == State::Failed;
    if (failed) model_button_.add_css_class("chip-failed");
    else model_button_.remove_css_class("chip-failed");
    model_why_.set_visible(failed && !chip.reason.empty());
    model_why_text_.set_text(chip.reason);
    model_button_.set_tooltip_text(controller_.endpoint && chip.state == State::Ready ? "Running at " + controller_.endpoint->url + ". Chat and code both use it." : "Choose a model");
    gtk_accessible_update_property(GTK_ACCESSIBLE(model_button_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Model: " + chip.text).c_str(), -1);
    if (model_menu_.get_mapped()) model_menu_.refresh();
    thinking_.refresh();
    if (models_dot_) models_dot_->set_visible(controller_.runtime_update.has_value());
    // While a model loads, the request box says a message waits for it, with Cancel. One that waits for another session's
    // request says that.
    const bool loading = chip.state == State::Loading;
    const std::string held = controller_.held_line(false);
    held_row_.set_visible(!held.empty());
    held_text_.set_text(held);
    held_cancel_.set_tooltip_text(loading ? "Keep the message in the box and stop loading the model" : "Keep the message in the box");
    // With no model to answer: what to do, above the request box (docs/design/small-model-harness.md §7).
    const bool away = !controller_.elsewhere.empty();
    away_row_.set_visible(away);
    away_text_.set_text(controller_.elsewhere);
    const bool blocked = !away && !loading && gate_.blocks();
    gate_row_.set_visible(blocked);
    if (blocked) {
        gate_text_.set_text(gate_.text());
        const bool known = gate_.kind == models_view::SendGate::Kind::StoppedKnown;
        gate_load_.set_visible(known);
        gate_load_.set_label("Load " + gate_.name);
        gate_load_.set_tooltip_text("Start " + gate_.name + " with the context and device it used last");
        gate_load_.set_sensitive(controller_.starting_path.empty());
    }
}

void MainWindow::show_center(const std::string& page) {
    adw_view_stack_set_visible_child_name(stack_, page.c_str());
    if (page == "chat") controller_.reload_chats();
}

void MainWindow::set_compact_composer(bool compact) {
    // Beside the review panel the request box is one line, as on the Review board: the message, any comment pill, and
    // Send. The + menu, Build/Ask, the changes chip and the context count come back when the panel closes.
    if (!composer_card_ || !composer_row_) return;
    composer_card_->set_orientation(compact ? Gtk::Orientation::HORIZONTAL : Gtk::Orientation::VERTICAL);
    if (compact) composer_card_->reorder_child_after(*composer_pills_, *composer_draft_);
    else composer_card_->reorder_child_after(*composer_draft_, *composer_pills_);
    composer_draft_->set_hexpand(compact);
    composer_pills_->set_valign(compact ? Gtk::Align::CENTER : Gtk::Align::FILL);
    composer_pills_->set_margin_top(compact ? 0 : 8);
    composer_row_->set_valign(compact ? Gtk::Align::CENTER : Gtk::Align::FILL);
    for (Gtk::Widget* part : std::initializer_list<Gtk::Widget*>{&plus_, &access_button_, &access_hint_, &context_count_, &rewind_hint_}) part->set_visible(!compact);
    thinking_.set_folded(compact);
    if (!compact) project_chip_.set_visible(new_screen_ == 1);
    else project_chip_.set_visible(false);
    composer_placeholder_->set_text(compact ? "Ask for a change…" : "Ask for a change, or ask about the project");
    // One line of text: the box is as tall as Send plus its padding.
    if (auto* overlay = dynamic_cast<Gtk::Overlay*>(composer_draft_)) {
        if (auto* scroll = dynamic_cast<Gtk::ScrolledWindow*>(overlay->get_child())) {
            // A scrolled box asks for a scrollbar's height; the one-line box grows with its text instead.
            scroll->set_min_content_height(compact ? 0 : 40);
            scroll->set_policy(Gtk::PolicyType::NEVER, compact ? Gtk::PolicyType::NEVER : Gtk::PolicyType::AUTOMATIC);
        }
    }
    // The row's gap gives its width to the message.
    for (Gtk::Widget* part = composer_row_->get_first_child(); part; part = part->get_next_sibling()) {
        if (GTK_IS_BOX(part->gobj()) && part->get_hexpand_set() && part->get_hexpand()) part->set_visible(!compact);
    }
    draft_.set_top_margin(compact ? 9 : 12);
    draft_.set_bottom_margin(compact ? 9 : 4);
    composer_placeholder_->set_margin_top(compact ? 0 : 12);
    composer_placeholder_->set_valign(compact ? Gtk::Align::CENTER : Gtk::Align::START);
    if (compact) composer_card_->add_css_class("composer-compact");
    else composer_card_->remove_css_class("composer-compact");
}

int MainWindow::sidebar_width() const { return sidebar_width_ > 0 ? std::clamp(sidebar_width_, 200, 400) : 252; }

void MainWindow::set_sidebar_width(int width) {
    sidebar_width_ = width > 0 ? std::clamp(width, 200, 400) : 0;
    if (rail_) return;
    adw_overlay_split_view_set_min_sidebar_width(ADW_OVERLAY_SPLIT_VIEW(split_), sidebar_width());
    adw_overlay_split_view_set_max_sidebar_width(ADW_OVERLAY_SPLIT_VIEW(split_), sidebar_width());
}

int MainWindow::thread_beside_width() const {
    const int wanted = thread_beside_ > 0 ? thread_beside_ : 520;
    // The paned's width less the thread's margins, the handle and 360 px for the panel.
    const int width = session_paned_ ? session_paned_->get_width() : 0;
    const int most = width > 0 ? std::max(420, width - 48 - 1 - 360) : wanted;
    return std::clamp(wanted, 420, std::max(420, most));
}

void MainWindow::place_seam() {
    if (!session_paned_ || !changes_toggle_.get_active()) return;
    placing_seam_ = true;
    session_paned_->set_position(thread_beside_width() + 48);
    placing_seam_ = false;
}

void MainWindow::fit_thread(bool open) {
    // While the panel is open the thread fills the column the seam leaves it; the request box is as wide as the thread.
    const int thread = open && session_paned_ ? std::max(420, session_paned_->get_position() - 48) : 720;
    adw_clamp_set_maximum_size(ADW_CLAMP(thread_clamp_), thread + 48);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(thread_clamp_), thread + 48);
    adw_clamp_set_maximum_size(ADW_CLAMP(composer_clamp_), thread);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(composer_clamp_), thread);
}

void MainWindow::save_seams() {
    Preferences preferences = Preferences::load();
    preferences.thread_beside_panel = thread_beside_;
    preferences.sidebar_width = sidebar_width_;
    preferences.changes_list_width = changes_list_width_;
    preferences.save();
}

void MainWindow::set_rail(bool rail) {
    rail_ = rail;
    // The rail keeps the icons of New session, Search, Models, Add project and Settings.
    std::vector<Gtk::Widget*> pending = {&sidebar_box_};
    while (!pending.empty()) {
        Gtk::Widget* widget = pending.back();
        pending.pop_back();
        if (widget->has_css_class("rail-hide")) widget->set_visible(!rail);
        for (Gtk::Widget* child = widget->get_first_child(); child; child = child->get_next_sibling()) pending.push_back(child);
    }
    if (rail) sidebar_box_.add_css_class("rail");
    else sidebar_box_.remove_css_class("rail");
    update_card_shown_.clear();
    refresh_update_card();
    const int width = rail ? 52 : sidebar_width();
    adw_overlay_split_view_set_min_sidebar_width(ADW_OVERLAY_SPLIT_VIEW(split_), width);
    adw_overlay_split_view_set_max_sidebar_width(ADW_OVERLAY_SPLIT_VIEW(split_), width);
    if (sidebar_seam_) sidebar_seam_->set_visible(!rail);
    rail_toggle_.set_tooltip_text(rail ? "Show the sidebar" : "Fold the sidebar");
}

void MainWindow::new_session_here() {
    const Session* current = controller_.session();
    std::string project = current ? current->listed_under() : "";
    if (project.empty() && !controller_.projects().empty()) project = controller_.projects().front();
    if (project.empty()) {
        open_project();
        return;
    }
    if (!controller_.trusts(project, [this] { new_session_here(); })) return;
    show_center("code");
    controller_.new_session(project);
    draft_.grab_focus();
}

void MainWindow::fill_project_list() {
    clear(project_list_);
    for (const std::string& project : controller_.projects()) {
        auto* button = Gtk::make_managed<Gtk::Button>(fs::path(project).filename().string());
        button->add_css_class("flat");
        button->add_css_class("plus-row");
        button->set_tooltip_text(project);
        button->signal_clicked().connect([this, project] {
            project_popover_.popdown();
            Glib::signal_idle().connect_once([this, project] { controller_.pick_project(project); });
        });
        project_list_.append(*button);
    }
    auto* add = Gtk::make_managed<Gtk::Button>("Add project…");
    add->add_css_class("flat");
    add->add_css_class("plus-row");
    add->signal_clicked().connect([this] {
        project_popover_.popdown();
        Glib::signal_idle().connect_once([this] { open_project(); });
    });
    project_list_.append(*add);
}

void MainWindow::refresh_header() {
    const Session* session = controller_.session();
    int added = 0, files = 0;
    for (const keep::File& file : controller_.changed_files()) {
        if (file.state == "undone") continue;
        files++;
        added += file.added;
    }
    std::string branch;
    if (session) {
        // The branch is read from the repository's HEAD file, so nothing is run to show it; the file is read again
        // only when its modification time moves.
        const fs::path head_file = fs::path(session->workspace) / ".git" / "HEAD";
        std::error_code failure;
        const auto modified = fs::last_write_time(head_file, failure);
        const long long stamp = failure ? -1 : static_cast<long long>(modified.time_since_epoch().count());
        auto& known = head_cache_[session->workspace];
        if (known.first != stamp || stamp == -1) {
            known.first = stamp;
            known.second.clear();
            try {
                const std::string head = trim(read_file(head_file));
                if (starts_with(head, "ref: refs/heads/")) known.second = head.substr(16);
            } catch (const std::exception&) {
            }
        }
        branch = known.second;
    }
    const std::string print = (session ? session->id + session->title : "") + "|" + std::to_string(files) + "|" + std::to_string(added) + "|" + branch;
    if (print == header_shown_) return;
    header_shown_ = print;
    header_title_.set_text(session ? session->title : "");
    const std::string project = session ? fs::path(session->listed_under()).filename().string() : "";
    header_where_.set_text(project + (branch.empty() ? "" : " · " + branch));
    header_where_.set_tooltip_text(session ? session->workspace : "");
    header_added_.set_text("+" + std::to_string(added));
    const bool panel_open = changes_toggle_.get_active();
    header_changes_.set_visible(files > 0 && !panel_open);
    header_preview_.set_visible(!panel_open);
    header_changes_.set_tooltip_text(std::to_string(files) + (files == 1 ? " file changed" : " files changed") + " · review them");
}

void MainWindow::rename_session() {
    const Session* session = controller_.session();
    if (!session) return;
    auto* dialog = new Gtk::Window();
    dialog->set_transient_for(*Glib::wrap(GTK_WINDOW(window_), true));
    dialog->set_modal(true);
    dialog->set_title("Rename session");
    dialog->set_default_size(420, -1);
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    box->set_margin(16);
    auto* entry = Gtk::make_managed<Gtk::Entry>();
    entry->set_text(session->title);
    gtk_accessible_update_property(GTK_ACCESSIBLE(entry->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Session name", -1);
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_halign(Gtk::Align::END);
    auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
    auto* save = Gtk::make_managed<Gtk::Button>("Rename");
    save->add_css_class("suggested-action");
    buttons->append(*cancel);
    buttons->append(*save);
    box->append(*entry);
    box->append(*buttons);
    dialog->set_child(*box);
    const std::string id = session->id;
    const auto done = [this, dialog, entry, id] {
        const std::string name = entry->get_text();
        dialog->close();
        Glib::signal_idle().connect_once([this, id, name] { controller_.rename_session(id, name); });
    };
    entry->signal_activate().connect(done);
    save->signal_clicked().connect(done);
    cancel->signal_clicked().connect([dialog] { dialog->close(); });
    dialog->signal_hide().connect([dialog] { Glib::signal_idle().connect_once([dialog] { delete dialog; }); });
    dialog->present();
    entry->grab_focus();
}

void MainWindow::choose_fork() {
    const Session* session = controller_.session();
    if (!session || controller_.running) return;
    if (session->turns.empty()) {
        controller_.notice.emit("There is no request to fork from yet.");
        return;
    }
    // The latest request first, as on Windows.
    std::vector<std::string> ids;
    std::vector<Glib::ustring> names;
    for (auto turn = session->turns.rbegin(); turn != session->turns.rend(); ++turn) {
        const std::string text = replace_all(trim(turn->request), "\n", " ");
        ids.push_back(turn->id);
        names.push_back(utf8_length(text) > 80 ? utf8_prefix(text, 80) + "…" : text);
    }
    auto* dialog = new Gtk::Window();
    dialog->set_transient_for(*Glib::wrap(GTK_WINDOW(window_), true));
    dialog->set_modal(true);
    dialog->set_title("Fork this session");
    dialog->set_default_size(460, -1);
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    box->set_margin(16);
    auto* words = Gtk::make_managed<Gtk::Label>("A new session keeps the conversation up to the chosen request and puts that request in the composer, so you can change it and send it again.");
    words->set_wrap(true);
    words->set_xalign(0);
    words->set_max_width_chars(52);
    words->add_css_class("dim-label");
    auto* heading = Gtk::make_managed<Gtk::Label>("Fork before");
    heading->set_xalign(0);
    auto* picker = Gtk::make_managed<Gtk::DropDown>(Gtk::StringList::create(names));
    gtk_accessible_update_property(GTK_ACCESSIBLE(picker->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Fork before", -1);
    auto* restore_row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    auto* restore_words = Gtk::make_managed<Gtk::Label>("Also return the files to how they were before it");
    restore_words->set_xalign(0);
    restore_words->set_hexpand(true);
    restore_words->set_wrap(true);
    auto* restore = Gtk::make_managed<Gtk::Switch>();
    restore->set_valign(Gtk::Align::CENTER);
    restore_row->append(*restore_words);
    restore_row->append(*restore);
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_halign(Gtk::Align::END);
    auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
    auto* fork = Gtk::make_managed<Gtk::Button>("Fork");
    fork->add_css_class("suggested-action");
    buttons->append(*cancel);
    buttons->append(*fork);
    for (Gtk::Widget* widget : std::vector<Gtk::Widget*>{words, heading, picker, restore_row, buttons}) box->append(*widget);
    dialog->set_child(*box);
    fork->signal_clicked().connect([this, dialog, picker, restore, ids] {
        const guint chosen = picker->get_selected();
        const bool files = restore->get_active();
        dialog->close();
        if (chosen >= ids.size()) return;
        const std::string id = ids[chosen];
        Glib::signal_idle().connect_once([this, id, files] { controller_.fork_session(id, files); });
    });
    cancel->signal_clicked().connect([dialog] { dialog->close(); });
    dialog->signal_hide().connect([dialog] { Glib::signal_idle().connect_once([dialog] { delete dialog; }); });
    dialog->present();
}

void MainWindow::choose_worktree_fork() {
    const Session* session = controller_.session();
    if (!session || controller_.running) return;
    auto* dialog = new Gtk::Window();
    dialog->set_transient_for(*Glib::wrap(GTK_WINDOW(window_), true));
    dialog->set_modal(true);
    dialog->set_title("Create a Git worktree");
    dialog->set_default_size(420, -1);
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    box->set_margin(16);
    auto* words = Gtk::make_managed<Gtk::Label>("Fork the current checkout, including pending file edits, and continue in a sibling worktree.");
    words->set_wrap(true);
    words->set_xalign(0);
    words->set_max_width_chars(48);
    words->add_css_class("dim-label");
    auto* entry = Gtk::make_managed<Gtk::Entry>();
    entry->set_placeholder_text("Task name");
    gtk_accessible_update_property(GTK_ACCESSIBLE(entry->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Task name", -1);
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_halign(Gtk::Align::END);
    auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
    auto* create = Gtk::make_managed<Gtk::Button>("Create");
    create->add_css_class("suggested-action");
    buttons->append(*cancel);
    buttons->append(*create);
    box->append(*words);
    box->append(*entry);
    box->append(*buttons);
    dialog->set_child(*box);
    const auto done = [this, dialog, entry] {
        const std::string name = entry->get_text();
        dialog->close();
        Glib::signal_idle().connect_once([this, name] { controller_.fork_into_worktree(name); });
    };
    entry->signal_activate().connect(done);
    create->signal_clicked().connect(done);
    cancel->signal_clicked().connect([dialog] { dialog->close(); });
    dialog->signal_hide().connect([dialog] { Glib::signal_idle().connect_once([dialog] { delete dialog; }); });
    dialog->present();
    entry->grab_focus();
}

void MainWindow::show_no_model() {
    if (no_model_open_) return;
    no_model_open_ = true;
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* window = static_cast<MainWindow*>(data);
        window->no_model_open_ = false;
        if (std::string(response) == "models") window->show_center("models");
    };
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(model_words::kNoModelTitle, model_words::kNoModel);
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "cancel", "Cancel");
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "models", "Open Models");
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "models", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "models");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    g_signal_connect(dialog, "response", G_CALLBACK(respond), this);
    adw_dialog_present(dialog, GTK_WIDGET(window_));
#else
    GtkWidget* dialog = adw_message_dialog_new(GTK_WINDOW(window_), model_words::kNoModelTitle, model_words::kNoModel);
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "cancel", "Cancel");
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "models", "Open Models");
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "models", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "models");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    g_signal_connect(dialog, "response", G_CALLBACK(respond), this);
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

void MainWindow::open_panel(const std::string& panel) {
    // A panel saved as Moments (which is gone) opens on Changes.
    panel_ = keep::panel_from_saved(panel);
    changes_shown_.clear();
    review_shown_.clear();
    surface_shown_.clear();
    if (!changes_toggle_.get_active()) changes_toggle_.set_active(true);
    else refresh_changes();
}

void MainWindow::refresh_sidebar() {
    // A session has a row once something happened in it, while it is open, and while a message waits in its box.
    const std::string open_id = center_ == "code" ? controller_.selection : "";
    const auto listed = [&](const Session& item) { return listed_in_sidebar(item, open_id) || controller_.drafts.has(item.id) || controller_.held.holds(item.id); };
    std::set<std::string> waiting;
    for (const auto& [task, status] : controller_.background_waiting) waiting.insert(status.session);
    const auto session_mark = [&](const Session& item) {
        return row_mark(item, controller_.running ? controller_.running_session : "", controller_.asking_session(), waiting, has_review_cached(item));
    };
    const auto chat_mark = [this](const ChatConversation& chat) {
        if (!controller_.chat_running || chat.id != controller_.running_chat) return RowMark::None;
        return controller_.chat_approval ? RowMark::NeedsYou : RowMark::Working;
    };
    std::string fingerprint = controller_.selection + "|" + controller_.chat_selection + "|" + center_ + "|";
    for (const std::string& project : controller_.projects()) fingerprint += project + "|";
    for (const Session& item : controller_.sessions()) fingerprint += item.id + item.title + item.state + std::to_string(static_cast<int>(session_mark(item))) + (listed(item) ? "l" : "-") + (item.automatic_compaction ? "a" : "-") + "|";
    for (const ChatConversation& chat : controller_.chats()) fingerprint += chat.id + chat.title + std::to_string(static_cast<int>(chat_mark(chat))) + "|";
    const std::string unreadable = controller_.unreadable_sessions(), unreadable_chats = controller_.unreadable_chats();
    fingerprint += unreadable + "|" + unreadable_chats;
    if (fingerprint == sidebar_shown_) return;
    sidebar_shown_ = fingerprint;
    const bool was = updating_;
    updating_ = true;
    while (Gtk::Widget* child = sidebar_.get_first_child()) sidebar_.remove(*child);
    // A group header: the name in capitals and a "+" that appears with the pointer.
    const auto group_header = [this](const std::string& name, const std::string& tooltip, const std::string& key, std::function<void()> add) {
        auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        header->add_css_class("group-header");
        auto* label = Gtk::make_managed<Gtk::Label>(name);
        label->set_xalign(0);
        label->set_hexpand(true);
        label->set_ellipsize(Pango::EllipsizeMode::END);
        label->add_css_class("caps-label");
        header->append(*label);
        auto* plus = Gtk::make_managed<Gtk::Button>();
        plus->set_icon_name("list-add-symbolic");
        plus->add_css_class("flat");
        plus->add_css_class("group-add");
        plus->set_tooltip_text(tooltip);
        gtk_accessible_update_property(GTK_ACCESSIBLE(plus->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, tooltip.c_str(), -1);
        plus->signal_clicked().connect([add] { Glib::signal_idle().connect_once(add); });
        header->append(*plus);
        auto* row = Gtk::make_managed<Gtk::ListBoxRow>();
        row->set_child(*header);
        row->set_selectable(false);
        row->set_activatable(false);
        row->set_name(key);
        row->add_css_class("group-row");
        sidebar_.append(*row);
    };
    // One 30 px row: the title, and at the right the `Needs you` pill while it waits for the user (docs/design/asks.md
    // §4), a dot while it runs, or the accent dot when it waits for review.
    const auto item_row = [this](const std::string& title, const std::string& key, RowMark mark) {
        auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        box->add_css_class("item-row");
        auto* name = Gtk::make_managed<Gtk::Label>(title);
        name->set_xalign(0);
        name->set_hexpand(true);
        name->set_ellipsize(Pango::EllipsizeMode::END);
        box->append(*name);
        if (mark == RowMark::NeedsYou) {
            auto* pill = Gtk::make_managed<Gtk::Label>("Needs you");
            pill->add_css_class("asks-pill");
            pill->set_valign(Gtk::Align::CENTER);
            pill->set_tooltip_text("Waiting on your answer");
            box->append(*pill);
        } else if (mark == RowMark::Working) {
            // One quiet dot while it works; the thread has the one moving indicator (docs/design/live-runs.md).
            auto* dot = Gtk::make_managed<Gtk::Box>();
            dot->add_css_class("running-dot");
            dot->set_valign(Gtk::Align::CENTER);
            dot->set_tooltip_text("Working");
            box->append(*dot);
        } else if (mark == RowMark::Review) {
            auto* dot = Gtk::make_managed<Gtk::Box>();
            dot->add_css_class("review-dot");
            dot->set_valign(Gtk::Align::CENTER);
            dot->set_tooltip_text("Ready to review");
            box->append(*dot);
        }
        auto* row = Gtk::make_managed<Gtk::ListBoxRow>();
        row->set_child(*box);
        row->set_name(key);
        row->set_tooltip_text(title);
        sidebar_.append(*row);
        return row;
    };
    // A file that can't be read is left out of the list above and named under it (docs/design/review-fixes.md §25).
    const auto unreadable_row = [this](const std::string& said, const std::string& key, const std::string& folder) {
        if (said.empty()) return;
        auto* words = dim_label(said);
        words->add_css_class("caption");
        words->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
        // A name that is broken over two lines gets no hyphen: it would look like a part of the name.
        Pango::AttrList plain;
        Pango::AttrInt hyphens = Pango::Attribute::create_attr_insert_hyphens(false);
        plain.insert(hyphens);
        words->set_attributes(plain);
        words->set_margin_top(6);
        words->set_margin_bottom(6);
        auto* row = Gtk::make_managed<Gtk::ListBoxRow>();
        row->set_child(*words);
        row->set_selectable(false);
        row->set_activatable(false);
        row->set_name(key);
        row->set_tooltip_text(folder);
        sidebar_.append(*row);
    };
    for (const std::string& project : controller_.projects()) {
        const std::string name = fs::path(project).filename().string();
        group_header(caps(name), "New session in " + name, project, [this, project] {
            show_center("code");
            controller_.new_session(project);
        });
        for (const Session& item : controller_.sessions()) {
            if (item.listed_under() != project || !listed(item)) continue;
            auto* row = item_row(item.title, item.id, session_mark(item));
            // Right-click: the session's own menu.
            auto menu = Gio::Menu::create();
            auto compact_item = Gio::MenuItem::create("Compact Conversation", "row.compact");
            compact_item->set_attribute_value("accel", Glib::Variant<Glib::ustring>::create("<Control><Shift>m"));
            menu->append_item(compact_item);
            menu->append("Compact Automatically", "row.autocompact");
            menu->append("Rename…", "row.rename");
            menu->append("Export Session…", "row.export");
            menu->append("Export a Sanitized Copy…", "row.sanitized");
            menu->append("Import a Session Into This Project…", "row.import");
            menu->append("Delete Session", "row.delete");
            auto actions = Gio::SimpleActionGroup::create();
            const std::string id = item.id, named = item.title, folder = item.workspace;
            actions->add_action("delete", [this, id] { Glib::signal_idle().connect_once([this, id] { controller_.delete_session(id); }); });
            const bool automatic = item.automatic_compaction;
            actions->add_action_bool("autocompact", [this, id, automatic] {
                Glib::signal_idle().connect_once([this, id, automatic] { controller_.set_automatic_compaction(id, !automatic); });
            }, automatic);
            actions->add_action("compact", [this, id] { Glib::signal_idle().connect_once([this, id] { controller_.select(id); controller_.compact(); }); });
            actions->add_action("rename", [this, id] { Glib::signal_idle().connect_once([this, id] { controller_.select(id); rename_session(); }); });
            actions->add_action("export", [this, id, named] { choose_export(id, named, false); });
            actions->add_action("sanitized", [this, id, named] { choose_export(id, named, true); });
            actions->add_action("import", [this, folder] { choose_import(folder); });
            row->insert_action_group("row", actions);
            auto* popover = Gtk::make_managed<Gtk::PopoverMenu>(menu);
            popover->set_parent(*row);
            popover->set_has_arrow(false);
            auto click = Gtk::GestureClick::create();
            click->set_button(GDK_BUTTON_SECONDARY);
            click->signal_pressed().connect([popover](int, double x, double y) {
                popover->set_pointing_to(Gdk::Rectangle(static_cast<int>(x), static_cast<int>(y), 1, 1));
                popover->popup();
            });
            row->add_controller(click);
            row->signal_destroy().connect([popover] { popover->unparent(); });
            if (center_ == "code" && item.id == controller_.selection) sidebar_.select_row(*row);
        }
    }
    unreadable_row(unreadable, "/unreadable", controller_.sessions_folder());
    // Chats: talking to the model without a project.
    group_header("CHATS", "New chat", "/chats", [this] {
        controller_.new_chat();
        show_center("chat");
    });
    for (const ChatConversation& chat : controller_.chats()) {
        auto* row = item_row(chat.title, "chat:" + chat.id, chat_mark(chat));
        // Right-click: delete the chat.
        auto menu = Gio::Menu::create();
        menu->append("Delete Chat", "chatrow.delete");
        auto actions = Gio::SimpleActionGroup::create();
        const std::string id = chat.id;
        actions->add_action("delete", [this, id] { Glib::signal_idle().connect_once([this, id] { controller_.delete_chat(id); }); });
        row->insert_action_group("chatrow", actions);
        auto* popover = Gtk::make_managed<Gtk::PopoverMenu>(menu);
        popover->set_parent(*row);
        popover->set_has_arrow(false);
        auto click = Gtk::GestureClick::create();
        click->set_button(GDK_BUTTON_SECONDARY);
        click->signal_pressed().connect([popover](int, double x, double y) {
            popover->set_pointing_to(Gdk::Rectangle(static_cast<int>(x), static_cast<int>(y), 1, 1));
            popover->popup();
        });
        row->add_controller(click);
        row->signal_destroy().connect([popover] { popover->unparent(); });
        if (center_ == "chat" && chat.id == controller_.chat_selection) sidebar_.select_row(*row);
    }
    unreadable_row(unreadable_chats, "/unreadable-chats", controller_.chats_folder());
    updating_ = was;
}

bool MainWindow::has_review_cached(const Session& item) {
    // Worked out off the main thread and kept per session; the sidebar redraws when an answer arrives.
    return controller_.review_known(item).value_or(false);
}

Gtk::Widget* MainWindow::activity_widget(const Activity& activity) {
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    if (activity.state == "running") {
        auto* spinner = Gtk::make_managed<Gtk::Spinner>();
        spinner->start();
        row->append(*spinner);
    } else {
        // Set by icon name: Gtk::Image's string constructor takes a file path.
        auto* icon = Gtk::make_managed<Gtk::Image>();
        // A repeat Mason skipped is not a failure: it shows the repeat glyph, not the error mark.
        const bool skipped = activity.state == "skipped";
        icon->set_from_icon_name(activity.state == "completed" ? "emblem-ok-symbolic" : activity.state == "denied" ? "action-unavailable-symbolic" : skipped ? "view-refresh-symbolic" : "dialog-error-symbolic");
        icon->add_css_class(activity.state == "completed" ? "success" : activity.state == "denied" || skipped ? "warning" : "error");
        if (skipped) icon->set_tooltip_text("Skipped: the model asked for this exact call three times in a row");
        row->append(*icon);
    }
    auto* name = Gtk::make_managed<Gtk::Label>();
    name->set_markup("<b>" + escape(label_of(activity.tool)) + "</b>");
    auto* subject = dim_label(replace_all(activity.subject, "\n", " ") + (activity.state == "denied" ? "  · " + (activity.rule.empty() ? "declined" : activity.rule) : activity.state == "skipped" ? "  · Skipped · repeated" : ""));
    subject->set_wrap(false);
    subject->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
    subject->set_hexpand(true);
    row->append(*name);
    row->append(*subject);
    if (activity.state == "running") return row;
    auto* expander = Gtk::make_managed<Gtk::Expander>();
    expander->set_label_widget(*row);
    auto* result = text_label(activity.result.empty() ? "No output." : utf8_prefix(activity.result, 6000));
    result->add_css_class("monospace");
    result->add_css_class("code-block");
    result->add_css_class("caption");
    expander->set_child(*result);
    return expander;
}

Gtk::Widget* MainWindow::answer_widget(const std::string& text) { return answer_view(text); }

void MainWindow::start_a_design() {
    // design-live.md §6 (board L): a small panel over the message box; the message box is "Describe it".
    design_start_choices_ = design::StartChoices{};
    design_start_open_ = true;
    refresh_start_panel();
    auto buffer = draft_.get_buffer();
    if (trim(buffer->get_text()) == trim(design::kStartDraft)) buffer->set_text("");
    refresh_composer();
    draft_.grab_focus();
}

/// A turn that can't be laid out: what was asked and what came back, as they were written. The rest of the conversation
/// is shown as usual (docs/design/review-fixes.md §10).
static Gtk::Widget* plain_turn(const Turn& turn) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    box->add_css_class("turn");
    auto* request = text_label(turn.request);
    request->add_css_class("request-bubble");
    request->set_halign(Gtk::Align::END);
    box->append(*request);
    if (!trim(turn.answer).empty()) box->append(*undrawn_block("Text", turn.answer, "markdown"));
    return box;
}

Gtk::Widget* MainWindow::turn_widget(const Turn& turn, const std::vector<Activity>& activities, LiveView* live_view, bool* has_card) {
    const bool live = live_view != nullptr;
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    box->add_css_class("turn");
    // The request: a bubble at the right, at most 80% of the thread.
    auto* request = text_label(turn.request);
    request->add_css_class("request-bubble");
    request->set_halign(Gtk::Align::END);
    request->set_max_width_chars(60);
    request->set_xalign(0);
    if (live) {
        box->append(*request);
    } else {
        auto* asked = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
        asked->set_halign(Gtk::Align::END);
        asked->append(*request);
        asked->append(*request_actions(turn));
        box->append(*asked);
    }
    // Messages sent to steer the request while it ran, each its own bubble under the request (agent-loop.md §7).
    for (const std::string& steered : turn.steering) {
        auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        column->set_halign(Gtk::Align::END);
        auto* caption = Gtk::make_managed<Gtk::Label>("Steered while working");
        caption->add_css_class("caption");
        caption->add_css_class("dim-label");
        caption->set_halign(Gtk::Align::END);
        auto* bubble = text_label(steered);
        bubble->add_css_class("request-bubble");
        bubble->set_halign(Gtk::Align::END);
        bubble->set_max_width_chars(60);
        bubble->set_xalign(0);
        column->append(*caption);
        column->append(*bubble);
        box->append(*column);
    }
    if (!live) {
        // Right-click a request to start again from before it.
        auto menu = Gio::Menu::create();
        menu->append("Fork From Before This Request", "turn.fork");
        menu->append("Fork and Put the Files Back as They Were", "turn.restore");
        auto actions = Gio::SimpleActionGroup::create();
        const std::string id = turn.id;
        actions->add_action("fork", [this, id] { Glib::signal_idle().connect_once([this, id] { controller_.fork_session(id, false); }); });
        actions->add_action("restore", [this, id] { Glib::signal_idle().connect_once([this, id] { controller_.fork_session(id, true); }); });
        request->insert_action_group("turn", actions);
        auto* popover = Gtk::make_managed<Gtk::PopoverMenu>(menu);
        popover->set_parent(*request);
        popover->set_has_arrow(false);
        auto click = Gtk::GestureClick::create();
        click->set_button(GDK_BUTTON_SECONDARY);
        click->signal_pressed().connect([popover](int, double x, double y) {
            popover->set_pointing_to(Gdk::Rectangle(static_cast<int>(x), static_cast<int>(y), 1, 1));
            popover->popup();
        });
        request->add_controller(click);
        // The box may already have let go of the menu (and its wrapper) by now, so only a menu still attached is released.
        g_signal_connect(request->gobj(), "destroy", G_CALLBACK(+[](GtkWidget* owner, gpointer) {
            for (GtkWidget* child = gtk_widget_get_first_child(owner); child;) {
                GtkWidget* next = gtk_widget_get_next_sibling(child);
                if (GTK_IS_POPOVER(child)) gtk_widget_unparent(child);
                child = next;
            }
        }), nullptr);
    }
    // While it runs, every item is open under the request, with the one activity line beneath; once done they fold
    // into the "Worked …" line above the answer (docs/design/live-runs.md).
    if (live) {
        box->append(live_view->widget());
        return box;
    }
    if (!activities.empty() || !turn.notes.empty()) box->append(*worked_line(turn, activities, false));
    // The thinking that led to the reply stays in the conversation above it, folded (docs/design/run-fixes.md §1):
    // "Thought for 12s", or "Thought" when its time was not kept. Its header opens it.
    for (const TurnNote& note : turn.notes) {
        if (note.kind != "thinking" || note.at < turn.first_activity + activities.size() || trim(note.text).empty()) continue;
        auto* thought = Gtk::make_managed<Gtk::Expander>();
        live::Item shown;
        shown.kind = live::ItemKind::Thinking;
        shown.state = "completed";
        shown.replayed = true;
        shown.ended = live::Clock::now();
        shown.started = shown.ended - std::chrono::seconds(note.seconds);
        auto* header = Gtk::make_managed<Gtk::Label>(live::thinking_header(shown, shown.ended));
        header->add_css_class("dim-label");
        thought->set_label_widget(*header);
        auto* words = Gtk::make_managed<Gtk::Label>(trim(note.text));
        words->set_xalign(0);
        wrap_text(*words);
        words->set_selectable(true);
        words->add_css_class("dim-label");
        thought->set_child(*words);
        thought->set_expanded(live::kThinkingStartsOpen);
        thought->add_css_class("thinking-row");
        gtk_accessible_update_property(GTK_ACCESSIBLE(thought->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Thought. Fold or show the thinking", -1);
        box->append(*thought);
    }
    if (!turn.answer.empty()) {
        auto* answer = answer_widget(turn.answer);
        answer->add_css_class("answer");
        box->append(*answer);
    }
    if (Gtk::Widget* files = reply_files(turn)) box->append(*files);
    // The changes card, only when the run changed files (docs/design/asks.md §3).
    // A run that drew frames or made a design system ends with its card; Ready to review follows when it changed files.
    Gtk::Widget* drawn = design_cards(turn);
    if (drawn) box->append(*drawn);
    if (Gtk::Widget* card = changes_card(turn, activities, drawn != nullptr)) {
        box->append(*card);
        const Session* session = controller_.session();
        if (has_card && session && !session->turns.empty() && session->turns.back().id == turn.id) *has_card = true;
    }
    return box;
}

Gtk::Widget* MainWindow::approval_widget(const ApprovalRequest& request) {
    if (request.tool == "request_app_access" && !request.choices.empty()) return app_access_card(request);
    if (!request.choices.empty()) {
        // The sandbox question: what happened in one line, then one button per choice (docs/design/harness-speed.md §6).
        auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
        card->add_css_class("approval-card");
        card->set_margin_start(16);
        card->set_margin_end(16);
        card->set_margin_top(8);
        card->set_margin_bottom(4);
        auto* top = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 14);
        top->append(*pose_picture(pose::approval, 28, "waiting for your decision"));
        auto* heading = Gtk::make_managed<Gtk::Label>(visible::text(request.title));
        heading->set_xalign(0);
        heading->set_hexpand(true);
        heading->set_wrap(true);
        heading->add_css_class("heading");
        top->append(*heading);
        card->append(*top);
        if (!request.detail.empty()) card->append(*text_label(visible::text(visible::part(request.detail, 1200))));
        auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        const auto counts = answers_count(*card);
        for (size_t i = 0; i < request.choices.size(); i++) {
            auto* button = Gtk::make_managed<Gtk::Button>(request.choices[i]);
            if (i == 0) button->add_css_class("suggested-action");
            button->signal_clicked().connect([this, i, counts] { if (counts()) controller_.answer_choice(i); });
            buttons->append(*button);
        }
        card->append(*buttons);
        return card;
    }
    const std::string tool = label_of(request.tool);
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
    card->add_css_class("approval-card");
    // small-model-harness.md §4: the card is no wider than the message box under it (the same clamp and margins).
    GtkWidget* clamp = adw_clamp_new();
    const int widest = adw_clamp_get_maximum_size(ADW_CLAMP(composer_clamp_));
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), widest);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), widest);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(card->gobj()));
    Gtk::Widget* outer = Glib::wrap(clamp);
    outer->set_margin_start(24);
    outer->set_margin_end(24);
    outer->set_margin_top(8);
    outer->set_margin_bottom(4);
    const bool command = saved_rules::is_command(request.tool);
    auto* heading = Gtk::make_managed<Gtk::Label>(request.heading.empty() ? "Review " + tool : request.heading);
    heading->set_xalign(0);
    heading->set_hexpand(true);
    heading->set_wrap(true);
    heading->add_css_class("heading");
    auto* top = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 14);
    top->append(*pose_picture(pose::approval, 28, "waiting for your decision"));
    top->append(*heading);
    card->append(*top);
    if (command) {
        // The command as the model wrote it; the shell and the folder on one small line under it; anything more (why it
        // steps outside the sandbox) below.
        card->append(*command_box(request.title));
        const size_t first_break = request.detail.find('\n');
        if (!request.detail.empty()) {
            auto* where = dim_label(visible::text(request.detail.substr(0, first_break)));
            where->add_css_class("caption");
            where->set_xalign(0);
            where->set_wrap(true);
            card->append(*where);
        }
        if (first_break != std::string::npos && !trim(request.detail.substr(first_break)).empty()) {
            auto* more = text_label(visible::text(visible::part(trim(request.detail.substr(first_break)), 1200)));
            more->add_css_class("caption");
            card->append(*more);
        }
    } else {
    auto* title = text_label(visible::text(visible::part(request.title, 1200)));
    title->add_css_class("monospace");
    card->append(*title);
    }
    if (!command && !request.detail.empty()) {
        auto* lines = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        std::vector<std::string> detail = split(replace_all(visible::text(request.detail), "\r\n", "\n"), '\n');
        if (saved_rules::is_edit(request.tool)) {
            detail = edits::cut(std::move(detail), 200);
        } else if (detail.size() > 200) {
            const size_t more = detail.size() - 200;
            detail.resize(200);
            detail.push_back("… " + std::to_string(more) + (more == 1 ? " more line" : " more lines"));
        }
        for (size_t i = 0; i < detail.size(); i++) {
            auto* line = text_label(detail[i].empty() ? " " : detail[i]);
            line->add_css_class("monospace");
            line->add_css_class("caption");
            line->add_css_class(starts_with(detail[i], "+") ? "diff-added" : starts_with(detail[i], "-") ? "diff-removed" : "dim-label");
            lines->append(*line);
        }
        auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
        scroll->set_child(*lines);
        scroll->set_max_content_height(180);
        scroll->set_propagate_natural_height(true);
        card->append(*scroll);
    }
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    auto* allow = Gtk::make_managed<Gtk::Button>("Allow Once");
    allow->add_css_class("suggested-action");
    const auto counts = answers_count(*card);
    allow->signal_clicked().connect([this, counts] { if (counts()) controller_.answer(true); });
    Gtk::Widget* always = always_allow(request, [this](const std::string& typed) { controller_.allow_always(typed); });
    auto* spacer = Gtk::make_managed<Gtk::Box>();
    spacer->set_hexpand(true);
    auto* decline = Gtk::make_managed<Gtk::Button>("Decline");
    decline->signal_clicked().connect([this, counts] { if (counts()) controller_.answer(false); });
    buttons->append(*allow);
    // A command's ask (docs/design/access.md, board B): this command and every later one in the session, in memory only.
    if (command) {
        auto* session_wide = Gtk::make_managed<Gtk::Button>(access_tools::kAllowAllCommands);
        session_wide->signal_clicked().connect([this, counts] { if (counts()) controller_.allow_commands_this_session(); });
        buttons->append(*session_wide);
    }
    if (always) buttons->append(*always);
    buttons->append(*spacer);
    buttons->append(*decline);
    card->append(*buttons);
    return outer;
}

Gtk::Widget* MainWindow::background_approval_widget(const BackgroundTask& task, const TaskStatus& status, bool in_view) {
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    card->add_css_class("approval-card");
    card->set_margin_start(16);
    card->set_margin_end(16);
    card->set_margin_top(8);
    card->set_margin_bottom(4);
    const TaskApproval& asked = *status.approval;
    auto* heading = Gtk::make_managed<Gtk::Label>(in_view ? "Review " + label_of(asked.tool) : "Approval for " + task.title() + " · Review " + label_of(asked.tool));
    heading->set_xalign(0);
    heading->set_wrap(true);
    heading->add_css_class("heading");
    card->append(*heading);
    if (saved_rules::is_command(asked.tool) && asked.choices.empty()) {
        card->append(*command_box(asked.title));
    } else {
        auto* title = text_label(visible::text(visible::part(asked.title, 600)));
        title->add_css_class("monospace");
        card->append(*title);
    }
    if (!asked.detail.empty()) {
        auto* detail = dim_label(visible::text(visible::part(asked.detail, 600)));
        detail->set_wrap(true);
        detail->set_xalign(0);
        detail->add_css_class("caption");
        card->append(*detail);
    }
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    const auto counts = answers_count(*card);
    const std::string id = task.id, request = asked.id;
    if (!asked.choices.empty()) {
        // The sandbox question: one button per answer, as in the foreground; the last is the no.
        for (size_t i = 0; i < asked.choices.size(); i++) {
            auto* choice = Gtk::make_managed<Gtk::Button>(asked.choices[i]);
            if (i == 0) choice->add_css_class("suggested-action");
            const bool yes = i + 1 < asked.choices.size();
            const int picked = static_cast<int>(i);
            choice->signal_clicked().connect([this, id, request, yes, picked, counts] {
                if (counts()) Glib::signal_idle().connect_once([this, id, request, yes, picked] { controller_.background_answer(id, request, yes, picked); });
            });
            buttons->append(*choice);
        }
    } else {
        auto* allow = Gtk::make_managed<Gtk::Button>("Allow");
        allow->add_css_class("suggested-action");
        allow->signal_clicked().connect([this, id, request, counts] { if (counts()) Glib::signal_idle().connect_once([this, id, request] { controller_.background_answer(id, request, true); }); });
        auto* deny = Gtk::make_managed<Gtk::Button>("Deny");
        deny->signal_clicked().connect([this, id, request, counts] { if (counts()) Glib::signal_idle().connect_once([this, id, request] { controller_.background_answer(id, request, false); }); });
        buttons->append(*allow);
        buttons->append(*deny);
    }
    if (!in_view) {
        auto* go = Gtk::make_managed<Gtk::Button>("Go to it");
        go->signal_clicked().connect([this, id] { Glib::signal_idle().connect_once([this, id] { controller_.open_background(id); }); });
        buttons->append(*go);
    }
    card->append(*buttons);
    return card;
}

void MainWindow::refresh_transcript() {
    const Session* session = controller_.session();
    // A session with no requests yet is the new-session screen: the pose, the question, the box and suggestions.
    const bool fresh = session && session->turns.empty() && !(controller_.running && session->id == controller_.running_session);
    if ((fresh ? 1 : 0) != new_screen_ || !session) {
        new_screen_ = fresh ? 1 : 0;
        for (Gtk::Widget* part : std::initializer_list<Gtk::Widget*>{&new_top_, &new_hero_, &new_suggestions_, &new_bottom_}) part->set_visible(fresh);
        thread_overlay_.set_visible(!fresh);
        session_header_.set_visible(!fresh);
        project_chip_.set_visible(fresh);
        if (fresh) composer_card_->add_css_class("composer-hero");
        else composer_card_->remove_css_class("composer-hero");
    }
    if (fresh) {
        const std::string project = fs::path(session->listed_under()).filename().string();
        new_title_.set_text("What should we build in " + project + "?");
        project_chip_.set_label(project);
        // Three suggestions that name a real file of this project.
        const std::vector<std::string> suggestions = starter_suggestions(session->workspace);
        const std::string shown = join(suggestions, "|");
        if (shown != suggestions_shown_) {
            suggestions_shown_ = shown;
            clear(new_suggestions_);
            for (const std::string& text : suggestions) {
                auto* chip = Gtk::make_managed<Gtk::Button>(text);
                chip->add_css_class("suggestion-chip");
                chip->signal_clicked().connect([this, text] {
                    draft_.get_buffer()->set_text(text);
                    draft_.grab_focus();
                });
                new_suggestions_.append(*chip);
            }
            // A way into a new design (docs/design/run-fixes.md §6).
            auto* design_chip = Gtk::make_managed<Gtk::Button>(design::kStartLabel);
            design_chip->add_css_class("suggestion-chip");
            design_chip->set_tooltip_text("Ask Mason to design a page, a screen, an app or a logo");
            design_chip->signal_clicked().connect([this] { start_a_design(); });
            new_suggestions_.append(*design_chip);
        }
    }
    if (!session) {
        clear(turns_);
        clear(thread_tail_);
        clear(approval_slot_);
        turn_views_.clear();
        thread_session_.clear();
        tail_shown_.clear();
        approval_shown_.clear();
        return;
    }
    // A different session starts again from the bottom; the same one keeps every turn's widgets and updates only the
    // turns that changed (docs/design/live-runs.md: never clear and rebuild the thread).
    if (session->id != thread_session_) {
        thread_session_ = session->id;
        clear(turns_);
        turn_views_.clear();
        tail_shown_.clear();
        pinned_ = true;
        Glib::signal_idle().connect_once([this] {
            scroll_to_latest();
            // The keyboard belongs in the request box, not on the first line of the conversation.
            if (!controller_.approval_here() && !notes_open() && adw_view_stack_get_visible_child(stack_) == GTK_WIDGET(session_stack_.gobj())) draft_.grab_focus();
        });
    }
    const bool running_here = controller_.running && session->id == controller_.running_session;
    std::string shared;
    // What every finished turn's result card reads besides the turn: the decisions, how changes land and the ending.
    showing_key_ = showing_now();
    shared = session->changes_mode + "|" + std::to_string(session->decisions.size()) + "|" + showing_key_ + "|" +
             (controller_.running ? "R" : "-");
    for (const FileDecision& decision : session->decisions) shared += decision.path + decision.state[0];
    if (session->ending) shared += "|end:" + session->ending->code + ":" + std::to_string(session->ending->kept);
    size_t kept = 0;
    for (size_t i = 0; i < session->turns.size(); i++) {
        const Turn& turn = session->turns[i];
        const bool last = i + 1 == session->turns.size();
        const bool live = running_here && last && !controller_.live_turn_id.empty();
        std::vector<Activity> activities;
        if (!live) {
            const size_t start = turn.first_activity;
            const size_t end = last ? session->activities.size() : session->turns[i + 1].first_activity;
            if (start <= end && end <= session->activities.size()) activities.assign(session->activities.begin() + static_cast<std::ptrdiff_t>(start), session->activities.begin() + static_cast<std::ptrdiff_t>(end));
        }
        // A live turn is drawn again only when a steering message joined it, so its bubble shows under the request.
        std::string print = live ? "live|" + std::to_string(turn.steering.size()) : "done|" + shared;
        if (!live) {
            print += std::string(turn.undone ? "u" : "-") + std::to_string(turn.changes.size() + turn.design.size()) + "|" + std::to_string(turn.answer.size()) + "|" +
                     std::to_string(turn.notes.size()) + "|" + (worked_open_.count(turn.id) ? "o" + steps_print(turn) : "-") + (last ? "L" + std::string(controller_.running ? "r" : "") + session->state : "");
            for (const Activity& activity : activities) print += activity.id.substr(0, 8) + activity.state[0] + std::to_string(activity.result.size()) + ",";
        }
        if (kept < turn_views_.size() && turn_views_[kept].id == turn.id && turn_views_[kept].print == print) {
            kept++;
            continue;
        }
        // From the first turn that differs, its widget is made again and put in the same place.
        TurnView view;
        view.id = turn.id;
        view.print = print;
        if (live) {
            view.live = std::make_unique<LiveView>(true);
            view.live->on_search_settings([this] { open_settings(); });
            view.live->on_frame_rows([this](const std::string& path) { return design_thumbnail(path); }, [this](const std::string& path) { open_design(path); });
        }
        try {
            view.widget = turn_widget(turn, activities, view.live.get(), &view.has_card);
        } catch (const std::exception&) {
            view.live.reset();
            view.widget = plain_turn(turn);
        }
        if (view.live) view.live->update(controller_.live);
        if (kept < turn_views_.size() && turn_views_[kept].id == turn.id) {
            turns_.insert_child_after(*view.widget, *turn_views_[kept].widget);
            turns_.remove(*turn_views_[kept].widget);
            turn_views_[kept] = std::move(view);
        } else {
            // Turns that are gone or out of order are removed from here on.
            while (turn_views_.size() > kept) {
                turns_.remove(*turn_views_.back().widget);
                turn_views_.pop_back();
            }
            turns_.append(*view.widget);
            turn_views_.push_back(std::move(view));
        }
        kept++;
    }
    while (turn_views_.size() > kept) {
        turns_.remove(*turn_views_.back().widget);
        turn_views_.pop_back();
    }
    const bool last_card = !turn_views_.empty() && turn_views_.back().has_card;
    // After the turns: how the run ended when there is no result card, a suggested note, or compaction running.
    const std::optional<EndingStyle> look = session->ending ? ending_style(session->ending->code) : std::nullopt;
    const bool compacting = running_here && controller_.live_turn_id.empty();
    const std::string tail = std::string(controller_.running ? "r" : "-") + (last_card ? "c" : "-") + (compacting ? "k" : "-") + session->state + "|" + session->detail + "|" +
                             (session->ending ? session->ending->code : "") + "|" + session->suggested_note + (notes_.size() >= project_notes::kLimit ? "full" : "") + std::to_string(session->turns.size()) +
                             "|" + (running_here ? join(controller_.waiting_steers.messages(), "\x1f") : "");
    if (tail != tail_shown_) {
        tail_shown_ = tail;
        clear(thread_tail_);
        if (!controller_.running && !last_card && look && has_end_card(session->ending->code) && !session->turns.empty()) {
            thread_tail_.append(*ending_card(*session, *look, [this] { open_panel("changes"); }, [this] { Glib::signal_idle().connect_once([this] { controller_.send(Agent::kContinue); }); }));
        } else if (!controller_.running && !last_card && !session->turns.empty() && session->state == "Failed" && !session->detail.empty()) {
            thread_tail_.append(*dim_label(session->detail));
        } else if (const std::string note = finished_note(*session); !controller_.running && !note.empty()) {
            thread_tail_.append(*dim_label(note));
        }
        // A note Mason suggested with this answer, until the user keeps, edits or dismisses it.
        if (!controller_.running && !session->suggested_note.empty() && !session->turns.empty()) thread_tail_.append(*suggestion_widget(session->suggested_note));
        // A message sent during the run shows at once as the user's bubble, with "Mason reads this at its next step"
        // under it until the model is given it (docs/design/run-fixes.md §2).
        if (running_here) {
            for (const std::string& waiting : controller_.waiting_steers.messages()) {
                auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
                column->set_halign(Gtk::Align::END);
                column->set_margin_bottom(8);
                auto* bubble = text_label(waiting);
                bubble->add_css_class("request-bubble");
                bubble->set_halign(Gtk::Align::END);
                bubble->set_max_width_chars(60);
                bubble->set_xalign(0);
                auto* caption = Gtk::make_managed<Gtk::Label>(live::kSteerCaption);
                caption->add_css_class("caption");
                caption->add_css_class("dim-label");
                caption->set_halign(Gtk::Align::END);
                column->append(*bubble);
                column->append(*caption);
                thread_tail_.append(*column);
            }
        }
        if (compacting) {
            auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            row->add_css_class("activity-line");
            auto* spinner = Gtk::make_managed<Gtk::Spinner>();
            spinner->start();
            row->append(*spinner);
            row->append(*dim_label("Compacting the conversation"));
            thread_tail_.append(*row);
        }
    }
    // What the running request asks shows in its own session only (docs/design/review-fixes.md §5).
    std::string asking;
    const ApprovalRequest* request = controller_.approval_here();
    if (request) asking = std::to_string(request->number) + (controller_.image_ask() ? image_card_print(controller_) : "");
    for (const auto& item : controller_.background_waiting) asking += "|bg:" + item.second.approval->id;
    if (asking != approval_shown_) {
        approval_shown_ = asking;
        clear(approval_slot_);
        if (request) approval_slot_.append(controller_.image_ask() ? *image_card(controller_, *request) : *approval_widget(*request));
        // A background run that needs an OK shows here too, named for the run when another session is in view.
        size_t shown = 0;
        for (const auto& [task, status] : controller_.background_waiting) {
            if (++shown > 2) break;
            approval_slot_.append(*background_approval_widget(task, status, status.session == session->id));
        }
    }
}

LiveView* MainWindow::live_view() {
    for (TurnView& view : turn_views_) {
        if (view.live) return view.live.get();
    }
    return nullptr;
}

void MainWindow::live_frame() {
    if (LiveView* view = live_view(); view && controller_.running) view->update(controller_.live);
    chat_.live_frame();
}

void MainWindow::live_tick() {
    if (LiveView* view = live_view(); view && controller_.running) view->tick(controller_.live);
    chat_.live_tick();
}

bool MainWindow::near_bottom() {
    const auto adjustment = transcript_scroll_.get_vadjustment();
    return adjustment->get_value() + adjustment->get_page_size() >= adjustment->get_upper() - 40;
}

void MainWindow::scroll_to_latest() {
    const auto adjustment = transcript_scroll_.get_vadjustment();
    scrolling_ = true;
    adjustment->set_value(adjustment->get_upper() - adjustment->get_page_size());
    scrolling_ = false;
    pinned_ = true;
    jump_.set_visible(false);
}

void MainWindow::choose_images() {
    auto dialog = Gtk::FileDialog::create();
    dialog->set_title("Attach images");
    auto filter = Gtk::FileFilter::create();
    filter->set_name("Images");
    for (const char* type : {"image/png", "image/jpeg", "image/gif", "image/webp"}) filter->add_mime_type(type);
    auto filters = Gio::ListStore<Gtk::FileFilter>::create();
    filters->append(filter);
    dialog->set_filters(filters);
    dialog->set_default_filter(filter);
    auto done = [this, dialog](const Glib::RefPtr<Gio::AsyncResult>& result) {
        try {
            for (const Glib::RefPtr<Gio::File>& file : dialog->open_multiple_finish(result)) controller_.attach_image(file->get_path());
        } catch (const Glib::Error&) {
            // The dialog was closed without a choice.
        }
        refresh_composer();
    };
    dialog->open_multiple(*Glib::wrap(GTK_WINDOW(window_)), done);
}

void MainWindow::show_draft() {
    const std::string& box = controller_.box();
    // What was typed while no session was open goes in the first one that opens.
    if (box_shown_.empty()) controller_.drafts.move(box_shown_, box);
    const std::string& typed = controller_.draft().text;
    if (box == box_shown_ && typed == draft_.get_buffer()->get_text().raw()) return;
    showing_draft_ = true;
    show_typed(draft_, typed, box == box_shown_);
    showing_draft_ = false;
    box_shown_ = box;
    mention_items_.clear();
    if (mention_popover_.get_visible()) mention_popover_.popdown();
}

void MainWindow::clear_draft(const std::string& box) {
    controller_.drafts[box].text.clear();
    refresh_composer();
}

void MainWindow::refresh_composer() {
    show_draft();
    {
        const auto& attached = controller_.draft().pictures;
        const size_t pictures = attached.size();
        images_pill_.set_visible(pictures > 0);
        if (pictures > 0) {
            std::vector<std::string> names;
            for (const auto& image : attached) names.push_back(image.first);
            images_pill_.set_label("🖼 " + join(names, ", ") + "  ✕");
        }
    }
    const Session* session = controller_.session();
    const bool was_updating = updating_;
    updating_ = true;
    // The context the latest request used, against the model's window when a run reported it: "16k / 32k".
    if (controller_.running && controller_.live_progress.window > 0) context_window_ = controller_.live_progress.window;
    int used = session ? (controller_.running && controller_.live_progress.prompt_tokens > 0 ? controller_.live_progress.prompt_tokens : session->prompt_tokens) : 0;
    // small-model-harness.md §6: the last prompt the model accepted, never more than the window.
    if (context_window_ > 0) used = std::min(used, context_window_);
    context_count_.set_text(used <= 0 ? "" : context_window_ > 0 ? compact_tokens(used) + " / " + compact_tokens(context_window_) : compact_tokens(used));
    context_count_.set_visible(used > 0 && !changes_toggle_.get_active());
    rewind_hint_.set_visible(session && !session->turns.empty() && !controller_.running && !changes_toggle_.get_active() && draft_.get_buffer()->get_char_count() == 0);
    // "Shift+Tab to switch" gives way to "Esc Esc to rewind", and hides beside the review panel or in a narrow box.
    access_hint_wanted_ = session && !controller_.running && !rewind_hint_.get_visible() && !changes_toggle_.get_active();
    update_access_hint();
    context_count_.set_tooltip_text(used > 0 ? "Context: " + std::to_string(used) + " tokens" + (context_window_ > 0 ? " of " + std::to_string(context_window_) : std::string()) : "");
    updating_ = was_updating;
    refresh_access();
    refresh_tools(false);
    refresh_asks();
    refresh_references();
    const bool has_text = !trim(draft_.get_buffer()->get_text()).empty();
    const bool here = controller_.running_here();
    const bool can_follow_up = has_text && !controller_.approval_here();
    // Line comments waiting to go with the next message: a pill, and the list with a way to drop each.
    std::string print;
    if (session) {
        for (const ReviewComment& item : session->comments) print += item.id + "|";
    }
    if (print != comments_shown_) {
        comments_shown_ = print;
        clear(comments_list_);
        const size_t count = session ? session->comments.size() : 0;
        comments_pill_.set_visible(count > 0);
        comments_pill_.set_label(std::to_string(count) + (count == 1 ? " comment attached" : " comments attached"));
        // Comments on design frames read "2 comments · home.html ×"; the × drops them, and with them the pins.
        const std::vector<ReviewComment> on_frames = session ? design::comments(*session) : std::vector<ReviewComment>{};
        const bool all_design = count > 0 && on_frames.size() == count;
        design_chip_clear_.set_visible(all_design);
        if (all_design) {
            std::string chip = design::chip(on_frames);
            if (chip.size() > 3 && chip.compare(chip.size() - 3, 3, " ×") == 0) chip.erase(chip.size() - 3);
            comments_pill_.set_label(chip);
        }
        design_shown_.clear();
        if (changes_toggle_.get_active() && panel_ == "design") Glib::signal_idle().connect_once([this] { refresh_design(); });
        if (session) {
            for (const ReviewComment& item : session->comments) {
                auto* chip = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
                chip->add_css_class("comment-chip");
                auto* where = Gtk::make_managed<Gtk::Label>();
                where->set_markup("<b>" + escape(review::location(item)) + "</b>  " + escape(item.note));
                where->set_xalign(0);
                where->set_hexpand(true);
                where->set_max_width_chars(48);
                where->set_ellipsize(Pango::EllipsizeMode::END);
                auto* drop = Gtk::make_managed<Gtk::Button>();
                drop->set_icon_name("window-close-symbolic");
                drop->add_css_class("flat");
                drop->set_tooltip_text("Remove this comment");
                gtk_accessible_update_property(GTK_ACCESSIBLE(drop->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Remove the comment on " + review::location(item)).c_str(), -1);
                drop->signal_clicked().connect([this, id = item.id] { Glib::signal_idle().connect_once([this, id] { controller_.remove_comment(id); }); });
                chip->append(*where);
                chip->append(*drop);
                comments_list_.append(*chip);
            }
        }
    }
    const bool has_comments = session && !session->comments.empty();
    // While design comments wait: "Add anything else, or send the comments".
    if (composer_placeholder_) {
        const bool design_chips = session && !design::comments(*session).empty();
        composer_placeholder_->set_ellipsize(Pango::EllipsizeMode::END);
        if (design_start_open_) composer_placeholder_->set_text(design::kDescribePlaceholder);
        else if (design_chips) composer_placeholder_->set_text(design::kChipPlaceholder);
        else if (composer_placeholder_->get_text() == design::kChipPlaceholder || composer_placeholder_->get_text() == design::kDescribePlaceholder)
            composer_placeholder_->set_text(composer_card_ && composer_card_->has_css_class("composer-compact") ? "Ask for a change…" : "Ask for a change, or ask about the project");
    }
    // The box stops, steers and queues for the request of its own session only. In another one it sends, which says where
    // Mason is at work and keeps the text (docs/design/review-fixes.md §25).
    stop_.set_visible(here);
    send_.set_visible(!here);
    // No model to answer: the draft is kept and Send waits (docs/design/small-model-harness.md §7).
    const bool away = !controller_.elsewhere.empty();
    send_.set_sensitive((has_text || has_comments) && !gate_.blocks() && !away);
    send_.set_tooltip_text(away ? controller_.elsewhere : gate_.blocks() ? gate_.text() : "Send (Enter)");
    // A background run does not wait for the one here, so it can start while one runs.
    background_.set_sensitive(has_text && controller_.endpoint.has_value());
    queue_.set_visible(here);
    steer_.set_visible(here);
    queue_.set_sensitive(can_follow_up);
    steer_.set_sensitive(can_follow_up);
    waiting_.set_visible(here && controller_.waiting_follow_ups > 0);
    waiting_.set_text(std::to_string(controller_.waiting_follow_ups) + " waiting");
    const size_t queued = session ? session->pending_input.size() : 0;
    run_queued_.set_visible(!controller_.running && queued > 0 && !away);
    run_queued_.set_label("Run " + std::to_string(queued) + " Queued");
}

void MainWindow::choose_export(const std::string& id, const std::string& title, bool sanitize) {
    // The file chooser has no room for words, so what the file will hold is said before it opens.
    const char* heading = sanitize ? "Export a Sanitized Copy" : "Export Session";
    auto about = Gtk::AlertDialog::create(heading);
    about->set_detail(sanitize ? sanitized::kSanitized : sanitized::kWhole);
    about->set_modal(true);
    about->set_buttons({"Cancel", "Choose Where to Save…"});
    about->set_cancel_button(0);
    about->set_default_button(1);
    about->choose(*Glib::wrap(GTK_WINDOW(window_)), [this, about, heading, id, title, sanitize](const Glib::RefPtr<Gio::AsyncResult>& chosen) {
        try {
            if (about->choose_finish(chosen) != 1) return;
        } catch (const Glib::Error&) {
            return;
        }
        auto dialog = Gtk::FileDialog::create();
        dialog->set_title(heading);
        dialog->set_initial_name(replace_all(utf8_prefix(title, 40), "/", "-") + (sanitize ? " (sanitized)" : "") + ".json");
        dialog->save(*Glib::wrap(GTK_WINDOW(window_)), [this, dialog, id, sanitize](const Glib::RefPtr<Gio::AsyncResult>& result) {
            try {
                if (const auto file = dialog->save_finish(result)) controller_.export_session(id, file->get_path(), sanitize);
            } catch (const Glib::Error&) {
                // Cancelled.
            }
        });
    });
}

void MainWindow::choose_import(const std::string& workspace) {
    auto dialog = Gtk::FileDialog::create();
    dialog->set_title("Import a Session");
    dialog->set_accept_label("Import");
    dialog->open(*Glib::wrap(GTK_WINDOW(window_)), [this, dialog, workspace](const Glib::RefPtr<Gio::AsyncResult>& result) {
        try {
            if (const auto file = dialog->open_finish(result)) controller_.import_session(file->get_path(), workspace);
        } catch (const Glib::Error&) {
            // Cancelled.
        }
    });
}

void MainWindow::refresh_plan() {
    const Session* session = controller_.session();
    const std::vector<MilestoneStatus> rows = controller_.milestone_status();
    std::string fingerprint = "plan|" + std::string(controller_.running ? "run|" : "idle|") + controller_.milestone_busy + "|" + observing_ + "|" + (adding_milestone_ ? "adding" : "") + "|" + (session ? session->id : "");
    for (const MilestoneStatus& row : rows) fingerprint += row.item.id + row.state + row.reason + "|";
    if (fingerprint == changes_shown_) return;
    changes_shown_ = fingerprint;
    clear(changes_);
    if (!session) return;
    if (rows.empty() && !adding_milestone_) {
        auto* empty = dim_label("No milestones yet. Break the work into steps. Each names the files it covers and how it is checked: a project workflow, or what you saw yourself. Mason is told the plan with every request.");
        empty->set_wrap(true);
        changes_.append(*empty);
    }
    for (size_t index = 0; index < rows.size(); index++) {
        const MilestoneStatus& row = rows[index];
        const std::string id = row.item.id;
        auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
        card->add_css_class("card");
        card->add_css_class("milestone");
        auto* top = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        auto* title = Gtk::make_managed<Gtk::Label>();
        title->set_markup("<b>" + escape(std::to_string(index + 1) + ". " + row.item.title) + "</b>");
        title->set_xalign(0);
        title->set_hexpand(true);
        title->set_wrap(true);
        auto* state = Gtk::make_managed<Gtk::Label>(row.state);
        state->add_css_class("state-pill");
        state->add_css_class(row.done() ? "state-done" : row.state == "Ready" ? "state-ready" : row.state == "Blocked" ? "state-blocked" : "state-recheck");
        state->set_valign(Gtk::Align::START);
        top->append(*title);
        top->append(*state);
        card->append(*top);
        if (!row.item.decision.empty()) card->append(*text_label(row.item.decision));
        auto* files = dim_label(join(row.item.files, ", "));
        files->add_css_class("monospace");
        files->add_css_class("caption");
        files->set_wrap(true);
        card->append(*files);
        auto* reason = dim_label((row.item.workflow.empty() ? "" : "Workflow " + row.item.workflow + " · ") + split(row.reason, '\n').front());
        reason->add_css_class("caption");
        reason->set_wrap(true);
        card->append(*reason);
        if (observing_ == id) {
            auto* entry = Gtk::make_managed<Gtk::Entry>();
            entry->set_placeholder_text("What did you observe?");
            auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            auto* record = Gtk::make_managed<Gtk::Button>("Record");
            record->add_css_class("suggested-action");
            auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
            auto submit = [this, entry, id] {
                const std::string seen = trim(entry->get_text());
                if (seen.empty()) return;
                observing_.clear();
                Glib::signal_idle().connect_once([this, id, seen] { controller_.check_milestone(id, seen); });
            };
            entry->signal_activate().connect(submit);
            record->signal_clicked().connect(submit);
            cancel->signal_clicked().connect([this] { observing_.clear(); Glib::signal_idle().connect_once([this] { refresh_changes(); }); });
            buttons->append(*record);
            buttons->append(*cancel);
            card->append(*entry);
            card->append(*buttons);
        } else {
            auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            const bool manual = row.item.workflow.empty();
            auto* check = Gtk::make_managed<Gtk::Button>(controller_.milestone_busy == id ? "Checking…" : manual ? "Record What You Saw…" : "Run Check");
            check->set_sensitive(row.state != "Blocked" && controller_.milestone_busy.empty() && !controller_.running);
            check->set_tooltip_text(manual ? "Record what you observed as this milestone's evidence" : "Run the workflow " + row.item.workflow + ". Mason runs it at the Auto level, or when you chose Always Allow for it.");
            check->signal_clicked().connect([this, id, manual] {
                if (manual) { observing_ = id; Glib::signal_idle().connect_once([this] { refresh_changes(); }); }
                else controller_.check_milestone(id, "");
            });
            auto* spacer = Gtk::make_managed<Gtk::Box>();
            spacer->set_hexpand(true);
            auto* remove = Gtk::make_managed<Gtk::Button>();
            remove->set_icon_name("user-trash-symbolic");
            remove->add_css_class("flat");
            remove->set_tooltip_text("Remove this milestone");
            gtk_accessible_update_property(GTK_ACCESSIBLE(remove->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Remove " + row.item.title).c_str(), -1);
            remove->signal_clicked().connect([this, id] { Glib::signal_idle().connect_once([this, id] { controller_.remove_milestone(id); }); });
            buttons->append(*check);
            buttons->append(*spacer);
            buttons->append(*remove);
            card->append(*buttons);
        }
        changes_.append(*card);
    }
    if (!adding_milestone_) {
        auto* add = Gtk::make_managed<Gtk::Button>("Add Milestone");
        add->set_halign(Gtk::Align::START);
        add->signal_clicked().connect([this] { adding_milestone_ = true; Glib::signal_idle().connect_once([this] { refresh_changes(); }); });
        changes_.append(*add);
        return;
    }
    auto* form = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    form->add_css_class("card");
    form->add_css_class("milestone");
    auto* heading = Gtk::make_managed<Gtk::Label>("New milestone");
    heading->add_css_class("heading");
    heading->set_xalign(0);
    auto entry = [](const char* placeholder) {
        auto* made = Gtk::make_managed<Gtk::Entry>();
        made->set_placeholder_text(placeholder);
        gtk_accessible_update_property(GTK_ACCESSIBLE(made->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, placeholder, -1);
        return made;
    };
    auto* title = entry("Title, for example: Totals include tax");
    auto* files = entry("Files it covers, separated by commas");
    auto* decision = entry("Decision or note (optional)");
    std::vector<Glib::ustring> choices = {"Checked by what I observe"};
    const std::vector<std::string> names = controller_.workflow_names();
    for (const std::string& name : names) choices.push_back("Checked by the workflow " + name);
    auto* checked_by = Gtk::make_managed<Gtk::DropDown>(choices);
    gtk_accessible_update_property(GTK_ACCESSIBLE(checked_by->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "How it is checked", -1);
    form->append(*heading);
    form->append(*title);
    form->append(*files);
    form->append(*decision);
    form->append(*checked_by);
    auto after = std::make_shared<std::vector<std::pair<std::string, Gtk::CheckButton*>>>();
    if (!rows.empty()) {
        form->append(*dim_label("Comes after"));
        for (const MilestoneStatus& row : rows) {
            auto* box = Gtk::make_managed<Gtk::CheckButton>(row.item.title);
            after->push_back({row.item.id, box});
            form->append(*box);
        }
    }
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    auto* add = Gtk::make_managed<Gtk::Button>("Add");
    add->add_css_class("suggested-action");
    auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
    add->signal_clicked().connect([this, title, files, decision, checked_by, names, after] {
        Milestone item;
        item.title = title->get_text();
        item.decision = decision->get_text();
        for (const std::string& path : split(files->get_text(), ',', false)) {
            if (!trim(path).empty()) item.files.push_back(trim(path));
        }
        const guint chosen = checked_by->get_selected();
        if (chosen >= 1 && chosen - 1 < names.size()) item.workflow = names[chosen - 1];
        for (const auto& [id, box] : *after) {
            if (box->get_active()) item.depends_on.push_back(id);
        }
        Glib::signal_idle().connect_once([this, item] {
            if (controller_.put_milestone(item)) { adding_milestone_ = false; changes_shown_.clear(); refresh_changes(); }
        });
    });
    cancel->signal_clicked().connect([this] { adding_milestone_ = false; Glib::signal_idle().connect_once([this] { refresh_changes(); }); });
    buttons->append(*add);
    buttons->append(*cancel);
    form->append(*buttons);
    changes_.append(*form);
}

void MainWindow::sync_showing() {
    if (showing_now() == showing_key_) return;
    refresh_transcript();
}

void MainWindow::refresh_changes() {
    // Another panel tab, or Preview closed: the block that said "Showing in Preview" no longer does.
    sync_showing();
    if (!changes_toggle_.get_active()) return;
    refresh_surface();
    // Changes is the review panel; the others share the scrolled panel.
    side_stack_.set_visible_child(panel_ == "changes" ? "review" : panel_ == "design" ? "design" : "panel");
    if (panel_ == "design") { refresh_design(); return; }
    if (panel_ == "changes") { refresh_review(); return; }
    if (panel_ == "plan") { refresh_plan(); return; }
    if (panel_ == "files") { refresh_files(); return; }
    if (panel_ == "website") { refresh_website(); return; }
}

// ---- the search box over everything ----

void MainWindow::show_palette() {
    std::vector<PaletteItem> items;
    for (const Session& item : controller_.sessions()) items.push_back({"session", item.title, "Session in " + fs::path(item.workspace).filename().string(), item.id});
    for (const std::string& folder : controller_.projects()) items.push_back({"project", fs::path(folder).filename().string(), "Project at " + folder, folder});
    for (const auto& [name, detail] : palette::commands()) items.push_back({"command", name, detail, name});
    if (const Session* current = controller_.session()) {
        items.push_back({"action", "Compact Conversation", "Replace this session's conversation with a summary to free context (Ctrl+Shift+M)", "compact"});
        for (const Definition& command : customization::commands(controller_.home(), current->workspace)) {
            items.push_back({"command", "/" + command.name, command.description.empty() ? "Your command" : command.description, "/" + command.name});
        }
        try {
            for (const std::string& path : Workspace(current->workspace).files(".", 3000).paths) items.push_back({"file", fs::path(path).filename().string(), path, path});
        } catch (const std::exception&) {
        }
    }
    for (const ChatConversation& chat : controller_.chats()) items.push_back({"chat", chat.title, "Chat", chat.id});

    auto* dialog = new Gtk::Window();
    dialog->set_transient_for(*Glib::wrap(GTK_WINDOW(window_), true));
    dialog->set_modal(true);
    dialog->set_title("Search Mason");
    dialog->set_default_size(640, 440);
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    auto* entry = Gtk::make_managed<Gtk::SearchEntry>();
    entry->set_margin(12);
    gtk_search_entry_set_placeholder_text(entry->gobj(), "Search sessions, projects, files, commands and chats");
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_vexpand(true);
    scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    auto* list = Gtk::make_managed<Gtk::ListBox>();
    list->set_selection_mode(Gtk::SelectionMode::SINGLE);
    list->add_css_class("navigation-sidebar");
    scroll->set_child(*list);
    box->append(*entry);
    box->append(*scroll);
    dialog->set_child(*box);

    const auto shown = std::make_shared<std::vector<PaletteItem>>();
    const auto fill = [items, shown, list, entry] {
        while (Gtk::ListBoxRow* row = list->get_row_at_index(0)) list->remove(*row);
        *shown = palette::matches(items, entry->get_text());
        static const std::map<std::string, std::string> icons = {{"session", "utilities-terminal-symbolic"}, {"project", "folder-symbolic"}, {"file", "text-x-generic-symbolic"},
                                                                 {"command", "system-run-symbolic"}, {"action", "system-run-symbolic"}, {"chat", "user-available-symbolic"}};
        for (const PaletteItem& item : *shown) {
            auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
            line->set_margin(6);
            auto* icon = Gtk::make_managed<Gtk::Image>();
            icon->set_from_icon_name(icons.at(item.kind));
            auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
            auto* title = Gtk::make_managed<Gtk::Label>(item.title);
            title->set_xalign(0);
            title->set_ellipsize(Pango::EllipsizeMode::END);
            auto* detail = Gtk::make_managed<Gtk::Label>(item.detail);
            detail->set_xalign(0);
            detail->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
            detail->add_css_class("dim-label");
            detail->add_css_class("caption");
            words->append(*title);
            words->append(*detail);
            line->append(*icon);
            line->append(*words);
            list->append(*line);
        }
        if (Gtk::ListBoxRow* first = list->get_row_at_index(0)) list->select_row(*first);
    };
    const auto choose = [this, dialog, shown, list] {
        const Gtk::ListBoxRow* row = list->get_selected_row();
        if (!row || row->get_index() < 0 || static_cast<size_t>(row->get_index()) >= shown->size()) return;
        const PaletteItem item = (*shown)[static_cast<size_t>(row->get_index())];
        dialog->close();
        open_palette_item(item);
    };
    entry->signal_search_changed().connect(fill);
    entry->signal_activate().connect(choose);
    entry->signal_stop_search().connect([dialog] { dialog->close(); });
    list->signal_row_activated().connect([choose](Gtk::ListBoxRow*) { choose(); });
    // The arrow keys move through the list while the typing stays in the box.
    auto keys = Gtk::EventControllerKey::create();
    keys->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    keys->signal_key_pressed().connect([list, dialog](guint key, guint, Gdk::ModifierType) {
        if (key == GDK_KEY_Escape) { dialog->close(); return true; }
        if (key != GDK_KEY_Down && key != GDK_KEY_Up) return false;
        const Gtk::ListBoxRow* at = list->get_selected_row();
        const int next = (at ? at->get_index() : -1) + (key == GDK_KEY_Down ? 1 : -1);
        if (Gtk::ListBoxRow* row = list->get_row_at_index(std::max(0, next))) {
            list->select_row(*row);
            row->grab_focus();
        }
        return true;
    }, false);
    entry->add_controller(keys);
    // The window is gone for good once it is closed.
    dialog->signal_hide().connect([dialog] { Glib::signal_idle().connect_once([dialog] { delete dialog; }); });
    fill();
    dialog->present();
    entry->grab_focus();
}

void MainWindow::open_palette_item(const PaletteItem& item) {
    if (item.kind == "chat") {
        controller_.select_chat(item.value);
        show_center("chat");
        return;
    }
    show_center("code");
    if (item.kind == "session") controller_.select(item.value);
    else if (item.kind == "project") {
        // The project's latest session, or a new one when it has none.
        std::string latest;
        for (const Session& each : controller_.sessions()) {
            if (each.listed_under() == item.value) { latest = each.id; break; }
        }
        if (latest.empty()) controller_.new_session(item.value);
        else controller_.select(latest);
    } else if (item.kind == "file") show_file(item.value, 1);
    else if (item.kind == "command") {
        draft_.get_buffer()->set_text(item.value + " ");
        draft_.grab_focus();
    } else if (item.kind == "action" && item.value == "compact") controller_.compact();
}

}  // namespace mason
