// A saved file that can't be read (docs/design/review-fixes.md §26). What the user entered is never written over and is
// named; what Mason remembers for itself is put aside. Once the file is right again, everything goes on.
#include "message_box.hpp"
#include "saved_file.hpp"

namespace {
std::string said_by(const std::function<void()>& change) {
    try {
        change();
        return "";
    } catch (const std::exception& error) {
        return error.what();
    }
}
void put_bytes(const fs::path& file, const std::string& bytes) { std::ofstream(file, std::ios::binary | std::ios::trunc) << bytes; }
/// The one file in a folder whose name does not say more than NAME.json.
fs::path only_json(const fs::path& folder) {
    fs::path found;
    for (const auto& entry : fs::directory_iterator(folder)) {
        const std::string name = entry.path().filename().string();
        if (std::count(name.begin(), name.end(), '.') == 1 && ends_with(name, ".json")) found = entry.path();
    }
    return found;
}
int files_with(const fs::path& folder, const std::string& part) {
    int found = 0;
    for (const auto& entry : fs::directory_iterator(folder)) found += contains_text(entry.path().filename().string(), part) ? 1 : 0;
    return found;
}
/// Half of it, something else than what belongs there, and one byte too many.
std::vector<std::string> damages(const std::string& good) { return {good.substr(0, good.size() / 2), good[0] == '[' ? "{\"a\": 1}" : "[1]", good + "x"}; }

struct Entered {
    std::string what;                            ///< What the file holds, in the sentence about it.
    std::function<fs::path()> file;
    std::function<void()> first;                 ///< Saved before the damage.
    std::vector<std::function<void()>> changes;  ///< All of them leave a damaged file alone. The first one works again afterwards,
    std::function<bool()> after;                 ///< and then nothing of what was there before is lost.
    std::function<std::string()> problem;        ///< What the place that lists it says.
};
}  // namespace

void test_saved_by_the_user() {
    DataAtHome box;
    const fs::path home = box.data;
    std::ofstream(box.project / "calc.py") << "def add(a, b):\n    return a - b\n";
    const Workspace project(box.project.string());
    const std::string root = project.root();
    CHECK(shell::run("git init -q . && git symbolic-ref HEAD refs/heads/main && git config user.name t && git config user.email t@t.invalid && git add . && git commit -qm start", project, false).exit_code == 0);
    std::ofstream(box.project / "calc.py") << "def add(a, b):\n    return a + b\n";
    for (const char* name : {"models", "more"}) fs::create_directories(box.base / name);
    const ModelEndpoint coder{"http://127.0.0.1:8080/", "coder", ""}, other{"http://127.0.0.1:8080/", "other", ""};
    const auto server = [](const std::string& name) {
        McpServer one;
        one.name = name;
        one.endpoint = "http://127.0.0.1:9000/" + name;
        one.tools = {"search"};
        return one;
    };
    const auto servers = [&] {
        try {
            return mcp::all(home);
        } catch (const std::exception&) {
            return std::vector<McpServer>{};
        }
    };
    const auto draft = [&](const std::string& title) {
        const DeliveryReview reviewed = delivery::review(project, "main");
        delivery::draft(project, "main", reviewed.revision, title, {reviewed.patches.at(0).hunk.id}, home);
    };
    std::string note;  // the id of the first one

    const std::vector<Entered> all = {
        {"The list of model servers on other computers", [&] { return home / "remote-model-servers.json"; },
         [&] { add_remote_server(home, "http://192.168.1.9:8080/", "secret"); },
         {[&] { add_remote_server(home, "http://192.168.1.10:8080/", ""); }, [&] { remove_remote_server(home, "http://192.168.1.9:8080/"); }},
         [&] { const auto now = remote_servers(home); return now.size() == 2 && now[0].key == "secret" && now[1].url == "http://192.168.1.10:8080/"; },
         [&] { return remote_servers_problem(home); }},
        {"The list of MCP servers", [&] { return home / "mcp-servers.json"; },
         [&] { mcp::save({server("docs")}, home); },
         {[&] { auto now = servers(); now.push_back(server("notes")); mcp::save(now, home); }, [&] { mcp::save({}, home); }},
         [&] { const auto now = servers(); return now.size() == 2 && now[0].name == "docs" && now[1].name == "notes"; },
         [&] { return mcp::problem(home); }},
        {"The internet setting of this computer", [&] { return home / "network.json"; },
         [&] { network_settings::set_computer(home, "off"); },
         {[&] { network_settings::set_computer(home, "web"); }, [&] { network_settings::set_computer(home, "ask"); }},
         [&] { return network_settings::mode(home) == "web"; },
         [&] { return network_settings::computer_problem(home); }},
        {"The internet settings of your projects", [&] { return home / "network-projects.json"; },
         [&] { network_settings::set_project(home, "/work/one", "web"); },
         {[&] { network_settings::set_project(home, "/work/two", "off"); }, [&] { network_settings::set_project(home, "/work/one", ""); }},
         [&] { return network_settings::project_mode(home, "/work/one") == "web" && network_settings::project_mode(home, "/work/two") == "off"; },
         [&] { return network_settings::projects_problem(home); }},
        {"The sites always allowed in Chat", [&] { return home / "chat-hosts.json"; },
         [&] { network_settings::allow_in_chat(home, "docs.example.org"); },
         {[&] { network_settings::allow_in_chat(home, "start.example.com"); }, [&] { network_settings::forget_in_chat(home, "docs.example.org"); }},
         [&] { return network_settings::chat_hosts(home) == std::set<std::string>{"docs.example.org", "start.example.com"}; },
         [&] { return network_settings::chat_hosts_problem(home); }},
        {"The settings for computer use", [&] { return home / "computer-use.json"; },
         [&] { computer::Settings now; now.enabled = true; now.denied.push_back({"word", "Word"}); now.save(home); },
         {[&] { computer::Settings now = computer::Settings::load(home); now.always_allowed.push_back({"paint", "Paint"}); now.save(home); }, [&] { computer::command("off", home); }, [&] { computer::command("forget Word", home); }},
         [&] { const auto now = computer::Settings::load(home); return now.enabled && now.is_always("paint") && now.is_denied("word"); },
         [&] { return computer::Settings::problem(home); }},
        {"The generation settings", [&] { return home / "generation.json"; },
         [&] { generation::command("temperature 0.2", coder, home); },
         {[&] { generation::command("seed 7", other, home); }, [&] { generation::command("temperature default", coder, home); }},
         [&] { return generation::values(coder, home) == std::map<std::string, double>{{"temperature", 0.2}} && generation::values(other, home) == std::map<std::string, double>{{"seed", 7}}; },
         [&] { return generation::problem(home); }},
        {"The settings for reviewing changes", [&] { return home / "changes.json"; },
         [&] { keep::save_defaults(home, {keep::Mode::Keep, true}); },
         {[&] { keep::Defaults now = keep::defaults(home); now.mode = keep::Mode::Review; keep::save_defaults(home, now); }},
         [&] { const keep::Defaults now = keep::defaults(home); return now.mode == keep::Mode::Review && now.commit; },
         [&] { return keep::defaults_problem(home); }},
        {"The saved settings", [&] { return home / "preferences.json"; },
         [&] { change_model_folder("add", (box.base / "models").string()); },
         {[&] { change_model_folder("add", (box.base / "more").string()); }, [&] { Preferences now = Preferences::load(); now.step_limit = 7; now.save(true); }},
         [&] { return Preferences::load().model_folders.size() == 2; },
         [&] { return Preferences::problem(); }},
        {"The web search settings", [&] { return home / "web-search.json"; },
         [&] { search_settings::save(home, {search_settings::kSearxng, "http://localhost:8888"}); },
         {[&] { search_settings::Choice now = search_settings::load(home); now.provider = search_settings::kDuckDuckGo; search_settings::save(home, now); }},
         [&] { const auto now = search_settings::load(home); return now.provider == search_settings::kDuckDuckGo && now.searxng == "http://localhost:8888"; },
         [&] { return search_settings::problem(home); }},
        {"The saved web search keys", [&] { return search_settings::keys_path(home); },
         [&] { search_settings::save_key(home, search_settings::kBrave, "one"); },
         {[&] { search_settings::save_key(home, search_settings::kTavily, "two"); }, [&] { search_settings::remove_key(home, search_settings::kBrave); }},
         [&] { return search_settings::key(home, search_settings::kBrave) == "one" && search_settings::key(home, search_settings::kTavily) == "two" && (fs::status(search_settings::keys_path(home)).permissions() & fs::perms::others_all) == fs::perms::none; },
         nullptr},
        {"The saved design systems", [&] { return home / "design.json"; },
         [&] { design::choose_system(home, "/work/one", "design/brand"); },
         {[&] { design::choose_system(home, "/work/two", "design/other"); }, [&] { design::choose_system(home, "/work/one", ""); }},
         [&] { return design::chosen_system(home, "/work/one") == "design/brand" && design::chosen_system(home, "/work/two") == "design/other"; },
         nullptr},
        {"The list of what you left as it is", [&] { return box.project / ".mason" / "design-match.json"; },
         [&] { design::leave_match(root, "index.html · header"); },
         {[&] { design::leave_match(root, "index.html · footer"); }},
         [&] { return design::left_matches(root).size() == 2; },
         nullptr},
        {"The saved notes", [&] { return only_json(home / "project-notes"); },
         [&] { note = project_notes::add("We use pnpm.", "", project, home).id; },
         {[&] { project_notes::add("Tests live in tests/.", "", project, home); }, [&] { project_notes::edit(note, "We use npm.", project, home); }, [&] { project_notes::remove(note, root, home); }, [&] { project_notes::clear(root, home); },
          [&] { project_notes::command("clear", project, home); }},
         [&] { return project_notes::load(home, root).size() == 2; },
         [&] { return project_notes::problem(home, root); }},
        {"", [&] { return only_json(home / "project-policies"); },
         [&] { policies::set_tool("web_search", false, root, home); },
         {[&] { policies::set_tool("web_fetch", false, root, home); }, [&] { policies::command("hooks on", project, home); }, [&] { policies::set_skill("notes", false, root, home); }},
         [&] { return policies::disabled_tools(home, root) == std::vector<std::string>{"web_fetch", "web_search"}; },
         nullptr},
        {"This project's saved rules", [&] { return only_json(home / "approval-rules"); },
         [&] { ApprovalRules(home, root).add("run_command", "git push", false); },
         {[&] { ApprovalRules(home, root).add("run_command", "npm test"); }, [&] { ApprovalRules(home, root).remove(0); }, [&] { sandbox::pass_env(home, root, "NPM_TOKEN"); }},
         [&] { const ApprovalRules now(home, root); return now.rules().size() == 2 && !now.rules()[0].allow; },
         [&] { return ApprovalRules(home, root).problem(); }},
        {"The settings for updates", [&] { return home / "update-check.json"; },
         [&] { updates::set_automatic(true, home); },
         {[&] { updates::set_enabled(false, home); }, [&] { updates::dismiss("9.9.9", home); }},
         [&] { return updates::load(home).automatic && !updates::load(home).enabled; },
         [&] { return updates::problem(home); }},
        {"The list of experiments", [&] { return home / "experiments.json"; },
         [&] { experiments::fork(project, "one", home); },
         {[&] { experiments::fork(project, "two", home); }, [&] { experiments::command("forget one", project, home); }},
         [&] { return experiments::list(project, home).size() == 2; },
         [&] { return said_by([&] { experiments::list(project, home); }); }},
        {"The list of draft pull requests", [&] { return home / "deliveries.json"; },
         [&] { draft("Add adds"); },
         {[&] { draft("Add still adds"); }},
         [&] { const std::string saved = read_file(home / "deliveries.json"); return contains_text(saved, "Add still adds") && json::parse(saved).size() >= 1; },
         [&] { return said_by([&] { delivery::current(project, home); }); }},
    };
    for (const Entered& one : all) {
        one.first();
        const fs::path file = one.file();
        const std::string good = read_file(file), name = file.filename().string();
        const auto wrong = [&](size_t change, const std::string& why) {
            failures++;
            std::cerr << "  FAILED " << name << " #" << change << ": " << why << "\n";
        };
        if (good.empty()) wrong(0, "nothing was saved");
        for (const std::string& damaged : damages(good)) {
            put_bytes(file, damaged);
            for (size_t i = 0; i < one.changes.size(); i++) {
                const std::string said = said_by(one.changes[i]);
                if (read_file(file) != damaged) {
                    wrong(i, "written over");
                    put_bytes(file, damaged);
                } else if (!contains_text(said, " could not be read") || !contains_text(said, file.string()) || (!one.what.empty() && said != one.what + " could not be read, so nothing was changed. Repair or remove this file first: " + file.string())) {
                    wrong(i, "said “" + said + "”");
                }
                if (files_with(file.parent_path(), ".tmp") > 0) wrong(i, "left a file behind");
            }
            // The name of the notes' file says nothing to the user, so there the whole path is given.
            const std::string sentence = one.what + (one.what == "The saved notes" ? " could not be read. Repair or remove this file first: " + file.string() : " could not be read: " + name + ".");
            if (one.problem && one.problem() != sentence) wrong(9, "the list says “" + one.problem() + "”");
        }
        put_bytes(file, good);
        if (one.problem && !one.problem().empty()) wrong(9, "right again, and the list says “" + one.problem() + "”");
        const std::string later = said_by(one.changes[0]);
        if (!later.empty()) wrong(0, "right again, and refused: " + later);
        else if (!one.after()) wrong(0, "something was lost: " + read_file(file));
        if (files_with(file.parent_path(), ".damaged") > 0) wrong(0, "put aside");
    }
    // Nothing was made that could not be kept in the list.
    CHECK(fs::exists(box.base / "project-one") && contains_text(shell::run("git branch --list 'mason/*'", project, false).output, "mason/two"));
    fs::remove_all(box.base / "project-two");
    put_bytes(home / "experiments.json", "[{");
    CHECK_THROWS(experiments::fork(project, "three", home));
    CHECK(!fs::exists(box.base / "project-three") && !contains_text(shell::run("git branch --list 'mason/*'", project, false).output, "three"));

    // A file without anything in it, as a power cut can leave it, is no file: there is nothing to lose.
    for (const std::string& nothing : {std::string(), std::string(64, '\0'), std::string(" \n")}) {
        put_bytes(home / "chat-hosts.json", nothing);
        CHECK(network_settings::chat_hosts_problem(home).empty() && network_settings::chat_hosts(home).empty());
        network_settings::allow_in_chat(home, "docs.example.org");
        CHECK(network_settings::chat_hosts(home) == std::set<std::string>{"docs.example.org"});
    }
    // What Mason only remembers in the saved settings goes quietly, and the file stays as it is too.
    put_bytes(home / "preferences.json", "{\"model_folders\": [\"/mod");
    Preferences now = Preferences::load();
    now.sidebar_width = 300;
    CHECK(said_by([&] { now.save(); }).empty() && read_file(home / "preferences.json") == "{\"model_folders\": [\"/mod");
}

void test_unreadable_lists_say_so() {
    DataAtHome box;
    const fs::path home = box.data;
    const Workspace project(box.project.string());
    const auto damaged = [&](const char* name) { put_bytes(home / name, "[{\"cut"); };

    // Every command that lists what is saved.
    damaged("remote-model-servers.json");
    CHECK(said_by([&] { remote_command("", home); }) == "The list of model servers on other computers could not be read: remote-model-servers.json.");
    CHECK(said_by([&] { validated_endpoint("http://192.168.1.9:8080/"); }) == "The list of model servers on other computers could not be read: remote-model-servers.json.");
    CHECK(!may_connect("http://192.168.1.9:8080/") && may_connect("http://127.0.0.1:8080/"));
    damaged("computer-use.json");
    CHECK(said_by([&] { computer::command("", home); }) == "The settings for computer use could not be read: computer-use.json.");
    damaged("generation.json");
    CHECK(said_by([&] { generation::command("", ModelEndpoint{"http://127.0.0.1:8080/", "coder", ""}, home); }) == "The generation settings could not be read: generation.json.");
    damaged("mcp-servers.json");
    const std::string no_servers = "The list of MCP servers could not be read: mcp-servers.json.";
    CHECK(said_by([&] { mcp::all(home); }) == no_servers && mcp::enabled(home).empty());
    CHECK(contains_text(tool_catalogue::command("", project.root(), home), "\nmcp: " + no_servers));
    ChatTools chat_tools;
    chat_tools.home = home;
    CHECK(ends_with(chat::describe_tools(ChatConversation(), chat_tools), no_servers));
    SessionStore store(home);
    const Session session = store.create(project.root(), Permission::WorkspaceEdits);
    CHECK(access_tools::unreadable(access_tools::ToolRow::Kind::Connector, session, home) == no_servers && access_tools::unreadable(access_tools::ToolRow::Kind::BuiltIn, session, home).empty());
    CHECK(contains_text(access_tools::tools_command("", session, home).text, "\nCONNECTORS · MCP\n  " + no_servers));
    project_notes::add("We use pnpm.", "", project, home);
    const fs::path notes = only_json(home / "project-notes");
    put_bytes(notes, "[{\"cut");
    CHECK(said_by([&] { project_notes::command("", project, home); }) == "The saved notes could not be read. Repair or remove this file first: " + notes.string());
    CHECK(project_notes::load(home, project.root()).empty() && project_notes::context(home, project).empty());

    // A choice that can't be read is not another choice: the words are sent nowhere.
    for (const auto& [file, sentence] : std::vector<std::pair<const char*, const char*>>{{"web-search.json", "The web search settings could not be read: web-search.json."}, {"web-search-keys.json", "The saved web search keys could not be read: web-search-keys.json."}}) {
        fs::remove(home / "web-search.json");
        search_settings::save(home, {search_settings::kBrave, ""});
        damaged(file);
        FakeWeb site;
        ChatTools tools;
        tools.home = home;
        tools.resolve = site.resolve();
        tools.fetch = site.fetch();
        tools.approve = [](const ApprovalRequest&) { return ChatAnswer::Once; };
        ChatStore chats(home);
        ChatConversation conversation = chats.create();
        ScriptedModel model;
        model.replies = {call("web_search", {{"query", "mason"}}), say("No search today.")};
        chat::send(conversation, "What is mason?", {}, model, chats, nullptr, nullptr, &tools);
        CHECK(site.fetched.empty() && conversation.steps.size() == 1 && conversation.steps[0].state == "failed" && model.seen.size() == 2 && contains_text(model.seen[1].back().content, sentence));
        fs::remove(home / file);
    }

    // Mason is not asked for while nobody knows whether it may be, and the file keeps its bytes.
    damaged("update-check.json");
    int asked = 0;
    std::string problem;
    const updates::State state = updates::check(home, true, std::time(nullptr), [&] { asked++; return std::string("{}"); }, &problem);
    CHECK(asked == 0 && !state.enabled && updates::notice(state, true).empty() && read_file(home / "update-check.json") == "[{\"cut");

    // The folder for downloads is one of the saved settings.
    damaged("preferences.json");
    HubRepository repository;
    repository.id = "someone/model-gguf";
    HubBuild build;
    build.file = "model-Q4.gguf";
    build.bytes = 4;
    CHECK(said_by([&] { downloads::fetch_file(repository, build, nullptr, nullptr); }) == "Downloads aren't available: The saved settings could not be read: preferences.json.");
    CHECK(!fs::exists(home / "Models"));
}

void test_unreadable_policy() {
    // What the user switched off or wrote down for a project holds in every request. While that can't be read none begins,
    // and what was to go with it stays.
    StepRun run;
    run.box.write("calc.py", "def add(a, b):\n    return a - b\n");
    const Workspace project(run.box.project.string());
    const std::string root = project.root();
    policies::set_tool("run_command", false, root, run.box.home);
    project_notes::add("We use tabs.", "", project, run.box.home);
    const fs::path policy = only_json(run.box.home / "project-policies"), notes = only_json(run.box.home / "project-notes");
    const std::string sentence = "This project's policy could not be read. Repair or remove this file first: " + policy.string();
    SessionStore store(run.box.home);
    for (const auto& [file, said] : {std::pair{policy, sentence}, std::pair{notes, "The saved notes could not be read. Repair or remove this file first: " + notes.string()}}) {
        const std::string good = read_file(file), damaged = good.substr(0, good.size() / 2);
        Session session = store.create(root, Permission::WorkspaceEdits);
        session.comments = {review::comment(project, "calc.py", 2, "Is this right?")};
        session.pending_input = {FollowUp{new_id(), "Then this", false}};
        ScriptedModel model;
        model.replies = {say("Hello."), say("That too.")};
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {});
        const message_box::Outgoing typed{session.id, {"Say hello"}}, line{session.id, {"/queue"}};
        put_bytes(file, damaged);
        agent.run(session, "Say hello");
        CHECK(session.state == "Failed" && session.detail == said && session.comments.size() == 1 && session.title == "New session" && !message_box::took(typed, 0, session));
        // A message that waits in the line still waits there, also when Mason is started again.
        agent.run(session, "/queue");
        CHECK(session.detail == said && session.pending_input.size() == 1 && session.pending_input[0].text == "Then this" && message_box::took(line, 0, session));
        CHECK(session_from_json(json::parse(read_file(run.box.home / "sessions" / (session.id + ".json")))).pending_input.size() == 1 && model.seen.empty() && read_file(file) == damaged);
        // Once the file is right again, the same one goes on.
        put_bytes(file, good);
        agent.run(session, "Say hello");
        CHECK(session.state == "Completed" && session.turns.size() == 2 && session.comments.empty() && session.pending_input.empty() && message_box::took(typed, 0, session));
        std::string sent;
        for (const auto& message : model.seen.empty() ? std::vector<ChatMessage>() : model.seen[0]) sent += message.content + "\n";
        CHECK(contains_text(sent, "We use tabs.") && contains_text(sent, "Is this right?") && !contains_text(model.seen_tool_bytes[0], "\"run_command\""));
    }

    // Where the policy is shown.
    put_bytes(policy, "{\"name\": \"Dem");
    CHECK(policies::problem(run.box.home, root) == sentence && said_by([&] { policies::command("", project, run.box.home); }) == sentence);
    CHECK(said_by([&] { tool_catalogue::command("", root, run.box.home); }) == sentence && access_tools::unreadable(access_tools::ToolRow::Kind::BuiltIn, run.session, run.box.home) == sentence);
    CHECK(said_by([&] { access_tools::tools_command("", run.session, run.box.home); }) == sentence && !access_tools::tool_rows(run.session, run.box.home).empty());
    // The user can also take it away.
    CHECK(policies::command("clear", project, run.box.home) == "Removed this project's policy." && !fs::exists(policy) && policies::problem(run.box.home, root).empty());

    // The same in mason exec, which keeps its session in a folder of its own.
    DataAtHome box;
    const std::string away = Workspace(box.project.string()).root();
    policies::set_tool("run_command", false, away, box.data);
    const fs::path limits = only_json(box.data / "project-policies");
    for (const bool damaged : {false, true}) {
        if (damaged) put_bytes(limits, "{\"name\": \"Dem");
        ScriptedModel model;
        model.replies = {call("run_command", {{"command", "echo ran > ran.txt"}}), say("Done.")};
        std::string detail;
        const int code = script::run({"exec", "--workspace", away, "--profile", (box.base / ("journal-" + new_id())).string(), "--prompt", "Do it.", "--auto"}, [&](const std::string& line) {
            const json event = json::parse(line, nullptr, false);
            if (event.is_object() && event["type"] == "run.finished") detail = event["data"].value("detail", "");
        }, &model);
        CHECK(damaged ? code == 2 && model.seen.empty() && detail == "This project's policy could not be read. Repair or remove this file first: " + limits.string()
                      : code == 0 && model.seen.size() == 2 && contains_text(model.seen[1].back().content, "run_command"));
        CHECK(!fs::exists(box.project / "ran.txt"));
    }
}

void test_saved_by_mason() {
    DataAtHome box;
    const fs::path home = box.data;
    const Workspace project(box.project.string());
    const std::string root = project.root();
    McpServer program;
    program.name = "docs";
    program.executable = "/bin/sh";
    program.tools = {"search"};
    const ModelEndpoint endpoint{"http://127.0.0.1:8080/", "coder", ""};
    UnfinishedDownload left;
    left.name = "Model";
    left.repository.id = "someone/model-gguf";
    left.repository.revision = std::string(40, 'a');
    HubBuild build;
    build.file = "model-Q4.gguf";
    build.bytes = 4;
    build.sha256 = std::string(64, 'b');
    left.files = {build};
    int at = 0;
    struct Remembered {
        std::string name;
        std::function<void()> change;
        std::function<bool()> works;
    };
    const std::vector<Remembered> all = {
        {"background-here.json", [&] { background::remember_here(project, home); }, [&] { return background::runs_here(project, home); }},
        {"mcp-started.json", [&] { mcp::remember_start(program, home); }, [&] { return mcp::start_approved(program, home); }},
        {"model-records.json", [&] { records::update(home, "model", [&](ModelRecord& record) { record.name = "Model"; record.speed = ModelRecord::Speed{40.0 + at, ""}; }); },
         [&] { const auto found = records::find("model", home); return found && found->speed && found->speed->tokens_per_second == 40 + at; }},
        {"model-declared.json", [&] { DeclaredAbilities declared; declared.vision = true; declared.source = "llama.cpp"; abilities::remember("model", declared, home); },
         [&] { const auto found = abilities::remembered("model", home); return found && found->reads_images(); }},
        {"model-downloads.json", [&] { downloads::remember(left, home); }, [&] { return downloads::unfinished(home).size() == 1; }},
        {"model-servers.json", [&] { abilities::register_server(endpoint, "/models/coder.gguf"); }, [&] { return contains_text(read_file(home / "model-servers.json"), endpoint.url + "|coder"); }},
        {"appearance.json", [&] { theme::save(home, theme::families()[1 + at % 2]); }, [&] { return theme::saved(home).name == theme::families()[1 + at % 2].name; }},
        {"index.json", [&] { design::save_version(root, "design/home.html", "<p>" + std::to_string(at) + "</p>", "you", "Change it"); }, [&] { return design::versions(root, "design/home.html").size() == 1; }},
        {".dismissed.json", [&] { project_notes::dismiss("Use pnpm", root, home); }, [&] { return project_notes::dismissed(home, root).size() == 1; }},
    };
    for (const Remembered& one : all) {
        one.change();
        fs::path file = one.name == "index.json" ? fs::path(root) / design::versions_folder("design/home.html") / one.name : home / one.name;
        if (one.name[0] == '.') {
            for (const auto& entry : fs::directory_iterator(home / "project-notes")) file = entry.path();
        }
        const bool first = fs::exists(file) && one.works();
        bool kept = first;
        for (const std::string& ending : {std::string(".damaged"), std::string(".damaged-2")}) {
            at++;
            const std::string damaged = "{\"cut off " + std::to_string(at);
            put_bytes(file, damaged);
            one.change();
            const fs::path aside = file.parent_path() / (file.stem().string() + ending + ".json");
            kept = kept && fs::exists(aside) && read_file(aside) == damaged && one.works();
        }
        if (!kept) {
            failures++;
            std::cerr << "  FAILED " << one.name << (first ? ": not put aside, or Mason did not go on" : ": nothing was remembered") << "\n";
        }
    }

    // What was typed: the boxes start empty, and the words are still in the file put aside.
    const fs::path typed = home / "drafts.json";
    put_bytes(typed, "{\"sessions\": {\"one\": \"Half a tho");
    CHECK(message_box::load(typed, {"one"}).all().empty() && !fs::exists(typed) && contains_text(read_file(home / "drafts.damaged.json"), "Half a tho"));
    put_bytes(typed, "{\"sessions\": {\"one\": \"A whole one\"}}");
    message_box::Drafts drafts = message_box::load(typed, {"one"});
    CHECK(drafts.all().size() == 1 && drafts["one"].text == "A whole one" && fs::exists(typed));
}

void test_always_that_cannot_be_saved() {
    // “Always allow” for an app counts for the session, and the step says why it is not kept.
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    computer::command("on", box.home);
    ScriptedModel model;
    model.replies = {call("request_app_access", {{"app", "Paint"}, {"reason", "Draw"}}), call("request_app_access", {{"app", "Paint"}, {"reason", "Draw"}}), say("Drew it.")};
    int asked = 0;
    Agent agent(store, model,
                [&](const ApprovalRequest& request) {
                    asked++;
                    put_bytes(box.home / "computer-use.json", "{\"enabled\": tr");
                    if (request.chosen) *request.chosen = 1;
                    return true;
                },
                [&](const AgentEvent&) {
                    // Right again before the model's next step: the session keeps its answer, the file what it had.
                    if (asked == 1 && !session.activities.empty() && contains_text(session.activities.back().subject, "Allowed Paint")) put_bytes(box.home / "computer-use.json", "{\"enabled\": true}");
                });
    agent.set_computer(std::make_shared<FakeComputer>());
    agent.reads_images_override = true;
    agent.set_computer_shots(box.base / "shots");
    agent.run(session, "Draw a logo in Paint");
    CHECK(asked == 1 && session.activities.size() == 2 && session.activities[0].subject == "Paint\nAllowed Paint for this session · “Always” was not saved: The settings for computer use could not be read, so nothing was changed. Repair or remove this file first: " + (box.home / "computer-use.json").string());
    CHECK(session.activities.size() == 2 && session.activities[1].subject == "Paint\nAllowed Paint for this session" && computer::allowed_for_session(session.id, "org.example.Paint.desktop"));
    CHECK(computer::Settings::load(box.home).always_allowed.empty());

    // “Always” for a site in Chat counts for the message: the second page is read without another question.
    ChatStore chats(box.home);
    FakeWeb site;
    for (const char* page : {"https://docs.example.org/one", "https://docs.example.org/two"}) site.pages[page] = {200, "text/plain", "", "How it works", false};
    ChatTools tools;
    tools.home = box.home;
    tools.resolve = site.resolve();
    tools.fetch = site.fetch();
    int questions = 0;
    tools.approve = [&](const ApprovalRequest&) { questions++; return ChatAnswer::Always; };
    const fs::path sites = box.home / "chat-hosts.json";
    put_bytes(sites, "[\"start.exa");
    ChatConversation chat = chats.create();
    ScriptedModel reader;
    reader.replies = {call("web_fetch", {{"url", "https://docs.example.org/one"}}), call("web_fetch", {{"url", "https://docs.example.org/two"}}), say("Read both.")};
    chat::send(chat, "How does it work?", {}, reader, chats, nullptr, nullptr, &tools);
    CHECK(questions == 1 && site.fetched.size() == 2 && chat.steps.size() == 2 && read_file(sites) == "[\"start.exa");
    CHECK(chat.steps.size() == 2 && chat.steps[0].state == "completed" && starts_with(chat.steps[0].subject, "docs.example.org · allowed · ") &&
          ends_with(chat.steps[0].subject, " · “Always” was not saved: The sites always allowed in Chat could not be read, so nothing was changed. Repair or remove this file first: " + sites.string()));
    CHECK(chat.steps.size() == 2 && chat.steps[1].state == "completed" && starts_with(chat.steps[1].subject, "docs.example.org · allowed · ") && !contains_text(chat.steps[1].subject, "Always"));

    // A host for this project, chosen when a command could not reach it: the command runs again and reaches out without
    // another question. The host is kept with the project's rules; its internet setting could not be, and the step says so.
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: not run)\n";
        return;
    }
    StepRun away(Permission::Auto);
    const fs::path projects = away.box.home / "network-projects.json";
    network_settings::set_computer(away.box.home, "web");  // commands are offline until the user says otherwise
    put_bytes(projects, "{\"/work/one\": \"o");
    away.answer = [](const ApprovalRequest& request) {
        const auto host = std::find(request.choices.begin(), request.choices.end(), step_out::allow_host("kept.invalid"));
        if (host != request.choices.end() && request.chosen) *request.chosen = static_cast<int>(host - request.choices.begin());
        return true;
    };
    away.run({call("run_command", {{"command", "curl -sS -m 20 https://kept.invalid/"}})});
    CHECK(away.asked.size() == 1 && away.asked[0].title == step_out::kInternetTitle && away.session.network == "ask" && read_file(projects) == "{\"/work/one\": \"o");
    CHECK(away.session.activities.size() == 1 && ends_with(away.session.activities[0].subject, " · not saved for this project: The internet settings of your projects could not be read, so nothing was changed. Repair or remove this file first: " + projects.string()));
    CHECK(contains_text(away.result(0), "[The user allowed kept.invalid for now; it ran again through Mason's relay.]") && network_settings::always_allowed(away.box.home, away.session.workspace).count("kept.invalid") == 1);
}

void test_saved_file_helper() {
    Sandbox box;
    const fs::path file = box.base / "things" / "things.json", folder = file.parent_path();
    const std::string what = "The saved things";
    const auto names = [](const json& saved) { return saved_file::list(saved).get<std::vector<std::string>>(); };
    using Names = std::vector<std::string>;
    // No file and no folder yet: there is nothing saved, and nothing is made by looking.
    CHECK(saved_file::read(file, what, names).empty() && saved_file::to_change(file, what, names).empty() && saved_file::read_or_put_aside(file, names).empty() && saved_file::problem(file, what, names).empty() && !fs::exists(folder));
    saved_file::write(file, "[\"one\"]", what, names);
    CHECK(saved_file::read(file, what, names) == Names{"one"} && files_with(folder, "") == 1);

    put_bytes(file, "[\"one\"");
    CHECK(said_by([&] { saved_file::read(file, what, names); }) == "The saved things could not be read: things.json." && saved_file::problem(file, what, names) == "The saved things could not be read: things.json.");
    const std::string refused = "The saved things could not be read, so nothing was changed. Repair or remove this file first: " + file.string();
    CHECK(said_by([&] { saved_file::to_change(file, what, names); }) == refused && said_by([&] { saved_file::write(file, "[]", what, names); }) == refused && saved_file::read_or_nothing(file, names).empty());
    CHECK(saved_file::always_unsaved(Error(refused)) == "“Always” was not saved: " + refused);
    // A program that could not read it has only defaults in memory, also after someone has repaired the file.
    put_bytes(file, "[\"repaired\"]");
    CHECK(said_by([&] { saved_file::write(file, "[]", what, names); }) == refused && contains_text(read_file(file), "repaired"));
    Names again = saved_file::to_change(file, what, names);
    again.push_back("two");
    saved_file::write(file, json(again).dump(), what, names);
    CHECK(saved_file::read(file, what, names) == (Names{"repaired", "two"}));
    // When the user has removed it, or taken everything out of it, a new one begins.
    for (const bool removed : {true, false}) {
        put_bytes(file, "[");
        CHECK(said_by([&] { saved_file::read(file, what, names); }) == "The saved things could not be read: things.json.");
        if (removed) fs::remove(file);
        else put_bytes(file, std::string("\n\0 \0\r\n", 6));
        CHECK(said_by([&] { saved_file::write(file, "[\"new\"]", what, names); }).empty() && saved_file::read(file, what, names) == Names{"new"});
    }

    // One that can't be opened is refused, and not put aside either.
    fs::remove(file);
    fs::create_directories(file);
    CHECK(said_by([&] { saved_file::to_change(file, what, names); }) == refused);
    CHECK_THROWS(saved_file::read_or_put_aside(file, names));
    CHECK(fs::is_directory(file) && files_with(folder, "") == 1);
    fs::remove(file);
    // Nor one that fails while it is read: nothing came, and that is not the same as nothing in it.
    CHECK(ends_with(said_by([&] { saved_file::to_change("/proc/self/mem", what, names); }), "Repair or remove this file first: /proc/self/mem"));
    // A link that leads nowhere is no file.
    fs::create_symlink(box.base / "gone.json", file);
    CHECK(saved_file::read(file, what, names).empty() && saved_file::problem(file, what, names).empty());
    fs::remove(file);

    std::string aside;
    put_bytes(file, "[1]");
    CHECK(saved_file::read_or_put_aside(file, names, &aside).empty() && aside == "things.damaged.json" && !fs::exists(file) && read_file(folder / aside) == "[1]");
    put_bytes(file, "[2]");
    CHECK(saved_file::read_or_put_aside(file, names, &aside).empty() && aside == "things.damaged-2.json" && read_file(folder / "things.damaged.json") == "[1]");
    // Nothing is held against a file that was put aside.
    saved_file::write(file, "[\"new\"]", what, names);
    CHECK(saved_file::read(file, what, names) == Names{"new"});
}
