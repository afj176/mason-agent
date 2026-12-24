// Regular expressions that read a text in one pass (docs/design/review-fixes.md §25). The standard library's matcher
// calls itself for every character it repeats over, so one long line of a file, a page or a reply runs out of stack and
// ends the program, and some patterns double their time with every character. This one keeps the places a pattern can
// be in side by side and moves them along the text together: its memory depends on the pattern alone and its time grows
// with the text. The names and the ECMAScript syntax are the standard library's, so a pattern reads the same here.
// What differs: a text is read by its UTF-8 characters, so "." and "[^x]" take a whole character, and a "{" that
// begins no count stands for itself. A repeat whose part would rather match nothing, as in "(a*?)*", may end sooner.
#pragma once
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

namespace mason::rx {

/// A pattern that can't be read. The message is a short phrase for the person who wrote it.
struct regex_error : std::runtime_error {
    using std::runtime_error::runtime_error;
};

namespace regex_constants {
using match_flag_type = unsigned;
inline constexpr match_flag_type match_default = 0;
inline constexpr match_flag_type match_continuous = 1;   ///< only at the first character
inline constexpr match_flag_type format_first_only = 2;  ///< regex_replace changes one match
}  // namespace regex_constants

struct Program;

class regex {
public:
    using flag_type = unsigned;
    static constexpr flag_type ECMAScript = 1;
    static constexpr flag_type icase = 2;
    regex() = default;
    explicit regex(const std::string& pattern, flag_type flags = ECMAScript);
    const Program* program() const { return program_.get(); }

private:
    std::shared_ptr<const Program> program_;
};

/// One group of a match, as a part of the text that was searched.
struct sub_match {
    std::string::const_iterator first, second;
    bool matched = false;
    std::string str() const { return matched ? std::string(first, second) : std::string(); }
    std::ptrdiff_t length() const { return matched ? second - first : 0; }
};

class smatch {
public:
    size_t size() const { return groups_.size(); }
    bool empty() const { return groups_.empty(); }
    const sub_match& operator[](size_t group) const { return group < groups_.size() ? groups_[group] : none_; }
    std::string str(size_t group = 0) const { return (*this)[group].str(); }
    std::ptrdiff_t position(size_t group = 0) const { return (*this)[group].first - begin_; }
    std::ptrdiff_t length(size_t group = 0) const { return (*this)[group].length(); }
    const sub_match& suffix() const { return suffix_; }

private:
    friend struct Reader;
    std::vector<sub_match> groups_;
    sub_match suffix_, none_;
    std::string::const_iterator begin_;
};

/// Whether the pattern matches somewhere in the text: the first place, and there the way the pattern prefers.
bool regex_search(const std::string& text, const regex& pattern, regex_constants::match_flag_type flags = regex_constants::match_default);
bool regex_search(const std::string& text, smatch& match, const regex& pattern, regex_constants::match_flag_type flags = regex_constants::match_default);
bool regex_search(const std::string&& text, smatch& match, const regex& pattern, regex_constants::match_flag_type flags = regex_constants::match_default) = delete;
bool regex_search(std::string::const_iterator first, std::string::const_iterator last, smatch& match, const regex& pattern, regex_constants::match_flag_type flags = regex_constants::match_default);
/// Whether the pattern matches the whole text.
bool regex_match(const std::string& text, const regex& pattern);
bool regex_match(const std::string& text, smatch& match, const regex& pattern);
bool regex_match(const std::string&& text, smatch& match, const regex& pattern) = delete;
/// The text with every match replaced. In `with`, $1 to $99 are the groups, $& the whole match and $$ a dollar sign.
std::string regex_replace(const std::string& text, const regex& pattern, const std::string& with, regex_constants::match_flag_type flags = regex_constants::match_default);

/// The matches of a text one after the other. The text must outlive it.
class sregex_iterator {
public:
    sregex_iterator() = default;
    sregex_iterator(std::string::const_iterator first, std::string::const_iterator last, const regex& pattern);
    const smatch& operator*() const { return match_; }
    const smatch* operator->() const { return &match_; }
    sregex_iterator& operator++();
    bool operator==(const sregex_iterator& other) const { return done_ == other.done_ && (done_ || match_[0].first == other.match_[0].first); }
    bool operator!=(const sregex_iterator& other) const { return !(*this == other); }

private:
    std::string::const_iterator first_, last_;
    regex pattern_;
    smatch match_;
    bool done_ = true;
};

/// How much work one search may do when its pattern looks ahead or repeats an earlier group (\1): only those can take
/// longer than the text is long. Past it the search ends without a match. Settable for tests.
extern size_t work_limit;

}  // namespace mason::rx
