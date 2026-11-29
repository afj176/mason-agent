// Reading per-test results from the output test frameworks already write (docs/design/test-proof.md, "Reading results").
#include <map>
#include <regex>

#include "test_proof.hpp"

namespace mason::test_reports {

namespace {

const std::regex& ansi() {
    static const std::regex pattern(R"(\x1B\[[0-9;?]*[ -/]*[@-~])");
    return pattern;
}

std::string strip_ansi(const std::string& text) { return text.find('\x1B') == std::string::npos ? text : std::regex_replace(text, ansi(), ""); }

std::string short_message(const std::string& message) {
    std::string text = trim(strip_ansi(message));
    if (text.size() > 1200) text = utf8_prefix(text, 1200);
    return text;
}

int rank(const std::string& outcome) { return outcome == "failed" ? 2 : outcome == "passed" ? 1 : 0; }

/// Results in the order they were first reported, each with its worst outcome.
class Collector {
public:
    void add(const std::string& raw_id, const std::string& outcome, const std::string& message = "", const std::optional<std::string>& file = std::nullopt) {
        std::string id = trim(raw_id);
        if (id.empty() || results_.size() >= kMaxTests) return;
        if (utf8_length(id) > 400) id = utf8_prefix(id, 400);
        TestOutcome entry{id, outcome, short_message(message), std::nullopt};
        if (file && !trim(*file).empty()) entry.file = replace_all(*file, "\\", "/");
        const auto known = index_.find(id);
        if (known == index_.end()) {
            index_[id] = results_.size();
            results_.push_back(std::move(entry));
        } else if (rank(outcome) > rank(results_[known->second].outcome)) {
            results_[known->second] = std::move(entry);
        }
    }
    std::vector<TestOutcome> take() { return std::move(results_); }
private:
    std::vector<TestOutcome> results_;
    std::map<std::string, size_t> index_;
};

// ---- a small XML reader: elements, attributes and text; no DTD, only the five standard entities and character references.

struct XmlNode {
    std::string name;  ///< Without a namespace prefix.
    std::vector<std::pair<std::string, std::string>> attributes;
    std::vector<XmlNode> children;
    std::string text;  ///< This element's own text, in order, without its children's.
    std::optional<std::string> attribute(const std::string& key) const {
        for (const auto& [name, value] : attributes) if (name == key) return value;
        return std::nullopt;
    }
    /// All the text inside, as XML's string value.
    std::string value() const {
        std::string out = text;
        for (const XmlNode& child : children) out += child.value();
        return out;
    }
};

struct XmlError : std::runtime_error {
    using std::runtime_error::runtime_error;
};

class XmlParser {
public:
    explicit XmlParser(const std::string& text) : s_(text) {}
    XmlNode document() {
        misc(true);
        if (i_ >= s_.size() || s_[i_] != '<') throw XmlError("no root");
        XmlNode root = element(0);
        misc(false);
        if (i_ < s_.size()) throw XmlError("content after the root");
        return root;
    }
private:
    const std::string& s_;
    size_t i_ = 0;

    bool at(const char* literal) const { return s_.compare(i_, std::char_traits<char>::length(literal), literal) == 0; }
    void skip_space() { while (i_ < s_.size() && (s_[i_] == ' ' || s_[i_] == '\t' || s_[i_] == '\r' || s_[i_] == '\n')) i_++; }
    void skip_past(const char* end) {
        const size_t found = s_.find(end, i_);
        if (found == std::string::npos) throw XmlError("unclosed");
        i_ = found + std::char_traits<char>::length(end);
    }
    /// Whitespace, comments and processing instructions outside the root; a DTD is refused.
    void misc(bool before) {
        while (true) {
            skip_space();
            if (at("<?")) skip_past("?>");
            else if (at("<!--")) skip_past("-->");
            else if (at("<!")) throw XmlError("a DTD is not read");
            else break;
        }
        (void)before;
    }
    static bool name_char(char c) { return std::isalnum(static_cast<unsigned char>(c)) || c == '_' || c == '-' || c == '.' || c == ':' || static_cast<unsigned char>(c) >= 0x80; }
    std::string name() {
        const size_t start = i_;
        while (i_ < s_.size() && name_char(s_[i_])) i_++;
        if (i_ == start) throw XmlError("a name was expected");
        return s_.substr(start, i_ - start);
    }
    static std::string local(const std::string& qualified) {
        const size_t colon = qualified.rfind(':');
        return colon == std::string::npos ? qualified : qualified.substr(colon + 1);
    }
    static void append_code_point(std::string& out, unsigned long code) {
        if (code == 0 || code > 0x10FFFF || (code >= 0xD800 && code <= 0xDFFF)) throw XmlError("bad character reference");
        if (code < 0x80) out += static_cast<char>(code);
        else if (code < 0x800) { out += static_cast<char>(0xC0 | (code >> 6)); out += static_cast<char>(0x80 | (code & 0x3F)); }
        else if (code < 0x10000) { out += static_cast<char>(0xE0 | (code >> 12)); out += static_cast<char>(0x80 | ((code >> 6) & 0x3F)); out += static_cast<char>(0x80 | (code & 0x3F)); }
        else { out += static_cast<char>(0xF0 | (code >> 18)); out += static_cast<char>(0x80 | ((code >> 12) & 0x3F)); out += static_cast<char>(0x80 | ((code >> 6) & 0x3F)); out += static_cast<char>(0x80 | (code & 0x3F)); }
    }
    /// Text up to `stop`, with entities decoded.
    std::string decoded(size_t end) {
        std::string out;
        while (i_ < end) {
            const char c = s_[i_];
            if (c != '&') { out += c; i_++; continue; }
            const size_t semi = s_.find(';', i_);
            if (semi == std::string::npos || semi > end || semi - i_ > 12) throw XmlError("bad entity");
            const std::string entity = s_.substr(i_ + 1, semi - i_ - 1);
            if (entity == "lt") out += '<';
            else if (entity == "gt") out += '>';
            else if (entity == "amp") out += '&';
            else if (entity == "quot") out += '"';
            else if (entity == "apos") out += '\'';
            else if (entity.size() > 1 && entity[0] == '#') {
                const bool hex = entity[1] == 'x' || entity[1] == 'X';
                const std::string digits = entity.substr(hex ? 2 : 1);
                if (digits.empty() || digits.find_first_not_of(hex ? "0123456789abcdefABCDEF" : "0123456789") != std::string::npos) throw XmlError("bad character reference");
                append_code_point(out, std::stoul(digits, nullptr, hex ? 16 : 10));
            } else {
                throw XmlError("unknown entity");
            }
            i_ = semi + 1;
        }
        return out;
    }
    XmlNode element(int depth) {
        if (depth > 256) throw XmlError("too deep");
        i_++;  // '<'
        XmlNode node;
        const std::string qualified = name();
        node.name = local(qualified);
        while (true) {
            skip_space();
            if (i_ >= s_.size()) throw XmlError("unclosed tag");
            if (at("/>")) { i_ += 2; return node; }
            if (s_[i_] == '>') { i_++; break; }
            const std::string key = name();
            skip_space();
            if (i_ >= s_.size() || s_[i_] != '=') throw XmlError("an attribute needs a value");
            i_++;
            skip_space();
            if (i_ >= s_.size() || (s_[i_] != '"' && s_[i_] != '\'')) throw XmlError("an attribute value needs quotes");
            const char quote = s_[i_++];
            const size_t close = s_.find(quote, i_);
            if (close == std::string::npos) throw XmlError("unclosed attribute");
            if (s_.find('<', i_) < close) throw XmlError("< in an attribute");
            node.attributes.emplace_back(key, decoded(close));
            i_ = close + 1;
        }
        while (true) {
            if (i_ >= s_.size()) throw XmlError("unclosed element");
            if (at("</")) {
                i_ += 2;
                const std::string closing = name();
                skip_space();
                if (closing != qualified || i_ >= s_.size() || s_[i_] != '>') throw XmlError("mismatched end tag");
                i_++;
                return node;
            }
            if (at("<!--")) { skip_past("-->"); continue; }
            if (at("<![CDATA[")) {
                i_ += 9;
                const size_t end = s_.find("]]>", i_);
                if (end == std::string::npos) throw XmlError("unclosed CDATA");
                node.text += s_.substr(i_, end - i_);
                i_ = end + 3;
                continue;
            }
            if (at("<?")) { skip_past("?>"); continue; }
            if (at("<!")) throw XmlError("a DTD is not read");
            if (s_[i_] == '<') { node.children.push_back(element(depth + 1)); continue; }
            size_t next = s_.find('<', i_);
            if (next == std::string::npos) next = s_.size();
            node.text += decoded(next);
        }
    }
};

void descendants(const XmlNode& node, const std::string& name, std::vector<const XmlNode*>& out) {
    for (const XmlNode& child : node.children) {
        if (child.name == name) out.push_back(&child);
        descendants(child, name, out);
    }
}

void junit(const std::string& text, Collector& add) {
    // Some runners (busted -o junit, bats) print other lines around the XML.
    const size_t start = text.find('<');
    if (start == std::string::npos) return;
    const std::string xml = text.substr(start);
    const XmlNode root = XmlParser(xml).document();
    std::vector<const XmlNode*> cases;
    if (root.name == "testcase") cases.push_back(&root);
    descendants(root, "testcase", cases);
    for (const XmlNode* e : cases) {
        const std::string cls = e->attribute("classname").value_or(""), name = e->attribute("name").value_or("");
        const std::string id = cls.empty() ? name : name.empty() ? cls : cls + "." + name;
        const XmlNode* failure = nullptr;
        bool skipped = false;
        for (const XmlNode& child : e->children) {
            if (!failure && (child.name == "failure" || child.name == "error")) failure = &child;
            if (child.name == "skipped") skipped = true;
        }
        std::string message;
        if (failure) {
            const std::string said = failure->attribute("message").value_or("");
            message = (said.empty() ? "" : said + "\n") + failure->value();
        }
        add.add(id, failure ? "failed" : skipped ? "skipped" : "passed", message, e->attribute("file"));
    }
}

void trx(const std::string& text, Collector& add) {
    const XmlNode root = XmlParser(text).document();
    std::vector<const XmlNode*> results;
    if (root.name == "UnitTestResult") results.push_back(&root);
    descendants(root, "UnitTestResult", results);
    for (const XmlNode* e : results) {
        std::vector<const XmlNode*> messages;
        descendants(*e, "Message", messages);
        const std::string outcome = e->attribute("outcome").value_or("");
        const std::string mapped = outcome == "Passed" ? "passed" : outcome == "Failed" || outcome == "Error" || outcome == "Timeout" || outcome == "Aborted" ? "failed" : "skipped";
        add.add(e->attribute("testName").value_or(""), mapped, messages.empty() ? "" : messages.front()->value());
    }
}

std::vector<std::string> lines_of(const std::string& text) {
    std::vector<std::string> lines = split(text, '\n');
    for (std::string& line : lines) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
    }
    return lines;
}

void tap(const std::string& text, Collector& add) {
    static const std::regex pattern(R"(^\s*(not ok|ok)\s+\d+(?:\s+-)?\s+(.+?)(?:\s+#\s*(SKIP|TODO)\b.*)?$)", std::regex::icase);
    for (const std::string& line : lines_of(text)) {
        std::smatch m;
        if (!std::regex_match(line, m, pattern)) continue;
        add.add(m[2].str(), m[3].matched ? "skipped" : to_lower(m[1].str()) == "ok" ? "passed" : "failed");
    }
}

std::vector<json> json_lines(const std::string& text) {
    std::vector<json> found;
    for (const std::string& line : split(text, '\n')) {
        const std::string trimmed = trim(line);
        if (trimmed.empty() || trimmed[0] != '{') continue;
        json parsed = json::parse(trimmed, nullptr, false);
        if (parsed.is_object()) found.push_back(std::move(parsed));
    }
    return found;
}

std::optional<std::string> string_at(const json& object, const char* key) {
    if (object.is_object() && object.contains(key) && object[key].is_string()) return object[key].get<std::string>();
    return std::nullopt;
}

void go_json(const std::string& text, Collector& add) {
    std::map<std::string, std::string> output;
    for (const json& e : json_lines(text)) {
        const auto test = string_at(e, "Test"), action = string_at(e, "Action");
        if (!test || !action) continue;
        const std::string id = string_at(e, "Package").value_or("") + "/" + *test;
        if (*action == "output") {
            std::string& said = output[id];
            if (said.size() < 4000) said += string_at(e, "Output").value_or("");
            continue;
        }
        const std::string outcome = *action == "pass" ? "passed" : *action == "fail" ? "failed" : *action == "skip" ? "skipped" : "";
        if (outcome.empty()) continue;
        const auto said = output.find(id);
        add.add(id, outcome, outcome == "failed" && said != output.end() ? said->second : "");
    }
}

std::string file_url_path(const std::string& url) {
    if (!starts_with(url, "file://")) return url;
    std::string rest = url.substr(7);
    if (starts_with(rest, "localhost/")) rest = rest.substr(9);
    std::string out;
    for (size_t i = 0; i < rest.size(); i++) {
        if (rest[i] == '%' && i + 2 < rest.size() && std::isxdigit(static_cast<unsigned char>(rest[i + 1])) && std::isxdigit(static_cast<unsigned char>(rest[i + 2]))) {
            out += static_cast<char>(std::stoi(rest.substr(i + 1, 2), nullptr, 16));
            i += 2;
        } else {
            out += rest[i];
        }
    }
    return out;
}

void dart_json(const std::string& text, Collector& add) {
    std::map<long long, std::pair<std::string, std::optional<std::string>>> names;
    std::map<long long, std::string> errors;
    for (const json& e : json_lines(text)) {
        const auto type = string_at(e, "type");
        if (!type) continue;
        if (*type == "testStart") {
            if (!e.contains("test") || !e["test"].is_object()) continue;
            const json& t = e["test"];
            std::optional<std::string> file = string_at(t, "root_url");
            if (!file) file = string_at(t, "url");
            if (file) file = file_url_path(*file);
            if (!t.contains("id") || !t["id"].is_number_integer()) continue;
            names[t["id"].get<long long>()] = {string_at(t, "name").value_or(""), file};
        } else if (*type == "error") {
            if (!e.contains("testID") || !e["testID"].is_number_integer()) continue;
            errors[e["testID"].get<long long>()] = string_at(e, "error").value_or("");
        } else if (*type == "testDone") {
            if (e.contains("hidden") && e["hidden"].is_boolean() && e["hidden"].get<bool>()) continue;
            if (!e.contains("testID") || !e["testID"].is_number_integer()) continue;
            const long long id = e["testID"].get<long long>();
            const auto known = names.find(id);
            if (known == names.end()) continue;
            const bool skipped = e.contains("skipped") && e["skipped"].is_boolean() && e["skipped"].get<bool>();
            const std::string result = string_at(e, "result").value_or("");
            const auto said = errors.find(id);
            add.add(known->second.first, skipped ? "skipped" : result == "success" ? "passed" : "failed", said == errors.end() ? "" : said->second, known->second.second);
        }
    }
}

void jest_json(const std::string& text, Collector& add) {
    const json document = json::parse(text, nullptr, false);
    if (!document.is_object() || !document.contains("testResults") || !document["testResults"].is_array()) return;
    for (const json& file : document["testResults"]) {
        const std::optional<std::string> path = string_at(file, "name");
        if (!file.is_object() || !file.contains("assertionResults") || !file["assertionResults"].is_array()) continue;
        for (const json& a : file["assertionResults"]) {
            const std::string status = string_at(a, "status").value_or("");
            std::string message;
            if (a.contains("failureMessages") && a["failureMessages"].is_array()) {
                std::vector<std::string> parts;
                for (const json& item : a["failureMessages"]) parts.push_back(item.is_string() ? item.get<std::string>() : "");
                message = join(parts, "\n");
            }
            const std::string id = string_at(a, "fullName").value_or(string_at(a, "title").value_or(""));
            add.add(id, status == "passed" ? "passed" : status == "failed" ? "failed" : "skipped", message, path);
        }
    }
}

void rspec_json(const std::string& text, Collector& add) {
    // RSpec may print other lines first ("Run options: exclude {:slow=>true}"); the report is the object that opens with a key.
    const size_t start = text.find("{\"");
    if (start == std::string::npos) return;
    const json document = json::parse(text.substr(start), nullptr, false);
    if (!document.is_object() || !document.contains("examples") || !document["examples"].is_array()) return;
    for (const json& e : document["examples"]) {
        const std::string status = string_at(e, "status").value_or("");
        std::string message;
        if (e.contains("exception") && e["exception"].is_object()) message = string_at(e["exception"], "message").value_or("");
        std::optional<std::string> file = string_at(e, "file_path");
        if (file && starts_with(*file, "./")) file = file->substr(2);
        const std::optional<std::string> id = string_at(e, "full_description") ? string_at(e, "full_description") : string_at(e, "id");
        add.add(id.value_or(""), status == "passed" ? "passed" : status == "failed" ? "failed" : "skipped", message, file);
    }
}

void unittest_text(const std::string& text, Collector& add) {
    // "test_total (calc_test.CalcTest.test_total) ... ok" (3.11+), "test_total (calc_test.CalcTest) ... ok" (older).
    static const std::regex pattern(R"(^(\w+) \(([\w.]+)\)\s*\.\.\. (ok|FAIL|ERROR|skipped|expected failure|unexpected success)\b)");
    for (const std::string& line : lines_of(text)) {
        std::smatch m;
        if (!std::regex_search(line, m, pattern)) continue;
        const std::string where = m[2].str(), name = m[1].str(), o = m[3].str();
        const std::string id = ends_with(where, "." + name) ? where : where + "." + name;
        std::string module = id.find('.') != std::string::npos ? id.substr(0, id.rfind('.')) : id;
        if (module.find('.') != std::string::npos) module = module.substr(0, module.rfind('.'));
        add.add(id, o == "ok" || o == "expected failure" ? "passed" : o == "skipped" ? "skipped" : "failed", "", replace_all(module, ".", "/") + ".py");
    }
}

void lines(const std::string& text, const std::regex& pattern, int id_group, int outcome_group, int bin_group, const std::function<std::string(const std::string&)>& outcome, Collector& add) {
    for (const std::string& line : lines_of(text)) {
        std::smatch m;
        if (!std::regex_search(line, m, pattern)) continue;
        add.add((bin_group > 0 ? m[bin_group].str() + " " : "") + m[id_group].str(), outcome(m[outcome_group].str()));
    }
}

}  // namespace

std::vector<TestOutcome> read(const std::string& reader, const std::vector<std::string>& documents) {
    static const std::set<std::string> known = {"junit", "trx", "tap", "go-json", "dart-json", "jest-json", "rspec-json", "cargo-text", "nextest-text", "unittest-text", "minitest-text", "exit"};
    if (!known.count(reader)) throw Error("Unknown test reader " + reader + ".");
    Collector add;
    for (const std::string& raw : documents) {
        const std::string text = strip_ansi(raw);
        try {
            if (reader == "junit") junit(text, add);
            else if (reader == "trx") trx(text, add);
            else if (reader == "tap") tap(text, add);
            else if (reader == "go-json") go_json(text, add);
            else if (reader == "dart-json") dart_json(text, add);
            else if (reader == "jest-json") jest_json(text, add);
            else if (reader == "rspec-json") rspec_json(text, add);
            else if (reader == "cargo-text") {
                static const std::regex pattern(R"(^test (\S+) \.\.\. (ok|FAILED|ignored)\b)");
                lines(text, pattern, 1, 2, 0, [](const std::string& o) { return std::string(o == "ok" ? "passed" : o == "FAILED" ? "failed" : "skipped"); }, add);
            } else if (reader == "nextest-text") {
                static const std::regex pattern(R"(^\s*(PASS|FAIL|SIGSEGV|SIGABRT|TIMEOUT|LEAK-FAIL|SKIP)\s+\[[^\]]*\]\s+(\S+)\s+(\S+)\s*$)");
                lines(text, pattern, 3, 1, 2, [](const std::string& o) { return std::string(o == "PASS" ? "passed" : o == "SKIP" ? "skipped" : "failed"); }, add);
            } else if (reader == "unittest-text") unittest_text(text, add);
            else if (reader == "minitest-text") {
                static const std::regex pattern(R"(^(\S+#\S+) = [\d.]+ s = ([.FES])\s*$)");
                lines(text, pattern, 1, 2, 0, [](const std::string& o) { return std::string(o == "." ? "passed" : o == "S" ? "skipped" : "failed"); }, add);
            }
        } catch (const std::exception&) {
            // What cannot be read is left out.
        }
    }
    return add.take();
}

}  // namespace mason::test_reports
