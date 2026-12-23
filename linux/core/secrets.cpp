#include "secrets.hpp"

#include <algorithm>
#include <array>
#include <optional>
#include <tuple>
#include <utility>
#include <vector>

namespace mason::secrets {
namespace {

/// Longest name read as a key; anything longer is data.
constexpr size_t kLongestKey = 128;
/// Most backslashes before one quote: text quoted inside text, five times over.
constexpr size_t kMostSlashes = 32;
/// Longest value read for a key that may name no secret at all.
constexpr size_t kLongestGuess = 256;
/// How far the end of a text in three quotes is looked for.
constexpr size_t kLongestBlock = 1 << 16;
constexpr size_t kNone = std::string_view::npos;

/// What a key's name says about its value.
enum class Names {
    Nothing,
    Secret,  ///< password, client_secret, API_KEY, accessToken…
    Header,  ///< Authorization and Cookie: the value is the rest of the line.
    Folder,  ///< pwd is a password in a connection string and a folder in a shell.
    Count,   ///< DB_PASS is a password and tests_pass a number.
    Maybe,   ///< A key or token of some kind: only a value that looks random is a secret.
    Beside,  ///< A field called value: the field beside it says what it holds.
};

/// A program with an option for a password that has another meaning everywhere else.
enum class Programs {
    Other,
    Curl,
    SshPass,
    MySql,
    MaybeMySql,  ///< The word mysql where it need not be the program, until an option says who logs in.
};

/// A quote as it is written: " alone, \" inside a JSON text, \\\" inside one in another, or \u0022.
struct Mark {
    char sign = '"';
    size_t slashes = 0;
    bool code = false;
    size_t length() const { return slashes + (code ? 5 : 1); }
    /// The mark without its backslashes.
    std::string_view tail() const { return code ? (sign == '"' ? "u0022" : "u0027") : (sign == '"' ? "\"" : sign == '\'' ? "'" : "`"); }
    std::string text() const { return std::string(slashes, '\\') + std::string(tail()); }
};

struct Found {
    size_t from, to;
    std::string with;
};

constexpr std::array<std::string_view, 15> kSecretWords = {"password", "passwd", "passphrase", "secret", "apikey", "accesskey", "privatekey", "accountkey", "authkey",
                                                           "signingkey", "encryptionkey", "masterkey", "subscriptionkey", "sharedkey", "servicekey"};
constexpr std::array<std::string_view, 4> kMaybeWords = {"key", "token", "auth", "credential"};
constexpr std::array<std::string_view, 6> kNoSecrets = {"null", "true", "false", "none", "nil", "undefined"};
constexpr std::array<std::string_view, 3> kSchemes = {"bearer", "basic", "token"};
constexpr std::string_view kBegin = "-----BEGIN ", kEnd = "-----END", kRule = "-----";
/// The colon of Chinese and Japanese texts.
constexpr std::string_view kWideColon = "\uFF1A";

bool digit(char c) { return c >= '0' && c <= '9'; }
bool small(char c) { return c >= 'a' && c <= 'z'; }
bool capital(char c) { return c >= 'A' && c <= 'Z'; }
bool letter(char c) { return small(c) || capital(c); }
bool letter_or_digit(char c) { return letter(c) || digit(c); }
bool name_char(char c) { return letter_or_digit(c) || c == '_' || c == '-' || c == '.'; }
bool blank(char c) { return c == ' ' || c == '\t'; }
bool white(char c) { return c == ' ' || (c >= '\t' && c <= '\r'); }
char lower(char c) { return capital(c) ? static_cast<char>(c + 32) : c; }
bool one_of(char c, std::string_view marks) { return marks.find(c) != kNone; }

/// One pass over a text.
class Scanner {
public:
    explicit Scanner(std::string_view text) : text_(text), count_(text.size()) {}

    std::string run() const {
        std::string made;
        size_t copied = 0, i = 0;
        const auto replace = [&](size_t from, size_t to, std::string_view with) {
            if (made.empty()) made.reserve(count_ + 64);
            made.append(text_.substr(copied, from - copied)).append(with);
            copied = to;
        };
        // Values that are known before the search gets to them, the nearest last.
        std::vector<Found> ahead;
        size_t answered = kNone, listed = 0;
        Programs program = Programs::Other;
        while (i < count_) {
            if (!ahead.empty() && i >= ahead.back().from) {
                const Found next = std::move(ahead.back());
                ahead.pop_back();
                if (i < next.to) { replace(i, next.to, next.with); i = next.to; }
                continue;
            }
            const char c = text_[i];
            if (c == '-' && at(i, kBegin)) {
                const auto [from, to] = private_key(i);
                if (to > from) replace(from, to, kHidden);
                i = std::max(to, i + kBegin.size());
                continue;
            }
            if (c == ':' && i > 0 && at(i, "://") && letter_or_digit(text_[i - 1])) {
                const auto [from, to] = address_password(i + 3);
                if (to > from) replace(from, to, kHidden);
                i = std::max(to, i + 3);
                continue;
            }
            if (!name_char(c)) {
                if (one_of(c, "|;&") || (c == '\n' && !at(i - 1, "\\") && !at(i - 2, "\\\r")) || (c == '\\' && line_break(i) > 0)) program = Programs::Other;
                i++;
                continue;
            }
            size_t start = i;
            while (i < count_ && name_char(text_[i])) i++;
            for (auto [from, length] = token(start, i); length > 0; std::tie(from, length) = token(start, i)) {
                replace(from, from + length, kHidden);
                start = from + length;
            }
            if (i == start || i - start > kLongestKey) continue;
            std::optional<Found> found = option(start, i, program);
            if (!found) found = value(start, i);
            if (!found) found = pair(start, i, ahead, answered);
            if (found) {
                replace(found->from, found->to, found->with);
                i = found->to;
            } else if (start >= listed) {
                // A list is read once, not again for a name inside it.
                listed = list(start, i, ahead);
            }
        }
        return copied == 0 ? std::string(text_) : made.append(text_.substr(copied));
    }

    Names kind(size_t start, size_t end) const {
        // DB_PASS2 and DB_PASS_2 say what DB_PASS says.
        while (end > start && !letter(text_[end - 1])) end--;
        std::string name;
        name.reserve(end - start);
        for (size_t i = start; i < end; i++) if (letter_or_digit(text_[i])) name += lower(text_[i]);
        if (name.size() < 3) return Names::Nothing;
        const auto holds = [&](std::string_view word) { return name.find(word) != std::string::npos; };
        const auto ends = [&](std::string_view word) { return name.size() >= word.size() && name.compare(name.size() - word.size(), word.size(), word) == 0; };
        if (std::any_of(kSecretWords.begin(), kSecretWords.end(), holds) || ends("token")) return Names::Secret;
        if (ends("authorization") || ends("cookie")) return Names::Header;
        if (ends("pwd") && !ends("oldpwd")) return Names::Folder;
        if (ends("pass") && end - start > 4 && (!letter_or_digit(text_[end - 5]) || (capital(text_[end - 4]) && small(text_[end - 5])))) return Names::Count;
        return std::any_of(kMaybeWords.begin(), kMaybeWords.end(), holds) ? Names::Maybe : Names::Nothing;
    }

    /// What a field called name or key says: API_KEY and Auth:ClientSecret name a secret, a text of several words names nothing.
    Names said(size_t from, size_t to) const {
        if (to - from > kLongestKey) return Names::Nothing;
        size_t word = to;
        while (word > from && name_char(text_[word - 1])) word--;
        for (size_t i = from; i < word; i++) if (white(text_[i])) return Names::Nothing;
        return kind(word, to);
    }

    /// Whether a name is this word or ends with it as a part of its own: value, ParameterValue, env.value.
    bool called(size_t start, size_t end, std::string_view wanted) const {
        if (end - start < wanted.size() || !word(end - wanted.size(), end, wanted)) return false;
        const size_t part = end - wanted.size();
        return part == start || part == start + escape(start, end) || !letter_or_digit(text_[part - 1]) || (capital(text_[part]) && !capital(text_[part - 1]));
    }

    /// Whether a field's text is what another one is called.
    bool naming(size_t start, size_t end) const { return called(start, end, "name") || called(start, end, "key"); }

    /// Whether a value can be the secret its key names. Words such as null and true never are.
    bool is_secret(Names kind, size_t from, size_t to) const {
        for (std::string_view none : kNoSecrets) if (word(from, to, none)) return false;
        switch (kind) {
            case Names::Folder: return !(one_of(text_[from], "/\\~.") || (to - from > 1 && letter(text_[from]) && text_[from + 1] == ':'));
            case Names::Count: return std::any_of(text_.begin() + static_cast<std::ptrdiff_t>(from), text_.begin() + static_cast<std::ptrdiff_t>(to), [](char c) { return !digit(c); });
            case Names::Maybe: return looks_random(from, to);
            default: return true;
        }
    }

private:
    std::string_view text_;
    size_t count_;

    bool at(size_t position, std::string_view word) const { return position <= count_ && text_.compare(position, word.size(), word) == 0; }
    /// Whether the text from `from` to `to` is this word, in small letters or capitals.
    bool word(size_t from, size_t to, std::string_view wanted) const {
        if (to < from || to - from != wanted.size() || to > count_) return false;
        for (size_t i = 0; i < wanted.size(); i++) if (lower(text_[from + i]) != wanted[i]) return false;
        return true;
    }

    // ---- keys and tokens that are known by their shape ----

    /// The lines between BEGIN and END of a private key. A key cut off before its END is hidden as far as it goes.
    std::pair<size_t, size_t> private_key(size_t position) const {
        if (!at(position, kBegin)) return {position, position};
        const size_t label = position + kBegin.size();
        const std::string_view head = text_.substr(label, 48);
        const size_t end = head.find(kRule);
        if (end == kNone || head.substr(0, end).find("PRIVATE KEY") == kNone) return {position, position};
        const size_t from = label + end + kRule.size();
        if (const size_t next = text_.find(kRule, from); next != kNone && at(next, kEnd)) return {from, next};
        size_t to = from;
        while (to < count_ && (letter_or_digit(text_[to]) || one_of(text_[to], "+/=\\:,") || white(text_[to]))) to++;
        return {from, to};
    }

    /// Where a private key ends as the value of something, with the line that closes it.
    size_t key_end(size_t position) const {
        const auto [from, to] = private_key(position);
        if (to == from) return position;
        const size_t close = at(to, kEnd) ? text_.substr(to + kEnd.size(), 48).find(kRule) : kNone;
        return close == kNone ? to : to + kEnd.size() + close + kRule.size();
    }

    /// The password in scheme://user:password@host, or a key in the user's place.
    std::pair<size_t, size_t> address_password(size_t position) const {
        size_t colon = kNone, sign = kNone;
        for (size_t i = position; i < count_ && !white(text_[i]) && !one_of(text_[i], "/\\\"'`<>"); i++) {
            if (text_[i] == ':' && colon == kNone) colon = i;
            else if (text_[i] == '@') sign = i;
        }
        if (sign == kNone) return {position, position};
        if (key_as_user(position, std::min(colon, sign))) return {position, sign};
        if (colon == kNone || sign <= colon + 1) return {position, position};
        return {colon + 1, sign};
    }

    bool key_as_user(size_t from, size_t to) const { return to - from >= 16 && (looks_made_up(from, to) || token(from, to).second > 0); }

    /// A token known by its shape, at the start of a word or after a mark inside it: where it is and how long, or 0.
    std::pair<size_t, size_t> token(size_t start, size_t end) const {
        const size_t escaped = escape(start, end);
        for (size_t i = start; i + 10 < end; i++) {
            if (i != start && letter_or_digit(text_[i - 1]) && i != start + escaped) continue;
            size_t length = 0;
            if (one_of(lower(text_[i]), "sgxahnr")) length = shape(i, end);
            // A web token's parts may hold - and _ themselves, so one starts a word or follows a dot.
            else if (text_[i] == 'e' && (i == start || !one_of(text_[i - 1], "-_"))) length = web_token(i, end);
            if (length > 0) return {i, length};
        }
        return {start, 0};
    }

    size_t shape(size_t position, size_t end) const {
        const auto run = [&](size_t from, size_t least, bool dash, bool underscore) -> size_t {
            size_t to = from;
            while (to < end && (letter_or_digit(text_[to]) || (dash && text_[to] == '-') || (underscore && text_[to] == '_'))) to++;
            return to - from >= least ? to - position : 0;
        };
        const auto starts = [&](std::string_view prefix) { return position + prefix.size() <= end && word(position, position + prefix.size(), prefix); };
        if (starts("sk-")) return run(position + 3, 16, true, true);
        if (starts("sk_live_") || starts("rk_live_")) return run(position + 8, 16, false, false);
        if (starts("gh") && position + 4 < end && text_[position + 3] == '_' && one_of(lower(text_[position + 2]), "pousr")) return run(position + 4, 20, false, false);
        if (starts("github_pat_")) return run(position + 11, 20, false, true);
        if (starts("glpat-")) return run(position + 6, 20, true, true);
        if (starts("hf_")) return run(position + 3, 20, false, false);
        if (starts("npm_")) return run(position + 4, 20, false, false);
        if (starts("xox") && position + 5 < end && text_[position + 4] == '-' && one_of(lower(text_[position + 3]), "abpr")) return run(position + 5, 10, true, false);
        // xapp-1-… is a token, xapp-symbolic-icons a package.
        if (starts("xapp-") && position + 7 < end && digit(text_[position + 5]) && text_[position + 6] == '-') return run(position + 7, 10, true, false);
        if (starts("akia")) return run(position + 4, 16, false, false);
        // The words that start with Asia are not written in capitals with digits between them.
        if (at(position, "ASIA")) {
            const size_t length = run(position + 4, 16, false, false);
            const std::string_view id = text_.substr(position, length);
            return std::none_of(id.begin(), id.end(), small) && std::any_of(id.begin(), id.end(), digit) ? length : 0;
        }
        if (at(position, "AIza")) return run(position + 4, 35, true, true);
        return 0;
    }

    /// header.payload.signature: the first two are JSON, which starts with eyJ in this writing.
    size_t web_token(size_t position, size_t end) const {
        size_t to = position;
        for (int part = 1;; part++) {
            if (part < 3 && !at(to, "eyJ")) return 0;
            while (to < end && (letter_or_digit(text_[to]) || one_of(text_[to], "-_"))) to++;
            if (part == 3 || to >= end || text_[to] != '.') return part > 1 ? to - position : 0;
            to++;
        }
    }

    /// How many letters at the start of a word belong to an escape before it: the n of \n, the u0022 of \u0022, the 20 of %20.
    size_t escape(size_t start, size_t end) const {
        if (start == 0) return 0;
        if (text_[start - 1] == '\\') {
            if (one_of(text_[start], "nrt")) return 1;
            if (text_[start] == 'u' && end - start >= 5) return 5;
        }
        return text_[start - 1] == '%' && end - start >= 2 ? 2 : 0;
    }

    // ---- keys with a value ----

    /// The value written for the key between `start` and `end`, when the key names a secret and has one: name=value,
    /// name: value, "name": "value", --name value, set("name", "value"), <name>value</name>. `given` says what the value holds
    /// when another field does so.
    std::optional<Found> value(size_t start, size_t end, Names given = Names::Nothing) const {
        const auto asked = [&] { return given != Names::Nothing ? given : this->kind(start, end); };
        if (const size_t after = marked(end)) return apart(start, end, after, ':');
        size_t position = end;
        const std::optional<Mark> key = quote(position, false);
        if (key) {
            position += key->length();
            if (position < count_ && text_[position] == ']') position++;
        }
        const size_t blanks = position;
        while (position < count_ && blank(text_[position])) position++;
        const bool spaced = position > blanks;
        bool separated = false, listed = false, line = false;
        if (position >= count_) return std::nullopt;
        const char c = text_[position];
        const bool option = text_[start] == '-';
        // Bearer TOKEN says what it is without a key.
        if (spaced && !key && word(start + escape(start, end), end, "bearer")) {
            size_t stop = position;
            bool digits = false;
            for (; stop < count_ && (letter_or_digit(text_[stop]) || one_of(text_[stop], "._~+/=-")); stop++) digits = digits || digit(text_[stop]);
            if (!digits || stop - position < 16) return std::nullopt;
            return Found{position, stop, kHidden};
        }
        const bool wide = at(position, kWideColon), missing = at(position, "||=") || at(position, "?\?=");
        if (one_of(c, ":=") || wide || missing || (one_of(c, "?+") && at(position + 1, "="))) {
            if (at(position, "::") || at(position, "://")) return std::nullopt;
            line = c == ':' || wide || spaced;
            if (missing) position += 3;
            for (int marks = missing ? 3 : 0; marks < 3 && position < count_; marks++) {
                if (at(position, kWideColon)) position += kWideColon.size();
                else if (one_of(text_[position], ":=>?+")) position++;
                else break;
            }
            separated = true;
        } else if (const std::optional<Found> held = key ? std::nullopt : element(start, end, given)) {
            return held;
        } else if (const size_t literal = fallback(position)) {
            // process.env.API_KEY || "…", getenv("API_KEY") ?? "…"
            const auto [from, to] = quoted(literal, *quote(literal, true));
            return likely(asked(), from, to) ? std::optional(Found{from, to, kHidden}) : std::nullopt;
        } else if (key && c == ',' && (option || before(start) == '(')) {
            position++;
            listed = true;
        } else if (!spaced || key) {
            return std::nullopt;
        } else if (!option || c == '-') {
            // | API_KEY | … |, the API key is …, the API key is: …
            size_t next = c == '|' ? position + 1 : word(position, position + 2, "is") ? position + 2 : 0;
            if (next > position + 1 && at(next, ":")) next = behind(next + 1);
            else if (next >= count_ || !blank(text_[next])) next = 0;
            return next > 0 ? apart(start, end, next, c) : following(start, end, position);
        }
        size_t value = position;
        while (value < count_ && blank(text_[value])) value++;
        if (value >= count_) return std::nullopt;
        // A curl login: -u name:password.
        if (word(start, end, "-u") || word(start, end, "--user")) return login_password(value);
        const Names kind = asked();
        if (kind == Names::Nothing) return std::nullopt;
        // A command that goes on in the next line.
        if (text_[value] == '\\') {
            if (const size_t more = next_line(value + 1, 0)) {
                value = more;
                while (value < count_ && blank(text_[value])) value++;
                if (value >= count_ || one_of(text_[value], "-\n\r")) return std::nullopt;
            }
        }
        // A long value may stand on the line below its key.
        if (one_of(text_[value], "\n\r\\")) {
            const auto [under, slashes] = below(value);
            const std::optional<Mark> next = under > 0 ? quote(under, true) : std::nullopt;
            // Inside a quoted text a quote with fewer backslashes than the line breaks ends that text.
            if (next && (next->sign != '"' || next->slashes >= slashes)) {
                value = under;
            } else {
                if (const auto held = under > 0 ? alone(start, under, slashes) : std::nullopt) {
                    const auto [from, to] = *held;
                    if (likely(kind, from, to) || (kind == Names::Secret && inner(start, from, to, slashes))) return Found{from, to, kHidden};
                }
                if (text_[value] != '\\') return std::nullopt;
            }
        }
        if (separated && one_of(text_[value], "|>!")) {
            if (const auto lines = block(start, value, kind)) {
                if (lines->second == 0) return std::nullopt;
                return Found{lines->first, lines->second, kHidden};
            }
        }
        // b"…", @"…", $"…": the letters belong to the text after them.
        size_t prefix = value;
        while (prefix < count_ && prefix - value < 2 && (letter(text_[prefix]) || one_of(text_[prefix], "@$"))) prefix++;
        if (prefix > value && quote(prefix, true)) value = prefix;
        if (const std::optional<Mark> mark = quote(value, true)) {
            auto [from, to] = quoted(value, *mark);
            // A private key goes on below the line its quote opens in.
            if (const size_t begin = text_.substr(from, to - from).find(kBegin); begin != kNone) to = std::max(to, key_end(from + begin));
            if (kind == Names::Maybe) std::tie(from, to) = one_word({from, to});
            if (to <= from || !is_secret(kind, from, to)) return std::nullopt;
            return Found{from, to, kHidden};
        }
        if (listed || (!separated && kind != Names::Secret)) return std::nullopt;
        if (one_of(text_[value], "{[(<") && !at(value, kHidden)) return std::nullopt;
        // "Use --token to sign in": a short word after an option is a sentence going on.
        if (!separated && short_word(value)) return std::nullopt;
        return unquoted(start, value, kind, key, line);
    }

    /// {"name": "API_KEY", "value": "…"}, <add key="Password" value="…"/>: a value whose name is what the field beside it says, in
    /// either order. A value that comes after its name goes to `ahead`.
    std::optional<Found> pair(size_t start, size_t end, std::vector<Found>& ahead, size_t& answered) const {
        if (called(start, end, "value")) {
            const std::optional<Found> found = start == answered ? std::nullopt : value(start, end, Names::Beside);
            const auto name = found ? field(found->to, false) : std::nullopt;
            if (!name) return std::nullopt;
            const auto [from, to] = given(value_start(name->first, name->second));
            const Names says = said(from, to);
            return says != Names::Nothing && is_secret(says, found->from, found->to) ? found : std::nullopt;
        }
        const size_t position = naming(start, end) ? value_start(start, end) : 0;
        if (position == 0) return std::nullopt;
        const auto [from, to] = given(position);
        const Names kind = said(from, to);
        if (const auto next = field(to, true)) {
            answered = next->first;
            if (std::optional<Found> found = kind == Names::Nothing ? std::nullopt : value(next->first, next->second, kind)) keep(ahead, std::move(*found));
        } else if (const auto held = in_tag(start) ? inside(to) : std::nullopt) {
            // <string name="api_key">…</string>
            if (at(held->second, "</") && likely(kind, held->first, held->second)) keep(ahead, {held->first, held->second, kHidden});
        }
        return std::nullopt;
    }

    static void keep(std::vector<Found>& ahead, Found found) {
        size_t place = ahead.size();
        while (place > 0 && ahead[place - 1].from < found.from) place--;
        ahead.insert(ahead.begin() + static_cast<std::ptrdiff_t>(place), std::move(found));
    }

    /// The field called value, or else the one that names it, that comes next in the same object or element.
    std::optional<std::pair<size_t, size_t>> field(size_t position, bool value) const {
        int depth = 0;
        for (size_t i = position; i < count_ && i - position < kLongestGuess;) {
            const char c = text_[i];
            if (one_of(c, "{[")) depth++;
            if ((one_of(c, "}]") && --depth < 0) || (c == '<' && at(i + 1, "/")) || (c == '/' && at(i + 1, ">"))) return std::nullopt;
            // In code a value has nothing to do with a name some lines below it.
            if (!value && one_of(c, ";()")) return std::nullopt;
            if (!name_char(c)) { i++; continue; }
            const size_t start = i;
            while (i < count_ && name_char(text_[i])) i++;
            // A dash starts the next entry of a list.
            if (c == '-' && i - start == 1 && line_start(start)) return std::nullopt;
            if (depth > 0 || value_start(start, i) == 0) continue;
            const bool holds = called(start, i, "value");
            if (holds || naming(start, i)) return holds == value ? std::optional(std::pair{start, i}) : std::nullopt;
        }
        return std::nullopt;
    }

    /// Where the value of a key starts: after name=, name: or "name": and after <name>; 0 when it has none.
    size_t value_start(size_t start, size_t end) const {
        size_t position = end;
        if (const std::optional<Mark> mark = quote(position, false)) position += mark->length();
        else if (start > 0 && text_[start - 1] == '<' && at(position, ">")) return position + 1;
        while (position < count_ && blank(text_[position])) position++;
        if (position >= count_ || !one_of(text_[position], ":=") || at(position, "::") || at(position, "://")) return 0;
        for (const size_t first = position; position < count_ && position - first < kLongestKey && (one_of(text_[position], ":=>") || blank(text_[position]));) position++;
        return position;
    }

    /// The value that starts here: what the quotes hold, or the text up to the next mark. It is empty when another word follows.
    std::pair<size_t, size_t> given(size_t position) const {
        if (const std::optional<Mark> mark = quote(position, true)) return quoted(position, *mark);
        size_t to = position;
        while (to < count_ && to - position <= kLongestKey && (name_char(text_[to]) || one_of(text_[to], ":/"))) to++;
        size_t next = to;
        while (next < count_ && blank(text_[next])) next++;
        return {position, next > to && next < count_ && name_char(text_[next]) ? position : to};
    }

    /// "tokens": ["…", "…"], or one below the other after dashes: the texts of a list that can be what its key names. Returns how
    /// far the list was read.
    size_t list(size_t start, size_t end, std::vector<Found>& ahead) const {
        const size_t position = value_start(start, end);
        if (position == 0 || position >= count_ || !one_of(text_[position], "[\n\r\\")) return 0;
        const Names kind = this->kind(start, end);
        if (kind == Names::Nothing) return 0;
        const bool dashes = text_[position] != '[';
        std::vector<Found> items;
        size_t i = dashes ? below(position).first : position + 1, read = i;
        while (i > 0 && i < count_) {
            if (dashes && (text_[i++] != '-' || i >= count_ || !blank(text_[i]))) break;
            i = past(i);
            size_t from = i, to = i, next;
            if (const std::optional<Mark> mark = quote(i, true)) {
                std::tie(from, to) = quoted(i, *mark);
                next = closed(to, *mark);
            } else {
                while (to < count_ && !white(text_[to]) && !one_of(text_[to], ",][{\\\"'")) to++;
                next = to;
            }
            read = next;
            if (likely(kind, from, to)) items.push_back({from, to, kHidden});
            if (dashes) { i = below(next).first; continue; }
            i = past(next);
            if (next == from || i >= count_ || text_[i++] != ',') break;
        }
        for (; !items.empty(); items.pop_back()) keep(ahead, std::move(items.back()));
        return read;
    }

    /// The text of an element named for a secret: <password>…</password>, also with a prefix or attributes.
    std::optional<Found> element(size_t start, size_t end, Names given) const {
        size_t open = start;
        if (open > 0 && text_[open - 1] == ':') do open--; while (open > 0 && start - open <= kLongestKey && name_char(text_[open - 1]));
        if (open == 0 || text_[open - 1] != '<' || end >= count_ || (text_[end] != '>' && !white(text_[end]))) return std::nullopt;
        const auto held = inside(end);
        if (!held) return std::nullopt;
        const auto [from, to] = *held;
        const Names kind = given != Names::Nothing ? given : this->kind(start, end);
        if (given == Names::Nothing && kind == Names::Secret && open == start && text_[end] == '>') return Found{from, to, kHidden};
        // With more in it than a name it may be a comparison or a type in code: a tag has one of the same name that closes it.
        if (!at(to, "</") || !at(to + 2, text_.substr(open, end - open)) || kind == Names::Nothing) return std::nullopt;
        return (given == Names::Nothing ? is_secret(kind, from, to) : likely(kind, from, to)) ? std::optional(Found{from, to, kHidden}) : std::nullopt;
    }

    bool in_tag(size_t position) const {
        for (size_t i = position; i > 0 && position - i < kLongestGuess; i--) if (one_of(text_[i - 1], "<>")) return text_[i - 1] == '<';
        return false;
    }

    /// The text after the tag that ends behind `position`, up to the next one.
    std::optional<std::pair<size_t, size_t>> inside(size_t position) const {
        const size_t close = text_.substr(position, kLongestGuess).find_first_of("<>");
        if (close == kNone || text_[position + close] != '>' || text_[position + close - 1] == '/') return std::nullopt;
        const size_t from = position + close + 1, to = text_.find('<', from);
        if (to == kNone || to == from) return std::nullopt;
        return std::pair{from, to};
    }

    /// NAME || "…", NAME ?? "…", NAME or "…": where the text starts that is used when there is no NAME; 0 without one.
    size_t fallback(size_t position) const {
        size_t i = position;
        while (i < count_ && i - position < 80 && (white(text_[i]) || one_of(text_[i], ")]"))) i++;
        if (!at(i, "||") && !at(i, "??") && !at(i, "?:") && !at(i, "or ")) return 0;
        i += 2;
        while (i < count_ && i - position < 80 && white(text_[i])) i++;
        return quote(i, true) ? i : 0;
    }

    /// **Password:** …, **Password**: …, `API_KEY`: …: where the value of a name in bold or in a code span starts; 0 for any
    /// other name.
    size_t marked(size_t end) const {
        size_t position = end;
        while (position < count_ && one_of(text_[position], "*`")) position++;
        const size_t colon = at(position, kWideColon) ? kWideColon.size() : position < count_ && one_of(text_[position], ":=") ? 1 : 0;
        const size_t after = colon > 0 ? behind(position + colon) : 0;
        return after > end + colon ? after : 0;
    }

    /// Past the end of bold letters behind a colon, when a space or a line break follows; 0 otherwise.
    size_t behind(size_t position) const {
        if (at(position, "**")) position += 2;
        return position < count_ && (blank(text_[position]) || one_of(text_[position], "\n\r") || line_break(position) > 0) ? position : 0;
    }

    /// A value in a text for people, where other words may follow the name as well: **Password:** …, | API_KEY | … |, the API key
    /// is …
    std::optional<Found> apart(size_t start, size_t end, size_t position, char after) const {
        while (position < count_ && blank(text_[position])) position++;
        const Names kind = this->kind(start, end);
        if (position >= count_ || kind == Names::Nothing) return std::nullopt;
        const auto [under, slashes] = after != '|' && one_of(text_[position], "\n\r\\") ? below(position) : std::pair<size_t, size_t>{0, 0};
        const bool lower = under > 0;
        if (lower) position = under;
        // One word behind the colon is the value, as it is for a name without marks around it.
        const auto fits = [&](size_t from, size_t to) {
            return after == ':' && !lower ? to > from && text_.substr(from, to - from).find_first_of(" \t") == kNone && is_secret(kind, from, to) : likely(kind, from, to);
        };
        if (const std::optional<Mark> mark = quote(position, true)) {
            const auto [from, to] = one_word(quoted(position, *mark));
            return fits(from, to) ? std::optional(Found{from, to, kHidden}) : std::nullopt;
        }
        if (const auto held = alone(start, position, slashes); held && fits(held->first, held->second)) return Found{held->first, held->second, kHidden};
        const std::optional<Found> found = lower ? std::nullopt : following(start, end, position);
        size_t next = found ? found->to : count_;
        while (next < count_ && blank(text_[next])) next++;
        const char beyond = next < count_ ? text_[next] : '\n';
        // A value fills its cell of the table, and it is no key that has a value itself.
        return (after == '|' ? one_of(beyond, "|\n\r\\\"") : !one_of(beyond, "=:")) ? found : std::nullopt;
    }

    /// The one word in a code block, whose first line may name a language; any other text as it is.
    std::pair<size_t, size_t> one_word(std::pair<size_t, size_t> held) const {
        size_t first = held.first;
        while (first < held.second && letter_or_digit(text_[first])) first++;
        const size_t word = below(first).first;
        if (word == 0) return held;
        size_t to = word;
        while (to < held.second && !white(text_[to]) && line_break(to) == 0) to++;
        return to > word && past(to) >= held.second ? std::pair{word, to} : held;
    }

    /// The word that stands alone on the line that starts here.
    std::optional<std::pair<size_t, size_t>> alone(size_t start, size_t position, size_t slashes) const {
        // A diff or a mail puts the same mark in front of both lines.
        if (one_of(text_[position], "+->#")) {
            if (const auto place = column(start, slashes); place && place->second == text_[position]) do position++; while (position < count_ && blank(text_[position]));
        }
        size_t to = position;
        while (to < count_ && !white(text_[to]) && !quote(to, true) && line_break(to) == 0) to++;
        size_t rest = to;
        while (rest < count_ && blank(text_[rest])) rest++;
        bool ends = rest >= count_ || one_of(text_[rest], "\n\r") || (rest > to && text_[rest] == '#') || line_break(rest) > 0;
        if (const std::optional<Mark> close = rest == to ? quote(to, true) : std::nullopt) ends = ends || to + close->length() >= count_ || !letter_or_digit(text_[to + close->length()]);
        return ends ? std::optional(std::pair{position, to}) : std::nullopt;
    }

    /// Whether a word is the value of a YAML key in the line above it: the key starts its line, the word stands further in than the
    /// key, and it is neither a key nor code.
    bool inner(size_t start, size_t from, size_t to, size_t slashes) const {
        const auto place = column(start, slashes);
        size_t i = from;
        while (i > 0 && blank(text_[i - 1])) i--;
        if (!place || from - i <= place->first || to == from || one_of(text_[from], "#-*&") || one_of(text_[to - 1], ":,;")) return false;
        const std::string_view held = text_.substr(from, to - from);
        return held.find_first_of("(){}[]<>|\\") == kNone && std::count_if(held.begin(), held.end(), [](char c) { return static_cast<unsigned char>(c) < 128; }) >= 6;
    }

    /// Where the text goes on when it does so in a line below, and how many backslashes the line breaks have; 0 when it goes on in
    /// this line.
    std::pair<size_t, size_t> below(size_t position) const {
        size_t slashes = 0;
        bool lower = false;
        for (size_t i = position; i < count_ && i - position < 80;) {
            if (white(text_[i])) { lower = lower || one_of(text_[i], "\n\r"); i++; continue; }
            size_t mark = i;
            while (mark < count_ && mark - i < kMostSlashes && text_[mark] == '\\') mark++;
            if (mark == i || mark >= count_ || !one_of(text_[mark], "nrt")) return {lower ? i : 0, slashes};
            if (text_[mark] != 't') { lower = true; slashes = mark - i; }
            i = mark + 1;
        }
        return {0, slashes};
    }

    /// Past white space and line breaks.
    size_t past(size_t position) const {
        while (position < count_) {
            if (white(text_[position])) position++;
            else if (const size_t next = line_break(position)) position = next;
            else break;
        }
        return position;
    }

    /// setx NAME value, login ana password value: only spaces stand between them, as between the words of a sentence, so the
    /// value has to look like one.
    std::optional<Found> following(size_t start, size_t end, size_t value) const {
        size_t from = value, to = value;
        if (const std::optional<Mark> mark = quote(value, true)) {
            std::tie(from, to) = quoted(value, *mark);
        } else {
            while (to < count_ && to - value <= kLongestGuess && !white(text_[to]) && !one_of(text_[to], "\\\"'`<>&;,|")) to++;
            while (to > value && one_of(text_[to - 1], ".:)]}!?")) to--;
        }
        if (!looks_made_up(from, to)) return std::nullopt;
        const Names kind = this->kind(start, end);
        if (kind == Names::Nothing || kind == Names::Header || (kind == Names::Maybe && !looks_random(from, to))) return std::nullopt;
        return Found{from, to, kHidden};
    }

    /// One word no sentence has: small letters, capitals and digits together, or letters and digits in turn all through it.
    bool looks_made_up(size_t from, size_t to) const {
        if (to - from < 8 || to - from > kLongestGuess) return false;
        bool seen[4] = {}, folders = false;
        int last = 0;
        size_t changes = 0;
        for (size_t i = from; i < to; i++) {
            const char c = text_[i];
            if (c == '/') { folders = true; continue; }
            if (one_of(c, "_-+!@#$%^*~?") || (c == '=' && (i + 1 == to || text_[i + 1] == '='))) continue;
            const int kind = digit(c) ? 1 : small(c) ? 2 : capital(c) ? 3 : 0;
            if (kind == 0) return false;
            seen[kind] = true;
            if (kind != last && last != 0) changes++;
            last = kind;
        }
        if (!seen[1] || (!seen[2] && !seen[3])) return false;
        return (seen[2] && seen[3] && (!folders || to - from >= 20)) || (to - from >= 16 && changes * 4 >= to - from);
    }

    /// Whether a word is the secret its name asks for, at a place where another word may stand as well: below its key, in a list,
    /// in an element. It has letters and digits, or looks random, and names no secret itself.
    bool likely(Names kind, size_t from, size_t to) const {
        if (to - from < 6 || kind == Names::Nothing || one_of(text_[from], "#-*")) return false;
        const bool random = looks_random(from, to, true);
        if (random || kind == Names::Maybe) return random;
        if (!is_secret(kind, from, to)) return false;
        bool digits = false;
        for (size_t i = from; i < to; i++) {
            const char c = text_[i];
            if (digit(c)) digits = true;
            else if (!letter(c) && !one_of(c, "_-+!@#$%^*~?&") && !(c == '=' && (i + 1 == to || text_[i + 1] == '='))) return false;
        }
        return digits && (looks_made_up(from, to) || said(from, to) == Names::Nothing);
    }

    std::optional<Found> unquoted(size_t start, size_t value, Names kind, const std::optional<Mark>& key, bool line) const {
        // Authorization and Cookie take the whole line; so does "name: value" and "name = value" on a line of its own.
        const bool whole = kind == Names::Header || (line && line_start(start));
        // "name: value" inside quotes ends where they do.
        const bool inside = !key && (kind == Names::Header || (start > 0 && one_of(text_[start - 1], "\"'`")) || escape(start, count_) == 5);
        size_t to = value;
        while (to < count_) {
            const char c = text_[to];
            if (c == '\n' || c == '\r') break;
            if (c == '\\') { if (const size_t past = line_break(to); past > 0 && (whole || key_follows(past))) break; }
            if ((!whole || inside) && quote(to, true)) break;
            if (!whole && (white(c) || (c == '<' && to > value) || (one_of(c, "&;,|") && key_follows(to + 1)))) break;
            to = c == '-' ? std::max(key_end(to), to + 1) : to + 1;
            if (to - value > kLongestGuess && kind != Names::Secret && kind != Names::Header) return std::nullopt;
        }
        // os.environ["NAME"], open("file"): the text in the call is part of the value.
        if (to < count_ && to > value && one_of(text_[to - 1], "([")) {
            if (const std::optional<Mark> mark = quote(to, true)) to = closed(quoted(to, *mark).second, *mark);
        }
        // Basic and Token stand before the value, not for it.
        if (!whole && to < count_ && text_[to] == ' ' && std::any_of(kSchemes.begin(), kSchemes.end(), [&](std::string_view scheme) { return word(value, to, scheme); })) {
            to++;
            while (to < count_ && !white(text_[to]) && !quote(to, true)) to++;
        }
        while (to > value && (one_of(text_[to - 1], ",;)}]") || white(text_[to - 1]))) to--;
        if (to <= value || !is_secret(kind, value, to)) return std::nullopt;
        // A number under a quoted key is JSON: the text put in its place needs quotes of its own.
        const std::string_view held = text_.substr(value, to - value);
        const bool number = key && std::all_of(held.begin(), held.end(), [](char c) { return digit(c) || one_of(c, ".-+eE"); });
        // process.env.API_KEY || "…": what stands in for a missing value is part of it.
        if (const size_t literal = whole ? 0 : fallback(to)) {
            const Mark mark = *quote(literal, true);
            to = closed(quoted(literal, mark).second, mark);
        }
        return Found{value, to, number ? key->text() + kHidden + key->text() : std::string(kHidden)};
    }

    bool short_word(size_t position) const {
        size_t i = position;
        while (i < count_ && small(text_[i])) i++;
        return i > position && i - position < 8 && (i == count_ || white(text_[i]) || one_of(text_[i], ".,"));
    }

    /// The password in name:password, or all of it when the name is an API key.
    std::optional<Found> login_password(size_t position) const {
        const std::optional<Mark> mark = quote(position, true);
        const size_t from = position + (mark ? mark->length() : 0);
        size_t colon = kNone, to = from;
        bool digits = true;
        for (; to < count_ && !white(text_[to]) && !quote(to, true); to++) {
            if (text_[to] == ':' && colon == kNone) colon = to;
            else if (colon != kNone && !digit(text_[to])) digits = false;
        }
        if (colon == kNone || colon <= from) return std::nullopt;
        if (key_as_user(from, colon)) return Found{from, to, kHidden};
        if (to <= colon + 1 || digits) return std::nullopt;
        return Found{colon + 1, to, kHidden};
    }

    /// curl -uana:…, mysql -p…, sshpass -p …: a password that only the program tells from the value of another option.
    std::optional<Found> option(size_t start, size_t end, Programs& program) const {
        if (text_[start] != '-') {
            const size_t name = start + escape(start, end);
            if (name >= end || !one_of(text_[name], "cCsSmM")) return std::nullopt;
            const size_t stop = end - start > 4 && at(end - 4, ".exe") ? end - 4 : end;
            if (word(name, stop, "curl")) program = Programs::Curl;
            else if (word(name, stop, "sshpass")) program = Programs::SshPass;
            else if (word(name, name + 5, "mysql") || word(name, name + 7, "mariadb")) program = name > start || leads(name) ? Programs::MySql : Programs::MaybeMySql;
            return std::nullopt;
        }
        // An option starts a word of its command.
        if (program == Programs::Other || end < start + 2 || (start > 0 && !white(text_[start - 1]) && !one_of(text_[start - 1], "\"'`"))) return std::nullopt;
        const char which = text_[start + 1];
        size_t from = start + 2;
        if (program == Programs::Curl) return which == 'u' && from < count_ && !white(text_[from]) ? login_password(from) : std::nullopt;
        if (program == Programs::MaybeMySql && (one_of(which, "uh") || word(start, end, "--user") || word(start, end, "--host"))) program = Programs::MySql;
        // In mysql -password … the option is a name of its own.
        if (which != 'p' || program == Programs::MaybeMySql || (kind(start, end) != Names::Nothing && kind(from, end) == Names::Nothing)) return std::nullopt;
        if (program == Programs::SshPass) while (from < count_ && blank(text_[from])) from++;
        size_t to = from;
        if (const std::optional<Mark> mark = quote(from, true)) std::tie(from, to) = quoted(from, *mark);
        else while (to < count_ && !white(text_[to]) && !quote(to, true) && line_break(to) == 0 && !one_of(text_[to], "|;&)<>")) to++;
        // -p3306:3306 is a port.
        for (size_t i = from; i < to; i++) if (letter(text_[i])) return Found{from, to, kHidden};
        return std::nullopt;
    }

    /// Whether a program's name is the first word of its command.
    bool leads(size_t name) const {
        size_t i = name;
        while (i > 0 && name - i < kLongestGuess && (name_char(text_[i - 1]) || one_of(text_[i - 1], "/\\:"))) i--;
        while (i > 0 && name - i < kLongestGuess && blank(text_[i - 1])) i--;
        return i == 0 || one_of(text_[i - 1], "\n\r|;&(`$#>%\"'");
    }

    /// Long, with small letters, capitals and digits mixed all through it, as a generated key is. Marks are the ones a key may
    /// have beside - and _, such as the dots between its parts.
    bool looks_random(size_t from, size_t to, bool marks = false) const {
        if (to - from < 16) return false;
        bool seen[4] = {};
        int last = 0;
        size_t changes = 0;
        for (size_t i = from; i < to; i++) {
            const char c = text_[i];
            const int kind = digit(c) ? 1 : small(c) ? 2 : capital(c) ? 3 : 0;
            if (kind == 0) {
                if (one_of(c, "_-+=") || (marks && c > ' ' && c < 127 && !one_of(c, "\"'`()[]{}<>"))) continue;
                return false;
            }
            seen[kind] = true;
            if (kind != last && last != 0) changes++;
            last = kind;
        }
        return seen[1] && seen[2] && seen[3] && changes * 3 >= to - from;
    }

    // ---- quotes, also inside text that is itself quoted ----

    std::optional<Mark> quote(size_t position, bool value) const {
        if (position >= count_ || !one_of(text_[position], "\\\"'`")) return std::nullopt;
        size_t sign = position;
        while (sign < count_ && sign - position < kMostSlashes && text_[sign] == '\\') sign++;
        const size_t slashes = sign - position;
        if (sign >= count_) return std::nullopt;
        if (text_[sign] == '"' || text_[sign] == '\'' || (value && slashes == 0 && text_[sign] == '`')) return Mark{text_[sign], slashes, false};
        if (slashes > 0 && at(sign, "u0022")) return Mark{'"', slashes, true};
        if (slashes > 0 && at(sign, "u0027")) return Mark{'\'', slashes, true};
        return std::nullopt;
    }

    /// What stands between the quote at `position` and the one that closes it, or the end of the line.
    std::pair<size_t, size_t> quoted(size_t position, const Mark& mark) const {
        size_t from = position + mark.length();
        // """text""" opens with three, and may run over several lines.
        if (const std::string text = mark.text(); at(from, text + text)) {
            from += text.size() * 2;
            const size_t close = text_.substr(from, kLongestBlock).find(text + text + text);
            if (close != kNone) return {from, from + close};
        }
        const std::string_view tail = mark.tail();
        size_t i = from;
        while (i < count_ && text_[i] != '\n' && text_[i] != '\r') {
            if (text_[i] != '\\' && text_[i] != mark.sign) { i++; continue; }
            size_t sign = i;
            while (sign < count_ && text_[sign] == '\\') sign++;
            const size_t slashes = sign - i;
            const bool closes = at(sign, tail);
            // Each level of JSON doubles the backslashes, so the count says whether this quote ends the text or is in it.
            if (closes && (slashes < mark.slashes || (slashes - mark.slashes) % (2 * (mark.slashes + 1)) == 0)) return {from, i + (slashes > mark.slashes ? slashes - mark.slashes : 0)};
            i = sign + (closes ? tail.size() : slashes == 0 ? 1 : 0);
        }
        return {from, i};
    }

    /// Behind the quote that closes a text, or where the text ends when none does.
    size_t closed(size_t to, const Mark& mark) const { return at(to, mark.text()) ? to + mark.length() : to; }

    /// The lines below a YAML block value (key: | or key: >), as far as they stand further in than the key. The end is 0 when
    /// none of them can be a secret; nothing when this is no block.
    std::optional<std::pair<size_t, size_t>> block(size_t start, size_t position, Names kind) const {
        size_t i = position;
        // !!binary |
        if (text_[i] == '!') {
            while (i < count_ && i - position < 32 && !white(text_[i])) i++;
            while (i < count_ && blank(text_[i])) i++;
        }
        if (i >= count_ || !one_of(text_[i], "|>")) return std::nullopt;
        i++;
        for (int marks = 0; marks < 2 && i < count_ && (digit(text_[i]) || one_of(text_[i], "-+")); marks++) i++;
        while (i < count_ && blank(text_[i])) i++;
        if (i < count_ && text_[i] == '#') for (const size_t comment = i; i < count_ && i - comment < kLongestGuess && !one_of(text_[i], "\n\r\\");) i++;
        // Inside a quoted text a line ends with \n, with more backslashes the deeper it is quoted.
        size_t slashes = 0;
        while (i + slashes < count_ && slashes < kMostSlashes && text_[i + slashes] == '\\') slashes++;
        size_t line = next_line(i, slashes);
        const auto place = column(start, slashes);
        if (line == 0 || !place) return std::nullopt;
        const auto [indent, first] = *place;
        const bool maybe = kind == Names::Maybe || kind == Names::Folder;
        size_t from = 0, to = 0;
        while (line > 0) {
            size_t inside = line;
            // A diff puts a mark in front of the line.
            if (inside < count_ && (one_of(text_[inside], "+-") || (one_of(text_[inside], ">#") && text_[inside] == first))) inside++;
            while (inside < count_ && blank(text_[inside])) inside++;
            size_t next = 0, stop = inside;
            while (stop < count_ && (next = next_line(stop, slashes)) == 0) {
                size_t run = stop;
                while (run < count_ && text_[run] == '\\') run++;
                // The quote that ends the text around it has fewer backslashes than its line breaks.
                if (run < count_ && text_[run] == '"' && run - stop < slashes) break;
                stop = std::min(run + 1, count_);
            }
            if (stop > inside) {
                if (inside - line <= indent) break;
                if (to == 0) from = inside;
                // Whether a key that may name no secret has one shows in the first line.
                if (to == 0 && maybe && !is_secret(kind, from, stop)) return std::pair<size_t, size_t>{0, 0};
                to = stop;
            }
            line = next;
        }
        if (to == 0 || (!maybe && !is_secret(kind, from, to))) return std::pair<size_t, size_t>{0, 0};
        return std::pair{from, to};
    }

    /// Where the next line starts when this one ends here, at a line break or, inside a quoted text, at \n with this many
    /// backslashes; 0 when it goes on.
    size_t next_line(size_t position, size_t slashes) const {
        if (position >= count_) return 0;
        if (slashes == 0) return text_[position] == '\n' ? position + 1 : text_[position] != '\r' ? 0 : at(position + 1, "\n") ? position + 2 : position + 1;
        size_t i = position;
        while (i < count_ && i - position <= slashes && text_[i] == '\\') i++;
        if (i - position != slashes || i >= count_ || !one_of(text_[i], "nr")) return 0;
        return text_[i] == 'r' && at(i + 1, std::string(slashes, '\\') + "n") ? i + slashes + 2 : i + 1;
    }

    /// How far in the key stands, and what its line starts with; nothing when more than marks and spaces is before it.
    std::optional<std::pair<size_t, char>> column(size_t start, size_t slashes) const {
        if (escape(start, count_) == 1) return std::pair<size_t, char>{0, '\0'};
        size_t i = start, column = 0;
        char first = '\0';
        while (i > 0 && start - i < kLongestGuess) {
            const char c = text_[i - 1];
            if (blank(c) || one_of(c, "-+>#?")) { i--; first = c; column++; continue; }
            if (c != '"' && c != '\'') break;
            size_t run = i - 1;
            while (run > 0 && text_[run - 1] == '\\') run--;
            // The quote that opens the text around it, or one around the key itself.
            if (i - 1 - run < slashes) return std::pair{column, first};
            i = run;
        }
        if (i == 0 || text_[i - 1] == '\n' || text_[i - 1] == '\r' || (one_of(text_[i - 1], "nr") && i > 1 && text_[i - 2] == '\\')) return std::pair{column, first};
        return std::nullopt;
    }

    /// Where the text goes on after a line break written as \n or \r, at any depth of quoting; 0 when there is none.
    size_t line_break(size_t position) const {
        size_t i = position;
        while (i < count_ && i - position < kMostSlashes && text_[i] == '\\') i++;
        return i > position && i < count_ && one_of(text_[i], "nr") ? i + 1 : 0;
    }

    /// The character before a quoted key's opening quote.
    char before(size_t start) const {
        if (start == 0 || !one_of(text_[start - 1], "\"'")) return 0;
        size_t i = start - 1;
        while (i > 0 && text_[i - 1] == '\\') i--;
        return i > 0 ? text_[i - 1] : 0;
    }

    /// Whether only marks and spaces stand between the start of the line and the key.
    bool line_start(size_t start) const {
        if (escape(start, count_) == 1) return true;
        size_t i = start, seen = 0;
        while (i > 0 && seen < 40 && one_of(text_[i - 1], " \t-+>#\"'$\\")) { i--; seen++; }
        return i == 0 || text_[i - 1] == '\n' || text_[i - 1] == '\r' || (one_of(text_[i - 1], "nr") && i > 1 && text_[i - 2] == '\\');
    }

    /// Whether another key and its value start here, so the value before it ends.
    bool key_follows(size_t position) const {
        size_t i = position;
        while (i < count_ && i - position < 4 && blank(text_[i])) i++;
        if (const std::optional<Mark> open = quote(i, false)) i += open->length();
        const size_t name = i;
        while (i < count_ && i - name < 64 && (name_char(text_[i]) || (text_[i] == ' ' && i > name))) i++;
        if (i == name) return false;
        if (const std::optional<Mark> close = quote(i, false)) i += close->length();
        while (i < count_ && blank(text_[i])) i++;
        return i < count_ && one_of(text_[i], "=:");
    }
};

}  // namespace

std::string hide(const std::string& text) { return Scanner(text).run(); }

bool named(const std::string& name) {
    if (name.size() > kLongestKey) return false;
    const Names kind = Scanner(name).kind(0, name.size());
    return kind == Names::Secret || kind == Names::Header;
}

bool named(const std::string& name, const std::string& value) {
    if (named(name)) return true;
    if (name.size() > kLongestKey || value.empty()) return false;
    const Names kind = Scanner(name).kind(0, name.size());
    return kind != Names::Nothing && Scanner(value).is_secret(kind, 0, value.size());
}

bool names_secret(const std::string& field, const std::string& text) {
    return Scanner(field).naming(0, field.size()) && Scanner(text).said(0, text.size()) != Names::Nothing;
}

bool is_value(const std::string& field) { return Scanner(field).called(0, field.size(), "value"); }

}  // namespace mason::secrets
