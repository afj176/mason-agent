// Stepping out of the Auto sandbox for one command, the way Codex asks to run a command with escalated permissions.
// run_command and run_shell take two optional fields together: outside_sandbox (true) and reason. In Auto the user is
// asked first; if they allow it, that one command runs with their account, network and environment, like a reviewed
// command at the other access levels. A saved project rule for the command answers the same way it does there. Outside
// Auto every command is already reviewed and runs outside the sandbox, so the fields change nothing.
// The same words as Windows (CodeStepOut), CodeModelWords and CodeReasoning.
#pragma once
#include "session.hpp"
#include "util.hpp"

#include <nlohmann/json.hpp>

namespace mason {

namespace step_out {
constexpr size_t kReasonLimit = 300;
extern const char* const kTitle;
/// Added to a sandboxed command's failure, so the model knows the way out exists and when to use it.
extern const char* const kHint;
/// What the tool guide says about the two fields (appended to the run_command and run_shell descriptions).
extern const char* const kFields;

/// Whether the arguments carry either field at all.
bool asked(const nlohmann::json& arguments);
/// Whether the two fields ask to step out. They must come together, with a nonblank reason of at most 300 characters;
/// anything else throws. Outside Auto the answer is false: the command is reviewed and runs outside the sandbox anyway.
bool wanted(const nlohmann::json& arguments, Permission permission);
/// The approval's detail: the model's reason, then what allowing it means.
std::string detail(const std::string& reason, const std::string& directory, double seconds = 120);
/// A command as a question names it: its first line, at most 80 characters.
std::string first_words(const std::string& command);
/// A command's time limit in words: "2 minutes", "45 seconds".
std::string seconds_words(double seconds);
/// The step's receipt once the user allowed it, so the step says it ran outside the sandbox.
std::string receipt(const std::string& subject);
/// The command result with the hint added: as a "sandbox" field when the result is a JSON object, else on its own line.
std::string with_hint(const std::string& result);

/// When a sandboxed command fails, whether the sandbox caused it (docs/design/harness-speed.md §6): no name resolution
/// or connection (the sandbox has no internet), a write the read-only system refused outside the project, or the
/// sandbox refusing to start the program. Then the harness asks the user, Codex-style, instead of the model.
struct Cause {
    bool internet = false;   ///< a network failure; otherwise the sandbox blocked it
    std::string title;       ///< "This needs the internet" or "This was blocked by the sandbox"
    std::string line;        ///< "`dotnet restore` couldn't reach api.nuget.org from the sandbox."
    std::string folder;      ///< the folder to offer for a refused write (docs/design/sandbox.md §2), when there is one
    std::string host;        ///< the host the command could not reach, when the output names it
};
/// `refused` is what the sandbox itself reported (CommandResult::refused); without it the output's own words decide.
std::optional<Cause> cause(const std::string& command, const std::string& output, const std::string& workspace, const std::vector<std::string>& refused = {});
inline constexpr const char* kInternetTitle = "This needs the internet";
inline constexpr const char* kBlockedTitle = "This was blocked by the sandbox";
inline constexpr const char* kRunOutside = "Run outside the sandbox";
inline constexpr const char* kAllowInternet = "Allow internet for this project";
inline constexpr const char* kKeepBlocked = "Keep blocked";
/// Added to the original failure when the user keeps it blocked.
inline constexpr const char* kKeptBlocked = "The user kept this blocked.";
/// "Allow writing to <folder> for this project" and "Allow <host> for this project".
std::string allow_folder(const std::string& folder);
std::string allow_host(const std::string& host);
/// Only the choices that apply, in this order: Allow writing to the folder (when one can be offered), Allow the host
/// (when the project's internet does not ask yet; Allow internet when no host is named), Run outside the sandbox,
/// Keep blocked.
std::vector<std::string> choices(const Cause& found, bool internet_asks);
}  // namespace step_out

/// What the app and the command line say when a session has no model of its own: none at all, or one Mason picked.
namespace model_words {
inline constexpr const char* kNoModelTitle = "Choose a model first";
inline constexpr const char* kNoModel = "This session has no model to run. Add or start one in Models, then send again.";
inline constexpr const char* kPickRunning = "it is the model running now";
inline constexpr const char* kPickRecent = "you used it last";
/// What `/roles` and `/role` answer.
inline constexpr const char* kOneModel = "Mason uses one model. Pick it with /model.";
inline constexpr const char* kPickFirst = "it is the first saved model";
/// "Using Qwen4 · this session had no model, so Mason picked it because it is the model running now. Change it in the title bar."
inline std::string picked(const std::string& model, const std::string& why) {
    return "Using " + model + " · this session had no model, so Mason picked it because " + why + ". Change it in the title bar.";
}
}  // namespace model_words

/// The model's thinking kept with each reply, so the conversation shows it the way Codex and Claude do.
namespace reasoning {
/// How much thinking one reply keeps; longer thinking keeps its end, which leads into the reply.
constexpr size_t kLimit = 24000;
/// The header over finished thinking.
inline constexpr const char* kCaption = "Thought";
inline std::string keep(const std::string& text) {
    const std::string trimmed = trim(text);
    return utf8_length(trimmed) <= kLimit ? trimmed : "…" + utf8_suffix(trimmed, kLimit);
}
}  // namespace reasoning

}  // namespace mason
