#include "file_mentions.hpp"

#include <algorithm>
#include <cctype>
#include <set>

namespace mason::file_mentions {

namespace {

bool space(char c) { return std::isspace(static_cast<unsigned char>(c)) != 0; }

/// Ordinal comparison ignoring case, as .NET's OrdinalIgnoreCase does it (both sides in capitals).
int ci_compare(const std::string& a, const std::string& b) {
    const size_t n = std::min(a.size(), b.size());
    for (size_t i = 0; i < n; i++) {
        const int x = std::toupper(static_cast<unsigned char>(a[i])), y = std::toupper(static_cast<unsigned char>(b[i]));
        if (x != y) return x < y ? -1 : 1;
    }
    return a.size() == b.size() ? 0 : a.size() < b.size() ? -1 : 1;
}

bool ci_equal(const std::string& a, const std::string& b) { return a.size() == b.size() && ci_compare(a, b) == 0; }

bool ci_starts(const std::string& text, const std::string& prefix) { return text.size() >= prefix.size() && ci_equal(text.substr(0, prefix.size()), prefix); }

std::string quote(const std::string& path) { return path.find(' ') != std::string::npos ? "\"" + path + "\"" : path; }

std::string name_of(const std::string& file) {
    const size_t slash = file.rfind('/');
    return slash == std::string::npos ? file : file.substr(slash + 1);
}

bool in_order(const std::string& file, const std::string& query) {
    size_t at = 0;
    for (char c : file) {
        if (at < query.size() && std::tolower(static_cast<unsigned char>(c)) == std::tolower(static_cast<unsigned char>(query[at]))) at++;
    }
    return at == query.size();
}

// Folders before files at each level, then by name, the way the Files panel shows them.
int compare_tree_order(const std::string& a, const std::string& b) {
    const std::vector<std::string> x = split(a, '/'), y = split(b, '/');
    for (size_t i = 0; i < std::min(x.size(), y.size()); i++) {
        const bool fx = i + 1 < x.size(), fy = i + 1 < y.size();
        if (fx != fy) return fx ? -1 : 1;
        const int c = ci_compare(x[i], y[i]);
        if (c != 0) return c;
    }
    return x.size() == y.size() ? 0 : x.size() < y.size() ? -1 : 1;
}

}  // namespace

bool Caseless::operator()(const std::string& a, const std::string& b) const { return ci_compare(a, b) < 0; }

std::optional<std::string> typing(const std::string& text, size_t caret) {
    caret = std::min(caret, text.size());
    size_t start = caret;
    while (start > 0 && !space(text[start - 1]) && text[start - 1] != '@') start--;
    if (start == 0 || text[start - 1] != '@') return std::nullopt;
    // An @ inside a word (an email address) is not a mention.
    if (start >= 2 && !space(text[start - 2])) return std::nullopt;
    return text.substr(start, caret - start);
}

std::pair<std::string, size_t> insert(const std::string& given, size_t caret, const std::string& path) {
    std::string text = given;
    caret = std::min(caret, text.size());
    const std::string typed = typing(text, caret).value_or("");
    long start = static_cast<long>(caret) - static_cast<long>(typed.size()) - 1;
    if (start < 0 || text[static_cast<size_t>(start)] != '@') {
        start = static_cast<long>(caret);
        text.insert(caret, "@");
        caret++;
    }
    size_t end = caret;
    while (end < text.size() && !space(text[end])) end++;
    const std::string inserted = "@" + quote(path) + " ";
    std::string rest = text.substr(end);
    rest.erase(0, rest.find_first_not_of(' ') == std::string::npos ? rest.size() : rest.find_first_not_of(' '));
    const std::string result = text.substr(0, static_cast<size_t>(start)) + inserted + rest;
    return {result, static_cast<size_t>(start) + inserted.size()};
}

std::vector<std::string> find(const std::string& text, const std::vector<std::string>& files) {
    std::vector<std::string> found;
    const std::set<std::string> exact(files.begin(), files.end());
    for (size_t i = 0; i < text.size(); i++) {
        if (text[i] != '@' || (i > 0 && !space(text[i - 1]))) continue;
        std::string token;
        if (i + 1 < text.size() && text[i + 1] == '"') {
            const size_t close = text.find('"', i + 2);
            if (close == std::string::npos) continue;
            token = text.substr(i + 2, close - i - 2);
            i = close;
        } else {
            size_t end = i + 1;
            while (end < text.size() && !space(text[end])) end++;
            token = text.substr(i + 1, end - i - 1);
            while (!token.empty() && std::string(".,;:!?)'\"").find(token.back()) != std::string::npos) token.pop_back();
            i = end - 1;
        }
        std::replace(token.begin(), token.end(), '\\', '/');
        if (starts_with(token, "./")) token = token.substr(2);
        if (token.empty()) continue;
        std::optional<std::string> match;
        if (exact.count(token)) match = token;
        else {
            for (const std::string& file : files) {
                if (ci_equal(file, token)) { match = file; break; }
            }
        }
        if (match && std::find(found.begin(), found.end(), *match) == found.end()) found.push_back(*match);
    }
    return found;
}

std::vector<std::string> suggest(const std::string& given, const std::vector<std::string>& files, size_t limit) {
    std::string query = trim(given);
    std::replace(query.begin(), query.end(), '\\', '/');
    std::vector<std::string> result;
    if (query.empty()) {
        result = files;
        std::stable_sort(result.begin(), result.end(), [](const std::string& a, const std::string& b) {
            const auto da = std::count(a.begin(), a.end(), '/'), db = std::count(b.begin(), b.end(), '/');
            if (da != db) return da < db;
            if (a.size() != b.size()) return a.size() < b.size();
            return ci_compare(a, b) < 0;
        });
        if (result.size() > limit) result.resize(limit);
        return result;
    }
    const std::string lowered = to_lower(query);
    std::vector<std::pair<int, std::string>> ranked;
    for (const std::string& file : files) {
        const std::string name = to_lower(name_of(file));
        const int rank = starts_with(name, lowered) ? 0 : name.find(lowered) != std::string::npos ? 1 : to_lower(file).find(lowered) != std::string::npos ? 2 : in_order(file, query) ? 3 : -1;
        if (rank >= 0) ranked.push_back({rank, file});
    }
    std::stable_sort(ranked.begin(), ranked.end(), [](const auto& a, const auto& b) {
        if (a.first != b.first) return a.first < b.first;
        if (a.second.size() != b.second.size()) return a.second.size() < b.second.size();
        return ci_compare(a.second, b.second) < 0;
    });
    for (size_t i = 0; i < ranked.size() && result.size() < limit; i++) result.push_back(ranked[i].second);
    return result;
}

std::vector<std::string> attach(Session& session, const std::string& request, const std::vector<std::string>& files) {
    std::vector<std::string> added;
    for (const std::string& path : find(request, files)) {
        if (std::any_of(session.references.begin(), session.references.end(), [&](const std::string& item) { return ci_equal(item, path); })) continue;
        if (session.references.size() >= kReferenceLimit) break;
        session.references.push_back(path);
        added.push_back(path);
    }
    return added;
}

std::vector<TreeRow> tree(const std::vector<std::string>& given, const Marks& marks) {
    std::vector<std::string> files = given;
    std::stable_sort(files.begin(), files.end(), [](const std::string& a, const std::string& b) { return compare_tree_order(a, b) < 0; });
    std::vector<TreeRow> rows;
    std::set<std::string, Caseless> seen;
    for (const std::string& file : files) {
        const std::vector<std::string> parts = split(file, '/');
        std::string key;
        for (size_t i = 0; i < parts.size(); i++) {
            key = i == 0 ? parts[0] : key + "/" + parts[i];
            const bool folder = i + 1 < parts.size();
            if (!seen.insert(key + (folder ? "/" : "")).second) continue;
            std::string mark;
            if (!folder) {
                const auto found = marks.find(file);
                if (found != marks.end()) mark = found->second;
            }
            rows.push_back({static_cast<int>(i), parts[i] + (folder ? "/" : ""), folder, mark});
        }
    }
    return rows;
}

Marks marks(const Session& session, const std::vector<std::string>& undone) {
    Marks result;
    for (const Turn& turn : session.turns) {
        // A page the request made is still new after the user changed it in the Design tab.
        std::set<std::string> made;
        for (const FileChange* change : turn.listed()) {
            if (change->created()) made.insert(change->path);
            result[change->path] = made.count(change->path) ? "A" : "M";
        }
    }
    for (const std::string& path : undone) result.erase(path);
    return result;
}

}  // namespace mason::file_mentions
