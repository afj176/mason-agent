// Telling people when a newer Mason release is out, and installing it when they say so. Once a day at most, Mason asks
// GitHub for the latest release; it sends nothing about the person or their projects. A download is accepted only from
// this project's own release on github.com (or GitHub's download host it redirects to), size-capped and checked
// against the SHA-256 GitHub publishes. The app and the command line share the settings and the cache,
// `update-check.json` in Mason's data folder.
#pragma once
#include "util.hpp"

#include <array>
#include <ctime>

namespace mason::updates {

constexpr const char* kSource = "https://api.github.com/repos/afj176/mason-agent/releases/latest";
constexpr const char* kUserAgent = "MasonAgent-UpdateCheck";
constexpr std::time_t kInterval = 24 * 60 * 60;
constexpr const char* kNote = "Once a day, Mason asks GitHub for the latest release and, while Models is open, Hugging Face for newer versions of your downloaded models. Nothing about you or your projects is sent. App updates are downloaded only from Mason's GitHub releases and checked before they install.";
/// The largest download accepted.
constexpr int64_t kMaxBytes = 512LL * 1024 * 1024;

/// This build's version.
std::string current();
/// x, x.y or x.y.z as numbers (missing parts are 0), with a leading v allowed. Nothing for anything else.
std::optional<std::array<int, 3>> parse(const std::string& version);
/// Whether `latest` is a newer release than `installed`. Anything that does not parse is not newer.
bool newer(const std::string& latest, const std::string& installed);

/// One file of a release.
struct Asset {
    std::string name, url, sha256;
    int64_t size = 0;
};

/// The cache and the settings.
struct State {
    bool enabled = true;
    /// Download a new release on its own, so the card opens on Ready.
    bool automatic = false;
    std::time_t checked_at = 0;
    std::string latest, url;
    /// The first line of the release notes, or empty.
    std::string notes;
    std::vector<Asset> assets;
    std::string dismissed;  ///< The version whose card the user put off with Later.
};
/// Switched off when they can't be read; `problem` says so then, and nothing can be changed (docs/design/review-fixes.md §26).
State load(const fs::path& home);
std::string problem(const fs::path& home);
void save(const State& state, const fs::path& home);
void set_enabled(bool on, const fs::path& home);
void set_automatic(bool on, const fs::path& home);
void dismiss(const std::string& version, const fs::path& home);
/// Whether a check may be made now: switched on, and the last one is a day old.
bool due(const State& state, std::time_t now);

struct Release {
    std::string version, url, notes;
    std::vector<Asset> assets;
};
/// The version, page, first line of the notes and the pinned assets from GitHub's answer, or nothing when it has no
/// release number. Assets not served from this release's own download folder on github.com are left out.
std::optional<Release> parse_release(const std::string& body);
/// The version and the release page only.
std::optional<std::pair<std::string, std::string>> read_release(const std::string& body);
/// Whether a download link is this project's release file: https://github.com/afj176/mason-agent/releases/download/<tag>/<name>.
bool pinned(const std::string& url, const std::string& tag, const std::string& name);
/// The SHA-256 a SHA256SUMS.txt lists for a file, or empty.
std::string sum_for(const std::string& sums, const std::string& name);
/// Asks GitHub for the latest release, with a ten-second limit. Throws Error when it cannot, Cancelled once `cancel` is set.
std::string fetch(const CancelToken& cancel = nullptr);
/// Checks when one is due (or `force`d), saving what it learns and when, and returns the state after. Never throws;
/// `problem`, when given, receives why a check failed. `get` stands in for `fetch` in tests. Once `cancel` is set the
/// check gives up and records nothing, so the next start asks again.
State check(const fs::path& home, bool force, std::time_t now, const std::function<std::string()>& get = nullptr, std::string* problem = nullptr, const CancelToken& cancel = nullptr);
/// The version to tell the user about, or empty: a newer one while checks are on (and, for the app, not dismissed).
std::string notice(const State& state, bool respect_dismissed);

// ---- installing ----

/// How this copy of Mason was installed: the .deb (programs in /usr/bin), the tarball's install.sh (a prefix such as
/// ~/.local with bin/mason-agent), or neither (a build folder), which only opens the release page.
enum class Kind { Deb, Tarball, None };
Kind install_kind(const fs::path& program);
/// The running program, from /proc/self/exe.
fs::path self();
/// What /proc/self/exe says, as a place to start a program from: once an update has put a new file in this one's place,
/// Linux adds " (deleted)" to the path it had.
fs::path program_path(const fs::path& said);
/// The prefix the tarball installed into (the folder above bin), for PREFIX.
fs::path prefix_of(const fs::path& program);
/// The release file for this kind of install: `mason-agent-<v>-linux-amd64.tar.gz` or `mason-agent_<v>_amd64.deb`.
std::string asset_name(Kind kind, const std::string& version);
/// That file among the state's assets, or nothing.
std::optional<Asset> asset_for(const State& state, Kind kind);
/// Where downloads wait until they install.
fs::path download_folder(const fs::path& home);
/// Downloads the file into the downloads folder, checks its size and SHA-256 (GitHub's digest, and SHA256SUMS.txt when
/// the release has one) and returns the verified file. Throws Error with the reason in plain words.
fs::path download(const State& state, const Asset& asset, const fs::path& home, const std::function<void(int64_t, int64_t)>& progress, const CancelToken& cancel);
/// A verified file already downloaded for this version, or empty.
fs::path downloaded(const State& state, Kind kind, const fs::path& home);
/// Removes the downloads of releases that are not newer than `installed` (installed by now, or passed by) from the
/// downloads folder. Only entries named as a version are touched; a link is removed, never followed. Returns how many
/// went. Never throws.
size_t prune(const fs::path& home, const std::string& installed = current());
/// Installs a verified download: the tarball is unpacked in a temporary folder and its install.sh run with PREFIX; the
/// .deb goes through `pkexec apt-get install -y`, or is opened with xdg-open when pkexec is missing. Returns what
/// happened in a sentence, or throws Error.
std::string install(const fs::path& file, Kind kind, const fs::path& program);
/// The program to start after an install: the installed mason-agent (or mason for the command line).
fs::path relaunch_target(Kind kind, const fs::path& program);
/// Starts a program once this one has ended, however long that takes, detached from it. Until then this one holds the
/// name that keeps Mason to one window, and a new one would only hand over to it and leave
/// (docs/design/review-fixes.md §25). After `longest` seconds it starts anyway. Throws Error, and nothing is started
/// later, when the program is not there: then this one had better stay open.
void relaunch_after_exit(const fs::path& program, int longest = 30);
/// Opens a web page or file with xdg-open, detached.
void open(const std::string& target);

/// /update shows the state, /update install installs, /update on and /update off switch checks.
std::string command(const std::string& rest, const fs::path& home, const std::function<std::string()>& get = nullptr);

}  // namespace mason::updates
