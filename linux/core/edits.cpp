#include "edits.hpp"
#include "workspace.hpp"

#include <algorithm>

namespace mason::edits {

namespace {

/// A file's lines: where each starts, where its text ends (before \r\n or \n), and where the next one starts.
struct Line {
    size_t start, text_end, next;
};

std::vector<Line> lines_of(const std::string& text) {
    std::vector<Line> lines;
    size_t at = 0;
    while (at <= text.size()) {
        const size_t newline = text.find('\n', at);
        const size_t end = newline == std::string::npos ? text.size() : newline;
        size_t text_end = end;
        if (text_end > at && text[text_end - 1] == '\r') text_end--;
        lines.push_back({at, text_end, newline == std::string::npos ? text.size() : newline + 1});
        if (newline == std::string::npos) break;
        at = newline + 1;
    }
    // A file that ends with a line break has no line after it.
    if (lines.size() > 1 && lines.back().start == text.size()) lines.pop_back();
    return lines;
}

std::string rstrip(const std::string& text) {
    size_t end = text.size();
    while (end > 0 && (text[end - 1] == ' ' || text[end - 1] == '\t' || text[end - 1] == '\r')) end--;
    return text.substr(0, end);
}

std::string strip(const std::string& text) {
    const std::string right = rstrip(text);
    size_t start = 0;
    while (start < right.size() && (right[start] == ' ' || right[start] == '\t')) start++;
    return right.substr(start);
}

std::vector<Match> exact(const std::string& text, const std::string& part) {
    std::vector<Match> found;
    if (part.empty()) return found;
    int line = 1;
    size_t counted = 0;
    for (size_t at = text.find(part); at != std::string::npos; at = text.find(part, at + part.size())) {
        line += static_cast<int>(std::count(text.begin() + static_cast<std::ptrdiff_t>(counted), text.begin() + static_cast<std::ptrdiff_t>(at), '\n'));
        counted = at;
        found.push_back({at, at + part.size(), line});
    }
    return found;
}

/// Line by line, each line compared after `normal`.
std::vector<Match> by_lines(const std::string& text, const std::string& old_text, std::string (*normal)(const std::string&)) {
    std::vector<std::string> wanted = split(old_text, '\n');
    const bool ends_with_break = !old_text.empty() && old_text.back() == '\n';
    if (ends_with_break && !wanted.empty() && wanted.back().empty()) wanted.pop_back();
    for (std::string& line : wanted) line = normal(line);
    if (wanted.empty() || std::all_of(wanted.begin(), wanted.end(), [](const std::string& line) { return line.empty(); })) return {};
    const std::vector<Line> lines = lines_of(text);
    std::vector<Match> found;
    if (lines.size() < wanted.size()) return found;
    for (size_t i = 0; i + wanted.size() <= lines.size();) {
        bool same = true;
        for (size_t k = 0; k < wanted.size() && same; k++) {
            const Line& line = lines[i + k];
            same = normal(text.substr(line.start, line.text_end - line.start)) == wanted[k];
        }
        if (!same) {
            i++;
            continue;
        }
        const Line& last = lines[i + wanted.size() - 1];
        found.push_back({lines[i].start, ends_with_break ? last.next : last.text_end, static_cast<int>(i + 1)});
        i += wanted.size();
    }
    return found;
}

/// How alike two trimmed lines are, 0 to 1: equal lines 1, else the shared start and end over the longer length.
double alike(const std::string& a, const std::string& b) {
    if (a == b) return a.empty() ? 0.2 : 1;
    if (a.empty() || b.empty()) return 0;
    const size_t shortest = std::min(a.size(), b.size());
    size_t prefix = 0, suffix = 0;
    while (prefix < shortest && a[prefix] == b[prefix]) prefix++;
    while (suffix < shortest - prefix && a[a.size() - 1 - suffix] == b[b.size() - 1 - suffix]) suffix++;
    return static_cast<double>(prefix + suffix) / static_cast<double>(std::max(a.size(), b.size()));
}

/// The 0-based first line of the window of the file most like old_text, and its score.
std::pair<size_t, double> best_window(const std::vector<std::string>& file, const std::string& old_text) {
    std::vector<std::string> wanted;
    for (const std::string& line : split(replace_all(old_text, "\r\n", "\n"), '\n')) wanted.push_back(strip(line));
    while (!wanted.empty() && wanted.back().empty()) wanted.pop_back();
    while (!wanted.empty() && wanted.front().empty()) wanted.erase(wanted.begin());
    if (wanted.empty() || file.empty()) return {0, 0};
    // A long passage against a long file compares by its first lines only, so this stays quick.
    if (file.size() * wanted.size() > 4'000'000) wanted.resize(std::max<size_t>(1, 4'000'000 / file.size()));
    std::vector<std::string> trimmed;
    trimmed.reserve(file.size());
    for (const std::string& line : file) trimmed.push_back(strip(line));
    size_t best = 0;
    double score = 0;
    const size_t windows = file.size() >= wanted.size() ? file.size() - wanted.size() + 1 : 1;
    for (size_t i = 0; i < windows; i++) {
        double total = 0;
        for (size_t k = 0; k < wanted.size() && i + k < trimmed.size(); k++) total += alike(trimmed[i + k], wanted[k]);
        if (total > score) {
            score = total;
            best = i;
        }
    }
    return {best, score / static_cast<double>(wanted.size())};
}

std::vector<std::string> plain_lines(const std::string& text) {
    std::vector<std::string> lines = split(replace_all(text, "\r\n", "\n"), '\n');
    if (!lines.empty() && lines.back().empty() && !text.empty()) lines.pop_back();
    return lines;
}

/// The "{a,b}" alternatives of a pattern, expanded.
std::vector<std::string> braces(const std::string& pattern) {
    const size_t open = pattern.find('{');
    const size_t close = open == std::string::npos ? std::string::npos : pattern.find('}', open);
    if (close == std::string::npos) return {pattern};
    std::vector<std::string> out;
    for (const std::string& choice : split(pattern.substr(open + 1, close - open - 1), ',')) {
        for (const std::string& rest : braces(pattern.substr(close + 1))) out.push_back(pattern.substr(0, open) + choice + rest);
    }
    return out;
}

bool wild(const char* pattern, const char* text) {
    while (*pattern) {
        if (pattern[0] == '*' && pattern[1] == '*') {
            pattern += 2;
            if (*pattern == '/') {
                // "**/" matches no folder, or any number of them.
                if (wild(pattern + 1, text)) return true;
            }
            for (const char* at = text; ; at++) {
                if (wild(pattern, at)) return true;
                if (!*at) return false;
            }
        }
        if (*pattern == '*') {
            pattern++;
            for (const char* at = text; ; at++) {
                if (wild(pattern, at)) return true;
                if (!*at || *at == '/') return false;
            }
        }
        if (!*text) return false;
        if (*pattern == '?') {
            if (*text == '/') return false;
        } else if (std::tolower(static_cast<unsigned char>(*pattern)) != std::tolower(static_cast<unsigned char>(*text))) {
            return false;
        }
        pattern++;
        text++;
    }
    return !*text;
}

}  // namespace

Found find(const std::string& text, const std::string& old_text) {
    Found found;
    if (old_text.empty()) return found;
    found.matches = exact(text, old_text);
    if (!found.matches.empty()) return found;
    found.loose = true;
    // Line ends: the model's \n against a file's \r\n, or the other way round.
    if (old_text.find('\n') != std::string::npos) {
        const std::string unix_ends = replace_all(old_text, "\r\n", "\n");
        const std::string variant = text.find("\r\n") != std::string::npos ? replace_all(unix_ends, "\n", "\r\n") : unix_ends;
        if (variant != old_text) {
            found.matches = exact(text, variant);
            if (!found.matches.empty()) return found;
        }
    }
    found.matches = by_lines(text, old_text, rstrip);
    if (!found.matches.empty()) return found;
    found.matches = by_lines(text, old_text, strip);
    if (found.matches.empty()) {
        found.loose = false;
        return found;
    }
    // The indentation of old_text's first line with text, to compare with the file's at each match.
    const std::vector<std::string> wanted = split(replace_all(old_text, "\r\n", "\n"), '\n');
    for (size_t k = 0; k < wanted.size(); k++) {
        if (strip(wanted[k]).empty()) continue;
        found.indent_loose = true;
        found.indent_line = k;
        found.old_indent = wanted[k].substr(0, wanted[k].find_first_not_of(" \t"));
        break;
    }
    return found;
}

namespace {

/// new_text with each line's indentation moved from `from` (old_text's) to `to` (the file's at the match).
std::string reindent(const std::string& new_text, const std::string& from, const std::string& to) {
    if (from == to) return new_text;
    std::vector<std::string> lines = split(new_text, '\n');
    for (std::string& line : lines) {
        if (strip(line).empty()) continue;
        if (starts_with(line, from)) {
            line = to + line.substr(from.size());
        } else if (starts_with(from, to)) {
            // Less indented than old_text's first line: as much of the difference as it has is taken off.
            const std::string extra = from.substr(to.size());
            size_t cut = 0;
            while (cut < extra.size() && cut < line.size() && line[cut] == extra[cut]) cut++;
            line = line.substr(cut);
        }
    }
    return join(lines, "\n");
}

/// The indentation of the line `offset` lines after the one starting at `start`.
std::string indent_at(const std::string& text, size_t start, size_t offset) {
    size_t at = start;
    for (size_t i = 0; i < offset; i++) {
        const size_t newline = text.find('\n', at);
        if (newline == std::string::npos) return "";
        at = newline + 1;
    }
    size_t end = at;
    while (end < text.size() && (text[end] == ' ' || text[end] == '\t')) end++;
    return text.substr(at, end - at);
}

}  // namespace

std::string apply(const std::string& text, const Found& found, const std::string& new_text, bool all) {
    const std::string usual = file_lines(text).usual();
    std::string out;
    size_t at = 0;
    for (size_t i = 0; i < found.matches.size(); i++) {
        const Match& match = found.matches[i];
        std::string replacement = new_text;
        // Matched ignoring indentation: new_text moves to this match's indentation (each match its own).
        if (found.indent_loose) replacement = reindent(replace_all(replacement, "\r\n", "\n"), found.old_indent, indent_at(text, match.start, found.indent_line));
        size_t start = match.start, end = match.end;
        // A passage that begins with a bare "\n" begins at the "\r" before it.
        if (start > at && text[start] == '\n' && text[start - 1] == '\r') start--;
        // Line endings stay as they are (docs/design/review-fixes.md §24), however the match was made.
        const FileLines replaced = file_lines(text.substr(start, end - start));
        const bool breaks = !replaced.ends.empty() && !replaced.ends.front().empty();
        replacement = replace_all(replacement, "\r\n", "\n");
        if ((breaks ? replaced.usual() : usual) == "\r\n") replacement = replace_all(replacement, "\n", "\r\n");
        // Whole lines matched loosely and deleted take their line break too, so no blank line is left.
        if (found.loose && replacement.empty() && end > match.start && text[end - 1] != '\n' && (match.start == 0 || text[match.start - 1] == '\n')) {
            if (text.compare(end, 2, "\r\n") == 0) end += 2;
            else if (end < text.size() && text[end] == '\n') end += 1;
        }
        out.append(text, at, start - at);
        out += replacement;
        at = end;
        if (!all) break;
    }
    out.append(text, at, std::string::npos);
    return out;
}

std::string numbered(const std::string& text, int from, int to) {
    const std::vector<std::string> lines = plain_lines(text);
    std::string out;
    for (int line = std::max(1, from); line <= to && line <= static_cast<int>(lines.size()); line++) out += std::to_string(line) + "\t" + lines[static_cast<size_t>(line - 1)] + "\n";
    if (!out.empty()) out.pop_back();
    return out;
}

std::string closest(const std::string& text, const std::string& old_text, size_t limit) {
    const std::vector<std::string> lines = plain_lines(text);
    const auto [best, score] = best_window(lines, old_text);
    if (score < 0.2) return "";
    const size_t wanted = std::max<size_t>(1, plain_lines(old_text).size());
    const size_t from = best >= 2 ? best - 2 : 0;
    const size_t to = std::min(lines.size(), std::min(best + wanted + 2, from + limit));
    return numbered(text, static_cast<int>(from + 1), static_cast<int>(to));
}

std::string changed_region(const std::optional<std::string>& before, const std::string& after, size_t context, size_t limit) {
    const std::vector<DiffLine> rows = diff_lines(before, after);
    std::vector<bool> keep(rows.size(), false);
    bool any = false;
    for (size_t i = 0; i < rows.size(); i++) {
        if (rows[i].kind == ' ') continue;
        any = true;
        for (size_t near = i >= context ? i - context : 0; near < rows.size() && near <= i + context; near++) keep[near] = true;
    }
    if (!any) return "";
    std::string out;
    size_t shown = 0, left = 0;
    bool gap = false;
    for (size_t i = 0; i < rows.size(); i++) {
        if (!keep[i]) {
            gap = true;
            continue;
        }
        if (rows[i].kind == '-') continue;  // the file as it is now
        if (shown >= limit) {
            left++;
            continue;
        }
        if (gap && !out.empty()) out += "…\n";
        gap = false;
        out += std::to_string(rows[i].number) + "\t" + rows[i].text + "\n";
        shown++;
    }
    if (left > 0) out += "[" + std::to_string(left) + " more changed lines not shown]\n";
    if (!out.empty()) out.pop_back();
    return out;
}

namespace {

/// How many lines a line that `cut` added stands for; 0 for any other line.
size_t missing(const std::string& row) {
    static const std::string mark = "… ", words = " more changed line";
    const size_t at = row.find(words);
    if (!starts_with(row, mark) || at == std::string::npos) return 0;
    const std::string number = row.substr(mark.size(), at - mark.size());
    return number.empty() || number.size() > 9 || number.find_first_not_of("0123456789") != std::string::npos ? 0 : std::stoul(number);
}

std::vector<std::string> changed_rows(const std::optional<std::string>& before, const std::string& after, size_t most) {
    std::vector<std::string> rows;
    for (const DiffLine& row : diff_lines(before, after)) {
        if (row.kind != ' ') rows.push_back(std::string(1, row.kind) + " " + row.text);
    }
    return cut(std::move(rows), most);
}

}  // namespace

std::vector<std::string> cut(std::vector<std::string> rows, size_t most) {
    if (rows.size() <= most) return rows;
    size_t lines = 0, files = 0;
    for (size_t i = most; i < rows.size(); i++) {
        if (starts_with(rows[i], "+ ") || starts_with(rows[i], "- ")) lines++;
        else if (const size_t more = missing(rows[i]); more > 0) lines += more;
        else files++;
    }
    const auto counted = [](size_t count, const std::string& what) { return std::to_string(count) + " more " + what + (count == 1 ? "" : "s"); };
    rows.resize(most);
    rows.push_back("… " + (lines == 0 ? "" : counted(lines, "changed line")) + (lines == 0 || files == 0 ? "" : " and ") + (files == 0 ? "" : counted(files, "file")));
    return rows;
}

std::string question(const std::optional<std::string>& before, const std::string& after) { return join(changed_rows(before, after, 60), "\n"); }

std::string question(const std::vector<Asked>& files) {
    std::vector<std::string> rows;
    size_t room = 120;
    for (const Asked& file : files) {
        rows.push_back(file.title);
        const std::vector<std::string> own = changed_rows(file.before, file.after.value_or(""), std::min<size_t>(40, room));
        rows.insert(rows.end(), own.begin(), own.end());
        room -= std::min(room, own.size());
    }
    return join(rows, "\n");
}

std::string current_region(const std::string& text, const std::string& old_text) {
    const std::vector<std::string> lines = plain_lines(text);
    if (lines.size() <= 80) return numbered(text, 1, static_cast<int>(lines.size()));
    const std::string near = old_text.empty() ? "" : closest(text, old_text, 40);
    return near.empty() ? numbered(text, 1, 40) : near;
}

std::string changed_while_waiting(const std::string& path, const std::optional<std::string>& shown, const std::optional<std::string>& current) {
    const std::string said = path + " changed while the edit was waiting for approval, so nothing was written.";
    if (!current) return said;
    const size_t lines = plain_lines(*current).size();
    return said + (lines <= 200 ? " Its current text:\n" + numbered(*current, 1, static_cast<int>(lines)) : " The current text where it changed:\n" + changed_region(shown, *current)) +
           "\nMake your change against this text.";
}

std::string result(const std::string& verb, const std::string& path, const std::optional<std::string>& before, const std::string& after, bool loose, const std::string& extra) {
    const DiffCounts counts = diff_counts(before, after);
    std::string head = verb + " " + path + extra + " (+" + std::to_string(counts.added) + " −" + std::to_string(counts.removed) + ")" + (loose ? std::string(", ") + kLoose : "") + ".";
    const std::string region = changed_region(before, after);
    return region.empty() ? head : head + "\n" + region;
}

std::string several(const std::string& path, const Found& found) {
    std::vector<std::string> where;
    for (size_t i = 0; i < found.matches.size() && i < 12; i++) where.push_back(std::to_string(found.matches[i].line));
    if (found.matches.size() > 12) where.push_back("…");
    return "old_text matches " + std::to_string(found.matches.size()) + " places in " + path + " (lines " + join(where, ", ") + "). Nothing was changed. "
           "Include more surrounding lines so it matches once, or set replace_all to true to replace every one.";
}

bool glob_match(const std::string& pattern, const std::string& path) {
    const std::string trimmed = trim(pattern);
    if (trimmed.empty()) return true;
    const bool whole_path = trimmed.find('/') != std::string::npos;
    std::string subject = path;
    if (!whole_path) {
        const size_t slash = path.rfind('/');
        if (slash != std::string::npos) subject = path.substr(slash + 1);
    }
    std::string wanted = trimmed;
    while (starts_with(wanted, "./")) wanted = wanted.substr(2);
    for (const std::string& choice : braces(wanted)) {
        if (wild(choice.c_str(), subject.c_str())) return true;
    }
    return false;
}

}  // namespace mason::edits
