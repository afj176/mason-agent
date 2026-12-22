#include "design_board.hpp"

#include <glib.h>

#include <algorithm>
#include <cmath>

namespace mason::design {

namespace {

const std::vector<std::string>& sizes() {
    static const std::vector<std::string> list = {kDesktop, kTablet, kPhone};
    return list;
}

bool same_words(const std::string& a, const std::string& b) { return to_lower(a) == to_lower(b); }

/// Case folded for any script; a name that is not UTF-8 folds its ASCII letters only.
std::string lower(const std::string& text) {
    if (!is_valid_utf8(text)) return to_lower(text);
    char* made = g_utf8_strdown(text.c_str(), static_cast<gssize>(text.size()));
    std::string out = made;
    g_free(made);
    return out;
}

std::string first_capital(const std::string& text) {
    if (text.empty() || !is_valid_utf8(text)) return text;
    char letter[6];
    const int length = g_unichar_to_utf8(g_unichar_toupper(g_utf8_get_char(text.c_str())), letter);
    return std::string(letter, static_cast<size_t>(length)) + text.substr(static_cast<size_t>(g_utf8_next_char(text.c_str()) - text.c_str()));
}

bool separator(char c) { return c == '-' || c == '_' || c == '.'; }

bool size_folder(const std::string& name) {
    const std::string low = to_lower(name);
    return low == "mobile" || low == "phone" || low == "tablet" || low == "desktop";
}

/// The size word at the start or end of a file name with the separators beside it: "mobile-" in "mobile-home",
/// ".tablet" in "home.tablet". Something must be left of the name.
struct SizeWord {
    size_t at = 0;
    std::string text;
};
std::optional<SizeWord> size_word(const std::string& stem) {
    const std::string low = to_lower(stem);
    for (const char* word : {"mobile", "phone", "tablet", "desktop"}) {
        if (!starts_with(low, word)) continue;
        const size_t length = std::char_traits<char>::length(word);
        size_t end = length;
        while (end < stem.size() && separator(stem[end])) end++;
        if (end == stem.size() && end > length) end--;
        if (end > length) return SizeWord{0, stem.substr(0, end)};
    }
    for (const char* word : {"mobile", "phone", "tablet", "desktop"}) {
        if (!ends_with(low, word)) continue;
        const size_t begin = stem.size() - std::char_traits<char>::length(word);
        size_t at = begin;
        while (at > 1 && separator(stem[at - 1])) at--;
        if (at < begin) return SizeWord{at, stem.substr(at)};
    }
    return std::nullopt;
}

std::string without_size_word(const std::string& stem) {
    const auto word = size_word(stem);
    return word ? stem.substr(0, word->at) + stem.substr(word->at + word->text.size()) : stem;
}

std::string without_extension(const std::string& file) { return file.substr(0, file.rfind('.')); }
std::string extension_of(const std::string& file) {
    const size_t dot = file.rfind('.');
    return dot == std::string::npos ? "" : file.substr(dot);
}
std::string file_of(const std::string& path) { return path.substr(path.rfind('/') + 1); }
std::string folder_part(const std::string& path) { return path.find('/') == std::string::npos ? "" : path.substr(0, path.rfind('/')); }
std::string join_path(const std::string& folder, const std::string& name) { return folder.empty() || name.empty() ? folder + name : folder + "/" + name; }
std::string inside(const std::string& path, const std::string& folder) { return starts_with(path, folder + "/") ? path.substr(folder.size() + 1) : path; }

/// The folder named only by a size word in a path ("phone/home.html"), as its place among the parts.
std::optional<size_t> size_folder_at(const std::vector<std::string>& parts) {
    for (size_t i = 0; i + 1 < parts.size(); i++) {
        if (size_folder(parts[i])) return i;
    }
    return std::nullopt;
}

/// The path without its one size word, a folder or part of the file name.
std::string bare(const std::string& path) {
    std::vector<std::string> parts = split(path, '/');
    if (const auto at = size_folder_at(parts)) parts.erase(parts.begin() + static_cast<std::ptrdiff_t>(*at));
    else parts.back() = without_size_word(without_extension(parts.back())) + extension_of(parts.back());
    return join(parts, "/");
}

/// Separators as spaces, first letter capital; a name with nothing left keeps the original.
std::string words(const std::string& name, const std::string& original) {
    std::string out;
    for (const char c : name) {
        const bool space = separator(c) || g_ascii_isspace(c);
        if (!space) out += c;
        else if (!out.empty() && out.back() != ' ') out += ' ';
    }
    out = trim(out);
    return first_capital(out.empty() ? original : out);
}

std::string without_leading_digits(const std::string& stem) {
    size_t at = 0;
    while (at < stem.size() && g_ascii_isdigit(stem[at])) at++;
    if (at == 0) return stem;
    while (at < stem.size() && (separator(stem[at]) || g_ascii_isspace(stem[at]))) at++;
    return stem.substr(at);
}

/// The finished frame whose link promises `path`.
const Frame* promised_by(const Link& link, const Snapshot& snapshot, const std::map<std::string, std::string>& drawing) {
    const Frame* from = snapshot.find(link.from);
    if (!from || !from->variant_of.empty() || from->kind == "svg" || !from->deck.empty() || drawing.count(link.from)) return nullptr;
    return from;
}

}  // namespace

Card card(const Frame& frame, const std::string& folder) {
    const std::string path = inside(frame.path, folder), stem = without_extension(file_of(path));
    const int w = frame.width, h = frame.height;
    const auto sized = [&](const std::string& size) {
        const std::string page = lower(without_extension(bare(path)));
        // The title keeps the file's own capitals; only the size word goes.
        const std::string name = size_folder_at(split(path, '/')) ? stem : without_size_word(stem);
        const int rank = static_cast<int>(std::find(sizes().begin(), sizes().end(), size) - sizes().begin());
        return Card{frame.path, w, h, size, rank, page, size, words(name, stem)};
    };
    const auto piece = [&](const std::string& group, int rank, const std::string& title) { return Card{frame.path, w, h, group, rank, "", "", title}; };
    if (!frame.declared.empty()) {
        for (const std::string& size : sizes()) {
            if (same_words(size, frame.declared)) return sized(size);
        }
        return piece(frame.declared, 4, words(stem, stem));
    }
    if (!frame.deck.empty() && frame.kind == "slide" && h <= w) return piece("Slides · " + words(file_of(frame.deck), frame.deck), 3, words(without_leading_digits(stem), stem));
    if (frame.kind == "svg") return piece(kGraphics, 5, words(stem, stem));
    if (w >= 300 && w <= 480 && h > w) return sized(kPhone);
    if ((w >= 481 && w <= 1024 && h * 5 >= w * 6) || (w >= 1000 && w <= 1199 && h >= 700 && w * 5 >= h * 6)) return sized(kTablet);
    if (w >= 1200 && w <= 1920 && h >= 700) return sized(kDesktop);
    return piece(std::to_string(w) + " × " + std::to_string(h), 4, words(stem, stem));
}

std::vector<Card> cards(const std::vector<Frame>& frames, const std::string& folder, const std::string& start, const std::vector<Card>& places) {
    std::vector<Card> out;
    for (const Frame& frame : frames) {
        if (frame.variant_of.empty()) out.push_back(card(frame, folder));
    }
    std::stable_sort(out.begin(), out.end(), [](const Card& a, const Card& b) { return lower(a.path) < lower(b.path); });
    for (const Card& place : places) {
        if (std::none_of(out.begin(), out.end(), [&](const Card& made) { return made.path == place.path; })) out.push_back(place);
    }
    // A second frame with the same page and size stays a page of its own.
    std::set<std::string> taken;
    for (Card& made : out) {
        if (made.size.empty() || taken.insert(made.size + "|" + made.page).second) continue;
        const std::string path = inside(made.path, folder), stem = without_extension(file_of(path));
        made.page = lower(path);
        made.title = words(stem, stem);
    }
    std::string first;
    for (const Card& made : out) {
        if (!start.empty() && made.path == start) first = made.page;
    }
    // Decks sort by their folder; other groups of a rank by their name.
    const auto key = [&](const Card& made) {
        return std::make_tuple(made.rank, lower(made.rank == 3 ? folder_part(made.path) : made.group), made.page.empty() || made.page != first, lower(made.page.empty() ? made.path : made.page));
    };
    std::stable_sort(out.begin(), out.end(), [&](const Card& a, const Card& b) { return key(a) < key(b); });
    return out;
}

std::vector<Card> places(const Snapshot& snapshot, const std::vector<Link>& links, const std::map<std::string, std::string>& drawing, bool running) {
    std::vector<Card> out;
    if (!running && drawing.empty()) return out;
    for (const Link& link : links) {
        if (!link.missing || drawing.count(link.to) || !is_frame_path(link.to, snapshot.folder)) continue;
        const Frame* from = promised_by(link, snapshot, drawing);
        if (!from || std::any_of(out.begin(), out.end(), [&](const Card& made) { return made.path == link.to; })) continue;
        Frame promised = *from;
        promised.path = link.to;
        out.push_back(card(promised, snapshot.folder));
        out.back().waiting = true;
    }
    return out;
}

Frame placed_frame(const std::string& path, const std::string& partial, const Snapshot& snapshot, const std::vector<Link>& links) {
    Frame frame = drawing_frame(path, partial);
    if (contains_ci(partial_frame(partial), "mason:frame")) return frame;
    for (const Link& link : links) {
        if (link.to != path) continue;
        if (const Frame* from = promised_by(link, snapshot, {})) {
            frame.width = from->width;
            frame.height = from->height;
            if (frame.declared.empty()) frame.declared = from->declared;
            break;
        }
    }
    return frame;
}

std::vector<Card> missing(const std::vector<Card>& cards, const std::string& size) {
    std::set<std::string> have;
    for (const Card& made : cards) {
        if (!made.size.empty()) have.insert(made.size);
    }
    std::vector<Card> out;
    if (have.size() < 2 || !have.count(size)) return out;
    // The cards come by rank, so a page's first card is its largest size.
    std::set<std::string> seen;
    for (const Card& made : cards) {
        if (!made.size.empty() && made.size == size) seen.insert(made.page);
    }
    for (const Card& made : cards) {
        if (!made.size.empty() && seen.insert(made.page).second) out.push_back(made);
    }
    return out;
}

std::string draw_request(const std::vector<Card>& cards, const std::string& size, const std::vector<Card>& pages) {
    const auto like = std::find_if(cards.begin(), cards.end(), [&](const Card& made) { return made.size == size && !made.waiting; });
    if (like == cards.end() || pages.empty()) return "";
    const std::string low = to_lower(size);
    // "mobile-*.html", "*.phone.html" or "phone/*.html": the first frame of this size that carries a size word shows how.
    std::string before = (size == kPhone ? "mobile" : low) + "-", after, folder;
    for (const Card& made : cards) {
        if (made.size != size || made.waiting) continue;
        const std::vector<std::string> parts = split(made.path, '/');
        if (const auto at = size_folder_at(parts)) {
            before.clear();
            folder = parts[*at];
            break;
        }
        const auto word = size_word(without_extension(parts.back()));
        if (!word) continue;
        before = word->at == 0 ? word->text : "";
        after = word->at == 0 ? "" : word->text;
        break;
    }
    std::vector<std::string> from, to;
    for (const Card& made : pages) {
        // The new name comes from the page's own name without the size word it has.
        const std::string own = bare(made.path), file = file_of(own);
        from.push_back(made.path);
        to.push_back(join_path(join_path(folder_part(own), folder), before + without_extension(file) + after + extension_of(file)));
    }
    const std::string at = "at " + std::to_string(like->width) + "x" + std::to_string(like->height) + ". Match " + like->path + ".";
    return pages.size() == 1 ? "Draw the " + low + " version of " + from[0] + ". Save it as " + to[0] + " " + at
                             : "Draw the " + low + " version of these pages: " + join(from, ", ") + ". Save them as " + join(to, ", ") + " " + at;
}

std::string count_words(size_t count, const std::string& unit, size_t of) {
    return of > count ? std::to_string(count) + " of " + std::to_string(of) + " " + unit + "s" : std::to_string(count) + " " + unit + (count == 1 ? "" : "s");
}

// ---- §2 and §3 where each card goes --------------------------------------------------------------------------------

namespace {

constexpr double kPad = 24, kGap = 20, kHead = 30, kLabel = 28;

/// Cards by what they share (a group or a page), in the order each first appears.
using Sets = std::vector<std::pair<std::string, std::vector<size_t>>>;

struct Arranger {
    const std::vector<Card>& cards;
    bool by_page;
    double room;
    Sets groups, pages;
    std::vector<std::string> used;  ///< the sizes the project has, in order

    Arranger(const std::vector<Card>& list, bool page_view, double width) : cards(list), by_page(page_view), room(std::max(160.0, width - kPad * 2)) {
        const auto add = [](Sets& sets, const std::string& key, size_t index) {
            auto found = std::find_if(sets.begin(), sets.end(), [&](const auto& set) { return set.first == key; });
            if (found == sets.end()) found = sets.insert(sets.end(), {key, {}});
            found->second.push_back(index);
        };
        for (size_t i = 0; i < cards.size(); i++) {
            add(groups, cards[i].group, i);
            if (!cards[i].page.empty()) add(pages, cards[i].page, i);
        }
        for (const std::string& size : sizes()) {
            if (std::any_of(cards.begin(), cards.end(), [&](const Card& made) { return made.size == size; })) used.push_back(size);
        }
    }

    double ratio(size_t index) const { return static_cast<double>(cards[index].width) / cards[index].height; }

    /// Columns that fit at about the wanted width; one more when that leaves fewer holes in the last row.
    size_t columns(size_t n, double want, double gap) const {
        const size_t c = static_cast<size_t>(std::max(1.0, std::floor((room + gap) / (want + gap))));
        const auto holes = [n](size_t t) { return (t - n % t) % t; };
        if (n <= c) return n;
        return (room + gap) / static_cast<double>(c + 1) - gap >= want * 0.72 && holes(c + 1) < holes(c) ? c + 1 : c;
    }

    /// `base` is a Desktop card's height at this card size. Groups one after another; those that fit on one row share a shelf. Returns where the next row starts.
    double shelves(Board& out, const Sets& list, double y, double base) const {
        double x = 0, row = 0;
        for (const auto& [group, all] : list) {
            const std::string& size = cards[all[0]].size;
            const bool wide = size == kDesktop;
            const double tall = wide ? base : std::max(base, 215.0);
            double big = 0;
            for (const size_t i : all) big = std::max(big, ratio(i));
            const auto shape = [&](size_t i) { return size.empty() ? ratio(i) : big; };
            // A reserved place takes a card's room but is not counted.
            const auto real = [&](size_t i) { return !cards[i].waiting; };
            const size_t drawn = std::count_if(pages.begin(), pages.end(), [&](const auto& page) { return std::any_of(page.second.begin(), page.second.end(), real); });
            const size_t n = all.size(), have = std::count_if(all.begin(), all.end(), real), lack = !size.empty() && used.size() > 1 ? drawn - have : 0;
            BoardHead head{group, group, have, cards[all[0]].unit(), lack ? drawn : 0, lack ? size : "", 0, 0};
            const auto run = [&](size_t from, size_t to, double h) {
                double sum = -kGap;
                for (size_t i = from; i < to; i++) sum += h * shape(all[i]) + kGap;
                return sum;
            };
            // Three or more slides that would take over half the row become a sheet two rows deep.
            const bool sheet = head.unit == "slide" && n > 2 && run(0, n, tall) > room * 0.55;
            const double h = sheet ? (tall - kLabel - 16) / 2 : tall;
            const size_t across = sheet ? (n + 1) / 2 : n;
            double line = 0;
            for (size_t i = 0; i < n; i += across) line = std::max(line, run(i, std::min(n, i + across), h));
            if (line > room || (wide && n > 2)) {
                if (x > 0) {
                    y += row + 34;
                    x = row = 0;
                }
                const size_t cols = columns(n, std::max(150.0, tall * big * (size == kPhone ? 0.8 : 1)), kGap);
                const double w = std::min((room - static_cast<double>(cols - 1) * kGap) / static_cast<double>(cols), tall * big * 1.7), ch = w / big;
                head.y = y;
                out.heads.push_back(head);
                for (size_t i = 0; i < n; i++) {
                    out.boxes[all[i]] = {static_cast<double>(i % cols) * (w + kGap), y + kHead + kLabel + static_cast<double>(i / cols) * (ch + kLabel + 16), w, ch};
                }
                y += kHead + kLabel + static_cast<double>((n + cols - 1) / cols) * (ch + kLabel + 16) + 4;
            } else {
                const double need = std::max(line, lack ? 250.0 : 160.0);
                if (x > 0 && x + need > room) {
                    y += row + 34;
                    x = 0;
                }
                head.x = x;
                head.y = y;
                out.heads.push_back(head);
                double at = x;
                for (size_t i = 0; i < n; i++) {
                    if (i % across == 0) at = x;
                    const double w = h * shape(all[i]);
                    out.boxes[all[i]] = {at, y + kHead + kLabel + static_cast<double>(i / across) * (h + kLabel + 16), w, h};
                    at += w + kGap;
                }
                x += need + 44;
                row = kHead + kLabel + tall;
            }
        }
        return y + (x > 0 ? row : 0);
    }

    /// By page: a set for each page, with one slot for each size the project has.
    double page_sets(Board& out, double y, double base) const {
        constexpr double kIn = 10, kOut = 30;
        std::map<std::string, double> shape;
        double unit = 0;
        for (const std::string& size : used) {
            for (size_t i = 0; i < cards.size(); i++) {
                if (cards[i].size == size) shape[size] = std::max(shape[size], ratio(i));
            }
            unit += shape[size];
        }
        const double inner = kIn * static_cast<double>(used.size() - 1);
        const size_t n = pages.size(), cols = columns(n, std::max(150.0, base * 0.82 * unit + inner), kOut);
        const double set = std::min((room - static_cast<double>(cols - 1) * kOut) / static_cast<double>(cols), base * 1.7 * unit + inner), h = (set - inner) / unit;
        for (size_t i = 0; i < n; i++) {
            const auto& [page, all] = pages[i];
            double x = static_cast<double>(i % cols) * (set + kOut);
            const double top = y + static_cast<double>(i / cols) * (h + 58);
            out.heads.push_back({"page:" + page, cards[all[0]].title, 0, "", 0, "", x, top});
            for (const std::string& size : used) {
                const BoardBox box{x, top + kHead + 2, h * shape[size], h};
                const auto found = std::find_if(all.begin(), all.end(), [&](size_t index) { return cards[index].size == size; });
                if (found != all.end()) out.boxes[*found] = box;
                else out.slots.push_back({page, cards[all[0]].title, size, box});
                x += box.width + kIn;
            }
        }
        return y + static_cast<double>((n + cols - 1) / cols) * (h + 58) + 8;
    }

    Board arrange(double zoom) const {
        Board out;
        out.zoom = zoom;
        out.boxes.resize(cards.size());
        const double base = 225 * zoom / 100;
        double bottom = 18;
        if (by_page && !pages.empty()) {
            bottom = page_sets(out, bottom, base);
            Sets rest;
            for (const auto& group : groups) {
                if (cards[group.second[0]].size.empty()) rest.push_back(group);
            }
            if (!rest.empty()) bottom = shelves(out, rest, bottom, base);
        } else {
            bottom = shelves(out, groups, bottom, base);
        }
        for (BoardBox& box : out.boxes) box.x += kPad;
        for (BoardHead& head : out.heads) head.x += kPad;
        for (BoardSlot& slot : out.slots) slot.box.x += kPad;
        out.height = bottom + 30;
        return out;
    }
};

}  // namespace

Board board(const std::vector<Card>& cards, bool by_page, double width, double height, double zoom) {
    const Arranger arranger(cards, by_page, width);
    if (zoom > 0) return arranger.arrange(zoom);
    for (double size = 150; size > 62; size -= 4) {
        Board all = arranger.arrange(size);
        if (all.height <= height + 6) return all;
    }
    return arranger.arrange(62);
}

}  // namespace mason::design
