#pragma once
// What the user changes in a session while a run works on a copy of its own (docs/design/review-fixes.md §19): the
// difference between two copies, field by field, that can be made in a third. What belongs to the run is never in it.
#include "session.hpp"

namespace mason::session_changes {

/// What the user changed between two copies of a session.
SessionChange between(const Session& before, const Session& after);
/// Makes the change in another copy. Making it twice is the same as once.
void make(const SessionChange& change, Session& session);

}  // namespace mason::session_changes
