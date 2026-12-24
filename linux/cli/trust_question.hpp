// docs/design/review-fixes.md §4: mason asks once whether it may work in a folder. A pipe and `mason exec` have nobody to
// ask: the run goes on without the parts of the project that act by themselves, and says so.
#pragma once
#include "util.hpp"

namespace mason {

/// Whether mason goes on in this folder. Nothing of the folder was read yet, and nothing changes when the user leaves.
/// `yes` is --trust: the user's answer, given beforehand. `home` is Mason's data folder.
bool enter_folder(const std::string& folder, const fs::path& home, bool yes = false);
/// What a run left out of a folder that isn't trusted, once, on stderr: apart from the answer a script reads.
void say_left_out();

}  // namespace mason
