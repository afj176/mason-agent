// Design in Mason (docs/design/design-tools.md): designs are files under design/, and DesignState is the one model of
// them that the app's Design tab, the thread's cards, the message box chips and the mason CLI all read. It is rebuilt
// from the files; nothing in it is a second source of truth (§9.1).
#pragma once
#include <map>
#include <mutex>
#include <optional>
#include <set>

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
    std::string declared;      ///< what the frame says it is (mason:kind, design-canvas.md §1), else empty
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
/// What a frame declares with <meta name="mason:kind" content="Poster">, trimmed and at most 24 characters, or empty.
std::string declared_kind(const std::string& text);
/// The custom properties a stylesheet declares, each once (the first wins).
std::vector<Token> tokens_of(const std::string& css);
std::string token_kind(const std::string& value);
/// A frame's own knobs: `--name: value; /* knob: Label, min–max */`.
std::vector<Knob> frame_knobs(const std::string& text);
/// The number and the unit of a knob's value: "1240px" is 1240 and "px". Nothing when the value isn't one number.
std::optional<std::pair<double, std::string>> knob_number(const std::string& value);
/// The value a slider gives, as a page and a file read it: "1240px", "0.85".
std::string knob_text(double number, const std::string& unit);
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

struct View;
struct FrameCheck;
struct Adjustment;
struct Mark;
struct Proposal;
struct Comparison;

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

    // ---- round 2 (docs/design/design-live.md): each change raises the one change event with no paths ----
    /// §1: what Mason found when it last looked at each frame written or viewed while the app ran.
    std::map<std::string, FrameCheck> checks() const;
    void wrote(const std::string& path);
    void looked(const View& view, const std::string& verdict);
    /// The session shown: adjustments and marks belong to it, since they go with its next message. Each session keeps
    /// its own while another is shown.
    std::string session() const;
    void set_session(const std::string& id);
    /// §3: adjustments shown live and not written yet; Before/After shows the frame without them.
    std::vector<Adjustment> adjustments() const;
    void adjust(const Adjustment& adjustment);
    void undo_adjustment();
    void clear_adjustments();
    bool showing_before() const;
    void show_before(bool before);
    /// §7: the marks drawn over each frame; they go with the next message and clear when its run ends.
    std::map<std::string, std::vector<Mark>> marks() const;
    void add_mark(const std::string& frame, const Mark& mark);
    void erase_mark(const std::string& frame, size_t index);
    /// The marks of the session in view, or of the session named (a run that ends after the user switched away).
    void clear_marks(const std::optional<std::string>& session = std::nullopt);
    /// §4: a design system read from the project, under review (empty when none is).
    std::vector<Proposal> proposal() const;
    std::string proposal_sources() const;
    void set_proposal(const std::vector<Proposal>& items, const std::string& sources);
    void keep_item(size_t index, bool kept);
    /// §2: the open comparison of a frame and its built page.
    std::optional<Comparison> comparison() const;
    void set_comparison(const std::optional<Comparison>& comparison);

private:
    struct Round;  ///< defined in design_live.cpp
    static std::shared_ptr<Round> make_round();
    std::shared_ptr<Round> round_ = make_round();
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
    /// A proposal left in .mason/design-proposal/ is under review again when the project opens.
    void load_proposal_from_disk();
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
/// Keep on the knobs: writes the new values (by file, then by variable) into the frame and tokens.css. All of them, or none
/// when a file can't be read or no longer has the variable. Returns the files that changed.
std::vector<std::string> keep_knobs(const Workspace& workspace, Session& session, const std::map<std::string, std::map<std::string, std::string>>& values);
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
/// Records a host change to a file with the session's latest request, merged per file like the model's writes. `action` is
/// what the user did: the Changes list covers it, but it is the user's, so Undo run and rewind leave the file as it is
/// (Turn::design). A session with no request gets a turn of its own, named by it. It is empty for a change Mason made
/// itself, which is the request's.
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
/// The card of a run that made (or changed) the design system, or of a review that the user finished in the Design tab after
/// it; nothing when neither wrote DESIGN.md or tokens.css.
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
    /// design-live.md §4: colours and fonts the frame uses that the design system does not have, "#ff4d9d (2 elements)".
    std::vector<std::string> off_system;
    /// design-live.md §8: links to frames that are not there, "Link to checkout.html: no such frame".
    std::vector<std::string> missing_links;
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

/// "/design" (§9.3, board E): "design/ · Acme design system", then the frames with their sizes under the canvas's headings
/// ("Desktop · 9 pages", design-canvas.md §1), a deck as one line, and Variants last.
std::string listing(const Snapshot& snapshot);
/// "Drew design/home.html · 1440×900 · picture: .mason/out/home.png".
std::string drew_line(const Frame& frame, const std::string& picture);
constexpr const char* kHelpRow = "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html";
/// The round-2 commands (docs/design/design-live.md §2 and §5), on a second help row.
constexpr const char* kHelpRowLive = "/design compare NAME [PAGE] · /design fix NAME · /design history NAME · /design restore NAME N · /design name NAME N TEXT";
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

// =================================================================================================================
// Round 2 (docs/design/design-live.md, boards F–N): live, checked, compared, adjusted, versioned, drawn on and played.
// Everything here is part of the one design state per project (DesignState) or a pure rule the views share.
// =================================================================================================================

// ---- §0 live side by side ----------------------------------------------------------------------------------------

/// "Drawing home.html · 212 lines" (no line count while it is 0).
std::string drawing_label(const std::string& name, size_t lines);
/// "Drew home.html".
std::string drew_label(const std::string& name);
/// The CLI's one line after the first frame: "See it live: /design open home.html".
std::string see_it_live(const std::string& name);
/// The tab's label: "Design 3", and "Design ● 3" while Mason draws.
std::string live_tab_label(size_t frames, bool drawing);
size_t count_lines(const std::string& text);
/// A frame part-written: cut at its last whole tag, so a redraw never shows half a tag (§0).
std::string partial_frame(const std::string& text);
/// True while what streamed so far draws nothing: only the head, styles and scripts, no element or words in the body
/// yet. The frame then shows writing_styles_label instead of a blank page (§0).
bool nothing_visible_yet(const std::string& partial);
/// "Writing the styles · 34 lines".
std::string writing_styles_label(size_t lines);
/// A frame being drawn that is not on disk yet, read from what was written so far.
Frame drawing_frame(const std::string& path, const std::string& partial);
/// A frame's name from its path: "design/home.html" → "home.html".
std::string frame_name(const std::string& path);
/// How often a drawing frame and its thumbnail redraw, at most.
constexpr int kRedrawMs = 250;
/// The thread's live thumbnail.
constexpr int kThumbWidth = 96, kThumbHeight = 60;
constexpr const char* kFocusInDesign = "Click to focus it in Design";
/// The side panel's width when a live design opens it: half the window when the window is narrower than 1200 px,
/// else `current`.
int live_panel_width(int window_width, int current);
/// The once-per-request rule (§0): the tab opens on the first streamed bytes of a request's first frame, even when the
/// user closed the panel earlier in the session, but once per request; closed again during that request, it stays
/// closed.
class LiveOpen {
public:
    /// A frame started streaming in `request`. True when the panel should open on the Design tab now.
    bool should_open(const std::string& request, bool showing_design);
    /// The user closed the panel while `request` runs.
    void closed(const std::string& request);
    const std::string& opened_for() const { return opened_; }

private:
    std::string opened_, closed_;
};

// ---- §1 checked frames -------------------------------------------------------------------------------------------

/// What Mason found when it last looked at a frame (§1). Kept in the design state, not on disk.
struct FrameCheck {
    int writes = 0;
    bool viewed = false;   ///< viewed after the last write
    bool picture = false;  ///< the model was given the picture (or a description of it)
    std::vector<std::string> overflow, console, blocked, off_system, missing_links, verdict_issues;
    std::string verdict;   ///< "ok", the issues as given, or empty when the model gave none
    std::string activity;  ///< transient caption during an edit or inspection
    std::string looked_at; ///< "3:44 PM"
    /// The open issues, each as a line: overflow, console errors, verdict issues, off-system colours and fonts.
    std::vector<std::string> issues() const;
};
/// A caption's state: "✓ Checked", "2 issues", "1 issue", or "Not checked"; empty without a record.
std::string check_state(const FrameCheck* check);
constexpr const char* kChecked = "✓ Checked";
constexpr const char* kNotChecked = "Not checked";
/// The popover over a frame's issues: "2 issues · pricing.html".
std::string issues_title(const FrameCheck& check, const std::string& name);
/// "From Mason's last look, 3:44 PM".
std::string issues_line(const FrameCheck& check);
/// The verdict parameter of view_design: "ok", or issues one per line (a leading "- " or "• " is dropped).
std::vector<std::string> verdict_issues(const std::string& verdict);
/// The extra step's words (§1).
std::string look_step(const std::vector<std::string>& names);
/// The host's look-before-you-finish rule for one request: frames written and not viewed since, one reminder plus one recheck after a subsequent edit.
class LookRule {
public:
    void wrote(const std::string& path);
    void viewed(const std::string& path);
    /// The step to give the model now, or nothing (no unviewed frame, or each was asked about already).
    std::optional<std::string> step();
    void reset();

private:
    std::vector<std::string> written_;
    std::set<std::string> viewed_, asked_, rechecked_;
};

// ---- §2 compare ---------------------------------------------------------------------------------------------------

/// A decoded picture: 8-bit RGBA, rows top to bottom.
struct Picture {
    int width = 0, height = 0;
    std::string rgba;
};
std::optional<Picture> decode_png(const std::string& png);
std::string encode_png(const Picture& picture);
struct Region {
    int x = 0, y = 0, width = 0, height = 0;
    double amount = 0;  ///< mean difference, 0–255
};
/// The regions where two pictures differ: cells of `cell` px whose mean difference passes `threshold`, joined where
/// they touch, largest first. The smaller picture's size is compared; the rest of the larger one counts as changed.
std::vector<Region> diff_regions(const Picture& a, const Picture& b, int cell = 16, double threshold = 18);
/// The Difference picture: `b` over a faded `a`, the changed regions tinted.
Picture difference_picture(const Picture& a, const Picture& b, const std::vector<Region>& regions);
/// An element of a rendered page, with its box and colours (from the browser).
struct Element {
    std::string selector;  ///< short: "a.cta", ".hero h1"
    std::string text;
    int x = 0, y = 0, width = 0, height = 0;
    std::string color, background, font;
};
std::vector<Element> elements_of(const json& list);
struct Difference {
    std::string selector, text;
    std::string kind;    ///< position, size, colour or missing
    std::string detail;  ///< "18px lower than the frame", "#3b5bdb in the frame, #6d5ce7 built", "Not on the built page"
    Region region;
};
/// Up to `most` differences: each region named by the frame's element there and the kind of difference.
std::vector<Difference> differences(const std::vector<Region>& regions, const std::vector<Element>& frame, const std::vector<Element>& built, size_t most = 8);
/// A colour as #rrggbb from rgb()/rgba()/#rgb text; the text itself otherwise.
std::string hex_colour(const std::string& css);
struct Comparison {
    std::string frame, page;  ///< "design/home.html", "/index.html" or "http://127.0.0.1:5173/index.html"
    fs::path frame_png, built_png, difference_png;
    int width = 0, height = 0;
    std::vector<Difference> list;
    std::string error;  ///< set when the built page could not be opened
    std::string header() const;  ///< "Compare · home.html with /index.html"
    std::string line() const;    ///< "Compared home.html with /index.html · 4 differences"
    std::string text() const;    ///< the line, then one numbered line a difference
};
constexpr const char* kCompareEmpty = "Mason could not open the built page. Set it in Preview, then Compare again.";
constexpr const char* kFixDifferences = "Fix the differences";
constexpr const char* kLooksRight = "Looks right";
/// The project's launch file (.mason/launch.json, else .claude/launch.json): the first configuration's address,
/// "http://127.0.0.1:5173" (a "url" wins over "port"). Empty when there is none.
std::string launch_address(const std::string& project);
/// The built page for a frame: `named` when given (a project path or an address), else the page whose path matches the
/// frame's name (home.html → index.html for home), under the launch address when there is one. Empty when none.
std::string built_page(const Workspace& workspace, const Frame& frame, const std::string& named, const std::string& address);
/// The frame named in a Build it request ("Build design/home.html into the app …"), or empty.
std::string build_frame(const std::string& request);
/// Renders the frame and the built page at the frame's size into `folder` and lists the differences. A page that cannot
/// be opened gives a Comparison with error set.
Comparison compare(const Workspace& workspace, const std::string& frame, const std::string& page, const fs::path& folder, const CancelToken& cancel = nullptr);
/// Fix the differences: the request text (the pictures go with it).
std::string fix_request(const Comparison& comparison);

// ---- §3 select and adjust ----------------------------------------------------------------------------------------

struct Property {
    const char* group;  ///< Text, Box or Layout
    const char* label;  ///< "Size"
    const char* css;    ///< "font-size"
};
const std::vector<Property>& properties();
/// The tokens a property offers first: colour tokens for colours, length tokens for sizes.
std::vector<Token> tokens_for(const std::string& css_property, const std::vector<Token>& tokens);
struct Adjustment {
    std::string frame, selector, text, property, before, after;
};
/// The bar over the message box: "3 adjustments · home.html", "1 adjustment · home.html".
std::string adjustments_bar(const std::vector<Adjustment>& list);
/// Send to Mason: each element (selector and text) and each property old → new.
std::string adjustments_request(const std::vector<Adjustment>& list);
/// The first opening tag in `html` for an element: by id (#id), else by its text (once), else by its class. Returns the
/// tag's start and end (one past '>').
std::optional<std::pair<size_t, size_t>> find_element(const std::string& html, const std::string& selector, const std::string& text);
/// The tag with one style property set (in its style attribute).
std::string with_style(const std::string& tag, const std::string& property, const std::string& value);
struct Applied {
    std::vector<std::string> written, skipped;  ///< "a.cta font-size", …
};
/// Apply myself (§3): inline styles in the frame, or a token's value in tokens.css when the property is a variable.
/// A user change: recorded, noted for the model, versioned.
Applied apply_adjustments(const Workspace& workspace, Session& session, const std::vector<Adjustment>& list);
/// Link to… (§8): the element links to `target` (an <a> gets its href; anything else is wrapped in one).
void link_element(const Workspace& workspace, Session& session, const std::string& frame, const std::string& selector, const std::string& text, const std::string& target);

// ---- §4 a design system read from the code ----------------------------------------------------------------------

constexpr const char* kReadFromProject = "Read it from this project";
struct Proposal {
    std::string kind;  ///< colour, type, spacing, radius, shadow, component, logo
    std::string name, token, value, detail;
    bool kept = true;
};
/// True when the project has code or styles outside design/ (so the system can be read from it).
bool has_code(const std::string& project);
/// Reads the project's stylesheets, theme files, components, fonts and logo and proposes the items of a system.
std::vector<Proposal> read_system_from(const std::string& project, std::string* sources = nullptr);
/// "14 of 15 kept".
std::string kept_line(const std::vector<Proposal>& items);
/// DESIGN.md in the open layout (purpose, colours, type, spacing, components, do and don't) from the kept items.
std::string design_md(const std::string& name, const std::vector<Proposal>& kept);
std::string tokens_css(const std::vector<Proposal>& kept);
/// The proposal under review, on disk where Git and design/ do not see it (the same on every platform):
/// .mason/design-proposal/DESIGN.md and tokens.css, every item as proposed.
constexpr const char* kProposalFolder = ".mason/design-proposal";
/// The thread's card while a proposal waits: "Design system to review" · Open review.
constexpr const char* kSystemToReview = "Design system to review";
constexpr const char* kOpenReview = "Open review";

/// For screen captures only (MASON_DESIGN_CAPTURE_SEED, like the Windows app's capture fixtures): puts check records,
/// a comparison and a proposal from a JSON file into the state, so the boards can be pictured without a model or a
/// browser. {"checks": {"design/home.html": "ok" | "- issue\n- issue" | ""}, "comparison": {frame, page, frame_png,
/// built_png, difference_png, width, height, list: [{selector, text, kind, detail, x, y, width, height}]},
/// "proposal": {"sources": "...", "items": [{kind, name, token, value, detail, kept}]}}. A path in the file is relative
/// to the file's folder.
void seed_capture(DesignState& state, const fs::path& seed);
/// Also writes proposal.json there (each item with its Keep/Drop choice, and the sources line), so a restart shows the
/// same review.
void save_proposal(const std::string& project, const std::vector<Proposal>& items, const std::string& name, const std::string& sources = "");
/// The proposal waiting in .mason/design-proposal/ when a project opens: proposal.json, or, when only DESIGN.md and
/// tokens.css are there (written by another platform), the tokens of tokens.css as items. Nothing when there is none.
std::optional<std::pair<std::vector<Proposal>, std::string>> load_proposal(const std::string& project);
/// Done: writes only the kept items to design/DESIGN.md and design/tokens.css, as a user change, and removes the
/// proposal folder. Returns the paths.
std::vector<std::string> write_system(const Workspace& workspace, Session& session, const std::vector<Proposal>& items, const std::string& name);
/// Colours and fonts in a frame that the tokens do not have: "#ff4d9d (2 elements)", "font Comic Sans".
std::vector<std::string> off_system(const std::string& frame_text, const std::vector<Token>& tokens);
std::string off_system_line(const std::vector<std::string>& found);

// ---- §5 versions -------------------------------------------------------------------------------------------------

struct Version {
    std::string file, at, who, request;
    std::optional<std::string> name;
};
constexpr size_t kVersionsKept = 50;
/// ".mason/design-versions/design__home.html".
std::string versions_folder(const std::string& frame);
/// Saves a version of a frame (who: "mason" or "you"), keeps the 50 newest plus the named ones. Nothing is saved when
/// the content equals the newest version. Returns the file name, or empty.
std::string save_version(const std::string& project, const std::string& frame, const std::string& content, const std::string& who, const std::string& request);
/// Newest first.
std::vector<Version> versions(const std::string& project, const std::string& frame);
std::string version_text(const std::string& project, const std::string& frame, const std::string& file);
void name_version(const std::string& project, const std::string& frame, const std::string& file, const std::string& name);
/// Restore: writes the version back as a user change (recorded, noted, versioned).
void restore_version(const Workspace& workspace, Session& session, const std::string& frame, const std::string& file);
/// "Mason · 3:42 PM · Design the home page", "You · 3:51 PM · Edit text on the hero".
std::string version_title(const Version& version);
/// "History · newest first · 24 versions".
std::string history_line(size_t count);

// ---- §6 a guided start ------------------------------------------------------------------------------------------

struct StartChoices {
    std::string what = "page";      ///< page, app, slides, logo, other
    std::string look = "finished";  ///< sketch or finished
    std::string system;             ///< a system folder, or empty for none
    std::string system_name;
    std::vector<std::string> references;  ///< project paths
};
/// The What choices: {key, words}.
const std::vector<std::pair<std::string, std::string>>& start_whats();
/// The request Send makes: the choices first, then what the user described.
std::string start_request(const StartChoices& choices, const std::string& describe);
constexpr const char* kDescribePlaceholder = "What should it be for, and who will use it?";
constexpr const char* kStartFootnote = "Send passes these choices with the request; Mason skips the questions they answer.";
/// /design new's numbered prompt, one question at a time.
std::vector<std::string> start_prompt(const std::string& question, const std::vector<std::string>& systems);

// ---- §7 draw -----------------------------------------------------------------------------------------------------

struct Mark {
    std::string kind;  ///< pen, arrow or box
    std::vector<std::pair<double, double>> points;  ///< frame coordinates
};
/// The marks by element, for models without vision: "circle around .hero h1; arrow from a.cta to footer".
std::string describe_marks(const std::vector<Mark>& marks, const std::vector<Element>& elements);
/// "Drawing · home.html ×".
std::string drawing_chip(const std::string& frame);
/// The frame's picture with the marks drawn on it in the accent colour.
Picture with_marks(const Picture& frame, const std::vector<Mark>& marks, double scale = 1, uint32_t ink = 0x3b5bdb);

// ---- §8 links and Play -------------------------------------------------------------------------------------------

struct Link {
    std::string from, to, label;  ///< frame paths; the link's words
    bool missing = false;
};
/// The links between frames: <a href> to another .html/.svg in the design folder.
std::vector<Link> links(const Snapshot& snapshot, const std::string& project);
/// A snapshot shared by the gallery, Flow, issue popovers and the thread card.
struct Presentation {
    std::vector<Link> routes;
    std::map<std::string, FrameCheck> checks;
};
Presentation present(std::vector<Link> routes, std::map<std::string, FrameCheck> checks,
                     const std::map<std::string, std::string>& drawing, bool running, const Activity* step);
/// "Link to checkout.html: no such frame".
std::string missing_link_line(const std::string& target);
/// Play's start frame: home.html (or index.html), else the first frame.
std::string start_frame(const Snapshot& snapshot);
/// "home → shop → sign-in".
std::string play_trail(const std::vector<std::string>& visited);

// ---- the round-2 state, kept per project in DesignState (see the accessors there) -----------------------------

/// Every DesignState of the project records the run's write of a frame / the model's look at it (§1).
void announce_wrote(const std::string& project, const std::string& path);
void announce_looked(const std::string& project, const View& view, const std::string& verdict);

}  // namespace mason::design
