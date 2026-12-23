// The sessions a window has open, so another mason can have the rest (docs/design/review-fixes.md §14).
#pragma once
#include <map>
#include <set>

#include "session.hpp"

namespace mason {

/// A window opens the session it shows and the one whose request runs. A session that another program has open shows for
/// reading; when that program is done with it, the window opens it and shows what was done there.
class OpenSessions {
public:
    explicit OpenSessions(SessionStore& store) : store_(store) {}

    struct View {
        /// Another program has the session open: it can be read here, not changed.
        bool elsewhere = false;
        /// The session as that program left it, when it changed since this window last had it.
        std::optional<Session> changed;
    };
    /// Called when another session comes into view, and every second. `running` is the session a request runs in here.
    View show(const std::string& id, const std::string& running);
    /// Opens a session to change it: false while another program has it. `changed` as in View.
    bool claim(const std::string& id, std::optional<Session>& changed);
    /// A terminal handed the session over with /design open and goes on with it too. Such a session is open here only
    /// while something is done in it, so each side can go on when the other is at rest.
    void share(const std::string& id) { shared_.insert(id); }

private:
    SessionStore& store_;
    std::set<std::string> shared_;
    /// Each session's file as this window last knew it.
    std::map<std::string, std::string> known_;
    std::string print(const std::string& id) const;
    std::optional<Session> read_if_changed(const std::string& id, bool open);
};

}  // namespace mason
