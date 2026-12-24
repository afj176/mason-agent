// The answers panel on top of the message box (docs/design/asks.md §1 and §2): while the session waits on a question
// with short answers, or on an access level, one 40 px row per answer and a field for the user's own words. Picking an
// answer sends it as the user's next message, exactly as if typed; an access answer sets the level the way the access
// chip does first. The rows, titles and messages come from asks, the same as the command line's.
#include "asks.hpp"
#include "window.hpp"

namespace mason::app {

namespace {

Gtk::Label* small_label(const std::string& text, const char* css) {
    auto* made = Gtk::make_managed<Gtk::Label>(text);
    made->set_xalign(0);
    if (*css) made->add_css_class(css);
    return made;
}

/// The session's ask when the panel shows it: an ask with answers, while nothing runs.
const OpenAsk* shown_ask(const Session* session, bool running) {
    if (!session || running || !session->ask) return nullptr;
    return asks::rows(*session->ask).empty() ? nullptr : &*session->ask;
}

std::string ask_key(const Session& session) {
    const OpenAsk& ask = *session.ask;
    return session.id + "|" + ask.kind + "|" + ask.text + "|" + join(ask.options, "|") + "|" + std::to_string(ask.recommended);
}

}  // namespace

void MainWindow::build_asks() {
    asks_panel_.add_css_class("asks-panel");
    asks_panel_.set_visible(false);
    asks_entry_.set_placeholder_text("Or answer in your own words…");
    asks_entry_.set_hexpand(true);
    asks_entry_.signal_activate().connect([this] { asks_enter(); });
    gtk_accessible_update_property(GTK_ACCESSIBLE(asks_entry_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Answer in your own words", -1);
    // Keys while the panel has focus: 1–N picks (not while typing in the field), ↑/↓ move, Enter sends, Esc closes.
    auto keys = Gtk::EventControllerKey::create();
    keys->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType state) { return asks_key(key, state, asks_entry_.has_focus()); }, false);
    asks_panel_.add_controller(keys);
    // The same keys reach the panel from the message box while it is empty, so the answers can be picked without
    // moving focus; once something is typed there, the message box has its keys back.
    auto from_draft = Gtk::EventControllerKey::create();
    from_draft->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    from_draft->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType state) {
        if (draft_.get_buffer()->get_char_count() > 0) return false;
        return asks_key(key, state, false);
    }, false);
    draft_.add_controller(from_draft);
}

bool MainWindow::asks_key(guint key, Gdk::ModifierType state, bool typing) {
    if (!asks_panel_.get_visible() || asks_rows_.empty()) return false;
    if ((state & (Gdk::ModifierType::CONTROL_MASK | Gdk::ModifierType::ALT_MASK | Gdk::ModifierType::SHIFT_MASK)) != Gdk::ModifierType{}) return false;
    if (key == GDK_KEY_Escape) {
        asks_close();
        return true;
    }
    if (key == GDK_KEY_Up || key == GDK_KEY_KP_Up) { asks_move(-1); return true; }
    if (key == GDK_KEY_Down || key == GDK_KEY_KP_Down) { asks_move(1); return true; }
    if (key == GDK_KEY_Return || key == GDK_KEY_KP_Enter) {
        asks_enter();
        return true;
    }
    if (!typing) {
        const int number = key >= GDK_KEY_1 && key <= GDK_KEY_9 ? static_cast<int>(key - GDK_KEY_0) : key >= GDK_KEY_KP_1 && key <= GDK_KEY_KP_9 ? static_cast<int>(key - GDK_KEY_KP_0) : 0;
        if (number >= 1 && number <= static_cast<int>(asks_rows_.size())) {
            asks_pick(number - 1);
            return true;
        }
    }
    return false;
}

void MainWindow::refresh_asks() {
    const Session* session = controller_.session();
    // An answer that waits for a model is an answer: the panel is back when the message is.
    const OpenAsk* ask = shown_ask(session, controller_.running || controller_.held.holds(controller_.box()));
    const std::string key = ask ? ask_key(*session) : "";
    if (!ask || key == asks_closed_) {
        asks_panel_.set_visible(false);
        asks_shown_.clear();
        asks_rows_.clear();
        // A new ask opens again; the one closed stays closed only while it is the open one.
        if (!ask) asks_closed_.clear();
        return;
    }
    const std::string level = access_tools::choice(access_tools::level_of(*session)).short_label;
    const std::string print = key + "|" + level;
    if (print == asks_shown_) return;
    const bool fresh = asks_shown_.rfind(key, 0) != 0;
    asks_shown_ = print;
    if (fresh) {
        asks_highlight_ = asks::first_highlight(*ask);
        asks_entry_.set_text("");
    }
    // The field is kept across rebuilds, with what was typed: it leaves its row before the rows go.
    if (Gtk::Widget* parent = asks_entry_.get_parent()) {
        if (auto* box = dynamic_cast<Gtk::Box*>(parent)) box->remove(asks_entry_);
    }
    while (Gtk::Widget* child = asks_panel_.get_first_child()) asks_panel_.remove(*child);
    asks_rows_.clear();

    // Header: the pose, the title, a gap, "Now: Plan" for access, and ✕.
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
    header->add_css_class("asks-header");
    header->append(*pose_picture(ask->access() ? pose::approval : pose::listening, 26, ask->access() ? "awaiting approval" : "listening"));
    auto* title = small_label(asks::title(*ask), "asks-title");
    title->set_ellipsize(Pango::EllipsizeMode::END);
    title->set_hexpand(true);
    title->set_tooltip_text(ask->text);
    header->append(*title);
    if (ask->access()) header->append(*small_label("Now: " + level, "asks-now"));
    auto* close = Gtk::make_managed<Gtk::Button>("✕");
    close->add_css_class("flat");
    close->add_css_class("asks-close");
    close->set_tooltip_text("Close (Esc). The message box is there to type in.");
    gtk_accessible_update_property(GTK_ACCESSIBLE(close->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Close the answers", -1);
    close->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { asks_close(); }); });
    header->append(*close);
    asks_panel_.append(*header);

    // One 40 px row per answer: the number, the answer, " · recommended" and the detail, and → on the highlighted one.
    const std::vector<asks::Row> rows = asks::rows(*ask);
    for (size_t i = 0; i < rows.size(); i++) {
        const asks::Row& row = rows[i];
        auto* button = Gtk::make_managed<Gtk::Button>();
        button->add_css_class("flat");
        button->add_css_class("asks-row");
        auto* inside = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        inside->append(*small_label(std::to_string(i + 1), "asks-number"));
        // The answer and the muted words after it sit together: "Edit files · recommended · still asks before commands".
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
        auto* answer = small_label(row.answer, "asks-answer");
        answer->set_ellipsize(Pango::EllipsizeMode::END);
        words->append(*answer);
        std::string after;
        if (row.recommended) after += " · recommended";
        if (!row.detail.empty()) after += " · " + row.detail;
        if (!after.empty()) {
            auto* muted = small_label(after, "asks-recommended");
            muted->set_ellipsize(Pango::EllipsizeMode::END);
            muted->set_valign(Gtk::Align::BASELINE);
            words->append(*muted);
        }
        inside->append(*words);
        auto* gap = Gtk::make_managed<Gtk::Box>();
        gap->set_hexpand(true);
        inside->append(*gap);
        auto* arrow = small_label("→", "asks-arrow");
        arrow->set_opacity(static_cast<int>(i) == asks_highlight_ ? 1 : 0);
        inside->append(*arrow);
        button->set_child(*inside);
        if (static_cast<int>(i) == asks_highlight_) button->add_css_class("highlighted");
        gtk_accessible_update_property(GTK_ACCESSIBLE(button->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (std::to_string(i + 1) + ". " + row.answer + after).c_str(), -1);
        const int index = static_cast<int>(i);
        button->signal_clicked().connect([this, index] { Glib::signal_idle().connect_once([this, index] { asks_pick(index); }); });
        asks_rows_.push_back(button);
        asks_panel_.append(*button);
    }

    // A hairline, the field for the user's own words, and the hint.
    auto* own = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
    own->add_css_class("asks-own");
    own->append(asks_entry_);
    auto* hint = small_label(asks::hint(*ask), "asks-hint");
    hint->set_valign(Gtk::Align::CENTER);
    own->append(*hint);
    asks_panel_.append(*own);
    asks_panel_.set_visible(true);
    if (fresh && !asks_rows_.empty()) {
        // A moment later, so a click on the session's sidebar row has finished taking focus first.
        Glib::signal_timeout().connect_once([this] {
            // Not when the user has started typing in the message box meanwhile.
            if (draft_.get_buffer()->get_char_count() > 0 || !asks_panel_.get_visible()) return;
            if (asks_highlight_ >= 0 && asks_highlight_ < static_cast<int>(asks_rows_.size())) asks_rows_[static_cast<size_t>(asks_highlight_)]->grab_focus();
        }, 150);
    }
}

void MainWindow::asks_move(int delta) {
    if (asks_rows_.empty()) return;
    const int count = static_cast<int>(asks_rows_.size());
    asks_highlight_ = std::clamp(asks_highlight_ + delta, 0, count - 1);
    // Drawn again for the same ask: the highlight and the typed words stay.
    asks_shown_ += "*";
    // Focus follows the highlight only while it is on a row; from the field or the message box it stays put.
    const bool on_row = std::any_of(asks_rows_.begin(), asks_rows_.end(), [](Gtk::Button* row) { return row->has_focus(); });
    refresh_asks();
    if (on_row && asks_highlight_ < static_cast<int>(asks_rows_.size())) asks_rows_[static_cast<size_t>(asks_highlight_)]->grab_focus();
}

void MainWindow::asks_pick(int index) {
    const Session* session = controller_.session();
    if (!session || !session->ask || controller_.running) return;
    const std::optional<asks::Picked> picked = asks::pick(*session->ask, index + 1);
    if (!picked || !controller_.trusts(session->workspace, [this, index] { asks_pick(index); })) return;
    // An access answer sets the session's level the same way the access chip does, then continues the request.
    if (picked->level) {
        controller_.set_level(*picked->level);
        tools_dirty_ = true;
    }
    controller_.send(picked->message);
}

void MainWindow::asks_enter() {
    const std::string typed = asks_entry_.get_text();
    if (!trim(typed).empty()) {
        const Session* session = controller_.session();
        if (!session || !controller_.trusts(session->workspace, [this] { asks_enter(); })) return;
        // Typed text is sent as is; the level stays as it is. When it can't be sent it stays in the field.
        if (controller_.send(typed)) asks_entry_.set_text("");
        return;
    }
    asks_pick(asks_highlight_);
}

void MainWindow::asks_close() {
    const Session* session = controller_.session();
    if (session && session->ask) asks_closed_ = ask_key(*session);
    asks_panel_.set_visible(false);
    asks_shown_.clear();
    draft_.grab_focus();
}

}  // namespace mason::app
