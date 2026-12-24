// Saved rules for commands and edits (docs/design/review-fixes.md §1). A rule answers only for what it names. A command is
// read the way its shell reads it: an allow rule answers only for a plain one, where it is certain what runs, and a deny
// rule also looks through the text of one that is not plain. For an edit every file it touches is looked up.
#pragma once
#include "util.hpp"

namespace mason::saved_rules {

/// The longest text a rule can have, in characters.
inline constexpr size_t kMaxRule = 400;
/// The tool a rule for edits is kept under. It answers for every tool that writes a file; a rule kept under one of those
/// tools allows only that one.
inline constexpr const char* kEdits = "edits";
/// The tool of a rule for a host. It names the whole host.
inline constexpr const char* kHosts = "network";

/// Whether the tool runs a command line, and whether it writes files.
bool is_command(const std::string& tool);
bool is_edit(const std::string& tool);

/// A saved answer in one project: this tool, for what `prefix` names. With `allow` false it refuses, and wins over any
/// rule that allows.
struct Rule {
    std::string tool, prefix;
    bool allow = true;
    /// A rule for commands or edits that names nothing. It can refuse, but it allows nothing.
    bool idle() const;
    /// Whether it answers for this workflow, server's tool or host. It allows exactly what it names, or with / at its end
    /// everything below. It refuses longer names too.
    bool names(const std::string& subject) const;
    /// What the rule is for, as the list in the settings shows it: "Starts with git status", "src/", "Any".
    std::string covers() const;
    /// The whole rule on one line: "Always allow run command · git status".
    std::string label() const;
};

/// How the words of a command are read. None: one program with its own word list. Posix: bash and zsh. Sh: a shell that may
/// know less than those two. Unknown: never plain.
enum class Reads { None, Posix, Sh, Unknown };
/// How this shell reads a line, by its name or path.
Reads reads(const std::string& shell);

/// A command the rules are asked about: its text, how it is read, the folder it runs in and the project. `words` holds
/// the program and its arguments when no shell reads them.
struct Command {
    std::string text = "";
    Reads shell = Reads::Unknown;
    std::string folder = "", project = "";
    std::vector<std::string> words = {};
    static Command line(const std::string& text, const std::string& shell, const std::string& project, const std::string& folder);
    static Command program(const std::vector<std::string>& words, const std::string& project, const std::string& folder);
};

enum class Answer { Ask, Allow, Deny };

/// What the rules say about a request, and the rule that says it. `offer` is what "Always allow…" would save; nothing when
/// no rule could answer for the request, and then it is not offered.
struct Verdict {
    Answer answer = Answer::Ask;
    std::optional<Rule> rule = std::nullopt;
    bool plain = true;
    std::optional<std::string> offer = std::nullopt;
};

/// What the rules ask the computer. Tests give their own answers.
struct Lookups {
    virtual ~Lookups() = default;
    /// The file a bare program name runs from PATH in this folder. An empty folder is one that is not known: an entry of
    /// PATH that starts from it ends the search. `outside` leaves out the folders inside it.
    virtual std::optional<std::string> on_path(const std::string& name, const std::string& folder, const std::string& outside = "") const;
    virtual bool can_enter(const std::string& folder) const;
    /// The path with its links followed, also when its last parts don't exist.
    virtual std::string real(const std::string& path) const;
    virtual bool is_set(const std::string& variable) const;
};
const Lookups& this_computer();

/// What the rules say about a command, deny first.
Verdict judge_command(const std::vector<Rule>& rules, const std::string& tool, const Command& command, const Lookups& lookups = this_computer());
/// What the rules say about an edit of these files, deny first. The offer is the folder of the first file without a rule,
/// or the file itself when it is in the project folder.
Verdict judge_edit(const std::vector<Rule>& rules, const std::string& tool, const std::string& project, const std::vector<std::string>& files, const Lookups& lookups = this_computer());

/// A rule's words: blanks separate them and quotes of either kind hold one together. The same for every shell.
std::vector<std::string> words_of(const std::string& rule);
/// Why this text can't be a rule for commands; empty when it can.
std::string problem(const std::string& rule);

/// A rule typed by hand (the settings, /rules, or the text beside "Always allow…"). Throws Error with what is wrong with
/// it. A path is kept from the project, with a / at the end of a folder.
Rule make(const std::string& tool, bool allow, const std::string& typed, const std::string& project);

/// What a step a rule refused shows: "Denied by project rule · git push".
std::string denied(const Rule& rule);
/// What the model hears: what the rule names, and not to look for a way around it.
std::string refusal(const Rule& rule);
/// Thrown when a rule refuses a command or an edit. Its message is for the model.
struct Refused : Error {
    explicit Refused(const Rule& rule) : Error(refusal(rule)), shown(denied(rule)) {}
    std::string shown;  ///< What the step shows.
};

}  // namespace mason::saved_rules
