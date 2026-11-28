// Telling people when a newer Mason release is out. Once a day at most, Mason asks GitHub for the latest release
// number; it sends nothing about the person or their projects, and never downloads or installs anything. The app and
// the command line share the one setting and the cache, `update-check.json` in Mason's data folder.
#pragma once
#include "util.hpp"

#include <array>
#include <ctime>

namespace mason::updates {

constexpr const char* kSource = "https://api.github.com/repos/afj176/mason-agent/releases/latest";
constexpr const char* kUserAgent = "MasonAgent-UpdateCheck";
constexpr std::time_t kInterval = 24 * 60 * 60;
constexpr const char* kNote = "Once a day, Mason asks GitHub for the latest release number. Nothing about you or your projects is sent.";

/// This build's version.
std::string current();
/// major.minor.patch as numbers, with a leading v allowed. Nothing for anything else.
std::optional<std::array<int, 3>> parse(const std::string& version);
/// Whether `latest` is a newer release than `installed`. Anything that does not parse is not newer.
bool newer(const std::string& latest, const std::string& installed);

/// The cache and the setting.
struct State {
    bool enabled = true;
    std::time_t checked_at = 0;
    std::string latest, url;
    std::string dismissed;  ///< The version whose notice the app's close button hid.
};
State load(const fs::path& home);
void save(const State& state, const fs::path& home);
void set_enabled(bool on, const fs::path& home);
void dismiss(const std::string& version, const fs::path& home);
/// Whether a check may be made now: switched on, and the last one is a day old.
bool due(const State& state, std::time_t now);

/// The version and the release page from GitHub's answer, or nothing when it does not hold them.
std::optional<std::pair<std::string, std::string>> read_release(const std::string& body);
/// Asks GitHub for the latest release, with a ten-second limit. Throws Error when it cannot.
std::string fetch();
/// Checks when one is due (or `force`d), saving what it learns and when, and returns the state after. Never throws;
/// `problem`, when given, receives why a check failed. `get` stands in for `fetch` in tests.
State check(const fs::path& home, bool force, std::time_t now, const std::function<std::string()>& get = nullptr, std::string* problem = nullptr);
/// The version to tell the user about, or empty: a newer one while checks are on (and, for the app, not dismissed).
std::string notice(const State& state, bool respect_dismissed);
/// /update checks now, /update on and /update off switch checks.
std::string command(const std::string& rest, const fs::path& home, const std::function<std::string()>& get = nullptr);

}  // namespace mason::updates
