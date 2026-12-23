// The update card at the foot of the sidebar (docs/design/updates-models.md §A): a new Mason is out, its download,
// Ready to install, or why it couldn't update. 236 px wide, sidebar-tinted, a 1 px hairline, 10 px radius and padding;
// 13 px semibold title, 12 px muted body, 28 px actions. It hides itself when there is nothing to say.
#include "window.hpp"

#include <gtkmm/cssprovider.h>

namespace mason::app {

namespace {

const char* const kCardCss = R"css(
.update-card { background: shade(@sidebar_bg_color, 0.97); border: 1px solid alpha(@view_fg_color, 0.10); border-radius: 10px; padding: 10px; }
.update-card-title { font-size: 13px; font-weight: 600; }
.update-card-body { font-size: 12px; color: alpha(@view_fg_color, 0.62); }
.update-card button { min-height: 28px; padding: 0 10px; font-size: 12px; border-radius: 6px; box-shadow: none; }
.update-card button.suggested-action { font-weight: 500; }
.update-card button.update-link { background: none; color: @accent_color; padding: 0 6px; font-weight: normal; }
.update-card button.update-link:hover { text-decoration: underline; }
.update-card button.update-quiet { background: none; color: alpha(@view_fg_color, 0.55); padding: 0 6px; font-weight: normal; }
.update-card button.update-quiet:hover { color: @view_fg_color; }
.update-progress trough { min-height: 4px; border-radius: 2px; background: alpha(@view_fg_color, 0.12); }
.update-progress progress { min-height: 4px; border-radius: 2px; background: @accent_bg_color; }
)css";

void install_card_style() {
    static bool installed = false;
    if (installed) return;
    installed = true;
    auto provider = Gtk::CssProvider::create();
    provider->load_from_data(kCardCss);
    Gtk::StyleProvider::add_provider_for_display(Gdk::Display::get_default(), provider, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
}

Gtk::Label* card_text(const std::string& text, const char* css) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    label->set_wrap(true);
    label->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
    label->set_max_width_chars(30);
    label->add_css_class(css);
    return label;
}

/// "accent", "link" or "quiet".
Gtk::Button* card_button(Gtk::Box& row, const std::string& label, const std::string& kind, std::function<void()> action) {
    auto* button = Gtk::make_managed<Gtk::Button>(label);
    if (kind == "accent") button->add_css_class("suggested-action");
    else button->add_css_class(kind == "link" ? "update-link" : "update-quiet");
    button->signal_clicked().connect(std::move(action));
    row.append(*button);
    return button;
}

std::string megabytes(int64_t done, int64_t total) {
    return std::to_string(done / 1'000'000) + " of " + std::to_string(std::max<int64_t>(1, (total + 999'999) / 1'000'000)) + " MB";
}

}  // namespace

Gtk::Widget& MainWindow::update_card() {
    if (update_card_) return *update_card_;
    install_card_style();
    update_card_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    update_card_->add_css_class("update-card");
    // The sidebar's 8 px padding leaves 236 px: the card fills it rather than asking for more, which would widen the sidebar.
    update_card_->set_halign(Gtk::Align::FILL);
    update_card_->set_margin_top(8);
    update_card_->set_margin_bottom(4);
    update_card_->set_visible(false);
    // Restart now ends Mason once the new version is installed, whatever other window is open: the new one starts when
    // this one is gone.
    controller_.quit_requested.connect([this] {
        GtkApplication* application = gtk_window_get_application(GTK_WINDOW(window_));
        gtk_window_close(GTK_WINDOW(window_));
        if (application) g_application_quit(G_APPLICATION(application));
    });
    refresh_update_card();
    return *update_card_;
}

void MainWindow::refresh_update_card() {
    if (!update_card_) return;
    using Stage = Controller::UpdateStage;
    const Controller::UpdateCard& card = controller_.update;
    // The rail has no room for it; it comes back when the sidebar opens.
    const bool hidden = rail_ || card.stage == Stage::Hidden || (card.stage == Stage::Available && controller_.update_version.empty());
    const bool busy = controller_.running || controller_.chat_running;
    if (hidden) {
        update_card_->set_visible(false);
        update_card_shown_.clear();
        return;
    }
    const std::string shown = std::to_string(static_cast<int>(card.stage)) + "|" + card.version + "|" + card.notes + "|" + card.reason + "|" + (card.restart_waiting ? "w" : "") + "|" +
                                                (card.on_quit ? "q" : "") + "|" + (busy ? "busy" : "");
    if (shown == update_card_shown_) {
        // Only the download moves.
        if (card.stage == Stage::Downloading && update_progress_ && update_progress_text_) {
            update_progress_->set_fraction(card.total > 0 ? std::min(1.0, static_cast<double>(card.done) / static_cast<double>(card.total)) : 0);
            update_progress_text_->set_text(megabytes(card.done, card.total));
        }
        return;
    }
    update_card_shown_ = shown;
    update_progress_ = nullptr;
    update_progress_text_ = nullptr;
    while (Gtk::Widget* child = update_card_->get_first_child()) update_card_->remove(*child);
    update_card_->set_visible(true);

    auto* actions = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    switch (card.stage) {
    case Stage::Available: {
        update_card_->append(*card_text("Mason " + card.version + " is out", "update-card-title"));
        if (!card.notes.empty()) update_card_->append(*card_text(card.notes, "update-card-body"));
        card_button(*actions, "Update", "accent", [this] { controller_.start_update(); });
        card_button(*actions, "What's new", "link", [this] { controller_.open_update_page(); });
        auto* later = card_button(*actions, "Later", "quiet", [this] { controller_.dismiss_update(); });
        later->set_hexpand(true);
        later->set_halign(Gtk::Align::END);
        later->set_tooltip_text("Hide this until the next version");
        break;
    }
    case Stage::Downloading: {
        update_card_->append(*card_text("Downloading " + card.version, "update-card-title"));
        update_progress_ = Gtk::make_managed<Gtk::ProgressBar>();
        update_progress_->add_css_class("update-progress");
        update_progress_->set_fraction(card.total > 0 ? std::min(1.0, static_cast<double>(card.done) / static_cast<double>(card.total)) : 0);
        update_card_->append(*update_progress_);
        update_progress_text_ = card_text(megabytes(card.done, card.total), "update-card-body");
        update_progress_text_->set_hexpand(true);
        actions->append(*update_progress_text_);
        card_button(*actions, "Cancel", "link", [this] { controller_.cancel_update(); });
        break;
    }
    case Stage::Ready: {
        update_card_->append(*card_text("Ready to install", "update-card-title"));
        update_card_->append(*card_text("Verified. Mason restarts and reopens this session.", "update-card-body"));
        // While a run is working, Restart now waits for it to end.
        auto* restart = card_button(*actions, busy || card.restart_waiting ? "Restart when this run ends" : "Restart now", "accent", [this] { controller_.restart_to_update(); });
        restart->set_sensitive(!card.restart_waiting);
        auto* quit = card_button(*actions, "When I quit", "quiet", [this] { controller_.update_when_quit(); });
        quit->set_sensitive(!card.on_quit && !card.restart_waiting);
        break;
    }
    case Stage::Failed: {
        update_card_->append(*card_text("Couldn't update", "update-card-title"));
        if (!card.reason.empty()) update_card_->append(*card_text(card.reason, "update-card-body"));
        card_button(*actions, "Try again", "quiet", [this] { controller_.start_update(); });
        card_button(*actions, "Download page", "link", [this] { controller_.open_update_page(); });
        break;
    }
    case Stage::Hidden:
        break;
    }
    update_card_->append(*actions);
}

}  // namespace mason::app
