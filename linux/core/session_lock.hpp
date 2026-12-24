// A session is open in one program at a time (docs/design/review-fixes.md §14).
#pragma once

#include "util.hpp"

namespace mason::session_lock {

/// What mason says when another program has the session that was named.
inline constexpr const char* kElsewhere = "That session is open in another mason. Close it there, or start a new one with mason.";
/// What the app says about the session in view, which it shows for reading.
inline constexpr const char* kReading = "This session is open in another Mason. Close it there, or start a new session.";
/// Beside --resume, when newer sessions than the one it opened are in use: `titles` are theirs, newest first.
std::string skipped(const std::vector<std::string>& titles);
/// Whether something typed in `mason` leaves its session and the project's files as they are: a command that shows
/// something, goes on in another session or sets up this computer. Only those run while Mason Agent works in the session.
/// A command that isn't known here counts as one that changes them.
bool leaves_alone(const std::string& typed);

/// Takes the session's lock for this program, until `release` or until the program ends, whatever ends it. The lock is
/// an flock on a small file next to the session, which commands Mason starts don't inherit. True as well when this
/// program has it already, and where files can't be locked at all; false while another program has it.
bool take(const fs::path& file);
bool held(const fs::path& file);
void release(const fs::path& file);
/// The lock files this program has in the folder.
std::vector<fs::path> held_in(const fs::path& folder);
/// Whether another program has the lock now.
bool elsewhere(const fs::path& file);

}  // namespace mason::session_lock
