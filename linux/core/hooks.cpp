#include "hooks.hpp"
#include "rx.hpp"

#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <sys/wait.h>
#include <unistd.h>

#include <chrono>
#include <cstring>
#include <map>

namespace mason::hooks {

namespace {

std::string read_or_empty(const fs::path& file) {
    std::error_code failure;
    if (!fs::is_regular_file(file, failure)) return "";
    try {
        return read_file(file);
    } catch (const std::exception&) {
        return "";
    }
}

/// A word of a hook file or a hook's answer. Anything but text says nothing.
std::string word(const json& from, const char* name) {
    const auto found = from.find(name);
    return found != from.end() && found->is_string() ? found->get<std::string>() : "";
}

struct Ran {
    int exit_code = -1;
    std::string out, err;
    bool timed_out = false;
};

/// Runs `command` with /bin/sh in `folder`, `input` on stdin, for at most `seconds`. Its process group is ended at the
/// deadline and on Stop, which throws Cancelled.
Ran run_command(const std::string& command, const std::string& input, const std::string& folder, double seconds, const std::vector<std::pair<std::string, std::string>>& env, const CancelToken& cancel) {
    Ran ran;
    int in[2], out[2], err[2];
    if (pipe2(in, O_CLOEXEC) != 0) return ran;
    if (pipe2(out, O_CLOEXEC) != 0) { close(in[0]); close(in[1]); return ran; }
    if (pipe2(err, O_CLOEXEC) != 0) { close(in[0]); close(in[1]); close(out[0]); close(out[1]); return ran; }
    const pid_t child = fork();
    if (child == 0) {
        setpgid(0, 0);
        dup2(in[0], 0);
        dup2(out[1], 1);
        dup2(err[1], 2);
        if (chdir(folder.c_str()) != 0) _exit(127);
        for (const auto& [name, value] : env) setenv(name.c_str(), value.c_str(), 1);
        execl("/bin/sh", "sh", "-c", command.c_str(), static_cast<char*>(nullptr));
        _exit(127);
    }
    close(in[0]);
    close(out[1]);
    close(err[1]);
    if (child < 0) {
        close(in[1]); close(out[0]); close(err[0]);
        return ran;
    }
    setpgid(child, child);  // here too: a stop may come before the child has done it
    // stdin is written whole up front (events are small); a hook that does not read it gets EPIPE, ignored.
    signal(SIGPIPE, SIG_IGN);
    size_t written = 0;
    fcntl(in[1], F_SETFL, O_NONBLOCK);
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(static_cast<long long>(seconds * 1000));
    bool in_open = true, out_open = true, err_open = true, ended = false;
    int status = 0;
    while (!ended) {
        if (in_open && written >= input.size()) { close(in[1]); in_open = false; }
        pollfd fds[3];
        int count = 0;
        if (out_open) fds[count++] = {out[0], POLLIN, 0};
        if (err_open) fds[count++] = {err[0], POLLIN, 0};
        if (in_open) fds[count++] = {in[1], POLLOUT, 0};
        const long long left = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - std::chrono::steady_clock::now()).count();
        if (left <= 0) { ran.timed_out = true; break; }
        if (is_cancelled(cancel)) break;
        if (poll(fds, static_cast<nfds_t>(count), static_cast<int>(std::min<long long>(left, out_open || err_open ? 200 : 20))) < 0 && errno != EINTR) break;
        for (int i = 0; i < count; i++) {
            if (!fds[i].revents) continue;
            if (in_open && fds[i].fd == in[1]) {
                const ssize_t n = write(in[1], input.data() + written, input.size() - written);
                if (n > 0) written += static_cast<size_t>(n);
                else { close(in[1]); in_open = false; }
                continue;
            }
            char buffer[8192];
            const ssize_t n = read(fds[i].fd, buffer, sizeof buffer);
            std::string& into = fds[i].fd == out[0] ? ran.out : ran.err;
            if (n > 0) {
                if (into.size() < 256 * 1024) into.append(buffer, static_cast<size_t>(n));
            } else {
                if (fds[i].fd == out[0]) out_open = false;
                else err_open = false;
            }
        }
        // A hook that closed its output may still be at work, and its limit holds until it ends.
        ended = !out_open && !err_open && waitpid(child, &status, WNOHANG) == child;
    }
    if (in_open) close(in[1]);
    close(out[0]);
    close(err[0]);
    if (!ended) {
        kill(-child, SIGKILL);
        waitpid(child, &status, 0);
    }
    check_cancel(cancel);
    if (!ran.timed_out) ran.exit_code = WIFEXITED(status) ? WEXITSTATUS(status) : 128 + (WIFSIGNALED(status) ? WTERMSIG(status) : 0);
    return ran;
}

}  // namespace

const std::vector<std::string>& events() {
    static const std::vector<std::string> list = {"PreToolUse", "PostToolUse", "UserPromptSubmit", "Stop", "SessionStart", "Notification"};
    return list;
}

std::vector<Command> parse(const std::string& text, const std::string& source, bool project) {
    std::vector<Command> commands;
    if (trim(text).empty()) return commands;
    const json root = outside_json(text);
    if (!root.is_object()) return commands;
    const json& hooks = root.contains("hooks") && root["hooks"].is_object() ? root["hooks"] : root;
    for (const std::string& event : events()) {
        if (!hooks.contains(event) || !hooks[event].is_array()) continue;
        for (const json& group : hooks[event]) {
            if (!group.is_object()) continue;
            const std::string matcher = word(group, "matcher");
            // {"matcher", "hooks": [{"type": "command", "command", "timeout"}]}, or a command written directly in the group.
            json list = group.contains("hooks") && group["hooks"].is_array() ? group["hooks"] : json::array({group});
            for (const json& hook : list) {
                if (!hook.is_object() || !hook.contains("command") || !hook["command"].is_string()) continue;
                if (hook.contains("type") && hook["type"] != "command") continue;
                Command command{event, matcher, hook["command"].get<std::string>(), 60, project, source};
                if (hook.contains("timeout") && hook["timeout"].is_number()) command.timeout_seconds = std::clamp(hook["timeout"].get<double>(), 1.0, 600.0);
                commands.push_back(std::move(command));
            }
        }
    }
    return commands;
}

std::vector<Command> load(const std::string& project, const std::string& home) {
    std::vector<Command> all;
    auto add = [&](const fs::path& file, bool from_project) {
        const std::vector<Command> found = parse(read_or_empty(file), file.string(), from_project);
        all.insert(all.end(), found.begin(), found.end());
    };
    add(fs::path(home) / ".mason" / "hooks.json", false);
    add(fs::path(home) / ".claude" / "settings.json", false);
    if (fs::path(project) != fs::path(home)) {
        add(fs::path(project) / ".mason" / "hooks.json", true);
        add(fs::path(project) / ".claude" / "settings.json", true);
        add(fs::path(project) / ".claude" / "settings.local.json", true);
    }
    return all;
}

bool matches(const std::string& matcher, const std::string& tool) {
    const std::string pattern = trim(matcher);
    if (pattern.empty() || pattern == "*") return true;
    // Claude Code's names for Mason's tools match too, so hooks written for it carry over.
    static const std::map<std::string, std::vector<std::string>> aliases = {
        {"run_shell", {"Bash"}}, {"run_command", {"Bash"}}, {"read_file", {"Read"}}, {"edit_file", {"Edit", "MultiEdit"}}, {"apply_edits", {"Edit", "MultiEdit"}},
        {"write_file", {"Write"}}, {"apply_patch", {"Edit"}}, {"search_files", {"Grep"}}, {"list_files", {"Glob", "LS"}},
        {"web_fetch", {"WebFetch"}}, {"web_search", {"WebSearch"}}, {"update_plan", {"TodoWrite"}}};
    std::vector<std::string> names = {tool};
    if (const auto found = aliases.find(tool); found != aliases.end()) names.insert(names.end(), found->second.begin(), found->second.end());
    for (const std::string& name : names) {
        try {
            if (rx::regex_match(name, rx::regex(pattern))) return true;
        } catch (const rx::regex_error&) {
            for (const std::string& part : split(pattern, '|')) {
                if (trim(part) == name) return true;
            }
        }
    }
    return false;
}

namespace {
bool applies(const Command& command, const std::string& event, const std::string& subject) {
    return command.event == event && ((event != "PreToolUse" && event != "PostToolUse") || matches(command.matcher, subject));
}
}  // namespace

bool any(const std::vector<Command>& commands, const std::string& event, const std::string& subject) {
    return std::any_of(commands.begin(), commands.end(), [&](const Command& command) { return applies(command, event, subject); });
}

Outcome run(const std::vector<Command>& commands, const std::string& event, const std::string& subject, json input, const std::string& project, const std::string& session_id, const CancelToken& cancel) {
    Outcome outcome;
    input["hook_event_name"] = event;
    input["cwd"] = project;
    input["session_id"] = session_id;
    const std::string body = input.dump();
    const std::vector<std::pair<std::string, std::string>> env = {{"MASON_PROJECT_DIR", project}, {"CLAUDE_PROJECT_DIR", project}};
    for (const Command& command : commands) {
        if (!applies(command, event, subject)) continue;
        const Ran ran = run_command(command.command, body, project, command.timeout_seconds, env, cancel);
        outcome.ran.push_back(command.command);
        if (ran.timed_out) {
            outcome.context += (outcome.context.empty() ? "" : "\n") + std::string("[The ") + event + " hook \"" + utf8_prefix(command.command, 80) + "\" ran past its time limit and was stopped.]";
            continue;
        }
        // Exit 2: deny, with stderr as the reason (Claude Code's rule).
        if (ran.exit_code == 2) {
            outcome.deny = true;
            outcome.reason += (outcome.reason.empty() ? "" : "\n") + trim(ran.err.empty() ? ran.out : ran.err);
            continue;
        }
        const json reply = outside_json(trim(ran.out));
        if (reply.is_object()) {
            std::string decision = word(reply, "decision");
            std::string reason = word(reply, "reason");
            if (reply.contains("hookSpecificOutput") && reply["hookSpecificOutput"].is_object()) {
                const json& specific = reply["hookSpecificOutput"];
                if (specific.contains("permissionDecision") && specific["permissionDecision"].is_string()) decision = specific["permissionDecision"].get<std::string>();
                if (specific.contains("permissionDecisionReason") && specific["permissionDecisionReason"].is_string()) reason = specific["permissionDecisionReason"].get<std::string>();
                if (specific.contains("additionalContext") && specific["additionalContext"].is_string()) outcome.context += (outcome.context.empty() ? "" : "\n") + specific["additionalContext"].get<std::string>();
            }
            if (reply.contains("additionalContext") && reply["additionalContext"].is_string()) outcome.context += (outcome.context.empty() ? "" : "\n") + reply["additionalContext"].get<std::string>();
            if (reply.contains("continue") && reply["continue"].is_boolean() && !reply["continue"].get<bool>()) {
                decision = "deny";
                if (reason.empty()) reason = word(reply, "stopReason");
            }
            if (decision == "deny" || decision == "block") {
                outcome.deny = true;
                outcome.reason += (outcome.reason.empty() ? "" : "\n") + (reason.empty() ? "A hook refused it." : reason);
            } else if (decision == "allow" || decision == "approve") {
                outcome.allow = true;
            }
        } else if (ran.exit_code == 0 && !trim(ran.out).empty() && (event == "UserPromptSubmit" || event == "SessionStart")) {
            // Plain output from these events is context, as in Claude Code.
            outcome.context += (outcome.context.empty() ? "" : "\n") + utf8_prefix(trim(ran.out), 8000);
        }
    }
    if (outcome.deny) outcome.allow = false;
    return outcome;
}

std::string fingerprint(const std::vector<Command>& commands) {
    std::string text;
    for (const Command& command : commands) {
        if (command.project) text += command.event + "\x1f" + command.matcher + "\x1f" + command.command + "\x1e";
    }
    // FNV-1a, 64 bit.
    uint64_t hash = 1469598103934665603ULL;
    for (unsigned char c : text) {
        hash ^= c;
        hash *= 1099511628211ULL;
    }
    char out[17];
    std::snprintf(out, sizeof out, "%016llx", static_cast<unsigned long long>(hash));
    return out;
}

}  // namespace mason::hooks
