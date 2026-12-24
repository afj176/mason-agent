// Computer use in the app (docs/design/computer-use.md §7): the ask "Let Mason use Paint?" in the thread (board A) and
// the strip "Mason is using Paint · Esc to stop" kept above other windows while Mason works (board C).
#include "window.hpp"

#ifdef GDK_WINDOWING_X11
#include <gdk/x11/gdkx.h>
#include <X11/Xatom.h>
#include <X11/Xutil.h>
#endif

namespace mason::app {

Gtk::Widget* app_mark(const std::string& icon, const std::string& name, int size) {
    // A PNG made from the window's own icon, or a picture file the .desktop file names.
    std::error_code missing;
    if (!icon.empty() && icon[0] == '/' && fs::exists(icon, missing)) {
        auto* picture = Gtk::make_managed<Gtk::Image>(icon);
        picture->set_pixel_size(size);
        return picture;
    }
    // An icon-theme name from the .desktop file.
    if (!icon.empty() && icon[0] != '/') {
        if (auto display = Gdk::Display::get_default()) {
            if (Gtk::IconTheme::get_for_display(display)->has_icon(icon)) {
                auto* image = Gtk::make_managed<Gtk::Image>();
                image->set_from_icon_name(icon);
                image->set_pixel_size(size);
                return image;
            }
        }
    }
    // Else the app's first letter in a square of the accent colour.
    const std::string letter = name.empty() ? "?" : utf8_prefix(name, 1);
    auto* square = Gtk::make_managed<Gtk::Label>(Glib::ustring(letter).uppercase());
    square->add_css_class("app-letter");
    square->set_size_request(size, size);
    square->set_valign(Gtk::Align::CENTER);
    square->set_halign(Gtk::Align::CENTER);
    return square;
}

Gtk::Widget* MainWindow::app_access_card(const ApprovalRequest& request) {
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    card->add_css_class("approval-card");
    card->add_css_class("app-access-card");
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 720);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 720);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(card->gobj()));
    Gtk::Widget* outer = Glib::wrap(clamp);
    outer->set_margin_start(24);
    outer->set_margin_end(24);
    outer->set_margin_top(8);
    outer->set_margin_bottom(4);
    auto* top = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
    // The app's own mark, as the operating system shows it (board A).
    const std::string asked = starts_with(request.heading, "Let Mason use ") && request.heading.size() > 15 ? request.heading.substr(14, request.heading.size() - 15) : request.title;
    top->append(*app_mark(request.icon, asked, 32));
    auto* heading = Gtk::make_managed<Gtk::Label>(request.heading.empty() ? request.title : request.heading);
    heading->set_xalign(0);
    heading->set_hexpand(true);
    heading->set_wrap(true);
    heading->add_css_class("heading");
    top->append(*heading);
    card->append(*top);
    // The model's reason, then the app's limit and its warning when they apply.
    for (const std::string& line : split(request.detail, '\n')) {
        if (trim(line).empty()) continue;
        auto* label = text_label(line, false);
        label->add_css_class("caption");
        const bool warning = line == computer::kWarnCommands || line == computer::kWarnFiles || line == computer::kWarnSettings;
        const bool limit = starts_with(line, "View only:") || starts_with(line, "Click only:");
        if (warning) label->add_css_class("app-access-warning");
        else if (limit) label->add_css_class("app-access-limit");
        else label->add_css_class("app-access-reason");
        card->append(*label);
    }
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_margin_top(4);
    const auto counts = answers_count(*card);
    for (size_t i = 0; i < request.choices.size(); i++) {
        auto* button = Gtk::make_managed<Gtk::Button>(request.choices[i]);
        if (i == 0) button->add_css_class("suggested-action");
        button->signal_clicked().connect([this, i, counts] { if (counts()) controller_.answer_choice(i); });
        buttons->append(*button);
    }
    card->append(*buttons);
    return outer;
}

void MainWindow::show_strip(const std::string& app) {
    if (app.empty()) {
        if (strip_) strip_->set_visible(false);
        return;
    }
    if (!strip_) {
        strip_ = Gtk::make_managed<Gtk::Window>();
        strip_->set_decorated(false);
        strip_->set_resizable(false);
        strip_->set_title("Mason is using the computer");
        strip_->add_css_class("computer-strip");
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        row->set_margin_start(14);
        row->set_margin_end(14);
        row->set_margin_top(6);
        row->set_margin_bottom(6);
        auto* dot = Gtk::make_managed<Gtk::Label>("●");
        dot->add_css_class("computer-strip-dot");
        strip_label_ = Gtk::make_managed<Gtk::Label>();
        strip_label_->add_css_class("computer-strip-text");
        auto* hint = Gtk::make_managed<Gtk::Label>("Esc to stop");
        hint->add_css_class("computer-strip-hint");
        row->append(*dot);
        row->append(*strip_label_);
        row->append(*hint);
        // Where Esc cannot be caught (a Wayland desktop without the shortcuts portal), Stop is on the strip itself.
        const char* type = std::getenv("XDG_SESSION_TYPE");
        if (type && std::string(type) == "wayland") {
            auto* stop = Gtk::make_managed<Gtk::Button>("Stop");
            stop->add_css_class("flat");
            stop->signal_clicked().connect([this] { controller_.stop(); });
            row->append(*stop);
        }
        strip_->set_child(*row);
        strip_->signal_realize().connect([this] {
#ifdef GDK_WINDOWING_X11
            // Before it is mapped: never taking the keyboard (the keys Mason types must go to the app it is using),
            // above every other window and never in the task list.
            GdkSurface* surface = gtk_native_get_surface(GTK_NATIVE(strip_->gobj()));
            if (!surface || !GDK_IS_X11_SURFACE(surface)) return;
            ::Display* display = gdk_x11_display_get_xdisplay(gdk_surface_get_display(surface));
            const ::Window window = gdk_x11_surface_get_xid(surface);
            XWMHints* hints = XAllocWMHints();
            hints->flags = InputHint;
            hints->input = False;
            XSetWMHints(display, window, hints);
            XFree(hints);
            const Atom state = XInternAtom(display, "_NET_WM_STATE", False);
            const Atom wanted[] = {XInternAtom(display, "_NET_WM_STATE_ABOVE", False), XInternAtom(display, "_NET_WM_STATE_SKIP_TASKBAR", False), XInternAtom(display, "_NET_WM_STATE_SKIP_PAGER", False)};
            XChangeProperty(display, window, state, XA_ATOM, 32, PropModeReplace, reinterpret_cast<const unsigned char*>(wanted), 3);
#endif
        });
        strip_->signal_map().connect([this] {
#ifdef GDK_WINDOWING_X11
            // At the top centre of the screen, above the others.
            GdkSurface* surface = gtk_native_get_surface(GTK_NATIVE(strip_->gobj()));
            if (!surface || !GDK_IS_X11_SURFACE(surface)) return;
            ::Display* display = gdk_x11_display_get_xdisplay(gdk_surface_get_display(surface));
            const ::Window window = gdk_x11_surface_get_xid(surface);
            const Atom state = XInternAtom(display, "_NET_WM_STATE", False);
            const Atom wanted[] = {XInternAtom(display, "_NET_WM_STATE_ABOVE", False), XInternAtom(display, "_NET_WM_STATE_SKIP_TASKBAR", False), XInternAtom(display, "_NET_WM_STATE_SKIP_PAGER", False)};
            for (const Atom atom : wanted) {
                XEvent event{};
                event.xclient.type = ClientMessage;
                event.xclient.window = window;
                event.xclient.message_type = state;
                event.xclient.format = 32;
                event.xclient.data.l[0] = 1;  // add
                event.xclient.data.l[1] = static_cast<long>(atom);
                XSendEvent(display, DefaultRootWindow(display), False, SubstructureRedirectMask | SubstructureNotifyMask, &event);
            }
            const int screen_width = DisplayWidth(display, DefaultScreen(display));
            const int strip_width = std::max(strip_->get_width(), 260);
            XMoveWindow(display, window, std::max(0, (screen_width - strip_width) / 2), 8);
            XRaiseWindow(display, window);
            XFlush(display);
#endif
        });
    }
    strip_label_->set_text(computer::strip_text(app));
    // Shown without being presented, so it does not take the keyboard from the app Mason is using.
    strip_->set_visible(true);
}

}  // namespace mason::app
