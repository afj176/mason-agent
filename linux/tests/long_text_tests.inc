// Long lines, long code blocks and rows of dashes (docs/design/review-fixes.md §25): what reads files, pages, commands'
// output and replies takes them in steps. The patterns find what the standard library's matcher finds, without its
// calls inside calls, so a line can be as long as it likes.
#include <random>
#include "rx.hpp"

namespace {
struct TriedPattern {
    const char* text;
    bool any_case = false;
};
/// Patterns as Mason writes them: every construct it uses, in the shapes they come in.
const TriedPattern kTriedPatterns[] = {
    {R"re(^\s*\d+(\t|: ))re"}, {R"re(,\s*([}\]]))re"}, {R"re(\.html?\b|\b(web ?pages?|sites?|css|html)\b)re", true}, {R"re(\\n(?:[ \t]{2,}|<))re"},
    {R"re((?:https://github\.com/|git@github\.com:)([\w.-]+/[\w.-]+?)(?:\.git)?/?)re", true}, {R"re(^([^_]+)_(?=\1)|[-_]gguf$)re"},
    {R"re(url\(\s*(?:"([^"')]+)"|'([^"')]+)'|([^"')]+))\s*\))re", true}, {R"re(<script\b[\s\S]*?(</script\s*>|$))re", true}, {R"re(<[^>]*\bclass\s*=\s*["'][^"']*\bhero\b[^"']*["'][^>]*>)re", true},
    {R"re((?:gb|gigabytes?)(?![\w-]))re", true}, {R"re(<function=([A-Za-z0-9_.\-]+)>([\s\S]*?)(?:</function>|$))re"}, {R"re(<parameter=([A-Za-z0-9_.\-]+)>\n?([\s\S]*?)\n?</parameter>)re"},
    {R"re(```[A-Za-z_]*\s*\n([\s\S]*?)```)re"}, {R"re(\[CALL\]([\s\S]*?)(?=\[CALL\]|$))re"}, {R"re(^\s*([.#]?[A-Za-z][\w-]*(?:[\s>+~:.#-]+[\w-]+)*)\s*\{\s*$)re"},
    {R"re((?:function\s+|def\s+|fn\s+)([A-Za-z_$][\w$]*))re"}, {R"re(^(?:pub(?:\([a-z]+\))?\s+)?(?:async\s+)?(?:fn|struct|enum)\s+([A-Za-z_][A-Za-z0-9_]*))re"},
    {R"re((^|[^A-Z0-9])(IQ\d_[A-Z]+|Q\d_K_(?:XXL|XL|[SML])|Q\d_K|Q\d_\d)(?![A-Z0-9]))re"}, {R"re((-\d+-of-\d+)?\.gguf$)re", true}, {R"re(\.[A-Za-z0-9]{1,8}(:\d+(-\d+)?)?$)re"},
    {R"re((?:.*/)?build/.*)re"}, {R"re([^/]*\.log)re"}, {R"re((\w)\1|(\d+)-\2)re"}, {R"re(\b(\w+)\s+\1\b)re", true}, {R"re((a|ab)(c|bcd)(d*))re"}, {R"re((\w*?)(\d+)$)re"}, {R"re(^$|^\s+$)re"}, {R"re([^\x00-\x7f]|\u0061\x62)re"},
};
/// Parts of texts a pattern is about: its own words and signs, and a few that belong to none.
std::vector<std::string> parts_of(const std::string& pattern) {
    std::vector<std::string> parts = {"a", "Z", "_", "-", "0", "42", " ", "\"", "'", ">", "<", "/", ".", ":", "\n", "x", "\t"};
    std::string word;
    const auto end_word = [&] { if (!word.empty()) parts.push_back(word); word.clear(); };
    for (size_t i = 0; i < pattern.size(); i++) {
        const char c = pattern[i];
        if (std::isalnum(static_cast<unsigned char>(c)) && (i == 0 || pattern[i - 1] != '\\')) { word += c; continue; }
        end_word();
        if (c != '\\' && !std::isalnum(static_cast<unsigned char>(c))) parts.push_back(std::string(1, c));
    }
    end_word();
    return parts;
}
template <class Match>
std::string places(const Match& match) {
    std::string out;
    for (size_t i = 0; i < match.size(); i++) out += match[i].matched ? std::to_string(match.position(i)) + "+" + std::to_string(match.length(i)) + " " : "- ";
    return out;
}
double seconds_for(const std::function<void()>& work) {
    const auto start = std::chrono::steady_clock::now();
    work();
    return std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
}
std::string message_of(const std::string& pattern) {
    try {
        rx::regex read(pattern);
    } catch (const rx::regex_error& error) {
        return error.what();
    }
    return "";
}
}  // namespace

void test_patterns() {
    // The same places as the standard library, group by group, for texts short enough for it. The seed is fixed.
    std::mt19937 dice(20261223);
    const auto roll = [&](size_t below) { return dice() % below; };
    int different = 0;
    for (const TriedPattern& tried : kTriedPatterns) {
        const std::regex known(tried.text, tried.any_case ? std::regex::ECMAScript | std::regex::icase : std::regex::ECMAScript);
        const rx::regex ours(tried.text, tried.any_case ? rx::regex::icase : rx::regex::ECMAScript);
        const std::vector<std::string> parts = parts_of(tried.text);
        for (int round = 0; round < 250; round++) {
            std::string text;
            for (size_t length = roll(30); text.size() < length;) text += parts[roll(parts.size())];
            std::string a, b;
            std::smatch theirs;
            rx::smatch mine;
            if (std::regex_search(text, theirs, known)) a = "first " + places(theirs);
            if (rx::regex_search(text, mine, ours)) b = "first " + places(mine);
            if (std::regex_match(text, theirs, known)) a += "whole " + places(theirs);
            if (rx::regex_match(text, mine, ours)) b += "whole " + places(mine);
            for (std::sregex_iterator it(text.begin(), text.end(), known), end; it != end; ++it) a += "then " + places(*it);
            for (rx::sregex_iterator it(text.begin(), text.end(), ours), end; it != end; ++it) b += "then " + places(*it);
            a += std::regex_replace(text, known, "<$1|$&>");
            b += rx::regex_replace(text, ours, "<$1|$&>");
            CHECK(rx::regex_search(text, ours) == std::regex_search(text, known));
            CHECK(rx::regex_match(text, ours) == std::regex_match(text, known));
            if (a == b) continue;
            different++;
            if (different <= 5) std::cerr << "  /" << tried.text << "/ on " << json(text).dump() << "\n    library " << json(a).dump() << "\n    Mason   " << json(b).dump() << "\n";
        }
    }
    CHECK(different == 0);

    // A text is read by its characters, whatever they take in bytes; a byte that is no UTF-8 is one of its own.
    CHECK(rx::regex_match("h\u00e9\u00e9", rx::regex("^.{3}$")));
    CHECK(rx::regex_match("\u00e9", rx::regex("[^x]")) && rx::regex_match("\u65e5\u672c", rx::regex("[\u65e5\u672c]+")) && !rx::regex_match("\u65e5", rx::regex("[\u672c]")));
    CHECK(rx::regex_match("\U0001F43B", rx::regex(".")) && rx::regex_match("\xff\xfe", rx::regex("..")));
    CHECK(rx::regex_match("STRASSE", rx::regex("strasse", rx::regex::icase)) && !rx::regex_match("STRASSE", rx::regex("strasse")));
    // A { that begins no count is text, as in most tools a person knows.
    CHECK(rx::regex_search("if (x) {", rx::regex("\\) {")) && rx::regex_search("a{,3}", rx::regex("a{,3}")));
    // What is wrong with a pattern, for the person who wrote it.
    CHECK(message_of("(a") == "a ( is not closed" && message_of("a)") == "a ) has no ( before it" && message_of("[a") == "a [ is not closed");
    CHECK(message_of("*a") == "a * has nothing before it to repeat" && message_of("[z-a]") == "a range in [ ] is the wrong way round" && message_of("a{3,1}") == "a count in { } is the wrong way round");
    CHECK(message_of("a\\") == "it ends with a \\" && message_of("(?<name>a)") == "after (? only : = and ! are known" && !message_of("((a{1000}){1000})").empty());
    CHECK(message_of(std::string(100'000, '(')) == "too many groups inside each other");

    // Patterns that try every way of splitting a run of characters are done in one pass.
    const std::string row(100'000, 'a');
    CHECK(seconds_for([&] {
        CHECK(!rx::regex_match(row + "!", rx::regex("(a+)+")));
        CHECK(!rx::regex_search(row, rx::regex("^(\\w*a)*b")));
        CHECK(!rx::regex_search(row, rx::regex("(a|aa)+$b")));
    }) < 5);
    // Only a look ahead or an earlier group's text can make a search longer than its text: it gives up in the end.
    const size_t limit = rx::work_limit;
    rx::work_limit = 3'000'000;
    CHECK(seconds_for([&] { CHECK(!rx::regex_search(row, rx::regex("(a+)+\\1b"))); }) < 5);
    CHECK(seconds_for([&] { CHECK(!rx::regex_search(row, rx::regex("a(?=a*b)"))); }) < 5);
    rx::work_limit = limit;
    CHECK(rx::regex_search("one two two", rx::regex("(\\w+) \\1")) && !rx::regex_search("one two", rx::regex("(\\w+) \\1")));
    // An earlier group that took no part stands for an empty text.
    CHECK(rx::regex_match("b", rx::regex("(a)?b\\1")) && rx::regex_match("aba", rx::regex("(a)?b\\1")) && !rx::regex_match("ab", rx::regex("(a)?b\\1")));
}

void test_long_lines() {
    constexpr size_t kLong = 10'000'000;
    const std::string line(kLong, 'x'), dashes(kLong, '-'), spaces(kLong, ' ');
    // The matcher alone: what is repeated, looked for and put back over one line of 10 MB.
    CHECK(seconds_for([&] {
        rx::smatch match;
        CHECK(rx::regex_search("```\n" + line, rx::regex("```[\\s\\S]*")));
        const std::string block = "```js\n" + line + "\n```";
        CHECK(rx::regex_search(block, match, rx::regex(R"(```[A-Za-z_]*\s*\n([\s\S]*?)```)")) && match.length(1) == static_cast<std::ptrdiff_t>(kLong + 1));
        CHECK(!rx::regex_search(dashes, rx::regex(R"(^\s*([.#]?[A-Za-z][\w-]*(?:[\s>+~:.#-]+[\w-]+)*)\s*\{\s*$)")));
        CHECK(!rx::regex_search("a" + dashes, rx::regex(R"(^\s*([.#]?[A-Za-z][\w-]*(?:[\s>+~:.#-]+[\w-]+)*)\s*\{\s*$)")));
        CHECK(rx::regex_replace(spaces + "}", rx::regex(R"(\s*\})"), "}") == "}");
    }) < 60);

    // A reply with a long code block, and a call after it.
    const std::vector<ToolSpec> tools = {{"read_file", "", json::object()}};
    CHECK(recover_tool_calls("Here is the file.\n```\n" + line + "\n```\nDone.", tools).empty());
    const auto calls = recover_tool_calls("```\n" + line + "\n```\n<tool_call>\n{\"name\": \"read_file\", \"arguments\": {\"path\": \"" + std::string(1'000'000, 'p') + "\"}}\n</tool_call>", tools);
    CHECK(calls.size() == 1 && calls.front().name == "read_file" && calls.front().arguments.size() > 1'000'000);
    CHECK(recover_tool_calls("```\n" + dashes + "\n```", tools).empty());
    // The same reply as the app and the command line show it.
    const std::string reply = "# Result\n\n" + line + " `" + line + "`\n\n```js\nconst a = \"" + line + "\";\n```\n\n| a | b |\n|---|---|\n| " + line + " | 2 |\n\n" + dashes + "\n\nSee [" + line + "](docs/a.md) and ![" + line + "](a.png).";
    CHECK(seconds_for([&] {
        visuals::visuals(reply);
        visuals::pictures(reply);
        visuals::named_files(reply);
        visuals::inline_spans(reply);
        visuals::plain_inline("**" + line + "**");
        visuals::highlight("const a = \"" + line + "\"; // " + dashes, "js");
        const auto named = visuals::code_info("```js path=" + line + ":18-22", line);
        CHECK(named.first == 18 && named.last == 22 && named.path.size() == kLong && named.language == "js");
        CHECK(visuals::tables(reply).size() == 1);
    }) < 60);

    // A search in a project without ripgrep: files of one long line, as bundlers write them, and the user's own pattern.
    Sandbox box;
    box.write("bundle/app.js", "var a=1;" + std::string(1'900'000, 'x') + ";const needle = 42;" + std::string(100'000, 'y'));
    box.write("bundle/rule.css", "/*" + std::string(1'900'000, '-') + "*/ .needle { color: red }");
    const Workspace workspace(box.project);
    Workspace::use_ripgrep = false;
    const auto lines_with = [&](const std::string& pattern) {
        Workspace::Grep query;
        query.pattern = pattern;
        query.regex = true;
        query.limit = 50;
        std::set<std::string> found;
        for (const auto& hit : workspace.grep(query)) if (hit.match) found.insert(hit.path);
        return found;
    };
    CHECK(seconds_for([&] {
        CHECK(lines_with("needle\\s*=\\s*\\d+") == std::set<std::string>{"bundle/app.js"});
        CHECK((lines_with("(x|y|-|\\*)+.*needle") == std::set<std::string>{"bundle/app.js", "bundle/rule.css"}));
        CHECK(lines_with("^(?:[^;]*;)*const (\\w+)") == std::set<std::string>{"bundle/app.js"});
        CHECK(lines_with("(x+x+)+z").empty() && lines_with("(--)+\\w").empty());
        CHECK(lines_with("(.)\\1\\1 needle").empty());
    }) < 60);
    Workspace::use_ripgrep = true;
    // What else reads the project's files.
    repository_map::outline(workspace);
    CHECK(!keep::hunks("a\n", "a\n" + line + "\n").empty());

    // A page and its styles, with values that never end.
    box.write("page/index.html", "<html><head><link rel=\"stylesheet\" href=\"a.css\"><link rel='icon' href='" + std::string(500'000, 'i') + "'></head><body style=\"background:url(" + std::string(500'000, 'u') + "\"><a href=\"b.html\" title=\"" + std::string(500'000, 't') + "\">" + std::string(300'000, 'w') + "</a><img src='" + std::string(100'000, 's') + "'>");
    box.write("page/a.css", "a{background:url('" + std::string(1'000'000, 'd') + ")} b{background:url(pic.png)} " + std::string(500'000, '-'));
    box.write("page/pic.png", "\x89PNG");
    const std::string page = design::standalone_html(workspace, "page/index.html");
    CHECK(page.find("b{background:url(\"data:image/png;base64,") != std::string::npos && page.find("<a href=\"b.html\"") != std::string::npos);
    const std::string tag = "<div style='color: red; background: " + std::string(1'000'000, 'b') + "' id=\"a\">";
    CHECK(design::with_style(tag, "color", "blue").rfind("<div style='color: blue; background: b", 0) == 0);
    CHECK(design::with_style("<div style=\"color: red\">", "margin", "0") == "<div style=\"color: red; margin: 0\">");

    // A command that prints one long line, and why it failed.
    const std::string printed = line + "\nfatal: unable to access 'https://example.com/a.git/': Could not resolve host: example.com\n" + dashes;
    const auto why = step_out::cause("git fetch", printed, box.project.string());
    CHECK(why && why->internet && why->host == "example.com");
    CHECK(sandbox::refused_paths(line + ": /" + line + ": Read-only file system", {}).size() <= 1);
    Activity ran;
    ran.tool = "run_command";
    ran.state = "failed";
    ran.result = "exit 1\n" + line + "\n3 failed, 4 passed in 0.12s\n" + dashes;
    CHECK(scenes::command(ran).exit_code == 1);
}

void test_where_long_lines_wrap() {
    using mason::visuals::unbroken;
    const auto times = [](const std::string& piece, int count) {
        std::string text;
        for (int i = 0; i < count; i++) text += piece;
        return text;
    };
    // At words: ordinary text of any length, an address, and scripts that are written without spaces.
    CHECK(!unbroken("") && !unbroken("One word.") && !unbroken(times("one two three ", 20'000)) && !unbroken(times(std::string(900, 'a') + "\n", 50)));
    CHECK(!unbroken("See https://example.com/" + std::string(900, 'q') + " for more.") && !unbroken(times("漢字", 5'000)) && !unbroken(times("한국어", 5'000)));
    // At any character: rows of dashes, bars and dots, and one long word anywhere in the text. Characters are counted, not bytes.
    CHECK(unbroken(std::string(1'001, '-')) && !unbroken(std::string(1'000, '-')) && unbroken(times("─", 1'001)) && !unbroken(times("─", 1'000)));
    CHECK(unbroken("Before.\n\n" + std::string(60'000, 'a') + "\n\nAfter.") && unbroken(times("é", 1'001)) && !unbroken(times("é", 1'000)));
    CHECK(seconds_for([&] { CHECK(unbroken(times("one two three ", 700'000) + std::string(2'000, '='))); }) < 5);
}

void test_rows_of_dashes() {
    // What a changed part is called, from its lines: a comment's rule or title, a query's comment, a style and an
    // ordinary line. The same names on the Mac.
    const auto name_of = [](const std::string& line) {
        const auto parts = keep::hunks("a\n", "a\n" + line + "\n");
        return parts.empty() ? std::string() : parts.front().what;
    };
    CHECK(seconds_for([&] {
        CHECK(name_of(std::string(100'000, '-')) == "New lines");
        CHECK(name_of("a" + std::string(100'000, '-')) == "New lines");
        CHECK(name_of("a" + std::string(100'000, '-') + " {").rfind("Style a-", 0) == 0);
        CHECK(name_of("a " + std::string(50'000, '-') + "b {").rfind("Style a -", 0) == 0);
    }) < 5);
    CHECK(name_of("--- title ---") == "New lines" && name_of("/* ---- title ---- */") == "New lines" && name_of("<!-- ---- title ---- -->") == "New lines");
    CHECK(name_of("-- sql comment") == "New lines" && name_of("# x") == "New lines" && name_of("total = a - b") == "New lines");
    CHECK(name_of(".card > .title {") == "Style .card > .title" && name_of("a:hover {") == "Style a:hover" && name_of("main-nav--open li {") == "Style main-nav--open li");
    CHECK(name_of("const total = 3;") == "total" && name_of("def add(a, b):") == "Function add");
}
