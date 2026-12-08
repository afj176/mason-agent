// What the model asks the user (docs/design/asks.md): ask_user's question with up to four short answers, and
// request_access at Plan, whose answers are the access levels. The app's answers panel, the CLI's numbered answers and
// the engine read the same rows, titles and messages from here.
#pragma once
#include "access.hpp"
#include "session.hpp"

#include <optional>

namespace mason::asks {

inline constexpr size_t kMaxQuestion = 2000;
inline constexpr size_t kMinOptions = 2, kMaxOptions = 4, kMaxOption = 80;
inline constexpr size_t kMaxReason = 300;
/// A question longer than this is titled "Mason is asking"; the reply above the panel has it in full.
inline constexpr size_t kTitleLength = 90;

inline constexpr const char* kQuestionDescription =
    "Ask the user one question when you cannot continue without their answer (a choice only they can make, or a missing fact). Give 2–4 short answers in options when the choice has "
    "clear answers; mark the one you suggest with recommended. The request stops and their reply continues it. Do not use it for things you can find out yourself.";
inline constexpr const char* kAccessDescription =
    "The access level is Plan, so you cannot change files or run commands. When the request needs that, call this with a short reason. The request stops; the user picks a level and "
    "their choice continues it.";
inline constexpr const char* kStayInPlan = "Stay in Plan: describe it instead, without changing files.";
inline constexpr const char* kAccessTitle = "Let Mason change files?";

/// The ask from ask_user's arguments. `options` and `recommended` may be missing (null). Throws Error, in words the model
/// can repair, for a blank or long question, options that are not 2–4 distinct nonblank strings of at most 80
/// characters, or a recommended that is not one of them.
OpenAsk question(const json& arguments);
/// The ask from request_access's arguments. Throws Error for a blank reason or one longer than 300 characters.
OpenAsk access(const json& arguments);

/// One answer: what it says, the muted words after it, and whether it is the recommended one.
struct Row {
    std::string answer, detail;
    bool recommended = false;
};
/// The answers the panel and the CLI list: the options, or the four access answers. Empty for a question without options.
std::vector<Row> rows(const OpenAsk& ask);
/// The panel's title: the question when it is at most 90 characters, else "Mason is asking"; "Let Mason change files?".
std::string title(const OpenAsk& ask);
/// "1–3 or Enter", or "1–4 or Enter · sets the access chip".
std::string hint(const OpenAsk& ask);
/// The row highlighted first (0-based): the recommended one, else the first.
int first_highlight(const OpenAsk& ask);

/// What choosing an answer does: the message sent as the user's next message, and for an access answer the level set first.
struct Picked {
    std::string message;
    std::optional<access_tools::Level> level;
};
/// Answer `number` (1-based), or nothing when there is no such answer.
std::optional<Picked> pick(const OpenAsk& ask, int number);
/// What a typed reply does: a number of an answer picks it; anything else is sent as typed, the level unchanged.
Picked reply(const OpenAsk& ask, const std::string& typed);

}  // namespace mason::asks
