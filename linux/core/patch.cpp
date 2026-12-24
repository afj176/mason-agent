#include "patch.hpp"

#include <algorithm>
#include <optional>

namespace mason::patch {

const char* const kDescription =
    "Change files with a patch in the Codex format. input is the whole patch:\n"
    "*** Begin Patch\n"
    "*** Add File: path/new.txt\n+first line\n+second line\n"
    "*** Update File: path/old.py\n*** Move to: path/renamed.py   (optional)\n@@ def total(xs):   (optional context line to find the place)\n"
    " unchanged line\n-removed line\n+added line\n"
    "*** Delete File: path/gone.txt\n"
    "*** End Patch\n"
    "Keep about three unchanged lines around each change. Nothing is written unless every part applies. The result shows the changed lines, numbered.";

namespace {

std::string after_prefix(const std::string& line, const std::string& prefix) { return trim(line.substr(prefix.size())); }

std::vector<std::string> text_lines(const std::string& text) {
    std::vector<std::string> lines = split(text, '\n');
    if (!lines.empty() && lines.back().empty()) lines.pop_back();
    for (std::string& line : lines) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
    }
    return lines;
}

std::string squeeze(const std::string& line, int level) {
    if (level == 0) return line;
    if (level == 1) {
        std::string out = line;
        while (!out.empty() && std::isspace(static_cast<unsigned char>(out.back()))) out.pop_back();
        return out;
    }
    return trim(line);
}

/// A file's lines, and the line ending of each: "\r\n", "\n", or "" for a last line that has none.
std::pair<std::vector<std::string>, std::vector<std::string>> file_lines(const std::string& text) {
    std::vector<std::string> lines, ends;
    for (size_t start = 0; start < text.size();) {
        const size_t stop = text.find('\n', start);
        std::string line = text.substr(start, stop == std::string::npos ? stop : stop - start);
        const bool crlf = stop != std::string::npos && !line.empty() && line.back() == '\r';
        if (crlf) line.pop_back();
        lines.push_back(line);
        ends.push_back(stop == std::string::npos ? "" : crlf ? "\r\n" : "\n");
        start = stop == std::string::npos ? text.size() : stop + 1;
    }
    return {lines, ends};
}

/// Where `wanted` starts in `lines` at or after `from`, comparing at a level of leniency; npos when nowhere.
size_t find_block(const std::vector<std::string>& lines, const std::vector<std::string>& wanted, size_t from, int level, bool at_end) {
    if (wanted.size() > lines.size()) return std::string::npos;
    const size_t last = lines.size() - wanted.size();
    if (at_end) {
        if (last < from) return std::string::npos;
        bool same = true;
        for (size_t j = 0; j < wanted.size() && same; j++) same = squeeze(lines[last + j], level) == squeeze(wanted[j], level);
        if (same) return last;
    }
    for (size_t start = from; start <= last; start++) {
        bool same = true;
        for (size_t j = 0; j < wanted.size() && same; j++) same = squeeze(lines[start + j], level) == squeeze(wanted[j], level);
        if (same) return start;
    }
    return std::string::npos;
}

}  // namespace

std::vector<FileOp> parse(const std::string& text) {
    std::vector<std::string> lines = text_lines(text);
    size_t i = 0;
    while (i < lines.size() && trim(lines[i]).empty()) i++;
    if (i >= lines.size() || trim(lines[i]) != "*** Begin Patch") throw Error("The patch must start with *** Begin Patch.");
    i++;
    std::vector<FileOp> ops;
    bool ended = false;
    while (i < lines.size()) {
        const std::string line = lines[i];
        const std::string head = trim(line);
        if (head == "*** End Patch") { ended = true; break; }
        if (head.empty()) { i++; continue; }
        FileOp op;
        if (starts_with(head, "*** Add File:")) {
            op.kind = FileOp::Kind::Add;
            op.path = after_prefix(head, "*** Add File:");
            i++;
            while (i < lines.size() && !starts_with(lines[i], "***")) {
                if (lines[i].empty() || lines[i][0] != '+') throw Error("Line " + std::to_string(i + 1) + " of the patch: every line of an added file starts with +.");
                op.content += lines[i].substr(1) + "\n";
                i++;
            }
        } else if (starts_with(head, "*** Delete File:")) {
            op.kind = FileOp::Kind::Delete;
            op.path = after_prefix(head, "*** Delete File:");
            i++;
        } else if (starts_with(head, "*** Update File:")) {
            op.kind = FileOp::Kind::Update;
            op.path = after_prefix(head, "*** Update File:");
            i++;
            if (i < lines.size() && starts_with(trim(lines[i]), "*** Move to:")) {
                op.move_to = after_prefix(trim(lines[i]), "*** Move to:");
                i++;
            }
            Hunk hunk;
            auto flush = [&] {
                if (!hunk.before.empty() || !hunk.after.empty()) op.hunks.push_back(hunk);
                hunk = Hunk{};
            };
            while (i < lines.size()) {
                const std::string& body = lines[i];
                if (starts_with(body, "*** End of File")) { hunk.at_end = true; i++; continue; }
                if (starts_with(body, "***")) break;
                if (starts_with(body, "@@")) {
                    if (!hunk.before.empty() || !hunk.after.empty()) flush();
                    const std::string anchor = trim(body.substr(2));
                    if (!anchor.empty()) hunk.anchors.push_back(anchor);
                } else if (body.empty()) {
                    hunk.keep("");  // a blank line in a hunk is an unchanged blank line
                } else if (body[0] == ' ') {
                    hunk.keep(body.substr(1));
                } else if (body[0] == '-') {
                    hunk.before.push_back(body.substr(1));
                } else if (body[0] == '+') {
                    hunk.add(body.substr(1));
                } else {
                    throw Error("Line " + std::to_string(i + 1) + " of the patch: a hunk line starts with a space, - or +.");
                }
                i++;
            }
            flush();
            if (op.hunks.empty() && op.move_to.empty()) throw Error("The update of " + op.path + " has no changes.");
        } else {
            throw Error("Line " + std::to_string(i + 1) + " of the patch: expected *** Add File:, *** Update File:, *** Delete File: or *** End Patch, found \"" + utf8_prefix(head, 80) + "\".");
        }
        if (op.path.empty()) throw Error("A file in the patch has no path.");
        ops.push_back(std::move(op));
    }
    if (!ended) throw Error("The patch must end with *** End Patch.");
    if (ops.empty()) throw Error("The patch changes nothing.");
    return ops;
}

std::string apply(const std::string& original, const std::vector<Hunk>& hunks, const std::string& path) {
    const bool final_newline = original.empty() || original.back() == '\n';
    auto [lines, ends] = file_lines(original);
    const std::string usual = std::count(ends.begin(), ends.end(), "\r\n") > std::count(ends.begin(), ends.end(), "\n") ? "\r\n" : "\n";
    size_t cursor = 0;
    int number = 0;
    for (const Hunk& hunk : hunks) {
        number++;
        size_t from = cursor;
        // The @@ lines narrow where to look: each is found in turn.
        std::optional<std::string> unknown;
        for (const std::string& anchor : hunk.anchors) {
            size_t found = std::string::npos;
            for (int level = 0; level < 3 && found == std::string::npos; level++) found = find_block(lines, {anchor}, from, level, false);
            if (found != std::string::npos) from = found + 1;
            else if (!unknown) unknown = anchor;
        }
        size_t at = std::string::npos;
        int loose = 0;
        if (hunk.before.empty()) {
            if (hunk.at_end || hunk.anchors.empty()) at = lines.size();
            else if (!unknown) at = from;
        } else {
            // A hunk may come before the previous one's place.
            for (const size_t start : {from, size_t{0}}) {
                for (int level = 0; level < 3 && at == std::string::npos; level++) {
                    at = find_block(lines, hunk.before, start, level, hunk.at_end);
                    loose = level;
                }
            }
        }
        if (at == std::string::npos) {
            std::string shown;
            if (hunk.before.empty()) shown = "\n  @@ " + *unknown;
            for (size_t j = 0; j < hunk.before.size() && j < 6; j++) shown += "\n  " + hunk.before[j];
            throw Error("Hunk " + std::to_string(number) + " of " + path + " does not match the file. Its lines were:" + shown + "\nRead the file and make the patch against its current text.");
        }
        // A line the hunk keeps is the file's own; only when it was found by its text alone does it take the hunk's
        // indentation.
        std::vector<std::string> text, endings;
        for (size_t j = 0; j < hunk.after.size(); j++) {
            const bool own = hunk.kept[j] != Hunk::kAdded;
            text.push_back(own && loose < 2 ? lines[at + hunk.kept[j]] : hunk.after[j]);
            endings.push_back(own ? ends[at + hunk.kept[j]] : usual);
        }
        const auto replace = [&](std::vector<std::string>& in, const std::vector<std::string>& with) {
            const auto start = in.erase(in.begin() + static_cast<std::ptrdiff_t>(at), in.begin() + static_cast<std::ptrdiff_t>(at + hunk.before.size()));
            in.insert(start, with.begin(), with.end());
        };
        replace(lines, text);
        replace(ends, endings);
        cursor = at + text.size();
    }
    std::string out;
    for (size_t j = 0; j < lines.size(); j++) out += lines[j] + (j + 1 == lines.size() && !final_newline ? "" : ends[j].empty() ? usual : ends[j]);
    return out;
}

}  // namespace mason::patch
