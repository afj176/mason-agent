// An odd reply doesn't end a run when it can be read (docs/design/review-fixes.md §7): a call without a name is left out,
// one without an id gets one, the first 32 calls run, a finish word Mason doesn't know means the reply is complete, and a
// broken character becomes �.

namespace odd_replies {
const std::string kDone = "data: [DONE]\n\n", kRead = R"({"path":"a.txt"})", kOther = R"({"path":"b.txt"})";
/// One choice as it stands on the wire.
std::string wire(const std::string& choice) { return "data: {\"choices\":[" + choice + "]}\n\n"; }
std::string wire_calls(const std::string& list, const std::string& finish = "null") { return wire("{\"index\":0,\"delta\":{\"tool_calls\":[" + list + "]},\"finish_reason\":" + finish + "}"); }
const std::string kEnd = wire("{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}") + kDone;
/// A piece of a call. What is empty is left out, and the number stands there as it is given.
std::string piece(const std::string& number, const std::string& id, const std::string& name, const std::string& arguments) {
    return "{" + (number.empty() ? "" : "\"index\":" + number + ",") + (id.empty() ? "" : "\"id\":\"" + id + "\",") + "\"type\":\"function\",\"function\":{" + (name.empty() ? "" : "\"name\":\"" + name + "\",") + "\"arguments\":" + json(arguments).dump() + "}}";
}
/// What is read from a stream: its calls, its text and its thinking, or what was wrong with it.
std::string read_of(const std::string& stream, const StreamSink* sink = nullptr) {
    try {
        StreamAssembler assembler;
        std::string text;
        for (const std::string& line : split(stream, '\n', false)) text += assembler.feed(line, sink);
        const ModelReply reply = assembler.finish();
        std::vector<std::string> calls;
        for (const ToolCall& call : reply.tool_calls) calls.push_back(call.id + ":" + call.name + call.arguments);
        return join(calls, " ") + "|" + (text == reply.text ? text : text + " / " + reply.text) + "|" + reply.reasoning + (assembler.ended() ? "" : " cut");
    } catch (const std::exception& error) {
        return error.what();
    }
}
}  // namespace odd_replies

void test_odd_replies() {
    using namespace odd_replies;
    const auto reads = [](const std::string& stream, const std::string& expected) {
        const std::string read = read_of(stream);
        if (read != expected) std::cerr << "  " << stream.substr(0, 300) << "\n  reads " << read.substr(0, 300) << "\n";
        CHECK(read == expected);
    };
    const std::string a_file = "a:read_file" + kRead, b_list = "b:list_files{}";

    // Names, ids and numbers.
    reads(wire_calls(piece("0", "a", "read_file", kRead) + "," + piece("1", "b", "", "{}") + "," + piece("2", "c", " ", "{}")) + kEnd, a_file + "||");
    reads(wire_calls(piece("0", "", "read_file", kRead) + "," + piece("1", "", "list_files", "{}")) + kEnd, "call_0:read_file" + kRead + " call_1:list_files{}||");
    reads(wire_calls(piece("0", "a", "read_file", kRead)) + wire_calls(piece("0", "b", "list_files", "{}")) + kEnd, a_file + " " + b_list + "||");
    reads(wire_calls(piece("0", "", "read_file", kRead)) + wire_calls(piece("0", "", "read_file", kOther)) + kEnd, "call_0:read_file" + kRead + " call_1:read_file" + kOther + "||");
    reads(wire_calls(piece("", "", "read_file", kRead) + "," + piece("", "", "read_file", kOther)) + kEnd, "call_0:read_file" + kRead + " call_1:read_file" + kOther + "||");
    // One call in pieces: with a new id each time, with its name said again, with its name in two parts, without a number.
    reads(wire_calls(piece("0", "a", "read_file", "{\"path\":")) + wire_calls(piece("0", "b", "", "\"a.txt\"}")) + kEnd, a_file + "||");
    reads(wire_calls(piece("0", "a", "read_file", "{\"path\":")) + wire_calls(piece("0", "", "read_file", "\"a.txt\"}")) + kEnd, a_file + "||");
    reads(wire_calls(piece("0", "a", "read_", "")) + wire_calls(piece("0", "", "file", kRead)) + kEnd, a_file + "||");
    reads(wire_calls(piece("", "a", "read_file", "{\"path\":")) + wire_calls(piece("", "", "", "\"a.txt\"}")) + kEnd, a_file + "||");
    // Numbers with gaps, and what is no number.
    reads(wire_calls(piece("3", "a", "read_file", kRead) + "," + piece("null", "b", "list_files", "{}")) + kEnd, a_file + " " + b_list + "||");
    reads(wire_calls(piece("\"0\"", "a", "read_file", kRead) + "," + piece("\"1\"", "b", "list_files", "{}")) + kEnd, a_file + " " + b_list + "||");
    reads(wire_calls("{\"index\":0,\"id\":\"a\",\"type\":\"\",\"function\":{\"name\":\"read_file\",\"arguments\":" + kRead + "}}") + kEnd, a_file + "||");
    // The first 32 of many, and no more are shown while they arrive.
    for (const int sent : {20, 40}) {
        std::vector<std::string> pieces, expected;
        const auto file = [](int number) { return "{\"path\":\"" + std::to_string(number) + ".txt\"}"; };
        for (int i = 0; i < sent; i++) pieces.push_back(piece(std::to_string(i), "c" + std::to_string(i), "read_file", file(i)));
        for (int i = 0; i < std::min(sent, 32); i++) expected.push_back("c" + std::to_string(i) + ":read_file" + file(i));
        size_t started = 0, last = 0;
        StreamSink sink;
        sink.tool_call_started = [&](size_t index, const std::string&) { started++; last = index; };
        CHECK(read_of(wire_calls(join(pieces, ",")) + kEnd, &sink) == join(expected, " ") + "||" && started == expected.size() && last + 1 == expected.size());
        std::string written;
        for (int i = 0; i < sent; i++) written += "<tool_call>{\"name\":\"read_file\",\"arguments\":" + kRead + "}</tool_call>\n";
        CHECK(recover_tool_calls(written, text_call_tools(), tool_call_markers(kQwenTemplate)).size() == expected.size());
    }

    // How a reply ends. An empty finish word says nothing, and more may follow.
    for (const std::string word : {"eos", "content_filter", "end_turn"}) reads(wire("{\"delta\":{\"content\":\"Hello.\"},\"finish_reason\":\"" + word + "\"}"), "|Hello.|");
    reads(wire("{\"delta\":{\"content\":\"Hel\"},\"finish_reason\":\"\"}") + wire("{\"delta\":{\"content\":\"lo.\"},\"finish_reason\":\"stop\"}") + kDone, "|Hello.|");
    reads(wire("{\"delta\":{\"content\":\"Hel\"},\"finish_reason\":\"\"}"), "|Hel| cut");
    // Signs of life are passed over. A piece that can't be read never is: half a call would pass for a whole one.
    reads(wire("{\"delta\":null}") + wire("null") + "data: ping\n\ndata: \"\"\n\ndata: null\n\n" + wire("{\"delta\":{\"content\":\"Hello.\",\"tool_calls\":{}},\"finish_reason\":\"stop\"}") + kDone, "|Hello.|");
    reads(wire("{\"delta\":{\"content\":\"Hel\"}}") + "data: {\"choices\":[{\"index\":0,\"del\n\n" + wire("{\"delta\":{\"content\":\"lo.\"},\"finish_reason\":\"stop\"}") + kDone, "A part of the model server's reply could not be read.");
    reads(wire("{\"delta\":{\"content\":\"Hello.\"},\"finish_reason\":\"stop\"}") + "data: {\"usage\":{\n\n" + kDone, "|Hello.|");
    // The same thinking under both names is one.
    reads(wire(R"({"delta":{"reasoning_content":"hm","reasoning":"hm"}})") + wire(R"({"delta":{"reasoning_content":"","reasoning":", so"}})") + wire(R"({"delta":{"content":"Hello."},"finish_reason":"stop"})"), "|Hello.|hm, so");

    // Half a character becomes �; a whole one and a written escape stay. So do bytes that are no text.
    reads(wire(R"({"delta":{"content":"hi \ud83d"}})") + wire(R"({"delta":{"content":"\ude00 \ud83d\ude00 \\ud83d"},"finish_reason":"stop"})") + kDone, "|hi �� 😀 \\ud83d|");
    reads(wire("{\"delta\":{\"reasoning_content\":\"hm \\ud83d\",\"content\":\"hi \xff\xfe é\"},\"finish_reason\":\"stop\"}") + kDone, "|hi �� é|hm �");
    CHECK(WrittenJson::mended(R"({"a":"\uD83D\uDE00\ud83d\\ud83d\u00e9\ude00\ud8"})") == R"({"a":"\uD83D\uDE00\ufffd\\ud83d\u00e9\ufffd\ud8"})");
    const WrittenCalls fallback = written_calls(R"({"version":2,"message":"hi \ud83d","tools":[{"name":"read_file","arguments":{"path":"a\ud83d.txt"}}]})", text_call_tools(), {}, false);
    CHECK(fallback.text == "hi �" && fallback.calls.size() == 1 && json::parse(fallback.calls[0].arguments)["path"] == "a�.txt");
}

/// A whole run through such replies, and one whose reply has to be asked for again.
void test_odd_replies_in_runs() {
    using namespace odd_replies;
    Sandbox box;
    box.write("a.txt", "alpha\n");
    SessionStore store(box.home);
    const auto run = [&](ScriptedServer& server) {
        OpenAIClient client(server.endpoint());
        Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
        Agent agent(store, client, nullptr, [](const AgentEvent&) {});
        agent.retry_unit = std::chrono::milliseconds(1);
        agent.run(session, "Write b.txt.");
        return session;
    };
    ScriptedServer odd({{200, wire_calls(piece("null", "", "read_file", kRead) + "," + piece("null", "", "", "{}") + "," + piece("null", "", "list_files", "{}"), "\"function_call\"") + kDone, ""},
                        {200, wire_calls("{\"index\":0,\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":" + json(R"({"path":"b.txt","content":"x \ud83d y\n"})").dump() + "}}", "\"eos\"") + kDone, ""},
                        {200, wire("{\"delta\":{\"content\":\"Written.\"},\"finish_reason\":\"end_turn\"}"), ""}});
    const Session session = run(odd);
    std::string steps;
    for (const Activity& step : session.activities) steps += step.tool + ":" + step.state + " ";
    CHECK(session.state == "Completed" && session.turns.back().answer == "Written." && steps == "read_file:completed list_files:completed write_file:completed ");
    CHECK(box.read("b.txt") == "x � y\n");
    if (session.state != "Completed") std::cerr << "  " << session.state << " " << session.detail << " " << steps << "\n";

    ScriptedServer broken({{200, wire("{\"delta\":{\"content\":\"Hel\"}}") + "data: {\"choices\":[{\"index\":0,\"del\n\n" + stream_of("lo."), ""}, {200, stream_of("Hello."), ""}});
    const Session again = run(broken);
    CHECK(again.state == "Completed" && again.turns.back().answer == "Hello." && broken.asked == 2);
}
