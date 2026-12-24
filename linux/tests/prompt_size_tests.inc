// How large a prompt is, and what a model server says about one that is longer than its context
// (docs/design/review-fixes.md §9).

void test_prompt_size() {
    const auto turned_down = [](int status, const std::string& answer) {
        ModelUnavailable error("The model server returned HTTP " + std::to_string(status) + ".", status);
        error.answer = answer;
        return prompt_size::refusal(error);
    };
    const auto sizes = [](const std::optional<prompt_size::Refusal>& refusal, int prompt, int window) { return refusal && refusal->prompt == prompt && refusal->window == window; };
    // Fields, as llama.cpp names them; words with both sizes; words with the context's size; none.
    CHECK(sizes(turned_down(400, R"({"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error","n_prompt_tokens":90000,"n_ctx":65536}})"), 90000, 65536));
    CHECK(sizes(turned_down(400, R"({"error":{"message":"request (90000 tokens) exceeds the available context size (65536 tokens), try increasing it"}})"), 90000, 65536));
    CHECK(sizes(turned_down(400, R"({"object":"error","message":"This model's maximum context length is 65,536 tokens. However, your request has 90,000 input tokens. Please reduce the length of the input messages."})"), 90000, 65536));
    CHECK(sizes(turned_down(400, R"({"object":"error","message":"This model's maximum context length is 32,768 tokens. However, you requested 40,000 tokens (39,000 in the messages, 1,000 in the completion)."})"), 39000, 32768));
    CHECK(sizes(turned_down(400, "The input (90000 tokens) is longer than the model's context length (65536 tokens)."), 90000, 65536));
    CHECK(sizes(turned_down(400, "Input length (90000 tokens) exceeds the maximum allowed length (65536 tokens). Use a shorter input."), 90000, 65536));
    CHECK(sizes(turned_down(400, "Trying to keep the first 90000 tokens when context the overflows. However, the model is loaded with context length of only 65536 tokens, which is not enough."), 90000, 65536));
    CHECK(sizes(turned_down(400, "'max_tokens' is too large: 8192. This model's maximum context length is 65536 tokens and your request has 60000 input tokens."), 60000, 65536));
    CHECK(sizes(turned_down(400, "This model's maximum context length is 4097 tokens, however you requested 4500 tokens (500 in your prompt; 4000 for the completion)."), 500, 4097));
    CHECK(sizes(turned_down(400, "Requested token count exceeds the model's maximum context length of 8192 tokens. You requested a total of 9000 tokens: 808 tokens from the input messages and 8192 tokens for the completion."), 808, 8192));
    CHECK(sizes(turned_down(413, R"({"error":"Prompt is too long for the context"})"), 0, 0));
    CHECK(sizes(turned_down(400, R"({"error":{"message":"exceeds the context","n_prompt_tokens":"many","n_ctx":-5}})"), 0, 0));
    CHECK(sizes(turned_down(400, R"({"error":{"message":"exceeds the context","n_prompt_tokens":-3,"n_ctx":8192}})"), 0, 8192));
    CHECK(sizes(turned_down(400, "The context length 99999999999999999999 is exceeded."), 0, 0));
    // Some servers start the reply and say it there.
    CHECK(sizes(prompt_size::refusal(Error("The model server reported: the request exceeds the available context size (8192 tokens), try increasing it")), 0, 8192));
    // Anything else is no refusal.
    CHECK(!turned_down(400, R"({"error":{"message":"messages must alternate in this context"}})") && !turned_down(400, "") && !turned_down(404, "model not found"));
    CHECK(!turned_down(429, "Your context quota is exceeded.") && !turned_down(0, "The context is too long.") && !prompt_size::refusal(Error("The context is too long.")));
    CHECK(!prompt_size::refusal(Error("The model server reported: out of memory")));

    // What a refusal says is what the next prompt counts as, whatever Mason took it for.
    std::vector<ChatMessage> messages = {{"system", "Rules.", {}, ""}, {"user", "Look.", {}, ""}, {"assistant", "", {{"a", "read_file", R"({"path":"a.txt"})"}}, ""}, {"tool", std::string(20000, 'x'), {}, "a"}};
    int count = 1000;
    CHECK(prompt_size::learn({12000, 8192}, count, messages, 32768) == 8192 && compaction::next_prompt(count, messages) == 12000 && compaction::needed(12000, 8192));
    count = 1000;
    CHECK(prompt_size::learn({}, count, messages, 32768) == 32768 && compaction::next_prompt(count, messages) >= 32768);
    // No size at all: the context holds what it last took, or half of what it turned down.
    count = 1000;
    CHECK(prompt_size::learn({}, count, messages, 0) == compaction::next_prompt(1000, messages) / 2 && compaction::next_prompt(count, messages) >= compaction::next_prompt(1000, messages));
    count = 30000;
    CHECK(prompt_size::learn({}, count, messages, 0) == 30000);
    count = 0;
    CHECK(prompt_size::learn({5, 300}, count, messages, 0) == 300 && count == 1);

    // The last count tells how many tokens the conversation takes for its length. What came after it may take more.
    CHECK(prompt_size::since_last_reply(messages) == 2 && prompt_size::since_last_reply({messages[0], messages[1]}) == 2 && prompt_size::since_last_reply({}) == 0);
    std::vector<ChatMessage> talk = {{"system", std::string(4000, 'r'), {}, ""}, {"user", std::string(4000, 'u'), {}, ""}, {"assistant", std::string(400, 'a'), {}, ""}};
    const ToolSpec tool{"look", std::string(3990, 'd'), json::object()};
    CHECK(prompt_size::Measure(talk, {}, 0, 1)(talk) == 2100 && prompt_size::Measure(talk, {tool}, 0, 1)(talk) == 3099);
    const prompt_size::Measure measure(talk, {}, 3000, 1);
    CHECK(measure(talk) == 3160);  // 3,000 counted, and 400 characters as dense as figures
    talk[1].content = "Short.";
    CHECK(measure(talk) == 1661 && measure.usual(talk) == 1601);
    CHECK(measure({}) == 0);
    talk[2].images = {"data:image/png;base64,AAAA"};
    CHECK(prompt_size::Measure(talk, {}, 0, 0)(talk) == 2101);
    // Without a count the tools are reckoned too, at three bytes a token when the server never counts.
    CHECK(prompt_size::next(3000, talk, {tool}, true) == compaction::next_prompt(3000, talk) && prompt_size::next(0, talk, {tool}, true) == 3112 && prompt_size::next(0, talk, {tool}, false) == 4149);

    // A result cut to so many characters says so, and how to get the rest.
    const std::string fitted = result_budget::fit_in("read_file", std::string(3000, 'x'), 900);
    CHECK(fitted.size() < 1100 && fitted.find("[2,100 characters left out of the middle to fit the model's context. Read a smaller range with offset and limit to see the rest.]") != std::string::npos);
    CHECK(result_budget::fit_in("read_file", "short", 900) == "short" && result_budget::fit("read_file", std::string(20000, 'x'), 8192) == result_budget::fit_in("read_file", std::string(20000, 'x'), 4000));
}
