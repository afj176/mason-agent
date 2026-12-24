// Which files an AGENTS.md or CLAUDE.md may bring into the prompt (docs/design/review-fixes.md §4). @path in a project's
// file reads files inside the project, after links are followed, and none while the folder isn't trusted; in a personal
// file it reads files in the user's own folders. A protected file (.env, a private key, Git's own files) is never read,
// and each file is read once. The same rules and words as Windows (CodeImports.cs) and macOS (Imports.swift).
#pragma once
#include "util.hpp"

#include <set>

namespace mason {

class Imports {
public:
    static constexpr const char* kOutsideProject = "outside the project";
    static constexpr const char* kOutsideYours = "outside your folders";
    static constexpr const char* kProtected = "a protected file";
    static constexpr const char* kNotTrusted = "this folder isn't trusted";

    Imports() = default;
    /// `home` is the user's home folder, where ~/.mason, ~/.codex and ~/.claude are.
    Imports(const std::string& project, bool trusted, const std::string& home = home_dir());

    struct Found {
        std::string file;     ///< the file to read
        std::string refused;  ///< or why it is not read
    };
    /// The file `@target` in `from` stands for, or why it is not read; neither when there is no such file or the prompt
    /// has it already.
    Found find(const std::string& target, const fs::path& from, bool personal);
    /// The file to read for an instructions file itself, once; empty when it is not read. A project's may be a link: one
    /// that stays inside is read, one that leads elsewhere only once the folder is trusted, and one to a protected file
    /// never.
    std::string open(const fs::path& file, bool personal);
    /// A file was left out only because the folder isn't trusted.
    bool left_out() const { return left_out_; }
    const std::string& home() const { return home_; }

private:
    std::string root_, home_;
    bool trusted_ = false, left_out_ = false;
    std::set<std::string> read_;
};

}  // namespace mason
