#include "git_state.hpp"

#include "own_git.hpp"

#include <algorithm>
#include <fstream>
#include <map>
#include <set>
#include <thread>

namespace mason::git_state {

namespace {

/// Git's name for an object: 40 hex digits, or 64 in a SHA-256 repository. All zeros stand for no object.
bool object(const std::string& id) {
    return (id.size() == 40 || id.size() == 64) && id.find_first_not_of("0123456789abcdef") == std::string::npos && id.find_first_not_of('0') != std::string::npos;
}

/// A byte count, or -1.
long long count(const std::string& digits) {
    return digits.empty() || digits.size() > 18 || digits.find_first_not_of("0123456789") != std::string::npos ? -1 : std::stoll(digits);
}

/// Git reads the names it is asked about line by line.
bool one_line(const std::string& name) { return name.find('\n') == std::string::npos; }

/// The first `many` fields of a record and the rest of it, which is a path and may hold spaces.
std::vector<std::string> leading(const std::string& record, size_t many) {
    std::vector<std::string> parts;
    size_t at = 0;
    while (parts.size() < many) {
        const size_t space = record.find(' ', at);
        if (space == std::string::npos) return {};
        parts.push_back(record.substr(at, space - at));
        at = space + 1;
    }
    parts.push_back(record.substr(at));
    return parts;
}

/// Where Git LFS keeps an original in this repository. It is there only when it was downloaded or added here.
fs::path lfs_original(const std::string& root, const std::string& hash) {
    fs::path git = folder(root);
    // A linked worktree's own folder names the one all worktrees share.
    std::error_code failure;
    if (const fs::path common = git / "commondir"; fs::exists(common, failure)) {
        try {
            git = (git / trim(read_file(common))).lexically_normal();
        } catch (const std::exception&) {
        }
    }
    return git / "lfs" / "objects" / hash.substr(0, 2) / hash.substr(2, 2) / hash;
}

/// The original a Git LFS pointer stands for; without a hash when this is not one Mason can follow.
Version pointer(const std::string& text) {
    Version found;
    if (text.empty() || text.size() > 1024 || !starts_with(text, "version https://git-lfs.github.com/spec/")) return found;
    std::string hash, size;
    for (const std::string& line : split(text, '\n')) {
        if (starts_with(line, "ext-")) return found;
        if (starts_with(line, "oid sha256:")) hash = trim(line.substr(11));
        if (starts_with(line, "size ")) size = trim(line.substr(5));
    }
    if (hash.size() != 64 || hash.find_first_not_of("0123456789abcdef") != std::string::npos || count(size) < 0) return found;
    found.original = hash;
    found.size = static_cast<uintmax_t>(count(size));
    return found;
}

/// The filter each of these files goes through, by path, for the ones that have one that is set up.
std::map<std::string, std::string> filters(const std::string& root, const std::vector<std::string>& programs, const std::vector<std::string>& paths, const CancelToken& cancel) {
    std::map<std::string, std::string> found;
    std::set<std::string> known;
    for (const std::string& name : programs) {
        if (starts_with(name, "filter.")) known.insert(name.substr(7));
    }
    if (known.empty() || paths.empty()) return found;
    std::string asked;
    for (const std::string& path : paths) asked += path + '\0';
    const own_git::Result said = own_git::run(root, programs, {"check-attr", "-z", "--stdin", "filter"}, {.input = asked, .cancel = cancel});
    if (said.code != 0) throw Error("git check-attr failed: " + trim(said.error));
    const std::vector<std::string> parts = split(said.output, '\0');
    for (size_t i = 0; i + 2 < parts.size(); i += 3) {
        if (known.count(parts[i + 2])) found[parts[i]] = parts[i + 2];
    }
    return found;
}

/// The sizes of these file contents as Git stores them; -1 for a name that is not one.
std::vector<long long> sizes(const std::string& root, const std::vector<std::string>& programs, const std::vector<std::string>& names, const CancelToken& cancel) {
    std::vector<long long> found(names.size(), -1);
    std::string asked;
    for (const std::string& name : names) asked += (one_line(name) ? name : "-") + "\n";
    const own_git::Result said = own_git::run(root, programs, {"cat-file", "--batch-check", "--buffer"}, {.input = asked, .cancel = cancel});
    if (said.code != 0) return found;
    const std::vector<std::string> lines = split(said.output, '\n');
    for (size_t i = 0; i < names.size() && i < lines.size(); i++) {
        const std::vector<std::string> parts = split(lines[i], ' ');
        if (parts.size() == 3 && parts[1] == "blob" && object(parts[0])) found[i] = count(parts[2]);
    }
    return found;
}

/// The contents of these objects in one call: as Git would check them out, or as it stores them.
std::vector<Data> contents(const std::string& root, const std::vector<std::string>& programs, const std::vector<std::pair<std::string, std::string>>& asked, bool as_stored, const CancelToken& cancel) {
    std::vector<Data> found(asked.size());
    // Git gives the stored size even when it converts the content, so a line of its own marks where each one starts.
    const std::string mark = "mason-" + new_id();
    std::vector<std::string> arguments = {"cat-file", "--buffer", "--batch=" + mark};
    if (!as_stored) arguments.push_back("--filters");
    std::string names;
    for (const auto& [id, path] : asked) names += (as_stored ? id : id + " " + path) + "\n";
    const own_git::Result said = own_git::run(root, programs, arguments, {.input = names, .seconds = 120, .cancel = cancel});
    const std::string next = "\n" + mark + "\n";
    if (said.code != 0 || said.output.compare(0, next.size() - 1, next, 1, std::string::npos) != 0) return found;
    size_t at = next.size() - 1;
    for (size_t i = 0; i < asked.size(); i++) {
        const size_t end = i + 1 < asked.size() ? said.output.find(next, at) : said.output.size() - 1;
        if (end == std::string::npos || end < at) return std::vector<Data>(asked.size());
        found[i] = std::make_shared<const std::string>(said.output.substr(at, end - at));
        at = end + next.size();
    }
    return found;
}

struct Endings {
    bool crlf = false, lf = false, binary = false;
};
Endings endings(const std::string& text) {
    if (text.find('\0') != std::string::npos) return {false, false, true};
    Endings found;
    for (size_t at = text.find('\n'); at != std::string::npos; at = text.find('\n', at + 1)) (at > 0 && text[at - 1] == '\r' ? found.crlf : found.lf) = true;
    return found;
}

/// A version with the line endings the folder uses for this file: Git may be set to check text out with CRLF while the
/// file, written by a tool, has LF only.
Data like_disk(const Data& version, const Data& disk) {
    const Endings mine = endings(*version), there = endings(*disk);
    if (mine.binary || there.binary || !mine.crlf || mine.lf || there.crlf || !there.lf) return version;
    return std::make_shared<const std::string>(replace_all(*version, "\r\n", "\n"));
}

/// A path as Git prints it in a list for people: in quotes, with escapes, when it would not read as one name otherwise.
std::string printed(const std::string& path) {
    static const char* const letters = "abtnvfr";
    std::string text;
    bool quoted = path.find(' ') != std::string::npos;
    for (const char c : path) {
        const unsigned char byte = static_cast<unsigned char>(c);
        if (byte >= 0x20 && byte != 0x7f && c != '"' && c != '\\') { text += c; continue; }
        quoted = true;
        text += '\\';
        if (byte >= 0x20 && byte != 0x7f) text += c;
        else if (byte >= 7 && byte <= 13) text += letters[byte - 7];
        else for (const int shift : {6, 3, 0}) text += static_cast<char>('0' + ((byte >> shift) & 7));
    }
    return quoted ? "\"" + text + "\"" : text;
}

const char* const kLink = "120000";
const char* const kRuns = "100755";
const char* const kModule = "160000";

}  // namespace

fs::path folder(const std::string& root) {
    const fs::path above = top(root), checkout = above.empty() ? fs::path(root) : above, git = checkout / ".git";
    std::error_code failure;
    if (fs::is_regular_file(git, failure)) {
        try {
            if (const std::string link = trim(read_file(git)); starts_with(link, "gitdir:")) return (checkout / trim(link.substr(7))).lexically_normal();
        } catch (const std::exception&) {
        }
    }
    return git;
}

bool is_repository(const std::string& root) {
    const fs::path git = fs::path(root) / ".git";
    std::error_code failure;
    // HEAD can be a link to a branch that has no commit yet.
    return fs::is_regular_file(git, failure) || fs::exists(fs::symlink_status(git / "HEAD", failure));
}

fs::path top(const std::string& root) {
    for (fs::path at = root;; at = at.parent_path()) {
        if (is_repository(at.string())) return at;
        if (!at.has_relative_path()) return "";
    }
}

std::string way_from_top(const std::string& root, const CancelToken& cancel) {
    if (is_repository(root)) return "";
    const std::string said = own_git::ask(root, {"rev-parse", "--show-prefix"}, {.seconds = 30, .cancel = cancel});
    return said.substr(0, said.rfind('\n'));
}

bool in_repository(const std::string& root) {
    if (is_repository(root)) return true;
    if (top(root).empty()) return false;
    try {
        // Neither call runs a program of the repository's. A folder can also lie in .git, or on another drive.
        if (own_git::run(root, {}, {"rev-parse", "--is-inside-work-tree"}).output != "true\n") return false;
        return own_git::run(root, {}, {"--no-literal-pathspecs", "check-ignore", "--quiet", "."}).code != 0;
    } catch (const Error&) {
        return true;  // Git can't start. The call that needs it says why.
    }
}

Status read_status(const std::string& root, const CancelToken& cancel, const std::string& only) {
    const std::string way = way_from_top(root, cancel);
    std::vector<std::string> arguments = {"status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--ignored=matching", "--ignore-submodules=all", "--no-renames"};
    if (!only.empty() || !way.empty()) arguments.insert(arguments.end(), {"--", only.empty() ? "." : only});
    const std::string said = own_git::ask(root, arguments, {.seconds = 60, .cancel = cancel});
    // Git begins each name at the top. A folder around the project that it ignores is none of the project's files.
    const auto own = [&](const std::string& name) { return name.size() > way.size() && starts_with(name, way) ? name.substr(way.size()) : ""; };
    Status found;
    for (const std::string& record : split(said, '\0', false)) {
        if (starts_with(record, "# branch.oid ")) {
            if (const std::string id = record.substr(13); object(id)) found.head = id;
            continue;
        }
        if (record.size() < 3 || record[1] != ' ') continue;
        const char kind = record[0];
        if (kind == '?' || kind == '!') {
            const std::string path = own(record.substr(2));
            if (path.empty()) continue;
            // A nested repository or worktree shows as its folder.
            if (kind == '!' || path.back() == '/') found.left_out.push_back(path);
            else found.files.push_back({path, ""});
            continue;
        }
        // "1 XY sub mH mI mW hH hI path"; an unmerged file is "u XY sub m1 m2 m3 mW h1 h2 h3 path", where 2 is HEAD's side.
        if (kind != '1' && kind != 'u') continue;
        const std::vector<std::string> parts = leading(record, kind == '1' ? 8 : 10);
        if (parts.empty() || starts_with(parts[2], "S")) continue;
        const std::string &id = parts[kind == '1' ? 6 : 8], &mode = parts[kind == '1' ? 3 : 4], path = own(parts.back());
        if (!path.empty()) found.files.push_back({path, object(id) ? id : "", mode == kLink, mode == kRuns, parts[1].find('.') == std::string::npos});
    }
    return found;
}

std::optional<Status> status(const std::string& root) {
    if (!is_repository(root)) return std::nullopt;
    try {
        return read_status(root);
    } catch (const Error&) {
        return std::nullopt;
    }
}

std::pair<int, std::string> status_text(const std::string& root, const CancelToken& cancel) {
    const own_git::Result said = own_git::run(root, own_git::programs(root, cancel), {"status", "--porcelain=v1", "-z", "--branch", "--ignore-submodules=all"}, {.seconds = 20, .cancel = cancel});
    if (said.code != 0) return {said.code, trim(said.error)};
    struct Line {
        std::string code, path, from;
    };
    std::vector<Line> lines;
    std::vector<std::string> looked_at;
    std::string text;
    const std::vector<std::string> given = split(said.output, '\0', false);
    for (size_t i = 0; i < given.size(); i++) {
        if (starts_with(given[i], "## ")) { text += given[i] + "\n"; continue; }
        if (given[i].size() < 4) continue;
        Line line{given[i].substr(0, 2), given[i].substr(3), ""};
        // A rename or copy names its source in the next field.
        if ((line.code[0] == 'R' || line.code[0] == 'C') && i + 1 < given.size()) line.from = given[++i];
        if (line.code[1] == 'M') looked_at.push_back(line.path);
        lines.push_back(std::move(line));
    }
    const std::vector<std::string> same = same_as_pointer(root, "", looked_at, cancel);
    for (Line& line : lines) {
        if (line.code[1] == 'M' && std::find(same.begin(), same.end(), line.path) != same.end()) line.code[1] = ' ';
        if (line.code != "  ") text += line.code + " " + (line.from.empty() ? "" : printed(line.from) + " -> ") + printed(line.path) + "\n";
    }
    if (!is_valid_utf8(text)) std::replace_if(text.begin(), text.end(), [](char c) { return static_cast<unsigned char>(c) >= 0x80; }, '?');
    return {0, text};
}

std::vector<Version> versions(const std::string& root, const std::vector<std::pair<std::string, std::string>>& asked, uintmax_t largest, uintmax_t most, const std::function<Data(size_t)>& on_disk) {
    std::vector<Version> found(asked.size());
    if (asked.empty()) return found;
    const std::vector<std::string> programs = own_git::programs(root);
    std::vector<std::string> ids, paths;
    for (const auto& [id, path] : asked) {
        ids.push_back(object(id) && one_line(path) ? id : "-");
        paths.push_back(path);
    }
    const std::vector<long long> stored = sizes(root, programs, ids, nullptr);
    const std::map<std::string, std::string> filtered = filters(root, programs, paths, nullptr);
    const auto read = [&](const std::vector<size_t>& group, bool as_stored) {
        std::vector<std::pair<std::string, std::string>> wanted;
        for (const size_t at : group) wanted.push_back(asked[at]);
        return wanted.empty() ? std::vector<Data>{} : contents(root, programs, wanted, as_stored, nullptr);
    };
    uintmax_t total = 0;
    std::vector<size_t> plain, pointers;
    const auto take_plain = [&] {
        const std::vector<Data> texts = read(plain, false);
        for (size_t i = 0; i < plain.size(); i++) {
            Version& version = found[plain[i]];
            if (!texts[i]) continue;
            version.data = texts[i];
            // Another length than the stored one: Git converted it.
            if (on_disk && static_cast<long long>(texts[i]->size()) != stored[plain[i]]) {
                if (const Data disk = on_disk(plain[i])) version.data = like_disk(texts[i], disk);
            }
            version.size = version.data->size();
        }
        plain.clear();
    };
    uintmax_t waiting = 0;
    for (size_t i = 0; i < asked.size(); i++) {
        if (stored[i] < 0) continue;
        const uintmax_t size = static_cast<uintmax_t>(stored[i]);
        // What Git has of a filtered file is not the file, unless it is empty; Mason can follow a Git LFS pointer.
        if (size > 0 && filtered.count(asked[i].second)) {
            if (size <= 1024) pointers.push_back(i);
            continue;
        }
        if (size > largest || total + size > most) { found[i].too_large = true; continue; }
        total += size;
        plain.push_back(i);
        // A few megabytes at a time, so Git's answer is never in memory twice as a whole.
        if (waiting += size; waiting > (32U << 20)) { take_plain(); waiting = 0; }
    }
    take_plain();
    const std::vector<Data> texts = read(pointers, true);
    for (size_t i = 0; i < pointers.size(); i++) {
        if (!texts[i]) continue;
        Version version = pointer(*texts[i]);
        if (version.original.empty()) continue;
        std::error_code failure;
        const fs::path original = lfs_original(root, version.original);
        if (version.size > largest || total + version.size > most) version.too_large = true;
        else if (fs::file_size(original, failure) == version.size && !failure) {
            try {
                version.data = std::make_shared<const std::string>(read_file(original));
                total += version.size;
            } catch (const std::exception&) {
            }
        }
        found[pointers[i]] = std::move(version);
    }
    return found;
}

bool Difference::other_kind() const {
    return mode_before == kLink || mode_before == kModule || mode_after == kLink || mode_after == kModule;
}

bool Difference::ran() const { return mode_before == kRuns; }

std::optional<std::vector<Difference>> differences(const std::string& root, const std::string& before, const std::string& after) {
    std::vector<Difference> found;
    if (before.empty() && after.empty()) return found;
    const bool both = !before.empty() && !after.empty();
    std::vector<std::string> given;
    try {
        given = split(own_git::ask(root, both ? std::vector<std::string>{"diff-tree", "-r", "-z", "--raw", "--no-renames", "--no-abbrev", "--relative", before, after}
                                              : std::vector<std::string>{"ls-tree", "-r", "-z", before.empty() ? after : before}), '\0', false);
    } catch (const Error&) {
        return std::nullopt;
    }
    for (size_t i = 0; i < given.size(); i++) {
        if (both) {
            // ":100644 100644 OLD NEW M", then the path. A side without the file has zeros.
            const std::vector<std::string> parts = split(given[i].substr(1), ' ');
            if (parts.size() < 5 || i + 1 >= given.size()) return std::nullopt;
            const bool had = object(parts[2]), has = object(parts[3]);
            found.push_back({given[++i], had ? parts[0] : "", had ? parts[2] : "", has ? parts[1] : "", has ? parts[3] : ""});
            continue;
        }
        // "100644 blob ID<tab>path"
        const size_t tab = given[i].find('\t');
        const std::vector<std::string> parts = split(given[i].substr(0, tab), ' ');
        if (tab == std::string::npos || parts.size() != 3) return std::nullopt;
        if (before.empty()) found.push_back({given[i].substr(tab + 1), "", "", parts[0], parts[2]});
        else found.push_back({given[i].substr(tab + 1), parts[0], parts[2], "", ""});
    }
    return found;
}

bool filtered(const std::string& root, const std::string& path) { return !filters(root, own_git::programs(root), {path}, nullptr).empty(); }

std::vector<std::pair<std::string, Version>> pointed(const std::string& root, const std::string& revision, const std::vector<std::string>& paths, const CancelToken& cancel) {
    std::vector<std::pair<std::string, Version>> found;
    if (paths.empty()) return found;
    const std::vector<std::string> programs = own_git::programs(root, cancel);
    const std::map<std::string, std::string> through = filters(root, programs, paths, cancel);
    if (through.empty()) return found;
    const std::string way = way_from_top(root, cancel);
    std::vector<std::string> names, own;
    for (const auto& [path, filter] : through) {
        if (!one_line(path)) continue;
        names.push_back(revision + ":" + way + path);
        own.push_back(path);
    }
    if (names.empty()) return found;
    const std::vector<long long> stored = sizes(root, programs, names, cancel);
    std::vector<std::pair<std::string, std::string>> small;
    for (size_t i = 0; i < names.size(); i++) {
        if (stored[i] > 0 && stored[i] <= 1024) small.push_back({names[i], own[i]});
    }
    if (small.empty()) return found;
    const std::vector<Data> texts = contents(root, programs, small, true, cancel);
    for (size_t i = 0; i < small.size(); i++) {
        if (!texts[i]) continue;
        if (Version version = pointer(*texts[i]); !version.original.empty()) found.push_back({small[i].second, std::move(version)});
    }
    return found;
}

bool is_original(const fs::path& file, const Version& version) {
    std::error_code failure;
    if (version.original.empty() || !fs::is_regular_file(fs::symlink_status(file, failure)) || fs::file_size(file, failure) != version.size) return false;
    // In pieces: these files can be larger than memory.
    Sha256 hasher;
    std::ifstream input(file, std::ios::binary);
    std::vector<char> buffer(1 << 20);
    while (input.read(buffer.data(), static_cast<std::streamsize>(buffer.size())) || input.gcount() > 0) hasher.update(buffer.data(), static_cast<size_t>(input.gcount()));
    return input.eof() && hasher.hex() == version.original;
}

bool is_original(const Data& content, const Version& version) {
    if (!content || version.original.empty() || content->size() != version.size) return false;
    Sha256 hasher;
    hasher.update(content->data(), content->size());
    return hasher.hex() == version.original;
}

std::vector<std::string> same_as_pointer(const std::string& root, const std::string& revision, const std::vector<std::string>& paths, const CancelToken& cancel) {
    std::vector<std::string> same;
    for (const auto& [path, version] : pointed(root, revision, paths, cancel)) {
        check_cancel(cancel);
        if (is_original(fs::path(root) / path, version)) same.push_back(path);
    }
    return same;
}

bool copy_into(const fs::path& original, const fs::path& file) {
    std::error_code failure, ignored;
    const fs::path made = file.string() + "." + new_id().substr(0, 8) + ".tmp";
    const fs::file_status there = fs::status(file, ignored);
    fs::copy_file(original, made, failure);
    if (!failure && fs::exists(there)) fs::permissions(made, there.permissions(), failure);
    if (!failure) fs::rename(made, file, failure);
    if (failure) fs::remove(made, ignored);
    return !failure;
}

void fill_pointers(const std::string& root) {
    const std::vector<std::string> programs = own_git::programs(root);
    if (std::find(programs.begin(), programs.end(), "filter.lfs") == programs.end()) return;
    const own_git::Result listed = own_git::run(root, programs, {"--no-literal-pathspecs", "ls-files", "-z", "--", ":(attr:filter=lfs)"});
    if (listed.code != 0) return;
    for (const std::string& path : split(listed.output, '\0', false)) {
        const fs::path file = fs::path(root) / path;
        std::error_code failure;
        if (!fs::is_regular_file(fs::symlink_status(file, failure)) || fs::file_size(file, failure) > 1024) continue;
        try {
            const Version version = pointer(read_file(file));
            if (version.original.empty()) continue;
            if (const fs::path original = lfs_original(root, version.original); fs::exists(original, failure)) copy_into(original, file);
        } catch (const std::exception&) {
        }
    }
}

bool mid_merge(const std::string& root) {
    const fs::path git = folder(root);
    std::error_code failure;
    for (const char* name : {"MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply"}) {
        if (fs::exists(git / name, failure)) return true;
    }
    return false;
}

bool busy(const std::string& root) {
    // Git makes this file beside the index, which every linked worktree has of its own, and moves it over the index at the end.
    const fs::path lock = folder(root) / "index.lock";
    std::error_code failure;
    for (int tries = 0; tries < 20; tries++) {
        if (!fs::exists(fs::symlink_status(lock, failure))) return false;
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    }
    return true;
}

}  // namespace mason::git_state
