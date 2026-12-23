// Hides passwords, keys and tokens in text that leaves this computer (docs/design/review-fixes.md §12): the value of a key
// that names a secret, however it is written, private keys, passwords in addresses, and the shapes of well-known tokens.
// The key and everything around the value stay. The text is read once from start to end, so a long session takes no
// longer than its length. Windows CodeSecrets.cs and macOS Secrets.swift follow the same rules, and
// shared/tests/sanitized-export.json checks all three.
#pragma once
#include <string>
#include <string_view>

namespace mason::secrets {

inline constexpr const char* kHidden = "<redacted>";

std::string hide(const std::string& text);
/// Whether a field of this name holds a secret, for text whose fields are already apart.
bool named(const std::string& name);
/// The same with its value: DB_PASS and key may hold something else as well.
bool named(const std::string& name, const std::string& value);
/// {"name": "API_KEY", "value": "…"}: whether a field says that the value beside it is a secret.
bool names_secret(const std::string& field, const std::string& text);
bool is_value(const std::string& field);

}  // namespace mason::secrets
