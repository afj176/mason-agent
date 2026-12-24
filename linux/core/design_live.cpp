// Design round 2 (docs/design/design-live.md, boards F–N): live side by side, checked frames, compare, select and
// adjust, a design system read from the code, versions, a guided start, drawing on a frame, links and Play. The rules
// and words live here so the app, the thread and the mason CLI say the same; the state lives in DesignState.
#include "design.hpp"

#include "browser.hpp"
#include "computer.hpp"
#include "model.hpp"
#include "numbers.hpp"
#include "rx.hpp"
#include "saved_file.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <ctime>
#include <fstream>
#include <set>
#include <sys/time.h>

#ifdef MASON_HAVE_ZLIB
#include <zlib.h>
#endif

namespace mason::design {

namespace {

std::string plural(size_t n, const char* one, const char* many) { return std::to_string(n) + " " + (n == 1 ? one : many); }

std::string lower_extension(const std::string& path) { return to_lower(fs::path(path).extension().string()); }

/// "3:42 PM" in local time.
std::string clock_time(std::time_t when) {
    std::tm local{};
    localtime_r(&when, &local);
    int hour = local.tm_hour % 12;
    if (hour == 0) hour = 12;
    char text[32];
    std::snprintf(text, sizeof text, "%d:%02d %s", hour, local.tm_min, local.tm_hour < 12 ? "AM" : "PM");
    return text;
}

std::string escape_attribute(const std::string& text) {
    std::string out;
    for (const char c : text) {
        if (c == '"') out += "&quot;";
        else if (c == '&') out += "&amp;";
        else if (c == '<') out += "&lt;";
        else out += c;
    }
    return out;
}

}  // namespace

// ---- §0 live side by side ----------------------------------------------------------------------------------------

std::string frame_name(const std::string& path) {
    const size_t slash = path.find('/');
    return slash == std::string::npos ? path : path.substr(slash + 1);
}

std::string drawing_label(const std::string& name, size_t lines) {
    return "Drawing " + name + (lines > 0 ? " · " + plural(lines, "line", "lines") : "");
}

std::string drew_label(const std::string& name) { return "Drew " + name; }

std::string see_it_live(const std::string& name) { return "See it live: /design open " + name; }

std::string live_tab_label(size_t frames, bool drawing) {
    std::string label = "Design";
    if (drawing) label += " ●";
    if (frames > 0) label += " " + std::to_string(frames);
    return label;
}

size_t count_lines(const std::string& text) {
    if (text.empty()) return 0;
    return static_cast<size_t>(std::count(text.begin(), text.end(), '\n')) + (text.back() == '\n' ? 0 : 1);
}

std::string partial_frame(const std::string& text) {
    const size_t last = text.rfind('>');
    return last == std::string::npos ? "" : text.substr(0, last + 1);
}

bool nothing_visible_yet(const std::string& partial) {
    std::string text = to_lower(partial);
    // Out go the parts that draw nothing: comments, the head, styles, scripts and the title (an unclosed one takes the
    // rest, since it is still being written).
    const auto cut = [&](const std::string& open, const std::string& close) {
        for (size_t at = text.find(open); at != std::string::npos; at = text.find(open, at)) {
            if (open.size() > 1 && open.back() != '-' && at + open.size() < text.size()) {
                const char next = text[at + open.size()];
                if (std::isalnum(static_cast<unsigned char>(next)) || next == '-') {  // <header> is not <head>
                    at += open.size();
                    continue;
                }
            }
            const size_t end = text.find(close, at);
            text.erase(at, end == std::string::npos ? std::string::npos : end + close.size() - at);
        }
    };
    cut("<!--", "-->");
    cut("<head", "</head>");
    cut("<style", "</style>");
    cut("<script", "</script>");
    cut("<title", "</title>");
    static const std::set<std::string> quiet = {"!doctype", "html", "/html", "body", "/body", "meta", "link", "base", "br", "/head", "head"};
    size_t at = 0;
    while (at < text.size()) {
        const size_t open = text.find('<', at);
        const std::string words = text.substr(at, open == std::string::npos ? std::string::npos : open - at);
        if (words.find_first_not_of(" \t\r\n") != std::string::npos) return false;  // words in the body
        if (open == std::string::npos) break;
        const size_t close = text.find('>', open);
        if (close == std::string::npos) break;
        std::string name = text.substr(open + 1, close - open - 1);
        if (!name.empty()) name = name.substr(0, name.find_first_of(" \t\r\n/>", name[0] == '/' ? 1 : 0));
        if (!name.empty() && !quiet.count(name)) return false;  // an element: it may draw a box or a picture
        at = close + 1;
    }
    return true;
}

std::string writing_styles_label(size_t lines) { return "Writing the styles" + (lines > 0 ? " · " + plural(lines, "line", "lines") : ""); }

Frame drawing_frame(const std::string& path, const std::string& partial) {
    Frame frame;
    frame.path = path;
    const bool svg = lower_extension(path) == ".svg";
    const std::string inner = frame_name(path);
    const size_t slash = inner.rfind('/');
    if (svg) frame.kind = "svg";
    else if (slash != std::string::npos) {
        frame.kind = "slide";
        frame.deck = path.substr(0, path.size() - inner.size()) + inner.substr(0, slash);
    }
    std::tie(frame.width, frame.height) = frame_size(partial, svg, frame.kind == "slide");
    if (!svg) frame.declared = declared_kind(partial);
    return frame;
}

int live_panel_width(int window_width, int current) { return window_width > 0 && window_width < 1200 ? window_width / 2 : current; }

bool LiveOpen::should_open(const std::string& request, bool showing_design) {
    if (request.empty() || request == opened_ || request == closed_) return false;
    opened_ = request;
    return !showing_design;
}

void LiveOpen::closed(const std::string& request) {
    if (!request.empty() && request == opened_) closed_ = request;
}

// ---- §1 checked frames -------------------------------------------------------------------------------------------

std::vector<std::string> FrameCheck::issues() const {
    if (!viewed || !activity.empty()) return {};
    std::vector<std::string> out;
    for (const std::string& line : overflow) out.push_back(line);
    for (const std::string& line : console) out.push_back(line);
    for (const std::string& line : verdict_issues) out.push_back(line);
    if (!off_system.empty()) out.push_back(off_system_line(off_system));
    for (const std::string& line : missing_links) out.push_back(line);
    return out;
}

std::string check_state(const FrameCheck* check) {
    if (!check) return "";
    if (!check->activity.empty()) return check->activity;
    if (!check->viewed) return check->looked_at.empty() ? kNotChecked : "Needs recheck";
    const size_t count = check->issues().size();
    return count == 0 ? kChecked : plural(count, "issue", "issues");
}

std::string issues_title(const FrameCheck& check, const std::string& name) { return plural(check.issues().size(), "issue", "issues") + " · " + name; }

std::string issues_line(const FrameCheck& check) { return "From Mason's last look" + (check.looked_at.empty() ? std::string() : ", " + check.looked_at); }

std::vector<std::string> verdict_issues(const std::string& verdict) {
    std::vector<std::string> out;
    const std::string all = trim(verdict);
    if (all.empty() || to_lower(all) == "ok" || to_lower(all) == "ok.") return out;
    static const rx::regex marker("^(?:[-*•]|[0-9]+[.)])\\s+");
    static const rx::regex status(R"(^(?:(?:ok|looks good|no issues(?: found)?|all clear|fixed|resolved)[.!]?|(?:re-?checking|checking|verifying|inspecting)\b(?!.*(?:[:;]|\b(?:but|still|failed|broken|missing|overflows?|clipped)\b)).*)$)", rx::regex::icase);
    for (const std::string& raw : split(all, '\n')) {
        std::string line = rx::regex_replace(trim(raw), marker, "");
        line = trim(line);
        if (!line.empty() && !rx::regex_match(line, status)) out.push_back(line);
    }
    return out;
}

std::string look_step(const std::vector<std::string>& names) {
    return "Look at the frames you changed before you finish: " + join(names, ", ") +
           ". Use view_design, compare each with the request and design/DESIGN.md, and fix what does not match.";
}

void LookRule::wrote(const std::string& path) {
    if (std::find(written_.begin(), written_.end(), path) == written_.end()) written_.push_back(path);
    // Only an actual look followed by another write can earn the second reminder.
    if (viewed_.erase(path) && asked_.count(path) && rechecked_.insert(path).second) asked_.erase(path);
}

void LookRule::viewed(const std::string& path) { viewed_.insert(path); }

std::optional<std::string> LookRule::step() {
    std::vector<std::string> names;
    for (const std::string& path : written_) {
        if (viewed_.count(path) || asked_.count(path)) continue;
        asked_.insert(path);
        names.push_back(frame_name(path));
    }
    if (names.empty()) return std::nullopt;
    return look_step(names);
}

void LookRule::reset() {
    written_.clear();
    viewed_.clear();
    asked_.clear();
    rechecked_.clear();
}

// ---- the round-2 state ------------------------------------------------------------------------------------------

struct DesignState::Round {
    std::map<std::string, FrameCheck> checks;
    /// What goes with one session's next message: its adjustments and marks (each session has its own).
    struct Pending {
        std::vector<Adjustment> adjustments;
        bool before = false;
        std::map<std::string, std::vector<Mark>> marks;
    };
    std::string session;  ///< the session shown
    std::map<std::string, Pending> pending;
    Pending& mine() { return pending[session]; }
    const Pending* mine() const {
        const auto found = pending.find(session);
        return found == pending.end() ? nullptr : &found->second;
    }
    std::vector<Proposal> proposal;
    std::string sources;
    std::optional<Comparison> comparison;
};

std::shared_ptr<DesignState::Round> DesignState::make_round() { return std::make_shared<Round>(); }

std::map<std::string, FrameCheck> DesignState::checks() const {
    std::lock_guard<std::mutex> guard(lock_);
    return round_->checks;
}

void DesignState::wrote(const std::string& path) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        FrameCheck& check = round_->checks[path];
        check.writes++;
        check.viewed = false;
    }
    emit({});
}

void DesignState::looked(const View& view, const std::string& verdict) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        FrameCheck& check = round_->checks[view.path];
        check.viewed = true;
        check.picture = !view.picture.empty();
        check.overflow = view.overflow;
        check.console.clear();
        // Console errors count; log and info lines do not.
        for (const std::string& line : view.console) {
            const std::string low = to_lower(line);
            if (starts_with(low, "log:") || starts_with(low, "info:") || starts_with(low, "debug:")) continue;
            check.console.push_back(line);
        }
        check.blocked = view.blocked;
        check.off_system = view.off_system;
        check.missing_links = view.missing_links;
        check.verdict = trim(verdict);
        check.verdict_issues = verdict_issues(verdict);
        check.looked_at = clock_time(std::time(nullptr));
    }
    emit({});
}

std::string DesignState::session() const {
    std::lock_guard<std::mutex> guard(lock_);
    return round_->session;
}

void DesignState::set_session(const std::string& id) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        if (round_->session == id) return;
        round_->session = id;
    }
    emit({});
}

std::vector<Adjustment> DesignState::adjustments() const {
    std::lock_guard<std::mutex> guard(lock_);
    const Round::Pending* mine = static_cast<const Round&>(*round_).mine();
    return mine ? mine->adjustments : std::vector<Adjustment>{};
}

void DesignState::adjust(const Adjustment& adjustment) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        // The same property of the same element again: one adjustment, from its first value to the last.
        auto& list = round_->mine().adjustments;
        const auto same = std::find_if(list.begin(), list.end(), [&](const Adjustment& item) {
            return item.frame == adjustment.frame && item.selector == adjustment.selector && item.property == adjustment.property;
        });
        if (same != list.end()) {
            same->after = adjustment.after;
            if (same->after == same->before) list.erase(same);
        } else if (adjustment.after != adjustment.before) {
            list.push_back(adjustment);
        }
        round_->mine().before = false;
    }
    emit({});
}

void DesignState::undo_adjustment() {
    {
        std::lock_guard<std::mutex> guard(lock_);
        auto& list = round_->mine().adjustments;
        if (list.empty()) return;
        list.pop_back();
    }
    emit({});
}

void DesignState::clear_adjustments() {
    {
        std::lock_guard<std::mutex> guard(lock_);
        round_->mine().adjustments.clear();
        round_->mine().before = false;
    }
    emit({});
}

bool DesignState::showing_before() const {
    std::lock_guard<std::mutex> guard(lock_);
    const Round::Pending* mine = static_cast<const Round&>(*round_).mine();
    return mine && mine->before;
}

void DesignState::show_before(bool before) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        round_->mine().before = before;
    }
    emit({});
}

std::map<std::string, std::vector<Mark>> DesignState::marks() const {
    std::lock_guard<std::mutex> guard(lock_);
    const Round::Pending* mine = static_cast<const Round&>(*round_).mine();
    return mine ? mine->marks : std::map<std::string, std::vector<Mark>>{};
}

void DesignState::add_mark(const std::string& frame, const Mark& mark) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        round_->mine().marks[frame].push_back(mark);
    }
    emit({});
}

void DesignState::erase_mark(const std::string& frame, size_t index) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        auto& marks = round_->mine().marks;
        auto found = marks.find(frame);
        if (found == marks.end() || index >= found->second.size()) return;
        found->second.erase(found->second.begin() + static_cast<long>(index));
        if (found->second.empty()) marks.erase(found);
    }
    emit({});
}

void DesignState::clear_marks(const std::optional<std::string>& session) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        auto& marks = round_->pending[session ? *session : round_->session].marks;
        if (marks.empty()) return;
        marks.clear();
    }
    emit({});
}

std::vector<Proposal> DesignState::proposal() const {
    std::lock_guard<std::mutex> guard(lock_);
    return round_->proposal;
}

std::string DesignState::proposal_sources() const {
    std::lock_guard<std::mutex> guard(lock_);
    return round_->sources;
}

void DesignState::set_proposal(const std::vector<Proposal>& items, const std::string& sources) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        round_->proposal = items;
        round_->sources = sources;
    }
    emit({});
}

void persist_proposal(const std::string& project, const std::vector<Proposal>& items, const std::string& sources);

void DesignState::keep_item(size_t index, bool kept) {
    std::vector<Proposal> items;
    std::string sources;
    {
        std::lock_guard<std::mutex> guard(lock_);
        if (index >= round_->proposal.size()) return;
        round_->proposal[index].kept = kept;
        items = round_->proposal;
        sources = round_->sources;
    }
    // The choice is kept with the proposal on disk, so a restart shows the same review.
    persist_proposal(project_, items, sources);
    emit({});
}

void DesignState::load_proposal_from_disk() {
    try {
        if (const auto waiting = load_proposal(project_)) {
            std::lock_guard<std::mutex> guard(lock_);
            round_->proposal = waiting->first;
            round_->sources = waiting->second;
        }
    } catch (const std::exception&) {
    }
}

std::optional<Comparison> DesignState::comparison() const {
    std::lock_guard<std::mutex> guard(lock_);
    return round_->comparison;
}

void DesignState::set_comparison(const std::optional<Comparison>& comparison) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        round_->comparison = comparison;
    }
    emit({});
}

// ---- §2 compare: pictures ----------------------------------------------------------------------------------------

std::optional<Picture> decode_png(const std::string& png) {
#ifdef MASON_HAVE_ZLIB
    if (png.size() < 33 || png.compare(0, 8, "\x89PNG\r\n\x1a\n") != 0) return std::nullopt;
    const auto word = [&](size_t at) {
        return (static_cast<uint32_t>(static_cast<unsigned char>(png[at])) << 24) | (static_cast<uint32_t>(static_cast<unsigned char>(png[at + 1])) << 16) |
               (static_cast<uint32_t>(static_cast<unsigned char>(png[at + 2])) << 8) | static_cast<uint32_t>(static_cast<unsigned char>(png[at + 3]));
    };
    int width = 0, height = 0, depth = 0, colour = 0, interlace = 0;
    std::string data, palette, transparency;
    for (size_t at = 8; at + 12 <= png.size();) {
        const uint32_t length = word(at);
        const std::string kind = png.substr(at + 4, 4);
        if (at + 12 + length > png.size()) return std::nullopt;
        const std::string body = png.substr(at + 8, length);
        if (kind == "IHDR" && body.size() >= 13) {
            width = static_cast<int>(word(at + 8));
            height = static_cast<int>(word(at + 12));
            depth = static_cast<unsigned char>(body[8]);
            colour = static_cast<unsigned char>(body[9]);
            interlace = static_cast<unsigned char>(body[12]);
        } else if (kind == "PLTE") {
            palette = body;
        } else if (kind == "tRNS") {
            transparency = body;
        } else if (kind == "IDAT") {
            data += body;
        } else if (kind == "IEND") {
            break;
        }
        at += 12 + length;
    }
    if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || depth != 8 || interlace != 0) return std::nullopt;
    const int channels = colour == 0 ? 1 : colour == 2 ? 3 : colour == 3 ? 1 : colour == 4 ? 2 : colour == 6 ? 4 : 0;
    if (channels == 0) return std::nullopt;
    const size_t stride = static_cast<size_t>(width) * static_cast<size_t>(channels);
    std::string raw((stride + 1) * static_cast<size_t>(height), '\0');
    uLongf size = static_cast<uLongf>(raw.size());
    if (uncompress(reinterpret_cast<Bytef*>(raw.data()), &size, reinterpret_cast<const Bytef*>(data.data()), static_cast<uLong>(data.size())) != Z_OK || size != raw.size()) return std::nullopt;
    std::vector<unsigned char> rows(stride * static_cast<size_t>(height));
    std::vector<unsigned char> previous(stride, 0);
    for (int y = 0; y < height; y++) {
        const unsigned char filter = static_cast<unsigned char>(raw[static_cast<size_t>(y) * (stride + 1)]);
        const unsigned char* in = reinterpret_cast<const unsigned char*>(raw.data()) + static_cast<size_t>(y) * (stride + 1) + 1;
        unsigned char* out = rows.data() + static_cast<size_t>(y) * stride;
        for (size_t x = 0; x < stride; x++) {
            const int a = x >= static_cast<size_t>(channels) ? out[x - static_cast<size_t>(channels)] : 0;
            const int b = previous[x];
            const int c = x >= static_cast<size_t>(channels) ? previous[x - static_cast<size_t>(channels)] : 0;
            int value = in[x];
            switch (filter) {
                case 1: value += a; break;
                case 2: value += b; break;
                case 3: value += (a + b) / 2; break;
                case 4: {
                    const int p = a + b - c, pa = std::abs(p - a), pb = std::abs(p - b), pc = std::abs(p - c);
                    value += pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                    break;
                }
                default: break;
            }
            out[x] = static_cast<unsigned char>(value & 0xFF);
        }
        std::copy(out, out + stride, previous.begin());
    }
    Picture picture;
    picture.width = width;
    picture.height = height;
    picture.rgba.resize(static_cast<size_t>(width) * static_cast<size_t>(height) * 4);
    for (size_t i = 0, n = static_cast<size_t>(width) * static_cast<size_t>(height); i < n; i++) {
        const unsigned char* p = rows.data() + i * static_cast<size_t>(channels);
        unsigned char r = 0, g = 0, b = 0, a = 255;
        if (colour == 0) r = g = b = p[0];
        else if (colour == 4) { r = g = b = p[0]; a = p[1]; }
        else if (colour == 2) { r = p[0]; g = p[1]; b = p[2]; }
        else if (colour == 6) { r = p[0]; g = p[1]; b = p[2]; a = p[3]; }
        else if (colour == 3) {
            const size_t index = p[0];
            if (index * 3 + 2 < palette.size()) {
                r = static_cast<unsigned char>(palette[index * 3]);
                g = static_cast<unsigned char>(palette[index * 3 + 1]);
                b = static_cast<unsigned char>(palette[index * 3 + 2]);
            }
            if (index < transparency.size()) a = static_cast<unsigned char>(transparency[index]);
        }
        picture.rgba[i * 4] = static_cast<char>(r);
        picture.rgba[i * 4 + 1] = static_cast<char>(g);
        picture.rgba[i * 4 + 2] = static_cast<char>(b);
        picture.rgba[i * 4 + 3] = static_cast<char>(a);
    }
    return picture;
#else
    (void)png;
    return std::nullopt;
#endif
}

std::string encode_png(const Picture& picture) {
    computer::Image image;
    image.width = picture.width;
    image.height = picture.height;
    image.rgb.resize(static_cast<size_t>(picture.width) * static_cast<size_t>(picture.height) * 3);
    for (size_t i = 0, n = static_cast<size_t>(picture.width) * static_cast<size_t>(picture.height); i < n; i++) {
        // Over white.
        const int a = static_cast<unsigned char>(picture.rgba[i * 4 + 3]);
        for (int c = 0; c < 3; c++) {
            const int v = static_cast<unsigned char>(picture.rgba[i * 4 + static_cast<size_t>(c)]);
            image.rgb[i * 3 + static_cast<size_t>(c)] = static_cast<char>((v * a + 255 * (255 - a)) / 255);
        }
    }
    return computer::encode_png(image);
}

namespace {
int channel(const Picture& picture, int x, int y, int c) {
    if (x < 0 || y < 0 || x >= picture.width || y >= picture.height) return 255;
    return static_cast<unsigned char>(picture.rgba[(static_cast<size_t>(y) * static_cast<size_t>(picture.width) + static_cast<size_t>(x)) * 4 + static_cast<size_t>(c)]);
}
}  // namespace

std::vector<Region> diff_regions(const Picture& a, const Picture& b, int cell, double threshold) {
    cell = std::max(4, cell);
    const int width = std::max(a.width, b.width), height = std::max(a.height, b.height);
    const int columns = (width + cell - 1) / cell, rows = (height + cell - 1) / cell;
    std::vector<double> amount(static_cast<size_t>(columns) * static_cast<size_t>(rows), 0);
    std::vector<char> changed(amount.size(), 0);
    for (int row = 0; row < rows; row++) {
        for (int column = 0; column < columns; column++) {
            double total = 0;
            int count = 0;
            for (int y = row * cell; y < std::min(height, (row + 1) * cell); y += 2) {
                for (int x = column * cell; x < std::min(width, (column + 1) * cell); x += 2) {
                    // Outside one picture counts as fully changed.
                    const bool outside = x >= a.width || y >= a.height || x >= b.width || y >= b.height;
                    double d = 0;
                    if (outside) d = 255;
                    else {
                        for (int c = 0; c < 3; c++) d += std::abs(channel(a, x, y, c) - channel(b, x, y, c));
                        d /= 3;
                    }
                    total += d;
                    count++;
                }
            }
            const size_t index = static_cast<size_t>(row) * static_cast<size_t>(columns) + static_cast<size_t>(column);
            amount[index] = count ? total / count : 0;
            changed[index] = amount[index] > threshold ? 1 : 0;
        }
    }
    // Cells that touch (corners too) make one region.
    std::vector<Region> regions;
    std::vector<char> seen(changed.size(), 0);
    for (size_t start = 0; start < changed.size(); start++) {
        if (!changed[start] || seen[start]) continue;
        std::vector<size_t> stack = {start};
        seen[start] = 1;
        int left = columns, top = rows, right = -1, bottom = -1;
        double total = 0;
        int cells = 0;
        while (!stack.empty()) {
            const size_t at = stack.back();
            stack.pop_back();
            const int column = static_cast<int>(at % static_cast<size_t>(columns)), row = static_cast<int>(at / static_cast<size_t>(columns));
            left = std::min(left, column);
            right = std::max(right, column);
            top = std::min(top, row);
            bottom = std::max(bottom, row);
            total += amount[at];
            cells++;
            for (int dy = -1; dy <= 1; dy++) {
                for (int dx = -1; dx <= 1; dx++) {
                    const int c = column + dx, r = row + dy;
                    if (c < 0 || r < 0 || c >= columns || r >= rows) continue;
                    const size_t next = static_cast<size_t>(r) * static_cast<size_t>(columns) + static_cast<size_t>(c);
                    if (changed[next] && !seen[next]) {
                        seen[next] = 1;
                        stack.push_back(next);
                    }
                }
            }
        }
        Region region;
        region.x = left * cell;
        region.y = top * cell;
        region.width = std::min(width, (right + 1) * cell) - region.x;
        region.height = std::min(height, (bottom + 1) * cell) - region.y;
        region.amount = cells ? total / cells : 0;
        regions.push_back(region);
    }
    std::sort(regions.begin(), regions.end(), [](const Region& x, const Region& y) { return x.width * x.height > y.width * y.height; });
    return regions;
}

Picture difference_picture(const Picture& a, const Picture& b, const std::vector<Region>& regions) {
    Picture out;
    out.width = std::max(a.width, b.width);
    out.height = std::max(a.height, b.height);
    out.rgba.assign(static_cast<size_t>(out.width) * static_cast<size_t>(out.height) * 4, static_cast<char>(255));
    for (int y = 0; y < out.height; y++) {
        for (int x = 0; x < out.width; x++) {
            bool inside = false;
            for (const Region& region : regions) {
                if (x >= region.x && y >= region.y && x < region.x + region.width && y < region.y + region.height) { inside = true; break; }
            }
            const size_t at = (static_cast<size_t>(y) * static_cast<size_t>(out.width) + static_cast<size_t>(x)) * 4;
            for (int c = 0; c < 3; c++) {
                // The built page faded over the frame; changed areas tinted orange.
                const double base = 0.35 * channel(a, x, y, c) + 0.65 * channel(b, x, y, c);
                const double faded = 255 - (255 - base) * 0.45;
                static const int tint[3] = {232, 89, 12};
                const double value = inside ? faded * 0.55 + tint[c] * 0.45 : faded;
                out.rgba[at + static_cast<size_t>(c)] = static_cast<char>(std::clamp(static_cast<int>(value), 0, 255));
            }
        }
    }
    return out;
}

// ---- §2 compare: elements -------------------------------------------------------------------------------------------

std::vector<Element> elements_of(const json& list) {
    std::vector<Element> out;
    if (!list.is_array()) return out;
    for (const json& item : list) {
        if (!item.is_object()) continue;
        Element element;
        element.selector = item.value("selector", "");
        element.text = item.value("text", "");
        element.x = item.value("x", 0);
        element.y = item.value("y", 0);
        element.width = item.value("width", 0);
        element.height = item.value("height", 0);
        element.color = item.value("color", "");
        element.background = item.value("background", "");
        element.font = item.value("font", "");
        out.push_back(element);
    }
    return out;
}

std::string hex_colour(const std::string& css) {
    const std::string text = to_lower(trim(css));
    static const rx::regex rgb("^rgba?\\(\\s*([0-9.]+)[\\s,]+([0-9.]+)[\\s,]+([0-9.]+)(?:[\\s,/]+([0-9.]+%?))?\\s*\\)$");
    rx::smatch match;
    char out[16];
    if (rx::regex_match(text, match, rgb)) {
        if (match[4].matched && match[4].str() != "1" && decimal_number(match[4].str()).value_or(0) == 0) return "transparent";
        const auto part = [&](size_t group) { return static_cast<int>(std::clamp(decimal_number(match[group].str()).value_or(0), 0.0, 255.0)); };
        std::snprintf(out, sizeof out, "#%02x%02x%02x", part(1), part(2), part(3));
        return out;
    }
    static const rx::regex hex3("^#([0-9a-f])([0-9a-f])([0-9a-f])$");
    if (rx::regex_match(text, match, hex3)) return "#" + match[1].str() + match[1].str() + match[2].str() + match[2].str() + match[3].str() + match[3].str();
    static const rx::regex hex6("^#[0-9a-f]{6}$");
    static const rx::regex hex8("^(#[0-9a-f]{6})[0-9a-f]{2}$");
    if (rx::regex_match(text, hex6)) return text;
    if (rx::regex_match(text, match, hex8)) return match[1].str();
    return text;
}

namespace {
int overlap(const Region& region, const Element& element) {
    const int w = std::min(region.x + region.width, element.x + element.width) - std::max(region.x, element.x);
    const int h = std::min(region.y + region.height, element.y + element.height) - std::max(region.y, element.y);
    return w > 0 && h > 0 ? w * h : 0;
}

/// The built page's element that is the frame's: the same selector and words, else the same words, else the same
/// selector nearest to it.
const Element* counterpart(const Element& element, const std::vector<Element>& built) {
    for (const Element& other : built) {
        if (other.selector == element.selector && other.text == element.text) return &other;
    }
    if (!element.text.empty()) {
        for (const Element& other : built) {
            if (other.text == element.text) return &other;
        }
    }
    const Element* nearest = nullptr;
    long best = 0;
    for (const Element& other : built) {
        if (other.selector != element.selector || (!element.text.empty() && !other.text.empty() && other.text != element.text)) continue;
        const long distance = std::labs(other.x - element.x) + std::labs(other.y - element.y);
        if (!nearest || distance < best) { nearest = &other; best = distance; }
    }
    return nearest;
}

std::optional<Difference> difference_of(const Element& element, const std::vector<Element>& built) {
    Difference found;
    found.selector = element.selector;
    found.text = element.text;
    const Element* other = counterpart(element, built);
    if (!other) {
        found.kind = "missing";
        found.detail = "Not on the built page";
        return found;
    }
    if (std::abs(other->width - element.width) > 2) {
        found.kind = "size";
        found.detail = std::to_string(element.width) + " wide in the frame, " + std::to_string(other->width) + " built";
        return found;
    }
    if (std::abs(other->height - element.height) > 2) {
        found.kind = "size";
        found.detail = std::to_string(element.height) + " high in the frame, " + std::to_string(other->height) + " built";
        return found;
    }
    const int dy = other->y - element.y, dx = other->x - element.x;
    if (std::abs(dy) > 2) {
        found.kind = "position";
        found.detail = std::to_string(std::abs(dy)) + "px " + (dy > 0 ? "lower" : "higher") + " than the frame";
        return found;
    }
    if (std::abs(dx) > 2) {
        found.kind = "position";
        found.detail = std::to_string(std::abs(dx)) + "px further " + (dx > 0 ? "right" : "left") + " than the frame";
        return found;
    }
    const std::string fb = hex_colour(element.background), bb = hex_colour(other->background);
    if (fb != bb && !(fb == "transparent" && bb == "transparent")) {
        found.kind = "colour";
        found.detail = fb + " in the frame, " + bb + " built";
        return found;
    }
    const std::string fc = hex_colour(element.color), bc = hex_colour(other->color);
    if (fc != bc) {
        found.kind = "colour";
        found.detail = fc + " in the frame, " + bc + " built";
        return found;
    }
    return std::nullopt;
}
}  // namespace

std::vector<Difference> differences(const std::vector<Region>& regions, const std::vector<Element>& frame, const std::vector<Element>& built, size_t most) {
    std::vector<Difference> list;
    std::set<std::string> named;
    for (const Region& region : regions) {
        if (list.size() >= most) break;
        // The frame's elements in the region, the most specific first: those mostly inside it, smallest first.
        std::vector<const Element*> inside;
        for (const Element& element : frame) {
            const int area = std::max(1, element.width * element.height);
            if (overlap(region, element) * 2 >= area || overlap(region, element) * 2 >= region.width * region.height) inside.push_back(&element);
        }
        std::sort(inside.begin(), inside.end(), [](const Element* x, const Element* y) {
            const bool xt = !x->text.empty(), yt = !y->text.empty();
            if (xt != yt) return xt;
            return x->width * x->height < y->width * y->height;
        });
        // A region holds one difference: the first element there that differs.
        for (const Element* element : inside) {
            const std::string key = element->selector + "|" + element->text;
            if (named.count(key)) continue;
            std::optional<Difference> found = difference_of(*element, built);
            if (!found) continue;
            named.insert(key);
            found->region = region;
            list.push_back(*found);
            break;
        }
    }
    // Numbered as you read the page: top to bottom, left to right.
    std::sort(list.begin(), list.end(), [](const Difference& x, const Difference& y) {
        if (std::abs(x.region.y - y.region.y) > 8) return x.region.y < y.region.y;
        return x.region.x < y.region.x;
    });
    return list;
}

namespace {
/// How a page reads in the words: "/index.html" for a project file or a preview's path.
std::string page_words(const std::string& page) {
    static const rx::regex address("^https?://[^/]+(/.*)?$", rx::regex::icase);
    rx::smatch match;
    if (rx::regex_match(page, match, address)) return match[1].matched && !match[1].str().empty() ? match[1].str() : "/";
    return starts_with(page, "/") ? page : "/" + page;
}
}  // namespace

std::string Comparison::header() const { return "Compare · " + frame_name(frame) + " with " + page_words(page); }

std::string Comparison::line() const {
    return "Compared " + frame_name(frame) + " with " + page_words(page) + " · " + (list.empty() ? std::string("no differences") : plural(list.size(), "difference", "differences"));
}

std::string Comparison::text() const {
    if (!error.empty()) return error;
    std::string out = line();
    for (size_t i = 0; i < list.size(); i++) {
        const Difference& item = list[i];
        out += "\n" + std::to_string(i + 1) + ". " + item.selector + (item.text.empty() ? "" : " \"" + item.text + "\"") + ": " + item.kind + " · " + item.detail;
    }
    return out;
}

std::string launch_address(const std::string& project) {
    for (const char* name : {".mason/launch.json", ".claude/launch.json"}) {
        try {
            const json file = outside_json(read_file(fs::path(project) / name));
            if (!file.is_object() || !file.contains("configurations") || !file["configurations"].is_array()) continue;
            for (const json& item : file["configurations"]) {
                if (!item.is_object()) continue;
                if (item.contains("url") && item["url"].is_string()) {
                    static const rx::regex local("^(https?://(?:127\\.0\\.0\\.1|localhost|\\[::1\\])(?::[0-9]+)?)", rx::regex::icase);
                    rx::smatch match;
                    const std::string url = item["url"].get<std::string>();
                    if (rx::regex_search(url, match, local)) return match[1].str();
                }
                if (item.contains("port") && item["port"].is_number_integer()) return "http://127.0.0.1:" + std::to_string(item["port"].get<int>());
            }
        } catch (const std::exception&) {
        }
    }
    return "";
}

std::string built_page(const Workspace& workspace, const Frame& frame, const std::string& named, const std::string& address) {
    if (!trim(named).empty()) {
        const std::string page = trim(named);
        if (starts_with(page, "http://") || starts_with(page, "https://")) return page;
        if (!address.empty() && starts_with(page, "/") && !workspace.exists(page.substr(1))) return address + page;
        return starts_with(page, "/") ? page.substr(1) : page;
    }
    std::string stem = fs::path(frame.name()).stem().string();
    const std::string wanted = stem == "home" || stem == "index" ? "index.html" : stem + ".html";
    if (!address.empty()) return address + "/" + wanted;
    // The shallowest page of that name outside the design folder.
    std::string best;
    std::error_code failure;
    const fs::path root = workspace.root();
    for (auto it = fs::recursive_directory_iterator(root, fs::directory_options::skip_permission_denied, failure); !failure && it != fs::recursive_directory_iterator(); it.increment(failure)) {
        const std::string name = it->path().filename().string();
        if (it->is_directory(failure)) {
            if (name == "node_modules" || name == ".git" || name == ".mason" || name == "design" || name == "designs" || starts_with(name, ".") || it.depth() > 4) it.disable_recursion_pending();
            continue;
        }
        if (name != wanted) continue;
        const std::string relative = fs::relative(it->path(), root, failure).generic_string();
        if (best.empty() || std::count(relative.begin(), relative.end(), '/') < std::count(best.begin(), best.end(), '/')) best = relative;
    }
    return best;
}

std::string build_frame(const std::string& request) {
    static const rx::regex pattern("^Build (\\S+) into the app");
    rx::smatch match;
    const std::string text = trim(request);
    return rx::regex_search(text, match, pattern) ? match[1].str() : "";
}

Comparison compare(const Workspace& workspace, const std::string& frame_path, const std::string& page, const fs::path& folder, const CancelToken& cancel) {
    Comparison result;
    result.page = page;
    const Snapshot snapshot = read(workspace.root());
    const Frame* frame = snapshot.find(frame_path);
    if (!frame) throw Error("No frame named " + frame_path + " in " + snapshot.folder + "/.");
    result.frame = frame->path;
    result.width = frame->width;
    result.height = frame->height;
    if (trim(page).empty()) {
        result.error = kCompareEmpty;
        return result;
    }
    std::error_code failure;
    fs::create_directories(folder, failure);
    result.frame_png = folder / (frame->stem() + "-frame.png");
    result.built_png = folder / (frame->stem() + "-built.png");
    result.difference_png = folder / (frame->stem() + "-difference.png");
    const browser::Render framed = browser::render_page(workspace, frame->path, frame->width, frame->height, result.frame_png, cancel);
    browser::Render built;
    try {
        const bool address = starts_with(page, "http://") || starts_with(page, "https://");
        if (address) {
            const HttpResponse answered = http_get(page, {}, 10, cancel);
            if (answered.status >= 400) throw Error("The preview answered " + std::to_string(answered.status) + ".");
        } else if (!workspace.exists(page)) {
            throw Error(page + " is not in the project.");
        }
        built = browser::render_page(workspace, page, frame->width, frame->height, result.built_png, cancel);
    } catch (const Cancelled&) {
        throw;
    } catch (const std::exception&) {
        result.error = kCompareEmpty;
        return result;
    }
    const std::optional<Picture> a = decode_png(read_file(result.frame_png)), b = decode_png(read_file(result.built_png));
    if (!a || !b) {
        result.error = kCompareEmpty;
        return result;
    }
    const std::vector<Region> regions = diff_regions(*a, *b);
    result.list = differences(regions, elements_of(framed.elements), elements_of(built.elements));
    write_file_atomic(result.difference_png, encode_png(difference_picture(*a, *b, regions)));
    return result;
}

std::string fix_request(const Comparison& comparison) {
    std::string out = "Fix the differences between " + comparison.frame + " and the built page " + page_words(comparison.page) +
                      ". The frame is the reference: change the built page, not the frame. Mason compared the two pictures region by region:";
    for (size_t i = 0; i < comparison.list.size(); i++) {
        const Difference& item = comparison.list[i];
        out += "\n" + std::to_string(i + 1) + ". " + item.selector + (item.text.empty() ? "" : " \"" + item.text + "\"") + ": " + item.kind + " · " + item.detail;
    }
    return out;
}

// ---- §3 select and adjust ----------------------------------------------------------------------------------------

const std::vector<Property>& properties() {
    static const std::vector<Property> list = {
        {"Text", "Font", "font-family"},     {"Text", "Size", "font-size"},       {"Text", "Weight", "font-weight"},  {"Text", "Line height", "line-height"},
        {"Text", "Colour", "color"},         {"Box", "Width", "width"},           {"Box", "Height", "height"},        {"Box", "Padding", "padding"},
        {"Box", "Margin", "margin"},         {"Box", "Gap", "gap"},               {"Box", "Radius", "border-radius"}, {"Box", "Border", "border"},
        {"Box", "Background", "background-color"}, {"Box", "Shadow", "box-shadow"}, {"Box", "Opacity", "opacity"},  {"Layout", "Display", "display"},
        {"Layout", "Direction", "flex-direction"}, {"Layout", "Align", "align-items"}, {"Layout", "Justify", "justify-content"},
    };
    return list;
}

std::vector<Token> tokens_for(const std::string& css_property, const std::vector<Token>& tokens) {
    std::string wanted;
    if (css_property == "color" || css_property == "background-color" || css_property == "border-color") wanted = "color";
    else if (css_property == "font-size" || css_property == "line-height" || css_property == "width" || css_property == "height" || css_property == "padding" || css_property == "margin" ||
             css_property == "gap" || css_property == "border-radius")
        wanted = "length";
    else if (css_property == "font-family") wanted = "font";
    else if (css_property == "box-shadow") wanted = "shadow";
    std::vector<Token> out;
    for (const Token& token : tokens) {
        const bool fits = wanted == "font" ? starts_with(token.name, "--font") : wanted == "shadow" ? token.name.find("shadow") != std::string::npos : !wanted.empty() && token.kind == wanted;
        if (fits) out.push_back(token);
    }
    return out;
}

std::string adjustments_bar(const std::vector<Adjustment>& list) {
    if (list.empty()) return "";
    std::vector<std::string> frames;
    for (const Adjustment& item : list) {
        if (std::find(frames.begin(), frames.end(), item.frame) == frames.end()) frames.push_back(item.frame);
    }
    return plural(list.size(), "adjustment", "adjustments") + " · " + (frames.size() == 1 ? frame_name(frames.front()) : std::to_string(frames.size()) + " frames");
}

std::string adjustments_request(const std::vector<Adjustment>& list) {
    if (list.empty()) return "";
    std::vector<std::string> frames;
    for (const Adjustment& item : list) {
        if (std::find(frames.begin(), frames.end(), item.frame) == frames.end()) frames.push_back(item.frame);
    }
    std::string out = "Make these adjustments in " + join(frames, ", ") +
                      " in the source, using the design system's tokens where they exist. The pictures show each element before and after:";
    std::vector<std::string> elements;
    for (const Adjustment& item : list) {
        const std::string key = item.frame + "|" + item.selector;
        if (std::find(elements.begin(), elements.end(), key) != elements.end()) continue;
        elements.push_back(key);
        std::vector<std::string> changes;
        for (const Adjustment& other : list) {
            if (other.frame == item.frame && other.selector == item.selector) changes.push_back(other.property + " " + other.before + " → " + other.after);
        }
        out += "\n- " + (frames.size() > 1 ? frame_name(item.frame) + " " : std::string()) + item.selector + (item.text.empty() ? "" : " \"" + item.text + "\"") + ": " + join(changes, "; ");
    }
    return out;
}

namespace {
/// The last compound of a selector: "section.hero > h1:nth-of-type(2)" → tag h1; "#cta" → id cta; "a.cta" → a, cta.
struct Wanted {
    std::string id, tag, klass;
};
Wanted wanted_of(const std::string& selector) {
    std::string last = trim(selector);
    const size_t space = last.find_last_of(" >");
    if (space != std::string::npos) last = last.substr(space + 1);
    last = last.substr(0, last.find(':'));
    Wanted wanted;
    static const rx::regex parts("^([a-zA-Z][a-zA-Z0-9-]*)?(?:#([A-Za-z0-9_-]+))?(?:\\.([A-Za-z0-9_-]+))?");
    rx::smatch match;
    if (rx::regex_search(last, match, parts)) {
        wanted.tag = to_lower(match[1].str());
        wanted.id = match[2].str();
        wanted.klass = match[3].str();
    }
    if (wanted.id.empty()) {
        // "#cta h1" names its element by id only when it is the last part.
        static const rx::regex lone_id("^#([A-Za-z0-9_-]+)$");
        const std::string whole = trim(selector);
        if (rx::regex_match(whole, match, lone_id)) wanted.id = match[1].str();
    }
    return wanted;
}

std::string tag_name(const std::string& tag) {
    static const rx::regex name("^<([a-zA-Z][a-zA-Z0-9-]*)");
    rx::smatch match;
    return rx::regex_search(tag, match, name) ? to_lower(match[1].str()) : "";
}

/// One past the end of the element whose opening tag ends at `open_end`: its matching closing tag, counting nesting
/// of the same name. A void element ends with its tag.
size_t element_end(const std::string& html, size_t open_end, const std::string& name) {
    static const std::set<std::string> lonely = {"img", "input", "br", "hr", "meta", "link", "source", "area", "col", "embed", "wbr"};
    if (lonely.count(name) || (open_end >= 2 && html[open_end - 2] == '/')) return open_end;
    int depth = 1;
    const rx::regex tags("<(/?)" + name + "\\b[^>]*>", rx::regex::icase);
    for (auto it = rx::sregex_iterator(html.begin() + static_cast<long>(open_end), html.end(), tags); it != rx::sregex_iterator(); ++it) {
        if ((*it)[1].str() == "/") depth--;
        else if ((*it)[0].str().size() < 2 || (*it)[0].str()[(*it)[0].str().size() - 2] != '/') depth++;
        if (depth == 0) return open_end + static_cast<size_t>(it->position(0) + it->length(0));
    }
    return open_end;
}
}  // namespace

std::optional<std::pair<size_t, size_t>> find_element(const std::string& html, const std::string& selector, const std::string& text) {
    const Wanted wanted = wanted_of(selector);
    rx::smatch match;
    if (!wanted.id.empty()) {
        const rx::regex by_id("<[a-zA-Z][^>]*\\bid\\s*=\\s*[\"']" + wanted.id + "[\"'][^>]*>");
        if (rx::regex_search(html, match, by_id)) return std::make_pair(static_cast<size_t>(match.position(0)), static_cast<size_t>(match.position(0) + match.length(0)));
    }
    const std::string words = trim(text);
    if (!words.empty()) {
        // The text once in the file: its nearest opening tag before it (of the wanted name when there is one).
        size_t count = 0, at = std::string::npos;
        for (size_t found = html.find(words); found != std::string::npos; found = html.find(words, found + 1)) {
            count++;
            at = found;
        }
        if (count == 1) {
            static const rx::regex opening("<([a-zA-Z][a-zA-Z0-9-]*)\\b[^>]*>");
            std::optional<std::pair<size_t, size_t>> best;
            const std::string before = html.substr(0, at);
            for (auto it = rx::sregex_iterator(before.begin(), before.end(), opening); it != rx::sregex_iterator(); ++it) {
                const std::string name = to_lower((*it)[1].str());
                if (!wanted.tag.empty() && name != wanted.tag) continue;
                const size_t start = static_cast<size_t>(it->position(0)), end = start + static_cast<size_t>(it->length(0));
                // It must still be open where the text is.
                if (element_end(html, end, name) < at && element_end(html, end, name) != end) continue;
                best = std::make_pair(start, end);
            }
            if (best) return best;
        }
    }
    if (!wanted.klass.empty()) {
        const rx::regex by_class("<" + (wanted.tag.empty() ? std::string("[a-zA-Z][a-zA-Z0-9-]*") : wanted.tag) + "\\b[^>]*\\bclass\\s*=\\s*[\"'][^\"']*\\b" + wanted.klass + "\\b[^\"']*[\"'][^>]*>", rx::regex::icase);
        std::vector<std::pair<size_t, size_t>> found;
        for (auto it = rx::sregex_iterator(html.begin(), html.end(), by_class); it != rx::sregex_iterator(); ++it) {
            found.emplace_back(static_cast<size_t>(it->position(0)), static_cast<size_t>(it->position(0) + it->length(0)));
        }
        if (found.size() == 1) return found.front();
    }
    return std::nullopt;
}

std::string with_style(const std::string& tag, const std::string& property, const std::string& value) {
    static const rx::regex style("\\bstyle\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)')", rx::regex::icase);
    rx::smatch match;
    if (rx::regex_search(tag, match, style)) {
        std::vector<std::string> kept;
        bool replaced = false;
        for (const std::string& raw : split(match[1].str() + match[2].str(), ';')) {
            const std::string declaration = trim(raw);
            if (declaration.empty()) continue;
            const std::string name = to_lower(trim(declaration.substr(0, declaration.find(':'))));
            if (name == to_lower(property)) {
                kept.push_back(property + ": " + value);
                replaced = true;
            } else {
                kept.push_back(declaration);
            }
        }
        if (!replaced) kept.push_back(property + ": " + value);
        const std::string quote = match[1].matched ? "\"" : "'";
        return tag.substr(0, static_cast<size_t>(match.position(0))) + "style=" + quote + join(kept, "; ") + quote + tag.substr(static_cast<size_t>(match.position(0) + match.length(0)));
    }
    const size_t close = tag.size() >= 2 && tag[tag.size() - 2] == '/' ? tag.size() - 2 : tag.size() - 1;
    return tag.substr(0, close) + " style=\"" + escape_attribute(property + ": " + value) + "\"" + tag.substr(close);
}

Applied apply_adjustments(const Workspace& workspace, Session& session, const std::vector<Adjustment>& list) {
    Applied applied;
    const Snapshot snapshot = read(workspace.root());
    std::map<std::string, std::string> files;  // path → new text
    std::map<std::string, std::string> before;
    const auto text_of = [&](const std::string& path) -> std::string& {
        if (!files.count(path)) {
            files[path] = workspace.read(path);
            before[path] = files[path];
        }
        return files[path];
    };
    std::vector<std::string> notes;
    for (const Adjustment& item : list) {
        const std::string label = item.selector + " " + item.property;
        try {
            if (starts_with(item.property, "--")) {
                // A token's value: written in the system's tokens file.
                if (!snapshot.system) throw Error("no tokens");
                std::string& tokens = text_of(snapshot.system->tokens_path());
                const std::string changed = with_variable(tokens, item.property, item.after);
                if (changed == tokens) throw Error("no such token");
                tokens = changed;
            } else {
                std::string& html = text_of(item.frame);
                const auto at = find_element(html, item.selector, item.text);
                if (!at) throw Error("not found");
                const std::string tag = html.substr(at->first, at->second - at->first);
                html.replace(at->first, at->second - at->first, with_style(tag, item.property, item.after));
            }
            applied.written.push_back(label);
            notes.push_back(frame_name(item.frame) + " " + item.selector + ": " + item.property + " " + item.before + " → " + item.after);
        } catch (const std::exception&) {
            applied.skipped.push_back(label);
        }
    }
    std::vector<std::string> paths;
    for (const auto& [path, text] : files) {
        if (text == before[path]) continue;
        workspace.write(path, text);
        record(session, path, before[path], text, false, "Adjusted " + path);
        if (is_frame_path(path, snapshot.folder)) save_version(workspace.root(), path, text, "you", "Adjustments");
        paths.push_back(path);
    }
    if (!notes.empty()) note_change(session, "You adjusted " + join(notes, "; "));
    if (!paths.empty()) announce(workspace.root(), paths);
    return applied;
}

void link_element(const Workspace& workspace, Session& session, const std::string& frame, const std::string& selector, const std::string& text, const std::string& target) {
    const std::string source = workspace.read(frame);
    const auto at = find_element(source, selector, text);
    if (!at) throw Error("Mason could not tell which element that is in " + frame_name(frame) + ".");
    // The link is written relative to the frame: both are in the design folder.
    const std::string from_folder = fs::path(frame).parent_path().generic_string();
    std::string href = fs::path(target).lexically_relative(from_folder.empty() ? "." : from_folder).generic_string();
    if (href.empty()) href = frame_name(target);
    std::string changed = source;
    const std::string tag = source.substr(at->first, at->second - at->first);
    const std::string name = tag_name(tag);
    if (name == "a") {
        static const rx::regex existing("\\bhref\\s*=\\s*(?:\"[^\"]*\"|'[^']*')", rx::regex::icase);
        std::string linked = rx::regex_search(tag, existing) ? rx::regex_replace(tag, existing, "href=\"" + escape_attribute(href) + "\"", rx::regex_constants::format_first_only)
                                                              : tag.substr(0, tag.size() - 1) + " href=\"" + escape_attribute(href) + "\">";
        changed.replace(at->first, at->second - at->first, linked);
    } else {
        // Anything else keeps its place in the layout: it navigates on click (the same on every platform).
        static const rx::regex existing("\\sonclick\\s*=\\s*(\"[^\"]*\"|'[^']*')", rx::regex::icase);
        std::string cleaned = rx::regex_replace(tag, existing, "", rx::regex_constants::format_first_only);
        const size_t close = cleaned.size() >= 2 && cleaned[cleaned.size() - 2] == '/' ? cleaned.size() - 2 : cleaned.size() - 1;
        cleaned = cleaned.substr(0, close) + " onclick=\"location.href='" + escape_attribute(href) + "'\"" + cleaned.substr(close);
        changed.replace(at->first, at->second - at->first, cleaned);
    }
    workspace.write(frame, changed);
    record(session, frame, source, changed, false, "Linked " + frame);
    note_change(session, "You linked " + selector + " in " + frame_name(frame) + " to " + href);
    save_version(workspace.root(), frame, changed, "you", "Link to " + frame_name(target));
    announce(workspace.root(), {frame});
}

// ---- §4 a design system read from the code -----------------------------------------------------------------------

bool has_code(const std::string& project) {
    static const std::set<std::string> kinds = {".css", ".scss", ".sass", ".less", ".tsx", ".jsx", ".ts", ".js", ".vue", ".svelte", ".html", ".swift", ".cs", ".xaml", ".cpp", ".py", ".go", ".rs"};
    std::error_code failure;
    int seen = 0;
    for (auto it = fs::recursive_directory_iterator(project, fs::directory_options::skip_permission_denied, failure); !failure && it != fs::recursive_directory_iterator(); it.increment(failure)) {
        const std::string name = it->path().filename().string();
        if (it->is_directory(failure)) {
            if (name == "node_modules" || name == "design" || name == "designs" || starts_with(name, ".") || it.depth() > 5) it.disable_recursion_pending();
            continue;
        }
        if (++seen > 5000) break;
        if (kinds.count(lower_extension(name))) return true;
    }
    return false;
}

namespace {
std::string hue_name(const std::string& hex) {
    if (hex.size() != 7) return "Colour";
    const int r = std::stoi(hex.substr(1, 2), nullptr, 16), g = std::stoi(hex.substr(3, 2), nullptr, 16), b = std::stoi(hex.substr(5, 2), nullptr, 16);
    const int high = std::max({r, g, b}), low = std::min({r, g, b});
    if (high - low < 24) return high > 235 ? "White" : high < 40 ? "Black" : "Grey";
    double hue = 0;
    const double d = high - low;
    if (high == r) hue = std::fmod((g - b) / d, 6.0);
    else if (high == g) hue = (b - r) / d + 2;
    else hue = (r - g) / d + 4;
    hue *= 60;
    if (hue < 0) hue += 360;
    if (hue < 15 || hue >= 345) return "Red";
    if (hue < 45) return "Orange";
    if (hue < 70) return "Yellow";
    if (hue < 165) return "Green";
    if (hue < 195) return "Teal";
    if (hue < 255) return "Blue";
    if (hue < 290) return "Purple";
    return "Pink";
}

std::string title_of(const std::string& variable) {
    std::string name = variable.substr(std::min<size_t>(2, variable.size()));
    for (const char* prefix : {"color-", "colour-", "clr-", "font-", "space-", "spacing-", "radius-", "shadow-"}) {
        if (starts_with(name, prefix) && name.size() > std::strlen(prefix)) {
            name = name.substr(std::strlen(prefix));
            break;
        }
    }
    name = replace_all(name, "-", " ");
    if (!name.empty()) name[0] = static_cast<char>(std::toupper(static_cast<unsigned char>(name[0])));
    return name;
}

std::string slug_of(const std::string& name) {
    std::string out;
    for (const char c : to_lower(name)) {
        if (std::isalnum(static_cast<unsigned char>(c))) out += c;
        else if (!out.empty() && out.back() != '-') out += '-';
    }
    while (!out.empty() && out.back() == '-') out.pop_back();
    return out;
}

std::string family_of(const std::string& value) {
    std::string first = trim(split(value, ',').front());
    first = replace_all(replace_all(first, "\"", ""), "'", "");
    return trim(first);
}

/// The whole pixels a rule's number names. No page has a size past 10,000, and "." is none.
int pixels(const std::string& number) { return static_cast<int>(std::clamp(decimal_number(number).value_or(0), 0.0, 10000.0)); }

bool generic_family(const std::string& family) {
    static const std::set<std::string> generic = {"sans-serif", "serif", "monospace", "system-ui", "cursive", "fantasy", "inherit", "initial", "unset", "ui-sans-serif", "ui-serif", "ui-monospace", "-apple-system", "blinkmacsystemfont"};
    return family.empty() || generic.count(to_lower(family)) || starts_with(to_lower(family), "var(");
}
}  // namespace

std::vector<Proposal> read_system_from(const std::string& project, std::string* sources) {
    static const std::set<std::string> style_kinds = {".css", ".scss", ".sass", ".less"};
    static const std::set<std::string> code_kinds = {".tsx", ".jsx", ".ts", ".js", ".vue", ".svelte", ".html", ".mjs", ".cjs"};
    std::vector<std::string> style_files, component_files;
    std::string logo;
    std::map<std::string, std::string> texts;
    std::error_code failure;
    const fs::path root = project;
    int seen = 0;
    for (auto it = fs::recursive_directory_iterator(root, fs::directory_options::skip_permission_denied, failure); !failure && it != fs::recursive_directory_iterator(); it.increment(failure)) {
        const std::string name = it->path().filename().string();
        if (it->is_directory(failure)) {
            if (name == "node_modules" || name == "design" || name == "designs" || name == "dist" || name == "build" || name == "vendor" || starts_with(name, ".") || it.depth() > 6) it.disable_recursion_pending();
            continue;
        }
        if (++seen > 4000) break;
        const std::string relative = fs::relative(it->path(), root, failure).generic_string();
        const std::string kind = lower_extension(name);
        const std::string stem = to_lower(fs::path(name).stem().string());
        if (logo.empty() && starts_with(stem, "logo") && (kind == ".svg" || kind == ".png")) logo = relative;
        const bool style = style_kinds.count(kind) > 0, code = code_kinds.count(kind) > 0 || starts_with(name, "tailwind.config");
        if (!style && !code) continue;
        std::error_code size_failure;
        if (fs::file_size(it->path(), size_failure) > 512 * 1024) continue;
        try {
            texts[relative] = read_file(it->path());
        } catch (const std::exception&) {
            continue;
        }
        if (style || starts_with(name, "tailwind.config") || stem.find("theme") != std::string::npos) style_files.push_back(relative);
        // A component: a capitalised file in a components folder (or any capitalised .tsx/.jsx/.vue/.svelte file).
        const bool capital = !name.empty() && std::isupper(static_cast<unsigned char>(name[0]));
        if (capital && (kind == ".tsx" || kind == ".jsx" || kind == ".vue" || kind == ".svelte")) component_files.push_back(relative);
    }
    std::string all;
    for (const auto& [path, text] : texts) all += text + "\n";
    std::vector<Proposal> items;
    // Colours: the custom properties first, with how often each is used; then raw colours used often.
    std::set<std::string> covered;
    std::map<std::string, std::string> first_file;
    static const rx::regex declaration("(--[A-Za-z0-9_-]+)\\s*:\\s*([^;}\\n]+)");
    std::vector<std::pair<std::string, std::string>> variables;
    std::set<std::string> declared;
    for (const std::string& path : style_files) {
        const std::string& text = texts[path];
        for (auto it = rx::sregex_iterator(text.begin(), text.end(), declaration); it != rx::sregex_iterator(); ++it) {
            const std::string name = (*it)[1].str(), value = trim((*it)[2].str());
            if (!declared.insert(name).second) continue;
            variables.emplace_back(name, value);
            first_file[name] = path;
        }
    }
    const auto uses_of = [&](const std::string& needle) {
        size_t count = 0;
        for (size_t at = all.find(needle); at != std::string::npos; at = all.find(needle, at + needle.size())) count++;
        return count;
    };
    for (const auto& [name, value] : variables) {
        if (token_kind(value) != "color") continue;
        Proposal item;
        item.kind = "colour";
        item.name = title_of(name);
        item.token = name;
        item.value = hex_colour(value);
        covered.insert(item.value);
        item.detail = plural(uses_of("var(" + name), "use", "uses");
        items.push_back(item);
    }
    static const rx::regex raw_colour("#[0-9a-fA-F]{6}\\b|#[0-9a-fA-F]{3}\\b|rgba?\\([^)]*\\)");
    std::map<std::string, size_t> raw;
    std::map<std::string, std::set<std::string>> raw_files;
    for (const auto& [path, text] : texts) {
        for (auto it = rx::sregex_iterator(text.begin(), text.end(), raw_colour); it != rx::sregex_iterator(); ++it) {
            const std::string hex = hex_colour(it->str());
            if (hex.size() != 7 || covered.count(hex)) continue;
            raw[hex]++;
            raw_files[hex].insert(fs::path(path).filename().string());
        }
    }
    std::vector<std::pair<size_t, std::string>> ranked;
    for (const auto& [hex, count] : raw) ranked.emplace_back(count, hex);
    std::sort(ranked.rbegin(), ranked.rend());
    std::set<std::string> names;
    for (const Proposal& item : items) names.insert(item.name);
    for (size_t i = 0; i < ranked.size() && i < 6; i++) {
        Proposal item;
        item.kind = "colour";
        item.value = ranked[i].second;
        std::string name = hue_name(item.value);
        for (int n = 2; names.count(name); n++) name = hue_name(item.value) + " " + std::to_string(n);
        names.insert(name);
        item.name = name;
        item.token = "--color-" + slug_of(name);
        const auto& files = raw_files[item.value];
        item.detail = plural(ranked[i].first, "use", "uses") + (files.size() == 1 ? ", only in " + *files.begin() : "");
        items.push_back(item);
    }
    // Type: the families used, most used first: body, then a display face, and a mono face for code.
    static const rx::regex family_rule("font-family\\s*:\\s*([^;}\\n]+)", rx::regex::icase);
    std::map<std::string, size_t> families;
    for (const auto& [path, text] : texts) {
        for (auto it = rx::sregex_iterator(text.begin(), text.end(), family_rule); it != rx::sregex_iterator(); ++it) {
            std::string value = trim((*it)[1].str());
            if (starts_with(value, "var(")) continue;
            const std::string family = family_of(value);
            if (!generic_family(family)) families[family]++;
        }
    }
    for (const auto& [name, value] : variables) {
        if (starts_with(name, "--font") && !generic_family(family_of(value))) families[family_of(value)] += 2;
    }
    std::vector<std::pair<size_t, std::string>> faces;
    for (const auto& [family, count] : families) faces.emplace_back(count, family);
    std::sort(faces.rbegin(), faces.rend());
    static const rx::regex size_rule("font-size\\s*:\\s*([0-9.]+)px", rx::regex::icase);
    std::map<int, size_t> sizes;
    for (auto it = rx::sregex_iterator(all.begin(), all.end(), size_rule); it != rx::sregex_iterator(); ++it) sizes[pixels((*it)[1].str())]++;
    int body_size = 16, display_size = 0;
    size_t most = 0;
    for (const auto& [size, count] : sizes) {
        if (count > most) { most = count; body_size = size; }
        display_size = std::max(display_size, size);
    }
    bool body = false, display = false, code = false;
    for (const auto& [count, family] : faces) {
        const bool mono = contains_ci(family, "mono") || contains_ci(family, "code") || contains_ci(family, "consolas") || contains_ci(family, "courier");
        Proposal item;
        item.kind = "type";
        item.value = family;
        if (mono && !code) {
            code = true;
            item.name = "Code";
            item.token = "--font-code";
            item.detail = family + " · prices and codes";
        } else if (!mono && !body) {
            body = true;
            item.name = "Body";
            item.token = "--font-body";
            item.detail = family + " · " + std::to_string(body_size) + "/" + std::to_string(static_cast<int>(std::lround(body_size * 1.5))) + " · regular";
        } else if (!mono && !display) {
            display = true;
            item.name = "Display";
            item.token = "--font-display";
            item.detail = family + (display_size > 0 ? " · " + std::to_string(display_size) + " · bold · headings" : " · headings");
        } else {
            continue;
        }
        items.push_back(item);
    }
    // Spacing, radius and shadow: the values the code uses most.
    const auto px_values = [&](const std::string& property) {
        const rx::regex rule(property + "\\s*:\\s*([^;}\\n]+)", rx::regex::icase);
        std::map<int, size_t> counts;
        for (auto it = rx::sregex_iterator(all.begin(), all.end(), rule); it != rx::sregex_iterator(); ++it) {
            static const rx::regex number("([0-9.]+)px");
            const std::string value = (*it)[1].str();
            for (auto n = rx::sregex_iterator(value.begin(), value.end(), number); n != rx::sregex_iterator(); ++n) {
                const int px = pixels((*n)[1].str());
                if (px > 0 && px <= 128) counts[px]++;
            }
        }
        return counts;
    };
    std::map<int, size_t> spacing;
    for (const char* property : {"padding", "margin", "gap"}) {
        for (const auto& [px, count] : px_values(property)) spacing[px] += count;
    }
    std::vector<int> scale;
    for (const auto& [px, count] : spacing) {
        if (px % 4 == 0 && count > 0) scale.push_back(px);
    }
    if (scale.size() > 7) scale.resize(7);
    if (!scale.empty()) {
        Proposal item;
        item.kind = "spacing";
        item.name = "Scale";
        item.token = "--space";
        std::vector<std::string> shown;
        for (const int px : scale) shown.push_back(std::to_string(px));
        item.value = join(shown, " ");
        item.detail = join(shown, " · ");
        items.push_back(item);
    }
    std::map<int, size_t> radii = px_values("border-radius");
    if (!radii.empty()) {
        std::vector<std::pair<size_t, int>> ordered;
        for (const auto& [px, count] : radii) ordered.emplace_back(count, px);
        std::sort(ordered.rbegin(), ordered.rend());
        std::vector<int> kept;
        for (size_t i = 0; i < ordered.size() && i < 3; i++) kept.push_back(ordered[i].second);
        std::sort(kept.begin(), kept.end());
        std::vector<std::string> shown;
        for (const int px : kept) shown.push_back(std::to_string(px));
        Proposal item;
        item.kind = "radius";
        item.name = "Radius";
        item.token = "--radius";
        item.value = join(shown, " ");
        item.detail = join(shown, " · ");
        items.push_back(item);
    }
    static const rx::regex shadow_rule("box-shadow\\s*:\\s*([^;}\\n]+)", rx::regex::icase);
    std::map<std::string, size_t> shadows;
    for (auto it = rx::sregex_iterator(all.begin(), all.end(), shadow_rule); it != rx::sregex_iterator(); ++it) {
        const std::string value = trim((*it)[1].str());
        if (value != "none" && !starts_with(value, "var(")) shadows[value]++;
    }
    if (!shadows.empty()) {
        const auto top = std::max_element(shadows.begin(), shadows.end(), [](const auto& x, const auto& y) { return x.second < y.second; });
        Proposal item;
        item.kind = "shadow";
        item.name = "Card shadow";
        item.token = "--shadow-card";
        item.value = top->first;
        item.detail = top->first;
        items.push_back(item);
    }
    // Components and the logo.
    std::sort(component_files.begin(), component_files.end(), [](const std::string& x, const std::string& y) {
        const bool xc = x.find("components/") != std::string::npos, yc = y.find("components/") != std::string::npos;
        return xc != yc ? xc : x < y;
    });
    std::set<std::string> component_names;
    for (const std::string& path : component_files) {
        if (component_names.size() >= 4) break;
        const std::string name = fs::path(path).stem().string();
        if (!component_names.insert(name).second) continue;
        Proposal item;
        item.kind = "component";
        item.name = name;
        item.value = path;
        item.detail = path;
        items.push_back(item);
    }
    if (!logo.empty()) {
        Proposal item;
        item.kind = "logo";
        item.name = "Logo";
        item.value = logo;
        item.detail = logo;
        items.push_back(item);
    }
    if (sources) {
        std::vector<std::string> named;
        for (size_t i = 0; i < style_files.size() && i < 2; i++) named.push_back(style_files[i]);
        if (style_files.size() > 2) named.push_back(plural(style_files.size() - 2, "more stylesheet", "more stylesheets"));
        if (!component_files.empty()) named.push_back(plural(component_files.size(), "component", "components"));
        if (!logo.empty()) named.push_back(logo);
        *sources = named.empty() ? "" : "From " + join(named, ", ");
    }
    return items;
}

std::string kept_line(const std::vector<Proposal>& items) {
    const size_t kept = static_cast<size_t>(std::count_if(items.begin(), items.end(), [](const Proposal& item) { return item.kept; }));
    return std::to_string(kept) + " of " + std::to_string(items.size()) + " kept";
}

std::string tokens_css(const std::vector<Proposal>& kept) {
    std::string out = ":root {\n";
    for (const Proposal& item : kept) {
        if (!item.kept) continue;
        if (item.kind == "colour") out += "  " + item.token + ": " + item.value + ";\n";
        else if (item.kind == "type") out += "  " + item.token + ": \"" + item.value + "\", " + (item.name == "Code" ? "monospace" : "sans-serif") + ";\n";
        else if (item.kind == "spacing" || item.kind == "radius") {
            const std::vector<std::string> values = split(item.value, ' ', false);
            for (size_t i = 0; i < values.size(); i++) out += "  " + item.token + "-" + std::to_string(i + 1) + ": " + values[i] + "px;\n";
        } else if (item.kind == "shadow") {
            out += "  " + item.token + ": " + item.value + ";\n";
        }
    }
    return out + "}\n";
}

std::string design_md(const std::string& name, const std::vector<Proposal>& kept) {
    const auto section = [&](const std::vector<std::string>& kinds) {
        std::string out;
        for (const Proposal& item : kept) {
            if (!item.kept || std::find(kinds.begin(), kinds.end(), item.kind) == kinds.end()) continue;
            out += "- **" + item.name + "**" + (item.token.empty() || item.kind == "spacing" || item.kind == "radius" ? "" : " `" + item.token + "`") + " " +
                   (item.kind == "colour" ? item.value + " · " + item.detail : item.detail) + "\n";
        }
        return out.empty() ? std::string("- None yet.\n") : out;
    };
    std::string out = "# " + name + " design system\n\n";
    out += "## Purpose\n\nRead from this project's code by Mason and kept item by item. Use it for every frame in design/ and when building them into the app.\n\n";
    out += "## Colours\n\n" + section({"colour"}) + "\n";
    out += "## Type\n\n" + section({"type"}) + "\n";
    out += "## Spacing\n\n" + section({"spacing", "radius", "shadow"}) + "\n";
    out += "## Components\n\n" + section({"component", "logo"}) + "\n";
    out += "## Do and don't\n\n- Do use the variables in tokens.css for every colour, font, space and radius.\n- Don't add colours or fonts that are not listed here; ask first.\n";
    return out;
}

std::vector<std::string> write_system(const Workspace& workspace, Session& session, const std::vector<Proposal>& items, const std::string& name) {
    const std::string folder = folder_of(workspace.root());
    std::vector<Proposal> kept;
    for (const Proposal& item : items) {
        if (item.kept) kept.push_back(item);
    }
    struct Change {
        std::string path, after;
        std::optional<std::string> before = std::nullopt;
    };
    std::vector<Change> changes = {{folder + "/DESIGN.md", design_md(name, kept)}, {folder + "/tokens.css", tokens_css(kept)}};
    // Both are read before the first is written: both change, or none.
    for (Change& change : changes) {
        if (workspace.exists(change.path)) change.before = workspace.read(change.path);
    }
    std::vector<std::string> paths;
    for (const Change& change : changes) {
        workspace.write(change.path, change.after);
        record(session, change.path, change.before, change.after, false, "Made the " + name + " design system");
        paths.push_back(change.path);
    }
    note_change(session, "You kept " + std::to_string(kept.size()) + " of " + std::to_string(items.size()) + " items read from the project and wrote " + join(paths, " and "));
    // The proposal is done with: its folder goes (a fixed path inside the project's .mason/).
    std::error_code failure;
    fs::remove_all(workspace.resolve(kProposalFolder), failure);
    announce(workspace.root(), paths);
    return paths;
}

namespace {
void write_proposal_json(const fs::path& folder, const std::vector<Proposal>& items, const std::string& sources) {
    json list = json::array();
    for (const Proposal& item : items) {
        list.push_back({{"kind", item.kind}, {"name", item.name}, {"token", item.token}, {"value", item.value}, {"detail", item.detail}, {"kept", item.kept}});
    }
    write_file_atomic(folder / "proposal.json", json{{"sources", sources}, {"items", list}}.dump(2) + "\n");
}
}  // namespace

void save_proposal(const std::string& project, const std::vector<Proposal>& items, const std::string& name, const std::string& sources) {
    std::vector<Proposal> all = items;
    for (Proposal& item : all) item.kept = true;
    const fs::path folder = Workspace(project).resolve(kProposalFolder);
    std::error_code failure;
    fs::create_directories(folder, failure);
    write_file_atomic(folder / "DESIGN.md", design_md(name, all));
    write_file_atomic(folder / "tokens.css", tokens_css(all));
    write_proposal_json(folder, items, sources);
}

void persist_proposal(const std::string& project, const std::vector<Proposal>& items, const std::string& sources) {
    std::error_code failure;
    try {
        const fs::path folder = Workspace(project).resolve(kProposalFolder);
        if (fs::is_directory(folder, failure)) write_proposal_json(folder, items, sources);
    } catch (const std::exception&) {
    }
}

std::optional<std::pair<std::vector<Proposal>, std::string>> load_proposal(const std::string& project) {
    const fs::path folder = fs::path(project) / kProposalFolder;
    std::error_code failure;
    if (!fs::is_directory(folder, failure)) return std::nullopt;
    std::vector<Proposal> items;
    std::string sources;
    if (fs::is_regular_file(folder / "proposal.json", failure)) {
        const json data = outside_json(read_file(folder / "proposal.json"));
        if (data.is_object() && data.contains("items") && data["items"].is_array()) {
            sources = data.value("sources", "");
            for (const json& row : data["items"]) {
                if (!row.is_object()) continue;
                items.push_back({row.value("kind", ""), row.value("name", ""), row.value("token", ""), row.value("value", ""), row.value("detail", ""), row.value("kept", true)});
            }
        }
    }
    if (items.empty() && fs::is_regular_file(folder / "tokens.css", failure)) {
        // Only the files every platform writes: the tokens, each as an item, its kind read from its name.
        for (const Token& token : tokens_of(read_file(folder / "tokens.css"))) {
            const std::string name = to_lower(token.name);
            const std::string kind = starts_with(name, "--color") || token.kind == "color" ? "colour"
                                     : starts_with(name, "--font")                         ? "type"
                                     : starts_with(name, "--space")                        ? "spacing"
                                     : starts_with(name, "--radius")                       ? "radius"
                                     : starts_with(name, "--shadow")                       ? "shadow"
                                                                                           : "other";
            items.push_back({kind, title_of(token.name), token.name, trim(token.value), "", true});
        }
    }
    if (items.empty()) return std::nullopt;
    return std::make_pair(items, sources);
}

void seed_capture(DesignState& state, const fs::path& seed) {
    const json data = json::parse(read_file(seed), nullptr, false);
    if (!data.is_object()) throw Error("The capture seed " + seed.string() + " is not a JSON object.");
    const fs::path base = seed.parent_path();
    const auto text = [](const json& item, const char* key) { return item.contains(key) && item[key].is_string() ? item[key].get<std::string>() : std::string(); };
    const auto number = [](const json& item, const char* key) { return item.contains(key) && item[key].is_number() ? item[key].get<int>() : 0; };
    if (data.contains("checks") && data["checks"].is_object()) {
        for (const auto& [path, verdict] : data["checks"].items()) {
            state.wrote(path);
            if (!verdict.is_string() || verdict.get<std::string>().empty()) continue;  // written, not looked at: Not checked
            View seen;
            seen.path = path;
            state.looked(seen, verdict.get<std::string>());
        }
    }
    if (data.contains("comparison") && data["comparison"].is_object()) {
        const json& item = data["comparison"];
        Comparison shown;
        shown.frame = text(item, "frame");
        shown.page = text(item, "page");
        for (const auto& [field, key] : {std::pair<fs::path*, const char*>{&shown.frame_png, "frame_png"}, {&shown.built_png, "built_png"}, {&shown.difference_png, "difference_png"}}) {
            if (!text(item, key).empty()) *field = base / text(item, key);
        }
        shown.width = number(item, "width");
        shown.height = number(item, "height");
        if (item.contains("list") && item["list"].is_array()) {
            for (const json& row : item["list"]) {
                Difference difference;
                difference.selector = text(row, "selector");
                difference.text = text(row, "text");
                difference.kind = text(row, "kind");
                difference.detail = text(row, "detail");
                difference.region = {number(row, "x"), number(row, "y"), number(row, "width"), number(row, "height"), 0};
                shown.list.push_back(difference);
            }
        }
        state.set_comparison(shown);
    }
    if (data.contains("proposal") && data["proposal"].is_object()) {
        const json& item = data["proposal"];
        std::vector<Proposal> items;
        if (item.contains("items") && item["items"].is_array()) {
            for (const json& row : item["items"]) items.push_back({text(row, "kind"), text(row, "name"), text(row, "token"), text(row, "value"), text(row, "detail"), !row.contains("kept") || row["kept"] != false});
        }
        save_proposal(state.project(), items, fs::path(state.project()).filename().string());
        state.set_proposal(items, text(item, "sources"));
    }
}

std::vector<std::string> off_system(const std::string& frame_text, const std::vector<Token>& tokens) {
    // No design system: nothing is off it.
    if (tokens.empty()) return {};
    std::set<std::string> colours, families;
    for (const Token& token : tokens) {
        if (token.kind == "color") colours.insert(hex_colour(token.value));
        if (starts_with(token.name, "--font")) {
            for (const std::string& part : split(token.value, ',')) families.insert(to_lower(family_of(part)));
        }
    }
    std::vector<std::string> found;
    // Colours written as values (not inside var() fallbacks the tokens cover).
    static const rx::regex colour("#[0-9a-fA-F]{6}\\b|#[0-9a-fA-F]{3}\\b|rgba?\\([^)]*\\)");
    std::map<std::string, size_t> counts;
    std::vector<std::string> order;
    // Only styles count: style blocks and attributes, not text or the frame's meta.
    std::string styles;
    static const rx::regex blocks("<style[^>]*>([\\s\\S]*?)</style>|style\\s*=\\s*\"([^\"]*)\"|style\\s*=\\s*'([^']*)'|fill\\s*=\\s*\"([^\"]*)\"|stroke\\s*=\\s*\"([^\"]*)\"", rx::regex::icase);
    for (auto it = rx::sregex_iterator(frame_text.begin(), frame_text.end(), blocks); it != rx::sregex_iterator(); ++it) {
        for (int group = 1; group <= 5; group++) {
            if ((*it)[group].matched) styles += (*it)[group].str() + "\n";
        }
    }
    for (auto it = rx::sregex_iterator(styles.begin(), styles.end(), colour); it != rx::sregex_iterator(); ++it) {
        const std::string hex = hex_colour(it->str());
        // Default black text and transparent backgrounds are not choices (the same rule on every platform).
        if (hex == "transparent" || hex == "#000000" || colours.count(hex)) continue;
        if (!counts.count(hex)) order.push_back(hex);
        counts[hex]++;
    }
    for (const std::string& hex : order) found.push_back(hex + " (" + plural(counts[hex], "element", "elements") + ")");
    static const rx::regex family_rule("font-family\\s*:\\s*([^;}\"\\n]+)", rx::regex::icase);
    std::set<std::string> said;
    for (auto it = rx::sregex_iterator(styles.begin(), styles.end(), family_rule); it != rx::sregex_iterator(); ++it) {
        const std::string value = trim((*it)[1].str());
        if (starts_with(value, "var(")) continue;
        const std::string family = family_of(value);
        if (generic_family(family) || families.count(to_lower(family)) || !said.insert(to_lower(family)).second) continue;
        found.push_back("font " + family);
    }
    return found;
}

std::string off_system_line(const std::vector<std::string>& found) { return found.empty() ? "" : "Off-system: " + join(found, ", "); }

// ---- §5 versions -------------------------------------------------------------------------------------------------

std::string versions_folder(const std::string& frame) { return ".mason/design-versions/" + replace_all(frame, "/", "__"); }

namespace {
/// Where a frame's versions are, or one of the files there. A link that came with the project must not lead Mason out of it.
fs::path versions_path(const std::string& project, const std::string& frame, const std::string& file = "") {
    return Workspace(project).resolve(versions_folder(frame) + (file.empty() ? "" : "/" + file));
}

/// A name save_version gives. The list lies in the project, and what else it names is not Mason's to open or to delete.
bool version_name(const std::string& file) {
    static const rx::regex form("[0-9]{8}-[0-9]{6}-[0-9]{3}-(you|mason)\\.(html|svg)");
    return rx::regex_match(file, form);
}

json own_versions(const json& saved) {
    json own = json::array();
    for (const json& item : saved_file::list(saved)) {
        if (item.is_object() && item.contains("file") && item["file"].is_string() && version_name(item["file"].get<std::string>())) own.push_back(item);
    }
    return own;
}

/// None when the folder leads out of the project, or when there is no project any more.
json read_index(const std::string& project, const std::string& frame) {
    try {
        return saved_file::read_or_nothing(versions_path(project, frame, "index.json"), own_versions);
    } catch (const std::exception&) {
        return json::array();
    }
}

std::string iso_utc(const timeval& now) {
    std::tm utc{};
    const std::time_t seconds = now.tv_sec;
    gmtime_r(&seconds, &utc);
    char text[40];
    std::snprintf(text, sizeof text, "%04d-%02d-%02dT%02d:%02d:%02d.%03dZ", utc.tm_year + 1900, utc.tm_mon + 1, utc.tm_mday, utc.tm_hour, utc.tm_min, utc.tm_sec, static_cast<int>(now.tv_usec / 1000));
    return text;
}

std::string stamp_utc(const timeval& now) {
    std::tm utc{};
    const std::time_t seconds = now.tv_sec;
    gmtime_r(&seconds, &utc);
    char text[40];
    std::snprintf(text, sizeof text, "%04d%02d%02d-%02d%02d%02d-%03d", utc.tm_year + 1900, utc.tm_mon + 1, utc.tm_mday, utc.tm_hour, utc.tm_min, utc.tm_sec, static_cast<int>(now.tv_usec / 1000));
    return text;
}

std::time_t parse_iso(const std::string& at) {
    std::tm utc{};
    if (std::sscanf(at.c_str(), "%d-%d-%dT%d:%d:%d", &utc.tm_year, &utc.tm_mon, &utc.tm_mday, &utc.tm_hour, &utc.tm_min, &utc.tm_sec) < 6) return 0;
    utc.tm_year -= 1900;
    utc.tm_mon -= 1;
    return timegm(&utc);
}
}  // namespace

std::string save_version(const std::string& project, const std::string& frame, const std::string& content, const std::string& who, const std::string& request) {
    try {
        const fs::path folder = versions_path(project, frame);
        const fs::path list = versions_path(project, frame, "index.json");
        json index = saved_file::read_or_put_aside(list, own_versions);
        // The newest version already holds this: nothing new to keep.
        if (!index.empty()) {
            try {
                if (read_file(folder / index.back().value("file", "")) == content) return "";
            } catch (const std::exception&) {
            }
        }
        std::error_code failure;
        fs::create_directories(folder, failure);
        timeval now{};
        gettimeofday(&now, nullptr);
        const std::string extension = lower_extension(frame) == ".svg" ? ".svg" : ".html";
        const std::string by = who == "you" ? "you" : "mason";
        std::string file = stamp_utc(now) + "-" + by + extension;
        // Two saves in the same millisecond: the next millisecond.
        for (int bump = 0; fs::exists(folder / file, failure) && bump < 1000; bump++) {
            now.tv_usec += 1000;
            if (now.tv_usec >= 1000000) { now.tv_usec -= 1000000; now.tv_sec++; }
            file = stamp_utc(now) + "-" + by + extension;
        }
        write_file_atomic(folder / file, content);
        index.push_back({{"file", file}, {"at", iso_utc(now)}, {"who", by}, {"request", request}, {"name", nullptr}});
        // Keep the 50 newest; named versions are never pruned.
        size_t unnamed = 0;
        for (const json& item : index) {
            if (item.is_object() && !(item.contains("name") && item["name"].is_string())) unnamed++;
        }
        json kept = json::array();
        for (const json& item : index) {
            const bool named = item.is_object() && item.contains("name") && item["name"].is_string();
            if (!named && unnamed > kVersionsKept) {
                unnamed--;
                fs::remove(folder / item.value("file", ""), failure);
                continue;
            }
            kept.push_back(item);
        }
        write_file_atomic(list, kept.dump(2));
        return file;
    } catch (const std::exception&) {
        return "";
    }
}

std::vector<Version> versions(const std::string& project, const std::string& frame) {
    std::vector<Version> out;
    for (const json& item : read_index(project, frame)) {
        Version version;
        version.file = item.value("file", "");
        version.at = item.value("at", "");
        version.who = item.value("who", "mason");
        version.request = item.contains("request") && item["request"].is_string() ? item["request"].get<std::string>() : "";
        if (item.contains("name") && item["name"].is_string()) version.name = item["name"].get<std::string>();
        out.push_back(version);
    }
    std::reverse(out.begin(), out.end());
    return out;
}

std::string version_text(const std::string& project, const std::string& frame, const std::string& file) {
    if (!version_name(file)) throw Error("No such version.");
    return read_file(versions_path(project, frame, file));
}

void name_version(const std::string& project, const std::string& frame, const std::string& file, const std::string& name) {
    json index = read_index(project, frame);
    bool found = false;
    for (json& item : index) {
        if (!item.is_object() || item.value("file", "") != file) continue;
        if (trim(name).empty()) item["name"] = nullptr;
        else item["name"] = trim(name);
        found = true;
    }
    if (!found) throw Error("No such version.");
    write_file_atomic(versions_path(project, frame, "index.json"), index.dump(2));
}

void restore_version(const Workspace& workspace, Session& session, const std::string& frame, const std::string& file) {
    const std::string text = version_text(workspace.root(), frame, file);
    const std::optional<std::string> before = workspace.exists(frame) ? std::optional<std::string>(workspace.read(frame)) : std::nullopt;
    std::string when;
    for (const Version& version : versions(workspace.root(), frame)) {
        if (version.file == file) when = clock_time(parse_iso(version.at));
    }
    workspace.write(frame, text);
    record(session, frame, before, text, false, "Restored " + frame);
    note_change(session, "You restored " + frame_name(frame) + " to the version from " + when);
    save_version(workspace.root(), frame, text, "you", "Restored the version from " + when);
    announce(workspace.root(), {frame});
}

std::string version_title(const Version& version) {
    const std::string who = version.who == "you" ? "You" : "Mason";
    return who + " · " + clock_time(parse_iso(version.at)) + (trim(version.request).empty() ? "" : " · " + version.request);
}

std::string history_line(size_t count) { return "History · newest first · " + plural(count, "version", "versions"); }

// ---- §6 a guided start ------------------------------------------------------------------------------------------

const std::vector<std::pair<std::string, std::string>>& start_whats() {
    static const std::vector<std::pair<std::string, std::string>> list = {
        {"page", "A page"}, {"app", "An app screen"}, {"slides", "Slides"}, {"logo", "A logo or icon"}, {"other", "Something else"}};
    return list;
}

std::string start_request(const StartChoices& choices, const std::string& describe) {
    static const std::map<std::string, std::string> what = {{"page", "a page"}, {"app", "an app screen"}, {"slides", "slides"}, {"logo", "a logo or icon"}, {"other", "something"}};
    const auto found = what.find(choices.what);
    const std::string said = trim(describe);
    std::string out = "Design " + (found == what.end() ? std::string("something") : found->second) + (said.empty() ? "." : ": " + said);
    out += "\nLook: " + std::string(choices.look == "sketch" ? "Sketch (a rough wireframe in greys)." : "Finished.");
    out += "\nDesign system: " + (choices.system.empty() ? std::string("none yet.") : (choices.system_name.empty() ? choices.system : choices.system_name) + " (" + choices.system + "/).");
    if (!choices.references.empty()) out += "\nReferences: " + join(choices.references, ", ") + ".";
    return out;
}

std::vector<std::string> start_prompt(const std::string& question, const std::vector<std::string>& systems) {
    if (question == "what") {
        std::string line = "What:";
        int n = 0;
        for (const auto& [key, words] : start_whats()) {
            n++;
            line += (n > 1 ? " · " : " ") + std::to_string(n) + " " + words;
        }
        return {line};
    }
    if (question == "look") return {"Look: 1 Sketch · 2 Finished"};
    if (question == "system") {
        if (systems.empty()) return {"Design system: None yet · Make one first with /design system"};
        std::string line = "Design system:";
        int n = 0;
        for (const std::string& system : systems) {
            n++;
            line += (n > 1 ? " · " : " ") + std::to_string(n) + " " + system;
        }
        line += " · " + std::to_string(n + 1) + " None yet";
        return {line};
    }
    return {"Describe it: " + std::string(kDescribePlaceholder)};
}

// ---- §7 draw -----------------------------------------------------------------------------------------------------

namespace {
struct Box {
    double left = 0, top = 0, right = 0, bottom = 0;
    double area() const { return std::max(0.0, right - left) * std::max(0.0, bottom - top); }
};
Box box_of(const std::vector<std::pair<double, double>>& points) {
    Box box{1e9, 1e9, -1e9, -1e9};
    for (const auto& [x, y] : points) {
        box.left = std::min(box.left, x);
        box.top = std::min(box.top, y);
        box.right = std::max(box.right, x);
        box.bottom = std::max(box.bottom, y);
    }
    return box;
}
std::string named(const Element& element) { return element.selector.empty() ? "an element" : element.selector; }
/// The element a point is on: the smallest one holding it.
const Element* at_point(const std::vector<Element>& elements, double x, double y) {
    const Element* best = nullptr;
    for (const Element& element : elements) {
        if (x < element.x || y < element.y || x >= element.x + element.width || y >= element.y + element.height) continue;
        if (!best || element.width * element.height < best->width * best->height) best = &element;
    }
    return best;
}
/// The element a mark goes around: the largest one mostly inside it (an element with words first).
const Element* enclosed(const std::vector<Element>& elements, const Box& box) {
    const Element* best = nullptr;
    for (const Element& element : elements) {
        const double w = std::min<double>(box.right, element.x + element.width) - std::max<double>(box.left, element.x);
        const double h = std::min<double>(box.bottom, element.y + element.height) - std::max<double>(box.top, element.y);
        const double inside = w > 0 && h > 0 ? w * h : 0;
        const double area = std::max(1, element.width * element.height);
        if (inside < 0.7 * area) continue;
        if (area > box.area() * 1.2) continue;
        if (!best || (element.text.empty() == best->text.empty() ? area > best->width * best->height : !element.text.empty())) best = &element;
    }
    if (!best) best = at_point(elements, (box.left + box.right) / 2, (box.top + box.bottom) / 2);
    return best;
}
}  // namespace

std::string describe_marks(const std::vector<Mark>& marks, const std::vector<Element>& elements) {
    std::vector<std::string> said;
    for (const Mark& mark : marks) {
        if (mark.points.empty()) continue;
        const Box box = box_of(mark.points);
        if (mark.kind == "arrow") {
            const Element* from = at_point(elements, mark.points.front().first, mark.points.front().second);
            const Element* to = at_point(elements, mark.points.back().first, mark.points.back().second);
            if (from && to && from != to) said.push_back("arrow from " + named(*from) + " to " + named(*to));
            else if (to) said.push_back("arrow pointing at " + named(*to));
            else said.push_back("arrow to " + std::to_string(static_cast<int>(mark.points.back().first)) + "," + std::to_string(static_cast<int>(mark.points.back().second)));
            continue;
        }
        if (mark.kind == "box") {
            const Element* inside = enclosed(elements, box);
            said.push_back(inside ? "box around " + named(*inside) : "box at " + std::to_string(static_cast<int>(box.left)) + "," + std::to_string(static_cast<int>(box.top)));
            continue;
        }
        // A pen stroke that comes back near where it began goes around something; otherwise it marks what it crosses.
        const double gap = std::hypot(mark.points.front().first - mark.points.back().first, mark.points.front().second - mark.points.back().second);
        const double size = std::hypot(box.right - box.left, box.bottom - box.top);
        if (mark.points.size() > 4 && size > 0 && gap < size * 0.35) {
            const Element* inside = enclosed(elements, box);
            said.push_back(inside ? "circle around " + named(*inside) : "circle at " + std::to_string(static_cast<int>(box.left)) + "," + std::to_string(static_cast<int>(box.top)));
        } else {
            const Element* under = at_point(elements, (box.left + box.right) / 2, (box.top + box.bottom) / 2);
            said.push_back(under ? "line over " + named(*under) : "line at " + std::to_string(static_cast<int>(box.left)) + "," + std::to_string(static_cast<int>(box.top)));
        }
    }
    return join(said, "; ");
}

std::string drawing_chip(const std::string& frame) { return "Drawing · " + frame_name(frame) + " ×"; }

Picture with_marks(const Picture& frame, const std::vector<Mark>& marks, double scale, uint32_t ink) {
    Picture out = frame;
    const auto dot = [&](int cx, int cy) {
        for (int dy = -2; dy <= 2; dy++) {
            for (int dx = -2; dx <= 2; dx++) {
                const int x = cx + dx, y = cy + dy;
                if (x < 0 || y < 0 || x >= out.width || y >= out.height || dx * dx + dy * dy > 5) continue;
                const size_t at = (static_cast<size_t>(y) * static_cast<size_t>(out.width) + static_cast<size_t>(x)) * 4;
                out.rgba[at] = static_cast<char>((ink >> 16) & 0xff);
                out.rgba[at + 1] = static_cast<char>((ink >> 8) & 0xff);
                out.rgba[at + 2] = static_cast<char>(ink & 0xff);
                out.rgba[at + 3] = static_cast<char>(255);
            }
        }
    };
    const auto line = [&](double x0, double y0, double x1, double y1) {
        const double length = std::max(1.0, std::hypot(x1 - x0, y1 - y0));
        for (double t = 0; t <= length; t += 1) dot(static_cast<int>(x0 + (x1 - x0) * t / length), static_cast<int>(y0 + (y1 - y0) * t / length));
    };
    for (const Mark& mark : marks) {
        std::vector<std::pair<double, double>> points;
        for (const auto& [x, y] : mark.points) points.emplace_back(x * scale, y * scale);
        if (points.empty()) continue;
        if (mark.kind == "box") {
            const Box box = box_of(points);
            line(box.left, box.top, box.right, box.top);
            line(box.right, box.top, box.right, box.bottom);
            line(box.right, box.bottom, box.left, box.bottom);
            line(box.left, box.bottom, box.left, box.top);
            continue;
        }
        for (size_t i = 1; i < points.size(); i++) line(points[i - 1].first, points[i - 1].second, points[i].first, points[i].second);
        if (mark.kind == "arrow" && points.size() >= 2) {
            const auto& tip = points.back();
            const auto& tail = points[points.size() - 2];
            const double angle = std::atan2(tip.second - tail.second, tip.first - tail.first);
            for (const double turn : {2.6, -2.6}) line(tip.first, tip.second, tip.first + 14 * std::cos(angle + turn), tip.second + 14 * std::sin(angle + turn));
        }
    }
    return out;
}

// ---- §8 links and Play -------------------------------------------------------------------------------------------

Presentation present(std::vector<Link> routes, std::map<std::string, FrameCheck> checks,
                     const std::map<std::string, std::string>& drawing, bool running, const Activity* step) {
    std::erase_if(routes, [&](const Link& link) {
        return drawing.count(link.from) || drawing.count(link.to) || (link.missing && (running || !drawing.empty()));
    });
    for (auto& [path, check] : checks) {
        if (!check.missing_links.empty()) {
            check.missing_links.clear();
            for (const auto& link : routes)
                if (link.from == path && link.missing) check.missing_links.push_back(missing_link_line(frame_name(link.to)));
        }
        if (drawing.count(path)) check.activity = check.issues().empty() ? "Updating…" : "Fixing…";
    }
    if (running && step && step->state == "running") {
        if (step->tool == "view_design") checks[step->subject].activity = "Checking…";
        else if ((step->tool == "edit_file" || step->tool == "write_file") && checks.count(step->subject)) {
            auto& check = checks.at(step->subject);
            check.activity = check.issues().empty() ? "Updating…" : "Fixing…";
        }
    }
    return {std::move(routes), std::move(checks)};
}

std::vector<Link> links(const Snapshot& snapshot, const std::string& project) {
    std::vector<Link> out;
    static const rx::regex anchor("<a\\b[^>]*\\bhref\\s*=\\s*(?:\"([^\"']*)\"|'([^\"']*)')[^>]*>([\\s\\S]*?)</a>", rx::regex::icase);
    // Link to… on an element that is not a link: onclick="location.href='shop.html'".
    static const rx::regex clicked("<([a-zA-Z][a-zA-Z0-9-]*)\\b[^>]*\\bonclick\\s*=\\s*\"location\\.href\\s*=\\s*'([^']*)'\"[^>]*>([^<]*)", rx::regex::icase);
    static const rx::regex tags("<[^>]*>");
    for (const Frame& frame : snapshot.frames) {
        if (frame.kind == "svg" || !frame.variant_of.empty()) continue;
        std::string text;
        try {
            text = read_file(fs::path(project) / frame.path);
        } catch (const std::exception&) {
            continue;
        }
        const std::string folder = fs::path(frame.path).parent_path().generic_string();
        std::vector<std::pair<std::string, std::string>> found;  // href, words
        for (auto it = rx::sregex_iterator(text.begin(), text.end(), anchor); it != rx::sregex_iterator(); ++it) found.emplace_back((*it)[1].str() + (*it)[2].str(), (*it)[3].str());
        for (auto it = rx::sregex_iterator(text.begin(), text.end(), clicked); it != rx::sregex_iterator(); ++it) found.emplace_back((*it)[2].str(), (*it)[3].str());
        for (const auto& [raw_href, words] : found) {
            std::string href = trim(raw_href);
            href = href.substr(0, href.find_first_of("?#"));
            const std::string low = to_lower(href);
            if (href.empty() || starts_with(low, "http:") || starts_with(low, "https:") || starts_with(low, "mailto:") || starts_with(low, "javascript:") || starts_with(low, "//")) continue;
            const std::string kind = lower_extension(href);
            if (kind != ".html" && kind != ".htm" && kind != ".svg") continue;
            const std::string target = (starts_with(href, "/") ? fs::path(snapshot.folder) / href.substr(1) : fs::path(folder) / href).lexically_normal().generic_string();
            if (!starts_with(target, snapshot.folder + "/") || target == frame.path) continue;
            Link link;
            link.from = frame.path;
            link.to = target;
            link.label = trim(rx::regex_replace(words, tags, ""));
            link.label = trim(replace_all(replace_all(link.label, "\n", " "), "  ", " "));
            link.missing = snapshot.find(target) == nullptr;
            if (std::none_of(out.begin(), out.end(), [&](const Link& seen) { return seen.from == link.from && seen.to == link.to; })) out.push_back(link);
        }
    }
    return out;
}

std::string missing_link_line(const std::string& target) { return "Link to " + target + ": no such frame"; }

std::string start_frame(const Snapshot& snapshot) {
    for (const char* name : {"home.html", "index.html"}) {
        if (const Frame* frame = snapshot.find(name); frame && frame->variant_of.empty()) return frame->path;
    }
    for (const Frame& frame : snapshot.frames) {
        if (frame.variant_of.empty() && frame.kind != "slide") return frame.path;
    }
    return snapshot.frames.empty() ? "" : snapshot.frames.front().path;
}

std::string play_trail(const std::vector<std::string>& visited) {
    std::vector<std::string> names;
    for (const std::string& path : visited) names.push_back(fs::path(path).stem().string());
    return join(names, " → ");
}

}  // namespace mason::design
