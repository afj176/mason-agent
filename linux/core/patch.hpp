// apply_patch (docs/design/harness-parity.md §6): the Codex patch format (V4A).
//   *** Begin Patch
//   *** Add File: path        then the file's lines, each starting with +
//   *** Update File: path     optionally *** Move to: new/path, then hunks: "@@ context" lines and
//                             lines starting with " " (kept), "-" (removed) or "+" (added)
//   *** Delete File: path
//   *** End Patch
#pragma once
#include "util.hpp"

namespace mason::patch {

struct Hunk {
    std::vector<std::string> anchors;  ///< the "@@ …" lines before it, to find the right place
    std::vector<std::string> before, after;  ///< the hunk's old and new lines
    static constexpr size_t kAdded = static_cast<size_t>(-1);
    std::vector<size_t> kept;  ///< for each line of `after`: which line of `before` it is, or kAdded
    bool at_end = false;  ///< "*** End of File": the hunk ends the file

    void keep(const std::string& line) { kept.push_back(before.size()); before.push_back(line); after.push_back(line); }
    void add(const std::string& line) { kept.push_back(kAdded); after.push_back(line); }
};

struct FileOp {
    enum class Kind { Add, Update, Delete } kind = Kind::Update;
    std::string path, move_to;
    std::string content;  ///< Add: the new file
    std::vector<Hunk> hunks;
};

/// Reads a patch. Throws Error with the line that is wrong.
std::vector<FileOp> parse(const std::string& text);
/// Applies an update's hunks to a file's text, matching exactly first, then ignoring trailing spaces, then all
/// surrounding spaces. A hunk that only adds lines and names no place adds them at the end. Every line keeps its own line
/// ending, and added lines take the one most of the file has (docs/design/review-fixes.md §24); the file keeps its final
/// newline, or has none. Throws Error naming the hunk that does not match.
std::string apply(const std::string& original, const std::vector<Hunk>& hunks, const std::string& path);

/// The tool's description and its one argument, as Codex offers it.
extern const char* const kDescription;

}  // namespace mason::patch
