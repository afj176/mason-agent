// The Linux side of computer use (docs/design/computer-use.md §5): on X11, XGetImage of the root window for pictures
// and XTest for the pointer and keys; on Wayland, the desktop portals (ScreenCast/Screenshot, RemoteDesktop,
// GlobalShortcuts). Which app a window belongs to comes from its process and the app's .desktop file; the app's
// controls come from AT-SPI on both.
#include "computer.hpp"

#include <algorithm>
#include <chrono>
#include <cerrno>
#include <climits>
#include <cstring>
#include <map>
#include <poll.h>
#include <thread>
#include <unistd.h>

#ifdef MASON_HAVE_ATSPI
#include <atspi/atspi.h>
#endif
#ifdef MASON_HAVE_GIO
#include <gio/gio.h>
#endif
#ifdef MASON_HAVE_PIXBUF
#include <gdk-pixbuf/gdk-pixbuf.h>
#endif
#ifdef MASON_HAVE_XTEST
#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <X11/Xproto.h>
#include <X11/Xutil.h>
#include <X11/extensions/XTest.h>
#include <X11/extensions/Xrandr.h>
#endif

namespace mason::computer {

namespace {

// ---- apps from .desktop files ----

struct Entry {
    std::string id, name, exec, categories, mimes, wm_class, icon;
    bool hidden = false;
};

std::string lower(const std::string& text) { return to_lower(text); }

std::string base_name(const std::string& path) {
    const size_t slash = path.find_last_of('/');
    return slash == std::string::npos ? path : path.substr(slash + 1);
}

/// The program an Exec line starts, without env and VAR=value words or quotes.
std::string exec_program(const std::string& exec) {
    for (std::string word : split(exec, ' ', false)) {
        if (word.size() >= 2 && (word.front() == '"' || word.front() == '\'')) word = word.substr(1, word.size() - 2);
        if (word == "env" || word.find('=') != std::string::npos) continue;
        return word;
    }
    return "";
}

/// The installed apps, read again when the last reading is over 20 seconds old (an app installed while Mason runs).
std::vector<Entry> entries() {
    static std::mutex lock;
    static std::vector<Entry> list;
    static std::chrono::steady_clock::time_point read_at;
    static bool read = false;
    std::lock_guard<std::mutex> guard(lock);
    if (read && std::chrono::steady_clock::now() - read_at < std::chrono::seconds(20)) return list;
    read = true;
    read_at = std::chrono::steady_clock::now();
    list.clear();
    std::vector<fs::path> roots;
    const char* data_home = std::getenv("XDG_DATA_HOME");
    const char* home = std::getenv("HOME");
    if (data_home && *data_home) roots.push_back(fs::path(data_home) / "applications");
    else if (home && *home) roots.push_back(fs::path(home) / ".local/share/applications");
    const char* data_dirs = std::getenv("XDG_DATA_DIRS");
    for (const std::string& dir : split(data_dirs && *data_dirs ? data_dirs : "/usr/local/share:/usr/share", ':', false)) roots.push_back(fs::path(dir) / "applications");
    std::set<std::string> seen;
    for (const fs::path& root : roots) {
        std::error_code failure;
        if (!fs::is_directory(root, failure)) continue;
        for (fs::recursive_directory_iterator it(root, fs::directory_options::skip_permission_denied, failure), end; it != end; it.increment(failure)) {
            if (failure) break;
            if (it->path().extension() != ".desktop" || !it->is_regular_file(failure)) continue;
            std::string id = fs::relative(it->path(), root, failure).string();
            std::replace(id.begin(), id.end(), '/', '-');
            if (!seen.insert(id).second) continue;
            Entry entry;
            entry.id = id;
            bool in_group = false, application = true;
            std::string text;
            try {
                text = read_file(it->path());
            } catch (const std::exception&) {
                continue;
            }
            for (const std::string& raw : split(text, '\n')) {
                const std::string line = trim(raw);
                if (line.empty() || line[0] == '#') continue;
                if (line[0] == '[') {
                    in_group = line == "[Desktop Entry]";
                    continue;
                }
                if (!in_group) continue;
                const size_t equals = line.find('=');
                if (equals == std::string::npos) continue;
                const std::string key = trim(line.substr(0, equals)), value = trim(line.substr(equals + 1));
                if (key == "Name") entry.name = value;
                else if (key == "Exec") entry.exec = value;
                else if (key == "Categories") entry.categories = value;
                else if (key == "MimeType") entry.mimes = value;
                else if (key == "StartupWMClass") entry.wm_class = value;
                else if (key == "Icon") entry.icon = value;
                else if (key == "NoDisplay" || key == "Hidden") entry.hidden = entry.hidden || value == "true";
                else if (key == "Type") application = value == "Application";
            }
            if (application && !entry.name.empty()) list.push_back(entry);
        }
    }
    return list;
}

std::string exe_of(int pid) {
    char buffer[PATH_MAX];
    const ssize_t size = ::readlink(("/proc/" + std::to_string(pid) + "/exe").c_str(), buffer, sizeof buffer - 1);
    if (size <= 0) return "";
    std::string path(buffer, static_cast<size_t>(size));
    if (const size_t deleted = path.find(" (deleted)"); deleted != std::string::npos) path.resize(deleted);
    return path;
}

/// Whether a process runs as another user than Mason (an elevated app or a polkit-started tool).
bool other_user(int pid) {
    try {
        for (const std::string& line : split(read_file("/proc/" + std::to_string(pid) + "/status"), '\n')) {
            if (!starts_with(line, "Uid:")) continue;
            const std::vector<std::string> ids = split(trim(line.substr(4)), '\t', false);
            if (ids.size() >= 2) return std::stoul(trim(ids[1])) != static_cast<unsigned long>(::geteuid());
        }
    } catch (const std::exception&) {
    }
    return false;
}

/// The app a process is, from its window class and its program, matched against the .desktop files.
App app_for(int pid, const std::string& res_name, const std::string& res_class, const std::string& fallback) {
    App app;
    app.pid = pid;
    app.mason = pid == static_cast<int>(::getpid());
    app.elevated = pid > 0 && !app.mason && other_user(pid);
    const std::string exe = pid > 0 ? exe_of(pid) : "";
    const std::vector<Entry> all = entries();
    const Entry* match = nullptr;
    const auto same = [](const std::string& a, const std::string& b) { return !a.empty() && !b.empty() && lower(a) == lower(b); };
    const auto stem = [](const std::string& id) { return id.size() > 8 && id.substr(id.size() - 8) == ".desktop" ? id.substr(0, id.size() - 8) : id; };
    for (const Entry& entry : all) {
        if (same(entry.wm_class, res_class) || same(entry.wm_class, res_name)) { match = &entry; break; }
    }
    if (!match) {
        for (const Entry& entry : all) {
            const std::string id = stem(entry.id);
            if (same(id, res_class) || same(id, res_name) || same(base_name(id), res_name)) { match = &entry; break; }
        }
    }
    if (!match && !exe.empty()) {
        for (const Entry& entry : all) {
            const std::string program = exec_program(entry.exec);
            if (program.empty()) continue;
            if (program == exe || (program.find('/') == std::string::npos && program == base_name(exe))) { match = &entry; break; }
        }
    }
    if (match) {
        app.id = match->id;
        app.name = match->name;
        app.icon = match->icon;
        classify(app, match->categories, match->mimes);
    } else {
        app.id = !exe.empty() ? exe : "pid:" + std::to_string(pid);
        app.name = !res_class.empty() ? res_class : !exe.empty() ? base_name(exe) : !fallback.empty() ? fallback : "App";
    }
    // Mason itself, in another process (a background run, the other of the app and mason): never usable either.
    if (app.id == "site.masonagent.MasonAgent.desktop" || base_name(exe) == "mason-agent") app.mason = true;
    if (app.mason) app.name = "Mason";
    return app;
}

/// An installed app by name or .desktop id, for request_app_access before it is open.
std::optional<App> installed(const std::string& wanted) {
    const std::string key = lower(trim(wanted));
    for (const Entry& entry : entries()) {
        const std::string id = lower(entry.id);
        if (lower(entry.name) == key || id == key || id == key + ".desktop") {
            App app;
            app.id = entry.id;
            app.name = entry.name;
            app.icon = entry.icon;
            classify(app, entry.categories, entry.mimes);
            return app;
        }
    }
    return std::nullopt;
}

bool names_app(const App& app, const std::string& wanted) {
    const std::string key = lower(trim(wanted));
    const std::string id = lower(app.id);
    return lower(app.name) == key || id == key || id == key + ".desktop" || lower(base_name(app.id)) == key;
}

// ---- AT-SPI: controls, the focused control, what is at a point ----

#ifdef MASON_HAVE_ATSPI

std::string take(gchar* text) {
    std::string copy = text ? text : "";
    g_free(text);
    return copy;
}

class Accessibility {
public:
    /// Where the window of a process with a title is on the screen, for toolkits that give window-relative places.
    std::function<std::optional<std::pair<int, int>>(int, const std::string&)> origin;

    ~Accessibility() { forget(); }

    bool ready() {
        if (!started_) {
            atspi_init();
            started_ = true;
        }
        AtspiAccessible* root = atspi_get_desktop(0);
        GError* error = nullptr;
        const gint count = root ? atspi_accessible_get_child_count(root, &error) : -1;
        if (error) g_error_free(error);
        if (root) g_object_unref(root);
        return count >= 0;
    }

    /// Calls `visit` for each top-level window of the process until it returns true.
    void each_window(int pid, const std::function<bool(AtspiAccessible*)>& visit) {
        if (!ready()) return;
        AtspiAccessible* root = atspi_get_desktop(0);
        const gint apps = atspi_accessible_get_child_count(root, nullptr);
        bool stop = false;
        for (gint i = 0; i < apps && !stop; i++) {
            AtspiAccessible* app = atspi_accessible_get_child_at_index(root, i, nullptr);
            if (!app) continue;
            if (static_cast<int>(atspi_accessible_get_process_id(app, nullptr)) == pid) {
                const gint count = atspi_accessible_get_child_count(app, nullptr);
                for (gint j = 0; j < count && !stop; j++) {
                    AtspiAccessible* window = atspi_accessible_get_child_at_index(app, j, nullptr);
                    if (!window) continue;
                    stop = visit(window);
                    g_object_unref(window);
                }
            }
            g_object_unref(app);
        }
        g_object_unref(root);
    }

    /// The process of the app whose window is active, and that app's name, for Wayland where windows are not known.
    std::optional<std::pair<int, std::string>> active() {
        if (!ready()) return std::nullopt;
        std::optional<std::pair<int, std::string>> found;
        AtspiAccessible* root = atspi_get_desktop(0);
        const gint apps = atspi_accessible_get_child_count(root, nullptr);
        for (gint i = 0; i < apps && !found; i++) {
            AtspiAccessible* app = atspi_accessible_get_child_at_index(root, i, nullptr);
            if (!app) continue;
            const gint count = atspi_accessible_get_child_count(app, nullptr);
            for (gint j = 0; j < count && !found; j++) {
                AtspiAccessible* window = atspi_accessible_get_child_at_index(app, j, nullptr);
                if (!window) continue;
                AtspiStateSet* states = atspi_accessible_get_state_set(window);
                if (states && atspi_state_set_contains(states, ATSPI_STATE_ACTIVE)) found = std::make_pair(static_cast<int>(atspi_accessible_get_process_id(app, nullptr)), take(atspi_accessible_get_name(app, nullptr)));
                if (states) g_object_unref(states);
                g_object_unref(window);
            }
            g_object_unref(app);
        }
        g_object_unref(root);
        return found;
    }

    Rect extents(AtspiAccessible* element) {
        Rect place;
        if (AtspiComponent* component = atspi_accessible_get_component_iface(element)) {
            if (AtspiRect* rect = atspi_component_get_extents(component, ATSPI_COORD_TYPE_SCREEN, nullptr)) {
                place = {rect->x, rect->y, rect->width, rect->height};
                g_free(rect);
            }
            g_object_unref(component);
        }
        return place;
    }

    /// How far the toolkit's places are from the screen's: zero when it gives screen places, the window's origin when
    /// it gives places inside the window (GTK 4).
    std::pair<int, int> offset(int pid, AtspiAccessible* window) {
        if (!origin) return {0, 0};
        const std::optional<std::pair<int, int>> at = origin(pid, take(atspi_accessible_get_name(window, nullptr)));
        if (!at) return {0, 0};
        const Rect place = extents(window);
        const int dx = at->first - place.x, dy = at->second - place.y;
        // Within a title bar's height of each other they are the same place.
        return std::abs(dx) <= 48 && std::abs(dy) <= 48 && (place.x != 0 || place.y != 0) ? std::make_pair(0, 0) : std::make_pair(dx, dy);
    }

    std::vector<Control> controls(const App& app) {
        if (!ready()) throw Error("The accessibility service (AT-SPI) is not answering, so Mason cannot read the app's controls. It is part of GNOME, KDE and most desktops; on a minimal system install at-spi2-core.");
        forget();
        std::vector<Control> found;
        each_window(app.pid, [&](AtspiAccessible* window) {
            AtspiStateSet* states = atspi_accessible_get_state_set(window);
            const bool showing = !states || atspi_state_set_contains(states, ATSPI_STATE_SHOWING) || atspi_state_set_contains(states, ATSPI_STATE_VISIBLE);
            if (states) g_object_unref(states);
            if (!showing) return false;
            const std::pair<int, int> shift = offset(app.pid, window);
            std::vector<std::pair<AtspiAccessible*, int>> queue = {{static_cast<AtspiAccessible*>(g_object_ref(window)), 0}};
            size_t visited = 0, at = 0;
            while (at < queue.size()) {
                auto [element, depth] = queue[at++];
                if (found.size() < 200 && visited++ < 4000) inspect(element, depth, shift, found, queue);
                g_object_unref(element);
            }
            return found.size() >= 200;
        });
        return found;
    }

    void act(const Control& control, const std::string& operation, const std::string& value) {
        const auto found = elements_.find(control.id);
        if (found == elements_.end()) throw Error("Call app_find first, then use the id of a control from it.");
        GError* error = nullptr;
        gboolean done = FALSE;
        if (operation == "press") {
            if (AtspiAction* action = atspi_accessible_get_action_iface(found->second)) {
                done = atspi_action_do_action(action, 0, &error);
                g_object_unref(action);
            }
        } else if (AtspiEditableText* editable = atspi_accessible_get_editable_text_iface(found->second)) {
            done = atspi_editable_text_set_text_contents(editable, value.c_str(), &error);
            g_object_unref(editable);
        }
        const std::string problem = error ? error->message : "";
        if (error) g_error_free(error);
        if (!done) throw Error("The app did not accept that" + (problem.empty() ? std::string() : " (" + problem + ")") + ". Call app_find again; it may have changed.");
    }

    /// Whether the control with keyboard focus in the process is a password box.
    bool focused_password(int pid) {
        bool password = false;
        each_window(pid, [&](AtspiAccessible* window) {
            std::vector<AtspiAccessible*> queue = {static_cast<AtspiAccessible*>(g_object_ref(window))};
            size_t at = 0;
            bool done = false;
            while (at < queue.size()) {
                AtspiAccessible* element = queue[at++];
                if (!done && at < 5000) {
                    AtspiStateSet* states = atspi_accessible_get_state_set(element);
                    if (states && atspi_state_set_contains(states, ATSPI_STATE_FOCUSED)) {
                        password = atspi_accessible_get_role(element, nullptr) == ATSPI_ROLE_PASSWORD_TEXT;
                        done = true;
                    }
                    if (states) g_object_unref(states);
                    const gint count = done ? 0 : std::min<gint>(atspi_accessible_get_child_count(element, nullptr), 400);
                    for (gint i = 0; i < count; i++) {
                        if (AtspiAccessible* child = atspi_accessible_get_child_at_index(element, i, nullptr)) queue.push_back(child);
                    }
                }
                g_object_unref(element);
            }
            return done;
        });
        return password;
    }

    /// The name of the deepest named thing at a screen point in the process's windows.
    std::string name_at(int pid, int x, int y) {
        std::string name;
        each_window(pid, [&](AtspiAccessible* window) {
            const std::pair<int, int> shift = offset(pid, window);
            AtspiAccessible* element = static_cast<AtspiAccessible*>(g_object_ref(window));
            for (int depth = 0; depth < 24 && element; depth++) {
                AtspiAccessible* inside = nullptr;
                if (AtspiComponent* component = atspi_accessible_get_component_iface(element)) {
                    inside = atspi_component_get_accessible_at_point(component, x - shift.first, y - shift.second, ATSPI_COORD_TYPE_SCREEN, nullptr);
                    g_object_unref(component);
                }
                if (!inside) break;
                const std::string named = take(atspi_accessible_get_name(inside, nullptr));
                if (!named.empty() && atspi_accessible_get_role(inside, nullptr) != ATSPI_ROLE_PASSWORD_TEXT) name = named;
                g_object_unref(element);
                element = inside;
            }
            if (element) g_object_unref(element);
            return !name.empty();
        });
        if (!name.empty()) return name;
        // Toolkits that do not answer "what is at this point" (GTK 4): the smallest named control whose bounds hold
        // the point, from a walk that leaves app_find's ids alone.
        std::map<std::string, AtspiAccessible*> kept;
        kept.swap(elements_);
        try {
            App app;
            app.pid = pid;
            long smallest = -1;
            for (const Control& control : controls(app)) {
                if (control.password || control.name.empty() || !control.bounds.contains(x, y)) continue;
                const long area = static_cast<long>(control.bounds.width) * control.bounds.height;
                if (smallest < 0 || area < smallest) {
                    smallest = area;
                    name = control.name;
                }
            }
        } catch (const std::exception&) {
        }
        forget();
        elements_.swap(kept);
        return name;
    }

private:
    void forget() {
        for (auto& [id, element] : elements_) g_object_unref(element);
        elements_.clear();
    }

    void inspect(AtspiAccessible* element, int depth, std::pair<int, int> shift, std::vector<Control>& controls, std::vector<std::pair<AtspiAccessible*, int>>& queue) {
        AtspiStateSet* states = atspi_accessible_get_state_set(element);
        const bool showing = !states || atspi_state_set_contains(states, ATSPI_STATE_SHOWING) || depth == 0;
        const bool editable = states && atspi_state_set_contains(states, ATSPI_STATE_EDITABLE);
        if (states) g_object_unref(states);
        if (!showing) return;
        const AtspiRole role = atspi_accessible_get_role(element, nullptr);
        Control control;
        control.role = take(atspi_accessible_get_role_name(element, nullptr));
        control.name = take(atspi_accessible_get_name(element, nullptr));
        control.password = role == ATSPI_ROLE_PASSWORD_TEXT;
        if (AtspiAction* action = atspi_accessible_get_action_iface(element)) {
            static const AtspiRole pressable[] = {ATSPI_ROLE_PUSH_BUTTON, ATSPI_ROLE_TOGGLE_BUTTON, ATSPI_ROLE_CHECK_BOX, ATSPI_ROLE_RADIO_BUTTON, ATSPI_ROLE_MENU_ITEM, ATSPI_ROLE_CHECK_MENU_ITEM,
                                                  ATSPI_ROLE_RADIO_MENU_ITEM, ATSPI_ROLE_LINK, ATSPI_ROLE_PAGE_TAB, ATSPI_ROLE_COMBO_BOX, ATSPI_ROLE_LIST_ITEM, ATSPI_ROLE_MENU};
            control.can_press = atspi_action_get_n_actions(action, nullptr) > 0 && std::find(std::begin(pressable), std::end(pressable), role) != std::end(pressable);
            g_object_unref(action);
        }
        if (AtspiEditableText* edit = atspi_accessible_get_editable_text_iface(element)) {
            control.can_set = editable || control.password;
            g_object_unref(edit);
        }
        const bool text_role = role == ATSPI_ROLE_TEXT || role == ATSPI_ROLE_ENTRY || control.password;
        const bool label_text = role == ATSPI_ROLE_LABEL || role == ATSPI_ROLE_STATIC || role == ATSPI_ROLE_HEADING || role == ATSPI_ROLE_STATUS_BAR;
        if ((control.can_set || label_text) && !control.password) {
            if (AtspiText* text = atspi_accessible_get_text_iface(element)) {
                control.value = take(atspi_text_get_text(text, 0, 2000, nullptr));
                g_object_unref(text);
            }
            if (label_text && control.value == control.name) control.value.clear();
        }
        if (control.can_press || control.can_set || text_role || role == ATSPI_ROLE_CANVAS || role == ATSPI_ROLE_DRAWING_AREA || (label_text && !(control.name.empty() && control.value.empty()))) {
            control.bounds = extents(element);
            control.bounds.x += shift.first;
            control.bounds.y += shift.second;
            control.id = "c" + std::to_string(controls.size() + 1);
            elements_[control.id] = static_cast<AtspiAccessible*>(g_object_ref(element));
            controls.push_back(control);
        }
        if (depth >= 32) return;
        const gint count = std::min<gint>(atspi_accessible_get_child_count(element, nullptr), 400);
        for (gint i = 0; i < count; i++) {
            if (AtspiAccessible* child = atspi_accessible_get_child_at_index(element, i, nullptr)) queue.push_back({child, depth + 1});
        }
    }

    bool started_ = false;
    std::map<std::string, AtspiAccessible*> elements_;
};

#else

class Accessibility {
public:
    std::function<std::optional<std::pair<int, int>>(int, const std::string&)> origin;
    std::vector<Control> controls(const App&) { throw Error("This build has no accessibility support (AT-SPI)."); }
    void act(const Control&, const std::string&, const std::string&) { throw Error("This build has no accessibility support (AT-SPI)."); }
    bool focused_password(int) { return false; }
    std::string name_at(int, int, int) { return ""; }
    std::optional<std::pair<int, std::string>> active() { return std::nullopt; }
};

#endif

// ---- X11 ----

#ifdef MASON_HAVE_XTEST

/// Mason's own connections, whose errors (a window that went away, a key someone else grabbed) are expected.
std::mutex errors_lock;
std::set<::Display*>& ours() {
    // Never destroyed: the driver may close a display while the program exits.
    static auto* set = new std::set<::Display*>();
    return *set;
}
/// How many keys X did not give to Mason, because another program has them.
std::atomic<unsigned> keys_refused{0};
XErrorHandler previous_handler = nullptr;
int on_error(::Display* display, XErrorEvent* event) {
    {
        std::lock_guard<std::mutex> guard(errors_lock);
        if (ours().count(display)) {
            if (event->request_code == X_GrabKey) keys_refused++;
            return 0;
        }
    }
    return previous_handler ? previous_handler(display, event) : 0;
}

::Display* open_display() {
    ::Display* display = XOpenDisplay(nullptr);
    if (!display) return nullptr;
    std::lock_guard<std::mutex> guard(errors_lock);
    static bool installed = false;
    if (!installed) {
        previous_handler = XSetErrorHandler(on_error);
        installed = true;
    }
    ours().insert(display);
    return display;
}

void close_display(::Display* display) {
    if (!display) return;
    {
        std::lock_guard<std::mutex> guard(errors_lock);
        ours().erase(display);
    }
    XCloseDisplay(display);
}

class X11Driver : public Driver {
public:
    X11Driver() {
        access_.origin = [this](int pid, const std::string& title) -> std::optional<std::pair<int, int>> {
            std::lock_guard<std::mutex> guard(lock_);
            if (!display_) return std::nullopt;
            std::optional<std::pair<int, int>> any;
            for (const Win& win : stack()) {
                if (win.pid != pid || !win.viewable) continue;
                const std::pair<int, int> at = client_origin(win.client);
                if (win.title == title) return at;
                if (!any) any = at;
            }
            return any;
        };
    }

    void set_home(const fs::path& home) override { home_ = home; }

    ~X11Driver() override {
        unwatch_escape();
        stop_owner();
        std::lock_guard<std::mutex> guard(lock_);
        close_display(display_);
    }

    std::string unavailable() override {
        std::lock_guard<std::mutex> guard(lock_);
        if (!display_) display_ = open_display();
        if (!display_) return "The X display could not be opened, so Mason cannot see the screen.";
        int event = 0, error = 0, major = 0, minor = 0;
        if (!XTestQueryExtension(display_, &event, &error, &major, &minor)) return "This X server has no XTest extension, so Mason cannot use the pointer and keys.";
        return "";
    }

    std::vector<Display> displays() override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        std::vector<Display> list;
        int count = 0;
        if (XRRMonitorInfo* monitors = XRRGetMonitors(display_, root(), True, &count)) {
            // The primary display first, then as the server numbers them.
            for (int pass = 0; pass < 2; pass++) {
                for (int i = 0; i < count; i++) {
                    if ((pass == 0) != static_cast<bool>(monitors[i].primary)) continue;
                    Display d;
                    d.x = monitors[i].x;
                    d.y = monitors[i].y;
                    d.width = monitors[i].width;
                    d.height = monitors[i].height;
                    if (d.width > 0 && d.height > 0) list.push_back(d);
                }
            }
            XRRFreeMonitors(monitors);
        }
        if (list.empty()) {
            XWindowAttributes attributes{};
            XGetWindowAttributes(display_, root(), &attributes);
            Display d;
            d.width = attributes.width;
            d.height = attributes.height;
            list.push_back(d);
        }
        return list;
    }

    Image capture(const Display& place, const std::function<bool(const App&)>& shown) override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        XImage* image = XGetImage(display_, root(), place.x, place.y, static_cast<unsigned>(place.width), static_cast<unsigned>(place.height), AllPlanes, ZPixmap);
        if (!image) throw Error("The screen could not be read.");
        Image out{place.width, place.height, {}};
        out.rgb.resize(static_cast<size_t>(place.width) * place.height * 3);
        const auto shift_of = [](unsigned long mask) { int s = 0; while (mask && !(mask & 1)) { mask >>= 1; s++; } return s; };
        const int rs = shift_of(image->red_mask), gs = shift_of(image->green_mask), bs = shift_of(image->blue_mask);
        const unsigned long rm = image->red_mask >> rs, gm = image->green_mask >> gs, bm = image->blue_mask >> bs;
        const bool fast = image->bits_per_pixel == 32 && image->byte_order == LSBFirst;
        for (int y = 0; y < place.height; y++) {
            char* to = out.rgb.data() + static_cast<size_t>(y) * place.width * 3;
            const uint32_t* row = reinterpret_cast<const uint32_t*>(image->data + static_cast<size_t>(y) * image->bytes_per_line);
            for (int x = 0; x < place.width; x++) {
                const unsigned long pixel = fast ? row[x] : XGetPixel(image, x, y);
                to[x * 3] = static_cast<char>(((pixel >> rs) & rm) * 255 / (rm ? rm : 1));
                to[x * 3 + 1] = static_cast<char>(((pixel >> gs) & gm) * 255 / (gm ? gm : 1));
                to[x * 3 + 2] = static_cast<char>(((pixel >> bs) & bm) * 255 / (bm ? bm : 1));
            }
        }
        XDestroyImage(image);
        // Windows of apps not allowed (and Mason's own) are covered, painting the stack bottom to top so a covered
        // window under an allowed one does not hide the allowed one (§3).
        std::vector<unsigned char> visible(static_cast<size_t>(place.width) * place.height, 1);
        for (const Win& win : stack()) {
            if (!win.viewable || win.pid <= 0) continue;
            const unsigned char show = shown(app_of(win)) ? 1 : 0;
            const int left = std::max(win.frame.x, place.x) - place.x, top = std::max(win.frame.y, place.y) - place.y;
            const int right = std::min(win.frame.x + win.frame.width, place.x + place.width) - place.x, bottom = std::min(win.frame.y + win.frame.height, place.y + place.height) - place.y;
            for (int y = top; y < bottom; y++) std::fill(visible.begin() + static_cast<long>(y) * place.width + left, visible.begin() + static_cast<long>(y) * place.width + right, show);
        }
        for (size_t i = 0; i < visible.size(); i++) {
            if (visible[i]) continue;
            out.rgb[i * 3] = out.rgb[i * 3 + 1] = out.rgb[i * 3 + 2] = static_cast<char>(0x3a);
        }
        return out;
    }

    std::optional<App> app_at(int x, int y) override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        const std::vector<Win> windows = stack();
        for (auto it = windows.rbegin(); it != windows.rend(); ++it) {
            if (!it->viewable || it->pid <= 0 || !it->frame.contains(x, y)) continue;
            return app_of(*it);
        }
        return std::nullopt;
    }

    std::optional<App> focused() override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        Window focus = 0;
        int revert = 0;
        XGetInputFocus(display_, &focus, &revert);
        const std::vector<Win> windows = stack();
        if (focus > PointerRoot) {
            // Up to the top-level window it is in.
            Window at = focus;
            for (int depth = 0; depth < 32; depth++) {
                Window root_back = 0, parent = 0, *children = nullptr;
                unsigned count = 0;
                if (!XQueryTree(display_, at, &root_back, &parent, &children, &count)) break;
                if (children) XFree(children);
                if (parent == root_back || parent == 0) break;
                at = parent;
            }
            for (const Win& win : windows) {
                if ((win.frame_window == at || win.client == focus) && win.pid > 0) return app_of(win);
            }
        }
        // With PointerRoot (no window manager) keys go to the window under the pointer.
        Window root_back = 0, child = 0;
        int rx = 0, ry = 0, wx = 0, wy = 0;
        unsigned mask = 0;
        XQueryPointer(display_, root(), &root_back, &child, &rx, &ry, &wx, &wy, &mask);
        for (auto it = windows.rbegin(); it != windows.rend(); ++it) {
            if (it->viewable && it->pid > 0 && it->frame.contains(rx, ry)) return app_of(*it);
        }
        return std::nullopt;
    }

    std::optional<App> find_app(const std::string& name) override {
        {
            std::lock_guard<std::mutex> guard(lock_);
            if (display_) {
                for (const Win& win : stack()) {
                    if (win.pid <= 0) continue;
                    const App app = app_of(win);
                    if (names_app(app, name)) return app;
                }
            }
        }
        return installed(name);
    }

    std::pair<int, int> pointer() override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        Window root_back = 0, child = 0;
        int rx = 0, ry = 0, wx = 0, wy = 0;
        unsigned mask = 0;
        XQueryPointer(display_, root(), &root_back, &child, &rx, &ry, &wx, &wy, &mask);
        return {rx, ry};
    }

    void move(int x, int y) override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        XTestFakeMotionEvent(display_, -1, x, y, CurrentTime);
        XSync(display_, False);
    }

    void button(int which, bool down) override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        // Without a window manager nothing gives a clicked window the keyboard, so the keys Mason types next would
        // go elsewhere: do what click-to-focus does. A window manager does this itself.
        if (which == 1 && down && !window_manager()) {
            Window root_back = 0, child = 0;
            int x = 0, y = 0, wx = 0, wy = 0;
            unsigned mask = 0;
            if (XQueryPointer(display_, root(), &root_back, &child, &x, &y, &wx, &wy, &mask)) {
                const std::vector<Win> windows = stack();
                for (auto it = windows.rbegin(); it != windows.rend(); ++it) {
                    if (!it->viewable || it->override_redirect || !it->frame.contains(x, y)) continue;
                    XSetInputFocus(display_, it->client, RevertToParent, CurrentTime);
                    break;
                }
            }
        }
        XTestFakeButtonEvent(display_, static_cast<unsigned>(which), down ? True : False, CurrentTime);
        XSync(display_, False);
    }

    void wheel(const std::string& direction, int notches) override {
        const int which = direction == "up" ? 4 : direction == "down" ? 5 : direction == "left" ? 6 : 7;
        for (int i = 0; i < notches; i++) {
            button(which, true);
            button(which, false);
            std::this_thread::sleep_for(std::chrono::milliseconds(25));
        }
    }

    void key(const std::string& name, bool down) override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        KeySym sym = XStringToKeysym(name.c_str());
        if (sym == NoSymbol) {
            const std::vector<uint32_t> points = code_points(name);
            if (points.size() == 1) sym = keysym_for(points[0]);
        }
        if (sym == NoSymbol) throw Error("There is no key named " + name + ".");
        if (sym == XK_Escape) {
            injecting_->store(true);
            // Mason's own Esc is for the app, and what the watch has does not get there: it lets go of the key first.
            for (int tries = 0; tries < 100 && down && holding_->load(); tries++) std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
        press_keysym(sym, down);
        if (sym == XK_Escape && !down) {
            const auto flag = injecting_;
            std::thread([flag] { std::this_thread::sleep_for(std::chrono::milliseconds(300)); flag->store(false); }).detach();
        }
    }

    void type(const std::string& text) override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        for (const uint32_t point : code_points(text)) {
            const KeySym sym = point == '\n' ? XK_Return : point == '\t' ? XK_Tab : keysym_for(point);
            press_keysym(sym, true);
            press_keysym(sym, false);
            std::this_thread::sleep_for(std::chrono::milliseconds(6));
        }
        reset_spare();
    }

    bool focus_is_password() override {
        const std::optional<App> app = focused();
        return app && access_.focused_password(app->pid);
    }

    std::string name_at(int x, int y) override {
        const std::optional<App> app = app_at(x, y);
        return app ? access_.name_at(app->pid, x, y) : "";
    }

    bool hide_except(const std::function<bool(const App&)>& keep) override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        const bool managed = window_manager();
        bool any = false;
        for (const Win& win : stack()) {
            if (!win.viewable || win.pid <= 0 || win.override_redirect) continue;
            const App app = app_of(win);
            if (keep(app)) continue;
            // With a window manager the window is minimised; without one it is unmapped, and mapped again after.
            if (managed) XIconifyWindow(display_, win.client, DefaultScreen(display_));
            else XUnmapWindow(display_, win.client);
            hidden_.push_back({win.client, app.id});
            any = true;
        }
        XSync(display_, False);
        if (any) std::this_thread::sleep_for(std::chrono::milliseconds(150));
        return true;
    }

    void unhide(const std::string& app_id) override {
        std::lock_guard<std::mutex> guard(lock_);
        if (!display_) return;
        for (auto it = hidden_.begin(); it != hidden_.end();) {
            if (it->second == app_id) {
                XMapWindow(display_, it->first);
                it = hidden_.erase(it);
            } else {
                ++it;
            }
        }
        XSync(display_, False);
    }

    void restore() override {
        std::lock_guard<std::mutex> guard(lock_);
        if (!display_) return;
        for (const auto& [window, id] : hidden_) XMapWindow(display_, window);
        hidden_.clear();
        XSync(display_, False);
    }

    std::string read_clipboard() override {
        std::lock_guard<std::mutex> guard(lock_);
        need();
        const Atom clipboard = XInternAtom(display_, "CLIPBOARD", False), utf8 = XInternAtom(display_, "UTF8_STRING", False), into = XInternAtom(display_, "MASON_CLIPBOARD", False);
        if (XGetSelectionOwner(display_, clipboard) == 0) return "";
        const Window window = XCreateSimpleWindow(display_, root(), 0, 0, 1, 1, 0, 0, 0);
        XConvertSelection(display_, clipboard, utf8, into, window, CurrentTime);
        XFlush(display_);
        std::string text;
        for (int tries = 0; tries < 100; tries++) {
            XEvent event;
            if (XCheckTypedWindowEvent(display_, window, SelectionNotify, &event)) {
                if (event.xselection.property != 0) {
                    Atom type = 0;
                    int format = 0;
                    unsigned long count = 0, after = 0;
                    unsigned char* data = nullptr;
                    if (XGetWindowProperty(display_, window, into, 0, 1 << 20, True, AnyPropertyType, &type, &format, &count, &after, &data) == Success && data) {
                        text.assign(reinterpret_cast<char*>(data), count * static_cast<unsigned long>(format / 8));
                        XFree(data);
                    }
                }
                break;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }
        XDestroyWindow(display_, window);
        return text;
    }

    void write_clipboard(const std::string& text) override {
        stop_owner();
        // A connection of its own holds the clipboard and answers other apps' requests until another app takes it.
        auto ready = std::make_shared<std::atomic<int>>(0);
        owner_stop_ = std::make_shared<std::atomic<bool>>(false);
        const auto stop = owner_stop_;
        owner_ = std::thread([text, ready, stop] {
            ::Display* display = open_display();
            if (!display) { ready->store(-1); return; }
            const Window window = XCreateSimpleWindow(display, DefaultRootWindow(display), 0, 0, 1, 1, 0, 0, 0);
            const Atom clipboard = XInternAtom(display, "CLIPBOARD", False), utf8 = XInternAtom(display, "UTF8_STRING", False), targets = XInternAtom(display, "TARGETS", False);
            XSetSelectionOwner(display, clipboard, window, CurrentTime);
            ready->store(XGetSelectionOwner(display, clipboard) == window ? 1 : -1);
            while (!stop->load()) {
                while (XPending(display)) {
                    XEvent event;
                    XNextEvent(display, &event);
                    if (event.type == SelectionClear) stop->store(true);
                    if (event.type != SelectionRequest) continue;
                    XSelectionRequestEvent& request = event.xselectionrequest;
                    XEvent reply{};
                    reply.xselection.type = SelectionNotify;
                    reply.xselection.display = request.display;
                    reply.xselection.requestor = request.requestor;
                    reply.xselection.selection = request.selection;
                    reply.xselection.target = request.target;
                    reply.xselection.time = request.time;
                    reply.xselection.property = request.property ? request.property : request.target;
                    if (request.target == targets) {
                        const Atom offered[] = {targets, utf8, XA_STRING};
                        XChangeProperty(display, request.requestor, reply.xselection.property, XA_ATOM, 32, PropModeReplace, reinterpret_cast<const unsigned char*>(offered), 3);
                    } else if (request.target == utf8 || request.target == XA_STRING) {
                        XChangeProperty(display, request.requestor, reply.xselection.property, request.target, 8, PropModeReplace, reinterpret_cast<const unsigned char*>(text.data()), static_cast<int>(text.size()));
                    } else {
                        reply.xselection.property = 0;
                    }
                    XSendEvent(display, request.requestor, False, 0, &reply);
                    XFlush(display);
                }
                pollfd wait{ConnectionNumber(display), POLLIN, 0};
                ::poll(&wait, 1, 100);
            }
            XDestroyWindow(display, window);
            close_display(display);
        });
        for (int tries = 0; tries < 100 && ready->load() == 0; tries++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
        if (ready->load() != 1) throw Error("The clipboard could not be written.");
    }

    bool watch_escape(std::function<void()> pressed) override {
        unwatch_escape();
        watch_stop_ = std::make_shared<std::atomic<bool>>(false);
        auto grabbed = std::make_shared<std::atomic<int>>(0);
        const auto stop = watch_stop_;
        const auto injecting = injecting_, holding = holding_;
        watcher_ = std::thread([pressed, stop, grabbed, injecting, holding, home = home_] {
            ::Display* display = open_display();
            if (!display) { grabbed->store(-1); return; }
            const Window root = DefaultRootWindow(display);
            const KeyCode escape = XKeysymToKeycode(display, XK_Escape);
            // X gives a key to one program only, so Esc goes with the computer: when another Mason takes that over, this one
            // lets go of the key, and the other one asks until it has it.
            while (!stop->load()) {
                const std::optional<Lock> user = lock_holder(home);
                const bool wanted = !injecting->load() && (!user || user->pid == static_cast<int>(getpid()));
                if (wanted && !holding->load()) {
                    holding->store(true);
                    const unsigned refused = keys_refused.load();
                    XGrabKey(display, escape, 0, root, True, GrabModeAsync, GrabModeAsync);
                    XSync(display, False);
                    if (keys_refused.load() == refused) {
                        // Esc stops the run whatever else is held: Caps Lock, Shift and so on, each asked for on its own. Many
                        // desktops use Alt+Esc or Ctrl+Esc themselves, and asked for "any modifier" X would give Mason none at all.
                        for (unsigned with = 1; with < 256; with++) XGrabKey(display, escape, with, root, True, GrabModeAsync, GrabModeAsync);
                        grabbed->store(1);
                    } else {
                        holding->store(false);
                    }
                } else if (!wanted && holding->load()) {
                    XUngrabKey(display, escape, AnyModifier, root);
                    XSync(display, False);
                    holding->store(false);
                }
                while (XPending(display)) {
                    XEvent event;
                    XNextEvent(display, &event);
                    if (event.type == KeyPress && event.xkey.keycode == escape && !injecting->load()) pressed();
                }
                pollfd wait{ConnectionNumber(display), POLLIN, 0};
                ::poll(&wait, 1, 100);
            }
            XUngrabKey(display, escape, AnyModifier, root);
            close_display(display);
            holding->store(false);
        });
        for (int tries = 0; tries < 100 && grabbed->load() == 0; tries++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
        return grabbed->load() >= 0;
    }

    void unwatch_escape() override {
        if (watch_stop_) watch_stop_->store(true);
        if (watcher_.joinable()) watcher_.join();
    }

    std::vector<Control> controls(const App& app) override { return access_.controls(app); }
    void act(const App&, const Control& control, const std::string& operation, const std::string& value) override { access_.act(control, operation, value); }

private:
    struct Win {
        Window frame_window = 0, client = 0;
        Rect frame;
        int pid = 0;
        std::string res_name, res_class, title;
        bool viewable = false, override_redirect = false;
    };

    std::mutex lock_;
    ::Display* display_ = nullptr;
    Accessibility access_;
    std::map<std::string, App> apps_;  ///< By pid and class: what each window's app is.
    std::vector<std::pair<Window, std::string>> hidden_;
    std::thread watcher_, owner_;
    std::shared_ptr<std::atomic<bool>> watch_stop_, owner_stop_;
    fs::path home_;
    std::shared_ptr<std::atomic<bool>> injecting_ = std::make_shared<std::atomic<bool>>(false), holding_ = std::make_shared<std::atomic<bool>>(false);
    KeyCode spare_ = 0;
    std::map<KeyCode, bool> shifted_;

    void need() {
        if (!display_) display_ = open_display();
        if (!display_) throw Error("The X display could not be opened, so Mason cannot see the screen.");
    }
    Window root() { return DefaultRootWindow(display_); }

    void stop_owner() {
        if (owner_stop_) owner_stop_->store(true);
        if (owner_.joinable()) owner_.join();
    }

    bool window_manager() {
        const Atom check = XInternAtom(display_, "_NET_SUPPORTING_WM_CHECK", True);
        if (check == 0) return false;
        Atom type = 0;
        int format = 0;
        unsigned long count = 0, after = 0;
        unsigned char* data = nullptr;
        const bool found = XGetWindowProperty(display_, root(), check, 0, 1, False, XA_WINDOW, &type, &format, &count, &after, &data) == Success && data && count == 1;
        if (data) XFree(data);
        return found;
    }

    int pid_of(Window window) {
        const Atom atom = XInternAtom(display_, "_NET_WM_PID", True);
        if (atom == 0) return 0;
        Atom type = 0;
        int format = 0;
        unsigned long count = 0, after = 0;
        unsigned char* data = nullptr;
        int pid = 0;
        if (XGetWindowProperty(display_, window, atom, 0, 1, False, XA_CARDINAL, &type, &format, &count, &after, &data) == Success && data && count == 1 && format == 32) pid = static_cast<int>(*reinterpret_cast<unsigned long*>(data));
        if (data) XFree(data);
        return pid;
    }

    bool has_state(Window window) {
        const Atom atom = XInternAtom(display_, "WM_STATE", True);
        if (atom == 0) return false;
        Atom type = 0;
        int format = 0;
        unsigned long count = 0, after = 0;
        unsigned char* data = nullptr;
        const bool found = XGetWindowProperty(display_, window, atom, 0, 0, False, AnyPropertyType, &type, &format, &count, &after, &data) == Success && type != 0;
        if (data) XFree(data);
        return found;
    }

    /// The app's own window inside a frame the window manager made, or the frame itself.
    Window client_of(Window frame, int depth = 0) {
        if (has_state(frame) || pid_of(frame) > 0) return frame;
        if (depth >= 3) return 0;
        Window root_back = 0, parent = 0, *children = nullptr;
        unsigned count = 0;
        Window found = 0;
        if (XQueryTree(display_, frame, &root_back, &parent, &children, &count)) {
            for (unsigned i = 0; i < count && !found; i++) found = client_of(children[i], depth + 1);
            if (children) XFree(children);
        }
        return found;
    }

    std::pair<int, int> client_origin(Window window) {
        int x = 0, y = 0;
        Window child = 0;
        XTranslateCoordinates(display_, window, root(), 0, 0, &x, &y, &child);
        return {x, y};
    }

    /// The top-level windows, bottom to top.
    std::vector<Win> stack() {
        std::vector<Win> list;
        Window root_back = 0, parent = 0, *children = nullptr;
        unsigned count = 0;
        if (!XQueryTree(display_, root(), &root_back, &parent, &children, &count)) return list;
        for (unsigned i = 0; i < count; i++) {
            XWindowAttributes attributes{};
            if (!XGetWindowAttributes(display_, children[i], &attributes)) continue;
            Win win;
            win.frame_window = children[i];
            win.frame = {attributes.x, attributes.y, attributes.width + 2 * attributes.border_width, attributes.height + 2 * attributes.border_width};
            win.viewable = attributes.map_state == IsViewable;
            win.override_redirect = attributes.override_redirect;
            win.client = client_of(children[i]);
            if (!win.client) {
                if (!win.viewable) continue;
                win.client = children[i];
            }
            win.pid = pid_of(win.client);
            if (win.pid <= 0 && win.client != children[i]) win.pid = pid_of(children[i]);
            XClassHint hint{};
            if (XGetClassHint(display_, win.client, &hint)) {
                win.res_name = hint.res_name ? hint.res_name : "";
                win.res_class = hint.res_class ? hint.res_class : "";
                if (hint.res_name) XFree(hint.res_name);
                if (hint.res_class) XFree(hint.res_class);
            }
            char* name = nullptr;
            if (XFetchName(display_, win.client, &name) && name) {
                win.title = name;
                XFree(name);
            }
            list.push_back(win);
        }
        if (children) XFree(children);
        return list;
    }

    /// A PNG of a window's own icon (_NET_WM_ICON), for an app without a .desktop icon; empty when it has none.
    std::string window_icon(Window window, const std::string& id) {
        const Atom property = XInternAtom(display_, "_NET_WM_ICON", True);
        if (property == 0) return "";
        Atom type = 0;
        int format = 0;
        unsigned long count = 0, after = 0;
        unsigned char* data = nullptr;
        if (XGetWindowProperty(display_, window, property, 0, 1 << 20, False, XA_CARDINAL, &type, &format, &count, &after, &data) != Success || !data) return "";
        // 32-bit properties come as longs: width, height, then width × height ARGB pixels, for each size.
        const unsigned long* values = reinterpret_cast<const unsigned long*>(data);
        size_t best = 0, best_width = 0, best_height = 0;
        for (size_t at = 0; at + 2 <= count;) {
            const size_t width = values[at], height = values[at + 1];
            if (width == 0 || height == 0 || at + 2 + width * height > count) break;
            const auto score = [](size_t size) { return size >= 32 ? size - 32 : (32 - size) * 4; };
            if (best_width == 0 || score(width) < score(best_width)) best = at, best_width = width, best_height = height;
            at += 2 + width * height;
        }
        std::string path;
        if (best_width > 0 && best_width <= 512) {
            // Drawn over the card's light background, as PNGs here carry no transparency.
            Image image{static_cast<int>(best_width), static_cast<int>(best_height), std::string(best_width * best_height * 3, '\0')};
            for (size_t i = 0; i < best_width * best_height; i++) {
                const unsigned long pixel = values[best + 2 + i];
                const unsigned alpha = (pixel >> 24) & 0xFF;
                for (int channel = 0; channel < 3; channel++) {
                    const unsigned value = (pixel >> (16 - 8 * channel)) & 0xFF;
                    image.rgb[i * 3 + static_cast<size_t>(channel)] = static_cast<char>((value * alpha + 0xF2 * (255 - alpha)) / 255);
                }
            }
            const fs::path folder = fs::temp_directory_path() / "mason-app-icons";
            std::error_code failure;
            fs::create_directories(folder, failure);
            const fs::path file = folder / (std::to_string(std::hash<std::string>{}(id)) + ".png");
            try {
                write_file_atomic(file, encode_png(image));
                path = file.string();
            } catch (const std::exception&) {
            }
        }
        XFree(data);
        return path;
    }

    App app_of(const Win& win) {
        const std::string key = std::to_string(win.pid) + "|" + win.res_class + "|" + win.res_name;
        if (const auto found = apps_.find(key); found != apps_.end()) return found->second;
        App app = app_for(win.pid, win.res_name, win.res_class, win.title);
        if (app.icon.empty()) app.icon = window_icon(win.client, app.id);
        apps_[key] = app;
        return app;
    }

    static std::vector<uint32_t> code_points(const std::string& text) {
        std::vector<uint32_t> out;
        for (size_t i = 0; i < text.size();) {
            const unsigned char c = static_cast<unsigned char>(text[i]);
            const int length = c < 0x80 ? 1 : (c >> 5) == 6 ? 2 : (c >> 4) == 14 ? 3 : (c >> 3) == 30 ? 4 : 1;
            uint32_t point = length == 1 ? c : length == 2 ? c & 0x1F : length == 3 ? c & 0x0F : c & 0x07;
            for (int k = 1; k < length && i + static_cast<size_t>(k) < text.size(); k++) point = (point << 6) | (static_cast<unsigned char>(text[i + static_cast<size_t>(k)]) & 0x3F);
            out.push_back(point);
            i += static_cast<size_t>(length);
        }
        return out;
    }

    static KeySym keysym_for(uint32_t point) {
        if ((point >= 0x20 && point <= 0x7E) || (point >= 0xA0 && point <= 0xFF)) return point;
        return 0x01000000 | point;
    }

    /// Presses or releases the key that makes `sym`, with Shift when it is the key's second level, or on a spare key
    /// mapped to it for the moment when no key makes it.
    void press_keysym(KeySym sym, bool down) {
        int min = 0, max = 0, per = 0;
        XDisplayKeycodes(display_, &min, &max);
        KeySym* map = XGetKeyboardMapping(display_, static_cast<KeyCode>(min), max - min + 1, &per);
        KeyCode code = 0;
        bool shift = false;
        KeyCode free_code = 0;
        for (int k = min; map && k <= max && !code; k++) {
            const KeySym* row = map + static_cast<size_t>(k - min) * per;
            bool empty = true;
            for (int level = 0; level < per; level++) empty = empty && row[level] == NoSymbol;
            if (empty && !free_code && k != spare_) free_code = static_cast<KeyCode>(k);
            if (per > 0 && row[0] == sym) code = static_cast<KeyCode>(k);
            else if (per > 1 && row[1] == sym) { code = static_cast<KeyCode>(k); shift = true; }
        }
        if (map) XFree(map);
        if (!code) {
            if (!spare_) spare_ = free_code;
            if (!spare_) throw Error("No free key is left to type that character.");
            KeySym pair[2] = {sym, sym};
            XChangeKeyboardMapping(display_, spare_, 2, pair, 1);
            XSync(display_, False);
            std::this_thread::sleep_for(std::chrono::milliseconds(40));
            code = spare_;
        }
        const KeyCode shift_code = XKeysymToKeycode(display_, XK_Shift_L);
        if (down) {
            shifted_[code] = shift;
            if (shift) XTestFakeKeyEvent(display_, shift_code, True, CurrentTime);
            XTestFakeKeyEvent(display_, code, True, CurrentTime);
        } else {
            XTestFakeKeyEvent(display_, code, False, CurrentTime);
            if (shifted_[code]) XTestFakeKeyEvent(display_, shift_code, False, CurrentTime);
            shifted_.erase(code);
        }
        XSync(display_, False);
        if (code == spare_ && !down) std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }

    void reset_spare() {
        if (!spare_) return;
        KeySym none[2] = {NoSymbol, NoSymbol};
        XChangeKeyboardMapping(display_, spare_, 2, none, 1);
        XSync(display_, False);
        spare_ = 0;
    }
};

#endif

// ---- Wayland: the desktop portals ----

#if defined(MASON_HAVE_GIO)

/// A portal request: the call, then its Response signal, waited for on a context of this thread's own.
class Portal {
public:
    Portal() {
        GError* error = nullptr;
        bus_ = g_bus_get_sync(G_BUS_TYPE_SESSION, nullptr, &error);
        if (error) {
            problem_ = error->message;
            g_error_free(error);
        }
        if (bus_) {
            std::string sender = g_dbus_connection_get_unique_name(bus_) ? g_dbus_connection_get_unique_name(bus_) + 1 : "";
            std::replace(sender.begin(), sender.end(), '.', '_');
            sender_ = sender;
        }
    }
    ~Portal() {
        if (bus_) g_object_unref(bus_);
    }
    GDBusConnection* bus() const { return bus_; }
    const std::string& problem() const { return problem_; }

    /// Calls a portal method whose last argument is an options a{sv} (built by `build` with the handle token
    /// added) and returns the Response's results, or throws with what went wrong. The user may need time to answer
    /// the portal's own dialog, so the wait is long.
    GVariant* request(const char* interface, const char* method, const std::function<GVariant*(GVariantBuilder* options)>& build, int seconds = 120) {
        if (!bus_) throw Error("The session bus is not reachable" + (problem_.empty() ? std::string(".") : ": " + problem_));
        const std::string token = "mason" + std::to_string(++counter_);
        const std::string path = "/org/freedesktop/portal/desktop/request/" + sender_ + "/" + token;
        GMainContext* context = g_main_context_new();
        g_main_context_push_thread_default(context);
        struct Answer {
            bool done = false;
            guint32 code = 2;
            GVariant* results = nullptr;
        } answer;
        const guint subscription = g_dbus_connection_signal_subscribe(
            bus_, "org.freedesktop.portal.Desktop", "org.freedesktop.portal.Request", "Response", path.c_str(), nullptr, G_DBUS_SIGNAL_FLAGS_NO_MATCH_RULE,
            [](GDBusConnection*, const gchar*, const gchar*, const gchar*, const gchar*, GVariant* parameters, gpointer data) {
                auto* into = static_cast<Answer*>(data);
                g_variant_get(parameters, "(u@a{sv})", &into->code, &into->results);
                into->done = true;
            },
            &answer, nullptr);
        GDBusMessage* unused = nullptr;
        (void)unused;
        GVariantBuilder options;
        g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
        g_variant_builder_add(&options, "{sv}", "handle_token", g_variant_new_string(token.c_str()));
        GVariant* parameters = build(&options);
        GError* error = nullptr;
        GVariant* reply = g_dbus_connection_call_sync(bus_, "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop", interface, method, parameters, nullptr, G_DBUS_CALL_FLAGS_NONE, -1, nullptr, &error);
        std::string failed;
        if (error) {
            failed = error->message;
            g_error_free(error);
        }
        if (reply) g_variant_unref(reply);
        const gint64 until = g_get_monotonic_time() + static_cast<gint64>(seconds) * G_USEC_PER_SEC;
        while (failed.empty() && !answer.done && g_get_monotonic_time() < until) g_main_context_iteration(context, FALSE), g_usleep(10000);
        g_dbus_connection_signal_unsubscribe(bus_, subscription);
        g_main_context_pop_thread_default(context);
        g_main_context_unref(context);
        if (!failed.empty()) throw Error(std::string("The desktop portal refused ") + method + ": " + failed);
        if (!answer.done) throw Error(std::string("The desktop portal did not answer ") + method + " in time.");
        if (answer.code != 0) {
            if (answer.results) g_variant_unref(answer.results);
            throw Error(answer.code == 1 ? "The user did not allow Mason to share the screen and use the keyboard and pointer." : std::string("The desktop portal could not ") + method + ".");
        }
        return answer.results;
    }

private:
    GDBusConnection* bus_ = nullptr;
    std::string sender_, problem_;
    int counter_ = 0;
};

class PortalDriver : public Driver {
public:
    void set_home(const fs::path& home) override { home_ = home; }

    std::string unavailable() override {
        std::lock_guard<std::mutex> guard(lock_);
        if (!session_.empty()) return "";
        try {
            begin();
        } catch (const std::exception& error) {
            return std::string("Computer use on Wayland needs the desktop's screen-share and remote-control portal, and it could not be started: ") + error.what();
        }
        return "";
    }

    std::vector<Display> displays() override {
        std::lock_guard<std::mutex> guard(lock_);
        std::vector<Display> list;
        for (const Stream& stream : streams_) list.push_back(stream.place);
        return list;
    }

    Image capture(const Display& place, const std::function<bool(const App&)>&) override {
#ifdef MASON_HAVE_PIXBUF
        GVariant* results = portal_.request("org.freedesktop.portal.Screenshot", "Screenshot", [](GVariantBuilder* options) {
            g_variant_builder_add(options, "{sv}", "interactive", g_variant_new_boolean(FALSE));
            return g_variant_new("(sa{sv})", "", options);
        });
        const gchar* uri = nullptr;
        std::string path;
        if (g_variant_lookup(results, "uri", "&s", &uri) && uri) {
            gchar* file = g_filename_from_uri(uri, nullptr, nullptr);
            if (file) path = file;
            g_free(file);
        }
        g_variant_unref(results);
        if (path.empty()) throw Error("The desktop did not give a screenshot.");
        GError* error = nullptr;
        GdkPixbuf* pixbuf = gdk_pixbuf_new_from_file(path.c_str(), &error);
        std::error_code failure;
        fs::remove(path, failure);  // the portal saved it for Mason; it is not the user's
        if (!pixbuf) {
            const std::string problem = error ? error->message : "unreadable";
            if (error) g_error_free(error);
            throw Error("The screenshot could not be read: " + problem);
        }
        Image whole{gdk_pixbuf_get_width(pixbuf), gdk_pixbuf_get_height(pixbuf), {}};
        const int channels = gdk_pixbuf_get_n_channels(pixbuf), stride = gdk_pixbuf_get_rowstride(pixbuf);
        const guchar* pixels = gdk_pixbuf_get_pixels(pixbuf);
        whole.rgb.resize(static_cast<size_t>(whole.width) * whole.height * 3);
        for (int y = 0; y < whole.height; y++) {
            for (int x = 0; x < whole.width; x++) {
                const guchar* from = pixels + static_cast<size_t>(y) * stride + static_cast<size_t>(x) * channels;
                char* to = whole.rgb.data() + (static_cast<size_t>(y) * whole.width + x) * 3;
                to[0] = static_cast<char>(from[0]);
                to[1] = static_cast<char>(from[1]);
                to[2] = static_cast<char>(from[2]);
            }
        }
        g_object_unref(pixbuf);
        // The screenshot is the whole desktop in logical pixels; the display is cut out of it, scaled to its size.
        int left = 0, top = 0;
        for (const Stream& stream : streams_) { left = std::min(left, stream.place.x); top = std::min(top, stream.place.y); }
        return crop(whole, place.x - left, place.y - top, place.width, place.height);
#else
        (void)place;
        throw Error("This build cannot read the desktop's screenshots (no gdk-pixbuf).");
#endif
    }

    std::optional<App> app_at(int, int) override { return focused(); }

    std::optional<App> focused() override {
        // Wayland does not tell apps where other windows are; the app with the active window is the one in use.
        const std::optional<std::pair<int, std::string>> active = access_.active();
        if (!active) return std::nullopt;
        return app_for(active->first, active->second, active->second, active->second);
    }

    std::optional<App> find_app(const std::string& name) override {
        if (const std::optional<App> app = focused(); app && names_app(*app, name)) return app;
        return installed(name);
    }

    std::pair<int, int> pointer() override { return pointer_; }

    void move(int x, int y) override {
        std::lock_guard<std::mutex> guard(lock_);
        const Stream* stream = stream_at(x, y);
        if (!stream) throw Error("That point is on no shared display.");
        call("NotifyPointerMotionAbsolute", g_variant_new("(oa{sv}udd)", session_.c_str(), nullptr, stream->node, static_cast<double>(x - stream->place.x), static_cast<double>(y - stream->place.y)));
        pointer_ = {x, y};
    }

    void button(int which, bool down) override {
        std::lock_guard<std::mutex> guard(lock_);
        const int code = which == 3 ? 0x111 : which == 2 ? 0x112 : 0x110;  // BTN_RIGHT, BTN_MIDDLE, BTN_LEFT
        call("NotifyPointerButton", g_variant_new("(oa{sv}iu)", session_.c_str(), nullptr, code, down ? 1u : 0u));
    }

    void wheel(const std::string& direction, int notches) override {
        std::lock_guard<std::mutex> guard(lock_);
        const unsigned axis = direction == "up" || direction == "down" ? 0 : 1;
        const int steps = direction == "up" || direction == "left" ? -notches : notches;
        call("NotifyPointerAxisDiscrete", g_variant_new("(oa{sv}ui)", session_.c_str(), nullptr, axis, steps));
    }

    void key(const std::string& name, bool down) override {
        std::lock_guard<std::mutex> guard(lock_);
        const int sym = keysym_of(name);
        if (!sym) throw Error("There is no key named " + name + ".");
        call("NotifyKeyboardKeysym", g_variant_new("(oa{sv}iu)", session_.c_str(), nullptr, sym, down ? 1u : 0u));
    }

    void type(const std::string& text) override {
        std::lock_guard<std::mutex> guard(lock_);
        for (size_t i = 0; i < text.size();) {
            const unsigned char c = static_cast<unsigned char>(text[i]);
            const int length = c < 0x80 ? 1 : (c >> 5) == 6 ? 2 : (c >> 4) == 14 ? 3 : 4;
            uint32_t point = length == 1 ? c : length == 2 ? c & 0x1F : length == 3 ? c & 0x0F : c & 0x07;
            for (int k = 1; k < length && i + static_cast<size_t>(k) < text.size(); k++) point = (point << 6) | (static_cast<unsigned char>(text[i + static_cast<size_t>(k)]) & 0x3F);
            i += static_cast<size_t>(length);
            const int sym = point == '\n' ? 0xff0d : point == '\t' ? 0xff09 : (point >= 0x20 && point <= 0x7E) || (point >= 0xA0 && point <= 0xFF) ? static_cast<int>(point) : static_cast<int>(0x01000000 | point);
            call("NotifyKeyboardKeysym", g_variant_new("(oa{sv}iu)", session_.c_str(), nullptr, sym, 1u));
            call("NotifyKeyboardKeysym", g_variant_new("(oa{sv}iu)", session_.c_str(), nullptr, sym, 0u));
            g_usleep(6000);
        }
    }

    bool focus_is_password() override {
        const std::optional<App> app = focused();
        return app && access_.focused_password(app->pid);
    }

    std::string name_at(int, int) override { return ""; }

    bool watch_escape(std::function<void()> pressed) override {
        // The GlobalShortcuts portal, where the desktop has it; otherwise the strip's Stop button stops the run.
        unwatch_escape();
        try {
            GVariant* created = portal_.request("org.freedesktop.portal.GlobalShortcuts", "CreateSession", [](GVariantBuilder* options) {
                g_variant_builder_add(options, "{sv}", "session_handle_token", g_variant_new_string("masonstop"));
                return g_variant_new("(a{sv})", options);
            });
            const gchar* handle = nullptr;
            if (g_variant_lookup(created, "session_handle", "&s", &handle) && handle) shortcut_session_ = handle;
            g_variant_unref(created);
            if (shortcut_session_.empty()) return false;
            const std::string session = shortcut_session_;
            GVariant* bound = portal_.request("org.freedesktop.portal.GlobalShortcuts", "BindShortcuts", [session](GVariantBuilder* options) {
                GVariantBuilder shortcut;
                g_variant_builder_init(&shortcut, G_VARIANT_TYPE_VARDICT);
                g_variant_builder_add(&shortcut, "{sv}", "description", g_variant_new_string("Stop Mason using the computer"));
                g_variant_builder_add(&shortcut, "{sv}", "preferred_trigger", g_variant_new_string("Escape"));
                GVariantBuilder list;
                g_variant_builder_init(&list, G_VARIANT_TYPE("a(sa{sv})"));
                g_variant_builder_add(&list, "(sa{sv})", "stop", &shortcut);
                return g_variant_new("(oa(sa{sv})sa{sv})", session.c_str(), &list, "", options);
            });
            g_variant_unref(bound);
            pressed_ = std::move(pressed);
            shortcut_signal_ = g_dbus_connection_signal_subscribe(
                portal_.bus(), "org.freedesktop.portal.Desktop", "org.freedesktop.portal.GlobalShortcuts", "Activated", "/org/freedesktop/portal/desktop", nullptr, G_DBUS_SIGNAL_FLAGS_NONE,
                [](GDBusConnection*, const gchar*, const gchar*, const gchar*, const gchar*, GVariant*, gpointer data) {
                    auto* self = static_cast<PortalDriver*>(data);
                    if (self->pressed_) self->pressed_();
                },
                this, nullptr);
            // The signal is delivered on the default main context: the app's, or a loop of Mason's own in the CLI.
            if (!g_main_context_is_owner(g_main_context_default()) && !g_main_context_acquire(g_main_context_default())) return true;
            g_main_context_release(g_main_context_default());
            loop_stop_ = std::make_shared<std::atomic<bool>>(false);
            const auto stop = loop_stop_;
            loop_ = std::thread([stop] {
                while (!stop->load()) {
                    if (g_main_context_acquire(g_main_context_default())) {
                        g_main_context_iteration(g_main_context_default(), FALSE);
                        g_main_context_release(g_main_context_default());
                    }
                    g_usleep(50000);
                }
            });
            return true;
        } catch (const std::exception&) {
            return false;
        }
    }

    void unwatch_escape() override {
        if (loop_stop_) loop_stop_->store(true);
        if (loop_.joinable()) loop_.join();
        if (shortcut_signal_ && portal_.bus()) g_dbus_connection_signal_unsubscribe(portal_.bus(), shortcut_signal_);
        shortcut_signal_ = 0;
        if (!shortcut_session_.empty() && portal_.bus()) {
            GVariant* reply = g_dbus_connection_call_sync(portal_.bus(), "org.freedesktop.portal.Desktop", shortcut_session_.c_str(), "org.freedesktop.portal.Session", "Close", nullptr, nullptr, G_DBUS_CALL_FLAGS_NONE, 2000, nullptr, nullptr);
            if (reply) g_variant_unref(reply);
        }
        shortcut_session_.clear();
    }

    std::vector<Control> controls(const App& app) override { return access_.controls(app); }
    void act(const App&, const Control& control, const std::string& operation, const std::string& value) override { access_.act(control, operation, value); }

    std::function<void()> pressed_;

private:
    struct Stream {
        guint32 node = 0;
        Display place;
    };
    std::mutex lock_;
    Portal portal_;
    Accessibility access_;
    fs::path home_;
    std::string session_, shortcut_session_;
    std::vector<Stream> streams_;
    std::pair<int, int> pointer_{0, 0};
    guint shortcut_signal_ = 0;
    std::thread loop_;
    std::shared_ptr<std::atomic<bool>> loop_stop_;

    const Stream* stream_at(int x, int y) const {
        for (const Stream& stream : streams_) {
            if (stream.place.contains(x, y)) return &stream;
        }
        return nullptr;
    }

    static int keysym_of(const std::string& name) {
        static const std::map<std::string, int> table = {
            {"Return", 0xff0d}, {"Tab", 0xff09}, {"Escape", 0xff1b}, {"BackSpace", 0xff08}, {"Delete", 0xffff}, {"Insert", 0xff63}, {"Home", 0xff50}, {"End", 0xff57},
            {"Prior", 0xff55}, {"Next", 0xff56}, {"Left", 0xff51}, {"Up", 0xff52}, {"Right", 0xff53}, {"Down", 0xff54}, {"Menu", 0xff67}, {"Print", 0xff61},
            {"Control_L", 0xffe3}, {"Shift_L", 0xffe1}, {"Alt_L", 0xffe9}, {"Super_L", 0xffeb}, {"space", 0x20}, {"minus", 0x2d}, {"plus", 0x2b}, {"equal", 0x3d},
            {"comma", 0x2c}, {"period", 0x2e}, {"slash", 0x2f}};
        if (const auto found = table.find(name); found != table.end()) return found->second;
        if (name.size() >= 2 && name[0] == 'F' && std::all_of(name.begin() + 1, name.end(), [](unsigned char c) { return std::isdigit(c); })) return 0xffbe + std::stoi(name.substr(1)) - 1;
        if (name.size() == 1) return static_cast<unsigned char>(name[0]);
        return 0;
    }

    void call(const char* method, GVariant* parameters) {
        GError* error = nullptr;
        GVariant* reply = g_dbus_connection_call_sync(portal_.bus(), "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop", "org.freedesktop.portal.RemoteDesktop", method, parameters, nullptr, G_DBUS_CALL_FLAGS_NONE, 5000, nullptr, &error);
        if (reply) g_variant_unref(reply);
        if (error) {
            const std::string problem = error->message;
            g_error_free(error);
            throw Error("The desktop portal did not take the input: " + problem);
        }
    }

    /// One RemoteDesktop session with the displays shared through ScreenCast, asked for once; the portal's restore
    /// token is kept so later sessions ask less (§5).
    void begin() {
        GVariant* created = portal_.request("org.freedesktop.portal.RemoteDesktop", "CreateSession", [](GVariantBuilder* options) {
            g_variant_builder_add(options, "{sv}", "session_handle_token", g_variant_new_string("masoncomputer"));
            return g_variant_new("(a{sv})", options);
        });
        const gchar* handle = nullptr;
        std::string session;
        if (g_variant_lookup(created, "session_handle", "&s", &handle) && handle) session = handle;
        g_variant_unref(created);
        if (session.empty()) throw Error("the portal made no session");
        std::string token;
        std::error_code failure;
        if (!home_.empty() && fs::exists(home_ / "computer-use-portal-token", failure)) token = trim(read_file(home_ / "computer-use-portal-token"));
        g_variant_unref(portal_.request("org.freedesktop.portal.RemoteDesktop", "SelectDevices", [&](GVariantBuilder* options) {
            g_variant_builder_add(options, "{sv}", "types", g_variant_new_uint32(3));  // keyboard and pointer
            g_variant_builder_add(options, "{sv}", "persist_mode", g_variant_new_uint32(2));
            if (!token.empty()) g_variant_builder_add(options, "{sv}", "restore_token", g_variant_new_string(token.c_str()));
            return g_variant_new("(oa{sv})", session.c_str(), options);
        }));
        g_variant_unref(portal_.request("org.freedesktop.portal.ScreenCast", "SelectSources", [&](GVariantBuilder* options) {
            g_variant_builder_add(options, "{sv}", "types", g_variant_new_uint32(1));  // monitors
            g_variant_builder_add(options, "{sv}", "multiple", g_variant_new_boolean(TRUE));
            return g_variant_new("(oa{sv})", session.c_str(), options);
        }));
        GVariant* started = portal_.request("org.freedesktop.portal.RemoteDesktop", "Start", [&](GVariantBuilder* options) { return g_variant_new("(osa{sv})", session.c_str(), "", options); }, 300);
        const gchar* restore = nullptr;
        if (g_variant_lookup(started, "restore_token", "&s", &restore) && restore && !home_.empty()) write_file_atomic(home_ / "computer-use-portal-token", std::string(restore) + "\n");
        GVariant* streams = g_variant_lookup_value(started, "streams", G_VARIANT_TYPE("a(ua{sv})"));
        streams_.clear();
        if (streams) {
            GVariantIter iter;
            g_variant_iter_init(&iter, streams);
            guint32 node = 0;
            GVariant* properties = nullptr;
            while (g_variant_iter_next(&iter, "(u@a{sv})", &node, &properties)) {
                Stream stream;
                stream.node = node;
                gint32 x = 0, y = 0, w = 0, h = 0;
                g_variant_lookup(properties, "position", "(ii)", &x, &y);
                g_variant_lookup(properties, "size", "(ii)", &w, &h);
                stream.place.x = x;
                stream.place.y = y;
                stream.place.width = w;
                stream.place.height = h;
                if (w > 0 && h > 0) streams_.push_back(stream);
                g_variant_unref(properties);
            }
            g_variant_unref(streams);
        }
        g_variant_unref(started);
        if (streams_.empty()) throw Error("no display was shared");
        session_ = session;
    }
};

#endif

}  // namespace

std::string icon_of(const std::string& app_id) {
    for (const Entry& entry : entries()) {
        if (entry.id == app_id) return entry.icon;
    }
    return "";
}

std::shared_ptr<Driver> system() {
    static std::mutex lock;
    // Kept until the process ends and never destroyed at exit: its threads and displays end with the process, and
    // the libraries it uses (AT-SPI, GIO) may already be gone by the time static objects are destroyed.
    static auto* kept = new std::shared_ptr<Driver>();
    std::shared_ptr<Driver>& shared = *kept;
    std::lock_guard<std::mutex> guard(lock);
    if (shared) return shared;
    const char* type = std::getenv("XDG_SESSION_TYPE");
    const char* wayland = std::getenv("WAYLAND_DISPLAY");
    const bool on_wayland = (type && std::string(type) == "wayland") || (wayland && *wayland && !(type && std::string(type) == "x11"));
#if defined(MASON_HAVE_GIO)
    if (on_wayland) return shared = std::make_shared<PortalDriver>();
#endif
#ifdef MASON_HAVE_XTEST
    if (!on_wayland) return shared = std::make_shared<X11Driver>();
#endif
    (void)on_wayland;
    return nullptr;
}

}  // namespace mason::computer
