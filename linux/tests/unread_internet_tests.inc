// While this computer's internet setting can't be read, the internet stays off: "off" may be what the file says
// (docs/design/review-fixes.md §26).

namespace {
/// A setting that was cut off, two that hold something else, and one with something behind its end.
std::vector<std::string> damaged_settings(const std::string& good) { return {good.substr(0, good.size() / 2), "[1]", "{\"mode\": 5}", good + "x"}; }
}  // namespace

void test_unread_internet() {
    const std::string unread = "The internet setting of this computer could not be read: network.json.";
    Sandbox box;
    const fs::path home = box.home, file = home / "network.json";
    const Workspace workspace(box.project.string());
    SessionStore store(home);
    Session session = store.create(workspace.root(), Permission::Auto);
    network_settings::set_computer(home, "off");
    const std::string good = read_file(file);
    const auto reads_pages = [](const std::vector<ToolSpec>& tools) { return std::any_of(tools.begin(), tools.end(), [](const ToolSpec& tool) { return tool.name == "web_fetch" || tool.name == "web_search"; }); };
    // What the session is offered: the web tools, and whether its commands may ask for a site.
    const auto offers = [&](bool web, bool commands) {
        ScriptedModel model;
        Agent agent(store, model, [](const ApprovalRequest&) { return false; }, [](const AgentEvent&) {});
        return reads_pages(Agent::extra_tools(session, workspace, false, home)) == web && (agent.relay_for(session) != nullptr) == commands;
    };
    ChatConversation chat;
    ChatTools tools;
    tools.home = home;
    const auto offered_in_chat = [&] { return reads_pages(chat::offered(chat, tools)); };
    for (const std::string& damaged : damaged_settings(good)) {
        put_bytes(file, damaged);
        session.network.clear();
        const bool off = network_settings::mode(home) == "off" && !network_settings::web(home) && !network_settings::asks(session, home) && !offered_in_chat() && offers(false, false);
        // It says why, wherever the setting is shown.
        const bool said = network_settings::computer_problem(home) == unread && contains_text(network_settings::session_command("", session, home), "\n" + unread + " It counts as off.") &&
                          starts_with(network_settings::command("", home), unread + " It counts as off, so new sessions and Chat have no web tools.\n") &&
                          network_settings::chat_note(home) == "Saved with this conversation. " + unread + " It counts as off, so Web stays off." && contains_text(chat::describe_tools(chat, tools), unread + " It counts as off.\n");
        // What the session chose itself still counts.
        bool own = true;
        for (const std::string mode : {"web", "ask"}) {
            network_settings::session_command(mode, session, home);
            own = own && network_settings::mode(session, home) == mode && offers(true, mode == "ask");
        }
        // A change is refused, and the file stays as it is.
        bool kept = true;
        for (const std::string mode : {"ask", "web", "off", "default"}) {
            try {
                network_settings::command(mode, home);
                kept = false;
            } catch (const std::exception& error) {
                kept = kept && error.what() == "The internet setting of this computer could not be read, so nothing was changed. Repair or remove this file first: " + file.string();
            }
        }
        kept = kept && read_file(file) == damaged;
        CHECK(off);
        CHECK(said);
        CHECK(own);
        CHECK(kept);
        if (!off || !said || !own || !kept) std::cerr << "    with " << damaged << "\n";
    }

    // Once the file is right again, or gone, everything goes on.
    session.network.clear();
    put_bytes(file, "{\"mode\": \"web\"}");
    CHECK(network_settings::mode(home) == "web" && network_settings::chat_note(home).empty() && offered_in_chat() && offers(true, false));
    network_settings::command("off", home);
    CHECK(network_settings::chat_note(home) == "The internet is off on this computer, so the web tools are not offered. Change it in Settings, under Internet." && contains_text(chat::describe_tools(chat, tools), "The internet is off on this computer (/network)"));
    fs::remove(file);
    CHECK(network_settings::mode(home) == "ask" && offers(true, true));
    // An empty file is no file, and a word that is none of the settings has switched nothing off.
    for (const std::string text : {"", "{}", "{\"mode\": \"something\"}"}) {
        put_bytes(file, text);
        CHECK(network_settings::mode(home) == "ask" && network_settings::computer_problem(home).empty());
    }

    // Mason saves nothing but "ask" for a project. While that can't be read, its sessions follow the computer's setting.
    const fs::path projects = home / "network-projects.json";
    network_settings::set_computer(home, "off");
    network_settings::set_project(home, session.workspace, "ask");
    CHECK(network_settings::mode(session, home) == "ask");
    for (const std::string& damaged : damaged_settings(read_file(projects))) {
        if (starts_with(damaged, "{\"mode\"")) continue;  // here this is a project's setting like any other
        put_bytes(projects, damaged);
        CHECK(network_settings::mode(session, home) == "off" && ends_with(network_settings::session_command("", session, home), "\nThe internet settings of your projects could not be read: network-projects.json."));
    }
    fs::remove(projects);
    CHECK(network_settings::projects_problem(home).empty());

    // "Allow internet for this project" counts for the session also when it can't be kept, and the step says so.
    if (!shell::sandbox_available()) {
        std::cout << "  (no sandbox on this computer: not run)\n";
        return;
    }
    for (const bool damaged : {true, false}) {
        StepRun away(Permission::Auto);
        const fs::path kept = away.box.home / "network-projects.json";
        network_settings::set_computer(away.box.home, "web");
        if (damaged) put_bytes(kept, "{\"/work/one\": \"a");
        away.answer = [](const ApprovalRequest& request) {
            const auto internet = std::find(request.choices.begin(), request.choices.end(), step_out::kAllowInternet);
            if (internet != request.choices.end() && request.chosen) *request.chosen = static_cast<int>(internet - request.choices.begin());
            return true;
        };
        away.run({call("run_command", {{"command", "echo 'curl: (6) Could not resolve host' >&2; exit 6"}})});
        CHECK(away.asked.size() == 1 && away.session.network == "ask" && away.session.activities.size() == 1);
        CHECK(ends_with(away.session.activities.at(0).subject, " · not saved for this project: The internet settings of your projects could not be read, so nothing was changed. Repair or remove this file first: " + kept.string()) == damaged);
        CHECK(contains_text(away.result(0), damaged ? "[The user allowed internet for now; it ran again through Mason's relay.]" : "[The user allowed internet for this project; it ran again through Mason's relay.]"));
        CHECK(damaged ? read_file(kept) == "{\"/work/one\": \"a" : network_settings::project_mode(away.box.home, away.session.workspace) == "ask");
    }
}
