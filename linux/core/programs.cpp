#include "programs.hpp"

#include "git_state.hpp"
#include "trust.hpp"

#include <unistd.h>

namespace mason::programs {

namespace {

/// The project, the repository it is in, and for a worktree the folder it was made from.
std::vector<std::string> belonging(const std::string& project) {
    std::vector<std::string> folders = {project};
    for (fs::path at = project; at.has_relative_path(); at = at.parent_path()) {
        if (!git_state::is_repository(at.string())) continue;
        folders.push_back(at.string());
        // A worktree's Git data is in /work/site/.git/worktrees/task.
        const fs::path shared = git_state::folder(at.string()).parent_path();
        if (shared.filename() == "worktrees" && shared.parent_path().filename() == ".git") folders.push_back(shared.parent_path().parent_path().string());
        break;
    }
    return folders;
}

}  // namespace

std::string find(const std::string& name, const std::string& project, const std::vector<std::string>& more) {
    const char* path = std::getenv("PATH");
    std::vector<std::string> folders = split(path ? path : "/usr/local/bin:/usr/bin:/bin", ':', false);
    folders.insert(folders.end(), more.begin(), more.end());
    for (const std::string& folder : folders) {
        const std::string program = (fs::path(folder) / name).string();
        std::error_code failure;
        if (starts_with(folder, "/") && ::access(program.c_str(), X_OK) == 0 && !fs::is_directory(program, failure) && !from_project(program, project)) return program;
    }
    return "";
}

bool from_project(const std::string& program, const std::string& project) {
    std::error_code failure;
    const fs::path where = (project.empty() ? fs::current_path(failure) : fs::path(project)).lexically_normal(), written = fs::path(program).lexically_normal();
    // As it is written, with the links to its folder followed, and with its own.
    const std::vector<std::string> places = {written.string(), (fs::path(trust::real(written.parent_path().string())) / written.filename()).string(), trust::real(written.string())};
    const std::string home = trust::real(home_dir());
    for (const std::string& folder : belonging(where.string())) {
        const std::string real = trust::real(folder);
        if (real.empty() || real == "/" || trust::within(real, home)) continue;
        for (const std::string& place : places) {
            if (trust::within(folder, place) || trust::within(real, place)) return true;
        }
    }
    return false;
}

}  // namespace mason::programs
