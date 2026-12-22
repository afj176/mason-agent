#include "generation.hpp"

#include <algorithm>
#include <cmath>
#include <cstdio>

#include "models.hpp"

namespace mason::generation {

const char* const kHelp =
    "/generation                  The generation settings kept for the model in use\n"
    "/generation NAME VALUE       Set one: temperature (0–2), top_p (0–1), top_k (0–1000), min_p (0–1), repeat_penalty (0–2), seed\n"
    "/generation NAME off         Leave one to the server's default\n"
    "/generation clear            Leave them all to the server's defaults\n"
    "They apply to this server and model whenever it works as the coding agent. Chats have their own options.";

const std::vector<GenerationField>& fields() {
    static const std::vector<GenerationField> all = {
        {"temperature", "Temperature", 0, 2, false}, {"top_p", "Top P", 0, 1, false}, {"top_k", "Top K", 0, 1000, true},
        {"min_p", "Min P", 0, 1, false},             {"repeat_penalty", "Repeat penalty", 0, 2, false}, {"seed", "Seed", 0, 2147483647, true},
    };
    return all;
}

namespace {

fs::path file(const fs::path& home) { return home / "generation.json"; }
std::string name(const ModelEndpoint& endpoint) { return endpoint.url + " " + endpoint.model; }

json all(const fs::path& home) {
    std::error_code failure;
    if (!fs::exists(file(home), failure)) return json::object();
    try {
        const json saved = json::parse(read_file(file(home)), nullptr, false);
        return saved.is_object() ? saved : json::object();
    } catch (const std::exception&) {
        return json::object();
    }
}

const GenerationField* field_named(const std::string& key) {
    for (const GenerationField& field : fields()) {
        if (field.key == key) return &field;
    }
    return nullptr;
}

void save(const std::map<std::string, double>& values, const ModelEndpoint& endpoint, const fs::path& home) {
    json saved = all(home);
    if (values.empty()) saved.erase(name(endpoint));
    else saved[name(endpoint)] = values;
    fs::create_directories(home);
    write_file_atomic(file(home), saved.dump(2));
}

}  // namespace

std::string shown(double value, const GenerationField& field) {
    char text[64];
    if (field.whole) std::snprintf(text, sizeof text, "%lld", static_cast<long long>(value));
    else std::snprintf(text, sizeof text, "%g", value);
    return text;
}

std::map<std::string, double> values(const ModelEndpoint& endpoint, const fs::path& home) {
    std::map<std::string, double> found;
    const json saved = all(home);
    if (!saved.contains(name(endpoint)) || !saved[name(endpoint)].is_object()) return found;
    for (const auto& [key, value] : saved[name(endpoint)].items()) {
        if (field_named(key) && value.is_number()) found[key] = value.get<double>();
    }
    return found;
}

json body(const ModelEndpoint& endpoint, const fs::path& home) {
    json body = json::object();
    for (const auto& [key, value] : values(endpoint, home)) {
        if (field_named(key)->whole) body[key] = static_cast<long long>(value);
        else body[key] = value;
    }
    return body;
}

gguf::Sampling parse_props(const json& props) {
    const auto inside = [](const json& object, const char* key) -> const json& {
        static const json nothing;
        return object.is_object() && object.contains(key) ? object[key] : nothing;
    };
    const json& used = inside(inside(props, "default_generation_settings"), "params");
    const auto number = [&](const char* key) {
        const json& value = inside(used, key);
        return value.is_number() ? std::optional(value.get<double>()) : std::nullopt;
    };
    return {number("temperature"), number("top_p"), number("top_k"), number("min_p"), number("repeat_penalty")};
}

Defaults defaults(const ModelEndpoint& endpoint, const std::string& path, const CancelToken& cancel) {
    Defaults found;
    std::string file = path;
    try {
        std::vector<std::string> headers;
        if (!endpoint.key.empty()) headers.push_back("Authorization: Bearer " + endpoint.key);
        const HttpResponse response = http_get(validated_endpoint(endpoint.url) + "props", headers, 3, cancel);
        const json props = response.status == 200 ? json::parse(response.body, nullptr, false) : json();
        found.server = parse_props(props);
        // The path another computer names means nothing here.
        if (file.empty() && !is_remote_url(endpoint.url) && props.is_object() && props.contains("model_path") && props["model_path"].is_string()) file = props["model_path"].get<std::string>();
    } catch (const std::exception&) {
        // Not running, or not llama.cpp: the file still says what its author recommends.
    }
    if (file.empty()) {
        const Preferences preferences = Preferences::load();
        if (preferences.last_endpoint && *preferences.last_endpoint == endpoint) file = preferences.last_model_path;
    }
    if (ends_with(to_lower(file), ".gguf")) {
        if (const auto header = gguf::read(fs::path(file))) found.author = header->sampling();
    }
    return found;
}

std::string unset(const GenerationField& field, const Defaults& defaults) {
    const auto of = [&](const gguf::Sampling& sampling) -> std::optional<std::string> {
        const std::optional<double> value = field.key == "temperature" ? sampling.temperature : field.key == "top_p" ? sampling.top_p : field.key == "top_k" ? sampling.top_k
                                            : field.key == "min_p" ? sampling.min_p : field.key == "repeat_penalty" ? sampling.repeat_penalty : std::nullopt;
        // Not a number a sampler takes. A Top K of 0 is: it means off.
        return value && std::isfinite(*value) && *value >= 0 && (!field.whole || *value <= 2147483647) ? std::optional(shown(*value, field)) : std::nullopt;
    };
    const auto author = of(defaults.author), server = of(defaults.server);
    if (author && (!server || *server == *author)) return *author + " · set by the model";
    return server ? *server + " · server default" : "Model default";
}

std::string command(const std::string& rest, const std::optional<ModelEndpoint>& endpoint, const fs::path& home, const Defaults& defaults) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    if (!words.empty() && words[0] == "help") return kHelp;
    if (!endpoint) throw Error("No model is in use. Generation settings are kept for a model, so start or choose one first.");
    std::map<std::string, double> kept = values(*endpoint, home);
    if (words.empty()) {
        std::vector<std::string> lines = {"Generation settings for " + endpoint->model + " at " + endpoint->url + ":"};
        for (const GenerationField& field : fields()) {
            const auto found = kept.find(field.key);
            lines.push_back(field.key + "  ·  " + (found == kept.end() ? unset(field, defaults) : shown(found->second, field)));
        }
        return join(lines, "\n");
    }
    if (words.size() == 1 && words[0] == "clear") {
        save({}, *endpoint, home);
        return "Generation settings for " + endpoint->model + " are left to the server's defaults.";
    }
    const GenerationField* field = words.size() == 2 ? field_named(replace_all(to_lower(words[0]), "-", "_")) : nullptr;
    if (!field) {
        std::vector<std::string> names;
        for (const GenerationField& each : fields()) names.push_back(each.key);
        throw Error("Use /generation NAME VALUE, with one of: " + join(names, ", ") + ".");
    }
    const std::string given = to_lower(words[1]);
    if (given == "off" || given == "default" || given == "none") {
        kept.erase(field->key);
        save(kept, *endpoint, home);
        return field->label + " is left to the server's default for " + endpoint->model + ".";
    }
    char* end = nullptr;
    const double value = std::strtod(words[1].c_str(), &end);
    const bool number = end && *end == '\0' && end != words[1].c_str() && std::isfinite(value);
    if (!number || value < field->low || value > field->high || (field->whole && value != std::round(value))) {
        throw Error(field->label + " is a " + (field->whole ? "whole number" : "number") + " from " + shown(field->low, *field) + " to " + shown(field->high, *field) + ", or off.");
    }
    kept[field->key] = value;
    save(kept, *endpoint, home);
    return field->label + " is " + shown(value, *field) + " for " + endpoint->model + ".";
}

}  // namespace mason::generation
