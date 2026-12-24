#include "own_git.hpp"

#include "programs.hpp"

#include <algorithm>
#include <cerrno>
#include <chrono>
#include <csignal>
#include <cstring>
#include <fcntl.h>
#include <map>
#include <poll.h>
#include <set>
#include <spawn.h>
#include <sys/socket.h>
#include <sys/wait.h>
#include <unistd.h>

extern char** environ;

namespace mason::own_git {

namespace {

const char* const kProbe = "mason.environment";
/// Git's settings for diffs and patches as nobody changed them. Mason reads its own diffs and applies them again, so the
/// user's settings must not give them another form (docs/design/review-fixes.md §24).
const char* const kPlainDiffs[] = {"diff.noprefix=false", "diff.mnemonicPrefix=false", "diff.srcPrefix=a/", "diff.dstPrefix=b/", "diff.context=3", "diff.interHunkContext=0",
                                   "diff.suppressBlankEmpty=false", "diff.relative=false", "diff.orderFile=/dev/null", "apply.ignoreWhitespace=no"};
using Settings = std::vector<std::pair<std::string, std::string>>;

struct Descriptor {
    int value = -1;
    ~Descriptor() { close(); }
    void close() {
        if (value >= 0) ::close(value);
        value = -1;
    }
};

/// Reads what is there now, and closes the pipe at its end.
void drain(Descriptor& from, std::string& to) {
    char buffer[64 * 1024];
    while (from.value >= 0) {
        const ssize_t count = ::read(from.value, buffer, sizeof buffer);
        if (count > 0) to.append(buffer, static_cast<size_t>(count));
        else if (count < 0 && errno == EINTR) continue;
        else if (count < 0 && errno == EAGAIN) return;
        else from.close();
    }
}

std::vector<char*> pointers(const std::vector<std::string>& texts) {
    std::vector<char*> found;
    for (const std::string& text : texts) found.push_back(const_cast<char*>(text.c_str()));
    found.push_back(nullptr);
    return found;
}

/// Git's words can end up in a session or on screen, which hold text only.
std::string as_text(std::string words) {
    if (!is_valid_utf8(words)) {
        for (char& c : words) {
            if (static_cast<unsigned char>(c) >= 0x80) c = '?';
        }
    }
    return words;
}

/// The environment of a call: the caller's, with `settings` after the ones the user's own environment gives Git this
/// way, so they win.
std::vector<std::string> surroundings(const Settings& settings, const Call& call) {
    std::map<std::string, std::string> values;
    for (char** item = environ; item && *item; item++) {
        const std::string entry = *item;
        if (const size_t cut = entry.find('='); cut != std::string::npos) values[entry.substr(0, cut)] = entry.substr(cut + 1);
    }
    for (const char* name : {"GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG_PARAMETERS", "GIT_DIFF_OPTS"}) values.erase(name);
    if (!call.index.empty()) values["GIT_INDEX_FILE"] = call.index;
    size_t count = 0;
    if (const std::string given = values.count("GIT_CONFIG_COUNT") ? values["GIT_CONFIG_COUNT"] : ""; !given.empty() && given.size() < 6 && given.find_first_not_of("0123456789") == std::string::npos) count = std::stoul(given);
    for (const auto& [key, value] : settings) {
        values["GIT_CONFIG_KEY_" + std::to_string(count)] = key;
        values["GIT_CONFIG_VALUE_" + std::to_string(count)] = value;
        count++;
    }
    values["GIT_CONFIG_COUNT"] = std::to_string(count);
    // A clone that left objects behind would fetch a missing one, with the ssh and credential programs its configuration
    // names. A commit's hooks inherit this, and theirs may well fetch.
    if (call.use != Use::Push) values["GIT_NO_LAZY_FETCH"] = "1";
    if (call.use == Use::Look || call.use == Use::Add) values["GIT_ALLOW_PROTOCOL"] = "none";
    std::vector<std::string> found;
    for (const auto& [name, value] : values) found.push_back(name + "=" + value);
    return found;
}

Result start(const std::string& root, const std::vector<std::string>& arguments, const Settings& settings, const Call& call) {
    check_cancel(call.cancel);
    std::vector<std::string> line = {"git", "-C", root, "-c", "core.fsmonitor=", "-c", "maintenance.auto=false", "-c", "gc.auto=0"};
    // A commit's hooks inherit what is set here, so theirs is only what concerns the commit.
    if (call.use != Use::Commit) {
        for (const char* option : {"--no-pager", "--no-optional-locks", "--literal-pathspecs", "-c", "core.hooksPath=/dev/null", "-c", "submodule.recurse=false", "-c", "core.quotepath=false"}) line.push_back(option);
        for (const char* setting : kPlainDiffs) line.insert(line.end(), {"-c", setting});
    }
    line.insert(line.end(), arguments.begin(), arguments.end());
    const std::string program = programs::find("git", root);
    if (program.empty()) throw Error("Git is not installed, or not on PATH.");
    const std::vector<std::string> values = surroundings(settings, call);
    std::vector<char*> argv = pointers(line), environment = pointers(values);

    Descriptor output, output_end, error, error_end, input, input_end;
    int ends[2];
    const auto made = [&](bool ok, Descriptor& mine, Descriptor& theirs, bool reading) {
        if (!ok) throw Error("Git could not start: no pipe.");
        mine.value = ends[reading ? 0 : 1];
        theirs.value = ends[reading ? 1 : 0];
        fcntl(mine.value, F_SETFL, fcntl(mine.value, F_GETFL) | O_NONBLOCK);
    };
    made(pipe2(ends, O_CLOEXEC) == 0, output, output_end, true);
    made(pipe2(ends, O_CLOEXEC) == 0, error, error_end, true);
    // A socket instead of a pipe: writing to a Git that has already ended is then an error, not a signal.
    if (!call.input.empty()) made(socketpair(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0, ends) == 0, input, input_end, false);

    posix_spawn_file_actions_t actions;
    posix_spawn_file_actions_init(&actions);
    if (input_end.value >= 0) posix_spawn_file_actions_adddup2(&actions, input_end.value, 0);
    else posix_spawn_file_actions_addopen(&actions, 0, "/dev/null", O_RDONLY, 0);
    posix_spawn_file_actions_adddup2(&actions, output_end.value, 1);
    posix_spawn_file_actions_adddup2(&actions, error_end.value, 2);
    posix_spawnattr_t attributes;
    posix_spawnattr_init(&attributes);
    // Its own session: a stop reaches Git and everything it started. Signals are as a program expects them.
    sigset_t none, ordinary;
    sigemptyset(&none);
    sigemptyset(&ordinary);
    for (int number : {SIGINT, SIGTERM, SIGHUP, SIGPIPE, SIGQUIT, SIGCHLD}) sigaddset(&ordinary, number);
    posix_spawnattr_setsigmask(&attributes, &none);
    posix_spawnattr_setsigdefault(&attributes, &ordinary);
    posix_spawnattr_setflags(&attributes, static_cast<short>(POSIX_SPAWN_SETSID | POSIX_SPAWN_SETSIGMASK | POSIX_SPAWN_SETSIGDEF));
    pid_t child = -1;
    const int refused = posix_spawn(&child, program.c_str(), &actions, &attributes, argv.data(), environment.data());
    posix_spawn_file_actions_destroy(&actions);
    posix_spawnattr_destroy(&attributes);
    if (refused != 0) throw Error(std::string("Git could not start: ") + std::strerror(refused));
    output_end.close();
    error_end.close();
    input_end.close();

    Result result;
    const auto began = std::chrono::steady_clock::now();
    bool ended = false, stopped = false, late = false;
    int status = 0;
    size_t sent = 0;
    for (int idle = 0; !ended;) {
        pollfd waiting[3];
        nfds_t count = 0;
        if (output.value >= 0) waiting[count++] = {output.value, POLLIN, 0};
        if (error.value >= 0) waiting[count++] = {error.value, POLLIN, 0};
        if (input.value >= 0) waiting[count++] = {input.value, POLLOUT, 0};
        if (count > 0) poll(waiting, count, 50);
        else usleep(static_cast<useconds_t>(std::min(5000, 100 << std::min(idle++, 6))));  // its pipes are closed, so it is about to end
        while (input.value >= 0) {
            const ssize_t written = ::send(input.value, call.input.data() + sent, call.input.size() - sent, MSG_NOSIGNAL);
            if (written < 0 && errno == EINTR) continue;
            if (written < 0 && errno == EAGAIN) break;
            if (written > 0) sent += static_cast<size_t>(written);
            // An error here means Git ended before it had read everything; its exit code and words say why.
            if (written < 0 || sent == call.input.size()) input.close();
        }
        // Asked before the last read: what Git wrote before it ended is in the pipes by then. A program one of its hooks
        // left running can hold them open.
        ended = waitpid(child, &status, WNOHANG) == child;
        drain(output, result.output);
        drain(error, result.error);
        if (ended) break;
        stopped = is_cancelled(call.cancel);
        late = !stopped && std::chrono::duration<double>(std::chrono::steady_clock::now() - began).count() > call.seconds;
        if (stopped || late) break;
    }
    ::kill(-child, SIGKILL);
    if (!ended) waitpid(child, &status, 0);
    if (stopped) throw Cancelled();
    result.code = late ? -1 : WIFEXITED(status) ? WEXITSTATUS(status) : 128 + (WIFSIGNALED(status) ? WTERMSIG(status) : 0);
    result.error = late ? "it did not answer in time." : as_text(std::move(result.error));
    return result;
}

/// What a commit or a push takes from the user's own Git settings, whatever the repository's say: the programs that sign
/// and, for a commit, the hooks. Whether to sign and with which key can be the repository's choice. Where the user set
/// nothing, Git's usual program signs and no hook runs.
struct Own {
    std::vector<std::string> arguments;
    Settings settings;
    bool hooks = false;  ///< The user has hooks of their own.
};

Own own(const std::string& root, const Call& call) {
    // Asked the way the commit runs, without the hooks folder Mason sets for its other calls: that one would answer here.
    const Result said = start(root, {"config", "--show-scope", "--null", "--get-regexp", R"(^(core\.hookspath|gpg\.(.+\.)?(program|defaultkeycommand)|hook\..+\.command)$)"}, {}, {.use = Use::Commit, .seconds = 30, .cancel = call.cancel});
    const std::map<std::string, std::string> usual = {{"gpg.openpgp.program", "gpg"}, {"gpg.x509.program", "gpgsm"}, {"gpg.ssh.program", "ssh-keygen"}};
    std::map<std::string, std::string> mine;
    std::set<std::string> replaced;
    // A Git before 2.26 can't say whose settings these are, so its own programs are used.
    if (said.code != 0 && said.code != 1) {
        for (const auto& [key, program] : usual) replaced.insert(key);
    }
    Own found;
    std::string hooks = "/dev/null";
    const std::vector<std::string> given = said.code == 0 ? split(said.output, '\0') : std::vector<std::string>{};
    for (size_t i = 0; i + 1 < given.size(); i += 2) {
        const bool theirs = given[i] == "local" || given[i] == "worktree";
        const size_t cut = given[i + 1].find('\n');
        std::string key = given[i + 1].substr(0, cut);
        const std::string value = cut == std::string::npos ? "" : given[i + 1].substr(cut + 1);
        if (key == "core.hookspath") {
            // A relative one leads back into the repository.
            if (!theirs) hooks = starts_with(value, "/") || starts_with(value, "~") ? value : "/dev/null";
        } else if (starts_with(key, "hook.")) {
            if (theirs) found.settings.push_back({key.substr(0, key.rfind('.')) + ".enabled", "false"});
            else found.hooks = true;
        } else {
            if (key == "gpg.program") key = "gpg.openpgp.program";  // Git's older name for the same setting
            if (theirs) replaced.insert(key);
            else mine[key] = value;
        }
    }
    if (call.use == Use::Commit) found.arguments = {"-c", "core.hooksPath=" + hooks};
    found.hooks = found.hooks || hooks != "/dev/null";
    for (const std::string& key : replaced) {
        std::string program = usual.count(key) ? usual.at(key) : "";
        if (mine.count(key)) program = mine.at(key);
        found.arguments.insert(found.arguments.end(), {"-c", key + "=" + program});
    }
    return found;
}

}  // namespace

std::vector<std::string> programs(const std::string& root, const CancelToken& cancel) {
    const Result said = start(root, {"config", "--null", "--name-only", "--get-regexp", R"(^(filter|hook|mason)\.)"}, {{kProbe, "1"}}, {.seconds = 30, .cancel = cancel});
    if (said.code != 0 && said.code != 1) throw Error("git config failed: " + trim(said.error));
    std::vector<std::string> names;
    bool heard = false;
    for (const std::string& key : split(said.output, '\0', false)) {
        if (key == kProbe) { heard = true; continue; }
        const size_t first = key.find('.'), last = key.rfind('.');
        if (first == last) continue;
        const std::string name = key.substr(0, last);
        if (std::find(names.begin(), names.end(), name) == names.end()) names.push_back(name);
    }
    // A Git too old to read settings from the environment would run these programs, so it is not asked at all.
    if (!names.empty() && !heard) throw Error("This repository uses Git filters or hooks, and Mason needs Git 2.31 or newer to work with those.");
    return names;
}

Result run(const std::string& root, const std::vector<std::string>& off, const std::vector<std::string>& arguments, const Call& call) {
    const bool shared = call.use == Use::Commit || call.use == Use::Push;
    Own from_user = shared ? own(root, call) : Own{};
    Settings& settings = from_user.settings;
    // The files of a commit went through their filters when they were added, so the commit itself needs none; but the
    // user's own hooks may call Git, and then find theirs as always.
    const bool filters_off = call.use == Use::Look || call.use == Use::Push || (call.use == Use::Commit && !from_user.hooks);
    for (const std::string& name : off) {
        if (starts_with(name, "filter.") && filters_off) settings.insert(settings.end(), {{name + ".clean", ""}, {name + ".smudge", ""}, {name + ".process", ""}, {name + ".required", "false"}});
        if (starts_with(name, "hook.") && call.use != Use::Commit) settings.push_back({name + ".enabled", "false"});
    }
    from_user.arguments.insert(from_user.arguments.end(), arguments.begin(), arguments.end());
    return start(root, from_user.arguments, settings, call);
}

std::string ask(const std::string& root, const std::vector<std::string>& arguments, const Call& call) {
    Result said = run(root, programs(root, call.cancel), arguments, call);
    if (said.code == 0) return std::move(said.output);
    // The words before the command are settings: "-c", "name=value".
    size_t at = 0;
    while (at + 2 < arguments.size() && arguments[at] == "-c") at += 2;
    throw Error("git " + (at < arguments.size() ? arguments[at] : std::string()) + " failed: " + trim(said.error));
}

}  // namespace mason::own_git
