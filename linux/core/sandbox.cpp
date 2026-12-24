#include "sandbox.hpp"

#include "agent.hpp"
#include "programs.hpp"
#include "rx.hpp"
#include "sandbox_worktree.hpp"

#include <algorithm>
#include <cerrno>
#include <cstddef>
#include <cstring>
#include <map>
#include <mutex>

#include <arpa/inet.h>
#include <fcntl.h>
#include <linux/audit.h>
#include <linux/filter.h>
#include <linux/seccomp.h>
#include <net/if.h>
#include <netinet/in.h>
#include <poll.h>
#include <sched.h>
#include <sys/ioctl.h>
#include <sys/prctl.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/un.h>
#include <sys/utsname.h>
#include <sys/wait.h>
#include <termios.h>
#include <unistd.h>

extern char** environ;

namespace mason::sandbox {

long process_limit = 4096;

namespace {

// The project's choices live in its approval rules, next to the hosts it always allows ("network").
constexpr const char* kWrite = "sandbox_write";
constexpr const char* kRead = "sandbox_read";
constexpr const char* kEnv = "sandbox_env";
constexpr const char* kOption = "sandbox_option";
constexpr const char* kHideHome = "block_home_reads";
constexpr const char* kLocalServers = "local_servers";

/// Why a worktree is locked while a command runs.
constexpr const char* kOutOfSight = "Commands in Mason's sandbox don't see this folder.\n";

std::mutex home_lock;
fs::path& home_slot() {
    static fs::path chosen;
    return chosen;
}
fs::path& choices_slot() {
    static fs::path chosen;
    return chosen;
}

bool inside(const std::string& path, const std::string& folder) {
    if (folder.empty()) return false;
    if (folder == "/") return true;
    return path == folder || starts_with(path, folder + "/");
}

std::string normal(const std::string& path) {
    std::string out = fs::path(path).lexically_normal().string();
    while (out.size() > 1 && out.back() == '/') out.pop_back();
    return out;
}

/// Where a path lies in a project: "src/private", "." for the project itself and "" for a path outside it. A path that leads
/// there through a link counts too.
std::string part_of(const std::string& project, const std::string& path) {
    std::error_code failure;
    for (const std::string& place : {path, normal(fs::weakly_canonical(path, failure).string())}) {
        if (place == project) return ".";
        if (inside(place, project)) return place.substr(project.size() + 1);
    }
    return "";
}

/// "~/x" and absolute paths as they are; anything else relative to the project.
std::string expand(const std::string& given, const std::string& home, const std::string& workspace) {
    const std::string value = trim(given);
    if (value == "~") return home;
    if (starts_with(value, "~/")) return normal(home + value.substr(1));
    if (!value.empty() && value[0] == '/') return normal(value);
    return normal(workspace + "/" + value);
}

void add_rule(const fs::path& home, const std::string& workspace, const std::string& tool, const std::string& value) {
    ApprovalRules rules(home, workspace);
    for (const auto& rule : rules.rules()) {
        if (rule.tool == tool && rule.prefix == value) return;
    }
    fs::create_directories(home / "approval-rules");
    rules.add(tool, value);
}

void remove_rule(const fs::path& home, const std::string& workspace, const std::string& tool, const std::string& value) {
    ApprovalRules rules(home, workspace);
    rules.may_change();
    bool found = false;
    for (size_t index = rules.rules().size(); index-- > 0;) {
        if (rules.rules()[index].tool == tool && rules.rules()[index].prefix == value) {
            rules.remove(index);
            found = true;
        }
    }
    if (!found) throw Error("This project has no such sandbox entry: " + value);
}

std::string cache_root(const std::string& home) {
    if (const char* xdg = std::getenv("XDG_CACHE_HOME"); xdg && *xdg && xdg[0] == '/') return normal(xdg);
    return home + "/.cache";
}

/// Folders that are never offered or allowed: writing there would run code or change Mason outside the sandbox later.
bool refused_folder(const std::string& folder, const std::string& home) {
    if (folder.empty() || folder == "/" || folder == home || inside(home, folder)) return true;
    for (const char* never : {".config", ".local", ".local/share", ".local/bin", ".local/state", "bin", ".config/autostart", ".config/systemd", ".config/environment.d", ".var", ".var/app"}) {
        if (folder == home + "/" + never) return true;
    }
    for (const char* never : {".config/autostart", ".config/systemd", ".config/environment.d", ".local/bin", "bin"}) {
        if (inside(folder, home + "/" + never)) return true;
    }
    for (const std::string& secret : secret_paths()) {
        if (inside(folder, home + "/" + secret) || inside(home + "/" + secret, folder)) return true;
    }
    for (const fs::path& data : {data_home(), settings_home()}) {
        const std::string mason = normal(data.string());
        if (inside(folder, mason) || inside(mason, folder)) return true;
    }
    return false;
}

int kernel_at_least(int major, int minor) {
    utsname name{};
    if (uname(&name) != 0) return false;
    int have_major = 0, have_minor = 0;
    std::sscanf(name.release, "%d.%d", &have_major, &have_minor);
    return have_major > major || (have_major == major && have_minor >= minor);
}

/// Runs a program quietly and returns its exit code (or -1), with its output when asked.
int quiet(const std::vector<std::string>& arguments, std::string* output = nullptr) {
    int ends[2];
    if (pipe2(ends, O_CLOEXEC) != 0) return -1;
    std::vector<char*> argv;
    for (const std::string& argument : arguments) argv.push_back(const_cast<char*>(argument.c_str()));
    argv.push_back(nullptr);
    const pid_t child = fork();
    if (child == 0) {
        const int null = open("/dev/null", O_RDWR);
        dup2(null, 0); dup2(ends[1], 1); dup2(output ? ends[1] : null, 2);
        execv(argv[0], argv.data());
        _exit(127);
    }
    close(ends[1]);
    char buffer[4096];
    ssize_t count;
    while ((count = read(ends[0], buffer, sizeof buffer)) > 0) {
        if (output && output->size() < 65536) output->append(buffer, static_cast<size_t>(count));
    }
    close(ends[0]);
    int status = 0;
    if (child < 0 || waitpid(child, &status, 0) < 0) return -1;
    return WIFEXITED(status) ? WEXITSTATUS(status) : -1;
}

}  // namespace

// ---- project settings ----

const fs::path& settings_home() {
    std::lock_guard<std::mutex> guard(home_lock);
    if (home_slot().empty()) home_slot() = data_home();
    return home_slot();
}

void use_home(const fs::path& home, const fs::path& choices) {
    std::lock_guard<std::mutex> guard(home_lock);
    home_slot() = home;
    choices_slot() = choices;
}

namespace {
fs::path choices_home() {
    const fs::path& home = settings_home();
    std::lock_guard<std::mutex> guard(home_lock);
    return choices_slot().empty() ? home : choices_slot();
}
}  // namespace

ProjectSettings load(const fs::path& home, const std::string& workspace) {
    ProjectSettings settings;
    if (workspace.empty()) return settings;
    const ApprovalRules rules(home, workspace);
    settings.problem = rules.problem();
    for (const auto& rule : rules.rules()) {
        if (rule.tool == kWrite) settings.writable.push_back(rule.prefix);
        else if (rule.tool == kRead) settings.deny_read.push_back(rule.prefix);
        else if (rule.tool == kEnv) settings.env_pass.push_back(rule.prefix);
        else if (rule.tool == kOption && rule.prefix == kHideHome) settings.hide_home = true;
        else if (rule.tool == kOption && rule.prefix == kLocalServers) settings.local_servers = true;
    }
    return settings;
}

void allow_write(const fs::path& home, const std::string& workspace, const std::string& folder) {
    ApprovalRules(home, workspace).may_change();
    const std::string user_home = normal(home_dir());
    const std::string path = expand(folder, user_home, workspace);
    if (refused_folder(path, user_home)) throw Error(path + " cannot be made writable for sandboxed commands: it is the home folder, the root, Mason's own data or a folder that runs code later.");
    std::error_code failure;
    fs::create_directories(path, failure);
    if (!fs::is_directory(path, failure)) throw Error(path + " is not a folder Mason can create.");
    add_rule(home, workspace, kWrite, path);
}

void forget_write(const fs::path& home, const std::string& workspace, const std::string& folder) {
    remove_rule(home, workspace, kWrite, expand(folder, normal(home_dir()), workspace));
}

void deny_read(const fs::path& home, const std::string& workspace, const std::string& path) {
    const std::string value = trim(path);
    if (value.empty() || value.size() > 400) throw Error("Give a path: ~/folder, /absolute/path or one in the project.");
    add_rule(home, workspace, kRead, value);
}

void forget_deny_read(const fs::path& home, const std::string& workspace, const std::string& path) { remove_rule(home, workspace, kRead, trim(path)); }

void pass_env(const fs::path& home, const std::string& workspace, const std::string& name) {
    static const rx::regex valid("[A-Za-z_][A-Za-z0-9_]{0,127}");
    const std::string value = trim(name);
    if (!rx::regex_match(value, valid)) throw Error("Give a variable name such as NPM_TOKEN.");
    add_rule(home, workspace, kEnv, value);
}

void forget_env(const fs::path& home, const std::string& workspace, const std::string& name) { remove_rule(home, workspace, kEnv, trim(name)); }

void set_hide_home(const fs::path& home, const std::string& workspace, bool on) {
    ApprovalRules(home, workspace).may_change();
    if (on) add_rule(home, workspace, kOption, kHideHome);
    else if (load(home, workspace).hide_home) remove_rule(home, workspace, kOption, kHideHome);
}

void set_local_servers(const fs::path& home, const std::string& workspace, bool on) {
    ApprovalRules(home, workspace).may_change();
    if (on) add_rule(home, workspace, kOption, kLocalServers);
    else if (load(home, workspace).local_servers) remove_rule(home, workspace, kOption, kLocalServers);
}

std::vector<saved_rules::Rule> rules_in_copy(std::vector<saved_rules::Rule> rules, const std::string& project, const std::string& copy) {
    const std::string home = normal(home_dir());
    std::set<std::string> hidden;
    for (saved_rules::Rule& rule : rules) {
        if (rule.tool != kWrite && rule.tool != kRead) continue;
        const std::string path = expand(rule.prefix, home, project), part = part_of(project, path);
        const std::string there = part.empty() ? path : normal(copy + "/" + part);
        if (rule.tool == kWrite) rule.prefix = there;
        else hidden.insert({path, there});
    }
    // One written from the project names the same place in the copy already.
    for (const saved_rules::Rule& rule : rules) {
        if (rule.tool == kRead) hidden.erase(expand(rule.prefix, home, copy));
    }
    for (const std::string& path : hidden) rules.push_back({kRead, path});
    return rules;
}

std::string command(const std::string& rest, const fs::path& home, const std::string& workspace) {
    const std::string text = trim(rest);
    const size_t space = text.find(' ');
    const std::string verb = to_lower(text.substr(0, space));
    const std::string value = space == std::string::npos ? "" : trim(text.substr(space + 1));
    auto on_off = [&](const std::string& word) {
        const std::string lowered = to_lower(word);
        if (lowered != "on" && lowered != "off") throw Error("Use on or off.");
        return lowered == "on";
    };
    if (verb == "write" && !value.empty()) allow_write(home, workspace, value);
    else if (verb == "unwrite" && !value.empty()) forget_write(home, workspace, value);
    else if (verb == "hide" && !value.empty()) deny_read(home, workspace, value);
    else if (verb == "unhide" && !value.empty()) forget_deny_read(home, workspace, value);
    else if (verb == "pass" && !value.empty()) pass_env(home, workspace, value);
    else if (verb == "unpass" && !value.empty()) forget_env(home, workspace, value);
    else if (verb == "home-reads") set_hide_home(home, workspace, !on_off(value));
    else if (verb == "local-servers") set_local_servers(home, workspace, on_off(value));
    else if (!verb.empty()) {
        return "/sandbox                          This project's sandbox: writable folders, hidden paths, variables, options\n"
               "/sandbox write FOLDER             Let sandboxed commands write FOLDER (never the home folder or /)\n"
               "/sandbox unwrite FOLDER           Remove a writable folder\n"
               "/sandbox hide PATH                Hide a path from sandboxed commands (~/x, /x or a project path)\n"
               "/sandbox unhide PATH              Remove a hidden path\n"
               "/sandbox pass NAME                Pass a variable through although its name looks secret\n"
               "/sandbox unpass NAME              Stop passing it through\n"
               "/sandbox home-reads on|off        off: Block reading outside the project (the home folder is hidden)\n"
               "/sandbox local-servers on|off     on: a server one command starts is reachable by later commands and the browser";
    }
    const ProjectSettings settings = load(home, workspace);
    const std::string user_home = normal(home_dir());
    std::string said = "Sandboxed commands write the project, " + cache_root(user_home) + " and a private /tmp";
    said += settings.writable.empty() ? "." : ", and:";
    for (const std::string& folder : settings.writable) said += "\n  write  " + folder;
    said += "\nHidden: credential folders, Mason's data" + std::string(settings.deny_read.empty() ? "." : ", and:");
    for (const std::string& path : settings.deny_read) said += "\n  hide   " + path;
    if (!settings.env_pass.empty()) said += "\nVariables passed through: " + join(settings.env_pass, ", ");
    said += std::string("\nBlock reading outside the project: ") + (settings.hide_home ? "on" : "off");
    said += std::string("\nLocal servers: ") + (settings.local_servers ? "on" : "off");
    if (settings.local_servers) {
        const std::vector<int> ports = forwarded_ports(workspace);
        if (!ports.empty()) {
            std::vector<std::string> listed;
            for (int port : ports) listed.push_back("http://127.0.0.1:" + std::to_string(port));
            said += " (" + join(listed, ", ") + ")";
        }
    }
    if (!settings.problem.empty()) said += "\n" + settings.problem;
    return said;
}

// ---- categories ----

const std::vector<std::string>& protected_paths() {
    static const std::vector<std::string> list = {".git/hooks", ".git/config", ".mason", ".claude", ".agents", ".vscode", ".idea", ".envrc"};
    return list;
}

const std::vector<std::string>& secret_paths() {
    // SSH, cloud, GPG, Docker, Kubernetes, gh, netrc, git credentials, package-registry tokens, browser profiles, keyrings.
    static const std::vector<std::string> list = {
        ".ssh", ".aws", ".azure", ".config/gcloud", ".oci", ".gnupg", ".docker", ".kube", ".config/gh", ".config/hub", ".netrc", ".git-credentials", ".config/git/credentials",
        ".npmrc", ".yarnrc", ".yarnrc.yml", ".pypirc", ".config/pip/pip.conf", ".cargo/credentials", ".cargo/credentials.toml", ".gem/credentials", ".nuget/NuGet/NuGet.Config",
        ".m2/settings.xml", ".gradle/gradle.properties", ".composer/auth.json", ".terraform.d/credentials.tfrc.json", ".config/op", ".password-store", ".local/share/keyrings",
        ".mozilla", ".config/google-chrome", ".config/chromium", ".config/BraveSoftware", ".config/microsoft-edge", ".config/vivaldi", ".config/opera", ".pki"};
    return list;
}

bool secret_name(const std::string& name) {
    static const char* const agent_sockets[] = {"SSH_AUTH_SOCK", "GPG_AGENT_INFO", "DBUS_SESSION_BUS_ADDRESS"};
    for (const char* socket : agent_sockets) {
        if (name == socket) return true;
    }
    // Git reads COUNT pairs of KEY_n and VALUE_n. Without the keys, which go by name, every Git command fails, and the
    // values may hold a secret.
    if (name == "GIT_CONFIG_COUNT" || starts_with(name, "GIT_CONFIG_VALUE_")) return true;
    // By name part, split on "_": GITHUB_TOKEN and AWS_SECRET_ACCESS_KEY go, GIT_AUTHOR_NAME and KEYBOARD stay.
    static const std::set<std::string> words = {"KEY", "APIKEY", "SECRET", "TOKEN", "PASSWORD", "PASSWD", "PASS", "CREDENTIAL", "CREDENTIALS", "AUTH", "SESSION"};
    for (std::string part : split(name, '_', false)) {
        for (char& c : part) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
        if (words.count(part)) return true;
    }
    return false;
}

std::vector<std::pair<std::string, std::string>> environment(const std::vector<std::string>& variables, const std::vector<std::string>& pass) {
    std::vector<std::pair<std::string, std::string>> kept;
    for (const std::string& entry : variables) {
        const size_t equals = entry.find('=');
        if (equals == std::string::npos || equals == 0) continue;
        const std::string name = entry.substr(0, equals);
        const bool passed = std::find(pass.begin(), pass.end(), name) != pass.end();
        // The runtime folder is hidden, and the proxy and temp folder are the sandbox's own.
        if (name == "XDG_RUNTIME_DIR" || name == "TMPDIR" || to_lower(name).find("_proxy") != std::string::npos) continue;
        if (secret_name(name) && !passed) continue;
        kept.emplace_back(name, entry.substr(equals + 1));
    }
    return kept;
}

// ---- the policy and its arguments ----

Policy policy_for(const std::string& workspace, const std::string& project) {
    Policy policy;
    policy.workspace = normal(workspace);
    if (!project.empty() && normal(project) != policy.workspace) policy.copied_from = normal(project);
    policy.home = normal(home_dir());
    policy.cache = cache_root(policy.home);
    policy.data_folder = normal(data_home().string());
    policy.project = load(choices_home(), project.empty() ? workspace : project);
    // A folder of the project that was made writable is the copy's own here, and all of the copy is writable.
    if (!policy.copied_from.empty()) std::erase_if(policy.project.writable, [&](const std::string& folder) { return !part_of(policy.copied_from, folder).empty(); });
    std::error_code ignored;
    policy.executable = fs::read_symlink("/proc/self/exe", ignored).string();
    policy.process_limit = process_limit;
    std::vector<std::string> variables;
    for (char** entry = environ; entry && *entry; entry++) variables.emplace_back(*entry);
    policy.env = environment(variables, policy.project.env_pass);
    // What a command doesn't see outside the project, as the arguments below have it.
    std::vector<std::string> unseen = {policy.data_folder, normal(settings_home().string()), "/tmp", "/var/tmp", "/run"};
    if (policy.project.hide_home) unseen.push_back(policy.home);
    for (const std::string& given : policy.project.deny_read) unseen.push_back(expand(given, policy.home, policy.copied_from.empty() ? policy.workspace : policy.copied_from));
    policy.git = git_files(policy.workspace, policy.project.writable, unseen);
    return policy;
}

std::vector<std::string> arguments(const Policy& policy) {
    std::error_code failure;
    auto is_dir = [&](const std::string& path) { return fs::is_directory(path, failure); };
    auto exists_plain = [&](const std::string& path) {
        // A protected path that is a link is left alone: binding over it would follow the link.
        const fs::file_status status = fs::symlink_status(path, failure);
        return fs::exists(status) && !fs::is_symlink(status);
    };
    std::vector<std::string> args = {"--ro-bind", "/", "/", "--dev", "/dev", "--proc", "/proc", "--tmpfs", "/tmp", "--tmpfs", "/var/tmp"};
    // §6 host sockets: /run (and /var/run when it is its own folder) is empty, with only the resolver's folder back.
    args.insert(args.end(), {"--tmpfs", "/run"});
    if (is_dir("/var/run") && !fs::is_symlink("/var/run", failure)) args.insert(args.end(), {"--tmpfs", "/var/run"});
    const std::string resolver = fs::canonical("/etc/resolv.conf", failure).string();
    if (!failure && starts_with(resolver, "/run/")) {
        const std::string folder = fs::path(resolver).parent_path().string();
        args.insert(args.end(), {"--ro-bind", folder, folder});
    }
    failure.clear();
    const std::string& home = policy.home;
    const bool home_usable = !home.empty() && home != "/" && is_dir(home);
    // §4 Block reading outside the project hides the whole home folder; otherwise §2 gives it a throwaway layer when it can.
    if (home_usable && policy.project.hide_home) {
        args.insert(args.end(), {"--tmpfs", home});
    } else if (home_usable && !policy.overlay_upper.empty()) {
        args.insert(args.end(), {"--overlay-src", home, "--overlay", policy.overlay_upper, policy.overlay_work, home});
    }
    // §1 where commands write: the project, the cache root and the project's own writable folders. They come before
    // every mask below, because bwrap applies mounts in order: a writable root bound later would show a hidden path
    // inside it again (Mason's data folder under $XDG_CACHE_HOME, a secret inside an allowed folder).
    args.insert(args.end(), {"--bind", policy.workspace, policy.workspace});
    auto real = [&](const std::string& path) {
        const fs::path resolved = fs::weakly_canonical(path, failure);
        const std::string out = failure ? path : normal(resolved.string());
        failure.clear();
        return out;
    };
    if (!policy.cache.empty() && policy.cache != "/" && !inside(home, policy.cache) && !inside(home, real(policy.cache))) {
        fs::create_directories(policy.cache, failure);
        if (is_dir(policy.cache)) args.insert(args.end(), {"--bind", policy.cache, policy.cache});
    }
    for (const std::string& folder : policy.project.writable) {
        if (is_dir(folder) && !refused_folder(folder, home) && !refused_folder(real(folder), home)) args.insert(args.end(), {"--bind", folder, folder});
    }
    // Git data the project keeps in one of those folders. Whatever is hidden below stays hidden.
    const auto add = [&](const std::vector<std::string>& mounts) { args.insert(args.end(), mounts.begin(), mounts.end()); };
    add(git_mounts(policy.git, policy.workspace, false));
    // §4 credentials and Mason's own data, by the name given and by the real path a link leads to.
    auto mask_one = [&](const std::string& target) {
        if (is_dir(target)) args.insert(args.end(), {"--tmpfs", target});
        else if (fs::exists(target, failure)) args.insert(args.end(), {"--ro-bind", "/dev/null", target});
        failure.clear();
    };
    auto mask = [&](const std::string& target) {
        // Bubblewrap mounts on the resolved object. Mounting twice through a directory link can
        // fail on WSL, where the destination lives on a separate filesystem.
        const std::string resolved = real(target);
        if (resolved != target && !inside(resolved, policy.workspace) && !inside(policy.workspace, resolved)) {
            mask_one(resolved);
        } else {
            mask_one(target);
        }
    };
    if (home_usable && !policy.project.hide_home) {
        for (const std::string& secret : secret_paths()) {
            const std::string target = home + "/" + secret;
            if (inside(target, policy.workspace) || inside(policy.workspace, target)) continue;
            mask(target);
        }
    }
    std::vector<std::string> data = {policy.data_folder};
    const std::string settings = normal(settings_home().string());
    if (settings != policy.data_folder) data.push_back(settings);
    for (const std::string& folder : data) {
        if (folder.empty() || inside(folder, policy.workspace)) continue;
        // Under the private /tmp or a hidden home it is already out of sight, unless a writable root brought it back.
        const bool unseen = folder == "/tmp" || ((starts_with(folder, "/tmp/") || (policy.project.hide_home && inside(folder, home))) &&
                                                 !inside(folder, policy.cache) && std::none_of(policy.project.writable.begin(), policy.project.writable.end(), [&](const std::string& root) { return inside(folder, root); }));
        if (unseen) continue;
        if (!inside(real(policy.workspace), real(folder))) {
            mask(folder);
            continue;
        }
        // The copy a background or scheduled run works in is kept in Mason's data folder: hide the folder, then show
        // this one copy in it again.
        mask_one(real(folder));
        args.insert(args.end(), {"--bind", policy.workspace, policy.workspace});
    }
    add(worktree_mounts(policy.workspace));
    add(git_mounts(policy.git, policy.workspace, true));
    // §3 protected paths in the project are read-only (something stands in for a missing one during the run). Git's own are
    // among its files.
    for (const std::string& name : protected_paths()) {
        const std::string target = policy.workspace + "/" + name;
        if (!starts_with(name, ".git/") && exists_plain(target)) args.insert(args.end(), {"--ro-bind", target, target});
    }
    // §4 the project's own hidden paths, after the binds so they win inside the project too. A copy holds the same files,
    // so there they are hidden at both places.
    for (const std::string& given : policy.project.deny_read) {
        const std::string path = expand(given, home, policy.copied_from.empty() ? policy.workspace : policy.copied_from);
        mask(path);
        if (policy.copied_from.empty()) continue;
        if (const std::string part = part_of(policy.copied_from, path); !part.empty()) mask(normal(policy.workspace + "/" + part));
    }
    // The relay's folder comes after the private /tmp, so it shows through when it lives there.
    if (!policy.relay_folder.empty()) args.insert(args.end(), {"--ro-bind", policy.relay_folder, policy.relay_folder});
    // This program starts the command inside; it stays visible when the home folder is hidden.
    if (!policy.executable.empty() && fs::exists(policy.executable, failure) &&
        (policy.project.hide_home || inside(policy.executable, policy.data_folder) ||
         starts_with(policy.executable, "/tmp/") || starts_with(policy.executable, "/var/tmp/"))) {
        args.insert(args.end(), {"--ro-bind", policy.executable, policy.executable});
    }
    args.insert(args.end(), {"--unshare-ipc", "--unshare-pid", "--unshare-uts", "--unshare-cgroup-try"});
    if (!policy.shared_network) args.push_back("--unshare-net");
    args.insert(args.end(), {"--die-with-parent", "--new-session", "--cap-drop", "ALL", "--clearenv"});
    for (const auto& [name, value] : policy.env) args.insert(args.end(), {"--setenv", name, value});
    if (!policy.stand_ins.empty()) {
        for (const auto& [name, value] : ignore_variables(policy.git, policy.env)) args.insert(args.end(), {"--setenv", name, value});
    }
    args.insert(args.end(), {"--setenv", "TMPDIR", "/tmp"});
    // §7 every program reaches the internet through the relay; this computer's own servers are reached directly.
    if (!policy.relay_socket.empty()) {
        const std::string proxy = "http://127.0.0.1:3128";
        for (const char* name : {"HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy", "npm_config_proxy", "npm_config_https_proxy", "YARN_HTTP_PROXY", "YARN_HTTPS_PROXY"}) {
            args.insert(args.end(), {"--setenv", name, proxy});
        }
        for (const char* name : {"NO_PROXY", "no_proxy"}) args.insert(args.end(), {"--setenv", name, "localhost,127.0.0.1,::1"});
    }
    args.insert(args.end(), {"--chdir", policy.workspace});
    return args;
}

std::vector<std::string> inner_command(const Policy& policy, const std::string& shell, const std::string& command) {
    std::vector<std::string> inner = {policy.executable, "sandbox-exec", "--nproc", std::to_string(policy.process_limit)};
    if (!policy.relay_socket.empty() && !policy.shared_network) inner.insert(inner.end(), {"--relay", policy.relay_socket, "3128"});
    if (!policy.git.own.empty()) {
        for (const std::string& folder : policy.stand_ins) inner.insert(inner.end(), {"--ignore", folder});
    }
    inner.insert(inner.end(), {"--", shell, "-c", command});
    return inner;
}

// ---- §2 what was refused ----

bool overlay_supported() {
    static const bool supported = [] {
        if (!kernel_at_least(5, 11)) return false;
        const std::string tool = programs::find("bwrap");
        std::string help;
        if (tool.empty() || quiet({tool, "--help"}, &help) < 0 || help.find("--overlay-src") == std::string::npos) return false;
        const fs::path base = fs::temp_directory_path() / ("mason-overlay-check-" + new_id().substr(0, 10));
        std::error_code ignored;
        fs::create_directories(base / "lower", ignored);
        fs::create_directories(base / "upper", ignored);
        fs::create_directories(base / "work", ignored);
        const int code = quiet({tool, "--ro-bind", "/", "/", "--overlay-src", (base / "lower").string(), "--overlay", (base / "upper").string(), (base / "work").string(), (base / "lower").string(),
                                "--die-with-parent", "/bin/sh", "-c", "echo x > " + (base / "lower" / "probe").string()});
        const bool landed = fs::exists(base / "upper" / "probe", ignored) && !fs::exists(base / "lower" / "probe", ignored);
        // The kernel's work folder can be unreadable to its owner; open it up before removing the check's folders.
        for (auto it = fs::recursive_directory_iterator(base / "work", fs::directory_options::skip_permission_denied, ignored); it != fs::recursive_directory_iterator(); it.increment(ignored)) {
            ::chmod(it->path().c_str(), 0700);
        }
        ::chmod((base / "work" / "work").c_str(), 0700);
        fs::remove_all(base, ignored);
        return code == 0 && landed;
    }();
    return supported;
}

std::vector<std::string> overlay_writes(const fs::path& upper, const std::string& home) {
    std::vector<std::string> found;
    std::error_code failure;
    for (auto it = fs::recursive_directory_iterator(upper, fs::directory_options::skip_permission_denied, failure); it != fs::recursive_directory_iterator() && found.size() < 200; it.increment(failure)) {
        if (failure) break;
        const fs::file_status status = it->symlink_status(failure);
        const bool folder = fs::is_directory(status);
        if (folder && !fs::is_empty(it->path(), failure)) continue;
        found.push_back(normal(home + "/" + fs::relative(it->path(), upper, failure).string()));
    }
    std::sort(found.begin(), found.end());
    return found;
}

std::vector<std::string> refused_paths(const std::string& output, const Policy& policy) {
    static const rx::regex absolute(R"((?:^|[\s'"`(:=])((?:/|~/)[^\s'"`):,]+))");
    const std::optional<Worktree> worktree = worktree_of(policy.workspace);
    std::vector<std::string> found;
    for (const std::string& line : split(output, '\n')) {
        if (!contains_ci(line, "Read-only file system") && !contains_ci(line, "Permission denied") && !contains_ci(line, "EROFS") && !contains_ci(line, "EACCES") &&
            !contains_ci(line, "Operation not permitted")) {
            continue;
        }
        // GNU tools quote filenames with typographic single quotes under UTF-8 locales.
        const auto normalized = replace_all(replace_all(line, "\xe2\x80\x98", "'"), "\xe2\x80\x99", "'");
        for (rx::sregex_iterator it(normalized.begin(), normalized.end(), absolute), end; it != end; ++it) {
            std::string path = (*it)[1].str();
            while (!path.empty() && (path.back() == '.' || path.back() == ';')) path.pop_back();
            path = expand(path, policy.home, policy.workspace);
            bool allowed = inside(path, policy.workspace) || inside(path, policy.cache) || inside(path, "/tmp") || inside(path, "/proc") || inside(path, "/dev") || inside(path, "/sys") || inside(path, "/var/tmp");
            for (const std::string& folder : policy.project.writable) allowed = allowed || inside(path, folder);
            // A worktree's Git data belongs to the project, like the .git of a project itself.
            if (worktree) allowed = allowed || inside(path, worktree->shared);
            if (!allowed && std::find(found.begin(), found.end(), path) == found.end()) found.push_back(path);
        }
    }
    return found;
}

std::string folder_to_allow(const std::string& given, const std::string& home_given) {
    const std::string path = normal(given), home = normal(home_given);
    if (path.empty() || path[0] != '/') return "";
    std::error_code failure;
    std::string candidate;
    if (inside(path, home) && path != home) {
        const std::vector<std::string> parts = split(path.substr(home.size() + 1), '/', false);
        static const std::set<std::string> containers = {".local", ".local/share", ".local/state", ".local/lib", ".config", ".var", ".var/app"};
        size_t depth = 1;
        std::string relative = parts[0];
        while (depth < parts.size() && containers.count(relative)) relative += "/" + parts[depth++];
        candidate = home + "/" + relative;
        // A file directly in the home folder (or one of its containers) has no folder of its own to offer.
        if (fs::is_regular_file(candidate, failure) || (fs::exists(candidate, failure) && !fs::is_directory(candidate, failure))) return "";
        if (candidate == path && containers.count(relative)) return "";
    } else {
        candidate = path;
        while (!candidate.empty() && candidate != "/" && !fs::is_directory(candidate, failure)) candidate = fs::path(candidate).parent_path().string();
        if (std::count(candidate.begin(), candidate.end(), '/') < 2 || ::access(candidate.c_str(), W_OK) != 0) return "";
    }
    if (refused_folder(candidate, home)) return "";
    return candidate;
}

// ---- §3 what stands in for missing paths ----

std::vector<StandIn> stand_ins_for(const Policy& policy) {
    std::vector<StandIn> wanted;
    // Git's own files come with the repository they belong to. An empty .envrc would get into commits, and direnv runs
    // none that the user has not allowed.
    for (const std::string& name : protected_paths()) {
        if (name != ".envrc" && !starts_with(name, ".git/")) wanted.push_back({policy.workspace + "/" + name});
    }
    // Git reads settings from there in a worktree when the project turns that on, and settings can start programs.
    if (const std::optional<Worktree> tree = worktree_of(policy.workspace)) wanted.push_back({tree->own + "/config.worktree", false});
    for (const std::string& file : policy.git.files) {
        const std::string name = fs::path(file).filename().string();
        // Git reads a commondir that is there, and "./" is the folder it is in: the place it would use without one. Not
        // ".": libgit2, which cargo and other tools read a repository with, takes that for a name without a folder. What is
        // in "locked" is the reason Git gives.
        wanted.push_back({file, name == "hooks" || name == ".git", name == "commondir" ? "./" : name == "locked" ? kOutOfSight : ""});
    }
    return wanted;
}

// ---- §6 the seccomp filter ----

namespace {

#if defined(__x86_64__)
constexpr uint32_t kArch = AUDIT_ARCH_X86_64;
#elif defined(__aarch64__)
constexpr uint32_t kArch = AUDIT_ARCH_AARCH64;
#elif defined(__riscv) && __riscv_xlen == 64
constexpr uint32_t kArch = AUDIT_ARCH_RISCV64;
#else
#error "Mason's sandbox filter needs this architecture's audit number."
#endif

struct Blocked {
    const char* name;
    long number;
    int error;
};

const std::vector<Blocked>& blocked() {
    static const std::vector<Blocked> list = {
        {"ptrace", __NR_ptrace, EPERM}, {"process_vm_readv", __NR_process_vm_readv, EPERM}, {"process_vm_writev", __NR_process_vm_writev, EPERM},
        {"unshare", __NR_unshare, EPERM}, {"setns", __NR_setns, EPERM}, {"mount", __NR_mount, EPERM}, {"umount2", __NR_umount2, EPERM}, {"pivot_root", __NR_pivot_root, EPERM},
        {"keyctl", __NR_keyctl, EPERM}, {"add_key", __NR_add_key, EPERM}, {"request_key", __NR_request_key, EPERM}, {"bpf", __NR_bpf, EPERM},
#ifdef __NR_open_tree
        {"open_tree", __NR_open_tree, EPERM}, {"move_mount", __NR_move_mount, EPERM}, {"fsopen", __NR_fsopen, EPERM}, {"fsconfig", __NR_fsconfig, EPERM},
        {"fsmount", __NR_fsmount, EPERM}, {"fspick", __NR_fspick, EPERM},
#endif
#ifdef __NR_mount_setattr
        {"mount_setattr", __NR_mount_setattr, EPERM},
#endif
        // Programs fall back to clone and to plain system calls when these are missing; io_uring could connect a socket past the filter.
#ifdef __NR_clone3
        {"clone3", __NR_clone3, ENOSYS},
#endif
#ifdef __NR_io_uring_setup
        {"io_uring_setup", __NR_io_uring_setup, ENOSYS},
#endif
    };
    return list;
}

constexpr uint32_t kNamespaces = CLONE_NEWUSER | CLONE_NEWNS | CLONE_NEWPID | CLONE_NEWNET | CLONE_NEWIPC | CLONE_NEWUTS | CLONE_NEWCGROUP;

std::vector<sock_filter> filter() {
    std::vector<sock_filter> program;
    auto put = [&](uint16_t code, uint32_t k, uint8_t jt = 0, uint8_t jf = 0) { program.push_back(sock_filter{code, jt, jf, k}); };
    const uint32_t allow = SECCOMP_RET_ALLOW;
    auto refuse = [](int error) { return SECCOMP_RET_ERRNO | (static_cast<uint32_t>(error) & SECCOMP_RET_DATA); };
    constexpr uint32_t nr = offsetof(seccomp_data, nr), arch = offsetof(seccomp_data, arch);
    auto argument = [](int index) { return static_cast<uint32_t>(offsetof(seccomp_data, args) + 8 * index); };  // low 32 bits (little-endian)
    // Another architecture's calls (32-bit programs) are refused outright.
    put(BPF_LD | BPF_W | BPF_ABS, arch);
    put(BPF_JMP | BPF_JEQ | BPF_K, kArch, 1, 0);
    put(BPF_RET | BPF_K, refuse(ENOSYS));
    put(BPF_LD | BPF_W | BPF_ABS, nr);
#if defined(__x86_64__)
    put(BPF_JMP | BPF_JGE | BPF_K, 0x40000000, 0, 1);  // x32
    put(BPF_RET | BPF_K, refuse(ENOSYS));
#endif
    for (const Blocked& call : blocked()) {
        put(BPF_JMP | BPF_JEQ | BPF_K, static_cast<uint32_t>(call.number), 0, 1);
        put(BPF_RET | BPF_K, refuse(call.error));
    }
    // socket(AF_UNIX, …): no Unix socket can be made, so none outside can be connected to. Mason's relay forwarder
    // starts before the filter.
    put(BPF_JMP | BPF_JEQ | BPF_K, __NR_socket, 0, 4);
    put(BPF_LD | BPF_W | BPF_ABS, argument(0));
    put(BPF_JMP | BPF_JEQ | BPF_K, AF_UNIX, 0, 1);
    put(BPF_RET | BPF_K, refuse(EPERM));
    put(BPF_RET | BPF_K, allow);
    // ioctl(fd, TIOCSTI): no typing into a terminal.
    put(BPF_JMP | BPF_JEQ | BPF_K, __NR_ioctl, 0, 4);
    put(BPF_LD | BPF_W | BPF_ABS, argument(1));
    put(BPF_JMP | BPF_JEQ | BPF_K, TIOCSTI, 0, 1);
    put(BPF_RET | BPF_K, refuse(EPERM));
    put(BPF_RET | BPF_K, allow);
    // clone with new namespaces is unshare by another name.
    put(BPF_JMP | BPF_JEQ | BPF_K, __NR_clone, 0, 4);
    put(BPF_LD | BPF_W | BPF_ABS, argument(0));
    put(BPF_JMP | BPF_JSET | BPF_K, kNamespaces, 0, 1);
    put(BPF_RET | BPF_K, refuse(EPERM));
    put(BPF_RET | BPF_K, allow);
    put(BPF_RET | BPF_K, allow);
    return program;
}

}  // namespace

std::vector<uint64_t> filter_program() {
    std::vector<uint64_t> raw;
    for (const sock_filter& instruction : filter()) {
        uint64_t value = 0;
        static_assert(sizeof(sock_filter) == sizeof(uint64_t));
        std::memcpy(&value, &instruction, sizeof value);
        raw.push_back(value);
    }
    return raw;
}

std::vector<std::string> blocked_calls() {
    std::vector<std::string> names;
    for (const Blocked& call : blocked()) names.push_back(call.name);
    names.insert(names.end(), {"socket(AF_UNIX)", "ioctl(TIOCSTI)", "clone(new namespaces)"});
    return names;
}

// ---- §7 the shared network ----

namespace {

bool send_all(int descriptor, const char* data, size_t size) {
    size_t sent = 0;
    while (sent < size) {
        const ssize_t count = ::send(descriptor, data + sent, size - sent, MSG_NOSIGNAL);
        if (count <= 0) return false;
        sent += static_cast<size_t>(count);
    }
    return true;
}

void pump(int a, int b) {
    pollfd waiting[2] = {{a, POLLIN, 0}, {b, POLLIN, 0}};
    char chunk[32 * 1024];
    while (true) {
        if (poll(waiting, 2, 30 * 60 * 1000) <= 0) break;
        bool ended = false;
        for (int side = 0; side < 2 && !ended; side++) {
            if (waiting[side].revents == 0) continue;
            const ssize_t count = recv(waiting[side].fd, chunk, sizeof chunk, 0);
            if (count <= 0 || !send_all(side == 0 ? b : a, chunk, static_cast<size_t>(count))) ended = true;
        }
        if (ended) break;
    }
}

int unix_client(const std::string& path) {
    sockaddr_un address{};
    address.sun_family = AF_UNIX;
    if (path.size() >= sizeof address.sun_path) return -1;
    std::strncpy(address.sun_path, path.c_str(), sizeof address.sun_path - 1);
    const int descriptor = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (descriptor < 0) return -1;
    if (connect(descriptor, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0) { close(descriptor); return -1; }
    return descriptor;
}

int tcp_listener(int port) {
    const int listener = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (listener < 0) return -1;
    const int reuse = 1;
    setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof reuse);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_port = htons(static_cast<uint16_t>(port));
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0 || listen(listener, 64) != 0) { close(listener); return -1; }
    return listener;
}

/// Starts carrying 127.0.0.1:port to the relay's socket, in a process of its own. Returns whether it listens.
bool start_forwarder(const std::string& relay, int port) {
    const int listener = tcp_listener(port);
    if (listener < 0) return false;
    const pid_t child = fork();
    if (child < 0) { close(listener); return false; }
    if (child > 0) { close(listener); return true; }
    const int null = open("/dev/null", O_RDWR);
    dup2(null, 0); dup2(null, 1); dup2(null, 2);
    while (true) {
        const int client = accept4(listener, nullptr, nullptr, SOCK_CLOEXEC);
        if (client < 0) continue;
        std::thread([client, relay] {
            const int upstream = unix_client(relay);
            if (upstream >= 0) { pump(client, upstream); close(upstream); }
            close(client);
        }).detach();
    }
}

std::vector<int> listening_ports(const char* table) {
    std::vector<int> ports;
    const std::string text = [&] {
        try { return read_file(table); } catch (const std::exception&) { return std::string(); }
    }();
    for (const std::string& line : split(text, '\n')) {
        const std::vector<std::string> fields = split(trim(line), ' ', false);
        if (fields.size() < 4 || fields[3] != "0A") continue;  // LISTEN
        const size_t colon = fields[1].rfind(':');
        if (colon == std::string::npos) continue;
        const int port = static_cast<int>(std::strtol(fields[1].substr(colon + 1).c_str(), nullptr, 16));
        if (port > 0 && port != 3128 && std::find(ports.begin(), ports.end(), port) == ports.end()) ports.push_back(port);
    }
    return ports;
}

/// The door: a process in its own user and network namespace that keeps the network alive, carries its port 3128 to the
/// relay, and on request connects to one of its ports and hands the connection over.
int run_door(const std::string& folder, int life, int ready) {
    const uid_t uid = getuid();
    const gid_t gid = getgid();
    if (unshare(CLONE_NEWUSER | CLONE_NEWNET) != 0) return 1;
    auto put = [](const char* file, const std::string& text) {
        const int fd = open(file, O_WRONLY | O_CLOEXEC);
        if (fd < 0) return false;
        const bool ok = write(fd, text.data(), text.size()) == static_cast<ssize_t>(text.size());
        close(fd);
        return ok;
    };
    put("/proc/self/setgroups", "deny");
    if (!put("/proc/self/uid_map", std::to_string(uid) + " " + std::to_string(uid) + " 1\n") || !put("/proc/self/gid_map", std::to_string(gid) + " " + std::to_string(gid) + " 1\n")) return 1;
    // Loopback up.
    const int control_socket = socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0);
    ifreq request{};
    std::strncpy(request.ifr_name, "lo", IFNAMSIZ - 1);
    if (control_socket < 0 || ioctl(control_socket, SIOCGIFFLAGS, &request) != 0) return 1;
    request.ifr_flags = static_cast<short>(request.ifr_flags | IFF_UP | IFF_RUNNING);
    if (ioctl(control_socket, SIOCSIFFLAGS, &request) != 0) return 1;
    close(control_socket);
    const int relay = tcp_listener(3128);
    const std::string door_path = folder + "/door.sock";
    sockaddr_un address{};
    address.sun_family = AF_UNIX;
    std::strncpy(address.sun_path, door_path.c_str(), sizeof address.sun_path - 1);
    const int door = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (relay < 0 || door < 0 || bind(door, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0 || listen(door, 64) != 0) return 1;
    const char yes = 1;
    if (write(ready, &yes, 1) != 1) return 1;
    close(ready);
    pollfd waiting[3] = {{life, POLLIN, 0}, {relay, POLLIN, 0}, {door, POLLIN, 0}};
    while (true) {
        if (poll(waiting, 3, -1) < 0) { if (errno == EINTR) continue; return 1; }
        if (waiting[0].revents) return 0;  // Mason is gone
        if (waiting[1].revents & POLLIN) {
            const int client = accept4(relay, nullptr, nullptr, SOCK_CLOEXEC);
            if (client >= 0) {
                std::thread([client, folder] {
                    std::string target;
                    try { target = trim(read_file(fs::path(folder) / "relay")); } catch (const std::exception&) {}
                    const int upstream = target.empty() ? -1 : unix_client(target);
                    if (upstream >= 0) { pump(client, upstream); close(upstream); }
                    close(client);
                }).detach();
            }
        }
        if (waiting[2].revents & POLLIN) {
            const int client = accept4(door, nullptr, nullptr, SOCK_CLOEXEC);
            if (client < 0) continue;
            char line[64] = {};
            const ssize_t count = recv(client, line, sizeof line - 1, 0);
            if (count > 0 && line[0] == 'L') {
                std::vector<int> ports = listening_ports("/proc/self/net/tcp");
                for (int port : listening_ports("/proc/self/net/tcp6")) {
                    if (std::find(ports.begin(), ports.end(), port) == ports.end()) ports.push_back(port);
                }
                std::string said;
                for (int port : ports) said += std::to_string(port) + " ";
                said += "\n";
                send_all(client, said.data(), said.size());
            } else if (count > 0 && line[0] == 'C') {
                const int port = std::atoi(line + 1);
                int upstream = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
                sockaddr_in target{};
                target.sin_family = AF_INET;
                target.sin_port = htons(static_cast<uint16_t>(port));
                target.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
                if (upstream >= 0 && connect(upstream, reinterpret_cast<sockaddr*>(&target), sizeof target) != 0) {
                    // A server listening on IPv6 only.
                    close(upstream);
                    upstream = socket(AF_INET6, SOCK_STREAM | SOCK_CLOEXEC, 0);
                    sockaddr_in6 six{};
                    six.sin6_family = AF_INET6;
                    six.sin6_port = htons(static_cast<uint16_t>(port));
                    six.sin6_addr = in6addr_loopback;
                    if (upstream >= 0 && connect(upstream, reinterpret_cast<sockaddr*>(&six), sizeof six) != 0) { close(upstream); upstream = -1; }
                }
                char byte = upstream >= 0 ? '1' : '0';
                iovec part{&byte, 1};
                msghdr message{};
                message.msg_iov = &part;
                message.msg_iovlen = 1;
                alignas(cmsghdr) char space[CMSG_SPACE(sizeof(int))] = {};
                if (upstream >= 0) {
                    message.msg_control = space;
                    message.msg_controllen = sizeof space;
                    cmsghdr* header = CMSG_FIRSTHDR(&message);
                    header->cmsg_level = SOL_SOCKET;
                    header->cmsg_type = SCM_RIGHTS;
                    header->cmsg_len = CMSG_LEN(sizeof(int));
                    std::memcpy(CMSG_DATA(header), &upstream, sizeof(int));
                }
                sendmsg(client, &message, MSG_NOSIGNAL);
                if (upstream >= 0) close(upstream);
            }
            close(client);
        }
    }
}

struct Door {
    pid_t pid = 0;
    fs::path folder;
    int life = -1;
    std::mutex lock;
    std::set<int> forwarded, tried;
    bool alive() const { return pid > 0 && ::kill(pid, 0) == 0; }
};

std::mutex doors_lock;
std::map<std::string, std::shared_ptr<Door>>& doors() {
    static std::map<std::string, std::shared_ptr<Door>> all;
    return all;
}

std::string ask_door(const Door& door, const std::string& request, int* received = nullptr) {
    const int client = unix_client((door.folder / "door.sock").string());
    if (client < 0) return "";
    timeval timeout{3, 0};
    setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof timeout);
    send_all(client, request.data(), request.size());
    char buffer[4096];
    iovec part{buffer, sizeof buffer - 1};
    alignas(cmsghdr) char space[CMSG_SPACE(sizeof(int))] = {};
    msghdr message{};
    message.msg_iov = &part;
    message.msg_iovlen = 1;
    message.msg_control = space;
    message.msg_controllen = sizeof space;
    const ssize_t count = recvmsg(client, &message, MSG_CMSG_CLOEXEC);
    close(client);
    if (count <= 0) return "";
    if (received) {
        *received = -1;
        for (cmsghdr* header = CMSG_FIRSTHDR(&message); header; header = CMSG_NXTHDR(&message, header)) {
            if (header->cmsg_level == SOL_SOCKET && header->cmsg_type == SCM_RIGHTS) std::memcpy(received, CMSG_DATA(header), sizeof(int));
        }
    }
    return std::string(buffer, static_cast<size_t>(count));
}

/// Keeps every port listening in the door's network forwarded to the same port on this computer's localhost.
void watch(std::shared_ptr<Door> door) {
    while (door->alive()) {
        for (const std::string& word : split(ask_door(*door, "L\n"), ' ', false)) {
            const int port = std::atoi(word.c_str());
            {
                std::lock_guard<std::mutex> guard(door->lock);
                if (port <= 0 || door->tried.count(port)) continue;
                door->tried.insert(port);
            }
            const int listener = tcp_listener(port);
            if (listener < 0) continue;  // this computer already uses the port
            {
                std::lock_guard<std::mutex> guard(door->lock);
                door->forwarded.insert(port);
            }
            std::thread([door, listener, port] {
                while (door->alive()) {
                    const int client = accept4(listener, nullptr, nullptr, SOCK_CLOEXEC);
                    if (client < 0) continue;
                    std::thread([door, client, port] {
                        int inside = -1;
                        ask_door(*door, "C" + std::to_string(port) + "\n", &inside);
                        if (inside >= 0) { pump(client, inside); close(inside); }
                        close(client);
                    }).detach();
                }
                close(listener);
            }).detach();
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(700));
    }
}

}  // namespace

int shared_network(const std::string& workspace, const std::string& relay_socket) {
    std::lock_guard<std::mutex> guard(doors_lock);
    std::shared_ptr<Door>& slot = doors()[normal(workspace)];
    if (!slot || !slot->alive()) {
        std::error_code ignored;
        const std::string program = fs::read_symlink("/proc/self/exe", ignored).string();
        auto door = std::make_shared<Door>();
        door->folder = fs::temp_directory_path() / ("mason-net-" + new_id().substr(0, 12));
        fs::create_directories(door->folder, ignored);
        ::chmod(door->folder.c_str(), 0700);
        int life[2], ready[2];
        if (program.empty() || pipe2(life, O_CLOEXEC) != 0) return 0;
        if (pipe2(ready, O_CLOEXEC) != 0) { close(life[0]); close(life[1]); return 0; }
        const std::string folder = door->folder.string();
        const pid_t child = fork();
        if (child == 0) {
            setsid();
            // Moved high first, so neither lands on the other's number.
            const int keep_life = fcntl(life[0], F_DUPFD, 10), keep_ready = fcntl(ready[1], F_DUPFD, 10);
            dup2(keep_life, 3);
            dup2(keep_ready, 4);
            const int null = open("/dev/null", O_RDWR);
            dup2(null, 0); dup2(null, 1); dup2(null, 2);
            for (int fd = 5; fd < 1024; fd++) ::close(fd);
            execl(program.c_str(), program.c_str(), "net-door", folder.c_str(), "3", "4", static_cast<char*>(nullptr));
            _exit(127);
        }
        close(life[0]);
        close(ready[1]);
        pollfd waiting{ready[0], POLLIN, 0};
        char byte = 0;
        const bool started = child > 0 && poll(&waiting, 1, 3000) == 1 && read(ready[0], &byte, 1) == 1;
        close(ready[0]);
        if (!started) {
            close(life[1]);
            if (child > 0) { ::kill(child, SIGKILL); waitpid(child, nullptr, 0); }
            fs::remove_all(door->folder, ignored);
            return 0;
        }
        door->pid = child;
        door->life = life[1];
        slot = door;
        std::thread(watch, door).detach();
    }
    if (!relay_socket.empty()) {
        try {
            write_file_atomic(slot->folder / "relay", relay_socket);
        } catch (const std::exception&) {
        }
    }
    return slot->pid;
}

std::vector<int> forwarded_ports(const std::string& workspace) {
    std::shared_ptr<Door> door;
    {
        std::lock_guard<std::mutex> guard(doors_lock);
        const auto found = doors().find(normal(workspace));
        if (found == doors().end() || !found->second->alive()) return {};
        door = found->second;
    }
    std::lock_guard<std::mutex> guard(door->lock);
    return std::vector<int>(door->forwarded.begin(), door->forwarded.end());
}

// ---- the sandbox's first process ----

std::optional<int> maybe_exec(int argc, char** argv) {
    if (argc >= 2 && std::string(argv[1]) == "net-door") {
        if (argc != 5) return 2;
        return run_door(argv[2], std::atoi(argv[3]), std::atoi(argv[4]));
    }
    if (argc < 3 || std::string(argv[1]) != "sandbox-exec") return std::nullopt;
    long limit = 0;
    int index = 2;
    std::string relay;
    int relay_port = 0;
    std::vector<std::string> ignored_folders;
    while (index < argc && std::string(argv[index]) != "--") {
        const std::string flag = argv[index];
        if (flag == "--nproc" && index + 1 < argc) { limit = std::atol(argv[index + 1]); index += 2; }
        else if (flag == "--relay" && index + 2 < argc) { relay = argv[index + 1]; relay_port = std::atoi(argv[index + 2]); index += 3; }
        else if (flag == "--ignore" && index + 1 < argc) { ignored_folders.push_back(argv[index + 1]); index += 2; }
        else { std::fprintf(stderr, "Mason: unknown sandbox option %s\n", argv[index]); return 126; }
    }
    if (index + 1 >= argc) return 126;
    if (!relay.empty() && !start_forwarder(relay, relay_port)) std::fprintf(stderr, "Mason: the network relay could not be reached from the sandbox.\n");
    if (!ignored_folders.empty()) write_ignore_list(ignored_folders);
    // §8 the process count. Since Linux 5.14 it counts the sandbox's own processes; before that, all of the user's.
    if (limit > 0) {
        rlim_t room = static_cast<rlim_t>(limit);
        if (!kernel_at_least(5, 14)) {
            std::error_code ignored;
            const uid_t uid = getuid();
            long mine = 0;
            for (const auto& entry : fs::directory_iterator("/proc", ignored)) {
                struct stat info {};
                if (std::isdigit(static_cast<unsigned char>(entry.path().filename().string()[0])) && ::stat(entry.path().c_str(), &info) == 0 && info.st_uid == uid) mine++;
            }
            room += static_cast<rlim_t>(mine);
        }
        const rlimit cap{room, room};
        setrlimit(RLIMIT_NPROC, &cap);
    }
    // §6 the filter, after which nothing can be loosened.
    std::vector<sock_filter> program = filter();
    sock_fprog loaded{static_cast<unsigned short>(program.size()), program.data()};
    if (prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0) != 0 || prctl(PR_SET_SECCOMP, SECCOMP_MODE_FILTER, &loaded) != 0) {
        std::fprintf(stderr, "Mason: the sandbox's system-call filter could not be applied (%s), so the command was not run.\n", std::strerror(errno));
        return 126;
    }
    execv(argv[index + 1], argv + index + 1);
    std::fprintf(stderr, "Mason: %s could not start: %s\n", argv[index + 1], std::strerror(errno));
    return 127;
}

}  // namespace mason::sandbox
