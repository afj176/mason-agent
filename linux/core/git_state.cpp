#include "git_state.hpp"

#include "shell.hpp"

namespace mason::git_state {

namespace {
constexpr const char* kGit = "git -c core.hooksPath=/dev/null -c core.fsmonitor= -c core.quotepath=off";
}  // namespace

bool is_repository(const std::string& root) {
    std::error_code failure;
    return fs::exists(fs::path(root) / ".git", failure);
}

std::pair<int, std::string> run(const Workspace& workspace, const std::string& arguments, double seconds) {
    std::string output;
    const CommandResult result = shell::run(std::string(kGit) + " " + arguments + " 2>/dev/null", workspace, false, seconds, nullptr, [&output](const char* data, size_t size) { output.append(data, size); });
    return {result.timed_out ? -1 : result.exit_code, output};
}

std::optional<Status> status(const Workspace& workspace) {
    if (!is_repository(workspace.root())) return std::nullopt;
    const auto [code, output] = run(workspace, "status --porcelain=v1 -z --untracked-files=all -- .", 60);
    if (code != 0) return std::nullopt;
    Status found;
    const auto [head_code, head] = run(workspace, "rev-parse -q --verify HEAD", 30);
    if (head_code == 0) found.head = trim(head);
    std::vector<std::string> fields;
    std::string field;
    for (char c : output) {
        if (c == '\0') { fields.push_back(field); field.clear(); }
        else field += c;
    }
    if (!field.empty()) fields.push_back(field);
    for (size_t i = 0; i < fields.size(); i++) {
        const std::string& entry = fields[i];
        if (entry.size() < 4) continue;
        const std::string code_pair = entry.substr(0, 2);
        const std::string path = entry.substr(3);
        // A rename or copy names its source in the next field: that path is gone from the work tree.
        if (code_pair[0] == 'R' || code_pair[0] == 'C') {
            if (i + 1 < fields.size() && code_pair[0] == 'R') found.files.push_back({fields[i + 1], true});
            i++;
        }
        // A nested repository or worktree shows as its folder.
        if (path.empty() || path.back() == '/') continue;
        const bool added = code_pair == "??" || code_pair[0] == 'A' || code_pair[0] == 'R' || code_pair[0] == 'C';
        found.files.push_back({path, !added && !found.head.empty()});
    }
    return found;
}

std::vector<std::optional<std::string>> head_contents(const Workspace& workspace, const std::vector<std::string>& paths) {
    std::vector<std::optional<std::string>> contents(paths.size());
    if (paths.empty()) return contents;
    const fs::path list = fs::temp_directory_path() / ("mason-cat-" + new_id() + ".txt");
    {
        std::string text;
        for (const std::string& path : paths) text += "HEAD:" + path + "\n";
        write_file_atomic(list, text);
    }
    const auto [code, output] = run(workspace, "cat-file --batch < " + shell::quote(list.string()), 120);
    std::error_code ignored;
    fs::remove(list, ignored);
    if (code != 0) return contents;
    // Each answer is "<id> <type> <size>\n<content>\n", or "<name> missing\n".
    size_t at = 0;
    for (size_t i = 0; i < paths.size() && at < output.size(); i++) {
        const size_t end = output.find('\n', at);
        if (end == std::string::npos) break;
        const std::string header = output.substr(at, end - at);
        at = end + 1;
        const std::vector<std::string> parts = split(header, ' ', false);
        if (parts.size() != 3) continue;  // missing, or not a blob
        size_t size = 0;
        try {
            size = static_cast<size_t>(std::stoull(parts[2]));
        } catch (const std::exception&) {
            break;
        }
        if (at + size > output.size()) break;
        if (parts[1] == "blob") contents[i] = output.substr(at, size);
        at += size + 1;
    }
    return contents;
}

bool add_worktree(const Workspace& workspace, const fs::path& folder) {
    std::error_code failure;
    fs::create_directories(folder.parent_path(), failure);
    return run(workspace, "worktree add --detach -q " + shell::quote(folder.string()) + " HEAD", 300).first == 0;
}

void remove_worktree(const Workspace& workspace, const fs::path& folder) {
    run(workspace, "worktree remove --force " + shell::quote(folder.string()), 120);
    std::error_code ignored;
    if (fs::exists(folder, ignored)) fs::remove_all(folder, ignored);
    run(workspace, "worktree prune", 60);
}

}  // namespace mason::git_state
