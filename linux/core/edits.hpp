// What edit_file, apply_edits and write_file do with the model's text (docs/design/harness-speed.md §3): forgiving
// matches of old_text, the closest lines when nothing matches, and the changed region shown back, numbered, so the
// model never needs to read a file again to see its edit. The same rules and words on Windows, macOS and Linux.
#pragma once
#include "util.hpp"

#include <optional>

namespace mason::edits {

/// One place old_text matched: byte offsets into the file's text and the 1-based line it starts on.
struct Match {
    size_t start = 0, end = 0;
    int line = 1;
};

struct Found {
    std::vector<Match> matches;
    /// True when the match needed CRLF/LF normalised, trailing whitespace or leading indentation ignored.
    bool loose = false;
    /// True when leading indentation was ignored: new_text is moved by the difference between each match's indentation
    /// and old_text's (the line below says which line of old_text that is, and its indentation).
    bool indent_loose = false;
    size_t indent_line = 0;
    std::string old_indent = "";
};

/// old_text tried exactly first; then with CRLF/LF normalised; then ignoring trailing whitespace on each line; then
/// ignoring leading indentation too. The first try that matches anywhere gives every place it matches.
Found find(const std::string& text, const std::string& old_text);

/// The text with the matches replaced by new_text: the first match only, or all of them. New lines end the way the
/// replaced ones do, or else the way most of the file does, and a CRLF is never taken apart.
std::string apply(const std::string& text, const Found& found, const std::string& new_text, bool all);

/// "matched ignoring whitespace", added to an edit's result when the match was loose.
inline constexpr const char* kLoose = "matched ignoring whitespace";

/// Lines `from`–`to` (1-based, inclusive) as read_file shows them: "12\tline".
std::string numbered(const std::string& text, int from, int to);

/// The lines of the file most like old_text, numbered, at most `limit` of them; empty when nothing resembles it.
std::string closest(const std::string& text, const std::string& old_text, size_t limit = 20);

/// The changed region of a write or edit, numbered as the file is now, with `context` lines around each change;
/// separate changes are split by "…". At most `limit` lines.
std::string changed_region(const std::optional<std::string>& before, const std::string& after, size_t context = 3, size_t limit = 80);

/// The current text of a file to show when an edit was refused because the file changed: the whole file when it has
/// at most 80 lines, else the lines most like old_text (or the first 40).
std::string current_region(const std::string& text, const std::string& old_text);

/// What the model is told when a file is no longer the one its approval card was made from (docs/design/review-fixes.md
/// §13): that nothing was written, and the text as it is now (all of it up to 200 lines, else where it changed).
/// `current` is nothing when the file is gone or holds no text.
std::string changed_while_waiting(const std::string& path, const std::optional<std::string>& shown, const std::optional<std::string>& current);

/// "Edited app.js (+2 −1)." or "Created app.js (+4 −0)." with ", matched ignoring whitespace" when loose, then the
/// changed region on the following lines.
std::string result(const std::string& verb, const std::string& path, const std::optional<std::string>& before, const std::string& after, bool loose, const std::string& extra = "");

/// A file as the question about a patch shows it: "Edit src/a.txt", and its text before and after (none: it goes).
struct Asked {
    std::string title;
    std::optional<std::string> before, after;
};

/// What the question about an edit shows: the changed lines, each with its sign. What it leaves out it says, in a line of
/// its own: "… 240 more changed lines" (docs/design/review-fixes.md §22).
std::string question(const std::optional<std::string>& before, const std::string& after);
/// The same for the files of a patch: every file is named, and the lines share the room.
std::string question(const std::vector<Asked>& files);
/// At most `most` of these lines, and what is missing then. Where there is less room they can be cut again: the numbers
/// add up.
std::vector<std::string> cut(std::vector<std::string> rows, size_t most);

/// What edit_file says when old_text matched more than once: how many and where.
std::string several(const std::string& path, const Found& found);

/// Whether a path matches a glob such as "*.ts", "src/**/*.cpp" or "*.{js,ts}". A pattern without a "/" is matched
/// against the file name, anything else against the path relative to where the search started. Case-insensitive.
bool glob_match(const std::string& pattern, const std::string& path);

}  // namespace mason::edits
