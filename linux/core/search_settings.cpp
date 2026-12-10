#include "search_settings.hpp"

#include <algorithm>

#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

namespace mason::search_settings {

namespace {

fs::path choice_path(const fs::path& home) { return home / "web-search.json"; }

json read_keys(const fs::path& home) {
    std::error_code failure;
    const fs::path file = keys_path(home);
    if (!fs::is_regular_file(file, failure)) return json::object();
    try {
        const json saved = json::parse(read_file(file), nullptr, false);
        return saved.is_object() ? saved : json::object();
    } catch (const std::exception&) {
        return json::object();
    }
}

void write_keys(const fs::path& home, const json& keys) {
    const fs::path file = keys_path(home);
    if (file.has_parent_path()) fs::create_directories(file.parent_path());
    const std::string text = keys.dump(1);
    // Created 0600 from the start, as MCP sign-ins: a key is never readable by others, not even for a moment.
    const fs::path temporary = file.string() + "." + new_id().substr(0, 8) + ".tmp";
    const int fd = ::open(temporary.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    if (fd < 0) throw Error("The key could not be saved.");
    const ssize_t written = ::write(fd, text.data(), text.size());
    ::close(fd);
    std::error_code failure;
    if (written != static_cast<ssize_t>(text.size())) {
        fs::remove(temporary, failure);
        throw Error("The key could not be saved.");
    }
    fs::rename(temporary, file, failure);
    if (failure) {
        std::error_code ignored;
        fs::remove(temporary, ignored);
        throw Error("The key could not be saved.");
    }
    ::chmod(file.c_str(), 0600);
}

}  // namespace

const std::vector<std::string>& providers() {
    static const std::vector<std::string> list = {kDuckDuckGo, kSearxng, kBrave, kTavily};
    return list;
}

bool known(const std::string& provider) {
    const auto& list = providers();
    return std::find(list.begin(), list.end(), provider) != list.end();
}

std::string name(const std::string& provider) {
    if (provider == kSearxng) return "SearXNG";
    if (provider == kBrave) return "Brave Search";
    if (provider == kTavily) return "Tavily";
    return "DuckDuckGo";
}

std::string note(const std::string& provider) {
    if (provider == kSearxng) return "Free and private: your own metasearch server. Its JSON output must be switched on.";
    if (provider == kBrave) return "Brave's own index. Free monthly credit, then paid per search.";
    if (provider == kTavily) return "Made for AI agents. 1,000 searches a month free, no card.";
    return "Free, no key. Often refuses automated searches.";
}

bool needs_key(const std::string& provider) { return provider == kBrave || provider == kTavily; }

std::string key_link(const std::string& provider) {
    if (provider == kBrave) return "https://brave.com/search/api/";
    if (provider == kTavily) return "https://app.tavily.com/";
    return "";
}

std::string key_link_text(const std::string& provider) { return needs_key(provider) ? "Get a " + name(provider) + " key" : ""; }

Choice load(const fs::path& home) {
    Choice choice;
    std::error_code failure;
    if (!fs::is_regular_file(choice_path(home), failure)) return choice;
    try {
        const json saved = json::parse(read_file(choice_path(home)), nullptr, false);
        if (!saved.is_object()) return choice;
        if (saved.contains("provider") && saved["provider"].is_string() && known(saved["provider"].get<std::string>())) choice.provider = saved["provider"].get<std::string>();
        if (saved.contains("searxng") && saved["searxng"].is_string()) choice.searxng = saved["searxng"].get<std::string>();
    } catch (const std::exception&) {
    }
    return choice;
}

void save(const fs::path& home, const Choice& choice) {
    json saved = {{"provider", known(choice.provider) ? choice.provider : std::string(kDuckDuckGo)}};
    if (!choice.searxng.empty()) saved["searxng"] = choice.searxng;
    write_file_atomic(choice_path(home), saved.dump());
}

fs::path keys_path(const fs::path& home) { return home / "web-search-keys.json"; }

std::string key(const fs::path& home, const std::string& provider) {
    if (!needs_key(provider)) return "";
    const json keys = read_keys(home);
    return keys.contains(provider) && keys[provider].is_string() ? trim(keys[provider].get<std::string>()) : "";
}

void save_key(const fs::path& home, const std::string& provider, const std::string& value) {
    if (!needs_key(provider)) return;
    json keys = read_keys(home);
    const std::string kept = trim(value);
    if (kept.empty()) keys.erase(provider);
    else keys[provider] = kept;
    write_keys(home, keys);
}

void remove_key(const fs::path& home, const std::string& provider) { save_key(home, provider, ""); }

std::optional<std::string> searxng_address(const std::string& typed) {
    std::string text = trim(typed);
    const size_t colon = text.find("://");
    if (colon == std::string::npos) return std::nullopt;
    const std::string scheme = to_lower(text.substr(0, colon));
    if (scheme != "http" && scheme != "https") return std::nullopt;
    if (text.find_first_of("?#") != std::string::npos) return std::nullopt;
    const size_t slash = text.find('/', colon + 3);
    const std::string authority = text.substr(colon + 3, slash == std::string::npos ? std::string::npos : slash - colon - 3);
    if (authority.empty() || authority.find('@') != std::string::npos || authority.find_first_of(" \t") != std::string::npos) return std::nullopt;
    std::string host = authority, port;
    if (host.front() == '[') {
        const size_t close = host.find(']');
        if (close == std::string::npos || close < 2) return std::nullopt;
        if (close + 1 < host.size()) {
            if (host[close + 1] != ':') return std::nullopt;
            port = host.substr(close + 2);
        }
    } else {
        const size_t at = host.rfind(':');
        if (at != std::string::npos) {
            port = host.substr(at + 1);
            host = host.substr(0, at);
        }
        if (host.empty() || host.find(':') != std::string::npos) return std::nullopt;
    }
    if (authority.find(':') != std::string::npos && authority.back() != ']') {
        if (port.empty() || port.size() > 5 || port.find_first_not_of("0123456789") != std::string::npos || std::stoi(port) == 0 || std::stoi(port) > 65535) return std::nullopt;
    }
    std::string path = slash == std::string::npos ? "" : text.substr(slash);
    while (!path.empty() && path.back() == '/') path.pop_back();
    return scheme + "://" + to_lower(authority) + path;
}

std::string summary(const fs::path& home) {
    const Choice choice = load(home);
    const std::string shown = name(choice.provider);
    if (choice.provider == kSearxng) return shown + " · " + (choice.searxng.empty() ? std::string("no address") : choice.searxng);
    if (needs_key(choice.provider)) return shown + " · " + (key(home, choice.provider).empty() ? "no key" : "key saved");
    return shown;
}

}  // namespace mason::search_settings
