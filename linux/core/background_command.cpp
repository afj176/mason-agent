#include "background_command.hpp"

#include "visible.hpp"

#include <glib.h>

#include <algorithm>
#include <charconv>
#include <initializer_list>

namespace mason::background {

namespace {

bool one_of(const std::string& word, std::initializer_list<const char*> words) {
    return std::any_of(words.begin(), words.end(), [&](const char* item) { return word == item; });
}

bool ascii_letter(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }

/// Calls `seen` with each character of the text and its place, until it says true.
template <typename Seen>
bool any_character(const std::string& text, const Seen& seen) {
    for (size_t at = 0; at < text.size();) {
        const gunichar c = g_utf8_get_char_validated(text.data() + at, static_cast<gssize>(text.size() - at));
        const bool broken = c == static_cast<gunichar>(-1) || c == static_cast<gunichar>(-2);
        const size_t bytes = broken ? 1 : static_cast<size_t>(g_unichar_to_utf8(c, nullptr));
        if (!broken && seen(c, at, bytes)) return true;
        at += bytes;
    }
    return false;
}

/// Whether a word has a letter of any script.
bool has_letter(const std::string& word) {
    return any_character(word, [](gunichar c, size_t, size_t) { return g_unichar_isalpha(c); });
}

/// The words of a text, split at the white space of any script.
std::vector<std::string> words_of(const std::string& text) {
    std::string flat = text;
    any_character(text, [&](gunichar c, size_t at, size_t bytes) {
        if (g_unichar_isspace(c)) std::fill_n(flat.begin() + static_cast<std::ptrdiff_t>(at), bytes, ' ');
        return false;
    });
    return split(flat, ' ', false);
}

/// What may stand between the numbers: "1 and 2", "run 2".
bool between(const std::string& word) { return one_of(to_lower(word), {"and", "&", "run", "runs"}); }

/// The numbers in "1 2", "1, 2", "#1 and #2" or "run 2"; nothing when something else is among them.
std::optional<std::vector<int>> numbers_in(const std::vector<std::string>& words) {
    std::vector<int> found;
    for (const std::string& group : words) {
        for (const std::string& word : split(group, ',', false)) {
            if (between(word)) continue;
            const size_t at = word.find_first_not_of('#');
            if (at == std::string::npos || word.find_first_not_of("0123456789", at) != std::string::npos) return std::nullopt;
            int number = 0;
            if (std::from_chars(word.data() + at, word.data() + word.size(), number).ec != std::errc()) return std::nullopt;
            found.push_back(number);
        }
    }
    return found;
}

/// The question this run waits with, or nullptr.
const TaskApproval* question_of(const TaskStatus& status) { return status.state == kNeedsOk && status.approval ? &*status.approval : nullptr; }

std::string not_waiting(int number) { return "Run " + std::to_string(number) + " is not waiting for an OK."; }

/// Names the choices, for an answer that is none of them.
Error choices_of(const TaskApproval& question, int number) {
    std::vector<std::string> offered;
    for (size_t i = 0; i < question.choices.size(); i++) offered.push_back(std::to_string(i + 1) + ") " + visible::line(question.choices[i]));
    std::string title = visible::line(question.title);
    if (title.empty()) title = "This needs your answer";
    if (!ends_with(title, "…") && std::string(".?!:").find(title.back()) == std::string::npos) title += ".";
    return Error(title + " Pick one: " + join(offered, "  ") + ". For example /bg pick " + std::to_string(number) + " 1.");
}

}  // namespace

BgCommand read_bg_command(const std::string& given, size_t runs) {
    const std::string typed = trim(given);
    const std::vector<std::string> words = words_of(typed);
    BgCommand command;
    if (words.empty()) {
        command.verb = "list";
        return command;
    }
    const std::string verb = to_lower(words[0]);
    std::vector<std::string> rest(words.begin() + 1, words.end());
    if (rest.empty() && one_of(verb, {"list", "help", "--help"})) {
        command.verb = verb == "list" ? "list" : "help";
        return command;
    }
    command.verb = "start";
    // --same-folder is what --here is called on Windows.
    if (one_of(verb, {"--here", "--same-folder", "--init"})) {
        if (rest.empty()) throw Error("Write the request after " + verb + ".");
        command.request = trim(typed.substr(typed.find(words[0]) + words[0].size()));
        command.git = verb == "--init" ? "init" : "here";
        return command;
    }
    if (starts_with(verb, "--")) throw Error(words[0] + " is not an option of /bg.\n" + kBgUsage);

    command.request = typed;
    std::optional<std::vector<int>> numbers = numbers_in(rest);
    const auto there = [&](int number) { return number >= 1 && static_cast<size_t>(number) <= runs; };
    if (!one_of(verb, {"allow", "deny", "pick", "open", "apply", "discard", "stop"})) {
        command.doubtful = std::all_of(verb.begin(), verb.end(), ascii_letter) && (rest.empty() || (numbers && !numbers->empty() && std::all_of(numbers->begin(), numbers->end(), there)));
        return command;
    }
    if (std::any_of(rest.begin(), rest.end(), [](const std::string& word) { return has_letter(word) && !between(word) && !one_of(to_lower(word), {"all", "yes", "confirm"}); })) return command;

    command.verb = verb;
    command.request.clear();
    if (runs == 0) throw Error("No background runs in this project. /bg REQUEST starts one.");
    const auto known = [&](int number) {
        if (!there(number)) throw Error("Choose a run from 1 to " + std::to_string(runs) + ". /bg lists them.");
        return number;
    };
    if (verb == "pick") {
        if (!numbers || numbers->size() != 2 || (*numbers)[1] < 1) throw Error("Write the run and then the choice, for example /bg pick 1 2.");
        command.numbers = {known((*numbers)[0]), (*numbers)[1]};
        return command;
    }
    if (verb == "discard" && !rest.empty() && one_of(to_lower(rest.back()), {"yes", "confirm"})) {
        command.sure = true;
        rest.pop_back();
        numbers = numbers_in(rest);
    }
    bool several = false;
    if (verb == "apply") {
        // The first number is the run; the files to copy follow it. "1, 2" and "runs 1 2" name two runs.
        size_t at = 0;
        while (at < rest.size() && between(rest[at])) at++;
        numbers = at < rest.size() ? numbers_in({rest[at]}) : std::nullopt;
        const bool more = at + 1 < rest.size();
        several = more && (rest[at].back() == ',' || (at > 0 && to_lower(rest[at - 1]) == "runs"));
        if (more) command.files = join(std::vector<std::string>(rest.begin() + static_cast<std::ptrdiff_t>(at) + 1, rest.end()), " ");
    }
    if (!numbers || numbers->empty()) throw Error("Choose a run by its number, for example /bg " + verb + " 1. /bg lists them.");
    std::vector<int> runs_named;
    for (const int number : *numbers) {
        if (std::find(runs_named.begin(), runs_named.end(), number) == runs_named.end()) runs_named.push_back(number);
    }
    if (one_of(verb, {"open", "apply"}) && (several || runs_named.size() > 1)) throw Error("One run at a time: /bg " + verb + " " + std::to_string(numbers->front()) + ".");
    std::for_each(runs_named.begin(), runs_named.end(), known);
    command.numbers = runs_named;
    return command;
}

std::string how_to_answer(size_t number, const TaskStatus& status) {
    const std::string n = std::to_string(number);
    if (!status.approval || status.approval->choices.empty()) return "/bg allow " + n + " or /bg deny " + n;
    std::vector<std::string> ways;
    for (size_t i = 0; i < status.approval->choices.size(); i++) ways.push_back("/bg pick " + n + " " + std::to_string(i + 1) + " (" + visible::line(status.approval->choices[i]) + ")");
    return join(ways, " · ");
}

std::string answer_runs(const Runs& runs, const std::vector<int>& numbers, bool allow, const fs::path& home) {
    const auto run = [&](int number) -> const std::pair<BackgroundTask, TaskStatus>& { return runs.at(static_cast<size_t>(number) - 1); };
    for (const int number : numbers) {
        const TaskApproval* question = question_of(run(number).second);
        if (allow && question && !question->choices.empty()) throw choices_of(*question, number);
    }
    std::vector<std::string> said;
    bool any = false;
    for (const int number : numbers) {
        std::string line = not_waiting(number);
        if (const TaskApproval* question = question_of(run(number).second)) {
            try {
                decide(run(number).first.id, question->id, allow, home);
                any = true;
                // A no to a question with choices is its last one, which keeps things as they are.
                line = (numbers.size() > 1 ? "Run " + std::to_string(number) + " · " : "") + (!question->choices.empty() ? visible::line(question->choices.back()) : allow ? "Allowed" : "Denied") + ": " + visible::line(question->title);
            } catch (const Error&) {
                // Answered in the app, or ended, since the runs were read.
            }
        }
        said.push_back(line);
    }
    if (!any) throw Error(join(said, "\n"));
    return join(said, "\n");
}

std::string pick_choice(const Runs& runs, int number, int choice, const fs::path& home) {
    const auto& [run, state] = runs.at(static_cast<size_t>(number) - 1);
    const TaskApproval* question = question_of(state);
    if (!question) throw Error(not_waiting(number));
    if (question->choices.empty()) throw Error("Run " + std::to_string(number) + " asks for a yes or no: " + how_to_answer(static_cast<size_t>(number), state) + ".");
    if (choice < 1 || static_cast<size_t>(choice) > question->choices.size()) throw choices_of(*question, number);
    try {
        decide(run.id, question->id, true, home, choice - 1);
    } catch (const Error&) {
        throw Error(not_waiting(number));
    }
    return visible::line(question->choices[static_cast<size_t>(choice) - 1]) + ": " + visible::line(question->title);
}

}  // namespace mason::background
