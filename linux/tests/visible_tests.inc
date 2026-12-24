// Text from a model or a project on a terminal (docs/design/review-fixes.md §22): it can't change what stands there, and
// the question for a command shows all of it.
#include <fcntl.h>

static void test_visible_text() {
    CHECK(visible::text("a\x1b[2Kb\rc") == "a␛[2Kb␍c" && visible::text("one\r\ntwo\n\tthree") == "one\r\ntwo\n\tthree" && visible::text(std::string("\0\a\b\x7f", 4)) == "␀␇␈␡");
    CHECK(visible::text("a\u202eb\u2069c\u009bd") == "a<U+202E>b<U+2069>c<U+009B>d" && visible::text("x\r") == "x␍");
    // Bytes that are no text show as such, and take nothing after them along.
    CHECK(visible::text("a\xff\x1b[mb") == "a\ufffd␛[mb" && visible::text("\xe2\x1b[m") == "\ufffd␛[m" && visible::text("\xc2") == "\ufffd");
    const std::string plain = "né e\u0301 \U0001f469\u200d\U0001f4bb 👍🏽 שלום \u200fעולם\u200e مرحبا 日本語 \u00a0 \ufeff ← “q”";
    CHECK(visible::text(plain) == plain && visible::text("") == "");
    CHECK(visible::line("a\nb\tc\r\nd\x1b") == "a␊b c␊d␛");
    // In a line of JSON each is JSON's own escape: whoever reads it gets the text as it was.
    const json said = {{"text", "a\u202eb\u009bc\x7f né 日本語\n"}};
    const std::string line = visible::json(said.dump());
    CHECK(line == "{\"text\":\"a\\u202eb\\u009bc\\u007f né 日本語\\n\"}" && json::parse(line) == said && visible::text(line) == line);
    std::string all;
    for (gunichar c = 0; c < 0x3000; c++) {
        char bytes[8] = {};
        all.append(bytes, static_cast<size_t>(g_unichar_to_utf8(c, bytes)));
    }
    bool left = false;
    const std::string shown = visible::text(all);
    for (const char* at = shown.c_str(); *at; at = g_utf8_next_char(at)) {
        const gunichar c = g_utf8_get_char(at);
        left = left || (g_unichar_iscntrl(c) && c != '\n' && c != '\t') || (c >= 0x202a && c <= 0x202e) || (c >= 0x2066 && c <= 0x2069);
    }
    CHECK(!left);
    CHECK(visible::part("日本語", 3) == "日本語" && visible::part("日本語", 2) == "日本\n… 1 more character" && visible::part(std::string(30, 'x'), 10) == "xxxxxxxxxx\n… 20 more characters");

    // Wrapped for a question: every line fits, and put together again nothing is missing.
    const auto together = [](const std::string& text, int width) {
        std::string whole;
        for (const std::string& line : term::fold(text, width)) whole += whole.empty() ? line : line.substr(2);
        return whole;
    };
    const auto fits = [](const std::string& text, int width) {
        const std::vector<std::string> lines = term::fold(text, width);
        return std::all_of(lines.begin(), lines.end(), [&](const std::string& line) { return term::columns(line) <= width + 1; });
    };
    std::string words;
    for (int i = 0; i < 90; i++) words += (i ? " word" : "word") + std::to_string(i);
    const std::string solid = std::string(333, 'x') + "; rm -rf build";
    CHECK(together(words, 40) == words && fits(words, 40) && together(solid, 30) == solid && fits(solid, 30));
    CHECK(term::fold("one\r\n\r\ntwo\x1b", 20) == (std::vector<std::string>{"one", "", "two␛"}) && term::fold("", 20) == std::vector<std::string>{""});
    CHECK(term::fold("日本語日本語", 6) == (std::vector<std::string>{"日本語", "  日本", "  語"}));
    CHECK(term::clip("a\x1b[2Kb", 3) == "a␛…" && term::cut("\u202e" "abc", 9) == "<U+202E>…" && term::columns("\u202e") == 8);

    // Mason's colours, and nobody else's.
    const std::string mark = "\ue123";
    CHECK(visible::print(mark + "[31mred" + mark + "[0m \x1b[31mnot\x1b[2K", mark) == "\x1b[31mred\x1b[0m ␛[31mnot␛[2K");
    CHECK(visible::print(mark + "[2K" + mark + "[1A" + mark + "]0;x" + mark, mark) == mark + "[2K" + mark + "[1A" + mark + "]0;x" + mark);
}

/// What a call prints, without the codes that make a terminal show it all at once.
static std::string printed_by(const std::function<void()>& work) {
    Sandbox box;
    const fs::path file = box.base / "printed";
    std::cout.flush();
    std::fflush(stdout);
    const int kept = dup(1), into = open(file.c_str(), O_CREAT | O_TRUNC | O_WRONLY | O_CLOEXEC, 0600);
    dup2(into, 1);
    close(into);
    work();
    std::fflush(stdout);
    dup2(kept, 1);
    close(kept);
    return replace_all(replace_all(read_file(file), "\x1b[?2026h", ""), "\x1b[?2026l", "");
}

static void test_terminal_output() {
    const std::string given = "\x1b]0;title\a\x1b[1A\r\u202eok", seen = "␛]0;title␇␛[1A␍<U+202E>ok";
    CHECK(printed_by([&] { term::line(term::bold + given + term::reset); }) == "\x1b[1m" + seen + "\x1b[0m\n");
    CHECK(printed_by([&] { term::write(given); }) == seen && printed_by([&] { term::raw_text(given); }) == seen);
    // The moves of the cursor are Mason's own.
    CHECK(printed_by([&] { term::overwrite(given, 3); }) == "\r\x1b[2K" + seen + "\x1b[3D" && printed_by([&] { term::rewrite_above(2, given); }) == "\x1b[2A\r\x1b[2K" + seen + "\x1b[2B\r");
    CHECK(printed_by([&] { term::screen({given}); }) == "\x1b[H" + seen + "\x1b[K\x1b[J");
    CHECK(printed_by([&] { int drawn = 0; term::draw({given}, drawn); }) == "\r\x1b[2K" + seen + "\r\n");
    term::detail::rows = {given};
    term::detail::status = given;
    const std::string region = term::detail::draw_region();
    term::detail::rows.clear();
    term::detail::status.clear();
    term::detail::draw_region();
    CHECK(region.find(seen + "\x1b[0m\r\n\x1b[2m" + seen + "\x1b[0m") != std::string::npos && region.find("\x1b]") == std::string::npos);
    // Windows line breaks stay what they are: whole, cut into lines, and cut in two as they stream.
    CHECK(printed_by([] { term::line("a\r\nb\r"); term::line(term::dim + "c\r" + term::reset); }) == "a\nb\n\x1b[2mc\x1b[0m\n");
    CHECK(printed_by([] { term::raw_text("a\r"); term::raw_text("\nb\r"); term::raw_text("c\r"); term::raw_text("\n"); }) == "a\r\nb␍c\r\n");
    // An answer: its own codes show, in text, in code and in a table, which stays in line.
    const std::vector<std::string> answer = term::rich("**a**\x1b[2J\n\n```\nx\x1b[8m\n```\n\n| a\u202e | b |\n|---|---|\n| x | y |\n", "", true, 60);
    const std::string whole = join(answer, "\n");
    const std::string read = term::bare(whole);
    CHECK(whole.find('\x1b') == std::string::npos && read.find("␛[2J") != std::string::npos && read.find("x␛[8m") != std::string::npos);
    std::set<int> wide;
    for (const std::string& line : answer) {
        const std::string words = term::bare(line);
        for (const char* end : {"┐", "│", "┤", "┘"}) {
            if (ends_with(words, end)) wide.insert(term::columns(line));
        }
    }
    CHECK(wide.size() == 1 && read.find("│ a<U+202E> │ b │") != std::string::npos);
}

static void test_background_question() {
    // A background run is answered from the list, so its question is all there: the end of a long command too, and a line
    // break that would end a comment.
    Sandbox box;
    const Workspace workspace(box.project.string());
    const bool made = shell::run("git init -q . && git add . && git -c user.name=t -c user.email=t@t.invalid commit -qm start", workspace, false).exit_code == 0;
    CHECK(made);
    if (!made) return;
    const ModelEndpoint endpoint{"http://127.0.0.1:1", "m", ""};
    const auto bg = [&](const std::string& words) { return background::bg_command(words, workspace, endpoint, Permission::ReviewEdits, "/bin/true", box.home); };
    const std::string first = "echo " + std::string(300, 'a') + " # fine", command = first + "\necho \x1b[2Kthe end";
    const std::string id = background::start("/bin/true", workspace, "Say it.", endpoint, Permission::ReviewEdits, box.home);
    ScriptedModel model;
    model.replies = {call("run_command", {{"command", command}}), say("Then not.")};
    std::thread worker([&] { background::work(id, box.home, &model); });
    const auto asked = [&] { return background::status(id, box.home).state == background::kNeedsOk; };
    for (int i = 0; i < 500 && !asked(); i++) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    CHECK(asked());
    if (asked()) {
        CHECK(starts_with(bg(""), "1  Needs your OK · " + first + "␊echo ␛[2Kthe end  ·  Say it.\n"));
        CHECK(bg("open 1").find("\n" + command + "\n") != std::string::npos);
        bg("deny 1");
    } else {
        background::cancel(id, box.home);
    }
    worker.join();
}
