// Styled terminal output with one transient status line, and single-key input for approvals and stopping a run.
// Falls back to plain text when output is not a terminal or NO_COLOR is set.
#pragma once
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <string>
#include <utility>
#include <vector>
#include <ctime>
#include <glib.h>
#include <poll.h>
#include <sys/ioctl.h>
#include <termios.h>
#include <unistd.h>

#include <filesystem>
#include <optional>

#include "chat.hpp"
#include "live.hpp"
#include "pixel_icon.hpp"
#include "theme.hpp"
#include "util.hpp"
#include "visible.hpp"
#include "visuals.hpp"

namespace term {

inline const bool styled = isatty(1) && (!std::getenv("NO_COLOR") || !*std::getenv("NO_COLOR"));
inline const bool interactive = isatty(0) && isatty(1);

/// Stands in Mason's own colours for the escape character until they are printed (docs/design/review-fixes.md §22): a
/// character for private use, another one on every start, so no text from a model or a project can know it.
inline const std::string mark = [] {
    char bytes[8] = {};
    g_unichar_to_utf8(static_cast<gunichar>(0xE000 + g_random_int_range(0, 0x1900)), bytes);
    return std::string(bytes);
}();
/// A style by its codes: "1" is bold, "38;2;R;G;B" a colour.
inline std::string style(const std::string& codes) { return mark + "[" + codes + "m"; }
/// What every text goes through on its way out: Mason's styles, and nothing else a terminal acts on. The moves of the
/// cursor are added after it.
inline std::string shown(const std::string& text) { return mason::visible::print(text, mark); }

inline const std::string reset = style("0");
inline const std::string bold = style("1");
inline const std::string dim = style("2");
inline const std::string italic = style("3");
/// The theme family's accent; use_theme sets it from the family saved in appearance.json.
inline std::string accent = style("38;2;180;184;255");
inline const std::string green = style("38;2;120;200;140");
inline const std::string red = style("38;2;240;120;120");
inline const std::string yellow = style("38;2;230;190;110");
inline const std::string cyan = style("38;2;130;190;220");

inline std::string paint(const std::string& look, const std::string& text) { return styled && !text.empty() ? look + text + reset : text; }

inline int width() {
    winsize size{};
    if (ioctl(1, TIOCGWINSZ, &size) == 0 && size.ws_col > 0) return std::min(std::max<int>(size.ws_col, 40), 200);
    return 100;
}
inline std::string clip(const std::string& text, int limit) {
    // A sign can be longer than the character it stands for.
    const std::string whole = mason::visible::text(text);
    if (limit < 2 || static_cast<int>(mason::utf8_length(whole)) <= limit) return whole;
    return mason::utf8_prefix(whole, static_cast<size_t>(limit - 1)) + "…";
}
/// Someone else's words without anything a terminal would act on: no control, format or line break characters.
inline std::string plain(const std::string& text) {
    char* valid = g_utf8_make_valid(text.data(), static_cast<gssize>(text.size()));
    std::string out;
    for (const char* at = valid; *at; at = g_utf8_next_char(at)) {
        const GUnicodeType type = g_unichar_type(g_utf8_get_char(at));
        if (type == G_UNICODE_CONTROL || type == G_UNICODE_FORMAT || type == G_UNICODE_LINE_SEPARATOR || type == G_UNICODE_PARAGRAPH_SEPARATOR) continue;
        out.append(at, static_cast<size_t>(g_utf8_next_char(at) - at));
    }
    g_free(valid);
    return out;
}
/// Text without its colours.
inline std::string bare(const std::string& styled_text) {
    const std::string start = mark + "[";
    std::string out;
    size_t from = 0;
    for (size_t at = styled_text.find(start); at != std::string::npos; at = styled_text.find(start, from)) {
        out.append(styled_text, from, at - from);
        const size_t end = styled_text.find('m', at);
        if (end == std::string::npos) return out;
        from = end + 1;
    }
    return out.append(styled_text, from, std::string::npos);
}
inline int columns_of(gunichar c) { return g_unichar_iszerowidth(c) ? 0 : g_unichar_iswide(c) ? 2 : 1; }
/// The width of text, styled or not, in columns of the terminal.
inline int columns(const std::string& text) {
    const std::string words = bare(mason::visible::text(text));
    int count = 0;
    for (const char* at = words.c_str(); *at; at = g_utf8_next_char(at)) count += columns_of(g_utf8_get_char(at));
    return count;
}
/// Plain text cut to a width in columns.
inline std::string cut(const std::string& text, int width) {
    const std::string whole = mason::visible::text(text);
    if (columns(whole) <= width) return whole;
    if (width < 1) return "";
    std::string out;
    int used = 0;
    for (const char* at = whole.c_str(); *at; at = g_utf8_next_char(at)) {
        used += columns_of(g_utf8_get_char(at));
        if (used > width - 1) break;
        out.append(at, static_cast<size_t>(g_utf8_next_char(at) - at));
    }
    return out + "…";
}
/// Text, styled or not, filled to a width. Text that is too long loses its colour with its end.
inline std::string fill(const std::string& text, int width) {
    const std::string fits = columns(text) > width ? cut(bare(text), width) : text;
    return fits + std::string(static_cast<size_t>(std::max(0, width - columns(fits))), ' ');
}
/// "21 Dec".
inline std::string short_date(std::time_t when) {
    std::tm local{};
    localtime_r(&when, &local);
    char date[32];
    std::strftime(date, sizeof date, "%e %b", &local);
    return mason::trim(date);
}
/// Breaks text into lines of at most `columns` characters at spaces; a word longer than a line stays whole.
inline std::vector<std::string> wrap(const std::string& text, int columns) {
    std::vector<std::string> lines;
    std::string current;
    for (const std::string& word : mason::split(text, ' ', false)) {
        if (!current.empty() && static_cast<int>(mason::utf8_length(current) + 1 + mason::utf8_length(word)) > columns) {
            lines.push_back(current);
            current.clear();
        }
        current += (current.empty() ? "" : " ") + word;
    }
    if (!current.empty()) lines.push_back(current);
    return lines;
}
/// The lines of someone else's text, as they are shown.
inline std::vector<std::string> lines_of(const std::string& text) { return mason::split(mason::replace_all(mason::visible::text(text), "\r\n", "\n"), '\n'); }
/// All of a text in lines of at most `width` columns, broken at a blank where there is one. Nothing is left out, and a line
/// that goes on is indented.
inline std::vector<std::string> fold(const std::string& text, int width) {
    std::vector<std::string> lines;
    for (const std::string& line : lines_of(text)) {
        size_t from = 0;
        while (true) {
            const std::string lead = from > 0 ? "  " : "";
            size_t at = from, blank = 0;
            int used = static_cast<int>(lead.size());
            while (at < line.size()) {
                const char* const here = line.c_str() + at;
                const int wide = *here == '\t' ? 8 : columns_of(g_utf8_get_char(here));
                if (used + wide > width && at > from) break;
                if (*here == ' ') blank = at;
                used += wide;
                at += static_cast<size_t>(g_utf8_next_char(here) - here);
            }
            if (at >= line.size()) {
                lines.push_back(lead + line.substr(from));
                break;
            }
            const size_t end = line[at] == ' ' ? at + 1 : blank > from ? blank + 1 : at;
            lines.push_back(lead + line.substr(from, end - from));
            from = end;
        }
    }
    return lines;
}
inline std::string pad(const std::string& text, size_t columns) {
    const std::string whole = mason::visible::text(text);
    const size_t length = mason::utf8_length(whole);
    return length >= columns ? whole : whole + std::string(columns - length, ' ');
}
inline std::string left_pad(const std::string& text, size_t columns) { return text.size() >= columns ? text : std::string(columns - text.size(), ' ') + text; }
/// Right-aligns text to `columns` characters, counting multi-byte characters such as ● once.
inline std::string right_align(const std::string& text, size_t columns) {
    const size_t length = mason::utf8_length(text);
    return length >= columns ? text : std::string(columns - length, ' ') + text;
}
inline int height() {
    winsize size{};
    if (ioctl(1, TIOCGWINSZ, &size) == 0 && size.ws_row > 0) return size.ws_row;
    return 24;
}
/// The selected cell of a picker: accent background with the family's on-accent text.
inline std::string selected = style("1;48;2;180;184;255;38;2;21;27;48");
inline const std::string inverse = style("7");

/// The theme family chosen in Mason Agent's Appearance or with /theme (appearance.json), used for the accent colour.
inline const mason::theme::Family* family = &mason::theme::default_family();

/// A light terminal background gets the family's light-mode accent. COLORFGBG ("15;0") is the only widely set
/// hint; without it the terminal is taken to be dark, as most are.
inline bool light_background() {
    const char* colors = std::getenv("COLORFGBG");
    if (!colors || !*colors) return false;
    const std::string text = colors;
    const std::string last = text.substr(text.rfind(';') == std::string::npos ? 0 : text.rfind(';') + 1);
    return last == "7" || last == "15";
}

inline std::string rgb_code(uint32_t c) { return std::to_string((c >> 16) & 0xFF) + ";" + std::to_string((c >> 8) & 0xFF) + ";" + std::to_string(c & 0xFF); }

inline void use_theme(const mason::theme::Family& chosen) {
    family = &chosen;
    const mason::theme::Tokens& tokens = chosen.tokens(!light_background());
    accent = style("38;2;" + rgb_code(tokens.accent));
    selected = style("1;48;2;" + rgb_code(tokens.accent) + ";38;2;" + rgb_code(tokens.on_accent));
}

/// The app icon drawn with half blocks (two pixel rows per line) in 24-bit colour, one string per line.
/// Empty when colour is off or the terminal is narrower than 80 columns.
inline std::vector<std::string> picture() {
    std::vector<std::string> lines;
    if (!styled || width() < 80) return lines;
    auto rgb = [](const char* hex) { return std::to_string(std::stoi(std::string(hex, 2), nullptr, 16)) + ";" + std::to_string(std::stoi(std::string(hex + 2, 2), nullptr, 16)) + ";" + std::to_string(std::stoi(std::string(hex + 4, 2), nullptr, 16)); };
    for (int row = 0; row < pixel_icon::size / 2; row++) {
        std::string line;
        const char* top = pixel_icon::pixels[row * 2];
        const char* bottom = pixel_icon::pixels[row * 2 + 1];
        for (int x = 0; x < pixel_icon::size; x++) {
            const char* upper = top + x * 6;
            const char* lower = bottom + x * 6;
            const bool upper_clear = upper[0] == '.', lower_clear = lower[0] == '.';
            if (upper_clear && lower_clear) line += reset + " ";
            else if (lower_clear) line += reset + style("38;2;" + rgb(upper)) + "▀";
            else if (upper_clear) line += reset + style("38;2;" + rgb(lower)) + "▄";
            else line += style("38;2;" + rgb(upper)) + style("48;2;" + rgb(lower)) + "▀";
        }
        lines.push_back(line + reset);
    }
    return lines;
}

namespace detail {
inline std::mutex lock;
/// The transient lines under the output: rows (tools still running), then the status line.
inline std::vector<std::string> rows;
inline std::string status;
inline bool raw_on = false;
inline bool pastes_marked = false;
inline bool cursor_hidden = false;
/// Half a line break at the end of what streamed last.
inline std::string half;
inline termios saved{};
inline void put(const std::string& text) {
    std::fwrite(text.data(), 1, text.size(), stdout);
    std::fflush(stdout);
}
/// One redraw is one write; a terminal that knows synchronized output shows it all at once.
inline void put_frame(const std::string& text) {
    if (!styled) { put(text); return; }
    put("\x1b[?2026h" + text + "\x1b[?2026l");
}
inline size_t region_lines() { return rows.size() + (status.empty() ? 0 : 1); }
/// Moves to the first transient line and clears from there down.
inline std::string clear_region() {
    const size_t count = region_lines();
    if (count == 0) return "";
    return "\r" + (count > 1 ? "\x1b[" + std::to_string(count - 1) + "A" : std::string()) + "\x1b[J";
}
/// Draws the transient lines, leaving the cursor at the end of the last one; the cursor is hidden while they show.
inline std::string draw_region() {
    std::string out;
    const bool any = region_lines() > 0;
    if (any && !cursor_hidden) { out += "\x1b[?25l"; cursor_hidden = true; }
    if (!any && cursor_hidden) { out += "\x1b[?25h"; cursor_hidden = false; }
    for (size_t i = 0; i < rows.size(); i++) out += shown(rows[i] + reset) + (i + 1 < rows.size() || !status.empty() ? "\r\n" : "");
    if (!status.empty()) out += shown(dim + status + reset);
    return out;
}
}  // namespace detail

/// Writes a complete line above the transient lines.
inline void line(const std::string& text = "") {
    std::lock_guard<std::mutex> guard(detail::lock);
    // In raw mode the terminal no longer turns "\n" into a new line at column one.
    const std::string newline = detail::raw_on ? "\r\n" : "\n";
    std::string whole = mason::replace_all(text, "\r\n", "\n");
    // Text that was cut into lines keeps the first half of a Windows line break at the end of each.
    for (const std::string& end : {std::string("\r"), "\r" + reset}) {
        if (mason::ends_with(whole, end)) whole.erase(whole.size() - end.size(), 1);
    }
    std::string out = detail::clear_region();
    out += shown(mason::replace_all(whole, "\n", newline)) + newline;
    out += detail::draw_region();
    detail::put_frame(out);
}
/// Writes text without a newline and removes the transient lines; used for prompts.
inline void write(const std::string& text) {
    std::lock_guard<std::mutex> guard(detail::lock);
    std::string out = detail::clear_region();
    detail::rows.clear();
    detail::status.clear();
    out += detail::draw_region();
    detail::put_frame(out + shown(text));
}
/// Replaces the transient status line; an empty value removes it. Ignored when output is not a terminal.
inline void set_status(const std::string& text) {
    if (!styled) return;
    std::lock_guard<std::mutex> guard(detail::lock);
    const std::string next = clip(mason::replace_all(text, "\n", " "), width() - 1);
    if (next == detail::status) return;
    std::string out = detail::clear_region();
    detail::status = next;
    detail::put_frame(out + detail::draw_region());
}
/// Replaces the rows above the status line (each already styled and fitted to the width); redrawn only on a change.
inline void set_rows(const std::vector<std::string>& rows) {
    if (!styled) return;
    std::lock_guard<std::mutex> guard(detail::lock);
    if (rows == detail::rows) return;
    std::string out = detail::clear_region();
    detail::rows = rows;
    detail::put_frame(out + detail::draw_region());
}
/// Writes text straight through, for output that is not a terminal (an answer as it streams). The first half of a line
/// break waits for the second; alone it would show as a carriage return.
inline void raw_text(const std::string& text) {
    std::lock_guard<std::mutex> guard(detail::lock);
    std::string whole = std::exchange(detail::half, "") + text;
    if (mason::ends_with(whole, "\r")) {
        whole.pop_back();
        detail::half = "\r";
    }
    detail::put(shown(whole));
}

/// Says what went wrong, on the error output.
inline void problem(const std::string& text) { std::fputs((mason::visible::text(text) + "\n").c_str(), stderr); }

/// Raw mode delivers each key as it is pressed, without echo, and Ctrl+C as a key instead of a signal.
inline void raw(bool on) {
    if (!isatty(0)) return;
    std::lock_guard<std::mutex> guard(detail::lock);
    if (on && !detail::raw_on) {
        if (tcgetattr(0, &detail::saved) != 0) return;
        termios current = detail::saved;
        current.c_lflag &= ~static_cast<tcflag_t>(ECHO | ICANON | ISIG);
        current.c_cc[VMIN] = 0;
        current.c_cc[VTIME] = 1;
        tcsetattr(0, TCSANOW, &current);
        detail::raw_on = true;
    } else if (!on && detail::raw_on) {
        tcsetattr(0, TCSANOW, &detail::saved);
        detail::raw_on = false;
        if (std::exchange(detail::pastes_marked, false)) detail::put("\x1b[?2004l");
        if (detail::cursor_hidden) {
            detail::cursor_hidden = false;
            detail::put("\x1b[?25h");
        }
    }
}
/// Has the terminal put marks around a pasted text until raw mode ends.
inline void mark_pastes() {
    std::lock_guard<std::mutex> guard(detail::lock);
    if (!styled || !detail::raw_on || detail::pastes_marked) return;
    detail::pastes_marked = true;
    detail::put("\x1b[?2004h");
}
/// One key in raw mode, or -1 after a tenth of a second with none.
inline int key() {
    unsigned char byte = 0;
    return read(0, &byte, 1) == 1 ? byte : -1;
}
inline void drain_keys() { while (key() >= 0) {} }
/// One key in raw mode, waiting at most `ms` milliseconds, so a run's status redraws at its own pace.
inline int key_within(int ms) {
    if (!isatty(0)) {
        usleep(static_cast<useconds_t>(ms) * 1000);
        return -1;
    }
    pollfd input{0, POLLIN, 0};
    if (poll(&input, 1, ms) <= 0) return -1;
    return key();
}

/// Keys beyond single bytes, as `read_key` returns them.
enum Key : int { kNoKey = -1, kEnter = 10, kUp = 1001, kDown, kLeft, kRight, kEscape, kHome, kEnd, kPageUp, kPageDown };
/// One key in raw mode, with arrow keys and Esc told apart, or kNoKey after a tenth of a second with none.
/// Page up and down, Home and End only when `pages` asks for them.
inline int read_key(bool pages = false) {
    const int first = key();
    if (first == 13 || first == 10) return kEnter;
    if (first != 27) return first;
    const int second = key();
    if (second < 0) return kEscape;
    if (second != '[' && second != 'O') { drain_keys(); return kNoKey; }
    int code = key();
    const int number = code;
    // Modified arrows send parameters first, such as ESC [ 1 ; 5 C.
    while (code >= '0' && code <= ';') code = key();
    switch (code) {
        case 'A': return kUp;
        case 'B': return kDown;
        case 'C': return kRight;
        case 'D': return kLeft;
        case 'H': if (pages) return kHome; break;
        case 'F': if (pages) return kEnd; break;
        case '~':
            if (!pages) break;
            if (number == '5') return kPageUp;
            if (number == '6') return kPageDown;
            if (number == '1' || number == '7') return kHome;
            if (number == '4' || number == '8') return kEnd;
            break;
        default: break;
    }
    drain_keys();
    return kNoKey;
}

/// Takes the whole window, or gives it back with what was on it.
inline void full_screen(bool on) {
    if (!styled) return;
    std::lock_guard<std::mutex> guard(detail::lock);
    detail::cursor_hidden = on;
    detail::put(on ? "\x1b[?1049h\x1b[?25l\x1b[2J" : "\x1b[?25h\x1b[?1049l");
}
/// Draws a full screen from its first line, in one write and without scrolling.
inline void screen(const std::vector<std::string>& lines) {
    std::lock_guard<std::mutex> guard(detail::lock);
    std::string frame = "\x1b[H";
    for (size_t i = 0; i < lines.size(); i++) frame += (i > 0 ? "\r\n" : "") + shown(lines[i]) + "\x1b[K";
    detail::put_frame(frame + "\x1b[J");
}

/// Draws a block of lines in place: the block drawn before (`drawn` lines, ending where the cursor is) is replaced.
inline void draw(const std::vector<std::string>& lines, int& drawn) {
    std::lock_guard<std::mutex> guard(detail::lock);
    std::string out = drawn > 0 ? "\x1b[" + std::to_string(drawn) + "A" : "";
    for (const std::string& text : lines) out += "\r\x1b[2K" + shown(text) + "\r\n";
    const int extra = drawn - static_cast<int>(lines.size());
    for (int i = 0; i < extra; i++) out += "\r\x1b[2K\r\n";
    if (extra > 0) out += "\x1b[" + std::to_string(extra) + "A";
    drawn = static_cast<int>(lines.size());
    detail::put(out);
}
/// Replaces the line `up` lines above the cursor and puts the cursor back.
inline void rewrite_above(int up, const std::string& text) {
    std::lock_guard<std::mutex> guard(detail::lock);
    detail::put("\x1b[" + std::to_string(up) + "A\r\x1b[2K" + shown(text) + "\x1b[" + std::to_string(up) + "B\r");
}
/// Replaces the `drawn` rows that end where the cursor is, and leaves the cursor behind the last one; `hint` is dim behind it.
inline void redraw(const std::vector<std::string>& rows, const std::string& hint, size_t& drawn) {
    std::lock_guard<std::mutex> guard(detail::lock);
    std::string out = (drawn > 1 ? "\x1b[" + std::to_string(drawn - 1) + "A" : "") + "\r\x1b[J";
    for (size_t i = 0; i < rows.size(); i++) out += (i > 0 ? "\r\n" : "") + shown(rows[i]);
    if (!hint.empty()) out += shown(paint(dim, hint)) + "\x1b[" + std::to_string(columns(hint)) + "D";
    drawn = rows.size();
    detail::put_frame(out);
}
/// Replaces the line the cursor is on, without a newline, and puts the cursor `back` characters before its end.
inline void overwrite(const std::string& text, size_t back = 0) {
    std::lock_guard<std::mutex> guard(detail::lock);
    detail::put("\r\x1b[2K" + shown(text) + (back > 0 ? "\x1b[" + std::to_string(back) + "D" : ""));
}

inline std::string inline_markdown(const std::string& text) {
    if (!styled) return text;
    // Bold, italic, `code` and links as the app draws them; a link keeps its address after its words.
    std::string out;
    const std::vector<mason::visuals::Span> spans = mason::visuals::inline_spans(text);
    std::string words;
    for (size_t i = 0; i < spans.size(); i++) {
        const mason::visuals::Span& span = spans[i];
        std::string look;
        if (span.bold) look += bold;
        if (span.italic) look += italic;
        if (span.code) look += cyan;
        out += look.empty() ? span.text : look + span.text + reset;
        if (span.link.empty()) continue;
        words += span.text;
        if (i + 1 < spans.size() && spans[i + 1].link == span.link) continue;
        if (span.link != words) out += dim + " (" + span.link + ")" + reset;
        words.clear();
    }
    return out;
}

/// Markdown for a terminal: fenced code, headings, bullets, bold and inline code. Other syntax is left as written.
inline std::vector<std::string> markdown(const std::string& text) {
    std::vector<std::string> lines;
    bool code = false;
    for (const std::string& raw_line : mason::split(mason::replace_all(mason::visible::text(text), "\r\n", "\n"), '\n')) {
        const std::string trimmed = mason::trim(raw_line);
        if (mason::starts_with(trimmed, "```")) {
            code = !code;
            lines.push_back(paint(dim, code ? "  ┌─ " + trimmed.substr(3) : "  └─"));
            continue;
        }
        if (code) {
            lines.push_back(paint(dim, "  │ ") + paint(cyan, raw_line));
            continue;
        }
        if (mason::starts_with(trimmed, "#")) {
            lines.push_back(paint(bold + accent, mason::trim(trimmed.substr(trimmed.find_first_not_of('#') == std::string::npos ? trimmed.size() : trimmed.find_first_not_of('#')))));
            continue;
        }
        const std::string indent = raw_line.substr(0, raw_line.find_first_not_of(" \t") == std::string::npos ? 0 : raw_line.find_first_not_of(" \t"));
        const size_t depth = mason::replace_all(indent, "\t", "    ").size();
        if (mason::starts_with(trimmed, "- ") || mason::starts_with(trimmed, "* ") || mason::starts_with(trimmed, "+ ")) {
            // A nested item gets a hollow bullet, deeper ones a square, as in the app.
            const char* const bullet = depth < 2 ? "\u2022" : depth < 4 ? "\u25e6" : "\u25aa";
            lines.push_back(std::string(depth, ' ') + paint(accent, bullet) + " " + inline_markdown(mason::trim(trimmed.substr(2))));
            continue;
        }
        size_t digits = 0;
        while (digits < trimmed.size() && trimmed[digits] >= '0' && trimmed[digits] <= '9') digits++;
        if (digits > 0 && digits + 1 < trimmed.size() && (trimmed[digits] == '.' || trimmed[digits] == ')') && trimmed[digits + 1] == ' ') {
            lines.push_back(std::string(depth, ' ') + paint(accent, trimmed.substr(0, digits) + ".") + " " + inline_markdown(mason::trim(trimmed.substr(digits + 2))));
            continue;
        }
        lines.push_back(indent + inline_markdown(trimmed));
    }
    return lines;
}

/// The colour of a piece of code, as the app colours it (rich-replies.md §8).
inline std::string code_colour(mason::visuals::Token kind) {
    switch (kind) {
        case mason::visuals::Token::Keyword: return style("38;2;199;155;230");
        case mason::visuals::Token::Name: return style("38;2;130;170;230");
        case mason::visuals::Token::String: return green;
        case mason::visuals::Token::Number: return style("38;2;230;150;110");
        case mason::visuals::Token::Comment: return dim;
        default: return "";
    }
}

/// A reply for the terminal (docs/design/rich-replies.md §8): tables as aligned columns (box rules only when
/// `colour`), code under a header with the file and lines, coloured when `colour`, and each chart or diagram saved as
/// an SVG under `<root>/.mason/out` and named in one line. Pictures are one line too. The rest is Markdown as before.
/// With `columns`, a table wraps its text columns to fit that many characters. A chart, diagram or table that can't be
/// drawn is its source, with a line under it that says so (docs/design/review-fixes.md §10).
inline std::vector<std::string> rich(const std::string& reply, const std::string& root, bool colour, int columns = 0) {
    namespace visuals = mason::visuals;
    // Before it is laid out, so the columns of a table are as wide as what they show.
    const std::string text = mason::visible::text(reply);
    const auto tint = [colour](const std::string& look, const std::string& words) { return colour && !words.empty() ? look + words + reset : words; };
    std::vector<std::string> lines;
    std::string line_before;
    const std::filesystem::path base = root.empty() ? std::filesystem::current_path() : std::filesystem::path(root);
    const auto code_box = [&](const std::string& label, const std::string& code, const std::string& language) {
        lines.push_back(tint(dim, "┌─ " + label));
        for (const std::vector<visuals::Piece>& row : visuals::highlight(code, language)) {
            std::string shown;
            for (const visuals::Piece& piece : row) shown += colour ? tint(code_colour(piece.kind), piece.text) : piece.text;
            lines.push_back(tint(dim, "│ ") + shown);
        }
        lines.push_back(tint(dim, "└─"));
    };
    const auto undrawn = [&](const std::string& label, const std::string& source, const std::string& language) {
        code_box(label, source, language);
        lines.push_back(tint(dim, visuals::undrawn_note(language, source)));
        lines.push_back("");
    };
    for (const mason::live::Block& block : mason::live::blocks(text, true)) {
        if (block.kind == "code") {
            const std::string language = visuals::fence_language(block.text);
            const std::string body = visuals::fence_body(block.text);
            if (language == "chart" || language == "mermaid") {
                const std::string kind = language == "chart" ? "Chart" : "Diagram";
                const std::optional<visuals::Chart> chart = language == "chart" ? visuals::drawable_chart(body) : std::nullopt;
                const std::optional<visuals::Drawing> drawing = chart ? visuals::draw_chart(*chart, 640, 320) : language == "mermaid" ? visuals::drawable_diagram(body) : std::nullopt;
                if (!drawing) {
                    undrawn(kind, body, language == "chart" ? "json" : language);
                    continue;
                }
                const std::string title = chart && !chart->title.empty() ? chart->title : kind;
                std::string problem;
                const std::string where = visuals::save_svg(*drawing, title, base, base / ".mason" / "out", problem);
                lines.push_back(where.empty() ? tint(red, "▸ Couldn't save the " + mason::to_lower(kind) + ": " + problem) : tint(accent, "▸") + " " + visuals::saved_line(kind, title, where).substr(std::string("▸ ").size()));
                lines.push_back("");
                continue;
            }
            const std::string fence = mason::split(mason::replace_all(block.text, "\r\n", "\n"), '\n').front();
            const visuals::CodeInfo info = visuals::code_info(fence, line_before);
            code_box(info.label(), body, info.language);
            line_before.clear();
            continue;
        }
        if (block.kind == "table") {
            const std::optional<mason::TableData> table = visuals::readable_table(block.text);
            if (!table && visuals::meant_as_table(block.text)) {
                undrawn("Table", mason::trim(block.text), "markdown");
                continue;
            }
            if (!table) {
                for (const std::string& line : mason::split(block.text, '\n')) lines.push_back(line);
                continue;
            }
            // Cells show their words without Markdown markers (bold on a terminal) and wrap to fit the width.
            for (const std::string& row : visuals::table_lines(*table, colour, columns, colour, mark)) lines.push_back(row);
            lines.push_back("");
            continue;
        }
        for (const visuals::Picture& picture : visuals::pictures(block.text)) {
            const std::string title = picture.alt.empty() ? std::filesystem::path(picture.source).filename().string() : picture.alt;
            lines.push_back(tint(accent, "▸") + " Picture “" + title + "” at " + picture.source);
        }
        const std::string rest = visuals::without_pictures(block.text);
        std::string trimmed = rest;
        while (!trimmed.empty() && (trimmed.back() == '\n' || trimmed.back() == '\r')) trimmed.pop_back();
        if (mason::trim(trimmed).empty()) continue;
        if (colour) {
            for (const std::string& line : markdown(trimmed)) lines.push_back(line);
        } else {
            for (const std::string& line : mason::split(trimmed, '\n')) lines.push_back(line);
        }
        const std::vector<std::string> split_lines = mason::split(trimmed, '\n');
        line_before = split_lines.empty() ? "" : mason::trim(split_lines.back());
    }
    while (!lines.empty() && lines.back().empty()) lines.pop_back();
    return lines;
}

/// The one-line notes for a reply's charts and diagrams when the output is not a terminal: the raw text went through
/// already, so only what was saved is added.
inline std::vector<std::string> saved_notes(const std::string& text, const std::string& root) {
    std::vector<std::string> notes;
    for (const std::string& line : rich(text, root, false)) {
        if (mason::starts_with(line, "▸ Chart") || mason::starts_with(line, "▸ Diagram") || mason::starts_with(line, "▸ Couldn't")) notes.push_back(line);
    }
    return notes;
}

}  // namespace term
