#pragma once
#include "util.hpp"

/// What a call that went wrong says to the model and in the thread (docs/design/review-fixes.md §7). Whatever a tool ran
/// into is that call's result, and the run goes on.
namespace mason::tool_failure {

/// What is said about a mistake in Mason itself, where the error's own words would mean nothing to anyone.
extern const char* const kInternal;

/// A tool's own words as they are, and the system's about a file.
std::string words(const std::exception& error);

}  // namespace mason::tool_failure
