#include "transfer.hpp"

#include "agent.hpp"
#include "keep.hpp"
#include "put_back.hpp"
#include "sanitized.hpp"
#include "turn_places.hpp"

namespace mason::transfer {

const char* const kHelp =
    "/fork NUMBER [files]     A new session from before request NUMBER; \"files\" also puts the project back as it was then\n"
    "/export FILE [sanitized] Save this session as a file; \"sanitized\" leaves out the project's path, likely secrets, pictures and the text of files\n"
    "/import FILE             Add an exported session to this project";

SessionFork fork(Session& source, SessionStore& store, size_t index, bool restore_files) {
    if (source.state == "Running") throw Error("Stop the request that is running before forking.");
    if (index >= source.turns.size()) throw Error("Give the number of a request in this session.");
    const turn_places::Place place = turn_places::find(source, index);
    if (place.kind != turn_places::Place::Kind::At) throw Error(std::string("That request ") + turn_places::why(place) + (place.kind == turn_places::Place::Kind::Summarized ? " Fork from a later one." : " Fork from another one."));
    const Turn turn = source.turns[index];
    SessionFork made;
    made.request = turn.request;
    if (restore_files) {
        // As "Rewind to here" takes them back: what the user changed since stays and is named (docs/design/review-fixes.md §2).
        const keep::Outcome back = keep::rewind(source, store.home(), index, keep::Rewind::Files);
        store.save(source);
        made.restored = back.done;
        made.skipped = back.conflicts;
        made.kept = put_back::words(back.kept);
        made.saved = put_back::saved_words(back.saved);
    }
    Session copy = store.create(source.workspace, auto_or_full(source.permission) ? Permission::ReviewEdits : source.permission);
    copy.title = (utf8_length(source.title) > 46 ? utf8_prefix(source.title, 46) + "…" : source.title) + " · fork";
    copy.ask_only = source.ask_only;
    copy.agent = source.agent;
    copy.messages = source.messages;
    copy.turns = source.turns;
    copy.earlier = source.earlier;
    copy.pending_note = turn_places::cut(copy, index, place.at);
    copy.activities.assign(source.activities.begin(), source.activities.begin() + static_cast<std::ptrdiff_t>(std::min(turn.first_activity, source.activities.size())));
    copy.archived = source.archived;
    copy.compactions = source.compactions;
    copy.milestones = source.milestones;
    copy.detail = "Forked before “" + (utf8_length(turn.request) > 50 ? utf8_prefix(turn.request, 50) + "…" : turn.request) + "”. Edit the request and send it.";
    if (restore_files) {
        copy.detail += " Files put back: " + std::to_string(made.restored.size()) + (made.skipped.empty() ? "." : "; changed since and left alone: " + join(made.skipped, ", ") + ".");
        if (!made.saved.empty()) copy.detail += " " + made.saved;
        if (!made.kept.empty()) copy.detail += " Could not be put back: " + made.kept + ".";
    }
    store.save(copy);
    made.session = copy;
    return made;
}

ExportLine export_line(const std::string& typed) {
    const std::string line = trim(typed);
    const auto asks = [](const std::string& word) { return to_lower(word) == "sanitized"; };
    const size_t first = line.find_first_of(" \t"), last = line.find_last_of(" \t");
    if (first == std::string::npos) return {asks(line) ? "" : line, asks(line)};
    if (asks(line.substr(last + 1))) return {trim(line.substr(0, last)), true};
    if (asks(line.substr(0, first))) return {trim(line.substr(first)), true};
    return {line, false};
}

std::string export_session(const Session& session, bool sanitize) {
    Session copy = sanitize ? sanitized::copy(session) : session;
    copy.pending_input.clear();
    const json exported = {{"format", kFormat}, {"app", "Mason Agent"}, {"at", now_iso()}, {"sanitized", sanitize}, {"session", to_json(copy)}};
    return exported.dump(1, ' ', false, json::error_handler_t::replace);
}

Session import_session(const std::string& data, SessionStore& store, const std::string& workspace) {
    if (data.size() > kMaxBytes) throw Error("The session file is larger than 24 MiB.");
    const json exported = outside_json(data);
    if (!exported.is_object() || !exported.contains("session") || !exported["session"].is_object()) throw Error("That file is not a Mason session export.");
    if (exported.value("format", 0) != kFormat) throw Error("That session export is in a format this version does not read.");
    Session source;
    try {
        source = session_from_json(exported["session"]);
    } catch (const std::exception&) {
        throw Error("That file is not a Mason session export.");
    }
    Session target = store.create(workspace);
    target.title = source.title + " · imported";
    target.messages = source.messages;
    target.activities = source.activities;
    target.turns = source.turns;
    for (Turn& turn : target.turns) {
        turn.changes.clear();
        turn.design.clear();
        turn.others.reset();
        turn.unread.clear();
        turn.undone = false;
        turn.undo_number.reset();
    }
    target.ask_only = source.ask_only;
    target.agent = source.agent;
    target.archived = source.archived;
    target.compactions = source.compactions;
    target.earlier = source.earlier;
    target.detail = std::string("Imported ") + (exported.value("sanitized", false) ? "a sanitized" : "a") + " session. File history and undo stay with the original.";
    store.save(target);
    return target;
}

}  // namespace mason::transfer
