#include "session_changes.hpp"

#include <algorithm>

namespace mason::session_changes {

namespace {

template <typename Value>
void value(SessionChange& change, const Session& before, const Session& after, Value Session::*field) {
    if (before.*field == after.*field) return;
    change.push_back([field, chosen = after.*field](Session& session) { session.*field = chosen; });
}

template <typename Entry>
auto named(std::vector<Entry>& entries, std::string Entry::*name, const std::string& wanted) {
    return std::find_if(entries.begin(), entries.end(), [&](const Entry& entry) { return entry.*name == wanted; });
}

/// A list the user adds to, changes and takes from. Only what the user did is repeated: a comment the run was given
/// is gone from its copy and stays gone.
template <typename Entry>
void entries(SessionChange& change, const Session& before, const Session& after, std::vector<Entry> Session::*list, std::string Entry::*name) {
    std::vector<Entry> had = before.*list, has = after.*list;
    for (const Entry& entry : had) {
        if (named(has, name, entry.*name) != has.end()) continue;
        change.push_back([list, name, gone = entry.*name](Session& session) {
            std::vector<Entry>& there = session.*list;
            there.erase(std::remove_if(there.begin(), there.end(), [&](const Entry& item) { return item.*name == gone; }), there.end());
        });
    }
    for (const Entry& entry : has) {
        const auto was = named(had, name, entry.*name);
        if (was != had.end() && *was == entry) continue;
        change.push_back([list, name, entry](Session& session) {
            std::vector<Entry>& there = session.*list;
            const auto found = named(there, name, entry.*name);
            if (found != there.end()) *found = entry;
            else there.push_back(entry);
        });
    }
}

}  // namespace

SessionChange between(const Session& before, const Session& after) {
    SessionChange change;
    value(change, before, after, &Session::title);
    value(change, before, after, &Session::permission);
    value(change, before, after, &Session::ask_only);
    value(change, before, after, &Session::network);
    value(change, before, after, &Session::agent);
    value(change, before, after, &Session::reasoning);
    value(change, before, after, &Session::automatic_compaction);
    value(change, before, after, &Session::changes_mode);
    value(change, before, after, &Session::commit_after_run);
    entries(change, before, after, &Session::comments, &ReviewComment::id);
    entries(change, before, after, &Session::milestones, &Milestone::id);
    entries(change, before, after, &Session::decisions, &FileDecision::path);
    return change;
}

void make(const SessionChange& change, Session& session) {
    for (const auto& edit : change) edit(session);
}

}  // namespace mason::session_changes
