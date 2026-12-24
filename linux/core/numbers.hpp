// Numbers as files, commands, pages and replies write them: digits and a point. The language of the system decides how
// a number looks on many desktops (1.240,5), and must decide nothing here (docs/design/review-fixes.md §25). Nothing
// here throws: a number that isn't one, or that is too large to hold, is no number.
#pragma once
#include <optional>
#include <string>

namespace mason {

/// A whole number and nothing else: a line, a count, a port. Nothing when the text isn't one or it doesn't fit an int.
std::optional<int> whole_number(const std::string& text);
/// The number a text starts with, after spaces: "1.5px" is 1.5. Nothing when it starts with none, or with one that isn't finite.
std::optional<double> decimal_number(const std::string& text);
/// `value` rounded to `places` digits after the point, all of them written: "0.80".
std::string fixed_text(double value, int places);
/// The same without the zeros at the end: "0.8", "1240".
std::string decimal_text(double value, int places);
/// A count in a sentence: "12,345".
std::string grouped_text(long long value);

}  // namespace mason
