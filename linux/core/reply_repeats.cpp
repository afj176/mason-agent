#include "reply_repeats.hpp"

#include <algorithm>

namespace mason {

namespace {
bool lettered(const char16_t* piece, size_t length) {
    size_t letters = 0;
    for (size_t at = 0; at < length; at++) {
        const char16_t c = piece[at];
        const bool letter = (c >= u'a' && c <= u'z') || (c >= u'A' && c <= u'Z') || (c >= 0x00C0 && c < 0x2000) || (c >= 0x3040 && c < 0xD800);
        if (letter && ++letters >= ReplyRepeats::kLetters) return true;
    }
    return false;
}

/// The copies seem to begin early when the text before them ends the same way. The first one is kept to the end of its line,
/// or of its sentence when it has no line break.
size_t to_end(const std::vector<char16_t>& text, size_t first, size_t piece) {
    for (size_t more = 0; more < piece; more++) {
        if (text[first + more - 1] == u'\n') return more;
    }
    for (size_t more = 0; more < piece; more++) {
        if (first + more < 2 || text[first + more - 1] != u' ') continue;
        const char16_t before = text[first + more - 2];
        if (before == u'.' || before == u'!' || before == u'?') return more;
    }
    return 0;
}
}  // namespace

bool ReplyRepeats::add(std::string_view part) {
    for (const char raw : part) {
        const unsigned char byte = static_cast<unsigned char>(raw);
        if ((byte & 0xC0) == 0x80 && missing_ > 0) {
            code_ = (code_ << 6) | (byte & 0x3Fu);
            if (--missing_ > 0) continue;
            if (code_ >= 0x10000) {
                unit(static_cast<char16_t>(0xD800 + ((code_ - 0x10000) >> 10)));
                unit(static_cast<char16_t>(0xDC00 + ((code_ - 0x10000) & 0x3FF)));
            } else {
                unit(static_cast<char16_t>(code_));
            }
            continue;
        }
        missing_ = byte >= 0xF0 ? 3 : byte >= 0xE0 ? 2 : byte >= 0xC0 ? 1 : 0;
        if (missing_ > 0) code_ = byte & (0x3Fu >> missing_);
        else unit(byte < 0x80 ? static_cast<char16_t>(byte) : u'\uFFFD');
    }
    return found_;
}

void ReplyRepeats::unit(char16_t one) {
    total_++;
    if (found_) return;
    if (tail_.size() == 2 * kWindow) tail_.erase(tail_.begin(), tail_.begin() + static_cast<std::ptrdiff_t>(kWindow));
    tail_.push_back(one);
    // The looks come at the same places however the text was cut into parts.
    if (++fresh_ < kEvery) return;
    fresh_ = 0;
    look();
}

void ReplyRepeats::look() {
    const size_t held = tail_.size(), length = std::min(held, kWindow), last = held - 1;
    if (length < kCharacters) return;
    // same[p]: for how many characters, from the end, the text equals itself p characters earlier (the Z function).
    std::vector<size_t> same(length / kCopies + 1);
    for (size_t p = 1, from = 0, to = 0; p <= length / kCopies; p++) {
        size_t run = p < to ? std::min(to - p, same[p - from]) : 0;
        while (p + run < length && tail_[last - run] == tail_[last - p - run]) run++;
        same[p] = run;
        if (p + run > to) {
            from = p;
            to = p + run;
        }
        const size_t span = p + run;
        if (span < kCharacters || span < kCopies * p) continue;
        // The shortest piece decides: a longer one is only several of it.
        const bool words = !written_ && lettered(tail_.data() + held - p, p);
        if (!words && (span < kWrittenCharacters || span < kWrittenCopies * p)) return;
        const size_t first = held - span + p;
        found_ = true;
        kept_ = total_ - held + first + to_end(tail_, first, p);
        return;
    }
}

}  // namespace mason
