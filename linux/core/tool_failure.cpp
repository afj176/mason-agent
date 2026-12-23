#include "tool_failure.hpp"

#include <system_error>

namespace mason::tool_failure {

const char* const kInternal = "Mason ran into a problem of its own with this step, so it may not have finished. Check what changed before you go on.";

std::string words(const std::exception& error) {
    if (dynamic_cast<const Error*>(&error)) return error.what();
    if (const auto* file = dynamic_cast<const fs::filesystem_error*>(&error); file && !file->path1().empty()) return file->path1().string() + ": " + file->code().message() + ".";
    if (const auto* system = dynamic_cast<const std::system_error*>(&error)) return system->code().message() + ".";
    return kInternal;
}

}  // namespace mason::tool_failure
