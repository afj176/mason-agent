#include "workspace.hpp"
#include "edits.hpp"
#include "ignore.hpp"
#include "rx.hpp"

#include <fcntl.h>
#include <sys/wait.h>
#include <unistd.h>


#include <algorithm>
#include <cerrno>
#include <cstring>
#include <functional>
#include <set>

namespace mason {

namespace {
// docs/design/harness-parity.md §1: the only names refused are secrets (Git's internals, private keys, .env files).
// What listing and search skip comes from the project's ignore files, not from a list here.
const char* const kSecretSuffixes[] = {".pem", ".key", ".pfx", ".p12", ".kdbx", ".keyring"};

std::string shown(const std::string& relative) { return relative.size() > 160 ? relative.substr(0, 160) + "…" : relative; }

/// Runs a step that writes or deletes a file. When it fails, the words name the file as the project knows it, and why.
void put(const std::string& relative, const char* what, const std::function<void()>& step) {
    std::string why;
    errno = 0;
    try {
        return step();
    } catch (const fs::filesystem_error& error) {
        why = error.code().message();
    } catch (const Error&) {
        if (errno != 0) why = std::strerror(errno);
    }
    throw Error(relative + " could not be " + what + (why.empty() ? "." : ": " + why + "."));
}
}  // namespace

Workspace::Workspace(const std::string& path, const std::string& project) : project_(project) {
    std::error_code failure;
    fs::path real = fs::canonical(path, failure);
    if (failure || !fs::is_directory(real)) throw Error("Open an existing project folder.");
    root_ = real.string();
    while (root_.size() > 1 && root_.back() == '/') root_.pop_back();
    given_ = path;
    while (given_.size() > 1 && given_.back() == '/') given_.pop_back();
}

std::string Workspace::relative_form(const std::string& path, bool* corrected) const {
    if (corrected) *corrected = false;
    std::string text = path;
    while (text.size() > 1 && text.back() == '/') text.pop_back();
    const auto under = [&](const std::string& prefix) -> std::optional<std::string> {
        if (prefix.empty()) return std::nullopt;
        if (text == prefix) return std::string(".");
        if (text.size() > prefix.size() + 1 && text.compare(0, prefix.size(), prefix) == 0 && text[prefix.size()] == '/') return text.substr(prefix.size() + 1);
        return std::nullopt;
    };
    std::optional<std::string> found;
    if (text == "/" || (text == "." && path != ".")) found = ".";
    else if (auto rest = under(root_)) found = rest;
    else if (auto given = given_ != root_ && starts_with(given_, "/") ? under(given_) : std::nullopt) found = given;
    else if (auto inside = under("/workspace")) found = inside;
    if (!found) return path;
    if (corrected) *corrected = *found != path;
    return *found;
}

bool Workspace::forbidden(const std::string& name) {
    const std::string lower = to_lower(name);
    if (name == ".git" || lower == ".env" || starts_with(lower, ".env.") || starts_with(lower, "id_rsa") || starts_with(lower, "id_ed25519")) return true;
    for (const char* suffix : kSecretSuffixes) {
        if (ends_with(lower, suffix)) return true;
    }
    return false;
}

bool Workspace::forbidden_path(const std::string& path) {
    const std::vector<std::string> parts = split(path, '/', false);
    return std::any_of(parts.begin(), parts.end(), forbidden);
}

fs::path Workspace::resolve(const std::string& given) const {
    const std::string relative = relative_form(given);
    if (relative.empty() || relative.size() > 1000 || relative[0] == '/' || relative[0] == '~' ||
        std::any_of(relative.begin(), relative.end(), [](unsigned char c) { return c < 0x20 || c == 0x7f; })) {
        throw InvalidPath("Rejected path \"" + shown(relative) + "\". Use a path relative to the project folder.");
    }
    const auto excluded = [&] { return InvalidPath("Rejected path \"" + shown(relative) + "\". It is outside the project or addresses excluded content."); };
    fs::path full = root_;
    for (const std::string& part : split(relative, '/', false)) {
        if (part == ".") continue;
        if (part == ".." || forbidden(part)) throw excluded();
        full /= part;
    }
    // A link inside the project must not lead out of it. For a file that does not exist yet, check its nearest existing parent.
    fs::path existing = full;
    std::error_code failure;
    while (!fs::exists(fs::symlink_status(existing, failure)) && existing.string().size() > root_.size()) existing = existing.parent_path();
    const std::string real = fs::weakly_canonical(existing, failure).string();
    if (failure || !(real == root_ || starts_with(real, root_ + "/"))) {
        throw InvalidPath("Rejected path \"" + shown(relative) + "\". It follows a link out of the project.");
    }
    // Nor to excluded content under another name: a repository can bring settings -> .git and example.txt -> .env.
    if (forbidden_path(real.substr(root_.size()))) throw excluded();
    return full;
}

std::string Workspace::name_of(const std::string& path) const {
    const fs::path file = resolve(path);
    std::error_code failure;
    const fs::path folder = fs::weakly_canonical(file.parent_path(), failure);
    const std::string whole = (failure ? file : folder / file.filename()).string();
    return whole.size() > root_.size() + 1 ? whole.substr(root_.size() + 1) : path;
}

std::string Workspace::read(const std::string& relative) const {
    const fs::path path = resolve(relative);
    std::error_code failure;
    if (!fs::exists(path, failure)) throw Error(relative + " does not exist.");
    if (fs::is_directory(path, failure)) throw Error(relative + " is a folder. Use list_files.");
    if (fs::file_size(path, failure) > kMaxFileBytes) throw Error(relative + " is larger than 2 MiB.");
    std::string content = read_file(path);
    if (!is_valid_utf8(content) || content.find('\0') != std::string::npos) throw Error(relative + " is not UTF-8 text.");
    return content;
}

bool Workspace::exists(const std::string& relative) const {
    try {
        std::error_code failure;
        return fs::exists(resolve(relative), failure);
    } catch (const Error&) {
        return false;
    }
}

void Workspace::write(const std::string& relative, const std::string& content) const {
    const fs::path path = resolve(relative);
    if (content.size() > kMaxFileBytes) throw Error("Refusing to write more than 2 MiB to " + relative + ".");
    // Keep the file's permissions (an executable script stays executable) across the atomic replace.
    std::error_code failure;
    const bool existed = fs::exists(path, failure);
    const fs::perms previous = existed ? fs::status(path, failure).permissions() : fs::perms::none;
    put(relative, "written", [&] { write_file_atomic(path, content); });
    if (existed) fs::permissions(path, previous, failure);
}

std::optional<std::string> Workspace::data(const std::string& relative) const {
    const fs::path path = resolve(relative);
    std::error_code failure;
    if (!fs::exists(path, failure)) return std::nullopt;
    return read_file(path);
}

void Workspace::write_data(const std::string& relative, const std::string& bytes) const {
    const fs::path path = resolve(relative);
    std::error_code failure;
    const bool existed = fs::exists(path, failure);
    const fs::perms previous = existed ? fs::status(path, failure).permissions() : fs::perms::none;
    fs::create_directories(path.parent_path(), failure);
    write_file_atomic(path, bytes);
    if (existed) fs::permissions(path, previous, failure);
}

bool Workspace::can_run(const fs::path& file) {
    std::error_code failure;
    const fs::file_status there = fs::status(file, failure);
    return fs::is_regular_file(there) && (there.permissions() & fs::perms::owner_exec) != fs::perms::none;
}

void Workspace::let_run(const fs::path& file) {
    std::error_code failure;
    const fs::perms readers = fs::status(file, failure).permissions() & (fs::perms::owner_read | fs::perms::group_read | fs::perms::others_read);
    // The right to run is two bits below the right to read.
    if (!failure) fs::permissions(file, static_cast<fs::perms>(static_cast<unsigned>(readers) >> 2), fs::perm_options::add, failure);
}

void Workspace::remove(const std::string& relative) const {
    const fs::path path = resolve(relative);
    put(relative, "deleted", [&] { fs::remove(path); });
}

FileListing Workspace::files(const std::string& under, size_t limit, const std::function<void(const std::string&)>& left_out) const {
    FileListing listing;
    const auto leave = [&](const std::string& name) {
        if (left_out) left_out(name);
    };
    const IgnoreRules rules(root_);
    std::vector<fs::path> pending = {under.empty() || relative_form(under) == "." ? fs::path(root_) : resolve(under)};
    while (!pending.empty() && !listing.truncated) {
        const fs::path folder = pending.back();
        pending.pop_back();
        std::vector<fs::directory_entry> entries;
        std::error_code failure;
        for (fs::directory_iterator it(folder, failure), end; !failure && it != end; it.increment(failure)) entries.push_back(*it);
        if (failure && folder != root_) leave(folder.native().substr(root_.size() + 1) + "/");
        std::sort(entries.begin(), entries.end(), [](const auto& a, const auto& b) { return a.path().native() < b.path().native(); });
        for (const auto& entry : entries) {
            const std::string name = entry.path().filename().string();
            if (forbidden(name)) continue;
            auto relative = entry.path().native().substr(root_.size() + 1);
            if (entry.is_symlink(failure)) {
                leave(relative);
                leave(relative + "/");
                continue;
            }
            const bool folder = entry.is_directory(failure);
            if (rules.ignored_here(relative, folder)) {
                leave(folder ? relative + "/" : relative);
                continue;
            }
            if (folder) {
                pending.push_back(entry.path());
                continue;
            }
            if (!entry.is_regular_file(failure)) {
                leave(relative);
                continue;
            }
            if (listing.paths.size() >= limit) {
                listing.truncated = true;
                break;
            }
            listing.paths.push_back(std::move(relative));
        }
    }
    std::sort(listing.paths.begin(), listing.paths.end());
    return listing;
}

bool Workspace::ripgrep_available() {
    static const bool found = [] {
        const char* path = std::getenv("PATH");
        for (const std::string& folder : split(path ? path : "", ':', false)) {
            if (::access((fs::path(folder) / "rg").c_str(), X_OK) == 0) return true;
        }
        return false;
    }();
    return found;
}

std::map<std::string, std::set<int>> Workspace::ripgrep_matches(const Grep& query, const std::vector<std::string>& paths) const {
    std::map<std::string, std::set<int>> found;
    // In batches of files, so a large project stays within the argument limit. Run directly, without a shell.
    for (size_t from = 0; from < paths.size(); from += 400) {
        std::vector<std::string> arguments = {"rg", "--json", "--no-config", "--no-ignore", "--hidden", "--no-messages", "--line-number", query.case_sensitive ? "--case-sensitive" : "--ignore-case"};
        if (!query.regex) arguments.push_back("--fixed-strings");
        arguments.push_back("--regexp");
        arguments.push_back(query.pattern);
        arguments.push_back("--");
        for (size_t i = from; i < paths.size() && i < from + 400; i++) arguments.push_back(paths[i]);
        std::vector<char*> argv;
        for (std::string& argument : arguments) argv.push_back(argument.data());
        argv.push_back(nullptr);
        int out[2];
        if (::pipe2(out, O_CLOEXEC) != 0) throw Error("ripgrep could not be started.");
        const pid_t child = ::fork();
        if (child == 0) {
            ::dup2(out[1], 1);
            const int null = ::open("/dev/null", O_WRONLY);
            if (null >= 0) ::dup2(null, 2);
            if (::chdir(root_.c_str()) != 0) ::_exit(126);
            ::execvp("rg", argv.data());
            ::_exit(127);
        }
        ::close(out[1]);
        std::string text;
        char buffer[65536];
        ssize_t count;
        while ((count = ::read(out[0], buffer, sizeof buffer)) > 0) text.append(buffer, static_cast<size_t>(count));
        ::close(out[0]);
        int status = 0;
        if (child > 0) ::waitpid(child, &status, 0);
        // 0: matches, 1: none, anything else: ripgrep failed (a pattern it reads differently, say).
        if (child < 0 || !WIFEXITED(status) || WEXITSTATUS(status) > 1) throw Error("ripgrep could not run this search: check the pattern.");
        for (const std::string& line : split(text, '\n', false)) {
            const json event = json::parse(line, nullptr, false);
            if (!event.is_object() || event.value("type", "") != "match" || !event.contains("data")) continue;
            const json& data = event["data"];
            if (!data.contains("path") || !data["path"].contains("text") || !data.contains("line_number") || !data["line_number"].is_number()) continue;
            std::string path = data["path"]["text"].get<std::string>();
            if (starts_with(path, "./")) path = path.substr(2);
            found[path].insert(data["line_number"].get<int>());
        }
    }
    return found;
}

std::vector<Workspace::GrepLine> Workspace::grep(const Grep& query, size_t* matched_lines) const {
    if (query.pattern.empty() || query.pattern.size() > 400) throw Error("Search for a pattern of 1–400 characters.");
    std::optional<rx::regex> pattern;
    if (query.regex) {
        try {
            pattern.emplace(query.pattern, query.case_sensitive ? rx::regex::ECMAScript : rx::regex::ECMAScript | rx::regex::icase);
        } catch (const rx::regex_error& error) {
            throw Error("The pattern is not a valid regular expression (" + std::string(error.what()) + "). Leave regex out to search for the text as written.");
        }
    }
    const std::string needle = query.case_sensitive ? query.pattern : to_lower(query.pattern);
    const int context = std::clamp(query.context, 0, 20);
    std::vector<std::string> paths;
    const std::string start = query.under.empty() ? "." : relative_form(query.under);
    std::string prefix;
    std::error_code failure;
    if (start != "." && fs::is_regular_file(resolve(start), failure)) {
        paths.push_back(start);
    } else {
        if (start != "." && !fs::is_directory(resolve(start), failure)) throw Error(start + " does not exist.");
        paths = files(start, 20000).paths;
        if (start != ".") prefix = start + "/";
    }
    if (!query.glob.empty()) {
        paths.erase(std::remove_if(paths.begin(), paths.end(), [&](const std::string& path) { return !edits::glob_match(query.glob, starts_with(path, prefix) ? path.substr(prefix.size()) : path); }), paths.end());
    }
    // docs/design/harness-parity.md §7: ripgrep finds the matching lines when it is installed. It is handed exactly the
    // files the ignore rules leave, so both ways search the same files and give the same result.
    std::optional<std::map<std::string, std::set<int>>> found_by_rg;
    if (use_ripgrep && ripgrep_available()) found_by_rg = ripgrep_matches(query, paths);
    std::vector<GrepLine> out;
    size_t seen = 0;
    for (const std::string& path : paths) {
        const std::set<int>* rg_lines = nullptr;
        if (found_by_rg) {
            const auto hits = found_by_rg->find(path);
            if (hits == found_by_rg->end()) continue;
            rg_lines = &hits->second;
        }
        std::string content;
        try {
            content = read(path);
        } catch (const Error&) {
            continue;
        }
        std::vector<std::string> lines = split(content, '\n');
        if (!lines.empty() && lines.back().empty()) lines.pop_back();
        for (std::string& line : lines) {
            if (!line.empty() && line.back() == '\r') line.pop_back();
        }
        auto matches = [&](size_t index) {
            if (rg_lines) return rg_lines->count(static_cast<int>(index) + 1) > 0;
            const std::string& text = lines[index];
            return pattern ? rx::regex_search(text, *pattern) : (query.case_sensitive ? text : to_lower(text)).find(needle) != std::string::npos;
        };
        int shown_to = -1;  // the last line index already in `out` for this file
        for (size_t i = 0; i < lines.size(); i++) {
            const std::string& line = lines[i];
            if (!matches(i)) continue;
            if (++seen <= query.skip) continue;
            const int from = std::max(static_cast<int>(i) - context, shown_to + 1);
            for (int j = from; j < static_cast<int>(i); j++) out.push_back({path, j + 1, utf8_prefix(lines[static_cast<size_t>(j)], 300), false});
            out.push_back({path, static_cast<int>(i) + 1, utf8_prefix(line, 300), true});
            shown_to = static_cast<int>(i);
            // Context after: lines that are not matches themselves (a match there is reported as one).
            for (size_t j = i + 1; j < lines.size() && j <= i + static_cast<size_t>(context); j++) {
                if (matches(j)) break;
                out.push_back({path, static_cast<int>(j) + 1, utf8_prefix(lines[j], 300), false});
                shown_to = static_cast<int>(j);
            }
            if (seen - query.skip >= query.limit) {
                if (matched_lines) *matched_lines = seen - query.skip;
                return out;
            }
        }
    }
    if (matched_lines) *matched_lines = seen > query.skip ? seen - query.skip : 0;
    return out;
}

std::vector<SearchMatch> Workspace::search(const std::string& query, size_t limit, size_t skip, const std::string& under, const std::string& glob) const {
    if (query.empty() || query.size() > 400) throw Error("Search for 1–400 characters.");
    const std::string needle = to_lower(query);
    std::vector<SearchMatch> matches;
    size_t seen = 0;
    // A file path searches just that file; a folder, everything under it.
    std::vector<std::string> paths;
    const std::string start = under.empty() ? "." : relative_form(under);
    std::string prefix;
    std::error_code failure;
    if (start != "." && fs::is_regular_file(resolve(start), failure)) {
        paths.push_back(start);
    } else {
        if (start != "." && !fs::is_directory(resolve(start), failure)) throw Error(start + " does not exist.");
        paths = files(start, 5000).paths;
        if (start != ".") prefix = start + "/";
    }
    for (const std::string& path : paths) {
        if (!glob.empty() && !edits::glob_match(glob, starts_with(path, prefix) ? path.substr(prefix.size()) : path)) continue;
        std::string content;
        try {
            content = read(path);
        } catch (const Error&) {
            continue;
        }
        // The file is lowercased once and searched as a whole; each matching line is reported once.
        const std::string lower = to_lower(content);
        int number = 1;
        size_t counted = 0;
        for (size_t at = lower.find(needle); at != std::string::npos;) {
            number += static_cast<int>(std::count(lower.begin() + static_cast<std::ptrdiff_t>(counted), lower.begin() + static_cast<std::ptrdiff_t>(at), '\n'));
            const size_t line_start = content.rfind('\n', at) == std::string::npos ? 0 : content.rfind('\n', at) + 1;
            const size_t line_end = std::min(content.find('\n', at), content.size());
            counted = line_start;
            if (++seen > skip) {
                std::string line = content.substr(line_start, line_end - line_start);
                if (!line.empty() && line.back() == '\r') line.pop_back();
                matches.push_back({path, number, utf8_prefix(line, 300)});
                if (matches.size() >= limit) return matches;
            }
            if (line_end >= content.size()) break;
            counted = line_end;
            number++;
            counted++;
            at = lower.find(needle, line_end + 1);
        }
    }
    return matches;
}

// ---- diff ------------------------------------------------------------------------------------------------------

namespace {
std::vector<std::string> lines_of(const std::optional<std::string>& text) {
    if (!text || text->empty()) return {};
    std::string normalized = replace_all(*text, "\r\n", "\n");
    if (!normalized.empty() && normalized.back() == '\n') normalized.pop_back();
    return split(normalized, '\n');
}
}  // namespace

FileLines file_lines(const std::string& text) {
    FileLines file;
    for (size_t start = 0; start < text.size();) {
        const size_t stop = text.find('\n', start);
        std::string line = text.substr(start, stop == std::string::npos ? stop : stop - start);
        const bool crlf = stop != std::string::npos && !line.empty() && line.back() == '\r';
        if (crlf) line.pop_back();
        file.lines.push_back(std::move(line));
        file.ends.push_back(stop == std::string::npos ? "" : crlf ? "\r\n" : "\n");
        start = stop == std::string::npos ? text.size() : stop + 1;
    }
    return file;
}

std::string FileLines::usual() const { return std::count(ends.begin(), ends.end(), "\r\n") > std::count(ends.begin(), ends.end(), "\n") ? "\r\n" : "\n"; }

std::vector<DiffLine> diff_lines(const std::optional<std::string>& before, const std::string& after) {
    const std::vector<std::string> old_lines = lines_of(before), new_lines = lines_of(after);
    const size_t shortest = std::min(old_lines.size(), new_lines.size());
    size_t prefix = 0, suffix = 0;
    while (prefix < shortest && old_lines[prefix] == new_lines[prefix]) prefix++;
    while (suffix < shortest - prefix && old_lines[old_lines.size() - 1 - suffix] == new_lines[new_lines.size() - 1 - suffix]) suffix++;

    std::vector<DiffLine> rows;
    for (size_t i = 0; i < prefix; i++) rows.push_back({' ', new_lines[i], static_cast<int>(i + 1)});
    const size_t n = old_lines.size() - prefix - suffix, m = new_lines.size() - prefix - suffix;
    if (n > 0 && m > 0 && (n + 1) * (m + 1) <= 4'000'000) {
        // table[x][y] = length of the longest common subsequence of old[x...] and new[y...] within the middle region.
        const size_t width = m + 1;
        std::vector<int> table((n + 1) * width, 0);
        for (size_t x = n; x-- > 0;) {
            for (size_t y = m; y-- > 0;) {
                table[x * width + y] = old_lines[prefix + x] == new_lines[prefix + y] ? table[(x + 1) * width + y + 1] + 1
                                                                                      : std::max(table[(x + 1) * width + y], table[x * width + y + 1]);
            }
        }
        size_t x = 0, y = 0;
        while (x < n || y < m) {
            if (x < n && y < m && old_lines[prefix + x] == new_lines[prefix + y]) {
                rows.push_back({' ', new_lines[prefix + y], static_cast<int>(prefix + y + 1)});
                x++;
                y++;
            } else if (x < n && (y == m || table[(x + 1) * width + y] >= table[x * width + y + 1])) {
                rows.push_back({'-', old_lines[prefix + x], static_cast<int>(prefix + x + 1)});
                x++;
            } else {
                rows.push_back({'+', new_lines[prefix + y], static_cast<int>(prefix + y + 1)});
                y++;
            }
        }
    } else {
        for (size_t x = 0; x < n; x++) rows.push_back({'-', old_lines[prefix + x], static_cast<int>(prefix + x + 1)});
        for (size_t y = 0; y < m; y++) rows.push_back({'+', new_lines[prefix + y], static_cast<int>(prefix + y + 1)});
    }
    for (size_t i = 0; i < suffix; i++) {
        const size_t index = new_lines.size() - suffix + i;
        rows.push_back({' ', new_lines[index], static_cast<int>(index + 1)});
    }
    return rows;
}

DiffCounts diff_counts(const std::optional<std::string>& before, const std::string& after) {
    DiffCounts counts;
    for (const DiffLine& row : diff_lines(before, after)) {
        if (row.kind == '+') counts.added++;
        if (row.kind == '-') counts.removed++;
    }
    return counts;
}

std::vector<std::string> starter_suggestions(const std::string& project) {
    std::error_code failure;
    const fs::path root(project);
    auto has = [&](const std::string& relative) { return fs::is_regular_file(root / relative, failure); };
    if (has("index.html")) return {"Explain this project", "Find bugs in index.html", "Add a dark mode"};
    // The file a project usually starts from, by common name; else the first source file at the top or in src.
    static const char* const entries[] = {"main.py", "app.py", "src/main.py", "src/main.rs", "src/lib.rs", "main.go", "cmd/main.go", "src/index.ts", "src/index.js", "index.js", "index.ts",
                                          "src/main.ts", "src/main.js", "src/App.tsx", "src/App.jsx", "src/main.cpp", "main.cpp", "src/main.c", "main.c", "Program.cs", "src/Program.cs", "main.swift",
                                          "Sources/main.swift", "src/main/java/Main.java", "main.rb", "index.php", "src/index.html", "public/index.html"};
    std::string chosen;
    for (const char* entry : entries) {
        if (has(entry)) {
            chosen = entry;
            break;
        }
    }
    if (chosen.empty()) {
        static const std::set<std::string> code = {".py", ".rs", ".go", ".ts", ".tsx", ".js", ".jsx", ".cpp", ".cc", ".c", ".h", ".hpp", ".cs", ".swift", ".java", ".kt", ".rb", ".php", ".html"};
        for (const char* folder : {".", "src"}) {
            std::vector<std::string> found;
            for (fs::directory_iterator it(root / folder, failure), end; !failure && it != end; it.increment(failure)) {
                if (!it->is_regular_file(failure)) continue;
                const fs::path name = it->path().filename();
                if (code.count(to_lower(name.extension().string()))) found.push_back(std::string(folder) == "." ? name.string() : std::string(folder) + "/" + name.string());
            }
            failure.clear();
            if (!found.empty()) {
                std::sort(found.begin(), found.end());
                chosen = found.front();
                break;
            }
        }
    }
    if (chosen.empty()) return {"Explain this project", "Find likely bugs", "Add tests for the main code"};
    if (ends_with(to_lower(chosen), ".html")) return {"Explain this project", "Find bugs in " + chosen, "Add a dark mode"};
    return {"Explain this project", "Find bugs in " + chosen, "Add tests for " + chosen};
}

}  // namespace mason
