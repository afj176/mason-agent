// Design in Mason (docs/design/design-tools.md §9.5): the state from files, the watcher's one event, view_design, the
// capture step, both skills, the cards, comments, text edits, knobs, variants, exports, the CLI words and the hand-off.
// Included by tests.cpp, after its CHECK, Sandbox and ScriptedModel.

static void test_design_state() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    // Nothing yet: the empty tab's words.
    CHECK(!design::read(workspace.root()).exists && design::listing(design::read(workspace.root())) == "No designs yet\nAsk Mason to design a page, a screen or a slide deck, and it appears here.");
    box.write("design/DESIGN.md", "# Acme Design System\n\nCalm and direct.\n\n## Components\n\n- **Button**: primary and ghost\n- Card — a surface\n- Input field\n- Navigation\n");
    box.write("design/tokens.css", ":root {\n  --color-ink: #1a1a2e;\n  --color-accent: rgb(220, 80, 40);\n  --font-body: \"Inter\", sans-serif;\n  --space-4: 16px; /* comment */\n  --radius-2: 8px;\n  --ratio: 1.25;\n}\n");
    box.write("design/home.html", "<!doctype html><meta name=\"mason:frame\" content=\"1440x900\"><link rel=\"stylesheet\" href=\"tokens.css\"><style>:root{--hero-pad: 48px; /* knob: Hero padding, 0–120 */ --tint: #ffcc00; /* knob: Tint */}</style><h1>Sign up</h1>");
    box.write("design/home.v2.html", "<meta name=\"mason:frame\" content=\"1440x900\"><h1>Sign up</h1>");
    box.write("design/phone.html", "<meta content=\"390×844\" name='mason:frame'><p>Hi</p>");
    box.write("design/plain.html", "<p>No size</p>");
    box.write("design/pitch/01-title.html", "<h1>Title</h1>");
    box.write("design/pitch/02-plan.html", "<h1>Plan</h1>");
    box.write("design/icons/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 64 48\"></svg>");
    box.write("design/icons/mark.svg", "<svg width=\"32px\" height=\"20\"></svg>");
    box.write("design/old/home.v3.html", "<p>old</p>");
    box.write("design/assets/inner.html", "<p>asset</p>");
    box.write("design/ds-brand/page.html", "<p>system sample</p>");
    box.write("design/brand/DESIGN.md", "# Brand\n");
    box.write("design/brand/tokens.css", ":root{--color-brand:#00f}");

    const design::Snapshot snapshot = design::read(workspace.root());
    std::vector<std::string> paths;
    for (const design::Frame& frame : snapshot.frames) paths.push_back(frame.path);
    CHECK(paths == (std::vector<std::string>{"design/home.html", "design/home.v2.html", "design/icons/logo.svg", "design/icons/mark.svg", "design/phone.html", "design/pitch/01-title.html", "design/pitch/02-plan.html", "design/plain.html"}));
    const auto frame = [&](const std::string& name) { return *snapshot.find(name); };
    CHECK(frame("home.html").size() == "1440×900" && frame("home.html").kind == "page" && frame("home.html").deck.empty());
    CHECK(frame("phone.html").width == 390 && frame("phone.html").height == 844);
    CHECK(frame("plain.html").size() == "1440×900");
    CHECK(frame("pitch/01-title.html").kind == "slide" && frame("pitch/01-title.html").deck == "design/pitch" && frame("pitch/01-title.html").size() == "1920×1080");
    CHECK(frame("icons/logo.svg").kind == "svg" && frame("icons/logo.svg").size() == "64×48" && frame("icons/mark.svg").size() == "32×20");
    CHECK(frame("home.v2.html").variant_of == "design/home.html" && frame("home.html").variant_of.empty());
    CHECK(frame("pitch/02-plan.html").stem() == "pitch-02-plan" && snapshot.deck("design/pitch").size() == 2);
    // The design system: the folder's own, named from DESIGN.md without "design system"; the other one is listed.
    CHECK(snapshot.system && snapshot.system->name == "Acme" && snapshot.system->folder == "design");
    CHECK(snapshot.systems == (std::vector<std::string>{"design", "design/brand"}));
    CHECK(design::system_name("# Design system: Kiln\n", "x") == "Kiln" && design::system_name("# Harbor Play — Design System\n", "x") == "Harbor Play" && design::system_name("No heading", "folder") == "folder");
    CHECK(snapshot.tokens.size() == 6 && snapshot.tokens[0].name == "--color-ink" && snapshot.tokens[0].kind == "color" && snapshot.tokens[1].kind == "color");
    CHECK(snapshot.tokens[2].kind == "other" && snapshot.tokens[3].value == "16px" && snapshot.tokens[3].kind == "length" && snapshot.tokens[5].kind == "number");
    // Picking the other system is saved per project.
    design::choose_system(box.home, workspace.root(), "design/brand");
    CHECK(design::chosen_system(box.home, workspace.root()) == "design/brand");
    const design::Snapshot branded = design::read(workspace.root(), "design/brand");
    CHECK(branded.system->name == "Brand" && branded.tokens.size() == 1 && branded.tokens[0].name == "--color-brand");
    design::choose_system(box.home, workspace.root(), "");

    // Knobs: the frame's own declarations, then the colour and length tokens.
    design::DesignState state(workspace.root(), box.home, false);
    const std::vector<design::Knob> knobs = state.knobs("design/home.html");
    CHECK(knobs.size() >= 6);
    if (knobs.size() >= 6) {
        CHECK(knobs[0].label == "Hero padding" && knobs[0].variable == "--hero-pad" && knobs[0].value == "48px" && knobs[0].min == 0 && knobs[0].max == 120 && knobs[0].source == "frame");
        CHECK(knobs[1].label == "Tint" && knobs[1].kind == "color");
        CHECK(knobs[2].variable == "--color-ink" && knobs[2].source == "tokens" && knobs[2].label == "Ink color");
        CHECK(std::none_of(knobs.begin(), knobs.end(), [](const design::Knob& knob) { return knob.variable == "--ratio" || knob.variable == "--font-body"; }));
    }
    // A moved knob shows its new value until it is kept or reset.
    state.set_knob("design/tokens.css", "--color-ink", "#000000");
    CHECK(state.knobs("design/home.html")[2].value == "#000000");
    state.reset_knobs("design/tokens.css");
    CHECK(state.knobs("design/home.html")[2].value == "#1a1a2e");
    CHECK(design::parse_size("834x1194") == std::make_pair(834, 1194) && !design::parse_size("wide"));

    // The CLI's listing: the system, frames with sizes, a deck as one line.
    const std::string listed = design::listing(snapshot);
    CHECK(starts_with(listed, "design/ · Acme design system\nDesktop · 2 of 3 pages\n  home.html · 1440×900\n  plain.html · 1440×900\nPhone · 1 of 3 pages\n  phone.html · 390×844\n  pitch/ · 2 slides · 1920×1080\nGraphics · 2 pieces\n"));
    CHECK(ends_with(listed, "\nVariants\n  home.v2.html · 1440×900"));
    CHECK(listed.find("01-title") == std::string::npos);
    CHECK(design::tab_label(snapshot.frames.size()) == "Design 8" && design::tab_label(0) == "Design");

    // Open Design and doop: their files are read as they are.
    Sandbox doop;
    doop.write("designs/landing.html", "<meta name=\"mason:frame\" content=\"1280x800\"><p>x</p>");
    doop.write("designs/theme.css", ":root{--brand-blue:#0057ff;}");
    const design::Snapshot exported = design::read(doop.project.string());
    CHECK(exported.folder == "designs" && exported.frames.size() == 1 && exported.frames[0].size() == "1280×800");
    CHECK(exported.system && exported.system->tokens_path() == "designs/theme.css" && exported.tokens.size() == 1);
}

/// design-canvas.md §6 to §8: the cases every platform shares (shared/tests/design-look.json), Keep and Leave it.
static void test_design_look() {
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "design-look.json"));
    CHECK(shared["looks"].size() >= 6 && shared["matches"].size() >= 15 && shared["titles"].size() >= 5);
    const auto same = [](const json& got, const json& want, const std::string& name) {
        CHECK(got == want);
        if (got != want) std::cerr << "    " << name << ": " << got.dump() << "\n    not " << want.dump() << "\n";
    };
    const auto pairs = [](const auto& list) {
        json out = json::array();
        for (const auto& [name, value] : list) out.push_back({name, value});
        return out;
    };
    for (const json& c : shared["looks"]) {
        const std::string name = c["name"];
        const design::Look look = design::Look::read(c["css"], c["pages"].get<std::vector<std::string>>());
        json colours = json::array();
        for (const design::Colours& family : look.colours) colours.push_back({{"base", family.base}, {"label", family.label}, {"names", family.names}});
        same({{"colours", colours}, {"spaces", look.spaces}, {"corners", look.corners}, {"sizes", look.sizes}, {"corner", look.corner}, {"ownCorners", look.own_corners}, {"fontSizes", pairs(look.font_sizes)}},
             c["read"], name);
        for (const json& s : c["states"]) {
            const json& from = s["state"];
            design::LookState state;
            if (from.contains("colours") && from["colours"].is_object()) state.colours = from["colours"].get<std::map<std::string, std::string>>();
            state.spacing = from.value("spacing", 1.0);
            state.titles = from.value("titles", 1.0);
            if (from.contains("corners") && from["corners"].is_number()) state.corners = from["corners"].get<double>();
            same(pairs(look.changes(state)), s["expected"], name + " " + from.dump());
        }
        for (const json& s : c["shuffles"]) {
            const design::LookState next = look.shuffled({}, s["angle"], s["set"]);
            json got = json::array();
            for (const design::Colours& family : look.colours) got.push_back({family.base, next.colours.at(family.base)});
            same(got, s["expected"], name + " shuffled");
        }
    }
    for (const json& c : shared["matches"]) {
        std::vector<design::Card> cards;
        for (const json& card : c["cards"]) cards.push_back({card["path"], 1440, 900, card["group"], 0, "", card["size"].is_string() ? card["size"].get<std::string>() : "", card["title"]});
        std::map<std::string, design::Parts> parts;
        for (const auto& [path, report] : c["parts"].items()) parts[path] = design::parts_of(report).value();
        std::vector<std::pair<std::string, double>> tokens;
        for (const json& token : c["tokens"]) tokens.emplace_back(token[0], token[1]);
        json got = json::array();
        for (const design::Finding& f : design::find_matches(cards, parts, tokens, c["linked"].get<std::set<std::string>>())) {
            json uses = json::array();
            for (const design::MatchUse& use : f.uses) uses.push_back({{"label", use.label}, {"token", use.token}, {"px", use.px}, {"paths", use.paths}});
            got.push_back({{"key", f.key}, {"title", f.title}, {"detail", f.detail}, {"odd", f.odd}, {"uses", uses}, {"request", f.request}});
        }
        same(got, c["expected"], c["name"]);
    }
    for (const json& c : shared["titles"]) same(design::use_title(c["html"], c["token"]), c["expected"], c["name"]);
    // A page as large as a frame may be does not exhaust the stack or take long.
    const std::string large = "<style>h1{font-size:9px}a{" + std::string(2000000, 'a') + "</style><!--" + std::string(2000000, '-');
    CHECK(design::Look::read(":root{--a:1px}", {large}).spaces.empty() && !design::use_title(large, "--a").empty());

    Sandbox box;
    const std::string bom = "\xEF\xBB\xBF";
    box.write("design/tokens.css", bom + "/* --accent: old */\r\n:root { --accent: #2563eb; --accent-2:#1d4ed8 /* hover */; --x--accent: 1px }\r\n@media print { :root { --accent: #000 } }");
    SessionStore store(box.home / "data");
    const Workspace workspace(box.project);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    CHECK(design::keep_look(workspace, session, "design/tokens.css", {{"--accent", "#112233"}, {"--accent-2", "#445566"}, {"--gone", "1px"}}) == 2);
    CHECK(read_file(box.project / "design/tokens.css") == bom + "/* --accent: old */\r\n:root { --accent: #112233; --accent-2:#445566 /* hover */; --x--accent: 1px }\r\n@media print { :root { --accent: #000 } }");
    CHECK(session.pending_note.find("The user changed the look in design/tokens.css: --accent: #112233; --accent-2: #445566.") != std::string::npos);
    bool refused = false;
    try {
        design::keep_look(workspace, session, "design/tokens.css", {{"--accent", "red; } body { color: red"}});
    } catch (const std::exception&) {
        refused = true;
    }
    CHECK(refused);

    box.write("design/DESIGN.md", "# Test design system");
    box.write("design/tokens.css", ":root{--big:60px;--small:40px}");
    for (const auto& [page, token] : std::vector<std::pair<std::string, std::string>>{{"a", "big"}, {"b", "big"}, {"c", "small"}})
        box.write("design/" + page + ".html", "<meta name=\"mason:frame\" content=\"1440x900\"><link rel=\"stylesheet\" href=\"tokens.css\"><style>h1{font-size:var(--" + token + ")}</style><h1>" + page + "</h1>");
    const design::Snapshot snapshot = design::read(box.project.string());
    const std::vector<design::Card> cards = design::cards(snapshot.frames, "design", "");
    const std::optional<design::Look> look = design::look_of(snapshot, box.project.string(), {});
    CHECK(look && look->sizes.size() == 2);
    std::map<std::string, design::Parts> parts;
    parts["design/a.html"].title = parts["design/b.html"].title = 60;
    parts["design/c.html"].title = 40;
    const auto found = [&] { return design::matches_of(snapshot, box.project.string(), cards, parts, look); };
    std::vector<design::Finding> findings = found();
    CHECK(findings.size() == 1 && findings[0].uses.size() == 2 && findings[0].uses[0].token == "--big" && findings[0].uses[0].paths == std::vector<std::string>{"design/c.html"});
    if (findings.size() == 1 && !findings[0].uses.empty()) {
        design::leave_match(box.project.string(), findings[0].key);
        CHECK(found().empty());
        parts["design/c.html"].title = 30;
        CHECK(found().empty());
        parts["design/b.html"].title = parts["design/c.html"].title = 40;
        CHECK(found().size() == 1);
        CHECK(design::use_match(workspace, session, findings[0].uses[0]) == "Titles use 60 px on 1 more page.");
        CHECK(read_file(box.project / "design/c.html").find("h1{font-size:var(--big)}") != std::string::npos);
        CHECK(session.pending_note.find("design/c.html now use --big.") != std::string::npos);
    }
    CHECK(design::stretched_width(200, 1440) == 320 && design::stretched_width(400, 1440) == 390 && design::stretched_width(404, 1440) == 404 && design::stretched_width(1600, 1440) == 1440 && design::stretched_width(1700, 1920) == 1700);
}

/// design-canvas.md: the cases every platform shares (shared/tests/design-board.json), a run's reserved places, what is
/// missing and the request that draws it.
static void test_design_board() {
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "design-board.json"));
    CHECK(!shared["groups"].empty() && shared["layouts"].size() > 40);
    for (const json& c : shared["groups"]) {
        Sandbox box;
        for (const json& frame : c["frames"]) {
            const std::string w = std::to_string(frame["w"].get<int>()), h = std::to_string(frame["h"].get<int>()), kind = frame.value("declared", "");
            box.write(frame["path"].get<std::string>(), frame.value("kind", "") == "svg" ? "<svg viewBox=\"0 0 " + w + " " + h + "\"></svg>"
                : "<meta name=\"mason:frame\" content=\"" + w + "x" + h + "\">" + (kind.empty() ? "" : "<meta name=\"mason:kind\" content=\"" + kind + "\">"));
        }
        const design::Snapshot snapshot = design::read(box.project.string());
        std::vector<std::string> got, want;
        for (const design::Card& card : design::cards(snapshot.frames, "design", c["start"].is_string() ? c["start"].get<std::string>() : ""))
            got.push_back(join({card.path, card.group, card.page, card.size, card.title, card.unit()}, "|"));
        for (const json& card : c["expected"]) {
            std::vector<std::string> parts;
            for (const char* name : {"path", "group", "page", "size", "title", "unit"}) parts.push_back(card[name].is_string() ? card[name].get<std::string>() : "");
            want.push_back(join(parts, "|"));
        }
        CHECK(got == want);
        if (got != want) std::cerr << "    " << c["name"] << ": " << join(got, "; ") << "\n";
    }
    for (const json& c : shared["layouts"]) {
        std::vector<design::Card> cards;
        const auto text = [](const json& value) { return value.is_string() ? value.get<std::string>() : std::string(); };
        for (const json& card : c["cards"]) {
            const std::string unit = text(card["unit"]);
            cards.push_back({text(card["path"]), card["w"], card["h"], text(card["group"]), unit == "slide" ? 3 : 4, text(card["page"]), text(card["size"]), text(card["title"])});
        }
        for (size_t i = 0; i < cards.size(); i++) cards[i].waiting = c["cards"][i].value("waiting", false);
        const design::Board board = design::board(cards, c["view"] == "page", c["width"], c["height"], c["zoom"].is_number() ? c["zoom"].get<double>() : 0);
        const json& want = c["expected"];
        const auto near = [](double a, const json& b) { return std::abs(a - b.get<double>()) <= 0.5; };
        const auto same = [&](const design::BoardBox& box, const json& at, size_t from) { return near(box.x, at[from]) && near(box.y, at[from + 1]) && near(box.width, at[from + 2]) && near(box.height, at[from + 3]); };
        bool right = near(board.zoom, want["zoom"]) && near(board.height, want["height"]) && board.boxes.size() == want["boxes"].size() && board.heads.size() == want["heads"].size() && board.slots.size() == want["slots"].size();
        for (size_t i = 0; right && i < board.boxes.size(); i++) right = cards[i].path == text(want["boxes"][i][0]) && same(board.boxes[i], want["boxes"][i], 1);
        for (size_t i = 0; right && i < board.heads.size(); i++) {
            const design::BoardHead& head = board.heads[i];
            const json& at = want["heads"][i];
            right = head.title == text(at["title"]) && near(head.x, at["x"]) && near(head.y, at["y"]) && head.count == at["count"] && head.unit == text(at["unit"]) && head.of == at["of"] && head.draw == text(at["draw"]);
        }
        for (size_t i = 0; right && i < board.slots.size(); i++)
            right = board.slots[i].page == text(want["slots"][i]["page"]) && board.slots[i].size == text(want["slots"][i]["size"]) && same(board.slots[i].box, want["slots"][i]["box"], 0);
        CHECK(right);
        if (!right) std::cerr << "    " << c["name"] << "\n";
    }

    // §5: what is missing, and the request that draws it.
    const auto frame = [](const std::string& path, int width = 1440, int height = 900) {
        design::Frame made;
        made.path = "design/" + path;
        made.width = width;
        made.height = height;
        return made;
    };
    const auto ask = [](const std::string& size, const std::vector<design::Frame>& frames) {
        const auto cards = design::cards(frames, "design", "");
        return design::draw_request(cards, size, design::missing(cards, size));
    };
    CHECK(ask("Phone", {frame("home.html"), frame("faq.html"), frame("food.html"), frame("mobile-home.html", 390, 844)}) ==
          "Draw the phone version of these pages: design/faq.html, design/food.html. Save them as design/mobile-faq.html, design/mobile-food.html at 390x844. Match design/mobile-home.html.");
    CHECK(ask("Phone", {frame("home.html"), frame("faq.html"), frame("home.phone.html", 375, 812)}) ==
          "Draw the phone version of design/faq.html. Save it as design/faq.phone.html at 375x812. Match design/home.phone.html.");
    CHECK(ask("Phone", {frame("home.html"), frame("faq.html"), frame("phone/home.html", 390, 844)}) ==
          "Draw the phone version of design/faq.html. Save it as design/phone/faq.html at 390x844. Match design/phone/home.html.");
    CHECK(ask("Desktop", {frame("home.html"), frame("phone/home.html", 390, 844), frame("phone/faq.html", 390, 844)}) ==
          "Draw the desktop version of design/phone/faq.html. Save it as design/desktop-faq.html at 1440x900. Match design/home.html.");
    CHECK(design::missing(design::cards({frame("a.html"), frame("b.html")}, "design", ""), "Phone").empty());
    CHECK(design::count_words(2, "page", 9) == "2 of 9 pages" && design::count_words(1, "piece") == "1 piece" && design::count_words(3, "slide") == "3 slides" && design::count_words(9, "page", 9) == "9 pages");

    // mason:kind: attributes in either order, trimmed, at most 24 characters.
    CHECK(design::declared_kind("<META content='  Menu &amp;  card ' name=\"mason:kind\">") == "Menu & card" && design::declared_kind("<meta name=\"mason:frame\" content=\"1x1\">").empty());
    CHECK(design::declared_kind("<meta name=\"mason:kind\" content=\"An invitation for a birthday\">") == "An invitation for a birt");

    // §4: a run's links to frames that do not exist yet reserve places at the linking page's size; after it they are missing.
    Sandbox box;
    box.write("design/home.html", "<meta name=\"mason:frame\" content=\"390x844\"><a href=\"shop.html\">Shop</a><a href=\"home.html\">Home</a><a href=\"../readme.html\">No</a>");
    const std::string project = box.project.string();
    const design::Snapshot snapshot = design::read(project);
    const std::vector<design::Link> links = design::links(snapshot, project);
    const auto places = design::places(snapshot, links, {}, true);
    CHECK(design::places(snapshot, links, {}, false).empty() && design::present(links, {}, {}, false, nullptr).routes.size() == 1);
    CHECK(places.size() == 1 && places[0].path == "design/shop.html" && places[0].waiting && places[0].size == "Phone" && places[0].width == 390 && places[0].title == "Shop");
    CHECK(design::places(snapshot, links, {{"design/home.html", "<p>"}}, true).empty() && design::places(snapshot, links, {{"design/shop.html", ""}}, true).empty());
    // The frame takes its place when it starts, before it says its size; its own size wins once written.
    CHECK(design::placed_frame("design/shop.html", "<!doctype html>", snapshot, links).width == 390);
    CHECK(design::placed_frame("design/shop.html", "<meta name=\"mason:frame\" content=\"1440x900\"><h1>", snapshot, links).width == 1440);
    CHECK(design::placed_frame("design/other.html", "", snapshot, links).width == 1440);
    const auto with_place = design::cards(snapshot.frames, "design", "design/home.html", places);
    CHECK(with_place.size() == 2 && with_place[1].waiting && design::cards({frame("shop.html", 390, 844)}, "design", "", places).size() == 1);
}

static void test_design_watcher() {
    Sandbox box;
    box.write("design/home.html", "<p>one</p>");
    design::DesignState state(box.project.string(), box.home, true);
    std::mutex lock;
    std::vector<std::vector<std::string>> events;
    state.listen([&](const std::vector<std::string>& paths) {
        std::lock_guard<std::mutex> guard(lock);
        events.push_back(paths);
    });
    // Two writes close together: one event, naming both, after the 80 ms quiet.
    box.write("design/home.html", "<p>two</p>");
    box.write("design/about.html", "<p>new</p>");
    for (int waited = 0; waited < 3000; waited += 20) {
        usleep(20 * 1000);
        std::lock_guard<std::mutex> guard(lock);
        if (!events.empty()) break;
    }
    usleep(300 * 1000);
    {
        std::lock_guard<std::mutex> guard(lock);
        CHECK(events.size() == 1);
        if (!events.empty()) {
            CHECK(std::find(events[0].begin(), events[0].end(), "design/home.html") != events[0].end());
            CHECK(std::find(events[0].begin(), events[0].end(), "design/about.html") != events[0].end());
        }
        events.clear();
    }
    CHECK(state.now()->frames.size() == 2);
    // A model's write raises it directly, before the watcher: announce reaches every state of the project.
    design::announce(box.project.string(), {"design/home.html"});
    {
        std::lock_guard<std::mutex> guard(lock);
        CHECK(!events.empty() && events.front() == std::vector<std::string>{"design/home.html"});
    }
    // A frame being written, and the step ending.
    design::announce_partial(box.project.string(), "design/home.html", "<p>par");
    CHECK(state.drawing().count("design/home.html") && state.drawing().at("design/home.html") == "<p>par");
    design::announce_done(box.project.string(), "design/home.html");
    CHECK(state.drawing().empty());
    // The streaming arguments of a write_file call.
    const auto partial = design::partial_write("{\"path\": \"design/home.html\", \"content\": \"<h1>Hi\\n<p>\\u00e9t");
    CHECK(partial && partial->first == "design/home.html" && partial->second == "<h1>Hi\n<p>\xC3\xA9t");
    CHECK(!design::partial_write("{\"path\": \"design/ho"));
    // Focus follows the frame, and a frame that is gone is not focused.
    state.set_focus("about.html");
    CHECK(state.focus() == "design/about.html");
    fs::remove(box.project / "design/about.html");
    state.reload({"design/about.html"});
    CHECK(state.focus().empty());
}

static void test_design_edits() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/tokens.css", ":root {\n  --color-accent: #ff6600;\n  --space-4: 16px;\n}\n");
    box.write("design/home.html", "<style>:root{--hero-pad: 48px; /* knob: Hero padding, 0–120 */}</style><h1>Welcome</h1><button>Sign up</button><a>Sign up</a><p>Fish &amp; chips</p>");
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    session.turns.push_back(Turn{});
    session.turns.back().request = "Design a home page";

    // Comments: one request naming each element by selector, text and position.
    const ReviewComment first = design::comment("design/home.html", "h1", "Welcome", "the heading", 120, 64.4, "Make it shorter");
    const ReviewComment second = design::comment("design/home.html", "button:nth-of-type(1)", "Sign up", "the Sign up button", 300, 410, "Use the accent");
    CHECK(first.design() && first.quote == "Welcome" && first.description == "the heading");
    CHECK_THROWS(design::comment("design/home.html", "", "x", "x", 0, 0, "note"));
    CHECK(design::chip({first}) == "1 comment · home.html ×" && design::chip({first, second}) == "2 comments · home.html ×");
    ReviewComment other = first;
    other.path = "design/about.html";
    CHECK(design::chip({first, second, other}) == "3 comments on 2 frames ×");
    CHECK(design::popover_title("the Sign up button") == "Comment on the Sign up button");
    const std::string asked = review::request("", {first, second});
    CHECK(asked == "Address these comments on the design.\ndesign/home.html · the heading (h1, \"Welcome\", at 120,64) — Make it shorter\n"
                   "design/home.html · the Sign up button (button:nth-of-type(1), \"Sign up\", at 300,410) — Use the accent");
    // They ride with the session, and a frame that changed since does not stop them being sent.
    session.comments = {first, second};
    store.save(session);
    const Session reloaded = *SessionStore(box.home).load(session.id);
    CHECK(reloaded.comments.size() == 2 && reloaded.comments[1].selector == "button:nth-of-type(1)" && reloaded.comments[1].x == 300 && reloaded.comments[1].description == "the Sign up button");
    box.write("design/home.html", read_file(box.project / "design/home.html") + " ");
    review::validate(workspace, session.comments);
    CHECK(design::comments(session).size() == 2);

    // Edit text: written back when the text appears once, with a thread note; otherwise a comment.
    const design::TextEdit welcome = design::edit_text(workspace, session, "design/home.html", "Welcome", "Hello");
    CHECK(welcome.written && welcome.note == "You changed text in home.html: \"Welcome\" → \"Hello\"");
    CHECK(box.read("design/home.html").find("<h1>Hello</h1>") != std::string::npos);
    CHECK(!session.turns.back().notes.empty() && session.turns.back().notes.back().text == welcome.note && session.turns.back().notes.back().state == kNoteState);
    CHECK(session.pending_note.find("You changed text in home.html") != std::string::npos);
    CHECK(std::any_of(session.turns.back().design.begin(), session.turns.back().design.end(), [](const FileChange& change) { return change.path == "design/home.html"; }));
    const design::TextEdit twice = design::edit_text(workspace, session, "design/home.html", "Sign up", "Join");
    CHECK(!twice.written && twice.note == "Couldn't tell which \"Sign up\" to change: sent as a comment");
    CHECK(box.read("design/home.html").find("Join") == std::string::npos);
    // Text as the page shows it, written in the source as HTML.
    CHECK(design::edit_text(workspace, session, "design/home.html", "Fish & chips", "Fish & peas").written && box.read("design/home.html").find("Fish &amp; peas") != std::string::npos);

    // Knobs: Keep writes the values into tokens.css and the frame, and nothing else.
    CHECK(design::with_variable("a{--x: 1px; --y: 2px}", "--y", "9px") == "a{--x: 1px; --y: 9px}");
    CHECK(design::keep_knobs(workspace, session, {{"design/tokens.css", {{"--color-accent", "#0057ff"}, {"--space-4", "16px"}}}, {"design/home.html", {{"--hero-pad", "72px"}}}}) ==
          (std::vector<std::string>{"design/home.html", "design/tokens.css"}));
    CHECK(box.read("design/tokens.css") == ":root {\n  --color-accent: #0057ff;\n  --space-4: 16px;\n}\n");
    CHECK(box.read("design/home.html").find("--hero-pad: 72px; /* knob: Hero padding, 0–120 */") != std::string::npos);
    CHECK(design::versions(workspace.root(), "design/home.html")[0].request == "Knobs: hero-pad");
    // All of them, or none.
    CHECK_THROWS(design::keep_knobs(workspace, session, {{"design/home.html", {{"--hero-pad", "9px"}}}, {"design/tokens.css", {{"--nope", "1px"}}}}));
    CHECK(box.read("design/home.html").find("--hero-pad: 72px;") != std::string::npos);

    // Variants: Keep this one puts the chosen one over the original and moves the rest to design/old/.
    box.write("design/home.v2.html", "<p>two</p>");
    box.write("design/home.v3.html", "<p>three</p>");
    CHECK(design::next_variants(workspace, "design/home.html", 2) == (std::vector<std::string>{"design/home.v4.html", "design/home.v5.html"}));
    CHECK(design::variants_of(design::read(workspace.root()), "design/home.html") == (std::vector<std::string>{"design/home.v2.html", "design/home.v3.html"}));
    design::keep_variant(workspace, session, "design/home.html", "design/home.v3.html");
    CHECK(box.read("design/home.html") == "<p>three</p>" && !workspace.exists("design/home.v3.html") && !workspace.exists("design/home.v2.html"));
    CHECK(box.read("design/old/home.v2.html") == "<p>two</p>");
    // The Changes list names every file. They are the user's changes, not the request's.
    const std::vector<keep::File> listed = keep::files(session, box.home);
    for (const char* path : {"design/home.html", "design/home.v2.html", "design/home.v3.html", "design/old/home.v2.html", "design/tokens.css"}) {
        CHECK(std::any_of(listed.begin(), listed.end(), [&](const keep::File& file) { return file.path == path; }));
    }
    CHECK(session.turns.back().changes.empty() && !session.turns.back().touched_files());
    CHECK(design::variants_hint("home.html") == "Keep this one replaces home.html; the others move to design/old/");
    CHECK(design::variant_task("design/home.html", "design/home.v2.html", "darker").find("Write design/home.v2.html: a variant of design/home.html") == 0);

    // The requests the buttons send.
    CHECK(design::build_request("design/home.html") == "Build design/home.html into the app using the project's own components.");
    CHECK(design::about_design("Design a landing page for the shop") && design::about_design("mock up the settings screen") && design::about_design("draw a logo"));
    CHECK(!design::about_design("Fix the failing test") && !design::about_design("Add a dark mode"));
    CHECK(design::about_design_system(design::system_request()) && !design::about_design_system("Use the design system"));

    // What the model reads with its next request: one block, a line per change, sent once.
    const std::string& told = session.pending_note;
    CHECK(told.find(design::kChangedHeader) != std::string::npos && told.find(design::kChangedHeader) == told.rfind(design::kChangedHeader));
    CHECK(told.find("\n- You changed text in home.html: \"Welcome\" → \"Hello\"") != std::string::npos);
    CHECK(told.find("\n- Set --color-accent to #0057ff in design/tokens.css") != std::string::npos);
    CHECK(told.find("\n- Set --hero-pad to 72px in design/home.html") != std::string::npos);
    CHECK(told.find("\n- Kept design/home.v3.html as design/home.html; the other versions moved to design/old/") != std::string::npos);
    // Only Edit text leaves a note in the thread.
    CHECK(std::count_if(session.turns.back().notes.begin(), session.turns.back().notes.end(), [](const TurnNote& note) { return note.state == kNoteState; }) == 2);

    // A session with no request yet: the change gets a turn of its own, named by the action.
    Session fresh = store.create(workspace.root(), Permission::WorkspaceEdits);
    box.write("design/about.html", "<h1>About us</h1>");
    CHECK(design::edit_text(workspace, fresh, "design/about.html", "About us", "Our story").written);
    CHECK(fresh.turns.size() == 1 && fresh.turns[0].request == "Changed text in design/about.html" && fresh.turns[0].changes.size() == 1);
    // Several changes to one file merge into one change, as the model's writes do.
    CHECK(design::edit_text(workspace, fresh, "design/about.html", "Our story", "Who we are").written);
    CHECK(fresh.turns[0].changes.size() == 1 && fresh.turns[0].changes[0].before == std::optional<std::string>("<h1>About us</h1>"));

    // Free names: a hyphen and a number, never an overwrite.
    CHECK(design::free_name(box.project / "design", "home", ".html") == "home-2.html" && design::free_name(box.project / "design", "nothing", ".png") == "nothing.png");

    // A reply's blocks: SVG (or XML that is SVG) and HTML; a block still streaming is open.
    const std::string answer = "Here:\n\n```svg\n<svg width=\"10\" height=\"10\"><rect/></svg>\n```\n\n```xml\n<svg><g/></svg>\n```\n\n```xml\n<note/>\n```\n\n```html\n<title>Pricing Page!</title><p>x</p>\n```\n\n```svg\n<svg><g><circle";
    const std::vector<design::ReplyBlock> blocks = design::reply_blocks(answer);
    CHECK(blocks.size() == 4 && blocks[0].language == "svg" && blocks[1].language == "svg" && blocks[2].language == "html" && blocks[3].language == "svg" && blocks[0].closed && !blocks[3].closed);
    // Safe to draw: no scripts, foreignObject, handlers or javascript: links; a part-written one is closed.
    const std::string safe = design::safe_svg("<svg onload=\"x()\"><script>alert(1)</script><foreignObject><p>hi</p></foreignObject><a href=\"javascript:go()\"><rect onclick='y()'/></a><g><circle r=\"2\"/><text>par");
    CHECK(safe == "<svg><a><rect/></a><g><circle r=\"2\"/><text></text></g></svg>");
    // Open in Design: named from the page's title, else reply-N; a second one gets a free name.
    CHECK(design::reply_page_path(workspace, blocks[2].text, 3) == "design/pricing-page.html");
    CHECK(design::reply_page_path(workspace, "<p>no title</p>", 3) == "design/reply-3.html");
    const std::string saved = design::save_reply_page(workspace, session, blocks[2].text, 3);
    CHECK(saved == "design/pricing-page.html" && box.read(saved) == blocks[2].text && design::reply_page_path(workspace, blocks[2].text, 3) == "design/pricing-page-2.html");
    CHECK(session.pending_note.find("\n- Saved the page from your reply as design/pricing-page.html") != std::string::npos);
    // The CLI saves each finished SVG: reply-N.svg, then reply-N-2.svg.
    CHECK(design::save_reply_pictures(workspace, answer, 1) == (std::vector<std::string>{"Saved .mason/out/reply-1.svg", "Saved .mason/out/reply-1-2.svg"}));
    CHECK(box.read(".mason/out/reply-1.svg") == "<svg width=\"10\" height=\"10\"><rect/></svg>");
}

static void test_design_cards_and_skills() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/DESIGN.md", "# Kiln design system\n\n## Colours\n\n## Components\n\n### Button\n### Card\n- Input: text\n- Tabs\n");
    box.write("design/tokens.css", ":root{--color-clay:#c2410c;--color-ink:#111;--color-paper:#fff;--color-moss:#3f6212;--color-sky:#0ea5e9;--color-extra:#000;--font-display:'Fraunces', serif;}");
    box.write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\">");
    box.write("design/phone.html", "<meta name=\"mason:frame\" content=\"390x844\">");
    const design::Snapshot snapshot = design::read(workspace.root());
    Turn turn;
    FileChange home;
    home.path = "design/home.html";
    home.after = "x";
    FileChange phone = home;
    phone.path = "design/phone.html";
    FileChange code = home;
    code.path = "src/app.js";
    turn.changes = {home, phone, code};
    const auto card = design::frames_card(turn, snapshot);
    CHECK(card && card->headline == "Drew 2 frames" && card->line == "design/ · Kiln design system" && card->action == "Open in Design");
    CHECK(card && card->rows == (std::vector<std::pair<std::string, std::string>>{{"home.html", "1440×900"}, {"phone.html", "390×844"}}));
    turn.changes = {phone};
    CHECK(design::frames_card(turn, snapshot)->headline == "Drew 1 frame");
    turn.changes = {code};
    CHECK(!design::frames_card(turn, snapshot) && !design::system_card(turn, snapshot, workspace.root()));
    FileChange tokens = home;
    tokens.path = "design/tokens.css";
    turn.changes = {tokens};
    const auto made = design::system_card(turn, snapshot, workspace.root());
    CHECK(made && made->headline == "Made the Kiln design system" && made->line == "design/DESIGN.md · design/tokens.css" && made->action == "Open");
    CHECK(made && made->swatches.size() == 5 && made->swatches[0] == std::make_pair(std::string("clay"), std::string("#c2410c")));
    CHECK(made && made->type_line == "Display · Heading · Body  Fraunces" && made->components == (std::vector<std::string>{"Button", "Card", "Input"}));
    // What the user does in the Design tab after a run: a review there makes a design system, a value they keep does not, and
    // a frame they changed was not drawn by the run. The same in a session that has no request yet.
    FileChange my_home = home, my_doc = home, my_tokens = tokens;
    my_doc.path = "design/DESIGN.md";
    my_home.yours = my_doc.yours = my_tokens.yours = true;
    for (const auto list : {&Turn::design, &Turn::changes}) {
        Turn after;
        after.*list = {my_home, my_tokens};
        CHECK(!design::frames_card(after, snapshot) && !design::system_card(after, snapshot, workspace.root()));
        after.*list = {my_doc, my_tokens};
        CHECK(design::system_card(after, snapshot, workspace.root()) && !design::frames_card(after, snapshot));
        after.undone = true;
        CHECK(!design::system_card(after, snapshot, workspace.root()));
    }
    turn.changes = {phone};
    turn.design = {my_home};
    CHECK(design::frames_card(turn, snapshot)->headline == "Drew 1 frame");
    // No accent, primary or brand colour and no radius token: the first colour and 6 px.
    CHECK(made && made->family == "Fraunces" && made->accent == "#c2410c" && made->radius == 6);
    Sandbox bare;
    bare.write("design/a.html", "<p>");
    Turn drew;
    FileChange a = home;
    a.path = "design/a.html";
    drew.changes = {a};
    CHECK(design::frames_card(drew, design::read(bare.project.string()))->line == "design/");

    // The two built-in skills, word for word, and when each is added.
    const std::string skill = builtin_skills::context({"design"});
    CHECK(skill.find("Design work in this project lives in design/. A frame is one self-contained .html or .svg file; set its size with <meta name=\"mason:frame\" content=\"1440x900\"> (Desktop 1440x900, Tablet 834x1194, Phone 390x844, Slide 1920x1080).") != std::string::npos);
    CHECK(skill.find("Look at every frame you write with view_design before you finish, and fix what it reports.") != std::string::npos);
    // design-canvas.md §5: what a frame is, how another size of a page is named, and no asking for a refresh.
    CHECK(skill.find("For anything else, such as a poster, banner or email, also say what it is with <meta name=\"mason:kind\" content=\"Poster\">. Name another size of a page after it: mobile-home.html is home.html on a phone. A deck is") != std::string::npos);
    CHECK(skill.find("so the flow can be played. The Design tab redraws by itself when a file changes: never ask the user to refresh it.") != std::string::npos);
    CHECK(builtin_skills::context({"design-system"}).find("Use the values the code really uses; name what you inferred as inferred.") != std::string::npos);
    builtin_skills::Facts facts;
    facts.request = "Design a pricing page";
    CHECK(builtin_skills::matching(facts) == std::vector<std::string>{"design"});
    facts.request = "Fix the typo in the footer";
    facts.files = {"design/home.html", "index.html"};
    CHECK(builtin_skills::matching(facts).empty());
    facts.request = "Make home.html calmer";
    CHECK(builtin_skills::matching(facts) == std::vector<std::string>{"design"});
    facts.request = design::system_request();
    CHECK(builtin_skills::matching(facts) == (std::vector<std::string>{"design", "design-system"}));

    // The tool and its group: view_design is offered with a browser, in the Design group, loaded at once when the
    // project has design/.
    CHECK(tool_groups::group_of("view_design") == "design" && tool_catalogue::find("view_design") != nullptr);
    CHECK(std::string(Agent::kViewDesignDescription) == "Render a design frame from design/ in a sandboxed browser and look at it: returns a picture (if you read images) or a description, plus console errors and anything that overflows the frame. Use it on every frame you write before you finish.");
    if (!browser::find().empty()) {
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::Auto);
        ScriptedModel model;
        model.replies = {say("Done.")};
        Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, "Look at the design of the home page");
        CHECK(!model.seen_tools.empty() && std::find(model.seen_tools[0].begin(), model.seen_tools[0].end(), "view_design") != model.seen_tools[0].end());
        CHECK(model.seen[0][1].content.find("Built-in skill design") != std::string::npos);
    }
}

static void test_design_render_and_export() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/tokens.css", ":root{--color-accent:#ff6600}\nh1{background:url(assets/dot.png)}");
    box.write("design/assets/dot.png", std::string("\x89PNG\r\n\x1a\n", 8) + "fake");
    box.write("design/assets/app.js", "console.log('ready')");
    box.write("design/home.html", "<!doctype html><meta name=\"mason:frame\" content=\"400x300\"><link rel=\"stylesheet\" href=\"tokens.css\"><script src=\"assets/app.js\"></script>"
                                  "<style>body{margin:0}</style><div id=\"wide\" style=\"width:520px;height:20px\"></div><h1>Hi</h1><img src=\"assets/dot.png\">"
                                  "<img src=\"https://example.com/photo.jpg\"><script>console.error('boom')</script>");
    box.write("design/logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 40 20\"><rect width=\"40\" height=\"20\" fill=\"#f60\"/></svg>");
    box.write("design/pitch/01.html", "<meta name=\"mason:frame\" content=\"960x540\"><h1>One</h1>");
    box.write("design/pitch/02.html", "<meta name=\"mason:frame\" content=\"960x540\"><h1>Two</h1>");
    box.write("design/pitch/03.html", "<meta name=\"mason:frame\" content=\"960x540\"><h1>Three</h1>");

    // Frames load only local files: what would leave the computer is named.
    CHECK(design::network_references(box.read("design/home.html")) == std::vector<std::string>{"https://example.com/photo.jpg"});
    CHECK(design::network_references("<svg xmlns=\"http://www.w3.org/2000/svg\"><a href=\"https://x.org\">x</a></svg>").empty());
    CHECK(design::network_references("<style>@import 'https://fonts.example/a.css';</style><script>fetch(\"https://api.example/v1\")</script>").size() == 2);
    // The result text.
    design::View seen;
    seen.path = "design/home.html";
    seen.width = 400;
    seen.height = 300;
    CHECK(seen.text() == "design/home.html · 400×300\nConsole: none\nOverflow: none");
    seen.console = {"boom"};
    seen.overflow = {"#wide is 120px wider than the frame"};
    seen.blocked = {"https://example.com/photo.jpg"};
    CHECK(seen.text() == "design/home.html · 400×300\nConsole:\n  boom\n#wide is 120px wider than the frame\nBlocked: https://example.com/photo.jpg (frames load only local files)");

    // Standalone HTML: one file, nothing it points at outside itself but what was already on the web.
    const std::string single = design::standalone_html(workspace, "design/home.html");
    CHECK(single.find("href=\"tokens.css\"") == std::string::npos && single.find("--color-accent:#ff6600") != std::string::npos);
    CHECK(single.find("src=\"assets/") == std::string::npos && single.find("url(assets/") == std::string::npos && single.find("console.log('ready')") != std::string::npos);
    CHECK(single.find("data:image/png;base64,") != std::string::npos);
    const fs::path out = box.base / "out";
    const std::vector<design::Saved> html = design::export_frames(workspace, {*design::read(workspace.root()).find("home.html")}, "html", out, ".mason/out");
    CHECK(html.size() == 1 && html[0].line() == "Saved .mason/out/home.html" && fs::exists(out / "home.html"));
    // SVG export: SVG frames as they are; an HTML frame has none.
    const design::Snapshot snapshot = design::read(workspace.root());
    CHECK(design::export_frames(workspace, {*snapshot.find("logo.svg")}, "svg", out, ".mason/out")[0].line() == "Saved .mason/out/logo.svg");
    CHECK_THROWS(design::export_frames(workspace, {*snapshot.find("home.html")}, "svg", out, ".mason/out"));
    CHECK(design::png_size(std::string("\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR\0\0\x01\x90\0\0\x01\x2c", 24)) == std::make_pair(400, 300));
    CHECK(design::pdf_pages("<< /Type /Pages /Count 2 >> << /Type /Page >> << /Type/Page/Parent 1 0 R >>") == 2);
    {
        design::Saved pdf;
        pdf.shown = ".mason/out/pitch.pdf";
        pdf.pages = 3;
        CHECK(pdf.line() == "Saved .mason/out/pitch.pdf · 3 pages");
    }

    if (browser::find().empty()) {
        std::cout << "  (no browser on this computer: view_design, the PNG and PDF exports and the capture step were not run)\n";
        CHECK_THROWS(design::view(workspace, "design/home.html", "", "", {}));
        return;
    }
    // view_design: a PNG at the frame's size, the console, what overflows and the blocked request.
    const fs::path shot = box.base / "home.png";
    const design::View view = design::view(workspace, "design/home.html", "", "", shot);
    CHECK(view.width == 400 && view.height == 300);
    CHECK(fs::exists(shot) && design::png_size(read_file(shot)) == std::make_pair(400, 300));
    CHECK(std::any_of(view.console.begin(), view.console.end(), [](const std::string& line) { return line.find("boom") != std::string::npos; }));
    CHECK(view.overflow.size() == 1 && view.overflow[0] == "#wide is 120px wider than the frame");
    CHECK(std::find(view.blocked.begin(), view.blocked.end(), "https://example.com/photo.jpg") != view.blocked.end());
    CHECK(view.text().find("\nBlocked: https://example.com/photo.jpg (frames load only local files)") != std::string::npos);
    // Another size, and a region.
    const design::View phone = design::view(workspace, "design/home.html", "390x844", "h1", box.base / "h1.png");
    CHECK(phone.width == 390 && starts_with(phone.text(), "design/home.html · 390×844"));
    const auto cropped = design::png_size(read_file(box.base / "h1.png"));
    CHECK(cropped && cropped->first <= 390 && cropped->second < 100);
    CHECK_THROWS(design::view(workspace, "design/missing.html", "", "", {}));
    // Exports: PNG at 1× and 2×, a PDF with a page per slide.
    const std::vector<design::Saved> one = design::export_frames(workspace, {*snapshot.find("home.html")}, "png", out, ".mason/out");
    CHECK(one.size() == 1 && one[0].line() == "Saved .mason/out/home.png" && design::png_size(read_file(out / "home.png")) == std::make_pair(400, 300));
    const std::vector<design::Saved> two = design::export_frames(workspace, {*snapshot.find("home.html")}, "png2x", out, ".mason/out");
    CHECK(two.size() == 1 && two[0].line() == "Saved .mason/out/home@2x.png" && design::png_size(read_file(out / "home@2x.png")) == std::make_pair(800, 600));
    const std::vector<design::Saved> deck = design::export_frames(workspace, snapshot.deck("design/pitch"), "pdf", out, ".mason/out");
    CHECK(deck.size() == 1 && deck[0].line() == "Saved .mason/out/pitch.pdf · 3 pages");

    // The capture step: the element with its styles inlined, its pictures saved under design/assets/.
    box.write("site/index.html", "<!doctype html><style>.hero{color:rgb(1, 2, 3);padding:12px}</style><div class=\"hero\" id=\"hero\"><h2>Hello</h2><img src=\"pic.png\"></div>");
    box.write("site/pic.png", std::string("\x89PNG\r\n\x1a\n", 8) + "picture");
    const browser::Result captured = browser::run(workspace, "site/index.html", json::array({{{"action", "capture"}, {"selector", "#hero"}}}));
    CHECK(captured.passed() && captured.captures.size() == 1);
    if (captured.captures.size() == 1) {
        const browser::Capture& item = captured.captures[0];
        CHECK(item.elements == 3 && item.html.find("color:rgb(1, 2, 3)") != std::string::npos && item.html.find("src=\"assets/pic.png\"") != std::string::npos);
        CHECK(browser::save_capture(workspace, item) == "Captured #hero: 3 elements, 1 pictures saved to design/assets/");
        CHECK(box.read("design/assets/pic.png") == std::string("\x89PNG\r\n\x1a\n", 8) + "picture");
    }
}

static void test_design_agent_and_cli() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\"><h1>Home</h1>");
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    // A model's write to a frame reaches the state at once.
    design::DesignState state(workspace.root(), box.home, false);
    std::vector<std::vector<std::string>> heard;
    state.listen([&](const std::vector<std::string>& paths) { heard.push_back(paths); });
    {
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "design/about.html"}, {"content", "<meta name=\"mason:frame\" content=\"390x844\"><h1>About</h1>"}}), say("Drew it.")};
        Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Draw an about screen");
    }
    CHECK(std::any_of(heard.begin(), heard.end(), [](const std::vector<std::string>& paths) { return paths == std::vector<std::string>{"design/about.html"}; }));
    CHECK(state.now()->frames.size() == 2 && state.drawing().empty());
    const auto card = design::frames_card(session.turns.back(), *state.now());
    CHECK(card && card->headline == "Drew 1 frame" && card->rows == (std::vector<std::pair<std::string, std::string>>{{"about.html", "390×844"}}));
    CHECK(design::drew_line(*state.now()->find("about.html"), ".mason/out/about.png") == "Drew design/about.html · 390×844 · picture: .mason/out/about.png");

    // Variants: the host starts one helper per variant on the same model; they land side by side.
    {
        ScriptedModel model;
        model.replies = {call("write_file", {{"path", "design/home.v2.html"}, {"content", "<h1>Two</h1>"}}), say("Wrote it."),
                         call("write_file", {{"path", "design/home.v3.html"}, {"content", "<h1>Three</h1>"}}), say("Wrote it.")};
        std::vector<AgentEvent> events;
        Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [&](const AgentEvent& event) { events.push_back(event); });
        agent.run_variants(session, "design/home.html", 2, "warmer");
        CHECK(box.read("design/home.v2.html") == "<h1>Two</h1>" && box.read("design/home.v3.html") == "<h1>Three</h1>");
        CHECK(session.turns.back().request == "Make 2 variants of design/home.html: warmer.");
        const auto helpers = std::count_if(session.activities.begin() + static_cast<std::ptrdiff_t>(session.turns.back().first_activity), session.activities.end(), [](const Activity& item) { return item.tool == "delegate_task"; });
        CHECK(helpers == 2);
        CHECK(model.seen.size() == 4 && model.seen[0][1].content.find("Write design/home.v2.html: a variant of design/home.html") != std::string::npos);
        CHECK(model.seen[0][1].content.find("Direction: warmer.") != std::string::npos);
        CHECK(state.variants().size() == 2 && state.variants()[0].state == "done" && state.variants()[1].file == "design/home.v3.html");
        CHECK(design::variants_of(*state.now(), "design/home.html").size() == 2);
    }

    // The hand-off's arguments, both ways.
    const std::vector<std::string> arguments = design::open_arguments("/tmp/s.json", "design/home.html");
    CHECK(arguments == (std::vector<std::string>{"--open-session", "/tmp/s.json", "--design", "design/home.html"}));
    const design::OpenRequest asked = design::parse_open_arguments({"mason-agent", "--open-session", "/tmp/s.json", "--design=design/home.html"});
    CHECK(asked.session_file == "/tmp/s.json" && asked.frame == "design/home.html");
    CHECK(design::parse_open_arguments({"mason-agent"}).session_file.empty());
    // Without the app, /design open says so instead of losing the session.
    setenv("MASON_AGENT", "/nonexistent/mason-agent", 1);
    const std::string saved_path = std::getenv("PATH") ? std::getenv("PATH") : "";
    setenv("PATH", "/nonexistent", 1);
    CHECK_THROWS(design::hand_off(store, session, "home.html"));
    setenv("PATH", saved_path.c_str(), 1);
    unsetenv("MASON_AGENT");
    CHECK(std::string(design::kHelpRow) == "/design · /design new · /design open NAME · /design system · /design variants NAME N · /design export NAME png|pdf|svg|html");
}

/// A model whose requests wait at a gate until a second one is in flight, so a test can see helpers run side by side.
/// Each clone is a client of its own: it writes the variant file its task names, then says it is done.
struct GatedModel : ChatModel {
    struct Shared {
        std::mutex lock;
        std::condition_variable wake;
        int in_flight = 0, peak = 0, calls = 0;
    };
    std::shared_ptr<Shared> shared = std::make_shared<Shared>();
    int asked = 0;
    std::string name() const override { return "scripted"; }
    std::unique_ptr<ChatModel> clone() const override {
        auto copy = std::make_unique<GatedModel>();
        copy->shared = shared;
        return copy;
    }
    ModelReply complete(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>&, const std::function<void(const std::string&)>&, const CancelToken&) override {
        {
            std::unique_lock<std::mutex> hold(shared->lock);
            shared->in_flight++;
            shared->calls++;
            shared->peak = std::max(shared->peak, shared->in_flight);
            shared->wake.notify_all();
            shared->wake.wait_for(hold, std::chrono::seconds(5), [&] { return shared->peak >= 2; });
            shared->in_flight--;
        }
        if (asked++ > 0) return say("Wrote it.");
        static const std::regex named("Write (design/home\\.v\\d\\.html)");
        for (const ChatMessage& message : messages) {
            std::smatch found;
            if (std::regex_search(message.content, found, named)) return call("write_file", {{"path", found[1].str()}, {"content", "<h1>" + found[1].str() + "</h1>"}});
        }
        return say("No file was named.");
    }
};

static void test_design_variants_side_by_side() {
    Sandbox box;
    const Workspace workspace(box.project.string());
    box.write("design/home.html", "<meta name=\"mason:frame\" content=\"1440x900\"><h1>Home</h1>");
    SessionStore store(box.home);
    Session session = store.create(workspace.root(), Permission::WorkspaceEdits);
    GatedModel model;
    std::mutex heard;
    std::vector<AgentEvent> events;
    Agent agent(store, model, [](const ApprovalRequest&) { return true; }, [&](const AgentEvent& event) {
        const std::lock_guard<std::mutex> hold(heard);
        events.push_back(event);
    });
    agent.run_variants(session, "design/home.html", 3, "");
    // Two or more model requests were in flight at once: the helpers ran side by side, each on a client of its own.
    CHECK(model.shared->peak >= 2);
    CHECK(model.shared->calls == 6);
    for (const char* file : {"design/home.v2.html", "design/home.v3.html", "design/home.v4.html"}) CHECK(box.read(file) == std::string("<h1>") + file + "</h1>");
    // One request in the session, its helper steps completed, and every file they wrote among its changes.
    const Turn& turn = session.turns.back();
    CHECK(turn.request == "Make 3 variants of design/home.html.");
    CHECK(turn.changes.size() == 3);
    const auto helpers = std::count_if(session.activities.begin() + static_cast<std::ptrdiff_t>(turn.first_activity), session.activities.end(), [](const Activity& item) { return item.tool == "delegate_task" && item.state == "completed"; });
    CHECK(helpers == 3);
    CHECK(session.state == "Completed");
    CHECK(turn.answer == "Drew 3 variants of design/home.html: design/home.v2.html, design/home.v3.html, design/home.v4.html. Pick one with Keep this one.");
    const auto finished = std::count_if(events.begin(), events.end(), [](const AgentEvent& event) { return event.kind == AgentEvent::Kind::ActivityFinished && event.activity.tool == "delegate_task"; });
    CHECK(finished == 3);
}

static void test_design_variants_questions() {
    // The line: whoever comes first is served first, one at a time.
    {
        QuestionLine line;
        std::mutex lock;
        std::vector<int> served;
        int open = 0, most = 0;
        std::vector<std::thread> threads;
        for (int i = 0; i < 8; i++) {
            threads.emplace_back([&, i] {
                const QuestionLine::Place place(line);
                {
                    const std::lock_guard<std::mutex> hold(lock);
                    served.push_back(i);
                    most = std::max(most, ++open);
                }
                std::this_thread::sleep_for(std::chrono::milliseconds(i == 0 ? 400 : 5));
                const std::lock_guard<std::mutex> hold(lock);
                open--;
            });
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }
        for (std::thread& thread : threads) thread.join();
        CHECK(served == (std::vector<int>{0, 1, 2, 3, 4, 5, 6, 7}) && most == 1);
    }

    // Three helpers that each ask before they write: one card at a time, and every answer reaches the helper that asked.
    {
        Sandbox box;
        const Workspace workspace(box.project.string());
        box.write("design/home.html", "<h1>Home</h1>");
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::ReviewEdits);
        GatedModel model;
        std::atomic<int> open{0}, most{0};
        std::vector<std::string> asked;
        Agent agent(store, model, [&](const ApprovalRequest& request) {
            most = std::max(most.load(), ++open);
            asked.push_back(request.subject);
            std::this_thread::sleep_for(std::chrono::milliseconds(60));
            open--;
            return request.subject != "design/home.v3.html";
        }, [](const AgentEvent&) {});
        agent.run_variants(session, "design/home.html", 3, "");
        CHECK(most == 1 && asked.size() == 3);
        CHECK(fs::exists(box.project / "design/home.v2.html") && !fs::exists(box.project / "design/home.v3.html") && fs::exists(box.project / "design/home.v4.html"));
    }

    // Stop while the first card is open: it answers that one, and those that wait are never shown.
    for (int round = 0; round < 8; round++) {
        Sandbox box;
        const Workspace workspace(box.project.string());
        box.write("design/home.html", "<h1>Home</h1>");
        SessionStore store(box.home);
        Session session = store.create(workspace.root(), Permission::ReviewEdits);
        GatedModel model;
        const CancelToken stop = std::make_shared<std::atomic<bool>>(false);
        int asked = 0;
        Agent agent(store, model, [&](const ApprovalRequest&) {
            asked++;
            std::this_thread::sleep_for(std::chrono::milliseconds(60));
            stop->store(true);
            return false;
        }, [](const AgentEvent&) {});
        agent.run_variants(session, "design/home.html", 3, "", stop);
        CHECK(asked == 1 && session.state == "Stopped");
        CHECK(!fs::exists(box.project / "design/home.v2.html") && !fs::exists(box.project / "design/home.v3.html") && !fs::exists(box.project / "design/home.v4.html"));
    }
}
