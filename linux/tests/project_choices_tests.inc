// docs/design/review-fixes.md §4: an experiment is a project of its own beside the one it was made from. It begins with what
// the user chose for that project, and what is changed later stays where it is changed.
#include "project_choices.hpp"

namespace {

/// A project with something of everything a user can choose for it.
struct ChosenProject : DataAtHome {
    const Workspace workspace;
    const std::string &root, outside = (base / "outside").string();
    ChosenProject() : workspace(committed(project)), root(workspace.root()) {
        trust::accept(root, data);
        policies::set_tool("web_fetch", false, root, data);
        policies::set_skill("release", false, root, data);
        policies::command("hooks on", workspace, data);
        policies::command("workflows check", workspace, data);
        project_notes::add("We use pnpm, not npm.", "", workspace, data);
        project_notes::add("The site starts here.", "a.txt", workspace, data);
        project_notes::dismiss("The project has tests.", root, data);
        ApprovalRules(data, root).add("run_command", "git push", false);
        ApprovalRules(data, root).add(saved_rules::kEdits, "src/");
        ApprovalRules(data, root).add(saved_rules::kHosts, "registry.npmjs.org");
        for (const std::string& path : {std::string("private"), root + "/keys.txt", outside + "/key.txt"}) sandbox::deny_read(data, root, path);
        for (const std::string& folder : {std::string("build"), outside + "/shared"}) sandbox::allow_write(data, root, folder);
        sandbox::pass_env(data, root, "DEPLOY_TOKEN");
        sandbox::set_local_servers(data, root, true);
        network_settings::set_project(data, root, "off");
    }
    static std::string committed(const fs::path& folder) {
        fs::create_directories(folder / "private");
        for (const char* file : {"a.txt", "keys.txt", "private/key.txt"}) std::ofstream(folder / file) << "one\n";
        CHECK(shell::run("git init -q . && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start", Workspace(folder.string()), false, 60).exit_code == 0);
        return folder.string();
    }
};

/// Everything Mason keeps for a folder, as text to compare.
std::string chosen_for(const std::string& folder, const fs::path& home) {
    std::string all;
    const auto line = [&](const std::string& what, const std::vector<std::string>& items) { all += what + ": " + join(items, ", ") + "\n"; };
    const std::optional<ProjectPolicy> policy = policies::load(home, folder, true);
    line("off", policy ? policy->disabled_tools : std::vector<std::string>{});
    line("skills off", policy ? policy->disabled_skills : std::vector<std::string>{});
    line("workflows", policy && policy->workflows ? *policy->workflows : std::vector<std::string>{"any"});
    line("hooks", {policy && policy->hooks ? "on" : "off"});
    std::vector<std::string> notes, rules;
    for (const ProjectNote& note : project_notes::load(home, folder)) notes.push_back(note.text + (project_notes::current(note, Workspace(folder)) ? "" : " (out of date)"));
    std::sort(notes.begin(), notes.end());
    line("notes", notes);
    line("dismissed", project_notes::dismissed(home, folder));
    const ApprovalRules saved(home, folder);
    for (const ApprovalRules::Rule& rule : saved.rules()) {
        if (!starts_with(rule.tool, "sandbox_")) rules.push_back(rule.label());
    }
    line("rules", rules);
    sandbox::ProjectSettings sandbox = sandbox::load(home, folder);
    std::sort(sandbox.deny_read.begin(), sandbox.deny_read.end());
    line("hidden", sandbox.deny_read);
    line("writable", sandbox.writable);
    line("variables", sandbox.env_pass);
    line("local servers", {sandbox.local_servers ? "on" : "off"});
    line("internet", {network_settings::project_mode(home, folder)});
    line("trusted", {trust::trusted(folder, home) ? "yes" : "no"});
    return all;
}

/// What a copy of ChosenProject begins with. What is hidden is hidden at both places, and a writable folder of the project
/// is the copy's own.
std::string chosen_at_first(const ChosenProject& box, const std::string& copy) {
    std::vector<std::string> hidden = {"private", box.root + "/private", box.root + "/keys.txt", copy + "/keys.txt", box.outside + "/key.txt"};
    std::sort(hidden.begin(), hidden.end());
    return "off: web_fetch\nskills off: release\nworkflows: check\nhooks: on\nnotes: The site starts here., We use pnpm, not npm.\ndismissed: The project has tests.\n"
           "rules: Always deny run command · git push, Always allow edits · src/, Always allow network · registry.npmjs.org\nhidden: " + join(hidden, ", ") + "\nwritable: " + copy + "/build, " +
           box.outside + "/shared\nvariables: DEPLOY_TOKEN\nlocal servers: on\ninternet: off\ntrusted: yes\n";
}

}  // namespace

static void test_experiment_choices() {
    const ChosenProject box;
    const std::string copy = box.root + "-try", before = chosen_for(box.root, box.data);
    // An earlier experiment by that name left these.
    fs::create_directories(copy);
    policies::set_tool("browse_page", false, copy, box.data);
    project_notes::add("An old note.", "", Workspace(copy), box.data);
    ApprovalRules(box.data, copy).add("run_command", "make");
    sandbox::allow_write(box.data, copy, box.outside + "/old");
    network_settings::set_project(box.data, copy, "web");
    fs::remove_all(copy);

    const auto differs = [](const std::string& found, const std::string& wanted) {
        CHECK(found == wanted);
        if (found != wanted) std::cerr << "    " << found << "  instead of\n    " << wanted;
    };
    CHECK(experiments::fork(box.workspace, "try", box.data).path == copy);
    differs(chosen_for(copy, box.data), chosen_at_first(box, copy));
    differs(chosen_for(box.root, box.data), before);

    // What is changed from here on stays where it is changed.
    const std::string begun = chosen_for(copy, box.data);
    policies::set_tool("run_command", false, box.root, box.data);
    ApprovalRules(box.data, box.root).remove(0);
    project_notes::clear(box.root, box.data);
    network_settings::set_project(box.data, box.root, "");
    differs(chosen_for(copy, box.data), begun);
    const std::string changed = chosen_for(box.root, box.data);
    policies::command("clear", Workspace(copy), box.data);
    ApprovalRules(box.data, copy).remove(1);
    project_notes::add("A new note.", "", Workspace(copy), box.data);
    network_settings::set_project(box.data, copy, "ask");
    differs(chosen_for(box.root, box.data), changed);

    // One made from a background run's copy, which has no choices of its own, begins with the project's too, and so does a
    // worktree of `mason worktree`.
    const ChosenProject other;
    const BackgroundTask task = *background::task(background::start("/bin/true", other.workspace, "Tidy", {"http://127.0.0.1:1", "m", ""}, Permission::Auto, other.data), other.data);
    CHECK(task.isolated());
    const std::string second = experiments::fork(Workspace(task.run_in), "try", other.data).path;
    differs(chosen_for(second, other.data), chosen_at_first(other, second));
    const std::string tree = (other.base / "tree").string();
    CHECK(script::run({"worktree", "--workspace", other.root, "--destination", tree, "--branch", "mason/tree"}, [](const std::string&) {}) == 0);
    differs(chosen_for(tree, other.data), chosen_at_first(other, tree));

    // Nothing was chosen: nothing is written.
    const DataAtHome plain;
    experiments::fork(Workspace(ChosenProject::committed(plain.project)), "try", plain.data);
    for (const char* name : {"project-policies", "project-notes", "approval-rules", "network-projects.json", trust::kFile}) CHECK(!fs::exists(plain.data / name));
}

static void test_experiment_without_choices() {
    const ChosenProject box;
    const std::string copy = box.root + "-try";
    // The project's own files, and those that an earlier experiment by that name left.
    fs::create_directories(copy);
    policies::set_tool("browse_page", false, copy, box.data);
    project_notes::add("An old note.", "", Workspace(copy), box.data);
    ApprovalRules(box.data, copy).add("run_command", "make");
    fs::remove_all(copy);
    std::vector<fs::path> files = {box.data / "network-projects.json"};
    for (const char* folder : {"project-policies", "project-notes", "approval-rules"}) {
        for (const auto& entry : fs::directory_iterator(box.data / folder)) {
            if (ends_with(entry.path().string(), ".json") && !ends_with(entry.path().string(), ".dismissed.json")) files.push_back(entry.path());
        }
    }
    CHECK(files.size() == 7);
    for (const fs::path& file : files) {
        const std::string kept = read_file(file);
        put_bytes(file, kept.substr(0, kept.size() / 2));
        // In one made now, everything would be on and allowed.
        const std::string said = said_by([&] { experiments::fork(box.workspace, "try", box.data); });
        const bool none = has(said, " could not be read") && has(said, file.filename().string()) && !fs::exists(copy) && experiments::load(box.data).empty() && read_file(file) == kept.substr(0, kept.size() / 2);
        CHECK(none);
        if (!none) std::cerr << "    " << file << ": " << said << "\n";
        CHECK(script::run({"worktree", "--workspace", box.root, "--destination", copy, "--branch", "mason/tree"}, [](const std::string&) {}) == 1 && !fs::exists(copy));
        put_bytes(file, kept);
    }
    CHECK(shell::run("git branch --list 'mason/*'", box.workspace, false, 60).output.empty());
    CHECK(experiments::fork(box.workspace, "try", box.data).path == copy);
}

// A folder can stand in a deleted file's place, and a staged file can be gone again. The copy begins as the project is, without
// what the repository ignores.
static void test_experiment_after_deleting() {
    const DataAtHome box;
    const Workspace project(ChosenProject::committed(box.project));
    CHECK(shell::run("echo .env > .gitignore && git add . && git commit -qm rules && rm a.txt keys.txt && mkdir keys.txt && echo new > keys.txt/new.txt && echo secret > keys.txt/.env && "
                     "echo two > staged.txt && git add staged.txt && rm staged.txt", project, false, 60).exit_code == 0);
    const std::string said = said_by([&] { experiments::fork(project, "try", box.data); });
    CHECK(said.empty());
    if (!said.empty()) std::cerr << "    " << said << "\n";
    const std::vector<Experiment> made = experiments::load(box.data);
    CHECK(made.size() == 1);
    if (made.empty()) return;
    CHECK(shell::run("git ls-files && cat keys.txt/new.txt", Workspace(made[0].path), false, 60).output == ".gitignore\nkeys.txt/new.txt\nprivate/key.txt\nnew\n");
    CHECK(!fs::exists(fs::path(made[0].path) / "keys.txt/.env"));
}
