#include "computer.hpp"

#include <algorithm>
#include <cmath>
#include <csignal>
#include <map>
#include <sstream>
#include <thread>
#include <unistd.h>

#ifdef MASON_HAVE_ZLIB
#include <zlib.h>
#endif

namespace mason::computer {

// ---- words ----

std::string not_allowed(const std::string& app) { return app + " is not allowed this session. Call request_app_access first."; }
std::string denied(const std::string& app) { return app + " is in the user's Denied apps. Don't use it."; }
std::string view_only(const std::string& app) { return app + " is view only: Mason can look but not click or type there."; }
std::string click_only(const std::string& app) { return app + " is click only: Mason can click and scroll there, not type."; }
std::string elevated(const std::string& app) { return app + " can't be used: it runs with administrator rights."; }
std::string screen_changed(int x, int y) { return "The screen changed under (" + std::to_string(x) + ", " + std::to_string(y) + "). Take a new screenshot."; }
std::string outside(int x, int y) { return "(" + std::to_string(x) + ", " + std::to_string(y) + ") is outside the screenshot."; }
std::string ask_title(const std::string& app) { return "Let Mason use " + app + "?"; }
std::string limit_line(const App& app) {
    if (app.level == Level::View) return "View only: Mason can see " + app.name + " but not click or type.";
    if (app.level == Level::Click) return "Click only: Mason can click and scroll here, not type.";
    return "";
}
std::string strip_text(const std::string& app) { return "Mason is using " + app; }
std::string status_line(const std::string& app) { return "● Mason is using " + app + " · Esc to stop"; }
std::string used_label(const std::string& app, size_t steps) { return "Used " + (app.empty() ? std::string("the computer") : app) + " · " + std::to_string(steps) + (steps == 1 ? " step" : " steps"); }

namespace {

std::vector<std::string> list_of(const std::string& semicolons) {
    std::vector<std::string> out;
    for (const std::string& part : split(semicolons, ';', false)) {
        if (!trim(part).empty()) out.push_back(trim(part));
    }
    return out;
}

bool has(const std::vector<std::string>& items, const std::string& wanted) { return std::find(items.begin(), items.end(), wanted) != items.end(); }

std::string level_word(Level level) { return level == Level::View ? "view only" : level == Level::Click ? "click only" : "full"; }

}  // namespace

void classify(App& app, const std::string& categories, const std::string& mime_types) {
    const std::vector<std::string> kinds = list_of(categories), mimes = list_of(mime_types);
    app.level = Level::Full;
    app.warning.clear();
    if (has(kinds, "WebBrowser")) {
        app.level = Level::View;
    } else if (has(kinds, "TerminalEmulator") || has(kinds, "Development") || has(kinds, "IDE")) {
        app.level = Level::Click;
        app.warning = kWarnCommands;
    }
    if (app.warning.empty() && has(mimes, "inode/directory") && !has(kinds, "WebBrowser")) app.warning = kWarnFiles;
    if (app.warning.empty() && (has(kinds, "DesktopSettings") || (has(kinds, "Settings") && has(kinds, "System")))) app.warning = kWarnSettings;
}

// ---- settings ----

Settings Settings::load(const fs::path& home) {
    Settings settings;
    std::error_code failure;
    if (home.empty() || !fs::exists(home / "computer-use.json", failure)) return settings;
    const json value = json::parse(read_file(home / "computer-use.json"), nullptr, false);
    if (!value.is_object()) return settings;
    settings.enabled = value.value("enabled", false);
    settings.show_hidden_after = value.value("showHiddenAppsAfter", true);
    const auto entries = [&](const char* key, std::vector<Entry>& into) {
        if (!value.contains(key) || !value[key].is_array()) return;
        for (const json& item : value[key]) {
            if (item.is_object() && item.contains("id") && item["id"].is_string() && !item["id"].get<std::string>().empty()) into.push_back({item["id"].get<std::string>(), item.value("name", item["id"].get<std::string>())});
        }
    };
    entries("alwaysAllowed", settings.always_allowed);
    entries("denied", settings.denied);
    return settings;
}

void Settings::save(const fs::path& home) const {
    json value = {{"enabled", enabled}, {"alwaysAllowed", json::array()}, {"denied", json::array()}, {"showHiddenAppsAfter", show_hidden_after}};
    for (const Entry& entry : always_allowed) value["alwaysAllowed"].push_back({{"id", entry.id}, {"name", entry.name}});
    for (const Entry& entry : denied) value["denied"].push_back({{"id", entry.id}, {"name", entry.name}});
    std::error_code failure;
    fs::create_directories(home, failure);
    write_file_atomic(home / "computer-use.json", value.dump(2) + "\n");
}

bool Settings::is_always(const std::string& id) const { return std::any_of(always_allowed.begin(), always_allowed.end(), [&](const Entry& e) { return e.id == id; }); }
bool Settings::is_denied(const std::string& id) const { return std::any_of(denied.begin(), denied.end(), [&](const Entry& e) { return e.id == id; }); }

// ---- session allowances ----

namespace {
std::mutex allowances_lock;
std::map<std::string, std::vector<App>>& allowances() {
    static std::map<std::string, std::vector<App>> map;
    return map;
}
std::set<std::string>& clipboard_sessions() {
    static std::set<std::string> set;
    return set;
}
}  // namespace

void allow_for_session(const std::string& session, const App& app) {
    std::lock_guard<std::mutex> guard(allowances_lock);
    std::vector<App>& list = allowances()[session];
    if (std::none_of(list.begin(), list.end(), [&](const App& a) { return a.id == app.id; })) list.push_back(app);
}

bool allowed_for_session(const std::string& session, const std::string& app_id) {
    std::lock_guard<std::mutex> guard(allowances_lock);
    const auto found = allowances().find(session);
    return found != allowances().end() && std::any_of(found->second.begin(), found->second.end(), [&](const App& a) { return a.id == app_id; });
}

std::vector<App> session_apps(const std::string& session) {
    std::lock_guard<std::mutex> guard(allowances_lock);
    const auto found = allowances().find(session);
    return found == allowances().end() ? std::vector<App>{} : found->second;
}

void forget_session(const std::string& session) {
    std::lock_guard<std::mutex> guard(allowances_lock);
    allowances().erase(session);
    clipboard_sessions().erase(session);
}

bool clipboard_allowed(const std::string& session) {
    std::lock_guard<std::mutex> guard(allowances_lock);
    return clipboard_sessions().count(session) > 0;
}

void allow_clipboard(const std::string& session) {
    std::lock_guard<std::mutex> guard(allowances_lock);
    clipboard_sessions().insert(session);
}

// ---- pictures ----

std::string base64(const std::string& data) {
    static const char* const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string encoded;
    encoded.reserve(data.size() * 4 / 3 + 4);
    for (size_t i = 0; i < data.size(); i += 3) {
        const unsigned a = static_cast<unsigned char>(data[i]);
        const unsigned b = i + 1 < data.size() ? static_cast<unsigned char>(data[i + 1]) : 0;
        const unsigned c = i + 2 < data.size() ? static_cast<unsigned char>(data[i + 2]) : 0;
        encoded += alphabet[a >> 2];
        encoded += alphabet[((a & 3) << 4) | (b >> 4)];
        encoded += i + 1 < data.size() ? alphabet[((b & 15) << 2) | (c >> 6)] : '=';
        encoded += i + 2 < data.size() ? alphabet[c & 63] : '=';
    }
    return encoded;
}

std::string encode_png(const Image& image) {
    static uint32_t table[256];
    static bool ready = false;
    if (!ready) {
        for (uint32_t n = 0; n < 256; n++) {
            uint32_t c = n;
            for (int k = 0; k < 8; k++) c = c & 1 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        ready = true;
    }
    const auto big = [](uint32_t value) { return std::string{static_cast<char>(value >> 24), static_cast<char>(value >> 16), static_cast<char>(value >> 8), static_cast<char>(value)}; };
    const auto chunk = [&](const char* type, const std::string& data) {
        uint32_t crc = 0xFFFFFFFFu;
        for (const char c : std::string(type) + data) crc = table[(crc ^ static_cast<unsigned char>(c)) & 0xFF] ^ (crc >> 8);
        return big(static_cast<uint32_t>(data.size())) + type + data + big(crc ^ 0xFFFFFFFFu);
    };
    const int width = image.width, height = image.height;
    std::string raw;
    raw.reserve(static_cast<size_t>(height) * (static_cast<size_t>(width) * 3 + 1));
    for (int row = 0; row < height; row++) {
        raw += '\0';
        raw.append(image.rgb, static_cast<size_t>(row) * static_cast<size_t>(width) * 3, static_cast<size_t>(width) * 3);
    }
    std::string packed;
#ifdef MASON_HAVE_ZLIB
    uLongf size = compressBound(static_cast<uLong>(raw.size()));
    packed.resize(size);
    if (compress2(reinterpret_cast<Bytef*>(packed.data()), &size, reinterpret_cast<const Bytef*>(raw.data()), static_cast<uLong>(raw.size()), 6) == Z_OK) packed.resize(size);
    else packed.clear();
#endif
    if (packed.empty()) {
        // zlib with stored (uncompressed) blocks of up to 65535 bytes, then the Adler-32 of the data.
        packed = "\x78\x01";
        for (size_t at = 0; at < raw.size() || at == 0; at += 65535) {
            const size_t size = std::min<size_t>(65535, raw.size() - at);
            packed += static_cast<char>(at + size >= raw.size() ? 1 : 0);
            packed += static_cast<char>(size & 0xFF);
            packed += static_cast<char>(size >> 8);
            packed += static_cast<char>(~size & 0xFF);
            packed += static_cast<char>((~size >> 8) & 0xFF);
            packed.append(raw, at, size);
            if (raw.empty()) break;
        }
        uint32_t a = 1, b = 0;
        for (const char c : raw) { a = (a + static_cast<unsigned char>(c)) % 65521; b = (b + a) % 65521; }
        packed += big((b << 16) | a);
    }
    std::string header = big(static_cast<uint32_t>(width)) + big(static_cast<uint32_t>(height));
    header += std::string("\x08\x02\x00\x00\x00", 5);  // 8 bits a channel, RGB, no interlace
    return std::string("\x89PNG\r\n\x1a\n", 8) + chunk("IHDR", header) + chunk("IDAT", packed) + chunk("IEND", "");
}

Image fit(const Image& image, int width, int height) {
    if (image.width <= 0 || image.height <= 0) return image;
    const double scale = std::min({1.0, static_cast<double>(width) / image.width, static_cast<double>(height) / image.height});
    if (scale >= 1.0) return image;
    Image out;
    out.width = std::max(1, static_cast<int>(std::lround(image.width * scale)));
    out.height = std::max(1, static_cast<int>(std::lround(image.height * scale)));
    out.rgb.resize(static_cast<size_t>(out.width) * out.height * 3);
    // Each output pixel is the mean of the source pixels it covers (a box filter), so text stays readable.
    for (int y = 0; y < out.height; y++) {
        const int y0 = y * image.height / out.height, y1 = std::max(y0 + 1, (y + 1) * image.height / out.height);
        for (int x = 0; x < out.width; x++) {
            const int x0 = x * image.width / out.width, x1 = std::max(x0 + 1, (x + 1) * image.width / out.width);
            unsigned long sum[3] = {0, 0, 0};
            for (int sy = y0; sy < y1; sy++) {
                const unsigned char* row = reinterpret_cast<const unsigned char*>(image.rgb.data()) + (static_cast<size_t>(sy) * image.width + x0) * 3;
                for (int sx = x0; sx < x1; sx++, row += 3) {
                    sum[0] += row[0];
                    sum[1] += row[1];
                    sum[2] += row[2];
                }
            }
            const unsigned long count = static_cast<unsigned long>((y1 - y0) * (x1 - x0));
            char* to = out.rgb.data() + (static_cast<size_t>(y) * out.width + x) * 3;
            for (int c = 0; c < 3; c++) to[c] = static_cast<char>(sum[c] / count);
        }
    }
    return out;
}

Image crop(const Image& image, int x, int y, int width, int height) {
    x = std::clamp(x, 0, image.width);
    y = std::clamp(y, 0, image.height);
    width = std::clamp(width, 0, image.width - x);
    height = std::clamp(height, 0, image.height - y);
    Image out{width, height, {}};
    out.rgb.reserve(static_cast<size_t>(width) * height * 3);
    for (int row = y; row < y + height; row++) out.rgb.append(image.rgb, (static_cast<size_t>(row) * image.width + x) * 3, static_cast<size_t>(width) * 3);
    return out;
}

double patch_difference(const Image& a, const Image& b, int x, int y) {
    if (a.width != b.width || a.height != b.height || a.width == 0) return 255;
    const int left = std::max(0, x - 32), top = std::max(0, y - 32), right = std::min(a.width, x + 32), bottom = std::min(a.height, y + 32);
    unsigned long long total = 0, count = 0;
    for (int row = top; row < bottom; row++) {
        for (int col = left; col < right; col++) {
            const size_t at = (static_cast<size_t>(row) * a.width + col) * 3;
            for (int c = 0; c < 3; c++) total += static_cast<unsigned long long>(std::abs(static_cast<int>(static_cast<unsigned char>(a.rgb[at + c])) - static_cast<int>(static_cast<unsigned char>(b.rgb[at + c]))));
            count += 3;
        }
    }
    return count == 0 ? 0 : static_cast<double>(total) / static_cast<double>(count);
}

// ---- keys ----

std::vector<std::string> keysyms(const std::string& chord) {
    static const std::map<std::string, std::string> names = {
        {"ctrl", "Control_L"}, {"control", "Control_L"}, {"cmd", "Control_L"}, {"command", "Control_L"}, {"alt", "Alt_L"}, {"option", "Alt_L"},
        {"shift", "Shift_L"}, {"super", "Super_L"}, {"win", "Super_L"}, {"meta", "Super_L"}, {"windows", "Super_L"},
        {"return", "Return"}, {"enter", "Return"}, {"tab", "Tab"}, {"escape", "Escape"}, {"esc", "Escape"}, {"space", "space"},
        {"backspace", "BackSpace"}, {"delete", "Delete"}, {"del", "Delete"}, {"insert", "Insert"}, {"home", "Home"}, {"end", "End"},
        {"pageup", "Prior"}, {"page_up", "Prior"}, {"prior", "Prior"}, {"pagedown", "Next"}, {"page_down", "Next"}, {"next", "Next"},
        {"up", "Up"}, {"down", "Down"}, {"left", "Left"}, {"right", "Right"}, {"menu", "Menu"}, {"print", "Print"},
        {"minus", "minus"}, {"plus", "plus"}, {"equal", "equal"}, {"comma", "comma"}, {"period", "period"}, {"slash", "slash"},
    };
    std::vector<std::string> out;
    std::string rest = trim(chord);
    // "ctrl++" is ctrl and plus.
    std::vector<std::string> parts;
    std::string part;
    for (size_t i = 0; i < rest.size(); i++) {
        if (rest[i] == '+' && !part.empty()) { parts.push_back(part); part.clear(); }
        else part += rest[i];
    }
    if (!part.empty()) parts.push_back(part);
    for (const std::string& raw : parts) {
        const std::string word = trim(raw);
        if (word.empty()) continue;
        const std::string lower = to_lower(word);
        if (const auto found = names.find(lower); found != names.end()) out.push_back(found->second);
        else if (lower.size() >= 2 && lower[0] == 'f' && std::all_of(lower.begin() + 1, lower.end(), [](unsigned char c) { return std::isdigit(c); }) && std::stoi(lower.substr(1)) >= 1 && std::stoi(lower.substr(1)) <= 24) out.push_back("F" + lower.substr(1));
        else if (utf8_length(word) == 1) out.push_back(word.size() == 1 && std::isalpha(static_cast<unsigned char>(word[0])) ? std::string(1, static_cast<char>(std::tolower(word[0]))) : word);
        else out.push_back(word);  // an X keysym name as given ("KP_Enter", "XF86AudioPlay")
    }
    if (out.empty()) throw Error("key needs a key name such as \"Return\" or \"ctrl+s\".");
    return out;
}

std::string key_label(const std::string& chord) {
    static const std::map<std::string, std::string> names = {{"ctrl", "Ctrl"}, {"control", "Ctrl"}, {"cmd", "Ctrl"}, {"command", "Ctrl"}, {"alt", "Alt"}, {"shift", "Shift"}, {"super", "Super"},
                                                             {"win", "Super"}, {"meta", "Super"}, {"esc", "Escape"}, {"enter", "Return"}};
    std::vector<std::string> out;
    for (const std::string& raw : split(chord, '+', false)) {
        const std::string word = trim(raw), lower = to_lower(word);
        if (const auto found = names.find(lower); found != names.end()) out.push_back(found->second);
        else if (word.size() == 1) out.push_back(std::string(1, static_cast<char>(std::toupper(static_cast<unsigned char>(word[0])))));
        else out.push_back(word.empty() ? word : std::string(1, static_cast<char>(std::toupper(static_cast<unsigned char>(word[0])))) + word.substr(1));
    }
    return join(out, "+");
}

// ---- tools ----

std::vector<ToolSpec> tools(bool enabled, bool plan) {
    if (!enabled) return {};
    const json point = {{"type", "array"}, {"items", {{"type", "integer"}}}, {"minItems", 2}, {"maxItems", 2}};
    std::vector<std::string> actions = {"screenshot", "zoom", "left_click", "right_click", "middle_click", "double_click", "triple_click", "left_click_drag", "mouse_move", "left_mouse_down",
                                        "left_mouse_up", "scroll", "type", "key", "hold_key", "wait", "cursor_position", "switch_display", "read_clipboard", "write_clipboard"};
    if (plan) actions = {"screenshot", "zoom", "cursor_position", "switch_display"};
    const json action = {{"type", "object"},
                         {"properties",
                          {{"action", {{"type", "string"}, {"enum", actions}}},
                           {"coordinate", point},
                           {"start_coordinate", point},
                           {"region", {{"type", "array"}, {"items", {{"type", "integer"}}}, {"minItems", 4}, {"maxItems", 4}}},
                           {"modifiers", {{"type", "string"}}},
                           {"scroll_direction", {{"type", "string"}, {"enum", {"up", "down", "left", "right"}}}},
                           {"scroll_amount", {{"type", "integer"}, {"minimum", 1}, {"maximum", 20}}},
                           {"text", {{"type", "string"}}},
                           {"repeat", {{"type", "integer"}, {"minimum", 1}, {"maximum", 100}}},
                           {"duration", {{"type", "number"}, {"minimum", 0}, {"maximum", 10}}},
                           {"display", {{"type", "integer"}}},
                           {"target", {{"type", "string"}}}}},
                         {"required", {"action"}}};
    const auto schema = [](json properties, std::vector<std::string> required) {
        return json{{"type", "object"}, {"properties", std::move(properties)}, {"required", std::move(required)}, {"additionalProperties", false}};
    };
    std::vector<ToolSpec> list = {
        {"computer", "See the screen and use apps the user allowed: click, type, press keys, scroll. Coordinates are pixels of the latest screenshot.",
         schema({{"actions", {{"type", "array"}, {"items", action}, {"minItems", 1}, {"maxItems", 16}}}}, {"actions"})},
        {"app_find", "List or find controls of an allowed app, with their centre in screenshot pixels.", schema({{"app", {{"type", "string"}}}, {"query", {{"type", "string"}}}}, {"app"})},
    };
    if (!plan) list.push_back({"app_act", "Press or set a control from the latest app_find.", schema({{"id", {{"type", "string"}}}, {"operation", {{"type", "string"}, {"enum", {"press", "set"}}}}, {"value", {{"type", "string"}}}}, {"id", "operation"})});
    list.push_back({"request_app_access", "Ask the user to let you use one app. Call it before the first action in an app.", schema({{"app", {{"type", "string"}}}, {"reason", {{"type", "string"}}}}, {"app", "reason"})});
    return list;
}

bool is_tool(const std::string& name) { return name == "computer" || name == "app_find" || name == "app_act" || name == "request_app_access"; }

// ---- the lock ----

namespace {
bool alive(int pid) { return pid > 0 && (::kill(pid, 0) == 0 || errno == EPERM); }
}  // namespace

std::optional<Lock> lock_holder(const fs::path& home) {
    std::error_code failure;
    if (!fs::exists(home / "computer-use.lock", failure)) return std::nullopt;
    const json value = json::parse(read_file(home / "computer-use.lock"), nullptr, false);
    if (!value.is_object()) return std::nullopt;
    Lock lock{value.value("pid", 0), value.value("session", "")};
    // A crash frees it: a lock whose process is gone is no one's.
    if (!alive(lock.pid)) return std::nullopt;
    return lock;
}

bool take_lock(const fs::path& home, const std::string& session) {
    if (const std::optional<Lock> held = lock_holder(home); held && !(held->pid == static_cast<int>(getpid()) && held->session == session)) return false;
    std::error_code failure;
    fs::create_directories(home, failure);
    write_file_atomic(home / "computer-use.lock", json{{"pid", static_cast<int>(getpid())}, {"session", session}}.dump() + "\n");
    return true;
}

void release_lock(const fs::path& home, const std::string& session) {
    if (const std::optional<Lock> held = lock_holder(home); held && held->pid == static_cast<int>(getpid()) && held->session == session) {
        std::error_code failure;
        fs::remove(home / "computer-use.lock", failure);
    }
}

void ask_holder_to_stop(const fs::path& home) {
    if (const std::optional<Lock> held = lock_holder(home)) write_file_atomic(home / "computer-use.stop", held->session + "\n");
}

bool stop_asked(const fs::path& home, const std::string& session) {
    std::error_code failure;
    if (!fs::exists(home / "computer-use.stop", failure)) return false;
    if (trim(read_file(home / "computer-use.stop")) != session) return false;
    fs::remove(home / "computer-use.stop", failure);
    return true;
}

// ---- the seer ----

json ModelSeer::ask(const std::string& png, const std::string& prompt, const json& schema, const CancelToken& cancel) {
    const json content = json::array({{{"type", "text"}, {"text", prompt}}, {{"type", "image_url"}, {"image_url", {{"url", "data:image/png;base64," + base64(png)}}}}});
    const json body = {{"model", endpoint_.model}, {"stream", false}, {"temperature", 0}, {"max_tokens", 600},
                       {"response_format", {{"type", "json_schema"}, {"json_schema", {{"name", "answer"}, {"strict", true}, {"schema", schema}}}}},
                       {"messages", json::array({{{"role", "user"}, {"content", content}}})}};
    std::vector<std::string> headers = {"Content-Type: application/json", "X-Mason-Purpose: computer-use"};
    if (!endpoint_.key.empty()) headers.push_back("Authorization: Bearer " + endpoint_.key);
    const HttpResponse reply = http_send("POST", validated_endpoint(endpoint_.url) + "v1/chat/completions", headers, body.dump(), 300, 8 * 1024 * 1024, nullptr, cancel);
    if (reply.status != 200) throw Error("The visual model could not look at the screenshot (HTTP " + std::to_string(reply.status) + ").");
    const json answer = json::parse(reply.body, nullptr, false);
    if (!answer.is_object() || !answer.contains("choices") || !answer["choices"].is_array() || answer["choices"].empty() || !answer["choices"][0].is_object() ||
        !answer["choices"][0].contains("message") || !answer["choices"][0]["message"].is_object() || !answer["choices"][0]["message"].contains("content") || !answer["choices"][0]["message"]["content"].is_string()) {
        throw Error("The visual model did not answer about the screenshot.");
    }
    const json parsed = json::parse(answer["choices"][0]["message"]["content"].get<std::string>(), nullptr, false);
    if (!parsed.is_object()) throw Error("The visual model did not answer in the form asked for.");
    return parsed;
}

std::string ModelSeer::describe(const std::string& png, int width, int height, const CancelToken& cancel) {
    const json schema = {{"type", "object"}, {"properties", {{"description", {{"type", "string"}}}}}, {"required", {"description"}}, {"additionalProperties", false}};
    const json answer = ask(png, "This is a screenshot, " + std::to_string(width) + " by " + std::to_string(height) + " pixels, (0, 0) at the top left. Describe what is on the screen for someone who must operate it without seeing it: the windows, their controls and text, and roughly where each is in pixels.", schema, cancel);
    return utf8_prefix(answer.value("description", ""), 4000);
}

std::optional<std::pair<int, int>> ModelSeer::locate(const std::string& png, int width, int height, const std::string& target, const CancelToken& cancel) {
    const json schema = {{"type", "object"}, {"properties", {{"found", {{"type", "boolean"}}}, {"x", {{"type", "integer"}}}, {"y", {{"type", "integer"}}}}}, {"required", {"found", "x", "y"}}, {"additionalProperties", false}};
    const json answer = ask(png, "This is a screenshot, " + std::to_string(width) + " by " + std::to_string(height) + " pixels, (0, 0) at the top left. Find: " + target + ". Give the pixel at its centre, or found false when it is not on the screen.", schema, cancel);
    if (!answer.value("found", false) || !answer.contains("x") || !answer.contains("y") || !answer["x"].is_number() || !answer["y"].is_number()) return std::nullopt;
    return std::make_pair(answer["x"].get<int>(), answer["y"].get<int>());
}

// ---- the run ----

namespace {

/// A refusal or a failure of one action, said in the §11.3 words.
struct Refused : Error {
    using Error::Error;
};

std::optional<std::pair<int, int>> point_of(const json& action, const char* key) {
    if (!action.contains(key) || !action[key].is_array() || action[key].size() != 2 || !action[key][0].is_number() || !action[key][1].is_number()) return std::nullopt;
    return std::make_pair(static_cast<int>(std::lround(action[key][0].get<double>())), static_cast<int>(std::lround(action[key][1].get<double>())));
}

std::string text_of(const json& action, const char* key) { return action.contains(key) && action[key].is_string() ? action[key].get<std::string>() : std::string(); }

int whole(const json& action, const char* key, int fallback) {
    if (!action.contains(key) || !action[key].is_number()) return fallback;
    return static_cast<int>(std::lround(action[key].get<double>()));
}

const std::set<std::string> kLooking = {"screenshot", "zoom", "cursor_position", "switch_display"};
const std::set<std::string> kClicks = {"left_click", "right_click", "middle_click", "double_click", "triple_click"};

}  // namespace

Run::Run(std::shared_ptr<Driver> driver, fs::path home, std::string session, Ask ask, std::function<void(const std::string&)> using_app)
    : driver_(std::move(driver)), home_(std::move(home)), session_(std::move(session)), ask_(std::move(ask)), using_(std::move(using_app)) {
    settings_ = Settings::load(home_);
    if (driver_) driver_->set_home(home_);
}

Run::~Run() {
    try {
        finish();
    } catch (const std::exception&) {
    }
}

bool Run::allowed(const App& app) const {
    if (app.mason || settings_.is_denied(app.id)) return false;
    return settings_.is_always(app.id) || allowed_for_session(session_, app.id);
}

bool Run::shows(const App& app) const { return allowed(app); }

void Run::tell(const std::string& app) {
    if (app.empty() || app == strip_app_) return;
    strip_app_ = app;
    if (using_) using_(app);
}

void Run::start() {
    if (started_) return;
    started_ = true;
    settings_ = Settings::load(home_);
    // Only allowed apps show (§3): the others are minimised now and shown again when the request ends.
    hidden_ = driver_->hide_except([this](const App& app) { return app.mason || allowed(app); });
    const auto escaped = escaped_;
    const std::function<void()> stop = on_escape;
    watching_ = driver_->watch_escape([escaped, stop] {
        escaped->store(true);
        if (stop) stop();
    });
}

void Run::finish() {
    if (!started_) return;
    started_ = false;
    if (watching_) driver_->unwatch_escape();
    watching_ = false;
    if (hidden_ && Settings::load(home_).show_hidden_after) driver_->restore();
    hidden_ = false;
    if (!strip_app_.empty() && using_) using_("");
    strip_app_.clear();
}

Image Run::capture_frame() {
    if (displays_.empty()) displays_ = driver_->displays();
    if (displays_.empty()) throw Error("No display was found to take a screenshot of.");
    if (display_ >= displays_.size()) display_ = 0;
    const Display& display = displays_[display_];
    const Image physical = driver_->capture(display, [this](const App& app) { return shows(app); });
    const Image fitted = fit(physical, 1280, 800);
    scale_ = physical.width > 0 ? static_cast<double>(fitted.width) / physical.width : 1;
    return fitted;
}

std::pair<int, int> Run::to_screen(int x, int y) const {
    const Display& display = displays_[display_];
    return {display.x + static_cast<int>(std::lround(x / scale_)), display.y + static_cast<int>(std::lround(y / scale_))};
}

std::pair<int, int> Run::to_frame(int x, int y) const {
    if (displays_.empty()) return {x, y};
    const Display& display = displays_[display_];
    return {static_cast<int>(std::lround((x - display.x) * scale_)), static_cast<int>(std::lround((y - display.y) * scale_))};
}

std::string Run::save_shot(const std::string& png) {
    if (shots_folder.empty()) return "";
    std::error_code failure;
    fs::create_directories(shots_folder, failure);
    for (int n = 1; n < 100000; n++) {
        char name[32];
        std::snprintf(name, sizeof name, "shot-%04d.png", n);
        const fs::path path = shots_folder / name;
        if (fs::exists(path, failure)) continue;
        write_file_atomic(path, png);
        last_shot = path.string();
        return last_shot;
    }
    return "";
}

Outcome Run::computer(const json& arguments, bool plan, bool images, Seer* seer, const CancelToken& cancel) {
    Outcome out;
    settings_ = Settings::load(home_);
    if (!settings_.enabled) {
        out.text = kOff;
        out.steps.push_back(std::string("✕ ") + kOff);
        out.failed = 1;
        return out;
    }
    if (!arguments.is_object() || !arguments.contains("actions") || !arguments["actions"].is_array() || arguments["actions"].empty() || arguments["actions"].size() > 16) {
        throw Error("computer needs actions: a list of 1 to 16 actions, each like {\"action\": \"screenshot\"}.");
    }
    if (const std::string problem = driver_->unavailable(); !problem.empty()) throw Error(problem);
    // One session at a time (§4.5).
    if (!take_lock(home_, session_)) {
        const int choice = ask_ ? ask_(kBusy, "", {"Wait", "Stop it and continue"}) : -1;
        if (choice == 1) ask_holder_to_stop(home_);
        bool got = false;
        if (choice == 0 || choice == 1) {
            for (int tries = 0; tries < 600 && !(cancel && cancel->load()); tries++) {
                if ((got = take_lock(home_, session_))) break;
                std::this_thread::sleep_for(std::chrono::milliseconds(200));
            }
        }
        if (!got) {
            out.text = kBusy;
            out.steps.push_back(std::string("✕ ") + kBusy);
            out.busy = true;
            out.failed = 1;
            return out;
        }
    }
    start();
    const json& actions = arguments["actions"];
    std::vector<std::string> lines;
    bool stop = false;
    std::string picture_png;
    Image picture;
    std::string front;
    for (size_t i = 0; i < actions.size(); i++) {
        const json& action = actions[i];
        const std::string name = action.is_object() ? text_of(action, "action") : "";
        std::string head = std::to_string(i + 1) + ". " + (name.empty() ? "action" : name);
        if (stop) {
            lines.push_back(head + ": not run (an earlier action failed)");
            continue;
        }
        if (escaped_->load() || stop_asked(home_, session_) || (cancel && cancel->load())) {
            escaped_->store(true);
            out.stopped = true;
            lines.push_back(head + ": failed — " + kStopped);
            out.steps.push_back(std::string("✕ ") + kStopped);
            out.failed++;
            stop = true;
            continue;
        }
        std::string where;
        try {
            if (name.empty()) throw Refused("Each action needs an action name.");
            if (plan && !kLooking.count(name)) throw Refused("At Plan Mason can look but not act. Ask the user for an access level that can change things.");
            // A point the model names: a coordinate of the latest screenshot, or a target the visual model finds.
            const auto point = [&](const char* key) -> std::pair<int, int> {
                std::optional<std::pair<int, int>> at = point_of(action, key);
                const std::string target = text_of(action, "target");
                if (!at && !target.empty()) {
                    if (images) throw Refused("Give a coordinate from the screenshot; target is only for models that do not read images.");
                    if (!seer) throw Refused("No visual model is set, so a target can't be found. Use app_find and app_act, or keys.");
                    if (frame_.width == 0) frame_ = capture_frame();
                    at = seer->locate(encode_png(frame_), frame_.width, frame_.height, target, cancel);
                    if (!at) throw Refused("The visual model did not find " + target + " on the screen.");
                }
                if (!at) throw Refused(name + " needs a coordinate [x, y].");
                if (frame_.width == 0) throw Refused("Take a screenshot first; coordinates are pixels of the latest screenshot.");
                if (at->first < 0 || at->second < 0 || at->first >= frame_.width || at->second >= frame_.height) throw Refused(outside(at->first, at->second));
                return *at;
            };
            // The checks before acting at a point (§11.5): the app there, its level, the patch.
            const auto check_point = [&](int x, int y, bool needs_full, bool patch) -> App {
                const auto [sx, sy] = to_screen(x, y);
                const std::optional<App> app = driver_->app_at(sx, sy);
                if (!app) throw Refused("No app is at (" + std::to_string(x) + ", " + std::to_string(y) + ").");
                if (app->mason) throw Refused(kMasonItself);
                where = app->name;  // a refusal names the app too: "1. left_click in Terminal: failed — …"
                if (app->elevated) throw Refused(elevated(app->name));
                if (settings_.is_denied(app->id)) throw Refused(denied(app->name));
                if (!allowed(*app)) throw Refused(not_allowed(app->name));
                if (app->level == Level::View && name != "mouse_move") throw Refused(view_only(app->name));
                if (app->level == Level::Click && needs_full) throw Refused(click_only(app->name));
                if (patch) {
                    const Image now = capture_frame();
                    if (patch_difference(frame_, now, x, y) > 12.0) throw Refused(screen_changed(x, y));
                }
                where = app->name;
                tell(app->name);
                return *app;
            };
            const auto check_focus = [&](bool typing) -> App {
                const std::optional<App> app = driver_->focused();
                if (!app) throw Refused("No app has the keyboard focus. Click into the app first.");
                if (app->mason) throw Refused(kMasonItself);
                where = app->name;  // a refusal names the app too: "1. left_click in Terminal: failed — …"
                if (app->elevated) throw Refused(elevated(app->name));
                if (settings_.is_denied(app->id)) throw Refused(denied(app->name));
                if (!allowed(*app)) throw Refused(not_allowed(app->name));
                if (app->level == Level::View) throw Refused(view_only(app->name));
                if (app->level == Level::Click) throw Refused(click_only(app->name));
                if (typing && driver_->focus_is_password()) throw Refused(kPassword);
                where = app->name;
                tell(app->name);
                return *app;
            };
            const auto with_modifiers = [&](const std::function<void()>& work) {
                const std::string modifiers = text_of(action, "modifiers");
                const std::vector<std::string> held = modifiers.empty() ? std::vector<std::string>{} : keysyms(modifiers);
                for (const std::string& key : held) driver_->key(key, true);
                try {
                    work();
                } catch (...) {
                    for (auto it = held.rbegin(); it != held.rend(); ++it) driver_->key(*it, false);
                    throw;
                }
                for (auto it = held.rbegin(); it != held.rend(); ++it) driver_->key(*it, false);
            };
            const auto clicked_name = [&](int x, int y) {
                const auto [sx, sy] = to_screen(x, y);
                const std::string named = trim(driver_->name_at(sx, sy));
                return named.empty() || utf8_length(named) > 60 ? "at (" + std::to_string(x) + ", " + std::to_string(y) + ")" : named;
            };
            std::string step;
            if (name == "screenshot") {
                frame_ = capture_frame();
                picture = frame_;
                step = "Took a screenshot";
            } else if (name == "zoom") {
                if (!action.contains("region") || !action["region"].is_array() || action["region"].size() != 4) throw Refused("zoom needs a region [x0, y0, x1, y1].");
                if (frame_.width == 0) frame_ = capture_frame();
                int r[4];
                for (int k = 0; k < 4; k++) {
                    if (!action["region"][k].is_number()) throw Refused("zoom needs a region [x0, y0, x1, y1].");
                    r[k] = static_cast<int>(std::lround(action["region"][k].get<double>()));
                }
                if (r[2] <= r[0] || r[3] <= r[1]) throw Refused("The region's second corner must be right of and below the first.");
                if (r[0] < 0 || r[1] < 0) throw Refused(outside(r[0], r[1]));
                if (r[2] > frame_.width || r[3] > frame_.height) throw Refused(outside(r[2], r[3]));
                const Display& display = displays_[display_];
                const Image physical = driver_->capture(display, [this](const App& app) { return shows(app); });
                const Image part = crop(physical, static_cast<int>(r[0] / scale_), static_cast<int>(r[1] / scale_), static_cast<int>((r[2] - r[0]) / scale_), static_cast<int>((r[3] - r[1]) / scale_));
                picture = fit(part, 1280, 800);
                step = "Zoomed in";
            } else if (kClicks.count(name)) {
                const auto [x, y] = point("coordinate");
                const bool needs_full = name == "right_click" || name == "middle_click" || !text_of(action, "modifiers").empty();
                check_point(x, y, needs_full, true);
                const auto [sx, sy] = to_screen(x, y);
                const std::string named = clicked_name(x, y);
                const int button = name == "right_click" ? 3 : name == "middle_click" ? 2 : 1;
                const int times = name == "double_click" ? 2 : name == "triple_click" ? 3 : 1;
                with_modifiers([&] {
                    driver_->move(sx, sy);
                    std::this_thread::sleep_for(std::chrono::milliseconds(30));
                    for (int t = 0; t < times; t++) {
                        driver_->button(button, true);
                        driver_->button(button, false);
                        std::this_thread::sleep_for(std::chrono::milliseconds(40));
                    }
                });
                head += " (" + std::to_string(x) + ", " + std::to_string(y) + ")";
                step = std::string(name == "right_click" ? "Right-clicked " : name == "middle_click" ? "Middle-clicked " : name == "double_click" ? "Double-clicked " : name == "triple_click" ? "Triple-clicked " : "Clicked ") + named;
            } else if (name == "left_click_drag") {
                const auto start_at = point("start_coordinate");
                const auto end_at = point("coordinate");
                const App app = check_point(start_at.first, start_at.second, true, true);
                const auto [sx, sy] = to_screen(start_at.first, start_at.second);
                const auto [ex, ey] = to_screen(end_at.first, end_at.second);
                driver_->move(sx, sy);
                driver_->button(1, true);
                for (int k = 1; k <= 10; k++) {
                    driver_->move(sx + (ex - sx) * k / 10, sy + (ey - sy) * k / 10);
                    std::this_thread::sleep_for(std::chrono::milliseconds(15));
                }
                driver_->button(1, false);
                head += " (" + std::to_string(start_at.first) + ", " + std::to_string(start_at.second) + ") to (" + std::to_string(end_at.first) + ", " + std::to_string(end_at.second) + ")";
                step = "Dragged on " + app.name;
            } else if (name == "mouse_move") {
                const auto [x, y] = point("coordinate");
                check_point(x, y, false, false);
                const auto [sx, sy] = to_screen(x, y);
                driver_->move(sx, sy);
                head += " (" + std::to_string(x) + ", " + std::to_string(y) + ")";
                step = "Pointed at " + clicked_name(x, y);
            } else if (name == "left_mouse_down" || name == "left_mouse_up") {
                std::optional<std::pair<int, int>> at = point_of(action, "coordinate");
                if (!at) {
                    const auto [px, py] = driver_->pointer();
                    at = to_frame(px, py);
                }
                if (frame_.width == 0) throw Refused("Take a screenshot first; coordinates are pixels of the latest screenshot.");
                if (at->first < 0 || at->second < 0 || at->first >= frame_.width || at->second >= frame_.height) throw Refused(outside(at->first, at->second));
                check_point(at->first, at->second, true, name == "left_mouse_down");
                const auto [sx, sy] = to_screen(at->first, at->second);
                driver_->move(sx, sy);
                driver_->button(1, name == "left_mouse_down");
                step = name == "left_mouse_down" ? "Pressed the mouse button" : "Released the mouse button";
            } else if (name == "scroll") {
                const auto [x, y] = point("coordinate");
                const std::string direction = text_of(action, "scroll_direction");
                if (direction != "up" && direction != "down" && direction != "left" && direction != "right") throw Refused("scroll needs scroll_direction: up, down, left or right.");
                const int amount = std::clamp(whole(action, "scroll_amount", 3), 1, 20);
                check_point(x, y, !text_of(action, "modifiers").empty(), true);
                const auto [sx, sy] = to_screen(x, y);
                with_modifiers([&] {
                    driver_->move(sx, sy);
                    driver_->wheel(direction, amount);
                });
                head += " " + direction + " (" + std::to_string(x) + ", " + std::to_string(y) + ")";
                step = "Scrolled " + direction;
            } else if (name == "type") {
                const std::string text = text_of(action, "text");
                if (text.empty() || utf8_length(text) > 4000) throw Refused("type needs text of up to 4,000 characters.");
                check_focus(true);
                driver_->type(text);
                step = "Typed " + (utf8_length(text) > 40 ? utf8_prefix(text, 40) + "…" : text);
                step = replace_all(step, "\n", "⏎");
            } else if (name == "key" || name == "hold_key") {
                const std::string chord = text_of(action, "text");
                const std::vector<std::string> keys = keysyms(chord);
                head += " " + chord;
                check_focus(false);
                if (name == "key") {
                    const int repeat = std::clamp(whole(action, "repeat", 1), 1, 100);
                    for (int r = 0; r < repeat; r++) {
                        for (const std::string& key : keys) driver_->key(key, true);
                        for (auto it = keys.rbegin(); it != keys.rend(); ++it) driver_->key(*it, false);
                    }
                    step = "Pressed " + key_label(chord) + (repeat > 1 ? " ×" + std::to_string(repeat) : "");
                } else {
                    const double seconds = action.contains("duration") && action["duration"].is_number() ? std::clamp(action["duration"].get<double>(), 0.0, 10.0) : 1.0;
                    for (const std::string& key : keys) driver_->key(key, true);
                    std::this_thread::sleep_for(std::chrono::milliseconds(static_cast<int>(seconds * 1000)));
                    for (auto it = keys.rbegin(); it != keys.rend(); ++it) driver_->key(*it, false);
                    step = "Held " + key_label(chord);
                }
            } else if (name == "wait") {
                const double seconds = action.contains("duration") && action["duration"].is_number() ? std::clamp(action["duration"].get<double>(), 0.0, 10.0) : 1.0;
                for (int waited = 0; waited < static_cast<int>(seconds * 10) && !escaped_->load() && !(cancel && cancel->load()); waited++) std::this_thread::sleep_for(std::chrono::milliseconds(100));
                frame_ = capture_frame();
                picture = frame_;
                std::ostringstream shown;
                shown << seconds;
                step = "Waited " + shown.str() + " s";
            } else if (name == "cursor_position") {
                if (frame_.width == 0) frame_ = capture_frame();
                const auto [px, py] = driver_->pointer();
                const auto [fx, fy] = to_frame(px, py);
                head += " (" + std::to_string(fx) + ", " + std::to_string(fy) + ")";
                step = "Read where the pointer is";
            } else if (name == "switch_display") {
                if (displays_.empty()) displays_ = driver_->displays();
                const int wanted = whole(action, "display", 0);
                if (wanted < 1 || wanted > static_cast<int>(displays_.size())) throw Refused("There is no display " + std::to_string(wanted) + "; this computer has " + std::to_string(displays_.size()) + ".");
                display_ = static_cast<size_t>(wanted - 1);
                frame_ = {};
                head += " " + std::to_string(wanted);
                step = "Switched to display " + std::to_string(wanted);
            } else if (name == "read_clipboard") {
                if (!clipboard_allowed(session_)) {
                    const int choice = ask_ ? ask_(kClipboardAsk, "", {"Allow", "Deny"}) : -1;
                    if (choice != 0) throw Refused("The user did not let Mason read the clipboard.");
                    allow_clipboard(session_);
                }
                const std::string text = driver_->read_clipboard();
                head += ": “" + utf8_prefix(text, 4000) + "”";
                step = "Read the clipboard";
            } else if (name == "write_clipboard") {
                bool full = false;
                for (const App& app : session_apps(session_)) full = full || app.level == Level::Full;
                for (const Settings::Entry& entry : settings_.always_allowed) {
                    if (full) break;
                    const std::optional<App> app = driver_->find_app(entry.id);
                    full = app && app->level == Level::Full;
                }
                if (!full) throw Refused("Writing the clipboard needs at least one app allowed at Full.");
                const std::string text = text_of(action, "text");
                if (utf8_length(text) > 4000) throw Refused("write_clipboard takes text of up to 4,000 characters.");
                driver_->write_clipboard(text);
                step = "Copied text to the clipboard";
            } else {
                throw Refused("Unknown action " + name + ".");
            }
            lines.push_back(head + (where.empty() ? "" : " in " + where) + ": done");
            out.steps.push_back(step);
            out.done++;
            if (!where.empty()) out.app = where;
            // Give the app a moment to draw what the action did before the next action or picture.
            if (!kLooking.count(name) && name != "wait") std::this_thread::sleep_for(std::chrono::milliseconds(120));
        } catch (const std::exception& error) {
            lines.push_back(head + (where.empty() ? "" : " in " + where) + ": failed — " + error.what());
            out.steps.push_back(std::string("✕ ") + error.what());
            out.failed++;
            stop = true;
        }
    }
    // The result ends with a screenshot unless the last action was a screenshot, zoom or cursor_position (§1).
    const std::string last = text_of(actions.back(), "action");
    try {
        if (picture.width == 0 && last != "cursor_position") {
            frame_ = capture_frame();
            picture = frame_;
        }
        if (const std::optional<App> app = driver_->focused()) {
            front = app->mason ? "" : app->name;
            // Looking at an allowed app counts as using it, for the strip.
            if (!app->mason && strip_app_.empty() && allowed(*app)) tell(app->name);
        }
    } catch (const std::exception& error) {
        lines.push_back(std::string("The screenshot could not be taken: ") + error.what());
    }
    release_lock(home_, session_);
    if (out.app.empty()) out.app = !strip_app_.empty() ? strip_app_ : front;
    if (out.app.empty()) {
        // Mason's own window in front: the step still belongs to the app this session was last allowed.
        const std::vector<App> apps = session_apps(session_);
        if (!apps.empty()) out.app = apps.back().name;
    }
    std::string text = join(lines, "\n");
    if (picture.width > 0) {
        out.png = encode_png(picture);
        out.width = picture.width;
        out.height = picture.height;
        save_shot(out.png);
        text += "\nScreen " + std::to_string(frame_.width) + "×" + std::to_string(frame_.height) + " (display " + std::to_string(display_ + 1) + " of " + std::to_string(std::max<size_t>(1, displays_.size())) + ")." +
                (front.empty() ? "" : " Front app: " + front + ".");
        if (!images) {
            // A model that does not read images gets the controls of the app in front and the visual model's words (§1).
            if (const std::optional<App> app = driver_->focused(); app && allowed(*app)) {
                try {
                    json query = {{"app", app->name}};
                    text += "\n" + find(query);
                } catch (const std::exception&) {
                }
            }
            if (seer) {
                try {
                    text += "\nWhat the screen shows (from the visual model): " + seer->describe(out.png, out.width, out.height, cancel);
                } catch (const std::exception& error) {
                    text += std::string("\nThe visual model could not describe the screen: ") + error.what();
                }
            } else {
                text += "\nThis model does not read images and no visual model is set, so only app_find, app_act and keys can be used. The user can set a Visual verifier in Settings › Model roles.";
            }
        }
    }
    out.text = text;
    return out;
}

std::string Run::find(const json& arguments, const std::string&) {
    settings_ = Settings::load(home_);
    if (!settings_.enabled) throw Error(kOff);
    const std::string name = arguments.is_object() ? trim(text_of(arguments, "app")) : "";
    if (name.empty()) throw Error("app_find needs the app's name.");
    const std::optional<App> app = driver_->find_app(name);
    if (!app) throw Error("No app named " + name + " is open.");
    if (app->mason) throw Error(kMasonItself);
    if (settings_.is_denied(app->id)) throw Error(denied(app->name));
    if (!allowed(*app)) throw Error(not_allowed(app->name));
    controls_ = driver_->controls(*app);
    controls_app_ = app;
    if (frame_.width == 0) {
        try {
            frame_ = capture_frame();
        } catch (const std::exception&) {
        }
    }
    const std::string query = to_lower(trim(text_of(arguments, "query")));
    std::string text = "Controls of " + app->name + " (id · role · name = value · centre in screenshot pixels · accepts):";
    size_t shown = 0;
    for (const Control& control : controls_) {
        if (!query.empty() && to_lower(control.name).find(query) == std::string::npos && to_lower(control.role).find(query) == std::string::npos && (control.password || to_lower(control.value).find(query) == std::string::npos)) continue;
        const auto [cx, cy] = to_frame(control.bounds.x + control.bounds.width / 2, control.bounds.y + control.bounds.height / 2);
        text += "\n  " + control.id + " · " + control.role + (control.name.empty() ? "" : " · " + control.name);
        if (!control.password && !control.value.empty()) text += " = " + utf8_prefix(control.value, 120);
        if (control.bounds.width > 0) text += " · (" + std::to_string(cx) + ", " + std::to_string(cy) + ")";
        std::vector<std::string> accepts;
        if (control.can_press) accepts.push_back("press");
        if (control.can_set && !control.password) accepts.push_back("set");
        if (!accepts.empty()) text += " · " + join(accepts, ", ");
        if (++shown >= 200) break;
    }
    if (shown == 0) text += query.empty() ? "\n  (the app exposes no controls)" : "\n  (no control matches “" + query + "”)";
    tell(app->name);
    return text;
}

std::string Run::act(const json& arguments, bool plan, std::string& step) {
    settings_ = Settings::load(home_);
    if (!settings_.enabled) throw Error(kOff);
    if (plan) throw Error("At Plan Mason can look but not act. Ask the user for an access level that can change things.");
    const std::string id = text_of(arguments, "id"), operation = text_of(arguments, "operation"), value = text_of(arguments, "value");
    if (id.empty() || (operation != "press" && operation != "set")) throw Error("app_act needs the id of a control from the latest app_find and an operation, press or set.");
    const auto control = std::find_if(controls_.begin(), controls_.end(), [&](const Control& c) { return c.id == id; });
    if (control == controls_.end() || !controls_app_) throw Error("Call app_find first, then use the id of a control from it.");
    const App& app = *controls_app_;
    if (!allowed(app)) throw Error(not_allowed(app.name));
    if (app.level == Level::View) throw Error(view_only(app.name));
    if (operation == "set" && app.level == Level::Click) throw Error(click_only(app.name));
    if (operation == "set" && control->password) throw Error(kPassword);
    if (operation == "press" ? !control->can_press : !control->can_set) throw Error(id + " does not accept " + operation + ".");
    if (utf8_length(value) > 4000) throw Error("A value can be up to 4,000 characters.");
    driver_->act(app, *control, operation, value);
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    const std::string named = control->name.empty() ? control->role : control->name;
    step = operation == "press" ? "Pressed " + named : "Set " + named + " to “" + utf8_prefix(value, 40) + "”";
    tell(app.name);
    return std::string(operation == "press" ? "Pressed " : "Set ") + id + " (" + named + ") in " + app.name + ". Call app_find again to see the app as it is now.";
}

std::string Run::request(const json& arguments, bool unattended, std::string& step, std::string& app_name) {
    settings_ = Settings::load(home_);
    if (!settings_.enabled) throw Error(kOff);
    const std::string name = trim(text_of(arguments, "app")), reason = trim(text_of(arguments, "reason"));
    if (name.empty()) throw Error("request_app_access needs the app's name and a reason.");
    const std::optional<App> app = driver_->find_app(name);
    if (!app) throw Error("No app named " + name + " is open or installed.");
    app_name = app->name;
    if (app->mason) throw Error(kMasonItself);
    if (app->elevated) throw Error(elevated(app->name));
    if (settings_.is_denied(app->id)) {
        step = std::string("✕ ") + denied(app->name);
        return "Refused: " + denied(app->name);
    }
    const std::string level = "Level: " + level_word(app->level) + (app->level == Level::Full ? "." : " — " + (app->level == Level::View ? view_only(app->name) : click_only(app->name)));
    if (settings_.is_always(app->id)) {
        allow_for_session(session_, *app);  // remembered for this session too, as the app it is using
        step = "Allowed " + app->name + " always";
        return app->name + " is always allowed. " + level;
    }
    if (allowed_for_session(session_, app->id)) {
        step = "Allowed " + app->name + " for this session";
        return app->name + " is allowed for this session. " + level;
    }
    if (unattended || !ask_) {
        step = "✕ Nobody could answer, so " + app->name + " was not allowed";
        return "Refused: no one can answer during this run, so " + app->name + " is not allowed. Do the work without it.";
    }
    std::vector<std::string> detail;
    if (!reason.empty()) detail.push_back(utf8_prefix(reason, 400));
    if (const std::string limit = limit_line(*app); !limit.empty()) detail.push_back(limit);
    if (!app->warning.empty()) detail.push_back(app->warning);
    asking_icon = !app->icon.empty() ? app->icon : icon_of(app->id);
    const int choice = ask_(ask_title(app->name), join(detail, "\n"), {kAllowSession, kAllowAlways, kDeny});
    asking_icon.clear();
    if (choice == 0 || choice == 1) {
        allow_for_session(session_, *app);
        if (choice == 1) {
            Settings saved = Settings::load(home_);
            if (!saved.is_always(app->id)) saved.always_allowed.push_back({app->id, app->name});
            saved.save(home_);
            settings_ = saved;
        }
        // Its windows come back if they were hidden before it was allowed.
        driver_->unhide(app->id);
        step = choice == 1 ? "Allowed " + app->name + " always" : "Allowed " + app->name + " for this session";
        return "Allowed " + std::string(choice == 1 ? "always" : "for this session") + ". " + level + " Take a screenshot to see it.";
    }
    step = "✕ Denied " + app->name;
    return "Refused: the user denied " + app->name + ". Don't ask for it again in this request; do the work another way or ask the user.";
}

// ---- /computer ----

std::string command(const std::string& rest, const fs::path& home) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    const std::string name = words.size() > 1 ? trim(rest.substr(rest.find(words[0]) + words[0].size())) : "";
    Settings settings = Settings::load(home);
    if (verb == "on" || verb == "off") {
        settings.enabled = verb == "on";
        settings.save(home);
        return std::string("Computer use: ") + (settings.enabled ? "on" : "off");
    }
    if (verb == "forget" || verb == "deny") {
        if (name.empty()) throw Error("Use /computer " + verb + " NAME.");
        const auto same = [&](const Settings::Entry& entry) { return to_lower(entry.name) == to_lower(name) || to_lower(entry.id) == to_lower(name); };
        if (verb == "forget") {
            const size_t before = settings.always_allowed.size() + settings.denied.size();
            settings.always_allowed.erase(std::remove_if(settings.always_allowed.begin(), settings.always_allowed.end(), same), settings.always_allowed.end());
            settings.denied.erase(std::remove_if(settings.denied.begin(), settings.denied.end(), same), settings.denied.end());
            if (settings.always_allowed.size() + settings.denied.size() == before) throw Error(name + " is not in Always allowed or Denied.");
            settings.save(home);
            return "Forgot " + name + ".";
        }
        Settings::Entry entry{name, name};
        if (const std::shared_ptr<Driver> driver = system()) {
            try {
                if (const std::optional<App> app = driver->find_app(name)) entry = {app->id, app->name};
            } catch (const std::exception&) {
            }
        }
        settings.always_allowed.erase(std::remove_if(settings.always_allowed.begin(), settings.always_allowed.end(), [&](const Settings::Entry& e) { return e.id == entry.id; }), settings.always_allowed.end());
        if (!settings.is_denied(entry.id)) settings.denied.push_back(entry);
        settings.save(home);
        return "Denied " + entry.name + ". Mason never asks for it.";
    }
    if (!verb.empty() && verb != "list") return "/computer              Computer use on or off, and the apps\n/computer on|off       Let Mason use apps on this computer\n/computer forget NAME  Remove an app from Always allowed or Denied\n/computer deny NAME    Never ask for an app";
    std::vector<std::string> always, never;
    for (const Settings::Entry& entry : settings.always_allowed) always.push_back(entry.name);
    for (const Settings::Entry& entry : settings.denied) never.push_back(entry.name);
    return std::string("Computer use: ") + (settings.enabled ? "on" : "off") + "\nAlways allowed: " + (always.empty() ? "none" : join(always, ", ")) + "\nDenied: " + (never.empty() ? "none" : join(never, ", "));
}

}  // namespace mason::computer
