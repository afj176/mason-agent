// What is typed in the terminal while Mason works or asks something (docs/design/review-fixes.md §5). It is text for the
// next message until it is sent: a question takes none of it, and what is left goes back to the prompt.
#pragma once
#include <chrono>
#include <functional>
#include <optional>
#include <string>
#include <vector>

#include "terminal.hpp"

namespace typing {

/// What arrived from the keyboard: a character, a whole pasted text, or a key.
struct Press {
    enum class Kind { None, Text, Enter, Erase, Escape, Interrupt, Other } kind = Kind::None;
    std::string text;
    int key = 0;  ///< The key's byte; 0 for a pasted text and for keys that send more than one.
};

/// The text between the marks a terminal puts around a paste. Its line ends become line breaks, and nothing a terminal acts
/// on stays. `next` gives a byte, or -1 after a tenth of a second without one.
template <typename Next>
std::string pasted(Next next) {
    static const std::string end = "\x1b[201~";
    std::string text;
    // A second without a byte: the closing mark was lost.
    for (int quiet = 0; quiet < 10;) {
        const int byte = next();
        if (byte < 0) { quiet++; continue; }
        quiet = 0;
        text += static_cast<char>(byte);
        if (!mason::ends_with(text, end)) continue;
        text.resize(text.size() - end.size());
        break;
    }
    text = mason::replace_all(mason::replace_all(text, "\r\n", "\n"), "\r", "\n");
    std::erase_if(text, [](char c) { return (static_cast<unsigned char>(c) < 32 && c != '\n' && c != '\t') || c == 127; });
    return text;
}

/// One press. `first` is its first byte, or -1 for none; `next` gives the bytes after it as above.
template <typename Next>
Press read(int first, Next next) {
    using Kind = Press::Kind;
    if (first < 0) return {};
    if (first == 3) return {Kind::Interrupt, "", first};
    if (first == 13 || first == 10) return {Kind::Enter, "", first};
    if (first == 127 || first == 8) return {Kind::Erase, "", first};
    if (first == 27) {
        int code = next();
        if (code < 0 || code == 27) return {Kind::Escape, "", first};
        if (code != '[' && code != 'O') return {Kind::Other, "", 0};
        // An arrow or a function key, or the mark in front of a pasted text.
        std::string parameters;
        while ((code = next()) >= 0x20 && code <= 0x3F) parameters += static_cast<char>(code);
        if (code == '~' && parameters == "200") return {Kind::Text, pasted(next), 0};
        return {Kind::Other, "", 0};
    }
    if (first < 32 && first != 9) return {Kind::Other, "", first};
    std::string text(1, static_cast<char>(first));
    for (int more = first >= 0xF0 ? 3 : first >= 0xE0 ? 2 : first >= 0xC0 ? 1 : 0; more > 0; more--) {
        const int byte = next();
        if (byte < 0) break;
        text += static_cast<char>(byte);
    }
    return {Kind::Text, text, first};
}

class Text {
public:
    Text() = default;
    explicit Text(const std::string& start) : text_(start) {}
    bool empty() const { return text_.empty(); }
    size_t size() const { return text_.size(); }
    const std::string& whole() const { return text_; }
    void clear() { text_.clear(); }
    /// As a message: without the blanks and line breaks around it.
    std::string message() const { return mason::trim(text_); }

    /// Enter is a line break, Backspace takes the last character back, and a key that writes nothing is left out.
    void add(const Press& press) {
        if (press.kind == Press::Kind::Text) text_ += press.text;
        else if (press.kind == Press::Kind::Enter) text_ += '\n';
        else if (press.kind == Press::Kind::Erase) {
            while (!text_.empty() && (static_cast<unsigned char>(text_.back()) & 0xC0) == 0x80) text_.pop_back();
            if (!text_.empty()) text_.pop_back();
        }
    }

    /// Its end on one line of at most `columns` columns.
    std::string tail(int columns) const {
        const std::string line = mason::visible::line(mason::replace_all(text_, "\n", " "));
        int used = 0;
        const char* at = line.data() + line.size();
        while (at > line.data()) {
            const char* const before = g_utf8_prev_char(at);
            used += term::columns_of(g_utf8_get_char(before));
            // One column is for the sign that says there is more.
            if (used > columns || (used == columns && before > line.data())) return "…" + std::string(at);
            at = before;
        }
        return line;
    }

    /// Takes back what was typed from a place on when it is one key and nothing else.
    void forget(size_t from, char key) {
        for (size_t i = from; i < text_.size(); i++) {
            if (text_[i] != '\n' && std::tolower(static_cast<unsigned char>(text_[i])) != key) return;
        }
        text_.resize(std::min(from, text_.size()));
    }

private:
    std::string text_;
};

/// The keys of one question. They are text for the next message until the question has been in view for 0.7 seconds without
/// another key; then the first one that answers counts. An answer that came too early and was given again was no text.
class Question {
public:
    using Clock = std::chrono::steady_clock;
    static constexpr std::chrono::milliseconds kMoment{700};
    /// `answers` are the keys that answer, in lower case. Esc always does.
    Question(Text& text, std::string answers, Clock::time_point now) : text_(text), answers_(std::move(answers)), before_(text.size()), last_(now) {}

    bool in_view(Clock::time_point now) const { return now - last_ >= kMoment; }

    /// The answer this press gives, or 0 when it was text. Esc gives 27, and so does Ctrl+C, at any time.
    char take(const Press& press, Clock::time_point now) {
        const bool counts = in_view(now);
        last_ = now;
        if (press.kind == Press::Kind::Interrupt) return 27;
        const bool escape = press.kind == Press::Kind::Escape;
        const char key = escape || press.kind == Press::Kind::Text ? static_cast<char>(std::tolower(press.key)) : 0;
        if (!counts || key == 0 || (!escape && answers_.find(key) == std::string::npos)) {
            text_.add(press);
            return 0;
        }
        text_.forget(before_, key);
        return key;
    }

private:
    Text& text_;
    std::string answers_;
    size_t before_;
    Clock::time_point last_;
};

/// The prompt with the text typed so far, in rows of a window. A text longer than the window shows its end.
inline std::vector<std::string> rows_of(const std::string& prompt, const std::string& text, int width, int height) {
    // In a narrow window the prompt is only its sign, so there is room for the text.
    std::vector<std::string> rows{term::columns(prompt) + 20 > width ? term::paint(term::accent + term::bold, "› ") : prompt};
    int used = term::columns(rows[0]);
    const std::string words = mason::replace_all(mason::visible::text(text), "\t", "    ");
    for (const char* at = words.c_str(); *at; at = g_utf8_next_char(at)) {
        const int wide = term::columns_of(g_utf8_get_char(at));
        if (*at == '\n') {
            rows.push_back(term::paint(term::dim, "  … "));
            used = 4;
            continue;
        }
        if (used + wide > width - 1) {
            rows.emplace_back();
            used = 0;
        }
        rows.back().append(at, static_cast<size_t>(g_utf8_next_char(at) - at));
        used += wide;
    }
    if (static_cast<int>(rows.size()) >= height) rows.erase(rows.begin(), rows.end() - std::max(1, height - 1));
    return rows;
}

/// What is typed for the next message. There is one terminal, so there is one.
inline Text message;
inline const std::string later = "for your next message", sends = "Enter sends";
/// It on the status line, with a word about where it goes.
inline std::string message_line(const std::string& note = later) {
    if (message.empty()) return "";
    return "  " + term::paint(term::accent + term::bold, "›") + " " + message.tail(std::max(20, term::width() - 10 - static_cast<int>(note.size()))) + term::paint(term::dim, "  · " + note);
}

/// Keys one by one until `term::raw(false)`. The terminal marks a pasted text, so its line breaks are told from Enter.
inline void listen() {
    term::raw(true);
    term::mark_pastes();
}
/// The next press while listening, waiting at most `ms` milliseconds for one.
inline Press press(int ms) { return read(term::key_within(ms), [] { return term::key(); }); }
/// Whether an Enter just read is a line break of a pasted text that has no marks: the next line is there at once.
inline bool more_follows(int ms = 25) {
    pollfd input{0, POLLIN, 0};
    return poll(&input, 1, ms) > 0;
}

/// Whether more came with a line that was just read at the prompt, as with a pasted text of several lines. Keys are read one
/// by one then.
inline bool came_with_more() {
    if (!term::interactive) return false;
    term::raw(true);
    if (more_follows()) return true;
    term::raw(false);
    return false;
}

/// The answer to the question in view, while listening: one of `answers`, 27 for Esc and Ctrl+C, or 0 once `stopped` says so.
inline char answer(const std::string& answers, const std::function<bool()>& stopped) {
    Question question(message, answers, Question::Clock::now());
    while (!stopped()) {
        const Press pressed = press(100);
        if (pressed.kind == Press::Kind::None) continue;
        if (const char key = question.take(pressed, Question::Clock::now())) return key;
    }
    return 0;
}

/// The answer to a question given as a line. One that came too early and was given again was no text for the next message.
inline std::string answered(const std::string& line) {
    if (mason::to_lower(message.message()) == mason::to_lower(line)) message.clear();
    return line;
}

/// The same moment for a question that is answered with a line: Enter pressed for something else doesn't answer it.
/// `below`: the question's line has ended, so what is typed meanwhile shows under it.
inline void comes_into_view(bool below = false) {
    if (!term::interactive) return;
    listen();
    Question question(message, "", Question::Clock::now());
    while (!question.in_view(Question::Clock::now())) {
        const Press pressed = press(50);
        if (pressed.kind == Press::Kind::None) continue;
        question.take(pressed, Question::Clock::now());
        if (below) term::set_status(message_line());
    }
    if (below) term::set_status("");
    term::raw(false);
}

/// The prompt with `start` typed already: Backspace, Ctrl+U and Esc edit it, Enter sends, Ctrl+C or Ctrl+D leaves it.
/// `hint` gives what shows dim behind it. Nothing is returned once `ending` says that Mason ends.
inline std::optional<std::string> edit(const std::string& prompt, const std::string& start, const std::function<bool()>& ending,
                                       const std::function<std::string(const std::string&)>& hint = [](const std::string&) { return std::string(); }) {
    Text text(start);
    size_t drawn = 1;
    const auto draw = [&] {
        winsize size{};
        ioctl(1, TIOCGWINSZ, &size);
        const std::vector<std::string> rows = rows_of(prompt, text.whole(), size.ws_col > 0 ? size.ws_col : 80, size.ws_row > 0 ? size.ws_row : 24);
        term::redraw(rows, hint(text.whole()), drawn);
    };
    listen();
    draw();
    bool ended = false;
    while (!(ended = ending())) {
        const Press pressed = press(100);
        if (pressed.kind == Press::Kind::None) continue;
        if (pressed.kind == Press::Kind::Enter && !more_follows()) break;
        if (pressed.kind == Press::Kind::Interrupt || pressed.key == 4) { text.clear(); break; }
        if (pressed.kind == Press::Kind::Escape || pressed.key == 21) text.clear();
        else text.add(pressed);
        // Text that arrives at once is drawn once.
        if (!more_follows(0)) draw();
    }
    term::raw(false);
    if (ended) return std::nullopt;
    term::line();
    return text.message();
}

}  // namespace typing
