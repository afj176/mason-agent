// docs/design/design-live.md (boards F–N): live side by side, checked frames, compare, select and adjust, a design
// system read from the code, versions, a guided start, drawing, links and Play. The spec's Checks list, one test a
// part. Included from tests.cpp, after its CHECK, Sandbox, ScriptedModel, call and say.

/// A model that streams a write_file call's arguments in pieces, as a server does, a pause between them.
struct StreamingModel : ScriptedModel {
    int pieces = 4;
    int pause_ms = 300;
    ModelReply stream(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, const StreamSink& sink, const CancelToken& cancel) override {
        ModelReply reply = complete(messages, tools, sink.text ? sink.text : std::function<void(const std::string&)>([](const std::string&) {}), cancel);
        for (size_t index = 0; index < reply.tool_calls.size(); index++) {
            const ToolCall& made = reply.tool_calls[index];
            if (sink.tool_call_started) sink.tool_call_started(index, made.name);
            if (!sink.tool_partial) continue;
            for (int piece = 1; piece <= pieces; piece++) {
                const size_t upto = made.arguments.size() * static_cast<size_t>(piece) / static_cast<size_t>(pieces);
                sink.tool_partial(index, made.name, made.arguments.substr(0, upto));
                if (piece < pieces) usleep(static_cast<useconds_t>(pause_ms) * 1000);
            }
        }
        return reply;
    }
};

/// A frame of `lines` lines, its size in the mason:frame meta.
static std::string live_frame(int lines) {
    std::string text = "<!doctype html>\n<meta name=\"mason:frame\" content=\"1440x900\">\n<style>body{margin:0}</style>\n";
    for (int i = 3; i < lines; i++) text += "<p class=\"row\">Row " + std::to_string(i) + "</p>\n";
    return text;
}

// 0. Live: the tab opens on the first streamed bytes in a project with no design/; the frame redraws as it grows;
// once per request; the thread's row and its thumbnail.
static void test_design_live_side_by_side() {
    // The words.
    CHECK(design::drawing_label("home.html", 212) == "Drawing home.html · 212 lines");
    CHECK(design::drew_label("home.html") == "Drew home.html");
    CHECK(design::see_it_live("home.html") == "See it live: /design open home.html");
    CHECK(design::live_tab_label(3, true) == "Design ● 3" && design::live_tab_label(3, false) == "Design 3");
    CHECK(design::tab_label(3) == "Design 3");
    CHECK(live::tool_label("write_file", "design/home.html", 212, true) == "Drawing home.html · 212 lines");
    CHECK(live::tool_label("write_file", "design/home.html", 212, false) == "Drew home.html");
    CHECK(live::tool_label("write_file", "big.js", 412) == "Writing big.js · 412 lines");  // not a frame: as before
    // The thread's row: a 96×60 thumbnail, redrawn at most every 250 ms, and the hint.
    CHECK(design::kThumbWidth == 96 && design::kThumbHeight == 60 && design::kRedrawMs == 250);
    CHECK(std::string(design::kFocusInDesign) == "Click to focus it in Design");
    // Narrower than 1200 px, the panel takes half the window.
    CHECK(design::live_panel_width(1000, 420) == 500 && design::live_panel_width(1600, 420) == 420);
    // The part written so far is cut at its last whole tag.
    CHECK(design::partial_frame("<h1>Hi</h1><p cla") == "<h1>Hi</h1>" && design::partial_frame("<h1") == "");
    CHECK(design::count_lines("a\nb\nc") == 3 && design::count_lines("a\nb\n") == 2 && design::count_lines("") == 0);
    // While only the head and styles have streamed, the frame says so instead of showing a blank page.
    CHECK(design::writing_styles_label(34) == "Writing the styles · 34 lines");
    CHECK(design::nothing_visible_yet("<!doctype html>\n<html><head><meta charset=\"utf-8\"><title>Shop</title><style>body{margin:0}\n.hero{color:red}"));
    CHECK(design::nothing_visible_yet("<!doctype html><html><head><style>a{}</style></head><body>"));
    CHECK(!design::nothing_visible_yet("<html><head><style>a{}</style></head><body><header>"));
    CHECK(!design::nothing_visible_yet("<html><body>Hello"));
    CHECK(!design::nothing_visible_yet("<svg viewBox=\"0 0 10 10\"><rect/>"));
    CHECK(design::nothing_visible_yet(design::partial_frame(live_frame(200).substr(0, 90))));
    const design::Frame early = design::drawing_frame("design/home.html", "<meta name=\"mason:frame\" content=\"390x844\"><h1>");
    CHECK(early.width == 390 && early.height == 844 && early.name() == "home.html");

    // Once per request: it opens on the first frame, not again in that request, and not after the user closed it.
    design::LiveOpen rule;
    CHECK(rule.should_open("r1", false));
    CHECK(!rule.should_open("r1", false));
    rule.closed("r1");
    CHECK(!rule.should_open("r1", false));
    CHECK(rule.should_open("r2", false));  // the next request opens it again, even after the user closed it
    CHECK(!rule.should_open("r3", true) && rule.opened_for() == "r3");  // already showing Design: nothing to open

    // A brand-new project with no design/: a stand-in model streams home.html in four pieces.
    Sandbox box;
    const Workspace workspace(box.project.string());
    CHECK(!fs::exists(box.project / "design"));
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    design::DesignState state(workspace.root(), box.home, true);
    design::LiveOpen open;
    std::mutex lock;
    bool opened = false, on_disk_when_opened = true;
    std::vector<size_t> shown;  // the lines shown each time the frame redrew while it streamed
    state.listen([&](const std::vector<std::string>& paths) {
        if (std::find(paths.begin(), paths.end(), "design/home.html") == paths.end()) return;
        const auto drawing = state.drawing();
        const auto found = drawing.find("design/home.html");
        if (found == drawing.end() || found->second.empty()) return;
        std::lock_guard<std::mutex> guard(lock);
        if (open.should_open("turn-1", false)) {
            opened = true;
            on_disk_when_opened = fs::exists(box.project / "design" / "home.html");
        }
        shown.push_back(design::count_lines(design::partial_frame(found->second)));
    });
    const std::string content = live_frame(212);
    {
        StreamingModel model;
        // The path first, as models write it (json's dump would sort content before path).
        ModelReply write;
        write.tool_calls.push_back({"call_live", "write_file", "{\"path\": \"design/home.html\", \"content\": " + json(content).dump() + "}"});
        model.replies = {write, say("Drew it."), say("Looked at it.")};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Design a page: a home page for a bakery");
    }
    {
        std::lock_guard<std::mutex> guard(lock);
        CHECK(opened && !on_disk_when_opened);  // opened on the first streamed bytes, before the file existed
        CHECK(shown.size() >= 3);               // it redrew as it grew, at most every 250 ms
        if (shown.size() < 3) {
            std::cout << "  shown:";
            for (size_t lines : shown) std::cout << " " << lines;
            std::cout << "\n";
        }
        CHECK(std::is_sorted(shown.begin(), shown.end()) && !shown.empty() && shown.back() > shown.front());
    }
    CHECK(state.drawing().empty());
    CHECK(box.read("design/home.html") == content);
    const auto now = state.now();
    CHECK(now->exists && now->find("home.html") && now->find("home.html")->width == 1440);
    // The watcher started for the new folder: a change made outside Mason reaches the state too.
    box.write("design/about.html", "<meta name=\"mason:frame\" content=\"390x844\"><h1>About</h1>");
    bool seen = false;
    for (int waited = 0; waited < 3000 && !seen; waited += 50) {
        usleep(50 * 1000);
        seen = state.now()->find("about.html") != nullptr;
    }
    CHECK(seen);
}

// 1. Check: the host's extra step and its once rule; the verdict is recorded; the caption states.
static void test_design_live_check() {
    CHECK(design::look_step({"home.html", "shop.html"}) ==
          "Look at the frames you changed before you finish: home.html, shop.html. Use view_design, compare each with the request and design/DESIGN.md, and fix what does not match.");
    design::LookRule rule;
    rule.wrote("design/home.html");
    rule.wrote("design/shop.html");
    rule.viewed("design/shop.html");
    CHECK(rule.step() == std::optional<std::string>(design::look_step({"home.html"})));
    CHECK(!rule.step());  // at most once per frame per request
    rule.wrote("design/shop.html");  // written again after it was viewed
    CHECK(rule.step() == std::optional<std::string>(design::look_step({"shop.html"})));
    rule.viewed("design/shop.html");
    rule.wrote("design/shop.html");
    CHECK(rule.step() == std::optional<std::string>(design::look_step({"shop.html"})));
    rule.viewed("design/shop.html");
    rule.wrote("design/shop.html");
    CHECK(!rule.step());
    rule.reset();
    CHECK(!rule.step());

    // The captions.
    CHECK(design::check_state(nullptr).empty());
    design::FrameCheck record;
    CHECK(design::check_state(&record) == "Not checked");
    record.viewed = true;
    CHECK(design::check_state(&record) == "✓ Checked");
    record.overflow = {"#wide is 120px wider than the frame"};
    record.verdict_issues = design::verdict_issues("- The price wraps\n2. Footer overlaps the card");
    CHECK(record.verdict_issues == (std::vector<std::string>{"The price wraps", "Footer overlaps the card"}));
    CHECK(design::check_state(&record) == "3 issues");
    CHECK(design::issues_title(record, "pricing.html") == "3 issues · pricing.html");
    record.looked_at = "3:44 PM";
    CHECK(design::issues_line(record) == "From Mason's last look, 3:44 PM");
    CHECK(design::verdict_issues("Checking card 1 text color fixed\n- Checking hero, ticker, and product grid\nNo issues found.").empty());
    CHECK(design::verdict_issues("Checking layout\n- Checking nav: still broken\n2. Footer overlaps") ==
          (std::vector<std::string>{"Checking nav: still broken", "Footer overlaps"}));
    CHECK(design::verdict_issues("ok").empty() && design::verdict_issues("OK.").empty());

    // The state records each write and each look; log lines are not issues.
    Sandbox box;
    const Workspace workspace(box.project.string());
    design::DesignState state(workspace.root(), box.home, false);
    design::announce_wrote(workspace.root(), "design/home.html");
    CHECK(design::check_state(&state.checks().at("design/home.html")) == "Not checked");
    design::View seen;
    seen.path = "design/home.html";
    seen.console = {"log: ready", "TypeError: x is undefined"};
    design::announce_looked(workspace.root(), seen, "- The hero is too tall");
    const design::FrameCheck looked = state.checks().at("design/home.html");
    CHECK(looked.viewed && looked.verdict == "- The hero is too tall" && looked.console == std::vector<std::string>{"TypeError: x is undefined"});
    CHECK(design::check_state(&looked) == "2 issues" && !looked.looked_at.empty());
    design::announce_looked(workspace.root(), design::View{"design/home.html"}, "ok");
    CHECK(design::check_state(&state.checks().at("design/home.html")) == "✓ Checked");

    // The run: a frame written and not viewed gets one more step with those words, once; the write is recorded.
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    ScriptedModel model;
    model.replies = {call("write_file", {{"path", "design/shop.html"}, {"content", "<h1>Shop</h1>"}}), say("Drew it."), say("Looked; it is fine.")};
    Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Design a shop page");
    CHECK(model.seen.size() == 3);
    CHECK(model.seen.size() == 3 && model.seen[2].back().role == "user" && model.seen[2].back().content.find(design::look_step({"shop.html"})) != std::string::npos);
    CHECK(session.turns.back().answer.find("Looked") != std::string::npos);
    CHECK(state.checks().count("design/shop.html") && state.checks().at("design/shop.html").writes == 1);
    // The skill asks for the verdict and for real links.
    const std::string skill = builtin_skills::context({"design"});
    CHECK(skill.find("give view_design your verdict") != std::string::npos && skill.find("<a href=\\\"shop.html\\\">") == std::string::npos &&
          skill.find("<a href=\"shop.html\">") != std::string::npos);
    if (browser::find().empty()) {
        std::cout << "  (no browser on this computer: view_design's verdict was not run through a real look)\n";
        return;
    }
    ScriptedModel looking;
    looking.replies = {call("view_design", {{"path", "design/shop.html"}, {"verdict", "ok"}}), say("Fine.")};
    Agent(store, looking, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Check the shop page");
    // view_design takes the verdict (offered only with a browser).
    CHECK(!looking.seen_tool_bytes.empty() && looking.seen_tool_bytes[0].find("\"verdict\"") != std::string::npos);
    CHECK(state.checks().at("design/shop.html").viewed && state.checks().at("design/shop.html").verdict == "ok");
}

/// A white picture with a coloured block.
static design::Picture block_picture(int width, int height, int bx, int by, int bw, int bh, unsigned char r, unsigned char g, unsigned char b) {
    design::Picture picture;
    picture.width = width;
    picture.height = height;
    picture.rgba.assign(static_cast<size_t>(width) * static_cast<size_t>(height) * 4, static_cast<char>(255));
    for (int y = by; y < by + bh; y++) {
        for (int x = bx; x < bx + bw; x++) {
            const size_t at = (static_cast<size_t>(y) * static_cast<size_t>(width) + static_cast<size_t>(x)) * 4;
            picture.rgba[at] = static_cast<char>(r);
            picture.rgba[at + 1] = static_cast<char>(g);
            picture.rgba[at + 2] = static_cast<char>(b);
        }
    }
    return picture;
}

// 2. Compare: the region difference on two known pictures; the list words; the empty state.
static void test_design_live_compare() {
    const design::Picture frame = block_picture(128, 96, 32, 16, 32, 16, 0x3b, 0x5b, 0xdb);
    const design::Picture built = block_picture(128, 96, 32, 16, 32, 16, 0x6d, 0x5c, 0xe7);
    // A PNG round trip keeps every pixel.
    const std::optional<design::Picture> again = design::decode_png(design::encode_png(frame));
    CHECK(again && again->width == 128 && again->height == 96 && again->rgba == frame.rgba);
    CHECK(design::diff_regions(frame, frame).empty());
    const std::vector<design::Region> regions = design::diff_regions(frame, built);
    CHECK(regions.size() == 1 && regions[0].x == 32 && regions[0].y == 16 && regions[0].width == 32 && regions[0].height == 16);
    // Two separate changes are two regions, the larger first.
    design::Picture two = built;
    for (int y = 64; y < 96; y++) {
        for (int x = 96; x < 128; x++) two.rgba[(static_cast<size_t>(y) * 128 + static_cast<size_t>(x)) * 4] = 0;
    }
    const std::vector<design::Region> both = design::diff_regions(frame, two);
    CHECK(both.size() == 2 && both[0].width * both[0].height >= both[1].width * both[1].height);
    const design::Picture tinted = design::difference_picture(frame, built, regions);
    CHECK(tinted.width == 128 && tinted.height == 96);

    // Each region named by the frame's element there and the kind of difference.
    const json frame_elements = json::array({{{"selector", "a.cta"}, {"text", "Buy"}, {"x", 32}, {"y", 16}, {"width", 32}, {"height", 16}, {"background", "rgb(59, 91, 219)"}, {"color", "rgb(255, 255, 255)"}},
                                             {{"selector", "footer"}, {"text", ""}, {"x", 0}, {"y", 64}, {"width", 128}, {"height", 32}}});
    const json built_elements = json::array({{{"selector", "a.cta"}, {"text", "Buy"}, {"x", 32}, {"y", 16}, {"width", 32}, {"height", 16}, {"background", "rgb(109, 92, 231)"}, {"color", "#fff"}}});
    std::vector<design::Difference> list = design::differences(regions, design::elements_of(frame_elements), design::elements_of(built_elements));
    CHECK(list.size() == 1 && list[0].kind == "colour" && list[0].detail == "#3b5bdb in the frame, #6d5ce7 built" && list[0].selector == "a.cta");
    json lower = built_elements;
    lower[0]["y"] = 34;
    list = design::differences(regions, design::elements_of(frame_elements), design::elements_of(lower));
    CHECK(list.size() == 1 && list[0].kind == "position" && list[0].detail == "18px lower than the frame");
    json narrower = built_elements;
    narrower[0]["width"] = 24;
    list = design::differences(regions, design::elements_of(frame_elements), design::elements_of(narrower));
    CHECK(list.size() == 1 && list[0].kind == "size" && list[0].detail == "32 wide in the frame, 24 built");
    list = design::differences(both, design::elements_of(frame_elements), design::elements_of(built_elements));
    CHECK(list.size() == 2 && list[0].selector == "a.cta" && list[1].selector == "footer" && list[1].kind == "missing" && list[1].detail == "Not on the built page");
    CHECK(design::hex_colour("rgba(0, 0, 0, 0)") == "transparent" && design::hex_colour("#ABC") == "#aabbcc");

    // The words.
    design::Comparison shown;
    shown.frame = "design/home.html";
    shown.page = "http://127.0.0.1:5173/index.html";
    shown.list = list;
    CHECK(shown.header() == "Compare · home.html with /index.html");
    CHECK(shown.line() == "Compared home.html with /index.html · 2 differences");
    CHECK(shown.text() == "Compared home.html with /index.html · 2 differences\n1. a.cta \"Buy\": colour · #3b5bdb in the frame, #6d5ce7 built\n2. footer: missing · Not on the built page");
    CHECK(design::fix_request(shown).find("1. a.cta \"Buy\": colour · #3b5bdb in the frame, #6d5ce7 built") != std::string::npos);
    CHECK(std::string(design::kFixDifferences) == "Fix the differences" && std::string(design::kLooksRight) == "Looks right");
    CHECK(std::string(design::kCompareEmpty) == "Mason could not open the built page. Set it in Preview, then Compare again.");
    CHECK(design::build_frame(design::build_request("design/home.html")) == "design/home.html" && design::build_frame("Make it blue").empty());

    // The built page: the page whose path matches the frame's name, or the launch file's address.
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/home.html", "<meta name=\"mason:frame\" content=\"400x300\"><h1>Home</h1>");
    box.write("design/shop.html", "<meta name=\"mason:frame\" content=\"400x300\"><h1>Shop</h1>");
    box.write("web/index.html", "<h1>Home</h1>");
    box.write("index.html", "<h1>Home</h1>");
    const design::Snapshot snapshot = design::read(workspace.root());
    CHECK(design::built_page(workspace, *snapshot.find("home.html"), "", "") == "index.html");
    CHECK(design::built_page(workspace, *snapshot.find("shop.html"), "", "").empty());
    CHECK(design::built_page(workspace, *snapshot.find("home.html"), "/web/index.html", "") == "web/index.html");
    CHECK(design::launch_address(workspace.root()).empty());
    box.write(".claude/launch.json", "{\"version\":\"0.0.1\",\"configurations\":[{\"name\":\"web\",\"runtimeExecutable\":\"npm\",\"port\":5173}]}");
    CHECK(design::launch_address(workspace.root()) == "http://127.0.0.1:5173");
    box.write(".mason/launch.json", "{\"configurations\":[{\"name\":\"web\",\"url\":\"http://localhost:8080/app\"}]}");
    CHECK(design::launch_address(workspace.root()) == "http://localhost:8080");
    CHECK(design::built_page(workspace, *snapshot.find("home.html"), "", design::launch_address(workspace.root())) == "http://localhost:8080/index.html");

    // The empty state: no page to open.
    const design::Comparison none = design::compare(workspace, "design/shop.html", "", box.base / "compare");
    CHECK(none.error == design::kCompareEmpty && none.text() == design::kCompareEmpty && none.header() == "Compare · shop.html with /");
    // The state holds the open comparison, and one change event says so.
    design::DesignState state(workspace.root(), box.home, false);
    int heard = 0;
    state.listen([&](const std::vector<std::string>&) { heard++; });
    state.set_comparison(shown);
    CHECK(state.comparison() && state.comparison()->list.size() == 2 && heard == 1);
    state.set_comparison(std::nullopt);
    CHECK(!state.comparison());
    // Capture seeds (screen captures only): checks, a comparison and a proposal from one file.
    box.write("seed/seed.json", R"({"checks": {"design/home.html": "ok", "design/shop.html": "- The price wraps\n- The footer overlaps", "design/about.html": ""},
        "comparison": {"frame": "design/home.html", "page": "/index.html", "frame_png": "frame.png", "width": 400, "height": 300,
                       "list": [{"selector": "a.cta", "text": "Buy", "kind": "colour", "detail": "#3b5bdb in the frame, #6d5ce7 built", "x": 1, "y": 2, "width": 3, "height": 4}]},
        "proposal": {"sources": "From src/styles.css", "items": [{"kind": "colour", "name": "Brand", "token": "--color-brand", "value": "#3b5bdb", "detail": "2 uses"}]}})");
    design::seed_capture(state, box.project / "seed" / "seed.json");
    CHECK(design::check_state(&state.checks().at("design/home.html")) == "✓ Checked");
    CHECK(design::check_state(&state.checks().at("design/shop.html")) == "2 issues");
    CHECK(design::check_state(&state.checks().at("design/about.html")) == "Not checked");
    CHECK(state.comparison() && state.comparison()->list.size() == 1 && state.comparison()->frame_png == box.project / "seed" / "frame.png");
    CHECK(state.proposal().size() == 1 && fs::exists(box.project / ".mason/design-proposal/tokens.css"));
    state.set_comparison(std::nullopt);
    if (browser::find().empty()) {
        std::cout << "  (no browser on this computer: the rendered comparison was not run)\n";
        return;
    }
    // Rendered for real: the frame against a built page with a different button colour and a missing footer.
    box.write("design/card.html", "<meta name=\"mason:frame\" content=\"400x300\"><style>body{margin:0}.cta{display:block;position:absolute;left:40px;top:40px;width:120px;height:40px;background:#3b5bdb;color:#fff}"
                                  "footer{position:absolute;left:0;top:240px;width:400px;height:60px;background:#222}</style><a class=\"cta\">Buy</a><footer>Footer</footer>");
    box.write("card.html", "<style>body{margin:0}.cta{display:block;position:absolute;left:40px;top:40px;width:120px;height:40px;background:#6d5ce7;color:#fff}</style><a class=\"cta\">Buy</a>");
    const design::Comparison real = design::compare(workspace, "design/card.html", "card.html", box.base / "compare");
    CHECK(real.error.empty() && fs::exists(real.difference_png) && fs::exists(real.built_png));
    CHECK(std::any_of(real.list.begin(), real.list.end(), [](const design::Difference& item) { return item.selector == "a.cta" && item.kind == "colour"; }));
    CHECK(std::any_of(real.list.begin(), real.list.end(), [](const design::Difference& item) { return item.kind == "missing"; }));
    const design::Comparison gone = design::compare(workspace, "design/card.html", "nope.html", box.base / "compare");
    CHECK(gone.error == design::kCompareEmpty);
}

// 3. Select: a pending adjustment, before/after, and the Send text with old → new; Apply myself as a user change.
static void test_design_live_select() {
    CHECK(design::properties().size() == 19 && std::string(design::properties()[0].group) == "Text" && std::string(design::properties().back().label) == "Justify");
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/tokens.css", ":root{--color-accent:#3b5bdb;--space-2:8px}");
    box.write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\"><link rel=\"stylesheet\" href=\"tokens.css\"><h1 id=\"title\">Hello</h1>\n"
                                  "<a class=\"cta\" href=\"#\">Buy now</a>\n<p class=\"note\" style=\"color: red\">Fine print</p>");
    design::DesignState state(workspace.root(), box.home, false);
    const auto offered = design::tokens_for("color", state.now()->tokens);
    CHECK(offered.size() == 1 && offered[0].name == "--color-accent");
    CHECK(design::tokens_for("padding", state.now()->tokens).size() == 1);

    // Pending: shown live, nothing written.
    state.adjust({"design/home.html", "a.cta", "Buy now", "font-size", "16px", "18px"});
    state.adjust({"design/home.html", "a.cta", "Buy now", "font-size", "16px", "20px"});  // the same property again: one adjustment
    CHECK(state.adjustments().size() == 1 && state.adjustments()[0].after == "20px");
    CHECK(design::adjustments_bar(state.adjustments()) == "1 adjustment · home.html");
    state.adjust({"design/home.html", "a.cta", "Buy now", "background-color", "rgb(0, 0, 0)", "var(--color-accent)"});
    state.adjust({"design/home.html", "#title", "Hello", "margin", "0px", "24px"});
    CHECK(design::adjustments_bar(state.adjustments()) == "3 adjustments · home.html");
    CHECK(box.read("design/home.html").find("font-size") == std::string::npos);
    // They are the session's own: another session in the project has none, and they are back when it returns.
    state.set_session("other");
    CHECK(state.adjustments().empty());
    state.add_mark("design/home.html", design::Mark{"box", {{0, 0}, {10, 10}}});
    state.set_session("");
    CHECK(state.adjustments().size() == 3 && state.marks().empty());
    state.clear_marks(std::string("other"));
    state.set_session("other");
    CHECK(state.marks().empty());
    state.set_session("");
    // Before/After.
    state.show_before(true);
    CHECK(state.showing_before());
    state.show_before(false);
    // Undo takes the last one off; back to its first value, it is gone.
    state.undo_adjustment();
    CHECK(state.adjustments().size() == 2);
    // Send to Mason: each element and each property old → new.
    const std::string request = design::adjustments_request(state.adjustments());
    CHECK(starts_with(request, "Make these adjustments in design/home.html in the source, using the design system's tokens where they exist."));
    CHECK(request.find("\n- a.cta \"Buy now\": font-size 16px → 20px; background-color rgb(0, 0, 0) → var(--color-accent)") != std::string::npos);

    // Apply myself: inline styles in the frame, a user change (Changes, Undo, the model told, a version).
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    std::vector<design::Adjustment> list = state.adjustments();
    list.push_back({"design/home.html", "#title", "Hello", "margin", "0px", "24px"});
    list.push_back({"design/home.html", ".note", "Fine print", "color", "red", "#333"});
    list.push_back({"design/home.html", "", "", "--color-accent", "#3b5bdb", "#6d5ce7"});
    list.push_back({"design/home.html", "span.nowhere", "", "color", "red", "blue"});
    const design::Applied applied = design::apply_adjustments(workspace, session, list);
    CHECK(applied.written.size() == 5 && applied.skipped == std::vector<std::string>{"span.nowhere color"});
    const std::string after = box.read("design/home.html");
    CHECK(after.find("<a class=\"cta\" href=\"#\" style=\"font-size: 20px; background-color: var(--color-accent)\">Buy now</a>") != std::string::npos);
    CHECK(after.find("<h1 id=\"title\" style=\"margin: 24px\">") != std::string::npos);
    CHECK(after.find("style=\"color: #333\"") != std::string::npos);  // an existing style keeps one declaration a property
    CHECK(box.read("design/tokens.css").find("--color-accent:#6d5ce7") != std::string::npos);
    CHECK(!session.turns.empty() && std::any_of(session.turns.back().changes.begin(), session.turns.back().changes.end(), [](const FileChange& change) { return change.path == "design/home.html"; }));
    CHECK(session.pending_note.find("You adjusted home.html a.cta: font-size 16px → 20px") != std::string::npos);
    const std::vector<design::Version> saved = design::versions(workspace.root(), "design/home.html");
    CHECK(!saved.empty() && saved[0].who == "you" && saved[0].request == "Adjustments");

    // Finding an element: by id, by its words once, by a class once.
    const std::string html = "<div class=\"a\"><p>One</p><p class=\"b\">Two</p></div><span id=\"x\">Three</span>";
    const auto by_id = design::find_element(html, "#x", "");
    CHECK(by_id && html.substr(by_id->first, by_id->second - by_id->first) == "<span id=\"x\">");
    const auto by_text = design::find_element(html, "div.a > p:nth-of-type(1)", "One");
    CHECK(by_text && html.substr(by_text->first, by_text->second - by_text->first) == "<p>");
    const auto by_class = design::find_element(html, "p.b", "");
    CHECK(by_class && html.substr(by_class->first, by_class->second - by_class->first) == "<p class=\"b\">");
    CHECK(design::with_style("<img src=\"a.png\"/>", "width", "10px") == "<img src=\"a.png\" style=\"width: 10px\"/>");
}

// 4. System: keep/drop writes only the kept items; off-system detection.
static void test_design_live_system() {
    CHECK(std::string(design::kReadFromProject) == "Read it from this project");
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("src/styles.css", ":root{--color-brand:#3b5bdb;--color-ink:#111111;--font-body:Inter, sans-serif}\n"
                                ".card{padding:8px 16px;margin:24px;border-radius:8px;box-shadow:0 1px 2px rgba(0,0,0,.1);color:var(--color-brand)}\n"
                                ".btn{background:var(--color-brand);border-radius:8px;gap:8px}\n.promo{color:#ff4d9d}\nh1{font-family:\"Fraunces\", serif;font-size:40px}\n");
    box.write("src/components/Button.tsx", "export function Button(){return <button className=\"btn\"/>}");
    box.write("public/logo.svg", "<svg/>");
    CHECK(design::has_code(workspace.root()));
    std::string sources;
    std::vector<design::Proposal> items = design::read_system_from(workspace.root(), &sources);
    const auto find = [&](const std::string& token) {
        return std::find_if(items.begin(), items.end(), [&](const design::Proposal& item) { return item.token == token; });
    };
    CHECK(find("--color-brand") != items.end() && find("--color-brand")->value == "#3b5bdb" && find("--color-brand")->detail == "2 uses" && find("--color-brand")->name == "Brand");
    CHECK(find("--color-ink") != items.end());
    CHECK(std::any_of(items.begin(), items.end(), [](const design::Proposal& item) { return item.kind == "colour" && item.value == "#ff4d9d" && item.detail == "1 use, only in styles.css"; }));
    CHECK(find("--font-body") != items.end() && find("--font-body")->value == "Inter");
    CHECK(find("--font-display") != items.end() && find("--font-display")->value == "Fraunces");
    CHECK(find("--space") != items.end() && find("--radius") != items.end() && find("--radius")->value == "8" && find("--shadow-card") != items.end());
    CHECK(std::any_of(items.begin(), items.end(), [](const design::Proposal& item) { return item.kind == "component" && item.name == "Button"; }));
    CHECK(std::any_of(items.begin(), items.end(), [](const design::Proposal& item) { return item.kind == "logo" && item.value == "public/logo.svg"; }));
    CHECK(sources.find("src/styles.css") != std::string::npos && sources.find("1 component") != std::string::npos && sources.find("public/logo.svg") != std::string::npos);

    // Review in the state: Keep / Drop; only kept items are written.
    design::DesignState state(workspace.root(), box.home, false);
    state.set_proposal(items, sources);
    const size_t ink = static_cast<size_t>(find("--color-ink") - items.begin());
    state.keep_item(ink, false);
    CHECK(design::kept_line(state.proposal()) == std::to_string(items.size() - 1) + " of " + std::to_string(items.size()) + " kept");
    CHECK(std::string(design::kSystemToReview) == "Design system to review" && std::string(design::kOpenReview) == "Open review");
    // The proposal waits in .mason/design-proposal/, every item as proposed; Done removes it.
    design::save_proposal(workspace.root(), items, "Shop");
    CHECK(box.read(".mason/design-proposal/tokens.css").find("--color-ink") != std::string::npos && fs::exists(box.project / ".mason/design-proposal/DESIGN.md"));
    // A restart (app or CLI opening the project) shows the same review: items, Keep/Drop choices and sources.
    design::save_proposal(workspace.root(), state.proposal(), "Shop", sources);
    {
        design::DesignState reopened(workspace.root(), box.home, false);
        CHECK(reopened.proposal().size() == items.size());
        CHECK(design::kept_line(reopened.proposal()) == std::to_string(items.size() - 1) + " of " + std::to_string(items.size()) + " kept");
        CHECK(reopened.proposal_sources() == sources);
        reopened.keep_item(ink, true);
    }
    {
        design::DesignState again(workspace.root(), box.home, false);
        CHECK(design::kept_line(again.proposal()) == std::to_string(items.size()) + " of " + std::to_string(items.size()) + " kept");
    }
    // Only DESIGN.md and tokens.css (another platform's proposal): the tokens come back as items.
    fs::remove(box.project / ".mason/design-proposal/proposal.json");
    {
        design::DesignState other(workspace.root(), box.home, false);
        const std::vector<design::Proposal> back = other.proposal();
        const auto ink_back = std::find_if(back.begin(), back.end(), [](const design::Proposal& item) { return item.token == "--color-ink"; });
        CHECK(!back.empty() && ink_back != back.end() && ink_back->kind == "colour" && ink_back->kept);
    }
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    session.turns.emplace_back();
    session.turns.back().request = "Which colours are there?";
    const std::vector<std::string> written = design::write_system(workspace, session, state.proposal(), "Shop");
    CHECK(!fs::exists(box.project / ".mason/design-proposal"));
    CHECK(written == (std::vector<std::string>{"design/DESIGN.md", "design/tokens.css"}));
    const std::string tokens = box.read("design/tokens.css"), doc = box.read("design/DESIGN.md");
    CHECK(tokens.find("--color-brand: #3b5bdb;") != std::string::npos && tokens.find("--color-ink") == std::string::npos);
    CHECK(tokens.find("--radius-1: 8px;") != std::string::npos && tokens.find("--font-body: \"Inter\", sans-serif;") != std::string::npos);
    CHECK(starts_with(doc, "# Shop design system\n") && doc.find("--color-ink") == std::string::npos);
    for (const char* section : {"## Purpose", "## Colours", "## Type", "## Spacing", "## Components", "## Do and don't"}) CHECK(doc.find(section) != std::string::npos);
    CHECK(session.pending_note.find("You kept") != std::string::npos);
    CHECK(state.now()->system && state.now()->system->name == "Shop");
    // The thread has its card under the latest request.
    const std::optional<design::SystemCard> card = design::system_card(session.turns.back(), *state.now(), workspace.root());
    CHECK(session.turns.size() == 1 && card && card->headline == "Made the Shop design system");

    // Off-system: colours and fonts in a frame that the system does not have.
    const std::vector<design::Token> system = design::tokens_of(":root{--color-brand:#3b5bdb;--font-body:Inter, sans-serif}");
    const std::string frame = "<meta name=\"mason:frame\" content=\"1440x900\"><style>.a{color:#3b5bdb;font-family:Inter}.b{color:#ff4d9d}.c{background:#FF4D9D;font-family:'Comic Sans', cursive}</style>"
                              "<p style=\"color: var(--color-brand)\">#000000 in the words is not a colour</p>";
    const std::vector<std::string> found = design::off_system(frame, system);
    CHECK(found == (std::vector<std::string>{"#ff4d9d (2 elements)", "font Comic Sans"}));
    CHECK(design::off_system_line(found) == "Off-system: #ff4d9d (2 elements), font Comic Sans");
    CHECK(design::off_system_line({}).empty());
    // Default black text and transparent backgrounds are not choices; with no system nothing is off it.
    CHECK(design::off_system("<style>p{color:#000;background:transparent}</style>", system).empty());
    CHECK(design::off_system(frame, {}).empty());
    CHECK(design::off_system("<style>p{color:#000000;background:rgba(0,0,0,0);font-family:system-ui, sans-serif}</style>", system).empty());
    // Plain white is a choice: it is off a system that does not have it.
    CHECK(design::off_system("<style>.card{background:#fff}.page{background:#FFFFFF}</style>", system) == std::vector<std::string>{"#ffffff (2 elements)"});
    // A check counts them as issues.
    design::FrameCheck record;
    record.viewed = true;
    record.off_system = found;
    CHECK(design::check_state(&record) == "1 issue" && record.issues() == std::vector<std::string>{"Off-system: #ff4d9d (2 elements), font Comic Sans"});
    // view_design's words carry them.
    design::View seen;
    seen.path = "design/home.html";
    seen.width = 1440;
    seen.height = 900;
    seen.off_system = found;
    CHECK(seen.text().find("\nOff-system: #ff4d9d (2 elements), font Comic Sans") != std::string::npos);
}

// 5. Versions: saved on write, pruned to 50 except named ones, Restore as a user change.
static void test_design_live_versions() {
    CHECK(design::versions_folder("design/home.html") == ".mason/design-versions/design__home.html");
    CHECK(design::history_line(24) == "History · newest first · 24 versions");
    Sandbox box;
    const Workspace workspace(box.project.string());
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    // A run's finished write saves a version: Mason, the request title.
    {
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "design/home.html"}, {"content", "<h1>One</h1>"}}), say("Drew it."), say("Looked.")};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Design the home page");
    }
    std::vector<design::Version> list = design::versions(workspace.root(), "design/home.html");
    CHECK(list.size() == 1 && list[0].who == "mason" && list[0].request == "Design the home page" && !list[0].name);
    CHECK(std::regex_match(list[0].file, std::regex("^[0-9]{8}-[0-9]{6}-[0-9]{3}-mason\\.html$")));
    CHECK(std::regex_match(list[0].at, std::regex("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\\.[0-9]{3}Z$")));
    CHECK(starts_with(design::version_title(list[0]), "Mason · ") && ends_with(design::version_title(list[0]), " · Design the home page"));
    // The index is the shared format: an array of {file, at, who, request, name}.
    const json index = json::parse(box.read(".mason/design-versions/design__home.html/index.json"));
    CHECK(index.is_array() && index.size() == 1 && index[0].contains("file") && index[0].contains("at") && index[0]["who"] == "mason" && index[0]["request"] == "Design the home page" &&
          index[0]["name"].is_null());
    // The same content again is not a new version.
    CHECK(design::save_version(workspace.root(), "design/home.html", "<h1>One</h1>", "mason", "again").empty());
    // A user change (Edit text) saves one too.
    design::edit_text(workspace, session, "design/home.html", "One", "Uno");
    list = design::versions(workspace.root(), "design/home.html");
    CHECK(list.size() == 2 && list[0].who == "you" && list[0].request == "Edit text: \"Uno\"" && ends_with(list[0].file, "-you.html"));
    // Named versions are never pruned; the rest keep the 50 newest.
    design::name_version(workspace.root(), "design/home.html", list[1].file, "First draft");
    for (int i = 0; i < 60; i++) design::save_version(workspace.root(), "design/home.html", "<h1>" + std::to_string(i) + "</h1>", "mason", "step " + std::to_string(i));
    list = design::versions(workspace.root(), "design/home.html");
    CHECK(list.size() == 51 && list.back().name == std::optional<std::string>("First draft") && list.front().request == "step 59");
    size_t files = 0;
    for (const auto& entry : fs::directory_iterator(box.project / ".mason/design-versions/design__home.html")) files += entry.path().filename() != "index.json";
    CHECK(files == 51);
    CHECK_THROWS(design::version_text(workspace.root(), "design/home.html", "../../secret"));
    // A repository can bring its own list: what it names besides Mason's versions is neither opened nor deleted.
    {
        const fs::path outside = box.home / "outside";
        const std::string there = "20250101-000000-000-you.html", own = ".mason/design-versions/design__own.html/";
        fs::create_directories(outside / "years");
        write_file_atomic(outside / "years" / "thesis.txt", "the only copy");
        write_file_atomic(outside / "notes.txt", "mine");
        const std::string up = "../../../" + fs::relative(outside, box.project).string() + "/";
        std::vector<std::string> named = {up + "years", up + "notes.txt", (outside / "notes.txt").string(), up + there};
        for (int i = 0; i < 51; i++) named.push_back("x" + std::to_string(i) + ".html");
        named.push_back(there);
        json list_there = json::array();
        for (size_t i = 0; i < named.size(); i++) list_there.push_back({{"file", named[i]}, {"at", "2025-01-01T00:00:" + std::string(i < 10 ? "0" : "") + std::to_string(i) + ".000Z"}, {"who", "you"}, {"request", ""}, {"name", nullptr}});
        box.write(own + there, "theirs");
        box.write(own + "index.json", list_there.dump());
        std::vector<design::Version> brought = design::versions(workspace.root(), "design/own.html");
        CHECK(brought.size() == 1 && brought[0].file == there && design::version_text(workspace.root(), "design/own.html", there) == "theirs");
        CHECK_THROWS(design::version_text(workspace.root(), "design/own.html", "x0.html"));
        CHECK(!design::save_version(workspace.root(), "design/own.html", "new", "mason", "New").empty());
        CHECK(design::versions(workspace.root(), "design/own.html").size() == 2 && json::parse(box.read(own + "index.json")).size() == 2);
        CHECK(fs::exists(outside / "years" / "thesis.txt") && fs::exists(outside / "notes.txt"));
        // Where a link leads out of the project, nothing is read or written.
        fs::create_directory_symlink(outside, box.project / ".mason/design-versions/design__led.html");
        write_file_atomic(outside / "index.json", list_there.dump());
        write_file_atomic(outside / there, "a file of the user's");
        CHECK(design::save_version(workspace.root(), "design/led.html", "new", "mason", "New").empty() && design::versions(workspace.root(), "design/led.html").empty());
        CHECK_THROWS(design::version_text(workspace.root(), "design/led.html", there));
        CHECK(std::distance(fs::directory_iterator(outside), fs::directory_iterator()) == 4);
        // Neither is a single file that is such a link, nor a picture saved.
        fs::create_symlink(outside / "notes.txt", box.project / own / "20250102-000000-000-you.html");
        CHECK_THROWS(design::version_text(workspace.root(), "design/own.html", "20250102-000000-000-you.html"));
        fs::create_directory_symlink(outside, box.project / ".mason/out");
        const std::string picture = "```svg\n<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M0 0\"/></svg>\n```";
        CHECK_THROWS(design::save_reply_pictures(workspace, picture, 1));
        CHECK(design::save_reply_pictures(workspace, "No picture.", 1).empty());
        CHECK(std::distance(fs::directory_iterator(outside), fs::directory_iterator()) == 4);
        fs::remove(box.project / ".mason/out");
        fs::remove(box.project / ".mason/design-versions/design__led.html");
    }
    // Restore: written back as a user change, Undo and the model told, versioned.
    const size_t changes_before = session.turns.back().changes.size();
    design::restore_version(workspace, session, "design/home.html", list.back().file);
    CHECK(box.read("design/home.html") == "<h1>One</h1>");
    CHECK(session.turns.back().changes.size() >= changes_before && session.pending_note.find("You restored home.html to the version from ") != std::string::npos);
    list = design::versions(workspace.root(), "design/home.html");
    CHECK(list[0].who == "you" && starts_with(list[0].request, "Restored the version from "));
    // Keep this one saves the versions it replaced: the original, and each variant.
    box.write("design/home.v2.html", "<h1>Two</h1>");
    box.write("design/home.v3.html", "<h1>Three</h1>");
    design::keep_variant(workspace, session, "design/home.html", "design/home.v2.html");
    list = design::versions(workspace.root(), "design/home.html");
    CHECK(box.read("design/home.html") == "<h1>Two</h1>" && list[0].who == "you" && starts_with(list[0].request, "Kept "));
    CHECK(std::any_of(list.begin(), list.end(), [](const design::Version& item) { return item.request.find("Variant") != std::string::npos; }));
}

/// What is in a file that isn't UTF-8 text, or is too large to read, can't be kept for Undo. So nothing in the tab writes
/// over such a file or moves it.
static void test_design_live_unreadable() {
    const std::string page = "design/home.html", second = "design/home.v2.html", third = "design/home.v3.html", rules = "design/DESIGN.md", tokens = "design/tokens.css";
    for (const auto& [why, more] : std::vector<std::pair<std::string, std::string>>{{"is not UTF-8 text.", "\xFC"}, {"is larger than 2 MiB.", std::string(Workspace::kMaxFileBytes, ' ')}}) {
        // A project with a page, two variants of it and a design system, of which Mason can't read `unread`.
        struct Project {
            Sandbox box;
            Workspace workspace{box.project.string()};
            SessionStore store{box.home};
            Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
            std::map<std::string, std::string> files() const {
                std::map<std::string, std::string> all;
                for (const auto& entry : fs::recursive_directory_iterator(box.project)) {
                    if (entry.is_regular_file()) all[entry.path().string()] = read_file(entry.path());
                }
                return all;
            }
        };
        const auto make = [&](const std::string& unread) {
            auto made = std::make_unique<Project>();
            for (const auto& [path, text] : std::vector<std::pair<std::string, std::string>>{{page, "<style>:root { --gap: 8px; }</style><h1>Hi</h1>"}, {second, "<h1>Hi there</h1>"}, {third, "<h1>Hey</h1>"},
                                                                                             {rules, "# Shop design system\n"}, {tokens, ":root { --accent: #2563eb; }\n"}}) {
                made->box.write(path, path == unread ? text + more : text);
            }
            design::save_version(made->workspace.root(), page, "<h1>Old</h1>", "mason", "Draw it");
            return made;
        };
        using Act = std::function<void(const Workspace&, Session&)>;
        const auto refuses = [&](const std::string& name, const std::string& unread, const Act& act) {
            const std::unique_ptr<Project> project = make(unread);
            const std::map<std::string, std::string> files = project->files();
            const std::string recorded = to_json(project->session).dump();
            std::string said;
            try {
                act(project->workspace, project->session);
            } catch (const std::exception& error) {
                said = error.what();
            }
            const int before = failures;
            CHECK(said == unread + " " + why);
            CHECK(project->files() == files);
            CHECK(to_json(project->session).dump() == recorded);
            if (failures != before) std::cerr << "    " << name << ", " << unread << " " << why << " Said: " << said << "\n";
        };
        const design::Values accent = {{"--accent", "#112233"}};
        refuses("Restore", page, [&](const Workspace& workspace, Session& session) { design::restore_version(workspace, session, page, design::versions(workspace.root(), page)[0].file); });
        for (const std::string& unread : {page, second, third}) refuses("Keep this one", unread, [&](const Workspace& workspace, Session& session) { design::keep_variant(workspace, session, page, second); });
        for (const std::string& unread : {rules, tokens}) {
            refuses("Done in the review", unread, [&](const Workspace& workspace, Session& session) { design::write_system(workspace, session, {{"colour", "Accent", "--accent", "#112233", ""}}, "Shop"); });
        }
        for (const std::string& unread : {page, tokens}) {
            refuses("Keep on two knobs", unread, [&](const Workspace& workspace, Session& session) { design::keep_knobs(workspace, session, {{page, {{"--gap", "9px"}}}, {tokens, {{"--accent", "#112233"}}}}); });
        }
        refuses("Keep on Look", tokens, [&](const Workspace& workspace, Session& session) { design::keep_look(workspace, session, tokens, accent); });
        refuses("Use 72 px", page, [&](const Workspace& workspace, Session& session) { design::use_match(workspace, session, {"72 px", "--big", 72, {second, page}}); });
        refuses("Edit text", page, [&](const Workspace& workspace, Session& session) { design::edit_text(workspace, session, page, "Hi", "Hello"); });
        refuses("Link to…", page, [&](const Workspace& workspace, Session& session) { design::link_element(workspace, session, page, "h1", "Hi", second); });

        // Only what is changed has to be readable.
        const std::unique_ptr<Project> one = make(tokens);
        CHECK(design::keep_knobs(one->workspace, one->session, {{page, {{"--gap", "9px"}}}}) == std::vector<std::string>{page});
        CHECK(one->box.read(page) == "<style>:root { --gap: 9px; }</style><h1>Hi</h1>");
        // Apply myself skips what it can't write, and says so.
        const std::unique_ptr<Project> two = make(page);
        const std::map<std::string, std::string> files = two->files();
        const design::Applied applied = design::apply_adjustments(two->workspace, two->session, {{page, "h1", "Hi", "color", "#000", "#333"}});
        CHECK(applied.written.empty() && applied.skipped == std::vector<std::string>{"h1 color"} && two->files() == files && two->session.turns.empty());
    }
}

// 6. Start: the panel's choices end up in the request; the CLI prompt.
static void test_design_live_start() {
    CHECK(std::string(design::kDescribePlaceholder) == "What should it be for, and who will use it?");
    std::vector<std::string> words;
    for (const auto& [key, said] : design::start_whats()) words.push_back(said);
    CHECK(words == (std::vector<std::string>{"A page", "An app screen", "Slides", "A logo or icon", "Something else"}));
    design::StartChoices choices;
    choices.what = "app";
    choices.look = "sketch";
    choices.system = "design";
    choices.system_name = "Acme";
    choices.references = {"design/assets/ref.png"};
    const std::string request = design::start_request(choices, "A runner's log for coaches");
    CHECK(request == "Design an app screen: A runner's log for coaches\nLook: Sketch (a rough wireframe in greys).\nDesign system: Acme (design/).\nReferences: design/assets/ref.png.");
    CHECK(design::about_design(request));
    CHECK(design::start_request(design::StartChoices{}, "") == "Design a page.\nLook: Finished.\nDesign system: none yet.");
    // The CLI's numbered prompt asks the same.
    CHECK(design::start_prompt("what", {}) == std::vector<std::string>{"What: 1 A page · 2 An app screen · 3 Slides · 4 A logo or icon · 5 Something else"});
    CHECK(design::start_prompt("look", {}) == std::vector<std::string>{"Look: 1 Sketch · 2 Finished"});
    CHECK(design::start_prompt("system", {}) == std::vector<std::string>{"Design system: None yet · Make one first with /design system"});
    CHECK(design::start_prompt("system", {"design", "design/brand"}) == std::vector<std::string>{"Design system: 1 design · 2 design/brand · 3 None yet"});
    // The skill skips the questions the panel answered.
    const std::string skill = builtin_skills::context({"design"});
    CHECK(skill.find("When the request already gives the look (Sketch is a rough wireframe in greys; Finished), the design system or references, skip the questions it answers.") != std::string::npos);
}

// 7. Draw: the marks described by element.
static void test_design_live_draw() {
    const json listed = json::array({{{"selector", ".hero h1"}, {"text", "Welcome"}, {"x", 100}, {"y", 100}, {"width", 300}, {"height", 60}},
                                     {{"selector", "a.cta"}, {"text", "Buy"}, {"x", 100}, {"y", 200}, {"width", 120}, {"height", 40}},
                                     {{"selector", "footer"}, {"text", ""}, {"x", 0}, {"y", 800}, {"width", 1440}, {"height", 100}}});
    const std::vector<design::Element> elements = design::elements_of(listed);
    design::Mark circle{"pen", {}};
    for (int step = 0; step <= 12; step++) {
        const double angle = step * 2 * M_PI / 12;
        circle.points.emplace_back(250 + 180 * std::cos(angle), 130 + 45 * std::sin(angle));
    }
    const design::Mark arrow{"arrow", {{150, 220}, {700, 850}}};
    const design::Mark box{"box", {{90, 190}, {230, 250}}};
    const design::Mark line{"pen", {{100, 230}, {160, 230}, {215, 232}}};
    CHECK(design::describe_marks({circle}, elements) == "circle around .hero h1");
    CHECK(design::describe_marks({arrow}, elements) == "arrow from a.cta to footer");
    CHECK(design::describe_marks({box}, elements) == "box around a.cta");
    CHECK(design::describe_marks({line}, elements) == "line over a.cta");
    CHECK(design::describe_marks({circle, arrow}, elements) == "circle around .hero h1; arrow from a.cta to footer");
    CHECK(design::describe_marks({design::Mark{"box", {{2000, 2000}, {2100, 2100}}}}, elements) == "box at 2000,2000");
    CHECK(design::drawing_chip("design/home.html") == "Drawing · home.html ×");
    // The picture sent: the frame with the marks on it; the frame itself is untouched.
    const design::Picture white = block_picture(400, 300, 0, 0, 0, 0, 0, 0, 0);
    const design::Picture marked = design::with_marks(white, {box}, 1);
    CHECK(marked.rgba != white.rgba && marked.width == 400);
    CHECK(design::diff_regions(white, marked).size() >= 1);
    // The marks live in the state and clear in one go.
    Sandbox sandbox;
    design::DesignState state(sandbox.project.string(), sandbox.home, false);
    state.add_mark("design/home.html", circle);
    state.add_mark("design/home.html", arrow);
    CHECK(state.marks().at("design/home.html").size() == 2);
    state.erase_mark("design/home.html", 0);
    CHECK(state.marks().at("design/home.html").size() == 1 && state.marks().at("design/home.html")[0].kind == "arrow");
    state.clear_marks();
    CHECK(state.marks().empty());
}

// 8. Play: link arrows, a missing-link report, navigation.
static void test_design_live_play() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\"><a href=\"shop.html\">Shop <b>now</b></a> <a href=\"checkout.html#pay\">Pay</a>"
                                  "<a href=\"https://example.com/x.html\">Out</a><a href=\"home.html\">Self</a><a href=\"shop.html\">Shop again</a>");
    box.write("design/shop.html", "<meta name=\"mason:frame\" content=\"1440x900\"><a href=\"./home.html\">Home</a><button class=\"buy\">Buy now</button>");
    box.write("design/about.svg", "<svg viewBox=\"0 0 100 100\"></svg>");
    const design::Snapshot snapshot = design::read(workspace.root());
    const std::vector<design::Link> found = design::links(snapshot, workspace.root());
    CHECK(found.size() == 3);
    CHECK(found.size() == 3 && found[0].from == "design/home.html" && found[0].to == "design/shop.html" && found[0].label == "Shop now" && !found[0].missing);
    CHECK(found.size() == 3 && found[1].to == "design/checkout.html" && found[1].missing);
    CHECK(found.size() == 3 && found[2].from == "design/shop.html" && found[2].to == "design/home.html");
    CHECK(design::missing_link_line("checkout.html") == "Link to checkout.html: no such frame");
    design::View seen;
    seen.path = "design/home.html";
    seen.width = 1440;
    seen.height = 900;
    seen.missing_links = {design::missing_link_line("checkout.html")};
    CHECK(seen.text().find("\nLink to checkout.html: no such frame") != std::string::npos);
    design::FrameCheck record;
    record.viewed = true;
    record.missing_links = seen.missing_links;
    record.looked_at = "12:00";
    const auto pending = design::present(found, {{seen.path, record}}, {}, true, nullptr);
    CHECK(pending.routes.size() == 2 && pending.checks.at(seen.path).issues().empty());
    CHECK(design::present(found, {}, {{"design/shop.html", "<h1>"}}, true, nullptr).routes.empty());
    const auto final = design::present(found, {{seen.path, record}}, {}, false, nullptr);
    CHECK(final.routes.size() == 3 && final.checks.at(seen.path).issues() == seen.missing_links);
    record.viewed = false;
    CHECK(design::check_state(&record) == "Needs recheck" && record.issues().empty());
    // Play starts at home.html (or index.html), else the first frame; the trail names where it went.
    CHECK(design::start_frame(snapshot) == "design/home.html");
    CHECK(design::play_trail({"design/home.html", "design/shop.html", "design/sign-in.html"}) == "home → shop → sign-in");
    // Link to…: the element gets an href as a user change; the link then shows as an arrow.
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    design::link_element(workspace, session, "design/shop.html", "button.buy", "Buy now", "design/home.html");
    CHECK(box.read("design/shop.html").find("<button class=\"buy\" onclick=\"location.href='home.html'\">Buy now</button>") != std::string::npos);
    CHECK(session.pending_note.find("You linked button.buy in shop.html to home.html") != std::string::npos);
    design::link_element(workspace, session, "design/home.html", "", "Pay", "design/shop.html");
    CHECK(box.read("design/home.html").find("<a href=\"shop.html\">Pay</a>") != std::string::npos);
    const std::vector<design::Link> after = design::links(design::read(workspace.root()), workspace.root());
    CHECK(std::none_of(after.begin(), after.end(), [](const design::Link& link) { return link.missing; }));
    // A link written with onclick draws its arrow too.
    box.write("design/about.html", "<meta name=\"mason:frame\" content=\"1440x900\"><div class=\"card\">Card</div>");
    design::link_element(workspace, session, "design/about.html", "div.card", "Card", "design/shop.html");
    const std::vector<design::Link> clicked = design::links(design::read(workspace.root()), workspace.root());
    CHECK(std::any_of(clicked.begin(), clicked.end(), [](const design::Link& link) { return link.from == "design/about.html" && link.to == "design/shop.html" && link.label == "Card"; }));
    CHECK_THROWS(design::link_element(workspace, session, "design/shop.html", "#nothing", "", "design/home.html"));
    if (browser::find().empty()) {
        std::cout << "  (no browser on this computer: view_design's missing-link line was not run through a real look)\n";
        return;
    }
    box.write("design/flow.html", "<meta name=\"mason:frame\" content=\"400x300\"><a href=\"gone.html\">Next</a>");
    const design::View looked = design::view(workspace, "design/flow.html", "", "", {});
    CHECK(looked.missing_links == std::vector<std::string>{"Link to gone.html: no such frame"});
}
