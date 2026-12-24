// docs/design/review-fixes.md §26: a saved file that can't be read is never written over, because everything in it would be
// lost. What the user entered stays as it is: the change is refused and the file named. The same words as Windows
// (CodeSavedFile).
#pragma once
#include "util.hpp"

#include <nlohmann/json.hpp>

#include <fstream>
#include <iterator>
#include <string_view>

namespace mason::saved_file {

/// What the file holds, or null when there is none yet or nothing in it: after a power cut a file can be there without its
/// content, and then nothing is lost by writing it again. Throws when it can't be read.
inline nlohmann::json read(const fs::path& file) {
    std::error_code failure;
    if (!fs::exists(file, failure) && !failure) return nullptr;
    std::ifstream in(file, std::ios::binary);
    if (!in) throw Error("Cannot read " + file.string() + ".");
    // Read this way, an error in the middle of the file is thrown too, and a part is never taken for the whole.
    const std::string text{std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
    if (text.find_first_not_of(std::string_view(" \t\r\n\0", 5)) == std::string::npos) return nullptr;
    return nlohmann::json::parse(text);
}

/// Where its content is listed: "This project's saved rules could not be read: 1f2e.json." `what` is what it holds.
inline std::string unread(const std::string& what, const fs::path& file) { return what + " could not be read: " + file.filename().string() + "."; }
/// The answer to a change.
inline std::string refusal(const std::string& what, const fs::path& file) {
    return what + " could not be read, so nothing was changed. Repair or remove this file first: " + file.string();
}

}  // namespace mason::saved_file
