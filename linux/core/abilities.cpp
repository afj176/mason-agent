#include "abilities.hpp"
#include "models.hpp"
#include "model_sizes.hpp"
#include "computer.hpp"
#include "model_memory.hpp"
#include "gpu_lock.hpp"

#include <algorithm>
#include <cmath>
#include <cctype>
#include <mutex>
#include <regex>
#include <set>

#include <fcntl.h>
#include <sys/file.h>
#include <unistd.h>

namespace mason {

namespace {

std::optional<bool> flag(const json& object, const char* key) {
    if (object.is_object() && object.contains(key) && object[key].is_boolean()) return object[key].get<bool>();
    return std::nullopt;
}

int64_t whole_number(const json& object, const char* key) {
    if (!object.is_object() || !object.contains(key) || !object[key].is_number()) return 0;
    const double value = object[key].get<double>();
    return value > 0 && value < 9e18 ? static_cast<int64_t>(value) : 0;
}

std::string one_decimal(double value) {
    char buffer[32];
    std::snprintf(buffer, sizeof buffer, "%.1f", value);
    std::string text = buffer;
    if (ends_with(text, ".0")) text.resize(text.size() - 2);
    return text;
}

std::string plural(int count, const std::string& one, const std::string& many) { return std::to_string(count) + " " + (count == 1 ? one : many); }

json declared_json(const DeclaredAbilities& declared) {
    json item = json::object();
    const auto put = [&](const char* key, const std::optional<bool>& value) {
        if (value) item[key] = *value;
    };
    put("vision", declared.vision);
    put("audio", declared.audio);
    put("video", declared.video);
    put("toolCalls", declared.tool_calls);
    if (!declared.reasoning.empty()) item["reasoning"] = declared.reasoning;
    if (declared.context_train > 0) item["contextTrain"] = declared.context_train;
    if (declared.parameters > 0) item["parameters"] = declared.parameters;
    if (!declared.architecture.empty()) item["architecture"] = declared.architecture;
    if (declared.reasons) item["reasons"] = true;
    item["source"] = declared.source;
    return item;
}

DeclaredAbilities declared_from_json(const json& item) {
    DeclaredAbilities declared;
    declared.vision = flag(item, "vision");
    declared.audio = flag(item, "audio");
    declared.video = flag(item, "video");
    declared.tool_calls = flag(item, "toolCalls");
    declared.reasoning = item.value("reasoning", std::vector<std::string>{});
    declared.context_train = item.value("contextTrain", int64_t{0});
    declared.parameters = item.value("parameters", int64_t{0});
    declared.architecture = item.value("architecture", "");
    declared.reasons = item.value("reasons", false);
    declared.source = item.value("source", "");
    return declared;
}

/// Holds an exclusive lock on a file beside the one it guards, for as long as it lives.
struct FileLock {
    int fd = -1;
    explicit FileLock(const fs::path& path) {
        std::error_code ignored;
        fs::create_directories(path.parent_path(), ignored);
        fd = ::open(path.c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0600);
        if (fd >= 0) ::flock(fd, LOCK_EX);
    }
    ~FileLock() {
        if (fd >= 0) {
            ::flock(fd, LOCK_UN);
            ::close(fd);
        }
    }
};

std::mutex& registry_lock() {
    static std::mutex lock;
    return lock;
}
std::map<std::string, std::string>& registry() {
    static std::map<std::string, std::string> servers;
    return servers;
}

}  // namespace

bool DeclaredAbilities::any() const {
    return vision || audio || video || tool_calls || !reasoning.empty() || context_train > 0 || parameters > 0 || companion || !pipeline_tag.empty() || !card_tags.empty();
}

namespace abilities {

namespace {
/// A piece of a template tag's code: a word, a quoted text without its quotes, or one sign.
struct TemplateToken {
    enum class Kind { Word, Quoted, Sign } kind;
    std::string text;
    bool is(char sign) const { return kind == Kind::Sign && text[0] == sign; }
    bool word(const char* name) const { return kind == Kind::Word && text == name; }
};

/// The code of the tag that starts at `at`, and `at` moved past its end.
std::vector<TemplateToken> tag_tokens(const std::string& text, size_t& at, const char* end) {
    std::vector<TemplateToken> tokens;
    int braces = 0;  // of a table written in the code: its "}}" does not end the tag
    while (at < text.size() && (braces > 0 || text.compare(at, 2, end) != 0)) {
        const char c = text[at];
        if (c == '{') braces++;
        if (c == '}' && braces > 0) braces--;
        if (c == '\'' || c == '"') {
            std::string quoted;
            for (at++; at < text.size() && text[at] != c; at++) {
                if (text[at] == '\\' && at + 1 < text.size()) at++;
                quoted += text[at];
            }
            at++;
            tokens.push_back({TemplateToken::Kind::Quoted, quoted});
        } else if (std::isalnum(static_cast<unsigned char>(c)) || c == '_') {
            const size_t start = at;
            while (at < text.size() && (std::isalnum(static_cast<unsigned char>(text[at])) || text[at] == '_')) at++;
            tokens.push_back({TemplateToken::Kind::Word, text.substr(start, at - start)});
        } else {
            if (!std::isspace(static_cast<unsigned char>(c))) tokens.push_back({TemplateToken::Kind::Sign, std::string(1, c)});
            at++;
        }
    }
    at = std::min(text.size(), at + 2);
    return tokens;
}

/// Whether a tag writes out the tools or a message's tool calls, more than asking if there are any. Every token is
/// looked at a fixed number of times, so a hostile template of a megabyte takes no longer than an honest one.
bool writes_tools(const std::vector<TemplateToken>& tokens) {
    size_t first = 0;
    while (first < tokens.size() && (tokens[first].is('-') || tokens[first].is('+'))) first++;
    if (first == tokens.size() || tokens[first].word("if") || tokens[first].word("elif") || tokens[first].word("macro")) return false;
    if (std::any_of(tokens.begin(), tokens.end(), [](const TemplateToken& token) { return token.word("raise_exception"); })) return false;
    const auto asks = [&](size_t i) { return tokens[i].word("if") || tokens[i].word("not") || tokens[i].word("and") || tokens[i].word("or"); };
    // `begins`: the first token of what each one ends (message.tool_calls, messages[0], message.get('x')). `closes`: the
    // other end of each opening bracket. `inside`: the first of the "(" that stand right before a token.
    std::vector<size_t> begins(tokens.size()), closes(tokens.size(), tokens.size()), inside(tokens.size()), open;
    for (size_t i = 0; i < tokens.size(); i++) {
        begins[i] = i;
        inside[i] = i > first && tokens[i - 1].is('(') ? inside[i - 1] : i;
        const auto owned = [&](size_t at) { return at > first && (tokens[at - 1].is(')') || tokens[at - 1].is(']') || (tokens[at - 1].kind == TemplateToken::Kind::Word && !asks(at - 1) && !tokens[at - 1].word("in") && !tokens[at - 1].word("else"))); };
        if (tokens[i].is('(') || tokens[i].is('[')) open.push_back(i);
        if ((tokens[i].is(')') || tokens[i].is(']')) && !open.empty()) {
            const size_t opened = open.back();
            open.pop_back();
            closes[opened] = i;
            begins[i] = owned(opened) ? begins[opened - 1] : opened;
        }
        if (tokens[i].kind == TemplateToken::Kind::Word && i > first && tokens[i - 1].is('.')) begins[i] = owned(i - 1) ? begins[i - 2] : i - 1;
    }
    for (size_t i = first; i < tokens.size(); i++) {
        if ((tokens[i].text != "tool_calls" && tokens[i].text != "tools") || tokens[i].kind == TemplateToken::Kind::Sign) continue;
        // `start` is the first token of the name with what it belongs to, `after` the one behind it.
        size_t start = begins[i], after = i + 1;
        if (tokens[i].kind == TemplateToken::Kind::Quoted) {
            if (i >= first + 2 && tokens[i - 1].is('[') && after < tokens.size() && tokens[after].is(']')) start = begins[after], after++;
            else if (i >= first + 4 && tokens[i - 1].is('(') && tokens[i - 2].word("get") && tokens[i - 3].is('.')) start = begins[i - 2], after = std::min(closes[i - 1], tokens.size() - 1) + 1;
            else continue;
        }
        start = inside[start];
        // Only right after the name is a single "=" an assignment: f(tools, first=true) writes the tools out.
        const bool given = after < tokens.size() && tokens[after].is('=') && !(after + 1 < tokens.size() && tokens[after + 1].is('='));
        while (after < tokens.size() && (tokens[after].is(')') || tokens[after].is(']'))) after++;
        if (!given && !(start > first && asks(start - 1)) && !(after < tokens.size() && tokens[after].word("is"))) return true;
    }
    return false;
}

/// Whether a template writes out the tools it is given or the ones a message called. That is what llama.cpp finds out by
/// running it; the word alone proves nothing, because a template may name tools only to refuse them.
bool template_writes_tools(const std::string& text) {
    size_t at = 0;
    while ((at = text.find('{', at)) != std::string::npos && at + 1 < text.size()) {
        const char kind = text[at + 1];
        if (kind == '#') {
            const size_t end = text.find("#}", at + 2);
            if (end == std::string::npos) return false;
            at = end + 2;
        } else if (kind == '{' || kind == '%') {
            at += 2;
            if (writes_tools(tag_tokens(text, at, kind == '{' ? "}}" : "%}"))) return true;
        } else {
            at++;
        }
    }
    return false;
}

/// Fills tool calls and reasoning from a chat template, when there is one. A template that doesn't write tools
/// out says nothing about them.
void apply_template(DeclaredAbilities& declared, const std::string& chat_template) {
    if (chat_template.empty()) return;
    const TemplateReading reading = read_template(chat_template);
    declared.chats = true;
    if (reading.tools) declared.tool_calls = true;
    declared.reasons = reading.reasoning;
}
}  // namespace

TemplateReading read_template(const std::string& chat_template) {
    TemplateReading found;
    if (chat_template.empty()) return found;
    static const std::regex thinking(R"(enable_thinking|reasoning_effort|\bthinking\b|<think>|reasoning_content|\[THINK\])");
    found.tools = template_writes_tools(chat_template);
    found.reasoning = std::regex_search(chat_template, thinking);
    return found;
}

DeclaredAbilities parse_hub(const json& entry) {
    DeclaredAbilities declared;
    if (!entry.is_object()) return declared;
    declared.source = "hub";
    declared.identity = entry.value("id", entry.value("modelId", ""));
    declared.pipeline_tag = entry.value("pipeline_tag", "");
    for (const json& tag : entry.value("tags", json::array())) {
        if (tag.is_string()) declared.card_tags.push_back(tag.get<std::string>());
    }
    if (entry.contains("gguf") && entry["gguf"].is_object()) {
        const json& gguf = entry["gguf"];
        declared.parameters = whole_number(gguf, "total");
        declared.context_train = whole_number(gguf, "context_length");
        declared.architecture = gguf.value("architecture", "");
        if (gguf.contains("chat_template") && gguf["chat_template"].is_string()) apply_template(declared, gguf["chat_template"].get<std::string>());
    }
    const std::string task = declared.pipeline_tag;
    if (task == "image-text-to-text" || task == "video-text-to-text" || task == "any-to-any") declared.vision = true;
    if (task == "video-text-to-text") declared.video = true;
    if (task == "audio-text-to-text") declared.audio = true;
    if (task == "any-to-any" && std::any_of(declared.card_tags.begin(), declared.card_tags.end(), [](const std::string& tag) { return to_lower(tag).find("audio") != std::string::npos; })) declared.audio = true;
    return declared;
}

DeclaredAbilities parse_llama(const json& props, const json& models) {
    DeclaredAbilities declared;
    declared.source = "llama.cpp";
    if (props.is_object()) {
        if (props.contains("modalities") && props["modalities"].is_object()) {
            const json& modalities = props["modalities"];
            declared.vision = flag(modalities, "vision").value_or(false);
            declared.audio = flag(modalities, "audio").value_or(false);
            declared.video = flag(modalities, "video").value_or(false);
        }
        if (props.contains("chat_template_caps") && props["chat_template_caps"].is_object()) {
            const json& caps = props["chat_template_caps"];
            declared.tool_calls = flag(caps, "supports_tool_calls");
            declared.reasons = flag(caps, "supports_reasoning").value_or(false);
            if (caps.contains("reasoning_effort_levels") && caps["reasoning_effort_levels"].is_array()) {
                for (const json& level : caps["reasoning_effort_levels"]) {
                    if (level.is_string()) declared.reasoning.push_back(level.get<std::string>());
                }
            }
        }
    }
    if (models.is_object() && models.contains("data") && models["data"].is_array() && !models["data"].empty()) {
        const json& first = models["data"][0];
        if (first.is_object() && first.contains("meta") && first["meta"].is_object()) {
            declared.context_train = whole_number(first["meta"], "n_ctx_train");
            declared.parameters = whole_number(first["meta"], "n_params");
        }
    }
    return declared;
}

DeclaredAbilities parse_ollama(const json& show) {
    DeclaredAbilities declared;
    if (!show.is_object() || !show.contains("capabilities") || !show["capabilities"].is_array()) return declared;
    declared.source = "ollama";
    std::set<std::string> said;
    for (const json& item : show["capabilities"]) {
        if (item.is_string()) said.insert(to_lower(item.get<std::string>()));
    }
    declared.vision = said.count("vision") > 0;
    declared.tool_calls = said.count("tools") > 0;
    if (said.count("thinking")) declared.reasoning = {"on"};
    if (show.contains("model_info") && show["model_info"].is_object()) {
        for (const auto& [key, value] : show["model_info"].items()) {
            if (!value.is_number()) continue;
            if (key == "general.parameter_count") declared.parameters = static_cast<int64_t>(value.get<double>());
            else if (ends_with(key, ".context_length")) declared.context_train = static_cast<int64_t>(value.get<double>());
        }
        if (show["model_info"].contains("general.architecture") && show["model_info"]["general.architecture"].is_string()) declared.architecture = show["model_info"]["general.architecture"].get<std::string>();
    }
    return declared;
}

DeclaredAbilities parse_lmstudio(const json& listing, const std::string& model) {
    DeclaredAbilities declared;
    if (!listing.is_object() || !listing.contains("data") || !listing["data"].is_array()) return declared;
    for (const json& item : listing["data"]) {
        if (!item.is_object() || item.value("id", "") != model) continue;
        declared.source = "lmstudio";
        const std::string type = item.value("type", "");
        if (type == "vlm") declared.vision = true;
        else if (type == "llm") declared.vision = false;
        if (item.contains("capabilities") && item["capabilities"].is_array()) {
            bool tools = false;
            for (const json& capability : item["capabilities"]) tools = tools || (capability.is_string() && capability.get<std::string>() == "tool_use");
            declared.tool_calls = tools;
        }
        declared.context_train = whole_number(item, "max_context_length");
        declared.architecture = item.value("arch", "");
        break;
    }
    return declared;
}

DeclaredAbilities read_server(const ModelEndpoint& endpoint, const fs::path& home) {
    DeclaredAbilities declared;
    std::string base;
    try {
        base = validated_endpoint(endpoint.url);
    } catch (const std::exception&) {
        return declared;
    }
    std::vector<std::string> headers;
    if (!endpoint.key.empty()) headers.push_back("Authorization: Bearer " + endpoint.key);
    try {
        const HttpResponse props = http_get(base + "props", headers, 3);
        const json object = props.status == 200 ? json::parse(props.body, nullptr, false) : json();
        if (object.is_object() && (object.contains("modalities") || object.contains("chat_template_caps") || object.contains("default_generation_settings"))) {
            json models;
            try {
                const HttpResponse listed = http_get(base + "v1/models", headers, 3);
                if (listed.status == 200) models = json::parse(listed.body, nullptr, false);
            } catch (const std::exception&) {
            }
            declared = parse_llama(object, models);
        }
    } catch (const std::exception&) {
    }
    if (declared.source.empty()) {
        try {
            std::vector<std::string> sent = headers;
            sent.push_back("Content-Type: application/json");
            const HttpResponse shown = http_send("POST", base + "api/show", sent, json{{"model", endpoint.model}}.dump(), 3, 4 * 1024 * 1024);
            if (shown.status == 200) declared = parse_ollama(json::parse(shown.body, nullptr, false));
        } catch (const std::exception&) {
        }
    }
    if (declared.source.empty()) {
        try {
            const HttpResponse listed = http_get(base + "api/v0/models", headers, 3);
            if (listed.status == 200) declared = parse_lmstudio(json::parse(listed.body, nullptr, false), endpoint.model);
        } catch (const std::exception&) {
        }
    }
    if (declared.source.empty()) return declared;
    try {
        remember(key_for(endpoint), declared, home);
    } catch (const std::exception&) {
    }
    return declared;
}

namespace {
fs::path declared_file(const fs::path& home) { return home / "model-declared.json"; }
std::mutex& declared_lock() {
    static std::mutex lock;
    return lock;
}
}  // namespace

std::optional<DeclaredAbilities> remembered(const std::string& key, const fs::path& home) {
    std::lock_guard<std::mutex> guard(declared_lock());
    try {
        const json saved = json::parse(read_file(declared_file(home)), nullptr, false);
        if (saved.is_object() && saved.contains(key) && saved[key].is_object()) return declared_from_json(saved[key]);
    } catch (const std::exception&) {
    }
    return std::nullopt;
}

void remember(const std::string& key, const DeclaredAbilities& declared, const fs::path& home) {
    std::lock_guard<std::mutex> guard(declared_lock());
    const FileLock lock(home / "model-declared.lock");
    json saved = json::object();
    try {
        saved = json::parse(read_file(declared_file(home)), nullptr, false);
        if (!saved.is_object()) saved = json::object();
    } catch (const std::exception&) {
    }
    saved[key] = declared_json(declared);
    write_file_atomic(declared_file(home), saved.dump(1));
}

void save_download(const fs::path& home, const fs::path& file, const HubRepository& repository) {
    const FileLock lock(home / "model-downloads.lock");
    const fs::path path = home / "model-downloads.json";
    json saved = json::object();
    try {
        saved = json::parse(read_file(path), nullptr, false);
    } catch (const std::exception&) {
    }
    if (!saved.is_object()) saved = json::object();
    if (!saved.contains("downloads") || !saved["downloads"].is_object()) saved["downloads"] = json::object();
    saved["version"] = 1;
    saved["downloads"][key_of_file(file.string())] = {{"repository", repository.id}, {"file", file.filename().string()}, {"path", file.string()},
                                                      {"revision", repository.revision}, {"pipelineTag", repository.pipeline_tag}, {"tags", repository.tags}, {"at", now_iso()}};
    write_file_atomic(path, saved.dump(1));
}

std::optional<std::pair<std::string, std::vector<std::string>>> card_of(const fs::path& file, const fs::path& home) {
    try {
        const json saved = json::parse(read_file(home / "model-downloads.json"), nullptr, false);
        const std::string key = key_of_file(file.string());
        if (!saved.is_object() || !saved.contains("downloads") || !saved["downloads"].is_object() || !saved["downloads"].contains(key)) return std::nullopt;
        const json& item = saved["downloads"][key];
        if (!item.is_object()) return std::nullopt;
        return std::make_pair(item.value("pipelineTag", ""), item.value("tags", std::vector<std::string>{}));
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

std::optional<std::pair<std::string, std::vector<std::string>>> cached_card(const std::string& repository, const fs::path& home) {
    if (repository.empty()) return std::nullopt;
    try {
        const json saved = json::parse(read_file(home / "model-cards.json"), nullptr, false);
        if (!saved.is_object() || !saved.contains(repository) || !saved[repository].is_object()) return std::nullopt;
        const json& item = saved[repository];
        if (item.value("pipelineTag", "").empty() && item.value("tags", json::array()).empty()) return std::nullopt;
        return std::make_pair(item.value("pipelineTag", ""), item.value("tags", std::vector<std::string>{}));
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

void fetch_cards(const std::vector<LocalModel>& models, const fs::path& home, const std::function<json(const std::string&)>& fetch) {
    const fs::path path = home / "model-cards.json";
    json saved = json::object();
    try {
        saved = json::parse(read_file(path), nullptr, false);
    } catch (const std::exception&) {
    }
    if (!saved.is_object()) saved = json::object();
    bool changed = false;
    for (const LocalModel& model : models) {
        const std::string repository = model.repository();
        if (repository.empty() || saved.contains(repository) || card_of(model.path, home)) continue;
        json entry;
        try {
            entry = fetch ? fetch(repository) : hub_card(repository);
        } catch (const Cancelled&) {
            throw;
        } catch (const std::exception&) {
            entry = nullptr;
        }
        json item = {{"pipelineTag", ""}, {"tags", json::array()}, {"at", now_iso()}};
        if (entry.is_object()) {
            item["pipelineTag"] = entry.value("pipeline_tag", "");
            for (const json& tag : entry.value("tags", json::array())) {
                if (tag.is_string()) item["tags"].push_back(tag);
            }
        }
        saved[repository] = item;
        changed = true;
    }
    if (!changed) return;
    const FileLock lock(home / "model-cards.lock");
    json latest = json::object();
    try {
        latest = json::parse(read_file(path), nullptr, false);
    } catch (const std::exception&) {
    }
    if (!latest.is_object()) latest = json::object();
    latest.update(saved);
    write_file_atomic(path, latest.dump(1));
}

std::vector<std::string> meaningful_tags(const std::string& pipeline_tag, const std::vector<std::string>& tags, size_t limit, const std::string& identity) {
    // The maker and the model family are names, not abilities: a tag equal to the owner, or one that a word of the
    // id starts with and that word goes on only with a version ("qwen" in "qwen2"), is left out.
    const std::string lowered = to_lower(identity);
    const std::string owner = lowered.find('/') == std::string::npos ? "" : lowered.substr(0, lowered.find('/'));
    std::vector<std::string> words_of_id;
    {
        std::string current;
        for (char c : lowered) {
            if (std::isalnum(static_cast<unsigned char>(c)) || c == '.') current += c;
            else if (!current.empty()) { words_of_id.push_back(current); current.clear(); }
        }
        if (!current.empty()) words_of_id.push_back(current);
    }
    const auto names_the_model = [&](const std::string& tag) {
        if (!owner.empty() && tag == owner) return true;
        // "gemma3" is the family "gemma" with a version, as much as "gemma-3" is.
        std::string base = tag;
        while (!base.empty() && (std::isdigit(static_cast<unsigned char>(base.back())) || base.back() == '.' || base.back() == '-')) base.pop_back();
        if (base.empty()) return false;
        for (const std::string& word : words_of_id) {
            if (!starts_with(word, base)) continue;
            const std::string rest = word.substr(base.size());
            if (rest.find_first_not_of("0123456789.") == std::string::npos) return true;
        }
        return false;
    };
    static const std::set<std::string> skipped = {"gguf", "transformers", "conversational", "endpoints_compatible", "imatrix", "quantized", "en", "safetensors", "text-generation",
                                                  "text-generation-inference", "autotrain_compatible", "llama-cpp", "gguf-my-repo", "region:us", "region:eu", "chat", "unsloth", "mlx"};
    static const std::map<std::string, std::string> words = {{"ocr", "OCR"}, {"image-text-to-text", "Images and text"}, {"image-to-text", "Image to text"},
                                                             {"automatic-speech-recognition", "Speech recognition"}, {"text-to-speech", "Speech"}, {"feature-extraction", "Embeddings"},
                                                             {"sentence-similarity", "Embeddings"}, {"text-ranking", "Reranking"}, {"code", "Code"}, {"coding", "Code"},
                                                             {"vision", "Vision"}, {"multimodal", "Multimodal"}, {"document", "documents"}, {"documents", "documents"},
                                                             {"tool-use", "Tool use"}, {"function-calling", "Tool use"}, {"reasoning", "Reasoning"}, {"math", "Math"}};
    std::vector<std::string> picked;
    const auto add = [&](const std::string& raw) {
        const std::string tag = to_lower(trim(raw));
        if (tag.empty() || skipped.count(tag) || picked.size() >= limit) return;
        if (starts_with(tag, "license:") || starts_with(tag, "region:") || starts_with(tag, "base_model:") || starts_with(tag, "dataset:") || starts_with(tag, "arxiv:") ||
            starts_with(tag, "doi:") || tag.find(':') != std::string::npos || tag.size() == 2) return;  // two letters are a language code
        const auto known = words.find(tag);
        if (known == words.end() && names_the_model(tag)) return;
        std::string shown = known != words.end() ? known->second : replace_all(tag, "-", " ");
        if (std::find(picked.begin(), picked.end(), shown) == picked.end()) picked.push_back(shown);
    };
    if (!pipeline_tag.empty() && pipeline_tag != "text-generation") add(pipeline_tag);
    for (const std::string& tag : tags) add(tag);
    return picked;
}

std::string card_specialty(const DeclaredAbilities& declared) {
    static const std::map<std::string, std::string> specialties = {{"ocr", "OCR"}, {"automatic-speech-recognition", "Speech recognition"}, {"text-to-speech", "Speech"},
                                                                   {"feature-extraction", "Embeddings"}, {"sentence-similarity", "Embeddings"}, {"text-ranking", "Reranking"},
                                                                   {"image-to-text", "Image to text"}, {"translation", "Translation"}};
    // A tag that names the specialty ("ocr") says more than the broad task ("image-to-text").
    for (const std::string& tag : declared.card_tags) {
        const auto special = specialties.find(to_lower(tag));
        if (special != specialties.end()) return special->second;
    }
    const auto found = specialties.find(to_lower(declared.pipeline_tag));
    if (found != specialties.end()) return found->second;
    return "";
}

std::string role_label(const LocalModel& model, const DeclaredAbilities& declared) {
    const std::string specialty = card_specialty(declared);
    // Its companion file reads audio only: it is not a model for pictures.
    if (specialty.empty() && model.role() == "vision" && !declared.reads_images()) return "Coding agent";
    if (specialty.empty()) return model.role_label();
    return specialty + (declared.reads_images() ? " \u00b7 reads images" : "");
}

namespace {
/// A Transformers folder's chat templates, one after another: chat_template.jinja, chat_template.json and
/// tokenizer_config.json (one text, or a list of named ones).
std::string folder_templates(const fs::path& folder) {
    const auto read = [&](const char* name, uintmax_t limit) -> std::string {
        std::error_code failure;
        const auto size = fs::file_size(folder / name, failure);
        if (failure || size > limit) return "";
        try {
            return read_file(folder / name);
        } catch (const std::exception&) {
            return "";
        }
    };
    std::string all = read("chat_template.jinja", 1024 * 1024);
    for (const char* name : {"chat_template.json", "tokenizer_config.json"}) {
        const json object = json::parse(read(name, 64 * 1024 * 1024), nullptr, false);
        if (!object.is_object() || !object.contains("chat_template")) continue;
        const json& given = object["chat_template"];
        if (given.is_string()) all += "\n" + given.get<std::string>();
        for (const json& one : given.is_array() ? given : json::array()) {
            if (one.is_object() && one.contains("template") && one["template"].is_string()) all += "\n" + one["template"].get<std::string>();
        }
    }
    return trim(all);
}

/// What the file itself declares, read once per path, size and modification time: reading a header is slow on a big
/// model folder, so a list redrawn on the app's main loop never reads one twice.
DeclaredAbilities header_reading(const LocalModel& model) {
    static std::mutex lock;
    static std::map<std::string, std::pair<std::string, DeclaredAbilities>> cache;
    // A folder's own time says nothing about the files in it that declare something.
    std::string stamp;
    for (const char* name : {"", "config.json", "chat_template.jinja", "chat_template.json", "tokenizer_config.json"}) {
        if (*name && !model.transformers) break;
        std::error_code failure;
        const fs::path path = *name ? fs::path(model.path) / name : fs::path(model.path);
        const auto size = fs::is_regular_file(path, failure) ? fs::file_size(path, failure) : 0;
        const auto changed = fs::last_write_time(path, failure);
        stamp += std::to_string(size) + "|" + std::to_string(failure ? 0 : changed.time_since_epoch().count()) + "|";
    }
    {
        std::lock_guard<std::mutex> guard(lock);
        const auto found = cache.find(model.path);
        if (found != cache.end() && found->second.first == stamp) return found->second.second;
    }
    const MemoryProfile profile = model.transformers ? read_transformers_profile(model.path) : read_gguf_profile(model.path);
    const DeclaredAbilities declared = from_profile(profile, model.transformers ? folder_templates(model.path) : profile.chat_template);
    // A file that couldn't be read just now is tried again the next time.
    if (profile.unreadable) return declared;
    std::lock_guard<std::mutex> guard(lock);
    cache[model.path] = {stamp, declared};
    return declared;
}
}  // namespace

DeclaredAbilities from_profile(const MemoryProfile& profile, const std::string& chat_template) {
    DeclaredAbilities declared;
    declared.architecture = profile.architecture;
    if (profile.context_declared) declared.context_train = profile.max_context;
    declared.parameters = profile.parameters;
    declared.unreadable = profile.unreadable;
    // A companion file says what it reads.
    declared.vision = profile.sees_images;
    declared.audio = profile.hears_audio;
    apply_template(declared, chat_template);
    if (!profile.architecture.empty() || !chat_template.empty()) declared.source = "file";
    return declared;
}

DeclaredAbilities from_files(const LocalModel& model, const fs::path& home) {
    DeclaredAbilities declared = header_reading(model);
    declared.identity = model.repository().empty() ? model.name : model.repository() + " " + model.name;
    if (model.role() == "vision") {
        // A companion that has only an audio encoder reads audio, not images. One that says neither reads images.
        const std::string projector = model.projector();
        const DeclaredAbilities reads = projector.empty() ? DeclaredAbilities{} : header_reading(LocalModel{fs::path(projector).stem().string(), projector});
        declared.companion = !projector.empty() && reads.vision.value_or(!reads.audio.value_or(false));
        if (reads.audio.value_or(false)) declared.audio = true;
    }
    std::optional<std::pair<std::string, std::vector<std::string>>> card = card_of(model.path, home);
    if (!card) card = cached_card(model.repository(), home);
    if (card) {
        declared.pipeline_tag = card->first;
        declared.card_tags = card->second;
        if ((declared.pipeline_tag == "image-text-to-text" || declared.pipeline_tag == "image-to-text") && !declared.vision) declared.vision = true;
    }
    return declared;
}

namespace {
/// The engine in use can't read images for this model: it runs without its companion file.
bool engine_lacks(const LocalModel& model, const fs::path& home) {
    const std::vector<std::string> any = llama::load_check(home).lacks;
    if (std::find(any.begin(), any.end(), model.path) == any.end()) return false;
    const std::vector<std::string> now = llama::lacks(home, llama::find());
    return std::find(now.begin(), now.end(), model.path) != now.end();
}
}  // namespace

DeclaredAbilities known(const LocalModel& model, const fs::path& home) {
    DeclaredAbilities files = from_files(model, home);
    const bool lacks = files.companion && engine_lacks(model, home);
    if (lacks) files.companion = false, files.vision = false;
    // llama.cpp's answer when the model last ran confirms the files, and replaces their reading where they differ.
    if (std::optional<DeclaredAbilities> server = remembered(key_of_file(model.path), home)) {
        if (!server->tool_calls) server->tool_calls = files.tool_calls;
        // An empty list of levels is not "doesn't think" (Gemma 4 thinks and has none): the file's word stands.
        server->reasons = server->reasons || (!server->has_levels() && files.reasons);
        // "No images" from a start without the companion file says nothing about a start with it.
        if (lacks) server->vision = false;
        else if (files.companion && !server->vision.value_or(false)) server->vision.reset();
        server->companion = files.companion;
        server->pipeline_tag = files.pipeline_tag;
        server->card_tags = files.card_tags;
        server->identity = files.identity;
        if (server->architecture.empty()) server->architecture = files.architecture;
        if (server->parameters == 0) server->parameters = files.parameters;
        if (server->context_train == 0) server->context_train = files.context_train;
        return *server;
    }
    return files;
}

std::string context_words(int64_t tokens) {
    // Binary thousands, as every context size is shown: 32,768 is 32K and 262,144 is 256K.
    if (tokens >= 1048576) return one_decimal(static_cast<double>(tokens) / 1048576.0) + "M";
    return std::to_string(static_cast<int64_t>(std::llround(static_cast<double>(tokens) / 1024.0))) + "K";
}

std::string parameter_words(int64_t parameters) {
    if (parameters >= 1'000'000'000) return one_decimal(std::round(static_cast<double>(parameters) / 1e8) / 10.0) + "B";
    return std::to_string(static_cast<int64_t>(std::llround(static_cast<double>(parameters) / 1e6))) + "M";
}

std::string source_label(const std::string& source) {
    if (source == "llama.cpp") return "Declared by the model file and llama.cpp";
    if (source == "ollama") return "Declared by Ollama";
    if (source == "lmstudio") return "Declared by LM Studio";
    if (source == "file") return "Declared by the model file";
    if (source == "card") return "Declared by its model card";
    if (source == "hub") return "Declared by its Hugging Face entry";
    return "Not declared";
}

std::vector<AbilityGroup> chips(const DeclaredAbilities& declared) {
    std::vector<AbilityGroup> groups;
    AbilityGroup main{source_label(declared.source.empty() ? "file" : declared.source), {}};
    if (declared.vision.value_or(false)) main.chips.push_back("Reads images");
    else if (declared.companion) main.chips.push_back("Reads images · with companion file");
    if (declared.audio.value_or(false)) main.chips.push_back("Reads audio");
    if (declared.video.value_or(false)) main.chips.push_back("Reads video");
    if (declared.tool_calls.value_or(false)) main.chips.push_back("Calls tools");
    std::vector<std::string> levels;
    for (const std::string& level : declared.reasoning) {
        if (to_lower(level) != "none") levels.push_back(level);
    }
    if (!levels.empty()) main.chips.push_back("Reasoning: " + join(levels, ", "));
    else if (declared.reasons) main.chips.push_back("Reasoning");
    if (declared.context_train > 0) main.chips.push_back("Up to " + context_words(declared.context_train) + " context");
    if (declared.parameters > 0) main.chips.push_back(parameter_words(declared.parameters) + " parameters");
    if (!main.chips.empty()) groups.push_back(main);
    const std::vector<std::string> card = meaningful_tags(declared.pipeline_tag, declared.card_tags, 3, declared.identity);
    if (!card.empty()) groups.push_back({source_label("card"), {"Card: " + join(card, ", ")}});
    if (groups.empty()) groups.push_back({"Not declared", {"Not declared"}});
    return groups;
}

std::vector<std::string> chip_lines(const DeclaredAbilities& declared) {
    std::vector<std::string> lines;
    for (const AbilityGroup& group : chips(declared)) lines.push_back(group.source == "Not declared" ? "Not declared" : group.source + ": " + join(group.chips, " · "));
    return lines;
}

std::string key_of_file(const std::string& path) { return to_lower(fs::path(path).filename().string()); }

void register_server(const ModelEndpoint& endpoint, const std::string& path) {
    const std::string id = endpoint.url + "|" + endpoint.model;
    {
        std::lock_guard<std::mutex> guard(registry_lock());
        registry()[id] = key_of_file(path);
    }
    // Also written down, so a background task started by this Mason records its runs under the same file.
    try {
        const fs::path home = data_home();
        const FileLock lock(home / "model-servers.lock");
        json saved = json::object();
        try {
            saved = json::parse(read_file(home / "model-servers.json"), nullptr, false);
        } catch (const std::exception&) {
        }
        if (!saved.is_object()) saved = json::object();
        saved[id] = key_of_file(path);
        while (saved.size() > 64) saved.erase(saved.begin());  // aliases are random; old ones are of no use
        write_file_atomic(home / "model-servers.json", saved.dump(1));
    } catch (const std::exception&) {
    }
}

std::string key_for(const ModelEndpoint& endpoint) {
    const std::string id = endpoint.url + "|" + endpoint.model;
    {
        std::lock_guard<std::mutex> guard(registry_lock());
        const auto found = registry().find(id);
        if (found != registry().end()) return found->second;
    }
    if (starts_with(endpoint.model, "mason-")) {
        try {
            const json saved = json::parse(read_file(data_home() / "model-servers.json"), nullptr, false);
            if (saved.is_object() && saved.contains(id) && saved[id].is_string()) return saved[id].get<std::string>();
        } catch (const std::exception&) {
        }
    }
    return id;
}

std::string key_for(ChatModel& model) {
    ChatModel* inner = &model;
    // A model that takes turns on the GPU is still the same server underneath.
    while (auto* turns = dynamic_cast<gpu_lock::TakingTurns*>(inner)) inner = &turns->inner();
    if (const auto* client = dynamic_cast<OpenAIClient*>(inner)) return key_for(client->endpoint());
    return to_lower(model.name());
}

}  // namespace abilities

// ---- the track record -------------------------------------------------------------------------------------------

int ModelRecord::caught_total() const {
    int total = 0;
    for (const auto& [kind, count] : caught) total += count;
    return total;
}

namespace records {

json to_json(const ModelRecord& record) {
    json tools = json::object();
    for (const auto& [family, tally] : record.tools) tools[family] = {{"ok", tally.ok}, {"failed", tally.failed}};
    json caught = json::object();
    for (const auto& [kind, count] : record.caught) caught[kind] = count;
    json contexts = json::object();
    for (const auto& [tokens, context] : record.contexts) {
        contexts[std::to_string(tokens)] = {{"starts", context.starts}, {"startFailures", context.start_failures}, {"lastStartError", context.last_start_error},
                                            {"memoryGiB", context.memory_gib ? json(*context.memory_gib) : json(nullptr)}, {"runs", context.runs},
                                            {"peakPromptTokens", context.peak_prompt_tokens}, {"compactions", context.compactions}, {"ranOutOfRoom", context.ran_out_of_room}};
        if (context.cleared > 0) contexts[std::to_string(tokens)]["cleared"] = context.cleared;
    }
    json result = {{"name", record.name},
            {"jobs", {{"coding", {{"runs", record.coding.runs}, {"completed", record.coding.completed}, {"stopped", record.coding.stopped}, {"failed", record.coding.failed}}},
                      {"computerUse", {{"steps", record.computer_use.steps}, {"worked", record.computer_use.worked}}},
                      {"helper", {{"runs", record.helper.runs}, {"done", record.helper.done}}}}},
            {"tools", tools},
            {"caught", caught},
            {"contexts", contexts},
            {"updated", record.updated}};
    if (record.speed && record.speed->tokens_per_second > 0) result["speed"] = {{"tokensPerSecond", record.speed->tokens_per_second}, {"at", record.speed->at}};
    if (!record.skills.empty()) {
        json skills = json::object();
        for (const auto& [name, tally] : record.skills) skills[name] = {{"runs", tally.ok + tally.failed}, {"completed", tally.ok}};
        result["skills"] = skills;
    }
    return result;
}

ModelRecord from_json(const json& value) {
    ModelRecord record;
    if (!value.is_object()) return record;
    record.name = value.value("name", "");
    record.updated = value.value("updated", "");
    const json jobs = value.value("jobs", json::object());
    if (jobs.is_object()) {
        const json coding = jobs.value("coding", json::object()), use = jobs.value("computerUse", json::object());
        if (coding.is_object()) record.coding = {coding.value("runs", 0), coding.value("completed", 0), coding.value("stopped", 0), coding.value("failed", 0)};
        if (use.is_object()) record.computer_use = {use.value("steps", 0), use.value("worked", 0)};
        const json helper = jobs.value("helper", json::object());
        if (helper.is_object()) record.helper = {helper.value("runs", 0), helper.value("done", 0)};
        // A "test" entry is from when Mason had a coding test: it is not read and not written back.
    }
    if (const auto speed = value.find("speed"); speed != value.end() && speed->is_object()) {
        const auto rate = speed->find("tokensPerSecond");
        const auto at = speed->find("at");
        if (rate != speed->end() && rate->is_number() && rate->get<double>() > 0) record.speed = ModelRecord::Speed{rate->get<double>(), at != speed->end() && at->is_string() ? at->get<std::string>() : ""};
    }
    const json tools = value.value("tools", json::object());
    if (tools.is_object()) {
        for (const auto& [family, tally] : tools.items()) {
            if (tally.is_object()) record.tools[family] = {tally.value("ok", 0), tally.value("failed", 0)};
        }
    }
    const json skills = value.value("skills", json::object());
    if (skills.is_object()) {
        for (const auto& [name, item] : skills.items()) {
            if (item.is_object()) record.skills[name] = {item.value("completed", 0), std::max(0, item.value("runs", 0) - item.value("completed", 0))};
        }
    }
    const json caught = value.value("caught", json::object());
    if (caught.is_object()) {
        for (const auto& [kind, count] : caught.items()) {
            if (count.is_number_integer()) record.caught[kind] = count.get<int>();
        }
    }
    const json contexts = value.value("contexts", json::object());
    if (contexts.is_object()) {
        for (const auto& [tokens, item] : contexts.items()) {
            if (!item.is_object() || tokens.empty() || tokens.size() > 9 || tokens.find_first_not_of("0123456789") != std::string::npos) continue;
            ContextRecord context;
            context.starts = item.value("starts", 0);
            context.start_failures = item.value("startFailures", 0);
            context.last_start_error = item.value("lastStartError", "");
            if (item.contains("memoryGiB") && item["memoryGiB"].is_number()) context.memory_gib = item["memoryGiB"].get<double>();
            context.runs = item.value("runs", 0);
            context.peak_prompt_tokens = item.value("peakPromptTokens", 0);
            context.compactions = item.value("compactions", 0);
            context.cleared = item.value("cleared", 0);
            context.ran_out_of_room = item.value("ranOutOfRoom", 0);
            record.contexts[std::stoi(tokens)] = context;
        }
    }
    return record;
}

namespace {
std::map<std::string, ModelRecord> parse_file(const fs::path& path) {
    std::map<std::string, ModelRecord> found;
    try {
        const json saved = json::parse(read_file(path), nullptr, false);
        if (!saved.is_object() || !saved.contains("models") || !saved["models"].is_object()) return found;
        for (const auto& [key, value] : saved["models"].items()) found[key] = from_json(value);
    } catch (const std::exception&) {
    }
    return found;
}
std::mutex& records_lock() {
    static std::mutex lock;
    return lock;
}
}  // namespace

std::map<std::string, ModelRecord> load(const fs::path& home) { return parse_file(home / kFile); }

std::optional<ModelRecord> find(const std::string& key, const fs::path& home) {
    const std::map<std::string, ModelRecord> all = load(home);
    const auto found = all.find(key);
    if (found == all.end()) return std::nullopt;
    return found->second;
}

void merge(ModelRecord& into, const ModelRecord& delta) {
    if (!delta.name.empty()) into.name = delta.name;
    into.coding.runs += delta.coding.runs;
    into.coding.completed += delta.coding.completed;
    into.coding.stopped += delta.coding.stopped;
    into.coding.failed += delta.coding.failed;
    into.computer_use.steps += delta.computer_use.steps;
    into.computer_use.worked += delta.computer_use.worked;
    into.helper.runs += delta.helper.runs;
    into.helper.done += delta.helper.done;
    if (delta.speed) into.speed = delta.speed;
    for (const auto& [family, tally] : delta.tools) {
        into.tools[family].ok += tally.ok;
        into.tools[family].failed += tally.failed;
    }
    for (const auto& [kind, count] : delta.caught) into.caught[kind] += count;
    for (const auto& [name, tally] : delta.skills) {
        into.skills[name].ok += tally.ok;
        into.skills[name].failed += tally.failed;
    }
    for (const auto& [tokens, context] : delta.contexts) {
        ContextRecord& kept = into.contexts[tokens];
        kept.starts += context.starts;
        kept.start_failures += context.start_failures;
        if (!context.last_start_error.empty()) kept.last_start_error = context.last_start_error;
        if (context.memory_gib) kept.memory_gib = context.memory_gib;
        kept.runs += context.runs;
        kept.peak_prompt_tokens = std::max(kept.peak_prompt_tokens, context.peak_prompt_tokens);
        kept.compactions += context.compactions;
        kept.cleared += context.cleared;
        kept.ran_out_of_room += context.ran_out_of_room;
    }
    into.updated = delta.updated.empty() ? now_iso() : delta.updated;
}

void update(const fs::path& home, const std::string& key, const std::function<void(ModelRecord&)>& change) {
    if (key.empty()) return;
    std::lock_guard<std::mutex> guard(records_lock());
    const FileLock lock(home / "model-records.lock");
    // Read again under the lock: another Mason may have recorded a run since this one last looked.
    std::map<std::string, ModelRecord> all = parse_file(home / kFile);
    change(all[key]);
    all[key].updated = now_iso();
    json models = json::object();
    for (const auto& [name, record] : all) models[name] = to_json(record);
    write_file_atomic(home / kFile, json{{"version", 1}, {"models", models}}.dump(1, ' ', false, json::error_handler_t::replace));
}

std::string tool_family(const std::string& tool) {
    static const std::set<std::string> read = {"read_file", "read_lines", "list_files", "open_file", "repository_map", "navigate_code", "inspect_symbol", "find_symbol", "git_status", "delegate_readonly", "read_documentation", "read_skill"};
    static const std::set<std::string> search = {"search_files", "search_next"};
    static const std::set<std::string> edit = {"edit_file", "write_file", "apply_edits", "apply_patch"};
    static const std::set<std::string> command = {"run_shell", "run_command", "run_workflow", "start_job", "poll_job", "stop_job", "start_terminal", "terminal_input", "terminal_status", "terminal_stop"};
    static const std::set<std::string> page = {"check_page", "browse_page", "open_preview"};
    if (read.count(tool)) return "read";
    if (search.count(tool)) return "search";
    if (edit.count(tool)) return "edit";
    if (command.count(tool)) return "command";
    if (page.count(tool)) return "page";
    if (computer::is_tool(tool)) return "computer";
    if (starts_with(tool, "web_")) return "web";
    return "other";
}

ModelRecord from_turn(const Session& session, size_t index, int window, const std::string& name) {
    ModelRecord delta;
    delta.name = name;
    if (index >= session.turns.size()) return delta;
    const Turn& turn = session.turns[index];
    const size_t end = index + 1 < session.turns.size() ? session.turns[index + 1].first_activity : session.activities.size();
    delta.coding.runs = 1;
    const std::string code = session.ending ? session.ending->code : "";
    if (code == "done") delta.coding.completed = 1;
    else if (code == "failed" || code == "model_unavailable") delta.coding.failed = 1;
    else delta.coding.stopped = 1;
    for (size_t i = turn.first_activity; i < end && i < session.activities.size(); i++) {
        const Activity& activity = session.activities[i];
        // Each action of a computer call is a step (computer-use.md §8): its lines after the app, ✕ for one that failed.
        if (computer::is_tool(activity.tool) && activity.state != "running" && activity.state != "skipped") {
            const std::vector<std::string> lines = split(activity.subject, '\n');
            for (size_t line = 1; line < lines.size(); line++) {
                if (trim(lines[line]).empty()) continue;
                delta.computer_use.steps++;
                if (!starts_with(lines[line], "✕")) delta.computer_use.worked++;
            }
        }
        if (activity.state != "completed" && activity.state != "failed") continue;
        ToolTally& tally = delta.tools[tool_family(activity.tool)];
        (activity.state == "completed" ? tally.ok : tally.failed)++;
    }
    for (const Caught& entry : turn.caught) delta.caught[entry.kind]++;
    for (const std::string& skill : turn.skills) (code == "done" ? delta.skills[skill].ok : delta.skills[skill].failed)++;
    if (window > 0) {
        ContextRecord& context = delta.contexts[window];
        context.runs = 1;
        context.peak_prompt_tokens = turn.peak_prompt_tokens;
        context.compactions = turn.compactions;
        context.cleared = turn.cleared;
        const bool full = session.detail.find("context is full") != std::string::npos;
        context.ran_out_of_room = turn.compactions > 3 || full ? 1 : 0;
    }
    delta.speed = measured(turn.tokens_per_second);
    return delta;
}

void record_run(const fs::path& home, const std::string& key, const std::string& name, const Session& session, int window) {
    if (session.turns.empty()) return;
    const ModelRecord delta = from_turn(session, session.turns.size() - 1, window, name);
    update(home, key, [&](ModelRecord& record) { merge(record, delta); });
}

void record_helper(const fs::path& home, const std::string& key, const std::string& name, const Session& helper, bool done) {
    if (helper.turns.empty()) return;
    ModelRecord delta = from_turn(helper, helper.turns.size() - 1, 0, name);
    delta.coding = {};
    delta.helper = {1, done ? 1 : 0};
    update(home, key, [&](ModelRecord& record) { merge(record, delta); });
}

void record_start(const fs::path& home, const std::string& key, const std::string& name, int context, bool started, const std::string& error, std::optional<double> memory_gib) {
    ModelRecord delta;
    delta.name = name;
    ContextRecord& at = delta.contexts[context];
    if (started) at.starts = 1;
    else {
        at.start_failures = 1;
        at.last_start_error = utf8_prefix(trim(error), 300);
    }
    at.memory_gib = memory_gib;
    update(home, key, [&](ModelRecord& record) { merge(record, delta); });
}

std::optional<ModelRecord::Speed> measured(double tokens_per_second) {
    if (!(tokens_per_second > 0) || !(tokens_per_second < 100000)) return std::nullopt;
    const double rounded = std::round(tokens_per_second * 10) / 10;
    if (rounded <= 0) return std::nullopt;
    return ModelRecord::Speed{rounded, now_iso()};
}

void record_speed(const fs::path& home, const std::string& key, const std::string& name, double tokens_per_second) {
    const std::optional<ModelRecord::Speed> speed = measured(tokens_per_second);
    if (!speed || key.empty()) return;
    try {
        update(home, key, [&](ModelRecord& record) {
            if (!name.empty()) record.name = name;
            record.speed = speed;
        });
    } catch (const std::exception&) {
        // A record that cannot be written is no reason for Test speed to fail.
    }
}

std::string speed_text(double tokens_per_second) {
    if (tokens_per_second >= 9.95) return std::to_string(std::lround(tokens_per_second)) + " tok/s";
    char text[32];
    std::snprintf(text, sizeof text, "%.1f tok/s", tokens_per_second);
    return text;
}

std::string speed_cell(const ModelRecord* record) { return record && record->speed && record->speed->tokens_per_second > 0 ? speed_text(record->speed->tokens_per_second) : kNotMeasured; }

std::string speed_mark(bool testing, const ModelRecord* record) {
    if (testing) return " · testing speed";
    return record && record->speed && record->speed->tokens_per_second > 0 ? " · " + speed_text(record->speed->tokens_per_second) : "";
}

std::string here(const ModelRecord* record) {
    std::vector<std::string> parts;
    if (record && record->coding.runs > 0) parts.push_back(std::to_string(record->coding.completed) + " of " + std::to_string(record->coding.runs) + (record->coding.runs == 1 ? " run finished" : " runs finished"));
    if (record && record->speed && record->speed->tokens_per_second > 0) parts.push_back(speed_text(record->speed->tokens_per_second));
    return parts.empty() ? "Not used yet." : join(parts, ", ") + ".";
}

std::string track_heading(const ModelRecord* record) {
    if (!record || record->coding.runs == 0) return kNoRuns;
    return "Track record here · from your last " + plural(record->coding.runs, "run", "runs");
}

std::vector<TrackRow> track(const ModelRecord& record) {
    std::vector<TrackRow> rows;
    const auto share_row = [&](const std::string& label, int good, int total, const std::string& unit) {
        if (total <= 0) {
            rows.push_back({label, "none yet", std::nullopt});
            return;
        }
        rows.push_back({label, std::to_string(good) + " of " + std::to_string(total) + " " + unit, static_cast<double>(good) / total});
    };
    const auto tally = [&](const char* family) {
        const auto found = record.tools.find(family);
        return found == record.tools.end() ? ToolTally{} : found->second;
    };
    share_row("Edits applied", tally("edit").ok, tally("edit").ok + tally("edit").failed, "edits");
    share_row("Commands passed", tally("command").ok, tally("command").ok + tally("command").failed, "commands");
    share_row("Page checks passed", tally("page").ok, tally("page").ok + tally("page").failed, "page checks");
    share_row("Computer use steps", record.computer_use.worked, record.computer_use.steps, "steps worked");
    if (record.coding.runs > 0) {
        const double per_run = static_cast<double>(record.caught_total()) / record.coding.runs;
        rows.push_back({"Mason caught per run", one_decimal(per_run) + " per run", std::nullopt});
    } else {
        rows.push_back({"Mason caught per run", "none yet", std::nullopt});
    }
    return rows;
}

bool memory_failure(const std::string& error) {
    const std::string lower = to_lower(error);
    return lower.find("not enough gpu memory") != std::string::npos || lower.find("out of memory") != std::string::npos || lower.find("failed to allocate") != std::string::npos;
}

std::string stepped_down(int started, int failed) {
    return "Started at " + context_label(started) + ": " + context_label(failed) + " did not fit in the graphics card's memory.";
}

std::string thousands(int tokens) { return one_decimal(tokens / 1000.0) + "K"; }

std::string context_note(int tokens, const ModelRecord* record, const std::string& estimate) {
    std::vector<std::string> parts;
    if (!sizes::enough_for_coding(tokens, record)) parts.push_back("too small for the agent");
    std::string said;
    if (record) {
        const auto found = record->contexts.find(tokens);
        if (found != record->contexts.end()) {
            const ContextRecord& at = found->second;
            std::vector<std::string> facts;
            const int worked = at.runs - at.ran_out_of_room;
            if (worked > 0) facts.push_back("worked in " + plural(worked, "run", "runs") + (at.peak_prompt_tokens > 0 ? " · peak " + thousands(at.peak_prompt_tokens) : ""));
            if (at.ran_out_of_room > 0) facts.push_back("ran out of room in " + plural(at.ran_out_of_room, "run", "runs"));
            if (at.memory_gib) facts.push_back(gib_text(*at.memory_gib) + " GiB measured");
            if (facts.empty() && at.starts > 0) facts.push_back("started " + plural(at.starts, "time", "times"));
            if (facts.empty() && at.start_failures > 0) facts.push_back("didn't start: " + (at.last_start_error.empty() ? std::string("no error was given") : at.last_start_error));
            said = join(facts, " · ");
        }
    }
    if (said.empty()) said = estimate.empty() ? "memory measured when started" : estimate;
    parts.push_back(said);
    return join(parts, " · ");
}

}  // namespace records

}  // namespace mason
