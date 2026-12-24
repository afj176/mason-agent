#include "saved_rules.hpp"
#include "policy.hpp"
#include "web.hpp"

#include <algorithm>
#include <cstdlib>
#include <cstring>
#include <map>
#include <set>
#include <sys/stat.h>
#include <unistd.h>
#include <unordered_map>

namespace mason::saved_rules {

namespace {

using Words = std::vector<std::string>;

/// More commands than this in one line are not read one by one.
constexpr size_t kMaxParts = 200;
/// A path longer than this names nothing on Linux.
constexpr size_t kMaxPath = 4096;

// A shell's own words: another command follows them.
const std::set<std::string> kOwnWords = {"!", "if", "then", "else", "elif", "while", "until", "for", "do", "case", "select", "function", "coproc", "[[", "time", "repeat", "foreach"};
// Programs and built-ins that run what follows them.
const std::set<std::string> kWrappers = {"sudo", "doas", "env", "nohup", "nice", "time", "command", "builtin", "exec", "eval", "xargs", "start", "call", "if", "for", "start-process", "invoke-expression",
                                         "timeout", "setsid", "stdbuf", "noglob", "nocorrect", "-", "source", ".", "saps", "iex", "return", "exit", "throw"};
// Those of them that can run a built-in too.
const std::set<std::string> kOwnWrappers = {"command", "builtin", "exec", "noglob", "nocorrect", "-"};
const std::set<std::string> kShells = {"sh", "bash", "zsh", "dash", "ksh", "ash", "fish", "csh", "tcsh", "cmd", "powershell", "pwsh"};
// Built-ins after which later words no longer mean what they say: they run text, give a name a new meaning as NAME=value
// does, or change how the shell reads the rest.
const std::set<std::string> kChanges = {"eval", "trap", "export", "declare", "typeset", "readonly", "local", "float", "integer", "let", "read", "getopts", "mapfile", "readarray", "vared", "unset",
                                        "alias", "unalias", "hash", "unhash", "enable", "disable", "autoload", "functions", "unfunction", "zmodload", "shopt", "setopt", "unsetopt", "emulate",
                                        "private", "getln", "zstyle", "zformat", "zparseopts", "zregexparse", "history", "fc", "jobs", "compgen", "dirs"};
// Built-ins that calculate with what they are given.
const std::set<std::string> kCalculates = {"exit", "return", "shift", "break", "continue", "logout", "bye"};
// The tests that do: of numbers, and whether a stream is a terminal.
const std::set<std::string> kNumberTests = {"-eq", "-ne", "-lt", "-le", "-gt", "-ge", "-t"};

bool digit(char c) { return c >= '0' && c <= '9'; }
bool plain_letter(char c) { return digit(c) || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
bool digits(const std::string& text) { return std::all_of(text.begin(), text.end(), digit); }
bool one_of(char c, const char* these) { return c != '\0' && std::strchr(these, c) != nullptr; }
bool blank_or_control(char c) { return static_cast<unsigned char>(c) <= ' ' || c == '\x7f'; }

/// Whether a control character stands in the text, or bytes that are no text at all. `lines` lets tabs and line breaks pass.
bool unreadable(const std::string& text, bool lines) {
    for (size_t i = 0; i < text.size(); i++) {
        const auto c = static_cast<unsigned char>(text[i]);
        if (c == 0x7f || (c < ' ' && !(lines && (c == '\t' || c == '\n')))) return true;
        // U+0080 to U+009F are control characters of two bytes.
        if (c == 0xc2 && i + 1 < text.size() && static_cast<unsigned char>(text[i + 1]) < 0xa0) return true;
    }
    return !is_valid_utf8(text);
}

bool is_path(const std::string& word) { return word.find('/') != std::string::npos; }

/// A program's name without its folder, and without the ending that a Windows program has under WSL.
std::string name_of(const std::string& word) {
    const size_t slash = word.rfind('/');
    std::string file = to_lower(slash == std::string::npos || slash + 1 == word.size() ? word : word.substr(slash + 1));
    for (const char* ending : {".exe", ".cmd", ".bat", ".com", ".ps1"}) {
        if (file.size() > 4 && ends_with(file, ending)) {
            file.resize(file.size() - 4);
            break;
        }
    }
    return file;
}

bool within(const std::string& folder, const std::string& path) {
    return path == folder || (starts_with(path, folder) && (ends_with(folder, "/") || path[folder.size()] == '/'));
}

/// A path without . and .., as cd reads one: .. takes away the name before it.
std::string clean(const std::string& path) {
    Words names;
    for (const std::string& name : split(path, '/', false)) {
        if (name == ".") continue;
        if (name == "..") {
            if (!names.empty()) names.pop_back();
        } else {
            names.push_back(name);
        }
    }
    return "/" + join(names, "/");
}

/// Whether the shell at this word is given something to run besides a file of its own: any option, or nothing, which
/// reads the commands from its input. Command Prompt and Windows PowerShell take plain words as a command too.
bool runs_text(const Words& words, size_t at) {
    const std::string shell = name_of(words[at]);
    if (!kShells.count(shell)) return false;
    if (shell == "cmd" || shell == "powershell" || at + 1 == words.size() || words[at + 1].empty()) return true;
    const char first = words[at + 1][0];
    return first == '-' || first == '+' || (shell == "pwsh" && first == '/');
}

/// The options of "set" that only stop or show: set -e, set -euo pipefail.
bool harmless(const std::string& word) {
    if (word == "pipefail" || word == "errexit" || word == "nounset" || word == "xtrace") return true;
    return word.size() > 1 && (word[0] == '-' || word[0] == '+') && word.find_first_not_of("euxo", 1) == std::string::npos;
}

bool changes(const Words& words, size_t at) {
    const std::string& word = words[at];
    if (kChanges.count(word)) return true;
    const auto rest = words.begin() + static_cast<std::ptrdiff_t>(at) + 1;
    if (word == "set") return !std::all_of(rest, words.end(), harmless);
    // wait -p NAME gives a variable a value.
    return word == "wait" && std::any_of(rest, words.end(), [](const std::string& given) { return given[0] == '-' && given.find('p') != std::string::npos; });
}

/// A number that is written out, or one the shell keeps itself ($? is the last exit code), or an option.
bool number_or_option(const std::string& word) {
    if (word.size() == 2 && word[0] == '$') return one_of(word[1], "?#$!");
    const size_t at = !word.empty() && one_of(word[0], "+-") ? 1 : 0;
    if (word.size() > at && word.find_first_not_of("0123456789.", at) == std::string::npos) return true;
    return word.size() > 1 && word[0] == '-' && std::all_of(word.begin() + 1, word.end(), [](char c) { return plain_letter(c) && !digit(c); });
}

/// Whether a built-in here works something out that is not just a number. zsh and ksh then run the command in path[$(…)]
/// and set the variable in PATH=1, also from single quotes. In bash too, test -v runs the command in such an index.
bool calculates(const Words& words, size_t at) {
    const std::string& word = words[at];
    auto given = words.begin() + static_cast<std::ptrdiff_t>(at) + 1;
    if (kCalculates.count(word)) return !std::all_of(given, words.end(), number_or_option);
    if (word == "test") {
        bool numbers = false;
        for (auto one = given; one != words.end(); ++one) {
            if (one->find('[') != std::string::npos) return true;
            numbers = numbers || kNumberTests.count(*one);
        }
        return numbers && !std::all_of(given, words.end(), [](const std::string& one) { return one == "!" || number_or_option(one); });
    }
    if (word == "print") {
        // Besides these, its options read a format, give a variable a value or look at the text in another way.
        for (; given != words.end() && given->size() > 1 && (*given)[0] == '-' && *given != "--"; ++given) {
            if (given->find_first_not_of("nlr", 1) != std::string::npos) return true;
        }
        return false;
    }
    if (word != "printf" || given == words.end()) return false;
    if (*given == "--") ++given;
    else if ((*given)[0] == '-') return true;  // printf -v NAME gives a variable a value
    if (given == words.end()) return false;
    // %s, %b, %q and %c take their argument as text. %d and a width of * calculate, and %n gives a variable a value.
    const std::string& format = *given;
    bool text = format.find('$') == std::string::npos;
    for (size_t i = format.find('%'); text && i != std::string::npos; i = format.find('%', i + 1)) {
        i = format.find_first_not_of("0123456789.-+ #'", i + 1);
        if (i == std::string::npos) break;
        text = one_of(format[i], "sbqc%");
    }
    return !text && !std::all_of(given + 1, words.end(), number_or_option);
}

/// Whether it is certain which program these words run.
bool certain(const Words& words, Reads shell) {
    const std::string& program = words[0];
    // Mason starts a program without a shell through exec, which would take an option as its own.
    if (program.empty() || (shell == Reads::None && program[0] == '-')) return false;
    if (shell == Reads::Posix) {
        if (program[0] == '%' || program.find_first_of("*?[$") != std::string::npos || kOwnWords.count(program)) return false;
        // ~- and ~1 are folders the shell was in before, ~+ the one it is in.
        if (program[0] == '~' && program.size() > 1 && (one_of(program[1], "+-") || digit(program[1]))) return false;
        size_t name = 0;
        while (name < program.size() && (plain_letter(program[name]) || program[name] == '_')) name++;
        const bool adds = name < program.size() && program[name] == '+';
        // NAME=value, or NAME+=value. In zsh a number is such a name too.
        if (name > 0 && name + adds < program.size() && program[name + adds] == '=') return false;
    }
    // Behind a program that runs what follows it, any later word may be the one that runs.
    const size_t last = kWrappers.count(name_of(program)) ? words.size() : 1;
    const size_t own = shell != Reads::Posix ? 0 : kOwnWrappers.count(program) ? words.size() : 1;
    for (size_t i = 0; i < last; i++) {
        if (runs_text(words, i) || (i < own && (changes(words, i) || calculates(words, i)))) return false;
    }
    return true;
}

// ---- reading ---------------------------------------------------------------------------------------------------------

/// One command of a line and what stands on either side of it: ';' (also for a line break), 'a' for &&, 'o' for ||, '|',
/// and '&' for one that runs beside the next.
struct Part {
    Words words;
    char before = ';', after = ';';
};

/// Reads a line as bash, zsh and sh do. One pass, and nothing calls itself, so a very long line costs nothing worth noticing.
class Reader {
public:
    /// `sh` is for a shell where &> can start a command of its own: dash reads "a &>f b" as "a &" and ">f b".
    explicit Reader(const std::string& text, bool sh = false) : text_(text), sh_(sh) {}

    /// The commands of the line, or nothing when it is not plain.
    std::optional<std::vector<Part>> read() {
        if (unreadable(text_, true)) return std::nullopt;
        while (at_ < text_.size()) {
            if (blank()) continue;
            const char c = text_[at_];
            bool fine = true;
            if (c == '#') {
                // A comment ends with its line, whatever is in it.
                at_ = std::min(text_.find('\n', at_), text_.size());
            } else if (c == '\n' || c == ';') {
                at_++;
                fine = end(c == '\n', ';');
            } else if (c == '|') {
                const bool either = has(at_ + 1, '|');
                at_ += either || has(at_ + 1, '&') ? 2 : 1;
                fine = end(false, either ? 'o' : '|');
            } else if (c == '&' && has(at_ + 1, '&')) {
                at_ += 2;
                fine = end(false, 'a');
            } else if (c == '&' && !has(at_ + 1, '>')) {
                at_++;
                fine = end(false, '&');
            } else if (c == '&' || c == '<' || c == '>') {
                if (c == '&') at_++;
                fine = !(c == '&' && sh_) && redirection();
            } else {
                std::optional<Word> word = next(words_.empty());
                if (!word) return std::nullopt;
                // A number right before it is the stream it means.
                if (word->bare && !word->text.empty() && digits(word->text) && (has(at_, '<') || has(at_, '>'))) fine = redirection();
                else words_.push_back(std::move(word->text));
            }
            if (!fine) return std::nullopt;
        }
        if (!end(false, ';')) return std::nullopt;
        return std::move(parts_);
    }

private:
    struct Word {
        std::string text;
        bool bare = true;  // without quotes
    };

    bool has(size_t index, char c) const { return index < text_.size() && text_[index] == c; }

    /// Passes over a blank or a joined line.
    bool blank() {
        if (has(at_, ' ') || has(at_, '\t')) at_++;
        else if (has(at_, '\\') && has(at_ + 1, '\n')) at_ += 2;
        else return false;
        return true;
    }

    /// Ends the current command; false when what it runs is not certain. A line may break after && and |.
    bool end(bool line, char kind) {
        if (words_.empty()) {
            if (!line) before_ = kind;
            return true;
        }
        if (parts_.size() == kMaxParts || !certain(words_, Reads::Posix)) return false;
        parts_.push_back({std::move(words_), before_, kind});
        words_ = {};
        before_ = kind;
        return true;
    }

    /// Passes over a redirection to another stream or to nowhere; false for any other.
    bool redirection() {
        const char c = text_[at_++];
        if (c == '>' && has(at_, '>')) at_++;
        const bool stream = has(at_, '&');
        if (stream) at_++;
        while (blank()) {}
        const std::optional<Word> target = next(false);
        if (!target || target->text.empty()) return false;
        const bool nowhere = target->text == "/dev/null";
        if (!stream) return nowhere;
        const bool closes = target->text.back() == '-';
        return digits(closes ? target->text.substr(0, target->text.size() - 1) : target->text) || (c == '>' && nowhere);
    }

    /// The word that starts here, without its quotes; nothing when it is not plain.
    std::optional<Word> next(bool program) {
        Word word;
        while (at_ < text_.size()) {
            char c = text_[at_];
            if (program && word.text.empty() && named_tilde(word.bare)) word.text += "./";
            switch (c) {
                case ' ': case '\t': case '\n': case ';': case '&': case '|': case '<': case '>': return word;
                case '\\':
                    if (at_ + 1 == text_.size()) return std::nullopt;
                    if (text_[at_ + 1] != '\n') {
                        word.text += text_[at_ + 1];
                        word.bare = false;
                    }
                    at_ += 2;
                    continue;
                case '\'': {
                    const size_t close = text_.find('\'', at_ + 1);
                    if (close == std::string::npos) return std::nullopt;
                    word.text.append(text_, at_ + 1, close - at_ - 1);
                    word.bare = false;
                    at_ = close + 1;
                    continue;
                }
                case '"':
                    word.bare = false;
                    at_++;
                    while (true) {
                        if (at_ >= text_.size() || text_[at_] == '`' || computes("({[")) return std::nullopt;
                        c = text_[at_++];
                        if (c == '"') break;
                        if (c == '\\' && at_ < text_.size() && one_of(text_[at_], "$`\"\\\n")) {
                            if (text_[at_] != '\n') word.text += text_[at_];
                            at_++;
                            continue;
                        }
                        word.text += c;
                    }
                    continue;
                case '`': case '(': case ')': case '}': return std::nullopt;
                case '$':
                    if (computes("({['\"")) return std::nullopt;
                    break;
                case '{': {
                    // Git's own @{0} and @{upstream}. Braces that make several words are not plain.
                    size_t end = at_ + 1;
                    while (end < text_.size() && (plain_letter(text_[end]) || one_of(text_[end], "-:./"))) end++;
                    if (at_ == 0 || text_[at_ - 1] != '@' || !has(end, '}') || text_.substr(at_, end - at_).find("..") != std::string::npos) return std::nullopt;
                    word.text.append(text_, at_, end - at_ + 1);
                    at_ = end + 1;
                    continue;
                }
                default: break;
            }
            word.text += c;
            at_++;
        }
        return word;
    }

    /// Whether a $ here is more than a name: one of `these` follows it, or [ follows the name, where zsh calculates (and
    /// can set a variable). A joined line could hide either. $_ is the last word of the command before, so that one could
    /// say what this one does.
    bool computes(const char* these) {
        if (text_[at_] != '$' || at_ + 1 == text_.size()) return false;
        if (one_of(text_[at_ + 1], these)) return true;
        const size_t name = text_.find_first_not_of("=~^+#", at_ + 1);
        if (has(name, '_') && (name + 1 == text_.size() || (!plain_letter(text_[name + 1]) && text_[name + 1] != '_'))) return true;
        // One run of names is read once, however many of them it holds: $a$a$a…
        named_ = std::max(named_, at_ + 1);
        while (named_ < text_.size() && (plain_letter(text_[named_]) || one_of(text_[named_], "_+=~^#*@?$!-"))) named_++;
        return has(named_, '[') || (has(named_, '\\') && has(named_ + 1, '\n'));
    }

    /// Whether a ~ starts the word but is the name of a folder there: only without quotes is it the home folder.
    bool named_tilde(bool bare) const {
        if (one_of(text_[at_], "\\\"'")) return has(at_ + 1, '~');
        if (text_[at_] != '~') return false;
        size_t end = at_ + 1;
        while (end < text_.size() && (plain_letter(text_[end]) || one_of(text_[end], "._-+"))) end++;
        return !bare || (end < text_.size() && one_of(text_[end], "\\\"'"));
    }

    const std::string& text_;
    const bool sh_;
    std::vector<Part> parts_;
    Words words_;
    char before_ = ';';
    size_t at_ = 0, named_ = 0;
};

// ---- answering -------------------------------------------------------------------------------------------------------

struct Ruled {
    const Rule* rule;
    Words words;
};
/// Rules by the name of their program.
using ByProgram = std::unordered_map<std::string, std::vector<Ruled>>;

/// A command that needs a rule, and the folder it runs in; nothing when that is not certain.
struct Stand {
    const Words* words;
    std::optional<std::string> folder;
};

class Question {
public:
    Question(const Command& command, const Lookups& lookups) : command_(command), lookups_(lookups), project_(clean(command.project)) {}

    Verdict answer(const std::vector<Rule>& rules, const std::string& tool) {
        ByProgram denied, allowed;
        for (const Rule& rule : rules) {
            if (!is_command(rule.tool)) continue;
            Words words = words_of(rule.prefix);
            if (words.empty()) {
                // A rule without words names nothing: it can refuse everything, but it allows nothing.
                if (!rule.allow) return {Answer::Deny, rule};
                continue;
            }
            const std::string name = name_of(words[0]);
            if (!rule.allow) denied[name].push_back({&rule, std::move(words)});
            else if (canonical_tool(rule.tool) == canonical_tool(tool)) allowed[name].push_back({&rule, std::move(words)});
        }

        std::optional<std::vector<Part>> parts;
        if (command_.shell == Reads::Posix || command_.shell == Reads::Sh) parts = Reader(command_.text, command_.shell == Reads::Sh).read();
        else if (command_.shell == Reads::None && !command_.words.empty() && certain(command_.words, Reads::None)) parts = {Part{command_.words}};
        if (!parts) {
            // What reads it may still be a shell like bash, so a rule that refuses is looked for that way too.
            const std::optional<std::vector<Part>> as_shell = command_.shell == Reads::Unknown || command_.shell == Reads::Sh ? Reader(command_.text).read() : std::nullopt;
            for (const Part& part : as_shell.value_or(std::vector<Part>{})) {
                if (const Rule* rule = refused(denied, part.words)) return {Answer::Deny, *rule, false};
            }
            if (const Rule* rule = in_text(denied)) return {Answer::Deny, *rule, false};
            return {Answer::Ask, std::nullopt, false};
        }
        for (const Part& part : *parts) {
            if (const Rule* rule = refused(denied, part.words)) return {Answer::Deny, *rule};
        }

        const Rule* first = nullptr;
        std::optional<std::string> offered;
        bool ask = false, ends = true;
        for (const Stand& stand : stands(*parts)) {
            if (const Rule* rule = allowed_by(allowed, stand)) {
                if (!first) first = rule;
                continue;
            }
            ask = true;
            // "Always allow…" ends the question only when every command that still needs a rule could get one.
            if (!ends) continue;
            const std::optional<std::string> offers = offer(stand);
            if (!offered) offered = offers;
            ends = offers.has_value();
        }
        if (!ask && first) return {Answer::Allow, *first};
        return {Answer::Ask, std::nullopt, true, ends ? offered : std::nullopt};
    }

private:
    // ---- the folder ----

    /// The commands that need a rule. A cd to a folder that is written out and inside the project needs none; what
    /// follows it runs there.
    std::vector<Stand> stands(const std::vector<Part>& parts) {
        std::vector<Stand> found;
        std::vector<std::optional<std::string>> left;
        std::optional<std::string> folder = clean(command_.folder);
        bool open = false;
        for (const Part& part : parts) {
            // After a cd that can fail, only && makes sure that the rest runs in the new folder.
            if (open && part.before != 'a') {
                folder.reset();
                left.clear();
                open = false;
            }
            const std::string& verb = part.words[0];
            if (command_.shell == Reads::None || !moves(verb)) {
                found.push_back({&part.words, folder});
                // A cd behind "command" moves too.
                if (kWrappers.count(name_of(verb)) && std::any_of(part.words.begin() + 1, part.words.end(), moves)) folder.reset();
                continue;
            }
            std::optional<std::string> to;
            if (verb != "popd") {
                to = target(part.words, folder);
            } else if (part.words.size() == 1 && !left.empty()) {
                to = left.back();
                left.pop_back();
            }
            // pushd +1, pushd -n and popd +1 change what popd goes back to in ways of their own.
            if (verb != "cd" && verb != "chdir" && !to) left.clear();
            else if (verb == "pushd") left.push_back(folder);
            const bool goes_on = part.after == ';' || part.after == 'a';
            const bool dropped = to && inside(*to) && part.before != '|' && goes_on;
            if (!dropped) found.push_back({&part.words, folder});
            folder = part.before == '|' || part.before == 'o' || !goes_on ? std::nullopt : to;
            // Not every sh has pushd, popd and chdir.
            open = !dropped || part.before == 'a' || verb != "cd" || !lookups_.can_enter(*to);
        }
        return found;
    }

    static bool moves(const std::string& verb) { return verb == "cd" || verb == "pushd" || verb == "popd" || verb == "chdir"; }

    /// The folder a cd goes to, when it is written out.
    std::optional<std::string> target(const Words& words, const std::optional<std::string>& folder) const {
        const size_t at = words.size() > 2 && words[1] == "--" ? 2 : 1;
        if (words.size() != at + 1 || words[at].empty()) return std::nullopt;
        const std::string& to = words[at];
        if (one_of(to[0], "-+~") || to.find_first_of("$*?[") != std::string::npos) return std::nullopt;
        if (to[0] == '/') return clean(to);
        // cd looks for a bare name in the folders of CDPATH first.
        const std::string first = to.substr(0, to.find('/'));
        if (!folder || (first != "." && first != ".." && lookups_.is_set("CDPATH"))) return std::nullopt;
        return clean(*folder + "/" + to);
    }

    bool inside(const std::string& path) {
        if (!within(project_, path)) return false;
        if (real_project_.empty()) real_project_ = lookups_.real(project_);
        return within(real_project_, lookups_.real(path));
    }

    /// The path a word names from this folder; nothing when that is not certain. A ~ stays as it is written.
    std::optional<std::string> full(const std::string& word, const std::optional<std::string>& folder) const {
        if (word[0] == '~') return word;
        if (word.size() > kMaxPath || (word[0] != '/' && !folder)) return std::nullopt;
        std::string path = word[0] == '/' ? "" : *folder == "/" ? "" : *folder;
        for (const std::string& name : split(word, '/', false)) {
            if (name == ".") continue;
            if (name != "..") {
                path += "/" + name;
            } else if (!path.empty()) {
                // Behind a link .. goes up from where the link leads.
                path = lookups_.real(path);
                path.resize(path.rfind('/') == std::string::npos ? 0 : path.rfind('/'));
            }
        }
        return path.empty() ? "/" : path;
    }

    // ---- allow ----

    const Rule* allowed_by(const ByProgram& rules, const Stand& stand) {
        const auto found = rules.find(name_of((*stand.words)[0]));
        if (found == rules.end()) return nullptr;
        for (const Ruled& ruled : found->second) {
            if (allows(ruled.words, stand)) return ruled.rule;
        }
        return nullptr;
    }

    bool allows(const Words& rule, const Stand& stand) {
        const Words& given = *stand.words;
        return rule.size() <= given.size() && std::equal(rule.begin() + 1, rule.end(), given.begin() + 1) && same_program(rule[0], given[0], stand.folder);
    }

    /// Whether this word runs the rule's program: the same file, or the built-in of that name.
    bool same_program(const std::string& ruled, const std::string& given, const std::optional<std::string>& folder) {
        if (name_of(ruled) != name_of(given)) return false;
        const std::optional<std::string> file = is_path(given) ? full(given, folder) : runs(given, folder);
        if (is_path(given) && is_path(ruled)) return file && full(ruled, project_) == file;
        // A file in the project that stands in for a program found elsewhere is not what a rule means.
        if (file && within(project_, *file) && find(is_path(given) ? ruled : given, folder.value_or(""), true)) return false;
        if (is_path(given)) return file && runs(ruled, project_) == file;
        if (is_path(ruled)) return file && full(ruled, project_) == file;
        const std::optional<std::string> meant = runs(ruled, project_);
        return meant || file ? meant == file : ruled == given;
    }

    /// The file a bare name runs in this folder.
    std::optional<std::string> runs(const std::string& name, const std::optional<std::string>& folder) { return find(name, folder.value_or(""), false); }

    std::optional<std::string> find(const std::string& name, const std::string& folder, bool outside) {
        const std::string key = std::string(1, outside ? '1' : '0') + folder + '\n' + name;
        const auto known = found_.find(key);
        return known != found_.end() ? known->second : found_[key] = lookups_.on_path(name, folder, outside ? project_ : "");
    }

    // ---- deny ----

    static const Rule* refused(const ByProgram& rules, const Words& given) {
        if (rules.empty()) return nullptr;
        if (const Rule* first = named(rules, given, 0)) return first;
        const std::string program = name_of(given[0]);
        // "bash build.sh" runs build.sh.
        if (kShells.count(program)) return given.size() > 1 ? named(rules, given, 1) : nullptr;
        if (!kWrappers.count(program)) return nullptr;
        // A word with blanks may be a whole command: env -S "git push".
        Words words;
        for (const std::string& word : given) {
            size_t from = 0;
            for (size_t i = 0; i <= word.size(); i++) {
                if (i < word.size() && !blank_or_control(word[i])) continue;
                if (i > from) words.push_back(word.substr(from, i - from));
                from = i + 1;
            }
        }
        for (size_t i = 1; i < words.size(); i++) {
            if (const Rule* later = named(rules, words, i)) return later;
        }
        return nullptr;
    }

    /// The rule whose words stand here. In zsh =git is the git it finds. In a text x='git push' may run later as $x, and
    /// many programs give what follows ! to a shell: !git push.
    static const Rule* named(const ByProgram& rules, const Words& words, size_t at, bool text = false) {
        const std::string& word = words[at];
        const size_t equals = word.find('='), sign = text ? word.find_last_of("!=") : std::string::npos;
        for (const size_t before : {std::string::npos, text || equals == 0 ? equals : std::string::npos, sign}) {
            const auto found = rules.find(name_of(before == std::string::npos ? word : word.substr(before + 1)));
            if (found == rules.end()) continue;
            for (const Ruled& ruled : found->second) {
                if (follows(ruled.words, words, at)) return ruled.rule;
            }
        }
        return nullptr;
    }

    /// Whether the rest of a rule's words follow. Options between them are passed over, each with a value of its own, so
    /// "git -C . push" is a git push.
    static bool follows(const Words& rule, const Words& words, size_t at) {
        size_t matched = 1, passed = 0;
        bool value = false;
        for (size_t i = at + 1; matched < rule.size() && i < words.size() && passed < 32; i++) {
            if (rule[matched] == words[i]) {
                matched++;
                value = false;
                continue;
            }
            passed++;
            if (starts_with(words[i], "-")) value = words[i].find('=') == std::string::npos;
            else if (value) value = false;
            else return false;
        }
        return matched == rule.size();
    }

    /// The rule whose words are somewhere in the text of a command that is not plain: without its quotes and the shell's
    /// escape character, cut where a new command could start.
    const Rule* in_text(const ByProgram& rules) const {
        if (rules.empty()) return nullptr;
        const std::string text = command_.words.empty() ? command_.text : join(command_.words, " ");
        Words words;
        std::string word;
        for (size_t i = 0; i <= text.size(); i++) {
            const char c = i < text.size() ? text[i] : '\n', next = i + 1 < text.size() ? text[i + 1] : '\0';
            if (c == '\\') {
                if (next == '\n') i++;
                else if (next == '\r' && i + 2 < text.size() && text[i + 2] == '\n') i += 2;
                continue;
            }
            if (c == '"' || c == '\'' || (c == '\r' && next != '\n')) continue;
            const bool cut = c == '\n' || one_of(c, ";|&(){}<>`");
            // {git,push} is two words.
            if (!cut && c != ',' && !blank_or_control(c)) {
                word += c;
                continue;
            }
            if (!word.empty()) words.push_back(std::move(word));
            word.clear();
            if (!cut) continue;
            for (size_t at = 0; at < words.size(); at++) {
                if (const Rule* rule = named(rules, words, at, true)) return rule;
            }
            words.clear();
        }
        return nullptr;
    }

    // ---- Always allow… ----

    /// What "Always allow…" would save for this command: the program and its first argument, when that is not an option.
    /// A program that runs another keeps all its words, and gets a rule only when they name the other one.
    std::optional<std::string> offer(const Stand& stand) {
        const Words& given = *stand.words;
        const std::optional<std::string> program = shown(given[0], stand.folder);
        if (!program) return std::nullopt;
        const bool wraps = kWrappers.count(name_of(given[0])) > 0;
        const auto names_program = [](const std::string& word) { return !word.empty() && word[0] != '-' && !digit(word[0]) && word.find('=') == std::string::npos; };
        if (wraps && std::none_of(given.begin() + 1, given.end(), names_program)) return std::nullopt;
        Words words = {*program};
        if (wraps) words.insert(words.end(), given.begin() + 1, given.end());
        else if (given.size() > 1 && !given[1].empty() && given[1][0] != '-') words.push_back(given[1]);
        while (true) {
            Words written;
            for (const std::string& word : words) written.push_back(quoted(word));
            const std::string rule = join(written, " ");
            if (problem(rule).empty() && allows(words_of(rule), stand)) return rule;
            if (wraps || words.size() == 1) return std::nullopt;
            words.pop_back();
        }
    }

    static std::string quoted(const std::string& word) {
        const bool plain = std::none_of(word.begin(), word.end(), [](char c) { return blank_or_control(c) || one_of(c, "\"';|&<>`"); });
        if (!word.empty() && plain) return word;
        return word.find('"') != std::string::npos ? "'" + word + "'" : "\"" + word + "\"";
    }

    /// A program as a rule names it: the bare name when that runs the same file, else its path from the project.
    std::optional<std::string> shown(const std::string& word, const std::optional<std::string>& folder) {
        const std::optional<std::string> file = is_path(word) ? full(word, folder) : runs(word, folder);
        if (!file) return is_path(word) ? std::nullopt : std::optional<std::string>(word);  // a built-in, or a program that is not there
        const std::string bare = word.substr(word.rfind('/') == std::string::npos ? 0 : word.rfind('/') + 1);
        if (!bare.empty() && runs(bare, project_) == file) return bare;
        if (is_path(word) && (word[0] == '~' || word[0] == '/' || folder == project_)) return word;
        return within(project_, *file) ? "." + file->substr(project_ == "/" ? 0 : project_.size()) : *file;
    }

    const Command& command_;
    const Lookups& lookups_;
    const std::string project_;
    std::string real_project_;
    std::map<std::string, std::optional<std::string>> found_;
};

// ---- edits -----------------------------------------------------------------------------------------------------------

/// A path of the project without ./ and ..; one that leaves the project keeps its .. and matches nothing.
std::string in_project(const std::string& path) {
    Words names;
    for (const std::string& name : split(trim(path), '/', false)) {
        if (name == ".") continue;
        if (name == ".." && !names.empty() && names.back() != "..") names.pop_back();
        else names.push_back(name);
    }
    return join(names, "/");
}

bool leaves(const std::string& path) { return path == ".." || starts_with(path, "../"); }

/// Whether the rule names this file or a folder that holds it, never part of a name.
bool holds(const std::string& names, const std::string& path) { return path == names || starts_with(path, names + "/"); }

/// The folder of a file, or the file itself when it is in the project folder.
std::optional<std::string> offer_edit(const std::string& path) {
    if (path.empty() || leaves(path)) return std::nullopt;
    const size_t slash = path.rfind('/');
    return slash == std::string::npos ? path : path.substr(0, slash + 1);
}

/// The path of a new rule as it is kept.
std::string edit_path(const std::string& typed, const std::string& project) {
    const std::string example = ", such as secrets/.";
    std::string path = trim(typed);
    if (path.size() > 1 && (path[0] == '"' || path[0] == '\'') && path.back() == path[0]) path = trim(path.substr(1, path.size() - 2));
    if (path.empty()) throw Error("Type a file or a folder in the project" + example);
    if (utf8_length(path) > kMaxRule) throw Error("A rule can have up to " + std::to_string(kMaxRule) + " characters.");
    if (unreadable(path, false)) throw Error("Put the rule on one line.");
    if (path.find_first_of("*?") != std::string::npos) throw Error("A rule covers everything in the folder it names. Leave out the *.");
    const std::string root = clean(project), outside = "That is outside the project. Name a file or a folder in it" + example;
    if (path == "~" || starts_with(path, "~/")) path = home_dir() + path.substr(1);
    const bool folder = path.back() == '/';
    if (path[0] == '/') {
        path = clean(path);
        if (!within(root, path)) throw Error(outside);
        path = path.substr(root.size());
    }
    const std::string kept = in_project(path);
    if (kept.empty()) throw Error("That is the whole project. Name a file or a folder in it" + example);
    if (leaves(kept)) throw Error(outside);
    std::error_code ignored;
    return folder || fs::is_directory(fs::path(root) / kept, ignored) ? kept + "/" : kept;
}

}  // namespace

// ---- what the rules ask the computer ---------------------------------------------------------------------------------

std::optional<std::string> Lookups::on_path(const std::string& name, const std::string& folder, const std::string& outside) const {
    const char* path = std::getenv("PATH");
    for (std::string entry : split(path ? path : "/usr/bin:/bin", ':')) {
        if (entry == "~" || starts_with(entry, "~/")) entry = home_dir() + entry.substr(1);
        // An empty entry is the folder the command runs in.
        if (entry.empty() || entry[0] != '/') {
            if (folder.empty()) return std::nullopt;
            entry = folder + "/" + entry;
        }
        entry = clean(entry);
        if (!outside.empty() && within(outside, entry)) continue;
        const std::string file = (entry == "/" ? "" : entry) + "/" + name;
        struct stat found {};
        if (::stat(file.c_str(), &found) == 0 && S_ISREG(found.st_mode) && ::access(file.c_str(), X_OK) == 0) return file;
    }
    return std::nullopt;
}

bool Lookups::can_enter(const std::string& folder) const {
    struct stat found {};
    return ::stat(folder.c_str(), &found) == 0 && S_ISDIR(found.st_mode) && ::access(folder.c_str(), X_OK) == 0;
}

std::string Lookups::real(const std::string& path) const {
    std::error_code failure;
    const fs::path found = fs::weakly_canonical(path, failure);
    return failure || found.empty() ? path : found.string();
}

bool Lookups::is_set(const std::string& variable) const { return std::getenv(variable.c_str()) != nullptr; }

const Lookups& this_computer() {
    static const Lookups here;
    return here;
}

// ---- rules -----------------------------------------------------------------------------------------------------------

bool is_command(const std::string& tool) {
    const std::string name = canonical_tool(tool);
    return name == "run_command" || name == "start_job" || name == "start_terminal";
}

bool is_edit(const std::string& tool) {
    const std::string name = canonical_tool(tool);
    return name == kEdits || name == "edit_file" || name == "write_file";
}

bool Rule::idle() const { return allow && trim(prefix).empty() && (is_command(tool) || is_edit(tool)); }

bool Rule::names(const std::string& subject) const {
    if (prefix.empty()) return false;
    if (!allow) return starts_with(to_lower(subject), to_lower(prefix));
    // Upper and lower case are one in the name of a host.
    if (tool == kHosts) return to_lower(subject) == to_lower(prefix);
    if (subject == prefix) return true;
    if (prefix.back() != '/' || !starts_with(subject, prefix)) return false;
    // A name that leads out again, like site/../private.html, is not below it.
    const std::vector<std::string> below = split(replace_all(web::percent_decode(subject.substr(prefix.size())), "\\", "/"), '/');
    return std::find(below.begin(), below.end(), "..") == below.end();
}

std::string Rule::covers() const {
    if (prefix.empty()) return idle() ? "Any, no longer used" : "Any";
    return is_edit(tool) || (allow && !is_command(tool)) ? prefix : "Starts with " + prefix;
}

std::string Rule::label() const {
    return (allow ? "Always allow " : "Always deny ") + replace_all(tool, "_", " ") + (prefix.empty() ? idle() ? " (any, no longer used)" : " (any)" : " · " + prefix);
}

Reads reads(const std::string& shell) {
    const std::string name = name_of(shell);
    if (name == "bash" || name == "zsh") return Reads::Posix;
    return name == "sh" || name == "dash" || name == "ksh" || name == "ash" ? Reads::Sh : Reads::Unknown;
}

Command Command::line(const std::string& text, const std::string& shell, const std::string& project, const std::string& folder) { return {text, reads(shell), folder, project}; }
Command Command::program(const std::vector<std::string>& words, const std::string& project, const std::string& folder) { return {"", Reads::None, folder, project, words}; }

Verdict judge_command(const std::vector<Rule>& rules, const std::string& tool, const Command& command, const Lookups& lookups) { return Question(command, lookups).answer(rules, tool); }

Verdict judge_edit(const std::vector<Rule>& rules, const std::string& tool, const std::string& project, const std::vector<std::string>& files, const Lookups& lookups) {
    // The file a path leads to can have another name, behind a link. Both have to pass.
    const std::string given = clean(project), root = lookups.real(given);
    std::vector<std::pair<std::string, std::string>> paths;
    for (const std::string& file : files) {
        const std::string path = in_project(file), leads = lookups.real(given + "/" + path);
        paths.push_back({path, within(root, leads) ? in_project(leads.substr(root.size())) : ".."});
    }
    for (const Rule& rule : rules) {
        if (rule.allow || !is_edit(rule.tool)) continue;
        // A rule that names nothing refuses everything.
        const std::string names = in_project(rule.prefix);
        if (names.empty() || std::any_of(paths.begin(), paths.end(), [&](const auto& path) { return holds(names, path.first) || holds(names, path.second); })) return {Answer::Deny, rule};
    }
    const Rule* first = nullptr;
    for (const auto& [path, leads] : paths) {
        const auto rule = std::find_if(rules.begin(), rules.end(), [&, &path = path, &leads = leads](const Rule& one) {
            if (!one.allow || !is_edit(one.tool) || (one.tool != kEdits && canonical_tool(one.tool) != canonical_tool(tool))) return false;
            const std::string names = in_project(one.prefix);
            return !names.empty() && holds(names, path) && holds(names, leads);
        });
        if (rule == rules.end()) {
            // Behind a link a rule for the path alone would never answer.
            const std::optional<std::string> offer = offer_edit(path);
            return {Answer::Ask, std::nullopt, true, offer && holds(in_project(*offer), leads) ? offer : std::nullopt};
        }
        if (!first) first = &*rule;
    }
    return first ? Verdict{Answer::Allow, *first} : Verdict{};
}

std::vector<std::string> words_of(const std::string& rule) {
    std::vector<std::string> words;
    std::string word;
    char quote = 0;
    for (const char c : rule) {
        if (quote) {
            if (c == quote) quote = 0;
            else word += c;
        } else if (c == '"' || c == '\'') {
            quote = c;
        } else if (!blank_or_control(c)) {
            word += c;
        } else if (!word.empty()) {
            words.push_back(std::move(word));
            word.clear();
        }
    }
    if (!word.empty()) words.push_back(word);
    return words;
}

std::string problem(const std::string& rule) {
    static const std::string empty = "Type the start of a command, such as git push.";
    if (trim(rule).empty()) return empty;
    if (utf8_length(rule) > kMaxRule) return "A rule can have up to " + std::to_string(kMaxRule) + " characters.";
    if (unreadable(rule, false)) return "Put the rule on one line.";
    char quote = 0;
    for (const char c : rule) {
        if (quote) {
            if (c == quote) quote = 0;
        } else if (c == '"' || c == '\'') {
            quote = c;
        } else if (one_of(c, ";|&<>`")) {
            return std::string("A rule names one command, without ") + c + ".";
        }
    }
    if (quote) return "A quote is not closed.";
    const std::vector<std::string> words = words_of(rule);
    if (words.empty()) return empty;
    if (words.back() == "*" || words.back() == "**") return "A rule covers every command that starts with it. Leave out the *.";
    return words[0].find_first_of("*?[$%=") != std::string::npos ? "Start the rule with a program's name, such as git." : "";
}

Rule make(const std::string& tool, bool allow, const std::string& typed, const std::string& project) {
    if (is_edit(tool)) return {kEdits, edit_path(typed, project), allow};
    const std::string text = trim(typed);
    const std::string wrong = is_command(tool) ? problem(text) : text.empty() ? "Type what the rule is for." : utf8_length(text) > kMaxRule ? "A rule can have up to " + std::to_string(kMaxRule) + " characters." : "";
    if (!wrong.empty()) throw Error(wrong);
    return {canonical_tool(tool), text, allow};
}

std::string denied(const Rule& rule) { return "Denied by project rule · " + (rule.prefix.empty() ? "any" : rule.prefix); }

std::string refusal(const Rule& rule) {
    const bool any = trim(rule.prefix).empty();
    const std::string never = is_edit(rule.tool) ? "change " + (any ? "any file" : rule.prefix) : rule.tool == kHosts ? "read " + (any ? "any site" : rule.prefix) : "run " + (any ? "any command" : "\"" + rule.prefix + "\"");
    return "A saved rule for this project says never to " + never + ". Don't try it another way. If the request needs it, ask the user.";
}

}  // namespace mason::saved_rules
