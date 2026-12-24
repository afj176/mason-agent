// Keeping and undoing what Mason changed (docs/design/thread-first.md §4 and §5): the files a session changed, each
// kept or undone by the user; undoing one file, one part of a file, or a whole run, with the same "changed since"
// safety as the request-level undo; and "When Mason changes files", the per-session choice of how edits land.
// Nothing here is final: the user's own commit is. The app and the CLI both read from here.
#pragma once
#include <optional>
#include <set>
#include <string>
#include <vector>

#include "session.hpp"

namespace mason::keep {

/// When Mason changes files. Ask is today's review-edits permission; Review and Keep both let edits land under the
/// session's access and differ only in what the result card offers and whether the session gets the review dot.
enum class Mode { Ask, Review, Keep };
std::string key(Mode mode);                     ///< "ask", "review", "keep"
std::optional<Mode> mode_from(const std::string& key);
std::string label(Mode mode);                   ///< "Ask before each edit", "Review when done", "Keep automatically"
std::string explain(Mode mode);                 ///< The line under each choice in the menu.
inline constexpr const char* kCommitLabel = "Also commit after each run";
inline constexpr const char* kReviewLabel = "Review changes when done";

/// The defaults new sessions follow, kept in Mason's data folder (changes.json).
struct Defaults {
    Mode mode = Mode::Review;
    bool commit = false;
};
Defaults defaults(const fs::path& home);
/// Says that they can't be read; empty when they can. The ones above are used until then, and can't be changed.
std::string defaults_problem(const fs::path& home);
void save_defaults(const fs::path& home, const Defaults& chosen);

/// The session's choice, or the default when it has none.
Mode mode_of(const Session& session, const fs::path& home);
bool commits(const Session& session, const fs::path& home);
/// Sets the session's choice. Review and Keep are the "Review changes when done" switch and leave the access level as it
/// is; Ask (the older word) also sets the review-edits permission, the Ask before changes level.
void set_mode(Session& session, Mode mode);

/// One file the session changed, across its requests that were not undone: as the user last left it before Mason changed
/// it (docs/design/review-fixes.md §2), and Mason's latest version.
struct File {
    std::string path;
    std::optional<std::string> before, after;  ///< Nothing when the file did not exist (before) or was deleted (after).
    bool created = false, deleted = false, opaque = false, by_command = false;
    bool before_read = true, after_read = true;  ///< False when Mason's own copy of that side is gone.
    int added = 0, removed = 0;
    std::string state;    ///< "", "kept" or "undone"
    std::string version;  ///< A fingerprint of Mason's version, which a decision is tied to.
    std::string turn;     ///< The latest request that changed it.
    std::string began;    ///< The request the change begins with; empty when it begins with a step of the user's.
    bool saved = false;   ///< It begins at a version the user saved while that request ran.
    bool outside = false; ///< Not one of the session's changes: a file Git shows as not committed.
};
/// The session's changed files in the order they were first changed. `home` reads large and binary files' contents.
std::vector<File> files(const Session& session, const fs::path& home);
/// The files one request changed (for its result card), with their decisions. Without `design` they are as the request
/// itself left them, whatever the user did in the Design tab after it.
std::vector<File> files_of(const Session& session, const fs::path& home, const std::string& turn_id, bool design = true);
/// "1 kept · 1 undone · 4 to go. Nothing is final until you commit."
std::string tally(const std::vector<File>& files);
/// True when the session left changes to review: Review when done, and a file not yet kept or undone.
bool has_review(const Session& session, const fs::path& home);

/// One part of a file's diff: a run of changed lines with the unchanged lines between them.
struct Hunk {
    size_t first = 0, last = 0;  ///< Rows of diff_lines(before, after), inclusive.
    int start = 0, end = 0;      ///< Lines of Mason's version it covers (of the old version for a removal).
    std::string what;            ///< What the part is: "Function update", "Heading “Atmosphere”", "New lines".
    std::string title;           ///< "<what> · lines a–b"
};
std::vector<Hunk> hunks(const std::optional<std::string>& before, const std::string& after);

/// What an operation did, in plain words: the files it changed, the ones it left alone because they changed since, and
/// the ones it could not put back, each with the reason.
struct Outcome {
    std::vector<std::string> done, conflicts;
    std::string message;
    std::vector<std::pair<std::string, std::string>> kept = {};
    std::vector<std::string> saved = {};  ///< Of `done`, those that went back to a version the user saved during the run.
    bool ok() const { return conflicts.empty() && kept.empty(); }
};
/// Marks a file's change decided; nothing on disk changes.
Outcome keep_file(Session& session, const fs::path& home, const std::string& path);
Outcome keep_all(Session& session, const fs::path& home);
/// Puts the file back as the user last had it (deletes a file Mason created). A file Mason can't put back stays as
/// it is and is named with the reason (docs/design/review-fixes.md §2 and §3).
Outcome undo_file(Session& session, const fs::path& home, const std::string& path);
/// Every file not yet kept, put back.
Outcome undo_all(Session& session, const fs::path& home);
/// Reverts one part of the file's current diff.
Outcome undo_part(Session& session, const fs::path& home, const std::string& path, size_t hunk);
/// The request-level undo, for one request's card.
Outcome undo_run(Session& session, const fs::path& home, const std::string& turn_id);
/// Commits the files a request changed in the project's Git repository (the "Also commit after each run" switch,
/// docs/design/agent-loop.md §10): Mason's version of each file the run changed, its commands' changes included, and
/// never an edit the user made meanwhile. It goes on top of the current commit and holds only what that one does not
/// have yet; when nothing is left it says nothing (docs/design/review-fixes.md §3). A file with other uncommitted changes
/// (Turn::others) stays out and is named. In a project that is a folder inside a repository, only files of that folder are
/// committed, and named from there. The user's git settings, signing included, apply, with programs only they chose (§4).
Outcome commit(const Session& session, const fs::path& home, const Turn& turn);
/// The commit message: a short summary from the run's answer (or, when it says too little, from the files), then the files.
std::string commit_message(const std::string& answer, const std::vector<File>& files);

// ---- Changes: This run · Whole session · Not committed (docs/design/steps-and-rewind.md §3) ----

enum class Filter { ThisRun, WholeSession, NotCommitted };
std::string filter_key(Filter filter);          ///< "run", "session", "git"
std::string filter_label(Filter filter);        ///< "This run", "Whole session", "Not committed"
std::optional<Filter> filter_from(const std::string& key);
/// The project is a Git repository, so Not committed can be offered.
bool in_git(const Session& session);
/// What the panel opens on: This run when the latest request changed files, else the whole session.
Filter default_filter(const Session& session);
/// The files a filter shows. This run: the latest request's files. Whole session: every change. Not committed: Git's
/// working tree against HEAD, with the session's decisions where a file is also one of its changes.
std::vector<File> filtered(const Session& session, const fs::path& home, Filter filter);
/// Git's changed files against HEAD (at most 200), each with HEAD's version as `before`; files Mason did not change
/// have `outside` set. Empty when the project is not a Git repository.
std::vector<File> uncommitted(const Session& session, const fs::path& home);
/// The caption beside the filter: `From “Make the atmosphere slider bigger…” · 2 files`.
std::string filter_caption(const Session& session, Filter filter, size_t count);
/// The line under the file list: what is outside the filter, such as "2 to go. The 6 files from the first run were
/// kept earlier — see them under Whole session."
std::string filter_footer(const Session& session, const fs::path& home, Filter filter, const std::vector<File>& shown);
/// Keeps, or puts back, each of the given files not yet decided (the header's "Keep these" / "Undo these").
Outcome keep_these(Session& session, const fs::path& home, const std::vector<std::string>& paths);
Outcome undo_these(Session& session, const fs::path& home, const std::vector<std::string>& paths);

/// The side panel a saved value opens on. The Moments feed is gone: "moments", "moment" and "activity" (and anything
/// unknown) open Changes; "preview" is the Website panel.
std::string panel_from_saved(const std::string& saved);

// ---- Rewind to here (docs/design/steps-and-rewind.md §4) ----

/// What to rewind: the files and the conversation (the default), only the files, or only the conversation.
enum class Rewind { Both, Files, Conversation };
/// "both", "files", "conversation" (or "b", "f", "c").
std::optional<Rewind> rewind_from(const std::string& word);
/// A file that goes back, with the lines rewinding removes (`added` by Mason) and puts back (`removed` by Mason).
struct RewindFile {
    std::string path;
    int added = 0, removed = 0;
    bool created = false, opaque = false;
};
/// What rewinding to before one request would do.
struct RewindPlan {
    size_t turn = 0;
    std::string request;            ///< The request's text, which goes back in the box.
    std::string quote;              ///< `“Make the atmosphere slider bigger…” and everything after it.`
    /// The files this and later requests changed, without what is undone and what the user changed in the Design tab since.
    std::vector<RewindFile> files;
    int replies = 0;                ///< The requests removed from the conversation (this one and every later one).
    /// "Undo 2 files and remove 2 replies", "Keep the conversation, put the files back", "Keep the files as they are now".
    std::string detail(Rewind what) const;
};
/// The plan for rewinding to before request `turn` (an index into the session's turns), or nothing when there is none.
std::optional<RewindPlan> rewind_plan(const Session& session, const fs::path& home, size_t turn);
/// Rewinds to before request `turn`. Files: each later request's files go back as Undo run puts them back, newest first,
/// and a file changed outside Mason since is left as it is and named. Conversation: that request and every later one
/// leave the session (messages, steps and turns), so the model no longer sees them. The caller puts the request's text
/// back in the box. Throws, with nothing changed, when the place to cut the conversation at isn't known.
Outcome rewind(Session& session, const fs::path& home, size_t turn, Rewind what);
/// The CLI's list: one line per request, newest last: "Lets build a 5 page website…" and "6 files".
std::vector<std::pair<std::string, std::string>> rewind_choices(const Session& session, const fs::path& home);
/// The first ~40 characters of a request on one line, with "…" when cut.
std::string short_request(const std::string& request, size_t limit = 40);

/// The CLI's "/changes" command:ask | review | keep, commit on | off, keep <file> | keep all, undo <file> |
/// undo <file> <part> | undo run, or nothing to list the files. Changes the session; the caller saves it.
std::string command(const std::string& rest, Session& session, const fs::path& home);
extern const char* const kHelp;

}  // namespace mason::keep
