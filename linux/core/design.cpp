#include "design.hpp"

#include "browser.hpp"
#include "computer.hpp"
#include "design_board.hpp"
#include "numbers.hpp"
#include "programs.hpp"
#include "rx.hpp"
#include "saved_file.hpp"
#include "transfer.hpp"
#include "web.hpp"

#include <algorithm>
#include <charconv>
#include <cmath>
#include <cerrno>
#include <cstring>
#include <fcntl.h>
#include <fstream>
#include <poll.h>
#include <set>
#include <sys/inotify.h>
#include <sys/wait.h>
#include <unistd.h>

namespace mason::design {

namespace {

std::string lower_extension(const std::string& path) { return to_lower(fs::path(path).extension().string()); }

std::string normal_project(const std::string& project) {
    std::error_code failure;
    const fs::path canonical = fs::weakly_canonical(fs::path(project), failure);
    return failure ? project : canonical.string();
}

std::string plural(size_t n, const char* one, const char* many) { return std::to_string(n) + " " + (n == 1 ? one : many); }

/// A number in CSS text, or nothing.
std::optional<double> number_in(const std::string& text) {
    static const rx::regex pattern("^\\s*(-?[0-9]*\\.?[0-9]+)");
    rx::smatch match;
    if (!rx::regex_search(text, match, pattern)) return std::nullopt;
    return decimal_number(match[1].str());
}

std::string without_comments(const std::string& css) {
    std::string out;
    for (size_t i = 0; i < css.size(); i++) {
        if (css.compare(i, 2, "/*") == 0) {
            const size_t end = css.find("*/", i + 2);
            if (end == std::string::npos) break;
            i = end + 1;
            continue;
        }
        out += css[i];
    }
    return out;
}

std::string mime_of(const std::string& path) {
    const std::string kind = lower_extension(path);
    static const std::map<std::string, std::string> known = {
        {".png", "image/png"},   {".jpg", "image/jpeg"}, {".jpeg", "image/jpeg"}, {".gif", "image/gif"},   {".webp", "image/webp"},     {".svg", "image/svg+xml"},
        {".woff2", "font/woff2"}, {".woff", "font/woff"}, {".ttf", "font/ttf"},     {".otf", "font/otf"},    {".ico", "image/x-icon"},    {".avif", "image/avif"},
        {".css", "text/css"},    {".js", "text/javascript"}, {".mp4", "video/mp4"}, {".webm", "video/webm"},
    };
    const auto found = known.find(kind);
    return found == known.end() ? "application/octet-stream" : found->second;
}

bool external(const std::string& reference) {
    const std::string low = to_lower(trim(reference));
    return starts_with(low, "http:") || starts_with(low, "https:") || starts_with(low, "//") || starts_with(low, "data:") || starts_with(low, "blob:") || starts_with(low, "#") ||
           starts_with(low, "mailto:") || starts_with(low, "javascript:") || low.empty();
}

/// A reference from a file in `from_folder` (project-relative), as a project path, or empty when it leaves the project.
std::string resolve_reference(const std::string& from_folder, const std::string& reference) {
    std::string clean = reference.substr(0, reference.find_first_of("?#"));
    fs::path joined = starts_with(clean, "/") ? fs::path(clean.substr(1)) : fs::path(from_folder) / clean;
    joined = joined.lexically_normal();
    const std::string text = joined.generic_string();
    if (text.empty() || starts_with(text, "..")) return "";
    return text;
}

std::string data_address(const Workspace& workspace, const std::string& path) {
    std::optional<std::string> data;
    try {
        data = workspace.data(path);
    } catch (const std::exception&) {
    }
    if (!data) return "";
    return "data:" + mime_of(path) + ";base64," + computer::base64(*data);
}

/// Replaces every match of `pattern` in `text` with what `replace` makes of it.
std::string replace_matches(const std::string& text, const rx::regex& pattern, const std::function<std::string(const rx::smatch&)>& replace) {
    std::string out;
    auto begin = text.cbegin();
    rx::smatch match;
    while (rx::regex_search(begin, text.cend(), match, pattern)) {
        out.append(begin, match[0].first);
        out += replace(match);
        begin = match[0].second;
    }
    out.append(begin, text.cend());
    return out;
}

std::string inline_urls(const Workspace& workspace, const std::string& folder, const std::string& css) {
    static const rx::regex url("url\\(\\s*(?:\"([^\"')]+)\"|'([^\"')]+)'|([^\"')]+))\\s*\\)", rx::regex::icase);
    return replace_matches(css, url, [&](const rx::smatch& match) {
        const std::string reference = match[1].str() + match[2].str() + match[3].str();
        if (external(reference)) return match[0].str();
        const std::string path = resolve_reference(folder, reference);
        const std::string data = path.empty() ? "" : data_address(workspace, path);
        return data.empty() ? match[0].str() : "url(\"" + data + "\")";
    });
}

std::string attribute(const std::string& tag, const std::string& name) {
    const rx::regex pattern("\\b" + name + "\\s*=\\s*(?:\"(.*?)\"|'(.*?)')", rx::regex::icase);
    rx::smatch match;
    if (rx::regex_search(tag, match, pattern)) return match[1].str() + match[2].str();
    return "";
}

}  // namespace

// ---- frames -----------------------------------------------------------------------------------------------------

std::string Frame::name() const {
    const size_t slash = path.find('/');
    return slash == std::string::npos ? path : path.substr(slash + 1);
}

std::string Frame::stem() const {
    std::string name = this->name();
    const size_t dot = name.rfind('.');
    if (dot != std::string::npos) name = name.substr(0, dot);
    return replace_all(name, "/", "-");
}

std::string System::tokens_path() const { return tokens_file.empty() ? folder + "/tokens.css" : tokens_file; }

const Frame* Snapshot::find(const std::string& path_or_name) const {
    for (const Frame& frame : frames) {
        if (frame.path == path_or_name || frame.name() == path_or_name || frame.stem() == path_or_name) return &frame;
    }
    return nullptr;
}

std::vector<Frame> Snapshot::deck(const std::string& folder_path) const {
    std::vector<Frame> found;
    for (const Frame& frame : frames) {
        if (!frame.deck.empty() && frame.deck == folder_path) found.push_back(frame);
    }
    return found;
}

const std::vector<Preset>& presets() {
    static const std::vector<Preset> list = {{"Desktop", 1440, 900}, {"Tablet", 834, 1194}, {"Phone", 390, 844}, {"Slide", 1920, 1080}};
    return list;
}

std::optional<std::pair<int, int>> parse_size(const std::string& text) {
    static const rx::regex pattern("^\\s*([0-9]{1,5})\\s*(?:x|X|×|\\*)\\s*([0-9]{1,5})\\s*$");
    rx::smatch match;
    if (!rx::regex_match(text, match, pattern)) return std::nullopt;
    const int width = std::stoi(match[1].str()), height = std::stoi(match[2].str());
    if (width < 1 || height < 1) return std::nullopt;
    return std::make_pair(width, height);
}

std::pair<int, int> frame_size(const std::string& text, bool svg, bool slide) {
    static const rx::regex meta("<meta\\b[^>]*name\\s*=\\s*[\"']mason:frame[\"'][^>]*>", rx::regex::icase);
    rx::smatch match;
    if (rx::regex_search(text, match, meta)) {
        if (const auto size = parse_size(attribute(match[0].str(), "content"))) return *size;
    }
    if (svg) {
        static const rx::regex tag("<svg\\b[^>]*>", rx::regex::icase);
        if (rx::regex_search(text, match, tag)) {
            const std::string opening = match[0].str();
            const std::vector<std::string> box = split(replace_all(attribute(opening, "viewBox"), ",", " "), ' ', false);
            if (box.size() == 4) {
                const auto w = number_in(box[2]), h = number_in(box[3]);
                if (w && h && *w > 0 && *h > 0) return {static_cast<int>(std::lround(*w)), static_cast<int>(std::lround(*h))};
            }
            const auto w = number_in(attribute(opening, "width")), h = number_in(attribute(opening, "height"));
            if (w && h && *w > 0 && *h > 0) return {static_cast<int>(std::lround(*w)), static_cast<int>(std::lround(*h))};
        }
    }
    if (slide) return {1920, 1080};
    return {1440, 900};
}

std::string declared_kind(const std::string& text) {
    const std::string low = to_lower(text);
    for (size_t at = low.find("<meta"); at != std::string::npos; at = low.find("<meta", at + 5)) {
        const size_t end = text.find('>', at);
        if (end == std::string::npos) return "";
        const std::string tag = text.substr(at, end - at + 1);
        if (to_lower(attribute(tag, "name")) != "mason:kind") continue;
        std::string value;
        for (const std::string& word : split(replace_all(replace_all(web::decode_entities(attribute(tag, "content")), "\n", " "), "\t", " "), ' ', false)) value += (value.empty() ? "" : " ") + word;
        return trim(utf8_prefix(value, 24));
    }
    return "";
}

std::string token_kind(const std::string& raw) {
    const std::string value = to_lower(trim(raw));
    static const rx::regex hex("^#([0-9a-f]{3,4}|[0-9a-f]{6}|[0-9a-f]{8})$");
    static const rx::regex color("^(rgba?|hsla?|hwb|lab|lch|oklab|oklch|color|color-mix)\\(");
    static const rx::regex length("^-?[0-9]*\\.?[0-9]+(px|rem|em|%|vw|vh|vmin|vmax|pt|ch|ex)$");
    static const rx::regex plain("^-?[0-9]*\\.?[0-9]+$");
    if (rx::regex_match(value, hex) || rx::regex_search(value, color)) return "color";
    if (rx::regex_match(value, length)) return "length";
    if (rx::regex_match(value, plain)) return "number";
    return "other";
}

std::vector<Token> tokens_of(const std::string& css) {
    static const rx::regex declaration("(--[A-Za-z0-9_-]+)\\s*:\\s*([^;}]+)");
    std::vector<Token> found;
    std::set<std::string> seen;
    const std::string text = without_comments(css);
    for (auto it = rx::sregex_iterator(text.begin(), text.end(), declaration); it != rx::sregex_iterator(); ++it) {
        const std::string name = (*it)[1].str(), value = trim((*it)[2].str());
        if (!seen.insert(name).second) continue;
        found.push_back({name, value, token_kind(value)});
    }
    return found;
}

std::vector<Knob> frame_knobs(const std::string& text) {
    static const rx::regex declaration("(--[A-Za-z0-9_-]+)\\s*:\\s*([^;}]+);\\s*/\\*\\s*knob:\\s*([^,*]+?)\\s*(?:,\\s*(-?[0-9]*\\.?[0-9]+)\\s*(?:–|—|-|to)\\s*(-?[0-9]*\\.?[0-9]+)[a-z%]*\\s*)?\\*/");
    std::vector<Knob> found;
    std::set<std::string> seen;
    for (auto it = rx::sregex_iterator(text.begin(), text.end(), declaration); it != rx::sregex_iterator(); ++it) {
        const std::string variable = (*it)[1].str();
        if (!seen.insert(variable).second) continue;
        Knob knob;
        knob.variable = variable;
        knob.value = trim((*it)[2].str());
        knob.label = trim((*it)[3].str());
        knob.kind = token_kind(knob.value);
        knob.source = "frame";
        if ((*it)[4].matched && (*it)[5].matched) {
            knob.min = decimal_number((*it)[4].str()).value_or(0);
            knob.max = decimal_number((*it)[5].str()).value_or(0);
        } else if (const auto value = number_in(knob.value); value && knob.kind != "color") {
            knob.min = 0;
            knob.max = std::max(*value * 2, *value + 48);
        }
        found.push_back(knob);
    }
    return found;
}

std::optional<std::pair<double, std::string>> knob_number(const std::string& value) {
    static const rx::regex pattern("^\\s*(-?[0-9]*\\.?[0-9]+)([a-z%]*)\\s*$");
    rx::smatch match;
    if (!rx::regex_match(value, match, pattern)) return std::nullopt;
    const auto number = decimal_number(match[1].str());
    return number ? std::optional(std::pair(*number, match[2].str())) : std::nullopt;
}

std::string knob_text(double number, const std::string& unit) { return decimal_text(number, 3) + unit; }

std::string system_name(const std::string& design_md, const std::string& folder_name) {
    for (const std::string& line : split(design_md, '\n')) {
        const std::string trimmed = trim(line);
        if (!starts_with(trimmed, "# ")) continue;
        std::string name = trim(trimmed.substr(2));
        static const rx::regex repeated("\\s*(?:-|–|—|:|·)?\\s*design system\\s*$", rx::regex::icase);
        name = trim(rx::regex_replace(name, repeated, ""));
        static const rx::regex leading("^design system\\s*(?:-|–|—|:|·)?\\s*", rx::regex::icase);
        name = trim(rx::regex_replace(name, leading, ""));
        if (!name.empty()) return name;
        break;
    }
    return folder_name;
}

std::string folder_of(const std::string& project) {
    std::error_code failure;
    if (fs::is_directory(fs::path(project) / "design", failure)) return "design";
    if (fs::is_directory(fs::path(project) / "designs", failure)) return "designs";
    return "design";
}

bool in_design(const std::string& path) { return starts_with(path, "design/") || starts_with(path, "designs/"); }

bool is_frame_path(const std::string& path, const std::string& folder) {
    if (!starts_with(path, folder + "/")) return false;
    const std::string kind = lower_extension(path);
    if (kind != ".html" && kind != ".htm" && kind != ".svg") return false;
    const std::vector<std::string> parts = split(path.substr(folder.size() + 1), '/', false);
    if (parts.empty()) return false;
    for (size_t i = 0; i + 1 < parts.size(); i++) {
        if (starts_with(parts[i], ".")) return false;
    }
    if (parts.size() > 1) {
        const std::string first = to_lower(parts[0]);
        if (first == "old" || first == "assets" || starts_with(first, "ds")) return false;
    }
    return !starts_with(parts.back(), ".");
}

Snapshot read(const std::string& project, const std::string& chosen) {
    Snapshot snapshot;
    snapshot.folder = folder_of(project);
    const fs::path root = fs::path(project) / snapshot.folder;
    std::error_code failure;
    snapshot.exists = fs::is_directory(root, failure);
    if (!snapshot.exists) return snapshot;
    std::vector<std::string> paths;
    for (auto it = fs::recursive_directory_iterator(root, fs::directory_options::skip_permission_denied, failure); !failure && it != fs::recursive_directory_iterator(); it.increment(failure)) {
        if (it.depth() > 6) {
            it.disable_recursion_pending();
            continue;
        }
        if (!it->is_regular_file(failure)) continue;
        const std::string relative = snapshot.folder + "/" + fs::relative(it->path(), root, failure).generic_string();
        if (is_frame_path(relative, snapshot.folder)) paths.push_back(relative);
    }
    std::sort(paths.begin(), paths.end());
    static const rx::regex variant("^(.*)\\.v([0-9]+)\\.(html?|svg)$", rx::regex::icase);
    for (const std::string& path : paths) {
        Frame frame;
        frame.path = path;
        const bool svg = lower_extension(path) == ".svg";
        const std::string inner = path.substr(snapshot.folder.size() + 1);
        const size_t slash = inner.rfind('/');
        if (svg) frame.kind = "svg";
        else if (slash != std::string::npos) {
            frame.kind = "slide";
            frame.deck = snapshot.folder + "/" + inner.substr(0, slash);
        }
        std::string text;
        try {
            std::ifstream file(fs::path(project) / path, std::ios::binary);
            text.resize(64 * 1024);
            file.read(text.data(), static_cast<std::streamsize>(text.size()));
            text.resize(static_cast<size_t>(file.gcount()));
        } catch (const std::exception&) {
        }
        std::tie(frame.width, frame.height) = frame_size(text, svg, frame.kind == "slide");
        if (!svg) frame.declared = declared_kind(text);
        rx::smatch match;
        if (rx::regex_match(path, match, variant)) frame.variant_of = match[1].str() + "." + match[3].str();
        snapshot.frames.push_back(frame);
    }
    // Design systems: the folder's own DESIGN.md / tokens.css, and any folder under it with a DESIGN.md.
    std::vector<System> systems;
    {
        System top;
        top.folder = snapshot.folder;
        top.has_doc = fs::exists(root / "DESIGN.md", failure);
        top.has_tokens = fs::exists(root / "tokens.css", failure);
        if (top.has_tokens) top.tokens_file = snapshot.folder + "/tokens.css";
        else {
            // A doop export keeps its tokens in another stylesheet: the first one of custom properties.
            std::vector<std::string> sheets;
            for (const auto& entry : fs::directory_iterator(root, failure)) {
                if (entry.is_regular_file(failure) && lower_extension(entry.path().string()) == ".css") sheets.push_back(entry.path().filename().string());
            }
            std::sort(sheets.begin(), sheets.end());
            for (const std::string& sheet : sheets) {
                try {
                    if (!tokens_of(read_file(root / sheet)).empty()) {
                        top.tokens_file = snapshot.folder + "/" + sheet;
                        top.has_tokens = true;
                        break;
                    }
                } catch (const std::exception&) {
                }
            }
        }
        if (top.has_doc || top.has_tokens) systems.push_back(top);
        std::vector<std::string> folders;
        for (const auto& entry : fs::directory_iterator(root, failure)) {
            if (entry.is_directory(failure) && fs::exists(entry.path() / "DESIGN.md", failure)) folders.push_back(entry.path().filename().string());
        }
        std::sort(folders.begin(), folders.end());
        for (const std::string& name : folders) {
            System sub;
            sub.folder = snapshot.folder + "/" + name;
            sub.has_doc = true;
            sub.has_tokens = fs::exists(root / name / "tokens.css", failure);
            if (sub.has_tokens) sub.tokens_file = sub.folder + "/tokens.css";
            systems.push_back(sub);
        }
    }
    for (System& system : systems) {
        snapshot.systems.push_back(system.folder);
        std::string doc;
        try {
            if (system.has_doc) doc = read_file(fs::path(project) / system.doc_path());
        } catch (const std::exception&) {
        }
        const std::string folder_name = system.folder == snapshot.folder ? fs::path(project).filename().string() : fs::path(system.folder).filename().string();
        system.name = system_name(doc, folder_name);
    }
    if (!systems.empty()) {
        auto picked = std::find_if(systems.begin(), systems.end(), [&](const System& system) { return !chosen.empty() && system.folder == chosen; });
        snapshot.system = picked != systems.end() ? *picked : systems.front();
        try {
            if (snapshot.system->has_tokens) snapshot.tokens = tokens_of(read_file(fs::path(project) / snapshot.system->tokens_path()));
        } catch (const std::exception&) {
        }
    }
    return snapshot;
}

namespace {
constexpr const char* kChosen = "The saved design systems";
/// The folder chosen for each project.
std::map<std::string, std::string> systems_from(const json& given) {
    const json saved = saved_file::object(given);
    return saved.contains("systems") ? saved["systems"].get<std::map<std::string, std::string>>() : std::map<std::string, std::string>();
}
}  // namespace

std::string chosen_system(const fs::path& home, const std::string& project) {
    const std::map<std::string, std::string> systems = saved_file::read_or_nothing(home / "design.json", systems_from);
    const auto found = systems.find(normal_project(project));
    return found == systems.end() ? "" : found->second;
}

void choose_system(const fs::path& home, const std::string& project, const std::string& folder) {
    std::map<std::string, std::string> systems = saved_file::to_change(home / "design.json", kChosen, systems_from);
    systems[normal_project(project)] = folder;
    saved_file::write(home / "design.json", json{{"systems", systems}}.dump(2), kChosen, systems_from);
}

// ---- the state ----------------------------------------------------------------------------------------------------

namespace {
std::mutex registry_lock;
std::vector<DesignState*>& registry() {
    static std::vector<DesignState*> states;
    return states;
}
}  // namespace

/// Watches the design folder with inotify, and the project folder for the design folder appearing. Changes are
/// gathered until 80 ms pass without another, then raised as one event.
struct DesignState::Watcher {
    DesignState& owner;
    int fd = -1, wake[2] = {-1, -1};
    std::thread thread;
    std::map<int, std::string> folders;  ///< watch → project-relative folder ("" for the project)

    explicit Watcher(DesignState& state) : owner(state) {
        fd = inotify_init1(IN_NONBLOCK | IN_CLOEXEC);
        if (fd < 0 || pipe2(wake, O_CLOEXEC | O_NONBLOCK) != 0) return;
        add(owner.project_, "", false);
        for (const char* name : {"design", "designs"}) add(owner.project_, name, true);
        thread = std::thread([this] { loop(); });
    }
    ~Watcher() {
        if (wake[1] >= 0) {
            const char byte = 1;
            (void)!write(wake[1], &byte, 1);
        }
        if (thread.joinable()) thread.join();
        if (fd >= 0) close(fd);
        for (int end : wake) {
            if (end >= 0) close(end);
        }
    }
    void add(const std::string& project, const std::string& relative, bool recursive) {
        const fs::path folder = relative.empty() ? fs::path(project) : fs::path(project) / relative;
        std::error_code failure;
        if (!fs::is_directory(folder, failure)) return;
        const uint32_t mask = relative.empty() ? (IN_CREATE | IN_MOVED_TO | IN_DELETE | IN_MOVED_FROM | IN_ONLYDIR)
                                               : (IN_CLOSE_WRITE | IN_CREATE | IN_DELETE | IN_MOVED_FROM | IN_MOVED_TO | IN_MODIFY | IN_ONLYDIR);
        const int watch = inotify_add_watch(fd, folder.c_str(), mask);
        if (watch < 0) return;
        folders[watch] = relative;
        if (!recursive) return;
        for (const auto& entry : fs::directory_iterator(folder, failure)) {
            if (entry.is_directory(failure) && folders.size() < 512) add(project, relative + "/" + entry.path().filename().string(), true);
        }
    }
    void loop() {
        std::set<std::string> pending;
        alignas(inotify_event) char buffer[16384];
        while (true) {
            pollfd waiting[2] = {{fd, POLLIN, 0}, {wake[0], POLLIN, 0}};
            const int ready = poll(waiting, 2, pending.empty() ? -1 : 80);
            if (ready < 0) {
                if (errno == EINTR) continue;
                return;
            }
            if (waiting[1].revents) return;
            if (ready == 0) {
                // 80 ms without another change: one event for all of them.
                owner.reload(std::vector<std::string>(pending.begin(), pending.end()));
                pending.clear();
                continue;
            }
            const ssize_t count = ::read(fd, buffer, sizeof buffer);
            if (count <= 0) continue;
            for (char* at = buffer; at < buffer + count;) {
                const auto* event = reinterpret_cast<const inotify_event*>(at);
                at += sizeof(inotify_event) + event->len;
                const auto folder = folders.find(event->wd);
                if (folder == folders.end() || event->len == 0) continue;
                const std::string name = event->name;
                if (folder->second.empty()) {
                    // The project folder: only the design folder appearing or going matters.
                    if (name != "design" && name != "designs") continue;
                    if (event->mask & (IN_CREATE | IN_MOVED_TO)) add(owner.project_, name, true);
                    pending.insert(name);
                    continue;
                }
                if (starts_with(name, ".") || ends_with(name, ".tmp")) continue;
                const std::string relative = folder->second + "/" + name;
                if ((event->mask & IN_ISDIR) && (event->mask & (IN_CREATE | IN_MOVED_TO))) add(owner.project_, relative, true);
                pending.insert(relative);
            }
        }
    }
};

DesignState::DesignState(const std::string& project, const fs::path& home, bool watch) : project_(normal_project(project)), home_(home) {
    snapshot_ = std::make_shared<const Snapshot>(read(project_, chosen_system(home_, project_)));
    load_proposal_from_disk();
    {
        std::lock_guard<std::mutex> guard(registry_lock);
        registry().push_back(this);
    }
    if (watch) watcher_ = std::make_unique<Watcher>(*this);
}

DesignState::~DesignState() {
    watcher_.reset();
    std::lock_guard<std::mutex> guard(registry_lock);
    auto& states = registry();
    states.erase(std::remove(states.begin(), states.end(), this), states.end());
}

std::shared_ptr<const Snapshot> DesignState::now() const {
    std::lock_guard<std::mutex> guard(lock_);
    return snapshot_;
}

void DesignState::reload(const std::vector<std::string>& paths) {
    std::string chosen;
    {
        std::lock_guard<std::mutex> guard(lock_);
        chosen = chosen_system(home_, project_);
    }
    auto fresh = std::make_shared<const Snapshot>(read(project_, chosen));
    {
        std::lock_guard<std::mutex> guard(lock_);
        snapshot_ = fresh;
        // A frame that is gone is no longer focused.
        if (!focus_.empty() && !fresh->find(focus_)) focus_.clear();
    }
    emit(paths);
}

void DesignState::emit(const std::vector<std::string>& paths) {
    std::vector<Listener> called;
    {
        std::lock_guard<std::mutex> guard(lock_);
        for (const auto& [id, listener] : listeners_) called.push_back(listener);
    }
    for (const Listener& listener : called) listener(paths);
}

int DesignState::listen(Listener listener) {
    std::lock_guard<std::mutex> guard(lock_);
    listeners_[next_listener_] = std::move(listener);
    return next_listener_++;
}

void DesignState::unlisten(int id) {
    std::lock_guard<std::mutex> guard(lock_);
    listeners_.erase(id);
}

std::string DesignState::focus() const {
    std::lock_guard<std::mutex> guard(lock_);
    return focus_;
}

void DesignState::set_focus(const std::string& path) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        const Frame* frame = path.empty() ? nullptr : snapshot_->find(path);
        focus_ = frame ? frame->path : "";
    }
    emit({});
}

std::map<std::string, std::string> DesignState::drawing() const {
    std::lock_guard<std::mutex> guard(lock_);
    return drawing_;
}

void DesignState::set_drawing(const std::string& path, const std::string& partial) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        // The write step starting keeps what already streamed in (design-live.md §0: the frame never blanks).
        auto& shown = drawing_[path];
        if (!partial.empty() || shown.empty()) shown = partial;
    }
    emit({path});
}

void DesignState::end_drawing(const std::string& path) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        if (!drawing_.erase(path)) return;
    }
    emit({path});
}

std::map<std::string, std::string> DesignState::knob_values(const std::string& file) const {
    std::lock_guard<std::mutex> guard(lock_);
    const auto found = knobs_.find(file);
    return found == knobs_.end() ? std::map<std::string, std::string>{} : found->second;
}

void DesignState::set_knob(const std::string& file, const std::string& variable, const std::string& value) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        knobs_[file][variable] = value;
    }
    emit({});
}

void DesignState::reset_knobs(const std::string& file) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        knobs_.erase(file);
    }
    emit({});
}

std::vector<Knob> DesignState::knobs(const std::string& frame_path) const {
    const std::shared_ptr<const Snapshot> snapshot = now();
    std::vector<Knob> list;
    const Frame* frame = snapshot->find(frame_path);
    if (frame) {
        try {
            list = frame_knobs(read_file(fs::path(project_) / frame->path));
        } catch (const std::exception&) {
        }
        const std::map<std::string, std::string> moved = knob_values(frame->path);
        for (Knob& knob : list) {
            if (const auto found = moved.find(knob.variable); found != moved.end()) knob.value = found->second;
        }
    }
    if (snapshot->system) {
        const std::map<std::string, std::string> moved = knob_values(snapshot->system->tokens_path());
        for (const Token& token : snapshot->tokens) {
            if (token.kind != "color" && token.kind != "length") continue;
            if (std::any_of(list.begin(), list.end(), [&](const Knob& knob) { return knob.variable == token.name; })) continue;
            Knob knob;
            knob.variable = token.name;
            knob.value = token.value;
            knob.kind = token.kind;
            knob.source = "tokens";
            std::string label = token.name.substr(2);
            for (const char* prefix : {"color-", "space-", "radius-", "font-", "text-"}) {
                if (starts_with(label, prefix) && label.size() > std::strlen(prefix)) {
                    label = label.substr(std::strlen(prefix)) + " " + std::string(prefix).substr(0, std::strlen(prefix) - 1);
                    break;
                }
            }
            label = replace_all(label, "-", " ");
            if (!label.empty()) label[0] = static_cast<char>(std::toupper(static_cast<unsigned char>(label[0])));
            knob.label = label;
            if (const auto value = number_in(token.value); value && token.kind == "length") {
                knob.min = 0;
                knob.max = std::max(*value * 2, *value + 48);
            }
            if (const auto found = moved.find(knob.variable); found != moved.end()) knob.value = found->second;
            list.push_back(knob);
        }
    }
    return list;
}

std::vector<VariantRun> DesignState::variants() const {
    std::lock_guard<std::mutex> guard(lock_);
    return variants_;
}

void DesignState::set_variants(std::vector<VariantRun> runs) {
    {
        std::lock_guard<std::mutex> guard(lock_);
        variants_ = std::move(runs);
    }
    emit({});
}

void DesignState::choose_system(const std::string& folder) {
    design::choose_system(home_, project_, folder);
    reload({});
}

namespace {
template <typename Each>
void each_state(const std::string& project, Each each) {
    const std::string key = normal_project(project);
    std::lock_guard<std::mutex> guard(registry_lock);
    for (DesignState* state : registry()) {
        if (state->project() == key) each(*state);
    }
}
}  // namespace

void announce(const std::string& project, const std::vector<std::string>& paths) {
    each_state(project, [&](DesignState& state) { state.reload(paths); });
}

void announce_partial(const std::string& project, const std::string& path, const std::string& text) {
    each_state(project, [&](DesignState& state) { state.set_drawing(path, text); });
}

void announce_done(const std::string& project, const std::string& path) {
    each_state(project, [&](DesignState& state) {
        state.end_drawing(path);
        state.reload({path});
    });
}

void announce_variants(const std::string& project, const std::vector<VariantRun>& runs) {
    each_state(project, [&](DesignState& state) { state.set_variants(runs); });
}

void announce_wrote(const std::string& project, const std::string& path) {
    each_state(project, [&](DesignState& state) { state.wrote(path); });
}

void announce_looked(const std::string& project, const View& view, const std::string& verdict) {
    each_state(project, [&](DesignState& state) { state.looked(view, verdict); });
}

std::optional<std::pair<std::string, std::string>> partial_write(const std::string& arguments) {
    // The string value of `key`, decoded as far as it has arrived.
    const auto value = [&](const std::string& key, bool* ended) -> std::optional<std::string> {
        static const rx::regex start_of("\"(path|content)\"\\s*:\\s*\"");
        for (auto it = rx::sregex_iterator(arguments.begin(), arguments.end(), start_of); it != rx::sregex_iterator(); ++it) {
            if ((*it)[1].str() != key) continue;
            std::string out;
            size_t at = static_cast<size_t>(it->position(0) + it->length(0));
            *ended = false;
            while (at < arguments.size()) {
                const char c = arguments[at];
                if (c == '"') {
                    *ended = true;
                    break;
                }
                if (c != '\\') {
                    out += c;
                    at++;
                    continue;
                }
                if (at + 1 >= arguments.size()) break;
                const char next = arguments[at + 1];
                if (next == 'u') {
                    if (at + 6 > arguments.size()) break;
                    unsigned code = 0xFFFD;  // four characters that are no code stand for one that can't be read
                    std::from_chars(arguments.data() + at + 2, arguments.data() + at + 6, code, 16);
                    if (code < 0x80) out += static_cast<char>(code);
                    else if (code < 0x800) {
                        out += static_cast<char>(0xC0 | (code >> 6));
                        out += static_cast<char>(0x80 | (code & 0x3F));
                    } else {
                        out += static_cast<char>(0xE0 | (code >> 12));
                        out += static_cast<char>(0x80 | ((code >> 6) & 0x3F));
                        out += static_cast<char>(0x80 | (code & 0x3F));
                    }
                    at += 6;
                    continue;
                }
                static const std::map<char, char> escapes = {{'n', '\n'}, {'t', '\t'}, {'r', '\r'}, {'b', '\b'}, {'f', '\f'}, {'"', '"'}, {'\\', '\\'}, {'/', '/'}};
                const auto found = escapes.find(next);
                out += found == escapes.end() ? next : found->second;
                at += 2;
            }
            return out;
        }
        return std::nullopt;
    };
    bool path_ended = false, content_ended = false;
    try {
        const std::optional<std::string> path = value("path", &path_ended);
        if (!path || !path_ended) return std::nullopt;
        const std::optional<std::string> content = value("content", &content_ended);
        if (!content) return std::nullopt;
        return std::make_pair(*path, *content);
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

// ---- comments, text edits, knobs, variants -----------------------------------------------------------------------

ReviewComment comment(const std::string& frame, const std::string& selector, const std::string& text, const std::string& description, double x, double y, const std::string& note) {
    const std::string trimmed = trim(note);
    if (trimmed.empty() || utf8_length(trimmed) > 2000) throw Error("Write a comment of 1–2,000 characters.");
    if (trim(selector).empty()) throw Error("Choose an element of the frame to comment on.");
    ReviewComment made;
    made.path = frame;
    made.selector = trim(selector);
    made.quote = utf8_prefix(trim(replace_all(text, "\n", " ")), 80);
    made.description = trim(description).empty() ? made.selector : trim(description);
    made.x = x;
    made.y = y;
    made.note = trimmed;
    return made;
}

std::vector<ReviewComment> comments(const Session& session) {
    std::vector<ReviewComment> found;
    for (const ReviewComment& item : session.comments) {
        if (item.design()) found.push_back(item);
    }
    return found;
}

std::string chip(const std::vector<ReviewComment>& list) {
    std::vector<std::string> frames;
    for (const ReviewComment& item : list) {
        if (std::find(frames.begin(), frames.end(), item.path) == frames.end()) frames.push_back(item.path);
    }
    if (list.empty()) return "";
    if (frames.size() > 1) return std::to_string(list.size()) + " comments on " + std::to_string(frames.size()) + " frames ×";
    Frame frame;
    frame.path = frames.front();
    return std::to_string(list.size()) + (list.size() == 1 ? " comment · " : " comments · ") + frame.name() + " ×";
}

std::string popover_title(const std::string& description) { return "Comment on " + description; }

void note_change(Session& session, const std::string& line) {
    // One block for the model, sent once with the next request; each change adds a line to it.
    const std::string header = kChangedHeader;
    std::string& note = session.pending_note;
    const size_t at = note.find(header);
    if (at == std::string::npos) {
        note = (note.empty() ? "" : note + "\n\n") + header + "\n- " + line;
        return;
    }
    // The block's lines end at the next blank line (or the end); the new one goes after them.
    size_t end = note.find("\n\n", at);
    if (end == std::string::npos) end = note.size();
    note.insert(end, "\n- " + line);
}

std::string free_name(const fs::path& folder, const std::string& stem, const std::string& extension) {
    std::error_code failure;
    std::string name = stem + extension;
    for (int number = 2; fs::exists(folder / name, failure) && number < 10000; number++) name = stem + "-" + std::to_string(number) + extension;
    return name;
}

std::string safe_svg(const std::string& text) {
    std::string out = text;
    // Whole elements that run code or embed HTML go, with what they hold; an unfinished one goes to the end.
    for (const char* tag : {"script", "foreignObject"}) {
        const rx::regex whole("<" + std::string(tag) + "\\b[\\s\\S]*?(</" + std::string(tag) + "\\s*>|$)", rx::regex::icase);
        out = rx::regex_replace(out, whole, "");
        const rx::regex lone("<" + std::string(tag) + "\\b[^>]*/>", rx::regex::icase);
        out = rx::regex_replace(out, lone, "");
    }
    static const rx::regex handler("\\s+on[a-z]+\\s*=\\s*(\"[^\"]*\"|'[^']*'|[^\\s>]+)", rx::regex::icase);
    out = rx::regex_replace(out, handler, "");
    static const rx::regex script_link("\\s+(xlink:)?href\\s*=\\s*(\"\\s*javascript:[^\"]*\"|'\\s*javascript:[^']*')", rx::regex::icase);
    out = rx::regex_replace(out, script_link, "");
    // A part-written picture: cut at its last whole tag, then close what is still open.
    const size_t last = out.rfind('>');
    out = last == std::string::npos ? "" : out.substr(0, last + 1);
    std::vector<std::string> open;
    static const rx::regex tag("<(/?)([A-Za-z][A-Za-z0-9:_-]*)([^>]*)>");
    for (auto it = rx::sregex_iterator(out.begin(), out.end(), tag); it != rx::sregex_iterator(); ++it) {
        const rx::smatch& match = *it;
        const std::string name = match[2].str(), rest = match[3].str();
        if (match[1].str() == "/") {
            const auto found = std::find(open.rbegin(), open.rend(), name);
            if (found != open.rend()) open.erase(std::next(found).base(), open.end());
        } else if (rest.empty() || rest.back() != '/') {
            open.push_back(name);
        }
    }
    for (auto it = open.rbegin(); it != open.rend(); ++it) out += "</" + *it + ">";
    return out;
}

std::vector<ReplyBlock> reply_blocks(const std::string& answer) {
    std::vector<ReplyBlock> blocks;
    size_t at = 0;
    while (true) {
        const size_t fence = answer.find("```", at);
        if (fence == std::string::npos || (fence > 0 && answer[fence - 1] != '\n')) {
            if (fence == std::string::npos) break;
            at = fence + 3;
            continue;
        }
        const size_t line_end = answer.find('\n', fence);
        if (line_end == std::string::npos) break;
        const std::string language = to_lower(trim(answer.substr(fence + 3, line_end - fence - 3)));
        const size_t close = answer.find("\n```", line_end);
        ReplyBlock block;
        block.text = answer.substr(line_end + 1, close == std::string::npos ? std::string::npos : close - line_end - 1);
        block.closed = close != std::string::npos;
        const std::string start = to_lower(trim(block.text).substr(0, 64));
        if (language == "svg" || (language == "xml" && (start.rfind("<svg", 0) == 0 || (start.rfind("<?xml", 0) == 0 && block.text.find("<svg") != std::string::npos)))) block.language = "svg";
        else if (language == "html") block.language = "html";
        if (!block.language.empty()) blocks.push_back(block);
        if (close == std::string::npos) break;
        at = close + 4;
    }
    return blocks;
}

std::string reply_page_path(const Workspace& workspace, const std::string& html, int reply) {
    const std::string folder = folder_of(workspace.root());
    static const rx::regex title("<title[^>]*>([\\s\\S]*?)</title>", rx::regex::icase);
    rx::smatch match;
    std::string slug;
    if (rx::regex_search(html, match, title)) {
        for (const char c : to_lower(trim(match[1].str()))) {
            if (std::isalnum(static_cast<unsigned char>(c))) slug += c;
            else if (!slug.empty() && slug.back() != '-') slug += '-';
        }
        while (!slug.empty() && slug.back() == '-') slug.pop_back();
        slug = slug.substr(0, 60);
    }
    if (slug.empty()) slug = "reply-" + std::to_string(std::max(1, reply));
    return folder + "/" + free_name(fs::path(workspace.root()) / folder, slug, ".html");
}

std::string save_reply_page(const Workspace& workspace, Session& session, const std::string& html, int reply) {
    const std::string path = reply_page_path(workspace, html, reply);
    workspace.write(path, html);
    record(session, path, std::nullopt, html, false, "Saved " + path + " from the reply");
    note_change(session, "Saved the page from your reply as " + path);
    save_version(workspace.root(), path, html, "you", "Open in Design");
    announce(workspace.root(), {path});
    return path;
}

std::vector<std::string> save_reply_pictures(const Workspace& workspace, const std::string& answer, int reply) {
    std::vector<std::string> lines;
    for (const ReplyBlock& block : reply_blocks(answer)) {
        if (block.language != "svg" || !block.closed) continue;
        const fs::path out = workspace.resolve(".mason/out");
        std::error_code failure;
        fs::create_directories(out, failure);
        const std::string name = free_name(out, "reply-" + std::to_string(std::max(1, reply)), ".svg");
        write_file_atomic(out / name, safe_svg(block.text));
        lines.push_back("Saved .mason/out/" + name);
    }
    return lines;
}

void record(Session& session, const std::string& path, const std::optional<std::string>& before, const std::string& after, bool deleted, const std::string& action) {
    FileChange change;
    change.path = path;
    change.before = before;
    change.after = deleted ? "" : after;
    change.after_missing = deleted;
    change.yours = !action.empty();
    if (!session.turns.empty()) return add_change(session, std::move(change));
    // A session with no request yet: the change gets a turn of its own, named by what the user did.
    Turn turn;
    turn.request = action.empty() ? "Changed " + path : action;
    turn.first_activity = session.activities.size();
    turn.first_message = static_cast<std::ptrdiff_t>(session.messages.size());
    turn.add(std::move(change));
    session.turns.push_back(std::move(turn));
}

namespace {
std::string escape_html(const std::string& text) {
    std::string out;
    for (const char c : text) {
        if (c == '&') out += "&amp;";
        else if (c == '<') out += "&lt;";
        else if (c == '>') out += "&gt;";
        else out += c;
    }
    return out;
}

size_t occurrences(const std::string& text, const std::string& part) {
    if (part.empty()) return 0;
    size_t count = 0;
    for (size_t at = text.find(part); at != std::string::npos; at = text.find(part, at + part.size())) count++;
    return count;
}
}  // namespace

TextEdit edit_text(const Workspace& workspace, Session& session, const std::string& frame_path, const std::string& before, const std::string& after) {
    Frame frame;
    frame.path = frame_path;
    TextEdit edit;
    const std::string old_text = trim(before), new_text = trim(after);
    const std::string ambiguous = "Couldn't tell which \"" + old_text + "\" to change: sent as a comment";
    if (old_text.empty() || old_text == new_text) return edit;
    const std::string source = workspace.read(frame_path);
    std::string from = old_text, to = new_text;
    size_t count = occurrences(source, from);
    if (count == 0) {
        from = escape_html(old_text);
        to = escape_html(new_text);
        count = occurrences(source, from);
    }
    if (count != 1) {
        edit.note = ambiguous;
        return edit;
    }
    std::string changed = source;
    changed.replace(changed.find(from), from.size(), to);
    workspace.write(frame_path, changed);
    record(session, frame_path, source, changed, false, "Changed text in " + frame_path);
    edit.written = true;
    edit.note = "You changed text in " + frame.name() + ": \"" + old_text + "\" → \"" + new_text + "\"";
    // Only Edit text also leaves a note in the thread.
    session.turns.back().notes.push_back({"check", edit.note, session.activities.size(), 0, kNoteState});
    note_change(session, edit.note);
    save_version(workspace.root(), frame_path, changed, "you", "Edit text: \"" + utf8_prefix(new_text, 40) + "\"");
    announce(workspace.root(), {frame_path});
    return edit;
}

std::string with_variable(const std::string& text, const std::string& variable, const std::string& value) {
    const rx::regex declaration("(" + rx::regex_replace(variable, rx::regex("[-]"), "\\-") + "\\s*:\\s*)([^;}]+)");
    rx::smatch match;
    if (!rx::regex_search(text, match, declaration)) return text;
    std::string out = text;
    const size_t at = static_cast<size_t>(match.position(2));
    // Keep the whitespace that ended the old value (a declaration may end with "}" on the next line).
    std::string old_value = match[2].str();
    const size_t kept = old_value.find_last_not_of(" \t\r\n");
    const std::string tail = kept == std::string::npos ? "" : old_value.substr(kept + 1);
    out.replace(at, old_value.size(), trim(value) + tail);
    return out;
}

std::vector<std::string> keep_knobs(const Workspace& workspace, Session& session, const std::map<std::string, std::map<std::string, std::string>>& values) {
    // Every file is worked out before the first is written: all of them change, or none.
    struct Change {
        std::string path, before, after;
        std::vector<std::string> variables, names, notes;
    };
    std::vector<Change> changes;
    for (const auto& [file, knobs] : values) {
        const std::string before = workspace.read(file);
        Change change{file, before, before, {}, {}, {}};
        for (const auto& [variable, value] : knobs) {
            const std::string after = with_variable(change.after, variable, value);
            if (after == change.after) {
                if (after.find(variable) == std::string::npos) throw Error(file + " does not declare " + variable + ".");
                continue;
            }
            change.after = after;
            change.variables.push_back(variable);
            change.names.push_back(variable.substr(std::min<size_t>(2, variable.size())));
            change.notes.push_back("Set " + variable + " to " + trim(value) + " in " + file);
        }
        if (change.after != before) changes.push_back(std::move(change));
    }
    std::vector<std::string> paths;
    for (const Change& change : changes) {
        workspace.write(change.path, change.after);
        record(session, change.path, change.before, change.after, false, "Set " + join(change.variables, ", ") + " in " + change.path);
        for (const std::string& note : change.notes) note_change(session, note);
        if (is_frame_path(change.path, folder_of(workspace.root()))) save_version(workspace.root(), change.path, change.after, "you", "Knobs: " + join(change.names, ", "));
        paths.push_back(change.path);
    }
    if (!paths.empty()) announce(workspace.root(), paths);
    return paths;
}

std::vector<std::string> variants_of(const Snapshot& snapshot, const std::string& original) {
    std::vector<std::pair<int, std::string>> found;
    static const rx::regex numbered("\\.v([0-9]+)\\.");
    for (const Frame& frame : snapshot.frames) {
        if (frame.variant_of != original) continue;
        rx::smatch match;
        const int number = rx::regex_search(frame.path, match, numbered) ? whole_number(match[1].str()).value_or(0) : 0;
        found.emplace_back(number, frame.path);
    }
    std::sort(found.begin(), found.end());
    std::vector<std::string> paths;
    for (const auto& item : found) paths.push_back(item.second);
    return paths;
}

std::vector<std::string> next_variants(const Workspace& workspace, const std::string& original, int count) {
    const size_t dot = original.rfind('.');
    const std::string base = dot == std::string::npos ? original : original.substr(0, dot);
    const std::string kind = dot == std::string::npos ? ".html" : original.substr(dot);
    std::vector<std::string> paths;
    for (int number = 2; static_cast<int>(paths.size()) < count && number < 100; number++) {
        const std::string path = base + ".v" + std::to_string(number) + kind;
        if (!workspace.exists(path)) paths.push_back(path);
    }
    return paths;
}

std::string variant_task(const std::string& original, const std::string& file, const std::string& direction) {
    return "Write " + file + ": a variant of " + original + " that the user will compare with it side by side. Read " + original +
           " first and keep its frame size, its content and the design system's tokens; change the layout and the visual treatment." +
           (trim(direction).empty() ? "" : " Direction: " + trim(direction) + ".") + " Look at it with view_design before you finish.";
}

std::vector<std::string> keep_variant(const Workspace& workspace, Session& session, const std::string& original, const std::string& chosen) {
    const Snapshot snapshot = read(workspace.root());
    std::vector<std::string> variants = variants_of(snapshot, original);
    if (std::find(variants.begin(), variants.end(), chosen) == variants.end()) throw Error(chosen + " is not a variant of " + original + ".");
    std::vector<std::string> changed;
    // Every file is read before the first is written: all of them change, or none.
    const std::optional<std::string> before = workspace.exists(original) ? std::optional<std::string>(workspace.read(original)) : std::nullopt;
    const std::string kept = workspace.read(chosen);
    std::vector<std::pair<std::string, std::string>> others;
    for (const std::string& other : variants) {
        if (other != chosen) others.emplace_back(other, workspace.read(other));
    }
    const std::string action = "Kept " + chosen + " as " + original;
    // design-live.md §5: Keep this one saves what it replaces, and each variant, as versions of the original.
    if (before) save_version(workspace.root(), original, *before, "mason", "Before " + frame_name(chosen) + " was kept");
    for (const auto& [other, text] : others) save_version(workspace.root(), original, text, "mason", "Variant " + frame_name(other));
    save_version(workspace.root(), original, kept, "you", "Kept " + frame_name(chosen));
    workspace.write(original, kept);
    record(session, original, before, kept, false, action);
    changed.push_back(original);
    workspace.remove(chosen);
    record(session, chosen, kept, "", true, action);
    changed.push_back(chosen);
    const std::string folder = snapshot.folder;
    for (const auto& [other, text] : others) {
        std::string moved = folder + "/old/" + other.substr(folder.size() + 1);
        for (int number = 2; workspace.exists(moved) && number < 100; number++) {
            const size_t dot = moved.rfind('.');
            moved = other.substr(0, 0) + folder + "/old/" + fs::path(other.substr(folder.size() + 1)).stem().string() + "-" + std::to_string(number) + moved.substr(dot);
        }
        workspace.write(moved, text);
        record(session, moved, std::nullopt, text, false, action);
        workspace.remove(other);
        record(session, other, text, "", true, action);
        changed.push_back(other);
        changed.push_back(moved);
    }
    note_change(session, action + "; the other versions moved to " + folder + "/old/");
    announce(workspace.root(), changed);
    return changed;
}

// ---- requests ---------------------------------------------------------------------------------------------------

std::string build_request(const std::string& frame_path) { return "Build " + frame_path + " into the app using the project's own components."; }

std::string system_request() { return "Make a design system for this project from what it already uses."; }

std::string variants_request(const std::string& frame_path, int count, const std::string& direction) {
    return "Make " + std::to_string(count) + " variants of " + frame_path + (trim(direction).empty() ? "" : ": " + trim(direction)) + ".";
}

bool start_placeholder_shows(const std::string& draft) { return draft == kStartDraft; }

bool about_design(const std::string& request) {
    const std::string text = to_lower(request);
    // A request that starts with "Design", as Start a design writes it, is design work (docs/design/run-fixes.md §6).
    if (starts_with(to_lower(trim(request)), "design ")) return true;
    if (text.find("design/") != std::string::npos || text.find("design system") != std::string::npos || text.find("view_design") != std::string::npos) return true;
    static const rx::regex asked("\\b(design|redesign|mock ?up|mockup|prototype|draw|sketch|wireframe)\\w*\\b[^.?!\\n]*\\b(page|screen|slide|deck|logo|icon|landing|homepage|frame|mockup|layout|ui|banner|poster)s?\\b");
    return rx::regex_search(text, asked);
}

bool about_design_system(const std::string& request) {
    const std::string text = to_lower(request);
    if (text.find("design system") == std::string::npos) return false;
    static const rx::regex make("\\b(make|create|build|write|extract|generate|set up|define)\\b");
    return rx::regex_search(text, make);
}

// ---- cards -----------------------------------------------------------------------------------------------------

std::optional<FramesCard> frames_card(const Turn& turn, const Snapshot& snapshot) {
    FramesCard card;
    for (const Frame& frame : snapshot.frames) {
        const bool written = std::any_of(turn.changes.begin(), turn.changes.end(), [&](const FileChange& change) { return change.path == frame.path && !change.deleted() && !change.yours; });
        if (!written) continue;
        card.rows.emplace_back(frame.name(), frame.size());
        card.paths.push_back(frame.path);
    }
    if (card.rows.empty() || turn.undone) return std::nullopt;
    card.headline = card.rows.size() == 1 ? "Drew 1 frame" : "Drew " + std::to_string(card.rows.size()) + " frames";
    card.line = snapshot.folder + "/" + (snapshot.system ? " · " + snapshot.system->name + " design system" : "");
    return card;
}

std::optional<SystemCard> system_card(const Turn& turn, const Snapshot& snapshot, const std::string& project) {
    if (!snapshot.system || turn.undone) return std::nullopt;
    const System& system = *snapshot.system;
    // One of the two files is enough when the run wrote it. In the Design tab a review writes both, while a value that the
    // user keeps there changes tokens.css alone.
    int made = 0;
    for (const FileChange* change : turn.listed()) {
        if (!change->deleted() && (change->path == system.doc_path() || change->path == system.tokens_path())) made += change->yours ? 1 : 2;
    }
    if (made < 2) return std::nullopt;
    SystemCard card;
    card.headline = "Made the " + system.name + " design system";
    card.line = system.doc_path() + " · " + system.tokens_path();
    std::string family;
    for (const Token& token : snapshot.tokens) {
        if (token.kind == "color" && card.swatches.size() < 5) {
            std::string name = token.name.substr(2);
            if (starts_with(name, "color-")) name = name.substr(6);
            card.swatches.emplace_back(name, token.value);
        }
        if (family.empty() && starts_with(token.name, "--font")) {
            family = trim(split(token.value, ',').front());
            family = replace_all(replace_all(family, "\"", ""), "'", "");
        }
    }
    card.type_line = "Display · Heading · Body" + (family.empty() ? std::string() : "  " + family);
    card.family = family;
    // The component samples are drawn from the tokens: the accent (or primary, or brand) colour and the corner radius.
    for (const Token& token : snapshot.tokens) {
        if (token.kind != "color") continue;
        if (card.accent.empty()) card.accent = token.value;
        if (contains_ci(token.name, "accent") || contains_ci(token.name, "primary") || contains_ci(token.name, "brand")) {
            card.accent = token.value;
            break;
        }
    }
    for (const Token& token : snapshot.tokens) {
        if (!contains_ci(token.name, "radius")) continue;
        static const rx::regex number("\\d*\\.?\\d+");
        rx::smatch found;
        if (rx::regex_search(token.value, found, number)) {
            if (const auto value = decimal_number(found.str())) card.radius = *value * (token.value.find("rem") != std::string::npos ? 16 : 1);
        }
        break;
    }
    try {
        const std::string doc = read_file(fs::path(project) / system.doc_path());
        bool in_components = false;
        for (const std::string& raw : split(doc, '\n')) {
            const std::string line = trim(raw);
            if (starts_with(line, "## ")) {
                in_components = contains_ci(line, "component");
                continue;
            }
            if (!in_components || card.components.size() >= 3) continue;
            std::string name;
            if (starts_with(line, "### ")) name = line.substr(4);
            else if (starts_with(line, "- ") || starts_with(line, "* ")) name = line.substr(2);
            name = trim(name.substr(0, name.find_first_of(":—(")));
            name = replace_all(replace_all(name, "**", ""), "`", "");
            if (!name.empty() && utf8_length(name) <= 40) card.components.push_back(trim(name));
        }
    } catch (const std::exception&) {
    }
    return card;
}

// ---- rendering and export ------------------------------------------------------------------------------------

std::string View::text() const {
    std::string out = path + " · " + std::to_string(width) + "×" + std::to_string(height);
    if (!region_note.empty()) out += "\n" + region_note;
    if (console.empty()) out += "\nConsole: none";
    else {
        out += "\nConsole:";
        for (const std::string& line : console) out += "\n  " + line;
    }
    if (overflow.empty()) out += "\nOverflow: none";
    else {
        for (const std::string& line : overflow) out += "\n" + line;
    }
    for (const std::string& url : blocked) out += "\nBlocked: " + url + " (frames load only local files)";
    if (!off_system.empty()) out += "\n" + off_system_line(off_system);
    for (const std::string& line : missing_links) out += "\n" + line;
    if (!shows.empty()) {
        out += "\nWhat it shows:";
        for (const std::string& line : shows) out += "\n  " + line;
    }
    return out;
}

std::vector<std::string> network_references(const std::string& text) {
    std::vector<std::string> found;
    const auto add = [&](const std::string& url) {
        std::string address = trim(url);
        if (starts_with(address, "//")) address = "https:" + address;
        const std::string low = to_lower(address);
        if (!(starts_with(low, "http://") || starts_with(low, "https://"))) return;
        static const rx::regex local("^https?://(127\\.0\\.0\\.1|localhost|\\[::1\\])([:/]|$)");
        if (rx::regex_search(low, local)) return;
        if (std::find(found.begin(), found.end(), address) == found.end()) found.push_back(address);
    };
    static const rx::regex sources("\\b(?:src|poster|srcset|data)\\s*=\\s*[\"']\\s*((?:https?:)?//[^\"'\\s]+)", rx::regex::icase);
    static const rx::regex links("<link\\b[^>]*\\bhref\\s*=\\s*[\"']\\s*((?:https?:)?//[^\"'\\s]+)", rx::regex::icase);
    static const rx::regex urls("url\\(\\s*[\"']?\\s*((?:https?:)?//[^\"')\\s]+)", rx::regex::icase);
    static const rx::regex imports("@import\\s+[\"']((?:https?:)?//[^\"']+)", rx::regex::icase);
    static const rx::regex fetches("\\b(?:fetch|import|open)\\s*\\(\\s*(?:\"GET\"\\s*,\\s*|'GET'\\s*,\\s*)?[\"'`]((?:https?:)?//[^\"'`]+)", rx::regex::icase);
    for (const rx::regex* pattern : {&sources, &links, &urls, &imports, &fetches}) {
        for (auto it = rx::sregex_iterator(text.begin(), text.end(), *pattern); it != rx::sregex_iterator(); ++it) add((*it)[1].str());
    }
    return found;
}

View view(const Workspace& workspace, const std::string& path, const std::string& size, const std::string& region, const fs::path& picture, const CancelToken& cancel) {
    const std::string relative = workspace.relative_form(path);
    const Snapshot snapshot = read(workspace.root());
    const Frame* frame = snapshot.find(relative);
    if (!frame) {
        if (!workspace.exists(relative)) throw Error(relative + " does not exist. view_design looks at a frame under design/.");
        throw Error(relative + " is not a frame: view_design looks at an .html or .svg file under design/.");
    }
    View view;
    view.path = frame->path;
    view.width = frame->width;
    view.height = frame->height;
    if (!trim(size).empty()) {
        const auto asked = parse_size(size);
        if (!asked) throw Error("size is WxH, such as 390x844.");
        std::tie(view.width, view.height) = *asked;
    }
    view.blocked = network_references(workspace.read(frame->path));
    const browser::Render rendered = browser::render(workspace, frame->path, view.width, view.height, trim(region), picture, 1, cancel);
    view.console = rendered.console;
    view.overflow = rendered.overflow;
    view.shows = rendered.shows;
    for (const std::string& url : rendered.requests) {
        if (std::find(view.blocked.begin(), view.blocked.end(), url) == view.blocked.end()) view.blocked.push_back(url);
    }
    // The browser reports the blocked requests as failed loads too; they are said once, as Blocked.
    view.console.erase(std::remove_if(view.console.begin(), view.console.end(), [&](const std::string& line) {
        return std::any_of(view.blocked.begin(), view.blocked.end(), [&](const std::string& url) { return line.find(url) != std::string::npos; }) || line.find("ERR_NAME_NOT_RESOLVED") != std::string::npos;
    }), view.console.end());
    if (rendered.region_missing) view.region_note = "No element matches " + trim(region) + ". Looked at the whole frame.";
    if (!picture.empty()) view.picture = picture;
    // design-live.md §4 and §8: what is not in the design system, and links to frames that are not there.
    if (snapshot.system && !snapshot.tokens.empty()) view.off_system = off_system(workspace.read(frame->path), snapshot.tokens);
    for (const Link& link : links(snapshot, workspace.root())) {
        if (link.from == frame->path && link.missing) view.missing_links.push_back(missing_link_line(frame_name(link.to)));
    }
    return view;
}

std::string Saved::line() const { return "Saved " + shown + (pages > 0 ? " · " + plural(static_cast<size_t>(pages), "page", "pages") : ""); }

std::string standalone_html(const Workspace& workspace, const std::string& path) {
    std::string html = workspace.read(path);
    const std::string folder = fs::path(path).parent_path().generic_string();
    // Stylesheets: their text, with what they point at put inline.
    static const rx::regex link("<link\\b[^>]*>", rx::regex::icase);
    html = replace_matches(html, link, [&](const rx::smatch& match) {
        const std::string tag = match[0].str();
        if (!contains_ci(attribute(tag, "rel"), "stylesheet")) {
            const std::string href = attribute(tag, "href");
            if (contains_ci(attribute(tag, "rel"), "icon") && !external(href)) {
                const std::string data = data_address(workspace, resolve_reference(folder, href));
                if (!data.empty()) return replace_all(tag, href, data);
            }
            return tag;
        }
        const std::string href = attribute(tag, "href");
        if (external(href)) return tag;
        const std::string sheet = resolve_reference(folder, href);
        std::optional<std::string> css;
        try {
            css = workspace.data(sheet);
        } catch (const std::exception&) {
        }
        if (!css) return tag;
        return "<style>\n" + inline_urls(workspace, fs::path(sheet).parent_path().generic_string(), *css) + "\n</style>";
    });
    // Scripts: their text.
    static const rx::regex script("<script\\b([^>]*)\\bsrc\\s*=\\s*(?:\"(.*?)\"|'(.*?)')([^>]*)>\\s*</script>", rx::regex::icase);
    html = replace_matches(html, script, [&](const rx::smatch& match) {
        const std::string reference = match[2].str() + match[3].str();
        if (external(reference)) return match[0].str();
        std::optional<std::string> code;
        try {
            code = workspace.data(resolve_reference(folder, reference));
        } catch (const std::exception&) {
        }
        if (!code) return match[0].str();
        return "<script" + match[1].str() + match[4].str() + ">\n" + replace_all(*code, "</script", "<\\/script") + "\n</script>";
    });
    // Pictures, video and audio sources.
    static const rx::regex source("\\b(src|poster)\\s*=\\s*(?:\"(.*?)\"|'(.*?)')", rx::regex::icase);
    html = replace_matches(html, source, [&](const rx::smatch& match) {
        const std::string reference = match[2].str() + match[3].str();
        if (external(reference)) return match[0].str();
        const std::string data = data_address(workspace, resolve_reference(folder, reference));
        const std::string quote = match[2].matched ? "\"" : "'";
        return data.empty() ? match[0].str() : match[1].str() + "=" + quote + data + quote;
    });
    // url() in style blocks and attributes.
    return inline_urls(workspace, folder, html);
}

int pdf_pages(const std::string& pdf) {
    int count = 0;
    for (const char* marker : {"/Type /Page", "/Type/Page"}) {
        const std::string text = marker;
        for (size_t at = pdf.find(text); at != std::string::npos; at = pdf.find(text, at + text.size())) {
            const size_t next = at + text.size();
            if (next < pdf.size() && std::isalpha(static_cast<unsigned char>(pdf[next]))) continue;  // /Pages
            count++;
        }
    }
    return count;
}

std::optional<std::pair<int, int>> png_size(const std::string& png) {
    if (png.size() < 24 || png.compare(0, 8, "\x89PNG\r\n\x1a\n") != 0 || png.compare(12, 4, "IHDR") != 0) return std::nullopt;
    const auto word = [&](size_t at) {
        return (static_cast<int>(static_cast<unsigned char>(png[at])) << 24) | (static_cast<int>(static_cast<unsigned char>(png[at + 1])) << 16) |
               (static_cast<int>(static_cast<unsigned char>(png[at + 2])) << 8) | static_cast<int>(static_cast<unsigned char>(png[at + 3]));
    };
    return std::make_pair(word(16), word(20));
}

fs::path downloads_folder() {
    if (const char* named = std::getenv("XDG_DOWNLOAD_DIR"); named && *named) return named;
    const std::string home = home_dir();
    try {
        const char* config = std::getenv("XDG_CONFIG_HOME");
        const std::string dirs = read_file(fs::path(config && *config ? config : home + "/.config") / "user-dirs.dirs");
        for (const std::string& line : split(dirs, '\n')) {
            if (!starts_with(line, "XDG_DOWNLOAD_DIR=")) continue;
            std::string value = replace_all(trim(line.substr(17)), "\"", "");
            value = replace_all(value, "$HOME", home);
            if (!value.empty()) return value;
        }
    } catch (const std::exception&) {
    }
    return fs::path(home) / "Downloads";
}

std::vector<Saved> export_frames(const Workspace& workspace, const std::vector<Frame>& frames, const std::string& format, const fs::path& folder, const std::string& shown, const std::string& name,
                                 const CancelToken& cancel) {
    if (frames.empty()) throw Error("There is no frame to export.");
    std::error_code failure;
    fs::create_directories(folder, failure);
    const auto saved = [&](const std::string& file, int pages = 0) {
        Saved item;
        item.file = folder / file;
        item.pages = pages;
        item.shown = shown.empty() ? item.file.string() : shown + "/" + file;
        return item;
    };
    std::vector<Saved> made;
    if (format == "png" || format == "png2x" || format == "png@2x") {
        const int scale = format == "png" ? 1 : 2;
        for (const Frame& frame : frames) {
            check_cancel(cancel);
            const std::string file = free_name(folder, frame.stem() + (scale == 2 ? "@2x" : ""), ".png");
            browser::render(workspace, frame.path, frame.width, frame.height, "", folder / file, scale, cancel);
            if (!fs::exists(folder / file, failure)) throw Error("The browser did not make the picture of " + frame.path + ".");
            made.push_back(saved(file));
        }
        return made;
    }
    if (format == "pdf") {
        std::vector<std::tuple<std::string, int, int>> pages;
        for (const Frame& frame : frames) pages.emplace_back(frame.path, frame.width, frame.height);
        std::string file = name;
        if (file.empty()) {
            if (frames.size() == 1) file = frames.front().stem();
            else if (!frames.front().deck.empty() && std::all_of(frames.begin(), frames.end(), [&](const Frame& frame) { return frame.deck == frames.front().deck; })) file = fs::path(frames.front().deck).filename().string();
            else file = "design";
        }
        file = free_name(folder, file, ".pdf");
        browser::print_pdf(workspace, pages, folder / file, cancel);
        made.push_back(saved(file, pdf_pages(read_file(folder / file))));
        return made;
    }
    if (format == "svg") {
        for (const Frame& frame : frames) {
            if (frame.kind != "svg") continue;
            const std::string file = free_name(folder, frame.stem(), ".svg");
            write_file_atomic(folder / file, *workspace.data(frame.path));
            made.push_back(saved(file));
        }
        if (made.empty()) throw Error("SVG export is for SVG frames only.");
        return made;
    }
    if (format == "html") {
        for (const Frame& frame : frames) {
            const std::string file = free_name(folder, frame.stem(), ".html");
            write_file_atomic(folder / file, frame.kind == "svg" ? *workspace.data(frame.path) : standalone_html(workspace, frame.path));
            made.push_back(saved(file));
        }
        return made;
    }
    throw Error("Export as png, pdf, svg or html.");
}

// ---- the CLI ----------------------------------------------------------------------------------------------------

std::string listing(const Snapshot& snapshot) {
    if (!snapshot.exists || snapshot.frames.empty()) return std::string(kEmptyTitle) + "\n" + kEmptyBody;
    std::string out = snapshot.folder + "/" + (snapshot.system ? " · " + snapshot.system->name + " design system" : "");
    // design-canvas.md §1: under the canvas's headings, in its order; a deck stays one line; variants last.
    const std::vector<Card> all = cards(snapshot.frames, snapshot.folder, start_frame(snapshot));
    std::set<std::string> pages;
    std::map<std::string, size_t> counts;
    for (const Card& made : all) {
        counts[made.group]++;
        if (!made.page.empty()) pages.insert(made.page);
    }
    const auto line = [](const std::string& path, int width, int height) { return "\n  " + frame_name(path) + " · " + std::to_string(width) + "×" + std::to_string(height); };
    std::string group;
    for (const Card& made : all) {
        const bool first = made.group != group, slide = made.unit() == "slide";
        group = made.group;
        if (slide) {
            if (first) out += "\n  " + frame_name(fs::path(made.path).parent_path().generic_string()) + "/ · " + count_words(counts[group], "slide") + " · " + std::to_string(made.width) + "×" + std::to_string(made.height);
            continue;
        }
        if (first) out += "\n" + group + " · " + count_words(counts[group], made.unit(), made.size.empty() ? 0 : pages.size());
        out += line(made.path, made.width, made.height);
    }
    bool heading = false;
    for (const Frame& frame : snapshot.frames) {
        if (frame.variant_of.empty()) continue;
        if (!std::exchange(heading, true)) out += "\nVariants";
        out += line(frame.path, frame.width, frame.height);
    }
    return out;
}

std::string drew_line(const Frame& frame, const std::string& picture) { return "Drew " + frame.path + " · " + frame.size() + " · picture: " + picture; }

std::vector<std::string> open_arguments(const std::string& session_file, const std::string& frame) {
    std::vector<std::string> arguments = {"--open-session", session_file};
    if (!frame.empty()) {
        arguments.push_back("--design");
        arguments.push_back(frame);
    }
    return arguments;
}

std::string app_program() {
    // MASON_AGENT names the one program to use, when it is set.
    if (const char* named = std::getenv("MASON_AGENT"); named && *named) return access(named, X_OK) == 0 ? std::string(named) : std::string();
    std::error_code failure;
    const fs::path self = fs::read_symlink("/proc/self/exe", failure);
    if (const fs::path beside = self.parent_path() / "mason-agent"; !failure && access(beside.c_str(), X_OK) == 0 && !fs::is_directory(beside, failure)) return beside.string();
    return programs::find("mason-agent");
}

std::string hand_off(SessionStore& store, Session& session, const std::string& frame_name) {
    const Snapshot snapshot = read(session.workspace);
    const Frame* frame = frame_name.empty() ? nullptr : snapshot.find(frame_name);
    if (!frame_name.empty() && !frame) throw Error("No frame named " + frame_name + " in " + snapshot.folder + "/. /design lists them.");
    const std::string program = app_program();
    if (program.empty()) throw Error("Mason Agent was not found beside mason or on PATH. Install it with mason, or set MASON_AGENT to its program.");
    store.save(session);
    // The app opens the session when it works in it, and this terminal takes it back for its next request
    // (docs/design/review-fixes.md §14).
    store.leave();
    const fs::path folder = store.home() / "hand-off";
    std::error_code failure;
    fs::create_directories(folder, failure);
    const fs::path file = folder / (session.id + ".json");
    write_file_atomic(file, transfer::export_session(session, false));
    std::vector<std::string> arguments = {program};
    for (const std::string& argument : open_arguments(file.string(), frame ? frame->path : "")) arguments.push_back(argument);
    std::vector<char*> argv;
    for (std::string& argument : arguments) argv.push_back(argument.data());
    argv.push_back(nullptr);
    const pid_t child = fork();
    if (child < 0) throw Error("Mason Agent could not be started.");
    if (child == 0) {
        // A grandchild, in its own session, so the app outlives this terminal and leaves no zombie.
        setsid();
        if (fork() != 0) _exit(0);
        const int null = open("/dev/null", O_RDWR);
        dup2(null, STDIN_FILENO);
        dup2(null, STDOUT_FILENO);
        dup2(null, STDERR_FILENO);
        execv(argv[0], argv.data());
        _exit(127);
    }
    int status = 0;
    waitpid(child, &status, 0);
    return "Opened " + (frame ? frame->name() : snapshot.folder + "/") + " in Mason Agent · this session, Design tab";
}

OpenRequest parse_open_arguments(const std::vector<std::string>& arguments) {
    OpenRequest request;
    for (size_t i = 0; i < arguments.size(); i++) {
        const std::string& argument = arguments[i];
        for (const auto& [flag, into] : {std::pair<std::string, std::string*>{"--open-session", &request.session_file}, {"--design", &request.frame}}) {
            if (argument == flag && i + 1 < arguments.size()) into->assign(arguments[++i]);
            else if (starts_with(argument, flag + "=")) into->assign(argument.substr(flag.size() + 1));
        }
    }
    return request;
}

std::string variants_hint(const std::string& frame) { return "Keep this one replaces " + frame + "; the others move to design/old/"; }

std::string tab_label(size_t frames) { return live_tab_label(frames, false); }

}  // namespace mason::design
