#include "trust_question.hpp"

#include "terminal.hpp"
#include "trust.hpp"
#include "visible.hpp"

#include <iostream>

namespace mason {

namespace {

bool ask_trust(const std::string& folder) {
    using term::paint;
    const std::string bar = paint(term::yellow, "  ▌ ");
    const int room = std::max(20, term::width() - 6);
    term::line();
    term::line(bar + paint(term::bold, trust::kTitle));
    for (std::string rest = visible::line(folder); !rest.empty();) {
        const std::string part = utf8_prefix(rest, static_cast<size_t>(room));
        term::line(bar + part);
        rest = rest.substr(part.size());
    }
    for (const std::string& line : term::wrap(trust::kText, room)) term::line(bar + paint(term::dim, line));
    term::write("  " + paint(term::accent, "1") + " " + trust::kAccept + "   " + paint(term::accent, "2") + " " + trust::kLeave + "  › ");
    term::raw(true);
    term::drain_keys();
    std::optional<bool> answer;
    while (!answer) {
        const int pressed = term::key();
        if (pressed == '1') answer = true;
        // Ctrl+C and Esc leave too, and so does a terminal that has closed.
        else if (pressed == '2' || pressed == 3 || (pressed == 27 && term::was_escape_alone()) || (pressed < 0 && !isatty(0))) answer = false;
    }
    term::line(*answer ? trust::kAccept : trust::kLeave);
    term::raw(false);
    return *answer;
}

}  // namespace

bool enter_folder(const std::string& folder, const fs::path& home, bool yes) {
    if (trust::trusted(folder, home)) return true;
    if (!yes && !term::interactive) return true;
    // A background run's copy is trusted with its project, so the project is what the user is asked about.
    const std::string asked = trust::project_of(folder, home);
    if (!yes && !ask_trust(asked)) return false;
    if (const std::string note = trust::accept(asked, home); !note.empty()) term::line(term::paint(term::yellow, "  " + note));
    return true;
}

void say_left_out() {
    static bool said = false;
    if (said) return;
    said = true;
    std::cerr << trust::kLeftOut << std::endl;
}

}  // namespace mason
