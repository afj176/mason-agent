// The sanitized copy of a session (docs/design/review-fixes.md §12). It starts empty and takes over only what was cleaned,
// so anything a session comes to hold later stays home until it is added here. What files held is left out; their paths
// and how many lines it was stay. Windows CodeSanitizedCopy.cs and macOS SanitizedCopy.swift leave out the same.
#pragma once
#include "session.hpp"

namespace mason::sanitized {

inline constexpr const char* kWorkspace = "<workspace>";
/// What an export says about itself, in the same words on every platform.
inline constexpr const char* kSanitized =
    "The copy leaves out the project's path, likely secrets, pictures, and the text of files that Mason read or changed. What commands and searches showed stays, so look through the copy before you share it.";
inline constexpr const char* kWhole = "The file holds the whole conversation, with the text of files that Mason read or changed.";
inline constexpr const char* kPictureLeftOut = "[picture left out]";

Session copy(const Session& session);

}  // namespace mason::sanitized
