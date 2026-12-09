#include "patch.hpp"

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

/// Where `wanted` starts in `lines` at or after `from`, comparing at a level of leniency; npos when nowhere.
size_t find_block(const std::vector<std::string>& lines, const std::vector<std::string>& wanted, size_t from, int level, bool at_end) {
    if (wanted.empty()) return at_end ? lines.size() : from;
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
                    // A blank line in a hunk is an unchanged blank line.
                    hunk.before.push_back("");
                    hunk.after.push_back("");
                } else if (body[0] == ' ') {
                    hunk.before.push_back(body.substr(1));
                    hunk.after.push_back(body.substr(1));
                } else if (body[0] == '-') {
                    hunk.before.push_back(body.substr(1));
                } else if (body[0] == '+') {
                    hunk.after.push_back(body.substr(1));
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
    const bool crlf = original.find("\r\n") != std::string::npos;
    const bool final_newline = original.empty() || original.back() == '\n';
    std::vector<std::string> lines = text_lines(original);
    size_t cursor = 0;
    int number = 0;
    for (const Hunk& hunk : hunks) {
        number++;
        size_t from = cursor;
        // The @@ lines narrow where to look: each is found in turn.
        for (const std::string& anchor : hunk.anchors) {
            size_t found = std::string::npos;
            for (int level = 0; level < 3 && found == std::string::npos; level++) found = find_block(lines, {anchor}, from, level, false);
            if (found != std::string::npos) from = found + 1;
        }
        size_t at = std::string::npos;
        for (int level = 0; level < 3 && at == std::string::npos; level++) at = find_block(lines, hunk.before, from, level, hunk.at_end);
        // A hunk may come before the previous one's place.
        for (int level = 0; level < 3 && at == std::string::npos; level++) at = find_block(lines, hunk.before, 0, level, hunk.at_end);
        if (at == std::string::npos) {
            std::string shown;
            for (size_t j = 0; j < hunk.before.size() && j < 6; j++) shown += "\n  " + hunk.before[j];
            throw Error("Hunk " + std::to_string(number) + " of " + path + " does not match the file. Its lines were:" + shown + "\nRead the file and make the patch against its current text.");
        }
        lines.erase(lines.begin() + static_cast<std::ptrdiff_t>(at), lines.begin() + static_cast<std::ptrdiff_t>(at + hunk.before.size()));
        lines.insert(lines.begin() + static_cast<std::ptrdiff_t>(at), hunk.after.begin(), hunk.after.end());
        cursor = at + hunk.after.size();
    }
    const std::string end = crlf ? "\r\n" : "\n";
    std::string out;
    for (size_t j = 0; j < lines.size(); j++) out += lines[j] + (j + 1 < lines.size() || final_newline ? end : "");
    return out;
}

}  // namespace mason::patch
