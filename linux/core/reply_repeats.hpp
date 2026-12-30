// A reply that repeats itself is stopped (docs/design/repeating-replies.md §1). A model that got into that does not get out
// by itself, and the reply may be as long as the context.
#pragma once
#include <string>
#include <string_view>
#include <vector>

#include "util.hpp"

namespace mason {

/// Notices while a text arrives that its end is the same piece over and over. Characters are UTF-16 units, as on Windows and
/// macOS, so the same text is stopped at the same place everywhere.
class ReplyRepeats {
public:
    /// How much of the end is looked at, and after how many new characters.
    static constexpr size_t kWindow = 12000, kEvery = 400;
    /// The copies and the characters together that stop words, the letters a piece of them has at least, and what stops
    /// written text.
    static constexpr size_t kCopies = 4, kCharacters = 800, kLetters = 12, kWrittenCopies = 20, kWrittenCharacters = 4000;
    /// The same call with the same arguments this often in one reply.
    static constexpr int kSameCalls = 5;
    /// How often a step is asked again before the run ends.
    static constexpr int kRetries = 2;
    /// What the model reads then. The request it goes with has a repeat penalty (kPenalty).
    static constexpr const char* kAskAgain =
        "Your last response was rejected before any tool ran: it repeated the same text over and over, so it was stopped. Take the next step now with one tool call, or answer in a few sentences. Say everything once.";
    static constexpr double kPenalty = 1.18;

    /// `written`: text that may hold copies on purpose, such as a file.
    explicit ReplyRepeats(bool written) : written_(written) {}
    /// Takes the next part of the text, in UTF-8. True once the end repeats.
    bool add(std::string_view part);
    /// The end repeats: nothing that comes after it is looked at.
    bool found() const { return found_; }
    /// How many characters at the end of the text so far come after the first copy.
    size_t excess() const { return found_ ? total_ - kept_ : 0; }

private:
    void unit(char16_t one);
    void look();
    bool written_, found_ = false;
    std::vector<char16_t> tail_;
    size_t fresh_ = 0, total_ = 0, kept_ = 0;
    /// A character whose bytes have not all arrived.
    unsigned code_ = 0;
    int missing_ = 0;
};

/// The model's reply repeated itself and was stopped. Never asked again as a dropped connection.
struct ReplyRepeated : Error {
    static constexpr const char* kWords = "The model kept repeating itself, so Mason stopped the reply. Try again, or choose another model.";
    ReplyRepeated() : Error(kWords) {}
};

}  // namespace mason
