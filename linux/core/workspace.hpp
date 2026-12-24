// A project folder and line diffs of its files.
#pragma once
#include "util.hpp"

#include <map>
#include <set>

namespace mason {

struct SearchMatch {
    std::string path;
    int line;
    std::string text;
};

struct FileListing {
    std::vector<std::string> paths;
    bool truncated = false;
};

/// A path Mason will not use: outside the project, through a link out of it, or at excluded content. The agent counts
/// these, because a model that cannot produce a valid path after being corrected is stuck.
struct InvalidPath : Error {
    using Error::Error;
};

/// A project folder. Every file tool goes through `resolve`, which keeps paths inside the folder,
/// refuses links that lead out of it, and never addresses credentials or dependency folders.
class Workspace {
public:
    static constexpr size_t kMaxFileBytes = 2 * 1024 * 1024;

    /// `project` is the project this folder is a copy of, when it is one.
    explicit Workspace(const std::string& path, const std::string& project = "");
    const std::string& root() const { return root_; }
    /// The project whose choices hold here (its tools, skills and sandbox): this folder, or the one it is a copy of.
    const std::string& project() const { return project_.empty() ? root_ : project_; }

    static bool forbidden(const std::string& name);
    /// Whether a project-relative path has such a name anywhere in it.
    static bool forbidden_path(const std::string& path);
    /// The paths small models use for the project itself, written as Mason reads them: "/", "/workspace", "./" and
    /// the project's absolute folder are ".", and "/workspace/<rest>" or "<absolute folder>/<rest>" are "<rest>".
    /// Any other path comes back unchanged; `corrected`, when given, says whether it was one of these.
    std::string relative_form(const std::string& path, bool* corrected = nullptr) const;
    fs::path resolve(const std::string& relative) const;
    /// The one name a file has in Mason's lists, the same as Git's: no "./", no doubled slashes, and not by way of a link
    /// to a folder. Throws for a path `resolve` refuses.
    std::string name_of(const std::string& path) const;
    std::string read(const std::string& relative) const;
    bool exists(const std::string& relative) const;
    void write(const std::string& relative, const std::string& content) const;
    void remove(const std::string& relative) const;
    /// A file's bytes, or nothing when it does not exist. Used to compare and restore files of any kind.
    std::optional<std::string> data(const std::string& relative) const;
    void write_data(const std::string& relative, const std::string& bytes) const;
    /// Whether a file can be run by its owner; and letting everyone run it who may read it.
    static bool can_run(const fs::path& file);
    static void let_run(const fs::path& file);
    /// Project-relative file paths in a stable order, skipping excluded folders and links. `left_out` is told what the
    /// walk passed by, as long as it goes on: what the ignore rules hide, links and what is no file or can't be read. A
    /// folder ends in "/".
    FileListing files(const std::string& under = ".", size_t limit = 2000, const std::function<void(const std::string&)>& left_out = nullptr) const;
    /// Case-insensitive text search over the project's UTF-8 files.
    /// `under` is a folder (everything under it) or one file; `glob` keeps the files whose name (or, with a "/", path
    /// under `under`) matches it.
    std::vector<SearchMatch> search(const std::string& query, size_t limit = 100, size_t skip = 0, const std::string& under = ".", const std::string& glob = "") const;
    /// docs/design/harness-parity.md §7: a search with the options Claude Code's Grep has. The pattern is literal unless
    /// `regex`; case-insensitive unless `case_sensitive`. Lines around each match come with `context`.
    struct Grep {
        std::string pattern, under = ".", glob;
        bool regex = false, case_sensitive = false;
        int context = 0;
        size_t limit = 100, skip = 0;
    };
    /// Matching lines (with context lines, text marked by "-" instead of ":" in the output), in file order.
    struct GrepLine {
        std::string path;
        int line;
        std::string text;
        bool match;
    };
    std::vector<GrepLine> grep(const Grep& query, size_t* matched_lines = nullptr) const;
    /// Whether search uses ripgrep when `rg` is on PATH; tests switch it off to compare.
    static inline bool use_ripgrep = true;
    static bool ripgrep_available();

private:
    std::map<std::string, std::set<int>> ripgrep_matches(const Grep& query, const std::vector<std::string>& paths) const;
    std::string root_, project_;
    /// The folder as it was given, when that differs from the real one (a link to it).
    std::string given_;
};

struct DiffLine {
    char kind;  // ' ' same, '+' added, '-' removed
    std::string text;
    int number;  // line number in the new text for same/added lines, in the old text for removed lines
};

/// A file's lines, and how each ends: "\r\n", "\n", or "" for a last line without an ending.
struct FileLines {
    std::vector<std::string> lines, ends;
    /// The ending most of them have.
    std::string usual() const;
};
FileLines file_lines(const std::string& text);

/// Line diff of two texts. `before` is null for a file that did not exist.
std::vector<DiffLine> diff_lines(const std::optional<std::string>& before, const std::string& after);
struct DiffCounts { int added = 0, removed = 0; };
DiffCounts diff_counts(const std::optional<std::string>& before, const std::string& after);

/// The three suggestions under the new-session composer (docs/design/thread-first.md §6), naming a real file of the
/// project: "Explain this project", "Find bugs in index.html", "Add a dark mode" for a site; for other code
/// "Find bugs in <main file>" and "Add tests for <main file>"; "Find likely bugs" and "Add tests for the main code"
/// when no file stands out.
std::vector<std::string> starter_suggestions(const std::string& project);

}  // namespace mason
