// A chart, diagram, table or other block that can't be read or drawn is shown as its source, and the rest of the reply is
// as usual (docs/design/review-fixes.md §10). The badly written blocks are shared with the other platforms.
#include <random>
#include "numbers.hpp"

namespace {
bool has_line(const std::vector<std::string>& lines, const std::string& line) { return std::find(lines.begin(), lines.end(), line) != lines.end(); }

/// What the app and the terminal do with one block, without a window or a file: read it, lay it out, and check that every
/// place in the drawing is one that can be painted. Whether it was drawn.
bool drawn_or_source(const std::string& language, const std::string& source) {
    using namespace mason::visuals;
    if (language == "chart") {
        const auto chart = drawable_chart(source);
        if (!chart) return false;
        std::string problem;
        for (const double width : {1.0, 120.0, 720.0, 4000.0}) CHECK(paintable(draw_chart(*chart, width, 170)));
        // Preview offers every chart as bars and as a line too.
        for (const char* kind : {"bar", "line", "area"}) {
            Chart other = *chart;
            other.kind = kind;
            CHECK(paintable(draw_chart(other, 820, 300)));
        }
        CHECK(!svg(draw_chart(*chart, 640, 320)).empty() && parse_chart(chart_json(*chart), problem));
        return true;
    }
    if (language == "mermaid") {
        const auto drawing = drawable_diagram(source);
        if (!drawing) return false;
        CHECK(paintable(*drawing) && !svg(*drawing).empty());
        return true;
    }
    if (const auto table = readable_table(source)) {
        const auto chart = chart_from_table(*table);
        CHECK(!chart || paintable(draw_chart(*chart, 720, 170)));
        CHECK(table_lines(*table, true, 60, true).size() > 3);
        return true;
    }
    code_info("```" + language + " path=" + source, source);
    code_info("```" + language, source + ":");
    highlight(source, language);
    named_files(source);
    inline_spans(source);
    return false;
}
}  // namespace

static void test_undrawn_blocks() {
    using namespace mason;
    using namespace mason::visuals;
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "rich-blocks.json"));
    CHECK(shared["blocks"].size() > 20 && std::string(kUndrawn) == "This block could not be drawn.");
    Sandbox box;
    std::string whole = "The start.\n\n";
    for (const json& item : shared["blocks"]) {
        const std::string language = item["language"], source = item["source"];
        const bool drawn = drawn_or_source(language, source);
        // In a reply: the picture's line, or the source in its box with the line under it. The words around it stay.
        const std::string fence = "```" + language + "\n" + source + "\n```";
        const std::vector<std::string> lines = term::rich("Before.\n\n" + fence + "\n\nAfter.\n", box.project.string(), false);
        CHECK(lines.front() == "Before." && lines.back() == "After.");
        CHECK(has_line(lines, "This block could not be drawn.") == (!drawn && (language == "chart" || language == "mermaid")));
        if (!drawn) {
            for (const std::string& line : split(source, '\n')) CHECK(has_line(lines, "│ " + line));
        }
        term::rich(fence, box.project.string(), true, 60);
        whole += fence + "\n\n";
    }
    for (const json& line : shared["text"]["lines"]) {
        const std::string text = line;
        drawn_or_source("", text);
        CHECK(!term::rich(text, box.project.string(), true, 60).empty());
        whole += text + "\n\n";
    }
    // All of them in one reply.
    const std::vector<std::string> lines = term::rich(whole + "The end.\n", box.project.string(), false);
    CHECK(has_line(lines, "The start.") && has_line(lines, "The end."));
    mason::visuals::visuals(whole);
    CHECK(mason::visuals::visuals("```chart\n{oops\n```\n\n```mermaid\nflowchart\n```\n\n| a | b |\n|---|---|\n| 1 | 2 | 3 |\n").empty());

    // A kind of diagram Mason doesn't draw says that; anything else, the one sentence.
    CHECK(std::string(undrawn_note("mermaid", "pie title Pets")) == kNotDrawn && std::string(undrawn_note("mermaid", "flowchart")) == kUndrawn && std::string(undrawn_note("json", "pie")) == kUndrawn);
    CHECK(has_line(term::rich("```mermaid\npie title Pets\n```", box.project.string(), false), kNotDrawn));
}

static void test_block_limits() {
    using namespace mason;
    using namespace mason::visuals;
    const auto chart = [](const std::string& kind, const std::string& values) {
        std::string x;
        for (size_t i = 0; i < split(values, ',').size(); i++) x += (i ? ",\"" : "\"") + std::to_string(i) + "\"";
        return drawn_or_source("chart", "{\"kind\":\"" + kind + "\",\"x\":[" + x + "],\"series\":[{\"name\":\"s\",\"values\":[" + values + "]}]}");
    };
    // Numbers up to 1e15 above and below zero, however far apart or close together.
    for (const char* kind : {"bar", "line", "area", "number"}) {
        CHECK(chart(kind, "1e15,-1e15") && chart(kind, "1e15,1e-300") && chart(kind, "5e-324,0") && chart(kind, "1e-320,2e-320,3e-320") && chart(kind, "0,0") && chart(kind, "-7,-7"));
        CHECK(!chart(kind, "1.001e15") && !chart(kind, "-1e16,1") && !chart(kind, "1e300,-1e300") && !chart(kind, "1e999") && !chart(kind, "99999999999999999999999999") && !chart(kind, "\"9999999999999999999999\""));
    }
    CHECK(drawn_or_source("chart", R"({"kind":"bar","x":["a","b"],"values":["1,200","-3%"]})") && !drawn_or_source("chart", R"({"kind":"bar","x":["a","b","c"],"values":[1,2]})"));
    CHECK(chart("donut", "1e15,1e-300") && chart("donut", "0,3") && !chart("donut", "0,0") && !chart("donut", "-1,3"));
    // From next to nothing to a large number, the change in percent has no number.
    CHECK(chart("number", "1e-300,1e15") && chart("number", "5") && drawn_or_source("chart", R"({"kind":"number","x":["a","b","c","d"],"values":[1,2]})"));
    CHECK(!drawn_or_source("chart", R"({"kind":"number","series":[[],[1]]})") && !drawn_or_source("chart", R"({"kind":["bar"],"type":7,"values":[]})") && drawn_or_source("chart", R"({"kind":null,"type":"line","values":[1,2]})"));
    // Nested deeper than any function could follow: its source. A label that is no text stays empty.
    CHECK(!drawn_or_source("chart", repeated("[", 200000)) && !drawn_or_source("chart", "{\"x\":" + repeated("[", 200000) + repeated("]", 200000) + ",\"values\":[1]}"));
    CHECK(drawn_or_source("chart", "{\"x\":" + repeated("[", 500) + repeated("]", 500) + ",\"values\":[1]}"));
    CHECK(drawn_or_source("chart", "{\"title\":\"" + repeated("long ", 100000) + "\",\"unit\":\"" + repeated("u", 100000) + "\",\"x\":[\"" + repeated("x", 100000) + "\"],\"values\":[1]}"));

    // Diagrams: loops, labels of any length, and more boxes or arrows than a picture can hold.
    CHECK(drawn_or_source("mermaid", "flowchart LR\nA --> B --> C --> A\nC --> C\nB --> A"));
    CHECK(drawn_or_source("mermaid", "flowchart LR\nA[" + repeated("word ", 20000) + "] -- " + repeated("yes ", 10000) + " --> B"));
    CHECK(drawn_or_source("mermaid", "sequenceDiagram\nA->>A: " + repeated("again ", 10000) + "\nA->>B: " + repeated("over ", 10000)));
    std::string chain = "flowchart TD\n", fan = "flowchart LR\n", talk = "sequenceDiagram\n";
    for (int i = 0; i < 20000; i++) chain += "N" + std::to_string(i) + " --> N" + std::to_string(i + 1) + "\n", talk += "A->>B: " + std::to_string(i) + "\n";
    for (int side = 0; side < 2; side++) {
        for (int i = 0; i < 5000; i++) fan += (i ? " & " : "") + std::string(side ? "b" : "a") + std::to_string(i);
        fan += side ? "\n" : " --> ";
    }
    const double seconds = seconds_for([&] {
        CHECK(!drawn_or_source("mermaid", chain) && !drawn_or_source("mermaid", fan) && !drawn_or_source("mermaid", talk));
        CHECK(!drawn_or_source("mermaid", "flowchart TD\n" + repeated("A --> ", 200000) + "A"));
    });
    if (seconds > 10) std::cout << "  note: diagrams that are too large took " << seconds << " s\n";
    CHECK(seconds < 60);
    // A chain a picture holds is drawn from top to bottom, each box under the one before it.
    std::string short_chain = "flowchart TD\n";
    for (int i = 0; i < 60; i++) short_chain += "N" + std::to_string(i) + " --> N" + std::to_string(i + 1) + "\n";
    const auto drawing = drawable_diagram(short_chain);
    CHECK(drawing);
    if (drawing) {
        std::vector<double> tops;
        for (const Shape& shape : drawing->shapes) {
            if (shape.type == Shape::Type::Rect) tops.push_back(shape.y);
        }
        CHECK(tops.size() == 61 && std::is_sorted(tops.begin(), tops.end()) && std::adjacent_find(tops.begin(), tops.end()) == tops.end());
    }

    // Tables: a short row is filled up, a long one can't be placed, and lines without the row of dashes are text.
    const auto padded = readable_table("| a | b | c |\n|---|:-:|--:|\n| 1 |\n| 2 | x | 3 |\n");
    CHECK(padded && padded->rows.size() == 2 && padded->rows[0] == std::vector<std::string>({"1", "", ""}) && padded->rows[1][2] == "3");
    CHECK(!readable_table("| a | b |\n|---|---|\n| 1 | 2 | 3 |\n") && !readable_table("| a | b |\n|---|---|\n| 1 | 2 |\n| 3 | 4 | 5 |\n") && !readable_table("| a | b |\n|---|---|---|\n| 1 | 2 |\n"));
    CHECK(meant_as_table("| a | b |\n|---|---|\n| 1 | 2 | 3 |") && !meant_as_table("| just a line\n| and one more") && !meant_as_table("| - |  |a"));
    const TableData bars{{"a", "b|c"}, {{"x|y", "2"}}, {}};
    const auto again = readable_table(table_markdown(bars));
    CHECK(again && again->headers == bars.headers && again->rows == bars.rows);
    Sandbox box;
    const std::vector<std::string> uneven = term::rich("Before.\n\n| a | b |\n|---|---|\n| 1 | 2 | 3 |\n\nAfter.", box.project.string(), false);
    CHECK(has_line(uneven, "┌─ Table") && has_line(uneven, "│ | 1 | 2 | 3 |") && has_line(uneven, "This block could not be drawn.") && uneven.back() == "After.");
    CHECK(term::rich("| just a line\n| and one more", box.project.string(), false) == std::vector<std::string>({"| just a line", "| and one more"}));
    const std::string long_table = "| n | v |\n|---|---|\n" + repeated("| 1 | 2 |\n", 3000);
    CHECK(readable_table(long_table) && readable_table(long_table)->rows.size() == tables::kMostRows && !chart_from_table(*readable_table(long_table)));
    CHECK(!chart_from_table(*readable_table("| a | b |\n|---|---|\n| x | 99999999999999999999 |\n| y | 1 |")));

    // A number after a file's name that is no line leaves the file.
    CodeInfo info = code_info("```text", "See `logs/app.log:20261223101500`:");
    CHECK(info.path == "logs/app.log" && info.first == 0 && info.last == 0 && info.label() == "logs/app.log");
    info = code_info("```js path=src/a.js:99999999999999999999-88888888888888888888", "");
    CHECK(info.path == "src/a.js" && info.first == 0 && info.last == 0);
    info = code_info("```js path=src/a.js:12-99999999999999999999", "");
    CHECK(info.path == "src/a.js" && info.first == 12 && info.last == 12);
    CHECK(code_info("```ts src/cart.ts#L99999999999999999999", "").path == "src/cart.ts");

    // Counts in a command's output that no test run has.
    Activity ran;
    ran.tool = "run_command";
    ran.state = "failed";
    ran.result = "exit 99999999999999999999\nRan 99999999999999999999 tests in 1.0s\n\nFAILED (failures=99999999999, errors=3)\n";
    scenes::command(ran);
    ran.result = "exit 1\nRan 12 tests in 1.0s\n\nFAILED (failures=2147483647, errors=2147483647)\n";
    const scenes::CommandSummary summary = scenes::command(ran);
    CHECK(summary.exit_code == 1 && summary.passed == 0 && summary.failed == 2147483647);
    ran.result = "exit 1\nRan 12 tests in 1.0s\n\nFAILED (failures=2, errors=1)\n";
    CHECK(scenes::command(ran).passed == 9 && scenes::command(ran).failed == 3);
}

/// Blocks no one would write: the shared ones and good ones with parts taken out, doubled, mixed and replaced. The seed is
/// fixed, so a failure comes back the same.
static void test_scrambled_blocks() {
    using namespace mason;
    const json shared = json::parse(read_file(fs::path(MASON_SHARED_SOURCE) / "tests" / "rich-blocks.json"));
    std::vector<std::pair<std::string, std::string>> known = {
        {"chart", R"({"kind":"bar","title":"Sales","x":["Jan","Feb"],"series":[{"name":"s","values":[1,2]},{"name":"t","values":[3,"4,000"]}],"unit":"$"})"},
        {"chart", R"({"kind":"donut","x":["a","b"],"values":[1,2]})"},
        {"chart", R"({"kind":"number","value":42,"note":"up"})"},
        {"mermaid", "flowchart LR\nA[Cart] --> B{Paid?}\nB -- yes --> C(Ship)\nB -. no .-> A & D\nC ==> D"},
        {"mermaid", "sequenceDiagram\nparticipant B as Browser\nB->>S: GET\nS-->>B: 200\nB->>B: wait"},
        {"", "| Month | Revenue |\n|---|---|\n| Jan | 4,200 |\n| Feb | 51% |"},
        {"js", "const a = `x`; // src/app.js:12-14"},
    };
    for (const json& item : shared["blocks"]) {
        if (item["source"].get<std::string>().size() < 2000) known.push_back({item["language"], item["source"]});
    }
    const std::vector<std::string> parts = {"1e999", "-1e15", "1e16", "0", "-0", "1e-320", "null", "true", "[]", "{}", "[[", "\"\"", "\"x\"", ",", ":", "{", "}", "[", "]", "(", ")", "|", "|---|", "\n", " ", "-->", "&", "---", "-.->", "==>", "->>", "A",
                                            "B & C", "%%", "\"", "'", "`", "\\", "*", "_", "é", "\xff", std::string(1, '\0'), "99999999999999999999", ":12-13", "kind", "values", "series", "x"};
    std::mt19937 random(20261223);
    const auto below = [&](size_t count) { return static_cast<size_t>(random()) % count; };
    size_t drawn = 0;
    const int rounds = 20000;
    for (int round = 0; round < rounds; round++) {
        auto [language, source] = known[below(known.size())];
        for (size_t change = 1 + below(6); change > 0; change--) {
            const size_t at = below(source.size() + 1), length = std::min(source.size() - at, below(12));
            switch (below(5)) {
                case 0: source.erase(at, length); break;
                case 1: source.insert(at, source.substr(at, length)); break;
                case 2: source.insert(at, parts[below(parts.size())]); break;
                case 3: source.replace(at, length, parts[below(parts.size())]); break;
                default: {
                    const std::string& other = known[below(known.size())].second;
                    source.insert(at, other.substr(below(other.size() + 1), below(40)));
                }
            }
        }
        if (below(10) == 0) language = known[below(known.size())].first;
        try {
            drawn += drawn_or_source(language, source);
        } catch (const std::exception& error) {
            CHECK(!"a block stopped its reply");
            std::cout << "  round " << round << " (" << language << "): " << error.what() << "\n" << source << "\n";
            break;
        }
    }
    // Most are broken, and enough are not: both ways are tried.
    CHECK(drawn > static_cast<size_t>(rounds) / 20 && drawn < static_cast<size_t>(rounds) * 19 / 20);
}
