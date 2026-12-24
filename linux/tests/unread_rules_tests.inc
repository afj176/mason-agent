// Saved rules that can't be read (docs/design/review-fixes.md §1, §26): none allows anything, their file is never written
// over, and Mason names it where the rules are listed and where a run starts. Also the rules for hosts, and what of the
// user's choices holds in mason exec.
#include <sys/socket.h>
#include <sys/un.h>

namespace {
/// A project with the rules in `file`, where a test writes what it likes.
struct UnreadRules {
    RuleRun runs;
    std::string root = Workspace(runs.box.project.string()).root();
    fs::path file;

    UnreadRules() {
        runs.rule("run_command", "git status", false);
        runs.rule("run_command", "git log", true);
        file = fs::directory_iterator(ApprovalRules::folder(runs.box.home))->path();
    }
    ApprovalRules rules() const { return ApprovalRules(runs.box.home, root); }
    /// What the rules say about a command.
    saved_rules::Verdict judge(const std::string& command) const {
        ApprovalRequest request{"run_command", command, "", command};
        request.command = saved_rules::Command::line(command, "bash", root, root);
        return rules().judge(request);
    }
    void holds(const std::string& text) const { std::ofstream(file, std::ios::binary | std::ios::trunc) << text; }
    std::string unread() const { return "This project's saved rules could not be read: " + file.filename().string() + "."; }
    std::string warning() const { return unread() + " Rules that refuse don't apply until it is put right."; }
    /// Whether the change is refused in the words that name the file, and leaves it as it was.
    bool refuses(const std::function<void()>& change) const {
        const std::string before = read_file(file);
        try {
            change();
        } catch (const std::exception& error) {
            return read_file(file) == before && error.what() == "This project's saved rules could not be read, so nothing was changed. Repair or remove this file first: " + file.string();
        }
        return false;
    }
};

std::vector<std::string> run_notes(const Session& session) {
    std::vector<std::string> found;
    if (session.turns.empty()) return found;
    for (const TurnNote& note : session.turns.back().notes) {
        if (note.state == kNoteState) found.push_back(note.text);
    }
    return found;
}
}  // namespace

static void test_unread_rules() {
    UnreadRules project;
    const fs::path& home = project.runs.box.home;
    const std::string good = read_file(project.file);
    const std::string first = R"([{"tool": "run_command", "prefix": "git log"}, )";
    const std::vector<std::string> damaged = {
        "{ not json", good.substr(0, good.size() - 3), R"({"tool": "run_command", "prefix": "git"})", "\"git\"", "3",
        // One entry that doesn't say what it is for: it can be the one that refuses.
        first + R"({"prefix": "git status", "allow": false}])", first + R"({"tool": " ", "prefix": "git status", "allow": false}])", first + R"({"tool": 1, "prefix": "git status", "allow": false}])",
        first + R"({"tool": "run_command", "allow": false}])", first + R"({"tool": "run_command", "prefix": "git status", "allow": "no"}])", first + "\"git status\"]",
    };
    for (const std::string& text : damaged) {
        project.holds(text);
        ApprovalRules rules = project.rules();
        const saved_rules::Verdict verdict = project.judge("git log");
        const bool right = rules.rules().empty() && rules.problem() == project.unread() && rules.warning() == project.warning() && verdict.answer == saved_rules::Answer::Ask && !verdict.offer &&
                           project.refuses([&] { rules.add("run_command", "npm test"); }) && project.refuses([&] { rules.remove(0); });
        CHECK(right);
        if (!right) std::cerr << "    " << text << "\n";
    }

    // The hosts and the sandbox's choices are in the same file.
    Session session = project.runs.store.create(project.root, Permission::Auto);
    CHECK(project.refuses([&] { network_settings::forget(home, project.root, "shop.example"); }));
    CHECK(ends_with(network_settings::session_command("", session, home), "\n" + project.unread()) && ends_with(sandbox::command("", home, project.root), "\n" + project.unread()));
    for (const char* change : {"write ~/.npm", "unwrite ~/.npm", "hide ~/secrets", "unhide ~/secrets", "pass NPM_TOKEN", "unpass NPM_TOKEN", "home-reads off", "home-reads on", "local-servers on", "local-servers off"}) {
        const bool refused = project.refuses([&] { sandbox::command(change, home, project.root); });
        CHECK(refused);
        if (!refused) std::cerr << "    /sandbox " << change << "\n";
    }

    // Something else in its place can't be read either. A file with nothing in it, as after a power cut, has no rules to lose.
    fs::remove(project.file);
    CHECK(project.rules().problem().empty());
    fs::create_directory(project.file);
    CHECK(project.rules().problem() == project.unread());
    fs::remove(project.file);
    for (const std::string& nothing : {std::string(), std::string(" \r\n\t"), std::string(64, '\0')}) {
        project.holds(nothing);
        CHECK(project.rules().problem().empty() && project.rules().warning().empty() && project.rules().rules().empty());
    }
    project.rules().add("run_command", "npm test");
    CHECK(project.judge("npm test").answer == saved_rules::Answer::Allow && !ends_with(sandbox::command("", home, project.root), project.unread()));
    project.holds(good);
    CHECK(project.rules().problem().empty() && project.judge("git log").answer == saved_rules::Answer::Allow && project.judge("git status").answer == saved_rules::Answer::Deny && project.judge("npm test").offer == "npm test");
}

static void test_unread_rules_in_runs() {
    UnreadRules project;
    RuleRun& runs = project.runs;
    const std::string good = read_file(project.file);
    project.holds("{ not json");
    const ModelReply look = call("read_file", {{"path", "notes.txt"}});
    for (const Permission level : {Permission::ReadOnly, Permission::ReviewEdits, Permission::WorkspaceEdits, Permission::Auto, Permission::FullAccess}) {
        Session session = runs.session(level);
        runs.run(session, {look});
        // Said once. Commands in Auto run without the sandbox's choices too.
        CHECK(run_notes(session) == std::vector<std::string>{level == Permission::Auto ? project.warning() + " Nor do this project's sandbox choices." : project.warning()});
    }

    // None allows anything, and "Always allow…" isn't offered.
    runs.answer = false;
    CHECK(runs.one(Permission::ReviewEdits, call("run_command", {{"command", "git log"}})).state == "denied" && runs.asked.size() == 1 && !runs.asked[0].offer);
    CHECK(runs.one(Permission::ReviewEdits, call("edit_file", {{"path", "notes.txt"}, {"old_text", "alpha"}, {"new_text", "beta"}})).state == "denied" && runs.asked.size() == 1 && !runs.asked[0].offer);
    CHECK(read_file(project.file) == "{ not json");

    // Once the file is right again its rules hold, in a session that is open too.
    Session session = runs.session(Permission::FullAccess);
    runs.run(session, {look});
    project.holds(good);
    const std::vector<Activity> steps = runs.run(session, {call("run_command", {{"command", "git status"}})});
    CHECK(steps.size() == 1 && steps[0].state == "denied" && steps[0].rule == "Denied by project rule · git status" && run_notes(session).empty());
}

static void test_rules_for_hosts() {
    RuleRun runs;
    runs.answer = false;
    FakeWeb site;
    for (const char* page : {"https://shop.example/", "https://shop.example.net/"}) site.pages[page] = {200, "text/plain", "", "Shirts", false};
    /// The questions while Mason reads a page.
    const auto asks = [&](Session& in, const std::string& page) {
        runs.asked.clear();
        ScriptedModel model;
        model.replies = {call("web_fetch", {{"url", page}}), say("Done.")};
        Agent agent(runs.store, model, [&](const ApprovalRequest& request) { runs.asked.push_back(request); return false; }, [](const AgentEvent&) {});
        agent.set_web(site.resolve(), site.fetch());
        agent.run(in, "What does the shop sell?");
        std::vector<std::string> said;
        for (const ApprovalRequest& request : runs.asked) said.push_back(request.subject + " · " + request.offer.value_or("not offered"));
        return said;
    };
    const std::vector<std::string> none;
    Session session = runs.session(Permission::ReviewEdits);
    CHECK(asks(session, "https://shop.example/") == std::vector<std::string>{"shop.example · shop.example"});
    runs.rule(saved_rules::kHosts, "shop.example", true);
    CHECK(asks(session, "https://shop.example/") == none);
    // An allow rule names the whole host: another one that starts like it is another host.
    CHECK(asks(session, "https://shop.example.net/") == std::vector<std::string>{"shop.example.net · shop.example.net"});
    CHECK((saved_rules::Rule{saved_rules::kHosts, "shop.example"}).covers() == "shop.example");

    // An answer can't be kept while the rules can't be read, and the question doesn't speak of it.
    const fs::path file = fs::directory_iterator(ApprovalRules::folder(runs.box.home))->path();
    const std::string good = read_file(file);
    CHECK(runs.asked[0].detail.find("Always Allow keeps shop.example.net for this project.") != std::string::npos);
    std::ofstream(file, std::ios::binary | std::ios::trunc) << "{ not json";
    CHECK(asks(session, "https://shop.example/") == std::vector<std::string>{"shop.example · not offered"} && runs.asked[0].detail.find("Always") == std::string::npos);
    std::ofstream(file, std::ios::binary | std::ios::trunc) << good;

    // A background run works in a copy of the project and follows the project's hosts, in its commands too.
    runs.rule(saved_rules::kHosts, "kept.invalid", true);
    const fs::path copy = runs.box.base / "copy";
    fs::copy(runs.box.project, copy, fs::copy_options::recursive);
    Session away = runs.store.create(copy.string(), Permission::Auto);
    CHECK(asks(away, "https://shop.example/") == std::vector<std::string>{"shop.example · shop.example"});
    away.project = session.workspace;
    CHECK(asks(away, "https://shop.example/") == none);
    CHECK(network_settings::session_command("", away, runs.box.home).find("Always allowed in this project: kept.invalid, shop.example") != std::string::npos);
    runs.asked.clear();
    ScriptedModel model;
    Agent agent(runs.store, model, [&](const ApprovalRequest& request) { runs.asked.push_back(request); return false; }, [](const AgentEvent&) {});
    NetworkRelay* relay = agent.relay_for(away);
    CHECK(relay != nullptr);
    /// What the relay answers a command that wants to reach a host. Names in .invalid exist nowhere, so nothing is reached.
    const auto answer = [&](const std::string& host) {
        const int line = ::socket(AF_UNIX, SOCK_STREAM, 0);
        sockaddr_un place{};
        place.sun_family = AF_UNIX;
        std::snprintf(place.sun_path, sizeof place.sun_path, "%s", relay->socket_path().c_str());
        const timeval patience{30, 0};
        ::setsockopt(line, SOL_SOCKET, SO_RCVTIMEO, &patience, sizeof patience);
        const std::string request = "CONNECT " + host + ":443 HTTP/1.1\r\n\r\n";
        char said[256] = "";
        ssize_t size = -1;
        if (::connect(line, reinterpret_cast<const sockaddr*>(&place), sizeof place) == 0 && ::send(line, request.data(), request.size(), MSG_NOSIGNAL) == static_cast<ssize_t>(request.size())) size = ::recv(line, said, sizeof said - 1, 0);
        ::close(line);
        return std::string(said, size > 0 ? static_cast<size_t>(size) : 0);
    };
    if (relay) {
        CHECK(starts_with(answer("kept.invalid"), "HTTP/1.1 ") && runs.asked.empty());
        CHECK(starts_with(answer("kept.invalid.example.invalid"), "HTTP/1.1 403") && runs.asked.size() == 1 && runs.asked[0].offer == "kept.invalid.example.invalid");
    }
}

static void test_choices_in_exec() {
    UnreadRules project;
    const fs::path& home = project.runs.box.home;
    const char* before = std::getenv("MASON_DATA_HOME");
    const std::string kept = before ? before : "";
    ::setenv("MASON_DATA_HOME", home.c_str(), 1);
    std::string said;
    std::vector<json> results;
    ScriptedModel model;
    std::vector<std::string> hidden;
    /// A run with its session in a folder of its own, as scripts start it.
    const auto exec = [&](const std::string& level, const ModelReply& reply) {
        results.clear();
        hidden.clear();
        model = ScriptedModel();
        model.replies = {reply, say("Done.")};
        model.on_request = [&](size_t) { hidden = sandbox::policy_for(project.root).project.deny_read; };
        std::ostringstream words;
        std::streambuf* const screen = std::cerr.rdbuf(words.rdbuf());
        const int code = script::run({"exec", "--workspace", project.root, "--profile", (project.runs.box.base / ("journal-" + new_id())).string(), "--prompt", "Do it.", level}, [&](const std::string& line) {
            const json event = json::parse(line, nullptr, false);
            if (event.is_object() && event["type"] == "tool.result") results.push_back(event["data"]);
        }, &model);
        std::cerr.rdbuf(screen);
        said = words.str();
        return code;
    };
    const auto git = [](const std::string& what) { return call("run_command", {{"command", "git " + what}}); };
    /// Whether the one step ended like this and says this.
    const auto step = [&](const std::string& state, const std::string& words) {
        const bool right = results.size() == 1 && results[0]["state"] == state && results[0]["result"].get<std::string>().find(words) != std::string::npos;
        if (!right) for (const json& result : results) std::cerr << "    " << result.dump() << "\n";
        return right;
    };

    // What the user chose for the project holds in it: rules that refuse and allow, the sandbox and the internet.
    project.rules().add("run_command", "git --version", true);
    sandbox::deny_read(home, project.root, "notes.txt");
    CHECK(exec("--auto", git("status")) == 0 && said.empty() && step("denied", "says never to run \"git status\""));
    CHECK(hidden.size() == 1);
    CHECK(exec("--edits", git("--version")) == 0 && step("completed", "git version"));
    const ModelReply page = call("web_fetch", {{"url", "https://shop.invalid/"}});
    CHECK(exec("--auto", page) == 0 && step("denied", ""));  // it would ask about the host
    network_settings::set_computer(home, "off");
    CHECK(exec("--auto", page) == 0 && step("failed", "The internet is off"));

    // Rules that can't be read: said once, apart from the JSON lines.
    const std::string good = read_file(project.file);
    project.holds("[{\"tool\": \"run_command\"");
    CHECK(exec("--auto", call("read_file", {{"path", "src/a.txt"}})) == 0 && said == project.warning() + " Nor do this project's sandbox choices.\n" && step("completed", "alpha"));
    CHECK(exec("--edits", git("--version")) == 0 && said == project.warning() + "\n" && results.size() == 1 && results[0]["state"] != "completed");
    project.holds(good);
    CHECK(exec("--auto", git("status")) == 0 && said.empty() && step("denied", "says never to run"));
    if (kept.empty()) ::unsetenv("MASON_DATA_HOME");
    else ::setenv("MASON_DATA_HOME", kept.c_str(), 1);
}

static void test_always_in_chat_not_saved() {
    Sandbox box;
    ChatStore store(box.home);
    McpServer server;
    server.name = "notes";
    server.endpoint = "http://127.0.0.1:9/mcp";
    server.tools = {"find", "find_all"};
    mcp::save({server}, box.home);
    std::vector<std::string> asked;
    ChatAnswer answer = ChatAnswer::Always;
    ChatTools tools;
    tools.home = box.home;
    tools.approve = [&](const ApprovalRequest& request) { asked.push_back(request.subject); return answer; };
    ChatConversation conversation = store.create();
    conversation.mcp = true;
    /// Sends a message that makes these calls, and returns what its steps say.
    const auto send = [&](const std::vector<std::string>& names) {
        asked.clear();
        ScriptedModel model;
        for (const std::string& name : names) model.replies.push_back(call("mcp_call", {{"server", "notes"}, {"tool", name}, {"arguments_json", "{}"}}));
        model.replies.push_back(say("Done."));
        const size_t first = conversation.steps.size();
        chat::send(conversation, "Look in my notes.", {}, model, store, nullptr, nullptr, &tools);
        std::vector<std::string> said;
        for (size_t i = first; i < conversation.steps.size(); i++) said.push_back(conversation.steps[i].subject);
        return said;
    };
    using Words = std::vector<std::string>;
    send({"find", "find"});
    CHECK(asked == Words{"notes/find"});
    // Kept for the next message. It names one tool, not every one that starts like it.
    answer = ChatAnswer::No;
    send({"find", "find_all"});
    CHECK(asked == Words{"notes/find_all"});

    // A list that can't be read allows nothing and isn't written over: "Always" counts for the message, and its step says why.
    const fs::path file = fs::directory_iterator(ApprovalRules::folder(box.home))->path();
    std::ofstream(file, std::ios::binary | std::ios::trunc) << "{ not json";
    answer = ChatAnswer::Always;
    const Words said = send({"find", "find"});
    CHECK(asked == Words{"notes/find"} && read_file(file) == "{ not json");
    CHECK(said.size() == 2 && ends_with(said[0], " · “Always” was not saved: The tools always allowed in Chat could not be read, so nothing was changed. Repair or remove this file first: " + file.string()) && said[1].find("Always") == std::string::npos);
    if (said.size() == 2 && !ends_with(said[0], file.string())) std::cerr << "    " << said[0] << "\n";
}
