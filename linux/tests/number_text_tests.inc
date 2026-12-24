// Numbers in files, pages, commands and drawings have a point, whatever the system's language
// (docs/design/review-fixes.md §25), and none of them can stop what reads it.
#include <clocale>
#include <locale>
#include "generation.hpp"
#include "numbers.hpp"

namespace {
/// A language that writes 1240.5 as 1.240,5, while this lives: for C++'s streams always, and for the C library when the
/// computer has such a language installed.
struct CommaLanguage {
    struct Comma : std::numpunct<char> {
        char do_decimal_point() const override { return ','; }
        char do_thousands_sep() const override { return '.'; }
        std::string do_grouping() const override { return "\3"; }
    };
    std::string before = std::setlocale(LC_ALL, nullptr);
    std::locale streams = std::locale::global(std::locale(std::locale::classic(), new Comma));
    CommaLanguage() {
        for (const char* name : {"de_DE.UTF-8", "de_DE.utf8", "fr_FR.UTF-8", "es_ES.UTF-8"}) {
            if (std::setlocale(LC_NUMERIC, name)) break;
        }
    }
    ~CommaLanguage() {
        std::locale::global(streams);
        std::setlocale(LC_ALL, before.c_str());
    }
};
}  // namespace

static void test_numbers_in_text() {
    using namespace mason;
    CHECK(fixed_text(0.8, 2) == "0.80" && fixed_text(1240.55, 1) == "1240.5" && fixed_text(1e15, 0) == "1000000000000000" && fixed_text(1e308, 0).size() == 309);
    CHECK(decimal_text(0.8, 2) == "0.8" && decimal_text(1240, 2) == "1240" && decimal_text(-0.001, 2) == "0" && decimal_text(-2.5, 1) == "-2.5");
    CHECK(whole_number("0042") == 42 && whole_number("2147483647") == 2147483647 && !whole_number("2147483648") && !whole_number("99999999999999999999") && !whole_number("") && !whole_number("4 ") && !whole_number("x"));
    CHECK(decimal_number(" +1.5px") == 1.5 && decimal_number(".5") == 0.5 && decimal_number("-3") == -3 && !decimal_number(".") && !decimal_number("") && !decimal_number("px") && !decimal_number("1e999") && !decimal_number("nan") &&
          !decimal_number("inf"));

    const CommaLanguage language;
    std::ostringstream told;
    told << 1240.5;
    CHECK(told.str() == "1.240,5");  // the language is in use
    CHECK(fixed_text(1240.5, 1) == "1240.5" && decimal_text(1240.5, 2) == "1240.5" && decimal_number("12.5") == 12.5);
    // A knob: read from a frame, moved, and written back.
    const std::vector<design::Knob> knobs = design::frame_knobs(":root { --wide: 1240.5px; /* knob: Width, 0.5–1440.5px */ --calm: 0.25; /* knob: Calm */ }");
    CHECK(knobs.size() == 2 && knobs[0].min == 0.5 && knobs[0].max == 1440.5 && knobs[1].value == "0.25");
    CHECK(design::knob_number("1240.5px") == std::pair(1240.5, std::string("px")) && design::knob_number(" -0.25 ") == std::pair(-0.25, std::string()) && !design::knob_number("1px 2px") && !design::knob_number("#fff"));
    CHECK(design::knob_text(1240, "px") == "1240px" && design::knob_text(0.85, "") == "0.85" && design::knob_text(1.5, "rem") == "1.5rem");
    // Colours and sizes a page names, whatever they look like.
    CHECK(design::hex_colour("rgba(12.6, 0, 255, 0.5)") == "#0c00ff" && design::hex_colour("rgba(1, 2, 3, 0.0)") == "transparent" && design::hex_colour("rgb(., 999999999999999999999, 1.2.3)") == "#00ff01");
    // Settings that go to a model's server.
    Sandbox box;
    ModelEndpoint endpoint;
    endpoint.url = "http://127.0.0.1:1/v1";
    endpoint.model = "test";
    CHECK(generation::command("temperature 0.7", endpoint, box.home).find(" is 0.7 for test.") != std::string::npos);
    CHECK(generation::values(endpoint, box.home).at("temperature") == 0.7 && generation::body(endpoint, box.home).dump().find("0.7") != std::string::npos);
    CHECK(parse_context_size("1.5m") == 1572864);
    // A chart's labels, and the numbers in its picture.
    CHECK(tables::number("$1,240.50") == 1240.5 && visuals::format_value(1240.5, "$") == "$1.2k" && visuals::format_value(12.5, "%") == "12.5%");
    std::string problem;
    const auto chart = visuals::parse_chart(R"({"kind":"line","x":["a","b","c"],"values":[1.5,2.25,3]})", problem);
    CHECK(chart && visuals::chart_json(*chart).find("2.25") != std::string::npos);
    if (chart) {
        const std::string picture = visuals::svg(visuals::draw_chart(*chart, 700, 300));
        CHECK(picture.find("width=\"700\" height=\"300\"") != std::string::npos && !rx::regex_search(picture, rx::regex(R"re(="\d+,\d+")re")));
    }
}
