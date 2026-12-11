// Design in Mason (docs/design/design-tools.md): designs are files under design/, and DesignState is the one model of
// them that the app's Design tab, the thread's cards, the message box chips and the mason CLI all read. It is rebuilt
// from the files; nothing in it is a second source of truth (§9.1).
#pragma once
#include <map>
#include <mutex>

#include "session.hpp"
#include "workspace.hpp"

namespace mason::design {

/// One frame: an .html or .svg file under design/ (§2).
struct Frame {
    std::string path;          ///< relative to the project: "design/home.html"
    int width = 1440, height = 900;
    std::string kind = "page";  ///< page, slide or svg
    std::string deck;          ///< the folder for slides ("design/pitch"), else empty
    std::string variant_of;    ///< for name.vN.html, the original's path, else empty
    /// The frame's name as people read it: its path under the design folder ("home.html", "pitch/01-title.html").
    std::string name() const;
    /// The file name its rendered picture gets: "home", "pitch-01-title".
    std::string stem() const;
    std::string size() const { return std::to_string(width) + "×" + std::to_string(height); }
};

struct Token {
    std::string name, value;
    std::string kind;  ///< color, length, number or other
};

struct Knob {
    std::string label, variable, value, kind;
    double min = 0, max = 0;
    std::string source;  ///< frame or tokens
};

/// The design system in use: DESIGN.md and tokens.css in the design folder, or in a folder under it.
struct System {
    std::string folder;  ///< "design" or "design/brand"
    std::string name;    ///< DESIGN.md's first heading without "design system", else the folder name
    bool has_doc = false, has_tokens = false;
    std::string doc_path() const { return folder + "/DESIGN.md"; }
    std::string tokens_path() const;
    std::string tokens_file;  ///< the token stylesheet found (tokens.css, or another .css of custom properties)
};

/// A variant helper the host started (§4.5).
struct VariantRun {
    std::string frame, file, helper_id, state;  ///< state: running, done or failed
};

/// What the files say, at one moment.
struct Snapshot {
    std::string folder = "design";  ///< "design", or "designs" for a doop export
    bool exists = false;            ///< the folder is there
    std::vector<Frame> frames;
    std::optional<System> system;
    std::vector<std::string> systems;  ///< every system folder found, the chosen one included
    std::vector<Token> tokens;
    const Frame* find(const std::string& path_or_name) const;
    /// The frames of one deck, in order.
    std::vector<Frame> deck(const std::string& folder) const;
};

// ---- reading the files ------------------------------------------------------------------------------------------

/// Presets (§2).
struct Preset {
    const char* name;
    int width, height;
};
const std::vector<Preset>& presets();
/// "1440x900" or "1440×900" → {1440, 900}; nothing when it is not a size.
std::optional<std::pair<int, int>> parse_size(const std::string& text);
/// A frame's size from its text: the mason:frame meta, else the SVG's viewBox / width / height, else 1920×1080 for a
/// slide and 1440×900 for anything else.
std::pair<int, int> frame_size(const std::string& text, bool svg, bool slide);
/// The custom properties a stylesheet declares, each once (the first wins).
std::vector<Token> tokens_of(const std::string& css);
std::string token_kind(const std::string& value);
/// A frame's own knobs: `--name: value; /* knob: Label, min–max */`.
std::vector<Knob> frame_knobs(const std::string& text);
/// DESIGN.md's display name: its first "# " heading without "design system", else `folder_name`.
std::string system_name(const std::string& design_md, const std::string& folder_name);
/// The design folder of a project: design/, else designs/ (a doop export), else design/ (not there yet).
std::string folder_of(const std::string& project);
/// Reads everything from the files. `chosen` is the system folder picked in the tab, or empty for the default.
Snapshot read(const std::string& project, const std::string& chosen = "");
/// True for a path under the design folder that is a frame (an .html or .svg outside old/, assets/ and ds*/).
bool is_frame_path(const std::string& path, const std::string& folder = "design");
/// True when `path` is in the design folder.
bool in_design(const std::string& path);

/// The system picked in the tab for a project, saved in the data home; empty for the default.
std::string chosen_system(const fs::path& home, const std::string& project);
void choose_system(const fs::path& home, const std::string& project, const std::string& folder);

// ---- the one state ---------------------------------------------------------------------------------------------

/// One design state per project (§9.1). It watches the design folder (inotify, debounced to 80 ms) and raises one
/// change event with the paths that changed; a model's write raises it directly too (announce). Listeners are called
/// on the thread that noticed the change: the app moves to its main loop itself.
class DesignState {
public:
    using Listener = std::function<void(const std::vector<std::string>& paths)>;
    DesignState(const std::string& project, const fs::path& home = data_home(), bool watch = true);
    ~DesignState();
    DesignState(const DesignState&) = delete;
    DesignState& operator=(const DesignState&) = delete;

    const std::string& project() const { return project_; }
    std::shared_ptr<const Snapshot> now() const;
    /// Reads the files again and tells every listener which paths changed.
    void reload(const std::vector<std::string>& paths = {});
    int listen(Listener listener);
    void unlisten(int id);

    /// The focused frame, or empty.
    std::string focus() const;
    void set_focus(const std::string& path);
    /// Frames being written right now, each with the text written so far when the model streams it.
    std::map<std::string, std::string> drawing() const;
    void set_drawing(const std::string& path, const std::string& partial);
    void end_drawing(const std::string& path);
    /// Knob values moved but not kept: variable → value, per file (the frame's, or the tokens file).
    std::map<std::string, std::string> knob_values(const std::string& file) const;
    void set_knob(const std::string& file, const std::string& variable, const std::string& value);
    void reset_knobs(const std::string& file);
    /// The knobs of a frame: its own, then the colour and length tokens of the system in use.
    std::vector<Knob> knobs(const std::string& frame) const;
    std::vector<VariantRun> variants() const;
    void set_variants(std::vector<VariantRun> runs);
    void choose_system(const std::string& folder);

private:
    std::string project_;
    fs::path home_;
    mutable std::mutex lock_;
    std::shared_ptr<const Snapshot> snapshot_;
    std::map<int, Listener> listeners_;
    int next_listener_ = 1;
    std::string focus_;
    std::map<std::string, std::string> drawing_;
    std::map<std::string, std::map<std::string, std::string>> knobs_;
    std::vector<VariantRun> variants_;
    struct Watcher;
    std::unique_ptr<Watcher> watcher_;
    void emit(const std::vector<std::string>& paths);
};

/// Every live DesignState of `project` reloads and raises its event: a model's write, a text edit, a knob kept.
void announce(const std::string& project, const std::vector<std::string>& paths);
/// A frame being written: what the model has sent so far.
void announce_partial(const std::string& project, const std::string& path, const std::string& text);
/// The write step of a frame ended.
void announce_done(const std::string& project, const std::string& path);
/// The variant helpers the host started for a project, and how each stands.
void announce_variants(const std::string& project, const std::vector<VariantRun>& runs);
/// From a write_file call's arguments as they stream (JSON cut off anywhere): the path and the content so far, once
/// both have begun.
std::optional<std::pair<std::string, std::string>> partial_write(const std::string& arguments);

// ---- comments, text edits, knobs and variants -------------------------------------------------------------------

/// A comment on an element of a frame (§4.2), kept with the session like a review comment.
ReviewComment comment(const std::string& frame, const std::string& selector, const std::string& text, const std::string& description, double x, double y, const std::string& note);
/// The design comments of a session.
std::vector<ReviewComment> comments(const Session& session);
/// The message box chip: "1 comment · home.html ×", "2 comments · home.html ×", "3 comments on 2 frames ×".
std::string chip(const std::vector<ReviewComment>& comments);
/// The comment popover's title: "Comment on the Sign up button".
std::string popover_title(const std::string& description);
constexpr const char* kChipPlaceholder = "Add anything else, or send the comments";

struct TextEdit {
    bool written = false;
    std::string note;  ///< the thread note when written, else the "Couldn't tell which" line
};
/// Writes a text change in a frame back to its file when the old text appears exactly once; otherwise nothing is
/// written and the note says so. A write is recorded in the session's latest request, so Changes and Undo cover it.
TextEdit edit_text(const Workspace& workspace, Session& session, const std::string& frame, const std::string& before, const std::string& after);
/// Writes a knob's value into its file (the frame, or tokens.css). Returns the file written.
std::string keep_knob(const Workspace& workspace, Session& session, const std::string& file, const std::string& variable, const std::string& value);
/// The text with one variable's value replaced (the first declaration), or the text as it was when it has none.
std::string with_variable(const std::string& text, const std::string& variable, const std::string& value);
/// Keep this one: the chosen variant's text replaces the original, and the other variants move to design/old/.
/// Returns the paths that changed.
std::vector<std::string> keep_variant(const Workspace& workspace, Session& session, const std::string& original, const std::string& chosen);
/// The variants of a frame on disk, in order: name.v2.html, name.v3.html, …
std::vector<std::string> variants_of(const Snapshot& snapshot, const std::string& original);
/// The next free variant paths of a frame: count of them.
std::vector<std::string> next_variants(const Workspace& workspace, const std::string& original, int count);
/// The task one variant helper gets.
std::string variant_task(const std::string& original, const std::string& file, const std::string& direction);
/// Records a host change to a file in the session's latest request, merged per file like the model's writes, so
/// Changes, Undo run and rewind cover it. A session with no request gets a turn of its own named by `action`.
void record(Session& session, const std::string& path, const std::optional<std::string>& before, const std::string& after, bool deleted = false,
            const std::string& action = "");
/// What the model reads, once, with the next request after the user changed the design files in the tab.
constexpr const char* kChangedHeader = "The user changed the design files themselves since your last reply. Keep these changes:";
/// Adds one "- …" line under kChangedHeader in the session's pending note.
void note_change(Session& session, const std::string& line);
/// Said when a change in the Design tab is refused because a run is working on the session.
constexpr const char* kBusy = "Mason is working on this session. Change the design when the run ends.";
/// A name in `folder` nothing has yet: stem.ext, else stem-2.ext, stem-3.ext… (exports never overwrite).
std::string free_name(const fs::path& folder, const std::string& stem, const std::string& extension);

// ---- blocks in a reply (§4.1) ------------------------------------------------------------------------------------

struct ReplyBlock {
    std::string language;  ///< svg or html
    std::string text;
    bool closed = false;   ///< false while the block is still streaming
};
/// The ```svg (or ```xml that starts with <svg) and ```html blocks of a reply, the last one possibly unfinished.
std::vector<ReplyBlock> reply_blocks(const std::string& answer);
/// An SVG safe to draw: no scripts, foreignObject, on…= handlers or javascript: links; a part-written one is cut
/// at its last whole tag and its open elements are closed.
std::string safe_svg(const std::string& text);
/// Where Open in Design saves a reply's page: design/<slug of its title>.html, else design/reply-N.html (free names).
std::string reply_page_path(const Workspace& workspace, const std::string& html, int reply);
/// Open in Design on an ```html block: writes it as a new frame, recorded and noted for the model. Returns its path.
std::string save_reply_page(const Workspace& workspace, Session& session, const std::string& html, int reply);
/// The CLI: each finished svg block of reply N saved as .mason/out/reply-N.svg (free names); the "Saved …" lines.
std::vector<std::string> save_reply_pictures(const Workspace& workspace, const std::string& answer, int reply);

// ---- requests ------------------------------------------------------------------------------------------------

/// Build it (§4.6): "Build design/home.html into the app using the project's own components."
std::string build_request(const std::string& frame_path);
/// Make a design system (§4.4).
std::string system_request();
/// Variants (§4.5): the request line shown in the thread.
std::string variants_request(const std::string& frame_path, int count, const std::string& direction);
/// True when a request asks for design work (§9.2): design, mock up, prototype, draw … a page, screen, slide, deck,
/// logo or icon; or names design/ or a frame.
bool about_design(const std::string& request);
/// True when a request asks to make a design system.
bool about_design_system(const std::string& request);

// ---- cards -----------------------------------------------------------------------------------------------------

struct FramesCard {
    std::string headline;  ///< "Drew 2 frames" / "Drew 1 frame"
    std::string line;      ///< "design/ · Acme design system", or "design/"
    std::vector<std::pair<std::string, std::string>> rows;  ///< name, W×H
    std::vector<std::string> paths;
    std::string action = "Open in Design";
};
/// The card of a run that wrote frames, from the run's changes and the state now; nothing when it wrote none.
std::optional<FramesCard> frames_card(const Turn& turn, const Snapshot& snapshot);

struct SystemCard {
    std::string headline;  ///< "Made the Acme design system"
    std::string line = "design/DESIGN.md · design/tokens.css";
    std::vector<std::pair<std::string, std::string>> swatches;  ///< up to 5: name, value
    std::string type_line;                                      ///< "Display · Heading · Body  Inter"
    std::vector<std::string> components;                         ///< up to 3
    std::string family;      ///< the type family, as the tokens name it: "Fraunces"
    std::string accent;      ///< the colour the component samples are drawn in: an accent, primary or brand colour, else the first
    double radius = 6;       ///< the corner radius the tokens give, in pixels
    std::string action = "Open";
};
/// The card of a run that made (or changed) the design system; nothing when it did not write DESIGN.md or tokens.css.
std::optional<SystemCard> system_card(const Turn& turn, const Snapshot& snapshot, const std::string& project);

// ---- rendering and export -------------------------------------------------------------------------------------

/// What view_design returns (§9.2).
struct View {
    std::string path;
    int width = 0, height = 0;
    std::vector<std::string> console, overflow, blocked;
    /// "What it shows": the frame's parts, or the region's element first and what is inside it.
    std::vector<std::string> shows;
    /// "No element matches .hero__machine. Looked at the whole frame." when the region matched nothing.
    std::string region_note;
    fs::path picture;  ///< a PNG, when one was made
    std::string text() const;
};
/// URLs a frame would fetch from the network: src, href, url(), @import, fetch() and the like that are not local.
std::vector<std::string> network_references(const std::string& text);
/// Renders a frame in the headless browser at its size (or `size`), cropped to `region`, and reports. Throws when no
/// browser is installed.
View view(const Workspace& workspace, const std::string& path, const std::string& size, const std::string& region, const fs::path& picture, const CancelToken& cancel = nullptr);

struct Saved {
    fs::path file;
    int pages = 0;  ///< for a PDF
    std::string line() const;  ///< "Saved .mason/out/home.png", "Saved … · 3 pages"
    std::string shown;         ///< the path as the line names it
};
/// One exporter for the tab, the card and /design export (§4.7). `format` is png, png2x, pdf, svg or html; the frames
/// are the selection (a frame, a deck, or all). Files go into `folder`; `shown` is how lines name that folder.
std::vector<Saved> export_frames(const Workspace& workspace, const std::vector<Frame>& frames, const std::string& format, const fs::path& folder, const std::string& shown, const std::string& name = "", const CancelToken& cancel = nullptr);
/// A frame as one HTML file: tokens.css, scripts, pictures and fonts put inline.
std::string standalone_html(const Workspace& workspace, const std::string& path);
/// The number of pages in a PDF.
int pdf_pages(const std::string& pdf);
/// A PNG's width and height from its header.
std::optional<std::pair<int, int>> png_size(const std::string& png);
/// The user's Downloads folder.
fs::path downloads_folder();

// ---- the CLI ---------------------------------------------------------------------------------------------------

/// "/design" (§9.3, board E): "design/ · Acme design system" then each frame with its size, a deck as one line.
std::string listing(const Snapshot& snapshot);
/// "Drew design/home.html · 1440×900 · picture: .mason/out/home.png".
std::string drew_line(const Frame& frame, const std::string& picture);
constexpr const char* kHelpRow = "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html";
/// The app's launch arguments for the hand-off (§9.4).
std::vector<std::string> open_arguments(const std::string& session_file, const std::string& frame);
/// Mason Agent's program: beside this program, else on PATH ($MASON_AGENT names one). Empty when there is none.
std::string app_program();
/// /design open NAME (§9.4): saves the session, exports it with the session transfer into the data home, and starts
/// Mason Agent (or reaches the running one) with --open-session FILE --design FRAME. Returns the line to print.
std::string hand_off(SessionStore& store, Session& session, const std::string& frame);
struct OpenRequest {
    std::string session_file, frame;
};
/// Reads --open-session FILE and --design FRAME (also --name=value) from an argument list.
OpenRequest parse_open_arguments(const std::vector<std::string>& arguments);

// ---- words (§9.3) ------------------------------------------------------------------------------------------------

constexpr const char* kCanvasHint = "Frames in design/ · redraws as Mason writes · Ctrl+wheel to zoom · F to fit";
constexpr const char* kFocusedHint = "Click an element to comment · Edit text: click text and type · Knobs change the frame live";
constexpr const char* kExportHint = "Build it asks Mason to build this frame into the app with the project's own components";
constexpr const char* kEmptyTitle = "No designs yet";
constexpr const char* kEmptyBody = "Ask Mason to design a page, a screen or a slide deck, and it appears here.";
// docs/design/run-fixes.md §6: a way into a new design, from the new session, the empty Design tab and /design new.
constexpr const char* kStartLabel = "Start a design";
constexpr const char* kMakeSystemLabel = "Make a design system";
/// What Start a design puts in the message box, with the cursor after it. A request that starts with it is design work.
constexpr const char* kStartDraft = "Design ";
/// The placeholder after kStartDraft while nothing more is typed.
constexpr const char* kStartPlaceholder = "a page, a screen, an app or a logo";
/// The message box still holds only kStartDraft, so kStartPlaceholder shows after it.
bool start_placeholder_shows(const std::string& draft);
std::string variants_hint(const std::string& frame);
std::string tab_label(size_t frames);

}  // namespace mason::design
