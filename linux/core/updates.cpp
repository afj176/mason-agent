#include "updates.hpp"

#include <curl/curl.h>

#include <cerrno>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <fcntl.h>
#include <poll.h>
#include <sys/wait.h>
#include <unistd.h>

#include "model.hpp"
#include "rx.hpp"
#include "saved_file.hpp"

extern char** environ;

#ifndef MASON_VERSION
#define MASON_VERSION "0.0.0"
#endif

namespace mason::updates {

namespace {

constexpr const char* kDownloads = "https://github.com/afj176/mason-agent/releases/download/";
constexpr const char* kPages = "https://github.com/afj176/mason-agent/releases/";

fs::path cache_path(const fs::path& home) { return home / "update-check.json"; }

std::string iso(std::time_t when) {
    std::tm parts{};
    gmtime_r(&when, &parts);
    char text[32];
    std::strftime(text, sizeof text, "%Y-%m-%dT%H:%M:%SZ", &parts);
    return text;
}

std::time_t from_iso(const std::string& text) {
    std::tm parts{};
    if (std::sscanf(text.c_str(), "%d-%d-%dT%d:%d:%d", &parts.tm_year, &parts.tm_mon, &parts.tm_mday, &parts.tm_hour, &parts.tm_min, &parts.tm_sec) != 6) return 0;
    parts.tm_year -= 1900;
    parts.tm_mon -= 1;
    return timegm(&parts);
}

size_t collect(char* data, size_t size, size_t count, void* sink) {
    auto* body = static_cast<std::string*>(sink);
    // A release's description is small; anything past a megabyte is not GitHub's answer.
    if (body->size() + size * count > 1024 * 1024) return 0;
    body->append(data, size * count);
    return size * count;
}

/// Ends the transfer once the token is set, so a check can be stopped when Mason is leaving.
int stop_when_cancelled(void* token, curl_off_t, curl_off_t, curl_off_t, curl_off_t) {
    return is_cancelled(*static_cast<const CancelToken*>(token)) ? 1 : 0;
}

bool hex64(const std::string& text) { return rx::regex_match(text, rx::regex("[a-f0-9]{64}")); }

/// The first line of release notes that says something, without Markdown marks.
std::string first_line(const std::string& body) {
    for (std::string line : split(body, '\n', false)) {
        line = trim(line);
        while (!line.empty() && (line[0] == '#' || line[0] == '*' || line[0] == '-' || line[0] == '>')) line = trim(line.substr(1));
        if (line.empty()) continue;
        return utf8_prefix(line, 160);
    }
    return "";
}

json asset_json(const Asset& asset) { return {{"name", asset.name}, {"url", asset.url}, {"sha256", asset.sha256}, {"size", asset.size}}; }

/// Runs a program and waits, with extra environment variables. Returns its exit status and what it printed.
std::pair<int, std::string> run(const std::vector<std::string>& arguments, const std::vector<std::string>& extra_environment = {}) {
    std::vector<char*> argv;
    for (const std::string& argument : arguments) argv.push_back(const_cast<char*>(argument.c_str()));
    argv.push_back(nullptr);
    // The environment is put together before the fork: the child may not allocate.
    std::vector<std::string> environment;
    for (char** entry = environ; entry && *entry; entry++) {
        const std::string item = *entry;
        const bool replaced = std::any_of(extra_environment.begin(), extra_environment.end(), [&](const std::string& extra) { return starts_with(item, extra.substr(0, extra.find('=') + 1)); });
        if (!replaced) environment.push_back(item);
    }
    environment.insert(environment.end(), extra_environment.begin(), extra_environment.end());
    std::vector<char*> envp;
    for (std::string& item : environment) envp.push_back(item.data());
    envp.push_back(nullptr);
    int ends[2];
    if (pipe(ends) != 0) return {-1, ""};
    const pid_t child = fork();
    if (child == 0) {
        const int null = ::open("/dev/null", O_RDONLY);
        dup2(null, 0);
        dup2(ends[1], 1);
        dup2(ends[1], 2);
        close(ends[0]);
        close(ends[1]);
        execve(argv[0], argv.data(), envp.data());
        _exit(127);
    }
    close(ends[1]);
    std::string output;
    char buffer[2048];
    ssize_t count;
    while ((count = read(ends[0], buffer, sizeof buffer)) > 0) {
        if (output.size() < 64 * 1024) output.append(buffer, static_cast<size_t>(count));
    }
    close(ends[0]);
    int status = 0;
    if (child < 0 || waitpid(child, &status, 0) < 0) return {-1, output};
    return {WIFEXITED(status) ? WEXITSTATUS(status) : -1, output};
}

/// A program on the PATH (or in the usual folders), or empty.
std::string program_named(const std::string& name) {
    const char* path = std::getenv("PATH");
    for (const std::string& folder : split(std::string(path ? path : "") + ":/usr/local/bin:/usr/bin:/bin", ':', false)) {
        const std::string candidate = folder + "/" + name;
        if (::access(candidate.c_str(), X_OK) == 0) return candidate;
    }
    return "";
}

std::string last_line(const std::string& output) {
    std::vector<std::string> lines = split(output, '\n', false);
    while (!lines.empty() && trim(lines.back()).empty()) lines.pop_back();
    return lines.empty() ? "" : utf8_prefix(trim(lines.back()), 200);
}

}  // namespace

std::string current() { return MASON_VERSION; }

std::optional<std::array<int, 3>> parse(const std::string& version) {
    std::string text = trim(version);
    if (!text.empty() && (text[0] == 'v' || text[0] == 'V')) text.erase(0, 1);
    const std::vector<std::string> parts = split(text, '.');
    if (parts.empty() || parts.size() > 3) return std::nullopt;
    std::array<int, 3> numbers{};
    for (size_t i = 0; i < parts.size(); i++) {
        if (parts[i].empty() || parts[i].size() > 6) return std::nullopt;
        for (const char digit : parts[i]) {
            if (digit < '0' || digit > '9') return std::nullopt;
        }
        numbers[i] = std::stoi(parts[i]);
    }
    return numbers;
}

bool newer(const std::string& latest, const std::string& installed) {
    const auto a = parse(latest), b = parse(installed);
    return a && b && *a > *b;
}

namespace {
constexpr const char* kSettings = "The settings for updates";
State state_from(const json& saved) {
    State state;
    const json value = saved_file::object(saved);
    state.enabled = value.value("enabled", true);
    state.automatic = value.value("automatic", false);
    state.checked_at = value.contains("checkedAt") ? from_iso(value["checkedAt"].get<std::string>()) : 0;
    state.latest = value.value("latest", "");
    state.url = value.value("url", "");
    state.notes = value.value("notes", "");
    state.dismissed = value.value("dismissed", "");
    if (value.contains("assets") && value["assets"].is_array()) {
        for (const json& item : value["assets"]) {
            if (!item.is_object()) continue;
            Asset asset{item.value("name", ""), item.value("url", ""), item.value("sha256", ""), item.value("size", int64_t{0})};
            // The cache is checked again: only this project's pinned files survive it.
            if (parse(state.latest) && pinned(asset.url, "v" + state.latest, asset.name)) state.assets.push_back(asset);
            else if (parse(state.latest) && pinned(asset.url, state.latest, asset.name)) state.assets.push_back(asset);
        }
    }
    if (!state.url.empty() && !starts_with(state.url, kPages)) state.url.clear();
    return state;
}
State to_change(const fs::path& home) { return saved_file::to_change(cache_path(home), kSettings, state_from); }
}  // namespace

State load(const fs::path& home) {
    if (home.empty()) return {};
    try {
        return saved_file::read(cache_path(home), kSettings, state_from);
    } catch (const std::exception&) {
        // Checking may have been switched off, so nothing is asked until it can be read again.
        State unknown;
        unknown.enabled = false;
        return unknown;
    }
}

std::string problem(const fs::path& home) { return home.empty() ? "" : saved_file::problem(cache_path(home), kSettings, state_from); }

void save(const State& state, const fs::path& home) {
    json value = {{"enabled", state.enabled}, {"automatic", state.automatic}};
    if (state.checked_at != 0) value["checkedAt"] = iso(state.checked_at);
    if (!state.latest.empty()) value["latest"] = state.latest;
    if (!state.url.empty()) value["url"] = state.url;
    if (!state.notes.empty()) value["notes"] = state.notes;
    if (!state.dismissed.empty()) value["dismissed"] = state.dismissed;
    if (!state.assets.empty()) {
        value["assets"] = json::array();
        for (const Asset& asset : state.assets) value["assets"].push_back(asset_json(asset));
    }
    saved_file::write(cache_path(home), value.dump(2), kSettings, state_from);
}

void set_enabled(bool on, const fs::path& home) {
    State state = to_change(home);
    state.enabled = on;
    save(state, home);
}

void set_automatic(bool on, const fs::path& home) {
    State state = to_change(home);
    state.automatic = on;
    save(state, home);
}

void dismiss(const std::string& version, const fs::path& home) {
    State state = to_change(home);
    state.dismissed = version;
    save(state, home);
}

bool due(const State& state, std::time_t now) { return state.enabled && (state.checked_at == 0 || now - state.checked_at >= kInterval || now < state.checked_at); }

bool pinned(const std::string& url, const std::string& tag, const std::string& name) {
    if (name.empty() || tag.empty() || name.find('/') != std::string::npos || name.find("..") != std::string::npos || tag.find('/') != std::string::npos) return false;
    return url == kDownloads + tag + "/" + name;
}

std::string sum_for(const std::string& sums, const std::string& name) {
    for (const std::string& line : split(sums, '\n', false)) {
        static const rx::regex entry(R"(^\s*([A-Fa-f0-9]{64})\s+\*?(\S+)\s*$)");
        rx::smatch match;
        const std::string text = line;
        if (rx::regex_match(text, match, entry) && match[2].str() == name) return to_lower(match[1].str());
    }
    return "";
}

std::optional<Release> parse_release(const std::string& body) {
    const json value = json::parse(body, nullptr, false);
    if (!value.is_object() || !value.contains("tag_name") || !value["tag_name"].is_string()) return std::nullopt;
    const std::string tag = trim(value["tag_name"].get<std::string>());
    if (!parse(tag)) return std::nullopt;
    Release release;
    release.version = (tag[0] == 'v' || tag[0] == 'V') ? tag.substr(1) : tag;
    const std::string page = value.contains("html_url") && value["html_url"].is_string() ? value["html_url"].get<std::string>() : "";
    // Only this project's page on GitHub is opened from the card; anything else is replaced by the release's own page.
    release.url = starts_with(page, kPages) ? page : std::string(kPages) + "tag/" + tag;
    if (value.contains("body") && value["body"].is_string()) release.notes = first_line(value["body"].get<std::string>());
    if (value.contains("assets") && value["assets"].is_array()) {
        for (const json& item : value["assets"]) {
            if (!item.is_object()) continue;
            Asset asset;
            asset.name = item.contains("name") && item["name"].is_string() ? item["name"].get<std::string>() : "";
            asset.url = item.contains("browser_download_url") && item["browser_download_url"].is_string() ? item["browser_download_url"].get<std::string>() : "";
            asset.size = item.contains("size") && item["size"].is_number_integer() ? item["size"].get<int64_t>() : 0;
            const std::string digest = item.contains("digest") && item["digest"].is_string() ? to_lower(item["digest"].get<std::string>()) : "";
            if (starts_with(digest, "sha256:") && hex64(digest.substr(7))) asset.sha256 = digest.substr(7);
            if (!pinned(asset.url, tag, asset.name) || asset.size <= 0 || asset.size > kMaxBytes) continue;
            release.assets.push_back(asset);
        }
    }
    return release;
}

std::optional<std::pair<std::string, std::string>> read_release(const std::string& body) {
    const auto release = parse_release(body);
    if (!release) return std::nullopt;
    return std::make_pair(release->version, release->url);
}

std::string fetch(const CancelToken& cancel) {
    check_cancel(cancel);
    CURL* curl = curl_easy_init();
    if (!curl) throw Error("The update check could not start.");
    std::string body;
    char error[CURL_ERROR_SIZE] = {0};
    curl_slist* headers = curl_slist_append(nullptr, "Accept: application/vnd.github+json");
    curl_easy_setopt(curl, CURLOPT_URL, kSource);
    curl_easy_setopt(curl, CURLOPT_HTTPHEADER, headers);
#if LIBCURL_VERSION_NUM >= 0x075500
    curl_easy_setopt(curl, CURLOPT_PROTOCOLS_STR, "https");
#else
    curl_easy_setopt(curl, CURLOPT_PROTOCOLS, CURLPROTO_HTTPS);
#endif
    curl_easy_setopt(curl, CURLOPT_HTTPGET, 1L);
    curl_easy_setopt(curl, CURLOPT_FOLLOWLOCATION, 0L);
    curl_easy_setopt(curl, CURLOPT_USERAGENT, kUserAgent);
    curl_easy_setopt(curl, CURLOPT_TIMEOUT_MS, 10000L);
    curl_easy_setopt(curl, CURLOPT_CONNECTTIMEOUT_MS, 10000L);
    curl_easy_setopt(curl, CURLOPT_NOSIGNAL, 1L);
    curl_easy_setopt(curl, CURLOPT_WRITEFUNCTION, collect);
    curl_easy_setopt(curl, CURLOPT_WRITEDATA, &body);
    curl_easy_setopt(curl, CURLOPT_ERRORBUFFER, error);
    if (cancel) {
        curl_easy_setopt(curl, CURLOPT_NOPROGRESS, 0L);
        curl_easy_setopt(curl, CURLOPT_XFERINFOFUNCTION, stop_when_cancelled);
        curl_easy_setopt(curl, CURLOPT_XFERINFODATA, &cancel);
    }
    const CURLcode result = curl_easy_perform(curl);
    long status = 0;
    curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &status);
    curl_slist_free_all(headers);
    curl_easy_cleanup(curl);
    if (result != CURLE_OK) throw Error(error[0] ? error : curl_easy_strerror(result));
    if (status != 200) throw Error("GitHub answered " + std::to_string(status) + ".");
    return body;
}

State check(const fs::path& home, bool force, std::time_t now, const std::function<std::string()>& get, std::string* problem, const CancelToken& cancel) {
    State state = load(home);
    if (!state.enabled || (!force && !due(state, now))) return state;
    // The attempt is recorded either way, so a failing network is not asked again until tomorrow.
    state.checked_at = now;
    try {
        check_cancel(cancel);
        const std::string body = get ? get() : fetch(cancel);
        const auto release = parse_release(body);
        if (!release) throw Error("GitHub's answer had no release number.");
        state.latest = release->version;
        state.url = release->url;
        state.notes = release->notes;
        state.assets = release->assets;
    } catch (const std::exception& error) {
        if (problem) *problem = error.what();
    }
    // Stopped on the way out: nothing was learned, so nothing is recorded and the next start asks again.
    if (is_cancelled(cancel)) return load(home);
    try {
        // The settings may have changed while GitHub was asked: only what the check learned is written over them.
        State fresh = load(home);
        fresh.checked_at = state.checked_at;
        fresh.latest = state.latest;
        fresh.url = state.url;
        fresh.notes = state.notes;
        fresh.assets = state.assets;
        save(fresh, home);
        state = fresh;
    } catch (const std::exception& error) {
        if (problem && problem->empty()) *problem = error.what();
    }
    return state;
}

std::string notice(const State& state, bool respect_dismissed) {
    if (!state.enabled || !newer(state.latest, current())) return "";
    if (respect_dismissed && state.dismissed == state.latest) return "";
    return state.latest;
}

// ---- installing ----------------------------------------------------------------------------------------------------

fs::path self() {
    std::error_code failure;
    const fs::path program = fs::read_symlink("/proc/self/exe", failure);
    return failure ? fs::path() : program_path(program);
}

fs::path program_path(const fs::path& said) {
    static const std::string replaced = " (deleted)";
    const std::string path = said.string();
    std::error_code failure;
    if (!ends_with(path, replaced) || fs::exists(said, failure)) return said;
    return path.substr(0, path.size() - replaced.size());
}

fs::path prefix_of(const fs::path& program) { return program.parent_path().parent_path(); }

Kind install_kind(const fs::path& program) {
    if (program.empty()) return Kind::None;
    if (program.parent_path() == "/usr/bin") return Kind::Deb;
    std::error_code failure;
    // The tarball's install.sh puts the programs in <prefix>/bin and its files in <prefix>/share/mason-agent.
    if (program.parent_path().filename() == "bin" && fs::is_directory(prefix_of(program) / "share" / "mason-agent", failure)) return Kind::Tarball;
    return Kind::None;
}

std::string asset_name(Kind kind, const std::string& version) {
#if defined(__aarch64__)
    const std::string arch = "arm64";
#else
    const std::string arch = "amd64";
#endif
    if (kind == Kind::Deb) return "mason-agent_" + version + "_" + arch + ".deb";
    if (kind == Kind::Tarball) return "mason-agent-" + version + "-linux-" + arch + ".tar.gz";
    return "";
}

std::optional<Asset> asset_for(const State& state, Kind kind) {
    const std::string name = asset_name(kind, state.latest);
    if (name.empty()) return std::nullopt;
    for (const Asset& asset : state.assets) {
        if (asset.name == name) return asset;
    }
    return std::nullopt;
}

fs::path download_folder(const fs::path& home) { return home / "updates"; }

fs::path downloaded(const State& state, Kind kind, const fs::path& home) {
    const auto asset = asset_for(state, kind);
    if (!asset) return {};
    const fs::path file = download_folder(home) / state.latest / asset->name;
    fs::path marker = file;
    marker += ".verified";
    std::error_code failure;
    if (!fs::exists(file, failure) || static_cast<int64_t>(fs::file_size(file, failure)) != asset->size) return {};
    try {
        const std::string sha = trim(read_file(marker));
        if (hex64(sha) && (asset->sha256.empty() || sha == asset->sha256)) return file;
    } catch (const std::exception&) {
    }
    return {};
}

size_t prune(const fs::path& home, const std::string& installed) {
    size_t removed = 0;
    std::error_code failure;
    if (home.empty()) return removed;
    for (fs::directory_iterator it(download_folder(home), failure), end; !failure && it != end; it.increment(failure)) {
        const std::string name = it->path().filename().string();
        if (!parse(name) || newer(name, installed)) continue;
        std::error_code problem;
        fs::remove_all(it->path(), problem);
        if (!problem) removed++;
    }
    return removed;
}

fs::path download(const State& state, const Asset& asset, const fs::path& home, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel) {
    const std::string tag_v = "v" + state.latest;
    if (!pinned(asset.url, tag_v, asset.name) && !pinned(asset.url, state.latest, asset.name)) throw Error("That download is not one of Mason's own release files.");
    if (asset.size <= 0 || asset.size > kMaxBytes) throw Error("The release file has an unexpected size.");
    const fs::path folder = download_folder(home) / state.latest;
    fs::create_directories(folder);
    // Older downloads are cleared; this folder holds only Mason's own release files.
    std::error_code failure;
    for (fs::directory_iterator it(download_folder(home), failure), end; !failure && it != end; it.increment(failure)) {
        if (it->path().filename() != state.latest) {
            std::error_code ignored;
            fs::remove_all(it->path(), ignored);
        }
    }
    // The published sums, when the release has them.
    std::string listed;
    for (const Asset& other : state.assets) {
        if (other.name != "SHA256SUMS.txt" || other.size > 256 * 1024) continue;
        const fs::path sums = folder / "SHA256SUMS.txt";
        const std::string sums_hash = http_download(other.url, sums, other.size, {"github.com", "githubusercontent.com"}, nullptr, cancel);
        if (!other.sha256.empty() && sums_hash != other.sha256) throw Error("The release's list of files didn't match what GitHub published, so nothing was installed.");
        listed = sum_for(read_file(sums), asset.name);
    }
    if (asset.sha256.empty() && listed.empty()) throw Error("This release has nothing to check " + asset.name + " against, so Mason won't install it.");
    const fs::path file = folder / asset.name;
    fs::path partial = file;
    partial += ".partial";
    try {
        // Only github.com, and the githubusercontent.com download host it redirects to.
        const std::string hash = http_download(asset.url, partial, asset.size, {"github.com", "githubusercontent.com"}, progress, cancel);
        if ((!asset.sha256.empty() && hash != asset.sha256) || (!listed.empty() && hash != listed)) throw Error("The download didn't match the published file, so it was discarded.");
        fs::rename(partial, file);
        fs::path marker = file;
        marker += ".verified";
        write_file_atomic(marker, hash);
    } catch (...) {
        std::error_code ignored;
        fs::remove(partial, ignored);
        throw;
    }
    return file;
}

std::string install(const fs::path& file, Kind kind, const fs::path& program) {
    if (kind == Kind::Deb) {
        if (const std::string pkexec = program_named("pkexec"); !pkexec.empty()) {
            const auto [status, output] = run({pkexec, "apt-get", "install", "-y", file.string()});
            if (status == 0) return "Installed.";
            if (status == 126 || status == 127) throw Error("Installing needs your administrator password, and it was not given.");
            throw Error("apt-get could not install the update" + (last_line(output).empty() ? std::string(".") : ": " + last_line(output)));
        }
        open(file.string());
        return "Opened the package in your software installer.";
    }
    if (kind != Kind::Tarball) throw Error("This copy of Mason was not installed from a release, so it can't update itself.");
    const fs::path temp = fs::temp_directory_path() / ("mason-update-" + new_id().substr(0, 12));
    struct Cleanup {
        fs::path folder;
        ~Cleanup() { std::error_code ignored; fs::remove_all(folder, ignored); }
    } cleanup{temp};
    fs::create_directories(temp);
    const std::string tar = program_named("tar");
    if (tar.empty()) throw Error("tar is not installed, so the update can't be unpacked.");
    if (const auto [status, output] = run({tar, "-xzf", file.string(), "-C", temp.string()}); status != 0) throw Error("The update could not be unpacked: " + last_line(output));
    fs::path script;
    std::error_code failure;
    // At the top or in the one folder the archive has; the folders beside it are listed in any order.
    for (fs::recursive_directory_iterator it(temp, failure), end; !failure && it != end; it.increment(failure)) {
        if (it.depth() >= 1) it.disable_recursion_pending();
        if (it->path().filename() == "install.sh" && it->is_regular_file()) { script = it->path(); break; }
    }
    if (script.empty()) throw Error("The update has no install.sh.");
    const std::string shell = program_named("sh");
    const auto [status, output] = run({shell.empty() ? "/bin/sh" : shell, script.string()}, {"PREFIX=" + prefix_of(program).string()});
    if (status != 0) throw Error("install.sh failed" + (last_line(output).empty() ? std::string(".") : ": " + last_line(output)));
    return "Installed.";
}

fs::path relaunch_target(Kind kind, const fs::path& program) {
    if (kind == Kind::Deb) return fs::path("/usr/bin") / program.filename();
    if (kind == Kind::Tarball) return prefix_of(program) / "bin" / program.filename();
    return program;
}

namespace {
/// Starts `arguments` in a new session and does not wait for it. With `ends`, a pipe, it starts when nobody holds the
/// pipe's second end any more, or after `longest` seconds.
void detach(const std::vector<std::string>& arguments, const int* ends = nullptr, int longest = 0) {
    std::vector<char*> argv;
    for (const std::string& argument : arguments) argv.push_back(const_cast<char*>(argument.c_str()));
    argv.push_back(nullptr);
    const pid_t child = fork();
    if (child == 0) {
        setsid();
        if (fork() == 0) {
            if (ends) {
                close(ends[1]);
                const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(longest);
                pollfd other{ends[0], POLLIN, 0};
                while (true) {
                    const auto left = std::chrono::duration_cast<std::chrono::milliseconds>(until - std::chrono::steady_clock::now()).count();
                    if (left <= 0 || poll(&other, 1, static_cast<int>(left)) >= 0 || errno != EINTR) break;
                }
            }
            for (int fd = 3; fd < 1024; fd++) close(fd);
            const int null = ::open("/dev/null", O_RDWR);
            dup2(null, 0);
            dup2(null, 1);
            dup2(null, 2);
            execvp(argv[0], argv.data());
            _exit(127);
        }
        _exit(0);
    }
    if (child > 0) waitpid(child, nullptr, 0);
}
}  // namespace

void relaunch_after_exit(const fs::path& program, int longest) {
    if (access(program.c_str(), X_OK) != 0) throw Error("The new version is installed, but not where this one was. Close Mason and open it from your applications.");
    // The second end stays open in this process alone, and closes when it has ended.
    int ends[2];
    if (pipe2(ends, O_CLOEXEC) != 0) throw Error("The new version is installed, but Mason can't start it by itself. Close Mason and open it from your applications.");
    detach({program.string()}, ends, longest);
    close(ends[0]);
}

void open(const std::string& target) {
    const std::string opener = program_named("xdg-open");
    if (!opener.empty()) detach({opener, target});
}

std::string command(const std::string& rest, const fs::path& home, const std::function<std::string()>& get) {
    const std::string word = to_lower(trim(rest));
    if (word == "on") {
        set_enabled(true, home);
        return std::string("Update checks are on. ") + kNote;
    }
    if (word == "off") {
        set_enabled(false, home);
        return "Update checks are off. Mason will not ask GitHub for new releases.";
    }
    if (!word.empty()) return "/update          Check for a newer Mason release now\n/update install  Download, verify and install it\n/update on       Check once a day (the default)\n/update off      Never check";
    if (const std::string unread = updates::problem(home); !unread.empty()) throw Error(unread);
    if (!load(home).enabled) return "Update checks are off. /update on switches them back on.";
    std::string problem;
    const State state = check(home, true, std::time(nullptr), get, &problem);
    if (!problem.empty()) return "Mason could not reach GitHub: " + problem;
    if (const std::string version = notice(state, false); !version.empty()) return "Mason " + version + " is available: " + state.url + "\n/update install downloads, verifies and installs it.";
    return "Mason " + current() + " is the latest release.";
}

}  // namespace mason::updates
