#include "step_out.hpp"

#include "sandbox.hpp"
#include "sandbox_worktree.hpp"
#include "rx.hpp"

#include <algorithm>
#include <cmath>

namespace mason::step_out {

const char* const kTitle = "Run outside the sandbox?";

const char* const kHint =
    "This ran inside the Auto sandbox: commands have no internet unless the session's internet setting asks, "
    "and only the project, the cache folder, /tmp and the folders allowed for the project are writable. If the sandbox caused this failure (a package restore or download, a compiler or tool the sandbox refused, "
    "a write outside the project the sandbox blocked), run the same command again with outside_sandbox true and a short reason; the user is asked first. "
    "Do not use it for failures in the project's own code.";

const char* const kFields =
    " In Auto, add outside_sandbox: true with a short reason to ask the user to run this one command outside the sandbox, "
    "only when the sandbox blocks a step the request needs (a package restore, a compiler the sandbox does not admit). Leave both out otherwise.";

bool asked(const json& arguments) { return arguments.is_object() && (arguments.contains("outside_sandbox") || arguments.contains("reason")); }

bool wanted(const json& arguments, Permission permission) {
    if (!arguments.is_object() || !arguments.contains("outside_sandbox") || !arguments["outside_sandbox"].is_boolean()) throw Error("outside_sandbox must be true or false, together with reason.");
    if (!arguments.contains("reason") || !arguments["reason"].is_string()) throw Error("reason must be a short sentence, together with outside_sandbox.");
    const bool want = arguments["outside_sandbox"].get<bool>();
    const std::string reason = trim(arguments["reason"].get<std::string>());
    // Never refused for its length (docs/design/agent-loop.md §6); a long reason is shortened where it is shown.
    if (want && reason.empty()) throw Error("outside_sandbox needs a nonblank reason saying what the sandbox blocks.");
    return want && permission == Permission::Auto;
}

std::string seconds_words(double seconds) {
    const long long whole = std::max(1LL, static_cast<long long>(std::ceil(seconds)));
    if (whole % 60 == 0) return std::to_string(whole / 60) + (whole == 60 ? " minute" : " minutes");
    return std::to_string(whole) + (whole == 1 ? " second" : " seconds");
}

std::string detail(const std::string& reason, const std::string& directory, double seconds) {
    return "Why: " + trim(reason) + "\n\nWorking directory: " + directory +
           "\n\nThis one command runs outside the Auto sandbox, with your Linux account, internet and environment, like a reviewed command. "
           "Later commands go back into the sandbox. Deadline: " + seconds_words(seconds) + ". Interactive input is unavailable.";
}

std::string receipt(const std::string& subject) { return "Outside the sandbox · " + subject; }

std::string with_hint(const std::string& result) {
    json parsed = json::parse(result, nullptr, false);
    if (parsed.is_object()) {
        parsed["sandbox"] = kHint;
        return parsed.dump(-1, ' ', false, json::error_handler_t::replace);
    }
    return result + "\n" + kHint;
}

namespace {
/// The host a failed connection names: a URL's host, or the name after "resolve host" / "getaddrinfo".
std::string host_in(const std::string& output) {
    static const rx::regex url(R"(https?://([A-Za-z0-9.-]+\.[A-Za-z]{2,}))");
    static const rx::regex named(R"((?:resolve host:?|getaddrinfo (?:ENOTFOUND|EAI_AGAIN)|host is known\.? \(?)\s*'?([A-Za-z0-9.-]+\.[A-Za-z]{2,}))", rx::regex::icase);
    rx::smatch found;
    if (rx::regex_search(output, found, named)) return found[1].str();
    if (rx::regex_search(output, found, url)) return found[1].str();
    return "";
}

bool under(const std::string& path, const std::string& folder) {
    std::string base = folder;
    while (base.size() > 1 && base.back() == '/') base.pop_back();
    return !base.empty() && (path == base || starts_with(path, base == "/" ? base : base + "/"));
}

}  // namespace

std::string first_words(const std::string& command) {
    const std::string line = trim(command.substr(0, command.find('\n')));
    return utf8_length(line) > 80 ? utf8_prefix(line, 79) + "…" : line;
}

std::optional<Cause> cause(const std::string& command, const std::string& output, const std::string& workspace, const std::vector<std::string>& refused) {
    const std::string home = home_dir();
    // What the sandbox itself reported comes first: the exact paths it refused. A refusal counts only when the
    // failure can be tied to it, the output naming the path (agent-loop.md §13); a write a program made in the
    // background (a font cache, a settings probe) while failing for its own reasons is not the cause. Mason's own
    // folders are never the cause either.
    std::string said;
    for (const std::string& line : split(output, '\n')) {
        if (!starts_with(line, "[Sandbox: writes outside")) said += line + "\n";
    }
    const std::string own_data = fs::path(data_home()).lexically_normal().string(), own_settings = sandbox::settings_home().lexically_normal().string();
    std::vector<std::string> tied;
    for (const std::string& path : refused) {
        if (under(path, own_data) || under(path, own_settings)) continue;
        bool named = said.find(path) != std::string::npos;
        if (!named && under(path, home) && path != home) {
            const std::string relative = path.substr(home.size() + 1);
            named = said.find("~/" + relative) != std::string::npos || said.find(fs::path(path).parent_path().string() + "/") != std::string::npos;
        }
        if (named) tied.push_back(path);
    }
    if (!tied.empty()) {
        const std::vector<std::string>& refused = tied;
        Cause found;
        found.title = kBlockedTitle;
        for (const std::string& path : refused) {
            found.folder = sandbox::folder_to_allow(path, home);
            if (!found.folder.empty()) break;
        }
        found.line = "`" + first_words(command) + "` was blocked by the sandbox: it could not write " + refused.front() + (refused.size() > 1 ? " and " + std::to_string(refused.size() - 1) + " more" : "") + ".";
        return found;
    }
    static const char* const network[] = {"Unable to load the service index", "ENOTFOUND", "EAI_AGAIN", "Failed to establish a new connection", "Could not resolve host",
                                          "Temporary failure in name resolution", "No such host is known", "Network is unreachable", "Name or service not known", "Could not resolve hostname"};
    // A timeout or a refused connection to Mason's relay (the proxy every sandboxed program is given) is a network
    // sign too: npm's ETIMEDOUT or ECONNREFUSED to 127.0.0.1:3128, pip's ProxyError.
    bool through_proxy = false;
    for (const std::string& line : split(said, '\n')) {
        const bool proxy = line.find("127.0.0.1:3128") != std::string::npos || contains_ci(line, "proxy");
        const bool failed = contains_ci(line, "timed out") || contains_ci(line, "timeout") || contains_ci(line, "ETIMEDOUT") || contains_ci(line, "ECONNREFUSED") ||
                            contains_ci(line, "Connection refused") || contains_ci(line, "ProxyError") || contains_ci(line, "ECONNRESET");
        if (proxy && failed) through_proxy = true;
    }
    const bool unreachable = through_proxy || std::any_of(std::begin(network), std::end(network), [&](const char* sign) { return contains_ci(said, sign); });
    if (unreachable) {
        Cause found;
        found.internet = true;
        found.title = kInternetTitle;
        const std::string host = host_in(output);
        found.host = to_lower(host);
        found.line = "`" + first_words(command) + "` couldn't reach " + (host.empty() ? std::string("the internet") : host) + " from the sandbox.";
        return found;
    }
    // A write the read-only system refused outside the project, or bubblewrap refusing to start the program.
    const std::optional<sandbox::Worktree> worktree = sandbox::worktree_of(workspace);
    for (const std::string& line : split(output, '\n')) {
        const bool read_only = contains_ci(line, "Read-only file system");
        const bool denied = contains_ci(line, "Permission denied");
        // "bwrap: execvp NAME: No such file or directory" is a command that does not exist, not the sandbox refusing it:
        // running it outside would fail the same way, so it is never a reason to ask.
        const bool missing_program = starts_with(trim(line), "bwrap:") && (contains_ci(line, "execvp") || contains_ci(line, "No such file or directory"));
        const bool refused = starts_with(trim(line), "bwrap:") && !missing_program;
        if (missing_program) continue;
        // §3 a protected project path (git init writing .git/config, a tool making .vscode): its read-only placeholder
        // answers with EROFS, EACCES, EBUSY (a rename onto it) or EEXIST. Only running outside can help.
        const bool protected_path = std::any_of(sandbox::protected_paths().begin(), sandbox::protected_paths().end(), [&](const std::string& name) { return line.find(name) != std::string::npos; }) ||
                                    // or, in a worktree, the project's own Git data, or a file that tells Git where to look
                                    (worktree && line.find(worktree->shared + "/") != std::string::npos) || sandbox::git_refused(line);
        if (protected_path && (read_only || denied || contains_ci(line, "Device or resource busy") || contains_ci(line, "File exists") || contains_ci(line, "Operation not permitted"))) {
            Cause found;
            found.title = kBlockedTitle;
            found.line = "`" + first_words(command) + "` was blocked by the sandbox, which protects this project path: " + utf8_prefix(trim(line), 200);
            return found;
        }
        if (!read_only && !denied && !refused) continue;
        std::string refused_here;
        if (!refused) {
            // Only a path outside the project: a project file the program cannot write is the project's own problem.
            static const rx::regex absolute(R"((?:^|[\s'"`(:])(/[^\s'"`):]+))");
            bool outside = false;
            for (rx::sregex_iterator it(line.begin(), line.end(), absolute), end; it != end && !outside; ++it) {
                const std::string path = (*it)[1].str();
                outside = !(path == workspace || starts_with(path, workspace + "/")) && !starts_with(path, "/tmp") && !starts_with(path, "/proc") && !starts_with(path, "/dev");
                if (outside) refused_here = path;
            }
            if (!outside) continue;
        }
        Cause found;
        found.title = kBlockedTitle;
        if (!refused_here.empty()) found.folder = sandbox::folder_to_allow(refused_here, home);
        found.line = "`" + first_words(command) + "` was blocked by the sandbox: " + utf8_prefix(trim(line), 200);
        return found;
    }
    return std::nullopt;
}

std::string allow_folder(const std::string& folder) { return "Allow writing to " + folder + " for this project"; }

std::string allow_host(const std::string& host) { return "Allow " + host + " for this project"; }

std::vector<std::string> choices(const Cause& found, bool internet_asks) {
    std::vector<std::string> list;
    if (!found.folder.empty()) list.push_back(allow_folder(found.folder));
    if (found.internet && !internet_asks) list.push_back(found.host.empty() ? std::string(kAllowInternet) : allow_host(found.host));
    list.insert(list.end(), {kRunOutside, kKeepBlocked});
    return list;
}

}  // namespace mason::step_out
