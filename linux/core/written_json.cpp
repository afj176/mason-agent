#include "written_json.hpp"

#include "util.hpp"

#include <charconv>

namespace mason {

namespace {

constexpr size_t kNowhere = std::string::npos;
/// More brackets inside each other than any call has. What reads them one inside the other keeps its stack.
constexpr size_t kDeepest = 64;

bool is_space(char c) { return c == ' ' || (c >= '\t' && c <= '\r'); }
bool is_plain(char c) { return (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'); }
bool is_mark(char c) { return c == '{' || c == '}' || c == '[' || c == ']' || c == ':' || c == ',' || c == '"' || c == '-' || c == '+' || c == '.'; }

/// Whether the text is the beginning of a JSON value. Its texts between quotes are complete.
bool begins(const std::string& text) {
    enum class Next { Value, ValueOrEnd, Key, KeyOrEnd, Colon, CommaOrEnd };
    Next next = Next::Value;
    std::string open;
    size_t at = 0;
    while (at < text.size()) {
        const char c = text[at];
        const bool value = next == Next::Value || next == Next::ValueOrEnd;
        if (is_space(c)) {
            at++;
        } else if ((c == '{' || c == '[') && value) {
            open.push_back(c == '{' ? '}' : ']');
            next = c == '{' ? Next::KeyOrEnd : Next::ValueOrEnd;
            at++;
        } else if (c == '}' || c == ']') {
            const bool fits = next == Next::CommaOrEnd || (next == Next::ValueOrEnd && c == ']') || (next == Next::KeyOrEnd && c == '}');
            if (!fits || open.empty() || open.back() != c) return false;
            open.pop_back();
            next = Next::CommaOrEnd;
            at++;
        } else if (c == ',') {
            if (next != Next::CommaOrEnd || open.empty()) return false;
            next = open.back() == '}' ? Next::Key : Next::Value;
            at++;
        } else if (c == ':') {
            if (next != Next::Colon) return false;
            next = Next::Value;
            at++;
        } else if (c == '"') {
            if (next == Next::Colon || next == Next::CommaOrEnd) return false;
            const bool key = !value;
            for (at++; at < text.size() && text[at] != '"'; at++) {
                if (text[at] == '\\') at++;
            }
            at++;
            next = key ? Next::Colon : Next::CommaOrEnd;
        } else {
            // A number, true, false or null; the last one may have stopped part way.
            const size_t from = at;
            while (at < text.size() && (is_plain(text[at]) || text[at] == '-' || text[at] == '+' || text[at] == '.')) at++;
            const std::string word = text.substr(from, at - from);
            const bool last = at >= text.size();
            bool reads = !word.empty() && (json::accept(word) || (last && json::accept(word + "0")));
            for (const char* named : {"true", "false", "null"}) reads = reads || (last && !word.empty() && starts_with(named, word));
            if (!value || !reads) return false;
            next = Next::CommaOrEnd;
        }
    }
    return true;
}

/// Whether the text is JSON, with its broken characters mended when it has some.
bool reads(std::string& text) {
    if (json::accept(text)) return true;
    if (text.find("\\u") == kNowhere) return false;
    std::string better = WrittenJson::mended(text);
    if (!json::accept(better)) return false;
    text = std::move(better);
    return true;
}

}  // namespace

std::string WrittenJson::mended(const std::string& json_text) {
    // Written with the replacement character for the bytes that are no text, and read back.
    using Json = mason::json;  // here `json` is the member
    std::string text = Json::parse(Json(json_text).dump(-1, ' ', false, Json::error_handler_t::replace)).get<std::string>();
    // What a \uXXXX stands for, or 0.
    const auto unit = [&](size_t at) {
        unsigned value = 0;
        if (at + 6 > text.size() || text[at] != '\\' || text[at + 1] != 'u') return 0U;
        const char* const end = text.data() + at + 6;
        return std::from_chars(end - 4, end, value, 16).ptr == end ? value : 0U;
    };
    for (size_t at = 0; at < text.size(); at++) {
        if (text[at] != '\\') continue;
        const unsigned first = unit(at), second = unit(at + 6);
        if (first < 0xD800 || first > 0xDFFF) at++;  // what follows a backslash belongs to it
        else if (first < 0xDC00 && second >= 0xDC00 && second <= 0xDFFF) at += 11;
        else {
            text.replace(at, 6, "\\ufffd");
            at += 5;
        }
    }
    return text;
}

WrittenJson WrittenJson::read(const std::string& text, size_t start) {
    WrittenJson made;
    made.end = start;
    if (start >= text.size() || (text[start] != '{' && text[start] != '[')) return made;
    std::string written, open;  // `open` holds the bracket that closes each open one
    // Where the text between quotes began, the comma nothing has followed yet, and the end of the last complete value.
    size_t quote = kNowhere, comma = kNowhere, complete = 0, at = start;
    bool escaped = false;
    for (; at < text.size(); at++) {
        const char c = text[at];
        if (quote != kNowhere) {
            written += c;
            if (escaped) escaped = false;
            else if (c == '\\') escaped = true;
            else if (c == '"') quote = kNowhere;
            continue;
        }
        // Nothing else stands between JSON values: a closing marker or a code fence ends it, anything else is not JSON.
        if (!is_space(c) && !is_plain(c) && !is_mark(c)) break;
        if (c == '}' || c == ']') {
            if (comma != kNowhere) written.resize(comma);
            written += c;
            comma = kNowhere;
            complete = written.size();
            if (!open.empty()) open.pop_back();
            if (!open.empty()) continue;
            made.end = at + 1;
            // Read as it was written when it can be, so nothing in it is rewritten.
            std::string own = text.substr(start, made.end - start);
            if (reads(own)) {
                made.state = State::Whole;
                made.json = std::move(own);
            } else if (reads(written)) {
                made.state = State::Whole;
                made.json = std::move(written);
            }
            return made;
        }
        if (c == '{' || c == '[') {
            if (open.size() == kDeepest) break;
            open.push_back(c == '{' ? '}' : ']');
            written += c;
            comma = kNowhere;
            complete = written.size();
            continue;
        }
        if (c == ',') complete = comma = written.size();
        else if (!is_space(c)) comma = kNowhere;
        if (c == '"') quote = written.size();
        written += c;
    }
    made.end = at;
    made.open = open.size();
    const std::string closers(open.rbegin(), open.rend());
    if (quote == kNowhere && (at == text.size() || text[at] == '<' || text[at] == '`')) {
        std::string closed = written.substr(0, comma) + closers;
        if (reads(closed)) {
            made.state = State::Closed;
            made.json = std::move(closed);
            return made;
        }
    }
    // Stopped in the middle, unless it was not JSON up to there.
    if ((at < text.size() && quote == kNowhere) || !begins(written.substr(0, quote))) return made;
    std::string part = written.substr(0, complete) + closers;
    made.state = State::Cut;
    made.json = reads(part) ? std::move(part) : closers.back() == ']' ? "[]" : "{}";
    return made;
}

std::optional<WrittenJson::Arguments> WrittenJson::arguments(const std::string& written, bool length_limit) {
    if (trim(written).empty()) return Arguments{"{}", false};
    const size_t open = written.find('{');
    if (open == kNowhere) return std::nullopt;
    WrittenJson read = WrittenJson::read(written, open);
    if (read.state == State::Unreadable) return std::nullopt;
    return Arguments{std::move(read.json), !read.runs(length_limit)};
}

}  // namespace mason
