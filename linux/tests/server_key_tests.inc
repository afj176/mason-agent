// A model server's key goes with every request to it, and to no other server (docs/design/review-fixes.md §21).

static void test_server_keys() {
    Sandbox box;
    setenv("MASON_DATA_HOME", (box.base / "data").c_str(), 1);
    std::mutex lock;
    std::string kind = "llama.cpp", moved;
    std::set<std::string> with, without;
    // A server that was started with a key: without it, it only says that it is there and which models it has.
    FakeHttp server(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
        const std::vector<std::string> words = split(request.substr(0, request.find("\r\n")), ' ');
        if (words.size() < 2) return {400, "", ""};  // only a look whether anything listens here
        const std::string path = words[1];
        const bool has_key = to_lower(request).find("\r\nauthorization: bearer k1\r\n") != std::string::npos;
        std::lock_guard<std::mutex> hold(lock);
        (has_key ? with : without).insert(path);
        if (!moved.empty()) return {307, "", "Location: " + moved + path.substr(1) + "\r\n"};
        if (path == "/health") return {200, R"({"status": "ok"})", ""};
        if (path == "/v1/models") return {200, R"({"data": [{"id": "nova", "meta": {"n_ctx_train": 131072}}]})", ""};
        if (!has_key) return {401, R"({"error": {"message": "Invalid API Key"}})", ""};
        if (path == "/v1/chat/completions" && request.find("\"stream\":true") != std::string::npos)
            return {200, "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello.\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", ""};
        if (path == "/v1/chat/completions") return {200, R"({"choices": [{"message": {"role": "assistant", "content": "OK"}}]})", ""};
        if (kind == "llama.cpp" && path == "/props")
            return {200, R"({"default_generation_settings": {"n_ctx": 32768, "params": {"temperature": 0.25}}, "chat_template": "llama's own", "modalities": {"vision": true}})", ""};
        if (kind == "ollama" && path == "/api/show") return {200, R"({"template": "ollama's own", "capabilities": ["completion", "vision"]})", ""};
        if (kind == "lmstudio" && path == "/api/v0/models") return {200, R"({"data": [{"id": "nova", "type": "vlm"}]})", ""};
        return {404, "{}", ""};
    });
    const ModelEndpoint nova{server.url(), "nova", "k1"};
    const auto become = [&](const std::string& wanted) {
        std::lock_guard<std::mutex> hold(lock);
        kind = wanted;
        with.clear(), without.clear();
    };
    const auto asked = [&] {
        std::lock_guard<std::mutex> hold(lock);
        return join({with.begin(), with.end()}, " ") + (without.empty() ? "" : " | " + join({without.begin(), without.end()}, " "));
    };

    CHECK(OpenAIClient(nova).context_window() == 32768);  // without it a long session would never be shortened
    CHECK(OpenAIClient(nova).chat_template_text() == "llama's own" && generation::defaults(nova).server.temperature == 0.25);
    const DeclaredAbilities llama = abilities::read_server(nova, box.home);
    CHECK(llama.source == "llama.cpp" && llama.vision == true && llama.context_train == 131072);
    CHECK(OpenAIClient::models(nova.url, nova.key) == std::vector<std::string>{"nova"});
    wait_until_ready(nova, std::chrono::steady_clock::now() + std::chrono::seconds(10), nullptr, nullptr, nullptr, true);
    CHECK(OpenAIClient(nova).stream({{"user", "Hello"}}, {}, {}, nullptr).text == "Hello.");
    CHECK(asked() == "/health /props /v1/chat/completions /v1/models");  // each of them with the key, every time

    become("ollama");
    CHECK(OpenAIClient(nova).chat_template_text() == "ollama's own" && abilities::read_server(nova, box.home).source == "ollama" && asked() == "/api/show /props");
    become("lmstudio");
    CHECK(abilities::read_server(nova, box.home).source == "lmstudio" && asked() == "/api/show /api/v0/models /props");
    // A server that needs no key isn't sent an empty one.
    become("llama.cpp");
    CHECK(OpenAIClient(ModelEndpoint{server.url(), "nova", ""}).context_window() == 0 && asked() == " | /props");

    // Sent on to another server, Mason doesn't follow, so neither the key nor the question gets there.
    std::vector<std::string> strangers;
    FakeHttp elsewhere(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
        std::lock_guard<std::mutex> hold(lock);
        strangers.push_back(request);
        return {200, R"({"default_generation_settings": {"n_ctx": 1}})", ""};
    });
    {
        std::lock_guard<std::mutex> hold(lock);
        moved = elsewhere.url();
    }
    CHECK(OpenAIClient(nova).context_window() == 0 && abilities::read_server(nova, box.home).source.empty() && !OpenAIClient::models(nova.url, nova.key));
    {
        std::lock_guard<std::mutex> hold(lock);
        CHECK(strangers.empty());
    }

    // A server on another computer gets the key that was added with it, whatever the connection says, and no other's.
    add_remote_server(data_home(), "http://192.168.1.20:8080/v1", "k2");
    add_remote_server(data_home(), "http://192.168.1.21:8080");
    using Headers = std::vector<std::string>;
    CHECK(key_headers("http://192.168.1.20:8080/", "") == Headers{"Authorization: Bearer k2"} && key_headers("http://192.168.1.20:8080", "k1") == Headers{"Authorization: Bearer k2"});
    CHECK(key_headers("http://192.168.1.21:8080/", "k1").empty() && key_headers("http://192.168.1.22:8080/", "k1").empty() && key_headers("http://127.0.0.1:8080/", "").empty());
    CHECK(key_headers("http://127.0.0.1:8080/", "k1") == Headers{"Authorization: Bearer k1"});
    unsetenv("MASON_DATA_HOME");
}
