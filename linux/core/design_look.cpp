#include "design_look.hpp"

#include <algorithm>
#include <charconv>
#include <cmath>

namespace mason::design {

namespace {

// Pages are up to 2 MiB: std::regex recurses for each character it repeats over, so what reads them scans by hand.
bool space(char c) { return c == ' ' || (c >= '\t' && c <= '\r'); }
bool digit(char c) { return c >= '0' && c <= '9'; }
bool letter(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
/// A letter of any language counts as one, as in the other platforms' \w.
bool word(char c) { return letter(c) || digit(c) || c == '_' || static_cast<unsigned char>(c) >= 0x80; }
bool named(char c) { return letter(c) || digit(c) || c == '_' || c == '-'; }

size_t after_space(const std::string& text, size_t at) {
    while (at < text.size() && space(text[at])) at++;
    return at;
}

/// Where `part`, in lower case, starts in `text` from `from`, whatever the case there.
size_t find_any_case(const std::string& text, const std::string& part, size_t from = 0) {
    const auto found = std::search(text.begin() + static_cast<long>(std::min(from, text.size())), text.end(), part.begin(), part.end(),
                                   [](char a, char b) { return (a >= 'A' && a <= 'Z' ? a + 32 : a) == b; });
    return found == text.end() ? std::string::npos : static_cast<size_t>(found - text.begin());
}

// The app sets the user's locale, where a decimal point may be a comma; CSS has none.
double number_from(const std::string& text) {
    double value = 0;
    std::from_chars(text.data(), text.data() + text.size(), value);
    return value;
}
std::string decimal(double value, int most) {
    char out[400];
    std::string text(out, std::to_chars(out, out + sizeof out, value, std::chars_format::fixed, most).ptr);
    if (text.find('.') != std::string::npos) text.erase(text.find_last_not_of('0') + 1);
    if (ends_with(text, ".")) text.pop_back();
    return text == "-0" ? "0" : text;
}

// ---- lengths in a token's value ------------------------------------------------------------------------------------

/// "1.5rem" somewhere in a value.
struct Dimension {
    size_t at = 0, digits = 0, length = 0;  ///< where it starts, how long its number is, and all of it
    double number = 0;
    std::string unit;                       ///< lower case
};
std::vector<Dimension> dimensions(const std::string& value) {
    static const std::set<std::string> units = {"px", "rem", "em", "vw", "vh", "vmin", "vmax", "ch", "pt"};
    std::vector<Dimension> found;
    for (size_t i = 0; i < value.size(); i++) {
        if (!digit(value[i]) && value[i] != '.') continue;
        if (i && (word(value[i - 1]) || value[i - 1] == '.' || value[i - 1] == '#' || value[i - 1] == '-')) continue;
        size_t end = i;
        while (end < value.size() && digit(value[end])) end++;
        if (end + 1 < value.size() && value[end] == '.' && digit(value[end + 1])) {
            end++;
            while (end < value.size() && digit(value[end])) end++;
        }
        if (end == i) continue;
        size_t stop = end;
        while (stop < value.size() && word(value[stop])) stop++;
        const std::string unit = to_lower(value.substr(end, stop - end));
        if (!units.count(unit)) continue;
        found.push_back({i, end - i, stop - i, number_from(value.substr(i, end - i)), unit});
        i = stop - 1;
    }
    return found;
}

/// A length in px: the largest px or rem in it (a clamp's upper end).
double px(const std::string& value) {
    double most = 0;
    for (const Dimension& one : dimensions(value)) {
        if (one.unit == "px") most = std::max(most, one.number);
        else if (one.unit == "rem" || one.unit == "em") most = std::max(most, one.number * 16);
    }
    return most;
}

/// Whole px; other units to three decimals.
std::string sized(double n, const std::string& unit) { return decimal(unit == "px" ? std::floor(n + 0.5) : std::floor(n * 1000 + 0.5) / 1000, 3); }

std::string scaled(const std::string& value, double by) {
    std::string out;
    size_t from = 0;
    for (const Dimension& one : dimensions(value)) {
        out += value.substr(from, one.at - from) + sized(one.number * by, one.unit) + value.substr(one.at + one.digits, one.length - one.digits);
        from = one.at + one.length;
    }
    return out + value.substr(from);
}

// ---- what the pages use a token for ----------------------------------------------------------------------------------

/// The tokens in var(--name) in a value.
void used(const std::string& value, std::set<std::string>& into) {
    for (size_t at = value.find("var("); at != std::string::npos; at = value.find("var(", at + 4)) {
        const size_t start = after_space(value, at + 4);
        if (value.compare(start, 2, "--") != 0) continue;
        size_t end = start;
        while (end < value.size() && named(value[end])) end++;
        if (end > start + 2) into.insert(value.substr(start, end - start));
    }
}

/// Each `property: … var(--x) …` in a stylesheet or a page.
void each_use(const std::string& text, const std::function<void(const std::string& property, const std::string& value)>& say) {
    const auto of_name = [](char c) { return letter(c) || c == '-'; };
    size_t stop = 0, next = 0;  // the end of the value being read, and the next var( from there
    for (size_t i = 0; i < text.size();) {
        if (!of_name(text[i])) {
            i++;
            continue;
        }
        const size_t start = i;
        while (i < text.size() && of_name(text[i])) i++;
        const size_t name_end = i, colon = after_space(text, i);
        if (colon >= text.size() || text[colon] != ':') continue;
        const size_t value = after_space(text, colon + 1);
        if (stop < value) stop = std::min(text.find_first_of(";{}\"", value), text.size());
        if (next < value) next = text.find("var(", value);
        if (next == std::string::npos) return;
        if (next >= stop) continue;
        say(to_lower(text.substr(start, name_end - start)), text.substr(value, stop - value));
        i = stop;
    }
}

// ---- colours -----------------------------------------------------------------------------------------------------------

constexpr double kStrong = 0.075;
constexpr size_t kMost = 6;

/// #rrggbb for a CSS colour (hex or rgb), or empty for anything else and for what is transparent.
std::string hex_of(const std::string& value) {
    const std::string text = to_lower(trim(value));
    if (starts_with(text, "#")) {
        const std::string digits = text.substr(1);
        if (digits.find_first_not_of("0123456789abcdef") != std::string::npos) return "";
        const size_t n = digits.size();
        if (n != 3 && n != 5 && n != 6 && n != 8) return "";
        if ((n == 5 || n == 8) && ends_with(digits, "00")) return "";
        if (n >= 6) return "#" + digits.substr(0, 6);
        return {'#', digits[0], digits[0], digits[1], digits[1], digits[2], digits[2]};
    }
    if (!starts_with(text, "rgb(") && !starts_with(text, "rgba(")) return "";
    const std::string shown = hex_colour(text);
    return shown.size() == 7 && shown[0] == '#' ? shown : "";
}

struct Lch {
    double l = 0, c = 0, h = 0;
};
Lch lch(const std::string& hex) {
    const auto part = [&](size_t at) {
        const double v = std::stoi(hex.substr(at, 2), nullptr, 16) / 255.0;
        return v <= .04045 ? v / 12.92 : std::pow((v + .055) / 1.055, 2.4);
    };
    const double r = part(1), g = part(3), b = part(5);
    const double l = std::cbrt(.4122214708 * r + .5363325363 * g + .0514459929 * b), m = std::cbrt(.2119034982 * r + .6806995451 * g + .1073969566 * b),
                 s = std::cbrt(.0883024619 * r + .2817188376 * g + .6299787005 * b);
    const double x = 1.9779984951 * l - 2.428592205 * m + .4505937099 * s, y = .0259040371 * l + .7827717662 * m - .808675766 * s;
    return {.2104542553 * l + .793617785 * m - .0040720468 * s, std::sqrt(x * x + y * y), std::atan2(y, x) * 180 / M_PI};
}
/// #rrggbb, with less strength where the screen cannot show the colour.
std::string hex_from(Lch c) {
    for (;; c.c *= .96) {
        const double x = c.c * std::cos(c.h * M_PI / 180), y = c.c * std::sin(c.h * M_PI / 180);
        const double l = std::pow(c.l + .3963377774 * x + .2158037573 * y, 3), m = std::pow(c.l - .1055613458 * x - .0638541728 * y, 3),
                     s = std::pow(c.l - .0894841775 * x - 1.291485548 * y, 3);
        const double rgb[] = {4.0767416621 * l - 3.3077115913 * m + .2309699292 * s, -1.2684380046 * l + 2.6097574011 * m - .3413193965 * s,
                              -.0041960863 * l - .7034186147 * m + 1.707614701 * s};
        if (c.c >= .002 && !std::all_of(std::begin(rgb), std::end(rgb), [](double v) { return v > -.001 && v < 1.001; })) continue;
        std::string out = "#";
        for (double v : rgb) {
            v = std::clamp(v, 0.0, 1.0);
            const int part = static_cast<int>(std::floor(255 * (v <= .0031308 ? v * 12.92 : 1.055 * std::pow(v, 1 / 2.4) - .055) + .5));
            out += "0123456789abcdef"[part >> 4];
            out += "0123456789abcdef"[part & 15];
        }
        return out;
    }
}

/// "--teal" for "--teal-700", or empty.
std::string numbered(const std::string& name) {
    const size_t dash = name.rfind('-');
    if (dash == std::string::npos || dash + 1 == name.size() || name.find_first_not_of("0123456789", dash + 1) != std::string::npos) return "";
    const std::string stem = name.substr(0, dash);
    return std::any_of(stem.begin(), stem.end(), letter) ? stem : "";
}

std::string family_words(const std::string& stem) {
    std::string plain = stem;
    std::replace(plain.begin(), plain.end(), '_', '-');
    std::vector<std::string> kept;
    const std::vector<std::string> all = split(plain, '-', false);
    for (const std::string& one : all) {
        const std::string lower = to_lower(one);
        if (one.size() > 1 && lower != "color" && lower != "colour") kept.push_back(one);
    }
    std::string text = join(kept.empty() ? all : kept, " ");
    if (!text.empty() && text[0] >= 'a' && text[0] <= 'z') text[0] = static_cast<char>(text[0] - 32);
    return text;
}

std::vector<Colours> families(const std::vector<Token>& tokens) {
    Values colours;
    for (const Token& token : tokens) {
        if (const std::string hex = hex_of(token.value); !hex.empty()) colours.emplace_back(token.name, hex);
    }
    std::set<std::string> stems;
    for (const auto& [name, hex] : colours) {
        stems.insert(name);
        if (const std::string stem = numbered(name); !stem.empty()) stems.insert(stem);
    }
    const auto stem_of = [&](const std::string& name) {
        // The shortest name this one extends with a dash.
        for (size_t dash = name.find('-', 1); dash != std::string::npos; dash = name.find('-', dash + 1)) {
            if (stems.count(name.substr(0, dash))) return name.substr(0, dash);
        }
        return name;
    };
    std::vector<std::pair<std::string, Values>> groups;
    for (const auto& colour : colours) {
        const std::string stem = stem_of(colour.first);
        auto group = std::find_if(groups.begin(), groups.end(), [&](const auto& made) { return made.first == stem; });
        if (group == groups.end()) group = groups.insert(groups.end(), {stem, {}});
        group->second.push_back(colour);
    }
    std::vector<Colours> all;
    for (const auto& [stem, members] : groups) {
        const std::pair<std::string, std::string>* lead = nullptr;
        double nearest = 0;
        for (const auto& member : members) {
            if (member.first == stem) {
                lead = &member;
                break;
            }
            if (numbered(member.first) != stem) continue;
            const double away = std::abs(number_from(member.first.substr(stem.size() + 1)) - 500);
            if (!lead || away < nearest) {
                lead = &member;
                nearest = away;
            }
        }
        if (!lead || lch(lead->second).c < kStrong) continue;
        Colours family{lead->first, family_words(stem), {}};
        for (const auto& member : members) family.names.push_back(member.first);
        all.push_back(std::move(family));
    }
    // With three families or more, colours that stand alone keep their meaning (success, danger).
    const auto alone = [](const Colours& family) { return family.names.size() < 2; };
    if (all.size() - static_cast<size_t>(std::count_if(all.begin(), all.end(), alone)) >= 3) std::erase_if(all, alone);
    if (all.size() > kMost) all.resize(kMost);
    return all;
}

bool has(const std::vector<std::string>& list, const std::string& name) { return std::find(list.begin(), list.end(), name) != list.end(); }

std::string text_of(const std::string& project, const std::string& path) {
    try {
        return read_file(fs::path(project) / path);
    } catch (const std::exception&) {
        return "";
    }
}

}  // namespace

// ---- §6 Look ---------------------------------------------------------------------------------------------------------

Look Look::read(const std::string& css, const std::vector<std::string>& pages) {
    const std::vector<Token> tokens = tokens_of(css);
    bool own = false;
    std::set<std::string> padding, radius, font;
    const auto read_uses = [&](const std::string& text) {
        own = own || find_any_case(text, "border-radius") != std::string::npos;
        each_use(text, [&](const std::string& property, const std::string& value) {
            if (starts_with(property, "padding") || starts_with(property, "margin") || property == "gap" || property == "row-gap" || property == "column-gap") used(value, padding);
            else if (ends_with(property, "radius")) used(value, radius);
            else if (property == "font-size" || property == "font") used(value, font);
        });
    };
    read_uses(css);
    for (const std::string& page : pages) read_uses(page);
    // A token made from another one (--gap: var(--space-4)) is used where that one is.
    for (std::set<std::string>* into : {&padding, &radius, &font}) {
        for (size_t before = 0; before != into->size();) {
            before = into->size();
            for (const Token& token : tokens) {
                if (into->count(token.name)) used(token.value, *into);
            }
        }
    }
    const auto length = [](const Token& token) { return token.value.find("var(") == std::string::npos && (token.value == "0" || !dimensions(token.value).empty()); };
    Look look;
    look.colours = families(tokens);
    for (const Token& token : tokens) {
        look.values_.emplace_back(token.name, token.value);
        if (!length(token)) continue;
        const double size = px(token.value);
        if (padding.count(token.name)) {
            look.spaces.push_back(token.name);
            continue;
        }
        if (radius.count(token.name) && size < 100) {
            look.corners.push_back(token.name);
            look.corner = std::max(look.corner, size);
        }
        if (!font.count(token.name)) continue;
        // A title is a size a quarter larger than the browser's text or more.
        if (size >= 20) look.sizes.push_back(token.name);
        const std::vector<Dimension> parts = dimensions(token.value);
        const std::string unit = token.value.substr(std::min(token.value.size(), parts[0].digits));
        if (parts[0].length == token.value.size() && (unit == "px" || unit == "rem")) look.font_sizes.emplace_back(token.name, size);
    }
    look.own_corners = own && look.corners.empty();
    return look;
}

const std::string& Look::value(const std::string& name) const {
    static const std::string none;
    const auto found = std::find_if(values_.begin(), values_.end(), [&](const auto& value) { return value.first == name; });
    return found == values_.end() ? none : found->second;
}

std::string Look::shown(const Colours& family, const LookState& state) const {
    const auto chosen = state.colours.find(family.base);
    return chosen != state.colours.end() ? chosen->second : hex_of(value(family.base));
}

LookState Look::shuffled(LookState state, double angle, int set) const {
    static const double hues[4][kMost] = {{0, 180, 60, 120, 270, 220}, {0, 30, 200, 60, 230, 150}, {0, 120, 240, 160, 300, 60}, {0, 210, 45, 165, 280, 100}};
    state.colours.clear();
    for (size_t i = 0; i < colours.size(); i++) {
        Lch colour = lch(hex_of(value(colours[i].base)));
        colour.h = angle + hues[set % 4][i];
        state.colours[colours[i].base] = hex_from(colour);
    }
    return state;
}

Values Look::changes(const LookState& state) const {
    std::map<std::string, std::string> made;
    for (const Colours& family : colours) {
        const auto chosen = state.colours.find(family.base);
        if (chosen == state.colours.end() || hex_of(chosen->second).empty()) continue;
        const Lch from = lch(hex_of(value(family.base))), to = lch(hex_of(chosen->second));
        for (const std::string& name : family.names) {
            const Lch c = lch(hex_of(value(name)));
            // A tint near white hardly moves in lightness, so it stays a tint.
            made[name] = name == family.base ? chosen->second
                                             : hex_from({std::clamp(c.l + (to.l - from.l) * (c.l > .9 ? .1 : 1), .1, .985), c.c * (from.c > 0 ? to.c / from.c : 1), c.h + to.h - from.h});
        }
    }
    if (state.spacing != 1) {
        for (const std::string& name : spaces) made[name] = scaled(value(name), state.spacing);
    }
    if (state.titles != 1) {
        for (const std::string& name : sizes) made[name] = scaled(value(name), state.titles);
    }
    if (state.corners) {
        for (const std::string& name : corners) made[name] = corner > 0 ? scaled(value(name), *state.corners / corner) : sized(*state.corners, "px") + "px";
    }
    Values changed;
    for (const auto& [name, old] : values_) {
        const auto now = made.find(name);
        if (now != made.end() && now->second != old && to_lower(now->second) != hex_of(old)) changed.emplace_back(name, now->second);
    }
    return changed;
}

std::optional<Look> look_of(const Snapshot& snapshot, const std::string& project, const std::map<std::string, std::string>& drawing) {
    if (!snapshot.system || !snapshot.system->has_tokens) return std::nullopt;
    try {
        const std::string css = read_file(fs::path(project) / snapshot.system->tokens_path());
        std::vector<std::string> pages;
        for (const Frame& frame : snapshot.frames) {
            if (!drawing.count(frame.path)) pages.push_back(text_of(project, frame.path));
        }
        return Look::read(css, pages);
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

namespace {

/// Where a variable's first value is, comments skipped: its start and end, or nothing.
std::optional<std::pair<size_t, size_t>> declared_value(const std::string& css, const std::string& name) {
    std::string seen = css;
    for (size_t at = seen.find("/*"); at != std::string::npos; at = seen.find("/*", at)) {
        const size_t end = seen.find("*/", at + 2);
        if (end == std::string::npos) break;
        std::fill(seen.begin() + static_cast<long>(at), seen.begin() + static_cast<long>(end + 2), ' ');
    }
    for (size_t at = seen.find(name); at != std::string::npos; at = seen.find(name, at + 1)) {
        if (at && (word(seen[at - 1]) || seen[at - 1] == '-')) continue;
        const size_t colon = after_space(seen, at + name.size());
        if (colon >= seen.size() || seen[colon] != ':') continue;
        const size_t start = after_space(seen, colon + 1), stop = seen.find_first_of(";{}", start);
        if (stop == std::string::npos || seen[stop] == '{') continue;
        size_t end = stop;
        while (end > start && space(seen[end - 1])) end--;
        if (end > start) return std::make_pair(start, end);
    }
    return std::nullopt;
}

}  // namespace

int keep_look(const Workspace& workspace, Session& session, const std::string& file, const Values& values) {
    const std::string before = workspace.read(file);
    std::string text = before;
    int kept = 0;
    std::vector<std::string> notes;
    for (const auto& [name, value] : values) {
        if (value.find_first_of(";{}") != std::string::npos || value.find("*/") != std::string::npos) throw Error("A token value cannot contain ; { } or */.");
        const auto at = declared_value(text, name);
        if (!at) continue;
        text.replace(at->first, at->second - at->first, value);
        notes.push_back(name + ": " + value);
        kept++;
    }
    if (!kept) return 0;
    workspace.write(file, text);
    record(session, file, before, text, false, kept_look(kept, fs::path(file).filename().string()));
    note_change(session, "The user changed the look in " + file + ": " + join(notes, "; ") + ".");
    announce(workspace.root(), {file});
    return kept;
}

// ---- §7 Match --------------------------------------------------------------------------------------------------------

std::optional<Parts> parts_of(const json& report) {
    if (!report.is_object()) return std::nullopt;
    const auto size = [&](const char* name) -> std::optional<double> {
        const auto found = report.find(name);
        if (found == report.end() || !found->is_number()) return std::nullopt;
        return std::clamp(found->get<double>(), 0.0, 100000.0);
    };
    Parts parts;
    parts.title = size("title");
    parts.header = size("header");
    parts.footer = size("footer");
    parts.button = size("button");
    parts.header_links = static_cast<int>(size("headerLinks").value_or(0));
    parts.footer_links = static_cast<int>(size("footerLinks").value_or(0));
    return parts;
}

namespace {

std::string list_of(const std::vector<std::string>& names) {
    if (names.size() < 2) return names.empty() ? "" : names[0];
    return join({names.begin(), names.end() - 1}, ", ") + " and " + names.back();
}

using Page = std::pair<const Card*, double>;
struct Same {
    double value = 0;
    std::vector<const Card*> cards;
};

/// The pages by value, the clear majority first, or none when all agree or no value is clearly ahead.
std::vector<Same> disagree(const std::vector<Page>& all, double slack, double clear, bool links) {
    std::vector<Page> sorted = all;
    std::stable_sort(sorted.begin(), sorted.end(), [](const Page& a, const Page& b) { return a.second < b.second; });
    std::vector<std::vector<Page>> sets;
    for (const Page& page : sorted) {
        if (sets.empty() || page.second - sets.back()[0].second > slack) sets.emplace_back();
        sets.back().push_back(page);
    }
    if (sets.size() < 2) return {};
    std::vector<Same> made;
    for (const std::vector<Page>& set : sets) {
        // The value most of them have; the smallest of those as common.
        std::map<double, size_t> counts;
        for (const Page& page : set) counts[page.second]++;
        Same same;
        size_t most = 0;
        for (const auto& [value, count] : counts) {
            if (count > most) {
                most = count;
                same.value = value;
            }
        }
        for (const Page& page : all) {
            if (std::any_of(set.begin(), set.end(), [&](const Page& other) { return other.first == page.first; })) same.cards.push_back(page.first);
        }
        made.push_back(std::move(same));
    }
    std::stable_sort(made.begin(), made.end(), [](const Same& a, const Same& b) { return a.cards.size() != b.cards.size() ? a.cards.size() > b.cards.size() : a.value > b.value; });
    // More than half agree, or three in four for a height; a page that has the part leads one that has none.
    const double share = static_cast<double>(made[0].cards.size()) / static_cast<double>(all.size());
    const bool ahead = (made[0].cards.size() >= 2 && share > (clear == .5 ? .5 : clear - .001)) ||
                       (links && made.size() == 2 && made[0].cards.size() == made[1].cards.size() && made[1].value == 0);
    return ahead ? made : std::vector<Same>{};
}

}  // namespace

std::vector<Finding> find_matches(const std::vector<Card>& cards, const std::map<std::string, Parts>& parts, const std::vector<std::pair<std::string, double>>& tokens,
                                  const std::set<std::string>& linked) {
    std::vector<std::pair<std::string, std::vector<const Card*>>> groups;
    for (const Card& card : cards) {
        if (card.size.empty() || card.waiting || !parts.count(card.path)) continue;
        auto group = std::find_if(groups.begin(), groups.end(), [&](const auto& made) { return made.first == card.group; });
        if (group == groups.end()) group = groups.insert(groups.end(), {card.group, {}});
        group->second.push_back(&card);
    }
    std::vector<Finding> found;
    for (const auto& group : groups) {
        const std::string& name = group.first;
        const auto add = [&](const std::string& part, const std::string& noun, const std::function<std::optional<double>(const Parts&)>& of, double slack, double clear, bool links) {
            std::vector<Page> all;
            for (const Card* card : group.second) {
                if (const auto value = of(parts.at(card->path))) all.emplace_back(card, *value);
            }
            const std::vector<Same> sets = disagree(all, slack, clear, links);
            // One finding for a part: links first, then height.
            if (sets.empty() || std::any_of(found.begin(), found.end(), [&](const Finding& made) { return starts_with(made.key, name + "|" + part + "|"); })) return;
            const auto say = [&](double value) { return !links ? decimal(value, 1) + " px" : value == 0 ? "none" : value == 1 ? "1 link" : decimal(value, 0) + " links"; };
            Finding finding;
            std::vector<std::string> details;
            for (size_t i = 0; i < sets.size(); i++) {
                std::vector<std::string> titles;
                for (const Card* card : sets[i].cards) {
                    titles.push_back(card->title);
                    if (i) finding.odd.push_back(card->path);
                }
                details.push_back(say(sets[i].value) + " on " + (titles.size() > (i ? 4u : 3u) ? std::to_string(titles.size()) + " pages" : list_of(titles)));
            }
            if (part == "titles") {
                for (size_t i = 0; i < (sets.size() == 2 ? 2u : 1u); i++) {
                    const auto token = std::find_if(tokens.begin(), tokens.end(), [&](const auto& size) { return std::abs(size.second - sets[i].value) < .5; });
                    if (token == tokens.end()) continue;
                    MatchUse use{"Use " + say(sets[i].value), token->first, sets[i].value, {}};
                    for (size_t j = 0; j < sets.size(); j++) {
                        for (const Card* card : sets[j].cards) {
                            if (j != i) use.paths.push_back(card->path);
                        }
                    }
                    if (std::all_of(use.paths.begin(), use.paths.end(), [&](const std::string& path) { return linked.count(path) > 0; })) finding.uses.push_back(std::move(use));
                }
            }
            finding.key = name + "|" + part + "|" + say(sets[0].value) + "|" + join(finding.odd, ",");
            finding.title = name + " " + part;
            finding.detail = join(details, ", ") + ".";
            if (starts_with(finding.detail, "none")) finding.detail[0] = 'N';
            finding.request = "Give " + list_of(finding.odd) + " the same " + noun + " as " + sets[0].cards[0]->path + " (" + say(sets[0].value) + ").";
            found.push_back(std::move(finding));
        };
        add("titles", "title size", [](const Parts& p) { return p.title; }, 1, .5, false);
        add("header", "header", [](const Parts& p) { return std::optional<double>(p.header ? p.header_links : 0); }, 0, .5, true);
        add("header", "header height", [](const Parts& p) { return p.header; }, 4, .75, false);
        add("footer", "footer", [](const Parts& p) { return std::optional<double>(p.footer ? p.footer_links : 0); }, 0, .5, true);
        add("footer", "footer height", [](const Parts& p) { return p.footer; }, 24, .75, false);
        add("buttons", "main button height", [](const Parts& p) { return p.button; }, 4, .75, false);
    }
    return found;
}

std::vector<Finding> matches_of(const Snapshot& snapshot, const std::string& project, const std::vector<Card>& cards, const std::map<std::string, Parts>& parts, const std::optional<Look>& look) {
    std::set<std::string> linked;
    if (snapshot.system && snapshot.system->has_tokens) {
        const std::string file = to_lower(fs::path(snapshot.system->tokens_path()).filename().string());
        for (const Card& card : cards) {
            if (find_any_case(text_of(project, card.path), file) != std::string::npos) linked.insert(card.path);
        }
    }
    std::vector<Finding> found = find_matches(cards, parts, look ? look->font_sizes : std::vector<std::pair<std::string, double>>{}, linked);
    const std::vector<std::string> left = left_matches(project);
    std::erase_if(found, [&](const Finding& finding) { return has(left, finding.key); });
    return found;
}

namespace {

/// One past an opening tag's '>', quotes respected, or npos.
size_t tag_end(const std::string& html, size_t at) {
    char quote = 0;
    for (size_t i = at; i < html.size(); i++) {
        const char c = html[i];
        if (quote) {
            if (c == quote) quote = 0;
        } else if (c == '"' || c == '\'') {
            quote = c;
        } else if (c == '>') {
            return i + 1;
        }
    }
    return std::string::npos;
}

/// "<style" at `at`, and not "<styled-button".
bool opens(const std::string& html, size_t at, const std::string& name) {
    return at + 1 + name.size() <= html.size() && to_lower(html.substr(at + 1, name.size())) == name && (at + 1 + name.size() == html.size() || !word(html[at + 1 + name.size()]));
}

/// A selector that ends at the title: "h1", ".hero h1", "main > h1.big".
bool names_title(const std::string& selector) {
    for (const std::string& one : split(selector, ',')) {
        const std::string text = trim(one);
        const size_t before = text.find_last_of(" \t\r\n\f\v>+~");
        const std::string last = to_lower(before == std::string::npos ? text : text.substr(before + 1));
        if (starts_with(last, "h1") && (last.size() == 2 || std::string(".#:[").find(last[2]) != std::string::npos)) return true;
    }
    return false;
}

/// The value of font-size in a rule's declarations: its start and length.
std::optional<std::pair<size_t, size_t>> font_size_in(const std::string& rule) {
    for (size_t at = find_any_case(rule, "font-size"); at != std::string::npos; at = find_any_case(rule, "font-size", at + 1)) {
        if (at && (word(rule[at - 1]) || rule[at - 1] == '-')) continue;
        const size_t colon = after_space(rule, at + 9);
        if (colon >= rule.size() || rule[colon] != ':') continue;
        const size_t start = after_space(rule, colon + 1);
        size_t end = std::min(rule.find(';', start), rule.size());
        while (end > start && space(rule[end - 1])) end--;
        if (end > start) return std::make_pair(start, end - start);
    }
    return std::nullopt;
}

/// The first <h1> that is an element of the page, not in a comment, script or style.
size_t title_tag(const std::string& html) {
    for (size_t at = html.find('<'); at != std::string::npos; at = html.find('<', at)) {
        if (html.compare(at, 4, "<!--") == 0) {
            const size_t end = html.find("-->", at + 4);
            at = end == std::string::npos ? at + 1 : end + 3;
            continue;
        }
        size_t next = at + 1;
        for (const char* own : {"script", "style"}) {
            if (!opens(html, at, own)) continue;
            const size_t end = find_any_case(html, std::string("</") + own, at);
            if (end != std::string::npos) next = end + 2;
        }
        if (opens(html, at, "h1") && html.compare(at + 3, 1, "-") != 0) return at;
        at = next;
    }
    return std::string::npos;
}

}  // namespace

std::string use_title(const std::string& html, const std::string& token) {
    std::vector<std::pair<size_t, size_t>> at;
    for (size_t open = find_any_case(html, "<style"); open != std::string::npos; open = find_any_case(html, "<style", open + 1)) {
        if (!opens(html, open, "style")) continue;
        const size_t start = html.find('>', open), stop = start == std::string::npos ? start : find_any_case(html, "</style", start);
        if (stop == std::string::npos) break;
        const std::string css = html.substr(start + 1, stop - start - 1);
        int depth = 0;
        size_t from = 0;
        for (size_t brace = css.find_first_of("{}"); brace != std::string::npos; brace = css.find_first_of("{}", brace + 1)) {
            if (css[brace] == '}') {
                depth--;
                from = brace + 1;
                continue;
            }
            const std::string selector = css.substr(from, brace - from);
            const size_t end = css.find_first_of("{}", brace + 1);
            // A rule for one screen size only is not the page's title size.
            if (depth == 0 && end != std::string::npos && css[end] == '}' && selector.find('@') == std::string::npos && names_title(selector)) {
                if (const auto size = font_size_in(css.substr(brace + 1, end - brace - 1))) at.emplace_back(start + 1 + brace + 1 + size->first, size->second);
            }
            depth++;
            from = brace + 1;
        }
        open = stop;
    }
    std::string out = html;
    if (at.size() == 1) return out.replace(at[0].first, at[0].second, "var(" + token + ")");
    const size_t title = title_tag(html), end = title == std::string::npos ? title : tag_end(html, title);
    if (end == std::string::npos) throw Error("Mason could not find the title in the page's source.");
    return out.replace(title, end - title, with_style(html.substr(title, end - title), "font-size", "var(" + token + ")"));
}

std::string use_match(const Workspace& workspace, Session& session, const MatchUse& use) {
    // Every page is worked out before the first is written: all of them change, or none.
    struct Change {
        std::string path, before, after;
    };
    std::vector<Change> changes;
    for (const std::string& path : use.paths) {
        const std::string before = workspace.read(path);
        const std::string after = use_title(before, use.token);
        if (after != before) changes.push_back({path, before, after});
    }
    std::vector<std::string> paths;
    for (const Change& change : changes) {
        workspace.write(change.path, change.after);
        record(session, change.path, change.before, change.after, false, "Matched the title size");
        save_version(workspace.root(), change.path, change.after, "you", "Matched the title size");
        paths.push_back(change.path);
    }
    const std::string said = matched(use.px, use.paths.size());
    note_change(session, said + " " + join(use.paths, ", ") + " now use " + use.token + ".");
    if (!paths.empty()) announce(workspace.root(), paths);
    return said;
}

namespace {
fs::path left_file(const std::string& project) { return fs::path(project) / ".mason" / "design-match.json"; }
}  // namespace

std::vector<std::string> left_matches(const std::string& project) {
    std::vector<std::string> keys;
    try {
        const json saved = json::parse(read_file(left_file(project)), nullptr, false);
        if (!saved.is_array()) return keys;
        for (const json& key : saved) {
            if (key.is_string()) keys.push_back(key.get<std::string>());
        }
    } catch (const std::exception&) {
    }
    return keys;
}

void leave_match(const std::string& project, const std::string& key) {
    std::vector<std::string> keys = left_matches(project);
    if (!has(keys, key)) keys.push_back(key);
    fs::create_directories(left_file(project).parent_path());
    write_file_atomic(left_file(project), json(keys).dump(-1, ' ', false, json::error_handler_t::replace));
}

// ---- words -----------------------------------------------------------------------------------------------------------

std::string kept_look(int tokens, const std::string& file) { return "Kept the look: " + std::to_string(tokens) + (tokens == 1 ? " value in " : " values in ") + file + "."; }
std::string to_match(size_t count) { return std::to_string(count) + " to match"; }
std::string matched(double px, size_t pages) { return "Titles use " + decimal(px, 1) + " px on " + std::to_string(pages) + (pages == 1 ? " more page." : " more pages."); }
std::string runs_off(int pixels) { return "runs " + std::to_string(pixels) + " px off the edge"; }

int stretched_width(double width, int own) {
    const int w = static_cast<int>(std::lround(std::clamp(width, 320.0, static_cast<double>(std::max(1440, own)))));
    for (const int caught : {390, 834, 1440}) {
        if (std::abs(w - caught) < 14) return caught;
    }
    return w;
}

}  // namespace mason::design
