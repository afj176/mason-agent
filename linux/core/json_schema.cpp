#include "json_schema.hpp"

namespace mason::json_schema {

namespace {

bool has_type(const json& value, const std::string& type) {
    if (type == "string") return value.is_string();
    if (type == "number") return value.is_number();
    if (type == "integer") return value.is_number_integer() || (value.is_number_float() && value.get<double>() == static_cast<double>(static_cast<long long>(value.get<double>())));
    if (type == "boolean") return value.is_boolean();
    if (type == "object") return value.is_object();
    if (type == "array") return value.is_array();
    if (type == "null") return value.is_null();
    return true;  // a type this check does not know is not held against the answer
}

void check(const json& value, const json& schema, const std::string& where, std::vector<std::string>& out) {
    if (!schema.is_object() || out.size() >= 20) return;
    if (schema.contains("type")) {
        const json& type = schema["type"];
        std::vector<std::string> allowed;
        if (type.is_string()) allowed.push_back(type.get<std::string>());
        else if (type.is_array()) {
            for (const json& item : type) {
                if (item.is_string()) allowed.push_back(item.get<std::string>());
            }
        }
        if (!allowed.empty() && std::none_of(allowed.begin(), allowed.end(), [&](const std::string& name) { return has_type(value, name); })) {
            out.push_back(where + ": expected " + join(allowed, " or ") + ", found " + std::string(value.type_name()));
            return;
        }
    }
    if (schema.contains("enum") && schema["enum"].is_array()) {
        const json& choices = schema["enum"];
        if (std::find(choices.begin(), choices.end(), value) == choices.end()) out.push_back(where + ": must be one of " + choices.dump());
    }
    if (value.is_object()) {
        if (schema.contains("required") && schema["required"].is_array()) {
            for (const json& name : schema["required"]) {
                if (name.is_string() && !value.contains(name.get<std::string>())) out.push_back(where + ": missing " + name.get<std::string>());
            }
        }
        const json properties = schema.contains("properties") && schema["properties"].is_object() ? schema["properties"] : json::object();
        for (auto item = value.begin(); item != value.end(); ++item) {
            if (properties.contains(item.key())) check(item.value(), properties[item.key()], where + "." + item.key(), out);
            else if (schema.contains("additionalProperties") && schema["additionalProperties"].is_boolean() && !schema["additionalProperties"].get<bool>()) out.push_back(where + ": " + item.key() + " is not allowed");
            else if (schema.contains("additionalProperties") && schema["additionalProperties"].is_object()) check(item.value(), schema["additionalProperties"], where + "." + item.key(), out);
        }
    }
    if (value.is_array() && schema.contains("items") && schema["items"].is_object()) {
        for (size_t index = 0; index < value.size(); index++) check(value[index], schema["items"], where + "[" + std::to_string(index) + "]", out);
    }
}

}  // namespace

std::vector<std::string> problems(const json& value, const json& schema) {
    std::vector<std::string> out;
    check(value, schema, "$", out);
    return out;
}

json parse_answer(const std::string& answer) {
    json parsed = json::parse(trim(answer), nullptr, false);
    if (!parsed.is_discarded()) return parsed;
    const size_t fence = answer.find("```");
    if (fence != std::string::npos) {
        const size_t start = answer.find('\n', fence), end = start == std::string::npos ? start : answer.find("```", start);
        if (end != std::string::npos) {
            parsed = json::parse(answer.substr(start + 1, end - start - 1), nullptr, false);
            if (!parsed.is_discarded()) return parsed;
        }
    }
    const size_t open = answer.find_first_of("{["), close = answer.find_last_of("}]");
    if (open != std::string::npos && close != std::string::npos && close > open) return json::parse(answer.substr(open, close - open + 1), nullptr, false);
    return json::value_t::discarded;
}

}  // namespace mason::json_schema
