// One JSON object or list a model wrote (docs/design/review-fixes.md §6 and §11). What reads as it stands is taken as it
// stands. Otherwise only the space between values is repaired: a comma before a closing bracket is dropped and missing
// closing brackets are added. What stands between quotes is never changed, and an unfinished piece of text is never
// closed: that is half a file.
#pragma once
#include <optional>
#include <string>

namespace mason {

struct WrittenJson {
    enum class State {
        Whole,       ///< It is complete.
        Closed,      ///< Only closing brackets were missing; they were added.
        Cut,         ///< The reply stopped inside it. What was complete before that is kept.
        Unreadable,  ///< It is not JSON.
    };
    State state = State::Unreadable;
    std::string json;  ///< The value as JSON; for a cut one, its complete part.
    size_t end = 0;    ///< Where it ended in the text.
    size_t open = 0;   ///< How many brackets were still open there.

    /// What the model reads for a call the reply stopped inside of (§6). It is not run.
    static constexpr const char* kCutCall =
        "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts: for a long file, write the first part with write_file, then add the rest with edit_file.";
    /// The same in Chat, which writes no files.
    static constexpr const char* kCutChatCall = "The reply reached its length limit in the middle of this call, so nothing was run. Send it again in smaller parts.";

    /// Whether the call it holds may run. A reply that stopped at its length limit closed nothing itself, so a call that
    /// needed any completion was cut there.
    bool runs(bool length_limit) const { return state == State::Whole || (state == State::Closed && !length_limit); }

    /// Reads the value that begins at `start`, which has to be a "{" or a "[".
    static WrittenJson read(const std::string& text, size_t start = 0);
    /// The same JSON with "�" for what can't be read as text: bytes that are none, and half of a character pair (\ud83d
    /// without its \ude00). A broken character ends no reply (§7).
    static std::string mended(const std::string& json);

    /// What a tool call's arguments say, and whether the reply stopped inside them. Nothing when they are not a JSON object.
    struct Arguments {
        std::string json;
        bool cut = false;
    };
    static std::optional<Arguments> arguments(const std::string& written, bool length_limit);
};

}  // namespace mason
