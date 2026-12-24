#include "rx.hpp"

#include <algorithm>
#include <cstdint>
#include <functional>
#include <utility>

namespace mason::rx {

size_t work_limit = 200'000'000;

namespace {

constexpr size_t kNone = std::string::npos;
constexpr uint32_t kNoEnd = UINT32_MAX;
/// How long a pattern may be once its counts are written out, how deep its groups may lie in each other, and how many
/// open choices a pattern with \1 may leave behind.
constexpr size_t kMaxSteps = 100'000;
constexpr int kMaxDepth = 200;
constexpr size_t kMaxChoices = 4'000'000;

enum class Op : uint8_t { Char, Fold, Any, Set, Jump, Split, Save, Begin, End, Word, NotWord, Ahead, NotAhead, Back, Enter, Again, Accept };

struct Step {
    Op op;
    uint32_t a = 0, b = 0;
};

/// The characters in brackets, or of a class such as \w.
struct CharSet {
    bool low[128] = {};
    std::vector<std::pair<char32_t, char32_t>> high;
    bool all_high = false, negated = false;  ///< `negated` is about the characters above 127; `low` holds the answer itself
    bool has(char32_t c) const {
        if (c < 128) return low[c];
        const bool named = all_high || std::any_of(high.begin(), high.end(), [&](const auto& range) { return c >= range.first && c <= range.second; });
        return named != negated;
    }
};

bool word(char32_t c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_'; }
bool letter(char32_t c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }

/// The character at `at`, and where the next one begins. A byte that is no UTF-8 is a character of its own.
char32_t read(const char* text, size_t size, size_t at, size_t& next) {
    const auto byte = [&](size_t i) { return static_cast<unsigned char>(text[i]); };
    const unsigned char lead = byte(at);
    next = at + 1;
    if (lead < 0x80) return lead;
    const size_t length = lead >= 0xF0 && lead < 0xF5 ? 4 : lead >= 0xE0 && lead < 0xF0 ? 3 : lead >= 0xC2 && lead < 0xE0 ? 2 : 0;
    if (length == 0 || at + length > size) return 0x110000 + lead;
    char32_t c = lead & (0x7F >> length);
    for (size_t i = 1; i < length; i++) {
        if ((byte(at + i) & 0xC0) != 0x80) return 0x110000 + lead;
        c = (c << 6) | (byte(at + i) & 0x3F);
    }
    next = at + length;
    return c;
}

/// The first byte a character is written with.
unsigned char lead_byte(char32_t c) {
    if (c >= 0x110000) return static_cast<unsigned char>(c - 0x110000);
    if (c < 0x80) return static_cast<unsigned char>(c);
    if (c < 0x800) return static_cast<unsigned char>(0xC0 | (c >> 6));
    if (c < 0x10000) return static_cast<unsigned char>(0xE0 | (c >> 12));
    return static_cast<unsigned char>(0xF0 | (c >> 18));
}

}  // namespace

struct Program {
    std::vector<Step> steps;
    std::vector<CharSet> sets;
    uint32_t groups = 1;      ///< with the whole match as group 0
    uint32_t marks = 0;       ///< loops whose body can match nothing: where each of their rounds began
    bool any_case = false;
    bool repeats = false;     ///< it has a \1
    bool start_only = false;  ///< every way through it begins with ^
    bool skips = false;       ///< a match takes at least one character, and `first` says which bytes it can begin with
    bool first[256] = {};
};

namespace {

// ---- reading a pattern -------------------------------------------------------------------------------------------

struct Node {
    enum Kind { Nothing, One, Any, Set, Begin, End, Word, NotWord, Back, Group, Ahead, NotAhead, All, Either, Repeat };
    Kind kind = Nothing;
    char32_t code = 0;
    uint32_t index = 0;             ///< a set, or a group (0: one that is not kept)
    uint32_t least = 0, most = 0;   ///< how often a Repeat takes its part
    bool lazy = false;
    std::vector<Node> parts;
};

Node plain(Node::Kind kind, char32_t code = 0, uint32_t index = 0) {
    Node node;
    node.kind = kind;
    node.code = code;
    node.index = index;
    return node;
}

class Parser {
public:
    Parser(const std::string& text, Program& out) : text_(text), any_case_(out.any_case), out_(out) {}

    void build() {
        const Node whole = either(0);
        if (at_ < text_.size()) throw regex_error("a ) has no ( before it");
        emit(whole);
        put(Op::Accept);
        look_at_the_start();
    }

private:
    bool more() const { return at_ < text_.size(); }
    char32_t take() {
        size_t next = at_;
        const char32_t c = read(text_.data(), text_.size(), at_, next);
        at_ = next;
        return c;
    }

    Node either(int depth) {
        if (depth > kMaxDepth) throw regex_error("too many groups inside each other");
        Node options = plain(Node::Either);
        options.parts.push_back(sequence(depth));
        while (more() && text_[at_] == '|') {
            at_++;
            options.parts.push_back(sequence(depth));
        }
        if (options.parts.size() > 1) return options;
        Node only = std::move(options.parts.front());
        return only;
    }

    Node sequence(int depth) {
        Node all = plain(Node::All);
        while (more() && text_[at_] != '|' && text_[at_] != ')') {
            Node piece = atom(depth);
            for (int wraps = 0; repeat(piece);) {
                if (++wraps > kMaxDepth) throw regex_error("too many repeats of repeats");
            }
            all.parts.push_back(std::move(piece));
        }
        return all;
    }

    Node atom(int depth) {
        const char c = text_[at_];
        switch (c) {
            case '^': at_++; return plain(Node::Begin);
            case '$': at_++; return plain(Node::End);
            case '.': at_++; return plain(Node::Any);
            case '(': return group(depth);
            case '[': return brackets();
            case '\\': return escape();
            case '*': case '+': case '?': throw regex_error(std::string("a ") + c + " has nothing before it to repeat");
            default: return plain(Node::One, take());
        }
    }

    Node group(int depth) {
        at_++;
        Node node = plain(Node::Group);
        if (more() && text_[at_] == '?') {
            const char kind = at_ + 1 < text_.size() ? text_[at_ + 1] : '\0';
            if (kind != ':' && kind != '=' && kind != '!') throw regex_error("after (? only : = and ! are known");
            if (kind != ':') node.kind = kind == '=' ? Node::Ahead : Node::NotAhead;
            at_ += 2;
        } else {
            node.index = out_.groups++;
            open_.push_back(node.index);
        }
        node.parts.push_back(either(depth + 1));
        if (!more()) throw regex_error("a ( is not closed");
        at_++;
        if (node.index != 0) open_.pop_back();
        return node;
    }

    static void add_class(CharSet& set, char kind) {
        const char lower = static_cast<char>(kind | 0x20);
        const bool inverse = kind != lower;
        for (char32_t c = 0; c < 128; c++) {
            const bool in = lower == 'd' ? c >= '0' && c <= '9' : lower == 'w' ? word(c) : c == ' ' || (c >= '\t' && c <= '\r');
            if (in != inverse) set.low[c] = true;
        }
        if (inverse) set.all_high = true;
    }

    uint32_t keep(CharSet set, bool negated) {
        for (char32_t c = 'a'; any_case_ && c <= 'z'; c++) set.low[c] = set.low[c - 32] = set.low[c] || set.low[c - 32];
        if (negated) {
            for (bool& in : set.low) in = !in;
            set.negated = true;
        }
        out_.sets.push_back(std::move(set));
        return static_cast<uint32_t>(out_.sets.size() - 1);
    }

    /// A character written as an escape that means the same inside and outside brackets.
    char32_t escaped_character() {
        const char32_t c = take();
        const auto hexadecimal = [&](int digits) {
            char32_t value = 0;
            for (int i = 0; i < digits; i++) {
                const char d = more() ? text_[at_] : '\0';
                const int part = d >= '0' && d <= '9' ? d - '0' : d >= 'a' && d <= 'f' ? d - 'a' + 10 : d >= 'A' && d <= 'F' ? d - 'A' + 10 : -1;
                if (part < 0) throw regex_error(digits == 2 ? "\\x needs two hexadecimal digits" : "\\u needs four hexadecimal digits");
                value = value * 16 + static_cast<char32_t>(part);
                at_++;
            }
            return value;
        };
        switch (c) {
            case 't': return '\t';
            case 'n': return '\n';
            case 'r': return '\r';
            case 'f': return '\f';
            case 'v': return '\v';
            case '0': return 0;
            case 'x': return hexadecimal(2);
            case 'u': return hexadecimal(4);
            case 'c':
                if (!more() || !letter(static_cast<unsigned char>(text_[at_]))) throw regex_error("\\c needs a letter");
                return take() % 32;
            default: return c;
        }
    }

    Node escape() {
        at_++;
        if (!more()) throw regex_error("it ends with a \\");
        const char c = text_[at_];
        if (c == 'b' || c == 'B') {
            at_++;
            return plain(c == 'b' ? Node::Word : Node::NotWord);
        }
        if (is_class(c)) {
            at_++;
            CharSet set;
            add_class(set, c);
            return plain(Node::Set, 0, keep(std::move(set), false));
        }
        if (c >= '1' && c <= '9') {
            uint32_t number = 0;
            while (more() && text_[at_] >= '0' && text_[at_] <= '9' && number < 1000) number = number * 10 + static_cast<uint32_t>(text_[at_++] - '0');
            if (number >= out_.groups || std::find(open_.begin(), open_.end(), number) != open_.end()) throw regex_error("\\" + std::to_string(number) + " has no finished group before it");
            out_.repeats = true;
            return plain(Node::Back, 0, number);
        }
        return plain(Node::One, escaped_character());
    }

    static bool is_class(char c) { return c == 'd' || c == 'D' || c == 'w' || c == 'W' || c == 's' || c == 'S'; }

    Node brackets() {
        at_++;
        CharSet set;
        bool negated = false;
        if (more() && text_[at_] == '^') { negated = true; at_++; }
        const auto add = [&](char32_t from, char32_t to) {
            for (char32_t c = from; c <= to && c < 128; c++) set.low[c] = true;
            if (to >= 128) set.high.emplace_back(std::max<char32_t>(from, 128), to);
        };
        while (true) {
            if (!more()) throw regex_error("a [ is not closed");
            if (text_[at_] == ']') { at_++; break; }
            if (named_class(set)) continue;
            bool whole_class = false;
            const auto one = [&]() -> char32_t {
                if (text_[at_] != '\\') return take();
                at_++;
                if (!more()) throw regex_error("a [ is not closed");
                if (is_class(text_[at_])) { add_class(set, text_[at_++]); whole_class = true; return 0; }
                if (text_[at_] == 'b') { at_++; return '\b'; }
                return escaped_character();
            };
            const char32_t from = one();
            if (whole_class) continue;
            if (at_ + 1 < text_.size() && text_[at_] == '-' && text_[at_ + 1] != ']') {
                at_++;
                const char32_t to = one();
                if (whole_class) {
                    add(from, from);
                    add('-', '-');
                } else if (to < from) {
                    throw regex_error("a range in [ ] is the wrong way round");
                } else {
                    add(from, to);
                }
                continue;
            }
            add(from, from);
        }
        return plain(Node::Set, 0, keep(std::move(set), negated));
    }

    /// [:alpha:] and the like, inside brackets.
    bool named_class(CharSet& set) {
        if (text_.compare(at_, 2, "[:") != 0) return false;
        const size_t end = text_.find(":]", at_ + 2);
        if (end == std::string::npos) return false;
        const std::string name = text_.substr(at_ + 2, end - at_ - 2);
        const auto in = [&](char32_t c) {
            const bool digit = c >= '0' && c <= '9', visible = c > 32 && c < 127;
            if (name == "alpha") return letter(c);
            if (name == "digit" || name == "d") return digit;
            if (name == "alnum") return letter(c) || digit;
            if (name == "word" || name == "w") return word(c);
            if (name == "space" || name == "s") return c == ' ' || (c >= '\t' && c <= '\r');
            if (name == "blank") return c == ' ' || c == '\t';
            if (name == "upper") return letter(c) && c < 'a';
            if (name == "lower") return letter(c) && c >= 'a';
            if (name == "xdigit") return digit || ((c | 0x20) >= 'a' && (c | 0x20) <= 'f' && letter(c));
            if (name == "punct") return visible && !letter(c) && !digit;
            if (name == "graph") return visible;
            if (name == "print") return visible || c == ' ';
            if (name == "cntrl") return c < 32 || c == 127;
            throw regex_error("[:" + name + ":] is not a known class");
        };
        for (char32_t c = 0; c < 128; c++) set.low[c] = in(c) || set.low[c];
        at_ = end + 2;
        return true;
    }

    /// {2}, {2,} or {2,5} at this place. Anything else that begins with { is text.
    bool counted(uint32_t& least, uint32_t& most) {
        size_t at = at_ + 1;
        const auto number = [&](uint32_t& value) {
            const size_t start = at;
            value = 0;
            while (at < text_.size() && text_[at] >= '0' && text_[at] <= '9') {
                value = std::min<uint32_t>(value * 10 + static_cast<uint32_t>(text_[at] - '0'), 1'000'000);
                at++;
            }
            return at > start;
        };
        if (!number(least)) return false;
        most = least;
        if (at < text_.size() && text_[at] == ',') {
            at++;
            if (!number(most)) most = kNoEnd;
        }
        if (at >= text_.size() || text_[at] != '}') return false;
        if (most < least) throw regex_error("a count in { } is the wrong way round");
        at_ = at + 1;
        return true;
    }

    bool repeat(Node& piece) {
        if (!more()) return false;
        uint32_t least = 0, most = kNoEnd;
        const char c = text_[at_];
        if (c == '*') at_++;
        else if (c == '+') { least = 1; at_++; }
        else if (c == '?') { most = 1; at_++; }
        else if (c != '{' || !counted(least, most)) return false;
        Node node = plain(Node::Repeat);
        node.least = least;
        node.most = most;
        if (more() && text_[at_] == '?') { node.lazy = true; at_++; }
        node.parts.push_back(std::move(piece));
        piece = std::move(node);
        return true;
    }

    // ---- writing it as steps ----

    size_t here() const { return out_.steps.size(); }
    void put(Op op, size_t a = 0, size_t b = 0) {
        if (here() >= kMaxSteps) throw regex_error("it is too long once its counts are written out");
        out_.steps.push_back({op, static_cast<uint32_t>(a), static_cast<uint32_t>(b)});
    }
    /// Which of the two ways a split tries first: into the part, or past it.
    void aim(size_t split, bool lazy) {
        out_.steps[split].a = static_cast<uint32_t>(lazy ? here() : split + 1);
        out_.steps[split].b = static_cast<uint32_t>(lazy ? split + 1 : here());
    }

    static bool can_be_empty(const Node& node) {
        switch (node.kind) {
            case Node::One: case Node::Any: case Node::Set: return false;
            case Node::Group: return can_be_empty(node.parts.front());
            case Node::All: return std::all_of(node.parts.begin(), node.parts.end(), can_be_empty);
            case Node::Either: return std::any_of(node.parts.begin(), node.parts.end(), can_be_empty);
            case Node::Repeat: return node.least == 0 || can_be_empty(node.parts.front());
            default: return true;
        }
    }

    void emit(const Node& node) {
        switch (node.kind) {
            case Node::Nothing: return;
            case Node::One:
                if (any_case_ && letter(node.code)) put(Op::Fold, node.code | 0x20, node.code & ~0x20u);
                else put(Op::Char, node.code);
                return;
            case Node::Any: put(Op::Any); return;
            case Node::Set: put(Op::Set, node.index); return;
            case Node::Begin: put(Op::Begin); return;
            case Node::End: put(Op::End); return;
            case Node::Word: put(Op::Word); return;
            case Node::NotWord: put(Op::NotWord); return;
            case Node::Back: put(Op::Back, node.index); return;
            case Node::Group:
                if (node.index != 0) put(Op::Save, 2 * node.index);
                emit(node.parts.front());
                if (node.index != 0) put(Op::Save, 2 * node.index + 1);
                return;
            case Node::Ahead:
            case Node::NotAhead: {
                const size_t look = here();
                put(node.kind == Node::Ahead ? Op::Ahead : Op::NotAhead);
                emit(node.parts.front());
                put(Op::Accept);
                out_.steps[look].a = static_cast<uint32_t>(here());
                return;
            }
            case Node::All:
                for (const Node& part : node.parts) emit(part);
                return;
            case Node::Either: {
                std::vector<size_t> ends;
                for (size_t i = 0; i + 1 < node.parts.size(); i++) {
                    const size_t split = here();
                    put(Op::Split);
                    emit(node.parts[i]);
                    ends.push_back(here());
                    put(Op::Jump);
                    aim(split, false);
                }
                emit(node.parts.back());
                for (const size_t end : ends) out_.steps[end].a = static_cast<uint32_t>(here());
                return;
            }
            case Node::Repeat: {
                const Node& part = node.parts.front();
                for (uint32_t i = 0; i < node.least; i++) {
                    const size_t before = here();
                    emit(part);
                    if (here() == before) return;  // a part without steps is the same however often it is taken
                }
                if (node.most == kNoEnd) {
                    // A round that takes nothing would begin again at the same place for ever, so it doesn't count.
                    const bool hollow = can_be_empty(part);
                    const size_t split = here(), mark = hollow ? out_.marks++ : 0;
                    put(Op::Split);
                    if (hollow) put(Op::Enter, mark);
                    emit(part);
                    put(hollow ? Op::Again : Op::Jump, split, mark);
                    aim(split, node.lazy);
                    return;
                }
                std::vector<size_t> splits;
                for (uint32_t i = node.least; i < node.most; i++) {
                    const size_t split = here();
                    splits.push_back(split);
                    put(Op::Split);
                    emit(part);
                    if (here() == split + 1) break;
                }
                for (const size_t split : splits) aim(split, node.lazy);
                return;
            }
        }
    }

    /// What a match can begin with, so a search passes over the rest of the text quickly.
    void look_at_the_start() {
        const auto walk = [&](bool through_begin, const std::function<void(const Step&)>& meet) {
            std::vector<uint32_t> todo = {0};
            std::vector<bool> seen(out_.steps.size());
            while (!todo.empty()) {
                const uint32_t at = todo.back();
                todo.pop_back();
                if (seen[at]) continue;
                seen[at] = true;
                const Step& step = out_.steps[at];
                switch (step.op) {
                    case Op::Jump: case Op::Again: case Op::Ahead: case Op::NotAhead: todo.push_back(step.a); break;
                    case Op::Split: todo.push_back(step.a); todo.push_back(step.b); break;
                    case Op::Begin: if (!through_begin) break; [[fallthrough]];
                    case Op::Save: case Op::Enter: case Op::End: case Op::Word: case Op::NotWord: todo.push_back(at + 1); break;
                    default: meet(step);
                }
            }
        };
        out_.start_only = true;
        walk(false, [&](const Step&) { out_.start_only = false; });
        out_.skips = true;
        walk(true, [&](const Step& step) {
            const auto all_high = [&] { std::fill(std::begin(out_.first) + 128, std::end(out_.first), true); };
            if (step.op == Op::Char) out_.first[lead_byte(step.a)] = true;
            else if (step.op == Op::Fold) out_.first[step.a] = out_.first[step.b] = true;
            else if (step.op == Op::Any) std::fill(std::begin(out_.first), std::end(out_.first), true);
            else if (step.op == Op::Set) {
                const CharSet& set = out_.sets[step.a];
                for (size_t c = 0; c < 128; c++) out_.first[c] = out_.first[c] || set.low[c];
                if (set.negated || set.all_high || !set.high.empty()) all_high();
            } else {
                out_.skips = false;
            }
        });
    }

    const std::string& text_;
    const bool any_case_;
    Program& out_;
    size_t at_ = 0;
    std::vector<uint32_t> open_;
};

// ---- matching ----------------------------------------------------------------------------------------------------

/// The places in a pattern that are possible at one character, the preferred one first, each with where its groups are.
struct Places {
    std::vector<uint32_t> steps;
    std::vector<size_t> slots;
    void clear() { steps.clear(); slots.clear(); }
};

struct Todo {
    uint32_t step;
    uint32_t slot;  ///< kNoEnd: go on at `step`. Otherwise put `old` back into this slot.
    size_t old;
};

/// What one search works with, kept for the next search on the same thread.
struct Room {
    Places now, next;
    std::vector<uint64_t> seen;
    uint64_t round = 0;
    std::vector<Todo> todo;
    std::vector<size_t> working;
};

Room& room(size_t depth) {
    static thread_local std::vector<std::unique_ptr<Room>> rooms;
    while (rooms.size() <= depth) rooms.push_back(std::make_unique<Room>());
    return *rooms[depth];
}

class Search {
public:
    struct How {
        bool whole = false;      ///< the match must end with the text
        bool here = false;       ///< and begin where the search does
        bool not_empty = false;  ///< nothing at the first character does not count
    };

    Search(const Program& program, const char* text, size_t size) : program_(program), text_(text), size_(size) {}

    /// `slots` gets where the groups begin and end, two for each of them; empty when only the answer is wanted.
    bool find(size_t from, How how, std::vector<size_t>& slots) {
        if (program_.start_only) {
            if (from > 0) return false;
            how.here = true;
        }
        return program_.repeats ? one_by_one(from, how, slots) : together(0, from, how, slots, 0);
    }

private:
    bool boundary(size_t at) const {
        const bool before = at > 0 && word(static_cast<unsigned char>(text_[at - 1])), after = at < size_ && word(static_cast<unsigned char>(text_[at]));
        return before != after;
    }

    bool takes(const Step& step, char32_t c) const {
        switch (step.op) {
            case Op::Char: return c == step.a;
            case Op::Fold: return c == step.a || c == step.b;
            case Op::Any: return c != '\n' && c != '\r';
            case Op::Set: return program_.sets[step.a].has(c);
            default: return false;
        }
    }

    /// Adds every place that can be reached from `start` without taking a character.
    void follow(Room& space, Places& into, uint32_t start, size_t at, size_t depth) {
        const size_t width = space.working.size();
        space.todo.push_back({start, kNoEnd, 0});
        while (!space.todo.empty()) {
            const Todo next = space.todo.back();
            space.todo.pop_back();
            if (next.slot != kNoEnd) {
                space.working[next.slot] = next.old;
                continue;
            }
            for (uint32_t place = next.step;;) {
                if (space.seen[place] == space.round) break;
                space.seen[place] = space.round;
                const Step& step = program_.steps[place];
                bool on = true;
                uint32_t to = place + 1;
                switch (step.op) {
                    case Op::Jump: case Op::Again: to = step.a; break;
                    case Op::Split:
                        space.todo.push_back({step.b, kNoEnd, 0});
                        to = step.a;
                        break;
                    case Op::Save:
                        if (step.a < width) {
                            space.todo.push_back({0, step.a, space.working[step.a]});
                            space.working[step.a] = at;
                        }
                        break;
                    case Op::Enter: break;
                    case Op::Begin: on = at == 0; break;
                    case Op::End: on = at == size_; break;
                    case Op::Word: on = boundary(at); break;
                    case Op::NotWord: on = !boundary(at); break;
                    case Op::Ahead: case Op::NotAhead: {
                        std::vector<size_t> none;
                        How how;
                        how.here = true;
                        on = together(place + 1, at, how, none, depth + 1) == (step.op == Op::Ahead);
                        to = step.a;
                        break;
                    }
                    default:
                        into.steps.push_back(place);
                        into.slots.insert(into.slots.end(), space.working.begin(), space.working.end());
                        on = false;
                }
                if (!on || tired_) break;
                place = to;
            }
        }
    }

    /// One pass over the text with every possible place at once.
    bool together(uint32_t start, size_t from, const How& how, std::vector<size_t>& slots, size_t depth) {
        Room& space = room(depth);
        const size_t width = slots.size();
        if (space.seen.size() < program_.steps.size()) space.seen.resize(program_.steps.size(), 0);
        space.now.clear();
        space.next.clear();
        const bool skips = depth == 0 && program_.skips && !how.here;
        bool found = false;
        for (size_t at = from;;) {
            if (space.now.steps.empty()) {
                if (found || (how.here && at > from)) break;
                if (skips) {
                    while (at < size_ && !program_.first[static_cast<unsigned char>(text_[at])]) at++;
                    if (at >= size_) break;
                }
                space.round++;
            }
            const bool can_begin = !skips || (at < size_ && program_.first[static_cast<unsigned char>(text_[at])]);
            if (!found && can_begin && (at == from || !how.here)) {
                space.working.assign(width, kNone);
                if (width > 0) space.working[0] = at;
                follow(space, space.now, start, at, depth);
            }
            // Only a look ahead can make this longer than the text: it reads on from every character it is tried at.
            if (depth > 0 && (work_ += space.now.steps.size() + 1) > work_limit) tired_ = true;
            if (tired_) return false;
            size_t after = at;
            const char32_t c = at < size_ ? read(text_, size_, at, after) : 0;
            space.round++;
            for (size_t i = 0; i < space.now.steps.size(); i++) {
                const Step& step = program_.steps[space.now.steps[i]];
                if (step.op == Op::Accept) {
                    if ((how.whole && at != size_) || (how.not_empty && at == from)) continue;
                    found = true;
                    if (width == 0) return true;
                    std::copy_n(space.now.slots.begin() + static_cast<std::ptrdiff_t>(i * width), width, slots.begin());
                    slots[1] = at;
                    break;  // the places after this one are less preferred
                }
                if (at >= size_ || !takes(step, c)) continue;
                space.working.assign(space.now.slots.begin() + static_cast<std::ptrdiff_t>(i * width), space.now.slots.begin() + static_cast<std::ptrdiff_t>((i + 1) * width));
                follow(space, space.next, space.now.steps[i] + 1, after, depth);
            }
            std::swap(space.now, space.next);
            space.next.clear();
            if (at >= size_) break;
            at = after;
        }
        return found && !tired_;
    }

    /// For a pattern with \1, where the text of a group decides what comes later: one way after the other, with the
    /// open choices in a list of their own.
    bool one_by_one(size_t from, const How& how, std::vector<size_t>& slots) {
        std::vector<size_t> all(2 * program_.groups + program_.marks);
        for (size_t at = from;;) {
            if (program_.skips && !how.here) {
                while (at < size_ && !program_.first[static_cast<unsigned char>(text_[at])]) at++;
                if (at >= size_) return false;
            }
            std::fill(all.begin(), all.end(), kNone);
            How now = how;
            now.not_empty = how.not_empty && at == from;
            const size_t end = walk(0, at, now, all);
            if (end != kNone) {
                all[0] = at;
                all[1] = end;
                std::copy_n(all.begin(), slots.size(), slots.begin());
                return true;
            }
            if (tired_ || how.here || at >= size_) return false;
            read(text_, size_, at, at);
        }
    }

    size_t walk(uint32_t place, size_t at, const How& how, std::vector<size_t>& slots) {
        const size_t start = at;
        std::vector<Todo> choices;
        const auto set = [&](size_t slot, size_t value) {
            choices.push_back({0, static_cast<uint32_t>(slot), slots[slot]});
            slots[slot] = value;
        };
        while (true) {
            if (++work_ > work_limit || choices.size() > kMaxChoices) {
                tired_ = true;
                return kNone;
            }
            const Step& step = program_.steps[place];
            bool on = true;
            uint32_t to = place + 1;
            switch (step.op) {
                case Op::Jump: to = step.a; break;
                case Op::Split:
                    choices.push_back({step.b, kNoEnd, at});
                    to = step.a;
                    break;
                case Op::Save: set(step.a, at); break;
                case Op::Enter: set(2 * program_.groups + step.a, at); break;
                case Op::Again:
                    on = slots[2 * program_.groups + step.b] != at;
                    to = step.a;
                    break;
                case Op::Begin: on = at == 0; break;
                case Op::End: on = at == size_; break;
                case Op::Word: on = boundary(at); break;
                case Op::NotWord: on = !boundary(at); break;
                case Op::Ahead: case Op::NotAhead: {
                    std::vector<size_t> inside = slots;
                    on = (walk(place + 1, at, {}, inside) != kNone) == (step.op == Op::Ahead);
                    if (tired_) return kNone;
                    to = step.a;
                    break;
                }
                case Op::Back: {
                    const size_t first = slots[2 * step.a], last = slots[2 * step.a + 1];
                    // A group that took no part stands for an empty text.
                    if (first == kNone || last == kNone) break;
                    on = last - first <= size_ - at && std::equal(text_ + first, text_ + last, text_ + at, [&](char a, char b) { return a == b || (program_.any_case && letter(static_cast<unsigned char>(a)) && letter(static_cast<unsigned char>(b)) && (a | 0x20) == (b | 0x20)); });
                    if (on) at += last - first;
                    break;
                }
                case Op::Accept:
                    on = !(how.whole && at != size_) && !(how.not_empty && at == start);
                    if (on) return at;
                    break;
                default: {
                    size_t after = at;
                    on = at < size_ && takes(step, read(text_, size_, at, after));
                    at = after;
                }
            }
            if (on) {
                place = to;
                continue;
            }
            while (true) {
                if (choices.empty()) return kNone;
                const Todo last = choices.back();
                choices.pop_back();
                if (last.slot != kNoEnd) {
                    slots[last.slot] = last.old;
                    continue;
                }
                place = last.step;
                at = last.old;
                break;
            }
        }
    }

    const Program& program_;
    const char* const text_;
    const size_t size_;
    size_t work_ = 0;
    bool tired_ = false;
};

}  // namespace

/// Between the text's own iterators and the search's numbers.
struct Reader {
    static bool read(std::string::const_iterator first, std::string::const_iterator last, smatch* match, const regex& pattern, size_t from, bool whole, bool here, bool not_empty) {
        if (match) *match = smatch();
        const Program* program = pattern.program();
        if (!program) return false;
        std::vector<size_t> slots(match ? 2 * program->groups : 0, kNone);
        Search::How how;
        how.whole = whole;
        how.here = here;
        how.not_empty = not_empty;
        const bool found = Search(*program, std::to_address(first), static_cast<size_t>(last - first)).find(from, how, slots);
        if (!found || !match) return found;
        match->begin_ = first;
        match->none_ = {last, last, false};
        const auto part = [&](size_t a, size_t b) { return a == kNone || b == kNone ? sub_match{last, last, false} : sub_match{first + static_cast<std::ptrdiff_t>(a), first + static_cast<std::ptrdiff_t>(b), true}; };
        for (size_t group = 0; group < program->groups; group++) match->groups_.push_back(part(slots[2 * group], slots[2 * group + 1]));
        match->suffix_ = {match->groups_.front().second, last, true};
        return true;
    }
};

regex::regex(const std::string& pattern, flag_type flags) {
    auto program = std::make_shared<Program>();
    program->any_case = (flags & icase) != 0;
    Parser(pattern, *program).build();
    program_ = std::move(program);
}

bool regex_search(const std::string& text, const regex& pattern, regex_constants::match_flag_type flags) {
    return Reader::read(text.begin(), text.end(), nullptr, pattern, 0, false, (flags & regex_constants::match_continuous) != 0, false);
}

bool regex_search(const std::string& text, smatch& match, const regex& pattern, regex_constants::match_flag_type flags) {
    return regex_search(text.begin(), text.end(), match, pattern, flags);
}

bool regex_search(std::string::const_iterator first, std::string::const_iterator last, smatch& match, const regex& pattern, regex_constants::match_flag_type flags) {
    return Reader::read(first, last, &match, pattern, 0, false, (flags & regex_constants::match_continuous) != 0, false);
}

bool regex_match(const std::string& text, const regex& pattern) { return Reader::read(text.begin(), text.end(), nullptr, pattern, 0, true, true, false); }

bool regex_match(const std::string& text, smatch& match, const regex& pattern) { return Reader::read(text.begin(), text.end(), &match, pattern, 0, true, true, false); }

std::string regex_replace(const std::string& text, const regex& pattern, const std::string& with, regex_constants::match_flag_type flags) {
    std::string out;
    std::string::const_iterator done = text.begin();
    for (sregex_iterator it(text.begin(), text.end(), pattern); it != sregex_iterator(); ++it) {
        const smatch& match = *it;
        out.append(done, match[0].first);
        for (size_t i = 0; i < with.size(); i++) {
            const char next = with[i] == '$' && i + 1 < with.size() ? with[i + 1] : '\0';
            if (next == '$') { out += '$'; i++; }
            else if (next == '&') { out.append(match[0].first, match[0].second); i++; }
            else if (next >= '0' && next <= '9') {
                size_t group = static_cast<size_t>(next - '0');
                i++;
                if (i + 1 < with.size() && with[i + 1] >= '0' && with[i + 1] <= '9' && group * 10 + static_cast<size_t>(with[i + 1] - '0') < match.size()) group = group * 10 + static_cast<size_t>(with[++i] - '0');
                out += match.str(group);
            } else out += with[i];
        }
        done = match[0].second;
        if (flags & regex_constants::format_first_only) break;
    }
    return out.append(done, text.end());
}

sregex_iterator::sregex_iterator(std::string::const_iterator first, std::string::const_iterator last, const regex& pattern) : first_(first), last_(last), pattern_(pattern) {
    done_ = !Reader::read(first_, last_, &match_, pattern_, 0, false, false, false);
}

sregex_iterator& sregex_iterator::operator++() {
    if (done_) return *this;
    const bool nothing = match_[0].first == match_[0].second;
    const size_t from = static_cast<size_t>(match_[0].second - first_);
    done_ = !Reader::read(first_, last_, &match_, pattern_, from, false, false, nothing);
    return *this;
}

}  // namespace mason::rx
