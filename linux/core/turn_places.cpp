#include "turn_places.hpp"

#include <algorithm>

#include "harness.hpp"

namespace mason::turn_places {
namespace {

/// Whether the request stands in the message on lines of its own; what goes with a request comes before or after it.
bool carries(const std::string& content, const std::string& request) {
    const auto breaks = [](char c) { return c == '\n' || c == '\r'; };
    for (size_t found = content.find(request); found != std::string::npos; found = content.find(request, found + 1)) {
        const size_t end = found + request.size();
        if ((found == 0 || breaks(content[found - 1])) && (end == content.size() || breaks(content[end]))) return true;
    }
    return false;
}

/// The one message that carries the request's words, for a session saved without places. A request typed twice, or words
/// that stand in two messages, could be either, so they count as not found.
Place search(const Session& session, size_t turn) {
    const std::string request = trim(session.turns[turn].request);
    if (request.empty() || std::count_if(session.turns.begin(), session.turns.end(), [&](const Turn& other) { return trim(other.request) == request; }) != 1) return {};
    Place found;
    for (size_t i = 0; i < session.messages.size(); i++) {
        const ChatMessage& message = session.messages[i];
        if (message.role != "user" || compaction::carries_summary(message.content) || !carries(message.content, request)) continue;
        if (found.kind == Place::Kind::At) return {};
        found = {Place::Kind::At, i};
    }
    return found;
}

}  // namespace

Place find(const Session& session, size_t turn) {
    if (turn >= session.turns.size()) return {};
    if (const std::optional<std::ptrdiff_t> first = session.turns[turn].first_message) {
        if (*first == kGone) return {Place::Kind::Summarized, 0};
        const size_t at = static_cast<size_t>(*first);
        if (at == session.messages.size() || (at < session.messages.size() && session.messages[at].role == "user")) return {Place::Kind::At, at};
    }
    return search(session, turn);
}

const char* why(const Place& place) {
    return place.kind == Place::Kind::Summarized ? "was replaced by a summary when the session was compacted."
                                                 : "can't be found in this conversation, which an earlier version of Mason saved.";
}

void inserted(Session& session, size_t at) {
    for (Turn& turn : session.turns) {
        if (turn.first_message && *turn.first_message >= static_cast<std::ptrdiff_t>(at)) ++*turn.first_message;
    }
}

void shortened(Session& session, size_t kept_from, bool added) {
    const auto start = static_cast<std::ptrdiff_t>(kept_from);
    for (Turn& turn : session.turns) {
        if (turn.first_message && *turn.first_message != kGone) turn.first_message = *turn.first_message < start ? kGone : *turn.first_message - start + (added ? 2 : 1);
    }
}

std::string cut(Session& session, size_t turn, size_t at) {
    const size_t instructions = !session.messages.empty() && session.messages.front().role == "system" ? 1 : 0;
    session.messages.erase(session.messages.begin() + static_cast<std::ptrdiff_t>(std::min(at, session.messages.size())), session.messages.end());
    session.turns.erase(session.turns.begin() + static_cast<std::ptrdiff_t>(turn), session.turns.end());
    if (!session.earlier) return "";
    const std::string written = session.earlier->text();
    session.earlier->requests = compaction::recent_requests(session);
    const std::string left = session.earlier->text();
    if (at <= instructions) return left;
    for (ChatMessage& message : session.messages) {
        if (message.role != "user") continue;
        const size_t found = message.content.find(written);
        if (found == std::string::npos) continue;
        message.content.replace(found, written.size(), left);
        break;
    }
    return "";
}

}  // namespace mason::turn_places
