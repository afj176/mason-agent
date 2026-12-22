// docs/design/run-fixes.md: thoughts folded, steers shown at once, context and compaction, the projector one folder
// up, view_design fixes and starting a design. Included from tests.cpp.

// 1. Thinking starts folded; its header says how long it took.
static void test_run_fixes_thoughts() {
    CHECK(!live::kThinkingStartsOpen);
    const auto now = live::Clock::now();
    live::Item thinking;
    thinking.kind = live::ItemKind::Thinking;
    thinking.started = now - std::chrono::seconds(12);
    CHECK(live::thinking_header(thinking, now) == "Thinking · 12s");
    thinking.state = "completed";
    thinking.ended = now;
    CHECK(live::thinking_header(thinking, now) == "Thought for 12s");
    thinking.ended = thinking.started;
    CHECK(live::thinking_header(thinking, now) == "Thought for 1s");  // never "0s"
    thinking.replayed = true;
    CHECK(live::thinking_header(thinking, now) == "Thought");  // read back with no time kept
    thinking.started = now - std::chrono::seconds(40);
    thinking.ended = now;
    CHECK(live::thinking_header(thinking, now) == "Thought for 40s");  // read back with its time
    // The live turn opens a running thinking row as the model thinks, for Code and Chat alike.
    live::Turn turn;
    turn.start();
    turn.reasoning("Let me look at the footer.");
    const auto found = std::find_if(turn.items.begin(), turn.items.end(), [](const live::Item& item) { return item.kind == live::ItemKind::Thinking; });
    CHECK(found != turn.items.end() && found->running() && starts_with(live::thinking_header(*found), "Thinking · "));
}

// 2. A steer shows at once; its caption goes when the model is given it, or when it becomes the next request.
static void test_run_fixes_steer() {
    CHECK(std::string(live::kSteerCaption) == "Mason reads this at its next step");
    live::Waiting waiting;
    waiting.sent("  also the footer  ");
    waiting.sent("");
    CHECK(waiting.messages() == std::vector<std::string>{"also the footer"});
    CHECK(!waiting.given("something else") && waiting.given("also the footer") && waiting.messages().empty());

    Sandbox box;
    SessionStore store(box.home);
    // Given to the model at its next call: the Steered event takes the caption away before that call.
    {
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel model;
        model.delay_ms = 200;
        model.replies = {call("read_file", {{"path", "calc.py"}}), say("Done, footer too.")};
        live::Waiting shown;
        size_t shown_at_send = 0, shown_at_next_call = 99;
        Agent agent(store, model, nullptr, [&](const AgentEvent& event) { shown.apply(event); });
        model.on_request = [&](size_t number) {
            if (number == 1) {
                agent.send_while_running("also the footer", true);
                shown.sent("also the footer");
                shown_at_send = shown.messages().size();
            }
            if (number == 2) shown_at_next_call = shown.messages().size();
        };
        agent.run(session, "fix the header");
        CHECK(shown_at_send == 1 && shown_at_next_call == 0 && shown.messages().empty());
        CHECK(session.turns.size() == 1 && session.turns[0].steering == std::vector<std::string>{"also the footer"});
    }
    // Sent while the last reply is written: the run ends first, so it becomes the next request and the caption goes.
    {
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel model;
        model.delay_ms = 200;
        model.replies = {say("Header fixed."), say("Footer fixed.")};
        live::Waiting shown;
        bool followed = false;
        Agent agent(store, model, nullptr, [&](const AgentEvent& event) {
            followed = followed || event.kind == AgentEvent::Kind::FollowUp;
            shown.apply(event);
        });
        model.on_request = [&](size_t number) {
            if (number == 1) {
                agent.send_while_running("and the footer", true);
                shown.sent("and the footer");
            }
        };
        agent.run(session, "fix the header");
        CHECK(followed && shown.messages().empty());
        CHECK(session.turns.size() == 2 && session.turns[1].request == "and the footer" && session.turns[1].answer == "Footer fixed.");
    }
}

/// A per-layer array of u32 in a test GGUF header (0 for a layer that keeps no cache).
static void gguf_u32_array(GgufHeader& header, const std::string& key, const std::vector<uint32_t>& values) {
    GgufHeader::put_text(header.body, key);
    GgufHeader::put<uint32_t>(header.body, 9);
    GgufHeader::put<uint32_t>(header.body, 4);
    GgufHeader::put<uint64_t>(header.body, values.size());
    for (uint32_t value : values) GgufHeader::put<uint32_t>(header.body, value);
    header.count++;
}

// 3. The context: the size the model declares, the KV estimate from header fields, and stepping down after a failure.
static void test_run_fixes_context() {
    Sandbox box;
    const fs::path root = box.base / "models";
    const int64_t GiB = 1LL << 30;

    // The architecture of the run that showed the bug: qwen4exp, 1M declared, a hybrid of attention and recurrent layers.
    GgufHeader()
        .text("general.architecture", "qwen4exp").u32("qwen4exp.block_count", 40).u32("qwen4exp.attention.head_count", 16).u32("qwen4exp.attention.head_count_kv", 2)
        .u32("qwen4exp.embedding_length", 2048).u32("qwen4exp.attention.key_length", 256).u32("qwen4exp.attention.value_length", 256).u32("qwen4exp.full_attention_interval", 4)
        .u32("qwen4exp.ssm.state_size", 128).u32("qwen4exp.ssm.inner_size", 4096).u32("qwen4exp.ssm.group_count", 16).u32("qwen4exp.ssm.conv_kernel", 4)
        .u32("qwen4exp.context_length", 1048576).write(root / "exp/Qwen4-UD-IQ1_S.gguf", 9 * GiB);
    const MemoryProfile exp = read_gguf_profile(root / "exp/Qwen4-UD-IQ1_S.gguf");
    CHECK(exp.estimated() && exp.architecture == "qwen4exp" && exp.max_context == 1048576);
    CHECK(exp.kv_bytes_per_token == 10.0 * 2 * (256 + 256) * 2);  // every fourth layer keeps a per-token cache
    CHECK(exp.workspace_bytes > 1.25 * kGiB && exp.basis.find("10 layers keep a per-token cache, 30 recurrent layers") != std::string::npos);

    // A per-layer KV head count: 0 marks a layer with no per-token cache.
    {
        GgufHeader header;
        header.text("general.architecture", "mixedarch").u32("mixedarch.block_count", 4).u32("mixedarch.attention.head_count", 8).u32("mixedarch.embedding_length", 1024)
            .u32("mixedarch.context_length", 262144);
        gguf_u32_array(header, "mixedarch.attention.head_count_kv", {4, 0, 0, 2});
        header.write(root / "mixed/m.gguf", 2 * GiB);
        const MemoryProfile mixed = read_gguf_profile(root / "mixed/m.gguf");
        CHECK(mixed.estimated() && mixed.kv_bytes_per_token == 6.0 * (128 + 128) * 2);
    }
    // An architecture Mason never listed, with plain attention fields: the same formula as the listed ones.
    GgufHeader().text("general.architecture", "mystery").u32("mystery.block_count", 24).u32("mystery.attention.head_count", 16).u32("mystery.attention.head_count_kv", 4)
        .u32("mystery.embedding_length", 2048).u32("mystery.context_length", 131072).write(root / "mystery/m.gguf", 3 * GiB);
    const MemoryProfile mystery = read_gguf_profile(root / "mystery/m.gguf");
    CHECK(mystery.estimated() && mystery.kv_bytes_per_token == 24.0 * 4 * (128 + 128) * 2 && mystery.basis == "GGUF file size, FP16 KV cache and bounded prompt batching");
    // Missing fields: no estimate, and the measured rule decides.
    GgufHeader().text("general.architecture", "bare").u32("bare.context_length", 1048576).write(root / "bare/b.gguf", 9 * GiB);
    const MemoryProfile bare = read_gguf_profile(root / "bare/b.gguf");
    CHECK(!bare.estimated() && bare.unknown == "GGUF attention metadata is insufficient for a fit estimate." && bare.max_context == 1048576);

    // The best fit for a model with no estimate: as much as a rough estimate of its memory allows, with no ceiling.
    const MemoryReading gpu{"NVIDIA GeForce RTX 5090 Laptop GPU", 22.0 * kGiB, 24.0 * kGiB, true};
    const sizes::BestFit open = sizes::best_fit(bare, gpu, nullptr);
    const auto ram = sizes::best_fit(exp, {"System memory", 22 * kGiB, 24 * kGiB, false}, nullptr);
    CHECK(ram.processor && ram.whole && ram.context >= 131072 && ram.why == "largest that fits in system memory");
    CHECK(open.whole && !open.processor && open.context == 131072 && open.why == "memory is measured when it loads");
    // A start that failed at 128K: the next best fit steps down to 64K.
    ModelRecord failed;
    failed.contexts[131072].start_failures = 1;
    failed.contexts[131072].last_start_error = "Not enough GPU memory";
    CHECK(sizes::best_fit(bare, gpu, &failed).context == 65536);
    // A record whose only size is 32K says 32K fits, not that more does not.
    ModelRecord only32;
    only32.contexts[32768].starts = 3;
    only32.contexts[32768].runs = 10;
    CHECK(sizes::best_fit(bare, gpu, &only32).context == 131072);
    // With an estimate: the largest that fits, unless the record says a larger size started here.
    const sizes::BestFit estimated = sizes::best_fit(exp, gpu, nullptr);
    CHECK(estimated.whole && estimated.context >= 131072 && estimated.why == "largest that fits the graphics card" && sizes::sits_wholly(exp, gpu, estimated.context, nullptr));
    const MemoryReading small{"NVIDIA GeForce RTX 4080", 14.5 * kGiB, 16.0 * kGiB, true};
    CHECK(sizes::best_fit(exp, small, nullptr).context == 65536);
    ModelRecord started;
    started.contexts[131072].starts = 1;
    const sizes::BestFit known = sizes::best_fit(exp, small, &started);
    CHECK(known.context == 131072 && known.whole && known.why == "ran here before");
    // A declared capacity is the most; weights that do not fit never sit wholly on the card.
    MemoryProfile short_model = bare;
    short_model.max_context = 40960;
    CHECK(sizes::best_fit(short_model, gpu, nullptr).context == 40960);
    MemoryProfile heavy = bare;
    heavy.tensors.reset();
    heavy.weight_bytes = 30.0 * kGiB;
    CHECK(!sizes::best_fit(heavy, gpu, nullptr).whole);
    CHECK(!sizes::best_fit(heavy, gpu, &started).whole);
    CHECK(!sizes::best_fit(exp, {"Busy", 0, 24 * kGiB, true}, &started).whole);
    // Runs that ran out of room at a size make it too small for coding: the best fit is another size.
    started.contexts[131072].runs = 1;
    started.contexts[131072].ran_out_of_room = 1;
    CHECK(sizes::best_fit(exp, small, &started).context == 65536);
    // A failed start steps down by half and says so.
    CHECK(records::stepped_down(65536, 131072) == "Started at 64K: 128K did not fit in the graphics card's memory.");
    CHECK(records::memory_failure("Not enough GPU memory") && records::memory_failure("ggml_backend_cuda_buffer_type_alloc_buffer: failed to allocate CUDA0 buffer") &&
          !records::memory_failure("llama.cpp stopped while loading: bad magic"));

    // Cleared-only and summary compactions are kept apart in the record.
    ModelRecord record;
    record.contexts[131072].compactions = 1;
    record.contexts[131072].cleared = 2;
    const ModelRecord again = records::from_json(records::to_json(record));
    CHECK(again.contexts.at(131072).cleared == 2 && again.contexts.at(131072).compactions == 1);
    ModelRecord merged;
    records::merge(merged, again);
    records::merge(merged, again);
    CHECK(merged.contexts.at(131072).cleared == 4);
}

// 3. Compaction clears old tool results first, like Claude Code.
static void test_run_fixes_clearing() {
    CHECK(compaction::cleared_text("read_file", "design/home.html", 412) == "[Cleared to save room: read_file design/home.html, 412 lines. Run it again if you need it.]");
    CHECK(compaction::cleared_text("run_command", "", 1) == "[Cleared to save room: run_command, 1 line. Run it again if you need it.]");

    std::string page;
    for (int line = 1; line <= 412; line++) page += std::to_string(line) + "\t<div class=\"row\">line</div>\n";
    std::vector<ChatMessage> messages = {{"system", "sys", {}, ""}, {"user", std::string(800, 'u'), {}, ""}};
    auto add = [&](const std::string& id, const std::string& tool, const json& arguments, const std::string& result) {
        messages.push_back({"assistant", "Looking at " + id + std::string(400, '.'), {{id, tool, arguments.dump()}}, ""});
        messages.push_back({"tool", result, {}, id});
    };
    add("r0", "read_file", {{"path", "design/home.html"}}, page);
    add("e0", "edit_file", {{"path", "design/home.html"}}, "Edited design/home.html\n" + std::string(600, '+'));
    add("p0", "update_plan", {{"steps", json::array()}}, "Plan updated.\n" + std::string(600, '-'));
    add("a0", "ask_user", {{"question", "Which look?"}}, "The user answered: bright and playful\n" + std::string(600, ' ') + "x");
    add("s0", "short", json::object(), "ok");
    for (int i = 1; i <= 8; i++) add("n" + std::to_string(i), "read_file", {{"path", "f" + std::to_string(i) + ".txt"}}, std::string(1000, 'n'));
    const std::vector<ChatMessage> before = messages;
    CHECK(compaction::clear_old_results(messages) == 2);
    auto result_of = [&](const std::string& id) { return std::find_if(messages.begin(), messages.end(), [&](const ChatMessage& m) { return m.role == "tool" && m.tool_call_id == id; })->content; };
    CHECK(result_of("r0") == "[Cleared to save room: read_file design/home.html, 412 lines. Run it again if you need it.]");
    CHECK(result_of("e0") == "Edited design/home.html");  // an edit keeps its one-line result
    CHECK(starts_with(result_of("p0"), "Plan updated.\n") && utf8_length(result_of("p0")) > 300);  // the plan is never cleared
    CHECK(starts_with(result_of("a0"), "The user answered") && utf8_length(result_of("a0")) > 300);  // nor the user's answers
    CHECK(result_of("s0") == "ok");
    for (int i = 1; i <= 8; i++) CHECK(result_of("n" + std::to_string(i)) == std::string(1000, 'n'));  // the newest 8 stay
    for (size_t i = 0; i < messages.size(); i++) {
        if (messages[i].role != "tool") CHECK(messages[i].content == before[i].content);  // the user's and the model's words stay
    }
    CHECK(compaction::clear_old_results(messages) == 0);  // nothing more to clear

    // In a run: clearing brings the prompt under 60%, so no summary is asked for, and the thread says so.
    Sandbox box;
    SessionStore store(box.home);
    // A session whose last prompt filled `share` of the window, with `results` old file reads of 4,000 characters.
    auto busy_session = [&](int results, double share, int* window) {
        Session session = store.create(Workspace(box.project.string()).root(), Permission::ReadOnly);
        ScriptedModel first;
        first.replies = {say("Hello.")};
        Agent(store, first, nullptr, [](const AgentEvent&) {}).run(session, "start");
        for (int i = 0; i < results; i++) {
            const std::string id = "old" + std::to_string(i);
            session.messages.push_back({"assistant", "", {{id, "read_file", json({{"path", "f" + std::to_string(i) + ".txt"}}).dump()}}, ""});
            session.messages.push_back({"tool", std::string(4000, 'x'), {}, id});
        }
        session.messages.push_back({"assistant", "Read them all.", {}, ""});
        session.prompt_tokens = compaction::estimate_tokens(session.messages);
        *window = static_cast<int>(session.prompt_tokens / share);
        return session;
    };
    {
        int window = 0;
        Session session = busy_session(20, 0.8, &window);
        ScriptedModel model;
        model.window = window;
        model.replies = {say("Answer.")};
        Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "next question");
        CHECK(session.state == "Completed" && model.seen.size() == 1 && session.turns.back().cleared == 1 && session.turns.back().compactions == 0 && session.compactions == 0);
        const auto line = std::find_if(session.turns.back().notes.begin(), session.turns.back().notes.end(), [](const auto& note) { return note.text == compaction::kClearedLine; });
        CHECK(line != session.turns.back().notes.end());
        size_t cleared = 0;
        for (const ChatMessage& message : model.seen[0]) cleared += starts_with(message.content, "[Cleared to save room: read_file f") ? 1 : 0;
        CHECK(cleared == 12);
        CHECK(records::from_turn(session, session.turns.size() - 1, window, "m").contexts.at(window).cleared == 1);
    }
    // Not enough: the summary follows, as before, with the existing compaction line.
    {
        int window = 0;
        Session session = busy_session(10, 0.76, &window);
        ScriptedModel model;
        model.window = window;
        model.replies = {say("Earlier: files were read."), say("Earlier: files were read."), say("Earlier: files were read."), say("Answer.")};
        Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "next question");
        CHECK(session.state == "Completed" && session.turns.back().compactions == 1 && session.turns.back().cleared == 0);
        CHECK(std::any_of(session.turns.back().notes.begin(), session.turns.back().notes.end(), [](const auto& note) { return starts_with(note.text, "Context compacted"); }));
    }
}

// 4. The projector that sits one folder up.
static void test_run_fixes_projector() {
    Sandbox box;
    const fs::path snapshot = box.base / "hub/models--unsloth--Qwen4-35B-A3B-GGUF/snapshots/abc123";
    auto touch = [](const fs::path& file) {
        fs::create_directories(file.parent_path());
        std::ofstream(file, std::ios::binary) << "GGUF";
    };
    const fs::path weights = snapshot / "UD-IQ1_S/Qwen4-35B-A3B-UD-IQ1_S-00001-of-00002.gguf";
    touch(weights);
    touch(snapshot / "UD-IQ1_S/Qwen4-35B-A3B-UD-IQ1_S-00002-of-00002.gguf");
    CHECK(projector_for(weights).empty());
    touch(snapshot / "mmproj-F32.gguf");
    touch(snapshot / "mmproj-F16.gguf");
    CHECK(projector_for(weights) == (snapshot / "mmproj-F16.gguf").string());  // F16 first
    const LocalModel model{"Qwen4-35B-A3B-UD-IQ1_S", weights.string(), 1, "Test"};
    CHECK(model.projector() == (snapshot / "mmproj-F16.gguf").string() && model.role() == "vision");
    CHECK(abilities::from_files(model, box.home).reads_images());
    // One beside the weights still wins.
    touch(snapshot / "UD-IQ1_S/mmproj-own.gguf");
    CHECK(projector_for(weights) == (snapshot / "UD-IQ1_S/mmproj-own.gguf").string());

    // A folder of one model's quants, outside a snapshot: a projector named for the model's stem.
    const fs::path quants = box.base / "models/Qwen4-GGUF";
    const fs::path q4 = quants / "Q4_K_M/Qwen4-35B-A3B-Q4_K_M.gguf";
    touch(q4);
    touch(quants / "mmproj-Other-Model-F16.gguf");
    CHECK(projector_for(q4).empty());  // another model's projector is not taken
    touch(quants / "mmproj-Qwen4-35B-A3B-BF16.gguf");
    CHECK(projector_for(q4) == (quants / "mmproj-Qwen4-35B-A3B-BF16.gguf").string());
    // A plain models folder: the folder above is not looked in.
    const fs::path flat = box.base / "plain/models/coder.gguf";
    touch(flat);
    touch(box.base / "plain/mmproj.gguf");
    CHECK(projector_for(flat).empty());

    // A download from an image-text-to-text repository takes the F16 projector along.
    HubRepository repository{"unsloth/Qwen4-35B-A3B-GGUF", "main", "", false,
                             {{"UD-IQ1_S/Qwen4-UD-IQ1_S.gguf", 9 * (1LL << 30), ""}, {"mmproj-BF16.gguf", 900, ""}, {"mmproj-F16.gguf", 900, ""}, {"mmproj-F32.gguf", 1800, ""}}};
    CHECK(!repository.reads_images());
    repository.pipeline_tag = "image-text-to-text";
    CHECK(repository.reads_images() && repository.projector() && repository.projector()->file == "mmproj-F16.gguf");
    repository.builds.erase(repository.builds.begin() + 2);
    CHECK(repository.projector()->file == "mmproj-BF16.gguf");
}

// 5. view_design: overflow counts only what shows, a region looks at that region, local files load.
static void test_run_fixes_view_design() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/base.css", ".hero{background:rgb(1, 2, 3)}");
    box.write("design/tokens.css", "@import url(\"base.css\");\n:root{--color-accent:#ff6600}");
    box.write("design/home.html",
              "<!doctype html><meta name=\"mason:frame\" content=\"400x300\"><link rel=\"stylesheet\" href=\"tokens.css\">"
              "<style>body{margin:0}h1{margin:0;height:40px}.hero{position:relative;overflow:hidden;width:400px;height:200px}"
              ".dot{position:absolute;right:-40px;top:10px;width:80px;height:80px;border-radius:50%;background:#f0c}"
              ".hero__machine{position:absolute;left:20px;top:30px;width:200px;height:120px;background:#fff}</style>"
              "<h1>Outside</h1><section class=\"hero\"><div class=\"dot\" aria-hidden=\"true\"></div>"
              "<div class=\"hero__machine\"><h2>Gumball</h2><button>Buy</button></div></section>"
              "<div id=\"gone\" style=\"visibility:hidden;width:900px;height:10px\"></div><div id=\"clear\" style=\"opacity:0;width:900px;height:10px\"></div>"
              "<div id=\"none\" style=\"display:none;width:900px;height:10px\"></div><div id=\"flat\" style=\"width:900px;height:0\"></div>");

    // The result text: the region's note after the size, What it shows last.
    design::View seen;
    seen.path = "design/home.html";
    seen.width = 400;
    seen.height = 300;
    seen.region_note = "No element matches .hero__machine. Looked at the whole frame.";
    seen.shows = {"div.hero__machine at 20,30 200×120", "h2 at 20,51 200×28 \"Gumball\""};
    CHECK(seen.text() == "design/home.html · 400×300\nNo element matches .hero__machine. Looked at the whole frame.\nConsole: none\nOverflow: none\nWhat it shows:\n  div.hero__machine at 20,30 200×120\n  h2 at 20,51 200×28 \"Gumball\"");

    if (browser::find().empty()) {
        std::cout << "  (no browser on this computer: the overflow, region and @import checks were not run)\n";
        return;
    }
    const design::View whole = design::view(workspace, "design/home.html", "", "", box.base / "home.png");
    // The dot is cut off by its section's overflow:hidden; the hidden, see-through, removed and empty boxes never count.
    CHECK(whole.overflow.empty());
    CHECK(whole.text().find("Overflow: none") != std::string::npos);
    // @import from tokens.css loaded: the section has base.css's background. Nothing is blocked, the frame's own origin least of all.
    CHECK(std::any_of(whole.shows.begin(), whole.shows.end(), [](const std::string& line) { return starts_with(line, "section.hero at 0,") && line.find("on rgb(1, 2, 3)") != std::string::npos; }));
    CHECK(whole.blocked.empty() && whole.text().find("Blocked:") == std::string::npos && whole.text().find("127.0.0.1") == std::string::npos);
    // The decoration is listed with its visible box and marked.
    CHECK(std::any_of(whole.shows.begin(), whole.shows.end(), [](const std::string& line) { return starts_with(line, "div.dot at 360,50 40×80") && ends_with(line, "(decoration)"); }));
    CHECK(!whole.shows.empty() && starts_with(whole.shows[0], "Page background "));

    // Something that really shows past the edge is still reported.
    box.write("design/wide.html", "<!doctype html><meta name=\"mason:frame\" content=\"400x300\"><style>body{margin:0}</style><div id=\"wide\" style=\"width:520px;height:20px\"></div>");
    const design::View wide = design::view(workspace, "design/wide.html", "", "", {});
    CHECK(wide.overflow == std::vector<std::string>{"#wide is 120px wider than the frame"});

    // A region: the picture is that element's box, and What it shows starts with it and lists only what is inside.
    const fs::path cut = box.base / "machine.png";
    const design::View region = design::view(workspace, "design/home.html", "", ".hero__machine", cut);
    CHECK(design::png_size(read_file(cut)) == std::make_pair(200, 120));
    CHECK(!region.shows.empty() && region.shows[0] == "div.hero__machine at 20,70 200×120 \"Gumball Buy\" on rgb(255, 255, 255)");
    CHECK(std::any_of(region.shows.begin(), region.shows.end(), [](const std::string& line) { return starts_with(line, "h2 at "); }));
    CHECK(std::none_of(region.shows.begin(), region.shows.end(), [](const std::string& line) { return line.find("Outside") != std::string::npos || starts_with(line, "div.dot"); }));
    CHECK(region.region_note.empty());
    // A region that matches nothing says so, and the whole frame is looked at.
    const design::View missing = design::view(workspace, "design/home.html", "", ".nothing-here", {});
    CHECK(missing.region_note == "No element matches .nothing-here. Looked at the whole frame.");
    CHECK(missing.text().find("\nNo element matches .nothing-here. Looked at the whole frame.\n") != std::string::npos);
    CHECK(!missing.shows.empty() && starts_with(missing.shows[0], "Page background "));
}

// 6. Starting a design: the skill asks first, Start a design fills the message box, /design new.
static void test_run_fixes_start_design() {
    const std::string skill = builtin_skills::context({"design"});
    const std::string ask_first =
        "When the request is a new design and does not already say who it is for, how it should feel, and which pages or screens to draw, ask first: one short message with two or "
        "three questions, each with offered answers (use the ask tool). For example: who it is for; the look (offer three directions in a few words each, such as \"bright and "
        "playful\", \"clean and calm\", \"bold and editorial\"); which pages or screens. If the user says to just go, or the request already answers these, start drawing. Draw the "
        "first frame early so the user sees it in the Design tab.";
    const size_t asked = skill.find(ask_first), rest = skill.find("Design work in this project lives in design/.");
    CHECK(asked != std::string::npos && rest != std::string::npos && asked < rest);

    // Start a design: "Design " with the placeholder after it, and a request marked as design work.
    CHECK(std::string(design::kStartLabel) == "Start a design" && std::string(design::kMakeSystemLabel) == "Make a design system");
    CHECK(std::string(design::kStartDraft) == "Design " && std::string(design::kStartPlaceholder) == "a page, a screen, an app or a logo");
    CHECK(design::start_placeholder_shows("Design ") && !design::start_placeholder_shows("Design a") && !design::start_placeholder_shows(""));
    CHECK(design::about_design("Design a bubblegum machine website") && design::about_design("design an app for runners") && !design::about_design("Designer notes are in docs"));
    // The design skill and view_design are offered from the first step of such a request.
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    ScriptedModel model;
    model.replies = {say("Who is it for?")};
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, std::string(design::kStartDraft) + "a bubblegum machine website");
    // view_design is offered when there is a browser to render with.
    if (!browser::find().empty()) CHECK(!model.seen_tools.empty() && std::find(model.seen_tools[0].begin(), model.seen_tools[0].end(), "view_design") != model.seen_tools[0].end());
    bool skilled = false;
    for (const ChatMessage& message : model.seen[0]) skilled = skilled || message.content.find(ask_first) != std::string::npos;
    CHECK(skilled);

    // /design new and the help row.
    CHECK(std::string(design::kHelpRow) == "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html");
}
