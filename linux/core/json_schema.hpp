// A small JSON Schema check for `mason exec --output-schema` (docs/design/harness-parity.md §14): type, required,
// properties, additionalProperties: false, items and enum.
#pragma once
#include "util.hpp"

namespace mason::json_schema {

/// What is wrong with `value` against `schema`, one line each ("$.name: expected a string"); empty when it follows it.
std::vector<std::string> problems(const json& value, const json& schema);
/// The final answer as JSON: the whole text, else the fenced or first {…}/[…] value in it. Discarded when none.
json parse_answer(const std::string& answer);

}  // namespace mason::json_schema
