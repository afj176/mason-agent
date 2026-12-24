#include "open_sessions.hpp"

namespace mason {

std::string OpenSessions::print(const std::string& id) const { return disk_print({store_.folder() / (id + ".json")}, 0); }

std::optional<Session> OpenSessions::read_if_changed(const std::string& id, bool open) {
    const std::string now = print(id);
    const auto known = known_.find(id);
    if (known != known_.end() && known->second == now) return std::nullopt;
    known_[id] = now;
    return open ? store_.open(id) : store_.reload(id);
}

OpenSessions::View OpenSessions::show(const std::string& id, const std::string& running) {
    std::set<std::string> stay = {running};
    if (!shared_.count(id)) stay.insert(id);
    // As this window left them: what differs later was done by another program.
    for (const std::string& left : store_.leave(stay)) known_[left] = print(left);
    View view;
    if (id.empty() || id == running || store_.has(id)) return view;
    view.elsewhere = store_.elsewhere(id);
    if (!view.elsewhere && !shared_.count(id)) {
        std::optional<Session> changed;
        view.elsewhere = !claim(id, changed);
        view.changed = std::move(changed);
        return view;
    }
    view.changed = read_if_changed(id, false);
    return view;
}

bool OpenSessions::claim(const std::string& id, std::optional<Session>& changed) {
    if (store_.has(id)) return true;
    if (!store_.take(id)) return false;
    changed = read_if_changed(id, true);
    return true;
}

}  // namespace mason
