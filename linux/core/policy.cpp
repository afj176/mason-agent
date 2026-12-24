#include "policy.hpp"

#include "experiments.hpp"
#include "saved_file.hpp"

#include <algorithm>
#include <map>
#include <set>

namespace mason {

std::string canonical_tool(const std::string& name) {
    const std::string trimmed = trim(name);
    static const std::map<std::string, std::string> offered = {
        {"read_lines", "read_file"},       {"apply_edits", "edit_file"},     {"apply_patch", "edit_file"},     {"create_file", "write_file"},
        {"replace_file", "write_file"},    {"create_directory", "write_file"}, {"run_shell", "run_command"},   {"search_text", "search_files"},
        {"navigate_code", "find_symbol"},  {"repository_map", "find_symbol"}, {"inspect_symbol", "find_symbol"}, {"check_page", "browse_page"},
    };
    const auto found = offered.find(trimmed);
    return found == offered.end() ? trimmed : found->second;
}

void ProjectPolicy::check(const std::string& given, const std::string& workflow) const {
    const std::string tool = canonical_tool(given);
    // The loop cannot work without loading tool groups, so that is never switched off.
    if (tool == "enable_tools") return;
    const bool off = std::any_of(disabled_tools.begin(), disabled_tools.end(), [&](const std::string& item) { return canonical_tool(item) == tool; });
    const bool unlisted = tool == "run_workflow" && workflows && std::find(workflows->begin(), workflows->end(), workflow) == workflows->end();
    if (off || unlisted) {
        throw Error("The project policy " + name + " does not allow " + (tool == "run_workflow" ? "the workflow " + workflow : tool) + ". The user set it; do not look for a way around it.");
    }
}

namespace policies {

namespace {

std::string real(const std::string& path) {
    std::error_code ignored;
    const fs::path resolved = fs::weakly_canonical(path, ignored);
    return resolved.empty() ? path : resolved.string();
}

fs::path file(const fs::path& home, const std::string& workspace) { return home / "project-policies" / (experiments::fingerprint(to_lower(real(workspace))) + ".json"); }

std::string described(const ProjectPolicy& policy) {
    auto listed = [](std::vector<std::string> items) {
        std::sort(items.begin(), items.end());
        return join(items, ", ");
    };
    std::string when = "never";
    if (policy.expires != 0) {
        char text[64] = "";
        std::tm local{};
        localtime_r(&policy.expires, &local);
        std::strftime(text, sizeof text, "%Y-%m-%d %H:%M", &local);
        when = std::string(text) + (policy.expires <= std::time(nullptr) ? " (lapsed)" : "");
    }
    return "Policy " + policy.name + "\ntools off   " + (policy.disabled_tools.empty() ? std::string("none") : listed(policy.disabled_tools)) +
           (policy.disabled_skills.empty() ? std::string() : "\nskills off  " + listed(policy.disabled_skills)) + "\nworkflows   " +
           (policy.workflows ? (policy.workflows->empty() ? std::string("none may run") : listed(*policy.workflows)) : std::string("any")) + "\nhooks       " +
           (policy.hooks ? "on: workflows marked afterEdit or beforeVerify run by themselves at Auto and Full access; below those Mason asks before one marked beforeVerify" : "off") + "\nexpires     " + when;
}

/// A new policy for the project, with nothing switched off.
ProjectPolicy fresh(const std::string& root) {
    ProjectPolicy policy;
    policy.name = "for " + fs::path(root).filename().string();
    policy.workspace = real(root);
    return policy;
}

constexpr const char* kPolicy = "This project's policy";

/// What a policy's file says. None when there is no file, or it is another folder's.
std::optional<ProjectPolicy> policy_from(const json& saved, const std::string& root) {
    if (saved_file::object(saved).empty()) return std::nullopt;
    if (saved.at("workspace").get<std::string>() != root) return std::nullopt;
    const auto names = [&](const char* key) { return saved.contains(key) ? saved[key].get<std::vector<std::string>>() : std::vector<std::string>(); };
    ProjectPolicy policy;
    policy.name = saved.value("name", "");
    policy.workspace = root;
    for (const std::string& tool : names("disabledTools")) {
        // Saved under an older name, switched off under the name offered now; each name once.
        const std::string name = canonical_tool(tool);
        if (std::find(policy.disabled_tools.begin(), policy.disabled_tools.end(), name) == policy.disabled_tools.end()) policy.disabled_tools.push_back(name);
    }
    policy.disabled_skills = names("disabledSkills");
    if (saved.contains("workflows")) policy.workflows = names("workflows");
    policy.expires = static_cast<std::time_t>(saved.value("expires", 0LL));
    policy.hooks = saved.value("hooks", false);
    return policy;
}

/// Adds or removes one name in a list, keeping it sorted and without repeats.
void switch_name(std::vector<std::string>& names, const std::string& name, bool off) {
    std::set<std::string> all(names.begin(), names.end());
    if (off) all.insert(name);
    else all.erase(name);
    names.assign(all.begin(), all.end());
}

}  // namespace

void set_tool(const std::string& tool, bool on, const std::string& workspace, const fs::path& home) {
    if (trim(tool).empty()) throw Error("Name a tool.");
    ProjectPolicy policy = load(home, workspace, true).value_or(fresh(workspace));
    switch_name(policy.disabled_tools, canonical_tool(tool), !on);
    set(policy, home, workspace);
}

void set_skill(const std::string& skill, bool on, const std::string& workspace, const fs::path& home) {
    if (trim(skill).empty()) throw Error("Name a skill.");
    ProjectPolicy policy = load(home, workspace, true).value_or(fresh(workspace));
    switch_name(policy.disabled_skills, trim(skill), !on);
    set(policy, home, workspace);
}

std::vector<std::string> disabled_tools(const fs::path& home, const std::string& workspace) {
    const std::optional<ProjectPolicy> policy = load(home, workspace);
    return policy ? policy->disabled_tools : std::vector<std::string>{};
}

std::vector<std::string> disabled_skills(const fs::path& home, const std::string& workspace) {
    const std::optional<ProjectPolicy> policy = load(home, workspace);
    return policy ? policy->disabled_skills : std::vector<std::string>{};
}

const char* const kUsage =
    "/policy                         This project's policy\n"
    "/policy disable TOOL…           Switch tools off for this project (enable TOOL… switches them back on)\n"
    "/policy workflows NAME…         The only workflows that may run (any: no limit)\n"
    "/policy hooks on|off            Whether workflows marked afterEdit or beforeVerify run by themselves, at Auto and Full access\n"
    "/policy expires DAYS            When the policy lapses (never: it stays)\n"
    "/policy name NAME               What the policy is called when it refuses something\n"
    "/policy clear                   Remove the policy";

std::optional<ProjectPolicy> load(const fs::path& home, const std::string& workspace, bool include_expired) {
    const fs::path path = file(home, workspace);
    std::optional<ProjectPolicy> policy;
    try {
        policy = saved_file::read(path, kPolicy, [root = real(workspace)](const json& saved) { return policy_from(saved, root); });
    } catch (const std::exception&) {
        throw Error(saved_file::unread_at(kPolicy, path));
    }
    if (policy && !include_expired && policy->expires != 0 && policy->expires <= std::time(nullptr)) return std::nullopt;
    return policy;
}

std::string problem(const fs::path& home, const std::string& workspace) {
    try {
        load(home, workspace);
        return "";
    } catch (const std::exception& error) {
        return error.what();
    }
}

void set(const std::optional<ProjectPolicy>& policy, const fs::path& home, const std::string& workspace) {
    const fs::path path = file(home, workspace);
    if ((real(home.string()) + "/").rfind(real(workspace) + "/", 0) == 0) throw Error("Policies are kept outside the project.");
    if (!policy) {
        std::error_code ignored;
        fs::remove(path, ignored);
        return;
    }
    bool valid = !policy->name.empty() && utf8_length(policy->name) <= 80 && policy->disabled_tools.size() <= 128 && policy->disabled_skills.size() <= 256 && (!policy->workflows || policy->workflows->size() <= 32);
    std::vector<std::string> names = policy->disabled_tools;
    names.insert(names.end(), policy->disabled_skills.begin(), policy->disabled_skills.end());
    if (policy->workflows) names.insert(names.end(), policy->workflows->begin(), policy->workflows->end());
    for (const std::string& item : names) valid = valid && !item.empty() && item.size() <= 80;
    if (!valid) throw Error("A policy has a name of up to 80 characters, up to 128 tools, 256 skills and 32 workflows.");
    json value = {{"name", policy->name}, {"workspace", policy->workspace}, {"disabledTools", policy->disabled_tools}, {"expires", static_cast<long long>(policy->expires)}, {"hooks", policy->hooks}};
    if (!policy->disabled_skills.empty()) value["disabledSkills"] = policy->disabled_skills;
    if (policy->workflows) value["workflows"] = *policy->workflows;
    saved_file::write(path, value.dump(2), kPolicy, [root = real(workspace)](const json& saved) { return policy_from(saved, root); });
}

std::string command(const std::string& rest, const Workspace& workspace, const fs::path& home) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    const std::string root = workspace.project();
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    if (verb == "clear") {
        set(std::nullopt, home, root);
        return "Removed this project's policy.";
    }
    const std::optional<ProjectPolicy> existing = load(home, root, true);
    if (words.empty()) {
        return existing ? described(*existing) : std::string("This project has no policy: every tool is available, any workflow may run, and hooks are off.\n") + kUsage;
    }
    ProjectPolicy policy = existing.value_or(fresh(root));
    std::vector<std::string> named(words.begin() + 1, words.end());
    if (verb == "disable" || verb == "enable") {
        for (std::string& name : named) name = canonical_tool(name);
    }
    if (verb == "disable") {
        if (named.empty()) throw Error("Name the tools to switch off.");
        std::set<std::string> all(policy.disabled_tools.begin(), policy.disabled_tools.end());
        all.insert(named.begin(), named.end());
        policy.disabled_tools.assign(all.begin(), all.end());
    } else if (verb == "enable") {
        if (named.empty()) throw Error("Name the tools to switch back on.");
        policy.disabled_tools.erase(std::remove_if(policy.disabled_tools.begin(), policy.disabled_tools.end(), [&](const std::string& tool) { return std::find(named.begin(), named.end(), tool) != named.end(); }),
                                    policy.disabled_tools.end());
    } else if (verb == "workflows") {
        if (named.empty()) throw Error("Name the workflows that may run, or any.");
        if (named.size() == 1 && to_lower(named[0]) == "any") policy.workflows.reset();
        else policy.workflows = named;
    } else if (verb == "hooks") {
        if (named.size() != 1 || (to_lower(named[0]) != "on" && to_lower(named[0]) != "off")) throw Error("Use /policy hooks on or /policy hooks off.");
        policy.hooks = to_lower(named[0]) == "on";
    } else if (verb == "expires") {
        if (named.size() != 1) throw Error("Use /policy expires DAYS, or /policy expires never.");
        if (to_lower(named[0]) == "never") {
            policy.expires = 0;
        } else {
            if (named[0].empty() || named[0].size() > 4 || named[0].find_first_not_of("0123456789") != std::string::npos || std::stoi(named[0]) < 1 || std::stoi(named[0]) > 3650) {
                throw Error("Use a number of days from 1 to 3650, or never.");
            }
            policy.expires = std::time(nullptr) + static_cast<std::time_t>(std::stoi(named[0])) * 86400;
        }
    } else if (verb == "name") {
        if (named.empty()) throw Error("Give the policy a name.");
        policy.name = join(named, " ");
    } else {
        return kUsage;
    }
    set(policy, home, root);
    return described(policy);
}

}  // namespace policies
}  // namespace mason
