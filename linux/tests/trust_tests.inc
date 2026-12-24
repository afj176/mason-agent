// docs/design/review-fixes.md §4: a folder is trusted once before Mason works in it, a run without that leaves out the
// parts of the project that act by themselves, an AGENTS.md reads only files it may, and a command from the project's own
// files is a command like any other. Nothing here runs a model.
#include "imports.hpp"
#include "project_command.hpp"
#include "trust.hpp"

namespace {

/// Folders of a test: `data` is Mason's data folder, `user` the user's home folder.
struct TrustArea {
    fs::path base = fs::weakly_canonical(fs::temp_directory_path()) / ("mason-trust-" + new_id().substr(0, 12));
    fs::path data = made("data"), user = made("user");
    ~TrustArea() {
        SessionStore::flush();
        for (const fs::path& file : session_lock::held_in(data / "sessions")) session_lock::release(file);
        std::error_code ignored;
        fs::remove_all(base, ignored);
    }
    std::string at(const std::string& path) const { return path.empty() ? base.string() : (base / path).string(); }
    fs::path made(const std::string& path) const {
        fs::create_directories(base / path);
        return base / path;
    }
    void put(const std::string& path, const std::string& text) const {
        fs::create_directories((base / path).parent_path());
        std::ofstream(base / path, std::ios::binary) << text;
    }
    std::string text(const std::string& path) const { return fs::exists(base / path) ? read_file(base / path) : ""; }
    bool trusted(const std::string& path) const { return trust::trusted(at(path), data); }
    std::string accept(const std::string& path) const { return trust::accept(at(path), data); }
};

size_t times(const std::string& text, const std::string& what) {
    size_t count = 0;
    for (size_t at = text.find(what); at != std::string::npos; at = text.find(what, at + what.size())) count++;
    return count;
}
bool has(const std::string& text, const std::string& what) { return text.find(what) != std::string::npos; }

std::string words_of(const std::vector<ChatMessage>& messages) {
    std::string all;
    for (const ChatMessage& message : messages) all += message.content + "\n";
    return all;
}

/// A project whose workflow runs before every check and leaves a line beside the project each time, with the user's
/// policy for it: the project's hooks run.
Workspace with_workflow(const TrustArea& area, const std::string& name) {
    area.put(name + "/mason.workflows.json", R"J({"version": 1, "workflows": {"tests": {"executable": "sh", "arguments": ["-c", "echo ran >> ../)J" + name + R"J(-ran.txt"], "beforeVerify": true}}})J");
    const Workspace workspace(area.at(name));
    policies::command("hooks on", workspace, area.data);
    return workspace;
}
size_t ran(const TrustArea& area, const Session& session) { return times(area.text(fs::path(session.workspace).filename().string() + "-ran.txt"), "ran\n"); }

}  // namespace

static void test_trusted_folders() {
    TrustArea area;
    const std::string project = area.made("project").string(), list = std::string("data/") + trust::kFile;
    area.made("project/src/deep");
    area.made("project-two");
    CHECK(!area.trusted("project") && area.text(list).empty());  // looking saves nothing
    CHECK(area.accept("project").empty() && area.trusted("project"));  // the user's yes is kept
    const json saved = json::parse(area.text(list), nullptr, false);
    CHECK(saved.is_object() && saved["version"] == 1 && saved["folders"] == json::array({project}));
    CHECK(area.trusted("project/src/deep") && trust::trusted(project + "/", area.data));  // a folder inside a trusted one
    CHECK(!area.trusted("project-two") && !area.trusted(""));  // neither a neighbour with a longer name nor the folder above
    fs::create_directory_symlink(project, area.base / "way-in");
    fs::create_directory_symlink(area.base / "project-two", area.base / "project/way-out");
    CHECK(area.trusted("way-in") && !area.trusted("project/way-out"));  // links are followed, in and out
    area.accept("project/src");
    CHECK(times(area.text(list), "project") == 1);  // a folder inside a trusted one isn't listed again

    trust::forget(project, area.data);
    CHECK(!area.trusted("project"));  // a project removed from Mason is asked about again

    // A list that can't be read asks again and is never written over.
    const std::string broken = R"({"version":1,"folders":["/Work)";
    area.put(list, broken);
    trust::first_start(area.data, area.user.string());
    CHECK(!area.trusted("project") && area.text(list) == broken);
    const std::string note = area.accept("project");
    CHECK(area.text("data/trusted-folders.damaged.json") == broken && has(note, "trusted-folders.damaged.json") && area.trusted("project"));
    area.put(list, broken);
    area.accept("project");
    CHECK(area.text("data/trusted-folders.damaged.json") == broken && area.text("data/trusted-folders.damaged-2.json") == broken);  // the first one stays
    // One without its content, as a power cut can leave it, holds nothing to keep.
    for (const std::string& empty : {std::string(), std::string(40, '\0')}) {
        area.put(list, empty);
        CHECK(!area.trusted("project") && area.accept("project").empty() && area.trusted("project") && !fs::exists(area.data / "trusted-folders.damaged-3.json"));
    }

    // The app and mason can answer at the same moment.
    std::vector<std::thread> answering;
    for (int index = 0; index < 12; index++) answering.emplace_back([&area, path = area.made("many/p" + std::to_string(index)).string()] { trust::accept(path, area.data); });
    for (std::thread& each : answering) each.join();
    bool all = area.trusted("project");
    for (int index = 0; index < 12; index++) all = all && area.trusted("many/p" + std::to_string(index));
    CHECK(all);  // answers given at the same time are all kept

    // A data folder that can't be written: the answer counts until Mason closes.
    area.put("blocked", "a file where the folder should be");
    CHECK(starts_with(trust::accept(project, area.base / "blocked"), "Mason couldn't save that you trust this folder, so it asks again next time. "));
    CHECK(trust::trusted(project, area.base / "blocked") && !trust::trusted(area.at("project-two"), area.base / "blocked"));

    CHECK(std::string(trust::kTitle) == "Trust this folder?" && std::string(trust::kAccept) == "Trust this folder" && std::string(trust::kCancel) == "Cancel" && std::string(trust::kLeave) == "Leave");
    CHECK(std::string(trust::kText) == "Mason can edit files and run commands here, and follows the project's own instructions, workflows and hooks. Continue only if you made this project or trust where it came from.");
    CHECK(std::string(trust::kLeftOut) == "This folder isn't trusted yet, so its workflows, hooks and imports were left out. Open it in mason once, or add --trust.");
}

static void test_trust_first_start() {
    TrustArea area;
    for (const char* name : {"worked", "older", "project", "nightly", "later", "data/worktrees/project-0123abcd"}) area.made(name);
    {
        SessionStore store(area.data);
        const auto worked_in = [&](const std::string& folder, const std::string& project = "") {
            Session session = store.create(folder);
            session.project = project;
            store.save(session);
        };
        for (const std::string& folder : {area.at("worked"), area.at("data/worktrees/project-0123abcd"), area.user.string(), area.at(""), std::string("/")}) worked_in(folder);
        worked_in(area.at("data/worktrees/project-0123abcd"), area.at("project"));
        SessionStore::flush();
        // A session the index doesn't list, as an older Mason leaves it.
        area.put("data/sessions/" + new_id() + ".json", json{{"workspace", area.at("older")}, {"turns", "in a form this test doesn't write"}}.dump());
        Schedule nightly;
        nightly.name = "nightly";
        nightly.workspace = area.at("nightly");
        nightly.prompt = "Tidy";
        schedules::save({nightly}, area.data);
        // The user's home folder here is inside the test's own, which is one of the folders with a session.
        trust::first_start(area.data, area.user.string());
        for (const char* name : {"worked", "older", "project", "nightly"}) CHECK(area.trusted(name));
        CHECK(!area.trusted("user") && !area.trusted("later") && !area.trusted("") && !trust::trusted("/", area.data));  // that would cover everything
        CHECK(!has(area.text(std::string("data/") + trust::kFile), "worktrees"));  // Mason's own data folder isn't listed
        worked_in(area.at("later"));
        SessionStore::flush();
        trust::first_start(area.data, area.user.string());
        CHECK(!area.trusted("later"));  // it happens once
        area.accept("user");
        CHECK(area.trusted("user/notes"));  // the user can still trust the home folder by name
    }
    const fs::path empty = area.made("new-computer");
    std::vector<std::thread> starting;
    for (int index = 0; index < 6; index++) starting.emplace_back([&] { trust::first_start(empty, area.user.string()); });
    for (std::thread& each : starting) each.join();
    CHECK(fs::exists(empty / trust::kFile) && !trust::trusted(area.at("worked"), empty));  // a computer Mason is new on starts with an empty list
}

static void test_trusted_copies() {
    TrustArea area;
    const Workspace project(area.made("project").string()), other(area.made("other").string());
    for (const Workspace* each : {&project, &other}) {
        area.put(fs::path(each->root()).filename().string() + "/a.txt", "a\n");
        CHECK(shell::run("git init -q . && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start", *each, false, 60).exit_code == 0);
    }
    const BackgroundTask run = *background::task(background::start("/bin/true", project, "Tidy", {"http://127.0.0.1:1", "m", ""}, Permission::Auto, area.data), area.data);
    const fs::path stray = area.made("data/worktrees/somewhere-else");
    CHECK(run.isolated() && trust::within(area.data.string(), run.run_in));
    CHECK(trust::project_of(run.run_in + "/src", area.data) == project.root() && trust::project_of(project.root(), area.data) == project.root());
    CHECK(!trust::trusted(run.run_in, area.data));
    trust::accept(run.run_in, area.data);  // the project is what the user is asked about
    CHECK(area.trusted("project") && trust::trusted(run.run_in, area.data) && !trust::trusted(stray.string(), area.data));
    // A fork Mason makes beside a project is trusted when the project is.
    CHECK(trust::trusted(experiments::fork(project, "try", area.data).path, area.data));
    CHECK(!trust::trusted(experiments::fork(other, "try", area.data).path, area.data));
}

static void test_imports() {
    TrustArea area;
    const std::string app = area.made("app").string();
    bool left_out = false;
    const auto read = [&](bool trusted = true) {
        Imports imports(app, trusted, area.user.string());
        const std::string said = instructions::context(app, imports);
        left_out = imports.left_out();
        return said;
    };
    area.put("beside.txt", "BESIDE-SECRET");
    area.put("elsewhere/notes.md", "ELSEWHERE-SECRET");
    area.put("app/docs/style.md", "STYLE-RULE");
    area.put("app/docs/names.md", "NAMES-RULE");
    area.put("app/.env", "ENV-SECRET");
    area.put("app/keys/server.pem", "KEY-SECRET");
    area.put("app/.git/config", "GIT-SECRET");
    area.put("user/.aws/credentials", "AWS-SECRET");
    fs::create_directory_symlink(area.base / "elsewhere", fs::path(app) / "linked");
    fs::create_directory_symlink(fs::path(app) / "docs", fs::path(app) / "again");

    area.put("app/AGENTS.md", "Follow @docs/style.md and @docs/names.md\nSee @docs/style.md again, and @again/style.md\n");
    std::string said = read();
    CHECK(has(said, "Follow @docs/style.md and @docs/names.md\n") && has(said, "NAMES-RULE") && !has(said, "not read"));
    CHECK(times(said, "STYLE-RULE") == 1);  // a file is read once, also when a link leads to it

    area.put("app/AGENTS.md", "Beside: @../beside.txt\nHome: @~/.aws/credentials\nLink: @linked/notes.md\nWhole: @" + area.at("beside.txt") + "\nEnd.\n");
    said = read();
    CHECK(!has(said, "SECRET"));
    for (const std::string& line : {std::string("Beside: @../beside.txt"), std::string("Home: @~/.aws/credentials"), std::string("Link: @linked/notes.md"), "Whole: @" + area.at("beside.txt")}) {
        CHECK(has(said, line + " [not read: outside the project]\n"));  // the line stays as written, with a note
    }

    area.put("app/AGENTS.md", "@.env\n@keys/server.pem\nBoth @.git/config and @docs/style.md\nEnd.\n");
    said = read();
    CHECK(!has(said, "SECRET") && has(said, "@.env [not read: a protected file]\n") && has(said, "@keys/server.pem [not read: a protected file]\n"));
    CHECK(has(said, "Both @.git/config and @docs/style.md [@.git/config not read: a protected file]\n") && has(said, "STYLE-RULE"));

    // A package, a person, a file that isn't there and code get no note.
    area.put("app/AGENTS.md", "Install @types/node and @scope/pkg.name, ask @sam or sam@example.com, see @docs/missing.md\n```\n@docs/style.md\n@../beside.txt\n```\n");
    said = read();
    CHECK(has(said, "Install @types/node") && !has(said, "not read") && !has(said, "STYLE-RULE"));

    // While the folder isn't trusted its instructions are read and their imports are not.
    area.put("app/AGENTS.md", "RULE-ONE\n@docs/style.md\n@../beside.txt\nEnd.\n");
    said = read(false);
    CHECK(has(said, "RULE-ONE") && has(said, "@docs/style.md [not read: this folder isn't trusted]\n") && has(said, "@../beside.txt [not read: outside the project]\n"));
    CHECK(!has(said, "STYLE-RULE") && left_out);
    area.put("app/AGENTS.md", "RULE-ONE\n@../beside.txt\n");
    read(false);
    CHECK(!left_out);  // a file that is never read isn't counted as left out

    // A folder's own AGENTS.md, given when the agent works in it.
    area.put("app/AGENTS.md", "ROOT-RULE");
    area.put("app/src/AGENTS.md", "SRC-RULE\n@../docs/style.md\n@../../beside.txt\n");
    area.put("app/src/a.txt", "a");
    area.put("AGENTS.md", "ABOVE-RULE");
    area.put("elsewhere/AGENTS.md", "LINKED-RULE");
    Imports imports(app, true, area.user.string());
    const std::string nested = instructions::for_path(app, "src/a.txt", imports);
    CHECK(has(nested, "SRC-RULE") && has(nested, "STYLE-RULE") && has(nested, "@../../beside.txt [not read: outside the project]"));
    CHECK(instructions::for_path(app, "linked/notes.md", imports).empty() && instructions::for_path(app, "../beside.txt", imports).empty());  // folders outside the project give none

    // The user's own file may name files in the user's own folders, but no protected ones, in any project.
    area.put("user/rules/mine.md", "MY-RULE");
    area.put("user/.ssh/id_rsa", "SSH-SECRET");
    area.put("user/.mason/AGENTS.md", "PERSONAL\n@~/rules/mine.md\n@~/.ssh/id_rsa\n@../../beside.txt\nEnd.\n");
    said = read(false);
    CHECK(has(said, "MY-RULE") && has(said, "@~/.ssh/id_rsa [not read: a protected file]\n") && has(said, "@../../beside.txt [not read: outside your folders]\n") && !has(said, "SECRET"));

    // An instructions file that is a link: one that stays inside is read, one that leads elsewhere waits until the folder
    // is trusted, and a protected file is never read.
    area.put("app/docs/AGENTS.md", "INSIDE-RULE");
    area.put("shared/AGENTS.md", "SHARED-RULE");
    const auto link = [&](const std::string& target) {
        fs::remove(fs::path(app) / "AGENTS.md");
        fs::create_symlink(target, fs::path(app) / "AGENTS.md");
    };
    link("docs/AGENTS.md");
    CHECK(has(read(false), "INSIDE-RULE"));
    link("../shared/AGENTS.md");
    said = read(false);
    CHECK(left_out && !has(said, "SHARED-RULE") && has(read(), "SHARED-RULE"));
    link(".env");
    CHECK(!has(read(), "SECRET"));
}

static void test_untrusted_run() {
    TrustArea area;
    SessionStore store(area.data);
    const Workspace workspace = with_workflow(area, "project");
    area.put("project/AGENTS.md", "READ-RULE\n@docs/style.md\n");
    area.put("project/docs/style.md", "STYLE-RULE");
    area.put("project/.mason/hooks.json", R"J({"hooks": {"UserPromptSubmit": [{"hooks": [{"type": "command", "command": "echo hook >> ../hook-ran.txt"}]}]}})J");
    int asked = 0;
    std::string prompt;
    const auto run = [&](Session& session, const std::string& request) {
        ScriptedModel model;
        model.replies = {say("A small project.")};
        int said = 0;
        Agent agent(store, model, [&](const ApprovalRequest&) { asked++; return true; }, [&](const AgentEvent& event) {
            if (event.kind == AgentEvent::Kind::Check && event.state == kNoteState && event.text == trust::kLeftOut) said++;
        });
        agent.set_hooks_need_sandbox(false);
        agent.run(session, request);
        prompt = model.seen.empty() ? "" : words_of(model.seen[0]);
        return said;
    };
    const auto lines = [](const Turn& turn) { return std::count_if(turn.notes.begin(), turn.notes.end(), [](const TurnNote& note) { return note.text == trust::kLeftOut && note.state == kNoteState; }); };

    // At Full access a question about the project runs none of its workflows and hooks.
    Session session = store.create(workspace.root(), Permission::FullAccess);
    CHECK(run(session, "What is this project?") == 1 && session.state == "Completed");
    CHECK(ran(area, session) == 0 && area.text("hook-ran.txt").empty() && asked == 0);
    CHECK(has(prompt, "READ-RULE") && !has(prompt, "STYLE-RULE"));  // its instructions are followed without their imports
    CHECK(session.verification == "Project verification not run");
    CHECK(lines(session.turns.back()) == 1);  // said once, and kept with the request
    // It shows like a line of Mason's own, live and later.
    const live::Turn shown = live::replay(session.turns.back(), {});
    CHECK(std::count_if(shown.items.begin(), shown.items.end(), [](const live::Item& item) { return item.kind == live::ItemKind::Check && item.state == kNoteState && item.text == trust::kLeftOut; }) == 1);

    Session plan = store.create(workspace.root(), Permission::ReadOnly);
    CHECK(run(plan, "What is this project?") == 1 && !has(prompt, "STYLE-RULE") && area.text("hook-ran.txt").empty());  // nor at Plan
    area.made("plain");
    Session plain = store.create(area.at("plain"), Permission::FullAccess);
    CHECK(run(plain, "What is this project?") == 0 && lines(plain.turns.back()) == 0);  // a folder with none of those parts says nothing

    area.accept("project");
    Session known = store.create(workspace.root(), Permission::FullAccess);
    CHECK(run(known, "What is this project?") == 0);
    CHECK(ran(area, known) == 1 && times(area.text("hook-ran.txt"), "hook") == 1 && has(prompt, "STYLE-RULE"));  // trusted: they are used
    CHECK(known.verification == "Project verification passed");
}

static void test_workflow_before_check() {
    TrustArea area;
    SessionStore store(area.data);
    int count = 0;
    std::vector<ApprovalRequest> asked;
    bool answer = false;
    const auto fresh = [&](Permission permission) {
        asked.clear();
        const Workspace workspace = with_workflow(area, "project-" + std::to_string(++count));
        trust::accept(workspace.root(), area.data);
        return store.create(workspace.root(), permission);
    };
    const auto run = [&](Session& session, bool changes = true) {
        ScriptedModel model;
        if (changes) model.replies.push_back(call("write_file", {{"path", "a.txt"}, {"content", "a"}}));
        model.replies.push_back(say("Done."));
        model.replies.push_back(say("Asked again."));
        Agent agent(store, model, [&](const ApprovalRequest& request) {
            if (request.tool == "write_file") return true;
            asked.push_back(request);
            return answer;
        }, [](const AgentEvent&) {});
        agent.set_hooks_need_sandbox(false);
        agent.run(session, "Write a.txt");
        return model.seen.size();
    };
    const auto rule = [&](const Session& session, const std::string& tool, const std::string& prefix, bool allow) { ApprovalRules(area.data, session.workspace).add(tool, prefix, allow); };

    for (const Permission level : {Permission::ReviewEdits, Permission::WorkspaceEdits}) {
        answer = false;
        Session session = fresh(level);
        const size_t calls = run(session);
        CHECK(asked.size() == 1 && asked[0].tool == "run_workflow" && has(asked[0].title, "echo ran >> ../") && has(asked[0].detail, "workflow tests, from mason.workflows.json"));  // the command is shown
        CHECK(ran(area, session) == 0 && session.verification == "Project verification not run");
        CHECK(calls == 2);  // declined, it is not handed to the model to repair
        answer = true;
        session = fresh(level);
        run(session);
        CHECK(asked.size() == 1 && ran(area, session) == 1 && session.verification == "Project verification passed");
    }
    answer = false;
    Session session = fresh(Permission::WorkspaceEdits);
    run(session, false);
    CHECK(asked.empty() && ran(area, session) == 0);  // a request that changed nothing isn't worth the question
    session = fresh(Permission::WorkspaceEdits);
    rule(session, "run_command", "sh", true);
    run(session);
    CHECK(asked.size() == 1 && ran(area, session) == 0);  // a shell with a command of its own could run anything: no saved allow answers for it
    session = fresh(Permission::WorkspaceEdits);
    rule(session, "run_workflow", "workflow tests", true);
    run(session);
    CHECK(asked.empty() && ran(area, session) == 1);  // one saved for the workflow by its name does
    session = fresh(Permission::WorkspaceEdits);
    access_tools::set_commands_allowed(session.id, true);
    run(session);
    CHECK(asked.empty() && ran(area, session) == 1);  // commands allowed for the session include it
    for (const Permission level : {Permission::Auto, Permission::FullAccess}) {
        session = fresh(level);
        run(session);
        CHECK(asked.empty() && ran(area, session) == 1);  // it runs as commands do there
        for (const auto& [tool, prefix] : std::vector<std::pair<std::string, std::string>>{{"run_command", "sh"}, {"run_workflow", "workflow tests"}}) {
            session = fresh(level);
            rule(session, tool, prefix, false);
            run(session);
            CHECK(asked.empty() && ran(area, session) == 0 && session.verification == "Project verification not run");  // a saved refusal holds
        }
    }
    session = fresh(Permission::ReadOnly);
    run(session, false);
    CHECK(asked.empty() && ran(area, session) == 0);  // never at Plan
    session = fresh(Permission::WorkspaceEdits);
    policies::command("hooks off", Workspace(session.workspace), area.data);
    run(session);
    CHECK(asked.empty() && ran(area, session) == 0);  // and not while the user's policy keeps the project's hooks off
    // mason exec keeps its session in a journal of its own: what the user trusts and saved is in Mason's data folder.
    SessionStore journal(area.at("journal"));
    for (const bool refused : {false, true}) {
        session = journal.create(fresh(Permission::FullAccess).workspace, Permission::FullAccess);
        policies::command("hooks on", Workspace(session.workspace), journal.home());
        if (refused) rule(session, "run_workflow", "workflow tests", false);
        ScriptedModel model;
        model.replies = {say("Done.")};
        Agent agent(journal, model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}, area.data);
        agent.set_hooks_need_sandbox(false);
        agent.run(session, "What is this?");
        CHECK(ran(area, session) == (refused ? 0 : 1));
    }
    if (shell::sandbox_available()) {
        // In Auto it runs in the sandbox, where the file beside the project can't be reached, and at Full access outside it.
        for (const Permission level : {Permission::Auto, Permission::FullAccess}) {
            session = fresh(level);
            ScriptedModel model;
            model.replies = {say("Done."), say("Fixed.")};
            Agent(store, model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {}).run(session, "What is this?");
            CHECK(ran(area, session) == (level == Permission::FullAccess ? 1 : 0) && session.verification != "Project verification not run");
        }
    }
}

static void test_milestone_rules() {
    TrustArea area;
    area.put("app/mason.workflows.json", R"J({"version": 1, "workflows": {"tests": {"executable": "git", "arguments": ["status"]}}})J");
    const Workspace workspace(area.at("app"));
    Session session;
    session.workspace = workspace.root();
    const auto may = [&](const std::string& name) -> std::string {
        try {
            return project_command::may_check(name, workspace, session, area.data) ? "runs" : "needs Auto";
        } catch (const Error& error) {
            return error.what();
        }
    };
    const auto at_each = [&](const std::string& below, const std::string& above) {
        bool all = true;
        for (const Permission level : {Permission::ReadOnly, Permission::ReviewEdits, Permission::WorkspaceEdits, Permission::Auto, Permission::FullAccess}) {
            session.permission = level;
            all = all && may("tests") == (auto_or_full(level) ? above : below);
        }
        return all;
    };
    // Never in a folder that isn't trusted; what the user checks by eye runs nothing.
    CHECK(at_each(project_command::kNotTrusted, project_command::kNotTrusted) && may("") == "runs");
    trust::accept(workspace.root(), area.data);
    CHECK(at_each("needs Auto", "runs"));
    ApprovalRules(area.data, workspace.root()).add("run_command", "git status");
    CHECK(at_each("runs", "runs"));  // a saved allow for the command answers
    ApprovalRules(area.data, workspace.root()).add("run_workflow", "workflow tests", false);
    CHECK(at_each(project_command::kRefused, project_command::kRefused));  // a saved refusal holds at every level
    area.put("app/mason.workflows.json", "{");
    session.permission = Permission::Auto;
    CHECK(may("") == "runs");  // what the user checks by eye doesn't need the file
}

static void test_project_server() {
    TrustArea area;
    const auto serves = [&](const std::string& script) { area.put("app/mason.workflows.json", R"J({"version": 1, "workflows": {"dev": {"executable": "npm", "arguments": ["run", ")J" + script + R"J("]}}})J"); };
    serves("dev");
    const Workspace workspace(area.at("app"));
    Session session;
    session.workspace = workspace.root();
    using Answer = project_command::Server::Answer;
    const auto asks = [&]() -> std::string {
        const project_command::Server found = project_command::server("dev", workspace, session, area.data);
        return found.answer == Answer::Starts ? "starts" : found.answer == Answer::Refused ? "refused" : found.question.title;
    };
    const std::vector<Permission> levels = {Permission::ReviewEdits, Permission::WorkspaceEdits, Permission::Auto, Permission::ReadOnly};
    for (const Permission level : levels) {
        session.permission = level;
        CHECK(asks() == "refused");  // never in a folder that isn't trusted
    }
    trust::accept(workspace.root(), area.data);
    for (const Permission level : levels) {
        session.permission = level;
        CHECK(asks() == "Run the workflow dev: " + workflows::command_line(workflows::load(workspace)["dev"]));  // the command is shown
    }
    session.permission = Permission::FullAccess;
    CHECK(asks() == "starts");
    session.permission = Permission::Auto;
    const project_command::Server shown = project_command::server("dev", workspace, session, area.data);
    serves("other");
    project_command::allow_server(shown.command, session.id);
    CHECK(has(shown.question.title, shown.command) && has(shown.command, "'dev'"));  // a yes starts what was shown
    CHECK(has(asks(), "other"));  // what the file says since then is asked about
    serves("dev");
    CHECK(asks() == "starts");  // asked once
    session.id = new_id();
    access_tools::set_commands_allowed(session.id, true);
    CHECK(asks() == "starts");  // every command is allowed this session
    access_tools::set_commands_allowed(session.id, false);
    ApprovalRules(area.data, workspace.root()).add("run_command", "npm run");
    CHECK(asks() == "starts");  // a saved rule answers
    ApprovalRules(area.data, workspace.root()).add("run_workflow", "workflow dev", false);
    session.permission = Permission::FullAccess;
    CHECK(asks() == "refused");  // a saved refusal holds at Full access too
    CHECK_THROWS(project_command::server("missing", workspace, session, area.data));
}

static void test_exec_left_out() {
    TrustArea area;
    area.put("project/AGENTS.md", "READ-RULE\n@docs/style.md\n");
    area.put("project/docs/style.md", "STYLE-RULE");
    const char* before = std::getenv("MASON_DATA_HOME");
    const std::string kept = before ? before : "";
    ::setenv("MASON_DATA_HOME", area.data.c_str(), 1);
    std::string prompt, said;
    json checks;
    const auto exec = [&](const std::vector<std::string>& more) {
        ScriptedModel model;
        model.replies = {say("A small project.")};
        std::vector<std::string> arguments = {"exec", "--workspace", area.at("project"), "--profile", area.at("journal-" + new_id()), "--prompt", "What is this?"};
        arguments.insert(arguments.end(), more.begin(), more.end());
        std::ostringstream words;
        std::streambuf* const screen = std::cerr.rdbuf(words.rdbuf());
        const int code = script::run(arguments, [&](const std::string& line) {
            const json event = json::parse(line, nullptr, false);
            if (event.is_object() && event["type"] == "run.checks") checks = event["data"];
        }, &model);
        std::cerr.rdbuf(screen);
        said = words.str();
        prompt = model.seen.empty() ? "" : words_of(model.seen[0]);
        return code;
    };
    CHECK(exec({}) == 0 && said == std::string(trust::kLeftOut) + "\n");  // once, apart from the JSON lines
    CHECK(checks["leftOut"] == trust::kLeftOut && has(prompt, "READ-RULE") && !has(prompt, "STYLE-RULE"));
    CHECK(!area.trusted("project"));  // a run doesn't trust the folder by itself
    CHECK(exec({"--trust"}) == 0 && said.empty() && checks.contains("leftOut") && checks["leftOut"].is_null() && has(prompt, "STYLE-RULE") && area.trusted("project"));
    CHECK(exec({}) == 0 && said.empty() && has(prompt, "STYLE-RULE"));  // the answer is kept
    if (kept.empty()) ::unsetenv("MASON_DATA_HOME");
    else ::setenv("MASON_DATA_HOME", kept.c_str(), 1);
}
