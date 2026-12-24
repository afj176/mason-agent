#include "patch_places.hpp"

#include <algorithm>
#include <cstdlib>
#include <string_view>

namespace mason::patch_places {

namespace {

/// A line of a file or of a hunk: what is on it, and how it ends.
struct Line {
    std::string_view text;
    bool cr = false, ends = true;

    explicit Line(std::string_view line) : text(line), cr(!line.empty() && line.back() == '\r') { text.remove_suffix(cr); }
    /// Git may keep line endings another way than the folder does, so a CR makes no other line.
    bool same(const Line& other) const { return ends == other.ends && text == other.text; }
    void add_to(std::string& file, bool crlf) const {
        file += text;
        if (ends ? crlf : cr) file += '\r';
        if (ends) file += '\n';
    }
    void add_to(std::string& file) const { add_to(file, cr); }
};

struct Hunk {
    size_t at = 0;  ///< The first line it covers, counted from 0.
    std::vector<std::pair<char, Line>> rows;
    std::vector<Line> old;  ///< The lines it covers.
};

std::vector<std::string_view> rows_of(std::string_view text) {
    std::vector<std::string_view> rows;
    while (!text.empty()) {
        const size_t end = text.find('\n');
        rows.push_back(text.substr(0, end));
        text.remove_prefix(end == std::string_view::npos ? text.size() : end + 1);
    }
    return rows;
}

std::vector<Line> lines_of(const std::string& file) {
    std::vector<Line> lines;
    for (const std::string_view row : rows_of(file)) lines.emplace_back(row);
    if (!file.empty() && file.back() != '\n') lines.back().ends = false;
    return lines;
}

std::vector<Hunk> hunks_of(const std::string& diff) {
    const std::vector<size_t> begins = starts(diff);
    std::vector<Hunk> hunks;
    for (size_t i = 0; i < begins.size(); i++) {
        const std::string_view text = std::string_view(diff).substr(begins[i], (i + 1 < begins.size() ? begins[i + 1] : diff.size()) - begins[i]);
        const std::vector<std::string_view> rows = rows_of(text);
        // "@@ -12,7 +14,9 @@"
        const long first = std::strtol(diff.c_str() + begins[i] + 4, nullptr, 10);
        Hunk hunk{first > 0 ? static_cast<size_t>(first - 1) : 0, {}, {}};
        for (size_t row = 1; row < rows.size(); row++) {
            // Git can be set to leave out the space in front of a blank line.
            const char sign = rows[row].empty() ? ' ' : rows[row][0];
            // "\ No newline at end of file" is about the line before it.
            if (sign == '\\') {
                if (!hunk.rows.empty()) hunk.rows.back().second.ends = false;
            } else {
                hunk.rows.emplace_back(sign, Line(rows[row].substr(rows[row].empty() ? 0 : 1)));
            }
        }
        for (const auto& [sign, line] : hunk.rows) {
            if (sign != '+') hunk.old.push_back(line);
        }
        hunks.push_back(std::move(hunk));
    }
    return hunks;
}

/// The line each hunk starts at.
std::optional<std::vector<size_t>> places(const std::vector<Hunk>& hunks, const std::vector<Line>& lines, bool as_found) {
    std::vector<size_t> found;
    size_t from = 0;
    for (const Hunk& hunk : hunks) {
        const auto is_at = [&](size_t place) {
            return place + hunk.old.size() <= lines.size() &&
                   std::equal(hunk.old.begin(), hunk.old.end(), lines.begin() + static_cast<std::ptrdiff_t>(place), [](const Line& a, const Line& b) { return a.same(b); });
        };
        size_t place = hunk.at, count = 0;
        if (as_found) {
            count = is_at(place) ? 1 : 0;
        } else if (!hunk.old.empty()) {
            for (size_t at = 0; at + hunk.old.size() <= lines.size() && count < 2; at++) {
                if (is_at(at) && count++ == 0) place = at;
            }
        }
        if (count != 1 || place < from) return std::nullopt;
        found.push_back(place);
        from = place + hunk.old.size();
    }
    return found;
}

}  // namespace

std::vector<size_t> starts(const std::string& diff) {
    std::vector<size_t> found;
    for (size_t at = 0; at < diff.size();) {
        if (diff.compare(at, 3, "@@ ") == 0) found.push_back(at);
        const size_t end = diff.find('\n', at);
        at = end == std::string::npos ? diff.size() : end + 1;
    }
    return found;
}

bool one_piece(const std::string& diff) {
    const std::vector<size_t> begins = starts(diff);
    if (begins.empty()) return true;
    const std::string_view about = std::string_view(diff).substr(0, begins[0]);
    return about.find("\nnew file mode ") != about.npos || about.find("\ndeleted file mode ") != about.npos || about.find("\nold mode ") != about.npos;
}

std::string placed(const std::string& hunk, long& moved) {
    // "@@ -12,7 +14,9 @@"
    const std::vector<size_t> begins = starts(hunk);
    if (begins.empty()) return hunk;
    struct Side {
        long at = 0, lines = 1;
    };
    const char* rest = hunk.c_str() + begins[0] + 3;
    const auto side = [&] {
        Side read;
        char* end = nullptr;
        read.at = std::labs(std::strtol(rest, &end, 10));
        if (*end == ',') read.lines = std::strtol(end + 1, &end, 10);
        rest = *end == ' ' ? end + 1 : end;
        return read;
    };
    const Side before = side(), after = side();
    // A file that is empty before or after has one hunk only, and its place is said another way.
    const long at = before.lines == 0 || after.lines == 0 ? after.at : before.at + moved;
    moved += after.lines - before.lines;
    return "@@ -" + std::to_string(before.at) + "," + std::to_string(before.lines) + " +" + std::to_string(at) + "," + std::to_string(after.lines) + " " + hunk.substr(static_cast<size_t>(rest - hunk.c_str()));
}

std::optional<std::string> applied(const std::string& diff, const std::string& file, bool as_found) {
    const std::vector<Line> lines = lines_of(file);
    const std::vector<Hunk> hunks = hunks_of(diff);
    const std::optional<std::vector<size_t>> found = places(hunks, lines, as_found);
    if (hunks.empty() || !found) return std::nullopt;
    const auto ends = std::count_if(lines.begin(), lines.end(), [](const Line& line) { return line.ends; });
    const bool crlf = std::count_if(lines.begin(), lines.end(), [](const Line& line) { return line.ends && line.cr; }) * 2 > ends;
    std::string text;
    text.reserve(file.size() + diff.size());
    size_t next = 0;
    for (size_t i = 0; i < hunks.size(); i++) {
        for (; next < (*found)[i]; next++) lines[next].add_to(text);
        const bool alike = std::equal(hunks[i].old.begin(), hunks[i].old.end(), lines.begin() + static_cast<std::ptrdiff_t>(next), [](const Line& a, const Line& b) { return a.cr == b.cr; });
        for (const auto& [sign, line] : hunks[i].rows) {
            if (sign == '+') {
                line.add_to(text, alike ? line.cr : crlf);
                continue;
            }
            if (sign != '-') lines[next].add_to(text);
            next++;
        }
    }
    for (; next < lines.size(); next++) lines[next].add_to(text);
    return text;
}

}  // namespace mason::patch_places
