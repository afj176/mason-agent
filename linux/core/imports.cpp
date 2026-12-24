#include "imports.hpp"

#include "trust.hpp"
#include "workspace.hpp"

#include <algorithm>

namespace mason {

namespace {

/// A name below `below` that Mason never reads: .env, a private key, Git's own files.
bool guarded(const std::string& real, const std::string& below) {
    const std::vector<std::string> parts = split(real.substr(below.size()), '/', false);
    return std::any_of(parts.begin(), parts.end(), Workspace::forbidden);
}

/// A plain file: reading a pipe or a device could wait for ever.
bool is_file(const std::string& path) {
    std::error_code failure;
    return fs::is_regular_file(path, failure);
}

}  // namespace

Imports::Imports(const std::string& project, bool trusted, const std::string& home) : root_(trust::real(project)), home_(trust::real(home)), trusted_(trusted) {}

Imports::Found Imports::find(const std::string& target, const fs::path& from, bool personal) {
    const std::string folder = trust::real(from.parent_path().string());
    const std::string real = trust::real(starts_with(target, "~/") ? home_ + target.substr(1) : target[0] == '/' ? target : folder + "/" + target);
    if (!is_file(real)) return {};
    // A file above the project (the repository's own AGENTS.md) names files below its own folder.
    const std::vector<std::string> allowed = personal ? std::vector<std::string>{home_, folder} : std::vector<std::string>{trust::within(root_, folder) ? root_ : folder};
    const auto inside = std::find_if(allowed.begin(), allowed.end(), [&](const std::string& each) { return trust::within(each, real); });
    if (inside == allowed.end()) return {"", personal ? kOutsideYours : kOutsideProject};
    if (guarded(real, *inside)) return {"", kProtected};
    if (!personal && !trusted_) {
        left_out_ = true;
        return {"", kNotTrusted};
    }
    if (!read_.insert(real).second) return {};
    return {real, ""};
}

std::string Imports::open(const fs::path& file, bool personal) {
    const std::string folder = trust::real(file.parent_path().string()), real = trust::real(file.string());
    if (!is_file(real)) return "";
    if (!personal && real != folder + "/" + file.filename().string()) {
        const std::string inside = trust::within(root_, real) ? root_ : trust::within(folder, real) ? folder : "";
        if (guarded(real, inside)) return "";
        if (inside.empty() && !trusted_) {
            left_out_ = true;
            return "";
        }
    }
    return read_.insert(real).second ? real : "";
}

}  // namespace mason
