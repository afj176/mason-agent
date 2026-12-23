// What was typed after /bg, and the answers to the runs it names (docs/design/review-fixes.md §25, Terminal). The words
// and the rules are the same as on Windows.
#pragma once
#include "background.hpp"

namespace mason::background {

/// What was typed after /bg. A command's word followed by nothing but runs' numbers is that command; with anything else
/// after it, it is a request. So "stop 2" stops run 2, and "stop the flicker in the header" is work for a new run.
struct BgCommand {
    std::string verb = {};          ///< list, help, allow, deny, pick, open, apply, discard, stop, or start for a request.
    std::vector<int> numbers = {};  ///< The runs it is about, as /bg numbers them. For "pick": the run and then the choice.
    std::string request = {};       ///< For "start".
    std::string git = {};           ///< For "start": "here" or "init", as start_command takes it.
    std::string files = {};         ///< For "apply": what follows the run's number, "all" or the files' numbers.
    bool sure = false;              ///< For "discard": "yes" follows the numbers, so nothing is asked.
    /// A single word that is no command, alone or with a run's number ("status", "cancel 1"). Started only after asking.
    bool doubtful = false;
};

/// Reads it. `runs` is how many runs /bg lists. Throws with what is missing when a command names no run, or one that isn't
/// there.
BgCommand read_bg_command(const std::string& typed, size_t runs);

/// What answers a waiting run: yes or no, or the choices of its question, each as it is typed.
std::string how_to_answer(size_t number, const TaskStatus& status);

/// A project's runs as `all` lists them: run N is at N - 1.
using Runs = std::vector<std::pair<BackgroundTask, TaskStatus>>;

/// /bg allow 1 2 and /bg deny 1 2: answers each of these runs and says so, a line for each. An OK does not say which
/// choice, so when one of them asks a question with choices nothing is answered and the choices are named.
std::string answer_runs(const Runs& runs, const std::vector<int>& numbers, bool allow, const fs::path& home);
/// /bg pick 1 2: the second choice of the question run 1 asks.
std::string pick_choice(const Runs& runs, int number, int choice, const fs::path& home);

}  // namespace mason::background
