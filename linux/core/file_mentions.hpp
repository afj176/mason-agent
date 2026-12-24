// Files named with @ in a request, and the file finder behind the Files panel, Ctrl+P and the @ picker.
// The same rules are in Windows CodeFileMentions.cs and macOS FileMentions.swift.
#pragma once
#include <map>

#include "session.hpp"

namespace mason::file_mentions {

/// The most files one session keeps as references.
inline constexpr size_t kReferenceLimit = 6;
/// What the referenced files' text in a request stands under.
inline constexpr const char* kReferencedHeader = "Files the user referenced, as they are now:";
inline constexpr const char* kFilterHint = "Filter files (Ctrl+P)";
inline constexpr const char* kButtonTip = "Browse the project's files (Ctrl+Shift+E)";

/// Compares paths without regard to case, the way marks are looked up.
struct Caseless {
    bool operator()(const std::string& a, const std::string& b) const;
};
using Marks = std::map<std::string, std::string, Caseless>;

/// The partial name after an @ that the caret (a byte offset) is in, or nothing when the caret is not in one.
std::optional<std::string> typing(const std::string& text, size_t caret);

/// Replaces the @partial the caret is in with @path and a space; returns the new text and caret (byte offsets).
std::pair<std::string, size_t> insert(const std::string& text, size_t caret, const std::string& path);

/// Workspace files named as @path or @"path with spaces" in a request, in order, without repeats.
std::vector<std::string> find(const std::string& text, const std::vector<std::string>& files);

/// Files matching what was typed: the name starting with it first, then the name containing it, then the path
/// containing it, then the letters in order; shorter paths first within each.
std::vector<std::string> suggest(const std::string& query, const std::vector<std::string>& files, size_t limit = 8);

/// Adds the files a request names to the session's references, up to the limit; returns the ones added.
std::vector<std::string> attach(Session& session, const std::string& request, const std::vector<std::string>& files);

/// One row of the file tree: how deep it is, its name (a folder's ends in /), and a changed file's mark.
struct TreeRow {
    int depth = 0;
    std::string name;
    bool folder = false;
    std::string mark;
};
/// The file tree as rows, folders before files at each level, then by name: the Files panel and /files.
std::vector<TreeRow> tree(const std::vector<std::string>& files, const Marks& marks);

/// A/M marks for the files a session changed: A when the latest request that changed a file created it, M otherwise.
/// Requests that were undone and files the user undid (`undone`) are left out.
Marks marks(const Session& session, const std::vector<std::string>& undone = {});

}  // namespace mason::file_mentions
