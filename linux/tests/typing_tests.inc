// docs/design/review-fixes.md §5: letters typed for the next message never answer a question, a pasted text is one message,
// and what was typed is still there afterwards. Nothing here needs a terminal: the bytes come from a text.
#include "../cli/typing.hpp"

namespace {

using typing::Press;

/// The bytes of a terminal; none are left after the last.
struct TypedBytes {
    std::string bytes;
    size_t at = 0;
    int next() { return at < bytes.size() ? static_cast<unsigned char>(bytes[at++]) : -1; }
    Press press() { return typing::read(next(), [this] { return next(); }); }
};
typing::Text typed_text(const std::string& bytes) {
    TypedBytes from{bytes};
    typing::Text text;
    for (Press press = from.press(); press.kind != Press::Kind::None; press = from.press()) text.add(press);
    return text;
}
Press one_press(const std::string& bytes) { return TypedBytes{bytes}.press(); }

/// A question asked at 0, with the times keys are pressed at in milliseconds.
struct AskedAt {
    typing::Text text;
    typing::Question::Clock::time_point start = typing::Question::Clock::now();
    typing::Question question;
    AskedAt(const std::string& keys, const std::string& before = "") : text(before), question(text, keys, start) {}
    char press(const std::string& bytes, int at) { return question.take(one_press(bytes), start + std::chrono::milliseconds(at)); }
};

}  // namespace

static void test_typing_presses() {
    CHECK(typed_text("naïve 日本 👍!").message() == "naïve 日本 👍!");
    CHECK(typed_text("ab\x7f" "c").message() == "ac");
    CHECK(typed_text("a👍\x7f\x7f" "b").message() == "b");
    CHECK(typed_text("one\rtwo\nthree").message() == "one\ntwo\nthree");
    CHECK(one_press("\x1b").kind == Press::Kind::Escape);
    CHECK(one_press("\x1b\x1b").kind == Press::Kind::Escape);
    CHECK(one_press("\x03").kind == Press::Kind::Interrupt);
    CHECK(typed_text("a\x1b[A\x1b[1;5C\x1bOP\x1b[3~b").message() == "ab");
    CHECK(typed_text("a\x1b[200~first\r\nsecond\rthird\n\tfourth\x1b[31m\x1b[201~b").message() == "afirst\nsecond\nthird\n\tfourth[31mb");
    CHECK(typed_text("\x1b[200~the end is missing").message() == "the end is missing");
}

static void test_typing_and_questions() {
    // The words were on their way when the question came: none of their letters answers it.
    AskedAt letters("yan", "make it ");
    for (int i = 0; const char c : std::string("faster, any way you can")) CHECK(letters.press(std::string(1, c), 150 * i++) == 0);
    CHECK(letters.press("y", 23 * 150 + 750) == 'y');
    CHECK(letters.text.message() == "make it faster, any way you can");

    // An answer that came too early counts when it is given again, and was no text.
    AskedAt early("yan");
    CHECK(early.press("Y", 200) == 0);
    CHECK(early.press("y", 1000) == 'y');
    CHECK(early.text.empty());

    // A letter that answers nothing starts the moment again.
    AskedAt other("12");
    CHECK(other.press("x", 900) == 0);
    CHECK(other.press("1", 1200) == 0);
    CHECK(other.press("1", 1950) == '1');
    CHECK(other.text.message() == "x1");

    AskedAt enter("yan", "send this");
    CHECK(enter.press("\r", 100) == 0);
    CHECK(enter.press("n", 1000) == 'n');
    CHECK(enter.text.message() == "send this");

    // Esc declines once the question is in view, Ctrl+C at any time, an arrow or a pasted letter never.
    AskedAt keys("yan");
    CHECK(keys.press("\x1b", 100) == 0);
    CHECK(keys.press("\x1b[A", 900) == 0);
    CHECK(keys.press("\x1b[200~y\x1b[201~", 1700) == 0);
    CHECK(keys.press("\x1b", 2500) == 27);
    CHECK(AskedAt("yan").press("\x03", 10) == 27);
}

static void test_typing_shown() {
    CHECK(typing::Text("short").tail(20) == "short");
    CHECK(typing::Text("one\ntwo").tail(20) == "one two");
    CHECK(typing::Text("one two three").tail(8) == "…o three");
    CHECK(term::columns(typing::Text("日本日本日本日本").tail(8)) <= 8);
    CHECK(typing::Text(std::string("a\x1b[2Kb")).tail(20).find('\x1b') == std::string::npos);

    const auto rows = [](const std::string& text, int width, int height) {
        std::vector<std::string> shown;
        for (const std::string& row : typing::rows_of("> ", text, width, height)) shown.push_back(term::bare(row));
        return shown;
    };
    CHECK(rows("one two", 40, 24) == std::vector<std::string>({"> one two"}));
    CHECK(rows("one\ntwo", 40, 24) == std::vector<std::string>({"> one", "  … two"}));
    const std::vector<std::string> folded = rows(std::string(60, 'a'), 40, 24);
    CHECK(folded.size() == 2);
    CHECK(folded[0] == "> " + std::string(37, 'a'));
    CHECK(folded[1] == std::string(23, 'a'));
    // A text longer than the window shows its end.
    const std::vector<std::string> end = rows(std::string(40 * 30, 'a') + "z", 40, 10);
    CHECK(end.size() == 9);
    CHECK(end.back().back() == 'z');
}

static void test_typing_too_long() {
    Sandbox box;
    SessionStore store(box.home);
    Session session = store.create(Workspace(box.project.string()).root(), Permission::WorkspaceEdits);
    QwenModel model;
    Agent(store, model, nullptr, [](const AgentEvent&) {}).run(session, std::string(17000, 'a'));
    CHECK(session.state == "Failed" && session.turns.empty() && model.seen.empty());
    CHECK(session.detail == "A message has at most 16,000 characters, and this one has 17,000. Put the long part in a file and name the file instead.");
}
