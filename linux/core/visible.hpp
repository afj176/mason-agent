// Text from the model or a project as it can be shown (docs/design/review-fixes.md §22). A terminal acts on control
// characters, and some marks turn the text after them around, so a line could look like another one. Each of them shows as
// a sign of its own; line breaks, tabs and all other text stay as they are.
#pragma once
#include <string>

namespace mason::visible {

/// "␛[2K" for an escape, "␍" for a lone carriage return, "<U+202E>" for a mark that turns text around.
std::string text(const std::string& given);
/// The same on one line: line breaks show as signs too and a tab is a blank. For a name or a label.
std::string line(const std::string& given);
/// The same for a line of JSON, with JSON's own escapes: whoever reads it gets the text as it was.
std::string json(const std::string& given);
/// At most this many characters of a text. When that is not all of it, a last line says how much is missing.
std::string part(const std::string& given, size_t most);
/// Text on its way to a terminal. Mason writes its own colours with `mark` in place of the escape character, and only
/// those become escapes again. The terminal picks another mark on every start, so no text can know it.
std::string print(const std::string& given, const std::string& mark);

}  // namespace mason::visible
