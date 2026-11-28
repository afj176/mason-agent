#include "updates.hpp"

#include <curl/curl.h>

#include <cstdio>

#ifndef MASON_VERSION
#define MASON_VERSION "0.0.0"
#endif

namespace mason::updates {

namespace {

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

}  // namespace

std::string current() { return MASON_VERSION; }

std::optional<std::array<int, 3>> parse(const std::string& version) {
    std::string text = trim(version);
    if (!text.empty() && (text[0] == 'v' || text[0] == 'V')) text.erase(0, 1);
    const std::vector<std::string> parts = split(text, '.');
    if (parts.size() != 3) return std::nullopt;
    std::array<int, 3> numbers{};
    for (size_t i = 0; i < 3; i++) {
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

State load(const fs::path& home) {
    State state;
    std::error_code failure;
    if (home.empty() || !fs::exists(cache_path(home), failure)) return state;
    try {
        const json value = json::parse(read_file(cache_path(home)), nullptr, false);
        if (!value.is_object()) return state;
        if (value.contains("enabled") && value["enabled"].is_boolean()) state.enabled = value["enabled"].get<bool>();
        if (value.contains("checkedAt") && value["checkedAt"].is_string()) state.checked_at = from_iso(value["checkedAt"].get<std::string>());
        state.latest = value.value("latest", "");
        state.url = value.value("url", "");
        state.dismissed = value.value("dismissed", "");
    } catch (const std::exception&) {
        // A damaged cache is the same as none.
    }
    return state;
}

void save(const State& state, const fs::path& home) {
    json value = {{"enabled", state.enabled}};
    if (state.checked_at != 0) value["checkedAt"] = iso(state.checked_at);
    if (!state.latest.empty()) value["latest"] = state.latest;
    if (!state.url.empty()) value["url"] = state.url;
    if (!state.dismissed.empty()) value["dismissed"] = state.dismissed;
    fs::create_directories(home);
    write_file_atomic(cache_path(home), value.dump(2));
}

void set_enabled(bool on, const fs::path& home) {
    State state = load(home);
    state.enabled = on;
    save(state, home);
}

void dismiss(const std::string& version, const fs::path& home) {
    State state = load(home);
    state.dismissed = version;
    save(state, home);
}

bool due(const State& state, std::time_t now) { return state.enabled && (state.checked_at == 0 || now - state.checked_at >= kInterval || now < state.checked_at); }

std::optional<std::pair<std::string, std::string>> read_release(const std::string& body) {
    const json value = json::parse(body, nullptr, false);
    if (!value.is_object() || !value.contains("tag_name") || !value["tag_name"].is_string()) return std::nullopt;
    std::string tag = trim(value["tag_name"].get<std::string>());
    if (!parse(tag)) return std::nullopt;
    if (tag[0] == 'v' || tag[0] == 'V') tag.erase(0, 1);
    std::string url = value.contains("html_url") && value["html_url"].is_string() ? value["html_url"].get<std::string>() : "";
    // Only a page on GitHub is ever opened from the notice.
    if (!starts_with(url, "https://github.com/")) url = "https://github.com/afj176/mason-agent/releases/latest";
    return std::make_pair(tag, url);
}

std::string fetch() {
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
    const CURLcode result = curl_easy_perform(curl);
    long status = 0;
    curl_easy_getinfo(curl, CURLINFO_RESPONSE_CODE, &status);
    curl_slist_free_all(headers);
    curl_easy_cleanup(curl);
    if (result != CURLE_OK) throw Error(error[0] ? error : curl_easy_strerror(result));
    if (status != 200) throw Error("GitHub answered " + std::to_string(status) + ".");
    return body;
}

State check(const fs::path& home, bool force, std::time_t now, const std::function<std::string()>& get, std::string* problem) {
    State state = load(home);
    if (!state.enabled || (!force && !due(state, now))) return state;
    // The attempt is recorded either way, so a failing network is not asked again until tomorrow.
    state.checked_at = now;
    try {
        const std::string body = get ? get() : fetch();
        const auto release = read_release(body);
        if (!release) throw Error("GitHub's answer had no release number.");
        state.latest = release->first;
        state.url = release->second;
    } catch (const std::exception& error) {
        if (problem) *problem = error.what();
    }
    try {
        // The setting may have changed while GitHub was asked: only what the check learned is written over it.
        State fresh = load(home);
        fresh.checked_at = state.checked_at;
        fresh.latest = state.latest;
        fresh.url = state.url;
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
    if (!word.empty()) return "/update        Check for a newer Mason release now\n/update on     Check once a day (the default)\n/update off    Never check";
    if (!load(home).enabled) return "Update checks are off. /update on switches them back on.";
    std::string problem;
    const State state = check(home, true, std::time(nullptr), get, &problem);
    if (!problem.empty()) return "Mason could not reach GitHub: " + problem;
    if (const std::string version = notice(state, false); !version.empty()) return "Mason " + version + " is available: " + state.url;
    return "Mason " + current() + " is the latest release.";
}

}  // namespace mason::updates
