// A model server on another computer, taken off the list while its model is in use (docs/design/review-fixes.md §25).

void test_removed_server() {
    DataAtHome box;
    add_remote_server(box.data, "http://192.168.1.20:8080", "");
    const ModelEndpoint away{"http://192.168.1.20:8080/", "qwen", ""}, here{"http://127.0.0.1:8080/", "qwen", ""};
    CHECK(may_connect(away.url) && may_connect(here.url) && !may_connect("http://192.168.1.21:8080/") && !may_connect("") && !may_connect("junk"));
    // Whether a connection takes tools is the same answer with a client for it and without.
    CHECK(chat::calls_tools(away) && chat::calls_tools(OpenAIClient(away)));
    chat::mark_cannot_call_tools(OpenAIClient(away));
    CHECK(!chat::calls_tools(away) && !chat::calls_tools(OpenAIClient(away)) && chat::calls_tools(here));

    CHECK(remote_command("remove http://192.168.1.20:8080", box.data) == "Removed http://192.168.1.20:8080/.");
    CHECK(!may_connect(away.url) && may_connect(here.url));
    // No client can be made for it now; what the pages ask about the model in use must not need one.
    CHECK_THROWS(OpenAIClient(away).name());
    CHECK(!chat::calls_tools(away));
    CHECK(!OpenAIClient::models(away.url, "", 1));
    CHECK(generation::values(away, box.data).empty() && !generation::defaults(away, "").server.temperature);
    CHECK(!abilities::remembered(abilities::key_for(away), box.data));
    CHECK(!abilities::read_server(away, box.data).tool_calls);
}
