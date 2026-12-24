// The one ignore engine (docs/design/harness-parity.md §1): nested .gitignore files, .git/info/exclude, the global git
// excludes file and .masonignore, with git's rules (last match wins, ! negates, a trailing / means a folder, a / inside
// anchors to the file's folder, ** crosses folders). It filters listing, search and the repository map; it never
// blocks reading or editing a path the model names.
#pragma once
#include "util.hpp"
#include "rx.hpp"

#include <map>
#include <mutex>

namespace mason {

class IgnoreRules {
public:
    explicit IgnoreRules(const std::string& root);
    /// Whether a project-relative path is ignored. `directory` says whether it is a folder. A path under an ignored
    /// folder is ignored too.
    bool ignored(const std::string& relative, bool directory) const;
    /// Only this path, not its folders: for a walk that already skipped ignored folders.
    bool ignored_here(const std::string& relative, bool directory) const;

    struct Rule {
        std::string base;  ///< the folder of the file the rule came from, project-relative ("" for the project)
        rx::regex match;
        bool negate = false, directory_only = false, anchored = false;
    };
    /// Reads rules in gitignore syntax, for a file in folder `base`.
    static std::vector<Rule> parse(const std::string& text, const std::string& base);
    /// Whether a project file holds rules, so that a change to it can hide other files.
    static bool holds_rules(const std::string& path);

private:
    const std::vector<Rule>& rules_in(const std::string& folder) const;
    std::string root_;
    std::vector<Rule> global_;
    mutable std::map<std::string, std::vector<Rule>> folders_;
    mutable std::mutex lock_;
};

}  // namespace mason
