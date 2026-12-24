// Tool calls written as text (docs/design/review-fixes.md §11): what stands between quotes is never changed, and an
// answer that only mentions the words that mark a call is an answer.

namespace {
const std::vector<ToolSpec>& text_call_tools() {
    static const std::vector<ToolSpec> tools = [] {
        std::vector<ToolSpec> made;
        for (const char* name : {"read_file", "write_file", "edit_file", "search_files", "run_command"}) made.push_back({name, "", json::object()});
        return made;
    }();
    return tools;
}
const std::string kQwenTemplate = "{% if tool_calls %}<tool_call>\n{{ call | tojson }}\n</tool_call>{% endif %}";
/// A model whose chat template marks a call with <tool_call>.
struct QwenModel : ScriptedModel {
    std::vector<std::pair<std::string, std::string>> template_markers() override { return tool_call_markers(kQwenTemplate); }
};
}  // namespace

void test_text_calls_between_quotes() {
    const auto qwen = tool_call_markers(kQwenTemplate);
    for (const std::string text : {"a{2,}b[^,]{0,}", "if (x) { y(1, 2, ); }", "[1, ]\n{\"a\": 1, }", "say \"hi\", } and \\{1,}\\ é ü 😀", "</tool_call> ``` <function=read_file>"}) {
        const std::string call = json{{"name", "edit_file"}, {"arguments", {{"new_text", text + text}, {"old_text", text}, {"path", "a.js"}}}}.dump();
        // As it is, with a comma too many, and without its last bracket: here the arguments come first, so the name does.
        const std::string arguments = call.substr(0, call.find("},\"name\""));
        for (const std::string& written : {call, arguments + ",},\"name\":\"edit_file\"}", call.substr(0, call.size() - 1)}) {
            for (const std::string& reply : {"<tool_call>\n" + written + "\n</tool_call>", "```json\n" + written + "\n```"}) {
                std::string why;
                const auto calls = recover_tool_calls(reply, text_call_tools(), qwen, &why);
                const json read = calls.size() == 1 ? json::parse(calls[0].arguments, nullptr, false) : json();
                CHECK(calls.size() == 1 && calls[0].name == "edit_file" && why.empty());
                CHECK(read.is_object() && read["old_text"] == text && read["new_text"] == text + text && read["path"] == "a.js");
            }
        }
    }
    // The arguments of a call that came through the tool-call channel are repaired the same way.
    Sandbox box;
    box.write("split.js", "const parts = /x+/;\n");
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    ScriptedModel model;
    ModelReply comma;
    comma.tool_calls.push_back({"c2", "edit_file", R"({"path":"split.js","old_text":"/x+/","new_text":"/[^,]{2,}/",})"});
    model.replies = {call("read_file", {{"path", "split.js"}}), comma, say("Done.")};
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Match two or more characters.");
    CHECK(session.state == "Completed" && box.read("split.js") == "const parts = /[^,]{2,}/;\n");
}

void test_text_call_formats() {
    const auto qwen = tool_call_markers(kQwenTemplate);
    const auto deepseek = tool_call_markers("<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>{{ name }}<｜tool▁call▁end｜><｜tool▁calls▁end｜>");
    const auto mistral = tool_call_markers("{{ '[TOOL_CALLS]' + calls|tojson }}");
    const auto lfm = tool_call_markers("<|tool_call_start|>{{ calls }}<|tool_call_end|>");
    const auto llama = tool_call_markers("{{- '<|python_tag|>' + tool_call.name }}");
    const auto coder = tool_call_markers("<tools>{{ tools }}</tools> then <tool_call>{{ call }}</tool_call>");
    const std::string arguments = R"({"path":"a.txt"})", read = R"({"name":"read_file","arguments":{"path":"a.txt"}})";
    struct Format {
        const char* name;
        std::string reply;
        std::vector<std::pair<std::string, std::string>> markers;
        std::string before = "";
    };
    for (const Format& format : std::vector<Format>{
             {"Qwen and Hermes", "I'll read it.\n<tool_call>\n" + read + "\n</tool_call>", qwen, "I'll read it."},
             {"Qwen without the closing marker", "<tool_call>\n" + read, qwen},
             {"Qwen with a code fence between the markers", "<tool_call>\n```json\n" + read + "\n```\n</tool_call>", qwen},
             {"Qwen 2.5 Coder", "<tools>\n" + read + "\n</tools>", coder},
             {"Qwen 3 Coder", "<tool_call>\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>\n</tool_call>", qwen},
             {"Qwen 3 Coder without markers", "Reading.\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>", {}, "Reading."},
             {"GLM 4", "<tool_call>read_file\n" + arguments + "\n</tool_call>", qwen},
             {"a name before its arguments", "<tool_call>read_file " + arguments + "</tool_call>", qwen},
             {"Mistral", "[TOOL_CALLS][" + read + "]", mistral},
             {"Mistral with spaces", "[TOOL_CALLS] [{\"name\": \"read_file\", \"arguments\": {\"path\": \"a.txt\"}}]", mistral},
             {"DeepSeek", "Reading.<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>read_file\n```json\n" + arguments + "\n```<｜tool▁call▁end｜><｜tool▁calls▁end｜>", deepseek, "Reading."},
             {"LFM", "<|tool_call_start|>[" + read + "]<|tool_call_end|>", lfm},
             {"Llama", "<|python_tag|>" + read, llama},
             {"Llama with parameters", "<|python_tag|>{\"name\":\"read_file\",\"parameters\":" + arguments + "}", llama},
             {"the OpenAI shape", "<tool_call>{\"type\":\"function\",\"function\":" + read + "}</tool_call>", qwen},
             {"arguments as text", "<tool_call>" + json{{"name", "read_file"}, {"arguments", arguments}}.dump() + "</tool_call>", qwen},
             {"a code block", "First I look at the file.\n```json\n" + read + "\n```\nThen I explain it.", {}, "First I look at the file."},
             {"a list in a code block", "```tool_code\n[" + read + "]\n```", {}},
             {"the whole reply", read, {}},
             {"the whole reply as a list", "[" + read + "]", {}},
             {"the whole reply, one bracket short", "\n" + read.substr(0, read.size() - 1) + "\n", {}},
             {"an older name of a tool", "<tool_call>{\"name\":\"run_shell\",\"arguments\":{\"path\":\"a.txt\"}}</tool_call>", qwen},
         }) {
        const WrittenCalls found = written_calls(format.reply, text_call_tools(), format.markers, false);
        const bool right = found.calls.size() == 1 && found.why.empty() && json::parse(found.calls[0].arguments, nullptr, false) == json({{"path", "a.txt"}}) && found.text == format.before;
        if (!right) std::cerr << "  the format of " << format.name << "\n";
        CHECK(right);
    }
    const std::string other = replace_all(read, "a.txt", "b.txt");
    for (const std::string& several : {"Both files.\n<tool_call>" + read + "</tool_call>\n<tool_call>" + other + "</tool_call>", "Both files.\n<tool_call>\n" + read + "\n" + other + "\n</tool_call>",
                                       "Both files.\n<|python_tag|>" + read + "; " + other, "Both files.\n```json\n" + read + "\n```\nand\n```json\n" + other + "\n```"}) {
        const WrittenCalls both = written_calls(several, text_call_tools(), qwen, false);
        CHECK(both.calls.size() == 2 && json::parse(both.calls[1].arguments)["path"] == "b.txt" && both.text == "Both files.");
    }
    // A file about tool calls is saved whole, whatever way the call that writes it is written.
    const std::string about = "Write <tool_call>{\"name\":…}</tool_call> or\n```json\n{\"a\":[1,2,]}\n```\n</parameter></function>\nEnd.\n";
    const std::string raw = "Write <tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}</tool_call> or\n```json\n{\"name\":\"read_file\"}\n```\n</function>\nEnd.";
    const std::string writes = json{{"name", "write_file"}, {"arguments", {{"path", "calls.md"}, {"content", about}}}}.dump();
    const std::string block = "<function=write_file>\n<parameter=path>\ncalls.md\n</parameter>\n<parameter=content>\n" + raw + "\n</parameter>\n</function>";
    for (const auto& [reply, saved] : std::vector<std::pair<std::string, std::string>>{{"<tool_call>\n" + writes + "\n</tool_call>", about}, {"```json\n" + writes + "\n```", about}, {writes, about},
             {json{{"version", 2}, {"message", "Writing."}, {"tools", json::array({json::parse(writes)})}}.dump(), about}, {"<tool_call>\n" + block + "\n</tool_call>", raw}, {block, raw}}) {
        const auto calls = recover_tool_calls(reply, text_call_tools(), qwen);
        CHECK(calls.size() == 1 && calls[0].name == "write_file" && json::parse(calls[0].arguments)["content"] == saved);
    }
}

void test_text_call_mentions() {
    const auto qwen = tool_call_markers(kQwenTemplate);
    const std::vector<std::string> answers = {
        "Qwen marks a call with <tool_call> and </tool_call>.",
        "The parser looks for `<tool_call>`, then for a name.",
        "The markers are:\n\n- `<tool_call>` before the call\n- `</tool_call>` after it\n\nread_file is one of the tools it can name.",
        "Use <tool_call> read_file when you want the text of a file.",
        "A call looks like this:\n\n```xml\n<tool_call>\n{\"name\": \"get_weather\", \"arguments\": {\"city\": \"Berlin\"}}\n</tool_call>\n```\n\nThe model writes the part between the markers.",
        "A call looks like this:\n\n```\n<tool_call>\n{\"name\": ..., \"arguments\": ...}\n</tool_call>\n```\n\nBoth fields are required.",
        "Templates with <function=…> put each value in <parameter=…> tags.",
        "Mistral writes [TOOL_CALLS] and Llama <|python_tag|> before a call.",
        "I left the <tool_call>",
        "<tool_call>broken",
        "The setting is `{\"name\": \"read_file\"}` in the list of tools.",
    };
    for (const std::string& answer : answers) {
        const WrittenCalls read = written_calls(answer, text_call_tools(), qwen, false);
        if (!read.calls.empty() || !read.why.empty() || read.text != answer) std::cerr << "  the answer " << answer << "\n";
        CHECK(read.calls.empty() && read.why.empty() && read.text == answer);
    }
    // A call that cannot be read still goes back to the model.
    for (const std::string bad : {"<tool_call>{\"name\":\"format_disk\",\"arguments\":{}}</tool_call>", "<tool_call>\n{read a.txt}\n</tool_call>", "<tool_call>{\"name\":\"read_file\",\"arguments\":[]}</tool_call>",
                                  "{\"version\":2,\"message\":\"Formatting.\",\"tools\":[{\"name\":\"format_disk\",\"arguments\":{}}]}"}) {
        const WrittenCalls read = written_calls(bad, text_call_tools(), qwen, false);
        CHECK(read.calls.empty() && !read.why.empty() && read.text == bad);
    }
    // A whole run: the answer is shown, and the model is not asked again.
    for (size_t i = 0; i < 5; i++) {
        Sandbox box;
        SessionStore store(box.home);
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        QwenModel model;
        model.replies = {say(answers[i])};
        Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "How do models mark a call?");
        CHECK(session.state == "Completed" && model.seen.size() == 1 && session.turns.back().answer == answers[i]);
    }
}

/// A long reply is read in one pass, whatever it holds.
void test_long_text_calls() {
    const auto qwen = tool_call_markers(kQwenTemplate);
    const auto repeated = [](const std::string& part, size_t size) {
        std::string made;
        while (made.size() < size) made += part;
        return made;
    };
    for (const std::string part : {"<tool_call>", "<tool_call>{\"", "<tool_call>{\"name\":\"nope\"}</tool_call>", "```\n<tool_call>{\"name\":\"nope\"}\n```\n", "<function=read_file>", "<function=read_file> then ", "<function=read_file><parameter=path>",
                                   "<parameter=path></parameter>", "<function=read_file><parameter=path></parameter>", "</parameter>", "</parameter> then ", "<parameter=path></parameter> then ", "```\n{\"", "```\n[", "{", "[[", "\"", "```", "<", "{\"a\":[1,"}) {
        for (const std::string start : {"", "<tool_call><function=read_file>", "<tool_call>{\"name\":\"write_file\",\"arguments\":{\"content\":\"", "{\"version\":2,\"message\":\""}) {
            const std::string reply = start + repeated(part, 1'000'000);
            const double seconds = seconds_for([&] { for (const bool cut : {false, true}) written_calls(reply, text_call_tools(), qwen, cut); });
            if (seconds > 3) std::cerr << "  " << seconds << " s for " << start << part << "…\n";
            CHECK(seconds < 3);
        }
    }
}
