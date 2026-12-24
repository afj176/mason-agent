// Computer use (docs/design/computer-use.md): the model sees the screen and uses the apps the user allows, one app at
// a time, the first time it needs each. The engine here is the same on X11 and Wayland; a Driver does the seeing and
// the input for the session the user is in (X11: XGetImage + XTest; Wayland: the desktop portals).
#pragma once
#include <atomic>
#include <functional>
#include <mutex>
#include <set>

#include "model.hpp"
#include "util.hpp"

namespace mason::computer {

/// What the model may do in an app (§4.2): view only for browsers, click only for terminals and code editors.
enum class Level { Full, Click, View };

/// A running (or installed) app, as the operating system records it.
struct App {
    std::string id;    ///< The .desktop file id (org.gnome.TextEditor.desktop), else the executable's path (§11.1).
    std::string name;  ///< What the desktop shows.
    /// The app's icon: an icon-theme name from its .desktop file, or the path of a PNG made from its window's icon,
    /// or empty (the app shows its first letter).
    std::string icon;
    Level level = Level::Full;
    std::string warning;  ///< One of the three warnings (§11.4), or empty.
    int pid = 0;
    bool mason = false;     ///< One of Mason's own windows.
    bool elevated = false;  ///< Runs as another user (root) than Mason.
};

/// The settings file computer-use.json (§11.1). A missing file means all defaults.
struct Settings {
    struct Entry {
        std::string id, name;
    };
    bool enabled = false;
    std::vector<Entry> always_allowed, denied;
    bool show_hidden_after = true;
    /// Off, and no apps, when they can't be read; `problem` says so then, and `to_change` and `save` refuse.
    static Settings load(const fs::path& home);
    static Settings to_change(const fs::path& home);
    static std::string problem(const fs::path& home);
    void save(const fs::path& home) const;
    bool is_always(const std::string& id) const;
    bool is_denied(const std::string& id) const;
};

// ---- the words (§11.3, §11.4) ----
inline constexpr const char* kOff = "Computer use is off. The user can turn it on in Settings › Computer use (or /computer on).";
inline constexpr const char* kPassword = "Didn't type into a password box. Ask the user to type it, then continue.";
inline constexpr const char* kMasonItself = "Mason can't use its own window.";
inline constexpr const char* kStopped = "Stopped: the user pressed Esc.";
inline constexpr const char* kBusy = "Another session is using the computer.";
/// Its answers. Wait is the last, which is what Esc and closing a question pick.
inline constexpr const char* kTakeOver = "Stop it and continue";
inline constexpr const char* kWait = "Wait";
inline constexpr const char* kWarnCommands = "Can run commands on your computer.";
inline constexpr const char* kWarnFiles = "Can open, change, or delete any file, and run apps and scripts.";
inline constexpr const char* kWarnSettings = "Can change system settings.";
inline constexpr const char* kAllowSession = "Allow for this session";
inline constexpr const char* kAllowAlways = "Always allow";
inline constexpr const char* kDeny = "Deny";
inline constexpr const char* kSettingsSwitch = "Let Mason use apps on this computer";
inline constexpr const char* kSettingsDetail = "Mason sees the screen and clicks and types in apps you allow. It asks before using each app.";
inline constexpr const char* kShowHidden = "Show hidden apps again when Mason finishes";
inline constexpr const char* kShowHiddenDetail = "Other apps are hidden while Mason works, so it only sees the ones you allowed.";
inline constexpr const char* kDeniedDetail = "Mason never asks for these.";
inline constexpr const char* kClipboardAsk = "Let Mason read the clipboard?";
std::string not_allowed(const std::string& app);
std::string denied(const std::string& app);
std::string view_only(const std::string& app);
std::string click_only(const std::string& app);
std::string elevated(const std::string& app);
std::string screen_changed(int x, int y);
std::string outside(int x, int y);
/// "Outlook is in front now, not Paint. Take a new screenshot."; `now` is empty when nothing is.
std::string in_front_instead(const std::string& app, const std::string& now);
/// " Mason stopped after 32 of 300 characters.", or nothing when it had not begun.
std::string stopped_after(size_t done, size_t all, const std::string& what);
/// "Let Mason use Paint?"
std::string ask_title(const std::string& app);
/// The card's limit line for a level, or empty for Full.
std::string limit_line(const App& app);
/// "Mason is using Paint"
std::string strip_text(const std::string& app);
/// "● Mason is using Paint · Esc to stop"
std::string status_line(const std::string& app);

/// The level and warning an app's .desktop Categories and MimeType give it (§4.2): WebBrowser is view only;
/// TerminalEmulator, Development or IDE is click only; a folder handler, a terminal or code editor and the system
/// settings app carry a warning.
void classify(App& app, const std::string& categories, const std::string& mime_types);

// ---- session allowances (in memory only, §4.1) ----
void allow_for_session(const std::string& session, const App& app);
bool allowed_for_session(const std::string& session, const std::string& app_id);
std::vector<App> session_apps(const std::string& session);
void forget_session(const std::string& session);
/// The first read_clipboard of a session asks (§4.6).
bool clipboard_allowed(const std::string& session);
void allow_clipboard(const std::string& session);

// ---- pictures ----
struct Image {
    int width = 0, height = 0;
    std::string rgb;  ///< 8-bit RGB, rows top to bottom.
};
/// A PNG of the picture (zlib-compressed when the build has zlib).
std::string encode_png(const Image& image);
/// Scales down to fit inside width × height keeping the shape; never up (§3).
Image fit(const Image& image, int width, int height);
Image crop(const Image& image, int x, int y, int width, int height);
/// The mean absolute difference (0–255) of a 64×64 patch around (x, y) in two pictures of the same size (§11.5).
double patch_difference(const Image& a, const Image& b, int x, int y);
std::string base64(const std::string& data);

struct Rect {
    int x = 0, y = 0, width = 0, height = 0;
    bool contains(int px, int py) const { return px >= x && py >= y && px < x + width && py < y + height; }
};

/// A display as the OS numbers them, in physical pixels of the whole desktop.
struct Display : Rect {};

/// A control of an app (app_find), with its place on the screen.
struct Control {
    std::string id, role, name, value;
    bool can_press = false, can_set = false, password = false;
    Rect bounds;  ///< Screen pixels.
};

/// The operating system side: pictures, input, which app is where, and the app's accessibility tree.
class Driver {
public:
    virtual ~Driver() = default;
    /// Why the computer cannot be used right now (no display, no portal session), or empty.
    virtual std::string unavailable() = 0;
    /// Where the driver keeps what it must remember between sessions (the Wayland portal's restore token), and where the
    /// lock says who uses the computer.
    virtual void set_home(const fs::path&) {}
    virtual std::vector<Display> displays() = 0;
    /// The display in physical pixels, with every window `shown` refuses covered.
    virtual Image capture(const Display& display, const std::function<bool(const App&)>& shown) = 0;
    /// The app whose window is at a screen point, or nothing (the desktop).
    virtual std::optional<App> app_at(int x, int y) = 0;
    /// The app with keyboard focus.
    virtual std::optional<App> focused() = 0;
    /// An app by name or id: running ones first, then installed ones.
    virtual std::optional<App> find_app(const std::string& name) = 0;
    virtual std::pair<int, int> pointer() = 0;
    virtual void move(int x, int y) = 0;
    /// 1 left, 2 middle, 3 right.
    virtual void button(int which, bool down) = 0;
    virtual void wheel(const std::string& direction, int notches) = 0;
    /// An X keysym name ("Return", "Control_L", "s").
    virtual void key(const std::string& keysym, bool down) = 0;
    virtual void type(const std::string& text) = 0;
    /// Whether the focused control is a password field.
    virtual bool focus_is_password() { return false; }
    /// The accessible name of what is at a screen point, for the step line ("Clicked Save"), or empty.
    virtual std::string name_at(int, int) { return ""; }
    /// Minimises the windows of every other app (not Mason's); returns false where this desktop cannot.
    virtual bool hide_except(const std::function<bool(const App&)>&) { return false; }
    virtual void unhide(const std::string&) {}
    virtual void restore() {}
    virtual std::string read_clipboard() { throw Error("This desktop's clipboard cannot be read."); }
    virtual void write_clipboard(const std::string&) { throw Error("This desktop's clipboard cannot be written."); }
    /// Calls `pressed` when the user presses Esc anywhere, until unwatch_escape. False where it cannot.
    virtual bool watch_escape(std::function<void()>) { return false; }
    virtual void unwatch_escape() {}
    virtual std::vector<Control> controls(const App&) { throw Error("This desktop's accessibility service is not answering."); }
    virtual void act(const App&, const Control&, const std::string&, const std::string&) { throw Error("This desktop's accessibility service is not answering."); }
};

/// The icon of an app by id, from its .desktop file (an icon-theme name or a file path), or empty.
std::string icon_of(const std::string& app_id);

/// This computer's driver: X11 or Wayland as the session is, or null when this build has neither.
std::shared_ptr<Driver> system();

/// Key names the same on every platform (§1): "ctrl+s" → {"Control_L", "s"}; on Linux cmd is Ctrl.
std::vector<std::string> keysyms(const std::string& chord);
/// "ctrl+s" → "Ctrl+S" for the step line.
std::string key_label(const std::string& chord);
/// The text in the pieces it is typed in: a few characters each, a Tab or Enter always the last of its piece, since what
/// is in front, or which field, can change after one (docs/design/review-fixes.md §23).
std::vector<std::string> typed_pieces(const std::string& text);
/// Enter, Tab and Esc are how one leaves a password box; any other key would type into it.
bool leaves_password_box(const std::vector<std::string>& keys);

// ---- the tools ----
/// The four tools (§11.2): none while computer use is off; at Plan only looking.
std::vector<ToolSpec> tools(bool enabled, bool plan);
bool is_tool(const std::string& name);

/// The lock file computer-use.lock (§4.5): who uses the computer now.
struct Lock {
    int pid = 0;
    std::string session;
};
std::optional<Lock> lock_holder(const fs::path& home);
/// Takes the computer for a session when no other has it. With `force` ("Stop it and continue") it is taken from the
/// session that has it, which finds out before its next step.
bool take_lock(const fs::path& home, const std::string& session, bool force = false);
/// Whether the session still has it: another one may have taken it over.
bool holds_lock(const fs::path& home, const std::string& session);
void release_lock(const fs::path& home, const std::string& session);

/// What one `computer` call did, for the model and for the thread.
struct Outcome {
    std::string text;                ///< One line per action, then the screen line (§11.3).
    std::vector<std::string> steps;  ///< The thread's step lines (§11.4); a refusal starts with "✕ ".
    std::string png;                 ///< The final picture, when there is one.
    int width = 0, height = 0;
    std::string app;                 ///< The app the call worked in, for "Used {App} · n steps".
    int done = 0, failed = 0;        ///< Actions run, and actions that failed (records).
    bool stopped = false;            ///< The user pressed Esc.
    bool busy = false;               ///< Another session holds the computer.
};

/// One request's use of the computer: the lock, the latest screenshot and its scale, the display picked, the apps
/// hidden, the Esc watch and the strip. Made at the first computer call of a request and finished when the request ends.
class Run {
public:
    /// `asker` asks the user a question with choices and returns the chosen index (or -1 for none).
    using Ask = std::function<int(const std::string& title, const std::string& detail, const std::vector<std::string>& choices)>;
    /// The icon of the app being asked about, for the ask card (board A); empty for other questions.
    std::string asking_icon;
    /// `using_app` is told the app Mason is using (empty when it stops), for the strip and the CLI status line.
    Run(std::shared_ptr<Driver> driver, fs::path home, std::string session, Ask ask, std::function<void(const std::string&)> using_app);
    ~Run();
    Run(const Run&) = delete;
    Run& operator=(const Run&) = delete;

    /// Runs a `computer` call. `plan` allows only looking; `images` says whether the model reads pictures.
    Outcome computer(const json& arguments, bool plan, bool images, const CancelToken& cancel);
    /// app_find: controls with their centres in screenshot pixels.
    std::string find(const json& arguments, const std::string& session_unused = "");
    /// app_act: press or set a control from the latest app_find. Returns the step line in `step`.
    std::string act(const json& arguments, bool plan, std::string& step, const CancelToken& cancel = nullptr);
    /// request_app_access, answered from the lists or by asking. `allowed_level` says what was granted.
    std::string request(const json& arguments, bool unattended, std::string& step, std::string& app_name);
    /// Shows the hidden apps again (when the settings say so), stops watching Esc, lets go of the computer and hides the
    /// strip.
    void finish();
    bool esc_pressed() const { return escaped_->load(); }
    /// Called when the user presses Esc: the agent stops the run.
    std::function<void()> on_escape;
    /// Told when the run waits for another session to be done with the computer, and when it goes on.
    std::function<void(const std::string&)> on_status;
    /// The app Mason is using now, for the strip.
    const std::string& using_app() const { return strip_app_; }
    /// How many screenshots this run saved, for shot-NNNN.png.
    fs::path shots_folder;
    std::string last_shot;  ///< The path of the latest saved screenshot.

private:
    std::shared_ptr<Driver> driver_;
    fs::path home_;
    std::string session_;
    Ask ask_;
    std::function<void(const std::string&)> using_;
    Settings settings_;
    std::vector<Display> displays_;
    size_t display_ = 0;
    Image frame_;       ///< The latest screenshot as the model saw it.
    double scale_ = 1;  ///< frame pixels per screen pixel.
    bool hidden_ = false, watching_ = false, started_ = false;
    std::string strip_app_;
    std::shared_ptr<std::atomic<bool>> escaped_ = std::make_shared<std::atomic<bool>>(false);
    std::vector<Control> controls_;
    std::optional<App> controls_app_;
    bool allowed(const App& app) const;
    /// Whether an app's window may show in a screenshot.
    bool shows(const App& app) const;
    /// Before each call that acts: the computer is this session's until the request ends, unless another one takes it
    /// over. False when it stays with the session that has it.
    bool take_turn(const CancelToken& cancel);
    /// Once it is this session's: hides the other apps and listens for Esc.
    void start();
    Image capture_frame();
    std::pair<int, int> to_screen(int x, int y) const;
    std::pair<int, int> to_frame(int x, int y) const;
    void tell(const std::string& app);
    std::string save_shot(const std::string& png);
};

/// /computer in the CLI: on, off, forget NAME, deny NAME, or the state.
std::string command(const std::string& rest, const fs::path& home);
/// The thread's label for a run of computer steps: "Used Paint · 3 steps".
std::string used_label(const std::string& app, size_t steps);

}  // namespace mason::computer
