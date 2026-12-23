// Where each request's messages begin in the conversation (docs/design/review-fixes.md §15). Rewind and fork cut there,
// so mentions, pictures and messages sent during a run don't move the cut. macOS TurnPlaces.swift keeps the same places;
// Windows keeps them as CodeTurn.MessageIndex and never takes messages out.
#pragma once
#include "session.hpp"

namespace mason::turn_places {

/// Turn::first_message of a request whose messages a summary replaced.
inline constexpr std::ptrdiff_t kGone = -1;

struct Place {
    enum class Kind {
        At,
        Summarized,  ///< A summary stands where the request's messages were.
        Unknown,     ///< The session was saved without places and the request can't be found for certain.
    };
    Kind kind = Kind::Unknown;
    size_t at = 0;
};
Place find(const Session& session, size_t turn);
/// Why a request that isn't At a place can't be cut at: the end of a sentence that begins with "That message".
const char* why(const Place& place);

/// A message was put in at `at`: each request that begins there or later moves on by one.
void inserted(Session& session, size_t at);
/// A summary took the place of the messages after the instructions up to `kept_from`; `added` when it stands in a message
/// of its own.
void shortened(Session& session, size_t kept_from, bool added);
/// Takes request `turn` and all after it out of the conversation, which is cut at `at`. A summary in the first message
/// that goes stays: it is returned, to travel with the next request. One in a message that stays no longer lists the
/// requests that were taken back.
std::string cut(Session& session, size_t turn, size_t at);

}  // namespace mason::turn_places
