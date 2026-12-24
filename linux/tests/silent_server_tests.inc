// MCP servers that don't answer when a request begins: they hold it up for the time of one, and Stop ends the wait.

void test_silent_servers() {
    using namespace mcp_servers;
    OddServer odd;
    const auto seconds = [](const std::function<void()>& work) {
        const auto started = std::chrono::steady_clock::now();
        work();
        return std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();
    };
    const auto stop_after = [](int milliseconds, const CancelToken& stop) { return std::thread([milliseconds, stop] { usleep(milliseconds * 1000); stop->store(true); }); };
    // Three at once, and one that answers. The next request doesn't wait for them again.
    std::vector<McpServer> servers = {odd.server("answers")};
    for (const char* name : {"one", "two", "three"}) {
        servers.push_back(odd.server(name, {{"ODD_WAIT", "60000"}}));
        servers.back().timeout_seconds = 2;
    }
    std::vector<std::pair<McpServer, McpTool>> found;
    CHECK(seconds([&] { found = mcp::native_tools(servers); }) < 4);
    CHECK(found.size() == 2 && found[0].first.name == "answers" && found[0].second.name == "about" && found[1].second.name == "fail");
    CHECK(seconds([&] { found = mcp::native_tools(servers); }) < 1.9 && found.size() == 2);

    // Stop: what had no time to answer is asked again by the next request.
    McpServer late = odd.server("late", {{"ODD_WAIT", "3000"}});
    CancelToken stop = make_cancel();
    std::thread stopper = stop_after(300, stop);
    CHECK(seconds([&] { found = mcp::native_tools({late}, stop); }) < 2.5 && found.empty());
    stopper.join();
    CHECK(mcp::native_tools({late}).size() == 2);

    // A whole run that is stopped while it waits for the list.
    McpServer silent = odd.server("silent", {{"ODD_WAIT", "60000"}});
    mcp::save({silent}, odd.box.home);
    mcp::remember_start(silent, odd.box.home);
    SessionStore store(odd.box.home);
    Session session = store.create(Workspace(odd.box.project.string()).root(), Permission::Auto);
    ScriptedModel model;
    model.replies = {say("Hello.")};
    stop = make_cancel();
    stopper = stop_after(500, stop);
    CHECK(seconds([&] { Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Say hello.", stop); }) < 5);
    stopper.join();
    CHECK(session.state == "Stopped" && session.turns.size() == 1 && model.seen.empty());
}
