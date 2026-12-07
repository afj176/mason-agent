// Keeping and undoing what Mason changed (docs/design/thread-first.md §4 and §5): the files a session changed, each
// kept or undone by the user; undoing one file, one part of a file, or a whole run, with the same "changed since"
// safety as the request-level undo; and "When Mason changes files", the per-session choice of how edits land.
// Nothing here is final: the user's own commit is. The app and the CLI both read from here.
#pragma once
#include <optional>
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

/// The defaults new sessions follow, kept in Mason's data folder (changes.json).
struct Defaults {
    Mode mode = Mode::Review;
    bool commit = false;
};
Defaults defaults(const fs::path& home);
void save_defaults(const fs::path& home, const Defaults& chosen);

/// The session's choice, or the default when it has none.
Mode mode_of(const Session& session, const fs::path& home);
bool commits(const Session& session, const fs::path& home);
/// Sets the session's choice. Ask sets the review-edits permission; Review and Keep let edits land: a session that
/// asked before each edit moves to workspace edits, and any other access stays as it is.
void set_mode(Session& session, Mode mode);

/// One file the session changed, across its requests that were not undone: as it was before the session first
/// touched it, and Mason's latest version.
struct File {
    std::string path;
    std::optional<std::string> before, after;  ///< Nothing when the file did not exist (before) or was deleted (after).
    bool created = false, deleted = false, opaque = false, by_command = false;
    int added = 0, removed = 0;
    std::string state;    ///< "", "kept" or "undone"
    std::string version;  ///< A fingerprint of Mason's version, which a decision is tied to.
    std::string turn;     ///< The latest request that changed it.
};
/// The session's changed files in the order they were first changed. `home` reads large and binary files' contents.
std::vector<File> files(const Session& session, const fs::path& home);
/// The files one request changed (for its result card), with their decisions.
std::vector<File> files_of(const Session& session, const fs::path& home, const std::string& turn_id);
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

/// What an operation did, in plain words: the files it changed, the ones it left alone because they changed since.
struct Outcome {
    std::vector<std::string> done, conflicts;
    std::string message;
    bool ok() const { return conflicts.empty(); }
};
/// Marks a file's change decided; nothing on disk changes.
Outcome keep_file(Session& session, const fs::path& home, const std::string& path);
Outcome keep_all(Session& session, const fs::path& home);
/// Puts the file back as it was before this session (deletes a file Mason created).
Outcome undo_file(Session& session, const fs::path& home, const std::string& path);
/// Every file not yet kept, put back.
Outcome undo_all(Session& session, const fs::path& home);
/// Reverts one part of the file's current diff.
Outcome undo_part(Session& session, const fs::path& home, const std::string& path, size_t hunk);
/// The request-level undo, for one request's card.
Outcome undo_run(Session& session, const fs::path& home, const std::string& turn_id);
/// Commits the files a request changed in the project's Git repository (the "Also commit after each run" switch).
Outcome commit(const Session& session, const fs::path& home, const Turn& turn);

/// The CLI's "/changes" command: ask | review | keep, commit on | off, keep <file> | keep all, undo <file> |
/// undo <file> <part> | undo run, or nothing to list the files. Changes the session; the caller saves it.
std::string command(const std::string& rest, Session& session, const fs::path& home);
extern const char* const kHelp;

}  // namespace mason::keep
