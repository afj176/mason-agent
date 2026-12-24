// A diff's changes, put into a file (docs/design/review-fixes.md §24). Both are bytes, split at line feeds only, so a file
// may have any encoding.
#pragma once
#include <optional>
#include <string>
#include <vector>

namespace mason::patch_places {

/// Where each hunk of a diff starts. A line inside a hunk starts with a space, +, - or \, so "@@ " always starts one.
std::vector<size_t> starts(const std::string& diff);
/// Whether a diff is one piece: of a file that was added, deleted or changed mode, or that is no text.
bool one_piece(const std::string& diff);
/// A hunk without its file's header, for a patch that leaves some of the file's hunks out: `moved` counts the lines that
/// the ones before it add. Git looks for a hunk first where it would be in the new file, and among equal lines it would
/// change others.
std::string placed(const std::string& hunk, long& moved);
/// The file with every change of a diff in it, or nothing when one of them has no place there. In a file that is still the
/// one the diff was made from (`as_found`), a change goes where the diff says. In one that changed since, the lines around
/// it have to be there once only: of several equal places the nearest need not be the one that was changed. The other lines
/// stay as they are. A new line comes as the diff has it, or with the file's usual ending where the lines around it end
/// another way than in the diff.
std::optional<std::string> applied(const std::string& diff, const std::string& file, bool as_found);

}  // namespace mason::patch_places
